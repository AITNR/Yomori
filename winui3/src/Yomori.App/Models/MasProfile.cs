// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Services;

namespace Yomori.Models;

/// <summary>
/// 插件声明中的一个可编辑配置项。旧清单没有字段表时，界面仍可按现有 JSON 自动发现为只读/通用编辑项。
/// </summary>
public sealed class MasConfigField
{
    public string Section { get; init; } = string.Empty;
    public string Group { get; init; } = string.Empty;
    public string Field { get; init; } = string.Empty;
    public string Kind { get; init; } = "string";
    public string Label { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string[] Options { get; init; } = Array.Empty<string>();
    public string ChineseLabel { get; init; } = string.Empty;
    public string ChineseDescription { get; init; } = string.Empty;
    public string ChineseGroupLabel { get; init; } = string.Empty;
    public IReadOnlyDictionary<string, string> ChineseOptionLabels { get; init; } =
        new Dictionary<string, string>();
    public bool Required { get; init; }
    public bool Secret { get; init; }

    public string Path => Group.Length > 0 && Field.Length > 0 ? $"{Group}.{Field}" : Field;
    public string DisplayLabel => Label.Length > 0 ? Label : Path;
    public bool HasOptions => Options.Length > 0;
}

/// <summary>
/// 插件声明驱动的配置字段定位。字段名来自受信组件清单中的真实插件声明，
/// 旧任务没有清单时回落原有 BetterGI / Okww / MAA 兼容布局。
/// </summary>
public sealed class MasEditorSchema
{
    public const int MaxFields = 1024;

    public string ScriptRootGroup { get; init; } = string.Empty;
    public string ScriptRootField { get; init; } = string.Empty;
    public string ScriptRootKind { get; init; } = string.Empty;
    public string ScriptNameGroup { get; init; } = string.Empty;
    public string ScriptNameField { get; init; } = string.Empty;
    public string AccountGroup { get; init; } = "info";
    public string AccountNameField { get; init; } = "name";
    public string AccountIdField { get; init; } = string.Empty;
    public string AccountPasswordField { get; init; } = string.Empty;
    public string AccountEnabledField { get; init; } = "enabled";
    public string AccountPlanField { get; init; } = string.Empty;
    public string AccountPlanFixed { get; init; } = string.Empty;
    public string PlanNameGroup { get; init; } = string.Empty;
    public string PlanNameField { get; init; } = string.Empty;
    public string AccountPlanJsonGroup { get; init; } = string.Empty;
    public string AccountPlanJsonField { get; init; } = string.Empty;
    public IReadOnlyList<MasConfigField> Fields { get; init; } = Array.Empty<MasConfigField>();

    public bool HasScriptRoot => ScriptRootGroup.Length > 0 && ScriptRootField.Length > 0;
    public bool ScriptRootIsFile => ScriptRootKind == "file";
    public bool HasScriptName => ScriptNameGroup.Length > 0 && ScriptNameField.Length > 0;
    public bool HasAccountId => AccountIdField.Length > 0;
    public bool HasAccountPassword => AccountPasswordField.Length > 0;
    public bool HasPlanMap => AccountPlanField.Length > 0 && AccountPlanFixed.Length > 0 &&
                              PlanNameGroup.Length > 0 && PlanNameField.Length > 0;
    public bool HasPlanJson => AccountPlanJsonGroup.Length > 0 && AccountPlanJsonField.Length > 0;
    public string ScriptRootPath => HasScriptRoot ? $"{ScriptRootGroup}.{ScriptRootField}" : string.Empty;
    public string ScriptNamePath => HasScriptName ? $"{ScriptNameGroup}.{ScriptNameField}" : string.Empty;
    public string AccountPath => AccountGroup.Length > 0 ? AccountGroup : "info";
    public string PlanPath =>
        HasPlanMap && PlanNameGroup.Length > 0 && PlanNameField.Length > 0
            ? $"{PlanNameGroup}.{PlanNameField}"
            : HasPlanJson
                ? $"{AccountPlanJsonGroup}.{AccountPlanJsonField}"
                : string.Empty;

    public static MasEditorSchema Generic() => new() { AccountIdField = "id" };

    public static MasEditorSchema Legacy(string scriptType) => scriptType switch
    {
        "BetterGI" => new MasEditorSchema
        {
            ScriptRootGroup = "Info",
            ScriptRootField = "RootPath",
            ScriptNameGroup = "Info",
            ScriptNameField = "Name",
            AccountGroup = "info",
            AccountNameField = "name",
            AccountIdField = "id",
            AccountPasswordField = "password",
            AccountEnabledField = "enabled",
            AccountPlanJsonGroup = "OneDragon",
            AccountPlanJsonField = "Plan",
        },
        "Okww" => new MasEditorSchema
        {
            ScriptRootGroup = "Info",
            ScriptRootField = "RootPath",
            ScriptNameGroup = "Info",
            ScriptNameField = "Name",
            AccountGroup = "info",
            AccountNameField = "name",
            AccountIdField = "id",
            AccountEnabledField = "enabled",
            AccountPlanField = "plan_mode",
            AccountPlanFixed = "Fixed",
            PlanNameGroup = "Info",
            PlanNameField = "Name",
        },
        "MAA" => new MasEditorSchema
        {
            ScriptRootGroup = "info",
            ScriptRootField = "path",
            ScriptNameGroup = "info",
            ScriptNameField = "name",
            AccountGroup = "info",
            AccountNameField = "name",
            AccountIdField = "id",
            AccountPasswordField = "password",
            AccountEnabledField = "enabled",
            AccountPlanField = "plan_id",
            AccountPlanFixed = "-",
            PlanNameGroup = "info",
            PlanNameField = "name",
        },
        "OkNte" => new MasEditorSchema
        {
            ScriptRootGroup = "Script",
            ScriptRootField = "ScriptPath",
            ScriptRootKind = "file",
            ScriptNameGroup = "Info",
            ScriptNameField = "Name",
            AccountGroup = "info",
            AccountNameField = "name",
            AccountIdField = "id",
            AccountPasswordField = "password",
            AccountEnabledField = "enabled",
            AccountPlanField = "plan_mode",
            AccountPlanFixed = "Fixed",
            PlanNameGroup = "Info",
            PlanNameField = "Name",
        },
        _ => Generic(),
    };

    public MasEditorSchema WithScriptRoot(string group, string field, string kind) => new()
    {
        ScriptRootGroup = group,
        ScriptRootField = field,
        ScriptRootKind = kind,
        ScriptNameGroup = ScriptNameGroup,
        ScriptNameField = ScriptNameField,
        AccountGroup = AccountGroup,
        AccountNameField = AccountNameField,
        AccountIdField = AccountIdField,
        AccountPasswordField = AccountPasswordField,
        AccountEnabledField = AccountEnabledField,
        AccountPlanField = AccountPlanField,
        AccountPlanFixed = AccountPlanFixed,
        PlanNameGroup = PlanNameGroup,
        PlanNameField = PlanNameField,
        AccountPlanJsonGroup = AccountPlanJsonGroup,
        AccountPlanJsonField = AccountPlanJsonField,
        Fields = Fields,
    };

