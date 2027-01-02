using System.Text.Json;
using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Host;
using Yomori.Transport;
using static Yomori.Transport.InputHostSignal;

// This executable has no real agent, process, HWND, foreground API or input implementation.
internal static class Program
{
    private static int _count;
    private static void Check(bool passed, string label)
    {
        if (!passed) throw new InvalidOperationException(label);
        _count++;
    }

    private sealed class Clock : TimeProvider
    {
        internal long Now = 10000;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    private sealed class Fixture : IWebObservationSelectionSource, IWebInputEndpoint, IDisposable
    {
        internal readonly Clock Time = new();
        internal readonly CancellationTokenSource WindowLost = new(), EvidenceLost = new(), Lost = new();
        internal readonly SemaphoreSlim Gate = new(1);
        internal readonly WebInputPeer Peer;
        internal readonly WebInputCoordinator Host;
        internal readonly InputHostSource Source = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "alpha", Guid.NewGuid());
        internal SelectedObservationWindow Window;
        internal WebInputViewer Viewer;
        internal WebInputEvidence Evidence;
        internal readonly WebInputSelections Selection;
        internal readonly ObservationClaim Claim;
        internal readonly List<WebInputDelivery> Sends = [];
        internal readonly HashSet<Guid> Used = [];
        internal Guid Operation = Guid.NewGuid(), Proof;
        internal Guid? Occupation;
        internal bool Busy, Marked, Verified, Ambiguous;
        internal int ViewerPid = 101, Pulses, Verifications;
        internal long ViewerCreated = 120;
        internal InputHostIntent Intent = new(2, 0, false);
        internal InputHostFrame Frame;
        internal Func<WebInputDelivery, Task<bool>> Delivery = _ => Task.FromResult(true);
        public bool Available { get; set; } = true;

        internal Fixture()
        {
            Peer = new(202, Lost.Token);
            var generation = Guid.NewGuid();
            var display = new ObservationDisplay(Source.Workspace, Source.Epoch, Source.Channel, "config", Guid.NewGuid(),
                Guid.NewGuid(), 9, 1920, 1080, ViewerPid, generation.ToString("N"), 77);
            Window = new(display, ViewerCreated, Guid.NewGuid(), Guid.NewGuid(), 55, 303, 45, "合成窗口", 800, 600, true, WindowLost.Token, 404);
            Viewer = new("HOST", "TEST", generation, 11, Guid.NewGuid());
            Evidence = new(Window, Source.TargetGeneration, Peer.Pid, Guid.NewGuid(), Source.DeviceId, Source.ConnectionId,
                new(12, 144, -1200, -480, 800, 600, -1192, -448, 784, 560), true, true, EvidenceLost.Token);
            Frame = new(Guid.NewGuid(), 1, Time.Now, Time.Now);
            Selection = new(this);
            Claim = Selection.Claim(Window)!;
            Host = new(Gate, Time, this, Selection, (w, operation) => Busy || Occupation != operation ||
                ViewerPid != w.Display.ViewerPid || ViewerCreated != w.ViewerCreatedUtcTicks ? null : Viewer,
                op => Occupation == null && Used.Add(op) && (Occupation = op) == op,
                op => op == Occupation && !Marked && (Marked = true), (op, released) =>
                {
                    if (Occupation != op) return false;
                    if (released) { Occupation = null; Marked = false; }
                    return true;
                });
        }

