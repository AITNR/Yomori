using Yomori.WebBridge;
using Yomori.WebCapture;

internal static class LifecycleChecks
{
    internal static async Task RunAsync(CancellationToken ct, Action<bool, string> check)
    {
        var app = Path.GetFullPath("fixture-suite/app");
        var server = Path.Combine(app, "server");
        var host = Path.Combine(server, "Yomori.Host.exe");
        var localDll = Path.Combine(server, "YomoriSkydive.dll");
        var suiteDll = Path.Combine(app, "YomoriSkydive.dll");
        check(WebCaptureH264Encoder.ResolveLibraryPath(server + Path.DirectorySeparatorChar, host, "Yomori.Host") == suiteDll,
            "installed selector resolves the fixed suite root even when the DLL is absent");
        check(WebCaptureH264Encoder.ResolveLibraryPath(server, host.ToUpperInvariant(), "Yomori.Host") == suiteDll,
            "apphost path comparison is case insensitive");
        check(WebCaptureH264Encoder.ResolveLibraryPath(server, host, "Other") == localDll, "renamed apphost stays local");
        check(WebCaptureH264Encoder.ResolveLibraryPath(server, Path.Combine(app, "Yomori.Host.exe"), "Yomori.Host") == localDll,
            "foreign process path stays local");
        check(WebCaptureH264Encoder.ResolveLibraryPath(server, null, "Yomori.Host") == localDll, "missing process stays local");
        check(WebCaptureH264Encoder.ResolveLibraryPath(app, Path.Combine(app, "Yomori.Host.exe"), "Yomori.Host") == suiteDll,
            "unpacked Host outside server stays local");
        check(WebCaptureH264Encoder.LibraryPath == Path.Combine(AppContext.BaseDirectory, "YomoriSkydive.dll"),
            "other entry points retain the original path");
        check(!WebCaptureH264Encoder.IsAvailable(null, suiteDll), "missing build hash cannot preflight");

        using var lifetime = new CancellationTokenSource();
        var target = new DedicatedWindowCaptureRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "fixture",
            "Synthetic target", 11, 12, int.MaxValue, DateTime.UnixEpoch.Ticks, Guid.NewGuid(), 1280, 720, true, lifetime.Token);
        var clock = new WebCaptureClock(new Clock());
        var attempts = 0;
        var unavailable = TargetSessionFrames.TryCreate(target, clock, (_, _) =>
        {
            attempts++;
            throw new InvalidOperationException();
        }, null);
        check(unavailable == null && attempts == 0, "wrong session cannot construct a texture provider");

        await using var fixture = new SyntheticObservation(ct);
        var factory = TargetFrameSource.Factory(AppContext.BaseDirectory, fixture.Approval);
        await using (var unapproved = factory(target, new WebCaptureClock()))
        {
            check(unapproved.Target == target && unapproved.Lost.CanBeCanceled, "inert production factory");
            check(!await unapproved.OpenAsync(ct) && await unapproved.ReadLatestAsync(ct) == null,
                "no approved review means no target connection");
            check(await unapproved.ReleaseAsync() && unapproved.Lost.IsCancellationRequested, "inert source released");
        }

