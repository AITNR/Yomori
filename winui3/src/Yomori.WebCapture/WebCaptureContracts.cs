namespace Yomori.WebCapture;

// Trusted local input to the source factory. It is projected from the approved
// WebObservationWindow and never read from a browser message or serialized into SDP.
// Hwnd is meaningful only inside the target SessionId. The target-session capture adapter
// must validate ownership and lifetime there, rather than reopening it in the controller session.
public sealed record DedicatedWindowCaptureRequest(
    Guid Workspace,
    Guid HostEpoch,
    Guid GraphicsInstance,
    string Channel,
    string Title,
    long Hwnd,
    int ProcessId,
    int SessionId,
    long ProcessCreatedUtcTicks,
    Guid TargetGeneration,
    int Width,
    int Height,
    bool DedicatedWindow,
    CancellationToken Invalidated)
{
    public bool IsValid => WebCaptureValidation.IsValidWindow(this);
}

// The platform source owns this texture. The source factory must create it from its own
// dedicated window capture path and must never pass a texture borrowed from another lease.
public sealed record DedicatedWindowTexture(
    nint NativeTexture,
    Guid Workspace,
    Guid HostEpoch,
    Guid GraphicsInstance,
    string Channel,
    string Title,
    long Hwnd,
    int ProcessId,
    int SessionId,
    long ProcessCreatedUtcTicks,
    Guid TargetGeneration,
    int Width,
    int Height,
    long CaptureTimestampTicks,
    long CaptureTimestampUs,
    long CaptureTimestampFrequency,
    bool DedicatedSource)
{
    public bool IsValidFor(DedicatedWindowCaptureRequest target) => WebCaptureValidation.IsValidTexture(this, target);
}

// RTP is deliberately absent. The WebObservation sender assigns the actual RTP timestamp
// only after the complete Annex-B access unit was accepted by the transport.
public sealed record EncodedVideoFrame(
    Guid TargetGeneration,
    ulong FrameSequence,
    long CaptureTimestampTicks,
    long CaptureTimestampUs,
    long CaptureTimestampFrequency,
    int Width,
    int Height,
    bool KeyFrame,
    ReadOnlyMemory<byte> AnnexB)
{
    public bool IsValid => WebCaptureValidation.IsValidFrame(this);
}

public readonly record struct CaptureTimestamp(long Ticks, long Microseconds, long Frequency);

public sealed class WebCaptureClock
{
    private readonly TimeProvider _provider;

    public WebCaptureClock(TimeProvider? provider = null)
    {
        _provider = provider ?? TimeProvider.System;
        OriginTicks = _provider.GetTimestamp();
    }

    // CaptureTimestampUs is relative to this origin. The origin is local and never sent to the browser.
    public long OriginTicks { get; }
    public long Frequency => _provider.TimestampFrequency;

    public CaptureTimestamp Sample()
    {
        var ticks = _provider.GetTimestamp();
        var delta = checked(ticks - OriginTicks);
        var microseconds = checked((long)((decimal)delta * 1_000_000m / Frequency));
        return new(ticks, microseconds, Frequency);
    }
}

public interface IWebCaptureTextureSource : IAsyncDisposable
{
    CancellationToken Lost { get; }
    Task<bool> OpenAsync(CancellationToken stopped);
    // A source may drop older textures, but it must never build an unbounded queue.
    ValueTask<DedicatedWindowTexture?> ReadLatestAsync(CancellationToken stopped);
    Task<bool> ReleaseAsync();
}

public interface IWebCaptureH264Encoder : IDisposable
{
    EncodedVideoFrame Encode(DedicatedWindowTexture texture, ulong frameSequence, bool keyFrame);
    void RequestKeyFrame();
}

public interface IWebCaptureFrameSource : IAsyncDisposable
{
    DedicatedWindowCaptureRequest Target { get; }
    CancellationToken Lost { get; }
    Task<bool> OpenAsync(CancellationToken stopped);
    ValueTask<EncodedVideoFrame?> ReadLatestAsync(CancellationToken stopped);
    Task<bool> ReleaseAsync();
}

// This class joins a trusted dedicated texture source to an injected H.264 encoder. It has no
// WSS, WebRTC, RTP, browser feedback, or observation lease state.
public sealed class DedicatedWindowH264FrameSource : IWebCaptureFrameSource
{
    private readonly IWebCaptureTextureSource _textures;
    private readonly IWebCaptureH264Encoder _encoder;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private ulong _sequence;
    private bool _keyFrame = true;
    private bool _opened;
    private bool _released;
    private Task<bool>? _releaseTask;

    public DedicatedWindowH264FrameSource(DedicatedWindowCaptureRequest target,
        IWebCaptureTextureSource textures, IWebCaptureH264Encoder encoder)
    {
        if (!WebCaptureValidation.IsValidWindow(target)) throw new ArgumentException("Invalid dedicated window.", nameof(target));
        Target = target;
        _textures = textures ?? throw new ArgumentNullException(nameof(textures));
        _encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
    }

    public DedicatedWindowCaptureRequest Target { get; }
    public CancellationToken Lost => _textures.Lost;

