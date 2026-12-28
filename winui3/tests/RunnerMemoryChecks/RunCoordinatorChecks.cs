using Yomori.Domain.Runs;
using Yomori.Models;
using Yomori.Services;

internal static class RunCoordinatorChecks
{
    private static readonly RunPartResult Success = new("remote", true, false, "done");
    private static readonly RunPartResult Failed = Success with { Abnormal = true };
    private static readonly RunPartResult Stopped = Success with { Stopped = true };
    private static readonly RunPartResult Local = Success with { IsRemote = false };

    public static void Run()
    {
        CheckRunStateMachine();
        CheckPlanAndCancellation();
        CheckFirstLocalRegistration();
        CheckLaunchAdmissions();
        CheckHostSettlementLedger();
        CheckHostActions();
        CheckRegistrationAndOwnership();
        CheckStartupAndFailures();
        CheckRetentionAndRelease();
        CheckObserverFailures();
        var baseline = Replay(false);
        var observed = Replay(true);
        Check(baseline == observed && observed == new Trace("C1,C2", "C2", "C1,C2", 3, 2, 1, 1),
            "Recording must preserve host command, stop, release, part publication and finalization counts.");
    }

    private static void CheckRunStateMachine()
    {
        var empty = RunMachineState.Empty;
        var slotOne = new RunCommandRequest("batch-a", "channel-a", "s1", null, true, 2);
        var slotTwo = new RunCommandRequest("batch-a", "channel-a", "s2", null, true, 1);
        var plan = new RunPlanSnapshot("batch-a", "checks", [slotOne, slotTwo]);

        var cancelled = RunStateMachine.Advance(empty, RunEvent.Start(plan, cancelled: true));
        Check(ReferenceEquals(empty, cancelled.State) && !cancelled.HasInstructions &&
            cancelled.IgnoreReason == RunIgnoreReason.Cancelled, "Cancelled startup must not create a batch.");
        var noPlan = RunStateMachine.Advance(empty, RunEvent.Start(null));
        Check(ReferenceEquals(empty, noPlan.State) && !noPlan.HasInstructions &&
            noPlan.IgnoreReason == RunIgnoreReason.Empty, "Empty startup must not create a batch.");

        var started = RunStateMachine.Advance(empty, RunEvent.Start(plan, "start-1"));
        var state = started.State;
        Check(started.Accepted && started.Directives.Count == 2 &&
            started.Directives.All(item => item.Kind == RunDirectiveKind.PrepareSession) &&
            state.ActiveBatch is { Stage: RunBatchStage.Preparing } && state.Dedupe.ContainsBatch("batch-a"),
            "Accepted startup prepares every reserved session exactly once.");
        var duplicateEvent = RunStateMachine.Advance(state, RunEvent.Start(plan, "start-1"));
        Check(ReferenceEquals(state, duplicateEvent.State) && !duplicateEvent.HasInstructions &&
            duplicateEvent.IgnoreReason == RunIgnoreReason.DuplicateEvent,
            "A repeated event ID is ignored without changing state.");
        var duplicateStart = RunStateMachine.Advance(state, RunEvent.Start(plan, "start-2"));
        Check(ReferenceEquals(state, duplicateStart.State) && !duplicateStart.HasInstructions &&
            duplicateStart.IgnoreReason == RunIgnoreReason.DuplicateBatch,
            "Duplicate startup must leave the active batch untouched.");
        var other = new RunPlanSnapshot("batch-b", "checks",
            [new RunCommandRequest("batch-b", "channel-b", "s9", "C9", true, 1)]);
        var conflict = RunStateMachine.Advance(state, RunEvent.Start(other, "start-3"));
        Check(ReferenceEquals(state, conflict.State) && !conflict.HasInstructions &&
            conflict.IgnoreReason == RunIgnoreReason.ActiveBatchConflict,
            "A second active batch cannot be created.");
        var emptyBind = RunStateMachine.Advance(state, RunEvent.BindCommand("batch-a", null, "C1"));
        Check(ReferenceEquals(state, emptyBind.State) && !emptyBind.HasInstructions &&
            emptyBind.IgnoreReason == RunIgnoreReason.UnknownSession, "Empty session input has no side effect.");
        var unpreparedOutcome = MakeOutcome("batch-a", "channel-a", "s1", "C1", DispatchExecutionResult.Stopped);
        var unprepared = RunStateMachine.Advance(state,
            RunEvent.RequestCompletion(unpreparedOutcome, "complete-unprepared"));
        Check(ReferenceEquals(state, unprepared.State) && !unprepared.HasInstructions && !unprepared.Accepted,
            "An unprepared session cannot request completion.");

        var bound = Apply(ref state, RunEvent.BindCommand("batch-a", "s1", "C1", "bind-1"));
        Check(bound.Accepted && !bound.HasInstructions &&
            state.ActiveBatch!.Find("s1")!.Command.CommandId == "C1",
            "Binding is recorded before preparation without issuing a write.");
        var prepared = Apply(ref state, RunEvent.SessionPrepared("batch-a", "s1", "prepare-1"));
        Check(prepared.Directives.Count == 1 && prepared.Directives[0].Kind == RunDirectiveKind.WriteCommand &&
            prepared.Directives[0].SessionId == "s1" && state.ActiveBatch!.Find("s1") is
            { WriteIssued: true, Stage: RunSessionStage.Writing },
            "Prepared bound sessions receive at most one command write directive.");
        var writeReplay = RunStateMachine.Advance(state, RunEvent.SessionPrepared("batch-a", "s1", "prepare-2"));
        Check(ReferenceEquals(state, writeReplay.State) && !writeReplay.HasInstructions,
            "Repeated preparation cannot write the command again.");
        var rebind = RunStateMachine.Advance(state, RunEvent.BindCommand("batch-a", "s1", "C2", "bind-2"));
        Check(ReferenceEquals(state, rebind.State) && !rebind.HasInstructions &&
            rebind.IgnoreReason == RunIgnoreReason.CommandConflict,
            "A bound command cannot be replaced.");

        var preparedTwo = Apply(ref state, RunEvent.SessionPrepared("batch-a", "s2", "prepare-3"));
        Check(preparedTwo.Accepted && !preparedTwo.HasInstructions &&
            state.ActiveBatch!.Find("s2") is { Stage: RunSessionStage.Ready, WriteIssued: false },
            "An unbound remote session waits for its command binding.");
        var unboundOutcome = MakeOutcome("batch-a", "channel-a", "s2", null, DispatchExecutionResult.Succeeded);
        var unbound = RunStateMachine.Advance(state, RunEvent.RequestCompletion(unboundOutcome, "complete-unbound"));
        Check(ReferenceEquals(state, unbound.State) && !unbound.HasInstructions &&
            unbound.IgnoreReason == RunIgnoreReason.CommandNotBound,
            "An unbound remote session cannot request completion.");
        var boundTwo = Apply(ref state, RunEvent.BindCommand("batch-a", "s2", "C2", "bind-3"));
        Check(boundTwo.Directives.Count == 1 && boundTwo.Directives[0].Kind == RunDirectiveKind.WriteCommand &&
            state.ActiveBatch!.Find("s2")!.WriteIssued,
            "Binding a prepared session issues its one write directive.");
        Check(state.ActiveBatch.Stage == RunBatchStage.Running,
            "The batch runs after all planned sessions leave preparation.");

        var writeStarted = MakeFact(state.ActiveBatch!.Find("s1")!.Attempt,
            DispatchFactKind.WriteStarted, sequence: 1);
        var startedFact = Apply(ref state, RunEvent.ReportFact(writeStarted, "fact-1"));
        Check(startedFact.Accepted && !startedFact.HasInstructions &&
            state.ActiveBatch!.Find("s1") is { Stage: RunSessionStage.Writing } &&
            state.ActiveBatch.Find("s1")!.Attempt.Delivery == DispatchDeliveryEvidence.MayHaveBeenWritten,
            "A write fact advances delivery without retrying the write.");
        var duplicateFact = RunStateMachine.Advance(state, RunEvent.ReportFact(writeStarted, "fact-2"));
        Check(ReferenceEquals(state, duplicateFact.State) && !duplicateFact.HasInstructions &&
            duplicateFact.IgnoreReason == RunIgnoreReason.DuplicateFact,
            "A repeated fact has no instructions or state change.");

        var writeFailed = MakeFact(state.ActiveBatch!.Find("s1")!.Attempt,
            DispatchFactKind.WriteFailed, sequence: 2, mayHaveBeenWritten: true, failureStage: "write-unknown");
        var unknown = Apply(ref state, RunEvent.ReportFact(writeFailed, "fact-3"));
        Check(unknown.Accepted && !unknown.HasInstructions &&
            state.ActiveBatch!.Find("s1") is { Stage: RunSessionStage.Running, WriteIssued: true } &&
            state.ActiveBatch.Find("s1")!.Attempt.Delivery == DispatchDeliveryEvidence.Unknown,
            "An uncertain write is retained as delivery-unknown and never rewritten.");

        var wrongCommandAttempt = DispatchAttemptState.Initial(
            new DispatchAttemptIdentity("batch-a", "channel-a", "s1", "C9"));
        var wrongCommandFact = MakeFact(wrongCommandAttempt, DispatchFactKind.WriteStarted, sequence: 1);
        var staleCommand = RunStateMachine.Advance(state, RunEvent.ReportFact(wrongCommandFact));
        Check(ReferenceEquals(state, staleCommand.State) && !staleCommand.HasInstructions &&
            staleCommand.IgnoreReason == RunIgnoreReason.StaleCommand,
            "A fact from an old command cannot change the bound slot.");
        var oldSessionAttempt = DispatchAttemptState.Initial(
            new DispatchAttemptIdentity("batch-a", "channel-a", "old-session", "C1"));
        var oldSessionFact = MakeFact(oldSessionAttempt, DispatchFactKind.WriteStarted, sequence: 1);
        var staleSession = RunStateMachine.Advance(state, RunEvent.ReportFact(oldSessionFact));
        Check(ReferenceEquals(state, staleSession.State) && !staleSession.HasInstructions &&
            staleSession.IgnoreReason == RunIgnoreReason.StaleSession,
            "A fact from an old session instance is ignored.");
        var oldBatchAttempt = DispatchAttemptState.Initial(
            new DispatchAttemptIdentity("old-batch", "channel-a", "s1", "C1"));
        var oldBatchFact = MakeFact(oldBatchAttempt, DispatchFactKind.WriteStarted, sequence: 1);
        var staleBatch = RunStateMachine.Advance(state, RunEvent.ReportFact(oldBatchFact));
        Check(ReferenceEquals(state, staleBatch.State) && !staleBatch.HasInstructions &&
            staleBatch.IgnoreReason == RunIgnoreReason.StaleBatch,
            "A fact from an old batch is ignored.");

        var stopped = Apply(ref state, RunEvent.Stop("batch-a", "s1", "user-request", "stop-1"));
        var stopDirective = stopped.Directives.Single();
        Check(stopDirective.Kind == RunDirectiveKind.RequestStop &&
            state.ActiveBatch!.Find("s1") is { Stage: RunSessionStage.Stopping, AcceptedOutcome: null } &&
            !state.ActiveBatch.Find("s1")!.IsTerminal,
            "A stop request records intent and a directive, not a terminal result.");
        var stopReplay = RunStateMachine.Advance(state,
            RunEvent.Stop("batch-a", "s1", "user-request", "stop-2"));
        Check(ReferenceEquals(state, stopReplay.State) && !stopReplay.HasInstructions,
            "Repeating the same stop intent is idempotent.");
        var retryStop = Apply(ref state, RunEvent.RetryStop("batch-a", "s1", "reconnected", "stop-3"));
        var resend = retryStop.Directives.Single();
        Check(resend.Kind == RunDirectiveKind.ResendStop && resend.OperationId != stopDirective.OperationId &&
            state.ActiveBatch!.Find("s1") is { Stage: RunSessionStage.Stopping, StopVersion: 2 } &&
            !state.ActiveBatch.Find("s1")!.IsTerminal,
            "A reconnected session can reissue stop without making it terminal.");

        var stopAckFact = MakeFact(state.ActiveBatch!.Find("s1")!.Attempt,
            DispatchFactKind.StopAcknowledged, sequence: 3);
        var stopAck = Apply(ref state, RunEvent.ReportFact(stopAckFact, "fact-4"));
        Check(stopAck.Accepted && !stopAck.HasInstructions &&
            state.ActiveBatch!.Find("s1") is { Stage: RunSessionStage.Stopping, Attempt.StopAcknowledged: true } &&
            state.ActiveBatch.Find("s1")!.AcceptedOutcome is null && state.DisplayHistory.Count == 0,
            "Stop acknowledgement alone never publishes completion.");

        var firstOutcome = MakeOutcome("batch-a", "channel-a", "s1", "C1", DispatchExecutionResult.Stopped);
        var stopOnlyRequest = RunStateMachine.Advance(state,
            RunEvent.RequestCompletion(firstOutcome, "complete-stop-intent"));
        Check(ReferenceEquals(state, stopOnlyRequest.State) && !stopOnlyRequest.HasInstructions &&
            !stopOnlyRequest.Accepted, "Stop intent alone cannot request completion.");
        var stopObservedFact = MakeFact(state.ActiveBatch!.Find("s1")!.Attempt,
            DispatchFactKind.StopObserved, sequence: 4, result: DispatchExecutionResult.Stopped,
            failureStage: "stopped");
        var stopObserved = Apply(ref state, RunEvent.ReportFact(stopObservedFact, "fact-5"));
        Check(stopObserved.Accepted && !stopObserved.HasInstructions &&
            state.ActiveBatch!.Find("s1") is
            {
                Stage: RunSessionStage.AwaitingCompletion,
                Attempt.Settled: true,
                TerminalFact: not null,
            }, "Only a reported settled terminal fact makes a session completion-ready.");
        var mismatchedOutcome = MakeOutcome("batch-a", "channel-a", "s1", "C1", DispatchExecutionResult.Succeeded);
        var mismatch = RunStateMachine.Advance(state,
            RunEvent.RequestCompletion(mismatchedOutcome, "complete-mismatch"));
        Check(ReferenceEquals(state, mismatch.State) && !mismatch.HasInstructions && !mismatch.Accepted,
            "A completion outcome that disagrees with the terminal fact is rejected.");
        var requestFirst = Apply(ref state, RunEvent.RequestCompletion(firstOutcome, "complete-request-1"));
        Check(requestFirst.Directives.Single().Kind == RunDirectiveKind.RequestCompletionGate &&
            state.ActiveBatch!.Find("s1") is { Stage: RunSessionStage.CompletionRequested, AcceptedOutcome: null },
            "Completion first requests the host gate and does not publish.");
        var firstGate = Apply(ref state, RunEvent.CompletionGateAccepted("batch-a", "s1", "complete-gate-1"));
        Check(firstGate.Directives.Any(item => item.Kind == RunDirectiveKind.PublishSessionCompletion) &&
            firstGate.Directives.All(item => item.Kind != RunDirectiveKind.PublishBatchCompletion) &&
            state.DisplayHistory.Count == 1 && state.Dedupe.PublishedCompletionIds.Count == 1,
            "An accepted session gate publishes that session exactly once.");
        var firstGateReplay = RunStateMachine.Advance(state,
            RunEvent.CompletionGateAccepted("batch-a", "s1", "complete-gate-2"));
        Check(ReferenceEquals(state, firstGateReplay.State) && !firstGateReplay.HasInstructions &&
            firstGateReplay.IgnoreReason == RunIgnoreReason.DuplicateAction &&
            state.DisplayHistory.Count == 1 && state.Dedupe.PublishedCompletionIds.Count == 1,
            "Replaying an accepted session gate cannot publish again.");
        var missingBatchGate = RunStateMachine.Advance(state,
            new RunEvent(RunEventKind.CompletionGateAccepted, eventId: "gate-missing-batch", sessionId: "s1"));
        Check(ReferenceEquals(state, missingBatchGate.State) && !missingBatchGate.HasInstructions &&
            missingBatchGate.IgnoreReason == RunIgnoreReason.StaleBatch,
            "A completion gate without its batch identity is ignored.");

        var secondOutcome = MakeOutcome("batch-a", "channel-a", "s2", "C2", DispatchExecutionResult.Succeeded);
        var secondTerminalFact = MakeFact(state.ActiveBatch!.Find("s2")!.Attempt,
            DispatchFactKind.Completed, sequence: 1, result: DispatchExecutionResult.Succeeded);
        var secondFact = Apply(ref state, RunEvent.ReportFact(secondTerminalFact, "fact-s2-terminal"));
        Check(secondFact.Accepted && state.ActiveBatch!.Find("s2") is
            { Stage: RunSessionStage.AwaitingCompletion, Attempt.Settled: true },
            "The second session records its own settled terminal fact.");
        var requestSecond = Apply(ref state, RunEvent.RequestCompletion(secondOutcome, "complete-request-2"));
        Check(requestSecond.Directives.Single().Kind == RunDirectiveKind.RequestCompletionGate,
            "The last session requests its completion gate.");
        var secondGate = Apply(ref state, RunEvent.CompletionGateAccepted("batch-a", "s2", "complete-gate-3"));
        Check(secondGate.Directives.Select(item => item.Kind).SequenceEqual(
                [RunDirectiveKind.PublishSessionCompletion, RunDirectiveKind.RequestFinalizationGate]) &&
            state.ActiveBatch!.Stage == RunBatchStage.Finishing &&
            state.Dedupe.PublishedBatchIds.Count == 0,
            "The last accepted session requests the whole-run gate without publishing the run.");
        var finalization = Apply(ref state, RunEvent.FinalizationGateAccepted("batch-a", "final-gate-1"));
        Check(finalization.Directives.Single().Kind == RunDirectiveKind.PublishBatchCompletion &&
            state.ActiveBatch is { Stage: RunBatchStage.Releasing, Finalized: true } &&
            state.Dedupe.PublishedBatchIds.Count == 1 &&
            state.DisplayHistory.Count(item => item.Kind == RunHistoryKind.BatchPublished) == 1,
            "The accepted whole-run gate publishes the batch exactly once.");
        var finalizationReplay = RunStateMachine.Advance(state,
            RunEvent.FinalizationGateAccepted("batch-a", "final-gate-2"));
        Check(ReferenceEquals(state, finalizationReplay.State) && !finalizationReplay.HasInstructions &&
            finalizationReplay.IgnoreReason == RunIgnoreReason.DuplicateAction &&
            state.DisplayHistory.Count(item => item.Kind == RunHistoryKind.BatchPublished) == 1,
            "Replaying the whole-run gate cannot publish again.");
        var release = Apply(ref state, RunEvent.ReleaseRequested("batch-a", eventId: "release-1"));
        Check(release.Directives.Single().Kind == RunDirectiveKind.ReleaseBatch &&
            state.ActiveBatch is { ReleaseIssued: true },
            "Release is requested once after publication.");
        var releaseReplay = RunStateMachine.Advance(state,
            RunEvent.ReleaseRequested("batch-a", eventId: "release-2"));
        Check(ReferenceEquals(state, releaseReplay.State) && !releaseReplay.HasInstructions &&
            releaseReplay.IgnoreReason == RunIgnoreReason.DuplicateAction,
            "Repeated release request is idempotent.");
        var released = Apply(ref state, RunEvent.ReleaseAcknowledged("batch-a", "release-ack"));
        Check(released.Accepted && !released.HasInstructions &&
            state.ActiveBatch is { Id: "batch-a", Stage: RunBatchStage.Released } &&
            state.Dedupe.ReleasedBatchIds.Contains("batch-a") &&
            state.DisplayHistory.Count(item => item.Kind == RunHistoryKind.BatchReleased) == 1,
            "Release acknowledgement reaches Released and retains the matching batch identity.");

        var lateFact = RunStateMachine.Advance(state, RunEvent.ReportFact(writeStarted, "fact-late"));
        Check(ReferenceEquals(state, lateFact.State) && !lateFact.HasInstructions,
            "Late facts after release produce no directive.");
        var reused = RunStateMachine.Advance(state, RunEvent.Start(plan, "start-reused"));
        Check(ReferenceEquals(state, reused.State) && !reused.HasInstructions &&
            reused.IgnoreReason == RunIgnoreReason.DuplicateBatch,
            "A released batch ID cannot be started again.");
        var nextPlan = new RunPlanSnapshot("batch-next", "checks",
            [new RunCommandRequest("batch-next", "channel-next", "s1", "N1", true, 1)]);
        var nextStarted = RunStateMachine.Advance(state, RunEvent.Start(nextPlan, "start-next"));
        Check(nextStarted.Accepted && nextStarted.State.ActiveBatch is { Id: "batch-next" },
            "A new batch is accepted after the previous batch reached Released.");
        var nextState = nextStarted.State;
        var lateCompletionAccept = RunStateMachine.Advance(nextState,
            RunEvent.CompletionGateAccepted("batch-a", "s1", "late-completion-accept"));
        var lateCompletionReject = RunStateMachine.Advance(nextState,
            RunEvent.CompletionGateRejected("batch-a", "s1", "late-completion-reject"));
        var lateFinalAccept = RunStateMachine.Advance(nextState,
            RunEvent.FinalizationGateAccepted("batch-a", "late-final-accept"));
        var lateFinalReject = RunStateMachine.Advance(nextState,
            RunEvent.FinalizationGateRejected("batch-a", "late-final-reject"));
        var lateReleaseRequest = RunStateMachine.Advance(nextState,
            RunEvent.ReleaseRequested("batch-a", eventId: "late-release-request"));
        var lateReleaseAck = RunStateMachine.Advance(nextState,
            RunEvent.ReleaseAcknowledged("batch-a", "late-release-ack"));
        Check(new[] { lateCompletionAccept, lateCompletionReject, lateFinalAccept, lateFinalReject,
                lateReleaseRequest, lateReleaseAck }.All(item =>
                ReferenceEquals(nextState, item.State) && !item.HasInstructions && !item.Accepted &&
                item.IgnoreReason == RunIgnoreReason.StaleBatch) &&
            nextState.ActiveBatch is { Id: "batch-next", Stage: RunBatchStage.Preparing },
            "Late gates and releases from batch A produce no directives in batch B.");

        var manyCommands = Enumerable.Range(0, RunStateMachine.RetainedHistory + 1)
            .Select(index => new RunCommandRequest("batch-many", "channel-m",
                $"m{index}", $"M{index}", true, 1)).ToArray();
        var many = RunStateMachine.Advance(empty, RunEvent.Start(
            new RunPlanSnapshot("batch-many", "checks", manyCommands))).State;
        for (var index = 0; index < manyCommands.Length; index++)
        {
            var command = manyCommands[index];
            many = RunStateMachine.Advance(many,
                RunEvent.SessionPrepared("batch-many", command.SessionId)).State;
            var terminal = MakeFact(many.ActiveBatch!.Find(command.SessionId)!.Attempt,
                DispatchFactKind.Completed, sequence: 1, result: DispatchExecutionResult.Succeeded);
            many = RunStateMachine.Advance(many, RunEvent.ReportFact(terminal)).State;
            many = RunStateMachine.Advance(many, RunEvent.RequestCompletion(
                MakeOutcome("batch-many", "channel-m", command.SessionId, command.CommandId!, DispatchExecutionResult.Succeeded))).State;
            many = RunStateMachine.Advance(many,
                RunEvent.CompletionGateAccepted("batch-many", command.SessionId)).State;
        }
        Check(many.DisplayHistory.Count == RunStateMachine.RetainedHistory &&
            many.Dedupe.PublishedCompletionIds.Count == manyCommands.Length &&
            many.ActiveBatch!.FinalizationGateRequested,
            "Display history is bounded independently from retained dedupe IDs.");
        var evictedReplay = RunStateMachine.Advance(many,
            RunEvent.CompletionGateAccepted("batch-many", "m0", "evicted-replay"));
        Check(ReferenceEquals(many, evictedReplay.State) && !evictedReplay.HasInstructions &&
            evictedReplay.IgnoreReason == RunIgnoreReason.DuplicateAction &&
            many.DisplayHistory.Count == RunStateMachine.RetainedHistory &&
            many.Dedupe.PublishedCompletionIds.Count == manyCommands.Length,
            "An evicted display entry cannot allow a duplicate publication.");

        var rejectedPlan = new RunPlanSnapshot("batch-reject", "checks",
            [new RunCommandRequest("batch-reject", "channel-r", "r1", "R1", true, 1)]);
        var rejected = RunStateMachine.Advance(empty, RunEvent.Start(rejectedPlan)).State;
        rejected = RunStateMachine.Advance(rejected,
            RunEvent.SessionPrepared("batch-reject", "r1")).State;
        var rejectedTerminal = MakeFact(rejected.ActiveBatch!.Find("r1")!.Attempt,
            DispatchFactKind.Completed, sequence: 1, result: DispatchExecutionResult.Succeeded);
        rejected = RunStateMachine.Advance(rejected,
            RunEvent.ReportFact(rejectedTerminal, "fact-reject-terminal")).State;
        rejected = RunStateMachine.Advance(rejected, RunEvent.RequestCompletion(
            MakeOutcome("batch-reject", "channel-r", "r1", "R1", DispatchExecutionResult.Succeeded))).State;
        var rejectedGate = Apply(ref rejected,
            RunEvent.CompletionGateRejected("batch-reject", "r1", "reject-1"));
        Check(rejectedGate.Accepted && !rejectedGate.HasInstructions &&
            rejected.ActiveBatch!.Find("r1") is
            {
                Stage: RunSessionStage.CompletionRejected,
                AcceptedOutcome: null,
                RejectedOutcome: not null,
            } &&
            rejected.DisplayHistory.Count == 0 && rejected.Dedupe.PublishedCompletionIds.Count == 0,
            "A rejected completion gate records rejection without publishing or fabricating a result.");
        var rejectedThenAccepted = RunStateMachine.Advance(rejected,
            RunEvent.CompletionGateAccepted("batch-reject", "r1", "reject-accept"));
        Check(ReferenceEquals(rejected, rejectedThenAccepted.State) && !rejectedThenAccepted.HasInstructions &&
            rejectedThenAccepted.IgnoreReason == RunIgnoreReason.CompletionNotRequested,
            "A rejected session cannot later be accepted by replay.");
        var rejectedFinalize = RunStateMachine.Advance(rejected,
            RunEvent.FinalizationGateAccepted("batch-reject", "reject-final-1"));
        Check(ReferenceEquals(rejected, rejectedFinalize.State) && !rejectedFinalize.HasInstructions &&
            rejectedFinalize.IgnoreReason == RunIgnoreReason.FinalizationNotReady,
            "A rejected session cannot request or publish the whole-run result.");
        var rejectedRelease = Apply(ref rejected,
            RunEvent.ReleaseRequested("batch-reject", "rejected", "reject-release"));
        Check(rejectedRelease.Directives.Single().Kind == RunDirectiveKind.ReleaseBatch &&
            rejected.ActiveBatch is { Stage: RunBatchStage.Releasing, Finalized: false, ReleaseIssued: true } &&
            rejected.DisplayHistory.All(item => item.Kind != RunHistoryKind.SessionPublished) &&
            rejected.Dedupe.PublishedBatchIds.Count == 0,
            "An explicitly released rejected completion abandons the batch without publishing.");
        var rejectReleased = Apply(ref rejected,
            RunEvent.ReleaseAcknowledged("batch-reject", "reject-ack"));
        Check(rejectReleased.Accepted && !rejectReleased.HasInstructions &&
            rejected.ActiveBatch is { Id: "batch-reject", Stage: RunBatchStage.Released } &&
            rejected.Dedupe.ReleasedBatchIds.Contains("batch-reject") &&
            rejected.DisplayHistory.Count(item => item.Kind == RunHistoryKind.BatchPublished) == 0,
            "Release acknowledgement reaches Released without publishing a rejected batch.");
        var afterRejectedPlan = new RunPlanSnapshot("batch-after-reject", "checks",
            [new RunCommandRequest("batch-after-reject", "channel-ar", "ar1", "AR1", true, 1)]);
        var afterRejected = RunStateMachine.Advance(rejected,
            RunEvent.Start(afterRejectedPlan, "start-after-reject"));
        Check(afterRejected.Accepted && afterRejected.State.ActiveBatch is { Id: "batch-after-reject" },
            "A new batch is accepted after releasing a rejected completion.");

        var finalRejectPlan = new RunPlanSnapshot("batch-final-reject", "checks",
            [new RunCommandRequest("batch-final-reject", "channel-f", "f1", "F1", true, 1)]);
        var finalReject = RunStateMachine.Advance(empty, RunEvent.Start(finalRejectPlan)).State;
        finalReject = RunStateMachine.Advance(finalReject,
            RunEvent.SessionPrepared("batch-final-reject", "f1")).State;
        var finalRejectTerminal = MakeFact(finalReject.ActiveBatch!.Find("f1")!.Attempt,
            DispatchFactKind.Completed, sequence: 1, result: DispatchExecutionResult.Succeeded);
        finalReject = RunStateMachine.Advance(finalReject,
            RunEvent.ReportFact(finalRejectTerminal, "fact-final-reject-terminal")).State;
        finalReject = RunStateMachine.Advance(finalReject, RunEvent.RequestCompletion(
            MakeOutcome("batch-final-reject", "channel-f", "f1", "F1", DispatchExecutionResult.Succeeded))).State;
        finalReject = RunStateMachine.Advance(finalReject,
            RunEvent.CompletionGateAccepted("batch-final-reject", "f1")).State;
        Check(finalReject.ActiveBatch is { Stage: RunBatchStage.Finishing, FinalizationGateRequested: true } &&
            finalReject.DisplayHistory.Count == 1 && finalReject.Dedupe.PublishedBatchIds.Count == 0,
            "Session publication precedes the whole-run decision.");
        var rejectedFinalization = Apply(ref finalReject,
            RunEvent.FinalizationGateRejected("batch-final-reject", "reject-final-2"));
        Check(rejectedFinalization.Accepted && !rejectedFinalization.HasInstructions &&
            finalReject.ActiveBatch is { FinalizationRejected: true, Finalized: false } &&
            finalReject.DisplayHistory.Count(item => item.Kind == RunHistoryKind.BatchPublished) == 0 &&
            finalReject.Dedupe.PublishedBatchIds.Count == 0,
            "A rejected whole-run gate must not publish the batch.");
        var rejectedFinalThenAccepted = RunStateMachine.Advance(finalReject,
            RunEvent.FinalizationGateAccepted("batch-final-reject", "reject-final-3"));
        Check(ReferenceEquals(finalReject, rejectedFinalThenAccepted.State) &&
            !rejectedFinalThenAccepted.HasInstructions &&
            rejectedFinalThenAccepted.IgnoreReason == RunIgnoreReason.GateAlreadyDecided,
            "A rejected whole-run gate cannot later be accepted by replay.");
        var finalRelease = Apply(ref finalReject,
            RunEvent.ReleaseRequested("batch-final-reject", eventId: "reject-release"));
        Check(finalRelease.Directives.Single().Kind == RunDirectiveKind.ReleaseBatch &&
            finalReject.ActiveBatch is
            {
                Stage: RunBatchStage.Releasing,
                FinalizationRejected: true,
                Finalized: false,
                ReleaseIssued: true,
            } &&
            finalReject.DisplayHistory.Count(item => item.Kind == RunHistoryKind.BatchPublished) == 0,
            "A rejected whole-run gate can be explicitly released without publishing.");
        var finalReleased = Apply(ref finalReject,
            RunEvent.ReleaseAcknowledged("batch-final-reject", "reject-release-ack"));
        Check(finalReleased.Accepted && !finalReleased.HasInstructions &&
            finalReject.ActiveBatch is { Stage: RunBatchStage.Released } &&
            finalReject.Dedupe.ReleasedBatchIds.Contains("batch-final-reject") &&
            finalReject.DisplayHistory.Count(item => item.Kind == RunHistoryKind.BatchPublished) == 0,
            "Release acknowledgement completes the rejected whole-run path without publication.");
        var afterFinalRejectPlan = new RunPlanSnapshot("batch-after-final-reject", "checks",
            [new RunCommandRequest("batch-after-final-reject", "channel-af", "af1", "AF1", true, 1)]);
        var afterFinalReject = RunStateMachine.Advance(finalReject,
            RunEvent.Start(afterFinalRejectPlan, "start-after-final-reject"));
        Check(afterFinalReject.Accepted &&
            afterFinalReject.State.ActiveBatch is { Id: "batch-after-final-reject" },
            "A new batch is accepted after releasing a rejected whole-run gate.");

        var abandonPlan = new RunPlanSnapshot("batch-abandon", "checks",
            [new RunCommandRequest("batch-abandon", "channel-ab", "ab1", "AB1", true, 1)]);
        var abandonState = RunStateMachine.Advance(empty, RunEvent.Start(abandonPlan, "start-abandon")).State;
        var abandonRelease = Apply(ref abandonState,
            RunEvent.ReleaseRequested("batch-abandon", "abandon", "abandon-release"));
        Check(abandonRelease.Directives.Single().Kind == RunDirectiveKind.ReleaseBatch &&
            abandonState.ActiveBatch is
            {
                Stage: RunBatchStage.Releasing,
                Finalized: false,
                ReleaseIssued: true,
            } &&
            abandonState.DisplayHistory.Count == 0 && abandonState.Dedupe.PublishedBatchIds.Count == 0,
            "An explicit abandon releases an unfinished batch without publishing.");
        var abandonAck = Apply(ref abandonState,
            RunEvent.ReleaseAcknowledged("batch-abandon", "abandon-ack"));
        Check(abandonAck.Accepted && !abandonAck.HasInstructions &&
            abandonState.ActiveBatch is { Id: "batch-abandon", Stage: RunBatchStage.Released } &&
            abandonState.Dedupe.ReleasedBatchIds.Contains("batch-abandon") &&
            abandonState.DisplayHistory.All(item => item.Kind == RunHistoryKind.BatchReleased),
            "An abandoned batch reaches Released without fabricating a result.");
        var afterAbandonPlan = new RunPlanSnapshot("batch-after-abandon", "checks",
            [new RunCommandRequest("batch-after-abandon", "channel-aa", "aa1", "AA1", true, 1)]);
        var afterAbandon = RunStateMachine.Advance(abandonState,
            RunEvent.Start(afterAbandonPlan, "start-after-abandon"));
        Check(afterAbandon.Accepted && afterAbandon.State.ActiveBatch is { Id: "batch-after-abandon" },
            "A new batch is accepted after an explicit abandon.");

        var localPlan = new RunPlanSnapshot("batch-local", "checks",
            [new RunCommandRequest("batch-local", "channel-local", "l1", null, false, 1)]);
        var localState = RunStateMachine.Advance(empty, RunEvent.Start(localPlan)).State;
        var localPrepared = Apply(ref localState,
            RunEvent.SessionPrepared("batch-local", "l1", "local-prepare"));
        Check(localPrepared.Directives.Single().Kind == RunDirectiveKind.WriteCommand &&
            localState.ActiveBatch!.Find("l1") is { WriteIssued: true, Command.CommandId: null },
            "A local session without a command still prepares and issues its write.");
        var localNoFact = RunStateMachine.Advance(localState,
            RunEvent.RequestCompletion(
                MakeOutcome("batch-local", "channel-local", "l1", null, DispatchExecutionResult.Succeeded),
                "local-no-fact"));
        Check(ReferenceEquals(localState, localNoFact.State) && !localNoFact.HasInstructions &&
            !localNoFact.Accepted,
            "A local no-command completion cannot rely on a caller-claimed settled outcome.");
        var localFact = MakeFact(localState.ActiveBatch!.Find("l1")!.Attempt,
            DispatchFactKind.PreparationFailed, sequence: 1, result: DispatchExecutionResult.Failed,
            failureStage: "local-prepare");
        var localReported = Apply(ref localState, RunEvent.ReportFact(localFact, "local-fact"));
        Check(localReported.Accepted &&
            localState.ActiveBatch!.Find("l1") is
            {
                Attempt.Settled: true,
                TerminalFact: not null,
                Stage: RunSessionStage.AwaitingCompletion,
            },
            "A local no-command terminal still requires a real settled fact.");
        var localRequest = Apply(ref localState,
            RunEvent.RequestCompletion(
                MakeOutcome("batch-local", "channel-local", "l1", null, DispatchExecutionResult.Failed),
                "local-request"));
        Check(localRequest.Directives.Single().Kind == RunDirectiveKind.RequestCompletionGate,
            "A matching local terminal fact permits the completion gate request.");

        var unboundFailurePlan = new RunPlanSnapshot("batch-unbound-failure", "checks",
            [new RunCommandRequest("batch-unbound-failure", "channel-uf", "uf1", null, true, 1)]);
        var unboundFailure = RunStateMachine.Advance(empty,
            RunEvent.Start(unboundFailurePlan, "start-unbound-failure")).State;
        unboundFailure = RunStateMachine.Advance(unboundFailure,
            RunEvent.SessionPrepared("batch-unbound-failure", "uf1", "prepare-unbound-failure")).State;
        var unboundFailureOutcome = MakeOutcome("batch-unbound-failure", "channel-uf", "uf1", null,
            DispatchExecutionResult.Failed);
        var unboundClaim = RunStateMachine.Advance(unboundFailure,
            RunEvent.RequestCompletion(unboundFailureOutcome, "uf-claim"));
        Check(ReferenceEquals(unboundFailure, unboundClaim.State) && !unboundClaim.Accepted &&
            !unboundClaim.HasInstructions && unboundFailure.ActiveBatch!.Find("uf1") is
            { Command.CommandId: null, WriteIssued: false },
            "An unbound remote session cannot complete from a caller-claimed settled outcome.");

        var unboundStopPlan = new RunPlanSnapshot("batch-unbound-stop", "checks",
            [new RunCommandRequest("batch-unbound-stop", "channel-us", "us1", null, true, 1)]);
        var unboundStop = RunStateMachine.Advance(empty,
            RunEvent.Start(unboundStopPlan, "start-unbound-stop")).State;
        unboundStop = RunStateMachine.Advance(unboundStop,
            RunEvent.SessionPrepared("batch-unbound-stop", "us1", "prepare-unbound-stop")).State;
        unboundStop = RunStateMachine.Advance(unboundStop,
            RunEvent.Stop("batch-unbound-stop", "us1", "user-request", "stop-unbound-stop")).State;
        var unboundStopClaim = RunStateMachine.Advance(unboundStop,
            RunEvent.RequestCompletion(
                MakeOutcome("batch-unbound-stop", "channel-us", "us1", null, DispatchExecutionResult.Stopped),
                "complete-unbound-stop"));
        Check(ReferenceEquals(unboundStop, unboundStopClaim.State) && !unboundStopClaim.Accepted &&
            !unboundStopClaim.HasInstructions,
            "Stop intent alone cannot complete an unbound session without a settled fact.");

        var unboundPrepFact = MakeFact(unboundFailure.ActiveBatch!.Find("uf1")!.Attempt,
            DispatchFactKind.PreparationFailed, sequence: 1, result: DispatchExecutionResult.Failed,
            failureStage: "remote-preparation");
        unboundFailure = Apply(ref unboundFailure,
            RunEvent.ReportFact(unboundPrepFact, "uf-fact")).State;
        Check(unboundFailure.ActiveBatch!.Find("uf1") is
            {
                Stage: RunSessionStage.AwaitingCompletion,
                Prepared: true,
                WriteIssued: false,
                Command.CommandId: null,
                TerminalFact.Kind: DispatchFactKind.PreparationFailed,
            },
            "A genuine settled preparation failure terminalizes an unbound remote session without a command.");
        var fabricatedCommandOutcome = MakeOutcome("batch-unbound-failure", "channel-uf", "uf1", "C-FAKE",
            DispatchExecutionResult.Failed);
        var fabricatedCommand = RunStateMachine.Advance(unboundFailure,
            RunEvent.RequestCompletion(fabricatedCommandOutcome, "uf-fake-command"));
        Check(ReferenceEquals(unboundFailure, fabricatedCommand.State) && !fabricatedCommand.Accepted &&
            !fabricatedCommand.HasInstructions &&
            fabricatedCommand.IgnoreReason == RunIgnoreReason.StaleCommand,
            "An unbound preparation failure cannot be completed with a fabricated remote command ID.");

        var unboundRequest = Apply(ref unboundFailure,
            RunEvent.RequestCompletion(unboundFailureOutcome, "uf-request"));
        var unboundRequestDirective = unboundRequest.Directives.Single();
        Check(unboundRequestDirective.Kind == RunDirectiveKind.RequestCompletionGate &&
            unboundRequestDirective.CommandId is null &&
            unboundRequestDirective.Outcome is { CommandId: null, Settled: true } &&
            unboundFailure.ActiveBatch!.Find("uf1") is
            { Stage: RunSessionStage.CompletionRequested, CompletionGateRequested: true },
            "A settled pre-write preparation failure requests its completion gate without a command ID.");
        var unboundGate = Apply(ref unboundFailure,
            RunEvent.CompletionGateAccepted("batch-unbound-failure", "uf1", "uf-gate"));
        Check(unboundGate.Directives.Select(item => item.Kind).SequenceEqual(
                [RunDirectiveKind.PublishSessionCompletion, RunDirectiveKind.RequestFinalizationGate]) &&
            unboundFailure.ActiveBatch!.Stage == RunBatchStage.Finishing &&
            unboundFailure.DisplayHistory.Single() is
            { Kind: RunHistoryKind.SessionPublished, CommandId: null } &&
            unboundFailure.Dedupe.PublishedBatchIds.Count == 0,
            "An unbound pre-write preparation failure publishes its session and requests whole-run finalization.");
        var unboundFinal = Apply(ref unboundFailure,
            RunEvent.FinalizationGateAccepted("batch-unbound-failure", "uf-final"));
        Check(unboundFinal.Directives.Single().Kind == RunDirectiveKind.PublishBatchCompletion &&
            unboundFailure.ActiveBatch is { Stage: RunBatchStage.Releasing, Finalized: true } &&
            unboundFailure.Dedupe.PublishedBatchIds.Count == 1,
            "The unbound preparation failure path reaches the whole-run publication gate.");

        var callerSessions = new List<RunSessionState>(started.State.ActiveBatch!.Sessions);
        var copiedBatch = new RunBatchState(plan, RunBatchStage.Preparing, callerSessions);
        callerSessions.Clear();
        Check(copiedBatch.Sessions.Count == 2,
            "RunBatchState must copy caller sessions instead of retaining the caller collection.");
        var callerCommands = new List<RunCommandRequest>(plan.Commands);
        var copiedPlan = new RunPlanSnapshot(plan.BatchId, plan.Source, callerCommands);
        callerCommands.Clear();
        Check(copiedPlan.Commands.Count == 2,
            "RunPlanSnapshot must not retain a mutable caller command collection.");
        var callerHistory = new List<RunHistoryEntry>
        {
            new(RunHistoryKind.SessionPublished, "batch-a", "checks", "s1"),
        };
        var copiedHistory = new RunMachineState(displayHistory: callerHistory);
        callerHistory.Clear();
        Check(copiedHistory.DisplayHistory.Count == 1,
            "RunMachineState must copy caller display history.");
        var callerEventIds = new[] { "event-a", "event-b" };
        var copiedDedupe = new RunDedupeState(eventIds: callerEventIds);
        callerEventIds[0] = "tampered";
        Check(copiedDedupe.ContainsEvent("event-a") && !copiedDedupe.ContainsEvent("tampered"),
            "RunDedupeState must not retain the caller event array.");
        var collectionProperties = new[]
        {
            typeof(RunBatchState).GetProperty(nameof(RunBatchState.Sessions))!,
            typeof(RunPlanSnapshot).GetProperty(nameof(RunPlanSnapshot.Commands))!,
            typeof(RunMachineState).GetProperty(nameof(RunMachineState.DisplayHistory))!,
            typeof(RunDedupeState).GetProperty(nameof(RunDedupeState.EventIds))!,
            typeof(RunDedupeState).GetProperty(nameof(RunDedupeState.BatchIds))!,
            typeof(RunDedupeState).GetProperty(nameof(RunDedupeState.FactKeys))!,
            typeof(RunDedupeState).GetProperty(nameof(RunDedupeState.PublishedCompletionIds))!,
            typeof(RunDedupeState).GetProperty(nameof(RunDedupeState.PublishedBatchIds))!,
            typeof(RunDedupeState).GetProperty(nameof(RunDedupeState.ReleasedBatchIds))!,
        };
        Check(collectionProperties.All(property =>
                property.SetMethod is null || !property.SetMethod.IsPublic),
            "Exposed state collections must not have public init or set accessors.");
        var stateTypes = new[]
        {
            typeof(RunSessionState),
            typeof(RunBatchState),
            typeof(RunMachineState),
            typeof(RunDedupeState),
            typeof(RunPlanSnapshot),
            typeof(RunHistoryEntry),
        };
        Check(stateTypes.SelectMany(type => type.GetProperties()).All(property =>
                property.SetMethod is null || !property.SetMethod.IsPublic),
            "State snapshots must not expose public init or set accessors.");
        Check(!(copiedBatch.Sessions is IList<RunSessionState> sessionsList && !sessionsList.IsReadOnly) &&
            !(copiedPlan.Commands is IList<RunCommandRequest> commandsList && !commandsList.IsReadOnly) &&
            !(copiedHistory.DisplayHistory is IList<RunHistoryEntry> historyList && !historyList.IsReadOnly) &&
            !(copiedDedupe.EventIds is IList<string> idsList && !idsList.IsReadOnly),
            "Exposed state collections must be read-only views.");
    }

