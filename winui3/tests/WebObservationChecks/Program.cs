using Yomori.Lan;
using static Checks;
using static System.TimeSpan;

Admission();
ApprovalAndGeneration();
OpeningAndRelease();
FrameEvidence();
ReopenedStream();
Expiry();
Competition();
Console.WriteLine($"WebObservationChecks PASS ({Count} checks)");

static void Admission()
{
    using var f = new Fixture();
    var (lease, target, connection) = (f.Lease, f.Target, f.Connection);
    using var disabled = new WebObservationLease(target.Workspace, target.Epoch, clock: new TestClock());
    Check(!disabled.TryRequest(connection, target, out _), "independent opt-in required");
    foreach (var bad in new WebObservationTarget?[]
    {
        null, target with { DeviceId = Guid.Empty }, target with { ConnectionId = Guid.Empty },
        target with { Workspace = Guid.NewGuid() }, target with { Epoch = Guid.NewGuid() },
        target with { TargetGeneration = Guid.Empty }, target with { Channel = "" },
        target with { Channel = "A" }, target with { Channel = "hidden" }
    })
        Check(!lease.TryRequest(connection, bad, out var id) && id == Guid.Empty, "invalid or invisible target");
    foreach (var bad in new[]
    {
        connection with { Workspace = Guid.NewGuid() }, connection with { DeviceId = Guid.NewGuid() },
        connection with { ConnectionId = Guid.NewGuid() }, connection with { Channels = [] },
        connection with { Revoked = default }, connection with { Disconnected = default },
        connection with { Revoked = new(true) }, connection with { Disconnected = new(true) },
        connection with { ExpiresAt = f.Clock.GetUtcNow() }
    })
        Check(!lease.TryRequest(bad, target, out _), "wrong or expired authority");
    Check(lease.State == WebObservationState.Idle, "rejections leave no owner");
}

static void ApprovalAndGeneration()
{
    using var f = new Fixture();
    var (lease, target) = (f.Lease, f.Target);
    var first = f.Request();
    Check(!lease.CompleteOpen(first, target, true) && !lease.TryRenew(first, target) &&
        !lease.TryRecordSentFrame(first, target, 1, f.Now), "no activity before local approval");
    Check(!lease.ApproveLocally(Guid.NewGuid(), target, true, out _) && lease.State == WebObservationState.Pending,
        "unrelated decision ignored");
    Check(!lease.ApproveLocally(first, target, false, out var denied) && denied.IsCancellationRequested &&
        lease.State == WebObservationState.Idle, "local refusal");
    var second = f.Request();
    Check(first != second && !lease.ApproveLocally(first, target, true, out _), "one decision per request");
    Check(!lease.ApproveLocally(second, target with { TargetGeneration = Guid.NewGuid() }, true, out _) &&
        lease.State == WebObservationState.Idle, "window changed during prompt");
    Check(lease.Revoke(f.Request()) && lease.State == WebObservationState.Idle, "cancel prompt without opening");

    foreach (var changed in new WebObservationTarget?[]
    {
        null, target with { Epoch = Guid.NewGuid() }, target with { Workspace = Guid.NewGuid() },
        target with { DeviceId = Guid.NewGuid() }, target with { ConnectionId = Guid.NewGuid() },
        target with { Channel = "b" }, target with { TargetGeneration = Guid.NewGuid() }
    })
    {
        var id = f.Start();
        Check(!lease.TryRecordSentFrame(id, changed, 1, f.Now) && f.Stopped.IsCancellationRequested,
            "target change before dispatch cancels stream");
        Check(!lease.TryRecordSentFrame(id, target, 1, f.Now) && lease.ConfirmReleased(id, true),
            "old target cannot restore approval");
    }
    Check(!lease.TryRenew(f.Start(), target with { TargetGeneration = Guid.NewGuid() }) &&
        f.Stopped.IsCancellationRequested, "revalidate target on heartbeat");
}

