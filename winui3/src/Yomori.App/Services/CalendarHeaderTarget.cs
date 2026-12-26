using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Yomori.Models;

namespace Yomori.Services;

// Null selectedId means automatic choice; an empty selected ID means the editor has no valid selection.
internal static class CalendarHeaderTarget
{
    internal static (CalendarSlot? Slot, string Message) Choose(CalendarDocument doc, DateOnly today,
        string? selectedId, Func<CalendarSlot, (int Ready, string Message)> preview,
        CalendarExecutionScope executionScope = CalendarExecutionScope.Date)
    {
        var slots = doc.ResolveForExecution(today, executionScope);
        if (slots.Count == 0) return (null, "所选编排没有安排时段，未启动。");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (slots.Any(s => string.IsNullOrWhiteSpace(s.Id) || !ids.Add(s.Id.Trim())))
            return (null, "今天的时段 ID 缺失或重复，请先修正编排。");
        IEnumerable<CalendarSlot> candidates;
        if (selectedId != null)
        {
            var selected = slots.FirstOrDefault(s => string.Equals(s.Id.Trim(), selectedId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (selected is null) return (null, "所选时段已变化或不存在，请重新选择。");
            candidates = new[] { selected };
        }
        else if (slots.Any(slot => slot.Time is null))
            candidates = slots.Where(slot => slot.Time is null);
        else
            candidates = slots.OrderBy(slot => slot.Time?.Trim(), StringComparer.Ordinal);

        string? firstReason = null;
        foreach (var slot in candidates)
        {
            if (slot.Time != null && !TimeOnly.TryParseExact(slot.Time.Trim(), "HH:mm", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out _))
                return (null, "定时时段的时间无效，请修正后重试。");
            var result = preview(slot);
            if (result.Ready > 0) return (slot, result.Message);
            firstReason ??= result.Message;
        }
        return (null, "所选编排没有可启动的通道。请在对应编排中核对时段与通道。\n" + firstReason);
    }
}
