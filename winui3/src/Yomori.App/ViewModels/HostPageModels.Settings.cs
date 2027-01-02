using System.Text.Json;
using System.Windows.Input;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels : ISettingsPage
{
    private BooleanSettingsModel? _booleanSettings;
    private HostMirrorCredentials? _mirrorCredentials;
    internal BooleanSettingsModel BooleanSettings => _booleanSettings ??= new(ReadBooleanSettings, () => true, SaveBooleanSettingsAsync);
    internal HostMirrorCredentials MirrorCredentials => _mirrorCredentials ??= new(this);
    private Snapshot? _settingsBasis;
    private long _settingsGeneration;
    private bool _settingsOnline;
    private event Action? SettingsNumbersChanged, SettingsSpecialChanged, SettingsDisplayChanged;
    private ISettingsPage SettingsPageModel => this;
    private static readonly AppConfig SettingsDefaults = new();
    private bool SettingsOnline => _session.Connected && Current is { Maintenance: false, Profile: { Preferences: not null, Window: not null } };
    bool ISettingsPage.SettingsOnline => SettingsOnline;
    long ISettingsPage.SettingsGeneration => _settingsGeneration;
    Snapshot? ISettingsPage.SettingsState => Current;
    void ISettingsPage.SetSettingsDraft(string owner, bool dirty) => _session.SetDraft("settings." + owner, dirty);
    void ISettingsPage.AppendLog(string message) => Report(message);
    event Action? IMcpSettings.McpDisplayPreferencesChanged { add => SettingsDisplayChanged += value; remove => SettingsDisplayChanged -= value; }
    event Action? ISettingsPage.SettingsNumericValuesChanged { add => SettingsNumbersChanged += value; remove => SettingsNumbersChanged -= value; }
    event Action? ISettingsPage.SpecialSettingsChanged { add => SettingsSpecialChanged += value; remove => SettingsSpecialChanged -= value; }

    partial void RefreshSettings()
    {
        var old = _settingsBasis;
        var now = Current;
        _settingsBasis = now;
        if (old?.Package != now?.Package) Notify(nameof(ISettingsPage.SettingsState));
        if (_settingsOnline == SettingsOnline && old?.Position.Epoch == now?.Position.Epoch &&
            old?.Profile?.Version == now?.Profile?.Version && old?.Revision == now?.Revision && old?.Settings == now?.Settings &&
            old?.Profile?.Policy == now?.Profile?.Policy && old?.Profile?.ModelInstalled == now?.Profile?.ModelInstalled &&
            old?.Active == now?.Active) return;
        _settingsOnline = SettingsOnline;
        ++_settingsGeneration;
        Notify(nameof(BooleanSettingsModel.SettingsSnapshot));
        Notify(nameof(ISettingsPage.SettingsGeneration));
        SettingsNumbersChanged?.Invoke();
        SettingsSpecialChanged?.Invoke();
        SettingsDisplayChanged?.Invoke();
    }

    private bool SettingsSame(Snapshot basis) => SettingsOnline && Current is { } now &&
        now.Position.Epoch == basis.Position.Epoch && now.Revision == basis.Revision && now.Profile?.Version == basis.Profile?.Version;

    private async Task<bool> SendSettingsAsync(Snapshot? basis, Command command)
    {
        if (basis == null || !SettingsSame(basis) || _session.HasPending)
        {
            Report("后台未连接、设置已变化或有待核实操作，请刷新后再试。");
            return false;
        }
        try
        {
            var reply = await _session.SendForEpochAsync(command, basis.Position.Epoch);
            if (reply.Error is { } error)
            {
                Report(error.MayHaveApplied ? "设置结果待核实，请刷新后确认。" : error.Message + error.Action);
                return false;
            }
            await _session.RefreshAsync();
            if (SettingsOnline && Current?.Position.Epoch == basis.Position.Epoch) return true;
        }
        catch (Exception)
        {
            if (!_detached && SettingsSame(basis))
                FailureLog.Write("settings.send", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            /* Never include the command payload or transport exception in status text. */
        }
        Report("后台连接已中断或发生切换。请核对设置结果，未自动重发。");
        return false;
    }

    private Task<bool> SavePreferenceAsync(string key, string? name = null, bool? enabled = null, long? generation = null)
    {
        var basis = Current;
        if (generation != null && generation != _settingsGeneration)
        {
            Report("设置已变化，请核对当前值后重新选择。");
            return Task.FromResult(false);
        }
        return SendSettingsAsync(basis, new("profile", Guid.NewGuid(), basis?.Revision ?? -1, key, name,
            Enabled: enabled, Version: basis?.Profile?.Version));
    }

    internal Task<bool> SaveWindowAsync(WindowPreferences expected, WindowPreferences next)
    {
        if (Current?.Profile?.Window != expected && !SettingsWindowEqual(Current?.Profile?.Window, expected))
        {
            Report("窗口偏好已由其他操作修改，请重新核对。");
            return Task.FromResult(false);
        }
        return SavePreferenceAsync("window-layout", JsonSerializer.Serialize(next));
    }

    private static bool SettingsWindowEqual(WindowPreferences? left, WindowPreferences right) => left != null &&
        left with { SurfaceLayoutRatios = right.SurfaceLayoutRatios, SurfaceSlotOrder = right.SurfaceSlotOrder } == right &&
        left.SurfaceSlotOrder.SequenceEqual(right.SurfaceSlotOrder) && left.SurfaceLayoutRatios.Count == right.SurfaceLayoutRatios.Count &&
        left.SurfaceLayoutRatios.All(item => right.SurfaceLayoutRatios.TryGetValue(item.Key, out var value) && item.Value == value);
    private Task<bool> ChangeWindowAsync(Func<WindowPreferences, WindowPreferences> change) => Current?.Profile?.Window is { } w
        ? SaveWindowAsync(w, change(w)) : Task.FromResult(false);
    IReadOnlyList<KeyValuePair<string,string>> IDisplaySettings.BackdropItems => WindowBackdrops.Items;
    IReadOnlyList<KeyValuePair<string,string>> IDisplaySettings.ThemeItems => AppConfig.ThemeItems;
    IReadOnlyList<KeyValuePair<string,string>> IDisplaySettings.CloseActionItems => CloseDecision.Items;
    Task<bool> IDisplaySettings.SetBackdropOpacityAsync(int opacity) => ChangeWindowAsync(w => w with { BackdropOpacity = opacity });
    Task<bool> IDisplaySettings.TrySaveBackdropAsync(string backdrop, string correlation) => ChangeWindowAsync(w => w with { Backdrop = backdrop });
    Task<bool> IDisplaySettings.SaveCloseActionAsync(string action) => ChangeWindowAsync(w => w with { CloseAction = action });
    Task<bool> IDisplaySettings.TrySaveThemeAsync(string theme, string correlation) => SavePreferenceAsync("theme", theme);

    SettingsUiSnapshot ISettingsPage.CaptureSettingsUiSnapshot()
    {
        var p = Current?.Profile;
        var s = p?.Preferences;
        var w = p?.Window;
        var d = SettingsDefaults;
        return new(p?.Theme ?? d.Theme, w?.Backdrop ?? d.Backdrop, w?.BackdropOpacity ?? d.BackdropOpacity,
            s?.ClientMode ?? d.Rdp.ClientMode, s?.RenderBackend ?? d.Rdp.RenderBackend, s?.DecodeBackend ?? d.Rdp.DecodeBackend,
            p?.UpdateChannel ?? d.UpdateChannel, w?.CloseAction ?? d.Window.CloseAction, s?.UpdateCheckMode ?? d.UpdateCheckMode,
            s?.UpdateProxyMode ?? d.UpdateProxyMode, s?.UpdateProxyUrl ?? "", s?.DeveloperMode ?? false, s?.ShowEmbeddedRdpFps ?? false,
            s?.AutoReturnToControllerSession ?? d.Rdp.AutoReturnToControllerSession, s?.LowChromaAvc444 ?? d.Rdp.LowChromaAvc444,
            s?.ChannelPasswordNeverExpires ?? d.Rdp.ChannelPasswordNeverExpires, s?.ExternalLogKeepFiles ?? d.ExternalLogKeepFiles,
            s?.ShutdownDelaySeconds ?? d.ShutdownDelaySeconds, s?.ConnectTimeoutSeconds ?? d.Rdp.ConnectTimeoutSeconds,
            p?.Policy?.UploadChoice == true, s?.RdpAccelerationPrefix ?? "");
    }

    private SettingsReadOnlySnapshot ReadBooleanSettings()
    {
        var p = Current?.Profile;
        var s = p?.Preferences;
        var rev = _settingsGeneration;
        return new(s?.ShutdownAfterDone ?? false, p?.AutoExit ?? false, s?.EnableTimeoutScreenshot ?? false,
            s?.EnableLogErrorScreenshot ?? false, s?.TrimWorkingSetOnIdle ?? false, p?.TaskNotices ?? false,
            p?.ChannelNotices ?? false, Current?.Settings.Notifications ?? false, s?.NotifyLocalTaskDone ?? false,
            s?.AudioEnabled ?? false, s?.GfxEnabled ?? false,
            rev, rev, rev, rev, rev, rev, rev, rev, rev, rev, rev, "", "", "", "", "", "", "", "", "", "", "", rev, "");
    }

    private async Task<SetSettingsBooleanResult> SaveBooleanSettingsAsync(SetSettingsBooleanCommand command)
    {
        var key = command.Key switch
        {
            SettingKey.ShutdownAfterDone => "shutdown_after_done", SettingKey.AutoExitAfterDone => "auto-exit",
            SettingKey.EnableTimeoutScreenshot => "enable_timeout_screenshot", SettingKey.EnableLogErrorScreenshot => "enable_log_error_screenshot",
            SettingKey.TrimWorkingSetOnIdle => "trim_working_set_on_idle", SettingKey.NotifyOnTaskDone => "task-notices",
            SettingKey.NotifyOnChannelDone => "channel-notices", SettingKey.NotifyLocalTaskDone => "notify_local_task_done",
            SettingKey.AudioEnabled => "audio_enabled", SettingKey.GfxEnabled => "gfx_enabled", SettingKey.NotifyOnAllDone => null,
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };
        bool ok = command.ExpectedRevision == _settingsGeneration && Current is { } basis && (key == null
            ? await SendSettingsAsync(basis, new("settings", Guid.NewGuid(), basis.Settings.Revision, Enabled: command.Value))
            : await SavePreferenceAsync(key, enabled: command.Value, generation: command.ExpectedRevision));
        var read = ReadBooleanSettings();
        bool actual = command.Key switch
        {
            SettingKey.ShutdownAfterDone => read.ShutdownAfterDone, SettingKey.AutoExitAfterDone => read.AutoExitAfterDone,
            SettingKey.EnableTimeoutScreenshot => read.EnableTimeoutScreenshot, SettingKey.EnableLogErrorScreenshot => read.EnableLogErrorScreenshot,
            SettingKey.TrimWorkingSetOnIdle => read.TrimWorkingSetOnIdle, SettingKey.NotifyOnTaskDone => read.NotifyOnTaskDone,
            SettingKey.NotifyOnChannelDone => read.NotifyOnChannelDone, SettingKey.NotifyOnAllDone => read.NotifyOnAllDone,
            SettingKey.NotifyLocalTaskDone => read.NotifyLocalTaskDone, SettingKey.AudioEnabled => read.AudioEnabled, _ => read.GfxEnabled
        };
        ok &= actual == command.Value;
        return new(actual, _settingsGeneration, ok, !ok && SettingsOnline && !_session.HasPending,
            ok ? "" : "未确认保存，请核对当前开关。", command.RequestId);
    }

    StartupPreference ISettingsPage.StartupSettings => new(Current?.Profile?.Policy?.Startup == "on", _settingsGeneration);
    async Task<StartupPreferenceResult> ISettingsPage.SetStartupPreferenceAsync(StartupPreferenceCommand command)
    {
        var basis = Current;
        var state = basis?.Profile?.Policy?.Startup;
        if (basis == null || !SettingsOnline || _session.HasPending || command.ExpectedRevision != _settingsGeneration ||
            state is not ("on" or "off"))
        {
            Report(state == "conflict" ? "同名登录启动项不属于当前程序，未覆盖。" : "登录启动项不可用或设置已变化，请刷新后核对。");
            return new(SettingsPageModel.StartupSettings, false, true);
        }
        // The elevated window cannot rely on a normal Run entry to start an
        // equal-integrity Host. Existing, verified tray entries can be removed.
        if (command.Enabled)
        {
            Report("登录时无法确认后台与当前窗口权限一致，暂不能开启自启动。请登录后手动启动 Yomori。");
            return new(SettingsPageModel.StartupSettings, false, true);
        }
        bool ok = await SavePreferenceAsync("startup", state, command.Enabled, command.ExpectedRevision);
        if (!ok)
        {
            // A rejected or interrupted command may leave a cached pre-write snapshot.
            try { await _session.RefreshAsync(); }
            catch
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.settings.startup-refresh.9f6a1d2d", handledRoute: true);
                return new(SettingsPageModel.StartupSettings, false, false);
            }
        }
        var actual = SettingsPageModel.StartupSettings;
        var observed = Current?.Profile?.Policy?.Startup;
        bool verified = SettingsOnline && !_session.HasPending && Current?.Position.Epoch == basis.Position.Epoch;
        bool saved = verified && ok && observed == "off";
        return new(actual, saved, saved || (verified && observed == state));
    }
    Task<bool> ISettingsPage.SetShutdownDelaySecondsAsync(int seconds) => SavePreferenceAsync("shutdown-delay", seconds.ToString());
    Task<bool> ISettingsPage.TrySaveExternalLogKeepFilesAsync(int value, string correlation) => SavePreferenceAsync("external-log-keep", value.ToString());
    (bool Installed, bool Enabled, bool ErrorsEnabled, string DisplayName) ISettingsPage.LogModel =>
        (Current?.Profile?.ModelInstalled == true, Current?.Profile?.LogModel == true, Current?.Profile?.AnalyzeHistory == true, "GPU 日志模型");
    async Task<string?> ISettingsPage.SetTaskLogModelEnabledAsync(bool enabled) =>
        await SavePreferenceAsync("log-model", enabled: enabled) ? null : "后台未确认模型设置。";
    async Task<string?> ISettingsPage.SetTaskLogModelErrorsEnabledAsync(bool enabled) =>
        await SavePreferenceAsync("history-model", enabled: enabled) ? null : "后台未确认历史分析设置。";

    IReadOnlyList<KeyValuePair<string,string>> IRemoteSettings.ClientModeItems => ClientModes.Items;
    string IRemoteSettings.ChannelAgentActionText => ((IChannelsPage)this).ChannelAgentActionText;
    string IRemoteSettings.ChannelAgentStatusText => ((IChannelsPage)this).ChannelAgentStatusText;
    string IRemoteSettings.ChannelReadinessText => ((IChannelsPage)this).ChannelReadinessText;
    string IRemoteSettings.ChannelSessionSummary => ((IChannelsPage)this).ChannelSessionSummary;
    ICommand IRemoteSettings.DeployChannelAgentCommand => ((IChannelsPage)this).DeployChannelAgentCommand;
    ICommand IRemoteSettings.RemoveAgentCommand => ((IChannelsPage)this).RemoveAgentCommand;
    RdpBackendSnapshot IRemoteSettings.RdpBackendSettings => new(SettingsPageModel.CaptureSettingsUiSnapshot().RenderBackend,
        _settingsGeneration, SettingsPageModel.CaptureSettingsUiSnapshot().DecodeBackend, _settingsGeneration);
    async Task<SetRdpBackendResult> IRemoteSettings.SetRdpBackendAsync(SetRdpBackendCommand command)
    {
        bool render = command.Key == RdpBackendSettingKey.Render;
        bool ok = await SavePreferenceAsync(render ? "render" : "decode", command.Requested, generation: command.ExpectedRevision);
        var state = SettingsPageModel.RdpBackendSettings;
        return new(render ? state.Render : state.Decode, _settingsGeneration, ok);
    }
    Task<bool> IRemoteSettings.SetConnectTimeoutSecondsAsync(int seconds) => SavePreferenceAsync("connect-timeout", seconds.ToString());
    Task<bool> IRemoteSettings.TrySaveClientModeAsync(string mode, string correlation) => SavePreferenceAsync("client-mode", mode);
    Task<bool> IRemoteSettings.TrySaveRdpAccelerationPrefixAsync(string prefix, string correlation) => SavePreferenceAsync("rdp-prefix", prefix);

    SpecialSettingSnapshot ISettingsPage.CaptureSpecialSetting(SpecialSettingKey key)
    {
        var s = Current?.Profile?.Preferences;
        bool value = key switch
        {
            SpecialSettingKey.LowChromaAvc444 => s?.LowChromaAvc444 == true,
            SpecialSettingKey.AutoReturnToControllerSession => s?.AutoReturnToControllerSession == true,
            SpecialSettingKey.UuSessionFix => s?.UuSessionFixEnabled == true,
            SpecialSettingKey.ChannelPasswordNeverExpires => s?.ChannelPasswordNeverExpires == true,
            SpecialSettingKey.Telemetry => Current?.Profile?.Policy?.UploadChoice == true,
            SpecialSettingKey.DeveloperMode => s?.DeveloperMode == true,
            SpecialSettingKey.EmbeddedRdpFps => s?.ShowEmbeddedRdpFps == true,
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };
        if (key == SpecialSettingKey.UuSessionFix)
            return new(value, _settingsGeneration, "", true, "当前后台不提供 UU 会话修正，保留已有偏好。");
        return new(value, _settingsGeneration, "", !SettingsOnline,
            key == SpecialSettingKey.Telemetry ? "本工作区仅保存上报许可，当前后台不上传使用统计或原始脚本日志。关闭不会更改其他副本的许可，也不会清理其待上传队列。" : "");
    }
    async Task<SpecialSettingResult> ISettingsPage.ApplySpecialSettingAsync(SpecialSettingCommand command)
    {
        if (command.Key == SpecialSettingKey.ChannelPasswordNeverExpires)
        {
            var now = Current;
            var accepted = now != null && command.ExpectedRevision == _settingsGeneration &&
                await ConfirmSettingsRequestAsync(now, "password-policy", command.Value ? "enable" : null,
                    () => Views.SettingsPage.ConfirmHostSettingsAsync(command.Value ? "启用通道账户密码永不过期？" : "恢复通道账户密码到期策略？",
                        "后台将核对所有本机通道账户（含停用通道）并修改 Windows 密码到期策略。若会造成密码立即过期，操作将中止。")) != null;
            if (accepted)
            {
                try { await _session.RefreshAsync(); }
                catch
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.settings.special-refresh.cd3f474d", handledRoute: true);
                    accepted = false;
                }
            }
            var read = SettingsPageModel.CaptureSpecialSetting(command.Key);
            accepted &= now?.Position.Epoch == Current?.Position.Epoch && read.Value == command.Value;
            return new(accepted, accepted, false, SettingsOnline, read, accepted ? "" : "密码到期策略未确认，请核对系统状态。");
        }
        var key = command.Key switch
        {
            SpecialSettingKey.LowChromaAvc444 => "low_chroma_avc444",
            SpecialSettingKey.AutoReturnToControllerSession => "auto_return_to_controller_session",
            SpecialSettingKey.UuSessionFix => "uu_session_fix_enabled",
            SpecialSettingKey.Telemetry => "telemetry", SpecialSettingKey.DeveloperMode => "developer_mode",
            SpecialSettingKey.EmbeddedRdpFps => "show_embedded_rdp_fps",
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };
        bool ok = await SavePreferenceAsync(key, enabled: command.Value, generation: command.ExpectedRevision);
        var actual = SettingsPageModel.CaptureSpecialSetting(command.Key);
        ok &= actual.Value == command.Value;
        return new(ok, ok, false, SettingsOnline && !_session.HasPending, actual, ok ? "" : "后台未确认更改，请核对权限和配置版本。");
    }
}