        public IReadOnlyList<SelectedObservationWindow> ReadSelected() => Ambiguous ? [Window, Window] : [Window];
        ObservationClaim? IWebObservationSelectionSource.Claim(SelectedObservationWindow _) => new(Source.TargetGeneration, null);
        public WebInputEvidence? Inspect(SelectedObservationWindow w, Guid generation) => Evidence;
        public Task<bool> SendAsync(WebInputDelivery delivery, CancellationToken stopped)
        {
            Sends.Add(delivery);
            Check(Gate.CurrentCount == 0 && Marked, "record under gate before attempted delivery");
            return Delivery(delivery);
        }
        public Task<bool> PulseAsync(WebInputVerification original, InputHostFrame frame, CancellationToken stopped)
        {
            Pulses++;
            return Task.FromResult(original == Sends.First().Original && frame == Frame);
        }
        public Task<bool> VerifyReleasedAsync(WebInputVerification original, CancellationToken stopped)
        {
            Verifications++;
            return Task.FromResult(Verified && original == Sends.First().Original);
        }
        internal InputHostCall Call(string action, InputHostSignal? signal = null) => new(Guid.NewGuid(), action, Source,
            action == "inspect" ? default : Operation, action == "inspect" ? default : Proof,
            action is "approve" or "submit" or "release" ? Intent : null, signal,
            action is "occupy" or "approve" or "submit" or "pulse" ? Frame : null);
        internal async Task<bool> Run(string action, InputHostSignal? signal = null) =>
            (await Host.CallAsync(Peer, Call(action, signal))).Ok;
        internal async Task Occupy()
        {
            var result = await Host.CallAsync(Peer, Call("inspect"));
            Check(result is { Ok: true, Target.ViewerWindow: 11 }, "inspect exact foreground window");
            Proof = result.Target!.Proof;
            Check(await Run("occupy") && Occupation == Operation && !Marked, "pending reservation without press");
        }
        internal async Task Approve()
        {
            await Occupy();
            Check(await Run("approve"), "approve");
        }
        internal void Next(int ms = 10)
        {
            Time.Now += ms;
            Frame = new(Frame.ObservationId, Frame.Sequence + 1, Time.Now, Time.Now);
        }
        internal async Task<bool> Local()
        {
            await Gate.WaitAsync();
            try { return await Host.TakeOverLockedAsync(); }
            finally { Gate.Release(); }
        }
        public void Dispose()
        {
            Claim.Dispose();
            Gate.Dispose();
            WindowLost.Dispose();
            EvidenceLost.Dispose();
            Lost.Dispose();
        }
    }

    private static async Task Main()
    {
        await Identity();
        await Sequencing();
        await Release();
        await Races();
        await Timing();
        await Pipe();
        Geometry();
        Restart();
        await HostRestart();
        Console.WriteLine($"WebInputHostChecks PASS {_count} isolated checks");
    }

    private static async Task Identity()
    {
        using (var f = new Fixture())
        {
            f.Available = false;
            Check(!await f.Run("inspect"), "endpoint absent");
            f.Available = true;
            f.Busy = true;
            Check(!await f.Run("inspect"), "other input or task");
            f.Busy = false;
            f.Occupation = f.Operation;
            Check(!await f.Run("inspect"), "same operation number owned by local path");
            f.Occupation = null;
            f.Claim.Dispose();
            Check(!await f.Run("inspect"), "W4 not claimed");
        }
        foreach (Action<Fixture> mutate in new Action<Fixture>[]
        {
            f => f.Viewer = f.Viewer with { Window = 22 }, f => f.ViewerPid++, f => f.ViewerCreated++,
            f => f.Viewer = f.Viewer with { Generation = Guid.NewGuid() }, f => f.Viewer = f.Viewer with { Lease = Guid.NewGuid() },
            f => f.Viewer = f.Viewer with { Account = "OTHER" }, f => f.Ambiguous = true, f => f.Busy = true,
            f => f.Claim.Dispose(), f => f.WindowLost.Cancel(), f => f.EvidenceLost.Cancel(),
            f => f.Window = f.Window with { Hwnd = 99 }, f => f.Window = f.Window with { ProcessCreatedUtcTicks = 123 },
            f => f.Window = f.Window with { WindowGeneration = Guid.NewGuid() },
            f => f.Window = f.Window with { Display = f.Window.Display with { Binding = Guid.NewGuid() } },
            f => f.Window = f.Window with { Display = f.Window.Display with { SessionId = 42 } },
            f => f.Evidence = f.Evidence with { BridgePid = 33 }, f => f.Evidence = f.Evidence with { ReviewId = Guid.NewGuid() },
            f => f.Evidence = f.Evidence with { DeviceId = Guid.NewGuid() }, f => f.Evidence = f.Evidence with { ConnectionId = Guid.NewGuid() },
            f => f.Evidence = f.Evidence with { UniqueForeground = false }, f => f.Evidence = f.Evidence with { Unlocked = false },
            f => f.Evidence = f.Evidence with { Surface = f.Evidence.Surface with { Dpi = 120 } },
            f => f.Evidence = f.Evidence with { Surface = f.Evidence.Surface with { ClientLeft = -1193 } }
        })
        {
            using var f = new Fixture();
            await f.Occupy();
            mutate(f);
            Check(!await f.Run("approve") && f.Sends.Count == 0 && !f.Host.Occupied, "changed evidence while pending");
        }
        Check(WebInputViewer.Conflicts("TEST", 2, "test@local", 4), "account alias");
        Check(WebInputViewer.Conflicts("TEST", 2, "OTHER", 2), "session alias");
        Check(!WebInputViewer.Conflicts("TEST", 2, "OTHER", 4), "separate target");
    }

