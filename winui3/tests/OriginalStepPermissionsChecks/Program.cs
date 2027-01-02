using Yomori.Contracts;
using Yomori.ViewModels;
using static Yomori.ViewModels.StepPermissionResult;

// Exercise the production decision path. No WinUI, transport, files, agents or programs are started.
internal static class Program
{
    private const string Sample = "--sample-option";
    private static readonly Fault Refused = new("denied", "review", "", "");
    private static int _checks;

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        ++_checks;
    }

    private sealed class Case
    {
        public readonly List<Command> Calls = [];
        public readonly List<StepPreview> Dialogs = [];
        public Snapshot Basis;
        public Snapshot? Current;
        public StepChoice Choice;
        public ArgumentView Offer;
        public string Arguments = Sample;
        public bool Accept = true, Override;
        public Action? OnConfirm;
        public Func<Reply, Reply>? Read, Write;
        public long Now;

        public Case(string? kind = null, bool remote = false, bool approved = false)
        {
            var channel = remote ? "second" : "";
            var replay = kind is "annotated" or "template" or "uia";
            ChildInfo[] children = kind == null ? [] : [new("child", "step", true, replay ? "gui_click" : "script", 5,
                replay ? "sample.json" : "child.exe", replay ? kind : null)];
            var task = new TaskInfo("task", "parent", true, 9, "parent.exe", children);
            var policy = new WorkspacePolicy("off", false, false, false, "off", 10, DateTimeOffset.UnixEpoch, 0, 0,
                true, false, Replay: true, AgentReplay: true);
            Basis = new(new(Guid.NewGuid(), 12), 8, false, new(0, false), [task], [], null, null, 0, false, null,
                CanRunLocal: true, Agents: [new("second", true, "ready", CleanupGeneration: "one")],
                Profile: new("config", "system", true, false, true, [new("second", "B", true, "")], Policy: policy));
            Current = Basis;
            Choice = new(new(channel, "selected", [new("daily", 1, null, 2, true), new("w1", 2, "10:00", 1, true)]),
                new(kind == null ? null : "child", "step"));
            Offer = replay ? new("parent.exe", (remote ? "second · B" : "本机") + " · sample.json · 2 步 · 0123456789ab", approved, Guid.NewGuid()) :
                new(kind == null ? "parent.exe" : "child.exe", Sample, approved);
        }

        private Task<Reply> Exchange(Command command)
        {
            Calls.Add(command);
            var reply = new Reply(Guid.NewGuid(), Basis.Position, Arguments: Offer);
            if (Calls.Count == 1) return Task.FromResult(Read?.Invoke(reply) ?? reply);
            reply = reply with { Arguments = command is { Method: "grant-replay", Enabled: false }
                ? new("", "", false) : Offer with { Approved = !Offer.Approved, Confirmation = null } };
            return Task.FromResult(Write?.Invoke(reply) ?? reply);
        }

        public async Task Expect(string name, StepPermissionResult expected, int calls, int prompts)
        {
            var result = await StepPermissionFlow.ReviewAsync(Basis, Basis.Tasks.Single(), Choice, Arguments, Override,
                () => Current, Exchange, preview =>
                {
                    Dialogs.Add(preview);
                    OnConfirm?.Invoke();
                    return Task.FromResult(Accept);
                }, () => Now);
            Check(result == expected && Calls.Count == calls && Dialogs.Count == prompts, name);
            Check(Dialogs.All(d => !d.ToString().Contains(Sample, StringComparison.Ordinal)), name + " preview redaction");
            Check(Calls.All(c => c.Operation == Guid.Empty && c.Channel == Choice.Queue.Channel && c.Child == Choice.Step.Child &&
                c.Revision == 8 && c.Version == "config" && c.Target == "task"), name + " scope");
        }
    }

    private static async Task Main()
    {
        foreach (var kind in new string?[] { null, "script", "annotated", "template", "uia" })
        foreach (var remote in new[] { false, true })
        foreach (var revoke in new[] { false, true })
        {
            var test = new Case(kind, remote, revoke);
            await test.Expect("one explicit decision", revoke ? Revoked : Granted, 2, 1);
            var preview = test.Calls[0];
            var change = test.Calls[1];
            var replay = kind is not (null or "script");
            Check(preview.Method == (replay ? "preview-replay" : "read-arguments") && preview.Enabled == null &&
                preview.Name == null && preview.Executable == null && preview.Instance == Guid.Empty, "preview cannot grant");
            Check(change.Enabled == !revoke && test.Dialogs.Single().Approved == revoke, "direction");
            Check(replay ? change.Method == "grant-replay" && change.Instance == test.Offer.Confirmation &&
                change.Name == null && change.Executable == null && test.Dialogs.Single().ReplaySummary == test.Offer.Text :
                change.Method == "grant-arguments" && change.Name == Sample && change.Executable == test.Offer.Program &&
                change.Instance == Guid.Empty && test.Dialogs.Single().ReplaySummary == null, "exact payload");
        }
        var bound = new Case(remote: true) { Override = true };
        bound.Offer = bound.Offer with { Program = "bound.exe" };
        await bound.Expect("channel program override", Granted, 2, 1);
        Check(bound.Calls[1].Executable == "bound.exe", "program on selected queue");
        foreach (var kind in new[] { "script", "template" })
        {
            await new Case(kind) { Accept = false }.Expect("cancel preview", Cancelled, 1, 1);
            await new Case(kind) { Read = r => r with { Error = Refused } }.Expect("denied preview", Denied, 1, 0);
            await new Case(kind) { Read = r => r with { Arguments = null } }.Expect("missing preview", Denied, 1, 0);
            await new Case(kind) { Write = r => r with { Error = Refused } }.Expect("denied grant", Denied, 2, 1);
            await new Case(kind) { Write = r => r with { Arguments = null } }.Expect("missing receipt", Unknown, 2, 1);
            await new Case(kind) { Write = r => r with { Arguments = r.Arguments! with { Approved = false } } }
                .Expect("contradictory receipt", Unknown, 2, 1);
            await new Case(kind) { Write = r => r with { Error = Refused with { MayHaveApplied = true } } }
                .Expect("uncertain grant", Unknown, 2, 1);
            await new Case(kind) { Write = _ => throw new IOException(Sample) }.Expect("lost receipt", Unknown, 2, 1);
            var left = new Case(kind);
            left.OnConfirm = () => left.Current = null;
            await left.Expect("left page or changed connection", Stale, 1, 1);
            var late = new Case(kind);
            late.Read = reply => { late.Current = null; return reply; };
            await late.Expect("late preview", Stale, 1, 0);
            var changed = new Case(kind);
            changed.Write = reply => { changed.Current = null; return reply; };
            await changed.Expect("late receipt", Unknown, 2, 1);
        }
        foreach (var change in new Func<Snapshot, Snapshot>[]
        {
            s => s with { Position = new(Guid.NewGuid(), 12) },
            s => s with { Revision = 9 },
            s => s with { Profile = s.Profile! with { Version = "new" } },
            s => s with { Maintenance = true },
            s => s with { Unresolved = Guid.NewGuid() },
            s => s with { Tasks = [] },
            s => s with { Tasks = [s.Tasks[0] with { Version = 10 }] },
            s => s with { Tasks = [s.Tasks[0] with { Executable = "changed.exe" }] },
            s => s with { Tasks = [s.Tasks[0] with { Children = [s.Tasks[0].Children![0] with { Id = "other" }] }] },
            s => s with { Profile = s.Profile! with { Channels = [] } },
            s => s with { Agents = [s.Agents![0] with { CleanupGeneration = "new" }] }
        })
        {
            var stale = new Case("uia", remote: true);
            stale.OnConfirm = () => stale.Current = change(stale.Basis);
            await stale.Expect("stale confirmation", Stale, 1, 1);
        }
        var expired = new Case("annotated");
        expired.OnConfirm = () => expired.Now = 60_000;
        await expired.Expect("expired replay", Stale, 1, 1);
        var wrong = new Case("script");
        wrong.Choice = wrong.Choice with { Step = new("unknown", "other") };
        await wrong.Expect("wrong child", Stale, 0, 0);
        var unused = new Case();
        unused.Choice = unused.Choice with { Queue = new("", "local", []) };
        await unused.Expect("no saved references", Stale, 0, 0);
        var noPermission = new Case();
        noPermission.Basis = noPermission.Basis with { CanRunLocal = false };
        noPermission.Current = noPermission.Basis;
        await noPermission.Expect("read does not grant execution", Denied, 1, 0);
        var revocable = new Case(approved: true);
        revocable.Basis = revocable.Basis with { CanRunLocal = false };
        revocable.Current = revocable.Basis;
        await revocable.Expect("argument revocation does not need execution", Revoked, 2, 1);
        var wrongEpoch = new Case { Read = r => r with { Position = new(Guid.NewGuid(), 1) } };
        await wrongEpoch.Expect("preview on other connection", Stale, 1, 0);
        var otherFile = new Case("uia");
        otherFile.Offer = otherFile.Offer with { Text = "本机 · other.json · 2 步 · 0123456789ab" };
        await otherFile.Expect("another replay profile", Stale, 1, 0);
        var otherChild = new Case("script");
        otherChild.Offer = otherChild.Offer with { Program = "parent.exe" };
        await otherChild.Expect("parent cannot replace child program", Stale, 1, 0);
        var disabled = new Case("uia");
        disabled.Basis.Tasks[0].Children![0] = disabled.Basis.Tasks[0].Children![0] with { Enabled = false };
        await disabled.Expect("disabled replay", Stale, 0, 0);
        var blocked = new Case("template", remote: true);
        var channels = blocked.Basis.Profile!.Channels;
        channels[0] = channels[0] with { InputLocked = true };
        await blocked.Expect("locked channel", Denied, 0, 0);
        var blank = new Case { Arguments = "", Offer = new("parent.exe", "", false) };
        await blank.Expect("empty arguments", NoArguments, 1, 0);
        await new Case { Arguments = "changed" }.Expect("different saved arguments", Stale, 1, 0);
        await new Case { Offer = new("other.exe", Sample, false) }.Expect("wrong program", Stale, 1, 0);
        foreach (var ticket in new Guid?[] { null, Guid.Empty })
        {
            var missing = new Case("template");
            missing.Offer = missing.Offer with { Confirmation = ticket };
            await missing.Expect("missing replay ticket", Stale, 1, 0);
        }
        var malformed = new Case("uia");
        malformed.Offer = malformed.Offer with { Text = Sample };
        await malformed.Expect("malformed replay summary", Stale, 1, 0);
        Console.WriteLine($"Step permission assertions passed: {_checks}");
    }
}
