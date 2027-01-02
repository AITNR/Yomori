using System.Drawing;
using System.Globalization;
using System.Text.Json;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Backend.Windows;

// Private graphics-worker message. The desktop client cannot supply a stroke or coordinates.
internal sealed record ProbeStroke(long Window, long Issued, int Width, int Height, int X, int Y, SkyStep Step, bool Move)
{
    internal bool Current(int peer) => ManualInput.Focused(Window, peer) && Environment.TickCount64 - Issued is >= 0 and < 500 &&
        Width is > 0 and <= 65535 && Height is > 0 and <= 65535 && X >= 0 && X < Width && Y >= 0 && Y < Height &&
        Enum.IsDefined(Step) && (!Move || Step != SkyStep.Right);
}

public sealed partial class WorkspaceAgent
{
    // Never project this object into a snapshot, log, persisted command or external reply.
    public sealed class LocalSelection
    {
        internal LocalSelection(SkyWindowMetadata item, long listed, int epoch)
        {
            Reference = item.Reference;
            Epoch = epoch;
            Window = new(Guid.NewGuid(), item.Exe, item.Width, item.Height, item.Foreground,
                listed + Math.Min(27000, item.RemainingMs));
        }
        internal string Reference { get; }
        internal int Epoch { get; }
        internal string? Source { get; set; }
        internal long Sequence { get; set; }
        internal SkyReceipt? Receipt { get; set; }
        public SkyLocalWindow Window { get; }
        public bool Verified => Receipt != null;
        public int Events => Receipt?.State.Events ?? 0;
        public bool Pending { get; internal set; }
        public bool Current => Environment.TickCount64 < Window.Expires;
    }

    private async Task<McpReplyFrame> LocalQueryAsync(McpCallFrame call, string generation, int epoch, CancellationToken stop)
    {
        bool Valid() => SeparateSession && GpuCurrent(generation) && _server.CaptureEpoch(generation) == epoch;
        stop.ThrowIfCancellationRequested();
        if (!Valid()) throw SkyReceipt.Invalid();
        var (reply, _, _) = await _server.CaptureGpuAsync(call, generation, stop, epoch,
            drainObservation: call.Op is "gpu_v2_info" or "gpu_v2_png" or "sky_window_check_v1").ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();
        if (!Valid() || !reply.Ok || reply.DeliveryUncertain || !string.IsNullOrEmpty(reply.Error)) throw SkyReceipt.Invalid();
        return reply;
    }

    public async Task<(LocalSelection[] Rows, bool Partial)> LocalWindowsAsync(string generation, CancellationToken stop)
    {
        if (_server.CaptureEpoch(generation) is not int epoch) throw SkyReceipt.Invalid();
        var listed = Environment.TickCount64;
        var reply = await LocalQueryAsync(new() { Op = "fullscreen_inspect" }, generation, epoch, stop);
        using var doc = JsonDocument.Parse(reply.Data);
        var rows = SkyWindowMetadata.Read(reply.Data).Where(row => row.RemainingMs > 0)
            .Select(row => new LocalSelection(row, listed, epoch)).Where(row => row.Current).Take(33).ToArray();
        if (rows.Length > 32 || rows.Select(row => row.Reference).Distinct().Count() != rows.Length) throw SkyReceipt.Invalid();
        return (rows, doc.RootElement.GetProperty("partial").GetBoolean());
    }

    private async Task CheckLocalWindowAsync(LocalSelection selection, string generation, bool foreground, CancellationToken stop)
    {
        var reply = await LocalQueryAsync(new() { Op = "fullscreen_inspect", Key = selection.Reference }, generation, selection.Epoch, stop);
        var actual = SkyWindowMetadata.Read(reply.Data).Single();
        var w = selection.Window;
        if (!selection.Current || actual.Reference != selection.Reference || actual.RemainingMs <= 0 || actual.Exe != w.Program ||
            actual.Width != w.Width || actual.Height != w.Height || foreground && (!actual.Foreground || !w.Foreground))
            throw SkyReceipt.Invalid();
    }

    public async Task<byte[]> LocalPreviewAsync(LocalSelection selection, string generation, long adapter,
        GraphicsTarget target, bool checkProbe, CancellationToken stop)
    {
        var w = selection.Window;
        if (selection.Pending || adapter == 0 || !selection.Current) throw SkyReceipt.Invalid();
        selection.Receipt = null;
        await CheckLocalWindowAsync(selection, generation, false, stop);
        var capability = await LocalQueryAsync(new() { Op = "window_v2_capabilities" }, generation, selection.Epoch, stop);
        if (capability.Data != "window_v2") throw SkyReceipt.Invalid();
        var info = await LocalQueryAsync(new() { Op = "gpu_v2_info", Button = "observe", ProcessExe = w.Program,
            Text = selection.Reference, Key = adapter.ToString(CultureInfo.InvariantCulture) }, generation, selection.Epoch, stop);
        FrameReplyValidation.CheckProbe(info, adapter, true, 0, 0);
        if (info.Width != w.Width || info.Height != w.Height || info.WindowBinding is not { Length: 32 } source)
            throw SkyReceipt.Invalid();
        if (selection.Source != source) selection.Sequence = 0;
        selection.Source = source;
        using var slot = new DirectFrameSlot(adapter, w.Width, w.Height, _target.Account, "png", null, Channel);
        var png = await LocalFrameAsync(selection, generation, slot, stop);
        if (checkProbe && w.Probe && w.Foreground)
        {
            try
            {
                var initial = await LocalReceiptAsync(selection, generation, target, stop);
                if (initial.Complete(0, w.Width / 2, w.Height / 2) && Painted(png, 0)) selection.Receipt = initial;
            }
            catch (Exception error) when (error is not (OperationCanceledException or AgentSessionServer.CaptureUnconfirmedException))
            {
                // Same-name or unpaired programs remain strictly view-only.
                FailureLog.Write("sky.local-unverified", code: error.HResult, localOnly: true);
            }
        }
        await CheckLocalWindowAsync(selection, generation, selection.Verified, stop);
        return png;
    }

