using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

internal sealed record CalendarImportScope(string ChannelId, bool Enabled);

internal sealed record CalendarImportPreview(CalendarDocument Document, string Summary)
{
    internal IReadOnlyList<string> Conflicts { get; init; } = Array.Empty<string>();
    internal bool CanRetire => Conflicts.Count == 0;
    // Startup needs structured diagnostics. Never infer permission to remap from localized text.
    internal bool IdentityConflict { get; init; }
    internal bool OtherConflict { get; init; }
    internal bool RuleDifferences { get; init; }
    internal bool RuleShapeConflict { get; init; }
}

internal static class CalendarImport
{
    internal const string LegacyCalendarFileName = "daily_orchestration.json";
    internal const string CalendarFileName = "daily_orchestration.v2.json";

    private static readonly StringComparer IdCompare = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    internal static CalendarImportPreview Preview(
        CalendarDocument current,
        IEnumerable<TaskConfig>? tasks,
        DailyPlanDocument legacyCalendar,
        IEnumerable<CalendarImportScope>? scopes,
        bool includeQueues,
        DateOnly today,
        bool retireLegacyQueues = false, IReadOnlyDictionary<string,string>? explicitlyLinked = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(legacyCalendar);

        var document = current.Copy();
        EnsureCollections(document);
        var taskList = (tasks ?? Array.Empty<TaskConfig>())
            .Where(task => task is not null)
            .ToList();
        var scopeList = (scopes ?? Array.Empty<CalendarImportScope>())
            .Where(scope => scope is not null)
            .Select(scope => new CalendarImportScope(
                TaskScopePlanner.NormalizeId(scope.ChannelId), scope.Enabled))
            .ToList();
        var report = new ImportReport();
        var wasMigrated = current.Migrated;
        var conflicts = new List<string>();
        if (retireLegacyQueues)
        {
            if (!includeQueues) throw new ArgumentException("退役检查必须包含旧队列。", nameof(includeQueues));
            var scopeIds = scopeList.Select(scope => scope.ChannelId).ToHashSet(IdCompare);
            foreach (var group in taskList.GroupBy(task => TaskScopePlanner.NormalizeId(task.ChannelId), IdCompare))
            {
                var label = group.Key.Length == 0 ? "本地" : group.Key;
                if (!scopeIds.Contains(group.Key))
                    conflicts.Add($"通道 {label} 不存在；请重新关联目标，不会转到本地。");
                var finish = group.Where(task => task.IsFinishTask).ToList();
                if (finish.Count > 1 || (finish.Count == 1 && !group.Any(task => !task.IsFinishTask)
                        && ResolveFinish(taskList, group.Key) != SessionFinishModes.Keep))
                    conflicts.Add($"通道 {label} 的收尾没有唯一可附属的队列。");
                foreach (var task in group.Where(task => task.IsWaitTask))
                    if (task.WaitSeconds is < 0 or > 3600 ||
                        (task.WaitTiming != WaitTimings.BeforeConnect && task.WaitTiming != WaitTimings.AfterConnect))
                        conflicts.Add($"通道 {label} 第 {task.Order} 项的等待设置无法原样转换。");
            }
        }

        var scriptTasks = taskList.Where(task => task.IsScriptTask).ToList();
        var rows = scriptTasks.Select(task =>
            new ScriptRow(task, NormalizeId(task.DailyPlanId))).ToList();
        report.MissingTaskIds.AddRange(rows.Where(row => row.RawId.Length == 0)
            .Select(row => row.Task.DisplayName));
        var rawCounts = rows.Where(row => row.RawId.Length > 0)
            .GroupBy(row => row.RawId, IdCompare)
            .ToDictionary(group => group.Key, group => group.Count(), IdCompare);
        var duplicateIds = rawCounts.Where(pair => pair.Value > 1)
            .Select(pair => pair.Key).ToList();
        report.DuplicateTaskIds.AddRange(duplicateIds);
        var ambiguousIds = duplicateIds.ToHashSet(IdCompare);

        var existingByLegacy = BuildLookup(document.Library,
            definition => NormalizeId(definition.LegacyId));
        var existingById = BuildLookup(document.Library,
            definition => NormalizeId(definition.Id));
        var legacyMap = new Dictionary<string, string>(IdCompare);
        foreach (var pair in existingByLegacy)
        {
            if (ambiguousIds.Contains(pair.Key) || pair.Value.Count != 1) continue;
            var id = NormalizeId(pair.Value[0].Id);
            if (id.Length > 0) legacyMap[pair.Key] = id;
        }

        var identityErrors = 0;
        var taskDefinitions = new Dictionary<TaskConfig, string>(ReferenceEqualityComparer.Instance);
        var occurrences = new Dictionary<string, int>(IdCompare);
        var missingOccurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var rawId = row.RawId;
            var uniqueLegacyId = rawId.Length > 0 && rawCounts[rawId] == 1;
            if (uniqueLegacyId && explicitlyLinked is not null && explicitlyLinked.TryGetValue(rawId, out var selectedId))
            {
                if (!existingById.TryGetValue(selectedId, out var approved) || approved.Count != 1 || approved[0].Archived)
                {
                    conflicts.Add($"第 {row.Task.Order} 项明确关联的定义已变化。");
                    continue;
                }
                taskDefinitions[row.Task] = approved[0].Id;
                legacyMap[rawId] = approved[0].Id;
                report.ExistingTasks++;
                continue;
            }
            var occurrence = 0;
            if (rawId.Length > 0 && rawCounts[rawId] > 1)
            {
                occurrences.TryGetValue(rawId, out occurrence);
                occurrences[rawId] = occurrence + 1;
            }
            else if (rawId.Length == 0)
            {
                var identity = MissingTaskIdentity(row.Task);
                missingOccurrences.TryGetValue(identity, out occurrence);
                missingOccurrences[identity] = occurrence + 1;
            }

            var desiredId = TaskDefinitionId(row, uniqueLegacyId, occurrence);
            TaskDefinition? existing = null;
            if (uniqueLegacyId && existingByLegacy.TryGetValue(rawId, out var matches))
            {
                if (matches.Count != 1)
                {
                    report.TaskCollisions.Add(row.Task.DisplayName);
                    continue;
                }
                existing = matches[0];
            }

            if (existing is null && uniqueLegacyId
                && existingById.TryGetValue(rawId, out var directIdMatches))
            {
                if (directIdMatches.Count != 1)
                {
                    report.TaskCollisions.Add(row.Task.DisplayName);
                    continue;
                }
                existing = directIdMatches[0];
            }

            if (existing is null && existingById.TryGetValue(desiredId, out var idMatches))
            {
                if (idMatches.Count != 1)
                {
                    report.TaskCollisions.Add(row.Task.DisplayName);
                    continue;
                }
                var candidate = idMatches[0];
                var candidateLegacy = NormalizeId(candidate.LegacyId);
                if (candidateLegacy.Length == 0
                    || (uniqueLegacyId && IdCompare.Equals(candidateLegacy, rawId)))
                {
                    existing = candidate;
                }
                else
                {
                    report.TaskCollisions.Add(row.Task.DisplayName);
                    continue;
                }
            }

            if (existing is not null)
            {
                var definitionId = NormalizeId(existing.Id);
                if (definitionId.Length == 0)
                {
                    report.InvalidLibraryIds.Add(row.Task.DisplayName);
                    continue;
                }

                if (retireLegacyQueues && (existing.Archived ||
                    !existingById.TryGetValue(definitionId, out var owned) || owned.Count != 1))
                {
                    identityErrors++;
                    conflicts.Add($"任务 {row.Task.DisplayName} 对应已归档或不唯一的定义；请先确认。");
                }
                taskDefinitions[row.Task] = definitionId;
                report.ExistingTasks++;
                if (!SameTask(existing.Task, row.Task))
                    report.DifferentTasks.Add(row.Task.DisplayName);
                if (uniqueLegacyId && !ambiguousIds.Contains(rawId))
                    legacyMap[rawId] = definitionId;
                continue;
            }

            if (wasMigrated && !uniqueLegacyId)
            {
                report.SkippedUnidentifiedTasks.Add(row.Task.DisplayName);
                continue;
            }

            var definition = new TaskDefinition
            {
                Id = desiredId,
                Task = CloneLibraryTask(row.Task),
                Archived = false,
                LegacyId = uniqueLegacyId ? rawId : null,
                Version = 1,
            };
            document.Library.Add(definition);
            taskDefinitions[row.Task] = desiredId;
            report.AddedTasks++;
            if (uniqueLegacyId && !ambiguousIds.Contains(rawId))
                legacyMap[rawId] = desiredId;
        }

