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
            CheckOwnership();
            CheckInterleavedChannels();
            CheckStartupAndLocal();
            CheckDifferences(fixture);
        }
        finally { FailureLog.Configure(null); }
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
