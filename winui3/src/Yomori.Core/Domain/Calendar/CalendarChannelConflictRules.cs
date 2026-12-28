using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace Yomori.Domain.Calendar;

public enum CalendarChannelConflictKind
{
    None,
    DuplicateTarget,
    DuplicateAgentPort,
    RemoteConcurrencyLimit,
    InvalidCandidate,
}

public sealed record CalendarChannelCandidate
{
    public CalendarChannelCandidate(
        string? channelId,
        string? targetKey,
        int agentPort = 0,
        bool isLocal = false)
    {
        ChannelId = (channelId ?? string.Empty).Trim();
        TargetKey = (targetKey ?? string.Empty).Trim();
        AgentPort = agentPort;
        IsLocal = isLocal;
    }

    public string ChannelId { get; }
    public string TargetKey { get; }
    public int AgentPort { get; }
    public bool IsLocal { get; }
}

public sealed record CalendarChannelConflictDecision(
    CalendarChannelCandidate Candidate,
    bool Accepted,
    CalendarChannelConflictKind Conflict,
    string? BlockingChannelId);

public sealed record CalendarChannelConflictResult(
    IReadOnlyList<CalendarChannelConflictDecision> Decisions,
    int RemoteCapacityUsed,
    int RemoteCapacityRemaining);

/// <summary>宿主预览的旧约定：未就绪项不参与；空目标/非正端口待预检，不在这里判无效。
/// 使用原始目标键和显示名，不将预览变成已验证的真实端点。</summary>
public sealed record CalendarChannelPreviewCandidate(
    bool Ready, bool IsLocal, string TargetKey, int AgentPort, string ChannelName);

public sealed record CalendarChannelPreviewDecision(
    bool Evaluated, bool Accepted, CalendarChannelConflictKind Conflict, string? BlockingChannelName);

/// <summary>按候选顺序判定目标、代理端口和远程并发；只读且不保留任何额度状态。</summary>
public static class CalendarChannelConflictRules
{
    private const string WildcardTarget = "*";

    public static CalendarChannelConflictResult Evaluate(
        IReadOnlyList<CalendarChannelCandidate> candidates,
        int activeRemoteSessions,
        int maxRemoteSessions)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var allocation = new Allocation(Math.Max(0, maxRemoteSessions - Math.Max(0, activeRemoteSessions)));
        var decisions = new List<CalendarChannelConflictDecision>(candidates.Count);

        foreach (var candidate in candidates)
        {
            if (candidate is null)
                throw new ArgumentException("通道候选项不能为空。", nameof(candidates));

            if (!IsValidCandidate(candidate))
            {
                decisions.Add(new CalendarChannelConflictDecision(
                    candidate, false, CalendarChannelConflictKind.InvalidCandidate, null));
                continue;
            }

            var (conflict, owner) = allocation.TryAllocate(candidate.ChannelId, candidate.TargetKey,
                candidate.IsLocal ? null : candidate.AgentPort, remote: !candidate.IsLocal);
            decisions.Add(new CalendarChannelConflictDecision(candidate,
                conflict == CalendarChannelConflictKind.None, conflict, owner));
        }

        return new CalendarChannelConflictResult(
            new ReadOnlyCollection<CalendarChannelConflictDecision>(decisions.ToArray()),
            allocation.RemoteUsed, allocation.RemoteRemaining);
    }

    /// <summary>日历生产预览走同一冲突分配器；端点有效性留给宿主的只读预检。
    /// 与 Evaluate 的严格入口区分，不放宽已验证候选的合同。</summary>
    public static IReadOnlyList<CalendarChannelPreviewDecision> EvaluatePreview(
        IReadOnlyList<CalendarChannelPreviewCandidate> candidates, int activeRemoteSessions, int maxRemoteSessions)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        // Preserve the historical preview arithmetic and raw keys. Actual active count is non-negative.
        var allocation = new Allocation(Math.Max(0, maxRemoteSessions - activeRemoteSessions));
        var decisions = new List<CalendarChannelPreviewDecision>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (candidate is null)
                throw new ArgumentException("通道预览项不能为空。", nameof(candidates));
            if (!candidate.Ready)
            {
                decisions.Add(new CalendarChannelPreviewDecision(false, false, CalendarChannelConflictKind.None, null));
                continue;
            }
            var (conflict, owner) = allocation.TryAllocate(candidate.ChannelName,
                candidate.TargetKey.Length > 0 ? candidate.TargetKey : null,
                !candidate.IsLocal && candidate.AgentPort > 0 ? candidate.AgentPort : null,
                remote: !candidate.IsLocal);
            decisions.Add(new CalendarChannelPreviewDecision(true,
                conflict == CalendarChannelConflictKind.None, conflict, owner));
        }
        return new ReadOnlyCollection<CalendarChannelPreviewDecision>(decisions.ToArray());
    }

    // Per-evaluation state only. A rejected candidate must never reserve any target, port or capacity.
    private sealed class Allocation(int remoteRemaining)
    {
        private readonly Dictionary<string, string> _targetOwners = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, string> _portOwners = new();

        internal int RemoteRemaining { get; private set; } = remoteRemaining;
        internal int RemoteUsed { get; private set; }

        internal (CalendarChannelConflictKind Conflict, string? Owner) TryAllocate(
            string owner, string? targetKey, int? agentPort, bool remote)
        {
            if (targetKey is not null && _targetOwners.TryGetValue(targetKey, out var targetOwner))
                return (CalendarChannelConflictKind.DuplicateTarget, targetOwner);
            if (remote && agentPort is { } port && _portOwners.TryGetValue(port, out var portOwner))
                return (CalendarChannelConflictKind.DuplicateAgentPort, portOwner);
            if (remote && RemoteRemaining <= 0)
                return (CalendarChannelConflictKind.RemoteConcurrencyLimit, null);

            if (targetKey is not null) _targetOwners[targetKey] = owner;
            if (remote && agentPort is { } reservedPort) _portOwners[reservedPort] = owner;
            if (remote)
            {
                RemoteRemaining--;
                RemoteUsed++;
            }
            return (CalendarChannelConflictKind.None, null);
        }
    }

    private static bool IsValidCandidate(CalendarChannelCandidate candidate) =>
        candidate.ChannelId.Length > 0 &&
        candidate.TargetKey.Length > 0 &&
        !string.Equals(candidate.TargetKey, WildcardTarget, StringComparison.Ordinal) &&
        (candidate.IsLocal || candidate.AgentPort is >= 1 and <= 65535);
}
