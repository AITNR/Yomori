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
/// 插件声明驱动的配置字段定位。字段名来自受信组件清单中的真实插件声明，
/// 旧任务没有清单时回落原有 BetterGI / Okww / MAA 兼容布局。
/// </summary>
public sealed class MasEditorSchema
{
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

    public bool HasScriptRoot => ScriptRootGroup.Length > 0 && ScriptRootField.Length > 0;
    public bool ScriptRootIsFile => ScriptRootKind == "file";
    public bool HasScriptName => ScriptNameGroup.Length > 0 && ScriptNameField.Length > 0;
    public bool HasAccountId => AccountIdField.Length > 0;
    public bool HasAccountPassword => AccountPasswordField.Length > 0;
    public bool HasPlanMap => AccountPlanField.Length > 0 && AccountPlanFixed.Length > 0 &&
                              PlanNameGroup.Length > 0 && PlanNameField.Length > 0;
    public bool HasPlanJson => AccountPlanJsonGroup.Length > 0 && AccountPlanJsonField.Length > 0;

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
        _ => Generic(),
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

    internal JsonObject ToJsonObject()
    {
        static JsonNode? Node(string value) => value.Length > 0 ? (JsonNode?)JsonValue.Create(value) : null;
        return new JsonObject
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
    }

    private static bool IsFieldName(string value)
    {
        if (value.Length is 0 or > 64) return false;
        if (!char.IsAsciiLetter(value[0]) && value[0] != '_') return false;
        return value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');
    }
}

/// <summary>
/// MAS 任务的私有配置体：<c>{ "script": {...}, "user": {...}, "plans": {...} }</c>。
/// 落盘时由 <see cref="TaskConfig.MasProfileJson"/> 整体经 DPAPI 加密，界面只在用户主动
/// 编辑时解密，日志与摘要绝不包含账号 ID、密码、令牌或配置正文。
/// </summary>
public sealed class MasProfile
{
    public const int MaxBytes = 1024 * 1024;
    public const string LegacyFileName = "yomori-mas.json";

    private JsonObject _script;
    private JsonObject _user;
    private JsonObject _plans;
    private readonly MasEditorSchema _schema;

    // Bound by the WinUI component manifest. Test and legacy hosts fall back to legacy layouts.
    internal static Func<string, (string ScriptType, MasEditorSchema Schema)?>? PluginSchemaResolver { get; set; }

    private MasProfile(string scriptType, JsonObject script, JsonObject user, JsonObject plans, MasEditorSchema? schema)
    {
        ScriptType = scriptType;
        _script = script;
        _user = user;
        _plans = plans;
        _schema = schema ?? MasEditorSchema.Legacy(scriptType);
    }

    public string ScriptType { get; }

    public JsonObject Script => _script;
    public JsonObject User => _user;
    public JsonObject Plans => _plans;
    public MasEditorSchema Schema => _schema;

    public static MasProfile Empty(string scriptType, MasEditorSchema? schema = null) =>
        new(scriptType, new JsonObject(), new JsonObject(), new JsonObject(), schema);

    public static MasProfile CreateDefault(string scriptType, string? rootPath, string? name = null,
        MasEditorSchema? schema = null)
    {
        var resolved = schema ?? MasEditorSchema.Legacy(scriptType);
        return new MasProfile(scriptType, DefaultScript(scriptType, resolved, rootPath, name),
            DefaultUser(scriptType, resolved), new JsonObject(), resolved);
    }

    public static MasProfile Parse(string? json, string scriptType, MasEditorSchema? schema = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty(scriptType, schema);
        var root = ParseObject(json, "MAS 配置不是有效的 JSON 对象。");
        return new MasProfile(scriptType,
            Section(root, "script"), Section(root, "user"), Section(root, "plans"), schema);
    }

    public string ToJson()
    {
        var root = new JsonObject
        {
            ["script"] = _script.DeepClone(),
            ["user"] = _user.DeepClone(),
            ["plans"] = _plans.DeepClone(),
        };
        return root.ToJsonString(JsonOptions);
    }

