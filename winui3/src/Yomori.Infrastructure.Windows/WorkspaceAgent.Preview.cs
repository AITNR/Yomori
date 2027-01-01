using System.Globalization;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceAgent
{
    // Only the approved window, never the monitor. Keep the reference and texture name inside the host.
    public async Task<string> PreviewForegroundAsync(string generation, long adapter, SkyInspection target,
        string reference, CancellationToken stop)
    {
        if (adapter == 0 || !SeparateSession || !GpuCurrent(generation) || _server.CaptureEpoch(generation) is not int epoch)
            throw new InvalidOperationException("无法确认代理或显卡。");
        async Task<McpReplyFrame> Query(McpCallFrame call)
        {
            stop.ThrowIfCancellationRequested();
            var (reply, _, _) = await _server.CaptureGpuAsync(call, generation, stop, epoch, drainObservation: true).ConfigureAwait(false);
            if (!reply.Ok || reply.DeliveryUncertain || !GpuCurrent(generation) || _server.CaptureEpoch(generation) != epoch)
                throw new InvalidOperationException("窗口取帧已失效。");
            return reply;
        }
        var info = await Query(new() { Op = "gpu_v2_info", Button = "observe", ProcessExe = target.Program,
            Text = reference, Key = adapter.ToString(CultureInfo.InvariantCulture) });
        FrameReplyValidation.CheckProbe(info, adapter, true, 0, 0);
        if (info.Width != target.Width || info.Height != target.Height || info.WindowBinding is not { Length: 32 } binding)
            throw new InvalidOperationException("窗口尺寸或身份已改变。");
        using var slot = new DirectFrameSlot(adapter, target.Width, target.Height, _target.Account, "png", null, Channel);
        var frame = await Query(new() { Op = "gpu_v2_png", ProcessExe = target.Program, Key = binding,
            Text = slot.Target, Width = target.Width, Height = target.Height });
        FrameReplyValidation.CheckCapture(frame, target.Width, target.Height, 0, binding, false);
        FrameReplyValidation.CheckAge(frame, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        int limit = Math.Clamp((int)(320L * target.Width / target.Height), 1, 320);
        var png = slot.Deliver(frame.FrameSeq, limit);
        var current = await InspectForegroundAsync(generation, stop, reference).ConfigureAwait(false);
        FrameReplyValidation.CheckAge(frame, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (current.View != target || current.Reference != reference || _server.CaptureEpoch(generation) != epoch ||
            png.Length is 0 or > 491520) throw new InvalidOperationException("窗口预览已失效。");
        return png;
    }
}
