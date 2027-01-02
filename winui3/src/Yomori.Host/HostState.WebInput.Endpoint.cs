using System.Runtime.CompilerServices;
using Yomori.Transport;

[assembly: InternalsVisibleTo("WebInputHostChecks")]

namespace Yomori.Host;

// Bound by the authenticated target-session provider to the active W4 FrameOpen, not
// constructed from a Bridge request. ReviewId is distinct from the Lan observation ID.
// Invalidate on any identity, geometry, focus, desktop or stream transition, even if
// the old values later reappear. Surface must describe the full, unscaled WGC frame.
internal sealed record WebInputEvidence(SelectedObservationWindow Window, Guid TargetGeneration,
    int BridgePid, Guid ReviewId, Guid DeviceId, Guid ConnectionId, InputHostSurface Surface,
    bool UniqueForeground, bool Unlocked, CancellationToken Invalidated)
{
    public override string ToString() => nameof(WebInputEvidence);
}

internal sealed record WebInputVerification(WebInputEvidence Evidence, InputHostTarget Target,
    Guid Operation, InputHostIntent Intent)
{
    public override string ToString() => nameof(WebInputVerification);
}

// Absolute X/Y are already client-relative physical pixels. The original execution
// endpoint must recheck its window and frame and serialize delivery with revocation.
internal sealed record WebInputDelivery(WebInputVerification Original, InputHostSignal Signal, InputHostFrame Frame)
{
    public override string ToString() => nameof(WebInputDelivery);
}

internal interface IWebInputEndpoint
{
    bool Available { get; }
    WebInputEvidence? Inspect(SelectedObservationWindow window, Guid generation);
    // Begin without blocking or queueing under the Host gate. Only return true on a
    // correlated receipt. Releases and verification must never re-resolve a new owner.
    Task<bool> SendAsync(WebInputDelivery delivery, CancellationToken stopped);
    Task<bool> PulseAsync(WebInputVerification original, InputHostFrame frame, CancellationToken stopped);
    Task<bool> VerifyReleasedAsync(WebInputVerification original, CancellationToken stopped);
}

// Observe the existing W4 claim without creating a second selector, claim or watch.
internal sealed class WebInputSelections(IWebObservationSelectionSource source) : IWebObservationSelectionSource
{
    private sealed record Watch(SelectedObservationWindow Window, Guid Generation);
    private Watch? _watch;
    public IReadOnlyList<SelectedObservationWindow> ReadSelected() => source.ReadSelected();

    public ObservationClaim? Claim(SelectedObservationWindow window)
    {
        if (source.Claim(window) is not { } claim) return null;
        var watch = new Watch(window, claim.Generation);
        if (Interlocked.CompareExchange(ref _watch, watch, null) != null)
        {
            claim.Dispose();
            return null;
        }
        return new(claim.Generation, () =>
        {
            Interlocked.CompareExchange(ref _watch, null, watch);
            claim.Dispose();
        });
    }

    internal SelectedObservationWindow? Current(InputHostSource requested)
    {
        var watch = Volatile.Read(ref _watch);
        if (watch == null || watch.Generation != requested.TargetGeneration ||
            source.ReadSelected() is not [var w] || w != watch.Window || !w.DedicatedWindow ||
            !w.Invalidated.CanBeCanceled || w.Invalidated.IsCancellationRequested || w.SelectorPid <= 0 ||
            w.SelectionGeneration == Guid.Empty || w.WindowGeneration == Guid.Empty || !w.Project(watch.Generation).Valid ||
            w.Display.Workspace != requested.Workspace || w.Display.Epoch != requested.Epoch ||
            w.Display.Channel != requested.Channel || !ReferenceEquals(watch, Volatile.Read(ref _watch))) return null;
        return w;
    }
}