    public static MasEditorSchema? Parse(JsonObject? node)
    {
        if (node is null) return null;
        var source = node;
        string Text(string key)
        {
            if (source[key] is JsonValue value && value.TryGetValue<string>(out var text))
                return text.Trim();
            return string.Empty;
        }

        var scriptRootGroup = Text("script_root_group");
        var scriptRootField = Text("script_root_field");
        var scriptRootKind = Text("script_root_kind");
        if (scriptRootGroup.Length > 0 && scriptRootField.Length > 0)
        {
            if (scriptRootKind.Length == 0) scriptRootKind = "dir";
            if (scriptRootKind is not ("dir" or "file")) return null;
        }
        else
        {
            scriptRootKind = string.Empty;
        }
        var schema = new MasEditorSchema
        {
            ScriptRootGroup = scriptRootGroup,
            ScriptRootField = scriptRootField,
            ScriptRootKind = scriptRootKind,
            ScriptNameGroup = Text("script_name_group"),
            ScriptNameField = Text("script_name_field"),
            AccountGroup = Text("account_group"),
            AccountNameField = Text("account_name_field"),
            AccountIdField = Text("account_id_field"),
            AccountPasswordField = Text("account_password_field"),
            AccountEnabledField = Text("account_enabled_field"),
            AccountPlanField = Text("account_plan_field"),
            AccountPlanFixed = Text("account_plan_fixed"),
            PlanNameGroup = Text("plan_name_group"),
            PlanNameField = Text("plan_name_field"),
            AccountPlanJsonGroup = Text("account_plan_json_group"),
            AccountPlanJsonField = Text("account_plan_json_field"),
            Fields = ParseFields(source),
        };
        if (schema.AccountGroup.Length == 0 || schema.AccountNameField.Length == 0 ||
            schema.AccountEnabledField.Length == 0)
            return null;
        foreach (var value in new[]
                 {
                     schema.ScriptRootGroup, schema.ScriptRootField, schema.ScriptNameGroup, schema.ScriptNameField,
                     schema.AccountGroup, schema.AccountNameField, schema.AccountIdField,
                     schema.AccountPasswordField, schema.AccountEnabledField, schema.AccountPlanField,
                     schema.PlanNameGroup, schema.PlanNameField, schema.AccountPlanJsonGroup,
                     schema.AccountPlanJsonField,
                 })
        {
            if (value.Length > 0 && !IsFieldName(value)) return null;
        }
        if (schema.AccountPlanFixed.Length > 40 ||
            schema.AccountPlanFixed.Any(ch => char.IsControl(ch)))
            return null;
        foreach (var (left, right) in new[]
                 {
                     (schema.ScriptRootGroup, schema.ScriptRootField),
                     (schema.ScriptNameGroup, schema.ScriptNameField),
                     (schema.AccountPlanField, schema.AccountPlanFixed),
                     (schema.PlanNameGroup, schema.PlanNameField),
                     (schema.AccountPlanJsonGroup, schema.AccountPlanJsonField),
                 })
        {
            if ((left.Length > 0) != (right.Length > 0)) return null;
        }
        return schema;
    }

    private static IReadOnlyList<MasConfigField> ParseFields(JsonObject source)
    {
        var result = new List<MasConfigField>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string section, string group, string field, JsonObject? item)
        {
            if (!IsFieldName(group) || !IsFieldName(field)) return;
            var key = $"{section}.{group}.{field}";
            if (!seen.Add(key)) return;
            if (result.Count >= MaxFields)
                throw new InvalidOperationException($"MAS 插件声明字段超过 {MaxFields} 项。");
            var kind = item is null ? string.Empty : FirstText(item, "kind", "type").ToLowerInvariant();
            var secret = item?["secret"] is JsonValue secretValue &&
                         secretValue.TryGetValue<bool>(out var markedSecret) && markedSecret;
            kind = NormalizeFieldKind(kind, secret, field);
            if (kind == "secret") secret = true;
            var label = item is null ? string.Empty : FirstText(item, "label", "title");
            var description = item is null ? string.Empty : FirstText(item, "description", "help");
            var required = item?["required"] is JsonValue requiredValue &&
                           requiredValue.TryGetValue<bool>(out var markedRequired) && markedRequired;
            var options = item is null ? Array.Empty<string>() : ReadFieldOptions(item);
            var chineseLabel = ReadChineseLocalization(item, "label_i18n", 80, allowLineBreaks: false);
            var chineseDescription = ReadChineseLocalization(
                item, "description_i18n", 240, allowLineBreaks: true);
            var chineseGroupLabel = ReadChineseLocalization(
                item, "group_label_i18n", 80, allowLineBreaks: false);
            var chineseOptionLabels = ReadChineseOptionLabels(item, options);
            result.Add(new MasConfigField
            {
                Section = section,
                Group = group,
                Field = field,
                Kind = kind,
                Label = label.Length <= 80 ? label : label[..80],
                Description = description.Length <= 240 ? description : description[..240],
                Options = options,
                ChineseLabel = chineseLabel,
                ChineseDescription = chineseDescription,
                ChineseGroupLabel = chineseGroupLabel,
                ChineseOptionLabels = chineseOptionLabels,
                Required = required,
                Secret = secret,
            });
        }

        void AddNode(string section, JsonNode? node)
        {
            if (node is JsonObject item)
            {
                var group = FirstText(item, "group", "group_name");
                var field = FirstText(item, "field", "field_name", "name");
                var path = FirstText(item, "path");
                if ((group.Length == 0 || field.Length == 0) && path.Length > 0)
                {
                    var separator = path.IndexOf('.');
                    if (separator > 0 && separator == path.LastIndexOf('.'))
                    {
                        group = path[..separator].Trim();
                        field = path[(separator + 1)..].Trim();
                    }
                }
                if (group.Length > 0 && field.Length > 0) Add(section, group, field, item);
                return;
            }
            if (node is JsonValue value && value.TryGetValue<string>(out var text))
            {
                var trimmed = text.Trim();
                var separator = trimmed.IndexOf('.');
                if (separator > 0 && separator == trimmed.LastIndexOf('.'))
                    Add(section, trimmed[..separator].Trim(), trimmed[(separator + 1)..].Trim(), null);
            }
        }

        void AddList(string key, string section)
        {
            if (source[key] is not JsonArray array) return;
            foreach (var item in array) AddNode(section, item);
        }

        AddList("script_fields", "script");
        AddList("account_fields", "account");
        AddList("plan_fields", "plan");
        if (source["fields"] is JsonArray fields)
        {
            foreach (var item in fields)
            {
                if (item is not JsonObject entry) continue;
                var section = FirstText(entry, "section", "scope").ToLowerInvariant();
                if (section is "user" or "users") section = "account";
                if (section is "script" or "account" or "plan") AddNode(section, entry);
            }
        }
        return result;
    }

