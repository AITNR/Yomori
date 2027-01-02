namespace Yomori.Host;

internal sealed partial class WorkspaceDelegation
{
    internal static bool TryConfirmation(string? name, bool input, bool control, out string? mode)
    {
        mode = null;
        if (name == "confirm-live-video") return true;
        if (!input || !control) return false;
        mode = name switch
        {
            "confirm-live-absolute" => "absolute",
            "confirm-live-relative" => "relative",
            _ => null
        };
        return mode != null;
    }

    // Only call after revalidating the actual local viewer and target. Local activity
    // never renews the remote caller's lease. A stale callback cannot end a later run.
    private Run? Bound(Guid operation, Guid binding)
    {
        Expire();
        return _active is { } run && run.Operation == operation && run.Target?.Binding == binding ? run : null;
    }

    internal Instruction? Preview(Guid operation, Guid binding) => Bound(operation, binding)?.Preview();
    internal bool Approve(Guid operation, Guid binding, string? controlMode = null) =>
        Bound(operation, binding)?.Approve(controlMode) == true;
    internal Instruction? Take(Guid operation, Guid binding) => Bound(operation, binding)?.Take();
    internal bool Acknowledge(Guid operation, Guid binding, Guid request, bool sent) =>
        Bound(operation, binding)?.Acknowledge(request, sent) == true;
    internal bool PauseLocally(Guid operation, Guid binding) => Bound(operation, binding)?.Pause(local: true) == true;
    internal bool ResumeLocally(Guid operation, Guid binding) => Bound(operation, binding)?.Resume(local: true) == true;

    // Only report steps where the Host observed both release and a new frame.
    internal bool ReportSteps(Guid operation, Guid binding, int steps) => Bound(operation, binding)?.ReportSteps(steps) == true;

    internal bool Finish(Guid operation, Guid binding, string phase)
    {
        if (phase is not ("rejected" or "revoked" or "expired" or "cancelled" or "handed_off" or
            "ended_unverified" or "uncertain" or "failed") || Bound(operation, binding) is not { } run) return false;
        End(run, phase, _clock());
        return true;
    }
}
