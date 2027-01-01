using System.Text.Json;
using Yomori.Host;
using Target = Yomori.Host.WorkspaceDelegation.Target;

internal static class Program
{
    private static int _checks;
    private static readonly string Draft = "测试指令" + Guid.NewGuid().ToString("N");
    private static readonly Guid Other = Guid.NewGuid();
    private static void Check(bool pass, string label)
    {
        if (!pass) throw new InvalidOperationException(label);
        _checks++;
    }

    private sealed class Fixture
    {
        internal long Now = 100;
        internal readonly Guid Caller = Guid.NewGuid();
        internal readonly Guid Binding = Guid.NewGuid();
        internal readonly WorkspaceDelegation State;
        internal Target[] Targets;
        internal Guid Operation;
        internal readonly Guid Key = Guid.NewGuid();
        internal Fixture(string scope = "window", Func<long>? clock = null)
        {
            State = new(clock ?? (() => Now));
            Targets = [new("test", scope, Binding, Now)];
        }

        internal JsonElement? Try(object input, Guid? caller = null, bool available = true)
        {
            var args = input is JsonElement json ? json : JsonSerializer.SerializeToElement(input);
            var value = State.Execute(caller ?? Caller, args, Targets, available, input: true);
            if (value == null) return null;
            var result = JsonSerializer.SerializeToElement(value);
            var raw = result.GetRawText();
            Check(!raw.Contains(Binding.ToString("N")) && !raw.Contains(Caller.ToString("N")) &&
                !raw.Contains(Draft[4..]) && !result.TryGetProperty("text", out _), "private data in response");
            return result;
        }

        internal JsonElement Send(object args) => Try(args) ?? throw new InvalidOperationException("unexpected denial");
        internal string Ticket() => Send(new { action = "targets" }).GetProperty("targets")[0].GetProperty("target").GetString()!;
        internal object Start(string ticket, string strategy = "auto", string? scope = null, string? text = null,
            string channel = "test", Guid? key = null) => new { action = "start", channel, scope = scope ?? Targets[0].Scope,
                target = ticket, strategy, text = text ?? Draft, request = (key ?? Key).ToString("N") };
        internal object Op(string action, Guid? operation = null) => new { action, operation = (operation ?? Operation).ToString("N") };
        internal object Instruct(Guid id, string? text = null) => new { action = "instruct", operation = Operation.ToString("N"),
            request = id.ToString("N"), text = text ?? Draft };
        internal JsonElement Begin(object? start = null)
        {
            var first = Send(start ?? Start(Ticket()));
            Operation = Guid.ParseExact(first.GetProperty("operation").GetString()!, "N");
            Check(Operation == State.ActiveOperation && State.ActiveTarget == Targets[0] &&
                State.ActivePhase == "pending_local_preview" && !State.IsTerminal(Operation), "start state");
            return first;
        }
        internal void Run()
        {
            Begin();
            Check(State.Approve(Operation, Binding), "approve");
            Check(State.Take(Operation, Binding)?.Request == Key && State.Acknowledge(Operation, Binding, Key, true), "first delivery");
        }
    }

