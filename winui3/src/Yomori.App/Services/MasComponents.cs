using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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

internal static class MasComponents
{
    private const string TrustedCatalogTag = "mas-catalog-v1";
    private const string TrustedCatalogUrl =
        "https://github.com/AITNR/Yomori/releases/download/mas-catalog-v1/mas-components.json";
    private const int MaxManifestBytes = 8 * 1024 * 1024;
    private const int MaxCatalogCacheBytes = 16 * 1024 * 1024;
    private const long MaxArchiveBytes = 8L * 1024 * 1024 * 1024;
    private const long MaxExtractedBytes = 16L * 1024 * 1024 * 1024;
    private const long MaxArchiveEntryBytes = 4L * 1024 * 1024 * 1024;
    private const int MaxArchiveEntries = 100_000;
    private const int MaxServicePlugins = 64;
    private const int MaxServiceConfigBytes = 512 * 1024;
    private const int MaxInstallGraphNodes = 512;
    private const string TreeSealFile = ".files";
    private const int MaxTreeFiles = 20_000;
    private const int MaxTreeSealBytes = 16 * 1024 * 1024;
    internal const string ExecutionPrivilegeOrdinary = "ordinary";
    internal const string ExecutionPrivilegeInheritAdmin = "inherit-admin";
    internal const int ExecutionPolicyVersion = 1;
    private const string AdminPolicyResource = "Yomori.MasAdminPolicy";
    private const string MasComponentsDir = "mas-components";
    private const string RuntimeAssetName = "mas-runtime";
    private const string TrustedInstallerSidValue =
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private static readonly string[] AllModes = { "AutoProxy", "ScriptConfig", "ScriptView" };
    private static readonly string[] TrustedCatalogAssetHosts =
    {
        "release-assets.githubusercontent.com",
        "objects.githubusercontent.com",
        "github-releases.githubusercontent.com",
        "github-production-release-asset-2e65be.s3.amazonaws.com",
    };

    private static readonly SemaphoreSlim RefreshGate = new(1, 1);
    private static string _componentRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Yomori.Components", "MAS");
    private static string _bundledAssetRoot = Path.Combine(AppContext.BaseDirectory, MasComponentsDir);
    private static Catalog? _active;
    private static readonly object DisplayGate = new();
    private static int _displayGeneration;
    private static int _scheduledDisplayGeneration = -1;
    private static Task _displayScan = Task.CompletedTask;
    private static IReadOnlyDictionary<string, DisplayStatus>? _displayStatuses;
    private static DisplayRuntime? _displayRuntime;
    private static Lazy<Catalog?> _initialCatalog = new(LoadInitialCatalog, isThreadSafe: true);

    static MasComponents()
    {
        MasProfile.PluginSchemaResolver = ResolveProfileSchema;
        MasProfile.PluginSchemaResolverWithHash = ResolveProfileSchema;
    }

