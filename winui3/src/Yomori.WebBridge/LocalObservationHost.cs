using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using Yomori.Transport;

namespace Yomori.WebBridge;

internal interface IObservationHost : IDisposable
{
    HostObservationWindow? Inspect(string channel);
    void Release(Guid targetGeneration);
}

internal sealed record HostObservationWindow(Guid Workspace, Guid Epoch, string Channel, Guid TargetGeneration,
    string Title, int Width, int Height, Guid GraphicsInstance, long Hwnd, int ProcessId, int SessionId,
    long ProcessCreatedUtcTicks, CancellationToken Invalidated)
{
    internal bool DedicatedWindow => true;
    internal string WindowIdentity => TargetGeneration.ToString("N");
    public override string ToString() => nameof(HostObservationWindow);
}

// Session.Inspect is synchronous and may run more than once per frame. Keep the authenticated
// pipe, one pending read for unsolicited invalidation, and exactly one outstanding recheck.
internal sealed class LocalObservationHost(Guid workspace, Guid epoch, string serverDirectory,
    CancellationToken stopping) : IObservationHost
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    private Watch? _watch;
    private bool _disposed;

    private async Task<NamedPipeClientStream> ConnectAsync(CancellationToken ct)
    {
        if (workspace == Guid.Empty || epoch == Guid.Empty) throw new InvalidDataException();
        var pipe = new NamedPipeClientStream(".", WebObservationHostWire.Name(workspace, serverDirectory),
            PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(1500, ct).ConfigureAwait(false);
            var image = Path.Combine(serverDirectory, "Yomori.Host.exe");
            int pid = WebTaskWire.Verify(pipe, image);
            using var process = Process.GetProcessById(pid);
            _ = process.SafeHandle;
            var hello = new ObservationHostHello(workspace, epoch, WebObservationHostWire.Role, LocalPipe.Build, Environment.ProcessId);
            await LocalPipe.WriteAsync(pipe, hello, ct).ConfigureAwait(false);
            var reply = await WebTaskWire.ReadAsync<ObservationHostWelcome>(pipe, ct).ConfigureAwait(false);
            if (!reply.Available || reply.Host != (hello with { Pid = pid }) || process.HasExited ||
                WebTaskWire.Verify(pipe, image) != pid) throw new InvalidDataException();
            return pipe;
        }
        catch { pipe.Dispose(); throw; }
    }

    internal async Task<bool> IsAvailableAsync(CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            using var probe = await ConnectAsync(limit.Token).ConfigureAwait(false);
            return !limit.IsCancellationRequested;
        }
        catch (Exception) { return false; }
    }

    private async Task<Watch> OpenAsync(string channel, CancellationToken ct)
    {
        var pipe = await ConnectAsync(ct).ConfigureAwait(false);
        try
        {
            await LocalPipe.WriteAsync(pipe, new ObservationHostQuery(channel), ct).ConfigureAwait(false);
            var identity = await WebTaskWire.ReadAsync<ObservationHostWindow>(pipe, ct).ConfigureAwait(false);
            if (!identity.Valid) throw new InvalidDataException();
            return new Watch(pipe, workspace, epoch, channel, identity, _stop.Token);
        }
        catch { pipe.Dispose(); throw; }
    }

    public HostObservationWindow? Inspect(string channel)
    {
        lock (_gate)
        {
            if (_disposed || _stop.IsCancellationRequested || !WebObservationHostWire.ValidChannel(channel)) return null;
            // An old owner's recheck must not acquire a replacement, even if the other
            // window is already selected and belongs to the same channel.
            if (_watch?.Window.Invalidated.IsCancellationRequested == true)
            {
                Drop();
                return null;
            }
            if (_watch != null && _watch.Window.Channel != channel) return null;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                limit.CancelAfter(TimeSpan.FromSeconds(_watch == null ? 3 : 1));
                _watch ??= OpenAsync(channel, limit.Token).GetAwaiter().GetResult();
                if (_watch.RecheckAsync(limit.Token).GetAwaiter().GetResult() && !limit.IsCancellationRequested &&
                    !_watch.Window.Invalidated.IsCancellationRequested) return _watch.Window;
            }
            catch (Exception) { /* No cached identity survives a failed check. */ }
            Drop();
            return null;
        }
    }

    public void Release(Guid targetGeneration)
    {
        lock (_gate)
            if (_watch?.Window.TargetGeneration == targetGeneration) Drop();
    }

    private void Drop()
    {
        _watch?.Dispose();
        _watch = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _stop.Cancel();
            Drop();
            _stop.Dispose();
        }
    }

    private sealed class Watch : IDisposable
    {
        private readonly NamedPipeClientStream _pipe;
        private readonly CancellationTokenSource _invalidated = new();
        private readonly CancellationTokenRegistration _registration;
        private TaskCompletionSource<bool>? _pending;
        private int _closed;
        internal HostObservationWindow Window { get; }

        internal Watch(NamedPipeClientStream pipe, Guid workspace, Guid epoch, string channel,
            ObservationHostWindow id, CancellationToken stopping)
        {
            _pipe = pipe;
            Window = new(workspace, epoch, channel, id.TargetGeneration, id.Title, id.Width, id.Height,
                id.GraphicsInstance, id.Hwnd, id.ProcessId, id.SessionId, id.ProcessCreatedUtcTicks, _invalidated.Token);
            _registration = stopping.UnsafeRegister(static s => ((Watch)s!).Close(), this);
            _ = ReadAsync();
        }

        private async Task ReadAsync()
        {
            try
            {
                var response = new byte[1];
                while (await _pipe.ReadAsync(response).ConfigureAwait(false) == 1 &&
                    response[0] == WebObservationHostWire.Current && Interlocked.Exchange(ref _pending, null) is { } pending)
                    pending.TrySetResult(true);
            }
            catch (Exception) { /* EOF or an I/O error revokes the same window. */ }
            finally { Close(); }
        }

        internal async Task<bool> RecheckAsync(CancellationToken ct)
        {
            var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Interlocked.CompareExchange(ref _pending, reply, null) != null || Window.Invalidated.IsCancellationRequested)
                return false;
            await _pipe.WriteAsync(new byte[] { WebObservationHostWire.Recheck }, ct).ConfigureAwait(false);
            return await reply.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        private void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            _ = _invalidated.CancelAsync();
            Interlocked.Exchange(ref _pending, null)?.TrySetResult(false);
            _pipe.Dispose();
        }

        public void Dispose()
        {
            Close();
            _registration.Dispose();
        }
    }
}
