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

        var targetOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var portOwners = new Dictionary<int, string>();
        var remoteRemaining = Math.Max(0, maxRemoteSessions - Math.Max(0, activeRemoteSessions));
        var remoteUsed = 0;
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

            if (targetOwners.TryGetValue(candidate.TargetKey, out var targetOwner))
            {
                decisions.Add(new CalendarChannelConflictDecision(
                    candidate, false, CalendarChannelConflictKind.DuplicateTarget, targetOwner));
                continue;
            }

            if (!candidate.IsLocal &&
                portOwners.TryGetValue(candidate.AgentPort, out var portOwner))
            {
                decisions.Add(new CalendarChannelConflictDecision(
                    candidate, false, CalendarChannelConflictKind.DuplicateAgentPort, portOwner));
                continue;
            }

            if (!candidate.IsLocal && remoteRemaining <= 0)
            {
                decisions.Add(new CalendarChannelConflictDecision(
                    candidate, false, CalendarChannelConflictKind.RemoteConcurrencyLimit, null));
                continue;
            }

            targetOwners[candidate.TargetKey] = candidate.ChannelId;
            if (!candidate.IsLocal)
                portOwners[candidate.AgentPort] = candidate.ChannelId;
            if (!candidate.IsLocal)
            {
                remoteRemaining--;
                remoteUsed++;
            }

            decisions.Add(new CalendarChannelConflictDecision(
                candidate, true, CalendarChannelConflictKind.None, null));
        }

        return new CalendarChannelConflictResult(
            new ReadOnlyCollection<CalendarChannelConflictDecision>(decisions.ToArray()),
            remoteUsed, remoteRemaining);
    }

    private static bool IsValidCandidate(CalendarChannelCandidate candidate) =>
        candidate.ChannelId.Length > 0 &&
        candidate.TargetKey.Length > 0 &&
        !string.Equals(candidate.TargetKey, WildcardTarget, StringComparison.Ordinal) &&
        (candidate.IsLocal || candidate.AgentPort is >= 1 and <= 65535);
}