    internal static string ComponentRoot
    {
        get => Volatile.Read(ref _componentRoot);
        set
        {
            if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value))
                throw new ArgumentException("组件根目录必须是绝对路径", nameof(value));
            Volatile.Write(ref _componentRoot, Path.GetFullPath(value));
            ResetCatalog();
        }
    }

    internal static string CatalogCachePath =>
        Path.Combine(ComponentRoot, ".catalog", "mas-catalog-v1.json");

    internal static string BundledAssetRoot
    {
        get => Volatile.Read(ref _bundledAssetRoot);
        set
        {
            if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value))
                throw new ArgumentException("内置组件目录必须是绝对路径", nameof(value));
            Volatile.Write(ref _bundledAssetRoot, Path.GetFullPath(value));
            InvalidateDisplayStatuses();
        }
    }

    /// <summary>仅判断内置归档候选是否存在且大小匹配，供界面显示用，不在 UI 线程计算大文件哈希。</summary>
    internal static bool HasBundledArchiveCandidate(Asset asset)
    {
        try
        {
            if (!TryResolveBundledArchivePath(asset, out var path)) return false;
            return new FileInfo(path).Length == asset.Bytes;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                       ArgumentException or NotSupportedException)
        {
            FailureLog.Write("mas.bundled.candidate", error, level: FailureLog.Level.Warning);
            return false;
        }
    }

    /// <summary>完整校验安装包内置归档（大小与 SHA-256）后才允许使用。</summary>
    internal static bool TryGetBundledArchive(Asset asset, out string path)
    {
        path = string.Empty;
        try
        {
            if (!TryResolveBundledArchivePath(asset, out var candidate)) return false;
            var info = new FileInfo(candidate);
            if (info.Length != asset.Bytes || !HashMatches(candidate, asset.Hash))
            {
                FailureLog.Write("mas.bundled.archive-mismatch", level: FailureLog.Level.Warning);
                return false;
            }
            path = candidate;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                       ArgumentException or NotSupportedException)
        {
            FailureLog.Write("mas.bundled.archive", error, level: FailureLog.Level.Warning);
            return false;
        }
    }

    private static bool TryResolveBundledArchivePath(Asset asset, out string path)
    {
        path = string.Empty;
        // 安装包只内置 MAS 运行时；插件无论是否存在同名文件都走在线下载。
        if (asset is null || asset.Name != RuntimeAssetName) return false;
        var root = Path.GetFullPath(BundledAssetRoot);
        if (!Directory.Exists(root)) return false;
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return false;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(root, asset.Name + ".zip"));
        if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        if (!File.Exists(candidate)) return false;
        if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0) return false;
        path = candidate;
        return true;
    }

    private static (string ScriptType, MasEditorSchema Schema)? ResolveProfileSchema(string name) =>
        ResolveProfileSchema(name, null);

    private static (string ScriptType, MasEditorSchema Schema)? ResolveProfileSchema(string? name,
        string? communityHash)
    {
        if (MasCommunity.TryGetReferencePackage(name, out var communityPackage))
        {
            MasComponents.Package? installed;
            if (string.IsNullOrWhiteSpace(communityHash))
            {
                installed = MasCommunity.FindInstalledLatest(communityPackage);
            }
            else
            {
                installed = MasCommunity.TryFindInstalled(communityPackage, communityHash, out var resolved, out _, out _)
                    ? resolved
                    : null;
            }
            if (installed is { Editor: { } communityEditor } && installed.ScriptType.Length > 0)
                return (installed.ScriptType, communityEditor);
            return null;
        }
        if (Find(name ?? string.Empty) is not { } package) return null;
        return (package.ScriptType, package.Editor ?? MasEditorSchema.Legacy(package.ScriptType));
    }

    internal sealed record Asset(string Name, string Hash, long Bytes, string Entry, string TreeSha256 = "")
    {
        internal bool Community { get; init; }
        internal string CommunityKind { get; init; } = string.Empty;
        internal string? DirectoryOverride { get; init; }
        internal string DirectoryPath => DirectoryOverride ?? Path.Combine(ComponentRoot, Name, Hash);
        internal bool Ready
        {
            get
            {
                try
                {
                    if (Community) return MasCommunity.VerifyCommunityAsset(this, out _);
                    VerifyComponentAsset(this, requireSeal: false, "MAS 组件", verifyLegacyLayout: false);
                    return true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                               InvalidDataException or ArgumentException)
                {
                    FailureLog.Write("mas.check-marker", error);
                    return false;
                }
            }
        }
    }

    internal sealed record ServicePlugin(
        string Name, string Module, string Phase, JsonObject? Config, string Package, string Hash);

    internal sealed record Package(
        string Name, string DisplayName, string Version, string Tag,
        Asset Runtime, Asset Plugin,
        string Module, string ScriptType, bool SupportsExecution,
        string License, string Source, string Repository, string[] Permissions,
        string RuntimeLicense, string RuntimeSource, string[] RuntimePermissions,
        string PluginId, string[] SupportedModes, string[] Dependencies, MasEditorSchema? Editor)
    {
        internal bool SupportsMainExecution { get; init; }
        internal bool RequiresElevation { get; init; }
        internal bool InheritAdmin { get; init; }
        internal int PolicyVersion { get; init; } = ExecutionPolicyVersion;
        internal string ExecutionPrivilege => InheritAdmin ? ExecutionPrivilegeInheritAdmin : ExecutionPrivilegeOrdinary;
        internal IReadOnlyList<ServicePlugin> ServicePlugins { get; init; } = Array.Empty<ServicePlugin>();
        internal bool Community { get; init; }
        internal string CommunityPackageName { get; init; } = string.Empty;
        internal string CommunityEnvId { get; init; } = string.Empty;
        internal string CommunityWheelHash { get; init; } = string.Empty;
        internal string CommunityImportRoot { get; init; } = ".";
        internal string CommunityRuntimeHash { get; init; } = string.Empty;
        internal Asset? Environment { get; init; }
        internal bool CoreReady => Runtime.Ready && Plugin.Ready &&
                                   (!Community || Environment is { Ready: true });
        internal bool Ready => MasComponents.IsPackageReady(this);
        internal long MissingBytes => MasComponents.MissingPackageBytes(this);
        internal bool RuntimeBundled => MasComponents.HasBundledArchiveCandidate(Runtime);
        internal bool SupportsMode(string mode) => SupportedModes.Contains(mode, StringComparer.Ordinal);
    }

    private sealed record ServiceRef(string PackageName, string Hash);

    private sealed record AdminPolicyPlugin(
        string Package, string Module, string ScriptType, string Repository, string Ref);

    private sealed record AdminPolicy(
        int Version, IReadOnlyDictionary<string, AdminPolicyPlugin> Plugins);

    private sealed class Catalog
    {
        internal Catalog(string runtimeTag, string sdk, Asset runtime, string runtimeLicense, string runtimeSource,
            string[] runtimePermissions, IReadOnlyDictionary<string, Package> packages)
        {
            RuntimeTag = runtimeTag;
            Sdk = sdk;
            Runtime = runtime;
            RuntimeLicense = runtimeLicense;
            RuntimeSource = runtimeSource;
            RuntimePermissions = runtimePermissions;
            Packages = packages;
        }

        internal string DisplayRevision { get; set; } = string.Empty;
        internal string RuntimeTag { get; }
        internal string Sdk { get; }
        internal Asset Runtime { get; }
        internal string RuntimeLicense { get; }
        internal string RuntimeSource { get; }
        internal string[] RuntimePermissions { get; }
        internal IReadOnlyDictionary<string, Package> Packages { get; }
    }

    private static readonly Lazy<Catalog?> Embedded = new(LoadEmbedded);
    private static readonly Lazy<AdminPolicy?> EmbeddedAdminPolicy = new(LoadAdminPolicy, isThreadSafe: true);

    private static Catalog? Current =>
        Volatile.Read(ref _active) ?? Volatile.Read(ref _initialCatalog).Value;

    private static Catalog? LoadInitialCatalog()
    {
        if (Embedded.Value is not { } baseline) return null;
        try
        {
            return ReadCatalogCache(baseline) ?? baseline;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            FailureLog.Write("mas.manifest.cache", error, level: FailureLog.Level.Warning);
            return baseline;
        }
    }

    private static Catalog? ReadCatalogCache(Catalog baseline)
    {
        var path = CatalogCachePath;
        if (!File.Exists(path)) return null;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("组件目录缓存不能是符号链接或重解析点。");
        if (new FileInfo(path).Length is <= 0 or > MaxCatalogCacheBytes)
            throw new InvalidDataException("组件目录缓存大小无效。");
        var bytes = ReadBoundedFile(path, MaxCatalogCacheBytes);
        JsonDocument envelope;
        try
        {
            envelope = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (JsonException error)
        {
            FailureLog.Write("mas.catalog.cache-json", error, level: FailureLog.Level.Warning);
            throw new InvalidDataException("组件目录缓存不是有效的 JSON。", error);
        }
        using (envelope)
        {
            var root = envelope.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("schema", out var schema) ||
                schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version != 1 ||
                !string.Equals(ReadStringElement(root, "tag"), TrustedCatalogTag, StringComparison.Ordinal) ||
                !root.TryGetProperty("bytes", out var byteCount) ||
                byteCount.ValueKind != JsonValueKind.Number || !byteCount.TryGetInt64(out var expectedBytes) ||
                expectedBytes is <= 0 or > MaxManifestBytes ||
                !root.TryGetProperty("manifest", out var manifestElement) ||
                manifestElement.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("组件目录缓存封装无效。");
            var digest = ReadStringElement(root, "sha256");
            if (!IsHash(digest)) throw new InvalidDataException("组件目录缓存摘要无效。");
            byte[] manifest;
            try
            {
                manifest = Convert.FromBase64String(manifestElement.GetString() ?? string.Empty);
            }
            catch (FormatException error)
            {
                FailureLog.Write("mas.catalog.cache-base64", error, level: FailureLog.Level.Warning);
                throw new InvalidDataException("组件目录缓存内容无效。", error);
            }
            if (manifest.Length != expectedBytes || manifest.Length > MaxManifestBytes ||
                !HashMatches(manifest, digest))
                throw new InvalidDataException("组件目录缓存大小或摘要不匹配。");
            var merged = Merge(baseline, ParseCatalog(manifest, TrustedCatalogTag, baseline, strict: true));
            merged.DisplayRevision = digest;
            return merged;
        }
    }

    private static byte[] ReadBoundedFile(string path, int limit)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.SequentialScan);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (true)
        {
            var read = input.Read(chunk, 0, chunk.Length);
            if (read == 0) break;
            if (buffer.Length + read > limit) throw new InvalidDataException("组件目录缓存过大。");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static void SaveCatalogCache(byte[] manifest)
    {
        if (manifest.Length is <= 0 or > MaxManifestBytes) return;
        var path = CatalogCachePath;
        var directory = Path.GetDirectoryName(path)!;
        var temp = Path.Combine(directory, $".catalog-{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
                (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
                throw new IOException("组件目录缓存路径不能是符号链接或重解析点。");
            var envelope = new JsonObject
            {
                ["schema"] = 1,
                ["tag"] = TrustedCatalogTag,
                ["sha256"] = Convert.ToHexString(SHA256.HashData(manifest)).ToLowerInvariant(),
                ["bytes"] = manifest.Length,
                ["manifest"] = Convert.ToBase64String(manifest),
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope);
            if (bytes.Length > MaxCatalogCacheBytes)
                throw new InvalidDataException("组件目录缓存封装过大。");
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
                       FileOptions.WriteThrough))
            {
                output.Write(bytes, 0, bytes.Length);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            FailureLog.Write("mas.manifest.cache-write", error, level: FailureLog.Level.Warning);
            throw new InvalidDataException(
                "在线组件目录已校验，但离线缓存写入失败；断网或重启后该在线目录不可用。请检查组件目录写权限和磁盘空间。",
                error);
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                FailureLog.Write("mas.manifest.cache-cleanup", error, level: FailureLog.Level.Info);
            }
        }
    }

    private static Catalog? LoadEmbedded()
    {
        try
        {
            using var stream = typeof(MasComponents).Assembly.GetManifestResourceStream("Yomori.MasComponents");
            if (stream is null) return null;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return ParseCatalog(buffer.ToArray(), requiredTag: null, baseline: null, strict: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            FailureLog.Write("mas.manifest", error);
            return null;
        }
    }

    private static AdminPolicy? LoadAdminPolicy()
    {
        try
        {
            using var stream = typeof(MasComponents).Assembly.GetManifestResourceStream(AdminPolicyResource);
            if (stream is null) return null;
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().Select(item => item.Name).OrderBy(name => name, StringComparer.Ordinal)
                    .SequenceEqual(new[] { "plugins", "version" }, StringComparer.Ordinal) == false ||
                !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var policyVersion) || policyVersion != ExecutionPolicyVersion ||
                !root.TryGetProperty("plugins", out var pluginsElement) || pluginsElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("内嵌 MAS 管理员权限策略格式无效");
            var plugins = new Dictionary<string, AdminPolicyPlugin>(StringComparer.Ordinal);
            foreach (var entry in pluginsElement.EnumerateObject())
            {
                if (!IsPackageName(entry.Name) || entry.Value.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"内嵌管理员策略包含无效插件：{entry.Name}");
                var fields = entry.Value.EnumerateObject().ToArray();
                if (fields.Length != 4 ||
                    !fields.Select(item => item.Name).OrderBy(name => name, StringComparer.Ordinal)
                        .SequenceEqual(new[] { "module", "ref", "repository", "script_type" }, StringComparer.Ordinal))
                    throw new InvalidDataException($"内嵌管理员策略字段无效：{entry.Name}");
                var module = ReadStringElement(entry.Value, "module");
                var scriptType = ReadStringElement(entry.Value, "script_type");
                var repository = ReadStringElement(entry.Value, "repository");
                var reference = ReadStringElement(entry.Value, "ref");
                if (!IsModule(module) || !IsText(scriptType, 80) ||
                    !IsAdminRepository(repository, out _) || !IsCommitSha(reference) ||
                    !plugins.TryAdd(entry.Name,
                        new AdminPolicyPlugin(entry.Name, module, scriptType, repository, reference)))
                    throw new InvalidDataException($"内嵌管理员策略条目无效：{entry.Name}");
            }
            if (plugins.Count == 0) throw new InvalidDataException("内嵌管理员策略没有受信插件");
            return new AdminPolicy(policyVersion, plugins);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            FailureLog.Write("mas.admin-policy", error);
            return null;
        }
    }

    private static bool IsAdminRepository(string value, out string repository)
    {
        const string prefix = "https://github.com/AUTO-MAS-Project/";
        repository = string.Empty;
        if (!value.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var name = value[prefix.Length..];
        if (name is "." or ".." || !IsRepoName(name) ||
            name.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            return false;
        repository = prefix + name;
        return true;
    }

    private static bool MatchesAdminPolicy(Package package) =>
        MatchesAdminPolicy(package.Name, package.Module, package.ScriptType, package.Source, package.Repository);

    private static bool MatchesAdminPolicy(string packageName, string module, string scriptType,
        string source, string repository)
    {
        if (EmbeddedAdminPolicy.Value is not { } policy || policy.Version != ExecutionPolicyVersion ||
            !policy.Plugins.TryGetValue(packageName, out var expected) ||
            !string.Equals(expected.Module, module, StringComparison.Ordinal) ||
            !string.Equals(expected.ScriptType, scriptType, StringComparison.Ordinal) ||
            !IsAdminRepository(expected.Repository, out var expectedRepository) ||
            !IsAdminRepository(repository, out var actualRepository) ||
            !string.Equals(actualRepository, expectedRepository, StringComparison.Ordinal))
            return false;
        return string.Equals(source, $"{expectedRepository}/tree/{expected.Ref}", StringComparison.Ordinal);
    }

    private static bool TryReadExecutionPolicy(JsonElement plugin, string name, string module, string scriptType,
        string source, string repository, Asset runtime, Asset pluginAsset,
        out bool inheritAdmin, out int policyVersion, out string reason)
    {
        inheritAdmin = false;
        policyVersion = ExecutionPolicyVersion;
        reason = string.Empty;
        if (!TryReadOptionalPolicyFields(plugin, out var privilege, out var treeDeclared,
                out var declaredPolicyVersion, out reason))
            return false;
        var privilegeDeclared = privilege.Length > 0;
        var policyDeclared = declaredPolicyVersion > 0;
        if (treeDeclared != privilegeDeclared || treeDeclared != policyDeclared)
        {
            reason = "tree_sha256、execution_privilege 与 policy_version 必须同时声明";
            return false;
        }
        if (!treeDeclared)
        {
            if (EmbeddedAdminPolicy.Value?.Plugins.ContainsKey(name) == true)
            {
                reason = "固定管理员插件缺少版本封条与执行权限档";
                return false;
            }
            return true;
        }
        inheritAdmin = privilege == ExecutionPrivilegeInheritAdmin;
        if (!IsHash(runtime.TreeSha256) || !IsHash(pluginAsset.TreeSha256))
        {
            reason = "组件清单缺少有效的运行时或插件 tree_sha256";
            return false;
        }
        policyVersion = declaredPolicyVersion;
        if (!inheritAdmin)
        {
            if (EmbeddedAdminPolicy.Value?.Plugins.ContainsKey(name) == true)
            {
                reason = "固定管理员插件不能降级为普通执行权限档";
                return false;
            }
            return true;
        }
        if (!MatchesAdminPolicy(name, module, scriptType, source, repository))
        {
            reason = "插件身份、来源或固定提交与内嵌管理员策略不一致";
            return false;
        }
        return true;
    }

    private static bool TryReadOptionalPolicyFields(JsonElement node, out string privilege,
        out bool treeDeclared, out int policyVersion, out string reason)
    {
        privilege = string.Empty;
        treeDeclared = false;
        policyVersion = 0;
        reason = string.Empty;
        if (node.ValueKind != JsonValueKind.Object) return true;
        if (node.TryGetProperty("tree_sha256", out var tree) && tree.ValueKind != JsonValueKind.Null)
        {
            if (tree.ValueKind != JsonValueKind.String || !IsHash(tree.GetString()))
            {
                reason = "tree_sha256 必须是 64 位小写 SHA-256";
                return false;
            }
            treeDeclared = true;
        }
        if (node.TryGetProperty("execution_privilege", out var privilegeElement) &&
            privilegeElement.ValueKind != JsonValueKind.Null)
        {
            if (privilegeElement.ValueKind != JsonValueKind.String)
            {
                reason = "execution_privilege 必须是字符串";
                return false;
            }
            privilege = privilegeElement.GetString() ?? string.Empty;
            if (privilege is not (ExecutionPrivilegeOrdinary or ExecutionPrivilegeInheritAdmin))
            {
                reason = "execution_privilege 只能是 ordinary 或 inherit-admin";
                return false;
            }
        }
        if (node.TryGetProperty("policy_version", out var policyElement) &&
            policyElement.ValueKind != JsonValueKind.Null)
        {
            if (policyElement.ValueKind != JsonValueKind.Number ||
                !policyElement.TryGetInt32(out policyVersion) || policyVersion != ExecutionPolicyVersion)
            {
                reason = "policy_version 与当前管理员策略不兼容";
                return false;
            }
        }
        return true;
    }

    private static bool TryReadInstalledExecutionPolicy(JsonObject node, Package target, string module,
        string scriptType, string source, string repository, Asset runtime, Asset plugin,
        int serviceCount, out bool inheritAdmin, out int policyVersion, out string reason)
    {
        inheritAdmin = false;
        policyVersion = ExecutionPolicyVersion;
        reason = string.Empty;
        var privilegeDeclared = false;
        var declaredPrivilege = string.Empty;
        if (node.TryGetPropertyValue("execution_privilege", out var privilegeNode) &&
            privilegeNode is not null)
        {
            if (privilegeNode is not JsonValue privilegeValue ||
                !privilegeValue.TryGetValue<string>(out declaredPrivilege) ||
                declaredPrivilege is not (ExecutionPrivilegeOrdinary or ExecutionPrivilegeInheritAdmin))
            {
                reason = "已安装元数据的 execution_privilege 无效";
                return false;
            }
            privilegeDeclared = true;
        }
        var policyDeclared = false;
        var declaredPolicyVersion = 0;
        if (node.TryGetPropertyValue("policy_version", out var policyNode) && policyNode is not null)
        {
            if (policyNode is not JsonValue policyValue ||
                !policyValue.TryGetValue<long>(out var parsedPolicyVersion) ||
                parsedPolicyVersion != ExecutionPolicyVersion)
            {
                reason = "已安装元数据的 policy_version 与当前策略不兼容";
                return false;
            }
            declaredPolicyVersion = checked((int)parsedPolicyVersion);
            policyDeclared = true;
        }
        if (privilegeDeclared != policyDeclared)
        {
            reason = "已安装元数据的 execution_privilege 与 policy_version 不完整";
            return false;
        }
        var treeDeclared = node.ContainsKey("tree_sha256");
        if (treeDeclared != privilegeDeclared)
        {
            reason = "已安装元数据的 tree_sha256 与执行权限档不完整";
            return false;
        }
        if (!privilegeDeclared)
        {
            if (target.InheritAdmin)
            {
                reason = "固定管理员插件缺少执行权限档元数据";
                return false;
            }
            if (target.Plugin.TreeSha256.Length > 0)
            {
                reason = "已封存插件缺少执行权限档元数据";
                return false;
            }
            return true;
        }
        var claimsAdmin = declaredPrivilege == ExecutionPrivilegeInheritAdmin;
        if (claimsAdmin != target.InheritAdmin)
        {
            reason = claimsAdmin
                ? "已安装组件的管理员档不在当前受信清单允许范围内"
                : "当前清单要求管理员档，但已安装元数据未记录同一权限档";
            return false;
        }
        if (!claimsAdmin)
        {
            if (!IsHash(runtime.TreeSha256) || !IsHash(plugin.TreeSha256))
            {
                reason = "已安装元数据的普通权限档缺少有效版本封条";
                return false;
            }
            policyVersion = declaredPolicyVersion;
            return true;
        }
        if (serviceCount > 0 || !MatchesAdminPolicy(target.Name, module, scriptType, source, repository) ||
            !IsHash(runtime.TreeSha256) || !IsHash(plugin.TreeSha256))
        {
            reason = "已安装组件的管理员档身份、服务或文件清单校验失败";
            return false;
        }
        inheritAdmin = true;
        policyVersion = declaredPolicyVersion;
        return true;
    }

    /// <summary>
    /// 在执行任何组件前重新核对版本封条。封条记录除根目录管理文件外的所有普通文件，
    /// 运行时、插件或依赖在解压后被替换时不会进入执行路径。
    /// </summary>
    internal static void VerifyExecutionFiles(Package package)
    {
        if (package is null) throw new ArgumentNullException(nameof(package));
        if (package.Community)
        {
            if (package.InheritAdmin || package.RequiresElevation)
                throw new InvalidDataException("社区插件不能使用管理员继承权限");
            VerifyExecutionAsset(package.Runtime, requireSeal: false, "运行时", new HashSet<string>(StringComparer.Ordinal));
            if (!MasCommunity.VerifyCommunityPackage(package, out var reason))
                throw new InvalidDataException(reason);
            return;
        }
        var verified = new HashSet<string>(StringComparer.Ordinal);
        VerifyExecutionAsset(package.Runtime, package.InheritAdmin, "运行时", verified);
        VerifyExecutionAsset(package.Plugin, package.InheritAdmin, $"插件 {package.Name}", verified);
        foreach (var service in package.ServicePlugins)
        {
            if (FindTarget(service.Package) is not { } target)
                throw new InvalidDataException($"MAS 服务依赖 {service.Package} 不在当前受信组件目录中");
            if (!IsHash(service.Hash) ||
                !string.Equals(target.Plugin.Hash, service.Hash, StringComparison.Ordinal))
                throw new InvalidDataException($"MAS 服务依赖 {service.Package} 的版本摘要与受信目录不一致");
            if (FindInstalled(target) is not { } dependency ||
                !string.Equals(dependency.Plugin.Hash, service.Hash, StringComparison.Ordinal))
                throw new InvalidDataException($"MAS 服务依赖 {service.Package} 未安装或文件校验失败");
            VerifyExecutionAsset(dependency.Runtime, package.InheritAdmin,
                $"服务依赖运行时 {service.Package}", verified);
            VerifyExecutionAsset(dependency.Plugin, package.InheritAdmin,
                $"服务依赖 {service.Package}", verified);
        }
    }

    private static void VerifyExecutionAsset(Asset asset, bool requireSeal, string label,
        HashSet<string> verified)
    {
        var directory = Path.GetFullPath(asset.DirectoryPath);
        var key = directory + "\0" + asset.Hash + "\0" + asset.TreeSha256;
        if (!verified.Add(key)) return;
        VerifyComponentAsset(asset, requireSeal, label);
    }

    private static void VerifyComponentAsset(Asset asset, bool requireSeal, string label,
        bool verifyLegacyLayout = true)
    {
        var directory = VerifyComponentDirectoryChain(asset, label);
        VerifyReadyDirectory(asset, directory, requireSeal, label, verifyLegacyLayout);
    }

    private static string VerifyComponentDirectoryChain(Asset asset, string label)
    {
        if (!IsAssetName(asset.Name) || !IsHash(asset.Hash))
            throw new InvalidDataException($"{label} 的组件目录标识无效");
        var root = Path.GetFullPath(ComponentRoot);
        var package = Path.GetFullPath(Path.Combine(root, asset.Name));
        var directory = Path.GetFullPath(Path.Combine(package, asset.Hash));
        if (!string.Equals(directory, Path.GetFullPath(asset.DirectoryPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{label} 的版本目录与受信组件根不一致");
        RequirePlainDirectory(root, $"{label} 组件根目录");
        RequirePlainDirectory(package, $"{label} 包目录");
        RequirePlainDirectory(directory, label);
        return directory;
    }

    private static void RequirePlainDirectory(string path, string label)
    {
        if (!Directory.Exists(path) || IsReparsePoint(path))
            throw new InvalidDataException($"{label} 不存在或包含重解析点");
    }

    private static void VerifyReadyDirectory(Asset asset, string directory, bool requireSeal, string label,
        bool verifyLegacyLayout = true)
    {
        if (!IsHash(asset.Hash))
            throw new InvalidDataException($"{label} 的版本摘要无效");
        var marker = Path.Combine(directory, ".ready");
        if (!File.Exists(marker) || IsReparsePoint(marker) || new FileInfo(marker).Length != asset.Hash.Length)
            throw new InvalidDataException($"{label} 安装标记与受信清单不一致");
        var markerBytes = ReadBoundedFile(marker, asset.Hash.Length);
        if (!string.Equals(Encoding.ASCII.GetString(markerBytes), asset.Hash, StringComparison.Ordinal))
            throw new InvalidDataException($"{label} 安装标记与受信清单不一致");
        if (asset.TreeSha256.Length > 0 || HasTreeSealEntry(directory))
        {
            if (asset.TreeSha256.Length > 0 && !IsHash(asset.TreeSha256))
                throw new InvalidDataException($"{label} 的 tree_sha256 无效");
            VerifySealedExecutionDirectory(directory, asset, label);
            return;
        }
        if (requireSeal)
            throw new InvalidDataException($"{label} 缺少版本封条摘要，不能沿用管理员权限执行");
        if (verifyLegacyLayout)
            VerifyLegacyExecutionDirectory(directory, asset, label);
        else if (!IsPlainDescendant(directory, asset.Entry, finalDirectory: false))
            throw new InvalidDataException($"{label} 入口不是普通文件");
    }

    private static void VerifySealedExecutionDirectory(string directory, Asset asset, string label)
    {
        var expectedTree = asset.TreeSha256;
        var sealPath = Path.Combine(directory, TreeSealFile);
        if (!File.Exists(sealPath) || IsReparsePoint(sealPath))
            throw new InvalidDataException($"{label} 缺少版本封条");
        var seal = ReadBoundedFile(sealPath, MaxTreeSealBytes);
        if (seal.Length == 0 || (expectedTree.Length > 0 && !HashMatches(seal, expectedTree)))
            throw new InvalidDataException($"{label} 版本封条摘要不匹配");
        var expected = ParseTreeSeal(seal, label);
        var directories = new HashSet<string>(StringComparer.Ordinal);
        var actual = EnumeratePlainFiles(directory, label, directories);
        var expectedDirectories = ExpectedTreeDirectories(expected);
        foreach (var relative in directories)
        {
            if (!expectedDirectories.Contains(relative))
                throw new InvalidDataException($"{label} 包含未封存目录：{relative}");
        }
        foreach (var relative in actual.Keys)
        {
            if (IsRootManagement(relative)) continue;
            if (!expected.TryGetValue(relative, out var digest))
                throw new InvalidDataException($"{label} 包含未封存文件：{relative}");
            if (!string.Equals(digest, HashFile(actual[relative]), StringComparison.Ordinal))
                throw new InvalidDataException($"{label} 文件摘要与版本封条不一致：{relative}");
        }
        if (actual.Keys.Count(relative => !IsRootManagement(relative)) != expected.Count)
            throw new InvalidDataException($"{label} 文件缺失或版本封条不一致");
        if (!expected.Keys.Any(relative =>
                !relative.Contains('/') &&
                relative.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"{label} 版本封条缺少许可文件");
        if (!expected.ContainsKey(asset.Entry))
            throw new InvalidDataException($"{label} 入口缺少版本封条记录");
        if (asset.Name == "mas-runtime" && !expected.ContainsKey("python312._pth"))
            throw new InvalidDataException($"{label} 缺少私有 Python 启动配置");
    }

    private static bool HasTreeSealEntry(string directory) =>
        Directory.EnumerateFileSystemEntries(directory)
            .Any(path => string.Equals(Path.GetFileName(path), TreeSealFile, StringComparison.Ordinal));

    private static Dictionary<string, string> ParseTreeSeal(byte[] bytes, string label)
    {
        if (bytes.Length == 0 || bytes.Length > MaxTreeSealBytes || bytes[^1] != (byte)'\n')
            throw new InvalidDataException($"{label} 版本封条格式无效");
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        byte[]? previous = null;
        var start = 0;
        for (var index = 0; index < bytes.Length; index++)
        {
            if (bytes[index] != (byte)'\n') continue;
            if (index - start < 67 || bytes[start + 64] != (byte)' ' ||
                bytes[start + 65] != (byte)' ')
                throw new InvalidDataException($"{label} 版本封条行格式无效");
            var digest = Encoding.ASCII.GetString(bytes, start, 64);
            if (!IsHash(digest))
                throw new InvalidDataException($"{label} 版本封条文件摘要无效");
            var pathBytes = bytes[(start + 66)..index];
            if (previous is not null && previous.AsSpan().SequenceCompareTo(pathBytes) >= 0)
                throw new InvalidDataException($"{label} 版本封条路径未排序或重复");
            previous = pathBytes;
            string relative;
            try
            {
                relative = new UTF8Encoding(false, true).GetString(pathBytes);
            }
            catch (DecoderFallbackException error)
            {
                FailureLog.Write("mas.execution.tree-path-utf8", error, level: FailureLog.Level.Warning);
                throw new InvalidDataException($"{label} 版本封条路径不是 UTF-8", error);
            }
            if (!IsValidTreeRelativePath(relative) || IsRootManagement(relative) ||
                entries.ContainsKey(relative) || entries.Count >= MaxTreeFiles)
                throw new InvalidDataException($"{label} 版本封条路径无效：{relative}");
            entries[relative] = digest;
            start = index + 1;
        }
        if (entries.Count == 0) throw new InvalidDataException($"{label} 版本封条为空");
        return entries;
    }

    private static HashSet<string> ExpectedTreeDirectories(IReadOnlyDictionary<string, string> entries)
    {
        var directories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relative in entries.Keys)
        {
            for (var slash = relative.IndexOf('/'); slash >= 0; slash = relative.IndexOf('/', slash + 1))
                directories.Add(relative[..slash]);
        }
        return directories;
    }

    private static Dictionary<string, string> EnumeratePlainFiles(string root, string label,
        HashSet<string>? directories = null)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        void Visit(string current, string prefix)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(current))
            {
                if (IsReparsePoint(path))
                    throw new InvalidDataException($"{label} 目录包含重解析点：{path}");
                var name = Path.GetFileName(path);
                var relative = prefix.Length == 0 ? name : prefix + "/" + name;
                if (!IsValidTreeRelativePath(relative))
                    throw new InvalidDataException($"{label} 目录包含无效路径：{relative}");
                if (Directory.Exists(path))
                {
                    directories?.Add(relative);
                    Visit(path, relative);
                    continue;
                }
                if (!File.Exists(path) || files.Count >= MaxTreeFiles)
                    throw new InvalidDataException($"{label} 包含不支持的文件类型或文件过多：{relative}");
                files[relative] = path;
            }
        }
        Visit(root, string.Empty);
        return files;
    }

    internal static void PrepareTreeSeal(string directory, Asset asset)
    {
        if (asset.TreeSha256.Length == 0) return;
        if (!IsHash(asset.TreeSha256))
            throw new InvalidDataException("组件清单的 tree_sha256 无效");
        var files = EnumeratePlainFiles(directory, "组件安装目录");
        var entries = new List<(byte[] Path, string Digest, string Relative)>();
        foreach (var (relative, path) in files)
        {
            if (IsRootManagement(relative))
                throw new InvalidDataException($"组件归档包含保留的版本管理文件：{relative}");
            entries.Add((new UTF8Encoding(false, true).GetBytes(relative), HashFile(path), relative));
        }
        if (entries.Count == 0)
            throw new InvalidDataException("组件归档没有可封存文件");
        entries.Sort((left, right) => left.Path.AsSpan().SequenceCompareTo(right.Path));
        using var output = new MemoryStream();
        foreach (var (pathBytes, digest, _) in entries)
        {
            if (output.Length + digest.Length + pathBytes.Length + 3 > MaxTreeSealBytes)
                throw new InvalidDataException("组件版本封条超过大小上限");
            output.Write(Encoding.ASCII.GetBytes(digest));
            output.WriteByte((byte)' ');
            output.WriteByte((byte)' ');
            output.Write(pathBytes);
            output.WriteByte((byte)'\n');
        }
        var manifest = output.ToArray();
        if (!HashMatches(manifest, asset.TreeSha256))
            throw new InvalidDataException("组件文件树摘要与受信清单不一致");
        File.WriteAllBytes(Path.Combine(directory, TreeSealFile), manifest);
    }

    private static void VerifyLegacyExecutionDirectory(string directory, Asset asset, string label)
    {
        if (!IsPlainDescendant(directory, asset.Entry, finalDirectory: false))
            throw new InvalidDataException($"{label} 入口不是普通文件");
        if (!HasPlainLicenseFile(directory))
            throw new InvalidDataException($"{label} 缺少许可文件");
        if (asset.Name == "mas-runtime" && !File.Exists(Path.Combine(directory, "python312._pth")))
            throw new InvalidDataException($"{label} 缺少私有 Python 启动配置");
    }

    private static bool HasPlainLicenseFile(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory)
                .Any(path => Path.GetFileName(path).StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase) &&
                             !IsReparsePoint(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.execution.license", error);
            return false;
        }
    }

    private static bool IsPlainDescendant(string directory, string relative, bool finalDirectory)
    {
        var parts = relative.Split('/');
        if (parts.Length == 0 || parts.Any(part => part.Length == 0 || part is "." or ".."))
            return false;
        var current = directory;
        for (var index = 0; index < parts.Length; index++)
        {
            current = Path.Combine(current, parts[index]);
            if (IsReparsePoint(current)) return false;
            var isLast = index == parts.Length - 1;
            if (isLast && !finalDirectory) return File.Exists(current);
            if (!Directory.Exists(current)) return false;
        }
        return true;
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static bool IsRootManagement(string relative) =>
        relative is ".ready" or ".component.json" or TreeSealFile;

    private static bool IsValidTreeRelativePath(string relative)
    {
        if (string.IsNullOrEmpty(relative) || relative.Contains('\\') || relative.Contains(':') ||
            relative[0] == '/' || relative.Any(ch => ch < 32 || ch == '\u007f'))
            return false;
        return relative.Split('/').All(part => part.Length > 0 && part is not "." and not "..");
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.execution.reparse", error, level: FailureLog.Level.Info);
            return true;
        }
    }

    internal static string SdkVersion => Current?.Sdk ?? string.Empty;
    internal static string BackendVersion => Current is { RuntimeTag.Length: > 0 } catalog &&
        char.IsAsciiDigit(catalog.RuntimeTag[0]) && catalog.RuntimeTag.Any(ch => ch == '.')
        ? catalog.RuntimeTag : SdkVersion;
    internal static Asset? RuntimeAsset => Current?.Runtime;
    internal static string RuntimeHash => Current?.Runtime.Hash ?? string.Empty;

    internal static IReadOnlyList<Package> All()
    {
        var catalog = Current;
        return catalog is null ? Array.Empty<Package>() : catalog.Packages.Values.ToArray();
    }

    internal static Package? Find(string name) =>
        FindTarget(name) is { } target ? SelectInstalledOrTarget(target) : null;

    /// <summary>最近一次后台检查的界面提示，不得用作安装或执行授权。</summary>
    internal sealed record DisplayStatus(Package? Installed, long MissingBytes, bool BundledRuntimeNeeded);

    private sealed class DisplayProbe(Catalog catalog)
    {
        // Per scan only: the same trusted runtime is shared by the different plug-ins.
        private readonly Dictionary<Asset, bool> _readiness = new();
        internal Catalog Catalog { get; } = catalog;

        internal bool IsReady(Asset asset)
        {
            if (!_readiness.TryGetValue(asset, out var ready))
                _readiness[asset] = ready = asset.Ready;
            return ready;
        }
    }

    // Exposes only the runtime verified by the existing background probe, never a path from the market.
    internal sealed record DisplayRuntime(string Root, string Sdk);
    internal static DisplayRuntime? GetVerifiedDisplayRuntime() => Volatile.Read(ref _displayRuntime);

    internal sealed record DisplayPreviewSnapshot(DisplayRuntime Runtime, Package[] Installed);
    internal static DisplayPreviewSnapshot? GetVerifiedPreviewSnapshot()
    {
        // Take a coherent read of metadata that the existing probe already verified.
        // Never use the result as install/execute authority.
        lock (DisplayGate)
        {
            if (_displayRuntime is not { } runtime || _displayStatuses is not { } statuses) return null;
            return new DisplayPreviewSnapshot(runtime,
                statuses.Values.Select(status => status.Installed).OfType<Package>().ToArray());
        }
    }

    private static bool ReadyForProbe(Asset asset, DisplayProbe? probe) =>
        probe is null ? asset.Ready : probe.IsReady(asset);

    internal static DisplayStatus? GetDisplayStatus(string name)
    {
        var statuses = Volatile.Read(ref _displayStatuses);
        return statuses is not null && statuses.TryGetValue(name, out var status) ? status : null;
    }

    internal static Task RefreshDisplayStatusesAsync()
    {
        lock (DisplayGate)
        {
            var generation = _displayGeneration;
            if (_scheduledDisplayGeneration == generation) return _displayScan;
            _scheduledDisplayGeneration = generation;
            var previous = _displayScan;
            return _displayScan = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                lock (DisplayGate)
                    if (generation != _displayGeneration) return;

                try
                {
                    var results = new Dictionary<string, DisplayStatus>(StringComparer.Ordinal);
                    DisplayRuntime? displayRuntime = null;
                    if (Current is { } catalog)
                    {
                        var probe = new DisplayProbe(catalog);
                        foreach (var target in catalog.Packages.Values)
                        {
                            var installed = IsPackageReady(target, probe)
                                ? target : FindInstalled(target, probe: probe);
                            var missing = installed?.Plugin.Hash == target.Plugin.Hash
                                ? 0 : MissingPackageBytes(target, probe);
                            results.Add(target.Name, new DisplayStatus(installed, missing,
                                !probe.IsReady(target.Runtime) && HasBundledArchiveCandidate(target.Runtime)));
                        }
                        if (catalog.Runtime.TreeSha256.Length != 0 && probe.IsReady(catalog.Runtime))
                            displayRuntime = new DisplayRuntime(catalog.Runtime.DirectoryPath, catalog.Sdk);
                    }
                    lock (DisplayGate)
                    {
                        if (generation == _displayGeneration)
                        {
                            Volatile.Write(ref _displayRuntime, displayRuntime);
                            Volatile.Write(ref _displayStatuses, results);
                        }
                    }
                }
                catch (Exception error)
                {
                    FailureLog.Write("mas.display-status", error, level: FailureLog.Level.Warning);
                }
            });
        }
    }

    internal static void InvalidateDisplayStatuses()
    {
        lock (DisplayGate)
        {
            _displayGeneration++;
            Volatile.Write(ref _displayStatuses, null);
            Volatile.Write(ref _displayRuntime, null);
        }
    }

    // Task creation or an explicit component action can request the current, uncached result.
    // It can still recover an interrupted install, so never run it from a UI event synchronously.
    internal static Task<Package?> FindReadyForActionAsync(string name) => Task.Run(() =>
        Find(name) is { Ready: true } package ? package : null);

    private static Package SelectInstalledOrTarget(Package target) =>
        target.Ready ? target : FindInstalled(target) ?? target;

    // Only the background presentation scan passes a DisplayProbe. All authoritative callers
    // use current files and the normal recovery, trust, and execution checks.
    private static bool IsPackageReady(Package package, DisplayProbe? probe = null)
    {
        if (package.Community) return MasCommunity.VerifyCommunityPackage(package, out _);
        if (!ReadyForProbe(package.Runtime, probe) || !ReadyForProbe(package.Plugin, probe)) return false;
        if (package.ServicePlugins.Count == 0) return true;
        if ((probe?.Catalog ?? Current) is not { } catalog) return false;
        var visited = new HashSet<string>(StringComparer.Ordinal) { PackageNodeKey(package) };
        var pending = new Stack<Package>();
        pending.Push(package);
        while (pending.Count > 0)
        {
            var owner = pending.Pop();
            foreach (var item in owner.ServicePlugins)
            {
                if (!TryResolveTrustedServiceDependency(owner, item, catalog, out var dependency, out _, probe))
                    return false;
                if (visited.Add(PackageNodeKey(dependency))) pending.Push(dependency);
            }
        }
        return true;
    }

    private static long MissingPackageBytes(Package package, DisplayProbe? probe = null)
    {
        if (package.Community)
        {
            if (package.Ready) return 0;
            long communityMissing = 0;
            if (!package.Runtime.Ready && !HasBundledArchiveCandidate(package.Runtime))
                communityMissing += package.Runtime.Bytes;
            if (!package.Plugin.Ready) communityMissing += package.Plugin.Bytes;
            if (package.Environment is { Ready: false } environment) communityMissing += environment.Bytes;
            return communityMissing;
        }
        long total = ReadyForProbe(package.Runtime, probe) || HasBundledArchiveCandidate(package.Runtime) ? 0 : package.Runtime.Bytes;
        if (!ReadyForProbe(package.Plugin, probe)) total += package.Plugin.Bytes;
        if ((probe?.Catalog ?? Current) is not { } catalog || package.ServicePlugins.Count == 0) return total;
        var visited = new HashSet<string>(StringComparer.Ordinal) { PackageNodeKey(package) };
        var pending = new Stack<Package>();
        pending.Push(package);
        while (pending.Count > 0)
        {
            var owner = pending.Pop();
            foreach (var item in owner.ServicePlugins)
            {
                if (!TryGetTrustedServiceTarget(owner, item, catalog, out var target, out _, out _))
                    continue;
                if (string.Equals(item.Hash, target.Plugin.Hash, StringComparison.Ordinal))
                {
                    if (!visited.Add(PackageNodeKey(target))) continue;
                    if (!ReadyForProbe(target.Plugin, probe))
                        total += target.Plugin.Bytes;
                    pending.Push(target);
                    continue;
                }
                if (!visited.Add(target.Name + "\0" + item.Hash)) continue;
                if (!TryReadInstalledPackage(target, item.Hash, out var installed, out _, requireRuntime: false, probe: probe))
                    continue;
                if (!ReadyForProbe(installed.Plugin, probe)) total += installed.Plugin.Bytes;
                pending.Push(installed);
            }
        }
        return total;
    }

    private static string PackageNodeKey(Package package) => package.Name + "\0" + package.Plugin.Hash;

    /// <summary>合并内置清单与本次已验证在线清单后的目标版本。</summary>
    internal static Package? FindTarget(string name)
    {
        if (!IsName(name) || Current is not { } catalog || !catalog.Packages.TryGetValue(name, out var package))
            return null;
        return package;
    }

    /// <summary>
    /// 跨机执行前核对当前目标版本与目标代理编译时内嵌清单完全一致，并递归核对服务依赖。
    /// 不匹配时要求双方更新到同一构建，不放宽信任，也不静默回退到旧版本。
    /// </summary>
    internal static void RequireRemoteCompatible(Package package)
    {
        if (package is null) throw new ArgumentNullException(nameof(package));
        if (Embedded.Value is not { } embedded)
            throw new InvalidOperationException(
                "当前构建缺少内嵌 MAS 组件清单，无法跨机执行；请将主控端和目标端更新到同一构建后重新连接再试。");
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<Package>();
        pending.Push(package);
        while (pending.Count > 0)
        {
            var actual = pending.Pop();
            var key = actual.Name + "\0" + actual.Plugin.Hash;
            if (!visited.Add(key)) continue;
            if (visited.Count > MaxInstallGraphNodes)
                throw RemoteIncompatible(actual.Name, "服务依赖数量超过跨机执行限制");
            if (!embedded.Packages.TryGetValue(actual.Name, out var expected))
                throw RemoteIncompatible(actual.Name, "该插件不在当前构建的内嵌清单中");
            var difference = RemoteContractDifference(expected, actual);
            if (difference is not null) throw RemoteIncompatible(actual.Name, difference);
            foreach (var service in expected.ServicePlugins)
            {
                if (FindTarget(service.Package) is not { } dependency)
                    throw RemoteIncompatible(actual.Name,
                        $"服务依赖 {service.Package} 不在当前受信组件目录中");
                if (!string.Equals(dependency.Plugin.Hash, service.Hash, StringComparison.Ordinal))
                    throw RemoteIncompatible(service.Package,
                        $"服务依赖摘要 {service.Hash[..12]} 与内嵌清单不一致");
                pending.Push(dependency);
            }
        }
    }

    private static string? RemoteContractDifference(Package expected, Package actual)
    {
        if (!SameAsset(expected.Runtime, actual.Runtime))
            return "私有运行时的摘要、大小或入口不一致";
        if (!SameAsset(expected.Plugin, actual.Plugin))
            return "插件归档的摘要、大小或入口不一致";
        if (!string.Equals(expected.Version, actual.Version, StringComparison.Ordinal))
            return $"插件版本 {actual.Version} 与内嵌版本 {expected.Version} 不一致";
        if (!string.Equals(expected.Module, actual.Module, StringComparison.Ordinal))
            return $"插件模块 {actual.Module} 与内嵌模块 {expected.Module} 不一致";
        if (!string.Equals(expected.ScriptType, actual.ScriptType, StringComparison.Ordinal) ||
            !string.Equals(expected.PluginId, actual.PluginId, StringComparison.Ordinal))
            return "脚本类型或插件标识与内嵌清单不一致";
        if (expected.SupportsExecution != actual.SupportsExecution ||
            expected.SupportsMainExecution != actual.SupportsMainExecution ||
            expected.RequiresElevation != actual.RequiresElevation ||
            expected.InheritAdmin != actual.InheritAdmin ||
            expected.PolicyVersion != actual.PolicyVersion ||
            !expected.SupportedModes.SequenceEqual(actual.SupportedModes, StringComparer.Ordinal))
            return "执行能力、提权要求、权限策略或支持模式与内嵌清单不一致";
        if (!expected.Dependencies.SequenceEqual(actual.Dependencies, StringComparer.Ordinal))
            return "依赖声明与内嵌清单不一致";
        if (!string.Equals(expected.License, actual.License, StringComparison.Ordinal) ||
            !string.Equals(expected.Source, actual.Source, StringComparison.Ordinal) ||
            !string.Equals(expected.Repository, actual.Repository, StringComparison.Ordinal) ||
            !expected.Permissions.SequenceEqual(actual.Permissions, StringComparer.Ordinal) ||
            !string.Equals(expected.RuntimeLicense, actual.RuntimeLicense, StringComparison.Ordinal) ||
            !string.Equals(expected.RuntimeSource, actual.RuntimeSource, StringComparison.Ordinal) ||
            !expected.RuntimePermissions.SequenceEqual(actual.RuntimePermissions, StringComparer.Ordinal))
            return "来源、许可或权限声明与内嵌清单不一致";
        if (expected.ServicePlugins.Count != actual.ServicePlugins.Count)
            return "服务插件依赖数量与内嵌清单不一致";
        for (var index = 0; index < expected.ServicePlugins.Count; index++)
        {
            var wanted = expected.ServicePlugins[index];
            var found = actual.ServicePlugins[index];
            if (!string.Equals(wanted.Name, found.Name, StringComparison.Ordinal) ||
                !string.Equals(wanted.Module, found.Module, StringComparison.Ordinal) ||
                !string.Equals(wanted.Phase, found.Phase, StringComparison.Ordinal) ||
                !string.Equals(wanted.Package, found.Package, StringComparison.Ordinal) ||
                !string.Equals(wanted.Hash, found.Hash, StringComparison.Ordinal) ||
                !SameConfig(wanted.Config, found.Config))
                return $"服务依赖 {wanted.Name} 的条目、摘要、阶段或配置与内嵌清单不一致";
        }
        return null;
    }

    private static bool SameAsset(Asset left, Asset right) =>
        string.Equals(left.Name, right.Name, StringComparison.Ordinal) &&
        string.Equals(left.Hash, right.Hash, StringComparison.Ordinal) &&
        left.Bytes == right.Bytes &&
        string.Equals(left.Entry, right.Entry, StringComparison.Ordinal) &&
        string.Equals(left.TreeSha256, right.TreeSha256, StringComparison.Ordinal);

    private static bool SameConfig(JsonObject? left, JsonObject? right) =>
        left is null ? right is null : right is not null && JsonNode.DeepEquals(left, right);

    private static InvalidOperationException RemoteIncompatible(string packageName, string detail) =>
        new($"MAS 跨机组件 {packageName} 与目标代理内嵌清单不一致：{detail}。" +
            "请将主控端和目标端更新到同一构建后重新连接再试。");

    /// <summary>
    /// 从固定 GitHub Release 下载并验证 schema 2 组件清单，替换当前内存中的在线目录。
    /// 失败时不修改现有结果，调用方可继续使用在线目录或内嵌清单。
    /// </summary>
    internal static async Task<int> RefreshCatalogAsync(UpdateNetworkSettings network, CancellationToken token)
    {
        if (Embedded.Value is not { } baseline)
            throw new InvalidDataException("当前构建缺少内嵌受信清单，无法验证在线组件目录。");
        await RefreshGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            var bytes = await DownloadTrustedCatalogAsync(network, token).ConfigureAwait(false);
            var remote = ParseCatalog(bytes, TrustedCatalogTag, baseline, strict: true);
            var merged = Merge(baseline, remote);
            SaveCatalogCache(bytes);
            merged.DisplayRevision = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var displayChanged = !string.Equals(Current?.DisplayRevision, merged.DisplayRevision, StringComparison.Ordinal);
            Volatile.Write(ref _active, merged);
            if (displayChanged) InvalidateDisplayStatuses();
            return merged.Packages.Count;
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    internal static void ResetCatalogForTests() => ResetCatalog();

    private static void ResetCatalog()
    {
        Volatile.Write(ref _active, null);
        Volatile.Write(ref _initialCatalog, new Lazy<Catalog?>(LoadInitialCatalog, isThreadSafe: true));
        InvalidateDisplayStatuses();
    }

    private static async Task<byte[]> DownloadTrustedCatalogAsync(UpdateNetworkSettings network, CancellationToken token)
    {
        var client = UpdateService.NetworkClient(network, allowAutoRedirect: false);
        var uri = new Uri(TrustedCatalogUrl);
        for (var hop = 0; hop < 5; hop++)
        {
            using var response = await client
                .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (hop == 4 || response.Headers.Location is not { } location)
                    throw new InvalidDataException("受信组件目录重定向无效或次数过多。");
                var next = new Uri(uri, location);
                if (!IsTrustedCatalogLocation(next))
                    throw new InvalidDataException("受信组件目录跳转到了未受信任的地址。");
                uri = next;
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > MaxManifestBytes)
                throw new InvalidDataException("受信组件目录过大。");
            await response.Content.LoadIntoBufferAsync(MaxManifestBytes).WaitAsync(token).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            if (bytes.Length is <= 0 or > MaxManifestBytes)
                throw new InvalidDataException("受信组件目录大小无效。");
            return bytes;
        }
        throw new InvalidDataException("受信组件目录重定向次数过多。");
    }

    private static bool IsTrustedCatalogLocation(Uri next)
    {
        if (next.Scheme != Uri.UriSchemeHttps || !next.IsDefaultPort || next.UserInfo.Length != 0 ||
            next.Fragment.Length != 0)
            return false;
        if (next.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            return next.Query.Length == 0 &&
                next.AbsolutePath.Equals("/AITNR/Yomori/releases/download/mas-catalog-v1/mas-components.json",
                    StringComparison.Ordinal);
        return TrustedCatalogAssetHosts.Contains(next.Host, StringComparer.OrdinalIgnoreCase);
    }

    private static Catalog Merge(Catalog baseline, Catalog remote)
    {
        var packages = new Dictionary<string, Package>(baseline.Packages, StringComparer.Ordinal);
        foreach (var (name, package) in remote.Packages) packages[name] = package;
        return new Catalog(baseline.RuntimeTag, baseline.Sdk, baseline.Runtime, baseline.RuntimeLicense, baseline.RuntimeSource,
            baseline.RuntimePermissions, packages);
    }

    private static Catalog ParseCatalog(byte[] bytes, string? requiredTag, Catalog? baseline, bool strict)
    {
        if (bytes.Length is <= 0 or > MaxManifestBytes)
            throw new InvalidDataException("组件清单大小无效。");
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException error)
        {
            FailureLog.Write("mas.manifest.json", error, level: FailureLog.Level.Info);
            throw new InvalidDataException("组件清单不是有效的 JSON。", error);
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("schema", out var schema) ||
                schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var schemaVersion) ||
                schemaVersion != 2)
                throw new InvalidDataException("组件清单版本不是受支持的 schema 2。");
            var tag = ReadStringElement(root, "tag");
            if (!IsSafeTag(tag)) throw new InvalidDataException("组件清单发布标签无效。");
            if (requiredTag is not null && !string.Equals(tag, requiredTag, StringComparison.Ordinal))
                throw new InvalidDataException("组件清单发布标签与受信标签不一致。");
            var sdk = ReadStringElement(root, "sdk");
            if (!IsText(sdk, 40)) throw new InvalidDataException("组件清单缺少有效 SDK 版本。");
            if (!root.TryGetProperty("runtime", out var runtime) || runtime.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("组件清单缺少私有运行时。");
            var runtimeAsset = ReadAsset("mas-runtime", runtime, "python.exe");
            if (runtimeAsset is null || !IsText(ReadStringElement(runtime, "license"), 120) ||
                !IsTrustedPluginSource(ReadStringElement(runtime, "source")))
                throw new InvalidDataException("组件清单私有运行时条目无效。");
            var runtimePermissions = ReadStringArray(runtime, "permissions");
            if (runtimePermissions.Length == 0 || runtimePermissions.Any(item => !IsText(item, 400)))
                throw new InvalidDataException("组件清单私有运行时权限无效。");
            if (!string.Equals(ReadStringElement(runtime, "sdk"), sdk, StringComparison.Ordinal))
                throw new InvalidDataException("组件清单私有运行时 SDK 与清单不一致。");

            if (baseline is not null)
            {
                if (!string.Equals(sdk, baseline.Sdk, StringComparison.Ordinal) ||
                    runtimeAsset.Hash != baseline.Runtime.Hash ||
                    runtimeAsset.Bytes != baseline.Runtime.Bytes ||
                    !string.Equals(runtimeAsset.Entry, baseline.Runtime.Entry, StringComparison.Ordinal) ||
                    !string.Equals(runtimeAsset.TreeSha256, baseline.Runtime.TreeSha256, StringComparison.Ordinal))
                    throw new InvalidDataException("在线组件清单与当前构建的 SDK 或运行时哈希不兼容。");
            }

            if (!root.TryGetProperty("plugins", out var plugins) || plugins.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("组件清单缺少 plugins 表。");
            var remotePackages = new Dictionary<string, Package>(StringComparer.Ordinal);
            var rawPlugins = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var entry in plugins.EnumerateObject())
            {
                if (!IsPackageName(entry.Name))
                {
                    if (strict) throw new InvalidDataException($"组件包名无效：{entry.Name}");
                    FailureLog.Write("mas.manifest.entry", level: FailureLog.Level.Warning);
                    continue;
                }
                if (TryReadPackage(root, entry.Name, entry.Value, out var package))
                {
                    remotePackages[entry.Name] = package;
                    rawPlugins[entry.Name] = entry.Value;
                }
                else if (strict)
                {
                    throw new InvalidDataException($"组件清单条目无效：{entry.Name}");
                }
                else
                {
                    FailureLog.Write("mas.manifest.entry", level: FailureLog.Level.Warning);
                }
            }

            var available = new Dictionary<string, Package>(StringComparer.Ordinal);
            if (baseline is not null)
            {
                foreach (var (name, package) in baseline.Packages) available[name] = package;
            }
            foreach (var (name, package) in remotePackages) available[name] = package;
            var refs = ReadServiceRefs(root, available, strict);
            foreach (var (name, raw) in rawPlugins)
            {
                try
                {
                    var servicePlugins = ReadServicePlugins(raw, name, available, refs);
                    remotePackages[name] = remotePackages[name] with { ServicePlugins = servicePlugins };
                }
                catch (InvalidDataException error) when (!strict)
                {
                    FailureLog.Write("mas.manifest.service-plugins", error, level: FailureLog.Level.Warning);
                }
            }
            return new Catalog(tag, sdk, runtimeAsset, ReadStringElement(runtime, "license"),
                ReadStringElement(runtime, "source"), runtimePermissions, remotePackages);
        }
    }

    private static Dictionary<string, ServiceRef> ReadServiceRefs(JsonElement root,
        IReadOnlyDictionary<string, Package> packages, bool strict)
    {
        var refs = new Dictionary<string, ServiceRef>(StringComparer.Ordinal);
        if (!root.TryGetProperty("services", out var services) || services.ValueKind == JsonValueKind.Null)
            return refs;

        var moduleIndex = new Dictionary<string, Package>(StringComparer.Ordinal);
        foreach (var group in packages.Values.GroupBy(package => package.Module, StringComparer.Ordinal))
        {
            if (group.Key.Length > 0 && group.Count() == 1) moduleIndex[group.Key] = group.First();
        }

        Package? ResolvePackage(string value)
        {
            if (packages.TryGetValue(value, out var package)) return package;
            if (moduleIndex.TryGetValue(value, out package)) return package;
            var matches = packages.Values.Where(item => item.PluginId == value).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        bool Register(string alias, Package package, string? hashHint = null)
        {
            if (string.IsNullOrWhiteSpace(alias)) return true;
            if (!string.IsNullOrEmpty(hashHint))
            {
                if (!IsHash(hashHint) || !string.Equals(hashHint, package.Plugin.Hash, StringComparison.Ordinal))
                    return false;
            }
            var reference = new ServiceRef(package.Name, package.Plugin.Hash);
            if (refs.TryGetValue(alias, out var previous) && previous != reference) return false;
            refs[alias] = reference;
            return true;
        }

        bool RegisterPackage(string alias, Package package, string? hashHint, string? extraAlias)
        {
            if (!Register(alias, package, hashHint) || !Register(package.Name, package) ||
                !Register(package.Module, package) || !Register(package.PluginId, package))
                return false;
            return string.IsNullOrWhiteSpace(extraAlias) || Register(extraAlias, package);
        }

        bool AddString(string alias, string value)
        {
            var package = ResolvePackage(value);
            if (package is not null) return RegisterPackage(alias, package, null, null);
            if (packages.TryGetValue(alias, out package) && IsHash(value))
                return RegisterPackage(alias, package, value, null);
            package = ResolvePackage(alias);
            return package is not null && IsHash(value) && RegisterPackage(alias, package, value, null);
        }

        bool AddObject(string alias, JsonElement value, int depth)
        {
            if (depth > 2 || value.ValueKind != JsonValueKind.Object) return false;
            var packageText = ReadFirstString(value, "plugin_package", "package", "package_name", "packageName");
            var hashText = ReadFirstString(value, "plugin_hash", "hash", "sha256", "pluginHash");
            var extraAlias = ReadFirstString(value, "plugin_name", "service", "service_name", "name");
            Package? package = packageText.Length > 0 ? ResolvePackage(packageText) : null;
            if (package is null && packages.TryGetValue(alias, out var byAlias)) package = byAlias;
            if (package is null && ReadFirstString(value, "module").Length > 0)
                package = ResolvePackage(ReadFirstString(value, "module"));
            if (package is not null)
                return RegisterPackage(alias, package, hashText, extraAlias);

            var found = false;
            foreach (var property in value.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                {
                    if (!AddString(property.Name, ReadString(property.Value))) return false;
                    found = true;
                }
                else if (property.Value.ValueKind == JsonValueKind.Object)
                {
                    if (!AddObject(property.Name, property.Value, depth + 1)) return false;
                    found = true;
                }
            }
            return found;
        }

        bool AddEntry(string alias, JsonElement value)
        {
            return value.ValueKind switch
            {
                JsonValueKind.String => AddString(alias, ReadString(value)),
                JsonValueKind.Object => AddObject(alias, value, 0),
                _ => false,
            };
        }

        if (services.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in services.EnumerateObject())
            {
                if (AddEntry(property.Name, property.Value)) continue;
                if (strict) throw new InvalidDataException("组件清单 services 表条目无效。");
                FailureLog.Write("mas.manifest.services", level: FailureLog.Level.Warning);
            }
        }
        else if (services.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in services.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    if (strict) throw new InvalidDataException("组件清单 services 表条目无效。");
                    continue;
                }
                var alias = ReadFirstString(item, "service", "service_name", "plugin_name", "name",
                    "plugin_package", "package");
                if (alias.Length > 0 && AddEntry(alias, item)) continue;
                if (strict) throw new InvalidDataException("组件清单 services 表条目无效。");
                FailureLog.Write("mas.manifest.services", level: FailureLog.Level.Warning);
            }
        }
        else
        {
            throw new InvalidDataException("组件清单 services 表不是有效的对象或数组。");
        }
        return refs;
    }

    private static ServicePlugin[] ReadServicePlugins(JsonElement plugin, string mainPackage,
        IReadOnlyDictionary<string, Package> packages, IReadOnlyDictionary<string, ServiceRef> refs)
    {
        if (!plugin.TryGetProperty("service_plugins", out var raw) || raw.ValueKind == JsonValueKind.Null)
            return Array.Empty<ServicePlugin>();
        if (raw.ValueKind != JsonValueKind.Array || raw.GetArrayLength() > MaxServicePlugins)
            throw new InvalidDataException("组件 service_plugins 元数据无效。");
        var result = new List<ServicePlugin>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in raw.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("组件 service_plugins 条目无效。");
            var name = ReadStringElement(item, "name");
            if (!IsText(name, 128) || !names.Add(name))
                throw new InvalidDataException("组件 service_plugins 名称无效或重复。");
            var module = ReadStringElement(item, "module");
            if (!IsServiceSpec(module, out var moduleRoot))
                throw new InvalidDataException("组件 service_plugins 模块入口无效。");
            var phase = ReadStringElement(item, "phase");
            if (phase.Length == 0) phase = "before";
            if (phase is not ("before" or "after"))
                throw new InvalidDataException("组件 service_plugins 阶段无效。");
            JsonObject? config = null;
            if (item.TryGetProperty("config", out var configElement) && configElement.ValueKind != JsonValueKind.Null)
            {
                if (configElement.ValueKind != JsonValueKind.Object ||
                    configElement.GetRawText().Length > MaxServiceConfigBytes)
                    throw new InvalidDataException("组件 service_plugins config 无效。");
                try
                {
                    config = JsonNode.Parse(configElement.GetRawText()) as JsonObject;
                }
                catch (JsonException error)
                {
                    FailureLog.Write("mas.service-plugins.config-json", error, level: FailureLog.Level.Warning);
                    throw new InvalidDataException("组件 service_plugins config 无效。", error);
                }
                if (config is null) throw new InvalidDataException("组件 service_plugins config 无效。");
            }

            var packageHint = ReadFirstString(item, "plugin_package", "package", "package_name");
            var hashHint = ReadFirstString(item, "plugin_hash", "hash", "sha256");
            var serviceHint = ReadFirstString(item, "service", "service_name", "provider");
            ServiceRef? reference = null;
            if (serviceHint.Length > 0 && refs.TryGetValue(serviceHint, out var byService)) reference = byService;
            if (reference is null && packageHint.Length > 0 && refs.TryGetValue(packageHint, out var byPackage))
                reference = byPackage;
            if (reference is null && refs.TryGetValue(name, out var byName)) reference = byName;
            if (reference is null && packageHint.Length > 0)
            {
                var package = ResolvePackage(packages, packageHint);
                if (package is not null && refs.Values.Contains(new ServiceRef(package.Name, package.Plugin.Hash)))
                    reference = new ServiceRef(package.Name, package.Plugin.Hash);
            }
            if (reference is null && TryResolveModuleRef(moduleRoot, packages, refs, out var byModule))
                reference = byModule;
            if (reference is null)
                throw new InvalidDataException("组件 service_plugins 未在根 services 表中登记。");
            if (!packages.TryGetValue(reference.PackageName, out var dependency) ||
                !string.Equals(reference.Hash, dependency.Plugin.Hash, StringComparison.Ordinal))
                throw new InvalidDataException("组件 service_plugins 依赖与受信包哈希不一致。");
            if (packageHint.Length > 0 && !string.Equals(packageHint, dependency.Name, StringComparison.Ordinal))
                throw new InvalidDataException("组件 service_plugins 依赖包名不一致。");
            if (hashHint.Length > 0 && (!IsHash(hashHint) ||
                !string.Equals(hashHint, dependency.Plugin.Hash, StringComparison.Ordinal)))
                throw new InvalidDataException("组件 service_plugins 依赖哈希不一致。");
            if (string.Equals(dependency.Name, mainPackage, StringComparison.Ordinal))
                throw new InvalidDataException("组件 service_plugins 不能引用自身。");
            if (!string.Equals(moduleRoot, dependency.Module, StringComparison.Ordinal) &&
                !moduleRoot.StartsWith(dependency.Module + ".", StringComparison.Ordinal))
                throw new InvalidDataException("组件 service_plugins 模块不属于已登记的受信依赖。");
            result.Add(new ServicePlugin(name, module, phase, config, dependency.Name, dependency.Plugin.Hash));
        }
        return result.ToArray();
    }

    private static Package? ResolvePackage(IReadOnlyDictionary<string, Package> packages, string value)
    {
        if (packages.TryGetValue(value, out var package)) return package;
        var matches = packages.Values.Where(item => item.Module == value || item.PluginId == value).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static bool TryResolveModuleRef(string moduleRoot, IReadOnlyDictionary<string, Package> packages,
        IReadOnlyDictionary<string, ServiceRef> refs, out ServiceRef reference)
    {
        reference = null!;
        var matches = refs.Values.Distinct().Where(item =>
        {
            if (!packages.TryGetValue(item.PackageName, out var package)) return false;
            return moduleRoot == package.Module || moduleRoot.StartsWith(package.Module + ".", StringComparison.Ordinal);
        }).ToArray();
        if (matches.Length != 1) return false;
        reference = matches[0];
        return true;
    }

    private static Package? FindInstalled(Package target, bool requireReady = true, DisplayProbe? probe = null)
    {
        try
        {
            if (probe is null) RecoverInterruptedInstalls(target);
            var parent = Path.Combine(ComponentRoot, target.Name);
            if (!Directory.Exists(parent)) return null;
            foreach (var directory in Directory.EnumerateDirectories(parent)
                         .OrderByDescending(path => SafeWriteTime(Path.Combine(path, ".component.json"))))
            {
                var hash = Path.GetFileName(directory);
                if (TryReadInstalledPackage(target, hash, out var package, out _, probe: probe) &&
                    (!requireReady || IsPackageReady(package, probe)))
                    return package;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            FailureLog.Write("mas.find-installed", error);
        }
        return null;
    }

    private static void RecoverInterruptedInstalls(Package target)
    {
        RecoverInterruptedAsset(target.Runtime);
        var parent = Path.Combine(ComponentRoot, target.Name);
        if (!Directory.Exists(parent)) return;
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(parent))
            {
                var name = Path.GetFileName(directory);
                if (name.Length <= 65 || name[0] != '.') continue;
                var separator = name.IndexOf(".previous-", StringComparison.Ordinal);
                if (separator != 65) continue;
                var hash = name.Substring(1, 64);
                if (IsHash(hash)) hashes.Add(hash);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.install.discover-previous", error, level: FailureLog.Level.Info);
            return;
        }
        foreach (var hash in hashes)
        {
            var tree = string.Equals(hash, target.Plugin.Hash, StringComparison.Ordinal)
                ? target.Plugin.TreeSha256
                : string.Empty;
            RecoverInterruptedAsset(new Asset(target.Name, hash, target.Plugin.Bytes,
                target.Plugin.Entry, tree));
        }
    }

    private static void RecoverInterruptedAsset(Asset asset)
    {
        if (!IsAssetName(asset.Name) || !IsHash(asset.Hash)) return;
        var root = Path.GetFullPath(ComponentRoot);
        var parent = Path.GetFullPath(Path.Combine(root, asset.Name));
        var destination = Path.GetFullPath(Path.Combine(parent, asset.Hash));
        if (!string.Equals(destination, Path.GetFullPath(asset.DirectoryPath), StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            RequirePlainDirectory(root, "组件根目录");
            RequirePlainDirectory(parent, "组件包目录");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            FailureLog.Write("mas.install.recover-path", error, level: FailureLog.Level.Info);
            return;
        }
        var pattern = $".{asset.Hash}.previous-*";
        string[] previous;
        try
        {
            previous = Directory.GetDirectories(parent, pattern)
                .OrderByDescending(path => SafeWriteTime(Path.Combine(path, ".component.json")))
                .ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.install.recover-scan", error, level: FailureLog.Level.Info);
            return;
        }
        if (previous.Length == 0) return;
        FileStream? guard = null;
        try
        {
            guard = new FileStream(Path.Combine(parent, asset.Hash + ".install"),
                FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            if (Directory.Exists(destination) && IsReparsePoint(destination))
            {
                FailureLog.Write("mas.install.recover-reparse",
                    new InvalidDataException($"组件版本目录包含重解析点：{destination}"),
                    level: FailureLog.Level.Warning);
                return;
            }
            if (!asset.Ready)
            {
                var restore = previous.FirstOrDefault(path => IsUsableBackup(asset, path));
                if (restore is not null)
                {
                    string? displaced = null;
                    if (Directory.Exists(destination))
                    {
                        displaced = Path.Combine(parent,
                            $".{asset.Hash}.previous-{Guid.NewGuid():N}");
                        Directory.Move(destination, displaced);
                    }
                    try
                    {
                        Directory.Move(restore, destination);
                        FailureLog.Write("mas.install.recovered", level: FailureLog.Level.Info);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        FailureLog.Write("mas.install.recover-activate", error);
                        try
                        {
                            if (Directory.Exists(destination)) Directory.Delete(destination, true);
                            if (displaced is not null && Directory.Exists(displaced) &&
                                !Directory.Exists(destination))
                                Directory.Move(displaced, destination);
                        }
                        catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException)
                        {
                            FailureLog.Write("mas.install.recover-restore", restoreError);
                        }
                        throw;
                    }
                    if (displaced is not null && Directory.Exists(displaced))
                    {
                        try { Directory.Delete(displaced, true); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            FailureLog.Write("mas.install.previous-in-use", error);
                        }
                    }
                }
            }
            if (asset.Ready)
            {
                foreach (var leftover in Directory.GetDirectories(parent, pattern))
                {
                    try { Directory.Delete(leftover, true); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        FailureLog.Write("mas.install.previous-in-use", error);
                    }
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.install.recover", error, level: FailureLog.Level.Info);
        }
        finally
        {
            guard?.Dispose();
        }
    }

    internal static bool IsUsableBackup(Asset asset, string directory)
    {
        try
        {
            if (!IsAssetName(asset.Name) || !IsHash(asset.Hash) || !Directory.Exists(directory)) return false;
            var componentRoot = Path.GetFullPath(ComponentRoot);
            var package = Path.GetFullPath(Path.Combine(componentRoot, asset.Name));
            var root = Path.GetFullPath(directory);
            if (!string.Equals(Path.GetDirectoryName(root), package, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(root).StartsWith($".{asset.Hash}.previous-", StringComparison.Ordinal))
                return false;
            RequirePlainDirectory(componentRoot, "组件根目录");
            RequirePlainDirectory(package, "组件包目录");
            RequirePlainDirectory(root, "组件恢复目录");
            VerifyReadyDirectory(asset, root, requireSeal: false, "组件恢复目录", verifyLegacyLayout: false);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                       InvalidDataException or ArgumentException)
        {
            FailureLog.Write("mas.install.backup-check", error, level: FailureLog.Level.Info);
            return false;
        }
    }

    internal static void ActivateAsset(Asset asset, string temp)
    {
        if (!IsAssetName(asset.Name) || !IsHash(asset.Hash))
            throw new InvalidDataException("组件目录标识无效");
        var root = Path.GetFullPath(ComponentRoot);
        if (!Directory.Exists(root)) Directory.CreateDirectory(root);
        RequirePlainDirectory(root, "组件根目录");
        var parent = Path.GetFullPath(Path.Combine(root, asset.Name));
        if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);
        RequirePlainDirectory(parent, "组件包目录");
        var destination = Path.GetFullPath(Path.Combine(parent, asset.Hash));
        if (Directory.Exists(destination) && IsReparsePoint(destination))
            throw new InvalidDataException("组件版本目录包含重解析点");
        RequirePlainDirectory(Path.GetFullPath(temp), "组件暂存目录");
        using var guard = new FileStream(Path.Combine(parent, asset.Hash + ".install"),
            FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (asset.Ready) return;
        var previous = Path.Combine(parent, $".{asset.Hash}.previous-{Guid.NewGuid():N}");
        if (Directory.Exists(asset.DirectoryPath)) Directory.Move(asset.DirectoryPath, previous);
        try
        {
            Directory.Move(temp, asset.DirectoryPath);
            if (!asset.Ready) throw new IOException("组件安装校验失败");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.install.activate", error);
            try
            {
                if (Directory.Exists(asset.DirectoryPath)) Directory.Delete(asset.DirectoryPath, true);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                FailureLog.Write("mas.install.restore-cleanup", cleanupError);
            }
            if (Directory.Exists(previous) && !Directory.Exists(asset.DirectoryPath))
            {
                try { Directory.Move(previous, asset.DirectoryPath); }
                catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException)
                {
                    FailureLog.Write("mas.install.restore", restoreError);
                }
            }
            throw;
        }
        foreach (var leftover in Directory.GetDirectories(parent, $".{asset.Hash}.previous-*"))
        {
            try { Directory.Delete(leftover, true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                FailureLog.Write("mas.install.previous-in-use", error);
            }
        }
    }

    private static bool TryReadInstalledPackage(Package target, string hash, out Package package, out string reason,
        bool requireRuntime = true, DisplayProbe? probe = null)
    {
        package = null!;
        reason = string.Empty;
        if (!IsHash(hash))
        {
            reason = "版本摘要无效";
            return false;
        }
        var directory = Path.Combine(ComponentRoot, target.Name, hash);
        if (!Directory.Exists(directory))
        {
            reason = "未安装该版本";
            return false;
        }
        var marker = Path.Combine(directory, ".ready");
        var metadataPath = Path.Combine(directory, ".component.json");
        if (!File.Exists(marker) || !File.Exists(metadataPath))
        {
            reason = "缺少安装完成标记或元数据";
            return false;
        }
        string markerText;
        try
        {
            markerText = File.ReadAllText(marker);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.find-installed.marker", error, level: FailureLog.Level.Info);
            reason = "无法读取安装完成标记";
            return false;
        }
        if (markerText != hash)
        {
            reason = "安装完成标记与版本摘要不匹配";
            return false;
        }
        JsonObject? node;
        try
        {
            node = JsonNode.Parse(File.ReadAllText(metadataPath)) as JsonObject;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            FailureLog.Write("mas.find-installed.metadata", error, level: FailureLog.Level.Info);
            reason = "组件元数据损坏";
            return false;
        }
        if (node is null)
        {
            reason = "组件元数据无效";
            return false;
        }
        var version = ReadString(node, "version");
        var module = ReadString(node, "module");
        var scriptType = ReadString(node, "script_type");
        var entry = ReadString(node, "entry").Replace('\\', '/');
        var expectedEntry = $"src/{module}/__init__.py";
        if (entry.Length == 0) entry = expectedEntry;
        if (!TryReadOptionalHashField(node, "tree_sha256", out var savedPluginTree) ||
            !TryReadOptionalHashField(node, "runtime_tree_sha256", out var savedRuntimeTree))
        {
            reason = "组件元数据的版本封条摘要无效";
            return false;
        }
        if (!string.Equals(savedPluginTree, target.Plugin.TreeSha256, StringComparison.Ordinal))
        {
            reason = "插件版本封条与当前受信目录不一致";
            return false;
        }
        var plugin = new Asset(target.Name, hash, ReadLong(node, "bytes"), entry, savedPluginTree);
        var savedRuntimeHash = ReadString(node, "runtime_sha256");
        var savedRuntimeBytes = ReadLong(node, "runtime_bytes");
        if (!string.Equals(savedRuntimeTree, target.Runtime.TreeSha256, StringComparison.Ordinal))
        {
            reason = "运行环境版本封条与当前构建固定的运行时不一致";
            return false;
        }
        var runtime = new Asset("mas-runtime", savedRuntimeHash, savedRuntimeBytes, "python.exe",
            savedRuntimeTree);
        if (!IsHash(savedRuntimeHash) || savedRuntimeBytes <= 0)
        {
            reason = "运行环境版本记录无效";
            return false;
        }
        if (!string.Equals(savedRuntimeHash, target.Runtime.Hash, StringComparison.Ordinal) ||
            savedRuntimeBytes != target.Runtime.Bytes)
        {
            reason = "运行环境版本与当前构建固定的运行时不一致";
            return false;
        }
        if (requireRuntime && !ReadyForProbe(runtime, probe))
        {
            reason = "运行环境未安装或文件校验失败";
            return false;
        }
        if (version.Length == 0 || !IsModule(module) || module != target.Module ||
            scriptType != target.ScriptType || entry != expectedEntry || plugin.Bytes <= 0 || !ReadyForProbe(plugin, probe))
        {
            reason = "版本、模块、入口或文件校验与受信目录不一致";
            return false;
        }
        var source = ReadString(node, "source");
        if (source.Length == 0) source = target.Source;
        if (!IsTrustedPluginSource(source))
        {
            reason = "来源未受信任";
            return false;
        }
        var repository = ReadString(node, "repository");
        if (repository.Length == 0) repository = target.Repository;
        if (repository.Length > 0 && !IsTrustedRepository(repository))
        {
            reason = "仓库来源未受信任";
            return false;
        }
        if (!TryReadInstalledServicePlugins(node, target, hash, out var servicePlugins))
        {
            reason = "服务插件元数据无效或与受信目录不一致";
            return false;
        }
        if (!TryReadInstalledExecutionPolicy(node, target, module, scriptType, source, repository,
                runtime, plugin, servicePlugins.Length, out var inheritAdmin, out var policyVersion,
                out var policyReason))
        {
            reason = policyReason;
            return false;
        }
        var modes = ReadStrings(node, "supported_modes");
        modes = modes.Where(mode => target.SupportsMode(mode)).ToArray();
        if (modes.Length == 0) modes = target.SupportedModes;
        var requiresElevation = target.RequiresElevation || ReadBool(node, "requires_elevation");
        var blockedByElevation = requiresElevation && !inheritAdmin;
        var supportsExecution = target.SupportsExecution && ReadBool(node, "supports_execution") &&
            !blockedByElevation && modes.Contains("AutoProxy", StringComparer.Ordinal);
        var supportsMainExecution = target.SupportsMainExecution &&
            ReadBool(node, "supports_main_execution") && !blockedByElevation;
        var dependencies = ReadStrings(node, "dependencies");
        if (dependencies.Length == 0) dependencies = target.Dependencies;
        var pluginId = ReadString(node, "plugin_id");
        if (pluginId.Length == 0) pluginId = target.PluginId;
        MasEditorSchema? editor = null;
        try
        {
            if (node["editor"] is JsonObject editorNode) editor = MasEditorSchema.Parse(editorNode);
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException)
        {
            FailureLog.Write("mas.find-installed.editor", error, level: FailureLog.Level.Info);
        }
        editor ??= target.Editor;
        var permissions = ReadStrings(node, "permissions");
        if (permissions.Length == 0) permissions = target.Permissions;
        var displayName = ReadString(node, "display_name");
        if (displayName.Length == 0) displayName = target.DisplayName;
        var license = ReadString(node, "license");
        if (license.Length == 0) license = target.License;
        var tag = ReadString(node, "tag");
        if (!IsSafeTag(tag)) tag = target.Tag;
        package = new Package(target.Name, displayName, version, tag,
            runtime, plugin, module, scriptType, supportsExecution,
            license, source, repository, permissions,
            target.RuntimeLicense, target.RuntimeSource, target.RuntimePermissions,
            pluginId, modes, dependencies, editor)
        {
            SupportsMainExecution = supportsMainExecution,
            RequiresElevation = requiresElevation,
            ServicePlugins = servicePlugins,
            InheritAdmin = inheritAdmin,
            PolicyVersion = policyVersion,
        };
        return true;
    }

    private static bool TryReadInstalledServicePlugins(JsonObject node, Package target, string hash,
        out ServicePlugin[] plugins)
    {
        plugins = Array.Empty<ServicePlugin>();
        if (!node.TryGetPropertyValue("service_plugins", out var raw))
        {
            if (hash == target.Plugin.Hash) plugins = target.ServicePlugins.ToArray();
            return true;
        }
        if (raw is null) return true;
        if (raw is not JsonArray array || array.Count > MaxServicePlugins) return false;
        var result = new List<ServicePlugin>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in array)
        {
            if (item is not JsonObject entry) return false;
            var name = ReadString(entry, "name");
            if (!IsText(name, 128) || !names.Add(name)) return false;
            var module = ReadString(entry, "module");
            if (!IsServiceSpec(module, out _)) return false;
            var phase = ReadString(entry, "phase");
            if (phase.Length == 0) phase = "before";
            if (phase is not ("before" or "after")) return false;
            JsonObject? config = null;
            if (entry.TryGetPropertyValue("config", out var configNode) && configNode is not null)
            {
                if (configNode is not JsonObject configObject) return false;
                int length;
                try
                {
                    length = JsonSerializer.SerializeToUtf8Bytes(configObject).Length;
                }
                catch (JsonException error)
                {
                    FailureLog.Write("mas.service-plugins.serialize", error, level: FailureLog.Level.Warning);
                    return false;
                }
                if (length > MaxServiceConfigBytes) return false;
                config = configObject.DeepClone().AsObject();
            }
            var packageName = ReadString(entry, "plugin_package");
            var pluginHash = ReadString(entry, "plugin_hash");
            if (!IsPackageName(packageName) || !IsHash(pluginHash) ||
                string.Equals(packageName, target.Name, StringComparison.Ordinal))
                return false;
            result.Add(new ServicePlugin(name, module, phase, config, packageName, pluginHash));
        }
        plugins = result.ToArray();
        return true;
    }

    private static DateTime SafeWriteTime(string path)
    {
        try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.find-installed.time", error, level: FailureLog.Level.Info);
            return DateTime.MinValue;
        }
    }

    private static bool TryReadPackage(JsonElement root, string name, JsonElement plugin, out Package package)
    {
        package = null!;
        if (!IsPackageName(name) || plugin.ValueKind != JsonValueKind.Object) return false;
        var tag = ReadStringElement(root, "tag");
        if (!IsSafeTag(tag)) return false;
        if (!root.TryGetProperty("runtime", out var runtime) || runtime.ValueKind != JsonValueKind.Object)
            return false;
        var runtimeAsset = ReadAsset("mas-runtime", runtime, "python.exe");
        if (runtimeAsset is null) return false;
        var module = ReadStringElement(plugin, "module");
        var scriptType = ReadStringElement(plugin, "script_type");
        var version = ReadStringElement(plugin, "version");
        var isScript = scriptType.Length > 0;
        if (!IsModule(module) || !IsText(version, 80) || (isScript && !IsText(scriptType, 80))) return false;
        var expectedEntry = $"src/{module}/__init__.py";
        var entry = ReadStringElement(plugin, "entry");
        if (entry != expectedEntry) return false;
        var pluginAsset = ReadAsset(name, plugin, entry);
        if (pluginAsset is null) return false;
        if (pluginAsset.TreeSha256.Length > 0 && runtimeAsset.TreeSha256.Length == 0) return false;
        var displayName = ReadStringElement(plugin, "display_name");
        if (!IsText(displayName, 80)) displayName = name;
        var license = ReadStringElement(plugin, "license");
        if (!IsText(license, 120)) return false;
        var source = ReadStringElement(plugin, "source");
        if (!IsText(source, 400) || !IsTrustedPluginSource(source)) return false;
        var repository = ReadStringElement(plugin, "repository");
        if (repository.Length > 0 && !IsTrustedRepository(repository)) return false;
        if (!TryReadExecutionPolicy(plugin, name, module, scriptType, source, repository,
                runtimeAsset, pluginAsset, out var inheritAdmin, out var policyVersion, out var policyReason))
        {
            FailureLog.Write("mas.manifest.execution-policy", new InvalidDataException(policyReason),
                level: FailureLog.Level.Info);
            return false;
        }
        var permissions = ReadStringArray(plugin, "permissions");
        if (permissions.Length == 0 || permissions.Any(item => !IsText(item, 400))) return false;
        var pluginId = ReadStringElement(plugin, "plugin_id");
        if (pluginId.Length == 0) pluginId = module;
        if (!IsName(pluginId)) return false;
        var modes = ReadStringArray(plugin, "supported_modes");
        if (modes.Length > AllModes.Length ||
            modes.Any(mode => !AllModes.Contains(mode, StringComparer.Ordinal)) ||
            modes.Distinct(StringComparer.Ordinal).Count() != modes.Length)
            return false;
        if (isScript && modes.Length == 0) return false;
        var rawSupportsExecution = ReadBoolElement(plugin, "supports_execution");
        var requiresElevation = ReadBoolElement(plugin, "requires_elevation");
        var blockedByElevation = requiresElevation && !inheritAdmin;
        if (rawSupportsExecution && blockedByElevation) return false;
        var supportsExecution = rawSupportsExecution && !blockedByElevation;
        if (supportsExecution && !modes.Contains("AutoProxy", StringComparer.Ordinal)) return false;
        var supportsMainExecution = ReadBoolElement(plugin, "supports_main_execution") && !blockedByElevation;
        var sdk = ReadStringElement(root, "sdk");
        if (!IsText(sdk, 40)) return false;
        var dependencies = ReadStringArray(plugin, "dependencies");
        var coreDependencies = dependencies.Where(item => item.StartsWith("auto-mas-core", StringComparison.Ordinal)).ToArray();
        if (isScript && !dependencies.Contains("auto-mas-core==" + sdk, StringComparer.Ordinal)) return false;
        if (coreDependencies.Any(item => !item.Equals("auto-mas-core==" + sdk, StringComparison.Ordinal))) return false;
        MasEditorSchema? editor = null;
        if (plugin.TryGetProperty("editor", out var editorElement) && editorElement.ValueKind != JsonValueKind.Null)
        {
            if (editorElement.ValueKind != JsonValueKind.Object) return false;
            try
            {
                editor = MasEditorSchema.Parse(JsonNode.Parse(editorElement.GetRawText()) as JsonObject);
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
            {
                FailureLog.Write("mas.manifest.editor", error, level: FailureLog.Level.Warning);
                return false;
            }
            if (editor is null) return false;
        }
        if (isScript && editor is null) return false;
        package = new Package(name, displayName, version, tag, runtimeAsset, pluginAsset, module, scriptType,
            supportsExecution, license, source, repository, permissions,
            ReadStringElement(runtime, "license"), ReadStringElement(runtime, "source"),
            ReadStringArray(runtime, "permissions"), pluginId, modes, dependencies, editor)
        {
            SupportsMainExecution = supportsMainExecution,
            RequiresElevation = requiresElevation,
            InheritAdmin = inheritAdmin,
            PolicyVersion = policyVersion,
        };
        return true;
    }

    private static Asset? ReadAsset(string name, JsonElement element, string entry)
    {
        if (name == "mas-runtime" &&
            (HasNonNullPolicyField(element, "execution_privilege") ||
             HasNonNullPolicyField(element, "policy_version")))
            return null;
        var hash = ReadStringElement(element, "sha256");
        var bytes = ReadLongElement(element, "bytes");
        if (!IsHash(hash) || bytes <= 0 || bytes > MaxArchiveBytes ||
            !TryReadOptionalHash(element, "tree_sha256", out var treeSha256))
            return null;
        return new Asset(name, hash, bytes, entry, treeSha256);
    }

    /// <summary>只安装受信私有运行时，供本机社区插件读取声明和执行任务共用；不安装或放宽受信插件。</summary>
    internal static async Task InstallRuntimeAsync(UpdateNetworkSettings network, IProgress<string> status,
        CancellationToken token)
    {
        if (Current is not { } catalog)
            throw new InvalidDataException("当前受信组件目录不可用");
        var runtime = catalog.Runtime;
        if (RuntimeAsset is not { } runtimeAsset ||
            !string.Equals(runtime.Hash, runtimeAsset.Hash, StringComparison.Ordinal) ||
            runtime.Bytes != runtimeAsset.Bytes ||
            !string.Equals(runtime.Entry, runtimeAsset.Entry, StringComparison.Ordinal))
            throw new InvalidDataException("运行时与当前受信目标不一致");
        await InstallAssetAsync(runtime, catalog.RuntimeTag, "私有 Python 和 MAS SDK", null,
            network, status, token).ConfigureAwait(false);
    }

    internal static async Task InstallAsync(Package package, UpdateNetworkSettings network, IProgress<string> status, CancellationToken token)
    {
        if (FindTarget(package.Name) is not { } target ||
            target.Plugin.Hash != package.Plugin.Hash || target.Plugin.Bytes != package.Plugin.Bytes ||
            target.Plugin.Entry != package.Plugin.Entry ||
            target.Runtime.Hash != package.Runtime.Hash || target.Runtime.Bytes != package.Runtime.Bytes ||
            target.Runtime.Entry != package.Runtime.Entry ||
            target.Tag != package.Tag || target.Module != package.Module || target.ScriptType != package.ScriptType ||
            !string.Equals(target.Source, package.Source, StringComparison.Ordinal))
            throw new InvalidDataException("组件清单与当前受信目录不一致");
        if (Current is not { } catalog) throw new InvalidDataException("当前受信组件目录不可用");
        package = target;
        var plan = BuildInstallPlan(package, catalog);
        var runtime = catalog.Runtime;
        if (!string.Equals(runtime.Hash, package.Runtime.Hash, StringComparison.Ordinal) ||
            runtime.Bytes != package.Runtime.Bytes ||
            !string.Equals(runtime.Entry, package.Runtime.Entry, StringComparison.Ordinal))
            throw new InvalidDataException("运行时与当前受信目标不一致");
        await InstallAssetAsync(runtime, catalog.RuntimeTag, "私有 Python 和 MAS SDK", null,
            network, status, token).ConfigureAwait(false);
        foreach (var item in plan)
        {
            await InstallAssetAsync(item.Plugin, item.Tag, item.DisplayName, item,
                network, status, token).ConfigureAwait(false);
        }
    }

    private static List<Package> BuildInstallPlan(Package root, Catalog catalog)
    {
        var plan = new List<Package>();
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new List<string>();

        void Visit(Package package)
        {
            if (visited.Contains(package.Name)) return;
            if (plan.Count + visiting.Count >= MaxInstallGraphNodes)
                throw new InvalidDataException("MAS 服务依赖数量过多，拒绝安装");
            if (!visiting.Add(package.Name))
            {
                var start = stack.IndexOf(package.Name);
                var cycle = string.Join(" -> ", stack.Skip(Math.Max(0, start)).Append(package.Name));
                throw new InvalidDataException($"MAS 服务依赖存在循环，拒绝安装：{cycle}");
            }
            stack.Add(package.Name);
            foreach (var item in package.ServicePlugins)
            {
                if (!IsServiceSpec(item.Module, out var moduleRoot))
                    throw new InvalidDataException($"MAS 服务插件 {item.Name} 模块入口无效，拒绝安装");
                if (!catalog.Packages.TryGetValue(item.Package, out var dependency))
                    throw new InvalidDataException(
                        $"MAS 服务插件 {item.Name} 依赖 {item.Package} 不在当前受信组件目录中，拒绝安装");
                if (string.Equals(dependency.Name, package.Name, StringComparison.Ordinal))
                    throw new InvalidDataException($"MAS 服务依赖存在循环，拒绝安装：{package.Name} -> {dependency.Name}");
                if (!IsHash(item.Hash) ||
                    !string.Equals(item.Hash, dependency.Plugin.Hash, StringComparison.Ordinal))
                    throw new InvalidDataException(
                        $"MAS 服务插件 {item.Name} 依赖 {dependency.Name} 的摘要与受信目标不匹配，拒绝安装");
                if (!IsServiceModuleRoot(moduleRoot, dependency.Module))
                    throw new InvalidDataException(
                        $"MAS 服务插件 {item.Name} 模块 {item.Module} 不属于受信依赖 {dependency.Name}");
                if (!IsTrustedPluginSource(dependency.Source))
                    throw new InvalidDataException($"MAS 服务依赖 {dependency.Name} 来源未受信任，拒绝安装");
                if (dependency.RequiresElevation)
                    throw new InvalidDataException($"MAS 服务依赖 {dependency.Name} 需要提权，拒绝安装");
                if (!string.Equals(dependency.Runtime.Hash, root.Runtime.Hash, StringComparison.Ordinal) ||
                    dependency.Runtime.Bytes != root.Runtime.Bytes)
                    throw new InvalidDataException($"MAS 服务依赖 {dependency.Name} 的运行时摘要与受信目标不一致");
                Visit(dependency);
            }
            stack.RemoveAt(stack.Count - 1);
            visiting.Remove(package.Name);
            visited.Add(package.Name);
            plan.Add(package);
        }

        Visit(root);
        return plan;
    }

    private static async Task InstallAssetAsync(Asset asset, string tag, string label, Package? metadataPackage,
        UpdateNetworkSettings network, IProgress<string> status, CancellationToken token)
    {
        var root = Path.GetFullPath(ComponentRoot);
        if (!Directory.Exists(root)) Directory.CreateDirectory(root);
        RequirePlainDirectory(root, "组件根目录");
        var parent = Directory.CreateDirectory(Path.Combine(ComponentRoot, asset.Name)).FullName;
        RequirePlainDirectory(parent, "组件包目录");
        RecoverInterruptedAsset(asset);
        if (asset.Ready) return;
        token.ThrowIfCancellationRequested();
        var temp = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        var zip = temp + ".zip";
        var downloaded = false;
        try
        {
            string archivePath;
            var (hasBundled, bundled) = await Task.Run(() =>
            {
                var ok = TryGetBundledArchive(asset, out var path);
                return (ok, path);
            }, token).ConfigureAwait(false);
            if (hasBundled)
            {
                status.Report($"正在安装内置 {label}…");
                archivePath = bundled;
            }
            else
            {
                downloaded = true;
                status.Report($"正在下载 {label}…");
                var progress = new Progress<double>(p => status.Report($"正在下载 {label} · {p:P0}"));
                var url = AssetUrl(tag, asset.Name);
                var result = await UpdateService.DownloadAsync(
                    url, zip, network, progress, token, TimeSpan.FromMinutes(30), asset.Hash,
                    readIdleTimeout: TimeSpan.FromSeconds(90), mirrorDelivery: false).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!result.Ok) throw new IOException(result.Message);
                if (!File.Exists(zip) || new FileInfo(zip).Length != asset.Bytes)
                    throw new InvalidDataException("组件文件大小不匹配");
                if (!HashMatches(zip, asset.Hash))
                    throw new InvalidDataException("组件文件哈希不匹配");
                archivePath = zip;
            }
            status.Report($"正在解压 {label}…");
            await Task.Run(() =>
            {
                ExtractArchive(archivePath, temp, token);
                token.ThrowIfCancellationRequested();
                if (!File.Exists(Path.Combine(temp, asset.Entry))) throw new InvalidDataException("组件缺少入口文件");
                if (!HasLicenseFile(temp)) throw new InvalidDataException("组件缺少许可文件");
                PrepareTreeSeal(temp, asset);
                if (metadataPackage is not null) WriteMetadata(temp, metadataPackage);
                File.WriteAllText(Path.Combine(temp, ".ready"), asset.Hash);
                ActivateAsset(asset, temp);
            }, token).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (downloaded)
                {
                    File.Delete(zip);
                    File.Delete(zip + ".part");
                }
                if (Directory.Exists(temp)) Directory.Delete(temp, true);
            }
            catch (Exception error) { FailureLog.Write("mas.cleanup", error); }
        }
    }

    private static string AssetUrl(string tag, string assetName)
    {
        if (!IsSafeTag(tag) || !(assetName == "mas-runtime" || IsPackageName(assetName)))
            throw new InvalidDataException("组件下载地址无效");
        return $"https://github.com/AITNR/Yomori/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(assetName)}.zip";
    }

    private static bool HashMatches(string path, string expected)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var actual = SHA256.HashData(stream);
            var wanted = Convert.FromHexString(expected);
            return CryptographicOperations.FixedTimeEquals(actual, wanted);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException)
        {
            FailureLog.Write("mas.install.hash", error, level: FailureLog.Level.Info);
            return false;
        }
    }

    private static bool HashMatches(byte[] data, string expected)
    {
        try
        {
            var actual = SHA256.HashData(data);
            var wanted = Convert.FromHexString(expected);
            return wanted.Length == actual.Length && CryptographicOperations.FixedTimeEquals(actual, wanted);
        }
        catch (FormatException error)
        {
            FailureLog.Write("mas.install.hash-format", error, level: FailureLog.Level.Info);
            return false;
        }
    }

    private static void ExtractArchive(string zipPath, string destination, CancellationToken token)
    {
        Directory.CreateDirectory(destination);
        var root = Path.GetFullPath(destination);
        if (!root.EndsWith(Path.DirectorySeparatorChar)) root += Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaxArchiveEntries)
            throw new InvalidDataException("组件归档文件数量过多");
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            var rawName = entry.FullName.Replace('\\', '/');
            if (rawName.Length == 0 || rawName[0] == '/' || rawName.Contains(':') ||
                rawName.Any(ch => ch < 32 || ch == '\u007f'))
                throw new InvalidDataException("组件归档包含不安全的路径");
            var isDirectory = rawName.EndsWith('/');
            var trimmed = isDirectory ? rawName[..^1] : rawName;
            if (trimmed.Length == 0) throw new InvalidDataException("组件归档包含空路径");
            var segments = trimmed.Split('/');
            if (segments.Any(segment => segment.Length == 0 || segment is "." or ".."))
                throw new InvalidDataException("组件归档包含越界路径");
            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("组件归档包含符号链接");
            var target = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("组件归档路径越界");
            if (isDirectory)
            {
                Directory.CreateDirectory(target);
                continue;
            }
            if (entry.Length < 0 || entry.Length > MaxArchiveEntryBytes)
                throw new InvalidDataException("组件归档单个文件过大");
            total += entry.Length;
            if (total > MaxExtractedBytes)
                throw new InvalidDataException("组件归档解压后过大");
            if (entry.CompressedLength > 0 && entry.Length > 1024 * 1024 &&
                entry.Length > entry.CompressedLength * 1000L)
                throw new InvalidDataException("组件归档压缩比异常");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920);
            var buffer = new byte[81920];
            long written = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = input.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                output.Write(buffer, 0, read);
                written += read;
                if (written > entry.Length) throw new InvalidDataException("组件归档条目长度不一致");
            }
            if (written != entry.Length) throw new InvalidDataException("组件归档条目长度不一致");
        }
    }

    internal static string TrustedAssetUrl(string packageName, bool runtime)
    {
        var (_, asset, tag) = ResolveTrustedAsset(packageName, runtime);
        if (!IsSafeTag(tag)) throw new InvalidDataException("组件发布标签包含不允许的字符");
        return AssetUrl(tag, asset.Name);
    }

    internal static async Task DownloadTrustedAssetAsync(string packageName, bool runtime, string targetPath,
        UpdateNetworkSettings network, CancellationToken token)
    {
        var (_, asset, tag) = ResolveTrustedAsset(packageName, runtime);
        if (!IsSafeTag(tag)) throw new InvalidDataException("组件发布标签包含不允许的字符");
        token.ThrowIfCancellationRequested();
        if (TryGetBundledArchive(asset, out var bundled))
        {
            try
            {
                File.Copy(bundled, targetPath, overwrite: true);
                if (!File.Exists(targetPath) || new FileInfo(targetPath).Length != asset.Bytes ||
                    !HashMatches(targetPath, asset.Hash))
                    throw new InvalidDataException("内置组件复制后大小或哈希与受信清单不一致");
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                FailureLog.Write("mas.bundled.copy", error, level: FailureLog.Level.Warning);
                try
                {
                    if (File.Exists(targetPath)) File.Delete(targetPath);
                }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
                {
                    FailureLog.Write("mas.bundled.copy-cleanup", cleanupError, level: FailureLog.Level.Info);
                }
            }
        }
        var url = AssetUrl(tag, asset.Name);
        var result = await UpdateService.DownloadAsync(url, targetPath, network, null, token,
            TimeSpan.FromMinutes(30), asset.Hash, readIdleTimeout: TimeSpan.FromSeconds(90), mirrorDelivery: false);
        token.ThrowIfCancellationRequested();
        if (!result.Ok) throw new IOException(result.Message);
        if (!File.Exists(targetPath) || new FileInfo(targetPath).Length != asset.Bytes ||
            !HashMatches(targetPath, asset.Hash))
            throw new InvalidDataException("组件文件大小或哈希与受信清单不一致");
    }

    private static (Package Package, Asset Asset, string Tag) ResolveTrustedAsset(string packageName, bool runtime)
    {
        var package = FindTarget(packageName) ?? throw new InvalidDataException("组件不在当前受信清单中");
        if (Current is not { } catalog) throw new InvalidDataException("当前受信组件目录不可用");
        var asset = runtime ? catalog.Runtime : package.Plugin;
        var tag = runtime ? catalog.RuntimeTag : package.Tag;
        if (runtime)
        {
            if (!package.SupportsExecution) throw new InvalidDataException("组件未声明跨机执行能力");
            if (!string.Equals(package.Runtime.Hash, asset.Hash, StringComparison.Ordinal) ||
                package.Runtime.Bytes != asset.Bytes)
                throw new InvalidDataException("组件运行时与当前受信目标不一致");
        }
        else if (!package.SupportsExecution && !IsDeclaredServiceDependency(package, catalog))
        {
            throw new InvalidDataException("组件未声明跨机执行能力，也未被受信跨机主包声明为服务依赖");
        }
        var expectedName = runtime ? "mas-runtime" : package.Name;
        if (!string.Equals(asset.Name, expectedName, StringComparison.Ordinal) ||
            !IsHash(asset.Hash) || asset.Bytes <= 0 || asset.Bytes > MaxArchiveBytes)
            throw new InvalidDataException("组件清单条目无效");
        return (package, asset, tag);
    }

    private static bool IsDeclaredServiceDependency(Package target, Catalog catalog)
    {
        if (target.RequiresElevation || !IsTrustedPluginSource(target.Source)) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        foreach (var main in catalog.Packages.Values)
        {
            if (main.Name == target.Name || !main.SupportsExecution || !main.SupportsMode("AutoProxy") ||
                main.RequiresElevation || !IsTrustedPluginSource(main.Source))
                continue;
            foreach (var item in main.ServicePlugins)
            {
                if (TryMatchServiceDependency(main, item, catalog, out var dependency))
                    queue.Enqueue(dependency.Name);
            }
        }
        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            if (string.Equals(name, target.Name, StringComparison.Ordinal)) return true;
            if (seen.Count >= MaxInstallGraphNodes || !seen.Add(name)) continue;
            if (!catalog.Packages.TryGetValue(name, out var owner) || owner.RequiresElevation ||
                !IsTrustedPluginSource(owner.Source))
                continue;
            foreach (var item in owner.ServicePlugins)
            {
                if (TryMatchServiceDependency(owner, item, catalog, out var dependency))
                    queue.Enqueue(dependency.Name);
            }
        }
        return false;
    }

    private static bool TryMatchServiceDependency(Package owner, ServicePlugin item, Catalog catalog,
        out Package dependency)
    {
        dependency = null!;
        if (!catalog.Packages.TryGetValue(item.Package, out var found) ||
            string.Equals(found.Name, owner.Name, StringComparison.Ordinal) ||
            !IsHash(item.Hash) || !string.Equals(item.Hash, found.Plugin.Hash, StringComparison.Ordinal) ||
            found.RequiresElevation || !IsTrustedPluginSource(found.Source) ||
            !IsServiceSpec(item.Module, out var moduleRoot) ||
            !IsServiceModuleRoot(moduleRoot, found.Module))
            return false;
        dependency = found;
        return true;
    }

    /// <summary>
    /// 读取当前已安装主插件所需的受信任服务插件，供 Worker 的 service_plugins 字段使用。
    /// 每个服务依赖都必须来自受信目录并按清单摘要实际安装且无需提权；缺失或不匹配时拒绝执行。
    /// 不执行或加载任何市场代码。
    /// </summary>
    internal static JsonArray ServicePluginsFor(string packageName)
    {
        var result = new JsonArray();
        if (!IsName(packageName) || Current is not { } catalog ||
            FindTarget(packageName) is not { } target) return result;
        var main = SelectInstalledOrTarget(target);
        if (!main.CoreReady)
        {
            main = FindInstalled(target, requireReady: false);
            if (main is null) return result;
        }
        if (!main.CoreReady) return result;
        var names = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal) { PackageNodeKey(main) };
        var pending = new Queue<Package>();
        foreach (var item in main.ServicePlugins)
        {
            if (!names.Add(item.Name))
                throw new InvalidDataException($"MAS 服务插件 {item.Name} 名称重复，拒绝执行");
            if (!TryResolveTrustedServiceDependency(main, item, catalog, out var dependency, out var reason))
                throw new InvalidDataException(reason);
            result.Add(new JsonObject
            {
                ["name"] = item.Name,
                ["module"] = item.Module,
                ["phase"] = item.Phase,
                ["config"] = item.Config?.DeepClone(),
                ["plugin_package"] = dependency.Name,
                ["plugin_hash"] = dependency.Plugin.Hash,
            });
            if (visited.Add(PackageNodeKey(dependency))) pending.Enqueue(dependency);
        }
        while (pending.Count > 0)
        {
            var owner = pending.Dequeue();
            foreach (var item in owner.ServicePlugins)
            {
                if (!TryResolveTrustedServiceDependency(owner, item, catalog, out var dependency, out var reason))
                    throw new InvalidDataException(reason);
                if (visited.Add(PackageNodeKey(dependency))) pending.Enqueue(dependency);
            }
        }
        return result;
    }

    private static bool TryResolveTrustedServiceDependency(Package owner, ServicePlugin item, Catalog catalog,
        out Package dependency, out string reason, DisplayProbe? probe = null)
    {
        dependency = null!;
        reason = string.Empty;
        if (!TryGetTrustedServiceTarget(owner, item, catalog, out var target, out _, out reason))
            return false;
        if (!TryResolveInstalledDependency(target, item.Hash, out dependency, out var detail, probe))
        {
            reason = $"MAS 服务插件 {item.Name} 无法执行：{detail}";
            return false;
        }
        if (dependency.RequiresElevation)
        {
            reason = $"MAS 服务插件 {item.Name} 无法执行：依赖 {dependency.Name} 的已安装版本需要提权";
            return false;
        }
        if (!IsTrustedPluginSource(dependency.Source))
        {
            reason = $"MAS 服务插件 {item.Name} 无法执行：依赖 {dependency.Name} 的已安装版本来源未受信任";
            return false;
        }
        if (!string.Equals(dependency.Plugin.Hash, item.Hash, StringComparison.Ordinal))
        {
            reason = $"MAS 服务插件 {item.Name} 无法执行：依赖 {dependency.Name} 的已安装版本摘要不匹配";
            return false;
        }
        return true;
    }

    private static bool TryGetTrustedServiceTarget(Package owner, ServicePlugin item, Catalog catalog,
        out Package target, out string moduleRoot, out string reason)
    {
        target = null!;
        moduleRoot = string.Empty;
        reason = string.Empty;
        if (!IsServiceSpec(item.Module, out moduleRoot))
        {
            reason = $"MAS 服务插件 {item.Name} 模块入口无效，拒绝执行";
            return false;
        }
        if (!catalog.Packages.TryGetValue(item.Package, out var found))
        {
            reason = $"MAS 服务插件 {item.Name} 无法执行：必需依赖 {item.Package} 不在当前受信组件目录中";
            return false;
        }
        target = found;
        if (string.Equals(target.Name, owner.Name, StringComparison.Ordinal))
        {
            reason = $"MAS 服务插件 {item.Name} 不能引用所属组件 {owner.Name} 自身";
            return false;
        }
        if (target.RequiresElevation)
        {
            reason = $"MAS 服务插件 {item.Name} 无法执行：依赖 {target.Name} 需要提权，普通权限会话不可用";
            return false;
        }
        if (!IsTrustedPluginSource(target.Source))
        {
            reason = $"MAS 服务插件 {item.Name} 无法执行：依赖 {target.Name} 的来源未受信任";
            return false;
        }
        if (!IsServiceModuleRoot(moduleRoot, target.Module))
        {
            reason = $"MAS 服务插件 {item.Name} 无法执行：模块 {item.Module} 不属于依赖 {target.Name}";
            return false;
        }
        if (!IsHash(item.Hash))
        {
            reason = $"MAS 服务插件 {item.Name} 无法执行：必需依赖 {target.Name} 的版本摘要无效";
            return false;
        }
        return true;
    }

    private static bool TryResolveInstalledDependency(Package target, string hash, out Package dependency,
        out string reason, DisplayProbe? probe = null)
    {
        dependency = null!;
        reason = string.Empty;
        if (!IsHash(hash))
        {
            reason = $"必需依赖 {target.Name} 的版本摘要无效";
            return false;
        }
        if (string.Equals(hash, target.Plugin.Hash, StringComparison.Ordinal))
        {
            if (ReadyForProbe(target.Runtime, probe) && ReadyForProbe(target.Plugin, probe))
            {
                dependency = target;
                return true;
            }
            reason = $"必需依赖 {target.Name}（{hash[..12]}）未安装或文件校验失败";
            return false;
        }
        if (!TryReadInstalledPackage(target, hash, out dependency, out var detail, probe: probe))
        {
            reason = $"必需依赖 {target.Name}（{hash[..12]}）{detail}";
            return false;
        }
        return true;
    }

    private static bool IsServiceModuleRoot(string moduleRoot, string packageModule) =>
        string.Equals(moduleRoot, packageModule, StringComparison.Ordinal) ||
        moduleRoot.StartsWith(packageModule + ".", StringComparison.Ordinal);

    private static bool IsSafeTag(string? tag) =>
        tag is { Length: > 0 and <= 120 } &&
        tag.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' or '+');

    private static bool HasLicenseFile(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory)
                .Any(path => Path.GetFileName(path).StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.install.license", error);
            return false;
        }
    }

    private static void WriteMetadata(string directory, Package package)
    {
        var servicePlugins = new JsonArray();
        foreach (var item in package.ServicePlugins)
        {
            servicePlugins.Add(new JsonObject
            {
                ["name"] = item.Name,
                ["module"] = item.Module,
                ["phase"] = item.Phase,
                ["config"] = item.Config?.DeepClone(),
                ["plugin_package"] = item.Package,
                ["plugin_hash"] = item.Hash,
            });
        }
        var metadata = new JsonObject
        {
            ["version"] = package.Version,
            ["tag"] = package.Tag,
            ["plugin_id"] = package.PluginId,
            ["module"] = package.Module,
            ["script_type"] = package.ScriptType,
            ["supports_execution"] = package.SupportsExecution,
            ["supports_main_execution"] = package.SupportsMainExecution,
            ["requires_elevation"] = package.RequiresElevation,
            ["supported_modes"] = new JsonArray(package.SupportedModes
                .Select(item => (JsonNode)JsonValue.Create(item)!).ToArray()),
            ["dependencies"] = new JsonArray(package.Dependencies
                .Select(item => (JsonNode)JsonValue.Create(item)!).ToArray()),
            ["display_name"] = package.DisplayName,
            ["license"] = package.License,
            ["source"] = package.Source,
            ["repository"] = package.Repository,
            ["entry"] = package.Plugin.Entry,
            ["bytes"] = package.Plugin.Bytes,
            ["runtime_sha256"] = package.Runtime.Hash,
            ["runtime_bytes"] = package.Runtime.Bytes,
            ["permissions"] = new JsonArray(package.Permissions.Select(item => (JsonNode)JsonValue.Create(item)!).ToArray()),
            ["editor"] = package.Editor?.ToJsonObject(),
            ["service_plugins"] = servicePlugins,
        };
        File.WriteAllText(Path.Combine(directory, ".component.json"), metadata.ToJsonString());
    }

    private static string ReadString(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : string.Empty;

    private static bool TryReadOptionalHashField(JsonObject node, string key, out string hash)
    {
        hash = string.Empty;
        if (!node.TryGetPropertyValue(key, out var value) || value is null) return true;
        if (value is not JsonValue json || !json.TryGetValue<string>(out var text) || !IsHash(text))
            return false;
        hash = text;
        return true;
    }

    private static bool TryReadOptionalHash(JsonElement element, string key, out string hash)
    {
        hash = string.Empty;
        if (!element.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return true;
        if (value.ValueKind != JsonValueKind.String) return false;
        var text = value.GetString();
        if (!IsHash(text)) return false;
        hash = text;
        return true;
    }

    private static bool HasNonNullPolicyField(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null;

    private static string ReadString(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? (value.GetString() ?? string.Empty).Trim() : string.Empty;

    private static bool ReadBool(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue<bool>(out var result) && result;

    private static long ReadLong(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue<long>(out var result) ? result : 0;

    private static string[] ReadStrings(JsonObject node, string key) =>
        node[key] is JsonArray array
            ? array.OfType<JsonValue>().Select(item => item.TryGetValue<string>(out var text) ? text.Trim() : string.Empty)
                .Where(text => text.Length > 0).Take(64).ToArray()
            : Array.Empty<string>();

    private static string ReadStringElement(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? (value.GetString() ?? string.Empty).Trim() : string.Empty;

    private static string ReadFirstString(JsonElement element, params string[] keys)
    {
        foreach (var key in keys)
        {
            var value = ReadStringElement(element, key);
            if (value.Length > 0) return value;
        }
        return string.Empty;
    }

    private static bool ReadBoolElement(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.True;

    private static long ReadLongElement(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var result) ? result : 0;

    private static string[] ReadStringArray(JsonElement element, string key)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(key, out var value) ||
            value.ValueKind != JsonValueKind.Array) return Array.Empty<string>();
        return value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => (item.GetString() ?? string.Empty).Trim()).Where(item => item.Length > 0).Take(64).ToArray();
    }

    private static bool IsName(string? name) =>
        name is { Length: > 0 and <= 80 } && name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.');

    private static bool IsAssetName(string? name) => name == "mas-runtime" || IsPackageName(name);

    private static bool IsPackageName(string? value) =>
        value is { Length: > 9 and <= 90 } &&
        value.StartsWith("auto-mas-", StringComparison.Ordinal) &&
        char.IsAsciiLetterOrDigit(value[9]) &&
        value.All(ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch == '-');

    private static bool IsHash(string? value) =>
        value is { Length: 64 } && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsModule(string? value) =>
        value is { Length: > 0 and <= 80 } && (char.IsAsciiLetter(value[0]) || value[0] == '_') &&
        value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');

    private static bool IsServiceSpec(string? value, out string moduleRoot)
    {
        moduleRoot = string.Empty;
        if (value is not { Length: > 3 and <= 180 } || value.Count(ch => ch == ':') != 1) return false;
        var separator = value.IndexOf(':');
        if (separator <= 0 || separator == value.Length - 1) return false;
        moduleRoot = value[..separator];
        var segments = moduleRoot.Split('.');
        if (segments.Length is 0 or > 8 || segments.Any(segment => !IsIdentifier(segment)) ||
            !IsIdentifier(value[(separator + 1)..]))
            return false;
        return true;
    }

    private static bool IsIdentifier(string? value) =>
        value is { Length: > 0 and <= 64 } && (char.IsAsciiLetter(value[0]) || value[0] == '_') &&
        value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');

    private static bool IsText(string? value, int max) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= max && value.All(ch => !char.IsControl(ch));

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0;

    private static bool IsTrustedPluginSource(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || uri.UserInfo.Length != 0 ||
            !uri.IsDefaultPort || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            return false;
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 4 && parts[0].Equals("AUTO-MAS-Project", StringComparison.Ordinal) &&
            parts[2].Equals("tree", StringComparison.Ordinal) && IsCommitSha(parts[3]) &&
            IsRepoName(parts[1]);
    }

    private static bool IsTrustedRepository(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || uri.UserInfo.Length != 0 ||
            !uri.IsDefaultPort || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            return false;
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 && parts[0].Equals("AUTO-MAS-Project", StringComparison.Ordinal) &&
            IsRepoName(parts[1]);
    }

    private static bool IsRepoName(string value) =>
        value is { Length: > 0 and <= 100 } &&
        value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.');

    private static bool IsCommitSha(string? value) =>
        value is { Length: 40 } && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');
}
