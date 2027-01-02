using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Yomori.Lan;
using Yomori.Transport;

// In-memory lease, inert Host/frames, and one process-local pipe. No real viewer or input.
internal static class InputApprovalChecks
{
    internal static async Task RunAsync(LanEndpointOptions options, LanNetwork network, Action<bool, string> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await LeaseAsync(options, check, limit.Token);
        await MissingReleaseAsync(options, check, limit.Token);
        await CloseDuringVerificationAsync(options, check, limit.Token);
        await UnregisteredAsync(options, network, check, limit.Token);
        await PipeAsync(options, network, check, limit.Token);
        await QueuedCloseAsync(options, check, limit.Token);
    }

    private static WebInputPrompt Prompt(LanEndpointOptions options, Guid device, DateTimeOffset deadline) =>
        new(Guid.NewGuid(), new(device, Guid.NewGuid(), options.Workspace, options.Epoch, "a", Guid.NewGuid()),
            Guid.NewGuid(), Guid.NewGuid(), "v1", "Synthetic window", new(WebInputMode.Key, 65, true), deadline);

    private static async Task LeaseAsync(LanEndpointOptions options, Action<bool, string> check, CancellationToken ct)
    {
        var clock = new Clock();
        using var store = new PairingSessionStore(options.Workspace, clock);
        var ticket = store.Exchange(store.IssueCode().Code!, "fixture")!;
        var device = store.State().Devices.Single().DeviceId;
        var gate = new LanInputApproval(options, store, clock);
        using var lost = new CancellationTokenSource();
        var prompt = Prompt(options, device, clock.GetUtcNow().AddSeconds(60));
        var source = prompt.Target;
        var host = new FakeHost();
        var target = new WebInputTarget(source, prompt.ConfigVersion, "host", "account", 7, Guid.NewGuid(), 42, 101,
            80, 4, 8, prompt.Instance, Guid.NewGuid(), prompt.Binding, new(1, 144, 0, 0, 1000, 600, 10, 20, 800, 500));
        host.Proofs[source.ConnectionId] = new(target, true, true, true, true, true);
        var observation = Guid.NewGuid();
        bool Read(WebObservationTarget current, out WebObservationFrame? frame)
        {
            var now = clock.GetTimestamp();
            frame = new(source, observation, now + 1, now, now, lost.Token);
            return current == source;
        }
        using var lease = new WebInputLease(host, Read, clock, enabled: true);
        int stops = 0, verifications = 0;
        var beforeCommit = new TaskCompletionSource();
        var afterCommit = new TaskCompletionSource();
        CancellationToken verification = default;
        Task<bool> Stop(Guid operation)
        {
            stops++;
            return Task.FromResult(lease.Revoke(operation));
        }
        async Task<bool> Verify(Guid operation, CancellationToken cancelled)
        {
            verification = cancelled;
            int call = ++verifications;
            if (call == 3) await beforeCommit.Task;
            bool committed = lease.ConfirmReleasedLocally(operation, cancelled);
            if (call == 4) await afterCommit.Task;
            return committed;
        }
        LanControlPipe.InputResponse Send(string method, LanInputReview? review = null) =>
            gate.Handle(new("input-" + method, Input: review));
        LanInputStatus State() => Send("status").Status;
        async Task WaitPhase(LanInputPhase phase)
        {
            while (State().Phase != phase) await Task.Delay(1, ct);
        }
        check(!gate.Available && !Send("enable").Accepted && !await gate.ApproveAsync(prompt, lost.Token), "input-unregistered");
        check(!gate.Bind(Stop, false, true, true) && !gate.Bind(Stop, true, false, true) && !gate.Bind(Stop, true, true, false),
            "independent-host-components-and-input-verification");
        check(gate.Bind(Stop, true, true, true, Verify) && !gate.Bind(Stop, true, true, true) && !State().Enabled &&
            !await gate.ApproveAsync(prompt, lost.Token), "bound-but-not-enabled");
        check(Send("enable").Accepted && !await gate.ApproveAsync(prompt, lost.Token), "pending-pairing-not-accepted");
        check(store.Approve(device, ["a", ""]) && !await gate.ApproveAsync(prompt, default), "target-lifetime-required");
        foreach (var bad in new[]
        {
            prompt with { Operation = Guid.Empty }, prompt with { Instance = Guid.Empty }, prompt with { Binding = Guid.Empty },
            prompt with { ConfigVersion = "" }, prompt with { WindowTitle = "" }, prompt with { WindowTitle = "bad\nlabel" },
            prompt with { WindowTitle = "bad\u202etitle" }, prompt with { WindowTitle = new string('x', 513) },
            prompt with { Intent = new(WebInputMode.Key, 1) }, prompt with { Intent = new(WebInputMode.Relative, Shift: true) },
            prompt with { Intent = default }, prompt with { ExpiresAt = clock.GetUtcNow() },
            prompt with { ExpiresAt = prompt.ExpiresAt.AddTicks(1) },
            prompt with { Target = source with { DeviceId = Guid.NewGuid() } },
            prompt with { Target = source with { ConnectionId = Guid.Empty } },
            prompt with { Target = source with { Workspace = Guid.NewGuid() } },
            prompt with { Target = source with { Epoch = Guid.NewGuid() } },
            prompt with { Target = source with { Channel = "b" } }, prompt with { Target = source with { Channel = "" } },
            prompt with { Target = source with { TargetGeneration = Guid.Empty } }
        }) check(!await gate.ApproveAsync(bad, lost.Token).WaitAsync(ct), "reject-invalid-input-scope");

        (Guid Operation, Task<bool> Decision, LanInputReview Review) Reserve(int ms = 60_000)
        {
            var operation = lease.Request(source, prompt.Intent)!.Value;
            var decision = gate.ApproveAsync(prompt with { Operation = operation, ExpiresAt = clock.GetUtcNow().AddMilliseconds(ms) }, lost.Token);
            return (operation, decision, State().Review!);
        }
        var (op, decision, review) = Reserve();
        check(!decision.IsCompleted && !await gate.ApproveAsync(prompt, lost.Token) && review.DeviceName == "fixture" &&
            review.Gesture.Contains("Shift + 按键 A") && !JsonSerializer.Serialize(review).Contains(op.ToString()) &&
            !review.ToString().Contains(prompt.WindowTitle), "input-one-prompt-safe-projection");
        check(!await lease.SendAsync(source, new(op, 1, 1, WebInputAction.Begin)) && host.Events.Count == 0,
            "no-action-before-approval");
        foreach (var wrong in new[]
        {
            review with { ReviewId = Guid.NewGuid() }, review with { DeviceId = Guid.NewGuid() },
            review with { DeviceName = "different" }, review with { Workspace = Guid.NewGuid() },
            review with { Epoch = Guid.NewGuid() }, review with { ConnectionId = Guid.NewGuid() }, review with { Channel = "b" },
            review with { TargetGeneration = Guid.NewGuid() }, review with { Instance = Guid.NewGuid() },
            review with { Binding = Guid.NewGuid() }, review with { ConfigVersion = "v2" }, review with { WindowTitle = "other" },
            review with { Gesture = "鼠标相对移动" }, review with { ExpiresAt = review.ExpiresAt.AddTicks(-1) }
        }) check(!Send("approve", wrong).Accepted && !decision.IsCompleted, "approve-exact-desktop-review-only");
        check(Send("deny", review).Accepted && !await decision.WaitAsync(ct) && host.Occupied == 0 && stops == 1 &&
            State().Phase == LanInputPhase.Idle && !Send("approve", review).Accepted, "denial-releases-reservation");
        var expired = Reserve(45);
        clock.Advance(45);
        check(!await expired.Decision.WaitAsync(ct) && host.Occupied == 0 && stops == 2 && host.Events.Count == 0,
            "exclusive-deadline-no-poll-releases-reservation");
        var live = Reserve(50);
        check(!Send("stop", review).Accepted && Send("approve", live.Review).Accepted && await live.Decision.WaitAsync(ct) &&
            lease.Confirm(live.Operation, true) && host.Events.Count == 0, "fresh-decision-does-not-replay-action");
        clock.Advance(50);
        check(stops == 3 && host.Occupied == 0 && !Send("approve", live.Review).Accepted, "approval-never-renews-deadline");

        var held = Reserve();
        var winners = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => Send("approve", held.Review).Accepted, ct)));
        check(winners.Count(ok => ok) == 1 && await held.Decision.WaitAsync(ct) && lease.Confirm(held.Operation, true) &&
            await lease.SendAsync(source, new(held.Operation, 1, clock.GetTimestamp() + 1, WebInputAction.Begin)), "one-approval-one-operation");
        host.Release = _ => false;
        check(Send("stop", held.Review).Accepted && stops == 4 && State() is { Enabled: false, Phase: LanInputPhase.ReleaseUnknown, CanVerify: true } &&
            lease.NeedsVerification && host.Occupied == 1 && host.Events.Select(e => e.Signal).SequenceEqual(
                [WebInputSignal.ShiftDown, WebInputSignal.Down, WebInputSignal.Up, WebInputSignal.ShiftUp]), "freeze-after-single-reverse-release");
        gate.Complete(held.Operation, true);
        check(!Send("enable").Accepted && !Send("stop", held.Review).Accepted && !Send("verify-release", review).Accepted &&
            !Send("verify-release").Accepted && !await gate.ApproveAsync(prompt, lost.Token) && verifications == 0, "late-success-no-reset");
        host.ThrowAt = nameof(FakeHost.VerifiedReleasedLocally);
        check(Send("verify-release", held.Review).Accepted && State().Phase == LanInputPhase.ReleaseUnknown,
            "verifier-error-keeps-freeze");
        host.ThrowAt = null;
        host.OriginalVerified = false;
        host.LocalProof = held.Operation;
        check(Send("verify-release", held.Review).Accepted && State().Phase == LanInputPhase.ReleaseUnknown &&
            host.Occupied == 1, "unknown-original-target-keeps-freeze");
        host.OriginalVerified = true;
        check(Send("verify-release", held.Review).Accepted && !Send("verify-release", held.Review).Accepted,
            "only-one-verifier");
        clock.Advance(4000);
        gate.Complete(held.Operation, true);
        check(verification.IsCancellationRequested && State().Phase == LanInputPhase.VerifyingRelease &&
            !Send("enable").Accepted && host.Occupied == 1, "timeout-cancels-before-commit");
        beforeCommit.SetResult();
        await WaitPhase(LanInputPhase.ReleaseUnknown);
        check(host.Occupied == 1 && lease.NeedsVerification, "late-verification-cannot-vacate");
        check(Send("verify-release", held.Review).Accepted && host.Occupied == 0 && !lease.NeedsVerification,
            "confirmed-original-release-committed");
        clock.Advance(4000);
        check(verification.IsCancellationRequested && !Send("enable").Accepted && !Send("verify-release", held.Review).Accepted,
            "after-commit-await-same-reply");
        afterCommit.SetResult();
        await WaitPhase(LanInputPhase.Idle);
        check(!State().Enabled && verifications == 4 && host.Events.Count == 4 && stops == 4 &&
            !Send("verify-release", held.Review).Accepted && Send("enable").Accepted, "delayed-commit-synchronized-no-extra-releases");
        var fresh = Reserve();
        gate.Complete(held.Operation, false);
        check(!fresh.Decision.IsCompleted && !Send("approve", held.Review).Accepted, "prior-owner-ignored");
        lost.Cancel();
        check(!await fresh.Decision.WaitAsync(ct) && host.Occupied == 0 && stops == 5 && store.Authorize(ticket.Token) != null,
            "lost-original-window-cancels-without-poll");
        gate.Close();
    }

    private static async Task MissingReleaseAsync(LanEndpointOptions options, Action<bool, string> check, CancellationToken ct)
    {
        var clock = new Clock();
        using var store = new PairingSessionStore(options.Workspace, clock);
        _ = store.Exchange(store.IssueCode().Code!, "fixture");
        var device = store.State().Devices.Single().DeviceId;
        var gate = new LanInputApproval(options, store, clock);
        using var disconnected = new CancellationTokenSource();
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int stops = 0;
        check(store.Approve(device, ["a"]) && gate.Bind(_ => { stops++; return release.Task; }, true, true, true) &&
            gate.Handle(new("input-enable")).Accepted, "input-without-recovery-provider");
        var prompt = Prompt(options, device, clock.GetUtcNow().AddSeconds(30));
        var decision = gate.ApproveAsync(prompt, disconnected.Token);
        LanInputStatus State() => gate.Handle(new("input-status")).Status;
        var review = State().Review!;
        check(gate.Handle(new("input-approve", Input: review)).Accepted && await decision.WaitAsync(ct), "disconnect-live-approval");
        disconnected.Cancel();
        check(stops == 1 && State().Phase == LanInputPhase.Stopping, "disconnect-immediately-stops-approved-operation");
        clock.Advance(4000);
        while (State().Phase == LanInputPhase.Stopping) await Task.Delay(1, ct);
        release.SetResult(true);
        gate.Complete(prompt.Operation, true);
        check(State() is { Enabled: false, Phase: LanInputPhase.ReleaseUnknown, CanVerify: false } &&
            !gate.Handle(new("input-verify-release", Input: review)).Accepted &&
            !gate.Handle(new("input-enable")).Accepted && stops == 1, "lost-receipt-no-unverified-reopen");
        gate.Close();
    }

    private static async Task CloseDuringVerificationAsync(LanEndpointOptions options, Action<bool, string> check,
        CancellationToken ct)
    {
        var clock = new Clock();
        using var store = new PairingSessionStore(options.Workspace, clock);
        _ = store.Exchange(store.IssueCode().Code!, "fixture");
        var device = store.State().Devices.Single().DeviceId;
        var gate = new LanInputApproval(options, store, clock);
        using var connection = new CancellationTokenSource();
        var prompt = Prompt(options, device, clock.GetUtcNow().AddSeconds(1));
        var verification = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int stops = 0, verifies = 0;
        CancellationToken cancelled = default;
        Task<bool> Stop(Guid operation)
        {
            check(operation == prompt.Operation, "expired-release-preserves-owner");
            stops++;
            return Task.FromResult(false);
        }
        Task<bool> Verify(Guid operation, CancellationToken token)
        {
            check(operation == prompt.Operation, "expired-verification-preserves-owner");
            verifies++;
            cancelled = token;
            return verification.Task;
        }
        LanControlPipe.InputResponse Send(string method, LanInputReview? review = null) =>
            gate.Handle(new("input-" + method, Input: review));
        check(store.Approve(device, ["a"]) && gate.Bind(Stop, true, true, true, Verify) && Send("enable").Accepted,
            "close-fixture-ready");
        var decision = gate.ApproveAsync(prompt, connection.Token);
        var review = Send("status").Status.Review!;
        check(Send("approve", review).Accepted && await decision.WaitAsync(ct), "live-before-deadline");
        clock.Advance(1000);
        check(Send("status").Status is { Enabled: false, Phase: LanInputPhase.ReleaseUnknown, CanVerify: true } &&
            !Send("verify-release", review with { Binding = Guid.NewGuid() }).Accepted &&
            !Send("verify-release", review with { ReviewId = Guid.NewGuid() }).Accepted && verifies == 0,
            "expired-frozen-operation-rejects-replacement");
        check(Send("verify-release", review).Accepted && !Send("enable").Accepted && verifies == 1,
            "expiry-does-not-block-original-release-review");
        gate.Close();
        connection.Cancel();
        gate.Complete(prompt.Operation, true);
        check(cancelled.IsCancellationRequested && !gate.Available && !Send("enable").Accepted &&
            !Send("verify-release", review).Accepted && stops == 1 && verifies == 1,
            "close-cancels-verifier-without-duplicate-release");
        verification.SetResult(false);
        while (Send("status").Status.Phase == LanInputPhase.VerifyingRelease) await Task.Delay(1, ct);
        check(Send("status").Status is { Enabled: false, Phase: LanInputPhase.ReleaseUnknown, CanVerify: false },
            "cancelled-verification-remains-frozen-after-close");
    }

    private static async Task UnregisteredAsync(LanEndpointOptions options, LanNetwork network, Action<bool, string> check,
        CancellationToken ct)
    {
        var name = "Yomori.Lan.Input.Off." + Guid.NewGuid().ToString("N");
        using var server = LocalPipe.Listen(name);
        using var bridge = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(ct), bridge.ConnectAsync(ct));
        await using var control = new LanControl(bridge, Process.GetCurrentProcess(), options, () => [network], true);
        var started = control.ReadyAsync(null, ct);
        var ready = await LocalPipe.ReadAsync<LanControlPipe.Ready>(server, ct);
        await started;
        check(!ready.InputAvailable && !control.Inputs.Bind(_ => Task.FromResult(true), true, true, true) &&
            !JsonSerializer.Serialize(ready).Contains("InputAvailable") &&
            !JsonSerializer.Serialize(new LanControlPipe.Request("status")).Contains("Input"), "default-wire-and-late-bind-closed");
        using var process = Process.GetCurrentProcess();
        var desktop = new LanDesktop(process, server, options, true, ready.ObservationAvailable, ready.InputAvailable);
        bool rejected = false;
        try { await desktop.SetInputEnabledAsync(true, ct); }
        catch (InvalidOperationException) { rejected = true; }
        await LocalPipe.WriteAsync(server, new LanControlPipe.Request("input-enable"), ct);
        check(rejected && !(await LocalPipe.ReadAsync<LanControlPipe.InputResponse>(server, ct)).Accepted,
            "tasks-cannot-register-input-on-either-side");
    }

    private static async Task PipeAsync(LanEndpointOptions options, LanNetwork network, Action<bool, string> check,
        CancellationToken ct)
    {
        var name = "Yomori.Lan.Input." + Guid.NewGuid().ToString("N");
        using var server = LocalPipe.Listen(name);
        using var bridge = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(ct), bridge.ConnectAsync(ct));
        await using var control = new LanControl(bridge, Process.GetCurrentProcess(), options, () => [network]);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stops = new List<Guid>();
        Task<bool> Stop(Guid operation)
        {
            stops.Add(operation);
            return release.Task;
        }
        var owner = control.Inputs;
        Guid verified = Guid.Empty;
        check(control.Observations.Bind(_ => Task.FromResult(true), true, true, true) && !owner.Available &&
            !owner.Handle(new("input-enable")).Accepted, "observation-owner-never-enables-input");
        check(owner.Bind(Stop, true, true, true, (operation, _) =>
        {
            verified = operation;
            return Task.FromResult(true);
        }), "bind-input-before-ready");
        var started = control.ReadyAsync(null, ct);
        var ready = await LocalPipe.ReadAsync<LanControlPipe.Ready>(server, ct);
        await started;
        using var process = Process.GetCurrentProcess();
        var desktop = new LanDesktop(process, server, options, false, ready.ObservationAvailable, ready.InputAvailable);
        check(ready.InputAvailable && ready.ObservationAvailable && (await desktop.ReadInputAsync(ct)) is
            { Enabled: false, Phase: LanInputPhase.Idle }, "independent-input-ready-default-off");
        var ticket = control.Sessions.Exchange((await desktop.IssueAsync(ct)).Code!, "fixture")!;
        var id = (await desktop.StateAsync(ct)).Devices.Single().DeviceId;
        await desktop.ApproveAsync(id, ["a"], ct);
        var prompt = Prompt(options, id, DateTimeOffset.UtcNow.AddSeconds(55));
        var target = prompt.Target;
        using var lost = new CancellationTokenSource();
        await desktop.SetObservationEnabledAsync(true, ct);
        var observe = control.Observations.ApproveAsync(new(Guid.NewGuid(), id, "fixture", target.ConnectionId,
            target.Workspace, target.Epoch, target.Channel, target.TargetGeneration, prompt.WindowTitle,
            DateTimeOffset.UtcNow.AddSeconds(30)), lost.Token);
        var observation = (await desktop.ReadObservationAsync(ct)).Review!;
        await desktop.DecideObservationAsync(observation, true, ct);
        check(await observe.WaitAsync(ct) && !await owner.ApproveAsync(prompt, lost.Token), "approved-observation-cannot-grant-input");
        check((await desktop.SetInputEnabledAsync(true, ct)).Enabled, "input-explicit-desktop-opt-in");
        var decision = owner.ApproveAsync(prompt, lost.Token);
        var review = (await desktop.ReadInputAsync(ct)).Review!;
        check(!decision.IsCompleted && review.ReviewId != observation.ReviewId && review.TargetGeneration == observation.TargetGeneration &&
            review.WindowTitle == observation.WindowTitle && !owner.Handle(new("input-approve", Input: review with
                { ReviewId = observation.ReviewId })).Accepted, "same-target-needs-separate-approval");
        foreach (var mixed in new[]
        {
            new LanControlPipe.Request("input-approve", id, Input: review),
            new LanControlPipe.Request("input-approve", Channels: ["a"], Input: review),
            new LanControlPipe.Request("input-approve", TaskAccess: [1], Input: review),
            new LanControlPipe.Request("input-approve", Observation: observation, Input: review),
            new LanControlPipe.Request("input-approve", Observation: observation),
            new LanControlPipe.Request("input-disable", Input: review), new LanControlPipe.Request("input-approve")
        })
        {
            await LocalPipe.WriteAsync(server, mixed, ct);
            check(!(await LocalPipe.ReadAsync<LanControlPipe.InputResponse>(server, ct)).Accepted && !decision.IsCompleted,
                "input-rejects-other-command-fields");
        }
        await LocalPipe.WriteAsync(server, new LanControlPipe.Request("observation-stop", Observation: observation, Input: review), ct);
        check(!(await LocalPipe.ReadAsync<LanControlPipe.ObservationResponse>(server, ct)).Accepted &&
            (await desktop.ReadObservationAsync(ct)).Phase == LanObservationPhase.Approved, "input-cannot-stop-observation");
        foreach (var method in new[] { "grant-tasks", "revoke-tasks", "approve", "revoke", "status", "audit", "issue" })
        {
            await LocalPipe.WriteAsync(server, new LanControlPipe.Request(method, id, Input: review), ct);
            check(!(await LocalPipe.ReadAsync<LanControlPipe.Response>(server, ct)).Accepted && !decision.IsCompleted,
                "reject-input-on-noninput-command");
        }
        check((await desktop.DecideInputAsync(review, true, ct)).Phase == LanInputPhase.Approved && await decision.WaitAsync(ct),
            "desktop-approved-this-operation");
        for (int i = 0; i < 3; i++)
            check((await desktop.StopInputAsync(review, ct)).Phase == LanInputPhase.Stopping && stops.SequenceEqual([prompt.Operation]),
                "repeat-stop-drains-once");
        owner.Complete(prompt.Operation, true);
        check((await desktop.ReadInputAsync(ct)).Phase == LanInputPhase.Stopping &&
            (await desktop.StateAsync(ct)).Devices.Single().DeviceId == id && (await desktop.ReadAuditAsync(ct)).Length > 0,
            "late-complete-cannot-bypass-stop-pipe-still-responsive");
        release.SetResult(true);
        while ((await desktop.ReadInputAsync(ct)).Phase == LanInputPhase.Stopping) await Task.Delay(1, ct);
        var next = prompt with { Operation = Guid.NewGuid(), Intent = new(WebInputMode.Relative) };
        decision = owner.ApproveAsync(next, lost.Token);
        var relative = (await desktop.ReadInputAsync(ct)).Review!;
        check(relative.Gesture.Contains("相对移动") && relative.ReviewId != review.ReviewId &&
            !owner.Handle(new("input-approve", Input: review)).Accepted, "change-mode-fresh-review");
        await desktop.SetInputEnabledAsync(false, ct);
        check(!await decision.WaitAsync(ct) && stops.Last() == next.Operation && control.Sessions.Authorize(ticket.Token) != null &&
            (await desktop.ReadObservationAsync(ct)).Phase == LanObservationPhase.Approved, "disable-preserves-pairing-and-observation");
        await desktop.SetInputEnabledAsync(true, ct);
        var revoke = prompt with { Operation = Guid.NewGuid(), Intent = new(WebInputMode.Right) };
        decision = owner.ApproveAsync(revoke, lost.Token);
        await desktop.RevokeAsync(id, ct);
        check(!await decision.WaitAsync(ct) && stops.Last() == revoke.Operation && !lost.IsCancellationRequested,
            "store-revoke-independent-of-owner-token");
        var second = control.Sessions.Exchange((await desktop.IssueAsync(ct)).Code!, "fixture")!;
        id = (await desktop.StateAsync(ct)).Devices.Single().DeviceId;
        await desktop.ApproveAsync(id, ["a"], ct);
        var live = Prompt(options, id, DateTimeOffset.UtcNow.AddSeconds(30)) with { Intent = new(WebInputMode.Left) };
        decision = owner.ApproveAsync(live, lost.Token);
        review = (await desktop.ReadInputAsync(ct)).Review!;
        await desktop.DecideInputAsync(review, true, ct);
        check(await decision.WaitAsync(ct) && control.Sessions.Logout(second.Token) && stops.Last() == live.Operation,
            "paired-logout-stops-approved-without-poll");
        _ = control.Sessions.Exchange((await desktop.IssueAsync(ct)).Code!, "fixture")!;
        id = (await desktop.StateAsync(ct)).Devices.Single().DeviceId;
        await desktop.ApproveAsync(id, ["a"], ct);
        var last = Prompt(options, id, DateTimeOffset.UtcNow.AddSeconds(30));
        decision = owner.ApproveAsync(last, lost.Token);
        review = (await desktop.ReadInputAsync(ct)).Review!;
        owner.Complete(last.Operation, false);
        check(!await decision.WaitAsync(ct) && (await desktop.ReadInputAsync(ct)).CanVerify &&
            (await desktop.VerifyInputReleaseAsync(review, ct)).Phase == LanInputPhase.VerifyingRelease &&
            verified == last.Operation && (await desktop.ReadInputAsync(ct)) is { Enabled: false, Phase: LanInputPhase.Idle },
            "desktop-recovery-binds-owner-and-remains-off");
        await desktop.SetInputEnabledAsync(true, ct);
        last = last with { Operation = Guid.NewGuid() };
        decision = owner.ApproveAsync(last, lost.Token);
        server.Dispose();
        check(!await decision.WaitAsync(ct) && stops.Last() == last.Operation && !owner.Available,
            "management-pipe-loss-stops-reservation");
    }

    private static async Task QueuedCloseAsync(LanEndpointOptions options, Action<bool, string> check, CancellationToken ct)
    {
        var name = "Yomori.Lan.Input.Queue." + Guid.NewGuid().ToString("N");
        using var server = LocalPipe.Listen(name);
        using var bridge = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(ct), bridge.ConnectAsync(ct));
        using var process = Process.GetCurrentProcess();
        check(!new LanDesktop(process, server, options, false, false, true).InputAvailable,
            "orphan-input-ready-without-observation-rejected");
        var desktop = new LanDesktop(process, server, options, false, true, true);
        var review = new LanInputReview(Guid.NewGuid(), Guid.NewGuid(), "fixture", Guid.NewGuid(), options.Workspace,
            options.Epoch, "a", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "v1", "Synthetic window", "test", DateTimeOffset.UtcNow.AddSeconds(30));
        var response = new LanControlPipe.InputResponse(true, new(true, LanInputPhase.Pending, review));
        using var closed = new CancellationTokenSource();
        var poll = desktop.ReadInputAsync(ct);
        check((await LocalPipe.ReadAsync<LanControlPipe.Request>(bridge, ct)).Method == "input-status", "input-poll-first");
        var approve = desktop.DecideInputAsync(review, true, ct, closed.Token);
        var expired = desktop.DecideInputAsync(review with { ExpiresAt = DateTimeOffset.UtcNow }, true, ct);
        using var workspaceClosed = new CancellationTokenSource();
        var workspaceDecision = desktop.DecideInputAsync(review, true, workspaceClosed.Token);
        workspaceClosed.Cancel();
        closed.Cancel();
        await LocalPipe.WriteAsync(bridge, response, ct);
        await poll;
        try { await approve; throw new InvalidOperationException("closed-review-written"); }
        catch (OperationCanceledException) { }
        try { await workspaceDecision; throw new InvalidOperationException("closed-workspace-approval-written"); }
        catch (OperationCanceledException) { check(true, "closed-workspace-cancels-queued-input"); }
        try { await expired; throw new Exception("expired-approval-written"); }
        catch (InvalidOperationException) { check(true, "expired-queued-input-not-written"); }
        var stop = desktop.StopInputAsync(review, ct);
        check((await LocalPipe.ReadAsync<LanControlPipe.Request>(bridge, ct)).Method == "input-stop", "closed-before-write-no-deferred-approval");
        await LocalPipe.WriteAsync(bridge, response, ct);
        await stop;
    }
}
