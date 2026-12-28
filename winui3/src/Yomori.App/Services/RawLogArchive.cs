using System.Threading.Channels;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Yomori.Services;

// Raw external file bytes are a separate archive format. Never read this format from display,
// analysis, task settlement, notification or screenshot paths. A chunk is base64 ONLY for transport
// and framing; decode it to recover the exact bytes. Missing completion is not a successful capture.
internal sealed class RawLogArchive
{
    internal const int MaxChunkBytes = 16 * 1024;
    internal const int MaxStreams = 500;
    internal const long MaxArchiveBytes = 32L * 1024 * 1024;
    internal const long MaxRootBytes = 512L * 1024 * 1024;
    internal const int MaxRootArchives = 2048;
    private const int ReserveBytes = 1024;
    private static readonly object DiskGate = new();
    private static readonly Dictionary<string, long> Active = new(StringComparer.OrdinalIgnoreCase);

    internal sealed record Block(ulong Tail, ulong Seq, string Kind, ulong File, long Offset,
        string Name = "", string Data = "", bool Complete = false);
    private sealed class StreamState(long offset)
    {
        internal long Offset = offset;
        internal bool Closed;
    }
    private sealed class TailState
    {
        internal ulong Next = 1;
        internal bool Ended;
        internal bool Partial;
        internal Dictionary<ulong, StreamState> Streams = new();
    }
    private readonly Dictionary<ulong, TailState> _tails = new();
    private readonly string _root;
    private readonly string _path;
    private readonly string _channel;
    private readonly string _command;
    private readonly string _generation;
    private bool _unavailable;
    private bool _failed;
    internal bool Failed => _failed;
    private bool _closed;
    private long _length;
    private FileStream? _file;