    private sealed class Gateway : IRdpChannelGateway
    {
        internal readonly List<string> Writes = [];
        internal readonly List<string> Stops = [];
        internal readonly List<string> Releases = [];
        public string LastError => string.Empty;
        public string CommandPath => string.Empty;
        public bool WriteCommand(RdpCommand command) { Writes.Add(command.Id); return true; }
        public bool WriteStop(string commandId, bool emergency) { Stops.Add(commandId); return true; }
        public void EndLogAnalysis(string commandId) => Releases.Add(commandId);
        public void EnsureDirectory() => throw new InvalidOperationException("Unexpected setup");
        public void ResetStatus(string commandId) => throw new InvalidOperationException("Unexpected reset");
        public RdpStatus? TryReadStatus() => throw new InvalidOperationException("Unexpected poll");
        public bool TryReadLiveLogs(string commandId, ref long byteOffset, out List<RdpLiveLog> logs) =>
            throw new InvalidOperationException("Unexpected logs");
    }

    private static RdpChannelSession Session(string? channel, Gateway? gateway = null)
    {
        var session = new RdpChannelSession(channel is null ? null : new RdpChannel { Id = channel }, gateway ?? new Gateway());
        session.BeginLocal(2);
        return session;
    }

    private static RunSessionSnapshot Slot(RunCoordinatorObserver observer, RunBatch batch, RdpChannelSession session) =>
        observer.Coordinator.GetSession(batch.Id, session.InstanceId) ?? throw new InvalidOperationException("Missing session");

