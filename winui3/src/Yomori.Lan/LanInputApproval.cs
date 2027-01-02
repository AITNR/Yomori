namespace Yomori.Lan;

// Authenticated desktop only. No operation, action, coordinates, window handle or credentials.
public sealed record LanInputReview(Guid ReviewId, Guid DeviceId, string DeviceName, Guid ConnectionId,
    Guid Workspace, Guid Epoch, string Channel, Guid TargetGeneration, Guid Instance, Guid Binding,
    string ConfigVersion, string WindowTitle, string Gesture, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(LanInputReview);
}

public enum LanInputPhase { Idle, Pending, Approved, Stopping, ReleaseUnknown, VerifyingRelease }
public sealed record LanInputStatus(bool Enabled, LanInputPhase Phase, LanInputReview? Review, bool CanVerify = false);

// Trusted W5 owner only, after checking a fresh W4 frame and reserving this operation.
// ExpiresAt is the original deadline, never a renewal from the time of approval.
internal sealed record WebInputPrompt(Guid Operation, WebObservationTarget Target, Guid Instance, Guid Binding,
    string ConfigVersion, string WindowTitle, WebInputIntent Intent, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(WebInputPrompt);
}

internal interface IWebInputApproval
{
    // stopped covers W4, connection and target invalidation. Recheck the original operation,
    // evidence and occupancy under the owner gate before confirming or sending anything.
    // The owner must also release reservations for requests refused at entry.
    Task<bool> ApproveAsync(WebInputPrompt prompt, CancellationToken stopped);
    void Complete(Guid operation, bool released);
}

public sealed partial class PairingSessionStore
{
    // Never trust a caller-supplied device label or replacement revocation token.
    internal (string Name, DateTimeOffset ExpiresAt, CancellationToken Revoked)? InputDevice(WebObservationTarget target)
    {
        lock (_gate)
        {
            Expire();
            if (_stopped || target.Workspace != _workspace) return null;
            var session = _sessions.Values.SingleOrDefault(s => s.Device.DeviceId == target.DeviceId);
            if (session == null || session.Device.Confirmation != null ||
                !session.Device.Channels.Contains(target.Channel, StringComparer.Ordinal)) return null;
            return (session.Device.DeviceName, session.Device.ExpiresAt, session.Revoked.Token);
        }
    }
}

