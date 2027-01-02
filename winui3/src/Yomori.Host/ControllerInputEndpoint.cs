using System.IO.Pipes;
using System.Runtime.CompilerServices;
using Yomori.Transport;

[assembly: InternalsVisibleTo("WebTargetInputChecks")]

namespace Yomori.Host;

// Constructed only by the local W5 startup gate. A watch belongs to exactly one
// authenticated W4 relay. Inspect never blocks the Host gate on either process.
internal sealed class ControllerInputEndpoint : IWebInputEndpoint
{
    private Connection? _current;
    public bool Available => true;

    public WebInputEvidence? Inspect(SelectedObservationWindow window, Guid generation) =>
        Volatile.Read(ref _current)?.Evidence is { } e && e.Window == window && e.TargetGeneration == generation &&
        !window.Invalidated.IsCancellationRequested && !e.Invalidated.IsCancellationRequested ? e : null;

    public Task<bool> SendAsync(WebInputDelivery delivery, CancellationToken stopped)
    {
        bool release = delivery.Signal.Kind is InputHostSignal.Up or InputHostSignal.ShiftUp;
        return CallAsync(delivery.Original, release ? "release" : "submit", delivery.Signal,
            release ? null : delivery.Frame, stopped);
    }

    public Task<bool> PulseAsync(WebInputVerification original, InputHostFrame frame, CancellationToken stopped) =>
        CallAsync(original, "pulse", null, frame, stopped);

    public Task<bool> VerifyReleasedAsync(WebInputVerification original, CancellationToken stopped) =>
        CallAsync(original, "verify", null, null, stopped);

    private Task<bool> CallAsync(WebInputVerification original, string action, InputHostSignal? signal,
        InputHostFrame? frame, CancellationToken stopped)
    {
        var connection = Volatile.Read(ref _current);
        var e = original.Evidence;
        var t = original.Target;
        var w = e.Window;
        var d = w.Display;
        if (connection == null || connection.Evidence != e || e.Invalidated.IsCancellationRequested ||
            w.Invalidated.IsCancellationRequested || stopped.IsCancellationRequested ||
            t.Session != d.SessionId || t.AgentGeneration != connection.Agent || t.Process != w.ProcessId ||
            t.ProcessStarted != w.ProcessCreatedUtcTicks || t.Window != w.Hwnd || t.Surface != e.Surface ||
            t.ViewerProcess != d.ViewerPid || t.ViewerWindow == 0 || t.ViewerLease == Guid.Empty ||
            t.Instance != d.GraphicsInstance || t.Binding != d.Binding || t.ConfigVersion != d.ProfileVersion)
            return Task.FromResult(false);
        var call = new TargetInputCall(Guid.NewGuid(), action, new(original.Operation, t.Proof,
            t.AgentGeneration, original.Intent), signal, frame);
        return call.Valid(connection.Agent) ? connection.SendAsync(call, stopped) : Task.FromResult(false);
    }

    internal IAsyncDisposable? Attach(SelectedObservationWindow window, FrameOpen open, CancellationToken stopped)
    {
        if (!stopped.CanBeCanceled || stopped.IsCancellationRequested || window.Invalidated.IsCancellationRequested ||
            open.ControllerPid != Environment.ProcessId || !open.Review.Fresh || !window.DedicatedWindow) return null;
        return new Watch(this, window, open, stopped);
    }

    private sealed class Watch : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop;
        private readonly Task _listener;

        internal Watch(ControllerInputEndpoint owner, SelectedObservationWindow window, FrameOpen open, CancellationToken ct)
        {
            _stop = CancellationTokenSource.CreateLinkedTokenSource(ct, window.Invalidated);
            _listener = ListenAsync(owner, window, open, _stop.Token);
        }