    private static DispatchDecision Observe(RunBatch batch, RunCoordinatorObserver? observer, RdpChannelSession session,
        DispatchFactKind kind, string command, long sequence = 0, DispatchExecutionResult result = DispatchExecutionResult.Unknown,
        bool uncertain = false, DispatchAttemptIdentity? identity = null)
    {
        var previous = batch.ObservedAttempt(session);
        var before = observer?.Coordinator.GetSession(batch.Id, session.InstanceId);
        var input = new DispatchAttemptFact(kind, identity ?? new DispatchAttemptIdentity(batch.Id, session.ChannelId,
            session.InstanceId, command), sequence, result, uncertain);
        var decision = batch.Observe(session, input);
        observer?.Observe(session.InstanceId, previous, input, decision);
        if (observer is null) return decision;
        var after = observer.Coordinator.GetSession(batch.Id, session.InstanceId);
        if (decision.Ignored)
            Check(ReferenceEquals(before, after), $"Ignored {kind} must not change the snapshot.");
        else
            Check(before is not null && after is not null && after.FactCount == before.FactCount + 1 &&
                ReferenceEquals(after.LastFact?.State, decision.State) && after.LastFact?.Input == input &&
                after.Command.CommandId == (decision.State.Identity.HasCommand ? decision.State.Identity.CommandId : null),
                $"Accepted {kind} must record the exact host evidence once.");
        return decision;
    }

