using System.Net;

namespace Yomori.Lan;

// One trusted owner per workspace. No production registration until the capture, selected ICE
// pair, browser presentation and resource release checks have passed on real windows/devices.
internal sealed partial class WebObservationSession : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly IPairingSessionStore _sessions;
    private readonly LanEndpointOptions _endpoint;
    private readonly IWebObservationApproval _approval;
    private readonly IWebObservationPlatform _platform;
    private readonly WebInputLease? _input;
    private readonly TimeProvider _clock;
    private readonly WebObservationLease _lease;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly bool _enabled;
    private Connection? _active;
    private bool _unverified, _disposed;

    internal WebObservationSession(IPairingSessionStore sessions, LanEndpointOptions endpoint,
        IWebObservationApproval approval, IWebObservationPlatform platform, WebInputLease? input,
        bool enabled = false, TimeProvider? clock = null)
    {
        _sessions = sessions;
        _endpoint = endpoint;
        _approval = approval;
        _platform = platform;
        _input = input;
        _clock = clock ?? TimeProvider.System;
        _enabled = enabled;
        _lease = new(endpoint.Workspace, endpoint.Epoch, enabled, _clock);
    }

    internal LanEndpointOptions Endpoint => _endpoint;
    internal bool NeedsVerification { get { lock (_gate) return _unverified; } }

    // The cookie is consumed here, never retained. The peer address and disconnect lifetime
    // come from the authenticated WSS connection on the already validated private endpoint.
    internal Connection? Bind(string cookie, Guid connectionId, IPAddress peerAddress, CancellationToken disconnected)
    {
        if (!_enabled || connectionId == Guid.Empty || !disconnected.CanBeCanceled || disconnected.IsCancellationRequested ||
            !IPAddress.TryParse(_endpoint.Address, out var local) ||
            !LanEndpoint.Allows(local, _endpoint.PrefixLength, local, peerAddress) ||
            _sessions.Authorize(cookie) is not { } grant || grant.Workspace != _endpoint.Workspace ||
            grant.DeviceId == Guid.Empty || grant.ExpiresAt <= _clock.GetUtcNow() ||
            !grant.Revoked.CanBeCanceled || grant.Revoked.IsCancellationRequested) return null;
        lock (_gate)
        {
            if (_disposed || _unverified) return null;
            return new(this, grant, connectionId, local, new IPAddress(peerAddress.GetAddressBytes()), disconnected);
        }
    }

    private bool Claim(Connection connection, WebObservationConnection identity, WebObservationTarget target)
    {
        lock (_gate)
        {
            if (_disposed || _unverified || _active != null || !_lease.TryRequest(identity, target, out var id)) return false;
            connection.ObservationId = id;
            _active = connection;
            return true;
        }
    }

    internal Task<bool> StopAsync(Guid observationId)
    {
        Connection? active;
        lock (_gate) active = _active;
        if (active == null || observationId != active.ObservationId) return Task.FromResult(false);
        active.Stop();
        return active.Released;
    }

    // Only the independent W5 decision can use this evidence. No input permission is granted here.
    internal bool TryGetAcknowledgedFrame(WebObservationTarget target, out WebObservationFrame? frame)
    {
        lock (_gate)
        {
            frame = null;
            return !_disposed && _active is { Invalidated: false } && _lease.TryGetAcknowledgedFrame(target, out frame);
        }
    }

    // Intended for a future W5 adapter. Never take a sequence from the browser or silently
    // substitute the latest frame. The independent local input decision is still required.
    internal bool TryConsumeAcknowledgedFrame(WebObservationTarget target, uint rtpTimestamp,
        out WebObservationFrame? frame)
    {
        lock (_gate)
        {
            frame = null;
            return !_disposed && _active != null && _active.TryConsumeAcknowledgedFrame(target, rtpTimestamp, out frame);
        }
    }

    private bool Finish(Guid id, bool opening, bool inputReleased, bool mediaReleased)
    {
        bool released = inputReleased && mediaReleased;
        bool inputOnly = opening && !inputReleased && mediaReleased;
        if (opening) released = _lease.ConfirmReleased(id, released);
        try { _approval.Complete(id, released); }
        catch (Exception) { released = inputOnly = false; }
        lock (_gate)
        {
            _unverified = !released;
            _active = null;
        }
        if (inputOnly) _input!.AfterVerification(id, () => InputVerified(id));
        return released;
    }

    // The original stop result stays false. Only a verified W5 release for this very
    // observation can clear an input-only freeze. No media release is attempted again.
    private void InputVerified(Guid id)
    {
        lock (_gate)
            if (_disposed || !_unverified || !_lease.ConfirmReleased(id, true)) return;
        try { _approval.Complete(id, true); }
        catch (Exception) { return; }
        lock (_gate) _unverified = false;
    }

    public async ValueTask DisposeAsync()
    {
        Connection? active;
        lock (_gate)
        {
            _disposed = true;
            active = _active;
        }
        _ = _shutdown.CancelAsync();
        if (active != null) await active.DisposeAsync().ConfigureAwait(false);
        _lease.Dispose();
    }
}
