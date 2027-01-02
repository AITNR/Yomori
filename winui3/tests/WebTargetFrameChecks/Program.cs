using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Yomori.Host;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.WebBridge;
using Yomori.WebCapture;

// The three children are copies of this test apphost. No real window, screen, desktop
// configuration, agent, model, codec, media sender or non-local transport is accessed.
internal static partial class Checks
{
    private static int _count;
    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        _count++;
    }

    private static readonly string Server = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "server"));
    private static readonly string Bridge = Path.GetFullPath(Path.Combine(Server, "..", "webbridge", "Yomori.WebBridge.exe"));
    private static readonly string Host = Path.Combine(Server, "Yomori.Host.exe");

    private static async Task<int> Main(string[] args)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            var ct = stop.Token;
            if (args.Length == 0) await StageAsync(ct);
            else if (args is ["bridge"])
            {
                await RejectAsync(ct);
                foreach (var test in new[] { "normal", "failed-release", "idle-revoke", "blocked-read", "blocked-open",
                    "target-lost", "bad-window", "bad-clock", "refused", "replay", "cut", "oversize", "non-idr",
                    "slow-release", "factory-throw", "missing-receipt", "late-window-loss", "large-picture",
                    "stop-during-check", "race-stop" })
                {
                    await ScenarioAsync(test, ct);
                    Console.WriteLine("PASS " + test);
                }
                Console.WriteLine($"PASS WebTargetFrameChecks ({_count} checks, one Windows session)");
            }
            else if (args is [var role, var mode, var parent])
            {
                var binding = JsonSerializer.Deserialize<FrameBinding>((await Console.In.ReadLineAsync(ct))!)!;
                if (role == "controller") await ControllerAsync(mode, binding, int.Parse(parent), ct);
                else if (role == "selector") await SelectorAsync(mode, binding, int.Parse(parent), ct);
                else throw new ArgumentException();
            }
            else throw new ArgumentException();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"FAIL {string.Join(' ', args.Take(2))} {error.GetType().Name} " +
                (error is InvalidOperationException ? error.Message : "") + error.StackTrace);
            return 1;
        }
    }

    private static Process Start(string file, params string[] args)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(file)!, RedirectStandardInput = true, RedirectStandardOutput = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info)!;
    }

    private static async Task CloseAsync(Process process)
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
    }

    private static async Task StageAsync(CancellationToken ct)
    {
        var root = Directory.CreateTempSubdirectory("Yomori-FrameChecks-");
        string Stage(string name, string image)
        {
            var dir = root.CreateSubdirectory(name).FullName;
            var file = Path.Combine(dir, image);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "WebTargetFrameChecks.exe"), file);
            foreach (var pattern in new[] { "*.dll", "WebTargetFrameChecks.*.json" })
                foreach (var dep in Directory.EnumerateFiles(AppContext.BaseDirectory, pattern))
                    File.Copy(dep, Path.Combine(dir, Path.GetFileName(dep)));
            return file;
        }
        try
        {
            Stage("server", "Yomori.Host.exe");
            using var child = Start(Stage("webbridge", "Yomori.WebBridge.exe"), "bridge");
            try
            {
                while (await child.StandardOutput.ReadLineAsync(ct) is { } line) Console.WriteLine(line);
                await child.WaitForExitAsync(ct);
                Check(child.ExitCode == 0, "bridge checks");
            }
            finally { await CloseAsync(child); }
        }
        finally { root.Delete(recursive: true); }
    }

    private static FrameBinding Binding() => new(Guid.NewGuid(), Guid.NewGuid(), "fixture",
        new(Guid.NewGuid(), "Synthetic window", 640, 360, Guid.NewGuid(), 41, 42, 43, DateTime.UnixEpoch.Ticks));
    private static DedicatedWindowCaptureRequest Target(FrameBinding b, CancellationToken ct) =>
        new(b.Workspace, b.Epoch, b.Window.GraphicsInstance, b.Channel, b.Window.Title, b.Window.Hwnd,
            b.Window.ProcessId, b.Window.SessionId, b.Window.ProcessCreatedUtcTicks, b.Window.TargetGeneration,
            b.Window.Width, b.Window.Height, true, ct);
    private static LanObservationReview Review(FrameBinding b) => new(Guid.NewGuid(), Guid.NewGuid(), "Test viewer",
        Guid.NewGuid(), b.Workspace, b.Epoch, b.Channel, b.Window.TargetGeneration, b.Window.Title, DateTimeOffset.UtcNow.AddSeconds(24));

    private static async Task ControllerAsync(string mode, FrameBinding binding, int bridgePid, CancellationToken ct)
    {
        using var bridge = LocalPipe.Listen(binding.BridgeName(Server));
        Console.WriteLine("ready");
        int selectorPid = int.Parse((await Console.In.ReadLineAsync(ct))!);
        await bridge.WaitForConnectionAsync(ct);
        Check(WebTaskWire.Verify(bridge, Bridge) == bridgePid, "Bridge PID and suite");
        var open = await WebTaskWire.ReadAsync<FrameOpen>(bridge, ct);
        Check(open.Matches(Environment.ProcessId, bridgePid, binding), "exact open");
        using var selector = await SelectionProcess.ConnectAsync(binding.SelectorName, ct);
        using var self = Process.GetCurrentProcess();
        Check(LocalPipe.Verify(selector, Host) == selectorPid &&
            SelectionProcess.PeerPid(selector, self.SessionId) == selectorPid, "selector PID, session and suite");
        if (mode == "bad-window") open = open with { Binding = binding with { Window = binding.Window with { Hwnd = 51 } } };
        await ControllerFramePermit.RelayAsync(bridge, selector, open, ct);
    }

    private static async Task SelectorAsync(string mode, FrameBinding binding, int controllerPid, CancellationToken ct)
    {
        using var pipe = LocalPipe.Listen(binding.SelectorName);
        Console.WriteLine("ready");
        await pipe.WaitForConnectionAsync(ct);
        using var self = Process.GetCurrentProcess();
        Check(LocalPipe.Verify(pipe, Host) == controllerPid &&
            SelectionProcess.PeerPid(pipe, self.SessionId) == controllerPid, "controller PID, session and suite");
        // Real production policy must reject this same-account, same-session simulation.
        try
        {
            await TargetFramePipe.RunAsync(controllerPid, new(Target(binding, ct), _ => new(true)),
                (_, _) => throw new InvalidOperationException("same session factory"), ct);
            throw new InvalidOperationException("same session");
        }
        catch (UnauthorizedAccessException) { }
        if (mode == "missing-receipt")
        {
            await WebTaskWire.ReadAsync<FrameOpen>(pipe, ct);
            await pipe.WriteAsync(new byte[] { FrameHeader.Opened }, ct);
            Check(await FrameHeader.ByteAsync(pipe, ct) == FrameHeader.Stop, "stop requested");
            await pipe.WriteAsync(new byte[] { FrameHeader.Stopping }, ct);
            return;
        }
        if (mode is "cut" or "oversize")
        {
            await WebTaskWire.ReadAsync<FrameOpen>(pipe, ct);
            await pipe.WriteAsync(new byte[] { FrameHeader.Opened }, ct);
            Check(await FrameHeader.ByteAsync(pipe, ct) == FrameHeader.Next, "pull");
            var bytes = new byte[FrameHeader.Size + 1];
            bytes[0] = FrameHeader.Picture;
            new FrameHeader(binding.Window.TargetGeneration, 1, Stopwatch.GetTimestamp(), Stopwatch.Frequency,
                640, 360, true, mode == "cut" ? 128 : FrameHeader.MaxBytes + 1).Write(bytes.AsSpan(1));
            await pipe.WriteAsync(bytes, ct);
            return;
        }
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var target = Target(binding, lost.Token);
        SyntheticFrames? frames = null;
        int checkedWindow = 0;
        bool pickerRetired = false;
        async ValueTask<bool> RecheckAsync(CancellationToken check)
        {
            checkedWindow++;
            if (mode is "stop-during-check" or "race-stop" && checkedWindow == 5)
            {
                Console.WriteLine("checking");
                pickerRetired = await Console.In.ReadLineAsync(ct) != "resume" || check.IsCancellationRequested;
            }
            return mode != "refused" && (mode != "late-window-loss" || checkedWindow < 5);
        }
        await TargetFramePipe.ServeAsync(pipe, controllerPid, new(target, RecheckAsync),
            (t, clock) => mode == "factory-throw" ? throw new InvalidOperationException() :
                frames = new SyntheticFrames(t, clock, mode), ct);
        if (mode is "bad-window" or "refused" or "factory-throw") Check(frames == null, "constructed before evidence");
        else
        {
            Check(!pickerRetired, "normal stop must not invalidate picker");
            Check(frames?.Releases == 1, "release exactly once");
            if (mode == "normal") Check(checkedWindow >= 7 && frames!.Reads == 2, "rechecks and pull only");
        }
    }
}