        var definitionsById = document.Library
            .Where(definition => definition is not null && !string.IsNullOrWhiteSpace(definition.Id))
            .GroupBy(definition => NormalizeId(definition.Id), IdCompare)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), IdCompare);
        var tasksByLegacyId = rows.Where(row => row.RawId.Length > 0 && rawCounts[row.RawId] == 1)
            .ToDictionary(row => row.RawId, row => row.Task, IdCompare);
        var libraryIds = document.Library
            .Where(definition => definition is not null && !string.IsNullOrWhiteSpace(definition.Id))
            .Select(definition => NormalizeId(definition.Id))
            .ToHashSet(IdCompare);

        var legacyWeek = NormalizeWeek(legacyCalendar.Week);
        var weekSame = legacyWeek.Skip(1).All(plan => plan.SameAs(legacyWeek[0]));
        var legacyDays = ParseLegacyDays(
            legacyCalendar.Days,
            tasksByLegacyId,
            taskList,
            legacyMap,
            ambiguousIds,
            libraryIds,
            definitionsById,
            report);

        var legacyDaily = weekSame
            ? ConvertSchedule(legacyWeek[0], "daily", tasksByLegacyId, taskList, legacyMap,
                ambiguousIds, libraryIds, definitionsById, report)
            : null;
        var legacyWeekSlots = new List<CalendarSlot>[7];
        for (var day = 0; day < 7; day++)
        {
            legacyWeekSlots[day] = weekSame
                ? new List<CalendarSlot>()
                : ConvertSchedule(legacyWeek[day], "week:" + day,
                    tasksByLegacyId, taskList, legacyMap, ambiguousIds, libraryIds,
                    definitionsById, report);
        }

        var hasLegacyCalendarRules = !weekSame
            || legacyWeek.Any(plan => plan.Channels.Count > 0)
            || legacyDays.Count > 0;
        var hasLegacyData = hasLegacyCalendarRules || rows.Count > 0
            || taskList.Any(task => task is not null && !task.IsFinishTask &&
                (task.IsScriptTask || task.IsWaitTask))
            || (legacyCalendar.Runs?.Count ?? 0) > 0;
        if (hasLegacyCalendarRules)
        {
            report.CalendarNotes.Add(weekSame
                ? "旧日历七天模板相同，按每日规则迁移。"
                : "旧日历七天模板不同，保留为独立星期安排，之后可逐项恢复继承每日。");
        }
        var hadCurrentRules = HasAnyRules(document);
        bool ruleShapeConflict = false;
        var convertedQueues = ConvertLegacyQueues(
            taskList, scopeList, taskDefinitions, libraryIds, report);
        if (hasLegacyCalendarRules)
        {
            if (!document.Migrated && !hadCurrentRules)
            {
                if (weekSame)
                {
                    document.Daily = legacyDaily!;
                    report.DailyRulesAdded = 1;
                }
                else
                {
                    for (var day = 0; day < 7; day++)
                    {
                        document.Week[day] = legacyWeekSlots[day];
                        report.WeekRulesAdded++;
                    }
                }

                foreach (var pair in legacyDays)
                {
                    document.Days[pair.Key] = pair.Value;
                    report.DayRulesAdded++;
                    if (pair.Value.Count == 0) report.RestDaysAdded++;
                }
                document.Migrated = true;
            }
            else
            {
                // An identical manual queue appended by a prior conversion is an expected
                // addition. Never discount an edited slot or an unrelated existing rule.
                var comparison = document;
                if (retireLegacyQueues && weekSame && convertedQueues.Queues.Count > 0 &&
                    SameSlots(document.Daily.Where(s => IdCompare.Equals(s.Id, convertedQueues.Id)).ToList(), [convertedQueues]))
                {
                    comparison = document.Copy();
                    comparison.Daily.RemoveAll(s => IdCompare.Equals(s.Id, convertedQueues.Id));
                }
                CompareLegacyRules(comparison, weekSame, legacyDaily, legacyWeekSlots, legacyDays, report);
                if (retireLegacyQueues && report.RuleDiffs.Count > 0)
                {
                    var structural = new ImportReport();
                    CompareLegacyRules(comparison, weekSame, legacyDaily, legacyWeekSlots, legacyDays, structural, ignoreTaskIds: true);
                    ruleShapeConflict = structural.RuleDiffs.Count > 0;
                }
            }
        }
        else if (hasLegacyData && !document.Migrated && !hadCurrentRules)
        {
            document.Migrated = true;
        }

        ConvertLegacyRuns(legacyCalendar.Runs, tasksByLegacyId, document, today, report);

        if (includeQueues)
        {
            if (convertedQueues.Queues.Count == 0)
            {
                report.QueueNotes.Add("旧队列中没有可转换的任务。");
            }
            else if (retireLegacyQueues)
            {
                var matches = document.Daily.Where(slot =>
                    IdCompare.Equals(slot.Id, convertedQueues.Id)).ToList();
                if (matches.Count == 0)
                {
                    document.Daily.Add(convertedQueues);
                    report.QueueChannelsConverted = convertedQueues.Queues.Count;
                }
                else if (matches.Count != 1 || !SameSlots(matches, new[] { convertedQueues }))
                    conflicts.Add("每日中的旧队列迁移时段已经改动或重复；请比较并选择，不会覆盖。");
                foreach (var queue in convertedQueues.Queues)
                    if (CalendarEntryRules.InvalidBeforeConnectWaitCount(queue.Entries) != 0)
                        conflicts.Add($"通道 {queue.ChannelId} 的连接前等待必须是首个启用项，且大于零。");
            }
            else if (document.Daily.Count > 0)
            {
                report.QueueNotes.Add(
                    "未转换旧队列：每日规则已存在，已跳过以避免覆盖或与已有手动时段同时执行。");
            }
            else
            {
                document.Daily = new List<CalendarSlot> { convertedQueues };
                report.QueueChannelsConverted = convertedQueues.Queues.Count;
                if (convertedQueues.Queues.Any(queue =>
                        queue.Entries.Any(entry => string.IsNullOrEmpty(entry.TaskId))))
                    report.QueueNotes.Add("旧队列中的等待步骤已保留为手动时段内的等待项。");
            }
        }
        else if (taskList.Any(task => !string.IsNullOrWhiteSpace(task.ConcurrentGroup)))
        {
            report.QueueNotes.Add(
                "旧队列未转换；并发组无法在日历队列中等价表达，原并发设置仍只保留在旧配置中。");
        }

        var unresolvedRefs = FindUnresolvedRuleReferences(document);
        if (document.Migrated || hasLegacyData)
            document.Migrated = unresolvedRefs.Count == 0;
        var summary = BuildSummary(report, includeQueues, document.Migrated, unresolvedRefs);
        if (retireLegacyQueues)
        {
            var other = conflicts.Count != identityErrors || report.MissingTaskRefs.Count > 0 ||
                report.AmbiguousTaskRefs.Count > 0 || report.InvalidDateKeys.Count > 0 ||
                report.InvalidLibraryIds.Count > 0 || report.RunDiffs.Count > 0 ||
                (unresolvedRefs.Count > 0 && FindUnresolvedRuleReferences(current).Count > 0);
            var identity = identityErrors > 0 || report.MissingTaskIds.Count > 0 || report.DuplicateTaskIds.Count > 0 ||
                report.DifferentTasks.Count > 0 || report.TaskCollisions.Count > 0 || report.SkippedUnidentifiedTasks.Count > 0;
            void Flag(string message, IEnumerable<string> items) =>
                conflicts.AddRange(items.Select(item => $"{message}：{item}"));
            Flag("旧任务缺少唯一 ID", report.MissingTaskIds);
            Flag("旧任务 ID 重复", report.DuplicateTaskIds);
            Flag("定义内容不同", report.DifferentTasks);
            Flag("定义匹配不唯一", report.TaskCollisions);
            Flag("任务身份无法确认", report.SkippedUnidentifiedTasks);
            Flag("缺少任务引用", report.MissingTaskRefs);
            Flag("歧义引用", report.AmbiguousTaskRefs);
            Flag("日期无效", report.InvalidDateKeys);
            Flag("定义 ID 无效", report.InvalidLibraryIds);
            Flag("未映射的步骤", report.UnmappedQueueTasks);
            Flag("派发历史冲突", report.RunDiffs);
            Flag("无法解析的引用", unresolvedRefs);
            if (conflicts.Count != 0)
                return new CalendarImportPreview(current.Copy(), summary)
                {
                    Conflicts = conflicts.AsReadOnly(), IdentityConflict = identity, OtherConflict = other,
                    RuleDifferences = report.RuleDiffs.Count > 0, RuleShapeConflict = ruleShapeConflict
                };
        }
        return new CalendarImportPreview(document, summary)
        {
            RuleDifferences = report.RuleDiffs.Count > 0, RuleShapeConflict = ruleShapeConflict
        };
    }

    internal static string Backup(
        string configPath,
        string calendarPath,
        string v2Path,
        string backupRoot,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(backupRoot))
            throw new ArgumentException("备份目录不能为空。", nameof(backupRoot));

        var root = Path.GetFullPath(backupRoot);
        Directory.CreateDirectory(root);
        var folder = Path.Combine(root,
            now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
            + "-" + Guid.NewGuid().ToString("N")[..8]);
        // A portable installation can be on a shared drive; inherited ACLs are not sufficient
        // for a byte-for-byte copy of the original user configuration.
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new IOException("无法确认备份目录所有者。");
            var security = new DirectorySecurity();
            security.SetOwner(user);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            security.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        try
        {
            var entries = new List<BackupEntry>
            {
                CopyBackup(configPath, Path.Combine(folder, "config.v1.json"), "tasks-v1"),
                CopyBackup(calendarPath, Path.Combine(folder, "daily_orchestration.v1.json"), "calendar-v1"),
                CopyBackup(v2Path, Path.Combine(folder, "daily_orchestration.v2.json"), "calendar-v2"),
            };
            var manifest = new BackupManifest(now, entries);
            var manifestPath = Path.Combine(folder, "manifest.json");
            using var stream = new FileStream(manifestPath, FileMode.CreateNew,
                FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(stream, manifest, JsonOptions);
            stream.Flush(flushToDisk: true);
            return folder;
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar-import.backup", error);
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception cleanupError) { FailureLog.Write("calendar-import.cleanup", cleanupError, level: FailureLog.Level.Warning); }
            throw;
        }
    }

    private static BackupEntry CopyBackup(string source, string destination, string kind)
    {
        var sourcePath = Path.GetFullPath(source);
        FileStream input;
        try
        {
            input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            FailureLog.Write("calendar-import.source-absent", level: FailureLog.Level.Info, localOnly: true, coalesce: true);
            return new BackupEntry(kind, sourcePath, Path.GetFileName(destination) ?? string.Empty, false, 0, null);
        }

        string digest;
        long length = 0;
        using (input)
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        using (var output = new FileStream(destination, FileMode.CreateNew,
                   FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[65536];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                hash.AppendData(buffer, 0, read);
                output.Write(buffer, 0, read);
                length += read;
            }
            output.Flush(flushToDisk: true);
            digest = Convert.ToHexString(hash.GetHashAndReset());
        }

        using var verified = File.OpenRead(destination);
        if (verified.Length != length || Convert.ToHexString(SHA256.HashData(verified)) != digest)
            throw new IOException("备份回读与源字节不一致，已中止迁移。");
        return new BackupEntry(kind, sourcePath, Path.GetFileName(destination) ?? string.Empty, true, length, digest);
    }

    private static DailySchedule[] NormalizeWeek(DailySchedule[]? source)
    {
        var result = new DailySchedule[7];
        for (var day = 0; day < result.Length; day++)
        {
            DailySchedule? plan = source is { Length: 7 } ? source[day] : null;
            result[day] = DailySchedule.Normalize(plan ?? new DailySchedule());
        }
        return result;
    }

    private static SortedDictionary<string, List<CalendarSlot>> ParseLegacyDays(
        Dictionary<string, DailySchedule>? source,
        IReadOnlyDictionary<string, TaskConfig> tasksByLegacyId,
        IReadOnlyList<TaskConfig> tasks,
        IReadOnlyDictionary<string, string> legacyMap,
        IReadOnlySet<string> ambiguousIds,
        IReadOnlySet<string> libraryIds,
        IReadOnlyDictionary<string, TaskDefinition> definitionsById,
        ImportReport report)
    {
        var result = new SortedDictionary<string, List<CalendarSlot>>(StringComparer.Ordinal);
        if (source is null) return result;
        foreach (var pair in source.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!DateOnly.TryParseExact(pair.Key, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date))
            {
                report.InvalidDateKeys.Add(pair.Key);
                continue;
            }

            var key = DailyCalendar.Key(date);
            result[key] = ConvertSchedule(pair.Value, "day:" + key, tasksByLegacyId, tasks,
                legacyMap, ambiguousIds, libraryIds, definitionsById, report);
        }
        return result;
    }

    private static List<CalendarSlot> ConvertSchedule(
        DailySchedule? source,
        string slotSeed,
        IReadOnlyDictionary<string, TaskConfig> tasksByLegacyId,
        IReadOnlyList<TaskConfig> allTasks,
        IReadOnlyDictionary<string, string> legacyMap,
        IReadOnlySet<string> ambiguousIds,
        IReadOnlySet<string> libraryIds,
        IReadOnlyDictionary<string, TaskDefinition> definitionsById,
        ImportReport report)
    {
        var schedule = DailySchedule.Normalize(source ?? new DailySchedule());
        if (schedule.Channels.Count == 0) return new List<CalendarSlot>();

        var queues = new List<CalendarQueue>();
        foreach (var choice in schedule.Channels)
        {
            var entries = new List<CalendarEntry>();
            var channelId = NormalizeId(choice.ChannelId);
            var usedPlaceholders = new HashSet<string>(IdCompare);
            for (var index = 0; index < choice.TaskIds.Count; index++)
            {
                var rawId = choice.TaskIds[index];
                var id = NormalizeId(rawId);
                if (id.Length == 0)
                {
                    var placeholder = PlaceholderEntry(
                        slotSeed, channelId, index, id, true, libraryIds, usedPlaceholders);
                    report.MissingTaskRefs.Add(placeholder.TaskId);
                    entries.Add(placeholder);
                    continue;
                }
                if (ambiguousIds.Contains(id))
                {
                    report.AmbiguousTaskRefs.Add(id);
                    entries.Add(PlaceholderEntry(
                        slotSeed, channelId, index, id, true, libraryIds, usedPlaceholders));
                    continue;
                }
                var hasMapping = legacyMap.TryGetValue(id, out var definitionId);
                if (!hasMapping && definitionsById.TryGetValue(id, out var directDefinition)
                    && directDefinition.Task is not null)
                {
                    definitionId = directDefinition.Id;
                    hasMapping = true;
                }
                if (!hasMapping
                    || !definitionsById.TryGetValue(definitionId!, out var definition)
                    || definition.Task is null)
                {
                    report.MissingTaskRefs.Add(id);
                    entries.Add(PlaceholderEntry(
                        slotSeed, channelId, index, id,
                        tasksByLegacyId.TryGetValue(id, out var unresolvedTask)
                            ? unresolvedTask.Enabled
                            : true,
                        libraryIds, usedPlaceholders));
                    continue;
                }

                entries.Add(new CalendarEntry
                {
                    TaskId = definitionId,
                    Enabled = tasksByLegacyId.TryGetValue(id, out var sourceTask)
                        ? sourceTask.Enabled
                        : true,
                    WaitSeconds = 0,
                    WaitTiming = WaitTimings.AfterConnect,
                });
            }

            queues.Add(new CalendarQueue
            {
                ChannelId = channelId,
                Enabled = choice.Enabled,
                Finish = ResolveFinish(allTasks, choice.ChannelId),
                Entries = entries,
            });
        }

        if (queues.Count == 0) return new List<CalendarSlot>();
        return new List<CalendarSlot>
        {
            new()
            {
                Id = StableId("calendar-slot:" + slotSeed),
                Time = null,
                Queues = queues,
            },
        };
    }

    private static CalendarSlot ConvertLegacyQueues(
        IReadOnlyList<TaskConfig> tasks,
        IReadOnlyList<CalendarImportScope> scopes,
        IReadOnlyDictionary<TaskConfig, string> taskDefinitions,
        IReadOnlySet<string> libraryIds,
        ImportReport report)
    {
        var channels = new List<string>();
        var enabled = new Dictionary<string, bool>(IdCompare);
        foreach (var scope in scopes)
        {
            if (enabled.ContainsKey(scope.ChannelId)) continue;
            enabled[scope.ChannelId] = scope.Enabled;
            channels.Add(scope.ChannelId);
        }
        foreach (var channelId in tasks.Select(task => NormalizeId(task.ChannelId))
                     .Distinct(IdCompare))
        {
            if (enabled.ContainsKey(channelId)) continue;
            enabled[channelId] = false;
            channels.Add(channelId);
        }

        var queues = new List<CalendarQueue>();
        var concurrentGroups = new HashSet<string>(IdCompare);
        foreach (var channelId in channels)
        {
            var scopeTasks = TaskScopePlanner.TasksForScope(tasks, channelId);
            var entries = new List<CalendarEntry>();
            var hasEntry = false;
            var entryIndex = 0;
            var usedPlaceholders = new HashSet<string>(IdCompare);
            foreach (var task in scopeTasks)
            {
                if (task.IsFinishTask) continue;
                hasEntry = true;
                if (task.IsWaitTask)
                {
                    entries.Add(new CalendarEntry
                    {
                        TaskId = "",
                        Enabled = task.Enabled,
                        WaitSeconds = Math.Clamp(task.WaitSeconds, 0, 3600),
                        WaitTiming = WaitTimings.Normalize(task.WaitTiming),
                    });
                    entryIndex++;
                    continue;
                }

                if (!task.IsScriptTask) continue;
                if (!taskDefinitions.TryGetValue(task, out var definitionId))
                {
                    report.UnmappedQueueTasks.Add(task.DisplayName);
                    entries.Add(PlaceholderEntry(
                        "legacy-queues", channelId, entryIndex,
                        NormalizeId(task.DailyPlanId), task.Enabled,
                        libraryIds, usedPlaceholders));
                    entryIndex++;
                    continue;
                }

                entries.Add(new CalendarEntry
                {
                    TaskId = definitionId,
                    Enabled = task.Enabled,
                    WaitSeconds = 0,
                    WaitTiming = WaitTimings.AfterConnect,
                });
                entryIndex++;
                if (!string.IsNullOrWhiteSpace(task.ConcurrentGroup))
                    concurrentGroups.Add(channelId + "\u001f" + task.ConcurrentGroup.Trim());
            }

            if (!hasEntry) continue;
            queues.Add(new CalendarQueue
            {
                ChannelId = channelId,
                Enabled = enabled.TryGetValue(channelId, out var isEnabled) && isEnabled,
                Finish = ResolveFinish(tasks, channelId),
                Entries = entries,
            });
        }

        if (concurrentGroups.Count > 0)
        {
            report.QueueNotes.Add(
                $"旧队列包含 {concurrentGroups.Count} 个并发组，日历手动时段不能等价表达，转换后按通道内顺序执行。");
        }

        return new CalendarSlot
        {
            Id = StableId("calendar-slot:legacy-queues"),
            Time = null,
            Queues = queues,
        };
    }

    private static void ConvertLegacyRuns(
        Dictionary<string, DailyRunRecord>? source,
        IReadOnlyDictionary<string, TaskConfig> tasksByLegacyId,
        CalendarDocument document,
        DateOnly today,
        ImportReport report)
    {
        if (source is null) return;
        var todayKey = DailyCalendar.Key(today);
        foreach (var pair in source.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!DateOnly.TryParseExact(pair.Key, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date))
            {
                report.InvalidDateKeys.Add(pair.Key);
                continue;
            }
            if (pair.Value is not { } record) continue;

            var day = DailyCalendar.Key(date);
            var existing = document.Runs.FirstOrDefault(run =>
                run is not null && IdCompare.Equals(run.Day, day)
                && run.SlotId == "*" && run.ChannelId == "*");
            if (existing is not null)
            {
                report.ExistingRuns++;
                if (!string.IsNullOrWhiteSpace(record.Token)
                    && !string.Equals(existing.Token, record.Token, StringComparison.Ordinal))
                    report.RunDiffs.Add(day);
                continue;
            }

            var token = string.IsNullOrWhiteSpace(record.Token)
                ? StableId("legacy-run:" + day + ":" + record.ClaimedAt.ToString("O"))
                : record.Token!;
            var names = new List<string>();
            foreach (var channel in record.Snapshot?.Channels ?? new List<DailyChannelChoice>())
            {
                foreach (var rawId in channel.TaskIds ?? new List<string>())
                {
                    var id = NormalizeId(rawId);
                    names.Add(tasksByLegacyId.TryGetValue(id, out var task)
                        ? task.DisplayName
                        : "缺失任务(" + id + ")");
                }
            }

            document.Runs.Add(new CalendarRun
            {
                Day = day,
                SlotId = "*",
                ChannelId = "*",
                Token = token,
                BatchId = record.BatchId,
                Status = "legacy",
                Time = null,
                TaskNames = names,
                ClaimedAt = record.ClaimedAt,
            });
            report.AddedRuns++;
            if (IdCompare.Equals(day, todayKey)) report.TodayRunMigrated = true;
        }
    }

    private static void CompareLegacyRules(
        CalendarDocument document,
        bool weekSame,
        List<CalendarSlot>? legacyDaily,
        IReadOnlyList<List<CalendarSlot>> legacyWeek,
        IReadOnlyDictionary<string, List<CalendarSlot>> legacyDays,
        ImportReport report, bool ignoreTaskIds = false)
    {
        if (weekSame && legacyDaily is { Count: > 0 })
        {
            if (document.Daily.Count == 0)
                report.RuleDiffs.Add(document.Migrated
                    ? "每日规则当前为空，未自动恢复旧规则"
                    : "每日规则未写入：当前已有其他规则，保留现有继承关系");
            else if (!SameSlots(document.Daily, legacyDaily ?? new List<CalendarSlot>(), ignoreTaskIds))
                report.RuleDiffs.Add("每日规则已存在且与旧日历不同，未覆盖");
        }
        else if (!weekSame)
        {
            for (var day = 0; day < 7; day++)
            {
                if (!document.Week.TryGetValue(day, out var current))
                    report.RuleDiffs.Add($"{DailyCalendar.WeekNames[day]}规则未写入");
                else if (!SameSlots(current, legacyWeek[day], ignoreTaskIds))
                    report.RuleDiffs.Add($"{DailyCalendar.WeekNames[day]}规则已存在且不同，未覆盖");
            }
        }

        foreach (var pair in legacyDays)
        {
            if (!document.Days.TryGetValue(pair.Key, out var current))
                report.RuleDiffs.Add($"{pair.Key} 的指定日期规则未写入");
            else if (!SameSlots(current, pair.Value, ignoreTaskIds))
                report.RuleDiffs.Add($"{pair.Key} 的指定日期规则已存在且不同，未覆盖");
        }
    }

    private static bool SameSlots(
        IReadOnlyList<CalendarSlot>? left,
        IReadOnlyList<CalendarSlot>? right, bool ignoreTaskIds = false)
    {
        left ??= Array.Empty<CalendarSlot>();
        right ??= Array.Empty<CalendarSlot>();
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (a is null || b is null)
            {
                if (!ReferenceEquals(a, b)) return false;
                continue;
            }
            if (!string.Equals(a.Id, b.Id, StringComparison.Ordinal)
                || !string.Equals(a.Time, b.Time, StringComparison.Ordinal))
                return false;
            var aq = a.Queues ?? new List<CalendarQueue>();
            var bq = b.Queues ?? new List<CalendarQueue>();
            if (aq.Count != bq.Count) return false;
            for (var q = 0; q < aq.Count; q++)
            {
                var x = aq[q];
                var y = bq[q];
                if (x is null || y is null)
                {
                    if (!ReferenceEquals(x, y)) return false;
                    continue;
                }
                if (!IdCompare.Equals(x.ChannelId, y.ChannelId)
                    || x.Enabled != y.Enabled
                    || !string.Equals(SessionFinishModes.Normalize(x.Finish),
                        SessionFinishModes.Normalize(y.Finish), StringComparison.Ordinal))
                    return false;
                var xe = x.Entries ?? new List<CalendarEntry>();
                var ye = y.Entries ?? new List<CalendarEntry>();
                if (xe.Count != ye.Count) return false;
                for (var e = 0; e < xe.Count; e++)
                {
                    var p = xe[e];
                    var r = ye[e];
                    if (p is null || r is null)
                    {
                        if (!ReferenceEquals(p, r)) return false;
                        continue;
                    }
                    var compareId = !ignoreTaskIds || string.IsNullOrEmpty(p.TaskId) || string.IsNullOrEmpty(r.TaskId);
                    if (compareId && !IdCompare.Equals(p.TaskId, r.TaskId)
                        || p.Enabled != r.Enabled
                        || p.WaitSeconds != r.WaitSeconds
                        || !string.Equals(WaitTimings.Normalize(p.WaitTiming),
                            WaitTimings.Normalize(r.WaitTiming), StringComparison.Ordinal))
                        return false;
                }
            }
        }
        return true;
    }

    private static CalendarEntry PlaceholderEntry(
        string slotSeed,
        string channelId,
        int index,
        string rawId,
        bool enabled,
        IReadOnlySet<string> libraryIds,
        ISet<string> used)
    {
        var candidate = rawId;
        if (candidate.Length == 0
            || libraryIds.Contains(candidate)
            || used.Contains(candidate))
        {
            var seed = "unresolved-ref:"
                + slotSeed + ":" + NormalizeId(channelId).ToLowerInvariant()
                + ":" + index.ToString(CultureInfo.InvariantCulture)
                + ":" + rawId;
            var attempt = 0;
            do
            {
                candidate = "missing:" + StableId(
                    attempt == 0
                        ? seed
                        : seed + ":" + attempt.ToString(CultureInfo.InvariantCulture));
                attempt++;
            }
            while (libraryIds.Contains(candidate) || used.Contains(candidate));
        }

        used.Add(candidate);
        return new CalendarEntry
        {
            TaskId = candidate,
            Enabled = enabled,
            WaitSeconds = 0,
            WaitTiming = WaitTimings.AfterConnect,
        };
    }

    private static List<string> FindUnresolvedRuleReferences(CalendarDocument document)
    {
        var definitions = BuildLookup(document.Library,
            definition => NormalizeId(definition.Id));
        var unresolved = new HashSet<string>(IdCompare);
        CollectUnresolved(document.Daily, definitions, unresolved);
        if (document.Week is not null)
        {
            foreach (var slots in document.Week.Values)
                CollectUnresolved(slots, definitions, unresolved);
        }
        if (document.Days is not null)
        {
            foreach (var slots in document.Days.Values)
                CollectUnresolved(slots, definitions, unresolved);
        }
        return unresolved.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void CollectUnresolved(
        IEnumerable<CalendarSlot>? slots,
        IReadOnlyDictionary<string, List<TaskDefinition>> definitions,
        ISet<string> unresolved)
    {
        foreach (var slot in slots ?? Array.Empty<CalendarSlot>())
        {
            if (slot?.Queues is null) continue;
            foreach (var queue in slot.Queues)
            {
                if (queue?.Entries is null) continue;
                foreach (var entry in queue.Entries)
                {
                    var taskId = NormalizeId(entry?.TaskId);
                    if (taskId.Length == 0) continue;
                    if (!definitions.TryGetValue(taskId, out var matches)
                        || matches.Count != 1
                        || matches[0].Task is null)
                        unresolved.Add(taskId);
                }
            }
        }
    }

    private static string ResolveFinish(IReadOnlyList<TaskConfig> tasks, string? channelId)
    {
        var scopeTasks = TaskScopePlanner.TasksForScope(tasks, channelId);
        return SessionFinishModes.Normalize(TaskTypeResolver.ResolveSessionFinish(scopeTasks));
    }

    private static bool SameTask(TaskConfig? left, TaskConfig? right)
    {
        if (left is null || right is null) return left is null && right is null;
        return string.Equals(JsonSerializer.Serialize(CloneLibraryTask(left)),
            JsonSerializer.Serialize(CloneLibraryTask(right)), StringComparison.Ordinal);
    }

    private static TaskConfig CloneLibraryTask(TaskConfig source)
    {
        var copy = source.Clone();
        if (!TaskCompatibilityGuard.IsLegacyMasTask(copy)) copy.Enabled = true;
        copy.ChannelId = string.Empty;
        copy.ChannelDisplay = string.Empty;
        copy.Order = 1;
        copy.ScopeOrder = 0;
        copy.ConcurrentGroup = string.Empty;
        copy.ConcurrentPolicy = ConcurrentPolicies.WaitAll;
        copy.DailyPlanId = null;
        copy.McpTaskId = null;
        copy.IsSelected = false;
        copy.IsCurrent = false;
        copy.StatusTone = "Idle";
        copy.BadgeText = "空闲";
        copy.TogglePending = false;
        copy.IsSubtaskExpanded = true;
        return copy;
    }

    private static string TaskDefinitionId(ScriptRow row, bool uniqueLegacyId, int occurrence)
    {
        if (uniqueLegacyId)
            return StableId("legacy-task:" + row.RawId.ToLowerInvariant());
        if (row.RawId.Length > 0)
            return StableId("legacy-task-duplicate:" + row.RawId.ToLowerInvariant()
                + ":" + occurrence.ToString(CultureInfo.InvariantCulture));
        return StableId("legacy-task-missing:" + MissingTaskIdentity(row.Task)
            + ":" + occurrence.ToString(CultureInfo.InvariantCulture));
    }

    private static string MissingTaskIdentity(TaskConfig task)
    {
        return NormalizeId(task.ChannelId).ToLowerInvariant()
            + ":" + task.Order.ToString(CultureInfo.InvariantCulture)
            + ":" + task.Name
            + ":" + task.ScriptPath;
    }

    private static string StableId(string seed)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        return Convert.ToHexString(bytes.AsSpan(0, 16)).ToLowerInvariant();
    }

    private static string NormalizeId(string? value) => (value ?? string.Empty).Trim();

    private static Dictionary<string, List<TaskDefinition>> BuildLookup(
        IEnumerable<TaskDefinition>? library,
        Func<TaskDefinition, string> keySelector)
    {
        var result = new Dictionary<string, List<TaskDefinition>>(IdCompare);
        foreach (var definition in library ?? Array.Empty<TaskDefinition>())
        {
            if (definition is null) continue;
            var key = keySelector(definition);
            if (key.Length == 0) continue;
            if (!result.TryGetValue(key, out var list))
            {
                list = new List<TaskDefinition>();
                result[key] = list;
            }
            list.Add(definition);
        }
        return result;
    }

    internal static bool HasAnyRules(CalendarDocument document) =>
        document.Daily.Count > 0 || document.Week.Count > 0 || document.Days.Count > 0;

    private static void EnsureCollections(CalendarDocument document)
    {
        document.Library ??= new List<TaskDefinition>();
        document.Daily ??= new List<CalendarSlot>();
        document.Week ??= new Dictionary<int, List<CalendarSlot>>();
        document.Days ??= new Dictionary<string, List<CalendarSlot>>();
        document.Runs ??= new List<CalendarRun>();
        document.Bindings ??= new List<CalendarBinding>();
    }

    private static string BuildSummary(
        ImportReport report,
        bool includeQueues,
        bool migrated,
        IReadOnlyList<string> unresolvedRefs)
    {
        var builder = new StringBuilder();
        builder.AppendLine("已生成迁移预览，尚未写入文件。");
        builder.Append("- 任务库：新增 ")
            .Append(report.AddedTasks)
            .Append(" 项，已有 ")
            .Append(report.ExistingTasks)
            .Append(" 项");
        if (report.DifferentTasks.Count > 0)
            builder.Append("（其中 ").Append(report.DifferentTasks.Count).Append(" 项与旧配置不同，保留当前定义）");
        builder.AppendLine("。");
        builder.Append("- 日历规则：新增每日 ")
            .Append(report.DailyRulesAdded)
            .Append(" 项、星期 ")
            .Append(report.WeekRulesAdded)
            .Append(" 项、指定日期 ")
            .Append(report.DayRulesAdded)
            .Append(" 项");
        if (report.RestDaysAdded > 0)
            builder.Append("（含 ").Append(report.RestDaysAdded).Append(" 个休息日）");
        builder.AppendLine("。");
        builder.Append("- 旧派发记录：新增 ")
            .Append(report.AddedRuns)
            .Append(" 条，已有 ")
            .Append(report.ExistingRuns)
            .AppendLine(" 条；旧记录使用“*”阻止同日再次派发。");

        if (includeQueues)
        {
            if (report.QueueChannelsConverted > 0)
                builder.Append("- 旧队列：已转换为手动每日时段，包含 ")
                    .Append(report.QueueChannelsConverted)
                    .AppendLine(" 条通道队列。");
            else
                builder.AppendLine("- 旧队列：本次未转换。");
        }
        else
        {
            builder.AppendLine("- 旧队列：未转换。");
        }

        if (report.TodayRunMigrated)
            builder.AppendLine("- 今天已有旧派发记录，已写入通配占用；迁移后的安排今天不会自动重跑。");
        if (migrated)
        {
            builder.AppendLine(report.RuleDiffs.Count == 0
                ? "- 迁移标记：已设为已迁移；原有日历模式、修订号和绑定保持不变。"
                : "- 迁移标记：已设为已迁移；当前已有规则保持不变，未覆盖差异见下方。");
        }
        else if (unresolvedRefs.Count > 0)
        {
            builder.AppendLine(
                "- 迁移标记：规则中仍有未解析的任务引用，保持未完成；请移除或重新选择占位项。");
        }
        else
        {
            builder.AppendLine("- 迁移标记：没有可导入的旧版任务或日历，未设置迁移标记。");
        }

        AppendDetails(builder, "差异与未覆盖项", report.RuleDiffs);
        AppendDetails(builder, "任务库差异", report.DifferentTasks.Select(
            name => $"「{name}」已在任务库中修改，保留当前版本"));
        AppendDetails(builder, "任务库匹配冲突", report.TaskCollisions.Select(
            name => $"「{name}」无法唯一对应现有任务库条目，未覆盖"));
        AppendDetails(builder, "无法唯一鉴别的后增旧任务", report.SkippedUnidentifiedTasks.Select(
            name => $"「{name}」缺少唯一旧 ID，已迁移后未自动新增"));
        AppendDetails(builder, "重复旧任务 ID", report.DuplicateTaskIds.Select(
            id => $"{id} 对应多个任务，未猜配日历引用，请重新选择"));
        AppendDetails(builder, "缺少旧任务 ID", report.MissingTaskIds.Select(
            name => $"「{name}」没有唯一旧任务 ID；首次导入仍独立建库，但不能用于自动匹配旧日历"));
        AppendDetails(builder, "缺失引用", report.MissingTaskRefs.Distinct(IdCompare).Select(
            id => migrated
                ? $"旧日历引用了未找到的任务 {id}；当前规则未覆盖，必要时请手动处理"
                : $"未找到任务 {id}，已在规则中保留占位引用，请移除或重新选择"));
        AppendDetails(builder, "无法唯一匹配的引用", report.AmbiguousTaskRefs.Distinct(IdCompare).Select(
            id => migrated
                ? $"旧日历引用的任务 {id} 无法唯一匹配；当前规则未覆盖"
                : $"任务 {id} 无法唯一匹配，已保留占位引用，未猜配归属，请重新选择"));
        AppendDetails(builder, "规则中仍无法解析的引用", unresolvedRefs.Select(
            id => $"任务 {id} 在任务库中不存在或 ID 不唯一，请移除或重新选择"));
        AppendDetails(builder, "无效日期键", report.InvalidDateKeys.Select(
            key => $"忽略无效日期 {key}"));
        AppendDetails(builder, "无效任务库 ID", report.InvalidLibraryIds);
        AppendDetails(builder, "旧派发记录差异", report.RunDiffs.Select(
            day => $"{day} 已有内容不同的通配派发记录，未覆盖"));
        AppendDetails(builder, "未映射的旧队列任务", report.UnmappedQueueTasks);
        AppendDetails(builder, "迁移提示", report.CalendarNotes);
        AppendDetails(builder, "队列提示", report.QueueNotes);
        return builder.ToString().TrimEnd();
    }

    private static void AppendDetails(
        StringBuilder builder,
        string title,
        IEnumerable<string> values)
    {
        var items = values.Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal).ToList();
        if (items.Count == 0) return;
        builder.AppendLine(title + "：");
        foreach (var item in items.Take(12))
            builder.Append("- ").AppendLine(item);
        if (items.Count > 12)
            builder.Append("- 另有 ").Append(items.Count - 12).AppendLine(" 项未展开。");
    }

    private sealed record ScriptRow(TaskConfig Task, string RawId);
    private sealed record BackupEntry(string Kind, string Source, string FileName, bool Exists, long Bytes, string? Sha256);
    private sealed record BackupManifest(DateTimeOffset CreatedAt, IReadOnlyList<BackupEntry> Entries);

    private sealed class ImportReport
    {
        internal int AddedTasks;
        internal int ExistingTasks;
        internal int DailyRulesAdded;
        internal int WeekRulesAdded;
        internal int DayRulesAdded;
        internal int RestDaysAdded;
        internal int AddedRuns;
        internal int ExistingRuns;
        internal int QueueChannelsConverted;
        internal bool TodayRunMigrated;
        internal readonly List<string> DifferentTasks = new();
        internal readonly List<string> TaskCollisions = new();
        internal readonly List<string> SkippedUnidentifiedTasks = new();
        internal readonly List<string> DuplicateTaskIds = new();
        internal readonly List<string> MissingTaskIds = new();
        internal readonly List<string> MissingTaskRefs = new();
        internal readonly List<string> AmbiguousTaskRefs = new();
        internal readonly List<string> InvalidDateKeys = new();
        internal readonly List<string> InvalidLibraryIds = new();
        internal readonly List<string> RunDiffs = new();
        internal readonly List<string> UnmappedQueueTasks = new();
        internal readonly List<string> RuleDiffs = new();
        internal readonly List<string> CalendarNotes = new();
        internal readonly List<string> QueueNotes = new();
    }
}
