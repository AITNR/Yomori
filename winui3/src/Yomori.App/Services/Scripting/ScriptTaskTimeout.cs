using System;
using Yomori.Models;
using CleanupResult = Yomori.Services.ScriptRunner.CleanupResult;
using RunOutcome = Yomori.Services.ScriptRunner.RunOutcome;
using TaskCleanup = Yomori.Services.ScriptRunner.TaskCleanup;

namespace Yomori.Services.Scripting;

/// <summary>Task timeout outcome and cleanup sequencing; the caller provides only this task's scoped stop.</summary>
internal static class ScriptTaskTimeout
{
    internal static RunOutcome HandleTimeout(TaskConfig task, string name, TaskCleanup cleanup, string correlation,
        Action untrackCurrent, Func<CleanupResult> stopCurrentTask, Action<string> Log, Action<string> RaiseStatus)
    {
        if (cleanup.Failure is not null)
        {
            untrackCurrent();
            return RunOutcome.CleanupUnconfirmed;
        }
        if (task.TimeoutAction == TimeoutActions.SkipAndContinue)
        {
            Log($"任务「{name}」超时：按照配置不结束当前脚本。注意：这可能导致多个脚本同时运行。");
            untrackCurrent();
            RaiseStatus("运行中");
            return RunOutcome.Continue;
        }

        var stopAll = task.TimeoutAction == TimeoutActions.StopAll;
        Log(stopAll
            ? $"任务「{name}」超时：停止队列，只清理本次任务启动的进程。"
            : $"任务「{name}」超时：正在核对本次任务启动的进程并逐个清理。");
        try
        {
            cleanup.Check("超时处理", correlation, stopCurrentTask);
        }
        finally { untrackCurrent(); }

        if (cleanup.Failure is not null) return RunOutcome.CleanupUnconfirmed;
        if (stopAll) return RunOutcome.StopAll;
        RaiseStatus("运行中");
        return RunOutcome.Continue;
    }
}
