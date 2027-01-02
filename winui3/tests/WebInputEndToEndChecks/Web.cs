using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.Web;

internal static partial class Checks
{
    private static async Task WebAsync(Run run, int parent, CancellationToken ct)
    {
        LocalPipe.RequireOrdinaryWebProcess();
        using var control = Connect(run.Control("web"));
        using var bridge = new LocalPipe.WebBridgePeer(parent, BridgeImage);
        await control.ConnectAsync(ct);
        bridge.Verify(control);
        var session = await ObservationWire.ReadAsync<Session>(control, ct);
        var options = run.Options;
        var local = IPAddress.Parse(Local);
        var peer = IPAddress.Parse(Peer);
        const string cookieName = "fixture";
        using var client = new ObservationPipeClient(options, parent);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IObservationService>(client);
        await using var app = builder.Build();
        app.UseWebSockets();
        app.MapObservationRoutes(cookieName, options, (here, remote) => LanEndpoint.Allows(local, 24, here, remote));
        await app.StartAsync(ct);
        var browser = app.GetTestServer().CreateWebSocketClient();
        browser.ConfigureRequest = request =>
        {
            request.HttpContext.Connection.LocalIpAddress = local;
            request.HttpContext.Connection.RemoteIpAddress = peer;
            request.Headers.Origin = "https://" + Local + ":8443";
            request.Headers.Cookie = string.Concat(cookieName, "=", session.Cookie);
        };
        using var socket = await browser.ConnectAsync(new Uri("wss://" + Local + ":8443/api/v1/observation"), ct);
        var operations = new HashSet<Guid>();
        Guid operation = default;
        uint stamp = 0;
        async Task<Step> StepAsync(string name, int ms = 0)
        {
            var step = new Step(name, ms, operation, WebChecks: _checks);
            await ObservationWire.WriteAsync(control, step, ct);
            var reply = await ObservationWire.ReadAsync<Step>(control, ct);
            Check(reply == (step with { Stamp = reply.Stamp }), "fixture checkpoint " + name);
            return reply;
        }
        Task Send(object message) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, ct);
        async Task<JsonElement> Receive(string type, int fields = 1)
        {
            var buffer = new byte[65536];
            var read = await socket.ReceiveAsync(buffer, ct).WaitAsync(Timeout, ct);
            Check(read.MessageType == WebSocketMessageType.Text && read.EndOfMessage, "WSS " + type);
            var reply = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, read.Count));
            Check(reply.GetProperty("type").GetString() == type && reply.EnumerateObject().Count() == fields,
                "closed response shape " + type);
            return reply;
        }
        async Task Frame(int advance = 10, bool acknowledge = true)
        {
            stamp = (await StepAsync("frame", advance)).Stamp;
            if (acknowledge) await Send(new { type = "frame", rtpTimestamp = stamp });
        }
        Task Request(bool chord = false) => Send(new { type = "inputRequest", rtpTimestamp = stamp,
            mode = chord ? "key" : "left", key = chord ? 65 : 0, shift = chord });
        async Task Approve(bool chord = false)
        {
            await Frame();
            await Request(chord);
            await StepAsync("approve");
            operation = (await Receive("inputApproved", 2)).GetProperty("operation").GetGuid();
            Check(operation != Guid.Empty && operations.Add(operation), "fresh W5 operation");
            await StepAsync("approved");
        }
        async Task Action(string action, int sequence, double x = 0, double y = 0, bool ok = true)
        {
            await Send(new { type = "inputAction", operation, sequence, rtpTimestamp = stamp, action, x, y });
            var result = await Receive("inputResult", 4);
            Check(result.GetProperty("operation").GetGuid() == operation && result.GetProperty("sequence").GetInt32() == sequence &&
                result.GetProperty("ok").GetBoolean() == ok, "correlated action receipt " + action);
        }
        async Task Stopped(bool released = true) =>
            Check((await Receive("inputStopped", 2)).GetProperty("released").GetBoolean() == released, "actual release result");
        async Task Denied()
        {
            await Receive("inputDenied");
            await Stopped();
            await StepAsync("idle");
        }

        await Send(new { type = "request", channelId = ChannelId });
        await StepAsync("observe");
        var offer = await Receive("offer", 3);
        Check(offer.GetProperty("offerSdp").GetString() == Sdp(Local, "sendonly") &&
            offer.GetProperty("peerAddress").GetString() == Peer, "explicit IPv4 video-only offer");
        await Send(new { type = "answer", answerSdp = Sdp(Peer, "recvonly") });
        await Receive("ready");

        if (run.Scenario == "disconnect")
        {
            await Frame(acknowledge: false);
            await Request(); // A published frame without a browser presentation receipt is insufficient.
            await Denied();
            await StepAsync("reject");
            await Frame();
            await Request(); // Host no longer has the original focused viewer.
            await Denied();
            await Frame();
            await Request();
            await StepAsync("deny");
            await Denied();

            await Approve();
            await Send(new { type = "frame", rtpTimestamp = stamp }); // acknowledgement cannot revive consumed evidence
            await Action("tap", 1, .5, .5, ok: false);
            await Stopped();
            await StepAsync("idle");
            await Approve();
            await Frame();
            await Action("tap", 1, .5, 0, ok: false); // non-client title bar
            await Stopped();
            await StepAsync("idle");
            await Approve();
            await Frame();
            await Action("tap", 1, .5, .5);
            await Stopped();
            await StepAsync("click");

            await Approve();
            await Frame();
            await Action("begin", 1, .5, .5);
            await Send(new { type = "frame", rtpTimestamp = stamp });
            await Action("update", 2, .75, .75, ok: false);
            await Stopped();
            await StepAsync("replay");

            // A 960 x 640 frame, client offset (8,31), 144 DPI, negative monitor origin.
            // Two stationary pulses span 500 ms, beyond the first frame's 350 ms limit.
            await Approve();
            await Frame();
            await Action("begin", 1, 8d / 959, 31d / 639);
            await StepAsync("hold");
            for (int sequence = 2; sequence <= 3; sequence++)
            {
                await Frame(250);
                await Action("update", sequence, 8d / 959, 31d / 639);
                await StepAsync("pulse");
            }
            await Frame();
            await Action("update", 4, 951d / 959, 631d / 639);
            await Frame();
            await Action("end", 5, 951d / 959, 631d / 639);
            await Stopped();
            await StepAsync("drag");
        }

        await Approve(chord: true);
        await Frame();
        await Action("begin", 1);
        await StepAsync("chord");
        switch (run.Scenario)
        {
            case "disconnect":
                // No inputStop or observation stop. End the transport with the chord held.
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", ct);
                break;
            case "revoke": await StepAsync("revoke"); break;
            case "unknown":
                await Send(new { type = "inputStop" });
                await Stopped(released: false);
                await StepAsync("frozen");
                await Frame();
                await Request(); // A fresh presentation cannot unfreeze an unconfirmed release.
                break;
        }
        var closed = await socket.ReceiveAsync(new byte[256], ct).WaitAsync(Timeout, ct);
        Check(closed.MessageType == WebSocketMessageType.Close && closed.CloseStatusDescription == "closed", "WSS closed");
        await StepAsync("done");
        await app.StopAsync(ct);
    }
}
