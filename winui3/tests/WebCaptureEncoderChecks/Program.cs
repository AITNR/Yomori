using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Yomori.WebCapture;

using var lifetime = new CancellationTokenSource();
var target = new DedicatedWindowCaptureRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "window-a",
    "Generated test", 1001, 42, 1, 638000000000000000, Guid.NewGuid(), 1920, 1080, true, lifetime.Token);
var count = 0;
CheckPackets();
Check(!WebCaptureH264Encoder.IsAvailable(null), "missing trusted build metadata");
var managed = typeof(WebCaptureH264Encoder).Assembly.Location;
Check(!WebCaptureH264Encoder.IsAvailable(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(managed))), managed),
    "matching hash of unrelated assembly does not satisfy export preflight");
Reject<ArgumentException>(() => new WebCaptureH264Encoder(target with { Width = 8194 }, ""), "width bound");
Reject<ArgumentException>(() => new WebCaptureH264Encoder(target with { Height = 63 }, ""), "height bound");
Reject<ArgumentException>(() => new WebCaptureH264Encoder(target, ""), "native hash required");
Reject<ArgumentException>(() => new WebCaptureH264Encoder(target, new string('g', 64)), "invalid native hash");
Console.WriteLine($"WebCaptureEncoderChecks PASS managed ({count} checks)");
if (args.Length == 0) return;
if (args is not ["--native", _] and not ["--native", _, "--allow-missing-hardware"] and
    not ["--native", _, "--decoder" or "--export-hd", _])
    throw new ArgumentException("Expected --native <YomoriSkydive.dll> [--allow-missing-hardware | --decoder <ffmpeg> | --export-hd <directory>].");
var path = Path.GetFullPath(args[1]);
var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
Check(WebCaptureH264Encoder.IsAvailable(sha, path), "all required native exports available");
Check(!WebCaptureH264Encoder.IsAvailable(new string('0', 64), path), "preflight rejects wrong hash");
Check(!IsLoaded(), "preflight does not load the library");
Reject<InvalidDataException>(() => new WebCaptureH264Encoder(target, new string('0', 64), path), "wrong native hash");
using (var idle = Open())
{
    Check(IsLoaded(), "verified module loaded");
    idle.RequestKeyFrame();
    idle.Dispose();
    idle.Dispose();
    Reject<ObjectDisposedException>(idle.RequestKeyFrame, "request after release");
    Reject<ObjectDisposedException>(() => idle.Encode(Frame(0, 0), 1, true), "encode after release");
}
Check(!IsLoaded(), "idle codec unloads");

