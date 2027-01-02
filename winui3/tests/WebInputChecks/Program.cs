using System.Runtime.CompilerServices;
using Yomori.Lan;
using static Yomori.Lan.WebInputAction;
using static Yomori.Lan.WebInputSignal;

int checks = 0;
void Check(bool result, [CallerArgumentExpression(nameof(result))] string? expression = null)
{
    if (!result) throw new InvalidOperationException(expression);
    checks++;
}

var key = new WebInputIntent(WebInputMode.Key, 65);
var chord = key with { Shift = true };
var pointer = new WebInputIntent(WebInputMode.Left, Shift: true);
using (var f = new Fixture(frame: false))
{
    Check(f.Input.Request(f.Source, key) == null);
    Check(f.View.TryRecordSentFrame(f.Observation, f.Source, 1, 0));
    Check(f.Input.Request(f.Source, key) == null);
    Check(f.View.TryAcknowledge(f.Observation, f.Source, ++f.Frame));
    using var disabled = new WebInputLease(f.Host, f.View.TryGetAcknowledgedFrame, f.Clock);
    Check(disabled.Request(f.Source, key) == null);
    foreach (var bad in new WebInputIntent[] { default, new(WebInputMode.Key, 0), new(WebInputMode.Right, 65),
                 new(WebInputMode.Relative, Shift: true), new((WebInputMode)99) })
        Check(f.Input.Request(f.Source, bad) == null);
    var pending = f.Input.Request(f.Source, key)!.Value;
    Check(!await f.Send(pending, 1, Tap));
    Check(f.Input.Request(f.Source, key) == null);
    Check(!f.Input.Confirm(Guid.NewGuid(), true));
    Check(!f.Input.Confirm(pending));
    Check(!f.Input.Confirm(pending, true) && f.Signals());
    var op = f.Approve(key);
    Check(!f.Input.Confirm(op, true));
    Check(!await f.Send(pending, 1, Tap));
    Check(!await f.Input.SendAsync(f.Source with { ConnectionId = Guid.NewGuid() }, new(op, 1, 1, Tap)));
    Check(!await f.Input.SendAsync(f.Source with { DeviceId = Guid.NewGuid() }, new(op, 1, 1, Tap)));
    Check(!await f.Send(op, 2, Tap));
    f.Publish();
    Check(!await f.Input.SendAsync(f.Source, new(op, 1, 1, Tap)));
    Check(!await f.Input.SendAsync(f.Source, new(op, 1, 3, Tap)));
    Check(f.Signals() && await f.Send(op, 1, Tap));
    Check(!await f.Send(op, 2, Begin) && !f.Input.Revoke(op));
    Check(f.Signals(Down, Up) && f.Host.Occupied == 0);
    f.Clock.Advance(350);
    Check(f.View.TryGetAcknowledgedFrame(f.Source, out _) && f.Input.Request(f.Source, key) == null);
}
Console.WriteLine("PASS W4 acknowledged frames, default deny, local decisions, single use and replay");

