using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

internal static class ScriptPackageService
{
    internal sealed record Release(string Version, Package? Package, string? Failure = null);

    internal sealed record Package(string Version, string Name, string Url, string? Sha256 = null)
    {
        public bool IsArchive => Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                              || Name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase);
    }

    // Called only after the manual installation confirmation. Keep the existing executable checks,
    // shell execution behavior and diagnostic correlation in the same service boundary.
    internal static void OpenManualInstaller(string installerPath, string correlation)
    {
        if (!File.Exists(installerPath)) throw new FileNotFoundException("找不到已下载的安装包，文件可能已移动。");
        if (!IsWindowsExecutable(installerPath, correlation)) throw new IOException("安装包无法读取或格式无效。");
        using var process = Process.Start(new ProcessStartInfo(installerPath)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(installerPath)!,
        }) ?? throw new IOException("Windows 未返回脚本安装程序进程。");
        FailureLog.Write("script-package.installer-started", correlation: correlation, code: process.Id, level: FailureLog.Level.Info);
    }

    internal static bool IsSupportedEntry(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".exe" or ".cmd" or ".bat" or ".py";

    public static LaunchDownload? GetSource(LaunchProject project) =>
        project.Download is { AssetPatterns.Count: > 0 } source ? source : null;

    public static string? ReleaseRepository(LaunchProject project)
    {
        if (project.Download is { } source) return source.Repository;
        if (!Uri.TryCreate(project.Source, UriKind.Absolute, out var uri) || uri.Host != "github.com") return null;
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $"{parts[0]}/{parts[1]}" : null;
    }

    public static string DownloadPage(LaunchProject project, bool allowMirrorPage)
    {
        if (project.Id == OneDragonInstallation.ProjectId)
            return "https://cnb.cool/OneDragon-Anything/ZenlessZoneZero-OneDragon/-/releases";

        if (allowMirrorPage && project.Id.Equals("okgi", StringComparison.OrdinalIgnoreCase))
        {
            return "https://mirrorchyan.com/zh/projects?rid=okgi";
        }

        if (GetSource(project) is { } source)
        {
            return $"https://github.com/{source.Repository}/releases/latest";
        }

        return ReleaseRepository(project) is { } repository
            ? $"https://github.com/{repository}/releases" : project.Source;
    }

    public static async Task<Release?> GetLatestAsync(
        LaunchProject project, UpdateNetworkSettings network, CancellationToken cancellationToken, string? installedEntry = null,
        string? correlation = null)
    {
        var repository = ReleaseRepository(project);
        if (repository is null) return null;
        using var json = await UpdateService.GetLatestGitHubReleaseAsync(repository, network, cancellationToken, correlation)
            .ConfigureAwait(false);
        if (json is null)
        {
            return null;
        }

        return ReadRelease(project, json.RootElement, installedEntry);
    }

    internal static Release? ReadRelease(LaunchProject project, JsonElement release, string? installedEntry)
    {
        var version = release.GetProperty("tag_name").GetString() ?? string.Empty;
        if (version.Length == 0 || version.IndexOfAny(['/', '\\']) >= 0 || version.Any(char.IsControl)) return null;
        if (GetSource(project) is not { } source) return new Release(version, null);

        bool? requiresOneDragonRuntime = null;
        if (project.Id == OneDragonInstallation.ProjectId && installedEntry is not null)
        {
            var fileName = Path.GetFileName(installedEntry);
            if (string.Equals(fileName, OneDragonInstallation.RuntimeLauncher, StringComparison.OrdinalIgnoreCase))
                requiresOneDragonRuntime = true;
            else if (string.Equals(fileName, OneDragonInstallation.SourceLauncher, StringComparison.OrdinalIgnoreCase))
                requiresOneDragonRuntime = false;
            else
                return new Release(version, null);
        }

        foreach (var pattern in source.AssetPatterns)
        {
            Package? matched = null;
            foreach (var asset in release.GetProperty("assets").EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object || !asset.TryGetProperty("name", out var fileNameField)
                    || fileNameField.ValueKind != JsonValueKind.String || !asset.TryGetProperty("browser_download_url", out var urlField)
                    || urlField.ValueKind != JsonValueKind.String) continue;
                var name = fileNameField.GetString();
                var url = urlField.GetString();
                // v*-Full.zip 也能匹配 -WithRuntime-Full.zip，必须检查资产名本身。
                if (!string.IsNullOrEmpty(name) && Path.GetFileName(name) == name
                    && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                    && !name.EndsWith('.') && !name.EndsWith(' ')
                    && (requiresOneDragonRuntime is null ||
                        name.Contains("-WithRuntime", StringComparison.OrdinalIgnoreCase) == requiresOneDragonRuntime)
                    && AssetMatches(pattern, version, name)
                    && MatchesReleaseUrl(url, source.Repository, version, name))
                {
                    var digest = asset.TryGetProperty("digest", out var value) && value.ValueKind == JsonValueKind.String
                        && value.GetString() is { } declared && declared.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                        ? NormalizeSha256(declared[7..]) : null;
                    if (matched is not null) return new Release(version, null, "ambiguous_asset");
                    matched = new Package(version, name, url!, digest);
                }
            }
            if (matched is not null) return new Release(version, matched);
        }

        return new Release(version, null);
    }

    private static bool AssetMatches(string pattern, string version, string name) =>
        pattern.Contains("{tag}", StringComparison.Ordinal)
            ? name.Equals(pattern.Replace("{tag}", version, StringComparison.Ordinal), StringComparison.Ordinal)
            : System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true);

    private static bool MatchesReleaseUrl(string? url, string repository, string version, string name)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host != "github.com"
            || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || uri.Segments.Length != 7) return false;
        var prefix = $"/{repository}/releases/download/";
        return uri.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && Uri.UnescapeDataString(uri.Segments[5].TrimEnd('/')) == version
            && Uri.UnescapeDataString(uri.Segments[6]) == name;
    }

    internal static string? NormalizeSha256(string? hex) =>
        hex is { Length: 64 } && hex.All(Uri.IsHexDigit) ? hex.ToUpperInvariant() : null;

    internal static string? MirrorPackageName(LaunchProject project, string version, string verifiedPath)
    {
        // CDN 下载地址可能不带文件名。根据已校验的文件头选择现有安装流程。
        Span<byte> header = stackalloc byte[6];
        using var stream = File.OpenRead(verifiedPath);
        var bytesRead = stream.ReadAtLeast(header, header.Length, false);
        var signature = header[..bytesRead];
        var extension = signature switch
        {
            _ when signature.StartsWith(new byte[] { 0x50, 0x4b, 0x03, 0x04 }) => ".zip",
            _ when signature.SequenceEqual(new byte[] { 0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c }) => ".7z",
            _ when signature.StartsWith("MZ"u8) => ".exe",
            _ => null,
        };
        if (extension is null) return null;
        var suffix = new string(version.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.').Take(80).ToArray());
        return $"{project.Id}-{suffix}{extension}";
    }

    internal static string? FindSingleInstaller(LaunchProject project, string directory, string? correlation = null)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        if (Directory.EnumerateFiles(directory, "*", options).Take(2).ToArray() is not [var path]) return null;

        var name = Path.GetFileName(path);
        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        var isKnownInstaller = (project.Id == OneDragonInstallation.ProjectId
                && name.Equals(OneDragonInstallation.Installer, StringComparison.OrdinalIgnoreCase))
            || GetSource(project)?.AssetPatterns.Exists(pattern => pattern.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true)) == true;
        return isKnownInstaller && IsWindowsExecutable(path, correlation) ? path : null;
    }

    internal static bool IsWindowsExecutable(string path, string? correlation = null)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var image = new PEReader(stream);
            if (image.PEHeaders is { PEHeader: not null, IsExe: true, IsDll: false }) return true;
            FailureLog.Write("script-package.executable-header-invalid", correlation: correlation, level: FailureLog.Level.Warning);
            return false;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("script-package.read-executable-header", ex, correlation, level: FailureLog.Level.Warning);
            return false;
        }
    }

    public static IReadOnlyList<string> FindEntries(LaunchProject project, string directory, bool includeSubdirectories,
        bool includeOneDragonSource = false, LaunchPresetLibrary? library = null)
    {
        if (project.Id == OneDragonInstallation.ProjectId)
        {
            return OneDragonInstallation.FindEntries(directory, includeSubdirectories, includeOneDragonSource);
        }

        var frontend = LaunchPresetResolver.FindFrontend(library ?? LaunchPresetStore.Library, project.Frontend);
        var names = project.Entries.Concat(frontend?.Entries ?? Enumerable.Empty<string>())
            .Where(IsSupportedEntry)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // 三月七启动器用于打开配置界面，CLI 由 Assistant.exe 接收。
        if (project.Id == "m7a")
        {
            names.RemoveAll(name => name.Equals("March7th Launcher.exe", StringComparison.OrdinalIgnoreCase));
        }

        var direct = names.Select(name => Path.Combine(directory, name))
            .Where(path => File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)).ToList();
        if (direct.Count > 0 || !includeSubdirectories || names.Count == 0)
        {
            return direct;
        }

        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 3,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        var entryNames = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var matches = Directory.EnumerateFiles(directory, "*", enumeration)
            .Where(path => entryNames.Contains(Path.GetFileName(path)))
            .ToLookup(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
        return names.SelectMany(name => matches[name]).ToList();
    }

    // 先在暂存目录解压并检查入口，再安装新脚本或覆盖已有版本。
    public static async Task<IReadOnlyList<string>> ExtractAsync(
        LaunchProject project, Package package, string archive, string destination, CancellationToken cancellationToken,
        bool writeVersionMarker = true, LaunchPresetLibrary? library = null, string? correlation = null)
    {
        if (package.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            await Task.Run(() => ZipFile.ExtractToDirectory(archive, destination), cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            var tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
            if (!File.Exists(tar))
            {
                throw new IOException("此 Windows 版本缺少 tar.exe，请手动解压下载包并选择脚本目录。");
            }

            Directory.CreateDirectory(destination);
            var startInfo = new ProcessStartInfo(tar)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };
            foreach (var argument in new[] { "-xf", archive, "-C", destination })
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = Process.Start(startInfo) ?? throw new IOException("无法启动 Windows 解压工具。");
            var stderr = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.script-package-service.extract-async.609966f3", handledRoute: true);
                try
                {
                    if (!process.HasExited) process.Kill();
                    await process.WaitForExitAsync().ConfigureAwait(false);
                    await stderr.ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    FailureLog.Write("script-package.cancel-extractor", error, correlation);
                    throw;
                }
                throw;
            }

            if (process.ExitCode != 0)
            {
                FailureLog.Write("script-package.extractor-nonzero-exit", correlation: correlation, code: process.ExitCode);
                throw new IOException($"解压失败：{(await stderr.ConfigureAwait(false)).Trim()}");
            }
            try { await stderr.ConfigureAwait(false); }
            catch (Exception error) { FailureLog.Write("script-package.read-extractor-stderr", error, correlation, level: FailureLog.Level.Warning); }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var entries = FindEntries(project, destination, includeSubdirectories: true, library: library);
        if (writeVersionMarker && entries.Count > 0)
        {
            await File.WriteAllLinesAsync(Path.Combine(destination, ScriptInstalledVersion.Marker), new[] { project.Id, package.Version }, cancellationToken)
                .ConfigureAwait(false);
        }
        return entries;
    }

    internal sealed class UpdateRollbackException(string message, Exception innerException)
        : IOException(message, innerException) { }

    public static string InstalledEntryPath(string scriptPath)
    {
        var path = Environment.ExpandEnvironmentVariables(scriptPath.Trim().Trim('"'));
        if (!Path.IsPathFullyQualified(path) || Path.GetDirectoryName(Path.GetFullPath(path)) is not { } folder)
            throw new IOException("无法确定现有脚本目录，请检查已配置的启动路径。");

        for (DirectoryInfo? directory = new(folder); directory is not null; directory = directory.Parent)
        {
            if (UpdateAttributes(directory.FullName) is not { } attributes || !attributes.HasFlag(FileAttributes.Directory))
                throw new DirectoryNotFoundException($"找不到脚本目录：{directory.FullName}");
        }

        return Path.GetFullPath(path);
    }

    internal static string UpdateArchiveRoot(string extracted, CancellationToken cancellationToken)
    {
        // 发布包可能多套了一层目录（例如 March7thAssistant_full）。只去掉单一外层，保留包内其他文件。
        var archiveRoot = extracted;
        while (Directory.GetFileSystemEntries(archiveRoot) is [var wrapper]
               && UpdateAttributes(wrapper) is { } wrapperAttributes && wrapperAttributes.HasFlag(FileAttributes.Directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            archiveRoot = wrapper;
        }

        return archiveRoot;
    }

    public static void ApplyArchiveUpdate(LaunchProject project, Package package, string extracted, string installedEntry,
        string stage, CancellationToken cancellationToken, string? correlation = null)
    {
        installedEntry = InstalledEntryPath(installedEntry);
        if (UpdateAttributes(installedEntry) is not { } installedAttributes || installedAttributes.HasFlag(FileAttributes.Directory))
            throw new FileNotFoundException("找不到已配置的脚本启动文件。", installedEntry);

        var archiveRoot = UpdateArchiveRoot(extracted, cancellationToken);

        var files = new List<string>();
        var directories = new List<string>();
        var pending = new Stack<string>();
        pending.Push(archiveRoot);
        while (pending.TryPop(out var sourceDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var item in Directory.EnumerateFileSystemEntries(sourceDirectory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (UpdateAttributes(item) is not { } attributes)
                    throw new IOException($"解压文件已丢失：{item}");
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    directories.Add(item);
                    pending.Push(item);
                }
                else if (!Path.GetFileName(item).Equals(ScriptInstalledVersion.Marker, StringComparison.OrdinalIgnoreCase))
                {
                    files.Add(item);
                }
            }
        }

        // 用包内启动文件的相对路径反推安装根目录。路径不唯一时不覆盖。
        var installRoots = files.Where(file => Path.GetFileName(file).Equals(Path.GetFileName(installedEntry), StringComparison.OrdinalIgnoreCase))
            .Select(file => Path.GetRelativePath(archiveRoot, file))
            .Where(relative => installedEntry.EndsWith(Path.DirectorySeparatorChar + relative, StringComparison.OrdinalIgnoreCase))
            .Select(relative => installedEntry[..^relative.Length])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (installRoots.Count != 1 || Path.TrimEndingDirectorySeparator(installRoots[0]) == Path.GetPathRoot(installRoots[0]))
            throw new IOException("新版启动文件无法唯一对应现有路径，请手动处理下载包。");
        var installRoot = installRoots[0];

        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newDirectories = new List<string>();
        foreach (var directory in directories)
        {
            var target = Path.Combine(installRoot, Path.GetRelativePath(archiveRoot, directory));
            if (!targets.Add(target) || UpdateAttributes(target) is { } attributes && !attributes.HasFlag(FileAttributes.Directory))
                throw new IOException($"更新目录发生冲突：{target}");
            if (!Directory.Exists(target)) newDirectories.Add(target);
        }

        var versionFile = Path.Combine(stage, "updated-version");
        File.WriteAllLines(versionFile, new[] { project.Id, package.Version });
        var replacements = files.Select(file => (Source: file, Target: Path.Combine(installRoot, Path.GetRelativePath(archiveRoot, file))))
            .Append((Source: versionFile, Target: Path.Combine(Path.GetDirectoryName(installedEntry)!, ScriptInstalledVersion.Marker)))
            .ToList();
        foreach (var (_, target) in replacements)
        {
            if (!targets.Add(target) || UpdateAttributes(target) is { } attributes && attributes.HasFlag(FileAttributes.Directory))
                throw new IOException($"更新文件发生冲突：{target}");
        }

        var backupFolder = Path.Combine(stage, "backup");
        Directory.CreateDirectory(backupFolder);
        var applied = new Stack<(string Source, string Target, string? Backup)>();
        var created = new Stack<string>();
        try
        {
            foreach (var directory in newDirectories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Directory.CreateDirectory(directory);
                created.Push(directory);
            }

            foreach (var (source, target) in replacements)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(target))
                {
                    var backup = Path.Combine(backupFolder, Path.GetRelativePath(installRoot, target));
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    applied.Push((source, target, backup));
                    File.Replace(source, target, backup, ignoreMetadataErrors: false);
                }
                else
                {
                    File.Move(source, target);
                    applied.Push((source, target, null));
                }
            }
        }
        catch (Exception updateError)
        {
            var canceled = updateError is OperationCanceledException && cancellationToken.IsCancellationRequested;
            FailureLog.Write("script-package.replace-installation", updateError, correlation,
                level: canceled ? FailureLog.Level.Info : FailureLog.Level.Error);
            var rollbackErrors = new List<Exception>();
            foreach (var (source, target, backup) in applied)
            {
                try
                {
                    if (backup is null) File.Delete(target);
                    else if (UpdateAttributes(backup) is not null) File.Move(backup, target, overwrite: true);
                    else if (UpdateAttributes(source) is null || UpdateAttributes(target) is null)
                        throw new IOException("原文件的备份缺失，无法确认覆盖是否已还原。");
                }
                catch (Exception error)
                {
                    FailureLog.Write("script-package.rollback-file", error, correlation);
                    rollbackErrors.Add(error);
                }
            }
            foreach (var directory in created)
            {
                try { Directory.Delete(directory); }
                catch (Exception error)
                {
                    FailureLog.Write("script-package.rollback-directory", error, correlation);
                    rollbackErrors.Add(error);
                }
            }

            if (rollbackErrors.Count > 0)
                throw new UpdateRollbackException($"更新失败且部分文件未能恢复。备份目录：{backupFolder}\n{updateError.Message}",
                    new AggregateException(rollbackErrors.Prepend(updateError)));
            if (applied.Count + created.Count > 0)
                FailureLog.Write("script-package.rollback-completed", correlation: correlation, level: FailureLog.Level.Info,
                    observations: applied.Count + created.Count);
            throw;
        }
    }

    private static FileAttributes? UpdateAttributes(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"更新路径包含链接或目录联接：{path}");
            return attributes;
        }
        catch (FileNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.script-package-service.update-attributes.92758891", handledRoute: true);
            return null;
        }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.script-package-service.update-attributes.0ac0de2a", handledRoute: true);
            return null;
        }
    }
}
