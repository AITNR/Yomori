// Advancing the clock triggers expiry without a request or a read of the lease state.
internal sealed class TestClock : TimeProvider
{
    private Timer? _timer;
    private long _ticks = TimeSpan.TicksPerDay;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    public TimeSpan AdvanceAfterNextUtcRead { get; set; }
    public override DateTimeOffset GetUtcNow()
    {
        var now = DateTimeOffset.UnixEpoch.AddTicks(_ticks);
        _ticks += AdvanceAfterNextUtcRead.Ticks;
        AdvanceAfterNextUtcRead = TimeSpan.Zero;
        return now;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (_timer != null) throw new InvalidOperationException("Unexpected second timer.");
        _timer = new Timer(this, callback, state);
        _timer.Change(dueTime, period);
        return _timer;
    }

    public void Advance(TimeSpan delta, bool fire = true)
    {
        _ticks += delta.Ticks;
        if (fire) _timer?.Fire();
    }

    private sealed class Timer(TestClock clock, TimerCallback callback, object? state) : ITimer
    {
        private long _due = long.MaxValue;
        private bool _disposed;
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (period != Timeout.InfiniteTimeSpan) throw new InvalidOperationException("Expected one shot.");
            _due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : clock.GetTimestamp() + dueTime.Ticks;
            return true;
        }

        public void Fire()
        {
            if (_due > clock.GetTimestamp()) return;
            _due = long.MaxValue;
            callback(state);
        }

        public void Dispose() { _disposed = true; _due = long.MaxValue; }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