    private static string FirstText(JsonObject node, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (node[key] is JsonValue value && value.TryGetValue<string>(out var text))
            {
                text = text.Trim();
                if (text.Length > 0) return text;
            }
        }
        return string.Empty;
    }

    private static string NormalizeFieldKind(string kind, bool secret, string field)
    {
        if (secret || kind is "secret" or "password" or "password") return "secret";
        var normalized = kind switch
        {
            "bool" or "boolean" or "switch" => "bool",
            "int" or "integer" or "integer32" or "integer64" => "int",
            "float" or "double" or "number" or "decimal" => "number",
            "enum" or "select" or "choice" => "enum",
            "path" or "directory" or "folder" or "file" => "path",
            "json" or "object" or "array" or "list" => "json",
            _ => IsSensitiveFieldName(field) ? "secret" : "string",
        };
        return normalized;
    }

    private static string[] ReadFieldOptions(JsonObject item)
    {
        JsonArray? array = item["options"] as JsonArray ?? item["choices"] as JsonArray;
        if (array is null) return Array.Empty<string>();
        return array.OfType<JsonValue>()
            .Select(value => value.TryGetValue<string>(out var text) ? text.Trim() : string.Empty)
            .Where(text => text.Length is > 0 and <= 120)
            .Distinct(StringComparer.Ordinal)
            .Take(32)
            .ToArray();
    }

    private static string ReadChineseLocalization(
        JsonObject? item, string key, int limit, bool allowLineBreaks)
    {
        if (item?[key] is not JsonObject localizations) return string.Empty;
        foreach (var (language, node) in localizations)
        {
            if (!IsChineseLanguage(language)) continue;
            if (node is not JsonValue value ||
                !value.TryGetValue<string>(out var text) ||
                !IsValidLocalizedText(text, limit, allowLineBreaks))
                continue;
            return text.Trim();
        }
        return string.Empty;
    }

    private static IReadOnlyDictionary<string, string> ReadChineseOptionLabels(
        JsonObject? item, IReadOnlyList<string> options)
    {
        if (options.Count == 0 || item?["option_labels"] is not JsonObject translations)
            return new Dictionary<string, string>();
        var optionSet = options.ToHashSet(StringComparer.Ordinal);
        foreach (var (language, node) in translations)
        {
            if (!IsChineseLanguage(language) || node is not JsonObject chinese) continue;
            var candidate = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (rawValue, labelNode) in chinese)
            {
                if (candidate.Count >= 32 || !optionSet.Contains(rawValue) ||
                    rawValue.Length is 0 or > 120 ||
                    labelNode is not JsonValue value ||
                    !value.TryGetValue<string>(out var label) ||
                    !IsValidLocalizedText(label, 120, allowLineBreaks: false))
                    continue;
                candidate[rawValue] = label.Trim();
            }
            if (candidate.Count > 0) return candidate;
        }
        return new Dictionary<string, string>();
    }

    private static bool IsChineseLanguage(string language) =>
        string.Equals(language, "zh-CN", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(language, "zh_CN", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidLocalizedText(string? text, int limit, bool allowLineBreaks)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (trimmed.Length > limit) return false;
        foreach (var character in trimmed)
        {
            if (character is '\n' or '\r' or '\t')
            {
                if (!allowLineBreaks) return false;
                continue;
            }
            if (char.IsControl(character)) return false;
        }
        return true;
    }

    internal static bool IsSensitiveFieldName(string field)
    {
        var lower = field.ToLowerInvariant();
        return lower.Contains("password", StringComparison.Ordinal) ||
               lower.Contains("pwd", StringComparison.Ordinal) ||
               lower.Contains("passwd", StringComparison.Ordinal) ||
               lower.Contains("secret", StringComparison.Ordinal) ||
               lower.Contains("token", StringComparison.Ordinal) ||
               lower.Contains("cookie", StringComparison.Ordinal) ||
               lower.Contains("credential", StringComparison.Ordinal) ||
               lower.Contains("authorization", StringComparison.Ordinal) ||
               lower.Contains("密码", StringComparison.Ordinal) ||
               lower.Contains("密钥", StringComparison.Ordinal) ||
               lower.Contains("令牌", StringComparison.Ordinal) ||
               lower.Contains("凭据", StringComparison.Ordinal);
    }

    internal JsonObject ToJsonObject()
    {
        if (Fields.Count > MaxFields)
            throw new InvalidOperationException($"MAS 插件声明字段超过 {MaxFields} 项。");
        static JsonNode? Node(string value) => value.Length > 0 ? (JsonNode?)JsonValue.Create(value) : null;
        var editor = new JsonObject
        {
            ["script_root_group"] = Node(ScriptRootGroup),
            ["script_root_field"] = Node(ScriptRootField),
            ["script_root_kind"] = Node(ScriptRootKind),
            ["script_name_group"] = Node(ScriptNameGroup),
            ["script_name_field"] = Node(ScriptNameField),
            ["account_group"] = Node(AccountGroup),
            ["account_name_field"] = Node(AccountNameField),
            ["account_id_field"] = Node(AccountIdField),
            ["account_password_field"] = Node(AccountPasswordField),
            ["account_enabled_field"] = Node(AccountEnabledField),
            ["account_plan_field"] = Node(AccountPlanField),
            ["account_plan_fixed"] = Node(AccountPlanFixed),
            ["plan_name_group"] = Node(PlanNameGroup),
            ["plan_name_field"] = Node(PlanNameField),
            ["account_plan_json_group"] = Node(AccountPlanJsonGroup),
            ["account_plan_json_field"] = Node(AccountPlanJsonField),
        };
        if (Fields.Count > 0)
        {
            var fields = new JsonArray();
            foreach (var field in Fields)
            {
                var item = new JsonObject
                {
                    ["section"] = field.Section,
                    ["group"] = field.Group,
                    ["field"] = field.Field,
                    ["kind"] = field.Kind,
                };
                if (field.Label.Length > 0) item["label"] = field.Label;
                if (field.Description.Length > 0) item["description"] = field.Description;
                AddChineseLocalization(item, "label_i18n", field.ChineseLabel);
                AddChineseLocalization(item, "description_i18n", field.ChineseDescription);
                AddChineseLocalization(item, "group_label_i18n", field.ChineseGroupLabel);
                if (field.ChineseOptionLabels.Count > 0)
                {
                    var labels = new JsonObject();
                    foreach (var (rawValue, label) in field.ChineseOptionLabels)
                    {
                        if (label.Length > 0 && field.Options.Contains(rawValue, StringComparer.Ordinal))
                            labels[rawValue] = label;
                    }
                    if (labels.Count > 0)
                        item["option_labels"] = new JsonObject { ["zh-CN"] = labels };
                }
                if (field.Options.Length > 0)
                {
                    item["options"] = new JsonArray(field.Options
                        .Select(option => (JsonNode)JsonValue.Create(option)!).ToArray());
                }
                if (field.Required) item["required"] = true;
                if (field.Secret) item["secret"] = true;
                fields.Add(item);
            }
            editor["fields"] = fields;
        }
        return editor;
    }

    private static void AddChineseLocalization(JsonObject item, string key, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        item[key] = new JsonObject { ["zh-CN"] = value.Trim() };
    }

    internal static bool IsFieldName(string value)
    {
        if (value.Length is 0 or > 64) return false;
        if (!char.IsAsciiLetter(value[0]) && value[0] != '_') return false;
        return value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');
    }
}

/// <summary>
/// MAS 任务的私有配置体：<c>{ "script": {...}, "users": {...}, "user": {...}, "plans": {...} }</c>。
/// <c>users</c> 是完整账号映射，<c>user</c> 是当前账号的兼容镜像；落盘时由
/// <see cref="TaskConfig.MasProfileJson"/> 整体经 DPAPI 加密，界面只在用户主动编辑时解密，
/// 日志与摘要绝不包含账号 ID、密码、令牌或配置正文。
/// </summary>
public sealed class MasProfile
{
    public const int MaxBytes = 1024 * 1024;
    public const int MaxAccounts = 32;
    public const string LegacyFileName = "yomori-mas.json";

    private JsonObject _script;
    private JsonObject _plans;
    private readonly JsonObject _users;
    private readonly JsonObject _extraRoot;
    private readonly MasEditorSchema _schema;
    private JsonObject _user;
    private string _selectedAccountId;

    // Bound by the WinUI component manifest. Test and legacy hosts fall back to legacy layouts.
    internal static Func<string, (string ScriptType, MasEditorSchema Schema)?>? PluginSchemaResolver { get; set; }
    internal static Func<string?, string?, (string ScriptType, MasEditorSchema Schema)?>? PluginSchemaResolverWithHash { get; set; }

