namespace Yomori.Lan;

// Host-only evidence. None of these types is a Web command or a means of selecting a window.
internal sealed record WebInputTarget(WebObservationTarget Source, string ConfigVersion, string Host,
    string Account, int Session, Guid AgentGeneration, int Process, long ProcessStarted, long Window,
    int ViewerProcess, long ViewerWindow, Guid Instance, Guid ViewerLease, Guid Binding, WebInputSurface Surface)
{
    internal bool Valid => Source is { } s && s.DeviceId != Guid.Empty && s.ConnectionId != Guid.Empty &&
        s.Workspace != Guid.Empty && s.Epoch != Guid.Empty && s.TargetGeneration != Guid.Empty &&
        !string.IsNullOrWhiteSpace(s.Channel) && !string.IsNullOrWhiteSpace(ConfigVersion) &&
        !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(Account) && Session > 0 &&
        AgentGeneration != Guid.Empty && Process > 0 && ProcessStarted > 0 && Window != 0 &&
        ViewerProcess > 0 && ViewerWindow != 0 && Instance != Guid.Empty && ViewerLease != Guid.Empty &&
        Binding != Guid.Empty && Surface.Valid;

    public override string ToString() => nameof(WebInputTarget);
}

internal readonly record struct WebInputSurface(long Monitor, int Dpi, int Left, int Top,
    int ClientWidth, int ClientHeight, int CropX, int CropY, int Width, int Height)
{
    internal bool Valid => Monitor != 0 && Dpi > 0 && CropX >= 0 && CropY >= 0 && Width > 0 && Height > 0 &&
        (long)CropX + Width <= ClientWidth && (long)CropY + Height <= ClientHeight;

    // Normalized content coordinates only. Crop and client dimensions are already physical pixels.
    internal bool TryMap(double u, double v, out int x, out int y)
    {
        x = y = 0;
        if (!Valid || u is not (>= 0 and <= 1) || v is not (>= 0 and <= 1)) return false;
        x = CropX + (int)Math.Round(u * (Width - 1), MidpointRounding.AwayFromZero);
        y = CropY + (int)Math.Round(v * (Height - 1), MidpointRounding.AwayFromZero);
        return true;
    }
}

internal enum WebInputMode { Key = 1, Left, Right, Relative }
internal enum WebInputAction { Tap = 1, Begin, Update, End, Relative }
internal enum WebInputSignal { ShiftDown, Down, Move, Relative, Up, ShiftUp }

internal readonly record struct WebInputIntent(WebInputMode Mode, int Key = 0, bool Shift = false)
{
    internal bool Valid => Mode switch
    {
        WebInputMode.Key => Key is 8 or 9 or 13 or 32 or (>= 37 and <= 40) or (>= 48 and <= 57) or (>= 65 and <= 90),
        WebInputMode.Left or WebInputMode.Right => Key == 0,
        WebInputMode.Relative => Key == 0 && !Shift,
        _ => false
    };
}

internal readonly record struct WebInputStep(Guid Operation, long Sequence, long Frame,
    WebInputAction Action, double X = 0, double Y = 0);

internal sealed record WebInputProof(WebInputTarget Target, bool ChannelAllowed, bool IndependentSession,
    bool ViewerFocused, bool UniqueForeground, bool Unlocked);

internal delegate bool WebInputFrameReader(WebObservationTarget source, out WebObservationFrame? frame);

// All calls under the shared Host gate must be nonblocking. Occupancy includes other input paths,
// tasks and channel aliases of the same normalized account/session. Only the original agent may
// accept an event. Submit orders it immediately, then returns its acknowledgement, never a queue ID.
internal interface IWebInputHost
{
    object Gate { get; }
    WebInputProof? Inspect(WebObservationTarget source);
    // Reservation is atomic. A failed acquisition leaves no owner. A failed Vacate keeps the
    // original reservation until an explicit local check, and must never evict a newer owner.
    bool TryOccupy(WebInputTarget target, Guid operation);
    bool Owns(WebInputTarget target, Guid operation);
    void Vacate(WebInputTarget target, Guid operation);
    Task<bool> Submit(WebInputTarget target, Guid operation, WebInputIntent intent, WebInputSignal signal, int x, int y);
    // Revalidate the original endpoint even after focus/observation loss. Unknown receipt means false.
    bool ReleaseOriginal(WebInputTarget target, Guid operation, WebInputIntent intent, WebInputSignal signal, int x, int y);
    bool VerifiedReleasedLocally(WebInputTarget target, Guid operation);
}

