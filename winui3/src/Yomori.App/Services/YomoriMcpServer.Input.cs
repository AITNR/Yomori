using System.Net;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private readonly InputRequests _inputRequests = new();
    private async Task<object> InputAsync(JsonElement args, HttpListenerRequest http, CancellationToken acceptedBy)
    {
        if (!SkyListenerCurrent(acceptedBy)) return Err("INPUT_RETIRED");
        var batch = McpInputBatch.Parse(args);
        if (batch == null) return Err(McpInputBatch.Migration);
        var ch = await OnUiAsync(() => ListRuntimesUnsafe().SingleOrDefault(c => c.Id == batch.Channel)).ConfigureAwait(false);
        if (ch == null || ch.State != "Connected" || ch.Server is not { IsOnline: true, SupportsMcpDesktop: true } server ||
            server.CurrentGeneration is not string generation || server.CaptureEpoch(generation) is not int epoch ||
            server.CurrentWindowsSession(generation) is not int session) return Err("INPUT_TARGET_UNAVAILABLE");
        bool local = RdpTargets.IsLocal(ch.Host);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        if (local && (session == process.SessionId ||
            RdpSessionService.FindSession(ch.User) is not { IsActive: true } active || active.Id != session)) return Err("INPUT_TARGET_UNAVAILABLE");
        if (!SkyListenerCurrent(acceptedBy)) return Err("INPUT_RETIRED");
        // A request ID is never reassigned, even after the listener or agent has been replaced.
        string caller = http.Headers["X-Yomori-Input-Client"] ?? http.Headers["Mcp-Session-Id"] ?? "loopback";
        if (caller.Length is 0 or > 128 || caller.Any(char.IsControl)) return Err("INPUT_CLIENT");
        return await _inputRequests.OnceAsync(batch, caller, acceptedBy, generation, epoch, async () =>
        {
            var target = ChannelControlTarget.Resolve(ch.Id, ch.User, local, server);
            if (CodexObservationGuard.IdleProofFor(target) is { } proof)
            {
                if (!await UnifiedInputSession.VerifyIdleAsync(server, generation, epoch).ConfigureAwait(false)) return Err("INPUT_RELEASE_PENDING");
                if (!SkyListenerCurrent(acceptedBy) || server.CaptureEpoch(generation) != epoch ||
                    !CodexObservationGuard.VerifiedIdle(target, proof)) return Err("INPUT_RELEASE_PENDING");
                await OnUiAsync(_desktop.RefreshAutomationGates).ConfigureAwait(false);
            }
            if (!SkyListenerCurrent(acceptedBy) || server.CaptureEpoch(generation) != epoch) return Err("INPUT_RETIRED");
            var grant = CodexObservationGuard.BeginMcp(target);
            if (grant.Blocked) { grant.Dispose(); return Err("INPUT_BUSY"); }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(acceptedBy, grant.Token);
            stop.CancelAfter(TimeSpan.FromSeconds(24));
            var control = new UnifiedInputSession(server, generation, epoch, batch.Scope, batch.Reference, stop.Token);
            InputReport? report = null;
            string error = "INPUT_UPDATE_AGENT_OR_BUSY";
            bool released = false;
            try
            {
                if (await OnUiAsync(_desktop.RefreshAutomationGates).ConfigureAwait(false) && await control.OpenAsync().ConfigureAwait(false))
                    (report, error) = await control.ExecuteAsync(batch.Commands, batch.Count).ConfigureAwait(false);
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
            if (!released || error == "INPUT_UNKNOWN") return Err("INPUT_UNCONFIRMED: 不要重放，请检查目标和按键释放状态。");
            if (report == null) return Err(error);
            return Ok(new { request_id = batch.Request, results = report.Statuses.Select((status, index) => new { index, status }).ToArray(),
                dispatched = report.Dispatched, held = 0, released, frameConfirmed = false, effectVerified = false,
                firstDispatchUs = report.FirstUs, elapsedUs = report.ElapsedUs });
        }, Err).ConfigureAwait(false);
    }
}
