using System.Text.Json;
using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

// Intended for the disposable Windows Actions runner only. No program is launched.
static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
}
static void Reject(Action action)
{
    try { action(); }
    catch (InvalidOperationException) { return; }
    throw new Exception("Expected rejection");
}
var now = DateTimeOffset.Now;
var day = DateOnly.FromDateTime(now.LocalDateTime);
var key = DailyCalendar.Key(day);
var id = Guid.NewGuid();
var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "Yomori", "HostWorkspaces", id.ToString("N"));
Check(!Directory.Exists(expected), "fixture must be fresh");
try
{
    using var workspace = new Workspace(id);
    Check(workspace.Root == expected, "unexpected workspace");
    var config = new WorkspaceConfiguration(workspace, null);
    var calendar = new LocalCalendar(workspace, false, null, config, _ => false, _ => null);
    var store = new CalendarStore(Path.Combine(expected, "daily_orchestration.v2.json"));
    var doc = store.Read();
    CalendarSlot Slot(string scope) => new() { Id = "shared", Queues = [new() { ChannelId = scope,
        Entries = [new() { TaskId = "fixture" }] }] };
    doc.Library.Add(new() { Id = "fixture", Version = 1, Task = new() { Name = "fixture" } });
    doc.Daily = [Slot("daily")];
    doc.Week[DailyCalendar.Weekday(day)] = [Slot("weekly")];
    doc.Days[key] = [Slot("today")];
    Check(store.Save(doc, doc.Revision), "fixture");
    foreach (var rule in new string?[] { null, "date", "weekly", "daily" })
    {
        var selected = calendar.Preflight("shared", doc.Revision, now, null, key, rule).Single();
        var scope = rule switch { "daily" => CalendarExecutionScope.Daily, "weekly" => CalendarExecutionScope.Weekly,
            _ => CalendarExecutionScope.Date };
        Check(selected.Channel == doc.ResolveForExecution(day, scope).Single().Queues.Single().ChannelId,
            "preflight must follow the precise launch selection");
        Check(selected.Problem != null, "unconfigured channels cannot execute");
    }
    Reject(() => calendar.Preflight("shared", doc.Revision, now, null, key, "other"));
    Reject(() => calendar.Preflight("shared", doc.Revision, now, null, DailyCalendar.Key(day.AddDays(-1)), "weekly"));
    var task = new TaskConfig { Name = "editor fixture", Subtasks = [new() { Id = "step-a", Name = "first" },
        new() { Id = "step-b", Name = "second" }] };
    Command Save() => new("task-edit", Guid.NewGuid(), calendar.Revision, "fixture", Enabled: true,
        Version: config.Version, TaskEdit: new("save", TaskEditorWire.Pack(task)));
    var intent = Save();
    Check(TaskEditorWire.ValidEnvelope(intent), "task envelope");
    Check(!TaskEditorWire.ValidEnvelope(intent with { Method = "manual-input" }) &&
          !TaskEditorWire.ValidEnvelope(intent with { Method = "mirror-credential" }) &&
          !TaskEditorWire.ValidEnvelope(intent with { Scope = "daily" }), "mixed request");
    var journal = TaskEditorWire.Journal(intent);
    Check(journal.TaskEdit == null && journal.Target != intent.Target &&
        journal == TaskEditorWire.Journal(JsonSerializer.Deserialize<Command>(JsonSerializer.Serialize(intent))!), "journal digest");
    Reject(() => calendar.ApplyTaskEdit(intent with { Version = "stale" }, day));
    Check(calendar.ApplyTaskEdit(intent, day) == "fixture", "save");
    Reject(() => calendar.ApplyTaskEdit(intent, day));
    Check(calendar.Read().Library.Single().Task.Subtasks[0].Id == "step-a", "child order");
    for (int i = 0; i < 21; i++)
    {
        task.Subtasks.Reverse();
        task.Name = "adjustment " + i;
        calendar.ApplyTaskEdit(Save(), day);
    }
    for (int i = 0; i < 20; i++)
    {
        var revision = calendar.Revision;
        var head = calendar.LastEdit(revision) ?? throw new Exception("short history");
        calendar.Edit(Guid.NewGuid(), revision, "undo", head.ToString("N"), null, null, null,
            null, "", null, null, null, null, null, null);
        Check(calendar.Read().Library.Single().Task.Name == "adjustment " + (19 - i), "bad undo order");
    }
    Check(calendar.LastEdit(calendar.Revision) == null, "only twenty saved edits");
    var previous = calendar.Read();
    var invalid = new CalendarDocument { Revision = previous.Revision, Daily = [Slot("")] };
    invalid.Daily[0].Queues[0].Entries[0].TaskId = "missing";
    Reject(() => calendar.ApplyTaskEdit(Save() with { Target = null, TaskEdit = new("rules", TaskEditorWire.Pack(invalid)) }, day));
    Check(calendar.Revision == previous.Revision, "invalid input modified state");
    // Alternate edits to a shared definition with edits to two independent queues.
    // The reserved TEST-NET address is only a configured ID. No connection is made.
    var channel = config.SaveChannelTarget(null, "Fixture", new("192.0.2.12", "fixture"));
    var seed = calendar.Read();
    seed.Week.Clear();
    seed.Days.Clear();
    seed.Library.AddRange([new() { Id = "left", Version = 1, Task = new() { Name = "same" } },
        new() { Id = "right", Version = 1, Task = new() { Name = "same" } }]);
    seed.Daily = [new() { Id = "pair", Queues = [
        new() { ChannelId = "", Entries = [new() { WaitSeconds = 9, WaitTiming = "before_connect" },
            new() { TaskId = "fixture" }, new() { TaskId = "left", Enabled = false }] },
        new() { ChannelId = channel, Finish = "disconnect", Entries = [new() { TaskId = "right" }] } ] }];
    Check(store.Save(seed, seed.Revision), "mixed fixture");
    var history = new Stack<(Guid Head, string State, bool Moved)>();
    static string Shape(CalendarDocument value) => JsonSerializer.Serialize(new { value.Daily, value.Week, value.Days,
        value.Bindings, Tasks = value.Library.Select(d => new { d.Id, d.Archived, d.Task }) });
    Command Rules(CalendarDocument value) => new("task-edit", Guid.NewGuid(), value.Revision, Enabled: true,
        Version: config.Version, TaskEdit: new("rules", TaskEditorWire.Pack(new CalendarDocument
        { Revision = value.Revision, Daily = value.Daily, Week = value.Week, Days = value.Days, Bindings = value.Bindings })));
    void Undo(Guid head, string version) => calendar.Edit(Guid.NewGuid(), calendar.Revision, "undo", head.ToString("N"),
        null, null, null, null, "", null, null, null, null, null, null, configVersion: version);
    for (var i = 0; i < 21; i++)
    {
        var current = calendar.Read();
        var shape = Shape(current);
        var move = i % 2 == 0;
        Command command;
        if (move)
        {
            var queues = current.Daily.Single().Queues;
            var from = queues.Single(q => q.Entries.Any(e => e.TaskId == "fixture"));
            var entry = from.Entries.Single(e => e.TaskId == "fixture");
            from.Entries.Remove(entry);
            queues.Single(q => q != from).Entries.Add(entry);
            command = Rules(current);
        }
        else
        {
            var changed = current.Library.Single(t => t.Id == "fixture").Task;
            changed.Subtasks.Reverse();
            changed.Subtasks[0].DelaySeconds = i;
            command = Save() with { TaskEdit = new("save", TaskEditorWire.Pack(changed)) };
        }
        calendar.ApplyTaskEdit(command, day);
        Check(calendar.LastEdit(calendar.Revision) == command.Operation, "wrong mixed head");
        history.Push((command.Operation, shape, move));
    }
    var after = calendar.Read();
    var unchangedTask = after.Library.Single(t => t.Id == "fixture").Task;
    Reject(() => calendar.ApplyTaskEdit(Rules(after), day));
    Reject(() => calendar.ApplyTaskEdit(Save() with { TaskEdit = new("save", TaskEditorWire.Pack(unchangedTask)) }, day));
    Reject(() => Undo(history.Peek().Head, "stale"));
    Reject(() => Undo(Guid.NewGuid(), config.Version));
    Check(calendar.Revision == after.Revision && calendar.LastEdit(after.Revision) == history.Peek().Head,
        "no-op or refused undo consumed history");
    Check(store.TryClaim(new() { Day = key, SlotId = "pair", ChannelId = channel, Token = "mixed-claim",
        ClaimedAt = now, Status = "claimed" }, calendar.Revision), "claim before undo");
    calendar.Edit(Guid.NewGuid(), calendar.Revision, "automatic", null, null, null, null,
        true, "", null, null, null, null, null, null, configVersion: config.Version);
    for (var i = 0; i < 20; i++)
    {
        var step = history.Pop();
        var beforeUndo = calendar.Read();
        var version = beforeUndo.Library.Single(d => d.Id == "fixture").Version;
        Check(calendar.LastEdit(beforeUndo.Revision) == step.Head, "stale head or missing undo");
        Undo(step.Head, config.Version);
        var restored = calendar.Read();
        Check(Shape(restored) == step.State && restored.Revision == beforeUndo.Revision + 1,
            "mixed undo lost a channel, entry, child identity or position");
        Check(restored.CalendarMode && restored.Runs.Single().Token == "mixed-claim",
            "automatic or claim overwritten by undo");
        var restoredVersion = restored.Library.Single(d => d.Id == "fixture").Version;
        Check((step.Moved ? restoredVersion == version : restoredVersion > version) &&
            restored.Library.Where(d => d.Id != "fixture").All(d => d.Version == 1), "unrelated task version changed");
    }
    Check(calendar.LastEdit(calendar.Revision) == null && history.Count == 1, "only twenty mixed edits retained");
    Reject(() => Undo(history.Peek().Head, config.Version));
    Console.WriteLine("Host task editor checks passed.");
}
finally
{
    if (Directory.Exists(expected) && Path.GetFileName(expected) == id.ToString("N")) Directory.Delete(expected, true);
}
