using System;
using System.Buffers.Binary;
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
using Microsoft.Win32.SafeHandles;
using Yomori.Models;

namespace Yomori.Services;

internal static partial class MasCommunity
{
    private const long MaxWheelBytes = 512L * 1024 * 1024;
    private const int MaxWheelEntries = 100_000;
    private const long MaxWheelExtractedBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxWheelMetadataBytes = 2 * 1024 * 1024;
    private const int MaxDependencyCount = 128;
    private const int MaxDependencyDepth = 24;
    private const int MaxDownloadRedirects = 4;

    private sealed record WheelMetadata(
        string Name, string Version, string Summary, string License, string Author, string Repository,
        string[] RequiresDist, string PluginId);

    private sealed record WheelFile(string Url, string FileName, string Sha256, long Size, int Score);

    private sealed class DependencyContext
    {
        internal DependencyContext(HttpClient client, string runtimeDirectory, string runtimeHash,
            string runtimeSdk, Dictionary<string, string> runtimeDistributions, string envSitePackages,
            string downloadsDirectory, string mainPackage, IProgress<string> status, CancellationToken token)
        {
            Client = client;
            RuntimeDirectory = runtimeDirectory;
            RuntimeHash = runtimeHash;
            RuntimeSdk = runtimeSdk;
            RuntimeDistributions = runtimeDistributions;
            EnvSitePackages = envSitePackages;
            DownloadsDirectory = downloadsDirectory;
            MainPackage = mainPackage;
            Status = status;
            Token = token;
        }