using (var f = new Fixture())
{
    var t = f.Target;
    var s = t.Source;
    var p = f.Proof;
    foreach (var invalid in new[] { p with { ChannelAllowed = false }, p with { IndependentSession = false },
                 p with { ViewerFocused = false }, p with { UniqueForeground = false }, p with { Unlocked = false } })
    {
        f.Proof = invalid;
        Check(f.Input.Request(s, key) == null);
        f.Proof = p;
        var op = f.Approve(key);
        f.Proof = invalid;
        Check(!await f.Send(op, 1, Tap) && f.Host.Occupied == 0);
    }
    foreach (var changed in new[]
    {
        t with { Source = s with { DeviceId = Guid.NewGuid() } }, t with { Source = s with { Channel = "alias" } },
        t with { Source = s with { ConnectionId = Guid.NewGuid() } }, t with { Source = s with { Epoch = Guid.NewGuid() } },
        t with { Source = s with { Workspace = Guid.NewGuid() } }, t with { Source = s with { TargetGeneration = Guid.NewGuid() } },
        t with { ConfigVersion = "v2" }, t with { Host = "other" }, t with { Account = "other" }, t with { Session = 8 },
        t with { AgentGeneration = Guid.NewGuid() }, t with { Process = 43 }, t with { ProcessStarted = 102 },
        t with { Window = 81 }, t with { ViewerProcess = 5 }, t with { ViewerWindow = 9 }, t with { Instance = Guid.NewGuid() },
        t with { ViewerLease = Guid.NewGuid() }, t with { Binding = Guid.NewGuid() }, t with { Surface = t.Surface with { Dpi = 192 } },
        t with { Surface = t.Surface with { Left = 1 } }, t with { Surface = t.Surface with { Monitor = 2 } },
        t with { Surface = t.Surface with { ClientWidth = 1200 } }, t with { Surface = t.Surface with { CropX = 15 } }
    })
    {
        f.Proof = p;
        var pending = f.Input.Request(s, key)!.Value;
        f.Proof = p with { Target = changed };
        Check(!f.Input.Confirm(pending, true));
        f.Proof = p;
        var op = f.Approve(key);
        f.Proof = p with { Target = changed };
        Check(!await f.Send(op, 1, Tap) && f.Host.Occupied == 0);
    }
    Check(f.Signals());
}
Console.WriteLine("PASS approval and dispatch revalidate window, session, agent, viewer, binding and geometry");

using (var a = new Fixture())
using (var b = new Fixture(a.Host, "alias"))
{
    var local = Guid.NewGuid();
    Check(a.Host.TryOccupy(a.Target, local));
    Check(b.Input.Request(b.Source, key) == null);
    a.Host.Vacate(a.Target, local);
    var claims = await Task.WhenAll(Task.Run(() => a.Input.Request(a.Source, key)), Task.Run(() => b.Input.Request(b.Source, key)));
    Check(claims.Count(op => op.HasValue) == 1 && a.Host.Occupied == 1);
    var (winner, other) = claims[0].HasValue ? (a, b) : (b, a);
    var op = claims.Single(id => id.HasValue)!.Value;
    Check(winner.Input.Confirm(op, true) && await winner.Send(op, 1, Begin));
    Check(other.Input.Request(other.Source, key) == null && !other.Input.Revoke(op));
    Check(winner.Input.Revoke(op) && a.Signals(Down, Up));
    Check(other.Input.Request(other.Source, key) != null);
}
Console.WriteLine("PASS shared session occupancy, two devices, aliases and takeover after release");

using (var f = new Fixture())
{
    var op = f.Approve(pointer);
    foreach (var bad in new[] { -0.01, 1.001, double.PositiveInfinity, double.NegativeInfinity, double.NaN })
    {
        Check(!await f.Send(op, 1, Begin, bad, 0));
        Check(!await f.Send(op, 1, Begin, 0, bad));
    }
    Check(!await f.Send(op, 1, End) && !await f.Send(op, 1, Update));
    Check(!await f.Send(op, 1, WebInputAction.Relative, 1, 1) && f.Signals());
    Check(await f.Send(op, 1, Begin) && f.Host.Events[^1] is { X: 10, Y: 20 });
    Check(!await f.Send(op, 1, Update) && !await f.Send(op, 3, End));
    Check(!await f.Send(op, 2, Begin) && !await f.Send(op, 2, Tap));
    Check(await f.Send(op, 2, Update, .5, .5) && f.Host.Events[^1] is { X: 410, Y: 270 });
    Check(await f.Send(op, 3, End, 1, 1) && f.Host.Events[^2] is { X: 809, Y: 519 });
    Check(f.Signals(ShiftDown, Down, Move, Move, Up, ShiftUp) && !await f.Send(op, 4, End));
    Check(!(f.Target.Surface with { Width = int.MaxValue }).TryMap(0, 0, out _, out _));
    op = f.Approve(new(WebInputMode.Relative));
    Check(!await f.Send(op, 1, Begin));
    foreach (var bad in new[] { 0, 2049, -2049, .5, double.NaN, double.PositiveInfinity })
        Check(!await f.Send(op, 1, WebInputAction.Relative, bad, 0));
    Check(await f.Send(op, 1, WebInputAction.Relative, -2048, 2048));
    Check(f.Host.Events[^1] is { Signal: WebInputSignal.Relative, X: -2048, Y: 2048 });
    Check(!await f.Send(op, 2, WebInputAction.Relative, 1, 1));
}
Console.WriteLine("PASS bounded gestures, contiguous sequence, normalized crop pixels and separate relative approval");

