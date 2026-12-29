using Yomori.Domain.Runs;
using Yomori.Models;
using Yomori.Services;

internal static class DispatchObservationChecks
{
    private const string PrivateText = "fixture-private-dispatch-data";
    private static readonly RunPartResult Success = new(PrivateText, true, false, PrivateText);
    private static readonly RunPartResult Failure = Success with { Abnormal = true, Reasons = [PrivateText] };
    private static readonly RunPartResult Stopped = Success with { Stopped = true };

    public static void Run()
    {
        using var fixture = new RunnerFixture();
        FailureLog.Configure(fixture.Path, fixture.Path);
        try
        {
            CheckLifecyclePublication();
            CheckRunControl();
            CheckOwnership();
            CheckSharedGatewayReplacement();
            CheckConditionalWrites();
            CheckPostTransportWriteFailure();
            CheckTransportCallbackFailureOrdering();
            CheckOwnershipConcurrency();
            CheckStaleLogBounds();
            CheckReleaseFailure();
            CheckInterleavedChannels();
            CheckStartupAndLocal();
            CheckDifferences(fixture);
        }
        finally { FailureLog.Configure(null); }
    }

    private static void CheckRunControl()
    {
        var gate = new Yomori.UseCases.Runs.RunStartGate();
        var first = gate.TryEnter()!;
        Check(gate.Busy && gate.TryEnter() is null, "synchronous registration cannot replace a batch");
        first.Dispose();
        using (var second = gate.TryEnter())
        {
            first.Dispose();
            Check(second is not null && gate.Busy, "old lease cannot release the next registration");
        }
        Check(!gate.Busy, "registration must release after startup");
        var localBatch = new RunBatch();
        var local = new RdpChannelSession(null, new PollFailureGateway());
        local.BeginLocal(1);
        Check(localBatch.Register(local) && localBatch.TryReserveLaunch(local, null) &&
            localBatch.TakeWriteDirective(local, null) is not null &&
            Yomori.UseCases.Runs.RunLifecycle.CanLaunchLocal(localBatch, local), "local authorization");
        Check(localBatch.RequestScopeStop(local, false, () => { }, () => { }, () => { }) &&
            !Yomori.UseCases.Runs.RunLifecycle.CanLaunchLocal(localBatch, local) && !local.LocalRunnerStarted,
            "stop received while publishing startup prevents runner handoff");

        var batch = new RunBatch();
        var observer = new RunCoordinatorObserver();
        var session = Remote("only");
        var actions = new List<string>();
        var busy = false;
        Yomori.UseCases.Runs.RunLifecycle.StartLegacy(() => busy, () => busy = true,
            () => throw new InvalidOperationException("save reentered"), () => true,
            _ => actions.Add("unexpected"), _ => actions.Add("unexpected"));
        Yomori.UseCases.Runs.RunLifecycle.RegisterLegacy(batch, observer, [session]);
        Yomori.UseCases.Runs.RunLifecycle.StopAll(batch, observer, [session], true, () => true,
            () => actions.Add("cancel"), () => actions.Add("return"),
            (run, only) => { if (only && batch.AbortRequested && ReferenceEquals(run, session)) actions.Add("stop"); });
        Check(batch.PendingCount == 1 && actions.SequenceEqual(new[] { "cancel", "return", "stop" }), "stop is not completion");
        var stopped = batch.Observe(session, new(DispatchFactKind.PreparationFailed,
            batch.DescribeAttempt(session).Identity, Result: DispatchExecutionResult.Stopped));
        Check(!stopped.Ignored && stopped.State is { Settled: true, Execution: DispatchExecutionResult.Stopped }
            && batch.IsPending(session) && batch.Results.Count == 0, "preflight stop is observed before host settlement");
        bool Complete() => Yomori.UseCases.Runs.RunLifecycle.CompletePart(batch, observer, session, Stopped,
            batch.Id, () => true, () => actions.Add("release"), () => actions.Add("stall"),
            () => actions.Add("publish"), () => actions.Add("unexpected"), null, () => actions.Add("end"));
        Check(Complete() && !Complete() && batch.EndedAt is not null && batch.Results.Count == 1 &&
            actions.Skip(3).SequenceEqual(new[] { "release", "stall", "publish", "end" }), "settle and notify once");
    }

    private static void CheckLifecyclePublication()
    {
        var batch = new RunBatch();
        var observer = new RunCoordinatorObserver();
        var first = Remote("a");
        var second = Remote("b");
        Yomori.UseCases.Runs.RunLifecycle.RegisterLegacy(batch, observer, [first, first, second]);
        // Observe each remote result first. Publication tests must not generate missing-evidence diagnostics.
        foreach (var session in new[] { first, second })
        {
            session.Begin("publication-" + session.ChannelId, 1, DateTimeOffset.UtcNow);
            var completed = batch.Observe(session, new(DispatchFactKind.Completed,
                batch.DescribeAttempt(session).Identity, Result: DispatchExecutionResult.Succeeded));
            Check(!completed.Ignored && completed.State is { Settled: true, Execution: DispatchExecutionResult.Succeeded }
                && batch.IsPending(session) && batch.Results.Count == 0, "observation cannot publish a host result");
        }
        Check(batch.PendingCount == 2 && batch.TryComplete(first, Success), "register unique sessions");
        var current = true;
        var actions = new List<string>();
        var finalize = Yomori.UseCases.Runs.RunLifecycle.PublishAccepted(batch, Success, batch.Id, () => current,
            () => { actions.Add("publish"); throw new InvalidOperationException("refresh"); },
            () => { actions.Add("panel"); current = false; }, () => actions.Add("stale"));
        Check(!finalize && actions.SequenceEqual(new[] { "publish", "panel" }), "retired UI must not select a replacement");
        Check(batch.TryComplete(second, Success) && Yomori.UseCases.Runs.RunLifecycle.PublishAccepted(
            batch, Success, batch.Id, () => true, null, () => actions.Add("extra"), null) && actions.Count == 2,
            "final accepted result proceeds directly to the host finalization gate");
    }

    private static RdpChannelSession Remote(string channel) => new(new RdpChannel { Id = channel }, new PollFailureGateway());

    private static DispatchAttemptIdentity Register(RunBatch batch, RdpChannelSession session, string command)
    {
        Check(batch.Register(session) && !batch.Register(session), "Each session registers once.");
        return new(batch.Id, session.ChannelId, session.InstanceId, command);
    }

