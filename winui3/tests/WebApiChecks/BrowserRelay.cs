using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Yomori.Contracts;
using Yomori.Lan;
using Yomori.WebBridge;
using App = Microsoft.AspNetCore.Builder.WebApplication;

namespace WebApiChecks;

internal interface IBrowserRelay
{
    Task<BridgeResponse> ReadAsync(BridgeRequest request, DeviceGrant grant, CancellationToken ct);
    Task RunAsync(App app, PairingSessionStore sessions, TaskHostFixture host, CancellationToken ct);
}

// The Playwright parent owns both anonymous pipes. No HTTP control routes,
// listeners, persistent profiles or test credentials in command-line arguments.
internal sealed class BrowserRelay : IBrowserRelay
{
    internal BrowserRelay() { }

    internal static BrowserRelay? Create() => Console.IsInputRedirected && Console.IsOutputRedirected &&
        Environment.GetEnvironmentVariable("YOMORI_BROWSER_RELAY") == "1" ? new() : null;

    private long _sequence = 42;
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    // Synthetic Host replies pass through the real grant checks and projections,
    // including filtering AFTER each page of 50 raw records has been selected.
    public Task<BridgeResponse> ReadAsync(BridgeRequest request, DeviceGrant grant, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var cursor = new Cursor(request.Epoch, Interlocked.Read(ref _sequence));
        RunInfo Run(int i) => new(Guid.NewGuid(), $"batch-{i}", "slot-a", "done", _now.AddMinutes(-i),
            Channel: i is 0 or Protocol.PageSize ? "visible" : "hidden");
        if (request.Method == "snapshot")
        {
            var snapshot = new Snapshot(cursor, 1, true, new(1, false),
                [new("task-a", "浏览器任务", true, 1, null), new("task-b", "forbidden-task", true, 1, null)],
                [new("slot-a", "09:00", ["task-a", "task-b"], ["visible", "hidden"],
                    [new("visible", true, ["task-a"]), new("hidden", true, ["task-b"])])],
                null, Run(0), 0, false, null, TodayKey: "2027-01-01",
                Profile: new("v", "theme", false, false, false,
                    [new("visible", cursor.Sequence == 42 ? "初始通道" : "更新通道", true, ""),
                     new("hidden", "forbidden-channel", true, "")]));
            return Task.FromResult(new BridgeResponse(request.Id, "ok", Snapshot: WebProjection.Snapshot(snapshot, grant, _now)));
        }

        var page = Enumerable.Range(0, Protocol.PageSize + 1).Skip(request.Offset).Take(Protocol.PageSize);
        var more = request.Offset == 0;
        var reply = new Reply(request.Id, cursor);
        reply = request.Method switch
        {
            "changes" => reply with { Changes = request.Sequence < cursor.Sequence ? [new(cursor.Sequence, "refresh", null)] : [] },
            "history" => reply with { History = page.Select(Run).ToArray(), More = more },
            "activity" when request.Batch is "batch-0" or "batch-50" => reply with
            {
                Run = Run(request.Batch == "batch-0" ? 0 : Protocol.PageSize), ObjectId = request.Batch,
                Activity = page.Select(i => new ActivityInfo(i is 0 or Protocol.PageSize ? "visible" : "hidden", i,
                    i is 0 or Protocol.PageSize ? $"{request.Batch}-event-{i}" : "forbidden-event",
                    "done", _now.AddSeconds(-i), 10, 0, null)).ToArray(), More = more
            },
            _ => throw new InvalidOperationException("Unexpected browser read")
        };
        return Task.FromResult(HostReadBridge.ProjectReply(request, grant, reply));
    }

    public async Task RunAsync(App app, PairingSessionStore sessions, TaskHostFixture host, CancellationToken ct)
    {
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
                        result = await ForwardAsync(http, value, ct);
                        break;
                    case "issue":
                        result = new { code = sessions.IssueCode().Code };
                        break;
                    case "pending":
                        var device = sessions.State().Devices.Single();
                        if (device.DeviceName != "Browser check" || device.Confirmation == null) throw new InvalidDataException();
                        result = new { confirmation = device.Confirmation };
                        break;
                    case "approve":
                        if (!sessions.Approve(sessions.State().Devices.Single().DeviceId, ["visible"])) throw new InvalidDataException();
                        result = new { expires = sessions.State().Devices.Single().ExpiresAt.ToUnixTimeSeconds() };
                        break;
                    case "connect" when socket == null:
                        var ws = app.GetTestServer().CreateWebSocketClient();
                        ws.ConfigureRequest = request =>
                        {
                            request.Headers.Origin = value.GetProperty("origin").GetString();
                            request.Headers.Cookie = value.GetProperty("cookie").GetString();
                        };
                        socket = await ws.ConnectAsync(new Uri(value.GetProperty("url").GetString()!), ct);
                        result = await ReceiveAsync(socket, ct);
                        break;
                    case "advance" when socket != null:
                        Interlocked.Increment(ref _sequence);
                        result = await ReceiveAsync(socket, ct);
                        break;
                    case "revoke" when socket != null:
                        if (!sessions.Revoke(sessions.State().Devices.Single().DeviceId)) throw new InvalidDataException();
                        result = await ReceiveAsync(socket, ct);
                        break;
                    case "stop":
                        if (sessions.State().Devices.Length != 0) throw new InvalidDataException();
                        return;
                    default: throw new InvalidDataException();
                }
                Console.WriteLine(JsonSerializer.Serialize(result));
            }
            throw new EndOfStreamException();
        }
        finally { socket?.Dispose(); }
    }

    internal static async Task<object> ForwardAsync(HttpClient http, JsonElement value, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(new HttpMethod(value.GetProperty("method").GetString()!),
            value.GetProperty("target").GetString());
        if (value.GetProperty("body") is { ValueKind: JsonValueKind.String } body)
            request.Content = new ByteArrayContent(body.GetBytesFromBase64());
        foreach (var header in value.GetProperty("headers").EnumerateObject())
        {
            if (header.Name is "connection" or "content-length") continue;
            if (!request.Headers.TryAddWithoutValidation(header.Name, header.Value.GetString()))
                request.Content?.Headers.TryAddWithoutValidation(header.Name, header.Value.GetString());
        }
        using var response = await http.SendAsync(request, ct);
        var headers = response.Headers.Concat(response.Content.Headers).ToDictionary(h => h.Key.ToLowerInvariant(),
            h => h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) ? h.Value.Single() : string.Join(", ", h.Value));
        return new { status = (int)response.StatusCode, headers, body = await response.Content.ReadAsByteArrayAsync(ct) };
    }

    internal static async Task<object> ReceiveAsync(WebSocket socket, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        while (true)
        {
            var frame = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
            if (frame.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
                return new { close = (int)frame.CloseStatus!, reason = frame.CloseStatusDescription };
            }
            if (frame.MessageType != WebSocketMessageType.Text) throw new InvalidDataException();
            message.Write(buffer, 0, frame.Count);
            if (frame.EndOfMessage) return new { frame = message.ToArray() };
        }
    }
}
