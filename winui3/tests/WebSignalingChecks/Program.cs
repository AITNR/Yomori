using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Yomori.Lan;
using Yomori.Web;

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
var ct = deadline.Token;
var checks = 0;
const string request = """{"type":"request","channelId":"ch-a"}""";
const string stop = """{"type":"stop"}""";
const string heartbeat = """{"type":"heartbeat"}""";
const string frame = """{"type":"frame","rtpTimestamp":4294967295}""";
var sdp = Fixture.Sdp(Fixture.Peer, "recvonly");
var answer = Answer(sdp);
static string Answer(string answerSdp) => JsonSerializer.Serialize(new { type = "answer", answerSdp });

void Check(bool passed, string name)
{
    if (!passed) throw new InvalidOperationException(name);
    checks++;
}

async Task<Fixture> Start(bool service = true, bool enabled = true)
{
    var f = new Fixture(ct, service, enabled);
    await f.App.StartAsync(ct);
    Check(f.App.GetTestServer() != null, "TestServer only");
    return f;
}

async Task Refused(Task<WebSocket> connection, int status)
{
    try { using var socket = await connection; }
    catch (InvalidOperationException ex) when (ex.Message.Contains(status.ToString())) { checks++; return; }
    throw new InvalidOperationException("Unexpected upgrade, expected status " + status);
}

async Task Closed(WebSocket socket, Fixture.Binding binding)
{
    var close = await socket.ReceiveAsync(new byte[128], ct);
    Check(close.MessageType == WebSocketMessageType.Close && close.CloseStatusDescription == "closed",
        "The peer receives only a generic close frame");
    Check(await binding.Released.Task.WaitAsync(ct) && binding.Disconnected.IsCancellationRequested &&
        binding.Stopped.IsCancellationRequested, "The disconnected binding was stopped and released");
}

async Task Offer(Fixture f, WebSocket socket)
{
    await f.SendAsync(socket, request[..10], last: false);
    await f.SendAsync(socket, request[10..]);
    var pending = await f.Prompt.Task.WaitAsync(ct);
    Check(pending.ConnectionId == f.Last.Id && pending.ConnectionId != Guid.Empty &&
        pending.DeviceId == f.Last.Grant.DeviceId && pending.Channel == "ch-a" && f.Opens == 0,
        "The selected grant and unique connection reach the local prompt before any acquisition");
    Check(f.Decide(f.Review, true), "Approve only the current desktop review");
    var reply = await f.ReceiveAsync(socket);
    Check(reply.EnumerateObject().Count() == 3 && reply.GetProperty("type").GetString() == "offer" &&
        reply.GetProperty("offerSdp").GetString() == f.Offer && reply.GetProperty("peerAddress").GetString() == Fixture.Peer,
        "Offer uses only the validated peer IP, no binding or local identifiers");
}

async Task Streaming(Fixture f, WebSocket socket)
{
    await Offer(f, socket);
    await f.SendAsync(socket, answer);
    var reply = await f.ReceiveAsync(socket);
    Check(reply.EnumerateObject().Count() == 1 && reply.GetProperty("type").GetString() == "ready" && f.Answers == 1,
        "Exactly one accepted answer opens streaming");
    await f.Sent.Task.WaitAsync(ct);
}

async Task Pulse(Fixture f, WebSocket socket)
{
    await f.SendAsync(socket, heartbeat);
    var reply = await f.ReceiveAsync(socket);
    Check(reply.EnumerateObject().Count() == 1 && reply.GetProperty("type").GetString() == "heartbeat", "Heartbeat round trip");
}

