using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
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
        public byte[]? LastBody;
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
            Require(req.Version == HttpVersion.Version20 && req.VersionPolicy == HttpVersionPolicy.RequestVersionOrLower);
            Require(req.Content!.Headers.ContentType?.ToString() == "application/json" &&
                req.Headers.UserAgent.ToString() == "Yomori/1.0 (Windows) SkydiveEvents/1");
            LastBody = await req.Content.ReadAsByteArrayAsync(token);
            var body = System.Text.Encoding.UTF8.GetString(LastBody);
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
    private static Task<byte[]> ExchangeFixture(SkydiveBackend backend, SkydiveEngine engine, string sdp, string? task,
        CancellationToken ct, Action? authorize = null)
    {
        using var stream = typeof(SkydiveChecks).Assembly.GetManifestResourceStream("skydive_bootstrap.json")!;
        var fixture = JsonNode.Parse(stream)!;
        var session = fixture["session"]!;
        session["model"] = engine.Model;
        session["computer"]!["reasoning_effort"] = engine.Effort;
        if (task == null) session["input"] = new JsonArray();
        else session["input"]![0]!["content"]![0]!["text"] = task;
        fixture["transport"]!["sdp"] = sdp;
        var data = JsonSerializer.SerializeToUtf8Bytes(fixture);
        return backend.ExchangeNativeAsync(engine, data, task, ct, authorize);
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
        Task<byte[]> Call(CancellationToken ct = default) => ExchangeFixture(backend, engine, Sdp, null, ct);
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

    private static void RelativeInput()
    {
        static SkydiveCommands.Ready Cmd(string id, object body) => new(id, JsonSerializer.SerializeToNode(body)!.AsObject(), 1);
        static JsonObject Map(object cmd, string mode = "relative", bool app = true, InputPolicy? policy = null) =>
            SkyPointer.ForInput(Cmd("a", cmd), mode, app, policy ?? new InputPolicy("auto"));
        static void Denied(Action run)
        {
            try { run(); } catch (SkyRefusal) { return; }
            throw new InvalidOperationException("Invalid motion was accepted");
        }
        static void Delta(JsonObject cmd, int dx, int dy) => Require(cmd.Count == 3 && cmd["type"]!.GetValue<string>() == "move_relative" &&
            cmd["dx"]!.GetValue<int>() == dx && cmd["dy"]!.GetValue<int>() == dy);
        var liveMode = new InputModeResolver(new("auto"), live: true);
        liveMode.Sample(1,"relative");
        Require(liveMode.Stable && liveMode.Mode == "relative");
        liveMode.Sample(2,"absolute");
        Require(liveMode.Stable && liveMode.Mode == "absolute");
        Delta(SkyPointer.ForInput(Cmd("wide", new { type = "move", x = new { relative = 800 }, y = new { relative = -650 } }),
            "relative", true, new("auto",150,50,true), live: true),1200,325);
        Denied(() => SkyPointer.ForInput(Cmd("mix", new { type = "move", x = 600, y = new { relative = -650 } }),
            "relative", true, new("auto"), live: true));
        Console.WriteLine("PASS Skydive live axes: one frame, full delta, no mixed-axis rotation");
        var x = new { type = "move", x = new { relative = -80 } };
        var y = new { type = "move", y = new { relative = 72 } };
        var diagonal = new { type = "move", x = new { relative = 13.75 }, y = new { relative = -16.1 } };
        var raw = new { type = "move_relative", dx = 160, dy = -40 };
        Delta(Map(x), -80, 0); Delta(Map(y), 0, 72); Delta(Map(diagonal), 14, -16);
        Delta(Map(raw, policy: new InputPolicy("auto", 200, 50, true)), 240, 20);
        Delta(Map(diagonal, policy: new InputPolicy("relative", 150, 100, true)), 21, 16);
        var menu = Map(new { type = "move", x = new { relative = -1.5 }, y = 100 }, "absolute");
        Require(menu["type"]!.GetValue<string>() == "move" && menu["x"]!["relative"]!.GetValue<int>() == -2 && menu["y"]!.GetValue<int>() == 100);
        Require(Map(new { type = "drag" })["type"]!.GetValue<string>() == "drag");
        Denied(() => Map(x, app: false)); Denied(() => Map(raw, "absolute"));
        Denied(() => Map(new { type = "move", x = 720, y = 360 }));
        Denied(() => Map(new { type = "move", x = new { relative = 10 }, y = 0 }));
        Denied(() => Map(new { type = "move", x = new { relative = 240.4 } }));
        Denied(() => Map(new { type = "move_relative", dx = 0, dy = -240.1 }));
        Denied(() => Map(new { type = "move", x = new { relative = 0.1 } }));
        Denied(() => Map(new { type = "move", y = new { relative = false } }));
        Require((int)SkyDeny.Voice == 12);
        foreach (bool desktop in new[] { false, true })
        {
            var group = new SkyCommandGroup(1, 1, [Cmd("a", x), Cmd("b", diagonal), Cmd("c", raw)]);
            foreach (var id in new[] { "a", "b", "c" })
            {
                var item = group.Actions(desktop, shell: false, relative: true).Single();
                Require(item.Id == id && SkyPointer.ForInput(item, "relative", true, new("auto"))["type"]!.GetValue<string>() == "move_relative");
                Require(item.Kind == (id == "c" ? "move_relative" : "move"));
                group.Succeed(100, 1000);
            }
            using var reply = JsonDocument.Parse(group.TakeReceipt());
            Require(reply.RootElement.GetProperty("results").EnumerateArray().Select(i => i.GetProperty("id").GetString())
                .SequenceEqual(new[] { "a", "b", "c" }));
            try { group.TakeReceipt(); throw new InvalidOperationException("Repeated motion result"); }
            catch (CodexFailure e) when (e.Issue == CodexIssue.Protocol) { Require(group.Complete); }
        }
        var interrupted = new SkyCommandGroup(2, 2, [Cmd("a", x), Cmd("b", y), Cmd("c", raw)]);
        interrupted.Succeed(100, 1000); interrupted.Deny(SkyDeny.Mode);
        using var partial = JsonDocument.Parse(interrupted.TakeReceipt());
        Require(partial.RootElement.GetProperty("results").EnumerateArray().Select(i => i.GetProperty("s").GetString())
            .SequenceEqual(new[] { "succeeded", "failed", "skipped" }));
        var held = new SkyCommandGroup(3, 3, [Cmd("h", new { type = "hold" }), Cmd("m", x), Cmd("r", new { type = "release" })]);
        Require(held.Actions(relative: true).Single().Id == "h");
        held.Succeed(100, 1000);
        Require(held.Actions(relative: true).Single().Id == "m");
        held.Interrupt(0, 1001);
        using var heldAck = JsonDocument.Parse(held.TakeReceipt());
        Require(held.Finish && held.Interrupted && heldAck.RootElement.GetProperty("results").EnumerateArray()
            .Select(i => i.GetProperty("s").GetString()).SequenceEqual(new[] { "succeeded", "interrupted", "skipped" }));
        Console.WriteLine("PASS Skydive direct movement: axes, gains, menu, grouped input, refusal and one receipt");
    }

    private static void Hybrid()
    {
        var policy = new InputPolicy("auto", 150, 80, true);
        var pinned = new InputModeResolver(new("absolute"));
        pinned.Sample(10, "relative"); pinned.Sample(11, "relative"); Require(!pinned.Stable);
        pinned.Sample(12, "absolute"); pinned.Sample(13, "absolute"); Require(pinned.Stable);
        pinned.Reset(); Require(!pinned.Stable);
        var mode = new InputModeResolver(policy);
        var scene = SkyPointer.Read("""{"mode":"absolute","client":[0,0,1920,1080],"cursor":[101,201]}""", 1920, 1080);
        Require(scene.Contains(0,0) && scene.Contains(1919,1079) && !scene.Contains(1920,1080));
        mode.Sample(1,"absolute"); Require(!mode.Stable);
        mode.Sample(2,"absolute"); Require(mode.Stable);
        var epoch=mode.Epoch;
        mode.Sample(3,"relative"); Require(!mode.Stable && mode.Epoch != epoch);
        mode.Sample(4,"relative"); Require(mode.Stable);
        mode.Sample(5,"unknown"); Require(!mode.Stable);
        mode.Reset(); mode.Sample(6,"absolute"); mode.Sample(7,"absolute"); Require(mode.Stable);
    }

    private static void Commands()
    {
        static void Deny(Action test)
        {
            try { test(); } catch (CodexFailure) { return; }
            throw new InvalidOperationException("Unsafe command accepted");
        }
        static SkydiveCommands.Ready Cmd(string id, object cmd) => new(id, JsonSerializer.SerializeToNode(cmd)!.AsObject(), Environment.TickCount64);
        static byte[] Group(long group, long seq, params object[] items) => JsonSerializer.SerializeToUtf8Bytes(new { v = 1, group, seq, items });
        static object Item(string id, string type) => new { id, at = 50, cmd = new { type } };
        foreach (var stop in new[] { "stop", "computer.stop", "hangup", "computer.hangup" })
        {
            try
            {
                new SkydiveCommands().ReadGroup(Group(1, 5, Item("a", "click"), Item("b", stop)), 100, 1000);
                throw new InvalidOperationException("Stop was queued behind input");
            }
            catch (CodexFailure e) when (e.Issue == CodexIssue.Cancelled) { Require(e.Issue == CodexIssue.Cancelled); }
        }
        var receiver = new SkydiveCommands();
        var first = receiver.ReadGroup(Group(1, 5, Item("a", "inspect")), 100, 1000);
        Require(first.Next.Received == 950);
        Deny(() => receiver.ReadGroup(Group(2, 5, Item("a", "click")), 100, 1000));
        Deny(() => receiver.ReadGroup(Group(2, 4, Item("b", "click")), 100, 1000));
        Deny(() => receiver.ReadGroup(Group(3, 6, Item("c", "click")), 100, 1000));
        Deny(() => receiver.ReadGroup(Group(2, 6, Item("d", "click")), 49, 1000));
        var wait = Cmd("w", new { type = "wait", timestamp = 2208988800800L });
        Require(SkydiveCommands.WaitMillis(wait, 500) == 300 && SkydiveCommands.WaitMillis(wait, 1000) == 20);
        var timer = new SkyCommandGroup(1, 1, [wait]);
        Require(timer.HandleNotice(1, 500, _ => { }, () => { }) && !timer.Complete);
        Require(timer.Superseded(wait.Received, -1) && timer.Superseded(0, 1) && !timer.Superseded(0, 0));
        Require(!timer.Due(101) && !timer.Due(201) && timer.Due(301));
        Require(timer.HandleNotice(301, 800, _ => { }, () => { }) && timer.Complete);
        var drag = new SkyCommandGroup(2, 2, [Cmd("d", new { type = "drag", points = Array.Empty<int>(), button = "left", ms = 80 }),
            Cmd("m", new { type = "move", x = 12, y = 13 }) with { Received = 1 }, Cmd("r", new { type = "release", button = "left" })]);
        Require(drag.Actions().Length == 3 && drag.Actions().Min(x => x.Received) == 1); drag.Succeed(1, 500, 3); Require(drag.Complete);
        var interrupted = new SkyCommandGroup(3, 3, [Cmd("1", new { type = "move" }), Cmd("2", new { type = "click" })]);
        interrupted.Deny(SkyDeny.Superseded);
        using var ack = JsonDocument.Parse(interrupted.TakeReceipt());
        Require(ack.RootElement.GetProperty("results")[0].GetProperty("s").GetString() == "interrupted" &&
            ack.RootElement.GetProperty("results")[1].GetProperty("s").GetString() == "skipped");
        var stream = new SkydiveCommands();
        var rows = new[] { Cmd("p", new { type = "label", text = "123456" }), Cmd("c", new { type = "computer.click", x = new { absolute = 320 }, y = 180 }) };
        Require(stream.Authorize(rows[0], "123456", 640, 360) == null);
        Require(stream.Authorize(rows[1], "123456", 640, 360) == SkyStep.Open);
        Deny(() => stream.Authorize(rows[1], "123456", 640, 360));
        Deny(() => stream.Authorize(rows[0], "654321", 640, 360));
        Deny(() => stream.Authorize(rows[0] with { Received = Environment.TickCount64 - 5001 }, "123456", 640, 360));
        foreach (var bad in new object[] { new { type = "click", x = 1, y = 2 }, new { type = "click", x = 320, y = 180, count = 2 },
            new { type = "press", key = "right", modifiers = new[] { "ctrl" } }, new { type = "scroll", x = 320, y = 180, dy = 120 },
            new { type = "text", text = Sentinel }, new { type = "press", key = "enter" } })
        {
            var run = new SkydiveCommands();
            Require(run.Authorize(rows[0], "123456", 640, 360) == null);
            Deny(() => run.Authorize(Cmd("x", bad), "123456", 640, 360));
        }
        foreach (var ok in new (object Cmd, SkyStep Step)[] { (new { type = "press", key = "right" }, SkyStep.Right),
            (new { type = "scroll", x = 320, y = 180, dy = -1 }, SkyStep.ScrollDown) })
        {
            var run = new SkydiveCommands();
            Require(run.Authorize(rows[0], "123456", 640, 360) == null);
            Require(run.Authorize(Cmd("x", ok.Cmd), "123456", 640, 360) == ok.Step);
        }
        Console.WriteLine("PASS Skydive command stream, cancellation, one-use proof, bounded actions and receipts");
    }

    // The exact packets and acknowledgements are checked by the Rust test on both sides of this host replay.
    private static void Pipeline()
    {
        using var fixture = typeof(SkydiveChecks).Assembly.GetManifestResourceStream("skydive_pipeline.json")!;
        using var cases = JsonDocument.Parse(fixture);
        var receiver = new SkydiveCommands();
        var policy = new InputPolicy("auto");
        var resolver = new InputModeResolver(policy);
        resolver.Sample(1, "absolute"); resolver.Sample(2, "absolute");
        var pointer = new SkyPointer("absolute", 0, 0, 1920, 1080, null);
        var sent = new List<string>(); var notes = new List<string>();
        long now = 1000;
        foreach (var row in cases.RootElement.EnumerateArray())
        {
            var batch = receiver.ReadGroup(JsonSerializer.SerializeToUtf8Bytes(row.GetProperty("packet")), 100, now);
            for (int step = 0; !batch.Complete && step < 20; step++, now += 60)
            {
                const long unix = 1691011200000L;
                if (!batch.Due(now)) continue;
                try
                {
                    if (batch.HandleNotice(now, unix, notes.Add, () => { })) continue;
                    if (batch.Next.Kind != "task.finish")
                    {
                        var actions = batch.Actions();
                        Require(actions.Length > 0 && resolver.Stable && pointer.Contains(0, 0));
                        if (batch.Number == 4)
                        {
                            Require(actions.Length == 1 && SkyCommandGroup.NeedsPointer(actions[0]) == (actions[0].Kind == "click"));
                            if (actions[0].Kind == "text") Require(actions[0].Body["text"]!.GetValue<string>() == "77");
                        }
                        if (batch.Number == 5) Require(actions.Length == 2 && !actions.Any(SkyCommandGroup.NeedsPointer));
                        sent.AddRange(actions.Select(x => x.Kind));
                        batch.Succeed(now, unix, actions.Length);
                        continue;
                    }
                    batch.Succeed(now, unix);
                }
                catch (SkyRefusal refused) { batch.Deny(refused.Reason); }
            }
            Require(batch.Complete && JsonNode.DeepEquals(JsonNode.Parse(batch.TakeReceipt()), JsonNode.Parse(row.GetProperty("reply").GetRawText())));
            try { batch.TakeReceipt(); throw new InvalidOperationException("Repeated group receipt"); }
            catch (CodexFailure e) when (e.Issue == CodexIssue.Protocol) { Require(batch.Complete); }
        }
        Require(sent.SequenceEqual(new[] { "move", "click", "click", "text", "key", "key" }) && notes.SequenceEqual(new[] { "note", "review", "" }));
        var mixed = new SkyCommandGroup(7, 7, [new("k", new JsonObject { ["type"] = "key" }, 1),
            new("c", new JsonObject { ["type"] = "click" }, 2)]);
        Require(mixed.Actions().Length == 1 && !mixed.Actions().Any(SkyCommandGroup.NeedsPointer));
        mixed.Succeed(1, 1691011200000L);
        Require(mixed.Actions().Length == 1 && mixed.Actions().All(SkyCommandGroup.NeedsPointer));
        var navigation = new SkyCommandGroup(9, 9, [new("open", new JsonObject { ["type"] = "key" }, 10),
            new("follow", new JsonObject { ["type"] = "key" }, 11)]);
        Require(navigation.Actions(true, false).Length == 2 && navigation.Actions(true, true).Length == 1);
        var systemSearch = new SkyCommandGroup(11, 11, [new("before", new JsonObject { ["type"] = "key" }, 10),
            new("search", new JsonObject { ["type"] = "key", ["keys"] = new JsonArray("win", "s") }, 11),
            new("after", new JsonObject { ["type"] = "key" }, 12)]);
        Require(systemSearch.Actions().Length == 3 && systemSearch.Actions(true, false).Single().Id == "before");
        systemSearch.Succeed(10, 1691011200000L);
        Require(systemSearch.Actions(true, false).Single().Id == "search");
        Console.WriteLine("PASS Skydive system key boundary: before and after Win+S");
        navigation.Succeed(10, 1691011200000L); navigation.ReplaceQueued();
        using var tail = JsonDocument.Parse(navigation.TakeReceipt());
        Require(tail.RootElement.GetProperty("results")[1].GetProperty("s").GetString() == "skipped");
        var partial = new SkyCommandGroup(6, 6, [new("a", new JsonObject { ["type"] = "key" }, 1),
            new("b", new JsonObject { ["type"] = "key" }, 2), new("c", new JsonObject { ["type"] = "text" }, 3)]);
        var releasedPrefix = new SkyCommandGroup(10, 10, [new("one", new JsonObject { ["type"] = "key" }, 1),
            new("two", new JsonObject { ["type"] = "key" }, 2), new("three", new JsonObject { ["type"] = "text" }, 3)]);
        releasedPrefix.Interrupt(1, 1691011200000L, end: false);
        Require(releasedPrefix.Interrupted && releasedPrefix.Complete && !releasedPrefix.Finish);
        using var localResult = JsonDocument.Parse(releasedPrefix.TakeReceipt());
        Require(localResult.RootElement.GetProperty("results").EnumerateArray().Select(v => v.GetProperty("s").GetString())
            .SequenceEqual(new[] { "succeeded", "interrupted", "skipped" }));
        Console.WriteLine("PASS Skydive partial group: one receipt without closing the local round");
        partial.Interrupt(1, 1691011200000L);
        Require(partial.Interrupted && partial.Complete && partial.Finish);
        using var interrupted = JsonDocument.Parse(partial.TakeReceipt());
        var statuses = interrupted.RootElement.GetProperty("results").EnumerateArray().ToArray();
        Require(statuses.Select(x => x.GetProperty("s").GetString()).SequenceEqual(new[] { "succeeded", "interrupted", "skipped" }) &&
            statuses[0].GetProperty("t").GetInt64() == 3900000000000L && statuses[1].GetProperty("t").GetInt64() == 0);
        var crossing = new SkyCommandGroup(8, 8, [new("first", new JsonObject { ["type"] = "click" }, 10),
            new("second", new JsonObject { ["type"] = "click" }, 11), new("last", new JsonObject { ["type"] = "text" }, 12)]);
        Require(crossing.Actions().Length == 2 && crossing.Actions(desktop: true).Length == 1);
        crossing.Succeed(10, 1691011200000L);
        crossing.ReplaceQueued();
        using var retired = JsonDocument.Parse(crossing.TakeReceipt());
        Require(retired.RootElement.GetProperty("results").EnumerateArray().Select(v => v.GetProperty("s").GetString())
            .SequenceEqual(new[] { "succeeded", "skipped", "skipped" }));
        var transition = new SkyDesktopTransition();
        string a = "desk3:" + new string('a', 32), b = "desk3:" + new string('b', 32);
        transition.Begin(a);
        foreach (var next in new[] { a, "monitor-only", "desk3:wait", "desk3:change", b })
        {
            transition.Publish(next, 20);
            Require(!transition.Ready);
        }
        transition.Publish(b, 20); Require(!transition.Ready);
        transition.Publish(b, 21); transition.Gap();
        transition.Publish(b, 22); Require(!transition.Ready);
        transition.Publish(b, 23); Require(transition.Ready);
        transition.Begin(b); transition.Publish(b, 24); Require(!transition.Ready);
        Console.WriteLine("PASS Skydive screen switch: isolated click, retired suffix, two fresh destination frames");
        Console.WriteLine("PASS Skydive literal typing: click boundary, repeated keys and interrupted suffix");
        Console.WriteLine("PASS Skydive grouped pipeline: notes, ordered input, skipped suffix, next group, once-only results");
    }

    private static void FlowChecks()
    {
        long clock = 1250;
        var round = new SkyConsoleRound(() => clock);
        round.Start();
        long at = SkydiveCommands.SubmissionTime(1100, 1200, 1250);
        round.Published(true, at);
        Require(!round.Allows(at) && round.Allows(at + 1) && at + 1 < clock);
        var keyframes = new SkyKeyframes();
        keyframes.Observed('F', 0);
        var version = keyframes.Version;
        keyframes.Observed('f', version);
        Require(keyframes.Pending);
        keyframes.Request(); keyframes.Observed('J', version);
        Require(keyframes.Pending);
        keyframes.Observed('J', keyframes.Version);
        Require(!keyframes.Pending);
        var flow = new SkyFlow();
        static byte[] Packet(params int[] words) => words.SelectMany(x => BitConverter.GetBytes(x)).ToArray();
        // This is the same fixed-width fixture as the Rust receiver test.
        var frame = Packet(1,1,6,1,5,2,0,0,0,0,0,0,0,1,1,1,2,0,0,1);
        Require(flow.Latest == null && !flow.Accept(frame[..^1]) && flow.Accept(frame));
        Require(flow.Latest![5] == 2 && flow.Latest[13] == 1 && flow.Latest[17] == 0);
        Require(!flow.Accept(frame));
        Require(!flow.Accept(Packet(1,2,6,2,0,0,0,0,1,1,0,0,1,1,1,1,2,0,0,1)));
        Require(flow.Accept(Packet(1,2,14,2,0,0,0,0,1,1,0,0,1,1,1,1,2,0,0,1)));
        Require(!flow.Accept(Packet(1,3,14,3,0,3,4,2,1,1,0,0,1,1,1,1,2,0,1,1)));
        var absent = new SkyFlow();
        Require(!absent.Accept(Packet(1,1,6,0,0,1,0,0,1,1,0,0,0,0,0,0,0,0,0,0)));
        Require(absent.Accept(Packet(1,1,6,0,0,0,0,0,1,1,0,0,0,0,0,0,0,0,0,0)));
        Require(absent.Accept(Packet(1,2,6,1,0,0,0,0,2,1,0,0,1,0,0,0,0,0,0,0)));
        Require(absent.Latest![3] == 1 && absent.Latest[5] == 0);
        var start = new SkyTextStart();
        var connected = new SkyFlow();
        Require(connected.Accept(Packet(1,1,6,1,100,1,4,2,4,1,0,0,0,0,0,0,0,0,0,0)));
        start.Begin(100);
        for (int i = 0; i < 3; i++)
        {
            start.Published(100 + 550 * i, 2000 + 550 * i);
            Require(!start.Ready(connected, 100 + 550 * i, 2000 + 550 * i));
        }
        start.Published(1750, 3650);
        Require(start.Ready(connected, 1750, 3650) && start.Ready(connected, 2249, 4149));
        Require(!start.Ready(connected, 2250, 4149) && !start.Ready(connected, 2249, 4150));
        Require(!start.Ready(connected, 1750, 3649) && !start.Ready(new SkyFlow(), 1750, 3650));
        Require(!start.Ready(absent, 1750, 3650)); // valid statistics but zero frames sent
        foreach (int flags in new[] { 0, 2, 4, 7 })
        {
            var invalid = new SkyFlow();
            Require(invalid.Accept(Packet(1,1,flags,1,1,1,1,1,4,1,0,0,0,0,0,0,0,0,0,0)));
            Require(!start.Ready(invalid, 1750, 3650));
        }
        start.Published(2301, 4201); // 551ms: restart the consecutive run
        Require(!start.Ready(connected, 2301, 4201));
        start.Published(2426, 4201); // duplicate capture cannot advance readiness
        start.Published(2551, 4451); start.Published(2676, 4576);
        Require(!start.Ready(connected, 2676, 4576));
        start.Published(2801, 4701);
        Require(start.Ready(connected, 2801, 4701));
        start.Gap();
        Require(!start.Ready(connected, 2801, 4701));
        start.Begin(6000); // polling cannot renew the original deadline
        Require(!start.Expired(8099) && start.Expired(8100));
        start.End();
        Require(!start.Waiting && !start.Ready(connected, 8100, 10000));
        start.Begin(9000);
        Require(!start.Expired(9000));
        foreach (bool edit in new[] { true, false })
        {
            bool current = true;
            var states = new List<string>();
            using var segment = new CancellationTokenSource();
            var control = new SkyRunControl("fixture") { LocalConsole = true, InitialDraftCurrent = () => current,
                QueuedDraftCurrent = () => current, InstructionStatus = (_, state) => states.Add(state) };
            control.Attach(segment);
            Require(control.BeginInitial(Sentinel) && !control.BeginInitial(Sentinel));
            Require(control.HasInstruction && control.TakeInstruction() == null && states.SequenceEqual(new[] { "queued" }));
            control.FrameReady(); control.Ready(); control.ToggleMic(100);
            Require(!control.PreparingMic && control.Voice.Enabled && !control.SubmitLocal("duplicate"));
            var admission = new SkyTextStart();
            int writes = 0;
            string? eventId = null;
            ValueTask CommitPacket(ReadOnlyMemory<byte> packet)
            {
                writes++;
                Require(packet.Span[0] == (byte)'I' &&
                    System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(packet.Span[1..]) == packet.Length - 5);
                using var json = JsonDocument.Parse(packet[5..]);
                var request = json.RootElement;
                Require(request.GetProperty("type").GetString() == "input.text.append" &&
                    request.GetProperty("source").GetString() == "typed" && request.GetProperty("text").GetString() == Sentinel);
                eventId = request.GetProperty("event_id").GetString();
                return ValueTask.CompletedTask;
            }
            admission.Begin(0);
            admission.Published(100, 1100);
            Require(admission.TryWrite(control, connected, 100, 1100, CommitPacket) == null);
            control.WaitForFrame(keepUnsent: true); admission.Gap();
            Require(control.HasInstruction && control.WaitingForFrame && !control.MediaReady);
            for (int i = 0; i < 4; ++i)
            {
                control.PublishedVideo(i != 1, 200 + i * 200);
                admission.Published(200 + i * 200, 1200 + i * 200);
            }
            Require(admission.Ready(connected, 800, 1800));
            // The account check took 500ms. Keep the original queue entry, not a retry.
            Require(admission.TryWrite(control, connected, 1300, 2300, CommitPacket) == null &&
                writes == 0 && control.HasInstruction);
            admission.Published(1301, 2301);
            current = !edit;
            var started = admission.TryWrite(control, connected, 1301, 2301, CommitPacket);
            if (edit)
            {
                Require(!started.HasValue && writes == 0 && control.HasInstruction);
                control.DiscardQueued();
            }
            else
            {
                var sent = started ?? throw new InvalidOperationException("Initial text not written");
                Require(sent.Write.IsCompletedSuccessfully && eventId == "evt_" + sent.Id && writes == 1 && control.Sending);
                Require(admission.TryWrite(control, connected, 1302, 2302, CommitPacket) == null && writes == 1);
                control.Sent(sent.Id);
            }
            Require(states.SequenceEqual(new[] { "queued", edit ? "discarded" : "sent" }));
            Require(!control.Sending && control.TakeInstruction() == null);
            control.ShowProgress("waiting"); control.Pause();
            Require(control.Progress == null && control.TakeInstruction() == null && !control.BeginInitial(Sentinel));
        }
        using (var segment = new CancellationTokenSource())
        {
            bool valid = false;
            var staged = new SkyRunControl(null) { LocalConsole = true, InitialDraftCurrent = () => valid,
                InstructionStatus = (_, _) => { } };
            staged.Attach(segment);
            Require(!staged.BeginInitial(Sentinel) && !staged.HasInstruction);
            valid = true;
            Require(staged.BeginInitial(Sentinel));
            staged.PublishedVideo(true, 100); staged.Ready(); staged.Pause();
            Require(!staged.HasInstruction && !staged.Sending && segment.IsCancellationRequested);
        }
        using (var segment = new CancellationTokenSource())
        {
            var external = new SkyRunControl(null) { InstructionStatus = (_, _) => { } };
            external.Attach(segment);
            Require(external.BeginInitial(new string('a', 800)) && !external.BeginInitial(Sentinel));
            external.PublishedVideo(false, 100); external.Ready();
            Require(!external.Enqueue(Guid.NewGuid().ToString("N"), "early"));
            var item = external.TakeInstruction()!.Value;
            Require(external.Sending && !external.Enqueue(Guid.NewGuid().ToString("N"), "busy"));
            external.Sent(item.Id);
            Require(external.Enqueue(Guid.NewGuid().ToString("N"), "next"));
            external.Disconnect();
            Require(!external.HasInstruction && !external.BeginInitial(Sentinel));
        }
        Require(!new SkyRunControl("mic") { InstructionStatus = (_, _) => { } }.BeginInitial(Sentinel));
        Require(!SkySampleGate.Evidence(false, 99, 100) && !SkySampleGate.Evidence(false, 100, 100) &&
            !SkySampleGate.Evidence(true, 101, 100) && SkySampleGate.Evidence(false, 102, 100));
        foreach (var state in new[] { "monitor-only", "window-only", "desk3:change", "desk3:wait", "desk3:observed" })
        {
            Require(!SkySampleGate.PublishedEvidence(state, false, false, 101, 100));
            Require(!SkySampleGate.PublishedEvidence(state, true, true, 101, 100));
            Require(!SkySampleGate.PublishedEvidence(state, true, false, 100, 100));
            Require(SkySampleGate.PublishedEvidence(state, true, false, 101, 100) == (state == "monitor-only"));
        }
        Console.WriteLine("PASS Skydive monitor evidence: no grant, no samples, strict release QPC");
        Console.WriteLine("PASS Skydive video-first text: four frames, RTC sent, draft, pause, external queue and post-release fence");
        var schedule = new SkyKeyframes();
        schedule.Observed('J', 0, 100);
        Require(!schedule.Due(599, true) && schedule.Due(600, true) && !schedule.Due(600, false));
        schedule.Attempted(600); schedule.Observed('f', 0, 625);
        Require(!schedule.Due(1099, true) && schedule.Due(1100, true));
        schedule.Observed('J', 0, 1125);
        Require(schedule.Actual == 2 && schedule.MaxGapMs == 1025);
        var inspect = new SkyInspect(10, 1000, 5);
        Require(SkyInspect.ValidReceipt(3588, 1088, 1115) && !SkyInspect.ValidReceipt(3589, 1088, 1115));
        Require(!SkyInspect.ValidReceipt(1100, 1088, 1115) && !SkyInspect.ValidReceipt(1100, 1088, 1087));
        Require(!inspect.Fresh(130, 5, 1110, 1120) && !inspect.Fresh(130, 6, 1087, 1120));
        Require(inspect.Fresh(130, 6, 1088, 1120) && !inspect.Fresh(1511, 7, 1100, 1300) && inspect.Expired(1511));
        var command = new SkydiveCommands.Ready("one", new JsonObject { ["type"] = "inspect" }, 99);
        var skipped = new SkyCommandGroup(1, 4, [command, new("two", new JsonObject { ["type"] = "key" }, 99)]);
        skipped.Inspected(130, 1120, 6, 1088, 1115, 1280, 720, 120);
        skipped.ReplaceQueued();
        using var receipt = JsonDocument.Parse(skipped.TakeReceipt());
        var rows = receipt.RootElement.GetProperty("results");
        Require(rows[0].GetProperty("frame")[0].GetInt64() == 6 && rows[1].GetProperty("s").GetString() == "skipped");
        Console.WriteLine("PASS OpenDive official flow: empty bootstrap, typed correction, bounded GOP, inspect and queue replacement");
        var receiver = new SkydiveCommands();
        for (int i = 1; i <= 2; i++)
        {
            var packet = JsonSerializer.SerializeToUtf8Bytes(new { v = 1, group = i, seq = i, items = new[] {
                new { id = "test-" + i, at = 99, cmd = new { type = i == 1 ? "click" : "key" } } } });
            var group = receiver.ReadGroup(packet, 100, 1000);
            Require(!group.RetiredBy(0) && group.Actions().Length == 1);
            Require(!SkySampleGate.Evidence(true, i + 1, i) && SkySampleGate.Evidence(false, i + 1, i));
            group.Succeed(1000, 1691011200000L);
            Require(group.Complete && group.TakeReceipt().Length > 0);
        }
        Console.WriteLine("PASS Skydive live flow: missing vs zero, reset, single typed submission, edit, pause and split groups");
    }

    private static void EncodingChecks()
    {
        SkydiveEncoding.Check(0, 0, 100, 100, 1280, 720);
        const int invalid = unchecked((int)0x80070057);
        foreach (var (hr, stage, size, width, height, expected) in new[]
        {
            (invalid, 5, 0, 0, 0, "输入视图"), (invalid, 6, 0, 0, 0, "硬件编码器"),
            (invalid, 999, 0, 0, 0, "阶段 00"), (0, 0, 4, 1280, 720, "阶段 13"),
            (0, 0, 101, 1280, 720, "阶段 13"), (0, 0, 99, 1279, 720, "阶段 13"),
            (0, 0, 99, 1280, 0, "阶段 13"), (0, 5, 99, 1280, 720, "阶段 13")
        })
        {
            try { SkydiveEncoding.Check(hr, stage, size, 100, width, height); }
            catch (CodexFailure e) when (e.Issue == CodexIssue.VideoEncoding)
            {
                Require(e.Message.Contains(expected) && e.Message.Contains("0x80070057") == (hr != 0));
                continue;
            }
            throw new InvalidOperationException("Invalid encoded frame accepted");
        }
        Require((int)CodexIssue.VideoEncoding == 543 && (int)CodexIssue.Forbidden == 522 && (int)CodexIssue.LocalTest == 403);
        Console.WriteLine("PASS Skydive encoding diagnostics: stage, HRESULT, dimensions and bounds");
    }

    private static async Task StaticDesktopAsync()
    {
        var frames = new SkyFramePolicy(0);
        var mode = new InputModeResolver(new InputPolicy("auto"));
        var control = new SkyRunControl("fixture") { LocalConsole = true, InstructionStatus = (_, _) => { } };
        using var segment = new CancellationTokenSource();
        control.Attach(segment);
        for (int n = 0; n <= 64; ++n)
        {
            long now = 200 + n * 950;
            Require(!frames.Expired(now));
            frames.Published(now, true);
            control.PublishedVideo(true, now);
            if (n == 0) control.Ready();
            mode.Sample(n + 1, "absolute");
            Require(mode.Stable == (n > 0));
            Require(control.Connected && control.MediaReady && control.StaticSharing && !control.WaitingForFrame);
        }
        Require(frames.Samples == 65 && frames.Continuous == 0 && frames.Misses == 0);
        Require(control.SubmitLocal("fixture") && control.WantFastFrame());
        var typed = control.TakeInstruction() ?? throw new Exception("static text lost");
        control.Sent(typed.Id);
        Require(control.TakeInstruction() == null);
        foreach (var age in new[] { 6593, 8896, 14999 }) Require(!frames.Expired(61000 + age));
        Require(frames.Expired(76000));
        control.ToggleMic(61001);
        control.PublishedVideo(true, 61200);
        Require(control.Voice.Enabled && !control.PreparingMic);
        control.PublishedVideo(true, 61400);
        Require(control.Voice.Enabled && !control.PreparingMic);
        control.CheckMic(61751);
        Require(control.Voice.Enabled && !control.Voice.Suspended);
        control.PublishedVideo(false, 62000);
        Require(!control.StaticSharing && control.Voice.Enabled && !control.Voice.Suspended);
        control.ToggleMic(62000);
        Require(!control.Voice.Enabled);
        control.ToggleMic(62001);
        control.CheckMic(64401);
        Require(!control.PreparingMic && control.Voice.Enabled);
        control.WaitForFrame();
        Require(!control.SubmitLocal("stale"));
        control.PublishedVideo(true, 66000);
        Require(control.StaticSharing && control.Voice.Enabled && !control.HasInstruction);
        control.ToggleMic(66000);
        control.ToggleMic(66001); control.PublishedVideo(true, 66100); control.PublishedVideo(true, 66200);
        Require(control.Voice.Enabled && control.Connected);
        control.ToggleMic(66201);
        Require(!control.Voice.Enabled && control.Connected && control.SubmitLocal("next"));
        var nextText = control.TakeInstruction() ?? throw new InvalidOperationException("mute blocked next text");
        control.Sent(nextText.Id);
        control.BeginClosing(); control.Voice.EndRound(); control.Idle();
        Require(control.Connected && control.SubmitLocal("another"));
        control.DiscardQueued();
        control.MicError(unchecked((int)0x80070005));
        Require(control.Connected && !control.Voice.Enabled && control.SubmitLocal("text-only"));
        control.DiscardQueued();
        Console.WriteLine("PASS Skydive persistent console: microphone off, round idle, device error and next text");
        Require(DirectGpuCadence.Summary([1000001, 500000, 1, 250000]) == "4/250000/1000001/1000001/2/1/1");
        var cadence = new DirectGpuCadence();
        var summaries = new List<string>();
        cadence.Tick(System.Diagnostics.Stopwatch.GetTimestamp(), 11, 30, 60, summaries.Add);
        cadence.Empty(true);
        cadence.Returned(cadence.Submitted());
        cadence.Pause();
        Require(summaries.Count == 1 && summaries[0].Contains("generation=11") && summaries[0].Contains("requested=30 cap=60") &&
            summaries[0].Contains("no_ready=1 both_held=1 submitted=1") && summaries[0].Contains("return_us=1/"));
        using (var accountScope = new CancellationTokenSource())
        {
            var enteredRpc = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var leaveRpc = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0;
            var accountBatch = new SkyAccountBatch(async cancellation =>
            {
                if (Interlocked.Increment(ref reads) != 1) throw new InvalidOperationException("workspace changed");
                enteredRpc.SetResult();
                await leaveRpc.Task.WaitAsync(cancellation);
            }, accountScope.Token);
            var earlierCheck = accountBatch.CheckAsync();
            await enteredRpc.Task.WaitAsync(TimeSpan.FromSeconds(2));
            try { await accountBatch.CheckAsync(); throw new Exception("reused an earlier account check"); }
            catch (InvalidOperationException e) when (e.Message == "workspace changed") { }
            leaveRpc.SetResult();
            await earlierCheck;
            accountScope.Cancel();
            try { await accountBatch.CheckAsync(); throw new Exception("verified after revoke"); }
            catch (OperationCanceledException) { }
            Require(reads == 2);
        }
        var gate = new SkySampleGate();
        using var read = await gate.ReadAsync(segment.Token);
        var request = gate.DispatchAsync(segment.Token);
        var following = gate.ReadAsync(segment.Token);
        Require(!request.IsCompleted && !following.IsCompleted);
        read.Dispose();
        using (await request.WaitAsync(TimeSpan.FromSeconds(2)))
        {
            Require(!following.IsCompleted);
            Require(!SkySampleGate.Evidence(true, 9, 8) && !SkySampleGate.Evidence(false, 8, 8));
            Require(SkySampleGate.Evidence(false, 9, 8));
            Require(SkySampleGate.Released(true, false, 0, 8));
            Require(!SkySampleGate.Released(true, false, 1, 8) && !SkySampleGate.Released(true, true, 0, 8));
            Require(!SkySampleGate.Released(true, false, 0, 0) && !SkySampleGate.Released(false, false, 0, 8));
        }
        (await following.WaitAsync(TimeSpan.FromSeconds(2))).Dispose();
        var refresh = gate.DispatchAsync(segment.Token, () => true);
        using (var priority = await gate.ReadAsync(segment.Token).WaitAsync(TimeSpan.FromSeconds(2)))
            Require(priority.Urgent && !refresh.IsCompleted);
        using var nextTurn = await refresh.WaitAsync(TimeSpan.FromSeconds(2));
        var waiting = gate.ReadAsync(segment.Token);
        Require(!waiting.IsCompleted);
        nextTurn.Dispose();
        using var held = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        Require(!held.Urgent);
        var stopped = gate.DispatchAsync(segment.Token);
        control.Pause();
        try { using var unexpected = await stopped; throw new Exception("dispatch survived cancellation"); }
        catch (OperationCanceledException) when (segment.IsCancellationRequested) { }
        Require(!control.Connected && !control.StaticSharing);
        Console.WriteLine("PASS Skydive static desktop: 60s, live text, voice freshness, gate, evidence and cancellation");
    }

    private static void PendingRecoveryChecks()
    {
        string old = SkyPendingMarker.Create(2), replacement = SkyPendingMarker.Create(5);
        Require(SkyPendingMarker.Matches(old, 2) && !SkyPendingMarker.Matches(old, 5));
        Require(!SkyPendingMarker.CanRecover(old, true, [1, 2, 5])); // disconnected is still present
        Require(!SkyPendingMarker.CanRecover(old, false, [1, 5]));
        Require(!SkyPendingMarker.CanRecover(old, true, []));
        Require(!SkyPendingMarker.CanRecover(old[..95], true, [1, 5]));
        Require(SkyPendingMarker.CanRecover(old, true, [1, 5]));
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".fixture");
        try
        {
            File.WriteAllText(path, replacement);
            Require(!SkyPendingMarker.Retire(path, old, out int stage) && stage == 5 && File.ReadAllText(path) == replacement);
            using (var busy = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Require(!SkyPendingMarker.Retire(path, replacement, out stage) && stage == 2);
            Require(SkyPendingMarker.Retire(path, replacement, out stage) && stage == 0 && !File.Exists(path));
        }
        finally { File.Delete(path); }
        Console.WriteLine("PASS Skydive pending recovery: original gone, disconnected, incomplete WTS, exclusive matching file");
    }

    private static void FramePolicyChecks()
    {
        Require(SkyFramePolicy.Fresh(100, 5099) && !SkyFramePolicy.Fresh(100, 5100));
        Require(!SkyFramePolicy.Fresh(0, 1) && !SkyFramePolicy.Fresh(101, 100));
        var cold = new SkyFramePolicy(100);
        Require(cold.OnIdle(1300, true) && !cold.OnIdle(2500, true));
        Require(!cold.Expired(4099) && cold.Expired(4100));
        var stalled = new SkyFramePolicy(0);
        Require(!stalled.OnIdle(1200, false)); // pending input never permits recreation
        var live = new SkyFramePolicy(100);
        live.Published(150);
        Require(!live.OnIdle(1350, true) && !live.OnIdle(2550, true));
        Require(live.OnIdle(4950, true) && !live.OnIdle(6150, true));
        Require(live.IdleCount == 4 && !live.Expired(15149) && live.Expired(15150));
        var recover = new SkyFramePolicy(0);
        recover.Published(100);
        Require(recover.OnIdle(4100, true));
        recover.Published(4300);
        Require(!recover.OnIdle(8600, true)); // one isolated frame is not a new rebuild budget
        recover.Published(8800); // an independent low-rate update after another idle response
        Require(recover.IdleCount == 0 && !recover.Expired(9000) && recover.OnIdle(13000, true));
        using var segment = new CancellationTokenSource();
        var phases = new List<string>();
        var control = new SkyRunControl("fake") { LocalConsole = true, InstructionStatus = (_,state) => phases.Add(state) };
        control.Attach(segment); control.FrameReady(); control.Ready();
        long mic = control.Voice.Enable();
        Require(mic > 0 && control.SubmitLocal("unsent"));
        control.WaitForFrame(); control.WaitForFrame();
        Require(control.Connected && control.WaitingForFrame && !control.MediaReady && !control.Voice.Suspended &&
            control.Voice.Current(mic) && control.Voice.Enable() == 0 && !control.SubmitLocal("stale") &&
            control.TakeInstruction() == null && phases.SequenceEqual(new[] { "queued", "discarded" }));
        control.PublishedVideo(false, 600);
        Require(!control.WaitingForFrame && control.MediaReady && control.Voice.Current(mic) && !control.Voice.Suspended);
        Require(control.TakeInstruction() == null && control.SubmitLocal("new"));
        control.WaitForFrame(); control.Pause();
        Require(segment.IsCancellationRequested && !control.WaitingForFrame && !control.MediaReady && !control.Connected);
        foreach (var issue in new[] { CodexIssue.PreviewFrame, CodexIssue.BeforeSignal, CodexIssue.FirstVideo,
            CodexIssue.VideoIdle, CodexIssue.CaptureSource, CodexIssue.CaptureCopy, CodexIssue.InputEvidence })
            Require(SkyFramePolicy.Failure(issue).Issue == issue && issue != CodexIssue.LocalTest);
        Console.WriteLine("PASS Skydive WGC policy: preflight age, bounded restart, audio gap, no replay and stop");
    }

    private static async Task ConsoleChecks()
    {
        long now = 0;
        var round = new SkyConsoleRound(() => now);
        foreach (var idle in new[] { 30001, 90001, 125001, 300001 })
        {
            now = idle;
            Require(!round.Active && !round.Allows(now));
        }
        round.Start();
        Require(!round.Allows(now) && round.Active);
        round.Published(true);
        Require(!round.Allows(now) && round.Allows(++now));
        round.Published(false);
        Require(!round.HasText && !round.Allows(now));
        round.Published(true);
        Require(round.HasText && !round.Allows(now));
        long previous = now;
        now += 89000;
        round.Start(); // correction within the same session
        round.Published(true);
        Require(!round.Allows(previous) && round.Allows(++now));
        now += 1000;
        Require(round.Active && round.Allows(now));
        now += 3_600_000;
        Require(round.Active && round.Allows(now));
        round.End(); now += 300001;
        Require(!round.Active && !round.HasText && !round.Allows(now));
        round.Start(); round.Published(false);
        Require(!round.HasText && !round.Allows(previous) && round.Allows(++now));
        round.End();
        foreach (bool voice in new[] { false, true })
        {
            var handler = new Fake { WithVoice = voice, Answer = voice ? Accepted.Replace("a=inactive", "a=recvonly") : Accepted };
            using var backend = new SkydiveBackend(Token(), "user", handler);
            var engine = new SkydiveEngine("workspace", "sd-fast", "low");
            string offer = voice ? VoiceOffer : Sdp;
            await Reject(() => ExchangeFixture(backend, engine, offer, Sentinel, default), CodexIssue.Signaling);
            await ExchangeFixture(backend, engine, offer, null, default, () => { });
            handler.WithTask = true;
            await ExchangeFixture(backend, engine, offer, Sentinel, default, () => { });
            Require(handler.Posts == 2);
            using var segment = new CancellationTokenSource();
            var phases = new List<string>();
            var control = new SkyRunControl(voice ? "synthetic" : null) { LocalConsole = true,
                InstructionStatus = (_, state) => phases.Add(state) };
            control.Attach(segment);
            Require(!control.SubmitLocal("early"));
            control.Ready();
            Require(!control.MediaReady && !control.Sharing && !control.Voice.Enabled);
            control.FrameReady();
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
            Require(control.SubmitLocal("correction-at-round-end"));
            control.Sharing = control.MediaReady = true;
            control.BeginClosing();
            Require(!control.SubmitLocal("too-late") && control.TakeInstruction() == null && phases[^1] == "queued");
            control.Idle();
            Require(!control.ClosingRound && control.MediaReady && control.Sharing);
            var correction = control.TakeInstruction()!.Value;
            Require(correction.Text == "correction-at-round-end");
            control.Sent(correction.Id);
            Require(control.SubmitLocal("pending"));
            var pending = control.TakeInstruction()!.Value;
            control.Pause(); control.Sent(pending.Id);
            Require(!control.MediaReady && !control.Sharing);
            Require(phases[^1] == "unknown" && !control.SubmitLocal("while paused") && !control.Sending);
            var resume = control.WaitForResumeAsync(default);
            control.Resume(); await resume;
            using var next = new CancellationTokenSource();
            control.Attach(next); control.Ready();
            Require(!control.Voice.Enabled && control.TakeInstruction() == null && control.SubmitLocal("new"));
            control.Disconnect(); Require(!control.Sending && !control.SubmitLocal("closed"));
        }
        var receiver = new SkydiveCommands { Continuous = true };
        byte[] Packet(int seq, int id) => JsonSerializer.SerializeToUtf8Bytes(new { v = 1, group = seq, seq,
            items = new[] { new { id = $"m{id}", at = 100, cmd = new { type = "move", x = new { relative = 10 } } } } });
        var late = new SkyCommandGroup(1, 1, [new("old", new JsonObject { ["type"] = "expired" }, 1),
            new("suffix", new JsonObject { ["type"] = "click" }, 2)]);
        try { late.HandleNotice(100, 1000, _ => { }, () => { }); throw new Exception("expired draft accepted"); }
        catch (SkyRefusal refused) when (refused.Reason == SkyDeny.Superseded) { late.Deny(refused.Reason); }
        using var result = JsonDocument.Parse(late.TakeReceipt());
        Require(result.RootElement.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("s").GetString())
            .SequenceEqual(new[] { "interrupted", "skipped" }));
        long startBytes = GC.GetTotalMemory(true);
        for (int seq = 1; seq <= 10000; ++seq)
        {
            var batch = receiver.ReadGroup(Packet(seq, seq), 101, now);
            if (seq <= 5) batch.Deny(SkyDeny.Shape);
            else batch.Succeed(now, 1000);
            Require(batch.Complete && batch.TakeReceipt().Length > 0);
        }
        try { receiver.ReadGroup(Packet(10001, 1), 101, now); throw new Exception("replayed old command"); }
        catch (CodexFailure e) when (e.Issue == CodexIssue.Protocol) { Require(receiver.HighestBatch == 10000); }
        Console.WriteLine($"PASS Skydive long console: 10000 IDs, repeated refusals, no replay; managed delta {GC.GetTotalMemory(true) - startBytes}");
        GC.KeepAlive(receiver);
        Console.WriteLine("PASS Skydive local console: empty launch, idle deadlines, repeated text, no replay, voice isolation");
    }

    private static async Task VoiceChecks()
    {
        var answer = Accepted.Replace("a=inactive", "a=recvonly");
        Require(SkydiveBackend.NativeSdp(VoiceOffer) && SkydiveBackend.NativeSdp(answer));
        var handler = new Fake { WithVoice = true, WithTask = true, Answer = answer };
        var engine = new SkydiveEngine("workspace", "sd-fast", "low");
        using var backend = new SkydiveBackend(Token(), "user", handler);
        await Reject(() => ExchangeFixture(backend, engine, VoiceOffer, Sentinel, default), CodexIssue.Signaling);
        Require(handler.Posts == 0);
        await ExchangeFixture(backend, engine, VoiceOffer, Sentinel, default, () => { });
        handler.WithTask = false;
        await ExchangeFixture(backend, engine, VoiceOffer, null, default);
        Require(handler.Posts == 2);
        Console.WriteLine("PASS Skydive voice authorization is separate from the native RTC offer");

        using var segment = new CancellationTokenSource();
        var control = new SkyRunControl("test");
        control.Attach(segment);
        long testClock = 0;
        var clocked = new SkyVoiceGate(() => testClock);
        clocked.SetReady();
        long old = clocked.Enable();
        testClock = 15000;
        Require(clocked.Enabled && clocked.Current(old) && clocked.Enable() == 0);
        testClock = 3_600_000;
        Require(clocked.Enabled && clocked.Current(old));
        clocked.EndRound();
        Require(clocked.Current(old));
        clocked.Mute();
        Require(!clocked.Enabled && clocked.Enable() > old);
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
            Require(gate.Push(resumed, samples, 960));
            var delayed = gate.Take()!;
            var ok = SkyAudioAck.Read('m', delayed.AsSpan(0, 16));
            Require(ok.Matches(resumed, ok.Sequence) && !ok.Matches(resumed + 1, 1) && gate.Authorized(resumed, long.MaxValue));
            var rejectedAudio = delayed[..17]; rejectedAudio[16] = 3;
            Require(SkyAudioAck.Read('x', rejectedAudio).Reason == 3);
            rejectedAudio[16] = 9;
            try { SkyAudioAck.Read('x', rejectedAudio); throw new Exception("unknown voice reason accepted"); }
            catch (InvalidDataException) { Require(gate.Enabled); }

            gate.Mute();
            Require(!gate.AfterVoice(long.MaxValue) && !gate.NonSilentAudioSent && !gate.CanQueue(delayed));
            long reopened = gate.Enable();
            Require(reopened > resumed && !gate.AfterVoice(long.MaxValue));
            Require(!gate.Authorized(resumed, long.MaxValue));
            gate.MarkSent(delayed);
            Require(!gate.NonSilentAudioSent && Flag(delayed) == 0);
            for (int i = 0; i < 5; i++)
            {
                Require(gate.Push(reopened, samples, 960)); gate.MarkSent(gate.Take()!);
            }
            Require(gate.Push(reopened, samples, 960)); gate.Dropped(gate.Take()!, 3);
            Require(gate.Push(reopened, samples, 960)); gate.MarkSent(gate.Take()!);
            Require(!gate.NonSilentAudioSent && gate.Drops[3] == 1 && gate.AudibleSegments == 1);
            var bounded = new SkyVoiceGate(() => testClock);
            bounded.SetReady(); bounded.VideoPublished(); long attempt = bounded.Enable();
            Require(bounded.Push(attempt, samples, 960)); var inFlight = bounded.Take()!;
            testClock += 350; Require(bounded.CanQueue(inFlight));
            testClock++; byte committed = 1; bounded.Commit(inFlight, value => committed = value);
            Require(committed == 0 && !bounded.CanQueue(inFlight));
            bounded.SuspendAudio(); bounded.VideoPublished();
            Require(bounded.Current(attempt) && !bounded.CanQueue(inFlight));
            for (int i = 0; i < 6; i++)
            {
                Require(bounded.Push(attempt, samples, 960)); bounded.MarkSent(bounded.Take()!);
            }
            Require(bounded.Authorized(attempt, long.MaxValue));
            Require(bounded.Push(attempt, samples, 960));
            var oldAck = bounded.Take()!;
            bounded.EndRound();
            Require(bounded.Current(attempt) && !bounded.Authorized(attempt, long.MaxValue));
            for (int i = 0; i < 5; i++)
            {
                Require(bounded.Push(attempt, samples, 960)); bounded.MarkSent(bounded.Take()!);
            }
            bounded.MarkSent(oldAck);
            Require(!bounded.NonSilentAudioSent && !bounded.CanQueue(oldAck));
            Require(bounded.Push(attempt, samples, 960)); bounded.MarkSent(bounded.Take()!);
            Require(bounded.AudibleSegments == 2 && bounded.Authorized(attempt, long.MaxValue));
            bounded.AcceptCommand(attempt, long.MaxValue);
            bounded.MuteByUser();
            Require(!bounded.Enabled && !bounded.Push(attempt, samples, 960) && bounded.Authorized(attempt, long.MaxValue));
            bounded.EndRound();
            Require(!bounded.Authorized(attempt, long.MaxValue));
            var stream = new SkyVoiceGate(() => testClock) { Interactive = true };
            stream.SetReady(); stream.VideoPublished(); long opened = stream.Enable();
            testClock += 60_000;
            System.Runtime.InteropServices.Marshal.Copy(new short[960], 0, samples, 960);
            Require(stream.Push(opened, samples, 960));
            var quiet = stream.Take()!;
            stream.Commit(quiet, flag => Require(flag == 1));
            testClock += 1500;
            stream.Acknowledge(new(opened, 1, 0));
            Require(stream.Enabled && stream.AudioDelivered && stream.Authorized(opened, testClock + 1));
            stream.EndRound(); stream.Acknowledge(new(opened, 1, 0));
            Require(stream.Enabled && !stream.AudioDelivered);
            stream.Mute(); long nextOpen = stream.Enable(); stream.Acknowledge(new(opened, 1, 0));
            Require(nextOpen > opened && !stream.AudioDelivered && stream.Enabled);
            Console.WriteLine("PASS Skydive interactive microphone: quiet PCM, video gap, late ACK and mute generation");
            Console.WriteLine("PASS Skydive continuous mic: long clock, gap, end, fresh speech, late ACK and deliberate mute");
            Console.WriteLine("PASS Skydive microphone generations: mute, late receipt, drop, stale commit");
            control.Disconnect();
            Require(gate.Enable() == 0);
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(samples); }
        Console.WriteLine("PASS Skydive voice gate: bounded PCM, mute, stale frames, pause, resume muted, disconnect");
    }

    internal static async Task RunAsync()
    {
        var rejection = SkyPeerRejection.Read([42, 1, 4, 2, 3]);
        Require(rejection.Hint().Contains("创建会话时") && rejection.Hint().Contains("命令扩展第 2 项") &&
            rejection.Hint().Contains("值无效") && SkyPeerRejection.Read([42, 14, 0, 0, 0]).Hint() == "会话运行中");
        foreach (byte[] invalid in new byte[][] { [42], [42, 8, 0, 0, 0], [42, 1, 4, 3, 0], [42, 1, 15, 0, 0], [22, 1, 0, 0, 0] })
        {
            try { SkyPeerRejection.Read(invalid); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("Unbounded rejection detail");
        }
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
        Require(SkydiveBackend.NativeSdp(Sdp) && SkydiveBackend.NativeSdp(Accepted));
        Require(SkydiveBackend.NativeSdp(Sdp.Replace("a=inactive", "a=sendrecv").Replace("a=sendonly", "a=sendrecv")));
        Require(!SkydiveBackend.NativeSdp(Sdp.Replace(Audio, "")) && !SkydiveBackend.NativeSdp(Sdp.Replace(Audio, Audio + Audio)));
        Require(!SkydiveBackend.NativeSdp(Sdp + "\0") && !SkydiveBackend.NativeSdp(Sdp + "m=video 9\r\n"));
        Console.WriteLine("PASS Skydive native SDP envelope: official bidirectional layout, no duplicate or missing section");
        FramePolicyChecks();
        await StaticDesktopAsync();
        PendingRecoveryChecks();
        FlowChecks();
        EncodingChecks();
        await ConsoleChecks();
        await VoiceChecks();
        Commands();
        Pipeline();
        Hybrid();
        RelativeInput();
        AgentLifecycle();
        InputSelection();
        var engine = new SkydiveEngine("workspace", "sd-fast", "low");
        Task<byte[]> Call() => ExchangeFixture(backend, engine, Sdp, null, default);
        await Reject(() => ExchangeFixture(backend, engine with { Workspace = "other" }, Sdp, null, default), CodexIssue.Workspace);
        await Reject(() => ExchangeFixture(backend, engine with { Model = "vision" }, Sdp, null, default), CodexIssue.EngineModel);
        await Reject(() => ExchangeFixture(backend, engine with { Effort = "invalid" }, Sdp, null, default), CodexIssue.EngineEffort);
        await Reject(() => ExchangeFixture(backend, engine, Sdp + "m=audio 9\r\n", null, default), CodexIssue.Signaling);
        await Reject(() => ExchangeFixture(backend, engine, Sdp, Sentinel, default), CodexIssue.Signaling);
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
        await Call();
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
        await ExchangeFixture(backend, engine, Sdp, Sentinel, default, () => permits++);
        Require(permits == 1 && mock.Posts == requests + 1);
        using (var fixture = typeof(SkydiveChecks).Assembly.GetManifestResourceStream("skydive_bootstrap.json")!)
        {
            var request = JsonNode.Parse(fixture)!;
            request["transport"]!["sdp"] = Sdp;
            var bytes = System.Text.Encoding.UTF8.GetBytes(request.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            await backend.ExchangeNativeAsync(engine, bytes, Sentinel, default, () => permits++);
            Require(permits == 2 && mock.Posts == requests + 2 && bytes.SequenceEqual(mock.LastBody!));
            requests = mock.Posts;
        }
        Console.WriteLine("PASS OpenDive official POST: h2 negotiation, unchanged full body, bounded rejection detail");
        using var stop = new CancellationTokenSource();
        try { await ExchangeFixture(backend, engine, Sdp, Sentinel, stop.Token, stop.Cancel); throw new InvalidOperationException(); }
        catch (OperationCanceledException) { Require(mock.Posts == requests); }
    }
}
