using System.Text.Json.Nodes;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Configuration;
using Yomori.UseCases.Editing;

namespace Yomori.Backend.Windows;

public sealed record ConfiguredChannel(string Id, string Name, bool Enabled, string Credential, string Host, string Account, int Width, int Height, bool InputLocked, int AgentPort);
public sealed record Removal(string Id, string Name, int References, int EnabledToday, string[] Targets);

// The host serializes edits. A version is always bound to the complete file, including fields
// the current UI does not project. Neither passwords nor configuration documents cross the pipe.
public sealed partial class WorkspaceConfiguration : IConfigSaveHost
{
    private readonly Guid _id;
    private readonly ConfigManager _manager;
    private readonly ConfigSaveCoordinator _saves;
    private readonly WorkspaceAgents? _listeners;
    private AppConfig _value;
    private string? _preference;
    private readonly HashSet<string> _orphans = new(StringComparer.OrdinalIgnoreCase);
    public string Version { get; private set; } = "";
    public bool? UploadChoice { get; private set; }
    private readonly InitWizardState _wizard;
    public bool WizardPending { get; private set; }
    public void CompleteWizard(DateTimeOffset now)
    {
        CheckCurrent();
        Workspace.CheckPath(_wizard.StatePath);
        if (!WizardPending || !_wizard.IsPending())
            throw new InvalidOperationException("工作区引导已完成，请刷新当前状态。");
        if (!_wizard.MarkCompleted(now) || _wizard.IsPending())
            throw new InvalidOperationException("无法保存工作区引导标记，请检查数据目录后重试。");
        WizardPending = false;
    }
    public WorkspaceStartup Startup { get; }
    public bool Local => _value.LocalExecutionEnabled;
    // Captured under the host gate at surface creation. Re-enabling starts a new generation.
    private CancellationTokenSource? _workingSetTrim;
    public CancellationToken WorkingSetTrimCancellation => _value.TrimWorkingSetOnIdle
        ? (_workingSetTrim ??= new()).Token : new(canceled: true);
    private void CancelWorkingSetTrim()
    {
        if (_workingSetTrim is not { } pendingTrim) return;
        _workingSetTrim = null;
        pendingTrim.Cancel();
        pendingTrim.Dispose();
    }
    internal bool TimeoutShots => _value.EnableTimeoutScreenshot;
    internal bool ErrorShots => _value.EnableLogErrorScreenshot;
    public bool AutoExit => _value.AutoExitAfterDone;
    public string UpdateChannel => _value.UpdateChannel;
    public bool ScriptMirror => _value.PreferMirrorChyanForScripts;
    internal UpdateNetworkSettings Network
    {
        get
        {
            RequireProxyReady();
            CheckCurrent();
            if (_proxyNetwork?.Revoked.IsCancellationRequested == true) _proxyNetwork = null;
            return UpdateNetworkSettings.FromConfig(_value) with
            {
                Host = _proxyNetwork ??= new UpdateService.HostNetwork(RequireProxyReady)
            };
        }
    }
    public bool AnalyzeHistory => _value.UseTaskLogModelForErrors;
    public bool AnalyzeLogs => _value.UseTaskLogModel;
    public bool ModelInstalled => TaskLogModel.Installed;
    public bool TaskNotices => _value.Rdp.NotifyOnTaskDone;
    public bool ChannelNotices => _value.Rdp.NotifyOnChannelDone;
    public Yomori.Contracts.SkyPreferences SkyPreferences
    {
        get
        {
            var sky = _value.Skydive;
            return new(sky.Enabled, sky.ControlEnabled, sky.ExternalEnabled, sky.VoiceEnabled,
                sky.MicrophoneId.Length == 0 ? "" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(sky.MicrophoneId))), sky.RealtimeModel, sky.ReasoningEffort);
        }
    }
    public bool ExternalSky => _value.Skydive is { Enabled: true, ControlEnabled: true, ExternalEnabled: true };
    public bool Migrated => _manager.StartupQueueUpgrade?.Backup != null;
    public string Theme => _value.Theme;
    public bool IsApplyingConfig { get; private set; }
    public void SetApplyingConfig(bool applying) => IsApplyingConfig = applying;
    public void WriteFailure(string operation, Exception? error, string? correlation, bool warning) =>
        FailureLog.Write(operation, error, correlation, localOnly: true);
    public WorkspaceConfiguration(Workspace workspace, WorkspaceAgents? listeners)
    {
        _listeners = listeners;
        _id = Guid.ParseExact(Path.GetFileName(workspace.Root), "N");
        GitHubTokenStore.WorkspaceId = UpdateProxySecretStore.WorkspaceId = MirrorChyanUpdate.WorkspaceId = _id;
        Startup = new(_id);
        var marker = Path.Combine(workspace.Root, "init-wizard.json");
        Workspace.CheckPath(marker);
        _wizard = new InitWizardState(marker);
        WizardPending = _wizard.IsPending();
        var backups = Path.Combine(workspace.Root, "backups");
        if (Directory.Exists(backups)) CheckBackupTree(backups);
        _manager = new(Path.Combine(workspace.Root, "config.json"));
        _saves = new(this);
        RecoverProxyOnOpen();
        _value = _proxyPending ? _manager.LoadExisting() : _manager.LoadForWorkspace();
        Reload();
    }
    private static void CheckBackupTree(string root)
    {
        Workspace.CheckPath(root);
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            Workspace.CheckPath(path);
            if (Directory.Exists(path)) CheckBackupTree(path);
        }
    }
    private LegacyQueueSource Capture()
    {
        Workspace.CheckPath(_manager.ConfigPath);
        return LegacyQueueSource.Capture(_manager.ConfigPath);
    }
    private void Reload()
    {
        var source = Capture();
        var data = source.ParseObject();
        if (LegacyQueueRetirement.HasLegacy(data) || ChannelRemovalFiles.Pending(_manager.ConfigPath))
            throw new InvalidDataException("工作区配置需要恢复。");
        var current = _manager.LoadExisting();
        if (!source.IsCurrent()) throw new IOException("读取过程中配置改变。");
        _orphans.Clear();
        if (data["workspace_orphans"] is { } orphaned)
            foreach (var id in orphaned.AsArray()) _orphans.Add(id!.GetValue<string>());
        if (_value.UpdateProxyMode != current.UpdateProxyMode || _value.UpdateProxyUrl != current.UpdateProxyUrl)
            RevokeProxyNetwork();
        _value = current;
        if (!current.TrimWorkingSetOnIdle) CancelWorkingSetTrim();
        UploadChoice = data.Any(p => p.Key.Equals("telemetry_upload_enabled", StringComparison.OrdinalIgnoreCase) ||
            p.Key.Equals("telemetry_enabled", StringComparison.OrdinalIgnoreCase) || p.Key.Equals("telemetry_script_logs", StringComparison.OrdinalIgnoreCase) ||
            p.Key.Equals("telemetry_consented", StringComparison.OrdinalIgnoreCase)) ? current.TelemetryUploadChoice : null;
        TaskLogModelProcess.InWorkspaceHost = true;
        TaskLogModel.SetEnabled(_value.UseTaskLogModel, _value.UseTaskLogModelForErrors);
        Version = source.Digest!;
    }
    public FileStream PinCurrent()
    {
        var handle = File.Open(_manager.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try { CheckCurrent(); return handle; }
        catch { handle.Dispose(); throw; }
    }
    public void CheckCurrent()
    {
        // After isolation, ordinary preferences may change. Network and proxy edits always
        // perform the stronger check, even for an unchanged configuration digest.
        if (!_proxyPaused || ActiveProxyMarker()) RequireProxyReady();
        if (Capture().Digest != Version || ChannelRemovalFiles.Pending(_manager.ConfigPath))
            throw new InvalidOperationException("工作区配置已由外部修改，请退出后台后重新接入。");
    }
    public static bool SameInputAccount(string host, string user, string otherHost, string otherUser)
    {
        static string Account(string user) => user[(user.LastIndexOf('\\') + 1)..].Split('@')[0];
        static string Endpoint(string value) => value.EndsWith(":3389", StringComparison.Ordinal) ? value[..^5] : value;
        return string.Equals(Account(user), Account(otherUser), StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(Endpoint(host), Endpoint(otherHost), StringComparison.OrdinalIgnoreCase) ||
             RdpTargets.IsLocal(host) && RdpTargets.IsLocal(otherHost));
    }
    private bool InputLocked(RdpChannel item) => item.InputLocked || item.AllInputLocked ||
        _value.Rdp.Channels.Any(other => other.AllInputLocked && SameInputAccount(item.Host, item.User, other.Host, other.User));
    public ConfiguredChannel[] Channels() => _value.Rdp.Channels.Select(c =>
        new ConfiguredChannel(c.Id, c.DisplayName, c.Enabled, RdpCredentialStore.WorkspaceStatus(_id, c.Host, c.User) switch
        {
            CredentialReadStatus.Found => "found", CredentialReadStatus.Missing => "missing", _ => "failed"
        }, c.Host, c.User, c.DesktopWidth, c.DesktopHeight, InputLocked(c), c.AgentPort)).ToArray();
    public GraphicsTarget AutomaticTarget(string channel)
    {
        CheckChannel(channel);
        var target = Target(channel, ClientModes.Embedded);
        var endpoint = _listeners?.Require(channel);
        if (_listeners?.AllowAutoConnect != true || string.IsNullOrWhiteSpace(endpoint?.AutoConnectHost) ||
            !string.Equals(target.Host, endpoint.AutoConnectHost, StringComparison.OrdinalIgnoreCase) ||
            !RdpTargets.IsLocal(target.Host) || !endpoint.SeparateSession ||
            RdpCredentialStore.WorkspaceStatus(_id, target.Host, target.User) != CredentialReadStatus.Found)
            throw new InvalidOperationException("自动连接需要独立会话、匹配的本机目标和已保存的工作区凭据。");
        return target;
    }
    public GraphicsTarget Target(string? channel, string? mode)
    {
        CheckCurrent();
        var item = _value.Rdp.Channels.SingleOrDefault(c => c.Id == channel && c.Enabled);
        if (item == null || mode is not (ClientModes.Mstscax or ClientModes.MstscaxCapture or ClientModes.Embedded or ClientModes.DirectGpu) ||
            string.IsNullOrWhiteSpace(item.User) || item.User.Length > 128 || item.User.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(item.Id) || item.Id.Length > 64 || item.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new InvalidOperationException("请核对已启用通道、账户和画面模式。");
        if (item.DesktopWidth is < 200 or > 8192 || item.DesktopHeight is < 200 or > 8192)
            throw new InvalidOperationException("工作区远程画面尺寸无效。");
        if (mode == ClientModes.DirectGpu && _listeners?.Require(item.Id).Matches(item) != true)
            throw new InvalidOperationException("显存直传需要已授权且与本机通道配置匹配的独立代理。");
        bool locked = InputLocked(item);
        if (locked && mode == ClientModes.Mstscax)
            throw new InvalidOperationException("该通道已锁定输入，请使用纹理只读预览。");
        var (address, port) = ParseHost(item.Host);
        return new(_id, item.Id, mode, item.Host, RdpTargets.ForMstscClient(address), port, item.User,
            item.DesktopWidth, item.DesktopHeight, Version, locked);
    }
    private static (string Address, int Port) ParseHost(string host)
    {
        var parts = host.Split(':');
        int port = 3389;
        if (parts.Length > 2 || (parts.Length == 2 && (!int.TryParse(parts[1], out port) || port is < 1 or > 65535)) ||
            Uri.CheckHostName(parts[0]) is not (UriHostNameType.IPv4 or UriHostNameType.Dns) ||
            parts[0].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')))
            throw new InvalidOperationException("请核对目标地址和端口。");
        return (parts[0], port);
    }
    public bool AmbiguousLogonTask(WorkspaceAgent agent)
    {
        var name = agent.LogonTaskName;
        return _value.Rdp.Channels.Any(c => c.Id != agent.Channel &&
            string.Equals(AgentTaskInspection.TaskName(c.User, c.Id), name, StringComparison.OrdinalIgnoreCase)) ||
            _listeners?.All.Any(other => other != agent && string.Equals(other.LogonTaskName, name, StringComparison.OrdinalIgnoreCase)) == true;
    }
    public string AgentReadiness(WorkspaceAgent agent)
    {
        var matches = _value.Rdp.Channels.Where(c => string.Equals(c.Id, agent.Channel, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (_orphans.Contains(agent.Channel) || matches.Length > 1 || (matches.Length == 1 && !agent.Matches(matches[0]))) return "target";
        if (matches.Length == 1 && !matches[0].Enabled) return "disabled";
        return agent.Readiness();
    }
    public string SaveChannelTarget(string? id, string? name, Yomori.Contracts.ChannelEndpoint endpoint)
    {
        CheckCurrent();
        if (string.IsNullOrWhiteSpace(endpoint.Host) || endpoint.Host.Any(char.IsWhiteSpace) || endpoint.Host.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(endpoint.Account) || endpoint.Account.Any(char.IsControl) || endpoint.Account.Contains('|') ||
            string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl))
            throw new InvalidOperationException("请填写通道名称、主机和 Windows 账户。");
        ParseHost(endpoint.Host);
        var host = RdpTargets.Normalize(endpoint.Host);
        var user = endpoint.Account.Trim();
        var channels = _value.Rdp.Channels;
        if (channels.Any(c => c.Id != id && string.Equals(c.Host, host, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.User, user, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("已有通道使用该主机和账户，请核对现有通道。");
        var original = id == null ? null : channels.SingleOrDefault(c => c.Id == id);
        if (id != null && (original == null || original.Enabled || original.AllInputLocked || original.BridgePath.Length > 0 ||
            _listeners?.All.Any(a => string.Equals(a.Channel, id, StringComparison.OrdinalIgnoreCase)) == true))
            throw new InvalidOperationException("请先停用通道并关闭对应代理监听。已锁定全部输入或指定桥目录的通道请另建目标。");
        using (ChannelRemovalFiles.LockSettings(_manager.ConfigPath))
        {
            var source = Capture();
            if (source.Digest != Version || ChannelRemovalFiles.Pending(_manager.ConfigPath))
                throw new InvalidOperationException("通道配置已变化，请刷新后再试。");
            var root = source.ParseObject();
            root["rdp"] ??= new JsonObject();
            var rdp = root["rdp"]!.AsObject();
            rdp["channels"] ??= new JsonArray();
            var rows = rdp["channels"]!.AsArray();
            if (rows.Count != channels.Count || rows.Any(r => r is not JsonObject))
                throw new InvalidOperationException("通道列表与当前配置不一致，请检查配置副本。");
            JsonObject row;
            if (id == null)
            {
                var reserved = channels.Select(c => c.AgentPort).ToHashSet();
                reserved.Add(_value.Rdp.TargetAgentPort);
                if (_listeners != null) foreach (var agent in _listeners.All) reserved.Add(agent.Port);
                int port = Enumerable.Range(RdpConfig.AgentPortStart, RdpConfig.AgentPortEnd - RdpConfig.AgentPortStart + 1)
                    .FirstOrDefault(p => !reserved.Contains(p));
                if (port == 0) throw new InvalidOperationException("没有可用的通道代理端口。");
                id = Guid.NewGuid().ToString("N");
                if (_orphans.Contains(id) || channels.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)) ||
                    _listeners?.All.Any(a => string.Equals(a.Channel, id, StringComparison.OrdinalIgnoreCase)) == true)
                    throw new InvalidOperationException("新通道标识已存在，请重新添加。");
                row = new JsonObject { ["id"] = id, ["agent_port"] = port, ["desktop_width"] = RdpResolutions.DefaultWidth,
                    ["desktop_height"] = RdpResolutions.DefaultHeight };
                rows.Add(row);
            }
            else
            {
                var matches = rows.OfType<JsonObject>().Where(r => string.Equals(r["id"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1 || matches[0]["id"]?.GetValue<string>() != id || matches[0]["enabled"]?.GetValue<bool>() != false)
                    throw new InvalidOperationException("通道身份或停用状态已变化，请重新核对。");
                row = matches[0];
                foreach (var field in row.Select(p => p.Key).Where(k => k.Equals("password", StringComparison.OrdinalIgnoreCase)).ToArray())
                    row.Remove(field);
            }
            row["name"] = name.Trim();
            row["host"] = host;
            row["user"] = user;
            row["enabled"] = false;
            row["credential_saved"] = false;
            LegacyQueueSource.AtomicWrite(_manager.ConfigPath, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(root), source.IsCurrent);
        }
        Reload();
        return id;
    }
    public void ConfigureChannel(string? id, string? name, string? resolution, bool? enabled)
    {
        CheckCurrent();
        if (string.IsNullOrWhiteSpace(id) || _value.Rdp.Channels.Count(c => string.Equals(id, c.Id, StringComparison.OrdinalIgnoreCase)) != 1)
            throw new InvalidOperationException("请核对原通道标识。");
        using (ChannelRemovalFiles.LockSettings(_manager.ConfigPath))
        {
            var source = Capture();
            if (source.Digest != Version || ChannelRemovalFiles.Pending(_manager.ConfigPath))
                throw new InvalidOperationException("通道配置已变化，请刷新后再试。");
            var root = source.ParseObject();
            if (root["rdp"]?["channels"] is not System.Text.Json.Nodes.JsonArray list)
                throw new InvalidOperationException("工作区没有可编辑的通道列表。");
            var rows = list.OfType<System.Text.Json.Nodes.JsonObject>().Where(row => row["id"]?.GetValue<string>() == id).ToArray();
            if (rows.Length != 1) throw new InvalidOperationException("通道标识已改变，请重新载入。");
            var row = rows[0];
            if (enabled.HasValue && name == null && resolution == null) row["enabled"] = enabled.Value;
            else
            {
                var dimensions = resolution?.Split('x');
                if (enabled.HasValue || string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) || name.Length > 80 ||
                    dimensions is not { Length: 2 } || !int.TryParse(dimensions[0], out int width) || !int.TryParse(dimensions[1], out int height) ||
                    width is < RdpResolutions.MinWidth or > RdpResolutions.MaxWidth || height is < RdpResolutions.MinHeight or > RdpResolutions.MaxHeight)
                    throw new InvalidOperationException("请输入有效名称、640 至 4096 的宽度和 480 至 4096 的高度。");
                row["name"] = name.Trim();
                row["desktop_width"] = width;
                row["desktop_height"] = height;
            }
            LegacyQueueSource.AtomicWrite(_manager.ConfigPath, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(root), source.IsCurrent);
        }
        Reload();
    }
    public string BindingTarget(string id)
    {
        CheckCurrent();
        if (id.Length == 0) return "本机/" + RdpChannelPaths.Slug(Environment.UserName);
        if (!IsConfiguredChannel(id)) throw new InvalidOperationException("通道尚未配置，不能确认路径覆盖目标。");
        var channel = _value.Rdp.Channels.Single(c => c.Id == id);
        var host = RdpTargets.Normalize(channel.Host);
        return (RdpTargets.IsLocal(host) ? "本机" : host) + "/" + RdpChannelPaths.Slug(channel.User);
    }
    public bool IsConfiguredChannel(string id) => !_orphans.Contains(id) && _value.Rdp.Channels.Count(c => c.Id == id) == 1;
    public void CheckChannel(string id, WorkspaceAgents? scheduledListeners = null)
    {
        if (id.Length == 0)
        {
            if (!Local) throw new InvalidOperationException("本机队列已在工作区设置中停用。");
            return;
        }
        if (_orphans.Contains(id)) throw new InvalidOperationException("原通道已删除，请明确移动队列到有效通道。");
        var channels = _value.Rdp.Channels.Where(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (channels.Length > 1 || (channels.Length == 1 && (!channels[0].Enabled ||
            (_listeners ?? scheduledListeners)?.Require(id).Matches(channels[0]) != true)))
            throw new InvalidOperationException("通道已禁用、重复或与独立代理目标不符。");
    }
    public bool SaveConfigNow(bool announce, string? correlation, bool syncStartup)
    {
        _manager.SaveWorkspacePreference(Version, _preference!, _value);
        return true;
    }
    public void Edit(Guid operation, string? preference, string? name, bool? enabled)
    {
        CheckCurrent();
        var before = _value;
        var next = ConfigManager.SnapshotForSave(before);
        switch (preference)
        {
            case "settings-import" when !enabled.HasValue && operation != Guid.Empty: ImportSettings(operation, name); return;
            case "revoke-upload" when enabled == false: next.TelemetryUploadChoice = false; break;
            case "startup" when enabled.HasValue: Startup.Set(enabled.Value, name); return;
            case "theme" when name is "system" or "dark" or "light": next.Theme = name; break;
            case "local" when enabled.HasValue: next.LocalExecutionEnabled = enabled.Value; break;
            case "auto-exit" when enabled.HasValue: next.AutoExitAfterDone = enabled.Value; break;
            case "script-mirror" when enabled.HasValue: next.PreferMirrorChyanForScripts = enabled.Value; break;
            case "update-channel" when name is UpdateChannels.Stable or UpdateChannels.Beta: next.UpdateChannel = name; break;
            case "sky-profile" when enabled == null:
                EditSkyProfile(next, name);
                break;
            case "sky-enabled" when enabled.HasValue:
                if (next.Skydive.Enabled != enabled.Value || !enabled.Value) next.Skydive.ControlEnabled = next.Skydive.ExternalEnabled = next.Skydive.VoiceEnabled = false;
                next.Skydive.Enabled = enabled.Value;
                break;
            case "sky-control" when enabled.HasValue && (!enabled.Value || next.Skydive.Enabled):
                if (next.Skydive.ControlEnabled != enabled.Value || !enabled.Value) next.Skydive.ExternalEnabled = false;
                next.Skydive.ControlEnabled = enabled.Value;
                break;
            case "sky-external" when enabled.HasValue && (!enabled.Value || next.Skydive is { Enabled: true, ControlEnabled: true }):
                next.Skydive.ExternalEnabled = enabled.Value;
                break;
            case "sky-voice" when enabled.HasValue && (!enabled.Value || next.Skydive.Enabled):
                next.Skydive.VoiceEnabled = enabled.Value;
                break;
            case "sky-engine" when enabled == null && name?.Split(':') is [var model, var effort] &&
                model.Length is >= 4 and <= 64 && model.StartsWith("sd-", StringComparison.Ordinal) &&
                model.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && effort is "low" or "medium" or "high":
                next.Skydive.RealtimeModel = model;
                next.Skydive.ReasoningEffort = effort;
                break;
            case "sky-device" when enabled == null && name is { Length: <= 512 } && !name.Any(char.IsControl):
                next.Skydive.MicrophoneId = name;
                break;
            case "history-model" when enabled.HasValue:
                if (enabled.Value && (!AnalyzeLogs || !ModelInstalled)) throw new InvalidOperationException("请先开启可用的 GPU 日志模型。");
                next.UseTaskLogModelForErrors = enabled.Value;
                break;
            case "log-model" when enabled.HasValue:
                if (enabled.Value && !ModelInstalled) throw new InvalidOperationException("未找到受支持的已导入 GPU 模型，请先导入模型组件。");
                next.UseTaskLogModel = enabled.Value;
                break;
            case "task-notices" when enabled.HasValue: next.Rdp.NotifyOnTaskDone = enabled.Value; break;
            case "channel-notices" when enabled.HasValue: next.Rdp.NotifyOnChannelDone = enabled.Value; break;
            case "proxy-auth-address" or "channel_password_never_expires":
                throw new InvalidOperationException("请从本机设置页重新确认。");
            default: EditSettings(preference, name, enabled); return;
        }
        _preference = preference;
        var result = _saves.TrySaveEdit("workspace.preferences", operation.ToString("N"),
            () => _value = next, () => _value = before, syncStartup: false);
        _preference = null;
        if (!result.Succeeded) throw new InvalidOperationException("设置未保存，请核对配置版本和文件权限。");
        Reload();
    }
    private (ChannelRemovalPlan Plan, RdpChannel Channel) Prepare(string? id, CalendarDocument doc, DateOnly today)
    {
        CheckCurrent();
        if (_listeners?.All.Any(a => string.Equals(a.Channel, id, StringComparison.OrdinalIgnoreCase)) == true)
            throw new InvalidOperationException("请先关闭该通道的独立监听并重新启动后端。");
        var channels = _value.Rdp.Channels;
        var channel = channels.SingleOrDefault(c => c.Id == id) ?? throw new InvalidOperationException("找不到配置通道。");
        var plan = ChannelRemovalPlan.Prepare(channel, channels, doc, today) ?? throw new InvalidOperationException("通道身份不唯一。");
        return (plan, channel);
    }
    public Removal Preview(string? id, CalendarDocument doc, DateOnly today)
    {
        var (plan, channel) = Prepare(id, doc, today);
        return new(channel.Id, plan.Prompt.ChannelName, plan.Prompt.References.Count, plan.Prompt.EnabledToday,
            plan.Prompt.Targets.Select(t => t.Key).ToArray());
    }
    public void Remove(string? id, string? destination, CalendarDocument doc, DateOnly today)
    {
        var (plan, channel) = Prepare(id, doc, today);
        if (!plan.Prompt.Targets.Any(t => t.Key == destination)) throw new InvalidOperationException("请选择原引用的处理方式。");
        ChannelRemovalFiles.Commit(_manager.ConfigPath, plan, channel, destination!, _value.Rdp.Channels, expectedConfig: Version);
        Reload();
    }
}
