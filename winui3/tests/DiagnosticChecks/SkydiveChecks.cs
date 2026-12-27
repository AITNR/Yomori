using System.Net;
using System.Text.Json;
using Yomori.Services;

internal static class SkydiveChecks
{
    private const string Audio = "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=rtpmap:111 opus/48000/2\r\na=inactive\r\n";
    private const string Sdp = "v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 102\r\na=rtpmap:102 H264/90000\r\na=sendonly\r\n" +
        Audio + "m=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n";
    private static readonly string VoiceOffer = Sdp.Replace("a=inactive", "a=sendonly\r\na=msid:window voice\r\na=ssrc:123 cname:voice");
    private static readonly string Accepted = Sdp.Replace("a=sendonly", "a=recvonly");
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
        public string Answer = Accepted, Model = "sd-fast";
        public bool WithTask, WithVoice;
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
            Require(transport.GetProperty("sdp").GetString() == (WithVoice ? VoiceOffer : Sdp));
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

    private sealed class SlowError(CancellationTokenSource? caller = null) : MemoryStream(new byte[] { 1 })
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            caller?.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }
    }

    private static async Task RejectionEvidence()
    {
        static async Task<SkydiveRejection> Check(string body, SkyErrorForm form, int code = 0)
        {
            using var content = new StringContent(body);
            var result = await SkydiveRejection.ReadAsync(content, default, default);
            Require(result.Form == form && result.Code == code && !result.Hint().Contains(Sentinel));
            return result;
        }
        await Check("", SkyErrorForm.Empty);
        await Check(new string('x', 16385), SkyErrorForm.TooLarge);
        await Check("<html>private-sentinel</html>", SkyErrorForm.Unreadable);
        await Check("""{"error":{"message":"invalid sdp","Message":"private-sentinel"}}""", SkyErrorForm.Duplicate);
        await Check("""{"private":{"message":"invalid sdp"}}""", SkyErrorForm.NoDetail);
        await Check("""{"error":{"param":"private-sentinel"}}""", SkyErrorForm.UnknownParameter);
        var ambiguous = await Check("""{"error":{"param":"session.model","message":"invalid transport.sdp"}}""", SkyErrorForm.ConflictingFields);
        Require(ambiguous.Parameters == 1 << (int)SkyField.Model && ambiguous.Mentions == 1 << (int)SkyField.Sdp);
        var combined = await Check("""{"error":{"code":"model_not_found","message":"The model sd-fast does not exist or you do not have access to it."}}""", SkyErrorForm.ConflictingReasons);
        Require(combined.Reasons == ((1 << (int)SkyReason.Access) | (1 << (int)SkyReason.Unavailable)));
        var unknown = await Check("""{"error":{"message":"private-sentinel","code":"bad_request"}}""", SkyErrorForm.Unrecognized);
        Require(unknown.Features == (1 << 21));
        await Check("""{"error":{"param":"transport.sdp","message":"SDP offer missing audio track"}}""", SkyErrorForm.Classified, 171);
        await Check("""{"error":{"message":"SDP offer missing audio track","param":"transport.sdp"}}""", SkyErrorForm.Classified, 171);
        await Check("""{"detail":{"error":{"message":"Unsupported parameter: session.computer.timing"}}}""", SkyErrorForm.Classified, 92);
        await Check("""{"error":{"code":"invalid_value","param":"session.computer.timing.client_monotonic"}}""", SkyErrorForm.Classified, 93);
        Console.WriteLine("PASS Skydive rejection evidence: distinct empty, opaque, duplicate, nested, SDP child and conflicting clues");
    }

    private static async Task Rejections(Fake mock, SkydiveBackend backend, SkydiveEngine engine)
    {
        var cases = new (string Body, int Detail)[]
        {
            ("""{"error":{"type":"invalid_request_error","code":"missing_required_parameter","param":"session.computer.timing","message":"private-sentinel"}}""", 91),
            ("""{"error":{"code":"model_not_found","message":"The model sd-fast does not exist"}}""", 15),
            ("""{"error_description":"Unsupported parameter: 'session.computer.reasoning_effort'"}""", 22),
            ("""{"error":{"message":"Invalid SDP offer: private-sentinel"}}""", 143),
            ("""{"error":{"message":"SDP offer missing audio track"}}""", 171),
            ("""{"detail":[{"loc":["body","session","input",0],"msg":"Field required","type":"missing","input":"private-sentinel"}]}""", 31),
            ("""{"error":{"code":"invalid_value","param":"transport.dcid","message":"private-sentinel"}}""", 153),
            ("""{"error":{"message":"Access denied"}}""", 4),
            ("""{"error":{"code":"unsupported_parameter","param":"session.computer.keyboard.keys"}}""", 62),
            ("""{"error":{"code":"invalid_value","param":"private-sentinel"}}""", 0),
            ("""{"error":{"param":"session.model","message":"Invalid transport.sdp"}}""", 0),
            ("""{"error":{"param":"session.model","param":"session.input"}}""", 0),
            ("""{"error":{"param":"session.model","code":"missing","message":"Invalid value"}}""", 0),
            ("""{"unexpected":{"param":"session.model"},"error":{"message":"private-sentinel"}}""", 0),
            ("""{"error":{"message":"invalid sdp"},"ignored":[[[[[[[[[0]]]]]]]]]}""", 0),
            ("""{"error":{"message":"invalid sdp"}}""" + new string(' ', 16384), 0),
            ("{\"error\":{\"message\":\"invalid sdp", 0), ("<html>private-sentinel invalid model</html>", 0), ("", 0)
        };
        Task<byte[]> Call(CancellationToken ct = default) => backend.ExchangeAsync(engine, Sdp, null, ct);
        var saved = FailureLog.FailureObserver;
        var observed = new List<string>();
        try
        {
            FailureLog.FailureObserver = (operation, _, _) => observed.Add(operation);
            foreach (var (body, detail) in cases)
            {
                mock.Status = detail % 2 == 0 ? HttpStatusCode.BadRequest : HttpStatusCode.UnprocessableEntity;
                mock.Respond = () => new HttpResponseMessage(mock.Status) { Content = new StringContent(body), ReasonPhrase = Sentinel };
                int before = mock.Posts;
                var failure = await Reject(() => Call(), CodexIssue.HttpFailure);
                Require(mock.Posts == before + 1 && failure.Message.Contains($"HTTP {(int)mock.Status}：") &&
                    failure.Message.Contains($"诊断 {detail:D3}）") && !failure.Message.Contains("private-"));
            }
            mock.Status = HttpStatusCode.BadRequest;
            mock.Respond = () => new HttpResponseMessage(mock.Status) { Content = new StreamContent(new SlowError()) };
            var timeout = await Reject(() => Call(), CodexIssue.HttpFailure);
            Require(timeout.Message.Contains("HTTP 400：") && timeout.Message.Contains("诊断 000）"));
            using var cancel = new CancellationTokenSource();
            mock.Respond = () => new HttpResponseMessage(mock.Status) { Content = new StreamContent(new SlowError(cancel)) };
            int calls = mock.Posts;
            try { await Call(cancel.Token); throw new InvalidOperationException("cancel ignored"); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { Require(mock.Posts == calls + 1); }
            Require(observed.Contains("sky.signal-http") && observed.All(name => !name.Contains(Sentinel)));
            Require(!observed.Any(name => name.StartsWith("sky.signal-") && name != "sky.signal-http"));
        }
        finally { FailureLog.FailureObserver = saved; mock.Respond = null; mock.Status = HttpStatusCode.OK; }
        Console.WriteLine("PASS Skydive 400/422: bounded diagnostics, parameter conflicts, redaction, timeout, cancellation and single POST");
    }

    private static void InputSelection()
    {
        var usb = new SkyAudioInput("usb", "Interface", 7);
        var virtualMic = new SkyAudioInput("virtual", "Other", 0);
        var mic = new SkyAudioInput("mic", "Mic", 1);
        Require(usb.SystemDefault && usb.Communications && usb.Line);
        Require(SkyAudioInput.Select([usb, virtualMic], "") == null);
        Require(SkyAudioInput.Select([virtualMic], "") == null);
        Require(SkyAudioInput.Select([usb, virtualMic], "usb") == usb);
        Require(SkyAudioInput.Select([mic], "usb") == null && SkyAudioInput.Select([mic], "") == mic);
        Require(SkyAudioInput.Select([mic, mic], "mic") == null);
        foreach (bool preference in new[] { true, false })
        {
            Require(!SkyAudioInput.Requested(false, false, false, preference));
            Require(SkyAudioInput.Requested(false, false, true, preference) == preference);
            Require(SkyAudioInput.Requested(false, true, false, preference));
            Require(!SkyAudioInput.Requested(true, true, true, preference));
        }
    }

    private static void AgentLifecycle()
    {
        string client = Guid.NewGuid().ToString("N"), id = Guid.NewGuid().ToString("N"), target = Guid.NewGuid().ToString("N");
        var start = JsonSerializer.SerializeToElement(new { action = "start", channel = "a", target, scope = "window", strategy = "auto", request = id, text = Sentinel });
        Require(SkyAgentRequest.Parse(start, client) is { Action: "start" } && SkyAgentRequest.Parse(start, null) == null);
        Require(SkyAgentRequest.Parse(JsonSerializer.SerializeToElement(new { action = "targets", voice = true }), client) == null);
        Require(SkyAgentRequest.Parse(JsonSerializer.SerializeToElement(new { action = "resume", operation = id, target }), client) == null);
        using var duplicate = JsonDocument.Parse("""{"action":"status","action":"targets"}""");
        Require(SkyAgentRequest.Parse(duplicate.RootElement, client) == null);
        using var listener = new CancellationTokenSource();
        using var replacement = new CancellationTokenSource();
        var progress = new SkyAgentProgress(client, id, 1, listener.Token);
        Require(progress.Current(listener.Token) && !progress.Current(replacement.Token));
        Require(progress.Replay(client, id) && !progress.Replay(target, id) && !progress.BelongsTo(target, progress.Id));
        Require(progress.BelongsTo(client, progress.Id) && progress.Fresh(15000) && !progress.Touch(15001));
        var control = new SkyRunControl(null) { InstructionStatus = progress.Instruction };
        using var source = new CancellationTokenSource();
        control.Attach(source);
        Require(!progress.Queue(control, target, Sentinel));
        control.Ready(); progress.Update("running");
        Require(progress.Queue(control, target, Sentinel) && !progress.Queue(control, target, Sentinel));
        control.Pause(); progress.Update("paused");
        Require(control.TakeInstruction() == null && !progress.Queue(control, id, Sentinel));
        progress.Finish("cancelled", 15002);
        string snapshot = JsonSerializer.Serialize(progress.Snapshot());
        progress.Finish("ended_unverified", 15003); progress.Update("running", 2);
        Require(progress.Terminal && snapshot == JsonSerializer.Serialize(progress.Snapshot()) && !snapshot.Contains(Sentinel));
        var retiring = new SkyAgentProgress(client, id, 10, listener.Token);
        listener.Cancel();
        Require(!retiring.Fresh(11) && !retiring.Touch(11) && !progress.Current(listener.Token));
    }

    private static void Hybrid()
    {
        var policy = new InputPolicy("auto", 150, 80, true);
        byte[] pattern = Enumerable.Range(0, 256).Select(i => (byte)((i * 137 + i * i) % 251)).ToArray();
        byte[] shifted = [.. pattern.Skip(1), (byte)0];
        Require(CameraFeedback.Consistent(pattern, shifted, 60, 0));
        Require(!CameraFeedback.Consistent(pattern, shifted, -60, 0) && !CameraFeedback.Consistent(pattern, pattern, 60, 0));
        byte[] vertical = [.. pattern.Skip(16), .. new byte[16]];
        Require(CameraFeedback.Consistent(pattern, vertical, 0, 40) && !CameraFeedback.Consistent(pattern, vertical, 0, -40));
        var pinned = new InputModeResolver(new("absolute"));
        pinned.Sample(10, "relative"); pinned.Sample(11, "relative"); Require(!pinned.Stable);
        pinned.Sample(12, "absolute"); pinned.Sample(13, "absolute"); Require(pinned.Stable);
        pinned.Reset(); Require(!pinned.Stable);
        var mode = new InputModeResolver(policy);
        var commands = new SkydiveCommands();
        ControlAction? Read(string body) => commands.Interpret(new("id", System.Text.Json.Nodes.JsonNode.Parse(body)!.AsObject(),
            Environment.TickCount64), "123456", mode, policy, 10, 1280, 720, 1920, 1080);
        void Deny(string body)
        {
            try { Read(body); } catch (CodexFailure) { return; }
            throw new InvalidOperationException("Unverified input");
        }
        const string menu = """{"type":"label","text":"123456 menu"}""";
        const string camera = """{"type":"label","text":"123456 camera"}""";
        const string click = """{"type":"click","x":640,"y":360}""";
        mode.Sample(1, "absolute"); Deny(menu);
        mode.Sample(2, "absolute"); Deny(camera); Read(menu);
        Require(Read(click) is { Kind: "click", X: 960, Y: 540 }); Deny(click);
        Read(menu); Deny("""{"type":"press","key":"alt+tab"}""");
        Read(menu); var epoch = mode.Epoch;
        mode.Sample(3, "relative"); Require(!mode.Stable && epoch != mode.Epoch);
        mode.Sample(4, "relative"); Deny(click); Read(camera); Deny(click);
        Read(camera); Require(Read("""{"type":"move_relative","dx":20,"dy":10}""") is { X: 30, Y: -8 });
        mode.Sample(5, "unknown"); Deny(camera);
        mode.Sample(6, "absolute"); Require(!mode.Stable);
        mode.Sample(7, "absolute"); Read(menu); Deny("""{"type":"click","x":1280,"y":0}""");
        Read(menu); Require(Read("""{"type":"computer.hotkey","keys":["Shift","w"]}""") is { Key: "shift+w", Hold: 50 });
        Read(menu); Require(Read("""{"type":"press","character":"A","modifiers":["shift"]}""") is { Key: "shift+a" });
        Read(menu); Require(Read("""{"type":"computer.hold","key":"up","duration_ms":300}""") is { Key: "up", Hold: 300 });
        Read(menu); Require(Read("""{"type":"hold","keys":["s"],"ms":20}""") is { Key: "s", Hold: 20 });
        Read(menu); Require(Read("""{"type":"drag","from":{"x":200,"y":100},"to":{"x":{"absolute":400},"y":300}}""") is
            { Kind: "drag", X: 300, Y: 150, EndX: 600, EndY: 450 });
        Read(menu); Require(Read("""{"type":"computer.drag","points":[{"x":200,"y":100},{"x":400,"y":300}]}""") is
            { Kind: "drag", X: 300, Y: 150, EndX: 600, EndY: 450 });
        Read(menu); Require(Read("""{"type":"scroll","x":200,"y":120,"delta_x":0,"delta_y":-120}""") is { Kind: "wheel", Delta: -1 });
        Read(menu); Require(Read("""{"type":"click","x":320,"y":240,"modifiers":[]}""") is { Kind: "click" });
        foreach (string bad in new[] {
            """{"type":"hold","key":"w"}""", """{"type":"hold","key":"w","ms":301}""",
            """{"type":"hold","key":"w","ms":1,"duration_ms":2}""", """{"type":"key","key":"w","keys":["a"]}""",
            """{"type":"press","key":"tab","modifiers":["alt"]}""", """{"type":"hotkey","keys":["ctrl","v"]}""",
            """{"type":"key","key":"shift+shift+w"}""", """{"type":"press","keys":["shift","ctrl","s"]}""",
            """{"type":"drag","button":"left"}""", """{"type":"drag","from":{"x":200,"y":100}}""",
            """{"type":"drag","points":[{"x":200,"y":100},{"x":400,"y":300},{"x":500,"y":200}]}""",
            """{"type":"drag","from":{"x":{"relative":200},"y":100},"to":{"x":400,"y":300}}""",
            """{"type":"click","x":320,"y":240,"modifiers":["shift"]}""", """{"type":"scroll","x":200,"y":100,"dy":1,"scroll_y":-1}""" })
        { Read(menu); Deny(bad); Deny(click); }
        Read(menu); mode.Reset(); mode.Sample(8, "absolute"); mode.Sample(9, "absolute"); Read(menu);
        Require(Read(click) is { Kind: "click" });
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
        long now = Environment.TickCount64;
        foreach (var stopKind in new[] { "stop", "computer.stop", "hangup", "computer.hangup" })
        {
            var commands = new SkydiveCommands();
            var queued = new List<SkydiveCommands.Ready>();
            try
            {
                queued.AddRange(commands.Ingest(Batch(1, Ready("drag", new { type = "drag", x = 400, y = 200, end_x = 500, end_y = 300 }),
                    Ready("end", new { type = stopKind }))));
                throw new InvalidOperationException("Stop was queued behind input");
            }
            catch (CodexFailure cancelledByService) when (cancelledByService.Issue == CodexIssue.Cancelled) { Require(queued.Count == 0); }
        }
        Require(new SkydiveCommands().Ingest(Batch(1, Ready("finish", new { type = "task.finish" }))).Single().Kind == "task.finish");
        var split = new SkydiveCommands(() => now);
        var begin = new { op = "begin", command_id = "label", command = new { type = "computer.label" } };
        var append = new { op = "delta", command_id = "label", field = "text", append = "123456" };
        var done = new { op = "ready", command_id = "label" };
        Require(split.Ingest(Batch(7, begin)).Count == 0);
        now += 20;
        Require(split.Ingest(Batch(7, append)).Count == 0);
        var full = split.Ingest(Batch(7, done)).Single();
        Require(full.Kind == "label" && full.Body["text"]!.GetValue<string>() == "123456" && full.Received == now - 20);
        Deny(() => split.Ingest(Batch(7, done)));
        Deny(() => split.Ingest(Batch(7, Ready("other", new { type = "click" }))));
        Deny(() => split.Ingest(Batch(6, Ready("old", new { type = "click" }))));
        var stale = new SkydiveCommands(() => now);
        stale.Ingest(Batch(8, begin));
        now += 5000;
        Deny(() => stale.Ingest(Batch(8, done)));
        var conflict = new SkydiveCommands();
        conflict.Ingest(Batch(9, begin));
        Deny(() => conflict.Ingest(Batch(9, Ready("label", new { type = "click", x = 320, y = 180 }))));
        var cancelled = new SkydiveCommands();
        cancelled.Ingest(Batch(10, begin));
        Deny(() => cancelled.Ingest(Batch(10, new { op = "cancelled", command_id = "label" })));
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

    private static async Task ConsoleChecks()
    {
        long now = 0;
        var round = new SkyConsoleRound(() => now);
        foreach (var idle in new[] { 30001, 90001, 125001, 300001 })
        {
            now = idle;
            Require(!round.Active && !round.Expired && !round.Allows(now));
        }
        round.Start();
        Require(!round.Allows(now));
        round.Published(true);
        Require(!round.Allows(now) && round.Allows(++now));
        long previous = now;
        now += 89000;
        round.Start(); // a correction does not reset the 90 second budget
        round.Published(true);
        Require(!round.Allows(previous) && round.Allows(++now));
        now += 1000;
        Require(round.Expired && !round.Allows(now));
        round.End(); now += 300001;
        Require(!round.Active && !round.HasText && !round.Expired);
        round.Start(); round.Published(false);
        Require(!round.HasText && !round.Allows(previous) && round.Allows(++now));
        round.End();
        var commands = new SkydiveCommands();
        SkydiveCommands.Ready Finish(string proof) => new("label", new System.Text.Json.Nodes.JsonObject
            { ["type"] = "label", ["text"] = proof + " done" }, Environment.TickCount64);
        SkydiveCommands.Ready Done() => new("end", new System.Text.Json.Nodes.JsonObject { ["type"] = "task.finish" }, Environment.TickCount64);
        Require(!commands.ConsumeFinish(Done(), "123456", 1));
        Require(commands.AcceptFinishLabel(Finish("123456"), "123456", 1));
        commands.ClearProof();
        Require(!commands.ConsumeFinish(Done(), "123456", 1));
        Require(!commands.AcceptFinishLabel(Finish("123456"), "654321", 2));
        Require(commands.AcceptFinishLabel(Finish("654321"), "654321", 2));
        Require(commands.ConsumeFinish(Done(), "654321", 2) && !commands.ConsumeFinish(Done(), "654321", 2));
        foreach (bool voice in new[] { false, true })
        {
            var handler = new Fake { WithVoice = voice, Answer = voice ? Accepted.Replace("a=inactive", "a=recvonly") : Accepted };
            using var backend = new SkydiveBackend(Token(), "user", handler);
            var engine = new SkydiveEngine("workspace", "sd-fast", "low");
            string offer = voice ? VoiceOffer : Sdp;
            await Reject(() => backend.ExchangeAsync(engine, offer, Sentinel, default, () => { }, voice, true, true), CodexIssue.Signaling);
            await Reject(() => backend.ExchangeAsync(engine, offer, null, default, null, voice, true, true), CodexIssue.Signaling);
            await backend.ExchangeAsync(engine, offer, null, default, () => { }, voice, true, true);
            Require(handler.Posts == 1);
            using var segment = new CancellationTokenSource();
            var phases = new List<string>();
            var control = new SkyRunControl(voice ? "synthetic" : null) { LocalConsole = true,
                InstructionStatus = (_, state) => phases.Add(state) };
            control.Attach(segment);
            Require(!control.SubmitLocal("early"));
            control.Ready();
            Require(!control.MediaReady && !control.Sharing && !control.Voice.Enabled);
            Require(!control.SubmitLocal(" ") && !control.SubmitLocal(new string('a', 801)) && !control.SubmitLocal("a\nb"));
            Require(!control.Enqueue(Guid.NewGuid().ToString("N"), "foreign"));
            var ids = new HashSet<string>();
            foreach (string text in new[] { "第一条", "第二条", new string('中', 800) })
            {
                Require(control.SubmitLocal(text) && !control.SubmitLocal(text) && control.HasInstruction);
                var item = control.TakeInstruction()!.Value;
                Require(item.Text == text && ids.Add(item.Id) && !control.SubmitLocal("duplicate"));
                control.Sent("stale"); Require(control.Sending);
                control.Sent(item.Id); Require(!control.Sending && phases[^1] == "sent");
            }
            Require(control.SubmitLocal("cancel-at-round-end"));
            control.BeginClosing();
            Require(!control.SubmitLocal("too-late") && control.TakeInstruction() == null && phases[^1] == "discarded");
            control.Idle();
            Require(!control.ClosingRound && !control.MediaReady && !control.Sharing);
            Require(control.SubmitLocal("pending"));
            var pending = control.TakeInstruction()!.Value;
            control.Pause(); control.Sent(pending.Id);
            Require(phases[^1] == "unknown" && !control.SubmitLocal("while paused") && !control.Sending);
            var resume = control.WaitForResumeAsync(default);
            control.Resume(); await resume;
            using var next = new CancellationTokenSource();
            control.Attach(next); control.Ready();
            Require(!control.Voice.Enabled && control.TakeInstruction() == null && control.SubmitLocal("new"));
            control.Disconnect(); Require(!control.Sending && !control.SubmitLocal("closed"));
        }
        Console.WriteLine("PASS Skydive local console: empty launch, idle deadlines, repeated text, no replay, voice isolation");
    }

    private static async Task VoiceChecks()
    {
        var answer = Accepted.Replace("a=inactive", "a=recvonly");
        Require(SkydiveBackend.ValidMedia(VoiceOffer, false, true) && SkydiveBackend.ValidMedia(answer, true, true));
        Require(!SkydiveBackend.ValidMedia(VoiceOffer, false) && !SkydiveBackend.ValidMedia(answer, true));
        Require(!SkydiveBackend.ValidMedia(Sdp, false, true) && !SkydiveBackend.ValidMedia(Accepted, true, true));
        Require(!SkydiveBackend.ValidMedia(answer.Replace("a=recvonly", "a=sendrecv"), true, true));
        Require(!SkydiveBackend.ValidMedia(answer.Replace("m=audio 9", "m=audio 0"), true, true));
        var handler = new Fake { WithVoice = true, WithTask = true, Answer = answer };
        var engine = new SkydiveEngine("workspace", "sd-fast", "low");
        using var backend = new SkydiveBackend(Token(), "user", handler);
        await Reject(() => backend.ExchangeAsync(engine, VoiceOffer, null, default, () => { }, true), CodexIssue.Signaling);
        await Reject(() => backend.ExchangeAsync(engine, VoiceOffer, Sentinel, default, () => { }), CodexIssue.Signaling);
        Require(handler.Posts == 0);
        await backend.ExchangeAsync(engine, VoiceOffer, Sentinel, default, () => { }, true);
        Require(handler.Posts == 1);
        Console.WriteLine("PASS Skydive voice SDP: explicit send-only, no remote audio, no microphone during connection check");

        using var segment = new CancellationTokenSource();
        var control = new SkyRunControl("test");
        control.Attach(segment);
        long testClock = 0;
        var clocked = new SkyVoiceGate(() => testClock);
        clocked.SetReady();
        long old = clocked.Enable();
        testClock = 15000;
        Require(clocked.Enable() > old && !clocked.Current(old));
        var gate = control.Voice;
        byte Flag(byte[] packet)
        {
            byte result = 255;
            gate.Commit(packet, value => result = value);
            return result;
        }
        Require(gate.Enable() == 0 && !gate.Enabled);
        control.Ready();
        long first = gate.Enable();
        Require(first > 0 && gate.Enabled && gate.Enable() == 0);
        var samples = System.Runtime.InteropServices.Marshal.AllocHGlobal(1920);
        try
        {
            var synthetic = new byte[1920];
            Array.Fill(synthetic, (byte)40);
            System.Runtime.InteropServices.Marshal.Copy(synthetic, 0, samples, synthetic.Length);
            Require(!gate.Push(first, samples, 1));
            for (int i = 0; i < 8; i++) Require(gate.Push(first, samples, 960));
            var frame = gate.Take()!;
            Require(frame.Length == 1945 && BitConverter.ToInt64(frame, 8) == 5 && gate.Level > 0 && Flag(frame) == 1);
            gate.Mute();
            Require(Flag(frame) == 0 && gate.Take() == null && !gate.Push(first, samples, 960));
            long next = gate.Enable();
            Require(next > first && gate.Push(next, samples, 960) && Flag(frame) == 0);
            var late = gate.Take()!;
            Array.Clear(late, 16, 8);
            Require(Flag(late) == 0);
            control.Pause();
            Require(segment.IsCancellationRequested && !gate.Enabled && !control.Connected && control.Paused && gate.Enable() == 0);
            var resume = control.WaitForResumeAsync(default);
            Require(control.CanResume && !resume.IsCompleted);
            control.Resume();
            await resume;
            using var second = new CancellationTokenSource();
            control.Attach(second);
            control.Ready();
            Require(!gate.Enabled && !gate.Push(next, samples, 960) && !gate.NonSilentAudioSent);
            var resumed = gate.Enable();
            Array.Clear(synthetic);
            System.Runtime.InteropServices.Marshal.Copy(synthetic, 0, samples, synthetic.Length);
            for (int i = 0; i < 10; i++)
            {
                Require(gate.Push(resumed, samples, 960));
                gate.MarkSent(gate.Take()!);
            }
            Require(!gate.NonSilentAudioSent);
            for (int i = 0; i < 1920; i += 4) synthetic[i + 1] = 12;
            System.Runtime.InteropServices.Marshal.Copy(synthetic, 0, samples, synthetic.Length);
            for (int i = 0; i < 6; i++)
            {
                Require(gate.Push(resumed, samples, 960));
                gate.MarkSent(gate.Take()!);
                Require(gate.NonSilentAudioSent == (i == 5));
            }
            Require(!gate.AfterVoice(0) && gate.AfterVoice(Environment.TickCount64 + 1));
            control.Disconnect();
            Require(gate.Enable() == 0);
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(samples); }
        Console.WriteLine("PASS Skydive voice gate: bounded PCM, mute, stale frames, pause, resume muted, disconnect");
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
        Require(SkydiveBackend.ValidMedia(Sdp, false) && SkydiveBackend.ValidMedia(Accepted, true));
        Require(SkydiveBackend.ValidMedia(Accepted.Replace("111 opus", "111  OPUS"), true));
        Require(SkydiveBackend.ValidMedia(Accepted.Replace("m=audio 9", "m=audio 0"), true));
        Require(!SkydiveBackend.ValidMedia(Sdp.Replace("m=audio 9", "m=audio 0"), false));
        foreach (var (sample, expected) in new[] {
            (Accepted.Replace("a=inactive", "a=recvonly"), SkydiveBackend.MediaIssue.AudioDirection),
            (Accepted.Replace("a=inactive", "a=inactive\r\na=SSRC:1"), SkydiveBackend.MediaIssue.AudioSource),
            (Accepted.Replace("111 opus", "110 opus"), SkydiveBackend.MediaIssue.Opus),
            (Accepted.Replace("H264/90000", "VP8/90000"), SkydiveBackend.MediaIssue.H264),
            (Accepted.Replace("webrtc-datachannel", "unknown"), SkydiveBackend.MediaIssue.DataChannel),
            (Accepted.Replace("a=recvonly", "a=sendrecv"), SkydiveBackend.MediaIssue.VideoDirection),
            (Accepted.Replace(Audio, Audio + Audio), SkydiveBackend.MediaIssue.Sections) })
            Require(SkydiveBackend.InspectMedia(sample, true, false) == expected);
        foreach (var section in new[] { "", Audio + Audio, Audio.Replace("a=inactive", "a=sendrecv"),
            Audio.Replace("a=inactive", "a=recvonly"), Audio.Replace("a=inactive", "a=sendonly"),
            Audio.Replace("a=inactive", ""), Audio + "a=ssrc:123\r\n", Audio + "a=msid:stream voice\r\n",
            Audio + "a=sendrecv\r\n", Audio.Replace("opus/48000/2", "H264/90000"), Audio.Replace("111 opus", "110 opus") })
        {
            Require(!SkydiveBackend.ValidMedia(Sdp.Replace(Audio, section), false));
            Require(!SkydiveBackend.ValidMedia(Accepted.Replace(Audio, section), true));
        }
        Require(!SkydiveBackend.ValidMedia(Sdp, true) && !SkydiveBackend.ValidMedia(Accepted, false));
        Console.WriteLine("PASS Skydive SDP: inactive Opus only, no audio source, reject live or ambiguous directions");
        await ConsoleChecks();
        await VoiceChecks();
        Commands();
        Hybrid();
        AgentLifecycle();
        InputSelection();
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
        await RejectionEvidence();
        await Rejections(mock, backend, engine);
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
        mock.Answer = Accepted.Replace("a=inactive", "a=sendrecv");
        var unsafeAnswer = await Reject(Call, CodexIssue.Signaling);
        Require(unsafeAnswer.Message.Contains("未应用应答"));
        mock.Answer = Accepted + "m=audio 9\r\n";
        await Reject(Call, CodexIssue.Signaling);
        mock.Answer = Accepted;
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