    /// <summary>不含任何凭据值的界面摘要。</summary>
    public string Describe()
    {
        var parts = new List<string>
        {
            string.IsNullOrWhiteSpace(AccountName) ? "账号：未命名" : $"账号：{AccountName}",
            HasAccountId ? (string.IsNullOrEmpty(AccountId) ? "账号 ID：未填写" : "账号 ID：已填写") : "账号 ID：不使用",
        };
        if (UsesPassword) parts.Add(string.IsNullOrEmpty(AccountPassword) ? "密码：未填写" : "密码：已填写");
        parts.Add(AccountEnabled ? "已启用" : "已停用");
        if (UsesPlanMap) parts.Add($"计划表：{_plans.Count} 个");
        else if (SupportsBetterGiPlan)
            parts.Add(string.IsNullOrWhiteSpace(BetterGiPlanText) ? "一条龙计划：未填写" : "一条龙计划：已填写");
        return string.Join(" · ", parts);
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
        get
        {
            if (!UsesPlanMap) return string.Empty;
            var fieldName = _schema.AccountPlanField;
            var value = GetInfoString(fieldName, LegacyAlias(fieldName));
            return string.IsNullOrWhiteSpace(value) ? FixedPlanValue : value!;
        }
        set
        {
            if (!UsesPlanMap) return;
            var normalized = string.IsNullOrWhiteSpace(value) ? FixedPlanValue : value!.Trim();
            var fieldName = _schema.AccountPlanField;
            SetInfoString(fieldName, LegacyAlias(fieldName), normalized);
        }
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
            var group = EnsureObject(_user, _schema.AccountPlanJsonGroup);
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
        if (UsesPlanMap && AccountPlanId == uid)
            AccountPlanId = FixedPlanValue;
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
        foreach (var pair in parsed.ToArray())
        {
            if (pair.Value is not JsonObject)
                throw new InvalidDataException($"计划表 {pair.Key} 必须是 JSON 对象。");
        }
        _plans = parsed;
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
        }
        return new JsonObject { [schema.AccountGroup] = info };
    }

    private JsonObject DefaultPlan(string name)
    {
        if (!UsesPlanMap) return new JsonObject();
        var plan = new JsonObject();
        var group = EnsureObject(plan, _schema.PlanNameGroup);
        group[_schema.PlanNameField] = name;
        if (ScriptType == "Okww")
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
    {
        if (modernKey.Length == 0) return null;
        if (InfoObject is { } info && TryString(info[modernKey], out var value)) return value;
        if (legacyKey is not null && LegacyInfoObject is { } legacy && TryString(legacy[legacyKey], out value)) return value;
        return null;
    }

    private bool? GetInfoBool(string modernKey, string? legacyKey)
    {
        if (modernKey.Length == 0) return null;
        if (InfoObject is { } info && info[modernKey] is JsonValue modern && modern.TryGetValue<bool>(out var value)) return value;
        if (legacyKey is not null && LegacyInfoObject is { } legacy &&
            legacy[legacyKey] is JsonValue old && old.TryGetValue<bool>(out value)) return value;
        return null;
    }

    private void SetInfoString(string modernKey, string? legacyKey, string value)
    {
        if (modernKey.Length == 0) return;
        var info = EnsureObject(_user, _schema.AccountGroup.Length > 0 ? _schema.AccountGroup : "info");
        info[modernKey] = value ?? string.Empty;
        if (legacyKey is not null && LegacyInfoObject is { } legacy) legacy.Remove(legacyKey);
    }

    private void SetInfoBool(string modernKey, string? legacyKey, bool value)
    {
        if (modernKey.Length == 0) return;
        var info = EnsureObject(_user, _schema.AccountGroup.Length > 0 ? _schema.AccountGroup : "info");
        info[modernKey] = value;
        if (legacyKey is not null && LegacyInfoObject is { } legacy) legacy.Remove(legacyKey);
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
