using System;

namespace Yomori.Domain.Runs;

/// <summary>纯运行协调器交给宿主的不可变动作。协调器不执行这些动作。</summary>
public enum RunDirectiveKind
{
    PrepareSession,
    WriteCommand,
    RequestStop,
    ResendStop,
    RequestCompletionGate,
    PublishSessionCompletion,
    RequestFinalizationGate,
    PublishBatchCompletion,
    ReleaseBatch,
}

/// <summary>一条只描述下一步动作的不可变指令，不持有网关、会话或回调。</summary>
public sealed record RunDirective
{
    public RunDirective(
        RunDirectiveKind kind,
        string operationId,
        string batchId,
        string? sessionId = null,
        string? channelId = null,
        string? commandId = null,
        RunCommandRequest? command = null,
        RunOutcome? outcome = null,
        string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(operationId))
            throw new ArgumentException("指令操作号不能为空。", nameof(operationId));
        if (string.IsNullOrWhiteSpace(batchId))
            throw new ArgumentException("指令批次号不能为空。", nameof(batchId));

        Kind = kind;
        OperationId = operationId;
        BatchId = batchId;
        SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
        ChannelId = string.IsNullOrWhiteSpace(channelId) ? null : channelId;
        CommandId = string.IsNullOrWhiteSpace(commandId) ? null : commandId;
        Command = command;
        Outcome = outcome;
        Reason = string.IsNullOrWhiteSpace(reason) ? null : reason;
    }

    public RunDirectiveKind Kind { get; }
    public string OperationId { get; }
    public string BatchId { get; }
    public string? SessionId { get; }
    public string? ChannelId { get; }
    public string? CommandId { get; }
    public RunCommandRequest? Command { get; }
    public RunOutcome? Outcome { get; }
    public string? Reason { get; }
}
