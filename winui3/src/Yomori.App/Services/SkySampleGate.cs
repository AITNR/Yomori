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
    internal static bool Released(bool reserved, bool uncertain, int held, long floor) =>
        reserved && !uncertain && held == 0 && floor > 0;
}
