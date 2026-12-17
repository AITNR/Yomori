using System.Security.Cryptography;

namespace Yomori.Services;

internal sealed record ScriptSettingSnapshot(string Root, string RelativePath, ScriptSettingDocument Document,
    IReadOnlyList<ScriptSettingField> Fields, string Adapter, IReadOnlyList<ScriptDefinitionStamp>? Definitions = null, string? DefinitionRoot = null, bool HasBackup = false);

internal sealed record ScriptDefinitionStamp(string RelativePath, byte[] Hash, int ByteLength);

internal static class ScriptSettingFiles
{
    internal const string BackupSuffix = ".yomori-settings.bak";
    private static readonly object CommitGate = new();
    private static readonly StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;

    internal static string? LocalPath(string? path, bool directory)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
                || path.Length < 3 || path.AsSpan(2).Contains(':')) return null;
            var full = Path.GetFullPath(path);
            var volumeRoot = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(volumeRoot) || new DriveInfo(volumeRoot).DriveType is not (DriveType.Fixed or DriveType.Removable))
                return null;
            if (directory) full = Path.TrimEndingDirectorySeparator(full);
            if (directory ? !Directory.Exists(full) : !File.Exists(full)) return null;
            for (string? p = full; p is not null; p = Path.GetDirectoryName(p))
            {
                var attributes = File.GetAttributes(p);
                if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Device)) return null;
                if (p == full && attributes.HasFlag(FileAttributes.Directory) != directory) return null;
            }
            return full;
        }
        catch (Exception e) when (IsFileError(e))
        {
            if (e is not (FileNotFoundException or DirectoryNotFoundException))
                FailureLog.Write("script-settings.local-path-unavailable", level: FailureLog.Level.Warning);
            return null;
        }
    }

    private static string? Within(string root, string relative)
    {
        if (string.IsNullOrEmpty(relative) || relative.Length > 320 || Path.IsPathRooted(relative)) return null;
        var segments = relative.Split(['/', '\\']);
        if (segments.Any(s => s is "" or "." or ".." || s[^1] is '.' or ' '
            || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) return null;
        var full = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));
        return full.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, PathComparison)
            ? full : null;
    }

    internal static string? Existing(string root, string relative, bool directory = false)
    {
        try
        {
            return Within(root, relative) is { } full ? LocalPath(full, directory) : null;
        }
        catch (Exception e) when (IsFileError(e))
        {
            FailureLog.Write("script-settings.relative-path-invalid", level: FailureLog.Level.Warning);
            return null;
        }
    }

    internal static bool EditablePath(string relative)
    {
        if (!ScriptSettingDocument.Supports(Path.GetExtension(relative))) return false;
        var name = Path.GetFileName(relative);
        var segments = relative.Split(['/', '\\']);
        return !name.Equals("interface.json", PathComparison) && !name.Equals("interface.jsonc", PathComparison)
            && !name.EndsWith(".deps.json", PathComparison) && !name.EndsWith(".runtimeconfig.json", PathComparison)
            && !name.EndsWith(".schema.json", PathComparison) && !name.Contains(".sample.", PathComparison)
            && !name.Contains(".example.", PathComparison) && !name.Contains(".template.", PathComparison)
            && !name.Contains(".backup.", PathComparison) && !name.StartsWith("template.", PathComparison)
            && !segments.Any(s => s.StartsWith('.') || s.Contains("backup", PathComparison) || s.Equals("debug", PathComparison) ||
                s.Equals("logs", PathComparison) || s.Equals("resource", PathComparison) ||
                s.Equals("resources", PathComparison) || s.Equals("assets", PathComparison) ||
                s.Equals("pipeline", PathComparison) || s.Equals("cache", PathComparison) ||
                s.Equals("locales", PathComparison) || s.Equals("secrets", PathComparison) ||
                s.Equals("credentials", PathComparison) || s.Equals("plugins", PathComparison))
            && !ScriptSettingDocument.Protected(Path.GetFileNameWithoutExtension(relative));
    }

    internal static byte[] Read(string root, string relative, int limit = ScriptSettingDocument.MaxBytes)
    {
        var path = Existing(root, relative) ?? throw InvalidTarget();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = stream.Length;
        if (length <= 0 || length > limit) throw new InvalidDataException("配置文件大小超出上限，或文件为空。");
        var result = new byte[checked((int)length)];
        stream.ReadExactly(result);
        if (stream.ReadByte() != -1) throw Conflict();
        return result;
    }

    internal static bool HasBackup(string root, string relative) => Existing(root, relative + BackupSuffix) is not null;

    internal static void Save(ScriptSettingSnapshot snapshot, IReadOnlyDictionary<string, string> edits, bool restore = false)
    {
        if (!EditablePath(snapshot.RelativePath)) throw InvalidTarget();
        var desired = restore
            ? Read(snapshot.Root, snapshot.RelativePath + BackupSuffix)
            : snapshot.Document.Apply(snapshot.Fields, edits);
        // Verify an earlier-format backup before restoring, never restore a modified/binary/redirected backup.
        if (restore) _ = ScriptSettingDocument.Parse(desired, Path.GetExtension(snapshot.RelativePath));
        lock (CommitGate)
        {
            foreach (var file in snapshot.Definitions ?? [])
            {
                if (!SameDefinition(snapshot.DefinitionRoot ?? snapshot.Root, file)) throw new InvalidOperationException(
                    "脚本的选项定义在编辑期间已更新。请重新读取，不覆盖这次升级。");
            }
            var original = Read(snapshot.Root, snapshot.RelativePath);
            if (!HashEquals(original, snapshot.Document.Digest)) throw Conflict();
            Replace(snapshot.Root, snapshot.RelativePath, original, desired);
            if (!HashEquals(Read(snapshot.Root, snapshot.RelativePath), SHA256.HashData(desired)))
                throw new InvalidOperationException("配置写入后又发生变化，无法确认最终内容。请重新读取。");
        }
    }

    private static void Replace(string root, string relative, byte[] original, byte[] desired)
    {
        var target = Existing(root, relative) ?? throw InvalidTarget();
        var backup = Within(root, relative + BackupSuffix) ?? throw InvalidTarget();
        var parent = Path.GetDirectoryName(target)!;
        var temp = Path.Combine(parent, $".yomori-settings-{Guid.NewGuid():N}.tmp");
        try
        {
            CheckBackup(root, relative, backup);
            WriteNew(temp, desired);
            if (Existing(root, relative) is not { } current || !current.Equals(target, PathComparison)) throw InvalidTarget();
            if (!HashEquals(Read(root, relative), SHA256.HashData(original))) throw Conflict();
            CheckBackup(root, relative, backup);
            try { File.Replace(temp, target, backup, ignoreMetadataErrors: false); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is (1 or 50) && IsFat(target))
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.script-settings.fat-replace-fallback", handledRoute: true);
                // ReplaceFile can be explicitly unsupported on FAT-family volumes, which have no
                // per-file ACLs to preserve. Do not use the fallback on NTFS or after ambiguous errors.
                var tempBackup = Path.Combine(parent, $".yomori-settings-{Guid.NewGuid():N}.tmp");
                try
                {
                    WriteNew(tempBackup, original);
                    if (Existing(root, relative) is null || !HashEquals(Read(root, relative), SHA256.HashData(original)))
                        throw Conflict();
                    CheckBackup(root, relative, backup);
                    File.Move(tempBackup, backup, overwrite: true);
                    File.Move(temp, target, overwrite: true);
                }
                finally { TryDeleteTemp(tempBackup); }
            }
        }
        finally { TryDeleteTemp(temp); }
    }

    private static void CheckBackup(string root, string relative, string full)
    {
        try
        {
            _ = File.GetAttributes(full);
            if (Existing(root, relative + BackupSuffix) is null) throw InvalidTarget();
        }
        catch (FileNotFoundException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.script-settings.first-save-no-backup", handledRoute: true);
        }
    }

    private static void WriteNew(string path, byte[] data)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(data);
        file.Flush(flushToDisk: true);
    }

    private static bool IsFat(string file) => new DriveInfo(Path.GetPathRoot(file)!).DriveFormat.ToUpperInvariant() is
        "FAT" or "FAT32" or "EXFAT";

    private static bool SameDefinition(string root, ScriptDefinitionStamp stamp)
    {
        if (Existing(root, stamp.RelativePath) is not { } path) return false;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return stream.Length == stamp.ByteLength &&
            CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream), stamp.Hash);
    }

    private static bool HashEquals(byte[] payload, byte[] expected) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(payload), expected);

    private static void TryDeleteTemp(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("script-settings.temp-cleanup-failed", level: FailureLog.Level.Warning);
        }
    }

    private static InvalidOperationException Conflict() => new("配置已被脚本或其他窗口修改。请重新读取后再保存，未覆盖原文件。");
    private static InvalidDataException InvalidTarget() => new("此路径不在所选安装的安全范围内，或文件已不可用。");
    internal static bool IsFileError(Exception e) => e is ArgumentException or IOException or UnauthorizedAccessException or
        NotSupportedException or System.Security.SecurityException;
}