    internal static (string ScriptType, MasEditorSchema Schema)? ResolvePluginSchema(string? plugin,
        string? communityHash) =>
        PluginSchemaResolverWithHash is { } withHash
            ? withHash(plugin, communityHash)
            : PluginSchemaResolver?.Invoke(plugin ?? string.Empty);

    private MasProfile(string scriptType, JsonObject script, JsonObject plans, JsonObject users,
        string? selectedAccountId, JsonObject? extraRoot, MasEditorSchema? schema)
    {
        ScriptType = scriptType;
        _script = script;
        _plans = plans;
        _users = users;
        _extraRoot = extraRoot ?? new JsonObject();
        _schema = NormalizeSchema(scriptType, schema);
        if (_users.Count == 0)
        {
            _selectedAccountId = string.Empty;
            _user = new JsonObject();
            return;
        }

        _selectedAccountId = selectedAccountId is not null &&
                             _users.TryGetPropertyValue(selectedAccountId, out var selected) &&
                             selected is JsonObject
            ? selectedAccountId
            : _users.First().Key;
        _user = (JsonObject)_users[_selectedAccountId]!;
    }

    public string ScriptType { get; }

    public JsonObject Script => _script;
    public JsonObject User => _user;
    public JsonObject Plans => _plans;
    public MasEditorSchema Schema => _schema;
    public IReadOnlyList<MasConfigField> AvailableScriptFields => DiscoverFields("script");
    public IReadOnlyList<MasConfigField> AvailableAccountFields => DiscoverFields("account");

    public IReadOnlyList<MasConfigField> AvailablePlanFields(string uid)
    {
        if (string.IsNullOrEmpty(uid) || !_plans.TryGetPropertyValue(uid, out var node) ||
            node is not JsonObject plan) return Array.Empty<MasConfigField>();
        var result = new List<MasConfigField>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(MasConfigField field)
        {
            if (!MasEditorSchema.IsFieldName(field.Group) ||
                !MasEditorSchema.IsFieldName(field.Field) ||
                IsManagedConfigField("plan", field.Group, field.Field)) return;
            if (!seen.Add($"{field.Group}.{field.Field}")) return;
            if (result.Count >= MasEditorSchema.MaxFields)
                throw new InvalidDataException($"MAS 计划配置字段超过 {MasEditorSchema.MaxFields} 项。");
            result.Add(field);
        }

        foreach (var declared in _schema.Fields)
        {
            if (declared.Section == "plan") Add(declared);
        }
        foreach (var (groupName, groupNode) in plan)
        {
            if (groupNode is not JsonObject group) continue;
            foreach (var (fieldName, value) in group)
            {
                if (value is null) continue;
                var kind = FieldKind(value, fieldName);
                Add(new MasConfigField
                {
                    Section = "plan",
                    Group = groupName,
                    Field = fieldName,
                    Kind = kind,
                    Secret = kind == "secret",
                });
            }
        }
        return result;
    }

    public string ScriptName
    {
        get
        {
            if (!_schema.HasScriptName) return string.Empty;
            return _script[_schema.ScriptNameGroup] is JsonObject group &&
                   TryString(group[_schema.ScriptNameField], out var value)
                ? value
                : string.Empty;
        }
        set
        {
            if (!_schema.HasScriptName) return;
            var group = EnsureObject(_script, _schema.ScriptNameGroup);
            group[_schema.ScriptNameField] = (value ?? string.Empty).Trim();
        }
    }

    public string ScriptRootValue
    {
        get
        {
            if (!_schema.HasScriptRoot) return string.Empty;
            return _script[_schema.ScriptRootGroup] is JsonObject group &&
                   TryString(group[_schema.ScriptRootField], out var value)
                ? value
                : string.Empty;
        }
    }

    public JsonNode? GetConfigValue(string section, string group, string field)
    {
        if (!MasEditorSchema.IsFieldName(group) || !MasEditorSchema.IsFieldName(field))
            throw new InvalidDataException("MAS 配置字段名无效。");
        JsonObject root = section switch
        {
            "script" => _script,
            "account" => _user,
            _ => throw new InvalidDataException("MAS 配置字段分组无效。"),
        };
        if (root[group] is not JsonObject container ||
            !container.TryGetPropertyValue(field, out var value)) return null;
        return value?.DeepClone();
    }

    public void SetConfigValue(string section, string group, string field, JsonNode? value)
    {
        if (!MasEditorSchema.IsFieldName(group) || !MasEditorSchema.IsFieldName(field))
            throw new InvalidDataException("MAS 配置字段名无效。");
        JsonObject root = section switch
        {
            "script" => _script,
            "account" => EnsureCurrentUser(),
            _ => throw new InvalidDataException("MAS 配置字段分组无效。"),
        };
        if (value is null)
        {
            if (root[group] is JsonObject existing) existing.Remove(field);
            return;
        }
        EnsureObject(root, group)[field] = value.DeepClone();
    }

    public JsonNode? GetPlanConfigValue(string uid, string group, string field)
    {
        if (!MasEditorSchema.IsFieldName(group) || !MasEditorSchema.IsFieldName(field))
            throw new InvalidDataException("MAS 计划配置字段名无效。");
        var plan = GetPlanObject(uid);
        if (plan[group] is not JsonObject container ||
            !container.TryGetPropertyValue(field, out var value)) return null;
        return value?.DeepClone();
    }

    public void SetPlanConfigValue(string uid, string group, string field, JsonNode? value)
    {
        if (!MasEditorSchema.IsFieldName(group) || !MasEditorSchema.IsFieldName(field))
            throw new InvalidDataException("MAS 计划配置字段名无效。");
        var plan = GetPlanObject(uid);
        if (value is null)
        {
            if (plan[group] is JsonObject existing) existing.Remove(field);
            return;
        }
        EnsureObject(plan, group)[field] = value.DeepClone();
    }

    public static MasProfile Empty(string scriptType, MasEditorSchema? schema = null) =>
        new(scriptType, new JsonObject(), new JsonObject(), new JsonObject(), null, null, schema);

    public static MasProfile CreateDefault(string scriptType, string? rootPath, string? name = null,
        MasEditorSchema? schema = null)
    {
        var resolved = NormalizeSchema(scriptType, schema);
        var users = new JsonObject();
        var uid = NewAccountUid(users);
        users[uid] = DefaultUser(scriptType, resolved);
        return new MasProfile(scriptType, DefaultScript(scriptType, resolved, rootPath, name),
            new JsonObject(), users, uid, null, resolved);
    }

