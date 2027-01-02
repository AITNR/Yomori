using Yomori.Lan;
using static Yomori.Lan.WebInputAction;
using static Yomori.Lan.WebInputSignal;
using static Yomori.Lan.LanInputPhase;

int checks = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
    checks++;
}

async Task OriginalPrompt()
{
    await using (var denied = new Fixture())
    {
        denied.Window.Approval = Task.FromResult(false);
        Check(await denied.Connection.RequestOfferAsync("visible", default) == null && denied.Connection.ApprovedPrompt == null,
            "denied observation has no approved prompt");
    }
    await using var f = new Fixture();
    var connection = f.Connection;
    Check(connection.ApprovedPrompt == null, "no request yet");
    var decision = SyntheticWindow.Pending<bool>();
    f.Window.Approval = decision.Task;
    var offer = connection.RequestOfferAsync("visible", default);
    Check(!offer.IsCompleted && connection.ApprovedPrompt == null, "pending observation");
    decision.SetResult(true);
    Check(await offer == "offer" && connection.ApprovedPrompt == null, "no prompt until streaming");
    Check(await connection.AcceptAnswerAsync("answer", default) && ReferenceEquals(f.Source, connection.ApprovedPrompt),
        "stream owns the exact approval snapshot");
    await f.Window.ReadingAsync();
    await f.FrameAsync(1);
    Check(await f.Request(1, f.Source with { }) == null && f.Prompt == null, "reject reconstructed snapshot");
    var pending = f.Request(1, connection.ApprovedPrompt!);
    Check(!pending.IsCompleted && f.Status.Phase == Pending, "original snapshot still usable");
    f.Window.Changed.Cancel();
    Check(connection.ApprovedPrompt == null && await pending == null && await connection.Released &&
        connection.ApprovedPrompt == null, "invalidated snapshot is never returned again");
}

async Task Frames()
{
    await using (var off = new Fixture(enabled: false))
    {
        await off.OpenAsync();
        await off.FrameAsync(1);
        Check(await off.Request(1) == null && off.Reservation == null && off.Prompt == null, "default closed");
    }
    await using var f = new Fixture();
    await f.OpenAsync();
    var original = f.Source;
    await using var peer = f.Bind(Guid.NewGuid(), f.Window.Pair("second"));
    await using var other = f.Bind(Guid.NewGuid());
    await f.FrameAsync(uint.MaxValue, acknowledge: false);
    Check(await f.Request(uint.MaxValue) == null, "send is not ack");
    await f.Connection.AcknowledgeAsync(uint.MaxValue, default);
    Check(await f.Request(101) == null, "internal sequence never selects an RTP frame");
    foreach (var changed in new[] { original with { DeviceId = peer.Grant.DeviceId }, original with { ConnectionId = Guid.NewGuid() },
        original with { Workspace = Guid.NewGuid() }, original with { Epoch = Guid.NewGuid() }, original with { Channel = "other" },
        original with { ObservationId = Guid.NewGuid() }, original with { TargetGeneration = Guid.NewGuid() } })
        Check(await f.Request(uint.MaxValue, changed) == null, "original W4 binding");
    Check(await f.Request(uint.MaxValue, connection: other) == null && await f.Request(uint.MaxValue, connection: peer) == null,
        "only the original connection may request");
    Check(f.Prompt == null && f.Reservation == null, "no prompt on invalid evidence");
    var pending = f.Request(uint.MaxValue);
    var review = f.Status.Review!;
    var op = f.Prompt!.Operation;
    Check(!pending.IsCompleted && f.Status.Phase == Pending && f.Reservation == (f.Target, op), "reserved while waiting");
    Check(review.DeviceId == f.Window.DeviceId && review.ConnectionId == f.Window.ConnectionId &&
        review.ConfigVersion == f.Target.ConfigVersion && review.Binding == f.Target.Binding && review.Instance == f.Target.Instance &&
        review.WindowTitle == f.Window.Window.Title && review.ExpiresAt == f.Clock.GetUtcNow().AddSeconds(60), "trusted review");
    Check(!await f.Send(op, 1, uint.MaxValue, Tap) && f.Signals.Count == 0, "no pending action");
    Check(f.Local("input-approve", review).Accepted && await pending == op, "desktop approval");
    Check(f.Signals.Count == 0 && !await f.Send(op, 1, uint.MaxValue, Tap), "request frame consumed, nothing queued");
    await f.Connection.AcknowledgeAsync(uint.MaxValue, default);
    Check(!await f.Send(op, 1, uint.MaxValue, Tap), "ack replay cannot rearm");
    await f.FrameAsync(0);
    Check(!await f.Input.SendAsync(other, op, 1, 0, Begin) && !await f.Input.SendAsync(peer, op, 1, 0, Begin), "foreign sender");
    Check(!await f.Send(Guid.NewGuid(), 1, 0, Begin) && !await f.Send(op, 1, 102, Begin), "operation and RTP required");
    Check(await f.Send(op, 1, 0, Begin) && !await f.Send(op, 2, 0, Update), "zero after wrap is single use");
    await f.FrameAsync(1);
    Check(!await f.Send(op, 3, 1, End) && !await f.Send(op, 2, 1, End), "gap and consumed frame");
    await f.FrameAsync(2);
    await f.FrameAsync(3);
    Check(!await f.Send(op, 2, 2, End) && await f.Send(op, 2, 3, End), "new ack retires old");
    Check(f.Signals.SequenceEqual([ShiftDown, Down, Up, ShiftUp]) && f.Completed.SequenceEqual([(op, true)]) &&
        f.Reservation == null && f.Status.Phase == Idle && f.Stopped.IsCancellationRequested, "reverse release once");
    await f.FrameAsync(4);
    Check(!await f.Send(op, 3, 4, Tap) && !f.Local("input-approve", review).Accepted, "one operation only");
    var next = f.Request(4);
    Check(!next.IsCompleted && f.Status.Review != review && f.Local("input-deny", f.Status.Review).Accepted &&
        await next == null && f.Vacated == 2, "independent local decision");
}

