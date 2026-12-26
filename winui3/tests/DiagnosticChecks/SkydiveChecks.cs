using System.Net;
using System.Text.Json;
using Yomori.Services;

internal static class SkydiveChecks
{
    private const string Sdp = "v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 102\r\na=rtpmap:102 H264/90000\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n";
    private static void Require(bool valid) { if (!valid) throw new InvalidOperationException("Invalid Skydive contract"); }
    private const string Sentinel = "private-sentinel";
    private static string Token(string workspace = "workspace", int minutes = 60)
    {
        var claims = new Dictionary<string, object> { ["exp"] = DateTimeOffset.UtcNow.AddMinutes(minutes).ToUnixTimeSeconds(),
            ["https://api.openai.com/auth"] = new { chatgpt_account_id = workspace, chatgpt_user_id = "user" } };
        return "fake." + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(claims)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".test";
    }
    private sealed class Fake : HttpMessageHandler
    {
        public int Posts;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string? Raw;
        public string Answer = Sdp, Model = "sd-fast";
        public bool WithTask;
        public Func<HttpResponseMessage>? Respond;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            Require(req.Headers.Authorization?.Scheme == "Bearer" && req.Headers.GetValues("ChatGPT-Account-Id").Single() == "workspace");
            Require(req.Method == HttpMethod.Post && req.RequestUri!.AbsoluteUri == "https://chatgpt.com/realtime/sd");
            ++Posts;
            var body = await req.Content!.ReadAsStringAsync(token);
            using var doc = JsonDocument.Parse(body);
            var session = doc.RootElement.GetProperty("session");
            var input = session.GetProperty("input");
            Require(input.GetArrayLength() == (WithTask ? 1 : 0));
            if (WithTask) Require(input[0].GetProperty("content")[0].GetProperty("text").GetString() == Sentinel);
            else Require(!body.Contains(Sentinel));
            var transport = doc.RootElement.GetProperty("transport");
            Require(session.GetProperty("type").GetString() == "skydive" && session.GetProperty("model").GetString() == "sd-fast" &&
                session.GetProperty("computer").GetProperty("reasoning_effort").GetString() == "low" && session.GetProperty("frame_telemetry").GetBoolean() &&
                transport.GetProperty("dcid").GetInt32() == 0 && transport.GetProperty("instant_connect").GetBoolean() && !body.Contains("fake."));
            if (Respond != null) return Respond();
            var answer = new { session = new { id = "one", type = "skydive", model = Model }, transport = new { type = "answer", sdp = Answer } };
            return new(Status) { Content = new StringContent(Raw ?? JsonSerializer.Serialize(answer)) };
        }
    }
    private static async Task<CodexFailure> Reject(Func<Task> operation, CodexIssue? expected = null)
    {
        try { await operation(); }
        catch (CodexFailure failure)
        {
            Require((expected == null || expected == failure.Issue) && !failure.ToString().Contains(Sentinel));
            return failure;
        }
        throw new InvalidOperationException("Expected refusal");
    }

    private static void Commands()
    {
        static void Deny(Action test)
        {
            try { test(); } catch (CodexFailure) { return; }
            throw new InvalidOperationException("Unsafe command accepted");
        }
        static byte[] Batch(int batch, params object[] updates) => JsonSerializer.SerializeToUtf8Bytes(new { type = "computer.commands", batch_seq = batch, updates });
        static object Ready(string id, object command) => new { op = "ready", command_id = id, command };
        var stream = new SkydiveCommands();
        Require(stream.Ingest(Batch(1, new { op = "begin", command_id = "p", command = new { type = "label", text = "123" } })).Count == 0);
        var rows = stream.Ingest(Batch(2, new { op = "delta", command_id = "p", field = "text", append = "456" },
            new { op = "ready", command_id = "p" }, Ready("c", new { type = "computer.click", x = new { absolute = 320 }, y = 180 })));
        Require(rows.Count == 2 && stream.Authorize(rows[0], "123456", 640, 360) == null);
        Require(stream.Authorize(rows[1], "123456", 640, 360) == SkyStep.Open);
        Deny(() => stream.Authorize(rows[1], "123456", 640, 360));
        Deny(() => stream.Ingest(Batch(3, Ready("c", new { type = "stop" }))));
        Deny(() => stream.Ingest(Batch(2, Ready("new", new { type = "stop" }))));
        Deny(() => stream.Ingest(Batch(4, new { op = "cancelled", command_id = "unknown" })));
        Deny(() => stream.Ingest(Batch(5, new { op = "ready", id = "legacy", command = new { type = "stop" } })));
        Deny(() => stream.Authorize(rows[0], "654321", 640, 360));
        Deny(() => stream.Authorize(rows[0] with { Received = Environment.TickCount64 - 5001 }, "123456", 640, 360));
        foreach (var bad in new object[] { new { type = "click", x = 1, y = 2 }, new { type = "click", x = 320, y = 180, count = 2 },
            new { type = "press", key = "right", modifiers = new[] { "ctrl" } }, new { type = "scroll", x = 320, y = 180, dy = 120 },
            new { type = "text", text = Sentinel }, new { type = "press", key = "enter" } })
        {
            var run = new SkydiveCommands();
            Require(run.Authorize(rows[0], "123456", 640, 360) == null);
            Deny(() => run.Authorize(run.Ingest(Batch(1, Ready("x", bad))).Single(), "123456", 640, 360));
        }
        foreach (var ok in new (object Cmd, SkyStep Step)[] { (new { type = "press", key = "right" }, SkyStep.Right),
            (new { type = "scroll", x = 320, y = 180, dy = -1 }, SkyStep.ScrollDown) })
        {
            var run = new SkydiveCommands();
            Require(run.Authorize(rows[0], "123456", 640, 360) == null);
            Require(run.Authorize(run.Ingest(Batch(1, Ready("x", ok.Cmd))).Single(), "123456", 640, 360) == ok.Step);
        }
        foreach (var ok in new[] { true, false })
        {
            using var doc = JsonDocument.Parse(SkydiveCommands.Receipt(rows[1], ok));
            var item = doc.RootElement.GetProperty("results")[0];
            Require(doc.RootElement.GetProperty("type").GetString() == "computer.command.results" && item.GetProperty("command_id").GetString() == "c");
            Require(item.GetProperty("status").GetString() == (ok ? "succeeded" : "failed") && item.TryGetProperty("timestamp", out _) == ok);
        }
        Console.WriteLine("PASS Skydive command stream, cancellation, one-use proof, bounded actions and receipts");
    }

    internal static async Task RunAsync()
    {
        var mock = new Fake();
        using var backend = new SkydiveBackend(Token(), "user", mock);
        await Reject(() => Task.FromResult(SkydiveBackend.RequireAuthorization(JsonSerializer.SerializeToElement(
            new { authMethod = "other", authToken = Sentinel }))), CodexIssue.AuthMethod);
        await Reject(() => Task.FromResult(SkydiveBackend.RequireAuthorization(JsonSerializer.SerializeToElement(
            new { authMethod = "chatgpt" }))), CodexIssue.AuthMissing);
        await Reject(() => Task.FromResult(new SkydiveBackend(Sentinel, "user", mock)), CodexIssue.AuthFormat);
        await Reject(() => Task.FromResult(new SkydiveBackend(Token(minutes: -1), "user", mock)), CodexIssue.AuthExpiry);
        await Reject(() => Task.FromResult(new SkydiveBackend(Token(""), "user", mock)), CodexIssue.Workspace);
        await Reject(() => Task.FromResult(new SkydiveBackend(Token(), "user", mock, "other")), CodexIssue.Workspace);
        await Reject(() => Task.FromResult(new SkydiveBackend(Token(), Sentinel, mock)), CodexIssue.Identity);
        Commands();
        var engine = new SkydiveEngine("workspace", "sd-fast", "low");
        Task<byte[]> Call() => backend.ExchangeAsync(engine, Sdp, null, default);
        await Reject(() => backend.ExchangeAsync(engine with { Workspace = "other" }, Sdp, null, default), CodexIssue.Workspace);
        await Reject(() => backend.ExchangeAsync(engine with { Model = "vision" }, Sdp, null, default), CodexIssue.EngineModel);
        await Reject(() => backend.ExchangeAsync(engine with { Effort = "invalid" }, Sdp, null, default), CodexIssue.EngineEffort);
        await Reject(() => backend.ExchangeAsync(engine, Sdp + "m=audio 9\r\n", null, default), CodexIssue.Signaling);
        await Reject(() => backend.ExchangeAsync(engine, Sdp, Sentinel, default), CodexIssue.Signaling);
        Require(mock.Posts == 0);
        foreach (var (status, issue) in new[] { (301, CodexIssue.Redirect), (401, CodexIssue.Unauthorized),
            (403, CodexIssue.Forbidden), (429, CodexIssue.RateLimited), (400, CodexIssue.HttpFailure),
            (422, CodexIssue.HttpFailure), (404, CodexIssue.HttpFailure), (503, CodexIssue.HttpFailure) })
        {
            mock.Status = (HttpStatusCode)status;
            int before = mock.Posts;
            mock.Respond = () => new HttpResponseMessage(mock.Status) { ReasonPhrase = Sentinel, Content = new StringContent(Sentinel) };
            var failure = await Reject(Call, issue);
            Require(mock.Posts == before + 1 && failure.Message.Contains($"HTTP {status}："));
        }
        Console.WriteLine("PASS Skydive HTTP status: numeric only, no response text, no retry");
        mock.Status = HttpStatusCode.OK;
        mock.Respond = () => throw new HttpRequestException(Sentinel);
        await Reject(Call, CodexIssue.NoResponse);
        mock.Respond = () => throw new OperationCanceledException(Sentinel);
        await Reject(Call, CodexIssue.NetworkTimeout);
        mock.Respond = null;
        foreach (var (bad, issue) in new[] { ("{" + Sentinel, CodexIssue.ResponseBody), (new string('x',262145), CodexIssue.ResponseBody),
            ("""{"allowed":false}""", CodexIssue.ExplicitDenial), ("""{"x":1,"x":1}""", CodexIssue.ResponseShape),
            ("""{"session":{},"transport":{"sdp":"x"}}""", CodexIssue.Signaling) })
        {
            mock.Raw = bad;
            await Reject(Call, issue);
        }
        mock.Raw = null;
        mock.Answer = Sdp + "m=audio 9\r\n";
        await Reject(Call, CodexIssue.Signaling);
        mock.Answer = Sdp;
        mock.Model = "sd-other";
        await Reject(Call, CodexIssue.Signaling);
        mock.Model = engine.Model;
        using var result = JsonDocument.Parse(await Call());
        Require(result.RootElement.GetProperty("id").GetString() == "one" && result.RootElement.GetProperty("model").GetString() == engine.Model);
        mock.WithTask = true;
        int requests = mock.Posts, permits = 0;
        await backend.ExchangeAsync(engine, Sdp, Sentinel, default, () => permits++);
        Require(permits == 1 && mock.Posts == requests + 1);
        using var stop = new CancellationTokenSource();
        try { await backend.ExchangeAsync(engine, Sdp, Sentinel, stop.Token, stop.Cancel); throw new InvalidOperationException(); }
        catch (OperationCanceledException) { Require(mock.Posts == requests + 1); }
    }
}
