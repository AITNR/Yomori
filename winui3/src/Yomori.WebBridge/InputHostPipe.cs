using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using Yomori.Transport;

namespace Yomori.WebBridge;

// A single authenticated W5 connection. Neither a W4 watch nor a Web/task handshake
// conveys this permission. Never reconnect or replay a call after losing its reply.
internal sealed class InputHostPipe : IDisposable
{
    private readonly Stream _pipe;
    private readonly SemaphoreSlim _exchange = new(1, 1);
    private readonly CancellationTokenSource _lost = new();
    private TaskCompletionSource<InputHostReply>? _pending;
    private int _closed;
    internal CancellationToken Lost => _lost.Token;
    internal Guid Workspace { get; }
    internal Guid Epoch { get; }

    private InputHostPipe(Stream pipe, Guid workspace, Guid epoch)
    {
        (_pipe, Workspace, Epoch) = (pipe, workspace, epoch);
        _ = ReadAsync();
    }

    internal static async Task<InputHostPipe?> ConnectAsync(Guid workspace, Guid epoch, string serverDirectory,
        CancellationToken stopping)
    {
        if (workspace == Guid.Empty || epoch == Guid.Empty || stopping.IsCancellationRequested) return null;
        NamedPipeClientStream? pipe = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            pipe = new NamedPipeClientStream(".", WebInputHostWire.Name(workspace, serverDirectory),
                PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(1500, limit.Token).ConfigureAwait(false);
            var image = Path.Combine(serverDirectory, "Yomori.Host.exe");
            int pid = WebTaskWire.Verify(pipe, image);
            using var process = Process.GetProcessById(pid);
            _ = process.SafeHandle;
            var host = await HandshakeAsync(pipe, workspace, epoch, pid, limit.Token).ConfigureAwait(false);
            if (process.HasExited || WebTaskWire.Verify(pipe, image) != pid || limit.IsCancellationRequested)
                throw new InvalidDataException();
            return host;
        }
        catch (Exception) { pipe?.Dispose(); return null; }
    }

    internal static async Task<InputHostPipe> HandshakeAsync(Stream pipe, Guid workspace, Guid epoch, int pid,
        CancellationToken ct)
    {
        if (workspace == Guid.Empty || epoch == Guid.Empty || pid <= 0) throw new InvalidDataException();
        var hello = new InputHostHello(workspace, epoch, WebInputHostWire.Role, LocalPipe.Build, Environment.ProcessId);
        await LocalPipe.WriteAsync(pipe, hello, ct).ConfigureAwait(false);
        var welcome = await WebTaskWire.ReadAsync<InputHostWelcome>(pipe, ct).ConfigureAwait(false);
        if (!welcome.Available || welcome.Host != (hello with { Pid = pid })) throw new InvalidDataException();
        return new(pipe, workspace, epoch);
    }

    // Keep reading even during the local decision. EOF revokes a pending review immediately,
    // and an unsolicited reply can never be consumed by the next operation.
    private async Task ReadAsync()
    {
        try
        {
            while (!Lost.IsCancellationRequested)
            {
                var reply = await WebTaskWire.ReadAsync<InputHostReply>(_pipe, Lost).ConfigureAwait(false);
                if (Interlocked.Exchange(ref _pending, null) is not { } pending) break;
                pending.TrySetResult(reply);
            }
        }
        catch (Exception) { /* The original Host connection is terminal. */ }
        finally { Dispose(); }
    }

    internal async Task<InputHostReply?> CallAsync(InputHostCall call, Func<bool>? current = null)
    {
        if (Lost.IsCancellationRequested || !call.Valid() || call.Source.Workspace != Workspace ||
            call.Source.Epoch != Epoch) return null;
        // Reserve wire order before yielding. Even if the previous exchange is done and the
        // OS buffers accept a synchronous write, do no I/O on the lease's lock-owning thread.
        await _exchange.WaitAsync().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            if (Lost.IsCancellationRequested || current?.Invoke() == false) return null;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Lost);
            limit.CancelAfter(TimeSpan.FromMilliseconds(call.Action == "verify" ? 3000 : 1000));
            var pending = new TaskCompletionSource<InputHostReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Interlocked.CompareExchange(ref _pending, pending, null) != null) throw new InvalidDataException();
            await LocalPipe.WriteAsync(_pipe, call, limit.Token).ConfigureAwait(false);
            var reply = await pending.Task.WaitAsync(limit.Token).ConfigureAwait(false);
            if (reply.Id != call.Id || limit.IsCancellationRequested ||
                (reply.Target != null) != (reply.Ok && call.Action == "inspect")) throw new InvalidDataException();
            return reply;
        }
        catch (Exception) { Dispose(); return null; }
        finally { _exchange.Release(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _ = _lost.CancelAsync();
        Interlocked.Exchange(ref _pending, null)?.TrySetCanceled();
        _pipe.Dispose();
    }
}
