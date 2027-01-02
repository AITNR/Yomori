using System.Net;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Yomori.Web;
using App = Microsoft.AspNetCore.Builder.WebApplication;

namespace WebApiChecks;

internal static class EventsChecks
{
    internal static async Task RunAsync(App app, BridgeClient bridge, HttpClient client, Action<bool, string> check)
    {
        const string origin = "https://192.168.3.130:8443";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = deadline.Token;
        var server = app.GetTestServer();
        (string Cookie, Guid Device) Approve(string channel)
        {
            var code = bridge.Sessions.IssueCode().Code!;
            var ticket = bridge.Sessions.Exchange(code, "fixture")!;
            var device = bridge.Sessions.State().Devices.Single(d => d.Confirmation != null).DeviceId;
            check(bridge.Sessions.Approve(device, [channel]), "approve isolated viewport");
            return ("yomori_lan_session=" + ticket.Token, device);
        }
        Task<WebSocket> Connect(string cookie, string? from = origin)
        {
            var clientSocket = server.CreateWebSocketClient();
            clientSocket.ConfigureRequest = req =>
            {
                if (from != null) req.Headers.Origin = from;
                req.Headers.Cookie = cookie;
            };
            return clientSocket.ConnectAsync(new("wss://192.168.3.130:8443/api/v1/events"), ct);
        }
        async Task VerifyFrame(WebSocket stream, string channel, long sequence)
        {
            var buffer = new byte[8192];
            var frame = await stream.ReceiveAsync(buffer, ct);
            var data = JsonNode.Parse(buffer.AsSpan(0, frame.Count))!["data"]!;
            check(frame.EndOfMessage && data["channels"] is JsonArray { Count: 1 } channels &&
                channels[0]!["id"]!.GetValue<string>() == channel && data["position"]!["sequence"]!.GetValue<long>() == sequence,
                "device-specific full frame at requested cursor");
        }

        var left = Approve("channel-a");
        var right = Approve("channel-b");
        // Even an approved reader cannot turn the snapshot socket into an input or media channel.
        foreach (var type in new[] { WebSocketMessageType.Text, WebSocketMessageType.Binary })
        {
            using var stream = await Connect(left.Cookie);
            await VerifyFrame(stream, "channel-a", 43);
            var payload = type == WebSocketMessageType.Text ? """{"method":"manual-input"}"""u8.ToArray() : new byte[] { 1 };
            await stream.SendAsync(payload, type, true, ct);
            var rejected = await stream.ReceiveAsync(new byte[128], ct);
            check(rejected.MessageType == WebSocketMessageType.Close && rejected.CloseStatus == WebSocketCloseStatus.InvalidMessageType,
                $"snapshot WSS must reject {type} from a paired device");
        }
        foreach (var invalid in new string?[] { null, "https://other.invalid", origin + "/not-an-origin" })
        {
            var denied = false;
            try { using var unexpected = await Connect(left.Cookie, invalid); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("403")) { denied = true; }
            check(denied, "WSS rejects missing or foreign Origin before upgrade");
        }
        using (var a = await Connect(left.Cookie))
        using (var tab = await Connect(left.Cookie))
        using (var b = await Connect(right.Cookie))
        {
            await VerifyFrame(a, "channel-a", 43);
            await VerifyFrame(tab, "channel-a", 43);
            await VerifyFrame(b, "channel-b", 43);
            var reads = bridge.SnapshotReads;
            var seq = bridge.Advance();
            await VerifyFrame(a, "channel-a", seq);
            await VerifyFrame(tab, "channel-a", seq);
            await VerifyFrame(b, "channel-b", seq);
            check(bridge.RefreshSignals == 1 && bridge.SnapshotReads == reads + 2,
                "one change signal and one fresh projection per device across three sockets");
            check(bridge.Sessions.Revoke(right.Device), "revoke a second device on an idle workspace");
            var close = await b.ReceiveAsync(new byte[128], ct);
            check(close.MessageType == WebSocketMessageType.Close, "revocation closes only the affected stream");
            await b.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
            seq = bridge.Advance();
            await VerifyFrame(a, "channel-a", seq);
            await VerifyFrame(tab, "channel-a", seq);
            await a.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
            await tab.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
        }
        var polls = bridge.ChangePolls;
        await Task.Delay(1000, ct);
        check(bridge.ChangePolls == polls, "last unsubscribe stops change polling");
        var slow = new WorkspaceEvents.Subscription(string.Empty, left.Device, bridge.Snapshot.Position);
        for (int i = 1; i <= 100; i++)
            slow.Publish(bridge.Snapshot with { Position = bridge.Snapshot.Position with { Sequence = i } });
        check(slow.Reader.TryRead(out var latest) && latest.Position.Sequence == 100 && !slow.Reader.TryRead(out _) &&
            slow.TakeResync() && !slow.TakeResync(), "slow socket keeps only the newest frame with a one-shot resync hint");
        slow.Close();

        // JsonContent streams without a declared length. TestServer does not
        // implement Kestrel's body limit, so exercise the early length check here.
        using var content = new StringContent(new string('x', WebLifetime.MaxBodyBytes + 1), System.Text.Encoding.UTF8, "application/json");
        content.Headers.ContentLength = WebLifetime.MaxBodyBytes + 1;
        using var oversized = await client.PostAsync("pairing/exchange", content, ct);
        check(oversized.StatusCode == HttpStatusCode.RequestEntityTooLarge, "oversized body refused before model binding");
        var throttled = false;
        for (int i = 0; i < 9 && !throttled; i++)
        {
            using var response = await client.PostAsJsonAsync("pairing/exchange", new { code = "x", deviceName = "fixture" }, ct);
            throttled = response.StatusCode == HttpStatusCode.TooManyRequests;
        }
        using var status = await client.GetAsync("status", ct);
        check(throttled && status.IsSuccessStatusCode, "pairing is limited independently of reads");
        await ListenerChecks.RunAsync(check, ct);

        using var active = await Connect(left.Cookie);
        await VerifyFrame(active, "channel-a", 45);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = app.Lifetime.ApplicationStopped.Register(() => stopped.TrySetResult());
        bridge.Exited.SetResult();
        await stopped.Task.WaitAsync(ct);
        check(app.Lifetime.ApplicationStopping.IsCancellationRequested, "Bridge exit stops Web with an active socket");
    }
}
