using System;

namespace Yomori.Domain.Runs;

/// <summary>宿主已经判定的一条运行结果。协调器记录它，但不替代 RunBatch 的结算闸门。</summary>
public sealed record RunOutcome
{
    public RunOutcome(
        string batchId,
        string channelId,
        string sessionId,
        DispatchExecutionResult result,
        bool settled = true,
        string? failureStage = null,
        string? commandId = null)
    {
        BatchId = string.IsNullOrWhiteSpace(batchId) ? throw new ArgumentException("批次号不能为空。", nameof(batchId)) : batchId;
        ChannelId = channelId ?? string.Empty;
        SessionId = string.IsNullOrWhiteSpace(sessionId) ? throw new ArgumentException("会话实例不能为空。", nameof(sessionId)) : sessionId;
        CommandId = string.IsNullOrWhiteSpace(commandId) ? null : commandId;
        Result = result;
        Settled = settled;
        FailureStage = string.IsNullOrWhiteSpace(failureStage) ? null : failureStage;
    }

    public string BatchId { get; }
    public string ChannelId { get; }
    public string SessionId { get; }
    public string? CommandId { get; }
    public DispatchExecutionResult Result { get; }
    public bool Settled { get; }
    public string? FailureStage { get; }
}
