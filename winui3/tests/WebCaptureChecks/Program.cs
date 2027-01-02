using Yomori.WebCapture;
using Vortice.Direct3D11;
using Vortice.DXGI;

var checks = new Checks();
checks.TargetAndTexturePolicy();
checks.H264Contract();
checks.TextureTimestampAndDevicePolicy();
await checks.SourceLifecycleAsync();
if (args.Length > 0)
{
    try
    {
        if (args is ["--real-window"]) await checks.RealWindowAsync(null, null);
        else if (args is ["--real-window", "--native-sha256", var hash, "--decoder", var decoder])
            await checks.RealWindowAsync(hash, decoder);
        else throw new ArgumentException("Expected --real-window [--native-sha256 <trusted digest> --decoder <absolute ffmpeg path>].");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"WebCaptureChecks REAL_WINDOW FAIL {ex}");
        return 1;
    }
}
Console.WriteLine($"WebCaptureChecks PASS ({checks.Count} checks)");
return 0;

sealed partial class Checks
{
    private static readonly byte[] KeyFrame = Convert.FromHexString("000000016742001e95a814016e400000000168ce06e20000000165888400");
    private readonly Guid _workspace = Guid.NewGuid();
    private readonly Guid _epoch = Guid.NewGuid();
    private readonly Guid _generation = Guid.NewGuid();
    private readonly CancellationTokenSource _invalidated = new();
    private readonly DedicatedWindowCaptureRequest _target;
    public int Count { get; private set; }

    public Checks() => _target = new(_workspace, _epoch, Guid.NewGuid(), "channel-a", "Synthetic window", 1001, 42, 1, 638000000000000000,
        _generation, 128, 128, true,
        _invalidated.Token);

    public void TargetAndTexturePolicy()
    {
        Check(_target.IsValid, "dedicated window accepted");
        Check(!(_target with { DedicatedWindow = false }).IsValid, "shared display source rejected");
        Check(!(_target with { TargetGeneration = Guid.Empty }).IsValid, "missing target generation rejected");
        Check(!(_target with { Width = 127 }).IsValid, "odd target width rejected");
        var texture = new DedicatedWindowTexture((nint)1, _workspace, _epoch, _target.GraphicsInstance, _target.Channel, _target.Title,
            _target.Hwnd, _target.ProcessId, _target.SessionId, _target.ProcessCreatedUtcTicks, _generation, 128, 128, 100, 10, 10_000_000, true);
        Check(texture.IsValidFor(_target), "dedicated texture accepted");
        Check(!(texture with { DedicatedSource = false }).IsValidFor(_target), "borrowed texture rejected");
        Check(!(texture with { TargetGeneration = Guid.NewGuid() }).IsValidFor(_target), "stale texture rejected");
    }

    public void H264Contract()
    {
        Check(H264AnnexB.TryValidate(KeyFrame, true), "SPS PPS IDR accepted");
        Check(!H264AnnexB.TryValidate(KeyFrame, false), "IDR flag mismatch rejected");
        Check(!H264AnnexB.TryValidate("raw pixels"u8, false), "raw pixels rejected");
        var frame = new EncodedVideoFrame(_generation, 1, 100, 10, 10_000_000, 128, 128, true, KeyFrame);
        Check(frame.IsValid, "encoded frame contract accepted");
        Check(!(frame with { TargetGeneration = Guid.Empty }).IsValid, "stale encoded target rejected");
    }

