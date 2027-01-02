using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Host;

internal sealed partial class HostState
{
    // Accessed under _gate. Null reserves the slot while the request is outside the gate.
    // After a timeout, a blocked filesystem call still owns the slot until its worker exits.
    private Task? _logUsageWorker = Task.CompletedTask;

    private async Task<Reply> ReadSettingsLogUsageAsync(Request request, int peer, long started, string paired,
        CancellationToken wait)
    {
        var id = request.Id;
        wait.ThrowIfCancellationRequested();
        if (_logUsageWorker is not { IsCompleted: true })
            return Failure(id, "busy", "settings", "正在统计原始日志。", "请稍后再试。");

        var basis = Position;
        var batch = _active;
        var root = _workspace.Root;
        var began = _clock.GetTimestamp();
        var budget = TimeSpan.FromSeconds(2);
        Reply TimedOut() => Failure(id, "log-usage-timeout", "settings", "原始日志统计超时。", "请稍后再试。");
        using var deadline = new CancellationTokenSource(budget, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(wait, deadline.Token);
        var token = linked.Token;
        try
        {
            // Check the on-disk version now. Only pin the config when publishing a complete result.
            _config.CheckCurrent();
            token.ThrowIfCancellationRequested();
            if (_clock.GetElapsedTime(began) >= budget) return TimedOut();
            Task<LogUsageResult>? worker = null;
            LogUsageResult result;
            _logUsageWorker = null;
            _gate.Release();
            try
            {
                worker = Task.Run(() => LogUsageScan.Read(root, token), token);
                result = await worker.WaitAsync(token);
            }
            finally
            {
                await _gate.WaitAsync(CancellationToken.None);
                _logUsageWorker = worker ?? Task.CompletedTask;
            }

            token.ThrowIfCancellationRequested();
            if (_clock.GetElapsedTime(began) >= budget) return TimedOut();
            if (result.OverLimit)
                return Failure(id, "log-usage-limit", "settings", "原始日志超出统计上限。", "请检查日志目录的条目数和大小。");
            if (result.Summary == null)
                return Failure(id, "log-usage-unavailable", "settings", "无法完整核实原始日志。", "请检查日志目录或稍后重试。");

            using var current = Process.GetProcessById(peer);
            if (request.Epoch != Epoch || basis != Position || batch != _active ||
                request.Command.Version != _config.Version || request.Command.Revision != _calendar.Revision ||
                ShuttingDown || _maintenance || _blocked || _repairOperation.HasValue || _inputOperation.HasValue ||
                current.StartTime.ToFileTimeUtc() != started ||
                !string.Equals(current.MainModule?.FileName, paired, StringComparison.OrdinalIgnoreCase) || current.HasExited)
                return Failure(id, "stale", "settings", "统计期间后台或界面状态已改变。", "请刷新后重试。");
            _config.CheckCurrent();
            using var pin = _config.PinCurrent();
            token.ThrowIfCancellationRequested();
            if (current.HasExited) return Failure(id, "stale", "settings", "原界面已退出。", "请重新打开设置页。");
            // Timer callbacks can run late when the thread pool is saturated.
            if (_clock.GetElapsedTime(began) >= budget) return TimedOut();
            return new(id, Position, ObjectId: result.Summary);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !wait.IsCancellationRequested)
        {
            return TimedOut();
        }
    }

    private readonly record struct LogUsageResult(string? Summary, bool OverLimit = false);

    private sealed class LogUsageScan(CancellationToken token)
    {
        // Bound even ignored names and empty channels. Neither pass sorts or reads file contents.
        private const int MaxEntries = 8192;
        private const FileAttributes Unsafe = FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline;
        private readonly Dictionary<string, Stamp> _entries = new(StringComparer.Ordinal);
        private int _visited, _count;
        private long _bytes;

        internal static LogUsageResult Read(string root, CancellationToken token)
        {
            try { return new LogUsageScan(token).Measure(root); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (InvalidDataException) { return new(null, OverLimit: true); }
            catch (Exception) { return default; } // No paths, partial totals or unobserved worker faults.
        }

        private LogUsageResult Measure(string root)
        {
            token.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(root) || Path.GetPathRoot(root) is not { Length: 3 } drive ||
                !char.IsAsciiLetter(drive[0]) || new DriveInfo(drive).DriveType != DriveType.Fixed)
                throw new UnauthorizedAccessException();

            // Open from the drive down. Deny replacement of any parent before looking up a child.
            var parents = new Stack<DirectoryInfo>();
            for (DirectoryInfo? dir = new(root); dir != null; dir = dir.Parent)
            {
                if (parents.Count >= 32) throw new InvalidDataException();
                parents.Push(dir);
            }
            var pins = new Stack<SafeFileHandle>();
            try
            {
                foreach (var dir in parents)
                {
                    var pin = Open(dir.FullName, directory: true);
                    pins.Push(pin);
                    Inspect(pin, directory: true);
                }
                var logs = new DirectoryInfo(Path.Combine(root, "logs"));
                Capture(logs, verify: false);
                Capture(logs, verify: true);
                token.ThrowIfCancellationRequested();
                if (_entries.Count != 0) throw new IOException();
                return new($"原始日志共 {_count} 份，占用 {_bytes / 1048576.0:F2} MB。");
            }
            finally
            {
                foreach (var pin in pins) pin.Dispose();
            }
        }

        private void Capture(DirectoryInfo logs, bool verify)
        {
            _visited = 0;
            // Only an absent logs leaf under a verified workspace is an empty archive.
            using var root = Open(logs.FullName, directory: true, allowMissing: true);
            if (root.IsInvalid) return;
            var before = Inspect(root, directory: true);
            Match("", before, verify);
            foreach (var entry in Children(logs))
            {
                if (entry is not DirectoryInfo channel) continue;
                var name = channel.Name;
                if (name != "local" && !(name.StartsWith("agent-", StringComparison.Ordinal) &&
                    int.TryParse(name.AsSpan(6), out _))) continue;
                if (name.EndsWith(' ')) throw new UnauthorizedAccessException();
                using var folder = Open(channel.FullName, directory: true);
                var stamp = Inspect(folder, directory: true);
                Match(name, stamp, verify);
                foreach (var item in Children(channel))
                {
                    if (item is not FileInfo file || !RawLogArchive.IsManagedName(file.Name)) continue;
                    using var handle = Open(file.FullName, directory: false);
                    var info = Inspect(handle, directory: false);
                    Match(name + "/" + file.Name, info, verify);
                    if (verify) continue;
                    if (++_count > RawLogArchive.MaxRootArchives || info.Size > RawLogArchive.MaxArchiveBytes ||
                        info.Size > RawLogArchive.MaxRootBytes - _bytes) throw new InvalidDataException();
                    _bytes += info.Size;
                }
                if (Inspect(folder, directory: true) != stamp) throw new IOException();
            }
            if (Inspect(root, directory: true) != before) throw new IOException();
        }

        // A second bounded pass must see exactly the same identities, sizes and write times.
        private void Match(string name, Stamp stamp, bool verify)
        {
            if (!verify) _entries.Add(name, stamp);
            else if (!_entries.Remove(name, out var prior) || prior != stamp) throw new IOException();
        }

        private IEnumerable<FileSystemInfo> Children(DirectoryInfo folder)
        {
            token.ThrowIfCancellationRequested();
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            using var entries = folder.EnumerateFileSystemInfos("*", options).GetEnumerator();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!entries.MoveNext()) yield break;
                if (++_visited > MaxEntries) throw new InvalidDataException();
                var item = entries.Current;
                if ((item.Attributes & Unsafe) != 0) throw new UnauthorizedAccessException();
                yield return item;
            }
        }

