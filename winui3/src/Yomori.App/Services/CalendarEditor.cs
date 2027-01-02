using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed class CalendarEditor
{
    private const int UndoLimit = 20;
    private const int SaveAttempts = 5;
    private static readonly JsonSerializerOptions CompareJson = new() { WriteIndented = false };
    private static readonly string[] WeekNames = { "周一", "周二", "周三", "周四", "周五", "周六", "周日" };

    private readonly CalendarStore? _store;
    private readonly Func<CalendarDocument>? _snapshot;
    private readonly List<UndoEntry> _undo = new();
    private CalendarDocument _saved;
    private CalendarDocument _document;

    public CalendarDocument Document => _document;
    public bool IsDirty => !SameDraft(_saved, _document);
    public bool CanUndo => _undo.Count > 0;

    internal CalendarEditor(Func<CalendarDocument> snapshot)
    {
        _snapshot = snapshot;
        _document = snapshot();
        _saved = _document.Copy();
    }

    public CalendarEditor(CalendarStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        var loaded = ReadStore();
        _saved = loaded.Copy();
        _document = loaded.Copy();
    }

    public List<CalendarSlot> Slots(string key)
    {
        var rule = ParseKey(key);
        var result = new List<CalendarSlot>();
        foreach (var slot in EffectiveSlots(rule))
        {
            if (slot is not null) result.Add(slot.Copy());
        }
        return result;
    }

    public bool IsInherited(string key)
    {
        var rule = ParseKey(key);
        return rule.Kind != RuleKind.Daily && !HasExplicit(rule);
    }

    public string SourceKey(string key)
    {
        var rule = ParseKey(key);
        if (rule.Kind == RuleKind.Daily) return "daily";
        if (rule.Kind == RuleKind.Week) return HasExplicit(rule) ? rule.Key : "daily";
        if (_document.Days is not null && _document.Days.ContainsKey(rule.DateKey!)) return rule.Key;
        return _document.Week is not null && _document.Week.ContainsKey(rule.Weekday)
            ? $"w{rule.Weekday}"
            : "daily";
    }

    public void Edit(string key, Action<List<CalendarSlot>> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        TryEdit(key, slots => { change(slots); return true; });
    }

    // False discards the working copy *before* normalizing or materializing an inherited rule.
    public bool TryEdit(string key, Func<List<CalendarSlot>, bool> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var rule = ParseKey(key);
        var working = Slots(rule.Key);
        if (!change(working)) return false;
        var before = _document.Copy();
        var normalized = NormalizeSlots(working, rule.Key);
        if (rule.Kind == RuleKind.Daily)
        {
            _document.Daily = normalized;
        }
        else if (rule.Kind == RuleKind.Week)
        {
            _document.Week ??= new Dictionary<int, List<CalendarSlot>>();
            _document.Week[rule.Weekday] = normalized;
        }
        else
        {
            _document.Days ??= new Dictionary<string, List<CalendarSlot>>();
            _document.Days[rule.DateKey!] = normalized;
        }
        if (SameDraft(before, _document)) return false;
        RecordUndo(rule.Key, before);
        return true;
    }

    public void Restore(string key)
    {
        var rule = ParseKey(key);
        if (rule.Kind == RuleKind.Daily)
            throw new InvalidOperationException("每日循环没有可恢复的继承来源。");
        var before = _document.Copy();
        var changed = false;
        if (rule.Kind == RuleKind.Week)
        {
            if (_document.Week is not null) changed = _document.Week.Remove(rule.Weekday);
        }
        else if (_document.Days is not null)
        {
            changed = _document.Days.Remove(rule.DateKey!);
        }
        if (changed) RecordUndo(rule.Key, before);
    }

    public void Update(Action<CalendarDocument> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var working = _document.Copy();
        change(working);
        NormalizeDraft(working);
        if (SameDraft(_document, working)) return;
        var before = _document;
        _document = working;
        RecordUndo("", before);
    }

    public string Undo()
    {
        if (_undo.Count == 0) return "";
        var index = _undo.Count - 1;
        var entry = _undo[index];
        _undo.RemoveAt(index);
        var current = _document;
        var restored = entry.Snapshot.Copy();
        restored.Revision = _saved.Revision;
        restored.Runs = current.Runs;
        if (_snapshot != null)
        {
            // A desktop rule edit never owns task definitions or global switches.
            restored.Library = current.Library;
            restored.CalendarMode = current.CalendarMode;
            restored.Migrated = current.Migrated;
        }
        _document = restored;
        return entry.Key;
    }

    public void Save()
    {
        if (_store is null) throw new InvalidOperationException("请由后台确认排期保存。");
        for (var attempt = 0; attempt < SaveAttempts; attempt++)
        {
            var latest = ReadStore();
            var merged = MergeForSave(latest);
            if (!IsDirty || _store.Save(merged, latest.Revision))
            {
                AdoptSynced(merged);
                return;
            }
        }
        throw new InvalidOperationException("保存冲突：日历数据正被其他操作持续修改，未能写入；当前草稿已保留，请重试。");
    }

    public void Reload() => AdoptSynced(ReadStore());

    internal void AcceptSaved(CalendarDocument submitted, long revision)
    {
        var saved = ReadStore();
        if (saved.Revision != revision || revision != submitted.Revision + 1 ||
            _saved.Revision != submitted.Revision || !SameRules(saved, submitted))
            throw new InvalidOperationException("保存冲突，后台排期已变化。当前草稿已保留。");
        if (SameRules(_document, submitted))
        {
            AdoptSynced(saved);
            return;
        }
        // Changes made after the request was packed still belong to this editor.
        _saved = saved.Copy();
        _document.Revision = saved.Revision;
        _document.Runs = CloneRuns(saved.Runs);
    }

    public void RefreshLibrary()
    {
        var latest = ReadStore();
        if (!IsDirty && !CanUndo)
        {
            AdoptSynced(latest);
            return;
        }
        var latestCopy = latest.Copy();
        var mergedLibrary = MergeLibrary(_saved.Library, _document.Library, latestCopy.Library, "任务库");
        var draftLibrary = CloneLibrary(mergedLibrary);
        var savedLibrary = CloneLibrary(latestCopy.Library);
        var draftRuns = CloneRuns(latestCopy.Runs);
        var savedRuns = CloneRuns(latestCopy.Runs);
        var next = _document.Copy();
        next.Library = draftLibrary;
        next.Runs = draftRuns;
        _document = next;
        _saved.Library = savedLibrary;
        _saved.Runs = savedRuns;
        foreach (var entry in _undo)
            entry.Snapshot.Library = CloneLibrary(next.Library);
    }

    public void SetMode(bool active)
    {
        if (_store is null) throw new InvalidOperationException("请由后台确认日历模式。");
        if (IsDirty)
            throw new InvalidOperationException("存在未保存的日历草稿，不能切换日历模式；请先保存或放弃草稿。");
        for (var attempt = 0; attempt < SaveAttempts; attempt++)
        {
            var latest = ReadStore();
            if (latest.CalendarMode == active)
            {
                AdoptSynced(latest);
                return;
            }
            var next = latest.Copy();
            next.CalendarMode = active;
            if (_store.Save(next, latest.Revision))
            {
                AdoptSynced(next);
                return;
            }
        }
        throw new InvalidOperationException("保存冲突：日历模式正被其他操作修改，未能切换；请重试。");
    }

    private void AdoptSynced(CalendarDocument document)
    {
        _document = document.Copy();
        _saved = document.Copy();
        _undo.Clear();
    }

    private CalendarDocument ReadStore()
    {
        var document = _snapshot is null ? _store!.Read() : _snapshot();
        return document ?? throw new InvalidDataException("无法读取日历配置。");
    }

    private CalendarDocument MergeForSave(CalendarDocument latest)
    {
        var latestCopy = latest.Copy();
        var merged = _document.Copy();
        merged.Revision = latestCopy.Revision;
        merged.CalendarMode = MergeScalar("日历模式", _saved.CalendarMode, merged.CalendarMode, latestCopy.CalendarMode);
        merged.Migrated = MergeScalar("迁移状态", _saved.Migrated, merged.Migrated, latestCopy.Migrated);
        merged.Daily = MergeRule(
            "每日循环",
            true, _saved.Daily ?? new(),
            true, merged.Daily ?? new(),
            true, latestCopy.Daily ?? new()).Slots ?? new();
        merged.Week = MergeWeek(_saved.Week, merged.Week, latestCopy.Week);
        merged.Days = MergeDays(_saved.Days, merged.Days, latestCopy.Days);
        merged.Library = MergeLibrary(_saved.Library, merged.Library, latestCopy.Library, "任务库");
        merged.Bindings = MergeBindings(_saved.Bindings, merged.Bindings, latestCopy.Bindings) ?? new();
        merged.Runs = MergeRuns(_saved, _document, latestCopy);
        return merged;
    }

    private static List<CalendarRun> MergeRuns(
        CalendarDocument baseline,
        CalendarDocument local,
        CalendarDocument remote)
    {
        var result = new List<CalendarRun>();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var run in remote.Runs ?? new())
        {
            if (run is null || !known.Add(RunKey(run))) continue;
            result.Add(run.Copy());
        }
        if (local.Migrated && !baseline.Migrated)
        {
            foreach (var run in local.Runs ?? new())
            {
                if (run is null || !known.Add(RunKey(run))) continue;
                result.Add(run.Copy());
            }
        }
        return result;
    }

    private static string RunKey(CalendarRun run) =>
        (run.Day ?? "") + "\u001f" + (run.SlotId ?? "") + "\u001f" + (run.ChannelId ?? "");

    private static Dictionary<int, List<CalendarSlot>> MergeWeek(
        Dictionary<int, List<CalendarSlot>>? baseline,
        Dictionary<int, List<CalendarSlot>>? local,
        Dictionary<int, List<CalendarSlot>>? remote)
    {
        baseline ??= new();
        local ??= new();
        remote ??= new();
        ValidateWeekMap(baseline, "已保存的每周循环");
        ValidateWeekMap(local, "每周循环草稿");
        ValidateWeekMap(remote, "最新每周循环");
        var result = new Dictionary<int, List<CalendarSlot>>();
        for (var day = 0; day < 7; day++)
        {
            var merged = MergeRule(
                $"每周循环（{WeekNames[day]}）",
                baseline.TryGetValue(day, out var baseSlots), baseSlots,
                local.TryGetValue(day, out var localSlots), localSlots,
                remote.TryGetValue(day, out var remoteSlots), remoteSlots);
            if (merged.Present) result[day] = merged.Slots ?? new();
        }
        return result;
    }

    private static Dictionary<string, List<CalendarSlot>> MergeDays(
        Dictionary<string, List<CalendarSlot>>? baseline,
        Dictionary<string, List<CalendarSlot>>? local,
        Dictionary<string, List<CalendarSlot>>? remote)
    {
        baseline ??= new();
        local ??= new();
        remote ??= new();
        ValidateDateMap(baseline, "已保存的指定日期");
        ValidateDateMap(local, "指定日期草稿");
        ValidateDateMap(remote, "最新指定日期");
        var keys = baseline.Keys.Concat(local.Keys).Concat(remote.Keys)
            .Distinct(StringComparer.Ordinal).OrderBy(key => key, StringComparer.Ordinal);
        var result = new Dictionary<string, List<CalendarSlot>>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var merged = MergeRule(
                $"指定日期 {key}",
                baseline.TryGetValue(key, out var baseSlots), baseSlots,
                local.TryGetValue(key, out var localSlots), localSlots,
                remote.TryGetValue(key, out var remoteSlots), remoteSlots);
            if (merged.Present) result[key] = merged.Slots ?? new();
        }
        return result;
    }

    private static (bool Present, List<CalendarSlot>? Slots) MergeRule(
        string label,
        bool basePresent, List<CalendarSlot>? baseSlots,
        bool localPresent, List<CalendarSlot>? localSlots,
        bool remotePresent, List<CalendarSlot>? remoteSlots)
    {
        var localChanged = !SameRule(basePresent, baseSlots, localPresent, localSlots);
        var remoteChanged = !SameRule(basePresent, baseSlots, remotePresent, remoteSlots);
        if (!localChanged) return (remotePresent, remotePresent ? CopySlots(remoteSlots) : null);
        if (!remoteChanged) return (localPresent, localPresent ? CopySlots(localSlots) : null);
        if (SameRule(localPresent, localSlots, remotePresent, remoteSlots))
            return (localPresent, localPresent ? CopySlots(localSlots) : null);
        throw Conflict($"{label}已被其他操作修改");
    }

    private static List<TaskDefinition> MergeLibrary(
        List<TaskDefinition>? baseline,
        List<TaskDefinition>? local,
        List<TaskDefinition>? remote,
        string label)
    {
        var baseMap = IndexLibrary(baseline, $"{label}已保存版本");
        var localMap = IndexLibrary(local, $"{label}草稿");
        var remoteMap = IndexLibrary(remote, $"{label}最新版本");
        var ids = new HashSet<string>(baseMap.Keys, StringComparer.OrdinalIgnoreCase);
        ids.UnionWith(localMap.Keys);
        ids.UnionWith(remoteMap.Keys);
        var chosen = new Dictionary<string, TaskDefinition?>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            var basePresent = baseMap.TryGetValue(id, out var baseItem);
            var localPresent = localMap.TryGetValue(id, out var localItem);
            var remotePresent = remoteMap.TryGetValue(id, out var remoteItem);
            var localChanged = !SameLibraryItem(basePresent, baseItem, localPresent, localItem);
            var remoteChanged = !SameLibraryItem(basePresent, baseItem, remotePresent, remoteItem);
            if (!localChanged)
            {
                chosen[id] = remotePresent ? remoteItem : null;
            }
            else if (!remoteChanged)
            {
                chosen[id] = localPresent ? localItem : null;
            }
            else if (SameLibraryItem(localPresent, localItem, remotePresent, remoteItem))
            {
                chosen[id] = localPresent ? localItem : null;
            }
            else
            {
                var name = localItem?.Task?.Name ?? remoteItem?.Task?.Name ?? baseItem?.Task?.Name ?? id;
                throw Conflict($"{label}中的任务“{name}”（{id}）被冲突修改");
            }
        }

        var baseOrder = LibraryIds(baseline);
        var localOrder = LibraryIds(local);
        var remoteOrder = LibraryIds(remote);
        var localReordered = !SameRelativeOrder(baseOrder, localOrder);
        var remoteReordered = !SameRelativeOrder(baseOrder, remoteOrder);
        List<string> order;
        if (localReordered && remoteReordered
            && !BaseRelativeOrder(localOrder, baseOrder).SequenceEqual(
                BaseRelativeOrder(remoteOrder, baseOrder), StringComparer.OrdinalIgnoreCase))
        {
            throw Conflict($"{label}中的任务顺序被冲突修改");
        }
        if (localReordered)
        {
            order = new List<string>(localOrder);
            AppendMissing(order, remoteOrder, chosen);
        }
        else
        {
            order = new List<string>(remoteOrder);
            AppendMissing(order, localOrder, chosen);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<TaskDefinition>();
        foreach (var id in order)
        {
            if (chosen.TryGetValue(id, out var item) && item is not null && seen.Add(id)) result.Add(item);
        }
        foreach (var pair in chosen)
        {
            if (pair.Value is not null && seen.Add(pair.Key)) result.Add(pair.Value);
        }
        return result;
    }

    private static List<CalendarBinding>? MergeBindings(
        List<CalendarBinding>? baseline,
        List<CalendarBinding>? local,
        List<CalendarBinding>? remote)
    {
        var localChanged = !BindingsEqual(baseline, local);
        var remoteChanged = !BindingsEqual(baseline, remote);
        if (!localChanged) return remote;
        if (!remoteChanged) return local;
        if (BindingsEqual(local, remote)) return local;
        throw Conflict("通道覆盖配置已被其他操作修改");
    }

    private static T MergeScalar<T>(string label, T baseline, T local, T remote)
    {
        var comparer = EqualityComparer<T>.Default;
        var localChanged = !comparer.Equals(baseline, local);
        var remoteChanged = !comparer.Equals(baseline, remote);
        if (!localChanged) return remote;
        if (!remoteChanged) return local;
        if (comparer.Equals(local, remote)) return local;
        throw Conflict($"{label}已被其他操作修改");
    }

    private void RecordUndo(string key, CalendarDocument before)
    {
        _undo.Add(new UndoEntry(key, before.Copy()));
        if (_undo.Count > UndoLimit) _undo.RemoveAt(0);
    }

    private bool HasExplicit(RuleKey rule) => rule.Kind switch
    {
        RuleKind.Daily => true,
        RuleKind.Week => _document.Week is not null && _document.Week.ContainsKey(rule.Weekday),
        RuleKind.Day => _document.Days is not null && _document.Days.ContainsKey(rule.DateKey!),
        _ => false,
    };

    private List<CalendarSlot> EffectiveSlots(RuleKey rule)
    {
        if (rule.Kind == RuleKind.Daily) return _document.Daily ?? new();
        if (rule.Kind == RuleKind.Week) return EffectiveWeek(rule.Weekday);
        if (_document.Days is not null && _document.Days.TryGetValue(rule.DateKey!, out var daySlots))
            return daySlots ?? new();
        return EffectiveWeek(rule.Weekday);
    }

    private List<CalendarSlot> EffectiveWeek(int weekday) =>
        _document.Week is not null && _document.Week.TryGetValue(weekday, out var slots)
            ? slots ?? new()
            : _document.Daily ?? new();

    private void NormalizeDraft(CalendarDocument document)
    {
        document.Daily = NormalizeSlots(document.Daily, "daily");
        var week = new Dictionary<int, List<CalendarSlot>>();
        if (document.Week is not null)
        {
            foreach (var pair in document.Week)
            {
                if (pair.Key is < 0 or > 6)
                    throw new InvalidOperationException($"每周循环包含无效的星期索引：{pair.Key}。");
                week[pair.Key] = NormalizeSlots(pair.Value, $"w{pair.Key}");
            }
        }
        document.Week = week;
        var days = new Dictionary<string, List<CalendarSlot>>(StringComparer.Ordinal);
        if (document.Days is not null)
        {
            foreach (var pair in document.Days)
            {
                var key = ValidateDateKey(pair.Key);
                if (!days.TryAdd(key, NormalizeSlots(pair.Value, key)))
                    throw new InvalidOperationException($"指定日期中存在重复的日期键：{key}。");
            }
        }
        document.Days = days;
    }

    private List<CalendarSlot> NormalizeSlots(IEnumerable<CalendarSlot>? slots, string key)
    {
        var result = new List<CalendarSlot>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in slots ?? Array.Empty<CalendarSlot>())
        {
            if (source is null) continue;
            var slot = source.Copy();
            if (slot is null) continue;
            slot.Id = (slot.Id ?? "").Trim();
            if (slot.Id.Length == 0) slot.Id = Guid.NewGuid().ToString("N");
            if (!ids.Add(slot.Id))
                throw new InvalidOperationException($"规则“{key}”中存在重复的时段 ID“{slot.Id}”。");
            slot.Time = NormalizeTime(slot.Time, slot.Id);
            slot.Queues = NormalizeQueues(slot.Queues, key, slot.Id);
            result.Add(slot);
        }
        return result;
    }

    private static string? NormalizeTime(string? value, string slotId)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0) return null;
        if (!TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new InvalidOperationException($"时段“{slotId}”的时间“{text}”无效，应为 HH:mm。");
        return text;
    }

    private List<CalendarQueue> NormalizeQueues(
        IEnumerable<CalendarQueue>? queues,
        string key,
        string slotId)
    {
        var result = new List<CalendarQueue>();
        var channels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in queues ?? Array.Empty<CalendarQueue>())
        {
            if (source is null) continue;
            var channelId = (source.ChannelId ?? "").Trim();
            if (!channels.Add(channelId))
            {
                var label = channelId.Length == 0 ? "本地执行" : channelId;
                throw new InvalidOperationException($"规则“{key}”的时段“{slotId}”中通道“{label}”重复。");
            }
            result.Add(new CalendarQueue
            {
                ChannelId = channelId,
                Enabled = source.Enabled,
                Finish = SessionFinishModes.Normalize(source.Finish),
                Entries = NormalizeEntries(source.Entries),
            });
        }
        return result;
    }

    private List<CalendarEntry> NormalizeEntries(IEnumerable<CalendarEntry>? entries)
    {
        var result = new List<CalendarEntry>();
        var taskIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in entries ?? Array.Empty<CalendarEntry>())
        {
            if (source is null) continue;
            var taskId = (source.TaskId ?? "").Trim();
            // Older schedules may already contain repeated references. Keep every
            // existing row in Host snapshots when editing another channel or rule.
            if (_snapshot == null && taskId.Length > 0 && !taskIds.Add(taskId)) continue;
            result.Add(new CalendarEntry
            {
                TaskId = taskId,
                Enabled = source.Enabled,
                WaitSeconds = Math.Clamp(source.WaitSeconds, 0, 3600),
                WaitTiming = WaitTimings.Normalize(source.WaitTiming),
            });
        }
        return result;
    }

    private static void ValidateWeekMap(Dictionary<int, List<CalendarSlot>> map, string label)
    {
        foreach (var day in map.Keys)
        {
            if (day is < 0 or > 6)
                throw new InvalidOperationException($"{label}包含无效的星期索引：{day}。");
        }
    }

    private static void ValidateDateMap(Dictionary<string, List<CalendarSlot>> map, string label)
    {
        foreach (var key in map.Keys) ValidateDateKey(key, label);
    }

    private static string ValidateDateKey(string? key, string label = "指定日期")
    {
        if (string.IsNullOrWhiteSpace(key)
            || !DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            || date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) != key)
            throw new InvalidOperationException($"{label}包含无效的日期键“{key}”，应为 yyyy-MM-dd。");
        return key;
    }

    private static Dictionary<string, TaskDefinition> IndexLibrary(
        IEnumerable<TaskDefinition>? library,
        string label)
    {
        var result = new Dictionary<string, TaskDefinition>(StringComparer.OrdinalIgnoreCase);
        if (library is null) return result;
        foreach (var item in library)
        {
            if (item is null) throw new InvalidOperationException($"{label}包含空的任务定义。");
            var id = (item.Id ?? "").Trim();
            if (id.Length == 0) throw new InvalidOperationException($"{label}中存在缺少 ID 的任务定义。");
            if (!result.TryAdd(id, item))
                throw new InvalidOperationException($"{label}中存在重复的任务 ID“{id}”。");
        }
        return result;
    }

    private static List<string> LibraryIds(IEnumerable<TaskDefinition>? library)
    {
        var result = new List<string>();
        if (library is null) return result;
        foreach (var item in library)
        {
            if (item is not null) result.Add((item.Id ?? "").Trim());
        }
        return result;
    }

    private static bool SameRelativeOrder(List<string> baseline, List<string> candidate)
    {
        var candidateSet = new HashSet<string>(candidate, StringComparer.OrdinalIgnoreCase);
        var baselineSet = new HashSet<string>(baseline, StringComparer.OrdinalIgnoreCase);
        var baselineRemaining = baseline.Where(candidateSet.Contains).ToList();
        var candidateBaseline = candidate.Where(baselineSet.Contains).ToList();
        return baselineRemaining.SequenceEqual(candidateBaseline, StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> BaseRelativeOrder(List<string> order, List<string> baseline)
    {
        var baselineSet = new HashSet<string>(baseline, StringComparer.OrdinalIgnoreCase);
        return order.Where(baselineSet.Contains);
    }

    private static void AppendMissing(
        List<string> order,
        IEnumerable<string> candidates,
        Dictionary<string, TaskDefinition?> chosen)
    {
        var seen = new HashSet<string>(order, StringComparer.OrdinalIgnoreCase);
        foreach (var id in candidates)
        {
            if (chosen.ContainsKey(id) && seen.Add(id)) order.Add(id);
        }
    }

    private static bool SameLibraryItem(
        bool leftPresent, TaskDefinition? left,
        bool rightPresent, TaskDefinition? right) =>
        leftPresent == rightPresent && (!leftPresent || SameTaskDefinition(left, right));

    private static bool SameTaskDefinition(TaskDefinition? left, TaskDefinition? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return false;
        return string.Equals(left.Id, right.Id, StringComparison.OrdinalIgnoreCase)
            && left.Archived == right.Archived
            && string.Equals(left.LegacyId, right.LegacyId, StringComparison.Ordinal)
            && left.Version == right.Version
            && string.Equals(TaskSignature(left), TaskSignature(right), StringComparison.Ordinal);
    }

    private static string TaskSignature(TaskDefinition definition) =>
        definition.Task is null ? "null" : JsonSerializer.Serialize(definition.Task, CompareJson);

    private static bool SameDraft(CalendarDocument left, CalendarDocument right) =>
        left.CalendarMode == right.CalendarMode
        && left.Migrated == right.Migrated
        && LibraryEqual(left.Library, right.Library)
        && SameRules(left, right);

    private static bool SameRules(CalendarDocument left, CalendarDocument right) =>
        SlotsEqual(left.Daily, right.Daily)
        && MapEqual(left.Week, right.Week)
        && MapEqual(left.Days, right.Days)
        && BindingsEqual(left.Bindings, right.Bindings);

    private static bool LibraryEqual(List<TaskDefinition>? left, List<TaskDefinition>? right)
    {
        left ??= new();
        right ??= new();
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            if (!SameTaskDefinition(left[i], right[i])) return false;
        }
        return true;
    }

    private static bool BindingsEqual(List<CalendarBinding>? left, List<CalendarBinding>? right) =>
        string.Equals(
            JsonSerializer.Serialize(left, CompareJson),
            JsonSerializer.Serialize(right, CompareJson),
            StringComparison.Ordinal);

    private static bool MapEqual<TKey>(
        Dictionary<TKey, List<CalendarSlot>>? left,
        Dictionary<TKey, List<CalendarSlot>>? right) where TKey : notnull
    {
        left ??= new();
        right ??= new();
        if (left.Count != right.Count) return false;
        foreach (var pair in left)
        {
            if (!right.TryGetValue(pair.Key, out var other) || !SlotsEqual(pair.Value, other)) return false;
        }
        return true;
    }

    private static bool SameRule(
        bool leftPresent, List<CalendarSlot>? left,
        bool rightPresent, List<CalendarSlot>? right) =>
        leftPresent == rightPresent && (!leftPresent || SlotsEqual(left, right));

    private static bool SlotsEqual(List<CalendarSlot>? left, List<CalendarSlot>? right)
    {
        left ??= new();
        right ??= new();
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            if (!SlotEqual(left[i], right[i])) return false;
        }
        return true;
    }

    private static bool SlotEqual(CalendarSlot? left, CalendarSlot? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return false;
        return string.Equals(left.Id, right.Id, StringComparison.Ordinal)
            && string.Equals(left.Time, right.Time, StringComparison.Ordinal)
            && QueuesEqual(left.Queues, right.Queues);
    }

    private static bool QueuesEqual(List<CalendarQueue>? left, List<CalendarQueue>? right)
    {
        left ??= new();
        right ??= new();
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (ReferenceEquals(a, b)) continue;
            if (a is null || b is null) return false;
            if (!string.Equals(a.ChannelId, b.ChannelId, StringComparison.Ordinal)
                || a.Enabled != b.Enabled
                || !string.Equals(a.Finish, b.Finish, StringComparison.Ordinal)
                || !EntriesEqual(a.Entries, b.Entries))
                return false;
        }
        return true;
    }

    private static bool EntriesEqual(List<CalendarEntry>? left, List<CalendarEntry>? right)
    {
        left ??= new();
        right ??= new();
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (ReferenceEquals(a, b)) continue;
            if (a is null || b is null) return false;
            if (!string.Equals(a.TaskId, b.TaskId, StringComparison.Ordinal)
                || a.Enabled != b.Enabled
                || a.WaitSeconds != b.WaitSeconds
                || !string.Equals(a.WaitTiming, b.WaitTiming, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static List<CalendarSlot> CopySlots(List<CalendarSlot>? slots)
    {
        var result = new List<CalendarSlot>();
        if (slots is null) return result;
        foreach (var slot in slots)
        {
            if (slot is not null) result.Add(slot.Copy());
        }
        return result;
    }

    private static List<TaskDefinition> CloneLibrary(List<TaskDefinition>? library) =>
        new CalendarDocument { Library = library ?? new() }.Copy().Library ?? new();

    private static List<CalendarRun> CloneRuns(List<CalendarRun>? runs) =>
        new CalendarDocument { Runs = runs ?? new() }.Copy().Runs ?? new();

    private static InvalidOperationException Conflict(string detail) =>
        new($"冲突：{detail}；当前草稿已保留，请重新载入后再合并。");

    private static RuleKey ParseKey(string key)
    {
        if (key is null) throw new ArgumentNullException(nameof(key));
        var text = key.Trim();
        if (string.Equals(text, "daily", StringComparison.OrdinalIgnoreCase))
            return new RuleKey(RuleKind.Daily, 0, null, "daily");
        if (text.Length == 2
            && (text[0] == 'w' || text[0] == 'W')
            && text[1] >= '0' && text[1] <= '6')
        {
            var day = text[1] - '0';
            return new RuleKey(RuleKind.Week, day, null, $"w{day}");
        }
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            var dateKey = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var weekday = ((int)date.DayOfWeek + 6) % 7;
            return new RuleKey(RuleKind.Day, weekday, dateKey, dateKey);
        }
        throw new ArgumentException($"无效的规则 key“{key}”，应为 daily、w0 至 w6 或 yyyy-MM-dd。", nameof(key));
    }

    private enum RuleKind
    {
        Daily,
        Week,
        Day,
    }

    private readonly record struct RuleKey(RuleKind Kind, int Weekday, string? DateKey, string Key);

    private sealed class UndoEntry
    {
        public UndoEntry(string key, CalendarDocument snapshot)
        {
            Key = key;
            Snapshot = snapshot;
        }

        public string Key { get; }
        public CalendarDocument Snapshot { get; set; }
    }
}
