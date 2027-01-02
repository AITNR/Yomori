using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Security.Principal;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.WebCapture;

[assembly: InternalsVisibleTo("WebTargetFrameChecks")]

namespace Yomori.WebBridge;

// The frame source is inert until Open. Capture the exact desktop review here, after
// approval: a later approval (even of the same title or generation) cannot be substituted.
internal sealed class TargetFrameSource : IWebCaptureFrameSource
{
    private readonly string _server;
    private readonly WebCaptureClock _clock;
    private readonly Func<LanObservationStatus> _status;
    private readonly LanObservationReview? _review;
    private readonly FrameBinding _binding;
    private readonly CancellationTokenSource _lost = new();
    private readonly SemaphoreSlim _demand = new(0, 1);
    private readonly TaskCompletionSource<bool> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private TaskCompletionSource<EncodedVideoFrame?>? _pending;
    private Task<bool>? _run;
    private volatile bool _targetStopping;

    internal static Func<DedicatedWindowCaptureRequest, WebCaptureClock, IWebCaptureFrameSource> Factory(
        string serverDirectory, LanObservationApproval approval) => (target, clock) =>
        new TargetFrameSource(target, clock, serverDirectory, () => approval.Handle(new("observation-status")).Status);

    internal TargetFrameSource(DedicatedWindowCaptureRequest t, WebCaptureClock clock, string server,
        Func<LanObservationStatus> status)
    {
        Target = t;
        _clock = clock;
        _server = server;
        _status = status;
        _binding = new(t.Workspace, t.HostEpoch, t.Channel, new(t.TargetGeneration, t.Title, t.Width, t.Height,
            t.GraphicsInstance, t.Hwnd, t.ProcessId, t.SessionId, t.ProcessCreatedUtcTicks));
        if (status() is { Enabled: true, Phase: LanObservationPhase.Approved, Review: { } review } &&
            review.Workspace == t.Workspace && review.Epoch == t.HostEpoch && review.Channel == t.Channel &&
            review.WindowTitle == t.Title && review.TargetGeneration == t.TargetGeneration &&
            !string.IsNullOrWhiteSpace(review.DeviceName) && Proof(review).Fresh) _review = review;
    }

    public DedicatedWindowCaptureRequest Target { get; }
    public CancellationToken Lost => _lost.Token;
    private static FrameReview Proof(LanObservationReview r) => new(r.ReviewId, r.DeviceId, r.ConnectionId, r.ExpiresAt);
    private bool Current() => !Lost.IsCancellationRequested && Target.IsValid && _review != null &&
        _status() is { Enabled: true, Phase: LanObservationPhase.Approved, Review: { } live } && live == _review;
    private void Stop() => _ = _lost.CancelAsync();

    public Task<bool> OpenAsync(CancellationToken stopped)
    {
        lock (_gate)
        {
            if (_run != null) return Task.FromResult(false);
            if (!stopped.CanBeCanceled || stopped.IsCancellationRequested || !_binding.Valid ||
                !Current() || _clock.Frequency != Stopwatch.Frequency || _clock.OriginTicks <= 0 ||
                _clock.OriginTicks > Stopwatch.GetTimestamp())
            {
                Stop();
                return Task.FromResult(false);
            }
            _run = RunAsync(stopped);
            return _opened.Task;
        }
    }

