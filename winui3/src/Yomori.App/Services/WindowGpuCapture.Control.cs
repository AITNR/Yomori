namespace Yomori.Services;

internal sealed partial class WindowGpuCapture
{
    private McpReplyFrame? _confirmed;
    internal long FrameSequence => _confirmed?.FrameSeq ?? 0;
    internal bool ForegroundChanged { get; private set; }
    internal string CursorMode { get; private set; } = "unknown";
    // Local sessions share the WGC/QPC time base. A scene reply alone only
    // describes the pointer AFTER capture; also require a preceding observation.
    private long _relativeObserved;
    internal bool RelativeBracketed { get; private set; }
    internal SkyPointer? Pointer { get; private set; }
    internal int ClientWidth => _slot.Layout.Width;
    internal int ClientHeight => _slot.Layout.Height;

    internal async Task VerifyIdleAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (!Window.Controlled || Expired || _last <= 0) throw SkyReceipt.Invalid();
        long began = Environment.TickCount64;
        McpReplyFrame reply;
        try
        {
            reply = await QueryAsync(Window.Target, new McpCallFrame { Op = "sky_idle_v1", Key = _binding, Button = SkyFramePolicy.Capability,
                ProcessExe = Window.Exe }, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex is not AgentSessionServer.CaptureUnconfirmedException)
        {
            FailureLog.Write("sky.idle-target", code: ex.HResult, localOnly: true, level: FailureLog.Level.Warning);
            throw SkyFramePolicy.Failure(CodexIssue.BeforeSignal);
        }
        if (reply.Data != "idle" || reply.WindowBinding != null || reply.FrameSeq != 0)
            throw SkyFramePolicy.Failure(CodexIssue.BeforeSignal);
        // Retain the previous binding for comparison only. Only ConfirmAsync grants a frame.
        CursorMode = "unknown";
        _lastReadStarted = began;
    }

    private async Task ConfirmAsync(McpReplyFrame source, string slot, string? lease, long? after, CancellationToken ct)
    {
        var call = new McpCallFrame { Op = "gpu_v2_confirm", Text = slot,
            Key = source.Data, Button = source.SkySampled ? SkyFramePolicy.Sample : lease ?? "", AfterInputSequence = after };
        McpReplyFrame reply;
        try
        {
            reply = await QueryAsync(Window.Target, call, ct).ConfigureAwait(false);
            FrameReplyValidation.CheckConfirmation(reply, source, ClientWidth, ClientHeight);
            if (!FrameReplyValidation.ScopeMatches(reply.WindowBinding, DesktopControl)) throw SkyReceipt.Invalid();
            ForegroundChanged = _confirmed != null && _confirmed.WindowBinding != reply.WindowBinding;
            if (!FrameReplyValidation.SupervisedFrame(_confirmed, reply, Window.Monitor, lease != null)) throw SkyReceipt.Invalid();
        }
        catch (Exception error) when (error is not (OperationCanceledException or AgentSessionServer.CaptureUnconfirmedException))
        {
            FailureLog.Write("sky.frame-confirm", correlation: call.Id, code: (int)CodexIssue.CaptureCopy, localOnly: true, level: FailureLog.Level.Warning);
            throw SkyFramePolicy.Failure(CodexIssue.CaptureCopy);
        }
        var preceding = _relativeObserved;
        _relativeObserved = 0;
        RelativeBracketed = false;
        _confirmed = reply;
        Pointer = null;
        if (lease == null)
        {
            CursorMode = "unknown";
            if (reply.WindowBinding == "monitor-only" || FrameReplyValidation.DesktopWaiting(reply.WindowBinding)) return;
            var scene = await SceneAsync(ct).ConfigureAwait(false);
            Pointer = SkyPointer.Read(scene.Data, ClientWidth, ClientHeight);
            CursorMode = Pointer.Mode;
            if (Window.Scope == SkyScope.Window && CursorMode == "relative" && !source.SkySampled)
            {
                var now = (long)((Int128)System.Diagnostics.Stopwatch.GetTimestamp() * TimeSpan.TicksPerSecond /
                    System.Diagnostics.Stopwatch.Frequency);
                RelativeBracketed = !ForegroundChanged && SkyCamera.Bracketed(preceding, source.FrameSeq, now);
                _relativeObserved = now;
            }
        }
    }

    private async Task<McpReplyFrame> SceneAsync(CancellationToken ct)
    {
        var t = Window.Target;
        t.Verify();
        ct.ThrowIfCancellationRequested();
        if (!Window.Controlled || _confirmed is not { } source || source.WindowBinding == "monitor-only" || string.IsNullOrEmpty(source.WindowBinding))
            throw SkyReceipt.Invalid();
        FrameReplyValidation.CheckAge(source, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var call = new McpCallFrame { Op = "window_input", Text = UnifiedInputSession.Capability,
            WindowInput = new WindowInputFrame { Action = "sky_scene", ControlSource = _binding,
                Binding = source.WindowBinding, FrameSeq = source.FrameSeq } };
        var reply = await t.Server.WindowInputAsync(t.Generation, call, ct, () =>
            !ct.IsCancellationRequested && t.Current && ReferenceEquals(source, _confirmed)).ConfigureAwait(false);
        if (!reply.Ok || reply.DeliveryUncertain || !t.Current) throw new CodexFailure("代理未确认本步操作，已停止，不会重试。", CodexIssue.Interrupted);
        return reply;
    }
}
