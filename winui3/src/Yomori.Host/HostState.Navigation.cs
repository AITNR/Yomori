using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private CancellationTokenSource? _navigationStop;
    private sealed record LocalNavigation(Guid Code, Guid Instance, Guid Lease, Guid Binding, int Peer,
        long? Window, string? Channel, string Phase, long At);
    private readonly List<LocalNavigation> _localNavigation = [];
    private void RememberNavigation(SkyReview review, string phase)
    {
        if (review is not { Approved: true, Viewer: { } viewer } || review.Navigation == null && !review.Preview) return;
        long now = Environment.TickCount64;
        _localNavigation.RemoveAll(r => now - r.At >= 30000);
        if (phase is "revoked" or "expired" or "cancelled" or "handed_off") phase = "ended";
        if (review.Preview) phase = $"images-ended:{5 - review.Remaining}/{(review.Frames ? 5 : 1)}";
        if (review.Sequence is { } plan) phase += $":{5 - review.Remaining}/{plan.Count}";
        _localNavigation.Add(new(review.Code, viewer.Instance, viewer.Lease, viewer.Binding, review.Peer,
            viewer.ViewerWindow, viewer.Channel, phase, now));
    }
    private string? NavigationResult(Guid code, Command c, int peer) =>
        _localNavigation.FirstOrDefault(r => r.Code == code && r.Instance == c.Instance && r.Lease == c.Lease &&
            r.Binding == c.Binding && r.Peer == peer && r.Window == c.ViewerWindow && r.Channel == c.Channel &&
            Environment.TickCount64 - r.At is >= 0 and < 30000)?.Phase;
    private bool NavigationAllowed => !WebInputFrozen && AllowInput && McpMode == "write" && SkyConfigured;
    // Called only with the host gate. Never take this gate in the agent's write callback.
    private bool NavigationCurrent(SkyReview review)
    {
        if (!ReferenceEquals(_skyReview, review) || !NavigationAllowed || review.Viewer is not { } c ||
            !review.Approved || review.Paused || _active != null || _owner.ActiveBatch != null || _manualGrant != null ||
            _repairOperation != null || _packages.Busy || ShuttingDown || _blocked || _maintenance || _config.WizardPending ||
            review.ContactLost() || Environment.TickCount64 - review.Started is < 0 or >= 30000 || !ManualInput.Focused(c.ViewerWindow ?? 0, review.Peer) ||
            _viewers.GetValueOrDefault(c.Instance) != review.Peer || !_surfaces.TryGetValue(c.Instance, out var session) ||
            !InputSurfaceReady(session, c.Lease, c.Binding) || session.Target.Version != _config.Version ||
            _agent?.All.SingleOrDefault(a => a.Channel == c.Channel) is not { } endpoint ||
            review.Generation == null || endpoint.InspectionGeneration(session.Target) != review.Generation) return false;
        try { _config.CheckCurrent(); return _config.Target(c.Channel, session.Target.Mode) == session.Target; }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
    }
    private async Task<(object, bool)> NavigateSkyAsync(SkyReview review, string key, CancellationToken wait)
    {
        if (review is not { Viewer: { } viewer, Generation: { } generation, Reference: { } reference, View: { } target,
                Navigation: not null } || !NavigationCurrent(review) || _inputOperation != null || _inspecting.Contains(viewer.Instance) ||
            (review.Sequence == null && _entries.ContainsKey(review.Code))) return (new { error = "unavailable" }, true);
        var endpoint = _agent!.All.Single(a => a.Channel == viewer.Channel);
        var stream = _gpu[viewer.Channel!];
        var adapter = stream.ActiveAdapter;
        // The public review spans multiple steps. Journal one independent intent per
        // step without persisting a capability, a direction, or a replayable sequence.
        var operation = review.Sequence == null ? review.Code : Guid.NewGuid();
        var entry = new Entry(new Command("sky-navigation", operation, Channel: viewer.Channel, Instance: viewer.Instance), "pending");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(wait);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(0, 30000 - (Environment.TickCount64 - review.Started))));
        Save(entry);
        _inputOperation = operation;
        _navigationStop = cancel;
        bool Current() => !cancel.IsCancellationRequested && !review.ContactLost() &&
            ManualInput.Focused(viewer.ViewerWindow ?? 0, review.Peer) &&
            stream.ActiveAdapter == adapter && stream.View.Binding == viewer.Binding && McpMode == "write";
        WorkspaceAgent.KeyOutcome outcome = new("unknown", false);
        _gate.Release();
        try { outcome = await endpoint.NavigateAsync(generation, adapter, target, reference, key, Current, cancel.Token); }
        catch (Exception error) { Yomori.Services.FailureLog.Write("workspace.navigation-unconfirmed", code: error.HResult, localOnly: true); }
        finally { await _gate.WaitAsync(); }
        if (ReferenceEquals(_navigationStop, cancel))
        {
            _navigationStop = null;
            if (_inputOperation == operation) _inputOperation = null;
        }
        bool uncertain = !outcome.Released || outcome.Delivery == "unknown";
        var phase = !outcome.Released ? "release_unknown" : outcome.Delivery == "delivered" ? "delivered_released" : outcome.Delivery;
        try { Save(entry with { State = uncertain ? "uncertain" : outcome.Delivery == "delivered" ? "queued" : "rejected" }); }
        catch { EndSkyReview("unknown"); Block(); throw; }
        NavigationSequence? next = null;
        try
        {
            if (review.Sequence is { } plan && !uncertain && outcome.Delivery == "delivered")
                next = plan.Advance(outcome.Delivery, outcome.Released, Current() && NavigationCurrent(review));
        }
        catch (Exception error)
        {
            // The completed step must never become executable again, even if a target check fails.
            Yomori.Services.FailureLog.Write("workspace.navigation-recheck", code: error.HResult, localOnly: true);
        }
        if (outcome.Delivery == "delivered") _skyReview = review with { Remaining = review.Remaining - 1 };
        if (next != null)
        {
            _skyReview = _skyReview! with { Sequence = next };
            Changed("sky-navigation", operation.ToString("N"));
            return (SkyStatus(_skyReview), false);
        }
        if (review.Sequence is { } sequence && outcome.Delivery == "delivered" && outcome.Released && sequence.Delivered + 1 < sequence.Count)
            phase = "partial_released";
        EndSkyReview(phase);
        if (uncertain) Block();
        Changed("sky-navigation", operation.ToString("N"));
        return (SkyStatus(_skyReceipts[^1]), phase != "delivered_released");
    }
}
