using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Models;
using Yomori.UseCases.Configuration;

namespace Yomori.UseCases.Editing;

internal readonly record struct TaskMoveSelection(string? ScopeId, TaskConfig? Task);

internal interface ITaskMoveHost
{
    bool IsApplyingConfig { get; }
    void WriteMoveFailure(string reason, string correlation);
    bool HasEditAccess { get; }
    bool IsRunning { get; }
    int TaskListRevision { get; }
    IList<TaskConfig> Tasks { get; }
    IReadOnlyList<RdpChannel> MoveChannels { get; }
    Action CaptureTaskListRestore();
    TaskMoveSelection Selection { get; }
    void Present(TaskMoveSelection selection, bool rebuildScopes);
}

// 保存成功且确有变化才返回撤销操作。边界按键、原地放下不触发写盘。
internal readonly record struct TaskMoveResult(bool Succeeded, Func<string, bool>? Undo = null);

/// <summary>按下手柄或打开菜单时的源队列。TaskConfig 没有稳定主键，必须比较对象和顺序。</summary>
internal sealed record TaskMoveSource(TaskConfig Task, string ScopeId, int Revision,
    TaskConfig[] Rows, RdpChannel? Channel)
{
    public int Index => Array.IndexOf(Rows, Task);
}

internal sealed record SubtaskMoveSource(TaskMoveSource Parent, SubtaskConfig Item, SubtaskConfig[] Siblings)
{
    public int Index => Array.IndexOf(Siblings, Item);
}

/// <summary>只在宿主的编辑线程上同步执行。协调器应用期间禁止再次调用 VM 的保存入口。</summary>
internal sealed class TaskMoves
{
    private readonly ITaskMoveHost _host;
    private readonly ConfigSaveCoordinator _save;
    private IList<TaskConfig> Tasks => _host.Tasks;
    private IReadOnlyList<RdpChannel> Channels => _host.MoveChannels;

    public TaskMoves(ITaskMoveHost host, ConfigSaveCoordinator save)
    {
        _host = host;
        _save = save;
    }

    private static bool SameScope(string? left, string? right) => string.Equals(
        TaskScopePlanner.NormalizeId(left), TaskScopePlanner.NormalizeId(right), StringComparison.OrdinalIgnoreCase);

    private RdpChannel? Channel(string id) => id.Length == 0 ? null : Channels.FirstOrDefault(c => SameScope(c.Id, id));

    public TaskMoveSource Capture(TaskConfig task)
    {
        var id = TaskScopePlanner.NormalizeId(task.ChannelId);
        return new(task, id, _host.TaskListRevision, TaskScopePlanner.TasksForScope(Tasks, id).ToArray(), Channel(id));
    }

    public SubtaskMoveSource Capture(TaskConfig parent, SubtaskConfig item) =>
        new(Capture(parent), item, parent.Subtasks.ToArray());

    // 不同父项的子任务可以同 ID。只有当前行绑定的实例才能确定归属。
    public static TaskConfig? FindParent(IEnumerable<TaskConfig> tasks, SubtaskConfig item)
    {
        TaskConfig? parent = null;
        foreach (var task in tasks)
        {
            foreach (var step in task.Subtasks)
            {
                if (!ReferenceEquals(step, item)) continue;
                if (parent is not null) return null;
                parent = task;
            }
        }
        return parent;
    }

    public bool IsCurrent(TaskMoveSource source) => _host.HasEditAccess
        && TaskEditPolicy.Live(_host.IsRunning, _host.IsApplyingConfig) == TaskToggleFailureReason.None
        && source.Revision == _host.TaskListRevision && !TaskTypeResolver.IsFinish(source.Task)
        && SameScope(source.Task.ChannelId, source.ScopeId) && source.Index >= 0
        && Tasks.Count(t => ReferenceEquals(t, source.Task)) == 1
        && Matches(source.ScopeId, source.Channel, source.Rows);

    private bool Matches(string id, RdpChannel? channel, TaskConfig[] rows) =>
        ReferenceEquals(Channel(id), channel) && (id.Length == 0 || Channels.Count(c => SameScope(c.Id, id)) <= 1)
        && rows.Count(TaskTypeResolver.IsFinish) <= 1
        && rows.SequenceEqual(TaskScopePlanner.TasksForScope(Tasks, id));

    public bool IsCurrent(SubtaskMoveSource source) => IsCurrent(source.Parent) && source.Index >= 0
        && ReferenceEquals(FindParent(Tasks, source.Item), source.Parent.Task)
        && source.Siblings.SequenceEqual(source.Parent.Task.Subtasks);

    private TaskMoveResult Reject(string correlation, string reason)
    {
        _host.WriteMoveFailure("task-edit.move-" + reason, correlation);
        return new(false);
    }

    public TaskMoveResult ByOffset(TaskMoveSource source, int delta, string correlation)
    {
        if (!IsCurrent(source)) return Reject(correlation, "invalid-source");
        var to = source.Index + delta;
        if (to < 0 || to >= source.Rows.Length || TaskTypeResolver.IsFinish(source.Rows[to])) return new(true);
        return ToIndex(source, to, correlation);
    }

