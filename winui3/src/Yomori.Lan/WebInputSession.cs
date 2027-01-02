using System.Runtime.CompilerServices;
using Connection = Yomori.Lan.WebObservationSession.Connection;

[assembly: InternalsVisibleTo("WebInputSessionChecks")]

namespace Yomori.Lan;

// One per workspace. The trusted Bridge attaches the W4 owner built with Lease and reads
// Connection.ApprovedPrompt. Neither a target snapshot nor a frame sequence is a wire input.
internal sealed class WebInputSession : IDisposable
{
    private sealed class Attempt(Guid operation, Connection connection, WebObservationTarget target)
    {
        internal readonly Guid Operation = operation;
        internal readonly Connection Connection = connection;
        internal readonly WebObservationTarget Target = target;
        internal readonly CancellationTokenSource Stopped = new();
        internal readonly TaskCompletionSource<bool> Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Approved, Sending;
    }

    private readonly object _gate;
    private readonly IAsyncWebInputHost? _asyncHost;
    private readonly IWebInputApproval _approval;
    private readonly TimeProvider _clock;
    private WebObservationSession? _observation;
    private (Connection Owner, CancellationTokenSource Stop)? _preparing;
    private Attempt? _active;
    // Keep one terminal result without retaining the closed W4 connection and its SDP.
    private (Guid Operation, WeakReference<Connection>? Owner, bool Released) _last;
    private bool _closed;
    internal WebInputLease Lease { get; }

    internal WebInputSession(IWebInputHost host, IWebInputApproval approval, TimeProvider clock, bool enabled = false)
    {
        _gate = host.Gate;
        _asyncHost = host as IAsyncWebInputHost;
        _approval = approval;
        _clock = clock;
        _closed = !enabled;
        Lease = new(host, Read, clock, enabled, Complete, Invalidate);
    }

    internal bool Attach(WebObservationSession observation)
    {
        lock (_gate)
        {
            if (_closed || _observation != null || observation == null) return false;
            _observation = observation;
            return true;
        }
    }

    private bool Read(WebObservationTarget target, out WebObservationFrame? frame)
    {
        frame = null;
        return !_closed && _observation != null && _observation.TryGetAcknowledgedFrame(target, out frame);
    }

    internal async Task<Guid?> RequestAsync(Connection connection, WebObservationPrompt source, uint rtpTimestamp,
        WebInputIntent intent) =>
        (await RequestWithResultAsync(connection, source, rtpTimestamp, intent).ConfigureAwait(false)).Operation;

    // A denied request either never occupied anything or joins its own exact release.
    // Never query a connection's previous stop to infer the outcome of a new request.
    internal async Task<(Guid? Operation, bool Released)> RequestWithResultAsync(Connection connection,
        WebObservationPrompt source, uint rtpTimestamp, WebInputIntent intent)
    {
        // Revalidate W4 outside the Host gate. Even a field-for-field copy is not the
        // connection's trusted snapshot. Check revocation again at the point of consumption.
        if (connection == null || source == null || !ReferenceEquals(source, connection.ApprovedPrompt)) return (null, true);
        WebObservationTarget target;
        WebObservationFrame? frame;
        DateTimeOffset deadline;
        CancellationTokenSource preparation;
        lock (_gate)
        {
            if (_closed || _active != null || _preparing != null || Lease.NeedsVerification || _observation == null || !intent.Valid ||
                connection.Invalidated || source.ObservationId == Guid.Empty ||
                source.ObservationId != connection.ObservationId) return (null, true);
            var grant = connection.Grant;
            if (grant.DeviceId != source.DeviceId || grant.Workspace != source.Workspace || grant.Revoked.IsCancellationRequested ||
                !grant.Channels.Contains(source.Channel, StringComparer.Ordinal) || grant.ExpiresAt <= _clock.GetUtcNow())
                return (null, true);
            target = new WebObservationTarget(grant.DeviceId, source.ConnectionId, grant.Workspace, source.Epoch,
                source.Channel, source.TargetGeneration);
            deadline = _clock.GetUtcNow().AddSeconds(60);
            if (deadline > grant.ExpiresAt) deadline = grant.ExpiresAt;
            if (!_observation.TryConsumeAcknowledgedFrame(target, rtpTimestamp, out frame) || frame == null ||
                frame.ObservationId != connection.ObservationId || connection.Invalidated || !Lease.Fresh(frame))
                return (null, true);
            preparation = CancellationTokenSource.CreateLinkedTokenSource(connection.Stopped, frame.Revoked);
            _preparing = (connection, preparation);
        }

        // Preparing inspects only this consumed frame. Stop during inspection cannot create
        // a reservation or a prompt, even if the provider ignores cancellation and replies late.
        bool prepared = true;
        if (_asyncHost != null)
        {
            try
            {
                prepared = await _asyncHost.PrepareAsync(target, frame, preparation.Token)
                    .WaitAsync(preparation.Token).ConfigureAwait(false);
                prepared = prepared && ReferenceEquals(source, connection.ApprovedPrompt);
            }
            catch (Exception) { prepared = false; }
        }

        Attempt attempt;
        Task<bool> decision;
        lock (_gate)
        {
            _preparing = null;
            prepared &= !preparation.IsCancellationRequested;
            preparation.Dispose();
            if (!prepared || _closed || _active != null || connection.Invalidated || deadline <= _clock.GetUtcNow() ||
                Lease.Request(target, intent, frame, out var reserved) is not { } operation) return (null, true);

            attempt = _active = new(operation, connection, target);
            var prompt = new WebInputPrompt(operation, target, reserved!.Instance, reserved.Binding,
                reserved.ConfigVersion, source.WindowTitle, intent, deadline);
            // Register the desktop request atomically with respect to StopAsync. The decision
            // itself never holds the Host gate.
            try
            {
                var stopped = attempt.Stopped.Token;
                decision = _approval.ApproveAsync(prompt, stopped).WaitAsync(stopped);
            }
            catch (Exception) { decision = Task.FromResult(false); }
        }

        bool approved;
        try { approved = await decision.ConfigureAwait(false); }
        catch (Exception) { approved = false; }
        lock (_gate)
        {
            if (_active == attempt && Lease.Confirm(attempt.Operation, approved && !connection.Invalidated))
            {
                attempt.Approved = true;
                return (attempt.Operation, false);
            }
        }
        return (null, await attempt.Released.Task.ConfigureAwait(false));
    }

