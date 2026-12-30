using Yomori.Services;

namespace Yomori.Models;

internal sealed record CalendarSlotPreview(int ReadyChannels, string Message,
    IReadOnlyDictionary<string, string> Blocked, int NeedsConnectionChannels = 0)
{
    internal int CandidateChannels => ReadyChannels + NeedsConnectionChannels;
}

internal sealed record CalendarLaunchContext(DateOnly Day, string SlotId, long Revision,
    string Token, AgentStartGate.Target Target, string ClientMode, CalendarExecutionScope ExecutionScope)
{
    private string _batchId = string.Empty;
    private string _commandId = string.Empty;
    private string _sessionId = string.Empty;
    internal string BatchId
    {
        get => Volatile.Read(ref _batchId);
        set
        {
            var normalized = (value ?? string.Empty).Trim();
            if (normalized.Length == 0) return;
            Interlocked.CompareExchange(ref _batchId, normalized, string.Empty);
        }
    }
    internal string CommandId => Volatile.Read(ref _commandId);
    internal string SessionId => Volatile.Read(ref _sessionId);
    internal bool MayHaveSent { get; set; }
    internal bool Rejected { get; set; }
    internal bool SendFailed { get; set; }

    internal bool TryBindSession(string sessionId)
    {
        var normalized = (sessionId ?? string.Empty).Trim();
        if (normalized.Length == 0) return false;
        var bound = Interlocked.CompareExchange(ref _sessionId, normalized, string.Empty);
        return string.IsNullOrEmpty(bound) || string.Equals(bound, normalized, StringComparison.Ordinal);
    }

    internal bool MatchesSession(string sessionId)
    {
        var bound = Volatile.Read(ref _sessionId);
        return bound.Length == 0 || string.Equals(bound, (sessionId ?? string.Empty).Trim(), StringComparison.Ordinal);
    }

    internal bool TryBindCommand(string commandId)
    {
        var normalized = (commandId ?? string.Empty).Trim();
        if (normalized.Length == 0) return false;
        var bound = Interlocked.CompareExchange(ref _commandId, normalized, string.Empty);
        return string.IsNullOrEmpty(bound) || string.Equals(bound, normalized, StringComparison.Ordinal);
    }
}
