using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;

var assertions = 0;

{
    static TaskConfig ReadGuard(string json) => System.Text.Json.JsonSerializer.Deserialize<TaskConfig>(json)!;
    var old = ReadGuard("{}"); Check(!old.PreviewStallEnabled && !old.PreviewStallForceStop && old.PreviewStallSecondsInput==60,"旧配置默认关闭");
    var reminder=ReadGuard("""{"preview_stall_enabled":true}""");
    Check(reminder.PreviewStallEnabled && !reminder.PreviewStallForceStop, "仅提醒不自动升级为强停");
    var guarded=ReadGuard("""{"preview_stall_enabled":true,"preview_stall_force_stop":true,"preview_stall_seconds":180}""");
    Check(ReadGuard(System.Text.Json.JsonSerializer.Serialize(guarded.Clone())).PreviewStallSeconds==180 && guarded.PreviewStallForceStop,"存档及克隆保留强停设置");
    foreach (var bad in new[] {"-1","59","3601","1.5","\"oops\"","{}","[120]","999999999999"}) {
        var parsed=ReadGuard("{\"preview_stall_seconds\":"+bad+"}");
        Check(parsed.PreviewStallSeconds is < 60 or > 3600,"非法阈值保留无效状态："+bad);
    }
}


void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    assertions++;
    Console.WriteLine($"PASS {name}");
}

T Expect<T>(Action action, string name) where T : Exception
{
    try
    {
        action();
    }
    catch (Exception error)
    {
        if (error is T expected)
        {
            assertions++;
            Console.WriteLine($"PASS {name}");
            return expected;
        }
        throw new InvalidOperationException(
            $"{name}：期望 {typeof(T).Name}，实际 {error.GetType().Name}：{error.Message}", error);
    }
    throw new InvalidOperationException($"{name}：期望抛出 {typeof(T).Name}");
}

static CalendarSlot Slot(string id, string? time = null, params CalendarQueue[] queues) => new()
{
    Id = id,
    Time = time,
    Queues = queues.ToList(),
};

static CalendarQueue MakeQueue(string channelId, params string[] taskIds) => new()
{
    ChannelId = channelId,
    Enabled = true,
    Finish = "keep",
    Entries = taskIds.Select(taskId => new CalendarEntry
    {
        TaskId = taskId,
        Enabled = true,
        WaitSeconds = 0,
    }).ToList(),
};

static TaskDefinition Definition(string id, string name) => new()
{
    Id = id,
    Task = new TaskConfig { Name = name, ScriptPath = name + ".exe" },
    Version = 1,
};

static CalendarRun Run(
    string day,
    string slotId,
    string channelId,
    string token,
    DateTimeOffset claimedAt,
    string status = "claimed") => new()
{
    Day = day,
    SlotId = slotId,
    ChannelId = channelId,
    Token = token,
    Status = status,
    ClaimedAt = claimedAt,
};

static CalendarQueue? FindQueue(CalendarSlot slot, string channelId) =>
    slot.Queues.SingleOrDefault(queue => string.Equals(queue.ChannelId, channelId, StringComparison.Ordinal));

static string Shape(IEnumerable<CalendarSlot>? slots) =>
    string.Join("|", (slots ?? Enumerable.Empty<CalendarSlot>()).Select(slot =>
        $"{slot.Id}@{slot.Time ?? "-"}:" +
        string.Join(";", (slot.Queues ?? new List<CalendarQueue>()).Select(queue =>
            $"{queue.ChannelId}[{(queue.Enabled ? "on" : "off")}]=" +
            string.Join(",", (queue.Entries ?? new List<CalendarEntry>()).Select(entry =>
                (entry.Enabled ? "" : "!") + entry.TaskId))))));

static string NewTempDir(string label)
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "yomori-calendar-v2-" + label + "-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    return directory;
}

static void DeleteTempDir(string directory)
{
    try
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
    catch
    {
    }
}

var monday = new DateOnly(2026, 12, 28);
var tuesday = monday.AddDays(1);
var wednesday = monday.AddDays(2);
var thursday = monday.AddDays(3);
var nextMonday = monday.AddDays(7);
var laterMonday = monday.AddDays(14);
var claimedAt = new DateTimeOffset(2026, 12, 28, 8, 0, 0, TimeSpan.FromHours(8));

// 行开关使用真实 V2 编辑事务：拒绝/过期不能落下一份空的日期覆盖。
{
    var dir = NewTempDir("row-toggle");
    try
    {
        var store = new CalendarStore(Path.Combine(dir, "calendar.json"));
        var editor = new CalendarEditor(store);
        var queue = MakeQueue("zdh", "off-script");
        queue.Entries[0].Enabled = false;
        queue.Entries.Add(new CalendarEntry { WaitSeconds = 20, WaitTiming = WaitTimings.BeforeConnect });
        queue.Entries.Add(new CalendarEntry { WaitSeconds = 30, WaitTiming = WaitTimings.AfterConnect });
        editor.Edit("daily", slots => slots.Add(Slot("slot", null, queue)));
        editor.Save();
        var key = "2026-12-26";
        var entries = editor.Slots(key)[0].Queues[0].Entries;
        Check(CalendarEntryRules.CanSetEnabled(entries, 1, false), "停用连接前等待不受位置限制");
        Check(!CalendarEntryRules.CanSetEnabled(entries, 0, true), "开启前面的脚本不能顶掉连接前等待");
        Check(!editor.TryEdit(key, slots => false) && editor.IsInherited(key) && !editor.CanUndo,
            "过期或拒绝的编辑不生成日期覆盖和撤销步骤");
        editor.TryEdit(key, slots => { slots[0].Queues[0].Entries[1].Enabled = false; return true; });
        Check(editor.Slots(key)[0].Queues[0].Entries[1].WaitSeconds == 20 &&
              editor.Slots("daily")[0].Queues[0].Entries[1].Enabled, "当天停用保留等待参数，不改每日规则");
        Check(editor.Undo() == key && editor.IsInherited(key), "撤销行开关恢复原继承关系");
        editor.Edit("w5", slots => slots[0].Queues[0].Entries[1].Enabled = false);
        editor.Edit(key, slots => slots[0].Queues[0].Entries[0].Enabled = true);
        editor.Save();
        var loaded = new CalendarEditor(store);
        Check(!loaded.Slots("w5")[0].Queues[0].Entries[0].Enabled &&
              !loaded.Slots(key)[0].Queues[0].Entries[1].Enabled &&
              loaded.Slots(key)[0].Queues[0].Entries[0].Enabled, "显式关闭与日期、星期覆盖落盘后相互独立");
        var copied = loaded.Document.Copy();
        Check(copied.Resolve(new DateOnly(2026,12,26))[0].Queues[0].Entries[1].WaitTiming == WaitTimings.BeforeConnect,
            "停用的连接前等待深拷贝后保留类型");
        var changed = loaded.Slots(key)[0].Queues[0].Entries;
        Check(!CalendarEntryRules.CanSetEnabled(changed, 1, true), "等待前已有启用项不能重新开启");
        changed[0].Enabled = false;
        Check(CalendarEntryRules.CanSetEnabled(changed, 1, true), "相邻等待前的首个启用位置允许恢复");
        foreach (var seconds in new[] {0, 3601})
        {
            changed[1].WaitSeconds = seconds;
            Check(!CalendarEntryRules.CanSetEnabled(changed, 1, true), $"拒绝连接前等待越界秒数 {seconds}");
        }
        Check(System.Text.Json.JsonSerializer.Deserialize<CalendarQueue>("{}")!.Enabled &&
              System.Text.Json.JsonSerializer.Deserialize<CalendarEntry>("{}")!.Enabled, "旧数据缺少开关默认启用");
    }
    finally { DeleteTempDir(dir); }
}

// 模型解析：指定日期 → 星期 → 每日，显式空列表表示休息。
{
    var document = new CalendarDocument
    {
        Library =
        {
            Definition("task-a", "任务A"),
            Definition("task-b", "任务B"),
        },
        Daily =
        {
            Slot("daily-1", "08:00",
                MakeQueue("", "task-a", "task-b"),
                MakeQueue("remote", "task-b")),
            Slot("daily-2", "20:00", MakeQueue("remote", "task-a")),
        },
    };
    document.Week[1] = new List<CalendarSlot>
    {
        Slot("tue-1", "21:00", MakeQueue("remote", "task-b")),
    };
    document.Week[2] = new List<CalendarSlot>();
    document.Days["2026-12-28"] = new List<CalendarSlot>
    {
        Slot("day-1", "09:00", MakeQueue("", "task-a")),
    };
    document.Days["2027-01-04"] = new List<CalendarSlot>();

    Check(document.Resolve(tuesday).Single().Id == "tue-1", "星期覆盖优先于每日规则");
    Check(document.Resolve(wednesday).Count == 0, "星期显式休息不回落每日规则");
    Check(document.Resolve(thursday).Select(slot => slot.Id).SequenceEqual(new[] { "daily-1", "daily-2" }),
        "未设置星期继续继承每日规则");
    Check(document.Resolve(monday).Single().Id == "day-1", "指定日期覆盖优先于星期规则");
    Check(document.Resolve(nextMonday).Count == 0, "指定日期显式休息不回落继承");
    Check(document.Resolve(laterMonday)[0].Id == "daily-1", "单日休息不影响后续同星期日期");

    var thursdaySlots = document.Resolve(thursday);
    Check(FindQueue(thursdaySlots[0], "")!.Entries.Select(entry => entry.TaskId)
            .SequenceEqual(new[] { "task-a", "task-b" }),
        "每日队列顺序保留");
    Check(FindQueue(thursdaySlots[0], "remote")!.Entries.Select(entry => entry.TaskId)
            .SequenceEqual(new[] { "task-b" }),
        "同一任务可跨通道复用");
    Check(FindQueue(thursdaySlots[1], "remote")!.Entries.Select(entry => entry.TaskId)
            .SequenceEqual(new[] { "task-a" }),
        "同一任务可跨时段复用");

    thursdaySlots[0].Queues[0].Entries[0].TaskId = "changed";
    Check(document.Daily[0].Queues[0].Entries[0].TaskId == "task-a"
        && document.Resolve(thursday)[0].Queues[0].Entries[0].TaskId == "task-a",
        "Resolve 返回与文档隔离的副本");

    var copy = document.Copy();
    copy.Library[0].Task.Name = "改过的库任务";
    copy.Daily[0].Id = "changed-daily";
    copy.Week[1][0].Id = "changed-week";
    copy.Days["2026-12-28"][0].Id = "changed-day";
    Check(document.Library[0].Task.Name == "任务A"
        && document.Daily[0].Id == "daily-1"
        && document.Week[1][0].Id == "tue-1"
        && document.Days["2026-12-28"][0].Id == "day-1",
        "Copy 深拷贝任务库与全部日历规则");
}