    private static void Settle(RunBatch batch, RunCoordinatorObserver observer, RdpChannelSession session, RunPartResult result)
    {
        var count = batch.Results.Count;
        Check(batch.TryComplete(session, result) && !batch.TryComplete(session, Failed), "Host completes once.");
        observer.Complete(batch, session, result);
        var snapshot = Slot(observer, batch, session);
        observer.Complete(batch, session, Failed);
        var expected = result.Stopped ? DispatchExecutionResult.Stopped :
            result.Abnormal ? DispatchExecutionResult.Failed : DispatchExecutionResult.Succeeded;
        Check(ReferenceEquals(snapshot, Slot(observer, batch, session)) && snapshot.Outcome?.Result == expected &&
            snapshot.Outcome.CommandId == snapshot.Command.CommandId && batch.Results.Count == count + 1 &&
            observer.Coordinator.CompletionCount(batch.Id) == batch.Results.Count && observer.FailureCount == 0,
            "Host and observer preserve the same first completion even after the live command is cleared.");
    }

    private static void CheckPlanAndCancellation()
    {
        var coordinator = new RunCoordinator();
        var one = new RunCommandRequest("batch", "channel", "one", "C1", true, 2);
        var two = new RunCommandRequest("batch", "channel", "two", "C2", true, 3);
        var original = new[] { one };
        var plan = new RunPlanSnapshot("batch", "scope", original);
        original[0] = two;
        Check(plan.Commands.Single() == one, "Plan takes a read-only copy.");
        Reject<ArgumentException>(() => new RunPlanSnapshot("batch", "scope", []));
        Reject<ArgumentException>(() => new RunPlanSnapshot("batch", "scope", [one, null!]));
        Reject<ArgumentException>(() => new RunPlanSnapshot("batch", "scope", [one, one]));
        Reject<ArgumentException>(() => new RunPlanSnapshot("other", "scope", [one]));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Reject<OperationCanceledException>(() => coordinator.Start(plan, "scope", cancelled.Token));
        Check(coordinator.GetSnapshot("batch") is null, "Cancelled startup cannot create a batch.");
        var initial = new RunCoordinator();
        var pair = new RunPlanSnapshot("batch", "original", [two, one]);
        var admitted = initial.Start(pair, "effective", default);
        Check(admitted.Source == "effective" && admitted.Commands.SequenceEqual(pair.Commands) &&
            initial.GetSession("batch", "two")?.Command == two && initial.GetSession("batch", "one")?.Command == one,
            "Core first-plan directives register every host slot in order and retain the effective source.");
        var first = coordinator.Start(plan, "scope", default);
        var append = new RunPlanSnapshot("batch", "append", [two]);
        Reject<OperationCanceledException>(() => coordinator.Start(append, "append", cancelled.Token));
        Check(ReferenceEquals(first, coordinator.GetSnapshot("batch")), "A cancelled append cannot change the plan.");
        var conflict = new RunCommandRequest("batch", "channel", "one", "C2", true, 99);
        var again = coordinator.Start(new RunPlanSnapshot("batch", "retry", [conflict]), "retry", default);
        Check(ReferenceEquals(first, again) && first.Commands.Single() == one &&
            coordinator.GetSession("batch", "one")?.Command == one, "C1 to C2 re-registration must keep C1 everywhere.");
        var outcome = new RunOutcome("batch", "channel", "one", DispatchExecutionResult.Succeeded, commandId: "C1");
        Check(!coordinator.Complete("one", new("batch", "channel", "one", DispatchExecutionResult.Failed, commandId: "C2")) &&
            !coordinator.Complete("one", new("batch", "channel", "one", DispatchExecutionResult.Succeeded)) &&
            !coordinator.Complete("one", new("batch", "channel", "one", DispatchExecutionResult.Failed, false, commandId: "C1")) &&
            !coordinator.Complete("one", new("batch", "wrong", "one", DispatchExecutionResult.Failed, commandId: "C1")) &&
            !coordinator.Complete("two", outcome) && coordinator.CompletionCount("batch") == 0 &&
            coordinator.Complete("one", outcome) && !coordinator.Complete("one", outcome), "Only one matching outcome is accepted.");
        var after = coordinator.Start(new RunPlanSnapshot("batch", "retry", [conflict, two]), "retry", default);
        Check(after.Commands.Count == 2 && after.Commands.Contains(one) && after.Commands.Contains(two) &&
            coordinator.GetSession("batch", "one")?.Outcome == outcome && coordinator.CompletionCount("batch") == 1 &&
            first.Commands.Count == 1 && after.Source == first.Source, "Append keeps the original result and earlier snapshots.");

        var replay = new RunCoordinator();
        var replayIdentity = new DispatchAttemptIdentity("replay", "channel", "retired", "C9");
        var replayCommand = new RunCommandRequest("replay", "channel", "retired", "C9", true, 1);
        replay.Start(new RunPlanSnapshot("replay", "scope", [replayCommand]), "scope", default);
        var initialAttempt = DispatchAttemptState.Initial(replayIdentity);
        var replayInput = new DispatchAttemptFact(DispatchFactKind.Progress, replayIdentity, 1);
        var replayDecision = DispatchAttempt.Decide(initialAttempt, replayInput);
        var replayFact = new RunFact(initialAttempt, replayInput, replayDecision);
        Check(!replayDecision.Ignored && replay.SubmitFact("retired", replayFact),
            "The initial fact is accepted once.");
        var retiredOutcome = new RunOutcome("replay", "channel", "retired", DispatchExecutionResult.Succeeded, commandId: "C9");
        Check(replay.Complete("retired", retiredOutcome), "The initial result is recorded once.");
        var completions = 1;
        for (var i = 0; i < RunCoordinator.RetainedCompletions; i++)
        {
            var id = $"local-{i}";
            var command = new RunCommandRequest("replay", "", id, null, false, 1);
            replay.Start(new RunPlanSnapshot("replay", "append", [command]), "append", default);
            Check(replay.Complete(id, new RunOutcome("replay", "", id, DispatchExecutionResult.Succeeded)),
                "Each distinct local instance settles once.");
            completions++;
        }
        Check(replay.GetSession("replay", "retired") is null && replay.CompletionCount("replay") == completions,
            "Retention bounds completion details without losing the completion total.");
        var replayAgain = replay.Start(new RunPlanSnapshot("replay", "replay", [replayCommand]), "replay", default);
        Check(replayAgain.Commands.Count == RunCoordinator.RetainedCompletions &&
            !replay.SubmitFact("retired", replayFact) && !replay.Complete("retired", retiredOutcome) &&
            replay.CompletionCount("replay") == completions,
            "Replaying an evicted instance cannot add a second settlement.");
    }

