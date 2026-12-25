using System.Runtime.ExceptionServices;
using Buffer = Yomori.Services.ReadOnlyFrameBuffer;

namespace Yomori.Services;

internal sealed class VideoCounters(Func<int> fps)
{
    private long _published, _received, _busy, _ticks;
    internal void Observe(long published, long busy)
    {
        Interlocked.Exchange(ref _published, published);
        Interlocked.Exchange(ref _busy, busy);
    }
    internal void Received(long ticks)
    {
        Interlocked.Exchange(ref _ticks, ticks);
        Interlocked.Increment(ref _received);
    }
    internal object Snapshot() => new { mode = "window_publisher_v1", targetFps = fps(),
        published = Interlocked.Read(ref _published), received = Interlocked.Read(ref _received),
        busy = Interlocked.Read(ref _busy), sourceTicks = Interlocked.Read(ref _ticks) };
}

// One serial producer per verified source. Reserved pipes join only on first demand.
internal sealed class WindowFrameProducer : IAsyncDisposable
{
    private readonly WindowFrameFanout _fanout;
    private readonly WindowFrameFanout.Key _key;
    private readonly Func<WindowFrameFanout.Key> _current;
    private readonly CancellationTokenSource _stop;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Task _worker;
    private Exception? _failure, _stopFailure;