    private static void Ignored(RunBatch batch, RdpChannelSession session, DispatchAttemptFact fact, DispatchIgnoreReason reason)
    {
        var before = batch.ObservedAttempt(session);
        var decision = batch.Observe(session, fact);
        Check(decision.IgnoreReason == reason && decision.Actions.Count == 0 &&
            ReferenceEquals(before, batch.ObservedAttempt(session)), $"{fact.Kind} must be ignored as {reason} without writing evidence.");
    }

    private static void CompleteOnce(RunBatch batch, RdpChannelSession session, RunPartResult actual)
    {
        var evidence = batch.ObservedAttempt(session);
        var count = batch.PendingCount;
        var releases = session.HasCommand ? 1 : 0;
        Check(batch.TryComplete(session, actual) && !batch.TryComplete(session, Failure) &&
            batch.PendingCount == count - 1 && ReferenceEquals(batch.Results[^1], actual) &&
            session.CompletionReported && !session.HasCommand && ((PollFailureGateway)session.Gateway).ReleaseCalls == releases &&
            ReferenceEquals(evidence, batch.ObservedAttempt(session)), "Host settlement preserves the original result and evidence and releases once.");
    }

    private static void CheckOwnership()
    {
        var batch = new RunBatch();
        var retired = Remote("shared");
        var session = Remote("shared");
        var id = Register(batch, session, "current");
        var old = id with { SessionId = retired.InstanceId };
        Ignored(batch, retired, new(DispatchFactKind.WriteStarted, old), DispatchIgnoreReason.UnownedEvent);
        Check(!batch.TryComplete(retired, Failure) && batch.PendingCount == 1, "A replaced instance has no slot.");
        Ignored(batch, session, new(DispatchFactKind.WriteStarted, old), DispatchIgnoreReason.ReplacedSession);
        Ignored(batch, session, new(DispatchFactKind.WriteStarted, id with { BatchId = "other" }), DispatchIgnoreReason.UnownedEvent);
        Ignored(batch, session, new(DispatchFactKind.WriteStarted, id with { ChannelId = "other" }), DispatchIgnoreReason.UnownedEvent);
        Ignored(batch, session, new(DispatchFactKind.WriteStarted, null), DispatchIgnoreReason.UnownedEvent);
        Ignored(batch, session, new(DispatchFactKind.WriteStarted, id with { CommandId = "" }), DispatchIgnoreReason.UnownedEvent);
        var stale = id with { CommandId = "stale" };
        Ignored(batch, session, new(DispatchFactKind.Acknowledged, stale), DispatchIgnoreReason.StaleCommand);
        Ignored(batch, session, new(DispatchFactKind.Completed, stale), DispatchIgnoreReason.StaleCommand);

        session.Begin(id.CommandId, 1, DateTimeOffset.Now);
        Ignored(batch, session, new(DispatchFactKind.Progress, stale, 15), DispatchIgnoreReason.StaleCommand);
        session.Channel!.Id = "changed";
        Ignored(batch, session, new(DispatchFactKind.Progress, id, 15), DispatchIgnoreReason.UnownedEvent);
        session.Channel!.Id = id.ChannelId;
        var progress = batch.Observe(session, new(DispatchFactKind.Progress, id, 1));
        Check(!progress.Ignored && progress.State.Identity == id && progress.State.HasExecutionEvidence &&
            progress.State.Delivery != DispatchDeliveryEvidence.Accepted, "Begin authorizes a matching first progress report without an ACK.");
        session.Begin("other-command", 1, DateTimeOffset.Now);
        Ignored(batch, session, new(DispatchFactKind.Completed, id), DispatchIgnoreReason.StaleCommand);
        Ignored(batch, session, new(DispatchFactKind.Completed, id with { CommandId = "other-command" }), DispatchIgnoreReason.StaleCommand);
        Check(batch.IsPending(session) && batch.Results.Count == 0, "Changing the live command cannot rebind or settle an existing attempt.");
    }

    private sealed class ConditionalGateway : SharedGateway, IConditionalCommandWriter
    {
        public string? CurrentGeneration { get; set; } = "active";
        public int Attempts;
        public bool Reconnected;
        public bool TryWriteAtGeneration(RdpCommand command, string generation, Action confirmed)
        {
            Attempts++;
            if (Reconnected || CurrentGeneration != generation) return false;
            return WriteCommand(command, confirmed);
        }
    }

    private static void CheckConditionalWrites()
    {
        var plain = new SharedGateway();
        var command = new RdpCommand { Id = "conditional" };
        var callbacks = 0;
        void Confirm() => callbacks++;
        Check(!plain.WriteConditionalCommand(command, "active", Confirm, out var unsupported) && plain.Writes.Count == 0
            && unsupported?.Contains("不支持") == true,
            "a gateway without conditional support cannot fall back to ordinary writes");
        var gateway = new ConditionalGateway();
        Check(!gateway.WriteConditionalCommand(command, "old", Confirm, out var stale) && gateway.Attempts == 0
            && stale?.Contains("会话已变化") == true && stale != gateway.LastError,
            "reject stale generations before reaching the transport");
        gateway.Reconnected = true;
        Check(!gateway.WriteConditionalCommand(command, "active", Confirm, out _) && gateway.Attempts == 1
            && gateway.Writes.Count == 0 && callbacks == 0, "a late reconnect cannot trigger a fallback");
        gateway.Reconnected = false;
        var session = new RdpChannelSession(new RdpChannel { Id = "a" }, gateway);
        Check(!session.TryWriteCommand(command.Id, cb => gateway.WriteConditionalCommand(command, "active", cb, out _),
            out var written, () => false) && !written && gateway.Attempts == 1, "ownership checked before transport");
        Check(gateway.WriteConditionalCommand(command, "active", Confirm, out var failure) && failure is null && gateway.Attempts == 2
            && callbacks == 1 && gateway.Writes.Count == 1, "one transport callback per confirmed write");
    }

    // Replay raw inputs, including foreign rows. Only the production session and batch decide ownership.
    private class SharedGateway : IRdpChannelGateway
    {
        public string LastError => string.Empty;
        public string CommandPath => string.Empty;
        public bool SupportsAck => true;
        public Queue<AckFrame> Acks { get; } = new();
        public RdpStatus? Status { get; set; }
        public Queue<(long Offset, List<RdpLiveLog> Rows)> Batches { get; } = new();
        public List<(string CommandId, long Offset)> Reads { get; } = new();
        public List<string> Releases { get; } = new();
        public List<string> Writes { get; } = new();
        public List<string> Resets { get; } = new();
        public List<string> Events { get; } = new();
        public string CurrentCommandId { get; private set; } = string.Empty;
        public string ConfiguredCommandId { get; private set; } = string.Empty;
        public bool ThrowOnRelease { get; init; }
        public PostTransportFailure ThrowAt { get; set; }
        public int Confirmations { get; private set; }