        private SafeFileHandle Open(string path, bool directory, bool allowMissing = false)
        {
            token.ThrowIfCancellationRequested();
            // An attributes-only open does not participate in Windows sharing checks. Request
            // FILE_LIST_DIRECTORY on parents so their share mode actually protects child lookup.
            const uint ListDirectory = 1, ReadAttributes = 0x80, OpenExisting = 3;
            const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
            var access = directory ? ListDirectory | ReadAttributes : ReadAttributes;
            var share = directory ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete;
            var handle = CreateFileW(path, access, share, 0, OpenExisting, OpenReparsePoint | BackupSemantics, 0);
            if (!handle.IsInvalid) return handle;
            const int FileNotFound = 2;
            if (allowMissing && Marshal.GetLastWin32Error() == FileNotFound) return handle;
            handle.Dispose();
            throw new IOException();
        }

        private readonly record struct Stamp(uint Volume, ulong Id, ulong Created, ulong Written, long Size);

        private static Stamp Inspect(SafeFileHandle handle, bool directory)
        {
            if (!GetFileInformationByHandle(handle, out var data) || (data.Attributes & Unsafe) != 0 ||
                data.Attributes.HasFlag(FileAttributes.Directory) != directory || (!directory && data.Links != 1))
                throw new UnauthorizedAccessException();
            static ulong Join(uint high, uint low) => ((ulong)high << 32) | low;
            return new(data.Volume, Join(data.IndexHigh, data.IndexLow), Join(data.CreatedHigh, data.CreatedLow),
                Join(data.WriteHigh, data.WriteLow), checked((long)Join(data.SizeHigh, data.SizeLow)));
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
        {
            internal FileAttributes Attributes;
            internal uint CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
                Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
            uint disposition, uint flags, nint template);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);
    }
}