    private static async Task Sequencing()
    {
        using var f = new Fixture();
        await f.Occupy();
        Check(!await f.Run("submit", new(1, Down, 8, 32)), "no unapproved action");
        var old = f.Call("vacate");
        Check(await f.Local() && !f.Marked && f.Sends.Count == 0, "cancel pending");
        f.Operation = Guid.NewGuid();
        await f.Occupy();
        Check(!(await f.Host.CallAsync(f.Peer, old)).Ok && f.Host.Occupied, "late stop");
        var foreign = new WebInputPeer(f.Peer.Pid, f.Peer.Lost);
        Check(!(await f.Host.CallAsync(foreign, f.Call("vacate"))).Ok, "same PID new pipe");
        await f.Host.DisconnectAsync(foreign);
        Check(f.Host.Occupied, "other disconnect");
        Check(!(await f.Host.CallAsync(f.Peer, f.Call("vacate") with { Source = f.Source with { DeviceId = Guid.NewGuid() } })).Ok,
            "same operation different source");
        f.Next(3000);
        Check(await f.Run("approve") && !await f.Run("approve"), "approval one-shot after new frame");
        f.Next(3000);
        Check(!await f.Run("submit", new(2, Down, 8, 32)), "gap");
        Check(!await f.Run("submit", new(1, Down, 9, 20)), "title");
        Check(!await f.Run("submit", new(1, Down, 0, 35)) && f.Sends.Count == 0, "border");
        Check(await f.Run("submit", new(1, Down, 8, 32)) && f.Sends[0].Signal == new InputHostSignal(1, Down, 0, 0), "physical origin");
        Check(!await f.Run("submit", new(1, Down, 8, 32)), "duplicate");
        Check(!await f.Run("pulse"), "no reused pulse");
        f.Next();
        Check(await f.Run("pulse") && f.Pulses == 1, "stationary update");
        f.Next();
        Check(await f.Run("submit", new(2, Move, 791, 591)), "move");
        Check(!await f.Run("release", new(3, ShiftUp, 791, 591)), "wrong release order");
        Check(await f.Run("release", new(3, Up, 791, 591)), "release receipt");
        Check(await f.Run("vacate") && !f.Marked && f.Sends.Count == 3, "vacate receipt");
    }

    private static async Task Release()
    {
        using (var f = new Fixture())
        {
            f.Intent = new(1, 65, true);
            await f.Approve();
            Check(await f.Run("submit", new(1, ShiftDown, 0, 0)), "modifier");
            Check(await f.Run("submit", new(2, Down, 0, 0)), "key");
            f.Time.Now += 350;
            await f.Host.CheckAsync();
            await f.Host.CheckAsync();
            Check(!f.Host.Occupied && f.Sends.Select(s => s.Signal.Kind).SequenceEqual([ShiftDown, Down, Up, ShiftUp]), "reverse once");
            Check(await f.Run("release", new(3, Up, 0, 0)) && await f.Run("release", new(4, ShiftUp, 0, 0)) &&
                await f.Run("vacate") && f.Sends.Count == 4, "late release acknowledges recorded success only");
        }
        using (var f = new Fixture())
        {
            await f.Approve();
            Check(await f.Run("submit", new(1, Down, 10, 40)), "press");
            f.Delivery = _ => Task.FromResult(false);
            Check(!await f.Local() && f.Host.Occupied && f.Marked, "unknown blocks local");
            Check(!await f.Run("vacate") && !await f.Run("verify") && f.Host.Occupied, "failed verify");
            f.Verified = true;
            Check(await f.Run("verify") && f.Host.Occupied && await f.Run("vacate") && !f.Host.Occupied, "original verify");
            Check(f.Sends.Count == 2, "no repeated release");
        }
        using (var f = new Fixture())
        {
            await f.Approve();
            Check(await f.Run("submit", new(1, Down, 10, 40)), "press before W4 loss");
            f.EvidenceLost.Cancel();
            f.Delivery = _ => Task.FromResult(false);
            await f.Host.CheckAsync();
            f.Verified = true;
            Check(!await f.Run("verify") && f.Verifications == 0 && f.Host.Occupied && !await f.Local(), "no substitute verifier");
        }
        using (var f = new Fixture())
        {
            await f.Approve();
            f.Next(60000);
            Check(!await f.Run("submit", new(1, Down, 10, 40)) && f.Sends.Count == 0, "60 second lifetime");
        }
    }

