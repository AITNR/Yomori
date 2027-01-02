using System.Diagnostics;
using System.IO.Pipes;
using Yomori.Transport;

namespace Yomori.Host;

internal static class WebObservationHostPipe
{
    // One connection owns one immutable identity. EOF is a terminal revocation, including
    // when the Host dies without being able to send a final message. No auto-reconnection.
    internal static async Task ListenAsync(Guid workspace, Guid epoch, WebObservationTargets? targets, CancellationToken closing,
        ControllerInputEndpoint? input = null)
    {
        var name = WebObservationHostWire.Name(workspace, AppContext.BaseDirectory);
        var image = Path.Combine(AppContext.BaseDirectory, "..", "webbridge", "Yomori.WebBridge.exe");
        while (!closing.IsCancellationRequested)
        {
            using var pipe = LocalPipe.Listen(name);
            try
            {
                await pipe.WaitForConnectionAsync(closing);
                using var opening = CancellationTokenSource.CreateLinkedTokenSource(closing);
                opening.CancelAfter(TimeSpan.FromSeconds(3));
                var ct = opening.Token;
                int pid = WebTaskWire.Verify(pipe, image);
                using var peer = Process.GetProcessById(pid);
                _ = peer.SafeHandle;
                if (peer.HasExited || WebTaskWire.Verify(pipe, image) != pid) continue;
                var hello = await WebTaskWire.ReadAsync<ObservationHostHello>(pipe, ct);
                if (hello != new ObservationHostHello(workspace, epoch, WebObservationHostWire.Role, LocalPipe.Build, pid)) continue;
                bool available = targets?.Available == true;
                await LocalPipe.WriteAsync(pipe, new ObservationHostWelcome(hello with { Pid = Environment.ProcessId }, available), ct);
                if (targets == null || !available) continue;
                var query = await WebTaskWire.ReadAsync<ObservationHostQuery>(pipe, ct);
                if (await targets.InspectAsync(workspace, epoch, query.Channel, ct) is not { } proof) continue;
                await WatchAsync(pipe, peer, proof, targets, ct, closing, input);
            }
            catch (Exception)
            {
                // A probe may close after the handshake. Malformed data, stale process
                // handles, source failures and lost peers all fail only this connection.
                // Never log the query, identity, process details or transport exception.
            }
        }
    }

    private static async Task WatchAsync(NamedPipeServerStream pipe, Process peer, ObservationProof proof,
        WebObservationTargets targets, CancellationToken opening, CancellationToken closing, ControllerInputEndpoint? input)
    {
        var window = proof.Window;
        var display = window.Display;
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(closing, window.Invalidated, proof.DisplayLost);
        var ct = lost.Token;
        using var disconnect = ct.UnsafeRegister(static s => ((PipeStream)s!).Dispose(), pipe);
        using var process = Process.GetProcessById(window.ProcessId);
        using var viewer = Process.GetProcessById(display.ViewerPid);
        using var self = Process.GetCurrentProcess();
        // Only the trusted target-session provider can resolve the HWND. Never pass the
        // foreign HWND to a user32 API in the controller's session. Pin process objects
        // so a PID reused during the observation is never followed.
        foreach (var owner in new[] { peer, process, viewer })
        {
            _ = owner.SafeHandle;
            owner.Exited += Exited;
            owner.EnableRaisingEvents = true;
        }
        void Exited(object? sender, EventArgs args)
        {
            try { lost.Cancel(); } catch (ObjectDisposedException) { }
        }

        bool Live() => !ct.IsCancellationRequested && !peer.HasExited && !process.HasExited && !viewer.HasExited &&
            !window.Invalidated.IsCancellationRequested && !proof.DisplayLost.IsCancellationRequested;
        async ValueTask<bool> CurrentAsync(CancellationToken token) => Live() &&
            await targets.InspectAsync(display.Workspace, display.Epoch, display.Channel, token) == proof && Live();

        if (process.SessionId != display.SessionId || process.StartTime.ToUniversalTime().Ticks != window.ProcessCreatedUtcTicks ||
            viewer.SessionId != self.SessionId || viewer.StartTime.ToUniversalTime().Ticks != window.ViewerCreatedUtcTicks ||
            !await CurrentAsync(opening)) return;
        using var claim = targets.Claim(window);
        if (claim == null || !Live()) return;
        await using var frames = ControllerFramePermit.Listen(peer, window, claim.Generation, ct, input);
        await LocalPipe.WriteAsync(pipe, window.Project(claim.Generation), opening);

        // The Bridge can demand a fresh check before every use. Also recheck when it is
        // idle (e.g. awaiting the approval dialog or an encoder with no new frames).
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        var tick = timer.WaitForNextTickAsync(ct).AsTask();
        long checkedAt = Environment.TickCount64;
        byte[] request = new byte[1], response = [WebObservationHostWire.Current];
        var read = pipe.ReadAsync(request, ct).AsTask();
        while (Live())
        {
            await Task.WhenAny(tick, read);
            // Bound an abandoned lookup, while allowing the full 30-second approval dialog.
            if (Environment.TickCount64 - checkedAt >= 45000) return;
            bool reply = read.IsCompleted;
            if (reply && (await read != 1 || request[0] != WebObservationHostWire.Recheck)) return;
            if (tick.IsCompleted)
            {
                if (!await tick) return;
                tick = timer.WaitForNextTickAsync(ct).AsTask();
            }
            using var check = CancellationTokenSource.CreateLinkedTokenSource(ct);
            check.CancelAfter(TimeSpan.FromSeconds(1));
            if (!await CurrentAsync(check.Token)) return;
            if (!reply) continue;
            await pipe.WriteAsync(response, check.Token);
            checkedAt = Environment.TickCount64;
            read = pipe.ReadAsync(request, ct).AsTask();
        }
    }
}
