using System;
using System.Collections.Generic;
using System.Linq;

namespace Yomori.Models;

internal static class CalendarEntryRules
{
    internal static bool IsBeforeConnectWait(CalendarEntry entry) =>
        string.IsNullOrWhiteSpace(entry.TaskId) && WaitTimings.IsBeforeConnect(entry.WaitTiming);

    internal static bool IsFirstEnabledEntry(IReadOnlyList<CalendarEntry> entries, int index)
    {
        if (index < 0 || index > entries.Count) return false;
        for (var i = 0; i < entries.Count; i++)
        {
            if (i == index) return true;
            var entry = entries[i];
            if (entry is not null && entry.Enabled) return false;
        }
        return index == entries.Count;
    }

    internal static int InvalidBeforeConnectWaitCount(IEnumerable<CalendarEntry> entries)
    {
        var invalid = 0;
        var firstEnabledSeen = false;
        foreach (var entry in entries)
        {
            if (entry is null || !entry.Enabled) continue;
            if (!firstEnabledSeen)
            {
                firstEnabledSeen = true;
                if (IsBeforeConnectWait(entry) && (entry.WaitSeconds is < 1 or > 3600)) invalid++;
                continue;
            }
            if (IsBeforeConnectWait(entry)) invalid++;
        }
        return invalid;
    }

    internal static bool CanSetEnabled(IReadOnlyList<CalendarEntry> entries, int index, bool enabled)
    {
        if (index < 0 || index >= entries.Count || entries[index] is not { } entry) return false;
        if (!enabled || entry.Enabled) return true;
        if (IsBeforeConnectWait(entry) &&
            (entry.WaitSeconds is < 1 or > 3600 || !IsFirstEnabledEntry(entries, index))) return false;
        var proposed = entries.ToList();
        proposed[index] = entry.Copy();
        proposed[index].Enabled = true;
        return InvalidBeforeConnectWaitCount(proposed) <= InvalidBeforeConnectWaitCount(entries);
    }
}