    private static void Arguments()
    {
        var f = new Fixture();
        var status = new { action = "status" };
        Check(f.Try(status, Guid.Empty) == null && f.Try(new { action = "targets", voice = false }) == null, "identity or extra field");
        Check(f.Try(new { action = "targets" }, available: false) == null &&
            !f.Try(status, available: false)!.Value.GetProperty("available").GetBoolean(), "host busy");
        foreach (string source in new[] { "null", "[]", "{}", "{\"action\":7}", "{\"action\":\"STATUS\"}",
            "{\"action\":\"status\",\"action\":\"status\"}", "{\"action\":\"\\ud800\"}" })
        {
            using var doc = JsonDocument.Parse(source);
            Check(f.Try(doc.RootElement) == null, "malformed input");
        }
        string ticket = f.Ticket();
        foreach (var bad in new[] { f.Start(ticket, scope: "desktop"), f.Start(ticket, scope: "preview"),
            f.Start(ticket, strategy: "manual"), f.Start(ticket, channel: "other"), f.Start(ticket, channel: new string('a', 129)),
            f.Start(ticket, text: new string('x', 801)), f.Start(ticket, text: "  "), f.Start(ticket, text: "x\ny"),
            f.Start(ticket, key: Guid.Empty), f.Start(new string('A', 32)), f.Start(Guid.Empty.ToString("N")),
            f.Start(Guid.NewGuid().ToString()), f.Start(ticket, channel: ""), f.Op("pause"),
            new { action = "start", target = ticket, text = Draft, request = f.Key.ToString("N"), channel = "test", scope = "window", caller = "test" } })
            Check(f.Try(bad) == null, "invalid start or mutation");
        var start = f.Start(ticket, "relative", text: new string('字', 800));
        Check(f.Try(start, Other) == null && f.Try(start, available: false) == null, "ticket owner and occupancy");
        f.Begin(start);
        Check(f.State.Preview(f.Operation, f.Binding) is { Strategy: "relative", Text.Length: 800 }, "valid maximum text");
    }

    private static void Tickets()
    {
        var f = new Fixture();
        Target original = f.Targets[0];
        f.Targets = [original with { Binding = Guid.Empty }, original with { Scope = "screen" },
            original with { ListedAt = f.Now + 1 }, original with { ListedAt = f.Now - 27_000 }, original];
        var listing = f.Send(new { action = "targets" }).GetProperty("targets");
        Check(listing.GetArrayLength() == 1 && listing[0].GetProperty("expiresInMs").GetInt64() == 27_000, "filtered targets");
        var ticket = listing[0].GetProperty("target").GetString()!;
        f.Targets = [original with { Binding = Other }];
        Check(f.Try(f.Start(ticket)) == null, "retired binding");
        f.Targets = [original];
        Check(f.Try(f.Start(ticket)) == null, "returning target does not restore ticket");
        ticket = f.Ticket();
        f.Now += 27_000;
        Check(f.Try(f.Start(ticket)) == null, "expired ticket");
        f.Targets = Enumerable.Range(0, 40).Select(_ => new Target("test", "window", Guid.NewGuid(), f.Now)).ToArray();
        for (int i = 0; i < 3; i++) Check(f.Send(new { action = "targets" }).GetProperty("targets").GetArrayLength() == 32, "listing bound");
        Check(f.Try(new { action = "targets" }) == null, "ticket cap");
    }

