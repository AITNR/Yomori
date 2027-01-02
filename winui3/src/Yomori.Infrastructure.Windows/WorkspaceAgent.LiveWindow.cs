using System.Diagnostics;
using System.Globalization;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceAgent
{
    public sealed record LiveOutcome(string Delivery, bool Released, bool Evidence, int Completed, long ReleaseTicks, long FrameTicks);
    private const string BoundWindow = "sky-bound-window-v1";
    private const string LiveWindow = "sky-live-window-v1";
    private WindowOrigin? _windowOrigin;
    private int _liveWindowBusy;

    // A private, single-pipe identity. Neither the video reader nor the ordinary
    // window selector can name it. Holding it does not authorize input.
    private sealed class WindowOrigin(string generation, int epoch, int videoEpoch, long adapter, SkyInspection target,
        string reference, string binding, string nonce, Func<bool> current, CancellationTokenSource stop)
    {
        internal string Binding => binding;
        internal int VideoEpoch => videoEpoch;
        internal CancellationToken Lifetime { get; } = stop.Token;
        internal bool Matches(string session, int captureEpoch, long luid, SkyInspection view, string choice) =>
            session == generation && captureEpoch == epoch && luid == adapter && view == target && choice == reference;
        internal bool Current()
        {
            if (Lifetime.IsCancellationRequested) return false;
            try { if (current()) return true; }
            catch (Exception error) { FailureLog.Write("workspace.window-check", code: error.HResult, localOnly: true); }
            Stop();
            return false;
        }
        internal void Stop()
        {
            try { stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        internal McpCallFrame Request(bool control) => new()
        {
            Op = control ? "gpu_v2_info" : "sky_live_window_check_v1", Button = control ? BoundWindow : "",
            Key = adapter.ToString(CultureInfo.InvariantCulture), Text = control ? $"{LiveWindow}:{binding}:{nonce}" : $"{LiveWindow}:{binding}",
            ProcessExe = target.Program, Width = target.Width, Height = target.Height
        };
    }

    private void RetireWindow(WindowOrigin origin)
    {
        if (Interlocked.CompareExchange(ref _windowOrigin, null, origin) == origin) origin.Stop();
    }

    private static bool WindowAcknowledged(McpCallFrame call, McpReplyFrame reply) =>
        CleanWindowReply(call, reply) && reply.Data == LiveWindow && reply.WindowBinding == null && reply.FrameSeq == 0 &&
        reply.Width == 0 && reply.Height == 0 && reply.SourceWidth == 0 && reply.SourceHeight == 0 && reply.FrameTimingUs == null;

    private async Task CheckWindowAsync(WindowOrigin origin, string generation, CancellationToken token, Func<bool> authorized)
    {
        bool Valid() => !token.IsCancellationRequested && ReferenceEquals(Volatile.Read(ref _windowOrigin), origin) &&
            origin.Current() && authorized();
        try
        {
            if (!Valid()) throw new OperationCanceledException();
            var call = origin.Request(false);
            var reply = await _server.CallMcpAsync(generation, call, TimeSpan.FromSeconds(3), token, Valid).ConfigureAwait(false);
            if (!WindowAcknowledged(call, reply) || !Valid()) throw new InvalidOperationException();
        }
        catch { RetireWindow(origin); throw; }
    }

    private async Task<WindowOrigin> ReserveWindowAsync(string generation, int epoch, long adapter, SkyInspection target,
        string reference, Func<bool> authorized, int milliseconds, CancellationTokenSource stop, CancellationToken opening,
        Action<string?> reserved)
    {
        bool Current() => !stop.IsCancellationRequested && authorized() && GpuCurrent(generation) &&
            _server.CaptureEpoch(generation) == epoch && Readiness(generation) == "ready";
        if (milliseconds is <= 0 or > 300000 || !WindowActivation.Token(reference) || !Current() ||
            _server.Implementation != "rust" || !Yomori.Models.AgentVersionInfo.IsAtLeast(_server.AgentVersion, "3.2.38"))
            throw new InvalidOperationException();
        var capability = new McpCallFrame { Op = "window_input_capabilities", Text = LiveWindow };
        var reply = await _server.CallMcpAsync(generation, capability, TimeSpan.FromSeconds(3), opening, Current).ConfigureAwait(false);
        if (!WindowAcknowledged(capability, reply) || !Current()) throw new InvalidOperationException();
        var nonce = Guid.NewGuid().ToString("N");
        var call = new McpCallFrame { Op = "gpu_video_info", Button = "observe", Text = reference, ProcessExe = target.Program,
            Key = $"{LiveWindow}:{nonce}:{adapter.ToString(CultureInfo.InvariantCulture)}", Delta = milliseconds };
        var (info, actual, videoEpoch) = await _server.CaptureGpuAsync(call, generation, opening, epoch,
            validateReply: r => reserved(r.WindowBinding), drainObservation: true).ConfigureAwait(false);
        FrameReplyValidation.CheckProbe(info, adapter, true, 0, 0);
        if (actual != generation || !Current() || !CleanWindowReply(call, info) || info.Width != target.Width || info.Height != target.Height ||
            info.WindowBinding is not string binding || !WindowActivation.Token(binding) || binding == reference || binding == nonce)
            throw new InvalidOperationException();
        var origin = new WindowOrigin(generation, epoch, videoEpoch, adapter, target, reference, binding, nonce,
            () => Current() && _server.VideoEpoch(generation) == videoEpoch, stop);
        if (Interlocked.CompareExchange(ref _windowOrigin, origin, null) != null) throw new InvalidOperationException();
        await CheckWindowAsync(origin, generation, opening, authorized).ConfigureAwait(false);
        return origin;
    }

    // Costs includes any synthetic release (zero cost). Requested counts caller rows only.
    public static (int[] Costs, int Requested, bool Pointer)? DescribeLiveBatch(ControlLiveRequest request)
    {
        var batch = LiveWindowBatch.Read(request.Commands, request.Width, request.Height, request.Relative);
        return batch == null ? null : (batch.Costs, batch.Requested, batch.Pointer);
    }

    // Same physical machine as the agent. WGC and Rust report QPC in 100 ns units.
    private static long WindowTicks() => (long)((Int128)Stopwatch.GetTimestamp() * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
    private static bool CleanWindowReply(McpCallFrame call, McpReplyFrame reply) =>
        reply.Ok && !reply.DeliveryUncertain && reply.Id == call.Id && reply.Error == "" && !reply.SkySampled;

    public async Task<LiveOutcome> ControlLiveAsync(string generation, long adapter, SkyInspection target,
        string reference, string commands, int width, int height, bool relative, Func<bool> authorized, CancellationToken stop)
    {
        if (adapter == 0 || string.IsNullOrEmpty(reference) || !WindowActivation.Token(reference) || !SeparateSession ||
            !GpuCurrent(generation) || _server.CaptureEpoch(generation) is not int epoch || stop.IsCancellationRequested ||
            Volatile.Read(ref _windowOrigin) is not { } origin || !origin.Matches(generation, epoch, adapter, target, reference) || !origin.Current() ||
            LiveWindowBatch.Read(commands, width, height, relative) is not { } batch ||
            Interlocked.CompareExchange(ref _liveWindowBusy, 1, 0) != 0) return new("rejected", true, false, 0, 0, 0);
        try
        {
            return await RunWindowAsync(generation, epoch, adapter, target, reference, origin, batch, width, height, authorized, stop).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref _liveWindowBusy, 0); }
    }

    private async Task<LiveOutcome> RunWindowAsync(string generation, int epoch, long adapter, SkyInspection target,
        string reference, WindowOrigin origin, LiveWindowBatch batch, int width, int height, Func<bool> authorized, CancellationToken stop)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop, origin.Lifetime);
        var token = lifetime.Token;
        string? source = null;
        UnifiedInputSession? owner = null;
        var progress = new AgentWriteProgress(() => { });
        string delivery = "rejected";
        bool released = true, settled = false;
        int completed = 0;
        long releaseTicks = 0, frameTicks = 0;
        bool Current() => ReferenceEquals(Volatile.Read(ref _windowOrigin), origin) && origin.Current();
        bool Live()
        {
            try { return !token.IsCancellationRequested && Current() && Readiness(generation) == "ready" && authorized(); }
            catch (Exception) { return false; }
        }
        void Check()
        {
            if (!Live()) throw new OperationCanceledException();
        }
        async Task Inspect()
        {
            Check();
            await CheckWindowAsync(origin, generation, token, Live).ConfigureAwait(false);
            Check();
        }
        async Task<McpReplyFrame> Capture(McpCallFrame call)
        {
            Check();
            var (reply, actual, capturedEpoch) = await _server.CaptureGpuAsync(call, generation, token, epoch,
                validateReply: call.Op == "gpu_v2_info" ? r => source = r.WindowBinding ?? "" : null,
                drainObservation: call.Op != "gpu_v2_confirm").ConfigureAwait(false);
            Check();
            if (actual != generation || capturedEpoch != epoch || !CleanWindowReply(call, reply)) throw new InvalidOperationException();
            return reply;
        }
        async Task<(McpReplyFrame Confirmed, long Ticks)> Confirm(DirectFrameSlot slot, McpReplyFrame? previous)
        {
            var frame = await Capture(new() { Op = "gpu_v2_png", Key = source!, Text = slot.Target, ProcessExe = target.Program,
                Width = target.Width, Height = target.Height, Button = "sky-frame-v1", X = previous == null ? 1 : 2 });
            FrameReplyValidation.CheckCapture(frame, target.Width, target.Height, releaseTicks, null, false);
            FrameReplyValidation.CheckAge(frame, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (frame.FrameSeq > WindowTicks()) throw new InvalidOperationException();
            // Acquire the actual shared input texture and return its keyed mutex before re-use.
            // No read-only video slot, CPU readback, sampled image or synthetic frame is accepted.
            slot.WithInput(Check);
            var confirmed = await Capture(new() { Op = "gpu_v2_confirm", Text = slot.Target, Key = frame.Data });
            FrameReplyValidation.CheckConfirmation(confirmed, frame, target.Width, target.Height);
            if (confirmed.WindowBinding is not string binding || binding == source || binding == reference || binding == origin.Binding || !WindowActivation.Token(binding) ||
                !FrameReplyValidation.SupervisedFrame(previous, confirmed, false, false)) throw new InvalidOperationException();
            return (confirmed, frame.FrameSeq);
        }
        async Task Dispatch()
        {
            await Inspect();
            foreach (var capability in new[] { BoundWindow, UnifiedInputSession.ReceiptCapability })
            {
                var probe = new McpCallFrame { Op = "window_input_capabilities", Text = capability };
                var caps = await _server.CallMcpAsync(generation, probe, TimeSpan.FromSeconds(3), token, Live).ConfigureAwait(false);
                if (!CleanWindowReply(probe, caps) || caps.Data != capability || caps.WindowBinding != null || caps.FrameSeq != 0) return;
            }
            var info = await Capture(origin.Request(true));
            FrameReplyValidation.CheckProbe(info, adapter, true, 0, 0);
            if (info.Width != target.Width || info.Height != target.Height || source == null || !WindowActivation.Token(source) || source == reference || source == origin.Binding) return;
            using var slot = new DirectFrameSlot(adapter, target.Width, target.Height, _target.Account, "buffered-d3d11", null, Channel);
            var (before, startTicks) = await Confirm(slot, null);
            var scene = new McpCallFrame { Op = "window_input", Text = UnifiedInputSession.Capability,
                WindowInput = new() { Action = "sky_scene", ControlSource = source, Binding = before.WindowBinding, FrameSeq = before.FrameSeq } };
            var pointer = await _server.WindowInputAsync(generation, scene, token, Live).ConfigureAwait(false);
            if (!CleanWindowReply(scene, pointer) || !batch.MatchesScene(pointer.Data, target.Width, target.Height)) return;
            bool Writable() => Live() && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - before.CapturedAtMs is >= 0 and < 1500;
            if (!Writable()) return;
            owner = new(_server, generation, epoch, "sky", source, token) { StrictWindowReceipts = true };
            if (!await owner.OpenAsync().ConfigureAwait(false) || !Writable()) return;
            await Inspect();
            if (!Writable()) return;
            long dispatchTicks = WindowTicks();
            var pending = owner.ExecuteAsync(batch.Payload, batch.Costs.Length, before.WindowBinding!, width, height,
                target.Width, target.Height, batch.Relative, batch.Costs.Sum(), progress: progress, voiceCurrent: Writable);
            // A revoked approval must also stop a batch already in flight. Cancellation
            // unwinds the wait so the owner-specific end request can interrupt the worker.
            while (!pending.IsCompleted && await Task.WhenAny(pending, Task.Delay(50, token)).ConfigureAwait(false) != pending)
            {
                if (!Live()) { lifetime.Cancel(); break; }
            }
            var (report, _) = await pending.ConfigureAwait(false);
            if (report == null)
            {
                if (progress.Started && owner.ZeroReason == 0) delivery = "unknown";
                settled = true;
                return;
            }
            int prefix = report.MatchedPrefix(batch.Costs);
            if (!progress.Flushed || prefix < 0 || report.Held != 0 || report.Ticks <= startTicks ||
                report.Ticks < dispatchTicks || report.Ticks > WindowTicks()) throw new InvalidOperationException();
            completed = Math.Min(prefix, batch.Requested);
            releaseTicks = report.Ticks;
            delivery = report.Attempted || prefix == batch.Requested && prefix < batch.Costs.Length ? "unknown" :
                prefix == batch.Costs.Length ? "delivered" : prefix == 0 ? "rejected" : "partial";
            settled = true;
            if (delivery is not ("delivered" or "partial")) return;
            var (_, ticks) = await Confirm(slot, before);
            await Inspect();
            if (owner.Current && ticks > releaseTicks) frameTicks = ticks;
        }
        try { await Dispatch().ConfigureAwait(false); }
        catch (Exception error)
        {
            if (!settled && progress.Started) delivery = "unknown";
            if (error is AgentSessionServer.CaptureUnconfirmedException && source == null) released = false;
            FailureLog.Write("workspace.live-window", code: error.HResult, localOnly: true);
        }
        finally
        {
            if (owner != null)
            {
                try { released = await owner.EndAsync().ConfigureAwait(false); }
                catch (Exception) { released = false; }
            }
            if (source != null)
            {
                try
                {
                    if (!WindowActivation.Token(source) || source == reference || source == origin.Binding) released = false;
                    else
                    {
                        var close = new McpCallFrame { Op = "sky_close_v1", Key = source };
                        var receipt = await _server.CallMcpAsync(generation, close, TimeSpan.FromSeconds(4), CancellationToken.None,
                            () => _server.IsCurrentGeneration(generation)).ConfigureAwait(false);
                        released &= CleanWindowReply(close, receipt) && receipt.Data == "closed";
                    }
                }
                catch (Exception) { released = false; }
            }
        }
        return new(delivery, released, released && frameTicks > releaseTicks && releaseTicks > 0 && Live(),
            completed, releaseTicks, frameTicks);
    }
}
