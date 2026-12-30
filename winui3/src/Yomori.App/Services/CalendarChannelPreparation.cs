using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

// Independently testable sequencing: no connection if already online or invalid, and no
// permission to send until the authenticated online signal is observed again.
internal static class CalendarChannelPreparation
{
    internal static bool CanPrepare(ChannelLaunchPolicy policy, bool online) =>
        online || policy == ChannelLaunchPolicy.CalendarConnect;

    internal readonly record struct AgentObservation(bool Ready, string? DeploymentIssue, string? AutoStartIssue);
    internal readonly record struct RdpObservation(bool CredentialSaved, bool IsLocal, bool UserExists,
        bool RemoteDesktopEnabled);

    // Read-only admission: the host supplies real probes on its own immutable target snapshot.
    // Re-check its generation/cancellation before and after every probe; no listener or repair is opened.
    internal static async Task<string?> PreflightAsync(ChannelLaunchPolicy policy, Action ensureCurrent,
        Func<Task<AgentObservation>> checkAgent, Func<Task<RdpObservation>> checkRdp,
        CancellationToken cancellationToken)
    {
        ensureCurrent();
        var result = await checkAgent().WaitAsync(cancellationToken);
        ensureCurrent();
        if (!result.Ready)
            return string.Join("；", new[] { result.DeploymentIssue, result.AutoStartIssue }.Where(issue => issue is not null));
        if (policy == ChannelLaunchPolicy.CalendarConnect)
        {
            var readiness = await checkRdp().WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            ensureCurrent();
            if (!readiness.CredentialSaved || (readiness.IsLocal && (!readiness.UserExists || !readiness.RemoteDesktopEnabled)))
                return "目标账户、凭据或远程桌面未就绪";
        }
        return null;
    }

    // Serialize only real connection initiation. Online fast-path and the later authenticated
    // agent wait remain with PrepareAsync. A gate timeout does not cancel the current owner's work.
    internal static async Task<StartupFailure?> WithConnectionGateAsync(SemaphoreSlim connectionGate,
        TimeSpan deadline, Func<bool, StartupFailure?> issue, Func<bool> online, Func<Task<bool>> readPolicyProven,
        Func<bool, Stopwatch, TimeSpan, Task<StartupFailure?>> initiate, Action<Exception> reportFailure)
    {
        var elapsed = Stopwatch.StartNew();
        while (!await connectionGate.WaitAsync(250))
        {
            if (issue(false) is { } failure) return failure;
            if (elapsed.Elapsed >= deadline) return "等待连接入口超时";
        }
        try
        {
            if (issue(true) is { } failure) return failure;
            if (online()) return null;
            var proven = await readPolicyProven().WaitAsync(TimeSpan.FromSeconds(10));
            if (issue(true) is { } afterPolicy) return afterPolicy;
            if (online()) return null;
            return await initiate(proven, elapsed, deadline);
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.calendar-channel-preparation.with-gate.9380e81a", handledRoute: true);
            reportFailure(error);
            return "连接准备失败或超时";
        }
        finally { connectionGate.Release(); }
    }

    internal static async Task<StartupFailure?> PrepareAsync(Func<StartupFailure?> issue, Func<bool> online,
        Func<Task<StartupFailure?>> connect, Func<Task<bool>> waitOnline)
    {
        if (issue() is { } before) return before;
        if (online()) return issue();
        if (await connect() is { } failure) return failure;
        if (issue() is { } afterConnect) return afterConnect;
        if (!online() && !await waitOnline())
            return issue() ?? "连接后未在规定时间内等到代理上线";
        if (issue() is { } afterWait) return afterWait;
        return online() ? null : "代理已经离线";
    }
}