        public void EnsureDirectory() { }
        public bool WriteCommand(RdpCommand command) => WriteCommand(command, static () => { });
        public bool WriteCommand(RdpCommand command, Action onTransportWritten)
        {
            Writes.Add(command.Id);
            Confirmations++;
            Events.Add($"send:{command.Id}");
            onTransportWritten();
            Events.Add($"callback:{command.Id}");
            try
            {
                ResetStatus(command.Id);
                ConfigureTasks(command);
                return true;
            }
            catch (InvalidOperationException) when (ThrowAt != PostTransportFailure.None)
            {
                return false;
            }
        }
        public bool WriteStop(string commandId, bool emergency) => throw new NotSupportedException();
        public void ResetStatus(string commandId)
        {
            Resets.Add(commandId);
            Events.Add($"reset:{commandId}");
            if (string.Equals(CurrentCommandId, commandId, StringComparison.Ordinal)) return;
            if (ThrowAt == PostTransportFailure.Reset)
                throw new InvalidOperationException("fixture reset-status failure");
            CurrentCommandId = commandId;
            Status = null;
        }
        private void ConfigureTasks(RdpCommand command)
        {
            Events.Add($"configure:{command.Id}");
            ConfiguredCommandId = command.Id;
            if (ThrowAt == PostTransportFailure.Configure)
                throw new InvalidOperationException("fixture configure-tasks failure");
        }
        public AckFrame? TryReadAck(string commandId) => Acks.Dequeue();
        public RdpStatus? TryReadStatus() => Status;
        public void EndLogAnalysis(string commandId)
        {
            Releases.Add(commandId);
            if (ThrowOnRelease) throw new InvalidOperationException("fixture release failure");
        }

        public bool TryReadLiveLogs(string commandId, ref long byteOffset, out List<RdpLiveLog> logs)
        {
            Reads.Add((commandId, byteOffset));
            if (Batches.TryDequeue(out var batch))
            {
                (byteOffset, logs) = batch;
                return true;
            }
            logs = [];
            return false;
        }

        public enum PostTransportFailure
        {
            None,
            Reset,
            Configure,
        }
    }

