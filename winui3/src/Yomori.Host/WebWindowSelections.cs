using System.IO.Pipes;
using System.Security.Principal;
using Yomori.Backend.Windows;
using Yomori.Transport;

namespace Yomori.Host;

// This protocol carries identity and liveness only. No capture, input, path or command fields.
internal sealed record SelectionHello(Guid Workspace, string Channel, int Session, int HostPid, int SelectorPid, string Build)
{
    internal string PipeName => $"Yomori.WindowSelection.v1.{Workspace:N}.{Channel}.{HostPid}.{Session}";
    public override string ToString() => nameof(SelectionHello);
}

internal sealed record SelectionOffer(SelectionHello Peer, Guid Epoch, Guid GraphicsInstance, Guid TargetGeneration)
{
    internal bool Matches(SelectionHello peer) => Peer == peer && Epoch != Guid.Empty &&
        GraphicsInstance != Guid.Empty && TargetGeneration != Guid.Empty;
    public override string ToString() => nameof(SelectionOffer);
}

internal sealed record SelectedApplication(Guid WindowGeneration, long Hwnd, int ProcessId, long CreatedUtcTicks,
    string Title, int Left, int Top, int Width, int Height, uint ThreadId, string WindowClass)
{
    internal bool Valid(SelectionOffer offer) => WindowGeneration != Guid.Empty && ThreadId != 0 &&
        !string.IsNullOrWhiteSpace(WindowClass) && WindowClass.Length <= 256 &&
        ProcessId != offer.Peer.SelectorPid && ProcessId != offer.Peer.HostPid &&
        new ObservationHostWindow(offer.TargetGeneration, Title, Width, Height, offer.GraphicsInstance,
            Hwnd, ProcessId, offer.Peer.Session, CreatedUtcTicks).Valid;
    public override string ToString() => nameof(SelectedApplication);
}

internal sealed record SelectionConfirmation(SelectionOffer Offer, Guid SelectionGeneration, SelectedApplication Application)
{
    internal bool Matches(SelectionOffer offer) => Offer == offer && SelectionGeneration != Guid.Empty &&
        Application != null && Application.Valid(offer);
    public override string ToString() => nameof(SelectionConfirmation);
}

