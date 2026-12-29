namespace Yomori.Services;

// One video pump, one ordered command consumer. A queued command blocks ALL reads,
// not just adaptive sampling. The writer releases its turn after a complete flush.
internal sealed class SkySampleGate
{
    private readonly object _sync = new();
    private TaskCompletionSource _changed = Signal();
    private bool _reading, _dispatch, _refresh;
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void Pulse()
    {
        var old = _changed;
        _changed = Signal();
        old.TrySetResult();
    }
    internal sealed class Lease(Action release, bool urgent = false) : IDisposable
    {
        private int _closed;
        internal bool Urgent { get; } = urgent;
        public void Dispose() { if (Interlocked.Exchange(ref _closed, 1) == 0) release(); }
    }
    internal async Task<Lease> ReadAsync(CancellationToken token)
    {
        while (true)
        {
            Task changed;
            lock (_sync)
            {
                token.ThrowIfCancellationRequested();
                if (!_reading && (!_dispatch || _refresh))
                {
                    _reading = true;
                    bool urgent = _refresh;
                    _refresh = false;
                    return new Lease(EndRead, urgent);
                }
                changed = _changed.Task;
            }
            await changed.WaitAsync(token);
        }
    }
    private void EndRead()
    {
        lock (_sync) { _reading = false; Pulse(); }
    }
    private void EndDispatch()
    {
        lock (_sync) { _dispatch = _refresh = false; Pulse(); }
    }
    internal async Task<Lease> DispatchAsync(CancellationToken token, Func<bool>? refreshOnce = null)
    {
        lock (_sync)
        {
            if (_dispatch) throw new InvalidOperationException("已有输入正在派发。");
            _dispatch = true;
        }
        bool transferred = false;
        try
        {
            while (true)
            {
                Task changed;
                lock (_sync)
                {
                    token.ThrowIfCancellationRequested();
                    if (!_reading && !_refresh)
                    {
                        if (refreshOnce?.Invoke() != true)
                        {
                            transferred = true;
                            return new Lease(EndDispatch);
                        }
                        refreshOnce = null;
                        _refresh = true;
                        Pulse(); // lend exactly one turn to the original pump, never start a second reader
                    }
                    changed = _changed.Task;
                }
                await changed.WaitAsync(token);
            }
        }
        finally { if (!transferred) EndDispatch(); }
    }
    internal static bool Evidence(bool sampled, long ticks, long floor) => !sampled && ticks > floor;
    internal static bool PublishedEvidence(string? binding, bool stableObservation, bool sampled, long ticks, long floor) =>
        Evidence(sampled, ticks, floor) && (binding switch
        {
            null or "" or "desk3:change" or "desk3:wait" or "window-only" or "desk3:observed" => false,
            "monitor-only" => stableObservation,
            _ => !stableObservation
        });
    internal static bool Released(bool reserved, bool uncertain, int held, long floor) =>
        reserved && !uncertain && held == 0 && floor > 0;
}

// The source stays fixed. Neither a wait token nor a single snapshot of a new
// foreground is sufficient to authorize the next desktop decision.
internal sealed class SkyDesktopTransition
{
    private string? _from, _to;
    private long _seq;
    private int _seen;
    internal bool Ready => _seen >= 2;
    internal void Begin(string from) { _from = from; _seq = 0; Gap(); }
    internal void Gap() { _seen = 0; _to = null; }
    internal void Publish(string? next, long seq)
    {
        if (_from == null || next == _from || next is null or "monitor-only" or "desk3:wait" or "desk3:change" ||
            !next.StartsWith("desk3:", StringComparison.Ordinal) || seq <= _seq) { Gap(); return; }
        _seq = seq;
        _seen = next == _to ? _seen + 1 : 1;
        _to = next;
    }
}

// A no-write frame response alone is never a zero-delivery proof. Wait for the
// matching input reply and marker retirement; a failed or superseded job cannot
// lend this permit to a later read.
internal sealed class SkyZeroRead(int serial)
{
    private readonly TaskCompletionSource<bool> _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Serial { get; } = serial;
    internal void Settle(bool retired) => _settled.TrySetResult(retired);
    internal async Task<bool> VerifiedAsync(int candidate, CancellationToken token) =>
        candidate == Serial && Serial > 0 && await _settled.Task.WaitAsync(token);
}