    public static MasProfile Parse(string? json, string scriptType, MasEditorSchema? schema = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty(scriptType, schema);
        var root = ParseObject(json, "MAS 配置不是有效的 JSON 对象。");
        var script = Section(root, "script");
        var plans = Section(root, "plans");
        var extraRoot = new JsonObject();
        foreach (var (key, value) in root)
        {
            if (key is "script" or "user" or "users" or "plans") continue;
            extraRoot[key] = value?.DeepClone();
        }

        JsonObject? legacyUser = null;
        if (root["user"] is JsonObject legacy)
            legacyUser = (JsonObject)legacy.DeepClone();
        else if (root["user"] is not null)
            throw new InvalidDataException("MAS 配置的 user 字段必须是 JSON 对象。");

        var users = new JsonObject();
        if (root["users"] is { } usersNode)
        {
            if (usersNode is not JsonObject userMap)
                throw new InvalidDataException("MAS 配置的 users 字段必须是 JSON 对象。");
            if (userMap.Count > MaxAccounts)
                throw new InvalidDataException($"MAS 任务最多支持 {MaxAccounts} 个账号。");
            foreach (var (uid, node) in userMap)
            {
                if (!ValidAccountUid(uid))
                    throw new InvalidDataException("MAS 配置包含无效的账号标识。");
                if (node is not JsonObject user)
                    throw new InvalidDataException("MAS 配置的 users 账号值必须是 JSON 对象。");
                users[uid] = user.DeepClone();
            }
        }

        string? selectedAccountId = null;
        if (users.Count > 0)
        {
            if (legacyUser is not null)
            {
                foreach (var (uid, node) in users)
                {
                    if (!JsonNode.DeepEquals(node, legacyUser)) continue;
                    selectedAccountId = uid;
                    break;
                }
            }
            selectedAccountId ??= users.First().Key;
        }
        else if (legacyUser is not null)
        {
            selectedAccountId = NewAccountUid(users);
            users[selectedAccountId] = legacyUser;
        }

        return new MasProfile(scriptType, script, plans, users, selectedAccountId, extraRoot, schema);
    }

    public string ToJson()
    {
        var root = new JsonObject();
        foreach (var (key, value) in _extraRoot) root[key] = value?.DeepClone();
        root["script"] = _script.DeepClone();
        root["user"] = _user.DeepClone();
        if (_users.Count > 0)
        {
            var users = new JsonObject();
            foreach (var (uid, value) in _users) users[uid] = value?.DeepClone();
            root["users"] = users;
        }
        root["plans"] = _plans.DeepClone();
        return root.ToJsonString(JsonOptions);
    }

    /// <summary>不含任何凭据值的界面摘要。</summary>
    public string Describe()
    {
        var parts = new List<string>();
        var accountName = string.IsNullOrWhiteSpace(AccountName) ? "未命名" : AccountName;
        parts.Add(_users.Count > 1 ? $"账号 {_users.Count} 个（当前：{accountName}）" : $"账号：{accountName}");
        parts.Add(HasAccountId
            ? (string.IsNullOrEmpty(AccountId) ? "账号 ID：未填写" : "账号 ID：已填写")
            : "账号 ID：不使用");
        if (UsesPassword) parts.Add(string.IsNullOrEmpty(AccountPassword) ? "密码：未填写" : "密码：已填写");
        parts.Add(AccountEnabled ? "已启用" : "已停用");
        if (UsesPlanMap) parts.Add($"计划表：{_plans.Count} 个");
        else if (SupportsBetterGiPlan)
            parts.Add(string.IsNullOrWhiteSpace(BetterGiPlanText) ? "一条龙计划：未填写" : "一条龙计划：已填写");
        return string.Join(" · ", parts);
    }

    public static MasEditorSchema NormalizeSchema(string scriptType, MasEditorSchema? schema)
    {
        var resolved = schema ?? MasEditorSchema.Legacy(scriptType);
        return IsOkNte(scriptType)
            ? resolved.WithScriptRoot("Script", "ScriptPath", "file")
            : resolved;
    }

    private IReadOnlyList<MasConfigField> DiscoverFields(string section)
    {
        var result = new List<MasConfigField>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(MasConfigField field)
        {
            if (!MasEditorSchema.IsFieldName(field.Group) ||
                !MasEditorSchema.IsFieldName(field.Field) ||
                IsManagedConfigField(section, field.Group, field.Field)) return;
            if (!seen.Add($"{field.Group}.{field.Field}")) return;
            if (result.Count >= MasEditorSchema.MaxFields)
                throw new InvalidDataException($"MAS 配置字段超过 {MasEditorSchema.MaxFields} 项。");
            result.Add(field);
        }

        foreach (var declared in _schema.Fields)
        {
            if (declared.Section == section) Add(declared);
        }
        var root = section == "script" ? _script : _user;
        foreach (var (groupName, groupNode) in root)
        {
            if (groupNode is not JsonObject group) continue;
            if (section == "account" && string.Equals(groupName, "Info", StringComparison.Ordinal) &&
                !string.Equals(_schema.AccountGroup, "Info", StringComparison.Ordinal)) continue;
            foreach (var (fieldName, value) in group)
            {
                if (value is null) continue;
                var kind = FieldKind(value, fieldName);
                Add(new MasConfigField
                {
                    Section = section,
                    Group = groupName,
                    Field = fieldName,
                    Kind = kind,
                    Secret = kind == "secret",
                });
            }
        }
        return result;
    }

