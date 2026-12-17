using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Yomori.Services;

/// <summary>Only the instance that passed the primary UI mutex owns these markers.</summary>
internal sealed class DiagnosticRun
{
    private const string Marker = "diagnostic-run.json";
    private const string PreviousMarker = "diagnostic-run.previous.json";
    private const string InvalidMarker = "损坏或无法读取";
    private static readonly Regex LogName = new(@"^\d{4}-\d{2}-\d{2}(?:\(\d{1,7}\))?\.log$", RegexOptions.CultureInvariant);
    private readonly string _directory;
    private readonly object _gate = new();
    private readonly FailureLog.RepeatedFailure _persistFailure = new("diagnostic-run.persist");
    private RunStamp _stamp;
    private bool _previousMarkerPending = true;
    private bool _writePending = true;
    private bool _invalidPreviousMarker;

    private DiagnosticRun(string directory, RunStamp stamp) => (_directory, _stamp) = (directory, stamp);

    internal static DiagnosticRun? Current { get; private set; }
    internal RunStamp Snapshot { get { lock (_gate) return _stamp; } }
    internal string MarkerStatus
    {
        get
        {
            lock (_gate)
            {
                if (_writePending) return "进程记录无法写入；重启后可能缺失";
                return _invalidPreviousMarker ? "上一次运行记录损坏；更早的记录已清除" : "可用";
            }
        }
    }

    // AppPaths.LogDir can be shared by different users and the UI mutex is per Windows session.
    // Keep their recent-run pairs separate. The opaque scope stays local and is never exported.
    internal static string ScopedDirectory(string logDirectory)
    {
        if (!OperatingSystem.IsWindows()) return logDirectory;
        using var account = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        return Path.Combine(logDirectory, "diagnostic-runs", ScopeKey(account.User?.Value ?? Environment.UserName, process.SessionId));
    }