await using (var f = await Start(service: false)) await Refused(f.ConnectAsync(f.Pair()), 404);
await using (var f = await Start(enabled: false)) await Refused(f.ConnectAsync(f.Pair()), 401);
await using (var f = await Start())
{
    var token = f.Pair();
    using var http = f.App.GetTestClient();
    using var plain = await http.GetAsync(Fixture.Origin + "/api/v1/observation", ct);
    Check(!plain.IsSuccessStatusCode, "No ordinary HTTP API");
    foreach (var origin in new string?[] { null, "null", "https://other.invalid", Fixture.Origin + "/", Fixture.Origin + ":99" })
        await Refused(f.ConnectAsync(token, origin), 403);
    await Refused(f.ConnectAsync(token, secure: false), 403);
    await Refused(f.ConnectAsync(token, configure: r => r.Host = new HostString("other.invalid")), 403);
    await Refused(f.ConnectAsync(token, configure: r => r.Headers["Sec-Fetch-Site"] = "cross-site"), 403);
    await Refused(f.ConnectAsync(token, configure: r => r.HttpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback), 403);
    await Refused(f.ConnectAsync(token, suffix: "?channelId=ch-a"), 400);
    await Refused(f.ConnectAsync(token, configure: r => r.Headers["Sec-WebSocket-Protocol"] = "input"), 400);
    await Refused(f.ConnectAsync(token, configure: r => r.Headers.Authorization = "unsupported"), 400);
    await Refused(f.ConnectAsync(token, configure: r => r.Headers.Cookie = r.Headers.Cookie + "; " + r.Headers.Cookie), 401);
    await Refused(f.ConnectAsync(null), 401);
    await Refused(f.ConnectAsync("invalid"), 401);
    Check(f.Binds == 0, "Denied envelopes never reach the session owner");
    await Refused(f.ConnectAsync(f.Pair(approve: false)), 401);
    Check(f.Sessions.Logout(token), "The paired device can log out");
    await Refused(f.ConnectAsync(token), 401);
    Check(f.Prompts == 0, "Pending and revoked sessions cannot request approval");
}

await using (var f = await Start())
{
    var token = f.Pair();
    using var socket = await f.ConnectAsync(token, configure: r => r.Headers["X-Forwarded-For"] = "192.168.10.20");
    var binding = f.Last;
    await Streaming(f, socket);
    var target = new WebObservationTarget(binding.Grant.DeviceId, binding.Id, f.Options.Workspace, f.Options.Epoch, "ch-a", f.Generation);
    await f.SendAsync(socket, """{"type":"frame","rtpTimestamp":0}""");
    await Pulse(f, socket);
    Check(f.Receipts == 1 && !f.Owner.TryGetAcknowledgedFrame(target, out _), "Unknown RTP cannot prove presentation");
    await f.SendAsync(socket, frame);
    while (Volatile.Read(ref f.Receipts) < 2) await Task.Delay(1, ct);
    Check(f.Owner.TryGetAcknowledgedFrame(target, out var ack) && ack?.Sequence == 7 &&
        f.LastReceivedAt > 0 && Stopwatch.GetElapsedTime(f.LastReceivedAt) < TimeSpan.FromSeconds(5),
        "Only the owner can correlate the uint32 RTP timestamp and the Web receive QPC to an actual sent sequence");
    foreach (var other in new[] { token, f.Pair() })
    {
        using var rival = await f.ConnectAsync(other);
        Check(f.Last.Id != binding.Id && !f.Owner.TryGetAcknowledgedFrame(target with { ConnectionId = f.Last.Id }, out _),
            "Every tab and paired device has a different binding");
        await f.SendAsync(rival, request);
        await Closed(rival, f.Last);
        Check(f.Prompts == 1 && !binding.Stopped.IsCancellationRequested, "Competition cannot take over the active observation");
    }
    f.Clock.Advance(5000);
    await Pulse(f, socket);
    Check(!f.Owner.TryGetAcknowledgedFrame(target, out _), "A heartbeat cannot renew frame freshness");
    Check(f.Sessions.Revoke(binding.Grant.DeviceId), "Revoke a streaming device");
    await Closed(socket, binding);
    Check(f.Releases == 2 && f.Disposals == 3, "Sender, source and all three bindings released once");
    await Refused(f.ConnectAsync(token), 401);
}

foreach (var action in new[] { "deny", "timeout", "stop", "close", "logout", "early answer", "double request" })
{
    await using var f = await Start();
    var token = f.Pair();
    using var socket = await f.ConnectAsync(token);
    await f.SendAsync(socket, request);
    await f.Prompt.Task.WaitAsync(ct);
    var review = f.Review;
    switch (action)
    {
        case "deny": Check(f.Decide(review, false), "Desktop rejects this observation"); break;
        case "timeout": f.Clock.Advance(30000); break;
        case "stop": await f.SendAsync(socket, stop); break;
        case "close": await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct); break;
        case "logout": Check(f.Sessions.Logout(token), "Logout cancels pending approval"); break;
        case "early answer": await f.SendAsync(socket, answer); break;
        case "double request": await f.SendAsync(socket, request); break;
    }
    await Closed(socket, f.Last);
    Check(!f.Decide(review, true), "A late desktop approval cannot revive the closed binding");
    Check(f.Opens == 0 && f.Answers == 0 && f.Prompts == 1, "Late approval cannot reopen after " + action);
}

