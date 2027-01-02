using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.Web;

internal static partial class PipeChecks
{
    private static async Task MaskedStepAsync(Platform media, string step, CancellationToken ct)
    {
        if (step.StartsWith("masked-begin-", StringComparison.Ordinal))
        {
            Check(media.Probe == null, "no-overlapping-probes");
            media.Probe = new(media, step["masked-begin-".Length..]);
            return;
        }
        var probe = media.Probe!;
        switch (step)
        {
            case "masked-preparing": await probe.Preparing.Task.WaitAsync(PromptStop, ct); break;
            case "masked-confirming": await probe.Confirming.Task.WaitAsync(PromptStop, ct); break;
            case "masked-verified":
                Check(probe.Prepares == 1 && probe.Confirms == 0 && probe.Reads == 0 && probe.Sends == 0,
                    "transport-only-no-frames");
                break;
            case "masked-playing": await probe.Sent.Task.WaitAsync(PromptStop, ct); break;
            default:
                Check(await media.Completed.Reader.ReadAsync(ct).AsTask().WaitAsync(PromptStop, ct), "masked-cleanup");
                var expected = step switch
                {
                    "masked-invalid" => (0, 0, 0),
                    "masked-prepared" => (1, 0, 0),
                    "masked-refused" => (1, 1, 0),
                    "masked-success" => (1, 1, 1),
                    _ => throw new InvalidDataException()
                };
                Check((probe.Prepares, probe.Confirms, probe.Sends) == expected && probe.Fallbacks == 0 &&
                    (probe.Sends != 0 || probe.Reads == 0) && probe.Releases == 1 && media.Releases == media.Opens * 2 &&
                    (!probe.NativeStop.CanBeCanceled || probe.NativeStop.IsCancellationRequested), "masked-release-" + step);
                media.Probe = null;
                break;
        }
    }