        foreach (var mode in new[] { "late", "cancel", "failed", "idle", "opened" })
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var textures = new LateTexture();
            int created = 0, encoders = 0;
            await using var source = TargetSessionFrames.Create(target, clock, (_, _) => { created++; return textures; },
                _ => { encoders++; return mode == "failed" ? throw new InvalidOperationException() : new Encoder(); });
            var lost = source.Lost;
            check(!lost.IsCancellationRequested && created == 0 && encoders == 0, "inert before open " + mode);
            Task<bool>? draining = null;
            if (mode != "idle")
            {
                var opening = source.OpenAsync(stop.Token);
                await textures.Entered.Task.WaitAsync(ct);
                if (mode == "late")
                {
                    draining = source.ReleaseAsync();
                    check(!draining.IsCompleted && textures.Stop.IsCancellationRequested, "join late open before cleanup");
                }
                if (mode == "cancel") stop.Cancel();
                textures.Finish.TrySetResult(true);
                check(await opening.WaitAsync(ct) == (mode == "opened"), "late open cannot revive source " + mode);
            }
            check(await (draining ?? source.ReleaseAsync()).WaitAsync(ct) && await source.ReleaseAsync(), "release once " + mode);
            check(textures.Releases == created && created == (mode == "idle" ? 0 : 1) &&
                encoders == (mode is "failed" or "opened" ? 1 : 0), "no lost resources " + mode);
            check(lost.IsCancellationRequested && source.Lost == lost && !await source.OpenAsync(ct) &&
                await source.ReadLatestAsync(ct) == null, "post-release reads remain closed " + mode);
            await textures.DisposeAsync();
        }

        foreach (var mode in new[] { "token", "graphics", "generation", "frame", "size", "lost", "during-read" })
        {
            using var changed = new CancellationTokenSource();
            var frames = new EncodedSource(target, changed, clock, mode);
            var adapter = new ObservationCaptureSource(target, clock, frames);
            if (mode == "token") frames.Target = target with { Invalidated = changed.Token };
            if (mode == "graphics") frames.Target = target with { GraphicsInstance = Guid.NewGuid() };
            if (mode == "generation") frames.Target = target with { TargetGeneration = Guid.NewGuid() };
            var opened = await adapter.OpenAsync(ct);
            if (mode is "token" or "graphics" or "generation")
                check(!opened && !frames.Opened, "reject wrong source before opening " + mode);
            else
                check(opened && await adapter.ReadLatestAsync(ct) == null, "recheck encoded source " + mode);
            check(await adapter.ReleaseAsync() && frames.Releases == 1, "encoded source cleanup " + mode);
        }
    }

    private sealed class LateTexture : IWebCaptureTextureSource
    {
        private readonly CancellationTokenSource _lost = new();
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationToken Stop;
        internal int Releases;
        public CancellationToken Lost => _lost.Token;
        public Task<bool> OpenAsync(CancellationToken stopped)
        {
            Stop = stopped;
            Entered.TrySetResult();
            return Finish.Task;
        }
        public ValueTask<DedicatedWindowTexture?> ReadLatestAsync(CancellationToken stopped) => throw new InvalidOperationException();
        public Task<bool> ReleaseAsync() { Releases++; return Task.FromResult(true); }
        public ValueTask DisposeAsync() { _lost.Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class Encoder : IWebCaptureH264Encoder
    {
        public void RequestKeyFrame() { }
        public EncodedVideoFrame Encode(DedicatedWindowTexture texture, ulong sequence, bool idr) => throw new InvalidOperationException();
        public void Dispose() { }
    }

    private sealed class EncodedSource(DedicatedWindowCaptureRequest target, CancellationTokenSource lost,
        WebCaptureClock clock, string mode) : IWebCaptureFrameSource
    {
        internal bool Opened;
        internal int Releases;
        public DedicatedWindowCaptureRequest Target { get; set; } = target;
        public CancellationToken Lost => lost.Token;
        public Task<bool> OpenAsync(CancellationToken stopped) => Task.FromResult(Opened = true);
        public ValueTask<EncodedVideoFrame?> ReadLatestAsync(CancellationToken stopped)
        {
            if (mode == "during-read") Target = Target with { Hwnd = Target.Hwnd + 1 };
            if (mode == "lost") lost.Cancel();
            var sample = clock.Sample();
            return ValueTask.FromResult<EncodedVideoFrame?>(new(mode == "frame" ? Guid.NewGuid() : Target.TargetGeneration,
                1, sample.Ticks, sample.Microseconds, sample.Frequency, mode == "size" ? 640 : Target.Width, Target.Height,
                true, new byte[] { 0, 0, 1, 0x67, 1, 0, 0, 1, 0x68, 2, 0, 0, 1, 0x65, 3 }));
        }
        public Task<bool> ReleaseAsync() { Releases++; return Task.FromResult(true); }
        public async ValueTask DisposeAsync() => await ReleaseAsync();
    }
}
