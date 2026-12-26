using System.Diagnostics;
using System.Globalization;
using Source = Yomori.Services.ReadOnlyFrameBuffer.Source;

namespace Yomori.Services;

// The preview and all images in one consent use the same explicitly selected
// observe-only binding. No MCP listener, client pipe, desktop fallback or input ticket.
internal sealed class SubscriptionVideo : IAsyncDisposable
{
    private readonly Source _source;
    private readonly string _sid;
    private readonly int _fps;
    private readonly CodexObservationGuard _grant;
    private Task? _worker;
    private Sample? _request;
    private long _lastRead;
    private int _failed;
    private readonly Lazy<Task> _release;
    internal CodexWindow Window { get; }
    private CodexTarget Target => Window.Target;
    internal bool Invalid => Volatile.Read(ref _failed) != 0 || !Target.Current ||
        Target.Server.VideoEpoch(Target.Generation) != _source.Epoch;
    internal bool Expired => Environment.TickCount64 - _lastRead >= 30_000;

    private SubscriptionVideo(CodexWindow window, Source source, string sid, int fps, CodexObservationGuard grant)
    {
        Window = window;
        _source = source;
        _sid = sid;
        _fps = fps;
        _grant = grant;
        _release = new Lazy<Task>(CloseAsync);
    }