    private static void CheckSharedGatewayReplacement()
    {
        var gateway = new SharedGateway();
        var retired = new RdpChannelSession(new RdpChannel { Id = "shared" }, gateway);
        var current = new RdpChannelSession(new RdpChannel { Id = "shared" }, gateway);
        var batch = new RunBatch();
        var now = DateTimeOffset.UtcNow;
        var old = Register(batch, retired, "000000000001");
        Check(retired.TryWriteCommand(old.CommandId, () => gateway.WriteCommand(new RdpCommand { Id = old.CommandId })) &&
            gateway.Writes.SequenceEqual([old.CommandId]) && gateway.CurrentCommandId == old.CommandId,
            "The shared gateway records the actual written session and command.");
        batch.Observe(retired, new(DispatchFactKind.WriteStarted, old));
        var timeout = batch.Observe(retired, new(DispatchFactKind.TimedOut, old, MayHaveBeenWritten: true));
        retired.Begin(old.CommandId, 1, now);
        Check(timeout.State.Delivery == DispatchDeliveryEvidence.Unknown && timeout.State.Identity == old,
            "An ACK timeout leaves the first command available for polling.");

        // The read starts under the old owner. Delay applying its terminal snapshot until after replacement.
        gateway.Status = new RdpStatus
        {
            CommandId = old.CommandId, Phase = "error", Progress = 1, Total = 1, UpdatedAt = now.ToString("O"),
            Events = [new RdpTaskEvent { Kind = RdpEventKinds.Finished, Seq = 90, IsAbnormal = true }]
        };
        var oldLine = new RdpLiveLog { CommandId = old.CommandId, Seq = long.MaxValue, Message = "old tail" };
        gateway.Batches.Enqueue((900, [oldLine]));
        var delayed = retired.ReadPollSnapshot(old.CommandId, retired.LiveLogByteOffset, PollFailed);
        Check(delayed.LogsRead && gateway.Reads[0] == (old.CommandId, 0L) &&
            delayed.Logs.SequenceEqual([oldLine]) && delayed.Offset == 900 &&
            retired.LiveLogByteOffset == 0 && retired.ExternalLogs.Count == 0,
            "Reading the old snapshot does not commit its log cursor.");

        var next = Register(batch, current, "000000000002");
        Check(current.TryWriteCommand(next.CommandId, () => gateway.WriteCommand(new RdpCommand { Id = next.CommandId })) &&
            gateway.Writes.SequenceEqual([old.CommandId, next.CommandId]) &&
            gateway.CurrentCommandId == next.CommandId,
            "A replacement writes once and becomes the shared gateway owner.");
        var resetsBeforeReplacement = gateway.Resets.Count;
        Check(!retired.ResetStatusIfOwned(old.CommandId) && gateway.CurrentCommandId == next.CommandId &&
            gateway.Resets.Count == resetsBeforeReplacement,
            "A delayed old callback cannot reset the replacement gateway state.");
        Check(current.ResetStatusIfOwned(next.CommandId) && gateway.CurrentCommandId == next.CommandId,
            "Only the current owner may reset its own command.");
        gateway.Status = null;
        var writing = batch.Observe(current, new(DispatchFactKind.WriteStarted, next));
        Check(old.ChannelId == next.ChannelId && old.SessionId != next.SessionId &&
            ReferenceEquals(retired.Gateway, current.Gateway) && batch.PendingCount == 2 &&
            writing.State.Identity == next && writing.State.Delivery == DispatchDeliveryEvidence.MayHaveBeenWritten,
            "The replacement has its own reserved command on the same gateway.");

        gateway.Acks.Enqueue(new AckFrame { Id = old.CommandId, Ok = true });
        gateway.Acks.Enqueue(new AckFrame { Id = next.CommandId, Ok = true });
        var resetsBeforeLateAck = gateway.Resets.Count;
        var late = ReadAck(retired, old);
        Ignored(batch, current, late, DispatchIgnoreReason.ReplacedSession);
        Ignored(batch, current, late with { Identity = next with { CommandId = old.CommandId } }, DispatchIgnoreReason.StaleCommand);
        Check(gateway.CurrentCommandId == next.CommandId && gateway.Resets.Count == resetsBeforeLateAck &&
            gateway.Writes.Count == 2, "A late ACK neither resets state nor writes the command again.");
        Check(ReferenceEquals(timeout.State, batch.ObservedAttempt(retired)),
            "Misrouted ACKs cannot change delivery evidence on the old slot either.");
        var accepted = batch.Observe(current, ReadAck(current, next));
        Check(!accepted.Ignored && accepted.State.Identity == next && accepted.State.Delivery == DispatchDeliveryEvidence.Accepted,
            "Only the replacement's own ACK establishes acceptance.");
        current.Begin(next.CommandId, 2, now);
        Ignored(batch, current, late, DispatchIgnoreReason.StaleCommand);

        gateway.Status = new RdpStatus
        {
            CommandId = next.CommandId, Phase = "running", Progress = 1, Total = 2, UpdatedAt = now.ToString("O"),
            Events = [new RdpTaskEvent { Kind = RdpEventKinds.TaskStarted, Seq = 1 }]
        };
        var first = new RdpLiveLog { CommandId = next.CommandId, Seq = 1, Message = "new start" };
        gateway.Batches.Enqueue((10, [first]));
        var start = current.ReadPollSnapshot(next.CommandId, current.LiveLogByteOffset, PollFailed);
        current.ApplyLiveLogs(next.CommandId, start.Offset, start.Logs);
        var started = current.Tick(start.Status ?? throw new InvalidOperationException("Missing current status."), now, 30);
        var progress = batch.Observe(current, new(DispatchFactKind.Progress, next, 1));
        Check(start.LogsRead && gateway.Reads[^1] == (next.CommandId, 0L) && started.NewEvents.Count == 1 &&
            !started.CompletionSignaled && current.IsActive && current.LiveLogByteOffset == 10 &&
            current.ExternalLogs.SequenceEqual([first]) && !progress.Ignored && progress.State.Identity == next &&
            progress.State is { Execution: DispatchExecutionResult.Running, LastEventSequence: 1 },
            "The replacement starts at its own cursor with independent progress and live logs.");

        var oldStatus = delayed.Status ?? throw new InvalidOperationException("Missing old status.");
        retired.ApplyLiveLogs(old.CommandId, delayed.Offset, delayed.Logs);
        var oldTick = retired.Tick(oldStatus, now, 30);
        Check(oldTick.CompletionSignaled && oldTick.Abnormal && oldTick.SawFinished &&
            retired.LiveLogByteOffset == 900 && retired.ExternalLogs.SequenceEqual([oldLine]),
            "The delayed failure and its log still belong to the original instance.");
        var failed = batch.Observe(retired, new(DispatchFactKind.Completed, old, 90, DispatchExecutionResult.Failed));
        Check(failed.State.Settled && failed.State.Identity == old && gateway.Releases.Count == 0,
            "Observation alone cannot release either command.");
        Check(batch.TryComplete(retired, Failure) && !batch.TryComplete(retired, Failure) &&
            retired.CompletionReported && !retired.HasCommand && gateway.Releases.SequenceEqual([old.CommandId]) &&
            batch.PendingCount == 1 && batch.IsPending(current) && !current.CompletionReported &&
            current.CommandId == next.CommandId && gateway.CurrentCommandId == next.CommandId && !batch.TryFinalize(),
            "Retiring the old instance releases exactly its command once and keeps the replacement pending.");
        Ignored(batch, retired, late, DispatchIgnoreReason.DuplicateTerminal);

        var staleTick = current.Tick(oldStatus, now, 30);
        Check(staleTick.AwaitingAgent && !staleTick.CompletionSignaled && !staleTick.Abnormal &&
            !staleTick.SawFinished && staleTick.NewEvents.Count == 0 && current.IsActive &&
            current.Progress == 1 && current.Total == 2 && current.Events is [{ Seq: 1 }] &&
            current.CommandId == next.CommandId && ReferenceEquals(progress.State, batch.ObservedAttempt(current)),
            "The old terminal snapshot cannot finish the replacement or advance its event sequence.");

        current.ApplyLiveLogs(old.CommandId, delayed.Offset, delayed.Logs);
        Check(current.LiveLogByteOffset == 10 && current.ExternalLogs.SequenceEqual([first]),
            "An entire late batch for the old command must not move the replacement cursor or append rows.");

        // The outer command matches. The high sequence on the foreign row must not hide the next valid row.
        var second = new RdpLiveLog { CommandId = next.CommandId, Seq = 2, Message = "new progress" };
        gateway.Batches.Enqueue((20, [oldLine, second]));
        var mixed = current.ReadPollSnapshot(next.CommandId, current.LiveLogByteOffset, PollFailed);
        Check(mixed.LogsRead && gateway.Reads[^1] == (next.CommandId, 10L) && mixed.Logs.SequenceEqual([oldLine, second]),
            "Both rows reach the session unchanged, starting at the last committed replacement offset.");
        current.ApplyLiveLogs(next.CommandId, mixed.Offset, mixed.Logs);
        Check(current.LiveLogByteOffset == 20 && current.ExternalLogs is
            [{ Seq: 1, Message: "new start" }, { Seq: 2, Message: "new progress" }] &&
            current.CommandId == next.CommandId && gateway.Releases.SequenceEqual([old.CommandId]),
            "A current batch advances its offset but only its own rows may advance the sequence.");

        gateway.Status = new RdpStatus
        {
            CommandId = next.CommandId, Phase = "done", Progress = 2, Total = 2, UpdatedAt = now.ToString("O"),
            Events = [new RdpTaskEvent { Kind = RdpEventKinds.Finished, Seq = 2 }]
        };
        var tail = new RdpLiveLog { CommandId = next.CommandId, Seq = 3, Message = "new tail" };
        gateway.Batches.Enqueue((30, [tail]));
        var finalRead = gateway.Reads.Count;
        var final = current.ReadPollSnapshot(next.CommandId, current.LiveLogByteOffset, PollFailed);
        current.ApplyLiveLogs(next.CommandId, final.Offset, final.Logs);
        var done = current.Tick(final.Status ?? throw new InvalidOperationException("Missing final status."), now, 30);
        Check(final.LogsRead && gateway.Reads[finalRead] == (next.CommandId, 20L) &&
            done.CompletionSignaled && done.SawFinished && !done.Abnormal &&
            done.NewEvents is [{ Seq: 2 }] && current.Phase == "done" && current.Progress == 2 &&
            current.LiveLogByteOffset == 30 && current.ExternalLogs.SequenceEqual([first, second, tail]) &&
            current.ExternalLogs[^1] is { Seq: 3, Message: "new tail" } &&
            current.ExternalLogs.All(row => row.CommandId == next.CommandId),
            "The replacement can still receive its own final event and logs after the old owner releases.");
        // Status-event and live-log sequence numbers are intentionally different. The old
        // max-sequence log must neither change on release nor suppress the new owner's small sequence.
        Check(retired.LiveLogByteOffset == 900 && retired.ExternalLogs.SequenceEqual([oldLine]) &&
            retired.ExternalLogs is [{ Seq: long.MaxValue, Message: "old tail" }] &&
            retired.ExternalLogs[0].CommandId == old.CommandId && retired.Events is [{ Seq: 90 }],
            "Retiring the original owner retains its own independent event and live-log cursors.");
        var completed = batch.Observe(current, new(DispatchFactKind.Completed, next, 2, DispatchExecutionResult.Succeeded));
        Check(!completed.Ignored && completed.State.Identity == next && completed.State.Settled &&
            completed.State.Delivery == DispatchDeliveryEvidence.Accepted && completed.State.LastEventSequence == 2 &&
            gateway.Releases.SequenceEqual([old.CommandId]), "The new command remains owned until host settlement.");
        Check(batch.TryComplete(current, Success) && !batch.TryComplete(current, Failure) &&
            current.CompletionReported && !current.HasCommand && gateway.Releases.SequenceEqual([old.CommandId, next.CommandId]) &&
            !current.ResetStatusIfOwned(next.CommandId) && batch.Results.SequenceEqual([Failure, Success]) &&
            batch.TryFinalize() && !batch.TryFinalize(),
            "Both instances settle once and release their own commands in order.");

        static void PollFailed(string operation, Exception error) => throw new InvalidOperationException(operation, error);

        static DispatchAttemptFact ReadAck(RdpChannelSession session, DispatchAttemptIdentity owner)
        {
            var ack = session.Gateway.TryReadAck(owner.CommandId);
            if (ack is not { Ok: true }) throw new InvalidOperationException("Expected a positive ACK.");
            return new(DispatchFactKind.Acknowledged, owner with { CommandId = ack.Id });
        }
    }

