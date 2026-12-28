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
