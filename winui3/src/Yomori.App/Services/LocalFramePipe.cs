using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Yomori.Services;

// One instance, one process, one handshake. No client-supplied handles or resource names.
internal sealed class LocalFramePipe
{
    private const int RecentReturnCapacity = 64;
    internal const string Protocol = "window_pipe_v1";
    internal readonly string Id = Guid.NewGuid().ToString("N");
    internal readonly string Name = "YomoriFrames_" + Guid.NewGuid().ToString("N");
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly NamedPipeServerStream _pipe;
    private readonly CancellationTokenSource _stop;
    private readonly int _pid;
    private readonly long _started;
    private readonly long _created = Environment.TickCount64;
    private readonly int _handshakeTimeoutMs;
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ReadOnlyFramePump _pump;
    private readonly object _returnGate = new();
    private readonly Queue<ReturnReceipt> _recentReturns = new();
    internal string DiagnosticId { get; }
    private int _connected, _startedOnce;
    private long _returned;
    private readonly record struct ReturnReceipt(long Sequence, long CapturedAtMs);
    internal ReadOnlyFrameBuffer.Source? Origin { get; init; }
    internal string Secret => Convert.ToHexString(_key);
    internal Task Completion => _done.Task;
    internal bool Connected => Volatile.Read(ref _connected) != 0;
    internal long Returned => Interlocked.Read(ref _returned);
    // This proves the exact frame ticket passed through the pump's successful
    // return path. A UI timestamp or the aggregate count is insufficient.
    internal bool HasReturned(long sequence, long capturedAtMs)
    {
        if (sequence <= 0 || capturedAtMs <= 0) return false;
        lock (_returnGate)
            return _recentReturns.Any(item => item.Sequence == sequence && item.CapturedAtMs == capturedAtMs);
    }
    internal bool Continuous => _pump.Continuous;
    internal object? VideoStatus => _pump.VideoStatus;
    internal long Dropped => _pump.Dropped;
    internal string Result { get; private set; } = "pending";

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint rights, bool inherit, int pid);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint rights, out SafeAccessTokenHandle token);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exit, out long kernel, out long user);

    internal static long VerifyPeer(int pid, string? diagnosticId = null)
    {
        using var self = Process.GetCurrentProcess();
        using var peer = Process.GetProcessById(pid);
        using var handle = OpenProcess(0x1000, false, pid);
        if (handle.IsInvalid)
            throw PeerNativeError(Marshal.GetLastPInvokeError(), "frame-pipe.open-peer-process", pid, diagnosticId);
        if (peer.SessionId != self.SessionId) throw new UnauthorizedAccessException();
        if (!GetProcessTimes(handle, out var created, out var exit, out _, out _))
            throw PeerNativeError(Marshal.GetLastPInvokeError(), "frame-pipe.peer-process-times", pid, diagnosticId);
        if (created <= 0 || exit != 0) throw new UnauthorizedAccessException();
        if (!OpenProcessToken(handle, 8, out var token))
            throw PeerNativeError(Marshal.GetLastPInvokeError(), "frame-pipe.open-peer-token", pid, diagnosticId);
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        using (var current = WindowsIdentity.GetCurrent())
            if (current.User == null || identity.User is not { } peerSid || !current.User.Equals(peerSid)) throw new UnauthorizedAccessException();
        return created;
    }

    private static UnauthorizedAccessException PeerNativeError(int code, string stage, int pid, string? diagnosticId)
    {
        var error = new Win32Exception(code);
        FailureLog.Write(stage, error, diagnosticId, pid, FailureLog.Level.Warning);
        return new UnauthorizedAccessException("无法核验同用户、同会话的本机客户端", error);
    }

    internal LocalFramePipe(int pid, long started, ReadOnlyFramePump pump, CancellationToken lifetime,
        string? diagnosticId = null, int handshakeTimeoutMs = 5000)
    {
        DiagnosticId = diagnosticId ?? Guid.NewGuid().ToString("N")[..12];
        _pid = pid;
        _started = started;
        _pump = pump;
        _handshakeTimeoutMs = handshakeTimeoutMs;
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User ?? throw new UnauthorizedAccessException();
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.FullControl, AccessControlType.Allow));
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        try
        {
            _pipe = NamedPipeServerStreamAcl.Create(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 4096, acl);
        }
        catch {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.local-frame-pipe.local-frame-pipe.5448fc7a", handledRoute: true);
            _stop.Dispose(); throw;
        }
    }

    internal void Stop()
    {
        try { _stop.Cancel(); } catch (ObjectDisposedException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.local-frame-pipe.stop.f3b7e56c", handledRoute: true);
        }
        catch (Exception error) { FailureLog.Write("frame-pipe.request-stop", error, DiagnosticId, _pid); }
    }

    internal async Task RunAsync(string first, string second)
    {
        if (Interlocked.Exchange(ref _startedOnce, 1) != 0) throw new InvalidOperationException();
        var stopped = _stop.Token;
        using var deadline = new CancellationTokenSource();
        using var io = CancellationTokenSource.CreateLinkedTokenSource(stopped, deadline.Token);
        var ct = io.Token;
        _ = _pump.Completion.ContinueWith(_ => Stop(), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default);
        var stage = "wait-for-peer";
        try
        {
            deadline.CancelAfter(_handshakeTimeoutMs);
            await _pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            stage = "verify-peer-pid";
            using var self = Process.GetCurrentProcess();
            if (!GetNamedPipeClientProcessId(_pipe.SafePipeHandle, out var pid))
                throw PeerNativeError(Marshal.GetLastPInvokeError(), "frame-pipe.query-peer-pid", _pid, DiagnosticId);
            if (pid != _pid) throw new UnauthorizedAccessException();
            stage = "verify-peer-session";
            if (!GetNamedPipeClientSessionId(_pipe.SafePipeHandle, out var session))
                throw PeerNativeError(Marshal.GetLastPInvokeError(), "frame-pipe.query-peer-session", _pid, DiagnosticId);
            if (session != self.SessionId) throw new UnauthorizedAccessException();
            stage = "verify-peer-identity";
            if (VerifyPeer(_pid, DiagnosticId) != _started) throw new UnauthorizedAccessException();
            var proof = new byte[32];
            stage = "verify-proof";
            try
            {
                await _pipe.ReadExactlyAsync(proof, ct).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(proof, _key)) throw new UnauthorizedAccessException();
            }
            finally { CryptographicOperations.ZeroMemory(proof); }
            if (Environment.TickCount64 - _created >= _handshakeTimeoutMs)
                throw new TimeoutException();
            CryptographicOperations.ZeroMemory(_key);
            Volatile.Write(ref _connected, 1);
            stage = "publish-slot-names";
            const string prefix = @"Local\YomoriRead_";
            if (first == second || !first.StartsWith(prefix, StringComparison.Ordinal) || !second.StartsWith(prefix, StringComparison.Ordinal) ||
                first.Length != prefix.Length + 32 || second.Length != first.Length) throw new InvalidDataException();
            await _pipe.WriteAsync(Encoding.ASCII.GetBytes(first[prefix.Length..] + second[prefix.Length..]), ct).ConfigureAwait(false);
            var command = new byte[1];
            var frame = new byte[25];
            var echo = new byte[25];
            while (true)
            {
                stage = "read-command";
                deadline.CancelAfter(30000);
                await _pipe.ReadExactlyAsync(command, ct).ConfigureAwait(false);
                stage = "validate-command";
                if (command[0] != 1) throw new InvalidDataException();
                deadline.CancelAfter(5000);
                stage = "borrow-frame";
                var ticket = await _pump.BorrowAsync(ct).ConfigureAwait(false);
                frame[0] = checked((byte)ticket.Index);
                BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(1), ticket.Version);
                BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(9), ticket.Image.Sequence);
                BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(17), ticket.Image.CapturedAtMs);
                deadline.CancelAfter(5000);
                stage = "deliver-frame";
                await _pipe.WriteAsync(frame, ct).ConfigureAwait(false);
                stage = "read-return-receipt";
                await _pipe.ReadExactlyAsync(echo, ct).ConfigureAwait(false);
                stage = "validate-return-receipt";
                if (!echo.AsSpan().SequenceEqual(frame)) throw new InvalidDataException();
                stage = "return-frame";
                _pump.Return(ticket);
                lock (_returnGate)
                {
                    if (_recentReturns.Count == RecentReturnCapacity) _recentReturns.Dequeue();
                    _recentReturns.Enqueue(new(ticket.Image.Sequence, ticket.Image.CapturedAtMs));
                }
                Interlocked.Increment(ref _returned);
                stage = "acknowledge-return";
                await _pipe.WriteAsync(command, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !stopped.IsCancellationRequested)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.local-frame-pipe.run-async.62d37766", handledRoute: true);
            RecordEnd("timeout", error, FailureLog.Level.Warning);
        }
        catch (TimeoutException error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.local-frame-pipe.run-async.804c4d8f", handledRoute: true);
            RecordEnd("timeout", error, FailureLog.Level.Warning);
        }
        catch (OperationCanceledException error) when (stopped.IsCancellationRequested)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.local-frame-pipe.run-async.8e5a37ae", handledRoute: true);
            var result = _pump.Completion.IsCompleted ? "source-ended" : "stopped";
            RecordEnd(result, error, FailureLog.Level.Info);
        }
        catch (UnauthorizedAccessException error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.local-frame-pipe.run-async.1158a3ce", handledRoute: true);
            RecordEnd("peer", error, FailureLog.Level.Warning);
        }
        catch (InvalidDataException error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.local-frame-pipe.run-async.dd12bf9d", handledRoute: true);
            RecordEnd("protocol", error, FailureLog.Level.Warning);
        }
        catch (IOException error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.local-frame-pipe.run-async.5c4f069d", handledRoute: true);
            RecordEnd("disconnected", error, FailureLog.Level.Warning);
        }
        catch (Exception error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.local-frame-pipe.run-async.a138cb19", handledRoute: true);
            RecordEnd("capture", error, FailureLog.Level.Error);
        }
        finally
        {
            Volatile.Write(ref _connected, 0);
            CryptographicOperations.ZeroMemory(_key);
            Exception? releaseError = null;
            try { _pipe.Dispose(); }
            catch (Exception error)
            {
                releaseError = error;
                FailureLog.Write("frame-pipe.dispose-pipe", error, DiagnosticId, _pid);
            }
            try { await _pump.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error)
            {
                releaseError ??= error;
                FailureLog.Write("frame-pipe.dispose-source", error, DiagnosticId, _pid);
            }
            if (_pump.ReaderFailure is { } failure and not ReadOnlyFrameBuffer.Failure.Closed)
                FailureLog.Write("frame-pipe.reader-invalidated", correlation: DiagnosticId, code: (int)failure,
                    level: FailureLog.Level.Warning, elapsedMs: Environment.TickCount64 - _created);
            if (_pump.CaptureFailure is { } captureFailure)
                FailureLog.Write("frame-pipe.reader-source-failed", captureFailure, DiagnosticId, _pid,
                    elapsedMs: Environment.TickCount64 - _created);
            try { _stop.Dispose(); }
            catch (Exception error)
            {
                releaseError ??= error;
                FailureLog.Write("frame-pipe.dispose-stop", error, DiagnosticId, _pid);
            }
            if (releaseError is null) _done.TrySetResult();
            else _done.TrySetException(new InvalidOperationException("双槽流释放失败", releaseError));
        }

        void RecordEnd(string result, Exception error, FailureLog.Level level)
        {
            Result = result;
            FailureLog.Write("frame-pipe." + stage + "-" + result, error, DiagnosticId, _pid, level,
                elapsedMs: Environment.TickCount64 - _created);
        }
    }
}
