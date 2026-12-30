using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Yomori.Domain.Calendar;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Scheduling;

internal static class CalendarClockCoordinatorChecks
{
    private static CalendarTimeSnapshot Snap(DateOnly day, int h, int m, int s)
    {
        var wall = day.ToDateTime(new TimeOnly(h, m, s), DateTimeKind.Unspecified);
        return new(new DateTimeOffset(wall, TimeSpan.Zero), wall, "test-zone", TimeSpan.Zero);
    }

    private static CalendarSlot Slot(string id, string? time, bool enabled = true, bool entryEnabled = true) => new()
    {
        Id = id,
        Time = time,
        Queues = [new CalendarQueue { ChannelId = "x", Enabled = enabled,
            Entries = [new CalendarEntry { TaskId = "script", Enabled = entryEnabled }] }],
    };

    private static void CheckClaimRevalidation(Action<bool, string> check)
    {
        var day = new DateOnly(2026, 12, 28);
        var reminder = Slot(" daily ", "08:00");
        var one = new CalendarRun { Day = DailyCalendar.Key(day), SlotId = "DAILY", ChannelId = " X " };
        check(CalendarSchedule.FullyRun(day, reminder, [one]) && !CalendarSchedule.FullyRun(day.AddDays(1), reminder, [one]),
            "Missed-slot checks normalize channel ids and reject previous dates");
        reminder.Queues.Add(new CalendarQueue { ChannelId = "y", Entries = [new CalendarEntry { Enabled = true }] });
        check(!CalendarSchedule.FullyRun(day, reminder, [one]), "A partial claim cannot suppress the reminder");
        one.ChannelId = "*";
        check(CalendarSchedule.FullyRun(day, reminder, [one]) && !CalendarSchedule.FullyRun(day, reminder, null),
            "Whole-day claims and missing records are distinct");
        var handledDay = day.AddDays(-1);
        var handled = new HashSet<string> { "old" };
        var announced = new HashSet<string> { "old" };
        var slot = Slot("morning", "08:00");
        var tick = CalendarSchedule.Advance(Snap(day, 7, 59, 59), Snap(day, 8, 0, 1), _ => [slot],
            ref handledDay, handled, announced);
        check(tick.Due.Count == 1 && handledDay == day && !handled.Contains("old") && announced.Count == 0,
            "normal tick resets previous day before dispatch");
        var result = CalendarSchedule.Claim(new[] { "a", "b" }, day, slot, Snap(day, 8, 0, 1).Instant,
            id => id, id => new[] { id }, id => id, candidates => new[] { candidates[1].Run });
        check(result.Claims.Single().Plan == "b" && result.Occupied.Single() == "a", "dispatch only admitted channel");
        int starts = 0, appends = 0;
        CalendarSchedule.Dispatch(true, () => starts++, () => appends++);
        check(starts == 0 && appends == 1, "append to existing batch exactly once");
        var claim = new CalendarRun { Token = "token", Day = DailyCalendar.Key(day),
            SlotId = "slot", ChannelId = "channel", Status = "claimed" };
        var doc = new CalendarDocument { Revision = 17, Runs = [claim] };
        bool Current() => CalendarCoordinator.CanContinueClaim(doc, 17, "token", day, "SLOT", "CHANNEL", "batch");
        check(Current(), "connection recheck permits a unique unbound claim before host binding");
        claim.BatchId = "batch";
        check(Current(), "connection recheck permits the same claimed batch");
        claim.BatchId = "other";
        check(!Current(), "connection recheck rejects another batch even while claimed");
        claim.Status = "dispatched";
        claim.BatchId = null;
        check(!Current(), "connection recheck rejects dispatched without batch evidence");
        claim.BatchId = "batch";
        check(Current(), "connection recheck permits dispatched only for its batch");
        claim.BatchId = "other";
        check(!Current(), "connection recheck rejects dispatched by another batch");
        claim.BatchId = "batch";
        doc.Runs.Add(new CalendarRun { Token = "token", Day = "2026-12-29",
            SlotId = "unrelated", ChannelId = "another", BatchId = "other", Status = "claimed" });
        check(!Current(), "even a differently described duplicate token is ambiguous");
        doc.Runs.RemoveAt(1);
        claim.Status = "dispatch_failed";
        check(!Current(), "failed dispatch cannot restart via a late connection");
        claim.Status = "claimed";
        claim.BatchId = null;
        doc.Revision++;
        check(!Current(), "connection recheck rejects changed revision");
        doc.Revision--;
        claim.Day = "2026-12-29";
        check(!Current(), "connection recheck rejects changed date");
        claim.Day = DailyCalendar.Key(day);
        claim.ChannelId = "other";
        check(!Current(), "connection recheck rejects changed channel");
        claim.ChannelId = "channel";
        claim.SlotId = "other";
        check(!Current(), "connection recheck rejects changed slot");
    }