    public void TextureTimestampAndDevicePolicy()
    {
        Check(DedicatedWindowD3D11TextureSource.IsFrameTimestampAllowed(-1, 0),
            "first capture timestamp is allowed");
        Check(!DedicatedWindowD3D11TextureSource.IsFrameTimestampAllowed(0, 33_332),
            "sub-33ms timestamp is rate limited");
        Check(DedicatedWindowD3D11TextureSource.IsFrameTimestampAllowed(0, 33_333),
            "33ms timestamp is allowed");
        var jitter = new long[] { 0, 16_667, 33_333, 50_000, 66_666, 83_333, 100_000 };
        var accepted = new List<long>();
        foreach (var stamp in jitter)
            if (DedicatedWindowD3D11TextureSource.IsFrameTimestampAllowed(accepted.LastOrDefault(-1), stamp))
                accepted.Add(stamp);
        Check(accepted.SequenceEqual([0L, 33_333L, 66_666L, 100_000L]),
            "60Hz jitter is reduced using capture timestamps");

        Check(!DedicatedWindowD3D11TextureSource.TryMapSystemRelativeTimestamp(999_999, 1_000_000,
            10_000_000, 1_100_000, out _), "capture timestamp before clock origin rejected");
        Check(!DedicatedWindowD3D11TextureSource.TryMapSystemRelativeTimestamp(1_200_001, 1_000_000,
            10_000_000, 1_200_000, out _), "future capture timestamp rejected");
        Check(DedicatedWindowD3D11TextureSource.TryMapSystemRelativeTimestamp(1_050_000, 1_000_000,
            10_000_000, 1_100_000, out var mapped) && mapped.Microseconds == 5_000,
            "system-relative timestamp keeps original capture age");

        var valid = new Texture2DDescription
        {
            Width = 128, Height = 128, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            CPUAccessFlags = CpuAccessFlags.None, MiscFlags = ResourceOptionFlags.None,
        };
        Check(DedicatedWindowD3D11TextureSource.IsAcceptableTextureDescription(valid, 128, 128),
            "private BGRA default texture accepted");
        var shared = valid;
        shared.MiscFlags = ResourceOptionFlags.SharedKeyedMutex;
        Check(!DedicatedWindowD3D11TextureSource.IsAcceptableTextureDescription(shared, 128, 128),
            "shared texture rejected");
        var multisampled = valid;
        multisampled.SampleDescription = new SampleDescription(1, 1);
        Check(!DedicatedWindowD3D11TextureSource.IsAcceptableTextureDescription(multisampled, 128, 128),
            "multisample texture rejected");
    }