    private bool IsManagedConfigField(string section, string group, string field)
    {
        if (section == "plan")
        {
            if (_schema.PlanNameGroup.Length > 0 && _schema.PlanNameField.Length > 0 &&
                group == _schema.PlanNameGroup && field == _schema.PlanNameField) return true;
            return string.Equals(group, "Info", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(field, "Name", StringComparison.OrdinalIgnoreCase);
        }
        if (section == "script")
        {
            if (_schema.HasScriptRoot && group == _schema.ScriptRootGroup && field == _schema.ScriptRootField)
                return true;
            if (_schema.HasScriptName && group == _schema.ScriptNameGroup && field == _schema.ScriptNameField)
                return true;
            return IsOkNte(ScriptType) && group == "Info" && field == "RootPath";
        }
        if (section != "account") return false;
        if (group == _schema.AccountGroup)
        {
            if (field == _schema.AccountNameField || field == _schema.AccountEnabledField ||
                field == _schema.AccountIdField || field == _schema.AccountPasswordField ||
                (_schema.HasPlanMap && field == _schema.AccountPlanField)) return true;
        }
        if (_schema.HasPlanJson && group == _schema.AccountPlanJsonGroup &&
            field == _schema.AccountPlanJsonField) return true;
        if (group == "Info" && !string.Equals(_schema.AccountGroup, "Info", StringComparison.Ordinal))
        {
            var lower = field.ToLowerInvariant();
            if (lower is "id" or "name" or "password" or "status" or "plan_mode") return true;
        }
        return false;
    }

    private JsonObject GetPlanObject(string uid)
    {
        if (string.IsNullOrEmpty(uid) || !_plans.TryGetPropertyValue(uid, out var node) ||
            node is not JsonObject plan)
            throw new InvalidDataException("所选计划表不存在。");
        return plan;
    }

    private static string FieldKind(JsonNode value, string fieldName)
    {
        if (MasEditorSchema.IsSensitiveFieldName(fieldName)) return "secret";
        if (value is not JsonValue json) return "json";
        if (json.TryGetValue<bool>(out _)) return "bool";
        if (json.TryGetValue<long>(out _)) return "int";
        if (json.TryGetValue<double>(out _)) return "number";
        return "string";
    }

    public IReadOnlyList<string> AccountIds => _users.Select(pair => pair.Key).ToArray();
    public string SelectedAccountId => _selectedAccountId;
    public int AccountCount => _users.Count;

    public string AccountDisplayName(string uid)
    {
        if (!_users.TryGetPropertyValue(uid, out var node) || node is not JsonObject user) return string.Empty;
        return GetUserString(user, _schema.AccountNameField, LegacyAlias(_schema.AccountNameField))
               ?? string.Empty;
    }

    public bool SelectAccount(string uid)
    {
        if (!_users.TryGetPropertyValue(uid, out var node) || node is not JsonObject user) return false;
        _selectedAccountId = uid;
        _user = user;
        return true;
    }

    public string AddAccount(string? name = null)
    {
        if (_users.Count >= MaxAccounts)
            throw new InvalidDataException($"MAS 任务最多支持 {MaxAccounts} 个账号。");
        var user = DefaultUser(ScriptType, _schema);
        var label = string.IsNullOrWhiteSpace(name) ? $"账号 {_users.Count + 1}" : name!.Trim();
        SetUserString(user, _schema.AccountGroup, _schema.AccountNameField,
            LegacyAlias(_schema.AccountNameField), label);
        var uid = NewAccountUid(_users);
        _users[uid] = user;
        _selectedAccountId = uid;
        _user = user;
        return uid;
    }

    public bool RemoveAccount(string uid)
    {
        if (!_users.ContainsKey(uid)) return false;
        if (_users.Count <= 1) throw new InvalidDataException("MAS 任务至少需要保留一个账号。");
        _users.Remove(uid);
        if (string.Equals(_selectedAccountId, uid, StringComparison.Ordinal) ||
            !_users.TryGetPropertyValue(_selectedAccountId, out var current) || current is not JsonObject)
        {
            _selectedAccountId = _users.First().Key;
            _user = (JsonObject)_users[_selectedAccountId]!;
        }
        return true;
    }

    public string EnsureAccount()
    {
        if (_users.Count == 0) return AddAccount();
        if (!_users.TryGetPropertyValue(_selectedAccountId, out var current) || current is not JsonObject)
        {
            _selectedAccountId = _users.First().Key;
            _user = (JsonObject)_users[_selectedAccountId]!;
        }
        return _selectedAccountId;
    }

    public bool HasAccountId => _schema.HasAccountId;
    public bool UsesPassword => _schema.HasAccountPassword;
    public bool UsesPlanMap => _schema.HasPlanMap;
    public bool SupportsBetterGiPlan => _schema.HasPlanJson;

    public string AccountName
    {
        get => GetInfoString(_schema.AccountNameField, LegacyAlias(_schema.AccountNameField)) ?? string.Empty;
        set => SetInfoString(_schema.AccountNameField, LegacyAlias(_schema.AccountNameField), value ?? string.Empty);
    }

    public string AccountId
    {
        get => HasAccountId
            ? GetInfoString(_schema.AccountIdField, LegacyAlias(_schema.AccountIdField)) ?? string.Empty
            : string.Empty;
        set
        {
            if (HasAccountId)
                SetInfoString(_schema.AccountIdField, LegacyAlias(_schema.AccountIdField), value ?? string.Empty);
        }
    }

    public string AccountPassword
    {
        get => UsesPassword
            ? GetInfoString(_schema.AccountPasswordField, LegacyAlias(_schema.AccountPasswordField)) ?? string.Empty
            : string.Empty;
        set
        {
            if (UsesPassword)
                SetInfoString(_schema.AccountPasswordField, LegacyAlias(_schema.AccountPasswordField), value ?? string.Empty);
        }
    }

    public bool AccountEnabled
    {
        get
        {
            var fieldName = _schema.AccountEnabledField;
            var alias = LegacyAlias(fieldName);
            if (InfoHas(fieldName, alias)) return GetInfoBool(fieldName, alias) ?? true;
            return true;
        }
        set => SetInfoBool(_schema.AccountEnabledField, LegacyAlias(_schema.AccountEnabledField), value);
    }

    public string FixedPlanValue => _schema.AccountPlanFixed.Length > 0 ? _schema.AccountPlanFixed : "-";

    public string AccountPlanId
    {
        get => GetUserPlanId(_user);
        set => SetUserPlanId(EnsureCurrentUser(), value);
    }

    public string BetterGiPlanText
    {
        get
        {
            if (!SupportsBetterGiPlan) return string.Empty;
            if (_user[_schema.AccountPlanJsonGroup] is JsonObject group &&
                TryString(group[_schema.AccountPlanJsonField], out var value)) return value;
            return string.Empty;
        }
        set
        {
            if (!SupportsBetterGiPlan) return;
            var user = EnsureCurrentUser();
            var group = EnsureObject(user, _schema.AccountPlanJsonGroup);
            var fieldName = _schema.AccountPlanJsonField;
            var text = value ?? string.Empty;
            if (text.Trim().Length == 0) group[fieldName] = string.Empty;
            else
            {
                ParseObject(text, "一条龙计划必须是 JSON 对象。");
                group[fieldName] = text.Trim();
            }
        }
    }

    public IReadOnlyList<string> PlanIds => _plans.Select(pair => pair.Key).ToArray();

    public string PlanName(string uid)
    {
        if (!_plans.TryGetPropertyValue(uid, out var node) || node is not JsonObject plan) return uid;
        var containers = new List<string>();
        if (_schema.PlanNameGroup.Length > 0) containers.Add(_schema.PlanNameGroup);
        foreach (var fallback in new[] { "Info", "info" })
        {
            if (!containers.Contains(fallback, StringComparer.Ordinal)) containers.Add(fallback);
        }
        var fields = new List<string>();
        if (_schema.PlanNameField.Length > 0) fields.Add(_schema.PlanNameField);
        foreach (var fallback in new[] { "Name", "name" })
        {
            if (!fields.Contains(fallback, StringComparer.Ordinal)) fields.Add(fallback);
        }
        foreach (var container in containers)
        {
            if (plan[container] is not JsonObject info) continue;
            foreach (var field in fields)
            {
                if (TryString(info[field], out var value) && value.Length > 0) return value;
            }
        }
        return uid;
    }

    public string AddPlan(string? name = null)
    {
        var uid = Guid.NewGuid().ToString();
        while (_plans.ContainsKey(uid)) uid = Guid.NewGuid().ToString();
        var label = string.IsNullOrWhiteSpace(name) ? $"计划 {_plans.Count + 1}" : name!.Trim();
        _plans[uid] = DefaultPlan(label);
        return uid;
    }

    public bool RemovePlan(string uid)
    {
        if (!_plans.Remove(uid)) return false;
        if (UsesPlanMap)
        {
            foreach (var (_, node) in _users)
            {
                if (node is not JsonObject user) continue;
                if (string.Equals(GetUserPlanId(user), uid, StringComparison.Ordinal))
                    SetUserPlanId(user, FixedPlanValue);
            }
        }
        return true;
    }

    public string GetScriptJson() => Pretty(_script);

    public void SetScriptJson(string json)
    {
        var parsed = ParseObject(json, "脚本配置必须是 JSON 对象。");
        _script = parsed;
    }

    public string GetPlansJson() => Pretty(_plans);

    public void SetPlansJson(string json)
    {
        var parsed = ParseObject(json, "计划表配置必须是 JSON 对象。");
        foreach (var (_, value) in parsed)
        {
            if (value is not JsonObject)
                throw new InvalidDataException("计划表中的每个计划值都必须是 JSON 对象。");
        }
        _plans = parsed;
        if (!UsesPlanMap) return;
        foreach (var (_, node) in _users)
        {
            if (node is not JsonObject user) continue;
            var current = GetUserPlanId(user);
            if (current != FixedPlanValue && !_plans.ContainsKey(current))
                SetUserPlanId(user, FixedPlanValue);
        }
    }

    public string GetPlanJson(string uid)
    {
        if (!_plans.TryGetPropertyValue(uid, out var node) || node is null) return "{}";
        return Pretty(node);
    }

    public void SetPlanJson(string uid, string json)
    {
        var parsed = ParseObject(json, "计划表必须是 JSON 对象。");
        _plans[uid] = parsed;
    }

    /// <summary>按任务脚本路径同步插件需要的脚本根字段（目录或程序文件路径）。</summary>
    public void SetScriptRootPath(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !_schema.HasScriptRoot) return;
        var root = rootPath!.Trim();
        var group = EnsureObject(_script, _schema.ScriptRootGroup);
        group[_schema.ScriptRootField] = root;
        if (!IsOkNte(ScriptType)) return;
        var info = EnsureObject(_script, "Info");
        var folder = _schema.ScriptRootIsFile ? RootPathFromScriptPath(root) : root;
        info["RootPath"] = folder ?? string.Empty;
    }

