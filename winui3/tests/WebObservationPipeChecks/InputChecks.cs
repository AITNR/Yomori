using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.Web;

internal static partial class PipeChecks
{
    private static void InputShapes()
    {
        const string request = """{"type":"inputRequest","rtpTimestamp":0,"mode":"key","key":65,"shift":true}""";
        const string action = """{"type":"inputAction","operation":"11111111-1111-1111-1111-111111111111","sequence":1,"rtpTimestamp":1,"action":"tap","x":0,"y":1}""";
        static ObservationMessage? Parse(string raw) => ObservationProtocol.Parse(Encoding.UTF8.GetBytes(raw)).Input;
        Check(Parse(request) is { Value: "key", Key: 65, Shift: true, Timestamp: 0 } &&
            Parse(action) is { Value: "tap", Step: 1, X: 0, Y: 1 } && Parse("""{"type":"inputStop"}""")!.InputCommand,
            "exact-input-shapes");
        foreach (var invalid in new[]
        {
            request.Replace("65", "16"), request.Replace("65", "0"), request.Replace("true", "1"),
            request.Replace("65", "0").Replace(":\"key\"", ":\"relative\""), request.Replace("65", "65.1"),
            request.Replace(":0,", ":4294967296,"), request.Replace(":0,", ":-1,"),
            request[..^1] + ",\"target\":1}", request[..^1] + ",\"k\\u0065y\":65}",
            action.Replace("11111111-1111-1111-1111-111111111111", Guid.Empty.ToString()), action.Replace("sequence\":1", "sequence\":0"),
            action.Replace("tap", "down"), action.Replace("x\":0", "x\":-1"), action.Replace("y\":1", "y\":1e4096"),
            action.Replace("tap", "relative").Replace("x\":0", "x\":0.5"),
            action.Replace("tap", "relative").Replace("y\":1", "y\":2049"),
            action.Replace("tap", "relative").Replace("y\":1", "y\":0"),
            """{"type":"inputStop","operation":"other"}""", """{"type":"inputApproved"}"""
        })
        {
            bool rejected = false;
            try { Parse(invalid); }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or FormatException or KeyNotFoundException)
            { rejected = true; }
            Check(rejected, "invalid-input-shape");
        }
        var command = Parse(request)!;
        Check(!(command with { Ok = true }).InputCommand && !(command with { Operation = Guid.NewGuid() }).InputCommand &&
            !(command with { X = 0 }).InputCommand && !(command with { Shift = null }).InputCommand &&
            !(command with { Key = 0, Value = "relative" }).InputCommand, "wire-rejects-mixed-input-fields");
    }

    private static async Task InputWebAsync(ObservationPipeClient client, LanEndpointOptions options, string cookie,
        Func<string, Task> step, CancellationToken ct)
    {
        InputShapes();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IObservationService>(client);
        await using var app = builder.Build();
        app.UseWebSockets();
        app.MapObservationRoutes("fixture", options, (local, remote) => LanEndpoint.Allows(IPAddress.Parse(Local), 24, local, remote));
        await app.StartAsync(ct);
        var browser = app.GetTestServer().CreateWebSocketClient();
        browser.ConfigureRequest = request =>
        {
            request.HttpContext.Connection.LocalIpAddress = IPAddress.Parse(Local);
            request.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse(Peer);
            request.Headers.Origin = "https://" + Local + ":8443";
            request.Headers.Cookie = "fixture=" + cookie;
        };
        WebSocket socket = null!;
        uint stamp = 0;
        Guid operation = default;
        Task Send(object data) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(data), WebSocketMessageType.Text, true, ct);
        async Task<JsonElement> Receive(string type, int fields = 1)
        {
            var buffer = new byte[65536];
            var read = await socket.ReceiveAsync(buffer, ct).WaitAsync(PromptStop, ct);
            Check(read.MessageType == WebSocketMessageType.Text && read.EndOfMessage, "input-text-" + type);
            var reply = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, read.Count));
            Check(reply.GetProperty("type").GetString() == type && reply.EnumerateObject().Count() == fields, "input-shape-" + type);
            return reply;
        }
        async Task Open()
        {
            socket = await browser.ConnectAsync(new Uri("wss://" + Local + ":8443/api/v1/observation"), ct);
            await Send(new { type = "request", channelId = "live" });
            await Receive("offer", 3);
            await Send(new { type = "answer", answerSdp = Sdp(Peer, "recvonly") });
            await Receive("ready");
            await step("first");
            stamp = uint.MaxValue;
            await Send(new { type = "frame", rtpTimestamp = stamp });
        }
        async Task Closed(bool frozen = false)
        {
            var read = await socket.ReceiveAsync(new byte[256], ct).WaitAsync(PromptStop, ct);
            Check(read.MessageType == WebSocketMessageType.Close && read.CloseStatusDescription == "closed", "input-close");
            socket.Dispose();
            await step(frozen ? "frozen-close" : "released");
        }
        async Task Frame()
        {
            await step("publish");
            await Send(new { type = "frame", rtpTimestamp = ++stamp });
        }
        Task Request(string mode = "left") => Send(new { type = "inputRequest", rtpTimestamp = stamp, mode,
            key = mode == "key" ? 65 : 0, shift = mode == "key" });
        async Task Approved()
        {
            await step("approve");
            var approved = await Receive("inputApproved", 2);
            var id = approved.GetProperty("operation").GetGuid();
            Check(id != default && id != operation, "fresh-operation");
            operation = id;
        }
        async Task Start(string mode = "left")
        {
            await Frame();
            await Request(mode);
            await step("review");
            await Approved();
        }
        async Task Action(string action, int sequence, double x, double y, bool ok = true, bool fresh = true)
        {
            if (fresh) await Frame();
            await Send(new { type = "inputAction", operation, sequence, rtpTimestamp = stamp, action, x, y });
            var result = await Receive("inputResult", 4);
            Check(result.GetProperty("operation").GetGuid() == operation && result.GetProperty("sequence").GetInt32() == sequence &&
                result.GetProperty("ok").GetBoolean() == ok, "action-result-" + action);
        }
        async Task Stopped(bool released = true)
        {
            var response = await Receive("inputStopped", 2);
            Check(response.GetProperty("released").GetBoolean() == released, "exact-stop-result");
        }

        // No previous stop exists. An expired RTP reference and a declined Host prepare
        // must each permit another request on the original WSS without a desktop prompt.
        await Open();
        await step("age");
        await Request();
        await Receive("inputDenied");
        await Stopped();
        await step("reject");
        await Frame();
        await Request();
        await Receive("inputDenied");
        await Stopped();
        await step("no-occupancy");
        await Frame();
        await Request();
        await step("review");
        await Send(new { type = "heartbeat" });
        await Receive("heartbeat");
        await Frame();
        await step("ack-pending");
        await Send(new { type = "inputStop" });
        await Receive("inputDenied");
        await Stopped();
        await step("cancelled");
        await Frame();
        await Request();
        await step("review");
        await step("deny");
        await Receive("inputDenied");
        await Stopped();
        await Start();
        await Action("tap", 1, .5, .5, ok: false, fresh: false);
        await Stopped();
        await Start();
        await Action("tap", 1, .5, .5);
        await Stopped();
        await step("click");
        await Start("key");
        await Action("begin", 1, 0, 0);
        await Action("update", 2, 0, 0);
        await Action("end", 3, 0, 0);
        await Stopped();
        await step("keys");
        await Start("relative");
        await Action("relative", 1, -2048, 1);
        await Stopped();
        await step("relative");
        await Start("key");
        await Action("begin", 1, 0, 0);
        await step("desktop-stop");
        await Stopped();
        await step("keys");
        await Start();
        await Action("begin", 1, .5, .5);
        await Send(new { type = "inputStop" });
        await Stopped();
        await step("click");
        await Send(new { type = "stop" });
        await Closed();

        await Open();
        await Request();
        await step("review");
        await Send(new { type = "inputAction", operation, sequence = 1, rtpTimestamp = stamp, action = "tap", x = .5, y = .5 });
        await Closed();
        await step("cancelled");

        await Open();
        await Send(new { type = "inputRequest", rtpTimestamp = stamp, mode = "left", key = 0, shift = false, channel = "live" });
        await Closed();

        await Open();
        await Start("key");
        await Action("begin", 1, 0, 0);
        await Send(new { type = "stop" });
        await Closed();
        await step("keys");

        // Bypass the WSS adapter. The trusted pipe also rejects a pending action,
        // invalidates that exact prompt and discards a late positive desktop decision.
        await using (var raw = await client.BindAsync(cookie, Guid.NewGuid(), IPAddress.Parse(Peer), ct)
            ?? throw new InvalidDataException())
        {
            Check(raw.Input != null && await raw.RequestOfferAsync("live", ct) != null &&
                await raw.AcceptAnswerAsync(Sdp(Peer, "recvonly"), ct), "raw-input-ready");
            await step("first");
            await raw.AcknowledgeAsync(uint.MaxValue, Stopwatch.GetTimestamp(), ct);
            await raw.Input!.SubmitAsync(new(default, 0, "inputRequest", "left", uint.MaxValue, 0, false), ct);
            await step("review");
            bool refused = false;
            try
            {
                await raw.Input.SubmitAsync(new(default, 0, "inputAction", "tap", uint.MaxValue,
                    Operation: operation, Step: 1, X: .5, Y: .5), ct);
            }
            catch (InvalidDataException) { refused = raw.Stopped.IsCancellationRequested; }
            Check(refused, "raw-pending-action-rejected");
        }
        await step("released");
        await step("cancelled");

        await Open();
        await Start();
        await step("fail-release");
        await Action("tap", 1, .5, .5, ok: false);
        await Stopped(released: false);
        await step("frozen");
        await Frame();
        await Request();
        await Closed(frozen: true);
        await app.StopAsync(ct);
    }
}
