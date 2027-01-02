using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Models;

namespace Yomori.Services;

internal sealed record QueueUpgradeResult(bool Complete, bool PriorAutostart, string? Backup, IReadOnlyList<string> Problems);

// Only the controller startup or an explicit import may invoke this transaction. No runner,
// clock, UI services or network dependencies: reading a legacy queue never dispatches it.
internal static class LegacyQueueRetirement
{
    private const string ConfigBackup = "config.v1.json", V1Backup = "daily_orchestration.v1.json", V2Backup = "daily_orchestration.v2.json";
    private sealed record Journal(string Folder, DateOnly Day, string Stage, string ConfigHash, string? V1Hash, string? V2Hash);
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    internal static QueueUpgradeResult Upgrade(string configPath, DateOnly day, Action<string>? checkpoint = null,
        QueueIdentityDecisions? choices = null, bool startupMapping = false)
    {
        var root = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        var backups = Path.Combine(root, "backups", "calendar-import");
        var journalPath = Path.Combine(backups, "queue-retirement.json");
        var v1Path = Path.Combine(root, CalendarImport.LegacyCalendarFileName);
        var v2Path = Path.Combine(root, CalendarImport.CalendarFileName);
        var config = LegacyQueueSource.Capture(configPath);
        var previousJournal = LegacyQueueSource.Capture(journalPath);
        if (config.Bytes is null && previousJournal.Bytes is null)
            return File.Exists(v1Path) ? Block(null, "旧日历存在但设置缺失；未自动派发。") : Success(null, false);
        var rootObject = config.ParseObject();
        if (!HasLegacy(rootObject) && previousJournal.Bytes is null && !File.Exists(v1Path)) return Success(null, false);

        Directory.CreateDirectory(backups);
        using var configLock = ChannelRemovalFiles.LockSettings(configPath);
        if (ChannelRemovalFiles.Pending(configPath)) throw new IOException("通道变更尚未恢复。");
        using var held = new FileStream(Path.Combine(backups, "queue-retirement.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        config = LegacyQueueSource.Capture(configPath);
        rootObject = config.ParseObject();
        previousJournal = LegacyQueueSource.Capture(journalPath);
        var v1 = LegacyQueueSource.Capture(v1Path);
        var v2 = LegacyQueueSource.Capture(v2Path);
        Journal journal;
        string folder;
        if (previousJournal.Bytes is not null)
        {
            journal = JsonSerializer.Deserialize<Journal>(previousJournal.Bytes) ?? throw new InvalidDataException("迁移记录损坏；保留两端。");
            if (string.IsNullOrWhiteSpace(journal.Folder) || journal.Folder.Length != 24 ||
                journal.Folder.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-') ||
                journal.Stage is not ("captured" or "verified" or "complete"))
                throw new InvalidDataException("迁移记录无法识别；保留两端。");
            folder = Path.Combine(backups, journal.Folder);
            if (journal.Stage == "complete" && !HasLegacy(rootObject)) return Success(folder, false);
            if (journal.Stage == "complete" && HasLegacy(rootObject))
            {
                // A later explicit import is a new transaction. Preserve the previous manifest and backup.
                journal = Capture();
            }
        }
        else
        {
            if (!HasLegacy(rootObject) && v1.Bytes is null) return Success(null, false);
            journal = Capture();
        }

        Journal Capture()
        {
            folder = CalendarImport.Backup(configPath, v1Path, v2Path, backups, DateTimeOffset.Now);
            if (!config.SameBytes(Path.Combine(folder, ConfigBackup)) || !v1.SameBytes(Path.Combine(folder, V1Backup))
                || !v2.SameBytes(Path.Combine(folder, V2Backup)) || !config.IsCurrent() || !v1.IsCurrent() || !v2.IsCurrent())
                throw new IOException("备份期间源文件改变；原数据未清理。");
            var fresh = new Journal(Path.GetFileName(folder), day, "captured", config.Digest!, v1.Digest, v2.Digest);
            SaveStage(fresh);
            checkpoint?.Invoke("captured");
            return fresh;
        }

        void SaveStage(Journal state)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(state, Pretty);
            LegacyQueueSource.AtomicWrite(journalPath, bytes, previousJournal.IsCurrent);
            previousJournal = LegacyQueueSource.Capture(journalPath);
        }

        // Reconstruct the intended target from the original backup, never from a partially
        // migrated live document. A changed target must not be mistaken for a successful replay.
        folder = Path.Combine(backups, journal.Folder);
        var old = LegacyQueueSource.Capture(Path.Combine(folder, ConfigBackup));
        var oldV1 = LegacyQueueSource.Capture(Path.Combine(folder, V1Backup));
        var oldV2 = LegacyQueueSource.Capture(Path.Combine(folder, V2Backup));
        if (old.Digest != journal.ConfigHash || oldV1.Digest != journal.V1Hash || oldV2.Digest != journal.V2Hash)
            return Block(folder, "原始备份与迁移记录不符；请从同一组备份恢复。");
        var raw = old.ParseObject();
        if (v1.Digest != journal.V1Hash) return Block(folder, "旧每日编排文件已改变；请先比较备份。");
        var originalRaw = old.ParseObject();
        var initial = new CalendarStore(oldV2.Path).Read();
        var legacyCalendar = new DailyPlanStore(oldV1.Path).Read();
        RequireLosslessSource(oldV2, initial);
        RequireLosslessSource(oldV1, legacyCalendar);
        var mapPath = Path.Combine(folder, "explicit-row-mappings.json");
        var map = LegacyQueueSource.Capture(mapPath);
        if (choices is not null)
        {
            if (journal.Stage != "captured" || v2.Digest != journal.V2Hash || !SameLegacySource(originalRaw, rootObject)
                || startupMapping && map.Bytes != null)
                return Block(folder, "已有写入或原数据发生变化，拒绝更换映射。");
            LegacyQueueIdentity.Apply(old, old.ParseObject(), initial, new DailyPlanStore(oldV1.Path).Read(), choices, startupMapping);
            LegacyQueueSource.AtomicWrite(mapPath, JsonSerializer.SerializeToUtf8Bytes(choices, Pretty), map.IsCurrent);
            map = LegacyQueueSource.Capture(mapPath);
        }
        var savedMap = map.Bytes is null ? null : JsonSerializer.Deserialize<QueueIdentityDecisions>(map.Bytes)
            ?? throw new InvalidDataException("已确认映射损坏，保留两端。");
        var linked = LegacyQueueIdentity.Apply(old, raw, initial, legacyCalendar, savedMap, startupMapping);
        var errors = LegacyQueueSource.ValidateQueue(raw);
        if (errors.Count != 0) return new(false, false, folder, errors);
        var historical = ConfigManager.ProjectHistoricalQueue(raw);
        var scopes = new[] { new CalendarImportScope(TaskScopePlanner.LocalScopeId, historical.LocalExecutionEnabled) }
            .Concat(historical.Rdp.Channels.Select(ch => new CalendarImportScope(ch.Id, ch.Enabled)));
        var preview = CalendarImport.Preview(initial, historical.Tasks, legacyCalendar, scopes, true, journal.Day, retireLegacyQueues: true, explicitlyLinked: linked);
        if (!preview.CanRetire) return new(false, false, folder, preview.Conflicts);
        if (startupMapping && preview.RuleDifferences) return Block(folder, "新旧时段仍有差异，已保留原计划。");

        var store = new CalendarStore(v2Path);
        var target = preview.Document;
        target.Normalize();
        var disk = store.Read();
        var configClean = !HasLegacy(rootObject);
        if (!configClean && !SameLegacySource(originalRaw, rootObject))
            return Block(folder, "旧任务或通道关联已变更，不会覆盖；请核对源数据。");
        if (!Equivalent(target, disk))
        {
            if (journal.Stage != "captured" || (configClean && HasLegacy(originalRaw)) || v2.Digest != journal.V2Hash ||
                !v2.IsCurrent() || !v1.IsCurrent() || !config.IsCurrent())
                return Block(folder, "新版编排与迁移预期不同，不会替换或重复追加；请比较备份。");
            if (!store.SaveGuardedImport(target, initial.Revision, () => config.IsCurrent() && v1.IsCurrent() && v2.IsCurrent()))
                return Block(folder, "新版编排的修订号已改变，请重新核对。");
            checkpoint?.Invoke("v2-written");
            disk = store.Read();
            if (!Equivalent(target, disk)) return Block(folder, "新版任务、编排或派发记录回读不符，保留旧字段。");
        }
        SaveStage(journal with { Stage = "verified" });
        checkpoint?.Invoke("verified");
        if (!configClean)
        {
            var latest = LegacyQueueSource.Capture(configPath);
            var clean = latest.ParseObject();
            if (!SameLegacySource(originalRaw, clean)) return Block(folder, "清理前发现旧配置变化；保留原配置。");
            if (clean["rdp"] is JsonObject rdp && !rdp.ContainsKey("channels") && historical.Rdp.Channels.Count != 0)
                rdp["channels"] = JsonSerializer.SerializeToNode(historical.Rdp.Channels);
            RemoveRetiredProperties(clean);
            var verifiedV2 = LegacyQueueSource.Capture(v2Path);
            if (!Equivalent(target, store.Read())) return Block(folder, "清理前新版编排已改变。");
            LegacyQueueSource.AtomicWrite(configPath, JsonSerializer.SerializeToUtf8Bytes(clean, Pretty),
                () => latest.IsCurrent() && v1.IsCurrent() && verifiedV2.IsCurrent());
            checkpoint?.Invoke("config-written");
        }
        if (HasLegacy(LegacyQueueSource.Capture(configPath).ParseObject()) || !Equivalent(target, store.Read()))
            return Block(folder, "文件已写入但最终回读尚未通过；请保留备份并重试。");
        SaveStage(journal with { Stage = "complete" });
        return Success(folder, historical.AutoStartTasks);
    }

    // User-selected old exports remain read-only. This import never swaps out the active settings,
    // never injects source credentials and never starts a task. Capture the target before revision checks.
    internal static QueueUpgradeResult ImportSelected(string sourcePath, string targetConfig, CalendarStore store,
        IReadOnlyList<CalendarImportScope> scopes, DateOnly day, long? expectedRevision = null, QueueIdentityDecisions? choices = null)
    {
        using var configLock = ChannelRemovalFiles.LockSettings(targetConfig);
        if (ChannelRemovalFiles.Pending(targetConfig)) return Block(null, "通道变更尚未恢复。");
        if (expectedRevision.HasValue && store.Read().Revision != expectedRevision) return Block(null, "编排修订已变化。");
        var source = LegacyQueueSource.Capture(sourcePath);
        var raw = source.ParseObject();
        if (!raw.ContainsKey("tasks")) return Success(null, false);
        var selectedCalendar = new DailyPlanDocument();
        var inspected = store.Read();
        var linked = LegacyQueueIdentity.Apply(source, raw, inspected, selectedCalendar, choices);
        var problems = LegacyQueueSource.ValidateQueue(raw);
        if (problems.Count != 0) return new(false, false, null, problems);
        var root = Path.GetDirectoryName(Path.GetFullPath(targetConfig))!;
        var path = Path.Combine(root, CalendarImport.CalendarFileName);
        var v2 = LegacyQueueSource.Capture(path);
        RequireLosslessSource(v2, inspected);
        var backup = CalendarImport.Backup(targetConfig, Path.Combine(root, CalendarImport.LegacyCalendarFileName),
            path, Path.Combine(root, "backups", "calendar-import"), DateTimeOffset.Now);
        if (!v2.SameBytes(Path.Combine(backup, V2Backup))) return Block(backup, "新版编排在选择文件期间已变化。");
        var selected = Path.Combine(backup, "selected-legacy-config.json");
        LegacyQueueSource.AtomicWrite(selected, source.Bytes!, () => source.IsCurrent() && !File.Exists(selected));
        if (!source.SameBytes(selected)) return Block(backup, "所选历史文件备份核验失败。");
        var input = ConfigManager.ProjectHistoricalQueue(raw);
        var activeSettings = new ConfigManager(targetConfig).LoadExisting();
        foreach (var group in input.Tasks.Where(t => !t.IsFinishTask && !string.IsNullOrWhiteSpace(t.ChannelId))
            .GroupBy(t => t.ChannelId, StringComparer.OrdinalIgnoreCase))
        {
            var origin = input.Rdp.Channels.Where(c => string.Equals(c.Id, group.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
            var destination = activeSettings.Rdp.Channels.Where(c => string.Equals(c.Id, group.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (origin.Length != 1 || destination.Length != 1 || !string.Equals(origin[0].Host, destination[0].Host, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(origin[0].User, destination[0].User, StringComparison.OrdinalIgnoreCase))
                return Block(backup, $"通道 {group.Key} 的机器或账号不匹配，未导入，不会转成本地。");
        }
        var current = store.Read();
        if (current.Revision != inspected.Revision || expectedRevision.HasValue && current.Revision != expectedRevision) return Block(backup, "编排修订已变化。");
        var preview = CalendarImport.Preview(current, input.Tasks, selectedCalendar, scopes, true, day, true, linked);
        if (!preview.CanRetire) return new(false, false, backup, preview.Conflicts);
        preview.Document.Normalize();
        if (!Equivalent(preview.Document, current) && (!v2.IsCurrent() || !store.SaveGuardedImport(preview.Document, current.Revision, () => source.IsCurrent() && v2.IsCurrent())))
            return Block(backup, "新版修订已变化，未覆盖。");
        if (!Equivalent(preview.Document, store.Read())) return Block(backup, "所选任务的回读核验失败，请保留备份。");
        return Success(backup, false);
    }

    internal static void RemoveRetiredProperties(JsonObject clean)
    {
        clean.Remove("tasks");
        clean.Remove("auto_start_tasks");
        if (clean["rdp"] is not JsonObject rdp) return;
        foreach (var key in rdp.Select(pair => pair.Key).Where(IsFinishField).ToArray()) rdp.Remove(key);
        if (rdp["channels"] is JsonArray channels)
            foreach (var ch in channels.OfType<JsonObject>())
                foreach (var key in ch.Select(pair => pair.Key).Where(IsFinishField).ToArray()) ch.Remove(key);
    }

    internal static bool HasLegacy(JsonObject obj)
    {
        if (obj.ContainsKey("tasks") || obj.ContainsKey("auto_start_tasks")) return true;
        if (obj["rdp"] is not JsonObject rdp) return false;
        if (!rdp.ContainsKey("channels") && !string.IsNullOrWhiteSpace(rdp["target_user"]?.ToString())) return true;
        static bool OldFinish(JsonObject c) => c.Any(p => IsFinishField(p.Key) &&
            p.Value is not null && !string.Equals(p.Value.ToString().Trim(), "keep", StringComparison.OrdinalIgnoreCase));
        return OldFinish(rdp) || (rdp["channels"] is JsonArray list && list.OfType<JsonObject>().Any(OldFinish));
    }
    private static bool IsFinishField(string name) => name.Replace("_", "").Equals("sessionfinish", StringComparison.OrdinalIgnoreCase);
    private static bool SameLegacySource(JsonObject a, JsonObject b) =>
        JsonNode.DeepEquals(a["tasks"], b["tasks"]) && JsonNode.DeepEquals(a["auto_start_tasks"], b["auto_start_tasks"])
        && JsonNode.DeepEquals(a["rdp"], b["rdp"]) && JsonNode.DeepEquals(a["local_execution_enabled"], b["local_execution_enabled"]);
    private static QueueUpgradeResult Success(string? path, bool autostart) => new(true, autostart, path, Array.Empty<string>());
    private static QueueUpgradeResult Block(string? path, string reason) => new(false, false, path, new[] { reason });

    // A typed serializer may drop future-version fields or normalize duplicate/invalid
    // entries. The original is authoritative: if any explicitly supplied value cannot
    // survive a model round trip, leave the source and its backup untouched.
    internal static void RequireLosslessSource<T>(LegacyQueueSource source, T projected)
    {
        if (source.Bytes is null) return;
        var raw = source.ParseObject();
        var model = JsonSerializer.SerializeToNode(projected);
        if (!Lossless(raw, model))
            throw new InvalidDataException("日历含有无法无损转换的字段或记录，拒绝自动覆盖；请核对原文件及备份。");

        static bool Lossless(JsonNode? a, JsonNode? b)
        {
            if (a is JsonObject obj)
            {
                if (b is not JsonObject target) return false;
                foreach (var pair in obj)
                {
                    var matches = target.Where(p => string.Equals(p.Key, pair.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (matches.Length != 1 || !Lossless(pair.Value, matches[0].Value)) return false;
                }
                return true;
            }
            if (a is JsonArray array)
                return b is JsonArray list && array.Count == list.Count && array.Select((item, index) => Lossless(item, list[index])).All(ok => ok);
            return JsonNode.DeepEquals(a, b);
        }
    }

    private static bool Equivalent(CalendarDocument expected, CalendarDocument actual)
    {
        // Revision and extra runs may advance while the app is closed. All expected receipts
        // must still be present, and all non-history sections must match (including bindings).
        var a = expected.Copy();
        var b = actual.Copy();
        var actualRuns = b.Runs.Select(run => JsonSerializer.Serialize(run)).ToHashSet(StringComparer.Ordinal);
        if (a.Runs.Any(run => !actualRuns.Contains(JsonSerializer.Serialize(run)))) return false;
        a.Runs.Clear(); b.Runs.Clear(); a.Revision = b.Revision = 0;
        return JsonNode.DeepEquals(JsonSerializer.SerializeToNode(a), JsonSerializer.SerializeToNode(b));
    }
}
