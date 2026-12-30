using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Yomori.Domain.Runs;

/// <summary>
/// P5 权威运行协调器的纯 Core 第一切片。它只返回不可变指令，不调用网关、会话、运行器、通知或 UI。
/// 单批次、单活动运行；宿主负责实际写入、闸门结算、发布与释放，并把结果作为事件送回。
/// </summary>
public static class RunStateMachine
{
    public const int RetainedHistory = 32;
    private static readonly IReadOnlyList<RunDirective> NoDirectives = Array.Empty<RunDirective>();

    public static RunTransition Advance(RunMachineState state, RunEvent? input)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (input is null) return Ignore(state, RunIgnoreReason.Empty, "事件为空。");
        if (input.EventId is { } eventId && state.Dedupe.ContainsEvent(eventId))
            return Ignore(state, RunIgnoreReason.DuplicateEvent, "事件编号已经处理。");

        return input.Kind switch
        {
            RunEventKind.Start => Start(state, input),
            RunEventKind.BindCommand => BindCommand(state, input),
            RunEventKind.SessionPrepared => SessionPrepared(state, input),
            RunEventKind.ReportFact => ReportFact(state, input),
            RunEventKind.StopRequested => StopRequested(state, input),
            RunEventKind.StopRetryRequested => StopRetryRequested(state, input),
            RunEventKind.RequestCompletion => RequestCompletion(state, input),
            RunEventKind.CompletionGateAccepted => CompletionGateAccepted(state, input),
            RunEventKind.CompletionGateRejected => CompletionGateRejected(state, input),
            RunEventKind.FinalizationGateAccepted => FinalizationGateAccepted(state, input),
            RunEventKind.FinalizationGateRejected => FinalizationGateRejected(state, input),
            RunEventKind.ReleaseRequested => ReleaseRequested(state, input),
            RunEventKind.ReleaseAcknowledged => ReleaseAcknowledged(state, input),
            _ => Ignore(state, RunIgnoreReason.Empty, "未知事件类型未被接受。"),
        };
    }

    private static RunTransition Start(RunMachineState state, RunEvent input)
    {
        if (input.Cancelled) return Ignore(state, RunIgnoreReason.Cancelled, "启动已取消，不创建批次。");
        if (input.Plan is not { } plan || plan.Commands.Count == 0)
            return Ignore(state, RunIgnoreReason.Empty, "计划为空，不创建批次。");
        if (state.ActiveBatch is { } active && active.Stage != RunBatchStage.Released)
        {
            return Ignore(state,
                string.Equals(active.Id, plan.BatchId, StringComparison.Ordinal)
                    ? RunIgnoreReason.DuplicateBatch : RunIgnoreReason.ActiveBatchConflict,
                "已有活动批次，不能覆盖或并行创建新批次。");
        }
        if (state.Dedupe.ContainsBatch(plan.BatchId))
            return Ignore(state, RunIgnoreReason.DuplicateBatch, "批次号已经使用。");

        var sessions = plan.Commands.Select(command => new RunSessionState(command, InitialAttempt(plan.BatchId, command)))
            .ToArray();
        var batch = new RunBatchState(plan, RunBatchStage.Preparing, sessions);
        var directives = PrepareHostRegistrations(plan);
        return Accepted(state, batch, state.Dedupe.WithBatch(plan.BatchId), directives, input);
    }

    // Admission of a delta already registered by the real host uses the same
    // identity-bearing instructions as initial Start, without starting a new batch.
    internal static IReadOnlyList<RunDirective> PrepareHostRegistrations(RunPlanSnapshot plan) =>
        plan.Commands.Select(command => new RunDirective(
            RunDirectiveKind.PrepareSession,
            OperationId("prepare", plan.BatchId, command.SessionId),
            plan.BatchId,
            command.SessionId,
            command.ChannelId,
            command.CommandId,
            command,
            reason: "start")).ToArray();

    private static RunTransition BindCommand(RunMachineState state, RunEvent input)
    {
        var rejected = RequireCurrentBatch(state, input, out var batch);
        if (rejected is not null) return rejected;
        if (IsClosing(batch))
            return Ignore(state, RunIgnoreReason.InvalidStage, "批次正在释放或已经释放。");
        if (batch.Find(input.SessionId) is not { } session)
            return Ignore(state, RunIgnoreReason.UnknownSession, "会话不在当前批次。");
        if (session.IsTerminal || session.Stage is RunSessionStage.CompletionRequested or RunSessionStage.AwaitingCompletion)
            return Ignore(state, RunIgnoreReason.InvalidStage, "会话已进入收尾，不能绑定命令。");
        if (input.CommandId is null)
            return Ignore(state, RunIgnoreReason.Empty, "命令号为空。");
        if (session.Command.CommandId is { } existing)
        {
            return Ignore(state,
                string.Equals(existing, input.CommandId, StringComparison.Ordinal)
                    ? RunIgnoreReason.DuplicateAction : RunIgnoreReason.CommandConflict,
                "每个会话槽位只允许绑定一次命令。");
        }
        if (!session.Command.IsRemote)
            return Ignore(state, RunIgnoreReason.InvalidCommand, "本地命令不能绑定远程命令号。");

        var bound = session.Command.Bind(input.CommandId);
        var next = session with { Command = bound, Attempt = RebindAttempt(session.Attempt, bound) };
        var directives = new List<RunDirective>();
        if (next.Stage == RunSessionStage.Ready && !next.WriteIssued && !next.HasStopIntent)
            next = IssueWrite(batch, next, directives);

        var nextBatch = AdvancePreparation(batch.Replace(next));
        return Accepted(state, nextBatch, state.Dedupe, directives, input);
    }

    private static RunTransition SessionPrepared(RunMachineState state, RunEvent input)
    {
        var rejected = RequireCurrentBatch(state, input, out var batch);
        if (rejected is not null) return rejected;
        if (IsClosing(batch))
            return Ignore(state, RunIgnoreReason.InvalidStage, "批次正在释放或已经释放。");
        if (batch.Find(input.SessionId) is not { } session)
            return Ignore(state, RunIgnoreReason.UnknownSession, "会话不在当前批次。");
        if (session.Stage != RunSessionStage.Planned)
            return Ignore(state, RunIgnoreReason.DuplicateAction, "会话只需准备一次。");

        var next = session with { Stage = RunSessionStage.Ready, Prepared = true };
        var directives = new List<RunDirective>();
        if (next.HasStopIntent)
            next = next with { Stage = RunSessionStage.Stopping };
        else if (CanWrite(next.Command))
            next = IssueWrite(batch, next, directives);

        var nextBatch = AdvancePreparation(batch.Replace(next));
        return Accepted(state, nextBatch, state.Dedupe, directives, input);
    }

    private static RunTransition ReportFact(RunMachineState state, RunEvent input)
    {
        var rejected = RequireCurrentBatch(state, input, out var batch);
        if (rejected is not null) return rejected;
        if (IsClosing(batch))
            return Ignore(state, RunIgnoreReason.InvalidStage, "批次正在释放或已经释放。");
        if (input.Fact is not { } fact)
            return Ignore(state, RunIgnoreReason.Empty, "事实为空。");
        if (!string.Equals(fact.BatchId, batch.Id, StringComparison.Ordinal))
            return Ignore(state, RunIgnoreReason.StaleBatch, "事实属于旧批次。");
        if (batch.Find(fact.SessionId) is not { } session)
            return Ignore(state, RunIgnoreReason.StaleSession, "事实属于旧会话。");
        if (!string.Equals(session.Command.ChannelId, fact.ChannelId, StringComparison.Ordinal))
            return Ignore(state, RunIgnoreReason.StaleSession, "事实的通道与登记槽位不一致。");
        if (session.IsTerminal || session.Stage is RunSessionStage.CompletionRequested or RunSessionStage.AwaitingCompletion)
            return Ignore(state, RunIgnoreReason.InvalidStage, "会话已进入收尾，迟到事实不能改写终态。");
        if (!string.Equals(session.Command.CommandId, fact.CommandId, StringComparison.Ordinal))
        {
            return Ignore(state,
                session.Command.CommandId is null && fact.CommandId is not null
                    ? RunIgnoreReason.CommandNotBound : RunIgnoreReason.StaleCommand,
                "事实的命令身份与已绑定命令不一致。");
        }
        if (!session.WriteIssued &&
            fact.Kind is not (DispatchFactKind.Registered or DispatchFactKind.PreparationFailed or DispatchFactKind.StopRequested))
            return Ignore(state, RunIgnoreReason.InvalidStage, "命令尚未发出，不能接受写入或执行事实。");

        var factKey = FactKey(fact);
        if (state.Dedupe.ContainsFact(factKey))
            return Ignore(state, RunIgnoreReason.DuplicateFact, "同一事实已经记录。");
        if (!Equals(session.Attempt, fact.Previous))
            return Ignore(state, RunIgnoreReason.OutOfOrderFact, "事实没有接续当前尝试状态。");
        var decision = DispatchAttempt.Decide(fact.Previous, fact.Input);
        if (decision.Ignored || !Equals(decision.State, fact.State))
            return Ignore(state, RunIgnoreReason.InvalidFact, "事实与派发推演结果不一致。");

        var next = fact.State.Settled
            ? session with { Attempt = fact.State, TerminalFact = fact }
            : session with { Attempt = fact.State };
        switch (fact.Kind)
        {
            case DispatchFactKind.Registered:
                break;
            case DispatchFactKind.StopRequested:
            case DispatchFactKind.StopAcknowledged:
                next = next with
                {
                    StopReason = next.StopReason ?? "fact:stop",
                    Stage = next.WriteIssued ? RunSessionStage.Stopping : next.Stage,
                };
                break;
            case DispatchFactKind.PreparationFailed:
            case DispatchFactKind.Completed:
            case DispatchFactKind.StopObserved:
            case DispatchFactKind.Rejected:
                next = next with { Stage = fact.State.Settled ? RunSessionStage.AwaitingCompletion : next.Stage };
                break;
            case DispatchFactKind.WriteFailed:
            case DispatchFactKind.TimedOut:
                next = fact.State.Settled
                    ? next with { Stage = RunSessionStage.AwaitingCompletion }
                    : next with { Stage = next.HasStopIntent ? RunSessionStage.Stopping : RunSessionStage.Running };
                break;
            case DispatchFactKind.WriteStarted:
                next = next with { Stage = RunSessionStage.Writing };
                break;
            case DispatchFactKind.Acknowledged:
            case DispatchFactKind.Progress:
            case DispatchFactKind.TaskEvent:
                next = next with
                {
                    Stage = next.HasStopIntent ? RunSessionStage.Stopping : RunSessionStage.Running,
                };
                break;
        }

        var nextBatch = batch.Replace(next);
        if (nextBatch.Stage == RunBatchStage.Preparing && !fact.State.Settled &&
            (next.WriteIssued || fact.State.HasExecutionEvidence ||
             fact.State.Delivery is not (DispatchDeliveryEvidence.None or DispatchDeliveryEvidence.Registered)))
            nextBatch = nextBatch with { Stage = RunBatchStage.Running };

        return Accepted(state, nextBatch, state.Dedupe.WithFact(factKey), NoDirectives, input);
    }

    private static RunTransition StopRequested(RunMachineState state, RunEvent input)
    {
        var rejected = RequireCurrentBatch(state, input, out var batch);
        if (rejected is not null) return rejected;
        if (IsClosing(batch))
            return Ignore(state, RunIgnoreReason.InvalidStage, "批次正在释放或已经释放。");
        if (input.Scope is null)
            return Ignore(state, RunIgnoreReason.Empty, "停止范围为空。");
        var wholeBatch = string.Equals(input.Scope, batch.Id, StringComparison.Ordinal);
        if (!wholeBatch && batch.Find(input.Scope) is null)
            return Ignore(state, RunIgnoreReason.UnknownSession, "停止范围不属于当前批次。");

        var reason = input.Reason ?? "requested";
        var sessions = batch.Sessions.ToArray();
        var directives = new List<RunDirective>();
        var changed = false;
        for (var index = 0; index < sessions.Length; index++)
        {
            var session = sessions[index];
            if (!wholeBatch && !string.Equals(session.Command.SessionId, input.Scope, StringComparison.Ordinal)) continue;
            if (session.IsTerminal || session.Stage is RunSessionStage.AwaitingCompletion or
                RunSessionStage.CompletionRequested || session.HasStopIntent) continue;

            changed = true;
            var next = session with { StopReason = reason };
            if (next.WriteIssued)
            {
                next = next with { Stage = RunSessionStage.Stopping, StopVersion = 1 };
                directives.Add(StopDirective(batch, next, RunDirectiveKind.RequestStop, next.StopVersion, reason));
            }
            else
            {
                next = next with { Stage = next.Stage == RunSessionStage.Planned ? RunSessionStage.Planned : RunSessionStage.Stopping };
            }
            sessions[index] = next;
        }
        if (!changed) return Ignore(state, RunIgnoreReason.DuplicateAction, "停止意图已经记录。");

        return Accepted(state, batch.ReplaceAll(sessions), state.Dedupe, directives, input);
    }

    private static RunTransition StopRetryRequested(RunMachineState state, RunEvent input)
    {
        var rejected = RequireCurrentBatch(state, input, out var batch);
        if (rejected is not null) return rejected;
        if (IsClosing(batch))
            return Ignore(state, RunIgnoreReason.InvalidStage, "批次正在释放或已经释放。");
        if (batch.Find(input.SessionId) is not { } session)
            return Ignore(state, RunIgnoreReason.UnknownSession, "会话不在当前批次。");
        if (!session.HasStopIntent || !session.WriteIssued || session.IsTerminal ||
            session.Stage is RunSessionStage.AwaitingCompletion or RunSessionStage.CompletionRequested)
            return Ignore(state, RunIgnoreReason.InvalidStage, "该会话没有可补发的停止意图。");

        var version = session.StopVersion + 1;
        var next = session with { Stage = RunSessionStage.Stopping, StopVersion = version };
        var directive = StopDirective(batch, next, RunDirectiveKind.ResendStop, version, input.Reason ?? next.StopReason);
        return Accepted(state, batch.Replace(next), state.Dedupe, [directive], input);
    }

    private static RunTransition RequestCompletion(RunMachineState state, RunEvent input)
    {
        var rejected = RequireCurrentBatch(state, input, out var batch);
        if (rejected is not null) return rejected;
        if (IsClosing(batch))
            return Ignore(state, RunIgnoreReason.InvalidStage, "批次正在释放或已经释放。");
        if (input.Outcome is not { } outcome)
            return Ignore(state, RunIgnoreReason.Empty, "完成结果为空。");
        if (!string.Equals(outcome.BatchId, batch.Id, StringComparison.Ordinal))
            return Ignore(state, RunIgnoreReason.StaleBatch, "完成结果属于旧批次。");
        if (batch.Find(outcome.SessionId) is not { } session)
            return Ignore(state, RunIgnoreReason.StaleSession, "完成结果属于旧会话。");
        if (!string.Equals(session.Command.ChannelId, outcome.ChannelId, StringComparison.Ordinal))
            return Ignore(state, RunIgnoreReason.StaleSession, "完成结果的通道与槽位不一致。");
        if (!string.Equals(session.Command.CommandId, outcome.CommandId, StringComparison.Ordinal))
            return Ignore(state, RunIgnoreReason.StaleCommand, "完成结果的命令与已绑定命令不一致。");
        if (!outcome.Settled || outcome.Result is not (DispatchExecutionResult.Succeeded or
            DispatchExecutionResult.Failed or DispatchExecutionResult.Stopped))
            return Ignore(state, RunIgnoreReason.InvalidStage, "只有已结算的成功、失败或停止结果可以请求完成闸门。");
        if (session.CompletionGateRequested || session.Stage is RunSessionStage.CompletionRequested or
            RunSessionStage.Completed or RunSessionStage.CompletionRejected)
            return Ignore(state, RunIgnoreReason.DuplicateAction, "会话完成闸门已经请求或决定。");
        var preparationFailedBeforeWrite = IsSettledPreparationFailureBeforeWrite(session);
        if (!session.Prepared && !preparationFailedBeforeWrite)
            return Ignore(state, RunIgnoreReason.InvalidStage, "会话尚未准备完成，不能请求完成闸门。");
        if (session.Command.IsRemote && session.Command.CommandId is null && !preparationFailedBeforeWrite)
            return Ignore(state, RunIgnoreReason.CommandNotBound, "远程命令尚未绑定，不能请求完成闸门。");
        if (!session.WriteIssued && !preparationFailedBeforeWrite)
            return Ignore(state, RunIgnoreReason.InvalidStage, "命令尚未写入，不能请求完成闸门。");
        if (session.Stage != RunSessionStage.AwaitingCompletion)
            return Ignore(state, RunIgnoreReason.InvalidStage, "尚未收到真实的已结算终态事实。");
        if (session.HasStopIntent && session.TerminalFact is null)
            return Ignore(state, RunIgnoreReason.InvalidStage, "停止意图不是终态事实，不能直接请求完成。");
        if (!HasSettledTerminalFact(session, out var terminal) || !MatchesOutcome(terminal, outcome))
            return Ignore(state, RunIgnoreReason.InvalidStage, "完成结果与当前会话的已结算终态事实不一致。");

        var next = session with
        {
            Stage = RunSessionStage.CompletionRequested,
            CompletionGateRequested = true,
            PendingOutcome = outcome,
        };
        var directive = new RunDirective(
            RunDirectiveKind.RequestCompletionGate,
            OperationId("completion-gate", batch.Id, session.Command.SessionId),
            batch.Id,
            session.Command.SessionId,
            outcome.ChannelId,
            outcome.CommandId,
            session.Command,
            outcome);
        return Accepted(state, batch.Replace(next), state.Dedupe, [directive], input);
    }

    private static RunTransition CompletionGateAccepted(RunMachineState state, RunEvent input)
    {
        var rejected = RequireCurrentBatch(state, input, out var batch);
        if (rejected is not null) return rejected;
        if (IsClosing(batch))
            return Ignore(state, RunIgnoreReason.InvalidStage, "批次正在释放或已经释放。");
        if (batch.Find(input.SessionId) is not { } session)
            return Ignore(state, RunIgnoreReason.StaleSession, "会话不在当前批次。");
        var publicationId = OperationId("completion", batch.Id, session.Command.SessionId);
        if (state.Dedupe.ContainsPublishedCompletion(publicationId))
            return Ignore(state, RunIgnoreReason.DuplicateAction, "该会话完成已经发布。");
        if (session.Stage != RunSessionStage.CompletionRequested || session.PendingOutcome is not { } outcome)
            return Ignore(state, RunIgnoreReason.CompletionNotRequested, "没有等待决定的完成闸门。");
        if (!HasSettledTerminalFact(session, out var terminal) || !MatchesOutcome(terminal, outcome))
            return Ignore(state, RunIgnoreReason.InvalidStage, "完成闸门缺少与终态事实一致的结算证据。");

        var next = session with
        {
            Stage = RunSessionStage.Completed,
            PendingOutcome = null,
            AcceptedOutcome = outcome,
        };
        var nextBatch = batch.Replace(next);
        var directives = new List<RunDirective>
        {
            new(RunDirectiveKind.PublishSessionCompletion,
                OperationId("publish-session", batch.Id, session.Command.SessionId),
                batch.Id,
                session.Command.SessionId,
                outcome.ChannelId,
                outcome.CommandId,
                session.Command,
                outcome,
                outcome.FailureStage),
        };
        var history = AppendHistory(state.DisplayHistory,
            new RunHistoryEntry(RunHistoryKind.SessionPublished, batch.Id, batch.Source,
                session.Command.SessionId, outcome.ChannelId, outcome.CommandId, outcome.Result, outcome.FailureStage));

        if (nextBatch.Sessions.All(candidate => candidate.Stage == RunSessionStage.Completed) &&
            !nextBatch.FinalizationGateRequested)
        {
            nextBatch = nextBatch with
            {
                Stage = RunBatchStage.Finishing,
                FinalizationGateRequested = true,
            };
            directives.Add(new RunDirective(
                RunDirectiveKind.RequestFinalizationGate,
                OperationId("finalization-gate", batch.Id),
                batch.Id,
                reason: "all-sessions-completed"));
        }

        return Accepted(state, nextBatch, state.Dedupe.WithPublishedCompletion(publicationId), directives, input, history);
    }

    private static RunTransition CompletionGateRejected(RunMachineState state, RunEvent input)
    {
        var rejected = RequireCurrentBatch(state, input, out var batch);
        if (rejected is not null) return rejected;
        if (IsClosing(batch))
            return Ignore(state, RunIgnoreReason.InvalidStage, "批次正在释放或已经释放。");
        if (batch.Find(input.SessionId) is not { } session)
            return Ignore(state, RunIgnoreReason.StaleSession, "会话不在当前批次。");
        var publicationId = OperationId("completion", batch.Id, session.Command.SessionId);
        if (state.Dedupe.ContainsPublishedCompletion(publicationId))
            return Ignore(state, RunIgnoreReason.DuplicateAction, "该会话完成已经发布。");
        if (session.Stage != RunSessionStage.CompletionRequested || session.PendingOutcome is not { } outcome)
            return Ignore(state, RunIgnoreReason.CompletionNotRequested, "没有等待决定的完成闸门。");
        if (!HasSettledTerminalFact(session, out var terminal) || !MatchesOutcome(terminal, outcome))
            return Ignore(state, RunIgnoreReason.InvalidStage, "完成闸门拒绝缺少与终态事实一致的结算证据。");

        var next = session with
        {
            Stage = RunSessionStage.CompletionRejected,
            AcceptedOutcome = null,
            PendingOutcome = null,
            RejectedOutcome = outcome,
        };
        return Accepted(state, batch.Replace(next), state.Dedupe, NoDirectives, input);
    }

    private static RunTransition FinalizationGateAccepted(RunMachineState state, RunEvent input)
    {
        var rejected = RequireCurrentBatch(state, input, out var batch);
        if (rejected is not null) return rejected;
        var publicationId = OperationId("batch", batch.Id);
        if (state.Dedupe.ContainsPublishedBatch(publicationId))
            return Ignore(state, RunIgnoreReason.DuplicateAction, "整轮结果已经发布。");
        if (!batch.FinalizationGateRequested || batch.Stage != RunBatchStage.Finishing ||
            batch.Sessions.Any(session => session.Stage != RunSessionStage.Completed))
            return Ignore(state, RunIgnoreReason.FinalizationNotReady, "并非所有会话都已完成，不能发布整轮。");
        if (batch.Finalized || batch.FinalizationRejected)
            return Ignore(state, RunIgnoreReason.GateAlreadyDecided, "整轮闸门已经决定。");

        var nextBatch = batch with { Finalized = true, Stage = RunBatchStage.Releasing };
        var history = AppendHistory(state.DisplayHistory,
            new RunHistoryEntry(RunHistoryKind.BatchPublished, batch.Id, batch.Source));
        var directive = new RunDirective(
            RunDirectiveKind.PublishBatchCompletion,
            OperationId("publish-batch", batch.Id),
            batch.Id,
            reason: "finalization-gate-accepted");
        return Accepted(state, nextBatch, state.Dedupe.WithPublishedBatch(publicationId), [directive], input, history);
    }

    private static RunTransition FinalizationGateRejected(RunMachineState state, RunEvent input)
    {
        var rejected = RequireCurrentBatch(state, input, out var batch);
        if (rejected is not null) return rejected;
        if (!batch.FinalizationGateRequested || batch.Stage != RunBatchStage.Finishing ||
            batch.Sessions.Any(session => session.Stage != RunSessionStage.Completed))
            return Ignore(state, RunIgnoreReason.FinalizationNotReady, "整轮闸门尚未请求或未满足条件。");
        if (batch.Finalized || batch.FinalizationRejected)
            return Ignore(state, RunIgnoreReason.GateAlreadyDecided, "整轮闸门已经决定。");

        var nextBatch = batch with { FinalizationRejected = true };
        return Accepted(state, nextBatch, state.Dedupe, NoDirectives, input);
    }

    private static RunTransition ReleaseRequested(RunMachineState state, RunEvent input)
    {
        var rejected = RequireCurrentBatch(state, input, out var batch);
        if (rejected is not null) return rejected;
        if (batch.ReleaseIssued)
            return Ignore(state, RunIgnoreReason.DuplicateAction, "释放指令已经发出。");
        var rejecting = batch.FinalizationRejected ||
            batch.Sessions.Any(session => session.Stage == RunSessionStage.CompletionRejected);
        var abandoning = string.Equals(input.Reason, "abandon", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(input.Reason, "abandoned", StringComparison.OrdinalIgnoreCase);
        if (!batch.Finalized && !rejecting && !abandoning)
            return Ignore(state, RunIgnoreReason.ReleaseNotReady, "整轮结果尚未获准发布。");
        if (batch.Finalized && batch.Stage != RunBatchStage.Releasing)
            return Ignore(state, RunIgnoreReason.ReleaseNotReady, "已发布批次不在释放阶段。");

        var nextBatch = batch with { ReleaseIssued = true, Stage = RunBatchStage.Releasing };
        var directive = new RunDirective(
            RunDirectiveKind.ReleaseBatch,
            OperationId("release", batch.Id),
            batch.Id,
            reason: batch.Finalized ? "release-requested" : rejecting ? "rejected" : "abandoned");
        return Accepted(state, nextBatch, state.Dedupe, [directive], input);
    }

    private static RunTransition ReleaseAcknowledged(RunMachineState state, RunEvent input)
    {
        var rejected = RequireCurrentBatch(state, input, out var batch);
        if (rejected is not null) return rejected;
        if (!batch.ReleaseIssued || batch.Stage != RunBatchStage.Releasing)
            return Ignore(state, RunIgnoreReason.ReleaseNotReady, "释放指令尚未发出或尚未确认。");

        var nextBatch = batch with { Stage = RunBatchStage.Released };
        var dedupe = state.Dedupe.WithReleasedBatch(batch.Id);
        var history = AppendHistory(state.DisplayHistory,
            new RunHistoryEntry(RunHistoryKind.BatchReleased, batch.Id, batch.Source));
        return Accepted(state, nextBatch, dedupe, NoDirectives, input, history);
    }

    private static RunSessionState IssueWrite(RunBatchState batch, RunSessionState session, List<RunDirective> directives)
    {
        if (session.WriteIssued || !CanWrite(session.Command)) return session;
        var next = session with { Stage = RunSessionStage.Writing, WriteIssued = true };
        directives.Add(new RunDirective(
            RunDirectiveKind.WriteCommand,
            OperationId("write", batch.Id, session.Command.SessionId),
            batch.Id,
            session.Command.SessionId,
            session.Command.ChannelId,
            session.Command.CommandId,
            session.Command,
            reason: "session-ready"));
        return next;
    }

    private static RunDirective StopDirective(
        RunBatchState batch,
        RunSessionState session,
        RunDirectiveKind kind,
        int version,
        string? reason) =>
        new(kind,
            OperationId(kind == RunDirectiveKind.RequestStop ? "stop" : "resend-stop",
                batch.Id, session.Command.SessionId, version.ToString(CultureInfo.InvariantCulture)),
            batch.Id,
            session.Command.SessionId,
            session.Command.ChannelId,
            session.Command.CommandId,
            session.Command,
            reason: reason);

    private static RunTransition? RequireCurrentBatch(
        RunMachineState state,
        RunEvent input,
        out RunBatchState batch)
    {
        batch = null!;
        if (state.ActiveBatch is not { } active)
            return Ignore(state, RunIgnoreReason.NoActiveBatch, "没有活动批次。");
        if (string.IsNullOrWhiteSpace(input.BatchId) ||
            !string.Equals(input.BatchId, active.Id, StringComparison.Ordinal))
            return Ignore(state, RunIgnoreReason.StaleBatch, "事件不属于当前活动批次。");
        batch = active;
        return null;
    }

    private static bool IsClosing(RunBatchState batch) =>
        batch.ReleaseIssued || batch.Stage is RunBatchStage.Releasing or RunBatchStage.Released;

    private static bool HasSettledTerminalFact(RunSessionState session, out RunFact terminal)
    {
        terminal = null!;
        if (session.TerminalFact is not { } fact || !fact.State.Settled ||
            !Equals(fact.State, session.Attempt) ||
            fact.State.Execution is not (DispatchExecutionResult.Succeeded or
                DispatchExecutionResult.Failed or DispatchExecutionResult.Stopped) ||
            fact.Kind is not (DispatchFactKind.PreparationFailed or DispatchFactKind.WriteFailed or
                DispatchFactKind.Rejected or DispatchFactKind.Completed or DispatchFactKind.StopObserved))
            return false;
        if (!string.Equals(fact.BatchId, session.Command.BatchId, StringComparison.Ordinal) ||
            !string.Equals(fact.ChannelId, session.Command.ChannelId, StringComparison.Ordinal) ||
            !string.Equals(fact.SessionId, session.Command.SessionId, StringComparison.Ordinal) ||
            !string.Equals(fact.CommandId, session.Command.CommandId, StringComparison.Ordinal))
            return false;
        terminal = fact;
        return true;
    }

    private static bool IsSettledPreparationFailureBeforeWrite(RunSessionState session)
    {
        return !session.WriteIssued &&
            session.TerminalFact is { Kind: DispatchFactKind.PreparationFailed } &&
            HasSettledTerminalFact(session, out _);
    }

    private static bool MatchesOutcome(RunFact terminal, RunOutcome outcome) =>
        outcome.Settled &&
        outcome.Result == terminal.State.Execution &&
        string.Equals(outcome.BatchId, terminal.BatchId, StringComparison.Ordinal) &&
        string.Equals(outcome.ChannelId, terminal.ChannelId, StringComparison.Ordinal) &&
        string.Equals(outcome.SessionId, terminal.SessionId, StringComparison.Ordinal) &&
        string.Equals(outcome.CommandId, terminal.CommandId, StringComparison.Ordinal);

    private static RunBatchState AdvancePreparation(RunBatchState batch)
    {
        if (batch.Stage != RunBatchStage.Preparing) return batch;
        return batch.Sessions.All(session => session.Stage != RunSessionStage.Planned)
            ? batch with { Stage = RunBatchStage.Running }
            : batch;
    }

    private static bool CanWrite(RunCommandRequest command) =>
        !command.IsRemote || !string.IsNullOrWhiteSpace(command.CommandId);

    private static DispatchAttemptState InitialAttempt(string batchId, RunCommandRequest command) =>
        DispatchAttemptState.Initial(new DispatchAttemptIdentity(
            batchId,
            command.ChannelId,
            command.SessionId,
            command.CommandId ?? string.Empty));

    private static DispatchAttemptState RebindAttempt(DispatchAttemptState attempt, RunCommandRequest command)
    {
        if (attempt.Identity.HasCommand || string.IsNullOrWhiteSpace(command.CommandId)) return attempt;
        return attempt with { Identity = attempt.Identity with { CommandId = command.CommandId } };
    }

    private static IReadOnlyList<RunHistoryEntry> AppendHistory(
        IReadOnlyList<RunHistoryEntry> history,
        RunHistoryEntry entry)
    {
        var copy = new List<RunHistoryEntry>(history) { entry };
        if (copy.Count > RetainedHistory) copy.RemoveRange(0, copy.Count - RetainedHistory);
        return Array.AsReadOnly(copy.ToArray());
    }

    private static RunTransition Accepted(
        RunMachineState previous,
        RunBatchState? active,
        RunDedupeState dedupe,
        IReadOnlyList<RunDirective> directives,
        RunEvent input,
        IReadOnlyList<RunHistoryEntry>? history = null,
        string? diagnostic = null) =>
        new(new RunMachineState(active, history ?? previous.DisplayHistory, AddEvent(dedupe, input)),
            directives, RunIgnoreReason.None, diagnostic);

    private static RunDedupeState AddEvent(RunDedupeState dedupe, RunEvent input) =>
        input.EventId is { } eventId ? dedupe.WithEvent(eventId) : dedupe;

    private static RunTransition Ignore(RunMachineState state, RunIgnoreReason reason, string diagnostic) =>
        new(state, NoDirectives, reason, diagnostic);

    private static string OperationId(string action, params string?[] parts)
    {
        var builder = new StringBuilder(action);
        foreach (var part in parts)
        {
            builder.Append(':');
            if (part is null)
            {
                builder.Append("-1:");
                continue;
            }
            builder.Append(part.Length).Append(':').Append(part);
        }
        return builder.ToString();
    }

    private static string FactKey(RunFact fact)
    {
        var builder = new StringBuilder();
        Append(builder, fact.BatchId);
        Append(builder, fact.ChannelId);
        Append(builder, fact.SessionId);
        Append(builder, fact.CommandId);
        Append(builder, ((int)fact.Kind).ToString(CultureInfo.InvariantCulture));
        Append(builder, fact.EventSequence.ToString(CultureInfo.InvariantCulture));
        Append(builder, fact.Input.FailureStage);
        Append(builder, fact.Input.MayHaveBeenWritten ? "1" : "0");
        Append(builder, ((int)fact.Input.Result).ToString(CultureInfo.InvariantCulture));
        Append(builder, ((int)fact.Previous.Delivery).ToString(CultureInfo.InvariantCulture));
        Append(builder, ((int)fact.Previous.Execution).ToString(CultureInfo.InvariantCulture));
        Append(builder, fact.Previous.HasExecutionEvidence ? "1" : "0");
        Append(builder, fact.Previous.StopRequested ? "1" : "0");
        Append(builder, fact.Previous.StopAcknowledged ? "1" : "0");
        Append(builder, fact.Previous.Settled ? "1" : "0");
        Append(builder, fact.Previous.LastEventSequence.ToString(CultureInfo.InvariantCulture));
        Append(builder, fact.Previous.FailureStage);
        Append(builder, ((int)fact.State.Delivery).ToString(CultureInfo.InvariantCulture));
        Append(builder, ((int)fact.State.Execution).ToString(CultureInfo.InvariantCulture));
        Append(builder, fact.State.HasExecutionEvidence ? "1" : "0");
        Append(builder, fact.State.StopRequested ? "1" : "0");
        Append(builder, fact.State.StopAcknowledged ? "1" : "0");
        Append(builder, fact.State.Settled ? "1" : "0");
        Append(builder, fact.State.LastEventSequence.ToString(CultureInfo.InvariantCulture));
        Append(builder, fact.State.FailureStage);
        return builder.ToString();
    }

    private static void Append(StringBuilder builder, string? value)
    {
        if (value is null)
        {
            builder.Append("-1:");
            return;
        }
        builder.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
    }
}