        private static async Task ListenAsync(ControllerInputEndpoint endpoint, SelectedObservationWindow window,
            FrameOpen open, CancellationToken ct)
        {
            try
            {
                using var self = new SelectionProcess(Environment.ProcessId);
                using var selector = new SelectionProcess(window.SelectorPid);
                using var owner = new SelectionProcess(window.ProcessId);
                if (owner.Created != window.ProcessCreatedUtcTicks || owner.Session != window.Display.SessionId) return;
                self.VerifySuitePeer(selector, owner.Session, owner.User);
                using var pipe = NamedPipeServerStreamAcl.Create(TargetInputOpen.Name(open), PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
                    4096, 4096, SelectionProcess.Access(self.User, selector.User));
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
                if (SelectionProcess.PeerPid(pipe, selector.Session) != selector.Pid || !selector.Live || !owner.Live) return;
                await endpoint.BindAsync(pipe, window, open, ct).ConfigureAwait(false);
            }
            catch (Exception) { /* W5 unavailable. Do not fail W4 or reconnect. */ }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await _listener.ConfigureAwait(false);
            _stop.Dispose();
        }
    }

    // Called only after checking the kernel pipe peer against the process pinned by W4.
    internal async Task BindAsync(Stream pipe, SelectedObservationWindow w, FrameOpen open, CancellationToken stopped)
    {
        var d = w.Display;
        var binding = new FrameBinding(d.Workspace, d.Epoch, d.Channel, w.Project(open.Binding.Window.TargetGeneration));
        if (!open.Matches(Environment.ProcessId, open.BridgePid, binding) || !w.DedicatedWindow ||
            !w.Invalidated.CanBeCanceled || w.Invalidated.IsCancellationRequested || w.SelectorPid <= 0 ||
            w.WindowGeneration == Guid.Empty || w.SelectionGeneration == Guid.Empty ||
            !Guid.TryParseExact(d.AgentGeneration, "N", out var agent) || agent == Guid.Empty) return;
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(stopped, w.Invalidated);
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(lost.Token);
        opening.CancelAfter(TimeSpan.FromSeconds(3));
        var hello = new TargetInputOpen(TargetInputOpen.Protocol, open, w.SelectionGeneration, w.WindowGeneration, agent);
        await LocalPipe.WriteAsync(pipe, hello, opening.Token).ConfigureAwait(false);
        var ready = await WebTaskWire.ReadAsync<TargetInputReady>(pipe, opening.Token).ConfigureAwait(false);
        if (ready.Open != hello || ready.Surface is not { Valid: true } s || s.Width != w.Width || s.Height != w.Height ||
            !open.Review.Fresh || opening.IsCancellationRequested) return;
        var review = open.Review;
        var evidence = new WebInputEvidence(w, binding.Window.TargetGeneration, open.BridgePid, review.ReviewId,
            review.DeviceId, review.ConnectionId, s, true, true, lost.Token);
        var connection = new Connection(pipe, evidence, agent, lost);
        if (Interlocked.CompareExchange(ref _current, connection, null) != null) return;
        try { await connection.ReadAsync().ConfigureAwait(false); }
        finally
        {
            Interlocked.CompareExchange(ref _current, null, connection);
            await lost.CancelAsync().ConfigureAwait(false);
        }
    }

    private sealed class Connection(Stream pipe, WebInputEvidence evidence, Guid agent, CancellationTokenSource lost)
    {
        internal readonly WebInputEvidence Evidence = evidence;
        internal readonly Guid Agent = agent;
        private sealed record Pending(TargetInputCall Call, TaskCompletionSource<bool> Receipt);
        private Pending? _pending;

        internal async Task ReadAsync()
        {
            while (true)
            {
                var reply = await WebTaskWire.ReadAsync<TargetInputReceipt>(pipe, Evidence.Invalidated).ConfigureAwait(false);
                var pending = Volatile.Read(ref _pending);
                if (pending == null || reply.Id != pending.Call.Id || reply.Operation != pending.Call.Grant.Operation ||
                    !pending.Receipt.TrySetResult(reply.Ok)) return;
            }
        }

        // No queued actions. A race with teardown, lost receipt or slow write revokes
        // the whole channel so the selector's own watchdog takes over immediately.
        internal async Task<bool> SendAsync(TargetInputCall call, CancellationToken stopped)
        {
            var pending = new Pending(call, new(TaskCreationOptions.RunContinuationsAsynchronously));
            if (Interlocked.CompareExchange(ref _pending, pending, null) != null)
            {
                Abort();
                return false;
            }
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(Evidence.Invalidated, stopped);
                limit.CancelAfter(TimeSpan.FromMilliseconds(300));
                await LocalPipe.WriteAsync(pipe, call, limit.Token).ConfigureAwait(false);
                return await pending.Receipt.Task.WaitAsync(limit.Token).ConfigureAwait(false) && !limit.IsCancellationRequested;
            }
            catch (Exception) { Abort(); return false; }
            finally { Interlocked.CompareExchange(ref _pending, null, pending); }
        }

        private void Abort()
        {
            try { _ = lost.CancelAsync(); } catch (ObjectDisposedException) { }
        }
    }
}
