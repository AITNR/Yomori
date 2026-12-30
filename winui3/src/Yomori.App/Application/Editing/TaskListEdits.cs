using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Models;

namespace Yomori.UseCases.Editing;

// Single owner-thread commit. The snapshot is only for synchronous rollback, never user undo.
internal sealed class TaskListEdits(IList<TaskConfig> tasks, IReadOnlyList<RdpChannel> channels,
    Func<Action, Action, bool> commit)
{
    internal static Action CaptureRestore(IList<TaskConfig> tasks)
    {
        var rows = tasks.Select(t => (Task: t, t.Order, t.ScopeOrder, t.ChannelId, t.ChannelDisplay)).ToArray();
        return () =>
        {
            Exception? failure = null;
            void Restore(Action operation)
            {
                var error = TaskEditRollback.RestoreItem(operation);
                failure ??= error;
            }
            var rebuild = !tasks.SequenceEqual(rows.Select(r => r.Task));
            if (rebuild) Restore(tasks.Clear);
            foreach (var item in rows)
            {
                Restore(() => item.Task.Order = item.Order);
                Restore(() => item.Task.ScopeOrder = item.ScopeOrder);
                Restore(() => item.Task.ChannelId = item.ChannelId);
                Restore(() => item.Task.ChannelDisplay = item.ChannelDisplay);
                if (rebuild) Restore(() => tasks.Add(item.Task));
            }
            if (failure is not null) throw new InvalidOperationException("任务列表恢复时通知失败。", failure);
        };
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private bool Current(RdpChannel channel) => channels.Count(c => Same(c.Id, channel.Id)) == 1 &&
        channels.Any(c => ReferenceEquals(c, channel));
    private bool Owns(RdpChannel source, TaskConfig task) => Current(source) && !task.IsFinishTask &&
        Same(task.ChannelId, source.Id) && tasks.Count(t => ReferenceEquals(t, task)) == 1;

    // Both UI entry points use the same defaults. Only a live anchor in this scope can affect insertion.
    internal static TaskConfig InsertDraft(IList<TaskConfig> rows, IReadOnlyList<RdpChannel> scopes, string scopeId,
        string kind, LaunchProject? project, TaskConfig? anchor, out bool createdFinish)
    {
        var order = rows.Count + 1;
        var normalized = TaskKinds.Normalize(kind);
        var task = new TaskConfig
        {
            Enabled = true,
            TaskKind = normalized,
            Name = project?.Name ?? (normalized == TaskKinds.Wait ? $"新等待{order}" : $"新任务{order}"),
            ScriptProjectId = project?.Id,
            ScriptPath = string.Empty,
            Order = order,
            TimeoutMinutes = 30,
            TimeoutAction = TimeoutActions.KillAndContinue,
            WaitMode = WaitModes.DirectProcess,
            ConcurrentPolicy = ConcurrentPolicies.WaitAll,
            ChannelId = scopeId,
        };
        if (task.IsScriptTask) task.McpTaskId = Guid.NewGuid().ToString("N");
        int index = anchor != null && Same(TaskScopePlanner.NormalizeId(anchor.ChannelId), scopeId) ? rows.IndexOf(anchor) : -1;
        if (index < 0) rows.Add(task);
        else rows.Insert(index + 1, task);
        createdFinish = TaskScopePlanner.EnsureFinishTask(rows, scopeId, scopes) != null;
        return task;
    }

    internal bool Create(RdpChannel channel, TaskConfig task)
    {
        if (!Current(channel) || task.IsFinishTask || !Same(channel.Id, task.ChannelId) || tasks.Contains(task)) return false;
        return commit(() =>
        {
            task.Order = tasks.Count + 1;
            tasks.Add(task);
            TaskScopePlanner.EnsureFinishTask(tasks, channel.Id, channels);
        }, CaptureRestore(tasks));
    }

    internal bool Reorder(RdpChannel channel, IReadOnlyList<TaskConfig> ordered)
    {
        if (!Current(channel)) return false;
        var actual = tasks.Where(t => !t.IsFinishTask && Same(t.ChannelId, channel.Id)).OrderBy(t => t.Order).ToArray();
        if (ordered.Count != actual.Length || ordered.Distinct().Count() != actual.Length || actual.Except(ordered).Any())
            return false;
        return actual.SequenceEqual(ordered) || commit(() => TaskScopePlanner.ApplyScopeSequence(ordered), CaptureRestore(tasks));
    }

    internal bool Move(RdpChannel source, RdpChannel target, TaskConfig task)
    {
        if (!Owns(source, task) || !Current(target) || Same(source.Id, target.Id) ||
            tasks.Count(t => t.IsFinishTask && Same(t.ChannelId, target.Id)) > 1) return false;
        return commit(() =>
        {
            TaskScopePlanner.MoveToScope(tasks, task, target.Id, channels);
            TaskScopePlanner.EnsureFinishTask(tasks, target.Id, channels);
        }, CaptureRestore(tasks));
    }

    internal bool Remove(RdpChannel source, TaskConfig task) => Owns(source, task) &&
        commit(() => tasks.Remove(task), CaptureRestore(tasks));

    internal bool Update(RdpChannel source, TaskConfig task, TaskConfig draft)
    {
        if (!Owns(source, task) || draft.IsFinishTask || !Same(draft.ChannelId, source.Id)) return false;
        var previous = task.Clone();
        return commit(() => Copy(draft, false), () => Copy(previous, true));

        void Copy(TaskConfig from, bool restoring)
        {
            Exception? failure = null;
            void Set(Action assign)
            {
                if (!restoring) { assign(); return; }
                var error = TaskEditRollback.RestoreItem(assign);
                failure ??= error;
            }
            Set(() => task.Name = from.Name);
            Set(() => task.Enabled = from.Enabled);
            Set(() => task.ScriptPath = from.ScriptPath);
            Set(() => task.UseArgs = from.UseArgs);
            Set(() => task.Args = from.Args);
            Set(() => task.TimeoutMinutes = from.TimeoutMinutes);
            Set(() => task.WaitMode = from.WaitMode);
            Set(() => task.TimeoutAction = from.TimeoutAction);
            Set(() => task.CloseGameOnScriptExit = from.CloseGameOnScriptExit);
            Set(() => task.ScriptProjectId = from.ScriptProjectId);
            if (failure is not null) throw new InvalidOperationException("恢复任务字段时通知失败。", failure);
        }
    }
}
