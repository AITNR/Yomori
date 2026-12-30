using System.Globalization;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

internal static class TaskLogFindings
{
    private static readonly object WriteLock = new();
    private static readonly UTF8Encoding Utf8 = new(false);

    internal sealed record Finding(long Offset, DateTime Time, string Task, string Error, string CaptureId = "", string RunId = "", int Index = 0);
    internal sealed record ArchiveLine(long Offset, long End, DateTime Time, string Task, string Message, string Signature = "");
    internal sealed record Scan(long Creation, long Offset, ArchiveLine[] Context, Finding[] Errors, string Rules, string Anchor = "");
    internal sealed record LiveRow(long Offset, long End, bool Complete, string Signature, Finding[] Errors, string? Model = null, string? Identity = null);

    internal static event Action<DateTime>? NewFinding;

    internal static string RulesFor(string modelIdentity) => LogAnalysisIdentity.For(modelIdentity).Key;
    private static string Rules => RulesFor(TaskLogModel.Identity);
    private static string LivePath(string path, long creation) => $"{path}.errors-{creation}.ndjson";
    private static string ScanPath(string path) => $"{path}.analysis.json";

    internal static string? ArchiveNameForSidecar(string fileName)
    {
        const string cacheSuffix = ".analysis.json";
        const string ledgerSuffix = ".ndjson";
        const string ledgerMarker = ".errors-";
        if (fileName.EndsWith(".log" + cacheSuffix, StringComparison.Ordinal))
            return fileName[..^cacheSuffix.Length];

        var index = fileName.LastIndexOf(".log" + ledgerMarker, StringComparison.Ordinal);
        if (index < 0 || !fileName.EndsWith(ledgerSuffix, StringComparison.Ordinal)) return null;
        var start = index + ".log".Length + ledgerMarker.Length;
        var end = fileName.Length - ledgerSuffix.Length;
        return end > start && long.TryParse(fileName.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out _)
            ? fileName[..(index + ".log".Length)] : null;
    }

