namespace Yomori.Services;

internal sealed partial class WindowGpuCapture
{
    private McpReplyFrame? _confirmed;
    internal long FrameSequence => _confirmed?.FrameSeq ?? 0;
    internal bool ForegroundChanged { get; private set; }
    internal string CursorMode { get; private set; } = "unknown";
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
            reply = await QueryAsync(Window.Target, new McpCallFrame { Op = "sky_idle_v1", Key = _binding,
                ProcessExe = Window.Exe }, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex is not AgentSessionServer.CaptureUnconfirmedException)
        {
            FailureLog.Write("sky.idle-target", code: ex.HResult, localOnly: true, level: FailureLog.Level.Warning);
            throw new CodexFailure("目标已变化或代理不支持待命，请确认前台窗口并更新、重连配套代理。", CodexIssue.Target);
        }
        if (reply.Data != "idle" || reply.WindowBinding != null || reply.FrameSeq != 0)
            throw new CodexFailure("无法保持原窗口，请更新配套代理并重新选择目标。", CodexIssue.Target);
        _confirmed = null;
        CursorMode = "unknown";
        _lastReadStarted = began;
    }

    private async Task ConfirmAsync(McpReplyFrame source, string slot, string? lease, long? after, CancellationToken ct)
    {
        var reply = await QueryAsync(Window.Target, new McpCallFrame { Op = "gpu_v2_confirm", Text = slot,
            Key = source.Data, Button = lease ?? "", AfterInputSequence = after }, ct).ConfigureAwait(false);
        FrameReplyValidation.CheckConfirmation(reply, source, ClientWidth, ClientHeight);
        ForegroundChanged = _confirmed != null && _confirmed.WindowBinding != reply.WindowBinding;
        if (!FrameReplyValidation.SupervisedFrame(_confirmed, reply, Window.Monitor, lease != null)) throw SkyReceipt.Invalid();
        _confirmed = reply;
        Pointer = null;
        if (lease == null)
        {
            CursorMode = "unknown";
            if (reply.WindowBinding == "monitor-only") return;
            var scene = await ControlAsync("sky_scene", null, null, ct).ConfigureAwait(false);
            Pointer = SkyPointer.Read(scene.Data, ClientWidth, ClientHeight);
            CursorMode = Pointer.Mode;
        }
    }

    internal Task<bool> AbortAsync(string origin, string? lease) => Window.Target.Server.AbortSupervisedAsync(
        Window.Target.Generation, Window.Target.Epoch, origin, _binding, lease);

    internal async Task<McpReplyFrame> ControlAsync(string kind, string? lease, ControlAction? action, CancellationToken ct, string? acquireId = null)
    {
        var t = Window.Target;
        t.Verify();
        ct.ThrowIfCancellationRequested();
        if (!Window.Controlled || _confirmed is not { } source || source.WindowBinding == "monitor-only" || string.IsNullOrEmpty(source.WindowBinding))
            throw SkyReceipt.Invalid();
        FrameReplyValidation.CheckAge(source, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var call = new McpCallFrame { Id = kind == "acquire" ? acquireId ?? "" : "", Op = "window_input", WindowInput = new WindowInputFrame { Action = kind,
            ControlSource = _binding, Binding = source.WindowBinding, FrameSeq = source.FrameSeq, LeaseId = lease,
            SkyGesture = action?.Gesture is { } g ? new SkyGestureFrame { Button = g.Button, Count = g.Count, Shift = g.Shift,
                WheelX = g.WheelX, Cursor = g.Cursor, Path = g.Path } : null },
            X = action?.X ?? 0, Y = action?.Y ?? 0, EndX = action?.EndX ?? 0, EndY = action?.EndY ?? 0,
            Delta = action?.Delta ?? 0, HoldMs = action?.Hold ?? 0, Button = action?.Kind ?? "",
            Key = kind == "sky_drop_empty" ? acquireId ?? "" : action?.Key ?? "", Text = kind == "sky_scene" ? "sky_control_v3" : action?.Mode ?? "" };
        var reply = await t.Server.WindowInputAsync(t.Generation, call, ct, () =>
            !ct.IsCancellationRequested && t.Current && ReferenceEquals(source, _confirmed) &&
            (action == null || (source.FrameSeq == action.Frame && Environment.TickCount64 - action.Received is >= 0 and < 3000)))
            .ConfigureAwait(false);
        if (!reply.Ok || reply.DeliveryUncertain || !t.Current) throw new CodexFailure("代理未确认本步操作，已停止，不会重试。", CodexIssue.Interrupted);
        return reply;
    }
}
