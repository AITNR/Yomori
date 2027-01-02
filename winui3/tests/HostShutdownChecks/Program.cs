using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private static int _checks;
    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
        _checks++;
    }

    private static void Main()
    {
        CheckIdleObservationVeto();
        CheckIdleObservationIdentity();
        foreach (var state in new[] { "stopped", "failed", "uncertain", "timeout", "running" })
        {
            var host = new HostState();
            host.Settle(state);
            Check(!host.ShutdownPending, state);
        }
        foreach (var start in new Action<HostState>[] {
            h => h.Settle(channel: "remote"), h => h.Settle(other: "failed"), h => h.Settle(web: true),
            h => h.Settle(peer: 0), h => h.Settle(peer: 3), h => { h._allowLocal = false; h.Settle(); },
            h => { h._config.Local = false; h.Settle(); }, h => { h._config.Preferences = (false, 5); h.Settle(); },
            h => { h._config.Preferences = (true, 86401); h.Settle(); }, h => { h._skyReview = new(); h.Settle(); }
        })
        {
            var host = new HostState();
            start(host);
            Check(!host.ShutdownPending && host._requests == 0, "no power authority");
        }
        var scheduled = new HostState();
        scheduled.Settle(automatic: true, peer: 0);
        Check(scheduled._shutdownSeconds == 5 && !scheduled.CanRequestExit(), "calendar plan survives tray exit request");
        scheduled.Tick(5000);
        Check(!scheduled.ShutdownPending && scheduled._warning != null && scheduled._requests == 0, "no UI cannot power off");
        var timer = Pending(0);
        Check(timer._shutdownSeconds == 60 && timer._shutdown?.Batch == Batch, "legacy zero");
        timer.Tick(999);
        Check(timer._shutdownSeconds == 60 && timer._changes.Count == 1, "no sub-second change");
        timer.Tick(1100);
        Check(timer._shutdownSeconds == 59 && timer._changes.Count == 2, "monotonic countdown");
        Check(Pending(86400)._shutdownSeconds == 86400, "maximum delay");
        Check(timer.CancelShutdown(Guid.NewGuid(), new("cancel-shutdown", Target: "old")).Error?.Code == "stale" &&
            timer.CancelShutdown(Guid.NewGuid(), new("cancel-shutdown", Target: Batch, Channel: "remote")).Error?.Code == "invalid" &&
            timer.ShutdownPending, "stale or scoped veto");
        timer._autoExit = (Operation, 0);
        var cancel = new Command("cancel-shutdown", Target: Batch);
        Check(timer.CancelShutdown(Guid.NewGuid(), cancel).Error == null && !timer.ShutdownPending && timer._shutdownSeconds == 0 &&
            timer._autoExit.HasValue, "cancel one plan only");
        Check(timer.CancelShutdown(Guid.NewGuid(), cancel).Error?.Code == "stale", "late veto");
        timer.Tick(60000);
        Check(timer._requests == 0, "never dispatch after veto");
        timer.ObserveFrontend(1, Guid.NewGuid());
        Check(!timer.FrontendsReady(Batch, false) && !timer.CanRequestExit(), "draft blocks tray and auto-exit");
        timer.Ready(1);
        Check(timer.FrontendsReady(Batch, false) && timer.CanRequestExit(1), "same UI explicit exit");
        timer.ObserveFrontend(2, Guid.NewGuid());
        Check(!timer.FrontendsReady(Batch, false) && !timer.CanRequestExit(1), "second UI cannot be bypassed");
        timer._processes[2] = 0;
        Check(timer.FrontendsReady(Batch, false), "closed peer retired");
        var restart = new HostState();
        restart._entries[Operation] = timer._entries[Operation];
        restart.Tick(100000);
        Check(!restart.ShutdownPending && restart._requests == 0 && restart.FrontendsReady(Batch, false), "headless restart never replays");
        restart._blocked = true;
        restart.FirstUnresolved = Operation;
        restart._processes[3] = ControlPeer;
        restart._processes[4] = null;
        Check(!restart.CanRequestExit() && !restart.CanRequestExit(0) && !restart.CanRequestExit(1) &&
            !restart.CanRequestExit(4) && !restart.CanRequestExit(5), "unverified callers cannot bypass recovery");
        Check(restart.CanRequestExit(3) && restart.FirstUnresolved == Operation && restart._blocked,
            "paired maintenance preserves unresolved journal");
        restart._modelImport = Guid.NewGuid();
        Check(!restart.CanRequestExit(3) && restart.ExitProtectionActive, "model import blocks paired maintenance");
        restart._modelImport = null;
        Check(restart.CanRequestExit(3) && !restart.CanRequestExit() && !restart.CanRequestExit(1) &&
            restart.FirstUnresolved == Operation && restart._blocked, "cleanup restores only the original exit rights");
        restart._inputOperation = Guid.NewGuid();
        Check(!restart.CanRequestExit(3), "in-flight operation blocks maintenance");
        restart._inputOperation = null;
        restart.ObserveFrontend(1, Guid.NewGuid());
        Check(!restart.CanRequestExit(3) && !restart.CanRequestExit(1), "attached UI prevents headless recovery");

        foreach (var block in new Action<HostState>[] {
            h => h._maintenance = true, h => h._blocked = true, h => h._packages.Busy = true,
            h => h._modelImport = Guid.NewGuid(),
            h => h._repairOperation = Guid.NewGuid(), h => h._inputOperation = Guid.NewGuid(), h => h._active = Guid.NewGuid(),
            h => h.FirstUnresolved = Guid.NewGuid(), h => h._owner.ActiveBatch = "new", h => h.WebInputFrozen = true,
            h => h._webInput.Occupied = true, h => h._surfaces.Add(new()), h => h._window = new(), h => h._skyReview = new(),
            h => h._config.Version = "changed", h => h._config.Pinned = false, h => h._config.Preferences = (false, 5),
            h => h._processes[1] = 101, h => h._processes[1] = null, h => h._processes[1] = 0,
            h => h.ObserveFrontend(1, Guid.NewGuid()), h => h.ObserveFrontend(2, Guid.NewGuid()), h => h._entries.Remove(Operation), h => h.CancelPostRunActions()
        })
        {
            var host = Pending();
            host._autoExit = (Operation, 0);
            host.Tick(4000);
            host.Ready(1);
            block(host);
            host.Tick(5000);
            Check(host._requests == 0 && !host.ShutdownPending && !host._autoExit.HasValue, "late protection wins");
        }
        var stale = Pending();
        Check(stale.Confirm(1, Guid.NewGuid()).Error?.Code == "stale", "proof needs snapshot");
        stale.Tick(2500);
        var observed = stale.Ready(1);
        Check(stale.Confirm(1, observed, "prior").Error?.Code == "stale", "old proof refused");
        stale._clock.Now = 4999;
        Check(stale.Confirm(1, observed).Error == null, "duplicate receipt permitted");
        stale.Tick(5000);
        Check(stale._requests == 0 && stale._warning != null, "retry cannot extend proof");
        var overdue = Pending();
        overdue._clock.Now = 7500;
        overdue.Ready(1);
        overdue.Tick(7500);
        Check(overdue._requests == 0 && !overdue.ShutdownPending, "no late action after a suspended tick");
        foreach (var code in new int?[] { 0, 5, null })
        {
            var ok = Pending();
            ok.Tick(4000);
            ok.Ready(1);
            ok.Ready(2);
            ok.Tick(5000);
            Check(ok._requests == 1 && ok.ShutdownPending && ok._shutdownSeconds == 0 && !ok.CanRequestExit(1), "one pending OS receipt");
            Check(ok.CancelShutdown(Guid.NewGuid(), cancel).Error?.Code == "stale", "cannot abort another system timer");
            ok.Tick(6000);
            if (code == null) ok._receipt.SetException(new IOException()); else ok._receipt.SetResult(code);
            ok.Tick(7000);
            ok.Tick(8000);
            Check(ok._requests == 1 && !ok.ShutdownPending && (code == 0 ? ok._changes.Last() == "shutdown-accepted" : ok._warning != null),
                "no retry or false success on unknown OS result");
        }
        Console.WriteLine($"PASS {_checks} Host shutdown checks with simulated time, frontends and receipts");
    }
}