foreach (var stop in new Action<Fixture>[]
{
    f => f.Disconnect.Cancel(), f => f.Logout.Cancel(), f => f.View.Revoke(f.Observation), f => f.View.Dispose(),
    f => f.Proof = f.Proof with { ViewerFocused = false }, f => f.Proof = f.Proof with { Unlocked = false },
    f => f.Proof = f.Proof with { Target = f.Target with { Window = 81 } }, f => f.Input.Dispose()
})
{
    using var f = new Fixture();
    var op = f.Approve(pointer);
    Check(await f.Send(op, 1, Begin, 1, 1));
    stop(f);
    f.Clock.Advance(25);
    Check(f.Signals(ShiftDown, Down, Up, ShiftUp) && f.Host.Occupied == 0);
    Check(!f.Input.Revoke(op) && !await f.Send(op, 2, End));
    f.Clock.Advance(6000);
    Check(f.Host.Events.Count == 4 && f.Host.Events.All(e => e.Target == f.Target && e.Operation == op));
}

using (var f = new Fixture())
{
    var op = f.Approve(chord);
    Check(await f.Send(op, 1, Begin));
    f.Clock.Advance(349);
    Check(f.Signals(ShiftDown, Down));
    f.Clock.Advance(1);
    Check(f.Signals(ShiftDown, Down, Up, ShiftUp));
    f.Publish();
    op = f.Approve(key);
    Check(await f.Send(op, 1, Begin));
    f.Clock.Advance(250);
    f.Publish();
    f.Clock.Advance(149);
    Check(f.Host.Occupied == 1);
    f.Clock.Advance(1);
    Check(f.Host.Occupied == 0 && f.Host.Events[^1].Signal == Up);
    // Isolate the hard hold limit from the age of the previous gesture's last frame.
    f.Publish();
    op = f.Approve(key);
    Check(await f.Send(op, 1, Begin));
    for (int i = 1; i < 24; i++)
    {
        f.Clock.Advance(250);
        f.Publish();
        Check(await f.Send(op, i + 1, Update));
    }
    f.Clock.Advance(250);
    Check(f.Host.Occupied == 0 && !await f.Send(op, 25, End) && f.Host.Events[^1].Signal == Up);
}
foreach (var approve in new[] { false, true })
{
    using var f = new Fixture();
    var op = f.Input.Request(f.Source, key)!.Value;
    if (approve) Check(f.Input.Confirm(op, true));
    for (int i = 0; i < 240; i++)
    {
        if (i % 40 == 0) Check(f.View.TryRenew(f.Observation, f.Source));
        if (i == 239) Check(f.Host.Occupied == 1);
        f.Clock.Advance(250);
        f.Publish();
    }
    Check(!f.Input.Confirm(op, true) && !await f.Send(op, 1, Tap) && f.Host.Occupied == 0 && f.Signals());
}
Console.WriteLine("PASS disconnect, revoke, lock, focus, window, disposal and independent 350/400/6000/60000 ms limits");

