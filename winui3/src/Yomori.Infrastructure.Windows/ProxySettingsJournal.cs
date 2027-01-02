using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed partial class Workspace
{
    // The same single-link check used for approved program images, including for staging files.
    internal static string ProxyFileId(FileStream file)
    {
        if (!GetFileInformationByHandle(file.SafeFileHandle, out var info) ||
            (info.Attributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException();
        var (volume, high, low) = Identity(file);
        return $"{volume:X8}{high:X8}{low:X8}";
    }
}

// Only the inverse URL edit and keyed comparisons go into this user-bound envelope. Neither a
// config copy nor a password can be replayed from it. A copied marker has a different file id.
internal sealed record ProxySettingsJournal(int Format, Guid WorkspaceId, Guid Ticket, string MarkerId,
    string PublishedId, string Before, string After, int Offset, int Length, byte[] OriginalToken,
    byte[] Key, long PriorRevision, string PriorProof, string DesiredProof)
{
    private const int MaxBytes = 65536;
    internal static string PathFor(string config) => config + ".proxy.pending";
    internal static bool Exists(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException();
            return true;
        }
        catch (FileNotFoundException) { return false; }
    }

    // Flush an unpublished sibling first. A crash before the rename can only leave an inert temp.
    internal void Publish(string path) => PublishSealed(path, id => this with { MarkerId = id });

    internal sealed record Evidence(string Id, string Digest)
    {
        internal static Evidence Capture(FileStream file)
        {
            file.Position = 0;
            var digest = Convert.ToHexString(SHA256.HashData(file));
            file.Position = 0;
            return new(Workspace.ProxyFileId(file), digest);
        }
    }

    // The sealed receipt survives both sides of the rename. Never rewrite the original.
    internal sealed record Pause(Guid WorkspaceId, Guid Isolation, string ReceiptId, Evidence Original)
    {
        internal void Publish(string path) => PublishSealed(path, id => this with { ReceiptId = id });
        internal string Archive(string path) => path + ".isolated." + Isolation.ToString("N");

        internal static Pause Read(FileStream file, Guid workspace)
        {
            var pause = ReadSealed<Pause>(file);
            if (pause.WorkspaceId != workspace || pause.Isolation == Guid.Empty ||
                pause.ReceiptId != Workspace.ProxyFileId(file) ||
                pause.Original is not { Id.Length: 24, Digest.Length: 64 }) throw new InvalidDataException();
            return pause;
        }
    }

    private static void PublishSealed<T>(string path, Func<string, T> create)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(create(Workspace.ProxyFileId(output)));
            try
            {
                var sealedBytes = Protect(data, false);
                if (sealedBytes.Length > MaxBytes) throw new InvalidDataException();
                output.Write(sealedBytes);
                output.Flush(true);
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        File.Move(temp, path, overwrite: false);
    }

    // DELETE access is requested only by the verified write path. Disposition applies to this
    // very handle; a substituted filename must never let cleanup remove another transaction.
    internal static FileStream Open(string path, bool writable)
    {
        if (!Exists(path)) throw new FileNotFoundException();
        const uint read = 0x80000000, delete = 0x10000, openExisting = 3, openReparsePoint = 0x00200000;
        var handle = CreateFileW(path, writable ? read | delete : read, FileShare.Read, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) { handle.Dispose(); throw new IOException(); }
        try
        {
            var file = new FileStream(handle, FileAccess.Read);
            _ = Workspace.ProxyFileId(file);
            return file;
        }
        catch { handle.Dispose(); throw; }
    }

    private static T ReadSealed<T>(FileStream file) where T : class
    {
        file.Position = 0;
        if (file.Length is <= 0 or > MaxBytes) throw new InvalidDataException();
        byte[] bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        var data = Protect(bytes, true);
        try { return JsonSerializer.Deserialize<T>(data) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal static ProxySettingsJournal Read(FileStream file, Guid workspace)
    {
        var j = ReadSealed<ProxySettingsJournal>(file);
        if (j.Format != 1 || j.WorkspaceId != workspace || j.Ticket == Guid.Empty ||
            j.MarkerId != Workspace.ProxyFileId(file) || j.PublishedId is not { Length: 24 } ||
            j.Before is not { Length: 64 } || j.After is not { Length: 64 } || j.Key is not { Length: 32 } ||
            j.PriorRevision < 0 || j.PriorProof is not { Length: 0 or 64 } || j.DesiredProof is not { Length: 0 or 64 } ||
            (j.PriorRevision == 0) != (j.PriorProof.Length == 0) || j.Offset < 0 || j.Length <= 0 ||
            j.OriginalToken is not { Length: <= 16384 }) throw new InvalidDataException();
        return j;
    }

    // FILE_RENAME_INFO starts with flags, an aligned RootDirectory and a DWORD byte length.
    // Keep the checked destination pinned across config replacement. An unsupported filesystem
    // must reject it without falling back to a second, unpinned Move. Archives never replace.
    internal static unsafe void Rename(FileStream source, string destination, bool replacePinnedConfig = false)
    {
        var name = Path.GetFullPath(destination);
        var length = checked(name.Length * sizeof(char));
        int offset = 2 * IntPtr.Size;
        var buffer = new byte[checked(offset + sizeof(uint) + length + sizeof(char))];
        fixed (byte* info = buffer)
        {
            const uint replace = 1, posix = 2;
            *(uint*)info = replacePinnedConfig ? replace | posix : 0;
            *(uint*)(info + offset) = (uint)length;
            name.AsSpan().CopyTo(new Span<char>(info + offset + sizeof(uint), name.Length));
            const int renameInfo = 3, renameInfoEx = 22;
            if (!SetFileInformationByHandle(source.SafeFileHandle, replacePinnedConfig ? renameInfoEx : renameInfo,
                    (IntPtr)info, (uint)buffer.Length))
                throw new IOException("File rename failed.", Marshal.GetHRForLastWin32Error());
        }
    }

    internal static void Complete(FileStream marker)
    {
        byte delete = 1;
        if (!SetFileInformationByHandle(marker.SafeFileHandle, 4, ref delete, 1)) throw new IOException();
    }

    // DPAPI CurrentUser, UI forbidden. No additional package dependency in the Windows host.
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { internal int Size; internal IntPtr Data; }
    private static unsafe byte[] Protect(byte[] bytes, bool decrypt)
    {
        fixed (byte* data = bytes)
        {
            Blob input = new() { Size = bytes.Length, Data = (IntPtr)data };
            Blob output;
            bool ok = decrypt ? CryptUnprotectData(ref input, 0, 0, 0, 0, 1, out output)
                              : CryptProtectData(ref input, 0, 0, 0, 0, 1, out output);
            if (!ok) throw new CryptographicException();
            try { return new ReadOnlySpan<byte>((void*)output.Data, output.Size).ToArray(); }
            finally
            {
                CryptographicOperations.ZeroMemory(new Span<byte>((void*)output.Data, output.Size));
                LocalFree(output.Data);
            }
        }
    }

    [DllImport("crypt32.dll")]
    private static extern bool CryptProtectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved,
        IntPtr prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll")]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved,
        IntPtr prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte delete, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, IntPtr info, uint size);
}