    public static string? RootPathFromScriptPath(string? scriptPath)
    {
        if (string.IsNullOrWhiteSpace(scriptPath)) return null;
        try
        {
            var full = Path.GetFullPath(scriptPath);
            if (Directory.Exists(full)) return full;
            return Path.GetDirectoryName(full);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            FailureLog.Write("mas.profile.path", ex, level: FailureLog.Level.Info);
            return null;
        }
    }

    /// <summary>按插件声明写入脚本根字段：目录类取所在目录，文件类（如 BAAH.exe）保留完整路径。</summary>
    public static string? ScriptValueFromScriptPath(string? scriptPath, MasEditorSchema? schema)
    {
        if (string.IsNullOrWhiteSpace(scriptPath)) return null;
        try
        {
            var full = Path.GetFullPath(scriptPath.Trim());
            if (schema?.ScriptRootIsFile == true) return full;
            if (Directory.Exists(full)) return full;
            return Path.GetDirectoryName(full);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            FailureLog.Write("mas.profile.path", ex, level: FailureLog.Level.Info);
            return null;
        }
    }

    /// <summary>旧任务仍可使用原 yomori-mas.json；不存在时返回 null。</summary>
    public static string? ReadLegacyFile(string? scriptPath)
    {
        var folder = RootPathFromScriptPath(scriptPath);
        if (string.IsNullOrEmpty(folder)) return null;
        var path = Path.Combine(folder, LegacyFileName);
        if (!File.Exists(path)) return null;
        var length = new FileInfo(path).Length;
        if (length > MaxBytes) throw new InvalidDataException("旧版 MAS 配置超过 1 MiB。");
        var text = File.ReadAllText(path);
        return ValidateJson(text);
    }

