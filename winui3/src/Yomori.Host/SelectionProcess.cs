using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Yomori.Host;

// Only the explicit picker uses a cross-account pipe. LocalPipe retains its original
// same-account, same-session policy. Pin each kernel process before trusting its PID.
internal sealed class SelectionProcess : IDisposable
{
    private readonly SafeProcessHandle _handle;
    internal int Pid { get; }
    internal int Session { get; }
    internal long Created { get; }
    internal SecurityIdentifier User { get; }
    internal string Image { get; }
    private bool High { get; }
    internal bool Live => !_handle.IsClosed && WaitForSingleObject(_handle, 0) == 258;
    public void Dispose() => _handle.Dispose();

    internal SelectionProcess(int pid)
    {
        Pid = pid;
        _handle = OpenProcess(0x101000, false, pid); // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
        try
        {
            var image = new StringBuilder(32768);
            int length = image.Capacity;
            if (pid <= 0 || _handle.IsInvalid || !ProcessIdToSessionId(pid, out int session) || session <= 0 ||
                !GetProcessTimes(_handle, out long created, out long exit, out _, out _) || created <= 0 || exit != 0 ||
                !QueryFullProcessImageNameW(_handle, 0, image, ref length) || length <= 0 ||
                !OpenProcessToken(_handle, 8, out var token)) throw new UnauthorizedAccessException();
            using (token)
            {
                User = Sid(token, 1); // TokenUser
                High = Sid(token, 25).Value == "S-1-16-12288"; // TokenIntegrityLevel, High
            }
            Image = image.ToString();
            Created = DateTime.FromFileTimeUtc(created).Ticks;
            Session = session;
            if (!Live) throw new UnauthorizedAccessException();
        }
        catch { Dispose(); throw; }
    }

    private static SecurityIdentifier Sid(SafeAccessTokenHandle token, int kind)
    {
        GetTokenInformation(token, kind, 0, 0, out int length);
        if (length is < 8 or > 4096) throw new UnauthorizedAccessException();
        var data = Marshal.AllocHGlobal(length);
        try
        {
            if (!GetTokenInformation(token, kind, data, length, out _)) throw new UnauthorizedAccessException();
            return new SecurityIdentifier(Marshal.ReadIntPtr(data));
        }
        finally { Marshal.FreeHGlobal(data); }
    }

    internal static bool Paired(int localSession, SecurityIdentifier localUser, int remoteSession,
        SecurityIdentifier remoteUser, int expectedSession, SecurityIdentifier expectedUser) =>
        localSession > 0 && remoteSession > 0 && remoteSession != localSession && remoteSession == expectedSession &&
        localUser != remoteUser && remoteUser == expectedUser;

    internal void VerifySuitePeer(SelectionProcess peer, int expectedSession, SecurityIdentifier expectedUser)
    {
        if (!Live || !peer.Live || !High || !peer.High || Pid != Environment.ProcessId ||
            !Paired(Session, User, peer.Session, peer.User, expectedSession, expectedUser) ||
            !string.Equals(Image, Path.Combine(AppContext.BaseDirectory, "Yomori.Host.exe"), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Image, peer.Image, StringComparison.OrdinalIgnoreCase) ||
            File.GetAttributes(Image).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(AppContext.BaseDirectory).HasFlag(FileAttributes.ReparsePoint))
            throw new UnauthorizedAccessException();
    }

    internal static int PeerPid(PipeStream pipe, int expectedSession)
    {
        uint pid, session = 0;
        bool found = pipe is NamedPipeServerStream
            ? GetNamedPipeClientProcessId(pipe.SafePipeHandle, out pid) && GetNamedPipeClientSessionId(pipe.SafePipeHandle, out session)
            : GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid) && GetNamedPipeServerSessionId(pipe.SafePipeHandle, out session);
        if (!found || pid == 0 || session != expectedSession) throw new UnauthorizedAccessException();
        return checked((int)pid);
    }

    internal static SecurityIdentifier LocalUser(string account)
    {
        if (account.StartsWith(@".\", StringComparison.Ordinal)) account = account[2..];
        string prefix = Environment.MachineName + @"\";
        if (account.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) account = account[prefix.Length..];
        if (string.IsNullOrWhiteSpace(account) || account.IndexOfAny(['\\', '/', '@']) >= 0)
            throw new UnauthorizedAccessException();
        var user = (SecurityIdentifier)new NTAccount(Environment.MachineName, account).Translate(typeof(SecurityIdentifier));
        if (!user.IsAccountSid() || !string.Equals(user.Translate(typeof(NTAccount)).Value, prefix + account,
            StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException();
        return user;
    }

    internal const PipeAccessRights Rights = PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.Synchronize;

    // GENERIC_WRITE would also request FILE_CREATE_PIPE_INSTANCE. Open with only the
    // exact rights on the selector ACE, local namespace, identification-only SQOS.
    internal static async Task<NamedPipeClientStream> ConnectAsync(string name, CancellationToken ct)
    {
        if (name.Length is 0 or > 220 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            throw new UnauthorizedAccessException();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMilliseconds(1500));
        while (true)
        {
            limit.Token.ThrowIfCancellationRequested();
            var handle = CreateFileW(@"\\.\pipe\" + name, (uint)Rights, 0, 0, 3, 0x40110000, 0);
            if (!handle.IsInvalid)
            {
                try
                {
                    limit.Token.ThrowIfCancellationRequested();
                    return new NamedPipeClientStream(PipeDirection.InOut, true, true, handle);
                }
                catch { handle.Dispose(); throw; }
            }
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (error is not (2 or 231)) throw new UnauthorizedAccessException();
            await Task.Delay(25, limit.Token).ConfigureAwait(false);
        }
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateFileW(string path, uint access, uint share, nint attributes,
        uint disposition, uint flags, nint template);

    internal static PipeSecurity Access(SecurityIdentifier host, SecurityIdentifier selector)
    {
        if (selector == host) throw new UnauthorizedAccessException();
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.SetOwner(host);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(host, PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(selector, Rights, AccessControlType.Allow));
        return acl;
    }

    [DllImport("kernel32")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32")] private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint timeout);
    [DllImport("kernel32")] private static extern bool ProcessIdToSessionId(int pid, out int session);
    [DllImport("kernel32")] private static extern bool GetProcessTimes(SafeProcessHandle handle, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(SafeProcessHandle handle, uint flags, StringBuilder path, ref int length);
    [DllImport("advapi32")] private static extern bool OpenProcessToken(SafeProcessHandle handle, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32")] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, nint data, int size, out int needed);
    [DllImport("kernel32")] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32")] private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);
    [DllImport("kernel32")] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32")] private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint session);
}
