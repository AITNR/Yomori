using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Yomori.Services;

/// <summary>Reads ProjectInterface data only. No agent, pipeline, pretask, plugin, URL or executable is opened.</summary>
internal sealed class ScriptProjectInterface
{
    private const int MaxDefinitions = 128;
    private const int MaxTotalBytes = 8 * 1024 * 1024;
    private const int MaaEndDefinitionBytes = 4 * 1024 * 1024;
    private bool _maaEndDeclared;
    private readonly bool _allowMaaEndDefinition;
    private static readonly string[] InterfacePaths =
    [
        "interface.json", "interface.jsonc", "assets/interface.json", "assets/interface.jsonc",
        "resource/interface.json", "resources/interface.json", "maafw/interface.json",
    ];

    private readonly Dictionary<string, string> _translations = new(StringComparer.Ordinal);
    private readonly HashSet<string> _duplicateOptions = new(StringComparer.Ordinal);
    private int _bytes;
    internal Dictionary<string, JsonElement> Options { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string> TaskLabels { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string[]> TaskOptions { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> GlobalOptions { get; } = new(StringComparer.Ordinal);
    internal List<ScriptDefinitionStamp> Definitions { get; } = [];
    internal string? Version { get; private set; }
    internal string? ProjectName { get; private set; }

    private ScriptProjectInterface(bool allowMaaEndDefinition) => _allowMaaEndDefinition = allowMaaEndDefinition;

    internal static ScriptProjectInterface? Load(string root, bool allowMaaEndDefinition = false)
    {
        var relative = InterfacePaths.FirstOrDefault(p => ScriptSettingFiles.Existing(root, p) is not null);
        if (relative is null) return null;
        var result = new ScriptProjectInterface(allowMaaEndDefinition);
        result.LoadFile(root, relative, Path.GetDirectoryName(relative) ?? "", new HashSet<string>(StringComparer.OrdinalIgnoreCase), true);
        foreach (var duplicate in result._duplicateOptions) result.Options.Remove(duplicate);
        return result;
    }

    private void LoadFile(string root, string relative, string home, HashSet<string> seen, bool main)
    {
        var key = relative.Replace('\\', '/');
        if (!seen.Add(key)) return;
        using var doc = Read(root, key);
        var obj = doc.RootElement;
        if (obj.ValueKind != JsonValueKind.Object) throw new InvalidDataException("脚本的 ProjectInterface 结构不受支持。");
        if (main)
        {
            Version = String(Pick(obj, "version"));
            ProjectName = String(Pick(obj, "name"));
            _maaEndDeclared = _allowMaaEndDefinition && ProjectName == "MaaEnd";
            var languages = Pick(obj, "languages");
            var language = new[]
            {
                CultureInfo.CurrentUICulture.Name.ToLowerInvariant().Replace('-', '_'), "zh_cn", "zh_tw", "en_us",
            }.Select(name => String(Pick(languages, name))).FirstOrDefault(s => s.Length > 0);
            if (language is not null)
            {
                var p = ImportPath(home, language);
                if (p is not null && ScriptSettingFiles.Existing(root, p) is not null)
                {
                    try
                    {
                        using var translation = Read(root, p);
                        if (translation.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var locale in translation.RootElement.EnumerateObject().Take(16000))
                                if (locale.Value.ValueKind == JsonValueKind.String) _translations[locale.Name] = locale.Value.GetString()!;
                        }
                    }
                    catch (JsonException)
                    {
                        FailureLog.Write("script-settings.translation-invalid", level: FailureLog.Level.Warning);
                        // Unsupported translations retain the stable, readable identifiers.
                    }
                }
            }
        }
        var tasks = Pick(obj, "task");
        if (tasks.ValueKind == JsonValueKind.Array)
        {
            foreach (var task in tasks.EnumerateArray().Take(8192))
                if (String(Pick(task, "name")) is { Length: > 0 } name)
                {
                    TaskLabels.TryAdd(name, Label(Pick(task, "label"), name));
                    TaskOptions.TryAdd(name, Strings(Pick(task, "option")).Take(256).ToArray());
                }
        }
        GlobalOptions.UnionWith(Strings(Pick(obj, "global_option")).Take(512));
        var options = Pick(obj, "option");
        if (options.ValueKind == JsonValueKind.Object)
        {
            foreach (var option in options.EnumerateObject().Take(8192))
            {
                if (Options.Count >= 16000) throw new InvalidDataException("脚本的选项定义超过安全读取上限。");
                // A duplicate definition might represent an incompatible override. Never guess its cases.
                if (!Options.TryAdd(option.Name, SettingsMetadata(option.Value))) _duplicateOptions.Add(option.Name);
            }
        }
        foreach (var import in Strings(Pick(obj, "import")).Take(MaxDefinitions))
        {
            var path = ImportPath(home, import);
            if (path is null) throw new InvalidDataException("脚本声明包含不受支持的导入路径。");
            LoadFile(root, path, home, seen, false);
        }
    }

    private JsonDocument Read(string root, string relative)
    {
        if (Definitions.Count >= MaxDefinitions || _bytes >= MaxTotalBytes) throw new InvalidDataException("脚本配置定义超过读取上限。");
        // MaaEnd v3.5 includes a 2.35 MB delivery-task definition. The general editable-file
        // limit stays 2 MiB; only a declared MaaEnd PI may read a larger imported definition.
        var perFile = _maaEndDeclared ? MaaEndDefinitionBytes : ScriptSettingDocument.MaxBytes;
        var raw = ScriptSettingFiles.Read(root, relative, Math.Min(MaxTotalBytes - _bytes, perFile));
        _bytes += raw.Length;
        Definitions.Add(new(relative, SHA256.HashData(raw), raw.Length));
        ReadOnlyMemory<byte> bytes = raw;
        if (raw.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) bytes = bytes[3..];
        return JsonDocument.Parse(bytes, ScriptSettingDocument.JsonOptions);
    }

    private static JsonElement SettingsMetadata(JsonElement option)
    {
        if (option.ValueKind != JsonValueKind.Object) return default;
        // Do not retain pipeline_override or other potentially large resource data after parsing.
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var key in new[] { "type", "label", "description" }) CopyString(option, copy, key, 1200);
        foreach (var key in new[] { "controller", "resource" })
            if (Pick(option, key).ValueKind != JsonValueKind.Undefined)
                copy[key] = Strings(Pick(option, key)).Take(256).ToArray();
        var defaults = Pick(option, "default_case");
        if (defaults.ValueKind == JsonValueKind.Array) copy["default_case"] = Strings(defaults).Take(180).ToArray();
        else CopyString(option, copy, "default_case", 256);
        foreach (var key in new[] { "min_count", "max_count" })
            if (Pick(option, key) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var count)) copy[key] = count;

        if (Pick(option, "cases") is { ValueKind: JsonValueKind.Array } cases && cases.GetArrayLength() <= 180)
            copy["cases"] = cases.EnumerateArray().Select(item =>
            {
                var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                CopyString(item, row, "name", 256);
                CopyString(item, row, "label", 320);
                var children = Pick(item, "option");
                if (children.ValueKind != JsonValueKind.Undefined)
                    row["option"] = Strings(children).Take(128).ToArray();
                return row;
            }).ToArray();

        foreach (var key in new[] { "inputs", "hotkeys" })
            if (Pick(option, key) is { ValueKind: JsonValueKind.Array } fields)
                copy[key] = fields.EnumerateArray().Take(48).Select(item =>
                {
                    var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var property in new[] { "name", "label", "description", "default", "pipeline_type", "verify" })
                        CopyString(item, row, property, property == "verify" ? 513 : 1200);
                    if (True(Pick(item, "password"))) row["password"] = true;
                    return row;
                }).ToArray();