    internal async Task<bool> SendAsync(Connection connection, Guid operation, long sequence, uint rtpTimestamp,
        WebInputAction action, double x = 0, double y = 0)
    {
        Attempt attempt;
        Task<bool> receipt;
        lock (_gate)
        {
            // Reject a different connection before it can consume the owner's reference. Never
            // queue actions while waiting for approval or an earlier receipt.
            if (_closed || _active is not { Approved: true, Sending: false } current || current.Connection != connection ||
                current.Operation != operation || connection.Invalidated ||
                !_observation!.TryConsumeAcknowledgedFrame(current.Target, rtpTimestamp, out var frame) ||
                frame == null || frame.ObservationId != connection.ObservationId) return false;
            attempt = current;
            attempt.Sending = true;
            // Lease checks the consumed sequence against live evidence again under this same
            // gate. A newer acknowledgement may invalidate a step, never replace its frame.
            receipt = Lease.SendAsync(attempt.Target, new(operation, sequence, frame.Sequence, action, x, y),
                attempt.Stopped.Token, frame);
        }
        try { return await receipt.ConfigureAwait(false); }
        finally { lock (_gate) attempt.Sending = false; }
    }

    // A watchdog may have finished the original operation just before a desktop stop.
    internal Task<bool> StopAsync(Guid operation)
    {
        lock (_gate)
            return _last.Operation == operation ? Task.FromResult(_last.Released) : Lease.RevokeAsync(operation);
    }

    // A peer cancelling during the desktop prompt does not yet have an operation ID. Only
    // the exact authenticated W4 connection can stop its current attempt or query its result.
    internal Task<bool> StopAsync(Connection connection)
    {
        lock (_gate)
        {
            if (_preparing is { } pending)
            {
                if (!ReferenceEquals(connection, pending.Owner)) return Task.FromResult(false);
                _ = pending.Stop.CancelAsync();
                return Task.FromResult(true);
            }
            if (_active is { } attempt)
                return ReferenceEquals(connection, attempt.Connection) ? Lease.RevokeAsync(attempt.Operation) : Task.FromResult(false);
            return Task.FromResult(_last.Released && _last.Owner != null && _last.Owner.TryGetTarget(out var owner) &&
                ReferenceEquals(connection, owner));
        }
    }

    // Subscribe without stopping anything. A tap, watchdog or desktop stop can finish
    // between the decision and this subscription. Never follow a replacement attempt.
    internal Task<bool> WhenStoppedAsync(Connection connection, Guid operation)
    {
        lock (_gate)
        {
            if (_active is { } attempt && attempt.Operation == operation && ReferenceEquals(attempt.Connection, connection))
                return attempt.Released.Task;
            return Task.FromResult(_last.Operation == operation && _last.Released && _last.Owner != null &&
                _last.Owner.TryGetTarget(out var owner) && ReferenceEquals(connection, owner));
        }
    }

    // The synchronous verifier may block its caller. Never abandon a committed Vacate.
    internal Task<bool> VerifyReleasedLocallyAsync(Guid operation, CancellationToken cancelled) =>
        Task.Run(async () =>
        {
            lock (_gate)
                if (_last.Operation != operation || _last.Released) return false;
            if (!await Lease.ConfirmReleasedLocallyAsync(operation, cancelled).ConfigureAwait(false)) return false;
            lock (_gate)
            {
                if (_last.Operation == operation) _last.Released = true;
                return true;
            }
        });

    private void Invalidate(Guid operation)
    {
        if (_active is not { } attempt || attempt.Operation != operation) return;
        attempt.Approved = false;
        _ = CancelAsync(attempt.Stopped);
    }

    private void Complete(Guid operation, bool released)
    {
        if (_active is not { } attempt || attempt.Operation != operation) return;
        _active = null;
        _last = (operation, new(attempt.Connection), released);
        attempt.Released.TrySetResult(released);
        try { _approval.Complete(operation, released); }
        catch (Exception) { _closed = true; }
        if (_asyncHost == null) _ = CancelAsync(attempt.Stopped);
    }

    private static async Task CancelAsync(CancellationTokenSource stopped)
    {
        try { await stopped.CancelAsync().ConfigureAwait(false); }
        catch (Exception) { /* The operation has already been invalidated. */ }
        finally { stopped.Dispose(); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            if (_preparing is { } pending) _ = pending.Stop.CancelAsync();
            Lease.Dispose();
            _observation = null;
        }
    }
}
