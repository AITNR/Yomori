using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.Http;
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
    private const int MaxUsers = 32;
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(60);

    private sealed class UserSlot
    {
        internal string Uid = string.Empty;
        internal JsonObject Profile = new();
        internal string Identity = string.Empty;
        internal string AccountKey = string.Empty;
        internal string StatePath = string.Empty;
        internal string HistoryPath = string.Empty;
        internal string NotificationsPath = string.Empty;
        internal string LockPath = string.Empty;
        internal FileStream? Lease;
        internal bool Locked;
        internal JsonObject State = new();
        internal bool GameAcquired;
        internal string UserStatus = string.Empty;
        internal List<string> HistoryStatuses = new();
        internal int HistoryCount;
        internal bool HistoryWriteFailed;
        internal bool Failed;
        internal bool Cancelled;
    }

    private sealed class ProtocolProgress
    {
        internal bool StopSent;
        internal bool TerminalSeen;
        internal string TerminalCode = string.Empty;
        internal bool TerminalSettled;
    }

    private readonly string _script = Guid.NewGuid().ToString();
    private readonly string _scriptType;
    private readonly string _scriptName;
    private readonly string _packageName;
    private readonly string _module;
    private readonly string _pluginHash;
    private readonly string _runtimeHash;
    private readonly MasComponents.Package _package;
    private readonly string _channel;
    private readonly string _folder;
    private readonly string _scriptFile;
    private readonly bool _remote;
    private readonly JsonObject _profileScript;
    private readonly JsonObject _plans;
    private readonly Dictionary<string, UserSlot> _users = new(StringComparer.Ordinal);
    private readonly string _accountRoot;
    private readonly string _scriptStatePath;
    private readonly string _scriptLockPath;
    private readonly string[] _redactions;
    private readonly string _pipeName = "YomoriMas_" + Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _stateGate = new();
    private MasHostServices? _services;
    private volatile bool _terminalSeen;
    private JsonObject _scriptPatch = new();
    private MasHostSchema? _schema;
    private string _scriptStatus = string.Empty;
    private readonly List<string> _historyStatuses = new();
    private int _historyCount;
    private bool _historyWriteFailed;
    private bool _failed;
    private bool _cancelled;
    private bool _locked;
    private int _childPid;
    private long _childStartUtcTicks;

    private MasRunHost(TaskConfig task, SecurityIdentifier sid, bool remote)
    {
        _remote = remote;
        _packageName = (task.MasPlugin ?? string.Empty).Trim();
        _package = (_remote ? MasComponents.FindTarget(_packageName) : MasComponents.Find(_packageName))
            ?? throw new InvalidOperationException("当前版本不支持该插件");
        _module = (_package.Module ?? string.Empty).Trim();
        _scriptType = (_package.ScriptType ?? string.Empty).Trim();
        if (!_package.SupportsExecution || !Token(_module, 64) || !Token(_scriptType, 80) ||
            !Hex(_package.Plugin.Hash) || !Hex(_package.Runtime.Hash))
            throw new InvalidOperationException("该插件未声明可用的 MAS 独立执行能力");
        _pluginHash = _package.Plugin.Hash;
        _runtimeHash = _package.Runtime.Hash;
        if (!remote && !_package.Ready)
            throw new InvalidOperationException("请先在 MAS 插件中心安装本版组件");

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
        var defaultUser = profile["user"]?.DeepClone().AsObject()
            ?? throw new InvalidDataException("MAS 任务配置缺少账号参数");
        _plans = profile["plans"]?.DeepClone().AsObject() ?? new JsonObject();
        _redactions = CollectSecrets(profile);

        _channel = string.IsNullOrWhiteSpace(task.ChannelId) ? "local" : task.ChannelId.Trim();
        if (_channel.Length > 64 || _channel.Any(char.IsWhiteSpace) || _channel.Contains(':'))
            throw new InvalidDataException("MAS 任务通道标识无效");
        _scriptName = ScriptDisplayName();
        var selected = (task.ScriptPath ?? string.Empty).Trim();
        if (selected.Length == 0) throw new FileNotFoundException("找不到目标脚本，请重新选择");
        if (MasScriptPathProjection.IsOkNte(_scriptType))
        {
            var resolved = remote
                ? MasScriptPathProjection.ResolveRemoteOkNte(selected, _profileScript)
                : MasScriptPathProjection.ResolveLocalOkNte(selected, _profileScript);
            _folder = resolved.Folder;
            _scriptFile = resolved.ScriptFile;
        }
        else
        {
            var rootIsFile = _package.Editor?.ScriptRootIsFile == true;
            _folder = remote ? RemoteFolder(selected, rootIsFile) : LocalFolder(selected, rootIsFile);
            _scriptFile = string.Empty;
        }

        _accountRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "MAS", "accounts");
        var scriptsRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "MAS", "scripts");
        var scriptHash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            "script", sid.Value, _packageName, _folder.ToUpperInvariant()
        }));
        var scriptKey = new Guid(scriptHash.AsSpan(0, 16)).ToString();
        _scriptStatePath = Path.Combine(scriptsRoot, scriptKey + ".json");
        _scriptLockPath = _scriptStatePath + ".lock";

        BuildUsers(profile, defaultUser, sid);
        LoadScriptPatch();
    }

    private static string LocalFolder(string selected, bool rootIsFile)
    {
        var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(selected));
        if (new Uri(full).IsUnc) throw new InvalidOperationException("请选择本机磁盘上的脚本");
        if (rootIsFile)
        {
            if (File.Exists(full)) return full;
            throw new FileNotFoundException("找不到目标脚本，请重新选择");
        }
        if (Directory.Exists(full))
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (File.Exists(full))
            return Path.GetDirectoryName(full) ?? throw new FileNotFoundException("找不到目标脚本，请重新选择");
        throw new FileNotFoundException("找不到目标脚本，请重新选择");
    }

    // Remote paths belong to the target machine. Validate and split them lexically only.
    private static string RemoteFolder(string selected, bool rootIsFile)
    {
        var normalized = selected.Replace('/', '\\').Trim();
        while (normalized.StartsWith(@"\\?\", StringComparison.Ordinal) && normalized.Length > 4)
            normalized = normalized[4..];
        if (normalized.Length > 1024) throw new InvalidDataException("目标机器上的脚本路径无效");
        if (rootIsFile)
        {
            if (normalized.Length > 3) normalized = normalized.TrimEnd('\\');
            if (normalized.Length == 0 || normalized == "\\" ||
                (normalized.Length == 2 && normalized[1] == ':'))
                throw new InvalidDataException("目标机器上的脚本路径无效");
            return normalized;
        }
        if (normalized.Length > 3)
            normalized = normalized.TrimEnd('\\');
        var separator = normalized.LastIndexOf('\\');
        var name = separator >= 0 ? normalized[(separator + 1)..] : normalized;
        string folder;
        if (name.Contains('.'))
            folder = separator > 0 ? normalized[..separator] : string.Empty;
        else
            folder = normalized;
        if (folder.Length == 0 || folder == "\\" || (folder.Length == 2 && folder[1] == ':'))
            folder += "\\";
        if (string.IsNullOrWhiteSpace(folder)) throw new InvalidDataException("目标机器上的脚本路径无效");
        var full = folder.Length > 0 && folder[^1] == '\\' && folder.Length > 3
            ? folder.TrimEnd('\\')
            : folder;
        if (full.Length == 0) throw new InvalidDataException("目标机器上的脚本路径无效");
        return full;
    }

    private string ScriptDisplayName()
    {
        if (_package.Editor is { HasScriptName: true } editor)
        {
            var value = FirstText(_profileScript[editor.ScriptNameGroup]?[editor.ScriptNameField],
                _profileScript["Info"]?["Name"], _profileScript["info"]?["name"]);
            if (!string.IsNullOrWhiteSpace(value)) return value.Length <= 200 ? value : value[..200];
        }
        return _scriptType;
    }

    private void BuildUsers(JsonObject profile, JsonObject defaultUser, SecurityIdentifier sid)
    {
        var users = profile["users"] as JsonObject;
        if (users is { Count: > 0 })
        {
            if (users.Count > MaxUsers) throw new InvalidDataException("MAS 任务账号数量过多");
            foreach (var (uid, node) in users)
            {
                if (!Token(uid, 64) || node is not JsonObject user)
                    throw new InvalidDataException("MAS 任务账号配置无效");
                AddUserSlot(uid, user, sid);
            }
            return;
        }
        AddUserSlot(Guid.NewGuid().ToString(), defaultUser, sid);
    }

    private void AddUserSlot(string uid, JsonObject user, SecurityIdentifier sid)
    {
        var identity = FirstText(user["uid"], user["info"]?["user_id"], user["info"]?["id"],
            user["info"]?["name"], user["Info"]?["Id"], user["Info"]?["Name"]);
        if (string.IsNullOrWhiteSpace(identity))
            identity = FindIdentityText(user) ?? _scriptType;
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            sid.Value, _packageName, _folder.ToUpperInvariant(), identity
        }));
        var account = new Guid(hash.AsSpan(0, 16)).ToString();
        if (_users.Values.Any(slot => string.Equals(slot.AccountKey, account, StringComparison.OrdinalIgnoreCase)))
        {
            hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[]
            {
                sid.Value, _packageName, _folder.ToUpperInvariant(), identity, uid
            }));
            account = new Guid(hash.AsSpan(0, 16)).ToString();
        }
        var slot = new UserSlot
        {
            Uid = uid,
            Profile = (JsonObject)user.DeepClone(),
            Identity = identity,
            AccountKey = account,
            StatePath = Path.Combine(_accountRoot, account + ".json"),
            HistoryPath = Path.Combine(_accountRoot, account + ".history.jsonl"),
            NotificationsPath = Path.Combine(_accountRoot, account + ".notifications.jsonl"),
            LockPath = Path.Combine(_accountRoot, account + ".lock"),
            State = new JsonObject { ["user"] = new JsonObject() },
        };
        _users.Add(uid, slot);
    }

    private static string? FindIdentityText(JsonNode? node, int depth = 0)
    {
        if (depth > 4 || node is not JsonObject obj) return null;
        foreach (var (name, value) in obj)
        {
            var lower = name.ToLowerInvariant();
            if (lower is "password" or "passwd" or "token" or "secret" or "cookie") continue;
            if (lower is "id" or "user_id" or "uid" or "account_id" or "accountid" or "name")
            {
                if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text) &&
                    !string.IsNullOrWhiteSpace(text) && lower != "name")
                    return text.Trim();
            }
        }
        foreach (var (name, value) in obj)
        {
            if (name.ToLowerInvariant() is "password" or "passwd" or "token" or "secret" or "cookie") continue;
            if (value is JsonObject nested)
            {
                var found = FindIdentityText(nested, depth + 1);
                if (!string.IsNullOrWhiteSpace(found)) return found;
            }
        }
        foreach (var (name, value) in obj)
        {
            if (!string.Equals(name, "name", StringComparison.OrdinalIgnoreCase)) continue;
            if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text) &&
                !string.IsNullOrWhiteSpace(text))
                return text.Trim();
        }
        return null;
    }

    private static string[] CollectSecrets(JsonNode node)
    {
        var found = new List<string>();
        void Walk(JsonNode? current)
        {
            if (found.Count >= 64) return;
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
        value is { Length: > 0 and <= 96 } && (char.IsAsciiLetter(value[0]) || value[0] == '_') &&
        value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');

    private static JsonObject Object(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject existing) return existing;
        var created = new JsonObject();
        parent[name] = created;
        return created;
    }

    private static JsonObject FilterFallback(JsonObject source, string scope)
    {
        var filtered = new JsonObject();
        foreach (var (group, groupNode) in source)
        {
            if (!Name(group) || groupNode is not JsonObject fields) continue;
            JsonObject? kept = null;
            foreach (var (field, value) in fields)
            {
                if (!Name(field) || value is null || SensitiveName(field) ||
                    JsonSerializer.SerializeToUtf8Bytes(value).Length > PatchFieldLimit)
                    continue;
                kept ??= new JsonObject();
                kept[field] = value.DeepClone();
            }
            if (kept is { Count: > 0 }) filtered[group] = kept;
        }
        return filtered;
    }

    private void LoadScriptPatch()
    {
        _scriptPatch = new JsonObject();
        if (File.Exists(_scriptStatePath))
        {
            var info = new FileInfo(_scriptStatePath);
            if (info.Length > StateLimit)
            {
                FailureLog.Write("mas.script-state.too-large", level: FailureLog.Level.Warning);
                return;
            }
            try
            {
                var stored = JsonNode.Parse(File.ReadAllBytes(_scriptStatePath)) as JsonObject
                    ?? throw new JsonException();
                if (stored["script"] is JsonObject patch)
                    _scriptPatch = FilterFallback(patch, "script");
                return;
            }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
            {
                FailureLog.Write("mas.script-state.invalid-json", error, level: FailureLog.Level.Warning);
                return;
            }
        }
        // Older builds stored script result patches in each account state file. Preserve them
        // once until the shared script state is written, then filter by the live plugin schema.
        foreach (var slot in _users.Values)
        {
            if (!File.Exists(slot.StatePath)) continue;
            try
            {
                var info = new FileInfo(slot.StatePath);
                if (info.Length > StateLimit) continue;
                if (JsonNode.Parse(File.ReadAllBytes(slot.StatePath)) is not JsonObject stored) continue;
                if (stored["script"] is JsonObject legacy)
                {
                    _scriptPatch = FilterFallback(legacy, "script");
                    TryWriteMigratedScriptState(_scriptPatch);
                    break;
                }
            }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
            {
                FailureLog.Write("mas.script-state.legacy-read", error, level: FailureLog.Level.Info);
            }
        }
    }

    private void TryWriteMigratedScriptState(JsonObject patch)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_scriptStatePath)!);
            var document = new JsonObject { ["script"] = patch.DeepClone() };
            var temp = _scriptStatePath + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(document));
            File.Move(temp, _scriptStatePath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.script-state.migrate", error, level: FailureLog.Level.Warning);
        }
    }

    private JsonObject ReadScriptPatchFile()
    {
        if (!File.Exists(_scriptStatePath)) return (JsonObject)_scriptPatch.DeepClone();
        var stored = JsonNode.Parse(File.ReadAllBytes(_scriptStatePath)) as JsonObject;
        return stored?["script"] is JsonObject patch ? (JsonObject)patch.DeepClone() : new JsonObject();
    }

    private FileStream AcquireScriptLock()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_scriptLockPath)!);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (true)
        {
            try
            {
                return new FileStream(_scriptLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when ((error.HResult & 0xffff) == 32)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    FailureLog.Write("mas.script-state.busy", error, level: FailureLog.Level.Warning);
                    throw new InvalidOperationException("MAS 脚本配置正在被其他任务回写");
                }
                Thread.Sleep(50);
            }
        }
    }

    private void SaveScriptPatch(JsonObject patch)
    {
        ValidatePatch("script", patch);
        using var lease = AcquireScriptLock();
        JsonObject current;
        try
        {
            current = ReadScriptPatchFile();
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.script-state.load", error, level: FailureLog.Level.Warning);
            throw new InvalidOperationException("MAS 脚本配置状态文件无法读取");
        }
        var next = (JsonObject)current.DeepClone();
        MergeInto(next, patch);
        if (_schema is { } schema)
            next = schema.FilterState(next, "script");
        var document = new JsonObject { ["script"] = next.DeepClone() };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document);
        if (bytes.Length > StateLimit) throw new InvalidDataException("MAS 脚本配置状态过大");
        var directory = Path.GetDirectoryName(_scriptStatePath)!;
        Directory.CreateDirectory(directory);
        var temp = _scriptStatePath + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, _scriptStatePath, overwrite: true);
        _scriptPatch = next;
    }

    private List<(string Group, string Field)> ReservedUserFields()
    {
        var fields = new List<(string Group, string Field)>();
        if (_package.Editor is not { } editor) return fields;
        void Add(string group, string field)
        {
            if (group.Length > 0 && field.Length > 0 && !fields.Contains((group, field)))
                fields.Add((group, field));
        }
        Add(editor.AccountGroup, editor.AccountNameField);
        Add(editor.AccountGroup, editor.AccountIdField);
        Add(editor.AccountGroup, editor.AccountPasswordField);
        Add(editor.AccountGroup, editor.AccountEnabledField);
        Add(editor.AccountGroup, editor.AccountPlanField);
        Add(editor.AccountPlanJsonGroup, editor.AccountPlanJsonField);
        return fields;
    }

    private void HandleSchema(JsonObject frame)
    {
        if (_schema is not null) throw new InvalidDataException("MAS 执行器重复发送宿主配置描述");
        var schema = MasHostSchema.Parse(frame, _module, _scriptType, _pluginHash, ReservedUserFields());
        _schema = schema;
        _scriptPatch = schema.FilterState(_scriptPatch, "script");
        foreach (var slot in _users.Values)
        {
            if (slot.State["user"] is JsonObject userPatch)
                slot.State["user"] = schema.FilterState(new JsonObject { ["user"] = userPatch }, "user")["user"] as JsonObject
                    ?? new JsonObject();
        }
    }

    private static string UserDisplayName(JsonObject user, string fallback)
    {
        var name = FirstText(user["info"]?["name"], user["Info"]?["Name"], user["name"], user["Name"]);
        return string.IsNullOrWhiteSpace(name) || name.Length > 80 ? fallback : name;
    }

    private JsonObject Request()
    {
        var (setting, proxy) = _services?.WorkerRequestSettings(_remote)
            ?? (MasHostServices.BuildWorkerSetting(null), null);
        var treeUsers = new JsonObject();
        foreach (var slot in _users.Values)
        {
            treeUsers[slot.Uid] = new JsonObject
            {
                ["user_id"] = slot.AccountKey,
                ["name"] = UserDisplayName(slot.Profile, _scriptType),
            };
        }
        return new JsonObject
        {
            ["type"] = "run",
            ["module"] = _module,
            ["plugin_package"] = _packageName,
            ["plugin_hash"] = _pluginHash,
            ["global_statistics"] = false,
            ["setting"] = setting,
            ["proxy"] = proxy is null ? null : JsonValue.Create(proxy),
            ["plans"] = _plans.DeepClone(),
            ["game"] = null,
            ["config"] = ProjectScript(),
            ["yomori_script_root"] = _folder,
            ["tree"] = new JsonObject
            {
                ["task"] = Guid.NewGuid().ToString(),
                ["task_info"] = new JsonObject
                {
                    ["name"] = _scriptName,
                    ["mode"] = "AutoProxy"
                },
                ["script"] = _script,
                ["queued"] = false,
                ["info"] = new JsonObject
                {
                    ["script_id"] = Guid.NewGuid().ToString(),
                    ["script_type"] = _scriptType,
                    ["name"] = _scriptName,
                    ["execution_session"] = new JsonObject { ["kind"] = "local_user", ["channel_id"] = _channel }
                },
                ["users"] = treeUsers
            }
        };
    }

    private JsonObject ProjectScript()
    {
        var config = (JsonObject)_profileScript.DeepClone();
        // Persisted patches are applied first; controller-enforced constraints are written last
        // so old state or a runtime patch can never redirect the selected installation or request
        // elevation for the ordinary-token Worker.
        if (_scriptPatch is { Count: > 0 }) MergeInto(config, (JsonObject)_scriptPatch.DeepClone());
        if (_schema is { } schema)
        {
            config = schema.Project(config, script: true);
            ApplyScriptConstraints(config, schema);
        }
        else if (MasScriptPathProjection.IsOkNte(_scriptType))
        {
            // 首次 run 请求早于 host_schema；OkNte 的双路径必须在发给 Worker 前就保持一致。
            if (string.IsNullOrWhiteSpace(_scriptFile))
                throw new NotSupportedException("OkNte 缺少可从任务脚本路径投影的程序文件");
            Object(config, "Info")["RootPath"] = _folder;
            Object(config, "Script")["ScriptPath"] = _scriptFile;
        }
        return config;
    }

    private void ApplyScriptConstraints(JsonObject config, MasHostSchema schema)
    {
        if (schema.ScriptRoot is { } root && !string.IsNullOrWhiteSpace(_folder))
            Object(config, root.Group)[root.Field] = _folder;
        if (MasScriptPathProjection.IsOkNte(_scriptType))
        {
            if (string.IsNullOrWhiteSpace(_scriptFile))
                throw new NotSupportedException("OkNte 缺少可从任务脚本路径投影的程序文件");
            MasScriptPathProjection.ApplyOkNte(config, _folder, _scriptFile,
                source => schema.Project(source, script: true));
        }
        foreach (var (group, field) in schema.ElevationFields)
            Object(config, group)[field] = false;
    }

    private static JsonObject ExtractReportPolicy(JsonObject user, out bool statistics)
    {
        statistics = false;
        var policy = new JsonObject();
        var fields = user["notify"] as JsonObject ?? user["Notify"] as JsonObject;
        if (fields is null) return policy;
        bool? enabled = null;
        bool? sendStatistic = null;
        foreach (var (name, value) in fields)
        {
            var lower = name.ToLowerInvariant();
            if (lower is "enabled" or "if_send_statistic" or "if_send_drop_statistics" or
                "if_send_inventory" or "if_send_six_star")
            {
                if (value is JsonValue scalar && scalar.TryGetValue<bool>(out var flag) &&
                    !policy.ContainsKey(lower))
                {
                    policy[lower] = flag;
                    if (lower == "enabled") enabled = flag;
                    if (lower == "if_send_statistic") sendStatistic = flag;
                }
            }
            else if (lower == "push_log_mode" && !policy.ContainsKey(lower))
            {
                if (value is JsonValue scalar && scalar.TryGetValue<string>(out var mode) &&
                    mode is "关闭" or "逐条" or "汇总")
                    policy[lower] = mode;
            }
        }
        statistics = enabled == true && sendStatistic == true;
        return policy;
    }

    private (JsonObject Snapshot, JsonObject Policy, bool Statistics) BuildUserSnapshot(UserSlot slot)
    {
        var merged = (JsonObject)slot.Profile.DeepClone();
        if (slot.State["user"] is JsonObject patch)
            MergeInto(merged, (JsonObject)patch.DeepClone());
        var policy = ExtractReportPolicy(merged, out var statistics);
        var snapshot = _schema is { } schema ? schema.Project(merged, script: false) : merged;
        return (snapshot, policy, statistics);
    }

    private JsonObject SnapshotResult(UserSlot slot)
    {
        var (snapshot, policy, statistics) = BuildUserSnapshot(slot);
        return new JsonObject
        {
            ["plans"] = _plans.DeepClone(),
            ["snapshot"] = snapshot,
            ["report_policy"] = policy,
            ["statistics"] = statistics,
        };
    }

    private bool ReservedScriptField(string group, string field)
    {
        var schema = _schema;
        if (schema is null) return true;
        if (MasScriptPathProjection.IsReservedScriptField(_scriptType, group, field)) return true;
        if (schema.ScriptRoot is { } root && root.Group == group && root.Field == field) return true;
        if (schema.ElevationFields.Any(item => item.Group == group && item.Field == field)) return true;
        return false;
    }

    private bool IsReservedUserField(string group, string field)
    {
        var schema = _schema;
        return schema is null || !schema.AllowsWrite("user", group, field);
    }

    private static bool SensitiveName(string name) => MasHostSchema.IsSensitiveName(name);

    private static void ValidatePatchShape(JsonObject patch)
    {
        if (patch.Count == 0 || patch.Count > 64) throw new InvalidDataException("MAS 返回的配置回写范围无效");
        if (JsonSerializer.SerializeToUtf8Bytes(patch).Length > PatchLimit)
            throw new InvalidDataException("MAS 返回的配置回写过大");
        foreach (var (groupName, groupNode) in patch)
        {
            if (!Name(groupName) || groupNode is not JsonObject fields || fields.Count == 0 || fields.Count > 256)
                throw new InvalidDataException("MAS 返回的配置回写字段无效");
            foreach (var (fieldName, value) in fields)
            {
                if (!Name(fieldName) ||
                    (value is not null && JsonSerializer.SerializeToUtf8Bytes(value).Length > PatchFieldLimit))
                    throw new InvalidDataException("MAS 返回的配置回写字段无效");
            }
        }
    }

    private void ValidatePatch(string scope, JsonObject patch)
    {
        ValidatePatchShape(patch);
        foreach (var (group, groupNode) in patch)
        {
            var fields = (JsonObject)groupNode!;
            foreach (var (field, value) in fields)
            {
                if (scope == "script")
                {
                    if (ReservedScriptField(group, field))
                        throw new InvalidDataException("MAS 运行配置不允许改写保留字段");
                    if (_schema is { } scriptSchema)
                    {
                        if (scriptSchema.ValidateValue("script", group, field, value) is { } error)
                            throw new InvalidDataException(error);
                    }
                    else
                    {
                        throw new InvalidDataException("MAS 执行器未提供配置描述，无法写入脚本配置");
                    }
                    continue;
                }
                if (IsReservedUserField(group, field))
                    throw new InvalidDataException("MAS 运行配置不允许改写账号输入字段");
                if (_schema is { } userSchema)
                {
                    if (userSchema.ValidateValue("user", group, field, value) is { } error)
                        throw new InvalidDataException(error);
                }
                else
                {
                    throw new InvalidDataException("MAS 执行器未提供配置描述，无法写入账号配置");
                }
            }
        }
    }

    private static void MergeInto(JsonObject target, JsonObject patch)
    {
        foreach (var (group, fields) in patch)
        {
            if (fields is not JsonObject source) continue;
            var destination = Object(target, group);
            foreach (var (field, value) in source)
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
        var host = new MasRunHost(task, sid, remote: false);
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
            " --mas-runtime " + host._runtimeHash +
            " --mas-hash " + host._pluginHash;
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

    /// <summary>
    /// Cross-machine host over an already authenticated duplex stream. The caller owns the
    /// stream, target identity verification and the default-off feature gate. This path never
    /// probes controller-local component, script or process paths; failures throw.
    /// </summary>
    internal static async Task RunRemoteAsync(TaskConfig task, SecurityIdentifier sid, Stream duplex, CancellationToken cancellationToken)
    {
        if (task is null) throw new ArgumentNullException(nameof(task));
        if (sid is null) throw new ArgumentNullException(nameof(sid));
        if (duplex is null || !duplex.CanRead || !duplex.CanWrite)
            throw new ArgumentException("MAS 远端执行流不可用", nameof(duplex));
        var host = new MasRunHost(task, sid, remote: true);
        await host.ServeRemoteAsync(duplex, cancellationToken).ConfigureAwait(false);
    }

    private async Task ServeRemoteAsync(Stream duplex, CancellationToken lifetime)
    {
        var progress = new ProtocolProgress();
        MasHostServices? services = null;
        try
        {
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime))
            {
                handshake.CancelAfter(HandshakeTimeout);
                var token = Guid.NewGuid().ToString("N");
                await SendAsync(duplex, new { type = "hello", version = 1, token }, handshake.Token).ConfigureAwait(false);
                var ready = await ReceiveAsync(duplex, handshake.Token).ConfigureAwait(false);
                if ((string?)ready["type"] != "ready" || (string?)ready["token"] != token ||
                    (int?)ready["version"] != 1 || ready["pid"] is not JsonValue pidValue ||
                    !pidValue.TryGetValue<int>(out var pid) || pid <= 0)
                    throw new UnauthorizedAccessException("MAS 远端执行器握手不匹配");
                services = MasHostServices.CreateDefault(remote: true);
                _services = services;
                await SendAsync(duplex, Request(), handshake.Token).ConfigureAwait(false);
            }
            await PumpAsync(duplex, progress, static () => true, lifetime).ConfigureAwait(false);
            if (!progress.TerminalSettled)
            {
                if (progress.TerminalCode == "cancelled")
                    throw new OperationCanceledException("MAS 远端执行已取消");
                throw new InvalidOperationException("MAS 远端任务未通过业务终态校验");
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            FailureLog.Write("mas.remote.cancelled", level: FailureLog.Level.Info);
            throw;
        }
        catch (OperationCanceledException error)
        {
            FailureLog.Write("mas.remote.handshake-timeout", error, level: FailureLog.Level.Info);
            throw new TimeoutException("MAS 远端执行器握手超时", error);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            FailureLog.Write("mas.remote.protocol", error, level: FailureLog.Level.Warning);
            throw;
        }
        finally
        {
            _services = null;
            try
            {
                if (services is not null) await services.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                ReleaseAllLeases();
            }
        }
    }

    private async Task SendAsync(Stream pipe, object value, CancellationToken token, bool allowTerminal = false)
    {
        await _writeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_terminalSeen && !allowTerminal) return;
            await SendCoreAsync(pipe, value, token).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static async Task SendCoreAsync(Stream pipe, object value, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (bytes.Length > Limit) throw new InvalidDataException("MAS 宿主帧过大");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length);
        await pipe.WriteAsync(header, token).ConfigureAwait(false);
        await pipe.WriteAsync(bytes, token).ConfigureAwait(false);
        await pipe.FlushAsync(token).ConfigureAwait(false);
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
        var progress = new ProtocolProgress();
        var stoppedBeforeConnect = false;
        MasHostServices? services = null;
        try
        {
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(lifetime))
            {
                var stopConnect = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var lifetimeRegistration = lifetime.Register(() => stopConnect.TrySetResult(true));
                using var pollConnect = new Timer(_ => { if (!current()) stopConnect.TrySetResult(true); }, null, 250, 250);
                connect.CancelAfter(TimeSpan.FromSeconds(60));
                var wait = pipe.WaitForConnectionAsync(connect.Token);
                var stop = await Task.WhenAny(wait, stopConnect.Task).ConfigureAwait(false);
                if (stop == stopConnect.Task)
                {
                    stoppedBeforeConnect = true;
                    throw new OperationCanceledException();
                }
                await wait.ConfigureAwait(false);
            }
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime))
            {
                handshake.CancelAfter(HandshakeTimeout);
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
                services = MasHostServices.CreateDefault(remote: false);
                _services = services;
                await SendAsync(pipe, Request(), handshake.Token).ConfigureAwait(false);
            }
            await PumpAsync(pipe, progress, current, lifetime).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (progress.StopSent && !progress.TerminalSeen)
        {
            FailureLog.Write("mas.worker.stop-timeout", level: FailureLog.Level.Info);
        }
        catch (OperationCanceledException) when (progress.StopSent || stoppedBeforeConnect || lifetime.IsCancellationRequested)
        {
            FailureLog.Write("mas.worker.cancelled", level: FailureLog.Level.Info);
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
            if (_childPid > 0 && !progress.TerminalSeen) TryKillChild(_childPid, _childStartUtcTicks);
            _services = null;
            try
            {
                if (services is not null) await services.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                ReleaseAllLeases();
            }
        }
    }

    private async Task PumpAsync(Stream pipe, ProtocolProgress progress, Func<bool> current, CancellationToken lifetime)
    {
        _terminalSeen = false;
        var stopSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lifetimeRegistration = lifetime.Register(() => stopSignal.TrySetResult(true));
        using var poll = new Timer(_ => { if (!current()) stopSignal.TrySetResult(true); }, null, 250, 250);
        using var readCts = new CancellationTokenSource();
        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(readCts.Token);
        var inflight = new Dictionary<long, Task>();
        var inflightGate = new object();
        long nextCall = 0;

        async Task Track(Func<Task> action)
        {
            var id = ++nextCall;
            var task = action();
            lock (inflightGate) inflight[id] = task;
            _ = task.ContinueWith(_ =>
            {
                lock (inflightGate) inflight.Remove(id);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            await Task.CompletedTask.ConfigureAwait(false);
        }

        async Task DrainCalls()
        {
            callCts.Cancel();
            Task[] pending;
            lock (inflightGate) pending = inflight.Values.ToArray();
            if (pending.Length == 0) return;
            try
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Individual call handlers record failures and never fault the pump.
                FailureLog.Write("mas.host.drain-failed", level: FailureLog.Level.Info);
            }
        }

        try
        {
            while (true)
            {
                if (!progress.StopSent && (lifetime.IsCancellationRequested || !current()))
                    stopSignal.TrySetResult(true);
                var reading = ReceiveAsync(pipe, readCts.Token);
                if (!progress.StopSent)
                {
                    var first = await Task.WhenAny(reading, stopSignal.Task).ConfigureAwait(false);
                    if (first == stopSignal.Task)
                    {
                        progress.StopSent = true;
                        callCts.Cancel();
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
                    case "host_schema":
                        lock (_stateGate) HandleSchema(frame);
                        break;
                    case "status":
                        lock (_stateGate)
                            ObserveStatus((string?)frame["uid"] ?? string.Empty,
                                ((string?)frame["status"] ?? string.Empty).Trim());
                        break;
                    case "call":
                    {
                        var method = (string?)frame["method"] ?? string.Empty;
                        if (method.Length is 0 or > 64) throw new InvalidDataException("MAS 宿主调用名称无效");
                        if (!frame.ContainsKey("id")) throw new InvalidDataException("MAS 宿主调用缺少标识");
                        var captured = (JsonObject)frame.DeepClone();
                        await Track(() => DispatchCallAsync(pipe, captured, callCts.Token)).ConfigureAwait(false);
                        break;
                    }
                    case "terminal":
                    {
                        await _writeGate.WaitAsync(readCts.Token).ConfigureAwait(false);
                        try
                        {
                            progress.TerminalSeen = true;
                            _terminalSeen = true;
                        }
                        finally
                        {
                            _writeGate.Release();
                        }
                        progress.TerminalCode = (string?)frame["code"] ?? string.Empty;
                        await DrainCalls().ConfigureAwait(false);
                        bool settled;
                        lock (_stateGate) settled = Settle(progress.TerminalCode);
                        progress.TerminalSettled = settled;
                        await SendAsync(pipe, new { type = "settled", ok = settled }, readCts.Token,
                            allowTerminal: true).ConfigureAwait(false);
                        return;
                    }
                    case "pong":
                        break;
                    case "recovery":
                        if (frame["event"] is not JsonObject)
                            throw new InvalidDataException("MAS 安装恢复事件无效");
                        break;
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
        finally
        {
            callCts.Cancel();
            Task[] pending;
            lock (inflightGate) pending = inflight.Values.ToArray();
            if (pending.Length > 0)
            {
                try
                {
                    await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    FailureLog.Write("mas.host.call-drain-timeout", level: FailureLog.Level.Info);
                }
            }
            _terminalSeen = false;
        }
    }

    private async Task DispatchCallAsync(Stream pipe, JsonObject frame, CancellationToken token)
    {
        var id = frame["id"]?.DeepClone();
        var method = (string?)frame["method"] ?? string.Empty;
        var data = frame["data"] as JsonObject ?? new JsonObject();
        object? result = null;
        string? error = null;
        using var call = CancellationTokenSource.CreateLinkedTokenSource(token);
        call.CancelAfter(CallTimeout);
        try
        {
            result = await DispatchAsync(method, data, call.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            FailureLog.Write("mas.host.call-cancelled", level: FailureLog.Level.Info);
            return;
        }
        catch (OperationCanceledException)
        {
            FailureLog.Write("mas.host.call-timeout", level: FailureLog.Level.Warning);
            error = "MAS 宿主调用超时";
        }
        catch (Exception callError) when (callError is InvalidDataException or InvalidOperationException or
            NotSupportedException or UnauthorizedAccessException or ArgumentException)
        {
            FailureLog.Write("mas.host.call-rejected", callError, level: FailureLog.Level.Warning);
            error = callError.Message;
        }
        catch (Exception callError) when (callError is IOException or HttpRequestException or TimeoutException or
            JsonException)
        {
            FailureLog.Write("mas.host.call-failed", level: FailureLog.Level.Warning,
                code: callError.GetType().Name.GetHashCode(StringComparison.Ordinal));
            error = "MAS 宿主服务暂不可用";
        }
        catch (Exception callError)
        {
            FailureLog.Write("mas.host.call-failed", callError, level: FailureLog.Level.Warning);
            error = "MAS 宿主处理调用失败";
        }
        try
        {
            if (error is null)
                await SendAsync(pipe, new { type = "reply", id, value = result }, token).ConfigureAwait(false);
            else
                await SendAsync(pipe, new { type = "reply", id, error }, token).ConfigureAwait(false);
        }
        catch (Exception sendError) when (sendError is IOException or OperationCanceledException or ObjectDisposedException)
        {
            FailureLog.Write("mas.host.reply", level: FailureLog.Level.Info);
        }
    }

    private UserSlot? FindSlot(string uid) => _users.TryGetValue(uid, out var slot) ? slot : null;

    private UserSlot RequireLockedUser(string uid)
    {
        var slot = FindSlot(uid) ?? throw new InvalidOperationException("MAS 账号租约无效");
        if (!slot.Locked) throw new InvalidOperationException("MAS 账号未持有租约");
        return slot;
    }

    private UserSlot? FindSlotByAccountId(string? accountId)
    {
        if (string.IsNullOrEmpty(accountId)) return null;
        return _users.Values.FirstOrDefault(slot =>
            string.Equals(slot.AccountKey, accountId, StringComparison.OrdinalIgnoreCase));
    }

    private object TryUser(string uid)
    {
        var slot = FindSlot(uid) ?? throw new InvalidDataException("MAS 账号标识无效");
        if (slot.Locked) throw new InvalidOperationException("账号已持锁");
        if (!TryAcquireLease(slot)) return "busy";
        try
        {
            return SnapshotResult(slot);
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.account.snapshot", error, level: FailureLog.Level.Warning);
            ReleaseLease(slot);
            throw;
        }
    }

    private object TryGroup(JsonArray uids)
    {
        if (uids.Count == 0 || uids.Count > MaxUsers) throw new InvalidDataException("MAS 账号分组无效");
        var keys = new List<string>(uids.Count);
        foreach (var item in uids)
        {
            if (item is not JsonValue scalar || !scalar.TryGetValue<string>(out var uid) ||
                !Token(uid, 64) || keys.Contains(uid, StringComparer.Ordinal))
                throw new InvalidDataException("MAS 账号分组标识无效");
            keys.Add(uid);
        }
        if (_users.Values.Any(slot => slot.Locked))
            throw new InvalidOperationException("MAS 账号分组尚未释放");
        var acquired = new List<UserSlot>();
        var rows = new JsonObject();
        try
        {
            // Lock in a stable order so overlapping groups cannot livelock across hosts.
            foreach (var uid in keys.OrderBy(key => key, StringComparer.Ordinal))
            {
                if (!_users.TryGetValue(uid, out var slot)) continue;
                if (slot.Locked) throw new InvalidOperationException("账号已持锁");
                if (!TryAcquireLease(slot))
                {
                    foreach (var held in acquired) ReleaseLease(held);
                    return "busy";
                }
                acquired.Add(slot);
            }
            foreach (var uid in keys)
            {
                if (!_users.TryGetValue(uid, out var slot))
                {
                    rows[uid] = null;
                    continue;
                }
                rows[uid] = SnapshotResult(slot);
            }
            return rows;
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.group.acquire", error, level: FailureLog.Level.Warning);
            foreach (var held in acquired) ReleaseLease(held);
            throw;
        }
    }

    private bool TryAcquireLease(UserSlot slot)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(slot.StatePath)!);
        try
        {
            slot.Lease = new FileStream(slot.LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) when ((error.HResult & 0xffff) == 32)
        {
            FailureLog.Write("mas.account.busy", level: FailureLog.Level.Info);
            return false;
        }
        slot.Locked = true;
        _locked = true;
        try
        {
            LoadUserState(slot);
            return true;
        }
        catch
        {
            FailureLog.Write("mas.account.acquire", level: FailureLog.Level.Warning);
            ReleaseLease(slot);
            throw;
        }
    }

    private void ReleaseLease(UserSlot slot)
    {
        slot.GameAcquired = false;
        slot.Lease?.Dispose();
        slot.Lease = null;
        slot.Locked = false;
        _locked = _users.Values.Any(item => item.Locked);
    }

    private void ReleaseAllLeases()
    {
        foreach (var slot in _users.Values)
        {
            if (slot.Locked || slot.Lease is not null) ReleaseLease(slot);
        }
        _locked = false;
    }

    private void LoadUserState(UserSlot slot)
    {
        slot.State = new JsonObject { ["user"] = new JsonObject() };
        if (!File.Exists(slot.StatePath)) return;
        var info = new FileInfo(slot.StatePath);
        if (info.Length > StateLimit) throw new InvalidDataException("MAS 账号状态文件过大");
        JsonObject stored;
        try
        {
            stored = JsonNode.Parse(File.ReadAllBytes(slot.StatePath)) as JsonObject ?? throw new JsonException();
        }
        catch (JsonException)
        {
            FailureLog.Write("mas.state.invalid-json", level: FailureLog.Level.Warning);
            throw new InvalidDataException("MAS 账号状态文件已损坏");
        }
        JsonObject userPatch;
        if (stored["user"] is JsonObject user && stored["script"] is JsonObject)
            userPatch = user;
        else if (stored["user"] is JsonObject modernUser)
            userPatch = modernUser;
        else
            userPatch = stored;
        slot.State["user"] = _schema is { } schema
            ? schema.FilterState(new JsonObject { ["user"] = userPatch }, "user")["user"] as JsonObject ?? new JsonObject()
            : FilterFallback(userPatch, "user");
    }

    private void SaveUserState(UserSlot slot, JsonObject next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(slot.StatePath)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next);
        if (bytes.Length > StateLimit) throw new InvalidDataException("MAS 账号状态文件过大");
        var temp = slot.StatePath + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, slot.StatePath, overwrite: true);
        slot.State = next;
    }

    private void SaveUserPatch(UserSlot slot, JsonObject patch)
    {
        ValidatePatch("user", patch);
        var next = new JsonObject
        {
            ["user"] = slot.State["user"] is JsonObject user ? (JsonObject)user.DeepClone() : new JsonObject()
        };
        MergeInto((JsonObject)next["user"]!, patch);
        if (_schema is { } schema)
            next["user"] = schema.FilterState(new JsonObject { ["user"] = next["user"] }, "user")["user"] as JsonObject
                ?? new JsonObject();
        SaveUserState(slot, next);
    }

    private JsonObject RecordHistory(UserSlot slot, JsonObject input, bool single)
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

        var rawTime = Text(input, "time", 64, DateTimeOffset.UtcNow.ToString("o"));
        if (!DateTimeOffset.TryParse(rawTime, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                out var parsedTime))
            throw new InvalidDataException("MAS 历史记录时间无效");
        var time = parsedTime.ToString("o", CultureInfo.InvariantCulture);
        var username = UserDisplayName(slot.Profile, _scriptType);
        if (username.Length > 256) username = username[..256];
        var scriptName = string.IsNullOrWhiteSpace(_scriptName) ? _scriptType : _scriptName;
        if (scriptName.Length > 256) scriptName = scriptName[..256];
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
            ["storage_errors"] = new JsonArray(),
            ["storage_error_count"] = 0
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
        slot.HistoryCount++;
        _historyStatuses.Add(status);
        slot.HistoryStatuses.Add(status);
        if (status == "error")
        {
            _failed = true;
            slot.Failed = true;
        }
        else if (status == "cancelled")
        {
            _cancelled = true;
            slot.Cancelled = true;
        }

        try
        {
            var dir = Path.GetDirectoryName(slot.HistoryPath)!;
            Directory.CreateDirectory(dir);
            if (File.Exists(slot.HistoryPath) && new FileInfo(slot.HistoryPath).Length + recordBytes.Length + 16 > HistoryLimit)
                File.Move(slot.HistoryPath, slot.HistoryPath + ".1", overwrite: true);
            File.AppendAllText(slot.HistoryPath, record.ToJsonString() + Environment.NewLine);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // History persistence failure must not silently turn a failed run into success.
            _historyWriteFailed = true;
            slot.HistoryWriteFailed = true;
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

    private void AppendNotification(UserSlot? slot, string kind, string title, string body)
    {
        if (slot is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(slot.NotificationsPath)!);
            var line = new JsonObject
            {
                ["time"] = DateTimeOffset.UtcNow.ToString("o"),
                ["kind"] = kind,
                ["title"] = Redact(title),
                ["message"] = Redact(body),
            }.ToJsonString();
            if (File.Exists(slot.NotificationsPath) && new FileInfo(slot.NotificationsPath).Length + line.Length + 16 > HistoryLimit)
                File.Move(slot.NotificationsPath, slot.NotificationsPath + ".1", overwrite: true);
            File.AppendAllText(slot.NotificationsPath, line + Environment.NewLine);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.notification.write", error, level: FailureLog.Level.Warning);
        }
    }

    private static string NoticeText(JsonObject notice, string name, int max)
    {
        if (notice[name] is JsonValue scalar && scalar.TryGetValue<string>(out var text) && text is not null)
            return text.Length <= max ? text : text[..max];
        return string.Empty;
    }

    private static (string Title, string Body) ExtractNotification(JsonObject data)
    {
        var payload = data["payload"] as JsonObject;
        if (payload is null) return (string.Empty, string.Empty);
        var title = NoticeText(payload, "title", 200);
        var body = NoticeText(payload, "text", 4000);
        if (body.Length == 0) body = NoticeText(payload, "markdown", 4000);
        if (body.Length == 0) body = NoticeText(payload, "html", 4000);
        if (body.Length == 0 && payload["summary"] is JsonObject summary)
            body = NoticeText(summary, "text", 4000);
        if (title.Length == 0 && payload["summary"] is JsonObject summaryTitle)
            title = NoticeText(summaryTitle, "title", 200);
        if (title.Length == 0) title = NoticeText(payload, "body_title", 200);
        return (title, body);
    }

    private JsonObject DeliveryResult(bool ok)
    {
        var result = new JsonObject
        {
            ["attempted"] = 1,
            ["queued"] = false,
            ["succeeded"] = new JsonArray(),
            ["failed"] = new JsonArray(),
            ["succeeded_ids"] = new JsonArray(),
            ["failures"] = new JsonArray(),
        };
        var succeeded = (JsonArray)result["succeeded"]!;
        var failed = (JsonArray)result["failed"]!;
        var succeededIds = (JsonArray)result["succeeded_ids"]!;
        var failures = (JsonArray)result["failures"]!;
        if (ok)
        {
            succeeded.Add(JsonValue.Create("系统通知"));
            succeededIds.Add(JsonValue.Create("system"));
        }
        else
        {
            failed.Add(JsonValue.Create("系统通知"));
            failures.Add(new JsonObject
            {
                ["label"] = "系统通知",
                ["stage"] = "send",
                ["kind"] = "unavailable",
                ["retryable"] = false,
                ["target_id"] = "system",
                ["attempts"] = 1,
                ["error_type"] = "Unavailable",
            });
        }
        return result;
    }

    private static JsonObject EmptyDeliveryResult() => new()
    {
        ["attempted"] = 0,
        ["queued"] = false,
        ["succeeded"] = new JsonArray(),
        ["failed"] = new JsonArray(),
        ["succeeded_ids"] = new JsonArray(),
        ["failures"] = new JsonArray(),
    };

    private UserSlot? DefaultNotificationSlot() =>
        _users.Values.FirstOrDefault(item => item.Locked) ?? _users.Values.FirstOrDefault();

    private object? DeliverNotification(string kind, string title, string body, UserSlot? slot = null)
    {
        slot ??= DefaultNotificationSlot();
        var safeTitle = Redact(title);
        var safeBody = Redact(body);
        if (safeTitle.Length == 0 && safeBody.Length == 0)
            return EmptyDeliveryResult();
        AppendNotification(slot, kind, safeTitle, safeBody);
        var shown = NotificationService.ShowSummary(
            safeTitle.Length > 0 ? safeTitle : "MAS 通知",
            safeBody.Length > 0 ? safeBody : safeTitle,
            "mas");
        return DeliveryResult(shown);
    }

    private UserSlot? NotificationSlotFor(JsonObject data)
    {
        string? accountId = data["uid"] is JsonValue uidNode && uidNode.TryGetValue<string>(out var uid)
            ? uid
            : data["user_id"] is JsonValue userIdNode && userIdNode.TryGetValue<string>(out var userId)
                ? userId
                : null;
        if (accountId is null && data["targets"] is JsonArray targets)
        {
            foreach (var item in targets)
            {
                if (item is JsonObject target && (string?)target["scope"] == "user" &&
                    target["uid"] is JsonValue targetUid &&
                    targetUid.TryGetValue<string>(out var value))
                {
                    accountId = value;
                    break;
                }
            }
        }
        if (accountId is not null)
        {
            var slot = FindSlotByAccountId(accountId);
            if (slot != null && slot.Locked) return slot;
        }
        return DefaultNotificationSlot();
    }

    private string ProxyResultBody(JsonObject data)
    {
        var report = data["report"] as JsonObject;
        if (report is null) return "MAS 代理结果已生成";
        var lines = new List<string>();
        var start = NoticeText(report, "start_time", 64);
        var end = NoticeText(report, "end_time", 64);
        if (start.Length > 0) lines.Add("开始：" + start);
        if (end.Length > 0) lines.Add("结束：" + end);
        if (report["completed_count"] is JsonValue completedNode &&
            completedNode.TryGetValue<int>(out var completed) &&
            report["uncompleted_count"] is JsonValue uncompletedNode &&
            uncompletedNode.TryGetValue<int>(out var uncompleted))
            lines.Add($"完成 {completed}，未完成 {uncompleted}");
        var result = NoticeText(report, "result", 4000);
        if (result.Length > 0) lines.Add(result);
        return lines.Count > 0 ? string.Join("\n", lines) : "MAS 代理结果已生成";
    }

    private async Task<object?> DispatchAsync(string method, JsonObject data, CancellationToken token)
    {
        if (method == "maintenance")
        {
            var services = _services ?? throw new InvalidOperationException("MAS 宿主服务尚未就绪");
            return await services.HandleMaintenanceAsync(data, token).ConfigureAwait(false);
        }
        lock (_stateGate)
        {
            return Dispatch(method, data);
        }
    }

    private object? Dispatch(string method, JsonObject data)
    {
        var uid = data["uid"] is JsonValue idNode && idNode.TryGetValue<string>(out var idText) ? idText : null;
        switch (method)
        {
            case "try_user":
                if (uid is null) throw new InvalidDataException("MAS 账号标识无效");
                return TryUser(uid);
            case "try_group":
                if (data["uids"] is not JsonArray uids)
                    throw new InvalidDataException("MAS 账号分组无效");
                return TryGroup(uids);
            case "patch_user":
            {
                var slot = RequireLockedUser(uid ?? throw new InvalidDataException("MAS 账号标识无效"));
                SaveUserPatch(slot, data["patch"] as JsonObject ?? throw new InvalidDataException("MAS 回写缺少字段"));
                return null;
            }
            case "patch_script" when uid == _script && _locked:
                SaveScriptPatch(data["patch"] as JsonObject ?? throw new InvalidDataException("MAS 回写缺少字段"));
                return null;
            case "release_user":
            {
                var slot = FindSlot(uid ?? throw new InvalidDataException("MAS 账号标识无效"))
                    ?? throw new InvalidDataException("MAS 账号标识无效");
                if (!slot.Locked) throw new InvalidOperationException("MAS 账号租约无效");
                ReleaseLease(slot);
                return null;
            }
            case "acquire_user_game":
            {
                var slot = RequireLockedUser(uid ?? throw new InvalidDataException("MAS 账号标识无效"));
                if (slot.GameAcquired) throw new InvalidOperationException("MAS 账号设备已占用");
                if (UserGameConfigured(slot.Profile))
                    return new JsonObject { ["unsupported"] = "当前宿主不支持由 MAS 接管游戏与模拟器设备" };
                slot.GameAcquired = true;
                return new JsonObject { ["game"] = null };
            }
            case "release_user_game":
            {
                var slot = RequireLockedUser(uid ?? throw new InvalidDataException("MAS 账号标识无效"));
                if (!slot.GameAcquired) throw new InvalidOperationException("MAS 账号设备租约无效");
                slot.GameAcquired = false;
                return null;
            }
            case "record_history":
            case "user_history":
            {
                var slot = RequireLockedUser(uid ?? throw new InvalidDataException("MAS 账号标识无效"));
                if (method == "record_history")
                    return RecordHistory(slot, data["record"] as JsonObject
                        ?? throw new InvalidDataException("MAS 历史记录无效"), single: true);
                if (data["records"] is not JsonArray records)
                    throw new InvalidDataException("MAS 历史记录无效");
                var failed = false;
                foreach (var item in records)
                {
                    if (item is not JsonObject record) throw new InvalidDataException("MAS 历史记录无效");
                    var result = RecordHistory(slot, record, single: false);
                    if (result.ContainsKey("save_error")) failed = true;
                }
                if (failed) throw new InvalidOperationException("MAS 历史存储异常");
                return null;
            }
            case "used_slots":
            {
                if (data["users"] is not JsonArray users || users.Count is 0 or > 1024)
                    throw new InvalidDataException("MAS 共享槽查询账号列表无效");
                var keys = new List<string>();
                foreach (var item in users)
                {
                    if (item is not JsonValue scalar || !scalar.TryGetValue<string>(out var selectedUid) ||
                        !Token(selectedUid, 64))
                        throw new InvalidDataException("MAS 共享槽查询账号列表无效");
                    if (!keys.Contains(selectedUid, StringComparer.Ordinal)) keys.Add(selectedUid);
                }
                if (keys.Count > MaxUsers) throw new InvalidDataException("MAS 共享槽查询账号列表无效");
                if (_schema is not { UsedSlots: true })
                    throw new NotSupportedException("当前插件未声明共享槽查询能力");
                foreach (var selectedUid in keys)
                {
                    var slot = FindSlot(selectedUid);
                    if (slot is null || !slot.Locked)
                        throw new InvalidOperationException("共享槽查询超出账号租约");
                }
                throw new NotSupportedException("共享槽查询需由 Worker 内插件计算，当前宿主不跨任务汇总共享槽");
            }
            case "download":
            {
                if (_remote)
                    throw new NotSupportedException("跨机 MAS 下载结果无法保证目标端可读，当前版本不开放");
                var services = _services ?? throw new InvalidOperationException("MAS 宿主服务尚未就绪");
                var snapshot = services.HandleDownload(data);
                if (snapshot["writer_unconfirmed"] is JsonValue unconfirmedNode &&
                    unconfirmedNode.TryGetValue<bool>(out var unconfirmed) && unconfirmed)
                    throw new InvalidOperationException("执行器下载未确认停写");
                return snapshot;
            }
            case "notice":
            {
                var notice = data["notice"] as JsonObject
                    ?? throw new InvalidDataException("MAS 任务提示无效");
                var level = NoticeText(notice, "level", 16);
                if (level is not ("info" or "warning" or "error"))
                    throw new InvalidDataException("MAS 任务提示级别无效");
                var message = Redact(NoticeText(notice, "message", 4000));
                AppendNotification(DefaultNotificationSlot(), "notice-" + level, _scriptName, message);
                if (level is "warning" or "error" && message.Length > 0)
                    NotificationService.ShowSummary($"MAS 插件提示 · {_scriptName}", message, "mas-notice");
                return null;
            }
            case "local_notice":
            {
                var notice = data["notice"] as JsonObject
                    ?? throw new InvalidDataException("MAS 本地提示无效");
                var title = NoticeText(notice, "title", 200);
                var message = NoticeText(notice, "message", 4000);
                return DeliverNotification("local_notice", title, message);
            }
            case "maintenance":
                throw new InvalidOperationException("MAS 维护查询入口无效");
            case "notify":
            {
                ValidateNotifyTargets(data);
                if (data["operation"] is null && data["targets"] is JsonArray { Count: 0 })
                    return EmptyDeliveryResult();
                var (title, body) = ExtractNotification(data);
                return DeliverNotification("notify", title, body, NotificationSlotFor(data));
            }
            case "statistics":
            {
                if (data["user_id"] is JsonValue userIdNode &&
                    userIdNode.TryGetValue<string>(out var userId) && !string.IsNullOrEmpty(userId))
                    RequireLockedAccount(userId);
                var (title, body) = ExtractNotification(data);
                return DeliverNotification("statistics", title, body, NotificationSlotFor(data));
            }
            case "proxy_result":
            {
                var title = NoticeText(data, "title", 200);
                if (title.Length == 0) title = _scriptName + " 代理结果";
                return DeliverNotification("proxy_result", title, ProxyResultBody(data));
            }
            default:
                throw new InvalidDataException("当前 MAS 任务需要尚未支持的宿主服务");
        }
    }

    private void ValidateNotifyTargets(JsonObject data)
    {
        if (data["operation"] is JsonValue opNode && opNode.TryGetValue<string>(out var operation))
        {
            if (operation is not ("global" or "user" or "statistics"))
                throw new InvalidDataException("MAS 通知操作无效");
            if (data["uid"] is JsonValue uidNode && uidNode.TryGetValue<string>(out var accountId))
                RequireLockedAccount(accountId);
            return;
        }
        if (data["targets"] is not JsonArray targets)
            throw new InvalidDataException("MAS 通知目标无效");
        foreach (var item in targets)
        {
            if (item is not JsonObject target ||
                target["scope"] is not JsonValue scopeNode ||
                !scopeNode.TryGetValue<string>(out var scope) ||
                scope is not ("global" or "user"))
                throw new InvalidDataException("MAS 通知目标无效");
            if (scope == "user")
            {
                if (target["uid"] is not JsonValue uidNode ||
                    !uidNode.TryGetValue<string>(out var accountId))
                    throw new InvalidDataException("MAS 通知目标无效");
                RequireLockedAccount(accountId);
            }
        }
    }

    private void RequireLockedAccount(string accountId)
    {
        var slot = FindSlotByAccountId(accountId)
            ?? throw new InvalidOperationException("MAS 通知账号租约无效");
        if (!slot.Locked) throw new InvalidOperationException("MAS 通知账号租约无效");
    }

    private static bool UserGameConfigured(JsonObject user)
    {
        var game = user["game"] as JsonObject ?? user["Game"] as JsonObject;
        if (game is null) return false;
        foreach (var name in new[] { "game_id", "device_id", "GameId", "DeviceId", "GameID" })
        {
            if (game[name] is JsonValue scalar && scalar.TryGetValue<string>(out var text) &&
                !string.IsNullOrWhiteSpace(text) && text.Trim() != "-")
                return true;
        }
        return false;
    }

    private void ObserveStatus(string uid, string status)
    {
        if (status.Length == 0 || status.Length > 64) throw new InvalidDataException("MAS 状态事件无效");
        if (uid == _script)
        {
            _scriptStatus = status;
            return;
        }
        var slot = FindSlot(uid) ?? throw new InvalidDataException("MAS 状态事件账号无效");
        slot.UserStatus = status;
    }

    private static bool BadStatus(string status) =>
        status.Contains("异常", StringComparison.Ordinal) || status.Contains("失败", StringComparison.Ordinal) ||
        status.Contains("错误", StringComparison.Ordinal) || status is "error" or "failed";

    private static bool CancelledStatus(string status) =>
        status.Contains("取消", StringComparison.Ordinal) || status is "cancelled" or "canceled" or "stopped";

    private bool Settle(string code)
    {
        if (code == "cancelled" || _cancelled || CancelledStatus(_scriptStatus) ||
            _users.Values.Any(slot => slot.Cancelled || CancelledStatus(slot.UserStatus)))
            return false;
        if (code != "ok" || _failed || _historyWriteFailed ||
            _users.Values.Any(slot => slot.Failed || slot.HistoryWriteFailed))
            return false;
        if (_scriptStatus.Length == 0 || _users.Values.Any(slot => slot.UserStatus.Length == 0))
            return false;
        if (BadStatus(_scriptStatus) || _users.Values.Any(slot => BadStatus(slot.UserStatus)))
            return false;
        var skipped = _scriptStatus == "跳过";
        if (!skipped && _scriptStatus != "完成") return false;
        var statuses = _users.Values.Select(slot => slot.UserStatus).ToList();
        if (!skipped && !statuses.Any(status => status is "完成" or "跳过")) return false;
        if (skipped && !statuses.All(status => status is "跳过" or "完成")) return false;
        if (_historyCount > 0 && !_historyStatuses.Any(status => status is "success" or "skipped")) return false;
        return true;
    }
}
