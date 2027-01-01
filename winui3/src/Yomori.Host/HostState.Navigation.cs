using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private CancellationTokenSource? _navigationStop;
    private sealed record LocalNavigation(Guid Code, Guid Instance, Guid Lease, Guid Binding, int Peer, string Phase, long At);
    private LocalNavigation? _lastNavigation;
    private string? NavigationResult(Guid code, Command c, int peer) =>
        _lastNavigation is { } last && last.Code == code && last.Instance == c.Instance && last.Lease == c.Lease &&
        last.Binding == c.Binding && last.Peer == peer && Environment.TickCount64 - last.At is >= 0 and < 30000
            ? last.Phase : null;
    private bool NavigationAllowed => AllowInput && McpMode == "write" && SkyConfigured;
    // Called only with the host gate. Never take this gate in the agent's write callback.
    private bool NavigationCurrent(SkyReview review)
    {
        if (!ReferenceEquals(_skyReview, review) || !NavigationAllowed || review.Viewer is not { } c ||
            !review.Approved || review.Paused || _active != null || _owner.ActiveBatch != null || _manualGrant != null ||
            _repairOperation != null || _packages.Busy || ShuttingDown || _blocked || _maintenance || _config.WizardPending ||
            Environment.TickCount64 - review.Started is < 0 or >= 30000 || !ManualInput.Focused(c.ViewerWindow ?? 0, review.Peer) ||
            _viewers.GetValueOrDefault(c.Instance) != review.Peer || !_surfaces.TryGetValue(c.Instance, out var session) ||
            !InputSurfaceReady(session, c.Lease, c.Binding) || session.Target.Version != _config.Version ||
            _agent?.All.SingleOrDefault(a => a.Channel == c.Channel) is not { } endpoint ||
            review.Generation == null || endpoint.InspectionGeneration(session.Target) != review.Generation) return false;
        try { _config.CheckCurrent(); return _config.Target(c.Channel, session.Target.Mode) == session.Target; }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
    }
    private async Task<(object, bool)> NavigateSkyAsync(SkyReview review, CancellationToken wait)
    {
        if (review is not { Viewer: { } viewer, Generation: { } generation, Reference: { } reference, View: { } target,
                Navigation: { } key } || !NavigationCurrent(review) || _inputOperation != null || _inspecting.Contains(viewer.Instance) ||
            _entries.ContainsKey(review.Code)) return (new { error = "unavailable" }, true);
        var endpoint = _agent!.All.Single(a => a.Channel == viewer.Channel);
        var stream = _gpu[viewer.Channel!];
        var adapter = stream.ActiveAdapter;
        var entry = new Entry(new Command("sky-navigation", review.Code, Channel: viewer.Channel, Instance: viewer.Instance), "pending");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(wait);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(0, 30000 - (Environment.TickCount64 - review.Started))));
        Save(entry);
        _inputOperation = review.Code;
        _navigationStop = cancel;
        bool Current() => !cancel.IsCancellationRequested && ManualInput.Focused(viewer.ViewerWindow ?? 0, review.Peer) &&
            stream.ActiveAdapter == adapter && stream.View.Binding == viewer.Binding && McpMode == "write";
        WorkspaceAgent.KeyOutcome outcome = new("unknown", false);
        _gate.Release();
        try { outcome = await endpoint.NavigateAsync(generation, adapter, target, reference, key, Current, cancel.Token); }
        catch (Exception error) { Yomori.Services.FailureLog.Write("workspace.navigation-unconfirmed", code: error.HResult, localOnly: true); }
        finally { await _gate.WaitAsync(); }
        _navigationStop = null;
        _inputOperation = null;
        bool uncertain = !outcome.Released || outcome.Delivery == "unknown";
        var phase = !outcome.Released ? "release_unknown" : outcome.Delivery == "delivered" ? "delivered_released" : outcome.Delivery;
        if (outcome.Delivery == "delivered") _skyReview = review with { Remaining = 4 };
        _lastNavigation = new(review.Code, viewer.Instance, viewer.Lease, viewer.Binding, review.Peer, phase, Environment.TickCount64);
        EndSkyReview(phase);
        try { Save(entry with { State = uncertain ? "uncertain" : outcome.Delivery == "delivered" ? "queued" : "rejected" }); }
        catch { Block(); throw; }
        if (uncertain) Block();
        Changed("sky-navigation", review.Code.ToString("N"));
        return (SkyStatus(_skyReceipts[^1]), uncertain || outcome.Delivery != "delivered");
    }
}
