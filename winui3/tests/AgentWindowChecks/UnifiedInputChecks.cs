using System.Text.Json;
using Yomori.Host;
using Yomori.Services;

internal static class UnifiedInputChecks
{
    private static void Require(bool condition) { if (!condition) throw new InvalidOperationException("Unified input contract"); }
    private sealed class InterruptedWrite : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            Write(buffer.Span[..1]);
            return ValueTask.FromException(new IOException("partial fixture"));
        }
    }
    private static void PreviewTicketChecks()
    {
        var ticket = Guid.NewGuid();
        var seen = new HashSet<Guid>();
        Require(!PreviewTicket.Accept(false, 5, ticket, ticket));
        Require(!PreviewTicket.Accept(true, 5, Guid.Empty, Guid.Empty));
        Require(PreviewTicket.Consume(false, 5) == (4, Guid.Empty));
        for (int left = 5; left > 0; left--)
        {
            Require(seen.Add(ticket) && PreviewTicket.Accept(true, left, ticket, ticket));
            var next = PreviewTicket.Consume(true, left);
            Require(next.Remaining == left - 1 && !PreviewTicket.Accept(true, next.Remaining, next.Next, ticket));
            ticket = next.Next;
        }
        Require(ticket == Guid.Empty && !PreviewTicket.Accept(true, 0, ticket, ticket));
        Require(Yomori.SkyStop.Terminal("images-ended:3/5") && Yomori.SkyStop.Message("images-ended:3/5").Contains("3/5"));
        Console.WriteLine("PASS one and five frame limits, no ticket reuse or sixth image, partial local receipt");
    }
    private static void SequenceChecks()
    {
        var keys = new[] { "up", "down", "left", "left", "right" };
        var order = NavigationSequence.Parse(JsonSerializer.SerializeToElement(keys));
        var plan = new NavigationSequence(order, 0, Guid.Empty);
        Require(plan.Resolve(Guid.Empty) == null && plan.Count == 5);
        plan = plan.Resume();
        for (var step = 0; step < keys.Length; step++)
        {
            var old = plan.Ticket;
            plan = plan.Resume();
            Require(plan.Resolve(old) == null && plan.Resolve(Guid.Empty) == null);
            Require(plan.Delivered == step && plan.Resolve(plan.Ticket) == keys[step]);
            Require(plan.Advance("unknown", true, true) == null && plan.Advance("rejected", true, true) == null);
            Require(plan.Advance("delivered", false, true) == null && plan.Advance("delivered", true, false) == null);
            var next = plan.Advance("delivered", true, true);
            if (step == keys.Length - 1) Require(next == null);
            else
            {
                Require(next != null && next.Resolve(plan.Ticket) == null && next.Ticket != Guid.Empty);
                plan = next!;
            }
        }
    }
    private static async Task NavigationAsync(AgentSessionServer server, FakeAgent agent, string generation, int epoch, CancellationToken ct)
    {
        const string binding = "0123456789abcdef0123456789abcdef";
        foreach (int width in new[] { 640, 1280, 1920, 2560, 3840 })
        {
            for (int px = 0; px < width; px++)
            {
                var point = new Yomori.Domain.Skydive.ReviewedPointer(px, 1079, width, 1080);
                if (!point.TryGrid(out var grid)) { Require(width > 1280); continue; }
                Require(grid.Width is >= 64 and <= 1280 && grid.X >= 0 && grid.X < grid.Width &&
                    Math.Floor((grid.X + 0.5) * ((double)width / grid.Width)) == px && grid.Y == 1079);
            }
        }
        Require(!new Yomori.Domain.Skydive.ReviewedPointer(0, 0, 3840, 2160).Valid);
        Require(new Yomori.Domain.Skydive.ReviewedPointer(960, 540, 1920, 1080).Valid);
        Console.WriteLine("PASS exact client pixel projection and unrepresentable edges");
        foreach (string scenario in new[] { "revoked", "ok", "click", "right_click", "middle_click", "move", "scroll_up", "scroll_down", "drag", "enter", "a", "ctrl+a", "ctrl+shift+left", "alt+right", "shift+tab", "contradiction", "zero", "lost-release" })
        {
            var session = new UnifiedInputSession(server, generation, epoch, "sky", binding, ct);
            bool current = true;
            Task<string> Send(string key) => session.NavigateOnceAsync(key, binding, 640, 360, () => current);
            foreach (string key in new[] { "shift+insert", "shift+delete", "ctrl+shift+delete", "alt", "ctrl", "ctrl+v", "alt+tab", "ctrl+alt+left", "shift+shift+a", "win+r", "ctrl+a,b", "ctrl++a" })
                Require(await Send(key) == "rejected");
            foreach (var bad in new[] { "click:640:0:640:360", "click:0:360:640:360", "click:-1:0:640:360",
                "click:0:1:800:600", "click:00:0:640:360", "click:1:1:640:360:right" })
                Require(await Send(bad) == "rejected");
            Require(await Send("drag:10:20:640:360:640:3") == "rejected" && await Send("drag:1:1:640:360:1:1") == "rejected");
            var pending = Send(scenario switch
            {
                "drag" => "drag:639:359:640:360:10:20",
                "click" or "right_click" or "middle_click" or "move" or "scroll_up" or "scroll_down" => scenario + ":639:359:640:360",
                "a" or "enter" or "ctrl+a" or "ctrl+shift+left" or "alt+right" or "shift+tab" => scenario,
                _ => "right"
            });
            var capability = agent.Expect("window_input_capabilities");
            agent.Reply(capability, true, capability.Text);
            var open = agent.Expect("input_open_v1");
            Require(open.Button == "sky-r2" && open.Text == binding && await Send("left") == "rejected");
            current = scenario != "revoked";
            agent.Reply(open, true, "unified_input_v1");
            if (current)
            {
                var batch = agent.Expect("input_batch_v1");
                Require(batch.Key == open.Key && batch.Button == binding && batch.Delta == 1 && batch.Y == 1 &&
                    batch.Width == 640 && batch.Height == 360 && batch.EndX == 640 && batch.EndY == 360 &&
                    batch.Text == (scenario switch
                    {
                        "click" => """[{"type":"click","x":639,"y":359,"button":"left","count":1,"modifiers":[],"ms":40}]""",
                        "right_click" => """[{"type":"click","x":639,"y":359,"button":"right","count":1,"modifiers":[],"ms":40}]""",
                        "middle_click" => """[{"type":"click","x":639,"y":359,"button":"middle","count":1,"modifiers":[],"ms":40}]""",
                        "move" => """[{"type":"move","x":639,"y":359}]""",
                        "scroll_up" => """[{"type":"scroll","x":639,"y":359,"dx":0,"dy":120}]""",
                        "scroll_down" => """[{"type":"scroll","x":639,"y":359,"dx":0,"dy":-120}]""",
                        "drag" => """[{"type":"drag","button":"left","ms":300,"points":[{"x":639,"y":359},{"x":10,"y":20}]}]""",
                        "ctrl+a" => """[{"type":"key","keys":["ctrl","a"],"ms":40}]""",
                        "ctrl+shift+left" => """[{"type":"key","keys":["ctrl","shift","left"],"ms":40}]""",
                        "alt+right" => """[{"type":"key","keys":["alt","right"],"ms":40}]""",
                        "shift+tab" => """[{"type":"key","keys":["shift","tab"],"ms":40}]""",
                        "enter" => """[{"type":"key","keys":["enter"],"ms":40}]""",
                        "a" => """[{"type":"key","keys":["a"],"ms":40}]""",
                        _ => """[{"type":"key","keys":["right"],"ms":40}]"""
                    }));
                agent.Reply(batch, true, scenario == "zero" ? "sky_zero_v1:1:2" : JsonSerializer.Serialize(new {
                    serial = 1, statuses = new[] { "succeeded" }, dispatched = 1, held = 0, ticks = 1,
                    first_us = 1, elapsed_us = 40000, reason = 0, attempted = scenario == "contradiction" }));
            }
            string expected = scenario switch { "revoked" or "zero" => "rejected", "contradiction" => "unknown", _ => "delivered" };
            Require(await pending == expected && await Send("right") == "rejected");
            var end = session.EndAsync();
            var release = agent.Expect("input_end_v1");
            Require(release.Key == open.Key);
            if (scenario == "lost-release")
            {
                agent.Reply(release, false, "");
                agent.Reply(agent.Expect("input_idle_v1"), true, "busy");
                Require(!await end);
            }
            else
            {
                agent.Reply(release, true, "released");
                Require(await end);
            }
        }
        var sequence = new NavigationSequence("down,left,left,up,right", 0, Guid.Empty).Resume();
        var sessions = new HashSet<string>();
        foreach (var direction in sequence.Order.Split(','))
        {
            var ticket = sequence.Ticket;
            Require(sequence.Resolve(ticket) == direction);
            var session = new UnifiedInputSession(server, generation, epoch, "sky", binding, ct);
            var send = session.NavigateOnceAsync(direction, binding, 640, 360, () => true);
            var capability = agent.Expect("window_input_capabilities");
            agent.Reply(capability, true, capability.Text);
            var open = agent.Expect("input_open_v1");
            Require(sessions.Add(open.Key));
            agent.Reply(open, true, "unified_input_v1");
            var batch = agent.Expect("input_batch_v1");
            Require(batch.Key == open.Key && batch.Text == JsonSerializer.Serialize(new[] { new { type = "key", keys = new[] { direction }, ms = 40 } }));
            agent.Reply(batch, true, JsonSerializer.Serialize(new {
                serial = 1, statuses = new[] { "succeeded" }, dispatched = 1, held = 0, ticks = 1,
                first_us = 1, elapsed_us = 40000, reason = 0, attempted = false }));
            string delivery = await send;
            var end = session.EndAsync();
            var release = agent.Expect("input_end_v1");
            Require(release.Key == open.Key && !end.IsCompleted && sequence.Advance(delivery, false, true) == null);
            agent.Reply(release, true, "released");
            var next = sequence.Advance(delivery, await end, true);
            if (sessions.Count < 5)
            {
                Require(next != null && next.Resolve(ticket) == null);
                sequence = next!;
            }
            else Require(next == null && delivery == "delivered");
        }
        Require(sessions.Count == 5 && Yomori.SkyStop.Terminal("ended:2/5") && !Yomori.SkyStop.Terminal("armed:2/5"));
        Require(Yomori.SkyStop.Message("release_unknown:2/5").Contains("2/5") && Yomori.SkyStop.Message("release_unknown:2/5").Contains("释放未确认"));
        Console.WriteLine("PASS five ordered directions, unique owners, release between steps, stale ticket and local partial receipt");
        Console.WriteLine("PASS reviewed navigation, concurrent duplicates, revocation, contradictory receipt, zero and unconfirmed release");
    }
    private static async Task DispatchOrderAsync(AgentSessionServer server, FakeAgent agent, string generation, int epoch, CancellationToken ct)
    {
        var gate = new SkySampleGate();
        using var failedStream = new InterruptedWrite();
        var writer = new AgentFrameWriter(failedStream);
        bool aborted = false;
        var partial = new AgentWriteProgress(() => throw new Exception("partial write signalled success"));
        var dummy = new McpCallFrame { Op = "input_batch_v1", Id = "000000000001" };
        Require(!await writer.WriteAsync(dummy, () => false, () => aborted = true, ct, partial));
        Require(!partial.Started && !aborted);
        try { await writer.WriteAsync(dummy, () => true, () => aborted = true, ct, partial); throw new Exception("partial write accepted"); }
        catch (IOException) { Require(aborted && partial.Started && !partial.Flushed); }

        var sky = new UnifiedInputSession(server, generation, epoch, "sky-desktop", "fixture", ct);
        var opening = sky.OpenAsync();
        var cap = agent.Expect("window_input_capabilities");
        agent.Reply(cap, true, cap.Text);
        var open = agent.Expect("input_open_v1");
        Require(UnifiedInputSession.ReceiptCapability == "sky-receipt-v2" && open.Button == "sky-desktop-r2");
        agent.Reply(open, true, "unified_input_v1");
        Require(await opening);
        for (int i = 0; i < 5; i++) (await gate.ReadAsync(ct)).Dispose();
        using var sixth = await gate.ReadAsync(ct);
        var dispatch = gate.DispatchAsync(ct);
        var evidenceRead = gate.ReadAsync(ct);
        sixth.Dispose();
        using var turn = await dispatch.WaitAsync(TimeSpan.FromSeconds(2), ct);
        Require(!evidenceRead.IsCompleted);
        var progress = new AgentWriteProgress(turn.Dispose);
        var pending = sky.ExecuteAsync("[]", 1, "fixture", progress: progress);
        var input = agent.Expect("input_batch_v1");
        Require(input.Delta == 1 && input.Key == open.Key);
        using (await evidenceRead.WaitAsync(TimeSpan.FromSeconds(2), ct))
        {
            Require(progress.Flushed && !pending.IsCompleted);
            var video = server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_v2_png", Key = "fixture", Text = "slot",
                ProcessExe = "fixture.exe", Button = "sky-frame-v1", X = 2 }, generation, ct, epoch, drainObservation: true);
            var read = agent.Expect("gpu_v2_png");
            agent.Reply(input, true, "sky_zero_v1:1:1");
            agent.Reply(read, true, "sky_frame_idle_v1");
            Require((await video).Reply.Data == "sky_frame_idle_v1");
        }
        Require((await pending).Error == "INPUT_NOT_DISPATCHED" && sky.ZeroReason == 1);
        using var next = await gate.DispatchAsync(ct);
        var invalid = sky.ExecuteAsync("[]", 1, "fixture", progress: new AgentWriteProgress(next.Dispose));
        var second = agent.Expect("input_batch_v1");
        Require(second.Delta == 2);
        agent.Reply(second, true, "sky_zero_v1:1:1");
        Require((await invalid).Error == "INPUT_UNKNOWN" && sky.ZeroReason == 0);
        Require(UnifiedInputSession.ParseZero(new McpReplyFrame { Id = input.Id, Ok = true, Data = "sky_zero_v1:1:9" }, input.Id, 1) == 9);
        Require(UnifiedInputSession.ParseZero(new McpReplyFrame { Id = input.Id, Ok = true, Data = "sky_zero_v1:1:10" }, input.Id, 1) == 0);
        var bad = new McpReplyFrame { Id = input.Id, Ok = true, Data = "sky_zero_v1:1:1", DeliveryUncertain = true };
        Require(UnifiedInputSession.ParseZero(bad, input.Id, 1) == 0);
        var known = sky.ExecuteAsync("[]", 3, "fixture", progress: new AgentWriteProgress(() => { }));
        var third = agent.Expect("input_batch_v1");
        agent.Reply(third, true, """{"serial":3,"statuses":["succeeded","interrupted","skipped"],"dispatched":1,"held":0,"ticks":20,"first_us":1,"elapsed_us":50100,"reason":1,"attempted":false}""");
        var report = (await known).Report ?? throw new InvalidOperationException("missing partial receipt");
        Require(report.MatchedPrefix([1,1,1]) == 1 && !report.Attempted && report.Reason == 1);
        Require(report.MatchedPrefix([2,1,1]) == -1 && (report with { Held = 1 }).MatchedPrefix([1,1,1]) == -1);
        Require((report with { Statuses = ["succeeded", "skipped", "succeeded"] }).MatchedPrefix([1,1,1]) == -1);
        var unknown = sky.ExecuteAsync("[]", 1, "fixture", progress: new AgentWriteProgress(() => { }));
        agent.Reply(agent.Expect("input_batch_v1"), true, """{"serial":4,"statuses":["interrupted"],"dispatched":0,"held":0,"ticks":21,"first_us":1,"elapsed_us":400,"reason":5,"attempted":true}""");
        Require((await unknown).Report is { Reason: 5, Attempted: true });
        var legacy = sky.ExecuteAsync("[]", 1, "fixture", progress: new AgentWriteProgress(() => { }));
        agent.Reply(agent.Expect("input_batch_v1"), true, """{"serial":5,"statuses":["succeeded"],"dispatched":1,"held":0,"ticks":22,"first_us":1,"elapsed_us":100}""");
        Require((await legacy).Error == "INPUT_UNKNOWN");
        foreach (var stamp in new[] { "false", "-1", "401", "null" })
        {
            var checking = sky.ExecuteAsync("[]", 1, "fixture", progress: new AgentWriteProgress(() => { }));
            var request = agent.Expect("input_batch_v1");
            agent.Reply(request, true, $$"""{"serial":{{request.Delta}},"statuses":["interrupted"],"dispatched":0,"held":0,"ticks":23,"first_us":{{stamp}},"elapsed_us":400,"reason":4,"attempted":false}""");
            var checkedReport = await checking;
            Require(stamp == "null" ? checkedReport.Report is { FirstUs: null, Attempted: false } zero &&
                zero.MatchedPrefix([1]) == 0 : checkedReport.Error == "INPUT_UNKNOWN");
        }
        Console.WriteLine("PASS Skydive v2 input receipts: prefix, cost, held, uncertain and legacy");
        var ending = sky.EndAsync();
        agent.Reply(agent.Expect("input_end_v1"), true, "released");
        Require(await ending);
        string binding = "desk3:" + new string('a', 32);
        Require(FrameReplyValidation.ScopeMatches(binding, true) && !FrameReplyValidation.ScopeMatches(binding, false));
        Require(!FrameReplyValidation.ScopeMatches(binding + "x", true) && !FrameReplyValidation.ScopeMatches("legacy", true));
        Require(!FrameReplyValidation.DesktopBinding("desk3:observed") &&
            !FrameReplyValidation.ScopeMatches("desk3:observed", true) && !FrameReplyValidation.ScopeMatches("desk3:observed", false));
        Require(FrameReplyValidation.DesktopWaiting("desk3:wait") && !FrameReplyValidation.DesktopBinding("desk3:wait"));
        Require(FrameReplyValidation.DesktopWaiting("desk3:change") && !FrameReplyValidation.DesktopBinding("monitor-only"));
        Require(FrameReplyValidation.PinnedBinding("window-only", true, false) &&
            !FrameReplyValidation.PinnedBinding("window-only", false, false) &&
            !FrameReplyValidation.PinnedBinding("window-only", true, true) &&
            !FrameReplyValidation.PinnedBinding("monitor-only", true, false) &&
            !FrameReplyValidation.PinnedBinding(binding, true, false) &&
            FrameReplyValidation.PinnedBinding(new string('a',32), true, false));
        var desktop = new UnifiedInputSession(server, generation, epoch, "sky-monitor", "source", ct);
        var startDesk = desktop.OpenAsync();
        var deskCap = agent.Expect("window_input_capabilities");
        agent.Reply(deskCap, true, deskCap.Text);
        var deskOpen = agent.Expect("input_open_v1");
        Require(deskOpen.Button == "sky-monitor-r4" && deskOpen.Text == "source" && deskOpen.Key != open.Key);
        agent.Reply(deskOpen, true, UnifiedInputSession.Capability);
        Require(await startDesk);
        const string details = ",\"reason\":0,\"attempted\":false";
        foreach (var test in new[] { (held: 0, field: details + ",\"handoff\":true", ok: true), (held: 1, field: details + ",\"handoff\":true", ok: false),
            (held: 0, field: details, ok: false), (held: 0, field: details + ",\"handoff\":1", ok: false),
            (held: 0, field: ",\"handoff\":true", ok: false) })
        {
            var sent = desktop.ExecuteAsync("[]", 1, binding, progress: new AgentWriteProgress(() => { }));
            var call = agent.Expect("input_batch_v1");
            Require(call.Key == deskOpen.Key && call.Button == binding);
            agent.Reply(call, true, $$"""{"serial":{{call.Delta}},"statuses":["succeeded"],"dispatched":1,"held":{{test.held}},"ticks":40,"first_us":1,"elapsed_us":42{{test.field}} }""");
            var result = await sent;
            Require(test.ok ? result.Report is { Handoff: true, Held: 0 } : result.Error == "INPUT_UNKNOWN");
        }
        int serialBeforeMute = desktop.Serial;
        var notStarted = new AgentWriteProgress(() => throw new InvalidOperationException("muted frame flushed"));
        var muted = await desktop.ExecuteAsync("[]", 1, binding, progress: notStarted, voiceCurrent: () => false);
        Require(muted.Error == "VOICE_RETIRED" && !notStarted.Started && desktop.Serial == serialBeforeMute);
        foreach (bool frameFirst in new[] { true, false })
        {
            var pendingZero = new SkyZeroRead(desktop.Serial + 1);
            var dispatchZero = desktop.ExecuteAsync("[]", 1, binding, progress: new AgentWriteProgress(() => { }));
            var batchZero = agent.Expect("input_batch_v1");
            Require(pendingZero.Serial == batchZero.Delta);
            var reading = server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_v2_png", Text = "slot", Button = "sky-frame-v1",
                ProcessExe = "Yomori.SessionDesktop", X = 2, Key = "sky3:source", Delta = batchZero.Delta }, generation, ct, epoch, drainObservation: true);
            var readZero = agent.Expect("gpu_v2_png");
            string marker = $"sky_unwritten_v1:{batchZero.Delta}";
            Task<bool>? verified = null;
            if (frameFirst)
            {
                agent.Reply(readZero, true, marker);
                Require((await reading).Reply.Data == marker);
                verified = pendingZero.VerifiedAsync(batchZero.Delta, ct);
                Require(!verified.IsCompleted);
            }
            agent.Reply(batchZero, true, $"sky_zero_v1:{batchZero.Delta}:7");
            Require((await dispatchZero).Error == "INPUT_NOT_DISPATCHED" && desktop.ZeroReason == 7);
            pendingZero.Settle(true);
            if (!frameFirst)
            {
                agent.Reply(readZero, true, marker);
                Require((await reading).Reply.Data == marker);
                verified = pendingZero.VerifiedAsync(batchZero.Delta, ct);
            }
            Require(await verified! && !await pendingZero.VerifiedAsync(batchZero.Delta + 1, ct));
        }
        var uncertain = new SkyZeroRead(20);
        uncertain.Settle(false); uncertain.Settle(true);
        Require(!await uncertain.VerifiedAsync(20, ct));
        Console.WriteLine("PASS Skydive unwritten TCP: both reply orders, serial fence and no false settlement");
        var releaseDesk = desktop.EndAsync();
        agent.Reply(agent.Expect("input_end_v1"), true, "released");
        Require(await releaseDesk);
        foreach (var entry in new[] { (scope: "sky-monitor", grant: "sky-monitor-r5", prefix: "sky3:live:"),
            (scope: "sky", grant: "sky-r3", prefix: "win3:") })
        {
            string refId = entry.prefix + new string('a', 32);
            var local = new UnifiedInputSession(server, generation, epoch, entry.scope, refId, ct) { LocalConsole = true };
            var liveOpening = local.OpenAsync();
            var liveCap = agent.Expect("window_input_capabilities");
            agent.Reply(liveCap, true, liveCap.Text);
            var grant = agent.Expect("input_open_v1");
            Require(grant.Button == entry.grant && grant.Text == refId && grant.Key != deskOpen.Key);
            agent.Reply(grant, true, UnifiedInputSession.Capability);
            Require(await liveOpening);
            var work = local.ExecuteAsync("[]", 1, binding, progress: new AgentWriteProgress(() => { }));
            var request = agent.Expect("input_batch_v1");
            Require(request.Delta == 1 && request.HoldMs > 25000);
            string extra = entry.scope == "sky" ? "" : ",\"handoff\":false";
            agent.Reply(request, true, $$"""{"serial":1,"statuses":["succeeded"],"dispatched":1,"held":9,"ticks":55,"first_us":1,"elapsed_us":25000010,"reason":0,"attempted":false{{extra}} }""");
            Require((await work).Report is { Held: 9, ElapsedUs: 25000010 });
            if (entry.scope == "sky")
            {
                int allowed = 1;
                var moving = local.ExecuteAsync("[]", 1, new string('c', 32), progress: new AgentWriteProgress(() => { }),
                    voiceCurrent: () => Volatile.Read(ref allowed) == 1);
                var activeCall = agent.Expect("input_batch_v1");
                var renewal = agent.Expect("input_pulse_v1");
                Require(renewal.Delta == 2 && renewal.Button != "cut" && renewal.Key == grant.Key);
                Volatile.Write(ref allowed, 0);
                agent.Reply(renewal, true, "working");
                var cancelCall = agent.Expect("input_pulse_v1");
                Require(cancelCall.Delta == 2 && cancelCall.Button == "cut");
                agent.Reply(cancelCall, true, "working");
                agent.Reply(activeCall, true, """{"serial":2,"statuses":["interrupted"],"dispatched":0,"held":0,"ticks":56,"first_us":1,"elapsed_us":2200000,"reason":7,"attempted":true}""");
                Require((await moving).Report is { Reason: 7, Attempted: true, Held: 0 } stopped && stopped.MatchedPrefix([1]) == 0);
                var invalidCut = local.ExecuteAsync("[]", 1, progress: new AgentWriteProgress(() => { }));
                agent.Reply(agent.Expect("input_batch_v1"), true, """{"serial":3,"statuses":["interrupted"],"dispatched":0,"held":1,"ticks":57,"first_us":1,"elapsed_us":100,"reason":7,"attempted":true}""");
                Require((await invalidCut).Error == "INPUT_UNKNOWN");
            }
            var drain = local.EndAsync();
            agent.Reply(agent.Expect("input_end_v1"), true, "released");
            Require(await drain);
        }
        Console.WriteLine("PASS Skydive local TCP: independent grants and long-action receipts");
        Console.WriteLine("PASS Skydive desktop TCP: separate grant, scoped bindings, strict handoff and release");
        Console.WriteLine("PASS Skydive dispatch TCP: sixth sample, flush before read, no receipt deadlock, partial write and serial fence");
    }
    internal static async Task RunAsync(AgentSessionServer server, FakeAgent agent, string generation, int epoch, CancellationToken ct)
    {
        using var schema = JsonDocument.Parse(McpInputBatch.Schema());
        Require(schema.RootElement.GetProperty("required").GetArrayLength() == 4 &&
            !schema.RootElement.GetProperty("properties").TryGetProperty("action", out _));
        const string id = "15aab416a26f493c85237204c92ff635";
        static McpInputBatch? Parse(string json)
        {
            using var d = JsonDocument.Parse(json);
            return McpInputBatch.Parse(d.RootElement);
        }
        string Args(string commands) => JsonSerializer.Serialize(new { channel_id = "test", target = new { scope = "desktop" },
            request_id = id, commands = JsonSerializer.Deserialize<JsonElement>(commands) });
        var raw = Args("""[{"type":"hold","keys":["w","d"]},{"type":"wait","ms":500},{"type":"release"}]""");
        var batch = Parse(raw)!;
        Require(batch != null && batch.Count == 3 && batch.Reference.Length == 0);
        Require(Parse("""{"channel":"a","action":"click","x":0,"y":0}""") == null);
        Require(Parse(raw.Replace("\"channel_id\":", "\"channel_id\":\"x\",\"channel_id\":")) == null);
        Require(Parse(raw.Replace("desktop", "window")) == null);
        Require(Parse(raw.Replace("\"desktop\"", "\"window\",\"window_ref\":\"" + new string('a', 32) + "\""))?.Scope == "window");
        foreach (var bad in new[] { "[]", """[{"type":"hold","keys":["w"]}]""", """[{"type":"click","x":1}]""",
            """[{"type":"wheel","delta":1}]""", """[{"type":"press","key":"x"}]""", """[{"type":"wait","ms":15001}]""",
            """[{"type":"wait","ms":8000},{"type":"wait","ms":8000}]""", """[{"type":"press","keys":["w"],"ms":6001}]""" })
            Require(Parse(Args(bad)) == null);
        var ledger = new InputRequests(); int calls = 0;
        Task<object> Send(string caller, string gen, CancellationToken listener) => ledger.OnceAsync(batch!, caller, listener, gen, epoch,
            () => Task.FromResult<object>(Interlocked.Increment(ref calls)), e => e);
        Require((int)await Send("a", generation, ct) == 1 && (int)await Send("a", generation, ct) == 1);
        Require(await Send("b", generation, ct) is string && await Send("a", "other", ct) is string && calls == 1);
        Require(ledger.Lookup(batch!.Request, batch.Channel, "a", ct, generation, epoch) is { IsCompletedSuccessfully: true });
        Require(ledger.Lookup(batch.Request, batch.Channel, "b", ct, generation, epoch) == null);
        Require(ledger.Lookup(batch.Request, "wrong", "a", ct, generation, epoch) == null);
        Require(ledger.Lookup(batch.Request, batch.Channel, "a", ct, generation, epoch + 1) == null && calls == 1);
        using var replaced = new CancellationTokenSource();
        Require(await Send("a", generation, replaced.Token) is string && calls == 1);
        var pointer = Parse(Args("""
            [{"type":"move","x":1024,"y":576},{"type":"click","x":1073,"y":1056},
             {"type":"wait","ms":150},{"type":"move","x":{"relative":-177},"y":504},
             {"type":"scroll","dy":-120},{"type":"drag","points":[{"x":8,"y":8},{"x":80,"y":40}]}]
            """)) ?? throw new InvalidOperationException("desktop mouse batch rejected");
        Require(pointer.Scope == "desktop" && pointer.Reference.Length == 0 && pointer.Count == 6);
        // Reusing the same request ID for a different batch must not replay either operation.
        var conflict = await ledger.OnceAsync(pointer, "a", ct, generation, epoch,
            () => Task.FromResult<object>(Interlocked.Increment(ref calls)), e => e);
        Require(conflict is "INPUT_REQUEST_CONFLICT" && calls == 1);
        var control = new UnifiedInputSession(server, generation, epoch, "desktop", "", ct);
        var opening = control.OpenAsync();
        var probe = agent.Expect("window_input_capabilities"); Require(probe.Text == "unified_input_v1");
        agent.Reply(probe, true, probe.Text);
        var open = agent.Expect("input_open_v1"); Require(open.Button == "desktop" && open.Key.Length == 32);
        agent.Reply(open, true, probe.Text); Require(await opening);
        var sending = control.ExecuteAsync(batch!.Commands, batch.Count);
        var payload = agent.Expect("input_batch_v1"); Require(payload.Key == open.Key && payload.Delta == 1 && payload.Text == batch.Commands);
        agent.Reply(payload, true, """{"statuses":["succeeded","succeeded","succeeded"],"held":0,"ticks":10,"serial":1,"dispatched":1,"first_us":1,"elapsed_us":500001}""");
        Require((await sending).Report is { Held: 0, Dispatched: 1, Statuses.Length: 3 });
        var moving = control.ExecuteAsync(pointer.Commands, pointer.Count);
        var mouse = agent.Expect("input_batch_v1");
        Require(mouse.Key == open.Key && mouse.Delta == 2 && mouse.Text == pointer.Commands &&
            string.IsNullOrEmpty(open.Text) && string.IsNullOrEmpty(mouse.Button));
        agent.Reply(mouse, true, """{"serial":2,"statuses":["succeeded","succeeded","succeeded","succeeded","succeeded","succeeded"],"dispatched":5,"held":0,"ticks":11,"first_us":1,"elapsed_us":355000}""");
        Require((await moving).Report is { Held: 0, Dispatched: 5, Statuses.Length: 6 });
        var ending = control.EndAsync(); var close = agent.Expect("input_end_v1"); Require(close.Key == open.Key);
        agent.Reply(close, true, "released"); Require(await ending);
        var idle = UnifiedInputSession.VerifyIdleAsync(server, generation, epoch);
        agent.Reply(agent.Expect("input_idle_v1"), true, "busy"); Require(!await idle);
        var verified = UnifiedInputSession.VerifyIdleAsync(server, generation, epoch);
        agent.Reply(agent.Expect("input_idle_v1"), true, "idle"); Require(await verified);
        var receipt = new McpReplyFrame { Id = "receipt", Ok = true, CapturedAtMs = 1234, Data = "mcp_zero_v1:1:reference_expired" };
        Require(UnifiedInputSession.McpRejection(receipt, "receipt", 1) == "reference_expired");
        Require(UnifiedInputSession.McpRejection(receipt, "other", 1) == null);
        Require(UnifiedInputSession.McpRejection(receipt, "receipt", 2) == null);
        receipt.FrameSeq = 1;
        Require(UnifiedInputSession.McpRejection(receipt, "receipt", 1) == null);
        var evidence = new UnifiedInputSession(server, generation, epoch, "window", new string('c', 32), ct) { Evidence = true };
        var negotiation = evidence.OpenAsync();
        var evidenceProbe = agent.Expect("window_input_capabilities");
        Require(evidenceProbe.Text == UnifiedInputSession.McpEvidence);
        agent.Reply(evidenceProbe, true, evidenceProbe.Text);
        var evidenceOpen = agent.Expect("input_open_v1");
        Require(evidenceOpen.Text == new string('c', 32));
        agent.Reply(evidenceOpen, true, UnifiedInputSession.Capability);
        Require(await negotiation);
        var refused = evidence.ExecuteAsync(batch.Commands, batch.Count, progress: new AgentWriteProgress(static () => { }));
        var evidenceBatch = agent.Expect("input_batch_v1");
        Require(evidenceBatch.Key == evidenceOpen.Key && evidenceBatch.Button == UnifiedInputSession.McpEvidence);
        agent.Reply(evidenceBatch, true, "mcp_zero_v1:1:reference_expired");
        Require((await refused).Error == "INPUT_TARGET" && evidence.Rejection == "reference_expired");
        var evidenceEnd = evidence.EndAsync();
        agent.Reply(agent.Expect("input_end_v1"), true, "released");
        Require(await evidenceEnd);
        Console.WriteLine("PASS unified input: canonical array, duplicate fences, ordered TCP batch and release");
        var folder = Path.Combine(Path.GetTempPath(), "workspace", "scripts");
        string? SelectFile(string path) => Yomori.WorkspaceProgramSelection.Match(folder, path, ["App.exe", "plan.json"]);
        Require(SelectFile(Path.Combine(folder, "APP.EXE")) == "App.exe");
        foreach (var path in new[] { "App.exe", Path.Combine(folder, "..", "App.exe"), Path.Combine(folder, "child", "App.exe"),
            Path.Combine(folder, "missing.exe"), Path.Combine(folder, "plan.json"), Path.Combine(folder + "2", "App.exe") })
            Require(SelectFile(path) == null);
        foreach (var final in new[] { "ended", "partial_released", "delivered_released", "rejected", "unknown", "release_unknown" })
        {
            var states = new Queue<string>(new[] { "executing", "releasing", final });
            Require(await Yomori.SkyStop.WaitAsync(() => Task.FromResult(states.Dequeue()), () => true, () => Task.CompletedTask) == final);
            Require(Yomori.SkyStop.Message(final).Contains("控制已释放") == (final == "delivered_released"));
        }
        int reads = 0;
        Task<string> Pending() { reads++; return Task.FromResult("releasing"); }
        Require(await Yomori.SkyStop.WaitAsync(Pending, () => true, () => Task.CompletedTask) == "timeout" && reads == 48);
        Require(await Yomori.SkyStop.WaitAsync(Pending, () => false, () => Task.CompletedTask) == "timeout" && reads == 48);
        PreviewTicketChecks();
        SequenceChecks();
        await NavigationAsync(server, agent, generation, epoch, ct);
        await DispatchOrderAsync(server, agent, generation, epoch, ct);
    }
}
