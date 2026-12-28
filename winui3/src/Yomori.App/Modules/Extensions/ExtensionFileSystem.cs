using System.Buffers.Binary;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Yomori.Modules.Extensions;

internal sealed class ExtensionFileSystemRoot : IDisposable
{
    private const uint FileListDirectory = 0x0001;
    private const uint FileReadAttributes = 0x0080;
    private const uint Synchronize = 0x00100000;
    private const uint DirectoryValidationAccess = FileReadAttributes | Synchronize;
    private const uint DirectoryEnumerationAccess = FileListDirectory | DirectoryValidationAccess;
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const int ErrorNoMoreFiles = 18;
    private const int DirectoryEntryBufferSize = 64 * 1024;
    private const int DirectoryEntryFixedSize = 68;

    private readonly List<SafeFileHandle> _handles;
    private readonly SafeFileHandle _volumeRootHandle;
    private readonly SafeFileHandle _extensionRootHandle;
    private readonly CancellationToken _scanToken;
    private readonly ExtensionTraceSink? _trace;
    private bool _disposed;

    private string HandlePath { get; }
    private string FullPath { get; }

    private ExtensionFileSystemRoot(List<SafeFileHandle> handles, SafeFileHandle volumeRootHandle,
        SafeFileHandle extensionRootHandle, ValidatedPath path, CancellationToken scanToken, ExtensionTraceSink? trace)
    {
        _scanToken = scanToken;
        _trace = trace;
        _handles = handles;
        _volumeRootHandle = volumeRootHandle;
        _extensionRootHandle = extensionRootHandle;
        HandlePath = path.HandlePath;
        FullPath = path.FullPath;
    }

    internal static ExtensionFileSystemRoot Open(string root, CancellationToken scanToken = default, ExtensionTraceSink? trace = null)
    {
        scanToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("扩展包句柄校验仅支持 Windows 本地目录。");

        var fullPath = ValidateRootPath(root);
        var drive = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(drive))
            throw new InvalidDataException("扩展根目录必须是本地盘符下的绝对路径。");

