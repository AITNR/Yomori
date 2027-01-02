using System.Collections.Concurrent;
using Yomori.Host;
using Yomori.Transport;
using Yomori.WebCapture;
using static Yomori.Transport.InputHostSignal;

internal static partial class Checks
{
    // All PIDs except the two fixture peers, all HWNDs and the entire desktop are
    // simulated. Only the in-process ServeAsync overload accepts this recording port.
    private sealed class Target : IWebObservationSelectionSource, ITargetInputPort
    {
        private readonly InputHostSurface Surface = new(7, 144, -1280, -100, 960, 640, -1272, -69, 944, 601);
        private readonly ConcurrentQueue<(InputHostIntent Intent, InputHostSignal Signal)> _ledger = new();
        private readonly bool _unknown;
        internal readonly Guid Generation = Guid.NewGuid(), Agent = Guid.NewGuid(), Lease = Guid.NewGuid();
        internal readonly SelectedObservationWindow Window;
        internal readonly TargetInputFrames Frames;
        internal readonly FrameBinding Binding;
        internal readonly ControllerInputEndpoint Endpoint = new();
        private readonly TimeProvider _clock;
        internal Clock Clock => (Clock)_clock; // Only the stepped-clock scenarios use Advance.
        internal long DownAt, UpAt;
        internal int Downs, Ups;
        internal readonly WebInputSelections Selections;
        internal bool Focused = true;
        internal Guid? Reservation;
        internal bool Marked, Frozen;

        internal Target(Run run, CancellationToken lost)
        {
            bool paired = run.Scenario == "paired";
            _clock = paired ? TimeProvider.System : new Clock();
            if (paired) Surface = new(7, 144, -1280, -100, 1280, 720, -1272, -69, 1264, 681);
            var channel = paired ? "sample" : ChannelId;
            var display = new ObservationDisplay(run.Workspace, run.Epoch, channel, "version", Guid.NewGuid(),
                Guid.NewGuid(), 3, 1920, 1080, 10001, Agent.ToString("N"), 5);
            Window = new(display, 1, Guid.NewGuid(), Guid.NewGuid(), 300, 10002, 456, "Synthetic", Surface.Width,
                Surface.Height, true, lost, Environment.ProcessId + 1);
            Binding = new(run.Workspace, run.Epoch, channel, Window.Project(Generation));
            Frames = new(Binding);
            Selections = new(this);
            _unknown = run.Scenario == "unknown";
        }

        public IReadOnlyList<SelectedObservationWindow> ReadSelected() => [Window];
        public ObservationClaim? Claim(SelectedObservationWindow w) => w == Window ? new(Generation, null) : null;
        public InputHostSurface? Inspect(bool cleanup) => Surface;
        public bool Deliver(InputHostSurface original, InputHostIntent intent, InputHostSignal signal, Func<bool> begin)
        {
            if (original != Surface || !begin()) return false;
            if (signal.Kind == Down)
            {
                Interlocked.Exchange(ref DownAt, _clock.GetTimestamp());
                Interlocked.Increment(ref Downs);
            }
            if (signal.Kind == Up)
            {
                Interlocked.Exchange(ref UpAt, _clock.GetTimestamp());
                Interlocked.Increment(ref Ups);
            }
            _ledger.Enqueue((intent, signal));
            // The primary key-up was attempted, but its receipt cannot be confirmed.
            return !_unknown || signal.Kind != Up;
        }

        internal void Expect(InputHostIntent intent, params InputHostSignal[] expected)
        {
            foreach (var signal in expected)
                Check(_ledger.TryDequeue(out var item) && item == (intent, signal), "recorded intent, order and physical coordinates");
            Empty();
        }
        internal void Empty() => Check(_ledger.IsEmpty, "no extra delivery");

        internal WebInputCoordinator Coordinator(SemaphoreSlim gate) => new(gate, _clock, Endpoint, Selections,
            (w, operation) => Focused && w == Window && Reservation == operation ? new("LOCAL", "TEST", Agent, 42, Lease) : null,
            operation =>
            {
                if (Reservation != null || Frozen) return false;
                Reservation = operation;
                return true;
            },
            operation =>
            {
                if (Reservation != operation || Marked) return false;
                Marked = true;
                return true;
            },
            (operation, released) =>
            {
                if (Reservation != operation) return false;
                Frozen = !released;
                if (released) { Reservation = null; Marked = false; }
                return true;
            });

        internal async Task<Task> BindAsync(int bridge, FrameReview review, CancellationToken ct)
        {
            var w = Window;
            var d = w.Display;
            var open = new FrameOpen(FrameOpen.Protocol, LocalPipe.Build, Environment.ProcessId, bridge, Binding, review);
            var offer = new SelectionOffer(new(d.Workspace, d.Channel, d.SessionId, open.ControllerPid, w.SelectorPid,
                LocalPipe.Build), d.Epoch, d.GraphicsInstance, Generation);
            var choice = new SelectionConfirmation(offer, w.SelectionGeneration, new(w.WindowGeneration, w.Hwnd,
                w.ProcessId, w.ProcessCreatedUtcTicks, w.Title, Surface.Left, Surface.Top, w.Width, w.Height, 11, "SyntheticWindow"));
            var capture = new DedicatedWindowCaptureRequest(d.Workspace, d.Epoch, d.GraphicsInstance, d.Channel, w.Title,
                w.Hwnd, w.ProcessId, d.SessionId, w.ProcessCreatedUtcTicks, Generation, w.Width, w.Height, true, w.Invalidated);
            var selection = new TargetWindowSelection(capture, _ => new(true), choice);
            var name = "Yomori.Checks." + Guid.NewGuid().ToString("N");
            var server = LocalPipe.Listen(name);
            var client = Connect(name);
            await Task.WhenAll(server.WaitForConnectionAsync(ct), client.ConnectAsync(ct));
            async Task Join(Task task, Stream pipe)
            {
                using (pipe)
                try { await task; }
                catch (IOException) when (ct.IsCancellationRequested || _unknown) { }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            }
            var controller = Join(Endpoint.BindAsync(server, w, open, ct), server);
            var selector = Join(TargetInputPipe.ServeAsync(client, selection, open, w.SelectorPid, Frames, this, _clock, ct), client);
            await UntilAsync(() => Endpoint.Inspect(w, Generation) != null || controller.IsCompleted || selector.IsCompleted, ct);
            var e = Endpoint.Inspect(w, Generation);
            Check(e != null && e.DeviceId == review.DeviceId && e.ConnectionId == review.ConnectionId &&
                e.ReviewId == review.ReviewId && e.BridgePid == bridge && e.Surface == Surface, "W4 review reached target");
            return Task.WhenAll(controller, selector);
        }
    }