    private static void CheckFirstLocalRegistration()
    {
        var observer = new RunCoordinatorObserver();
        var batch = new RunBatch((_, _) => { });
        var local = Session(null);
        Check(observer.Register(batch, local, "local-first") && observer.FailureCount == 0 &&
            Slot(observer, batch, local).Command is { IsRemote: false, ChannelId: "" },
            "A local first slot has no remote channel and must not be lost in the observer.");
        Settle(batch, observer, local, Local);
        Check(batch.TryFinalize() && !batch.TryFinalize(), "The host settles a local first batch once.");
    }

    private static void CheckLaunchAdmissions()
    {
        var batch = new RunBatch((_, _) => { });
        var observer = new RunCoordinatorObserver();
        var remote = Session("gate-a");
        var other = Session("gate-b");
        var local = Session(null);
        Check(observer.Register(batch, remote, "gate") && observer.Register(batch, other, "gate") &&
            observer.Register(batch, local, "gate"), "Each real instance has one independent launch slot.");
        Check(batch.TakeWriteDirective(remote, "C1") is null && !batch.TryReserveLaunch(remote, null) &&
            batch.TryReserveLaunch(remote, "C1") && !batch.TryReserveLaunch(remote, "C2") &&
            batch.TakeWriteDirective(remote, "C2") is null,
            "An unreserved, unbound, duplicate or changed remote command gets no directive.");
        var write = batch.TakeWriteDirective(remote, "C1");
        Check(write is { Kind: RunDirectiveKind.WriteCommand, CommandId: "C1" } &&
            write.BatchId == batch.Id && write.SessionId == remote.InstanceId &&
            write.ChannelId == remote.ChannelId && batch.TakeWriteDirective(remote, "C1") is null,
            "The real remote write directive is consumed exactly once, including after a failed transport.");
        var transportWrites = 0;
        Check(!remote.TryWriteCommand("C1", _ => { transportWrites++; return true; }, () => false) &&
            transportWrites == 0, "The final ownership predicate inside the real gateway lock fences a stale executor.");
        Check(batch.TryReserveLaunch(other, "C2"), "The second channel remains independent.");
        other.StopBeforeCommand = true;
        Check(batch.TakeWriteDirective(other, "C2") is null, "A stop before command never grants a send.");
        Check(batch.TryReserveLaunch(local, null) &&
            batch.TakeWriteDirective(local, null) is { Kind: RunDirectiveKind.WriteCommand, CommandId: null } &&
            batch.TakeWriteDirective(local, null) is null,
            "A local first launch also consumes exactly one instruction without a remote command number.");
        batch.RequestAbort();
        Check(batch.AbortRequested && !batch.StoppedOrError && !batch.TryFinalize(),
            "Stop intent alone is not a terminal result or finalization.");
        Check(batch.TryComplete(other, Failed) && batch.TakeWriteDirective(other, "C2") is null &&
            !batch.TryReserveLaunch(other, "C3") && batch.StoppedOrError,
            "The real host settlement removes the launch slot and owns the failure aggregate.");
        var end = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        batch.MarkEnded(end);
        Check(batch.EndedAt is null, "An unsettled host batch cannot publish its end time.");
        Check(batch.TryComplete(remote, Success) && batch.TryComplete(local, Local) && batch.TryFinalize(),
            "Independent real results close the host batch once.");
        batch.MarkEnded(end);
        batch.MarkEnded(end.AddHours(1));
        Check(batch.EndedAt == end && !batch.TryFinalize() &&
            !new RunBatch().AbortRequested, "Finalization and end time are single-use, without leaking old stop intent.");

        var host = new RunBatch((_, _) => { });
        var localStop = Session(null);
        var stopCalls = new List<string>();
        Check(host.Register(localStop) &&
            host.RequestScopeStop(localStop, false, () => stopCalls.Add("observe"), () => stopCalls.Add("stop"),
                () => stopCalls.Add("reject")) && localStop.StopBeforeCommand && host.PendingCount == 1 &&
            stopCalls.SequenceEqual(new[] { "observe", "stop" }),
            "Actual local stop callback runs once without synthetic settlement.");
        Check(!host.RequestScopeStop(localStop, false, () => { }, () => stopCalls.Add("duplicate"), () => { }),
            "Duplicate local request cannot stop again.");
        var retirement = new List<string>();
        Check(host.TryCompleteAndRetire(localStop, Local,
                () => retirement.Add("calendar"), () => retirement.Add("observe"),
                () => retirement.Add("stall"), () => retirement.Add("lease")) &&
            !host.TryCompleteAndRetire(localStop, Local, () => retirement.Add("duplicate"), () => { }, () => { }, () => { }) &&
            retirement.SequenceEqual(new[] { "calendar", "observe", "stall", "lease" }),
            "Real one-use settlement precedes ordered lifecycle release.");
        Check(host.TryFinalizeAndRetire(() => retirement.Add("cancel-calendar"), () => retirement.Add("release")) &&
            !host.TryFinalizeAndRetire(() => retirement.Add("duplicate"), () => { }) &&
            retirement.SequenceEqual(new[] { "calendar", "observe", "stall", "lease", "cancel-calendar", "release" }),
            "Only true host finalization releases the observed batch once.");
        var exceptionBatch = new RunBatch((_, _) => { });
        var exceptionSession = Session(null);
        Check(exceptionBatch.Register(exceptionSession), "Registration before a release failure.");
        var leaseReleased = false;
        var laterCleanup = 0;
        Check(exceptionBatch.TryCompleteAndRetire(exceptionSession, Local,
            () => throw new InvalidOperationException(), () => laterCleanup++, () => laterCleanup++, () => leaseReleased = true) &&
            leaseReleased && laterCleanup == 2 && exceptionBatch.RetirementFailureCount == 1 && exceptionBatch.PendingCount == 0 &&
            !exceptionBatch.TryComplete(exceptionSession, Local),
            "An exception in retirement is independent of later cleanup and cannot duplicate settlement.");
        Check(exceptionBatch.TryFinalizeAndRetire(() => throw new InvalidOperationException(), () => laterCleanup++) &&
            exceptionBatch.RetirementFailureCount == 2 && laterCleanup == 3 && !exceptionBatch.TryFinalize(),
            "An isolated batch cleanup failure cannot prevent actual finalization or another release.");

        var cancelledLaunch = new RunLaunchAdmission(new RunCommandRequest("stop", "channel", "instance", null, true, 1));
        Check(cancelledLaunch.TryReserve("stop", "channel", "instance", "C"), "Prepare before stop.");
        cancelledLaunch.CancelBeforeWrite();
        Check(cancelledLaunch.Reserved && cancelledLaunch.TakeWrite("stop", "channel", "instance", "C") is null,
            "The real pre-write stop intent also prevents Core from issuing a transport instruction.");

        var stale = new RunLaunchAdmission(new RunCommandRequest("old", "channel", "instance", null, true, 1));
        Check(!stale.TryReserve("new", "channel", "instance", "C") &&
            !stale.TryReserve("old", "different", "instance", "C") &&
            stale.TryReserve("old", "channel", "instance", "C") &&
            stale.TakeWrite("old", "channel", "later", "C") is null &&
            stale.TakeWrite("old", "channel", "instance", "C") is { Kind: RunDirectiveKind.WriteCommand } &&
            stale.TakeWrite("old", "channel", "instance", "C") is null,
            "Old batches, channels and instances cannot exchange launch authority.");
    }

