using System.Diagnostics;
using System.Text.Json;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.WebBridge;
using Yomori.WebCapture;

internal static partial class Checks
{
    private static async Task RejectAsync(CancellationToken ct)
    {
        var b = Binding();
        var r = Review(b);
        var t = Target(b, ct);
        var valid = new LanObservationStatus(true, LanObservationPhase.Approved, r);
        foreach (var status in new[] { valid with { Enabled = false }, valid with { Review = null },
            valid with { Phase = LanObservationPhase.Pending }, valid with { Phase = LanObservationPhase.Stopping },
            valid with { Phase = LanObservationPhase.ReleaseUnknown } }.Concat(new[] { r with { DeviceId = Guid.Empty },
            r with { ConnectionId = Guid.Empty }, r with { ReviewId = Guid.Empty }, r with { Workspace = Guid.NewGuid() },
            r with { Epoch = Guid.NewGuid() }, r with { TargetGeneration = Guid.NewGuid() }, r with { Channel = "other" },
            r with { WindowTitle = "replacement" }, r with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) } }
            .Select(value => valid with { Review = value })))
        {
            await using var denied = new TargetFrameSource(t, new(), Server, () => status);
            Check(!await denied.OpenAsync(ct) && await denied.ReleaseAsync(), "missing approval");
        }
        var changed = valid;
        await using var old = new TargetFrameSource(t, new(), Server, () => changed);
        changed = valid with { Review = r with { ReviewId = Guid.NewGuid() } };
        Check(!await old.OpenAsync(ct), "substituted review");
        var open = new FrameOpen(FrameOpen.Protocol, LocalPipe.Build, 1, 2, b,
            new(r.ReviewId, r.DeviceId, r.ConnectionId, r.ExpiresAt));
        foreach (var invalid in new[] { open with { Build = "earlier" }, open with { Role = "web-readonly" },
            open with { ControllerPid = 3 }, open with { BridgePid = 3 },
            open with { Review = open.Review with { DeviceId = Guid.Empty } } })
            Check(!invalid.Matches(1, 2, b), "invalid peer or review");
        var w = b.Window;
        foreach (var other in new[] { b with { Workspace = Guid.NewGuid() }, b with { Epoch = Guid.NewGuid() },
            b with { Channel = "other" } }.Concat(new[] { w with { TargetGeneration = Guid.NewGuid() },
            w with { Hwnd = 55 }, w with { ProcessId = 58 }, w with { ProcessCreatedUtcTicks = 10 },
            w with { SessionId = 99 }, w with { GraphicsInstance = Guid.NewGuid() }, w with { Title = "same handle" },
            w with { Width = 800 }, w with { Height = 400 } }.Select(window => b with { Window = window })))
            Check(!open.Matches(1, 2, other), "wrong window or display");
        var h = new FrameHeader(w.TargetGeneration, 1, Stopwatch.GetTimestamp(), Stopwatch.Frequency, 640, 360, true,
            FrameHeader.MaxBytes);
        Check(h.Valid(w, 0, 0) && FrameHeader.MaxBytes == WebCaptureValidation.MaxAnnexBBytes, "exact max");
        foreach (var invalid in new[] { h with { Length = 0 }, h with { Length = h.Length + 1 }, h with { Length = -1 },
            h with { KeyFrame = false }, h with { Width = 638 }, h with { Height = 0 }, h with { Ticks = long.MaxValue },
            h with { Ticks = 0 }, h with { Frequency = 1 }, h with { Sequence = 2 }, h with { Generation = Guid.NewGuid() } })
            Check(!invalid.Valid(w, 0, 0), "malformed header");
        Check(!h.Valid(w, 1, 0) && !h.Valid(w, 0, h.Ticks), "old sample");
        byte[] header = new byte[FrameHeader.Size];
        h.Write(header);
        Check(FrameHeader.Read(header) == h, "header round trip");
        header[48] = 2;
        try { FrameHeader.Read(header); Check(false, "key flag"); } catch (InvalidDataException) { }
    }

    private static async Task ScenarioAsync(string mode, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        ct = limit.Token;
        var binding = Binding();
        using var controller = Start(Host, "controller", mode, Environment.ProcessId.ToString());
        using var selector = Start(Host, "selector", mode, controller.Id.ToString());
        try
        {
            await controller.StandardInput.WriteLineAsync(JsonSerializer.Serialize(binding));
            await controller.StandardInput.WriteLineAsync(selector.Id.ToString());
            await selector.StandardInput.WriteLineAsync(JsonSerializer.Serialize(binding));
            foreach (var peer in new[] { controller, selector })
                Check(await peer.StandardOutput.ReadLineAsync(ct) == "ready", "start " + mode);
            var clock = new WebCaptureClock();
            var review = Review(binding);
            var status = new LanObservationStatus(true, LanObservationPhase.Approved, review);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await using var source = new TargetFrameSource(Target(binding, ct), clock, Server, () => Volatile.Read(ref status));
            await Task.Delay(15, ct);
            Check(!controller.HasExited && !selector.HasExited && !source.Lost.IsCancellationRequested, "inert " + mode);
            var open = source.OpenAsync(lifetime.Token);
            if (mode == "blocked-open")
            {
                Check(await selector.StandardOutput.ReadLineAsync(ct) == "opening", "opening");
                lifetime.Cancel();
            }
            Check(await open.WaitAsync(ct) == (mode is not ("bad-window" or "refused" or "blocked-open" or "factory-throw")), "open " + mode);
            if (mode is "normal" or "failed-release" or "replay")
            {
                var first = await source.ReadLatestAsync(ct);
                Check(first is { KeyFrame: true, FrameSequence: 1 } && first.CaptureTimestampFrequency == Stopwatch.Frequency &&
                    first.CaptureTimestampTicks > clock.OriginTicks && first.CaptureTimestampTicks <= Stopwatch.GetTimestamp() &&
                    first.CaptureTimestampUs == (long)((decimal)(first.CaptureTimestampTicks - clock.OriginTicks) *
                        1_000_000m / clock.Frequency) && first.AnnexB.Span.SequenceEqual(SyntheticFrames.Idr), "first " + mode);
                await Task.Delay(35, ct);
                var after = Stopwatch.GetTimestamp();
                var second = await source.ReadLatestAsync(ct);
                Check(mode == "replay" ? second == null : second is { KeyFrame: false, FrameSequence: 2 } &&
                    second.CaptureTimestampTicks >= after && second.AnnexB.Span.SequenceEqual(SyntheticFrames.Delta),
                    "fresh pull " + mode);
            }
            if (mode == "idle-revoke")
            {
                Volatile.Write(ref status, status with { Review = review with { ConnectionId = Guid.NewGuid() } });
                await Task.Delay(Timeout.Infinite, source.Lost).ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(ct);
                Check(await source.ReadLatestAsync(ct) == null, "idle revoke");
            }
            if (mode == "blocked-read")
            {
                var read = source.ReadLatestAsync(ct).AsTask();
                Check(await selector.StandardOutput.ReadLineAsync(ct) == "reading", "reading");
                Check(await source.ReadLatestAsync(ct) == null, "overlapping pull");
                lifetime.Cancel();
                Check(await read.WaitAsync(ct) == null && source.Lost.IsCancellationRequested, "revoked pull");
            }
            if (mode == "large-picture")
                Check((await source.ReadLatestAsync(ct))?.AnnexB.Length == FrameHeader.MaxBytes, "exact 4 MiB payload");
            if (mode is "stop-during-check" or "race-stop")
            {
                var read = source.ReadLatestAsync(ct).AsTask();
                Check(await selector.StandardOutput.ReadLineAsync(ct) == "checking", "pending final target check");
                lifetime.Cancel();
                Check(await read.WaitAsync(ct) == null, "no picture after revocation");
                if (mode == "stop-during-check")
                    Check(await selector.StandardOutput.ReadLineAsync(ct) == "stopped", "selector saw stop");
                await selector.StandardInput.WriteLineAsync("resume");
            }
            if (mode == "slow-release")
            {
                var read = source.ReadLatestAsync(ct).AsTask();
                Check(await selector.StandardOutput.ReadLineAsync(ct) == "releasing", "releasing");
                Check(await read.WaitAsync(ct) == null && source.Lost.IsCancellationRequested, "stop before release");
                Check(!source.ReleaseAsync().IsCompleted, "no early receipt");
                await selector.StandardInput.WriteLineAsync("released");
            }
            if (mode is "bad-clock" or "target-lost" or "cut" or "oversize" or "non-idr" or "late-window-loss")
                Check(await source.ReadLatestAsync(ct) == null, "invalid picture " + mode);
            var result = await source.ReleaseAsync().WaitAsync(ct);
            Check(result == (mode is not ("failed-release" or "bad-window" or "cut" or "oversize" or
                "factory-throw" or "missing-receipt")), "receipt " + mode);
            Check(await source.ReleaseAsync() == result && !await source.OpenAsync(ct), "terminal " + mode);
            foreach (var peer in new[] { controller, selector })
            {
                await peer.WaitForExitAsync(ct);
                Check(peer.ExitCode == 0, "peer exit " + mode);
            }
        }
        finally { await CloseAsync(selector); await CloseAsync(controller); }
    }
}

