using System.Net;
using System.Text.Json;
using Yomori.Services;

internal static class SkydiveChecks
{
    private const string Assignment = """{"engine":{"url":"https+skydive-v1://chatgpt.com/realtime/sd","model":"assigned","reasoning_efforts":["low","medium"]}}""";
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
        public int Gets, Posts;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Discovery = Assignment, Answer = Sdp;
        public Func<HttpResponseMessage>? Respond;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            Require(req.Headers.Authorization?.Scheme == "Bearer" && req.Headers.GetValues("ChatGPT-Account-Id").Single() == "workspace");
            if (req.Method == HttpMethod.Get)
            {
                Require(req.RequestUri!.AbsoluteUri == SkydiveBackend.Primary && req.Content == null);
                ++Gets;
                if (Respond != null) return Respond();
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
    private static async Task<CodexFailure> Reject(Func<Task> operation, CodexIssue? expected = null)
    {
        try { await operation(); }
        catch (CodexFailure failure)
        {
            Require((expected == null || expected == failure.Issue) && !failure.ToString().Contains(Sentinel));
            Require((failure.Issue == CodexIssue.NoAssignment) == failure.MissingAssignment.HasValue);
            return failure;
        }
        throw new InvalidOperationException("Expected refusal");
    }

    private static async Task CheckMissingAssignments(SkydiveBackend backend, Fake mock)
    {
        static string Wrapped(int count) => string.Concat(Enumerable.Repeat("{\"other\":", count)) +
            "{\"url\":\"private-sentinel\"}" + new string('}', count);
        static string WithItems(int count) => JsonSerializer.Serialize(new { items = new int[count] });
        var cases = new (string Json, int Code)[]
        {
            ("{}", 1),
            ("""{"private-sentinel":[{"signaling_url":"https://private-sentinel.invalid"}]}""", 2),
            ("""{"engine":{"model":"private-sentinel","help":{"url":false}}}""", 3),
            (Wrapped(5), 2), // URL key at level six
            ("""{"model":"private-sentinel"}""", 3),
            ("""{"engine":{"default_model":"private-sentinel"}}""", 3),
            ("""{"reasoning_efforts":["low"]}""", 3),
            ("""{"engine":{"private-sentinel":[]}}""", 4),
            ("""{"other":{"model":"private-sentinel"}}""", 5),
            (WithItems(255), 5), // one property and 255 elements
            ("""{"allowed":true,"private-sentinel":"private-sentinel"}""", 6),
            (WithItems(256), 5),
            (Wrapped(6), 2), (Wrapped(23), 2),
            ("""{"engine":{}}""", 4),
            ("""{"other":{"url":false}}""", 10),
            ("""{"other":{"allowed":true,"url":"https://chatgpt.com/realtime/sd"}}""", 8),
            ("""{"other":[{"url":"private-sentinel"},{"url":"https://chatgpt.com/realtime/sd"}]}""", 9)
        };
        var before = FailureLog.FailureObserver;
        var events = new List<(string Name, int? Code)>();
        try
        {
            FailureLog.FailureObserver = (name, _, code) => events.Add((name, code));
            foreach (var (json, code) in cases)
            {
                mock.Discovery = json;
                int gets = mock.Gets;
                events.Clear();
                var failure = await Reject(() => backend.DiscoverAsync(CancellationToken.None), CodexIssue.NoAssignment);
                Require(mock.Gets == gets + 1 && mock.Posts == 0);
                Require(failure.MissingAssignment == (AssignmentShape)code && failure.Message.StartsWith($"子码 {code:D2}："));
                failure.LogAssignmentShape();
                Require(events.Count == 2 && events[0].Name == "sky.assignment-shape" && events[0].Code == code &&
                    events[1].Name == "sky.assignment-evidence" && events[1].Code == (int)failure.Evidence);
                Require(failure.Evidence.HasFlag(AssignmentEvidence.Over256Items) == (json == WithItems(256)));
                Require(failure.Evidence.HasFlag(AssignmentEvidence.BeyondSixLevels) == (json == Wrapped(6) || json == Wrapped(23)));
                Require(!failure.Message.Contains("chatgpt.com"));
            }
            var hint = new { signaling_url = SkydiveBackend.Signal };
            var wide = new int[257];
            var deep = JsonSerializer.Deserialize<JsonElement>("[[[[[[]]]]]]");
            foreach (var (padding, expected) in new (object, AssignmentEvidence)[] {
                (wide, AssignmentEvidence.Over256Items), (deep, AssignmentEvidence.BeyondSixLevels),
                (new { wide, deep }, AssignmentEvidence.Over256Items | AssignmentEvidence.BeyondSixLevels) })
            {
                int gets = mock.Gets;
                mock.Discovery = JsonSerializer.Serialize(new { padding, hint });
                var first = await Reject(() => backend.DiscoverAsync(CancellationToken.None), CodexIssue.NoAssignment);
                mock.Discovery = JsonSerializer.Serialize(new { hint, padding });
                var last = await Reject(() => backend.DiscoverAsync(CancellationToken.None), CodexIssue.NoAssignment);
                Require(first.MissingAssignment == AssignmentShape.NestedKnownTarget && first.Message == last.Message &&
                    first.Evidence == last.Evidence && first.Evidence == (expected | AssignmentEvidence.OtherContainer |
                        AssignmentEvidence.NestedString | AssignmentEvidence.KnownTarget));
                Require(mock.Gets == gets + 2 && mock.Posts == 0);
                mock.Discovery = JsonSerializer.Serialize(new { padding, engine = new { } });
                var empty = await Reject(() => backend.DiscoverAsync(CancellationToken.None), CodexIssue.NoAssignment);
                Require(empty.MissingAssignment == AssignmentShape.EngineObject && !empty.Evidence.HasFlag(AssignmentEvidence.EngineHasFields));
                mock.Discovery = JsonSerializer.Serialize(new { engine = new { model = Sentinel }, padding });
                var model = await Reject(() => backend.DiscoverAsync(CancellationToken.None), CodexIssue.NoAssignment);
                Require(model.MissingAssignment == AssignmentShape.OptionsOnly && model.Evidence.HasFlag(AssignmentEvidence.EngineHasFields));
                mock.Discovery = JsonSerializer.Serialize(new { padding, url = SkydiveBackend.Signal });
                Require((await backend.DiscoverAsync(CancellationToken.None)).Length == 1 && mock.Posts == 0);
                mock.Discovery = JsonSerializer.Serialize(new { padding, hint, allowed = false });
                await Reject(() => backend.DiscoverAsync(CancellationToken.None), CodexIssue.ExplicitDenial);
                Require(mock.Gets == gets + 6 && mock.Posts == 0);
            }
            mock.Discovery = """{"other":{"url":"private-sentinel"},"entitled":false}""";
            events.Clear();
            var denied = await Reject(() => backend.DiscoverAsync(CancellationToken.None), CodexIssue.ExplicitDenial);
            denied.LogAssignmentShape();
            Require(events.Count == 0 && mock.Posts == 0);
        }
        finally { FailureLog.FailureObserver = before; mock.Discovery = Assignment; }
        mock.Discovery = Wrapped(24);
        await Reject(() => backend.DiscoverAsync(CancellationToken.None), CodexIssue.ResponseBody);
        mock.Discovery = Assignment;
        Console.WriteLine("PASS SKY-533: order-independent classification, depth/width flags, redaction and no nested allocation");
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
        Require(mock.Gets == 0 && mock.Posts == 0);
        var ct = CancellationToken.None;
        foreach (var (status, issue) in new[] { (301, CodexIssue.Redirect), (401, CodexIssue.Unauthorized),
            (403, CodexIssue.Forbidden), (429, CodexIssue.RateLimited), (500, CodexIssue.HttpFailure) })
        {
            mock.Status = (HttpStatusCode)status;
            int before = mock.Gets;
            await Reject(() => backend.DiscoverAsync(ct), issue);
            Require(mock.Gets == before + 1 && mock.Posts == 0);
        }
        mock.Status = HttpStatusCode.OK;
        var observer = FailureLog.FailureObserver;
        var events = new List<(string Name, int? Code)>();
        try
        {
            FailureLog.FailureObserver = (name, _, code) => events.Add((name, code));
            mock.Respond = () => throw new HttpRequestException(Sentinel);
            await Reject(() => backend.DiscoverAsync(ct), CodexIssue.NoResponse);
            mock.Respond = () => throw new OperationCanceledException(Sentinel);
            await Reject(() => backend.DiscoverAsync(ct), CodexIssue.NetworkTimeout);
            mock.Respond = null;
            mock.Discovery = "{" + Sentinel;
            await Reject(() => backend.DiscoverAsync(ct), CodexIssue.ResponseBody);
            Require(events.Any(x => x.Code == 530) && events.All(x => !x.Name.Contains(Sentinel)));
        }
        finally { FailureLog.FailureObserver = observer; }
        await CheckMissingAssignments(backend, mock);
        foreach (var (bad, issue) in new[] {
            (new string('x', 262145), CodexIssue.ResponseBody), ("{\"url\":false}", CodexIssue.ResponseShape),
            ("{\"reasoning_efforts\":[]}", CodexIssue.EngineEffort),
            ("{\"error\":\"private-sentinel\"}", CodexIssue.ResponseShape), ("{\"a\":1,\"a\":2}", CodexIssue.ResponseShape),
            ("{\"engine\":null,\"allowed\":false}", CodexIssue.ExplicitDenial),
            (Assignment.Replace("chatgpt.com", "chatgpt.com.example"), CodexIssue.SignalTarget),
            (Assignment.Replace("medium", Sentinel), CodexIssue.EngineEffort),
            (Assignment.Replace("\"engine\":", "\"allowed\":false,\"engine\":"), CodexIssue.ExplicitDenial),
            (Assignment.Replace("\"engine\":", "\"model\":\"different\",\"engine\":"), CodexIssue.EngineModel) })
        {
            mock.Discovery = bad;
            await Reject(() => backend.DiscoverAsync(ct), issue);
        }
        mock.Discovery = Assignment;
        using var stop = new CancellationTokenSource();
        mock.Respond = () => { stop.Cancel(); return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Assignment) }; };
        try { await backend.DiscoverAsync(stop.Token); throw new InvalidOperationException("Late catalog accepted"); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        mock.Respond = null;
        int attempts = 0, initial = mock.Gets;
        var engines = await backend.DiscoverAsync(ct, () => attempts++);
        Require(attempts == 1 && mock.Gets == initial + 1);
        Require(engines.Length == 2 && engines[0].Preference == "assigned/low" && mock.Posts == 0);
        await Reject(() => backend.ExchangeAsync(engines[0] with { Workspace = "changed" }, Sdp, ct));
        mock.Discovery = """{"other":{"url":"https://chatgpt.com/realtime/sd"}}""";
        int rechecks = mock.Gets;
        var missing = await Reject(() => backend.ExchangeAsync(engines[0], Sdp, ct), CodexIssue.NoAssignment);
        Require(missing.MissingAssignment == AssignmentShape.NestedKnownTarget && mock.Gets == rechecks + 1 && mock.Posts == 0);
        mock.Discovery = Assignment;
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
