using Yomori.Domain.Calendar;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Scheduling;

// Explicit snapshots only. Never set the runner's clock, power state or time zone.
internal static class CalendarBoundaryProbe
{
    private static CalendarTimeSnapshot At(DateTime wall, int offset = 0, string zone = "fixture")
    {
        var span = TimeSpan.FromHours(offset);
        return new(new DateTimeOffset(wall, span), wall, zone, span);
    }
    private static CalendarSlot Slot(string id, string time) => new()
    {
        Id = id, Time = time, Queues = [new CalendarQueue { ChannelId = "test", Entries = [new CalendarEntry { TaskId = "step" }] }]
    };
    private static void Require(bool result, string stage)
    {
        if (!result) throw new InvalidOperationException("Calendar boundary failed: " + stage);
    }
    public static async Task RunAsync(string root)
    {
        var midnight = new DateTime(2026, 12, 28, 0, 0, 0);
        var day = DateOnly.FromDateTime(midnight);
        var doc = new CalendarDocument
        {
            CalendarMode = true,
            Library = [new TaskDefinition { Id = "step", Task = new TaskConfig { Name = "probe" } }],
            Daily = [Slot("daily", "00:00")], Week = { [0] = [Slot("weekly", "00:00")] },
            Days = { ["2026-12-28"] = [Slot("date", "00:00")], ["2026-12-29"] = [] }
        };
        var scheduler = new CalendarScheduler();
        var offers = new List<string>();
        Task Drain() => scheduler.DrainAsync(a => { a(); return Task.CompletedTask; }, () => true,
            (date, slot, current, token) =>
            {
                Require(current() && !token.IsCancellationRequested, "generation");
                offers.Add($"{date:yyyy-MM-dd}/{slot}");
                return Task.FromResult("");
            }, message => throw new InvalidOperationException(message));
        async Task Cross(DateTime boundary, int delay, int missed)
        {
            scheduler.Reset(At(boundary.AddSeconds(-1)));
            var tick = scheduler.Advance(At(boundary.AddSeconds(delay)), doc.Resolve);
            Require(tick.Kind == CalendarTickKind.Normal && tick.Missed.Count == missed, "midnight window");
            await Drain();
            scheduler.Advance(At(boundary.AddSeconds(delay)), doc.Resolve);
            await Drain();
        }
        await Cross(midnight, 20, 0);
        await Cross(midnight.AddDays(1), 0, 0);
        await Cross(midnight.AddDays(2), 21, 1);
        await Cross(midnight.AddDays(3), 1, 0);
        await Cross(midnight.AddDays(7), 0, 0);
        Require(offers.SequenceEqual(new[] { "2026-12-28/date", "2026-12-31/daily", "2027-01-04/weekly" }), "override or repeat");

        foreach (var (before, after, expected) in new[]
        {
            (At(midnight.AddSeconds(-45)), At(midnight.AddSeconds(1)), CalendarTickKind.SleepGap),
            (At(midnight), At(midnight.AddSeconds(-1)), CalendarTickKind.ClockJump),
            (At(midnight.AddSeconds(-1)), At(midnight, 0, "other"), CalendarTickKind.TimeZoneOrOffsetChanged),
            (At(midnight.AddSeconds(-1), -5), At(midnight.AddHours(1), -4), CalendarTickKind.TimeZoneOrOffsetChanged),
            (At(midnight.AddHours(1).AddSeconds(-1), -4), At(midnight, -5), CalendarTickKind.TimeZoneOrOffsetChanged)
        })
        {
            scheduler.Reset(before);
            var token = scheduler.Token;
            Require(scheduler.Advance(after, doc.Resolve).Kind == expected, expected.ToString());
            scheduler.AdvanceCalendarGeneration();
            scheduler.Reset(after);
            await Drain();
            Require(token.IsCancellationRequested && offers.Count == 3, "jump dispatched a slot");
        }
        scheduler.Reset(At(midnight.AddDays(8).AddSeconds(-1)));
        scheduler.Advance(At(midnight.AddDays(8)), doc.Resolve);
        scheduler.AdvanceCalendarGeneration(reload: true);
        await Drain();
        Require(offers.Count == 3, "stale plan");

        // Keep one scheduler alive across the complete 8-day period. Include duplicate
        // clock samples, a rest day, a year boundary and the next weekly override.
        var continuous = new CalendarScheduler();
        continuous.Reset(At(midnight.AddSeconds(-1)));
        var seen = new List<(DateOnly Day, string Id)>();
        for (var wall = midnight; wall <= midnight.AddDays(7); wall = wall.AddSeconds(15))
        {
            var sample = At(wall);
            var tick = continuous.Advance(sample, doc.Resolve);
            Require(tick.Kind == CalendarTickKind.Normal && tick.Missed.Count == 0, "continuous clock");
            continuous.Advance(sample, doc.Resolve);
            await continuous.DrainAsync(a => { a(); return Task.CompletedTask; }, () => true,
                (date, id, current, token) =>
                {
                    if (current() && !token.IsCancellationRequested) seen.Add((date, id));
                    return Task.FromResult("");
                }, _ => seen.Add((default, "diagnostic")));
        }
        Require(seen.SequenceEqual(new[] { (day, "date"), (day.AddDays(2), "daily"), (day.AddDays(3), "daily"),
            (day.AddDays(4), "daily"), (day.AddDays(5), "daily"), (day.AddDays(6), "daily"), (day.AddDays(7), "weekly") }),
            "continuous daily offers");
        Console.WriteLine("PASS continuous calendar eight dates, seven offers, duplicate ticks, year rollover");

        var store = new CalendarStore(Path.Combine(root, "clock-boundaries.json"));
        Require(store.Save(doc, 0), "save");
        var plan = store.Read();
        var slot = plan.Resolve(day).Single();
        int Claim(bool automatic) => CalendarCoordinator.TryClaimMany(store,
            CalendarCoordinator.CreateCandidates<CalendarQueue>(slot.Queues, day, slot, At(midnight).Instant,
                q => q.ChannelId, q => q.Entries.Select(e => e.TaskId)), plan.Revision, automatic).Count;
        // Suspend an already dequeued start. Persist a different rule before its
        // preflight returns, then check both the cancellation and the durable guard.
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool entered = false, retired = false, leaked = false;
        scheduler.Reset(At(midnight.AddSeconds(-1)));
        scheduler.Advance(At(midnight), doc.Resolve);
        var pending = scheduler.DrainAsync(a => { a(); return Task.CompletedTask; }, () => true,
            async (date, id, current, token) =>
            {
                entered = date == day && id == slot.Id && current() && !token.IsCancellationRequested;
                await release.Task;
                retired = !current() && token.IsCancellationRequested;
                return "old generation";
            }, _ => leaked = true);
        Require(entered && !pending.IsCompleted, "preflight not suspended");
        var revised = store.Read();
        revised.Days["2026-12-28"] = [];
        Require(store.Save(revised, plan.Revision), "replace pending day");
        scheduler.AdvanceCalendarGeneration(reload: true);
        release.SetResult(true);
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Require(retired && !leaked && Claim(true) == 0 && store.Read().Runs.Count == 0, "retired preflight");
        revised = store.Read();
        revised.Days["2026-12-28"] = [slot.Copy()];
        Require(store.Save(revised, revised.Revision), "restore day");
        plan = store.Read();
        Console.WriteLine("PASS calendar edit while preflight suspended, stale offer and late diagnostics suppressed");
        Require(Claim(true) == 1 && Claim(true) == 0 && Claim(false) == 1 && Claim(true) == 0, "manual rerun");
        Require(store.Read().Runs.Select(r => r.Token).Distinct().Count() == 2, "claim count");
        Console.WriteLine("PASS calendar midnight, daily/weekly/date/rest, 20s vs 21s, sleep, zone, DST gap/fold, stale generation, manual rerun");
    }
}