    public async Task<bool> OpenAsync(CancellationToken stopped)
    {
        if (stopped.IsCancellationRequested || !Target.IsValid || Lost.IsCancellationRequested || IsReleased())
            return false;

        using var operationCancellation = CreateOperationCancellation(stopped);
        var releaseAfterOperation = false;
        var entered = false;
        try
        {
            try
            {
                await _operationGate.WaitAsync(operationCancellation.Token).ConfigureAwait(false);
                entered = true;
            }
            catch (OperationCanceledException)
            {
                releaseAfterOperation = true;
                return false;
            }

            lock (_gate)
            {
                if (_released) return false;
                if (_opened) return true;
            }

            if (!IsActive(operationCancellation.Token))
            {
                releaseAfterOperation = true;
                return false;
            }

            try
            {
                var opened = await _textures.OpenAsync(operationCancellation.Token).ConfigureAwait(false);
                if (!opened || !IsActive(operationCancellation.Token))
                {
                    releaseAfterOperation = true;
                    return false;
                }

                _encoder.RequestKeyFrame();
                if (!IsActive(operationCancellation.Token))
                {
                    releaseAfterOperation = true;
                    return false;
                }

                lock (_gate)
                {
                    if (_released)
                    {
                        releaseAfterOperation = true;
                        return false;
                    }

                    _opened = true;
                }

                return true;
            }
            catch
            {
                releaseAfterOperation = true;
                return false;
            }
        }
        finally
        {
            if (releaseAfterOperation) RequestReleaseCancellation();
            if (entered) _operationGate.Release();
            if (releaseAfterOperation) await ReleaseAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask<EncodedVideoFrame?> ReadLatestAsync(CancellationToken stopped)
    {
        if (stopped.IsCancellationRequested || !Target.IsValid || Lost.IsCancellationRequested || !IsOpened())
            return null;

        using var operationCancellation = CreateOperationCancellation(stopped);
        var entered = false;
        try
        {
            try
            {
                await _operationGate.WaitAsync(operationCancellation.Token).ConfigureAwait(false);
                entered = true;
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            if (!IsActive(operationCancellation.Token) || !IsOpened()) return null;

            DedicatedWindowTexture? texture;
            try
            {
                texture = await _textures.ReadLatestAsync(operationCancellation.Token).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }

            if (!IsActive(operationCancellation.Token) || texture is null || !texture.IsValidFor(Target))
                return null;

            ulong sequence;
            bool keyFrame;
            lock (_gate)
            {
                if (_released || !_opened) return null;
                sequence = checked(++_sequence);
                keyFrame = _keyFrame;
            }

            try
            {
                if (keyFrame) _encoder.RequestKeyFrame();
                var frame = _encoder.Encode(texture, sequence, keyFrame);
                if (!IsActive(operationCancellation.Token) || !frame.IsValid ||
                    frame.TargetGeneration != Target.TargetGeneration || frame.FrameSequence != sequence ||
                    frame.Width != Target.Width || frame.Height != Target.Height || (keyFrame && !frame.KeyFrame))
                    return null;
                if (frame.CaptureTimestampTicks != texture.CaptureTimestampTicks ||
                    frame.CaptureTimestampUs != texture.CaptureTimestampUs ||
                    frame.CaptureTimestampFrequency != texture.CaptureTimestampFrequency) return null;

                lock (_gate)
                {
                    if (_released || !_opened || !Target.IsValid || Lost.IsCancellationRequested ||
                        operationCancellation.Token.IsCancellationRequested) return null;
                    _keyFrame = false;
                }

                return frame;
            }
            catch
            {
                return null;
            }
        }
        finally
        {
            if (entered) _operationGate.Release();
        }
    }

    public Task<bool> ReleaseAsync()
    {
        TaskCompletionSource<bool> completion;
        lock (_gate)
        {
            if (_releaseTask is not null) return _releaseTask;
            _released = true;
            completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _releaseTask = completion.Task;
        }

        try { _lifetime.Cancel(); }
        catch { }
        _ = CompleteReleaseAsync(completion);
        return completion.Task;
    }

    private async Task CompleteReleaseAsync(TaskCompletionSource<bool> completion)
    {
        var result = true;
        try
        {
            await _operationGate.WaitAsync().ConfigureAwait(false);
            try
            {
                try { _encoder.Dispose(); }
                catch { result = false; }
                try { result &= await _textures.ReleaseAsync().ConfigureAwait(false); }
                catch { result = false; }
            }
            finally
            {
                _operationGate.Release();
            }
        }
        catch
        {
            result = false;
        }

        completion.TrySetResult(result);
    }

    public async ValueTask DisposeAsync() => await ReleaseAsync().ConfigureAwait(false);

    private CancellationTokenSource CreateOperationCancellation(CancellationToken stopped) =>
        CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, stopped, Lost, Target.Invalidated);

    private bool IsReleased()
    {
        lock (_gate) return _released;
    }

    private bool IsOpened()
    {
        lock (_gate) return _opened && !_released;
    }

    private bool IsActive(CancellationToken operationCancellation) =>
        !operationCancellation.IsCancellationRequested && Target.IsValid &&
        !Lost.IsCancellationRequested && !IsReleased();

    private void RequestReleaseCancellation()
    {
        lock (_gate) _released = true;
        try { _lifetime.Cancel(); }
        catch { }
    }
}
