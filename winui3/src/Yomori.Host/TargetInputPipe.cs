using Yomori.Transport;

namespace Yomori.Host;

// W4 establishes the identity and supplies actual published frame references. It
// cannot issue gestures. Only a separately enabled controller creates a W5 server.
internal sealed class TargetInputPipe : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop;
    private readonly TargetInputFrames _frames;
    private readonly Task _listener;

    private TargetInputPipe(TargetWindowSelection selection, FrameOpen open, CancellationToken stopped)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(stopped, selection.Target.Invalidated);
        _frames = new(open.Binding);
        _listener = RunAsync(selection, open, _frames, _stop.Token);
    }

    internal static TargetInputPipe? Listen(TargetWindowSelection selection, FrameOpen open, CancellationToken stopped) =>
        stopped.CanBeCanceled && !stopped.IsCancellationRequested && Matches(selection, open, Environment.ProcessId)
            ? new(selection, open, stopped) : null;

    internal void Published(FrameHeader frame) => _frames.Published(frame);

    // The two generations from the original picker are never accepted from the
    // controller as substitutes for the in-process choice or its invalidation token.
    internal static bool Matches(TargetWindowSelection selection, FrameOpen open, int selector)
    {
        var t = selection.Target;
        if (!t.IsValid || selection.Choice is not { } choice || !choice.Matches(choice.Offer)) return false;
        var hello = new SelectionHello(t.Workspace, t.Channel, t.SessionId, open.ControllerPid, selector, LocalPipe.Build);
        var a = choice.Application;
        var binding = new FrameBinding(t.Workspace, t.HostEpoch, t.Channel, new(t.TargetGeneration, t.Title, t.Width,
            t.Height, t.GraphicsInstance, t.Hwnd, t.ProcessId, t.SessionId, t.ProcessCreatedUtcTicks));
        return choice.Offer == new SelectionOffer(hello, t.HostEpoch, t.GraphicsInstance, t.TargetGeneration) &&
            selector != open.ControllerPid && selector != open.BridgePid && a.Hwnd == t.Hwnd && a.ProcessId == t.ProcessId &&
            a.CreatedUtcTicks == t.ProcessCreatedUtcTicks && a.Title == t.Title && a.Width == t.Width && a.Height == t.Height &&
            open.Matches(hello.HostPid, open.BridgePid, binding);
    }

    private static async Task RunAsync(TargetWindowSelection selection, FrameOpen open, TargetInputFrames frames,
        CancellationToken stopped)
    {
        try
        {
            var t = selection.Target;
            using var self = new SelectionProcess(Environment.ProcessId);
            using var controller = new SelectionProcess(open.ControllerPid);
            using var owner = new SelectionProcess(t.ProcessId);
            self.VerifySuitePeer(controller, controller.Session, controller.User);
            if (self.Session != t.SessionId || owner.Session != self.Session || owner.User != self.User ||
                owner.Created != t.ProcessCreatedUtcTicks) return;
            using var pipe = await SelectionProcess.ConnectAsync(TargetInputOpen.Name(open), stopped).ConfigureAwait(false);
            if (SelectionProcess.PeerPid(pipe, controller.Session) != controller.Pid || !controller.Live || !owner.Live) return;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopped);
            using var port = new SelectedInputPort(selection, owner, controller, lifetime);
            await ServeAsync(pipe, selection, open, self.Pid, frames, port, TimeProvider.System, lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception) { /* W4 without W5, failed proof or lost peer. Never reconnect or switch targets. */ }
    }

    internal static async Task ServeAsync(Stream pipe, TargetWindowSelection selection, FrameOpen open, int selector,
        TargetInputFrames frames, ITargetInputPort port, TimeProvider clock, CancellationToken stopped)
    {
        if (!stopped.CanBeCanceled || stopped.IsCancellationRequested || !Matches(selection, open, selector)) return;
        var t = selection.Target;
        var choice = selection.Choice!;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopped, t.Invalidated);
        var ct = lifetime.Token;
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(ct);
        opening.CancelAfter(TimeSpan.FromSeconds(3));
        var request = await WebTaskWire.ReadAsync<TargetInputOpen>(pipe, opening.Token).ConfigureAwait(false);
        if (request.Role != TargetInputOpen.Protocol || request.Frame != open || request.AgentGeneration == Guid.Empty ||
            request.SelectionGeneration != choice.SelectionGeneration || request.WindowGeneration != choice.Application.WindowGeneration ||
            !await selection.RecheckAsync(t.Invalidated).ConfigureAwait(false) || !Matches(selection, open, selector) ||
            port.Inspect(false) is not { Valid: true } surface || surface.Width != t.Width || surface.Height != t.Height ||
            surface.Left != choice.Application.Left || surface.Top != choice.Application.Top || opening.IsCancellationRequested) return;
        void Lost()
        {
            try { _ = lifetime.CancelAsync(); } catch (ObjectDisposedException) { }
        }
        using var executor = new TargetInputExecutor(port, surface, frames, request.AgentGeneration, clock, ct, Lost);
        using var revoke = ct.UnsafeRegister(static value => ((TargetInputExecutor)value!).Dispose(), executor);
        await LocalPipe.WriteAsync(pipe, new TargetInputReady(request, surface), opening.Token).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            var call = await WebTaskWire.ReadAsync<TargetInputCall>(pipe, ct).ConfigureAwait(false);
            if (!call.Valid(request.AgentGeneration) || !await selection.RecheckAsync(t.Invalidated).ConfigureAwait(false) ||
                ct.IsCancellationRequested || !t.IsValid) return;
            bool ok = executor.Execute(call);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromMilliseconds(250));
            await LocalPipe.WriteAsync(pipe, new TargetInputReceipt(call.Id, call.Grant.Operation, ok), limit.Token).ConfigureAwait(false);
            if (!ok) return;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _listener.ConfigureAwait(false);
        _stop.Dispose();
    }
}
