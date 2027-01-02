using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Host;
using Yomori.Models;
using Yomori.Services;

int checks = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    checks++;
}

// A fresh, isolated workspace, no listener, executable, desktop, agent or device.
var id = Guid.NewGuid();
var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "Yomori", "HostWorkspaces", id.ToString("N"));
if (Directory.Exists(root)) throw new IOException("Test workspace already exists.");
var workspace = new Workspace(id);
HostState? host = null;
try
{
    Check(string.Equals(root, workspace.Root, StringComparison.OrdinalIgnoreCase), "unexpected workspace");
    var clock = new TestClock();
    var config = new WorkspaceConfiguration(workspace, null);
    var channel = config.SaveChannelTarget(null, "Fixture", new("192.0.2.12", "fixture"));
    var store = new CalendarStore(Path.Combine(root, "daily_orchestration.v2.json"));
    CalendarEntry TaskItem(string task, bool enabled = true) => new() { TaskId = task, Enabled = enabled, WaitSeconds = 0 };
    var slot = new CalendarSlot
    {
        Id = "slot",
        Queues = [
            new() { ChannelId = channel, Entries = [TaskItem("a"), TaskItem("b", false), TaskItem("c"),
                new() { WaitSeconds = 17 }, TaskItem("a"), TaskItem("archived"), TaskItem("missing")] },
            new() { ChannelId = "", Entries = [TaskItem("b"), TaskItem("a"), TaskItem("a")] }
        ]
    };
    var other = slot.Copy();
    other.Id = "other";
    other.Queues[0].Entries = [TaskItem("a", false), new() { WaitSeconds = 12, WaitTiming = "before_connect" }, TaskItem("b")];
    var doc = new CalendarDocument
    {
        Library = new[] { "a", "b", "c", "archived", "unscheduled" }.Select(key => new TaskDefinition
        {
            Id = key, Archived = key == "archived", Version = 3,
            Task = new() { Name = key, Enabled = true, TimeoutMinutes = 0, CloseGameOnScriptExit = false }
        }).ToList(),
        Daily = [slot, other], Week = { [1] = [slot.Copy()] }
    };
    Check(store.Save(doc, 0), "calendar seed failed");
    host = new HostState(workspace, false, clock, null, false, false);
    using var revoke = new CancellationTokenSource();
    Task<Reply> Send(Command command, bool readOnly = false) => host.DispatchAsync(
        new(Guid.NewGuid(), host.Epoch, command), Environment.ProcessId, default, readOnly);
    async Task<Snapshot> Read() => (await Send(new("snapshot"))).Snapshot ?? throw new InvalidOperationException("snapshot");
    var basis = await Read();
    Check(basis.TodayScope == "daily" && basis.Revision == 1 && basis.LastEdit == null, "initial revision and scope");
    var access = new WebArrangementGrant(id, Guid.NewGuid(), host.Epoch, Guid.NewGuid(), clock.Now.AddDays(3),
        revoke.Token, basis.Profile!.Version, "daily", "slot", channel, ["a", "b", "c"], true, true, true,
        Recheck: () => !revoke.IsCancellationRequested);
    var second = access with { DeviceId = Guid.NewGuid(), GrantId = Guid.NewGuid() };
    var local = access with { Channel = "" };
    QueueInfo Queue(string key) => basis.Today.Single(s => s.Id == "slot").Queues!.Single(q => q.Channel == key);
    Command Edit(string task, int index, int? to = null, bool? enabled = null, string? queue = null) =>
        new(to.HasValue ? "move-entry" : "toggle-entry", Guid.NewGuid(), basis.Revision, "slot", task, Enabled: enabled,
            Channel: queue ?? channel, FromChannel: queue ?? channel, Index: index, Destination: to,
            Scope: basis.TodayScope, ExpectedDay: basis.TodayKey, Version: basis.Profile!.Version);
    Command Undo(Guid? target = null, string? queue = null) => new("undo", Guid.NewGuid(), basis.Revision,
        (target ?? basis.LastEdit)?.ToString("N"), Channel: queue ?? channel, Scope: basis.TodayScope,
        ExpectedDay: basis.TodayKey, Version: basis.Profile!.Version);
    Task<Reply> Web(Command command, WebArrangementGrant? grant) => host.ApplyWebArrangementAsync(
        new(Guid.NewGuid(), host.Epoch, command), grant);
    async Task Reject(Command command, WebArrangementGrant? grant, string name, string code = "denied")
    {
        var result = await Web(command, grant);
        Check(result.Error?.Code == code && result.Position == basis.Position && result.ObjectId == null,
            $"{name} - unexpected outcome {result.Error?.Code ?? "success"}");
    }
    async Task Accept(Command command, WebArrangementGrant grant)
    {
        var result = await Web(command, grant);
        Check(result.Error == null && result.Revision == basis.Revision + 1, $"{command.Method} - {result.Error?.Code}");
        var changes = await Send(new("changes", After: basis.Position));
        basis = await Read();
        Check(basis.Position == result.Position && basis.Revision == result.Revision &&
            changes.Changes is [var change] && change.Kind == command.Method &&
            (command.Method == "undo" || basis.LastEdit == command.Operation), "desktop changes and undo head");
    }

    var move = Edit("a", 0, 2);
    var toggle = Edit("a", 0, enabled: false);
    foreach (var command in new[] { move, toggle, Undo(Guid.NewGuid()) })
        Check((await Send(command, true)).Error is { Code: "denied", Stage: "web" }, "readonly role allowed edit");
    await Reject(move, null, "missing grant");
    await Reject(move, access with { Workspace = Guid.NewGuid() }, "workspace");
    await Reject(move, access with { Epoch = Guid.NewGuid() }, "epoch");
    await Reject(move, access with { DeviceId = Guid.Empty }, "device");
    await Reject(move, access with { GrantId = Guid.Empty }, "grant identity");
    await Reject(move, access with { ExpiresAt = clock.Now }, "expired at boundary");
    await Reject(move, access with { Revoked = default }, "no revocation");
    await Reject(move, access with { Revoked = new(true) }, "revoked");
    await Reject(move, access with { ProfileVersion = "old" }, "stale profile grant");
    await Reject(move, access with { Move = false }, "move permission");
    await Reject(toggle, access with { Toggle = false }, "toggle permission");
    await Reject(move, access with { TaskIds = [] }, "empty task list");
    await Reject(move, access with { TaskIds = ["a", "b", "c", "A"] }, "ambiguous task list");
    await Reject(move, access with { TaskIds = ["a", "b", "c", ""] }, "wait in task list");
    await Reject(move, access with { TaskIds = ["a", "b", "c", "*"] }, "invalid task list");
    await Reject(toggle with { Enabled = true, Target = "other" }, access with { Slot = "other" },
        "enable task ahead of before-connect wait");
    await Reject(move, access with { TaskIds = ["a", "c"] }, "intermediate task hidden");
    await Reject(move, access with { TaskIds = ["b", "c"] }, "source hidden");
    await Reject(toggle, access with { Recheck = () => false }, "revoked before write");
    await Reject(move, access with { Recheck = null }, "move without live check");
    await Reject(toggle, access with { Recheck = null }, "toggle without live check");
    await Reject(toggle, access with { Recheck = () => throw new InvalidOperationException() }, "grant lookup failed");
    using var late = new CancellationTokenSource();
    await Reject(toggle, access with { Revoked = late.Token, Recheck = () => { late.Cancel(); return true; } },
        "revoked during final check");
    await Reject(move with { Revision = 0 }, access, "stale revision", "revision");
    await Reject(move with { Version = "old" }, access, "profile mismatch", "revision");
    await Reject(move with { ExpectedDay = null }, access, "day missing", "revision");
    await Reject(move with { Scope = "week-1" }, access with { Scope = "week-1" }, "inactive rule", "revision");
    foreach (var invalid in new[]
    {
        move with { Target = "other" }, move with { Scope = "week-1" }, move with { Channel = "" },
        move with { FromChannel = "" }, move with { FromChannel = null }, move with { Channel = null },
        move with { Destination = 0 }, move with { Destination = -1 }, move with { Destination = 7 },
        move with { Destination = null }, move with { Destination = 4 }, move with { Index = -1 },
        move with { Name = "b" }, move with { Name = "unscheduled" }, move with { Method = "append-entry" },
        move with { Enabled = true }, move with { Operation = Guid.Empty }, move with { Executable = "fixture" },
        toggle with { Enabled = true }, toggle with { Enabled = null }, toggle with { Method = "toggle-queue" },
        toggle with { Method = "save-task" }, toggle with { Destination = 1 }, Edit("", 3, enabled: false),
        Edit("archived", 5, enabled: false), Edit("missing", 6, enabled: false)
    }) await Reject(invalid, access with { TaskIds = ["a", "b", "c", "unscheduled", "archived", "missing"] }, "invalid edit");
    await Reject(Edit("a", 1, 2, queue: ""), local, "equal entries");
    await Reject(Edit("b", 0, enabled: false, queue: "") with { Channel = null }, local, "null is not local");
    Check((await Read()).Revision == 1 && !Directory.EnumerateFiles(workspace.Operations).Any(), "invalid request journaled");

    await Accept(move, access);
    Check(Queue(channel).Tasks.SequenceEqual(["b", "c", "a", "", "a", "archived", "missing"]) &&
        Queue(channel).EnabledEntries is [false, true, true, true, true, true, true] && Queue(channel).Waits![3] == 17 &&
        Queue("").Tasks.SequenceEqual(["b", "a", "a"]), "move changed other entries or channels");
    await Reject(toggle, access, "concurrent stale draft", "revision");
    await Reject(Undo(), second, "another device");
    await Reject(Undo(), access with { Recheck = null }, "undo without live check");
    await Reject(Undo(), access with { Recheck = () => false }, "revoked before undo");
    Check((await Read()).LastEdit == move.Operation && Directory.EnumerateFiles(workspace.Operations).Count() == 1,
        "denied undo must not consume the original edit or journal a new operation");
    await Reject(Undo(), access with { GrantId = Guid.NewGuid() }, "fresh grant of same device");
    await Reject(Undo(), access with { Move = false }, "lost original right");
    await Reject(Undo(), access with { Undo = false }, "no undo right");
    await Reject(Undo(), access with { TaskIds = ["a", "c"] }, "lost intermediate task");
    await Reject(Undo(), access with { Slot = "other" }, "wrong slot");
    await Reject(Undo(queue: ""), local, "wrong queue");
    await Reject(Undo() with { Enabled = false }, access, "undo extra field");
    await Reject(Undo() with { Operation = move.Operation }, access, "operation reuse", "conflict");
    await Accept(Edit("a", 4, enabled: false), second);
    Check(Queue(channel).EnabledEntries is [false, true, true, true, false, true, true] &&
        basis.Tasks.Single(t => t.Id == "a") is { Enabled: true, Version: 3 }, "toggle changed library or other occurrence");
    await Reject(Undo(move.Operation), access, "skip foreign head");
    await Reject(Undo(), second with { Toggle = false }, "lost toggle permission");
    await Accept(Undo(), second);
    Check(basis.LastEdit == move.Operation, "previous owner not restored");
    await Accept(Undo(), access);
    Check(basis.LastEdit == null && Queue(channel).Tasks.SequenceEqual(["a", "b", "c", "", "a", "archived", "missing"]) &&
        Queue(channel).EnabledEntries is [true, false, true, true, true, true, true], "undo original order");

    await Accept(Edit("b", 0, 2, queue: ""), local);
    var desktop = Edit("a", 0, 1) with { Channel = "", Destination = 0 };
    Check((await Send(desktop)).Error == null, "desktop cross-channel move");
    basis = await Read();
    await Reject(Undo(), access, "desktop undo ownership");
    await Reject(desktop with { Revision = basis.Revision, Channel = channel }, access, "desktop operation collision", "conflict");
    Check((await Send(Undo())).Error == null, "desktop undo failed");
    basis = await Read();
    Check(Queue("").Tasks.SequenceEqual(["a", "a", "b"]) && Queue(channel).Tasks[0] == "a", "desktop original channels");
    await Accept(Undo(queue: ""), local);
    Check(Queue("").Tasks.SequenceEqual(["b", "a", "a"]), "local order");

    var history = new List<Guid>();
    for (int i = 0; i < 21; ++i)
    {
        var change = Edit("a", 0, enabled: i % 2 != 0);
        await Accept(change, access);
        history.Add(change.Operation);
    }
    for (int i = 20; i >= 1; --i)
    {
        Check(basis.LastEdit == history[i], "undo order");
        await Accept(Undo(), access);
        Check(Queue(channel).EnabledEntries![0] == (i % 2 == 0), "undo state");
    }
    Check(basis.LastEdit == null && !Queue(channel).EnabledEntries![0], "oldest of 21 must be evicted");
    await Reject(Undo(history[0]), access, "21st undo");

    // A desktop edit can hide the fact that the desktop just popped two Web steps.
    // The two replacements still fit; do not drop the original bottom step early.
    for (int i = 0; i < 20; ++i) await Accept(Edit("a", 0, enabled: i % 2 == 0), access);
    async Task Desktop(Command command)
    {
        Check((await Send(command)).Error == null, "desktop history branch");
        basis = await Read();
    }
    await Desktop(Undo());
    await Desktop(Undo());
    await Desktop(Edit("a", 0, 1));
    await Accept(Edit("c", 2, enabled: false), access);
    await Accept(Undo(), access);
    await Desktop(Undo());
    for (int i = 0; i < 18; ++i) await Accept(Undo(), access);
    Check(basis.LastEdit == null && !Queue(channel).EnabledEntries![0], "desktop branch lost reachable history");

    var draft1 = Edit("a", 0, enabled: true);
    var draft2 = draft1 with { Operation = Guid.NewGuid() };
    var race = await Task.WhenAll(Task.Run(() => Web(draft1, access)), Task.Run(() => Web(draft2, second)));
    Check(race.Count(r => r.Error == null) == 1 && race.Count(r => r.Error?.Code == "revision") == 1,
        "two requests on one revision must have a single winner");
    var winner = race[0].Error == null ? access : second;
    basis = await Read();
    await Reject(Undo(), winner == access ? second : access, "race loser owns no edit");
    await Accept(Undo(), winner);
    await Accept(Edit("a", 0, enabled: true), access);
    revoke.Cancel();
    await Reject(Undo(), access, "revocation");
    using var fresh = new CancellationTokenSource();
    var renewed = access with { Revoked = fresh.Token, Recheck = () => !fresh.IsCancellationRequested };
    await Reject(Undo(), renewed, "original authorization was revoked");
    await Reject(Edit("a", 0, 2), access, "edit after revocation");
    var beforeMidnight = Edit("a", 0, 2);
    clock.Now = clock.Now.AddDays(1);
    await Reject(beforeMidnight, renewed, "day changed", "revision");
    basis = await Read();
    Check(basis.TodayScope == "week-1", "weekday rule");
    var weekly = renewed with { GrantId = Guid.NewGuid(), Scope = "week-1" };
    await Reject(Undo(), weekly, "different effective scope");
    await Accept(Edit("c", 2, 0), weekly);
    Check(Queue(channel).Tasks[0] == "c" && store.Read().Daily[0].Queues[0].Entries[0].TaskId == "a", "rule isolation");
    await Accept(Undo(), weekly);
    Check(Queue(channel).Tasks[0] == "a", "weekly undo");
    await Accept(Edit("a", 0, 2), weekly);
    var oldEpoch = host.Epoch;
    var oldUndo = Undo();
    host.Dispose();
    host = new HostState(workspace, false, clock, null, false, false);
    basis = await Read();
    Check(host.Epoch != oldEpoch && basis.LastEdit?.ToString("N") == oldUndo.Target, "persistent desktop stack");
    Check((await host.ApplyWebArrangementAsync(new(Guid.NewGuid(), oldEpoch, oldUndo), weekly)).Error?.Code == "resync",
        "old epoch");
    await Reject(oldUndo, weekly with { Epoch = host.Epoch }, "restart must not reconstruct Web ownership");
    await Desktop(Undo());
    Check(Queue(channel).Tasks[0] == "a", "restart preserves desktop undo");
    Console.WriteLine($"WebArrangementChecks PASS ({checks} checks)");
}
finally
{
    host?.Dispose();
    workspace.Dispose();
    if (string.Equals(workspace.Root, root, StringComparison.OrdinalIgnoreCase)) Directory.Delete(root, recursive: true);
}

file sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 1, 5, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}
