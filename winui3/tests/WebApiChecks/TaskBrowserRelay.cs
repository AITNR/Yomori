using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Yomori.Contracts;
using Yomori.Lan;
using Yomori.WebBridge;
using App = Microsoft.AspNetCore.Builder.WebApplication;

namespace WebApiChecks;

// This relay is only selected by the dedicated Chromium task integration script.
// It keeps the production Web and Bridge routes real, while replacing the Host
// writer with TaskHostFixture's counted, harmless implementation.
internal sealed class TaskBrowserRelay : IBrowserRelay
{
    private readonly BrowserRelay _reads = new();
    private TaskHostFixture? _host;
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    internal static TaskBrowserRelay? Create() => Console.IsInputRedirected && Console.IsOutputRedirected &&
        Environment.GetEnvironmentVariable("YOMORI_BROWSER_TASK_RELAY") == "1" ? new() : null;

    public async Task<BridgeResponse> ReadAsync(BridgeRequest request, DeviceGrant grant, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Method is "snapshot" or "changes")
        {
            var host = _host ?? throw new InvalidOperationException("task relay is not ready");
            var snapshot = await host.SnapshotAsync(ct).ConfigureAwait(false);
            var projected = WebProjection.Snapshot(snapshot, grant, _now);
            if (request.Method == "changes" && request.Sequence >= projected.Position.Sequence)
                return new(request.Id, "ok", Grant: ProjectGrant(grant), Changes: []);
            return new(request.Id, "ok", Grant: ProjectGrant(grant), Snapshot: projected,
                Changes: request.Method == "changes" ? [new(projected.Position.Sequence, "refresh", null)] : null);
        }
        if (request.Method is "history" or "activity" or "logs")
            return request.Method switch
            {
                "history" => new(request.Id, "ok", Grant: ProjectGrant(grant), History: [], More: false),
                "activity" => new(request.Id, "ok", Grant: ProjectGrant(grant), Activity: [], More: false),
                _ => new(request.Id, "ok", Grant: ProjectGrant(grant), Lines: [], More: false)
            };
        return await _reads.ReadAsync(request, grant, ct).ConfigureAwait(false);
    }

    public async Task RunAsync(App app, PairingSessionStore sessions, TaskHostFixture host, CancellationToken ct)
    {
        _host = host;
        var options = FixtureEndpoint.Options;
        var origin = $"https://{options.Address}:{options.Port}";
        using var http = app.GetTestClient();
        http.BaseAddress = new Uri(origin);
        WebSocket? socket = null;
        try
        {
            while (await Console.In.ReadLineAsync(ct) is { } line)
            {
                using var input = JsonDocument.Parse(line);
                var value = input.RootElement;
                object result;
                switch (value.GetProperty("op").GetString())
                {
                    case "http":
                        result = await BrowserRelay.ForwardAsync(http, value, ct);
                        break;
                    case "issue":
                        result = new { code = sessions.IssueCode().Code };
                        break;
                    case "pending":
                        var pending = sessions.State().Devices.Single();
                        if (pending.DeviceName != "Browser task check" || pending.Confirmation == null)
                            throw new InvalidDataException();
                        result = new { confirmation = pending.Confirmation };
                        break;
                    case "approve":
                        var approved = sessions.State().Devices.Single();
                        if (!sessions.Approve(approved.DeviceId, [TaskHostFixture.Channel]))
                            throw new InvalidDataException();
                        result = new { expires = sessions.State().Devices.Single().ExpiresAt.ToUnixTimeSeconds() };
                        break;
                    case "enable-host":
                        host.Enabled = true;
                        result = new { enabled = true };
                        break;
                    case "grant-tasks":
                        result = GrantTasks(sessions, value.TryGetProperty("scope", out var scope) ? scope.GetString() : "all");
                        break;
                    case "revoke-tasks":
                        var device = sessions.State().Devices.Single();
                        result = new { revoked = sessions.RevokeTasks(device.DeviceId) };
                        break;
                    case "lose-start-reply":
                        host.LoseStartReply = true;
                        result = new { enabled = true };
                        break;
                    case "lose-stop-reply":
                        host.LoseStopReply = true;
                        result = new { enabled = true };
                        break;
                    case "conflict-edit":
                        host.Conflict = true;
                        result = new { enabled = true };
                        break;
                    case "clear-conflict":
                        host.Conflict = false;
                        result = new { enabled = false };
                        break;
                    case "lose-edit-reply":
                        host.LoseEditReply = true;
                        result = new { enabled = true };
                        break;
                    case "state":
                        result = new
                        {
                            host.Starts, host.Stops, host.Edits, host.Probes, host.StartChecks, host.StopChecks,
                            host.OperationReads, host.ChannelReads, host.Revision, batch = host.Batch,
                            stoppedBatch = host.LastStop?.Batch, stoppedChannel = host.LastStop?.Channel
                        };
                        break;
                    case "connect" when socket == null:
                        var ws = app.GetTestServer().CreateWebSocketClient();
                        ws.ConfigureRequest = request =>
                        {
                            request.Headers.Origin = value.GetProperty("origin").GetString();
                            request.Headers.Cookie = value.GetProperty("cookie").GetString();
                        };
                        socket = await ws.ConnectAsync(new Uri(value.GetProperty("url").GetString()!), ct);
                        result = await BrowserRelay.ReceiveAsync(socket, ct);
                        break;
                    case "revoke-session" when socket != null:
                        var revoked = sessions.State().Devices.Single();
                        if (!sessions.Revoke(revoked.DeviceId)) throw new InvalidDataException();
                        result = await BrowserRelay.ReceiveAsync(socket, ct);
                        break;
                    case "stop":
                        if (sessions.State().Devices.Length != 0) throw new InvalidDataException();
                        return;
                    default:
                        throw new InvalidDataException();
                }
                Console.WriteLine(JsonSerializer.Serialize(result));
            }
            throw new EndOfStreamException();
        }
        finally { socket?.Dispose(); }
    }

    private static object GrantTasks(PairingSessionStore sessions, string? scope)
    {
        if (scope is not ("all" or "edit" or "start" or "stop" or "expiring")) throw new InvalidDataException();
        var start = scope is "all" or "start" or "expiring";
        var stop = scope is "all" or "stop";
        var expires = DateTimeOffset.UtcNow.AddSeconds(scope == "expiring" ? 9 : 300);
        var device = sessions.State().Devices.Single();
        var access = new WebTaskAccess(WebTaskAccess.CurrentVersion, FixtureEndpoint.Options.Workspace, device.DeviceId,
            FixtureEndpoint.Options.Epoch, Guid.NewGuid(), expires,
            start || stop ? [new(TaskHostFixture.Slot, TaskHostFixture.Channel, start, start, stop)] : [],
            scope is "all" or "edit" ? [new("daily", TaskHostFixture.Slot, TaskHostFixture.Channel,
                ["t1", "t2", "t3"], true, true, true)] : []);
        return new { granted = sessions.GrantTasks(device.DeviceId, access.ToUtf8()) };
    }

    private static BridgeGrant ProjectGrant(DeviceGrant grant) =>
        new(grant.DeviceId, grant.DeviceName, grant.Workspace, [.. grant.Channels], grant.ExpiresAt);
}
