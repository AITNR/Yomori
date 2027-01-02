using System.Diagnostics;
using System.IO.Pipes;
using Yomori.Transport;

namespace Yomori.Host;

internal static class WebTaskPipe
{
    internal static async Task ListenAsync(Guid workspace, HostState state, CancellationToken closing)
    {
        var name = WebTaskWire.Name(workspace, AppContext.BaseDirectory);
        var image = Path.Combine(AppContext.BaseDirectory, "..", "webbridge", "Yomori.WebBridge.exe");
        while (!closing.IsCancellationRequested)
        {
            using var pipe = LocalPipe.Listen(name);
            try
            {
                await pipe.WaitForConnectionAsync(closing);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(closing);
                var deadline = Environment.TickCount64 + 8000;
                wait.CancelAfter(TimeSpan.FromSeconds(8));
                var ct = wait.Token;
                int pid = WebTaskWire.Verify(pipe, image);
                using var peer = Process.GetProcessById(pid);
                // Pin this process for the entire transaction, including the final synchronous check.
                _ = peer.SafeHandle;
                if (peer.HasExited || WebTaskWire.Verify(pipe, image) != pid) continue;
                var hello = await WebTaskWire.ReadAsync<TaskHandshake>(pipe, ct);
                if (hello != new TaskHandshake(workspace, state.Epoch, WebTaskWire.Role, LocalPipe.Build, pid)) continue;
                await LocalPipe.WriteAsync(pipe, hello with { Pid = Environment.ProcessId }, ct);
                var call = await WebTaskWire.ReadAsync<TaskCall>(pipe, ct);
                if (!call.Valid()) continue;
                using var signal = call.Watch == Guid.Empty ? null : EventWaitHandle.OpenExisting(WebTaskWire.Revocation(call.Watch));
                bool Current() => Live(peer, signal, deadline, ct);
                var answer = await state.HandleWebTaskAsync(call, Current, ct);
                await LocalPipe.WriteAsync(pipe, answer, ct);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException
                or System.Text.Json.JsonException or InvalidDataException or InvalidOperationException or ArgumentException
                or System.ComponentModel.Win32Exception or WaitHandleCannotBeOpenedException)
            {
                // A probe closes after the handshake. Other failures are also connection-local.
                // Do not log the request, device, authorization, paths, or transport exception.
            }
        }
    }

    internal static bool Live(Process peer, EventWaitHandle? signal, long deadline, CancellationToken wait)
    {
        try { return signal != null && !peer.HasExited && Environment.TickCount64 < deadline &&
            !wait.IsCancellationRequested && !signal.WaitOne(0); }
        catch (Exception) { return false; }
    }
}
