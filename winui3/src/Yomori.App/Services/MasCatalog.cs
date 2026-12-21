using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

internal sealed record MasListing(
    string Package, string Name, string Version, string Description, string Dependencies,
    string License, string Author, string Repository, string Homepage, string Category, string Tags)
{
    // This is discovery/display metadata from AUTO-MAS, never an installation authority.
    internal bool FromUpstream { get; init; }
    internal string UpstreamPluginId { get; init; } = string.Empty;
    internal string[] UpstreamRequirements { get; init; } = Array.Empty<string>();
    public string[] RequiresDist { get; init; } = Array.Empty<string>();
    public string RequiresBackend { get; init; } = string.Empty;
    public string RequiresApi { get; init; } = string.Empty;
    public string WheelUrl { get; init; } = string.Empty;
    public string WheelSha256 { get; init; } = string.Empty;

    public override string ToString()
    {
        var component = MasComponents.FindTarget(Package);
        var privilege = component is null ? "  ·  社区" : "  ·  " + MasCatalog.PrivilegeLabel(component);
        return $"{Name}  ·  {Version}  ·  {Category}{privilege}\n{Package}";
    }

    public string Details
    {
        get
        {
            var lines = new List<string>();
            if (Description.Length > 0) lines.Add(Description);
            lines.Add($"分类：{Category}");
            if (Author.Length > 0) lines.Add($"作者：{Author}");
            lines.Add($"许可证：{(License.Length > 0 ? License : "未声明")}");
            var source = Repository.Length > 0 ? Repository : Homepage;
            if (source.Length > 0) lines.Add($"来源：{source}");
            lines.Add($"依赖：{Dependencies}");
            lines.Add($"包名：{Package}");
            if (FromUpstream)
                lines.Add(UpstreamPluginId.Length == 0 ? "已收录于 AUTO-MAS 市场"
                    : $"已收录于 AUTO-MAS 市场 · 插件 ID：{UpstreamPluginId}");
            var component = MasComponents.FindTarget(Package);
            if (component is null)
            {
                var compatibility = MasCommunityCompat.Evaluate(this);
                lines.Add("当前 Yomori 尚未提供此插件的受信安装包；社区插件入口只按声明的 MAS 后端/SDK 兼容范围判断本机安装。");
                lines.Add("社区插件：来自 MAS 插件中心，只在本机以普通权限安装和执行，不进入官方受信组件清单，也不逐项检测插件代码。");
                lines.Add("兼容性：" + compatibility.Message);
                if (compatibility.CanInstall)
                    lines.Add("安装只核对下载、摘要（来源提供时）与解包路径安全；不承诺插件行为、依赖或安全性。");
                else
                    lines.Add("当前 MAS 后端/SDK 不满足插件声明，暂不提供安装入口。");
                return string.Join("\n", lines);
            }
            if (!string.Equals(component.Version, Version, StringComparison.Ordinal))
                lines.Add($"目录版本 {Version}；受信清单版本 {component.Version}；两者不一致时不会用该安装包替代所选版本。");
            else if (component.ScriptType.Length > 0)
                lines.Add($"受信清单版本 {component.Version}（{component.ScriptType} · {component.Module}）");
            else
                lines.Add($"受信清单版本 {component.Version}（非脚本组件 · {component.Module}）");
            lines.Add("权限档：" + MasCatalog.PrivilegeLabel(component));
            lines.Add(MasCatalog.PrivilegeExplanation(component));
            var modes = component.SupportedModes.Length == 0
                ? "未声明"
                : string.Join("、", component.SupportedModes.Select(ModeLabel));
            lines.Add($"插件 ID：{component.PluginId} · 入口：{component.Plugin.Entry.Replace((char)92, '/')}");
            lines.Add($"支持模式：{modes}");
            if (component.Dependencies.Length > 0)
                lines.Add("声明依赖：" + string.Join("；", component.Dependencies));
            lines.Add($"组件许可证：{component.License}");
            lines.Add($"组件来源：{component.Source}");
            if (component.Permissions.Length > 0) lines.Add("运行权限：" + string.Join("；", component.Permissions));
            if (component.RuntimeLicense.Length > 0) lines.Add($"私有运行环境许可：{component.RuntimeLicense}");
            if (component.RuntimeSource.Length > 0) lines.Add($"私有运行环境来源：{component.RuntimeSource}");
            if (component.RuntimePermissions.Length > 0)
                lines.Add("运行环境权限：" + string.Join("；", component.RuntimePermissions));
            if (component.SupportsExecution && component.SupportsMode("AutoProxy"))
                lines.Add(component.InheritAdmin
                    ? "执行会话：插件声明支持本地用户独立执行会话；沿用当前管理员权限仅在运行该任务的代理以管理员启动且目标会话已登录时可用，不触发 UAC。"
                    : "执行会话：插件声明支持本地用户独立执行会话，使用 Yomori 通道的当前登录会话运行，不接管或注销会话。");
            else if (component.SupportsMainExecution)
                lines.Add(component.InheritAdmin
                    ? "执行会话：插件仅支持与主控同一用户主会话，可加入本机队列，但不能用于独立用户会话或跨机执行；沿用当前管理员权限仅在运行该任务的进程以管理员启动且目标会话已登录时可用，不触发 UAC。"
                    : "执行会话：插件仅支持与主控同一用户主会话，可加入本机队列，但不能用于独立用户会话或跨机执行。");
            else
                lines.Add("执行会话：插件未声明可用的本地用户独立执行会话或主控主会话，仅可安装，不能加入执行队列。");
            return string.Join("\n", lines);
        }
    }

    private static string ModeLabel(string mode) => mode switch
    {
        "AutoProxy" => "自动代理（AutoProxy）",
        "ScriptConfig" => "脚本配置（ScriptConfig）",
        "ScriptView" => "脚本查看（ScriptView）",
        _ => mode,
    };
}

