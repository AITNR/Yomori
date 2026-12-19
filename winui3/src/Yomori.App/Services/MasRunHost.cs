using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Yomori.Models;

namespace Yomori.Services;

// Each queue entry owns a one-shot local pipe. Only the controller reads task configuration.
internal sealed class MasRunHost
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int info, out int value, int size, out int length);
    private const int Limit = 32 * 1024 * 1024;
    private readonly string _script = Guid.NewGuid().ToString();
    private readonly string _user = Guid.NewGuid().ToString();
    private readonly string _account;
    private readonly string _statePath;
    private FileStream? _lease;
    private JsonObject _state = new();
    private bool _locked;
    private bool _failed;
    private bool _scriptDone;
    private bool _userDone;
    private readonly JsonObject _profile;
    private readonly string _type;
    private readonly MasComponents.Package _package;
    private readonly string _channel;
    private readonly string _folder;
    private readonly string _pipeName = "YomoriMas_" + Guid.NewGuid().ToString("N");

    private MasRunHost(TaskConfig task, SecurityIdentifier sid)
    {
        _package = MasComponents.Find(task.MasPlugin!) ?? throw new InvalidOperationException("当前版本不支持该插件");
        if (task.MasPlugin != "auto-mas-bettergi-adapter" || !string.Equals(Path.GetFileName(task.ScriptPath), "BetterGI.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("当前执行器仅支持 BetterGI.exe");
        if (!_package.Ready) throw new InvalidOperationException("请先在 MAS 插件中心安装本版组件");
        _type = "BetterGI";
        _channel = string.IsNullOrEmpty(task.ChannelId) ? "local" : task.ChannelId;
        _folder = Path.GetDirectoryName(Path.GetFullPath(task.ScriptPath))!;
        var config = Path.Combine(_folder, "yomori-mas.json");
        if (!File.Exists(task.ScriptPath)) throw new FileNotFoundException("找不到目标脚本，请重新选择");
        if (new Uri(Path.GetFullPath(task.ScriptPath)).IsUnc) throw new InvalidOperationException("请选择本机磁盘上的脚本");
        if (File.Exists(config) && new FileInfo(config).Length > 1024 * 1024) throw new InvalidDataException("MAS 配置超过 1 MiB");
        _profile = File.Exists(config) ? JsonNode.Parse(File.ReadAllBytes(config))!.AsObject() : new JsonObject();
        var key = JsonSerializer.SerializeToUtf8Bytes(new[] { sid.Value, _channel, _folder.ToUpperInvariant(),
            _profile["user"]?["info"]?["id"]?.GetValue<string>() ?? "" });
        var hash = System.Security.Cryptography.SHA256.HashData(key);
        _account = new Guid(hash.AsSpan(0, 16)).ToString();
        _statePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Yomori", "MAS", "accounts", _account + ".json");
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
        var bound = task.Clone();
        bound.ScriptPath = Path.Combine(host._package.Runtime.DirectoryPath, "python.exe");
        bound.UseArgs = true;
        bound.Args = "-I -B -X utf8 -m yomori_worker " + host._pipeName;
        bound.WaitMode = WaitModes.DirectProcess;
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

    private object Request()
    {
        var config = _profile["script"]?.DeepClone().AsObject() ?? new JsonObject();
        if (_type == "BetterGI")
        {
            config["Info"] ??= new JsonObject();
            config["Info"]!["RootPath"] = _folder;
        }
        return new
        {
            type = "run", module = "bettergi_adapter",
            plugin_hash = _package.Plugin.Hash, global_statistics = false, plans = _profile["plans"] ?? new JsonObject(),
            game = (object?)null, config,
            tree = new
            {
                task = Guid.NewGuid(), task_info = new { }, script = _script, queued = false,
                info = new { script_id = Guid.NewGuid(), script_type = _type, name = _type,
                    execution_session = new { kind = "local_user", channel_id = _channel } },
                users = new System.Collections.Generic.Dictionary<string, object> { [_user] = new { user_id = _account, name = _type } }
            }
        };
    }

    private object AcquireAccount()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
        try { _lease = new FileStream(_statePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 32)
        {
            FailureLog.Write("mas.account.busy", level: FailureLog.Level.Info);
            return "busy";
        }
        _locked = true;
        if (File.Exists(_statePath)) _state = JsonNode.Parse(File.ReadAllBytes(_statePath))!.AsObject();
        var snapshot = _profile["user"]?.DeepClone().AsObject() ?? new JsonObject();
        snapshot["Data"] ??= new JsonObject();
        snapshot["Data"]!["LastProxyDate"] ??= "2000-01-01T00:00:00+04:00";
        snapshot["Data"]!["ProxyTimes"] ??= 0;
        snapshot["Data"]!["LastProxyStatus"] ??= "未知";
        snapshot["info"] ??= new JsonObject();
        snapshot["info"]!["remained_day"] ??= -1;
        snapshot["OneDragon"] ??= new JsonObject();
        snapshot["OneDragon"]!["BossClaimCounts"] ??= "{}";
        ApplyResults(snapshot, _state);
        return new { snapshot, plans = _profile["plans"] ?? new JsonObject(), statistics = false };
    }

    private static void ApplyResults(JsonObject target, JsonObject patch)
    {
        foreach (var (group, fields) in patch)
        {
            foreach (var (field, value) in fields!.AsObject())
            {
                var valid = (group, field) switch
                {
                    ("Data", "LastProxyDate") => DateTimeOffset.TryParse((string?)value, out _),
                    ("Data", "ProxyTimes") => (int?)value is >= 0 and <= 9999,
                    ("Data", "LastProxyStatus") => (string?)value is "成功" or "失败" or "运行中" or "维护中" or "未知",
                    ("info", "remained_day") => (int?)value is >= -1 and <= 9999,
                    ("OneDragon", "BossClaimCounts") => (string?)value is { Length: <= 65536 } counts && JsonNode.Parse(counts) is JsonObject,
                    _ => false
                };
                if (!valid) throw new InvalidDataException("MAS 返回的账号结果字段无效");
                target[group] ??= new JsonObject();
                target[group]![field] = value!.DeepClone();
            }
        }
    }

    private void SaveResults(JsonObject patch)
    {
        var next = _state.DeepClone().AsObject();
        ApplyResults(next, patch);
        var tmp = _statePath + ".tmp";
        File.WriteAllText(tmp, next.ToJsonString());
        File.Move(tmp, _statePath, overwrite: true);
        _state = next;
    }

    private object? Dispatch(string method, JsonObject data)
    {
        var uid = data["uid"]?.GetValue<string>();
        switch (method)
        {
            case "try_user" when uid == _user && !_locked:
                return AcquireAccount();
            case "patch_user" when uid == _user && _locked:
                SaveResults(data["patch"]!.AsObject());
                return null;
            case "release_user" when uid == _user && _locked:
                _lease?.Dispose();
                _lease = null;
                _locked = false;
                return null;
            case "acquire_user_game" when uid == _user && _locked: return new { game = (object?)null };
            case "release_user_game" when uid == _user && _locked: return null;
            case "record_history" when uid == _user && _locked:
                var record = data["record"]!.AsObject();
                _failed |= record["status"]?.GetValue<string>() != "success";
                record["id"] = Guid.NewGuid().ToString();
                return record;
            case "notice": case "local_notice": case "maintenance": return null;
            case "statistics": case "notify": case "proxy_result":
                return new { attempted = false, queued = false, succeeded = Array.Empty<string>(), failed = Array.Empty<string>(),
                    succeeded_ids = Array.Empty<string>(), failures = Array.Empty<string>() };
            default: throw new InvalidDataException("当前 MAS 任务需要尚未支持的宿主服务：" + method);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, SecurityIdentifier sid, int session, Func<bool> current, CancellationToken lifetime)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        using var timer = new Timer(_ => { if (!current()) stop.Cancel(); }, null, 1000, 1000);
        using var stream = pipe;
        var ct = stop.Token;
        async Task Send(object value)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
            if (bytes.Length > Limit) throw new InvalidDataException();
            var header = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length);
            await pipe.WriteAsync(header, ct);
            await pipe.WriteAsync(bytes, ct);
        }
        async Task<JsonObject> Receive()
        {
            var header = new byte[4];
            await pipe.ReadExactlyAsync(header, ct);
            var size = BinaryPrimitives.ReadInt32BigEndian(header);
            if (size is <= 0 or > Limit) throw new InvalidDataException();
            var body = new byte[size];
            await pipe.ReadExactlyAsync(body, ct);
            return JsonNode.Parse(body)!.AsObject();
        }
        try
        {
            stop.CancelAfter(TimeSpan.FromDays(1));
            await pipe.WaitForConnectionAsync(ct);
            stop.CancelAfter(TimeSpan.FromSeconds(30));
            if (!current() || !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid)) throw new UnauthorizedAccessException();
            using var child = Process.GetProcessById(checked((int)pid));
            if (!sid.Equals(Identity(child, session, true)) || !string.Equals(child.MainModule?.FileName,
                Path.Combine(_package.Runtime.DirectoryPath, "python.exe"), StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException();
            var token = Guid.NewGuid().ToString("N");
            await Send(new { type = "hello", version = 1, token });
            var ready = await Receive();
            if ((string?)ready["type"] != "ready" || (string?)ready["token"] != token || (int?)ready["version"] != 1 ||
                (int?)ready["pid"] != child.Id || !current()) throw new UnauthorizedAccessException();
            await Send(Request());
            stop.CancelAfter(Timeout.Infinite);
            while (current())
            {
                var frame = await Receive();
                switch ((string?)frame["type"])
                {
                    case "status":
                        var state = (string?)frame["status"];
                        if ((string?)frame["uid"] == _script) _scriptDone = state == "完成";
                        if ((string?)frame["uid"] == _user) _userDone = state == "完成";
                        break;
                    case "call":
                        var result = Dispatch((string)frame["method"]!, frame["data"]!.AsObject());
                        await Send(new { type = "reply", id = frame["id"], value = result });
                        break;
                    case "terminal":
                        var ok = !_failed && _scriptDone && _userDone && !_locked && (string?)frame["code"] == "ok";
                        await Send(new { type = "settled", ok });
                        return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            FailureLog.Write("mas.worker.cancelled", level: FailureLog.Level.Info);
        }
        catch (Exception error) { FailureLog.Write("mas.worker", error); }
        finally { _lease?.Dispose(); }
    }
}