foreach (var failure in new[] { ShiftDown, Down, Move, Up, ShiftUp })
{
    using var f = new Fixture();
    using var b = new Fixture(f.Host, "alias");
    var op = f.Approve(pointer);
    f.Host.Reply = signal => signal == failure && signal == ShiftDown ? throw new IOException() : Task.FromResult(signal != failure);
    f.Host.Release = signal => signal == failure && signal == Up ? throw new IOException() : signal != failure;
    bool started = await f.Send(op, 1, Begin);
    Check(started == (failure is Move or Up or ShiftUp));
    if (started) Check(!await f.Send(op, 2, End, 1, 1));
    Check(f.Input.NeedsVerification && f.Host.Occupied == 1);
    Check(!f.Input.Revoke(op) && !f.Input.ConfirmReleasedLocally(op));
    Check(f.Input.Request(f.Source, key) == null && b.Input.Request(b.Source, key) == null);
    f.Clock.Advance(10_000);
    Check(failure switch
    {
        ShiftDown => f.Signals(ShiftDown, ShiftUp),
        Down => f.Signals(ShiftDown, Down, Up, ShiftUp),
        _ => f.Signals(ShiftDown, Down, Move, Up, ShiftUp)
    });
    f.Host.LocalProof = op;
    Check(!f.Input.ConfirmReleasedLocally(Guid.NewGuid()) && f.Input.ConfirmReleasedLocally(op));
    Check(!f.Input.NeedsVerification && f.Host.Occupied == 0 && !f.Input.ConfirmReleasedLocally(op));
    Check(b.Input.Request(b.Source, key) != null);
}
using (var f = new Fixture())
{
    var op = f.Approve(chord);
    Check(await f.Send(op, 1, Begin));
    f.Host.OriginalVerified = false;
    f.Proof = f.Proof with { Target = f.Target with { ProcessStarted = 202 } };
    f.Clock.Advance(25);
    Check(f.Signals(ShiftDown, Down) && f.Input.NeedsVerification);
    f.Host.LocalProof = op;
    Check(!f.Input.ConfirmReleasedLocally(op) && f.Host.Occupied == 1);
}
Console.WriteLine("PASS attempted presses, reverse release, unavailable original target, failed receipts and local recovery");

using (var f = new Fixture())
{
    var op = f.Approve(chord);
    var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    f.Host.Reply = _ => receipt.Task;
    var pending = f.Send(op, 1, Begin);
    Check(!pending.IsCompleted && f.Signals(ShiftDown) && !await f.Send(op, 2, Update));
    f.Proof = f.Proof with { Target = f.Target with { AgentGeneration = Guid.NewGuid() } };
    receipt.SetResult(true);
    Check(!await pending && f.Signals(ShiftDown, ShiftUp) && f.Host.Occupied == 0);
}
using (var f = new Fixture())
{
    var op = f.Approve(chord);
    var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    f.Host.Reply = signal => signal == Down ? receipt.Task : Task.FromResult(true);
    var pending = f.Send(op, 1, Begin);
    Check(!pending.IsCompleted && !f.Input.Revoke(op));
    Check(f.Signals(ShiftDown, Down, Up, ShiftUp) && f.Input.NeedsVerification);
    Check(f.Input.Request(f.Source, key) == null);
    f.Host.LocalProof = op;
    Check(f.Input.ConfirmReleasedLocally(op));
    f.Host.Reply = _ => Task.FromResult(true);
    var next = f.Approve(key);
    Check(await f.Send(next, 1, Begin));
    receipt.SetResult(true);
    Check(!await pending && !f.Input.Revoke(op) && f.Host.Owns(f.Target, next));
    Check(await f.Send(next, 2, End) && f.Signals(ShiftDown, Down, Up, ShiftUp, Down, Up));
}
using (var f = new Fixture())
{
    var op = f.Approve(key);
    var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    f.Host.Reply = _ => receipt.Task;
    var pending = f.Send(op, 1, Begin);
    f.Clock.Advance(250);
    f.Publish();
    f.Clock.Advance(100);
    Check(!await pending && f.Input.NeedsVerification && f.Signals(Down, Up));
    receipt.SetResult(true);
    Check(!f.Input.Revoke(op) && f.Host.Occupied == 1);
}
Console.WriteLine("PASS target change in flight, revoke race, late receipt isolation and timeout");

