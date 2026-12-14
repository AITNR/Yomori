using System.Buffers.Binary;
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
    internal const string Protocol = "window_pipe_v1";
    internal readonly string Id = Guid.NewGuid().ToString("N");
    internal readonly string Name = "YomoriFrames_" + Guid.NewGuid().ToString("N");
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly NamedPipeServerStream _pipe;
    private readonly CancellationTokenSource _stop;
    private readonly int _pid;
    private readonly long _started;
    private readonly long _created = Environment.TickCount64;
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ReadOnlyFramePump _pump;
    private int _connected, _startedOnce;
    private long _returned;
    internal ReadOnlyFrameBuffer.Source? Origin { get; init; }
    internal string Secret => Convert.ToHexString(_key);
    internal Task Completion => _done.Task;
    internal bool Connected => Volatile.Read(ref _connected) != 0;
    internal long Returned => Interlocked.Read(ref _returned);
    internal long Dropped => _pump.Dropped;
    internal string Result { get; private set; } = "pending";

    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint rights, bool inherit, int pid);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(SafeProcessHandle process, uint rights, out SafeAccessTokenHandle token);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exit, out long kernel, out long user);

    internal static long VerifyPeer(int pid)
    {
        using var self = Process.GetCurrentProcess();
        using var peer = Process.GetProcessById(pid);
        using var handle = OpenProcess(0x1000, false, pid);
        if (handle.IsInvalid || peer.SessionId != self.SessionId || !GetProcessTimes(handle, out var created, out var exit, out _, out _) ||
            created <= 0 || exit != 0 || !OpenProcessToken(handle, 8, out var token)) throw new UnauthorizedAccessException();
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        using (var current = WindowsIdentity.GetCurrent())
            if (current.User == null || identity.User is not { } peerSid || !current.User.Equals(peerSid)) throw new UnauthorizedAccessException();
        return created;
    }

    internal LocalFramePipe(int pid, long started, ReadOnlyFramePump pump, CancellationToken lifetime)
    {
        _pid = pid;
        _started = started;
        _pump = pump;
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
        catch { _stop.Dispose(); throw; }
    }

    internal void Stop()
    {
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
    }

    internal async Task RunAsync(string first, string second)
    {
        if (Interlocked.Exchange(ref _startedOnce, 1) != 0) throw new InvalidOperationException();
        var ct = _stop.Token;
        _ = _pump.Completion.ContinueWith(_ => Stop(), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default);
        try
        {
            _stop.CancelAfter(5000);
            await _pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            using var self = Process.GetCurrentProcess();
            if (!GetNamedPipeClientProcessId(_pipe.SafePipeHandle, out var pid) || pid != _pid ||
                !GetNamedPipeClientSessionId(_pipe.SafePipeHandle, out var session) || session != self.SessionId ||
                VerifyPeer(_pid) != _started) throw new UnauthorizedAccessException();
            var proof = new byte[32];
            await _pipe.ReadExactlyAsync(proof, ct).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(proof, _key) || Environment.TickCount64 - _created >= 5000)
                throw new UnauthorizedAccessException();
            CryptographicOperations.ZeroMemory(proof);
            CryptographicOperations.ZeroMemory(_key);
            Volatile.Write(ref _connected, 1);
            const string prefix = @"Local\YomoriRead_";
            if (first == second || !first.StartsWith(prefix, StringComparison.Ordinal) || !second.StartsWith(prefix, StringComparison.Ordinal) ||
                first.Length != prefix.Length + 32 || second.Length != first.Length) throw new InvalidDataException();
            await _pipe.WriteAsync(Encoding.ASCII.GetBytes(first[prefix.Length..] + second[prefix.Length..]), ct).ConfigureAwait(false);
            var command = new byte[1];
            var frame = new byte[25];
            var echo = new byte[25];
            while (true)
            {
                _stop.CancelAfter(30000);
                await _pipe.ReadExactlyAsync(command, ct).ConfigureAwait(false);
                if (command[0] != 1) throw new InvalidDataException();
                _stop.CancelAfter(5000);
                var ticket = await _pump.BorrowAsync(ct).ConfigureAwait(false);
                frame[0] = checked((byte)ticket.Index);
                BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(1), ticket.Version);
                BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(9), ticket.Image.Sequence);
                BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(17), ticket.Image.CapturedAtMs);
                _stop.CancelAfter(5000);
                await _pipe.WriteAsync(frame, ct).ConfigureAwait(false);
                await _pipe.ReadExactlyAsync(echo, ct).ConfigureAwait(false);
                if (!echo.AsSpan().SequenceEqual(frame)) throw new InvalidDataException();
                _pump.Return(ticket);
                Interlocked.Increment(ref _returned);
                await _pipe.WriteAsync(command, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { Result = "stopped"; }
        catch (UnauthorizedAccessException) { Result = "peer"; }
        catch (InvalidDataException) { Result = "protocol"; }
        catch (IOException) { Result = "disconnected"; }
        catch (Exception) { Result = "capture"; }
        finally
        {
            Volatile.Write(ref _connected, 0);
            CryptographicOperations.ZeroMemory(_key);
            try
            {
                _pipe.Dispose();
                await _pump.DisposeAsync().ConfigureAwait(false);
                _done.TrySetResult();
            }
            catch (Exception) { _done.TrySetException(new InvalidOperationException("双槽流释放失败")); }
            finally { _stop.Dispose(); }
        }
    }
}