    private async Task<bool> RunAsync(CancellationToken stopped)
    {
        using var revoked = stopped.UnsafeRegister(static s => ((TargetFrameSource)s!).Stop(), this);
        using var changed = Target.Invalidated.UnsafeRegister(static s => ((TargetFrameSource)s!).Stop(), this);
        NamedPipeClientStream? pipe = null;
        using var io = new CancellationTokenSource();
        // Cancellation stops demand immediately. Keep only the receive path alive long
        // enough to drain an in-flight picture and verify the terminal release receipt.
        using var timeout = Lost.UnsafeRegister(static s => ((CancellationTokenSource)s!).CancelAfter(5000), io);
        Task? writer = null;
        bool sent = false;
        try
        {
            pipe = new NamedPipeClientStream(".", _binding.BridgeName(_server), PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(Lost);
            opening.CancelAfter(TimeSpan.FromSeconds(4));
            await pipe.ConnectAsync(1500, opening.Token).ConfigureAwait(false);
            var image = Path.Combine(_server, "Yomori.Host.exe");
            int pid = WebTaskWire.Verify(pipe, image);
            using var host = Process.GetProcessById(pid);
            _ = host.SafeHandle;
            var open = new FrameOpen(FrameOpen.Protocol, LocalPipe.Build, pid, Environment.ProcessId, _binding, Proof(_review!));
            if (host.HasExited || WebTaskWire.Verify(pipe, image) != pid || !Current() || !open.Review.Fresh) return true;
            sent = true;
            await LocalPipe.WriteAsync(pipe, open, opening.Token).ConfigureAwait(false);
            writer = SendRequestsAsync(pipe, io);
            var metadata = new byte[FrameHeader.Size];
            ulong sequence = 0;
            long ticks = _clock.OriginTicks;
            while (true)
            {
                byte reply = await FrameHeader.ByteAsync(pipe, io.Token).ConfigureAwait(false);
                if (_targetStopping) return reply == FrameHeader.Released;
                if (reply == FrameHeader.Stopping)
                {
                    _targetStopping = true;
                    Stop();
                    continue;
                }
                if (host.HasExited) return false;
                if (reply == FrameHeader.Opened && !_opened.Task.IsCompleted)
                {
                    if (!Current() || !open.Review.Fresh) Stop();
                    _opened.TrySetResult(!Lost.IsCancellationRequested);
                    continue;
                }
                if (reply != FrameHeader.Picture || !_opened.Task.IsCompleted || Volatile.Read(ref _pending) == null)
                    return false;
                await pipe.ReadExactlyAsync(metadata, io.Token).ConfigureAwait(false);
                var header = FrameHeader.Read(metadata);
                if (!header.Valid(_binding.Window, sequence, ticks)) return false;
                sequence = header.Sequence;
                ticks = header.Ticks;
                var bytes = new byte[header.Length];
                await pipe.ReadExactlyAsync(bytes, io.Token).ConfigureAwait(false);
                var frame = new EncodedVideoFrame(header.Generation, sequence, ticks,
                    FrameHeader.Microseconds(ticks, _clock.OriginTicks), header.Frequency,
                    header.Width, header.Height, header.KeyFrame, bytes);
                if (!frame.IsValid) return false;
                if (!Current()) Stop();
                Interlocked.Exchange(ref _pending, null)?.TrySetResult(Lost.IsCancellationRequested ? null : frame);
            }
        }
        catch (Exception) { return !sent; }
        finally
        {
            Stop();
            _opened.TrySetResult(false);
            Interlocked.Exchange(ref _pending, null)?.TrySetResult(null);
            io.Cancel();
            if (writer != null) await writer.ConfigureAwait(false);
            pipe?.Dispose();
        }
    }

    private async Task SendRequestsAsync(Stream pipe, CancellationTokenSource io)
    {
        try
        {
            while (Current())
            {
                // Revoke while idle as well, including while waiting for an SDP answer.
                if (!await _demand.WaitAsync(100, Lost).ConfigureAwait(false)) continue;
                if (!Current()) break;
                await pipe.WriteAsync(new byte[] { FrameHeader.Next }, io.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) { /* A stopped read may still have a release receipt. */ }
        Stop();
        if (_targetStopping || io.IsCancellationRequested) return;
        try { await pipe.WriteAsync(new byte[] { FrameHeader.Stop }, io.Token).ConfigureAwait(false); }
        catch (Exception) { /* The reader will fail closed on EOF or timeout. */ }
    }

    public async ValueTask<EncodedVideoFrame?> ReadLatestAsync(CancellationToken stopped)
    {
        if (!_opened.Task.IsCompletedSuccessfully || !_opened.Task.Result || !Current()) return null;
        using var stop = stopped.UnsafeRegister(static s => ((TargetFrameSource)s!).Stop(), this);
        var pending = new TaskCompletionSource<EncodedVideoFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _pending, pending, null) != null) return null;
        try
        {
            _demand.Release();
            var frame = await pending.Task.WaitAsync(Lost).ConfigureAwait(false);
            return Current() ? frame : null;
        }
        catch (OperationCanceledException) { return null; }
    }

    public Task<bool> ReleaseAsync()
    {
        Stop();
        lock (_gate) return _run ?? Task.FromResult(true);
    }

    public async ValueTask DisposeAsync() => await ReleaseAsync().ConfigureAwait(false);
}
