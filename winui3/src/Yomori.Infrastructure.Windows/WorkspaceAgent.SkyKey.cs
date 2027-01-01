using System.Globalization;
using System.Text.Json;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceAgent
{
    public sealed record KeyOutcome(string Delivery, bool Released);
    public static bool NavigationKey(string? key) => key is "up" or "down" or "left" or "right";

    // No caller-supplied batch. Bind a fresh hardware frame to the already reviewed window.
    public async Task<KeyOutcome> NavigateAsync(string generation, long adapter, SkyInspection target,
        string reference, string key, Func<bool> authorized, CancellationToken stop)
    {
        if (!NavigationKey(key) || adapter == 0 || !SeparateSession || !GpuCurrent(generation) ||
            _server.CaptureEpoch(generation) is not int epoch) return new("rejected", true);
        bool Live() => !stop.IsCancellationRequested && authorized() && GpuCurrent(generation) &&
            _server.CaptureEpoch(generation) == epoch;
        void Check()
        {
            if (!Live()) throw new OperationCanceledException();
        }
        string? source = null;
        UnifiedInputSession? owner = null;
        var progress = new AgentWriteProgress(() => { });
        string delivery = "rejected";
        bool released = true;
        async Task<McpReplyFrame> Capture(McpCallFrame call)
        {
            Check();
            var (reply, _, _) = await _server.CaptureGpuAsync(call, generation, stop, epoch,
                validateReply: call.Op == "gpu_v2_info" ? r => source = r.WindowBinding : null,
                drainObservation: call.Op != "gpu_v2_confirm").ConfigureAwait(false);
            Check();
            if (!reply.Ok || reply.DeliveryUncertain || reply.Error != "") throw new InvalidOperationException();
            return reply;
        }
        try
        {
            Check();
            var before = await InspectForegroundAsync(generation, stop, reference).ConfigureAwait(false);
            if (before.Reference != reference || before.View != target) throw new InvalidOperationException();
            var info = await Capture(new() { Op = "gpu_v2_info", Button = "sky-window-v1", ProcessExe = target.Program,
                Text = reference, Key = adapter.ToString(CultureInfo.InvariantCulture) });
            FrameReplyValidation.CheckProbe(info, adapter, true, 0, 0);
            if (info.Width != target.Width || info.Height != target.Height || source is not { Length: 32 })
                throw new InvalidOperationException();
            using var slot = new DirectFrameSlot(adapter, info.Width, info.Height, _target.Account, "png", null, Channel);
            var frame = await Capture(new() { Op = "gpu_v2_png", Key = source, Text = slot.Target, ProcessExe = target.Program,
                Width = info.Width, Height = info.Height, Button = "sky-frame-v1", X = 1 });
            FrameReplyValidation.CheckCapture(frame, info.Width, info.Height, 0, null, false);
            FrameReplyValidation.CheckAge(frame, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var confirmed = await Capture(new() { Op = "gpu_v2_confirm", Text = slot.Target, Key = frame.Data });
            FrameReplyValidation.CheckConfirmation(confirmed, frame, info.Width, info.Height);
            if (confirmed.WindowBinding is not { Length: 32 } binding || !FrameReplyValidation.ScopeMatches(binding, false) ||
                !FrameReplyValidation.PinnedBinding(binding, false, false)) throw new InvalidOperationException();
            var scene = await _server.WindowInputAsync(generation, new() { Op = "window_input", Text = UnifiedInputSession.Capability,
                WindowInput = new() { Action = "sky_scene", ControlSource = source, Binding = binding, FrameSeq = confirmed.FrameSeq } },
                stop, Live).ConfigureAwait(false);
            if (!scene.Ok || scene.DeliveryUncertain || scene.Data is "monitor-only" or "window-only" or "")
                throw new InvalidOperationException();
            Check();
            owner = new(_server, generation, epoch, "sky", source, stop);
            if (!await owner.OpenAsync().ConfigureAwait(false)) throw new InvalidOperationException();
            bool Writable() => Live() && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - confirmed.CapturedAtMs is >= 0 and < 1500;
            if (!Writable()) throw new InvalidOperationException();
            var result = await owner.ExecuteAsync(JsonSerializer.Serialize(new[] { new { type = "key", keys = new[] { key }, ms = 40 } }),
                1, binding, info.Width, info.Height, info.Width, info.Height, remaining: 1, progress: progress,
                voiceCurrent: Writable).ConfigureAwait(false);
            delivery = result.Report is { Statuses: ["succeeded"], Dispatched: 1, Held: 0, Reason: 0 } && progress.Flushed
                ? "delivered" : progress.Started && owner.ZeroReason == 0 ? "unknown" : "rejected";
        }
        catch (Exception error)
        {
            delivery = progress.Started ? "unknown" : "rejected";
            FailureLog.Write("workspace.navigation", code: error.HResult, localOnly: true);
        }
        finally
        {
            if (owner != null)
            {
                try { released = await owner.EndAsync().ConfigureAwait(false); }
                catch (Exception) { released = false; }
            }
            if (source is { Length: 32 })
            {
                try
                {
                    var close = await _server.CallMcpAsync(generation, new() { Op = "sky_close_v1", Key = source },
                        TimeSpan.FromSeconds(4), CancellationToken.None, () => _server.IsCurrentGeneration(generation)).ConfigureAwait(false);
                    released &= close.Ok && !close.DeliveryUncertain && close.Data == "closed";
                }
                catch (Exception) { released = false; }
            }
        }
        return new(delivery, released);
    }
}
