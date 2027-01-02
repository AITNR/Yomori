using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed class TaskLibrarySession
{
    private const int MaxSaveAttempts = 8;
    private static readonly JsonSerializerOptions FingerprintOptions = new();

    private readonly CalendarStore? _store;
    private readonly long? _expectedRevision;
    internal TaskLibrarySession(CalendarStore store, long expectedRevision) : this(store)
    {
        _expectedRevision = expectedRevision;
        if (Document.Revision != expectedRevision) throw new InvalidOperationException("任务库已变化。");
    }
    private readonly Func<CalendarDocument>? _snapshot;
    private TaskConfig? _baseline;
    private long _baselineVersion;
    private string? _selectedId;

    internal static TaskLibrarySession FromSnapshot(Func<CalendarDocument> snapshot) => new(snapshot);

    private TaskLibrarySession(Func<CalendarDocument> snapshot)
    {
        _snapshot = snapshot;
        Document = snapshot();
    }

    // Only the writer can apply the submitted fields. Never retry a Host edit against a newer revision.
    internal void SetSubmittedDraft(string? id, TaskConfig submitted)
    {
        if (id is null)
        {
            // Create/Duplicate already assigned fresh child IDs in the desktop draft.
            // Keep them stable for the open child form and its per-step undo history.
            var draft = NormalizeForLibrary(submitted, resetIdentity: false);
            draft.McpTaskId = null;
            draft.DailyPlanId = null;
            SetNewDraft(draft);
        }
        else
        {
            Select(id);
            Draft = NormalizeForLibrary(submitted, resetIdentity: false);
        }
    }

    internal void AcceptSaved(TaskConfig editing, TaskConfig submitted, string id, long revision)
    {
        var saved = ReadDocument();
        if (!ReferenceEquals(Draft, editing) || saved.Revision != revision || revision != Document.Revision + 1 ||
            (IsNew ? FindDefinition(Document, id) != null : !SameId(_selectedId, id)))
            throw new InvalidOperationException("保存后数据已变化，草稿已保留。");
        var definition = RequireDefinition(saved, id);
        var baseline = NormalizeForLibrary(definition.Task, resetIdentity: false);
        if (definition.Version != _baselineVersion + 1 || !SameLibraryConfig(submitted, baseline))
            throw new InvalidOperationException("后台保存内容与提交内容不一致，请核对草稿并重新读取。");

        // The form and child editor still reference these objects. Advance only the
        // confirmed baseline. Any input after submission stays in the live draft.
        if (SameActualConfig(editing, submitted)) ApplyLibraryFields(editing, baseline);
        Document = saved;
        _baseline = baseline;
        _baselineVersion = definition.Version;
        _selectedId = definition.Id;
        IsNew = false;
    }

    public TaskLibrarySession(CalendarStore store)
    {
        _store = store ?? throw new InvalidOperationException("任务库存储不能为空。");
        Document = ReadDocument();
    }

    public CalendarDocument Document { get; private set; }

    public TaskConfig? Draft { get; private set; }

    public string? SelectedId => _selectedId;

    public bool IsNew { get; private set; }

    public bool IsDirty => Draft is not null &&
        (_baseline is null || !SameActualConfig(Draft, _baseline));

    public void Select(string id)
    {
        var key = RequireId(id, "任务");
        if (SameId(_selectedId, key) && Draft is not null) return;
        EnsureCanReplaceDraft();
        LoadDefinition(RequireDefinition(Document, key));
    }

    public void Create(TaskConfig task)
    {
        if (task is null)
            throw new InvalidOperationException("新建任务失败：任务配置不能为空。");
        EnsureCanReplaceDraft();
        SetNewDraft(NormalizeForLibrary(task, resetIdentity: true));
    }

    public void Duplicate()
    {
        if (Draft is null)
            throw new InvalidOperationException("当前没有可复制的任务。");
        var copy = NormalizeForLibrary(Draft, resetIdentity: true);
        copy.Name = NextCopyName(Draft.Name, Document);
        SetNewDraft(copy);
    }

    public void Discard()
    {
        if (IsNew || _selectedId is null)
        {
            ClearDraft();
            return;
        }
        LoadDefinition(RequireDefinition(Document, _selectedId));
    }

    internal static TaskDefinition NewDefinition(CalendarDocument document, TaskConfig task) => new()
    {
        Id = CreateId(document), Task = NormalizeForLibrary(task, resetIdentity: true),
        Archived = false, LegacyId = null, Version = 1,
    };

    public void Save()
    {
        if (Draft is null)
            throw new InvalidOperationException("当前没有可保存的任务。");
        if (!IsNew && string.IsNullOrWhiteSpace(_selectedId))
            throw new InvalidOperationException("当前任务缺少有效 ID，无法保存。");
        if (!IsNew && _baseline is null)
            throw new InvalidOperationException("当前任务缺少保存基线，请重新加载后再保存。");

        var savedTask = NormalizeForLibrary(Draft, resetIdentity: false);
        var isNew = IsNew;
        var id = isNew ? null : _selectedId!;
        var baseVersion = _baselineVersion;
        var baseTask = _baseline;

        for (var attempt = 0; attempt < MaxSaveAttempts; attempt++)
        {
            var candidate = attempt == 0 ? Document.Copy() : ReadDocument();
            var expectedRevision = candidate.Revision;
            TaskDefinition savedDefinition;

            if (isNew)
            {
                id ??= CreateId(candidate);
                if (FindDefinition(candidate, id) is not null) id = CreateId(candidate);
                if (candidate.Library is null)
                    throw new InvalidOperationException("任务库数据不完整，无法保存。");

                savedDefinition = new TaskDefinition
                {
                    Id = id,
                    Task = savedTask.Clone(),
                    Archived = false,
                    LegacyId = null,
                    Version = 1,
                };
                candidate.Library.Add(savedDefinition);
            }
            else
            {
                var index = IndexOfDefinition(candidate, id!);
                if (index < 0)
                    throw new InvalidOperationException(
                        "该任务已被其他窗口删除，无法保存。当前草稿已保留，可复制为新任务。");

                var latest = candidate.Library[index];
                if (attempt > 0 && HasDefinitionConflict(latest, baseTask, baseVersion))
                    throw DefinitionConflict(latest);

                savedDefinition = new TaskDefinition
                {
                    Id = latest.Id,
                    Task = savedTask.Clone(),
                    Archived = latest.Archived,
                    LegacyId = latest.LegacyId,
                    Version = latest.Version + 1,
                };
                candidate.Library[index] = savedDefinition;
            }

            if (!TrySave(candidate, expectedRevision)) continue;

            Document = candidate;
            ApplyLibraryFields(Draft, savedTask);
            _baseline = savedTask.Clone();
            _baselineVersion = savedDefinition.Version;
            _selectedId = savedDefinition.Id;
            IsNew = false;
            return;
        }

        throw FrequentConflict();
    }

    public void Archive(string id, bool archived)
    {
        var key = RequireId(id, "任务");
        var original = RequireDefinition(Document, key);
        if (original.Archived == archived) return;

        var baseVersion = original.Version;
        var baseTask = original.Task.Clone();

        for (var attempt = 0; attempt < MaxSaveAttempts; attempt++)
        {
            var candidate = attempt == 0 ? Document.Copy() : ReadDocument();
            var expectedRevision = candidate.Revision;
            var index = IndexOfDefinition(candidate, key);
            if (index < 0)
                throw new InvalidOperationException(
                    "该任务已被其他窗口删除，无法更新归档状态。请重新加载任务库。");

            var latest = candidate.Library[index];
            if (attempt > 0 && HasDefinitionConflict(latest, baseTask, baseVersion))
                throw new InvalidOperationException(
                    $"任务“{DisplayName(latest)}”已被其他窗口修改，无法更新归档状态。请重新加载任务库。");

            var updated = new TaskDefinition
            {
                Id = latest.Id,
                Task = latest.Task.Clone(),
                Archived = archived,
                LegacyId = latest.LegacyId,
                Version = latest.Version + 1,
            };
            candidate.Library[index] = updated;

            if (!TrySave(candidate, expectedRevision)) continue;

            Document = candidate;
            if (SameId(_selectedId, updated.Id)) _baselineVersion = updated.Version;
            return;
        }

        throw FrequentConflict();
    }

    public void Delete(string id)
    {
        var key = RequireId(id, "任务");
        var original = RequireDefinition(Document, key);
        EnsureNotReferenced(Document, original);
        if (SameId(_selectedId, key) && IsDirty)
            throw new InvalidOperationException("当前任务有未保存的更改，请先保存或放弃后再删除。");

        var baseVersion = original.Version;
        var baseTask = original.Task.Clone();

        for (var attempt = 0; attempt < MaxSaveAttempts; attempt++)
        {
            var candidate = attempt == 0 ? Document.Copy() : ReadDocument();
            var expectedRevision = candidate.Revision;
            var index = IndexOfDefinition(candidate, key);
            if (index < 0)
                throw new InvalidOperationException("该任务已被其他窗口删除，请重新加载任务库。");

            var latest = candidate.Library[index];
            EnsureNotReferenced(candidate, latest);
            if (attempt > 0 && HasDefinitionConflict(latest, baseTask, baseVersion))
                throw new InvalidOperationException(
                    $"任务“{DisplayName(latest)}”已被其他窗口修改，无法删除。请重新加载任务库。");

            candidate.Library.RemoveAt(index);
            if (!TrySave(candidate, expectedRevision)) continue;

            Document = candidate;
            if (SameId(_selectedId, key)) ClearDraft();
            return;
        }

        throw FrequentConflict();
    }

    public void ReplaceReferences(string fromId, string toId)
    {
        var sourceKey = RequireId(fromId, "原任务");
        var targetKey = RequireId(toId, "目标任务");
        RequireDefinition(Document, sourceKey);
        if (SameId(sourceKey, targetKey)) return;

        for (var attempt = 0; attempt < MaxSaveAttempts; attempt++)
        {
            var candidate = attempt == 0 ? Document.Copy() : ReadDocument();
            var expectedRevision = candidate.Revision;
            RequireDefinition(candidate, sourceKey);
            var target = RequireDefinition(candidate, targetKey);

            EnsureReplacementAllowed(candidate, sourceKey, target.Id);
            ApplyReplacement(candidate, sourceKey, target.Id);

            if (!TrySave(candidate, expectedRevision)) continue;

            Document = candidate;
            return;
        }

        throw FrequentConflict();
    }

    public void Reload()
    {
        var latest = ReadDocument();
        TaskDefinition? next = _selectedId is null
            ? null
            : FindDefinition(latest, _selectedId);
        next ??= latest.Library?.FirstOrDefault(item => item is not null && !item.Archived)
            ?? latest.Library?.FirstOrDefault(item => item is not null);

        Document = latest;
        if (next is null) ClearDraft();
        else LoadDefinition(next);
    }

    private void EnsureCanReplaceDraft()
    {
        if (Draft is not null && (IsNew || IsDirty))
            throw new InvalidOperationException(
                "当前任务有未保存的更改，请先保存或放弃后再切换任务。");
    }

    private void SetNewDraft(TaskConfig draft)
    {
        Draft = draft;
        _selectedId = null;
        _baseline = draft.Clone();
        _baselineVersion = 0;
        IsNew = true;
    }

    private void LoadDefinition(TaskDefinition definition)
    {
        if (definition.Task is null)
            throw new InvalidOperationException(
                $"任务“{definition.Id}”缺少任务配置，无法打开。");

        var draft = NormalizeForLibrary(definition.Task, resetIdentity: false);
        Draft = draft;
        _selectedId = definition.Id;
        _baseline = draft.Clone();
        _baselineVersion = definition.Version;
        IsNew = false;
    }

    private void ClearDraft()
    {
        Draft = null;
        _selectedId = null;
        _baseline = null;
        _baselineVersion = 0;
        IsNew = false;
    }

    private CalendarDocument ReadDocument()
    {
        try
        {
            return (_snapshot is null ? _store!.Read() : _snapshot())
                ?? throw new InvalidDataException("任务库返回了空数据。");
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            FailureLog.Write("task-library.read", error);
            throw new InvalidOperationException("读取任务库失败，请稍后重试。", error);
        }
    }

    private bool TrySave(CalendarDocument document, long expectedRevision)
    {
        try
        {
            if (_store is null) throw new InvalidOperationException("请由后台确认任务保存。");
            bool saved = _store.Save(document, expectedRevision);
            if (!saved && _expectedRevision.HasValue) throw new InvalidOperationException("保存冲突，任务库已改变。");
            return saved;
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            FailureLog.Write("task-library.save", error);
            throw new InvalidOperationException(
                "保存任务库失败，当前草稿已保留，请稍后重试。", error);
        }
    }

    private static bool IsStorageFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or TimeoutException or JsonException;

    private static TaskDefinition RequireDefinition(CalendarDocument document, string id)
        => FindDefinition(document, id)
            ?? throw new InvalidOperationException(
                $"未找到任务“{id}”。它可能已被删除，请重新加载任务库。");

    private static TaskDefinition? FindDefinition(CalendarDocument document, string id)
    {
        if (document.Library is null) return null;
        foreach (var definition in document.Library)
        {
            if (definition is not null && SameId(definition.Id, id)) return definition;
        }
        return null;
    }

    private static int IndexOfDefinition(CalendarDocument document, string id)
    {
        if (document.Library is null) return -1;
        for (var index = 0; index < document.Library.Count; index++)
        {
            if (document.Library[index] is not null &&
                SameId(document.Library[index].Id, id))
                return index;
        }
        return -1;
    }

    private static TaskConfig NormalizeForLibrary(TaskConfig source, bool resetIdentity)
    {
        var task = source.Clone();
        var legacy = TaskCompatibilityGuard.IsLegacyMasTask(task);
        if (resetIdentity && legacy) task.Enabled = false;
        else if (!legacy) task.Enabled = true;
        task.ChannelId = string.Empty;
        task.ChannelDisplay = string.Empty;
        task.Order = 1;
        task.ScopeOrder = 0;
        task.ConcurrentGroup = string.Empty;
        task.ConcurrentPolicy = ConcurrentPolicies.WaitAll;
        task.IsSelected = false;
        task.IsCurrent = false;
        task.StatusTone = "Idle";
        task.BadgeText = "空闲";
        task.TogglePending = false;
        task.IsSubtaskExpanded = true;

        if (resetIdentity)
        {
            task.McpTaskId = null;
            task.DailyPlanId = null;
            if (task.Subtasks is not null)
            {
                foreach (var subtask in task.Subtasks)
                {
                    if (subtask is not null)
                        subtask.Id = Guid.NewGuid().ToString("N");
                }
            }
        }
        return task;
    }

    private static void ApplyLibraryFields(TaskConfig target, TaskConfig source)
    {
        target.Enabled = source.Enabled;
        target.ChannelId = source.ChannelId;
        target.ChannelDisplay = source.ChannelDisplay;
        target.Order = source.Order;
        target.ScopeOrder = source.ScopeOrder;
        target.ConcurrentGroup = source.ConcurrentGroup;
        target.ConcurrentPolicy = source.ConcurrentPolicy;
    }

    private static bool SameActualConfig(TaskConfig left, TaskConfig right) =>
        string.Equals(
            JsonSerializer.Serialize(left, FingerprintOptions),
            JsonSerializer.Serialize(right, FingerprintOptions),
            StringComparison.Ordinal);

    private static bool SameLibraryConfig(TaskConfig left, TaskConfig right) =>
        SameActualConfig(
            NormalizeForLibrary(left, resetIdentity: false),
            NormalizeForLibrary(right, resetIdentity: false));

    private static bool HasDefinitionConflict(
        TaskDefinition latest,
        TaskConfig? baseTask,
        long baseVersion) =>
        latest.Task is null ||
        baseTask is null ||
        latest.Version != baseVersion ||
        !SameLibraryConfig(latest.Task, baseTask);

    private static Exception DefinitionConflict(TaskDefinition latest) =>
        new InvalidOperationException(
            $"任务“{DisplayName(latest)}”已被其他窗口修改，无法合并。当前草稿已保留，请重新加载任务库。");

    private static Exception FrequentConflict() =>
        new InvalidOperationException(
            "任务库正在被频繁修改，本次操作未完成。当前草稿已保留，请稍后重试。");

    private static string DisplayName(TaskDefinition definition)
    {
        if (!string.IsNullOrWhiteSpace(definition.Task?.Name)) return definition.Task.Name.Trim();
        return string.IsNullOrWhiteSpace(definition.Id) ? "未命名任务" : definition.Id;
    }

    private static string RequireId(string? id, string label)
    {
        var value = id?.Trim() ?? string.Empty;
        if (value.Length == 0)
            throw new InvalidOperationException($"{label} ID 不能为空。");
        return value;
    }

    private static bool SameId(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) &&
        !string.IsNullOrWhiteSpace(right) &&
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string CreateId(CalendarDocument document)
    {
        for (var attempt = 0; attempt < 32; attempt++)
        {
            var id = Guid.NewGuid().ToString("N");
            if (FindDefinition(document, id) is null) return id;
        }
        throw new InvalidOperationException("无法生成新的任务 ID，请稍后重试。");
    }

    private static string NextCopyName(string? sourceName, CalendarDocument document)
    {
        var stem = string.IsNullOrWhiteSpace(sourceName) ? "新任务" : sourceName.Trim();
        var candidate = $"{stem}（副本）";
        if (!LibraryHasName(document, candidate)) return candidate;

        for (var suffix = 2; suffix < int.MaxValue; suffix++)
        {
            candidate = $"{stem}（副本 {suffix}）";
            if (!LibraryHasName(document, candidate)) return candidate;
        }
        return candidate;
    }

    private static bool LibraryHasName(CalendarDocument document, string name)
    {
        if (document.Library is null) return false;
        return document.Library.Any(item =>
            item?.Task is not null &&
            string.Equals(item.Task.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase));
    }

    private static void EnsureNotReferenced(
        CalendarDocument document,
        TaskDefinition definition)
    {
        var count = CountReferences(document, definition.Id);
        if (count == 0) return;
        throw new InvalidOperationException(
            $"任务“{DisplayName(definition)}”仍被 {count} 处排期或绑定引用，不能删除。请先替换引用或归档。");
    }

    private static int CountReferences(CalendarDocument document, string id)
    {
        var count = 0;
        foreach (var queue in EnumerateQueues(document))
        {
            if (queue.Entries is null) continue;
            foreach (var entry in queue.Entries)
            {
                if (entry is not null && SameId(entry.TaskId, id)) count++;
            }
        }
        if (document.Bindings is not null)
        {
            foreach (var binding in document.Bindings)
            {
                if (binding is not null && SameId(binding.TaskId, id)) count++;
            }
        }
        return count;
    }

    private static void EnsureReplacementAllowed(
        CalendarDocument document,
        string fromId,
        string toId)
    {
        foreach (var queue in EnumerateQueues(document))
        {
            if (queue.Entries is null) continue;
            var fromCount = 0;
            var toCount = 0;
            foreach (var entry in queue.Entries)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.TaskId)) continue;
                if (SameId(entry.TaskId, fromId)) fromCount++;
                else if (SameId(entry.TaskId, toId)) toCount++;
            }
            if (fromCount > 0 && (toCount > 0 || fromCount > 1))
                throw new InvalidOperationException(
                    "替换引用会令同一队列中出现重复任务，已取消本次操作。");
        }
    }

    private static void ApplyReplacement(
        CalendarDocument document,
        string fromId,
        string toId)
    {
        foreach (var queue in EnumerateQueues(document))
        {
            if (queue.Entries is null) continue;
            foreach (var entry in queue.Entries)
            {
                if (entry is not null && SameId(entry.TaskId, fromId))
                    entry.TaskId = toId;
            }
        }
        if (document.Bindings is null) return;
        foreach (var binding in document.Bindings)
        {
            if (binding is not null && SameId(binding.TaskId, fromId))
                binding.TaskId = toId;
        }
    }

    private static IEnumerable<CalendarQueue> EnumerateQueues(CalendarDocument document)
    {
        foreach (var queue in EnumerateQueues(document.Daily)) yield return queue;
        if (document.Week is not null)
        {
            foreach (var slots in document.Week.Values)
            {
                foreach (var queue in EnumerateQueues(slots)) yield return queue;
            }
        }
        if (document.Days is not null)
        {
            foreach (var slots in document.Days.Values)
            {
                foreach (var queue in EnumerateQueues(slots)) yield return queue;
            }
        }
    }

    private static IEnumerable<CalendarQueue> EnumerateQueues(
        IEnumerable<CalendarSlot>? slots)
    {
        if (slots is null) yield break;
        foreach (var slot in slots)
        {
            if (slot?.Queues is null) continue;
            foreach (var queue in slot.Queues)
            {
                if (queue is not null) yield return queue;
            }
        }
    }
}
