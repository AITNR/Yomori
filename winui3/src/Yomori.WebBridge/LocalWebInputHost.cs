using Yomori.Lan;
using Yomori.Transport;

namespace Yomori.WebBridge;

// One reservation on one authenticated Host connection. All evidence originates in the
// approved W4 session and the restricted Host wire. The browser supplies neither identity.
internal sealed class LocalWebInputHost(InputHostPipe pipe, LanInputApproval desktop, ObservationPlatform platform,
    TimeProvider clock) : IAsyncWebInputHost, IWebInputApproval
{
    private sealed class Reservation(WebInputTarget target, InputHostTarget proof, WebObservationFrame frame)
    {
        internal readonly WebInputTarget Target = target;
        internal readonly InputHostTarget Proof = proof;
        internal readonly WebObservationFrame Frame = frame;
        internal Guid Operation;
        internal WebInputIntent? Intent;
        internal CancellationToken Stopped;
        internal long Sequence;
        internal int LastX, LastY;
        internal bool Stopping, Down, ShiftDown;
        internal Task<InputHostReply?>? Occupation;

        internal InputHostCall Call(string action, InputHostIntent? intent = null, InputHostSignal? signal = null,
            WebObservationFrame? evidence = null) => new(Guid.NewGuid(), action, Source(Target.Source), Operation,
                Proof.Proof, intent, signal, evidence == null ? null : new(evidence.ObservationId, evidence.Sequence,
                    evidence.CapturedAt, evidence.SentAt));
    }

    public object Gate { get; } = new();
    internal WebInputFrameReader? ReadFrame { private get; set; }
    private Reservation? _owner;
    private bool _preparing;

    private static InputHostSource Source(WebObservationTarget s) =>
        new(s.DeviceId, s.ConnectionId, s.Workspace, s.Epoch, s.Channel, s.TargetGeneration);
    private static InputHostIntent Intent(WebInputIntent i) => new((int)i.Mode, i.Key, i.Shift);

    private bool Fresh(WebObservationFrame frame)
    {
        var now = clock.GetTimestamp();
        return frame.ObservationId != Guid.Empty && frame.Sequence > 0 && frame.Revoked.CanBeCanceled &&
            !frame.Revoked.IsCancellationRequested && frame.CapturedAt <= frame.SentAt && frame.SentAt <= now &&
            clock.GetElapsedTime(frame.CapturedAt, now) < TimeSpan.FromMilliseconds(350);
    }

    public async Task<bool> PrepareAsync(WebObservationTarget source, WebObservationFrame frame, CancellationToken stopped)
    {
        if (stopped.IsCancellationRequested || source != frame.Target || !Fresh(frame) ||
            desktop.Handle(new("input-status")) is not { Accepted: true, Status: { Enabled: true, Phase: LanInputPhase.Idle } } ||
            platform.Original(frame) is not { } window) return false;
        lock (Gate)
        {
            if (_preparing || _owner != null && _owner.Operation != Guid.Empty) return false;
            _preparing = true;
            _owner = null;
        }
        try
        {
            var reply = await pipe.CallAsync(new(Guid.NewGuid(), "inspect", Source(source))).ConfigureAwait(false);
            if (reply is not { Ok: true, Target: { Surface: { Valid: true } s } proof } || proof.Proof == Guid.Empty ||
                proof.Process != window.ProcessId || proof.ProcessStarted != window.ProcessCreatedUtcTicks ||
                proof.Window != window.Hwnd || proof.Session != window.SessionId || proof.Instance != window.GraphicsInstance ||
                s.Width != window.Width || s.Height != window.Height || platform.Original(frame) != window) return false;
            // Map onto the complete, unscaled W4 frame. The Host subtracts the client offset once.
            var target = new WebInputTarget(source, proof.ConfigVersion, proof.Host, proof.Account, proof.Session,
                proof.AgentGeneration, proof.Process, proof.ProcessStarted, proof.Window, proof.ViewerProcess,
                proof.ViewerWindow, proof.Instance, proof.ViewerLease, proof.Binding,
                new(s.Monitor, s.Dpi, s.Left, s.Top, s.Width, s.Height, 0, 0, s.Width, s.Height));
            lock (Gate)
            {
                if (!target.Valid || stopped.IsCancellationRequested || !Fresh(frame) || pipe.Lost.IsCancellationRequested)
                    return false;
                _owner = new(target, proof, frame);
                return true;
            }
        }
        finally { lock (Gate) _preparing = false; }
    }

    // Host inspect succeeds only with all five predicates. Every Host mutation independently
    // revalidates that original proof. These synchronous methods do only local work under Gate.
    public WebInputProof? Inspect(WebObservationTarget source) =>
        _owner is { Stopping: false } owner && owner.Target.Source == source &&
        !owner.Frame.Revoked.IsCancellationRequested && !pipe.Lost.IsCancellationRequested
            ? new(owner.Target, true, true, true, true, true) : null;

    public bool TryOccupy(WebInputTarget target, Guid operation)
    {
        if (operation == Guid.Empty || _owner is not { } owner || owner.Target != target ||
            owner.Operation != Guid.Empty || !Fresh(owner.Frame) || pipe.Lost.IsCancellationRequested) return false;
        owner.Operation = operation;
        owner.Occupation = pipe.CallAsync(owner.Call("occupy", evidence: owner.Frame));
        return true;
    }

    public bool Owns(WebInputTarget target, Guid operation) => operation != Guid.Empty && _owner is { } owner &&
        owner.Target == target && owner.Operation == operation && !pipe.Lost.IsCancellationRequested;

    private bool Live(Reservation owner, WebObservationFrame frame)
    {
        lock (Gate)
            return _owner == owner && !owner.Stopping && !owner.Stopped.IsCancellationRequested &&
                frame.Target == owner.Target.Source &&
                frame.ObservationId == owner.Frame.ObservationId && frame.Revoked == owner.Frame.Revoked && Fresh(frame) &&
                ReadFrame != null && ReadFrame(frame.Target, out var current) && current != null &&
                current.ObservationId == frame.ObservationId && current.Revoked == frame.Revoked &&
                (current == frame || current.Sequence > frame.Sequence && current.CapturedAt >= frame.CapturedAt &&
                    current.SentAt >= frame.SentAt);
    }

    public async Task<bool> ApproveAsync(WebInputPrompt prompt, CancellationToken stopped)
    {
        Reservation owner;
        lock (Gate)
        {
            if (_owner is not { Occupation: not null } reserved || reserved.Operation != prompt.Operation ||
                reserved.Target.Source != prompt.Target || reserved.Target.Instance != prompt.Instance ||
                reserved.Target.Binding != prompt.Binding || reserved.Target.ConfigVersion != prompt.ConfigVersion) return false;
            owner = reserved;
            owner.Stopped = stopped;
        }
        // Do not expose a pending review until Host exclusivity for this operation is confirmed.
        if (await owner.Occupation.ConfigureAwait(false) is not { Ok: true }) return false;
        Task<bool> decision;
        lock (Gate)
        {
            if (_owner != owner || owner.Stopping || stopped.IsCancellationRequested || !Fresh(owner.Frame)) return false;
            decision = desktop.ApproveAsync(prompt, stopped);
        }
        if (!await decision.ConfigureAwait(false)) return false;
        Task<InputHostReply?> approved;
        lock (Gate)
        {
            if (stopped.IsCancellationRequested || ReadFrame == null || !ReadFrame(prompt.Target, out var frame) ||
                frame == null || !Live(owner, frame)) return false;
            approved = pipe.CallAsync(owner.Call("approve", Intent(prompt.Intent), evidence: frame),
                () => !stopped.IsCancellationRequested && Live(owner, frame));
        }
        if (await approved.ConfigureAwait(false) is not { Ok: true }) return false;
        lock (Gate)
        {
            if (_owner != owner || owner.Stopping || stopped.IsCancellationRequested) return false;
            owner.Intent = prompt.Intent;
            return true;
        }
    }

    public void Complete(Guid operation, bool released) => desktop.Complete(operation, released);

    public bool AcceptsPoint(WebInputTarget target, Guid operation, int x, int y) =>
        _owner is { Stopping: false, Intent.Mode: WebInputMode.Left or WebInputMode.Right } owner &&
        Owns(target, operation) && !owner.Stopped.IsCancellationRequested && !owner.Frame.Revoked.IsCancellationRequested &&
        owner.Proof.Surface.TryClient(x, y, out _, out _);

    public Task<bool> SubmitAsync(WebInputTarget target, Guid operation, WebInputIntent intent, WebInputSignal signal,
        int x, int y, WebObservationFrame frame)
    {
        if (_owner is not { } owner || !Owns(target, operation) || owner.Intent != intent || !Live(owner, frame) ||
            intent.Mode is WebInputMode.Left or WebInputMode.Right && !AcceptsPoint(target, operation, x, y))
            return Task.FromResult(false);
        var call = owner.Call("submit", Intent(intent), new(owner.Sequence + 1, (int)signal, x, y), frame);
        return AcknowledgedAsync(call, () =>
        {
            lock (Gate)
            {
                if (!Live(owner, frame)) return false;
                owner.Sequence++;
                (owner.LastX, owner.LastY) = (x, y);
                if (signal == WebInputSignal.Down) owner.Down = true;
                if (signal == WebInputSignal.ShiftDown) owner.ShiftDown = true;
                return true;
            }
        });
    }

    // Only the lease's consumed, stationary hold update can produce a pulse. Never renew from
    // a timer, an arriving video frame or a cached input action.
    public Task<bool> PulseAsync(WebInputTarget target, Guid operation, WebObservationFrame frame) =>
        _owner is { Intent: not null } owner && Owns(target, operation) && Live(owner, frame)
            ? AcknowledgedAsync(owner.Call("pulse", evidence: frame), () => Live(owner, frame)) : Task.FromResult(false);

    public Task<bool> ReleaseOriginalAsync(WebInputTarget target, Guid operation, WebInputIntent intent,
        WebInputSignal signal, int x, int y)
    {
        lock (Gate)
        {
            if (_owner is not { } owner || !Owns(target, operation) || owner.Intent != intent) return Task.FromResult(false);
            owner.Stopping = true;
            // A rejected non-client coordinate or a revoked unsent press never crossed this pipe.
            if (signal == WebInputSignal.Up && !owner.Down || signal == WebInputSignal.ShiftUp && !owner.ShiftDown)
                return Task.FromResult(false);
            // A rejected drag step must not redirect the release into non-client pixels.
            return AcknowledgedAsync(owner.Call("release", Intent(intent),
                new(++owner.Sequence, (int)signal, owner.LastX, owner.LastY)));
        }
    }

    public async Task<bool> VacateAsync(WebInputTarget target, Guid operation)
    {
        Reservation owner;
        lock (Gate)
        {
            if (_owner is not { Occupation: not null } reserved || !Owns(target, operation)) return false;
            owner = reserved;
            owner.Stopping = true;
        }
        // A stop may overtake the occupation reply. A definitive refusal owns nothing.
        var occupied = await owner.Occupation.ConfigureAwait(false);
        if (occupied == null || occupied.Ok && !await AcknowledgedAsync(owner.Call("vacate")).ConfigureAwait(false)) return false;
        lock (Gate)
        {
            if (_owner != owner) return false;
            _owner = null;
            return true;
        }
    }

    public Task<bool> VerifiedReleasedLocallyAsync(WebInputTarget target, Guid operation, CancellationToken cancelled)
    {
        lock (Gate)
            return !cancelled.IsCancellationRequested && _owner is { } owner && Owns(target, operation)
                ? AcknowledgedAsync(owner.Call("verify"), () => !cancelled.IsCancellationRequested) : Task.FromResult(false);
    }

    private async Task<bool> AcknowledgedAsync(InputHostCall call, Func<bool>? current = null) =>
        await pipe.CallAsync(call, current).ConfigureAwait(false) is { Ok: true };

    // Synchronous fallback cannot prove cross-process delivery or cleanup.
    Task<bool> IWebInputHost.Submit(WebInputTarget t, Guid op, WebInputIntent i, WebInputSignal s, int x, int y) =>
        Task.FromResult(false);
    bool IWebInputHost.ReleaseOriginal(WebInputTarget t, Guid op, WebInputIntent i, WebInputSignal s, int x, int y) => false;
    bool IWebInputHost.VerifiedReleasedLocally(WebInputTarget t, Guid op) => false;
    void IWebInputHost.Vacate(WebInputTarget t, Guid op) => throw new InvalidOperationException();
}
