using System.Globalization;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceAgent
{
    public sealed class VideoReleaseException(Exception inner) : Exception("无法核对只读视频释放。", inner);

    public sealed class VideoPipe
    {
        private readonly LocalFramePipe _pipe;
        private readonly CancellationTokenSource _stop;
        private readonly long _serverStarted;
        internal VideoPipe(LocalFramePipe pipe, CancellationTokenSource stop, long serverStarted)
        {
            _pipe = pipe;
            _stop = stop;
            _serverStarted = serverStarted;
        }
        internal async Task Serve(string first, string second)
        {
            try { await _pipe.RunAsync(first, second); await _pipe.Completion; }
            catch (Exception ex) { FailureLog.Write("workspace.video-serve", ex, _pipe.DiagnosticId); }
            finally { _stop.Dispose(); }
        }
        public bool Ended => _pipe.Completion.IsCompleted;
        public Task Completion => _pipe.Completion;
        public void Stop() => _pipe.Stop();
        public SkyLivePipe LocalReader()
        {
            if (Ended || _pipe.Connected || _pipe.Origin is not { } source) throw new InvalidOperationException();
            return new(_pipe.Name, _pipe.Secret, Environment.ProcessId, _serverStarted, source.AdapterLuid,
                source.Width, source.Height, source.Channel, source.Generation);
        }
        public object Status(string stream)
        {
            var source = _pipe.Origin!;
            return new { stream, phase = _pipe.Connected ? "streaming" : "ready", protocol = LocalFramePipe.Protocol,
                pipe = _pipe.Name, secret = _pipe.Connected ? null : _pipe.Secret, serverPid = Environment.ProcessId,
                serverStarted = _serverStarted.ToString(CultureInfo.InvariantCulture), channelId = source.Channel,
                sessionGeneration = source.Generation, width = source.Width, height = source.Height,
                adapterLuid = source.AdapterLuid.ToString(CultureInfo.InvariantCulture), format = "d3d11", forInput = false,
                connected = _pipe.Connected, confirmed = _pipe.Returned, dropped = _pipe.Dropped, video = _pipe.VideoStatus };
        }
    }

    public static long CheckVideoReader(int pid) => LocalFramePipe.VerifyPeer(pid);

    // The reader never names a texture, adapter, account, executable or window binding.
    public async Task<VideoPipe> OpenVideoAsync(int pid, long started, string generation, long adapter,
        SkyInspection target, string reference, Func<bool> authorized, int milliseconds, CancellationToken wait)
    {
        if (milliseconds <= 0 || adapter == 0 || !SeparateSession || !_server.SupportsVideoActivation ||
            !GpuCurrent(generation) || _server.CaptureEpoch(generation) is not int epoch || !authorized() ||
            CheckVideoReader(pid) != started) throw new InvalidOperationException();
        var serverStarted = CheckVideoReader(Environment.ProcessId);
        var sid = DirectGpuControlBlock.TryResolveUserSid(_target.Account, Channel) ?? throw new InvalidOperationException();
        var stop = new CancellationTokenSource(milliseconds);
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, wait);
        string? binding = null;
        DirectFrameSlot? slot = null;
        DirectFrameSlot.BufferedPair? pair = null;
        WindowFrameProducer? producer = null;
        ReadOnlyFramePump? pump = null;
        async Task Release()
        {
            try { if (producer != null) await producer.DisposeAsync(); }
            finally
            {
                try { pair?.Dispose(); }
                finally
                {
                    try { slot?.Dispose(); }
                    finally { if (binding != null) await _server.ReleaseWindowVideoAsync(generation, target.Program, binding, true); }
                }
            }
        }
        try
        {
            var (info, _, videoEpoch) = await _server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_video_info", Button = "observe",
                Text = reference, ProcessExe = target.Program, Key = adapter.ToString(CultureInfo.InvariantCulture) },
                generation, opening.Token, epoch, validateReply: r =>
                {
                    // CaptureGpuAsync may observe cancellation immediately after the agent reserved the source.
                    binding = r.WindowBinding;
                    FrameReplyValidation.CheckProbe(r, adapter, true, 0, 0);
                }, drainObservation: true);
            binding = info.WindowBinding;
            bool Valid() => !stop.IsCancellationRequested && authorized() && GpuCurrent(generation) &&
                _server.CaptureEpoch(generation) == epoch && _server.VideoEpoch(generation) == videoEpoch;
            if (!Valid() || !info.Ok || info.DeliveryUncertain || info.Width != target.Width || info.Height != target.Height ||
                binding is not { Length: 32 }) throw new InvalidOperationException();
            var source = new ReadOnlyFrameBuffer.Source(Channel, generation, videoEpoch, binding, adapter, target.Width, target.Height);
            var key = new WindowFrameFanout.Key(source, sid, target.Program);
            slot = new DirectFrameSlot(adapter, target.Width, target.Height, _target.Account, "publisher-d3d11", null, Channel);
            pair = slot.CreatePair();
            var first = pair.Resource(0);
            var second = pair.Resource(1);
            var counters = new VideoCounters(() => 30);
            var video = new WindowVideoRun(_server, source, target.Program, slot, sid, () => 30, () => !Valid(), counters);
            async Task<ReadOnlyFrameBuffer.Frame> Capture(CancellationToken ct)
            {
                var frame = await video.NextAsync(ct);
                if (!frame.IsIdle)
                {
                    var foreground = await InspectForegroundAsync(generation, ct, reference);
                    if (!Valid() || foreground.View != target || foreground.Reference != reference) throw new InvalidOperationException();
                }
                return frame;
            }
            producer = new WindowFrameProducer(key, TimeProvider.System, stop.Token,
                () => Valid() ? key : throw new InvalidOperationException(), Capture, video.Publish, stop.Token, counters, video.StopAsync);
            var diagnostic = Guid.NewGuid().ToString("N")[..12];
            pump = new ReadOnlyFramePump(producer, (index, reclaim) => Valid() && pair.Copy(index, reclaim, true),
                pair.Returned, Release, diagnostic);
            opening.Token.ThrowIfCancellationRequested();
            if (!Valid() || CheckVideoReader(pid) != started) throw new InvalidOperationException();
            var pipe = new LocalFramePipe(pid, started, pump, stop.Token, diagnostic) { Origin = source };
            var result = new VideoPipe(pipe, stop, serverStarted);
            _ = result.Serve(first, second);
            return result;
        }
        catch
        {
            try { if (pump != null) await pump.DisposeAsync(); else await Release(); }
            catch (Exception error) { throw new VideoReleaseException(error); }
            finally { stop.Dispose(); }
            throw;
        }
    }
}
