namespace Yomori.Services;

// Internal only. The producer supplies a freshly verified, read-only window identity.
// Never serialize these objects, use them as input authority or pool them across readers.
internal sealed class ReadOnlyFrameBuffer
{
    internal sealed record Source(string Channel, string Generation, int Epoch, string Binding,
        long AdapterLuid, int Width, int Height);
    internal sealed record Frame(Source Origin, long Sequence, long CapturedAtMs)
    {
        // A successful wait with no WGC update is not a publishable frame.
        internal bool IsIdle { get; private init; }
        internal static Frame Idle(Source source) => new(source, 0, 0) { IsIdle = true };
    }
    internal sealed record Ticket(int Index, long Version, Frame Image);
    internal enum Failure { Closed, SourceChanged, Sequence, Time, Idle, BorrowTimeout, Transfer }
    private readonly object _gate = new();
    private readonly Source _source;
    private readonly TimeProvider _time;
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Ticket? _writing, _ready, _borrowed;
    private long _version, _lastSequence, _activity, _borrowStart, _dropped;
    private Failure? _failure;
    private bool _returning;

    private readonly bool[] _readerKey = new bool[2];
    internal ReadOnlyFrameBuffer(Source source, TimeProvider time)
    {
        if (string.IsNullOrWhiteSpace(source.Channel) || string.IsNullOrWhiteSpace(source.Generation) ||
            string.IsNullOrWhiteSpace(source.Binding) || source.AdapterLuid == 0)
            throw new ArgumentException("Incomplete window identity", nameof(source));
        DirectFrameLayout.Create(source.Width, source.Height, "d3d11", null);
        _source = source;
        _time = time;
        _activity = time.GetTimestamp();
    }

    internal long Dropped { get { lock (_gate) return _dropped; } }
    internal Failure? Reason { get { lock (_gate) return _failure; } }
    internal Task Drained => _drained.Task;

    private void DrainIfIdle()
    {
        // A disconnected external reader may still hold its own texture handle.
        // Never reuse that texture. Only in-process GPU operations delay disposal.
        if (_failure != null && _writing == null && !_returning) _drained.TrySetResult();
    }

    private void Stop(Failure reason)
    {
        _failure ??= reason;
        _ready = _borrowed = null;
        _signal.TrySetResult();
        DrainIfIdle();
    }

    internal void Close() { lock (_gate) Stop(Failure.Closed); }

    private bool Live(Source current)
    {
        if (_failure != null) return false;
        if (_source != current) Stop(Failure.SourceChanged);
        else if (_borrowed != null && _time.GetElapsedTime(_borrowStart) >= TimeSpan.FromSeconds(5))
            Stop(Failure.BorrowTimeout);
        else if (_time.GetElapsedTime(_activity) >= TimeSpan.FromSeconds(30)) Stop(Failure.Idle);
        return _failure == null;
    }

    // Called from the owner's reaper even when there are no new frames.
    internal bool Check(Source current) { lock (_gate) return Live(current); }

    private bool Fresh(Frame frame)
    {
        long now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        if (frame.CapturedAtMs <= 0 || frame.CapturedAtMs > now || now - frame.CapturedAtMs >= 5000)
            Stop(Failure.Time);
        return _failure == null;
    }

    // copy must return only after submission, mutex release and source revalidation.
    // reclaim=true means an unread slot still has its reader key, not its writer key.
    internal bool Publish(Frame frame, Func<int, bool, Source?> copy)
    {
        Ticket write;
        bool reclaim;
        lock (_gate)
        {
            if (!Live(frame.Origin) || !Fresh(frame)) return false;
            if (frame.Sequence <= _lastSequence || _version == long.MaxValue)
            {
                Stop(Failure.Sequence);
                return false;
            }
            _lastSequence = frame.Sequence;
            if (_writing != null) { _dropped++; return false; }
            int index = (_borrowed ?? _ready) is { } occupied ? 1 - occupied.Index : 0;
            reclaim = _readerKey[index];
            if (_ready?.Index == index) { _ready = null; _dropped++; }
            _writing = write = new Ticket(index, ++_version, frame);
        }
        Source? after;
        try { after = copy(write.Index, reclaim); }
        catch
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.read-only-frame-buffer.publish.f1b26a1d", handledRoute: true);
            lock (_gate) { _writing = null; Stop(Failure.Transfer); }
            throw;
        }
        lock (_gate)
        {
            _writing = null;
            DrainIfIdle();
            // Failed zero-wait acquire: the slot never changed mutex owner or key.
            if (after == null) { _dropped++; return false; }
            if (!Live(after) || !Fresh(frame)) return false;
            _readerKey[write.Index] = true;
            if (_ready != null) _dropped++;
            _ready = write;
            _signal.TrySetResult();
            return true;
        }
    }

    // Notification only; the caller must revalidate before borrowing.
    internal Task WaitAsync(CancellationToken cancellation)
    {
        lock (_gate)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Live(_source)) throw new InvalidOperationException($"Frame stream ended: {_failure}");
            if (_borrowed != null) throw new InvalidOperationException("A frame is already borrowed");
            _activity = _time.GetTimestamp();
            if (_ready != null) return Task.CompletedTask;
            if (_signal.Task.IsCompleted) _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _signal.Task.WaitAsync(cancellation);
        }
    }

    internal Ticket? Borrow(Source current)
    {
        lock (_gate)
        {
            if (!Live(current) || _borrowed != null || _ready == null || !Fresh(_ready.Image)) return null;
            _activity = _borrowStart = _time.GetTimestamp();
            _borrowed = _ready;
            _ready = null;
            return _borrowed;
        }
    }

    // The authenticated connection must resolve the exact outstanding ticket. A tuple
    // with the same values from a different reader is not interchangeable.
    internal bool Return(Ticket ticket, Func<int, Source> checkReturned)
    {
        lock (_gate)
        {
            if (ticket == null || _returning || !ReferenceEquals(ticket, _borrowed) ||
                !Live(_source) || !Fresh(ticket.Image)) return false;
            _returning = true;
        }
        Source after;
        try { after = checkReturned(ticket.Index); }
        catch
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.read-only-frame-buffer.return.c53c4c4a", handledRoute: true);
            lock (_gate) { _returning = false; Stop(Failure.Transfer); }
            throw;
        }
        lock (_gate)
        {
            _returning = false;
            DrainIfIdle();
            if (!Live(after) || !Fresh(ticket.Image)) return false;
            _readerKey[ticket.Index] = false;
            _borrowed = null;
            _activity = _time.GetTimestamp();
            return true;
        }
    }
}
