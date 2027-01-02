using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using Yomori.Transport;

[assembly: InternalsVisibleTo("WebTargetFrameChecks")]

namespace Yomori.Host;

// Exactly one listener for one watch. Both processes are already pinned by their
// respective control pipes. The data connections must independently prove the same PIDs.
internal sealed class ControllerFramePermit : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop;
    private readonly Task _listener;

    private ControllerFramePermit(Process bridge, SelectedObservationWindow window, FrameBinding binding,
        CancellationToken stopped, ControllerInputEndpoint? input)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(stopped, window.Invalidated);
        _listener = RunAsync(bridge, window, binding, _stop.Token, input);
    }

    internal static ControllerFramePermit? Listen(Process bridge, SelectedObservationWindow window, Guid generation,
        CancellationToken stopped, ControllerInputEndpoint? input = null)
    {
        var display = window.Display;
        var binding = new FrameBinding(display.Workspace, display.Epoch, display.Channel, window.Project(generation));
        if (window.SelectorPid <= 0 || !binding.Valid || !window.DedicatedWindow || !window.Invalidated.CanBeCanceled ||
            window.SelectionGeneration == Guid.Empty || window.WindowGeneration == Guid.Empty || !stopped.CanBeCanceled ||
            stopped.IsCancellationRequested || window.Invalidated.IsCancellationRequested) return null;
        return new(bridge, window, binding, stopped, input);
    }

    private static async Task RunAsync(Process peer, SelectedObservationWindow window, FrameBinding binding,
        CancellationToken ct, ControllerInputEndpoint? input)
    {
        try
        {
            var image = Path.Combine(AppContext.BaseDirectory, "..", "webbridge", "Yomori.WebBridge.exe");
            using var bridge = LocalPipe.Listen(binding.BridgeName(AppContext.BaseDirectory));
            await bridge.WaitForConnectionAsync(ct).ConfigureAwait(false);
            if (peer.HasExited || WebTaskWire.Verify(bridge, image) != peer.Id) return;
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(ct);
            opening.CancelAfter(TimeSpan.FromSeconds(4));
            var open = await WebTaskWire.ReadAsync<FrameOpen>(bridge, opening.Token).ConfigureAwait(false);
            if (!open.Matches(Environment.ProcessId, peer.Id, binding)) return;
            using var self = new SelectionProcess(Environment.ProcessId);
            using var selector = new SelectionProcess(window.SelectorPid);
            using var owner = new SelectionProcess(binding.Window.ProcessId);
            if (owner.Created != binding.Window.ProcessCreatedUtcTicks || owner.Session != binding.Window.SessionId) return;
            self.VerifySuitePeer(selector, binding.Window.SessionId, owner.User);
            using var target = await SelectionProcess.ConnectAsync(binding.SelectorName, opening.Token).ConfigureAwait(false);
            if (SelectionProcess.PeerPid(target, selector.Session) != selector.Pid || !selector.Live || !owner.Live ||
                peer.HasExited || WebTaskWire.Verify(bridge, image) != peer.Id || !open.Review.Fresh) return;
            await using var inputWatch = input?.Attach(window, open, ct);
            await RelayAsync(bridge, target, open, ct).ConfigureAwait(false);
        }
        catch (Exception) { /* A lost peer closes this one permit. No retries or identity logging. */ }
    }

    // The controller never owns a texture or queues pictures. Keep control traffic duplex:
    // Stop/EOF must reach the selector even during OpenAsync or a blocked texture read.
    internal static async Task RelayAsync(Stream bridge, Stream target, FrameOpen open, CancellationToken ct)
    {
        await LocalPipe.WriteAsync(target, open, ct).ConfigureAwait(false);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task RequestsAsync()
        {
            while (true)
            {
                byte request = await FrameHeader.ByteAsync(bridge, cancel.Token).ConfigureAwait(false);
                if (request is not (FrameHeader.Next or FrameHeader.Stop)) throw new InvalidDataException();
                await target.WriteAsync(new[] { request }, cancel.Token).ConfigureAwait(false);
                if (request == FrameHeader.Stop) return;
            }
        }
        var requests = RequestsAsync();
        var replies = target.CopyToAsync(bridge, 64 * 1024, cancel.Token);
        try
        {
            if (await Task.WhenAny(requests, replies).ConfigureAwait(false) == requests)
            {
                await requests.ConfigureAwait(false);
                cancel.CancelAfter(TimeSpan.FromSeconds(5));
            }
            await replies.ConfigureAwait(false);
        }
        finally
        {
            cancel.Cancel();
            try { await Task.WhenAll(requests, replies).ConfigureAwait(false); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _listener.ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }
}
