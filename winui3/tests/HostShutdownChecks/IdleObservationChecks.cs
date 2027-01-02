using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private static void CheckIdleObservationIdentity()
    {
        // Same process, batch and cursor. A timed out locally at 3850. B is a
        // new read without a proof, e.g. a reconnect or another snapshot query.
        var host = Pending();
        host._autoExit = (Operation, 0);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        host._clock.Now = 3000;
        host.ObserveFrontend(1, a);
        var cursor = host.Position;
        host._clock.Now = 3851;
        host.ObserveFrontend(1, b);
        var unconfirmed = host._frontends[1];
        host._clock.Now = 3852;
        Check(host.Position == cursor && host.Confirm(1, a).Error?.Code == "stale" &&
            host._frontends[1] == unconfirmed && !host.FrontendsReady(Batch, false),
            "late A cannot confirm B even with the same cursor");
        host.Tick(5000);
        Check(host._requests == 0 && !host.ShutdownPending && !host._autoExit.HasValue,
            "unconfirmed B blocks both plans at the deadline");

        var fresh = Pending();
        fresh.ObserveFrontend(1, a);
        Check(fresh.Confirm(1, a).Error == null, "first proof accepted");
        fresh._clock.Now = 100;
        fresh.ObserveFrontend(1, b);
        var extra = new Command("confirm-idle", Target: Batch, Instance: b, Channel: "extra");
        Check(fresh.Confirm(1, Guid.Empty).Error?.Code == "invalid" &&
            fresh.ConfirmIdle(Guid.NewGuid(), extra, 1).Error?.Code == "invalid" &&
            fresh.Confirm(1, a).Error?.Code == "stale" && !fresh.FrontendsReady(Batch, true),
            "missing, malformed and superseded proofs never authorize a new read");
        Check(fresh.Confirm(1, b).Error == null && fresh.FrontendsReady(Batch, true), "second same-batch proof accepted");
        var confirmed = fresh._frontends[1];
        fresh.ObserveFrontend(2, Guid.NewGuid());
        Check(fresh.Confirm(2, b).Error?.Code == "stale" && !fresh.FrontendsReady(Batch, false),
            "proof cannot transfer to another peer");
        fresh._clock.Now = 2599;
        Check(fresh.Confirm(1, a).Error?.Code == "stale" && fresh.Confirm(1, b).Error == null &&
            fresh._frontends[1] == confirmed, "out-of-order proof and duplicate cannot replace or extend B");
        fresh._processes[1] = 101;
        Check(fresh.Confirm(1, b).Error?.Code == "denied", "correct observation still needs original process");
        fresh._processes[1] = 100;
        fresh._clock.Now = 2600;
        Check(fresh.Confirm(1, b).Error?.Code == "stale", "expiry is measured from B's first page");
    }

    private static void CheckIdleObservationVeto()
    {
        var cancel = new Command("cancel-shutdown", Target: Batch);
        var host = Pending();
        host._autoExit = (Operation, 0);
        var originalProof = host.Ready(1);
        host.Ready(2);
        var other = host._frontends[2];
        Check(host.CancelShutdown(Guid.NewGuid(), cancel with { Target = "old" }, 1).Error?.Code == "stale" &&
            host.CancelShutdown(Guid.NewGuid(), cancel with { Channel = "extra" }, 1).Error?.Code == "invalid" &&
            host.FrontendsReady(Batch, false), "rejected veto does not consume proof");
        Check(host.CancelShutdown(Guid.NewGuid(), cancel, 1).Error == null && !host.ShutdownPending &&
            host._autoExit.HasValue && host._frontends[2] == other && host._frontends[1].Created == 100,
            "manual power veto leaves exit and other window intact");
        Check(!host.FrontendsReady(Batch, false) && host.Confirm(1, originalProof).Error?.Code == "stale",
            "no exit on old proof or late confirmation before a new observation");
        var refreshed = Guid.NewGuid();
        host.ObserveFrontend(1, refreshed);
        Check(host.Confirm(1, originalProof).Error?.Code == "stale" && !host.FrontendsReady(Batch, false),
            "vetoed proof cannot confirm a new snapshot of the surviving plan");
        Check(host.Confirm(1, refreshed).Error == null, "new proof after veto");
        Check(host.FrontendsReady(Batch, false) && host._autoExit.HasValue, "idle window may confirm remaining exit after snapshot");

        // Only the shutdown partial is linked. Exercise the two steps of the validated
        // cancel-auto-exit branch in its production order, with an unacknowledged proof.
        var power = Pending();
        power._autoExit = (Operation, 0);
        power.Tick(4000);
        var pendingProof = Guid.NewGuid();
        power.ObserveFrontend(1, pendingProof);
        power.InvalidateIdleObservation(1, Batch);
        power.CancelAutoExit();
        Check(power.ShutdownPending && !power.FrontendsReady(Batch, false) && power.Confirm(1, pendingProof).Error?.Code == "stale",
            "exit veto consumes even an unconfirmed observation without dropping the sole window");
        power.Tick(5000);
        Check(power._requests == 0 && !power.ShutdownPending, "pending power cannot use delayed proof");

        var isolated = Pending();
        isolated.Ready(1);
        var original = isolated._frontends[1];
        isolated.InvalidateIdleObservation(1, "prior");
        isolated.InvalidateIdleObservation(2, Batch);
        isolated.InvalidateIdleObservation(0, Batch);
        isolated._processes[1] = 101;
        isolated.InvalidateIdleObservation(1, Batch);
        Check(isolated._frontends.Count == 1 && isolated._frontends[1] == original,
            "different batch, unobserved peer and reused PID cannot revoke another window's proof");
    }
}