    public async Task SourceLifecycleAsync()
    {
        var source = new SyntheticTextureSource(_target);
        var encoder = new SyntheticEncoder(_generation);
        await using var frames = new DedicatedWindowH264FrameSource(_target, source, encoder);
        Check(await frames.OpenAsync(CancellationToken.None), "source opened");
        var first = await frames.ReadLatestAsync(CancellationToken.None);
        Check(first is { FrameSequence: 1, KeyFrame: true } && first.IsValid, "synthetic texture encoded to Annex-B");
        var second = await frames.ReadLatestAsync(CancellationToken.None);
        Check(second is { FrameSequence: 2, KeyFrame: false } && second.IsValid, "next frame encoded without stale sequence");
        _invalidated.Cancel();
        Check(await frames.ReadLatestAsync(CancellationToken.None) is null, "target invalidation stops capture");
        Check(await frames.ReleaseAsync() && source.ReleaseCount == 1 && encoder.DisposeCount == 1, "release closes both owners");
        Check(await frames.ReleaseAsync(), "release is idempotent");

        using var activeInvalidated = new CancellationTokenSource();
        var activeTarget = _target with { Invalidated = activeInvalidated.Token };
        var openingSource = new BlockingOpenTextureSource(activeTarget);
        var openingEncoder = new SyntheticEncoder(_generation);
        await using (var openingFrames = new DedicatedWindowH264FrameSource(activeTarget, openingSource, openingEncoder))
        {
            var opening = openingFrames.OpenAsync(CancellationToken.None);
            await openingSource.OpenStarted.Task;
            Check(await openingFrames.ReadLatestAsync(CancellationToken.None) is null && openingSource.ReadCount == 0,
                "read cannot observe a source before open completes");
            openingSource.CompleteOpen();
            Check(await opening, "delayed source opened");
            Check(await openingFrames.ReadLatestAsync(CancellationToken.None) is { FrameSequence: 1 },
                "read starts after delayed open");
        }

        using var cancelled = new CancellationTokenSource();
        var cancelSource = new SyntheticTextureSource(activeTarget, cancelled);
        var cancelEncoder = new SyntheticEncoder(_generation);
        await using (var cancelledFrames = new DedicatedWindowH264FrameSource(activeTarget, cancelSource, cancelEncoder))
        {
            Check(await cancelledFrames.OpenAsync(CancellationToken.None), "cancellation source opened");
            Check(await cancelledFrames.ReadLatestAsync(CancellationToken.None) is null, "lost source stops before read");
            Check(cancelEncoder.EncodeCount == 0, "cancelled source never encodes");
        }

        var mismatchSource = new SyntheticTextureSource(activeTarget);
        var mismatchEncoder = new TimestampMismatchEncoder(_generation);
        await using (var mismatchFrames = new DedicatedWindowH264FrameSource(activeTarget, mismatchSource, mismatchEncoder))
        {
            Check(await mismatchFrames.OpenAsync(CancellationToken.None), "timestamp source opened");
            Check(await mismatchFrames.ReadLatestAsync(CancellationToken.None) is null, "timestamp mismatch rejected");
        }

        var periodicSource = new SyntheticTextureSource(activeTarget);
        var periodicEncoder = new PeriodicKeyFrameEncoder(_generation);
        await using (var periodicFrames = new DedicatedWindowH264FrameSource(activeTarget, periodicSource, periodicEncoder))
        {
            Check(await periodicFrames.OpenAsync(CancellationToken.None), "periodic key frame source opened");
            var periodicFirst = await periodicFrames.ReadLatestAsync(CancellationToken.None);
            var periodicSecond = await periodicFrames.ReadLatestAsync(CancellationToken.None);
            Check(periodicFirst is { FrameSequence: 1, KeyFrame: true } &&
                periodicSecond is { FrameSequence: 2, KeyFrame: true },
                "non-first encoder IDR is accepted");
        }

        var failedFirstSource = new SyntheticTextureSource(activeTarget);
        var failedFirstEncoder = new FirstKeyFrameFailureEncoder(_generation);
        await using (var failedFirstFrames = new DedicatedWindowH264FrameSource(activeTarget, failedFirstSource, failedFirstEncoder))
        {
            Check(await failedFirstFrames.OpenAsync(CancellationToken.None), "failed-first source opened");
            Check(await failedFirstFrames.ReadLatestAsync(CancellationToken.None) is null, "failed first frame rejected");
            Check(await failedFirstFrames.ReadLatestAsync(CancellationToken.None) is null, "non-key frame after failed first frame rejected");
            var recovered = await failedFirstFrames.ReadLatestAsync(CancellationToken.None);
            Check(recovered is { FrameSequence: 3, KeyFrame: true } && recovered.IsValid,
                "failed first frame recovers with key frame at later sequence");
            Check(failedFirstEncoder.RequestCount >= 4 && failedFirstEncoder.KeyFrameRequests.All(value => value),
                "key frame remains requested after failed first frame");
        }

        var blockingSource = new BlockingTextureSource(activeTarget);
        var blockingEncoder = new SyntheticEncoder(_generation);
        await using (var blockingFrames = new DedicatedWindowH264FrameSource(activeTarget, blockingSource, blockingEncoder))
        {
            Check(await blockingFrames.OpenAsync(CancellationToken.None), "blocking source opened");
            var read = blockingFrames.ReadLatestAsync(CancellationToken.None).AsTask();
            await blockingSource.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var firstRelease = blockingFrames.ReleaseAsync();
            var secondRelease = blockingFrames.ReleaseAsync();
            Check(ReferenceEquals(firstRelease, secondRelease), "concurrent release shares completion");
            Check(await read.WaitAsync(TimeSpan.FromSeconds(5)) is null, "release cancels blocking read");
            Check(await firstRelease.WaitAsync(TimeSpan.FromSeconds(5)) && blockingSource.ReleaseObservedReadExit && blockingEncoder.DisposeCount == 1,
                "release waits for read before disposing owners");
            Check(await blockingFrames.ReleaseAsync().WaitAsync(TimeSpan.FromSeconds(5)), "completed release remains successful");
        }

        using var independentLost = new CancellationTokenSource();
        var lostSource = new BlockingTextureSource(activeTarget, independentLost);
        var lostEncoder = new SyntheticEncoder(_generation);
        await using (var lostFrames = new DedicatedWindowH264FrameSource(activeTarget, lostSource, lostEncoder))
        {
            Check(await lostFrames.OpenAsync(CancellationToken.None), "independent lost source opened");
            var read = Task.Run(async () => await lostFrames.ReadLatestAsync(CancellationToken.None));
            await lostSource.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            independentLost.Cancel();
            Check(await read.WaitAsync(TimeSpan.FromSeconds(5)) is null, "independent source loss cancels blocking read");
            Check(await lostFrames.ReleaseAsync().WaitAsync(TimeSpan.FromSeconds(5)), "independent lost source released");
        }

        var encodingSource = new SyntheticTextureSource(activeTarget);
        var encodingEncoder = new BlockingEncoder(_generation);
        await using (var encodingFrames = new DedicatedWindowH264FrameSource(activeTarget, encodingSource, encodingEncoder))
        {
            Check(await encodingFrames.OpenAsync(CancellationToken.None), "blocking encoder source opened");
            var read = Task.Run(async () => await encodingFrames.ReadLatestAsync(CancellationToken.None));
            await encodingEncoder.EncodeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var release = encodingFrames.ReleaseAsync();
            try
            {
                Check(!release.IsCompleted && encodingEncoder.DisposeCount == 0,
                    "release does not dispose encoder during encode");
                encodingEncoder.CompleteEncode();
                Check(await read.WaitAsync(TimeSpan.FromSeconds(5)) is null, "release invalidates frame after encode completes");
                Check(await release.WaitAsync(TimeSpan.FromSeconds(5)) && !encodingEncoder.DisposedBeforeEncodeCompleted,
                    "release disposes encoder after encode completes");
            }
            finally
            {
                encodingEncoder.CompleteEncode();
                await release.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException($"FAIL {name}");
        Count++;
    }
}

sealed class SyntheticTextureSource(DedicatedWindowCaptureRequest target, CancellationTokenSource? cancelOnRead = null) : IWebCaptureTextureSource
{
    private int _sequence;
    public CancellationToken Lost => cancelOnRead?.Token ?? target.Invalidated;
    public int ReleaseCount { get; private set; }
    public Task<bool> OpenAsync(CancellationToken stopped) => Task.FromResult(true);
    public ValueTask<DedicatedWindowTexture?> ReadLatestAsync(CancellationToken stopped)
    {
        stopped.ThrowIfCancellationRequested();
        var sequence = ++_sequence;
        var texture = new DedicatedWindowTexture((nint)1, target.Workspace, target.HostEpoch, target.GraphicsInstance,
            target.Channel, target.Title, target.Hwnd, target.ProcessId, target.SessionId, target.ProcessCreatedUtcTicks,
            target.TargetGeneration, target.Width, target.Height, 100 + sequence, 10 + sequence, 10_000_000, true);
        cancelOnRead?.Cancel();
        return ValueTask.FromResult<DedicatedWindowTexture?>(texture);
    }
    public Task<bool> ReleaseAsync()
    {
        ReleaseCount++;
        return Task.FromResult(true);
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

sealed class SyntheticEncoder(Guid generation) : IWebCaptureH264Encoder
{
    private bool _requested;
    public int DisposeCount { get; private set; }
    public int EncodeCount { get; private set; }
    public void RequestKeyFrame() => _requested = true;
    public EncodedVideoFrame Encode(DedicatedWindowTexture texture, ulong frameSequence, bool keyFrame)
    {
        EncodeCount++;
        if (keyFrame && !_requested) throw new InvalidOperationException();
        _requested = false;
        var annexB = keyFrame ? Convert.FromHexString("000000016742001e95a814016e400000000168ce06e20000000165888400") :
            Convert.FromHexString("000000016742001e95a814016e400000000168ce06e20000000141884000");
        return new(generation, frameSequence, texture.CaptureTimestampTicks, texture.CaptureTimestampUs,
            texture.CaptureTimestampFrequency, texture.Width, texture.Height, keyFrame, annexB);
    }
    public void Dispose() => DisposeCount++;
}

sealed class TimestampMismatchEncoder(Guid generation) : IWebCaptureH264Encoder
{
    public void RequestKeyFrame() { }
    public EncodedVideoFrame Encode(DedicatedWindowTexture texture, ulong frameSequence, bool keyFrame) =>
        new(generation, frameSequence, texture.CaptureTimestampTicks + 1, texture.CaptureTimestampUs,
            texture.CaptureTimestampFrequency, texture.Width, texture.Height, keyFrame,
            Convert.FromHexString("000000016742001e95a814016e400000000168ce06e20000000165888400"));
    public void Dispose() { }
}

sealed class FirstKeyFrameFailureEncoder(Guid generation) : IWebCaptureH264Encoder
{
    private int _encodeCount;
    public List<bool> KeyFrameRequests { get; } = [];
    public int RequestCount => KeyFrameRequests.Count;
    public void RequestKeyFrame() => KeyFrameRequests.Add(true);
    public EncodedVideoFrame Encode(DedicatedWindowTexture texture, ulong frameSequence, bool keyFrame)
    {
        _encodeCount++;
        if (_encodeCount == 1) throw new InvalidOperationException("synthetic first frame failure");
        var annexB = _encodeCount == 2
            ? Convert.FromHexString("000000016742001e95a814016e400000000168ce06e20000000141884000")
            : Convert.FromHexString("000000016742001e95a814016e400000000168ce06e20000000165888400");
        return new(generation, frameSequence, texture.CaptureTimestampTicks, texture.CaptureTimestampUs,
            texture.CaptureTimestampFrequency, texture.Width, texture.Height, _encodeCount != 2, annexB);
    }
    public void Dispose() { }
}

sealed class PeriodicKeyFrameEncoder(Guid generation) : IWebCaptureH264Encoder
{
    private static readonly byte[] KeyFrame = Convert.FromHexString("000000016742001e95a814016e400000000168ce06e20000000165888400");
    public void RequestKeyFrame() { }
    public EncodedVideoFrame Encode(DedicatedWindowTexture texture, ulong frameSequence, bool keyFrame) =>
        new(generation, frameSequence, texture.CaptureTimestampTicks, texture.CaptureTimestampUs,
            texture.CaptureTimestampFrequency, texture.Width, texture.Height, true, KeyFrame);
    public void Dispose() { }
}

sealed class BlockingOpenTextureSource(DedicatedWindowCaptureRequest target) : IWebCaptureTextureSource
{
    private readonly TaskCompletionSource<bool> _openStarted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _openCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> OpenStarted => _openStarted;
    public int ReadCount { get; private set; }
    public CancellationToken Lost => target.Invalidated;
    public async Task<bool> OpenAsync(CancellationToken stopped)
    {
        _openStarted.TrySetResult(true);
        await _openCompletion.Task.WaitAsync(stopped);
        return true;
    }
    public void CompleteOpen() => _openCompletion.TrySetResult(true);
    public ValueTask<DedicatedWindowTexture?> ReadLatestAsync(CancellationToken stopped)
    {
        stopped.ThrowIfCancellationRequested();
        ReadCount++;
        var texture = new DedicatedWindowTexture((nint)1, target.Workspace, target.HostEpoch, target.GraphicsInstance,
            target.Channel, target.Title, target.Hwnd, target.ProcessId, target.SessionId, target.ProcessCreatedUtcTicks,
            target.TargetGeneration, target.Width, target.Height, 200, 20, 10_000_000, true);
        return ValueTask.FromResult<DedicatedWindowTexture?>(texture);
    }
    public Task<bool> ReleaseAsync() => Task.FromResult(true);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

sealed class BlockingTextureSource(DedicatedWindowCaptureRequest target, CancellationTokenSource? independentLost = null) : IWebCaptureTextureSource
{
    private readonly TaskCompletionSource<bool> _readStarted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _readExited =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> ReadStarted => _readStarted;
    public bool ReleaseObservedReadExit { get; private set; }
    public CancellationToken Lost => independentLost?.Token ?? target.Invalidated;
    public Task<bool> OpenAsync(CancellationToken stopped) => Task.FromResult(true);
    public async ValueTask<DedicatedWindowTexture?> ReadLatestAsync(CancellationToken stopped)
    {
        _readStarted.TrySetResult(true);
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stopped);
            return null;
        }
        finally
        {
            _readExited.TrySetResult(true);
        }
    }
    public async Task<bool> ReleaseAsync()
    {
        ReleaseObservedReadExit = await _readExited.Task;
        return true;
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

sealed class BlockingEncoder(Guid generation) : IWebCaptureH264Encoder
{
    private static readonly byte[] KeyFrame = Convert.FromHexString("000000016742001e95a814016e400000000168ce06e20000000165888400");
    private readonly TaskCompletionSource<bool> _encodeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> EncodeStarted { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int DisposeCount { get; private set; }
    public bool DisposedBeforeEncodeCompleted { get; private set; }
    public void RequestKeyFrame() { }
    public EncodedVideoFrame Encode(DedicatedWindowTexture texture, ulong frameSequence, bool keyFrame)
    {
        EncodeStarted.TrySetResult(true);
        _encodeCompletion.Task.GetAwaiter().GetResult();
        return new(generation, frameSequence, texture.CaptureTimestampTicks, texture.CaptureTimestampUs,
            texture.CaptureTimestampFrequency, texture.Width, texture.Height, true, KeyFrame);
    }
    public void CompleteEncode() => _encodeCompletion.TrySetResult(true);
    public void Dispose()
    {
        DisposedBeforeEncodeCompleted = !_encodeCompletion.Task.IsCompleted;
        DisposeCount++;
    }
}
