// Deterministic clock shared by pairing, approval, observation, W5 and async timeouts.
internal sealed class TestClock : TimeProvider
{
    private readonly List<Alarm> _alarms = [];
    private long _now = 1000;
    public override long TimestampFrequency => 1000;
    public override long GetTimestamp() => Interlocked.Read(ref _now);
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(GetTimestamp());

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var alarm = new Alarm(this, callback, state);
        lock (_alarms)
        {
            _alarms.Add(alarm);
            alarm.Change(dueTime, period);
        }
        return alarm;
    }

    internal void Advance(int milliseconds)
    {
        var until = _now + milliseconds;
        while (true)
        {
            Alarm? next;
            lock (_alarms)
            {
                next = _alarms.MinBy(a => a.Due);
                if (next == null || next.Due > until) { _now = until; return; }
                _now = next.Due;
                next.Due = next.Period > 0 ? _now + next.Period : long.MaxValue;
            }
            next.Fire();
        }
    }

    private sealed class Alarm(TestClock clock, TimerCallback callback, object? state) : ITimer
    {
        internal long Due, Period;
        internal void Fire() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._alarms)
            {
                Due = dueTime < TimeSpan.Zero ? long.MaxValue : clock._now + (long)Math.Ceiling(dueTime.TotalMilliseconds);
                Period = (long)period.TotalMilliseconds;
            }
            return true;
        }
        public void Dispose() { lock (clock._alarms) clock._alarms.Remove(this); }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