    public TaskMoveResult ToIndex(TaskMoveSource source, int targetIndex, string correlation)
    {
        if (!IsCurrent(source)) return Reject(correlation, "invalid-source");
        if (targetIndex < 0) return new(true);
        // 落点是抽走当前行后的插入下标。拿原列表夹取会把任务放到收尾之后。
        var rest = source.Rows.Where(t => !ReferenceEquals(t, source.Task)).ToList();
        var index = TaskScopePlanner.ClampInsertIndex(rest, targetIndex);
        if (index == source.Index) return new(true);
        return Move(source, source.ScopeId, index, correlation);
    }

    public TaskMoveResult AcrossScopes(TaskMoveSource source, string targetId, string correlation)
    {
        if (!IsCurrent(source)) return Reject(correlation, "invalid-source");
        if (targetId is null) return Reject(correlation, "missing-channel");
        var id = TaskScopePlanner.NormalizeId(targetId);
        if (SameScope(source.ScopeId, id)) return new(true);
        // 已停用的真实通道仍允许编排。未知通道只能由对应的撤销操作恢复。
        if (id.Length != 0 && (SameScope(id, TaskScopePlanner.KeepOrphan)
            || Channels.Count(c => SameScope(c.Id, id)) != 1)) return Reject(correlation, "missing-channel");
        if (TaskScopePlanner.TasksForScope(Tasks, id).Count(TaskTypeResolver.IsFinish) > 1)
            return Reject(correlation, "duplicate-finish");
        return Move(source, Channel(id)?.Id ?? TaskScopePlanner.LocalScopeId, null, correlation);
    }

    private TaskMoveResult Move(TaskMoveSource source, string targetId, int? index, string correlation)
    {
        var task = source.Task;
        var selection = _host.Selection;
        var across = index is null;
        TaskConfig? created = null;
        (string Name, string PostTaskAction) createdValues = default;
        TaskMoveSource committed = null!;
        TaskConfig[] remaining = Array.Empty<TaskConfig>();
        var saved = Commit("task-edit.move", correlation, across, () =>
        {
            TaskScopePlanner.NormalizeOrdersByChannel(Tasks, Channels);
            if (across)
            {
                TaskScopePlanner.MoveToScope(Tasks, task, targetId, Channels);
                // 先取得新行引用，再加入可观察集合，便于集合通知抛错时清除它。
                created = TaskScopePlanner.EnsureFinishTask(Tasks.ToList(), targetId, Channels);
                if (created is not null)
                {
                    // 只记录收尾项可编辑的值，保存和刷新时重算的序号不影响撤销。
                    createdValues = (created.Name, created.PostTaskAction);
                    Tasks.Add(created);
                }
                remaining = TaskScopePlanner.TasksForScope(Tasks, source.ScopeId).ToArray();
            }
            else InsertAt(task, index!.Value);
            Refresh(source.ScopeId, targetId, across ? new(targetId, task) : selection, across);
            committed = Capture(task);
        }, () => { if (created is not null) Tasks.Remove(created); });
        if (!saved) return new(false);

        // 只保留两条受影响队列的前置条件。撤销重新计算全局序号，不重放历史全表。
        bool Undo(string id)
        {
            if (!IsCurrent(committed) || (across && !Matches(source.ScopeId, source.Channel, remaining))
                || (created is not null && (!created.IsFinishTask
                    || (created.Name, created.PostTaskAction) != createdValues)))
                return Reject(id, "stale-undo").Succeeded;
            var finishIndex = created is null ? -1 : Tasks.IndexOf(created);
            return Commit("task-edit.undo-move", id, across, () =>
            {
                if (created is not null) Tasks.Remove(created);
                TaskScopePlanner.NormalizeOrdersByChannel(Tasks, Channels);
                if (across) TaskScopePlanner.MoveToScope(Tasks, task, source.ScopeId, Channels);
                InsertAt(task, source.Index);
                Refresh(targetId, source.ScopeId, selection, across);
            }, () =>
            {
                if (created is not null && !Tasks.Contains(created)) Tasks.Insert(finishIndex, created);
            });
        }
        return new(true, Undo);
    }

    private void InsertAt(TaskConfig task, int index)
    {
        var rows = TaskScopePlanner.TasksForScope(Tasks, task.ChannelId);
        rows.Remove(task);
        rows.Insert(TaskScopePlanner.ClampInsertIndex(rows, index), task);
        TaskScopePlanner.ApplyScopeSequence(rows);
    }

    private void Refresh(string source, string target, TaskMoveSelection selection, bool across)
    {
        TaskScopePlanner.RenumberScope(TaskScopePlanner.TasksForScope(Tasks, source));
        if (across) TaskScopePlanner.RenumberScope(TaskScopePlanner.TasksForScope(Tasks, target));
        _host.Present(selection, across);
    }