    internal WindowFrameProducer(WindowFrameFanout.Key key, TimeProvider time, CancellationToken lifetime,
        Func<WindowFrameFanout.Key> current, Func<CancellationToken, Task<Buffer.Frame>> capture, Action<Action> withInput,
        CancellationToken video = default, VideoCounters? counters = null, Func<Task>? stopVideo = null)
    {
        Counters = counters;
        _key = key;
        _current = current;
        _fanout = new(key, time);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime, video);
        var token = _stop.Token;
        _worker = Task.Run(async () =>
        {
            using var registration = token.Register(_fanout.Dispose);
            try
            {
                while (true)
                {
                    await _wake.WaitAsync(token).ConfigureAwait(false);
                    if (counters == null)
                    {
                        while (await _fanout.TickAsync(capture, current, token, withInput).ConfigureAwait(false) != 0)
                            token.ThrowIfCancellationRequested();
                        continue;
                    }
                    if (!_fanout.HasReaders) continue;
                    try
                    {
                        while (_fanout.HasReaders)
                        {
                            // The publisher event is the only frame clock.
                            await _fanout.TickAsync(capture, current, token, withInput).ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                        }
                    }
                    finally
                    {
                        if (stopVideo != null)
                        {
                            try { await stopVideo().ConfigureAwait(false); }
                            catch (Exception error)
                            {
                                _stopFailure = error;
                                FailureLog.Write("frame-pipe.video-stop", error, Channel);
                                throw;
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.read-only-frame-pump.window-frame-produc.16331232", handledRoute: true);
            }
            catch (Exception e)
            {
                Volatile.Write(ref _failure, e);
                FailureLog.Write("frame-pipe.capture-source", e, _key.Source.Channel);
            }
            finally { _fanout.Dispose(); }
        });
    }

    internal VideoCounters? Counters { get; }
    internal Task Completion => _worker;
    internal string Channel => _key.Source.Channel;
    internal Exception? CaptureFailure => Volatile.Read(ref _failure);
    internal Buffer.Source Current() => !_worker.IsCompleted && _current() == _key ? _key.Source :
        throw new InvalidOperationException("只读窗口源已失效", CaptureFailure);

    internal Buffer Start(Action<int, bool> copy, string? diagnosticId) =>
        Start((index, reclaim) => { copy(index, reclaim); return true; }, diagnosticId);

    internal Buffer Start(Func<int, bool, bool> copy, string? diagnosticId)
    {
        var floor = Counters == null ? 0 : (long)((Int128)System.Diagnostics.Stopwatch.GetTimestamp() * 10_000_000 /
            System.Diagnostics.Stopwatch.Frequency);
        var reader = _fanout.JoinReader(_current(), copy, diagnosticId, floor);
        _wake.Release();
        return reader;
    }

    internal Task LeaveAsync(Buffer reader) => _fanout.LeaveAsync(reader);

    public async ValueTask DisposeAsync()
    {
        Exception? failure = null;
        void Record(string stage, Exception error)
        {
            failure ??= error;
            FailureLog.Write(stage, error, Channel);
        }

        try { _stop.Cancel(); }
        catch (Exception error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.read-only-frame-pump.dispose-async.c2b83ec0", handledRoute: true);
            Record("frame-pipe.cancel-capture-worker", error);
        }
        try { await _worker.ConfigureAwait(false); }
        catch (Exception error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.read-only-frame-pump.dispose-async.a995a63e", handledRoute: true);
            Record("frame-pipe.join-capture-worker", error);
        }
        try { _stop.Dispose(); }
        catch (Exception error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.read-only-frame-pump.dispose-async.7b82552a", handledRoute: true);
            Record("frame-pipe.dispose-capture-cancellation", error);
        }
        try { _wake.Dispose(); }
        catch (Exception error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.read-only-frame-pump.dispose-async.8d7667a9", handledRoute: true);
            Record("frame-pipe.dispose-capture-wake", error);
        }
        failure ??= _stopFailure;
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
    }
}

// Pipe-local lifetime. No shared capture is cancelled by an individual reader.
internal sealed class ReadOnlyFramePump : IAsyncDisposable
{
    private readonly WindowFrameProducer _source;
    private readonly Func<int, bool, bool> _copy;
    private readonly Action<int> _returned;
    private readonly string _diagnosticId;
    private readonly object _gate = new();
    private readonly TaskCompletionSource _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Buffer> _demand = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Buffer? _buffer;

    internal ReadOnlyFramePump(WindowFrameProducer source, Action<int, bool> copy, Action<int> returned, Func<Task> release,
        string? diagnosticId = null)
        : this(source, (index, reclaim) => { copy(index, reclaim); return true; }, returned, release, diagnosticId) { }

    internal ReadOnlyFramePump(WindowFrameProducer source, Func<int, bool, bool> copy, Action<int> returned,
        Func<Task> release, string? diagnosticId)
    {
        _source = source;
        _copy = copy;
        _returned = returned;
        _diagnosticId = diagnosticId ?? source.Channel;
        Completion = WatchAsync(release);
    }

    private async Task WatchAsync(Func<Task> release)
    {
        try
        {
            await Task.WhenAny(_source.Completion, _stop.Task, _demand.Task).ConfigureAwait(false);
            if (_demand.Task.IsCompletedSuccessfully)
                await Task.WhenAny(_source.Completion, _stop.Task, _demand.Task.Result.Drained).ConfigureAwait(false);
        }
        finally
        {
            Buffer? reader;
            lock (_gate) { _stop.TrySetResult(); reader = _buffer; }
            Exception? drainError = null;
            try { if (reader != null) await _source.LeaveAsync(reader).ConfigureAwait(false); }
            catch (Exception error)
            {
                drainError = error;
                FailureLog.Write("frame-pipe.drain-reader", error, _diagnosticId);
            }
            try { await release().ConfigureAwait(false); }
            catch (Exception error)
            {
                FailureLog.Write("frame-pipe.release-reader", error, _diagnosticId);
                if (drainError is not null) throw new AggregateException(drainError, error);
                throw;
            }
            if (drainError is not null) ExceptionDispatchInfo.Throw(drainError);
        }
    }

    internal bool Continuous => _source.Counters != null;
    internal object? VideoStatus => _source.Counters?.Snapshot();
    internal long Dropped => _buffer?.Dropped ?? 0;
    internal Buffer.Failure? ReaderFailure => Volatile.Read(ref _buffer)?.Reason;
    internal Exception? CaptureFailure => _source.CaptureFailure;
    internal Buffer.Source Source => _source.Current();
    internal Task Completion { get; }

    internal async Task<Buffer.Ticket> BorrowAsync(CancellationToken cancellation)
    {
        try
        {
            Buffer reader;
            lock (_gate)
            {
                cancellation.ThrowIfCancellationRequested();
                if (_stop.Task.IsCompleted) throw new InvalidOperationException("订阅已停止");
                reader = _buffer ??= _source.Start(_copy, _diagnosticId);
                _demand.TrySetResult(reader);
            }
            while (true)
            {
                await reader.WaitAsync(cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                if (reader.Borrow(Source) is { } ticket) return ticket;
                if (reader.Reason != null) throw new InvalidOperationException("窗口帧已失效");
            }
        }
        catch {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.read-only-frame-pump.borrow-async.2f247a5b", handledRoute: true);
            Stop(); throw;
        }
    }

    internal void Return(Buffer.Ticket ticket)
    {
        try
        {
            if (_buffer?.Return(ticket, index => { _returned(index); return Source; }) != true)
                throw new InvalidOperationException("窗口帧归还失败");
        }
        catch {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.read-only-frame-pump.return.750f5047", handledRoute: true);
            Stop(); throw;
        }
    }

    private void Stop()
    {
        lock (_gate) { _stop.TrySetResult(); _buffer?.Close(); }
    }

    public ValueTask DisposeAsync()
    {
        Stop();
        return new ValueTask(Completion);
    }
}