internal static partial class MasCatalog
{
    private const string Url = "https://data.auto-mas.top/api/v1/files/auto-mas/Client/plugins/download";
    private const int Limit = 8 * 1024 * 1024;
    private static MasListing[]? _last;
    internal static MasListing[]? Last => Volatile.Read(ref _last);

    private static readonly string CachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "MAS", "catalog-cache.json");

    internal static MasListing[] Bundled() => MasComponents.All().Select(package => new MasListing(
        package.Name, package.DisplayName, package.Version,
        "仅显示已提供的受信安装包；AUTO-MAS 市场版本请联网刷新。",
        package.Dependencies.Length > 0
            ? string.Join("、", package.Dependencies)
            : string.IsNullOrEmpty(MasComponents.SdkVersion) ? "由本机构建清单固定" : "auto-mas-core " + MasComponents.SdkVersion,
        package.License, "AUTO-MAS Team",
        package.Repository.Length > 0 ? package.Repository : package.Source, string.Empty,
        BundledCategory(package), string.Empty) { UpstreamPluginId = package.PluginId }).ToArray();

    internal static string PrivilegeLabel(MasComponents.Package component) =>
        component.InheritAdmin ? "沿用当前管理员权限" : "普通权限";

    internal static string PrivilegeExplanation(MasComponents.Package component) =>
        component.InheritAdmin
            ? "权限说明：沿用当前管理员权限由 Yomori 受信准入表决定；仅当运行该任务的代理以管理员权限启动且目标账户已登录在对应交互会话时可用，不调用 runas，不触发 UAC。代理未提升、目标会话不符、完整性校验失败、来源不符或旧代理缺少权限档能力时拒绝启动并提示原因，请确认代理运行状态并更新重连代理。"
            : "权限说明：普通权限使用目标账户的关联普通令牌，不继承管理员权限；普通插件不能申请管理员权限，也不会触发 UAC。";

    private static string BundledCategory(MasComponents.Package package)
    {
        if (package.ScriptType.Length > 0 && package.Editor is not null)
            return "脚本";
        var metadata = string.Join("\n", package.Name, package.DisplayName, package.Module,
            package.PluginId, package.Repository, package.Source);
        if (metadata.Contains("模拟器", StringComparison.Ordinal) ||
            metadata.Contains("emulator", StringComparison.OrdinalIgnoreCase))
            return "模拟器";
        if (metadata.Contains("服务", StringComparison.Ordinal) ||
            metadata.Contains("service", StringComparison.OrdinalIgnoreCase))
            return "服务";
        if (metadata.Contains("工具", StringComparison.Ordinal) ||
            metadata.Contains("tool", StringComparison.OrdinalIgnoreCase))
            return "工具";
        return "组件";
    }

    internal static async Task<MasListing[]> ReadAsync(UpdateNetworkSettings settings, CancellationToken token)
    {
        var client = UpdateService.NetworkClient(settings, allowAutoRedirect: false);
        var uri = new Uri(Url);
        for (int hop = 0; hop < 4; hop++)
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                uri = new Uri(uri, location);
                if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                    uri.IdnHost is not ("data.auto-mas.top" or "data2.auto-mas.top"))
                    throw new InvalidDataException("插件目录跳转到了未受信任的地址。");
                continue;
            }
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(Limit).WaitAsync(token).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            var entries = Parse(bytes);
            Volatile.Write(ref _last, entries);
            SaveCache(entries);
            return entries;
        }
        throw new InvalidDataException("插件目录重定向次数过多。");
    }

    internal static MasListing[]? Cached()
    {
        try
        {
            if (!File.Exists(CachePath)) return null;
            var info = new FileInfo(CachePath);
            if (info.Length is <= 0 or > Limit) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(CachePath));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var schema) ||
                !schema.TryGetInt32(out var version) || version is not (1 or 2) ||
                !root.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
                return null;
            var items = new List<MasListing>();
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var package = Field(entry, "package");
                var name = Field(entry, "name");
                var versionText = Field(entry, "version");
                var category = Field(entry, "category");
                if (!IsPackage(package) || !IsText(name, 80) || !IsText(versionText, 80) ||
                    category is not ("脚本" or "模拟器" or "服务" or "工具")) continue;
                var repository = Field(entry, "repository");
                var homepage = Field(entry, "homepage");
                var license = Field(entry, "license");
                var wheelUrl = Field(entry, "wheel_url");
                var wheelHash = Field(entry, "wheel_sha256");
                var requiresDist = ReadStringList(entry, "requires_dist", 64, 500);
                if (requiresDist.Length == 0)
                {
                    var dependencyText = Field(entry, "dependencies");
                    if (dependencyText.Length > 0 && dependencyText != "未声明")
                        requiresDist = dependencyText.Split('、', StringSplitOptions.RemoveEmptyEntries |
                            StringSplitOptions.TrimEntries).Take(64).ToArray();
                }
                items.Add(new MasListing(package, name, versionText, Text(Field(entry, "description"), 1200),
                    Text(Field(entry, "dependencies"), 500), Text(license, 80), Text(Field(entry, "author"), 80),
                    IsHttpUrl(repository) ? repository : string.Empty, IsHttpUrl(homepage) ? homepage : string.Empty,
                    category, Text(Field(entry, "tags"), 200))
                {
                    FromUpstream = version == 2 && entry.TryGetProperty("fromUpstream", out var fromUpstream) &&
                        fromUpstream.ValueKind == JsonValueKind.True,
                    UpstreamPluginId = Text(Field(entry, "upstreamPluginId"), 80),
                    // The unverified presentation cache cannot authorize a fresh compatibility or update calculation.
                    RequiresDist = requiresDist,
                    UpstreamRequirements = requiresDist,
                    RequiresBackend = Text(Field(entry, "requires_backend"), 200),
                    RequiresApi = Text(Field(entry, "requires_api"), 200),
                    WheelUrl = IsHttpUrl(wheelUrl) ? wheelUrl : string.Empty,
                    WheelSha256 = IsSha256(wheelHash) ? wheelHash.ToLowerInvariant() : string.Empty,
                });
                if (items.Count >= 500) break;
            }
            return items.Count == 0 ? null : Order(items).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            FailureLog.Write("mas.catalog.cache-read", error, level: FailureLog.Level.Info);
            return null;
        }
    }

    internal static MasListing[] Parse(byte[] bytes)
    {
        if (bytes.Length is <= 0 or > Limit) throw new InvalidDataException("插件目录大小无效。");
        JsonDocument doc;
        try { doc = JsonDocument.Parse(bytes); }
        catch (JsonException error)
        {
            FailureLog.Write("mas.catalog.parse", error, level: FailureLog.Level.Info);
            throw new InvalidDataException("插件目录不是有效的 JSON。");
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("plugins", out var plugins) || plugins.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("插件目录缺少 plugins 数组。");
            var items = new Dictionary<string, MasListing>(StringComparer.OrdinalIgnoreCase);
            var count = 0;
            foreach (var entry in plugins.EnumerateArray())
            {
                if (++count > 500) break;
                if (entry.ValueKind != JsonValueKind.Object) continue;
                string Local(string key)
                {
                    if (!entry.TryGetProperty(key, out var node) || node.ValueKind != JsonValueKind.Object) return string.Empty;
                    var name = Field(node, "zh_CN");
                    return name.Length > 0 ? name : Field(node, "en");
                }
                string LocalTags()
                {
                    if (!entry.TryGetProperty("tags_i18n", out var node) || node.ValueKind != JsonValueKind.Object) return string.Empty;
                    IEnumerable<JsonElement> list = Array.Empty<JsonElement>();
                    if (node.TryGetProperty("zh_CN", out var zh) && zh.ValueKind == JsonValueKind.Array)
                        list = zh.EnumerateArray();
                    else if (node.TryGetProperty("en", out var en) && en.ValueKind == JsonValueKind.Array)
                        list = en.EnumerateArray();
                    return Text(string.Join("、", list.Where(item => item.ValueKind == JsonValueKind.String)
                        .Select(item => (item.GetString() ?? string.Empty).Trim()).Where(item => item.Length > 0)), 200);
                }
                var package = Field(entry, "package_name");
                var version = Field(entry, "version");
                if (!IsPackage(package) || !IsText(version, 80)) continue;
                var pluginId = Field(entry, "plugin_name");
                // Keep the upstream identity and individual requirements. The one-line
                // description may be truncated for display and is never parsed as metadata.
                if (pluginId.Length > 80 || pluginId.Any(char.IsControl)) pluginId = string.Empty;
                var name = Text(Local("display_name_i18n"), 80);
                if (name.Length == 0) name = package;
                var tags = LocalTags();
                var requirements = entry.TryGetProperty("requires_dist", out var deps) &&
                    deps.ValueKind == JsonValueKind.Array && deps.GetArrayLength() <= 128 &&
                    deps.EnumerateArray().All(d => d.ValueKind == JsonValueKind.String && IsText(d.GetString(), 2048))
                    ? deps.EnumerateArray().Select(d => d.GetString()!.Trim()).ToArray()
                    : Array.Empty<string>();
                var dependencies = Text(string.Join("、", requirements.Take(20)), 500);
                var repository = UrlField(entry, "repository");
                var homepage = UrlField(entry, "homepage");
                var license = NormalizeLicense(Field(entry, "license"));
                var wheelUrl = UrlField(entry, "wheel_url");
                if (wheelUrl.Length == 0) wheelUrl = UrlField(entry, "download_url");
                var wheelHash = Field(entry, "wheel_sha256");
                if (wheelHash.Length == 0) wheelHash = Field(entry, "sha256");
                var requiresBackend = CompatRange(entry, "requires_backend");
                var requiresApi = CompatRange(entry, "requires_api");
                items.TryAdd(package, new MasListing(package, name, version,
                    Text(Local("description_i18n"), 1200), dependencies.Length == 0 ? "未声明" : dependencies,
                    license, Text(Field(entry, "author"), 80), repository, homepage, Category(tags), tags)
                {
                    FromUpstream = true, UpstreamPluginId = pluginId, UpstreamRequirements = requirements,
                    RequiresDist = requirements,
                    RequiresBackend = requiresBackend,
                    RequiresApi = requiresApi,
                    WheelUrl = wheelUrl,
                    WheelSha256 = IsSha256(wheelHash) ? wheelHash.ToLowerInvariant() : string.Empty,
                });
            }
            if (items.Count == 0) throw new InvalidDataException("目录中没有有效插件。");
            return Order(items.Values).ToArray();
        }
    }

    private static IEnumerable<MasListing> Order(IEnumerable<MasListing> items) => items
        .OrderBy(item => item.Category switch { "脚本" => 0, "模拟器" => 1, "服务" => 2, _ => 3 })
        .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase);

    private static void SaveCache(MasListing[] entries)
    {
        try
        {
            var directory = Path.GetDirectoryName(CachePath)!;
            Directory.CreateDirectory(directory);
            var array = new JsonArray();
            foreach (var entry in entries)
            {
                array.Add(new JsonObject
                {
                    ["package"] = entry.Package,
                    ["name"] = entry.Name,
                    ["version"] = entry.Version,
                    ["description"] = entry.Description,
                    ["dependencies"] = entry.Dependencies,
                    ["license"] = entry.License,
                    ["author"] = entry.Author,
                    ["repository"] = entry.Repository,
                    ["homepage"] = entry.Homepage,
                    ["category"] = entry.Category,
                    ["tags"] = entry.Tags,
                    ["fromUpstream"] = entry.FromUpstream,
                    ["upstreamPluginId"] = entry.UpstreamPluginId,
                    ["requires_dist"] = new JsonArray(entry.RequiresDist.Select(item => (JsonNode)JsonValue.Create(item)!).ToArray()),
                    ["requires_backend"] = entry.RequiresBackend,
                    ["requires_api"] = entry.RequiresApi,
                    ["wheel_url"] = entry.WheelUrl,
                    ["wheel_sha256"] = entry.WheelSha256,
                });
            }
            var payload = new JsonObject { ["schema"] = 2, ["entries"] = array }.ToJsonString();
            if (Encoding.UTF8.GetByteCount(payload) > Limit) return;
            var temp = CachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, payload);
                File.Move(temp, CachePath, overwrite: true);
            }
            finally
            {
                try { File.Delete(temp); }
                catch (IOException error) { FailureLog.Write("mas.catalog.cache-cleanup", error, level: FailureLog.Level.Info); }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.catalog.cache-write", error, level: FailureLog.Level.Info);
        }
    }

    internal sealed record UpstreamDecision(bool UpdateAvailable, string SdkState, string? InstalledVersion,
        string Channel, string InstalledComparison);

    /// <summary>
    /// One bounded read-only batch per market refresh. Results are presentation only;
    /// they never select an archive, grant permissions, or launch a task.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, UpstreamDecision>> ReadUpstreamDecisionsAsync(
        MasListing[] listings, CancellationToken cancellation)
    {
        var empty = new Dictionary<string, UpstreamDecision>(StringComparer.OrdinalIgnoreCase);
        if (!listings.Any(row => row.UpstreamPluginId.Length > 0)) return empty;
        try
        {
            await MasComponents.RefreshDisplayStatusesAsync().WaitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (cancellation.IsCancellationRequested)
        {
            FailureLog.Write("mas.catalog.upstream-status-cancelled", error, level: FailureLog.Level.Info);
            return empty;
        }
        var runtime = MasComponents.GetVerifiedDisplayRuntime();
        if (runtime is null) return empty;

        var rows = listings.Where(row => row.UpstreamPluginId.Length > 0)
            .Select(row =>
            {
                var installed = MasComponents.GetDisplayStatus(row.Package)?.Installed;
                return new
                {
                    package = row.Package,
                    id = row.UpstreamPluginId,
                    version = row.Version,
                    requiresDist = row.UpstreamRequirements,
                    installedPackage = installed?.Name,
                    installedId = installed?.PluginId,
                    installedVersion = installed?.Version,
                };
            }).ToArray();
        var request = JsonSerializer.Serialize(new { sdk = runtime.Sdk, rows });
        var response = await RunUpstreamBridgeAsync(runtime, request, cancellation).ConfigureAwait(false);
        if (response is null) return empty;
        try
        {
            using var document = JsonDocument.Parse(response);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return empty;
            foreach (var row in rows)
            {
                if (!document.RootElement.TryGetProperty(row.package, out var value) ||
                    value.ValueKind != JsonValueKind.Object) continue;
                var sdk = Field(value, "sdk");
                if (sdk is not ("match" or "mismatch" or "unknown")) continue;
                var channel = Field(value, "channel");
                var relation = Field(value, "installedComparison");
                var available = value.TryGetProperty("update", out var update) && update.ValueKind == JsonValueKind.True;
                empty[row.package] = new UpstreamDecision(available, sdk, row.installedVersion, channel, relation);
            }
        }
        catch (JsonException error)
        {
            FailureLog.Write("mas.catalog.upstream-evaluate", error, level: FailureLog.Level.Info);
        }
        return empty;
    }

    private static async Task<string?> RunUpstreamBridgeAsync(
        MasComponents.DisplayRuntime runtime, string request, CancellationToken cancellation)
    {
        if (Encoding.UTF8.GetByteCount(request) > Limit) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var python = Path.Combine(runtime.Root, "python.exe");
        var script = Path.Combine(runtime.Root, "yomori_upstream_catalog.py");
        if (!File.Exists(script)) return null; // Builds before this bridge report unknown.
        var start = new ProcessStartInfo(python)
        {
            WorkingDirectory = runtime.Root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[] { "-I", "-B", "-X", "utf8", script }) start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start };
        var launched = false;
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            if (!process.Start()) return null;
            launched = true;
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            // Drain but never persist interpreter output which can include machine-specific paths.
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.StandardInput.WriteAsync(request.AsMemory(), timeout.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var response = await output.ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            if (process.ExitCode != 0 || response.Length > Limit)
            {
                FailureLog.Write("mas.catalog.upstream-evaluate", level: FailureLog.Level.Info);
                return null;
            }
            return response;
        }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException or
                                              JsonException or OperationCanceledException)
        {
            if (!cancellation.IsCancellationRequested)
                FailureLog.Write("mas.catalog.upstream-evaluate", error, level: FailureLog.Level.Info);
            return null;
        }
        finally
        {
            if (launched && !process.HasExited)
            {
                try { process.Kill(); }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException)
                { FailureLog.Write("mas.catalog.upstream-cleanup", error, level: FailureLog.Level.Info); }
            }
        }
    }

    private static string Field(JsonElement node, string key) =>
        node.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? string.Empty).Trim() : string.Empty;

    private static string UrlField(JsonElement node, string key)
    {
        var value = Field(node, key);
        return IsHttpUrl(value) ? value : string.Empty;
    }

    private static string Text(string value, int max)
    {
        var builder = new StringBuilder(Math.Min(Math.Max(value.Length, 16), max));
        var space = false;
        foreach (var ch in value)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                if (space || builder.Length == 0) continue;
                space = true;
                builder.Append(' ');
            }
            else
            {
                space = false;
                builder.Append(ch);
            }
            if (builder.Length >= max) break;
        }
        return builder.ToString().Trim();
    }

    private static string NormalizeLicense(string value)
    {
        var text = Text(value, 4000);
        if (text.Length == 0) return string.Empty;
        var upper = text.ToUpperInvariant();
        if (upper.Contains("AFFERO")) return "AGPL-3.0-or-later";
        if (upper.Contains("LGPL") || upper.Contains("LESSER GENERAL PUBLIC")) return "LGPL";
        if (upper.Contains("APACHE")) return "Apache-2.0";
        if (upper.Contains("MIT LICENSE") || upper == "MIT") return "MIT";
        if (upper.Contains("GENERAL PUBLIC LICENSE")) return "GPL";
        return text.Length <= 60 ? text : "见项目页面";
    }

    private static string Category(string tags)
    {
        if (tags.Contains("模拟器", StringComparison.Ordinal) || tags.Contains("emulator", StringComparison.OrdinalIgnoreCase))
            return "模拟器";
        if (tags.Contains("服务", StringComparison.Ordinal) || tags.Contains("service", StringComparison.OrdinalIgnoreCase))
            return "服务";
        if (tags.Contains("脚本", StringComparison.Ordinal) || tags.Contains("适配", StringComparison.Ordinal) ||
            tags.Contains("专项", StringComparison.Ordinal) || tags.Contains("adapter", StringComparison.OrdinalIgnoreCase))
            return "脚本";
        return "工具";
    }

    private static string[] ReadStringList(JsonElement node, string key, int maxItems, int maxLength)
    {
        if (!node.TryGetProperty(key, out var value)) return Array.Empty<string>();
        var result = new List<string>();
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                var text = Text(item.GetString() ?? string.Empty, maxLength);
                if (text.Length > 0) result.Add(text);
                if (result.Count >= maxItems) break;
            }
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            foreach (var part in (value.GetString() ?? string.Empty).Split(','))
            {
                var text = Text(part, maxLength);
                if (text.Length > 0) result.Add(text);
                if (result.Count >= maxItems) break;
            }
        }
        return result.ToArray();
    }

    private static string CompatRange(JsonElement node, string key)
    {
        if (!node.TryGetProperty(key, out var value)) return string.Empty;
        if (value.ValueKind == JsonValueKind.String) return Text(value.GetString() ?? string.Empty, 200);
        if (value.ValueKind == JsonValueKind.Array)
            return Text(string.Join(",", value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => (item.GetString() ?? string.Empty).Trim()).Where(item => item.Length > 0)), 200);
        return string.Empty;
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    private static bool IsText(string? value, int max) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= max && value.All(ch => !char.IsControl(ch));

    private static bool IsPackage(string value) =>
        value.Length is > 0 and <= 160 &&
        (char.IsAsciiLetterOrDigit(value[0]) && char.IsAsciiLetterOrDigit(value[^1])) &&
        value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-');

    private static bool IsHttpUrl(string value) =>
        value.Length <= 400 && Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0;
}
