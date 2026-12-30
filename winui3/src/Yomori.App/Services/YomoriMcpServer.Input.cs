using System.Net;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private readonly InputRequests _inputRequests = new();
    private static bool InputId(string? id) => id is { Length: 32 } && id.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f') && id.Any(c => c != '0');
    private static string InputCaller(HttpListenerRequest http) => http.Headers["X-Yomori-Input-Client"] is { } client
        ? "client:" + client : "legacy:" + (http.Headers["Mcp-Session-Id"] ?? "loopback");

    // A lookup never joins the dispatch path, runs recovery, or renews a lease.
    private async Task<object> InputStatusAsync(ToolArgs args, HttpListenerRequest http, CancellationToken listener)
    {
        if (!InputId(http.Headers["X-Yomori-Input-Client"]) || !InputId(args.RequestId) || string.IsNullOrWhiteSpace(args.Channel) ||
            args.ChannelId != null || args.DiagnosticId != null || args.LogLines != null || args.Cursor != null || args.Limit != null)
            return Err("INPUT_QUERY_INVALID");
        var channel = await OnUiAsync(() => ListRuntimesUnsafe().SingleOrDefault(c => c.Id == args.Channel)).ConfigureAwait(false);
        var result = SkyListenerCurrent(listener) && channel is { State: "Connected", Server: { IsOnline: true } server } &&
            server.CurrentGeneration is string gen && server.CaptureEpoch(gen) is int epoch
            ? _inputRequests.Lookup(args.RequestId!, channel.Id, InputCaller(http), listener, gen, epoch) : null;
        if (result is { IsCompletedSuccessfully: true }) return await result.ConfigureAwait(false);
        return Ok(new { request_id = args.RequestId, state = result is { IsCompleted: false } ? "pending" : "unknown",
            delivery = "unknown", release_verified = false, retry_safe = false, next = "verify_before_continuing" });
    }

    private static object InputFailure(McpInputBatch batch, string code, string stage, string reason,
        string delivery = "not_dispatched", bool releaseVerified = false, string? diagnostic = null, InputReport? report = null)
    {
        bool zero = delivery == "not_dispatched";
        var rows = report?.Statuses ?? Enumerable.Repeat(zero ? "skipped" : "unknown", batch.Count).ToArray();
        // Serialize separately to keep unknown counts explicitly null even on a null-omitting transport.
        var evidence = JsonSerializer.SerializeToElement(new {
            request_id = batch.Request, success = false, error = code, stage, reason, delivery,
            dispatch_attempted = delivery == "unknown" && report == null ? (bool?)null : !zero,
            dispatched = report?.Dispatched ?? (zero ? 0 : (int?)null), held = releaseVerified ? 0 : (int?)null,
            released = releaseVerified ? true : (bool?)null, release_verified = releaseVerified, retry_safe = false,
            next = !releaseVerified ? "verify_release" : zero ? "check_target" : "inspect_effect",
            diagnostic_id = diagnostic ?? Guid.NewGuid().ToString("N")[..12],
            results = rows.Select((status, index) => new { index, status }).ToArray(), frameConfirmed = false, effectVerified = false
        });
        return new { isError = true, content = new[] { new { type = "text", text = code } }, structuredContent = evidence };
    }

    private async Task<object> InputAsync(JsonElement args, HttpListenerRequest http, CancellationToken acceptedBy)
    {
        if (!SkyListenerCurrent(acceptedBy)) return Err("INPUT_RETIRED");
        var batch = McpInputBatch.Parse(args);
        if (batch == null) return Err(McpInputBatch.Migration);
        object Refused(string code) => InputFailure(batch, code, "admission", code,
            code is "INPUT_REQUEST_CONFLICT" or "INPUT_RETIRED" or "INPUT_TARGET_UNAVAILABLE" ? "unknown" : "not_dispatched");
        var ch = await OnUiAsync(() => ListRuntimesUnsafe().SingleOrDefault(c => c.Id == batch.Channel)).ConfigureAwait(false);
        if (ch == null || ch.State != "Connected" || ch.Server is not { IsOnline: true, SupportsMcpDesktop: true } server ||
            server.CurrentGeneration is not string generation || server.CaptureEpoch(generation) is not int epoch ||
            server.CurrentWindowsSession(generation) is not int session) return Refused("INPUT_TARGET_UNAVAILABLE");
        bool local = RdpTargets.IsLocal(ch.Host);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        if (local && (session == process.SessionId ||
            RdpSessionService.FindSession(ch.User) is not { IsActive: true } active || active.Id != session)) return Refused("INPUT_TARGET_UNAVAILABLE");
        if (!SkyListenerCurrent(acceptedBy)) return Refused("INPUT_RETIRED");
        string caller = InputCaller(http);
        if (caller.Length is <= 7 or > 135 || caller.Any(char.IsControl)) return Refused("INPUT_CLIENT");
        return await _inputRequests.OnceAsync(batch, caller, acceptedBy, generation, epoch, async () =>
        {
            try { return await DispatchInputAsync(batch, ch, server, generation, epoch, local, acceptedBy, caller).ConfigureAwait(false); }
            catch (Exception error)
            {
                string id = Guid.NewGuid().ToString("N")[..12];
                FailureLog.Write("mcp-input.execution", error, correlation: id, localOnly: true);
                return InputFailure(batch, "INPUT_UNCONFIRMED", "execution", "missing_receipt", "unknown", diagnostic: id);
            }
        }, Refused).ConfigureAwait(false);
    }

    private async Task<object> DispatchInputAsync(McpInputBatch batch, ChannelRt ch, AgentSessionServer server,
        string generation, int epoch, bool local, CancellationToken acceptedBy, string caller)
    {
        var target = ChannelControlTarget.Resolve(ch.Id, ch.User, local, server);
        if (CodexObservationGuard.IdleProofFor(target) is { } proof)
        {
            if (!await UnifiedInputSession.VerifyIdleAsync(server, generation, epoch).ConfigureAwait(false) ||
                !SkyListenerCurrent(acceptedBy) || server.CaptureEpoch(generation) != epoch || !CodexObservationGuard.VerifiedIdle(target, proof))
                return InputFailure(batch, "INPUT_RELEASE_PENDING", "admission", "release_pending");
            await OnUiAsync(_desktop.RefreshAutomationGates).ConfigureAwait(false);
        }
        if (!SkyListenerCurrent(acceptedBy) || server.CaptureEpoch(generation) != epoch)
            return InputFailure(batch, "INPUT_RETIRED", "admission", "session_changed");
        var lease = await OnUiAsync(() => CurrentTransfer(ch.Id, caller, server, generation, acceptedBy)).ConfigureAwait(false);
        if (lease != null && batch.Scope != "window") return InputFailure(batch, "INPUT_POLICY", "admission", "handoff_window_only");
        var grant = lease == null ? CodexObservationGuard.BeginMcp(target) : CodexObservationGuard.BeginHandoff(target, lease.Parent);
        if (grant.Blocked) { grant.Dispose(); return InputFailure(batch, "INPUT_BUSY", "admission", "busy"); }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(acceptedBy, grant.Token);
        stop.CancelAfter(TimeSpan.FromSeconds(24));
        var control = new UnifiedInputSession(server, generation, epoch, batch.Scope, batch.Reference, stop.Token) {
            Handoff = lease?.Ticket,
            Evidence = Version.TryParse(ch.AgentVersion, out var version) && version >= new Version(3, 2, 28) };
        var progress = new AgentWriteProgress(static () => { });
        InputReport? report = null;
        string error = "INPUT_BUSY";
        bool released = false;
        try
        {
            if (await OnUiAsync(_desktop.RefreshAutomationGates).ConfigureAwait(false))
            {
                if (await control.OpenAsync().ConfigureAwait(false))
                    (report, error) = await control.ExecuteAsync(batch.Commands, batch.Count, progress: progress).ConfigureAwait(false);
                else error = control.OpenError;
            }
        }
        finally
        {
            try { released = await control.EndAsync().ConfigureAwait(false); }
            finally
            {
                if (!released) CodexObservationGuard.Quarantine(target);
                grant.Dispose();
                await OnUiAsync(_desktop.RefreshAutomationGates).ConfigureAwait(false);
            }
        }
        bool verified = released && control.ReleaseRequested && server.CaptureEpoch(generation) == epoch;
        if (report == null)
        {
            bool zero = !progress.Started || control.Rejection != null;
            string stage = control.Rejection != null ? "target_validation" : control.LastRequest == null ? "open" : "dispatch";
            return InputFailure(batch, !released || error == "INPUT_UNKNOWN" ? "INPUT_UNCONFIRMED" : error,
                stage, control.Rejection ?? error, zero ? "not_dispatched" : "unknown", verified, control.LastRequest);
        }
        bool complete = report.Statuses.All(x => x == "succeeded");
        if (!complete || !verified)
        {
            string delivery = !control.Evidence && !complete || report.Attempted && report.Reason != 7 ? "unknown" :
                complete ? "dispatched" : report.Dispatched > 0 || report.Reason == 7 ? "partial" : "not_dispatched";
            return InputFailure(batch, verified ? "INPUT_INTERRUPTED" : "INPUT_UNCONFIRMED", verified ? "execution" : "release",
                !verified ? "release_unconfirmed" : report.Reason == 8 ? "reference_expired" : "interrupted",
                delivery, verified, control.LastRequest, report);
        }
        return Ok(new { request_id = batch.Request, success = true, results = report.Statuses.Select((status, index) => new { index, status }).ToArray(),
            dispatched = report.Dispatched, held = 0, released = true, release_verified = true, retry_safe = false,
            dispatch_attempted = report.Dispatched > 0, delivery = report.Dispatched > 0 ? "dispatched" : "no_input",
            diagnostic_id = control.LastRequest, frameConfirmed = false, effectVerified = false,
            firstDispatchUs = report.FirstUs, elapsedUs = report.ElapsedUs });
    }
}