    internal static async Task<SubscriptionVideo> OpenAsync(CodexWindow window, int fps,
        CodexObservationGuard grant, CancellationToken ct)
    {
        var t = window.Target;
        t.Verify();
        if (fps is < 1 or > 60 || !t.Server.SupportsVideoActivation)
            throw new CodexFailure("请更新通道代理后重连，再开启本地连续观察。", CodexIssue.Target);
        var sid = DirectGpuControlBlock.TryResolveUserSid(t.User, t.Channel)
            ?? throw new CodexFailure("无法核验窗口账户。", CodexIssue.Target);
        if (!await WindowGpuCapture.Limit.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false))
            throw new CodexFailure("显存取帧繁忙。", CodexIssue.Target);
        string? reservation = null;
        bool transferred = false;
        try
        {
            if (window.ReferenceExpired || !WindowActivation.Token(window.Reference))
                throw new CodexFailure("窗口列表已过期，请重新选窗。", CodexIssue.Target);
            var epoch = t.Server.VideoEpoch(t.Generation);
            if (epoch == null) throw new CodexFailure("窗口视频连接已失效。", CodexIssue.Target);
            var call = new McpCallFrame { Op = "gpu_video_info", Button = "observe", ProcessExe = window.Exe,
                Text = window.Reference, Key = t.Luid.ToString(CultureInfo.InvariantCulture) };
            var (info, generation, videoEpoch) = await t.Server.CaptureGpuAsync(call, t.Generation, ct, t.Epoch,
                validateReply: reply => reservation = reply.WindowBinding ?? "", drainObservation: true).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            t.Verify();
            FrameReplyValidation.CheckProbe(info, t.Luid, true, 0, 0);
            if (generation != t.Generation || epoch != videoEpoch || videoEpoch != t.Server.VideoEpoch(generation) ||
                reservation == null || !WindowActivation.Token(reservation) || reservation != info.WindowBinding)
                throw new CodexFailure("窗口绑定已变化，请重新选窗。", CodexIssue.Target);
            var source = new Source(t.Channel, generation, videoEpoch, reservation, t.Luid, info.Width, info.Height);
            var video = new SubscriptionVideo(window, source, sid, fps, grant);
            transferred = true;
            return video;
        }
        finally
        {
            if (!transferred)
            {
                try { if (reservation != null) await ReleaseBindingAsync(window, reservation).ConfigureAwait(false); }
                finally { WindowGpuCapture.Limit.Release(); }
            }
        }
    }

    private static async Task ReleaseBindingAsync(CodexWindow window, string binding)
    {
        var t = window.Target;
        try
        {
            if (!WindowActivation.Token(binding)) throw new AgentSessionServer.CaptureUnconfirmedException();
            await t.Server.ReleaseWindowVideoAsync(t.Generation, window.Exe, binding, requireReceipt: true).ConfigureAwait(false);
        }
        catch
        {
            FailureLog.Write("codex.video-release", code: (int)CodexIssue.Cleanup);
            throw new AgentSessionServer.CaptureUnconfirmedException();
        }
    }

    private sealed class Sample
    {
        // Same 100 ns QPC domain as WGC. Publication time is not a capture timestamp.
        internal readonly long Floor = (long)((Int128)Stopwatch.GetTimestamp() * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
        internal readonly TaskCompletionSource<CodexFrame> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Only the coordinator issues requests. No GPU slot remains borrowed while a reply is awaited.
    internal async Task<CodexFrame> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _grant.Token.ThrowIfCancellationRequested();
        if (Invalid) throw new CodexFailure("窗口视频源已失效，请重新预览。", CodexIssue.Target);
        _lastRead = Environment.TickCount64;
        var request = new Sample();
        if (Interlocked.CompareExchange(ref _request, request, null) != null) throw new InvalidOperationException();
        try
        {
            _worker ??= Task.Run(PumpAsync);
            var frame = await request.Ready.Task.WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (Invalid) throw new CodexFailure("窗口视频已停止。", CodexIssue.Target);
            frame.RequireFresh();
            return frame;
        }
        catch (TimeoutException)
        {
            FailureLog.Write("codex.video-no-frame", code: (int)CodexIssue.Timeout);
            throw new CodexFailure("未等到请求之后的新画面，已停止。请确认窗口仍在刷新后重新预览。", CodexIssue.Timeout);
        }
        finally { Interlocked.CompareExchange(ref _request, null, request); }
    }

    private async Task PumpAsync()
    {
        var token = _grant.Token;
        DirectFrameSlot? slot = null;
        WindowVideoRun? run = null;
        try
        {
            slot = new DirectFrameSlot(_source.AdapterLuid, _source.Width, _source.Height, Target.User,
                "publisher-png", null, _source.Channel);
            run = new WindowVideoRun(Target.Server, _source, Window.Exe, slot, _sid, () => _fps,
                () => Invalid || token.IsCancellationRequested);
            while (!token.IsCancellationRequested)
            {
                var frame = await run.NextAsync(token).ConfigureAwait(false);
                if (frame.IsIdle) continue;
                var request = Volatile.Read(ref _request);
                if (request == null || request.Ready.Task.IsCompleted || frame.Sequence <= request.Floor)
                {
                    run.Publish(static () => { });
                    continue;
                }
                run.Publish(slot.StagePublishedImage);
                token.ThrowIfCancellationRequested();
                if (request != Volatile.Read(ref _request)) continue;
                Target.Verify();
                var image = WindowGpuCapture.CheckedImage(slot.Layout, slot.EncodePublishedImage, frame.CapturedAtMs);
                Target.Verify();
                token.ThrowIfCancellationRequested();
                image.RequireFresh();
                if (Invalid) throw new InvalidOperationException();
                request.Ready.TrySetResult(image);
            }
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested)
            {
                FailureLog.Write("codex.video-stopped", code: (int)CodexIssue.Target, level: FailureLog.Level.Warning);
                Volatile.Write(ref _failed, 1);
                var reason = error is WindowVideoRun.SourceBusyException ? "此窗口正在由其他读者连续采集，请先停止原订阅。" :
                    "窗口视频源失效或无法取得有效新帧，已停止。请检查窗口和代理后重新预览。";
                Volatile.Read(ref _request)?.Ready.TrySetException(new CodexFailure(reason, CodexIssue.Target));
                _grant.Revoke();
            }
        }
        finally
        {
            try { if (run != null) await run.StopAsync().ConfigureAwait(false); }
            finally { slot?.Dispose(); }
        }
    }

    public ValueTask DisposeAsync() => new(_release.Value);
    private async Task CloseAsync()
    {
        _grant.Revoke();
        try { if (_worker != null) await _worker.ConfigureAwait(false); }
        finally
        {
            try { await ReleaseBindingAsync(Window, _source.Binding).ConfigureAwait(false); }
            finally { WindowGpuCapture.Limit.Release(); }
        }
    }
}
