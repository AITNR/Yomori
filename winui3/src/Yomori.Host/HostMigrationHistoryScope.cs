using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static Yomori.Host.MigrationStorage;

namespace Yomori.Host;

// Pin ancestors before examining the next component. Directory handles deny rename/delete,
// and the leaf is held without write/delete sharing through Stamp, Archive and Capture.
internal sealed class HistoryReadScope(MigrationLease leases)
{
    private readonly HashSet<string> _directories = new(Same);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        uint disposition, uint flags, nint template);

    private static bool Hold(string path, bool directory, MigrationLease leases)
    {
        const uint openExisting = 3, openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        const uint genericRead = 0x80000000;
        var handle = CreateFileW(path, genericRead, FileShare.Read, 0, openExisting,
            openReparsePoint | (directory ? backupSemantics : 0), 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error is 2 or 3) return false;
            throw new MigrationConflict("无法锁定旧统计目录或文件，请核对访问权限和占用情况。");
        }
        leases.Add(handle);
        // Exists rejects reparse points, including the final component. Open also rejects hard links.
        if (!Exists(path, directory)) throw new UnauthorizedAccessException();
        return true;
    }

    internal bool DirectoryExists(string path)
    {
        if (_directories.Contains(path)) return true;
        string? parent = Path.GetDirectoryName(path);
        if (parent == null)
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
                new DriveInfo(path).DriveType != DriveType.Fixed) throw new UnauthorizedAccessException();
            return true;
        }
        if (!DirectoryExists(parent) || !Hold(path, true, leases)) return false;
        _directories.Add(path);
        return true;
    }

    internal bool FileExists(string path)
    {
        if (!_directories.Contains(Path.GetDirectoryName(path)!)) throw new UnauthorizedAccessException();
        return Hold(path, false, leases);
    }
}
