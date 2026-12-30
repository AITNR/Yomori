using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Domain.Calendar;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Scheduling;

internal static class CalendarSchedule
{
    // Used only for missed-slot reminders. A stored claim is not an agent acknowledgement.
    internal static bool FullyRun(DateOnly day, CalendarSlot slot, IReadOnlyList<CalendarRun>? runs)
    {
        if (runs == null) return false;
        var dayKey = DailyCalendar.Key(day);
        var slotId = slot.Id.Trim();
        var ran = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var run in runs)
        {
            if (run == null || run.Day != dayKey) continue;
            if (run.SlotId == CalendarRunRules.Wildcard || run.ChannelId == CalendarRunRules.Wildcard) return true;
            if (string.Equals(run.SlotId, slotId, StringComparison.OrdinalIgnoreCase)) ran.Add((run.ChannelId ?? "").Trim());
        }
        bool active = false;
        foreach (var queue in slot.Queues ?? [])
        {
            if (queue is not { Enabled: true } || queue.Entries?.Any(e => e is { Enabled: true }) != true) continue;
            if (!ran.Contains((queue.ChannelId ?? "").Trim())) return false;
            active = true;
        }
        return active;
    }

    // Clock sampling, UI dispatch and missed-slot notifications stay outside this operation.
    internal static (CalendarTickKind Kind, List<CalendarCoordinator.TimedSlot> Due,
        List<CalendarCoordinator.TimedSlot> Missed) Advance(CalendarTimeSnapshot previous,
        CalendarTimeSnapshot current, Func<DateOnly, IReadOnlyList<CalendarSlot>> resolve,
        ref DateOnly handledDay, ISet<string> handled, ISet<string> announced)
    {
        var kind = CalendarTimeRules.ClassifyTick(previous, current);
        if (kind != CalendarTickKind.Normal || current.Instant <= previous.Instant) return (kind, [], []);
        if (current.Day != handledDay)
        {
            handledDay = current.Day;
            handled.Clear();
            announced.Clear();
        }
        var (due, missed) = CalendarCoordinator.ScanNormalTick(previous, current, resolve, handled);
        return (kind, due, missed);
    }

    // Only the store may admit candidates. Match by both token and original object before handoff.
    internal static (List<(T Plan, CalendarRun Run)> Claims, List<string> Occupied) Claim<T>(
        IReadOnlyList<T> ready, DateOnly day, CalendarSlot slot, DateTimeOffset now,
        Func<T, string> id, Func<T, IEnumerable<string>> names, Func<T, string> label,
        Func<IReadOnlyList<(T Plan, CalendarRun Run)>, IReadOnlyList<CalendarRun>> tryClaim)
    {
        if (ready.Count == 0) return ([], []);
        var candidates = CalendarCoordinator.CreateCandidates(ready, day, slot, now, id, names);
        var accepted = tryClaim(candidates);
        return CalendarCoordinator.MatchAccepted(candidates, accepted, label);
    }

    internal static void Dispatch(bool running, Action start, Action append)
    {
        if (running) append();
        else start();
    }
}
