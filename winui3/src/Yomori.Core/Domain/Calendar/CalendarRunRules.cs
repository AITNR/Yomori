using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace Yomori.Domain.Calendar;

public sealed record CalendarRunClaim
{
    public CalendarRunClaim(DateOnly day, string? slotId, string? channelId, string? token)
    {
        Day = day;
        SlotId = (slotId ?? string.Empty).Trim();
        ChannelId = (channelId ?? string.Empty).Trim();
        Token = (token ?? string.Empty).Trim();
    }

    public DateOnly Day { get; }
    public string SlotId { get; }
    public string ChannelId { get; }
    public string Token { get; }
    public string DayKey => CalendarTimeRules.DayKey(Day);
    public bool IsWildcard => SlotId == CalendarRunRules.Wildcard ||
        ChannelId == CalendarRunRules.Wildcard;
    public string Key => CalendarRunRules.KeyFor(DayKey, SlotId, ChannelId);

    public static bool TryCreate(
        string? day,
        string? slotId,
        string? channelId,
        string? token,
        out CalendarRunClaim? claim)
    {
        claim = null;
        if (!CalendarTimeRules.TryParseDayKey(day, out var parsedDay)) return false;
        var normalizedSlot = (slotId ?? string.Empty).Trim();
        var normalizedToken = (token ?? string.Empty).Trim();
        if (normalizedSlot.Length == 0 || normalizedToken.Length == 0) return false;
        claim = new CalendarRunClaim(parsedDay, normalizedSlot, channelId, normalizedToken);
        return true;
    }
}

public enum CalendarRunClaimRejection
{
    None,
    MissingSlot,
    MissingToken,
    DuplicateToken,
    Occupied,
    DuplicateInRequest,
}

public sealed record CalendarRunClaimDecision(
    CalendarRunClaim Claim,
    bool Accepted,
    CalendarRunClaimRejection Rejection);

/// <summary>记录已在宿主按原文件格式规整。保留原字符串语义，包括旧文件的无效历史日期/时段；
/// 仅用于持久化兼容，不代表一个通过严格 API 校验的新占用。</summary>
public sealed record CalendarStoredRun(string? Day, string? SlotId, string? ChannelId, string? Token)
{
    public string Key => CalendarRunRules.KeyFor(Day, SlotId, ChannelId);
}

public sealed record CalendarStoredClaimDecision(
    CalendarStoredRun Claim, bool Accepted, CalendarRunClaimRejection Rejection);

public enum CalendarBatchBindingRejection
{
    None,
    BoundToDifferentBatch,
    EmptyBatchAfterBinding,
    DispatchFailurePreserved,
}

public sealed record CalendarRunBatchState
{
    public CalendarRunBatchState(string? batchId, string? status)
    {
        BatchId = string.IsNullOrWhiteSpace(batchId) ? null : batchId.Trim();
        Status = (status ?? string.Empty).Trim();
    }

    public string? BatchId { get; }
    public string Status { get; }
    public bool IsDispatchFailed =>
        string.Equals(Status, CalendarRunRules.DispatchFailedStatus, StringComparison.Ordinal);
}

public sealed record CalendarBatchBindingDecision(
    CalendarRunBatchState State,
    bool Accepted,
    bool Changed,
    CalendarBatchBindingRejection Rejection)
{
    public bool ShouldWrite => Changed;
}

/// <summary>占用与批次回写的无副作用规则；文件加锁和持久化由调用方负责。</summary>
public static class CalendarRunRules
{
    public const string Wildcard = "*";
    public const string DispatchFailedStatus = "dispatch_failed";

    public static bool IsOccupied(IEnumerable<CalendarRunClaim> existingRuns, CalendarRunClaim candidate)
    {
        ArgumentNullException.ThrowIfNull(existingRuns);
        ArgumentNullException.ThrowIfNull(candidate);
        if (!IsValidClaim(candidate)) return true;

        foreach (var existing in existingRuns)
        {
            if (!IsValidClaim(existing)) return true;
            if (ClaimsOverlap(existing.Day == candidate.Day, existing.SlotId, existing.ChannelId,
                    candidate.SlotId, candidate.ChannelId)) return true;
        }
        return false;
    }

