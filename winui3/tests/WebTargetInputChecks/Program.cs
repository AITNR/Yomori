using Yomori.Host;
using Yomori.Transport;
using static Yomori.Transport.InputHostSignal;

internal static partial class Checks
{
    private static int _count;
    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        _count++;
    }

    private static async Task Main()
    {
        Identity();
        Signals();
        Cleanup();
        await PipeChecks();
        Console.WriteLine($"PASS WebTargetInputChecks ({_count} checks, virtual delivery only)");
    }

    private static void Identity()
    {
        using var f = new Fixture();
        var s = f.Selection;
        var t = s.Target;
        var open = f.Open;
        bool Match(TargetWindowSelection selection, FrameOpen? frame = null) =>
            TargetInputPipe.Matches(selection, frame ?? open, f.Window.SelectorPid);
        Check(Match(s), "original selection");
        Check(!Match(s with { Choice = null }), "W4 capture without input choice");
        Check(!Match(s with { Target = t with { DedicatedWindow = false } }), "desktop");
        Check(!Match(s with { Target = t with { Hwnd = 301 } }), "different window");
        Check(!Match(s with { Target = t with { ProcessCreatedUtcTicks = 457 } }), "PID reuse");
        Check(!Match(s with { Target = t with { SessionId = 0 } }), "service desktop");
        Check(!Match(s with { Target = t with { GraphicsInstance = Guid.NewGuid() } }), "instance");
        Check(!Match(s with { Target = t with { TargetGeneration = Guid.NewGuid() } }), "generation");
        Check(!Match(s with { Target = t with { Channel = "B" } }), "channel");
        Check(!Match(s, open with { Review = open.Review with { ExpiresAt = DateTimeOffset.UnixEpoch } }), "expired review");
        Check(!Match(s, open with { ControllerPid = open.ControllerPid + 9 }), "controller");
        Check(!Match(s, open with { Build = "untrusted" }), "different build");
        Check(!TargetInputPipe.Matches(s, open, f.Window.SelectorPid + 1), "selector");
        var endpoint = new ControllerInputEndpoint();
        Check(endpoint.Inspect(f.Window, t.TargetGeneration) == null, "no W5 binding");
        f.SelectionLost.Cancel();
        Check(!Match(s), "original lifetime ended");
        Check(f.Delivered.Count == 0, "zero delivery");
    }

    private static void Signals()
    {
        using (var f = new Fixture())
        {
            var send = f.Call(Down);
            var g = f.Grant;
            var frame = f.Frame;
            foreach (var forgery in new[] { send with { Id = Guid.Empty }, send with { Action = "approve" },
                send with { Grant = g with { Proof = default } }, send with { Grant = g with { Operation = default } },
                send with { Grant = g with { AgentGeneration = Guid.NewGuid() } },
                send with { Grant = g with { Intent = new(1, 0x5b, false) } }, send with { Frame = null },
                send with { Frame = frame with { ObservationId = default } }, send with { Frame = frame with { Sequence = 2 } },
                send with { Frame = frame with { CapturedAt = 999 } }, send with { Frame = frame with { SentAt = 999 } },
                send with { Frame = frame with { SentAt = 1001 } }, f.Call(Down, 2), f.Call(ShiftDown), f.Call(Up),
                f.Call(Down, 1, 1), f.Call(Relative), f.Call(Move), f.Verify, f.Pulse })
                Check(!f.Executor.Execute(forgery), "reject unproved dispatch");
            Check(f.Delivered.Count == 0, "malformed attempts never reach port");
            Check(f.Send(Down) && !f.Send(Down) && !f.Send(Down, 2), "single press");
            Check(!f.Executor.Execute(f.Verify) && !f.Executor.Execute(f.Pulse), "held and stale pulse");
            Check(!f.Send(Up, 3) && !f.Send(ShiftUp, 2), "release order");
            Check(f.Send(Up, 2) && f.Send(Up, 2) && f.Order(Down, Up), "idempotent release receipt");
            Check(f.Executor.Execute(f.Verify), "same operation, full release confirmed");
            var next = g with { Operation = Guid.NewGuid(), Proof = Guid.NewGuid() };
            Check(!f.Executor.Execute(send with { Grant = next }), "new operation may not reuse frame");
            f.Publish(1);
            Check(!f.Send(Down), "retired operation may not replay with fresh frame");
            Check(!f.Executor.Execute(f.Call(Down) with { Grant = g with { Operation = Guid.NewGuid() } }), "retired approval");
            Check(f.Executor.Execute(f.Call(Down) with { Grant = next }), "new operation, new frame");
            Check(!f.Executor.Execute(f.Verify) && !f.Send(Up, 2), "late prior owner cannot release");
        }
        using (var f = new Fixture(2, true))
        {
            Check(!f.Send(ShiftDown, 1, -1, 0) && !f.Send(ShiftDown, 1, 944, 0) &&
                !f.Send(ShiftDown, 1, 0, 601) && !f.Send(ShiftDown, 1, int.MaxValue, 0), "physical bounds");
            Check(f.Send(ShiftDown, 1, 943, 600), "last physical pixel");
            Check(!f.Send(Down, 2, 942, 600), "chord coordinates");
            Check(!f.Executor.Execute(f.Call(Down, 2, 943, 600) with { Grant = f.Grant with { Proof = Guid.NewGuid() } }), "proof swapped");
            Check(f.Send(Down, 2, 943, 600), "one chord may share frame");
            Check(!f.Send(Move, 3, 0, 0), "stale drag");
            f.Publish(10);
            Check(!f.Executor.Execute(f.Pulse with { Frame = f.Frame with { ObservationId = Guid.NewGuid() } }), "other observation");
            Check(f.Send(Move, 3, 0, 0), "drag to origin");
            Check(!f.Send(ShiftUp, 4) && !f.Send(Up, 4, 1, 0), "wrong release rejected");
            Check(f.Send(Up, 4) && !f.Executor.Execute(f.Verify) && !f.Send(Down, 5) && f.Send(ShiftUp, 5), "release in reverse");
            Check(f.Executor.Execute(f.Verify) && f.Order(ShiftDown, Down, Move, Up, ShiftUp), "chord receipt");
        }
        using (var f = new Fixture(4))
        {
            Check(!f.Send(Relative) && !f.Send(Relative, 1, -2049) && !f.Send(Relative, 1, 0, 2049), "bounded relative");
            Check(f.Send(Relative, 1, -2048, 2048) && !f.Send(Relative, 1, 2, 1), "single relative");
            f.Executor.Dispose();
            Check(f.Order(Relative), "no release for motion");
        }
        using (var f = new Fixture())
        {
            f.Clock.Advance(350);
            Check(!f.Send(Down) && f.Lost == 0, "stale first frame, no phantom hold");
            f.Publish();
            Check(f.Send(Down), "fresh first frame");
        }
    }

    private static void Cleanup()
    {
        using (var f = new Fixture(2))
        {
            f.HitTest = _ => false;
            Check(!f.Send(Down) && f.Delivered.Count == 0, "foreign hit never generates a stray up");
        }
        using (var f = new Fixture(2, true))
        {
            f.HitTest = s => s.Kind != Down;
            Check(f.Send(ShiftDown) && !f.Send(Down, 2) && f.Order(ShiftDown, ShiftUp), "only attempted modifier released");
        }
        using (var f = new Fixture(2))
        {
            f.HitTest = _ => { f.StreamLost.Cancel(); return true; };
            Check(!f.Send(Down) && f.Delivered.Count == 0, "revocation during local preflight");
        }
        using (var f = new Fixture(2))
        {
            Check(f.Send(Down, 1, 5, 6), "hold original point");
            f.Publish(5);
            f.HitTest = s => s.Kind != Move;
            Check(!f.Send(Move, 2, 10, 12) && f.Order(Down, Up) && f.Delivered.Last() == new InputHostSignal(2, Up, 5, 6),
                "failed hit releases at last attempted location");
        }
        foreach (var loss in new[] { "foreground", "lock", "disconnect", "dpi", "client", "recreated", "selection" })
        {
            using var f = new Fixture(3, true);
            Check(f.Send(ShiftDown) && f.Send(Down, 2), "held before " + loss);
            switch (loss)
            {
                case "foreground": f.Focused = false; break;
                case "lock": f.Unlocked = false; break;
                case "disconnect": f.StreamLost.Cancel(); break;
                case "dpi": f.Surface = f.Surface with { Dpi = 192 }; break;
                case "client": f.Surface = f.Surface with { ClientLeft = f.Surface.ClientLeft + 1 }; break;
                case "recreated": f.OriginalLive = false; break;
                case "selection": f.SelectionLost.Cancel(); break;
            }
            f.Clock.Advance(25);
            Check(f.Lost == 1, "independent watchdog " + loss);
            f.OriginalLive = f.Focused = f.Unlocked = true;
            f.Surface = f.Original;
            Check(!f.Send(Up, 3) && !f.Executor.Execute(f.Verify), "no revival " + loss);
            Parallel.Invoke(f.Executor.Dispose, f.Executor.Dispose, () => f.Clock.Advance(50));
            Check(loss is "dpi" or "client" or "recreated" or "selection" ? f.Order(ShiftDown, Down) :
                f.Order(ShiftDown, Down, Up, ShiftUp), "release original once " + loss);
        }
        foreach (int failure in new[] { ShiftDown, Down, Up, ShiftUp })
        {
            using var f = new Fixture(1, true);
            f.OnSignal = s => s.Kind != failure || (failure == Down ? throw new IOException() : false);
            if (f.Send(ShiftDown) && f.Send(Down, 2) && f.Send(Up, 3)) f.Send(ShiftUp, 4);
            Check(!f.Executor.Execute(f.Verify) && !f.Send(ShiftDown), "unknown freezes");
            f.Executor.Dispose();
            Check(failure == ShiftDown ? f.Order(ShiftDown, ShiftUp) : f.Order(ShiftDown, Down, Up, ShiftUp), "failed attempt release once");
        }
        using (var f = new Fixture())
        {
            Check(f.Send(Down), "hold for six seconds");
            for (int i = 0; i < 19; i++)
            {
                f.Publish(300);
                Check(f.Executor.Execute(f.Pulse) && !f.Executor.Execute(f.Pulse), "pulse consumes new frame");
            }
            f.Clock.Advance(300);
            Check(f.Order(Down, Up) && !f.Executor.Execute(f.Pulse), "hard cap despite pulses");
        }
        using (var f = new Fixture())
        {
            Check(f.Send(Down), "start hold");
            f.Publish(300);
            f.Clock.Advance(50);
            Check(f.Order(Down, Up), "W4 publication alone never renews hold");
            Check(!f.Send(Down) && !f.Executor.Execute(f.Pulse) && f.Send(Up, 2) && f.Order(Down, Up),
                "live timeout receipt only, no second delivery");
        }
        using (var f = new Fixture(1, true))
        {
            Check(f.Send(ShiftDown) && f.Send(Down, 2), "lost release before timeout");
            f.OnSignal = s => s.Kind != Up;
            f.Clock.Advance(350);
            Check(f.Lost == 1 && !f.Send(Up, 3) && !f.Executor.Execute(f.Verify) && f.Order(ShiftDown, Down, Up, ShiftUp),
                "ambiguous watchdog receipt freezes all subsequent dispatch");
        }
    }
}
