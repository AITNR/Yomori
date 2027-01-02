using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Yomori.Host;

internal static class MigrationStorage
{
    internal static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;
    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal static string Fingerprint<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    internal static bool Exists(string path, bool directory = false)
    {
        FileAttributes flags;
        try { flags = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if ((flags & FileAttributes.ReparsePoint) != 0 || flags.HasFlag(FileAttributes.Directory) != directory)
            throw new UnauthorizedAccessException();
        return true;
    }

    internal static string Root(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new UnauthorizedAccessException();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var stack = new Stack<DirectoryInfo>();
        for (DirectoryInfo? p = new(root); p != null; p = p.Parent) stack.Push(p);
        foreach (var dir in stack)
            if (!Exists(dir.FullName, true)) throw new DirectoryNotFoundException();
        return root;
    }

    internal static void Owned(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var root = Root(path);
        if (!string.Equals(new DriveInfo(Path.GetPathRoot(root)!).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw new MigrationConflict("此卷无法核实数据归属。请保留原件，把旧程序整套复制到当前账户独享的本机 NTFS 目录，并从该副本重新打开。");
        var sid = new DirectoryInfo(root).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (sid == null || !(identity.User == sid || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
            sid.IsWellKnown(WellKnownSidType.LocalSystemSid))) throw new UnauthorizedAccessException();
    }

    internal static void Ensure(string path)
    {
        if (!Exists(path, true))
        {
            Root(Path.GetDirectoryName(path)!);
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new UnauthorizedAccessException();
            var security = new DirectorySecurity();
            security.SetOwner(user);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            security.CreateDirectory(path);
        }
        Owned(path);
    }

    internal static IEnumerable<string> Files(string directory)
    {
        if (!Exists(directory, true)) yield break;
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos().OrderBy(f => f.Name, Same))
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new UnauthorizedAccessException();
            if (entry is DirectoryInfo)
            {
                foreach (var file in Files(entry.FullName)) yield return file;
            }
            else if (entry.Name.ToLowerInvariant() is not (".host.lock" or "config.json.write.lock" or "queue-retirement.lock" or
                "daily_orchestration.json.lock" or "daily_orchestration.v2.json.lock")) yield return entry.FullName;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoData
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoData info);

    internal static FileStream Open(string path, FileShare share = FileShare.Read, bool create = false)
    {
        Root(Path.GetDirectoryName(path)!);
        Exists(path);
        var stream = new FileStream(path, create ? FileMode.OpenOrCreate : FileMode.Open,
            create ? FileAccess.ReadWrite : FileAccess.Read, share);
        if (GetFileInformationByHandle(stream.SafeFileHandle, out var info) && info.Links == 1) return stream;
        stream.Dispose();
        throw new UnauthorizedAccessException();
    }

    internal static string Stamp(string path)
    {
        using var input = Open(path);
        if (!GetFileInformationByHandle(input.SafeFileHandle, out var info)) throw new IOException();
        return $"{info.Volume:X8}{info.IndexHigh:X8}{info.IndexLow:X8}:{Convert.ToHexString(SHA256.HashData(input))}";
    }

    internal static void Write(string path, byte[] bytes, bool replace = true)
    {
        Root(Path.GetDirectoryName(path)!);
        Exists(path);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            output.Write(bytes);
            output.Flush(flushToDisk: true);
        }
        try { File.Move(temp, path, replace); }
        catch { File.Delete(temp); throw; }
    }

    // DPAPI CurrentUser, no UI or roaming key export. File names, hashes, source paths and
    // recovery records also stay in the protected envelope. Clear native plaintext on release.
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptProtectData(ref Blob data, IntPtr description, IntPtr entropy, IntPtr reserved,
        IntPtr prompt, uint flags, out Blob result);
    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref Blob data, IntPtr description, IntPtr entropy, IntPtr reserved,
        IntPtr prompt, uint flags, out Blob result);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static byte[] Protect(byte[] bytes, bool decrypt = false)
    {
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            Blob input = new() { Size = bytes.Length, Data = pinned.AddrOfPinnedObject() };
            Blob output;
            bool ok = decrypt
                ? CryptUnprotectData(ref input, 0, 0, 0, 0, 1, out output)
                : CryptProtectData(ref input, 0, 0, 0, 0, 1, out output);
            if (!ok) throw new CryptographicException();
            try
            {
                byte[] result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, result.Length);
                if (decrypt) Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
        finally { pinned.Free(); }
    }

