using System;

namespace Yomori.Models;

public sealed record CalendarDispatchBinding(
    string BatchId,
    string SessionId,
    string ChannelId,
    string Token,
    string Day,
    string SlotId,
    long Revision,
    CalendarExecutionScope ExecutionScope)
{
    public static bool TryCreate(string? batchId, string? sessionId, string? channelId,
        string? token, DateOnly day, string? slotId, long revision,
        CalendarExecutionScope executionScope, out CalendarDispatchBinding? binding)
    {
        binding = null;
        var normalizedBatch = (batchId ?? string.Empty).Trim();
        var normalizedSession = (sessionId ?? string.Empty).Trim();
        var normalizedChannel = (channelId ?? string.Empty).Trim();
        var normalizedToken = (token ?? string.Empty).Trim();
        var normalizedSlot = (slotId ?? string.Empty).Trim();
        if (normalizedBatch.Length == 0 || normalizedSession.Length == 0 ||
            normalizedToken.Length == 0 || normalizedSlot.Length == 0 || revision < 0)
            return false;

        binding = new CalendarDispatchBinding(
            normalizedBatch, normalizedSession, normalizedChannel, normalizedToken,
            DailyCalendar.Key(day), normalizedSlot, revision, executionScope);
        return true;
    }

    public bool MatchesBatch(string batchId, string sessionId) =>
        string.Equals(BatchId, (batchId ?? string.Empty).Trim(), StringComparison.Ordinal) &&
        string.Equals(SessionId, (sessionId ?? string.Empty).Trim(), StringComparison.Ordinal);

    public bool Matches(string batchId, string channelId, string sessionId) =>
        MatchesBatch(batchId, sessionId) &&
        string.Equals(ChannelId, (channelId ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);
}