static void OpeningAndRelease()
{
    using var f = new Fixture();
    var (lease, target) = (f.Lease, f.Target);
    var id = f.Begin();
    Check(!lease.ApproveLocally(id, target, true, out _) && !lease.TryRecordSentFrame(id, target, 1, f.Now),
        "open once, no early frame");
    Check(lease.Revoke(id) && f.Stopped.IsCancellationRequested && lease.State == WebObservationState.StoppingOpen,
        "revoke in flight");
    Check(!lease.ConfirmReleased(id, true) && !lease.TryRequest(f.Connection, target, out _), "wait for open to return");
    Check(!lease.CompleteOpen(id, target, true) && lease.State == WebObservationState.AwaitingRelease,
        "late open only drains");
    Check(!lease.ConfirmReleased(id, false) && !lease.ConfirmReleased(Guid.NewGuid(), true) &&
        !lease.TryRequest(f.Connection, target, out _), "unconfirmed release blocks reuse");
    Check(lease.ConfirmReleased(id, true) && !lease.ConfirmReleased(id, true), "confirm exactly once");
    var failed = f.Begin();
    Check(!lease.CompleteOpen(failed, target, false) && f.Stopped.IsCancellationRequested &&
        lease.ConfirmReleased(failed, true), "negotiation failure closes");
    var moved = f.Begin();
    Check(!lease.CompleteOpen(moved, target with { TargetGeneration = Guid.NewGuid() }, true) &&
        f.Stopped.IsCancellationRequested && lease.ConfirmReleased(moved, true), "revalidate after open");
    var live = f.Start();
    Check(!lease.Revoke(id) && !lease.CompleteOpen(id, target, false) && !lease.ConfirmReleased(id, true) &&
        lease.TryRenew(live, target), "stale callbacks do not affect new holder");
    Check(!lease.ConfirmReleased(live, true), "no release while active");
    f.Disconnected.Cancel();
    Check(f.Stopped.IsCancellationRequested && lease.State == WebObservationState.AwaitingRelease &&
        !lease.TryRenew(live, target), "disconnect stops without polling");
    using var reconnect = new CancellationTokenSource();
    var next = target with { ConnectionId = Guid.NewGuid() };
    var connection = f.Connection with { ConnectionId = next.ConnectionId, Disconnected = reconnect.Token };
    Check(!lease.TryRequest(connection, next, out _) && lease.ConfirmReleased(live, true), "reconnect waits for cleanup");
    Check(lease.TryRequest(connection, next, out var request) && !lease.ApproveLocally(live, target, true, out _) &&
        lease.State == WebObservationState.Pending && request != live, "reconnect requires approval");
    f.Revoked.Cancel();
    Check(lease.State == WebObservationState.Idle, "pairing revoked while awaiting approval");
}

static void FrameEvidence()
{
    using var f = new Fixture();
    var (lease, target) = (f.Lease, f.Target);
    var id = f.Start();
    Check(!lease.TryGetAcknowledgedFrame(target, out _) && !lease.TryAcknowledge(id, target, 1), "no evidence on open");
    Check(!lease.TryRecordSentFrame(id, target, 0, f.Now) && !lease.TryRecordSentFrame(id, target, 1, f.Now - 1) &&
        !lease.TryRecordSentFrame(id, target, 1, f.Now + 1), "reject invalid sequence and capture time");
    var captured = f.Now;
    f.Clock.Advance(FromMilliseconds(10));
    Check(lease.TryRecordSentFrame(id, target, 1, captured) && !lease.TryRecordSentFrame(id, target, 1, captured) &&
        lease.TryRecordSentFrame(id, target, 3, f.Now), "source frames may skip but never repeat");
    Check(!lease.TryRecordSentFrame(id, target, 4, captured) && !lease.TryGetAcknowledgedFrame(target, out _),
        "capture cannot regress, sending alone grants nothing");
    Check(!lease.TryAcknowledge(Guid.NewGuid(), target, 1) && !lease.TryAcknowledge(id, target, 2) &&
        !lease.TryAcknowledge(id, target, 4), "wrong stream or unsent frame");
    Check(lease.TryAcknowledge(id, target, 1) && !lease.TryAcknowledge(id, target, 1) &&
        !lease.TryGetAcknowledgedFrame(target with { ConnectionId = Guid.NewGuid() }, out _), "ack tied to stream and connection");
    Check(lease.TryGetAcknowledgedFrame(target, out var ack) && ack.ObservationId == id && ack.Sequence == 1 &&
        ack.Target == target && ack.CapturedAt == captured && ack.SentAt == f.Now && ack.Revoked == f.Stopped,
        "Host times and live cancellation evidence for input");
    Check(ack!.ToString() == nameof(WebObservationFrame) && target.ToString() == nameof(WebObservationTarget) &&
        f.Connection.ToString() == nameof(WebObservationConnection), "diagnostics omit identifiers");
    Check(lease.TryAcknowledge(id, target, 3) && !lease.TryAcknowledge(id, target, 1), "out of order ack");
    f.Clock.Advance(FromSeconds(1));
    Check(!lease.TryGetAcknowledgedFrame(target, out _) && !lease.TryRecordSentFrame(id, target, 4, captured),
        "stale evidence and stale capture rejected");
    for (var seq = 4; seq <= 68; ++seq)
        Check(lease.TryRecordSentFrame(id, target, seq, f.Now), "bounded evidence window");
    Check(!lease.TryAcknowledge(id, target, 4) && lease.TryAcknowledge(id, target, 68), "slow reader cannot recover evicted frame");
    f.Revoked.Cancel();
    Check(ack.Revoked.IsCancellationRequested && !lease.TryGetAcknowledgedFrame(target, out _) &&
        !lease.TryRecordSentFrame(id, target, 69, f.Now) && !lease.TryAcknowledge(id, target, 68), "revocation clears all evidence");
}

