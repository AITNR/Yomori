using System.Diagnostics;
using Yomori.Services;

// A competing process can only open an existing fixture lock. Never accept a data path.
static string Root(Guid id) => Path.Combine(Path.GetTempPath(), $"yomori-host-probe-{id:N}");
static FileStream Claim(Guid id, FileMode mode) => new(Path.Combine(Root(id), ".host.lock"),
    mode, FileAccess.ReadWrite, FileShare.None);

if (args is ["--contend", var raw] && Guid.TryParseExact(raw, "N", out var other))
{
    try { using var unexpected = Claim(other, FileMode.Open); return 2; }
    catch (IOException error) when ((error.HResult & 0xffff) == 32) { return 0; } // ERROR_SHARING_VIOLATION
}
if (args.Length != 0) return 3;

var id = Guid.NewGuid();
var root = Root(id);
if (Directory.Exists(root)) throw new IOException("Probe directory already exists");
Directory.CreateDirectory(root);
FailureLog.Configure(root, root);
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
var ct = deadline.Token;
try
{
    using var owner = Claim(id, FileMode.CreateNew);
    using (var rival = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
    {
        UseShellExecute = false, ArgumentList = { "--contend", id.ToString("N") }
    }) ?? throw new InvalidOperationException("Cannot check exclusive data ownership"))
    {
        await rival.WaitForExitAsync(ct);
        if (rival.ExitCode != 0) throw new InvalidOperationException("Concurrent owner was not rejected");
    }
    var calendar = new CalendarProbe(root);
    var host = new ProbeHost(calendar);
    // The first tick and the claim happen before a client process exists.
    var execution = calendar.TickAsync(replay: false, ct);
    try
    {
        var first = await Task.WhenAny(calendar.Started, execution).WaitAsync(ct);
        await first;
        await host.VisitAsync("wrong-version", ct);
        var running = await host.VisitAsync("detach", ct) ?? throw new InvalidDataException();
        var resumed = await host.VisitAsync("drop", ct) ?? throw new InvalidDataException();
        if (running is not { Status: "dispatched", Starts: 1, Finishes: 0 } ||
            string.IsNullOrEmpty(running.Claim) || execution.IsCompleted)
            throw new InvalidOperationException("The simulated executor did not survive client exit");
        CheckReattach(running, resumed, finished: false);
        calendar.CompleteExecutor(); // No client is connected when the task finishes.
        await execution.WaitAsync(ct);
        await calendar.TickAsync(replay: true, ct);
        var finished = await host.VisitAsync("detach", ct) ?? throw new InvalidDataException();
        CheckReattach(resumed, finished, finished: true);
    }
    finally
    {
        if (!execution.IsCompleted)
        {
            deadline.Cancel();
            try { await execution; } catch (Exception error) { Console.Error.WriteLine(error); }
        }
    }
    if (AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name is "Microsoft.WinUI" or "Yomori.App" or "Yomori"))
        throw new InvalidOperationException("Probe loaded the production frontend");
    Console.WriteLine("PASS isolated owner, timer, V2 claim, simulated execution, detach, drop, replay and reattach");
    return 0;
}
finally { Directory.Delete(root, recursive: true); }

static void CheckReattach(Snapshot before, Snapshot after, bool finished)
{
    var expected = before with
    {
        Status = finished ? "completed" : "dispatched", Finishes = finished ? 1 : 0,
        Mount = after.Mount, SimulatedFrame = after.SimulatedFrame
    };
    if (after != expected || after.Mount <= before.Mount || after.SimulatedFrame <= before.SimulatedFrame)
        throw new InvalidOperationException("Reattach did not preserve the run and replace its display lease");
}