// Prepare runs outside Gate, before occupancy. SubmitAsync and PulseAsync order work under Gate
// without blocking. All receipts, cleanup and local verification are awaited outside Gate.
internal interface IAsyncWebInputHost : IWebInputHost
{
    Task<bool> PrepareAsync(WebObservationTarget source, WebObservationFrame frame, CancellationToken stopped);
    // Local, nonblocking check under Gate, before recording an attempt. Recheck at dispatch.
    bool AcceptsPoint(WebInputTarget target, Guid operation, int x, int y);
    Task<bool> SubmitAsync(WebInputTarget target, Guid operation, WebInputIntent intent, WebInputSignal signal,
        int x, int y, WebObservationFrame frame);
    Task<bool> PulseAsync(WebInputTarget target, Guid operation, WebObservationFrame frame);
    Task<bool> ReleaseOriginalAsync(WebInputTarget target, Guid operation, WebInputIntent intent,
        WebInputSignal signal, int x, int y);
    Task<bool> VacateAsync(WebInputTarget target, Guid operation);
    Task<bool> VerifiedReleasedLocallyAsync(WebInputTarget target, Guid operation, CancellationToken cancelled);
}

// Isolated W5 policy. No production registration, input backend, network handler or default grant.
internal sealed class WebInputLease : IDisposable
{
    private sealed class Grant(WebInputTarget target, WebObservationFrame frame, WebInputIntent intent, long started)
    {
        internal readonly Guid Operation = Guid.NewGuid();
        internal readonly WebInputTarget Target = target;
        internal readonly WebInputIntent Intent = intent;
        internal readonly long Started = started;
        internal readonly TaskCompletionSource<bool> Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal WebObservationFrame Frame = frame;
        internal WebObservationFrame LastStep = frame;
        internal Action? Verified;
        internal long Sequence, PressedAt, UpdatedAt;
        internal int X, Y;
        internal bool Approved, Holding, Sending, ShiftDown, Down, Stopping, Uncertain, Verifying;
    }

    private readonly IWebInputHost _host;
    private readonly WebInputFrameReader _read;
    private readonly TimeProvider _clock;
    private readonly bool _enabled;
    private readonly ITimer _timer;
    private readonly Action<Guid, bool>? _stopped;
    private readonly Action<Guid>? _stopping;
    private Grant? _grant;
    private Guid _verifiedObservation;
    private bool _disposed;