async Task FrameRaces()
{
    await using var f = new Fixture();
    await f.OpenAsync();
    await f.FrameAsync(10);
    f.Clock.Advance(350);
    Check(await f.Request(10) == null && f.Prompt == null, "W5 capture deadline stricter than W4");
    await f.FrameAsync(11);
    await f.FrameAsync(12, acknowledge: false);
    f.OnInspect = () => f.Connection.AcknowledgeAsync(12, default).GetAwaiter().GetResult();
    Check(await f.Request(11) == null && f.Reservation == null, "new ack between consumption and request");
    f.OnInspect = null;
    var op = await f.Approve(13);
    await f.FrameAsync(14);
    await f.FrameAsync(15, acknowledge: false);
    f.OnInspect = () => f.Connection.AcknowledgeAsync(15, default).GetAwaiter().GetResult();
    Check(!await f.Send(op, 1, 14, Tap) && f.Signals.Count == 0, "do not substitute newer send evidence");
    f.OnInspect = null;
    Check(await f.Send(op, 1, 15, Tap), "explicit newer RTP reference");
}

async Task PendingDecisions()
{
    foreach (var reason in new[] { "local", "disconnect", "unpair", "window", "stale", "dispose", "disable", "late" })
    {
        await using var f = new Fixture();
        await f.OpenAsync();
        var ignored = SyntheticWindow.Pending<bool>();
        if (reason == "late") f.Decision = () => ignored.Task;
        await f.FrameAsync(1);
        var request = f.Request(1);
        var operation = f.Prompt!.Operation;
        var review = f.Status.Review;
        await f.FrameAsync(2);
        Check(!request.IsCompleted && await f.Request(2) == null && !await f.Send(operation, 1, 2, Tap), "no pending queue");
        switch (reason)
        {
            case "local": Check(f.Local("input-stop", review).Accepted, "stop pending"); break;
            case "disconnect": f.Window.Disconnect.Cancel(); break;
            case "unpair": Check(f.Window.Pairing.Revoke(f.Window.DeviceId), "revoke active pairing"); break;
            case "window":
                f.Target = f.Target with { ProcessStarted = f.Target.ProcessStarted + 1 };
                Check(f.Local("input-approve", review).Accepted, "desktop accepted before recheck"); break;
            case "stale": f.Clock.Advance(350); break;
            case "dispose": f.Input.Dispose(); break;
            case "disable": Check(f.Local("input-disable").Accepted, "disabled during prompt"); break;
            case "late": Check(await f.Input.StopAsync(operation), "stop approval ignoring cancellation"); break;
        }
        Check(await request == null && f.Reservation == null && f.Stopped.IsCancellationRequested && f.Status.Phase == Idle,
            $"{reason} cancels the first decision and frees ownership");
        ignored.TrySetResult(true);
        Check(f.Completed.SequenceEqual([(operation, true)]) && f.Vacated == 1 && f.Signals.Count == 0 &&
            !await f.Send(operation, 1, 2, Tap), $"{reason} cannot replay");
    }
    await using var denied = new Fixture();
    await denied.OpenAsync();
    foreach (Func<Task<bool>> decide in new Func<Task<bool>>[] { () => throw new IOException(),
        () => Task.FromException<bool>(new IOException()), () => Task.FromResult(false) })
    {
        denied.Decision = decide;
        uint rtp = (uint)denied.Vacated + 1;
        await denied.FrameAsync(rtp);
        Check(await denied.Request(rtp) == null && denied.Reservation == null && denied.Signals.Count == 0, "refusal or exception");
    }
}

