using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using Windows.Graphics.Capture;
using Yomori.Transport;
using Yomori.WebCapture;
using Yomori.WebMedia;

// No user-supplied HWND, PID, IP address or listener. SDP is confined to redirected pipes.
if (args is not ["--window-browser", var hash] || !Console.IsInputRedirected || !Console.IsOutputRedirected)
    return 2;
try
{
    await RunAsync(hash);
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error is CheckFailure ? error.Message : error.GetType().Name);
    return 1;
}

static void Require(bool valid, string stage)
{
    if (!valid) throw new CheckFailure(stage);
}

static void Reply(object body) => Console.WriteLine(JsonSerializer.Serialize(body));
static double Milliseconds(long ticks) => ticks * 1000d / Stopwatch.Frequency;
static double Now() => Milliseconds(Stopwatch.GetTimestamp());

static async Task RunAsync(string hash)
{
    using var process = Process.GetCurrentProcess();
    Require(Environment.UserInteractive && process.SessionId > 0 && GraphicsCaptureSession.IsSupported(), "WGC unavailable");
    Require(WebCaptureH264Encoder.IsAvailable(hash) && WebMediaSender.IsAvailable, "unverified build");
    var local = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
        .First(a => a.GetAddressBytes() is [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _]);
    using var lease = new CancellationTokenSource(TimeSpan.FromSeconds(80));
    var ct = lease.Token;
    IWebMediaSender sender = new WebMediaSender(Guid.NewGuid(), local, local);
    try
    {
        var offer = await sender.CreateOfferAsync(ct);
        Require(ObservationSdp.VideoOnly(offer, local.ToString(), "a=sendonly"), "offer");
        Reply(new { type = "offer", offerSdp = offer, peerAddress = local.ToString() });
        var line = await Console.In.ReadLineAsync(ct);
        if (line is null or "stop") return;
        var answer = JsonSerializer.Deserialize<string>(line)!;
        if (answer.Contains("a=candidate:", StringComparison.Ordinal))
        {
            Require(ObservationSdp.VideoOnly(answer, local.ToString(), "a=recvonly", offer), "answer");
            Require(await sender.AcceptAnswerAsync(answer, ct), "explicit ICE/DTLS");
        }
        else
        {
            Require(ObservationSdp.MaskedAnswer(answer, offer, local.ToString()) &&
                await sender.PrepareMaskedAnswerAsync(answer, ct), "masked ICE/DTLS");
            Reply(new { type = "verify" });
            Require(int.TryParse(await Console.In.ReadLineAsync(ct), out var port) && port is > 0 and <= 65535 &&
                await sender.ConfirmMaskedPortAsync(port, ct), "masked port confirmation");
        }
        Reply(new { type = "ready" });
        Require(await Console.In.ReadLineAsync(ct) == "open", "open command");
        await StreamAsync(process, sender, lease, hash);
        // Keep this same PID around for a post-release resource sample, without a
        // window, WGC, encoder or Pion process. The driver then joins the worker.
        Reply(new { type = "released", releasedAt = Now() });
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Require(await Console.In.ReadLineAsync(exit.Token) == "exit", "exit command");
    }
    finally
    {
        lease.Cancel();
        Require(await sender.ReleaseAsync(), "Pion exit");
    }
}

