using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Linq;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

internal sealed class MasCommunityRecord
{
    internal int Schema { get; set; } = 1;
    internal string Package { get; set; } = string.Empty;
    internal string Version { get; set; } = string.Empty;
    internal string DisplayName { get; set; } = string.Empty;
    internal string Description { get; set; } = string.Empty;
    internal string Module { get; set; } = string.Empty;
    internal string Entry { get; set; } = string.Empty;
    internal string ImportRoot { get; set; } = ".";
    internal string WheelHash { get; set; } = string.Empty;
    internal long WheelBytes { get; set; }
    internal string WheelUrl { get; set; } = string.Empty;
    internal string Source { get; set; } = string.Empty;
    internal string Repository { get; set; } = string.Empty;
    internal string Homepage { get; set; } = string.Empty;
    internal string License { get; set; } = string.Empty;
    internal string Author { get; set; } = string.Empty;
    internal string RequiresBackend { get; set; } = string.Empty;
    internal string RequiresApi { get; set; } = string.Empty;
    internal string[] RequiresDist { get; set; } = Array.Empty<string>();
    internal string ScriptType { get; set; } = string.Empty;
    internal string RuntimeHash { get; set; } = string.Empty;
    internal string EnvId { get; set; } = string.Empty;
    internal string PluginTree { get; set; } = string.Empty;
    internal string EnvTree { get; set; } = string.Empty;
    internal string InstalledAt { get; set; } = string.Empty;
    internal string SchemaError { get; set; } = string.Empty;
    internal JsonObject? Editor { get; set; }
    internal JsonArray ServicePlugins { get; set; } = new();

    internal string PluginDirectory => Path.Combine(MasCommunity.Root, "plugins", Package, WheelHash);
    internal string EnvDirectory => Path.Combine(MasCommunity.Root, "envs", EnvId);
    internal string SitePackages => Path.Combine(EnvDirectory, "site-packages");
    internal string RegistryPath => Path.Combine(MasCommunity.RegistryRoot, "packages", Package, WheelHash + ".json");

    internal JsonObject ToJson()
    {
        var array = new JsonArray();
        foreach (var item in RequiresDist) array.Add(item);
        return new JsonObject
        {
            ["schema"] = Schema,
            ["package"] = Package,
            ["version"] = Version,
            ["display_name"] = DisplayName,
            ["description"] = Description,
            ["module"] = Module,
            ["entry"] = Entry,
            ["import_root"] = ImportRoot,
            ["wheel_hash"] = WheelHash,
            ["wheel_bytes"] = WheelBytes,
            ["wheel_url"] = WheelUrl,
            ["source"] = Source,
            ["repository"] = Repository,
            ["homepage"] = Homepage,
            ["license"] = License,
            ["author"] = Author,
            ["requires_backend"] = RequiresBackend,
            ["requires_api"] = RequiresApi,
            ["requires_dist"] = array,
            ["script_type"] = ScriptType,
            ["runtime_hash"] = RuntimeHash,
            ["env_id"] = EnvId,
            ["plugin_tree"] = PluginTree,
            ["env_tree"] = EnvTree,
            ["installed_at"] = InstalledAt,
            ["schema_error"] = SchemaError,
            ["editor"] = Editor?.DeepClone(),
            ["service_plugins"] = ServicePlugins.DeepClone(),
        };
    }
}

/// <summary>
/// Local community plugin store. This is deliberately separate from the trusted
/// MAS component root, embedded manifest and admin policy. It only manages files
/// below MAS-Community and local community state directories.
/// </summary>
internal static partial class MasCommunity
{
    internal const string ReferencePrefix = "community:";
    private const long MaxRegistryBytes = 1024 * 1024;
    private const int MaxTreeFiles = 20_000;
    private const int MaxTreeSealBytes = 16 * 1024 * 1024;
    private const int MaxServicePlugins = 64;
    private const int MaxServiceConfigBytes = 512 * 1024;
    private static readonly SemaphoreSlim RegistryGate = new(1, 1);
    private static readonly System.Text.RegularExpressions.Regex ModulePattern = new(
        @"^[a-z_][a-z0-9_]{0,63}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex PackagePattern = new(
        @"^[a-z0-9](?:[a-z0-9-]{0,158}[a-z0-9])?$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static string _root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Yomori.Components", "MAS-Community");