    internal RawLogArchive(string root, string channel, string command, string generation, bool available)
    {
        _root = Path.GetFullPath(root);
        _channel = channel;
        _command = command;
        _generation = generation;
        // Channel IDs are NOT taken from incoming raw frames. File paths always use generated IDs.
        var tag = channel;
        if (tag.Length is < 1 or > 32 || !tag.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_'))
            throw new ArgumentException("Invalid archive channel tag.", nameof(channel));
        _path = Path.Combine(_root, tag, "raw-v1-" + Guid.NewGuid().ToString("N") + ".rawlog");
        _unavailable = !available;
    }

    internal static bool IsManagedName(string name) =>
        name.Length == 7 + 32 + 7 && name.StartsWith("raw-v1-", StringComparison.OrdinalIgnoreCase) &&
        name.EndsWith(".rawlog", StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(name.AsSpan(7, 32), "N", out _);

    internal static bool IsManagedJournalPath(string path)
    {
        if (IsManagedName(Path.GetFileName(path))) return true;
        try
        {
            // A differently named file symlink to our journal must not become model input.
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 &&
                File.ResolveLinkTarget(path, returnFinalTarget: true) is { } target)
                return IsManagedName(target.Name);
        }
        catch (FileNotFoundException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.raw-log-archive.journal-file-gone.e979429c", handledRoute: true);
        }
        catch (DirectoryNotFoundException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.raw-log-archive.journal-directory-gone.2d0eec44", handledRoute: true);
        }
        catch (Exception)
        {
            FailureLog.Write("raw-log-archive.journal-path-probe", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
        }
        return false;
    }

    internal static bool IsActive(string path)
    {
        lock (DiskGate) return Active.ContainsKey(path);
    }

    internal static bool DeleteInactive(string path, out long bytes)
    {
        lock (DiskGate)
        {
            bytes = 0;
            if (Active.ContainsKey(path) || !IsManagedName(Path.GetFileName(path))) return false;
            var file = new FileInfo(path);
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            bytes = file.Length;
            file.Delete();
            return true;
        }
    }

    private static bool SafeDirectory(string directory)
    {
        if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
        var attrs = File.GetAttributes(directory);
        return (attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
    }

    private bool EnsureSpace(long append, bool starting)
    {
        long total = 0;
        int count = 0;
        foreach (var directory in Directory.EnumerateDirectories(_root))
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
            foreach (var path in Directory.EnumerateFiles(directory, "raw-v1-*.rawlog"))
            {
                if (!IsManagedName(Path.GetFileName(path))) continue;
                var file = new FileInfo(path);
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                if (++count > MaxRootArchives || file.Length > MaxRootBytes - total) return false;
                total += file.Length;
            }
        }
        foreach (var reservation in Active)
        {
            if (!reservation.Key.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            if (reservation.Value > MaxRootBytes - total) return false;
            total += reservation.Value;
        }
        return (!starting || count < MaxRootArchives) && append <= MaxRootBytes - total;
    }

    private bool Write(object value, bool terminal = false)
    {
        // Callers of this object serialize capture work away from status/notification processing.
        if (_failed || _closed) return false;
        lock (DiskGate)
        {
            try
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
                var length = bytes.Length + 1;
                var start = _length == 0;
                var maximum = terminal ? MaxArchiveBytes : MaxArchiveBytes - ReserveBytes;
                if (_length > maximum - length)
                {
                    if (terminal) _failed = true;
                    else Fail("archive_limit");
                    return false;
                }
                if (!SafeDirectory(_root) || !SafeDirectory(Path.GetDirectoryName(_path)!) ||
                    (start && !EnsureSpace(MaxArchiveBytes, true)))
                {
                    Fail("storage_limit_or_path");
                    return false;
                }
                if (start) _file = new FileStream(_path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                // Keep the original non-delete/non-write-shared handle. Reopening by path after
                // each block would allow a same-length substituted archive to receive new bytes.
                var file = _file;
                if (file is null || (File.GetAttributes(_path) & FileAttributes.ReparsePoint) != 0 || file.Length != _length)
                {
                    Fail("archive_replaced");
                    return false;
                }
                file.Position = _length;
                file.Write(bytes);
                file.WriteByte(10);
                file.Flush();
                _length += length;
                Active[_path] = MaxArchiveBytes - _length;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // No exception or raw content is forwarded to the model or remote diagnostic logs.
                FailureLog.Write("raw-log-archive.storage", correlation: _command, level: FailureLog.Level.Warning,
                    localOnly: true);
                _failed = true;
                return false;
            }
        }
    }

    private void Fail(string reason)
    {
        if (_failed) return;
        // A missing terminal record is also partial. Best-effort explicit reason within reserved space.
        if (_length > 0 && !_closed && reason == "archive_limit")
            Write(new { kind = "archive_partial", reason }, terminal: true);
        FailureLog.Write("raw-log-archive." + reason, correlation: _command, level: FailureLog.Level.Warning,
            localOnly: true);
        _failed = true;
    }

    internal void Begin()
    {
        if (_length != 0 || _failed || _closed) return;
        Write(new { kind = "header", version = 1, channel = _channel, command = _command, generation = _generation,
            status = _unavailable ? "unavailable_old_agent" : "provisional", started = DateTimeOffset.UtcNow });
        if (_unavailable) Close("unavailable_old_agent");
    }

    internal void Accept(Block block)
    {
        if (_failed || _closed || _unavailable) return;
        Begin();
        if (_failed) return;
        if (block.Tail == 0 || block.Tail > MaxStreams || block.Seq == 0 || block.Kind is null || block.Name is null || block.Data is null)
        { Fail("invalid_frame"); return; }
        if (!_tails.TryGetValue(block.Tail, out var tail))
        {
            if (block.Kind != "tail_begin" || block.Seq != 1 || _tails.Count >= MaxStreams)
            { Fail("sequence_gap"); return; }
            _tails.Add(block.Tail, tail = new TailState());
        }
        if (tail.Ended || block.Seq != tail.Next || tail.Next == ulong.MaxValue)
        { Fail("sequence_gap"); return; }

        switch (block.Kind)
        {
            case "tail_begin":
                if (block.Seq != 1 || block.File != 0 || block.Offset != 0 || block.Data.Length != 0)
                { Fail("invalid_frame"); return; }
                break;
            case "file_begin":
                if (block.File == 0 || block.Offset < 0 || block.Offset > long.MaxValue - MaxChunkBytes ||
                    block.Name.Length > 256 || block.Data.Length != 0 || tail.Streams.Count >= MaxStreams ||
                    tail.Streams.ContainsKey(block.File))
                { Fail("invalid_frame"); return; }
                tail.Streams.Add(block.File, new StreamState(block.Offset));
                break;
            case "data":
                if (!tail.Streams.TryGetValue(block.File, out var stream) || stream.Closed ||
                    block.Offset != stream.Offset || block.Name.Length != 0 || block.Data.Length == 0 ||
                    block.Data.Length > ((MaxChunkBytes + 2) / 3) * 4)
                { Fail("invalid_frame"); return; }
                Span<byte> decoded = stackalloc byte[MaxChunkBytes];
                if (!Convert.TryFromBase64String(block.Data, decoded, out var count) || count <= 0 ||
                    stream.Offset > long.MaxValue - count)
                { Fail("invalid_frame"); return; }
                stream.Offset += count;
                break;
            case "file_end":
                if (!tail.Streams.TryGetValue(block.File, out var ending) || ending.Closed ||
                    block.Offset != ending.Offset || block.Data.Length != 0)
                { Fail("invalid_frame"); return; }
                ending.Closed = true;
                tail.Partial |= !block.Complete;
                break;
            case "tail_end":
                if (block.File != 0 || block.Offset != 0 || block.Data.Length != 0 ||
                    tail.Streams.Values.Any(stream => !stream.Closed))
                { Fail("invalid_frame"); return; }
                tail.Ended = true;
                // Complete means all observed ranges on this tail, not historical bytes before baseline.
                block = block with { Complete = block.Complete && !tail.Partial };
                tail.Partial |= !block.Complete;
                break;
            default:
                Fail("invalid_frame");
                return;
        }
        if (Write(new { kind = block.Kind, tail = block.Tail, seq = block.Seq, file = block.File,
            offset = block.Offset, name = block.Name, data = block.Data, complete = block.Complete }))
            tail.Next++;
    }

    internal void Close(string reason)
    {
        if (_closed) return;
        if (!_failed && _length == 0 && !_unavailable) Begin();
        // A command-level footer is never a claim that every configured script actually ran.
        // Only per-tail final records identify complete observed ranges.
        if (!_failed && _length != 0)
            Write(new { kind = "archive_end", reason, allObservedTailsEnded = reason == "capture_ended" && !_unavailable &&
                _tails.Count > 0 && _tails.Values.All(tail => tail.Ended),
                allObservedRangesComplete = reason == "capture_ended" && !_unavailable && _tails.Count > 0 &&
                    _tails.Values.All(tail => tail.Ended && !tail.Partial) }, terminal: true);
        _closed = true;
        lock (DiskGate)
        {
            try { _file?.Dispose(); }
            catch (Exception) { FailureLog.Write("raw-log-archive.close-failed", correlation: _command, localOnly: true); }
            finally { _file = null; Active.Remove(_path); }
        }
    }
}


// Non-blocking bounded input; capture backpressure never holds the server's session/state lock
// waiting for disk. Overflow terminates the archive rather than losing bytes invisibly.
internal sealed class RawLogArchivePump
{
    private readonly Channel<RawLogArchive.Block> _channel = Channel.CreateBounded<RawLogArchive.Block>(
        new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly RawLogArchive _archive;
    private string? _reason;
    private int _graceStarted;
    internal string Generation { get; }
    internal string Command { get; }
    internal bool IsClosed => Volatile.Read(ref _reason) != null;
    internal RawLogArchivePump(string root, string tag, string command, string generation, bool available)
    {
        Command = command;
        Generation = generation;
        _archive = new(root, tag, command, generation, available);
        _ = Task.Run(DrainAsync);
        if (!available) Close("unavailable_old_agent");
    }

    internal void Offer(RawLogArchive.Block block)
    {
        if (Volatile.Read(ref _reason) != null) return;
        if (block.Data is null || block.Name is null || block.Kind is null || block.Kind.Length > 16 ||
            block.Data.Length > ((RawLogArchive.MaxChunkBytes + 2) / 3) * 4 || block.Name.Length > 256 ||
            !_channel.Writer.TryWrite(block))
            Close("invalid_or_queue_overflow");
    }

    internal void Close(string reason)
    {
        if (Interlocked.CompareExchange(ref _reason, reason, null) is not null) return;
        _channel.Writer.TryComplete();
    }

    // The caller snapshots this exact command/connection's pump. A late grace callback
    // never resolves a new session or command and never blocks status/settlement.
    internal void RequestCloseAfterGrace()
    {
        if (IsClosed || Interlocked.Exchange(ref _graceStarted, 1) != 0) return;
        _ = ForceCloseAfterGraceAsync();
    }

    private async Task ForceCloseAfterGraceAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Close("terminal_without_raw_end");
    }

    private async Task DrainAsync()
    {
        try
        {
            _archive.Begin();
            if (_archive.Failed) { Close("archive_failed"); return; }
            await foreach (var block in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                _archive.Accept(block);
                if (_archive.Failed) { Close("archive_failed"); break; }
            }
        }
        catch (Exception)
        {
            // Preserve the incomplete journal; no file content/exceptions in diagnostics.
            Close("archive_worker_failed");
            FailureLog.Write("raw-log-archive.worker-failed", correlation: Command, localOnly: true);
        }
        finally
        {
            Close("archive_worker_failed");
            while (_channel.Reader.TryRead(out _)) { } // promptly release abandoned raw buffers
            _archive.Close(Volatile.Read(ref _reason) ?? "archive_worker_failed");
        }
    }
}

// Baseline metadata comes from the already-existing display reader before the process launch.
// Raw file I/O lives on a detached bounded worker and never joins task teardown.
internal sealed record LocalRawBaseline(long Creation, long Offset, byte[] Anchor);

internal sealed class LocalRawWorker : IDisposable
{
    private static int _active;
    private readonly CancellationTokenSource _stop = new();
    private readonly RawLogArchivePump _pump;
    private int _disposed;

    internal LocalRawWorker(string root, IReadOnlyList<string> patterns, bool recursive,
        IReadOnlyDictionary<string, LocalRawBaseline> baseline, bool baselineComplete,
        string archiveRoot, string tag, string command)
    {
        if (Interlocked.Increment(ref _active) > 8)
        {
            Interlocked.Decrement(ref _active);
            _stop.Dispose();
            throw new InvalidOperationException("Raw capture worker limit.");
        }
        RawLogArchivePump? pump = null;
        try
        {
            pump = new RawLogArchivePump(archiveRoot, tag, command, Guid.NewGuid().ToString("N"), available: true);
            _pump = pump;
            var token = _stop.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var capture = new LocalRawCapture(root, patterns, recursive, baseline, baselineComplete, _pump, token);
                    while (!token.IsCancellationRequested && !capture.Closed)
                    {
                        capture.Poll();
                        try { await Task.Delay(250, token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            if (FailureLog.HandledRouteTraceEnabled)
                                FailureLog.Write("catch-route.normal.raw-log-archive.worker-cancelled.1e8fcb89", handledRoute: true);
                            break;
                        }
                    }
                }
                catch (Exception)
                {
                    _pump.Close("local_worker_failed");
                    FailureLog.Write("raw-log-archive.local-worker-failed", correlation: command, localOnly: true);
                }
                finally { Interlocked.Decrement(ref _active); _stop.Dispose(); }
            });
        }
        catch
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.raw-log-archive.worker-start.40579940", handledRoute: true);
            pump?.Close("local_worker_start_failed");
            Interlocked.Decrement(ref _active);
            _stop.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _stop.Cancel(); }
        catch (ObjectDisposedException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.raw-log-archive.worker-already-disposed.438e82c9", handledRoute: true);
        }
        finally { _pump.RequestCloseAfterGrace(); }
        // Cancellation is only a signal. The archive worker owns final drain/handles and
        // can report partial asynchronously even if task settlement has completed.
    }
}