internal sealed class WebWindowSelections : IWebObservationSelectionSource
{
    private sealed class Active(SelectedObservationWindow window, Guid generation, CancellationTokenSource stop)
    {
        internal readonly SelectedObservationWindow Window = window;
        internal readonly Guid Generation = generation;
        internal int Claimed;
        internal void Revoke()
        {
            try { stop.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private Active? _active;
    private readonly SemaphoreSlim _picker = new(1, 1);
    public IReadOnlyList<SelectedObservationWindow> ReadSelected() =>
        Volatile.Read(ref _active) is { Window: { Invalidated.IsCancellationRequested: false } window } ? [window] : [];

    public ObservationClaim? Claim(SelectedObservationWindow window)
    {
        var active = Volatile.Read(ref _active);
        if (active == null || active.Window != window || window.Invalidated.IsCancellationRequested ||
            Interlocked.CompareExchange(ref active.Claimed, 1, 0) != 0 || window.Invalidated.IsCancellationRequested) return null;
        return new(active.Generation, active.Revoke);
    }

    internal delegate ValueTask<(ObservationDisplay Display, CancellationToken Lost)?> DisplayReader(string channel, CancellationToken ct);

    internal Task ListenAsync(Guid workspace, WorkspaceAgent agent, DisplayReader display, CancellationToken closing) =>
        FollowPeerAsync(() => agent.ObservationPeer,
            (endpoint, ct) => ListenForPeerAsync(workspace, agent.Channel, endpoint, display, ct), closing);

    // A login may arrive after Host startup. Retire and join the original listener (even
    // when waiting for the local click) before listening for any later agent generation.
    internal static async Task FollowPeerAsync(Func<(string Account, int Session, string Generation)?> read,
        Func<(string Account, int Session, string Generation), CancellationToken, Task> listen, CancellationToken closing)
    {
        using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try
        {
            do
            {
                if (read() is not { } peer) continue;
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(closing);
                var listener = listen(peer, stop.Token);
                try
                {
                    while (!listener.IsCompleted && await tick.WaitForNextTickAsync(closing) && read() == peer) { }
                }
                finally
                {
                    await stop.CancelAsync();
                    await listener;
                }
            } while (await tick.WaitForNextTickAsync(closing));
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
    }

    private async Task ListenForPeerAsync(Guid workspace, string channel,
        (string Account, int Session, string Generation) endpoint, DisplayReader display, CancellationToken closing)
    {
        try
        {
            using var host = new SelectionProcess(Environment.ProcessId);
            var user = SelectionProcess.LocalUser(endpoint.Account);
            if (host.User == user || host.Session == endpoint.Session) return;
            var acl = SelectionProcess.Access(host.User, user);
            var expected = new SelectionHello(workspace, channel, endpoint.Session, host.Pid, 0, LocalPipe.Build);
            while (!closing.IsCancellationRequested)
            {
                using var pipe = NamedPipeServerStreamAcl.Create(expected.PipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 4096, acl);
                try
                {
                    await pipe.WaitForConnectionAsync(closing);
                    using var peer = new SelectionProcess(SelectionProcess.PeerPid(pipe, endpoint.Session));
                    host.VerifySuitePeer(peer, endpoint.Session, user);
                    using var opening = CancellationTokenSource.CreateLinkedTokenSource(closing);
                    opening.CancelAfter(TimeSpan.FromSeconds(3));
                    var hello = expected with { SelectorPid = peer.Pid };
                    if (await WebTaskWire.ReadAsync<SelectionHello>(pipe, opening.Token) != hello || !peer.Live ||
                        SelectionProcess.PeerPid(pipe, endpoint.Session) != peer.Pid || !_picker.Wait(0)) continue;
                    try { await ServeAsync(pipe, hello, endpoint.Generation, host, peer, user, display, opening.Token, closing); }
                    finally { _picker.Release(); }
                }
                catch (Exception) { /* Reject only this connection. No identity or pipe details in logs. */ }
            }
        }
        catch (Exception) { /* Invalid local account, protected process or occupied endpoint: leave the channel off. */ }
    }

    private async Task ServeAsync(Stream pipe, SelectionHello hello, string generation, SelectionProcess host, SelectionProcess peer,
        SecurityIdentifier user, DisplayReader read, CancellationToken opening, CancellationToken closing)
    {
        if (await read(hello.Channel, opening) is not { } initial || !initial.Lost.CanBeCanceled ||
            initial.Lost.IsCancellationRequested || initial.Display.Workspace != hello.Workspace ||
            initial.Display.SessionId != hello.Session || initial.Display.Channel != hello.Channel ||
            initial.Display.AgentGeneration != generation) return;
        var display = initial.Display;
        using var viewer = new SelectionProcess(display.ViewerPid);
        if (viewer.Session != host.Session || viewer.User != host.User) return;
        var offer = new SelectionOffer(hello, display.Epoch, display.GraphicsInstance, Guid.NewGuid());
        await LocalPipe.WriteAsync(pipe, offer, opening);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(closing, initial.Lost);
        using var close = stop.Token.UnsafeRegister(static s => ((Stream)s!).Dispose(), pipe);
        stop.CancelAfter(TimeSpan.FromMinutes(2));
        var picked = await WebTaskWire.ReadAsync<SelectionConfirmation>(pipe, stop.Token);
        if (!picked.Matches(offer) || !peer.Live || !viewer.Live) return;
        var app = picked.Application;
        using var process = new SelectionProcess(app.ProcessId);
        if (process.Session != hello.Session || process.User != user || process.Created != app.CreatedUtcTicks) return;
        var window = new SelectedObservationWindow(display, viewer.Created, picked.SelectionGeneration, app.WindowGeneration,
            app.Hwnd, app.ProcessId, app.CreatedUtcTicks, app.Title, app.Width, app.Height, true, stop.Token, peer.Pid);
        // A selection cannot stay parked indefinitely. A live observation has a separate, shorter lease.
        stop.CancelAfter(TimeSpan.FromMinutes(10));
        await MonitorAsync(pipe, window, offer.TargetGeneration, stop, async ct =>
            await read(hello.Channel, ct) == initial && peer.Live && viewer.Live && process.Live);
    }

    internal async Task MonitorAsync(Stream pipe, SelectedObservationWindow window, Guid generation,
        CancellationTokenSource stop, Func<CancellationToken, ValueTask<bool>> current)
    {
        var active = new Active(window, generation, stop);
        var token = stop.Token;
        try
        {
            if (generation == Guid.Empty || window.Invalidated != token || !window.DedicatedWindow ||
                !window.Project(generation).Valid || window.SelectionGeneration == Guid.Empty || window.WindowGeneration == Guid.Empty) return;
            byte number = 1;
            byte[] challenge = new byte[1], reply = new byte[1];
            while (!token.IsCancellationRequested)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(1));
                challenge[0] = (byte)(number | (Volatile.Read(ref active.Claimed) != 0 ? 0x80 : 0));
                await pipe.WriteAsync(challenge, timeout.Token);
                if (await pipe.ReadAsync(reply, timeout.Token) != 1 || reply[0] != challenge[0] ||
                    !await current(timeout.Token) || timeout.IsCancellationRequested) return;
                // No publication until the STA has serviced a fresh, post-confirmation check.
                if (Interlocked.CompareExchange(ref _active, active, null) is { } other && other != active) return;
                number = number == 127 ? (byte)1 : (byte)(number + 1);
                // An unsolicited byte, EOF or pipe error revokes immediately between checks.
                using var interval = CancellationTokenSource.CreateLinkedTokenSource(token);
                interval.CancelAfter(TimeSpan.FromMilliseconds(100));
                try { await pipe.ReadAsync(reply, interval.Token); return; }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && interval.IsCancellationRequested) { }
            }
        }
        finally
        {
            active.Revoke();
            Interlocked.CompareExchange(ref _active, null, active);
        }
    }
}