    internal static string Root
    {
        get => Volatile.Read(ref _root);
        set
        {
            if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value))
                throw new ArgumentException("社区插件根目录必须是绝对路径", nameof(value));
            Volatile.Write(ref _root, Path.GetFullPath(value));
        }
    }

    internal static string LocalRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "MAS", "community");
    internal static string StateRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "MAS", "community-state");
    internal static string RegistryRoot => Path.Combine(Root, "registry");

    internal static string NormalizePackageName(string? value)
    {
        var text = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (text.Length == 0 || text.Length > 160 || text.Any(char.IsControl))
            throw new InvalidDataException("社区插件包名无效。");
        text = System.Text.RegularExpressions.Regex.Replace(text, "[-_.]+", "-");
        if (text.Length > 160 || !PackagePattern.IsMatch(text))
            throw new InvalidDataException("社区插件包名无效。");
        return text;
    }

    internal static bool TryGetReferencePackage(string? plugin, out string package)
    {
        package = string.Empty;
        var text = (plugin ?? string.Empty).Trim();
        if (!text.StartsWith(ReferencePrefix, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            package = NormalizePackageName(text[ReferencePrefix.Length..]);
            return package.Length > 0;
        }
        catch (InvalidDataException error)
        {
            FailureLog.Write("mas.community.reference", error, level: FailureLog.Level.Info);
            return false;
        }
    }

    internal static bool IsReference(string? plugin) =>
        (plugin ?? string.Empty).Trim().StartsWith(ReferencePrefix, StringComparison.OrdinalIgnoreCase);

    internal static string Reference(string package) => ReferencePrefix + NormalizePackageName(package);

    internal static bool IsHash(string? value) =>
        value is { Length: 64 } && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsModule(string value) => ModulePattern.IsMatch(value);

    private static bool IsSafeRelativePath(string relative)
    {
        if (string.IsNullOrEmpty(relative) || relative.Length > 1024 || relative.Contains('\\') ||
            relative.Contains(':') || relative.Any(ch => char.IsControl(ch)))
            return false;
        foreach (var part in relative.Split('/'))
        {
            if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' '))
                return false;
            if (IsWindowsDeviceName(part)) return false;
        }
        return true;
    }

    private static bool IsWindowsDeviceName(string segment)
    {
        var stem = segment.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL") return true;
        if (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                                 stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            stem[3] is >= '1' and <= '9')
            return true;
        return false;
    }

    private static bool IsRootManagement(string relative) =>
        relative is ".ready" or ".files" or ".component.json";

    internal static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            FailureLog.Write("mas.community.reparse", error, level: FailureLog.Level.Info);
            return true;
        }
    }

    internal static string HashFile(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
    }

    private static byte[] ReadBounded(string path, int limit)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.SequentialScan);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        while (true)
        {
            var read = input.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            if (output.Length + read > limit) throw new InvalidDataException("社区插件文件超过大小上限。");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    internal static bool IsPlainDirectoryWithin(string directory, string root)
    {
        try
        {
            var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(full))
                return false;
            var relative = Path.GetRelativePath(fullRoot, full);
            var current = fullRoot;
            if (!Directory.Exists(current) || IsReparsePoint(current)) return false;
            foreach (var part in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (!Directory.Exists(current) || IsReparsePoint(current)) return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            FailureLog.Write("mas.community.directory-check", error, level: FailureLog.Level.Info);
            return false;
        }
    }

    private static Dictionary<string, string> EnumerateFiles(string directory, string label)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        void Visit(string current, string prefix)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(current))
            {
                if (IsReparsePoint(path))
                    throw new InvalidDataException($"{label} 目录包含符号链接或重解析点。");
                var name = Path.GetFileName(path);
                var relative = prefix.Length == 0 ? name : prefix + "/" + name;
                if (!IsSafeRelativePath(relative))
                    throw new InvalidDataException($"{label} 目录包含无效路径：{relative}");
                if (Directory.Exists(path))
                {
                    if (files.Count >= MaxTreeFiles) throw new InvalidDataException($"{label} 文件数量超过上限。");
                    Visit(path, relative);
                    continue;
                }
                if (!File.Exists(path) || files.Count >= MaxTreeFiles)
                    throw new InvalidDataException($"{label} 包含不支持的文件类型或文件数量超过上限。");
                files[relative] = path;
            }
        }
        if (!Directory.Exists(directory) || IsReparsePoint(directory))
            throw new InvalidDataException($"{label} 目录不存在或包含重解析点。");
        Visit(directory, string.Empty);
        return files;
    }

    internal static string WriteCommunitySeal(string directory, string marker, string label)
    {
        if (!IsHash(marker)) throw new InvalidDataException($"{label} 安装标记摘要无效。");
        var files = EnumerateFiles(directory, label);
        var entries = new List<(byte[] Path, string Digest, string Relative)>();
        foreach (var (relative, path) in files)
        {
            if (IsRootManagement(relative))
                throw new InvalidDataException($"{label} 包含保留的版本管理文件：{relative}");
            entries.Add((new UTF8Encoding(false, true).GetBytes(relative), HashFile(path), relative));
        }
        if (entries.Count == 0) throw new InvalidDataException($"{label} 没有可封存文件。");
        entries.Sort((left, right) => left.Path.AsSpan().SequenceCompareTo(right.Path));
        using var output = new MemoryStream();
        foreach (var (pathBytes, digest, _) in entries)
        {
            if (output.Length + digest.Length + pathBytes.Length + 3 > MaxTreeSealBytes)
                throw new InvalidDataException($"{label} 版本封条超过大小上限。");
            output.Write(Encoding.ASCII.GetBytes(digest));
            output.WriteByte((byte)' ');
            output.WriteByte((byte)' ');
            output.Write(pathBytes);
            output.WriteByte((byte)'\n');
        }
        var manifest = output.ToArray();
        File.WriteAllText(Path.Combine(directory, ".ready"), marker, Encoding.ASCII);
        File.WriteAllBytes(Path.Combine(directory, ".files"), manifest);
        return Convert.ToHexString(SHA256.HashData(manifest)).ToLowerInvariant();
    }

    private static Dictionary<string, string> ParseSeal(byte[] bytes, string expectedTree, string label)
    {
        if (bytes.Length == 0 || bytes.Length > MaxTreeSealBytes || bytes[^1] != (byte)'\n')
            throw new InvalidDataException($"{label} 版本封条格式无效。");
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                expectedTree, StringComparison.Ordinal))
            throw new InvalidDataException($"{label} 版本封条摘要不匹配。");
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        byte[]? previous = null;
        var start = 0;
        for (var index = 0; index < bytes.Length; index++)
        {
            if (bytes[index] != (byte)'\n') continue;
            if (index - start < 67 || bytes[start + 64] != (byte)' ' || bytes[start + 65] != (byte)' ')
                throw new InvalidDataException($"{label} 版本封条行格式无效。");
            var digest = Encoding.ASCII.GetString(bytes, start, 64);
            if (!IsHash(digest)) throw new InvalidDataException($"{label} 版本封条文件摘要无效。");
            var pathBytes = bytes[(start + 66)..index];
            if (previous is not null && previous.AsSpan().SequenceCompareTo(pathBytes) >= 0)
                throw new InvalidDataException($"{label} 版本封条路径未排序或重复。");
            previous = pathBytes;
            string relative;
            try
            {
                relative = new UTF8Encoding(false, true).GetString(pathBytes);
            }
            catch (DecoderFallbackException error)
            {
                FailureLog.Write("mas.community.seal-utf8", error, level: FailureLog.Level.Warning);
                throw new InvalidDataException($"{label} 版本封条路径不是 UTF-8。", error);
            }
            if (!IsSafeRelativePath(relative) || IsRootManagement(relative) ||
                entries.ContainsKey(relative) || entries.Count >= MaxTreeFiles)
                throw new InvalidDataException($"{label} 版本封条路径无效：{relative}");
            entries[relative] = digest;
            start = index + 1;
        }
        if (entries.Count == 0) throw new InvalidDataException($"{label} 版本封条为空。");
        return entries;
    }

    internal static bool VerifyCommunityDirectory(string directory, string marker, string expectedTree,
        string? requiredEntry, string label, out string reason)
    {
        reason = string.Empty;
        try
        {
            if (!IsHash(marker) || !IsHash(expectedTree))
                throw new InvalidDataException($"{label} 版本摘要无效。");
            if (!IsPlainDirectoryWithin(directory, Root))
                throw new InvalidDataException($"{label} 目录不在社区插件根目录内或包含重解析点。");
            var readyPath = Path.Combine(directory, ".ready");
            if (!File.Exists(readyPath) || IsReparsePoint(readyPath) || new FileInfo(readyPath).Length != marker.Length)
                throw new InvalidDataException($"{label} 缺少安装完成标记。");
            var markerText = Encoding.ASCII.GetString(ReadBounded(readyPath, 128));
            if (!string.Equals(markerText, marker, StringComparison.Ordinal))
                throw new InvalidDataException($"{label} 安装完成标记不匹配。");
            var sealPath = Path.Combine(directory, ".files");
            if (!File.Exists(sealPath) || IsReparsePoint(sealPath))
                throw new InvalidDataException($"{label} 缺少版本封条。");
            var expected = ParseSeal(ReadBounded(sealPath, MaxTreeSealBytes), expectedTree, label);
            var actual = EnumerateFiles(directory, label);
            foreach (var relative in actual.Keys)
            {
                if (IsRootManagement(relative)) continue;
                if (!expected.TryGetValue(relative, out var digest))
                    throw new InvalidDataException($"{label} 包含未封存文件：{relative}");
                if (!string.Equals(digest, HashFile(actual[relative]), StringComparison.Ordinal))
                    throw new InvalidDataException($"{label} 文件摘要与版本封条不一致：{relative}");
            }
            if (actual.Keys.Count(relative => !IsRootManagement(relative)) != expected.Count)
                throw new InvalidDataException($"{label} 文件缺失或版本封条不一致。");
            if (!string.IsNullOrEmpty(requiredEntry))
            {
                if (!IsSafeRelativePath(requiredEntry) || !expected.ContainsKey(requiredEntry))
                    throw new InvalidDataException($"{label} 入口缺少版本封条记录。");
                var entryPath = Path.Combine(directory, requiredEntry.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(entryPath) || IsReparsePoint(entryPath))
                    throw new InvalidDataException($"{label} 入口文件缺失。");
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                       InvalidDataException or ArgumentException or DecoderFallbackException)
        {
            FailureLog.Write("mas.community.verify-directory", error, level: FailureLog.Level.Info);
            reason = error.Message;
            return false;
        }
    }

    internal static bool VerifyCommunityAsset(MasComponents.Asset asset, out string reason)
    {
        reason = string.Empty;
        try
        {
            if (asset is null || !asset.Community || string.IsNullOrEmpty(asset.DirectoryOverride))
            {
                reason = "社区组件未绑定社区存储目录。";
                return false;
            }
            var entry = asset.CommunityKind == "plugin" ? asset.Entry : null;
            if (!VerifyCommunityDirectory(asset.DirectoryOverride, asset.Hash, asset.TreeSha256, entry,
                    asset.CommunityKind == "plugin" ? $"社区插件 {asset.Name}" : $"社区插件环境 {asset.Name}",
                    out reason))
                return false;
            if (asset.CommunityKind == "env")
            {
                var site = Path.Combine(asset.DirectoryOverride, "site-packages");
                if (!IsPlainDirectoryWithin(site, Root))
                {
                    reason = $"社区插件环境 {asset.Name} 缺少隔离 site-packages 目录。";
                    return false;
                }
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            FailureLog.Write("mas.community.verify-asset", error, level: FailureLog.Level.Info);
            reason = error.Message;
            return false;
        }
    }

    internal static bool VerifyCommunityPackage(MasComponents.Package package, out string reason)
    {
        reason = string.Empty;
        if (package is null || !package.Community)
        {
            reason = "不是社区插件包。";
            return false;
        }
        if (!package.Runtime.Ready)
        {
            reason = "受信 MAS 运行时尚未安装或文件校验失败。";
            return false;
        }
        if (!IsHash(package.Runtime.Hash) ||
            !string.Equals(package.CommunityRuntimeHash, package.Runtime.Hash, StringComparison.Ordinal))
        {
            reason = "社区插件依赖的 MAS 运行时版本与当前不一致，请重新安装该插件。";
            return false;
        }
        if (!VerifyCommunityAsset(package.Plugin, out reason)) return false;
        if (package.Environment is not { } environment || !VerifyCommunityAsset(environment, out reason))
            return false;
        var visited = new HashSet<string>(StringComparer.Ordinal)
        {
            package.CommunityPackageName + "\0" + package.Plugin.Hash
        };
        var pending = new Stack<MasComponents.Package>();
        pending.Push(package);
        while (pending.Count > 0)
        {
            var owner = pending.Pop();
            foreach (var service in owner.ServicePlugins)
            {
                if (!IsHash(service.Hash)) { reason = "社区服务插件版本摘要无效。"; return false; }
                var key = service.Package + "\0" + service.Hash;
                if (!visited.Add(key))
                {
                    if (string.Equals(service.Package, owner.CommunityPackageName, StringComparison.Ordinal) &&
                        string.Equals(service.Hash, owner.Plugin.Hash, StringComparison.Ordinal))
                    {
                        reason = "社区服务插件不能引用所属组件自身。";
                        return false;
                    }
                    continue;
                }
                if (!TryLoadRecord(service.Package, service.Hash, out var dependency, out reason))
                {
                    reason = $"社区服务插件 {service.Name} 的依赖 {service.Package} 未安装或安装记录损坏。";
                    return false;
                }
                if (!TryBuildPackage(dependency, out var dependencyPackage, out reason)) return false;
                if (!dependencyPackage.Ready)
                {
                    reason = $"社区服务插件依赖 {service.Package} 文件校验失败。";
                    return false;
                }
                pending.Push(dependencyPackage);
            }
        }
        return true;
    }

    internal static bool TryBuildPackage(MasCommunityRecord record, out MasComponents.Package package, out string error)
    {
        package = null!;
        error = string.Empty;
        if (MasComponents.RuntimeAsset is not { } runtime)
        {
            error = "当前构建缺少受信 MAS 运行时。";
            return false;
        }
        var pluginAsset = new MasComponents.Asset(record.Package, record.WheelHash, Math.Max(record.WheelBytes, 1),
            record.Entry, record.PluginTree)
        {
            Community = true,
            CommunityKind = "plugin",
            DirectoryOverride = record.PluginDirectory,
        };
        var envAsset = new MasComponents.Asset("env-" + record.EnvId[..16], record.EnvId, 1,
            "site-packages/.yomori-community-env", record.EnvTree)
        {
            Community = true,
            CommunityKind = "env",
            DirectoryOverride = record.EnvDirectory,
        };
        MasEditorSchema? editor = null;
        if (record.Editor is JsonObject editorNode)
        {
            try { editor = MasEditorSchema.Parse(editorNode); }
            catch (Exception exception) when (exception is InvalidOperationException or FormatException)
            {
                FailureLog.Write("mas.community.record.editor", exception, level: FailureLog.Level.Info);
            }
        }
        var services = new List<MasComponents.ServicePlugin>();
        foreach (var raw in record.ServicePlugins)
        {
            if (raw is not JsonObject item) continue;
            var name = Text(item, "name");
            var module = Text(item, "module");
            var phase = Text(item, "phase");
            if (phase.Length == 0) phase = "before";
            var pluginPackage = Text(item, "plugin_package");
            var pluginHash = Text(item, "plugin_hash");
            if (pluginPackage.Length > 0)
            {
                try { pluginPackage = NormalizePackageName(pluginPackage); }
                catch (InvalidDataException exception)
                {
                    FailureLog.Write("mas.community.service-plugin", exception, level: FailureLog.Level.Info);
                    continue;
                }
            }
            if (name.Length == 0 || module.Length == 0 || phase is not ("before" or "after")) continue;
            var config = item["config"] is JsonObject configObject ? (JsonObject)configObject.DeepClone() : null;
            services.Add(new MasComponents.ServicePlugin(name, module, phase, config, pluginPackage, pluginHash));
        }
        var requires = record.RequiresDist.Length > 0 ? record.RequiresDist : Array.Empty<string>();
        package = new MasComponents.Package(
            record.Package,
            record.DisplayName.Length > 0 ? record.DisplayName : record.Package,
            record.Version,
            "community",
            runtime,
            pluginAsset,
            record.Module,
            record.ScriptType,
            SupportsExecution: true,
            record.License,
            record.Source.Length > 0 ? record.Source : record.WheelUrl,
            record.Repository,
            Array.Empty<string>(),
            string.Empty,
            string.Empty,
            Array.Empty<string>(),
            "community:" + record.Package,
            new[] { "AutoProxy" },
            requires,
            editor)
        {
            SupportsMainExecution = true,
            RequiresElevation = false,
            InheritAdmin = false,
            ServicePlugins = services,
            Community = true,
            CommunityPackageName = record.Package,
            CommunityEnvId = record.EnvId,
            CommunityWheelHash = record.WheelHash,
            CommunityImportRoot = record.ImportRoot,
            CommunityRuntimeHash = record.RuntimeHash,
            Environment = envAsset,
        };
        return true;
    }

    internal static MasComponents.Package? FindInstalledLatest(string? packageName)
    {
        string normalized;
        try { normalized = NormalizePackageName(packageName); }
        catch (InvalidDataException error)
        {
            FailureLog.Write("mas.community.package-name", error, level: FailureLog.Level.Info);
            return null;
        }
        MasCommunityRecord? best = null;
        var bestAt = DateTimeOffset.MinValue;
        foreach (var record in EnumerateRecords(normalized))
        {
            if (best is null) { best = record; bestAt = ParseInstalledAt(record.InstalledAt); continue; }
            var at = ParseInstalledAt(record.InstalledAt);
            if (at > bestAt || at == bestAt && string.CompareOrdinal(record.Version, best.Version) > 0)
            {
                best = record;
                bestAt = at;
            }
        }
        if (best is null || !TryBuildPackage(best, out var installed, out _)) return null;
        return installed;
    }

    internal static bool TryFindInstalled(string packageName, string? wheelHash,
        out MasComponents.Package package, out MasCommunityRecord record, out string error)
    {
        package = null!;
        record = null!;
        error = string.Empty;
        try
        {
            var normalized = NormalizePackageName(packageName);
            if (!string.IsNullOrWhiteSpace(wheelHash))
            {
                if (!TryLoadRecord(normalized, wheelHash.Trim(), out record, out error)) return false;
                return TryBuildPackage(record, out package, out error);
            }
            foreach (var candidate in EnumerateRecords(normalized))
            {
                if (TryBuildPackage(candidate, out package, out _))
                {
                    record = candidate;
                    return true;
                }
            }
            error = "未安装该社区插件。";
            return false;
        }
        catch (InvalidDataException exception)
        {
            FailureLog.Write("mas.community.find-installed", exception, level: FailureLog.Level.Info);
            error = exception.Message;
            return false;
        }
    }

    private static DateTimeOffset ParseInstalledAt(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : DateTimeOffset.MinValue;

    private static IEnumerable<MasCommunityRecord> EnumerateRecords(string package)
    {
        var directory = Path.Combine(RegistryRoot, "packages", package);
        if (!IsPlainDirectoryWithin(directory, Root)) yield break;
        var files = Directory.EnumerateFiles(directory, "*.json").OrderBy(path => path, StringComparer.Ordinal).ToArray();
        foreach (var file in files)
        {
            var hash = Path.GetFileNameWithoutExtension(file);
            if (!IsHash(hash) || IsReparsePoint(file)) continue;
            if (TryLoadRecord(package, hash, out var record, out _)) yield return record;
        }
    }

    internal static bool TryLoadRecord(string package, string wheelHash, out MasCommunityRecord record, out string error)
    {
        record = null!;
        error = string.Empty;
        try
        {
            var normalized = NormalizePackageName(package);
            if (!IsHash(wheelHash))
            {
                error = "社区插件版本摘要无效。";
                return false;
            }
            var path = Path.Combine(RegistryRoot, "packages", normalized, wheelHash + ".json");
            if (!File.Exists(path) || IsReparsePoint(path) || new FileInfo(path).Length is <= 0 or > MaxRegistryBytes)
            {
                error = "未找到社区插件安装记录。";
                return false;
            }
            var node = JsonNode.Parse(ReadBounded(path, (int)MaxRegistryBytes)) as JsonObject;
            if (node is null)
            {
                error = "社区插件安装记录无效。";
                return false;
            }
            if (Int(node, "schema") != 1)
            {
                error = "社区插件安装记录版本不受支持。";
                return false;
            }
            var parsed = new MasCommunityRecord
            {
                Schema = 1,
                Package = Text(node, "package"),
                Version = Text(node, "version"),
                DisplayName = Text(node, "display_name"),
                Description = Text(node, "description"),
                Module = Text(node, "module"),
                Entry = Text(node, "entry"),
                ImportRoot = Text(node, "import_root"),
                WheelHash = Text(node, "wheel_hash"),
                WheelBytes = Long(node, "wheel_bytes"),
                WheelUrl = Text(node, "wheel_url"),
                Source = Text(node, "source"),
                Repository = Text(node, "repository"),
                Homepage = Text(node, "homepage"),
                License = Text(node, "license"),
                Author = Text(node, "author"),
                RequiresBackend = Text(node, "requires_backend"),
                RequiresApi = Text(node, "requires_api"),
                ScriptType = Text(node, "script_type"),
                RuntimeHash = Text(node, "runtime_hash"),
                EnvId = Text(node, "env_id"),
                PluginTree = Text(node, "plugin_tree"),
                EnvTree = Text(node, "env_tree"),
                InstalledAt = Text(node, "installed_at"),
                SchemaError = Text(node, "schema_error"),
                Editor = node["editor"] is JsonObject editor ? (JsonObject)editor.DeepClone() : null,
                ServicePlugins = node["service_plugins"] is JsonArray services
                    ? (JsonArray)services.DeepClone() : new JsonArray(),
            };
            if (node["requires_dist"] is JsonArray requires)
            {
                var list = new List<string>();
                foreach (var item in requires)
                {
                    if (item is JsonValue value && value.TryGetValue<string>(out var requirement) &&
                        !string.IsNullOrWhiteSpace(requirement) && requirement.Length <= 500)
                        list.Add(requirement);
                    else break;
                }
                parsed.RequiresDist = list.ToArray();
            }
            if (parsed.Package != normalized || parsed.WheelHash != wheelHash ||
                parsed.InstallRootHash().Length != 64)
                throw new InvalidDataException("社区插件安装记录与固定版本不一致。");
            if (parsed.Version.Length is 0 or > 80 || parsed.Version.Any(char.IsControl) ||
                parsed.DisplayName.Length > 120 || parsed.Description.Length > 4000 ||
                !IsModule(parsed.Module) || !IsSafeRelativePath(parsed.Entry) ||
                parsed.ImportRoot is not ("." or "src") ||
                !IsHash(parsed.RuntimeHash) || !IsHash(parsed.EnvId) ||
                !IsHash(parsed.PluginTree) || !IsHash(parsed.EnvTree) ||
                parsed.WheelBytes <= 0 ||
                parsed.RequiresBackend.Length > 200 || parsed.RequiresApi.Length > 200 ||
                parsed.Source.Length > 500 || parsed.Repository.Length > 500 ||
                parsed.Homepage.Length > 500 || parsed.License.Length > 200 ||
                parsed.Author.Length > 120 ||
                parsed.RequiresDist.Any(item => item.Length > 500 || item.Any(char.IsControl)))
                throw new InvalidDataException("社区插件安装记录字段无效。");
            if (parsed.ImportRoot == "src" && parsed.Entry != $"src/{parsed.Module}/__init__.py")
                throw new InvalidDataException("社区插件入口与导入根不一致。");
            if (parsed.ImportRoot == "." && parsed.Entry != $"{parsed.Module}/__init__.py")
                throw new InvalidDataException("社区插件入口与导入根不一致。");
            record = parsed;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                           JsonException or InvalidDataException or ArgumentException)
        {
            FailureLog.Write("mas.community.load-record", exception, level: FailureLog.Level.Info);
            error = "社区插件安装记录损坏或字段无效。";
            return false;
        }
    }

    internal static async Task SaveRecordAsync(MasCommunityRecord record, CancellationToken token)
    {
        await RegistryGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var path = record.RegistryPath;
            var directory = Path.GetDirectoryName(path)!;
            EnsurePlainDirectory(directory);
            var bytes = Encoding.UTF8.GetBytes(record.ToJson().ToJsonString());
            var temp = Path.Combine(directory, "." + record.WheelHash + "-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
                           FileOptions.WriteThrough))
                {
                    await output.WriteAsync(bytes, token).ConfigureAwait(false);
                    await output.FlushAsync(token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    FailureLog.Write("mas.community.registry-cleanup", error, level: FailureLog.Level.Info);
                }
            }
        }
        finally
        {
            RegistryGate.Release();
        }
    }

    internal static void EnsurePlainDirectory(string directory)
    {
        var full = Path.GetFullPath(directory);
        var root = Path.GetFullPath(Root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.Equals(full, root, StringComparison.OrdinalIgnoreCase) &&
            !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("社区插件目录越出社区存储根目录。");
        var current = root;
        if (!Directory.Exists(current)) Directory.CreateDirectory(current);
        if (IsReparsePoint(current)) throw new InvalidDataException("社区插件根目录不能是重解析点。");
        var relative = full.Length > root.Length ? full[(root.Length + 1)..] : string.Empty;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (!Directory.Exists(current)) Directory.CreateDirectory(current);
            if (IsReparsePoint(current)) throw new InvalidDataException("社区插件目录不能是重解析点。");
        }
    }

    internal static async Task<IDisposable> LockPackageAsync(string package, CancellationToken token)
    {
        var lockDir = Path.Combine(Root, ".locks");
        EnsurePlainDirectory(lockDir);
        var path = Path.Combine(lockDir, package + ".lock");
        var deadline = Environment.TickCount64 + 120_000;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when (Environment.TickCount64 < deadline)
            {
                FailureLog.Write("mas.community.lock-retry", error, level: FailureLog.Level.Info, coalesce: true);
                await Task.Delay(200, token).ConfigureAwait(false);
            }
        }
    }

    internal static JsonArray ResolveServicePlugins(MasComponents.Package package)
    {
        if (!package.Community) throw new InvalidOperationException("不是社区插件包。");
        var result = new JsonArray();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in package.ServicePlugins)
        {
            if (item.Name.Length == 0 || item.Name.Length > 128 || !names.Add(item.Name))
                throw new InvalidDataException("社区服务插件名称为空或重复。");
            var servicePackage = item.Package;
            var serviceHash = item.Hash;
            if (servicePackage.Length == 0 || serviceHash.Length == 0)
            {
                var resolved = ResolveUniqueCommunityService(item.Module);
                servicePackage = resolved.Package;
                serviceHash = resolved.WheelHash;
            }
            if (string.Equals(servicePackage, package.CommunityPackageName, StringComparison.Ordinal) &&
                string.Equals(serviceHash, package.Plugin.Hash, StringComparison.Ordinal))
                throw new InvalidDataException($"社区服务插件 {item.Name} 不能引用所属组件自身。");
            if (!TryFindInstalled(servicePackage, serviceHash, out var dependency, out _, out var error) ||
                !dependency.Ready)
                throw new InvalidDataException(
                    $"社区服务插件 {item.Name} 依赖的 {servicePackage} 未安装或文件校验失败：{error}");
            if (!ServiceModuleBelongs(item.Module, dependency.Module))
                throw new InvalidDataException(
                    $"社区服务插件 {item.Name} 的模块 {item.Module} 不属于依赖 {servicePackage}。");
            result.Add(new JsonObject
            {
                ["name"] = item.Name,
                ["module"] = item.Module,
                ["phase"] = item.Phase,
                ["config"] = item.Config?.DeepClone(),
                ["plugin_package"] = dependency.CommunityPackageName,
                ["plugin_hash"] = dependency.Plugin.Hash,
            });
        }
        return result;
    }

    private static (string Package, string WheelHash) ResolveUniqueCommunityService(string moduleSpec)
    {
        var separator = moduleSpec.IndexOf(':');
        var moduleRoot = separator > 0 ? moduleSpec[..separator] : string.Empty;
        if (!IsModule(moduleRoot))
            throw new InvalidDataException("社区服务插件模块无效。");
        var packagesDir = Path.Combine(RegistryRoot, "packages");
        if (!IsPlainDirectoryWithin(packagesDir, Root) && !Directory.Exists(packagesDir))
            throw new InvalidDataException("社区服务插件模块未安装。");
        if (!Directory.Exists(packagesDir))
            throw new InvalidDataException("社区服务插件模块未安装。");
        var matches = new List<(string Package, string Hash)>();
        foreach (var packageDir in Directory.EnumerateDirectories(packagesDir).OrderBy(path => path, StringComparer.Ordinal))
        {
            if (IsReparsePoint(packageDir)) continue;
            var packageName = Path.GetFileName(packageDir);
            if (!PackagePattern.IsMatch(packageName)) continue;
            foreach (var file in Directory.EnumerateFiles(packageDir, "*.json").OrderBy(path => path, StringComparer.Ordinal))
            {
                var hash = Path.GetFileNameWithoutExtension(file);
                if (!IsHash(hash) || !TryLoadRecord(packageName, hash, out var record, out _)) continue;
                if (!TryBuildPackage(record, out var dependency, out _)) continue;
                if (!ModuleExists(record.PluginDirectory, record.ImportRoot, moduleRoot)) continue;
                matches.Add((record.Package, record.WheelHash));
            }
        }
        if (matches.Count == 0) throw new InvalidDataException("社区服务插件模块未安装。");
        if (matches.Count > 1) throw new InvalidDataException("社区服务插件模块存在歧义。");
        return matches[0];
    }

    private static bool ModuleExists(string pluginDirectory, string importRoot, string moduleName)
    {
        var root = importRoot == "src" ? Path.Combine(pluginDirectory, "src") : pluginDirectory;
        var target = root;
        foreach (var part in moduleName.Split('.'))
        {
            if (!IsModule(part)) return false;
            target = Path.Combine(target, part);
        }
        return (File.Exists(Path.Combine(target, "__init__.py")) ||
                File.Exists(target + ".py")) && !IsReparsePoint(target);
    }

    private static bool ServiceModuleBelongs(string moduleSpec, string packageModule)
    {
        var separator = moduleSpec.IndexOf(':');
        if (separator <= 0 || moduleSpec.IndexOf(':', separator + 1) >= 0) return false;
        var moduleRoot = moduleSpec[..separator];
        return string.Equals(moduleRoot, packageModule, StringComparison.Ordinal) ||
               moduleRoot.StartsWith(packageModule + ".", StringComparison.Ordinal);
    }

    internal static string Text(JsonObject node, string key)
    {
        if (node[key] is JsonValue value && value.TryGetValue<string>(out var text))
            return text.Trim();
        return string.Empty;
    }

    internal static int Int(JsonObject node, string key)
    {
        if (node[key] is JsonValue value && value.TryGetValue<int>(out var number)) return number;
        return 0;
    }

    internal static long Long(JsonObject node, string key)
    {
        if (node[key] is JsonValue value && value.TryGetValue<long>(out var number)) return number;
        return 0;
    }

    private static string InstallRootHash(this MasCommunityRecord record) =>
        IsHash(record.EnvId) && IsHash(record.PluginTree) && IsHash(record.EnvTree) ? record.PluginTree : string.Empty;
}
