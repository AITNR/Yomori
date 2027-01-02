using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.Web;

internal static partial class PipeChecks
{
    private static async Task WebAsync(LanEndpointOptions options, int parent, CancellationToken ct)
    {
        LocalPipe.RequireOrdinaryWebProcess();
        var name = ObservationWire.Name(options.Workspace, Server);
        using var control = Connect(name + ".Fixture");
        using var bridge = new LocalPipe.WebBridgePeer(parent, Path.GetFullPath("../webbridge/Yomori.WebBridge.exe", AppContext.BaseDirectory));
        await control.ConnectAsync(ct);
        bridge.Verify(control);
        var setup = await ObservationWire.ReadAsync<Setup>(control, ct);
        async Task StepAsync(string action, Guid id = default)
        {
            var step = new Step(action, id, _checks);
            await ObservationWire.WriteAsync(control, step, ct);
            Check(await ObservationWire.ReadAsync<Step>(control, ct) == step, "step-" + action);
        }

        using var client = new ObservationPipeClient(options, parent);
        if (setup.WithInput)
        {
            await InputWebAsync(client, options, setup.Cookie, action => StepAsync(action), ct);
            await StepAsync("done");
            return;
        }
        using (var stale = new ObservationPipeClient(options with { Epoch = Guid.NewGuid() }, parent))
            Check(!await stale.IsAvailableAsync(ct), "reject-stale-epoch");
        // Pin the correct image in a second process. First connect to the real Bridge
        // with this wrong PID, then to the second process which drops the handshake.
        var other = options with { Workspace = Guid.NewGuid() };
        var image = Path.GetFullPath("../webbridge/Yomori.WebBridge.exe", AppContext.BaseDirectory);
        using (var probe = Process.Start(new ProcessStartInfo(image)
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "--disconnect", other.Workspace.ToString(), Environment.ProcessId.ToString() }
        })!)
        {
            using var wrong = new ObservationPipeClient(options, probe.Id);
            Check(!await wrong.IsAvailableAsync(ct), "wrong-bridge-pid");
            using var interrupted = new ObservationPipeClient(other, probe.Id);
            Check(!await interrupted.IsAvailableAsync(ct), "probe-disconnected");
            await probe.WaitForExitAsync(ct);
            Check(probe.ExitCode == 0, "probe-ran");
        }
        Check(await client.IsAvailableAsync(ct) && !await client.IsAvailableAsync(new CancellationToken(true)), "probe");
        var peer = IPAddress.Parse(Peer);
        var token = setup.Cookie;
        Check(await client.BindAsync(setup.Pending, Guid.NewGuid(), peer, ct) == null, "pending-pairing");
        Check(await client.BindAsync(new string('0', 64), Guid.NewGuid(), peer, ct) == null, "unknown-pairing");
        Check(await client.BindAsync(token, Guid.NewGuid(), peer, default) == null, "missing-lifetime");
        Check(await client.BindAsync(token, Guid.Empty, peer, ct) == null, "missing-id");
        Check(await client.BindAsync(token, Guid.NewGuid(), IPAddress.Parse("192.168.20.6"), ct) == null, "wrong-network");
        Check(await client.BindAsync(token, Guid.NewGuid(), IPAddress.Loopback, ct) == null, "wrong-peer");
        await RawAsync(name, options, parent, bridge, token, ct);
        await StepAsync("clean");

        // Keep approval pending while another pipe attempts a bind with the same ID.
        // Interrupt the original WSS before approval. No offer, no source, no late result.
        using (var dropped = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var id = Guid.NewGuid();
            await using var hold = await client.BindAsync(token, id, peer, dropped.Token) ?? throw new InvalidDataException();
            Check(hold.Input == null && hold.Grant.DeviceId == setup.DeviceId && hold.Grant.Workspace == options.Workspace &&
                hold.Grant.Channels.SequenceEqual(["live", "hold", "wait-answer"]) && hold.Grant.Revoked.CanBeCanceled, "real-grant");
            var pending = hold.RequestOfferAsync("hold", ct);
            await StepAsync("pending", id);
            Check(await client.BindAsync(token, id, peer, ct) == null, "duplicate-bind");
            Check(await client.IsAvailableAsync(ct) && !pending.IsCompleted, "independent-pipe");
            dropped.Cancel();
            Check(await pending.WaitAsync(PromptStop, ct) == null && hold.Stopped.IsCancellationRequested, "drop-while-pending");
            await StepAsync("released");
        }

        var answer = Sdp(Peer, "recvonly");
        using (var dropped = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var id = Guid.NewGuid();
            await using var wait = await client.BindAsync(token, id, peer, dropped.Token) ?? throw new InvalidDataException();
            Check(await wait.RequestOfferAsync("wait-answer", ct) != null, "answer-offer");
            var accepting = wait.AcceptAnswerAsync(answer, ct);
            await StepAsync("answering", id);
            dropped.Cancel();
            Check(!await accepting.WaitAsync(PromptStop, ct) && wait.Stopped.IsCancellationRequested, "drop-while-answering");
            await StepAsync("answer-stopped");
            await StepAsync("released");
        }
        foreach (var bad in new[] { answer.Replace(Peer, Local), answer.Replace("a=mid:0", "a=mid:1"),
            answer.Replace("96", "97"), answer[..answer.IndexOf("a=candidate:", StringComparison.Ordinal)],
            answer.Replace("typ host", "typ relay"), answer.Replace("recvonly", "sendrecv"), new string('a', 32769) })
        {
            await using var attempt = await client.BindAsync(token, Guid.NewGuid(), peer, ct) ?? throw new InvalidDataException();
            Check(await attempt.RequestOfferAsync("live", ct) == Sdp(Local, "sendonly"), "paired-offer");
            Check(!await attempt.AcceptAnswerAsync(bad, ct) && attempt.Stopped.IsCancellationRequested, "rejected-answer");
            await StepAsync("released");
        }

        await MaskedPipeAsync(client, options, parent, bridge, token, action => StepAsync(action), ct);

        // A real WSS handler, using only an in-memory ASP.NET test server. A second idle
        // binding proves a revocation reaches both connections without any further calls.
        await using var idle = await client.BindAsync(token, Guid.NewGuid(), peer, ct) ?? throw new InvalidDataException();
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
            request.HttpContext.Connection.RemoteIpAddress = peer;
            request.Headers.Origin = "https://" + Local + ":8443";
            request.Headers.Cookie = "fixture=" + token;
        };
        using var socket = await browser.ConnectAsync(new Uri("wss://" + Local + ":8443/api/v1/observation"), ct);
        Task Send(object data) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(data), WebSocketMessageType.Text, true, ct);
        async Task<JsonElement> Receive(string expected)
        {
            byte[] buffer = new byte[65536];
            var result = await socket.ReceiveAsync(buffer, ct);
            Check(result.MessageType == WebSocketMessageType.Text && result.EndOfMessage, "text-frame");
            var obj = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, result.Count));
            Check(obj.GetProperty("type").GetString() == expected && obj.EnumerateObject().Count() == (expected == "offer" ? 3 : 1),
                "no-pipe-fields-" + expected);
            return obj;
        }
        await Send(new { type = "request", channelId = "live" });
        var offer = await Receive("offer");
        Check(offer.GetProperty("offerSdp").GetString() == Sdp(Local, "sendonly") &&
            offer.GetProperty("peerAddress").GetString() == Peer, "offer-peer");
        await Send(new { type = "answer", answerSdp = answer });
        await Receive("ready");
        await StepAsync("streaming");
        await Send(new { type = "frame", rtpTimestamp = 1 });
        await Send(new { type = "heartbeat" });
        await Receive("heartbeat");
        await StepAsync("unknown");
        await Send(new { type = "frame", rtpTimestamp = uint.MaxValue });
        await StepAsync("ack");
        await StepAsync("revoke");
        var closed = await socket.ReceiveAsync(new byte[256], ct).WaitAsync(PromptStop, ct);
        Check(closed.MessageType == WebSocketMessageType.Close && closed.CloseStatusDescription == "closed", "wss-closed");
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = idle.Stopped.Register(() => stopped.TrySetResult());
        await stopped.Task.WaitAsync(PromptStop, ct);
        Check(idle.Grant.Revoked.IsCancellationRequested && !await idle.HeartbeatAsync(ct), "idle-revoked");
        await StepAsync("released");
        Check(await client.BindAsync(token, Guid.NewGuid(), peer, ct) == null, "revoked-reconnect");
        await app.StopAsync(ct);
        await StepAsync("done");
    }
}
