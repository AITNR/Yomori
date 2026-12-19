using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

internal static class MasComponents
{
    internal sealed record Asset(string Name, string Hash, long Bytes, string Entry)
    {
        internal string DirectoryPath => Path.Combine(Root, Name, Hash);
        internal bool Ready
        {
            get
            {
                try
                {
                    var marker = Path.Combine(DirectoryPath, ".ready");
                    return File.Exists(Path.Combine(DirectoryPath, Entry)) && File.Exists(marker) &&
                        new FileInfo(marker).Length == 64 && File.ReadAllText(marker) == Hash;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    FailureLog.Write("mas.check-marker", error);
                    return false;
                }
            }
        }
    }

    internal sealed record Package(
        string Name, string DisplayName, string Version, string Tag,
        Asset Runtime, Asset Plugin,
        string Module, string ScriptType, bool SupportsExecution,
        string License, string Source, string Repository, string[] Permissions,
        string RuntimeLicense, string RuntimeSource, string[] RuntimePermissions)
    {
        internal bool Ready => Runtime.Ready && Plugin.Ready;
        internal long MissingBytes => (Runtime.Ready ? 0 : Runtime.Bytes) + (Plugin.Ready ? 0 : Plugin.Bytes);
    }

    // Components are shared by local accounts. Keep executable files outside writable task directories.
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Yomori.Components", "MAS");
    private static readonly Lazy<JsonDocument?> Manifest = new(() =>
    {
        try
        {
            using var stream = typeof(MasComponents).Assembly.GetManifestResourceStream("Yomori.MasComponents");
            return stream == null ? null : JsonDocument.Parse(stream);
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.manifest", error);
            return null;
        }
    });

    internal static string SdkVersion
    {
        get
        {
            if (Manifest.Value is not { } doc || doc.RootElement.ValueKind != JsonValueKind.Object)
                return string.Empty;
            return ReadStringElement(doc.RootElement, "sdk");
        }
    }

    internal static IReadOnlyList<Package> All()
    {
        if (Manifest.Value is not { } doc || doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("plugins", out var plugins) || plugins.ValueKind != JsonValueKind.Object)
            return Array.Empty<Package>();
        var result = new List<Package>();
        foreach (var entry in plugins.EnumerateObject())
        {
            if (TryReadPackage(doc.RootElement, entry.Name, entry.Value, out var package))
                result.Add(package);
            else
                FailureLog.Write("mas.manifest.entry", level: FailureLog.Level.Warning);
        }
        return result;
    }

    internal static Package? Find(string name) => FindTarget(name) is { } target
        ? (target.Ready ? target : FindInstalled(name) ?? target)
        : null;

    /// <summary>本次构建清单中的目标版本；用于插件中心显示与安装更新。</summary>
    internal static Package? FindTarget(string name)
    {
        if (!IsName(name) || Manifest.Value is not { } doc || doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("plugins", out var plugins) ||
            !plugins.TryGetProperty(name, out var plugin))
            return null;
        return TryReadPackage(doc.RootElement, name, plugin, out var package) ? package : null;
    }

