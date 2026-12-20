using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yomori.Services;

/// <summary>
/// 将组件清单声明的服务插件整理为宿主与 Worker 固定的六字段帧，拒绝未经校验的路径、
/// 重复名称和超限配置；服务模块只能来自已安装的受信任组件。
/// </summary>
internal static class MasServicePlugins
{
    private const int MaxPlugins = 64;
    private const int MaxNameBytes = 128;
    private const int MaxConfigBytes = 512 * 1024;
    private const int MaxTotalConfigBytes = 4 * 1024 * 1024;
    private static readonly HashSet<string> AllowedFields = new(StringComparer.Ordinal)
    {
        "name", "module", "phase", "config", "plugin_package", "plugin_hash",
    };

    internal static JsonArray Normalize(JsonArray? source)
    {
        var result = new JsonArray();
        if (source is null) return result;
        if (source.Count > MaxPlugins) throw new InvalidDataException("MAS 服务插件数量过多");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var totalConfig = 0;
        foreach (var item in source)
        {
            if (item is not JsonObject entry) throw new InvalidDataException("MAS 服务插件条目无效");
            if (entry.Any(pair => !AllowedFields.Contains(pair.Key)))
                throw new InvalidDataException("MAS 服务插件字段无效");
            var name = Text(entry, "name");
            if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameBytes ||
                name.Any(char.IsControl) || !names.Add(name))
                throw new InvalidDataException("MAS 服务插件名称无效");
            var module = Text(entry, "module");
            if (!IsServiceModule(module)) throw new InvalidDataException("MAS 服务插件模块无效");
            var phase = entry.ContainsKey("phase") ? Text(entry, "phase") : "before";
            if (phase is not ("before" or "after"))
                throw new InvalidDataException("MAS 服务插件阶段无效");

            JsonNode? config = null;
            if (entry.TryGetPropertyValue("config", out var configNode) && configNode is not null)
            {
                if (configNode is not JsonObject)
                    throw new InvalidDataException("MAS 服务插件配置无效");
                byte[] bytes;
                try
                {
                    bytes = JsonSerializer.SerializeToUtf8Bytes(configNode);
                }
                catch (JsonException error)
                {
                    FailureLog.Write("mas.service-plugins.config-json", error, level: FailureLog.Level.Warning);
                    throw new InvalidDataException("MAS 服务插件配置无法序列化", error);
                }
                if (bytes.Length > MaxConfigBytes || (totalConfig += bytes.Length) > MaxTotalConfigBytes)
                    throw new InvalidDataException("MAS 服务插件配置过大");
                config = configNode.DeepClone();
            }

            if (!entry.ContainsKey("plugin_package") || !entry.ContainsKey("plugin_hash"))
                throw new InvalidDataException("MAS 服务插件组件元数据不完整");
            var package = Text(entry, "plugin_package");
            var hash = Text(entry, "plugin_hash");
            if (!IsPackage(package) || !IsHash(hash))
                throw new InvalidDataException("MAS 服务插件组件元数据无效");

            var normalized = new JsonObject
            {
                ["name"] = name,
                ["module"] = module,
                ["phase"] = phase,
                ["config"] = config,
                ["plugin_package"] = package,
                ["plugin_hash"] = hash,
            };
            result.Add(normalized);
        }
        return result;
    }

    private static string Text(JsonObject source, string name)
    {
        if (source[name] is JsonValue value && value.TryGetValue<string>(out var text) && text is not null)
            return text.Trim();
        throw new InvalidDataException("MAS 服务插件字段无效");
    }

    private static bool IsServiceModule(string value)
    {
        var separator = value.IndexOf(':');
        if (separator <= 0 || separator != value.LastIndexOf(':')) return false;
        var module = value[..separator];
        var type = value[(separator + 1)..];
        if (!IsIdentifier(type, 64)) return false;
        var parts = module.Split('.');
        return parts.Length is > 0 and <= 8 && parts.All(part => IsIdentifier(part, 64));
    }

    private static bool IsIdentifier(string value, int max)
    {
        if (value.Length is 0 or > 64 || value.Length > max) return false;
        if (!(char.IsAsciiLetter(value[0]) || value[0] == '_')) return false;
        foreach (var ch in value)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '_') return false;
        }
        return true;
    }

    private static bool IsPackage(string value)
    {
        const string prefix = "auto-mas-";
        if (!value.StartsWith(prefix, StringComparison.Ordinal) || value.Length <= prefix.Length ||
            value.Length > prefix.Length + 81)
            return false;
        var first = value[prefix.Length];
        if (!char.IsAsciiLetterLower(first) && !char.IsAsciiDigit(first)) return false;
        for (var index = prefix.Length + 1; index < value.Length; index++)
        {
            var ch = value[index];
            if (!char.IsAsciiLetterLower(ch) && !char.IsAsciiDigit(ch) && ch != '-') return false;
        }
        return true;
    }

    private static bool IsHash(string value) =>
        value.Length == 64 && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');
}