    private static void Ownership()
    {
        var f = new Fixture("desktop");
        var s = f.State;
        var unused = f.Ticket();
        var ticket = f.Ticket();
        var start = f.Start(ticket, "absolute");
        var first = f.Begin(start);
        var op = f.Operation;
        var binding = f.Binding;
        Check(f.Send(start).GetRawText() == first.GetRawText() && f.Try(f.Start(ticket, "absolute", text: "变更")) == null &&
            f.Try(f.Start(ticket)) == null && f.Try(f.Start(unused, "absolute")) == null, "start idempotence and mismatches");
        foreach (string verb in new[] { "pause", "resume", "stop", "handoff", "result", "progress" })
            Check(f.Try(f.Op(verb), Other) == null && f.Try(f.Op(verb, Other)) == null, "foreign caller or operation");
        Check(f.Try(new { action = "targets" }) == null && f.Try(f.Op("resume")) == null &&
            f.Try(f.Op("pause")) == null && f.Try(f.Instruct(Other)) == null, "pending state boundary");
        Check(s.Preview(op, Other) == null && s.Preview(Other, binding) == null && s.Take(op, binding) == null &&
            !s.Approve(op, Other) && !s.Approve(Other, binding), "local binding and approval");
        var preview = s.Preview(op, binding)!;
        Check(preview.Text == Draft && preview.Strategy == "absolute" && preview.Operation == op &&
            !preview.ToString().Contains(Draft) && JsonSerializer.Serialize(preview) == "{}", "local preview exposure");
        Check(s.Approve(op, binding) && !s.Approve(op, binding) && s.Preview(op, binding) == null &&
            s.Take(op, Other) == null && !s.Acknowledge(op, binding, f.Key, true), "approval is single-use");
        var command = s.Take(op, binding)!;
        Check(command.Text == Draft && command.Strategy == "absolute" && command.Request == f.Key &&
            s.Take(op, binding) == null && f.Try(f.Instruct(Other)) == null, "take once");
        Check(!s.Acknowledge(op, Other, f.Key, true) && !s.Acknowledge(op, binding, Other, true) &&
            s.Acknowledge(op, binding, f.Key, true) && !s.Acknowledge(op, binding, f.Key, true), "receipt binding");
        Check(s.ReportSteps(op, binding, 2) && !s.ReportSteps(op, binding, 1) && !s.ReportSteps(op, binding, 61), "step bounds");
        var result = f.Send(f.Op("handoff"));
        Check(s.IsTerminal(op) && s.TerminalPhase(op) == "handed_off" && s.ActivePhase == null && s.ActiveTarget == null &&
            result.GetProperty("steps").GetInt32() == 2 && !result.GetProperty("effectVerified").GetBoolean(), "handoff outcome");
        foreach (var retry in new[] { start, f.Op("result"), f.Op("progress"), f.Op("stop") })
            Check(f.Send(retry).GetRawText() == result.GetRawText(), "immutable terminal receipt");
        Check(f.Try(f.Start(unused, key: Other)) == null && f.Try(f.Op("resume")) == null && f.Try(f.Instruct(Other)) == null,
            "consumed ticket or terminal mutation");
        f.Begin(f.Start(f.Ticket(), key: Other));
        Check(!s.Approve(op, binding) && !s.Finish(op, binding, "cancelled") && f.Send(f.Op("stop", op)).GetRawText() == result.GetRawText() &&
            s.ActiveOperation == f.Operation, "late callback changed new operation");
        f.Send(f.Op("stop"));
        Check(s.TerminalPhase(f.Operation) == "cancelled" && s.Take(f.Operation, binding) == null, "stop before approval");
    }

    private static void Instructions()
    {
        var f = new Fixture();
        f.Run();
        var s = f.State;
        var op = f.Operation;
        var binding = f.Binding;
        var request = Guid.NewGuid();
        var note = f.Instruct(request, new string('字', 256));
        Check(f.Try(note, Other) == null && f.Try(f.Instruct(f.Key)) == null && f.Try(f.Instruct(Guid.Empty)) == null &&
            f.Try(f.Instruct(request, new string('字', 257))) == null && f.Try(f.Instruct(request, "\t")) == null,
            "invalid correction");
        Check(f.Send(note).GetProperty("instruction").GetString() == "queued" && f.Try(note) == null &&
            f.Try(f.Instruct(Other)) == null, "single outstanding correction");
        var paused = f.Send(f.Op("pause"));
        Check(s.ActivePhase == "paused" && paused.GetProperty("instruction").GetString() == "discarded" &&
            s.Take(op, binding) == null && f.Try(f.Instruct(Other)) == null, "discard on pause");
        f.Send(f.Op("resume"));
        Check(s.Take(op, binding) == null && f.Try(note) == null && f.Try(f.Instruct(request, "替换")) == null,
            "resume must not rearm draft");
        f.Send(f.Instruct(Other));
        Check(s.Take(op, binding) is { Text: var text, Request: var key } && text == Draft && key == Other,
            "valid queued correction");
        Check(!s.PauseLocally(op, Other) && s.PauseLocally(op, binding) && f.Try(f.Op("resume")) == null &&
            !s.ResumeLocally(Other, binding) && s.ResumeLocally(op, binding), "local pause ownership");
        Check(f.Send(f.Op("progress")).GetProperty("instruction").GetString() == "unknown" &&
            !s.Acknowledge(op, binding, Other, true) && s.Take(op, binding) == null && f.Try(f.Instruct(Other)) == null,
            "ambiguous delivery must not replay");
        for (int i = 2; i < 8; i++)
        {
            var id = Guid.NewGuid();
            f.Send(f.Instruct(id));
            Check(s.Take(op, binding)?.Request == id && !s.Acknowledge(op, binding, Other, true) &&
                s.Acknowledge(op, binding, id, i != 7) && f.Try(f.Instruct(id)) == null, "unique correction receipt");
        }
        Check(f.Try(f.Instruct(Guid.NewGuid())) == null && !s.Finish(op, binding, Draft) &&
            s.Finish(op, binding, "uncertain") && !s.Finish(op, binding, "ended_unverified"), "correction cap and finality");
        var result = f.Send(f.Op("result"));
        Check(result.GetProperty("evidence").GetString() == "unknown" && !result.GetProperty("serviceConfirmed").GetBoolean(),
            "uncertain result");
    }

