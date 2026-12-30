using System;
using System.Collections.Generic;

namespace Yomori.Domain.Runs;

/// <summary>一次派发尝试的稳定身份。CommandId 允许在登记阶段为空。</summary>
public sealed record DispatchAttemptIdentity(
    string BatchId,
    string ChannelId,
    string SessionId,
    string CommandId)
{
    public bool HasOwner => !string.IsNullOrWhiteSpace(BatchId) &&
        !string.IsNullOrWhiteSpace(ChannelId) &&
        !string.IsNullOrWhiteSpace(SessionId);

    public bool HasCommand => !string.IsNullOrWhiteSpace(CommandId);
}

/// <summary>控制器目前掌握的送达证据。注册或占用不代表指令已经写出。</summary>
public enum DispatchDeliveryEvidence
{
    None,
    Registered,
    MayHaveBeenWritten,
    Unknown,
    Accepted,
    Rejected,
}

/// <summary>当前尝试能够证明的执行结果。</summary>
public enum DispatchExecutionResult
{
    NotStarted,
    Running,
    Succeeded,
    Failed,
    Stopped,
    Unknown,
}

/// <summary>外部观察到的事实种类。事实只描述观察结果，不执行任何副作用。</summary>
public enum DispatchFactKind
{
    Registered,
    PreparationFailed,
    WriteStarted,
    WriteFailed,
    Acknowledged,
    Rejected,
    Progress,
    TaskEvent,
    Completed,
    TimedOut,
    StopRequested,
    StopObserved,
    StopAcknowledged,
}

/// <summary>事实被忽略的原因，供诊断和纯逻辑断言使用。</summary>
public enum DispatchIgnoreReason
{
    None,
    UnownedEvent,
    ReplacedSession,
    StaleCommand,
    DuplicateEvent,
    OutOfOrderEvent,
    DuplicateTerminal,
    ConflictingExecutionEvidence,
    ConflictingDeliveryEvidence,
}

/// <summary>推演结果允许调用方考虑的下一步。第一阶段只返回，不执行。</summary>
public enum DispatchNextAction
{
    Observe,
    AwaitAcknowledgement,
    AwaitProgress,
    AwaitCompletion,
    ObserveTimeout,
    Settle,
}

/// <summary>不可变的派发尝试状态。</summary>
public sealed record DispatchAttemptState(
    DispatchAttemptIdentity Identity,
    DispatchDeliveryEvidence Delivery,
    DispatchExecutionResult Execution,
    bool HasExecutionEvidence,
    bool StopRequested,
    bool Settled,
    long LastEventSequence,
    string? FailureStage)
{
    public bool IsTerminal => Settled;

    /// <summary>代理已确认停止请求，尚不能据此判定命令已经停止。</summary>
    public bool StopAcknowledged { get; init; }

    public static DispatchAttemptState Initial(DispatchAttemptIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return new DispatchAttemptState(identity, DispatchDeliveryEvidence.None,
            DispatchExecutionResult.NotStarted, false, false, false, 0, null);
    }
}

/// <summary>一个已过滤的运行事实。Identity 为空或不完整时不能归属任何尝试。</summary>
public sealed record DispatchAttemptFact(
    DispatchFactKind Kind,
    DispatchAttemptIdentity? Identity,
    long EventSequence = 0,
    DispatchExecutionResult Result = DispatchExecutionResult.Unknown,
    bool MayHaveBeenWritten = false,
    string? FailureStage = null);

/// <summary>Decide 的纯结果，包含状态、忽略原因和待执行动作。</summary>
public sealed record DispatchDecision(
    DispatchAttemptState State,
    DispatchIgnoreReason IgnoreReason,
    IReadOnlyList<DispatchNextAction> Actions,
    string? Diagnostic)
{
    public bool Ignored => IgnoreReason != DispatchIgnoreReason.None;
}

/// <summary>运行规则的只读推演器。不会写文件、发命令、通知或修改传入状态。</summary>
public static class DispatchAttempt
{
    private static readonly IReadOnlyList<DispatchNextAction> NoActions =
        Array.Empty<DispatchNextAction>();