static void ReopenedStream()
{
    using var f = new Fixture();
    var (lease, target) = (f.Lease, f.Target);
    var old = f.Start();
    Check(lease.TryRecordSentFrame(old, target, 1, f.Now) && lease.TryAcknowledge(old, target, 1), "first stream frame");
    Check(lease.TryGetAcknowledgedFrame(target, out var previous), "first stream evidence");
    Check(lease.Revoke(old) && lease.ConfirmReleased(old, true), "first stream closed");
    var next = f.Start();
    Check(next != old && previous!.Revoked.IsCancellationRequested && !lease.TryGetAcknowledgedFrame(target, out _),
        "same device, connection and window still require new evidence");
    Check(lease.TryRecordSentFrame(next, target, 1, f.Now) && !lease.TryAcknowledge(old, target, 1) &&
        !lease.TryGetAcknowledgedFrame(target, out _), "late acknowledgement cannot cross identical frame numbers");
    Check(lease.TryAcknowledge(next, target, 1) && lease.TryGetAcknowledgedFrame(target, out var frame) &&
        frame.ObservationId == next && !frame.Revoked.IsCancellationRequested, "new acknowledgement belongs to the new stream");
}

static void Expiry()
{
    using var f = new Fixture();
    var (lease, target) = (f.Lease, f.Target);
    var id = f.Request();
    f.Clock.Advance(FromSeconds(30), fire: false);
    Check(!lease.ApproveLocally(id, target, true, out _), "deadline checked even if timer late");
    var ending = f.Connection with { ExpiresAt = f.Clock.GetUtcNow().AddSeconds(1) };
    Check(lease.TryRequest(ending, target, out var endingId), "pairing about to expire");
    f.Clock.AdvanceAfterNextUtcRead = FromSeconds(1);
    Check(!lease.ApproveLocally(endingId, target, true, out var expired) && expired.IsCancellationRequested &&
        lease.State == WebObservationState.Idle, "no outstanding open if pairing expires inside approval");
    var opening = f.Begin();
    f.Clock.Advance(FromSeconds(15));
    Check(f.Stopped.IsCancellationRequested && !lease.CompleteOpen(opening, target, true) &&
        lease.ConfirmReleased(opening, true), "stalled open timer");
    var live = f.Start();
    f.Clock.Advance(FromSeconds(14));
    Check(!f.Stopped.IsCancellationRequested && lease.TryRenew(live, target), "contact before deadline");
    f.Clock.Advance(FromSeconds(1));
    Check(!f.Stopped.IsCancellationRequested, "early timer rearms");
    f.Clock.Advance(FromSeconds(14));
    Check(f.Stopped.IsCancellationRequested && lease.ConfirmReleased(live, true), "contact expiry without calls");
    var renewed = f.Start();
    for (var i = 1; i < 30; ++i)
    {
        f.Clock.Advance(FromSeconds(10));
        Check(lease.TryRenew(renewed, target), "renew within local limit");
    }
    f.Clock.Advance(FromSeconds(10));
    Check(f.Stopped.IsCancellationRequested && !lease.TryRenew(renewed, target) && lease.ConfirmReleased(renewed, true),
        "heartbeats never extend hard deadline");
    var grant = f.Connection with { ExpiresAt = f.Clock.GetUtcNow().AddSeconds(2) };
    Check(lease.TryRequest(grant, target, out var shortId), "short pairing");
    Check(lease.ApproveLocally(shortId, target, true, out var cancelled) && lease.CompleteOpen(shortId, target, true),
        "open under short pairing");
    f.Clock.Advance(FromSeconds(2));
    Check(cancelled.IsCancellationRequested && lease.ConfirmReleased(shortId, true), "pairing expiry wins");
    var last = f.Start();
    lease.Dispose();
    Check(f.Stopped.IsCancellationRequested && lease.ConfirmReleased(last, true) && !lease.TryRequest(f.Connection, target, out _),
        "service stop permanently closes owner");
}

