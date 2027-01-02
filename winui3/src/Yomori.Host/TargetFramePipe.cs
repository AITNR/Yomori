using System.Buffers;
using System.IO.Pipes;
using Yomori.Transport;
using Yomori.WebCapture;

namespace Yomori.Host;

internal static class TargetFramePipe
{
    // This entry point lives only in the selected application's Windows session. The
    // controller is the peer pinned by --select-web-window, not a PID from a request.
    internal static async Task RunAsync(int controllerPid, TargetWindowSelection selection,
        Func<DedicatedWindowCaptureRequest, WebCaptureClock, IWebCaptureFrameSource?> create, CancellationToken stopped)
    {
        var t = selection.Target;
        if (!t.IsValid || !stopped.CanBeCanceled || stopped.IsCancellationRequested) return;
        using var self = new SelectionProcess(Environment.ProcessId);
        using var controller = new SelectionProcess(controllerPid);
        self.VerifySuitePeer(controller, controller.Session, controller.User);
        using var owner = new SelectionProcess(t.ProcessId);
        if (self.Session != t.SessionId || owner.Session != self.Session || owner.User != self.User ||
            owner.Created != t.ProcessCreatedUtcTicks || !owner.Live) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopped, t.Invalidated);
        var ct = lifetime.Token;
        var binding = Bind(t);
        if (!binding.Valid) return;
        using (var pipe = NamedPipeServerStreamAcl.Create(binding.SelectorName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            65536, 4096, SelectionProcess.Access(self.User, controller.User)))
        {
            await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            if (SelectionProcess.PeerPid(pipe, controller.Session) != controllerPid || !controller.Live || !owner.Live) return;
            await ServeAsync(pipe, controllerPid, selection, create, ct).ConfigureAwait(false);
        }
        // The control watch must outlive the terminal byte travelling through the relay.
        // The Bridge closes that watch after consuming the receipt, including on failure.
        try { await Task.Delay(TimeSpan.FromSeconds(6), ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static FrameBinding Bind(DedicatedWindowCaptureRequest t) => new(t.Workspace, t.HostEpoch, t.Channel,
        new(t.TargetGeneration, t.Title, t.Width, t.Height, t.GraphicsInstance, t.Hwnd, t.ProcessId, t.SessionId,
            t.ProcessCreatedUtcTicks));

    // Receives an already authenticated, single-use controller connection. No factory
    // invocation before checking the exact locally selected window and desktop review.
    internal static async Task ServeAsync(Stream pipe, int controllerPid, TargetWindowSelection selection,
        Func<DedicatedWindowCaptureRequest, WebCaptureClock, IWebCaptureFrameSource?> create, CancellationToken stopped)
    {
        var t = selection.Target;
        var binding = Bind(t);
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(stopped, t.Invalidated);
        opening.CancelAfter(TimeSpan.FromSeconds(4));
        var open = await WebTaskWire.ReadAsync<FrameOpen>(pipe, opening.Token).ConfigureAwait(false);
        if (!t.IsValid || !open.Matches(controllerPid, open.BridgePid, binding) || open.BridgePid == Environment.ProcessId)
            return;

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopped, t.Invalidated);
        cancel.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = cancel.Token;
        await using var inputWatch = TargetInputPipe.Listen(selection, open, ct);
        using var demand = new SemaphoreSlim(0, 1);
        int ready = 0;
        async Task ControlAsync()
        {
            try
            {
                while (await FrameHeader.ByteAsync(pipe, ct).ConfigureAwait(false) == FrameHeader.Next &&
                    Interlocked.Exchange(ref ready, 0) == 1) demand.Release();
            }
            catch (Exception) { /* EOF, malformed command or cancellation. */ }
            finally { await cancel.CancelAsync().ConfigureAwait(false); }
        }
        var control = ControlAsync();
        var clock = new WebCaptureClock();
        // The picker treats a cancelled UI check as loss of the whole selection. A normal
        // media stop must suppress its result without tearing down the control watch early.
        async ValueTask<bool> CurrentAsync() => !ct.IsCancellationRequested && t.IsValid &&
            await selection.RecheckAsync(stopped).ConfigureAwait(false) && !ct.IsCancellationRequested && t.IsValid;

        IWebCaptureFrameSource? source = null;
        bool writing = false, constructing = false;
        try
        {
            if (!await CurrentAsync() || !open.Review.Fresh) return;
            constructing = true;
            source = create(t, clock);
            constructing = false;
            if (source == null || source.Target != t || !source.Lost.CanBeCanceled) return;
            using var lost = source.Lost.UnsafeRegister(static state =>
                _ = ((CancellationTokenSource)state!).CancelAsync(), cancel);
            if (source.Lost.IsCancellationRequested || !await CurrentAsync() || !open.Review.Fresh ||
                !await source.OpenAsync(ct).ConfigureAwait(false) || !await CurrentAsync() || !open.Review.Fresh) return;
            Volatile.Write(ref ready, 1);
            await pipe.WriteAsync(new byte[] { FrameHeader.Opened }, ct).ConfigureAwait(false);
            ulong sequence = 0;
            long ticks = clock.OriginTicks;
            while (!ct.IsCancellationRequested)
            {
                await demand.WaitAsync(ct).ConfigureAwait(false);
                if (!await CurrentAsync() || source.Target != t || source.Lost.IsCancellationRequested) return;
                var frame = await source.ReadLatestAsync(ct).ConfigureAwait(false);
                if (frame == null || !frame.IsValid || !await CurrentAsync() || source.Target != t ||
                    source.Lost.IsCancellationRequested) return;
                var header = new FrameHeader(frame.TargetGeneration, frame.FrameSequence, frame.CaptureTimestampTicks,
                    frame.CaptureTimestampFrequency, frame.Width, frame.Height, frame.KeyFrame, frame.AnnexB.Length);
                if (!header.Valid(binding.Window, sequence, ticks) ||
                    frame.CaptureTimestampUs != FrameHeader.Microseconds(header.Ticks, clock.OriginTicks)) return;
                sequence = header.Sequence;
                ticks = header.Ticks;
                // Commit one complete packet. Once submitted, splitting a cancelled write
                // between header and payload would turn a normal Stop into an ambiguous EOF.
                // Bridge drops in-flight pixels on Stop. Loss of the selection still aborts I/O.
                int size = FrameHeader.Size + 1 + header.Length;
                byte[] packet = ArrayPool<byte>.Shared.Rent(size);
                try
                {
                    packet[0] = FrameHeader.Picture;
                    header.Write(packet.AsSpan(1));
                    frame.AnnexB.CopyTo(packet.AsMemory(FrameHeader.Size + 1));
                    using var write = CancellationTokenSource.CreateLinkedTokenSource(stopped, t.Invalidated);
                    write.CancelAfter(TimeSpan.FromSeconds(2));
                    if (ct.IsCancellationRequested || source.Lost.IsCancellationRequested) return;
                    writing = true;
                    Volatile.Write(ref ready, 1);
                    await pipe.WriteAsync(packet.AsMemory(0, size), write.Token).ConfigureAwait(false);
                    inputWatch?.Published(header);
                    writing = false;
                }
                finally { ArrayPool<byte>.Shared.Return(packet, clearArray: true); }
            }
        }
        catch (Exception) { /* Do not log application or media details. */ }
        finally
        {
            await cancel.CancelAsync().ConfigureAwait(false);
            await control.ConfigureAwait(false);
            // Revoke before joining a potentially slow encoder release. Even if it stalls,
            // the Bridge must stop forwarding and put a deadline on the final receipt.
            async Task SignalAsync(byte code)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await pipe.WriteAsync(new[] { code }, limit.Token).ConfigureAwait(false); } catch { }
            }
            // A partial picture cannot safely carry an in-band receipt. EOF means unknown.
            if (!writing) await SignalAsync(FrameHeader.Stopping).ConfigureAwait(false);
            bool released = false;
            try { released = !constructing && (source == null || await source.ReleaseAsync().ConfigureAwait(false)); } catch { }
            if (!writing) await SignalAsync(released ? FrameHeader.Released : FrameHeader.ReleaseFailed).ConfigureAwait(false);
        }
    }
}
