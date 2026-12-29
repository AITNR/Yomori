using System;
using System.Collections.Generic;
using Yomori.Domain.Calendar;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Scheduling;

internal static class CalendarSchedule
{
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
