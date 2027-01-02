using System.Diagnostics;
using Yomori.Host;

internal static partial class Checks
{
    private sealed class Selection : IWebObservationSelectionSource
    {
        internal volatile SelectedObservationWindow[] Rows = [];
        public IReadOnlyList<SelectedObservationWindow> ReadSelected() => Rows;
        public ObservationClaim? Claim(SelectedObservationWindow window) => Rows is [var current] && current == window
            ? new(Guid.NewGuid(), null) : null;
    }

    private static ObservationDisplay Display(Guid workspace, Guid epoch, int viewer = 100, int session = 2) =>
        new(workspace, epoch, "a", "v1", Guid.NewGuid(), Guid.NewGuid(), 42, 1920, 1080, viewer, "agent", session);

    private static SelectedObservationWindow Window(ObservationDisplay display, CancellationToken invalidated) =>
        new(display, 1, Guid.NewGuid(), Guid.NewGuid(), 300, 200, 2, "fixture", 640, 360, true, invalidated);

    private static async Task ProofChecksAsync()
    {
        Guid workspace = Guid.NewGuid(), epoch = Guid.NewGuid();
        var display = Display(workspace, epoch);
        using var displayLost = new CancellationTokenSource();
        using var lost = new CancellationTokenSource();
        var window = Window(display, lost.Token);
        var selection = new Selection { Rows = [window] };
        var targets = new WebObservationTargets(selection, (_, _) => new((display, displayLost.Token)));
        ValueTask<ObservationProof?> Read() => targets.InspectAsync(workspace, epoch, "a", default);
        var first = await Read();
        Check(first != null && await Read() == first, "stable selected window");
        Check(await targets.InspectAsync(Guid.NewGuid(), epoch, "a", default) == null, "wrong workspace");
        Check(await targets.InspectAsync(workspace, Guid.NewGuid(), "a", default) == null, "wrong epoch");
        Check(await targets.InspectAsync(workspace, epoch, "A", default) == null, "wrong channel");
        Check(await targets.InspectAsync(workspace, epoch, "a", new(true)) == null, "cancelled request");
        selection.Rows = [];
        Check(await Read() == null, "missing selection");
        selection.Rows = [window, window];
        Check(await Read() == null, "ambiguous selection");
        foreach (var rejected in new[] { window with { DedicatedWindow = false }, window with { Hwnd = 0 },
            window with { ProcessId = 0 }, window with { ProcessCreatedUtcTicks = 0 }, window with { ViewerCreatedUtcTicks = 0 },
            window with { SelectionGeneration = Guid.Empty }, window with { WindowGeneration = Guid.Empty },
            window with { Width = 1 }, window with { Height = 333 }, window with { Width = 8194 },
            window with { Title = "" }, window with { Title = "line\nnext" }, window with { Title = "a\u202eb" },
            window with { Invalidated = default }, window with { Invalidated = new(true) } })
        {
            selection.Rows = [rejected];
            Check(await Read() == null, "unsafe or unverified window");
        }
        foreach (var bad in new[] { display with { GraphicsInstance = Guid.NewGuid() }, display with { Binding = Guid.NewGuid() },
            display with { ProfileVersion = "v2" }, display with { Adapter = 4 }, display with { AgentGeneration = "another" },
            display with { ViewerPid = 700 }, display with { SessionId = 3 }, display with { DisplayWidth = 1280 },
            display with { DisplayHeight = 720 } })
        {
            selection.Rows = [window with { Display = bad }];
            Check(await Read() == null, "graphics evidence mismatch");
        }
        selection.Rows = [window];
        var race = new WebObservationTargets(selection, (_, _) =>
        {
            selection.Rows = [window with { WindowGeneration = Guid.NewGuid() }];
            return new((display, displayLost.Token));
        });
        Check(await race.InspectAsync(workspace, epoch, "a", default) == null, "changed while waiting on Host");
        selection.Rows = [window];
        displayLost.Cancel();
        Check(await Read() == null, "retired graphics");
    }

    // The child is a console process with no user window. Only this fixture models HWNDs.
    // A real station uses the authenticated target-session provider, never the controller desktop.
    private static async Task SyntheticHostAsync(Guid workspace, Guid epoch, int viewerPid, CancellationToken ct)
    {
        using var viewer = Process.GetProcessById(viewerPid);
        using var child = Start(Environment.ProcessPath!, "--window");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var lost = new CancellationTokenSource();
        using var retired = new CancellationTokenSource();
        var display = Display(workspace, epoch, viewer.Id, child.SessionId);
        var basis = Window(display, lost.Token) with { ProcessId = child.Id,
            ProcessCreatedUtcTicks = child.StartTime.ToUniversalTime().Ticks, ViewerCreatedUtcTicks = viewer.StartTime.ToUniversalTime().Ticks };
        var selection = new Selection { Rows = [basis] };
        var targets = new WebObservationTargets(selection, (_, _) => new((Volatile.Read(ref display), retired.Token)));
        var listener = WebObservationHostPipe.ListenAsync(workspace, epoch, targets, stop.Token);
        Console.WriteLine("ready");
        try
        {
            while (await Console.In.ReadLineAsync(ct) is { } action && action != "quit")
            {
                switch (action)
                {
                    case "reset":
                        Volatile.Write(ref display, basis.Display);
                        selection.Rows = [basis];
                        break;
                    case "other":
                        Volatile.Write(ref display, basis.Display with { Channel = "b" });
                        selection.Rows = [basis with { Display = display }];
                        break;
                    case "no-window": selection.Rows = []; break;
                    case "two": selection.Rows = [basis, basis]; break;
                    case "desktop": selection.Rows = [basis with { DedicatedWindow = false }]; break;
                    case "hwnd": selection.Rows = [basis with { Hwnd = 400 }]; break;
                    case "title": selection.Rows = [basis with { Title = "new" }]; break;
                    case "window-generation": selection.Rows = [basis with { WindowGeneration = Guid.NewGuid() }]; break;
                    case "selection-generation": selection.Rows = [basis with { SelectionGeneration = Guid.NewGuid() }]; break;
                    case "pid": selection.Rows = [basis with { ProcessId = 1 }]; break;
                    case "time": selection.Rows = [basis with { ProcessCreatedUtcTicks = basis.ProcessCreatedUtcTicks + 1 }]; break;
                    case "viewer-time": selection.Rows = [basis with { ViewerCreatedUtcTicks = basis.ViewerCreatedUtcTicks + 1 }]; break;
                    case "width": selection.Rows = [basis with { Width = 800 }]; break;
                    case "height": selection.Rows = [basis with { Height = 600 }]; break;
                    case "session": Volatile.Write(ref display, display with { SessionId = display.SessionId + 1 }); break;
                    case "instance": Volatile.Write(ref display, display with { GraphicsInstance = Guid.NewGuid() }); break;
                    case "binding": Volatile.Write(ref display, display with { Binding = Guid.NewGuid() }); break;
                    case "agent": Volatile.Write(ref display, display with { AgentGeneration = "new" }); break;
                    case "version": Volatile.Write(ref display, display with { ProfileVersion = "new" }); break;
                    case "lost": lost.Cancel(); break;
                    case "retire": retired.Cancel(); break;
                    case "exit": await StopAsync(child); break;
                    default: throw new InvalidDataException();
                }
                Console.WriteLine("changed");
            }
        }
        finally
        {
            stop.Cancel();
            await StopAsync(child);
            await listener;
        }
    }
}
