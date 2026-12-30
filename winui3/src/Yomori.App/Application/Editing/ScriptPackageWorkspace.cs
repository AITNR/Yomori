using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;
using Yomori.Services;
using Package = Yomori.Services.ScriptPackageService.Package;

namespace Yomori.UseCases.Editing;

/// <summary>
/// Owns one explicitly requested UI package transfer's adjacent staging directory.
/// UI owns the picker, confirmation, progress and the decision to use a returned entry.
/// A package is never installed/launched here; only the original package service handles
/// archive verification, extraction and an explicitly confirmed update.
/// </summary>
internal sealed class ScriptPackageWorkspace
{
    private readonly string _folder;
    private readonly string _stage;
    private readonly string _correlation;
    private readonly string _ownerMarker;
    private readonly string _ownerNonce;
    private readonly ScriptWorkspaceFiles _files;
    internal string? DownloadPath { get; private set; }
    internal bool KeepWorkspace { get; set; }
    private string Extracted => Path.Combine(_stage, "extracted");

    private ScriptPackageWorkspace(string folder, string stage, string correlation, string marker, string nonce,
        ScriptWorkspaceFiles files)
    {
        _folder = folder;
        _stage = stage;
        _correlation = correlation;
        _ownerMarker = marker;
        _ownerNonce = nonce;
        _files = files;
    }