    private static void CheckPostTransportWriteFailure()
    {
        var gateway = new SharedGateway();
        var retired = new RdpChannelSession(new RdpChannel { Id = "shared" }, gateway);
        var current = new RdpChannelSession(new RdpChannel { Id = "shared" }, gateway);
        var batch = new RunBatch();
        var old = Register(batch, retired, "000000000001");
        Check(retired.TryWriteCommand(old.CommandId, () => gateway.WriteCommand(new RdpCommand { Id = old.CommandId })),
            "The previous owner writes before the post-send failure fixture.");

        gateway.ThrowAt = SharedGateway.PostTransportFailure.Configure;
        var next = Register(batch, current, "000000000002");
        var sent = current.TryWriteCommand(next.CommandId, confirm =>
            ((IRdpChannelGateway)gateway).WriteCommand(new RdpCommand { Id = next.CommandId }, confirm));
        Check(!sent && gateway.Confirmations == 2 &&
            gateway.Writes.SequenceEqual([old.CommandId, next.CommandId]) &&
            gateway.CurrentCommandId == next.CommandId,
            "A post-send local failure reports failure but retains the actual write owner.");

        var resets = gateway.Resets.Count;
        Check(!retired.ResetStatusIfOwned(old.CommandId) && gateway.CurrentCommandId == next.CommandId &&
            gateway.Resets.Count == resets,
            "A late ACK from the previous owner cannot reset the newly written command.");
        retired.ReleaseGatewayOwnership(old.CommandId);
        Check(current.ResetStatusIfOwned(next.CommandId),
            "An old release cannot clear the new owner.");
        current.ReleaseGatewayOwnership(next.CommandId);
        current.ReleaseGatewayOwnership(next.CommandId);
        Check(!current.ResetStatusIfOwned(next.CommandId) && !retired.ResetStatusIfOwned(old.CommandId),
            "Repeated release is idempotent and only clears its matching owner.");
    }

    private static void CheckTransportCallbackFailureOrdering()
    {
        foreach (var failure in new[]
                 {
                     SharedGateway.PostTransportFailure.Reset,
                     SharedGateway.PostTransportFailure.Configure,
                 })
        {
            var gateway = new SharedGateway();
            var previous = new RdpChannelSession(new RdpChannel { Id = "shared" }, gateway);
            var current = new RdpChannelSession(new RdpChannel { Id = "shared" }, gateway);
            var batch = new RunBatch();
            var old = Register(batch, previous, "000000000001");
            Check(previous.TryWriteCommand(old.CommandId, confirm =>
                    ((IRdpChannelGateway)gateway).WriteCommand(new RdpCommand { Id = old.CommandId }, confirm)),
                "The previous owner writes before the post-transport ordering fixture.");
            gateway.Events.Clear();

            gateway.ThrowAt = failure;
            var next = Register(batch, current, "000000000002");
            var sent = current.TryWriteCommand(next.CommandId, confirm =>
                    ((IRdpChannelGateway)gateway).WriteCommand(new RdpCommand { Id = next.CommandId }, confirm),
                out var transportWritten);
            string[] expected = failure == SharedGateway.PostTransportFailure.Reset
                ? [$"send:{next.CommandId}", $"callback:{next.CommandId}", $"reset:{next.CommandId}"]
                : [$"send:{next.CommandId}", $"callback:{next.CommandId}", $"reset:{next.CommandId}",
                    $"configure:{next.CommandId}"];
            Check(!sent && transportWritten && gateway.Events.SequenceEqual(expected) &&
                gateway.Confirmations == 2 && gateway.Writes.SequenceEqual([old.CommandId, next.CommandId]) &&
                gateway.ConfiguredCommandId == (failure == SharedGateway.PostTransportFailure.Configure
                    ? next.CommandId : old.CommandId),
                $"The transport callback precedes {failure} and still preserves the confirmed write.");

            var resets = gateway.Resets.Count;
            Check(!previous.ResetStatusIfOwned(old.CommandId) && gateway.Resets.Count == resets,
                "A failed post-transport handoff cannot let the retired owner reset the replacement.");
            gateway.ThrowAt = SharedGateway.PostTransportFailure.None;
            Check(current.ResetStatusIfOwned(next.CommandId),
                "Ownership is recorded even when reset or task configuration throws after transport confirmation.");
            current.ReleaseGatewayOwnership(next.CommandId);
        }
    }