// Local equivalent of RawCapture in the Rust agent. Separate file handles and byte cursors:
// display normalization, filters and model request timing cannot change archival offsets.
internal sealed class LocalRawCapture : IDisposable
{
    private const int OpenLimit = 32;
    private const long ByteLimit = 16L * 1024 * 1024;
    private const int PollLimit = 64 * 1024;
    private const int AnchorSize = 64;
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoByHandle
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoByHandle info);
    private readonly record struct Identity(uint Volume, ulong Index);
    private sealed record Cursor(ulong File, Identity Id, FileStream Handle)
    {
        internal long Offset;
        internal byte[] Anchor = Array.Empty<byte>();
        internal bool Present = true;
    }
    private readonly string _root;
    private readonly IReadOnlyList<string> _patterns;
    private readonly bool _recursive;
    private readonly RawLogArchivePump _pump;
    private readonly CancellationToken _stop;
    private readonly List<Cursor> _files = new();
    private ulong _sequence;
    private ulong _nextFile;
    private long _written;
    private bool _partial;
    private bool _disposed;
    internal bool Closed => _disposed || _pump.IsClosed;

    internal LocalRawCapture(string root, IReadOnlyList<string> patterns, bool recursive,
        IReadOnlyDictionary<string, LocalRawBaseline> baseline, bool baselineComplete, RawLogArchivePump pump,
        CancellationToken stop)
    {
        _root = root; _patterns = patterns; _recursive = recursive;
        _partial = !baselineComplete;
        _pump = pump;
        _stop = stop;
        try
        {
            Emit("tail_begin");
            Discover(baseline);
        }
        catch
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.raw-log-archive.capture-start.a7cb5265", handledRoute: true);
            Abort("local_start_failed");
            throw;
        }
    }

    private void Emit(string kind, ulong file = 0, long offset = 0, string name = "", string data = "", bool complete = false)
        => _pump.Offer(new RawLogArchive.Block(1, ++_sequence, kind, file, offset, name, data, complete));

    private List<string> Candidates()
    {
        if (_stop.IsCancellationRequested) { _partial = true; return new(); }
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (RawLogArchive.IsManagedJournalPath(_root)) { _partial = true; return new(); }
            var attrs = File.GetAttributes(_root);
            if ((attrs & FileAttributes.ReparsePoint) != 0) { _partial = true; return new(); }
            if ((attrs & FileAttributes.Directory) == 0) return new() { _root };
            var dirs = new Queue<(string Path, int Depth)>();
            dirs.Enqueue((_root, 0));
            int visited = 0;
            while (dirs.Count > 0)
            {
                if (_stop.IsCancellationRequested) { _partial = true; break; }
                if (++visited > RawLogArchive.MaxStreams) { _partial = true; break; }
                var (dir, depth) = dirs.Dequeue();
                foreach (var pattern in _patterns)
                {
                    if (Path.IsPathRooted(pattern) || pattern.Contains('\\') || pattern.Contains('/'))
                    { _partial = true; continue; }
                    foreach (var file in Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly))
                    {
                        if (_stop.IsCancellationRequested) { _partial = true; return paths.ToList(); }
                        if (RawLogArchive.IsManagedJournalPath(file)) continue;
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) { _partial = true; continue; }
                        if (paths.Add(file) && paths.Count >= OpenLimit + 1) { _partial = true; return paths.ToList(); }
                    }
                }
                if (!_recursive || depth >= 3) continue;
                foreach (var child in Directory.EnumerateDirectories(dir))
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) { _partial = true; continue; }
                    if (dirs.Count >= RawLogArchive.MaxStreams) { _partial = true; break; }
                    dirs.Enqueue((child, depth + 1));
                }
            }
        }
        catch (FileNotFoundException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.raw-log-archive.candidate-file-gone.4694ee72", handledRoute: true);
            _partial |= _files.Count > 0;
        }
        catch (DirectoryNotFoundException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.raw-log-archive.candidate-directory-gone.28b1051b", handledRoute: true);
            _partial |= _files.Count > 0;
        }
        catch (Exception)
        {
            FailureLog.Write("raw-log-archive.candidate-enumeration", correlation: _pump.Command, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            _partial = true;
        }
        return paths.ToList();
    }

    private static byte[] Anchor(FileStream file, long offset)
    {
        if (offset == 0) return Array.Empty<byte>();
        var bytes = new byte[(int)Math.Min(AnchorSize, offset)];
        file.Position = offset - bytes.Length;
        file.ReadExactly(bytes);
        return bytes;
    }

    private void Discover(IReadOnlyDictionary<string, LocalRawBaseline>? baseline)
    {
        if (_stop.IsCancellationRequested) { _partial = true; return; }
        var seen = new HashSet<ulong>();
        var verifiedBaseline = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in _files) file.Present = false;
        var candidates = Candidates();
        if (_stop.IsCancellationRequested) { _partial = true; return; }
        _partial |= candidates.Count > OpenLimit;
        if (baseline is not null)
            _partial |= baseline.Keys.Any(path => !candidates.Contains(path, StringComparer.OrdinalIgnoreCase));
        foreach (var path in candidates.Take(OpenLimit))
        {
            if (_stop.IsCancellationRequested) { _partial = true; break; }
            FileStream? handle = null;
            try
            {
                handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 1);
                if (_stop.IsCancellationRequested) { _partial = true; break; }
                if (!GetFileInformationByHandle(handle.SafeFileHandle, out var info)) { _partial = true; continue; }
                var identity = new Identity(info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow);
                var existing = _files.Find(file => file.Id == identity);
                if (existing is not null) { existing.Present = true; seen.Add(existing.File); continue; }
                if (_files.Count >= OpenLimit || _nextFile >= RawLogArchive.MaxStreams) { _partial = true; continue; }
                long offset = 0;
                var verified = false;
                if (baseline is not null && baseline.TryGetValue(path, out var old))
                {
                    var creation = DateTime.FromFileTimeUtc((long)(((ulong)info.CreatedHigh << 32) | info.CreatedLow)).Ticks;
                    if (creation == old.Creation && handle.Length >= old.Offset &&
                        Anchor(handle, old.Offset).AsSpan().SequenceEqual(old.Anchor))
                    {
                        offset = old.Offset;
                        verified = true;
                    }
                    else _partial = true;
                }
                if (_stop.IsCancellationRequested) { _partial = true; break; }
                var anchor = Anchor(handle, offset);
                if (_stop.IsCancellationRequested) { _partial = true; break; }
                var filename = Path.GetFileName(path);
                if (filename.Length > 256) { _partial = true; continue; }
                var cursor = new Cursor(++_nextFile, identity, handle) { Offset = offset, Anchor = anchor };
                _files.Add(cursor); seen.Add(cursor.File);
                handle = null; // capture owns the open handle before an exception in Emit.
                Emit("file_begin", cursor.File, offset, filename);
                if (verified && !_pump.IsClosed) verifiedBaseline.Add(path);
            }
            catch (FileNotFoundException)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.raw-log-archive.discover-file-gone.1addc8cb", handledRoute: true);
                _partial = true;
            }
            catch (DirectoryNotFoundException)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.raw-log-archive.discover-directory-gone.c2babaf6", handledRoute: true);
                _partial = true;
            }
            catch (Exception)
            {
                FailureLog.Write("raw-log-archive.source-discover", correlation: _pump.Command, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                _partial = true;
            }
            finally { if (handle is not null) CloseHandle(handle); }
        }
        // A path that appeared in enumeration but was not successfully opened, validated
        // and registered (including a skipped duplicate handle) is not a verified baseline.
        if (baseline is not null)
            _partial |= baseline.Keys.Any(path => !verifiedBaseline.Contains(path));
        // A same-handle rename still deduplicates. Missing paths cannot prove no unseen writes;
        // retain and drain their handles, but explicitly mark the run partial.
        if (_files.Any(file => !seen.Contains(file.File))) _partial = true;
    }

    internal bool Poll()
    {
        try { return PollCore(); }
        catch (Exception)
        {
            FailureLog.Write("raw-log-archive.source-poll-aborted", correlation: _pump.Command, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            Abort("local_poll_failed");
            return false;
        }
    }

    private bool PollCore()
    {
        if (_disposed) return false;
        if (_stop.IsCancellationRequested) { _partial = true; return false; }
        if (_pump.IsClosed) { _partial = true; return false; }
        Discover(null);
        if (_stop.IsCancellationRequested) { _partial = true; return false; }
        var buffer = new byte[4096];
        var budget = PollLimit;
        var remaining = false;
        foreach (var file in _files.ToArray())
        {
            if (_stop.IsCancellationRequested) { _partial = true; break; }
            try
            {
                var end = file.Handle.Length;
                if (_stop.IsCancellationRequested) { _partial = true; break; }
                if (end < file.Offset || !Anchor(file.Handle, file.Offset).AsSpan().SequenceEqual(file.Anchor))
                {
                    _partial = true;
                    Emit("file_end", file.File, file.Offset, complete: false);
                    _files.Remove(file);
                    CloseHandle(file.Handle);
                    remaining = true;
                    continue;
                }
                while (file.Offset < end && budget > 0 && !_pump.IsClosed && !_stop.IsCancellationRequested)
                {
                    if (_written >= ByteLimit) { _partial = true; break; }
                    var count = (int)Math.Min(Math.Min(buffer.Length, budget), Math.Min(end - file.Offset, ByteLimit - _written));
                    file.Handle.Position = file.Offset;
                    var read = file.Handle.Read(buffer, 0, count);
                    // A block whose read completes after stop has no proven old-task ownership.
                    if (_stop.IsCancellationRequested) { _partial = true; break; }
                    if (read == 0) { _partial = true; break; }
                    Emit("data", file.File, file.Offset, data: Convert.ToBase64String(buffer, 0, read));
                    file.Offset += read; _written += read; budget -= read;
                    file.Anchor = file.Anchor.Concat(buffer.Take(read)).TakeLast(AnchorSize).ToArray();
                }
                remaining |= file.Offset < end;
                if (!file.Present && file.Offset == end)
                {
                    _partial = true;
                    Emit("file_end", file.File, file.Offset, complete: false);
                    _files.Remove(file);
                    CloseHandle(file.Handle);
                }
            }
            catch (FileNotFoundException)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.raw-log-archive.poll-file-gone.bb469c5c", handledRoute: true);
                remaining = true;
                _partial = true;
            }
            catch (DirectoryNotFoundException)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.raw-log-archive.poll-directory-gone.ddbe41fe", handledRoute: true);
                remaining = true;
                _partial = true;
            }
            catch (Exception)
            {
                FailureLog.Write("raw-log-archive.source-read", correlation: _pump.Command, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                remaining = true;
                _partial = true;
            }
        }
        return remaining && _written < ByteLimit;
    }

    public void Dispose()
    {
        if (_disposed) return;
        // No reliable stop-time file watermark exists on the nonblocking task path.
        // Close only ranges already received before stop; do not rediscover files or drain
        // after task stop, when another task may already be writing the same file.
        _partial = true;
        try
        {
            foreach (var file in _files) Emit("file_end", file.File, file.Offset, complete: false);
        }
        catch (Exception)
        {
            FailureLog.Write("raw-log-archive.file-end-emission", correlation: _pump.Command, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            _partial = true;
        }
        finally
        {
            _disposed = true;
            try
            {
                CloseHandles();
                Emit("tail_end", complete: false);
            }
            catch (Exception)
            {
                FailureLog.Write("raw-log-archive.tail-end-emission", correlation: _pump.Command, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                _partial = true;
            }
            finally { _pump.Close("local_observed_before_stop"); }
        }
    }

    internal void Abort(string reason)
    {
        _partial = true;
        _disposed = true;
        try { CloseHandles(); }
        finally { _pump.Close(reason); }
    }

    private void CloseHandle(FileStream handle)
    {
        try { handle.Dispose(); }
        catch (Exception)
        {
            FailureLog.Write("raw-log-archive.source-handle-close", correlation: _pump.Command, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            _partial = true;
        }
    }

    private void CloseHandles()
    {
        foreach (var file in _files) CloseHandle(file.Handle);
        _files.Clear();
    }
}
