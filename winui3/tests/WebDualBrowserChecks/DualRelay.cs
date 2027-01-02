// Select this relay in the linked WebApiChecks fixture. Its TestServer, pairing
// store, status, read authorization and production projection remain unchanged.
global using TaskBrowserRelay = WebDualBrowserChecks.DualRelay;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using WebApiChecks;
using Yomori.Contracts;
using Yomori.Lan;
using Yomori.WebBridge;
using App = Microsoft.AspNetCore.Builder.WebApplication;

namespace WebDualBrowserChecks;

internal sealed class DualRelay : IBrowserRelay
{
    internal static DualRelay Create() => Console.IsInputRedirected && Console.IsOutputRedirected
        ? new() : throw new InvalidOperationException("Requires browser harness");

    // Advance the Host calendar independently of the real UTC event-to-DOM clock.
    private static readonly DateOnly FirstDay = new(2027, 1, 1);
    private sealed record Update(long Sequence, DateTimeOffset At, DateOnly Day);
    private Update _current = new(42, DateTimeOffset.UtcNow, FirstDay);
    private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
    private static readonly string[] Sides = ["iris", "pine"];

    // Both devices always start with the same unfiltered Host data. The shared
    // batch has both channels. History alternates owners before 50-row paging.
    public Task<BridgeResponse> ReadAsync(BridgeRequest request, DeviceGrant grant, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var update = Volatile.Read(ref _current);
        var cursor = new Cursor(request.Epoch, update.Sequence);
        var slot = update.Day == FirstDay ? "morning" : "evening";
        var shared = new RunInfo(Guid.Empty, "shared", slot, "done", _start,
            Channels: Sides.Select(id => new ChannelRun(id, null, null, null, "done")).ToArray());
        if (request.Method == "snapshot")
        {
            string TaskId(string id) => $"{id}-task-{slot}";
            var snapshot = new Snapshot(cursor, 1, true, new(1, false),
                Sides.Select(id => new TaskInfo(TaskId(id), $"{id}-plan-{slot}", true, 1, null)).ToArray(),
                [new(slot, update.Day == FirstDay ? "09:00" : "18:30", Sides.Select(TaskId).ToArray(), Sides,
                    Sides.Select(id => new QueueInfo(id, true, [TaskId(id)])).ToArray())],
                null, shared, 0, false, null, TodayKey: update.Day.ToString("O"),
                Profile: new("v", "theme", false, false, false, Sides.Select(id =>
                    new ProfileChannel(id, $"{id}-view-{cursor.Sequence}", true, "")).ToArray()));
            return Task.FromResult(new BridgeResponse(request.Id, "ok", Snapshot: WebProjection.Snapshot(snapshot, grant, update.At)));
        }

        var history = Enumerable.Range(0, Protocol.PageSize + 2).Select(i => new RunInfo(Guid.Empty,
            $"{Sides[i % 2]}-batch-{i}", "slot", "done", _start.AddMinutes(-i), Channel: Sides[i % 2]));
        var reply = new Reply(request.Id, cursor);
        reply = request.Method switch
        {
            "changes" => reply with { Changes = request.Sequence < cursor.Sequence ? [new(cursor.Sequence, "refresh", null)] : [] },
            "history" => reply with
            {
                History = history.Skip(request.Offset).Take(Protocol.PageSize).ToArray(), More = request.Offset == 0
            },
            "activity" when request.Batch == shared.Batch => reply with
            {
                Run = shared, ObjectId = shared.Batch, Activity = Sides.Select((id, i) =>
                    new ActivityInfo(id, i, $"{id}-live-{cursor.Sequence}", "done", update.At, 1, 0, null)).ToArray()
            },
            "activity" => HistoryEvents(reply, history.Single(run => run.Batch == request.Batch), request.Offset),
            _ => throw new InvalidDataException()
        };
        return Task.FromResult(HostReadBridge.ProjectReply(request, grant, reply));
    }