await using (var f = await Start())
{
    var token = f.Pair();
    using var socket = await f.ConnectAsync(token);
    await Streaming(f, socket);
    var original = f.Review;
    Check(f.Approval.Handle(new("observation-stop", Observation: original)).Accepted, "Desktop stop accepted");
    await Closed(socket, f.Last);
    using var retry = await f.ConnectAsync(token);
    await f.SendAsync(retry, request);
    while (f.Approval.Handle(new("observation-status")).Status.Phase != LanObservationPhase.Pending)
        await Task.Delay(1, ct);
    var fresh = f.Review;
    Check(fresh.ConnectionId != original.ConnectionId && fresh.ReviewId != original.ReviewId &&
        !f.Decide(original, true) && f.Opens == 1 && f.Releases == 2, "Reconnection requires another local decision");
    Check(f.Decide(fresh, false), "Desktop denies the new review");
    await Closed(retry, f.Last);
}

await using (var f = await Start())
{
    var token = f.Pair();
    var invalid = new[]
    {
        "[]", "{", "null", "{}", """{"type":"input"}""", """{"type":"request"}""",
        """{"type":"request","type":"request","channelId":"ch-a"}""",
        """{"type":"request","channelId":"other","channelId":"ch-a"}""",
        """{"type":"request","channelId":""}""", """{"type":"request","channelId":"ch-b"}""",
        """{"type":"request","channelId":"local"}""", """{"type":"request","channelId":1}""",
        """{"type":"request","channelId":{"id":"ch-a"}}""", answer, heartbeat, frame,
        request + new string(' ', ObservationProtocol.MaxMessageBytes)
    }.Concat(new[] { "windowHandle", "host", "password", "targetGeneration", "sessionId", "peerAddress", "epoch",
        "deviceId", "connectionId", "input" }.Select(key => request[..^1] + ",\"" + key + "\":1}"))
        .Append(frame[..^1] + ",\"receivedAt\":1}");
    foreach (var raw in invalid)
    {
        using var socket = await f.ConnectAsync(token);
        await f.SendAsync(socket, raw);
        await Closed(socket, f.Last);
        f.Clock.Advance(60000);
    }
    using var binary = await f.ConnectAsync(token);
    await binary.SendAsync(new byte[] { 1 }, WebSocketMessageType.Binary, true, ct);
    await Closed(binary, f.Last);
    Check(f.Prompts == 0 && f.Opens == 0, "Invalid JSON, extra fields, hidden channels and binary data fail before approval");
}

foreach (var bad in new[] { "", sdp + new string('x', 32768), sdp + "m=audio 9 UDP/TLS/RTP/SAVPF 0\r\n",
    sdp + "m=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n", sdp.Replace("recvonly", "sendrecv"),
    sdp.Replace("H264", "VP8"), sdp.Replace(" UDP ", " TCP "), sdp.Replace("typ host", "typ relay"),
    sdp.Replace(Fixture.Peer, "obfuscated.local"), sdp.Replace(Fixture.Peer, Fixture.Local),
    sdp[..sdp.IndexOf("a=candidate", StringComparison.Ordinal)], sdp.Replace("a=ice-pwd:", "a=msid:"),
    sdp.Replace("a=setup:active", "a=setup:"), sdp.Replace("sha-256", "sha-1"),
    sdp.Replace("SAVPF 96", "SAVPF 96 97"), sdp.Replace("a=rtcp-mux", "a=rtcp-rsize"),
    sdp.Replace("c=IN IP4 " + Fixture.Peer, "c=IN IP4 " + Fixture.Local),
    sdp.Replace("typ host", "typ host raddr 192.168.10.8"), sdp + "a=remote-candidates:1 192.168.10.8 5000\r\n",
    sdp + "a=sctp-port:5000\r\n", sdp + "a=input:move\r\n", sdp + "a=sendonly\r\n",
    sdp + "a=candidate:2 1 UDP 1 192.168.10.6 50000 typ host\r\n" })
{
    await using var f = await Start();
    using var socket = await f.ConnectAsync(f.Pair());
    await Offer(f, socket);
    await f.SendAsync(socket, Answer(bad));
    await Closed(socket, f.Last);
    Check(f.Answers == 0 && f.Releases == 2, "Invalid video answers never reach media and both resources are released");
}