internal sealed class LanInputApproval(LanEndpointOptions options, PairingSessionStore store,
    TimeProvider? clock = null) : IWebInputApproval
{
    private sealed class Attempt(Guid operation, LanInputReview review, long started, TimeSpan remaining,
        CancellationToken stopped, CancellationToken revoked)
    {
        internal readonly Guid Operation = operation;
        internal readonly LanInputReview Review = review;
        internal readonly long Started = started;
        internal readonly TimeSpan Remaining = remaining;
        internal readonly CancellationToken Stopped = stopped, Revoked = revoked;
        internal readonly TaskCompletionSource<bool> Decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal LanInputPhase Phase = LanInputPhase.Pending;
        internal CancellationTokenRegistration Disconnect, Unpair;
        internal ITimer? Deadline;

        internal void Disarm()
        {
            // A callback may be waiting on this same gate. Never wait for it here.
            Disconnect.Unregister();
            Unpair.Unregister();
            Deadline?.Dispose();
        }
    }

    private readonly object _gate = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private Func<Guid, Task<bool>>? _stop;
    private Func<Guid, CancellationToken, Task<bool>>? _verify;
    private CancellationTokenSource? _verification;
    private Attempt? _active;
    private bool _enabled, _closed;
    internal bool Available { get { lock (_gate) return !_closed && _stop != null; } }

    internal bool SealRegistration()
    {
        lock (_gate)
        {
            if (_stop == null) _closed = true;
            return !_closed;
        }
    }

    // Register once before ReadyAsync. Stop synchronously invalidates the original operation,
    // including a pending reservation, then separately reports release. Never wait on the UI.
    // Verification must check the original target and operation under the owner's occupancy lock.
    // Check cancellation immediately before committing release there. A committed release must
    // return true even if its reply is delayed. Verification must never send another key-up.
    internal bool Bind(Func<Guid, Task<bool>> stop, bool hostAuthorized, bool trustedComponentsReady, bool inputVerified,
        Func<Guid, CancellationToken, Task<bool>>? verifyReleasedLocally = null)
    {
        lock (_gate)
        {
            if (_closed || _stop != null || stop == null || !hostAuthorized || !trustedComponentsReady || !inputVerified)
                return false;
            _stop = stop;
            _verify = verifyReleasedLocally;
            return true;
        }
    }

    private static string Gesture(WebInputIntent intent)
    {
        string key = intent.Key switch
        {
            8 => "Backspace", 9 => "Tab", 13 => "Enter", 32 => "空格", 37 => "←", 38 => "↑", 39 => "→", 40 => "↓",
            _ => ((char)intent.Key).ToString()
        };
        return (intent.Shift ? "Shift + " : "") + (intent.Mode switch
        {
            WebInputMode.Key => $"按键 {key}（单次或按住）",
            WebInputMode.Left => "鼠标左键（单击或按住拖动）",
            WebInputMode.Right => "鼠标右键（单击或按住拖动）",
            WebInputMode.Relative => "鼠标相对移动",
            _ => throw new ArgumentOutOfRangeException(nameof(intent))
        });
    }

    private bool Current(Attempt attempt) => _enabled && !_closed && !attempt.Stopped.IsCancellationRequested &&
        !attempt.Revoked.IsCancellationRequested && attempt.Review.ExpiresAt > _clock.GetUtcNow() &&
        _clock.GetElapsedTime(attempt.Started) < attempt.Remaining;

    public async Task<bool> ApproveAsync(WebInputPrompt prompt, CancellationToken stopped)
    {
        Attempt attempt;
        lock (_gate)
        {
            if (_closed || !_enabled || _active != null || !stopped.CanBeCanceled || stopped.IsCancellationRequested ||
                prompt?.Target is not { } target || prompt.Operation == Guid.Empty || !prompt.Intent.Valid ||
                prompt.Instance == Guid.Empty || prompt.Binding == Guid.Empty || target.TargetGeneration == Guid.Empty ||
                target.ConnectionId == Guid.Empty || target.DeviceId == Guid.Empty || target.Workspace != options.Workspace ||
                target.Epoch != options.Epoch || !LanControlPipe.Label(target.Channel, 256) ||
                !LanControlPipe.Label(prompt.ConfigVersion, 256) || !LanControlPipe.Label(prompt.WindowTitle, 512) ||
                store.InputDevice(target) is not { } device || !LanControlPipe.Label(device.Name, 48) ||
                prompt.ExpiresAt > device.ExpiresAt) return false;
            var started = _clock.GetTimestamp();
            var remaining = prompt.ExpiresAt - _clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero || remaining > TimeSpan.FromSeconds(60)) return false;
            var review = new LanInputReview(Guid.NewGuid(), target.DeviceId, device.Name, target.ConnectionId,
                target.Workspace, target.Epoch, target.Channel, target.TargetGeneration, prompt.Instance, prompt.Binding,
                prompt.ConfigVersion, prompt.WindowTitle, Gesture(prompt.Intent), prompt.ExpiresAt);
            attempt = new(prompt.Operation, review, started, remaining, stopped, device.Revoked);
            // Registration may call back inline. Publish only after checking for that race.
            attempt.Disconnect = stopped.Register(() => Cancel(attempt));
            attempt.Unpair = device.Revoked.Register(() => Cancel(attempt));
            if (!Current(attempt)) { attempt.Disarm(); return false; }
            _active = attempt;
            attempt.Deadline = _clock.CreateTimer(_ => Cancel(attempt), null, remaining, Timeout.InfiniteTimeSpan);
        }

        bool approved = await attempt.Decision.Task.ConfigureAwait(false);
        lock (_gate)
        {
            if (!approved || _active != attempt || attempt.Phase != LanInputPhase.Approved) return false;
            if (Current(attempt)) return true;
        }
        Cancel(attempt);
        return false;
    }

    internal LanControlPipe.InputResponse Handle(LanControlPipe.Request request)
    {
        Attempt? stop = null, verify = null;
        CancellationTokenSource? verification = null;
        LanControlPipe.InputResponse response;
        lock (_gate)
        {
            if (_active is { Phase: LanInputPhase.Pending or LanInputPhase.Approved } live && !Current(live))
                stop = StopLocked();
            bool accepted = false;
            if (!_closed && _stop != null && request.DeviceId == Guid.Empty && request.Channels == null &&
                request.TaskAccess == null && request.Observation == null)
            {
                if (request.Input == null)
                {
                    switch (request.Method)
                    {
                        case "input-status": accepted = true; break;
                        case "input-enable" when _active == null: _enabled = accepted = true; break;
                        case "input-disable": _enabled = false; stop ??= StopLocked(); accepted = true; break;
                    }
                }
                else if (_active is { } attempt && attempt.Review == request.Input)
                {
                    switch (request.Method)
                    {
                        case "input-approve" when attempt.Phase == LanInputPhase.Pending && Current(attempt):
                            attempt.Phase = LanInputPhase.Approved;
                            accepted = attempt.Decision.TrySetResult(true);
                            break;
                        case "input-deny" when attempt.Phase == LanInputPhase.Pending:
                        case "input-stop" when attempt.Phase is LanInputPhase.Pending or LanInputPhase.Approved or LanInputPhase.Stopping:
                            stop ??= StopLocked();
                            accepted = true;
                            break;
                        case "input-verify-release" when attempt.Phase == LanInputPhase.ReleaseUnknown && _verify != null:
                            attempt.Phase = LanInputPhase.VerifyingRelease;
                            verify = attempt;
                            verification = _verification = new(TimeSpan.FromSeconds(4), _clock);
                            accepted = true;
                            break;
                    }
                }
            }
            response = new(accepted, new(_enabled, _active?.Phase ?? LanInputPhase.Idle, _active?.Review,
                !_closed && _verify != null && _active?.Phase == LanInputPhase.ReleaseUnknown));
        }
        if (stop != null) _ = StopOwnerAsync(stop);
        if (verify != null) _ = VerifyAsync(verify, verification!);
        return response;
    }

    private async Task VerifyAsync(Attempt attempt, CancellationTokenSource verification)
    {
        // Cancellation requests an abort before the owner's commit point. Never abandon the
        // result with WaitAsync: a timeout can also occur *after* a successful commit. Until the
        // same verifier settles, keep the freeze and do not admit a second verification.
        bool verified;
        try { verified = await _verify!(attempt.Operation, verification.Token).ConfigureAwait(false); }
        catch (Exception) { verified = false; }
        lock (_gate)
        {
            if (_active == attempt && _verification == verification)
            {
                _verification = null;
                FinishLocked(attempt, verified);
            }
        }
        verification.Dispose();
    }

    private Attempt? StopLocked()
    {
        if (_active is not { Phase: LanInputPhase.Pending or LanInputPhase.Approved } attempt) return null;
        attempt.Phase = LanInputPhase.Stopping;
        attempt.Disarm();
        return attempt;
    }

    private void Cancel(Attempt attempt)
    {
        lock (_gate)
            if (_active != attempt || StopLocked() == null) return;
        _ = StopOwnerAsync(attempt);
    }

    private async Task StopOwnerAsync(Attempt attempt)
    {
        bool released;
        try
        {
            var release = _stop!(attempt.Operation);
            attempt.Decision.TrySetResult(false);
            released = await release.WaitAsync(TimeSpan.FromSeconds(4), _clock).ConfigureAwait(false);
        }
        catch (Exception) { released = false; }
        lock (_gate)
            if (_active == attempt && attempt.Phase == LanInputPhase.Stopping) FinishLocked(attempt, released);
    }

    public void Complete(Guid operation, bool released)
    {
        lock (_gate)
        {
            // A late success cannot clear a failed release, or outrun a stop still awaiting proof.
            if (_active is not { } attempt || attempt.Operation != operation ||
                attempt.Phase is LanInputPhase.ReleaseUnknown or LanInputPhase.VerifyingRelease ||
                released && attempt.Phase == LanInputPhase.Stopping) return;
            FinishLocked(attempt, released);
        }
    }

    private void FinishLocked(Attempt attempt, bool released)
    {
        attempt.Disarm();
        attempt.Decision.TrySetResult(false);
        if (released) _active = null;
        else
        {
            _enabled = false;
            attempt.Phase = LanInputPhase.ReleaseUnknown;
        }
    }

    internal void Close()
    {
        Attempt? stop;
        lock (_gate)
        {
            _closed = true;
            _enabled = false;
            if (_verification != null) _ = _verification.CancelAsync();
            stop = StopLocked();
        }
        if (stop != null) _ = StopOwnerAsync(stop);
    }
}
