using Yomori.Transport;
using static Yomori.Transport.InputHostSignal;

namespace Yomori.Host;

// The port is created from a local selection. Neither Inspect nor Deliver accepts
// an HWND. Cleanup relaxes foreground only, never identity or client geometry.
internal interface ITargetInputPort
{
    InputHostSurface? Inspect(bool cleanup);
    // Invoke begin immediately before the actual window message, after all local checks.
    bool Deliver(InputHostSurface original, InputHostIntent intent, InputHostSignal signal, Func<bool> begin);
}

// A small ring of metadata from completed W4 writes. No image, title or browser
// clock participates in authorizing a gesture. An evicted reference fails closed.
internal sealed class TargetInputFrames(FrameBinding binding)
{
    private readonly (long Sequence, long Ticks)[] _frames = new (long, long)[64];
    private ulong _sequence;
    private long _last;

    internal void Published(FrameHeader header)
    {
        lock (_frames)
        {
            if (!header.Valid(binding.Window, _sequence, _last)) return;
            _sequence = header.Sequence;
            _last = header.Ticks;
            _frames[_sequence % (ulong)_frames.Length] = ((long)_sequence, _last);
        }
    }

    internal bool Contains(InputHostFrame frame)
    {
        lock (_frames) return frame.Sequence > 0 && _frames[frame.Sequence % _frames.Length] == (frame.Sequence, frame.CapturedAt);
    }
}

// Lives in the selector process. The watchdog, EOF, explicit release and W4 loss
// all drain the same attempt ledger. Nothing waits on the network under this gate.
internal sealed class TargetInputExecutor : IDisposable
{
    private readonly object _gate = new();
    private readonly ITargetInputPort _port;
    private readonly InputHostSurface _surface;
    private readonly TargetInputFrames _frames;
    private readonly Guid _agent;
    private readonly TimeProvider _clock;
    private readonly CancellationToken _stopped;
    private readonly Action _lost;
    private readonly ITimer _watch;
    private readonly HashSet<Guid> _used = [];
    private readonly HashSet<Guid> _proofs = [];
    private TargetInputGrant? _grant;
    private InputHostFrame? _frame;
    private InputHostSignal? _up, _shiftUp;
    private long _started, _updated, _sequence;
    private int _x, _y;
    private bool _shift, _down, _unknown, _closed;
    private bool Holding => _shift || _down;

    internal TargetInputExecutor(ITargetInputPort port, InputHostSurface surface, TargetInputFrames frames,
        Guid agent, TimeProvider clock, CancellationToken stopped, Action lost)
    {
        _port = port;
        _surface = surface;
        _frames = frames;
        _agent = agent;
        _clock = clock;
        _stopped = stopped;
        _lost = lost;
        var period = TimeSpan.FromMilliseconds(25);
        _watch = clock.CreateTimer(_ => Check(), null, period, period);
    }

    private bool Matches(bool cleanup)
    {
        try { return _surface.Valid && _port.Inspect(cleanup) == _surface; }
        catch (Exception) { return false; }
    }

    private bool Recent(long start, long now, int ms) => start > 0 && start <= now &&
        _clock.GetElapsedTime(start, now) < TimeSpan.FromMilliseconds(ms);

    private bool Live(bool drainExpired = false)
    {
        if (_closed || _unknown || _stopped.IsCancellationRequested || !Matches(false)) return false;
        long now = _clock.GetTimestamp();
        if (_stopped.IsCancellationRequested) return false;
        if (!Holding || (_frame != null && Recent(_frame.CapturedAt, now, 350) &&
            Recent(_started, now, 6000) && Recent(_updated, now, 400))) return true;
        if (!drainExpired) return false;
        // The Host may be racing this same deadline. Retire the operation here,
        // keeping only exact successful receipts on the still-live original pipe.
        // An EOF or identity loss instead closes this executor irreversibly.
        while (Holding) ReleaseOne();
        return !_unknown && !_stopped.IsCancellationRequested;
    }

    private void Check()
    {
        lock (_gate)
        {
            if (_closed || Live(drainExpired: true)) return;
            Stop();
        }
        _lost();
    }

    private bool AcceptFrame(InputHostFrame frame, bool requireNew)
    {
        long now = _clock.GetTimestamp();
        if (frame.ObservationId == Guid.Empty || frame.SentAt < frame.CapturedAt || frame.SentAt > now ||
            !Recent(frame.CapturedAt, now, 350) || !_frames.Contains(frame)) return false;
        if (_frame == null) return true;
        return frame.ObservationId == _frame.ObservationId && ((!requireNew && frame == _frame) ||
            (frame.Sequence > _frame.Sequence && frame.CapturedAt > _frame.CapturedAt && frame.SentAt >= _frame.SentAt));
    }