    internal WebInputLease(IWebInputHost host, WebInputFrameReader read, TimeProvider clock, bool enabled = false,
        Action<Guid, bool>? stopped = null, Action<Guid>? stopping = null)
    {
        _host = host;
        _read = read;
        _clock = clock;
        _enabled = enabled;
        _stopped = stopped;
        _stopping = stopping;
        _timer = clock.CreateTimer(_ => CheckExpiry(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal bool NeedsVerification { get { lock (_host.Gate) return _grant is { Uncertain: true }; } }

    private bool Recent(long timestamp, long now, int milliseconds) => timestamp <= now &&
        _clock.GetElapsedTime(timestamp, now) < TimeSpan.FromMilliseconds(milliseconds);

    internal bool Fresh(WebObservationFrame frame)
    {
        long now = _clock.GetTimestamp();
        return frame.Sequence > 0 && frame.ObservationId != Guid.Empty && frame.Revoked.CanBeCanceled &&
            !frame.Revoked.IsCancellationRequested && frame.CapturedAt <= frame.SentAt && frame.SentAt <= now &&
            Recent(frame.CapturedAt, now, 350);
    }

    // Called by both the request path and the independent watchdog. Lost Host/agent evidence
    // invalidates the grant even when the provider throws instead of returning an empty result.
    private WebInputTarget? Inspect(WebObservationTarget source, Grant? owner)
    {
        try
        {
            if (owner != null && !_host.Owns(owner.Target, owner.Operation)) return null;
            return _host.Inspect(source) is { ChannelAllowed: true, IndependentSession: true, ViewerFocused: true,
                UniqueForeground: true, Unlocked: true, Target: { Valid: true } current } && current.Source == source
                ? current : null;
        }
        catch (Exception) { return null; }
    }

    private bool Read(WebObservationTarget source, Grant? owner, out WebInputTarget target, out WebObservationFrame frame)
    {
        target = null!;
        frame = null!;
        try
        {
            if (Inspect(source, owner) is not { } current || !_read(source, out var acknowledged) ||
                acknowledged == null || acknowledged.Target != source || !Fresh(acknowledged)) return false;
            target = current;
            frame = acknowledged;
            return true;
        }
        catch (Exception) { return false; }
    }

    // The Host resolves the authenticated W4 source. No action data is accepted while prompting.
    internal Guid? Request(WebObservationTarget source, WebInputIntent intent) => Request(source, intent, null, out _);

    internal Guid? Request(WebObservationTarget source, WebInputIntent intent, WebObservationFrame? expected,
        out WebInputTarget? reserved)
    {
        lock (_host.Gate)
        {
            reserved = null;
            if (!_enabled || _disposed || _grant != null || !intent.Valid || !Read(source, null, out var target, out var frame) ||
                expected != null && expected != frame) return null;
            var grant = new Grant(target, frame, intent, _clock.GetTimestamp());
            try { if (!_host.TryOccupy(target, grant.Operation)) return null; }
            catch (Exception) { return null; }
            _grant = grant;
            _verifiedObservation = Guid.Empty;
            reserved = target;
            _timer.Change(TimeSpan.FromMilliseconds(25), TimeSpan.FromMilliseconds(25));
            return grant.Operation;
        }
    }

    internal bool Confirm(Guid operation, bool approved = false)
    {
        lock (_host.Gate)
        {
            if (_grant is not { Approved: false, Stopping: false } g || g.Operation != operation) return false;
            if (!approved || !Current(g)) { Stop(g); return false; }
            g.Approved = true;
            return true;
        }
    }

    private bool Current(Grant g, bool watchdog = false)
    {
        // Before a gesture, the async Host checks the frame at occupy, approve and dispatch.
        // While holding, newer W4 playback alone cannot renew the last input step's frame.
        if (_disposed || _grant != g || g.Stopping || g.Frame.Revoked.IsCancellationRequested) return false;
        if (watchdog && !g.Holding && _host is IAsyncWebInputHost)
            return Inspect(g.Target.Source, g) == g.Target && Recent(g.Started, _clock.GetTimestamp(), 60_000);
        if (!Read(g.Target.Source, g, out var target, out var frame) || target != g.Target ||
            frame.ObservationId != g.Frame.ObservationId || frame.Revoked != g.Frame.Revoked || frame.Sequence < g.Frame.Sequence ||
            frame.CapturedAt < g.Frame.CapturedAt || frame.SentAt < g.Frame.SentAt ||
            frame.Sequence == g.Frame.Sequence && frame != g.Frame) return false;
        g.Frame = frame;
        var now = _clock.GetTimestamp();
        return Recent(g.Started, now, 60_000) && (!g.Holding ||
            Recent(g.PressedAt, now, 6_000) && Recent(g.UpdatedAt, now, 400) &&
            (_host is not IAsyncWebInputHost || Recent(g.LastStep.CapturedAt, now, 350)));
    }

    private void CheckExpiry()
    {
        lock (_host.Gate)
        {
            if (_grant is { Stopping: false } g && !Current(g, watchdog: true)) Stop(g);
        }
    }

    private static bool Coordinates(Grant g, WebInputStep step, out int x, out int y)
    {
        x = y = 0;
        if (g.Intent.Mode == WebInputMode.Relative)
        {
            if (step.Action != WebInputAction.Relative || step.X is not (>= -2048 and <= 2048) ||
                step.Y is not (>= -2048 and <= 2048)) return false;
            x = (int)step.X;
            y = (int)step.Y;
            return (x != 0 || y != 0) && x == step.X && y == step.Y;
        }
        if (g.Holding ? step.Action is not (WebInputAction.Update or WebInputAction.End)
                      : step.Action is not (WebInputAction.Tap or WebInputAction.Begin)) return false;
        return g.Intent.Mode == WebInputMode.Key ? step.X == 0 && step.Y == 0 :
            g.Target.Surface.TryMap(step.X, step.Y, out x, out y);
    }

    internal Task<bool> SendAsync(WebObservationTarget source, WebInputStep step, CancellationToken stopped = default,
        WebObservationFrame? expected = null)
    {
        lock (_host.Gate)
        {
            if (_grant is not { Approved: true, Sending: false, Stopping: false } g ||
                g.Operation != step.Operation || g.Target.Source != source) return Task.FromResult(false);
            if (!Current(g)) return RejectAsync(Stop(g));
            if (step.Sequence != g.Sequence + 1 || step.Frame != g.Frame.Sequence ||
                expected != null && expected != g.Frame || _host is IAsyncWebInputHost && step.Frame <= g.LastStep.Sequence ||
                !Coordinates(g, step, out var x, out var y)) return Task.FromResult(false);

            // Reject non-client pixels before attempting even a modifier. On a drag, preserve
            // the last accepted point for button-up. Actual submission failure is still unknown.
            if (g.Intent.Mode is WebInputMode.Left or WebInputMode.Right && _host is IAsyncWebInputHost pointer)
            {
                bool accepted;
                try { accepted = pointer.AcceptsPoint(g.Target, g.Operation, x, y); }
                catch (Exception) { accepted = false; }
                if (!accepted) return RejectAsync(Stop(g));
            }

            g.Sequence = step.Sequence;
            g.UpdatedAt = _clock.GetTimestamp();
            g.LastStep = expected ?? g.Frame;
            if (g.Holding && x == g.X && y == g.Y)
            {
                if (step.Action == WebInputAction.End) return Stop(g);
                if (_host is not IAsyncWebInputHost host) return Task.FromResult(true);
                g.Sending = true;
                Task<bool> pulse;
                try { pulse = host.PulseAsync(g.Target, g.Operation, g.LastStep); }
                catch (Exception) { pulse = Task.FromResult(false); }
                return ReceiptAsync(g, step.Action, pulse, false, stopped);
            }
            g.X = x;
            g.Y = y;
            bool modifier = !g.Holding && g.Intent.Shift;
            var signal = g.Holding ? WebInputSignal.Move : modifier ? WebInputSignal.ShiftDown :
                step.Action == WebInputAction.Relative ? WebInputSignal.Relative : WebInputSignal.Down;
            if (step.Action == WebInputAction.Begin)
            {
                g.PressedAt = g.UpdatedAt;
                g.Holding = true;
            }
            return ReceiptAsync(g, step.Action, Submit(g, signal), modifier, stopped);
        }
    }

    private static async Task<bool> RejectAsync(Task<bool> release)
    {
        await release.ConfigureAwait(false);
        return false;
    }

    // Never block the Host gate on a receipt. A newer W4 acknowledgement may update Frame,
    // but the second signal of a chord must use the same consumed LastStep as the first.
    private async Task<bool> ReceiptAsync(Grant g, WebInputAction action, Task<bool> receipt, bool modifier,
        CancellationToken stopped)
    {
        Task<bool> release;
        bool completed = false;
        while (true)
        {
            bool acknowledged;
            try { acknowledged = await receipt.WaitAsync(TimeSpan.FromMilliseconds(350), _clock, stopped).ConfigureAwait(false); }
            catch (Exception) { acknowledged = false; }
            lock (_host.Gate)
            {
                if (_grant != g || g.Stopping) { release = g.Released.Task; break; }
                g.Sending = false;
                if (!acknowledged) { release = Stop(g, unknown: true); break; }
                if (!Current(g) || !Recent(g.LastStep.CapturedAt, _clock.GetTimestamp(), 350)) { release = Stop(g); break; }
                if (!modifier)
                {
                    if (action is WebInputAction.Begin or WebInputAction.Update) return true;
                    completed = true;
                    release = Stop(g);
                    break;
                }
                modifier = false;
                receipt = Submit(g, WebInputSignal.Down);
            }
        }
        return await release.ConfigureAwait(false) && completed;
    }

    private Task<bool> Submit(Grant g, WebInputSignal signal)
    {
        g.Sending = true;
        // Record attempts before calling the endpoint. It can fail after physically pressing a key.
        if (signal == WebInputSignal.ShiftDown) g.ShiftDown = true;
        if (signal == WebInputSignal.Down) g.Down = true;
        try
        {
            return _host is IAsyncWebInputHost host
                ? host.SubmitAsync(g.Target, g.Operation, g.Intent, signal, g.X, g.Y, g.LastStep)
                : _host.Submit(g.Target, g.Operation, g.Intent, signal, g.X, g.Y);
        }
        catch (Exception) { return Task.FromResult(false); }
    }

    // Synchronous callers may observe a pending stop, but must never wait while holding Gate.
    private static bool ReleasedNow(Task<bool> release) => release.IsCompletedSuccessfully && release.Result;
    internal bool Revoke(Guid operation) => ReleasedNow(RevokeAsync(operation));
    internal Task<bool> RevokeAsync(Guid operation)
    {
        lock (_host.Gate)
            return _grant is { } g && g.Operation == operation ? Stop(g) : Task.FromResult(false);
    }

    internal bool StopForObservation(Guid observationId) => ReleasedNow(StopForObservationAsync(observationId));
    internal Task<bool> StopForObservationAsync(Guid observationId)
    {
        lock (_host.Gate)
            return _grant is { } g && g.Frame.ObservationId == observationId ? Stop(g) : Task.FromResult(true);
    }

    // W4 registers only after its own media and Host watch cleanup succeeded. Local
    // verification can win that race, so remember its observation without retaining W4.
    internal void AfterVerification(Guid observationId, Action verified)
    {
        lock (_host.Gate)
        {
            if (_grant is { Uncertain: true } g && g.Frame.ObservationId == observationId)
            {
                g.Verified = verified;
                return;
            }
            if (_verifiedObservation != observationId) return;
        }
        verified();
    }

    // The first caller freezes the grant and the outstanding receipt state under Gate. All
    // stops, including W4 cleanup and a reentrant stop, join this exact operation's result.
    private Task<bool> Stop(Grant g, bool unknown = false)
    {
        if (!g.Stopping)
        {
            g.Stopping = true;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (_host is IAsyncWebInputHost) _stopping?.Invoke(g.Operation);
            _ = ReleaseAsync(g, unknown || g.Sending);
        }
        return g.Released.Task;
    }

    private async Task ReleaseAsync(Grant g, bool uncertain)
    {
        var host = _host as IAsyncWebInputHost;
        // Synchronous hosts finish inline as before. Never start async cleanup on the
        // lock-owning stack, even when every preceding await completed synchronously.
        if (host != null) await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        async Task<bool> Release(WebInputSignal signal)
        {
            try
            {
                return host != null
                    ? await host.ReleaseOriginalAsync(g.Target, g.Operation, g.Intent, signal, g.X, g.Y).ConfigureAwait(false)
                    : _host.ReleaseOriginal(g.Target, g.Operation, g.Intent, signal, g.X, g.Y);
            }
            catch (Exception) { return false; }
        }
        if (g.Down && !await Release(WebInputSignal.Up).ConfigureAwait(false)) uncertain = true;
        if (g.ShiftDown && !await Release(WebInputSignal.ShiftUp).ConfigureAwait(false)) uncertain = true;
        bool released = !uncertain && await TryVacateAsync(g).ConfigureAwait(false);
        lock (_host.Gate)
        {
            g.Uncertain = !released;
            if (released) _grant = null;
            _stopped?.Invoke(g.Operation, released);
            g.Released.TrySetResult(released);
        }
    }

    // No cancellation after issuing Vacate. A negative, lost or exceptional reply leaves
    // the reservation frozen until explicit local recovery. Never repeat button releases.
    private async Task<bool> TryVacateAsync(Grant g)
    {
        try
        {
            if (_host is IAsyncWebInputHost host)
                return await host.VacateAsync(g.Target, g.Operation).ConfigureAwait(false);
            _host.Vacate(g.Target, g.Operation);
            return true;
        }
        catch (Exception) { return false; }
    }

    internal bool ConfirmReleasedLocally(Guid operation, CancellationToken cancelled = default)
    {
        Action? verified;
        lock (_host.Gate)
        {
            if (_host is IAsyncWebInputHost || cancelled.IsCancellationRequested ||
                _grant is not { Uncertain: true } g || g.Operation != operation) return false;
            try
            {
                if (!_host.VerifiedReleasedLocally(g.Target, operation) || !_host.Owns(g.Target, operation)) return false;
            }
            catch (Exception) { return false; }
            if (_grant != g || cancelled.IsCancellationRequested || !ReleasedNow(TryVacateAsync(g))) return false;
            verified = Verified(g);
        }
        verified?.Invoke();
        return true;
    }

    private Action? Verified(Grant g)
    {
        _grant = null;
        _verifiedObservation = g.Frame.ObservationId;
        return g.Verified;
    }

    internal async Task<bool> ConfirmReleasedLocallyAsync(Guid operation, CancellationToken cancelled)
    {
        if (_host is not IAsyncWebInputHost host) return ConfirmReleasedLocally(operation, cancelled);
        Grant g;
        lock (_host.Gate)
        {
            if (cancelled.IsCancellationRequested || _grant is not { Uncertain: true, Verifying: false } frozen ||
                frozen.Operation != operation) return false;
            g = frozen;
            g.Verifying = true;
        }
        try
        {
            if (!await host.VerifiedReleasedLocallyAsync(g.Target, operation, cancelled).ConfigureAwait(false)) return false;
            lock (_host.Gate)
                if (_grant != g || !host.Owns(g.Target, operation) || cancelled.IsCancellationRequested) return false;
            if (cancelled.IsCancellationRequested || !await TryVacateAsync(g).ConfigureAwait(false)) return false;
            Action? verified;
            lock (_host.Gate) verified = Verified(g);
            verified?.Invoke();
            return true;
        }
        catch (Exception) { return false; }
        finally { lock (_host.Gate) g.Verifying = false; }
    }

    public void Dispose()
    {
        lock (_host.Gate)
        {
            _disposed = true;
            if (_grant is { Stopping: false } g) Stop(g);
            _timer.Dispose();
        }
    }
}