    internal static ScriptPackageWorkspace Create(string chosenFolder, string correlation, ScriptWorkspaceFiles? files = null)
    {
        if (!Guid.TryParseExact(correlation, "N", out _) || !Path.IsPathFullyQualified(chosenFolder))
            throw new IOException("脚本下载临时目录无效。");
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(chosenFolder));
        var stage = Path.GetFullPath(Path.Combine(folder, ".yomori-script-" + Guid.NewGuid().ToString("N")));
        RequireDirectChild(folder, stage);
        RequireOrdinaryDirectory(folder);
        // No cleanup ownership if creation fails or an existing directory is found.
        if (File.Exists(stage) || Directory.Exists(stage))
            throw new IOException("脚本下载临时目录已存在。");
        Directory.CreateDirectory(stage);
        RequireOrdinaryDirectory(stage);
        // CreateDirectory is not compare-and-swap. A collision, unexpected entry or
        // unconfirmed marker must leave the directory alone, never request recursive deletion.
        using (var entries = Directory.EnumerateFileSystemEntries(stage).GetEnumerator())
            if (entries.MoveNext()) throw new IOException("脚本下载临时目录已包含其他文件。");
        var nonce = Guid.NewGuid().ToString("N");
        var marker = Path.Combine(stage, ".yomori-owner-" + nonce);
        using (var owner = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var bytes = Encoding.UTF8.GetBytes(nonce);
            owner.Write(bytes, 0, bytes.Length);
            owner.Flush(flushToDisk: true);
        }
        var workspace = new ScriptPackageWorkspace(folder, stage, correlation, marker, nonce, files ?? ScriptWorkspaceFiles.Local);
        workspace.RequireOwnership();
        return workspace;
    }

    internal string PrepareDownload(Package package)
    {
        RequireOwnership();
        DownloadPath = Path.Combine(_stage, FileName(package.Name));
        return DownloadPath;
    }

    internal string? IdentifyMirrorPackage(LaunchProject project, string version)
    {
        var download = RequireDownload();
        var name = ScriptPackageService.MirrorPackageName(project, version, download);
        if (name is null)
        {
            DownloadPath = null;
            return null;
        }
        var namedDownload = Path.Combine(_stage, FileName(name));
        _files.MoveFile(download, namedDownload);
        DownloadPath = namedDownload;
        return name;
    }

    internal bool IsInstaller(Package package) =>
        package.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
        ScriptPackageService.IsWindowsExecutable(RequireDownload(), _correlation);

    internal string PublishDownloadedInstaller(Package package, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = AvailableDownloadPath(_folder, package.Name);
        _files.MoveFile(RequireDownload(), target);
        DownloadPath = null;
        return target;
    }

    internal Task<IReadOnlyList<string>> ExtractAsync(LaunchProject project, Package package,
        LaunchPresetLibrary library, bool writeVersionMarker, CancellationToken cancellationToken) =>
        ScriptPackageService.ExtractAsync(project, package, RequireDownload(), Extracted, cancellationToken,
            writeVersionMarker: writeVersionMarker, library: library, correlation: _correlation);

    internal Task<string?> FindSingleInstallerAsync(LaunchProject project, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            RequireOwnership();
            return ScriptPackageService.FindSingleInstaller(project, Extracted, _correlation);
        }, cancellationToken);

    internal string PublishExtractedInstaller(string installer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireExtractedEntry(installer);
        var target = AvailableDownloadPath(_folder, Path.GetFileName(installer));
        _files.MoveFile(installer, target);
        return target;
    }

    internal Task ApplyArchiveUpdateAsync(LaunchProject project, Package package, string installedEntry,
        CancellationToken cancellationToken) => Task.Run(() =>
        {
            RequireOwnership();
            ScriptPackageService.ApplyArchiveUpdate(project, package, Extracted, installedEntry,
                _stage, cancellationToken, _correlation);
        }, cancellationToken);

    internal string PublishOneDragonBundle(Package package, string entry, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bundle = Path.GetDirectoryName(RequireExtractedEntry(entry))!;
        if (!File.Exists(Path.Combine(bundle, OneDragonInstallation.Installer)))
            throw new IOException("源码启动器包缺少安装器，请从发布页下载完整安装包。");
        var destination = AvailableDownloadPath(_folder, Path.GetFileNameWithoutExtension(package.Name));
        var installFolder = Path.Combine(destination, Path.GetRelativePath(Extracted, bundle));
        _files.MoveDirectory(Extracted, destination);
        return installFolder;
    }

    // A chosen entry is a candidate returned by the verified extractor. This path is
    // rechecked against the workspace before moving an entire archive into the selected folder.
    internal string PublishChosenEntry(Package package, string entry, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = RequireExtractedEntry(entry);
        if (!File.Exists(path)) throw new IOException($"找不到启动文件：{path}");
        var destination = AvailableDownloadPath(_folder, Path.GetFileNameWithoutExtension(package.Name));
        var relativeEntry = Path.GetRelativePath(Extracted, path);
        _files.MoveDirectory(Extracted, destination);
        return Path.Combine(destination, relativeEntry);
    }

    internal string ExtractedDirectoryForPicker => Extracted;
    internal bool HasDownload => DownloadPath is { } path && File.Exists(path);

    internal string PreserveFailedDownload()
    {
        var download = RequireDownload();
        var target = AvailableDownloadPath(_folder, Path.GetFileName(download));
        _files.MoveFile(download, target);
        DownloadPath = null;
        return target;
    }

    internal Task CleanupAsync() => KeepWorkspace ? Task.CompletedTask : Task.Run(() =>
    {
        // This conservative marker plus unique adjacent name prevents accidental
        // ownership reuse; it is not a handle-based CAS against a malicious actor.
        // Missing/changed/reparse state throws and the UI reports the preserved directory.
        RequireOwnership();
        _files.DeleteTree(_stage);
    });

    private void RequireOwnership()
    {
        RequireDirectChild(_folder, _stage);
        RequireOrdinaryDirectory(_folder);
        RequireOrdinaryDirectory(_stage);
        RequireDirectChild(_stage, _ownerMarker);
        var attributes = File.GetAttributes(_ownerMarker);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("脚本下载临时目录所有权无法确认。");
        using var owner = new FileStream(_ownerMarker, FileMode.Open, FileAccess.Read, FileShare.Read);
        var bytes = Encoding.UTF8.GetBytes(_ownerNonce);
        if (owner.Length != bytes.Length) throw new IOException("脚本下载临时目录所有权无法确认。");
        var actual = new byte[bytes.Length];
        owner.ReadExactly(actual);
        if (!actual.AsSpan().SequenceEqual(bytes)) throw new IOException("脚本下载临时目录所有权无法确认。");
    }

    private static void RequireDirectChild(string parent, string child)
    {
        var fullParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        var fullChild = Path.GetFullPath(child);
        if (!string.Equals(Path.GetDirectoryName(fullChild), fullParent, StringComparison.OrdinalIgnoreCase))
            throw new IOException("脚本下载临时路径不在所选目录中。");
    }

    private static void RequireOrdinaryDirectory(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("脚本下载临时目录不是普通目录。");
    }

    private string RequireDownload()
    {
        RequireOwnership();
        return DownloadPath ?? throw new IOException("脚本下载包尚未就绪。");
    }

    private string RequireExtractedEntry(string entry)
    {
        RequireOwnership();
        RequireOrdinaryDirectory(Extracted);
        var root = Path.GetFullPath(Extracted).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var path = Path.GetFullPath(entry);
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("脚本启动文件不在解压目录中。");
        return path;
    }

    private static string FileName(string name)
    {
        if (name.Length == 0 || Path.GetFileName(name) != name || name is "." or "..")
            throw new IOException("脚本下载包文件名无效。");
        return name;
    }

    private static string AvailableDownloadPath(string folder, string name)
    {
        name = FileName(name);
        var target = Path.Combine(folder, name);
        if (File.Exists(target) || Directory.Exists(target))
            target = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)}-{Guid.NewGuid():N}{Path.GetExtension(name)}");
        return target;
    }
}
