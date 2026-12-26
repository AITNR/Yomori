using System.Collections.Concurrent;
using Buffer = Yomori.Services.ReadOnlyFrameBuffer;

namespace Yomori.Services;

// One consumer owns the control block and keyed mutexes until StopAsync completes.
// MCP fan-out shares one run. An independent local reader must not restart that run.
internal sealed class WindowVideoRun(AgentSessionServer server, Buffer.Source source, string exe,
    DirectFrameSlot slot, string sid, Func<int> fps, Func<bool> invalid, VideoCounters? counters = null)
{
    private static readonly ConcurrentDictionary<(AgentSessionServer, string, string), byte> Active = new();
    private (AgentSessionServer, string, string) Key => (server, source.Generation, source.Binding);
    internal sealed class SourceBusyException : InvalidOperationException
    {
        internal SourceBusyException() : base("同一窗口已有独立视频源，请先停止原订阅。") { }
    }
    private DirectFrameSlot.BufferedPair? _pair;
    private WindowVideoControlBlock? _control;
    private int _selected = -1;
    private bool _owned, _started;
    private long _seen, _last;

    private void Check()
    {
        if (invalid() || server.VideoEpoch(source.Generation) != source.Epoch)
            throw new InvalidOperationException("窗口视频源已撤销");
    }

    private async Task BeginAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Check();
        if (!Active.TryAdd(Key, 0)) throw new SourceBusyException();
        _owned = true;
        _pair = new DirectFrameSlot.BufferedPair(slot, sid);
        _control = new WindowVideoControlBlock(_pair.Resource(0), sid, source, fps());
        _started = true; // Stop by our unique first slot even if the start acknowledgement is lost.
        await server.StartWindowVideoAsync(source.Generation, source.Epoch, exe, source.Binding,
            _pair.Resource(0), _pair.Resource(1), source.Width, source.Height, token).ConfigureAwait(false);
    }

    private static async Task WaitAsync(WaitHandle signal, CancellationToken token)
    {
        var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = ThreadPool.RegisterWaitForSingleObject(signal, static (state, _) =>
            ((TaskCompletionSource)state!).TrySetResult(), wake, 250, true);
        try { await wake.Task.WaitAsync(token).ConfigureAwait(false); }
        finally { registered.Unregister(null); }
    }

    internal async Task<Buffer.Frame> NextAsync(CancellationToken token)
    {
        if (_control == null) await BeginAsync(token).ConfigureAwait(false);
        var control = _control!;
        control.Check(fps());
        if (control.Published == _seen) await WaitAsync(control.Signal, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        control.Check(fps());
        Check();
        counters?.Observe(control.Published, control.Busy);
        var next = control.TakeLatest(i => _pair!.Consume(i, static () => { }));
        if (next is not { } frame) return Buffer.Frame.Idle(source);
        _selected = frame.Index;
        _seen = control.Consumed;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (frame.Ticks <= _last || frame.Utc <= 0 || frame.Utc > now || now - frame.Utc >= 5000)
            throw new InvalidOperationException("无效的窗口视频源时间");
        _last = frame.Ticks;
        return new Buffer.Frame(source, frame.Ticks, frame.Utc);
    }

    internal void Publish(Action publish)
    {
        int index = _selected;
        _pair!.Consume(index, () =>
        {
            _control!.Check(fps());
            Check();
            publish();
        });
        _control!.Release(index);
        counters?.Received(_last);
        _selected = -1;
    }

    internal async Task StopAsync()
    {
        if (!_owned) return;
        try
        {
            _control?.Stop();
            if (_started) await server.StopWindowVideoAsync(source.Generation, exe, source.Binding,
                _pair!.Resource(0), requireReceipt: counters == null).ConfigureAwait(false);
        }
        finally
        {
            _owned = false;
            try { _control?.Dispose(); }
            finally
            {
                try { _pair?.Dispose(); }
                finally { Active.TryRemove(Key, out _); }
            }
        }
    }
}