        var handles = new List<SafeFileHandle>();
        try
        {
            var segments = fullPath[drive.Length..].Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            var volumeRootHandle = OpenHandle(drive,
                segments.Length == 0 ? DirectoryEnumerationAccess : DirectoryValidationAccess,
                FileShareRead | FileShareWrite);
            handles.Add(volumeRootHandle);
            var validated = Validate(volumeRootHandle, directory: true, parentFullPath: null, rootFullPath: null);
            var extensionRootHandle = volumeRootHandle;
            for (var index = 0; index < segments.Length; index++)
            {
                scanToken.ThrowIfCancellationRequested();
                var isExtensionRoot = index == segments.Length - 1;
                var childHandle = OpenHandle(CombineHandlePath(validated.HandlePath, segments[index]),
                    isExtensionRoot ? DirectoryEnumerationAccess : DirectoryValidationAccess,
                    FileShareRead | FileShareWrite);
                handles.Add(childHandle);
                validated = Validate(childHandle, directory: true, validated.FullPath, rootFullPath: null,
                    volumeRootHandle: volumeRootHandle);
                if (isExtensionRoot) extensionRootHandle = childHandle;
            }
            return new(handles, volumeRootHandle, extensionRootHandle, validated, scanToken, trace);
        }
        catch
        {
            for (var index = handles.Count - 1; index >= 0; index--) handles[index].Dispose();
            if (trace is not null)
                trace.Report(ExtensionTraceStage.OpenRoot);
            throw;
        }
    }

    internal ImmutableArray<string> EnumerateDirectories()
    {
        ThrowIfDisposed();
        var names = new List<string>();
        var buffer = new byte[DirectoryEntryBufferSize];
        var informationClass = FileInformationClass.FileFullDirectoryRestartInfo;
        while (true)
        {
            _scanToken.ThrowIfCancellationRequested();
            if (!GetFileInformationByHandleEx(_extensionRootHandle, informationClass, buffer, (uint)buffer.Length))
            {
                var error = Marshal.GetLastWin32Error();
                if (error == ErrorNoMoreFiles) break;
                throw new IOException("无法列出扩展根目录。", new Win32Exception(error));
            }
            informationClass = FileInformationClass.FileFullDirectoryInfo;
            ReadDirectoryNames(buffer, names);
        }
        names.Sort(StringComparer.Ordinal);
        return [.. names];
    }

    internal DirectoryHandle OpenDirectory(string folder)
    {
        ThrowIfDisposed();
        if (!ExtensionPaths.IsSegment(folder))
            throw new InvalidDataException("扩展包目录名无效。");
        var handle = OpenHandle(CombineHandlePath(HandlePath, folder),
            DirectoryValidationAccess, FileShareRead | FileShareWrite);
        try
        {
            var validated = ValidateWithinRoot(handle, directory: true, FullPath);
            return new(this, handle, validated.HandlePath, validated.FullPath);
        }
        catch
        {
            handle.Dispose();
            if (_trace is not null)
                _trace.Report(ExtensionTraceStage.OpenDirectory);
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (var index = _handles.Count - 1; index >= 0; index--) _handles[index].Dispose();
        _handles.Clear();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ExtensionFileSystemRoot));
        _scanToken.ThrowIfCancellationRequested();
    }

    private ValidatedPath ValidateWithinRoot(SafeFileHandle handle, bool directory, string? parentFullPath)
    {
        ThrowIfDisposed();
        var rootFullPath = GetFinalPath(_extensionRootHandle).FullPath;
        return Validate(handle, directory, parentFullPath, rootFullPath, _volumeRootHandle);
    }

    internal sealed class DirectoryHandle : IDisposable
    {
        private readonly ExtensionFileSystemRoot _owner;
        private readonly SafeFileHandle _handle;
        private readonly string _handlePath;
        private readonly string _fullPath;
        private bool _disposed;

        internal DirectoryHandle(ExtensionFileSystemRoot owner, SafeFileHandle handle, string handlePath, string fullPath)
        {
            _owner = owner;
            _handle = handle;
            _handlePath = handlePath;
            _fullPath = fullPath;
        }

        internal byte[] ReadFile(string relative, int limit)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(DirectoryHandle));
            _owner.ThrowIfDisposed();
            var segments = relative.Split('/');
            if (segments.Length == 0 || segments.Any(segment => !ExtensionPaths.IsSegment(segment)))
                throw new InvalidDataException("扩展文件路径无效。");

            var opened = new List<SafeFileHandle>();
            try
            {
                var handlePath = _handlePath;
                var fullPath = _fullPath;
                for (var index = 0; index < segments.Length - 1; index++)
                {
                    _owner.ThrowIfDisposed();
                    var directoryHandle = OpenHandle(CombineHandlePath(handlePath, segments[index]),
                        DirectoryValidationAccess, FileShareRead | FileShareWrite);
                    opened.Add(directoryHandle);
                    var validated = _owner.ValidateWithinRoot(directoryHandle, directory: true, fullPath);
                    handlePath = validated.HandlePath;
                    fullPath = validated.FullPath;
                }

                _owner.ThrowIfDisposed();
                using var file = OpenHandle(CombineHandlePath(handlePath, segments[^1]),
                    GenericRead, FileShareRead);
                _owner.ValidateWithinRoot(file, directory: false, fullPath);
                using var stream = new FileStream(file, FileAccess.Read, bufferSize: 4096, isAsync: false);
                var length = stream.Length;
                if (length <= 0 || length > limit)
                    throw new InvalidDataException("扩展文件为空、过大或资源合计超过限制。");
                var bytes = new byte[(int)length];
                _owner.ThrowIfDisposed();
                stream.ReadExactly(bytes);
                _owner.ThrowIfDisposed();
                if (stream.Length != length)
                    throw new IOException("扩展文件在读取期间发生变化。");
                return bytes;
            }
            finally
            {
                for (var index = opened.Count - 1; index >= 0; index--) opened[index].Dispose();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _handle.Dispose();
        }
    }

    private static void ReadDirectoryNames(byte[] buffer, List<string> names)
    {
        var offset = 0;
        while (true)
        {
            if (offset > buffer.Length - DirectoryEntryFixedSize)
                throw new InvalidDataException("无法解析扩展根目录条目。");
            var next = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset, 4));
            var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset + 56, 4));
            var nameLength = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset + 60, 4));
            if ((nameLength & 1) != 0 || nameLength > int.MaxValue - DirectoryEntryFixedSize ||
                (long)offset + DirectoryEntryFixedSize + nameLength > buffer.Length)
                throw new InvalidDataException("无法解析扩展根目录条目。");
            var name = Encoding.Unicode.GetString(buffer, offset + DirectoryEntryFixedSize, (int)nameLength);
            if (name.Contains('\0')) throw new InvalidDataException("无法解析扩展根目录条目。");
            if (name is not "." and not ".." && attributes.HasFlag(FileAttributes.Directory))
            {
                if (names.Count >= ExtensionContract.MaxCandidateDirectories)
                    throw new InvalidDataException($"扩展根目录最多允许 {ExtensionContract.MaxCandidateDirectories} 个候选目录。");
                names.Add(name);
            }
            if (next == 0) break;
            if (next < DirectoryEntryFixedSize || (long)offset + next > buffer.Length)
                throw new InvalidDataException("无法解析扩展根目录条目。");
            offset += (int)next;
        }
    }

    private static string ValidateRootPath(string root)
    {
        if (!Path.IsPathFullyQualified(root) || root.Length < 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' ||
            (root[2] != Path.DirectorySeparatorChar && root[2] != Path.AltDirectorySeparatorChar) ||
            root.IndexOf(':', 2) >= 0)
            throw new InvalidDataException("扩展根目录必须是本地盘符下的绝对路径。");

        var fullPath = Path.GetFullPath(root);
        if (fullPath.Length < 3 || !char.IsAsciiLetter(fullPath[0]) || fullPath[1] != ':' ||
            fullPath[2] != Path.DirectorySeparatorChar || fullPath.IndexOf(':', 2) >= 0)
            throw new InvalidDataException("扩展根目录必须是本地盘符下的绝对路径。");
        return Path.TrimEndingDirectorySeparator(fullPath);
    }

    private static ValidatedPath Validate(SafeFileHandle handle, bool directory, string? parentFullPath,
        string? rootFullPath, SafeFileHandle? volumeRootHandle = null)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException("无法确认扩展路径的句柄属性。", new Win32Exception(Marshal.GetLastWin32Error()));
        var attributes = (FileAttributes)info.FileAttributes;
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("扩展路径不允许重解析点。");
        if (attributes.HasFlag(FileAttributes.Directory) != directory)
            throw new InvalidDataException("扩展路径类型不符。");
        if (volumeRootHandle is not null)
        {
            if (!GetFileInformationByHandle(volumeRootHandle, out var volumeInfo))
                throw new IOException("无法确认扩展卷根句柄属性。", new Win32Exception(Marshal.GetLastWin32Error()));
            if (info.VolumeSerialNumber != volumeInfo.VolumeSerialNumber)
                throw new InvalidDataException("扩展路径解析到其他卷。");
        }

        var final = GetFinalPath(handle);
        if (parentFullPath is not null && !IsWithinOrEqual(final.FullPath, parentFullPath))
            throw new InvalidDataException("扩展路径解析到已校验目录之外。");
        if (rootFullPath is not null && !IsWithinOrEqual(final.FullPath, rootFullPath))
            throw new InvalidDataException("扩展路径解析到已校验根目录之外。");
        return final;
    }

    private static ValidatedPath GetFinalPath(SafeFileHandle handle)
    {
        for (var capacity = 512; capacity <= 65536; capacity *= 2)
        {
            var buffer = new StringBuilder(capacity);
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)capacity, 0);
            if (length == 0)
                throw new IOException("无法确认扩展路径的最终位置。", new Win32Exception(Marshal.GetLastWin32Error()));
            if (length < capacity)
            {
                var handlePath = buffer.ToString();
                var fullPath = NormalizeFinalPath(handlePath);
                return new(handlePath, fullPath);
            }
        }
        throw new IOException("扩展路径过长，无法确认最终位置。");
    }

    private static string NormalizeFinalPath(string handlePath)
    {
        if (handlePath.Length < 7 || !handlePath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            !char.IsAsciiLetter(handlePath[4]) || handlePath[5] != ':' || handlePath[6] != Path.DirectorySeparatorChar ||
            handlePath.IndexOf(':', 6) >= 0)
            throw new InvalidDataException("扩展路径无法解析到本地盘符。");

        var fullPath = handlePath[4..];
        if (!Path.IsPathFullyQualified(fullPath) || !char.IsAsciiLetter(fullPath[0]) || fullPath[1] != ':')
            throw new InvalidDataException("扩展路径无法解析到本地盘符。");
        return Path.TrimEndingDirectorySeparator(fullPath);
    }

    private static bool IsWithinOrEqual(string candidate, string parent)
    {
        var candidateTrimmed = Path.TrimEndingDirectorySeparator(candidate);
        var parentTrimmed = Path.TrimEndingDirectorySeparator(parent);
        if (string.Equals(candidateTrimmed, parentTrimmed, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = parentTrimmed.EndsWith(Path.DirectorySeparatorChar)
            ? parentTrimmed
            : parentTrimmed + Path.DirectorySeparatorChar;
        return candidateTrimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string CombineHandlePath(string parent, string segment) =>
        parent.EndsWith(Path.DirectorySeparatorChar)
            ? parent + segment
            : parent + Path.DirectorySeparatorChar + segment;

    private static SafeFileHandle OpenHandle(string path, uint desiredAccess, uint shareMode)
    {
        var handle = CreateFileW(path, desiredAccess, shareMode, IntPtr.Zero, OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle == new IntPtr(-1))
        {
            var error = Marshal.GetLastWin32Error();
            throw error switch
            {
                2 => new FileNotFoundException("扩展文件不存在。", path, new Win32Exception(error)),
                3 => new DirectoryNotFoundException("扩展目录不存在。", new Win32Exception(error)),
                5 => new UnauthorizedAccessException("没有权限读取扩展目录、清单或资源。"),
                _ => new IOException("无法打开扩展路径：" + new Win32Exception(error).Message, error),
            };
        }
        return new SafeFileHandle(handle, ownsHandle: true);
    }

    private readonly record struct ValidatedPath(string HandlePath, string FullPath);

    private enum FileInformationClass
    {
        FileFullDirectoryInfo = 14,
        FileFullDirectoryRestartInfo = 15,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle hFile,
        FileInformationClass fileInformationClass, [Out] byte[] lpFileInformation, uint dwBufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, StringBuilder lpszFilePath,
        uint cchFilePath, uint dwFlags);
}
