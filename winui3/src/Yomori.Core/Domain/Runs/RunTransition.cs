using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace Yomori.Domain.Runs;

/// <summary>批次从准备到释放的阶段。</summary>
public enum RunBatchStage
{
    Preparing,
    Running,
    Finishing,
    Releasing,
    Released,
}

/// <summary>单个会话实例在批次内的阶段。停止意图与终态分开保存。</summary>
public enum RunSessionStage
{
    Planned,
    Ready,
    Writing,
    Running,
    Stopping,
    AwaitingCompletion,
    CompletionRequested,
    Completed,
    CompletionRejected,
}

/// <summary>状态机忽略一次输入的原因。</summary>
public enum RunIgnoreReason
{
    None,
    Empty,
    Cancelled,
    ActiveBatchConflict,
    DuplicateBatch,
    NoActiveBatch,
    UnknownSession,
    InvalidCommand,
    CommandConflict,
    CommandNotBound,
    InvalidStage,
    DuplicateEvent,
    DuplicateFact,
    StaleBatch,
    StaleSession,
    StaleCommand,
    OutOfOrderFact,
    CompletionNotRequested,
    GateAlreadyDecided,
    FinalizationNotReady,
    ReleaseNotReady,
    DuplicateAction,
    InvalidFact,
}

/// <summary>展示历史中的一条可见记录，不承担防重职责。</summary>
public enum RunHistoryKind
{
    SessionPublished,
    BatchPublished,
    BatchReleased,
}

/// <summary>去重标识单独保留；展示历史被裁剪后，旧标识仍然有效。</summary>
public sealed record RunDedupeState
{
    public RunDedupeState(
        IEnumerable<string>? eventIds = null,
        IEnumerable<string>? batchIds = null,
        IEnumerable<string>? factKeys = null,
        IEnumerable<string>? publishedCompletionIds = null,
        IEnumerable<string>? publishedBatchIds = null,
        IEnumerable<string>? releasedBatchIds = null)
    {
        EventIds = Normalize(eventIds);
        BatchIds = Normalize(batchIds);
        FactKeys = Normalize(factKeys);
        PublishedCompletionIds = Normalize(publishedCompletionIds);
        PublishedBatchIds = Normalize(publishedBatchIds);
        ReleasedBatchIds = Normalize(releasedBatchIds);
    }

    public static RunDedupeState Empty { get; } = new();

    public IReadOnlyList<string> EventIds { get; }
    public IReadOnlyList<string> BatchIds { get; }
    public IReadOnlyList<string> FactKeys { get; }
    public IReadOnlyList<string> PublishedCompletionIds { get; }
    public IReadOnlyList<string> PublishedBatchIds { get; }
    public IReadOnlyList<string> ReleasedBatchIds { get; }

    public bool ContainsEvent(string? value) => Contains(EventIds, value);
    public bool ContainsBatch(string? value) => Contains(BatchIds, value);
    public bool ContainsFact(string? value) => Contains(FactKeys, value);
    public bool ContainsPublishedCompletion(string? value) => Contains(PublishedCompletionIds, value);
    public bool ContainsPublishedBatch(string? value) => Contains(PublishedBatchIds, value);
    public bool ContainsReleasedBatch(string? value) => Contains(ReleasedBatchIds, value);

    public RunDedupeState WithEvent(string value) =>
        new(Add(EventIds, value), BatchIds, FactKeys, PublishedCompletionIds, PublishedBatchIds, ReleasedBatchIds);

    public RunDedupeState WithBatch(string value) =>
        new(EventIds, Add(BatchIds, value), FactKeys, PublishedCompletionIds, PublishedBatchIds, ReleasedBatchIds);

    public RunDedupeState WithFact(string value) =>
        new(EventIds, BatchIds, Add(FactKeys, value), PublishedCompletionIds, PublishedBatchIds, ReleasedBatchIds);

    public RunDedupeState WithPublishedCompletion(string value) =>
        new(EventIds, BatchIds, FactKeys, Add(PublishedCompletionIds, value), PublishedBatchIds, ReleasedBatchIds);