        internal HttpClient Client { get; }
        internal string RuntimeDirectory { get; }
        internal string RuntimeHash { get; }
        internal string RuntimeSdk { get; }
        internal Dictionary<string, string> RuntimeDistributions { get; }
        internal string EnvSitePackages { get; }
        internal string DownloadsDirectory { get; }
        internal string MainPackage { get; }
        internal IProgress<string> Status { get; }
        internal CancellationToken Token { get; }
        internal Dictionary<string, string> Installed { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal List<string> WheelHashes { get; } = new();
        internal HashSet<string> Visiting { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 从 MAS 插件中心条目安装到本机社区存储。只判断声明的 MAS 后端/SDK 兼容范围；
    /// 只做 HTTPS、来源摘要（提供时）、wheel 路径安全、依赖解包和失败清理。
    /// </summary>
    internal static async Task<MasComponents.Package> InstallAsync(MasListing listing,
        UpdateNetworkSettings network, IProgress<string> status, CancellationToken token)
    {
        if (listing is null) throw new ArgumentNullException(nameof(listing));
        if (MasComponents.FindTarget(listing.Package) is not null)
            throw new InvalidDataException("该插件在官方受信组件清单中，请使用官方受信安装入口。");
        var package = NormalizePackageName(listing.Package);
        var compatibility = MasCommunityCompat.Evaluate(listing);
        if (!compatibility.CanInstall)
            throw new InvalidDataException(compatibility.Message);

        status.Report("正在准备 MAS 私有运行时…");
        await MasComponents.InstallRuntimeAsync(network, status, token).ConfigureAwait(false);
        var downloads = EnsureLocalDirectory(Path.Combine(LocalRoot, "downloads"));
        var tempWheel = Path.Combine(downloads, "wheel-" + Guid.NewGuid().ToString("N") + ".whl");
        try
        {
            using var client = MasHostNetwork.CreateClient(network, timeout: TimeSpan.FromSeconds(60));
            status.Report($"正在解析社区插件 {listing.Name} 的 wheel…");
            WheelFile wheel;
            if (!string.IsNullOrWhiteSpace(listing.WheelUrl))
            {
                var url = RequireHttps(listing.WheelUrl, "社区插件下载地址");
                var sha = string.IsNullOrWhiteSpace(listing.WheelSha256)
                    ? string.Empty
                    : (IsHash(listing.WheelSha256.ToLowerInvariant()) ? listing.WheelSha256.ToLowerInvariant()
                        : throw new InvalidDataException("插件来源提供的摘要无效。"));
                wheel = new WheelFile(url.AbsoluteUri, Uri.UnescapeDataString(Path.GetFileName(url.AbsolutePath)),
                    sha, 0, 0);
            }
            else
            {
                var file = await ResolvePyPiWheelAsync(client, package, listing.Version, token: token)
                    .ConfigureAwait(false);
                wheel = file.File;
            }
            status.Report($"正在下载 {listing.Name} {listing.Version}…");
            await DownloadHttpsAsync(client, wheel.Url, tempWheel, wheel.Sha256, wheel.Size,
                progress: null, token: token).ConfigureAwait(false);
            return await InstallWheelCoreAsync(tempWheel, listing, package, listing.Version,
                listing.RequiresBackend, listing.RequiresApi, listing.WheelUrl.Length > 0 ? listing.WheelUrl : wheel.Url,
                network, status, token).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteFile(tempWheel);
        }
    }

    /// <summary>本机 .whl 补充入口：先复制同一份只读副本并计算摘要，再走与目录安装相同的解包流程。</summary>
    internal static async Task<MasComponents.Package> InstallLocalAsync(string wheelPath,
        UpdateNetworkSettings network, IProgress<string> status, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(wheelPath)) throw new InvalidDataException("请选择本地 .whl 文件。");
        var source = Path.GetFullPath(wheelPath.Trim());
        if (!File.Exists(source) || !source.EndsWith(".whl", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择有效的本地 .whl 文件。");
        if (IsReparsePoint(source)) throw new InvalidDataException("本地 wheel 不能是符号链接或重解析点。");
        status.Report("正在准备 MAS 私有运行时…");
        await MasComponents.InstallRuntimeAsync(network, status, token).ConfigureAwait(false);
        var downloads = EnsureLocalDirectory(Path.Combine(LocalRoot, "downloads"));
        var copy = Path.Combine(downloads, "local-" + Guid.NewGuid().ToString("N") + ".whl");
        try
        {
            await Task.Run(() =>
            {
                using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
                    FileOptions.SequentialScan);
                if (input.Length is <= 0 or > MaxWheelBytes)
                    throw new InvalidDataException("本地 wheel 大小无效。");
                using var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
                    FileOptions.WriteThrough);
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }, token).ConfigureAwait(false);
            return await InstallWheelCoreAsync(copy, null, null, null, string.Empty, string.Empty,
                source, network, status, token).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteFile(copy);
        }
    }

    internal static MasListing ListingForPackage(MasComponents.Package package) => new(
        package.Name, package.DisplayName, package.Version,
        "本机已安装的社区插件。", package.Dependencies.Length > 0
            ? string.Join("、", package.Dependencies) : "未声明",
        package.License, string.Empty, package.Repository, string.Empty, "脚本", "社区")
    {
        RequiresDist = package.Dependencies,
    };

    private static async Task<MasComponents.Package> InstallWheelCoreAsync(string wheelPath, MasListing? listing,
        string? expectedPackage, string? expectedVersion, string requiresBackend, string requiresApi,
        string sourceUrl, UpdateNetworkSettings network, IProgress<string> status, CancellationToken token)
    {
        var metadata = ReadWheelMetadata(wheelPath);
        var package = NormalizePackageName(metadata.Name);
        if (expectedPackage is not null && !string.Equals(package, expectedPackage, StringComparison.Ordinal))
            throw new InvalidDataException(
                $"wheel 包名 {metadata.Name} 与插件中心条目 {expectedPackage} 不一致。");
        if (!string.IsNullOrWhiteSpace(expectedVersion) &&
            !string.Equals(metadata.Version, expectedVersion.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"wheel 版本 {metadata.Version} 与插件中心条目 {expectedVersion} 不一致。");
        var compatibility = MasCommunityCompat.Evaluate(metadata.RequiresDist, requiresBackend, requiresApi);
        if (!compatibility.CanInstall) throw new InvalidDataException(compatibility.Message);

        var wheelHash = await Task.Run(() => HashFile(wheelPath), token).ConfigureAwait(false);
        var wheelBytes = new FileInfo(wheelPath).Length;
        if (!IsHash(wheelHash) || wheelBytes is <= 0 or > MaxWheelBytes)
            throw new InvalidDataException("wheel 摘要或大小无效。");

        if (TryLoadRecord(package, wheelHash, out var existing, out _) &&
            existing.ScriptType.Length > 0 &&
            TryBuildPackage(existing, out var existingPackage, out _) &&
            existingPackage.Ready && existingPackage.Editor is not null)
            return existingPackage;

        var (module, importRoot, entry) = DetectWheelLayout(wheelPath, metadata.PluginId);
        var runtime = MasComponents.RuntimeAsset
            ?? throw new InvalidDataException("当前构建缺少受信 MAS 运行时。");
        if (!runtime.Ready) throw new InvalidDataException("受信 MAS 运行时尚未安装完整。");
        var runtimeHash = runtime.Hash;
        var runtimeSdk = MasComponents.SdkVersion;
        var pluginStaging = Path.Combine(Root, ".staging-" + Guid.NewGuid().ToString("N"));
        var envStaging = Path.Combine(Root, ".staging-env-" + Guid.NewGuid().ToString("N"));
        var provisionalRecordPath = Path.Combine(RegistryRoot, "packages", package, wheelHash + ".json");
        var recordExisted = File.Exists(provisionalRecordPath);
        var createdPlugin = false;
        var createdEnv = false;
        string? pluginFinal = null;
        string? envFinal = null;
        try
        {
            EnsurePlainDirectory(Root);
            EnsurePlainDirectory(pluginStaging);
            status.Report("正在安全解压社区插件…");
            await Task.Run(() => ExtractWheelZip(wheelPath, pluginStaging, allowExisting: false, token),
                token).ConfigureAwait(false);
            if (!File.Exists(Path.Combine(pluginStaging, entry.Replace('/', Path.DirectorySeparatorChar))))
                throw new InvalidDataException("wheel 缺少插件模块入口文件。");
            var pluginTree = await Task.Run(() =>
                WriteCommunitySeal(pluginStaging, wheelHash, $"社区插件 {package}"), token).ConfigureAwait(false);

            EnsurePlainDirectory(envStaging);
            var envSite = Path.Combine(envStaging, "site-packages");
            EnsurePlainDirectory(envSite);
            using (var client = MasHostNetwork.CreateClient(network, timeout: TimeSpan.FromSeconds(60)))
            {
                var runtimeDistributions = await Task.Run(() => ReadRuntimeDistributions(runtime.DirectoryPath), token)
                    .ConfigureAwait(false);
                var context = new DependencyContext(client, runtime.DirectoryPath, runtimeHash, runtimeSdk,
                    runtimeDistributions, envSite, Path.Combine(LocalRoot, "downloads", "deps"), package, status, token);
                await InstallRequirementListAsync(metadata.RequiresDist, context, depth: 0)
                    .ConfigureAwait(false);
                var depHashes = context.WheelHashes.OrderBy(item => item, StringComparer.Ordinal).ToArray();
                var envId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    "yomori-community-env-v1\n" + runtimeHash + "\n" + string.Join("\n", depHashes))))
                    .ToLowerInvariant();
                File.WriteAllText(Path.Combine(envSite, ".yomori-community-env"), envId, Encoding.ASCII);
                var envTree = await Task.Run(() => WriteCommunitySeal(envStaging, envId, "社区插件环境"), token)
                    .ConfigureAwait(false);
                envFinal = Path.Combine(Root, "envs", envId);
                EnsurePlainDirectory(Path.Combine(Root, "envs"));
                var activatedEnvTree = ActivateSealedDirectory(envStaging, envFinal, envId, envTree,
                    "site-packages/.yomori-community-env", "社区插件环境", out createdEnv);
                envTree = activatedEnvTree;

                pluginFinal = Path.Combine(Root, "plugins", package, wheelHash);
                EnsurePlainDirectory(Path.Combine(Root, "plugins"));
                EnsurePlainDirectory(Path.Combine(Root, "plugins", package));
                var activatedPluginTree = ActivateSealedDirectory(pluginStaging, pluginFinal, wheelHash, pluginTree,
                    entry, $"社区插件 {package}", out createdPlugin);
                pluginTree = activatedPluginTree;

                var displayName = listing is not null && listing.Name.Length > 0 ? listing.Name
                    : metadata.Summary.Length > 0 ? metadata.Summary : package;
                if (displayName.Length > 120) displayName = displayName[..120];
                var source = listing is not null && listing.Repository.Length > 0 ? listing.Repository
                    : metadata.Repository.Length > 0 ? metadata.Repository : sourceUrl;
                if (source.Length > 500) source = source[..500];
                var repository = listing is not null && listing.Repository.Length > 0
                    ? listing.Repository : metadata.Repository;
                if (repository.Length > 500) repository = repository[..500];
                var license = listing is not null && listing.License.Length > 0
                    ? listing.License : metadata.License;
                var author = listing is not null && listing.Author.Length > 0
                    ? listing.Author : metadata.Author;
                var record = new MasCommunityRecord
                {
                    Schema = 1,
                    Package = package,
                    Version = metadata.Version,
                    DisplayName = displayName,
                    Description = listing?.Description ?? metadata.Summary,
                    Module = module,
                    Entry = entry,
                    ImportRoot = importRoot,
                    WheelHash = wheelHash,
                    WheelBytes = wheelBytes,
                    WheelUrl = sourceUrl.Length > 500 ? sourceUrl[..500] : sourceUrl,
                    Source = source,
                    Repository = repository,
                    Homepage = listing?.Homepage ?? string.Empty,
                    License = license,
                    Author = author,
                    RequiresBackend = requiresBackend,
                    RequiresApi = requiresApi,
                    RequiresDist = metadata.RequiresDist,
                    ScriptType = "Community",
                    RuntimeHash = runtimeHash,
                    EnvId = envId,
                    PluginTree = pluginTree,
                    EnvTree = envTree,
                    InstalledAt = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                    Editor = new JsonObject(),
                    ServicePlugins = new JsonArray(),
                };
                await SaveRecordAsync(record, token).ConfigureAwait(false);
                status.Report("正在读取插件声明与配置项…");
                var (scriptType, editor) = await QueryWorkerSchemaAsync(record, token).ConfigureAwait(false);
                record.ScriptType = scriptType;
                record.Editor = editor;
                record.SchemaError = string.Empty;
                await SaveRecordAsync(record, token).ConfigureAwait(false);
                if (!TryBuildPackage(record, out var installed, out var buildError))
                    throw new InvalidDataException(buildError);
                if (!VerifyCommunityPackage(installed, out var verifyError))
                    throw new InvalidDataException(verifyError);
                return installed;
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.community.install-cleanup", error, level: FailureLog.Level.Info, coalesce: true);
            if (!recordExisted) TryDeleteFile(provisionalRecordPath);
            if (createdPlugin && pluginFinal is not null) TryDeleteDirectory(pluginFinal);
            if (createdEnv && envFinal is not null) TryDeleteDirectory(envFinal);
            throw;
        }
        finally
        {
            TryDeleteDirectory(pluginStaging);
            TryDeleteDirectory(envStaging);
        }
    }

