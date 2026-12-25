using System.Net;
using System.Text.Json;
using Yomori.Services;

internal static class SkydiveChecks
{
    private const string Assignment = """{"engine":{"url":"https+skydive-v1://chatgpt.com/realtime/sd","model":"assigned","reasoning_efforts":["low","medium"]}}""";
    private const string Sdp = "v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 102\r\na=rtpmap:102 H264/90000\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n";
    private static void Require(bool valid) { if (!valid) throw new InvalidOperationException("Invalid Skydive contract"); }
    private static string Token()
    {
        var claims = new Dictionary<string, object> { ["exp"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
            ["https://api.openai.com/auth"] = new { chatgpt_account_id = "workspace", chatgpt_user_id = "user" } };
        return "fake." + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(claims)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".test";
    }
    private sealed class Fake : HttpMessageHandler
    {
        public int Gets, Posts;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Discovery = Assignment, Answer = Sdp;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            Require(req.Headers.Authorization?.Scheme == "Bearer" && req.Headers.GetValues("ChatGPT-Account-Id").Single() == "workspace");
            if (req.Method == HttpMethod.Get)
            {
                Require(req.RequestUri!.AbsoluteUri == SkydiveBackend.Primary && req.Content == null);
                ++Gets;
                return new(Status) { Content = new StringContent(Discovery) };
            }
            Require(req.Method == HttpMethod.Post && req.RequestUri!.AbsoluteUri == SkydiveBackend.Signal);
            ++Posts;
            var body = await req.Content!.ReadAsStringAsync(token);
            using var doc = JsonDocument.Parse(body);
            var session = doc.RootElement.GetProperty("session");
            Require(session.GetProperty("type").GetString() == "skydive" && session.GetProperty("model").GetString() == "assigned" &&
                session.GetProperty("computer").GetProperty("reasoning_effort").GetString() == "low" && !session.TryGetProperty("frame_telemetry", out _) &&
                doc.RootElement.GetProperty("transport").GetProperty("dcid").GetInt32() == 0 && !body.Contains("fake."));
            var answer = new { session = new { id = "one", type = "skydive" }, transport = new { type = "answer", sdp = Answer } };
            return new(Status) { Content = new StringContent(JsonSerializer.Serialize(answer)) };
        }
    }
    private static async Task Reject(Func<Task> operation)
    {
        try { await operation(); }
        catch (CodexFailure) { return; }
        throw new InvalidOperationException("Expected refusal");
    }
    internal static async Task RunAsync()
    {
        var mock = new Fake();
        using var backend = new SkydiveBackend(Token(), "user", mock);
        await Reject(() => Task.FromResult(new SkydiveBackend(Token(), "another", mock)));
        var ct = CancellationToken.None;
        foreach (var status in new[] { 301, 401, 403, 429, 500 })
        {
            mock.Status = (HttpStatusCode)status;
            await Reject(() => backend.DiscoverAsync(ct));
        }
        mock.Status = HttpStatusCode.OK;
        foreach (var bad in new[] { "{}", "{\"model\":\"assigned\"}", Assignment.Replace("chatgpt.com", "chatgpt.com.example"),
            Assignment.Replace("\"engine\":", "\"allowed\":false,\"engine\":"), Assignment.Replace("\"engine\":", "\"model\":\"different\",\"engine\":") })
        {
            mock.Discovery = bad;
            await Reject(() => backend.DiscoverAsync(ct));
        }
        mock.Discovery = Assignment;
        var engines = await backend.DiscoverAsync(ct);
        Require(engines.Length == 2 && engines[0].Preference == "assigned/low" && mock.Posts == 0);
        await Reject(() => backend.ExchangeAsync(engines[0] with { Workspace = "changed" }, Sdp, ct));
        await Reject(() => backend.ExchangeAsync(engines[0], Sdp + "m=audio 9\r\n", ct));
        mock.Discovery = Assignment.Replace("assigned", "changed");
        await Reject(() => backend.ExchangeAsync(engines[0], Sdp, ct));
        Require(mock.Posts == 0);
        mock.Discovery = Assignment;
        mock.Answer = Sdp + "m=audio 9\r\n";
        await Reject(() => backend.ExchangeAsync(engines[0], Sdp, ct));
        mock.Answer = Sdp;
        using var result = JsonDocument.Parse(await backend.ExchangeAsync(engines[0], Sdp, ct));
        Require(result.RootElement.GetProperty("id").GetString() == "one" && result.RootElement.EnumerateObject().Count() == 2);
        int requests = mock.Gets;
        try { await backend.ExchangeAsync(engines[0], Sdp, new CancellationToken(true)); throw new InvalidOperationException(); }
        catch (OperationCanceledException) { Require(mock.Gets == requests && mock.Posts == 2); }
    }
}
