using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Services;

const string RuntimeHash = "bfa2477f28053ff57271b345f7e989c84f6fb93b2d1072c11ee7ff4ee1132f01";
const long RuntimeBytes = 211;
const string RuntimeZipBase64 =
    "UEsDBBQAAAAAAN1OlF0AAAAAAAAAAAAAAAAKAAAAcHl0aG9uLmV4ZVBLAwQUAAAAAADdTpRdIKa+ygMAAAADAAAABwAAAExJQ0VOU0VNSVRQSwECFAAUAAAAAADdTpRdAAAAAAAAAAAAAAAACgAAAAAAAAAAAAAAAAAAAAAAcHl0aG9uLmV4ZVBLAQIUABQAAAAAAN1OlF0gpr7KAwAAAAMAAAAHAAAAAAAAAAAAAAAAACgAAABMSUNFTlNFUEsFBgAAAAACAAIAbQAAAFAAAAAAAA==";
const string Sdk = "5.10.0b2";
const string RuntimeSource =
    "https://github.com/AUTO-MAS-Project/AUTO-MAS/tree/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
const string PluginSource =
    "https://github.com/AUTO-MAS-Project/AUTO-MAS-Sample-Adapter/tree/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
const string PluginRepository = "https://github.com/AUTO-MAS-Project/AUTO-MAS-Sample-Adapter";
const string MainPackage = "auto-mas-sample-adapter";
const string DependencyPackage = "auto-mas-sample-dependency";
const string ElevatedPackage = "auto-mas-sample-elevated";
const string MainOnlyPackage = "auto-mas-sample-main-only";

var assertions = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    assertions++;
    Console.WriteLine($"PASS {name}");
}

var releaseChoices = MasReleaseVersion.Latest(new[]
{
    "0.1.1", "0.1.9", "0.1.10", "1.0.0b1", "1.0.0b10", "1.0.0rc1", "999.0.dev1", "not-a-release",
});
Check(releaseChoices == ("0.1.10", "1.0.0rc1"), "stable and preview use distinct PEP 440 ordering without a runtime");
Check(MasReleaseVersion.Latest(new[] { "2!1.0", "1!7.1", "2!1.0.post1", "2!1.0.post0" }).Stable ==
    "2!1.0.post1", "epoch, release padding and post revisions are ordered");
Check(MasReleaseVersion.Latest(new[] { "1.0.1-alpha9", "1.0.1beta", "1.0.1c2", "1.0.1rc1" }).Preview ==
    "1.0.1c2", "normalized alpha beta and candidate alternatives compare by phase");
Check(MasReleaseVersion.Latest(new[] { "1.0.0b1", "1.0.0.dev2" }).Stable is null,
    "a preview is never substituted for a missing stable version");
Check(MasReleaseVersion.Channel("1.0.0b1.dev2") == "dev" && MasReleaseVersion.Channel("bogus") == "unknown",
    "dev builds and malformed versions are not opted into the preview channel");

var listing = new MasListing("auto-mas-maaend-adapter", "MaaEnd", "0.1.1", "", "", "", "", "", "", "脚本", "")
    { FromUpstream = true, UpstreamPluginId = "maaend_adapter" };
const string PreviewMetadata = """
{"info":{"name":"Auto_Mas.MaaEnd-Adapter","version":"1.0.0b1","keywords":"auto-mas-plugin, auto-mas-id:maaend_adapter",
"requires_dist":["auto-mas-core==5.10.0b2.dev6","auto-mas-maafw-interface==0.5.0"]},
"urls":[{"yanked":false,"packagetype":"bdist_wheel","url":"https://must-not-be-read.invalid/plugin.whl"}]}
""";
MasListing? MatchPreview(string json)
{
    using var doc = JsonDocument.Parse(json);
    return MasCatalog.MatchRelease(doc.RootElement, listing, listing.Package, "1.0.0b1");
}
Check(MatchPreview(PreviewMetadata) is { Version: "1.0.0b1" } preview &&
    preview.UpstreamRequirements.Contains("auto-mas-maafw-interface==0.5.0"),
    "candidate metadata is version-specific and package identity is normalized");
Check(MatchPreview(PreviewMetadata.Replace("id:maaend_adapter", "id:replacement")) is null,
    "a different plugin identity cannot replace a card");
Check(MatchPreview(PreviewMetadata.Replace("1.0.0b1", "1.0.0b2")) is null,
    "metadata of another release cannot represent the requested version");
Check(MatchPreview(PreviewMetadata.Replace("\"yanked\":false", "\"yanked\":true")) is null,
    "a withdrawn wheel cannot represent a channel candidate");

async Task ThrowsAsync<T>(Func<Task> action, string name) where T : Exception
{
    try
    {
        await action();
    }
    catch (T)
    {
        assertions++;
        Console.WriteLine($"PASS {name}");
        return;
    }
    throw new InvalidOperationException(name);
}

void ThrowsContains<T>(Action action, string expected, string name) where T : Exception
{
    try
    {
        action();
    }
    catch (T error) when (error.Message.Contains(expected, StringComparison.Ordinal))
    {
        assertions++;
        Console.WriteLine($"PASS {name}");
        return;
    }
    catch (Exception error)
    {
        throw new InvalidOperationException($"{name}: {error.GetType().Name}: {error.Message}");
    }
    throw new InvalidOperationException(name);
}

async Task ThrowsContainsAsync<T>(Func<Task> action, string expected, string name) where T : Exception
{
    try
    {
        await action();
    }
    catch (T error) when (error.Message.Contains(expected, StringComparison.Ordinal))
    {
        assertions++;
        Console.WriteLine($"PASS {name}");
        return;
    }
    catch (Exception error)
    {
        throw new InvalidOperationException($"{name}: {error.GetType().Name}: {error.Message}");
    }
    throw new InvalidOperationException(name);
}

static string Sha256(byte[] bytes) =>
    Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

