using System.Diagnostics.CodeAnalysis;

namespace Yomori.Lan;

// Host-only snapshots. TargetGeneration identifies one locally displayed window with a dedicated
// source. The Host must replace it on any identity, viewer, binding or geometry change (plan §7.2).
// A missing/ambiguous window or a desktop has no target. Never accept these records from the wire.
internal sealed record WebObservationTarget(Guid DeviceId, Guid ConnectionId, Guid Workspace, Guid Epoch,
    string Channel, Guid TargetGeneration)
{
    public override string ToString() => nameof(WebObservationTarget);
}

// Projected by the trusted session owner from the paired grant and this connection's lifetime.
internal sealed record WebObservationConnection(Guid DeviceId, Guid ConnectionId, Guid Workspace,
    IReadOnlyList<string> Channels, DateTimeOffset ExpiresAt, CancellationToken Revoked, CancellationToken Disconnected)
{
    public override string ToString() => nameof(WebObservationConnection);
}

// Both timestamps come from the same Host TimeProvider. This is evidence for a separate input
// decision, never an input grant. There is no frame data or local transport material here.
internal sealed record WebObservationFrame(WebObservationTarget Target, Guid ObservationId, long Sequence,
    long CapturedAt, long SentAt, CancellationToken Revoked)
{
    public override string ToString() => nameof(WebObservationFrame);
}

internal enum WebObservationState { Idle, Pending, Opening, Streaming, StoppingOpen, AwaitingRelease }

// One owner per Host workspace, shared by all devices and connections. No Web or capture entry point.
internal sealed class WebObservationLease : IDisposable
{
    private static readonly TimeSpan ApprovalWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ContactLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FrameLimit = TimeSpan.FromSeconds(1);

    private sealed class Attempt(WebObservationTarget target, WebObservationConnection connection, long now)
    {
        public readonly Guid Id = Guid.NewGuid();
        public readonly WebObservationTarget Target = target;
        public readonly DateTimeOffset ExpiresAt = connection.ExpiresAt;
        public readonly CancellationToken Session = connection.Revoked, Connection = connection.Disconnected;
        public readonly CancellationTokenSource Stopped = new();
        public CancellationTokenRegistration SessionRegistration, ConnectionRegistration;
        public WebObservationState State = WebObservationState.Pending;
        public long Started = now, LastContact = now, LastSequence, LastCapture;
        // Keep only bounded send evidence. A return trip may span several newer frames.
        public readonly Queue<WebObservationFrame> Sent = new();
        public WebObservationFrame? Acknowledged;
    }

    private readonly object _gate = new();
    private readonly Guid _workspace, _epoch;
    private readonly bool _enabled;
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private Attempt? _active;
    private bool _disposed;