    private static void Interruption()
    {
        var f = new Fixture();
        f.Begin();
        var s = f.State;
        var op = f.Operation;
        var binding = f.Binding;
        Check(s.Approve(op, binding), "local approval");
        f.Send(f.Op("pause"));
        Check(s.PauseLocally(op, binding) && f.Try(f.Op("resume")) == null && s.ResumeLocally(op, binding),
            "local override while remotely paused");
        Check(s.Take(op, binding) == null && !s.Approve(op, binding) && f.Try(f.Instruct(f.Key)) == null,
            "initial instruction cannot be rearmed");
        f.Send(f.Instruct(Other));
        Check(s.Take(op, binding)?.Request == Other, "correction pending receipt");
        var stopped = f.Send(f.Op("stop"));
        Check(stopped.GetProperty("instruction").GetString() == "unknown" && !s.Acknowledge(op, binding, Other, true) &&
            s.Take(op, binding) == null && f.Send(f.Op("result")).GetRawText() == stopped.GetRawText(),
            "late success cannot overwrite unknown delivery");

        var start = f.Start(f.Ticket(), key: Guid.NewGuid());
        f.Begin(start);
        Check(!s.Finish(f.Operation, Other, "rejected") && s.Finish(f.Operation, binding, "rejected") &&
            !s.Approve(f.Operation, binding) && f.Send(start).GetProperty("phase").GetString() == "rejected",
            "local rejection is final");
    }

    private static void Deadlines()
    {
        var f = new Fixture();
        var start = f.Start(f.Ticket());
        f.Begin(start);
        f.Now += 14_999;
        f.Send(start);
        Check(f.Try(f.Op("progress"), Other) == null && f.Try(f.Op("resume")) == null &&
            f.State.Preview(f.Operation, f.Binding) != null, "rejected calls and local preview");
        f.Now++;
        Check(!f.State.Approve(f.Operation, f.Binding) && f.State.TerminalPhase(f.Operation) == "expired" &&
            f.Try(f.Op("result"), Other) == null, "no lease renewal on replay or local activity");
        f.Now += 119_999;
        Check(f.Send(f.Op("result")).GetProperty("terminal").GetBoolean(), "receipt retained");
        f.Now++;
        Check(f.Try(f.Op("result")) == null && !f.State.IsTerminal(f.Operation), "receipt retention boundary");

        f = new Fixture();
        f.Now += 20_000;
        f.Begin();
        f.Now += 7_000;
        Check(!f.State.Approve(f.Operation, f.Binding) && f.State.TerminalPhase(f.Operation) == "expired", "preview reference expiry");

        f = new Fixture();
        f.Run();
        for (int i = 0; i < 11; i++)
        {
            f.Now += 10_000;
            Check(!f.Send(f.Op("progress")).GetProperty("terminal").GetBoolean(), "live lease");
        }
        f.Now += 10_000;
        Check(f.Send(f.Op("progress")).GetProperty("phase").GetString() == "expired", "absolute lifetime");

        f = new Fixture();
        f.Run();
        f.Send(f.Instruct(Other));
        f.Now += 15_000;
        f.State.Expire();
        Check(f.State.ActiveOperation == Guid.Empty && f.State.Take(f.Operation, f.Binding) == null &&
            f.Try(f.Op("resume")) == null, "silent caller cleanup");

        f = new Fixture();
        f.Run();
        f.Now--;
        f.State.Expire();
        Check(f.State.IsTerminal(f.Operation), "clock regression");
    }