for (var index = 0; index < 32; ++index)
{
    SyntheticD3D11? candidate;
    try { candidate = SyntheticD3D11.Open(index); }
    catch (NotSupportedException) { continue; }
    if (candidate is null) break;
    using var device = candidate;
    var black = device.Texture(target.Width, target.Height, 0);
    var light = device.Texture(target.Width, target.Height, 196);
    using var encoder = Open();
    encoder.RequestKeyFrame();
    EncodedVideoFrame first;
    try { first = encoder.Encode(Frame(black, 0), 1, false); }
    catch (ExternalException ex) when (ex.ErrorCode == unchecked((int)0xC00D5212) && ex.Message.Contains("stage 6 "))
    {
        continue; // MF_E_TOPO_CODEC_NOT_FOUND on this adapter only.
    }
    Check(first.IsValid && first.KeyFrame && first.CaptureTimestampUs == 0 && first.FrameSequence == 1 &&
        first.Width == 1920 && first.Height == 1080 && first.TargetGeneration == target.TargetGeneration,
        "black first IDR and native resolution");
    ReportProfile(first);
    var firstCopy = first.AnnexB.ToArray();
    var secondTexture = Frame(light, 875);
    var second = encoder.Encode(secondTexture, 2, false);
    Check(second.IsValid && second.FrameSequence == 2 && second.CaptureTimestampUs == 875 &&
        second.CaptureTimestampFrequency == secondTexture.CaptureTimestampFrequency &&
        second.CaptureTimestampTicks == secondTexture.CaptureTimestampTicks, "sub-millisecond capture preserved");
    Check(!second.AnnexB.Span.SequenceEqual(firstCopy) && first.AnnexB.Span.SequenceEqual(firstCopy),
        "changed pixels produce a new independent packet");
    Reject<ArgumentOutOfRangeException>(() => encoder.Encode(Frame(black, 900), 2, false), "duplicate sequence");
    Reject<ArgumentException>(() => encoder.Encode(secondTexture, 3, false), "duplicate timestamp");
    Reject<ArgumentException>(() => encoder.Encode(Frame(black, 800), 3, false), "backwards clock");
    var next = Frame(black, 125_000);
    Reject<ArgumentException>(() => encoder.Encode(next with { CaptureTimestampTicks = 1 }, 3, false), "old ticks");
    Reject<ArgumentException>(() => encoder.Encode(next with { CaptureTimestampFrequency = 1 }, 3, false), "clock change");
    Reject<ArgumentException>(() => encoder.Encode(next with { CaptureTimestampUs = 90_000 }, 3, false), "clock drift");
    Reject<ArgumentException>(() => encoder.Encode(next with { CaptureTimestampUs = long.MaxValue }, 3, false), "overflow");
    Reject<ArgumentException>(() => encoder.Encode(next with { NativeTexture = 0 }, 3, false), "missing texture");
    Reject<ArgumentException>(() => encoder.Encode(next with { TargetGeneration = Guid.NewGuid() }, 3, false), "generation");
    Reject<ArgumentException>(() => encoder.Encode(next with { DedicatedSource = false }, 3, false), "non-dedicated");
    encoder.RequestKeyFrame();
    var recovery = encoder.Encode(next, 3, false);
    Check(recovery.KeyFrame && recovery.IsValid, "observed IDR after request");
    var explicitIdr = encoder.Encode(Frame(light, 250_000), 4, true);
    Check(explicitIdr.KeyFrame && explicitIdr.IsValid, "explicit IDR");
    if (args is [_, _, "--export-hd", var samples])
    {
        foreach (var sample in new[] { first, second, recovery, explicitIdr })
            Export(Path.Combine(samples, "1080p"), sample);
    }
    if (args is [_, _, "--decoder", _])
    {
        var all = Decode(args[3], first, second, recovery, explicitIdr);
        var late = Decode(args[3], recovery, explicitIdr);
        Check(all.Length == 4 * 256 && late.Length == 2 * 256 && all.AsSpan(512).SequenceEqual(late),
            "independent decoding after requested IDR");
        for (var i = 0; i < 4; i++)
            Check(all.AsSpan(i * 256, 256).ToArray().All(v => i % 2 == 0 ? v < 20 : v > 150),
                "decoded black/bright pixels in source order");
    }

    using var foreign = SyntheticD3D11.Open(index) ?? throw new InvalidOperationException();
    var other = foreign.Texture(target.Width, target.Height, 96);
    BadSurface(encoder, other, "same adapter, different device");
    using (var invalidFormat = Open())
        BadSurface(invalidFormat, device.Texture(target.Width, target.Height, 96, 28), "RGBA masquerading as BGRA");
    using (var invalidSize = Open())
        BadSurface(invalidSize, device.Texture(640, 360, 96), "metadata mismatches texture size");
    using (var shared = Open())
        BadSurface(shared, device.Texture(target.Width, target.Height, 96, misc: 2), "shared surface");
    CheckSourceAsync(device).GetAwaiter().GetResult();
    using (var restarted = Open())
    {
        var rebuilt = restarted.Encode(Frame(light, 0), 1, false);
        Check(rebuilt.IsValid && rebuilt.KeyFrame, "reopened stream has independent first IDR");
        lifetime.Cancel();
        Reject<OperationCanceledException>(() => restarted.Encode(Frame(black, 500_000), 2, false), "revoked target");
        Reject<OperationCanceledException>(restarted.RequestKeyFrame, "request after revocation");
    }
    Check(!IsLoaded(), "all encoder states released and native module unloaded");
    Console.WriteLine($"WebCaptureEncoderChecks PASS native ({count} total checks, 1920x1080, zero and sub-ms timestamps)");
    return;
}
if (args.Length != 3) throw new InvalidOperationException("No D3D11 hardware H.264 encoder available.");
Console.WriteLine("WebCaptureEncoderChecks SKIP native hardware, no D3D11 video device or hardware H.264 transform");

