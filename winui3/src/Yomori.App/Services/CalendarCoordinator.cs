using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Yomori.Domain.Calendar;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>Calendar admission and clock decisions. Connection, queue ownership and settlement belong to the host.</summary>
internal static class CalendarCoordinator
{
    internal static string? ValidateCalendarStart(CalendarDocument doc, DateOnly day, string slotId,
        long expectedRevision, bool automatic, DateTimeOffset now, CalendarExecutionScope executionScope, out CalendarSlot? slot)
    {
        slot = null;
        if (!doc.CalendarMode && automatic) return "日历模式未启用，未自动启动。";
        if (day != DailyCalendar.Today(now, TimeZoneInfo.Local)) return "只可启动今天的安排。";
        if (doc.Revision != expectedRevision) return "计划已经变化，请刷新后重新确认。";

        var slots = doc.ResolveForExecution(day, executionScope);
        var matches = slots.Where(candidate => candidate is not null &&
            string.Equals((candidate.Id ?? string.Empty).Trim(), slotId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) return "此时段已变化或不存在，请刷新后重试。";
        if (matches.Count > 1) return "时段 ID 不唯一，未启动。";

        slot = matches[0];
        if (slot.Time is null)
        {
            if (automatic) return "手动时段不能自动启动。";
            return null;
        }

        if (!TryCalendarTime(slot.Time, out var minuteOfDay))
            return "时段启动时刻格式无效（应为 HH:mm），未启动。";
        if (automatic)
        {
            var localNow = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local);
            if (localNow.Hour * 60 + localNow.Minute != minuteOfDay)
                return "当前时刻与计划不一致，未自动启动。";
        }
        return null;
    }

    internal static bool TryCalendarTime(string? value, out int minuteOfDay) =>
        CalendarTimeRules.TryParseMinute(value, out minuteOfDay);

    private const int CalendarMissedScanMaxDays = 31;

    internal readonly record struct TimedSlot(DateOnly Day, CalendarSlot Slot, TimeOnly Time)
    {
        internal string SlotId => Slot.Id.Trim();
        internal string Key => CalendarTimeRules.SlotKey(Day, SlotId);
        internal string DisplayTime => Time.ToString("HH:mm", CultureInfo.InvariantCulture);
        internal string MissedLabel => CalendarTimeRules.DayKey(Day) + " " + DisplayTime;
        internal DateTime Wall => Day.ToDateTime(Time, DateTimeKind.Unspecified);
    }

    private static IEnumerable<TimedSlot> ReadTimedSlots(DateOnly day, Func<DateOnly, IReadOnlyList<CalendarSlot>> resolve)
    {
        foreach (var slot in resolve(day))
        {
            if (slot is null || string.IsNullOrWhiteSpace(slot.Id)) continue;
            if (slot.Queues is not { } queues || !queues.Any(queue => queue is { Enabled: true } &&
                queue.Entries is { } entries && entries.Any(entry => entry is { Enabled: true }))) continue;
            if (!CalendarTimeRules.TryParseMinute(slot.Time, out var minute)) continue;
            yield return new(day, slot, new TimeOnly(minute / 60, minute % 60));
        }
    }

    internal static (List<TimedSlot> Due, List<TimedSlot> Missed) ScanNormalTick(
        CalendarTimeSnapshot previous, CalendarTimeSnapshot current,
        Func<DateOnly, IReadOnlyList<CalendarSlot>> resolve, ISet<string> handled)
    {
        var due = new List<TimedSlot>();
        var missed = new List<TimedSlot>();
        // The host has already handled clock discontinuities; retain a defensive no-dispatch boundary.
        if (CalendarTimeRules.ClassifyTick(previous, current) != CalendarTickKind.Normal ||
            current.Instant <= previous.Instant) return (due, missed);
        if (current.Day < previous.Day) return (due, missed);
        for (var day = previous.Day; ; day = day.AddDays(1))
        {
            foreach (var slot in ReadTimedSlots(day, resolve))
            {
                var kind = CalendarTimeRules.ClassifyOccurrence(previous, current, slot.Wall);
                if (kind == CalendarOccurrenceKind.Ignore || !handled.Add(slot.Key)) continue;
                if (kind == CalendarOccurrenceKind.Due) due.Add(slot);
                else if (kind == CalendarOccurrenceKind.Missed) missed.Add(slot);
            }
            if (day == current.Day) break;
        }
        return (due, missed);
    }

