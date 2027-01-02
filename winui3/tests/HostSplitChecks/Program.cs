using System.Diagnostics;
using Yomori.Services;

Console.OutputEncoding = new System.Text.UTF8Encoding(false);

// A competing process can only open an existing fixture lock. Never accept a data path.
static string Root(Guid id) => Path.Combine(Path.GetTempPath(), $"yomori-host-probe-{id:N}");
static FileStream Claim(Guid id, FileMode mode) => new(Path.Combine(Root(id), ".host.lock"),
    mode, FileAccess.ReadWrite, FileShare.None);

if (args is ["--contend", var raw] && Guid.TryParseExact(raw, "N", out var other))
{
    try { using var unexpected = Claim(other, FileMode.Open); return 2; }
    catch (IOException error) when ((error.HResult & 0xffff) == 32) { return 0; } // ERROR_SHARING_VIOLATION
}
if (args is ["--media", var name, var pid] && Guid.TryParseExact(name, "N", out var mediaId) &&
    int.TryParse(pid, out var ownerPid) && ownerPid > 0)
{
    await MediaProbe.RunChildAsync(mediaId, ownerPid);
    return 0;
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
    HeldGestureProbe.Run();
    await CalendarBoundaryProbe.RunAsync(root);
    var calendar = new CalendarProbe(root);
    await using var media = new MediaProbe();
    await media.ConnectAsync(ct);
    var host = new ProbeHost(calendar, media);
    var notices = new NoticeProbe(root, "notifications.json");
    // The first tick and the claim happen before a client process exists.
    var execution = calendar.TickAsync(replay: false, ct);
    try
    {
        var first = await Task.WhenAny(calendar.Started, execution).WaitAsync(ct);
        await first;
        await TrayProbe.RunAsync(tray =>
        {
            var initial = notices.Read(0);
            tray.Wait(host.VisitAsync("wrong-version", initial, ct));
            var running = Visit("detach", initial);
            tray.CheckCallback();
            var resumed = Visit("drop", initial);
            if (running is not { Status: "dispatched", Starts: 1, Finishes: 0 } ||
                string.IsNullOrEmpty(running.Claim) || execution.IsCompleted)
                throw new InvalidOperationException("The simulated executor did not survive client exit");
            CheckReattach(running, resumed, initial, finished: false);
            tray.CheckCallback(recreate: true);
            calendar.CompleteExecutor(); // No client is connected when the task finishes.
            tray.Wait(execution);
            notices.Complete(running.Batch, running.Claim);
            var settled = notices.Read(3);
            if (settled.PreviousId != initial.PreviousId) throw new InvalidOperationException("Lost read history");
            tray.Wait(calendar.TickAsync(replay: true, ct));
            var finished = Visit("drop", settled);
            CheckReattach(resumed, finished, settled, finished: true);
            notices.Complete(running.Batch, running.Claim); // Delayed duplicate after client loss.
            CheckReattach(finished, Visit("detach", settled), settled, finished: true);
            NoticeProbe.CheckSwitches(root);

            Snapshot Visit(string action, NoticeHistory expected)
            {
                var history = notices.Read(expected.Unread);
                if (history != expected) throw new InvalidOperationException("Notification IDs changed");
                var visit = host.VisitAsync(action, history, ct);
                tray.Wait(visit);
                if (notices.Read(expected.Unread) != history) throw new InvalidOperationException("Client mutated history");
                return visit.GetAwaiter().GetResult() ?? throw new InvalidDataException();
            }
        }, ct);
    }
    finally
    {
        if (!execution.IsCompleted)
        {
            deadline.Cancel();
            try { await execution; } catch (Exception error) { Console.Error.WriteLine(error); }
        }
    }
    await media.VerifyShutdownAsync(ct);
    await using (var failingMedia = new MediaProbe())
    {
        await failingMedia.ConnectAsync(ct);
        var failedHost = new ProbeHost(calendar, failingMedia);
        var original = calendar.ReadRun();
        var settled = notices.Read(3);
        await failedHost.VisitAsync("media-exit", settled, ct);
        await failedHost.VisitAsync("blocked", settled, ct);
        if (calendar.ReadRun() != original || notices.Read(3) != settled)
            throw new InvalidOperationException("Failed media release changed settlement");
    }
    DisplayProbe.CheckReleaseBarriers();
    await CalendarProbe.CheckRepeatedTicksAsync(root, ct);
    await ControlProbe.CheckAsync(root, ct);
    if (AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name is "Microsoft.WinUI" or "Yomori.App" or "Yomori"))
        throw new InvalidOperationException("Probe loaded the production frontend");
    Console.WriteLine("PASS isolated owner, timer, V2 claim, simulated execution, detach, drop, replay and reattach");
    return 0;
}
finally { Directory.Delete(root, recursive: true); }

static void CheckReattach(Snapshot before, Snapshot after, NoticeHistory history, bool finished)
{
    var expected = before with
    {
        Status = finished ? "completed" : "dispatched", Finishes = finished ? 1 : 0,
        Mount = after.Mount, SimulatedFrame = after.SimulatedFrame, History = history
    };
    if (after != expected || after.Mount <= before.Mount || after.SimulatedFrame <= before.SimulatedFrame)
        throw new InvalidOperationException("Reattach did not preserve the run and replace its display lease");
}
