using Yomori.Domain.Calendar;
using Yomori.Domain.Runs;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Scheduling;

// The scheduler and V2 transaction are production code. The test never loads an AppConfig,
// contacts an agent or invokes a script. A controlled executor replaces the dispatch boundary.
internal sealed class CalendarProbe
{
    private readonly CalendarStore _store;
    private readonly DateTime _wall = new(2026, 1, 15, 8, 0, 0, DateTimeKind.Unspecified);
    private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _batch = Guid.NewGuid().ToString("N");
    private readonly RunHostSettlementLedger<RunCommandRequest, string> _ledger;
    private int _starts;

    internal CalendarProbe(string root)
    {
        _ledger = new(_batch);
        _store = new CalendarStore(Path.Combine(root, "daily_orchestration.v2.json"));
        var plan = new CalendarDocument
        {
            CalendarMode = true,
            Library = [new TaskDefinition { Id = "test", Task = new TaskConfig { Name = "probe" } }],
            Daily = [new CalendarSlot { Id = "slot", Time = "08:00", Queues =
                [new CalendarQueue { ChannelId = "isolated", Entries = [new CalendarEntry { TaskId = "test" }] }] }]
        };
        if (!_store.Save(plan, 0)) throw new InvalidOperationException("Probe plan was not created");
    }

    internal Task Started => _started.Task;
    internal void CompleteExecutor() => _finish.SetResult();

    internal Snapshot Read(Guid epoch, SurfaceMountToken mount, long frame, NoticeHistory history)
    {
        var run = _store.Read().Runs.Single();
        if (run.BatchId != _batch || run.ChannelId != "isolated" || run.SlotId != "slot")
            throw new InvalidDataException("Lost the original calendar binding");
        if (run.Status != "dispatched") throw new InvalidDataException("Expected dispatch evidence");
        var status = _ledger.IsFinalized ? _ledger.Results.Single() : run.Status;
        return new(Environment.ProcessId, epoch, _batch, run.Token, status, _starts, _ledger.Results.Count,
            mount.ConnectionInstance, mount.MountGeneration, frame, history);
    }

    // Replaying the same interval with a fresh scheduler also exercises durable deduplication.
    internal async Task TickAsync(bool replay, CancellationToken ct)
    {
        CalendarTimeSnapshot Sample(DateTime wall) => new(new DateTimeOffset(wall), wall,
            TimeZoneInfo.Local.Id, TimeZoneInfo.Local.GetUtcOffset(wall));
        var scheduler = new CalendarScheduler();
        scheduler.Reset(Sample(_wall.AddSeconds(-1)));
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
        if (!await timer.WaitForNextTickAsync(ct)) throw new InvalidOperationException("Timer stopped");
        var plan = _store.Read();
        var now = Sample(_wall);
        var tick = scheduler.Advance(now, plan.Resolve);
        if (tick.Kind != CalendarTickKind.Normal || tick.Missed.Count != 0)
            throw new InvalidOperationException("Expected a normal calendar tick");
        int offered = 0;
        Exception? failure = null;
        // No second mutation is allowed while DrainAsync is suspended on the test executor.
        await scheduler.DrainAsync(action => { action(); return Task.CompletedTask; },
            () => !ct.IsCancellationRequested, Dispatch, message => failure ??= new InvalidOperationException(message));
        if (failure is not null) throw new InvalidOperationException("Calendar dispatch failed", failure);
        if (offered != 1 || _starts != 1 || !_ledger.IsFinalized || _ledger.Results.Count != 1 || _store.Read().Runs.Count != 1)
            throw new InvalidOperationException("Expected one offer per tick and one execution overall");

        async Task<string> Dispatch(DateOnly day, string id, Func<bool> current, CancellationToken token)
        {
            try
            {
                offered++;
                token.ThrowIfCancellationRequested();
                var reason = CalendarCoordinator.ValidateCalendarStart(_store.Read(), day, id, plan.Revision,
                    true, now.Instant, CalendarExecutionScope.Date, out var slot);
                if (reason != null || slot == null || !current()) throw new InvalidOperationException(reason ?? "Stale slot");
                var result = CalendarSchedule.Claim<CalendarQueue>(slot.Queues, day, slot, now.Instant,
                    queue => queue.ChannelId, queue => queue.Entries.Select(e => e.TaskId), queue => queue.ChannelId,
                    candidates => CalendarCoordinator.TryClaimMany(_store, candidates, plan.Revision, automatic: true));
                if (replay)
                {
                    if (result.Claims.Count != 0 || result.Occupied.Count != 1)
                        throw new InvalidOperationException("Replayed interval was admitted");
                    return "";
                }
                var (queue, run) = result.Claims.Single();
                var session = new RunCommandRequest(_batch, queue.ChannelId, Guid.NewGuid().ToString("N"),
                    null, false, queue.Entries.Count);
                if (!current() || !CalendarCoordinator.CanContinueClaim(_store.Read(), plan.Revision, run.Token,
                    day, id, queue.ChannelId, _batch)) throw new InvalidOperationException("Invalid claim");
                if (!_ledger.TryRegister(session, session) ||
                    !_ledger.TryReserveLaunch(session, queue.ChannelId, session.SessionId, null) ||
                    _ledger.TakeWriteDirective(session, queue.ChannelId, session.SessionId, null) is null ||
                    _ledger.TakeWriteDirective(session, queue.ChannelId, session.SessionId, null) is not null)
                    throw new InvalidOperationException("Expected exactly one launch authorization");
                _starts++;
                if (!_store.NoteBatch(run.Token, _batch, "dispatched"))
                    throw new InvalidOperationException("Could not bind the calendar claim");
                _started.SetResult();
                await _finish.Task.WaitAsync(ct);
                if (!current() || !_ledger.TryAcceptHostResult(session, "completed") ||
                    _ledger.TryAcceptHostResult(session, "duplicate") || !_ledger.TryFinalize() || _ledger.TryFinalize())
                    throw new InvalidOperationException("Expected one result and one finalization");
                return "";
            }
            catch (Exception error)
            {
                failure = error;
                _started.TrySetException(error);
                throw;
            }
        }
    }
}