    private static string ActivateSealedDirectory(string staging, string final, string marker, string tree,
        string requiredEntry, string label, out bool created)
    {
        created = false;
        if (Directory.Exists(final))
        {
            if (TryReadExistingSealTree(final, marker, requiredEntry, label, out var existingTree))
            {
                TryDeleteDirectory(staging);
                return existingTree;
            }
            var backup = final + ".previous-" + Guid.NewGuid().ToString("N");
            Directory.Move(final, backup);
            try
            {
                Directory.Move(staging, final);
            }
            catch (Exception error)
            {
                FailureLog.Write("mas.community.activate-rollback", error, level: FailureLog.Level.Warning);
                if (!Directory.Exists(final) && Directory.Exists(backup)) Directory.Move(backup, final);
                throw;
            }
            created = true;
            TryDeleteDirectory(backup);
            return tree;
        }
        Directory.Move(staging, final);
        created = true;
        return tree;
    }

    private static bool TryReadExistingSealTree(string directory, string marker, string requiredEntry, string label,
        out string tree)
    {
        tree = string.Empty;
        try
        {
            var seal = Path.Combine(directory, ".files");
            if (!File.Exists(seal) || IsReparsePoint(seal)) return false;
            var bytes = File.ReadAllBytes(seal);
            tree = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return VerifyCommunityDirectory(directory, marker, tree, requiredEntry, label, out _);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            FailureLog.Write("mas.community.seal-tree", error, level: FailureLog.Level.Info);
            tree = string.Empty;
            return false;
        }
    }

    private static string EnsureLocalDirectory(string directory)
    {
        var full = Path.GetFullPath(directory);
        Directory.CreateDirectory(full);
        return full;
    }

    private static async Task<(string Package, WheelFile File)> ResolvePyPiWheelAsync(HttpClient client,
        string packageName, string? exactVersion, string? spec = null, CancellationToken token = default)
    {
        var package = NormalizePackageName(packageName);
        string jsonText;
        if (!string.IsNullOrWhiteSpace(exactVersion) || TryExactVersion(spec, out exactVersion))
        {
            var version = (exactVersion ?? string.Empty).Trim();
            var url = $"https://pypi.org/pypi/{Uri.EscapeDataString(package)}/{Uri.EscapeDataString(version)}/json";
            jsonText = await GetStringHttpsAsync(client, url, 4 * 1024 * 1024, token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;
            var actualVersion = Field(root, "info", "version");
            if (actualVersion.Length > 0 && !string.Equals(actualVersion, version, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"PyPI 返回的版本 {actualVersion} 与请求的 {version} 不一致。");
            JsonElement urls = root.TryGetProperty("urls", out var urlsNode) && urlsNode.ValueKind == JsonValueKind.Array
                ? urlsNode : default;
            var wheel = PickBestWheel(urls);
            if (wheel is null)
                throw new InvalidDataException($"未找到 {package} {version} 适配当前 Windows x64 运行环境的 wheel。");
            return (package, wheel);
        }

        var indexUrl = $"https://pypi.org/pypi/{Uri.EscapeDataString(package)}/json";
        jsonText = await GetStringHttpsAsync(client, indexUrl, 8 * 1024 * 1024, token).ConfigureAwait(false);
        using (var doc = JsonDocument.Parse(jsonText))
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("releases", out var releases) || releases.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"PyPI 未返回 {package} 的可用版本。");
            if (!MasCommunityCompat.TryParseSpecifierSet(spec ?? string.Empty, out var specifier))
                throw new InvalidDataException($"无法解析依赖版本范围：{package} {spec}");
            string? bestVersion = null;
            WheelFile? bestWheel = null;
            MasCommunityCompat.Version? bestParsed = null;
            foreach (var release in releases.EnumerateObject())
            {
                if (!MasCommunityCompat.Version.TryParse(release.Name, out var parsed)) continue;
                if (!string.IsNullOrWhiteSpace(spec) && !specifier.Matches(release.Name)) continue;
                if (bestParsed is not null && parsed.CompareTo(bestParsed) <= 0) continue;
                var wheel = PickBestWheel(release.Value);
                if (wheel is null) continue;
                bestParsed = parsed;
                bestVersion = release.Name;
                bestWheel = wheel;
            }
            if (bestWheel is null || bestVersion is null)
                throw new InvalidDataException($"未找到 {package} 满足 {spec} 且适配 Windows x64 的 wheel。");
            return (package, bestWheel);
        }
    }

    private static bool TryExactVersion(string? spec, out string? version)
    {
        version = null;
        var text = (spec ?? string.Empty).Trim();
        if (!text.StartsWith("==", StringComparison.Ordinal) || text.StartsWith("===", StringComparison.Ordinal))
            return false;
        var value = text[2..].Trim();
        if (value.Length == 0 || value.Contains(',') || value.Contains('*') || value.Contains(';')) return false;
        version = value;
        return true;
    }

    private static WheelFile? PickBestWheel(JsonElement files)
    {
        if (files.ValueKind != JsonValueKind.Array) return null;
        WheelFile? best = null;
        foreach (var item in files.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var type = item.TryGetProperty("packagetype", out var typeNode) && typeNode.ValueKind == JsonValueKind.String
                ? typeNode.GetString() : string.Empty;
            if (!string.Equals(type, "bdist_wheel", StringComparison.OrdinalIgnoreCase)) continue;
            var url = item.TryGetProperty("url", out var urlNode) && urlNode.ValueKind == JsonValueKind.String
                ? (urlNode.GetString() ?? string.Empty).Trim() : string.Empty;
            var fileName = item.TryGetProperty("filename", out var nameNode) && nameNode.ValueKind == JsonValueKind.String
                ? (nameNode.GetString() ?? string.Empty).Trim() : string.Empty;
            if (url.Length == 0 || fileName.Length == 0 || !fileName.EndsWith(".whl", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length > 0)
                continue;
            var score = WheelCompatibilityScore(fileName);
            if (score < 0) continue;
            var sha = string.Empty;
            if (item.TryGetProperty("digests", out var digests) && digests.ValueKind == JsonValueKind.Object &&
                digests.TryGetProperty("sha256", out var shaNode) && shaNode.ValueKind == JsonValueKind.String)
                sha = (shaNode.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            if (sha.Length > 0 && !IsHash(sha)) sha = string.Empty;
            long size = 0;
            if (item.TryGetProperty("size", out var sizeNode) && sizeNode.ValueKind == JsonValueKind.Number)
                sizeNode.TryGetInt64(out size);
            if (size < 0 || size > MaxWheelBytes) continue;
            var candidate = new WheelFile(url, fileName, sha, size, score);
            if (best is null || candidate.Score < best.Score) best = candidate;
        }
        return best;
    }

    private static int WheelCompatibilityScore(string fileName)
    {
        var stem = fileName.EndsWith(".whl", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^4] : fileName;
        var parts = stem.Split('-');
        if (parts.Length < 5) return -1;
        var python = parts[^3];
        var abi = parts[^2];
        var platform = parts[^1];
        if (!string.Equals(platform, "any", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(platform, "win_amd64", StringComparison.OrdinalIgnoreCase))
            return -1;
        var pyOk = python.Split('.').Any(tag =>
            tag.Equals("py3", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("py312", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("cp312", StringComparison.OrdinalIgnoreCase));
        if (!pyOk) return -1;
        var abiScore = abi.ToLowerInvariant() switch
        {
            "none" => 0,
            "abi3" => 1,
            "cp312" => 2,
            _ => -1,
        };
        if (abiScore < 0) return -1;
        var pyScore = python.Equals("py3", StringComparison.OrdinalIgnoreCase) ? 0
            : python.Equals("cp312", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
        var platformScore = string.Equals(platform, "any", StringComparison.OrdinalIgnoreCase) ? 0 : 10;
        return platformScore + abiScore * 2 + pyScore;
    }

    private static async Task<string> GetStringHttpsAsync(HttpClient client, string url, int limit,
        CancellationToken token)
    {
        var uri = RequireHttps(url, "PyPI 地址");
        for (var hop = 0; hop <= MaxDownloadRedirects; hop++)
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                uri = NextHttpsRedirect(uri, location);
                continue;
            }
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                throw new InvalidDataException("未在 PyPI 找到对应的社区插件发布包。");
            response.EnsureSuccessStatusCode();
            var length = response.Content.Headers.ContentLength;
            if (length.HasValue && length.Value > limit)
                throw new InvalidDataException("PyPI 响应超过大小上限。");
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, token).ConfigureAwait(false);
                if (read == 0) break;
                if (buffer.Length + read > limit) throw new InvalidDataException("PyPI 响应超过大小上限。");
                buffer.Write(chunk, 0, read);
            }
            return Encoding.UTF8.GetString(buffer.ToArray());
        }
        throw new InvalidDataException("插件下载重定向次数过多。");
    }

    private static async Task DownloadHttpsAsync(HttpClient client, string url, string destination, string? sha256,
        long expectedBytes, IProgress<double>? progress, CancellationToken token)
    {
        var uri = RequireHttps(url, "社区插件下载地址");
        var directory = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var part = destination + ".part";
        try
        {
            using var response = await GetFollowingHttpsAsync(client, uri, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength;
            if (total.HasValue && total.Value > MaxWheelBytes)
                throw new InvalidDataException("社区插件 wheel 超过大小上限。");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long received = 0;
            await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using (var sink = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920,
                             true))
            {
                var buffer = new byte[81920];
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var read = await source.ReadAsync(buffer, token).ConfigureAwait(false);
                    if (read == 0) break;
                    received += read;
                    if (received > MaxWheelBytes) throw new InvalidDataException("社区插件 wheel 超过大小上限。");
                    await sink.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    hash.AppendData(buffer, 0, read);
                    if (total.HasValue && total.Value > 0)
                        progress?.Report((double)received / total.Value);
                }
                await sink.FlushAsync(token).ConfigureAwait(false);
            }
            if (received == 0) throw new InvalidDataException("插件下载内容为空。");
            if (total.HasValue && received != total.Value)
                throw new InvalidDataException("插件下载内容不完整。");
            if (expectedBytes > 0 && received != expectedBytes)
                throw new InvalidDataException("插件下载大小与来源声明不一致。");
            var digest = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(sha256) &&
                !string.Equals(digest, sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("插件 wheel SHA-256 校验失败。");
            File.Move(part, destination, overwrite: true);
        }
        finally
        {
            TryDeleteFile(part);
        }
    }

    private static async Task<HttpResponseMessage> GetFollowingHttpsAsync(HttpClient client, Uri uri,
        CancellationToken token)
    {
        for (var hop = 0; hop <= MaxDownloadRedirects; hop++)
        {
            var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                uri = NextHttpsRedirect(uri, location);
                response.Dispose();
                continue;
            }
            return response;
        }
        throw new InvalidDataException("插件下载重定向次数过多。");
    }

    private static Uri RequireHttps(string value, string label)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length > 0 || !uri.IsDefaultPort || string.IsNullOrWhiteSpace(uri.Host))
            throw new InvalidDataException("社区插件只允许使用不含凭据的 HTTPS 地址。");
        return uri;
    }