    public static DispatchDecision Decide(DispatchAttemptState? previous, DispatchAttemptFact fact)
    {
        ArgumentNullException.ThrowIfNull(fact);

        var state = previous ?? DispatchAttemptState.Initial(
            fact.Identity ?? new DispatchAttemptIdentity(string.Empty, string.Empty, string.Empty, string.Empty));
        var identity = fact.Identity;
        if (identity is null || !identity.HasOwner)
            return Ignored(state, DispatchIgnoreReason.UnownedEvent, "事实没有完整批次、通道和会话归属。");

        var identityReason = IdentityMismatch(state.Identity, identity);
        if (identityReason is not DispatchIgnoreReason.None)
            return Ignored(state, identityReason, "事实身份与当前尝试不一致。");

        if (!identity.HasCommand && fact.Kind is not (DispatchFactKind.Registered or
            DispatchFactKind.PreparationFailed or DispatchFactKind.StopRequested))
            return Ignored(state, DispatchIgnoreReason.UnownedEvent, "指令事实缺少命令归属。");

        if (state.Settled)
            return Ignored(state, DispatchIgnoreReason.DuplicateTerminal, "尝试已经结算，迟到事实不再改写终态。");

        // 0 表示无序号快照。完成快照可以与同一拍最后一条任务事件共享序号。
        if (fact.EventSequence != 0 && fact.EventSequence < state.LastEventSequence)
            return Ignored(state, DispatchIgnoreReason.OutOfOrderEvent, "事件序号落后于当前游标。");
        if (fact.EventSequence > 0 && fact.EventSequence == state.LastEventSequence &&
            fact.Kind is not (DispatchFactKind.Completed or DispatchFactKind.StopObserved))
            return Ignored(state, DispatchIgnoreReason.DuplicateEvent, "事件序号已经消费。");

        var nextIdentity = state.Identity.HasOwner && state.Identity.HasCommand ? state.Identity : identity;
        var nextSequence = Math.Max(state.LastEventSequence, fact.EventSequence);
        var next = state with { Identity = nextIdentity, LastEventSequence = nextSequence };
        var actions = NoActions;

        switch (fact.Kind)
        {
            case DispatchFactKind.Registered:
                next = next with
                {
                    Delivery = state.Delivery == DispatchDeliveryEvidence.None
                        ? DispatchDeliveryEvidence.Registered
                        : state.Delivery,
                };
                actions = [DispatchNextAction.Observe];
                break;

            case DispatchFactKind.PreparationFailed:
                if (fact.MayHaveBeenWritten || state.Delivery is DispatchDeliveryEvidence.MayHaveBeenWritten or
                    DispatchDeliveryEvidence.Unknown or DispatchDeliveryEvidence.Accepted)
                    return Ignored(state, DispatchIgnoreReason.ConflictingDeliveryEvidence,
                        "已有可能写出或已接收证据，准备失败不能改写送达结论。");
                if (state.HasExecutionEvidence)
                    return Ignored(state, DispatchIgnoreReason.ConflictingExecutionEvidence,
                        "已有执行证据，准备失败不能覆盖执行结果。");
                // 写出前只有主控明确报告的停止结果可以结算为停止，不能从停止请求或回执推断。
                next = next with
                {
                    Delivery = DispatchDeliveryEvidence.None,
                    Execution = fact.Result == DispatchExecutionResult.Stopped
                        ? DispatchExecutionResult.Stopped : DispatchExecutionResult.Failed,
                    FailureStage = fact.FailureStage ?? "preparation",
                    Settled = true,
                };
                actions = [DispatchNextAction.Settle];
                break;

            case DispatchFactKind.WriteStarted:
                if (state.Delivery == DispatchDeliveryEvidence.MayHaveBeenWritten)
                    return Ignored(state, DispatchIgnoreReason.DuplicateEvent, "写入已开始。");
                if (state.Delivery is DispatchDeliveryEvidence.Unknown or DispatchDeliveryEvidence.Accepted ||
                    state.HasExecutionEvidence)
                    return Ignored(state, DispatchIgnoreReason.ConflictingDeliveryEvidence,
                        "迟到的写入开始不能覆盖已有送达或执行证据。");
                next = next with { Delivery = DispatchDeliveryEvidence.MayHaveBeenWritten };
                actions = [DispatchNextAction.AwaitAcknowledgement];
                break;

            case DispatchFactKind.WriteFailed:
            case DispatchFactKind.TimedOut:
                if (state.HasExecutionEvidence)
                    return Ignored(state, DispatchIgnoreReason.ConflictingExecutionEvidence,
                        "已有执行证据，迟到的写入失败或回执超时不能覆盖进度。");
                if (state.Delivery == DispatchDeliveryEvidence.Accepted)
                    return Ignored(state, DispatchIgnoreReason.ConflictingDeliveryEvidence,
                        "肯定回执已经证明接收，迟到的写入失败或回执超时不能降级送达证据。");
                var uncertainDelivery = fact.MayHaveBeenWritten ||
                    state.Delivery is DispatchDeliveryEvidence.MayHaveBeenWritten or DispatchDeliveryEvidence.Unknown;
                // 只有明确尚未写出的失败可以结束准备阶段。回执超时本身不证明执行终态。
                if (uncertainDelivery || fact.Kind == DispatchFactKind.TimedOut)
                {
                    next = next with
                    {
                        Delivery = uncertainDelivery ? DispatchDeliveryEvidence.Unknown : state.Delivery,
                        Execution = uncertainDelivery ? DispatchExecutionResult.Unknown : state.Execution,
                        FailureStage = fact.FailureStage ?? (fact.Kind == DispatchFactKind.TimedOut ? "timeout" : "write"),
                    };
                    actions = [DispatchNextAction.ObserveTimeout];
                }
                else
                {
                    next = next with
                    {
                        Delivery = DispatchDeliveryEvidence.None,
                        Execution = DispatchExecutionResult.Failed,
                        FailureStage = fact.FailureStage ?? "write",
                        Settled = true,
                    };
                    actions = [DispatchNextAction.Settle];
                }
                break;

            case DispatchFactKind.Acknowledged:
                if (state.Delivery == DispatchDeliveryEvidence.Accepted)
                    return Ignored(state, DispatchIgnoreReason.DuplicateEvent, "已收到肯定回执。");
                next = next with
                {
                    Delivery = DispatchDeliveryEvidence.Accepted,
                    Execution = state.HasExecutionEvidence ? state.Execution : DispatchExecutionResult.NotStarted,
                };
                actions = state.HasExecutionEvidence || state.StopRequested
                    ? [DispatchNextAction.AwaitCompletion]
                    : [DispatchNextAction.AwaitProgress];
                break;

            case DispatchFactKind.Rejected:
                if (state.HasExecutionEvidence)
                    return Ignored(state, DispatchIgnoreReason.ConflictingExecutionEvidence,
                        "已有进度或任务事件，迟到的拒绝回执不能覆盖执行证据。");
                if (state.Delivery == DispatchDeliveryEvidence.Accepted)
                    return Ignored(state, DispatchIgnoreReason.ConflictingDeliveryEvidence,
                        "已收到肯定回执，迟到的拒绝回执不能覆盖送达证据。");
                next = next with
                {
                    Delivery = DispatchDeliveryEvidence.Rejected,
                    Execution = DispatchExecutionResult.Failed,
                    FailureStage = fact.FailureStage ?? "ack-rejected",
                    Settled = true,
                };
                actions = [DispatchNextAction.Settle];
                break;

            case DispatchFactKind.Progress:
            case DispatchFactKind.TaskEvent:
                // 单个任务的结果只证明通道在运行，通道完成由独立快照报告。
                next = WithExecutionEvidence(next, DispatchExecutionResult.Running);
                actions = [DispatchNextAction.AwaitCompletion];
                break;

            case DispatchFactKind.Completed:
                next = WithCompletion(next, fact.Result, fact.FailureStage);
                actions = [DispatchNextAction.Settle];
                break;

            case DispatchFactKind.StopRequested:
            case DispatchFactKind.StopAcknowledged:
                next = next with
                {
                    StopRequested = true,
                    StopAcknowledged = state.StopAcknowledged || fact.Kind == DispatchFactKind.StopAcknowledged,
                };
                actions = [DispatchNextAction.AwaitCompletion];
                break;

            case DispatchFactKind.StopObserved:
                next = WithCompletion(next with { StopRequested = true },
                    DispatchExecutionResult.Stopped, fact.FailureStage ?? "stopped");
                actions = [DispatchNextAction.Settle];
                break;

            default:
                return Ignored(state, DispatchIgnoreReason.UnownedEvent, "未知事实类型未被接受。");
        }

        if (next == state && fact.EventSequence == 0)
            return Ignored(state, DispatchIgnoreReason.DuplicateEvent, "事实没有带来新的状态变化。");

        return new DispatchDecision(next, DispatchIgnoreReason.None, actions, null);
    }