static async Task StreamAsync(Process process, IWebMediaSender sender, CancellationTokenSource lease, string hash)
{
    var ct = lease.Token;
    var clock = new WebCaptureClock();
    var size = new Size(1280, 720);
    using var window = new HarmlessCaptureWindow();
    var draw = Now();
    int pattern = 1;
    window.Draw(size, pattern);
    var target = new DedicatedWindowCaptureRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "sample",
        window.Title, window.Hwnd.ToInt64(), process.Id, process.SessionId, process.StartTime.ToUniversalTime().Ticks,
        Guid.NewGuid(), size.Width, size.Height, true, ct);
    // Same real factories as TryCreate, scoped to our process. Only wrap Encode for timing.
    TimedEncoder? timer = null;
    await using var frames = TargetSessionFrames.Create(target, clock,
        (t, c) => new DedicatedWindowD3D11TextureSource(t, c),
        t => timer = new TimedEncoder(new WebCaptureH264Encoder(t, hash)));
    Require(await frames.OpenAsync(ct) && GetModuleHandleW("YomoriSkydive.dll") != 0, "WGC/encoder open");
    long originUs = 0;
    uint originRtp = 0;
    long lastUs = -1;
    const int stall = 69, total = stall + 4;
    for (int index = 1; index <= total; index++)
    {
        var draws = new List<double>();
        if (index > 1)
        {
            var command = await Console.In.ReadLineAsync(ct);
            Require(command == (index == stall ? "stall" : "next"), "frame command");
            // Pause the consumer while four newer patterns arrive. The first read after
            // resuming must contain the latest pattern, with no replay of the backlog.
            if (command == "stall")
            {
                for (int i = 0; i < 4; ++i)
                {
                    draws.Add(Now());
                    window.Draw(size, ++pattern);
                    await Task.Delay(75, ct);
                }
            }
            draw = Now();
            window.Draw(size, ++pattern);
            await Task.Delay(80, ct); // allow the composition and WGC queues to advance
        }
        draws.Add(draw);
        var frame = await frames.ReadLatestAsync(ct) ?? throw new CheckFailure("capture/encode");
        var encoded = Now();
        var capture = Milliseconds(frame.CaptureTimestampTicks);
        Require(frame.IsValid && frame.TargetGeneration == target.TargetGeneration && frame.FrameSequence == (ulong)index &&
            frame.Width == size.Width && frame.Height == size.Height && (index != 1 || frame.KeyFrame) &&
            frame.CaptureTimestampFrequency == Stopwatch.Frequency && frame.CaptureTimestampUs > lastUs &&
            draws[0] <= capture && capture <= encoded, "source sequence or WGC time");
        var capturedPattern = pattern - draws.Count + 1 + draws.FindLastIndex(time => time <= capture);
        lastUs = frame.CaptureTimestampUs;
        var stamp = await sender.SendH264Async(frame.AnnexB, lastUs, frame.KeyFrame, ct)
            ?? throw new CheckFailure("Pion H264 dispatch");
        if (index == 1) (originUs, originRtp) = (lastUs, stamp);
        Require(unchecked(stamp - originRtp) == (lastUs - originUs) * 9 / 100, "90 kHz RTP clock");
        Reply(new { index, pattern, capturedPattern, draws, draw, capture, encoded, sent = Now(), stamp, bytes = frame.AnnexB.Length,
            encodeMs = timer!.EncodeMs, key = frame.KeyFrame, stall, total });
        if (index != total) continue;
        Require(await Console.In.ReadLineAsync(ct) == "stop", "stop command");
        lease.Cancel();
        window.Draw(size, ++pattern);
        Require(await frames.ReadLatestAsync(CancellationToken.None) == null &&
            await sender.SendH264Async(frame.AnnexB, lastUs + 100000, frame.KeyFrame, CancellationToken.None) == null,
            "post-revocation frame");
        Require(await frames.ReleaseAsync().WaitAsync(TimeSpan.FromSeconds(4)) && await sender.ReleaseAsync() &&
            frames.Lost.IsCancellationRequested && sender.Lost.IsCancellationRequested &&
            GetModuleHandleW("YomoriSkydive.dll") == 0, "release or module unload");
    }
}

[DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
static extern nint GetModuleHandleW(string name);

sealed class CheckFailure(string message) : Exception(message);

// Includes the real native MFT and the encoder's own Annex B checks, excludes WGC and Pion.
sealed class TimedEncoder(IWebCaptureH264Encoder inner) : IWebCaptureH264Encoder
{
    public double EncodeMs { get; private set; }
    public void RequestKeyFrame() => inner.RequestKeyFrame();
    public EncodedVideoFrame Encode(DedicatedWindowTexture texture, ulong sequence, bool keyFrame)
    {
        var start = Stopwatch.GetTimestamp();
        var frame = inner.Encode(texture, sequence, keyFrame);
        EncodeMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return frame;
    }
    public void Dispose() => inner.Dispose();
}
