using System;

namespace Yomori.Domain.Runs;

/// <summary>运行协调器看到的一条不可变命令登记，不包含网关或会话对象。</summary>
public sealed record RunCommandRequest
{
    public RunCommandRequest(
        string batchId,
        string channelId,
        string sessionId,
        string? commandId,
        bool isRemote,
        int taskCount)
    {
        BatchId = string.IsNullOrWhiteSpace(batchId) ? throw new ArgumentException("批次号不能为空。", nameof(batchId)) : batchId;
        ChannelId = channelId ?? string.Empty;
        SessionId = string.IsNullOrWhiteSpace(sessionId) ? throw new ArgumentException("会话实例不能为空。", nameof(sessionId)) : sessionId;
        CommandId = string.IsNullOrWhiteSpace(commandId) ? null : commandId;
        IsRemote = isRemote;
        TaskCount = Math.Max(0, taskCount);
    }

    public string BatchId { get; }
    public string ChannelId { get; }
    public string SessionId { get; }
    public string? CommandId { get; }
    public bool IsRemote { get; }
    public int TaskCount { get; }

    /// <summary>只允许宿主首次确认命令号，已发布的快照保持原样。</summary>
    public RunCommandRequest Bind(string commandId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandId);
        if (!IsRemote || (CommandId is not null && CommandId != commandId))
            throw new InvalidOperationException("不能更换会话登记的命令号。");
        return CommandId is null
            ? new RunCommandRequest(BatchId, ChannelId, SessionId, commandId, IsRemote, TaskCount)
            : this;
    }
}
