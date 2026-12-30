using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Runs;
using Yomori.UseCases.Scheduling;
using Yomori.Domain.Calendar;

internal static class RunSessionOwnerChecks
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task Run()
    {
        await CheckControlAsync();
        await CheckScopedStopAsync();
        await CheckRemoteDispatchAsync();
        CheckRemoteMonitor();
        await CheckCalendarAsync();
        await AgentPreflightChecks.Run();
        var effects = new Effects();
        var owner = new RunSessionOwner(effects);
        var local = new ExecutionPlan([new TaskConfig()], [], []);
        var remote = new ChannelPlan(new RdpChannel { Id = "a0b1c2d3" }, [new TaskConfig()]);
        var verifiedRegistration = false;
        effects.Published = () =>
        {
            verifiedRegistration = owner.Batch.PendingCount == 1 && owner.StartPending;
            owner.Start(local);
            owner.Stop(null, false);
        };
        owner.Start(local);
        var stopped = owner.Sessions.Single();
        Check(verifiedRegistration && stopped.StopBeforeCommand && effects.Local == 0 && effects.Final == 1 && !owner.IsRunning,
            "Stop in a synchronous callback prevents launch but still retires the session");
        effects.Published = null;
        await owner.StartCheckedAsync(local);
        var first = owner.Sessions.Single();
        Check(owner.IsRunning && effects.Local == 1 && !ReferenceEquals(first, stopped), "New batch starts once");
        var batch = owner.Batch;
        var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        effects.Probe = waiting.Task;
        var append = owner.StartScopeAsync(batch, remote.Channel.Id, new ExecutionPlan([], [remote], []), true);
        Check(owner.Sessions.Count == 2 && batch.PendingCount == 2 && !owner.StartPending, "No registration lock across preflight");
        owner.Stop(remote.Channel.Id, true);
        waiting.SetResult(true);
        await append;
        Check(effects.Remote == 0 && batch.PendingCount == 1 && owner.IsRunning, "Stopped append cannot dispatch");
        owner.Complete(stopped, new("old", false, false, "done"), batch.Id);
        Check(batch.PendingCount == 1, "Old completion cannot retire current work");
        owner.Complete(first, new("local", false, false, "done"), batch.Id);
        owner.Complete(first, new("local", false, false, "done"), batch.Id);
        Check(!owner.IsRunning && effects.Final == 2 && effects.Released == 3 && batch.Results.Count == 2,
            "Exactly one retirement per accepted session and one finalization per batch");
        var beforeStart = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        effects.Probe = beforeStart.Task;
        var start = owner.StartCheckedAsync(new ExecutionPlan([], [remote], []));
        owner.Stop(null, false);
        beforeStart.SetResult(true);
        await start;
        Check(ReferenceEquals(batch, owner.Batch) && !owner.StartPending && !owner.IsRunning,
            "Stop while awaiting initial preflight invalidates the registration");
        effects.Probe = Task.FromResult(false);
        await owner.StartCheckedAsync(new ExecutionPlan([], [remote], []));
        Check(!owner.StartPending && !owner.IsRunning && ReferenceEquals(batch, owner.Batch), "Rejected preflight creates no batch");
        owner.Start(new ExecutionPlan([], [remote], []));
        var pending = owner.Sessions.Single();
        var active = owner.Batch;
        Check(active.TryReserveLaunch(pending, "cmd") && owner.AuthorizeRemote(active, pending, "cmd") &&
            !owner.AuthorizeRemote(active, pending, "cmd"), "A reserved command has one write authorization");
        owner.Stop(null, false);
        Check(!owner.CanWrite(active, pending), "Stop after authorization still fences transport");
        owner.Fail(pending, new StartupFailure("cancelled", true), active.Id, "cmd");
        Check(active.Results.Single() is { Stopped: true, Abnormal: false }, "Cancellation is independent of language");
        StartupFailure messageOnly = "已停止";
        Check(!messageOnly.Stopped, "A message cannot impersonate cancellation");
        Check(!owner.IsRunning && effects.Final == 3 && effects.Released == 4, "Stop before transport retires once");
    }

    private static async Task CheckRemoteDispatchAsync()
    {
        var gateway = new PollFailureGateway();
        var session = new RdpChannelSession(new RdpChannel { Id = "remote" }, gateway);
        var command = new RdpCommand { Id = "dispatch" };
        var failures = new List<string>();
        var blocked = RemoteDispatch.WriteRemoteCommand(session, command, null, () => false, failures.Add);
        Check(!blocked.Sent && !blocked.Written && failures.Single() == "gateway-write", "Revocation prevents transport");
        var pinned = RemoteDispatch.WriteRemoteCommand(session, command, "old", () => true, failures.Add);
        Check(!pinned.Sent && !pinned.Written && pinned.Failure != null && failures.Count == 2,
            "A gateway without the generation capability cannot fall back to its successful plain writer");
        var plain = RemoteDispatch.WriteRemoteCommand(session, command, null, () => true, failures.Add);
        Check(plain.Sent && plain.Written && failures.Count == 2, "Normal write completed once");
        Task<CommandAcceptanceObservation> Read() => RemoteDispatch.ConfirmCommandAcceptedAsync(gateway, command.Id);
        Check(await Read() is { Result: CommandAcceptance.Unknown, FailureStage: "ack-unsupported" }, "No ACK capability");
        gateway.ReadAck = id => new AckFrame { Ok = id == command.Id };
        Check((await Read()).Result == CommandAcceptance.Accepted, "Same command acknowledged");
        gateway.ReadAck = _ => new AckFrame { Ok = false };
        Check((await Read()).Result == CommandAcceptance.Rejected, "Explicit refusal");
        gateway.ReadAck = _ => throw new IOException();
        Check(await Read() is { Result: CommandAcceptance.Unknown, FailureStage: "ack-read-error" }, "Read failure is unknown");
        gateway.ReadAck = _ => null;
        Check(await Read() is { Result: CommandAcceptance.Unknown, FailureStage: "ack-timeout" }, "Timeout is unknown");
    }

    private static void CheckRemoteMonitor()
    {
        var gateway = new PollFailureGateway();
        var session = new RdpChannelSession(new RdpChannel { Id = "monitor" }, gateway);
        var now = DateTimeOffset.Now;
        session.Begin("current", 1, now);
        session.MarkStopping(false, now, stopScriptOnly: true);
        Check(!RemoteDispatch.RetryStop(session, now, _ => throw new Exception()) && gateway.Stops.Count == 0,
            "No early resend");
        Check(RemoteDispatch.RetryStop(session, now.AddMinutes(1), _ => throw new Exception()) &&
            gateway.Stops.Single() == ("current", true), "Retry preserves stop mode and command");
        session.MarkStopAcked();
        Check(!RemoteDispatch.RetryStop(session, now.AddMinutes(2), _ => throw new Exception()), "ACK ends retries");
        var legacy = new RdpChannelTick();
        legacy.NewEvents.Add(new RdpTaskEvent { Message = "收到紧急停止请求" });
        Check(legacy.AcknowledgesStop && !legacy.CompletionSignaled, "Legacy stop ACK is not completion");
        var completed = 0;
        void Complete(RdpChannelSession current, RdpChannelTick tick) => completed++;
        RemoteDispatch.ApplyRemoteStatus(session, null, now, 60, (_, _) => throw new Exception(),
            (_, tick) => Check(tick == null, "No status, no synthesized tick"), Complete);
        try
        {
            RemoteDispatch.ApplyRemoteStatus(session, new RdpStatus { CommandId = "current", Phase = "done" }, now, 60,
                (_, _) => throw new IOException("display"), (_, _) => throw new Exception(), Complete);
            throw new InvalidOperationException("Display exception suppressed");
        }
        catch (IOException) { Check(completed == 1, "A display exception cannot drop the terminal tick"); }
    }

    private static async Task CheckScopedStopAsync()
    {
        var effects = new Effects();
        var owner = new RunSessionOwner(effects);
        var port = new McpRunPort(owner, () => new AppConfig(), () => [], () => false, () => { },
            _ => { }, () => "", () => "", () => "");
        var queue = new McpQueue(port, null!); // Stop does not edit configuration.
        var a = new ChannelPlan(new RdpChannel { Id = "a", User = "one" }, [new TaskConfig()]);
        var b = new ChannelPlan(new RdpChannel { Id = "b", User = "two" }, [new TaskConfig()]);
        var original = owner.Batch;
        var probe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        effects.Probe = probe.Task;
        var start = owner.StartCheckedAsync(new ExecutionPlan([], [a], []));
        Check(queue.Stop("missing", true) == (false, false) && queue.Stop("A", true) == (true, false) &&
            !queue.Stop("a", false).Requested, "Only an outstanding initial scope accepts stop");
        probe.SetResult(true);
        await start;
        Check(!owner.StartPending && ReferenceEquals(owner.Batch, original) && effects.Remote == 0,
            "A late positive check cannot register a stopped target");
        probe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        effects.Probe = probe.Task;
        start = owner.StartCheckedAsync(new ExecutionPlan([new TaskConfig()], [a, b], []));
        Check(queue.Stop("b", false) == (true, false), "Stop one member of a mixed plan");
        probe.SetResult(true);
        await start;
        Check(owner.Active("a") != null && owner.Active("b") == null && owner.Batch.PendingCount == 2 &&
            effects.Remote == 1 && effects.Local == 1 && queue.Stop("b", false) == (false, true),
            "Independent local and remote work survives, and a fresh request can use the previous id");
        var remote = owner.Active("a")!;
        Check(owner.Batch.TryReserveLaunch(remote, "scope") && owner.AuthorizeRemote(owner.Batch, remote, "scope"),
            "Reserve the real remaining scope");
        remote.Begin("scope", 1, DateTimeOffset.Now);
        ((PollFailureGateway)remote.Gateway).AcceptStop = false;
        Check(queue.Stop("a", true) == (false, true) && !remote.StopPending && owner.Batch.IsPending(remote),
            "A rejected stop is not an accepted request or completion");
    }

    private static async Task CheckControlAsync()
    {
        var server = new object();
        var target = new CodexObservationGuard.Target("a", "user-a", 17, server);
        var sibling = new CodexObservationGuard.Target("b", "user-b", 18);
        using (var preview = CodexObservationGuard.TryObserve(target))
        using (var write = CodexObservationGuard.BeginWrite(target))
            Check(preview != null && preview.Token.IsCancellationRequested && !preview.TryControl() && write.Allows("a"),
                "Read-only preview yields and cannot upgrade after revocation");

        var effects = new Effects();
        var owner = new RunSessionOwner(effects);
        var a = new ChannelPlan(new RdpChannel { Id = "a", User = "user-a" }, [new TaskConfig()]);
        var b = new ChannelPlan(new RdpChannel { Id = "b", User = "user-b" }, [new TaskConfig()]);
        var plan = new ExecutionPlan([], [a], []);
        using (var grant = CodexObservationGuard.TryObserve(target))
        {
            Check(grant?.TryControl() == true, "AI acquires explicit control");
            using var write = CodexObservationGuard.BeginWrite(target, sibling, new("c", "USER-A"),
                new("d", "", 17), new("e", "", null, server), new("remote", ""));
            Check(!write.Allows("a") && write.Allows("b") && !write.Allows("c") && !write.Allows("d") &&
                !write.Allows("e") && write.Allows("remote"), "Account, WTS and server aliases are not independent targets");
            var mixed = ChannelAdmission.Filter(new ExecutionPlan([new TaskConfig()], [a, b], []), write);
            Check(mixed.LocalTasks.Count == 1 && mixed.ToLaunch.Single() == b && mixed.Skipped.Single().Channel == a.Channel,
                "Preserve local and independent work");
            await owner.StartCheckedAsync(plan);
            Check(effects.ControlRejected == 1 && !owner.IsRunning && effects.Remote == 0, "No batch for denied target");
            grant!.HoldUnconfirmed();
        }
        try
        {
            using var pending = CodexObservationGuard.BeginWrite(new("alias", "", 17), sibling);
            Check(!pending.Allows("alias") && pending.Allows("b"), "Unconfirmed input survives disposal");
        }
        finally { CodexObservationGuard.RecoveryVerified(); }

        var probe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        effects.Probe = probe.Task;
        var start = owner.StartCheckedAsync(plan);
        Check(owner.StartPending, "Preflight is waiting");
        try { ChannelControlCoordinator.ReplaceLocks([target]); }
        finally { ChannelControlCoordinator.ReplaceLocks([]); }
        probe.SetResult(true);
        await start;
        Check(!owner.StartPending && !owner.IsRunning && effects.Remote == 0, "Unlock cannot revive a revoked preflight");
    }

    private static async Task CheckCalendarAsync()
    {
        var root = Directory.CreateTempSubdirectory("calendar-handoff-");
        try
        {
            var store = new CalendarStore(Path.Combine(root.FullName, "plan.json"));
            var effects = new Effects();
            var owner = new RunSessionOwner(effects);
            var scheduler = new CalendarScheduler();
            var clock = new CalendarEffects(owner);
            var dispatch = new CalendarDispatch(scheduler, store, owner, clock);
            var day = DateOnly.FromDateTime(clock.Now.LocalDateTime);
            var slot = new CalendarSlot { Id = "morning", Time = "08:00", Queues =
                [new CalendarQueue { ChannelId = "", Entries = [new CalendarEntry { WaitSeconds = 1 }] }] };
            Check(store.Save(new CalendarDocument { CalendarMode = true, Daily = [slot] }, 0), "Save fixture");
            var revision = store.Read().Revision;
            effects.Calendar = dispatch;
            clock.BeforeOwner = () => owner.Stop(null, true);
            await dispatch.StartCalendarSlotAsync(day, slot.Id, revision);
            clock.BeforeOwner = null;
            Check(effects.Local == 0 && store.Read().Runs.Count == 0 && !owner.StartPending,
                "A global stop during calendar preflight prevents claiming even while idle");
            await dispatch.StartCalendarSlotAsync(day, slot.Id, revision - 1);
            Check(effects.Local == 0 && store.Read().Runs.Count == 0, "Stale preview cannot claim");
            effects.LocalStarted = session =>
            {
                session.MarkLocalRunnerStarted();
                owner.Complete(session, new("local", false, false, "done"), owner.Batch.Id);
            };
            CalendarTimeSnapshot Snap(DateTimeOffset time) => new(time, DateTime.SpecifyKind(time.LocalDateTime,
                DateTimeKind.Unspecified), TimeZoneInfo.Local.Id, time.Offset);
            scheduler.Reset(Snap(clock.Now.AddSeconds(-2)));
            scheduler.Advance(Snap(clock.Now), date => store.Read().Resolve(date));
            await scheduler.DrainAsync(effects.OnOwner, () => true, (date, id, valid, token) =>
                dispatch.StartCalendarSlotAsync(date, id, revision, automatic: true, stillCurrent: valid, cancellationToken: token),
                clock.AppendLog);
            var run = store.Read().Runs.Single();
            Check(run.BatchId == owner.Batch.Id && run.Status == "dispatched" && effects.Final == 1 && !owner.IsRunning,
                "A synchronous local completion is still a handoff");
            await dispatch.StartCalendarSlotAsync(day, slot.Id, revision, automatic: true);
            Check(effects.Local == 1 && store.Read().Runs.Count == 1, "Repeated tick does not relaunch");
            clock.AfterLaunch = () => store.NoteBatch(store.Read().Runs.Single(r => r.Token != run.Token).Token,
                "other", "dispatched");
            var result = await dispatch.StartCalendarSlotAsync(day, slot.Id, revision);
            Check(result.Contains("关联记录未确认") && effects.Local == 2 && effects.Final == 2 &&
                store.Read().Runs.Count(r => r.BatchId == "other") == 1 && !owner.StartPending,
                "A first-binding conflict does not overwrite the record or replay execution");

            var channel = new RdpChannel { Id = "a0b1c2d3", Host = "localhost", AgentPort = 32000 };
            var remote = new ChannelPlan(channel, [new TaskConfig()]);
            owner.Start(new ExecutionPlan([], [remote], []));
            var batch = owner.Batch;
            var session = owner.Sessions.Single();
            var gateway = (PollFailureGateway)session.Gateway;
            var context = new CalendarLaunchContext(day, slot.Id, revision, "token",
                new AgentStartGate.Target("test", channel.Host, "test", channel.Id, channel.AgentPort, null, false),
                "test", CalendarExecutionScope.Date);
            Check(dispatch.BindCalendarSession(session, context, batch.Id) && context.TryBindCommand("cmd") &&
                batch.TryReserveLaunch(session, "cmd") && owner.AuthorizeRemote(batch, session, "cmd"), "Bound remote write");
            var duplicate = channel.Clone();
            duplicate.Id = "a0b1c2d4";
            var port = new McpRunPort(owner, () => new AppConfig(), () => [], () => false, () => { },
                _ => { }, () => "", () => "", () => "");
            Check(!port.Append(new ChannelPlan(duplicate, remote.Tasks)) && batch.PendingCount == 1,
                "MCP must not append the same endpoint under another channel id");
            var key = new CodexObservationGuard.Target(channel.Id, "", 25);
            var writer = CodexObservationGuard.BeginWrite(key);
            Check(session.TryAttachInputOwner(writer), "Transfer input ownership once");
            owner.Stop(null, true);
            Check(dispatch.CalendarSessionOwnedBy(session, context, batch.Id) && !session.HasCommand && gateway.Stops.Count == 0,
                "Stopping must retain the binding until the issued command is tracked");
            using (var contender = CodexObservationGuard.BeginMcp(key))
                Check(contender.Blocked, "Stop before ACK must retain input ownership");
            session.Begin("cmd", 1, clock.Now);
            Check(owner.ApplyDeferredStop(batch, session) && !owner.ApplyDeferredStop(batch, session) &&
                gateway.Stops.Count == 1 && gateway.Stops[0] == ("cmd", true) && session.StopScriptOnly,
                "One deferred script-only stop after receipt");
            owner.Stop(null, false);
            Check(gateway.Stops.Count == 2 && gateway.Stops[1] == ("cmd", false), "Only explicit full stop escalates");
            owner.Complete(session, new("remote", true, false, "stopped"), "cmd");
            Check(!dispatch.CalendarSessionOwnedBy(session, context, batch.Id) && !owner.IsRunning,
                "Settlement retires the binding");
            using (var contender = CodexObservationGuard.BeginMcp(key))
                Check(!contender.Blocked && !session.TryAttachInputOwner(writer), "Only settlement releases ownership");

            owner.Start(new ExecutionPlan([], [remote], []));
            var waiting = owner.Sessions.Single();
            var waitingBatch = owner.Batch;
            var unsent = new CalendarLaunchContext(day, slot.Id, revision, "not-sent", context.Target,
                "test", CalendarExecutionScope.Date);
            Check(dispatch.BindCalendarSession(waiting, unsent, waitingBatch.Id), "Bind before storage failure");
            File.WriteAllText(Path.Combine(root.FullName, "plan.json"), "{");
            Check(!dispatch.ConvergeCalendarDispatchFailure(waiting, unsent, waitingBatch.Id) &&
                dispatch.HasCalendarConvergenceRetry(unsent), "Read error schedules failure-record convergence");
            dispatch.QueueCalendarDispatchConvergenceRetry(waiting, unsent, waitingBatch.Id, "binding failed");
            Check(waiting.AwaitingCalendarFailureRecord, "No worker remains except record convergence");
            owner.Stop(null, false);
            Check(!owner.IsRunning && waitingBatch.PendingCount == 0 && waitingBatch.Results.Count == 1 &&
                ((PollFailureGateway)waiting.Gateway).Stops.Count == 0, "Stopping unsent work settles once without writing stop");
        }
        finally { root.Delete(true); }
    }

    private sealed class CalendarEffects(RunSessionOwner owner) : ICalendarEffects
    {
        internal Action? AfterLaunch;
        internal Action? BeforeOwner;
        public bool OnOwnerThread => true;
        public bool DailyStarting => false;
        public bool TransferBusy => false;
        public bool LocalEnabled => true;
        public RdpConfig Rdp { get; } = new();
        public DateTimeOffset Now { get; } = new(new DateTime(2026, 12, 28, 8, 0, 1, DateTimeKind.Local));
        public DailyPlanDocument ReadLegacy() => new();
        public void AppendLog(string message) { }
        public Task OnOwner(Action action, string? correlation, string operation)
        {
            BeforeOwner?.Invoke();
            action();
            return Task.CompletedTask;
        }
        public void Post(Action action, string? correlation, string operation) => action();
        public bool IsOnline(RdpChannel channel) => false;
        public bool IsBusyForDailyPlan(RdpChannel channel) => false;
        public AgentStartGate.Target Target(RdpChannel channel) => throw new NotSupportedException();
        public Task<AgentStartGate.Check> CheckAgent(AgentStartGate.Target target) => throw new NotSupportedException();
        public Task<CalendarChannelPreparation.RdpObservation> CheckRdp(RdpChannel channel) => throw new NotSupportedException();
        public void StartScheduledBatch(ExecutionPlan plan, ChannelLaunchPolicy policy, IReadOnlyDictionary<string, CalendarLaunchContext> contexts)
        {
            owner.Start(plan);
            AfterLaunch?.Invoke();
        }
        public void AddDailyScopes(ExecutionPlan plan, ChannelLaunchPolicy policy, IReadOnlyDictionary<string, CalendarLaunchContext> contexts) =>
            owner.AppendScheduled(plan, (_, _) => throw new NotSupportedException(), _ => throw new NotSupportedException());
    }

    private sealed class Effects : IRunSessionEffects
    {
        public IChannelControlLease BeforeChannelWork(IEnumerable<RdpChannel> channels) =>
            CodexObservationGuard.BeginWrite(channels.Select(c => new CodexObservationGuard.Target(c.Id, c.User)).ToArray());
        public void RejectControl() => ControlRejected++;
        internal int Local, Remote, Final, Released, ControlRejected;
        internal Action? Published;
        internal Task<bool> Probe = Task.FromResult(true);
        public bool TransferBusy => false;
        public bool AutoExit => false;
        public Task OnOwner(Action action) { action(); return Task.CompletedTask; }
        public Task<bool> CheckAgents(IEnumerable<RdpChannel> channels, Func<bool> current, Func<string, bool>? included = null) => Probe;
        public void Reject(TaskCompatibilityIssue issue) => throw new InvalidOperationException(issue.Reason);
        public RdpChannelSession Create(RdpChannel? channel, int count)
        {
            var session = new RdpChannelSession(channel, new PollFailureGateway());
            session.BeginLocal(count);
            return session;
        }
        public void Reset() { }
        public void ReportPlan(ExecutionPlan plan, bool empty) { }
        public void SessionsChanged(RdpChannelSession? previous, RdpChannelSession? current, bool reset) => Published?.Invoke();
        public void RunningChanged() { }
        public void Refresh() { }
        public void Preparing(RdpChannelSession session) { }
        internal Action<RdpChannelSession>? LocalStarted;
        public void StartLocal(RdpChannelSession session, IReadOnlyList<TaskConfig> tasks, RunBatch batch)
        {
            Local++;
            LocalStarted?.Invoke(session);
        }
        public Task StartRemote(IReadOnlyList<ChannelPlan> plans, bool validated) { Remote++; return Task.CompletedTask; }
        public void StopLocal() { }
        public void StopRejected(RdpChannelSession session) { }
        public void CancelReturn() { }
        internal CalendarDispatch? Calendar;
        public void CancelCalendar(string operation, string batchId) => Calendar?.CancelCalendarDispatchConvergence(operation, batchId);
        public void ReleaseCalendar(RdpChannelSession session)
        {
            Released++;
            Calendar?.ReleaseCalendarDispatchSession(session);
        }
        public void EndStall(RdpChannelSession session) { }
        public void SelectNext(RdpChannelSession session) { }
        public void Failed(RdpChannelSession session, string status, bool stopped) { }
        public void FinalizeBatch(RunBatch batch) => Final++;
        public void Finished(RunBatch batch, bool mayExit) { }
    }
}