    internal static string ScopeKey(string account, int sessionId) =>
        sessionId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account)))[..24];

    internal static void StartForPrimary(string logDirectory)
    {
        try { Start(ScopedDirectory(logDirectory)); }
        catch (Exception error) { FailureLog.Write("diagnostic-run.scope", error); }
    }

    internal static void Start(string directory)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            var version = typeof(DiagnosticRun).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var run = new DiagnosticRun(directory, new RunStamp(Guid.NewGuid(), process.Id,
                process.StartTime.ToUniversalTime(), null, version ?? "unknown", null, null));
            Current = run;
            FailureLog.SetRun(run._stamp.Id);
            lock (run._gate) run.Persist();
        }
        catch (Exception error)
        {
            FailureLog.Write("diagnostic-run.start", error);
        }
    }

    private const int MaxBoundLogFiles = 16;

    internal static bool BindLog(string path)
    {
        var name = Path.GetFileName(path);
        if (Current is not { } run) return true;
        if (!LogName.IsMatch(name)) return false;
        lock (run._gate)
        {
            if (run._stamp.LogFile is null)
            {
                run._stamp = run._stamp with { LogFile = name };
                return run.Persist();
            }

            var existing = run._stamp.AllLogFiles();
            if (existing.Any(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase)))
            {
                return !run._writePending || run.Persist();
            }

            // 跨午夜按日轮转：保留 LogFile 为首个文件兼容旧解析，将追加轮转文件写入 LogFiles（保留最近 16 份以控大小）。
            var extras = existing.Skip(1).Append(name).ToList();
            if (extras.Count > MaxBoundLogFiles - 1)
            {
                extras.RemoveRange(0, extras.Count - (MaxBoundLogFiles - 1));
            }
            run._stamp = run._stamp with { LogFiles = extras };
            return run.Persist();
        }
    }

    internal static void Finish(bool startupFailure = false)
    {
        if (Current is not { } run) return;
        lock (run._gate)
        {
            if (run._stamp.EndedUtc is null)
                run._stamp = run._stamp with { EndedUtc = DateTimeOffset.UtcNow, Exit = startupFailure ? "startup-failure" : "normal" };
            else if (!run._writePending) return;
            run.Persist();
        }
    }

    internal static string ReadPrevious(string directory, out RunStamp? stamp) =>
        ReadMarker(Path.Combine(directory, PreviousMarker), out stamp);

    internal static string ReadPreviousForExport(string directory, RunStamp? current, out RunStamp? stamp)
    {
        if (current is not null && Current is { } run &&
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(run._directory)), StringComparison.OrdinalIgnoreCase))
        {
            lock (run._gate)
            {
                if (run._stamp.Id == current.Id && run._previousMarkerPending)
                {
                    // The active marker still belongs to the preceding run. The older marker may
                    // belong to the run before that, so derive export evidence from the active file.
                    var status = ReadMarker(Path.Combine(directory, Marker), out stamp);
                    return status == "可用" ? "从尚未轮换的进程记录读取" : status;
                }
            }
        }
        return ReadPrevious(directory, out stamp);
    }

    private static string ReadMarker(string path, out RunStamp? stamp, bool retryUnreadable = false)
    {
        stamp = null;
        try
        {
            using var file = DiagnosticBundle.OpenSource(path);
            if (file.Length > 4096)
            {
                FailureLog.Write("diagnostic-run.marker-too-large", level: FailureLog.Level.Warning);
                return InvalidMarker;
            }
            var value = JsonSerializer.Deserialize<RunStamp>(file);
            if (value is null || value.Id == Guid.Empty || value.Pid <= 0 || value.StartedUtc.Year < 2020
                || value.EndedUtc < value.StartedUtc
                || (value.Exit, value.EndedUtc.HasValue) is not ((null, false) or ("normal", true) or ("startup-failure", true)))
            {
                FailureLog.Write("diagnostic-run.marker-invalid", level: FailureLog.Level.Warning);
                return InvalidMarker;
            }
            var validExtras = value.LogFiles?
                .Where(f => !string.IsNullOrWhiteSpace(f) && LogName.IsMatch(f))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxBoundLogFiles)
                .ToArray();
            stamp = value with
            {
                LogFile = value.LogFile is { } name && LogName.IsMatch(name) ? name : null,
                LogFiles = validExtras is { Length: > 0 } ? validExtras : null,
            };
            return "可用";
        }
        catch (FileNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.diagnostic-run.read-marker.1bf917ab", handledRoute: true);
            return "无记录（首次运行或来自旧版本）";
        }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.diagnostic-run.read-marker.fe59ce0c", handledRoute: true);
            return "无记录（首次运行或来自旧版本）";
        }
        catch (JsonException error)
        {
            FailureLog.Write("diagnostic-run.parse-marker", error, level: FailureLog.Level.Warning);
            return InvalidMarker;
        }
        catch (Exception error)
        {
            if (retryUnreadable) throw;
            FailureLog.Write("diagnostic-run.read-marker", error);
            return InvalidMarker;
        }
    }

    private bool Persist()
    {
        var path = Path.Combine(_directory, Marker);
        try
        {
            Directory.CreateDirectory(_directory);
            if (_previousMarkerPending)
            {
                var previousPath = Path.Combine(_directory, PreviousMarker);
                var status = ReadMarker(path, out var previous, retryUnreadable: true);
                if (previous is not null) WriteAtomic(previousPath, previous);
                else File.Delete(previousPath);
                _invalidPreviousMarker = status == InvalidMarker;
                _previousMarkerPending = false;
            }

            WriteAtomic(path, _stamp);
            _writePending = false;
            _persistFailure.End(recovered: true);
            return true;
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.diagnostic-run.persist.4fd17269", handledRoute: true);
            _writePending = true;
            _persistFailure.Report(error);
            return false;
        }
    }

    private static void WriteAtomic(string path, RunStamp stamp)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, stamp);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) { FailureLog.Write("diagnostic-run.delete-temporary", error); }
        }
    }
}

internal sealed record RunStamp(Guid Id, int Pid, DateTimeOffset StartedUtc, DateTimeOffset? EndedUtc,
    string Version, string? LogFile, string? Exit, IReadOnlyList<string>? LogFiles = null)
{
    internal IReadOnlyList<string> AllLogFiles()
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(LogFile) && seen.Add(LogFile))
        {
            result.Add(LogFile);
        }

        if (LogFiles is not null)
        {
            foreach (var file in LogFiles)
            {
                if (!string.IsNullOrWhiteSpace(file) && seen.Add(file))
                {
                    result.Add(file);
                }
            }
        }

        return result;
    }
}