WebCaptureH264Encoder Open() => new(target, sha, path);

bool IsLoaded()
{
    using var current = Process.GetCurrentProcess();
    return current.Modules.Cast<ProcessModule>().Any(module =>
        string.Equals(module.FileName, path, StringComparison.OrdinalIgnoreCase));
}

async Task CheckSourceAsync(SyntheticD3D11 device)
{
    var small = target with { Width = 1280, Height = 720 };
    nint[] handles = [device.Texture(1280, 720, 42), device.Texture(1280, 720, 196)];
    var textures = new GeneratedTextures(i => Frame(handles[i % 2], i * 125_000) with { Width = 1280, Height = 720 });
    using var hd = new WebCaptureH264Encoder(small, sha, path);
    await using var source = new DedicatedWindowH264FrameSource(small, textures, hd);
    Check(await source.OpenAsync(default), "frame source opened");
    for (var i = 0; i < 4; ++i)
    {
        if (i == 2) hd.RequestKeyFrame();
        var frame = await source.ReadLatestAsync(default) ?? throw new InvalidOperationException("Dropped HD frame.");
        Check(frame.IsValid && frame.FrameSequence == (ulong)i + 1 && frame.Width == 1280 && frame.Height == 720 &&
            frame.CaptureTimestampUs == i * 125_000 && (i % 2 != 0 || frame.KeyFrame), "HD source sequence and IDR");
        if (i == 0) ReportProfile(frame);
        if (args is [_, _, "--export-hd", var directory]) Export(directory, frame);
    }
    Check(await source.ReleaseAsync() && await source.ReleaseAsync() && textures.Releases == 1, "joint release once");
    Reject<ObjectDisposedException>(hd.RequestKeyFrame, "frame source closed codec");
}

// Explicit opt-in only. Generated test textures never come from a window or a desktop.
static void Export(string directory, EncodedVideoFrame frame)
{
    Directory.CreateDirectory(directory);
    var destination = Path.Combine(directory,
        $"{frame.FrameSequence - 1}-{frame.CaptureTimestampUs}-{(frame.KeyFrame ? "idr" : "delta")}.h264");
    using var file = File.Open(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    file.Write(frame.AnnexB.Span);
}

static void ReportProfile(EncodedVideoFrame frame)
{
    var data = frame.AnnexB.Span;
    for (var i = 0; i + 6 < data.Length; i++)
    {
        if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1 || (data[i + 3] & 31) != 7) continue;
        Console.WriteLine($"SPS {frame.Width}x{frame.Height} profile-level-id {Convert.ToHexString(data.Slice(i + 4, 3))}");
        return;
    }
    throw new InvalidDataException("Missing SPS.");
}

static byte[] Decode(string decoder, params EncodedVideoFrame[] frames)
{
    if (!Path.IsPathFullyQualified(decoder) || !File.Exists(decoder))
        throw new ArgumentException("Expected an absolute path to an existing local decoder.");
    using var process = Process.Start(new ProcessStartInfo(decoder,
        "-v error -xerror -f h264 -i pipe:0 -vf scale=16:16 -vsync 0 -pix_fmt gray -f rawvideo pipe:1")
    {
        CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
    }) ?? throw new InvalidOperationException("Could not start decoder.");
    using var output = new MemoryStream();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    try
    {
        var copy = process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
        foreach (var frame in frames)
            process.StandardInput.BaseStream.WriteAsync(frame.AnnexB, timeout.Token).AsTask().GetAwaiter().GetResult();
        process.StandardInput.Close();
        process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
        copy.GetAwaiter().GetResult();
        if (process.ExitCode != 0) throw new InvalidDataException("Decoder rejected window bitstream.");
        return output.ToArray();
    }
    finally { if (!process.HasExited) process.Kill(); }
}

