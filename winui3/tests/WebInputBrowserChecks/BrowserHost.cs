using Yomori.Host;
using Yomori.Transport;
using static Yomori.Transport.InputHostSignal;

internal static class BrowserProgram
{
    private static Task<int> Main(string[] args) => Checks.BrowserMain(args);
}

internal static partial class Checks
{
    internal static async Task<int> BrowserMain(string[] args)
    {
        // The existing entry point owns child startup, including the ordinary Web token.
        if (args is ["--bridge" or "--web", ..]) return await Main(args);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(args.Length == 0 ? 90 : 32));
        try
        {
            if (args is ["--browser-host", var scenario, var workspace, var epoch, _] && scenario is "clean" or "unknown")
                await BrowserHostAsync(new(scenario, Guid.Parse(workspace), Guid.Parse(epoch)), deadline.Token);
            else if (args.Length == 0)
            {
                foreach (var name in new[] { "clean", "unknown" })
                {
                    var run = new Run(name, Guid.NewGuid(), Guid.NewGuid());
                    using var host = StartChild(run.Start(Image("input fixture/server/Yomori.Host.exe"), "--browser-host"));
                    await host.WaitForExitAsync(deadline.Token);
                    Check(host.ExitCode == 0, name);
                    Console.WriteLine("PASS WebInputBrowserChecks " + name);
                }
            }
            else return 2;
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL {ex.GetType().Name} after {_checks} checks");
            return 1;
        }
    }

    // Use the shared recording port and pipe binding. Unlike the handwritten client,
    // Vue issues the explicit stop while dragging, so expect a single pointer-up.
    private static async Task BrowserHostAsync(Run run, CancellationToken ct)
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
            var down = new InputHostSignal(1, Down, 472, 289);
            var up = new InputHostSignal(2, Up, 472, 289);
            while (true)
            {
                var probe = await LocalPipe.ReadAsync<Probe>(control, ct);
                var step = probe.Step;
                if (step.Name == "observe")
                {
                    Check(selector == null && probe.Review is { Fresh: true }, "one W4 selection");
                    selector = await target.BindAsync(bridge.Id, probe.Review!, stop.Token);
                }
                if (step.Name == "frame")
                {
                    target.Clock.Advance(step.Advance);
                    var frame = probe.Frame!.Value;
                    target.Frames.Published(frame);
                    Check(frame.Ticks == target.Clock.GetTimestamp() && target.Frames.Contains(
                        new(Guid.Empty, (long)frame.Sequence, frame.Ticks, frame.Ticks)), "published frame");
                }
                await gate.WaitAsync(ct);
                try
                {
                    switch (step.Name)
                    {
                        case "approve": case "deny":
                            Check(coordinator.Occupied && target.Reservation != null && !target.Marked, "pending");
                            target.Empty();
                            break;
                        case "approved":
                            Check(target.Reservation == step.Operation && !target.Marked, "armed without delivery");
                            target.Empty();
                            break;
                        case "idle": case "click": case "drag":
                            if (step.Name == "click") target.Expect(left, down, up);
                            else if (step.Name == "drag") target.Expect(left, down, new(2, Move, 711, 448), new(3, Up, 711, 448));
                            else target.Empty();
                            Check(!coordinator.Occupied && target.Reservation == null && !target.Marked && !target.Frozen, "idle");
                            break;
                        case "hold":
                            Check(coordinator.Occupied && target.Marked && target.Reservation == step.Operation, "held");
                            target.Expect(left, down);
                            break;
                        case "done":
                            target.Expect(left, up);
                            bool frozen = run.Scenario == "unknown";
                            Check(coordinator.Occupied == frozen && target.Frozen == frozen &&
                                target.Reservation == (frozen ? step.Operation : null) &&
                                await coordinator.TakeOverLockedAsync() == !frozen, "persistent release disposition");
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
        target.Empty(); // No repeated release on teardown or verification.
    }
}