    private static void CheckOwnershipConcurrency()
    {
        var gateway = new SharedGateway();
        var first = new RdpChannelSession(new RdpChannel { Id = "first" }, gateway);
        var second = new RdpChannelSession(new RdpChannel { Id = "second" }, gateway);
        var start = new ManualResetEventSlim(false);
        var failures = 0;
        Task[] workers =
        [
            Task.Run(() =>
            {
                start.Wait();
                for (var i = 0; i < 100; i++)
                {
                    try
                    {
                        var id = $"first-{i}";
                        first.TryWriteCommand(id, confirm => gateway.WriteCommand(new RdpCommand { Id = id }, confirm));
                        first.ResetStatusIfOwned(id);
                        first.ReleaseGatewayOwnership(id);
                    }
                    catch { Interlocked.Increment(ref failures); }
                }
            }),
            Task.Run(() =>
            {
                start.Wait();
                for (var i = 0; i < 100; i++)
                {
                    try
                    {
                        var id = $"second-{i}";
                        second.TryWriteCommand(id, confirm => gateway.WriteCommand(new RdpCommand { Id = id }, confirm));
                        second.ResetStatusIfOwned(id);
                        second.ReleaseGatewayOwnership(id);
                    }
                    catch { Interlocked.Increment(ref failures); }
                }
            }),
            Task.Run(() =>
            {
                start.Wait();
                for (var i = 0; i < 200; i++)
                {
                    try
                    {
                        first.ResetStatusIfOwned("missing");
                        second.ResetStatusIfOwned("missing");
                    }
                    catch { Interlocked.Increment(ref failures); }
                }
            })
        ];
        start.Set();
        var completed = Task.WaitAll(workers, TimeSpan.FromSeconds(10));
        start.Dispose();
        Check(completed && Volatile.Read(ref failures) == 0 && gateway.Writes.Count == 200,
            "Concurrent write, reset and release calls complete without deadlock.");
        Check(!first.ResetStatusIfOwned("first-99") && !second.ResetStatusIfOwned("second-99"),
            "Concurrent ownership operations leave no stale owner after release.");
    }

    private static void CheckStaleLogBounds()
    {
        var gateway = new SharedGateway();
        var session = new RdpChannelSession(new RdpChannel { Id = "logs" }, gateway);
        var batch = new RunBatch();
        var id = Register(batch, session, "current-log");
        session.Begin(id.CommandId, 2, DateTimeOffset.UtcNow);
        var first = new RdpLiveLog { CommandId = id.CommandId, Seq = 1, Message = "first" };
        gateway.Batches.Enqueue((10, [first]));
        var start = session.ReadPollSnapshot(id.CommandId, session.LiveLogByteOffset, PollFailed);
        session.ApplyLiveLogs(id.CommandId, start.Offset, start.Logs);
        var old = new RdpLiveLog { CommandId = "old-log", Seq = long.MaxValue, Message = "old" };
        var duplicate = new RdpLiveLog { CommandId = id.CommandId, Seq = 1, Message = "duplicate" };
        gateway.Batches.Enqueue((4, [old, duplicate]));
        var stale = session.ReadPollSnapshot(id.CommandId, session.LiveLogByteOffset, PollFailed);
        session.ApplyLiveLogs(id.CommandId, stale.Offset, stale.Logs);
        Check(stale.LogsRead && stale.Offset == 4 && session.LiveLogByteOffset == 10 &&
            session.ExternalLogs.SequenceEqual([first]),
            "A stale offset cannot rewind the committed cursor or accept old and duplicate rows.");

        var next = new RdpLiveLog { CommandId = id.CommandId, Seq = 2, Message = "second" };
        gateway.Batches.Enqueue((20, [old, next]));
        var mixed = session.ReadPollSnapshot(id.CommandId, session.LiveLogByteOffset, PollFailed);
        session.ApplyLiveLogs(id.CommandId, mixed.Offset, mixed.Logs);
        Check(mixed.LogsRead && mixed.Offset == 20 && session.LiveLogByteOffset == 20 &&
            session.ExternalLogs.SequenceEqual([first, next]),
            "A foreign max sequence row cannot block the next valid row or exceed the offset bounds.");

        static void PollFailed(string operation, Exception error) => throw new InvalidOperationException(operation, error);
    }

    private static void CheckReleaseFailure()
    {
        var gateway = new SharedGateway { ThrowOnRelease = true };
        var session = new RdpChannelSession(new RdpChannel { Id = "release" }, gateway);
        var batch = new RunBatch();
        var id = Register(batch, session, "release-failure");
        Check(session.TryWriteCommand(id.CommandId, () => gateway.WriteCommand(new RdpCommand { Id = id.CommandId })) &&
            gateway.Writes.SequenceEqual([id.CommandId]),
            "The release-failure fixture writes its command once.");
        session.Begin(id.CommandId, 1, DateTimeOffset.UtcNow);
        // This fixture isolates failure during resource release, not a missing completion
        // observation. Keep the actual failed outcome aligned so the later journal test is independent.
        var observed = batch.Observe(session, new(DispatchFactKind.Completed, id, Result: DispatchExecutionResult.Failed));
        Check(!observed.Ignored && observed.State.Settled && observed.State.Execution == DispatchExecutionResult.Failed &&
            batch.IsPending(session) && batch.Results.Count == 0 && gateway.Releases.Count == 0,
            "The failed execution is observed without settling or releasing before the host completes it.");
        Check(batch.TryComplete(session, Failure) && !batch.TryComplete(session, Failure) &&
            session.CompletionReported && !session.HasCommand && batch.PendingCount == 0 &&
            batch.Results.SequenceEqual([Failure]) && gateway.Releases.SequenceEqual([id.CommandId]) &&
            gateway.Writes.Count == 1,
            "A release exception cannot repeat settlement, completion or command release.");
    }