    private static async Task Races()
    {
        using var f = new Fixture();
        await f.Approve();
        var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var up = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Delivery = d => d.Signal.Kind == Down ? ack.Task : up.Task;
        var send = f.Run("submit", new(1, Down, 10, 40));
        Check(!await f.Run("submit", new(1, Down, 10, 40)), "no queued sends");
        var takeover = f.Local();
        var stop = f.Run("vacate");
        Check(!takeover.IsCompleted && !stop.IsCompleted && f.Host.Occupied, "both join receipt");
        ack.SetResult(true);
        Check(!await send && f.Host.Occupied && !takeover.IsCompleted, "late receipt cannot grant");
        up.SetResult(true);
        Check(await takeover && await stop && !f.Host.Occupied && f.Sends.Count == 2, "one release before takeover");
    }

    private static async Task Pipe()
    {
        using var f = new Fixture();
        await f.Approve();
        Check(await f.Run("submit", new(1, Down, 10, 40)), "disconnect press");
        using var stream = new MemoryStream();
        try { await WebInputHostPipe.ServeAsync(stream, f.Host, f.Peer); }
        catch (IOException) { }
        Check(!f.Host.Occupied && f.Sends[^1].Signal.Kind == Up, "EOF releases");
        Check(!(f.Call("inspect") with { Operation = f.Operation }).Valid(), "wire shape");
        Check(!(f.Call("inspect") with { Intent = f.Intent }).Valid() && !(f.Call("approve") with { Intent = null }).Valid(), "narrow wire");
        Check(!f.Call("manual-input").Valid() && !f.Call("start").Valid(), "no generic roles");
        Check(WebInputHostWire.Role != WebObservationHostWire.Role && WebInputHostWire.Role != WebTaskWire.Role,
            "distinct roles");
        using var wire = new MemoryStream();
        var valid = f.Call("submit", new(1, Down, 9, 41));
        await LocalPipe.WriteAsync(wire, valid, default);
        wire.Position = 0;
        Check(await WebTaskWire.ReadAsync<InputHostCall>(wire, default) == valid, "ordered wire round trip");
        wire.SetLength(0);
        await LocalPipe.WriteAsync(wire, new { valid.Id, valid.Action, valid.Source, Hwnd = 55 }, default);
        wire.Position = 0;
        try { await WebTaskWire.ReadAsync<InputHostCall>(wire, default); Check(false, "extra hwnd accepted"); }
        catch (JsonException) { Check(true, "foreign target rejected"); }
    }

    private static async Task Timing()
    {
        using (var f = new Fixture())
        {
            await f.Approve();
            f.Time.Now += 350;
            Check(!await f.Run("submit", new(1, Down, 8, 32)) && f.Sends.Count == 0, "stale press");
            f.Next();
            var frame = f.Frame;
            f.Frame = frame with { SentAt = f.Time.Now + 1 };
            Check(!await f.Run("submit", new(1, Down, 8, 32)), "future frame");
            f.Frame = frame with { ObservationId = Guid.NewGuid() };
            Check(!await f.Run("submit", new(1, Down, 8, 32)), "wrong observation");
            f.Frame = frame;
            Check(await f.Run("submit", new(1, Down, 8, 32)), "fresh press");
            for (int i = 0; i < 29; i++)
            {
                f.Next(200);
                Check(await f.Run("pulse"), "held fresh pulse");
            }
            f.Next(200);
            Check(!await f.Run("pulse") && !f.Host.Occupied && f.Sends.Count == 2, "hard hold deadline");
        }
        using (var f = new Fixture())
        {
            f.Intent = new(4, 0, false);
            await f.Approve();
            Check(!await f.Run("submit", new(1, Down, 10, 40)), "no mode change");
            Check(!await f.Run("submit", new(1, Relative, -2049, 9)), "relative bound");
            Check(await f.Run("submit", new(1, Relative, -2048, 9)), "explicit relative");
            Check(!await f.Run("submit", new(2, Relative, 8, 9)) && await f.Run("vacate") && f.Sends.Count == 1, "single relative");
        }
        using (var f = new Fixture())
        {
            await f.Approve();
            f.Delivery = d => { if (d.Signal.Kind == Down) f.Viewer = f.Viewer with { Window = 99 }; return Task.FromResult(true); };
            Check(!await f.Run("submit", new(1, Down, 10, 40)) && f.Sends.Count == 2 &&
                f.Sends[1].Original.Target.ViewerWindow == 11, "foreground changed during send");
        }
        using (var f = new Fixture())
        {
            await f.Approve();
            f.Delivery = d => Task.FromResult(d.Signal.Kind == Up);
            Check(!await f.Run("submit", new(1, Down, 10, 40)) && f.Host.Occupied && f.Marked &&
                f.Sends.Count == 2 && !await f.Local(), "delivery unknown even with release");
        }
    }

