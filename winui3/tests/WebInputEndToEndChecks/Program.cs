using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using Yomori.Lan;
using Yomori.Transport;

internal static partial class Checks
{
    private const string Local = "192.168.10.5", Peer = "192.168.10.6", ChannelId = "live";
    private static readonly string Server = Image("../server");
    private static readonly string BridgeImage = Image("../webbridge/Yomori.WebBridge.exe");
    private static readonly string WebImage = Image("../web/Yomori.Web.exe");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static int _checks;

    // These steps synchronize the fixture only. Every gesture and release must travel
    // through the production WSS and input pipes, never over the test control channel.
    private sealed record Step(string Name, int Advance = 0, Guid Operation = default, uint Stamp = 0, int WebChecks = 0);
    private sealed record Probe(Step Step, FrameReview? Review = null, FrameHeader? Frame = null);
    private sealed record Session(string Cookie)
    {
        public override string ToString() => nameof(Session);
    }
    private sealed record Scene(ObservationHostWindow Window, Guid Binding);
    private sealed record Run(string Scenario, Guid Workspace, Guid Epoch)
    {
        internal LanEndpointOptions Options => new(Workspace, Epoch, "fixture", Guid.Empty, Local, 24, 8443, "fixture");
        internal string Control(string name) => ObservationWire.Name(Workspace, Server) + ".EndToEnd." + name;
        internal ProcessStartInfo Start(string image, string role) => new(image)
        {
            UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(image)!, CreateNoWindow = true,
            ArgumentList = { role, Scenario, Workspace.ToString(), Epoch.ToString(), Environment.ProcessId.ToString() }
        };
    }

    // Bridge and Host advance together at frame boundaries. Keep the real counter
    // frequency required by FrameHeader, without relying on 350 ms wall-clock races.
    private sealed class Clock : TimeProvider
    {
        private readonly TestClock _clock = new();
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
        public override long GetTimestamp() => _clock.GetTimestamp() * Stopwatch.Frequency / 1000;
        public override DateTimeOffset GetUtcNow() => _start.AddMilliseconds(_clock.GetTimestamp() - 1000);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _clock.CreateTimer(callback, state, dueTime, period);
        internal void Advance(int ms) => _clock.Advance(ms);
    }

    private static string Image(string path) => Path.GetFullPath(path, AppContext.BaseDirectory);
    private static Process StartChild(ProcessStartInfo start)
    {
        // Hidden console processes otherwise drop the failing assertion and source line.
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        var child = Process.Start(start) ?? throw new InvalidOperationException();
        child.OutputDataReceived += (_, e) => { if (e.Data != null) Console.WriteLine(e.Data); };
        child.ErrorDataReceived += (_, e) => { if (e.Data != null) Console.Error.WriteLine(e.Data); };
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();
        return child;
    }

    private static NamedPipeClientStream Connect(string name) => new(".", name, PipeDirection.InOut,
        PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
    private static async Task AcceptAsync(NamedPipeServerStream pipe, Process child, CancellationToken ct)
    {
        var connected = pipe.WaitForConnectionAsync(ct);
        Check(await Task.WhenAny(connected, child.WaitForExitAsync(ct)) == connected, "fixture child started");
        await connected;
    }
    private static async Task UntilAsync(Func<bool> ready, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Timeout);
        while (!ready()) await Task.Delay(2, limit.Token);
    }
    private static void Check(bool ok, string name)
    {
        if (!ok)
        {
            Console.Error.WriteLine("FAIL " + name);
            throw new InvalidOperationException();
        }
        Interlocked.Increment(ref _checks);
    }

    private static async Task<int> Main(string[] args)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(args.Length == 0 ? 120 : 35));
        var ct = deadline.Token;
        try
        {
            if (args.Length == 0)
            {
                foreach (var scenario in new[] { "disconnect", "revoke", "unknown" })
                {
                    var run = new Run(scenario, Guid.NewGuid(), Guid.NewGuid());
                    var start = run.Start(Image("input fixture/server/Yomori.Host.exe"), "--host");
                    using var host = StartChild(start);
                    await host.WaitForExitAsync(ct);
                    Check(host.ExitCode == 0, scenario);
                    Console.WriteLine("PASS " + scenario);
                }
                Console.WriteLine("PASS WebInputEndToEndChecks (in-memory WSS, local IPC, recording input port only)");
                return 0;
            }
            if (args is not [var role, var name, var workspace, var epoch, var parent]) return 2;
            var test = new Run(name, Guid.Parse(workspace), Guid.Parse(epoch));
            switch (role)
            {
                case "--host": await HostAsync(test, ct); break;
                case "--bridge": await BridgeAsync(test, int.Parse(parent), ct); break;
                case "--web": await WebAsync(test, int.Parse(parent), ct); break;
                default: return 2;
            }
            Console.WriteLine($"{role}: {_checks} checks");
            return 0;
        }
        catch (Exception ex)
        {
            // Never include the pairing cookie, SDP, command line or wire payload in diagnostics.
            var frames = new StackTrace(ex, true).GetFrames().Where(f => f.GetMethod()?.Module == typeof(Checks).Module);
            Console.Error.WriteLine($"FAIL {ex.GetType().Name} after {_checks} checks " +
                string.Join(",", frames.Select(f => Path.GetFileName(f.GetFileName()) + ":" + f.GetFileLineNumber())));
            return 1;
        }
    }
}
