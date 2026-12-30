using System;
using System.Diagnostics;
using Yomori.Models;
using RunOutcome = Yomori.Services.ScriptRunner.RunOutcome;
using TaskCleanup = Yomori.Services.ScriptRunner.TaskCleanup;
using TaskStep = Yomori.Services.ScriptRunner.TaskStep;

namespace Yomori.Services.Scripting;

/// <summary>Non-process task steps; wait results are deferred to the same cleanup gate as script steps.</summary>
internal static class ScriptTaskStepService
{
    internal delegate void CompleteTask(string name, int index, int total, int elapsedSeconds, string status, bool abnormal);

    internal static RunOutcome RunWaitTask(TaskConfig task, TaskStep step, int preWaitDoneForOrder,
        Func<bool> stopRequested, Action<int, TaskCleanup?> WaitPoll, Action<string> Log, Action<string> RaiseStatus)
    {
        var name = task.DisplayName;
        var seconds = Math.Clamp(task.WaitSeconds, 0, 3600);

        Log($"开始执行任务：{name}（等待任务）");
        Log(FileLogger.BuildSessionMarker(name, "START"));

        if (preWaitDoneForOrder > 0 && task.Order == preWaitDoneForOrder)
        {
            Log("[等待] 本条已在通道连接前等待过，跳过重复等待。");
            step.Completion = new(0, "已在连接前等待", false);
            return RunOutcome.Continue;
        }

        if (WaitTimings.IsBeforeConnect(task.WaitTiming))
        {
            Log("[等待] 配置为「连接前」，但本次未在连接前执行（不是本通道首条，或主控端未安排），按队列内等待处理。");
        }

        if (seconds <= 0)
        {
            Log("[等待] 时长为 0，不等待。");
            step.Completion = new(0, "未设置等待时长", false);
            return RunOutcome.Continue;
        }

        Log($"[等待] 等待 {seconds} 秒。");
        RaiseStatus($"等待 {seconds} 秒");

        var stopwatch = Stopwatch.StartNew();
        WaitPoll(seconds * 1000, task.HasEnabledSubtasks ? step.Cleanup : null);

        var elapsed = (int)stopwatch.Elapsed.TotalSeconds;
        if (step.Cleanup.Failure is not null)
        {
            step.Completion = new(elapsed, null, true, StatsWaitMode: string.Empty);
            return RunOutcome.CleanupUnconfirmed;
        }
        if (stopRequested())
        {
            Log("[等待] 等待被停止请求打断。");
            step.Completion = new(elapsed, null, false, "已停止", string.Empty);
            return RunOutcome.StopRequested;
        }

        Log($"[等待] 等待结束，用时 {elapsed} 秒。");
        step.Completion = new(elapsed, "等待完成", false, "等待完成", string.Empty);
        return RunOutcome.Continue;
    }

    /// <summary>
    /// 收尾任务：只登记"跑完之后对通道做什么"，真正的注销 / 断开仍在
    /// 远程执行收尾 里执行（那里已经有两条现成的会话操作路径）。
    ///
    /// <para>不在这里动作的理由：收尾跑完时队列还没真正结束（还有日志落盘、报告保存），
    /// 此刻注销会把写盘也一起带走；让队列自然收束、由代理统一收尾才安全。</para>
    /// </summary>
    internal static RunOutcome RunFinishTask(TaskConfig task, int index, int total, bool runsInRemoteSession,
        Action<string> setFinishOverride, Action<string> Log, CompleteTask RaiseTaskCompleted)
    {
        var name = task.DisplayName;
        var action = SessionFinishModes.Normalize(task.PostTaskAction);

        Log($"开始执行任务：{name}（收尾任务）");
        Log(FileLogger.BuildSessionMarker(name, "START"));
        Log($"[收尾] 本通道跑完后：{SessionFinishModes.Describe(action)}。");

        setFinishOverride(action);

        if (!runsInRemoteSession && action != SessionFinishModes.Keep)
        {
            Log($"[收尾] 本地执行组没有通道，收尾动作（{SessionFinishModes.Label(action)}）已忽略。");
        }

        RaiseTaskCompleted(name, index, total, 0, "已登记收尾", abnormal: false);
        return RunOutcome.Continue;
    }
}