    public TaskMoveResult ReorderSubtask(SubtaskMoveSource source, int targetIndex, string correlation)
    {
        if (!IsCurrent(source)) return Reject(correlation, "invalid-subtask");
        if (targetIndex < 0 || targetIndex >= source.Siblings.Length || targetIndex == source.Index) return new(true);
        var parent = source.Parent.Task;
        var before = parent.Subtasks;
        var after = before.ToList();
        after.RemoveAt(source.Index);
        after.Insert(targetIndex, source.Item);
        var expected = source with { Siblings = after.ToArray() };
        if (!Commit("task-edit.move-subtask", correlation, false, () => parent.Subtasks = after,
                () => parent.Subtasks = before)) return new(false);

        bool Undo(string id)
        {
            if (!IsCurrent(expected)) return Reject(id, "stale-subtask-undo").Succeeded;
            var current = parent.Subtasks;
            return Commit("task-edit.undo-move-subtask", id, false,
                () => parent.Subtasks = source.Siblings.ToList(), () => parent.Subtasks = current);
        }
        return new(true, Undo);
    }

    // SaveConfigNow 会重编所有通道的 order 并替换 Config.Tasks。全表快照仅用于同步失败回拨。
    private bool Commit(string operation, string correlation, bool across, Action apply, Action restoreItems)
    {
        var selection = _host.Selection;
        var prior = Tasks.Select(t => (Task: t, t.ChannelId, t.Order, t.ScopeOrder, t.ChannelDisplay)).ToArray();
        var restoreConfigTasks = _host.CaptureTaskListRestore();
        return _save.TrySaveEdit(operation, correlation, apply, rollback: () =>
        {
            // ObservableObject 先赋值后发通知。一项的通知失败也要继续恢复其他项和选中态。
            Exception? failure = null;
            void Restore(Action restore)
            {
                var error = TaskEditRollback.RestoreItem(restore);
                // 保留首个恢复异常，交给 ConfigSaveCoordinator 的 rollback 边界统一记录，避免重复写入。
                failure ??= error;
            }
            Restore(restoreItems);
            foreach (var row in prior)
            {
                if (row.Task.ChannelId != row.ChannelId) Restore(() => row.Task.ChannelId = row.ChannelId);
                if (row.Task.Order != row.Order) Restore(() => row.Task.Order = row.Order);
                if (row.Task.ScopeOrder != row.ScopeOrder) Restore(() => row.Task.ScopeOrder = row.ScopeOrder);
                if (row.Task.ChannelDisplay != row.ChannelDisplay) Restore(() => row.Task.ChannelDisplay = row.ChannelDisplay);
            }
            Restore(restoreConfigTasks);
            Restore(() => _host.Present(selection, across));
            if (failure is not null) throw new InvalidOperationException("恢复任务移动时通知失败。", failure);
        }).Succeeded;
    }
}

/// <summary>编排页共用一份历史。清单替换后旧命令失效，执行失败保留栈顶供重试。</summary>
internal sealed class TaskEditHistory
{
    private const int MaxUndoSteps = 20;
    private readonly List<(string Operation, int Revision, Func<string, bool> Undo)> _entries = new(MaxUndoSteps);
    public int Count => _entries.Count;
    public void Clear() => _entries.Clear();

    public void Record(string operation, int revision, Func<string, bool> undo)
    {
        if (Count != 0 && _entries[^1].Revision != revision) Clear();
        if (Count == MaxUndoSteps) _entries.RemoveAt(0);
        _entries.Add((operation, revision, undo));
    }

    public static bool SameSubtask(SubtaskConfig left, SubtaskConfig right) =>
        left.Id == right.Id && left.Name == right.Name && left.Enabled == right.Enabled
        && left.Kind == right.Kind && left.DelaySeconds == right.DelaySeconds
        && left.Locator == right.Locator && left.ProfilePath == right.ProfilePath
        && left.ScriptPath == right.ScriptPath && left.Args == right.Args;

    // 保存会用草稿副本替换行。还原原实例使更早的移动继续有效，拒绝覆盖后续独立修改。
    public void RecordSubtaskEdit(string operation, int revision, TaskConfig parent, List<SubtaskConfig> previous,
        Func<List<SubtaskConfig>, string, bool> restore)
    {
        var expected = parent.Subtasks.ToArray();
        var values = expected.Select(item => item.Clone()).ToArray();
        Record(operation, revision, id => parent.Subtasks.SequenceEqual(expected)
            && expected.Zip(values, SameSubtask).All(same => same) && restore(previous, id));
    }

    public bool TryUndo(int revision, string correlation, out string operation)
    {
        operation = "empty";
        if (Count == 0) return false;
        var entry = _entries[^1];
        if (entry.Revision != revision)
        {
            Clear();
            operation = "replaced-task-list";
            return false;
        }
        operation = entry.Operation;
        if (!entry.Undo(correlation)) return false;
        var index = _entries.LastIndexOf(entry);
        if (index >= 0) _entries.RemoveAt(index);
        return true;
    }
}
