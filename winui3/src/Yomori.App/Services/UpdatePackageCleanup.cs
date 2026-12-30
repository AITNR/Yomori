// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;

namespace Yomori.Services;

/// <summary>
/// 更新安装包的清理。
///
/// <para>为什么不能在「点了安装」那一刻就删：安装器正拿着那个 exe 在跑
/// （本程序启动它、然后自己退出），文件被占用，删不掉也不该删 —— 那是安装器的可执行文件本体。
/// 所以在安装器启动后把路径写进清单，下次启动时再处理清单上的文件。
/// 这一步同时覆盖了另一个意外：用户中途取消安装，包还在，下次启动照样会被清掉
/// （他要么已经升级了，要么再点一次更新就会重新下载）。</para>
///
/// <para>另外兜底扫一遍超期残留：装失败、杀进程、断网留下的 <c>*.part</c> 和旧安装包
/// 会一直堆在 <c>updates</c> 目录里，光靠清单清不到。</para>
///
/// <para>清理失败写到运行诊断，启动和安装可以继续。</para>
/// </summary>
public static class UpdatePackageCleanup
{
    /// <summary>待删清单的文件名（放在 <c>updates</c> 目录里，跟着它一起没）。</summary>
    public const string MarkerFileName = "pending-cleanup.json";

    /// <summary>超过这么多天的安装包 / 半成品一律当残留。留一个星期足够用户反悔重装。</summary>
    public const int StaleDays = 7;

