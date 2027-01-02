using System.Diagnostics;
using Yomori.Transport;

namespace Yomori.Host;

internal static class WebInputHostPipe
{
    internal static async Task ListenAsync(Guid workspace, Guid epoch, WebInputCoordinator state, CancellationToken closing)
    {
        var name = WebInputHostWire.Name(workspace, AppContext.BaseDirectory);
        var image = Path.Combine(AppContext.BaseDirectory, "..", "webbridge", "Yomori.WebBridge.exe");
        while (!closing.IsCancellationRequested)
        {
            using var pipe = LocalPipe.Listen(name);
            try
            {
                await pipe.WaitForConnectionAsync(closing).ConfigureAwait(false);
                using var opening = CancellationTokenSource.CreateLinkedTokenSource(closing);
                opening.CancelAfter(TimeSpan.FromSeconds(3));
                int pid = WebTaskWire.Verify(pipe, image);
                using var process = Process.GetProcessById(pid);
                _ = process.SafeHandle;
                using var lost = CancellationTokenSource.CreateLinkedTokenSource(closing);
                process.Exited += (_, _) => { try { lost.Cancel(); } catch (ObjectDisposedException) { } };
                process.EnableRaisingEvents = true;
                var hello = await WebTaskWire.ReadAsync<InputHostHello>(pipe, opening.Token).ConfigureAwait(false);
                if (hello != new InputHostHello(workspace, epoch, WebInputHostWire.Role, LocalPipe.Build, pid) ||
                    process.HasExited || WebTaskWire.Verify(pipe, image) != pid) continue;
                bool available = state.Available;
                await LocalPipe.WriteAsync(pipe, new InputHostWelcome(hello with { Pid = Environment.ProcessId }, available), opening.Token);
                if (available) await ServeAsync(pipe, state, new(pid, lost.Token));
            }
            catch (Exception) { /* A malformed request or a lost peer ends this pipe only. */ }
        }
    }

    internal static async Task ServeAsync(Stream pipe, WebInputCoordinator state, WebInputPeer peer)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(peer.Lost);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
        async Task WatchAsync()
        {
            try
            {
                while (await timer.WaitForNextTickAsync(stop.Token))
                    if (state.Occupied) await state.CheckAsync();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        var watch = WatchAsync();
        try
        {
            while (!peer.Lost.IsCancellationRequested)
            {
                var call = await WebTaskWire.ReadAsync<InputHostCall>(pipe, peer.Lost).ConfigureAwait(false);
                if (!call.Valid()) return;
                var result = await state.CallAsync(peer, call).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(peer.Lost);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(500));
                await LocalPipe.WriteAsync(pipe, result, timeout.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await state.DisconnectAsync(peer).ConfigureAwait(false);
            await watch.ConfigureAwait(false);
        }
    }
}