// 存储：文件锁、修订号、损坏文件保护与原子替换边界。
{
    var directory = NewTempDir("store");
    try
    {
        var path = Path.Combine(directory, "daily_orchestration.v2.json");
        var store = new CalendarStore(path);
        var fresh = store.Read();
        Check(fresh.SchemaVersion == 2 && fresh.Revision == 0 && fresh.Daily.Count == 0
            && fresh.Week.Count == 0 && fresh.Days.Count == 0 && fresh.Library.Count == 0,
            "不存在的文件读取为空 V2 文档");

        var initial = new CalendarDocument
        {
            Daily =
            {
                Slot("daily-1", "08:00", MakeQueue("", "task-a")),
            },
        };
        Check(store.Save(initial, 0), "首次保存接受修订号 0");
        Check(initial.Revision == 1, "保存回写新修订号");
        var reopened = new CalendarStore(path).Read();
        Check(reopened.Revision == 1 && reopened.Daily.Single().Id == "daily-1",
            "重新打开后读取已保存内容与版本");

        var stale = new CalendarDocument
        {
            Daily = { Slot("stale", null, MakeQueue("", "task-a")) },
        };
        Check(!store.Save(stale, 0), "旧修订号保存被拒绝");
        Check(new CalendarStore(path).Read().Daily.Single().Id == "daily-1",
            "旧修订号保存不覆盖新内容");

        var withRest = new CalendarDocument
        {
            Daily = { Slot("daily-1", "08:00", MakeQueue("", "task-a")) },
        };
        withRest.Week[2] = new List<CalendarSlot>();
        withRest.Days["2026-12-31"] = new List<CalendarSlot>();
        withRest.Days["2027-01-04"] = new List<CalendarSlot>();
        Check(store.Save(withRest, reopened.Revision), "保存显式休息规则");
        var restored = new CalendarStore(path).Read();
        Check(restored.Week.TryGetValue(2, out var wedSlots) && wedSlots.Count == 0
            && restored.Days.TryGetValue("2026-12-31", out var daySlots) && daySlots.Count == 0
            && restored.Days.TryGetValue("2027-01-04", out var mondaySlots) && mondaySlots.Count == 0,
            "休息规则以显式空列表持久化");
        Check(restored.Resolve(wednesday).Count == 0 && restored.Resolve(thursday).Count == 0
            && restored.Resolve(nextMonday).Count == 0 && restored.Resolve(tuesday).Count == 1,
            "重开后休息不会回落继承");

        var conflictBase = restored.Revision;
        using var saveBarrier = new Barrier(2);
        async Task<bool> RaceSave(CalendarDocument document)
        {
            await Task.Run(() =>
            {
                if (!saveBarrier.SignalAndWait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("并发保存未同时开始");
            });
            return new CalendarStore(path).Save(document, conflictBase);
        }
        var leftSave = new CalendarDocument { Daily = { Slot("left") } };
        var rightSave = new CalendarDocument { Daily = { Slot("right") } };
        var saveResults = await Task.WhenAll(RaceSave(leftSave), RaceSave(rightSave));
        var savedAfterRace = new CalendarStore(path).Read();
        Check(saveResults.Count(result => result) == 1, "文件锁保证同一修订号只有一个并发保存成功");
        Check(savedAfterRace.Revision == conflictBase + 1
            && (savedAfterRace.Daily.Single().Id is "left" or "right"),
            "并发保存后落盘内容来自唯一成功者");

        File.WriteAllText(path, "{ invalid");
        var broken = new CalendarStore(path);
        Expect<System.Text.Json.JsonException>(() => broken.Read(), "损坏 JSON 读取失败");
        Expect<System.Text.Json.JsonException>(
            () => broken.Save(new CalendarDocument(), 0), "损坏文件时拒绝覆盖保存");
        Check(File.ReadAllText(path) == "{ invalid", "损坏 JSON 原始内容保持不变");

        var invalidPath = Path.Combine(directory, "invalid.json");
        var invalidStore = new CalendarStore(invalidPath);
        Check(invalidStore.Save(new CalendarDocument { Daily = { Slot("ok") } }, 0),
            "准备有效文档用于非法输入检查");
        var validBefore = File.ReadAllText(invalidPath);
        var invalid = new CalendarDocument { Daily = { Slot("bad", "25:99") } };
        Expect<InvalidDataException>(() => invalidStore.Save(invalid, 1),
            "非法时段时刻在写入前被拒绝");
        Check(File.ReadAllText(invalidPath) == validBefore, "非法草稿不覆盖上次有效文件");

        var legacySchemaPath = Path.Combine(directory, "legacy-schema.json");
        File.WriteAllText(legacySchemaPath, "{\"SchemaVersion\":1,\"Revision\":0}");
        Expect<InvalidDataException>(() => new CalendarStore(legacySchemaPath).Read(),
            "旧版本日历文档不会被误当 V2 读取");
    }
    finally
    {
        DeleteTempDir(directory);
    }
}

// Claim：重复登记、跨通道/时段并行、批次回写、并发竞争与迁移通配占用。
{
    var directory = NewTempDir("claims");
    try
    {
        var path = Path.Combine(directory, "daily_orchestration.v2.json");
        var store = new CalendarStore(path);
        var seed = new CalendarDocument
        {
            Daily =
            {
                Slot("slot-a", "08:00", MakeQueue("Remote", "task-a")),
            },
        };
        Check(store.Save(seed, 0), "初始化 Claim 测试日历");
        var revision = store.Read().Revision;

        Check(store.TryClaim(new CalendarRun
        {
            Day = "2026-12-28",
            SlotId = "slot-a",
            ChannelId = "Remote",
            Token = "token-1",
            Status = "claimed",
            ClaimedAt = claimedAt,
        }, revision), "首次 Claim 成功");
        Check(!store.TryClaim(new CalendarRun
        {
            Day = "2026-12-28",
            SlotId = "SLOT-A",
            ChannelId = "remote",
            Token = "token-2",
            Status = "claimed",
            ClaimedAt = claimedAt,
        }, revision), "同一日期、时段、通道的重复 Claim 被拒绝（忽略大小写）");
        Check(!store.TryClaim(new CalendarRun
        {
            Day = "2026-12-28",
            SlotId = "*",
            ChannelId = "*",
            Token = "wildcard-after-normal",
            Status = "legacy",
            ClaimedAt = claimedAt,
        }, revision), "已有普通占用时同日不能用通配占用覆盖");
        Check(store.TryClaim(new CalendarRun
        {
            Day = "2026-12-28",
            SlotId = "slot-a",
            ChannelId = "",
            Token = "token-3",
            Status = "claimed",
            ClaimedAt = claimedAt,
        }, revision), "同一时段的不同通道可分别 Claim");
        Check(store.TryClaim(new CalendarRun
        {
            Day = "2026-12-28",
            SlotId = "slot-b",
            ChannelId = "Remote",
            Token = "token-4",
            Status = "claimed",
            ClaimedAt = claimedAt,
        }, revision), "同一通道的不同时段可分别 Claim");
        Check(store.TryClaim(new CalendarRun
        {
            Day = "2026-12-29",
            SlotId = "slot-a",
            ChannelId = "Remote",
            Token = "token-5",
            Status = "claimed",
            ClaimedAt = claimedAt,
        }, revision), "不同日期可分别 Claim");

        var claimed = store.Read();
        Check(claimed.Runs.Select(run => run.Token).OrderBy(token => token, StringComparer.Ordinal)
            .SequenceEqual(new[] { "token-1", "token-3", "token-4", "token-5" }),
            "不同日期、时段与通道的成功占用完整持久化，拒绝项不落盘");
        Check(claimed.Runs.Any(run => run.Token == "token-1" && run.Status == "claimed"
            && run.ClaimedAt == claimedAt), "Claim 持久化令牌、状态与时间");
        Check(claimed.Revision == revision, "派发登记不递增编辑修订号");

        store.NoteBatch("token-1", " batch-1 ", "dispatched");
        var noted = store.Read();
        var notedRun = noted.Runs.Single(run => run.Token == "token-1");
        Check(notedRun.BatchId == "batch-1" && notedRun.Status == "dispatched"
            && noted.Revision == revision, "NoteBatch 更新批次与状态且不改变修订号");
        Expect<InvalidDataException>(() => store.NoteBatch("missing", "batch", "failed"),
            "未知占用令牌登记批次被拒绝");
        store.NoteBatch("token-3", "failed-batch", "dispatch_failed", preserveDispatchFailure: true);
        store.NoteBatch("token-3", "later-handoff", "dispatched", preserveDispatchFailure: true);
        var terminal = store.Read().Runs.Single(run => run.Token == "token-3");
        Check(terminal.Status == "dispatch_failed" && terminal.BatchId == "failed-batch",
            "异步连接失败不得被迟到的队列交接记录覆盖");
        Check(CalendarStore.IsOccupied(store.Read().Runs, terminal), "失败仍保留派发占用，防止重新发送");


        Check(store.Save(store.Read(), revision), "保存新的编辑版本");
        var nextRevision = store.Read().Revision;
        Check(!store.TryClaim(new CalendarRun
        {
            Day = "2026-12-30",
            SlotId = "slot-a",
            ChannelId = "Remote",
            Token = "stale-token",
            ClaimedAt = claimedAt,
        }, revision), "旧修订号不能登记 Claim");

        Expect<ArgumentException>(() => store.TryClaim(new CalendarRun
        {
            Day = "2026/12/30",
            SlotId = "slot-a",
            ChannelId = "",
        }, nextRevision), "无效日期键 Claim 被拒绝");
        Expect<ArgumentException>(() => store.TryClaim(new CalendarRun
        {
            Day = "2026-12-30",
            SlotId = " ",
            ChannelId = "",
        }, nextRevision), "空时段 ID Claim 被拒绝");

        using var claimBarrier = new Barrier(2);
        async Task<(bool Claimed, CalendarRun Run)> RaceClaim(CalendarRun run)
        {
            await Task.Run(() =>
            {
                if (!claimBarrier.SignalAndWait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("并发 Claim 未同时开始");
            });
            var claimedResult = new CalendarStore(path).TryClaim(run, nextRevision);
            return (claimedResult, run);
        }
        var raceRuns = await Task.WhenAll(
            RaceClaim(new CalendarRun
            {
                Day = "2027-01-01",
                SlotId = "race-slot",
                ChannelId = "race-channel",
                Token = "race-1",
                Status = "claimed",
                ClaimedAt = claimedAt,
            }),
            RaceClaim(new CalendarRun
            {
                Day = "2027-01-01",
                SlotId = "race-slot",
                ChannelId = "race-channel",
                Token = "race-2",
                Status = "claimed",
                ClaimedAt = claimedAt,
            }));
        var raceWinner = raceRuns.Single(result => result.Claimed).Run;
        var raced = store.Read().Runs.Where(run => run.Day == "2027-01-01").ToList();
        Check(raced.Count == 1 && raced[0].Token == raceWinner.Token,
            "文件锁保证并发重复 Claim 只登记一次");

        var migrationPath = Path.Combine(directory, "migration.json");
        var migrationStore = new CalendarStore(migrationPath);
        Check(migrationStore.Save(new CalendarDocument
        {
            Daily = { Slot("slot-a", null, MakeQueue("", "task-a")) },
        }, 0), "初始化迁移测试日历");
        var migrationRevision = migrationStore.Read().Revision;
        Check(migrationStore.TryClaim(new CalendarRun
        {
            Day = "2026-12-28",
            SlotId = "slot-a",
            ChannelId = "",
            Token = "normal",
            Status = "dispatched",
            ClaimedAt = claimedAt,
        }, migrationRevision), "迁移前旧记录正常 Claim");

        var migrating = migrationStore.Read();
        migrating.Migrated = true;
        migrating.Runs.Add(new CalendarRun
        {
            Day = "2026-12-29",
            SlotId = "*",
            ChannelId = "*",
            Token = "legacy-day",
            Status = "legacy",
            ClaimedAt = claimedAt,
        });
        migrating.Runs.Add(new CalendarRun
        {
            Day = "2026-12-28",
            SlotId = "slot-a",
            ChannelId = "",
            Token = "duplicate-key",
            Status = "legacy",
            ClaimedAt = claimedAt,
        });
        var beforeMigration = migrationStore.Read().Revision;
        Check(migrationStore.Save(migrating, beforeMigration), "迁移保存合并现有与导入派发记录");
        Check(migrating.Revision == beforeMigration + 1 && migrating.Migrated
            && migrating.Runs.Count == 2
            && migrating.Runs.Any(run => run.Token == "legacy-day")
            && migrating.Runs.All(run => run.Token != "duplicate-key"),
            "迁移保存后内存 Runs 与迁移标记同步");
        var migrated = migrationStore.Read();
        Check(migrated.Migrated && migrated.Revision == beforeMigration + 1,
            "迁移保存写入迁移标记并递增版本");
        Check(migrated.Runs.Count == 2
            && migrated.Runs.Any(run => run.Token == "normal")
            && migrated.Runs.Any(run => run.Token == "legacy-day")
            && migrated.Runs.All(run => run.Token != "duplicate-key"),
            "迁移合并去重并保留旧派发与通配占用");
        Check(!migrationStore.TryClaim(new CalendarRun
        {
            Day = "2026-12-29",
            SlotId = "new-slot",
            ChannelId = "remote",
            Token = "blocked-by-wildcard",
            ClaimedAt = claimedAt,
        }, migrated.Revision), "迁移的通配占用阻止同日任何 Claim");
        Check(migrationStore.TryClaim(new CalendarRun
        {
            Day = "2026-12-30",
            SlotId = "new-slot",
            ChannelId = "remote",
            Token = "other-day",
            ClaimedAt = claimedAt,
        }, migrated.Revision), "通配占用不影响其他日期");

        var forged = migrationStore.Read();
        forged.Runs.Add(new CalendarRun
        {
            Day = "2026-12-31",
            SlotId = "forged",
            ChannelId = "",
            Token = "forged",
            ClaimedAt = claimedAt,
        });
        Check(migrationStore.Save(forged, forged.Revision), "迁移完成后的普通保存");
        Check(forged.Runs.All(run => run.Token != "forged"),
            "普通保存后内存 Runs 丢弃未写入的派发记录");
        var afterForged = migrationStore.Read();
        Check(afterForged.Runs.All(run => run.Token != "forged")
            && afterForged.Runs.Any(run => run.Token == "legacy-day"),
            "迁移完成后的普通保存不会注入派发记录");

        var editorMigrationPath = Path.Combine(directory, "editor-migration.json");
        var editorMigrationStore = new CalendarStore(editorMigrationPath);
        var migrationEditor = new CalendarEditor(editorMigrationStore);
        migrationEditor.Update(document =>
        {
            document.Migrated = true;
            document.Runs.Add(new CalendarRun
            {
                Day = "2026-12-29",
                SlotId = "*",
                ChannelId = "*",
                Token = "editor-legacy",
                Status = "legacy",
                ClaimedAt = claimedAt,
            });
        });
        migrationEditor.Save();
        var editorMigrated = editorMigrationStore.Read();
        Check(editorMigrated.Migrated
            && editorMigrated.Runs.Any(run => run.Token == "editor-legacy"),
            "编辑器保存迁移通配占用");
        Check(!editorMigrationStore.TryClaim(new CalendarRun
        {
            Day = "2026-12-29",
            SlotId = "slot-a",
            ChannelId = "remote",
            Token = "editor-blocked",
            ClaimedAt = claimedAt,
        }, editorMigrated.Revision), "编辑器迁移的通配占用阻止同日重复 Claim");
    }
    finally
    {
        DeleteTempDir(directory);
    }
}

// 批量 Claim：单次锁去重、过期批次不写、Token 对应与并发批次。
{
    var directory = NewTempDir("claims-many");
    try
    {
        var path = Path.Combine(directory, "daily_orchestration.v2.json");
        var store = new CalendarStore(path);
        Check(store.Save(new CalendarDocument
        {
            Daily = { Slot("slot-a", "08:00", MakeQueue("Remote", "task-a")) },
        }, 0), "初始化批量 Claim 日历");
        var revision = store.Read().Revision;
        Check(store.TryClaim(Run("2026-12-28", "slot-a", "Remote", "existing", claimedAt), revision),
            "准备已有 Claim 占用");

        var existingDup = Run("2026-12-28", "SLOT-A", "remote", "dup-existing", claimedAt);
        var validChannel = Run("2026-12-28", "slot-a", "Local", "valid-channel", claimedAt);
        var validSlot = Run("2026-12-28", "slot-b", "Remote", "valid-slot", claimedAt);
        var batchDup = Run("2026-12-28", "SLOT-B", "remote", "dup-batch", claimedAt);
        var wildcard = Run("2026-12-29", "*", "*", "wildcard", claimedAt, "legacy");
        var blockedByWildcard = Run("2026-12-29", "slot-a", "Remote", "blocked", claimedAt);
        var blankToken = Run("2026-12-30", "slot-c", "Remote", "", claimedAt);
        var batch = new[]
        {
            existingDup,
            validChannel,
            validSlot,
            batchDup,
            wildcard,
            blockedByWildcard,
            blankToken,
        };
        var before = store.Read().Runs.Count;
        var claimed = store.TryClaimMany(batch, revision);
        var after = store.Read();
        var claimedTokens = claimed.Select(run => run.Token).ToHashSet(StringComparer.Ordinal);
        Check(blankToken.Token.Length > 0
            && blankToken.Token != "valid-channel"
            && blankToken.Token != "valid-slot"
            && blankToken.Token != "wildcard",
            "批量 Claim 为空令牌请求生成独立令牌");
        var expectedTokens = new HashSet<string>(StringComparer.Ordinal)
        {
            "valid-channel",
            "valid-slot",
            "wildcard",
            blankToken.Token,
        };
        Check(claimed.Count == 4 && claimedTokens.SetEquals(expectedTokens),
            "批量 Claim 单次锁内去重并返回成功项令牌");
        Check(!claimedTokens.Contains("dup-existing")
            && !claimedTokens.Contains("dup-batch")
            && !claimedTokens.Contains("blocked"),
            "批量 Claim 不返回已占用、批内重复或被通配阻止的请求");
        Check(existingDup.Token == "dup-existing"
            && batchDup.Token == "dup-batch"
            && blockedByWildcard.Token == "blocked",
            "批量 Claim 不修改被拒绝请求的令牌");
        var persistedTokens = after.Runs.Select(run => run.Token).ToHashSet(StringComparer.Ordinal);
        Check(after.Runs.Count == before + 4
            && persistedTokens.Count == before + 4
            && claimedTokens.All(persistedTokens.Contains),
            "批量 Claim 成功项以 Token 与落盘记录对应");
        Check(after.Revision == revision, "批量 Claim 不改变编辑修订号");

        Check(store.Save(after, revision), "保存以推进批量 Claim 修订版本");
        var staleText = File.ReadAllText(path);
        var staleBatch = new[]
        {
            Run("2027-01-02", "slot-x", "remote", "stale-a", claimedAt),
            Run("2027-01-03", "slot-y", "remote", "stale-b", claimedAt),
        };
        var staleClaimed = store.TryClaimMany(staleBatch, revision);
        Check(staleClaimed.Count == 0
            && File.ReadAllText(path) == staleText
            && new CalendarStore(path).Read().Runs.All(run =>
                run.Token != "stale-a" && run.Token != "stale-b"),
            "过期修订号的批量 Claim 不写入任何记录");

        var currentRevision = new CalendarStore(path).Read().Revision;
        var invalidBefore = File.ReadAllText(path);
        var invalidBatch = new[]
        {
            Run("2027-01-04", "slot-x", "remote", "must-not-write", claimedAt),
            Run("2027/01/05", "slot-x", "remote", "invalid-day", claimedAt),
        };
        Expect<ArgumentException>(() => store.TryClaimMany(invalidBatch, currentRevision),
            "批量 Claim 遇到无效记录时整批拒绝");
        Check(File.ReadAllText(path) == invalidBefore
            && new CalendarStore(path).Read().Runs.All(run => run.Token != "must-not-write"),
            "无效批量 Claim 不产生部分写入");

        using var batchBarrier = new Barrier(2);
        async Task<List<CalendarRun>> RaceBatch(CalendarRun[] runs)
        {
            await Task.Run(() =>
            {
                if (!batchBarrier.SignalAndWait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("并发批量 Claim 未同时开始");
            });
            return new CalendarStore(path).TryClaimMany(runs, currentRevision);
        }
        var overlapA = new[]
        {
            Run("2027-02-01", "slot-x", "remote", "race-a-x", claimedAt),
            Run("2027-02-02", "slot-y", "remote", "race-a-y", claimedAt),
        };
        var overlapB = new[]
        {
            Run("2027-02-01", "slot-x", "remote", "race-b-x", claimedAt),
            Run("2027-02-03", "slot-z", "remote", "race-b-z", claimedAt),
        };
        var raceResults = await Task.WhenAll(RaceBatch(overlapA), RaceBatch(overlapB));
        var raceTokens = raceResults.SelectMany(result => result).Select(run => run.Token).ToList();
        var persistedRace = new CalendarStore(path).Read().Runs
            .Where(run => run.Day is "2027-02-01" or "2027-02-02" or "2027-02-03")
            .ToList();
        Check(raceTokens.Count == 3
            && persistedRace.Count == 3
            && persistedRace.Select(run => run.Token).ToHashSet(StringComparer.Ordinal).SetEquals(raceTokens)
            && persistedRace.Select(run => run.Day).Distinct(StringComparer.Ordinal).Count() == 3,
            "并发批量 Claim 在单次锁内去重且每项只落盘一次");
    }
    finally
    {
        DeleteTempDir(directory);
    }
}

// 手动重发：旧派发与通配历史只影响自动占用，手动批次仍按令牌独立登记和回写。
{
    var directory = NewTempDir("manual-rerun");
    try
    {
        var path = Path.Combine(directory, "daily_orchestration.v2.json");
        var store = new CalendarStore(path);
        Check(store.Save(new CalendarDocument
        {
            Daily = { Slot("slot-a", "08:00", MakeQueue("Remote", "task-a")) },
        }, 0), "初始化手动重发测试日历");
        var revision = store.Read().Revision;
        Check(store.TryClaim(Run("2026-12-28", "slot-a", "Remote", "old-run", claimedAt, "dispatch_failed"), revision),
            "准备已有失败的普通历史派发记录");

        Check(store.TryClaimMany(new[]
        {
            Run("2026-12-28", "slot-a", "Remote", "auto-blocked", claimedAt),
        }, revision).Count == 0, "已有失败历史派发时自动批量 Claim 仍被拒绝");

        var manualRun = Run("2026-12-28", "slot-a", "Remote", "manual-rerun", claimedAt);
        var manualClaimed = store.TryClaimMany(new[] { manualRun }, revision, allowHistoricalRepeat: true);
        var afterManual = store.Read();
        Check(manualClaimed.Count == 1 && manualRun.Token == "manual-rerun"
            && afterManual.Runs.Count(run => run.Day == "2026-12-28" && run.SlotId == "slot-a"
                && run.ChannelId == "Remote") == 2,
            "已有失败历史派发时手动重发以新令牌追加登记");
        Check(afterManual.Runs.Any(run => run.Token == "old-run" && run.Status == "dispatch_failed")
            && afterManual.Runs.Any(run => run.Token == "manual-rerun" && run.Status == "claimed"),
            "手动重发保留旧记录并独立保存新记录");

        var beforeTokenReuse = File.ReadAllText(path);
        var reusedOldToken = Run("2026-12-28", "slot-b", "Local", "old-run", claimedAt);
        var reusedDifferentRequest = store.TryClaimMany(
            new[] { reusedOldToken }, revision, allowHistoricalRepeat: true);
        var retriedSameRequest = store.TryClaimMany(
            new[] { manualRun }, revision, allowHistoricalRepeat: true);
        Check(reusedDifferentRequest.Count == 0 && retriedSameRequest.Count == 0
            && File.ReadAllText(path) == beforeTokenReuse
            && store.Read().Runs.Count(run => run.Token is "old-run" or "manual-rerun") == 2,
            "手动重发复用已登记令牌时不同请求和同一请求重试均不追加记录");

        store.NoteBatch("manual-rerun", "manual-batch", "dispatched");
        store.NoteBatch("old-run", "old-batch", "dispatched");
        var writtenBack = store.Read();
        Check(writtenBack.Runs.Single(run => run.Token == "manual-rerun") is { BatchId: "manual-batch", Status: "dispatched" }
            && writtenBack.Runs.Single(run => run.Token == "old-run") is { BatchId: "old-batch", Status: "dispatched" },
            "新旧派发按各自令牌独立回写批次与状态");

        var batchFirst = Run("2026-12-28", "slot-a", "Remote", "manual-batch-first", claimedAt);
        var batchDuplicate = Run("2026-12-28", "SLOT-A", "remote", "manual-batch-duplicate", claimedAt);
        var batchOtherChannel = Run("2026-12-28", "slot-a", "Local", "manual-batch-local", claimedAt);
        var batchClaimed = store.TryClaimMany(
            new[] { batchFirst, batchDuplicate, batchOtherChannel }, revision, allowHistoricalRepeat: true);
        var afterBatch = store.Read();
        Check(batchClaimed.Count == 2
            && batchClaimed.Any(run => run.Token == "manual-batch-first")
            && batchClaimed.Any(run => run.Token == "manual-batch-local")
            && batchDuplicate.Token == "manual-batch-duplicate",
            "手动批次内同一时段与通道只登记一次，其他通道仍可登记");
        Check(afterBatch.Runs.Count(run => run.Day == "2026-12-28" && run.SlotId == "slot-a"
                && run.ChannelId.Equals("Remote", StringComparison.OrdinalIgnoreCase)) == 3
            && afterBatch.Runs.All(run => run.Token != "manual-batch-duplicate")
            && afterBatch.Runs.Any(run => run.Token == "manual-batch-local"),
            "手动批内重复项不落盘且不阻断其他通道");

        Check(store.Save(afterBatch, revision), "推进修订号用于手动重发冲突检查");
        var staleText = File.ReadAllText(path);
        var staleRun = Run("2026-12-28", "slot-a", "Remote", "stale-manual", claimedAt);
        var staleClaimed = store.TryClaimMany(new[] { staleRun }, revision, allowHistoricalRepeat: true);
        Check(staleClaimed.Count == 0 && staleRun.Token == "stale-manual"
            && File.ReadAllText(path) == staleText
            && new CalendarStore(path).Read().Runs.All(run => run.Token != "stale-manual"),
            "过期修订号的手动重发不写入任何记录");

        var wildcardPath = Path.Combine(directory, "wildcard.json");
        var wildcardStore = new CalendarStore(wildcardPath);
        Check(wildcardStore.Save(new CalendarDocument
        {
            Daily = { Slot("slot-b", "09:00", MakeQueue("Remote", "task-a")) },
        }, 0), "初始化旧通配记录测试日历");
        var import = wildcardStore.Read();
        import.Runs.Add(Run("2026-12-29", "*", "*", "legacy-wildcard", claimedAt, "legacy"));
        Check(wildcardStore.SaveImport(import, import.Revision), "准备旧版通配历史记录");
        var wildcardRevision = wildcardStore.Read().Revision;

        Check(wildcardStore.TryClaimMany(new[]
        {
            Run("2026-12-29", "slot-b", "remote", "auto-blocked-by-wildcard", claimedAt),
        }, wildcardRevision).Count == 0, "已有旧版通配记录时自动批量 Claim 仍被拒绝");

        var wildcardManualRun = Run("2026-12-29", "slot-b", "remote", "manual-after-wildcard", claimedAt);
        var wildcardManual = wildcardStore.TryClaimMany(
            new[] { wildcardManualRun }, wildcardRevision, allowHistoricalRepeat: true);
        var afterWildcardManual = wildcardStore.Read();
        Check(wildcardManual.Count == 1 && wildcardManual[0].Token == "manual-after-wildcard"
            && afterWildcardManual.Runs.Any(run => run.Token == "legacy-wildcard" && run.SlotId == "*")
            && afterWildcardManual.Runs.Any(run => run.Token == "manual-after-wildcard"
                && run.SlotId == "slot-b" && run.ChannelId == "remote"),
            "旧版通配记录允许手动重发并保留历史");
    }
    finally
    {
        DeleteTempDir(directory);
    }
}

// 迁移导入保存：普通 Save 不变，SaveImport 只合入双*历史并同步内存 Runs。
{
    var directory = NewTempDir("save-import");
    try
    {
        var path = Path.Combine(directory, "daily_orchestration.v2.json");
        var store = new CalendarStore(path);
        Check(store.Save(new CalendarDocument
        {
            Daily = { Slot("slot-a", "08:00", MakeQueue("Remote", "task-a")) },
        }, 0), "初始化迁移导入测试日历");
        var revision = store.Read().Revision;

        var normalDoc = store.Read();
        normalDoc.Runs.Add(Run("2026-12-28", "*", "*", "normal-day28", claimedAt, "legacy"));
        normalDoc.Runs.Add(Run("2026-12-28", "*", "*", "normal-day28-dup", claimedAt, "legacy"));
        normalDoc.Runs.Add(Run("2026-12-29", "*", "*", "normal-day29", claimedAt, "legacy"));
        normalDoc.Runs.Add(Run("2026-12-30", "slot-a", "Remote", "normal-plain", claimedAt));
        Check(store.Save(normalDoc, revision), "普通 Save 保存成功");
        var afterNormal = store.Read();
        Check(afterNormal.Revision == revision + 1 && afterNormal.Runs.Count == 0,
            "普通 Save 不引入未登记的迁移历史");
        Check(normalDoc.Revision == afterNormal.Revision && normalDoc.Runs.Count == 0,
            "普通 Save 成功后内存 Runs 与实际写入同步");

        var importDoc = store.Read();
        importDoc.Runs.Add(Run("2026-12-28", "*", "*", "import-day28", claimedAt, "legacy"));
        importDoc.Runs.Add(Run("2026-12-28", "*", "*", "import-day28-dup", claimedAt, "legacy"));
        importDoc.Runs.Add(Run("2026-12-29", "*", "*", "import-day29", claimedAt, "legacy"));
        importDoc.Runs.Add(Run("2026-12-30", "slot-a", "Remote", "import-normal", claimedAt));
        importDoc.Runs.Add(Run("2026-12-31", "*", "Remote", "import-single-star", claimedAt, "legacy"));
        var beforeImport = store.Read().Revision;
        Check(store.SaveImport(importDoc, beforeImport), "SaveImport 合入双*迁移历史");
        var afterImport = store.Read();
        var afterImportTokens = afterImport.Runs.Select(run => run.Token)
            .ToHashSet(StringComparer.Ordinal);
        var importDocTokens = importDoc.Runs.Select(run => run.Token)
            .ToHashSet(StringComparer.Ordinal);
        Check(afterImport.Revision == beforeImport + 1
            && afterImport.Runs.Count == 2
            && afterImportTokens.SetEquals(new[] { "import-day28", "import-day29" })
            && afterImport.Runs.All(run => run.SlotId == "*" && run.ChannelId == "*"),
            "SaveImport 只为尚未登记旧占用的日期合入双*记录");
        Check(importDoc.Revision == afterImport.Revision
            && importDoc.Runs.Count == 2
            && importDocTokens.SetEquals(afterImportTokens),
            "SaveImport 成功后内存 Runs 与实际写入同步");

        var repeatImport = store.Read();
        repeatImport.Runs.Add(Run("2026-12-28", "*", "*", "repeat-skip-day28", claimedAt, "legacy"));
        repeatImport.Runs.Add(Run("2026-12-30", "*", "*", "repeat-new-day30", claimedAt, "legacy"));
        repeatImport.Runs.Add(Run("2026-12-30", "*", "*", "repeat-dup-day30", claimedAt, "legacy"));
        repeatImport.Runs.Add(Run("2026-12-31", "slot-a", "Remote", "repeat-normal", claimedAt));
        Check(store.SaveImport(repeatImport, afterImport.Revision), "重复调用 SaveImport 合并新增旧日期");
        var afterRepeat = store.Read();
        var repeatTokens = afterRepeat.Runs.Select(run => run.Token).ToHashSet(StringComparer.Ordinal);
        Check(afterRepeat.Runs.Count == 3
            && repeatTokens.SetEquals(new[]
            {
                "import-day28",
                "import-day29",
                "repeat-new-day30",
            })
            && afterRepeat.Runs.All(run => run.Day != "2026-12-28" || run.Token == "import-day28")
            && afterRepeat.Runs.All(run => run.Day != "2026-12-30" || run.Token == "repeat-new-day30"),
            "重复导入不重复登记同日双*历史或普通记录");
        Check(repeatImport.Revision == afterRepeat.Revision
            && repeatImport.Runs.Count == 3
            && repeatImport.Runs.Any(run => run.Token == "repeat-new-day30"),
            "重复 SaveImport 后内存 Runs 同步实际结果");

        var migratedImport = store.Read();
        migratedImport.Migrated = true;
        migratedImport.Runs.Add(Run("2026-12-28", "*", "*", "migrated-dup", claimedAt, "legacy"));
        migratedImport.Runs.Add(Run("2026-12-31", "*", "*", "migrated-new-31", claimedAt, "legacy"));
        migratedImport.Runs.Add(Run("2026-12-31", "*", "*", "migrated-dup-31", claimedAt, "legacy"));
        Check(store.SaveImport(migratedImport, afterRepeat.Revision),
            "SaveImport 在迁移标记已设置时合并新增双*历史");
        var afterMigratedImport = store.Read();
        Check(afterMigratedImport.Migrated
            && afterMigratedImport.Runs.Count == 4
            && afterMigratedImport.Runs.Any(run => run.Token == "migrated-new-31")
            && afterMigratedImport.Runs.All(run =>
                run.Token != "migrated-dup" && run.Token != "migrated-dup-31"),
            "已迁移导入只登记尚未存在的双*日期");
        Check(migratedImport.Migrated
            && migratedImport.Runs.Count == 4
            && migratedImport.Runs.Any(run => run.Token == "migrated-new-31"),
            "SaveImport 同步内存迁移标记与 Runs");

        var alreadyMigratedImport = store.Read();
        alreadyMigratedImport.Runs.Add(Run("2027-01-01", "*", "*", "post-migrated-new", claimedAt, "legacy"));
        alreadyMigratedImport.Runs.Add(Run("2026-12-28", "*", "*", "post-migrated-dup", claimedAt, "legacy"));
        alreadyMigratedImport.Runs.Add(Run("2027-01-02", "slot-a", "Remote", "post-migrated-normal", claimedAt));
        Check(store.SaveImport(alreadyMigratedImport, afterMigratedImport.Revision),
            "已迁移文档继续 SaveImport 合入新的双*历史");
        var afterPostImport = store.Read();
        Check(afterPostImport.Migrated
            && afterPostImport.Runs.Count == 5
            && afterPostImport.Runs.Any(run => run.Token == "post-migrated-new")
            && afterPostImport.Runs.All(run =>
                run.Token != "post-migrated-dup" && run.Token != "post-migrated-normal")
            && alreadyMigratedImport.Runs.Count == 5,
            "已迁移后 SaveImport 只登记新增双*日期并同步内存 Runs");
    }
    finally
    {
        DeleteTempDir(directory);
    }
}

// 编辑器：跨通道移动撤销、20 步上限、继承/休息/恢复。
{
    var directory = NewTempDir("editor");
    try
    {
        var path = Path.Combine(directory, "daily_orchestration.v2.json");
        var store = new CalendarStore(path);
        var editor = new CalendarEditor(store);

        Check(!editor.IsDirty && !editor.CanUndo && editor.IsInherited("w2")
            && editor.SourceKey("w2") == "daily",
            "新编辑器从空文档加载且星期继承每日");

        editor.Edit("daily", slots =>
        {
            slots.Add(Slot("s1", "08:00",
                MakeQueue("", "task-a", "task-a", "task-b"),
                MakeQueue("remote", "task-c")));
            slots.Add(Slot("s2", "20:00", MakeQueue("remote", "task-b")));
        });
        var normalized = editor.Slots("daily");
        Check(normalized[0].Queues[0].Entries.Select(entry => entry.TaskId)
                .SequenceEqual(new[] { "task-a", "task-b" }),
            "编辑同一队列时任务去重且保序");
        Check(FindQueue(normalized[1], "remote")!.Entries.Single().TaskId == "task-b",
            "同一任务可跨时段复用");
        Check(editor.IsDirty && editor.CanUndo, "编辑生成草稿与撤销记录");

        var detached = editor.Slots("daily");
        detached[0].Queues[0].Entries[0].TaskId = "mutated";
        Check(editor.Document.Daily[0].Queues[0].Entries[0].TaskId == "task-a",
            "Slots 返回与编辑器文档隔离的副本");

        var beforeMove = Shape(editor.Slots("daily"));
        editor.Edit("daily", slots =>
        {
            var local = FindQueue(slots[0], "")!;
            var remote = FindQueue(slots[0], "remote")!;
            var moved = local.Entries.Single(entry => entry.TaskId == "task-b");
            local.Entries.Remove(moved);
            remote.Entries.Add(moved);
        });
        var moved = editor.Slots("daily");
        Check(FindQueue(moved[0], "")!.Entries.Select(entry => entry.TaskId)
                .SequenceEqual(new[] { "task-a" }),
            "跨通道移动从源队列移除任务");
        Check(FindQueue(moved[0], "remote")!.Entries.Select(entry => entry.TaskId)
                .SequenceEqual(new[] { "task-c", "task-b" }),
            "跨通道移动保持目标队列顺序");
        Check(FindQueue(moved[1], "remote")!.Entries.Single().TaskId == "task-b",
            "移动一个时段的引用不影响其他时段复用");
        Check(editor.Undo() == "daily" && Shape(editor.Slots("daily")) == beforeMove,
            "撤销跨通道移动恢复原通道与顺序");

        editor.Reload();
        for (var index = 1; index <= 21; index++)
        {
            var slotId = $"undo-{index}";
            editor.Edit("daily", slots => slots.Add(Slot(slotId)));
        }
        for (var index = 0; index < 20; index++) editor.Undo();
        Check(editor.Document.Daily.Count == 1 && editor.Document.Daily[0].Id == "undo-1"
            && !editor.CanUndo,
            "撤销最多保留最近 20 步");
        editor.Reload();

        editor.Edit("daily", slots =>
            slots.Add(Slot("daily-1", "08:00", MakeQueue("", "task-a"))));
        Check(editor.IsInherited("w2") && Shape(editor.Slots("w2")) == Shape(editor.Slots("daily")),
            "未设置星期返回每日继承内容");
        editor.Edit("w2", slots => slots.Clear());
        Check(!editor.IsInherited("w2") && editor.SourceKey("w2") == "w2"
            && editor.Slots("w2").Count == 0,
            "清空继承内容生成显式休息覆盖");
        Check(editor.Slots("daily").Count == 1, "星期休息不改动每日规则");
        editor.Save();

        var saved = store.Read();
        Check(saved.Revision == 1 && saved.Daily.Count == 1
            && saved.Week.TryGetValue(2, out var savedRest) && savedRest.Count == 0,
            "每日规则与星期休息一次保存");
        Check(saved.Resolve(wednesday).Count == 0
            && saved.Resolve(thursday).Single().Id == "daily-1",
            "保存后星期休息不回落而其他星期继续继承");
        Check(!editor.IsDirty && !editor.CanUndo, "保存后清除脏状态与撤销历史");

        editor.Edit("w2", slots =>
            slots.Add(Slot("wed-1", "19:00", MakeQueue("remote", "task-b"))));
        editor.Save();
        Check(store.Read().Resolve(wednesday).Single().Id == "wed-1",
            "每周覆盖只替换选中星期");
        editor.Restore("w2");
        Check(editor.IsInherited("w2") && Shape(editor.Slots("w2")) == Shape(editor.Slots("daily")),
            "恢复继承后重新返回每日内容");
        editor.Save();
        Check(store.Read().Resolve(wednesday).Single().Id == "daily-1",
            "每周恢复继承持久化");

        var dateKey = "2026-12-30";
        editor.Edit(dateKey, slots => slots.Clear());
        editor.Save();
        Check(store.Read().Resolve(wednesday).Count == 0
            && store.Read().Resolve(thursday).Count == 1,
            "指定日期可单独休息且不影响其他日期");
        editor.Restore(dateKey);
        editor.Save();
        Check(store.Read().Resolve(wednesday).Single().Id == "daily-1",
            "指定日期恢复继承");
        Expect<InvalidOperationException>(() => editor.Restore("daily"),
            "每日循环没有可恢复的继承来源");
    }
    finally
    {
        DeleteTempDir(directory);
    }
}

// 任务库刷新：有草稿时保留加载修订，保存仍可三方合并；无草稿时直接采用最新版本。
{
    var directory = NewTempDir("refresh-library");
    try
    {
        var path = Path.Combine(directory, "daily_orchestration.v2.json");
        var store = new CalendarStore(path);
        Check(store.Save(new CalendarDocument
        {
            Library = { Definition("task-a", "任务A") },
            Daily = { Slot("daily-old", "08:00", MakeQueue("", "task-a")) },
        }, 0), "初始化任务库刷新测试日历");
        var loadedRevision = store.Read().Revision;
        var editor = new CalendarEditor(store);
        editor.Edit("w1", slots =>
        {
            slots.Clear();
            slots.Add(Slot("local-week", "21:00", MakeQueue("remote", "task-b")));
        });
        Check(editor.IsDirty && editor.Document.Revision == loadedRevision,
            "编辑器准备未保存排期草稿");

        var remoteEditor = new CalendarEditor(store);
        remoteEditor.Edit("daily", slots => slots[0].Id = "daily-remote");
        remoteEditor.Update(document => document.Library.Add(Definition("task-remote", "远端任务")));
        remoteEditor.Save();
        var remoteRevision = new CalendarStore(path).Read().Revision;
        Check(remoteRevision == loadedRevision + 1, "外部编辑器保存远端排期与任务库");

        editor.RefreshLibrary();
        Check(editor.Document.Revision == loadedRevision && editor.Document.Revision != remoteRevision,
            "有未保存草稿时 RefreshLibrary 不提升到未加载排期的版本");
        Check(editor.IsDirty && editor.Slots("w1").Single().Id == "local-week",
            "RefreshLibrary 保留未保存排期草稿");
        Check(editor.Document.Daily.Single().Id == "daily-old",
            "RefreshLibrary 不替换尚未加载的远端排期基线");
        Check(editor.Document.Library.Any(item => item.Id == "task-a")
            && editor.Document.Library.Any(item => item.Id == "task-remote"),
            "RefreshLibrary 合入远端任务库");

        editor.Save();
        var merged = new CalendarStore(path).Read();
        Check(merged.Revision == remoteRevision + 1
            && merged.Daily.Single().Id == "daily-remote"
            && merged.Week[1].Single().Id == "local-week"
            && merged.Library.Any(item => item.Id == "task-remote"),
            "RefreshLibrary 后保存合并双方排期与任务库改动");

        var undoEditor = new CalendarEditor(store);
        undoEditor.Edit("w2", slots =>
        {
            slots.Clear();
            slots.Add(Slot("local-w2", "22:00", MakeQueue("remote", "task-b")));
        });
        var undoLoadedRevision = undoEditor.Document.Revision;
        var laterEditor = new CalendarEditor(store);
        laterEditor.Edit("daily", slots => slots[0].Time = "10:00");
        laterEditor.Save();
        undoEditor.RefreshLibrary();
        Check(undoEditor.Document.Revision == undoLoadedRevision,
            "RefreshLibrary 在未保存草稿下保留撤销基线版本");
        Check(undoEditor.Undo() == "w2" && undoEditor.Document.Revision == undoLoadedRevision
            && !undoEditor.IsDirty,
            "RefreshLibrary 后撤销不跳转到未加载排期的版本");

        var cleanEditor = new CalendarEditor(store);
        var external = new CalendarStore(path);
        var next = external.Read();
        next.Daily[0].Time = "11:30";
        Check(external.Save(next, next.Revision), "外部保存新的排期版本");
        var latestRevision = external.Read().Revision;
        cleanEditor.RefreshLibrary();
        Check(cleanEditor.Document.Revision == latestRevision
            && cleanEditor.Document.Daily.Single().Time == "11:30",
            "无草稿时 RefreshLibrary 采用最新修订与排期");
    }
    finally
    {
        DeleteTempDir(directory);
    }
}

// 编辑器冲突：保留草稿、撤销后采用远端、不同规则自动合并、任务库冲突。
{
    var directory = NewTempDir("conflicts");
    try
    {
        var path = Path.Combine(directory, "daily_orchestration.v2.json");
        var store = new CalendarStore(path);
        var first = new CalendarEditor(store);
        var second = new CalendarEditor(store);
        first.Edit("daily", slots => slots.Add(Slot("a")));
        second.Edit("daily", slots => slots.Add(Slot("b")));
        first.Save();

        var conflict = Expect<InvalidOperationException>(() => second.Save(),
            "同一规则并发保存报告冲突");
        Check(conflict.Message.Contains("冲突", StringComparison.Ordinal),
            "冲突消息说明保存冲突原因");
        Check(new CalendarStore(path).Read().Daily.Single().Id == "a",
            "规则冲突时不覆盖已保存内容");
        Check(second.IsDirty && second.Slots("daily").Single().Id == "b",
            "规则冲突保留本地草稿");
        Check(second.Undo() == "daily" && second.Slots("daily").Count == 0,
            "规则冲突后可撤销本地修改");
        second.Save();
        Check(new CalendarStore(path).Read().Daily.Single().Id == "a"
            && second.Slots("daily").Single().Id == "a" && !second.IsDirty,
            "撤销冲突草稿后采用远端版本");

        var left = new CalendarEditor(store);
        var right = new CalendarEditor(store);
        left.Edit("daily", slots => slots[0].Time = "09:00");
        right.Edit("w1", slots =>
        {
            slots.Clear();
            slots.Add(Slot("tue-1", "21:00", MakeQueue("remote", "task-b")));
        });
        left.Save();
        right.Save();
        var merged = new CalendarStore(path).Read();
        Check(merged.Daily.Single().Time == "09:00"
            && merged.Week[1].Single().Id == "tue-1",
            "不同规则的并发保存自动合并");

        var libraryLeft = new CalendarEditor(store);
        var libraryRight = new CalendarEditor(store);
        libraryLeft.Update(document => document.Library.Add(Definition("task-x", "左侧")));
        libraryRight.Update(document => document.Library.Add(Definition("task-x", "右侧")));
        libraryLeft.Save();
        Expect<InvalidOperationException>(() => libraryRight.Save(),
            "任务库同 ID 并发修改报告冲突");
        Check(new CalendarStore(path).Read().Library.Single().Task.Name == "左侧",
            "任务库冲突不覆盖已保存定义");
        Check(libraryRight.Document.Library.Single().Task.Name == "右侧",
            "任务库冲突保留本地草稿");
        libraryRight.Reload();
        Check(libraryRight.Document.Library.Single().Task.Name == "左侧",
            "任务库重新载入采用远端定义");
    }
    finally
    {
        DeleteTempDir(directory);
    }
}

// 任务库会话：草稿隔离、新建/复制、跨通道引用替换、删除保护与定义冲突。
{
    var directory = NewTempDir("library");
    try
    {
        var path = Path.Combine(directory, "daily_orchestration.v2.json");
        var store = new CalendarStore(path);
        var seed = new CalendarDocument
        {
            Library =
            {
                Definition("task-a", "日常"),
                Definition("task-b", "备用"),
            },
            Daily =
            {
                Slot("s1", null,
                    MakeQueue("", "task-a"),
                    MakeQueue("remote", "task-a")),
                Slot("s2", null, MakeQueue("remote", "task-a")),
            },
        };
        Check(store.Save(seed, 0), "初始化带跨通道与跨时段引用的任务库");

        var session = new TaskLibrarySession(store);
        session.Select("task-a");
        Check(session.Draft?.Name == "日常" && !session.IsDirty,
            "选择任务加载独立草稿");
        session.Draft!.Name = "日常改";
        Check(session.IsDirty
            && session.Document.Library.Single(item => item.Id == "task-a").Task.Name == "日常",
            "未保存草稿不修改任务库文档");
        session.Discard();
        Check(session.Draft?.Name == "日常" && !session.IsDirty,
            "放弃草稿恢复保存版本");

        session.Create(new TaskConfig
        {
            Name = "新任务",
            ScriptPath = "new.exe",
            ChannelId = "remote",
            Order = 7,
            ConcurrentGroup = "group",
            Enabled = false,
        });
        Check(session.IsNew && session.Draft is not null
            && session.Draft.ChannelId == "" && session.Draft.Order == 1
            && session.Draft.ConcurrentGroup == "" && session.Draft.Enabled,
            "任务库新建清除运行通道、顺序、并发组并启用任务");
        session.Save();
        var createdDefinition = new CalendarStore(path).Read()
            .Library.Single(item => item.Id == session.SelectedId);
        Check(createdDefinition.Version == 1 && createdDefinition.Task.Name == "新任务"
            && createdDefinition.Task.ScriptPath == "new.exe"
            && createdDefinition.Task.ChannelId == "",
            "新任务保存为版本 1 的独立任务定义");

        session.Select("task-a");
        session.Duplicate();
        Check(session.IsNew && session.Draft?.Name == "日常（副本）",
            "复制任务生成独立草稿与副本名称");
        session.Save();
        var afterDuplicate = new CalendarStore(path).Read();
        Check(afterDuplicate.Library.Count == 4
            && afterDuplicate.Library.Count(item => item.Task.Name == "日常（副本）") == 1,
            "复制任务保存为不复制排期的新定义");

        session.Archive("task-a", true);
        Check(new CalendarStore(path).Read().Library.Single(item => item.Id == "task-a").Archived,
            "被引用任务可归档并保留引用");
        Expect<InvalidOperationException>(() => session.Delete("task-a"),
            "被排期引用的任务禁止删除");
        session.ReplaceReferences("task-a", "task-b");
        var replaced = new CalendarStore(path).Read();
        var referencedTaskIds = replaced.Daily
            .SelectMany(slot => slot.Queues)
            .SelectMany(queue => queue.Entries)
            .Select(entry => entry.TaskId)
            .ToList();
        Check(referencedTaskIds.Count == 3
            && referencedTaskIds.All(taskId => taskId == "task-b"),
            "替换引用覆盖跨通道与跨时段的全部队列");
        session.Delete("task-a");
        Check(new CalendarStore(path).Read().Library.All(item => item.Id != "task-a"),
            "无引用任务删除后持久化");

        var firstSession = new TaskLibrarySession(store);
        var secondSession = new TaskLibrarySession(store);
        firstSession.Select("task-b");
        firstSession.Draft!.Name = "备用-1";
        secondSession.Select("task-b");
        secondSession.Draft!.Name = "备用-2";
        firstSession.Save();
        Expect<InvalidOperationException>(() => secondSession.Save(),
            "任务定义并发修改报告冲突");
        Check(secondSession.IsDirty && secondSession.Draft!.Name == "备用-2",
            "任务定义冲突保留本地草稿");
        secondSession.Reload();
        Check(secondSession.Draft!.Name == "备用-1" && !secondSession.IsDirty,
            "任务定义重新载入采用远端版本");
    }
    finally
    {
        DeleteTempDir(directory);
    }
}

// 旧 MAS 兼容：只按三个兼容字段判定，原值、顺序、通道和启用状态在保存/加载/复制后保持。
{
    var directory = NewTempDir("legacy-mas-compat");
    try
    {
        var path = Path.Combine(directory, "daily_orchestration.v2.json");
        var store = new CalendarStore(path);
        const string plugin = "auto-mas-legacy-adapter";
        const string hash = "legacy-community-hash";
        const string profile = "  opaque-DPAPI-ciphertext-旧任务  ";
        var legacy = new TaskConfig
        {
            Name = "旧插件任务",
            Enabled = false,
            MasPlugin = plugin,
            MasCommunityHash = hash,
            MasProfileJson = profile,
            ChannelId = "remote-channel",
            Order = 4,
            ScopeOrder = 2,
            ScriptPath = @"C:\Tools\AUTO-MAS.exe",
        };
        var ordinaryAutoMas = new TaskConfig
        {
            Name = "普通 AUTO-MAS 脚本",
            Enabled = true,
            ScriptPath = @"C:\Tools\AUTO-MAS.exe",
            ChannelId = "remote-channel",
            Order = 5,
        };

        Check(TaskCompatibilityGuard.IsLegacyMasTask(legacy), "三个兼容字段非空时识别为旧任务");
        Check(!TaskCompatibilityGuard.IsLegacyMasTask(ordinaryAutoMas),
            "普通 AUTO-MAS.exe 任务不按名称或路径猜测为旧任务");
        Check(TaskCompatibilityGuard.IsLegacyMasTask(new TaskConfig { MasCommunityHash = "h" }) &&
              TaskCompatibilityGuard.IsLegacyMasTask(new TaskConfig { MasProfileJson = "p" }) &&
              TaskCompatibilityGuard.IsLegacyMasTask(new TaskConfig { MasPlugin = "   " }) &&
              !TaskCompatibilityGuard.IsLegacyMasTask(new TaskConfig { MasPlugin = "" }),
            "旧任务判定只看三个兼容字段，空白原值仍按非空旧字段处理");
        Check(!TaskCompatibilityGuard.ReasonFor(legacy).Contains(profile, StringComparison.Ordinal) &&
              !TaskCompatibilityGuard.ReasonFor(legacy).Contains(plugin, StringComparison.Ordinal) &&
              TaskCompatibilityGuard.ReasonFor(legacy).Contains("已移除的 MAS 功能", StringComparison.Ordinal),
            "通用拒绝原因只包含任务名，不泄露兼容字段正文");

        var clone = legacy.Clone();
        clone.Sanitize(1);
        Check(clone.MasPlugin == plugin && clone.MasCommunityHash == hash &&
              clone.MasProfileJson == profile && clone.Order == 4 && clone.ScopeOrder == 2 &&
              clone.ChannelId == "remote-channel" && !clone.Enabled && clone.IsLegacyMasTask,
            "克隆与 Sanitize 逐字保留旧任务兼容字段、顺序、通道和启用状态");

        var document = new CalendarDocument
        {
            Library =
            {
                new TaskDefinition { Id = "legacy-task", Task = legacy.Clone(), Version = 3 },
                new TaskDefinition { Id = "ordinary-task", Task = ordinaryAutoMas.Clone(), Version = 1 },
            },
            Daily =
            {
                Slot("legacy-slot", "08:00",
                    MakeQueue("remote-channel", "legacy-task", "ordinary-task")),
            },
        };
        Check(store.Save(document, 0), "保存含旧任务的任务库与排期");
        var reloaded = new CalendarStore(path).Read();
        var savedLegacy = reloaded.Library.Single(item => item.Id == "legacy-task");
        Check(savedLegacy.Task.MasPlugin == plugin && savedLegacy.Task.MasCommunityHash == hash &&
              savedLegacy.Task.MasProfileJson == profile && savedLegacy.Task.Order == 4 &&
              savedLegacy.Task.ChannelId == "remote-channel" &&
              !savedLegacy.Task.Enabled && savedLegacy.Version == 3,
            "保存并重新加载后逐字保留旧任务兼容字段、顺序、通道和启用状态");
        Check(reloaded.Library.Select(item => item.Id).SequenceEqual(new[] { "legacy-task", "ordinary-task" }) &&
              reloaded.Daily[0].Queues[0].Entries.Select(entry => entry.TaskId)
                  .SequenceEqual(new[] { "legacy-task", "ordinary-task" }),
            "旧任务在任务库与日历引用中的顺序保持原值");

        Check(TaskCompatibilityGuard.FirstEnabledIssue(new[] { savedLegacy.Task, ordinaryAutoMas }) is null,
            "停用的旧任务不阻止同批普通任务");
        var enabledLegacy = savedLegacy.Task.Clone();
        enabledLegacy.Enabled = true;
        enabledLegacy.McpTaskId = "mcp-legacy";
        var issue = TaskCompatibilityGuard.FirstEnabledIssue(new[] { ordinaryAutoMas, enabledLegacy });
        Check(issue is { TaskId: "mcp-legacy" } &&
              issue.Reason == TaskCompatibilityGuard.ReasonFor(enabledLegacy) &&
              !issue.Reason.Contains(profile, StringComparison.Ordinal),
            "批次检查返回启用的旧任务稳定 ID 和通用原因，不携带配置正文");

        var disabledFinishLegacy = savedLegacy.Task.Clone();
        disabledFinishLegacy.Enabled = false;
        disabledFinishLegacy.TaskKind = TaskKinds.Finish;
        disabledFinishLegacy.McpTaskId = "mcp-legacy-finish";
        var ordinaryDisabledFinish = new TaskConfig
        {
            Name = "停用普通收尾",
            Enabled = false,
            TaskKind = TaskKinds.Finish,
        };
        Check(TaskCompatibilityGuard.IsEffectivelyEnabled(disabledFinishLegacy) &&
              TaskCompatibilityGuard.IsEffectivelyEnabled(ordinaryDisabledFinish) &&
              !TaskCompatibilityGuard.IsEffectivelyEnabled(savedLegacy.Task),
            "未清理的停用收尾任务沿用恒启用语义，普通停用脚本保持停用");
        var finishIssue = TaskCompatibilityGuard.FirstEnabledIssue(
            new[] { ordinaryAutoMas, disabledFinishLegacy });
        Check(finishIssue is { TaskId: "mcp-legacy-finish" } &&
              finishIssue.Reason == TaskCompatibilityGuard.ReasonFor(disabledFinishLegacy) &&
              TaskCompatibilityGuard.EnabledIssues(new[] { disabledFinishLegacy }).Count == 1 &&
              TaskCompatibilityGuard.HasRunnableOrBlockedTask(new[] { disabledFinishLegacy }),
            "未清理的停用收尾旧任务在批次检查中仍被识别，不会静默跳过");
        var ordinaryDisabledScript = new TaskConfig
        {
            Name = "停用普通脚本",
            Enabled = false,
            ScriptPath = "ordinary.exe",
        };
        Check(!TaskCompatibilityGuard.IsEffectivelyEnabled(ordinaryDisabledScript) &&
              TaskCompatibilityGuard.FirstEnabledIssue(new[] { ordinaryDisabledScript, ordinaryAutoMas }) is null &&
              TaskCompatibilityGuard.HasRunnableOrBlockedTask(new[] { ordinaryAutoMas }),
            "普通停用脚本仍保持停用且不阻断普通任务");

        var session = new TaskLibrarySession(store);
        session.Select("legacy-task");
        Check(session.Draft is { Enabled: false } &&
              session.Draft.MasPlugin == plugin && session.Draft.MasCommunityHash == hash &&
              session.Draft.MasProfileJson == profile && session.Draft.IsLegacyMasTask,
            "任务库加载旧任务时保留原启用状态和兼容字段");
        session.Duplicate();
        Check(session.IsNew && session.Draft is { Enabled: false } &&
              session.Draft.MasPlugin == plugin && session.Draft.MasCommunityHash == hash &&
              session.Draft.MasProfileJson == profile && session.Draft.Name == "旧插件任务（副本）",
            "复制旧任务得到停用副本并保留兼容字段");
        session.Save();
        var duplicateId = session.SelectedId;
        var savedDuplicate = new CalendarStore(path).Read().Library.Single(item => item.Id == duplicateId);
        Check(!savedDuplicate.Task.Enabled && savedDuplicate.Task.MasPlugin == plugin &&
              savedDuplicate.Task.MasCommunityHash == hash && savedDuplicate.Task.MasProfileJson == profile &&
              new CalendarStore(path).Read().Library.Single(item => item.Id == "legacy-task").Task.MasProfileJson == profile,
            "旧任务副本保存后仍停用且兼容字段不变，原任务不受影响");

        session.Select("ordinary-task");
        session.Duplicate();
        Check(session.Draft is { Enabled: true } && !session.Draft.IsLegacyMasTask,
            "复制普通任务仍按原行为启用");
    }
    finally
    {
        DeleteTempDir(directory);
    }
}

// Header targeting is read-only. Readiness includes claim history from the dispatch preview.
{
    var date = new DateOnly(2026, 12, 25);
    var eligible = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "late", "early", "manual" };
    var doc = new CalendarDocument { Daily = new() { Slot("late", "21:00"), Slot("early", "08:00"), Slot("manual") } };
    string? Pick(string? selection = null) => CalendarHeaderTarget.Choose(doc, date, selection,
        s => (eligible.Contains(s.Id) ? 1 : 0, "模拟已派发或未就绪")).Slot?.Id;
    Check(Pick("late") == "late", "今日指定日期使用选中时段而不是手动默认值");
    Check(Pick("missing") is null && Pick("") is null, "选中时段失效不得改派其他时段");
    Check(Pick() == "manual", "其他页面优先手动时段，不取列表第一项");
    eligible.Remove("manual");
    Check(Pick() is null, "手动时段无可派发通道，不能推进到定时时段");
    doc.Daily.RemoveAt(2);
    Check(Pick() == "early", "没有手动时段时按时钟顺序取首个就绪时段");
    eligible.Remove("early");
    Check(Pick() == "late" && Pick("early") is null, "默认跳过已派发时段，显式选择不跳转");
    eligible.Clear();
    Check(Pick() is null, "全部派发后重复点击不启动");
    doc.Daily.Add(Slot("LATE"));
    eligible.Add("late");
    Check(Pick("late") is null, "大小写重复时段 ID 不可调度");
    doc.Days["2026-12-25"] = new();
    Check(Pick() is null, "显式休息日不得退回每日模板");
}

// Manual header execution sources are independent of the currently edited page.
{
    var day = new DateOnly(2026, 12, 26); // Saturday: w5
    var doc = new CalendarDocument
    {
        Daily = new() { Slot("same-id", null, MakeQueue("zdh", "daily-task")) },
        Week = new() { [5] = new() { Slot("same-id", null, MakeQueue("zdh", "week-task")) } },
        Days = new() { ["2026-12-26"] = new() { Slot("same-id", null, MakeQueue("zdh", "date-task")) } },
    };
    CalendarSlot? Pick(CalendarExecutionScope scope, string? selection = null,
        Func<CalendarSlot, (int Ready, string Message)>? preview = null) =>
        CalendarHeaderTarget.Choose(doc, day, selection, preview ?? (_ => (1, "")), executionScope: scope).Slot;
    static string? TaskAt(CalendarSlot? slot) => slot?.Queues[0].Entries[0].TaskId;

    Check(TaskAt(Pick(CalendarExecutionScope.Date)) == "date-task", "指定日期使用当天有效规则");
    Check(TaskAt(Pick(CalendarExecutionScope.Weekly)) == "week-task", "每周手动执行忽略指定日期覆盖");
    Check(TaskAt(Pick(CalendarExecutionScope.Daily)) == "daily-task", "每日手动执行忽略指定日期和星期覆盖");
    Check(TaskAt(doc.Resolve(day).Single()) == "date-task", "原自动与页面解析优先级不变");
    foreach (var scope in new[] { CalendarExecutionScope.Date, CalendarExecutionScope.Weekly, CalendarExecutionScope.Daily })
    {
        var chosen = Pick(scope)!;
        Check(TaskAt(chosen) == TaskAt(doc.ResolveForExecution(day, scope).Single()), $"模式 {scope} 的最终时段解析与预检一致");
        chosen.Queues[0].Entries[0].Enabled = false;
        Check(doc.ResolveForExecution(day, scope).Single().Queues[0].Entries[0].Enabled, $"模式 {scope} 解析不修改规则");
    }
    var claim = new CalendarRun { Day = "2026-12-26", SlotId = "same-id", ChannelId = "zdh" };
    Check(Pick(CalendarExecutionScope.Daily, preview: s =>
        (CalendarStore.IsOccupied(new[] { claim }, new CalendarRun { Day = claim.Day, SlotId = s.Id, ChannelId = "zdh" }) ? 0 : 1, "已派发")) is null,
        "同一稳定时段与通道已派发时换执行来源也不能重发");
    doc.Days["2026-12-26"].Clear();
    Check(Pick(CalendarExecutionScope.Date) is null && TaskAt(Pick(CalendarExecutionScope.Weekly)) == "week-task",
        "指定日期明确休息不继承；显式星期来源仍可使用");
    doc.Week[5].Clear();
    Check(Pick(CalendarExecutionScope.Weekly) is null && TaskAt(Pick(CalendarExecutionScope.Daily)) == "daily-task",
        "星期明确休息不继承；每日来源独立");
    doc.Week.Remove(5);
    Check(TaskAt(Pick(CalendarExecutionScope.Weekly)) == "daily-task", "缺星期设置才继承每日");
    doc.Days.Remove("2026-12-26");
    Check(TaskAt(Pick(CalendarExecutionScope.Date)) == "daily-task", "缺日期设置仍按原日期继承链");
    Check(Pick(CalendarExecutionScope.Weekly, "wrong-slot") is null, "选中来源未找到时段不回退其他来源");
    Expect<ArgumentOutOfRangeException>(() => doc.ResolveForExecution(day, (CalendarExecutionScope)999), "未知执行来源拒绝解析");
}

// Fake connector / gateway readiness: no command may be authorized before the
// handshake or after cancellation. The existing claim tests cover duplicate tokens.
{
    Check(CalendarChannelPreparation.CanPrepare(ChannelLaunchPolicy.CalendarConnect, false) &&
        !CalendarChannelPreparation.CanPrepare(ChannelLaunchPolicy.OnlineOnly, false) &&
        CalendarChannelPreparation.CanPrepare(ChannelLaunchPolicy.OnlineOnly, true),
        "仅显式顶栏策略将离线通道计入候选");
    var online = false;
    StartupFailure? issue = null;
    var connects = 0;
    var waits = 0;
    var writes = 0;
    async Task<StartupFailure?> Launch(Func<Task<string?>> start, Func<Task<bool>> wait)
    {
        var failure = await CalendarChannelPreparation.PrepareAsync(() => issue, () => online,
            async () => { connects++; return await start(); },
            async () => { waits++; Check(writes == 0, "握手之前未下发"); return await wait(); });
        if (failure is null) writes++;
        return failure;
    }

    Check(await Launch(() => Task.FromResult<string?>(null), () => { online = true; return Task.FromResult(true); }) is null &&
        connects == 1 && waits == 1 && writes == 1, "离线通道仅建连一次、上线以后允许下发");
    Check(await Launch(() => Task.FromResult<string?>("不应调用"), () => Task.FromResult(false)) is null &&
        connects == 1 && waits == 1 && writes == 2, "在线通道复用，无额外连接");
    online = false; issue = StartupFailure.Cancelled; writes = 0;
    Check(await Launch(() => Task.FromResult<string?>(null), () => Task.FromResult(true)) is { Stopped: true, Message: "已停止" } &&
        connects == 1 && writes == 0, "取消前阻断连接");
    issue = null;
    Check(await Launch(() => Task.FromResult<string?>("连接失败"), () => Task.FromResult(true)) is { Stopped: false, Message: "连接失败" } &&
        connects == 2 && waits == 1 && writes == 0, "明确连接失败不等待、不下发");
    Check(await Launch(() => Task.FromResult<string?>(null), () => Task.FromResult(false)) is not null &&
        connects == 3 && waits == 2 && writes == 0, "握手超时不下发");
    Check(await Launch(() => Task.FromResult<string?>(null), () => { issue = "目标已变化"; online = true; return Task.FromResult(true); }) is { Stopped: false, Message: "目标已变化" } &&
        writes == 0, "迟到握手时目标变化不下发");
    issue = null; online = false;
    Check(await Launch(() => { issue = StartupFailure.Cancelled; return Task.FromResult<string?>(null); }, () => Task.FromResult(true)) is { Stopped: true, Message: "已停止" } &&
        waits == 3 && writes == 0, "连接后停止不进入代理等待");

    var coldOnline = false;
    var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var coldConnects = 0;
    var cold = CalendarChannelPreparation.PrepareAsync(() => null, () => coldOnline,
        () => { coldConnects++; return Task.FromResult<StartupFailure?>(null); }, () => ready.Task);
    var warm = await CalendarChannelPreparation.PrepareAsync(() => null, () => true,
        () => throw new InvalidOperationException("在线通道不能重连"), () => throw new InvalidOperationException("在线通道不能等待"));
    Check(warm is null && !cold.IsCompleted && coldConnects == 1, "在线 A 不等离线 B，未安排的 C 没有准备请求");
    coldOnline = true;
    ready.SetResult(true);
    Check(await cold is null, "离线通道仅在上线后允许继续");

}

// Admission uses the exact original request returned by CalendarStore, not an equal token.
{
    var admitted = new CalendarRun { Token = "same" };
    var refused = new CalendarRun { Token = "same" };
    var candidates = new (string Plan, CalendarRun Run)[] { ("wrong", refused), ("ok", admitted), ("repeat", admitted) };
    var select = CalendarCoordinator.MatchAccepted(candidates, new[] { admitted }, plan => plan);
    Check(select.Claims.Count == 1 && select.Claims[0].Plan == "ok" &&
        select.Occupied.SequenceEqual(new[] { "wrong", "repeat" }), "match exact accepted request only once");
    var ambiguous = CalendarCoordinator.MatchAccepted(candidates, new[] { admitted, refused }, plan => plan);
    Check(ambiguous.Claims.Count == 0 && ambiguous.Occupied.Count == candidates.Length,
        "ambiguous receipts with equal tokens cannot dispatch");
}

// 日历派发绑定：首次绑定、异批次、无变化不写盘与 dispatch_failed 终态。
{
    var directory = NewTempDir("dispatch-bindings");
    try
    {
        var path = Path.Combine(directory, "daily_orchestration.v2.json");
        var store = new CalendarStore(path);
        var day = new DateOnly(2026, 12, 28);
        var run = new CalendarRun
        {
            Day = "2026-12-28",
            SlotId = "slot-a",
            ChannelId = "Remote",
            Token = "token-bind",
            Status = "claimed",
            ClaimedAt = DateTimeOffset.Now,
        };
        Check(store.TryClaim(run, 0), "绑定测试先占用派发令牌");
        var bindings = new CalendarDispatchBindings();
        var session = new object();
        Check(CalendarDispatchBinding.TryCreate(" batch-a ", " session-1 ", " remote ", "token-bind",
                day, " slot-a ", 0, CalendarExecutionScope.Date, out var first) && first is not null,
            "绑定配置规范化批次、会话、渠道、令牌和时段");
        Check(first!.BatchId == "batch-a" && first.SessionId == "session-1"
            && first.ChannelId == "remote" && first.Day == "2026-12-28"
            && first.SlotId == "slot-a", "绑定配置按要求规范化字段");
        Check(bindings.TryBind(session, first), "会话首次登记日历令牌绑定");
        Check(bindings.TryBind(session, first), "同一绑定重复登记保持幂等");
        Check(bindings.TryResolve(session, "batch-a", "REMOTE", "session-1", out var resolved)
            && ReferenceEquals(resolved, first), "仅按原批次、渠道与会话解析绑定");
        Check(!bindings.TryResolve(session, "batch-b", "Remote", "session-1", out var foreignBatch)
            && foreignBatch is null, "异批次不能解析原会话绑定");
        Check(!bindings.TryResolve(session, "batch-a", "Other", "session-1", out var foreignChannel)
            && foreignChannel is null, "异渠道不能解析原会话绑定");
        Check(CalendarDispatchBinding.TryCreate("batch-b", "session-2", "Remote", "token-other",
                day, "slot-b", 0, CalendarExecutionScope.Date, out var second) && second is not null,
            "异批次绑定可独立构造");
        Check(!bindings.TryBind(session, second!), "同一会话不能改绑到另一批次或令牌");
        Check(!bindings.TryResolve(session, "batch-b", "Remote", "session-2", out _),
            "改绑失败后仍只解析首次绑定");

        // Keep both evidence and original owner alive; a weak handle is not revocation.
        foreach (var releaseBatch in new[] { false, true })
        {
            var registry = new CalendarDispatchBindings();
            var owner = new object();
            var replacement = new object();
            Check(registry.TryRecordAttempt(owner, first), "record startup evidence");
            Check(registry.TryGetAttempt(replacement, "batch-a", "Remote", "token-bind", out var retained)
                && retained is not null, "resolve replacement before release");
            if (releaseBatch) registry.ReleaseBatch("batch-a");
            else registry.Release(owner);
            Check(!registry.TryGetAttempt(replacement, "batch-a", "Remote", "token-bind", out _),
                "released attempt is immediately unavailable without collection");
            GC.KeepAlive(owner);
            GC.KeepAlive(retained);
        }

        store.NoteBatch("token-bind", "batch-a", "dispatched");
        Check(new CalendarStore(path).Read().Runs.Single(item => item.Token == "token-bind").BatchId == "batch-a",
            "真实日历存储首次写入批次与 dispatched 状态");
        var dispatchedBytes = File.ReadAllBytes(path);
        Check(store.NoteBatch("token-bind", " batch-a ", "dispatched"), "相同批次与状态重复登记返回成功");
        Check(File.ReadAllBytes(path).SequenceEqual(dispatchedBytes), "无变化重复登记不重写磁盘");
        Check(!store.NoteBatch("token-bind", "batch-b", "dispatched"), "异批次不能覆盖已绑定批次");
        Check(!store.NoteBatch("token-bind", string.Empty, "dispatch_failed"), "空批次不能改写已绑定占用");
        var dispatched = new CalendarStore(path).Read().Runs.Single(item => item.Token == "token-bind");
        Check(dispatched.BatchId == "batch-a" && dispatched.Status == "dispatched"
            && File.ReadAllBytes(path).SequenceEqual(dispatchedBytes), "拒绝的异批次登记不改变状态与文件");
        Check(store.NoteBatch("token-bind", "batch-a", "dispatch_failed", preserveDispatchFailure: true),
            "已派发占用可记为 dispatch_failed");
        var failed = new CalendarStore(path).Read().Runs.Single(item => item.Token == "token-bind");
        Check(failed.Status == "dispatch_failed" && failed.BatchId == "batch-a",
            "dispatch_failed 保留首次批次与失败占用");
        var failedBytes = File.ReadAllBytes(path);
        Check(!store.NoteBatch("token-bind", "batch-a", "dispatched", preserveDispatchFailure: true),
            "dispatch_failed 终态不被迟到的 dispatched 覆盖");
        Check(!store.NoteBatch("token-bind", "batch-a", "dispatch_failed", preserveDispatchFailure: true)
            && File.ReadAllBytes(path).SequenceEqual(failedBytes),
            "dispatch_failed 重复写入被拒绝且不写盘");
        Check(CalendarStore.IsOccupied(new CalendarStore(path).Read().Runs, failed),
            "dispatch_failed 仍保留派发占用");
    }
    finally { Directory.Delete(directory, recursive: true); }
}

// Unequal-height queue rows, including identical scripts/waits: drag semantics use entry positions, not names.
{
    var rows = new[] { new CalendarDragGeometry.Slot(0, 44), new CalendarDragGeometry.Slot(44, 80),
        new CalendarDragGeometry.Slot(124, 52), new CalendarDragGeometry.Slot(176, 44) };
    Check(CalendarDragGeometry.Destination(rows, 2, 10) == 0, "拖动到队列首项");
    Check(CalendarDragGeometry.Destination(rows, 0, 219) == 3, "向后移动到末项，原索引扣除一位");
    Check(CalendarDragGeometry.Destination(rows, 1, 60) == 1, "拖回原位不提交");
    Check(CalendarDragGeometry.Destination(rows, 2, 83) == 1 &&
        CalendarDragGeometry.Destination(rows, 2, 84) == 2, "不等高行按原始中点选择目标");
    Check(CalendarDragGeometry.Destination(rows, 1, -1) == -1 &&
        CalendarDragGeometry.Destination(rows, 1, 221) == -1, "越过队列边界取消落点");
    Check(CalendarDragGeometry.Destination(rows, 1, double.NaN) == -1 &&
        CalendarDragGeometry.Destination(rows, -1, 2) == -1 &&
        CalendarDragGeometry.Destination(rows.Take(1).ToArray(), 0, 2) == -1, "非法坐标、身份和单行不产生落点");
    Check(CalendarDragGeometry.Offset(rows, 1, 3, 2) == -80 &&
        CalendarDragGeometry.Offset(rows, 1, 3, 3) == -80 &&
        CalendarDragGeometry.Offset(rows, 1, 3, 0) == 0, "向后让位使用被拖行实际占位");
    Check(CalendarDragGeometry.Offset(rows, 2, 0, 1) == 52 &&
        CalendarDragGeometry.Offset(rows, 2, 0, 0) == 52 &&
        CalendarDragGeometry.Offset(rows, 2, 0, 2) == 0, "向前让位方向与范围");
    Check(CalendarDragGeometry.Offset(rows, 2, 2, 0) == 0 &&
        CalendarDragGeometry.Offset(rows, 2, -1, 0) == 0, "回原位和越界恢复位移");
}

// File-compatible Core admission preserves the original claim transaction even with malformed history.
{
    var directory = NewTempDir("stored-claim-compatibility");
    try
    {
        var path = Path.Combine(directory, "daily_orchestration.v2.json");
        var store = new CalendarStore(path);
        var boundFailure = Run("bad-date", "old-bound", "Remote", "bound-failure", claimedAt, "dispatch_failed");
        boundFailure.BatchId = "bound-batch";
        Check(store.Save(new CalendarDocument
        {
            Migrated = true,
            Runs =
            {
                Run("bad-date", "*", "*", "invalid-date", claimedAt),
                Run("2026-12-29", "", "Remote", "invalid-slot", claimedAt),
                Run("2026-12-28", "occupied", "Remote", "existing", claimedAt),
                Run("2026-12-28", "legacy-one", "Remote", "duplicate-history", claimedAt),
                Run("2026-12-28", "legacy-two", "Remote", "duplicate-history", claimedAt),
                boundFailure,
            },
        }, 0), "legacy history is preserved for store compatibility");
        var revision = store.Read().Revision;
        var existingRuns = store.Read().Runs;
        Check(existingRuns.Count == 6 && CalendarStore.IsOccupied(existingRuns,
                Run("bad-date", "any", "any", "other", claimedAt)) &&
            !CalendarStore.IsOccupied(existingRuns,
                Run("2026-12-29", "valid", "Remote", "other", claimedAt)),
            "legacy history wildcard matches the same original day only; malformed slots do not block unrelated claims");

        var blocked = Run("2026-12-28", "OCCUPIED", "remote", "attempt-shared", claimedAt);
        var sameTokenFree = Run("2026-12-29", "valid", "Remote", "attempt-shared", claimedAt);
        var accepted = Run("2026-12-29", "valid", "Remote", "accepted", claimedAt);
        var claims = store.TryClaimMany([blocked, sameTokenFree, accepted], revision);
        Check(claims.Count == 1 && ReferenceEquals(claims[0], accepted) && store.Read().Revision == revision &&
            store.Read().Runs.Any(run => run.Token == "accepted") &&
            !store.Read().Runs.Any(run => run.Token == "attempt-shared"),
            "the first automatic attempt consumes its token even if occupied; only actual accepted request survives disk commit");
        var strict = Yomori.Domain.Calendar.CalendarRunRules.PlanClaims(
            [new Yomori.Domain.Calendar.CalendarRunClaim(new DateOnly(2026, 12, 28), "occupied", "Remote", "existing")],
            [
                new Yomori.Domain.Calendar.CalendarRunClaim(new DateOnly(2026, 12, 28), "OCCUPIED", "remote", "shared"),
                new Yomori.Domain.Calendar.CalendarRunClaim(new DateOnly(2026, 12, 29), "valid", "Remote", "shared"),
            ]);
        Check(!strict[0].Accepted && strict[1].Accepted,
            "the strict independent API still only consumes tokens for accepted claims");

        var manual = Run("2026-12-28", "occupied", "Remote", "manual-new", claimedAt);
        var manualDuplicate = Run("2026-12-28", "OCCUPIED", "remote", "manual-shared", claimedAt);
        var laterManual = Run("2026-12-28", "next", "Remote", "manual-shared", claimedAt);
        var manualFree = Run("2026-12-28", "next", "Remote", "manual-free", claimedAt);
        claims = store.TryClaimMany([manual, manualDuplicate, laterManual, manualFree], revision, allowHistoricalRepeat: true);
        Check(claims.Count == 2 && ReferenceEquals(claims[0], manual) && ReferenceEquals(claims[1], manualFree) &&
            !store.Read().Runs.Any(run => run.Token == "manual-shared"),
            "manual rerun accepts historical overlap but reserves rejected duplicate-request tokens within the batch");

        var before = File.ReadAllText(path);
        Expect<InvalidDataException>(() => store.NoteBatch("duplicate-history", "batch", "dispatched"),
            "ambiguous legacy token cannot bind a batch");
        Check(File.ReadAllText(path) == before &&
            !store.NoteBatch("bound-failure", "bound-batch", "dispatched", preserveDispatchFailure: true) &&
            File.ReadAllText(path) == before, "legacy duplicate and preserve-failure rejection never write the file");
        Check(store.NoteBatch("bound-failure", "bound-batch", "dispatched") &&
            store.Read().Runs.Single(run => run.Token == "bound-failure").Status == "dispatched",
            "legacy NoteBatch default still allows explicit update of the same batch when failure preservation is off");
    }
    finally { DeleteTempDir(directory); }
}

HostEditorDraftChecks.Run(Check);
CalendarDomainRulesChecks.Run(Check);
CalendarClockCoordinatorChecks.Run(Check);
await CalendarPreparationCoordinatorChecks.RunAsync(Check);

Console.WriteLine($"全部通过：{assertions} 项回归检查");
