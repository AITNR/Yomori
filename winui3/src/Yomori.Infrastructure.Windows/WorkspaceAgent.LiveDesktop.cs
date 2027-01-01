using System.Globalization;
using Yomori.Contracts;
using Yomori.Services;
using Buffer = Yomori.Services.ReadOnlyFrameBuffer;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceAgent
{
    private const string DesktopProgram = "Yomori.SessionDesktop";
    private static LiveOutcome DesktopRejected => new("rejected", true, false, 0, 0, 0);

    public sealed partial class VideoPipe
    {
        internal Func<ControlLiveRequest, Func<bool>, CancellationToken, Task<LiveOutcome>>? DesktopControl { private get; init; }

        public Task<LiveOutcome> ControlDesktopAsync(ControlLiveRequest request, Func<bool> authorized, CancellationToken stop) =>
            DesktopControl != null && !Ended && HasReturned(request.Sequence, request.CapturedAtMs)
                ? DesktopControl(request, authorized, stop) : Task.FromResult(DesktopRejected);
    }

    public async Task<SkyInspection> InspectDesktopAsync(string generation, long adapter, CancellationToken stop)
    {
        if (adapter == 0 || !SeparateSession || !GpuCurrent(generation) || _server.CaptureEpoch(generation) is not int epoch)
            throw new InvalidOperationException();
        var probe = new McpCallFrame { Op = "gpu_desktop_snapshot_info" };
        var (reply, actual, observed) = await _server.CaptureGpuAsync(probe, generation, stop, epoch,
            validateReply: r => FrameReplyValidation.CheckDesktopSnapshotProbe(r)).ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();
        if (!CleanWindowReply(probe, reply) || actual != generation || observed != epoch || !GpuCurrent(generation) ||
            _server.CaptureEpoch(generation) != epoch || FrameReplyValidation.CheckDesktopSnapshotProbe(reply) != adapter)
            throw new InvalidOperationException();
        return new(DesktopProgram, reply.Width, reply.Height);
    }

    public async Task<VideoPipe> OpenDesktopVideoAsync(int pid, long started, string generation, long adapter,
        SkyInspection target, Func<bool> authorized, int milliseconds, CancellationToken wait)
    {
        if (milliseconds <= 0 || adapter == 0 || target.Program != DesktopProgram || !SeparateSession ||
            !GpuCurrent(generation) || _server.CaptureEpoch(generation) is not int epoch || !authorized() ||
            CheckVideoReader(pid) != started) throw new InvalidOperationException();
        var host = CheckVideoReader(Environment.ProcessId);
        var sid = DirectGpuControlBlock.TryResolveUserSid(_target.Account, Channel) ?? throw new InvalidOperationException();
        var stop = new CancellationTokenSource(milliseconds);
        var stream = new DesktopStream(this, generation, epoch, stop, authorized);
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, wait);
        ReadOnlyFramePump? pump = null;
        try
        {
            var token = opening.Token;
            var call = new McpCallFrame { Op = "gpu_v2_info", Button = "sky-monitor-v3", ProcessExe = DesktopProgram,
                Key = adapter.ToString(CultureInfo.InvariantCulture) };
            var (info, actual, observed) = await _server.CaptureGpuAsync(call, generation, token, epoch,
                validateReply: r => stream.Binding = r.WindowBinding, drainObservation: true).ConfigureAwait(false);
            stream.Binding = info.WindowBinding;
            FrameReplyValidation.CheckProbe(info, adapter, true, 0, 0);
            if (!stream.Valid() || !CleanWindowReply(call, info) || actual != generation || observed != epoch ||
                !DesktopStream.IsSource(info.WindowBinding) || info.Width != target.Width || info.Height != target.Height)
                throw new InvalidOperationException();
            var source = new Buffer.Source(Channel, generation, epoch, info.WindowBinding!, adapter, target.Width, target.Height);
            var key = new WindowFrameFanout.Key(source, sid, DesktopProgram);
            var slot = stream.Slot = new DirectFrameSlot(adapter, target.Width, target.Height, _target.Account,
                "buffered-d3d11", null, Channel);
            var pair = stream.Pair = slot.CreatePair();
            string first = pair.Resource(0), second = pair.Resource(1);
            var diagnostic = Guid.NewGuid().ToString("N")[..12];
            var producer = stream.Producer = new WindowFrameProducer(key, TimeProvider.System, stop.Token,
                () => stream.Valid() ? key : throw new InvalidOperationException(),
                ct => stream.CaptureAsync(source, ct), stream.Publish, counters: new VideoCounters(() => 30));
            pump = new ReadOnlyFramePump(producer, (index, reclaim) => stream.Valid() && pair.Copy(index, reclaim, true),
                pair.Returned, stream.ReleaseAsync, diagnostic);
            token.ThrowIfCancellationRequested();
            if (!stream.Valid() || CheckVideoReader(pid) != started) throw new InvalidOperationException();
            var pipe = new LocalFramePipe(pid, started, pump, stop.Token, diagnostic) { Origin = source };
            var result = new VideoPipe(pipe, stop, host) { DesktopControl = stream.ControlAsync };
            _ = result.Serve(first, second);
            return result;
        }
        catch
        {
            try { if (pump != null) await pump.DisposeAsync(); else await stream.ReleaseAsync(); }
            catch (Exception error) { throw new VideoReleaseException(error); }
            finally { stop.Dispose(); }
            throw;
        }
    }

    private sealed partial class DesktopStream(WorkspaceAgent agent, string generation, int epoch,
        CancellationTokenSource stop, Func<bool> authorized)
    {
        internal string? Binding;
        internal DirectFrameSlot? Slot;
        internal DirectFrameSlot.BufferedPair? Pair;
        internal WindowFrameProducer? Producer;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly DesktopFrameHistory _history = new();
        private McpReplyFrame? _last;
        private long _ticks, _next;
        private UnifiedInputSession? _owner;
        private readonly DesktopEvidence _proof = new();

        internal void Publish(Action publish) => Slot!.WithInput(() =>
        {
            if (!Valid()) throw new OperationCanceledException();
            _proof.Confirm(_ticks, _last?.WindowBinding);
            publish();
        });
        private int _busy;
        private int _closing;

        internal static bool IsSource(string? binding) => binding is { Length: 42 } &&
            binding.StartsWith("sky3:live:", StringComparison.Ordinal) && WindowActivation.Token(binding[10..]);

        private bool Current() => agent.GpuCurrent(generation) && agent._server.CaptureEpoch(generation) == epoch;
        internal bool Valid() => Volatile.Read(ref _closing) == 0 && !stop.IsCancellationRequested && Current() && authorized();

        private async Task<McpReplyFrame> QueryAsync(McpCallFrame call, CancellationToken token)
        {
            if (!Valid()) throw new OperationCanceledException();
            var (reply, actual, observed) = await agent._server.CaptureGpuAsync(call, generation, token, epoch,
                drainObservation: call.Op == "gpu_v2_png").ConfigureAwait(false);
            if (!Valid() || actual != generation || observed != epoch || !CleanWindowReply(call, reply))
                throw new InvalidOperationException();
            return reply;
        }

        internal async Task<Buffer.Frame> CaptureAsync(Buffer.Source source, CancellationToken token)
        {
            long delay = _next - Environment.TickCount64;
            if (delay > 0) await Task.Delay((int)delay, token).ConfigureAwait(false);
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                _next = Environment.TickCount64 + 34;
                var frame = await QueryAsync(new() { Op = "gpu_v2_png", Key = source.Binding, Text = Slot!.Target,
                    ProcessExe = DesktopProgram, Width = source.Width, Height = source.Height,
                    Button = "sky-frame-v1", X = 2 }, token).ConfigureAwait(false);
                if (frame.Data == "sky_frame_idle_v1") return Buffer.Frame.Idle(source);
                FrameReplyValidation.CheckCapture(frame, source.Width, source.Height, _ticks, null, false);
                FrameReplyValidation.CheckAge(frame, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                if (frame.FrameSeq > WindowTicks()) throw new InvalidOperationException();
                var confirmed = await QueryAsync(new() { Op = "gpu_v2_confirm", Text = Slot.Target, Key = frame.Data }, token)
                    .ConfigureAwait(false);
                FrameReplyValidation.CheckConfirmation(confirmed, frame, source.Width, source.Height);
                if (!FrameReplyValidation.ScopeMatches(confirmed.WindowBinding, true) ||
                    !FrameReplyValidation.SupervisedFrame(_last, confirmed, true, false)) throw new InvalidOperationException();
                _last = confirmed;
                _ticks = frame.FrameSeq;
                var focus = FrameReplyValidation.DesktopBinding(confirmed.WindowBinding) ? confirmed.WindowBinding : null;
                _history.Observe(_ticks, frame.CapturedAtMs, focus);
                // The fanout acquires the keyed input mutex once, copies to the read-only pair and returns it.
                return new(source, _ticks, frame.CapturedAtMs);
            }
            finally { _gate.Release(); }
        }

        internal async Task ReleaseAsync()
        {
            if (Interlocked.Exchange(ref _closing, 1) != 0) return;
            try
            {
                try { stop.Cancel(); }
                finally { if (Producer != null) await Producer.DisposeAsync().ConfigureAwait(false); }
            }
            finally
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    try
                    {
                        if (_owner != null && !await _owner.EndAsync().ConfigureAwait(false))
                            throw new InvalidOperationException();
                    }
                    finally
                    {
                        if (Binding is { } source)
                        {
                            if (!IsSource(source) || !Current()) throw new InvalidOperationException();
                            var close = new McpCallFrame { Op = "sky_close_v1", Key = source };
                            var reply = await agent._server.CallMcpAsync(generation, close, TimeSpan.FromSeconds(4),
                                CancellationToken.None, Current).ConfigureAwait(false);
                            if (!CleanWindowReply(close, reply) || reply.Data != "closed") throw new InvalidOperationException();
                        }
                    }
                }
                finally
                {
                    try { Pair?.Dispose(); }
                    finally
                    {
                        try { Slot?.Dispose(); }
                        finally { _gate.Release(); }
                    }
                }
            }
        }
    }
}