    public WebObservationLease(Guid workspace, Guid epoch, bool enabled = false, TimeProvider? clock = null)
    {
        if (workspace == Guid.Empty || epoch == Guid.Empty) throw new ArgumentException("Missing Host identity.");
        _workspace = workspace;
        _epoch = epoch;
        _enabled = enabled;
        _clock = clock ?? TimeProvider.System;
        _timer = _clock.CreateTimer(CheckLifetime, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public WebObservationState State
    {
        get { lock (_gate) { CheckLocked(); return _active?.State ?? WebObservationState.Idle; } }
    }

    public bool TryRequest(WebObservationConnection connection, WebObservationTarget? target, out Guid id)
    {
        lock (_gate)
        {
            id = Guid.Empty;
            CheckLocked();
            if (!_enabled || _disposed || _active != null || connection == null || target == null ||
                target.Workspace != _workspace || connection.Workspace != _workspace || target.Epoch != _epoch ||
                target.DeviceId == Guid.Empty || target.DeviceId != connection.DeviceId ||
                target.ConnectionId == Guid.Empty || target.ConnectionId != connection.ConnectionId ||
                target.TargetGeneration == Guid.Empty || string.IsNullOrWhiteSpace(target.Channel) ||
                connection.Channels == null || !connection.Channels.Contains(target.Channel, StringComparer.Ordinal) ||
                !connection.Revoked.CanBeCanceled || !connection.Disconnected.CanBeCanceled ||
                connection.Revoked.IsCancellationRequested || connection.Disconnected.IsCancellationRequested ||
                connection.ExpiresAt <= _clock.GetUtcNow()) return false;

            var attempt = new Attempt(target, connection, _clock.GetTimestamp());
            // A registration may run synchronously. Publish after both are installed, then recheck.
            attempt.SessionRegistration = attempt.Session.UnsafeRegister(CheckLifetime, null);
            attempt.ConnectionRegistration = attempt.Connection.UnsafeRegister(CheckLifetime, null);
            _active = attempt;
            CheckLocked(arm: true);
            if (_active == null) return false;
            id = attempt.Id;
            return true;
        }
    }

    // Only the local decision can begin an open. Even a failed or cancelled open must report its
    // completion and confirm cleanup; neither a late decision nor a late open can start a new one.
    public bool ApproveLocally(Guid id, WebObservationTarget? current, bool approved, out CancellationToken stopped)
    {
        lock (_gate)
        {
            stopped = new CancellationToken(true);
            CheckLocked();
            if (_active is not { State: WebObservationState.Pending } a || a.Id != id) return false;
            if (!approved || current != a.Target) { StopLocked(a); return false; }
            a.Started = a.LastContact = _clock.GetTimestamp();
            a.State = WebObservationState.Opening;
            CheckLocked(arm: true);
            if (a.Stopped.IsCancellationRequested)
            {
                // The caller has not received permission to start, so no open callback is due.
                _active = null;
                return false;
            }
            stopped = a.Stopped.Token;
            return true;
        }
    }

    public bool CompleteOpen(Guid id, WebObservationTarget? current, bool succeeded)
    {
        lock (_gate)
        {
            CheckLocked();
            if (_active is not { } a || a.Id != id ||
                a.State is not (WebObservationState.Opening or WebObservationState.StoppingOpen)) return false;
            if (a.State == WebObservationState.StoppingOpen || !succeeded || current != a.Target)
            {
                StopLocked(a);
                a.State = WebObservationState.AwaitingRelease;
                return false;
            }
            a.LastCapture = _clock.GetTimestamp();
            a.State = WebObservationState.Streaming;
            return true;
        }
    }

    // A heartbeat can reset only the contact timeout, never the approval or pairing deadline.
    public bool TryRenew(Guid id, WebObservationTarget? current)
    {
        lock (_gate)
        {
            if (!StreamingLocked(id, current, out var a)) return false;
            a.LastContact = _clock.GetTimestamp();
            return true;
        }
    }

    // Called at the trusted sender's dispatch boundary. The sender must observe the stop token,
    // discard buffered frames on cancellation and revoke on transport failure.
    public bool TryRecordSentFrame(Guid id, WebObservationTarget? current, long sequence, long capturedAt)
    {
        lock (_gate)
        {
            if (!StreamingLocked(id, current, out var a)) return false;
            var now = _clock.GetTimestamp();
            if (sequence <= a.LastSequence || capturedAt < a.LastCapture || capturedAt > now ||
                _clock.GetElapsedTime(capturedAt, now) >= FrameLimit) return false;
            a.LastSequence = sequence;
            a.LastCapture = capturedAt;
            if (a.Sent.Count == 64) a.Sent.Dequeue();
            a.Sent.Enqueue(new(a.Target, a.Id, sequence, capturedAt, now, a.Stopped.Token));
            return true;
        }
    }

    public bool TryAcknowledge(Guid id, WebObservationTarget? current, long sequence)
    {
        lock (_gate)
        {
            if (!StreamingLocked(id, current, out var a)) return false;
            var frame = a.Sent.FirstOrDefault(f => f.Sequence == sequence);
            if (frame == null || !Fresh(frame)) return false;
            while (a.Sent.TryPeek(out var sent) && sent.Sequence <= sequence) a.Sent.Dequeue();
            a.Acknowledged = frame;
            return true;
        }
    }

    public bool TryGetAcknowledgedFrame(WebObservationTarget current, [NotNullWhen(true)] out WebObservationFrame? frame)
    {
        lock (_gate)
        {
            CheckLocked();
            frame = null;
            if (_active is not { State: WebObservationState.Streaming, Acknowledged: { } ack } ||
                current != ack.Target || !Fresh(ack)) return false;
            frame = ack;
            return true;
        }
    }

    public bool Revoke(Guid id)
    {
        lock (_gate)
        {
            if (_active is not { } a || a.Id != id || a.Stopped.IsCancellationRequested) return false;
            StopLocked(a);
            return true;
        }
    }

    // The Host confirms only after any associated input, encoder, connection and source have drained.
    public bool ConfirmReleased(Guid id, bool released)
    {
        lock (_gate)
        {
            if (!released || _active is not { State: WebObservationState.AwaitingRelease } a || a.Id != id) return false;
            _active = null;
            return true;
        }
    }

    private bool Fresh(WebObservationFrame frame) =>
        _clock.GetElapsedTime(frame.CapturedAt, _clock.GetTimestamp()) < FrameLimit;

    private bool StreamingLocked(Guid id, WebObservationTarget? current, [NotNullWhen(true)] out Attempt? attempt)
    {
        CheckLocked();
        attempt = null;
        if (_active is not { State: WebObservationState.Streaming } a || a.Id != id) return false;
        if (current != a.Target) { StopLocked(a); return false; }
        attempt = a;
        return true;
    }

    private void CheckLifetime(object? _)
    {
        lock (_gate) CheckLocked(arm: true);
    }

    // A successful heartbeat may leave an earlier alarm in place. Recheck at that alarm instead
    // of reprogramming the timer for every input query, send or acknowledgement.
    private void CheckLocked(bool arm = false)
    {
        if (_active is not { } a || a.Stopped.IsCancellationRequested) return;
        var now = _clock.GetTimestamp();
        var pending = a.State == WebObservationState.Pending;
        var remaining = (pending ? ApprovalWindow : MaxDuration) - _clock.GetElapsedTime(a.Started, now);
        var session = a.ExpiresAt - _clock.GetUtcNow();
        if (session < remaining) remaining = session;
        if (!pending)
        {
            var contact = ContactLimit - _clock.GetElapsedTime(a.LastContact, now);
            if (contact < remaining) remaining = contact;
        }
        if (a.Session.IsCancellationRequested || a.Connection.IsCancellationRequested || remaining <= TimeSpan.Zero)
            StopLocked(a);
        else if (arm)
            _timer.Change(remaining < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : remaining,
                Timeout.InfiniteTimeSpan);
    }

    private void StopLocked(Attempt a)
    {
        if (a.Stopped.IsCancellationRequested) return;
        a.SessionRegistration.Unregister();
        a.ConnectionRegistration.Unregister();
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        a.Sent.Clear();
        a.Acknowledged = null;
        // CancelAsync marks the token before returning, without calling input or media code under _gate.
        _ = a.Stopped.CancelAsync();
        if (a.State == WebObservationState.Pending) _active = null;
        else a.State = a.State == WebObservationState.Opening ? WebObservationState.StoppingOpen : WebObservationState.AwaitingRelease;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_active is { } a) StopLocked(a);
            _timer.Dispose();
        }
    }
}