    private Reply HistoryEvents(Reply reply, RunInfo run, int offset) => reply with
    {
        Run = run, ObjectId = run.Batch, More = offset == 0,
        Activity = Enumerable.Range(0, Protocol.PageSize + 1).Skip(offset).Take(Protocol.PageSize).Select(i =>
            new ActivityInfo(run.Channel, i, $"{run.Batch}-event-{i}", "done", run.Started.AddSeconds(i), 1, 0, null)).ToArray()
    };

    public async Task RunAsync(App app, PairingSessionStore sessions, TaskHostFixture host, CancellationToken ct)
    {
        using var http = app.GetTestClient();
        http.BaseAddress = new Uri(app.Urls.Single());
        var gate = new SendGate();
        var sockets = new Dictionary<string, WebSocket>();
        var devices = new Dictionary<string, Guid>();
        try
        {
            while (await Console.In.ReadLineAsync(ct) is { } line)
            {
                using var input = JsonDocument.Parse(line);
                var value = input.RootElement;
                var op = value.GetProperty("op").GetString();
                if (op == "stop")
                {
                    if (sessions.State().Devices.Length != 0) throw new InvalidDataException();
                    return;
                }
                var side = value.GetProperty("side").GetString()!;
                if (!Sides.Contains(side)) throw new InvalidDataException();
                object result = new { };
                switch (op)
                {
                    case "http":
                        result = await BrowserRelay.ForwardAsync(http, value, ct);
                        break;
                    case "issue":
                        result = new { code = sessions.IssueCode().Code };
                        break;
                    case "pending":
                        var pending = sessions.State().Devices.Single(d => d.Confirmation != null);
                        devices.Add(side, pending.DeviceId);
                        result = new { confirmation = pending.Confirmation };
                        break;
                    case "approve":
                        if (!sessions.Approve(devices[side], [side])) throw new InvalidDataException();
                        result = new { expires = sessions.State().Devices.Single(d => d.DeviceId == devices[side]).ExpiresAt.ToUnixTimeSeconds() };
                        break;
                    case "connect":
                        if (sockets.Remove(side, out var previous))
                        {
                            using (previous) await previous.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
                        }
                        var client = app.GetTestServer().CreateWebSocketClient();
                        client.ConfigureRequest = request =>
                        {
                            request.Headers.Origin = value.GetProperty("origin").GetString();
                            request.Headers.Cookie = value.GetProperty("cookie").GetString();
                            if (side == "iris") request.HttpContext.Items[typeof(SendGate)] = gate;
                        };
                        var url = new Uri(value.GetProperty("url").GetString()!);
                        sockets.Add(side, await client.ConnectAsync(url, ct));
                        result = await BrowserRelay.ReceiveAsync(sockets[side], ct);
                        break;
                    case "advance":
                    case "rollover":
                        var day = op == "rollover" ? _current.Day.AddDays(1) : _current.Day;
                        var next = new Update(_current.Sequence + 1, DateTimeOffset.UtcNow, day);
                        Volatile.Write(ref _current, next);
                        result = new { sequence = next.Sequence, at = next.At.ToUnixTimeMilliseconds() };
                        break;
                    case "arm": gate.Arm(); break;
                    case "blocked": await gate.WaitAsync(ct); break;
                    case "release": gate.Release(); break;
                    case "receive":
                        result = await BrowserRelay.ReceiveAsync(sockets[side], ct);
                        break;
                    case "revoke":
                        if (!sessions.Revoke(devices[side])) throw new InvalidDataException();
                        result = await BrowserRelay.ReceiveAsync(sockets[side], ct);
                        break;
                    default: throw new InvalidDataException();
                }
                Console.WriteLine(JsonSerializer.Serialize(result));
            }
            throw new EndOfStreamException();
        }
        finally
        {
            gate.Release();
            foreach (var socket in sockets.Values) socket.Dispose();
        }
    }
}
