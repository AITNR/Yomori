using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yomori.Services;

/// <summary>
/// 原版 MAS 执行器在加载插件后回报的配置模型描述。宿主持久化与回写只使用
/// 插件声明推导出的字段集合，不再为具体插件维护白名单。
/// </summary>
internal sealed class MasHostSchema
{
    internal sealed record WireSpec(string Wire, bool Nullable);

    private const int MaxSchemaBytes = 4 * 1024 * 1024;
    private const int MaxGroups = 96;
    private const int MaxFieldsPerGroup = 1024;
    private const int MaxTotalFields = 8192;
    private const int MaxFieldBytes = 64 * 1024;

    private static readonly HashSet<string> WireKinds = new(StringComparer.Ordinal)
    {
        "bool", "int", "number", "string", "array", "object", "any"
    };

    private readonly Dictionary<string, HashSet<string>> _projectScript;
    private readonly Dictionary<string, HashSet<string>> _projectUser;
    private readonly Dictionary<string, Dictionary<string, WireSpec>> _writeScript;
    private readonly Dictionary<string, Dictionary<string, WireSpec>> _writeUser;
    private readonly IReadOnlyList<(string Group, string Field)> _reservedUser;

    private MasHostSchema(
        string module,
        string scriptType,
        string pluginHash,
        bool usedSlots,
        (string Group, string Field)? scriptRoot,
        IReadOnlyList<(string Group, string Field)> elevationFields,
        IReadOnlyList<(string Group, string Field)> identityFields,
        Dictionary<string, HashSet<string>> projectScript,
        Dictionary<string, HashSet<string>> projectUser,
        Dictionary<string, Dictionary<string, WireSpec>> writeScript,
        Dictionary<string, Dictionary<string, WireSpec>> writeUser,
        IReadOnlyList<(string Group, string Field)> reservedUser)
    {
        Module = module;
        ScriptType = scriptType;
        PluginHash = pluginHash;
        UsedSlots = usedSlots;
        ScriptRoot = scriptRoot;
        ElevationFields = elevationFields;
        IdentityFields = identityFields;
        _projectScript = projectScript;
        _projectUser = projectUser;
        _writeScript = writeScript;
        _writeUser = writeUser;
        _reservedUser = reservedUser;
    }

    internal string Module { get; }
    internal string ScriptType { get; }
    internal string PluginHash { get; }
    internal bool UsedSlots { get; }
    internal (string Group, string Field)? ScriptRoot { get; }
    internal IReadOnlyList<(string Group, string Field)> ElevationFields { get; }
    internal IReadOnlyList<(string Group, string Field)> IdentityFields { get; }