static void Competition()
{
    using var f = new Fixture();
    var (lease, target) = (f.Lease, f.Target);
    var other = target with { DeviceId = Guid.NewGuid(), ConnectionId = Guid.NewGuid() };
    var peer = f.Connection with { DeviceId = other.DeviceId, ConnectionId = other.ConnectionId };
    var requests = new Guid[32];
    Parallel.For(0, requests.Length, i => lease.TryRequest(i % 2 == 0 ? f.Connection : peer,
        i % 2 == 0 ? target : other, out requests[i]));
    var winner = Array.FindIndex(requests, id => id != Guid.Empty);
    Check(winner >= 0 && requests.Count(id => id != Guid.Empty) == 1, "single workspace reservation across devices");
    var id = requests[winner];
    var current = winner % 2 == 0 ? target : other;
    var decisions = 0;
    Parallel.For(0, requests.Length, _index =>
    {
        if (lease.ApproveLocally(id, current, true, out _)) Interlocked.Increment(ref decisions);
    });
    Check(decisions == 1 && lease.CompleteOpen(id, current, true), "one concurrent approval can open");
    Check(!lease.TryRequest(f.Connection, target, out _) && !lease.TryRequest(peer, other, out _), "same and rival devices excluded");
    Parallel.Invoke(() => lease.Revoke(id), () => lease.TryRecordSentFrame(id, current, 1, f.Now),
        () => lease.TryAcknowledge(id, current, 1));
    Check(lease.State == WebObservationState.AwaitingRelease && !lease.TryGetAcknowledgedFrame(current, out _) &&
        !lease.TryRecordSentFrame(id, current, 2, f.Now), "revoke wins over concurrent evidence");
}

internal static class Checks
{
    public static int Count { get; private set; }
    public static void Check(bool passed, string name)
    {
        if (!passed) throw new InvalidOperationException(name);
        ++Count;
    }
}

internal sealed class Fixture : IDisposable
{
    public readonly TestClock Clock = new();
    public readonly CancellationTokenSource Revoked = new(), Disconnected = new();
    public readonly WebObservationTarget Target = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "a", Guid.NewGuid());
    public readonly WebObservationConnection Connection;
    public readonly WebObservationLease Lease;
    public long Now => Clock.GetTimestamp();
    public CancellationToken Stopped;

    public Fixture()
    {
        Connection = new(Target.DeviceId, Target.ConnectionId, Target.Workspace, ["a", "b"],
            Clock.GetUtcNow().AddHours(1), Revoked.Token, Disconnected.Token);
        Lease = new(Target.Workspace, Target.Epoch, true, Clock);
    }

    public Guid Request()
    {
        Check(Lease.TryRequest(Connection, Target, out var id) && id != Guid.Empty, "request");
        return id;
    }

    public Guid Begin()
    {
        var id = Request();
        Check(Lease.ApproveLocally(id, Target, true, out Stopped) && !Stopped.IsCancellationRequested, "approval");
        return id;
    }

    public Guid Start()
    {
        var id = Begin();
        Check(Lease.CompleteOpen(id, Target, true), "open");
        return id;
    }

    public void Dispose()
    {
        Lease.Dispose();
        Revoked.Dispose();
        Disconnected.Dispose();
    }
}