async Task Reconnect()
{
    await using var f = new Fixture();
    await f.OpenAsync();
    await f.FrameAsync(4);
    var original = f.Source;
    var request = f.Request(4);
    var review = f.Status.Review;
    var old = f.Prompt!.Operation;
    f.Connection.Stop();
    Check(f.Connection.ApprovedPrompt == null && await f.Connection.Released && await request == null &&
        f.Reservation == null, "disconnect cancels pending review");
    var id = Guid.NewGuid();
    await using var next = f.Bind(id);
    f.Target = f.Target with { Source = f.Target.Source with { ConnectionId = id } };
    await f.OpenAsync(next);
    Check(!ReferenceEquals(next.ApprovedPrompt, original) && f.Connection.ApprovedPrompt == null,
        "replacement stream cannot reopen old snapshot");
    await f.FrameAsync(4, connection: next);
    Check(await f.Request(4, original, next) == null && !await f.Input.SendAsync(next, old, 1, 4, Tap), "no reconnect inheritance");
    var second = f.Request(4, connection: next);
    Check(!await f.Input.StopAsync(f.Connection) && !f.Local("input-approve", review).Accepted && !second.IsCompleted &&
        f.Signals.Count == 0, "old connection cannot stop or approve a new attempt");
    Check(f.Local("input-approve", f.Status.Review).Accepted && await second is { } op && op != old, "fresh connection approval");
}

async Task ConnectionStop()
{
    await using var f = new Fixture();
    await f.OpenAsync();
    await using var duplicate = f.Bind(f.Window.ConnectionId);
    await using var peer = f.Bind(Guid.NewGuid(), f.Window.Pair("other"));
    Check(!await f.Input.StopAsync(f.Connection), "no fictitious release before first request");
    await f.FrameAsync(1);
    var pending = f.Request(1);
    var review = f.Status.Review;
    Check(!await f.Input.StopAsync(duplicate) && !await f.Input.StopAsync(peer) && !pending.IsCompleted,
        "neither matching IDs nor another paired device can cancel the prompt");
    Check(await f.Input.StopAsync(f.Connection) && await pending == null && await f.Input.StopAsync(f.Connection) &&
        !await f.Input.StopAsync(duplicate) && !f.Local("input-approve", review).Accepted && f.Vacated == 1 &&
        f.Status.Phase == Idle && f.Signals.Count == 0, "pending cancellation without operation ID");
    var op = await f.Approve(2);
    await f.FrameAsync(3);
    Check(await f.Send(op, 1, 3, Begin) && !await f.Input.StopAsync(duplicate) && f.Reservation == (f.Target, op),
        "connection object also required after approval");
    Check(await f.Input.StopAsync(f.Connection) && await f.Input.StopAsync(f.Connection) && await f.Input.StopAsync(op) &&
        f.Vacated == 2 && f.Signals.SequenceEqual([ShiftDown, Down, Up, ShiftUp]), "approved cancellation is idempotent");
    var frozen = await f.Approve(4);
    await f.FrameAsync(5);
    f.FailRelease = true;
    Check(await f.Send(frozen, 1, 5, Begin) && !await f.Input.StopAsync(f.Connection) &&
        !await f.Input.StopAsync(f.Connection) && !await f.Input.StopAsync(frozen) && f.Reservation == (f.Target, frozen) &&
        f.Vacated == 2 && f.Signals.Count == 8 && f.Status.Phase == ReleaseUnknown, "repeat stop preserves failed release");
}

