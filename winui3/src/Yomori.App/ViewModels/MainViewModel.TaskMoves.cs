using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Models;
using Yomori.UseCases.Configuration;
using Yomori.UseCases.Editing;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel : ITaskMoveHost
{
    private TaskMoves? _taskMover;
    internal TaskMoves TaskMover => _taskMover ??= new(this, ConfigSaveCoordinator);
    internal bool IsUpdatingMoveSelection { get; private set; }

    bool ITaskMoveHost.HasEditAccess => _dispatcher.HasThreadAccess;
    bool ITaskMoveHost.IsApplyingConfig => _applyingConfig;
    void ITaskMoveHost.WriteMoveFailure(string reason, string correlation) =>
        ((IConfigSaveHost)this).WriteFailure(reason, null, correlation, warning: true);
    int ITaskMoveHost.TaskListRevision => TaskListRevision;
    IList<TaskConfig> ITaskMoveHost.Tasks => Tasks;
    IReadOnlyList<RdpChannel> ITaskMoveHost.MoveChannels => Config.Rdp.Channels;
    TaskMoveSelection ITaskMoveHost.Selection => new(SelectedScope?.Id, SelectedTask);

    Action ITaskMoveHost.CaptureTaskListRestore()
    {
        var tasks = Config.Tasks;
        return () => Config.Tasks = tasks;
    }

    void ITaskMoveHost.Present(TaskMoveSelection selection, bool rebuildScopes)
    {
        if (!_dispatcher.HasThreadAccess) throw new InvalidOperationException("任务移动必须在编辑线程完成。");
        IsUpdatingMoveSelection = true;
        try
        {
            // 跨通道时重算孤儿、名称和计数。列表替换触发的 SelectionChanged 不得反写到编辑器。
            if (rebuildScopes) RefreshChannelScopes();
            var scope = selection.ScopeId is null ? null : ChannelScopes.FirstOrDefault(s =>
                string.Equals(s.Id, selection.ScopeId, StringComparison.OrdinalIgnoreCase)) ?? ChannelScopes.FirstOrDefault();
            if (!ReferenceEquals(SelectedScope, scope)) SelectedScope = scope;
            else if (!rebuildScopes && scope is not null) AlignMovedRows(scope.Id);
            SelectedTask = selection.Task is null || ScopeTasks.Contains(selection.Task)
                ? selection.Task : ScopeTasks.FirstOrDefault();
        }
        finally { IsUpdatingMoveSelection = false; }
    }

    // 队内拖放仍然只产生一个 Move 通知，保留原 ListView 容器和选中态。
    private void AlignMovedRows(string scopeId)
    {
        var rows = TaskScopePlanner.TasksForScope(Tasks, scopeId);
        if (ScopeTasks.SequenceEqual(rows)) return;
        if (ScopeTasks.Count == rows.Count)
        {
            var first = 0;
            var last = rows.Count - 1;
            while (ReferenceEquals(ScopeTasks[first], rows[first])) first++;
            while (ReferenceEquals(ScopeTasks[last], rows[last])) last--;
            if (ReferenceEquals(ScopeTasks[first], rows[last])) ScopeTasks.Move(first, last);
            else if (ReferenceEquals(ScopeTasks[last], rows[first])) ScopeTasks.Move(last, first);
            if (ScopeTasks.SequenceEqual(rows)) return;
        }
        RefreshScopeTasks();
    }

    // 旧入口也经过同一用例。任何调用方都不能自行授权将任务移入未知通道。
    private bool MoveTaskByOffset(int delta) => _dispatcher.HasThreadAccess && SelectedTask is { } task
        && MoveInCurrentQueue(task, source => TaskMover.ByOffset(source, delta, Guid.NewGuid().ToString("N")[..12]));

    private bool MoveTaskToIndex(TaskConfig? task, int index) => _dispatcher.HasThreadAccess && task is not null
        && MoveInCurrentQueue(task, source => TaskMover.ToIndex(source, index, Guid.NewGuid().ToString("N")[..12]));

    private bool MoveInCurrentQueue(TaskConfig task, Func<TaskMoveSource, TaskMoveResult> move)
    {
        var source = TaskMover.Capture(task);
        return MatchesVisibleQueue(source) && move(source).Succeeded;
    }

    internal bool MatchesVisibleQueue(TaskMoveSource source) =>
        string.Equals(SelectedScope?.Id, source.ScopeId, StringComparison.OrdinalIgnoreCase)
        && ScopeTasks.SequenceEqual(source.Rows);

    private bool MoveTaskAcrossScopes(TaskConfig task, string targetId, string? correlation) =>
        _dispatcher.HasThreadAccess && TaskMover.AcrossScopes(TaskMover.Capture(task), targetId,
            correlation ?? Guid.NewGuid().ToString("N")[..12]).Succeeded;
}