    private static void Geometry()
    {
        foreach (int dpi in new[] { 96, 120, 144, 192 })
        {
            var s = new InputHostSurface(22, dpi, -2100, -980, 800, 600, -2092, -948, 784, 560);
            Check(s.TryClient(8, 32, out var x, out var y) && x == 0 && y == 0, "negative origin");
            Check(s.TryClient(791, 591, out x, out y) && x == 783 && y == 559, "DPI once");
            Check(!s.TryClient(7, 32, out _, out _) && !s.TryClient(8, 31, out _, out _), "non-client");
            Check(!s.TryClient(792, 591, out _, out _) && !s.TryClient(791, 592, out _, out _), "edges");
            Check(!s.TryClient(int.MinValue, int.MaxValue, out _, out _) && !(s with { Left = int.MaxValue }).Valid, "overflow");
        }
    }

    private static void Restart()
    {
        var dir = Directory.CreateTempSubdirectory("Yomori-WebInputHostChecks-");
        try
        {
            var first = new WebInputHold(dir.FullName);
            var id = Guid.NewGuid();
            Check(!first.Frozen && first.Mark(id), "durable marker");
            var file = dir.GetFiles().Single();
            using var doc = JsonDocument.Parse(File.ReadAllText(file.FullName));
            Check(doc.RootElement.EnumerateObject().Single().Value.GetGuid() == id, "marker redaction");
            var second = new WebInputHold(dir.FullName);
            Check(second.Frozen && !second.Mark(Guid.NewGuid()) && !second.Clear(id), "restart cannot evict");
            Check(!first.Clear(Guid.NewGuid()) && first.Clear(id), "only original after proof");
        }
        finally { foreach (var file in dir.GetFiles()) file.Delete(); dir.Delete(); }
    }

    private static async Task HostRestart()
    {
        var id = Guid.NewGuid();
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Yomori", "HostWorkspaces", id.ToString("N"));
        if (Directory.Exists(root)) throw new InvalidOperationException("workspace collision");
        try
        {
            using (var w = new Workspace(id))
            {
                Check(w.Root == root, "isolated root");
                Check(new WebInputHold(root).Mark(Guid.NewGuid()), "crash marker");
            }
            using var workspace = new Workspace(id);
            using var state = new HostState(workspace, false, TimeProvider.System, null, false, false);
            Task<Reply> Dispatch(Command command, bool web = false) =>
                state.DispatchAsync(new(Guid.NewGuid(), state.Epoch, command), 1, default, web);
            Check((await Dispatch(new("snapshot"))).Snapshot is { Maintenance: false, Unresolved: null,
                Warning: WebInputHold.Warning, AllowInput: false }, "no general hold after restart");
            Check((await Dispatch(new("settings", Guid.NewGuid(), 0, Enabled: false))).Error == null,
                "unrelated setting allowed");
            Check((await Dispatch(new("snapshot"), true)).Snapshot is { Settings.Notifications: false }, "readonly still works");
            Check((await Dispatch(new("web-input", Guid.NewGuid()), true)).Error?.Code == "denied", "readonly role rejects input");
            Check((await Dispatch(new("web-input", Guid.NewGuid()))).Error?.Code == "unsupported", "no generic dispatch route");
            Check((await Dispatch(new("grant-replay"))).Error?.Code == "busy", "replay gate frozen");
            Check((await Dispatch(new("control.live"))).Error != null, "live control gate frozen");
            Check(state.ListenWebInputAsync(id, default).IsCompletedSuccessfully && state.ObservationTargets() == null,
                "no default endpoint");
            Check(new WebInputHold(root).Frozen, "marker remains after restart and unrelated work");
        }
        finally
        {
            if (Directory.Exists(root) && Path.GetFileName(root) == id.ToString("N")) Directory.Delete(root, true);
        }
    }
}