async Task Stops()
{
    foreach (var reason in new[] { "local", "disconnect", "unpair", "expiry", "no-window", "inspect", "replaced", "dispose" })
    {
        await using var f = new Fixture();
        await f.OpenAsync();
        var op = await f.Approve(8);
        await f.FrameAsync(9);
        Check(await f.Send(op, 1, 9, Begin), "held");
        Check(!await f.Input.StopAsync(Guid.NewGuid()) && f.Reservation == (f.Target, op), "foreign stop denied");
        switch (reason)
        {
            case "local": Check(f.Local("input-stop", f.Status.Review).Accepted, "desktop stop"); break;
            case "disconnect": f.Window.Disconnect.Cancel(); break;
            case "unpair": Check(f.Window.Pairing.Revoke(f.Window.DeviceId), "held pairing revoked"); break;
            case "expiry": f.Clock.Advance(350); break;
            case "no-window":
            case "inspect":
                f.Window.NoWindow = reason == "no-window";
                f.Window.ThrowInspect = reason == "inspect";
                Check(!await f.Connection.HeartbeatAsync(default), "lost W4 window"); break;
            case "replaced":
                f.Target = f.Target with { AgentGeneration = Guid.NewGuid() };
                await f.FrameAsync(10);
                Check(!await f.Send(op, 2, 10, Update), "target replaced during gesture"); break;
            case "dispose": f.Input.Dispose(); break;
        }
        if (f.Connection.Invalidated) Check(await f.Connection.Released, "W4 waited for input release");
        Check(f.Completed.SequenceEqual([(op, true)]) && f.Stopped.IsCancellationRequested && f.Status.Phase == Idle &&
            f.Reservation == null && f.Vacated == 1 && f.Signals.SequenceEqual([ShiftDown, Down, Up, ShiftUp]), reason);
        Check(!f.Window.InputReleased.Task.IsCompleted && !await f.Send(op, 2, 9, End), "no fallback or duplicate release");
    }
}

async Task Blocked()
{
    await using var f = new Fixture();
    await f.OpenAsync();
    var op = await f.Approve(8);
    await f.FrameAsync(9);
    var receipt = SyntheticWindow.Pending<bool>();
    f.Receipt = receipt.Task;
    var send = f.Send(op, 1, 9, Begin);
    await f.FrameAsync(10);
    Check(!send.IsCompleted && !await f.Send(op, 2, 10, End), "no overlapping sends");
    var media = SyntheticWindow.Pending<uint?>();
    f.Window.Send = media.Task;
    f.Window.Frames.Writer.TryWrite(f.Window.Frame(1000));
    await f.Window.SlowSend.Task;
    try
    {
        f.Connection.Stop();
        Check(!await send && !f.Connection.Released.IsCompleted && f.Reservation == (f.Target, op) &&
            f.Signals.SequenceEqual([ShiftDown, ShiftUp]), "release attempted during blocked media and input");
        Check(f.Status.Phase == ReleaseUnknown && f.Input.Lease.NeedsVerification && f.Completed.SequenceEqual([(op, false)]),
            "unconfirmed submit freezes input");
    }
    finally { media.TrySetResult(11); receipt.TrySetResult(true); }
    Check(!await f.Connection.Released && f.Signals.Count == 2 && f.Vacated == 0, "late receipt cannot send or vacate");
}

