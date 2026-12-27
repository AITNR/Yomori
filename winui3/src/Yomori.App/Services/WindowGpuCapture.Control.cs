namespace Yomori.Services;

internal sealed partial class WindowGpuCapture
{
    private McpReplyFrame? _confirmed;
    internal long FrameSequence => _confirmed?.FrameSeq ?? 0;
    internal string CursorMode { get; private set; } = "unknown";
    internal int ClientWidth => _slot.Layout.Width;
    internal int ClientHeight => _slot.Layout.Height;

    private async Task ConfirmAsync(McpReplyFrame source, string slot, string? lease, long? after, CancellationToken ct)
    {
        var reply = await QueryAsync(Window.Target, new McpCallFrame { Op = "gpu_v2_confirm", Text = slot,
            Key = source.Data, Button = lease ?? "", AfterInputSequence = after }, ct).ConfigureAwait(false);
        FrameReplyValidation.CheckConfirmation(reply, source, ClientWidth, ClientHeight);
        if (reply.FrameSeq <= FrameSequence || _confirmed != null && _confirmed.WindowBinding != reply.WindowBinding)
            throw SkyReceipt.Invalid();
        _confirmed = reply;
        if (lease == null) CursorMode = (await ControlAsync("sky_scene", null, null, ct).ConfigureAwait(false)).Data;
    }

    internal Task<bool> AbortAsync(string origin, string? lease) => Window.Target.Server.AbortSupervisedAsync(
        Window.Target.Generation, Window.Target.Epoch, origin, _binding, lease);

    internal async Task<McpReplyFrame> ControlAsync(string kind, string? lease, ControlAction? action, CancellationToken ct, string? acquireId = null)
    {
        var t = Window.Target;
        t.Verify();
        ct.ThrowIfCancellationRequested();
        if (!Window.Controlled || _confirmed is not { } source || string.IsNullOrEmpty(source.WindowBinding))
            throw SkyReceipt.Invalid();
        FrameReplyValidation.CheckAge(source, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var call = new McpCallFrame { Id = acquireId ?? "", Op = "window_input", WindowInput = new WindowInputFrame { Action = kind,
            ControlSource = _binding, Binding = source.WindowBinding, FrameSeq = source.FrameSeq, LeaseId = lease },
            X = action?.X ?? 0, Y = action?.Y ?? 0, EndX = action?.EndX ?? 0, EndY = action?.EndY ?? 0,
            Delta = action?.Delta ?? 0, HoldMs = action?.Hold ?? 0, Button = action?.Kind ?? "",
            Key = action?.Key ?? "", Text = action?.Mode ?? "" };
        var reply = await t.Server.WindowInputAsync(t.Generation, call, ct, () =>
            !ct.IsCancellationRequested && t.Current && ReferenceEquals(source, _confirmed) &&
            (action == null || (source.FrameSeq == action.Frame && Environment.TickCount64 - action.Received is >= 0 and < 3000)))
            .ConfigureAwait(false);
        if (!reply.Ok || reply.DeliveryUncertain || !t.Current) throw new CodexFailure("代理未确认本步操作，已停止，不会重试。", CodexIssue.Interrupted);
        return reply;
    }
}