    private static async Task CheckDrainAsync(Action<bool, string> check)
    {
        var scheduler = new CalendarScheduler();
        var day = new DateOnly(2026, 12, 28);
        scheduler.Reset(Snap(day, 7, 59, 59));
        scheduler.Advance(Snap(day, 8, 0, 1), _ => [Slot("first", "08:00"), Slot("discard", "08:00")]);
        var waiting = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = scheduler.Token;
        Func<bool>? current = null;
        var attempts = new List<string>();
        var messages = new List<string>();
        Task Drain() => scheduler.DrainAsync(action => { action(); return Task.CompletedTask; }, () => true,
            (_, id, valid, token) =>
            {
                attempts.Add(id);
                if (id != "first") return Task.FromResult("new");
                current = valid;
                return waiting.Task;
            }, messages.Add);
        var drain = Drain();
        scheduler.AdvanceCalendarGeneration(reload: true);
        scheduler.Reset(Snap(day, 8, 0, 59));
        scheduler.Advance(Snap(day, 8, 1, 1), _ => [Slot("second", "08:01")]);
        await Drain();
        check(original.IsCancellationRequested && current?.Invoke() == false && attempts.Count == 1,
            "reload invalidates preflight without adding a parallel consumer");
        waiting.SetResult("old");
        await drain;
        check(attempts.SequenceEqual(new[] { "first", "second" }) && messages.Count == 1 &&
            messages[0].EndsWith("new", StringComparison.Ordinal), "drop obsolete siblings and late results");
    }

    internal static void Run(Action<bool, string> check)
    {
        CheckClaimRevalidation(check);
        CheckDrainAsync(check).GetAwaiter().GetResult();
        var day = new DateOnly(2026, 12, 28);
        CalendarSlot[] slots = [
            Slot("earlier", "07:50"), Slot("due", "08:00"), Slot("DUE", "08:00"),
            Slot("manual", null), Slot("bad", "8:00"), Slot("queue-disabled", "08:00", enabled: false),
            Slot("entry-disabled", "08:00", entryEnabled: false), Slot("future", "09:00")
        ];
        IReadOnlyList<CalendarSlot> Resolve(DateOnly _) => slots;
        var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var previous = Snap(day, 7, 59, 58);
        var current = Snap(day, 8, 0, 12);
        var normal = CalendarCoordinator.ScanNormalTick(previous, current, Resolve, handled);
        check(normal.Due.Count == 1 && normal.Due[0].SlotId == "due" && normal.Missed.Count == 0 &&
              normal.Due[0].DisplayTime == "08:00", "clock coordinator accepts only enabled, new, current-window tasks");
        var repeated = CalendarCoordinator.ScanNormalTick(previous, current, Resolve, handled);
        check(repeated.Due.Count == 0 && repeated.Missed.Count == 0, "clock coordinator deduplicates handled slots");

        var atLimit = CalendarCoordinator.ScanNormalTick(previous, Snap(day, 8, 0, 20), Resolve,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var overLimit = CalendarCoordinator.ScanNormalTick(previous, Snap(day, 8, 0, 21), Resolve,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        check(atLimit.Due.Count == 1 && overLimit.Due.Count == 0 && overLimit.Missed.Count == 1,
            "clock coordinator applies the Core 20 second boundary");

        var slept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wake = Snap(day, 8, 1, 0);
        var invalidTick = CalendarCoordinator.ScanNormalTick(previous, wake, Resolve, slept);
        check(invalidTick.Due.Count == 0 && invalidTick.Missed.Count == 0 && slept.Count == 0,
            "a discontinuity cannot dispatch through the normal scan");
        var missed = CalendarCoordinator.ScanMissedWindow(previous.LocalWall, wake.LocalWall, Resolve,
            (_, _) => false, slept);
        check(missed.Count == 1 && missed[0].SlotId == "due" && missed[0].MissedLabel.EndsWith("08:00"),
            "sleep recovery reports misses instead of dispatch");
        var duplicate = CalendarCoordinator.ScanMissedWindow(previous.LocalWall, wake.LocalWall, Resolve,
            (_, _) => false, slept);
        check(duplicate.Count == 0, "missed reports are deduplicated across repeated scan");

        var startup = CalendarCoordinator.ScanEarlierToday(Snap(day, 8, 0, 0).LocalWall, Resolve,
            (_, slot) => slot.Id == "earlier", new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        check(startup.Count == 0, "startup skips completed work and excludes the exact current minute");
        var startupUnrun = CalendarCoordinator.ScanEarlierToday(Snap(day, 8, 0, 0).LocalWall, Resolve,
            (_, _) => false, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        check(startupUnrun.Count == 1 && startupUnrun[0].SlotId == "earlier",
            "startup reports earlier unrun work only");

        var days = new List<DateOnly>();
        CalendarCoordinator.ScanMissedWindow(Snap(day.AddDays(-60), 0, 0, 0).LocalWall,
            Snap(day, 0, 0, 0).LocalWall, sampled => { days.Add(sampled); return Array.Empty<CalendarSlot>(); },
            (_, _) => false, new HashSet<string>());
        check(days.Count == 31 && days[0] == day.AddDays(-30) && days[^1] == day,
            "clock jumps scan only the last 31 days");

        var next = day.AddDays(1);
        var midnight = CalendarCoordinator.ScanNormalTick(Snap(day, 23, 59, 55), Snap(next, 0, 0, 8),
            sampled => sampled == next ? [Slot("midnight", "00:00")] : Array.Empty<CalendarSlot>(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        check(midnight.Due.Count == 1 && midnight.Due[0].Day == next,
            "clock coordinator keeps the next day's midnight occurrence");
    }
}