    internal static void Append(string path, string row, bool analyzed, IReadOnlyList<Finding> findings, string? model = null)
    {
        try
        {
            lock (WriteLock)
            {
                if (Path.GetDirectoryName(path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                var offset = stream.Position;
                var bytes = Utf8.GetBytes(row + Environment.NewLine);
                stream.Write(bytes);
                stream.Flush();
                if (analyzed || findings.Count > 0)
                {
                    var ledger = LivePath(path, File.GetCreationTimeUtc(path).Ticks);
                    using var events = new FileStream(ledger, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    var entry = new LiveRow(offset, offset + bytes.Length, analyzed, RowSignature(row),
                        findings.Select(finding => finding with { Offset = offset }).ToArray(), model,
                        LogAnalysisIdentity.For(model).Key);
                    events.Write(Utf8.GetBytes(JsonSerializer.Serialize(entry) + "\n"));
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("task-log-findings.append", error, findings.FirstOrDefault()?.RunId);
            return;
        }
        foreach (var day in findings.Select(finding => finding.Time.Date).Distinct()) NewFinding?.Invoke(day);
    }

    internal static Finding[] FromAnalysis(IReadOnlyList<AnalyzedTaskError> errors, DateTime collectedAt,
        string task, string captureId = "", string runId = "") => errors.Select((error, index) =>
        new Finding(0, LogTime(collectedAt, error.SourceTime), task, error.Text,
            index == 0 ? captureId : string.Empty, runId, index)).ToArray();

    internal static (bool Deleted, long FreedBytes, int SidecarFailures) DeleteArchive(string path, string correlation)
    {
        lock (WriteLock)
        {
            long freed;
            try
            {
                freed = new FileInfo(path).Length;
                File.Delete(path);
            }
            catch (FileNotFoundException) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.task-log-findings.delete-archive.9ba56c6f", handledRoute: true);
                return default;
            }
            catch (DirectoryNotFoundException) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.task-log-findings.delete-archive.9d0de3fe", handledRoute: true);
                return default;
            }

            var sidecars = DeleteSidecars(path, correlation);
            return (true, freed + sidecars.FreedBytes, sidecars.Failures);
        }
    }

    internal static (long FreedBytes, int Failures) DeleteOrphanedSidecars(string path, string correlation)
    {
        lock (WriteLock)
        {
            try
            {
                // 查到日志或同名目录都应保留分析文件。只有明确的不存在才能回收。
                File.GetAttributes(path);
                return default;
            }
            catch (FileNotFoundException) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.task-log-findings.delete-orphaned-sid.0a1630f7", handledRoute: true);
                return DeleteSidecars(path, correlation);
            }
            catch (DirectoryNotFoundException) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.task-log-findings.delete-orphaned-sid.a094024d", handledRoute: true);
                return default;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                FailureLog.Write("task-log-findings.check-orphan-archive", error, correlation);
                return (0, 1);
            }
        }
    }

    private static (long FreedBytes, int Failures) DeleteSidecars(string path, string correlation)
    {
        var failures = 0;
        long freed = 0;
        try
        {
            var directory = new DirectoryInfo(Path.GetDirectoryName(path)!);
            var name = Path.GetFileName(path);
            foreach (var sidecar in directory.EnumerateFiles(name + ".*"))
            {
                if (!string.Equals(ArchiveNameForSidecar(sidecar.Name), name, StringComparison.Ordinal)) continue;
                try
                {
                    var length = sidecar.Length;
                    sidecar.Delete();
                    freed += length;
                }
                catch (FileNotFoundException) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.normal.task-log-findings.delete-sidecars.979a45f1", handledRoute: true);
                }
                catch (DirectoryNotFoundException) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.normal.task-log-findings.delete-sidecars.b59cd1c4", handledRoute: true);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    failures++;
                    FailureLog.Write("task-log-findings.delete-sidecar", error, correlation);
                }
            }
        }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.task-log-findings.delete-sidecars.b59cd1c4-2", handledRoute: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            failures++;
            FailureLog.Write("task-log-findings.list-sidecars", error, correlation);
        }
        return (freed, failures);
    }

    internal static DateTime LogTime(DateTime collectedAt, string? sourceTime)
    {
        if (DateTime.TryParseExact(sourceTime, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dated))
            return dated;
        if (!TimeSpan.TryParseExact(sourceTime, @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var clock))
            return collectedAt;
        var time = collectedAt.Date + clock;
        if (time - collectedAt > TimeSpan.FromHours(12)) return time.AddDays(-1);
        if (collectedAt - time > TimeSpan.FromHours(12)) return time.AddDays(1);
        return time;
    }

    internal static Scan ReadScan(string path, long creation, long length, string? correlation = null)
    {
        try
        {
            using var file = File.OpenRead(ScanPath(path));
            var scan = JsonSerializer.Deserialize<Scan>(file);
            if (scan is not { Offset: >= 0, Context: not null, Errors: not null, Rules: not null })
                FailureLog.Write("task-log-findings.invalid-cache", correlation: correlation, level: FailureLog.Level.Warning);
            else if (scan.Creation == creation && scan.Offset <= length && scan.Rules == Rules)
            {
                if (scan.Anchor == Anchor(path, scan.Offset)) return scan;
                FailureLog.Write("task-log-findings.cache-anchor-mismatch", correlation: correlation, level: FailureLog.Level.Warning);
            }
        }
        catch (FileNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.task-log-findings.read-scan.f4201d83", handledRoute: true);
        } // No replay cache has been created yet.
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.task-log-findings.read-scan.ff78db25", handledRoute: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            FailureLog.Write("task-log-findings.read-cache", error, correlation);
        }
        return new Scan(creation, 0, Array.Empty<ArchiveLine>(), Array.Empty<Finding>(), Rules);
    }

    internal static void SaveScan(string path, Scan scan, string? correlation = null)
    {
        var target = ScanPath(path);
        var temporary = target + $".{Guid.NewGuid():N}.tmp";
        try
        {
            lock (WriteLock)
            {
                if (string.IsNullOrEmpty(scan.Rules) || scan.Rules != Rules)
                {
                    FailureLog.Write("task-log-findings.scan-identity-mismatch", correlation: correlation,
                        level: FailureLog.Level.Warning);
                    return;
                }
                var length = new FileInfo(path).Length;
                if (File.GetCreationTimeUtc(path).Ticks != scan.Creation || length < scan.Offset)
                {
                    FailureLog.Write("task-log-findings.checkpoint-archive-changed", correlation: correlation,
                        level: FailureLog.Level.Warning);
                    return;
                }
                if (ReadScan(path, scan.Creation, length, correlation).Offset >= scan.Offset) return;
                File.WriteAllText(temporary, JsonSerializer.Serialize(scan with { Anchor = Anchor(path, scan.Offset) }), Utf8);
                File.Move(temporary, target, overwrite: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("task-log-findings.save-cache", error, correlation);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                FailureLog.Write("task-log-findings.delete-cache-temp", error, correlation);
            }
        }
    }

    private static string Anchor(string path, long offset)
    {
        if (offset == 0) return string.Empty;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var size = (int)Math.Min(2048, offset);
        var bytes = new byte[size * 2];
        file.ReadExactly(bytes.AsSpan(0, size));
        file.Position = offset - size;
        file.ReadExactly(bytes.AsSpan(size));
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    internal static string RowSignature(string row) => Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(row)));

    internal static IEnumerable<LiveRow> ReadLive(string path, long creation, long length,
        IReadOnlySet<long> historicalErrors, CancellationToken cancellation, bool errorsOnly = false, string? model = null,
        string? correlation = null)
    {
        using var ledger = OpenArchive(LivePath(path, creation), "task-log-findings.open-index", correlation, missingIsNormal: true);
        if (ledger is null) yield break;
        using var archive = OpenArchive(path, "task-log-findings.open-archive", correlation);
        if (archive is null) yield break;
        using var reader = new StreamReader(ledger);
        var expectedIdentity = model is null ? null : LogAnalysisIdentity.For(model).Key;
        JsonException? firstParseError = null;
        var malformedRows = 0;
        var mismatchedRows = 0;
        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                string? row;
                try { row = reader.ReadLine(); }
                catch (IOException error)
                {
                    FailureLog.Write("task-log-findings.read-index", error, correlation);
                    yield break;
                }
                if (row is null) yield break;
                if (row.Length == 0) continue;
                LiveRow? entry;
                try { entry = JsonSerializer.Deserialize<LiveRow>(row); }
                catch (JsonException error)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.task-log-findings.read-live.c5d9c396", handledRoute: true);
                    firstParseError ??= error;
                    malformedRows++;
                    continue;
                }
                if (entry is not { Offset: >= 0, Errors: not null } || entry.End <= entry.Offset)
                {
                    malformedRows++;
                    continue;
                }
                if (entry.End > length) continue; // The index can be appended after the archive length snapshot.
                if (entry.Errors.Any(error => error is null))
                {
                    malformedRows++;
                    entry = entry with { Errors = entry.Errors.Where(error => error is not null).ToArray() };
                }
                if (expectedIdentity is not null && (entry.Model != model ||
                    !string.Equals(entry.Identity, expectedIdentity, StringComparison.Ordinal)))
                    entry = entry with { Complete = false, Errors = Array.Empty<Finding>() };
                if ((errorsOnly || !entry.Complete) && entry.Errors.Length == 0) continue;
                if ((entry.Errors.Length > 0 || historicalErrors.Contains(entry.Offset)) && !MatchesArchiveRow(archive, entry, correlation))
                {
                    mismatchedRows++;
                    continue;
                }
                yield return entry;
            }
        }
        finally
        {
            if (malformedRows > 0)
                FailureLog.Write("task-log-findings.invalid-index-rows", firstParseError, correlation,
                    level: FailureLog.Level.Warning, observations: malformedRows);
            if (mismatchedRows > 0)
                FailureLog.Write("task-log-findings.index-archive-mismatch", correlation: correlation,
                    level: FailureLog.Level.Warning, observations: mismatchedRows);
        }
    }

    private static FileStream? OpenArchive(string path, string operation, string? correlation, bool missingIsNormal = false)
    {
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (Exception error) when (missingIsNormal && error is (FileNotFoundException or DirectoryNotFoundException)) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.task-log-findings.open-archive.07e297e9", handledRoute: true);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write(operation, error, correlation);
            return null;
        }
    }

    private static bool MatchesArchiveRow(FileStream archive, LiveRow entry, string? correlation)
    {
        if (entry.End - entry.Offset > 64 * 1024) return false;
        try
        {
            archive.Position = entry.Offset;
            var bytes = new byte[(int)(entry.End - entry.Offset)];
            archive.ReadExactly(bytes);
            return RowSignature(Utf8.GetString(bytes).TrimEnd('\r', '\n')) == entry.Signature;
        }
        catch (IOException error)
        {
            FailureLog.Write("task-log-findings.verify-archive-row", error, correlation);
            return false;
        }
    }

    internal static bool TryParseRow(string row, DateTime day, long offset, long end, out ArchiveLine line)
    {
        line = null!;
        if (row.Length < 14 || row[0] != '[' || row[9] != ']' || row[10] != ' ' || row[11] != '[' ||
            !TimeSpan.TryParseExact(row.AsSpan(1, 8), @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var clock)) return false;
        var taskEnd = row.IndexOf("] ", 12, StringComparison.Ordinal);
        if (taskEnd < 0) return false;
        line = new ArchiveLine(offset, end, day.Date + clock, row[12..taskEnd], row[(taskEnd + 2)..]);
        return true;
    }

    internal static ExternalLogLine ParseMessage(string message, out string body)
    {
        var level = message.StartsWith("[错误] ", StringComparison.Ordinal) ? ExternalLogLevel.Error
            : message.StartsWith("[警告] ", StringComparison.Ordinal) ? ExternalLogLevel.Warn : ExternalLogLevel.Unknown;
        body = level == ExternalLogLevel.Unknown ? message : message[5..];
        var parsed = ExternalLogFilter.Parse(body, null, wasTruncated: false);
        return level != ExternalLogLevel.Unknown && parsed.Level == ExternalLogLevel.Unknown
            ? new ExternalLogLine { Text = parsed.Text, Level = level } : parsed;
    }
}
