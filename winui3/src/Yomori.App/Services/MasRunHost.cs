using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Yomori.Models;

namespace Yomori.Services;

// Each queue entry owns a one-shot local pipe. Only the controller reads the task profile.
// The worker runs with the target account's ordinary token and never receives an interpreter
// path, module or component hash from plugin messages.
internal sealed class MasRunHost
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int info, out int value, int size, out int length);

    private const int Limit = 32 * 1024 * 1024;
    private const int ProfileLimit = MasProfile.MaxBytes;
    private const int PatchLimit = 256 * 1024;
    private const int PatchFieldLimit = 64 * 1024;
    private const int StateLimit = 4 * 1024 * 1024;
    private const int HistoryLimit = 8 * 1024 * 1024;
    private const int MaxHistoryLog = 512 * 1024;
    private const int HistoryDataLimit = 256 * 1024;
    private const int HistoryRecordLimit = 1024 * 1024;
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(10);
    private static readonly HashSet<string> ScriptPatchGroups = new(StringComparer.Ordinal)
    {
        "Info", "info", "Run", "run", "Game", "game", "Update", "updates", "Shared"
    };

    private readonly string _script = Guid.NewGuid().ToString();
    private readonly string _user = Guid.NewGuid().ToString();
    private readonly string _account;
    private readonly string _statePath;
    private readonly string _historyPath;
    private readonly JsonObject _profileScript;
    private readonly JsonObject _profileUser;
    private readonly JsonObject _plans;
    private readonly string[] _redactions;
    private readonly string _packageName;
    private readonly string _module;
    private readonly string _scriptType;
    private readonly MasComponents.Package _package;
    private readonly string _channel;
    private readonly string _folder;
    private readonly string _pipeName = "YomoriMas_" + Guid.NewGuid().ToString("N");
    private FileStream? _lease;
    private JsonObject _state = new();
    private bool _locked;
    private bool _failed;
    private bool _cancelled;
    private string _scriptStatus = string.Empty;
    private readonly Dictionary<string, string> _userStatuses = new(StringComparer.Ordinal);
    private readonly List<string> _historyStatuses = new();
    private int _historyCount;
    private bool _historyWriteFailed;
    private int _childPid;
    private long _childStartUtcTicks;

    private MasRunHost(TaskConfig task, SecurityIdentifier sid)
    {
        _packageName = (task.MasPlugin ?? string.Empty).Trim();
        _package = MasComponents.Find(_packageName) ?? throw new InvalidOperationException("当前版本不支持该插件");
        _module = (_package.Module ?? string.Empty).Trim();
        _scriptType = (_package.ScriptType ?? string.Empty).Trim();
        if (!_package.SupportsExecution || !Token(_module, 64) || !Token(_scriptType, 80) ||
            !Hex(_package.Plugin.Hash) || !Hex(_package.Runtime.Hash))
            throw new InvalidOperationException("该插件未声明可用的 MAS 独立执行能力");
        if (!_package.Ready) throw new InvalidOperationException("请先在 MAS 插件中心安装本版组件");

        var raw = task.ReadMasProfileJson();
        if (string.IsNullOrWhiteSpace(raw)) throw new InvalidOperationException("请先配置 MAS 任务的脚本、账号和计划");
        if (raw.Length > ProfileLimit) throw new InvalidDataException("MAS 任务配置过大");
        JsonObject profile;
        try
        {
            profile = JsonNode.Parse(raw) as JsonObject ?? throw new JsonException();
        }
        catch (JsonException)
        {
            FailureLog.Write("mas.profile.invalid-json", level: FailureLog.Level.Warning);
            throw new InvalidDataException("MAS 任务配置不是有效的 JSON");
        }
        _profileScript = profile["script"]?.DeepClone().AsObject()
            ?? throw new InvalidDataException("MAS 任务配置缺少脚本参数");
        _profileUser = profile["user"]?.DeepClone().AsObject()
            ?? throw new InvalidDataException("MAS 任务配置缺少账号参数");
        _plans = profile["plans"]?.DeepClone().AsObject() ?? new JsonObject();
        _redactions = CollectSecrets(_profileUser);

        _channel = string.IsNullOrWhiteSpace(task.ChannelId) ? "local" : task.ChannelId.Trim();
        if (_channel.Length > 64 || _channel.Any(char.IsWhiteSpace) || _channel.Contains(':'))
            throw new InvalidDataException("MAS 任务通道标识无效");
        var selected = (task.ScriptPath ?? string.Empty).Trim();
        if (selected.Length == 0) throw new FileNotFoundException("找不到目标脚本，请重新选择");
        var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(selected));
        if (new Uri(full).IsUnc) throw new InvalidOperationException("请选择本机磁盘上的脚本");
        if (Directory.Exists(full))
            _folder = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        else if (File.Exists(full))
            _folder = Path.GetDirectoryName(full) ?? throw new FileNotFoundException("找不到目标脚本，请重新选择");
        else
            throw new FileNotFoundException("找不到目标脚本，请重新选择");
        if (string.IsNullOrEmpty(_folder) || !Directory.Exists(_folder) || new Uri(_folder).IsUnc)
            throw new InvalidOperationException("请选择本机磁盘上的脚本");

        // Account state and locks belong to the Windows account + installed script directory +
        // MAS account identity. Channels are deliberately excluded: two routes into the same
        // account must not write the same configuration concurrently.
        var identity = FirstText(_profileUser["uid"], _profileUser["info"]?["user_id"], _profileUser["info"]?["id"],
            _profileUser["info"]?["name"], _profileUser["Info"]?["Id"], _profileUser["Info"]?["Name"]) ?? _scriptType;
        var key = JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            sid.Value, _packageName, _folder.ToUpperInvariant(), identity
        });
        var hash = SHA256.HashData(key);
        _account = new Guid(hash.AsSpan(0, 16)).ToString();
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "MAS", "accounts");
        _statePath = Path.Combine(root, _account + ".json");
        _historyPath = Path.Combine(root, _account + ".history.jsonl");
        LoadState();
    }

    private static string[] CollectSecrets(JsonNode node)
    {
        var found = new List<string>();
        void Walk(JsonNode? current)
        {
            if (found.Count >= 32) return;
            if (current is JsonObject obj)
            {
                foreach (var (name, value) in obj)
                {
                    var lower = name.ToLowerInvariant();
                    if ((lower is "password" or "passwd" or "token" or "secret" or "id") &&
                        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) && text.Length >= 3 &&
                        !found.Contains(text, StringComparer.Ordinal))
                        found.Add(text);
                    else
                        Walk(value);
                }
            }
            else if (current is JsonArray array)
            {
                foreach (var item in array) Walk(item);
            }
        }
        Walk(node);
        // Replace longer values first so a password containing the account id cannot leak a suffix.
        found.Sort((left, right) => right.Length.CompareTo(left.Length));
        return found.ToArray();
    }

    private string Redact(string value)
    {
        foreach (var secret in _redactions)
            value = value.Replace(secret, "***", StringComparison.Ordinal);
        return value;
    }

    private static string? FirstText(params JsonNode?[] values)
    {
        foreach (var value in values)
        {
            if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                return text.Trim();
        }
        return null;
    }

    private static bool Token(string value, int max) =>
        value.Length > 0 && value.Length <= max &&
        char.IsAsciiLetter(value[0]) &&
        value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.');

    private static bool Hex(string? value) =>
        value is { Length: 64 } && value.All(ch => ch is >= 'a' and <= 'f' or >= '0' and <= '9');

    private static bool Name(string? value) =>
        value is { Length: > 0 and <= 64 } && (char.IsAsciiLetter(value[0]) || value[0] == '_') &&
        value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');

    private static JsonObject Object(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject existing) return existing;
        var created = new JsonObject();
        parent[name] = created;
        return created;
    }

    private void LoadState()
    {
        _state = new JsonObject { ["user"] = new JsonObject(), ["script"] = new JsonObject() };
        if (!File.Exists(_statePath)) return;
        var info = new FileInfo(_statePath);
        if (info.Length > StateLimit) throw new InvalidDataException("MAS 账号状态文件过大");
        JsonObject stored;
        try
        {
            stored = JsonNode.Parse(File.ReadAllBytes(_statePath)) as JsonObject ?? throw new JsonException();
        }
        catch (JsonException)
        {
            FailureLog.Write("mas.state.invalid-json", level: FailureLog.Level.Warning);
            throw new InvalidDataException("MAS 账号状态文件已损坏");
        }
        // Older builds stored user fields at the root. Keep reading them after upgrading, but
        // only retain fields still allowed by the current write-back whitelist.
        if (stored["user"] is JsonObject user && stored["script"] is JsonObject script)
        {
            _state["user"] = FilterStatePatch(user, "user");
            _state["script"] = FilterStatePatch(script, "script");
        }
        else
        {
            _state["user"] = FilterStatePatch(stored, "user");
        }
    }

    private void SaveState(JsonObject next)
    {
        var parent = Path.GetDirectoryName(_statePath)!;
        Directory.CreateDirectory(parent);
        var tmp = _statePath + ".tmp";
        File.WriteAllText(tmp, next.ToJsonString());
        File.Move(tmp, _statePath, overwrite: true);
        _state = next;
    }

    private static void ValidatePatchShape(JsonObject patch)
    {
        if (patch.Count == 0 || patch.Count > 16) throw new InvalidDataException("MAS 返回的配置回写范围无效");
        if (JsonSerializer.SerializeToUtf8Bytes(patch).Length > PatchLimit)
            throw new InvalidDataException("MAS 返回的配置回写过大");
        foreach (var (groupName, groupNode) in patch)
        {
            if (!Name(groupName) || groupNode is not JsonObject fields || fields.Count == 0 || fields.Count > 64)
                throw new InvalidDataException("MAS 返回的配置回写字段无效");
            foreach (var (fieldName, value) in fields)
            {
                if (!Name(fieldName) || value is null || SensitiveName(fieldName) ||
                    JsonSerializer.SerializeToUtf8Bytes(value).Length > PatchFieldLimit)
                    throw new InvalidDataException("MAS 返回的配置回写字段无效");
            }
        }
    }

    private static bool SensitiveName(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower.Contains("password") || lower.Contains("passwd") || lower.Contains("secret") ||
            lower.Contains("token") || lower.Contains("cookie") || lower.Contains("credential") ||
            lower.Contains("webhook") || lower.Contains("authorization");
    }

    private static bool IsString(JsonNode value, int max) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) && text.Length <= max;

    private static bool IsInt(JsonNode value, int min, int max) =>
        value is JsonValue scalar && scalar.TryGetValue<int>(out var number) && number >= min && number <= max;

    private static bool IsDate(JsonNode value)
    {
        return value is JsonValue scalar && scalar.TryGetValue<string>(out var text) && text.Length <= 64 &&
            DateTimeOffset.TryParse(text, out _);
    }

    private static bool IsJsonObjectText(JsonNode value, int max)
    {
        if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out var text) || text.Length > max) return false;
        try { return JsonNode.Parse(text) is JsonObject; }
        catch (JsonException)
        {
            FailureLog.Write("mas.patch.invalid-json", level: FailureLog.Level.Warning);
            return false;
        }
    }

    private static bool IsStatus(JsonNode value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) &&
        text is "成功" or "失败" or "运行中" or "维护中" or "未知";

    private static bool IsOkwwTaskName(JsonNode value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) &&
        text is "" or "DailyTask" or "CustomTask" or "MultiAccountConfigTask";

    private static bool IsIsoWeek(JsonNode value)
    {
        if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out var text) || text.Length != 8) return false;
        return char.IsAsciiDigit(text[0]) && char.IsAsciiDigit(text[1]) && char.IsAsciiDigit(text[2]) &&
            char.IsAsciiDigit(text[3]) && text[4] == '-' && text[5] == 'W' &&
            char.IsAsciiDigit(text[6]) && char.IsAsciiDigit(text[7]);
    }

    private static bool AllowedUserValue(string group, string field, JsonNode value)
    {
        return (group, field) switch
        {
            ("Data", "LastProxyDate") => IsDate(value),
            ("Data", "ProxyTimes") => IsInt(value, 0, 9999),
            ("Data", "LastProxyStatus") => IsStatus(value),
            ("Data", "LastTaskName") => IsOkwwTaskName(value),
            ("Data", "LastTaskIndex") => IsInt(value, 0, 9999),
            ("info", "remained_day") => IsInt(value, -1, 9999),
            ("OneDragon", "BossClaimCounts") => IsJsonObjectText(value, 65536),
            ("data", "last_proxy_date") => IsDate(value),
            ("data", "proxy_times") => IsInt(value, 0, 9999),
            ("data", "annihilation_completed_week") => IsIsoWeek(value),
            ("data", "cultivate_notice") => IsString(value, 1024),
            ("data", "custom_infrast") => IsJsonObjectText(value, 65536),
            ("data", "green_ticket_store_month") => IsDate(value),
            ("data", "infrast_plan_index") => IsInt(value, 0, 9999),
            ("data", "last_res_version") => IsString(value, 128),
            ("data", "stamina_pipeline_backup") => IsJsonObjectText(value, 65536),
            ("data", "stamina_pipeline_version") => IsInt(value, 0, 1),
            _ => false
        };
    }

    private static bool ReservedScriptField(string group, string field)
    {
        if (field.Equals("UseAdmin", StringComparison.OrdinalIgnoreCase)) return true;
        if (field.Equals("RootPath", StringComparison.OrdinalIgnoreCase)) return true;
        return group.Equals("info", StringComparison.OrdinalIgnoreCase) &&
            field.Equals("path", StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidatePatch(string scope, JsonObject patch)
    {
        ValidatePatchShape(patch);
        foreach (var (group, groupNode) in patch)
        {
            var fields = (JsonObject)groupNode!;

            if (scope == "user")
            {
                foreach (var (field, value) in fields)
                {
                    if (!AllowedUserValue(group, field, value!))
                        throw new InvalidDataException("MAS 返回的账号回写字段无效");
                }
                continue;
            }

            if (!ScriptPatchGroups.Contains(group))
                throw new InvalidDataException("MAS 返回的脚本回写范围无效");
            foreach (var (field, _) in fields)
            {
                if (ReservedScriptField(group, field))
                    throw new InvalidDataException("MAS 运行配置不允许改写保留字段");
            }
        }
    }

    private static JsonObject FilterStatePatch(JsonObject? source, string scope)
    {
        var filtered = new JsonObject();
        if (source is null) return filtered;
        foreach (var (group, groupNode) in source)
        {
            if (!Name(group) || groupNode is not JsonObject fields) continue;
            if (scope == "script" && !ScriptPatchGroups.Contains(group)) continue;
            JsonObject? kept = null;
            foreach (var (field, value) in fields)
            {
                if (!Name(field) || value is null || SensitiveName(field) ||
                    JsonSerializer.SerializeToUtf8Bytes(value).Length > PatchFieldLimit) continue;
                var allowed = scope == "user"
                    ? AllowedUserValue(group, field, value)
                    : !ReservedScriptField(group, field);
                if (!allowed) continue;
                kept ??= new JsonObject();
                kept[field] = value.DeepClone();
            }
            if (kept is { Count: > 0 }) filtered[group] = kept;
        }
        return filtered;
    }

    private static void MergeInto(JsonObject target, JsonObject patch)
    {
        foreach (var (group, fields) in patch)
        {
            var destination = Object(target, group);
            foreach (var (field, value) in fields!.AsObject())
                destination[field] = value?.DeepClone();
        }
    }

    private static SecurityIdentifier Identity(Process process, int session, bool limited)
    {
        if (process.SessionId != session || !OpenProcessToken(process.SafeHandle, 8, out var token))
            throw new UnauthorizedAccessException("无法核对 MAS 会话身份");
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        {
            if (limited && (!GetTokenInformation(token, 20, out var elevated, 4, out _) || elevated != 0))
                throw new UnauthorizedAccessException("MAS 执行器需要普通用户令牌");
            return identity.User ?? throw new UnauthorizedAccessException();
        }
    }

    internal static TaskConfig Bind(TaskConfig task, int pid, int session, Func<bool> current, CancellationToken lifetime)
    {
        if (pid <= 0 || session <= 0 || !current()) throw new InvalidOperationException("通道代理已变更");
        using var peer = Process.GetProcessById(pid);
        var sid = Identity(peer, session, false);
        var host = new MasRunHost(task, sid);
        if (!Token(host._packageName, 80) || !Token(host._module, 64))
            throw new InvalidOperationException("MAS 组件标识无效");
        var bound = task.Clone();
        // The target agent only needs the selected component metadata; never forward the
        // controller-encrypted profile to another machine or into agent logs.
        bound.MasProfileJson = null;
        bound.ScriptPath = Path.Combine(host._package.Runtime.DirectoryPath, "python.exe");
        bound.UseArgs = true;
        bound.Args = "-I -B -X utf8 -m yomori_worker " + host._pipeName +
            " --mas-package " + host._packageName +
            " --mas-module " + host._module +
            " --mas-runtime " + host._package.Runtime.Hash +
            " --mas-hash " + host._package.Plugin.Hash;
        bound.WaitMode = WaitModes.DirectProcess;
        if (!File.Exists(bound.ScriptPath) || !host._package.Ready)
            throw new InvalidOperationException("MAS 运行时尚未安装完整，请重新安装组件");
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance | PipeAccessRights.Synchronize, AccessControlType.Allow));
        using var owner = WindowsIdentity.GetCurrent();
        acl.AddAccessRule(new PipeAccessRule(owner.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        var pipe = NamedPipeServerStreamAcl.Create(host._pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 65536, 65536, acl);
        _ = Task.Run(() => host.ServeAsync(pipe, sid, session, current, lifetime));
        return bound;
    }

    private JsonObject Request()
    {
        return new JsonObject
        {
            ["type"] = "run",
            ["module"] = _module,
            ["plugin_package"] = _packageName,
            ["plugin_hash"] = _package.Plugin.Hash,
            ["global_statistics"] = false,
            ["plans"] = _plans.DeepClone(),
            ["game"] = null,
            ["config"] = ProjectScript(),
            ["tree"] = new JsonObject
            {
                ["task"] = Guid.NewGuid().ToString(),
                ["task_info"] = new JsonObject(),
                ["script"] = _script,
                ["queued"] = false,
                ["info"] = new JsonObject
                {
                    ["script_id"] = Guid.NewGuid().ToString(),
                    ["script_type"] = _scriptType,
                    ["name"] = _scriptType,
                    ["execution_session"] = new JsonObject { ["kind"] = "local_user", ["channel_id"] = _channel }
                },
                ["users"] = new JsonObject
                {
                    [_user] = new JsonObject { ["user_id"] = _account, ["name"] = UserDisplayName() }
                }
            }
        };
    }

    private string UserDisplayName()
    {
        var name = FirstText(_profileUser["info"]?["name"], _profileUser["Info"]?["Name"], _profileUser["name"]);
        return string.IsNullOrWhiteSpace(name) || name.Length > 80 ? _scriptType : name;
    }

    private JsonObject ProjectScript()
    {
        var config = (JsonObject)_profileScript.DeepClone();
        // Persisted patches are applied first; controller-enforced constraints are written last
        // so old state or a runtime patch can never redirect the selected installation or request
        // elevation for the ordinary-token Worker.
        if (_state["script"] is JsonObject scriptPatch) MergeInto(config, (JsonObject)scriptPatch.DeepClone());
        if (_scriptType.Equals("BetterGI", StringComparison.OrdinalIgnoreCase))
        {
            Object(config, "Info")["RootPath"] = _folder;
            Object(config, "Run")["UseAdmin"] = false;
        }
        else if (_scriptType.Equals("Okww", StringComparison.OrdinalIgnoreCase))
        {
            Object(config, "Info")["RootPath"] = _folder;
        }
        else if (_scriptType.Equals("MAA", StringComparison.OrdinalIgnoreCase))
        {
            Object(config, "info")["path"] = _folder;
        }
        return config;
    }

    private JsonObject UserSnapshot()
    {
        var snapshot = (JsonObject)_profileUser.DeepClone();
        // Keep compatibility with profiles created before Yomori projected the full user model.
        if (_scriptType.Equals("BetterGI", StringComparison.OrdinalIgnoreCase))
        {
            var data = Object(snapshot, "Data");
            data["LastProxyDate"] ??= "2000-01-01T00:00:00+04:00";
            data["ProxyTimes"] ??= 0;
            data["LastProxyStatus"] ??= "未知";
            Object(snapshot, "info")["remained_day"] ??= -1;
            Object(snapshot, "OneDragon")["BossClaimCounts"] ??= "{}";
        }
        if (_state["user"] is JsonObject userPatch) MergeInto(snapshot, (JsonObject)userPatch.DeepClone());
        return snapshot;
    }

    private object AcquireAccount()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
        try
        {
            _lease = new FileStream(_statePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 32)
        {
            FailureLog.Write("mas.account.busy", level: FailureLog.Level.Info);
            return "busy";
        }
        _locked = true;
        try
        {
            LoadState();
            return new
            {
                snapshot = UserSnapshot(),
                plans = _plans.DeepClone(),
                statistics = false
            };
        }
        catch
        {
            FailureLog.Write("mas.account.acquire", level: FailureLog.Level.Warning);
            ReleaseAccount();
            throw;
        }
    }

    private void ReleaseAccount()
    {
        _lease?.Dispose();
        _lease = null;
        _locked = false;
    }

    private void SavePatch(string scope, JsonObject patch)
    {
        ValidatePatch(scope, patch);
        var next = (JsonObject)_state.DeepClone();
        var branch = Object(next, scope);
        MergeInto(branch, patch);
        SaveState(next);
    }

    private JsonObject RecordHistory(JsonObject input, bool single)
    {
        var status = input["status"] is JsonValue statusNode && statusNode.TryGetValue<string>(out var statusText)
            ? statusText : string.Empty;
        if (status is not ("success" or "error" or "skipped" or "cancelled"))
            throw new InvalidDataException("MAS 历史记录状态无效");

        static string Text(JsonObject source, string name, int max, string fallback)
        {
            if (source[name] is not JsonValue node || !node.TryGetValue<string>(out var text))
                return fallback;
            if (text is null || text.Length > max) throw new InvalidDataException("MAS 历史记录字段无效");
            return text;
        }

        static string RawText(JsonObject source, string name, string fallback)
        {
            return source[name] is JsonValue node && node.TryGetValue<string>(out var text) && text is not null
                ? text : fallback;
        }

        var time = Text(input, "time", 64, DateTimeOffset.UtcNow.ToString("o"));
        if (!DateTimeOffset.TryParse(time, out _)) throw new InvalidDataException("MAS 历史记录时间无效");
        var username = Text(input, "username", 256, UserDisplayName());
        var scriptName = Text(input, "script_name", 256, _scriptType);
        var rawMessage = RawText(input, "message", string.Empty);
        var rawLogs = RawText(input, "logs", string.Empty);

        JsonObject data;
        if (input["data"] is null) data = new JsonObject();
        else if (input["data"] is JsonObject supplied &&
                 JsonSerializer.SerializeToUtf8Bytes(supplied).Length <= HistoryDataLimit)
            data = (JsonObject)supplied.DeepClone();
        else
            throw new InvalidDataException("MAS 历史记录数据无效");

        var message = Redact(rawMessage);
        if (message.Length > 4000) message = message[..4000];
        var logs = Redact(rawLogs);
        if (logs.Length > MaxHistoryLog) logs = logs[^MaxHistoryLog..];

        // Rebuild from the fixed schema: arbitrary worker fields never enter persisted history
        // or the reply returned to the plugin.
        var record = new JsonObject
        {
            ["time"] = time,
            ["username"] = username,
            ["script_name"] = scriptName,
            ["status"] = status,
            ["message"] = message,
            ["logs"] = logs,
            ["data"] = data,
            ["attachments"] = new JsonArray(),
            ["storage_errors"] = new JsonArray()
        };
        if (single) record["id"] = Guid.NewGuid().ToString();
        var recordBytes = JsonSerializer.SerializeToUtf8Bytes(record);
        if (recordBytes.Length > HistoryRecordLimit)
        {
            var keep = Math.Max(0, logs.Length - (recordBytes.Length - HistoryRecordLimit) - 128);
            logs = keep == 0 ? string.Empty : logs[^keep..];
            record["logs"] = logs;
            recordBytes = JsonSerializer.SerializeToUtf8Bytes(record);
            if (recordBytes.Length > HistoryRecordLimit)
                throw new InvalidDataException("MAS 历史记录过大");
        }
        _historyCount++;
        _historyStatuses.Add(status);
        if (status == "error") _failed = true;
        else if (status == "cancelled") _cancelled = true;

        try
        {
            var dir = Path.GetDirectoryName(_historyPath)!;
            Directory.CreateDirectory(dir);
            if (File.Exists(_historyPath) && new FileInfo(_historyPath).Length + recordBytes.Length + 16 > HistoryLimit)
                File.Move(_historyPath, _historyPath + ".1", overwrite: true);
            File.AppendAllText(_historyPath, record.ToJsonString() + Environment.NewLine);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // History persistence failure must not silently turn a failed run into success.
            _historyWriteFailed = true;
            FailureLog.Write("mas.history.write", error, level: FailureLog.Level.Warning);
            if (single) return new JsonObject
            {
                ["save_error"] = new JsonObject
                {
                    ["record_id"] = null,
                    ["record_saved"] = false,
                    ["errors"] = new JsonArray(new JsonObject
                    {
                        ["stage"] = "write", ["error_type"] = error.GetType().Name,
                        ["recovered"] = false, ["message"] = "宿主历史存储异常"
                    })
                }
            };
        }
        return record;
    }

    private object? Dispatch(string method, JsonObject data)
    {
        var uid = data["uid"] is JsonValue idNode && idNode.TryGetValue<string>(out var idText) ? idText : null;
        switch (method)
        {
            case "try_user" when uid == _user:
                return _locked ? "busy" : AcquireAccount();
            case "try_group":
                if (data["uids"] is not JsonArray uids || uids.Count != 1 ||
                    (string?)uids[0] != _user)
                    throw new InvalidDataException("当前 MAS 任务仅支持单账号执行");
                if (_locked) return "busy";
                return new Dictionary<string, object> { [_user] = AcquireAccount() };
            case "patch_user" when uid == _user && _locked:
                SavePatch("user", data["patch"] as JsonObject ?? throw new InvalidDataException("MAS 回写缺少字段"));
                return null;
            case "patch_script" when uid == _script && _locked:
                SavePatch("script", data["patch"] as JsonObject ?? throw new InvalidDataException("MAS 回写缺少字段"));
                return null;
            case "release_user" when uid == _user:
                ReleaseAccount();
                return null;
            case "acquire_user_game" when uid == _user && _locked:
                return new JsonObject { ["game"] = null };
            case "release_user_game" when uid == _user && _locked:
                return null;
            case "record_history" when uid == _user && _locked:
                return RecordHistory(data["record"] as JsonObject ?? throw new InvalidDataException("MAS 历史记录无效"), single: true);
            case "user_history" when uid == _user && _locked:
                if (data["records"] is JsonArray records)
                {
                    foreach (var item in records)
                    {
                        if (item is JsonObject record) RecordHistory(record, single: false);
                    }
                }
                return null;
            case "used_slots":
                return Array.Empty<int>();
            case "notice":
            case "local_notice":
            case "maintenance":
                return null;
            case "statistics":
            case "notify":
            case "proxy_result":
                return new
                {
                    attempted = false, queued = false, succeeded = Array.Empty<string>(), failed = Array.Empty<string>(),
                    succeeded_ids = Array.Empty<string>(), failures = Array.Empty<string>()
                };
            default:
                throw new InvalidDataException("当前 MAS 任务需要尚未支持的宿主服务：" + method);
        }
    }

    private void ObserveStatus(string uid, string status)
    {
        if (status.Length == 0 || status.Length > 64) throw new InvalidDataException("MAS 状态事件无效");
        if (uid == _script) _scriptStatus = status;
        else if (uid == _user) _userStatuses[uid] = status;
    }

    private static bool BadStatus(string status) =>
        status.Contains("异常", StringComparison.Ordinal) || status.Contains("失败", StringComparison.Ordinal) ||
        status.Contains("错误", StringComparison.Ordinal) || status is "error" or "failed";

    private static bool CancelledStatus(string status) =>
        status.Contains("取消", StringComparison.Ordinal) || status is "cancelled" or "canceled" or "stopped";

    private bool Settle(string code)
    {
        if (code == "cancelled" || _cancelled || CancelledStatus(_scriptStatus) ||
            _userStatuses.Values.Any(CancelledStatus))
            return false;
        if (code != "ok" || _failed || _historyWriteFailed) return false;
        if (_scriptStatus.Length == 0 || _userStatuses.Count == 0) return false;
        if (BadStatus(_scriptStatus) || _userStatuses.Values.Any(BadStatus)) return false;
        var skipped = _scriptStatus == "跳过";
        if (!skipped && _scriptStatus != "完成") return false;
        var statuses = _userStatuses.Values;
        if (!skipped && !statuses.Any(status => status is "完成" or "跳过")) return false;
        if (skipped && !statuses.All(status => status is "跳过" or "完成")) return false;
        if (_historyCount > 0 && !_historyStatuses.Any(status => status is "success" or "skipped")) return false;
        return true;
    }

    private static async Task SendAsync(Stream pipe, object value, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (bytes.Length > Limit) throw new InvalidDataException("MAS 宿主帧过大");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length);
        await pipe.WriteAsync(header, token).ConfigureAwait(false);
        await pipe.WriteAsync(bytes, token).ConfigureAwait(false);
    }

    private static async Task<JsonObject> ReceiveAsync(Stream pipe, CancellationToken token)
    {
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadInt32BigEndian(header);
        if (size is <= 0 or > Limit) throw new InvalidDataException("MAS 宿主帧长度无效");
        var body = new byte[size];
        await pipe.ReadExactlyAsync(body, token).ConfigureAwait(false);
        try
        {
            return JsonNode.Parse(body) as JsonObject ?? throw new InvalidDataException("MAS 宿主帧不是对象");
        }
        catch (JsonException)
        {
            FailureLog.Write("mas.worker.invalid-json", level: FailureLog.Level.Warning);
            throw new InvalidDataException("MAS 宿主帧不是有效 JSON");
        }
    }

    private static void TryKillChild(int pid, long startUtcTicks)
    {
        if (pid <= 0 || startUtcTicks <= 0) return;
        try
        {
            using var child = Process.GetProcessById(pid);
            if (Math.Abs(child.StartTime.ToUniversalTime().Ticks - startUtcTicks) > TimeSpan.FromSeconds(2).Ticks)
                return;
            child.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            FailureLog.Write("mas.worker.kill-skipped", level: FailureLog.Level.Info);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, SecurityIdentifier sid, int session, Func<bool> current, CancellationToken lifetime)
    {
        using var stream = pipe;
        var stopSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lifetimeRegistration = lifetime.Register(() => stopSignal.TrySetResult(true));
        using var poll = new Timer(_ => { if (!current()) stopSignal.TrySetResult(true); }, null, 250, 250);
        using var readCts = new CancellationTokenSource();
        var stopSent = false;
        var stoppedBeforeConnect = false;
        var terminalSeen = false;
        try
        {
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(lifetime))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(60));
                var wait = pipe.WaitForConnectionAsync(connect.Token);
                var stop = await Task.WhenAny(wait, stopSignal.Task).ConfigureAwait(false);
                if (stop == stopSignal.Task)
                {
                    stoppedBeforeConnect = true;
                    stopSignal.Task.GetAwaiter().GetResult();
                    throw new OperationCanceledException();
                }
                await wait.ConfigureAwait(false);
            }
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime))
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(30));
                if (!current() || !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid))
                    throw new UnauthorizedAccessException("无法核对 MAS 执行器身份");
                using var child = Process.GetProcessById(checked((int)pid));
                var runtime = Path.GetFullPath(Path.Combine(_package.Runtime.DirectoryPath, "python.exe"));
                if (!sid.Equals(Identity(child, session, true)) || !string.Equals(
                        Path.GetFullPath(child.MainModule?.FileName ?? string.Empty), runtime, StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("MAS 执行器身份或解释器路径不符");
                _childPid = child.Id;
                _childStartUtcTicks = child.StartTime.ToUniversalTime().Ticks;
                var token = Guid.NewGuid().ToString("N");
                await SendAsync(pipe, new { type = "hello", version = 1, token }, handshake.Token).ConfigureAwait(false);
                var ready = await ReceiveAsync(pipe, handshake.Token).ConfigureAwait(false);
                if ((string?)ready["type"] != "ready" || (string?)ready["token"] != token ||
                    (int?)ready["version"] != 1 || (int?)ready["pid"] != child.Id || !current())
                    throw new UnauthorizedAccessException("MAS 执行器握手不匹配");
                await SendAsync(pipe, Request(), handshake.Token).ConfigureAwait(false);
            }

            var stopTask = stopSignal.Task;
            while (true)
            {
                if (!stopSent && (lifetime.IsCancellationRequested || !current()))
                    stopSignal.TrySetResult(true);
                var reading = ReceiveAsync(pipe, readCts.Token);
                if (!stopSent)
                {
                    var first = await Task.WhenAny(reading, stopTask).ConfigureAwait(false);
                    if (first == stopTask)
                    {
                        stopSent = true;
                        try
                        {
                            using var send = CancellationTokenSource.CreateLinkedTokenSource(readCts.Token);
                            send.CancelAfter(TimeSpan.FromSeconds(3));
                            await SendAsync(pipe, new { type = "stop_requested" }, send.Token).ConfigureAwait(false);
                        }
                        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
                        {
                            FailureLog.Write("mas.worker.stop-send", level: FailureLog.Level.Info);
                        }
                        readCts.CancelAfter(StopGrace);
                    }
                }
                var frame = await reading.ConfigureAwait(false);
                switch ((string?)frame["type"])
                {
                    case "status":
                        ObserveStatus((string?)frame["uid"] ?? string.Empty, ((string?)frame["status"] ?? string.Empty).Trim());
                        break;
                    case "call":
                        var method = (string?)frame["method"] ?? string.Empty;
                        if (method.Length is 0 or > 64) throw new InvalidDataException("MAS 宿主调用名称无效");
                        var result = Dispatch(method, frame["data"] as JsonObject ?? new JsonObject());
                        await SendAsync(pipe, new { type = "reply", id = frame["id"], value = result }, readCts.Token).ConfigureAwait(false);
                        break;
                    case "terminal":
                        terminalSeen = true;
                        var ok = Settle((string?)frame["code"] ?? string.Empty);
                        await SendAsync(pipe, new { type = "settled", ok }, readCts.Token).ConfigureAwait(false);
                        return;
                    case "log":
                    case "current":
                    case "analysis":
                    case "details":
                    case "account_admission":
                        // Worker state is intentionally not written into controller task files.
                        break;
                    default:
                        throw new InvalidDataException("MAS 执行器发送了未知帧");
                }
            }
        }
        catch (OperationCanceledException) when (stopSent || stoppedBeforeConnect || readCts.IsCancellationRequested || lifetime.IsCancellationRequested)
        {
            FailureLog.Write(stopSent && !terminalSeen ? "mas.worker.stop-timeout" : "mas.worker.cancelled",
                level: FailureLog.Level.Info);
        }
        catch (OperationCanceledException)
        {
            FailureLog.Write("mas.worker.connect-timeout", level: FailureLog.Level.Info);
        }
        catch (Exception error) when (error is EndOfStreamException or IOException)
        {
            FailureLog.Write("mas.worker.exited", level: FailureLog.Level.Info);
        }
        catch (UnauthorizedAccessException error)
        {
            FailureLog.Write("mas.worker.rejected", error);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException)
        {
            FailureLog.Write("mas.worker.protocol", error);
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.worker", error);
        }
        finally
        {
            poll.Dispose();
            if (stopSent && !terminalSeen) TryKillChild(_childPid, _childStartUtcTicks);
            ReleaseAccount();
        }
    }
}