    private static async Task HostAsync(Run run, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var gate = new SemaphoreSlim(1, 1);
        var target = new Target(run, stop.Token);
        using var claim = target.Selections.Claim(target.Window) ?? throw new InvalidDataException();
        var coordinator = target.Coordinator(gate);
        using var control = LocalPipe.Listen(run.Control("host"));
        var listening = WebInputHostPipe.ListenAsync(run.Workspace, run.Epoch, coordinator, stop.Token);
        using var bridge = StartChild(run.Start(BridgeImage, "--bridge"));
        Task? selector = null;
        try
        {
            await AcceptAsync(control, bridge, ct);
            Check(LocalPipe.Verify(control, BridgeImage) == bridge.Id, "original Bridge");
            await LocalPipe.WriteAsync(control, new Scene(target.Binding.Window, target.Window.Display.Binding), ct);
            var left = new InputHostIntent(2, 0, false);
            var chord = new InputHostIntent(1, 65, true);
            while (true)
            {
                var probe = await LocalPipe.ReadAsync<Probe>(control, ct);
                var step = probe.Step;
                if (step.Name == "observe")
                {
                    Check(selector == null && probe.Review is { Fresh: true }, "one fresh W4 approval");
                    selector = await target.BindAsync(bridge.Id, probe.Review!, stop.Token);
                }
                if (step.Name == "frame")
                {
                    target.Clock.Advance(step.Advance);
                    var frame = probe.Frame!.Value;
                    target.Frames.Published(frame);
                    Check(frame.Ticks == target.Clock.GetTimestamp() &&
                        target.Frames.Contains(new(Guid.Empty, (long)frame.Sequence, frame.Ticks, frame.Ticks)), "same published frame");
                }
                await gate.WaitAsync(ct);
                try
                {
                    switch (step.Name)
                    {
                        case "reject": target.Focused = false; break;
                        case "idle":
                            Check(!coordinator.Occupied && target.Reservation == null && !target.Marked && !target.Frozen, "idle after refusal");
                            target.Focused = true;
                            target.Empty();
                            break;
                        case "approve": case "deny":
                            Check(coordinator.Occupied && target.Reservation != null && !target.Marked, "reserved before W5 decision");
                            target.Empty();
                            break;
                        case "approved":
                            Check(target.Reservation == step.Operation && !target.Marked, "approval alone sends nothing");
                            target.Empty();
                            break;
                        case "click":
                            target.Expect(left, new(1, Down, 472, 289), new(2, Up, 472, 289));
                            Check(!coordinator.Occupied, "click released");
                            break;
                        case "replay":
                            target.Expect(left, new(1, Down, 472, 289), new(2, Up, 472, 289));
                            Check(!coordinator.Occupied, "reused frame stopped drag at original point");
                            break;
                        case "hold": target.Expect(left, new InputHostSignal(1, Down, 0, 0)); break;
                        case "pulse":
                            Check(coordinator.Occupied && target.Marked && target.Reservation == step.Operation, "stationary press remains owned");
                            target.Empty();
                            break;
                        case "drag":
                            target.Expect(left, new(2, Move, 943, 600), new(3, Up, 943, 600));
                            Check(!coordinator.Occupied, "drag released");
                            break;
                        case "chord":
                            Check(target.Reservation == step.Operation && target.Marked, "original chord operation");
                            target.Expect(chord, new(1, ShiftDown, 0, 0), new(2, Down, 0, 0));
                            break;
                        case "done":
                            target.Expect(chord, new(3, Up, 0, 0), new(4, ShiftUp, 0, 0));
                            bool frozen = run.Scenario == "unknown";
                            Check(coordinator.Occupied == frozen && target.Frozen == frozen &&
                                target.Reservation == (frozen ? step.Operation : null) &&
                                await coordinator.TakeOverLockedAsync() == !frozen, "Host release or persistent freeze");
                            break;
                    }
                }
                finally { gate.Release(); }
                await LocalPipe.WriteAsync(control, step, ct);
                if (step.Name == "done") break;
            }
            await bridge.WaitForExitAsync(ct);
            Check(bridge.ExitCode == 0 && selector != null, "Bridge completed");
        }
        finally
        {
            await stop.CancelAsync();
            await listening.WaitAsync(Timeout);
            if (selector != null) await selector.WaitAsync(Timeout);
        }
        target.Empty(); // EOF, watchdog and disposal must not issue another release.
    }
}