    internal static List<TimedSlot> ScanMissedWindow(DateTime windowStart, DateTime windowEnd,
        Func<DateOnly, IReadOnlyList<CalendarSlot>> resolve, Func<DateOnly, CalendarSlot, bool> fullyRun,
        ISet<string> handled)
    {
        var missed = new List<TimedSlot>();
        if (windowEnd <= windowStart) return missed;
        var startDay = DateOnly.FromDateTime(windowStart);
        var endDay = DateOnly.FromDateTime(windowEnd);
        if (endDay < startDay) return missed;
        var dayCount = endDay.DayNumber - startDay.DayNumber + 1;
        var firstDay = dayCount > CalendarMissedScanMaxDays
            ? endDay.AddDays(-(CalendarMissedScanMaxDays - 1))
            : startDay;
        for (var day = firstDay; ; day = day.AddDays(1))
        {
            foreach (var slot in ReadTimedSlots(day, resolve))
            {
                if (slot.Wall <= windowStart || slot.Wall > windowEnd) continue;
                if (fullyRun(day, slot.Slot) || !handled.Add(slot.Key)) continue;
                missed.Add(slot);
            }
            if (day == endDay) break;
        }
        return missed;
    }

    internal static List<TimedSlot> ScanEarlierToday(DateTime nowWall,
        Func<DateOnly, IReadOnlyList<CalendarSlot>> resolve, Func<DateOnly, CalendarSlot, bool> fullyRun,
        ISet<string> handled)
    {
        var day = DateOnly.FromDateTime(nowWall);
        var missed = new List<TimedSlot>();
        foreach (var slot in ReadTimedSlots(day, resolve))
        {
            if (slot.Wall >= nowWall || fullyRun(day, slot.Slot) || !handled.Add(slot.Key)) continue;
            missed.Add(slot);
        }
        return missed;
    }

    // Ready candidates only reserve capacity. Preserve the host's existing permissive preview
    // for missing targets/ports; a real remote endpoint is validated later by the read-only preflight.
    internal readonly record struct SlotConflictCandidate(bool Ready, bool Local, string TargetKey,
        int AgentPort, string ChannelName);

    internal static IReadOnlyList<string?> EvaluateSlotConflicts(IReadOnlyList<SlotConflictCandidate> plans,
        int activeRemote, int maxRemote)
    {
        var usedTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var usedAgents = new Dictionary<int, string>();
        var remoteRemaining = Math.Max(0, maxRemote - activeRemote);
        var blocked = new string?[plans.Count];
        for (int index = 0; index < plans.Count; index++)
        {
            var plan = plans[index];
            if (!plan.Ready) continue;
            if (plan.TargetKey.Length > 0 &&
                usedTargets.TryGetValue(plan.TargetKey, out var targetOwner))
            {
                blocked[index] = $"与通道「{targetOwner}」使用同一目标会话";
                continue;
            }
            if (!plan.Local && plan.AgentPort > 0 && usedAgents.TryGetValue(plan.AgentPort, out var portOwner))
            {
                blocked[index] = $"与通道「{portOwner}」的代理端口冲突";
                continue;
            }
            if (!plan.Local && remoteRemaining <= 0)
            {
                blocked[index] = "已达远程并发上限";
                continue;
            }
            if (plan.TargetKey.Length > 0) usedTargets[plan.TargetKey] = plan.ChannelName;
            if (!plan.Local && plan.AgentPort > 0) usedAgents[plan.AgentPort] = plan.ChannelName;
            if (!plan.Local) remoteRemaining--;
        }
        return blocked;
    }

    // A new session's identity is supplied by the execution host. This class only interprets
    // the handoff evidence to link a claim; it never registers, starts or finishes a session.
    internal static bool WasHandedOff<TSession>(bool remote, TSession? previous, TSession? current,
        Func<TSession, bool> hasCommand, Func<TSession, bool> completionReported,
        Func<TSession, string?> statusText, Func<TSession, bool> isPending) where TSession : class
    {
        if (current is null || ReferenceEquals(previous, current)) return false;
        if (remote)
        {
            if (hasCommand(current)) return true;
            if (completionReported(current)) return false;
            return isPending(current);
        }
        if (completionReported(current) && string.Equals(statusText(current), "本地执行启动失败",
                StringComparison.Ordinal))
            return false;
        return isPending(current) || completionReported(current);
    }

