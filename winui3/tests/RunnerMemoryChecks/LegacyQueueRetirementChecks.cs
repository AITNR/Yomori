using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

internal static class LegacyQueueRetirementChecks
{
    internal static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "yomori-upgrade-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (var stop in new[] { "", "captured", "v2-written", "verified", "config-written" })
                RoundTrip(stop);
            Conflicts();
            ResolveIdentity();
            PreserveV1OnlyHistory();
            UnknownV2IsNotOverwritten();
            EmptyLegacyQueue();
        }
        finally { Directory.Delete(root, true); }

        void RoundTrip(string interrupt)
        {
            var dir = Path.Combine(root, "test-" + interrupt);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "config.json");
            var day = new DateOnly(2026, 12, 30);
            var original = """{"tasks":[{"daily_plan_id":"one","task_kind":"script","name":"One","order":1},{"task_kind":"wait","wait_seconds":18,"enabled":false,"order":2}],"auto_start_tasks":true,"other_pref":{"v":1},"rdp":{"channels":[]}}""";
            File.WriteAllText(path, original);
            var calendar = new CalendarStore(Path.Combine(dir, CalendarImport.CalendarFileName));
            var seed = new CalendarDocument { CalendarMode = true, Migrated = true,
                Daily = new() { new() { Id = "keep-slot", Time = "10:45" } },
                Days = new() { ["2026-12-30"] = new() } };
            Require(calendar.Save(seed, 0), "test seed");
            if (interrupt != "")
            {
                try
                {
                    LegacyQueueRetirement.Upgrade(path, day, s => { if (s == interrupt) throw new OperationCanceledException(); });
                    throw new InvalidOperationException("故障注入未触发: " + interrupt);
                }
                catch (OperationCanceledException) { }
            }
            var result = LegacyQueueRetirement.Upgrade(path, day);
            Require(result.Complete && result.PriorAutostart && result.Backup != null, string.Join(";", result.Problems));
            Require(File.ReadAllText(Path.Combine(result.Backup!, "config.v1.json")) == original, "旧文件原样备份");
            using var config = JsonDocument.Parse(File.ReadAllText(path));
            Require(!config.RootElement.TryGetProperty("tasks", out _) && !config.RootElement.TryGetProperty("auto_start_tasks", out _)
                && config.RootElement.GetProperty("other_pref").GetProperty("v").GetInt32() == 1, "仅清理旧字段");
            var actual = calendar.Read();
            Require(actual.CalendarMode && actual.Migrated && actual.Days[day.ToString("yyyy-MM-dd")].Count == 0, "保留 V2");
            Require(actual.Daily.Count == 2 && actual.Daily[0].Id == "keep-slot" && actual.Daily[1].Time == null, "追加单一手动时段");
            var entries = actual.Daily[1].Queues.Single().Entries;
            Require(entries.Count == 2 && entries[0].TaskId == actual.Library.Single().Id
                && !entries[1].Enabled && entries[1].WaitSeconds == 18 && actual.Runs.Count == 0, "等待、引用和零派发");
            var revision = actual.Revision;
            var again = LegacyQueueRetirement.Upgrade(path, day);
            Require(again.Complete && !again.PriorAutostart && calendar.Read().Revision == revision, "重启幂等");
        }

        void ResolveIdentity()
        {
            var dir = Path.Combine(root, "explicit-mapping");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "config.json");
            var original = """{"tasks":[{"task_kind":"script","name":"first","daily_plan_id":"duplicate"},{"task_kind":"script","name":"second","daily_plan_id":"duplicate"}],"rdp":{"channels":[]}}""";
            File.WriteAllText(path, original);
            var day = new DateOnly(2026, 12, 30);
            var store = new CalendarStore(Path.Combine(dir, CalendarImport.CalendarFileName));
            var seed = new CalendarDocument { Library = [new TaskDefinition { Id = "selected", Task = new TaskConfig { Name = "different" } }] };
            Require(store.Save(seed, 0), "identity seed");
            var blocked = LegacyQueueRetirement.Upgrade(path, day);
            Require(!blocked.Complete, "重复标识必须显式选择");
            var source = LegacyQueueSource.Capture(path);
            var revision = store.Read().Revision;
            var choices = new QueueIdentityDecisions(source.Digest!, revision, [new(0, "selected"), new(1, null)]);
            var result = LegacyQueueRetirement.Upgrade(path, day, choices: choices);
            Require(result.Complete, string.Join(";", result.Problems));
            var doc = store.Read();
            var refs = doc.Daily.Single().Queues.Single().Entries;
            Require(refs[0].TaskId == "selected" && refs[1].TaskId != "selected" && doc.Library.Count == 2
                && doc.Library.Single(d => d.Id == "selected").Task.Name == "different", "只复用显式关联，不覆盖已有定义");
            Require(File.ReadAllText(Path.Combine(result.Backup!, "config.v1.json")) == original, "身份决策不重写原文件备份");
        }

        void PreserveV1OnlyHistory()
        {
            var dir = Path.Combine(root, "historical-receipt");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "config.json");
            File.WriteAllText(path, "{}");
            var day = new DateOnly(2026, 12, 30);
            var doc = new DailyPlanDocument();
            doc.Runs[day.ToString("yyyy-MM-dd")] = new DailyRunRecord
            {
                Token = "historic-token", BatchId = "historic-batch", ClaimedAt = day.ToDateTime(TimeOnly.MinValue),
            };
            var old = Path.Combine(dir, CalendarImport.LegacyCalendarFileName);
            File.WriteAllBytes(old, JsonSerializer.SerializeToUtf8Bytes(doc));
            var original = File.ReadAllBytes(old);
            var result = LegacyQueueRetirement.Upgrade(path, day);
            Require(result.Complete, string.Join(";", result.Problems));
            var store = new CalendarStore(Path.Combine(dir, CalendarImport.CalendarFileName));
            var migrated = store.Read().Runs.Single();
            Require(migrated.ChannelId == "*" && migrated.SlotId == "*" && migrated.Token == "historic-token", "V1-only 日期全局占用仍有效");
            Require(File.ReadAllBytes(old).SequenceEqual(original), "旧历史源不改写");
        }

        void EmptyLegacyQueue()
        {
            var dir = Path.Combine(root, "empty-legacy");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "config.json");
            File.WriteAllText(path, """{"tasks":[],"auto_start_tasks":false,"other_pref":123}""");
            var result = LegacyQueueRetirement.Upgrade(path, new DateOnly(2026, 12, 30));
            Require(result.Complete && result.Backup != null, "空旧字段可清理");
            using var config = JsonDocument.Parse(File.ReadAllText(path));
            Require(!config.RootElement.TryGetProperty("tasks", out _) &&
                !config.RootElement.TryGetProperty("auto_start_tasks", out _) &&
                config.RootElement.GetProperty("other_pref").GetInt32() == 123, "空旧队列退役不清空偏好");
            var doc = new CalendarStore(Path.Combine(dir, CalendarImport.CalendarFileName)).Read();
            Require(doc.Library.Count == 0 && doc.Daily.Count == 0 && doc.Runs.Count == 0, "空队列不生成任务、时段或派发");
        }

        void UnknownV2IsNotOverwritten()
        {
            var dir = Path.Combine(root, "future-schema");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "config.json");
            var v2 = Path.Combine(dir, CalendarImport.CalendarFileName);
            var original = """{"tasks":[{"task_kind":"script","daily_plan_id":"one"}]}""";
            var future = """{"schema_version":2,"future_extension":{"unknown_data":[1,2,3]}}""";
            File.WriteAllText(path, original);
            File.WriteAllText(v2, future);
            try
            {
                LegacyQueueRetirement.Upgrade(path, new DateOnly(2026, 12, 30));
                throw new InvalidOperationException("应拒绝无法无损读取的字段");
            }
            catch (InvalidDataException) { }
            Require(File.ReadAllText(path) == original && File.ReadAllText(v2) == future, "未来字段或未知数据完整保留");
        }

        void Conflicts()
        {
            var dir = Path.Combine(root, "bad-wait");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "config.json");
            var bad = """{"tasks":[{"task_kind":"wait","wait_seconds":9001}]}""";
            File.WriteAllText(path, bad);
            var blocked = LegacyQueueRetirement.Upgrade(path, new DateOnly(2026, 12, 30));
            Require(!blocked.Complete && blocked.Problems.Any() && File.ReadAllText(path) == bad
                && !File.Exists(Path.Combine(dir, CalendarImport.CalendarFileName)), "越界等待不截断，不写任何配置");
        }
    }

    private static void Require(bool ok, string label)
    {
        if (!ok) throw new InvalidDataException("旧队列迁移回归：" + label);
    }
}