    internal static void Seal<T>(string path, T value, bool replace = true)
    {
        var protectedBytes = Protect(JsonSerializer.SerializeToUtf8Bytes(value));
        if (protectedBytes.Length > 16777216) throw new MigrationConflict("备份索引过大，请先单独归档旧日志。尚未切换数据。");
        Write(path, protectedBytes, replace);
    }

    internal static T? Read<T>(string path) where T : class
    {
        if (!Exists(path)) return null;
        using var input = Open(path);
        if (input.Length is <= 0 or > 16777216) throw new InvalidDataException();
        byte[] bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        return JsonSerializer.Deserialize<T>(Protect(bytes, true)) ?? throw new InvalidDataException();
    }

    private sealed record Copy(string Name, string File, long Length, string Digest);
    internal static void Archive(string root, IEnumerable<string> files, string destination)
    {
        Ensure(destination);
        var manifest = new List<Copy>();
        foreach (string path in files.Distinct(Same).Order(Same))
        {
            using var input = Open(path);
            string file = Guid.NewGuid().ToString("N") + ".bin";
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var output = new FileStream(Path.Combine(destination, file), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(output))
            {
                while (input.Position < input.Length)
                {
                    byte[] chunk = new byte[Math.Min(1024 * 1024, input.Length - input.Position)];
                    input.ReadExactly(chunk);
                    hash.AppendData(chunk);
                    byte[] encrypted = Protect(chunk);
                    CryptographicOperations.ZeroMemory(chunk);
                    writer.Write(encrypted.Length);
                    writer.Write(encrypted);
                }
                output.Flush(true);
            }
            manifest.Add(new(Path.GetRelativePath(root, path), file, input.Length, Convert.ToHexString(hash.GetHashAndReset())));
        }
        string index = Path.Combine(destination, "index.bin");
        Seal(index, manifest, false);
        var saved = Read<Copy[]>(index) ?? throw new InvalidDataException();
        if (!manifest.SequenceEqual(saved)) throw new InvalidDataException();
        VerifyArchive(destination, saved);
    }

    internal static void VerifyArchive(string destination)
    {
        Owned(destination);
        VerifyArchive(destination, Read<Copy[]>(Path.Combine(destination, "index.bin")) ?? throw new InvalidDataException());
    }

    private static void VerifyArchive(string destination, Copy[] saved)
    {
        foreach (var item in saved)
        {
            if (item.File.Length != 36 || !Guid.TryParseExact(item.File[..32], "N", out _) || item.File[32..] != ".bin")
                throw new InvalidDataException();
            using var input = Open(Path.Combine(destination, item.File));
            using var reader = new BinaryReader(input);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long length = 0;
            while (input.Position < input.Length)
            {
                int size = reader.ReadInt32();
                if (size is <= 0 or > 2097152) throw new InvalidDataException();
                var plain = Protect(reader.ReadBytes(size), true);
                hash.AppendData(plain);
                length += plain.Length;
                CryptographicOperations.ZeroMemory(plain);
            }
            if (length != item.Length || Convert.ToHexString(hash.GetHashAndReset()) != item.Digest) throw new InvalidDataException();
        }
    }
}

internal sealed class MigrationLease : IDisposable
{
    private readonly Stack<IDisposable> _items = new();
    internal void Add(IDisposable item) => _items.Push(item);
    public void Dispose() { while (_items.TryPop(out var item)) item.Dispose(); }
}
