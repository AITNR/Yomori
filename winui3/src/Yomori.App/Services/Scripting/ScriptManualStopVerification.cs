using System;
using System.Collections.Generic;
using CleanupResult = Yomori.Services.ScriptRunner.CleanupResult;

namespace Yomori.Services.Scripting;

/// <summary>Verifies the host's already captured manual-stop evidence. Never captures, claims or terminates a process.</summary>
internal static class ScriptManualStopVerification
{
    internal static bool VerifyDirectExit(IEnumerable<IMonitoredProcess> directProcesses, bool complete,
        Func<IMonitoredProcess, int?> poll, Action<int> recordUnconfirmed)
    {
        foreach (var process in directProcesses)
        {
            if (poll(process) is not null) continue;
            complete = false;
            recordUnconfirmed(process.Pid);
        }
        return complete;
    }

    internal static CleanupResult ReportCleanupResult(string scopeLabel, bool complete, bool remainingComplete, int remainingCount,
        Func<string> describeLeftovers, string correlation, Action<string> Log)
    {
        if (!complete || !remainingComplete || remainingCount != 0)
        {
            var leftovers = describeLeftovers();
            FailureLog.Write("script-cleanup.recheck-incomplete", correlation: correlation, observations: remainingCount);
            Log($"{scopeLabel}：未能确认全部进程退出。诊断编号 {correlation}。{leftovers}");
            return new CleanupResult(false, scopeLabel, correlation);
        }
        Log($"{scopeLabel}：已复查本次实际命中的进程，均已退出。");
        return new CleanupResult(true, scopeLabel, correlation);
    }
}