static string WriteTreeFixture(string directory, params (string Relative, string Content)[] files)
{
    Directory.CreateDirectory(directory);
    foreach (var (relative, content) in files)
    {
        var path = Path.Combine(directory, Path.Combine(relative.Split('/')));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
    var rows = files
        .Select(item => (
            PathBytes: new UTF8Encoding(false, true).GetBytes(item.Relative),
            Digest: Sha256(new UTF8Encoding(false, true).GetBytes(item.Content))))
        .OrderBy(item => item.PathBytes,
            Comparer<byte[]>.Create((left, right) => left.AsSpan().SequenceCompareTo(right)))
        .ToArray();
    using var manifest = new MemoryStream();
    foreach (var row in rows)
    {
        manifest.Write(Encoding.ASCII.GetBytes(row.Digest));
        manifest.WriteByte((byte)' ');
        manifest.WriteByte((byte)' ');
        manifest.Write(row.PathBytes);
        manifest.WriteByte((byte)'\n');
    }
    return Sha256(manifest.ToArray());
}

static byte[] CacheEnvelope(byte[] manifest) =>
    JsonSerializer.SerializeToUtf8Bytes(new JsonObject
    {
        ["schema"] = 1,
        ["tag"] = "mas-catalog-v1",
        ["sha256"] = Sha256(manifest),
        ["bytes"] = manifest.Length,
        ["manifest"] = Convert.ToBase64String(manifest),
    });

static byte[] Zip(params (string Name, string Content)[] entries)
{
    using var stream = new MemoryStream();
    using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
    {
        foreach (var (name, content) in entries)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
    }
    return stream.ToArray();
}

static JsonObject Runtime(string hash = RuntimeHash, long bytes = RuntimeBytes, string sdk = Sdk) => new()
{
    ["sha256"] = hash,
    ["bytes"] = bytes,
    ["entry"] = "python.exe",
    ["sdk"] = sdk,
    ["display_name"] = "私有 Python 和 MAS SDK",
    ["license"] = "PSF-2.0 AND AGPL-3.0-or-later",
    ["source"] = RuntimeSource,
    ["permissions"] = new JsonArray("仅用于测试"),
};

static JsonObject Plugin(string package, string module, string? scriptType, string version,
    string hash, long bytes, bool supportsExecution = false, bool supportsMainExecution = false,
    bool requiresElevation = false, JsonArray? servicePlugins = null)
{
    var modes = new JsonArray();
    if (scriptType is not null)
    {
        modes.Add("AutoProxy");
        modes.Add("ScriptConfig");
        modes.Add("ScriptView");
    }
    var node = new JsonObject
    {
        ["sha256"] = hash,
        ["bytes"] = bytes,
        ["plugin_id"] = module,
        ["display_name"] = package,
        ["version"] = version,
        ["module"] = module,
        ["entry"] = $"src/{module}/__init__.py",
        ["supported_modes"] = modes,
        ["supports_execution"] = supportsExecution,
        ["supports_main_execution"] = supportsMainExecution,
        ["requires_elevation"] = requiresElevation,
        ["dependencies"] = new JsonArray($"auto-mas-core=={Sdk}"),
        ["license"] = "MIT",
        ["source"] = PluginSource,
        ["repository"] = PluginRepository,
        ["permissions"] = new JsonArray("仅用于测试"),
    };
    if (scriptType is not null)
    {
        node["script_type"] = scriptType;
        node["editor"] = new JsonObject
        {
            ["account_group"] = "info",
            ["account_name_field"] = "name",
            ["account_enabled_field"] = "enabled",
            ["account_id_field"] = "id",
        };
    }
    if (servicePlugins is not null) node["service_plugins"] = servicePlugins.DeepClone();
    return node;
}

static JsonObject Manifest(string tag, string sdk, JsonObject runtime, JsonObject? services,
    params (string Name, JsonObject Plugin)[] plugins)
{
    var table = new JsonObject();
    foreach (var (name, plugin) in plugins) table[name] = plugin;
    var root = new JsonObject
    {
        ["schema"] = 2,
        ["tag"] = tag,
        ["sdk"] = sdk,
        ["runtime"] = runtime,
        ["plugins"] = table,
    };
    if (services is not null) root["services"] = services;
    return root;
}

static JsonObject EmbeddedManifest()
{
    using var stream = typeof(MasComponents).Assembly.GetManifestResourceStream("Yomori.MasComponents") ??
        throw new InvalidOperationException("embedded MAS manifest resource missing");
    return JsonNode.Parse(stream) as JsonObject ??
        throw new InvalidOperationException("embedded MAS manifest is not an object");
}

static async Task<int> RefreshAsync(JsonObject manifest, bool redirect = false, string? redirectLocation = null)
{
    var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
    UpdateService.NetworkClientFactory = (_, _) => new HttpClient(new ScriptedHandler(request =>
    {
        if (redirect && request.RequestUri!.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri(redirectLocation ??
                "https://release-assets.githubusercontent.com/github-production-release-asset/1?token=test");
            return response;
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    }));
    return await MasComponents.RefreshCatalogAsync(new UpdateNetworkSettings("none", string.Empty), CancellationToken.None);
}

static void ConfigureDownloads(Dictionary<string, byte[]> assets, List<string>? urls = null)
{
    UpdateService.DownloadHandler = (url, targetPath, _, token) =>
    {
        token.ThrowIfCancellationRequested();
        urls?.Add(url);
        var fileName = Path.GetFileName(new Uri(url).AbsolutePath);
        if (fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) fileName = fileName[..^4];
        if (!assets.TryGetValue(fileName, out var bytes))
            return Task.FromResult((false, "missing synthetic asset"));
        File.WriteAllBytes(targetPath, bytes);
        return Task.FromResult((true, string.Empty));
    };
}

var root = Path.Combine(Path.GetTempPath(), "yomori-mas-components-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var defaultBundledAssetRoot = MasComponents.BundledAssetRoot;
MasComponents.ComponentRoot = root;
MasComponents.ResetCatalogForTests();
try
{
    var embedded = MasComponents.FindTarget(MainPackage) ??
        throw new InvalidOperationException("embedded fixture missing");
    Check(embedded.Version == "1.0.0" && !embedded.SupportsMainExecution,
        "embedded manifest is offline fallback and missing supports_main_execution defaults false");
    var embeddedDependency = MasComponents.FindTarget(DependencyPackage) ??
        throw new InvalidOperationException("embedded dependency fixture missing");
    Check(embedded.ServicePlugins.Count == 1 &&
          embedded.ServicePlugins[0].Package == DependencyPackage &&
          embedded.ServicePlugins[0].Hash == embeddedDependency.Plugin.Hash,
        "embedded manifest resolves declared service dependency");
    Check(MasComponents.TrustedAssetUrl(MainPackage, runtime: true).Contains("/build-test/mas-runtime.zip",
        StringComparison.Ordinal), "embedded runtime uses embedded release tag");
    Check(MasComponents.All().Count == 2, "embedded manifest remains available without refresh");

    var mainZip = Zip(
        ("LICENSE", "MIT"),
        ("src/sample_adapter/__init__.py", "# sample"));
    var dependencyZip = Zip(
        ("LICENSE", "MIT"),
        ("src/sample_dependency/__init__.py", "# service"));
    var dependencyZip2 = Zip(
        ("LICENSE", "MIT"),
        ("src/sample_dependency/__init__.py", "# service v2"));
    var mainHash = Sha256(mainZip);
    var dependencyHash = Sha256(dependencyZip);
    var dependencyHash2 = Sha256(dependencyZip2);
    const string elevatedHash = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";

    var servicePlugins = new JsonArray(
        new JsonObject
        {
            ["name"] = "sample_dependency",
            ["module"] = "sample_dependency.plugin:Plugin",
            ["phase"] = "before",
            ["config"] = new JsonObject { ["limit"] = 3 },
        });
    var services = new JsonObject
    {
        ["sample_dependency"] = new JsonObject
        {
            ["plugin_package"] = DependencyPackage,
            ["plugin_hash"] = dependencyHash,
        },
    };
    var remote = Manifest("mas-catalog-v1", Sdk, Runtime(), services,
        (MainPackage, Plugin(MainPackage, "sample_adapter", "Sample", "2.0.0", mainHash, mainZip.Length,
            supportsExecution: true, supportsMainExecution: true, servicePlugins: servicePlugins)),
        (DependencyPackage, Plugin(DependencyPackage, "sample_dependency", null, "1.0.0",
            dependencyHash, dependencyZip.Length, supportsMainExecution: true)),
        (ElevatedPackage, Plugin(ElevatedPackage, "sample_elevated", "Elevated", "1.0.0",
            elevatedHash, 1024, supportsMainExecution: true, requiresElevation: true)),
        (MainOnlyPackage, Plugin(MainOnlyPackage, "sample_main_only", "Sample", "1.0.0",
            "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc", 1024,
            supportsMainExecution: true)));

    var mergedCount = await RefreshAsync(remote, redirect: true);
    Check(mergedCount == 4, "refresh returns merged trusted catalog count");
    Check(File.Exists(MasComponents.CatalogCachePath), "validated catalog is persisted");
    Check(Directory.EnumerateFiles(Path.GetDirectoryName(MasComponents.CatalogCachePath)!)
            .All(path => Path.GetFileName(path) == Path.GetFileName(MasComponents.CatalogCachePath)),
        "catalog cache writes atomically without leftover temporary files");
    var target = MasComponents.FindTarget(MainPackage) ??
        throw new InvalidOperationException("refreshed target missing");
    Check(target.Version == "2.0.0" && target.Tag == "mas-catalog-v1", "remote manifest updates merged target");
    Check(target.SupportsMainExecution, "supports_main_execution is read for trusted non-elevated plugin");
    var dependencyTarget = MasComponents.FindTarget(DependencyPackage) ??
        throw new InvalidOperationException("dependency target missing");
    Check(dependencyTarget.SupportsMainExecution && !dependencyTarget.SupportsExecution,
        "main-execution capability is not reused as independent-session capability");
    var elevatedTarget = MasComponents.FindTarget(ElevatedPackage) ??
        throw new InvalidOperationException("elevated target missing");
    Check(elevatedTarget.RequiresElevation && !elevatedTarget.SupportsMainExecution &&
          !elevatedTarget.SupportsExecution, "elevation blocks main and independent execution capabilities");
    var targetService = target.ServicePlugins.SingleOrDefault();
    Check(target.ServicePlugins.Count == 1 && targetService is not null &&
          targetService.Package == DependencyPackage && targetService.Hash == dependencyHash,
        "remote manifest resolves declared service dependency");
    Check(!dependencyTarget.SupportsExecution && dependencyTarget.SupportsMainExecution,
        "service package is not marked independently executable");
    Check(MasComponents.All().Count == 4, "All reads merged catalog");
    Check(MasComponents.TrustedAssetUrl(MainPackage, runtime: true).Contains("/build-test/mas-runtime.zip",
        StringComparison.Ordinal), "runtime URL uses embedded release tag after remote refresh");
    Check(MasComponents.TrustedAssetUrl(MainPackage, runtime: false).Contains("/mas-catalog-v1/",
        StringComparison.Ordinal), "asset URL uses merged trusted release tag");
    Check(MasComponents.TrustedAssetUrl(DependencyPackage, runtime: false).Contains(
        "/mas-catalog-v1/auto-mas-sample-dependency.zip", StringComparison.Ordinal),
        "declared trusted service package can be resolved as non-runtime asset");
    ThrowsContains<InvalidDataException>(() => MasComponents.TrustedAssetUrl(DependencyPackage, runtime: true),
        "跨机执行", "service package is not allowed as a runtime resolver root");
    ThrowsContains<InvalidDataException>(() => MasComponents.TrustedAssetUrl(ElevatedPackage, runtime: false),
        "跨机执行", "undeclared elevated package cannot be resolved for remote download");
    ThrowsContains<InvalidDataException>(() => MasComponents.TrustedAssetUrl(MainOnlyPackage, runtime: false),
        "跨机执行", "main-session-only package is not exposed as a deployable dependency asset");
    var mainOnlyListing = new MasListing(
        MainOnlyPackage, MainOnlyPackage, "1.0.0", "主会话专用测试插件", "未声明", "MIT",
        "AUTO-MAS Team", string.Empty, string.Empty, "脚本", string.Empty);
    Check(mainOnlyListing.Details.Contains("可加入本机队列", StringComparison.Ordinal) &&
          !mainOnlyListing.Details.Contains("不能加入执行队列", StringComparison.Ordinal),
        "main-session-only plugin is presented as eligible for the local queue");

    var upstreamOnly = MasCatalog.Parse(Encoding.UTF8.GetBytes("""
        {"plugins":[{"package_name":"auto-mas-maaend-adapter","plugin_name":"maaend_adapter",
          "version":"1.0.0b1","requires_dist":["auto-mas-core==5.10.0b2.dev6","auto-mas-maafw-interface==0.5.0"]}]}
        """)).Single();
    Check(upstreamOnly.FromUpstream && upstreamOnly.UpstreamPluginId == "maaend_adapter" &&
          upstreamOnly.UpstreamRequirements.SequenceEqual(new[]
              { "auto-mas-core==5.10.0b2.dev6", "auto-mas-maafw-interface==0.5.0" }),
        "market keeps upstream identity and complete separate dependency requirements");
    Check(upstreamOnly.Details.Contains("已收录于 AUTO-MAS 市场", StringComparison.Ordinal) &&
          upstreamOnly.Details.Contains("尚未提供此插件的受信安装包", StringComparison.Ordinal) &&
          MasComponents.FindTarget(upstreamOnly.Package) is null,
        "upstream discovery remains visible without turning market metadata into an install target");

    var downloadUrls = new List<string>();
    var downloads = new Dictionary<string, byte[]>
    {
        ["mas-runtime"] = Convert.FromBase64String(RuntimeZipBase64),
        [MainPackage] = mainZip,
        [DependencyPackage] = dependencyZip,
    };
    ConfigureDownloads(downloads, downloadUrls);
    await MasComponents.InstallAsync(target, new UpdateNetworkSettings("none", string.Empty),
        new NoProgress(), CancellationToken.None);
    Check(target.Ready && dependencyTarget.Ready &&
          target.MissingBytes == 0 &&
          MasComponents.Find(MainPackage)?.Version == "2.0.0" &&
          MasComponents.Find(DependencyPackage)?.Version == "1.0.0" &&
          File.Exists(Path.Combine(root, "mas-runtime", RuntimeHash, "python.exe")),
        "install uses merged catalog, installs service dependencies and reports full readiness");
    Check(downloadUrls.Count == 3 &&
          downloadUrls[0].EndsWith("/build-test/mas-runtime.zip", StringComparison.Ordinal) &&
          downloadUrls[1].EndsWith("/mas-catalog-v1/auto-mas-sample-dependency.zip", StringComparison.Ordinal) &&
          downloadUrls[2].EndsWith("/mas-catalog-v1/auto-mas-sample-adapter.zip", StringComparison.Ordinal),
        "install downloads embedded runtime tag, then dependencies before the main package");
    var metadata = JsonNode.Parse(File.ReadAllText(Path.Combine(target.Plugin.DirectoryPath, ".component.json")))!.AsObject();
    Check(metadata["supports_main_execution"]!.GetValue<bool>() &&
          metadata["service_plugins"] is JsonArray { Count: 1 },
        "installed metadata records main and service plugin declarations");
    Check(MasComponents.ServicePluginsFor(MainPackage).Count == 1,
        "auto-installed service dependency satisfies execution prerequisites");

    var cachedCatalog = File.ReadAllBytes(MasComponents.CatalogCachePath);
    MasComponents.ResetCatalogForTests();
    Check(MasComponents.FindTarget(MainPackage)?.Version == "2.0.0" &&
          MasComponents.Find(MainPackage) is { Version: "2.0.0", Ready: true } &&
          MasComponents.Find(DependencyPackage) is { Version: "1.0.0", Ready: true } &&
          MasComponents.All().Count == 4 &&
          MasComponents.ServicePluginsFor(MainPackage).Count == 1,
        "offline restart restores validated catalog and installed plugin");
    var scan = MasComponents.RefreshDisplayStatusesAsync();
    Check(ReferenceEquals(scan, MasComponents.RefreshDisplayStatusesAsync()),
        "concurrent display requests share one background scan");
    await scan;
    Check(MasComponents.GetDisplayStatus(MainPackage) is { Installed.Version: "2.0.0", MissingBytes: 0 } &&
          MasComponents.GetDisplayStatus(DependencyPackage) is { Installed.Version: "1.0.0" },
        "display scan reports verified installed state and does not charge ready packages");
    var runtimeMarker = Path.Combine(root, "mas-runtime", RuntimeHash, ".ready");
    File.WriteAllText(runtimeMarker, new string('0', 64));
    Check(!target.Ready && target.MissingBytes == RuntimeBytes,
        "missing runtime is counted once without charging ready service dependencies");
    Check(MasComponents.GetDisplayStatus(MainPackage)?.Installed is not null &&
          await MasComponents.FindReadyForActionAsync(MainPackage) is null,
        "stale display state cannot satisfy a fresh component check");
    ThrowsContains<InvalidDataException>(() => MasComponents.VerifyExecutionFiles(target),
        "安装标记", "execution is still gated by the current runtime files");
    MasComponents.InvalidateDisplayStatuses();
    Check(MasComponents.GetDisplayStatus(MainPackage) is null,
        "invalidating display hides the previous result before refresh");
    var refresh = MasComponents.RefreshDisplayStatusesAsync();
    Check(!ReferenceEquals(scan, refresh), "an invalidation schedules a fresh background scan");
    await refresh;
    Check(MasComponents.GetDisplayStatus(MainPackage) is { Installed: null, MissingBytes: RuntimeBytes },
        "refreshed display shows that the damaged runtime is unavailable");
    File.WriteAllText(runtimeMarker, RuntimeHash);
    var dependencyMarker = Path.Combine(dependencyTarget.Plugin.DirectoryPath, ".ready");
    File.WriteAllText(dependencyMarker, new string('0', 64));
    Check(!target.Ready && target.MissingBytes == dependencyZip.Length &&
          MasComponents.Find(MainPackage) is { Version: "2.0.0", Ready: false } &&
          MasComponents.Find(MainPackage)?.MissingBytes == dependencyZip.Length,
        "damaged service dependency marker marks the package unready and includes missing bytes");
    ThrowsContains<InvalidDataException>(() => MasComponents.ServicePluginsFor(MainPackage),
        "未安装或文件校验失败", "missing required service dependency is rejected with a clear reason");
    var repairUrls = new List<string>();
    ConfigureDownloads(downloads, repairUrls);
    await MasComponents.InstallAsync(target, new UpdateNetworkSettings("none", string.Empty),
        new NoProgress(), CancellationToken.None);
    Check(target.Ready && repairUrls.Count == 1 &&
          repairUrls[0].EndsWith($"/mas-catalog-v1/{DependencyPackage}.zip", StringComparison.Ordinal),
        "reinstall repairs only the missing service dependency");

    File.WriteAllText(MasComponents.CatalogCachePath, "{broken");
    MasComponents.ResetCatalogForTests();
    Check(MasComponents.FindTarget(MainPackage)?.Version == "1.0.0" &&
          MasComponents.FindTarget(DependencyPackage)?.Version == "0.9.0" &&
          MasComponents.All().Count == 2,
        "corrupt catalog cache falls back to embedded baseline");

    var incompatibleCache = (JsonObject)remote.DeepClone();
    incompatibleCache["sdk"] = "9.9.9";
    ((JsonObject)incompatibleCache["runtime"]!)["sdk"] = "9.9.9";
    File.WriteAllBytes(MasComponents.CatalogCachePath,
        CacheEnvelope(JsonSerializer.SerializeToUtf8Bytes(incompatibleCache)));
    MasComponents.ResetCatalogForTests();
    Check(MasComponents.FindTarget(MainPackage)?.Version == "1.0.0",
        "cached catalog is revalidated against embedded SDK baseline");
    var tamperedCache = JsonNode.Parse(File.ReadAllText(MasComponents.CatalogCachePath))!.AsObject();
    tamperedCache["sha256"] = new string('0', 64);
    File.WriteAllBytes(MasComponents.CatalogCachePath,
        JsonSerializer.SerializeToUtf8Bytes(tamperedCache));
    MasComponents.ResetCatalogForTests();
    Check(MasComponents.FindTarget(MainPackage)?.Version == "1.0.0",
        "catalog cache digest mismatch falls back to embedded baseline");
    File.WriteAllBytes(MasComponents.CatalogCachePath, cachedCatalog);
    MasComponents.ResetCatalogForTests();
    Check(MasComponents.FindTarget(MainPackage)?.Version == "2.0.0",
        "valid catalog cache restores target after restart");

    await MasComponents.InstallAsync(dependencyTarget, new UpdateNetworkSettings("none", string.Empty),
        new NoProgress(), CancellationToken.None);
    var servicesArray = MasComponents.ServicePluginsFor(MainPackage);
    Check(servicesArray.Count == 1, "installed trusted service plugin is returned");
    var serviceEntry = servicesArray[0]!.AsObject();
    Check(serviceEntry.Count == 6 &&
          serviceEntry["name"]!.GetValue<string>() == "sample_dependency" &&
          serviceEntry["module"]!.GetValue<string>() == "sample_dependency.plugin:Plugin" &&
          serviceEntry["phase"]!.GetValue<string>() == "before" &&
          serviceEntry["config"]!["limit"]!.GetValue<int>() == 3 &&
          serviceEntry["plugin_package"]!.GetValue<string>() == DependencyPackage &&
          serviceEntry["plugin_hash"]!.GetValue<string>() == dependencyHash,
        "service plugin metadata has the exact worker fields");
    ConfigureDownloads(downloads);
    var serviceDownload = Path.Combine(root, "service-download.zip");
    await MasComponents.DownloadTrustedAssetAsync(DependencyPackage, runtime: false, serviceDownload,
        new UpdateNetworkSettings("none", string.Empty), CancellationToken.None);
    Check(File.ReadAllBytes(serviceDownload).SequenceEqual(dependencyZip),
        "declared service package downloads through the trusted non-runtime asset API");
    File.Delete(serviceDownload);
    File.Delete(Path.Combine(dependencyTarget.Plugin.DirectoryPath, ".ready"));
    ThrowsContains<InvalidDataException>(() => MasComponents.ServicePluginsFor(MainPackage),
        "未安装或文件校验失败", "uninstalled service dependency is rejected instead of filtered");
    File.WriteAllText(Path.Combine(dependencyTarget.Plugin.DirectoryPath, ".ready"), dependencyHash);

    var elevatedDependency = (JsonObject)remote.DeepClone();
    ((JsonObject)elevatedDependency["plugins"]![DependencyPackage]!)["requires_elevation"] = true;
    await RefreshAsync(elevatedDependency);
    ThrowsContains<InvalidDataException>(() => MasComponents.ServicePluginsFor(MainPackage),
        "需要提权", "elevated service dependency is rejected");
    await RefreshAsync(remote);

    var badZip = Zip(
        ("LICENSE", "MIT"),
        ("src/sample_adapter/__init__.py", "# bad update"),
        ("../escape.txt", "must not escape"));
    var badHash = Sha256(badZip);
    var services2 = new JsonObject
    {
        ["sample_dependency"] = new JsonObject
        {
            ["plugin_package"] = DependencyPackage,
            ["plugin_hash"] = dependencyHash2,
        },
    };
    var rollbackManifest = Manifest("mas-catalog-v1", Sdk, Runtime(), services2,
        (MainPackage, Plugin(MainPackage, "sample_adapter", "Sample", "3.0.0", badHash, badZip.Length,
            supportsExecution: true, supportsMainExecution: true, servicePlugins: servicePlugins)),
        (DependencyPackage, Plugin(DependencyPackage, "sample_dependency", null, "2.0.0",
            dependencyHash2, dependencyZip2.Length, supportsMainExecution: true)),
        (ElevatedPackage, Plugin(ElevatedPackage, "sample_elevated", "Elevated", "1.0.0",
            elevatedHash, 1024, supportsMainExecution: true, requiresElevation: true)));
    await RefreshAsync(rollbackManifest);
    var updatedTarget = MasComponents.FindTarget(MainPackage)!;
    Check(updatedTarget.Version == "3.0.0" &&
          MasComponents.FindTarget(DependencyPackage)?.Plugin.Hash == dependencyHash2,
        "new catalog advances target versions without installing them");
    Check(MasComponents.Find(MainPackage)?.Version == "2.0.0",
        "installed older main plugin remains available as fallback");
    Check(MasComponents.Find(MainPackage) is { Version: "2.0.0", Ready: true } &&
          !updatedTarget.Ready &&
          updatedTarget.MissingBytes == badZip.Length + dependencyZip2.Length,
        "older installed version remains ready with its actual dependency and new target counts missing graph bytes");
    var fallbackServices = MasComponents.ServicePluginsFor(MainPackage);
    Check(fallbackServices.Count == 1 &&
          fallbackServices[0]!["plugin_hash"]!.GetValue<string>() == dependencyHash &&
          fallbackServices[0]!["plugin_hash"]!.GetValue<string>() != dependencyHash2,
        "older plugin fallback keeps its actual installed dependency version");
    downloads[MainPackage] = badZip;
    downloads[DependencyPackage] = dependencyZip2;
    ConfigureDownloads(downloads);
    await ThrowsAsync<InvalidDataException>(() => MasComponents.InstallAsync(updatedTarget,
        new UpdateNetworkSettings("none", string.Empty), new NoProgress(), CancellationToken.None),
        "unsafe archive entry aborts update");
    Check(MasComponents.Find(MainPackage)?.Version == "2.0.0" && target.Ready,
        "failed update keeps the previous installed version usable");
    Check(!File.Exists(Path.Combine(root, MainPackage, "escape.txt")),
        "unsafe archive path cannot escape extraction root");

    var wrongTag = rollbackManifest.DeepClone().AsObject();
    wrongTag["tag"] = "other-tag";
    await ThrowsAsync<InvalidDataException>(() => RefreshAsync(wrongTag), "non-trusted release tag is rejected");
    var wrongSdk = rollbackManifest.DeepClone().AsObject();
    wrongSdk["sdk"] = "9.9.9";
    ((JsonObject)wrongSdk["runtime"]!)["sdk"] = "9.9.9";
    await ThrowsAsync<InvalidDataException>(() => RefreshAsync(wrongSdk), "incompatible SDK is rejected");
    var wrongRuntime = rollbackManifest.DeepClone().AsObject();
    ((JsonObject)wrongRuntime["runtime"]!)["sha256"] =
        "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff";
    await ThrowsAsync<InvalidDataException>(() => RefreshAsync(wrongRuntime), "incompatible runtime hash is rejected");
    var untrustedSource = rollbackManifest.DeepClone().AsObject();
    ((JsonObject)untrustedSource["plugins"]![MainPackage]!)["source"] =
        "https://github.com/Evil-Project/AUTO-MAS/tree/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    await ThrowsAsync<InvalidDataException>(() => RefreshAsync(untrustedSource), "untrusted plugin source is rejected");
    await ThrowsAsync<InvalidDataException>(() => RefreshAsync(rollbackManifest, redirect: true,
        redirectLocation: "https://example.invalid/mas-components.json"),
        "untrusted manifest redirect is rejected");
    Check(MasComponents.FindTarget(MainPackage)?.Version == "3.0.0" &&
          MasComponents.Find(MainPackage)?.Version == "2.0.0",
        "failed refreshes retain the previously validated catalog");
    var mismatchedServices = rollbackManifest.DeepClone().AsObject();
    ((JsonObject)mismatchedServices["services"]!["sample_dependency"]!)["plugin_hash"] = dependencyHash;
    await ThrowsContainsAsync<InvalidDataException>(() => RefreshAsync(mismatchedServices),
        "services", "service table hash mismatch is rejected");
    var mismatchedServicePlugin = rollbackManifest.DeepClone().AsObject();
    var mismatchedMain = (JsonObject)mismatchedServicePlugin["plugins"]![MainPackage]!;
    ((JsonObject)((JsonArray)mismatchedMain["service_plugins"]!)[0]!)["plugin_hash"] = dependencyHash;
    await ThrowsContainsAsync<InvalidDataException>(() => RefreshAsync(mismatchedServicePlugin),
        "哈希", "service plugin hash mismatch is rejected");
    var cycleMainServices = new JsonArray(new JsonObject
    {
        ["name"] = "sample_dependency",
        ["module"] = "sample_dependency.plugin:Plugin",
        ["plugin_package"] = DependencyPackage,
        ["plugin_hash"] = dependencyHash2,
    });
    var cycleDependencyServices = new JsonArray(new JsonObject
    {
        ["name"] = "sample_adapter",
        ["module"] = "sample_adapter.plugin:Plugin",
        ["plugin_package"] = MainPackage,
        ["plugin_hash"] = badHash,
    });
    var cycleServices = new JsonObject
    {
        ["sample_dependency"] = new JsonObject
        {
            ["plugin_package"] = DependencyPackage,
            ["plugin_hash"] = dependencyHash2,
        },
        ["sample_adapter"] = new JsonObject
        {
            ["plugin_package"] = MainPackage,
            ["plugin_hash"] = badHash,
        },
    };
    var cycleManifest = Manifest("mas-catalog-v1", Sdk, Runtime(), cycleServices,
        (MainPackage, Plugin(MainPackage, "sample_adapter", "Sample", "3.0.0", badHash, badZip.Length,
            supportsExecution: true, supportsMainExecution: true, servicePlugins: cycleMainServices)),
        (DependencyPackage, Plugin(DependencyPackage, "sample_dependency", null, "2.0.0",
            dependencyHash2, dependencyZip2.Length, supportsMainExecution: true,
            servicePlugins: cycleDependencyServices)));
    await RefreshAsync(cycleManifest);
    var cycleTarget = MasComponents.FindTarget(MainPackage) ??
        throw new InvalidOperationException("cyclic target missing");
    await ThrowsContainsAsync<InvalidDataException>(() => MasComponents.InstallAsync(cycleTarget,
            new UpdateNetworkSettings("none", string.Empty), new NoProgress(), CancellationToken.None),
        "循环", "cyclic service dependency graph is rejected before install");
    await RefreshAsync(rollbackManifest);
    MasComponents.ResetCatalogForTests();
    Check(MasComponents.FindTarget(MainPackage)?.Version == "3.0.0" &&
          MasComponents.Find(MainPackage)?.Version == "2.0.0",
        "failed refreshes retain the last validated cached catalog across restart");
    Check(MasCatalog.Bundled().Length == 3 && MasCatalog.Bundled()
        .Any(item => item.Package == MainPackage && item.Details.Contains("受信清单", StringComparison.Ordinal)),
        "catalog fallback uses merged packages and updated wording");

    var fallbackMainZip = Zip(
        ("LICENSE", "MIT"),
        ("src/sample_adapter/__init__.py", "# newer readable main"));
    var fallbackMainHash = Sha256(fallbackMainZip);
    var fallbackServiceTable = new JsonObject
    {
        ["sample_dependency"] = new JsonObject
        {
            ["plugin_package"] = DependencyPackage,
            ["plugin_hash"] = dependencyHash2,
        },
    };
    var fallbackManifest = Manifest("mas-catalog-v1", Sdk, Runtime(), fallbackServiceTable,
        (MainPackage, Plugin(MainPackage, "sample_adapter", "Sample", "3.0.0",
            fallbackMainHash, fallbackMainZip.Length, supportsExecution: true,
            supportsMainExecution: true, servicePlugins: servicePlugins)),
        (DependencyPackage, Plugin(DependencyPackage, "sample_dependency", null, "2.0.0",
            dependencyHash2, dependencyZip2.Length, supportsMainExecution: true)));
    await RefreshAsync(fallbackManifest);
    var fallbackTarget = MasComponents.FindTarget(MainPackage) ??
        throw new InvalidOperationException("fallback target missing");
    downloads[MainPackage] = fallbackMainZip;
    downloads[DependencyPackage] = dependencyZip2;
    ConfigureDownloads(downloads);
    await MasComponents.InstallAsync(fallbackTarget, new UpdateNetworkSettings("none", string.Empty),
        new NoProgress(), CancellationToken.None);

    var dependencyV1Marker = Path.Combine(root, DependencyPackage, dependencyHash, ".ready");
    var dependencyV2Marker = Path.Combine(root, DependencyPackage, dependencyHash2, ".ready");
    File.WriteAllText(dependencyV2Marker, new string('0', 64));
    var selectedFallback = MasComponents.Find(MainPackage);
    var selectedFallbackServices = MasComponents.ServicePluginsFor(MainPackage);
    Check(selectedFallback is { Version: "2.0.0", Ready: true } &&
          selectedFallback.Plugin.Hash == mainHash &&
          selectedFallbackServices.Count == 1 &&
          selectedFallbackServices[0]!["plugin_hash"]!.GetValue<string>() == dependencyHash,
        "newer readable main with damaged dependency falls back to the complete older version");

    File.WriteAllText(dependencyV1Marker, new string('0', 64));
    Check(MasComponents.Find(MainPackage) is { Version: "3.0.0", Ready: false } &&
          MasComponents.FindTarget(MainPackage) is { Ready: false },
        "when every installed version has a damaged dependency Find returns the current target");
    ThrowsContains<InvalidDataException>(() => MasComponents.ServicePluginsFor(MainPackage),
        "未安装或文件校验失败",
        "when every installed version has a damaged dependency execution still fails clearly");
    File.WriteAllText(dependencyV1Marker, dependencyHash);
    File.WriteAllText(dependencyV2Marker, dependencyHash2);

    var isolatedRoot = Path.Combine(root, "isolated");
    var runtimeRoot = Path.Combine(isolatedRoot, "runtime-recovery");
    Directory.CreateDirectory(runtimeRoot);
    MasComponents.ComponentRoot = runtimeRoot;
    MasComponents.ResetCatalogForTests();

    const string EmbeddedDependencyHash =
        "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";
    var alternateRuntimeHash = new string('c', 64);
    var alternateRuntime = Path.Combine(runtimeRoot, "mas-runtime", alternateRuntimeHash);
    Directory.CreateDirectory(alternateRuntime);
    File.WriteAllText(Path.Combine(alternateRuntime, "python.exe"), "old runtime");
    File.WriteAllText(Path.Combine(alternateRuntime, ".ready"), alternateRuntimeHash);
    var embeddedPlugin = Path.Combine(runtimeRoot, DependencyPackage, EmbeddedDependencyHash);
    Directory.CreateDirectory(Path.Combine(embeddedPlugin, "src", "sample_dependency"));
    File.WriteAllText(Path.Combine(embeddedPlugin, "src", "sample_dependency", "__init__.py"), "# plugin");
    File.WriteAllText(Path.Combine(embeddedPlugin, ".ready"), EmbeddedDependencyHash);
    File.WriteAllText(Path.Combine(embeddedPlugin, ".component.json"), new JsonObject
    {
        ["version"] = "0.9.0",
        ["module"] = "sample_dependency",
        ["script_type"] = "",
        ["entry"] = "src/sample_dependency/__init__.py",
        ["bytes"] = 1024,
        ["runtime_sha256"] = alternateRuntimeHash,
        ["runtime_bytes"] = RuntimeBytes,
    }.ToJsonString());
    var rejectedOldRuntime = MasComponents.Find(DependencyPackage);
    Check(rejectedOldRuntime is { Ready: false } &&
          rejectedOldRuntime.Runtime.Hash == RuntimeHash &&
          rejectedOldRuntime.Plugin.Hash == EmbeddedDependencyHash,
        "installed component with a non-current runtime is not reused");

    var compatibleRuntime = Path.Combine(runtimeRoot, "mas-runtime", RuntimeHash);
    Directory.CreateDirectory(compatibleRuntime);
    File.WriteAllText(Path.Combine(compatibleRuntime, "python.exe"), "fixed runtime");
    File.WriteAllText(Path.Combine(compatibleRuntime, ".ready"), RuntimeHash);
    Directory.Delete(embeddedPlugin, recursive: true);
    var compatiblePluginHash = new string('7', 64);
    var compatiblePlugin = Path.Combine(runtimeRoot, DependencyPackage, compatiblePluginHash);
    Directory.CreateDirectory(Path.Combine(compatiblePlugin, "src", "sample_dependency"));
    File.WriteAllText(Path.Combine(compatiblePlugin, "src", "sample_dependency", "__init__.py"), "# old compatible");
    File.WriteAllText(Path.Combine(compatiblePlugin, ".ready"), compatiblePluginHash);
    File.WriteAllText(Path.Combine(compatiblePlugin, ".component.json"), new JsonObject
    {
        ["version"] = "0.8.0",
        ["module"] = "sample_dependency",
        ["script_type"] = "",
        ["entry"] = "src/sample_dependency/__init__.py",
        ["bytes"] = 900,
        ["runtime_sha256"] = RuntimeHash,
        ["runtime_bytes"] = RuntimeBytes,
    }.ToJsonString());
    var compatibleFallback = MasComponents.Find(DependencyPackage);
    Check(compatibleFallback is { Ready: true, Version: "0.8.0" } &&
          compatibleFallback.Plugin.Hash == compatiblePluginHash &&
          compatibleFallback.Runtime.Hash == RuntimeHash,
        "older compatible plugin with the pinned runtime remains reusable offline");

    var interruptedPrevious = Path.Combine(runtimeRoot, DependencyPackage,
        $".{compatiblePluginHash}.previous-interrupted");
    Directory.Move(compatiblePlugin, interruptedPrevious);
    var recoveredInterrupted = MasComponents.Find(DependencyPackage);
    Check(recoveredInterrupted is { Ready: true, Version: "0.8.0" } &&
          recoveredInterrupted.Plugin.Hash == compatiblePluginHash &&
          Directory.Exists(compatiblePlugin) && !Directory.Exists(interruptedPrevious),
        "interrupted activation restores the previous component directory");

    var damagedPrevious = Path.Combine(runtimeRoot, DependencyPackage,
        $".{compatiblePluginHash}.previous-damaged");
    Directory.Move(compatiblePlugin, damagedPrevious);
    Directory.CreateDirectory(compatiblePlugin);
    File.WriteAllText(Path.Combine(compatiblePlugin, ".ready"), "damaged");
    var recoveredDamaged = MasComponents.Find(DependencyPackage);
    Check(recoveredDamaged is { Ready: true, Version: "0.8.0" } &&
          recoveredDamaged.Plugin.Hash == compatiblePluginHash &&
          Directory.Exists(compatiblePlugin) && !Directory.Exists(damagedPrevious),
        "failed activation with a damaged destination restores the prior component");

    var damagedBackupHash = new string('8', 64);
    var damagedBackupDestination = Path.Combine(runtimeRoot, DependencyPackage, damagedBackupHash);
    var invalidBackup = Path.Combine(runtimeRoot, DependencyPackage,
        $".{damagedBackupHash}.previous-invalid");
    Directory.CreateDirectory(damagedBackupDestination);
    File.WriteAllText(Path.Combine(damagedBackupDestination, "SENTINEL"), "original destination");
    File.WriteAllText(Path.Combine(damagedBackupDestination, ".ready"), "damaged");
    Directory.CreateDirectory(Path.Combine(invalidBackup, "src", "sample_dependency"));
    File.WriteAllText(Path.Combine(invalidBackup, "src", "sample_dependency", "__init__.py"), "# broken");
    File.WriteAllText(Path.Combine(invalidBackup, ".ready"), "wrong backup marker");
    File.WriteAllText(Path.Combine(invalidBackup, "SENTINEL"), "invalid backup");
    MasComponents.Find(DependencyPackage);
    Check(File.Exists(Path.Combine(damagedBackupDestination, "SENTINEL")) &&
          File.ReadAllText(Path.Combine(damagedBackupDestination, "SENTINEL")) == "original destination" &&
          File.Exists(Path.Combine(invalidBackup, "SENTINEL")),
        "invalid backup is skipped and leaves an unready destination untouched");

    var mixedBackupHash = new string('9', 64);
    var mixedDestination = Path.Combine(runtimeRoot, DependencyPackage, mixedBackupHash);
    var validPrevious = Path.Combine(runtimeRoot, DependencyPackage,
        $".{mixedBackupHash}.previous-valid");
    var invalidPrevious = Path.Combine(runtimeRoot, DependencyPackage,
        $".{mixedBackupHash}.previous-newer-invalid");
    Directory.CreateDirectory(Path.Combine(mixedDestination, "src", "sample_dependency"));
    File.WriteAllText(Path.Combine(mixedDestination, "src", "sample_dependency", "__init__.py"), "# valid");
    File.WriteAllText(Path.Combine(mixedDestination, ".component.json"), new JsonObject
    {
        ["version"] = "0.7.0",
        ["module"] = "sample_dependency",
        ["script_type"] = "",
        ["entry"] = "src/sample_dependency/__init__.py",
        ["bytes"] = 800,
        ["runtime_sha256"] = RuntimeHash,
        ["runtime_bytes"] = RuntimeBytes,
    }.ToJsonString());
    File.WriteAllText(Path.Combine(mixedDestination, ".ready"), mixedBackupHash);
    Directory.Move(mixedDestination, validPrevious);
    File.SetLastWriteTimeUtc(Path.Combine(validPrevious, ".component.json"),
        new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    Directory.CreateDirectory(Path.Combine(invalidPrevious, "src", "sample_dependency"));
    File.WriteAllText(Path.Combine(invalidPrevious, "src", "sample_dependency", "__init__.py"), "# newer invalid");
    File.WriteAllText(Path.Combine(invalidPrevious, ".component.json"), new JsonObject
    {
        ["version"] = "0.6.0",
        ["module"] = "sample_dependency",
        ["script_type"] = "",
        ["entry"] = "src/sample_dependency/__init__.py",
        ["bytes"] = 700,
        ["runtime_sha256"] = RuntimeHash,
        ["runtime_bytes"] = RuntimeBytes,
    }.ToJsonString());
    File.SetLastWriteTimeUtc(Path.Combine(invalidPrevious, ".component.json"),
        new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    File.WriteAllText(Path.Combine(invalidPrevious, ".ready"), "damaged");
    MasComponents.Find(DependencyPackage);
    Check(Directory.Exists(mixedDestination) &&
          File.ReadAllText(Path.Combine(mixedDestination, ".ready")) == mixedBackupHash &&
          File.Exists(Path.Combine(mixedDestination, "src", "sample_dependency", "__init__.py")) &&
          !Directory.Exists(validPrevious) && !Directory.Exists(invalidPrevious),
        "mixed backups skip the newer invalid copy and restore the valid copy");

    var switchFailureHash = new string('a', 64);
    var switchDestination = Path.Combine(runtimeRoot, DependencyPackage, switchFailureHash);
    Directory.CreateDirectory(switchDestination);
    File.WriteAllText(Path.Combine(switchDestination, "SENTINEL"), "original before switch");
    File.WriteAllText(Path.Combine(switchDestination, ".ready"), "not ready");
    var failedTemp = Path.Combine(runtimeRoot, DependencyPackage, Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(failedTemp, "src", "sample_dependency"));
    File.WriteAllText(Path.Combine(failedTemp, "src", "sample_dependency", "__init__.py"), "# incomplete");
    var switchAsset = new MasComponents.Asset(
        DependencyPackage, switchFailureHash, 600, "src/sample_dependency/__init__.py");
    ThrowsContains<IOException>(() => MasComponents.ActivateAsset(switchAsset, failedTemp),
        "组件安装校验失败", "activation verification failure aborts the switch");
    Check(File.Exists(Path.Combine(switchDestination, "SENTINEL")) &&
          File.ReadAllText(Path.Combine(switchDestination, "SENTINEL")) == "original before switch" &&
          !Directory.EnumerateDirectories(Path.GetDirectoryName(switchDestination)!,
              $".{switchFailureHash}.previous-*").Any(),
        "failed activation switch restores the original component directory");

    var cacheFailureRoot = Path.Combine(isolatedRoot, "cache-failure");
    Directory.CreateDirectory(cacheFailureRoot);
    File.WriteAllText(Path.Combine(cacheFailureRoot, ".catalog"), "not a directory");
    MasComponents.ComponentRoot = cacheFailureRoot;
    MasComponents.ResetCatalogForTests();
    var cacheFailureManifest = EmbeddedManifest();
    cacheFailureManifest["tag"] = "mas-catalog-v1";
    await ThrowsContainsAsync<InvalidDataException>(() => RefreshAsync(cacheFailureManifest),
        "离线缓存写入失败", "catalog cache write failure reports that offline reuse is unavailable");
    Check(MasComponents.FindTarget(MainPackage)?.Version == "1.0.0",
        "failed catalog cache write retains the previously validated catalog");

    var compatibilityRoot = Path.Combine(isolatedRoot, "remote-compatibility");
    Directory.CreateDirectory(compatibilityRoot);
    MasComponents.ComponentRoot = compatibilityRoot;
    MasComponents.ResetCatalogForTests();
    var embeddedTarget = MasComponents.FindTarget(MainPackage) ??
        throw new InvalidOperationException("embedded target missing");
    var embeddedAccepted = true;
    try { MasComponents.RequireRemoteCompatible(embeddedTarget); }
    catch { embeddedAccepted = false; }
    Check(embeddedAccepted, "embedded package and dependencies pass remote compatibility");

    var mismatchedPluginManifest = EmbeddedManifest();
    mismatchedPluginManifest["tag"] = "mas-catalog-v1";
    var mismatchedPlugin = mismatchedPluginManifest["plugins"]!.AsObject()[MainPackage]!.AsObject();
    mismatchedPlugin["sha256"] = new string('e', 64);
    await RefreshAsync(mismatchedPluginManifest);
    var mismatchedPluginTarget = MasComponents.FindTarget(MainPackage) ??
        throw new InvalidOperationException("mismatched plugin target missing");
    ThrowsContains<InvalidOperationException>(
        () => MasComponents.RequireRemoteCompatible(mismatchedPluginTarget),
        "插件归档", "remote compatibility rejects a plugin hash not embedded in the build");
    ThrowsContains<InvalidOperationException>(
        () => MasComponents.RequireRemoteCompatible(mismatchedPluginTarget),
        "同一构建", "remote compatibility asks both sides to update to the same build");

    var mismatchedDependencyManifest = EmbeddedManifest();
    mismatchedDependencyManifest["tag"] = "mas-catalog-v1";
    var changedDependencyHash = new string('f', 64);
    var dependencyPlugins = mismatchedDependencyManifest["plugins"]!.AsObject();
    dependencyPlugins[DependencyPackage]!.AsObject()["sha256"] = changedDependencyHash;
    dependencyPlugins[MainPackage]!.AsObject()["service_plugins"]!.AsArray()[0]!.AsObject()["plugin_hash"] =
        changedDependencyHash;
    mismatchedDependencyManifest["services"]!.AsObject()["sample_dependency"]!.AsObject()["plugin_hash"] =
        changedDependencyHash;
    await RefreshAsync(mismatchedDependencyManifest);
    var mismatchedDependencyTarget = MasComponents.FindTarget(MainPackage) ??
        throw new InvalidOperationException("mismatched dependency target missing");
    ThrowsContains<InvalidOperationException>(
        () => MasComponents.RequireRemoteCompatible(mismatchedDependencyTarget),
        "sample_dependency", "remote compatibility recursively rejects a changed service dependency");

    var integrityRoot = Path.Combine(root, "integrity");
    Directory.CreateDirectory(integrityRoot);
    MasComponents.ComponentRoot = integrityRoot;
    MasComponents.ResetCatalogForTests();
    var integrityTemplate = MasComponents.FindTarget(DependencyPackage) ??
        throw new InvalidOperationException("integrity template missing");
    var sealedPluginHash = new string('5', 64);
    var sealedRuntimeHash = new string('6', 64);
    var sealedPluginDirectory = Path.Combine(integrityRoot, DependencyPackage, sealedPluginHash);
    var sealedRuntimeDirectory = Path.Combine(integrityRoot, "mas-runtime", sealedRuntimeHash);
    const string PluginEntry = "src/sample_dependency/__init__.py";
    var pluginTreeSha256 = WriteTreeFixture(sealedPluginDirectory,
        ("LICENSE", "MIT"),
        (PluginEntry, "# signed plugin"),
        ("data/non-entry.txt", "original payload"));
    var runtimeTreeSha256 = WriteTreeFixture(sealedRuntimeDirectory,
        ("LICENSE", "PSF-2.0"),
        ("python.exe", "signed runtime"),
        ("python312._pth", "python312.zip\n.\n"));
    var sealedPlugin = new MasComponents.Asset(
        DependencyPackage, sealedPluginHash, 4096, PluginEntry, pluginTreeSha256);
    var sealedRuntime = new MasComponents.Asset(
        "mas-runtime", sealedRuntimeHash, 8192, "python.exe", runtimeTreeSha256);
    MasComponents.PrepareTreeSeal(sealedPluginDirectory, sealedPlugin);
    MasComponents.PrepareTreeSeal(sealedRuntimeDirectory, sealedRuntime);
    File.WriteAllText(Path.Combine(sealedPluginDirectory, ".ready"), sealedPluginHash);
    File.WriteAllText(Path.Combine(sealedRuntimeDirectory, ".ready"), sealedRuntimeHash);
    var sealedPackage = integrityTemplate with
    {
        Runtime = sealedRuntime,
        Plugin = sealedPlugin,
        ServicePlugins = Array.Empty<MasComponents.ServicePlugin>(),
    };
    Check(sealedPlugin.Ready && sealedRuntime.Ready,
        "sealed component with a valid managed file tree is ready");
    MasComponents.VerifyExecutionFiles(sealedPackage);
    assertions++;
    Console.WriteLine("PASS sealed component passes execution file verification");

    var nonEntryPath = Path.Combine(sealedPluginDirectory, "data", "non-entry.txt");
    File.WriteAllText(nonEntryPath, "tampered payload");
    Check(!sealedPlugin.Ready,
        "sealed component with a damaged non-entry file is not ready");
    ThrowsContains<InvalidDataException>(() => MasComponents.VerifyExecutionFiles(sealedPackage),
        "文件摘要", "damaged non-entry file is rejected before execution");
    File.WriteAllText(nonEntryPath, "original payload");
    Check(sealedPlugin.Ready, "restoring a sealed non-entry file restores readiness");

    var pluginSealPath = Path.Combine(sealedPluginDirectory, ".files");
    File.WriteAllText(pluginSealPath, "damaged\n");
    Check(!sealedPlugin.Ready, "sealed component with a damaged seal is not ready");
    ThrowsContains<InvalidDataException>(() => MasComponents.VerifyExecutionFiles(sealedPackage),
        "封条摘要", "damaged version seal is rejected before execution");
    File.Delete(pluginSealPath);
    var legacyPlugin = sealedPlugin with { TreeSha256 = string.Empty };
    var legacyPackage = sealedPackage with { Plugin = legacyPlugin };
    Check(legacyPlugin.Ready,
        "legacy installed component without tree_sha256 remains ready");
    MasComponents.VerifyExecutionFiles(legacyPackage);
    assertions++;
    Console.WriteLine("PASS legacy component without tree_sha256 remains executable");
    File.Delete(Path.Combine(sealedPluginDirectory, ".ready"));
    MasComponents.PrepareTreeSeal(sealedPluginDirectory, sealedPlugin);
    File.WriteAllText(Path.Combine(sealedPluginDirectory, ".ready"), sealedPluginHash);
    Check(sealedPlugin.Ready, "recreated version seal restores sealed readiness");

    var unsealedDirectory = Path.Combine(sealedPluginDirectory, "empty-extra");
    Directory.CreateDirectory(unsealedDirectory);
    Check(!sealedPlugin.Ready,
        "sealed component with an extra unsealed directory is not ready");
    ThrowsContains<InvalidDataException>(() => MasComponents.VerifyExecutionFiles(sealedPackage),
        "未封存目录", "extra unsealed directory is rejected before execution");
    Directory.Delete(unsealedDirectory);

    var sealedPackageDirectory = Path.GetDirectoryName(sealedPluginDirectory)!;
    var validBackup = Path.Combine(sealedPackageDirectory,
        $".{sealedPluginHash}.previous-valid");
    Directory.Move(sealedPluginDirectory, validBackup);
    Check(MasComponents.IsUsableBackup(sealedPlugin, validBackup),
        "complete sealed backup is accepted for interrupted-install recovery");
    var backupNonEntry = Path.Combine(validBackup, "data", "non-entry.txt");
    File.WriteAllText(backupNonEntry, "damaged backup payload");
    Check(!MasComponents.IsUsableBackup(sealedPlugin, validBackup),
        "sealed backup with a damaged non-entry file is rejected for recovery");
    File.WriteAllText(backupNonEntry, "original payload");
    Directory.Move(validBackup, sealedPluginDirectory);

    var linkedRoot = Path.Combine(root, "integrity-linked");
    Directory.CreateSymbolicLink(linkedRoot, integrityRoot);
    MasComponents.ComponentRoot = linkedRoot;
    Check(!sealedPlugin.Ready,
        "component root reparse point prevents sealed readiness");
    ThrowsContains<InvalidDataException>(() => MasComponents.VerifyExecutionFiles(sealedPackage),
        "组件根目录", "component root reparse point is rejected before execution");
    MasComponents.ComponentRoot = integrityRoot;

    var stashedPackage = Path.Combine(root, "integrity-package-real");
    Directory.Move(sealedPackageDirectory, stashedPackage);
    Directory.CreateSymbolicLink(sealedPackageDirectory, stashedPackage);
    Check(!sealedPlugin.Ready,
        "package-directory reparse point prevents sealed readiness");
    ThrowsContains<InvalidDataException>(() => MasComponents.VerifyExecutionFiles(sealedPackage),
        "包目录", "package-directory reparse point is rejected before execution");
    Directory.Delete(sealedPackageDirectory);
    Directory.Move(stashedPackage, sealedPackageDirectory);

    var stashedVersion = Path.Combine(sealedPackageDirectory, ".actual-version");
    Directory.Move(sealedPluginDirectory, stashedVersion);
    Directory.CreateSymbolicLink(sealedPluginDirectory, stashedVersion);
    Check(!sealedPlugin.Ready,
        "version-directory reparse point prevents sealed readiness");
    ThrowsContains<InvalidDataException>(() => MasComponents.VerifyExecutionFiles(sealedPackage),
        "重解析点", "version-directory reparse point is rejected before execution");
    Directory.Delete(sealedPluginDirectory);
    Directory.Move(stashedVersion, sealedPluginDirectory);

    var bundledRuntimeZip = Convert.FromBase64String(RuntimeZipBase64);
    var bundledDownloads = new Dictionary<string, byte[]>
    {
        ["mas-runtime"] = bundledRuntimeZip,
        [MainPackage] = mainZip,
        [DependencyPackage] = dependencyZip,
    };
    var bundledDir = Path.Combine(isolatedRoot, "bundled-runtime");
    Directory.CreateDirectory(bundledDir);
    File.WriteAllBytes(Path.Combine(bundledDir, "mas-runtime.zip"), bundledRuntimeZip);
    var bundledRoot = Path.Combine(isolatedRoot, "bundled-components");
    Directory.CreateDirectory(bundledRoot);
    MasComponents.BundledAssetRoot = bundledDir;
    MasComponents.ComponentRoot = bundledRoot;
    MasComponents.ResetCatalogForTests();
    await RefreshAsync(remote);
    var bundledTarget = MasComponents.FindTarget(MainPackage) ??
        throw new InvalidOperationException("bundled target missing");
    var bundledDependency = MasComponents.FindTarget(DependencyPackage) ??
        throw new InvalidOperationException("bundled dependency target missing");
    Check(bundledTarget.RuntimeBundled && !bundledTarget.Runtime.Ready &&
          bundledTarget.MissingBytes == mainZip.Length + dependencyZip.Length,
        "bundled runtime is detected without charging its bytes as a download");

    var bundledUrls = new List<string>();
    ConfigureDownloads(bundledDownloads, bundledUrls);
    await MasComponents.InstallAsync(bundledTarget, new UpdateNetworkSettings("none", string.Empty),
        new NoProgress(), CancellationToken.None);
    Check(bundledTarget.Ready && bundledDependency.Ready &&
          File.Exists(Path.Combine(bundledRoot, "mas-runtime", RuntimeHash, "python.exe")),
        "bundled runtime installs the same runtime directory used by later executions");
    Check(bundledUrls.Count == 2 &&
          bundledUrls.All(url => !url.EndsWith("/mas-runtime.zip", StringComparison.Ordinal)) &&
          bundledUrls[0].EndsWith("/mas-catalog-v1/auto-mas-sample-dependency.zip", StringComparison.Ordinal) &&
          bundledUrls[1].EndsWith("/mas-catalog-v1/auto-mas-sample-adapter.zip", StringComparison.Ordinal),
        "bundled runtime skips runtime download while plugins still download in dependency order");

    var corruptBundledDir = Path.Combine(isolatedRoot, "corrupt-bundled-runtime");
    Directory.CreateDirectory(corruptBundledDir);
    File.WriteAllBytes(Path.Combine(corruptBundledDir, "mas-runtime.zip"), new byte[RuntimeBytes]);
    var fallbackRoot = Path.Combine(isolatedRoot, "bundled-fallback-components");
    Directory.CreateDirectory(fallbackRoot);
    MasComponents.BundledAssetRoot = corruptBundledDir;
    MasComponents.ComponentRoot = fallbackRoot;
    MasComponents.ResetCatalogForTests();
    await RefreshAsync(remote);
    var runtimeFallbackTarget = MasComponents.FindTarget(MainPackage) ??
        throw new InvalidOperationException("bundled fallback target missing");
    var fallbackUrls = new List<string>();
    ConfigureDownloads(bundledDownloads, fallbackUrls);
    await MasComponents.InstallAsync(runtimeFallbackTarget, new UpdateNetworkSettings("none", string.Empty),
        new NoProgress(), CancellationToken.None);
    Check(runtimeFallbackTarget.Ready &&
          fallbackUrls.Count == 3 &&
          fallbackUrls[0].EndsWith("/build-test/mas-runtime.zip", StringComparison.Ordinal),
        "corrupted bundled runtime falls back to the trusted online runtime archive");

    var remoteCopyRoot = Path.Combine(isolatedRoot, "bundled-remote-copy");
    Directory.CreateDirectory(remoteCopyRoot);
    MasComponents.BundledAssetRoot = bundledDir;
    MasComponents.ComponentRoot = remoteCopyRoot;
    MasComponents.ResetCatalogForTests();
    await RefreshAsync(remote);
    var bundledRemoteRuntime = Path.Combine(isolatedRoot, "bundled-remote-runtime.zip");
    UpdateService.DownloadHandler = (_, _, _, _) =>
        throw new InvalidOperationException("bundled runtime must not trigger a network download");
    await MasComponents.DownloadTrustedAssetAsync(MainPackage, runtime: true, bundledRemoteRuntime,
        new UpdateNetworkSettings("none", string.Empty), CancellationToken.None);
    Check(File.Exists(bundledRemoteRuntime) &&
          File.ReadAllBytes(bundledRemoteRuntime).AsSpan().SequenceEqual(bundledRuntimeZip),
        "remote sync copies bundled runtime without a network download");

    var remotePluginUrl = string.Empty;
    UpdateService.DownloadHandler = (url, targetPath, _, _) =>
    {
        remotePluginUrl = url;
        File.WriteAllBytes(targetPath, mainZip);
        return Task.FromResult((true, string.Empty));
    };
    var remotePluginCopy = Path.Combine(isolatedRoot, "bundled-remote-plugin.zip");
    await MasComponents.DownloadTrustedAssetAsync(MainPackage, runtime: false, remotePluginCopy,
        new UpdateNetworkSettings("none", string.Empty), CancellationToken.None);
    Check(remotePluginUrl.EndsWith("/mas-catalog-v1/auto-mas-sample-adapter.zip", StringComparison.Ordinal) &&
          File.ReadAllBytes(remotePluginCopy).AsSpan().SequenceEqual(mainZip),
        "remote sync still downloads plugins from the trusted release");

    var linkedBundledRoot = Path.Combine(isolatedRoot, "linked-bundled-runtime");
    Directory.CreateSymbolicLink(linkedBundledRoot, bundledDir);
    MasComponents.BundledAssetRoot = linkedBundledRoot;
    var bundledCandidateRejected = !MasComponents.TryGetBundledArchive(
        bundledTarget.Runtime, out _);
    Check(bundledCandidateRejected,
        "bundled runtime root reparse point is rejected");
}
finally
{
    MasComponents.ResetCatalogForTests();
    MasComponents.BundledAssetRoot = defaultBundledAssetRoot;
    try
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
    catch (IOException)
    {
    }
    catch (UnauthorizedAccessException)
    {
    }
}
Console.WriteLine($"All {assertions} MAS component checks passed.");

sealed class ScriptedHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

    internal ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_respond(request));
    }
}

sealed class NoProgress : IProgress<string>
{
    public void Report(string value)
    {
    }
}