    /// <summary>严格的独立 API 保留原 fail-closed 校验与仅接受项登记令牌的约定。</summary>
    public static IReadOnlyList<CalendarRunClaimDecision> PlanClaims(
        IReadOnlyList<CalendarRunClaim> existingRuns,
        IReadOnlyList<CalendarRunClaim> candidates,
        bool allowHistoricalRepeat = false)
    {
        ArgumentNullException.ThrowIfNull(existingRuns);
        ArgumentNullException.ThrowIfNull(candidates);
        var planned = PlanClaimsCore(existingRuns, candidates, allowHistoricalRepeat,
            reserveAttemptedTokens: false, IsValidClaim,
            static candidate => candidate.SlotId.Length == 0 ? CalendarRunClaimRejection.MissingSlot :
                candidate.Token.Length == 0 ? CalendarRunClaimRejection.MissingToken : CalendarRunClaimRejection.None,
            static claim => claim.Token, static claim => claim.Key,
            static (existing, candidate) => ClaimsOverlap(existing.Day == candidate.Day,
                existing.SlotId, existing.ChannelId, candidate.SlotId, candidate.ChannelId));
        return new ReadOnlyCollection<CalendarRunClaimDecision>(planned.Select(decision =>
            new CalendarRunClaimDecision(decision.Claim, decision.Accepted, decision.Rejection)).ToArray());
    }

    /// <summary>文件兼容入口：宿主已规整历史记录、校验新日期/时段并分配空令牌。
    /// 保留旧历史只按同日/同键占用、同批次尝试过的令牌不能再用的约定；
    /// 本函数不写文件、不生成令牌、不改变修订号。</summary>
    public static IReadOnlyList<CalendarStoredClaimDecision> PlanStoredClaims(
        IReadOnlyList<CalendarStoredRun> existingRuns, IReadOnlyList<CalendarStoredRun> candidates,
        bool allowHistoricalRepeat = false)
    {
        ArgumentNullException.ThrowIfNull(existingRuns);
        ArgumentNullException.ThrowIfNull(candidates);
        var planned = PlanClaimsCore(existingRuns, candidates, allowHistoricalRepeat,
            reserveAttemptedTokens: true, static existing => existing is not null,
            static _ => CalendarRunClaimRejection.None,
            static claim => claim.Token, static claim => claim.Key, StoredClaimsOverlap);
        return new ReadOnlyCollection<CalendarStoredClaimDecision>(planned.Select(decision =>
            new CalendarStoredClaimDecision(decision.Claim, decision.Accepted, decision.Rejection)).ToArray());
    }

    /// <summary>文件历史的只读占用查询。旧文件中的不合法日期仍按原始日期字符串匹配，
    /// 无效的历史时段只影响与其匹配的记录，不全局阻断其他合法日期。</summary>
    public static bool IsStoredOccupied(IEnumerable<CalendarStoredRun> existingRuns, CalendarStoredRun candidate)
    {
        ArgumentNullException.ThrowIfNull(existingRuns);
        ArgumentNullException.ThrowIfNull(candidate);
        foreach (var existing in existingRuns)
            if (StoredClaimsOverlap(existing, candidate)) return true;
        return false;
    }

    internal static string KeyFor(string? day, string? slotId, string? channelId) =>
        (day ?? string.Empty) + "\u001f" + (slotId ?? string.Empty) + "\u001f" + (channelId ?? string.Empty);

    private static bool StoredClaimsOverlap(CalendarStoredRun existing, CalendarStoredRun candidate) =>
        ClaimsOverlap(string.Equals(existing.Day, candidate.Day, StringComparison.Ordinal),
            existing.SlotId, existing.ChannelId, candidate.SlotId, candidate.ChannelId);

    private static bool ClaimsOverlap(bool sameDay, string? existingSlot, string? existingChannel,
        string? candidateSlot, string? candidateChannel) =>
        sameDay && (existingSlot == Wildcard || existingChannel == Wildcard ||
            candidateSlot == Wildcard || candidateChannel == Wildcard ||
            (string.Equals(existingSlot, candidateSlot, StringComparison.OrdinalIgnoreCase) &&
             string.Equals(existingChannel, candidateChannel, StringComparison.OrdinalIgnoreCase)));

    private sealed record ClaimDecision<T>(T Claim, bool Accepted, CalendarRunClaimRejection Rejection);

