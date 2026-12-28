using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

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
    public string Key => DayKey + "\u001f" + SlotId + "\u001f" + ChannelId;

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
            if (existing.Day != candidate.Day) continue;
            if (existing.IsWildcard || candidate.IsWildcard) return true;
            if (string.Equals(existing.SlotId, candidate.SlotId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.ChannelId, candidate.ChannelId, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static IReadOnlyList<CalendarRunClaimDecision> PlanClaims(
        IReadOnlyList<CalendarRunClaim> existingRuns,
        IReadOnlyList<CalendarRunClaim> candidates,
        bool allowHistoricalRepeat = false)
    {
        ArgumentNullException.ThrowIfNull(existingRuns);
        ArgumentNullException.ThrowIfNull(candidates);

        var decisions = new List<CalendarRunClaimDecision>(candidates.Count);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        var invalidExistingRun = false;
        foreach (var existing in existingRuns)
        {
            if (!IsValidClaim(existing))
            {
                invalidExistingRun = true;
                continue;
            }
            tokens.Add(existing.Token);
        }

        var accepted = new List<CalendarRunClaim>();
        var requestKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (candidate is null)
                throw new ArgumentException("占用候选项不能为空。", nameof(candidates));
            if (candidate.SlotId.Length == 0)
            {
                decisions.Add(new CalendarRunClaimDecision(
                    candidate, false, CalendarRunClaimRejection.MissingSlot));
                continue;
            }
            if (candidate.Token.Length == 0)
            {
                decisions.Add(new CalendarRunClaimDecision(
                    candidate, false, CalendarRunClaimRejection.MissingToken));
                continue;
            }
            if (invalidExistingRun)
            {
                decisions.Add(new CalendarRunClaimDecision(
                    candidate, false, CalendarRunClaimRejection.Occupied));
                continue;
            }
            if (tokens.Contains(candidate.Token))
            {
                decisions.Add(new CalendarRunClaimDecision(
                    candidate, false, CalendarRunClaimRejection.DuplicateToken));
                continue;
            }

            if (allowHistoricalRepeat)
            {
                if (requestKeys.Contains(candidate.Key))
                {
                    decisions.Add(new CalendarRunClaimDecision(
                        candidate, false, CalendarRunClaimRejection.DuplicateInRequest));
                    continue;
                }
            }
            else if (IsOccupied(existingRuns, candidate) || IsOccupied(accepted, candidate))
            {
                decisions.Add(new CalendarRunClaimDecision(
                    candidate, false, CalendarRunClaimRejection.Occupied));
                continue;
            }

            tokens.Add(candidate.Token);
            requestKeys.Add(candidate.Key);
            accepted.Add(candidate);
            decisions.Add(new CalendarRunClaimDecision(
                candidate, true, CalendarRunClaimRejection.None));
        }
        return new ReadOnlyCollection<CalendarRunClaimDecision>(decisions.ToArray());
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