DedicatedWindowTexture Frame(nint texture, long us) => new(texture, target.Workspace, target.HostEpoch,
    target.GraphicsInstance, target.Channel, target.Title, target.Hwnd, target.ProcessId, target.SessionId,
    target.ProcessCreatedUtcTicks, target.TargetGeneration, target.Width, target.Height, 1_000_000 + us * 10,
    us, 10_000_000, true);

void BadSurface(WebCaptureH264Encoder owner, nint texture, string name)
{
    var error = Reject<ExternalException>(() => owner.Encode(Frame(texture, 375_000), 5, false), name);
    Check(error.ErrorCode == unchecked((int)0x80070057) && error.Message.Contains("stage 1 "), name + " before copy");
    Reject<ObjectDisposedException>(owner.RequestKeyFrame, name + " terminates stream");
}

void CheckPackets()
{
    const string parameters = "000000016742001e95a814016e4000000168ce06e2";
    const string key = "000001658884";
    const string delta = "00000001418840";
    var stream = new WindowAccessUnit();
    byte[] Read(string hex, bool request = false) => stream.Read(Convert.FromHexString(hex), request, out _);
    Reject<InvalidDataException>(() => Read(key), "IDR missing parameter sets");
    Reject<InvalidDataException>(() => Read(parameters + delta), "first P-frame");
    Reject<InvalidDataException>(() => Read(parameters), "no video slice");
    Check(H264AnnexB.TryValidate(Read(parameters + key), true), "initial parameter sets");
    Check(H264AnnexB.TryValidate(Read(delta), false), "P-frame with cached header pair");
    Check(H264AnnexB.TryValidate(Read(key, true), true), "IDR with cached header pair");
    Check(Read("00000109f0" + delta).SequenceEqual(Convert.FromHexString("00000109f0" + parameters + delta)),
        "AUD remains first");
    Reject<InvalidDataException>(() => Read(delta, true), "key request was ignored");
    Reject<InvalidDataException>(() => Read("0000016742001e95" + delta), "missing PPS");
    Reject<InvalidDataException>(() => Read("00000168ce06e2" + key), "missing SPS");
    Reject<InvalidDataException>(() => Read(key + delta), "mixed IDR and non-IDR");
    Reject<InvalidDataException>(() => Read(key + parameters), "late parameter sets");
    Reject<InvalidDataException>(() => Read("000001e58884"), "forbidden bit");
    Reject<InvalidDataException>(() => Read("ff" + delta), "leading garbage");
    Reject<InvalidDataException>(() => Read("00000165"), "empty NAL");
    Reject<InvalidDataException>(() => Read(delta + "000001"), "truncated delimiter");
    Reject<InvalidDataException>(() => Read("0000010c01" + delta), "unsupported NAL");
    var large = new byte[WebCaptureValidation.MaxAnnexBBytes];
    Convert.FromHexString(delta).CopyTo(large, 0);
    Reject<InvalidDataException>(() => stream.Read(large, false, out _), "bounded packet including cached headers");
}

void Check(bool result, string name)
{
    if (!result) throw new InvalidOperationException($"FAIL {name}");
    count++;
}

T Reject<T>(Action action, string name) where T : Exception
{
    try { action(); }
    catch (T ex) { count++; return ex; }
    throw new InvalidOperationException($"FAIL expected {typeof(T).Name} for {name}");
}

sealed class GeneratedTextures(Func<int, DedicatedWindowTexture> read) : IWebCaptureTextureSource
{
    private int _index;
    public int Releases { get; private set; }
    public CancellationToken Lost => CancellationToken.None;
    public Task<bool> OpenAsync(CancellationToken stopped) => Task.FromResult(true);
    public ValueTask<DedicatedWindowTexture?> ReadLatestAsync(CancellationToken stopped) =>
        ValueTask.FromResult<DedicatedWindowTexture?>(read(_index++));
    public Task<bool> ReleaseAsync() => Task.FromResult(++Releases == 1);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
