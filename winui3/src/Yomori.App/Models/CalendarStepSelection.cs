using System;
using System.Collections.Generic;
using System.Linq;

namespace Yomori.Models;

internal static class CalendarStepSelection
{
    // Ordinals identify occurrences, not definitions. Referencing the same script twice is legal.
    internal static string? Select(CalendarSlot slot, string? channelId, IReadOnlyList<int>? ordinals, out CalendarSlot selected)
    {
        selected = slot;
        if (ordinals is null) return null; // Explicit whole slot/channel.
        if (channelId is null || ordinals.Count == 0 || ordinals.Count > 1024)
            return "局部执行需明确指定一个通道和非空的步骤位置。";
        var matches = slot.Queues.Where(q => string.Equals(q.ChannelId, channelId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count != 1 || !matches[0].Enabled) return "目标通道未启用、不存在或不唯一。";
        var queue = matches[0];
        var indexes = ordinals.ToHashSet();
        if (indexes.Count != ordinals.Count || !ordinals.SequenceEqual(ordinals.OrderBy(i => i)) ||
            ordinals.Any(i => i < 0 || i >= queue.Entries.Count || !queue.Entries[i].Enabled || string.IsNullOrWhiteSpace(queue.Entries[i].TaskId)))
            return "所选步骤重复、顺序错误、停用或已变更；不会扩为整队。";
        var last = ordinals[^1];
        var keepTail = !queue.Entries.Skip(last + 1).Any(e => e.Enabled && !string.IsNullOrWhiteSpace(e.TaskId));
        selected = slot.Copy();
        var result = queue.Copy();
        result.Entries = queue.Entries.Where((entry, i) => indexes.Contains(i) ||
            (entry.Enabled && string.IsNullOrWhiteSpace(entry.TaskId) && (i <= last || keepTail))).Select(e => e.Copy()).ToList();
        if (CalendarEntryRules.InvalidBeforeConnectWaitCount(result.Entries) != 0)
            return "所选步骤无法保留连接前等待的语义。";
        selected.Queues = new() { result }; // Queue.Copy retains the effective finish action.
        return null;
    }
}
