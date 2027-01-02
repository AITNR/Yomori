using Yomori.Transport;
using static Yomori.Transport.InputHostSignal;

namespace Yomori.Host;

// Each authenticated pipe gets a new object, even if the OS reuses the PID.
internal sealed class WebInputPeer(int pid, CancellationToken lost)
{
    internal int Pid { get; } = pid;
    internal CancellationToken Lost { get; } = lost;
}

// All state, including local takeover and expiry, is serialized by HostState._gate.
// Only the transport receipt is awaited outside that gate. There is no input queue.
internal sealed class WebInputCoordinator(SemaphoreSlim gate, TimeProvider clock, IWebInputEndpoint endpoint,
    WebInputSelections selections, Func<SelectedObservationWindow, Guid?, WebInputViewer?> viewer,
    Func<Guid, bool> reserve, Func<Guid, bool> mark, Func<Guid, bool, bool> finish)
{
    private sealed record Offer(WebInputPeer Peer, InputHostSource Source, WebInputSnapshot Snapshot);
    private sealed class Owner(Offer offer, Guid operation, InputHostFrame frame, long started)
    {
        internal readonly Offer Offer = offer;
        internal readonly Guid Operation = operation;
        internal readonly long Started = started;
        internal InputHostFrame Frame = frame;
        internal WebInputVerification? Approved;
        internal InputHostSignal? Last, UpReceipt, ShiftReceipt;
        internal long Pressed;
        internal bool ShiftHeld, Held, Verified, Verifying;
        internal Task<bool>? Sending;
        internal TaskCompletionSource<bool>? Stopping;
        internal bool Matches(WebInputPeer peer, InputHostCall c) => Offer.Peer == peer && Offer.Source == c.Source &&
            Operation == c.Operation && Offer.Snapshot.Target.Proof == c.Proof;
    }

    private Offer? _offer;
    private volatile Owner? _owner;
    private Owner? _last;
    internal bool Occupied => _owner != null;
    internal bool Holds(Guid instance) => _owner?.Offer.Snapshot.Target.Instance == instance;
    internal bool Available => endpoint.Available;

    private WebInputSnapshot? Inspect(WebInputPeer peer, InputHostSource source, Guid proof, Guid? operation)
    {
        try
        {
            if (!peer.Lost.CanBeCanceled || peer.Lost.IsCancellationRequested || peer.Pid <= 0 || !endpoint.Available ||
                selections.Current(source) is not { } w || viewer(w, operation) is not { } v || v.Window == 0 || v.Lease == Guid.Empty ||
                endpoint.Inspect(w, source.TargetGeneration) is not { UniqueForeground: true, Unlocked: true, Surface.Valid: true } e ||
                e.Window != w || e.BridgePid != peer.Pid || e.ReviewId == Guid.Empty || e.DeviceId != source.DeviceId ||
                e.ConnectionId != source.ConnectionId || e.TargetGeneration != source.TargetGeneration ||
                !e.Invalidated.CanBeCanceled || e.Invalidated.IsCancellationRequested || e.Surface.Width != w.Width ||
                e.Surface.Height != w.Height || w.ViewerCreatedUtcTicks <= 0 || w.Display.ViewerPid <= 0 ||
                w.Display.ViewerPid == w.ProcessId || w.Display.Binding == Guid.Empty ||
                !Guid.TryParseExact(w.Display.AgentGeneration, "N", out var agent) || agent == Guid.Empty || agent != v.Generation ||
                string.IsNullOrWhiteSpace(v.Account) || string.IsNullOrWhiteSpace(v.Host) ||
                string.IsNullOrWhiteSpace(w.Display.ProfileVersion) || selections.Current(source) != w || peer.Lost.IsCancellationRequested) return null;
            var d = w.Display;
            return new(e, new(proof, d.ProfileVersion, v.Host, v.Account, d.SessionId, agent, w.ProcessId,
                w.ProcessCreatedUtcTicks, w.Hwnd, d.ViewerPid, v.Window, d.GraphicsInstance, v.Lease, d.Binding, e.Surface));
        }
        catch (Exception) { return null; }
    }

    private bool Recent(long start, int milliseconds)
    {
        var now = clock.GetTimestamp();
        return start > 0 && start <= now && clock.GetElapsedTime(start, now) < TimeSpan.FromMilliseconds(milliseconds);
    }

    private bool Fresh(InputHostFrame frame, InputHostFrame? prior = null, bool requireNew = false) =>
        frame.ObservationId != Guid.Empty && frame.Sequence > 0 && frame.CapturedAt <= frame.SentAt &&
        frame.SentAt <= clock.GetTimestamp() && Recent(frame.CapturedAt, 350) &&
        (prior == null || !requireNew && frame == prior || frame.ObservationId == prior.ObservationId &&
            frame.Sequence > prior.Sequence && frame.CapturedAt > prior.CapturedAt && frame.SentAt >= prior.SentAt);

    private bool Current(Owner o) => _owner == o && o.Stopping == null &&
        Inspect(o.Offer.Peer, o.Offer.Source, o.Offer.Snapshot.Target.Proof, o.Operation) == o.Offer.Snapshot &&
        Recent(o.Started, 60000) && (!(o.Held || o.ShiftHeld) || Recent(o.Pressed, 6000) && Fresh(o.Frame));

    internal async Task<InputHostReply> CallAsync(WebInputPeer peer, InputHostCall call)
    {
        InputHostReply Answer(bool ok) => new(call.Id, ok);
        if (!call.Valid()) return Answer(false);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (peer.Lost.IsCancellationRequested) return Answer(false);
            if (call.Action == "inspect")
            {
                if (_owner is { } existing)
                    return existing.Offer.Peer == peer && existing.Offer.Source == call.Source && Current(existing)
                        ? new(call.Id, true, existing.Offer.Snapshot.Target) : Answer(false);
                var snapshot = Inspect(peer, call.Source, Guid.NewGuid(), null);
                if (snapshot == null) return Answer(false);
                _offer = new(peer, call.Source, snapshot);
                return new(call.Id, true, snapshot.Target);
            }
            if (call.Action == "occupy")
            {
                if (_owner != null || _offer is not { } offer || offer.Peer != peer || offer.Source != call.Source ||
                    offer.Snapshot.Target.Proof != call.Proof) return Answer(false);
                _offer = null;
                if (Inspect(peer, call.Source, call.Proof, null) != offer.Snapshot || !Fresh(call.Frame!) || !reserve(call.Operation))
                    return Answer(false);
                _last = null;
                _owner = new(offer, call.Operation, call.Frame!, clock.GetTimestamp());
                return Answer(true);
            }
            if (_owner == null)
                return Answer(_last is { } done && done.Matches(peer, call) && (call.Action == "vacate" ||
                    call.Action == "release" && Receipt(done, call)));
            var o = _owner;
            if (!o.Matches(peer, call)) return Answer(false);
            switch (call.Action)
            {
                case "owns": return Answer(o.Verified || Current(o));
                case "vacate": return Answer(await StopLockedAsync(o) && Vacate(o));
                case "verify": return Answer(await VerifyLockedAsync(o));
                case "release":
                    if (o.Approved?.Intent != call.Intent || o.Last == null) return Answer(false);
                    if (o.Stopping == null && (call.Signal!.Sequence != o.Last.Sequence + 1 ||
                        call.Signal.X != o.Last.X || call.Signal.Y != o.Last.Y ||
                        call.Signal.Kind != (o.Held ? Up : ShiftUp) || !(o.Held || o.ShiftHeld))) return Answer(false);
                    return Answer(await StopLockedAsync(o) && Receipt(o, call));
            }
            if (o.Stopping != null || o.Sending != null) return Answer(false);
            if (!Current(o)) { await StopAndVacateLockedAsync(o); return Answer(false); }
            if (call.Action == "approve")
            {
                if (o.Approved != null || !Fresh(call.Frame!, o.Frame)) return Answer(false);
                o.Frame = call.Frame!;
                o.Approved = new(o.Offer.Snapshot.Evidence, o.Offer.Snapshot.Target, o.Operation, call.Intent!);
                return Answer(true);
            }
            return Answer(await SubmitLockedAsync(o, call));
        }
        finally { gate.Release(); }
    }

    private static bool Receipt(Owner o, InputHostCall call) => call.Intent == o.Approved?.Intent &&
        call.Signal != null && (call.Signal == o.UpReceipt || call.Signal == o.ShiftReceipt);

    private static InputHostSignal? Map(InputHostTarget target, InputHostIntent intent, InputHostSignal s)
    {
        if (intent.Mode == 1) return s.X == 0 && s.Y == 0 && s.Kind != Move ? s : null;
        if (intent.Mode == 4) return s.X is >= -2048 and <= 2048 && s.Y is >= -2048 and <= 2048 &&
            (s.X != 0 || s.Y != 0) ? s : null;
        return target.Surface.TryClient(s.X, s.Y, out var x, out var y) ? s with { X = x, Y = y } : null;
    }

    private async Task<bool> SubmitLockedAsync(Owner o, InputHostCall c)
    {
        if (o.Approved is not { } approved || !Fresh(c.Frame!, o.Frame, o.Held)) return false;
        var frame = c.Frame!;
        Task<bool> sending;
        if (c.Action == "pulse")
        {
            if (!o.Held) return false;
            sending = InvokeAsync(ct => endpoint.PulseAsync(approved, frame, ct));
        }
        else
        {
            var expected = o.Held ? Move : o.ShiftHeld ? Down : approved.Intent.Shift ? ShiftDown :
                approved.Intent.Mode == 4 ? Relative : Down;
            if (c.Action != "submit" || c.Intent != approved.Intent || c.Signal is not { } s || s.Kind != expected ||
                s.Sequence != (o.Last?.Sequence ?? 0) + 1 || o.Last?.Kind == Relative ||
                o.ShiftHeld && !o.Held && (frame != o.Frame || s.X != o.Last!.X || s.Y != o.Last.Y) ||
                o.Held && s.X == o.Last!.X && s.Y == o.Last.Y || Map(approved.Target, approved.Intent, s) is not { } mapped) return false;
            if (o.Last == null)
            {
                if (!mark(o.Operation) || !Current(o) || !Fresh(frame))
                {
                    await StopAndVacateLockedAsync(o);
                    return false;
                }
                o.Pressed = clock.GetTimestamp();
            }
            // A lost receipt can follow an actual press. Remember the attempted signal first.
            o.Last = s;
            if (s.Kind == ShiftDown) o.ShiftHeld = true;
            if (s.Kind == Down) o.Held = true;
            sending = InvokeAsync(ct => endpoint.SendAsync(new(approved, mapped, frame), ct));
        }
        o.Frame = frame;
        o.Sending = sending;
        bool ok = await OutsideGateAsync(sending);
        if (_owner != o || o.Stopping != null || o.Sending != sending) return false;
        if (!ok) { await StopLockedAsync(o); return false; }
        o.Sending = null;
        if (Current(o) && Fresh(frame)) return true;
        await StopAndVacateLockedAsync(o);
        return false;
    }

    private static async Task<bool> InvokeAsync(Func<CancellationToken, Task<bool>> start, int timeout = 350)
    {
        using var limit = new CancellationTokenSource(timeout);
        try { return await start(limit.Token).WaitAsync(limit.Token).ConfigureAwait(false) && !limit.IsCancellationRequested; }
        catch (Exception) { return false; }
    }

    private async Task<bool> OutsideGateAsync(Task<bool> receipt)
    {
        gate.Release();
        try { return await receipt.ConfigureAwait(false); }
        finally { await gate.WaitAsync().ConfigureAwait(false); }
    }

    private async Task<bool> StopLockedAsync(Owner o)
    {
        if (o.Verified) return true;
        if (o.Stopping is { } existing) return await OutsideGateAsync(existing.Task);
        o.Stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Revoke first. The endpoint accepts one outstanding call. Drain that call before
        // releasing attempted presses once, in reverse order, against the original proof.
        bool ok = o.Sending == null || await OutsideGateAsync(o.Sending);
        o.Sending = null;
        if (o.Approved is { } approved && o.Last is { } last)
        {
            long sequence = last.Sequence;
            async Task<InputHostSignal?> Release(int kind)
            {
                var signal = last with { Sequence = ++sequence, Kind = kind };
                if (Map(approved.Target, approved.Intent, signal) is not { } mapped) return null;
                return await OutsideGateAsync(InvokeAsync(ct => endpoint.SendAsync(new(approved, mapped, o.Frame), ct)))
                    ? signal : null;
            }
            if (o.Held) ok &= (o.UpReceipt = await Release(Up)) != null;
            if (o.ShiftHeld) ok &= (o.ShiftReceipt = await Release(ShiftUp)) != null;
        }
        if (!ok) Finish(o, false);
        o.Stopping.TrySetResult(ok);
        return ok;
    }

    private bool Finish(Owner o, bool released)
    {
        try { return finish(o.Operation, released); }
        catch (Exception) { return false; }
    }

    private bool Vacate(Owner o)
    {
        if (_owner != o) return _owner == null && _last == o;
        if (o.Verifying || !Finish(o, true)) return false;
        _last = o;
        _owner = null;
        return true;
    }

    private async Task<bool> VerifyLockedAsync(Owner o)
    {
        if (o.Verified) return true;
        if (o.Verifying || o.Stopping is not { Task.IsCompleted: true } || o.Approved is not { } approved ||
            o.Offer.Peer.Lost.IsCancellationRequested || approved.Evidence.Invalidated.IsCancellationRequested ||
            approved.Evidence.Window.Invalidated.IsCancellationRequested) return false;
        o.Verifying = true;
        bool ok = await OutsideGateAsync(InvokeAsync(ct => endpoint.VerifyReleasedAsync(approved, ct), 2500));
        o.Verifying = false;
        return o.Verified = ok && _owner == o && !o.Offer.Peer.Lost.IsCancellationRequested &&
            !approved.Evidence.Invalidated.IsCancellationRequested && !approved.Evidence.Window.Invalidated.IsCancellationRequested;
    }

    private async Task<bool> StopAndVacateLockedAsync(Owner o) => await StopLockedAsync(o) && Vacate(o);

    internal async Task<bool> TakeOverLockedAsync() => _owner == null || await StopAndVacateLockedAsync(_owner);

    internal async Task DisconnectAsync(WebInputPeer peer)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_offer?.Peer == peer) _offer = null;
            if (_owner is { } o && o.Offer.Peer == peer) await StopAndVacateLockedAsync(o);
        }
        finally { gate.Release(); }
    }

    internal async Task CheckAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_owner is { } o && (o.Stopping == null && !Current(o) ||
                o.Stopping?.Task is { IsCompletedSuccessfully: true, Result: true } && !Recent(o.Started, 60000)))
                await StopAndVacateLockedAsync(o);
        }
        finally { gate.Release(); }
    }
}