    private static readonly object MarkerGate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private sealed class MarkerFile
    {
        public required List<string> Paths { get; init; }
        public Dictionary<string, string> InstallIds { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 记一笔「这个文件下次启动删掉」。已有清单时合并，不覆盖其他待删项。
    /// </summary>
    /// <param name="directory">清单所在目录（就是安装包目录）。</param>
    /// <param name="path">待删文件的完整路径。</param>
    public static void MarkPendingDeletion(string directory, string path, string? correlation = null)
    {
        var id = correlation is { Length: 8 or 12 or 32 } && correlation.All(Uri.IsHexDigit)
            ? correlation : Guid.NewGuid().ToString("N");
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(path))
        {
            FailureLog.Write("update.cleanup-mark-target-missing", correlation: id, level: FailureLog.Level.Warning);
            return;
        }

        try
        {
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var fullPath = ResolvePackagePath(folder, path);
            if (fullPath is null)
            {
                FailureLog.Write("update.cleanup-mark-target-rejected", correlation: id, level: FailureLog.Level.Warning);
                return;
            }
            lock (MarkerGate)
            {
                var markerPath = Path.Combine(folder, MarkerFileName);
                var marker = ReadMarker(markerPath) ?? new MarkerFile { Paths = [] };
                if (!marker.Paths.Exists(item => string.Equals(item, fullPath, StringComparison.OrdinalIgnoreCase)))
                    marker.Paths.Add(fullPath);
                marker.InstallIds[fullPath] = id;
                Directory.CreateDirectory(folder);
                if (WriteMarker(markerPath, marker, id))
                    FailureLog.Write("update.cleanup-marked", correlation: id, level: FailureLog.Level.Info);
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("update.cleanup-write-marker", error, id, level: FailureLog.Level.Warning);
        }
    }

    /// <summary>
    /// 清掉清单上记着的安装包，返回（删掉几个，还剩几个删不掉）。
    ///
    /// 删不掉的（正在被别的进程占用）继续留在清单里等下次；清单本身在清空后删除。
    /// </summary>
    public static (int Deleted, int Remaining) RunPendingCleanup(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return (0, 0);
        }

        lock (MarkerGate)
        {
            return RunPendingCleanupLocked(directory);
        }
    }

    // 安装器可以在自身退出前拉起主控。只重试首轮遇到占用的原文件，不在等待时持有清单锁。
    private readonly record struct RetryTarget(string Path, string InstallId);

    internal static async Task<(int Deleted, int Remaining)> RunPendingCleanupAsync(
        string directory, Func<TimeSpan, Task>? delay = null)
    {
        if (string.IsNullOrWhiteSpace(directory)) return (0, 0);
        delay ??= Task.Delay;
        Dictionary<RetryTarget, DateTime>? targets = null;
        var deleted = 0;
        for (var seconds = 1; ; seconds *= 2)
        {
            var retry = seconds <= 4 ? new Dictionary<RetryTarget, DateTime>() : null;
            (int Deleted, int Remaining) pass;
            lock (MarkerGate)
            {
                pass = RunPendingCleanupLocked(directory, targets, retry);
            }
            deleted += pass.Deleted;
            if (retry is not { Count: > 0 }) return (deleted, pass.Remaining);
            targets = retry;
            await delay(TimeSpan.FromSeconds(seconds)).ConfigureAwait(false);
        }
    }

    private static bool MayStillBeInUse(Exception error) => error is UnauthorizedAccessException ||
        error is IOException && (error.HResult == unchecked((int)0x80070020) ||  // ERROR_SHARING_VIOLATION
                                 error.HResult == unchecked((int)0x80070021));  // ERROR_LOCK_VIOLATION

    private static (int Deleted, int Remaining) RunPendingCleanupLocked(string directory,
        Dictionary<RetryTarget, DateTime>? targets = null, Dictionary<RetryTarget, DateTime>? retry = null)
    {
        var correlation = Guid.NewGuid().ToString("N");
        string folder;
        string markerPath;
        MarkerFile? marker;
        try
        {
            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            markerPath = Path.Combine(folder, MarkerFileName);
            marker = ReadMarker(markerPath);
        }
        catch (Exception error)
        {
            FailureLog.Write("update.cleanup-read-marker", error, correlation, level: FailureLog.Level.Warning);
            return (0, targets?.Count ?? 0);
        }
        if (marker is null) return (0, 0);
        var remaining = new List<string>();
        var remainingIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var deleted = 0;
        var rejected = 0;

        foreach (var path in marker.Paths)
        {
            if (string.IsNullOrWhiteSpace(path)) { rejected++; continue; }
            var id = marker.InstallIds.GetValueOrDefault(path) ?? correlation;
            var target = new RetryTarget(path, id);
            DateTime? lastWrite = null;
            try
            {
                var fullPath = ResolvePackagePath(folder, path);
                if (fullPath is null)
                {
                    rejected++;
                    continue;
                }

                if (targets is not null && !targets.ContainsKey(target))
                {
                    // 等待期间新增或重新登记的包留给下次启动。
                    remaining.Add(path);
                    remainingIds[path] = id;
                    continue;
                }
                if (targets is not null || retry is not null)
                {
                    lastWrite = File.GetLastWriteTimeUtc(fullPath);
                    if (targets is not null && targets[target] != lastWrite)
                    {
                        // 同名文件已变更或消失。旧登记不能延续到下一次启动。
                        FailureLog.Write("update.cleanup-target-changed", correlation: id, level: FailureLog.Level.Info);
                        continue;
                    }
                }

                // File.Delete succeeds if another process has already removed the package.
                File.Delete(fullPath);
                deleted++;
                FailureLog.Write("update.cleanup-package-processed", correlation: id, level: FailureLog.Level.Info);
            }
            catch (Exception error)
            {
                if (retry is not null && lastWrite is { } stamp && MayStillBeInUse(error))
                {
                    retry[target] = stamp;
                    if (targets is null)
                        FailureLog.Write("update.cleanup-retry-scheduled", error, id, level: FailureLog.Level.Info);
                }
                else
                {
                    FailureLog.Write("update.cleanup-delete-package", error, id, level: FailureLog.Level.Warning);
                }
                remaining.Add(path);
                remainingIds[path] = id;
            }
        }
        if (rejected > 0)
            FailureLog.Write("update.cleanup-invalid-entries", correlation: correlation, level: FailureLog.Level.Warning, observations: rejected);

        try
        {
            if (remaining.Count == 0)
            {
                File.Delete(markerPath);
            }
            else if (remaining.Count != marker.Paths.Count || remaining.Exists(path => !marker.InstallIds.ContainsKey(path)))
            {
                WriteMarker(markerPath, new MarkerFile { Paths = remaining, InstallIds = remainingIds }, correlation);
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("update.cleanup-save-remaining", error, correlation, level: FailureLog.Level.Warning);
        }

        return (deleted, remaining.Count);
    }

    /// <summary>
    /// 扫一遍目录，删掉超期的安装包与半成品（<c>*-setup.exe</c> / <c>*.zip</c> / <c>*.part</c>）。
    /// 只处理这一层的文件，不递归、不碰别的类型。返回删掉几个。
    /// </summary>
    /// <param name="directory">安装包目录。</param>
    /// <param name="days">多少天没动过算残留。</param>
    /// <param name="now">当前时间（注入是为了让冒烟能验边界，不传就是 <see cref="DateTime.UtcNow"/>）。</param>
    public static int SweepStale(string directory, int days = StaleDays, DateTime? now = null)
    {
        if (string.IsNullOrWhiteSpace(directory) || days < 0)
        {
            return 0;
        }

        var cutoff = (now ?? DateTime.UtcNow).AddDays(-days);
        var correlation = Guid.NewGuid().ToString("N");
        var deleted = 0;

        string[] files;
        try
        {
            files = Directory.GetFiles(directory);
        }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.update-package-cleanup.sweep-stale.ed165447", handledRoute: true);
            return 0;
        }
        catch (Exception error)
        {
            FailureLog.Write("update.cleanup-list-stale-packages", error, correlation, level: FailureLog.Level.Warning);
            return 0;
        }

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (string.Equals(name, MarkerFileName, StringComparison.OrdinalIgnoreCase) || !LooksLikeUpdateFile(name))
            {
                continue;
            }

            try
            {
                if (File.GetLastWriteTimeUtc(file) > cutoff)
                {
                    continue;
                }

                File.Delete(file);
                deleted++;
            }
            catch (Exception error)
            {
                FailureLog.Write("update.cleanup-delete-stale-package", error, correlation, level: FailureLog.Level.Warning);
            }
        }

        return deleted;
    }

    /// <summary>只看「更新包该长什么样」：安装包、绿色包、下载中的半成品。</summary>
    private static bool LooksLikeUpdateFile(string name) =>
        name.EndsWith("-setup.exe", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".part", StringComparison.OrdinalIgnoreCase);

    private static string? ResolvePackagePath(string directory, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        var fullPath = Path.GetFullPath(path);
        return string.Equals(Path.GetDirectoryName(fullPath), directory, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase) ? fullPath : null;
    }

    private static MarkerFile? ReadMarker(string markerPath)
    {
        try
        {
            var marker = JsonSerializer.Deserialize<MarkerFile>(File.ReadAllText(markerPath, Encoding.UTF8), JsonOptions);
            if (marker?.Paths is null || marker.InstallIds is null) throw new InvalidDataException("The pending update cleanup list is missing.");
            return marker;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.update-package-cleanup.read-marker.d63326d0", handledRoute: true);
            return null;
        }
    }

    private static bool WriteMarker(string path, MarkerFile marker, string correlation) =>
        ArtifactFileWriter.Publish(path, stream => JsonSerializer.Serialize(stream, marker, JsonOptions),
            "update.cleanup-marker", "json", correlation);
}