    private static void CheckInterleavedChannels()
    {
        var differences = new List<string>();
        var batch = new RunBatch((operation, _) => differences.Add(operation));
        var first = Remote("first");
        var second = Remote("second");
        var a = Register(batch, first, "command-a");
        var b = Register(batch, second, "command-b");
        Check(!batch.Observe(first, new(DispatchFactKind.Registered, a)).Ignored && !first.HasCommand &&
            batch.ObservedAttempt(first)?.Identity == a &&
            !batch.Observe(first, new(DispatchFactKind.WriteStarted, a)).Ignored &&
            !batch.Observe(second, new(DispatchFactKind.WriteStarted, b)).Ignored, "Reserved IDs bind before Begin.");
        Ignored(batch, first, new(DispatchFactKind.Acknowledged, a with { CommandId = b.CommandId }), DispatchIgnoreReason.StaleCommand);
        var timeout = batch.Observe(second, new(DispatchFactKind.TimedOut, b, MayHaveBeenWritten: true, FailureStage: "ack-timeout"));
        var ack = batch.Observe(first, new(DispatchFactKind.Acknowledged, a));
        Check(!timeout.State.Settled && timeout.State.Delivery == DispatchDeliveryEvidence.Unknown &&
            ack.State.Delivery == DispatchDeliveryEvidence.Accepted && !ack.State.HasExecutionEvidence,
            "ACK and timeout on different channels retain separate delivery evidence.");
        first.Begin(a.CommandId, 2, DateTimeOffset.Now);
        second.Begin(b.CommandId, 1, DateTimeOffset.Now);
        var task = batch.Observe(first, new(DispatchFactKind.TaskEvent, a, 7, DispatchExecutionResult.Failed));
        var progress = batch.Observe(second, new(DispatchFactKind.Progress, b, 7));
        Check(!task.Ignored && !task.State.Settled && task.State.Delivery == DispatchDeliveryEvidence.Accepted &&
            progress.State.HasExecutionEvidence && progress.State.Delivery == DispatchDeliveryEvidence.Unknown &&
            progress.State.FailureStage == "ack-timeout", "Begin retains ACK and timeout. A failed task does not close its channel.");
        Ignored(batch, first, new(DispatchFactKind.TaskEvent, a, 7), DispatchIgnoreReason.DuplicateEvent);
        Ignored(batch, second, new(DispatchFactKind.Progress, b, 6), DispatchIgnoreReason.OutOfOrderEvent);
        Ignored(batch, second, new(DispatchFactKind.Rejected, b), DispatchIgnoreReason.ConflictingExecutionEvidence);
        var lateAck = batch.Observe(second, new(DispatchFactKind.Acknowledged, b));
        Check(lateAck.State.Delivery == DispatchDeliveryEvidence.Accepted && lateAck.State.Execution == DispatchExecutionResult.Running &&
            lateAck.State.LastEventSequence == 7, "A late positive ACK retains progress and its cursor.");

        var request = batch.Observe(second, new(DispatchFactKind.StopRequested, b));
        var stopping = batch.Observe(second, new(DispatchFactKind.StopAcknowledged, b));
        Check(request.State.StopRequested && !request.State.StopAcknowledged && !stopping.Ignored &&
            stopping.State.StopAcknowledged && !stopping.State.Settled && batch.PendingCount == 2,
            "Stop acknowledgement is not a stopped result.");
        var completed = batch.Observe(first, new(DispatchFactKind.Completed, a, 7, DispatchExecutionResult.Succeeded));
        var stopped = batch.Observe(second, new(DispatchFactKind.StopObserved, b));
        Check(completed.State.Settled && completed.State.Execution == DispatchExecutionResult.Succeeded &&
            stopped.State.Settled && stopped.State.Execution == DispatchExecutionResult.Stopped &&
            batch.PendingCount == 2 && batch.Results.Count == 0, "Only the host can settle either slot.");
        Ignored(batch, first, new(DispatchFactKind.Completed, a, 8, DispatchExecutionResult.Failed), DispatchIgnoreReason.DuplicateTerminal);
        CompleteOnce(batch, second, Stopped);
        Check(!batch.TryFinalize(), "One channel is still pending.");
        Ignored(batch, second, new(DispatchFactKind.Progress, b, 8), DispatchIgnoreReason.DuplicateTerminal);
        CompleteOnce(batch, first, Success);
        Check(batch.TryFinalize() && !batch.TryFinalize() && batch.Results.Count == 2 && differences.Count == 0,
            "Matching observations produce no difference and one finalization.");
    }

