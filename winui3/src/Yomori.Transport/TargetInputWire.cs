using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("WebTargetInputChecks")]

namespace Yomori.Transport;

// Only the W4 controller and its original selector speak this protocol. The pipe
// name is a rendezvous key, never a grant. No process/window lookup on a command.
internal sealed record TargetInputOpen(string Role, FrameOpen Frame, Guid SelectionGeneration,
    Guid WindowGeneration, Guid AgentGeneration)
{
    internal const string Protocol = "web-window-input-v1";
    internal static string Name(FrameOpen frame) =>
        $"Yomori.WindowInput.v1.{frame.Binding.Workspace:N}.{frame.Binding.Window.TargetGeneration:N}.{frame.Review.ReviewId:N}";
    public override string ToString() => nameof(TargetInputOpen);
}

internal sealed record TargetInputReady(TargetInputOpen Open, InputHostSurface Surface)
{
    public override string ToString() => nameof(TargetInputReady);
}

// The Host mints this under the ownership gate only on the locally approved path.
internal sealed record TargetInputGrant(Guid Operation, Guid Proof, Guid AgentGeneration, InputHostIntent Intent)
{
    public override string ToString() => nameof(TargetInputGrant);
}

internal sealed record TargetInputCall(Guid Id, string Action, TargetInputGrant Grant,
    InputHostSignal? Signal, InputHostFrame? Frame)
{
    internal bool Valid(Guid agent) => Id != Guid.Empty && Grant is { Intent.Valid: true } &&
        Grant.Operation != Guid.Empty && Grant.Proof != Guid.Empty && agent != Guid.Empty &&
        Grant.AgentGeneration == agent && Action switch
        {
            "submit" => Signal is { Sequence: > 0, Kind: >= 0 and <= 3 } && Frame != null,
            "pulse" => Signal == null && Frame != null,
            "release" => Signal is { Sequence: > 0, Kind: 4 or 5 } && Frame == null,
            "verify" => Signal == null && Frame == null,
            _ => false
        };
    public override string ToString() => nameof(TargetInputCall);
}

internal sealed record TargetInputReceipt(Guid Id, Guid Operation, bool Ok);
