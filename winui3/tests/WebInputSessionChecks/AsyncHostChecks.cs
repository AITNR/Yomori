using System.Net;
using Yomori.Lan;
using static Yomori.Lan.WebInputAction;
using static Yomori.Lan.WebInputSignal;
using static SyntheticWindow;

// Simulate a delayed, ordered Host. No wire or OS input.
internal sealed class AsyncFixture : Fixture, IAsyncWebInputHost
{
    internal Task<bool> Preparation = Task.FromResult(true), Pulse = Task.FromResult(true),
        Verification = Task.FromResult(true), Vacating = Task.FromResult(true);
    internal Func<WebInputSignal, Task<bool>> Release = _ => Task.FromResult(true);
    internal readonly TaskCompletionSource Verifying = Signal(), VacatingNow = Signal();
    internal readonly List<WebObservationFrame> Preparations = [], Steps = [], Pulses = [];
    internal readonly List<(int X, int Y)> Points = [], ReleasedAt = [];
    internal bool ThrowOnPoint;
    internal CancellationToken Preparing;
    internal int VacateAttempts;

    private void OutsideGate()
    {
        if (Monitor.IsEntered(Gate)) throw new InvalidOperationException("Host I/O under Gate");
    }

    public Task<bool> PrepareAsync(WebObservationTarget source, WebObservationFrame frame, CancellationToken stopped)
    {
        OutsideGate();
        if (source != Target.Source || source != frame.Target) throw new InvalidOperationException("wrong source");
        Preparations.Add(frame);
        Preparing = stopped;
        return Preparation;
    }

    public Task<bool> SubmitAsync(WebInputTarget target, Guid operation, WebInputIntent intent, WebInputSignal signal,
        int x, int y, WebObservationFrame frame)
    {
        Steps.Add(frame);
        return Submit(target, operation, intent, signal, x, y);
    }

    public bool AcceptsPoint(WebInputTarget target, Guid operation, int x, int y)
    {
        if (ThrowOnPoint || !Owns(target, operation)) throw new InvalidOperationException("invalid client evidence");
        Points.Add((x, y));
        return x is >= 8 and < 312 && y is >= 24 and < 232;
    }

    public Task<bool> PulseAsync(WebInputTarget target, Guid operation, WebObservationFrame frame)
    {
        if (!Owns(target, operation)) throw new InvalidOperationException("pulse outside Gate or wrong operation");
        Pulses.Add(frame);
        return Pulse;
    }

    public Task<bool> ReleaseOriginalAsync(WebInputTarget target, Guid operation, WebInputIntent intent,
        WebInputSignal signal, int x, int y)
    {
        OutsideGate();
        lock (Gate) ReleaseOriginal(target, operation, intent, signal, x, y);
        ReleasedAt.Add((x, y));
        return Release(signal);
    }

    public async Task<bool> VacateAsync(WebInputTarget target, Guid operation)
    {
        OutsideGate();
        VacateAttempts++;
        VacatingNow.TrySetResult();
        if (!await Vacating) return false;
        lock (Gate) Vacate(target, operation);
        return true;
    }

    public Task<bool> VerifiedReleasedLocallyAsync(WebInputTarget target, Guid operation, CancellationToken cancelled)
    {
        OutsideGate();
        lock (Gate) if (!Owns(target, operation)) throw new InvalidOperationException("wrong verification");
        Verified++;
        Verifying.TrySetResult();
        return Verification;
    }

    internal bool BindDenied() => Observation.Bind(Window.Cookie, Guid.NewGuid(), IPAddress.Parse("192.168.20.6"),
        Window.Disconnect.Token) == null;
}

