using System.Diagnostics;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("WebObservationCompositionChecks")]

namespace Yomori.WebCapture;

// Runs in the process that owns both the texture and the encoder. The selection host must
// revalidate the approved window and cancel its local token on replacement or loss of the peer.
public static class TargetSessionFrames
{
    public static IWebCaptureFrameSource? TryCreate(DedicatedWindowCaptureRequest target, WebCaptureClock clock,
        Func<DedicatedWindowCaptureRequest, WebCaptureClock, IWebCaptureTextureSource> textures, string? nativeSha256)
    {
        if (!WebCaptureValidation.IsValidWindow(target) || target.SessionId <= 0 || clock == null || textures == null)
            return null;
        using var process = Process.GetCurrentProcess();
        if (process.SessionId != target.SessionId) return null;
        // Pin both inputs through the deferred open. The hash is supplied by the trusted build,
        // never calculated from the installed file or accepted from a browser/pipe request.
        var path = WebCaptureH264Encoder.LibraryPath;
        if (!WebCaptureH264Encoder.IsAvailable(nativeSha256, path)) return null;
        return Create(target, clock, textures, t => new WebCaptureH264Encoder(t, nativeSha256!, path));
    }

    // Both factories run inside the frame source's serialized OpenAsync. On a failed or late
    // open it joins release, including when construction of the encoder itself fails.
    internal static IWebCaptureFrameSource Create(DedicatedWindowCaptureRequest target, WebCaptureClock clock,
        Func<DedicatedWindowCaptureRequest, WebCaptureClock, IWebCaptureTextureSource> textures,
        Func<DedicatedWindowCaptureRequest, IWebCaptureH264Encoder> encoder)
    {
        if (!target.IsValid) throw new ArgumentException("Invalid capture target.", nameof(target));
        var lost = CancellationTokenSource.CreateLinkedTokenSource(target.Invalidated);
        try { return new DedicatedWindowH264FrameSource(target, new Textures(target, clock, textures, lost), new Encoder(target, encoder)); }
        catch { lost.Dispose(); throw; }
    }

    private sealed class Textures(DedicatedWindowCaptureRequest target, WebCaptureClock clock,
        Func<DedicatedWindowCaptureRequest, WebCaptureClock, IWebCaptureTextureSource> create,
        CancellationTokenSource lifetime) : IWebCaptureTextureSource
    {
        private CancellationTokenRegistration _registration;
        private IWebCaptureTextureSource? _source;
        public CancellationToken Lost { get; } = lifetime.Token;

        public async Task<bool> OpenAsync(CancellationToken stopped)
        {
            if (stopped.IsCancellationRequested || !target.IsValid) return false;
            _source = create(target, clock);
            var lost = _source.Lost;
            if (!lost.CanBeCanceled || lost.IsCancellationRequested || !target.IsValid) return false;
            _registration = lost.UnsafeRegister(static state => _ = ((CancellationTokenSource)state!).CancelAsync(), lifetime);
            if (stopped.IsCancellationRequested || Lost.IsCancellationRequested) return false;
            return await _source.OpenAsync(stopped).ConfigureAwait(false) && !stopped.IsCancellationRequested &&
                !Lost.IsCancellationRequested && target.IsValid;
        }

        public ValueTask<DedicatedWindowTexture?> ReadLatestAsync(CancellationToken stopped) =>
            _source!.ReadLatestAsync(stopped);

        public async Task<bool> ReleaseAsync()
        {
            try
            {
                bool confirmed = true;
                try { await lifetime.CancelAsync().ConfigureAwait(false); }
                catch { confirmed = false; }
                return (_source == null || await _source.ReleaseAsync().ConfigureAwait(false)) && confirmed;
            }
            finally
            {
                await _registration.DisposeAsync().ConfigureAwait(false);
                lifetime.Dispose();
            }
        }

        public async ValueTask DisposeAsync() => await ReleaseAsync().ConfigureAwait(false);
    }

    private sealed class Encoder(DedicatedWindowCaptureRequest target,
        Func<DedicatedWindowCaptureRequest, IWebCaptureH264Encoder> create) : IWebCaptureH264Encoder
    {
        private IWebCaptureH264Encoder? _encoder;
        public void RequestKeyFrame()
        {
            target.Invalidated.ThrowIfCancellationRequested();
            (_encoder ??= create(target)).RequestKeyFrame();
        }
        public EncodedVideoFrame Encode(DedicatedWindowTexture texture, ulong sequence, bool keyFrame) =>
            _encoder!.Encode(texture, sequence, keyFrame);
        public void Dispose() => _encoder?.Dispose();
    }
}