    // One allocation algorithm for the strict and persisted legacy entry points. Policy
    // adapters supply the historical validity/identity and the exact token reservation rule.
    private static IReadOnlyList<ClaimDecision<T>> PlanClaimsCore<T>(
        IReadOnlyList<T> existingRuns, IReadOnlyList<T> candidates, bool allowHistoricalRepeat,
        bool reserveAttemptedTokens, Func<T?, bool> validHistorical,
        Func<T, CalendarRunClaimRejection> validateCandidate, Func<T, string?> token,
        Func<T, string> key, Func<T, T, bool> overlaps) where T : class
    {
        var decisions = new List<ClaimDecision<T>>(candidates.Count);
        var tokens = new HashSet<string?>(StringComparer.Ordinal);
        var history = new List<T>(existingRuns.Count);
        var invalidExistingRun = false;
        foreach (var existing in existingRuns)
        {
            if (!validHistorical(existing))
            {
                invalidExistingRun = true;
                continue;
            }
            tokens.Add(token(existing));
            history.Add(existing);
        }

        var accepted = new List<T>();
        var requestKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (candidate is null)
                throw new ArgumentException("占用候选项不能为空。", nameof(candidates));
            var invalid = validateCandidate(candidate);
            if (invalid != CalendarRunClaimRejection.None)
            {
                decisions.Add(new ClaimDecision<T>(candidate, false, invalid));
                continue;
            }
            if (invalidExistingRun)
            {
                decisions.Add(new ClaimDecision<T>(candidate, false, CalendarRunClaimRejection.Occupied));
                continue;
            }

            var candidateToken = token(candidate);
            if (reserveAttemptedTokens ? !tokens.Add(candidateToken) : tokens.Contains(candidateToken))
            {
                decisions.Add(new ClaimDecision<T>(candidate, false, CalendarRunClaimRejection.DuplicateToken));
                continue;
            }

            if (allowHistoricalRepeat)
            {
                if (requestKeys.Contains(key(candidate)))
                {
                    decisions.Add(new ClaimDecision<T>(candidate, false, CalendarRunClaimRejection.DuplicateInRequest));
                    continue;
                }
            }
            else if (history.Any(existing => overlaps(existing, candidate)) ||
                     accepted.Any(existing => overlaps(existing, candidate)))
            {
                decisions.Add(new ClaimDecision<T>(candidate, false, CalendarRunClaimRejection.Occupied));
                continue;
            }

            tokens.Add(candidateToken);
            requestKeys.Add(key(candidate));
            accepted.Add(candidate);
            decisions.Add(new ClaimDecision<T>(candidate, true, CalendarRunClaimRejection.None));
        }
        return decisions;
    }

    public static CalendarBatchBindingDecision DecideBatchBinding(
        CalendarRunBatchState current,
        string? batchId,
        string? status,
        bool preserveDispatchFailure = true)
    {
        ArgumentNullException.ThrowIfNull(current);
        var incomingBatch = string.IsNullOrWhiteSpace(batchId) ? null : batchId.Trim();

        if (current.BatchId is not null)
        {
            if (incomingBatch is null)
                return new CalendarBatchBindingDecision(
                    current, false, false, CalendarBatchBindingRejection.EmptyBatchAfterBinding);
            if (!string.Equals(current.BatchId, incomingBatch, StringComparison.Ordinal))
                return new CalendarBatchBindingDecision(
                    current, false, false, CalendarBatchBindingRejection.BoundToDifferentBatch);
        }

        if (preserveDispatchFailure && current.IsDispatchFailed)
            return new CalendarBatchBindingDecision(
                current, false, false, CalendarBatchBindingRejection.DispatchFailurePreserved);

        var nextBatch = current.BatchId ?? incomingBatch;
        var nextStatus = (status ?? string.Empty).Trim();
        var changed = !string.Equals(current.BatchId, nextBatch, StringComparison.Ordinal) ||
            !string.Equals(current.Status, nextStatus, StringComparison.Ordinal);
        var next = new CalendarRunBatchState(nextBatch, nextStatus);
        return new CalendarBatchBindingDecision(
            next, true, changed, CalendarBatchBindingRejection.None);
    }

    private static bool IsValidClaim(CalendarRunClaim? claim) =>
        claim is not null && claim.SlotId.Length > 0 && claim.Token.Length > 0;
}