internal static class AsyncHostChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        await PreparationAsync(check);
        await RequestResultAsync(check);
        await HeldAsync(check);
        await IdleWatchdogAsync(check);
        await ClientPointsAsync(check);
        await DelayedSubmitAsync(check);
        await StopAsync(check);
        await VerificationAsync(check);
        await VacateFailureAsync(check);
        await ReopenAsync(check);
    }

    private static async Task RequestResultAsync(Action<bool, string> check)
    {
        await using var f = new AsyncFixture();
        await f.OpenAsync();
        Task<(Guid? Operation, bool Released)> Request(uint rtp) =>
            f.Input.RequestWithResultAsync(f.Connection, f.Source, rtp, new(WebInputMode.Key, 65));
        await f.FrameAsync(1);
        f.Clock.Advance(350);
        check(await Request(1) == (null, true) && !await f.Input.StopAsync(f.Connection) && f.Reservation == null,
            "first stale request owned nothing, no invented stop history");
        await f.FrameAsync(2);
        f.Preparation = Task.FromResult(false);
        check(await Request(2) == (null, true) && !await f.Input.StopAsync(f.Connection) && f.VacateAttempts == 0,
            "negative prepare remains safe to retry");
        f.Preparation = Task.FromResult(true);
        f.Decision = () => Task.FromResult(true);
        await f.FrameAsync(3);
        var approved = await Request(3);
        check(approved.Operation.HasValue && !approved.Released && f.Reservation == (f.Target, approved.Operation!.Value),
            "live request owns its own operation");
        await using var other = f.Bind(f.Window.ConnectionId);
        check(!await f.Input.StopAsync(other) && await f.Input.StopAsync(f.Connection), "only original connection may stop");
        f.Decision = () => Task.FromResult(false);
        await f.FrameAsync(4);
        check(await Request(4) == (null, true) && f.Vacated == 2, "desk denial awaits confirmed release");
        await f.FrameAsync(5);
        var vacate = Pending<bool>();
        f.Vacating = vacate.Task;
        var denied = Request(5);
        var stop = f.Input.StopAsync(f.Connection);
        check(!denied.IsCompleted && !stop.IsCompleted, "denial and cancellation join the same reservation");
        vacate.SetResult(false);
        check(await denied == (null, false) && !await stop && f.Input.Lease.NeedsVerification,
            "prior release cannot clear a later failure");
        check(await Request(5) == (null, true) && !await f.Input.StopAsync(f.Connection) && f.Input.Lease.NeedsVerification,
            "an unoccupied request cannot overwrite another operation's freeze");
    }

    private static async Task IdleWatchdogAsync(Action<bool, string> check)
    {
        foreach (var reason in new[] { "target", "deadline", "disconnect" })
        {
            await using var f = new AsyncFixture();
            await f.OpenAsync();
            var op = await f.Approve(1);
            var stopped = f.Input.WhenStoppedAsync(f.Connection, op);
            if (reason == "deadline")
            {
                for (int i = 0; i < 5; i++)
                {
                    f.Clock.Advance(10_000);
                    check(!stopped.IsCompleted && await f.Connection.HeartbeatAsync(default), "W4 remains live before 60s");
                }
                f.Clock.Advance(10_000);
            }
            else if (reason == "target")
            {
                f.Target = f.Target with { Window = f.Target.Window + 1 };
                f.Clock.Advance(25);
            }
            else f.Connection.Stop();
            check(await stopped && f.Vacated == 1 && f.Pulses.Count == 0 && f.Signals.Count == 0,
                "idle approval stays bound to W4, target and absolute limit " + reason);
        }
    }

    private static async Task DelayedSubmitAsync(Action<bool, string> check)
    {
        foreach (var reason in new[] { "revoke", "timeout", "failure" })
        {
            await using var f = new AsyncFixture();
            await f.OpenAsync();
            var op = await f.Approve(1);
            await f.FrameAsync(2);
            var reply = Pending<bool>();
            f.Receipt = reply.Task;
            var send = f.Send(op, 1, 2, Begin);
            check(!send.IsCompleted && f.Signals.SequenceEqual([ShiftDown]), "only modifier in flight");
            await f.FrameAsync(3);
            switch (reason)
            {
                case "revoke": check(!await f.Input.StopAsync(op), "unknown receipt blocks vacate"); break;
                case "timeout": f.Clock.Advance(350); break;
                case "failure": reply.SetResult(false); break;
            }
            check(!await send && f.Input.Lease.NeedsVerification && f.VacateAttempts == 0 &&
                f.Reservation == (f.Target, op) && f.Signals.SequenceEqual([ShiftDown, ShiftUp]),
                "release attempted modifier only " + reason);
            reply.TrySetResult(true);
            check(!await f.Input.StopAsync(f.Connection) && f.Signals.Count == 2 && f.VacateAttempts == 0 &&
                f.Completed.SequenceEqual([(op, false)]), "late submit cannot resume or vacate");
        }
    }

    private static async Task ClientPointsAsync(Action<bool, string> check)
    {
        foreach (var mode in new[] { WebInputMode.Left, WebInputMode.Right })
        foreach (var scenario in new[] { "title", "exception", "drag", "unknown" })
        {
            await using var f = new AsyncFixture();
            await f.OpenAsync();
            await f.FrameAsync(1);
            var request = f.Input.RequestAsync(f.Connection, f.Source, 1, new(mode, Shift: scenario != "unknown"));
            check(f.Local("input-approve", f.Status.Review).Accepted, "approve pointer");
            var op = (await request)!.Value;
            await f.FrameAsync(2);
            if (scenario == "unknown")
            {
                f.Receipt = Task.FromResult(false);
                check(!await f.Input.SendAsync(f.Connection, op, 1, 2, Tap, .5, .5) && f.Input.Lease.NeedsVerification &&
                    f.Signals.SequenceEqual([Down, Up]) && f.VacateAttempts == 0 && f.Reservation == (f.Target, op),
                    "actual pointer submission failure stays frozen");
                continue;
            }
            if (scenario == "drag")
            {
                check(await f.Input.SendAsync(f.Connection, op, 1, 2, Begin, .5, .5), "client button down");
                await f.FrameAsync(3);
                check(await f.Input.SendAsync(f.Connection, op, 2, 3, Update, .75, .75), "client drag accepted");
                await f.FrameAsync(4);
                check(!await f.Input.SendAsync(f.Connection, op, 3, 4, Update, 1, .5) &&
                    f.Points.SequenceEqual([(160, 120), (239, 179), (319, 120)]) &&
                    f.Signals.SequenceEqual([ShiftDown, Down, Move, Up, ShiftUp]) &&
                    f.ReleasedAt.SequenceEqual([(239, 179), (239, 179)]), "reject border and release at last client point");
            }
            else
            {
                f.ThrowOnPoint = scenario == "exception";
                check(!await f.Input.SendAsync(f.Connection, op, 1, 2, Tap, .5, 0) && f.Signals.Count == 0 &&
                    (f.ThrowOnPoint || f.Points.SequenceEqual([(160, 0)])), "non-client rejection before modifier");
            }
            check(!f.Input.Lease.NeedsVerification && f.Vacated == 1 && f.Reservation == null &&
                f.Completed.SequenceEqual([(op, true)]), "clean rejection releases exactly one reservation");
        }
    }

    private static async Task PreparationAsync(Action<bool, string> check)
    {
        await using (var stale = new AsyncFixture())
        {
            await stale.OpenAsync();
            await stale.FrameAsync(1);
            stale.Clock.Advance(350);
            check(await stale.Request(1) == null && stale.Preparations.Count == 0, "reject stale frame before preparing");
        }
        foreach (var reason in new[] { "new-frame", "cancel", "disconnect", "dispose", "stale", "failure" })
        {
            await using var f = new AsyncFixture();
            await f.OpenAsync();
            await f.FrameAsync(1);
            var prepare = Pending<bool>();
            f.Preparation = prepare.Task;
            var request = f.Request(1);
            check(!request.IsCompleted && f.Preparations.Single().Sequence == 101 && f.Reservation == null &&
                f.Prompt == null, "prepare outside Gate before occupancy");
            await using var duplicate = f.Bind(f.Window.ConnectionId);
            check(!await f.Input.StopAsync(duplicate) && !f.Preparing.IsCancellationRequested, "foreign prepare cancellation");
            switch (reason)
            {
                case "new-frame":
                    await f.FrameAsync(2);
                    check(await f.Request(2) == null && f.Preparations.Count == 1, "no overlapping prepare");
                    break;
                case "cancel": check(await f.Input.StopAsync(f.Connection), "cancel during prepare"); break;
                case "disconnect": f.Connection.Stop(); break;
                case "dispose": f.Input.Dispose(); break;
                case "stale": f.Clock.Advance(350); break;
                case "failure": prepare.SetException(new IOException()); break;
            }
            if (reason is "cancel" or "disconnect" or "dispose")
                check(await request == null && f.Preparing.IsCancellationRequested, "cancel before late prepare reply");
            prepare.TrySetResult(true);
            check(await request == null && f.Reservation == null && f.Prompt == null && f.VacateAttempts == 0,
                "no late reservation " + reason);
            if (reason == "new-frame")
            {
                f.Decision = () => Task.FromResult(true);
                check(await f.Request(2) != null && f.Preparations.Last().Sequence == 102, "new ack remains explicit");
            }
        }
    }

    private static async Task HeldAsync(Action<bool, string> check)
    {
        await using var f = new AsyncFixture();
        await f.OpenAsync();
        await f.FrameAsync(1);
        var request = f.Request(1);
        f.Clock.Advance(1500);
        await f.FrameAsync(2);
        check(!request.IsCompleted && f.Local("input-approve", f.Status.Review).Accepted, "approval can await a new frame");
        var op = (await request)!.Value;
        var stopped = f.Input.WhenStoppedAsync(f.Connection, op);
        f.Clock.Advance(1500);
        await f.FrameAsync(3);
        var shift = Pending<bool>();
        f.Receipt = shift.Task;
        var begin = f.Send(op, 1, 3, Begin);
        check(!begin.IsCompleted && f.Steps.Single().Sequence == 103, "first submit is ordered before yielding");
        await f.FrameAsync(4);
        f.Receipt = Task.FromResult(true);
        shift.SetResult(true);
        check(await begin && f.Steps.Count == 2 && ReferenceEquals(f.Steps[0], f.Steps[1]), "chord never substitutes a new ack");
        f.Clock.Advance(225);
        await f.FrameAsync(5);
        var pulse = Pending<bool>();
        f.Pulse = pulse.Task;
        var update = f.Send(op, 2, 5, Update);
        check(!update.IsCompleted && f.Pulses.Single().Sequence == 105 && !await f.Send(op, 3, 5, Update),
            "stationary update waits for a single pulse");
        pulse.SetResult(true);
        check(await update && !await f.Send(op, 3, 5, Update), "pulse requires a fresh frame");
        f.Clock.Advance(250);
        await f.FrameAsync(6);
        check(await f.Connection.HeartbeatAsync(default) && !stopped.IsCompleted && f.Pulses.Count == 1,
            "only an explicit step extends a hold");
        f.Clock.Advance(100);
        check(await stopped && f.Pulses.Count == 1 && f.Signals.SequenceEqual([ShiftDown, Down, Up, ShiftUp]),
            "playback cannot renew held input beyond 350ms");
    }

    private static async Task StopAsync(Action<bool, string> check)
    {
        foreach (var pending in new[] { true, false })
        {
            await using var f = new AsyncFixture();
            await f.OpenAsync();
            await f.FrameAsync(1);
            var request = f.Request(1);
            var op = f.Prompt!.Operation;
            if (!pending)
            {
                check(f.Local("input-approve", f.Status.Review).Accepted && await request == op, "approved before disconnect");
                await f.FrameAsync(2);
                check(await f.Send(op, 1, 2, Begin), "hold before disconnect");
            }
            var up = Pending<bool>();
            var entered = Signal();
            f.Release = signal =>
            {
                if (signal != Up) return Task.FromResult(true);
                entered.TrySetResult();
                return up.Task;
            };
            var vacate = Pending<bool>();
            f.Vacating = vacate.Task;
            var result = f.Input.WhenStoppedAsync(f.Connection, op);
            f.Connection.Stop();
            try
            {
                if (!pending)
                {
                    await entered.Task;
                    check(f.Signals.SequenceEqual([ShiftDown, Down, Up]) && f.VacateAttempts == 0,
                        "wait for Up before ShiftUp");
                }
                else await f.VacatingNow.Task;
                var local = f.Input.StopAsync(op);
                var peer = f.Input.StopAsync(f.Connection);
                var w4 = f.Input.Lease.StopForObservationAsync(f.Connection.ObservationId);
                check(ReferenceEquals(local, peer) && ReferenceEquals(peer, w4) && !local.IsCompleted &&
                    f.Stopped.IsCancellationRequested && !await f.Send(op, 2, 2, End), "immediate invalidation and shared release");
                up.SetResult(true);
                await f.VacatingNow.Task;
                check(f.VacateAttempts == 1 && !f.Window.Closing.Task.IsCompleted && !f.Connection.Released.IsCompleted &&
                    !local.IsCompleted && !result.IsCompleted && f.Reservation == (f.Target, op), "W4 joins cleanup before sender");
                vacate.SetResult(true);
                check(await local && await result && await f.Connection.Released && f.Completed.SequenceEqual([(op, true)]) &&
                    f.Vacated == 1 && (pending ? await request == null && f.Signals.Count == 0 :
                        f.Signals.SequenceEqual([ShiftDown, Down, Up, ShiftUp])), "one final release for all owners");
            }
            finally { up.TrySetResult(true); vacate.TrySetResult(true); }
        }
    }

    private static async Task VerificationAsync(Action<bool, string> check)
    {
        await using var f = new AsyncFixture();
        await f.OpenAsync();
        var op = await f.Approve(1);
        await f.FrameAsync(2);
        check(await f.Send(op, 1, 2, Begin), "held before uncertain pulse");
        await f.FrameAsync(3);
        f.Pulse = Task.FromException<bool>(new IOException());
        check(!await f.Send(op, 2, 3, Update) && f.Input.Lease.NeedsVerification && f.VacateAttempts == 0 &&
            f.Signals.SequenceEqual([ShiftDown, Down, Up, ShiftUp]), "failed pulse retains owner after reverse release");
        var proof = Pending<bool>();
        f.Verification = proof.Task;
        using var cancelled = new CancellationTokenSource();
        var verify = f.Input.VerifyReleasedLocallyAsync(op, cancelled.Token);
        await f.Verifying.Task;
        check(!await f.Input.VerifyReleasedLocallyAsync(op, default) && f.Verified == 1, "only one local verifier");
        cancelled.Cancel();
        proof.SetResult(true);
        check(!await verify && f.VacateAttempts == 0 && f.Reservation == (f.Target, op), "cancel before commit");
        f.Verification = Task.FromResult(true);
        var vacate = Pending<bool>();
        f.Vacating = vacate.Task;
        using var late = new CancellationTokenSource();
        var committed = f.Input.VerifyReleasedLocallyAsync(op, late.Token);
        await f.VacatingNow.Task;
        late.Cancel();
        check(!committed.IsCompleted && f.Input.Lease.NeedsVerification && !await f.Input.StopAsync(op),
            "never abandon vacate or report early success");
        vacate.SetResult(true);
        check(await committed && await f.Input.StopAsync(op) && f.Vacated == 1 && f.VacateAttempts == 1 &&
            f.Signals.Count == 4 && !f.Input.Lease.NeedsVerification, "commit survives a late deadline without replay");
    }

    private static async Task ReopenAsync(Action<bool, string> check)
    {
        foreach (var failure in new[] { "input", "sender", "source", "early-verify", "disposed" })
        {
            await using var f = new AsyncFixture();
            await f.OpenAsync();
            var op = await f.Approve(1);
            await f.FrameAsync(2);
            check(await f.Send(op, 1, 2, Begin), "held before stop " + failure);
            var drain = Pending<bool>();
            f.Window.CloseSender = drain.Task;
            f.Window.CloseSource = Task.FromResult(failure != "source");
            f.Release = signal => signal == Up ? throw new IOException() : Task.FromResult(true);
            var stopped = f.Observation.StopAsync(f.Connection.ObservationId);
            await f.Window.Closing.Task;
            check(f.Input.Lease.NeedsVerification && f.VacateAttempts == 0 && f.Signals.Count == 4,
                "partial release still attempts ShiftUp once");
            if (failure == "early-verify")
                check(await f.Input.VerifyReleasedLocallyAsync(op, default), "local recovery can precede media drain");
            drain.SetResult(failure != "sender");
            check(!await stopped, "failed stop result is immutable");
            if (failure != "early-verify")
            {
                check(f.Observation.NeedsVerification && f.BindDenied(), "unknown release blocks W4");
                if (failure == "disposed") await f.Observation.DisposeAsync();
                check(await f.Input.VerifyReleasedLocallyAsync(op, default), "trusted local verification");
            }
            check(f.Vacated == 1 && f.Signals.Count == 4 && f.Window.Events.Count(e => e == "sender") == 1 &&
                f.Window.Events.Count(e => e == "source") == 1, "recovery never repeats resource release");
            if (failure is "sender" or "source" or "disposed")
                check(f.Observation.NeedsVerification && f.BindDenied(), "W5 cannot reopen W4 after " + failure);
            else
            {
                check(!f.Observation.NeedsVerification, "input-only verification clears W4 freeze");
                await using var next = f.Bind(Guid.NewGuid());
                await f.OpenAsync(next);
                check(next.ObservationId != f.Connection.ObservationId && !await f.Connection.Released, "new W4 approval required");
            }
        }
    }

    private static async Task VacateFailureAsync(Action<bool, string> check)
    {
        await using var f = new AsyncFixture();
        await f.OpenAsync();
        var op = await f.Approve(1);
        await f.FrameAsync(2);
        f.Vacating = Task.FromResult(false);
        check(!await f.Send(op, 1, 2, Tap) && f.Input.Lease.NeedsVerification && f.VacateAttempts == 1 &&
            f.Signals.SequenceEqual([ShiftDown, Down, Up, ShiftUp]), "unconfirmed vacate retains original owner");
        f.Verification = Task.FromResult(false);
        check(!await f.Input.VerifyReleasedLocallyAsync(op, default) && f.VacateAttempts == 1,
            "negative local proof cannot retry vacate");
        f.Verification = Task.FromResult(true);
        f.Vacating = Task.FromException<bool>(new IOException());
        check(!await f.Input.VerifyReleasedLocallyAsync(op, default) && f.VacateAttempts == 2 &&
            f.Reservation == (f.Target, op) && f.Input.Lease.NeedsVerification, "failed verified vacate stays frozen");
        f.Vacating = Task.FromResult(true);
        check(await f.Input.VerifyReleasedLocallyAsync(op, default) && f.VacateAttempts == 3 && f.Vacated == 1 &&
            f.Signals.Count == 4 && !f.Input.Lease.NeedsVerification, "explicit verification never resends release");
    }
}
