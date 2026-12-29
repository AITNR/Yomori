using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Yomori.Modules.Extensions.ExtensionContract;

namespace Yomori.Modules.Extensions;

internal sealed record ExtensionDataPackRead(ExtensionManifest? Manifest, string? StableId, string? Failure);

/// <summary>只处理宿主显式提供的描述和有界清单，不访问扩展目录。</summary>
internal sealed class ExtensionManifestValidator
{
    private static readonly Regex Identifier = new(@"\A[a-z0-9]+(?:[._-][a-z0-9]+)*\z", RegexOptions.NonBacktracking);
    private readonly HashSet<string> _builtInIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Version _hostVersion;

    internal ExtensionManifestValidator(Version hostVersion, IEnumerable<ExtensionManifest> builtIns)
    {
        _hostVersion = new Version(hostVersion.Major, hostVersion.Minor, Math.Max(0, hostVersion.Build));
        foreach (var manifest in builtIns)
        {
            Require(manifest.Kind == ExtensionKind.BuiltIn, "内置目录只能登记内置扩展。");
            Validate(manifest);
            Require(_builtInIds.Add(manifest.Id), "内置扩展 ID 重复。");
        }
    }

    internal ExtensionManifest ReadDataPack(ReadOnlyMemory<byte> utf8, Action<string>? captureId = null, ExtensionTraceSink? trace = null)
    {
        Require(utf8.Length is > 0 and <= MaxManifestBytes, "扩展清单为空或超过大小限制。");
        return ReadJson<ExtensionManifest>(utf8, 4, "扩展清单", root =>
        {
            Require(root.ValueKind == JsonValueKind.Object, "扩展清单必须是对象。");
            CaptureIdentifier(root, captureId, trace);
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                Require(property.Name is "kind" or "id" or "packageVersion" or "contractMajor" or "minimumHostVersion"
                    or "requiredCapabilities" or "optionalCapabilities" or "resources", "扩展清单含有未允许的字段。");
                Require(fields.Add(property.Name), "扩展清单含有重复字段。");
            }

            Require(Text(root, "kind") == "data-pack", "磁盘清单只允许数据包。");
            if (!root.TryGetProperty("contractMajor", out var major) || major.ValueKind != JsonValueKind.Number ||
                !major.TryGetInt32(out var contractMajor)) throw new InvalidDataException("契约主版本必须是整数。");

            var manifest = new ExtensionManifest(ExtensionKind.DataPack, Text(root, "id"),
                ReadVersion(root, "packageVersion"), contractMajor, ReadVersion(root, "minimumHostVersion"),
                Strings(root, "requiredCapabilities", MaxCapabilities),
                Strings(root, "optionalCapabilities", MaxCapabilities, optional: true),
                Strings(root, "resources", MaxResources));
            return Validate(manifest);
        }, trace);
    }

    internal ExtensionDataPackRead ReadDataPackCandidate(ReadOnlyMemory<byte> utf8, ExtensionTraceSink? trace = null)
    {
        string? stableId = null;
        try
        {
            var manifest = ReadDataPack(utf8, id =>
            {
                if (IsIdentifier(id)) stableId = id;
            }, trace);
            return new(manifest, stableId, null);
        }
        catch (InvalidDataException error)
        {
            if (trace is not null)
                trace.Report(ExtensionTraceStage.ReadManifestCandidate);
            return new(null, stableId, error.Message);
        }
    }

    internal static ExtensionResource ReadResource(ExtensionManifest manifest, ReadOnlyMemory<byte> utf8, ExtensionTraceSink? trace = null)
    {
        Require(utf8.Length is > 0 and <= MaxResourceBytes, "扩展资源大小无效。");
        bool Has(string capability) => manifest.RequiredCapabilities.Contains(capability) ||
            manifest.OptionalCapabilities.Contains(capability);
        return ReadJson<ExtensionResource>(utf8, 3, "扩展资源", root =>
        {
            Require(root.ValueKind == JsonValueKind.Object, "扩展资源必须是 JSON 对象。");
            var aliases = ImmutableArray.CreateBuilder<string>();
            var fields = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                Require(seen.Add(property.Name), "扩展资源包含重复字段。");
                if (property.Name == "aliases" && Has("script.aliases") && property.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var alias in property.Value.EnumerateArray())
                    {
                        Require(aliases.Count + fields.Count < MaxEntriesPerResource, "扩展资源条目过多。");
                        aliases.Add(Label(alias));
                    }
                }
                else if (property.Name == "fields" && Has("script.fields") && property.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var field in property.Value.EnumerateObject())
                    {
                        Require(aliases.Count + fields.Count < MaxEntriesPerResource && IsIdentifier(field.Name) &&
                            !fields.ContainsKey(field.Name), "扩展资源字段名无效、重复或条目过多。");
                        fields.Add(field.Name, Label(field.Value));
                    }
                }
                else throw new InvalidDataException("扩展资源类型错误或使用了未声明的能力。");
            }
            Require(aliases.Count + fields.Count > 0, "扩展资源没有数据。");
            return new(aliases.ToImmutable(), fields.ToImmutable());
        }, trace);
    }

    // 字符串解码可能延迟到访问属性时才失败，读取和转换都必须在文档释放前完成。
    private static T ReadJson<T>(ReadOnlyMemory<byte> utf8, int maxDepth, string subject, Func<JsonElement, T> read, ExtensionTraceSink? trace)
    {
        try
        {
            using var document = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = maxDepth });
            return read(document.RootElement);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            if (trace is not null)
                trace.Report(ExtensionTraceStage.ReadJson);
            throw new InvalidDataException($"{subject}必须是有效的 UTF-8 JSON。", error);
        }
    }

    private static string Label(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 512 } label ||
            string.IsNullOrWhiteSpace(label) || label.Any(char.IsControl)) throw new InvalidDataException("扩展资源文本无效。");
        return label;
    }

    private static void CaptureIdentifier(JsonElement root, Action<string>? captureId, ExtensionTraceSink? trace)
    {
        if (captureId is null) return;
        try
        {
            string? stableId = null;
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name != "id") continue;
                if (stableId is not null || property.Value.ValueKind != JsonValueKind.String) return;
                stableId = property.Value.GetString();
            }
            if (stableId is not null && IsIdentifier(stableId)) captureId(stableId);
        }
        catch (InvalidOperationException)
        {
            if (trace is not null)
                trace.Report(ExtensionTraceStage.CaptureIdentifier);
            return;
        }
    }

    private ExtensionManifest Validate(ExtensionManifest manifest)
    {
        Require(IsIdentifier(manifest.Id), "扩展 ID 必须是稳定的小写标识符。");
        Require(manifest.ContractMajor == Major, "扩展契约主版本不兼容。");
        Require(manifest.PackageVersion is { Build: >= 0, Revision: -1 } &&
            manifest.MinimumHostVersion is { Build: >= 0, Revision: -1 }, "版本必须包含主、次和修订三个数字。");
        Require(manifest.MinimumHostVersion <= _hostVersion, "当前宿主版本低于扩展要求。");
        var dataPack = manifest.Kind == ExtensionKind.DataPack;
        Require(!dataPack || !_builtInIds.Contains(manifest.Id), "数据包不能覆盖内置扩展。");

        var required = manifest.RequiredCapabilities;
        var optional = manifest.OptionalCapabilities;
        Require(!required.IsDefault && !optional.IsDefault && required.Length + optional.Length is > 0 and <= MaxCapabilities,
            "扩展能力数量无效。");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in required.Concat(optional))
            Require(IsIdentifier(name) && names.Add(name), "扩展能力名无效或重复。");

        // 数据包只引用声明式元数据，日志解析器由宿主编译期提供。
        bool Supported(string name) => name is "script.aliases" or "script.fields" || (!dataPack && name == "log.adapter");
        Require(required.All(Supported), "扩展要求了宿主不支持的必需能力。");

        var resources = manifest.Resources;
        Require(!resources.IsDefault && resources.Length <= MaxResources && (!dataPack || resources.Length != 0),
            "扩展资源数量无效。");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in resources)
            Require(ExtensionPaths.IsResource(path) && paths.Add(path), "资源路径不安全、类型不支持或重复。");

        return manifest with { OptionalCapabilities = optional.Where(Supported).ToImmutableArray() };
    }

    internal static bool IsIdentifier(string value) => value is { Length: > 0 and <= 64 } && Identifier.IsMatch(value);

    private static string Text(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw new InvalidDataException($"扩展清单缺少文本字段 {key} 或字段类型无效。");

    private static Version ReadVersion(JsonElement root, string key)
    {
        var value = Text(root, key);
        if (!Version.TryParse(value, out var version) || version.ToString() != value)
            throw new InvalidDataException($"扩展清单的 {key} 版本格式无效。");
        return version;
    }

    private static ImmutableArray<string> Strings(JsonElement root, string key, int limit, bool optional = false)
    {
        if (!root.TryGetProperty(key, out var items) && optional) return [];
        Require(items.ValueKind == JsonValueKind.Array && items.GetArrayLength() <= limit, $"扩展清单的 {key} 数组无效或过长。");
        var result = ImmutableArray.CreateBuilder<string>(items.GetArrayLength());
        foreach (var item in items.EnumerateArray())
        {
            Require(item.ValueKind == JsonValueKind.String, $"扩展清单的 {key} 只能包含文本。");
            result.Add(item.GetString()!);
        }
        return result.MoveToImmutable();
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }
}
