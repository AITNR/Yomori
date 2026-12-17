using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Yomori.Models;

namespace Yomori.Services;

internal static partial class TelemetryScriptLogs
{
    internal const long MaxZipBytes = 50 * 1024 * 1024;
    private const long MaxSourceBytes = 200 * 1024 * 1024;
    private const int MaxEntries = 12;
    private static readonly string ControllerArchives = Path.Combine(AppPaths.BaseDir, ExternalLogStore.RootDirName);
    private static readonly string AgentArchives = Path.Combine(RdpSessionService.AgentProgramDir, ExternalLogStore.RootDirName);
    private static readonly string SpareArchives = Path.Combine(RdpSessionService.AgentProgramDirSpare, ExternalLogStore.RootDirName);

    internal sealed record Source(string Path, string Pattern, bool Recursive, string ScriptPath, string Project,
        bool RemoteAccount);
    internal sealed record Part(string Id, int Number, long Bytes, string Sha256);
    private sealed record Snapshot(string File, string Entry, long Bytes, string Sha256);

    internal static Source[] CaptureSources(AppConfig config) => config.Tasks.Where(task => task.IsScriptTask)
        .Select(task => new Source(task.ExternalLogPath, task.ExternalLogPattern, task.ExternalLogRecursive,
            task.ScriptPath, task.ScriptProjectId ?? string.Empty, !string.IsNullOrWhiteSpace(task.ChannelId)))
        .ToArray();

