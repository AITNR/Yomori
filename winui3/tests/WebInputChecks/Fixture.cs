using Yomori.Lan;

// Drive both lease timers and Task.WaitAsync without sleeps, Windows input, network or a UI.
internal sealed class Clock : TimeProvider
{
    private long _now;
    private readonly List<Alarm> _alarms = [];
    public override long TimestampFrequency => 1000;
    public override long GetTimestamp() => _now;
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(_now);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var alarm = new Alarm(this, callback, state);
        _alarms.Add(alarm);
        alarm.Change(dueTime, period);
        return alarm;
    }

    public void Advance(int milliseconds)
    {
        long until = _now + milliseconds;
        while (_alarms.MinBy(a => a.Due) is { } alarm && alarm.Due <= until)
        {
            _now = alarm.Due;
            alarm.Fire();
        }
        _now = until;
    }

    private sealed class Alarm(Clock clock, TimerCallback callback, object? state) : ITimer
    {
        private long _period;
        internal long Due { get; private set; }
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime < TimeSpan.Zero ? long.MaxValue : clock._now + (long)Math.Ceiling(dueTime.TotalMilliseconds);
            _period = (long)period.TotalMilliseconds;
            return true;
        }
        internal void Fire()
        {
            Due = _period > 0 ? Due + _period : long.MaxValue;
            callback(state);
        }
        public void Dispose() => clock._alarms.Remove(this);
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}

internal sealed class FakeHost : IWebInputHost
{
    public object Gate { get; } = new();
    internal readonly Dictionary<Guid, WebInputProof> Proofs = [];
    private readonly Dictionary<(string Host, string Account, int Session), Guid> _owners = [];
    internal readonly List<(WebInputTarget Target, Guid Operation, WebInputSignal Signal, int X, int Y)> Events = [];
    internal Func<WebInputSignal, Task<bool>> Reply = _ => Task.FromResult(true);
    internal Func<WebInputSignal, bool> Release = _ => true;
    internal bool OriginalVerified = true;
    internal Guid LocalProof;
    internal string? ThrowAt;
    internal int VacateCalls;
    internal int Occupied => _owners.Count;

    public WebInputProof? Inspect(WebObservationTarget source) => ThrowAt == nameof(Inspect)
        ? throw new IOException() : Proofs.GetValueOrDefault(source.ConnectionId);
    private static (string, string, int) Identity(WebInputTarget t) => (t.Host, t.Account, t.Session);
    public bool TryOccupy(WebInputTarget t, Guid op) => ThrowAt == nameof(TryOccupy)
        ? throw new IOException() : _owners.TryAdd(Identity(t), op);
    public bool Owns(WebInputTarget t, Guid op) => ThrowAt == nameof(Owns)
        ? throw new IOException() : _owners.GetValueOrDefault(Identity(t)) == op;
    public void Vacate(WebInputTarget t, Guid op)
    {
        VacateCalls++;
        if (ThrowAt == nameof(Vacate)) throw new IOException();
        if (_owners.GetValueOrDefault(Identity(t)) != op) throw new InvalidOperationException("Wrong owner vacated");
        _owners.Remove(Identity(t));
    }
    public Task<bool> Submit(WebInputTarget t, Guid op, WebInputIntent intent, WebInputSignal signal, int x, int y)
    {
        Events.Add((t, op, signal, x, y));
        return Reply(signal);
    }
    public bool ReleaseOriginal(WebInputTarget t, Guid op, WebInputIntent intent, WebInputSignal signal, int x, int y)
    {
        if (!OriginalVerified) return false;
        Events.Add((t, op, signal, x, y));
        return Release(signal);
    }
    public bool VerifiedReleasedLocally(WebInputTarget t, Guid op) => ThrowAt == nameof(VerifiedReleasedLocally)
        ? throw new IOException() : OriginalVerified && LocalProof == op && Owns(t, op);
}

internal sealed class Fixture : IDisposable
{
    internal readonly Clock Clock = new();
    internal readonly FakeHost Host;
    internal readonly WebInputLease Input;
    internal readonly WebObservationLease View;
    internal readonly CancellationTokenSource Disconnect = new(), Logout = new();
    internal readonly WebObservationTarget Source;
    internal readonly WebInputTarget Target;
    internal readonly Guid Observation;
    internal long Frame;
    internal WebInputProof Proof
    {
        get => Host.Proofs[Source.ConnectionId];
        set => Host.Proofs[Source.ConnectionId] = value;
    }

    internal Fixture(FakeHost? host = null, string channel = "one", bool frame = true)
    {
        Host = host ?? new();
        Source = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), channel, Guid.NewGuid());
        Target = new(Source, "v1", "host", "account", 7, Guid.NewGuid(), 42, 101, 80, 4, 8,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new(1, 144, -100, 50, 1000, 600, 10, 20, 800, 500));
        Proof = new(Target, true, true, true, true, true);
        View = new(Source.Workspace, Source.Epoch, enabled: true, Clock);
        var connection = new WebObservationConnection(Source.DeviceId, Source.ConnectionId, Source.Workspace,
            [channel], Clock.GetUtcNow().AddHours(1), Logout.Token, Disconnect.Token);
        if (!View.TryRequest(connection, Source, out Observation) || !View.ApproveLocally(Observation, Source, true, out _) ||
            !View.CompleteOpen(Observation, Source, true)) throw new InvalidOperationException("W4 open");
        if (frame) Publish();
        Input = new(Host, ReadFrame, Clock, enabled: true);
    }

    private bool ReadFrame(WebObservationTarget source, out WebObservationFrame? frame) =>
        Host.ThrowAt == nameof(View.TryGetAcknowledgedFrame) ? throw new IOException() :
        View.TryGetAcknowledgedFrame(source, out frame);

    internal void Publish()
    {
        if (!View.TryRecordSentFrame(Observation, Source, ++Frame, Clock.GetTimestamp()) ||
            !View.TryAcknowledge(Observation, Source, Frame)) throw new InvalidOperationException("W4 frame");
    }

    internal Guid Approve(WebInputIntent intent)
    {
        var op = Input.Request(Source, intent);
        if (op == null || !Input.Confirm(op.Value, true)) throw new InvalidOperationException("W5 approval");
        return op.Value;
    }

    internal Task<bool> Send(Guid op, long seq, WebInputAction action, double x = 0, double y = 0) =>
        Input.SendAsync(Source, new(op, seq, Frame, action, x, y));

    internal bool Signals(params WebInputSignal[] signals) => Host.Events.Select(e => e.Signal).SequenceEqual(signals);

    public void Dispose()
    {
        Input.Dispose();
        View.Dispose();
        Disconnect.Dispose();
        Logout.Dispose();
    }
}
