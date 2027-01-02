using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using Yomori.Transport;

namespace Yomori.Services;

/// <summary>The UI lifetime is independent from the legacy barrier held by the Host.</summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly string _name;
    private readonly string _image;
    private readonly CancellationTokenSource _stop = new();
    private Mutex? _mutex;
    private Task? _listener;

    // The optional test namespace is never supplied by a desktop command line.
    internal SingleInstance(Guid? testNamespace = null)
    {
        using var process = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new UnauthorizedAccessException();
        _name = $"Yomori.Frontend.{sid}.{process.SessionId}";
        if (testNamespace.HasValue) _name += $".Test.{testNamespace:N}";
        _image = Environment.ProcessPath ?? throw new InvalidOperationException("无法核对界面程序。");
    }

    internal bool TryClaim()
    {
        // Only the first creator is the owner. Never downgrade an ACL/name failure to success.
        ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
        if (_mutex != null) throw new InvalidOperationException();
        var mutex = new Mutex(false, @"Local\" + _name, out var created);
        if (!created)
        {
            mutex.Dispose();
            return false;
        }
        _mutex = mutex;
        return true;
    }

    internal async Task<bool> SignalExistingAsync(DesktopActivation activation, CancellationToken cancellationToken = default)
    {
        var bytes = activation.Encode();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8)); // the winner may still be loading WinUI
        using var pipe = new NamedPipeClientStream(".", _name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
        LocalPipe.Verify(pipe, _image);
        await pipe.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
        var ack = new byte[1];
        await pipe.ReadExactlyAsync(ack, timeout.Token).ConfigureAwait(false);
        return ack[0] == 1;
    }

    internal void StartListener(Func<DesktopActivation, bool> dispatch, Action<Exception> report)
    {
        if (_mutex == null || _listener != null) throw new InvalidOperationException();
        // Create synchronously so OnLaunched can fail before connecting if the endpoint is unavailable.
        var server = LocalPipe.Listen(_name);
        var stop = _stop.Token;
        _listener = Task.Run(async () =>
        {
            using (server)
            {
                try
                {
                    var bytes = new byte[DesktopActivation.Size];
                    while (!stop.IsCancellationRequested)
                    {
                        await server.WaitForConnectionAsync(stop).ConfigureAwait(false);
                        try
                        {
                            using var request = CancellationTokenSource.CreateLinkedTokenSource(stop);
                            request.CancelAfter(TimeSpan.FromSeconds(2));
                            LocalPipe.Verify(server, _image);
                            await server.ReadExactlyAsync(bytes, request.Token).ConfigureAwait(false);
                            var accepted = DesktopActivation.TryDecode(bytes, out var activation) && dispatch(activation);
                            await server.WriteAsync(new byte[] { accepted ? (byte)1 : (byte)0 }, request.Token).ConfigureAwait(false);
                        }
                        catch (Exception error) when (!stop.IsCancellationRequested)
                        {
                            if (FailureLog.HandledRouteTraceEnabled)
                                FailureLog.Write("catch-route.delegated.single-instance.request.e2a5144b", handledRoute: true);
                            // A stale, unauthorised or stalled client must not disable subsequent activations.
                            report(error);
                        }
                        finally { server.Disconnect(); }
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.normal.single-instance.stop.7e2da92b", handledRoute: true);
                }
                catch (Exception error)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.single-instance.listener.f3b1f3f6", handledRoute: true);
                    report(error);
                }
            }
        });
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _listener?.GetAwaiter().GetResult(); // no UI work is awaited by the listener
        _stop.Dispose();
        _mutex?.Dispose();
        _mutex = null;
    }
}