    private static Uri NextHttpsRedirect(Uri current, Uri location)
    {
        var next = location.IsAbsoluteUri ? location : new Uri(current, location);
        return RequireHttps(next.ToString(), "社区插件重定向地址");
    }

    private static WheelMetadata ReadWheelMetadata(string wheelPath)
    {
        using var archive = OpenWheel(wheelPath);
        ZipArchiveEntry? metadata = null;
        foreach (var entry in archive.Entries)
        {
            var entryName = entry.FullName.Replace('\\', '/');
            if (entryName.EndsWith(".dist-info/METADATA", StringComparison.OrdinalIgnoreCase) &&
                entryName.Count(ch => ch == '/') == 1)
            {
                metadata = entry;
                break;
            }
        }
        if (metadata is null || metadata.Length <= 0 || metadata.Length > MaxWheelMetadataBytes)
            throw new InvalidDataException("wheel 缺少有效的 METADATA 元数据。");
        string text;
        using (var reader = new StreamReader(metadata.Open(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            text = reader.ReadToEnd();
        var headers = ParseMetadataHeaders(text);
        string First(string key) => headers.TryGetValue(key, out var values) && values.Count > 0
            ? values[0].Trim() : string.Empty;
        var name = First("Name");
        var version = First("Version");
        if (name.Length is 0 or > 160 || version.Length is 0 or > 80 || version.Any(char.IsControl))
            throw new InvalidDataException("wheel 元数据缺少有效的包名或版本。");
        var license = First("License-Expression");
        if (license.Length == 0) license = First("License");
        if (license.Length > 200) license = "见 wheel 元数据";
        var author = First("Author");
        if (author.Length == 0) author = First("Author-email");
        if (author.Length > 120) author = author[..120];
        var summary = First("Summary");
        if (summary.Length > 1200) summary = summary[..1200];
        var repository = string.Empty;
        if (headers.TryGetValue("Project-URL", out var projectUrls))
        {
            foreach (var item in projectUrls)
            {
                var parts = item.Split(',', 2);
                if (parts.Length != 2) continue;
                var kind = parts[0].Trim();
                var url = parts[1].Trim();
                if ((kind.Equals("Repository", StringComparison.OrdinalIgnoreCase) ||
                     kind.Equals("Source", StringComparison.OrdinalIgnoreCase) ||
                     kind.Equals("Homepage", StringComparison.OrdinalIgnoreCase) ||
                     kind.Equals("Code", StringComparison.OrdinalIgnoreCase)) &&
                    Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                {
                    repository = url;
                    if (kind.Equals("Repository", StringComparison.OrdinalIgnoreCase)) break;
                }
            }
        }
        var requires = headers.TryGetValue("Requires-Dist", out var requirements)
            ? requirements.Select(item => item.Trim()).Where(item => item.Length > 0 && item.Length <= 500)
                .Take(128).ToArray()
            : Array.Empty<string>();
        var pluginId = string.Empty;
        if (headers.TryGetValue("Keywords", out var keywords))
        {
            foreach (var keyword in keywords.SelectMany(item => item.Split(',', StringSplitOptions.TrimEntries)))
            {
                if (keyword.StartsWith("auto-mas-id:", StringComparison.Ordinal))
                {
                    pluginId = keyword["auto-mas-id:".Length..].Trim();
                    break;
                }
            }
        }
        return new WheelMetadata(name, version, summary, license, author, repository, requires, pluginId);
    }

    private static Dictionary<string, List<string>> ParseMetadataHeaders(string text)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        string? current = null;
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (raw.Length == 0) break;
            if ((raw[0] is ' ' or '\t') && current is not null)
            {
                var list = result[current];
                list[^1] = (list[^1] + " " + raw.Trim()).Trim();
                continue;
            }
            var colon = raw.IndexOf(':');
            if (colon <= 0) continue;
            current = raw[..colon].Trim();
            var value = raw[(colon + 1)..].Trim();
            if (!result.TryGetValue(current, out var values))
            {
                values = new List<string>();
                result[current] = values;
            }
            values.Add(value);
        }
        return result;
    }

    private static (string Module, string ImportRoot, string Entry) DetectWheelLayout(string wheelPath,
        string pluginId)
    {
        using var archive = OpenWheel(wheelPath);
        var candidates = new Dictionary<(string Module, string ImportRoot), int>();
        foreach (var zipEntry in archive.Entries)
        {
            var name = zipEntry.FullName.Replace('\\', '/');
            if (name.EndsWith('/')) continue;
            var parts = name.Split('/');
            string? module = null;
            string? importRoot = null;
            if (parts.Length >= 2 && parts[1].Equals("__init__.py", StringComparison.Ordinal))
            {
                module = parts[0];
                importRoot = ".";
            }
            else if (parts.Length == 3 && parts[0].Equals("src", StringComparison.Ordinal) &&
                     parts[2].Equals("__init__.py", StringComparison.Ordinal))
            {
                module = parts[1];
                importRoot = "src";
            }
            if (module is null || importRoot is null) continue;
            if (module.EndsWith(".dist-info", StringComparison.OrdinalIgnoreCase) || module.StartsWith('.'))
                continue;
            if (!IsModule(module)) continue;
            var key = (module, importRoot);
            candidates[key] = candidates.TryGetValue(key, out var count) ? count + 1 : 1;
        }
        if (candidates.Count == 0) throw new InvalidDataException("wheel 中未找到标准 Python 插件模块入口。");
        var ordered = candidates.OrderByDescending(item => item.Value)
            .ThenBy(item => item.Key.Module, StringComparer.Ordinal).ToArray();
        if (ordered.Length > 1 && ordered[0].Value == ordered[1].Value)
        {
            var byId = ordered.Where(item => item.Key.Module.Equals(pluginId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (byId.Length == 1) ordered = byId.Concat(ordered.Where(item => item.Key != byId[0].Key)).ToArray();
            else throw new InvalidDataException("wheel 包含多个可能的插件模块，无法确定入口。");
        }
        var selected = ordered[0].Key;
        var entry = selected.ImportRoot == "." ? $"{selected.Module}/__init__.py"
            : $"src/{selected.Module}/__init__.py";
        if (!archive.Entries.Any(item =>
                item.FullName.Replace('\\', '/').Equals(entry, StringComparison.Ordinal)))
            throw new InvalidDataException("wheel 缺少插件模块入口文件。");
        return (selected.Module, selected.ImportRoot, entry);
    }

    private static ZipArchive OpenWheel(string wheelPath)
    {
        try
        {
            return ZipFile.OpenRead(wheelPath);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.community.wheel-open", error, level: FailureLog.Level.Warning);
            throw new InvalidDataException("wheel 归档损坏或无法读取。", error);
        }
    }

    private static void ExtractWheelZip(string wheelPath, string destination, bool allowExisting,
        CancellationToken token)
    {
        var root = Path.GetFullPath(destination);
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        using var archive = OpenWheel(wheelPath);
        if (archive.Entries.Count > MaxWheelEntries)
            throw new InvalidDataException("wheel 文件数量超过上限。");
        long total = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            var rawName = entry.FullName.Replace('\\', '/');
            if (rawName.Length == 0 || rawName[0] == '/' || rawName.Contains(':') ||
                rawName.Any(ch => ch < 32 || ch == '\u007f'))
                throw new InvalidDataException("wheel 包含不安全的路径。");
            var isDirectory = rawName.EndsWith('/');
            var trimmed = isDirectory ? rawName[..^1] : rawName;
            if (trimmed.Length == 0 || !IsSafeRelativePath(trimmed))
                throw new InvalidDataException("wheel 包含越界或不安全的路径。");
            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("wheel 包含符号链接。");
            var segments = trimmed.Split('/');
            if (segments.Length == 1 && IsRootManagement(segments[0]))
                throw new InvalidDataException("wheel 包含保留的管理文件名。");
            if (!seen.Add(trimmed))
                throw new InvalidDataException("wheel 包含重复路径。");
            var target = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));
            if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("wheel 解包路径越出目标目录。");
            if (isDirectory || entry.Name.Length == 0)
            {
                EnsurePlainDirectory(target);
                continue;
            }
            if (entry.Length < 0 || entry.Length > MaxWheelBytes || total + entry.Length > MaxWheelExtractedBytes)
                throw new InvalidDataException("wheel 解压内容超过大小上限。");
            var parent = Path.GetDirectoryName(target)!;
            EnsurePlainDirectory(parent);
            if (allowExisting && File.Exists(target))
            {
                using var existing = File.OpenRead(target);
                using var incoming = entry.Open();
                var same = existing.Length == entry.Length && StreamsEqual(existing, incoming);
                if (!same) throw new InvalidDataException($"依赖 wheel 文件冲突：{trimmed}");
                continue;
            }
            using (var input = entry.Open())
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
                       true))
            {
                var buffer = new byte[81920];
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var read = input.Read(buffer, 0, buffer.Length);
                    if (read == 0) break;
                    total += read;
                    if (total > MaxWheelExtractedBytes)
                        throw new InvalidDataException("wheel 解压内容超过大小上限。");
                    output.Write(buffer, 0, read);
                }
            }
        }
    }

    private static bool StreamsEqual(Stream left, Stream right)
    {
        var leftBuffer = new byte[81920];
        var rightBuffer = new byte[81920];
        while (true)
        {
            var leftRead = left.Read(leftBuffer, 0, leftBuffer.Length);
            var rightRead = right.Read(rightBuffer, 0, rightBuffer.Length);
            if (leftRead != rightRead) return false;
            if (leftRead == 0) return true;
            if (!leftBuffer.AsSpan(0, leftRead).SequenceEqual(rightBuffer.AsSpan(0, rightRead))) return false;
        }
    }

    private static Dictionary<string, string> ReadRuntimeDistributions(string runtimeDirectory)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[]
                 {
                     Path.Combine(runtimeDirectory, "Lib", "site-packages"),
                     Path.Combine(runtimeDirectory, "sdk"),
                 })
        {
            try
            {
                if (!Directory.Exists(root) || IsReparsePoint(root)) continue;
                foreach (var directory in Directory.EnumerateDirectories(root, "*.dist-info"))
                {
                    if (IsReparsePoint(directory)) continue;
                    var metadataFile = Path.Combine(directory, "METADATA");
                    if (!File.Exists(metadataFile) || IsReparsePoint(metadataFile)) continue;
                    var info = new FileInfo(metadataFile);
                    if (info.Length is <= 0 or > MaxWheelMetadataBytes) continue;
                    var headers = ParseMetadataHeaders(File.ReadAllText(metadataFile, Encoding.UTF8));
                    var name = headers.TryGetValue("Name", out var names) && names.Count > 0 ? names[0].Trim() : string.Empty;
                    var version = headers.TryGetValue("Version", out var versions) && versions.Count > 0
                        ? versions[0].Trim() : string.Empty;
                    if (name.Length > 0 && version.Length > 0)
                        result[MasCommunityCompat.NormalizeProject(name)] = version;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                FailureLog.Write("mas.community.runtime-distributions", error, level: FailureLog.Level.Info);
            }
        }
        return result;
    }

    private static async Task InstallRequirementListAsync(string[] requirements, DependencyContext context, int depth)
    {
        foreach (var raw in requirements)
        {
            context.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(raw) || SkipRequirementMarker(raw)) continue;
            if (!MasCommunityCompat.TryParseRequirement(raw, out var name, out var spec))
                throw new InvalidDataException($"无法解析插件依赖声明：{raw}");
            await InstallRequirementAsync(name, spec, context, depth).ConfigureAwait(false);
        }
    }

    private static async Task InstallRequirementAsync(string name, string spec, DependencyContext context, int depth)
    {
        var normalized = MasCommunityCompat.NormalizeProject(name);
        if (normalized == "auto-mas-core")
        {
            if (!SpecMatches(spec, context.RuntimeSdk))
                throw new InvalidDataException(
                    $"插件需要 auto-mas-core {spec}，当前内置 SDK 为 {context.RuntimeSdk}。");
            return;
        }
        if (normalized == MasCommunityCompat.NormalizeProject(context.MainPackage)) return;
        if (context.RuntimeDistributions.TryGetValue(normalized, out var runtimeVersion) &&
            SpecMatches(spec, runtimeVersion))
            return;
        if (context.Installed.TryGetValue(normalized, out var installedVersion))
        {
            if (SpecMatches(spec, installedVersion)) return;
            throw new InvalidDataException($"插件依赖 {name} 的版本要求与已安装的 {installedVersion} 冲突。");
        }
        if (depth > MaxDependencyDepth || context.Installed.Count >= MaxDependencyCount ||
            !context.Visiting.Add(normalized))
            throw new InvalidDataException("插件依赖数量或层级超过上限。");
        var tempWheel = Path.Combine(EnsureLocalDirectory(context.DownloadsDirectory),
            "dep-" + Guid.NewGuid().ToString("N") + ".whl");
        try
        {
            context.Status.Report($"正在准备依赖 {name}…");
            var (package, file) = await ResolvePyPiWheelAsync(context.Client, name, null, spec, context.Token)
                .ConfigureAwait(false);
            await DownloadHttpsAsync(context.Client, file.Url, tempWheel, file.Sha256, file.Size,
                progress: null, token: context.Token).ConfigureAwait(false);
            var metadata = ReadWheelMetadata(tempWheel);
            if (!string.Equals(MasCommunityCompat.NormalizeProject(metadata.Name), normalized,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"依赖 wheel 包名 {metadata.Name} 与 {name} 不一致。");
            if (!SpecMatches(spec, metadata.Version))
                throw new InvalidDataException($"依赖 {name} 的 wheel 版本 {metadata.Version} 不满足 {spec}。");
            context.Status.Report($"正在解压依赖 {name} {metadata.Version}…");
            ExtractWheelZip(tempWheel, context.EnvSitePackages, allowExisting: true, context.Token);
            context.Installed[normalized] = metadata.Version;
            context.WheelHashes.Add(HashFile(tempWheel));
            await InstallRequirementListAsync(metadata.RequiresDist, context, depth + 1).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteFile(tempWheel);
        }
        context.Visiting.Remove(normalized);
    }

    private static bool SkipRequirementMarker(string requirement)
    {
        var markerIndex = requirement.IndexOf(';');
        if (markerIndex < 0) return false;
        var marker = requirement[(markerIndex + 1)..];
        if (marker.Contains("extra", StringComparison.OrdinalIgnoreCase)) return true;
        if ((marker.Contains("sys_platform", StringComparison.OrdinalIgnoreCase) ||
             marker.Contains("platform_system", StringComparison.OrdinalIgnoreCase) ||
             marker.Contains("os_name", StringComparison.OrdinalIgnoreCase)) &&
            (marker.Contains("linux", StringComparison.OrdinalIgnoreCase) ||
             marker.Contains("darwin", StringComparison.OrdinalIgnoreCase) ||
             marker.Contains("macos", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    private static bool SpecMatches(string spec, string version)
    {
        if (string.IsNullOrWhiteSpace(spec)) return true;
        if (!MasCommunityCompat.TryParseSpecifierSet(spec, out var set)) return false;
        return set.Matches(version);
    }

    private static string Field(JsonElement root, string parent, string key)
    {
        if (!root.TryGetProperty(parent, out var node) || node.ValueKind != JsonValueKind.Object) return string.Empty;
        return node.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? string.Empty).Trim() : string.Empty;
    }

    private static async Task<(string ScriptType, JsonObject Editor)> QueryWorkerSchemaAsync(
        MasCommunityRecord record, CancellationToken token)
    {
        if (MasComponents.RuntimeAsset is not { } runtime)
            throw new InvalidDataException("当前构建缺少受信 MAS 运行时。");
        var python = Path.Combine(runtime.DirectoryPath, "python.exe");
        if (!File.Exists(python)) throw new InvalidDataException("MAS 私有运行时尚未安装完整。");
        var pipeName = "YomoriMas_" + Guid.NewGuid().ToString("N");
        using var pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 65536, 65536,
            CurrentUserPipeSecurity());
        var start = new ProcessStartInfo
        {
            FileName = python,
            WorkingDirectory = runtime.DirectoryPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var key in start.Environment.Keys
                     .Where(item => item.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase) ||
                                    item.Equals("__PYVENV_LAUNCHER__", StringComparison.OrdinalIgnoreCase))
                     .ToArray())
            start.Environment.Remove(key);
        foreach (var arg in new[]
                 {
                     // 与 MasRunHost.Bind 的社区本机启动参数保持同一种格式；这里额外由宿主
                     // 通过标准 Worker 通道发送一次声明读取请求并等待 host_schema。
                     "-I", "-B", "-X", "utf8", "-m", "yomori_worker", pipeName,
                     "--mas-community",
                     "--mas-package", record.Package,
                     "--mas-module", record.Module,
                     "--mas-runtime", record.RuntimeHash,
                     "--mas-hash", record.WheelHash,
                 })
            start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        if (!process.Start()) throw new InvalidDataException("无法启动本机 MAS Worker 读取插件声明。");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(token);
            connect.CancelAfter(TimeSpan.FromSeconds(60));
            var connectTask = pipe.WaitForConnectionAsync(connect.Token);
            var exitTask = process.WaitForExitAsync(token);
            var completed = await Task.WhenAny(connectTask, exitTask).ConfigureAwait(false);
            if (completed == exitTask && !pipe.IsConnected)
            {
                token.ThrowIfCancellationRequested();
                connect.Cancel();
                var details = await WaitWorkerErrorAsync(process, stdout, stderr, token).ConfigureAwait(false);
                FailureLog.Write("mas.community.worker-connect-exited",
                    new InvalidDataException(details), level: FailureLog.Level.Warning, coalesce: true);
                throw new InvalidDataException("读取插件声明失败：" + details);
            }
            try
            {
                await connectTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                FailureLog.Write("mas.community.worker-connect-timeout", error,
                    level: FailureLog.Level.Warning, coalesce: true);
                throw new InvalidDataException("读取插件声明失败：MAS Worker 未在时限内连接到宿主。", error);
            }
            try
            {
                verify_connected_process(pipe);
            }
            catch (InvalidDataException error)
            {
                if (!ProcessHasExited(process)) throw;
                FailureLog.Write("mas.community.worker-identity-eof", error, level: FailureLog.Level.Warning);
                var details = await WaitWorkerErrorAsync(process, stdout, stderr, token).ConfigureAwait(false);
                throw new InvalidDataException("读取插件声明失败：" + details, error);
            }
            var tokenText = Guid.NewGuid().ToString("N");
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
            handshake.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                await WriteHostFrameAsync(pipe, new JsonObject
                {
                    ["type"] = "hello",
                    ["version"] = 1,
                    ["token"] = tokenText,
                }, handshake.Token).ConfigureAwait(false);
                var ready = await ReadHostFrameAsync(pipe, handshake.Token).ConfigureAwait(false);
                if ((string?)ready["type"] != "ready" || (string?)ready["token"] != tokenText)
                    throw new InvalidDataException("MAS Worker 握手不匹配。");
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                FailureLog.Write("mas.community.worker-handshake-timeout", error,
                    level: FailureLog.Level.Warning, coalesce: true);
                throw new InvalidDataException("读取插件声明失败：MAS Worker 未在时限内完成握手。", error);
            }
            var request = new JsonObject
            {
                ["type"] = "run",
                ["yomori_schema_probe"] = true,
                ["module"] = record.Module,
                ["plugin_package"] = record.Package,
                ["plugin_hash"] = record.WheelHash,
                ["session_kind"] = "local_user",
                ["service_plugins"] = new JsonArray(),
                ["global_statistics"] = false,
                ["setting"] = new JsonObject(),
                ["proxy"] = null,
                ["plans"] = new JsonObject(),
                ["game"] = null,
                ["config"] = new JsonObject(),
                ["yomori_script_root"] = string.Empty,
                ["tree"] = new JsonObject
                {
                    ["task"] = Guid.NewGuid().ToString(),
                    ["task_info"] = new JsonObject { ["name"] = "声明读取", ["mode"] = "AutoProxy" },
                    ["script"] = Guid.NewGuid().ToString(),
                    ["queued"] = false,
                    ["info"] = new JsonObject
                    {
                        ["script_id"] = Guid.NewGuid().ToString(),
                        ["name"] = "声明读取",
                        ["execution_session"] = new JsonObject
                        {
                            ["kind"] = "local_user",
                            ["channel_id"] = "local",
                        },
                    },
                    ["users"] = new JsonObject
                    {
                        ["community-probe"] = new JsonObject
                        {
                            ["user_id"] = "community-probe",
                            ["name"] = "账号 1",
                        },
                    },
                },
            };
            await WriteHostFrameAsync(pipe, request, token).ConfigureAwait(false);
            using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            readTimeout.CancelAfter(TimeSpan.FromSeconds(120));
            while (true)
            {
                JsonObject frame;
                try
                {
                    frame = await ReadHostFrameAsync(pipe, readTimeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException error) when (!token.IsCancellationRequested)
                {
                    FailureLog.Write("mas.community.worker-schema-timeout", error,
                        level: FailureLog.Level.Warning, coalesce: true);
                    throw new InvalidDataException("读取插件声明失败：MAS Worker 未在时限内返回配置声明。", error);
                }
                var type = (string?)frame["type"] ?? string.Empty;
                if (type == "host_schema")
                {
                    return ParseWorkerHostSchema(frame);
                }
                if (type == "terminal")
                {
                    var message = (string?)frame["message"] ?? "未知错误";
                    throw new InvalidDataException("读取插件声明失败：" + message);
                }
            }
        }
        catch (Exception error) when (error is EndOfStreamException || error is IOException)
        {
            token.ThrowIfCancellationRequested();
            FailureLog.Write("mas.community.worker-eof", error, level: FailureLog.Level.Warning);
            var details = await WaitWorkerErrorAsync(process, stdout, stderr, token).ConfigureAwait(false);
            throw new InvalidDataException("读取插件声明失败：" + details, error);
        }
        finally
        {
            try { pipe.Dispose(); }
            catch (Exception error)
            {
                FailureLog.Write("mas.community.pipe-dispose", error, level: FailureLog.Level.Info);
            }
            try
            {
                if (!process.HasExited)
                {
                    if (!process.WaitForExit(3000)) process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or
                                           NotSupportedException)
            {
                FailureLog.Write("mas.community.describe-kill", error, level: FailureLog.Level.Info);
            }
        }

        void verify_connected_process(NamedPipeServerStream server)
        {
            try
            {
                if (GetNamedPipeClientProcessId(server.SafePipeHandle, out var pid))
                {
                    using var child = Process.GetProcessById(checked((int)pid));
                    if (!string.Equals(Path.GetFullPath(child.MainModule?.FileName ?? string.Empty),
                            Path.GetFullPath(python), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("MAS Worker 解释器路径与受信运行时不符。");
                }
            }
            catch (Exception error) when (error is ArgumentException or System.ComponentModel.Win32Exception or
                                           InvalidOperationException or UnauthorizedAccessException)
            {
                FailureLog.Write("mas.community.worker-identity", error, level: FailureLog.Level.Warning);
                throw new InvalidDataException("无法核对本机 MAS Worker 身份。", error);
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pId);

    private static PipeSecurity CurrentUserPipeSecurity()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        using var identity = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new PipeAccessRule(identity.User!,
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance | PipeAccessRights.Synchronize,
            AccessControlType.Allow));
        return security;
    }

    private static async Task WriteHostFrameAsync(Stream stream, JsonObject frame, CancellationToken token)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(frame);
        if (body.Length <= 0 || body.Length > 32 * 1024 * 1024)
            throw new InvalidDataException("MAS 宿主帧大小无效。");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, body.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(body, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    private static async Task<JsonObject> ReadHostFrameAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadInt32BigEndian(header);
        if (size is <= 0 or > 32 * 1024 * 1024)
            throw new InvalidDataException("MAS Worker 帧长度无效。");
        var body = new byte[size];
        await stream.ReadExactlyAsync(body, token).ConfigureAwait(false);
        try
        {
            return JsonNode.Parse(body) as JsonObject ?? throw new InvalidDataException("MAS Worker 帧不是对象。");
        }
        catch (JsonException error)
        {
            FailureLog.Write("mas.community.worker-json", error, level: FailureLog.Level.Warning);
            throw new InvalidDataException("MAS Worker 帧不是有效 JSON。", error);
        }
    }

    private static async Task<string> WaitWorkerErrorAsync(Process process, Task<string> stdout, Task<string> stderr,
        CancellationToken token)
    {
        try
        {
            await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.community.worker-wait", error, level: FailureLog.Level.Info, coalesce: true);
        }
        try
        {
            var text = await stderr.WaitAsync(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) text = await stdout.WaitAsync(TimeSpan.FromSeconds(1), token)
                .ConfigureAwait(false);
            var last = text.Replace("\r", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault() ?? string.Empty;
            if (last.Length > 300) last = last[..300];
            return last.Length > 0 ? last : WorkerExitFallback(process);
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.community.worker-error-text", error, level: FailureLog.Level.Info);
            return WorkerExitFallback(process);
        }
    }

    private static string WorkerExitFallback(Process process)
    {
        try
        {
            return process.HasExited
                ? $"Worker 提前退出（退出码 {process.ExitCode}）"
                : "Worker 未返回配置声明";
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.community.worker-exit-state", error, level: FailureLog.Level.Info, coalesce: true);
            return "Worker 未返回配置声明";
        }
    }

    private static bool ProcessHasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.community.worker-exit-probe", error, level: FailureLog.Level.Info, coalesce: true);
            return false;
        }
    }

    private static (string ScriptType, JsonObject Editor) ParseWorkerHostSchema(JsonObject frame)
    {
        if (frame["schema"] is not JsonObject schema)
            throw new InvalidDataException("MAS Worker 未返回配置声明。");
        var scriptType = Text(schema, "script_type");
        if (scriptType.Length is 0 or > 80)
            throw new InvalidDataException("MAS Worker 返回的插件声明缺少脚本类型。");
        var projection = schema["projection"] as JsonObject;
        var scriptProjection = projection?["script"] as JsonObject ?? new JsonObject();
        var userProjection = projection?["user"] as JsonObject ?? new JsonObject();
        var planProjection = projection?["plan"] as JsonObject ?? new JsonObject();
        var secret = schema["secret_fields"] as JsonObject;
        var secretScript = ReadSecretSet(secret?["script"]);
        var secretUser = ReadSecretSet(secret?["user"]);
        var secretPlan = ReadSecretSet(secret?["plan"]);
        var identity = new List<(string Group, string Field)>();
        if (schema["identity_fields"] is JsonArray identityArray)
        {
            foreach (var item in identityArray.OfType<JsonObject>())
            {
                var group = Text(item, "group");
                var field = Text(item, "field");
                if (group.Length > 0 && field.Length > 0) identity.Add((group, field));
            }
        }
        (string Group, string Field)? root = null;
        if (schema["script_root"] is JsonObject rootNode)
        {
            var group = Text(rootNode, "group");
            var field = Text(rootNode, "field");
            if (group.Length > 0 && field.Length > 0) root = (group, field);
        }

        string? scriptNameGroup = null, scriptNameField = null;
        foreach (var (group, groupFields) in EnumerateProjection(scriptProjection))
        {
            foreach (var field in groupFields)
            {
                if (field.Equals("Name", StringComparison.OrdinalIgnoreCase) ||
                    field.Equals("name", StringComparison.OrdinalIgnoreCase))
                {
                    scriptNameGroup = group;
                    scriptNameField = field;
                    break;
                }
            }
            if (scriptNameField is not null) break;
        }

        string accountGroup = "info";
        var allUserFields = EnumerateProjection(userProjection).ToArray();
        var accountProjection = allUserFields.FirstOrDefault(item => item.Fields.Any(field =>
            field.Equals("name", StringComparison.OrdinalIgnoreCase) ||
            field.Equals("Name", StringComparison.OrdinalIgnoreCase)));
        if (accountProjection.Group is not null) accountGroup = accountProjection.Group;
        else if (identity.Count > 0) accountGroup = identity[0].Group;
        else if (allUserFields.Length > 0) accountGroup = allUserFields[0].Group;
        var accountFields = allUserFields.FirstOrDefault(item => item.Group == accountGroup).Fields ??
                            Array.Empty<string>();
        string FieldInGroupOr(string[] fields, string fallback, params string[] candidates) =>
            fields.FirstOrDefault(field => candidates.Any(candidate =>
                field.Equals(candidate, StringComparison.OrdinalIgnoreCase))) ?? fallback;
        var accountName = FieldInGroupOr(accountFields, "name", "name");
        var identityName = identity.FirstOrDefault(item => item.Field.Equals("name", StringComparison.OrdinalIgnoreCase));
        if (identityName.Group is not null) accountGroup = identityName.Group;
        var accountId = identity.FirstOrDefault(item =>
            item.Field.Equals("id", StringComparison.OrdinalIgnoreCase) ||
            item.Field.Equals("user_id", StringComparison.OrdinalIgnoreCase) ||
            item.Field.Equals("uid", StringComparison.OrdinalIgnoreCase) ||
            item.Field.Equals("account_id", StringComparison.OrdinalIgnoreCase)).Field ?? string.Empty;
        if (accountId.Length == 0)
        {
            var idField = accountFields.FirstOrDefault(field =>
                field.Equals("id", StringComparison.OrdinalIgnoreCase) ||
                field.Equals("user_id", StringComparison.OrdinalIgnoreCase) ||
                field.Equals("uid", StringComparison.OrdinalIgnoreCase) ||
                field.Equals("account_id", StringComparison.OrdinalIgnoreCase));
            accountId = idField ?? string.Empty;
        }
        var accountEnabled = accountFields.FirstOrDefault(field =>
            field.Equals("enabled", StringComparison.OrdinalIgnoreCase) ||
            field.Equals("enable", StringComparison.OrdinalIgnoreCase) ||
            field.Equals("is_enabled", StringComparison.OrdinalIgnoreCase)) ?? "enabled";
        var accountPassword = secretUser.FirstOrDefault(pair => pair.Group == accountGroup &&
            pair.Field.Contains("password", StringComparison.OrdinalIgnoreCase)).Field ??
            accountFields.FirstOrDefault(field => field.Contains("password", StringComparison.OrdinalIgnoreCase)) ??
            string.Empty;

        var editor = new JsonObject
        {
            ["account_group"] = accountGroup,
            ["account_name_field"] = accountName,
            ["account_enabled_field"] = accountEnabled,
        };
        if (root is { } scriptRoot)
        {
            var (rootGroup, rootField) = scriptRoot;
            editor["script_root_group"] = rootGroup;
            editor["script_root_field"] = rootField;
            editor["script_root_kind"] = scriptType == "OkNte" ? "file" : "dir";
        }
        if (scriptNameGroup is not null && scriptNameField is not null)
        {
            editor["script_name_group"] = scriptNameGroup;
            editor["script_name_field"] = scriptNameField;
        }
        if (accountId.Length > 0) editor["account_id_field"] = accountId;
        if (accountPassword.Length > 0) editor["account_password_field"] = accountPassword;
        if (planProjection.Count > 0)
        {
            string? planNameGroup = null;
            string? planNameField = null;
            foreach (var (group, values) in EnumerateProjection(planProjection))
            {
                var nameField = values.FirstOrDefault(field =>
                    field.Equals("name", StringComparison.OrdinalIgnoreCase));
                if (nameField is null) continue;
                planNameGroup = group;
                planNameField = nameField;
                break;
            }
            var accountPlan = allUserFields
                .SelectMany(item => item.Fields.Where(field => field.Contains("plan", StringComparison.OrdinalIgnoreCase))
                    .Select(field => (Group: item.Group, Field: field)))
                .FirstOrDefault();
            if (planNameGroup is not null && planNameField is not null && accountPlan.Field is not null)
            {
                editor["account_plan_field"] = accountPlan.Field;
                editor["account_plan_fixed"] = "-";
                editor["plan_name_group"] = planNameGroup;
                editor["plan_name_field"] = planNameField;
            }
        }
        var planJson = allUserFields
            .Where(item => item.Group != accountGroup)
            .SelectMany(item => item.Fields.Where(field => field.Equals("Plan", StringComparison.OrdinalIgnoreCase))
                .Select(field => (Group: item.Group, Field: field)))
            .FirstOrDefault();
        if (planJson.Group is not null && planJson.Field is not null)
        {
            editor["account_plan_json_group"] = planJson.Group;
            editor["account_plan_json_field"] = planJson.Field;
        }

        var fields = new List<JsonObject>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddFields(string section, JsonObject source, HashSet<(string, string)> secrets)
        {
            foreach (var (group, values) in EnumerateProjection(source))
            {
                foreach (var field in values)
                {
                    if (fields.Count >= MasEditorSchema.MaxFields) return;
                    var key = $"{section}.{group}.{field}";
                    if (!seen.Add(key)) continue;
                    var kind = ReadWireKind(schema, section, group, field);
                    if (kind == "secret" || secrets.Contains((group, field))) kind = "secret";
                    fields.Add(new JsonObject
                    {
                        ["section"] = section,
                        ["group"] = group,
                        ["field"] = field,
                        ["kind"] = kind,
                        ["label"] = field,
                        ["description"] = string.Empty,
                        ["required"] = false,
                        ["secret"] = kind == "secret",
                        ["options"] = new JsonArray(),
                    });
                }
            }
        }
        AddFields("script", scriptProjection, secretScript);
        AddFields("account", userProjection, secretUser);
        AddFields("plan", planProjection, secretPlan);
        editor["fields"] = new JsonArray(fields.Select(item => (JsonNode)item).ToArray());
        var parsed = MasEditorSchema.Parse(editor);
        if (parsed is null) throw new InvalidDataException("MAS Worker 返回的插件配置声明无法用于编辑。");
        return (scriptType, editor);
    }

    private static IEnumerable<(string Group, string[] Fields)> EnumerateProjection(JsonObject source)
    {
        foreach (var (group, value) in source)
        {
            var fields = ReadStringArray(value);
            if (fields.Length > 0) yield return (group, fields);
        }
    }

    private static string[] ReadStringArray(JsonNode? value)
    {
        if (value is JsonArray array)
        {
            return array.OfType<JsonValue>().Select(item => item.TryGetValue<string>(out var text) ? text.Trim() : string.Empty)
                .Where(item => item.Length > 0).ToArray();
        }
        if (value is JsonValue scalar && scalar.TryGetValue<string>(out var single) && !string.IsNullOrWhiteSpace(single))
            return new[] { single.Trim() };
        return Array.Empty<string>();
    }

    private static HashSet<(string Group, string Field)> ReadSecretSet(JsonNode? node)
    {
        var result = new HashSet<(string, string)>();
        if (node is not JsonArray array) return result;
        foreach (var item in array.OfType<JsonObject>())
        {
            var group = Text(item, "group");
            var field = Text(item, "field");
            if (group.Length > 0 && field.Length > 0) result.Add((group, field));
        }
        return result;
    }

    private static string ReadWireKind(JsonObject schema, string section, string group, string field)
    {
        if (schema["writeback"] is not JsonObject writeback ||
            writeback[section] is not JsonObject groups ||
            groups[group] is not JsonObject fields ||
            fields[field] is not JsonObject spec) return "string";
        var wire = Text(spec, "wire");
        return wire switch
        {
            "bool" => "bool",
            "int" => "int",
            "number" => "number",
            "array" or "object" => "json",
            _ => "string",
        };
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.community.cleanup-file", error, level: FailureLog.Level.Info);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.community.cleanup-directory", error, level: FailureLog.Level.Info);
        }
    }
}