    private static async Task MaskedPipeAsync(ObservationPipeClient client, LanEndpointOptions options, int parent,
        LocalPipe.WebBridgePeer bridge, string cookie, Func<string, Task> step, CancellationToken ct)
    {
        var hello = new ObservationHello(options.Workspace, options.Epoch, ObservationWire.Version,
            LocalPipe.Build, Environment.ProcessId, parent);
        Guid previous = Guid.Empty;
        foreach (var variant in new[] { "answer", "invalid", "early", "stale", "sequence", "extra", "zero", "high", "frame", "heartbeat", "input", "eof" })
        {
            await step("masked-begin-direct");
            using var pipe = Connect(ObservationWire.Name(options.Workspace, Server));
            await pipe.ConnectAsync(ct);
            bridge.Verify(pipe);
            await ObservationWire.WriteAsync(pipe, hello, ct);
            Check(await ObservationWire.ReadAsync<ObservationHello>(pipe, ct) == hello, "masked-peer");
            await ObservationWire.WriteAsync(pipe, new ObservationBind(Guid.NewGuid(), cookie, Peer), ct);
            var binding = (await ObservationWire.ReadAsync<ObservationGrant>(pipe, ct)).Binding;
            Check(binding != Guid.Empty && binding != previous, "masked-fresh-binding");
            await ObservationWire.WriteAsync(pipe, new ObservationMessage(binding, 1, "request", "live"), ct);
            Check(await ObservationWire.ReadAsync<ObservationMessage>(pipe, ct) == new ObservationMessage(binding, 1, "offer", MaskedOffer),
                "masked-original-offer");
            var prepare = new ObservationMessage(binding, 2, "prepare", MaskedAnswer);
            await ObservationWire.WriteAsync(pipe, variant switch
            {
                "answer" => prepare with { Type = "answer" },
                "invalid" => prepare with { Value = MaskedAnswer + "a=candidate:1 1 udp 1 hidden.local 1234 typ host\r\n" },
                "early" => new ObservationMessage(binding, 2, "confirm", Port: Selected),
                _ => prepare
            }, ct);
            bool prepared = variant is not ("answer" or "invalid" or "early");
            if (prepared)
            {
                Check(await ObservationWire.ReadAsync<ObservationMessage>(pipe, ct) == new ObservationMessage(binding, 2, "verify"),
                    "masked-verify-without-endpoint");
                if (variant == "eof") pipe.Dispose();
                else
                {
                    var confirm = new ObservationMessage(binding, 3, "confirm", Port: Selected);
                    await ObservationWire.WriteAsync(pipe, variant switch
                    {
                        "stale" => confirm with { Binding = previous },
                        "sequence" => confirm with { Sequence = 2 },
                        "extra" => confirm with { Timestamp = 123 },
                        "zero" => confirm with { Port = 0 },
                        "high" => confirm with { Port = 65536 },
                        "frame" => new ObservationMessage(binding, 3, "frame", Timestamp: 123),
                        "heartbeat" => new ObservationMessage(binding, 3, "heartbeat"),
                        "input" => new ObservationMessage(binding, 3, "inputRequest", "left", 123, 0, false),
                        _ => throw new InvalidOperationException()
                    }, ct);
                }
            }
            if (variant != "eof") await ClosedAsync(pipe, ct);
            await step(prepared ? "masked-prepared" : "masked-invalid");
            previous = binding;
        }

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
            request.Headers.Cookie = "fixture" + "=" + cookie;
        };
        foreach (var scenario in new[] { "reject", "pending-prepare", "pending-confirm", "wrong", "premature-frame", "success" })
        {
            await step("masked-begin-" + scenario);
            using var socket = await browser.ConnectAsync(new Uri("wss://" + Local + ":8443/api/v1/observation"), ct);
            Task Send(object data) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(data), WebSocketMessageType.Text, true, ct);
            async Task Expect(string expected)
            {
                var buffer = new byte[65536];
                var result = await socket.ReceiveAsync(buffer, ct).WaitAsync(PromptStop, ct);
                if (expected == "close")
                {
                    Check(result.MessageType == WebSocketMessageType.Close && result.CloseStatusDescription == "closed", "masked-closed");
                    return;
                }
                Check(result.MessageType == WebSocketMessageType.Text && result.EndOfMessage, "masked-text");
                var data = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, result.Count));
                Check(data.GetProperty("type").GetString() == expected && data.EnumerateObject().Count() == (expected == "offer" ? 3 : 1) &&
                    (expected != "offer" || data.GetProperty("offerSdp").GetString() == MaskedOffer &&
                        data.GetProperty("peerAddress").GetString() == Peer), "masked-browser-" + expected);
            }
            await Send(new { type = "request", channelId = "live" });
            await Expect("offer");
            await Send(new { type = "answer", answerSdp = MaskedAnswer });
            if (scenario == "pending-prepare")
            {
                await step("masked-preparing");
                await Send(new { type = "confirm", port = Selected });
            }
            else if (scenario != "reject")
            {
                await Expect("verify");
                await step("masked-verified");
                if (scenario == "premature-frame") await Send(new { type = "frame", rtpTimestamp = 123 });
                else await Send(new { type = "confirm", port = scenario == "wrong" ? Selected + 1 : Selected });
                if (scenario == "pending-confirm")
                {
                    await step("masked-confirming");
                    await Send(new { type = "confirm", port = Selected });
                }
                if (scenario == "success")
                {
                    await Expect("ready");
                    await step("masked-playing");
                    await Send(new { type = "frame", rtpTimestamp = 123 });
                    await Send(new { type = "heartbeat" });
                    await Expect("heartbeat");
                    await Send(new { type = "stop" });
                }
            }
            await Expect("close");
            await step(scenario switch
            {
                "wrong" or "pending-confirm" => "masked-refused",
                "success" => "masked-success",
                _ => "masked-prepared"
            });
        }
        await app.StopAsync(ct);
    }
}
