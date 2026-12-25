using System;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

// Independently testable sequencing: no connection if already online or invalid, and no
// permission to send until the authenticated online signal is observed again.
internal static class CalendarChannelPreparation
{
    internal static bool CanPrepare(ChannelLaunchPolicy policy, bool online) =>
        online || policy == ChannelLaunchPolicy.CalendarConnect;

    internal static async Task<string?> PrepareAsync(Func<string?> issue, Func<bool> online,
        Func<Task<string?>> connect, Func<Task<bool>> waitOnline)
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