    private static void CheckHostSettlementLedger()
    {
        var ledger = new RunHostSettlementLedger<object, object>("real-host");
        var remote = new object();
        var local = new object();
        var replacement = new object();
        var remoteCommand = new RunCommandRequest("real-host", "channel", "remote-first", null, true, 1);
        var localCommand = new RunCommandRequest("real-host", "", "local", null, false, 1);
        var replacementCommand = new RunCommandRequest("real-host", "channel", "remote-second", null, true, 1);
        var firstResult = new object();
        var secondResult = new object();
        var thirdResult = new object();
        Check(!ledger.TryFinalize() && ledger.PendingCount == 0 && ledger.Results.Count == 0,
            "Empty ledger never finalizes.");
        Check(!ledger.TryRegister(remote, new RunCommandRequest("other", "channel", "remote-first", null, true, 1)) &&
            ledger.TryRegister(remote, remoteCommand) && !ledger.TryRegister(remote, remoteCommand) &&
            ledger.TryRegister(local, localCommand) && ledger.PendingCount == 2,
            "Only current-batch, exact registered instances get slots.");
        Check(ledger.TryReserveLaunch(remote, "channel", "remote-first", "cmd") &&
            ledger.TakeWriteDirective(remote, "channel", "remote-first", "cmd") is { Kind: RunDirectiveKind.WriteCommand } &&
            ledger.TryCancelPendingLaunch(remote) && ledger.IsPending(remote),
            "Already authorized writes keep the pending slot available to the actual host stop path.");
        Check(ledger.TryReserveLaunch(local, "", "local", null) && ledger.TryCancelPendingLaunch(local) && ledger.IsPending(local) &&
            ledger.TakeWriteDirective(local, "", "local", null) is null,
            "Stop intent cancels a local unconsumed authorization but never settles it.");
        Check(ledger.TryAcceptHostResult(remote, firstResult) && !ledger.TryAcceptHostResult(remote, secondResult) &&
            !ledger.TryRegister(remote, remoteCommand) && ledger.PendingCount == 1 && !ledger.TryFinalize(),
            "An actual remote host completion with no synthetic terminal evidence stays single-use; the other session is pending.");
        var beforeAppend = ledger.Results;
        Check(ledger.TryRegister(replacement, replacementCommand) && ledger.PendingCount == 2 &&
            !ledger.TryReserveLaunch(remote, "channel", "remote-first", "cmd"),
            "A replacement object in the same channel may register; the retired object cannot take another admission.");
        Check(ledger.TryAcceptHostResult(local, secondResult) && !ledger.TryFinalize() &&
            ledger.TryAcceptHostResult(replacement, thirdResult) &&
            ReferenceEquals(beforeAppend[0], firstResult) && beforeAppend.Count == 1 &&
            ledger.Results.Count == 3 && ReferenceEquals(ledger.Results[1], secondResult) && ReferenceEquals(ledger.Results[2], thirdResult),
            "Actual local and replacement outcomes are accepted in order, without mutating any former snapshot.");
        if (beforeAppend is object[] copy) copy[0] = secondResult;
        Check(ReferenceEquals(ledger.Results[0], firstResult) && ledger.TryFinalize() && !ledger.TryFinalize() &&
            !ledger.TryRegister(new object(), replacementCommand) && ledger.IsFinalized,
            "Snapshot mutation cannot affect ledger, and finalization cannot reopen the batch.");

        var raced = new RunHostSettlementLedger<object, object>("race");
        var owner = new object();
        var cmd = new RunCommandRequest("race", "", "one", null, false, 1);
        var registered = 0;
        var reserved = 0;
        var writes = 0;
        var completed = 0;
        System.Threading.Tasks.Parallel.For(0, 16, _ => { if (raced.TryRegister(owner, cmd)) System.Threading.Interlocked.Increment(ref registered); });
        System.Threading.Tasks.Parallel.For(0, 16, _ => { if (raced.TryReserveLaunch(owner, "", "one", null)) System.Threading.Interlocked.Increment(ref reserved); });
        System.Threading.Tasks.Parallel.For(0, 16, _ => { if (raced.TakeWriteDirective(owner, "", "one", null) is not null) System.Threading.Interlocked.Increment(ref writes); });
        System.Threading.Tasks.Parallel.For(0, 16, _ => { if (raced.TryAcceptHostResult(owner, firstResult)) System.Threading.Interlocked.Increment(ref completed); });
        Check(registered == 1 && reserved == 1 && writes == 1 && completed == 1 && raced.Results.Count == 1 &&
            raced.PendingCount == 0 && !raced.TryRegister(owner, cmd) && raced.TryFinalize(),
            "Concurrent duplicate host gate operations accept exactly one registration, write, completion and finalization.");
    }

    private static void CheckHostActions()
    {
        var tasks = new[]
        {
            new TaskConfig { Name = "finish", TaskKind = TaskKinds.Finish, Order = 0, Enabled = true },
            new TaskConfig { Name = "late", TaskKind = TaskKinds.Wait, Order = 2, Enabled = true },
            new TaskConfig { Name = "disabled", TaskKind = TaskKinds.Wait, Order = 1, Enabled = false },
            new TaskConfig { Name = "first", TaskKind = TaskKinds.Wait, Order = 1, Enabled = true },
        };
        var snapshot = RunHostActions.FreezeRemoteQueue(tasks);
        var local = RunHostActions.FreezeLocalQueue(tasks);
        tasks[3].Name = "edited";
        Check(RunHostActions.OrderEnabledRemoteTasks(snapshot).Select(task => task.Name)
                .SequenceEqual(new[] { "first", "late", "finish" }) &&
            local[3].Name == "first", "Both host queues take detached snapshots, with remote finish last.");

        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        int onlineChecks = 0, delays = 0;
        Task Delay(int ms) { delays++; now = now.AddMilliseconds(ms); return Task.CompletedTask; }
        bool Online() { onlineChecks++; return true; }
        var stale = RunHostActions.WaitForAgentOnlineAsync("host", 1, Online, () => false,
            () => false, _ => { }, () => now, Delay).GetAwaiter().GetResult();
        Check(!stale && onlineChecks == 0 && delays == 0, "Stale host ownership cannot accept an online agent.");
        var stopped = RunHostActions.WaitForAgentOnlineAsync("host", 1, () => false, () => true,
            () => true, _ => { }, () => now, Delay).GetAwaiter().GetResult();
        Check(!stopped && delays == 0, "Stop before command does not wait for readiness.");
        var timeout = RunHostActions.WaitForAgentOnlineAsync("host", 1, () => false, () => false,
            () => true, _ => { }, () => now, Delay).GetAwaiter().GetResult();
        Check(!timeout && delays == 2, "A timeout must not fabricate an online result.");

        var receipts = new List<bool?>();
        var writes = 0;
        Check(!RunHostActions.AttemptCommandWrite(() => { writes++; return false; }, receipts.Add),
            "A failed host write stays false.");
        Reject<InvalidOperationException>(() => RunHostActions.AttemptCommandWrite(
            () => { writes++; throw new InvalidOperationException(); }, receipts.Add));
        Check(RunHostActions.AttemptCommandWrite(() => { writes++; return true; }, receipts.Add) &&
            writes == 3 && receipts.SequenceEqual(new bool?[] { false, null }),
            "Each host write occurs exactly once; unknown failure stays unknown and success does not report failure.");

        var postTransportSession = Session("post-transport");
        var postTransportReceipts = new List<bool?>();
        var transportWritten = false;
        var postTransportSent = RunHostActions.AttemptCommandWrite(() =>
            postTransportSession.TryWriteCommand("post-transport-command", confirm =>
            {
                confirm();
                return false; // The transport confirmed, then local gateway setup failed.
            }, out transportWritten), postTransportReceipts.Add);
        Check(!postTransportSent && transportWritten && postTransportReceipts.SequenceEqual(new bool?[] { false }) &&
            RunHostActions.ShouldAwaitCommandReceipt(postTransportSent, transportWritten),
            "A confirmed transport remains observable after a false local gateway result.");
        Check(!RunHostActions.ShouldAwaitCommandReceipt(false, false) &&
            RunHostActions.ShouldAwaitCommandReceipt(true, false) && RunHostActions.ShouldAwaitCommandReceipt(true, true),
            "Only a failure with no transport confirmation can follow the unsent path.");
        postTransportSession.ReleaseGatewayOwnership("post-transport-command");

        var finished = new RdpTaskEvent { Kind = RdpEventKinds.Finished, IsAbnormal = true, Message = "已结束（异常）" };
        var failedTask = new RdpTaskEvent { Kind = RdpEventKinds.TaskDone, IsAbnormal = true, TaskName = " test ", Message = " 启动失败，已跳过 " };
        var idleStatus = new RdpStatus { StatusText = "代理在线，等待指令。", Events = [finished] };
        var composed = RunHostActions.BuildRemoteCompletion("synthetic", idleStatus, [failedTask, failedTask, finished],
            ["stall marker"], stopped: false, abnormal: true);
        Check(composed.Label == "通道「synthetic」" && composed.Summary == "已结束（异常）" && composed.Abnormal &&
            composed.Reasons!.SequenceEqual(new[] { "stall marker", "任务「test」启动失败，已跳过" }),
            "Actual Finished beats idle heartbeat; the accumulated task reason is deduplicated after existing stall evidence.");
        var stoppedResult = RunHostActions.BuildRemoteCompletion("synthetic", idleStatus, [failedTask], [], stopped: true, abnormal: false);
        Check(stoppedResult.Stopped && !stoppedResult.Abnormal && stoppedResult.Reasons is null &&
            stoppedResult.Summary == "已手动停止（本轮未跑完）", "Manual stop summary has no abnormal reasons.");
        var fallbackResult = RunHostActions.BuildRemoteCompletion("synthetic", idleStatus, [], [], stopped: false, abnormal: true);
        Check(fallbackResult.Reasons!.Single().StartsWith("代理只报告了「已结束（异常）」", StringComparison.Ordinal),
            "When no specific failed task was received, the only terminal report is explicitly labeled insufficient.");
        Check(RunHostActions.BuildRemoteCompletion("synthetic", null, [], [], stopped: false, abnormal: false).Summary == "全部任务结束",
            "Missing status keeps the existing completion summary fallback.");
    }

