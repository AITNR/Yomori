namespace Yomori.Services;

// Accessed under the bridge lock. The deadline belongs to the episode, not each binding.
internal sealed class DirectGpuRecovery(DirectGpuReadiness origin, long started, ulong originalSequence)
{
    internal const int MaxAttempts = 2;
    private const long TimeoutMs = 12_000;
    private const long AttemptMs = 6_000;

    public DirectGpuReadiness Origin { get; } = origin;
    public long Started { get; } = started;
    public ulong OriginalSequence { get; } = originalSequence;
    public ulong SequenceBeforeBind { get; private set; } = originalSequence;
    public int Attempts { get; private set; }
    public long AttemptDeadline { get; private set; }
    public bool NeedsBind { get; private set; } = true;
    public bool ReplyUncertain { get; private set; }
    public string Stage { get; private set; } = "等待换绑共享纹理";
    public string? Error { get; private set; }
    public string? ReportedFault { get; private set; }
    public bool TerminalFault { get; private set; }

    private DirectGpuReadiness? _readyBeforeHide;

    // Only defer an already-confirmed new frame, not an unfinished rebind.
    public void RememberReadyBeforeHide(DirectGpuReadiness? binding, ulong sequence, long now)
        => _readyBeforeHide = !Expired(now) && CanPresent(binding, sequence) ? binding : null;

    // A restore may check the same binding once. A failed presentation is not
    // allowed to extend the recovery deadline on subsequent ticks.
    public bool TakeReadyBeforeHide(DirectGpuReadiness? binding, ulong sequence)
    {
        var saved = _readyBeforeHide;
        _readyBeforeHide = null;
        return saved is not null && ReferenceEquals(saved, binding) && CanPresent(binding, sequence);
    }

    public bool Expired(long now) => now - Started >= TimeoutMs;
    public bool CanRetry => !ReplyUncertain && Attempts < MaxAttempts;

    public bool TryBegin(long now, ulong sequence)
    {
        if (!NeedsBind || Expired(now) || !CanRetry) return false;
        Attempts++;
        SequenceBeforeBind = sequence;
        AttemptDeadline = Math.Min(Started + TimeoutMs, now + AttemptMs);
        NeedsBind = false;
        ReportedFault = null;
        TerminalFault = false;
        return true;
    }

    public void SetStage(string stage, string? error = null)
    {
        Stage = stage;
        if (error is not null) Error = error;
    }

    public void SetUncertain() => ReplyUncertain = true;

    public void ReportFault(string reason, bool terminal)
    {
        ReportedFault = reason;
        TerminalFault |= terminal;
        Error = reason;
    }

    public void RequestRetry() => NeedsBind = true;

    public bool CanPresent(DirectGpuReadiness? binding, ulong sequence) =>
        !NeedsBind && binding is { Current: true, TargetConfirmed: true, AdapterLuid: not 0 } &&
        ReferenceEquals(binding.Server, Origin.Server) && binding.Generation == Origin.Generation &&
        sequence > SequenceBeforeBind;
}
