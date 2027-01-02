using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using Yomori.Contracts;

namespace Yomori.Transport;

public static partial class LocalPipe
{
    // Include prerelease version and source revision. AssemblyVersion alone collapses dev builds.
    public static string Build { get; } = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? throw new InvalidDataException("无法核对配套程序的构建版本。");
    private static readonly JsonSerializerOptions Json = new()
    {
        MaxDepth = 16, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    public static string Name(Guid workspace, string serverDirectory)
    {
        if (workspace == Guid.Empty) throw new ArgumentException("工作区标识不能为空。");
        using var self = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(serverDirectory)).ToUpperInvariant();
        var key = $"{identity.User!.Value}|{self.SessionId}|{path}|{workspace:N}";
        return "Yomori.Host." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr data, int size, out int needed);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);

    private static SecurityIdentifier TokenSid(SafeAccessTokenHandle token, int kind)
    {
        GetTokenInformation(token, kind, IntPtr.Zero, 0, out int size);
        if (size is <= 0 or > 4096) throw new UnauthorizedAccessException("peer-token-size");
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(token, kind, buffer, size, out _)) throw new UnauthorizedAccessException("peer-token-info");
            return new SecurityIdentifier(Marshal.ReadIntPtr(buffer));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public static NamedPipeServerStream Listen(string name)
    {
        // Deny network logons at open time. A local connection has no remote computer
        // name to resolve. Keep the owner explicit even for an elevated token.
        using var user = WindowsIdentity.GetCurrent();
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.SetOwner(user.User!);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(user.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 8, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, acl);
    }

    public static int Verify(PipeStream pipe, params string[] images)
    {
        uint pid;
        bool server = pipe is NamedPipeServerStream;
        bool found = server ? GetNamedPipeClientProcessId(pipe.SafePipeHandle, out pid)
                            : GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid);
        if (!found || pid == 0) throw new UnauthorizedAccessException("peer-pid");
        using var handle = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (handle.IsInvalid) throw new UnauthorizedAccessException("peer-handle");
        using var peer = Process.GetProcessById(checked((int)pid));
        using var self = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        var image = peer.MainModule?.FileName;
        if (peer.HasExited || peer.SessionId != self.SessionId) throw new UnauthorizedAccessException("peer-session");
        if (image == null || !images.Any(p => string.Equals(Path.GetFullPath(p), image, StringComparison.OrdinalIgnoreCase)) ||
            File.GetAttributes(image).HasFlag(FileAttributes.ReparsePoint)) throw new UnauthorizedAccessException("peer-image");
        if (!OpenProcessToken(handle, 8, out var token)) throw new UnauthorizedAccessException("peer-open-token");
        using (token)
            if (TokenSid(token, 1) != identity.User || TokenSid(token, 25) != TokenSid(identity.AccessToken, 25) || peer.HasExited)
                throw new UnauthorizedAccessException("peer-token");
        return peer.Id;
    }

    public static async Task WriteAsync<T>(Stream stream, T message, CancellationToken ct)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        if (payload.Length > Protocol.MaxBytes) throw new InvalidDataException("控制消息超过 1 MiB。");
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, payload.Length);
        await stream.WriteAsync(prefix, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
    }

    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken ct) where T : class
    {
        var prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, ct).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length is <= 0 or > Protocol.MaxBytes) throw new InvalidDataException("无效的控制消息长度。");
        byte[] payload = new byte[length];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(payload, Json) ?? throw new InvalidDataException("消息为空。");
    }
}
