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
// Ordinary plugins run with the target account's non-elevated token; only the fixed
// inherit-admin profile may inherit the channel agent's elevated token. The worker never
// receives an interpreter path, module or component hash from plugin messages.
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
    private const int MaxUsedSlots = 1024;
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(60);

    private enum TokenRequirement
    {
        Any,
        Ordinary,
        Elevated,
    }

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
    private readonly MasSecretRedactor _redactor;
    private readonly string _pipeName = "YomoriMas_" + Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly JsonArray _servicePlugins;
    private MasHostServices? _services;
    private MasSharedSlots? _sharedSlots;
    private volatile bool _terminalSeen;
    private JsonObject _scriptPatch = new();
    private MasHostSchema? _schema;
    private string _sessionKind = "local_user";
    private string _scriptStatus = string.Empty;
    private readonly List<string> _historyStatuses = new();
    private bool _historyWriteFailed;
    private bool _failed;
    private bool _cancelled;
    private bool _locked;
    private int _childPid;
    private long _childStartUtcTicks;

    private MasRunHost(TaskConfig task, SecurityIdentifier sid, bool remote)
    {
        _remote = remote;
        var requestedPlugin = (task.MasPlugin ?? string.Empty).Trim();
        if (MasCommunity.TryGetReferencePackage(requestedPlugin, out var communityPackage))
        {
            if (remote)
                throw new InvalidOperationException("社区 MAS 插件仅支持本机执行，不支持跨机或远端通道");
            if (string.IsNullOrWhiteSpace(task.MasCommunityHash))
                throw new InvalidOperationException("社区 MAS 插件任务缺少固定版本摘要，请重新选择插件");
            if (!MasCommunity.TryFindInstalled(communityPackage, task.MasCommunityHash,
                    out var communityPackageValue, out _, out var communityError))
                throw new InvalidOperationException("社区插件未安装或文件校验失败：" + communityError);
            _package = communityPackageValue;
            _packageName = communityPackageValue.Name;
        }
        else
        {
            _packageName = requestedPlugin;
            _package = (_remote ? MasComponents.FindTarget(_packageName) : MasComponents.Find(_packageName))
                ?? throw new InvalidOperationException("当前版本不支持该插件");
        }
        _module = (_package.Module ?? string.Empty).Trim();
        _scriptType = (_package.ScriptType ?? string.Empty).Trim();
        var identityValid = _package.Community
            ? CommunityPackage(_packageName) && CommunityModule(_module) && CommunityScriptType(_scriptType)
            : Token(_module, 64) && Token(_scriptType, 80);
        if ((!_package.SupportsExecution && !_package.SupportsMainExecution) ||
            !identityValid ||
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
        _redactor = CollectSecrets(profile, _package.Editor);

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

        var stateBase = _package.Community
            ? MasCommunity.StateRoot
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "MAS");
        _accountRoot = Path.Combine(stateBase, "accounts");
        var scriptsRoot = Path.Combine(stateBase, "scripts");
        var scriptHash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            "script", sid.Value, _packageName, _folder.ToUpperInvariant()
        }));
        var scriptKey = new Guid(scriptHash.AsSpan(0, 16)).ToString();
        _scriptStatePath = Path.Combine(scriptsRoot, scriptKey + ".json");
        _scriptLockPath = _scriptStatePath + ".lock";
        if (!MasRunPolicy.AllowsServicePlugins(_package.InheritAdmin, _package.ServicePlugins.Count))
            throw new InvalidOperationException("管理员档 MAS 插件不支持附加服务插件");
        _servicePlugins = _package.Community
            ? MasCommunity.ResolveServicePlugins(_package)
            : _remote
                ? ResolveRemoteServicePlugins(_package)
                : MasServicePlugins.Normalize(MasComponents.ServicePluginsFor(_packageName));
        if (!MasRunPolicy.AllowsServicePlugins(_package.InheritAdmin, _servicePlugins.Count))
            throw new InvalidOperationException("管理员档 MAS 插件不支持附加服务插件");

        BuildUsers(profile, defaultUser, sid);
        LoadScriptPatch();
    }

    /// <summary>
    /// 远端服务插件必须来自受信目标清单及其声明的依赖版本，不读取主控本机安装结果；
    /// 缺失、提权、摘要或模块归属不符时拒绝执行。
    /// </summary>
    private static JsonArray ResolveRemoteServicePlugins(MasComponents.Package main)
    {
        var raw = new JsonArray();
        var visited = new HashSet<string>(StringComparer.Ordinal) { PackageKey(main) };
        var pending = new Queue<MasComponents.Package>();
        foreach (var item in main.ServicePlugins)
        {
            var dependency = ResolveRemoteServiceDependency(main, item);
            raw.Add(new JsonObject
            {
                ["name"] = item.Name,
                ["module"] = item.Module,
                ["phase"] = item.Phase,
                ["config"] = item.Config?.DeepClone(),
                ["plugin_package"] = dependency.Name,
                ["plugin_hash"] = dependency.Plugin.Hash,
            });
            if (visited.Add(PackageKey(dependency))) pending.Enqueue(dependency);
        }
        while (pending.TryDequeue(out var owner))
        {
            foreach (var item in owner.ServicePlugins)
            {
                var dependency = ResolveRemoteServiceDependency(owner, item);
                if (visited.Add(PackageKey(dependency))) pending.Enqueue(dependency);
            }
        }
        return MasServicePlugins.Normalize(raw);

        static string PackageKey(MasComponents.Package package) =>
            package.Name + "\0" + package.Plugin.Hash;
    }

    private static MasComponents.Package ResolveRemoteServiceDependency(
        MasComponents.Package owner, MasComponents.ServicePlugin item)
    {
        if (string.Equals(item.Package, owner.Name, StringComparison.Ordinal))
            throw new InvalidDataException(
                $"MAS 服务插件 {item.Name} 不能引用所属组件 {owner.Name} 自身，拒绝执行");
        var dependency = MasComponents.FindTarget(item.Package)
            ?? throw new InvalidDataException(
                $"MAS 服务插件 {item.Name} 无法执行：必需依赖 {item.Package} 不在当前受信组件目录中");
        if (dependency.RequiresElevation || dependency.InheritAdmin)
            throw new InvalidDataException(
                $"MAS 服务插件 {item.Name} 无法执行：依赖 {dependency.Name} 需要提权，普通权限会话不可用");
        if (!Hex(item.Hash) || !string.Equals(dependency.Plugin.Hash, item.Hash, StringComparison.Ordinal))
            throw new InvalidDataException(
                $"MAS 服务插件 {item.Name} 无法执行：依赖 {dependency.Name} 的受信版本摘要不匹配");
        if (!ServiceModuleBelongs(item.Module, dependency.Module))
            throw new InvalidDataException(
                $"MAS 服务插件 {item.Name} 无法执行：模块 {item.Module} 不属于依赖 {dependency.Name}");
        return dependency;
    }

    private static bool ServiceModuleBelongs(string moduleSpec, string packageModule)
    {
        var separator = moduleSpec.IndexOf(':');
        if (separator <= 0 || moduleSpec.IndexOf(':', separator + 1) >= 0) return false;
        var moduleRoot = moduleSpec[..separator];
        return string.Equals(moduleRoot, packageModule, StringComparison.Ordinal) ||
            moduleRoot.StartsWith(packageModule + ".", StringComparison.Ordinal);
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

    private static MasSecretRedactor CollectSecrets(JsonNode node, MasEditorSchema? editor)
    {
        var redactor = MasSecretRedactor.Create(node, editor?.Fields);
        if (redactor.Overflow)
            FailureLog.Write("mas.redaction.limit", level: FailureLog.Level.Warning);
        return redactor;
    }

    private string Redact(string value) => _redactor.Redact(value);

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

    // 与 Rust mas.rs valid_community_package / valid_module 及 Python Worker 的
    // _COMMUNITY_PACKAGE / _MODULE 严格一致；官方受信插件仍使用上面的 Token 与 80 字符限制。
    private static bool CommunityPackage(string? value) =>
        value is { Length: > 0 and <= 160 } &&
        (char.IsAsciiLetterLower(value[0]) || char.IsAsciiDigit(value[0])) &&
        (char.IsAsciiLetterLower(value[^1]) || char.IsAsciiDigit(value[^1])) &&
        value.All(ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch == '-');

    private static bool CommunityModule(string? value) =>
        value is { Length: > 0 and <= 64 } &&
        (char.IsAsciiLetterLower(value[0]) || value[0] == '_') &&
        value.All(ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch == '_');

    private static bool CommunityScriptType(string? value) =>
        value is { Length: > 0 and <= 80 } && value.All(ch => !char.IsControl(ch));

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
        var executionSession = _sessionKind == "main"
            ? new JsonObject { ["kind"] = "main" }
            : new JsonObject { ["kind"] = "local_user", ["channel_id"] = _channel };
        var request = new JsonObject
        {
            ["type"] = "run",
            ["module"] = _module,
            ["plugin_package"] = _packageName,
            ["plugin_hash"] = _pluginHash,
            ["session_kind"] = _sessionKind,
            ["service_plugins"] = _servicePlugins.DeepClone(),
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
                    ["execution_session"] = executionSession
                },
                ["users"] = treeUsers
            }
        };
        MasRunPolicy.ApplyExecutionProfile(request, _package.InheritAdmin);
        return request;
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

    private static SecurityIdentifier Identity(Process process, int session, TokenRequirement requirement)
    {
        if (process.SessionId != session || !OpenProcessToken(process.SafeHandle, 8, out var token))
            throw new UnauthorizedAccessException("无法核对 MAS 会话身份");
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        {
            var user = identity.User ?? throw new UnauthorizedAccessException();
            if (requirement == TokenRequirement.Any) return user;
            var localSystem = user.IsWellKnown(WellKnownSidType.LocalSystemSid);
            if (localSystem)
                throw new UnauthorizedAccessException("MAS 执行器不能以系统账户运行");
            if (!GetTokenInformation(token, 20, out var elevated, 4, out _))
                throw new UnauthorizedAccessException("无法核对 MAS 执行器令牌");
            if (!MasRunPolicy.WorkerTokenAccepted(
                    requirement == TokenRequirement.Elevated, elevated != 0, localSystem))
                throw new UnauthorizedAccessException(requirement == TokenRequirement.Elevated
                    ? "管理员档 MAS 插件需要以最高权限运行的通道代理"
                    : "MAS 执行器需要普通用户令牌");
            return user;
        }
    }

    private void ConfigureSession(SecurityIdentifier sid, int session, bool remote)
    {
        if (remote)
        {
            if (!_package.SupportsExecution)
                throw new NotSupportedException("该插件仅支持与主控同一主会话，跨机执行不可用");
            _sessionKind = "local_user";
            return;
        }
        // main 只代表与主控进程当前登录用户、交互会话完全一致的真实会话；
        // 不因为插件声明支持就伪造 main，也不把 main 当作绕过权限档或令牌限制的通道。
        var useMain = _package.SupportsMainExecution && IsControllerMainSession(sid, session);
        if (!useMain && !_package.SupportsExecution)
            throw new InvalidOperationException("该插件仅支持主控主会话，当前目标不在同一用户会话");
        _sessionKind = useMain ? "main" : "local_user";
    }

    private static bool IsControllerMainSession(SecurityIdentifier sid, int session)
    {
        if (!OperatingSystem.IsWindows() || session <= 0) return false;
        using var current = Process.GetCurrentProcess();
        var currentSession = current.SessionId;
        if (currentSession <= 0 || currentSession != session) return false;
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User is { } currentSid && sid.Equals(currentSid);
    }

    internal static TaskConfig Bind(TaskConfig task, int pid, int session, Func<bool> current, CancellationToken lifetime)
    {
        if (pid <= 0 || session <= 0 || !current()) throw new InvalidOperationException("通道代理已变更");
        using var peer = Process.GetProcessById(pid);
        var sid = Identity(peer, session, TokenRequirement.Any);
        var host = new MasRunHost(task, sid, remote: false);
        if (host._package.InheritAdmin)
            _ = Identity(peer, session, TokenRequirement.Elevated);
        host.ConfigureSession(sid, session, remote: false);
        if (host._package.Community)
        {
            if (!CommunityPackage(host._packageName) || !CommunityModule(host._module) ||
                !CommunityScriptType(host._scriptType))
                throw new InvalidOperationException("MAS 社区插件标识无效");
        }
        else if (!Token(host._packageName, 80) || !Token(host._module, 64))
        {
            throw new InvalidOperationException("MAS 组件标识无效");
        }
        var bound = task.Clone();
        // The target agent only needs the selected component metadata; never forward the
        // controller-encrypted profile to another machine or into agent logs.
        bound.MasProfileJson = null;
        bound.ScriptPath = Path.Combine(host._package.Runtime.DirectoryPath, "python.exe");
        bound.UseArgs = true;
        // 受信插件沿用原有 15 项参数；社区插件额外带 --mas-community，由 Rust Agent 与 Python Worker
        // 走独立的社区本机校验分支（受信运行时不变，社区包用本机普通权限）。
        bound.Args = "-I -B -X utf8 -m yomori_worker " + host._pipeName +
            (host._package.Community ? " --mas-community" : string.Empty) +
            " --mas-package " + host._packageName +
            " --mas-module " + host._module +
            " --mas-runtime " + host._runtimeHash +
            " --mas-hash " + host._pluginHash;
        bound.WaitMode = WaitModes.DirectProcess;
        if (!File.Exists(bound.ScriptPath) || !host._package.Ready)
            throw new InvalidOperationException("MAS 运行时尚未安装完整，请重新安装组件");
        MasComponents.VerifyExecutionFiles(host._package);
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
        host.ConfigureSession(sid, 0, remote: true);
        await host.ServeRemoteAsync(sid, duplex, cancellationToken).ConfigureAwait(false);
    }

    private async Task ServeRemoteAsync(SecurityIdentifier sid, Stream duplex, CancellationToken lifetime)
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
                ConfigureSession(sid, 0, remote: true);
                _sharedSlots = new MasSharedSlots(RemoteSlotScope(duplex), sid.Value, _packageName, _folder);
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
                _sharedSlots?.Dispose();
                _sharedSlots = null;
            }
        }
    }

    private static string RemoteSlotScope(Stream duplex)
    {
        var generation = (duplex as AgentMasDuplexStream)?.Generation;
        return string.IsNullOrWhiteSpace(generation)
            ? "remote:" + Guid.NewGuid().ToString("N")
            : "remote:" + generation.Trim();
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
                var requirement = _package.InheritAdmin
                    ? TokenRequirement.Elevated
                    : TokenRequirement.Ordinary;
                if (!sid.Equals(Identity(child, session, requirement)) || !string.Equals(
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
                ConfigureSession(sid, session, remote: false);
                _sharedSlots = new MasSharedSlots("local", sid.Value, _packageName, _folder);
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
                _sharedSlots?.Dispose();
                _sharedSlots = null;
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
        // 远端下载按实际字节流等待目标端确认，不应被普通 RPC 的 60 秒上限截断；
        // 仍使用外层执行取消令牌，使停止、断连和换用户能立即终止传输。
        if (method != "download") call.CancelAfter(CallTimeout);
        try
        {
            result = await DispatchAsync(pipe, method, data, call.Token).ConfigureAwait(false);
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

    private static List<string>? ReadUids(JsonObject data, string name, bool required)
    {
        if (!data.TryGetPropertyValue(name, out var node) || node is null)
        {
            if (required) throw new InvalidDataException("MAS 共享槽查询账号列表无效");
            return null;
        }
        if (node is not JsonArray array || array.Count is 0 or > MaxUsers)
            throw new InvalidDataException("MAS 共享槽查询账号列表无效");
        var result = new List<string>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonValue scalar || !scalar.TryGetValue<string>(out var uid) ||
                !Token(uid, 64) || result.Contains(uid, StringComparer.Ordinal))
                throw new InvalidDataException("MAS 共享槽查询账号列表无效");
            result.Add(uid);
        }
        return result;
    }

    private static int[] ReadLocalSlots(JsonObject data, bool required)
    {
        if (!data.TryGetPropertyValue("local_slots", out var node) || node is null)
        {
            if (required) throw new InvalidDataException("MAS 共享槽列表无效");
            return Array.Empty<int>();
        }
        if (node is not JsonArray array || array.Count > MaxUsedSlots)
            throw new InvalidDataException("MAS 共享槽列表无效");
        var result = new HashSet<int>();
        foreach (var item in array)
        {
            if (item is not JsonValue scalar || !scalar.TryGetValue<int>(out var slot) ||
                slot < 0)
                throw new InvalidDataException("MAS 共享槽列表无效");
            result.Add(slot);
        }
        return result.Order().ToArray();
    }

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
        _sharedSlots?.ReleaseUser(slot.Uid);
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
        var username = _redactor.RedactAndTruncate(UserDisplayName(slot.Profile, _scriptType), 256);
        var scriptName = _redactor.RedactAndTruncate(
            string.IsNullOrWhiteSpace(_scriptName) ? _scriptType : _scriptName, 256);
        var rawMessage = RawText(input, "message", string.Empty);
        var rawLogs = RawText(input, "logs", string.Empty);

        JsonObject data;
        if (input["data"] is null) data = new JsonObject();
        else if (input["data"] is JsonObject supplied &&
                 JsonSerializer.SerializeToUtf8Bytes(supplied).Length <= HistoryDataLimit)
            data = _redactor.RedactNode(supplied) as JsonObject ?? new JsonObject();
        else
            throw new InvalidDataException("MAS 历史记录数据无效");

        var message = _redactor.RedactAndTruncate(rawMessage, 4000);
        var logs = _redactor.RedactTail(rawLogs, MaxHistoryLog);
        // 上游 record_history 不携带路径附件；这里只保留经过宿主校验的内联图片索引，
        // 绝不把插件给出的附件路径写进历史或据其读取本机文件。
        var attachments = MasNotificationArchive.Capture(
            Path.Combine(_accountRoot, slot.AccountKey), input, _remote);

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
            ["attachments"] = attachments,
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

    private void AppendNotification(UserSlot? slot, string kind, string title, string body,
        JsonArray? attachments = null)
    {
        if (slot is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(slot.NotificationsPath)!);
            var line = new JsonObject
            {
                ["time"] = DateTimeOffset.UtcNow.ToString("o"),
                ["kind"] = kind,
                ["title"] = title,
                ["message"] = body,
                ["attachments"] = attachments?.DeepClone() ?? new JsonArray(),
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

    private static string RawNoticeText(JsonObject notice, string name)
    {
        if (notice[name] is JsonValue scalar && scalar.TryGetValue<string>(out var text) && text is not null)
            return text;
        return string.Empty;
    }

    private string SafeNoticeText(JsonObject notice, string name, int max) =>
        _redactor.RedactAndTruncate(RawNoticeText(notice, name), max);

    private (string Title, string Body) ExtractNotification(JsonObject data)
    {
        var payload = data["payload"] as JsonObject;
        if (payload is null) return (string.Empty, string.Empty);
        var title = RawNoticeText(payload, "title");
        var body = RawNoticeText(payload, "text");
        if (body.Length == 0) body = RawNoticeText(payload, "markdown");
        if (body.Length == 0) body = RawNoticeText(payload, "html");
        if (body.Length == 0 && payload["summary"] is JsonObject summary)
            body = RawNoticeText(summary, "text");
        if (title.Length == 0 && payload["summary"] is JsonObject summaryTitle)
            title = RawNoticeText(summaryTitle, "title");
        if (title.Length == 0) title = RawNoticeText(payload, "body_title");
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

    private object? DeliverNotification(string kind, string title, string body, UserSlot? slot = null,
        UserSlot? archiveSlot = null, JsonObject? archivePayload = null)
    {
        slot ??= DefaultNotificationSlot();
        var safeTitle = _redactor.RedactAndTruncate(title, 200);
        var safeBody = _redactor.RedactAndTruncate(body, 4000);
        if (safeTitle.Length == 0 && safeBody.Length == 0)
            return EmptyDeliveryResult();
        var attachments = slot is not null && archiveSlot is not null && archivePayload is not null
            ? MasNotificationArchive.Capture(
                Path.Combine(_accountRoot, archiveSlot.AccountKey), archivePayload, _remote)
            : null;
        AppendNotification(slot, kind, safeTitle, safeBody, attachments);
        var shown = NotificationService.ShowSummary(
            safeTitle.Length > 0 ? safeTitle : "MAS 通知",
            safeBody.Length > 0 ? safeBody : safeTitle,
            "mas");
        return DeliveryResult(shown);
    }

    private bool TryResolveNotificationAccount(JsonObject data, out UserSlot? slot)
    {
        var accountIds = new HashSet<string>(StringComparer.Ordinal);

        void Add(string? accountId)
        {
            if (!string.IsNullOrWhiteSpace(accountId)) accountIds.Add(accountId);
        }

        if (data["uid"] is JsonValue uidNode && uidNode.TryGetValue<string>(out var uid)) Add(uid);
        if (data["user_id"] is JsonValue userIdNode && userIdNode.TryGetValue<string>(out var userId))
            Add(userId);
        if (data["targets"] is JsonArray targets)
        {
            foreach (var item in targets)
            {
                if (item is JsonObject target && (string?)target["scope"] == "user" &&
                    target["uid"] is JsonValue targetUid &&
                    targetUid.TryGetValue<string>(out var targetAccountId))
                    Add(targetAccountId);
            }
        }

        if (accountIds.Count == 1)
        {
            var resolved = FindSlotByAccountId(accountIds.First());
            if (resolved is { Locked: true })
            {
                slot = resolved;
                return true;
            }
        }
        slot = null;
        return false;
    }

    private UserSlot? ProxyResultArchiveSlot() =>
        _users.Count == 1 ? _users.Values.First() : null;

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
        var start = RawNoticeText(report, "start_time");
        var end = RawNoticeText(report, "end_time");
        if (start.Length > 0) lines.Add("开始：" + start);
        if (end.Length > 0) lines.Add("结束：" + end);
        if (report["completed_count"] is JsonValue completedNode &&
            completedNode.TryGetValue<int>(out var completed) &&
            report["uncompleted_count"] is JsonValue uncompletedNode &&
            uncompletedNode.TryGetValue<int>(out var uncompleted))
            lines.Add($"完成 {completed}，未完成 {uncompleted}");
        var result = RawNoticeText(report, "result");
        if (result.Length > 0) lines.Add(result);
        return lines.Count > 0 ? string.Join("\n", lines) : "MAS 代理结果已生成";
    }

    private async Task<object?> DispatchAsync(Stream pipe, string method, JsonObject data, CancellationToken token)
    {
        if (method == "maintenance")
        {
            var services = _services ?? throw new InvalidOperationException("MAS 宿主服务尚未就绪");
            return await services.HandleMaintenanceAsync(data, token).ConfigureAwait(false);
        }
        if (method == "download")
        {
            var services = _services ?? throw new InvalidOperationException("MAS 宿主服务尚未就绪");
            var snapshot = services.HandleDownload(data);
            if (snapshot["writer_unconfirmed"] is JsonValue unconfirmedNode &&
                unconfirmedNode.TryGetValue<bool>(out var unconfirmed) && unconfirmed)
                throw new InvalidOperationException("执行器下载未确认停写");
            if (_remote)
                return await MasRemoteDownloads.ProjectAsync(pipe, snapshot, token).ConfigureAwait(false);
            return snapshot;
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
                if (_schema is not { UsedSlots: true })
                    throw new NotSupportedException("当前插件未声明共享槽查询能力");
                var requested = ReadUids(data, "users", required: false);
                var owners = ReadUids(data, "uids", required: false);
                var hasUids = owners is not null;
                if (requested is null && owners is null)
                    throw new InvalidDataException("MAS 共享槽查询账号列表无效");
                requested ??= owners!;
                owners ??= requested;
                if (requested.Count == 0 || owners.Count == 0)
                    throw new InvalidDataException("MAS 共享槽查询账号列表无效");
                foreach (var selectedUid in requested.Concat(owners))
                {
                    var slot = FindSlot(selectedUid);
                    if (slot is null || !slot.Locked)
                        throw new InvalidOperationException("共享槽查询超出账号租约");
                }
                var shared = _sharedSlots ?? throw new InvalidOperationException("MAS 共享槽服务尚未就绪");
                var localSlots = ReadLocalSlots(data, required: hasUids);
                return shared.PublishAndMerge(owners, localSlots);
            }
            case "download":
                throw new InvalidOperationException("MAS 下载入口无效");
            case "notice":
            {
                var notice = data["notice"] as JsonObject
                    ?? throw new InvalidDataException("MAS 任务提示无效");
                var level = RawNoticeText(notice, "level");
                if (level is not ("info" or "warning" or "error"))
                    throw new InvalidDataException("MAS 任务提示级别无效");
                var message = SafeNoticeText(notice, "message", 4000);
                var title = _redactor.RedactAndTruncate(_scriptName, 200);
                AppendNotification(DefaultNotificationSlot(), "notice-" + level, title, message);
                if (level is "warning" or "error" && message.Length > 0)
                    NotificationService.ShowSummary($"MAS 插件提示 · {title}", message, "mas-notice");
                return null;
            }
            case "local_notice":
            {
                var notice = data["notice"] as JsonObject
                    ?? throw new InvalidDataException("MAS 本地提示无效");
                var title = RawNoticeText(notice, "title");
                var message = RawNoticeText(notice, "message");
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
                UserSlot? archiveSlot = null;
                if ((string?)data["operation"] != "global" &&
                    TryResolveNotificationAccount(data, out var resolved))
                    archiveSlot = resolved;
                return DeliverNotification("notify", title, body, NotificationSlotFor(data),
                    archiveSlot, data);
            }
            case "statistics":
            {
                if (data["user_id"] is JsonValue userIdNode &&
                    userIdNode.TryGetValue<string>(out var userId) && !string.IsNullOrEmpty(userId))
                    RequireLockedAccount(userId);
                var (title, body) = ExtractNotification(data);
                var archiveSlot = TryResolveNotificationAccount(data, out var resolved) ? resolved : null;
                return DeliverNotification("statistics", title, body, NotificationSlotFor(data),
                    archiveSlot, data);
            }
            case "proxy_result":
            {
                var title = RawNoticeText(data, "title");
                if (title.Length == 0) title = _scriptName + " 代理结果";
                return DeliverNotification("proxy_result", title, ProxyResultBody(data),
                    archiveSlot: ProxyResultArchiveSlot(), archivePayload: data);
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

    private bool Settle(string code)
    {
        return MasSettlementPolicy.CanSettle(
            code,
            _cancelled || _users.Values.Any(slot => slot.Cancelled),
            _failed || _historyWriteFailed ||
                _users.Values.Any(slot => slot.Failed || slot.HistoryWriteFailed),
            _scriptStatus,
            _users.Values.Select(slot => slot.UserStatus).ToArray(),
            _historyStatuses);
    }
}
