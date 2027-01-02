using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Windows.Graphics.Capture;
using Yomori.WebCapture;

sealed partial class Checks
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);

    public async Task RealWindowAsync(string? hash, string? decoder)
    {
        using var process = Process.GetCurrentProcess();
        if (!Environment.UserInteractive || process.SessionId <= 0 || !GraphicsCaptureSession.IsSupported())
            throw new PlatformNotSupportedException("Interactive Windows Graphics Capture unavailable.");
        if (hash != null && (!WebCaptureH264Encoder.IsAvailable(hash) || !Path.IsPathFullyQualified(decoder!) || !File.Exists(decoder)))
            throw new ArgumentException("Expected a verified adjacent YomoriSkydive.dll and an absolute decoder path.");

        using var window = new HarmlessCaptureWindow();
        using var invalidated = new CancellationTokenSource();
        var size = HarmlessCaptureWindow.InitialSize;
        window.Draw(size, 1);
        var target = new DedicatedWindowCaptureRequest(_workspace, _epoch, Guid.NewGuid(), "channel-a",
            window.Title, window.Hwnd.ToInt64(), Environment.ProcessId, process.SessionId,
            process.StartTime.ToUniversalTime().Ticks, _generation, size.Width, size.Height, true, invalidated.Token);
        var clock = new WebCaptureClock();
        foreach (var mismatch in new[]
        {
            target with { Title = target.Title + "?" },
            target with { ProcessCreatedUtcTicks = target.ProcessCreatedUtcTicks - 1 },
            target with { Width = target.Width + 2 }
        })
        {
            await using var refused = new DedicatedWindowD3D11TextureSource(mismatch, clock);
            Check(!await refused.OpenAsync(CancellationToken.None) && await refused.ReleaseAsync(),
                "mismatched title, process lifetime or size must not start capture");
        }
        if (hash != null)
        {
            await CheckStalledReaderAsync(window, target, clock, hash, decoder!);
            await CheckStreamAsync(window, target, clock, hash, decoder!, 1);
            size = HarmlessCaptureWindow.Resized;
            var resized = target with { Width = size.Width, Height = size.Height, TargetGeneration = Guid.NewGuid() };
            await CheckStreamAsync(window, resized, clock, hash, decoder!, 5);
            return;
        }

        await using var source = new DedicatedWindowD3D11TextureSource(target, clock);
        using var timeout = new CancellationTokenSource(Deadline);
        Check(await source.OpenAsync(timeout.Token), "open pattern window");
        var texture = await source.ReadLatestAsync(timeout.Token);
        Check(texture != null && texture.IsValidFor(target), $"window texture lost={source.Lost.IsCancellationRequested}");
        InspectTexture(texture!, target);
        var waiting = source.ReadLatestAsync(timeout.Token).AsTask();
        var release = source.ReleaseAsync();
        Check(await waiting.WaitAsync(Deadline) is null && await release.WaitAsync(Deadline),
            "release interrupts a read waiting on the static window");
        Console.WriteLine("REAL_WINDOW private texture PASS");
    }

    private async Task CheckStalledReaderAsync(HarmlessCaptureWindow window, DedicatedWindowCaptureRequest target,
        WebCaptureClock clock, string hash, string decoder)
    {
        using var timeout = new CancellationTokenSource(Deadline);
        using var revoked = new CancellationTokenSource();
        target = target with { Invalidated = revoked.Token, TargetGeneration = Guid.NewGuid() };
        await using var source = new DedicatedWindowD3D11TextureSource(target, clock);
        var size = new Size(target.Width, target.Height);
        window.Draw(size, 1);
        Check(await source.OpenAsync(timeout.Token), "open stalled reader");
        var held = await source.ReadLatestAsync(timeout.Token) ?? throw new InvalidOperationException("Missing held frame.");
        // Keep the encoder's borrowed input unconsumed while more patterns than the pool
        // can hold arrive. Encode it only after the producer has seen the final draw.
        foreach (var pattern in new[] { 9, 10, 11, 12 })
        {
            window.Draw(size, pattern);
            await Task.Delay(75, timeout.Token);
        }
        var before = clock.Sample();
        window.Draw(size, 2);
        await Task.Delay(80, timeout.Token);
        var after = clock.Sample();
        var packets = new List<EncodedVideoFrame>();
        using (var encoder = new WebCaptureH264Encoder(target, hash))
        {
            packets.Add(encoder.Encode(held, 1, true));
            var latest = await source.ReadLatestAsync(timeout.Token) ?? throw new InvalidOperationException("Missing resumed frame.");
            Check(latest.CaptureTimestampTicks >= before.Ticks && latest.CaptureTimestampTicks <= after.Ticks,
                "first resumed frame has the final draw's WGC time, before the delayed encode");
            packets.Add(encoder.Encode(latest, 2, false));
        }
        window.Draw(size, 3);
        await Task.Delay(80, timeout.Token);
        revoked.Cancel();
        Check(await source.ReadLatestAsync(CancellationToken.None) is null, "revocation rejects pending frames");
        var release = source.ReleaseAsync();
        Check(ReferenceEquals(release, source.ReleaseAsync()) && await release.WaitAsync(Deadline), "stalled reader released once");
        await DecodeAsync(decoder, size, packets, 1);
        Console.WriteLine("REAL_WINDOW held=1 skipped=9..12 resumed=2 original WGC time PASS");
    }

    private async Task CheckStreamAsync(HarmlessCaptureWindow window, DedicatedWindowCaptureRequest target,
        WebCaptureClock clock, string hash, string decoder, int start)
    {
        var size = new Size(target.Width, target.Height);
        window.Draw(size, start);
        var textures = new ObservedTextures(new DedicatedWindowD3D11TextureSource(target, clock),
            texture => InspectTexture(texture, target));
        await using var frames = TargetSessionFrames.TryCreate(target, clock, (_, _) => textures, hash)
            ?? throw new InvalidOperationException("Target session preflight failed.");
        using var timeout = new CancellationTokenSource(Deadline);
        var before = clock.Sample();
        Check(await frames.OpenAsync(timeout.Token), "real target session opened");
        Check(GetModuleHandleW("YomoriSkydive.dll") != 0, "native encoder is loaded for the stream");
        var packets = new List<EncodedVideoFrame>();
        long lastUs = -1;
        for (int i = 0; i < 4; i++)
        {
            if (i > 0)
            {
                before = clock.Sample();
                window.Draw(size, start + i);
                await Task.Delay(80, timeout.Token);
            }
            var frame = await frames.ReadLatestAsync(timeout.Token) ??
                throw new InvalidOperationException($"No encoded frame {i + 1}, lost={frames.Lost.IsCancellationRequested}.");
            Check(frame.IsValid && frame.TargetGeneration == target.TargetGeneration && frame.FrameSequence == (ulong)i + 1 &&
                frame.Width == size.Width && frame.Height == size.Height && (i != 0 || frame.KeyFrame), "stream sequence and initial IDR");
            Check(textures.Last == new CaptureTimestamp(frame.CaptureTimestampTicks, frame.CaptureTimestampUs,
                frame.CaptureTimestampFrequency), "original WGC timestamp survives encoding");
            Check(frame.CaptureTimestampFrequency == clock.Frequency && frame.CaptureTimestampTicks <= clock.Sample().Ticks &&
                frame.CaptureTimestampTicks >= before.Ticks &&
                (Int128)(frame.CaptureTimestampTicks - clock.OriginTicks) * 1_000_000 / clock.Frequency == frame.CaptureTimestampUs &&
                DedicatedWindowD3D11TextureSource.IsFrameTimestampAllowed(lastUs, frame.CaptureTimestampUs), "live QPC and 30 Hz limit");
            lastUs = frame.CaptureTimestampUs;
            packets.Add(frame);
            Console.WriteLine($"WGC {size.Width}x{size.Height} seq={frame.FrameSequence} idr={frame.KeyFrame} us={lastUs} bytes={frame.AnnexB.Length}");
        }

        if (start == 1)
        {
            window.Draw(HarmlessCaptureWindow.Resized, 5);
            Check(await frames.ReadLatestAsync(timeout.Token) == null && textures.Lost.IsCancellationRequested,
                "resize invalidates old generation before another packet");
        }
        else
        {
            window.Dispose();
            await WaitForLossAsync(textures.Lost, timeout.Token);
            Check(await frames.ReadLatestAsync(timeout.Token) == null, "closed window cannot publish");
        }
        await WaitForLossAsync(frames.Lost, timeout.Token);
        var release = frames.ReleaseAsync();
        Check(ReferenceEquals(release, frames.ReleaseAsync()) && await release.WaitAsync(Deadline) &&
            textures.ReleaseCalls == 1, "one texture release for repeated stream release");
        Check(!await frames.OpenAsync(timeout.Token) && !await textures.OpenAsync(timeout.Token) &&
            await frames.ReadLatestAsync(timeout.Token) == null && GetModuleHandleW("YomoriSkydive.dll") == 0,
            "released source cannot reopen and native module is unloaded");
        await DecodeAsync(decoder, size, packets, start);
        Console.WriteLine($"REAL_WINDOW decoded {size.Width}x{size.Height} patterns={start}..{start + 3} " +
            $"lost={(start == 1 ? "resize" : "close")} released=true");
    }

    private static async Task WaitForLossAsync(CancellationToken lost, CancellationToken timeout)
    {
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lost.Register(() => observed.TrySetResult());
        await observed.Task.WaitAsync(timeout);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);

    private void InspectTexture(DedicatedWindowTexture texture, DedicatedWindowCaptureRequest target)
    {
        Check(texture.IsValidFor(target), "texture identifies this generation");
        Marshal.AddRef(texture.NativeTexture);
        using var copy = new ID3D11Texture2D(texture.NativeTexture);
        Check(DedicatedWindowD3D11TextureSource.IsAcceptableTextureDescription(copy.Description, target.Width, target.Height),
            "private single-sample GPU texture, no shared handles or CPU access");
        var shared = copy.Description;
        shared.MiscFlags = ResourceOptionFlags.Shared | ResourceOptionFlags.SharedNTHandle;
        shared.BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget;
        Check(!DedicatedWindowD3D11TextureSource.IsAcceptableTextureDescription(shared, target.Width, target.Height),
            "a shared WGC pool surface is never a private encoder input");
    }

    // Observe the real source immediately before the synchronous codec. Never retain
    // the borrowed COM pointer or substitute pixels, timestamps or ownership.
    private sealed class ObservedTextures(DedicatedWindowD3D11TextureSource source, Action<DedicatedWindowTexture> inspect)
        : IWebCaptureTextureSource
    {
        public CancellationToken Lost => source.Lost;
        public CaptureTimestamp Last { get; private set; }
        public int ReleaseCalls { get; private set; }
        public Task<bool> OpenAsync(CancellationToken stopped) => source.OpenAsync(stopped);
        public async ValueTask<DedicatedWindowTexture?> ReadLatestAsync(CancellationToken stopped)
        {
            var texture = await source.ReadLatestAsync(stopped);
            if (texture != null)
            {
                inspect(texture);
                Last = new(texture.CaptureTimestampTicks, texture.CaptureTimestampUs, texture.CaptureTimestampFrequency);
            }
            return texture;
        }
        public Task<bool> ReleaseAsync()
        {
            ReleaseCalls++;
            return source.ReleaseAsync();
        }
        public ValueTask DisposeAsync() => source.DisposeAsync();
    }
}