    private static void Revocation()
    {
        var f = new Fixture();
        f.Run();
        f.Targets = [f.Targets[0] with { Scope = "desktop" }];
        Check(f.Send(f.Op("result")).GetProperty("phase").GetString() == "revoked" &&
            f.Try(f.Instruct(Other)) == null, "running scope changed");
        f = new Fixture();
        var ticket = f.Ticket();
        f.Begin(f.Start(ticket));
        f.State.Revoke();
        Check(f.State.ActiveOperation == Guid.Empty && f.State.Preview(f.Operation, f.Binding) == null &&
            !f.State.Approve(f.Operation, f.Binding) && f.Try(f.Op("result")) == null && f.Try(new { action = "targets" }) == null,
            "retired listener");
        var next = new WorkspaceDelegation(() => f.Now);
        Check(next.Execute(f.Caller, JsonSerializer.SerializeToElement(f.Start(ticket)), f.Targets) == null &&
            next.Execute(f.Caller, JsonSerializer.SerializeToElement(f.Op("result")), f.Targets) == null,
            "listener replacement must not inherit grants");
    }

    private static void ControlApproval()
    {
        Check(WorkspaceDelegation.Strategies(false).SequenceEqual(["auto"]) &&
            WorkspaceDelegation.Strategies(true).SequenceEqual(["auto", "absolute", "relative"]), "declared strategies");
        foreach (var input in new[] { false, true })
        foreach (var control in new[] { false, true })
        {
            Check(WorkspaceDelegation.TryConfirmation("confirm-live-video", input, control, out var readOnly) &&
                readOnly == null, "observation cannot grant input");
            foreach (var mode in new[] { "absolute", "relative" })
            {
                var ok = WorkspaceDelegation.TryConfirmation("confirm-live-" + mode, input, control, out var approved);
                Check(ok == (input && control) && approved == (ok ? mode : null), "both input gates required");
            }
        }
        foreach (var invalid in new string?[] { null, "", "confirm-live-auto", "confirm-live-Absolute", "absolute" })
            Check(!WorkspaceDelegation.TryConfirmation(invalid, true, true, out var denied) && denied == null,
                "unknown approvals fail closed");

        foreach (var scope in new[] { "window", "desktop" })
        foreach (var strategy in WorkspaceDelegation.Strategies(true))
        foreach (var mode in new string?[] { null, "absolute", "relative", "auto" })
        {
            var f = new Fixture(scope);
            var ticket = f.Ticket();
            var start = f.Start(ticket, strategy);
            if (strategy != "auto")
                Check(f.State.Execute(f.Caller, JsonSerializer.SerializeToElement(start), f.Targets) == null,
                    "explicit control not offered without input");
            f.Begin(start);
            Check(!f.State.Running(f.Binding), "pending request cannot write");
            var match = mode == null || mode is "absolute" or "relative" && (strategy == "auto" || strategy == mode);
            Check(f.State.Approve(f.Operation, f.Binding, mode) == match, "approval respects requested strategy");
            if (!match) Check(!f.State.Running(f.Binding) && f.State.Approve(f.Operation, f.Binding),
                "mismatched control keeps observation available");
        }
    }

