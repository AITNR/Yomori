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
    private static readonly Regex LogName = new(@"^\d{4}-\d{2}-\d{2}(?:\(\d{1,7}\))?\.log$", RegexOptions.CultureInvariant);
    private readonly string _directory;
    private readonly object _gate = new();
    private RunStamp _stamp;

    private DiagnosticRun(string directory, RunStamp stamp) => (_directory, _stamp) = (directory, stamp);

    internal static DiagnosticRun? Current { get; private set; }
    internal RunStamp Snapshot { get { lock (_gate) return _stamp; } }
    internal string MarkerStatus { get; private set; } = "可用";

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
        catch { /* Diagnostics cannot prevent primary UI startup. */ }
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
            Directory.CreateDirectory(directory);
            var status = ReadMarker(Path.Combine(directory, Marker), out var previous);
            if (previous is not null)
                WriteAtomic(Path.Combine(directory, PreviousMarker), previous);
            else if (status == "损坏或无法读取")
                run.MarkerStatus = "上一次运行记录损坏或不可读；旧记录不能替代上次运行";
            if (previous is null && File.Exists(Path.Combine(directory, PreviousMarker)))
                File.Delete(Path.Combine(directory, PreviousMarker));
            run.Persist();
        }
        catch
        {
            if (Current is { } run) run.MarkerStatus = "进程记录无法写入；重启后可能缺失";
        }
    }

    private const int MaxBoundLogFiles = 16;

    internal static void BindLog(string path)
    {
        var name = Path.GetFileName(path);
        if (Current is not { } run || !LogName.IsMatch(name)) return;
        lock (run._gate)
        {
            if (run._stamp.LogFile is null)
            {
                run._stamp = run._stamp with { LogFile = name };
                run.Persist();
                return;
            }

            var existing = run._stamp.AllLogFiles();
            if (existing.Any(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            // 跨午夜按日轮转：保留 LogFile 为首个文件兼容旧解析，将追加轮转文件写入 LogFiles（保留最近 16 份以控大小）。
            var extras = existing.Skip(1).Append(name).ToList();
            if (extras.Count > MaxBoundLogFiles - 1)
            {
                extras.RemoveRange(0, extras.Count - (MaxBoundLogFiles - 1));
            }
            run._stamp = run._stamp with { LogFiles = extras };
            run.Persist();
        }
    }

    internal static void Finish(bool startupFailure = false)
    {
        if (Current is not { } run) return;
        lock (run._gate)
        {
            if (run._stamp.EndedUtc is not null) return;
            run._stamp = run._stamp with { EndedUtc = DateTimeOffset.UtcNow, Exit = startupFailure ? "startup-failure" : "normal" };
            run.Persist();
        }
    }

    internal static string ReadPrevious(string directory, out RunStamp? stamp) =>
        ReadMarker(Path.Combine(directory, PreviousMarker), out stamp);

    private static string ReadMarker(string path, out RunStamp? stamp)
    {
        stamp = null;
        try
        {
            using var file = DiagnosticBundle.OpenSource(path);
            if (file.Length > 4096) return "损坏或无法读取";
            var value = JsonSerializer.Deserialize<RunStamp>(file);
            if (value is null || value.Id == Guid.Empty || value.Pid <= 0 || value.StartedUtc.Year < 2020
                || value.EndedUtc < value.StartedUtc
                || (value.Exit, value.EndedUtc.HasValue) is not ((null, false) or ("normal", true) or ("startup-failure", true)))
                return "损坏或无法读取";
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
        catch (FileNotFoundException) { return "无记录（首次运行或来自旧版本）"; }
        catch (DirectoryNotFoundException) { return "无记录（首次运行或来自旧版本）"; }
        catch { return "损坏或无法读取"; }
    }

    private void Persist()
    {
        try { WriteAtomic(Path.Combine(_directory, Marker), _stamp); }
        catch { MarkerStatus = "进程记录无法写入；重启后可能缺失"; }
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
        finally { try { File.Delete(temporary); } catch { } }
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