foreach (string fault in new[] { nameof(FakeHost.Inspect), nameof(FakeHost.Owns), nameof(WebObservationLease.TryGetAcknowledgedFrame) })
{
    using var f = new Fixture();
    var op = f.Approve(chord);
    Check(await f.Send(op, 1, Begin));
    f.Host.ThrowAt = fault;
    f.Clock.Advance(25);
    Check(f.Signals(ShiftDown, Down, Up, ShiftUp) && !f.Input.NeedsVerification);
    Check(!await f.Send(op, 2, Update) && !f.Input.Revoke(op) && f.Host.Occupied == 0);
    f.Clock.Advance(500);
    Check(f.Host.Events.Count == 4 && f.Host.VacateCalls == 1);
}
using (var f = new Fixture())
{
    using var b = new Fixture(f.Host, "alias");
    foreach (string fault in new[] { nameof(FakeHost.TryOccupy), nameof(FakeHost.Inspect), nameof(WebObservationLease.TryGetAcknowledgedFrame) })
    {
        f.Host.ThrowAt = fault;
        Check(f.Input.Request(f.Source, key) == null && f.Host.Occupied == 0);
    }
    f.Host.ThrowAt = null;
    var op = f.Approve(pointer);
    Check(await f.Send(op, 1, Begin));
    f.Host.ThrowAt = nameof(FakeHost.Vacate);
    f.Disconnect.Cancel();
    f.Clock.Advance(25);
    Check(f.Input.NeedsVerification && f.Host.Occupied == 1 && f.Host.VacateCalls == 1);
    Check(!f.Input.Revoke(op) && b.Input.Request(b.Source, key) == null);
    f.Clock.Advance(6000);
    Check(f.Host.VacateCalls == 1 && f.Signals(ShiftDown, Down, Up, ShiftUp));
    f.Host.LocalProof = op;
    Check(!f.Input.ConfirmReleasedLocally(op) && f.Input.NeedsVerification && f.Host.VacateCalls == 2);
    f.Host.ThrowAt = nameof(FakeHost.VerifiedReleasedLocally);
    Check(!f.Input.ConfirmReleasedLocally(op) && f.Input.NeedsVerification && f.Host.VacateCalls == 2);
    f.Host.ThrowAt = null;
    Check(f.Input.ConfirmReleasedLocally(op) && f.Host.Occupied == 0 && f.Host.VacateCalls == 3);
    Check(f.Signals(ShiftDown, Down, Up, ShiftUp) && b.Input.Request(b.Source, key) != null);
}
Console.WriteLine("PASS watchdog provider exceptions, reservation failures and recovery without duplicate releases");

using (var f = new Fixture())
{
    Check(f.Input.StopForObservation(f.Observation));
    var pending = f.Input.Request(f.Source, key)!.Value;
    Check(f.Input.StopForObservation(f.Observation) && !f.Input.Confirm(pending, true) && f.Signals());
    var op = f.Approve(pointer);
    Check(await f.Send(op, 1, Begin));
    Check(f.Input.StopForObservation(Guid.NewGuid()) && f.Host.Owns(f.Target, op) && f.Signals(ShiftDown, Down));
    bool? reentrant = null;
    f.Host.Release = signal =>
    {
        if (signal == Up) reentrant = f.Input.StopForObservation(f.Observation);
        return true;
    };
    Check(f.View.Revoke(f.Observation) && f.Input.StopForObservation(f.Observation));
    Check(reentrant == false && f.Host.Occupied == 0 && !await f.Send(op, 2, End));
    Check(f.Input.StopForObservation(f.Observation) && f.Signals(ShiftDown, Down, Up, ShiftUp));
    Check(f.View.ConfirmReleased(f.Observation, true));
}
using (var f = new Fixture())
{
    var op = f.Approve(chord);
    Check(await f.Send(op, 1, Begin));
    f.Host.Release = signal => signal != Up;
    Check(f.View.Revoke(f.Observation) && !f.Input.StopForObservation(f.Observation));
    Check(f.Input.StopForObservation(Guid.NewGuid()) && !f.Input.StopForObservation(f.Observation));
    Check(f.Input.NeedsVerification && f.Host.Occupied == 1 && f.Signals(ShiftDown, Down, Up, ShiftUp));
    f.Host.LocalProof = op;
    Check(f.Input.ConfirmReleasedLocally(op) && f.Input.StopForObservation(f.Observation));
    Check(f.Signals(ShiftDown, Down, Up, ShiftUp) && f.Host.VacateCalls == 1);
}
Console.WriteLine("PASS observation-specific stop, pending approval, reentrancy, release confirmation and idempotence");
Console.WriteLine($"WebInputChecks PASS ({checks} checks)");
