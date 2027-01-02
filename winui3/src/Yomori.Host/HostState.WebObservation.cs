using System.Runtime.CompilerServices;
using Yomori.Transport;

[assembly: InternalsVisibleTo("WebObservationHostChecks")]

namespace Yomori.Host;

// This source must live on the trusted side of the session boundary. ReadSelected returns
// a nonblocking snapshot of the complete explicit selection, never a title search or a foreground fallback.
// The provider checks HWND ownership, window lifetime (including HWND reuse), visibility,
// process creation, application-only content and physical geometry in the target session.
// It must cancel Invalidated on any transition, even when the same values later reappear.
internal interface IWebObservationSelectionSource
{
    IReadOnlyList<SelectedObservationWindow> ReadSelected();
    ObservationClaim? Claim(SelectedObservationWindow window);
}

internal sealed class ObservationClaim(Guid generation, Action? release) : IDisposable
{
    internal Guid Generation { get; } = generation;
    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    private Action? _release = release;
}

internal sealed record ObservationDisplay(Guid Workspace, Guid Epoch, string Channel, string ProfileVersion,
    Guid GraphicsInstance, Guid Binding, long Adapter, int DisplayWidth, int DisplayHeight,
    int ViewerPid, string AgentGeneration, int SessionId)
{
    public override string ToString() => nameof(ObservationDisplay);
}

internal sealed record SelectedObservationWindow(ObservationDisplay Display, long ViewerCreatedUtcTicks,
    Guid SelectionGeneration, Guid WindowGeneration, long Hwnd, int ProcessId, long ProcessCreatedUtcTicks,
    string Title, int Width, int Height, bool DedicatedWindow, CancellationToken Invalidated, int SelectorPid = 0)
{
    internal ObservationHostWindow Project(Guid generation) => new(generation, Title, Width, Height,
        Display.GraphicsInstance, Hwnd, ProcessId, Display.SessionId, ProcessCreatedUtcTicks);
    public override string ToString() => nameof(SelectedObservationWindow);
}

internal sealed record ObservationProof(SelectedObservationWindow Window, CancellationToken DisplayLost);

// A display is evidence of local viewing only. It never becomes a capture source.
internal sealed class WebObservationTargets(IWebObservationSelectionSource selections,
    Func<string, CancellationToken, ValueTask<(ObservationDisplay Display, CancellationToken Lost)?>> readDisplay)
{
    internal bool Available => selections.ReadSelected() is [{ DedicatedWindow: true, Invalidated.IsCancellationRequested: false }];
    internal ObservationClaim? Claim(SelectedObservationWindow window) => selections.Claim(window);

    internal async ValueTask<ObservationProof?> InspectAsync(Guid workspace, Guid epoch, string channel, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || workspace == Guid.Empty || epoch == Guid.Empty || !WebObservationHostWire.ValidChannel(channel) ||
            selections.ReadSelected() is not [{ DedicatedWindow: true, Display: { } display } window] ||
            display.Workspace != workspace || display.Epoch != epoch || display.Channel != channel ||
            string.IsNullOrWhiteSpace(display.ProfileVersion) || string.IsNullOrWhiteSpace(display.AgentGeneration) ||
            display.Binding == Guid.Empty || display.Adapter == 0 || display.DisplayWidth <= 0 || display.DisplayHeight <= 0 ||
            display.ViewerPid <= 0 || display.ViewerPid == window.ProcessId || window.ViewerCreatedUtcTicks <= 0 ||
            window.WindowGeneration == Guid.Empty || !window.Project(window.SelectionGeneration).Valid ||
            !window.Invalidated.CanBeCanceled || window.Invalidated.IsCancellationRequested) return null;

        // The selection can change while waiting for the serialized Host. A cancelled
        // original proof must never be exchanged for one from a second read.
        if (await readDisplay(channel, ct).ConfigureAwait(false) is not { } actual || actual.Display != display ||
            !actual.Lost.CanBeCanceled || actual.Lost.IsCancellationRequested ||
            selections.ReadSelected() is not [var current] || current != window || window.Invalidated.IsCancellationRequested ||
            ct.IsCancellationRequested) return null;
        return new(window, actual.Lost);
    }
}

internal sealed partial class HostState
{
    // Only the explicitly enabled target-session listener may populate this source.
    internal IWebObservationSelectionSource? ObservationSelection { private get; init; }
    private (Guid Instance, Guid Binding, CancellationTokenSource Lost)? _observationDisplay;

    internal WebObservationTargets? ObservationTargets() => _allowGraphics && _agent != null && ObservationSelection != null
        ? new(ObservationSelection, ReadObservationDisplayAsync) : null;

    private void RetireWebObservation(Guid instance)
    {
        if (_observationDisplay is not { } old || old.Instance != instance) return;
        _observationDisplay = null;
        _ = old.Lost.CancelAsync();
    }

    internal async ValueTask<(ObservationDisplay Display, CancellationToken Lost)?> ReadObservationDisplayAsync(
        string channel, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_allowGraphics || _maintenance || _blocked || ShuttingDown || _config.WizardPending ||
                _surfaces.Values.Where(s => s.Target.Channel == channel).ToArray() is not [var surface] ||
                surface.Target.Mode != "direct_gpu" || surface.Ended ||
                surface.View is not { Mounted: true, Viewers: 1, State: "connected", Error: null } ||
                !_viewers.TryGetValue(surface.Instance, out var viewer) ||
                !_gpu.TryGetValue(channel, out var gpu) || gpu.Retiring || !surface.Owns(gpu.Lease) ||
                gpu.View is not { Phase: "stream", Sequence: > 0, Error: null } frame ||
                frame.Width != surface.Target.Width || frame.Height != surface.Target.Height ||
                _config.Target(channel, surface.Target.Mode) != surface.Target ||
                _agent?.Require(channel).ObservationIdentity(surface.Target) is not { } agent ||
                !gpu.OwnsGeneration(agent.Generation)) return null;

            if (_observationDisplay is { } previous &&
                (previous.Instance != surface.Instance || previous.Binding != frame.Binding))
                RetireWebObservation(previous.Instance);
            var current = _observationDisplay ??= (surface.Instance, frame.Binding, new CancellationTokenSource());
            var display = new ObservationDisplay(surface.Target.Workspace, Epoch, channel, surface.Target.Version,
                surface.Instance, frame.Binding, gpu.ActiveAdapter, surface.Target.Width, surface.Target.Height,
                viewer, agent.Generation, agent.Session);
            return (display, current.Lost.Token);
        }
        finally { _gate.Release(); }
    }
}