    internal static bool IsName(string? value)
    {
        if (value is not { Length: > 0 and <= 96 }) return false;
        if (!(char.IsAsciiLetter(value[0]) || value[0] == '_')) return false;
        foreach (var ch in value)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '_') return false;
        }
        return true;
    }

    internal static MasHostSchema Parse(JsonObject frame, string expectedModule, string expectedScriptType, string expectedHash,
        IEnumerable<(string Group, string Field)>? reservedUserFields = null)
    {
        if (frame["schema"] is not JsonObject schema)
            throw new InvalidDataException("MAS 宿主配置描述缺失");
        if (JsonSerializer.SerializeToUtf8Bytes(schema).Length > MaxSchemaBytes)
            throw new InvalidDataException("MAS 宿主配置描述过大");
        if (schema["version"] is not JsonValue versionValue ||
            !versionValue.TryGetValue<int>(out var version) || version != 1)
            throw new InvalidDataException("MAS 宿主配置描述版本无效");

        var module = RequireString(schema, "module", 64);
        var scriptType = RequireString(schema, "script_type", 80);
        var pluginHash = RequireString(schema, "plugin_hash", 64);
        if (!string.Equals(module, expectedModule, StringComparison.Ordinal) ||
            !string.Equals(scriptType, expectedScriptType, StringComparison.Ordinal) ||
            !string.Equals(pluginHash, expectedHash, StringComparison.Ordinal))
            throw new InvalidDataException("MAS 宿主配置描述与组件不符");

        if (schema["capabilities"] is not JsonObject capabilities)
            throw new InvalidDataException("MAS 宿主能力描述缺失");
        var usedSlots = ReadBool(capabilities, "used_slots");
        var scriptRoot = ReadPathPair(schema["script_root"], required: false);
        var elevation = ReadPathPairs(schema["elevation_fields"], 16);
        var identity = ReadPathPairs(schema["identity_fields"], 16);

        if (schema["projection"] is not JsonObject projection ||
            schema["writeback"] is not JsonObject writeback)
            throw new InvalidDataException("MAS 宿主配置描述范围缺失");
        var projectScript = ReadFieldMap(projection["script"], "脚本投影");
        var projectUser = ReadFieldMap(projection["user"], "账号投影");
        var writeScript = ReadWriteMap(writeback["script"], "脚本回写");
        var writeUser = ReadWriteMap(writeback["user"], "账号回写");
        var reservedUser = new List<(string Group, string Field)>();
        if (reservedUserFields is not null)
        {
            foreach (var pair in reservedUserFields)
            {
                if (IsName(pair.Group) && IsName(pair.Field) && !reservedUser.Contains(pair))
                    reservedUser.Add(pair);
            }
        }

        return new MasHostSchema(module, scriptType, pluginHash, usedSlots, scriptRoot,
            elevation, identity, projectScript, projectUser, writeScript, writeUser, reservedUser);
    }

    internal static bool IsSensitiveName(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower.Contains("password") || lower.Contains("passwd") || lower.Contains("secret") ||
            lower.Contains("token") || lower.Contains("cookie") || lower.Contains("credential") ||
            lower.Contains("webhook") || lower.Contains("authorization") || lower == "id";
    }

    internal bool IsReservedUserField(string group, string field)
    {
        if (IsSensitiveName(field)) return true;
        foreach (var item in IdentityFields)
        {
            if (string.Equals(item.Group, group, StringComparison.Ordinal) &&
                string.Equals(item.Field, field, StringComparison.Ordinal))
                return true;
        }
        foreach (var item in _reservedUser)
        {
            if (string.Equals(item.Group, group, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.Field, field, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal bool AllowsWrite(string scope, string group, string field)
    {
        if (scope == "user" && IsReservedUserField(group, field)) return false;
        var map = scope == "script" ? _writeScript : _writeUser;
        return map.TryGetValue(group, out var fields) && fields.ContainsKey(field);
    }

    internal string? ValidateValue(string scope, string group, string field, JsonNode? value)
    {
        if (scope == "user" && IsReservedUserField(group, field))
            return "MAS 运行状态回写超出授权字段";
        var map = scope == "script" ? _writeScript : _writeUser;
        if (!map.TryGetValue(group, out var fields) || !fields.TryGetValue(field, out var spec))
            return "MAS 运行状态回写超出授权字段";
        return ValidateWire(spec, value);
    }

    private static string? ValidateWire(WireSpec spec, JsonNode? value)
    {
        if (value is null)
            return spec.Nullable ? null : "MAS 运行状态回写值不能为空";
        var kind = value.GetValueKind();
        var valid = spec.Wire switch
        {
            "bool" => kind is JsonValueKind.True or JsonValueKind.False,
            "int" => kind == JsonValueKind.Number && IsJsonInteger(value),
            "number" => kind == JsonValueKind.Number && IsJsonFiniteNumber(value),
            "string" => kind == JsonValueKind.String &&
                        value is JsonValue textValue && textValue.TryGetValue<string>(out var text) &&
                        text.Length <= MaxFieldBytes,
            "array" => kind == JsonValueKind.Array && value is JsonArray array && array.Count <= 4096,
            "object" => kind == JsonValueKind.Object && value is JsonObject obj && obj.Count <= 1024,
            "any" => kind != JsonValueKind.Undefined,
            _ => false
        };
        if (!valid) return "MAS 运行状态回写值类型无效";
        byte[] serialized;
        try
        {
            serialized = JsonSerializer.SerializeToUtf8Bytes(value);
        }
        catch (JsonException)
        {
            FailureLog.Write("mas.schema.serialize", level: FailureLog.Level.Warning);
            return "MAS 运行状态回写值无法序列化";
        }
        if (serialized.Length > MaxFieldBytes)
            return "MAS 运行状态回写字段过大";
        return null;
    }

    private static bool IsJsonInteger(JsonNode value)
    {
        var text = value.ToJsonString();
        return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);
    }

    private static bool IsJsonFiniteNumber(JsonNode value)
    {
        var text = value.ToJsonString();
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
               double.IsFinite(number);
    }

    internal JsonObject Project(JsonObject source, bool script)
    {
        var map = script ? _projectScript : _projectUser;
        var projected = new JsonObject();
        foreach (var (group, node) in source)
        {
            if (!map.TryGetValue(group, out var fields)) continue;
            if (node is JsonObject groupObject)
            {
                var kept = new JsonObject();
                foreach (var (name, value) in groupObject)
                {
                    if (fields.Contains(name))
                        kept[name] = value?.DeepClone();
                }
                projected[group] = kept;
            }
            else
            {
                projected[group] = node?.DeepClone();
            }
        }
        return projected;
    }

    internal JsonObject FilterState(JsonObject source, string scope)
    {
        var map = scope == "script" ? _writeScript : _writeUser;
        var filtered = new JsonObject();
        foreach (var (group, node) in source)
        {
            if (node is not JsonObject fields || !map.TryGetValue(group, out var allowed)) continue;
            JsonObject? kept = null;
            foreach (var (name, value) in fields)
            {
                if (!allowed.TryGetValue(name, out var spec) || ValidateWire(spec, value) is not null)
                    continue;
                if (scope == "user" && IsReservedUserField(group, name))
                    continue;
                kept ??= new JsonObject();
                kept[name] = value?.DeepClone();
            }
            if (kept is { Count: > 0 }) filtered[group] = kept;
        }
        return filtered;
    }

    private static string RequireString(JsonObject source, string name, int max)
    {
        if (source[name] is JsonValue value && value.TryGetValue<string>(out var text) &&
            text.Length is > 0 && text.Length <= max)
            return text;
        throw new InvalidDataException("MAS 宿主配置描述字段无效");
    }

    private static bool ReadBool(JsonObject source, string name)
    {
        if (source[name] is JsonValue value && value.TryGetValue<bool>(out var result))
            return result;
        throw new InvalidDataException("MAS 宿主能力描述无效");
    }

    private static (string Group, string Field)? ReadPathPair(JsonNode? node, bool required)
    {
        if (node is null)
        {
            if (required) throw new InvalidDataException("MAS 宿主路径描述缺失");
            return null;
        }
        if (node is not JsonObject obj) throw new InvalidDataException("MAS 宿主路径描述无效");
        if (obj["group"] is not JsonValue groupValue || !groupValue.TryGetValue<string>(out var group) ||
            !IsName(group) || obj["field"] is not JsonValue fieldValue ||
            !fieldValue.TryGetValue<string>(out var field) || !IsName(field))
            throw new InvalidDataException("MAS 宿主路径描述无效");
        return (group, field);
    }

    private static List<(string Group, string Field)> ReadPathPairs(JsonNode? node, int max)
    {
        var result = new List<(string Group, string Field)>();
        if (node is null) return result;
        if (node is not JsonArray array || array.Count > max)
            throw new InvalidDataException("MAS 宿主字段路径列表无效");
        foreach (var item in array)
        {
            var pair = ReadPathPair(item, required: true)
                ?? throw new InvalidDataException("MAS 宿主字段路径列表无效");
            if (!result.Contains(pair)) result.Add(pair);
        }
        return result;
    }

    private static Dictionary<string, HashSet<string>> ReadFieldMap(JsonNode? node, string label)
    {
        if (node is not JsonObject groups || groups.Count > MaxGroups)
            throw new InvalidDataException($"MAS {label}描述无效");
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var total = 0;
        foreach (var (group, fieldsNode) in groups)
        {
            if (!IsName(group) || fieldsNode is not JsonArray fields || fields.Count > MaxFieldsPerGroup)
                throw new InvalidDataException($"MAS {label}字段无效");
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in fields)
            {
                if (item is not JsonValue value || !value.TryGetValue<string>(out var field) || !IsName(field))
                    throw new InvalidDataException($"MAS {label}字段无效");
                if (++total > MaxTotalFields)
                    throw new InvalidDataException($"MAS {label}字段过多");
                set.Add(field);
            }
            result[group] = set;
        }
        return result;
    }

    private static Dictionary<string, Dictionary<string, WireSpec>> ReadWriteMap(JsonNode? node, string label)
    {
        if (node is not JsonObject groups || groups.Count > MaxGroups)
            throw new InvalidDataException($"MAS {label}描述无效");
        var result = new Dictionary<string, Dictionary<string, WireSpec>>(StringComparer.Ordinal);
        var total = 0;
        foreach (var (group, fieldsNode) in groups)
        {
            if (!IsName(group) || fieldsNode is not JsonObject fields || fields.Count > MaxFieldsPerGroup)
                throw new InvalidDataException($"MAS {label}字段无效");
            var map = new Dictionary<string, WireSpec>(StringComparer.Ordinal);
            foreach (var (field, specNode) in fields)
            {
                if (!IsName(field) || specNode is not JsonObject spec ||
                    spec["wire"] is not JsonValue wireValue ||
                    !wireValue.TryGetValue<string>(out var wire) || !WireKinds.Contains(wire))
                    throw new InvalidDataException($"MAS {label}字段类型无效");
                var nullable = spec["nullable"] is JsonValue nullableValue &&
                               nullableValue.TryGetValue<bool>(out var flag) && flag;
                if (++total > MaxTotalFields)
                    throw new InvalidDataException($"MAS {label}字段过多");
                map[field] = new WireSpec(wire, nullable);
            }
            result[group] = map;
        }
        return result;
    }
}
