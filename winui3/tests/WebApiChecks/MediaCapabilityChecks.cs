using System.Net;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Net.Http.Headers;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.Web;
using Yomori.WebBridge;
using App = Microsoft.AspNetCore.Builder.WebApplication;

namespace WebApiChecks;

internal static class MediaCapabilityChecks
{
    internal sealed class NoCapture : IObservationService
    {
        public ValueTask<IObservationConnection?> BindAsync(string cookie, Guid connectionId, IPAddress peerAddress,
            CancellationToken disconnected) => throw new InvalidOperationException("Reading capabilities opened a binding");
    }

    internal static async Task RunAsync(App app, BridgeClient bridge, Action<bool, string> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var endpoint = FixtureEndpoint.Options;
        var sessions = bridge.Sessions;
        var observations = new LanObservationApproval(endpoint, sessions);
        var inputs = new LanInputApproval(endpoint, sessions);
        bool observationReady = true, inputReady = true;
        var projection = new BridgeMediaProjection(endpoint, sessions, observations, inputs,
            () => observationReady, () => inputReady);
        bridge.Media = projection;
        var origin = new UriBuilder(Uri.UriSchemeHttps, endpoint.Address, endpoint.Port).Uri;
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri(origin, "/api/v1/");
        var observe = JsonNode.Parse("""{"observation":{"enabled":true}}""");
        var both = JsonNode.Parse("""{"observation":{"enabled":true},"input":{"enabled":true}}""");
        static string Cookie(PairingTicket ticket) => new CookieHeaderValue("yomori_lan_session", ticket.Token).ToString();
        PairingTicket Pair() => sessions.Exchange(sessions.IssueCode().Code!, "private-fixture-name")!;
        Guid Approve(params string[] channels)
        {
            var id = sessions.State().Devices.Single(d => d.Confirmation != null).DeviceId;
            check(sessions.Approve(id, channels), "approve fixture for capability checks");
            return id;
        }
        async Task<JsonNode> Read(string path, PairingTicket? ticket = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (ticket != null) request.Headers.Add("Cookie", Cookie(ticket));
            using var response = await client.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(ct);
            check(!body.Contains("private-fixture") && !body.Contains("deviceId") && !body.Contains("reviewId") &&
                !body.Contains("targetGeneration") && !body.Contains("media"), "no owner or approval metadata in " + path);
            return JsonNode.Parse(body)!;
        }
        static bool Absent(JsonNode value) => !value.ToJsonString().Contains("capabilities", StringComparison.OrdinalIgnoreCase);
        static Task<bool> NoStop(Guid _) => throw new InvalidOperationException("unexpected owner stop");

        try
        {
            var ticket = Pair();
            var id = Approve("channel-a", "channel-b");
            var baseline = await Read("overview", ticket);
            check(Absent(baseline) && (await Read("status", ticket)).AsObject().Count == 3,
                "binding missing keeps the previous status and snapshot shapes");
            check(observations.Bind(NoStop, true, true, true) && inputs.Bind(NoStop, true, true, true), "bind inert owners");
            check(inputs.Handle(new("input-enable")).Accepted && Absent(await Read("status", ticket)) &&
                JsonNode.DeepEquals(baseline, await Read("overview", ticket)), "input alone confers no observation or input");
            check(observations.Handle(new("observation-enable")).Accepted, "allow observation requests");
            var pending = Pair();
            check(Absent(await Read("status")) && Absent(await Read("status", pending)), "anonymous and pending see no flags");
            var local = Approve("", "local", "invalid channel");
            check(Absent(await Read("status", pending)) && Absent(await Read("overview", pending)), "no remote scope for local-only grant");
            sessions.Revoke(local);

            observationReady = false;
            check(Absent(await Read("overview", ticket)), "observation verification failure suppresses both capabilities");
            observationReady = true;
            inputReady = false;
            check(JsonNode.DeepEquals((await Read("status", ticket))["capabilities"], observe), "independent input readiness required");
            inputReady = true;
            var status = await Read("status", ticket);
            var enabled = await Read("overview", ticket);
            check(status.AsObject().Count == 4 && JsonNode.DeepEquals(status["capabilities"], both) &&
                JsonNode.DeepEquals(enabled["capabilities"], both) && JsonNode.DeepEquals(enabled["channels"]![0]!["capabilities"], both) &&
                Absent(enabled["channels"]![1]!), "paired status and online authorized channels only");
            check(Absent(await Read("today", ticket)) && Absent(await Read("permissions", ticket)), "read and task roles stay separate");

            var request = new BridgeRequest(Guid.NewGuid(), "snapshot", ticket.Token);
            var response = await bridge.CallAsync(request, ct);
            var media = app.Services.GetRequiredService<WebMediaProjection>();
            var raw = response with { Media = null };
            using (var wire = new MemoryStream())
            {
                await LocalPipe.WriteAsync(wire, response, ct);
                wire.Position = 0;
                var received = await LocalPipe.ReadAsync<BridgeResponse>(wire, ct);
                check(received.Media == response.Media && received.Snapshot!.Capabilities == null &&
                    media.Snapshot(received).Channels is [{ Capabilities.Input.Enabled: true }, { Capabilities: null }],
                    "strict Bridge transport preserves scope independently of the read-only snapshot");
            }
            check(new WebMediaProjection(endpoint).Snapshot(response) == raw.Snapshot &&
                media.Scope(response with { Media = response.Media! with { Epoch = Guid.NewGuid() } }) == null &&
                media.Scope(response with { Media = response.Media! with { DeviceId = Guid.NewGuid() } }) == null &&
                media.Scope(response with { Grant = response.Grant! with { ExpiresAt = DateTimeOffset.UnixEpoch } }) == null,
                "missing Web service, wrong epoch, wrong pairing and expiry fail closed");
            var limited = media.Snapshot(response with { Grant = response.Grant! with { Channels = ["channel-b"] } });
            check(limited.Capabilities == null && limited.Channels.All(c => c.Capabilities == null), "no capabilities outside the exact grant");
            var disabled = media.Snapshot(response with { Snapshot = response.Snapshot! with
                { Channels = [response.Snapshot.Channels[0] with { Enabled = false }] } });
            check(disabled.Capabilities == null && disabled.Channels[0].Capabilities == null, "disabled channel stays unavailable");
            var embedded = media.Snapshot(raw with { Snapshot = media.Snapshot(response) });
            check(embedded.Capabilities == null && embedded.Channels.All(c => c.Capabilities == null),
                "embedded snapshot flags cannot replace a trusted Bridge decision");
            var other = Pair();
            var second = Approve("channel-a");
            check(projection.Project(request with { Token = other.Token }, raw).Status == "unauthorized",
                "different cookie cannot reuse the first grant even for the same channel");
            check(projection.Project(request with { Method = "permissions" }, response).Media == null &&
                projection.Project(request with { Method = "history" }, response).Media == null &&
                projection.Project(request with { Epoch = Guid.NewGuid() }, response).Media == null &&
                projection.Project(request with { Id = Guid.NewGuid() }, response).Media == null,
                "only matched replies at this epoch can carry scope");

            using var disconnected = new CancellationTokenSource();
            var prompt = new WebObservationPrompt(Guid.NewGuid(), id, "private-fixture-name", Guid.NewGuid(),
                endpoint.Workspace, endpoint.Epoch, "channel-a", Guid.NewGuid(), "private-fixture-window", DateTimeOffset.UtcNow.AddSeconds(15));
            var decision = observations.ApproveAsync(prompt, disconnected.Token);
            var review = observations.Handle(new("observation-status")).Status.Review!;
            var reviewing = await bridge.CallAsync(request, ct);
            check(media.Snapshot(reviewing with { Snapshot = reviewing.Snapshot! with { Channels =
                [reviewing.Snapshot.Channels[0], reviewing.Snapshot.Channels[1] with { Online = true }] } }).Channels
                is [{ Capabilities.Observation.Enabled: true }, { Capabilities: null }], "active review narrows the current device to the reviewed channel");
            check(!decision.IsCompleted && Absent(await Read("status", other)) &&
                JsonNode.DeepEquals((await Read("overview", ticket))["capabilities"], both) && !decision.IsCompleted,
                "only the original device can see the pending scope and reads never approve");
            check(observations.Handle(new("observation-deny", Observation: review)).Accepted && !await decision.WaitAsync(ct),
                "desktop rejection remains authoritative");
            observations.Complete(prompt.ObservationId, true);
            var live = prompt with { ObservationId = Guid.NewGuid() };
            var approved = observations.ApproveAsync(live, disconnected.Token);
            check(observations.Handle(new("observation-approve", Observation: observations.Handle(new("observation-status")).Status.Review)).Accepted &&
                await approved.WaitAsync(ct), "explicit simulated approval before testing input release");
            foreach (var scenario in new[] { "normal", "disabled", "replaced", "unknown" })
            {
                var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var gate = new LanInputApproval(endpoint, sessions);
                check(gate.Bind(_ => release.Task, true, true, true) && gate.Handle(new("input-enable")).Accepted,
                    "independent input approval fixture");
                bridge.Media = new(endpoint, sessions, observations, gate, () => true, () => true);
                var input = new WebInputPrompt(Guid.NewGuid(), new(id, scenario == "replaced" ? Guid.NewGuid() : live.ConnectionId,
                    endpoint.Workspace, endpoint.Epoch, live.Channel, live.TargetGeneration), Guid.NewGuid(), Guid.NewGuid(),
                    "v1", live.WindowTitle, new(WebInputMode.Left), DateTimeOffset.UtcNow.AddSeconds(15));
                var pendingInput = gate.ApproveAsync(input, disconnected.Token);
                var inputReview = gate.Handle(new("input-status")).Status.Review;
                check(gate.Handle(new("input-approve", Input: inputReview)).Accepted && await pendingInput.WaitAsync(ct),
                    "separate simulated input approval");
                check(gate.Handle(new("input-stop", Input: inputReview)).Status.Phase == LanInputPhase.Stopping,
                    "stop still awaiting original receipt");
                if (scenario == "disabled") gate.Handle(new("input-disable"));
                var expected = scenario is "normal" or "unknown" ? both : observe;
                var changes = await bridge.CallAsync(request with { Method = "changes", Epoch = endpoint.Epoch, Sequence = 43 }, ct);
                check(changes.Media?.Input == (expected == both) && JsonNode.DeepEquals((await Read("overview", ticket))["capabilities"], expected),
                    "refresh during release preserves only the enabled original owner: " + scenario);
                release.SetResult(scenario != "unknown");
                while (gate.Handle(new("input-status")).Status.Phase == LanInputPhase.Stopping) await Task.Delay(1, ct);
                check(JsonNode.DeepEquals((await Read("status", ticket))["capabilities"], scenario is "disabled" or "unknown" ? observe : both),
                    "release outcome and explicit disable stay authoritative: " + scenario);
                gate.Close();
            }
            bridge.Media = projection;
            observations.Complete(live.ObservationId, true);
            sessions.Revoke(second);

            var webSocket = app.GetTestServer().CreateWebSocketClient();
            webSocket.ConfigureRequest = req => { req.Headers.Origin = origin.GetLeftPart(UriPartial.Authority); req.Headers.Cookie = Cookie(ticket); };
            using var stream = await webSocket.ConnectAsync(new UriBuilder(origin) { Scheme = "wss", Path = "/api/v1/events" }.Uri, ct);
            async Task<JsonNode> Frame()
            {
                var bytes = new byte[8192];
                var frame = await stream.ReceiveAsync(bytes, ct);
                if (!frame.EndOfMessage || frame.MessageType != WebSocketMessageType.Text) throw new InvalidDataException("expected snapshot");
                return JsonNode.Parse(bytes.AsSpan(0, frame.Count))!["data"]!;
            }
            check(JsonNode.DeepEquals(await Frame(), enabled), "HTTP and WSS capability projections agree");
            inputs.Handle(new("input-disable"));
            var readOnly = await Frame();
            check(JsonNode.DeepEquals(readOnly["capabilities"], observe) && JsonNode.DeepEquals(readOnly["channels"]![0]!["capabilities"], observe),
                "idle cursor receives input withdrawal");
            observations.Handle(new("observation-disable"));
            check(JsonNode.DeepEquals(await Frame(), baseline), "idle cursor receives observation withdrawal without JSON residue");
            observations.Handle(new("observation-enable"));
            check(JsonNode.DeepEquals(await Frame(), readOnly), "idle cursor receives newly available observation");
            observations.Close();
            check(JsonNode.DeepEquals(await Frame(), baseline), "listener loss retracts capabilities");
            check(sessions.Revoke(id) && Absent(await Read("status", ticket)), "revoked pairing has no flags");
            var close = await stream.ReceiveAsync(new byte[128], ct);
            check(close.MessageType == WebSocketMessageType.Close, "revocation closes the capability stream");
            await stream.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
        }
        finally
        {
            bridge.Media = null;
            inputs.Close();
            observations.Close();
        }
    }
}
