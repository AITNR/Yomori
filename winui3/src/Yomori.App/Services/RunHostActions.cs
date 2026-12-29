using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// Host orchestration policies. No gateway, session, polling owner, UI, or notification
/// escapes into this module. The caller supplies its existing observations and actions.
/// </summary>
internal static class RunHostActions
{
    internal static List<TaskConfig> FreezeLocalQueue(IReadOnlyList<TaskConfig> tasks) =>
        tasks.Select(task => task.Clone()).ToList();

    internal static List<TaskConfig> FreezeRemoteQueue(IReadOnlyList<TaskConfig> tasks) =>
        tasks.Where(task => task is not null).Select(task => task.Clone()).ToList();

    internal static List<TaskConfig> OrderEnabledRemoteTasks(IEnumerable<TaskConfig> snapshot) =>
        snapshot.Where(task => task is not null && TaskCompatibilityGuard.IsEffectivelyEnabled(task))
            .OrderBy(task => TaskTypeResolver.IsFinish(task) ? 1 : 0)
            .ThenBy(task => task.Order).ToList();

    // Exactly one invocation of the host's ownership-gated actual write. A nullable
    // receipt distinguishes definite false from an exception/unknown transport outcome.
    internal static bool AttemptCommandWrite(Func<bool> write, Action<bool?> reportFailure)
    {
        bool? sent = null;
        try
        {
            sent = write();
            return sent.Value;
        }
        finally
        {
            if (sent is not true) reportFailure(sent);
        }
    }

    // A transport-confirmed write remains a live command even if subsequent local setup failed.
    // Such a receipt must be observed, never classified as an unsent command and reissued.
    internal static bool ShouldAwaitCommandReceipt(bool sent, bool transportWritten) => sent || transportWritten;

    internal static RunPartResult BuildRemoteCompletion(string tag, RdpStatus? status,
        IReadOnlyCollection<RdpTaskEvent> cumulativeEvents, IEnumerable<string> stallReasons, bool stopped, bool abnormal)
    {

        // 汇总正文优先取 Finished 事件的 Message。不要用 status.StatusText ——
        // 常驻代理 1Hz 的 idle 心跳会把它覆盖成「代理在线，等待指令。」，
        // 日志里已实证这个竞态真的命中过（汇总通知正文变成了一句废话）。
        var summary = status?.Events.LastOrDefault(e => e.Kind == RdpEventKinds.Finished)?.Message;
        if (string.IsNullOrWhiteSpace(summary))
        {
            summary = string.IsNullOrWhiteSpace(status?.StatusText) ? "全部任务结束" : status!.StatusText;
        }

        // 「手动停止」不是异常：代理对停止请求同样以 abnormal 收尾
        // （旧副本更是直接把停止写成「已完成（有异常）」）。
        // 主控端自己下发过停止请求，就按"停止"记 —— 与本地执行组的判定保持一致。
        if (stopped)
        {
            summary = "已手动停止（本轮未跑完）";
        }

        // 异常时把"哪个任务、为什么"一并收回：状态栏与运行日志都要能说出来
        var reasons = abnormal ? CollectSessionAbnormalReasons(cumulativeEvents, stallReasons, status) : null;

        return new RunPartResult($"通道「{tag}」", true, abnormal, summary, reasons, stopped);
    }

    /// <summary>
    /// 从一条通道本轮的事件流里捞出异常任务的结束原因。
    ///
    /// <para>代理的 Finished 事件正文只有「已完成（有异常）」这一句 —— 那是结论、不是原因。
    /// 真正的原因在带 <c>IsAbnormal</c> 的 TaskDone 事件里（`启动失败，已跳过` /
    /// `脚本不存在，已跳过` / `超时处理：…`），任务名单独放在 <c>TaskName</c> 上。</para>
    ///
    /// <para>优先读主控端累积的 宿主提供的已累计事件（它跨 idle 心跳保留），
    /// 拿不到再退回本次 tick 的快照；两者都没有就明说"没有具体原因"，
    /// 而不是拿收尾语冒充原因。</para>
    /// </summary>
    private static IReadOnlyList<string> CollectSessionAbnormalReasons(IReadOnlyCollection<RdpTaskEvent> cumulativeEvents,
        IEnumerable<string> stallReasons, RdpStatus? status)
    {
        IEnumerable<RdpTaskEvent> source = cumulativeEvents.Count > 0
            ? cumulativeEvents
            : status?.Events ?? new List<RdpTaskEvent>();

        var reasons = stallReasons.Take(RunSummary.MaxReasons).ToList();
        string? finished = null;

        foreach (var ev in source)
        {
            if (!ev.IsAbnormal)
            {
                continue;
            }

            if (ev.Kind == RdpEventKinds.Finished)
            {
                finished ??= ev.Message;
                continue;
            }

            if (ev.Kind != RdpEventKinds.TaskDone)
            {
                continue;
            }

            var name = string.IsNullOrWhiteSpace(ev.TaskName) ? "（未知任务）" : ev.TaskName.Trim();
            var detail = string.IsNullOrWhiteSpace(ev.Message) ? "异常结束" : ev.Message.Trim();
            var line = ev.Result.Code is "preview_stall" or "preview_stall_cleanup_unconfirmed" ? ev.Headline : $"任务「{name}」{detail}";

            if (!reasons.Contains(line) && reasons.Count < RunSummary.MaxReasons)
            {
                reasons.Add(line);
            }
        }

        if (reasons.Count == 0)
        {
            reasons.Add(string.IsNullOrWhiteSpace(finished)
                ? "代理没有上报具体原因（详见「运行日志」里该通道的输出）"
                : $"代理只报告了「{finished.Trim()}」，没有具体任务原因（详见「运行日志」里该通道的输出）");
        }

        return reasons;
    }

    internal static async Task<bool> WaitForAgentOnlineAsync(string tag, int seconds,
        Func<bool> isOnline, Func<bool> stopBeforeCommand, Func<bool>? stillCurrent, Action<string> log,
        Func<DateTimeOffset>? clock = null, Func<int, Task>? delay = null)
    {
        clock ??= static () => DateTimeOffset.Now;
        delay ??= static milliseconds => Task.Delay(milliseconds);
        var deadline = clock().AddSeconds(seconds);
        var nextNote = clock().AddSeconds(15);

        while (clock() < deadline)
        {
            if (stillCurrent is not null && !stillCurrent()) return false;
            if (isOnline()) return true;

            if (stopBeforeCommand())
            {
                log($"[通道：{tag}] 已请求停止，不再等待代理上线。");
                return false;
            }

            if (clock() >= nextNote)
            {
                nextNote = clock().AddSeconds(15);
                var left = Math.Max(0, (int)(deadline - clock()).TotalSeconds);
                log($"[通道：{tag}] 还在等代理上线（剩余约 {left} 秒）…");
            }

            await delay(500);
        }

        return !stopBeforeCommand() && (stillCurrent is null || stillCurrent()) && isOnline();
    }
}
