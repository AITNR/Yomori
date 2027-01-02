using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Text.Json;
using Yomori.Contracts;
using Yomori.Lan;
using Yomori.Transport;

// Synthetic identities, a test-local management pipe and an inert source. No window,
// media transport, network listener, desktop input or task operation is opened by these checks.
internal static class ObservationApprovalChecks
{
    public static async Task RunAsync(LanEndpointOptions options, LanNetwork network, Action<bool, string> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await DecisionsAsync(options, check, deadline.Token);
        await TaskIsolationAsync(options, network, check, deadline.Token);
        await QueuedCloseAsync(options, check, deadline.Token);
        await PipeAsync(options, network, check, deadline.Token);
    }

    private static async Task DecisionsAsync(LanEndpointOptions options, Action<bool, string> check, CancellationToken ct)
    {
        var clock = new TestClock();
        using var store = new PairingSessionStore(options.Workspace, clock);
        var ticket = store.Exchange(store.IssueCode().Code!, "fixture")!;
        var id = store.State().Devices.Single().DeviceId;
        check(store.Approve(id, ["a", ""]), "observation-pairing");
        var grant = store.Authorize(ticket.Token)!;
        var gate = new LanObservationApproval(options, store, clock);
        WebObservationPrompt Prompt() => new(Guid.NewGuid(), id, "fixture", Guid.NewGuid(), options.Workspace,
            options.Epoch, "a", Guid.NewGuid(), "Test window", clock.GetUtcNow().AddSeconds(30));
        LanControlPipe.ObservationResponse Send(string command, LanObservationReview? review = null) =>
            gate.Handle(new("observation-" + command, Observation: review));
        var original = Prompt();
        check(!gate.Available && !Send("enable").Accepted && !await gate.ApproveAsync(original, grant.Revoked), "no-owner");
        static Task<bool> Stop(Guid _) => Task.FromResult(true);
        check(!gate.Bind(Stop, false, true, true) && !gate.Bind(Stop, true, false, true) &&
            !gate.Bind(Stop, true, true, false) && !gate.Available, "independent-host-trust-and-frame-gates");
        check(gate.Bind(Stop, true, true, true) && !gate.Bind(Stop, true, true, true) && gate.Available &&
            !Send("status").Status.Enabled && !await gate.ApproveAsync(original, grant.Revoked), "capability-is-not-opt-in");
        check(Send("enable").Accepted && !await gate.ApproveAsync(original, default), "revocation-lifetime-required");
        foreach (var invalid in new[]
        {
            original with { Workspace = Guid.NewGuid() }, original with { Epoch = Guid.NewGuid() },
            original with { DeviceId = Guid.NewGuid() }, original with { DeviceName = "other" },
            original with { ObservationId = Guid.Empty }, original with { ConnectionId = Guid.Empty },
            original with { Channel = "" }, original with { Channel = "b" }, original with { TargetGeneration = Guid.Empty },
            original with { WindowTitle = "" }, original with { WindowTitle = "bad\nlabel" },
            original with { WindowTitle = "bad\u202elabel" }, original with { WindowTitle = new string('w', 513) },
            original with { ExpiresAt = clock.GetUtcNow() }, original with { ExpiresAt = clock.GetUtcNow().AddSeconds(31) }
        }) check(!await gate.ApproveAsync(invalid, grant.Revoked).WaitAsync(ct), "invalid-prompt");

        var decision = gate.ApproveAsync(original, grant.Revoked);
        var review = Send("status").Status.Review!;
        check(!decision.IsCompleted && !await gate.ApproveAsync(Prompt(), grant.Revoked) &&
            !JsonSerializer.Serialize(review).Contains(original.ObservationId.ToString()) &&
            !review.ToString().Contains(review.WindowTitle), "one-pending-no-owner-id-or-log-details");
        foreach (var stale in new[]
        {
            review with { ReviewId = Guid.NewGuid() }, review with { DeviceId = Guid.NewGuid() },
            review with { DeviceName = "other" }, review with { ConnectionId = Guid.NewGuid() },
            review with { Workspace = Guid.NewGuid() }, review with { Epoch = Guid.NewGuid() },
            review with { Channel = "b" }, review with { TargetGeneration = Guid.NewGuid() },
            review with { WindowTitle = "other" }, review with { ExpiresAt = review.ExpiresAt.AddTicks(1) }
        }) check(!Send("approve", stale).Accepted && !decision.IsCompleted, "bind-complete-review");
        check(Send("deny", review).Accepted && !await decision.WaitAsync(ct) && !Send("approve", review).Accepted,
            "deny-final");
        gate.Complete(original.ObservationId, true);
        var next = Prompt();
        decision = gate.ApproveAsync(next, grant.Revoked);
        var current = Send("status").Status.Review!;
        gate.Complete(original.ObservationId, true);
        check(!Send("approve", review).Accepted && !Send("stop", review).Accepted && !decision.IsCompleted,
            "previous-attempt-ignored");
        clock.Advance(TimeSpan.FromSeconds(30));
        check(!Send("approve", current).Accepted && !await decision.WaitAsync(ct), "deadline-exclusive");
        gate.Complete(next.ObservationId, true);
        var shortLived = Prompt() with { ExpiresAt = clock.GetUtcNow().AddMilliseconds(40) };
        check(!await gate.ApproveAsync(shortLived, grant.Revoked).WaitAsync(ct), "timer-denies-without-poll");
        gate.Complete(shortLived.ObservationId, true);

        var race = Prompt();
        decision = gate.ApproveAsync(race, grant.Revoked);
        current = Send("status").Status.Review!;
        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => Send("approve", current).Accepted, ct)));
        check(results.Count(ok => ok) == 1 && await decision.WaitAsync(ct), "concurrent-decisions-accepted-once");
        gate.Complete(race.ObservationId, false);
        check(Send("status").Status is { Phase: LanObservationPhase.ReleaseUnknown, Enabled: false } &&
            !Send("enable").Accepted && !await gate.ApproveAsync(Prompt(), grant.Revoked), "unconfirmed-release-blocks-reopen");
        gate.Close();
        gate = new(options with { Epoch = Guid.NewGuid() }, store, clock);
        check(gate.Bind(Stop, true, true, true) && !Send("status").Status.Enabled && Send("enable").Accepted &&
            !Send("approve", current).Accepted && !await gate.ApproveAsync(Prompt(), grant.Revoked), "restart-invalidates-every-decision");
        gate.Close();
    }

    private static async Task TaskIsolationAsync(LanEndpointOptions options, LanNetwork network, Action<bool, string> check,
        CancellationToken ct)
    {
        var name = "Yomori.Lan.Observation.Tasks." + Guid.NewGuid().ToString("N");
        using var server = LocalPipe.Listen(name);
        using var bridge = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(ct), bridge.ConnectAsync(ct));
        await using var control = new LanControl(bridge, Process.GetCurrentProcess(), options, () => [network], true);
        var started = control.ReadyAsync(null, ct);
        var ready = await LocalPipe.ReadAsync<LanControlPipe.Ready>(server, ct);
        await started;
        check(!ready.ObservationAvailable && control.TasksEnabled, "tasks-cannot-enable-observation");
        using var process = Process.GetCurrentProcess();
        var desktop = new LanDesktop(process, server, options, true, false);
        var ticket = control.Sessions.Exchange((await desktop.IssueAsync(ct)).Code!, "fixture")!;
        var id = (await desktop.StateAsync(ct)).Devices.Single().DeviceId;
        await desktop.ApproveAsync(id, ["a"], ct);
        var device = control.Sessions.Authorize(ticket.Token)!;
        var proposal = new WebTaskAccess(WebTaskAccess.CurrentVersion, options.Workspace, id, options.Epoch,
            Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(5), [new("slot", "a", true, true, false)], []);
        await desktop.GrantTasksAsync(proposal, ct);
        var grant = control.AuthorizeTasks(device)!.Value;
        var review = new LanObservationReview(Guid.NewGuid(), id, device.DeviceName, Guid.NewGuid(), options.Workspace,
            options.Epoch, "a", Guid.NewGuid(), "Test window", DateTimeOffset.UtcNow.AddSeconds(30));
        foreach (var mixed in new[]
        {
            new LanControlPipe.Request("grant-tasks", id, TaskAccess: proposal.ToUtf8(), Observation: review),
            new LanControlPipe.Request("revoke-tasks", id, Observation: review)
        })
        {
            await LocalPipe.WriteAsync(server, mixed, ct);
            check(!(await LocalPipe.ReadAsync<LanControlPipe.Response>(server, ct)).Accepted &&
                control.AuthorizeTasks(device)?.Access.GrantId == grant.Access.GrantId && !grant.Revoked.IsCancellationRequested,
                "mixed-command-preserves-task-grant");
        }
        await LocalPipe.WriteAsync(server, new LanControlPipe.Request("observation-enable"), ct);
        check(!(await LocalPipe.ReadAsync<LanControlPipe.ObservationResponse>(server, ct)).Accepted &&
            !grant.Revoked.IsCancellationRequested, "task-enabled-bridge-cannot-authorize-media");
    }

    private static async Task PipeAsync(LanEndpointOptions options, LanNetwork network, Action<bool, string> check,
        CancellationToken ct)
    {
        var name = "Yomori.Lan.Observation." + Guid.NewGuid().ToString("N");
        using var server = LocalPipe.Listen(name);
        using var bridge = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(ct), bridge.ConnectAsync(ct));
        await using var control = new LanControl(bridge, Process.GetCurrentProcess(), options, () => [network]);
        using var platform = new TestPlatform(options, ct);
        await using var owner = new WebObservationSession(control.Sessions, options, control.Observations,
            platform, null, enabled: true);
        check(control.Observations.Bind(owner.StopAsync, true, true, true), "trusted-owner-bound");
        var started = control.ReadyAsync(null, ct);
        var ready = await LocalPipe.ReadAsync<LanControlPipe.Ready>(server, ct);
        await started;
        check(ready.ObservationAvailable && !control.TasksEnabled, "independent-capability-on-verified-pipe");
        using var process = Process.GetCurrentProcess();
        var desktop = new LanDesktop(process, server, options, false, ready.ObservationAvailable);
        var ticket = control.Sessions.Exchange((await desktop.IssueAsync(ct)).Code!, "fixture")!;
        var id = (await desktop.StateAsync(ct)).Devices.Single().DeviceId;
        await desktop.ApproveAsync(id, ["a"], ct);
        var disconnected = new CancellationTokenSource();
        WebObservationSession.Connection Connect() => owner.Bind(ticket.Token, Guid.NewGuid(),
            IPAddress.Parse("192.168.3.150"), disconnected.Token)!;
        check(!(await desktop.ReadObservationAsync(ct)).Enabled, "paired-default-off");
        await using (var denied = Connect())
            check(await denied.RequestOfferAsync("a", ct) == null && await denied.Released && platform.Opens == 0,
                "pairing-cannot-observe");
        check((await desktop.SetObservationEnabledAsync(true, ct)).Enabled, "opt-in-separate-from-task-grants");
        await using var first = Connect();
        var offer = first.RequestOfferAsync("a", ct);
        var review = (await desktop.ReadObservationAsync(ct)).Review!;
        check(!offer.IsCompleted && review.DeviceName == "fixture" && review.Channel == "a" &&
            review.TargetGeneration == platform.Window.TargetGeneration && review.WindowTitle == platform.Window.Title &&
            (await desktop.StateAsync(ct)).Devices.Single().DeviceId == id &&
            (await desktop.ReadAuditAsync(ct)).Length > 0, "poll-and-audit-while-user-decides");

        foreach (var request in new[]
        {
            new LanControlPipe.Request("observation-approve", id, Observation: review),
            new LanControlPipe.Request("observation-approve", Channels: ["a"], Observation: review),
            new LanControlPipe.Request("observation-approve", TaskAccess: [1], Observation: review),
            new LanControlPipe.Request("observation-disable", Observation: review),
            new LanControlPipe.Request("observation-approve")
        })
        {
            await LocalPipe.WriteAsync(server, request, ct);
            check(!(await LocalPipe.ReadAsync<LanControlPipe.ObservationResponse>(server, ct)).Accepted &&
                !offer.IsCompleted, "mixed-observation-frame-rejected");
        }
        foreach (var method in new[] { "grant-tasks", "revoke-tasks", "approve", "revoke", "audit", "status", "issue" })
        {
            await LocalPipe.WriteAsync(server, new LanControlPipe.Request(method, id, Observation: review), ct);
            check(!(await LocalPipe.ReadAsync<LanControlPipe.Response>(server, ct)).Accepted && !offer.IsCompleted,
                "observation-data-rejected-by-other-commands");
        }
        platform.Changed.Cancel();
        check(await offer.WaitAsync(ct) == null && await first.Released && platform.Opens == 0,
            "window-invalidated-before-decision");
        platform.Replace();
        await using var second = Connect();
        offer = second.RequestOfferAsync("a", ct);
        var replacement = (await desktop.ReadObservationAsync(ct)).Review!;
        check(replacement.WindowTitle == review.WindowTitle && replacement.TargetGeneration != review.TargetGeneration &&
            replacement.ReviewId != review.ReviewId && replacement.ConnectionId != review.ConnectionId, "same-title-new-window");
        try { await desktop.DecideObservationAsync(review, true, ct); throw new Exception("accepted-stale-window"); }
        catch (InvalidOperationException) { }
        check(!offer.IsCompleted && platform.Opens == 0, "late-response-cannot-open-new-window");
        disconnected.Cancel();
        check(await offer.WaitAsync(ct) == null && await second.Released, "disconnect-cancels-approval");
        disconnected.Dispose();
        disconnected = new();

        await using var approved = Connect();
        offer = approved.RequestOfferAsync("a", ct);
        review = (await desktop.ReadObservationAsync(ct)).Review!;
        check((await desktop.DecideObservationAsync(review, true, ct)).Phase == LanObservationPhase.Approved &&
            await offer.WaitAsync(ct) == "test-offer" && platform.Opens == 1, "approval-reaches-sole-owner");
        check((await desktop.StopObservationAsync(review, ct)).Phase == LanObservationPhase.Stopping &&
            approved.Stopped.IsCancellationRequested,
            "stop-returns-without-draining-media");
        await platform.Releasing.Task.WaitAsync(ct);
        check((await desktop.ReadObservationAsync(ct)).Phase == LanObservationPhase.Stopping &&
            !approved.Released.IsCompleted && (await desktop.StateAsync(ct)).Devices.Single().DeviceId == id,
            "management-heartbeat-during-owner-cleanup");
        platform.Release.SetResult(true);
        check(await approved.Released.WaitAsync(ct) && (await desktop.ReadObservationAsync(ct)).Phase == LanObservationPhase.Idle,
            "stop-confirmed");

        await using var switched = Connect();
        offer = switched.RequestOfferAsync("a", ct);
        await desktop.SetObservationEnabledAsync(false, ct);
        check(await offer.WaitAsync(ct) == null && await switched.Released && platform.Opens == 1 &&
            control.Sessions.Authorize(ticket.Token) != null, "opt-out-denies-and-preserves-pairing");
        await desktop.SetObservationEnabledAsync(true, ct);
        await using var revoked = Connect();
        offer = revoked.RequestOfferAsync("a", ct);
        review = (await desktop.ReadObservationAsync(ct)).Review!;
        await desktop.RevokeAsync(id, ct);
        check(await offer.WaitAsync(ct) == null && await revoked.Released && platform.Opens == 1 &&
            !control.Observations.Handle(new("observation-approve", Observation: review)).Accepted,
            "unpair-while-pending");
        ticket = control.Sessions.Exchange((await desktop.IssueAsync(ct)).Code!, "fixture")!;
        id = (await desktop.StateAsync(ct)).Devices.Single().DeviceId;
        await desktop.ApproveAsync(id, ["a"], ct);
        await using var lost = Connect();
        offer = lost.RequestOfferAsync("a", ct);
        review = (await desktop.ReadObservationAsync(ct)).Review!;
        server.Dispose();
        check(await offer.WaitAsync(ct) == null && await lost.Released && platform.Opens == 1 &&
            !control.Observations.Handle(new("observation-approve", Observation: review)).Accepted,
            "desktop-management-pipe-gone");
        disconnected.Dispose();
    }

    private sealed class TestPlatform(LanEndpointOptions options, CancellationToken ct) : IWebObservationPlatform,
        IWebObservationSource, IWebObservationSender, IDisposable
    {
        internal CancellationTokenSource Changed = new();
        private readonly CancellationTokenSource _lost = new();
        private Guid _generation = Guid.NewGuid();
        internal int Opens;
        internal readonly TaskCompletionSource Releasing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal WebObservationWindow Window => new(options.Workspace, options.Epoch, "a", _generation,
            "Synthetic window", 300, 200, true, Changed.Token);
        internal void Replace() { Changed.Dispose(); Changed = new(); _generation = Guid.NewGuid(); }
        public WebObservationWindow? Inspect(string channel) => Window;
        public IWebObservationSource CreateSource(WebObservationWindow window, TimeProvider clock) => this;
        public IWebObservationSender CreateSender(Guid observationId, IPAddress local, IPAddress peer) => this;
        public CancellationToken Lost => _lost.Token;
        public Task<bool> OpenAsync(CancellationToken stopped) { Opens++; return Task.FromResult(true); }
        public Task<string?> CreateOfferAsync(CancellationToken stopped) => Task.FromResult<string?>("test-offer");
        public Task<bool> ReleaseAsync() { Releasing.TrySetResult(); return Release.Task.WaitAsync(ct); }
        public void Dispose() { Changed.Dispose(); _lost.Dispose(); }
        public Task<bool> AcceptAnswerAsync(string answerSdp, CancellationToken stopped) => throw new NotSupportedException();
        public ValueTask<WebObservationH264?> ReadLatestAsync(CancellationToken stopped) => throw new NotSupportedException();
        public ValueTask<uint?> SendH264Async(WebObservationH264 frame, CancellationToken stopped) => throw new NotSupportedException();
    }

    // Hold a real management reply so approval queues behind it. Closing the workspace or the
    // prompt must cancel the queued decision before any part of its frame is written.
    private static async Task QueuedCloseAsync(LanEndpointOptions options, Action<bool, string> check, CancellationToken ct)
    {
        var name = "Yomori.Lan.Observation.Queue." + Guid.NewGuid().ToString("N");
        using var server = LocalPipe.Listen(name);
        using var bridge = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(ct), bridge.ConnectAsync(ct));
        using var process = Process.GetCurrentProcess();
        var desktop = new LanDesktop(process, server, options, false, true);
        var review = new LanObservationReview(Guid.NewGuid(), Guid.NewGuid(), "fixture", Guid.NewGuid(),
            options.Workspace, options.Epoch, "a", Guid.NewGuid(), "Test window", DateTimeOffset.UtcNow.AddSeconds(30));
        var response = new LanControlPipe.ObservationResponse(true, new(true, LanObservationPhase.Pending, review));
        foreach (var workspaceClosed in new[] { false, true })
        {
            using var closed = new CancellationTokenSource();
            var reading = desktop.ReadObservationAsync(ct);
            check((await LocalPipe.ReadAsync<LanControlPipe.Request>(bridge, ct)).Method == "observation-status", "poll-first");
            var decision = desktop.DecideObservationAsync(review, true, workspaceClosed ? closed.Token : ct,
                workspaceClosed ? default : closed.Token);
            var expired = desktop.DecideObservationAsync(review with { ExpiresAt = DateTimeOffset.UtcNow }, true, ct);
            closed.Cancel();
            await LocalPipe.WriteAsync(bridge, response, ct);
            await reading;
            try { await decision; throw new InvalidOperationException("closed-review-not-cancelled"); }
            catch (OperationCanceledException) { }
            try { await expired; throw new Exception("expired-observation-written"); }
            catch (InvalidOperationException) { check(true, "expired-queued-observation-not-written"); }
            var stop = desktop.StopObservationAsync(review, ct);
            check((await LocalPipe.ReadAsync<LanControlPipe.Request>(bridge, ct)).Method == "observation-stop",
                workspaceClosed ? "workspace-closed-before-write" : "window-closed-before-write");
            await LocalPipe.WriteAsync(bridge, response, ct);
            await stop;
        }
    }
}