    public RunDedupeState WithPublishedBatch(string value) =>
        new(EventIds, BatchIds, FactKeys, PublishedCompletionIds, Add(PublishedBatchIds, value), ReleasedBatchIds);

    public RunDedupeState WithReleasedBatch(string value) =>
        new(EventIds, BatchIds, FactKeys, PublishedCompletionIds, PublishedBatchIds, Add(ReleasedBatchIds, value));

    private static IReadOnlyList<string> Normalize(IEnumerable<string>? values)
    {
        if (values is null) return Array.Empty<string>();
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value)) unique.Add(value);
        }
        if (unique.Count == 0) return Array.Empty<string>();
        var array = unique.ToArray();
        Array.Sort(array, StringComparer.Ordinal);
        return Array.AsReadOnly(array);
    }

    private static IReadOnlyList<string> Add(IReadOnlyList<string> values, string value)
    {
        if (Contains(values, value)) return values;
        var copy = new string[values.Count + 1];
        for (var index = 0; index < values.Count; index++) copy[index] = values[index];
        copy[^1] = value;
        Array.Sort(copy, StringComparer.Ordinal);
        return Array.AsReadOnly(copy);
    }

    private static bool Contains(IReadOnlyList<string> values, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        for (var index = 0; index < values.Count; index++)
        {
            if (string.Equals(values[index], value, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}

/// <summary>展示用的完成记录，不参与防重。</summary>
public sealed record RunHistoryEntry
{
    public RunHistoryEntry(
        RunHistoryKind kind,
        string batchId,
        string source,
        string? sessionId = null,
        string? channelId = null,
        string? commandId = null,
        DispatchExecutionResult? result = null,
        string? failureStage = null)
    {
        if (string.IsNullOrWhiteSpace(batchId))
            throw new ArgumentException("历史记录批次号不能为空。", nameof(batchId));
        if (string.IsNullOrWhiteSpace(source))
            throw new ArgumentException("历史记录来源不能为空。", nameof(source));

        Kind = kind;
        BatchId = batchId;
        Source = source;
        SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
        ChannelId = string.IsNullOrWhiteSpace(channelId) ? null : channelId;
        CommandId = string.IsNullOrWhiteSpace(commandId) ? null : commandId;
        Result = result;
        FailureStage = string.IsNullOrWhiteSpace(failureStage) ? null : failureStage;
    }

    public RunHistoryKind Kind { get; }
    public string BatchId { get; }
    public string Source { get; }
    public string? SessionId { get; }
    public string? ChannelId { get; }
    public string? CommandId { get; }
    public DispatchExecutionResult? Result { get; }
    public string? FailureStage { get; }
}

/// <summary>单个已预留会话槽位的不可变状态。</summary>
public sealed record RunSessionState
{
    public RunSessionState(RunCommandRequest command, DispatchAttemptState attempt)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(attempt);
        Command = command;
        Attempt = attempt;
    }

    public RunCommandRequest Command { get; internal init; }
    public DispatchAttemptState Attempt { get; internal init; }
    public RunSessionStage Stage { get; internal init; } = RunSessionStage.Planned;
    public bool Prepared { get; internal init; }
    public bool WriteIssued { get; internal init; }
    public string? StopReason { get; internal init; }
    public int StopVersion { get; internal init; }
    public bool CompletionGateRequested { get; internal init; }
    public RunFact? TerminalFact { get; internal init; }
    public RunOutcome? PendingOutcome { get; internal init; }
    public RunOutcome? AcceptedOutcome { get; internal init; }
    public RunOutcome? RejectedOutcome { get; internal init; }

    public bool HasStopIntent => !string.IsNullOrWhiteSpace(StopReason);
    public bool IsTerminal => Stage is RunSessionStage.Completed or RunSessionStage.CompletionRejected;
}

/// <summary>单批次权威状态的不可变快照。批次内会话顺序与计划一致。</summary>
public sealed record RunBatchState
{
    public RunBatchState(RunPlanSnapshot plan, RunBatchStage stage, IEnumerable<RunSessionState> sessions)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(sessions);
        var copy = sessions.ToArray();
        if (copy.Length == 0 || copy.Any(session => session is null || session.Command.BatchId != plan.BatchId) ||
            copy.Select(session => session.Command.SessionId).Distinct(StringComparer.Ordinal).Count() != copy.Length)
            throw new ArgumentException("批次状态必须包含唯一的有效会话槽位。", nameof(sessions));

        Plan = plan;
        Stage = stage;
        Sessions = Array.AsReadOnly(copy);
    }

    public RunPlanSnapshot Plan { get; }
    public string Id => Plan.BatchId;
    public string Source => Plan.Source;
    public RunBatchStage Stage { get; internal init; }
    public IReadOnlyList<RunSessionState> Sessions { get; }
    public bool FinalizationGateRequested { get; internal init; }
    public bool Finalized { get; internal init; }
    public bool FinalizationRejected { get; internal init; }
    public bool ReleaseIssued { get; internal init; }

    public RunSessionState? Find(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        for (var index = 0; index < Sessions.Count; index++)
        {
            if (string.Equals(Sessions[index].Command.SessionId, sessionId, StringComparison.Ordinal))
                return Sessions[index];
        }
        return null;
    }

    internal RunBatchState Replace(RunSessionState session) =>
        WithSessions(Sessions.Select(current =>
            string.Equals(current.Command.SessionId, session.Command.SessionId, StringComparison.Ordinal) ? session : current));

    internal RunBatchState ReplaceAll(IEnumerable<RunSessionState> sessions) =>
        WithSessions(sessions);

    internal RunBatchState WithSessions(IEnumerable<RunSessionState> sessions)
    {
        var validated = new RunBatchState(Plan, Stage, sessions);
        return validated with
        {
            FinalizationGateRequested = FinalizationGateRequested,
            Finalized = Finalized,
            FinalizationRejected = FinalizationRejected,
            ReleaseIssued = ReleaseIssued,
        };
    }
}

/// <summary>协调器全部权威状态的不可变快照。</summary>
public sealed record RunMachineState
{
    public RunMachineState(
        RunBatchState? activeBatch = null,
        IEnumerable<RunHistoryEntry>? displayHistory = null,
        RunDedupeState? dedupe = null)
    {
        ActiveBatch = activeBatch;
        DisplayHistory = Copy(displayHistory);
        Dedupe = dedupe ?? RunDedupeState.Empty;
    }

    public static RunMachineState Empty { get; } = new();

    public RunBatchState? ActiveBatch { get; }
    public IReadOnlyList<RunHistoryEntry> DisplayHistory { get; }
    public RunDedupeState Dedupe { get; }

    private static IReadOnlyList<RunHistoryEntry> Copy(IEnumerable<RunHistoryEntry>? entries)
    {
        if (entries is null) return Array.Empty<RunHistoryEntry>();
        var copy = entries.Where(entry => entry is not null).ToArray();
        return copy.Length == 0 ? Array.Empty<RunHistoryEntry>() : Array.AsReadOnly(copy);
    }
}

/// <summary>一次状态转换的结果。忽略输入时 State 必须保持原实例。</summary>
public sealed record RunTransition
{
    public RunTransition(
        RunMachineState state,
        IEnumerable<RunDirective>? directives = null,
        RunIgnoreReason ignoreReason = RunIgnoreReason.None,
        string? diagnostic = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        State = state;
        var copy = directives?.Where(directive => directive is not null).ToArray() ?? Array.Empty<RunDirective>();
        Directives = copy.Length == 0 ? Array.Empty<RunDirective>() : Array.AsReadOnly(copy);
        IgnoreReason = ignoreReason;
        Diagnostic = string.IsNullOrWhiteSpace(diagnostic) ? null : diagnostic;
    }

    public RunMachineState State { get; }
    public IReadOnlyList<RunDirective> Directives { get; }
    public RunIgnoreReason IgnoreReason { get; }
    public string? Diagnostic { get; }
    public bool Accepted => IgnoreReason == RunIgnoreReason.None;
    public bool HasInstructions => Directives.Count != 0;
}