    public static string ValidateJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidDataException("MAS 配置为空。");
        if (Encoding.UTF8.GetByteCount(json!) > MaxBytes) throw new InvalidDataException("MAS 配置超过 1 MiB。");
        var root = ParseObject(json!, "MAS 配置不是有效的 JSON 对象。");
        ValidateOptionalObject(root, "script");
        ValidateOptionalObject(root, "user");
        ValidateOptionalObject(root, "plans");
        if (root["users"] is { } usersNode)
        {
            if (usersNode is not JsonObject users)
                throw new InvalidDataException("MAS 配置的 users 字段必须是 JSON 对象。");
            if (users.Count > MaxAccounts)
                throw new InvalidDataException($"MAS 任务最多支持 {MaxAccounts} 个账号。");
            foreach (var (uid, node) in users)
            {
                if (!ValidAccountUid(uid))
                    throw new InvalidDataException("MAS 配置包含无效的账号标识。");
                if (node is not JsonObject)
                    throw new InvalidDataException("MAS 配置的 users 账号值必须是 JSON 对象。");
            }
        }
        return json!;
    }

    internal static string Encrypt(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("MAS 配置超过 1 MiB。");
        return Convert.ToBase64String(Protect(bytes));
    }

    internal static string Decrypt(string protectedText)
    {
        var text = protectedText.Trim();
        if (text.Length == 0 || text.Length > (MaxBytes + 65536) * 2) throw new InvalidDataException("MAS 配置密文大小无效。");
        var bytes = new byte[((text.Length + 3) / 4) * 3];
        if (!Convert.TryFromBase64String(text, bytes, out var length)) throw new InvalidDataException("MAS 配置密文格式无效。");
        if (length == 0 || length > MaxBytes + 65536) throw new InvalidDataException("MAS 配置密文大小无效。");
        Array.Resize(ref bytes, length);
        var plain = Unprotect(bytes);
        if (plain.Length > MaxBytes) throw new InvalidDataException("MAS 配置超过 1 MiB。");
        return Encoding.UTF8.GetString(plain);
    }

    private static JsonObject DefaultScript(string scriptType, MasEditorSchema schema, string? rootPath, string? name)
    {
        var path = rootPath ?? string.Empty;
        var script = new JsonObject();
        if (schema.HasScriptRoot)
        {
            var group = EnsureObject(script, schema.ScriptRootGroup);
            group[schema.ScriptRootField] = path;
        }
        if (IsOkNte(scriptType))
        {
            var info = EnsureObject(script, "Info");
            info["RootPath"] = RootPathFromScriptPath(path) ?? string.Empty;
        }
        if (schema.HasScriptName)
        {
            var group = EnsureObject(script, schema.ScriptNameGroup);
            var label = string.IsNullOrWhiteSpace(name) ? DefaultScriptLabel(scriptType) : name!.Trim();
            group[schema.ScriptNameField] = label;
        }
        // Existing profiles keep their original default groups and safety flags.
        switch (scriptType)
        {
            case "BetterGI":
                // Yomori 的 Worker 始终以目标账户普通权限运行，不能由插件再提权。
                EnsureObject(script, "Run")["UseAdmin"] = false;
                break;
            case "Okww":
                var game = EnsureObject(script, "Game");
                game["Enabled"] = true;
                game["Type"] = "Client";
                game["Path"] = string.Empty;
                game["ClientPath"] = string.Empty;
                break;
        }
        return script;
    }

    private static string DefaultScriptLabel(string scriptType) => scriptType switch
    {
        "BetterGI" => "BetterGI 托管",
        "Okww" => "OK-WW 托管",
        "MAA" => "MAA 托管",
        _ => scriptType.Length > 0 ? scriptType + " 托管" : "托管",
    };

    private static JsonObject DefaultUser(string scriptType, MasEditorSchema schema)
    {
        var info = new JsonObject();
        info[schema.AccountNameField] = "账号 1";
        if (schema.HasAccountId) info[schema.AccountIdField] = string.Empty;
        info[schema.AccountEnabledField] = true;
        if (schema.HasAccountPassword) info[schema.AccountPasswordField] = string.Empty;
        if (schema.HasPlanMap) info[schema.AccountPlanField] = schema.AccountPlanFixed;
        switch (scriptType)
        {
            case "BetterGI":
                info["mode"] = "independent";
                break;
            case "MAA":
                info["mode"] = "shared";
                info["server"] = "Official";
                break;
            case "Okww":
                info["mode"] = "shared";
                info["server"] = "官服";
                info["if_quick_config"] = true;
                break;
            case "OkNte":
                info["mode"] = "shared";
                break;
        }
        return new JsonObject { [schema.AccountGroup] = info };
    }

    private JsonObject DefaultPlan(string name)
    {
        if (!UsesPlanMap) return new JsonObject();
        var plan = new JsonObject();
        var group = EnsureObject(plan, _schema.PlanNameGroup);
        group[_schema.PlanNameField] = name;
        if (ScriptType is "Okww" or "OkNte")
        {
            group["Mode"] = "Weekly";
            group["RotateDays"] = 7;
        }
        else if (ScriptType == "MAA")
        {
            group["mode"] = "ALL";
            group["rotate_days"] = 7;
        }
        return plan;
    }

    private JsonObject? InfoObject =>
        _schema.AccountGroup.Length > 0 && _user[_schema.AccountGroup] is JsonObject group ? group : null;
    private JsonObject? LegacyInfoObject => _user["Info"] is JsonObject legacy ? legacy : null;

    private JsonObject EnsureCurrentUser()
    {
        if (_users.Count == 0)
        {
            EnsureAccount();
            return _user;
        }
        if (!_users.TryGetPropertyValue(_selectedAccountId, out var current) || current is not JsonObject)
        {
            _selectedAccountId = _users.First().Key;
            _user = (JsonObject)_users[_selectedAccountId]!;
        }
        return _user;
    }

    private string GetUserPlanId(JsonObject user)
    {
        if (!UsesPlanMap) return string.Empty;
        var fieldName = _schema.AccountPlanField;
        var value = GetUserString(user, fieldName, LegacyAlias(fieldName));
        return string.IsNullOrWhiteSpace(value) ? FixedPlanValue : value!;
    }

    private void SetUserPlanId(JsonObject user, string? value)
    {
        if (!UsesPlanMap) return;
        var normalized = string.IsNullOrWhiteSpace(value) ? FixedPlanValue : value!.Trim();
        var fieldName = _schema.AccountPlanField;
        SetUserString(user, _schema.AccountGroup, fieldName, LegacyAlias(fieldName), normalized);
    }

    private static string? LegacyAlias(string field) => field.ToLowerInvariant() switch
    {
        "name" => "Name",
        "id" => "Id",
        "password" => "Password",
        "enabled" => "Status",
        "plan_mode" => "PlanMode",
        _ => null,
    };

    private bool InfoHas(string modernKey, string? legacyKey)
    {
        if (modernKey.Length == 0) return false;
        if (InfoObject is { } info && info.ContainsKey(modernKey)) return true;
        return legacyKey is not null && LegacyInfoObject is { } legacy && legacy.ContainsKey(legacyKey);
    }

    private string? GetInfoString(string modernKey, string? legacyKey)
        => GetUserString(_user, modernKey, legacyKey);

    private string? GetUserString(JsonObject user, string modernKey, string? legacyKey)
    {
        if (modernKey.Length == 0) return null;
        if (_schema.AccountGroup.Length > 0 && user[_schema.AccountGroup] is JsonObject info &&
            TryString(info[modernKey], out var value)) return value;
        if (legacyKey is not null && user["Info"] is JsonObject legacy &&
            TryString(legacy[legacyKey], out value)) return value;
        return null;
    }

    private bool? GetInfoBool(string modernKey, string? legacyKey)
        => GetUserBool(_user, modernKey, legacyKey);

    private bool? GetUserBool(JsonObject user, string modernKey, string? legacyKey)
    {
        if (modernKey.Length == 0) return null;
        if (_schema.AccountGroup.Length > 0 && user[_schema.AccountGroup] is JsonObject info &&
            info[modernKey] is JsonValue modern && modern.TryGetValue<bool>(out var value)) return value;
        if (legacyKey is not null && user["Info"] is JsonObject legacy &&
            legacy[legacyKey] is JsonValue old && old.TryGetValue<bool>(out value)) return value;
        return null;
    }

    private void SetInfoString(string modernKey, string? legacyKey, string value)
    {
        if (modernKey.Length == 0) return;
        SetUserString(EnsureCurrentUser(), _schema.AccountGroup, modernKey, legacyKey, value);
    }

    private void SetUserString(JsonObject user, string group, string modernKey, string? legacyKey, string value)
    {
        if (modernKey.Length == 0) return;
        var groupName = group.Length > 0 ? group : "info";
        var info = EnsureObject(user, groupName);
        info[modernKey] = value ?? string.Empty;
        if (legacyKey is not null && user["Info"] is JsonObject legacy &&
            !(ReferenceEquals(info, legacy) && string.Equals(modernKey, legacyKey, StringComparison.Ordinal)))
            legacy.Remove(legacyKey);
    }

    private void SetInfoBool(string modernKey, string? legacyKey, bool value)
    {
        if (modernKey.Length == 0) return;
        SetUserBool(EnsureCurrentUser(), _schema.AccountGroup, modernKey, legacyKey, value);
    }

    private void SetUserBool(JsonObject user, string group, string modernKey, string? legacyKey, bool value)
    {
        if (modernKey.Length == 0) return;
        var groupName = group.Length > 0 ? group : "info";
        var info = EnsureObject(user, groupName);
        info[modernKey] = value;
        if (legacyKey is not null && user["Info"] is JsonObject legacy &&
            !(ReferenceEquals(info, legacy) && string.Equals(modernKey, legacyKey, StringComparison.Ordinal)))
            legacy.Remove(legacyKey);
    }

    private static JsonObject Section(JsonObject root, string key)
    {
        if (root[key] is JsonObject existing) return (JsonObject)existing.DeepClone();
        if (root[key] is not null) throw new InvalidDataException($"MAS 配置的 {key} 字段必须是 JSON 对象。");
        return new JsonObject();
    }

    private static void ValidateOptionalObject(JsonObject root, string key)
    {
        if (root[key] is { } value && value is not JsonObject)
            throw new InvalidDataException($"MAS 配置的 {key} 字段必须是 JSON 对象。");
    }

    private static bool IsOkNte(string scriptType) =>
        string.Equals(scriptType, "OkNte", StringComparison.OrdinalIgnoreCase);

    private static bool ValidAccountUid(string value) =>
        value.Length is > 0 and <= 64 &&
        char.IsAsciiLetter(value[0]) &&
        value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.');

    private static string NewAccountUid(JsonObject users)
    {
        while (true)
        {
            var seed = Guid.NewGuid().ToString("D");
            var uid = new Guid("a" + seed[1..]).ToString("D");
            if (!users.ContainsKey(uid)) return uid;
        }
    }

    private static JsonObject ParseObject(string json, string error)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json, nodeOptions: new JsonNodeOptions { PropertyNameCaseInsensitive = false },
                documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException ex)
        {
            FailureLog.Write("mas.profile.parse", ex, level: FailureLog.Level.Info);
            throw new InvalidDataException(error);
        }
        return node as JsonObject ?? throw new InvalidDataException(error);
    }

    private static JsonObject EnsureObject(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject existing) return existing;
        if (parent[key] is not null) throw new InvalidDataException($"MAS 配置的 {key} 字段必须是 JSON 对象。");
        var created = new JsonObject();
        parent[key] = created;
        return created;
    }

    private static bool TryString(JsonNode? node, out string value)
    {
        if (node is JsonValue json && json.TryGetValue<string>(out var text))
        {
            value = text;
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string Pretty(JsonNode node) => node.ToJsonString(PrettyOptions);

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    private const int CryptProtectUiForbidden = 0x1;

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    private static byte[] Protect(byte[] plain)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("MAS 配置加密仅支持 Windows。");
        var pinned = GCHandle.Alloc(plain, GCHandleType.Pinned);
        try
        {
            var input = new DataBlob { Size = plain.Length, Data = pinned.AddrOfPinnedObject() };
            if (!CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var output))
                throw new InvalidDataException("无法加密 MAS 配置。");
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
        finally { pinned.Free(); }
    }

    private static byte[] Unprotect(byte[] cipher)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("MAS 配置解密仅支持 Windows。");
        var pinned = GCHandle.Alloc(cipher, GCHandleType.Pinned);
        try
        {
            var input = new DataBlob { Size = cipher.Length, Data = pinned.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var output))
                throw new InvalidDataException("MAS 配置无法解密，可能属于其他 Windows 账户或已损坏。");
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
        finally { pinned.Free(); }
    }
}
