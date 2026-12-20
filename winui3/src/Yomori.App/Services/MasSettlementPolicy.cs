using System;
using System.Collections.Generic;
using System.Linq;

namespace Yomori.Services;

internal static class MasSettlementPolicy
{
    internal static bool CanSettle(
        string code,
        bool cancelled,
        bool failed,
        string scriptStatus,
        IReadOnlyCollection<string> userStatuses,
        IReadOnlyCollection<string> historyStatuses)
    {
        if (code == "cancelled" || cancelled ||
            CancelledStatus(scriptStatus) || userStatuses.Any(CancelledStatus))
            return false;
        if (code != "ok" || failed) return false;
        if (string.IsNullOrEmpty(scriptStatus) || userStatuses.Count == 0 ||
            userStatuses.Any(string.IsNullOrEmpty)) return false;
        if (BadStatus(scriptStatus) || userStatuses.Any(BadStatus)) return false;
        if (scriptStatus is not ("完成" or "跳过")) return false;
        if (userStatuses.Any(status => status is not ("完成" or "跳过"))) return false;
        if (historyStatuses.Count > 0 &&
            historyStatuses.Any(status => status is not ("success" or "skipped"))) return false;
        return true;
    }

    private static bool BadStatus(string status) =>
        status.Contains("异常", StringComparison.Ordinal) || status.Contains("失败", StringComparison.Ordinal) ||
        status.Contains("错误", StringComparison.Ordinal) || status is "error" or "failed";

    private static bool CancelledStatus(string status) =>
        status.Contains("取消", StringComparison.Ordinal) || status is "cancelled" or "canceled" or "stopped";
}
