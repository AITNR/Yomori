using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Yomori.Transport;

public static partial class LocalPipe
{
    // This asymmetric policy is only for Web <-> WebBridge. Host and desktop
    // continue to require identical integrity levels via Verify.
    private const int TokenUser = 1, TokenSessionId = 12, TokenElevation = 20,
        TokenIntegrityLevel = 25, TokenUIAccess = 26;
    private const string Medium = "S-1-16-8192", High = "S-1-16-12288";

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr Descriptor;
        public int InheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint mode, uint instances,
        uint outputSize, uint inputSize, uint timeout, ref SecurityAttributes attributes);

    public static NamedPipeServerStream ListenForMediumClient(string name)
    {
        if (!name.StartsWith("Yomori.WebBridge.", StringComparison.Ordinal) || name.Contains('\\') || name.Contains('\0'))
            throw new ArgumentException("web-pipe-name");
        using var user = WindowsIdentity.GetCurrent();
        var owner = user.User!.Value;
        // PipeSecurity normalizes away the mandatory-label ACE and leaves an
        // empty audit SACL (ERROR_PRIVILEGE_NOT_HELD). Preserve the raw label
        // and apply it atomically with the same-user DACL at pipe creation.
        var descriptor = new RawSecurityDescriptor($"O:{owner}D:P(D;;GA;;;NU)(A;;GA;;;{owner})S:(ML;;NW;;;ME)");
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = pin.AddrOfPinnedObject() };
            const uint duplexOverlapped = 3 | 0x40000000, rejectRemoteClients = 8;
            var handle = CreateNamedPipe(@"\\.\pipe\" + name, duplexOverlapped, rejectRemoteClients, 8, 0, 0, 0, ref attributes);
            if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try { return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle); }
            catch { handle.Dispose(); throw; }
        }
        finally { pin.Free(); }
    }

    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    private static extern bool ReadTokenDword(SafeAccessTokenHandle token, int kind, out int value, int size, out int needed);

    private static int TokenDword(SafeAccessTokenHandle token, int kind) =>
        ReadTokenDword(token, kind, out var value, sizeof(int), out int size) && size == sizeof(int)
            ? value : throw new UnauthorizedAccessException("web-token-info");

    private static SafeAccessTokenHandle QueryToken(SafeProcessHandle process) =>
        OpenProcessToken(process, 8, out var token) ? token : throw new UnauthorizedAccessException("web-token");

    private static void CheckWebToken(SafeAccessTokenHandle token, bool bridge)
    {
        using var self = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        if (self.SessionId <= 0 || TokenDword(token, TokenSessionId) != self.SessionId || TokenSid(token, TokenUser) != identity.User)
            throw new UnauthorizedAccessException("web-user-session");
        if (!AllowsWebToken(bridge, TokenSid(token, TokenIntegrityLevel).Value, TokenDword(token, TokenElevation), TokenDword(token, TokenUIAccess)))
            throw new UnauthorizedAccessException("web-integrity");
    }

    internal static bool AllowsWebToken(bool bridge, string integrity, int elevated, int uiAccess) =>
        uiAccess == 0 && ((integrity == Medium && elevated == 0) || (bridge && integrity == High && elevated == 1));

    public static void RequireOrdinaryWebToken(SafeAccessTokenHandle token) => CheckWebToken(token, bridge: false);

    public static void RequireOrdinaryWebProcess()
    {
        using var self = Process.GetCurrentProcess();
        using var token = QueryToken(self.SafeHandle);
        RequireOrdinaryWebToken(token);
    }

    public static int VerifyWebClient(NamedPipeServerStream pipe, Process web, string webImage)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != web.Id || web.HasExited)
            throw new UnauthorizedAccessException("web-pid");
        VerifyWebImage(web.SafeHandle, webImage);
        using var token = QueryToken(web.SafeHandle);
        RequireOrdinaryWebToken(token);
        if (web.HasExited) throw new UnauthorizedAccessException("web-exited");
        return web.Id;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    // Pin the process object for the entire listener lifetime. Querying a PID
    // afresh on every connection could silently follow a reused process ID.
    public sealed class WebBridgePeer : IDisposable
    {
        private readonly SafeProcessHandle _handle;
        private readonly int _pid;
        private bool IsRunning => WaitForSingleObject(_handle, 0) == 258; // WAIT_TIMEOUT

        public WebBridgePeer(int pid, string image)
        {
            if (pid <= 0) throw new UnauthorizedAccessException("bridge-pid");
            _pid = pid;
            _handle = OpenProcess(0x00101000, false, (uint)pid); // SYNCHRONIZE | QUERY_LIMITED_INFORMATION
            try
            {
                if (_handle.IsInvalid || !IsRunning) throw new UnauthorizedAccessException("bridge-handle");
                VerifyWebImage(_handle, image);
                using var token = QueryToken(_handle);
                CheckWebToken(token, bridge: true);
            }
            catch { _handle.Dispose(); throw; }
        }

        public void Verify(NamedPipeClientStream pipe)
        {
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) || pid != _pid || !IsRunning)
                throw new UnauthorizedAccessException("bridge-pid");
        }

        public async Task WaitForExitAsync(CancellationToken ct)
        {
            while (IsRunning) await Task.Delay(500, ct).ConfigureAwait(false);
        }

        public void Dispose() => _handle.Dispose();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref int size);

    private static void VerifyWebImage(SafeProcessHandle process, string expected)
    {
        int size = Math.Max(260, expected.Length + 1);
        var image = new StringBuilder(size);
        if (!QueryFullProcessImageName(process, 0, image, ref size) ||
            !string.Equals(image.ToString(), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase) ||
            File.GetAttributes(expected).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(Path.GetDirectoryName(expected)!).HasFlag(FileAttributes.ReparsePoint))
            throw new UnauthorizedAccessException("web-image");
    }
}