    private static void CheckStartupAndLocal()
    {
        var differences = new List<string>();
        var batch = new RunBatch((operation, _) => differences.Add(operation));
        var preparation = Remote("preflight");
        var stoppedBeforeCommand = Remote("stopped-before-command");
        var reserved = Remote("preflight-after-reservation");
        var stoppedReserved = Remote("stopped-after-reservation");
        var bound = Remote("preflight-after-bind");
        var failed = Remote("not-written");
        var uncertain = Remote("uncertain");
        var local = new RdpChannelSession(null, new PollFailureGateway());
        var pre = Register(batch, preparation, "");
        var stoppedPre = Register(batch, stoppedBeforeCommand, "");
        var reservedId = Register(batch, reserved, "reserved-before-preflight");
        var stoppedReservedId = Register(batch, stoppedReserved, "reserved-stop-before-preflight");
        var boundId = Register(batch, bound, "bound-before-preflight");
        var write = Register(batch, failed, "reserved");
        var pending = Register(batch, uncertain, "maybe-written");
        Check(batch.Register(local), "A local group keeps its normal host slot.");
        Ignored(batch, local, new(DispatchFactKind.Acknowledged, pending), DispatchIgnoreReason.UnownedEvent);
        CompleteOnce(batch, local, Stopped with { IsRemote = false });
        Check(batch.ObservedAttempt(local) is null, "Local completion creates no dispatch attempt.");

        var stoppedBefore = batch.Observe(stoppedBeforeCommand,
            new(DispatchFactKind.PreparationFailed, stoppedPre, Result: DispatchExecutionResult.Stopped,
                FailureStage: "preflight-stop"));
        Check(stoppedBefore.State is { Settled: true, Execution: DispatchExecutionResult.Stopped,
                Delivery: DispatchDeliveryEvidence.None },
            "An unsent empty command with an explicit stop settles as stopped.");
        CompleteOnce(batch, stoppedBeforeCommand, Stopped);

        var beforeCommand = batch.Observe(preparation, new(DispatchFactKind.PreparationFailed, pre, FailureStage: "preflight"));
        var notWritten = batch.Observe(failed, new(DispatchFactKind.WriteFailed, write));
        Check(beforeCommand.State is { Settled: true, Execution: DispatchExecutionResult.Failed, Delivery: DispatchDeliveryEvidence.None } &&
            notWritten.State is { Settled: true, Execution: DispatchExecutionResult.Failed, Delivery: DispatchDeliveryEvidence.None },
            "Preflight and definite write failures settle without a delivery receipt.");
        CompleteOnce(batch, preparation, Failure);
        CompleteOnce(batch, failed, Failure);
        batch.Observe(reserved, new(DispatchFactKind.Registered, reservedId));
        var reservedFailure = batch.Observe(reserved, new(DispatchFactKind.PreparationFailed, reservedId));
        Check(!reserved.HasCommand && reservedFailure.State.Identity == reservedId && reservedFailure.State.Settled &&
            reservedFailure.State.Execution == DispatchExecutionResult.Failed &&
            reservedFailure.State.Delivery == DispatchDeliveryEvidence.None, "A reserved command can fail before Begin without starting polling.");
        CompleteOnce(batch, reserved, Failure);

        batch.Observe(stoppedReserved, new(DispatchFactKind.Registered, stoppedReservedId));
        var stoppedReservedDecision = batch.Observe(stoppedReserved,
            new(DispatchFactKind.PreparationFailed, stoppedReservedId, Result: DispatchExecutionResult.Stopped));
        Check(!stoppedReserved.HasCommand && stoppedReservedDecision.State.Identity == stoppedReservedId &&
            stoppedReservedDecision.State is { Settled: true, Execution: DispatchExecutionResult.Stopped,
                Delivery: DispatchDeliveryEvidence.None },
            "A first reserved command can also settle as an explicit stop without starting polling.");
        CompleteOnce(batch, stoppedReserved, Stopped);

        batch.Observe(bound, new(DispatchFactKind.Registered, boundId));
        bound.Begin(boundId.CommandId, 1, DateTimeOffset.Now);
        var stoppedAfterBind = batch.Observe(bound, new(DispatchFactKind.PreparationFailed, boundId,
            Result: DispatchExecutionResult.Stopped));
        Check(stoppedAfterBind.State is { Settled: true, Execution: DispatchExecutionResult.Stopped,
                Delivery: DispatchDeliveryEvidence.None },
            "A command bound before any write can still settle as an explicit stop.");
        CompleteOnce(batch, bound, Stopped);
        Check(differences.Count == 0, "Matching startup failures and local execution are silent.");

        batch.Observe(uncertain, new(DispatchFactKind.WriteStarted, pending));
        var unknown = batch.Observe(uncertain, new(DispatchFactKind.WriteFailed, pending, MayHaveBeenWritten: true));
        Check(unknown.State is { Settled: false, Delivery: DispatchDeliveryEvidence.Unknown, Execution: DispatchExecutionResult.Unknown },
            "An uncertain write proves neither failure nor acceptance.");
        Ignored(batch, uncertain, new(DispatchFactKind.PreparationFailed, pending,
            Result: DispatchExecutionResult.Stopped), DispatchIgnoreReason.ConflictingDeliveryEvidence);
        CompleteOnce(batch, uncertain, Failure);
        Ignored(batch, uncertain, new(DispatchFactKind.Acknowledged, pending), DispatchIgnoreReason.DuplicateTerminal);
        Check(differences.SequenceEqual(["dispatch.readonly-delivery-unknown"]) && batch.Results.Count == 8 &&
            batch.TryFinalize() && !batch.TryFinalize(), "Host failure closes its own slot, preserving uncertain delivery and one diagnostic.");
    }

    private static void CheckDifferences(RunnerFixture fixture)
    {
        var batch = new RunBatch();
        string Compare(DispatchExecutionResult outcome, RunPartResult actual, string command = PrivateText)
        {
            var session = Remote(PrivateText);
            var id = Register(batch, session, command);
            var now = DateTimeOffset.Now;
            session.Begin(id.CommandId, 1, now);
            session.Tick(new RdpStatus { CommandId = id.CommandId, Phase = "done", UpdatedAt = now.ToString("O") }, now, 30);
            var kind = outcome == DispatchExecutionResult.Running ? DispatchFactKind.Progress : DispatchFactKind.Completed;
            var decision = batch.Observe(session, new(kind, id, Result: outcome, FailureStage: PrivateText));
            Check(!decision.Ignored && decision.State.Execution == outcome, "Only the supplied fact determines the observed result.");
            CompleteOnce(batch, session, actual);
            return session.InstanceId;
        }
        const string safeCommand = "12345abc6789";
        Compare(DispatchExecutionResult.Running, Success, safeCommand);
        var fallback = Compare(DispatchExecutionResult.Unknown, Success);
        Compare(DispatchExecutionResult.Succeeded, Stopped);
        Compare(DispatchExecutionResult.Stopped, Success);
        Compare(DispatchExecutionResult.Succeeded, Failure);
        Compare(DispatchExecutionResult.Failed, Success);
        Compare(DispatchExecutionResult.Failed, Failure);
        Check(batch.TryFinalize() && batch.Results.Count == 7 && batch.ComparisonFailureCount == 0,
            "Comparisons do not replace the actual results.");

        var reports = 0;
        var broken = new RunBatch((_, _) => { reports++; throw new InvalidOperationException(PrivateText); });
        var pending = Remote("broken-observer");
        Register(broken, pending, "");
        CompleteOnce(broken, pending, Failure);
        Check(reports == 1 && broken.ComparisonFailureCount == 1 && broken.TryFinalize() && !broken.TryFinalize(),
            "A broken reporter cannot block or repeat host completion.");

        var rows = Directory.EnumerateFiles(Path.Combine(fixture.Path, "failures"), "*.log").SelectMany(File.ReadLines)
            .Where(row => row.Contains(" dispatch.readonly-", StringComparison.Ordinal)).ToArray();
        int Count(string category) => rows.Count(row => row.Contains($" dispatch.readonly-{category} ", StringComparison.Ordinal));
        Check(rows.Length == 6 && Count("unsettled") == 1 && Count("result-unknown") == 1 && Count("stop-mismatch") == 2 &&
            Count("abnormal-mismatch") == 2 && rows.All(row => !row.Contains(PrivateText)),
            "The real journal contains one fixed category per mismatch without private input or exception text.");
        Check(rows.Single(row => row.Contains(" dispatch.readonly-unsettled ")).Contains($" {safeCommand} ") &&
            rows.Single(row => row.Contains(" dispatch.readonly-result-unknown ")).Contains($" {fallback} "),
            "Multiple attempts in one batch can be distinguished by the safe command or generated instance ID.");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