    private static void CheckRegistrationAndOwnership()
    {
        var observer = new RunCoordinatorObserver();
        var coordinator = observer.Coordinator;
        var batch = new RunBatch((_, _) => { });
        var displayOnly = Session("other");
        var session = Session("shared");
        var retired = Session("shared");
        retired.MarkCompletionReported();
        Check(observer.Register(batch, session, "connect-and-run") && !observer.Register(batch, session, "duplicate") &&
            !observer.Register(batch, retired, "retired"), "The host alone admits pending sessions.");
        var unbound = coordinator.GetSnapshot(batch.Id)!;
        Check(unbound.Commands.Single().SessionId == session.InstanceId && !batch.IsPending(displayOnly) &&
            coordinator.GetSession(batch.Id, displayOnly.InstanceId) is null && !coordinator.Stop(retired.InstanceId, "old"),
            "Settings startup excludes unrelated objects still visible from another run.");
        var id = new DispatchAttemptIdentity(batch.Id, session.ChannelId, session.InstanceId, "C1");
        foreach (var bad in new[] { id with { BatchId = "old" }, id with { ChannelId = "other" },
                 id with { SessionId = retired.InstanceId }, id with { CommandId = "" } })
            Check(Observe(batch, observer, session, DispatchFactKind.WriteStarted, "", identity: bad).Ignored,
                "Wrong ownership cannot reserve a command.");
        foreach (var kind in new[] { DispatchFactKind.Acknowledged, DispatchFactKind.Progress, DispatchFactKind.TaskEvent,
                 DispatchFactKind.Completed, DispatchFactKind.TimedOut, DispatchFactKind.StopAcknowledged })
            Check(Observe(batch, observer, session, kind, "C2").IgnoreReason == DispatchIgnoreReason.StaleCommand,
                "A receipt or poll must not claim an empty slot before Begin.");
        Check(ReferenceEquals(unbound, coordinator.GetSnapshot(batch.Id)) && Slot(observer, batch, session).FactCount == 0,
            "Rejected first observations cannot bind an identity.");
        session.Begin("C1", 2, DateTimeOffset.UtcNow);
        Check(Observe(batch, observer, session, DispatchFactKind.Progress, "C2").Ignored, "Live command must match.");
        const long cursor = (long)int.MaxValue + 9;
        var progress = Observe(batch, observer, session, DispatchFactKind.Progress, "C1", cursor);
        var bound = coordinator.GetSnapshot(batch.Id)!;
        var firstFact = Slot(observer, batch, session).LastFact!;
        Check(!progress.Ignored && firstFact.State is { Delivery: DispatchDeliveryEvidence.Unknown, HasExecutionEvidence: true } &&
            unbound.Commands.Single().CommandId is null && bound.Commands.Single().CommandId == "C1" &&
            !coordinator.SubmitFact(session.InstanceId, firstFact) && !coordinator.SubmitFact(retired.InstanceId, firstFact),
            "Live Begin permits first progress without a fabricated ACK, replays or mutation of the original plan.");
        var conflict = new RunCommandRequest(batch.Id, "shared", session.InstanceId, "C2", true, 77);
        var again = coordinator.Start(new RunPlanSnapshot(batch.Id, "retry", [conflict]), "retry", default);
        Check(ReferenceEquals(bound, again) && Slot(observer, batch, session).LastFact == firstFact &&
            coordinator.CompletionCount(batch.Id) == 0, "A conflicting registration cannot reset the cursor or result.");
        Check(Observe(batch, observer, session, DispatchFactKind.TaskEvent, "C1", cursor).IgnoreReason == DispatchIgnoreReason.DuplicateEvent &&
            Observe(batch, observer, session, DispatchFactKind.TaskEvent, "C1", cursor - 1).IgnoreReason == DispatchIgnoreReason.OutOfOrderEvent &&
            Observe(batch, observer, session, DispatchFactKind.Completed, "").Ignored &&
            Observe(batch, observer, session, DispatchFactKind.Completed, "C2").Ignored &&
            Observe(batch, observer, session, DispatchFactKind.Rejected, "C1").Ignored, "Duplicates, stale commands and contradictions stay ignored.");
        session.Channel!.Id = "changed";
        Check(Observe(batch, observer, session, DispatchFactKind.Progress, "C1", cursor + 1).Ignored, "A renamed channel cannot take over.");
        session.Channel.Id = "shared";
        var anchor = Session(null);
        Check(observer.Register(batch, anchor, "daily"), "Local append joins the active batch.");
        Check(!Observe(batch, observer, session, DispatchFactKind.Completed, "C1", cursor, DispatchExecutionResult.Succeeded).Ignored &&
            Observe(batch, observer, session, DispatchFactKind.Completed, "C1", cursor).Ignored,
            "A same-sequence terminal snapshot is accepted exactly once.");
        Settle(batch, observer, session, Success);
        var next = Session("shared");
        var completed = Slot(observer, batch, session);
        Check(!coordinator.Stop(session.InstanceId, "late") && ReferenceEquals(completed, Slot(observer, batch, session)) &&
            coordinator.CompletionCount(batch.Id) == 1,
            "Stopping a completed instance cannot reopen or resettle it.");
        Check(observer.Register(batch, next, "mcp") && next.InstanceId != session.InstanceId && !batch.TryFinalize() &&
            Observe(batch, observer, session, DispatchFactKind.Progress, "C1", cursor + 2).Ignored &&
            Observe(batch, observer, next, DispatchFactKind.WriteStarted, "", identity: id).Ignored &&
            Slot(observer, batch, next).FactCount == 0 && !coordinator.SubmitFact(session.InstanceId, firstFact),
            "A new instance in the same channel cannot consume old events or results.");
        Check(!Observe(batch, observer, next, DispatchFactKind.Registered, "C2").Ignored &&
            !Observe(batch, observer, next, DispatchFactKind.PreparationFailed, "C2").Ignored,
            "Pre-Begin command reservation can be followed by a real preparation failure.");
        Settle(batch, observer, next, Failed);
        Settle(batch, observer, anchor, Local);
        Check(batch.TryFinalize() && !batch.TryFinalize() && coordinator.CompletionCount(batch.Id) == 3,
            "Same-channel replacement and local append each finish once.");
    }

    private static void CheckStartupAndFailures()
    {
        var observer = new RunCoordinatorObserver();
        var batch = new RunBatch((_, _) => { });
        var preflight = Session("preflight");
        var cancelled = Session("cancelled");
        var uncertain = Session("uncertain");
        var running = Session("running");
        foreach (var session in new[] { preflight, cancelled, uncertain, running })
            Check(observer.Register(batch, session, "legacy"), "Each registered instance has one slot.");
        Observe(batch, observer, preflight, DispatchFactKind.PreparationFailed, "");
        Settle(batch, observer, preflight, Failed);
        Check(Slot(observer, batch, preflight).LastFact?.State.Delivery == DispatchDeliveryEvidence.None &&
            !batch.TryFinalize() && batch.PendingCount == 3, "A preflight failure cannot settle another channel.");
        var completedBeforeStop = observer.Coordinator.CompletionCount(batch.Id);
        var pendingBeforeStop = batch.PendingCount;
        Check(completedBeforeStop == 1 && batch.Results.Count == completedBeforeStop && pendingBeforeStop == 3,
            "The earlier preflight failure is one real completion before requesting stop.");
        observer.Stop(cancelled.InstanceId, true);
        Observe(batch, observer, cancelled, DispatchFactKind.StopRequested, "");
        Check(Slot(observer, batch, cancelled) is { StopReason: "script-only", Outcome: null } &&
            Slot(observer, batch, running).StopReason is null, "Stop before a command is a scoped request only.");
        Check(!batch.TryFinalize() && observer.Coordinator.CompletionCount(batch.Id) == completedBeforeStop &&
            batch.Results.Count == completedBeforeStop && batch.PendingCount == pendingBeforeStop,
            "A stop request never settles a session or the batch.");
        Observe(batch, observer, cancelled, DispatchFactKind.PreparationFailed, "reserved", result: DispatchExecutionResult.Stopped);
        Settle(batch, observer, cancelled, Stopped);
        Observe(batch, observer, uncertain, DispatchFactKind.WriteFailed, "C3", uncertain: true);
        Check(Slot(observer, batch, uncertain).LastFact?.State is { Delivery: DispatchDeliveryEvidence.Unknown, Settled: false } &&
            !uncertain.HasCommand && ((Gateway)uncertain.Gateway).Writes.Count == 0, "An uncertain write cannot cause a retry or a receipt.");
        Settle(batch, observer, uncertain, Failed);
        Observe(batch, observer, running, DispatchFactKind.WriteStarted, "C4");
        Observe(batch, observer, running, DispatchFactKind.Acknowledged, "C4");
        running.Begin("C4", 2, DateTimeOffset.UtcNow);
        Observe(batch, observer, running, DispatchFactKind.Progress, "C4");
        Observe(batch, observer, running, DispatchFactKind.Completed, "C4", result: DispatchExecutionResult.Failed);
        Check(Slot(observer, batch, running).Outcome is null && batch.PendingCount == 1 && !batch.TryFinalize(),
            "A terminal observation cannot settle the host.");
        Settle(batch, observer, running, Failed);
        Check(batch.TryFinalize() && !batch.TryFinalize() && !observer.Register(batch, Session("late"), "scope") &&
            observer.Coordinator.GetSnapshot(batch.Id)!.Commands.Count == 4, "Finalized batches reject new host registrations.");
    }

