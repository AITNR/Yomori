using System;

namespace Yomori.Domain.Runs;

/// <summary>纯运行协调器接受的外部意图或观察结果。</summary>
public enum RunEventKind
{
    Start,
    BindCommand,
    SessionPrepared,
    ReportFact,
    StopRequested,
    StopRetryRequested,
    RequestCompletion,
    CompletionGateAccepted,
    CompletionGateRejected,
    FinalizationGateAccepted,
    FinalizationGateRejected,
    ReleaseRequested,
    ReleaseAcknowledged,
}

/// <summary>
/// 一次不可变的协调器输入。事件只携带身份、事实和宿主决定，不携带待执行动作。
/// </summary>
public sealed record RunEvent
{
    public RunEvent(
        RunEventKind kind,
        string? eventId = null,
        string? batchId = null,
        string? sessionId = null,
        string? scope = null,
        string? commandId = null,
        string? reason = null,
        RunPlanSnapshot? plan = null,
        RunFact? fact = null,
        RunOutcome? outcome = null,
        bool cancelled = false)
    {
        Kind = kind;
        EventId = string.IsNullOrWhiteSpace(eventId) ? null : eventId;
        BatchId = string.IsNullOrWhiteSpace(batchId) ? null : batchId;
        SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
        Scope = string.IsNullOrWhiteSpace(scope) ? null : scope;
        CommandId = string.IsNullOrWhiteSpace(commandId) ? null : commandId;
        Reason = string.IsNullOrWhiteSpace(reason) ? null : reason;
        Plan = plan;
        Fact = fact;
        Outcome = outcome;
        Cancelled = cancelled;
    }

    public RunEventKind Kind { get; }
    public string? EventId { get; }
    public string? BatchId { get; }
    public string? SessionId { get; }
    public string? Scope { get; }
    public string? CommandId { get; }
    public string? Reason { get; }
    public RunPlanSnapshot? Plan { get; }
    public RunFact? Fact { get; }
    public RunOutcome? Outcome { get; }
    public bool Cancelled { get; }

    public static RunEvent Start(RunPlanSnapshot? plan, string? eventId = null, bool cancelled = false) =>
        new(RunEventKind.Start, eventId: eventId, batchId: plan?.BatchId, plan: plan, cancelled: cancelled);

    public static RunEvent BindCommand(
        string? batchId,
        string? sessionId,
        string? commandId,
        string? eventId = null) =>
        new(RunEventKind.BindCommand, eventId: eventId, batchId: batchId, sessionId: sessionId, commandId: commandId);

    public static RunEvent SessionPrepared(string? batchId, string? sessionId, string? eventId = null) =>
        new(RunEventKind.SessionPrepared, eventId: eventId, batchId: batchId, sessionId: sessionId);

    public static RunEvent ReportFact(RunFact? fact, string? eventId = null) =>
        new(RunEventKind.ReportFact, eventId: eventId, batchId: fact?.BatchId, fact: fact);

    public static RunEvent Stop(
        string? batchId,
        string? scope,
        string? reason = null,
        string? eventId = null) =>
        new(RunEventKind.StopRequested, eventId: eventId, batchId: batchId, scope: scope, reason: reason);

    public static RunEvent RetryStop(
        string? batchId,
        string? sessionId,
        string? reason = null,
        string? eventId = null) =>
        new(RunEventKind.StopRetryRequested, eventId: eventId, batchId: batchId, sessionId: sessionId, reason: reason);

    public static RunEvent RequestCompletion(RunOutcome? outcome, string? eventId = null) =>
        new(RunEventKind.RequestCompletion, eventId: eventId, batchId: outcome?.BatchId, outcome: outcome);

    public static RunEvent CompletionGateAccepted(
        string? batchId,
        string? sessionId,
        string? eventId = null) =>
        new(RunEventKind.CompletionGateAccepted, eventId: eventId, batchId: batchId, sessionId: sessionId);

    public static RunEvent CompletionGateRejected(
        string? batchId,
        string? sessionId,
        string? eventId = null) =>
        new(RunEventKind.CompletionGateRejected, eventId: eventId, batchId: batchId, sessionId: sessionId);

    public static RunEvent FinalizationGateAccepted(string? batchId, string? eventId = null) =>
        new(RunEventKind.FinalizationGateAccepted, eventId: eventId, batchId: batchId);

    public static RunEvent FinalizationGateRejected(string? batchId, string? eventId = null) =>
        new(RunEventKind.FinalizationGateRejected, eventId: eventId, batchId: batchId);

    public static RunEvent ReleaseRequested(
        string? batchId,
        string? reason = null,
        string? eventId = null) =>
        new(RunEventKind.ReleaseRequested, eventId: eventId, batchId: batchId, reason: reason);

    public static RunEvent ReleaseAcknowledged(string? batchId, string? eventId = null) =>
        new(RunEventKind.ReleaseAcknowledged, eventId: eventId, batchId: batchId);
}