    // Before each asynchronous connection boundary and the actual write, require the same
    // unique persisted claim. Claimed may not yet have a batch because host dispatch can
    // begin before NoteBatch; once bound (or marked dispatched), it must belong to this batch.
    internal static bool CanContinueClaim(CalendarDocument doc, long revision, string token,
        DateOnly day, string slotId, string channelId, string batchId)
    {
        if (doc.Revision != revision || string.IsNullOrWhiteSpace(token) ||
            string.IsNullOrWhiteSpace(batchId) || doc.Runs is not { } runs) return false;
        var matching = runs.Where(run => run is not null &&
            string.Equals(run.Token, token, StringComparison.Ordinal)).Take(2).ToArray();
        if (matching.Length != 1) return false;
        var claim = matching[0];
        if (!string.Equals(claim.Day, DailyCalendar.Key(day), StringComparison.Ordinal) ||
            !string.Equals(claim.SlotId, slotId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(claim.ChannelId, channelId, StringComparison.OrdinalIgnoreCase)) return false;
        var bound = string.Equals(claim.BatchId, batchId, StringComparison.Ordinal);
        return claim.Status switch
        {
            "claimed" => string.IsNullOrWhiteSpace(claim.BatchId) || bound,
            "dispatched" => bound,
            _ => false,
        };
    }

    internal static List<(T Plan, CalendarRun Run)> CreateCandidates<T>(IReadOnlyList<T> ready, DateOnly day,
        CalendarSlot activeSlot, DateTimeOffset claimedAt, Func<T, string> channelId,
        Func<T, IEnumerable<string>> names)
    {
        var candidates = new List<(T Plan, CalendarRun Run)>(ready.Count);
        foreach (var plan in ready)
        {
            candidates.Add((plan, new CalendarRun
            {
                Day = DailyCalendar.Key(day),
                SlotId = activeSlot.Id.Trim(),
                ChannelId = channelId(plan),
                Token = Guid.NewGuid().ToString("N"),
                BatchId = null,
                Status = "claimed",
                Time = activeSlot.Time,
                TaskNames = new List<string>(names(plan)),
                ClaimedAt = claimedAt,
            }));
        }
        return candidates;
    }

    internal static List<CalendarRun> TryClaimMany<T>(CalendarStore store, IReadOnlyList<(T Plan, CalendarRun Run)> candidates,
        long expectedRevision, bool automatic)
    {
        return store.TryClaimMany(candidates.Select(item => item.Run).ToList(), expectedRevision, allowHistoricalRepeat: !automatic);
    }

    internal static (List<(T Plan, CalendarRun Run)> Claims, List<string> Occupied) MatchAccepted<T>(
        IReadOnlyList<(T Plan, CalendarRun Run)> candidates, IReadOnlyList<CalendarRun> accepted, Func<T, string> channelName)
    {
        var acceptedByToken = new Dictionary<string, CalendarRun?>(StringComparer.Ordinal);
        foreach (var run in accepted)
        {
            if (run is null || string.IsNullOrWhiteSpace(run.Token)) continue;
            // A duplicate receipt is ambiguous even if a future store implementation returns one.
            if (!acceptedByToken.TryAdd(run.Token, run)) acceptedByToken[run.Token] = null;
        }
        var claims = new List<(T Plan, CalendarRun Run)>();
        var occupied = new List<string>();
        foreach (var candidate in candidates)
        {
            if (acceptedByToken.TryGetValue(candidate.Run.Token, out var acceptedRun) &&
                ReferenceEquals(acceptedRun, candidate.Run))
            {
                // The store returns the original accepted request, never the normalized disk copy.
                // A rejected look-alike must not consume (or borrow) its token.
                acceptedByToken.Remove(candidate.Run.Token);
                claims.Add((candidate.Plan, candidate.Run));
            }
            else
                occupied.Add(channelName(candidate.Plan));
        }
        return (claims, occupied);
    }
}
