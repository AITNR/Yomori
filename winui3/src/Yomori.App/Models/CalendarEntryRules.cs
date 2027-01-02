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

    // One CalendarEditor.TryEdit owns both queues, so one undo restores both original entry orders and finish settings.
    internal static bool TryMoveAcross(CalendarSlot slot, string sourceId, int index, string targetId)
    {
        bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        if (Same(sourceId, targetId)) return false;
        var sources = slot.Queues.Where(q => Same(q.ChannelId, sourceId)).ToArray();
        var destinations = slot.Queues.Where(q => Same(q.ChannelId, targetId)).ToArray();
        if (sources.Length != 1 || destinations.Length > 1 || index < 0 || index >= sources[0].Entries.Count) return false;
        var source = sources[0];
        var destination = destinations.FirstOrDefault() ?? new CalendarQueue { ChannelId = targetId };
        var left = source.Entries.ToList();
        var right = destination.Entries.ToList();
        // Normalizing duplicates after a move would silently delete the original.
        var taskId = left[index].TaskId;
        if (!string.IsNullOrWhiteSpace(taskId) && right.Any(entry => Same(entry.TaskId, taskId))) return false;
        right.Add(left[index]);
        left.RemoveAt(index);
        if (InvalidBeforeConnectWaitCount(left) != 0 || InvalidBeforeConnectWaitCount(right) != 0) return false;
        source.Entries = left;
        destination.Entries = right;
        if (destinations.Length == 0) slot.Queues.Add(destination);
        return true;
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
