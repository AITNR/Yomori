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

    private MasProfile(string scriptType, JsonObject script, JsonObject user, JsonObject plans)
    {
        ScriptType = scriptType;
        _script = script;
        _user = user;
        _plans = plans;
    }

    public string ScriptType { get; }

    public JsonObject Script => _script;
    public JsonObject User => _user;
    public JsonObject Plans => _plans;

    public static MasProfile Empty(string scriptType) =>
        new(scriptType, new JsonObject(), new JsonObject(), new JsonObject());

    public static MasProfile CreateDefault(string scriptType, string? rootPath, string? name = null) =>
        new(scriptType, DefaultScript(scriptType, rootPath, name), DefaultUser(scriptType), new JsonObject());

    public static MasProfile Parse(string? json, string scriptType)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty(scriptType);
        var root = ParseObject(json, "MAS 配置不是有效的 JSON 对象。");
        return new MasProfile(scriptType,
            Section(root, "script"), Section(root, "user"), Section(root, "plans"));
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
            string.IsNullOrEmpty(AccountId) ? "账号 ID：未填写" : "账号 ID：已填写",
        };
        if (UsesPassword) parts.Add(string.IsNullOrEmpty(AccountPassword) ? "密码：未填写" : "密码：已填写");
        parts.Add(AccountEnabled ? "已启用" : "已停用");
        if (UsesPlanMap) parts.Add($"计划表：{_plans.Count} 个");
        else if (ScriptType == "BetterGI")
            parts.Add(string.IsNullOrWhiteSpace(BetterGiPlanText) ? "一条龙计划：未填写" : "一条龙计划：已填写");
        return string.Join(" · ", parts);
    }

    public bool UsesPassword => ScriptType is "BetterGI" or "MAA";
    public bool UsesPlanMap => ScriptType is "Okww" or "MAA";
    public bool SupportsBetterGiPlan => ScriptType == "BetterGI";

    public string AccountName
    {
        get => GetInfoString("name", "Name") ?? string.Empty;
        set => SetInfoString("name", "Name", value);
    }

    public string AccountId
    {
        get => GetInfoString("id", "Id") ?? string.Empty;
        set => SetInfoString("id", "Id", value);
    }

    public string AccountPassword
    {
        get => UsesPassword ? GetInfoString("password", "Password") ?? string.Empty : string.Empty;
        set
        {
            if (UsesPassword) SetInfoString("password", "Password", value);
        }
    }

    public bool AccountEnabled
    {
        get
        {
            if (InfoHas("enabled", "Status")) return GetInfoBool("enabled", "Status") ?? true;
            return true;
        }
        set => SetInfoBool("enabled", "Status", value);
    }

    public string FixedPlanValue => ScriptType == "Okww" ? "Fixed" : "-";

    public string AccountPlanId
    {
        get
        {
            if (ScriptType == "Okww")
            {
                var value = GetInfoString("plan_mode", "PlanMode");
                return string.IsNullOrWhiteSpace(value) ? FixedPlanValue : value!;
            }
            if (ScriptType == "MAA")
            {
                var value = GetInfoString("plan_id", null);
                return string.IsNullOrWhiteSpace(value) ? FixedPlanValue : value!;
            }
            return string.Empty;
        }
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? FixedPlanValue : value!.Trim();
            if (ScriptType == "Okww") SetInfoString("plan_mode", "PlanMode", normalized);
            else if (ScriptType == "MAA") SetInfoString("plan_id", null, normalized);
        }
    }

    public string BetterGiPlanText
    {
        get
        {
            if (!SupportsBetterGiPlan) return string.Empty;
            if (User["OneDragon"] is JsonObject dragon && TryString(dragon["Plan"], out var value)) return value;
            return string.Empty;
        }
        set
        {
            if (!SupportsBetterGiPlan) return;
            var dragon = EnsureObject(_user, "OneDragon");
            var text = value ?? string.Empty;
            if (text.Trim().Length == 0) dragon["Plan"] = string.Empty;
            else
            {
                ParseObject(text, "一条龙计划必须是 JSON 对象。");
                dragon["Plan"] = text.Trim();
            }
        }
    }

    public IReadOnlyList<string> PlanIds => _plans.Select(pair => pair.Key).ToArray();

    public string PlanName(string uid)
    {
        if (!_plans.TryGetPropertyValue(uid, out var node) || node is not JsonObject plan) return uid;
        foreach (var container in new[] { "Info", "info" })
        {
            if (plan[container] is not JsonObject info) continue;
            foreach (var key in new[] { "Name", "name" })
            {
                if (TryString(info[key], out var value) && value.Length > 0) return value;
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

    /// <summary>按任务脚本路径同步插件需要的脚本根目录字段。</summary>
    public void SetScriptRootPath(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return;
        var root = rootPath!.Trim();
        switch (ScriptType)
        {
            case "BetterGI":
            case "Okww":
            {
                var info = EnsureObject(_script, "Info");
                info["RootPath"] = root;
                break;
            }
            case "MAA":
            {
                var info = EnsureObject(_script, "info");
                info["path"] = root;
                break;
            }
        }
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

    private static JsonObject DefaultScript(string scriptType, string? rootPath, string? name)
    {
        var path = rootPath ?? string.Empty;
        switch (scriptType)
        {
            case "BetterGI":
            {
                var info = new JsonObject
                {
                    ["Name"] = string.IsNullOrWhiteSpace(name) ? "BetterGI 托管" : name!.Trim(),
                    ["RootPath"] = path,
                };
                // Yomori 的 Worker 始终以目标账户普通权限运行，不能由插件再提权。
                var run = new JsonObject { ["UseAdmin"] = false };
                return new JsonObject { ["Info"] = info, ["Run"] = run };
            }
            case "Okww":
                return new JsonObject
                {
                    ["Info"] = new JsonObject
                    {
                        ["Name"] = string.IsNullOrWhiteSpace(name) ? "OK-WW 托管" : name!.Trim(),
                        ["RootPath"] = path,
                    },
                    ["Game"] = new JsonObject
                    {
                        ["Enabled"] = true,
                        ["Type"] = "Client",
                        ["Path"] = string.Empty,
                        ["ClientPath"] = string.Empty,
                    },
                };
            case "MAA":
                return new JsonObject
                {
                    ["info"] = new JsonObject
                    {
                        ["name"] = string.IsNullOrWhiteSpace(name) ? "MAA 托管" : name!.Trim(),
                        ["path"] = path,
                    },
                };
            default:
                return new JsonObject();
        }
    }

    private static JsonObject DefaultUser(string scriptType)
    {
        var info = new JsonObject
        {
            ["name"] = "账号 1",
            ["id"] = string.Empty,
            ["enabled"] = true,
        };
        switch (scriptType)
        {
            case "BetterGI":
                info["password"] = string.Empty;
                info["mode"] = "independent";
                break;
            case "MAA":
                info["password"] = string.Empty;
                info["mode"] = "shared";
                info["server"] = "Official";
                break;
            case "Okww":
                info["mode"] = "shared";
                info["server"] = "官服";
                info["plan_mode"] = "Fixed";
                info["if_quick_config"] = true;
                break;
        }
        return new JsonObject { ["info"] = info };
    }

    private JsonObject DefaultPlan(string name)
    {
        switch (ScriptType)
        {
            case "Okww":
                return new JsonObject
                {
                    ["Info"] = new JsonObject { ["Name"] = name, ["Mode"] = "Weekly", ["RotateDays"] = 7 },
                };
            case "MAA":
                return new JsonObject
                {
                    ["info"] = new JsonObject { ["name"] = name, ["mode"] = "ALL", ["rotate_days"] = 7 },
                };
            default:
                return new JsonObject();
        }
    }

    private JsonObject? InfoObject => _user["info"] as JsonObject;
    private JsonObject? LegacyInfoObject => _user["Info"] as JsonObject;

    private bool InfoHas(string modernKey, string? legacyKey)
    {
        if (InfoObject is { } info && info.ContainsKey(modernKey)) return true;
        return legacyKey is not null && LegacyInfoObject is { } legacy && legacy.ContainsKey(legacyKey);
    }

    private string? GetInfoString(string modernKey, string? legacyKey)
    {
        if (InfoObject is { } info && TryString(info[modernKey], out var value)) return value;
        if (legacyKey is not null && LegacyInfoObject is { } legacy && TryString(legacy[legacyKey], out value)) return value;
        return null;
    }

    private bool? GetInfoBool(string modernKey, string? legacyKey)
    {
        if (InfoObject is { } info && info[modernKey] is JsonValue modern && modern.TryGetValue<bool>(out var value)) return value;
        if (legacyKey is not null && LegacyInfoObject is { } legacy &&
            legacy[legacyKey] is JsonValue old && old.TryGetValue<bool>(out value)) return value;
        return null;
    }

    private void SetInfoString(string modernKey, string? legacyKey, string value)
    {
        var info = EnsureObject(_user, "info");
        info[modernKey] = value ?? string.Empty;
        if (legacyKey is not null && LegacyInfoObject is { } legacy) legacy.Remove(legacyKey);
    }

    private void SetInfoBool(string modernKey, string? legacyKey, bool value)
    {
        var info = EnsureObject(_user, "info");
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