        return JsonSerializer.SerializeToElement(copy);

        static void CopyString(JsonElement source, Dictionary<string, object?> destination, string name, int cap)
        {
            if (Pick(source, name).ValueKind != JsonValueKind.String) return;
            var text = String(Pick(source, name));
            destination[name] = text.Length > cap ? text[..cap] : text;
        }
    }

    private static string? ImportPath(string home, string target)
    {
        if (target.Length is 0 or > 260 || Path.IsPathRooted(target) || target.Contains(':')
            || Path.GetExtension(target).ToLowerInvariant() is not (".json" or ".jsonc")) return null;
        var items = target.Replace('\\', '/').Split('/').Where(x => x != ".").ToArray();
        if (items.Length == 0 || items.Any(item => item is "" or "..")) return null;
        return string.IsNullOrEmpty(home) ? string.Join("/", items) : Path.Combine(home, Path.Combine(items));
    }

    internal string Label(JsonElement text, string fallback, int max = 200)
    {
        var value = String(text);
        if (value.StartsWith('$')) value = _translations.GetValueOrDefault(value[1..], fallback);
        if (string.IsNullOrWhiteSpace(value)) value = fallback;
        // Plain text only: do not interpret markdown, hyperlinks, images, control glyphs or bidi markers.
        return string.Concat(value.EnumerateRunes().Take(max).Where(r => Rune.GetUnicodeCategory(r) is not
            (UnicodeCategory.Control or UnicodeCategory.Format)).Select(r => r.ToString())).Trim();
    }

    internal static bool Available(JsonElement definition, string controller, string resource)
    {
        var controllers = Strings(Pick(definition, "controller")).ToArray();
        var resources = Strings(Pick(definition, "resource")).ToArray();
        return (controllers.Length == 0 || controllers.Contains(controller, StringComparer.Ordinal))
            && (resources.Length == 0 || resources.Contains(resource, StringComparer.Ordinal));
    }

    internal static JsonElement Pick(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;
    internal static string String(JsonElement node) => node.ValueKind == JsonValueKind.String ? node.GetString() ?? "" : "";
    internal static int Integer(JsonElement node, int fallback) => node.ValueKind == JsonValueKind.Number && node.TryGetInt32(out var i) ? i : fallback;
    internal static bool True(JsonElement node) => node.ValueKind == JsonValueKind.True;
    internal static IEnumerable<string> Strings(JsonElement node) => node.ValueKind switch
    {
        JsonValueKind.Array => node.EnumerateArray().Select(String).Where(s => s.Length > 0),
        JsonValueKind.String => [node.GetString()!],
        _ => [],
    };

    internal static Func<string, bool>? Validator(JsonElement definition)
    {
        var format = String(Pick(definition, "pipeline_type"));
        var pattern = String(Pick(definition, "verify"));
        Regex? rule = null;
        if (pattern.Length > 0)
        {
            if (pattern.Length > 512) return _ => false;
            try { rule = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(30)); }
            catch (ArgumentException)
            {
                FailureLog.Write("script-settings.option-validator-invalid", level: FailureLog.Level.Warning);
                return _ => false;
            }
        }
        return pattern.Length == 0 && format is not ("int" or "float" or "double") ? null : value =>
        {
            try
            {
                return (format != "int" || long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    && (format is not ("float" or "double") ||
                        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number))
                    && (rule is null || rule.IsMatch(value));
            }
            catch (RegexMatchTimeoutException)
            {
                FailureLog.Write("script-settings.option-validation-timed-out", level: FailureLog.Level.Warning);
                return false;
            }
        };
    }
}