    private static void CheckRetentionAndRelease()
    {
        var observer = new RunCoordinatorObserver();
        var coordinator = observer.Coordinator;
        var batch = new RunBatch((_, _) => { });
        var anchor = Session("anchor");
        Check(observer.Register(batch, anchor, "scope"), "Register long-running channel.");
        Observe(batch, observer, anchor, DispatchFactKind.WriteStarted, "C5");
        for (var i = 1; i <= 512; i++) Observe(batch, observer, anchor, DispatchFactKind.TaskEvent, "C5", i);
        var last = Slot(observer, batch, anchor);
        Check(last is { FactCount: 513, LastFact.EventSequence: 512 }, "Keep a counter and the newest event.");
        var first = Session(null);
        for (var i = 0; i < RunCoordinator.RetainedCompletions + 5; i++)
        {
            var local = i == 0 ? first : Session(null);
            Check(observer.Register(batch, local, "daily"), "Append a new local instance.");
            Settle(batch, observer, local, Local);
        }
        Check(coordinator.GetSnapshot(batch.Id)!.Commands.Count == RunCoordinator.RetainedCompletions + 1 &&
            coordinator.GetSession(batch.Id, first.InstanceId) is null && ReferenceEquals(last, Slot(observer, batch, anchor)) &&
            batch.PendingCount == 1 && !observer.Register(batch, first, "expired"), "Bound completed details without evicting pending instances.");
        var expired = new RunCommandRequest(batch.Id, first.ChannelId, first.InstanceId, first.CommandId, first.IsRemote, first.Total);
        coordinator.Start(new RunPlanSnapshot(batch.Id, "replay", [expired]), "replay", default);
        Check(coordinator.GetSession(batch.Id, first.InstanceId) is null &&
            coordinator.GetSnapshot(batch.Id)!.Commands.Count == RunCoordinator.RetainedCompletions + 1 &&
            coordinator.CompletionCount(batch.Id) == RunCoordinator.RetainedCompletions + 5 &&
            !observer.Register(batch, first, "expired"),
            "Retention rejects both observer and direct replay of an evicted instance.");
        Observe(batch, observer, anchor, DispatchFactKind.Completed, "C5", 512, DispatchExecutionResult.Succeeded);
        Settle(batch, observer, anchor, Success);
        Check(batch.TryFinalize(), "Finalization remains owned by the batch.");
        var finalized = Slot(observer, batch, anchor);
        Check(finalized.Outcome is not null && ReferenceEquals(finalized, coordinator.GetSession(batch.Id, anchor.InstanceId)),
            "Finalization keeps the coordinator snapshot until the host releases it.");
        observer.Release(batch.Id);
        Check(coordinator.GetSnapshot(batch.Id) is null && coordinator.GetSession(batch.Id, anchor.InstanceId) is null &&
            !coordinator.SubmitFact(anchor.InstanceId, last.LastFact!) && !coordinator.Stop(batch.Id, "late"),
            "Release drops all references and rejects late events.");
        var next = new RunBatch();
        var replacement = Session("anchor");
        Check(observer.Register(next, replacement, "scope"), "Start a fresh batch.");
        observer.Release(batch.Id);
        Check(!coordinator.SubmitFact(anchor.InstanceId, last.LastFact!) && Slot(observer, next, replacement).FactCount == 0 &&
            coordinator.CompletionCount(next.Id) == 0, "A delayed release or old fact cannot touch a new batch.");
        Check(coordinator.GetSnapshot(batch.Id) is null && coordinator.CompletionCount(batch.Id) == 0,
            "Starting one active batch drops the previous batch and its delayed signals.");
        var third = new RunBatch();
        Check(observer.Register(third, Session(null), "legacy") && coordinator.GetSnapshot(next.Id) is null,
            "Starting a new batch also bounds retention when a release was missed.");
    }

    private static void CheckObserverFailures()
    {
        using var fixture = new RunnerFixture();
        FailureLog.Configure(fixture.Path, fixture.Path);
        try
        {
            var observer = new RunCoordinatorObserver();
            var batch = new RunBatch();
            var local = Session(null);
            Check(observer.Register(batch, local, "legacy"), "Startup succeeds before observing.");
            observer.Record("run.coordinator-register", batch.Id, () => new RunPlanSnapshot(batch.Id, "bad", []));
            observer.Record("run.coordinator-stop", batch.Id, () => throw new InvalidOperationException("private-text"));
            observer.Stop(batch.Id, false);
            Check(Slot(observer, batch, local).StopReason == "user-request" && batch.TryComplete(local, Local),
                "Observer failures cannot prevent stop or host completion.");
            observer.Record("run.coordinator-complete", batch.Id, () => new RunOutcome("", "", "", DispatchExecutionResult.Unknown));
            observer.Complete(batch, local, Local);
            Check(observer.FailureCount == 3 && observer.Coordinator.CompletionCount(batch.Id) == 1 && batch.TryFinalize() &&
                !batch.TryFinalize() && batch.Results.Count == 1, "Construction failures cannot skip cleanup or finalization.");
            var unregistered = new RunBatch();
            var orphan = Session("orphan");
            Check(unregistered.Register(orphan), "Host accepts an unobserved registration.");
            orphan.Begin("C7", 1, DateTimeOffset.UtcNow);
            var previous = unregistered.ObservedAttempt(orphan);
            var input = new DispatchAttemptFact(DispatchFactKind.Progress,
                new DispatchAttemptIdentity(unregistered.Id, orphan.ChannelId, orphan.InstanceId, "C7"), 1);
            var decision = unregistered.Observe(orphan, input);
            Check(!decision.Ignored, "Host accepts the first dispatch fact before observation.");
            observer.Observe(orphan.InstanceId, previous, input, decision);
            var orphanBatch = new RunBatch();
            var unobserved = Session(null);
            Check(orphanBatch.Register(unobserved) && orphanBatch.TryComplete(unobserved, Local),
                "Host completes its first result before observation.");
            observer.Complete(orphanBatch, unobserved, Local);
            observer.Complete(batch, local, Local);
            Check(observer.FailureCount == 5 && observer.Coordinator.GetSession(unregistered.Id, orphan.InstanceId) is null &&
                observer.Coordinator.GetSnapshot(orphanBatch.Id) is null,
                "Lost facts and first results are diagnosed once without changing host settlement.");
            var rows = Directory.EnumerateFiles(Path.Combine(fixture.Path, "failures"), "*.log").SelectMany(File.ReadLines)
                .Where(line => line.Contains(" run.coordinator-", StringComparison.Ordinal)).ToArray();
            Check(rows.Length == 5 && rows.Count(line => line.Contains(batch.Id, StringComparison.Ordinal)) == 3 &&
                rows.Any(line => line.Contains("run.coordinator-fact-rejected", StringComparison.Ordinal) &&
                    line.Contains(orphan.InstanceId, StringComparison.Ordinal)) &&
                rows.Any(line => line.Contains("run.coordinator-complete-rejected", StringComparison.Ordinal) &&
                    line.Contains(orphanBatch.Id, StringComparison.Ordinal)) &&
                rows.All(line => !line.Contains("private-text", StringComparison.Ordinal)),
                "Each rejection or failure has a local stage and correlation, without the raw error text.");
        }
        finally { FailureLog.Configure(null); }
    }

    private sealed record Trace(string Writes, string Stops, string Releases, int Parts, int RemotePublications,
        int Stopped, int Summaries);

    private static Trace Replay(bool enabled)
    {
        var observer = enabled ? new RunCoordinatorObserver() : null;
        var gateway = new Gateway();
        var batch = new RunBatch((operation, _) => throw new InvalidOperationException(operation));
        var first = Session("one", gateway);
        var second = Session("two", gateway);
        var local = Session(null, gateway);
        foreach (var session in new[] { first, second, local })
            Check(observer?.Register(batch, session, "legacy") ?? batch.Register(session), "Host registration must succeed.");
        foreach (var (session, command) in new[] { (first, "C1"), (second, "C2") })
        {
            Observe(batch, observer, session, DispatchFactKind.WriteStarted, command);
            Check(session.Gateway.WriteCommand(new RdpCommand { Id = command }), "Only the host performs a command write.");
            Observe(batch, observer, session, session == first ? DispatchFactKind.Acknowledged : DispatchFactKind.TimedOut,
                command, uncertain: session == second);
            session.Begin(command, 2, DateTimeOffset.UtcNow);
            Observe(batch, observer, session, DispatchFactKind.Progress, command);
        }
        if (observer is not null)
        {
            Check(Slot(observer, batch, first).LastFact?.State.Delivery == DispatchDeliveryEvidence.Accepted &&
                Slot(observer, batch, second).LastFact?.State.Delivery == DispatchDeliveryEvidence.Unknown &&
                Slot(observer, batch, local).LastFact is null && gateway.Stops.Count == 0 && gateway.Releases.Count == 0,
                "No ACK and local execution stay distinct from an accepted command.");
        }
        observer?.Stop(second.InstanceId, false);
        Observe(batch, observer, second, DispatchFactKind.StopRequested, "C2");
        Check(second.WriteStop(false, out _), "The host sends one stop.");
        second.MarkStopping(false, DateTimeOffset.UtcNow);
        var ack = Observe(batch, observer, second, DispatchFactKind.StopAcknowledged, "C2");
        Check(ack.State is { StopAcknowledged: true, Settled: false } && batch.Results.Count == 0 && !batch.TryFinalize(),
            "A stop ACK still waits for a genuine completion.");
        Observe(batch, observer, first, DispatchFactKind.Completed, "C1", result: DispatchExecutionResult.Succeeded);
        Observe(batch, observer, second, DispatchFactKind.Completed, "C2", result: DispatchExecutionResult.Stopped);
        var publications = 0;
        var summaries = 0;
        foreach (var (session, result) in new[] { (first, Success), (local, Local), (second, Stopped) })
        {
            for (var duplicate = 0; duplicate < 2; duplicate++)
            {
                if (!batch.TryComplete(session, result)) continue;
                observer?.Complete(batch, session, result);
                if (session.IsRemote) publications++;
                if (!batch.TryFinalize()) continue;
                summaries++;
                if (observer is not null)
                {
                    Check(observer.Coordinator.CompletionCount(batch.Id) == batch.Results.Count && observer.FailureCount == 0,
                        "The coordinator cannot add or consume a host completion.");
                    observer.Release(batch.Id);
                }
            }
        }
        Check(batch.ComparisonFailureCount == 0 && !batch.TryFinalize() && batch.PendingCount == 0,
            "Both paths preserve the host outcome for each channel and finalize once.");
        return new(string.Join(",", gateway.Writes), string.Join(",", gateway.Stops), string.Join(",", gateway.Releases),
            batch.Results.Count, publications, batch.Results.Count(part => part.Stopped), summaries);
    }

    private static RunTransition Apply(ref RunMachineState state, RunEvent input)
    {
        var transition = RunStateMachine.Advance(state, input);
        state = transition.State;
        return transition;
    }

    private static RunFact MakeFact(
        DispatchAttemptState previous,
        DispatchFactKind kind,
        long sequence = 0,
        DispatchExecutionResult result = DispatchExecutionResult.Unknown,
        bool mayHaveBeenWritten = false,
        string? failureStage = null)
    {
        var input = new DispatchAttemptFact(kind, previous.Identity, sequence, result, mayHaveBeenWritten, failureStage);
        var decision = DispatchAttempt.Decide(previous, input);
        Check(!decision.Ignored, "Test fixture fact must be accepted by DispatchAttempt.");
        return new RunFact(previous, input, decision);
    }

    private static RunOutcome MakeOutcome(
        string batchId,
        string channelId,
        string sessionId,
        string? commandId,
        DispatchExecutionResult result) =>
        new(batchId, channelId, sessionId, result, settled: true, commandId: commandId);

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