    internal static IReadOnlyList<Part> Build(string directory, IReadOnlyList<Source> sources, DateOnly day,
        TelemetryDiagnostics diagnostics, CancellationToken cancel, out int skipped)
    {
        Directory.CreateDirectory(directory);
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The pending log directory is a reparse point");
        var parts = new List<Part>();
        var snapshots = new List<Snapshot>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var identities = new HashSet<(uint Volume, ulong File)>();
        var sequence = 0;
        skipped = 0;
        foreach (var source in sources)
        {
            cancel.ThrowIfCancellationRequested();
            string[] files;
            try { files = FindFiles(source, day, cancel); }
            catch (Exception error) when (IsSourceError(error))
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.telemetry-script-logs.build.824e3c36", handledRoute: true);
                diagnostics.Count("telemetry.sources.enumerate", error.HResult);
                skipped++;
                continue;
            }
            if (files.Length == 0) { skipped++; continue; }

            foreach (var file in files)
            {
                cancel.ThrowIfCancellationRequested();
                if (!paths.Add(file)) continue;
                try
                {
                    var size = new FileInfo(file).Length;
                    if (size <= 0 || size > MaxSourceBytes)
                    {
                        if (size > MaxSourceBytes) diagnostics.Count("telemetry.sources.oversized");
                        skipped++;
                        continue;
                    }
                    if (snapshots.Count >= MaxEntries || snapshots.Sum(item => item.Bytes) + size > MaxSourceBytes)
                    {
                        Pack(directory, snapshots, day, parts, diagnostics, cancel, ref skipped);
                        foreach (var snapshot in snapshots) File.Delete(snapshot.File);
                        snapshots.Clear();
                    }
                    var snapshotFile = Path.Combine(directory, $"source-{++sequence:D5}.tmp");
                    var entry = $"{SafeName(source.Project, "script")}/{sequence:D5}-{SafeName(Path.GetFileName(file), "log")}";
                    try
                    {
                        var snapshot = CopySource(file, snapshotFile, entry, size, identities, cancel);
                        if (snapshot is not null) snapshots.Add(snapshot);
                    }
                    finally
                    {
                        if (snapshots.Count == 0 || snapshots[^1].File != snapshotFile) File.Delete(snapshotFile);
                    }
                }
                catch (Exception error) when (IsSourceError(error))
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.telemetry-script-logs.build.51158c17", handledRoute: true);
                    diagnostics.Count("telemetry.sources.snapshot", error.HResult);
                    skipped++;
                }
            }
        }
        Pack(directory, snapshots, day, parts, diagnostics, cancel, ref skipped);
        foreach (var snapshot in snapshots) File.Delete(snapshot.File);
        return parts;
    }

    private static string[] FindFiles(Source source, DateOnly day, CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(source.Path)) return [];
        var expanded = Environment.ExpandEnvironmentVariables(source.Path.Trim());
        // A different Windows user's profile variables cannot be resolved by the controller.
        if (source.RemoteAccount && UserPathVariable().IsMatch(source.Path))
            throw new IOException("The target account must resolve this log path");
        var workingDirectory = AppPaths.BaseDir;
        if (!Path.IsPathFullyQualified(expanded))
        {
            if (string.IsNullOrWhiteSpace(source.ScriptPath)) return [];
            if (source.RemoteAccount && UserPathVariable().IsMatch(source.ScriptPath))
                throw new IOException("The target account must resolve this script path");
            var executable = Path.GetFullPath(Environment.ExpandEnvironmentVariables(source.ScriptPath.Trim()));
            var sourceRoot = source.Project == OneDragonInstallation.ProjectId
                ? OneDragonInstallation.GetSourceRoot(executable) : null;
            workingDirectory = sourceRoot ?? Path.GetDirectoryName(executable) ?? AppPaths.BaseDir;
        }
        var root = Path.GetFullPath(expanded, workingDirectory);
        if (IsArchive(root) || HasReparsePoint(root)) return [];
        if (!Directory.Exists(root)) return MatchesDate(root, day) ? [root] : [];

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = source.Recursive, MaxRecursionDepth = 3,
            AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false,
            MatchCasing = MatchCasing.CaseInsensitive, MatchType = MatchType.Win32,
        };
        var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pattern in ExternalLogTail.ParsePatterns(source.Pattern))
        {
            if (pattern.Contains('/') || pattern.Contains('\\') || pattern.Contains(':')) continue;
            foreach (var file in Directory.EnumerateFiles(root, pattern, options))
            {
                cancel.ThrowIfCancellationRequested();
                if (!IsArchive(file) && MatchesDate(file, day)) matches.Add(file);
            }
        }
        return matches.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool MatchesDate(string path, DateOnly day)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is ".json" or ".yaml" or ".yml" or ".ini" or ".toml"
            or ".config" or ".png" or ".jpg" or ".zip" or ".exe" or ".dll" or ".db") return false;
        var timestamp = LogDate().Match(Path.GetFileNameWithoutExtension(path));
        return timestamp.Success && DateOnly.TryParseExact(timestamp.Value, ["yyyy-MM-dd", "yyyyMMdd"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDay)
            ? fileDay == day : DateOnly.FromDateTime(File.GetLastWriteTime(path)) == day;
    }

    private static Snapshot? CopySource(string file, string destination, string entry, long size,
        HashSet<(uint Volume, ulong File)> identities, CancellationToken cancel)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (HasReparsePoint(file)) throw new IOException("The log path is a reparse point");
            var written = File.GetLastWriteTimeUtc(file);
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var opened = new StringBuilder(32768);
            var length = GetFinalPathNameByHandle(input.SafeFileHandle, opened, (uint)opened.Capacity, 0);
            if (length == 0 || length >= opened.Capacity || !string.Equals(Path.TrimEndingDirectorySeparator(file),
                    RemoveDevicePrefix(opened.ToString()), StringComparison.OrdinalIgnoreCase))
                throw new IOException("The opened log no longer matches the configured path");
            if (!GetFileInformationByHandle(input.SafeFileHandle, out var info))
                throw new IOException("Cannot identify the opened log");
            var identity = (info.VolumeSerial, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);
            if (identity.Item2 != 0 && identities.Contains(identity)) return null;
            if (input.Length != size) continue;

            using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write))
            {
                var buffer = new byte[128 * 1024];
                var remaining = size;
                while (remaining > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    var count = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                    if (count == 0) break;
                    output.Write(buffer, 0, count);
                    remaining -= count;
                }
                if (remaining != 0 || input.Length != size || written != File.GetLastWriteTimeUtc(file)) continue;
            }
            using var current = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!GetFileInformationByHandle(current, out var latest) || latest.VolumeSerial != info.VolumeSerial ||
                latest.FileIndexHigh != info.FileIndexHigh || latest.FileIndexLow != info.FileIndexLow) continue;
            using var snapshot = File.OpenRead(destination);
            var result = new Snapshot(destination, entry, size, Convert.ToHexString(SHA256.HashData(snapshot)).ToLowerInvariant());
            if (identity.Item2 != 0) identities.Add(identity);
            return result;
        }
        File.Delete(destination);
        throw new IOException("The original log changed during snapshot");
    }

    private static void Pack(string directory, IReadOnlyList<Snapshot> snapshots, DateOnly day, List<Part> parts,
        TelemetryDiagnostics diagnostics, CancellationToken cancel, ref int skipped)
    {
        if (snapshots.Count == 0) return;
        cancel.ThrowIfCancellationRequested();
        var id = Guid.NewGuid().ToString("N");
        var zipPath = Path.Combine(directory, id + ".zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            foreach (var snapshot in snapshots)
            {
                cancel.ThrowIfCancellationRequested();
                zip.CreateEntryFromFile(snapshot.File, snapshot.Entry, CompressionLevel.Fastest);
            }
            using var manifest = zip.CreateEntry("manifest.json").Open();
            JsonSerializer.Serialize(manifest, new
            {
                version = 1, log_date = day,
                files = snapshots.Select(item => new { name = item.Entry, bytes = item.Bytes, sha256 = item.Sha256 }),
            });
        }
        using (var zip = File.OpenRead(zipPath))
        {
            if (zip.Length <= MaxZipBytes)
            {
                parts.Add(new Part(id, parts.Count + 1, zip.Length, Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant()));
                return;
            }
        }
        File.Delete(zipPath);
        if (snapshots.Count == 1)
        {
            diagnostics.Count("telemetry.sources.archive-oversized");
            skipped++;
            return;
        }
        var half = snapshots.Count / 2;
        Pack(directory, snapshots.Take(half).ToArray(), day, parts, diagnostics, cancel, ref skipped);
        Pack(directory, snapshots.Skip(half).ToArray(), day, parts, diagnostics, cancel, ref skipped);
    }

    private static bool IsSourceError(Exception error) => error is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException;

    private static bool IsArchive(string path) => new[] { ControllerArchives, AgentArchives, SpareArchives }
        .Any(root => string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    private static bool HasReparsePoint(string path)
    {
        for (string? part = path; !string.IsNullOrEmpty(part); part = Path.GetDirectoryName(part))
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) return true;
        return false;
    }

    private static string SafeName(string text, string fallback)
    {
        var safe = Regex.Replace(text, @"[^\p{L}\p{N}._-]", "_").Trim('.');
        return safe.Length == 0 ? fallback : safe[..Math.Min(safe.Length, 100)];
    }

    private static string RemoveDevicePrefix(string path) => path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
        ? @"\\" + path[8..] : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;

    [GeneratedRegex(@"(?<!\d)(?:20\d{2}-\d{2}-\d{2}|20\d{6})(?!\d)")]
    private static partial Regex LogDate();

    [GeneratedRegex(@"%(?:USERPROFILE|APPDATA|LOCALAPPDATA|HOMEPATH|HOMEDRIVE|USERNAME|TEMP|TMP)%", RegexOptions.IgnoreCase)]
    private static partial Regex UserPathVariable();

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            VolumeSerial, SizeHigh, SizeLow, Links, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
}
