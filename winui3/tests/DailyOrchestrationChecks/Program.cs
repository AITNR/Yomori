using Yomori.Models;
using Yomori.Services;

var assertions = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    assertions++;
    Console.WriteLine($"PASS {name}");
}

static DailyChannelChoice Channel(string id, params string[] scripts) => new()
{
    ChannelId = id, Enabled = true, TaskIds = scripts.ToList(),
};

static DailySchedule Plan(params DailyChannelChoice[] channels) => new() { Channels = channels.ToList() };

var monday = new DateOnly(2026, 12, 28);
var sunday = monday.AddDays(-1);
var after = monday.AddDays(7);
var localDate = TimeZoneInfo.CreateCustomTimeZone("fixture UTC+08", TimeSpan.FromHours(8), "+8", "+8");
var instant = new DateTimeOffset(2026, 12, 27, 16, 0, 0, TimeSpan.Zero);
Check(DailyCalendar.Weekday(sunday) == 6 && DailyCalendar.Weekday(monday) == 0, "Sunday-to-Monday template boundary");
Check(DailyCalendar.Key(after) == "2027-01-04" && DailyCalendar.Weekday(after) == 0, "same weekday after crossing year");
Check(DailyCalendar.Today(instant, localDate) == monday && DailyCalendar.Today(instant, TimeZoneInfo.Utc) == sunday,
    "occurrence uses configured system-local date at midnight");