foreach (var offer in new[] { null, Fixture.Sdp(Fixture.Peer, "sendonly"), Fixture.Sdp(Fixture.Local, "recvonly"),
    Fixture.Sdp(Fixture.Local, "sendonly") + "m=audio 9 UDP/TLS/RTP/SAVPF 0\r\n" })
{
    await using var f = await Start();
    using var socket = await f.ConnectAsync(f.Pair());
    f.Offer = offer;
    await f.SendAsync(socket, request);
    await f.Prompt.Task.WaitAsync(ct);
    Check(f.Decide(f.Review, true), "Allow the local window before checking the offer");
    await Closed(socket, f.Last);
    Check(f.Releases == 2 && f.Answers == 0, "A missing or invalid offer is never exposed to the browser");
}

foreach (var action in new[] { "timeout", "decline", "exception", "stop", "revoke" })
{
    await using var f = await Start();
    using var socket = await f.ConnectAsync(f.Pair());
    await Offer(f, socket);
    switch (action)
    {
        case "timeout": f.Clock.Advance(10000); break;
        case "decline": f.Accept = false; await f.SendAsync(socket, answer); break;
        case "exception": f.ThrowOnAnswer = true; await f.SendAsync(socket, answer); break;
        case "stop": await f.SendAsync(socket, stop); break;
        case "revoke": f.Lost.Cancel(); break;
    }
    await Closed(socket, f.Last);
    Check(!f.Sent.Task.IsCompleted && f.Releases == 2, "Failed negotiation releases both resources on " + action);
}

foreach (var action in new[] { answer, request, """{"type":"frame","rtpTimestamp":-1}""",
    """{"type":"inputRequest","mode":"left","key":0,"shift":false,"rtpTimestamp":1}""",
    """{"type":"inputAction","operation":"11111111-1111-1111-1111-111111111111","sequence":1,"rtpTimestamp":1,"action":"tap","x":0,"y":0}""",
    """{"type":"inputStop"}""",
    """{"type":"frame","rtpTimestamp":4294967296}""", """{"type":"frame","rtpTimestamp":0,"frameSequence":7}""",
    """{"type":"heartbeat","input":true}""", stop, "no heartbeat", "target lost", "flood", "shutdown", "fast heartbeat" })
{
    await using var f = await Start();
    using var socket = await f.ConnectAsync(f.Pair());
    await Streaming(f, socket);
    switch (action)
    {
        case "no heartbeat":
            f.Clock.Advance(14000);
            await f.SendAsync(socket, frame);
            while (Volatile.Read(ref f.Receipts) < 1) await Task.Delay(1, ct);
            f.Clock.Advance(1000);
            break;
        case "target lost": f.Lost.Cancel(); break;
        case "shutdown": f.App.Lifetime.StopApplication(); break;
        case "fast heartbeat": await Pulse(f, socket); await f.SendAsync(socket, heartbeat); break;
        case "flood":
            for (int i = 1; i <= 60; i++)
            {
                await f.SendAsync(socket, frame);
                while (Volatile.Read(ref f.Receipts) < i) await Task.Delay(1, ct);
            }
            await f.SendAsync(socket, frame);
            break;
        default: await f.SendAsync(socket, action); break;
    }
    await Closed(socket, f.Last);
    Check(f.Answers == 1 && f.Releases == 2 && f.Receipts <= 60, "Streaming stops on protocol violations, timeout or shutdown");
}

await using (var f = await Start())
{
    var token = f.Pair();
    for (int i = 0; i < 6; i++)
    {
        using var socket = await f.ConnectAsync(token);
        await f.SendAsync(socket, stop);
        await Closed(socket, f.Last);
    }
    await Refused(f.ConnectAsync(token), 429);
    f.Clock.Advance(60000);
    using var recovered = await f.ConnectAsync(token);
    f.Clock.Advance(5000);
    await Closed(recovered, f.Last);
    Check(f.Prompts == 0, "Idle and repeatedly reconnected sockets cannot trigger prompts");
}

Console.WriteLine($"WebSignalingChecks passed {checks} checks.");
