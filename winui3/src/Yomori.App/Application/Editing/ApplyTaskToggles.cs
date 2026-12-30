using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.UseCases.Configuration;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Editing;

/// <summary>任务开关的一次目标值和回滚值。</summary>
public readonly record struct TaskToggleChange(TaskConfig Task, bool Enabled, bool Previous);

internal static class TaskEditPolicy
{
    // Configuration patches edit saved settings; live queue operations also require an idle runner.
    internal static bool CanPatch(bool applying) => !applying;
    internal static TaskToggleFailureReason Live(bool running, bool applying) =>
        running ? TaskToggleFailureReason.Running : !CanPatch(applying)
            ? TaskToggleFailureReason.ConfigInProgress : TaskToggleFailureReason.None;
}

/// <summary>任务开关协调器需要的宿主能力，由主视图模型提供。</summary>
public interface ITaskToggleHost
{
    bool IsRunning { get; }

    bool IsApplyingConfig { get; }

    bool ContainsTask(TaskConfig task);

    bool IsFinishTask(TaskConfig task);

    void WriteValidationFailure(string operation, string correlation, int observations);

    void WriteRestoreFailure(Exception error, string correlation);
}

// Only detached rows cross the page boundary. The resolver stays inside the editing session.
internal interface ILegacyTaskToggleEditor
{
    TaskToggleApplyResult ApplyRows(IReadOnlyList<(TaskConfig Task, bool Enabled, bool Previous)> changes,
        string correlation, out TaskConfig[] appliedRows);
}

/// <summary>承接任务启用开关的校验、应用和保存回滚。</summary>
public sealed class ApplyTaskToggles
{
    private readonly ITaskToggleHost _host;
    private readonly ConfigSaveCoordinator _saveCoordinator;

    public ApplyTaskToggles(ITaskToggleHost host, ConfigSaveCoordinator saveCoordinator)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _saveCoordinator = saveCoordinator ?? throw new ArgumentNullException(nameof(saveCoordinator));
    }

    internal TaskToggleApplyResult ApplyProjected(
        IReadOnlyList<(TaskConfig Task, bool Enabled, bool Previous)> changes,
        Func<TaskConfig, TaskConfig?> resolve, string correlation, out TaskConfig[] appliedRows)
    {
        appliedRows = [];
        var actual = new List<TaskToggleChange>(changes.Count);
        var applied = new List<TaskConfig>(changes.Count);
        var unique = new HashSet<TaskConfig>(ReferenceEqualityComparer.Instance);
        foreach (var item in changes)
        {
            var live = resolve(item.Task);
            if (live is null || !unique.Add(live) || _host.IsFinishTask(live))
                return TaskToggleApplyResult.Rejected(TaskToggleFailureReason.InvalidTask);
            var previous = live.Enabled;
            // A concurrent edit already reached the requested state. Do not undo it later.
            if (previous == item.Enabled) continue;
            if (previous != item.Previous)
                return TaskToggleApplyResult.Rejected(TaskToggleFailureReason.InvalidTask);
            actual.Add(new TaskToggleChange(live, item.Enabled, previous));
            applied.Add(item.Task);
        }
        var result = Apply(actual, correlation);
        if (result.Succeeded) appliedRows = applied.ToArray();
        return result;
    }

    public TaskToggleApplyResult Apply(IReadOnlyList<TaskToggleChange> changes, string correlation)
    {
        if (changes.Count == 0)
        {
            return TaskToggleApplyResult.Success;
        }

        var rejected = TaskEditPolicy.Live(_host.IsRunning, _host.IsApplyingConfig);
        if (rejected == TaskToggleFailureReason.None &&
            changes.Any(change => !_host.ContainsTask(change.Task) || _host.IsFinishTask(change.Task)))
            rejected = TaskToggleFailureReason.InvalidTask;
        if (rejected != TaskToggleFailureReason.None)
        {
            _host.WriteValidationFailure("task-edit.task-toggle-" + RejectionName(rejected), correlation, changes.Count);
            return TaskToggleApplyResult.Rejected(rejected);
        }

        var saveResult = _saveCoordinator.TrySaveEdit(
            "task-edit.task-toggle",
            correlation,
            apply: () =>
            {
                foreach (var change in changes)
                {
                    change.Task.Enabled = change.Enabled;
                }
            },
            rollback: () =>
            {
                foreach (var change in changes)
                {
                    var error = TaskEditRollback.RestoreItem(() => change.Task.Enabled = change.Previous);
                    if (error is not null)
                        _host.WriteRestoreFailure(error, correlation);
                }
            });

        return saveResult.Succeeded
            ? TaskToggleApplyResult.Success
            : new TaskToggleApplyResult(false, TaskToggleFailureReason.SaveRejected, saveResult);
    }

    private static string RejectionName(TaskToggleFailureReason reason) => reason switch
    {
        TaskToggleFailureReason.Running => "running",
        TaskToggleFailureReason.ConfigInProgress => "config-in-progress",
        TaskToggleFailureReason.InvalidTask => "invalid-task",
        _ => "rejected",
    };
}

/// <summary>隔离单项恢复时的通知异常。调用方决定逐项报告还是全部恢复后统一报告首错。</summary>
internal static class TaskEditRollback
{
    internal static Exception? RestoreItem(Action restore)
    {
        try
        {
            restore();
            return null;
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.task-edit-rollback.restore-item.8e378371", handledRoute: true);
            return error;
        }
    }
}