    private bool Inside(InputHostSignal s) => (uint)s.X < (uint)_surface.ClientWidth && (uint)s.Y < (uint)_surface.ClientHeight;

    internal bool Execute(TargetInputCall call)
    {
        lock (_gate)
        {
            if (_closed || _unknown) return false;
            if (!Live(drainExpired: true)) { Stop(); return false; }
            if (!call.Valid(_agent)) return false;
            bool same = _grant == call.Grant;
            if (call.Action == "verify") return same && !Holding && _up != null && (!_grant!.Intent.Shift || _shiftUp != null);
            if (call.Action == "pulse")
            {
                if (!same || !_down || !AcceptFrame(call.Frame!, true)) return false;
                _frame = call.Frame;
                _updated = _clock.GetTimestamp();
                return true;
            }
            var signal = call.Signal!;
            if (call.Action == "release")
            {
                if (!same) return false;
                // An exactly matching, previously successful receipt is idempotent.
                if (signal == _up || signal == _shiftUp) return true;
                if (!Holding || signal.Sequence != _sequence + 1 || signal.Kind != (_down ? Up : ShiftUp) ||
                    signal.X != _x || signal.Y != _y) return false;
                if (ReleaseOne()) return true;
                Stop();
                return false;
            }
            var intent = call.Grant.Intent;
            if (Holding ? !same || _up != null || signal.Sequence != _sequence + 1 :
                signal.Sequence != 1 || _used.Contains(call.Grant.Operation) || _proofs.Contains(call.Grant.Proof)) return false;
            int expected = _down ? Move : _shift ? Down : intent.Shift ? ShiftDown : intent.Mode == 4 ? Relative : Down;
            bool completingChord = same && _shift && !_down && signal.Kind == Down;
            if (signal.Kind != expected || !AcceptFrame(call.Frame!, !completingChord)) return false;
            if (signal.Kind == Relative)
            {
                if (signal.X is < -2048 or > 2048 || signal.Y is < -2048 or > 2048 || signal.X == 0 && signal.Y == 0) return false;
            }
            else if (intent.Mode == 1 ? signal.X != 0 || signal.Y != 0 || _down : !Inside(signal)) return false;
            if (_shift && !_down && (signal.X != _x || signal.Y != _y || call.Frame != _frame)) return false;
            if (_down && signal.X == _x && signal.Y == _y) return false;
            if (!Holding)
            {
                if (_used.Count >= 4096) return false;
                _used.Add(call.Grant.Operation);
                _proofs.Add(call.Grant.Proof);
                _grant = call.Grant;
                _up = _shiftUp = null;
                _started = _clock.GetTimestamp();
            }
            bool Begin()
            {
                // Local hit testing can fail or take time. Do not arm a release for
                // a rejected press or change a held button's last delivered location.
                long now = _clock.GetTimestamp();
                if (_closed || _stopped.IsCancellationRequested || !Recent(_started, now, 6000) ||
                    !Recent(call.Frame!.CapturedAt, now, 350) || Holding &&
                    (!Recent(_updated, now, 400) || !Recent(_frame!.CapturedAt, now, 350))) return false;
                _frame = call.Frame;
                _updated = now;
                _sequence = signal.Sequence;
                _x = signal.X;
                _y = signal.Y;
                if (signal.Kind == ShiftDown) _shift = true;
                if (signal.Kind == Down) _down = true;
                return true;
            }
            if (Deliver(signal, Begin) && Live()) return true;
            Stop();
            return false;
        }
    }

    private bool Deliver(InputHostSignal signal, Func<bool> begin)
    {
        try { return _port.Deliver(_surface, _grant!.Intent, signal, begin); }
        catch (Exception) { return false; }
    }

    private bool ReleaseOne()
    {
        bool primary = _down;
        if (primary) _down = false;
        else _shift = false;
        var release = new InputHostSignal(++_sequence, primary ? Up : ShiftUp, _x, _y);
        if (!Matches(true) || !Deliver(release, static () => true)) { _unknown = true; return false; }
        if (primary) _up = release;
        else _shiftUp = release;
        return true;
    }

    private void Stop()
    {
        _closed = true;
        while (Holding) ReleaseOne();
    }

    public void Dispose()
    {
        _watch.Dispose();
        lock (_gate) Stop();
    }
}