    private static DispatchDecision Ignored(DispatchAttemptState state, DispatchIgnoreReason reason, string diagnostic) =>
        new(state, reason, NoActions, diagnostic);

    private static DispatchIgnoreReason IdentityMismatch(DispatchAttemptIdentity previous, DispatchAttemptIdentity current)
    {
        if (!previous.HasOwner) return DispatchIgnoreReason.None;
        if (!string.Equals(previous.BatchId, current.BatchId, StringComparison.Ordinal) ||
            !string.Equals(previous.ChannelId, current.ChannelId, StringComparison.Ordinal))
            return DispatchIgnoreReason.UnownedEvent;
        if (!string.Equals(previous.SessionId, current.SessionId, StringComparison.Ordinal))
            return DispatchIgnoreReason.ReplacedSession;
        if (previous.HasCommand && !string.Equals(previous.CommandId, current.CommandId, StringComparison.Ordinal))
            return DispatchIgnoreReason.StaleCommand;
        return DispatchIgnoreReason.None;
    }

    private static DispatchAttemptState WithExecutionEvidence(DispatchAttemptState state, DispatchExecutionResult execution) =>
        state with
        {
            Delivery = state.Delivery == DispatchDeliveryEvidence.Accepted
                ? state.Delivery
                : DispatchDeliveryEvidence.Unknown,
            Execution = execution,
            HasExecutionEvidence = true,
        };

