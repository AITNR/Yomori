using System.Globalization;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

internal static class TaskLogFindings
{
    private const int Version = 1;
    private static readonly object WriteLock = new();
    private static readonly UTF8Encoding Utf8 = new(false);

    internal sealed record Finding(long Offset, DateTime Time, string Task, string Error, string CaptureId = "", string RunId = "", int Index = 0);
    internal sealed record ArchiveLine(long Offset, long End, DateTime Time, string Task, string Message, string Signature = "");
    internal sealed record Scan(long Creation, long Offset, ArchiveLine[] Context, Finding[] Errors, string Rules, string Anchor = "");
    internal sealed record LiveRow(long Offset, long End, bool Complete, string Signature, Finding[] Errors, string? Model = null);

    internal static event Action<DateTime>? NewFinding;

    internal static string RulesFor(string modelIdentity) => $"{Version}-{modelIdentity}";
    private static string Rules => RulesFor(TaskLogModel.Identity);
    private static string LivePath(string path, long creation) => $"{path}.errors-{creation}.ndjson";
    private static string ScanPath(string path) => $"{path}.analysis.json";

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
                        findings.Select(finding => finding with { Offset = offset }).ToArray(), model);
                    events.Write(Utf8.GetBytes(JsonSerializer.Serialize(entry) + "\n"));
                }
            }
        }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }
        foreach (var day in findings.Select(finding => finding.Time.Date).Distinct()) NewFinding?.Invoke(day);
    }

    internal static Finding[] FromAnalysis(IReadOnlyList<AnalyzedTaskError> errors, DateTime collectedAt,
        string task, string captureId = "", string runId = "") => errors.Select((error, index) =>
        new Finding(0, LogTime(collectedAt, error.SourceTime), task, error.Text,
            index == 0 ? captureId : string.Empty, runId, index)).ToArray();

    internal static long DeleteArchive(string path)
    {
        lock (WriteLock)
        {
            File.Delete(path);
            long freed = 0;
            try
            {
                var directory = new DirectoryInfo(Path.GetDirectoryName(path)!);
                var name = Path.GetFileName(path);
                foreach (var sidecar in directory.EnumerateFiles(name + ".*").Where(file =>
                    file.Name == name + ".analysis.json" ||
                    (file.Name.StartsWith(name + ".errors-", StringComparison.Ordinal) &&
                     file.Name.EndsWith(".ndjson", StringComparison.Ordinal))))
                {
                    try
                    {
                        var length = sidecar.Length;
                        sidecar.Delete();
                        freed += length;
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return freed;
        }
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

    internal static Scan ReadScan(string path, long creation, long length)
    {
        try
        {
            using var file = File.OpenRead(ScanPath(path));
            if (JsonSerializer.Deserialize<Scan>(file) is { } scan && scan.Creation == creation &&
                scan.Offset >= 0 && scan.Offset <= length && scan.Rules == Rules &&
                scan.Context is not null && scan.Errors is not null && scan.Anchor == Anchor(path, scan.Offset)) return scan;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        return new Scan(creation, 0, Array.Empty<ArchiveLine>(), Array.Empty<Finding>(), Rules);
    }

    internal static void SaveScan(string path, Scan scan)
    {
        var target = ScanPath(path);
        var temporary = target + $".{Guid.NewGuid():N}.tmp";
        try
        {
            lock (WriteLock)
            {
                var length = new FileInfo(path).Length;
                if (File.GetCreationTimeUtc(path).Ticks != scan.Creation || length < scan.Offset) return;
                if (ReadScan(path, scan.Creation, length).Offset >= scan.Offset) return;
                File.WriteAllText(temporary, JsonSerializer.Serialize(scan with { Anchor = Anchor(path, scan.Offset) }), Utf8);
                File.Move(temporary, target, overwrite: true);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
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
        IReadOnlySet<long> historicalErrors, CancellationToken cancellation, bool errorsOnly = false, string? model = null)
    {
        using var ledger = OpenArchive(LivePath(path, creation));
        using var archive = OpenArchive(path);
        if (ledger is null || archive is null) yield break;
        using var reader = new StreamReader(ledger);
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            string? row;
            try { row = reader.ReadLine(); }
            catch (IOException) { yield break; }
            if (row is null) yield break;
            if (row.Length == 0) continue;
            LiveRow? entry;
            try { entry = JsonSerializer.Deserialize<LiveRow>(row); }
            catch (JsonException) { continue; }
            if (entry is not { Offset: >= 0, Errors: not null } || entry.End <= entry.Offset || entry.End > length)
                continue;
            if (model is not null && entry.Model != model)
                entry = entry with { Complete = false, Errors = entry.Errors.Where(error => error.CaptureId.Length > 0).ToArray() };
            if ((errorsOnly || !entry.Complete) && entry.Errors.Length == 0) continue;
            if ((entry.Errors.Length > 0 || historicalErrors.Contains(entry.Offset)) && !MatchesArchiveRow(archive, entry))
                continue;
            yield return entry;
        }
    }

    private static FileStream? OpenArchive(string path)
    {
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static bool MatchesArchiveRow(FileStream archive, LiveRow entry)
    {
        if (entry.End - entry.Offset > 64 * 1024) return false;
        try
        {
            archive.Position = entry.Offset;
            var bytes = new byte[(int)(entry.End - entry.Offset)];
            archive.ReadExactly(bytes);
            return RowSignature(Utf8.GetString(bytes).TrimEnd('\r', '\n')) == entry.Signature;
        }
        catch (IOException) { return false; }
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
