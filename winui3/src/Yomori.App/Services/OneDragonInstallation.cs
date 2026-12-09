using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Yomori.Services;

internal static class OneDragonInstallation
{
    internal const string ProjectId = "zzz";
    internal const string RuntimeLauncher = "OneDragon-RuntimeLauncher.exe";
    internal const string SourceLauncher = "OneDragon-Launcher.exe";
    internal const string Installer = "OneDragon-Installer.exe";

    private static readonly string SourceEntryPath = Path.Combine("src", "zzz_od", "application", "zzz_application_launcher.py");

    internal static string? GetSourceRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var fullPath = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var suffix = Path.DirectorySeparatorChar + SourceEntryPath;
        return fullPath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? Path.TrimEndingDirectorySeparator(fullPath[..^SourceEntryPath.Length]) : null;
    }

    internal static bool IsSourceCheckout(string root) =>
        IsRegularFile(Path.Combine(root, "pyproject.toml"))
        && IsRegularFile(Path.Combine(root, "uv.lock"))
        && IsRegularFile(Path.Combine(root, SourceEntryPath));

    internal static IReadOnlyList<string> FindEntries(string root, bool includeSubdirectories, bool includeSource)
    {
        IEnumerable<string> directories = new[] { root };
        if (includeSubdirectories)
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = 2, // 目录枚举还会列出最深一层目录本身。
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            directories = directories.Concat(Directory.EnumerateDirectories(root, "*", options)
                .OrderBy(directory => directory, StringComparer.OrdinalIgnoreCase));
        }

        var entries = new List<string>();
        foreach (var directory in directories)
        {
            var count = entries.Count;
            var runtimeLauncher = Path.Combine(directory, RuntimeLauncher);
            var sourceLauncher = Path.Combine(directory, SourceLauncher);
            if (IsRegularFile(runtimeLauncher)) entries.Add(runtimeLauncher);
            if (IsRegularFile(sourceLauncher)) entries.Add(sourceLauncher);
            if (includeSource && entries.Count == count && IsSourceCheckout(directory))
                entries.Add(Path.Combine(directory, SourceEntryPath));
        }
        return entries;
    }

    private static bool IsRegularFile(string path) =>
        File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
}