internal sealed class SyntheticFrames(DedicatedWindowCaptureRequest target, WebCaptureClock clock, string mode)
    : IWebCaptureFrameSource
{
    internal static readonly byte[] Idr = [0, 0, 1, 0x67, 1, 0, 0, 1, 0x68, 1, 0, 0, 1, 0x65, 1];
    internal static readonly byte[] Delta = [0, 0, 1, 0x67, 1, 0, 0, 1, 0x68, 1, 0, 0, 1, 0x41, 1];
    private readonly CancellationTokenSource _lost = new();
    internal int Reads, Releases;
    public DedicatedWindowCaptureRequest Target => target;
    public CancellationToken Lost => _lost.Token;
    public async Task<bool> OpenAsync(CancellationToken stopped)
    {
        if (mode == "stop-during-check") stopped.Register(() => Console.WriteLine("stopped"));
        if (mode == "blocked-open")
        {
            Console.WriteLine("opening");
            await Task.Delay(Timeout.Infinite, stopped);
        }
        return true;
    }
    public async ValueTask<EncodedVideoFrame?> ReadLatestAsync(CancellationToken stopped)
    {
        if (mode == "blocked-read")
        {
            Console.WriteLine("reading");
            await Task.Delay(Timeout.Infinite, stopped);
        }
        if (mode is "target-lost" or "slow-release") _lost.Cancel();
        bool key = ++Reads == 1 && mode != "non-idr";
        var stamp = clock.Sample();
        byte[] payload = key ? Idr : Delta;
        if (mode == "large-picture") Array.Resize(ref payload, FrameHeader.MaxBytes);
        return new(target.TargetGeneration, mode == "replay" ? 1UL : (ulong)Reads, stamp.Ticks,
            stamp.Microseconds + (mode == "bad-clock" ? 10 : 0), stamp.Frequency, 640, 360, key, payload);
    }
    public async Task<bool> ReleaseAsync()
    {
        if (mode == "slow-release")
        {
            Console.WriteLine("releasing");
            if (await Console.In.ReadLineAsync() != "released") return false;
        }
        return ++Releases == 1 && mode != "failed-release";
    }
    public async ValueTask DisposeAsync() => await ReleaseAsync();
}