async Task Recovery()
{
    await using var f = new Fixture();
    await f.OpenAsync();
    var op = await f.Approve(20);
    var review = f.Status.Review;
    f.FailRelease = true;
    await f.FrameAsync(21);
    Check(!await f.Send(op, 1, 21, Tap) && f.Signals.SequenceEqual([ShiftDown, Down, Up, ShiftUp]), "unverified up");
    Check(f.Status is { Phase: ReleaseUnknown, CanVerify: true, Enabled: false } && f.Reservation == (f.Target, op) &&
        !await f.Input.StopAsync(op) && !f.Local("input-enable").Accepted, "freeze retained");
    await f.FrameAsync(22);
    Check(await f.Request(22) == null && f.Completed.SequenceEqual([(op, false)]), "frozen operation is exclusive");
    Check(!await f.Input.VerifyReleasedLocallyAsync(Guid.NewGuid(), default) &&
        !await f.Input.VerifyReleasedLocallyAsync(op, new(true)) && f.Verified == 0, "wrong operation and cancelled proof");

    void Verify(LanInputPhase expected, string label)
    {
        Check(f.Local("input-verify-release", review).Accepted, "explicit local verification");
        Check(SpinWait.SpinUntil(() => f.Status.Phase == expected, TimeSpan.FromSeconds(3)), label);
    }
    Verify(ReleaseUnknown, "missing proof");
    f.VerifiedTarget = f.Target with { Window = f.Target.Window + 1 };
    Verify(ReleaseUnknown, "other window");
    f.VerifiedTarget = f.Target;
    f.FailVacate = true;
    Verify(ReleaseUnknown, "failed reservation cleanup");
    f.FailVacate = false;
    f.OnVerify = () => f.Clock.Advance(4000);
    Verify(ReleaseUnknown, "timeout before commit");
    Check(!await f.Input.StopAsync(f.Connection) && f.Verified == 4 && f.Reservation == (f.Target, op) &&
        f.Vacated == 0 && f.Input.Lease.NeedsVerification,
        "late proof cannot clear Host occupancy");
    f.OnVerify = null;
    f.OnVacate = () => f.Clock.Advance(4000);
    Verify(Idle, "timeout after commit still updates desktop");
    Check(await f.Input.StopAsync(f.Connection) && await f.Input.StopAsync(op) &&
        f.Verified == 5 && f.Reservation == null && f.Vacated == 1 && !f.Input.Lease.NeedsVerification &&
        f.Status is { Enabled: false, CanVerify: false } && !f.Local("input-verify-release", review).Accepted &&
        f.Signals.SequenceEqual([ShiftDown, Down, Up, ShiftUp]), "consistent unlock without replay");
    f.OnVacate = null;
    Check(f.Local("input-enable").Accepted && await f.Approve(23) != op, "explicit re-enable and fresh approval");
}

async Task StopNotifications()
{
    await using var f = new Fixture();
    await f.OpenAsync();
    await using var duplicate = f.Bind(f.Window.ConnectionId);
    var op = await f.Approve(1);
    var stopped = f.Input.WhenStoppedAsync(f.Connection, op);
    Check(!stopped.IsCompleted && ReferenceEquals(stopped, f.Input.WhenStoppedAsync(f.Connection, op)),
        "one non-mutating subscription per attempt");
    Check(!await f.Input.WhenStoppedAsync(duplicate, op) && !await f.Input.WhenStoppedAsync(f.Connection, Guid.NewGuid()) &&
        !stopped.IsCompleted, "same id, wrong object or operation");
    Check(await f.Input.StopAsync(f.Connection) && await stopped && await f.Input.WhenStoppedAsync(f.Connection, op) &&
        !await f.Input.WhenStoppedAsync(duplicate, op) && f.Vacated == 1, "immediate stop and late subscription");
    var second = await f.Approve(2);
    var secondStop = f.Input.WhenStoppedAsync(f.Connection, second);
    f.FailRelease = true;
    await f.FrameAsync(3);
    Check(!await f.Send(second, 1, 3, Tap) && !await secondStop && !await f.Input.WhenStoppedAsync(f.Connection, second) &&
        !await f.Input.WhenStoppedAsync(f.Connection, op) && await stopped, "unknown release and retired notifications");
}

async Task Run()
{
    await OriginalPrompt();
    await Frames();
    await FrameRaces();
    await PendingDecisions();
    await Reconnect();
    await ConnectionStop();
    await StopNotifications();
    await Stops();
    await Blocked();
    await Recovery();
    await AsyncHostChecks.RunAsync(Check);
}
await Run().WaitAsync(TimeSpan.FromSeconds(20));
Console.WriteLine($"WebInputSessionChecks PASS ({checks} checks)");
