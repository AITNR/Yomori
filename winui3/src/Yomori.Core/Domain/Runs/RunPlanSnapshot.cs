using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace Yomori.Domain.Runs;

/// <summary>一次运行启动时的只读计划快照。它只描述身份和任务数量，不执行任何动作。</summary>
public sealed record RunPlanSnapshot
{
    public RunPlanSnapshot(string batchId, string source, IEnumerable<RunCommandRequest> commands)
    {
        BatchId = string.IsNullOrWhiteSpace(batchId) ? throw new ArgumentException("批次号不能为空。", nameof(batchId)) : batchId;
        Source = string.IsNullOrWhiteSpace(source) ? "unknown" : source;
        ArgumentNullException.ThrowIfNull(commands);
        var copy = commands.ToArray();
        if (copy.Length == 0 || copy.Any(command => command is null))
            throw new ArgumentException("计划必须包含有效的命令登记。", nameof(commands));
        if (copy.Any(command => !string.Equals(command.BatchId, BatchId, StringComparison.Ordinal)))
            throw new ArgumentException("命令登记与批次号不一致。", nameof(commands));
        if (copy.Select(command => command.SessionId).Distinct(StringComparer.Ordinal).Count() != copy.Length)
            throw new ArgumentException("同一计划不能重复登记会话实例。", nameof(commands));
        Commands = new ReadOnlyCollection<RunCommandRequest>(copy);
    }

    public string BatchId { get; }
    public string Source { get; }
    public IReadOnlyList<RunCommandRequest> Commands { get; }
}
