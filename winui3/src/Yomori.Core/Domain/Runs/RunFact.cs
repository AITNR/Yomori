using System;

namespace Yomori.Domain.Runs;

/// <summary>宿主接受的一次观察。只保留相邻两个不可变状态，不携带待执行动作。</summary>
public sealed record RunFact
{
    public RunFact(DispatchAttemptState previous, DispatchAttemptFact input, DispatchDecision decision)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(decision);
        if (decision.Ignored || input.Identity is not { HasOwner: true } identity ||
            identity != decision.State.Identity || previous.Settled ||
            previous.Identity.BatchId != identity.BatchId || previous.Identity.ChannelId != identity.ChannelId ||
            previous.Identity.SessionId != identity.SessionId ||
            (previous.Identity.HasCommand && previous.Identity.CommandId != identity.CommandId))
            throw new ArgumentException("事实与宿主接受的派发尝试不一致。", nameof(input));

        Previous = previous;
        Input = input;
        State = decision.State;
    }

    public DispatchAttemptState Previous { get; }
    public DispatchAttemptFact Input { get; }
    public DispatchAttemptState State { get; }
    public string BatchId => State.Identity.BatchId;
    public string ChannelId => State.Identity.ChannelId;
    public string SessionId => State.Identity.SessionId;
    public string? CommandId => State.Identity.HasCommand ? State.Identity.CommandId : null;
    public DispatchFactKind Kind => Input.Kind;
    public long EventSequence => Input.EventSequence;
}