    private async Task<byte[]> LocalFrameAsync(LocalSelection selection, string generation, DirectFrameSlot slot, CancellationToken stop)
    {
        var w = selection.Window;
        if (!selection.Current || selection.Source is not { } source) throw SkyReceipt.Invalid();
        var frame = await LocalQueryAsync(new() { Op = "gpu_v2_png", ProcessExe = w.Program, Text = slot.Target,
            Key = source, Width = w.Width, Height = w.Height }, generation, selection.Epoch, stop);
        FrameReplyValidation.CheckCapture(frame, w.Width, w.Height, selection.Sequence, source, false);
        FrameReplyValidation.CheckAge(frame, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        int limit = Math.Clamp((int)(320L * w.Width / w.Height), 1, 320);
        var png = slot.Deliver(frame.FrameSeq, limit);
        FrameReplyValidation.CheckAge(frame, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (!selection.Current || png.Length is 0 or > 491520) throw SkyReceipt.Invalid();
        selection.Sequence = frame.FrameSeq;
        return Convert.FromBase64String(png);
    }

    private async Task<SkyReceipt> LocalReceiptAsync(LocalSelection selection, string generation, GraphicsTarget target,
        CancellationToken stop)
    {
        var w = selection.Window;
        if (!w.Probe || !w.Foreground || !selection.Current || selection.Source is not { } source || selection.Sequence <= 0)
            throw SkyReceipt.Invalid();
        string seq = selection.Sequence.ToString(CultureInfo.InvariantCulture);
        long started = Environment.TickCount64;
        var reply = await LocalQueryAsync(new() { Op = "sky_window_check_v1", Button = "probe", ProcessExe = w.Program,
            Key = source, Text = seq, Width = w.Width, Height = w.Height, X = w.Width / 2, Y = w.Height / 2 },
            generation, selection.Epoch, stop);
        var receipt = SkyReceipt.Parse(reply.Data, seq, started);
        if (receipt.State.Pattern != null || receipt.Width != target.Width || receipt.Height != target.Height ||
            Environment.TickCount64 - started is < 0 or >= 750) throw SkyReceipt.Invalid();
        return receipt;
    }

    private static bool Painted(byte[] png, int step)
    {
        using var stream = new MemoryStream(png);
        using var image = new Bitmap(stream);
        var p = image.GetPixel(image.Width * 29 / 32, image.Height * 5 / 32);
        return Math.Abs(p.R - (32 + 36 * step)) <= 10 && Math.Abs(p.G - 91) <= 10 && Math.Abs(p.B - 196) <= 10;
    }

    // One bounded transition. Host reacquires its gate and rechecks the original viewer before each write.
    public async Task<byte[]> LocalStepAsync(LocalSelection selection, int index, string generation, long adapter,
        GraphicsSession session, Guid lease, long window, int peer, Func<Func<Task<string>>, Task<string>> authorize,
        CancellationToken stop)
    {
        if (index is < 0 or > 4 || selection.Pending || selection.Receipt is not { } previous ||
            previous.State.Step != index || previous.State.Pattern != null || !selection.Current) throw SkyReceipt.Invalid();
        var w = selection.Window;
        using var slot = new DirectFrameSlot(adapter, w.Width, w.Height, _target.Account, "png", null, Channel);
        async Task<(SkyReceipt Receipt, byte[] Png)> Verify(int expected, bool atPoint, CancellationToken token)
        {
            do
            {
                if (selection.Pending) await Task.Delay(65, token);
                await CheckLocalWindowAsync(selection, generation, true, token);
                var png = await LocalFrameAsync(selection, generation, slot, token);
                var r = await LocalReceiptAsync(selection, generation, session.Target, token);
                r.SameTarget(previous);
                if (r.Complete(expected, w.Width / 2, w.Height / 2) && (!atPoint || r.AtPoint) && Painted(png, expected))
                    return (r, png);
            } while (selection.Pending);
            throw SkyReceipt.Invalid();
        }
        var step = (SkyStep)index;
        async Task<(SkyReceipt Receipt, byte[] Png)> Submit(SkyReceipt before, bool move)
        {
            var stroke = new ProbeStroke(window, before.Started, before.Width, before.Height, before.X, before.Y, step, move);
            var delivery = await authorize(() =>
            {
                stop.ThrowIfCancellationRequested();
                if (!selection.Current || !stroke.Current(peer) || InspectionGeneration(session.Target) != generation ||
                    _server.CaptureEpoch(generation) != selection.Epoch) throw SkyReceipt.Invalid();
                var delivered = session.DispatchProbe(lease, peer, stroke);
                selection.Pending = true;
                return delivered;
            });
            if (delivery == "rejected") selection.Pending = false;
            if (delivery != "queued") throw SkyReceipt.Invalid();
            // Even if stopped, collect only the outstanding release evidence. Never resend a stroke.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var after = await Verify(move ? index : index + 1, step != SkyStep.Right, deadline.Token);
            selection.Pending = false;
            return after;
        }
        var before = await Verify(index, false, stop);
        if (step != SkyStep.Right && !before.Receipt.AtPoint) before = await Submit(before.Receipt, true);
        var result = await Submit(before.Receipt, false);
        selection.Receipt = result.Receipt;
        return result.Png;
    }
}
