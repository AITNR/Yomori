// TestServer, pairing, and the observation owner all use this same monotonic test clock.
internal sealed class Clock : TimeProvider
{
    private readonly HashSet<Alarm> _alarms = [];
    private long _now = 1;
    public override long TimestampFrequency => 1000;
    public override long GetTimestamp() => Interlocked.Read(ref _now);
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(GetTimestamp());

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var alarm = new Alarm(this, callback, state);
        lock (_alarms) _alarms.Add(alarm);
        alarm.Change(dueTime, period);
        return alarm;
    }

    internal void Advance(int milliseconds)
    {
        var until = GetTimestamp() + milliseconds;
        while (true)
        {
            Alarm? next;
            lock (_alarms)
            {
                next = _alarms.MinBy(a => a.Due);
                if (next == null || next.Due > until) { _now = until; return; }
                _now = next.Due;
                next.Reschedule();
            }
            next.Fire(); // Callbacks may synchronously arm a different timer or acquire a lease lock.
        }
    }

    private sealed class Alarm(Clock clock, TimerCallback callback, object? state) : ITimer
    {
        internal long Due = long.MaxValue;
        private long _period;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._alarms)
            {
                if (!clock._alarms.Contains(this)) return false;
                Due = dueTime < TimeSpan.Zero ? long.MaxValue : clock.GetTimestamp() + (long)Math.Ceiling(dueTime.TotalMilliseconds);
                _period = (long)period.TotalMilliseconds;
                return true;
            }
        }

        internal void Reschedule() => Due = _period > 0 ? Due + _period : long.MaxValue;
        internal void Fire() => callback(state);
        public void Dispose() { lock (clock._alarms) clock._alarms.Remove(this); }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