    private static Package? FindInstalled(string name)
    {
        try
        {
            var parent = Path.Combine(Root, name);
            if (!Directory.Exists(parent)) return null;
            foreach (var directory in Directory.EnumerateDirectories(parent)
                         .OrderByDescending(path => SafeWriteTime(Path.Combine(path, ".component.json"))))
            {
                var hash = Path.GetFileName(directory);
                if (!IsHash(hash)) continue;
                var marker = Path.Combine(directory, ".ready");
                var metadataPath = Path.Combine(directory, ".component.json");
                if (!File.Exists(marker) || !File.Exists(metadataPath)) continue;
                string markerText;
                try { markerText = File.ReadAllText(marker); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    FailureLog.Write("mas.find-installed.marker", error, level: FailureLog.Level.Info);
                    continue;
                }
                if (markerText != hash) continue;
                JsonObject? node;
                try { node = JsonNode.Parse(File.ReadAllText(metadataPath)) as JsonObject; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                {
                    FailureLog.Write("mas.find-installed.metadata", error, level: FailureLog.Level.Info);
                    continue;
                }
                if (node is null) continue;
                var version = ReadString(node, "version");
                var module = ReadString(node, "module");
                var scriptType = ReadString(node, "script_type");
                var entry = ReadString(node, "entry");
                var plugin = new Asset(name, hash, ReadLong(node, "bytes"), entry);
                var savedRuntimeHash = ReadString(node, "runtime_sha256");
                var savedRuntimeBytes = ReadLong(node, "runtime_bytes");
                if (!IsHash(savedRuntimeHash) || savedRuntimeBytes <= 0) continue;
                var runtime = new Asset("mas-runtime", savedRuntimeHash, savedRuntimeBytes, "python.exe");
                if (!runtime.Ready) continue;
                if (version.Length == 0 || !IsModule(module) || scriptType.Length == 0 ||
                    entry != Path.Combine("src", module, "__init__.py") || plugin.Bytes <= 0 || !plugin.Ready)
                    continue;
                var target = FindTarget(name);
                if (target is null) return null;
                if (module != target.Module || scriptType != target.ScriptType) continue;
                return new Package(name, ReadString(node, "display_name"), version, ReadString(node, "tag"),
                    runtime, plugin, module, scriptType, target.SupportsExecution && ReadBool(node, "supports_execution"),
                    ReadString(node, "license"), ReadString(node, "source"), ReadString(node, "repository"),
                    ReadStrings(node, "permissions"),
                    target.RuntimeLicense, target.RuntimeSource, target.RuntimePermissions);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            FailureLog.Write("mas.find-installed", error);
        }
        return null;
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
        if (!IsName(name) || plugin.ValueKind != JsonValueKind.Object) return false;
        if (!root.TryGetProperty("tag", out var tagElement) || tagElement.ValueKind != JsonValueKind.String)
            return false;
        var tag = tagElement.GetString()?.Trim() ?? string.Empty;
        if (tag.Length is 0 or > 120 || tag.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is '/' or '\\'))
            return false;
        if (!root.TryGetProperty("runtime", out var runtime) || runtime.ValueKind != JsonValueKind.Object)
            return false;
        var runtimeAsset = ReadAsset("mas-runtime", runtime, "python.exe");
        if (runtimeAsset is null) return false;
        var module = ReadStringElement(plugin, "module");
        var scriptType = ReadStringElement(plugin, "script_type");
        var version = ReadStringElement(plugin, "version");
        if (!IsModule(module) || !IsText(scriptType, 40) || !IsText(version, 80)) return false;
        var entry = Path.Combine("src", module, "__init__.py");
        var pluginAsset = ReadAsset(name, plugin, entry);
        if (pluginAsset is null) return false;
        var displayName = ReadStringElement(plugin, "display_name");
        if (!IsText(displayName, 80)) displayName = name;
        var license = ReadStringElement(plugin, "license");
        if (!IsText(license, 120)) return false;
        var source = ReadStringElement(plugin, "source");
        if (!IsText(source, 400) || !IsHttpUrl(source)) return false;
        var repository = ReadStringElement(plugin, "repository");
        if (repository.Length > 0 && !IsHttpUrl(repository)) repository = string.Empty;
        var permissions = ReadStringArray(plugin, "permissions");
        package = new Package(name, displayName, version, tag, runtimeAsset, pluginAsset, module, scriptType,
            ReadBoolElement(plugin, "supports_execution"), license, source, repository, permissions,
            ReadStringElement(runtime, "license"), ReadStringElement(runtime, "source"),
            ReadStringArray(runtime, "permissions"));
        return true;
    }

    private static Asset? ReadAsset(string name, JsonElement element, string entry)
    {
        var hash = ReadStringElement(element, "sha256");
        var bytes = ReadLongElement(element, "bytes");
        if (!IsHash(hash) || bytes <= 0 || bytes > 8L * 1024 * 1024 * 1024) return null;
        return new Asset(name, hash, bytes, entry);
    }

    internal static async Task InstallAsync(Package package, UpdateNetworkSettings network, IProgress<string> status, CancellationToken token)
    {
        if (FindTarget(package.Name) is not { } target || target.Plugin.Hash != package.Plugin.Hash)
            throw new InvalidDataException("组件清单与本次构建不一致");
        foreach (var asset in new[] { package.Runtime, package.Plugin })
        {
            if (asset.Ready) continue;
            token.ThrowIfCancellationRequested();
            var parent = Directory.CreateDirectory(Path.Combine(Root, asset.Name)).FullName;
            var temp = Path.Combine(parent, Guid.NewGuid().ToString("N"));
            var zip = temp + ".zip";
            try
            {
                var label = asset == package.Runtime ? "私有 Python 和 MAS SDK" : package.DisplayName;
                status.Report($"正在下载 {label}…");
                var progress = new Progress<double>(p => status.Report($"正在下载 {label} · {p:P0}"));
                var result = await UpdateService.DownloadAsync(
                    $"https://github.com/AITNR/Yomori/releases/download/{package.Tag}/{asset.Name}.zip", zip, network,
                    progress, token, TimeSpan.FromMinutes(30), asset.Hash, readIdleTimeout: TimeSpan.FromSeconds(90), mirrorDelivery: false);
                token.ThrowIfCancellationRequested();
                if (!result.Ok) throw new IOException(result.Message);
                if (new FileInfo(zip).Length != asset.Bytes) throw new InvalidDataException("组件文件大小不匹配");
                status.Report($"正在解压 {label}…");
                await Task.Run(() =>
                {
                    ZipFile.ExtractToDirectory(zip, temp);
                    token.ThrowIfCancellationRequested();
                    if (!File.Exists(Path.Combine(temp, asset.Entry))) throw new InvalidDataException("组件缺少入口文件");
                    if (!HasLicenseFile(temp)) throw new InvalidDataException("组件缺少许可文件");
                    if (asset == package.Plugin) WriteMetadata(temp, package);
                    File.WriteAllText(Path.Combine(temp, ".ready"), asset.Hash);
                    using var guard = new FileStream(Path.Combine(parent, asset.Hash + ".install"),
                        FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                    if (asset.Ready) return;
                    var previous = temp + ".previous";
                    if (Directory.Exists(asset.DirectoryPath)) Directory.Move(asset.DirectoryPath, previous);
                    try
                    {
                        Directory.Move(temp, asset.DirectoryPath);
                        if (!asset.Ready) throw new IOException("组件安装校验失败");
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        FailureLog.Write("mas.install.activate", error);
                        if (Directory.Exists(previous) && !Directory.Exists(asset.DirectoryPath))
                            Directory.Move(previous, asset.DirectoryPath);
                        throw;
                    }
                    if (Directory.Exists(previous))
                    {
                        try { Directory.Delete(previous, true); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            FailureLog.Write("mas.install.previous-in-use", error);
                        }
                    }
                }, token);
            }
            finally
            {
                try
                {
                    File.Delete(zip);
                    File.Delete(zip + ".part");
                    if (Directory.Exists(temp)) Directory.Delete(temp, true);
                }
                catch (Exception error) { FailureLog.Write("mas.cleanup", error); }
            }
        }
    }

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
        var metadata = new JsonObject
        {
            ["version"] = package.Version,
            ["tag"] = package.Tag,
            ["module"] = package.Module,
            ["script_type"] = package.ScriptType,
            ["supports_execution"] = package.SupportsExecution,
            ["display_name"] = package.DisplayName,
            ["license"] = package.License,
            ["source"] = package.Source,
            ["repository"] = package.Repository,
            ["entry"] = package.Plugin.Entry,
            ["bytes"] = package.Plugin.Bytes,
            ["runtime_sha256"] = package.Runtime.Hash,
            ["runtime_bytes"] = package.Runtime.Bytes,
            ["permissions"] = new JsonArray(package.Permissions.Select(item => (JsonNode)JsonValue.Create(item)!).ToArray()),
        };
        File.WriteAllText(Path.Combine(directory, ".component.json"), metadata.ToJsonString());
    }

    private static string ReadString(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : string.Empty;

    private static bool ReadBool(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue<bool>(out var result) && result;

    private static long ReadLong(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue<long>(out var result) ? result : 0;

    private static string[] ReadStrings(JsonObject node, string key) =>
        node[key] is JsonArray array
            ? array.OfType<JsonValue>().Select(item => item.TryGetValue<string>(out var text) ? text.Trim() : string.Empty)
                .Where(text => text.Length > 0).ToArray()
            : Array.Empty<string>();

    private static string ReadStringElement(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? (value.GetString() ?? string.Empty).Trim() : string.Empty;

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
            .Select(item => (item.GetString() ?? string.Empty).Trim()).Where(item => item.Length > 0).Take(8).ToArray();
    }

    private static bool IsName(string? name) =>
        name is { Length: > 0 and <= 80 } && name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.');

    private static bool IsHash(string? value) =>
        value is { Length: 64 } && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsModule(string? value) =>
        value is { Length: > 0 and <= 80 } && (char.IsAsciiLetter(value[0]) || value[0] == '_') &&
        value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');

    private static bool IsText(string? value, int max) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= max && value.All(ch => !char.IsControl(ch));

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0;
}
