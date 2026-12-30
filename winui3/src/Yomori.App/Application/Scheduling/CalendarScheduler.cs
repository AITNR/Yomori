using Yomori.Domain.Calendar;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Scheduling;

// All queue mutations happen on the owner thread; cancellation is also sampled by worker probes.
internal sealed class CalendarScheduler
{
    private readonly record struct PendingCalendarSlot(DateOnly Day, string SlotId, string DisplayTime, long Generation);
    private readonly Queue<PendingCalendarSlot> _calendarPending = new();
    private readonly HashSet<string> _handled = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _announced = new(StringComparer.OrdinalIgnoreCase);
    private DateOnly _handledDay;
    private CalendarTimeSnapshot _baseline = new(default, default, string.Empty, default);
    private long _calendarGeneration;
    private CancellationTokenSource _calendarPreflightGeneration = new();
    private bool _dispatching;
    internal DateTime BaselineWall => _baseline.LocalWall;
    internal long Generation => Interlocked.Read(ref _calendarGeneration);
    internal CancellationToken Token => Volatile.Read(ref _calendarPreflightGeneration).Token;
    internal bool Announce(string key) => _announced.Add(key);
    internal void MarkMissed(string key) => _handled.Add(key);

    internal void AdvanceCalendarGeneration(bool reload = false)
    {
        Interlocked.Increment(ref _calendarGeneration);
        var previous = Interlocked.Exchange(ref _calendarPreflightGeneration, new CancellationTokenSource());
        _calendarPending.Clear();
        if (reload) { _handled.Clear(); _announced.Clear(); }
        try { previous.Cancel(); }
        catch (ObjectDisposedException error)
        {
            FailureLog.Write("calendar.clock.preflight-cancel-stale", error,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
        }
    }

    internal void Reset(CalendarTimeSnapshot current)
    {
        if (_handledDay != current.Day)
        {
            _handledDay = current.Day;
            _handled.Clear();
            _announced.Clear();
        }
        _baseline = current;
    }

    internal List<CalendarCoordinator.TimedSlot> Missed(DateTime start, DateTime end,
        Func<DateOnly, IReadOnlyList<CalendarSlot>> resolve, Func<DateOnly, CalendarSlot, bool> ran) =>
        CalendarCoordinator.ScanMissedWindow(start, end, resolve, ran, _handled).ToList();

    internal List<CalendarCoordinator.TimedSlot> EarlierToday(DateTime wall,
        Func<DateOnly, IReadOnlyList<CalendarSlot>> resolve, Func<DateOnly, CalendarSlot, bool> ran) =>
        CalendarCoordinator.ScanEarlierToday(wall, resolve, ran, _handled).ToList();

    internal (CalendarTickKind Kind, List<CalendarCoordinator.TimedSlot> Missed) Advance(
        CalendarTimeSnapshot current, Func<DateOnly, IReadOnlyList<CalendarSlot>> resolve)
    {
        var previous = _baseline;
        var (tick, due, missed) = CalendarSchedule.Advance(previous, current, resolve,
            ref _handledDay, _handled, _announced);
        if (tick != CalendarTickKind.Normal) return (tick, missed);
        _baseline = current;
        if (current.Instant <= previous.Instant) return (tick, missed);
        foreach (var item in due)
            _calendarPending.Enqueue(new PendingCalendarSlot(item.Day, item.SlotId, item.DisplayTime, Generation));
        return (tick, missed);
    }

    internal delegate Task<string> StartSlot(DateOnly day, string slotId, Func<bool> stillCurrent, CancellationToken token);

    internal async Task DrainAsync(Func<Action, Task> onOwner, Func<bool> active, StartSlot start, Action<string> log)
    {
        if (_dispatching || _calendarPending.Count == 0 || !active()) return;
        _dispatching = true;
        var drained = false;
        try
        {
            while (true)
            {
                PendingCalendarSlot? pending = null;
                Task<string>? dispatch = null;
                await onOwner(() =>
                {
                    while (_calendarPending.Count > 0)
                    {
                        var candidate = _calendarPending.Dequeue();
                        if (candidate.Generation != Generation || !active()) continue;
                        pending = candidate;
                        var token = Token;
                        dispatch = start(candidate.Day, candidate.SlotId,
                            () => candidate.Generation == Generation && active(), token);
                        return;
                    }
                    drained = true;
                });
                if (drained) break;
                if (pending is not { } item || dispatch is null) continue;
                string? message;
                try { message = await dispatch; }
                catch (Exception error)
                {
                    FailureLog.Write("calendar-clock.dispatch", error, item.SlotId, level: FailureLog.Level.Warning);
                    message = "自动启动失败，详情已写入诊断日志。";
                }
                await onOwner(() =>
                {
                    if (item.Generation != Generation || !active()) return;
                    if (!string.IsNullOrWhiteSpace(message)) log($"[日历定时] {item.DisplayTime} {message}");
                });
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar-clock.dispatch-loop", error, level: FailureLog.Level.Warning);
        }
        finally
        {
            try
            {
                await onOwner(() =>
                {
                    _dispatching = false;
                    // A tick can enqueue while the empty dequeue is returning to this continuation.
                    if (drained && active() && _calendarPending.Count > 0)
                        _ = DrainAsync(onOwner, active, start, log);
                });
            }
            catch (Exception error)
            {
                _dispatching = false;
                FailureLog.Write("calendar-clock.dispatch-finish", error, level: FailureLog.Level.Warning);
            }
        }
    }
}