    private static void WriterLease()
    {
        var f = new Fixture();
        f.Run();
        var state = f.State;
        Check(state.Running(f.Binding) && !state.Running(Other) && !state.Running(Guid.Empty), "writer binding");
        f.Now += 14_999;
        Check(state.Running(f.Binding), "writer before timeout");
        f.Now++;
        Check(!state.Running(f.Binding) && state.ActivePhase == "running" && state.ActiveOperation == f.Operation,
            "writer neither renews nor expires the caller");
        state.Expire();
        Check(state.TerminalPhase(f.Operation) == "expired", "host expires after read-only callback");

        f = new Fixture("desktop");
        f.Run();
        f.Send(f.Op("pause"));
        Check(!f.State.Running(f.Binding), "paused writer");
        f.Send(f.Op("resume"));
        Check(f.State.Running(f.Binding), "resumed writer");
        for (var i = 1; i < 12; i++)
        {
            f.Now += 10_000;
            f.Send(f.Op("progress"));
            Check(f.State.Running(f.Binding), "current caller heartbeat");
        }
        f.Now += 10_000;
        Check(!f.State.Running(f.Binding) && f.State.ActivePhase == "running", "hard deadline despite heartbeat");

        f = new Fixture();
        f.Run();
        f.Send(f.Op("stop"));
        f.Targets = [f.Targets[0] with { Binding = Other }];
        f.Send(f.Start(f.Ticket(), key: Guid.NewGuid()));
        Check(f.State.Approve(f.State.ActiveOperation, Other) && f.State.Running(Other) && !f.State.Running(f.Binding),
            "old writer cannot follow replacement");
        f.State.Revoke();
        Check(!f.State.Running(Other), "revoked writer");
    }

    private static void VideoLifetime()
    {
        var f = new Fixture();
        f.Run();
        Check(f.State.RemainingMilliseconds(f.Binding) == 120_000 && f.State.RemainingMilliseconds(Other) == 0,
            "only the original review gets the full initial budget");
        f.Now += 14_999;
        Check(f.State.RemainingMilliseconds(f.Binding) == 105_001, "heartbeat does not cap stream duration");
        f.Now++;
        Check(f.State.RemainingMilliseconds(f.Binding) == 0 && f.State.ActivePhase == "running",
            "expired heartbeat denies opening without mutating the run");

        f = new Fixture("desktop");
        f.Begin();
        f.Now += 10_000;
        Check(f.State.RemainingMilliseconds(f.Binding) == 0, "pending approval denies opening");
        Check(f.State.Approve(f.Operation, f.Binding) && f.State.RemainingMilliseconds(f.Binding) == 110_000,
            "approval time consumes the original budget");
        f.Send(f.Op("pause"));
        Check(f.State.RemainingMilliseconds(f.Binding) == 0, "paused delegation denies opening");
        f.Send(f.Op("resume"));
        for (var i = 0; i < 10; i++)
        {
            f.Now += 10_000;
            f.Send(f.Op("progress"));
        }
        f.Now += 9_999;
        Check(f.State.RemainingMilliseconds(f.Binding) == 1, "last millisecond of original budget");
        f.Now++;
        Check(f.State.RemainingMilliseconds(f.Binding) == 0 && f.State.ActivePhase == "running",
            "no stream at exactly 120 seconds even with recent heartbeat");
        f.Now++;
        Check(f.State.RemainingMilliseconds(f.Binding) == 0, "no negative duration after expiry");
    }

    private static void ConcurrentWriter()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int intercept = 0;
        var f = new Fixture(clock: () =>
        {
            if (Interlocked.Exchange(ref intercept, 0) == 1)
            {
                entered.Set();
                if (!release.Wait(3000)) throw new TimeoutException("writer release");
            }
            return 100;
        });
        f.Run();
        // Suspend the writer after it reads the original run. The host can revoke it
        // and approve another request without waiting for the callback to return.
        Interlocked.Exchange(ref intercept, 1);
        var writer = Task.Run(() => f.State.Running(f.Binding));
        try
        {
            Check(entered.Wait(3000), "writer reached authorization check");
            f.Send(f.Op("stop"));
            f.Begin(f.Start(f.Ticket(), key: Guid.NewGuid()));
            Check(f.State.Approve(f.Operation, f.Binding) && f.State.Running(f.Binding), "replacement can run");
        }
        finally { release.Set(); }
        Check(!writer.GetAwaiter().GetResult(), "in-flight writer cannot inherit approval on the same viewer");
    }

    public static void Main()
    {
        Arguments();
        Tickets();
        Ownership();
        Instructions();
        Interruption();
        Deadlines();
        Revocation();
        ControlApproval();
        WriterLease();
        VideoLifetime();
        ConcurrentWriter();
        Console.WriteLine($"PASS WorkspaceDelegation {_checks} assertions");
    }
}