    private static DispatchAttemptState WithCompletion(DispatchAttemptState state, DispatchExecutionResult result, string? failureStage)
    {
        var terminal = result is DispatchExecutionResult.Succeeded or DispatchExecutionResult.Failed or
            DispatchExecutionResult.Stopped ? result : DispatchExecutionResult.Unknown;
        return WithExecutionEvidence(state, terminal) with
        {
            Settled = true,
            FailureStage = failureStage ?? state.FailureStage,
        };
    }
}

/// <summary>RunBatch 到领域状态的窄适配输入，不包含会话对象或外部协议。</summary>
public sealed record RunBatchAttemptSnapshot(
    string BatchId,
    string ChannelId,
    string SessionId,
    string? CommandId,
    string? Phase,
    bool StopRequested,
    bool CompletionReported);

public static class DispatchAttemptAdapter
{
    public static DispatchAttemptState FromRunBatch(RunBatchAttemptSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var identity = new DispatchAttemptIdentity(snapshot.BatchId ?? string.Empty,
            snapshot.ChannelId ?? string.Empty, snapshot.SessionId ?? string.Empty, snapshot.CommandId ?? string.Empty);
        var phase = (snapshot.Phase ?? string.Empty).Trim().ToLowerInvariant();
        var execution = phase switch
        {
            "running" or "stopping" => DispatchExecutionResult.Running,
            "done" => DispatchExecutionResult.Succeeded,
            "error" => DispatchExecutionResult.Failed,
            "stopped" => DispatchExecutionResult.Stopped,
            _ => snapshot.CompletionReported ? DispatchExecutionResult.Unknown : DispatchExecutionResult.NotStarted,
        };
        // 会话快照只记录跟踪的命令，不包含回执。肯定回执只能由 Acknowledged 事实提供。
        var evidence = identity.HasCommand || snapshot.CompletionReported
            ? DispatchDeliveryEvidence.Unknown
            : DispatchDeliveryEvidence.Registered;
        var hasEvidence = execution is not (DispatchExecutionResult.NotStarted or DispatchExecutionResult.Unknown);
        return new DispatchAttemptState(identity, evidence, execution, hasEvidence,
            snapshot.StopRequested, snapshot.CompletionReported, 0, null);
    }
}