var directory = Path.Combine(Path.GetTempPath(), "yomori-daily-check-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
try
{
    var path = Path.Combine(directory, "daily_orchestration.json");
    var store = new DailyPlanStore(path);
    var original = store.Read();
    var mon = Plan(Channel("", "B", "A", "b"), Channel("remote", "R"));
    Check(original.Week.All(d => d.Channels.Count == 0), "fresh store defaults empty");
    Check(store.SaveWeekday(0, mon, original.Revision), "persist Monday independently");
    var update = store.Read();
    Check(update.Resolve(monday).Find("")!.TaskIds.SequenceEqual(new[] { "B", "A" }), "ordered IDs and deduplication");
    var detached = update.Resolve(monday);
    detached.Find("")!.TaskIds.Reverse();
    Check(update.Week[0].Find("")!.TaskIds[0] == "B", "resolving returns a detached draft");
    Check(update.Resolve(sunday).Channels.Count == 0 && update.Resolve(after).Find("remote") is not null, "Monday repeats across weeks only");
    Check(store.SaveWeekday(6, update.Week[0].Copy(), update.Revision), "copy Monday to Sunday");
    var reopened = new DailyPlanStore(path);
    var readback = reopened.Read();
    Check(readback.Resolve(monday.AddDays(6)).Find("remote") is not null, "Sunday copy persisted after reopen");
    Check(!reopened.SaveDay(sunday, mon, readback.Revision, monday), "historical dates are read-only");
    Check(!reopened.RestoreDay(sunday, readback.Revision, monday), "cannot restore a historical date");
    Check(!reopened.SaveWeekday(0, mon, original.Revision), "stale editor cannot overwrite newer revision");
    Check(reopened.SaveDay(monday, Plan(Channel("", "only")), readback.Revision, monday), "save date override");
    readback = reopened.Read();
    Check(readback.Source(monday) == "单日安排" && readback.Resolve(monday).Find("")!.TaskIds[0] == "only",
        "date override beats weekday");
    Check(readback.Resolve(after).Find("")!.TaskIds[0] == "B", "date override does not leak to next week");
    Check(reopened.RestoreDay(monday, readback.Revision, monday), "remove override and inherit again");
    readback = reopened.Read();
    Check(readback.Source(monday) == "继承周一模板" && readback.Resolve(monday).Find("")!.TaskIds[0] == "B", "restored live inherited schedule");
    Check(reopened.TryClaim(monday, readback.Revision, new(), instant, localDate) is null, "empty schedules don't take the day");
    Check(reopened.TryClaim(monday, readback.Revision, mon, instant, TimeZoneInfo.Utc) is null, "block claim if date rolled before dispatch");
    Check(reopened.TryClaim(monday, original.Revision, mon, instant, localDate) is null, "no launch on stale confirmation");
    var snapshot = readback.Resolve(monday);
    using var start = new System.Threading.Barrier(2);
    async Task<DailyRunRecord?> Compete() => await Task.Run(() =>
    {
        var competing = new DailyPlanStore(path);
        if (!start.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("race participants did not arrive");
        for (var retry = 0; ; retry++)
        {
            try { return competing.TryClaim(monday, readback.Revision, snapshot, instant, localDate); }
            catch (IOException) when (retry < 10) { Thread.Sleep(10); }
        }
    });
    var outcomes = await Task.WhenAll(Compete(), Compete());
    Check(outcomes.Count(o => o is not null) == 1, "two simultaneous launch attempts produce one persisted claim");
    var claim = outcomes.Single(o => o is not null)!;
    snapshot.Find("")!.TaskIds.Clear();
    reopened.NoteBatch(monday, claim.Token, "fixture-batch");
    Check(reopened.SaveWeekday(0, Plan(Channel("", "future")), readback.Revision), "weekday may change after dispatch");
    var persisted = new DailyPlanStore(path).Read();
    var record = persisted.Runs[DailyCalendar.Key(monday)];
    Check(record.BatchId == "fixture-batch" && record.Snapshot.Find("")!.TaskIds.SequenceEqual(new[] { "B", "A" }),
        "run snapshots remain unchanged by editing and survive restart");
    Check(persisted.Resolve(after).Find("")!.TaskIds[0] == "future", "next week sees new template");
    Check(reopened.TryClaim(monday, persisted.Revision, mon, instant, localDate) is null, "already claimed after process restart");
    Check(reopened.TryClaim(after, persisted.Revision, mon, instant.AddDays(7), localDate) is not null, "next week gets its own occurrence");

    var shared = Plan(Channel("r", "two", "one", "TWO"), Channel("", "local"));
    var before = reopened.Read();
    Check(!before.RepeatsDaily(), "different weekday plans are not a daily template");
    Check(reopened.SaveDay(after, Plan(Channel("", "exception")), before.Revision, monday), "future exception stored");
    Check(!reopened.SaveEveryDay(shared, before.Revision), "stale daily edit rejected");
    var revision = reopened.Read().Revision;
    Check(reopened.SaveEveryDay(shared, revision), "save daily template in one transaction");
    shared.Channels.Clear();
    var daily = reopened.Read();
    Check(daily.Revision == revision + 1 && daily.RepeatsDaily() &&
        daily.Week.All(day => day.Find("r")!.TaskIds.SequenceEqual(new[] { "two", "one" })),
        "all weekdays normalized and written once");
    Check(daily.Resolve(after).Find("")!.TaskIds.Single() == "exception", "daily template preserves overrides");
    Check(daily.ForDisplay(monday,after).Find("")!.TaskIds.SequenceEqual(new[] { "B", "A" }),
        "history shows original dispatch after the template changes");
    Check(daily.ForDisplay(monday,monday).Find("")!.TaskIds.Single() == "local",
        "today edits its plan without altering the run snapshot");
    Check(reopened.RestoreDay(after, daily.Revision, monday) &&
        reopened.Read().Resolve(after).SameAs(daily.Week[0]), "restore inherits daily template");
    Check(reopened.SaveWeekday(0, mon, reopened.Read().Revision) && !reopened.Read().RepeatsDaily() &&
        reopened.Read().Week.Skip(1).All(d => d.SameAs(daily.Week[1])), "one weekday can diverge from daily");
    var inactive = daily.Week[0].Copy();
    inactive.Channels[0].Enabled = false;
    Check(!inactive.SameAs(daily.Week[0]), "disabled state counts as an edit");
    var reversed = daily.Week[0].Copy();
    reversed.Channels[0].TaskIds.Reverse();
    Check(!reversed.SameAs(daily.Week[0]), "script order counts as an edit");

    File.WriteAllText(path, "{ invalid");
    try { reopened.SaveWeekday(0, mon, 0); Check(false, "invalid document was written"); }
    catch (System.Text.Json.JsonException) { Check(File.ReadAllText(path) == "{ invalid", "malformed original is never overwritten"); }
}
finally { Directory.Delete(directory, recursive: true); }

var inventory = new[]
{
    new DailyInventoryChannel("", "本地"),
    new DailyInventoryChannel("one", "通道一", TargetKey: "box/account1", AgentKey: "48001"),
    new DailyInventoryChannel("same-target", "同目标", TargetKey: "BOX/ACCOUNT1", AgentKey: "48002"),
    new DailyInventoryChannel("same-agent", "同端口", TargetKey: "box/account2", AgentKey: "48001"),
    new DailyInventoryChannel("busy", "忙碌", "跳过：忙碌"),
    new DailyInventoryChannel("offline", "离线", "跳过：离线"),
    new DailyInventoryChannel("cap", "超限", TargetKey: "box/account3"),
    new DailyInventoryChannel("empty", "空"),
};
var tasks = new[]
{
    new DailyInventoryTask("A", "", "本地一"), new DailyInventoryTask("B", "", "本地二"),
    new DailyInventoryTask("disabled", "", "已停", "停用"), new DailyInventoryTask("missing-path", "", "找不到文件", "入口文件不存在"),
    new DailyInventoryTask("R", "one", "远程一"), new DailyInventoryTask("S", "one", "远程二"),
    new DailyInventoryTask("T", "same-target", "同会话"), new DailyInventoryTask("U", "same-agent", "同端口"),
    new DailyInventoryTask("C", "cap", "超并发"),
};
var scenario = Plan(
    Channel("", "B", "R", "disabled", "deleted", "missing-path", "A"),
    Channel("one", "S", "R"), Channel("same-target", "T"), Channel("same-agent", "U"), Channel("offline", "R"),
    Channel("busy", "S"), Channel("deleted-channel", "A"), Channel("empty"), Channel("cap", "C"),
    new DailyChannelChoice { ChannelId = "disabled-channel", TaskIds = new() { "R" } });
var resolution = DailyPlanResolver.Resolve(scenario, inventory, tasks, 1);
Check(DailyBoardEditor.Candidates(Plan(Channel("ONE", "s")), "one", tasks).Single().Id == "R",
    "candidate scope and exclusions use case-insensitive IDs");
Check(!DailyBoardEditor.Candidates(scenario, "", tasks).Any(), "no other-channel candidates when local list is full");
Check(resolution.Ready.Channels.Select(x => x.ChannelId).SequenceEqual(new[] { "", "one" }), "only eligible local/remote scopes resolve");
Check(resolution.Ready.Find("")!.TaskIds.SequenceEqual(new[] { "B", "A" }) &&
      resolution.Ready.Find("one")!.TaskIds.SequenceEqual(new[] { "S", "R" }), "ordered per-channel dispatch, never remaps a missing scope");
Check(resolution.Lines.Any(r => r.ChannelId == "busy" && r.Status.Contains("忙碌")), "busy skipped");
Check(resolution.Lines.Any(r => r.ChannelId == "offline" && r.Status.Contains("离线")), "offline skipped");
Check(resolution.Lines.Count(r => r.Status.Contains("同一目标")) == 2, "duplicate Windows target and agent port skipped");
Check(resolution.Lines.Any(r => r.ChannelId == "cap" && r.Status.Contains("并发上限")), "remote limit does not penalize local");
Check(resolution.Lines.Any(r => r.ChannelId == "deleted-channel" && r.Status.Contains("已删除")), "removed channel not remapped");
Check(resolution.Lines.Any(r => r.ChannelId == "empty" && !r.CanStart), "empty channel skipped");
Check(resolution.Lines.All(r => r.ChannelId != "disabled-channel"), "disabled channel ignored");
Check(resolution.Lines.Any(r => r.Status == "跳过的脚本" && r.TaskNames.Count == 4), "wrong-channel, missing, disabled, and missing file explain skips");
Check(DailyPlanResolver.Resolve(new(), inventory, tasks, 0).Ready.Channels.Count == 0, "completely empty legal plan");
Check(DailyBoardEditor.Matches("模拟器 明日方舟 日常", "日常 模拟器"), "board searches every word regardless of word order");
Check(!DailyBoardEditor.Matches("模拟器 明日方舟 日常", "日常 不存在"), "board does not show incomplete matches");
Check(DailyBoardEditor.Matches("Laptop A", " LAPTOP   a "), "board query ignores case and extra whitespace");
var editFlow = new List<string> { "existing" };
Check(DailyBoardEditor.Append(editFlow, new[] { "DAILY", "", "daily", "another", "EXISTING" }) == 2 &&
      editFlow.SequenceEqual(new[] { "existing", "DAILY", "another" }), "multi-add follows catalog order without duplicate IDs");
Check(!DailyBoardEditor.TryMove(editFlow, 0, -1) && !DailyBoardEditor.TryMove(editFlow, 2, 1),
    "the keyboard cannot move beyond either end");
Check(DailyBoardEditor.TryMove(editFlow, 2, -1) && editFlow[1] == "another", "one-step reorder");
Check(!DailyBoardEditor.TryReorder(editFlow, new[] { "existing", "DAILY", "different-channel" }),
    "dragging from another lane cannot write a new ID");
Check(!DailyBoardEditor.TryReorder(editFlow, new[] { "existing", "daily", "DAILY" }),
    "dragging cannot duplicate a script");
Check(DailyBoardEditor.TryReorder(editFlow, new[] { "daily", "existing", "another" }) &&
      editFlow.SequenceEqual(new[] { "DAILY", "existing", "another" }), "dragging preserves exact stored identifiers");

Console.WriteLine($"Daily orchestration checks: {assertions} passed.");
