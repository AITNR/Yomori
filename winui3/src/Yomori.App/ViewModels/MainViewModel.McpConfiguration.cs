using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal bool CanEditMcpConfiguration => !_applyingConfig;

    internal event Action? McpDisplayPreferencesChanged;

    internal sealed record McpUiSnapshot(
        bool Enabled,
        bool Locked,
        int Port,
        bool WindowVideoEnabled,
        int WindowVideoFps,
        bool UuSessionFixEnabled,
        string Endpoint);

    internal enum SettingKey
    {
        AutoStartTasks,
        ShutdownAfterDone,
        AutoExitAfterDone,
        EnableTimeoutScreenshot,
        EnableLogErrorScreenshot,
        TrimWorkingSetOnIdle,
        NotifyOnTaskDone,
        NotifyOnChannelDone,
        NotifyOnAllDone,
        NotifyLocalTaskDone,
        AudioEnabled,
        GfxEnabled,
    }

    public sealed record SettingsReadOnlySnapshot(
        bool AutoStartTasks,
        bool ShutdownAfterDone,
        bool AutoExitAfterDone,
        bool EnableTimeoutScreenshot,
        bool EnableLogErrorScreenshot,
        bool TrimWorkingSetOnIdle,
        bool NotifyOnTaskDone,
        bool NotifyOnChannelDone,
        bool NotifyOnAllDone,
        bool NotifyLocalTaskDone,
        bool AudioEnabled,
        bool GfxEnabled,
        long AutoStartTasksRevision,
        long ShutdownAfterDoneRevision,
        long AutoExitAfterDoneRevision,
        long EnableTimeoutScreenshotRevision,
        long EnableLogErrorScreenshotRevision,
        long TrimWorkingSetOnIdleRevision,
        long NotifyOnTaskDoneRevision,
        long NotifyOnChannelDoneRevision,
        long NotifyOnAllDoneRevision,
        long NotifyLocalTaskDoneRevision,
        long AudioEnabledRevision,
        long GfxEnabledRevision,
        string AutoStartTasksRequestId,
        string ShutdownAfterDoneRequestId,
        string AutoExitAfterDoneRequestId,
        string EnableTimeoutScreenshotRequestId,
        string EnableLogErrorScreenshotRequestId,
        string TrimWorkingSetOnIdleRequestId,
        string NotifyOnTaskDoneRequestId,
        string NotifyOnChannelDoneRequestId,
        string NotifyOnAllDoneRequestId,
        string NotifyLocalTaskDoneRequestId,
        string AudioEnabledRequestId,
        string GfxEnabledRequestId,
        long Revision,
        string RequestId);

    internal readonly record struct SetSettingsBooleanCommand(
        SettingKey Key,
        bool Value,
        long ExpectedRevision,
        string RequestId);

    internal readonly record struct SetSettingsBooleanResult(
        bool ActualValue,
        long Revision,
        bool Saved,
        bool RolledBack,
        string Error,
        string RequestId);

    internal sealed record SettingsUiSnapshot(
        string Theme,
        string Backdrop,
        int BackdropOpacity,
        string ClientMode,
        string RenderBackend,
        string DecodeBackend,
        string UpdateChannel,
        string CloseAction,
        string UpdateCheckMode,
        string UpdateProxyMode,
        string UpdateProxyUrl,
        bool DeveloperMode,
        bool ShowEmbeddedRdpFps,
        bool AutoReturnToControllerSession,
        bool LowChromaAvc444,
        bool ChannelPasswordNeverExpires,
        int ExternalLogKeepFiles,
        int ShutdownDelaySeconds,
        int ConnectTimeoutSeconds,
        bool TelemetryUploadEnabled,
        string RdpAccelerationPrefix);

    internal readonly record struct McpApplyResult(
        bool Changed,
        bool Saved,
        bool Applied,
        bool RolledBack,
        McpUiSnapshot Snapshot,
        string Error)
    {
        internal bool Succeeded => Saved && Applied;
    }

    internal readonly record struct ChannelPasswordPolicyApplyResult(
        bool AllOk,
        bool Saved,
        bool RolledBack,
        bool SystemAligned,
        bool ChannelPasswordNeverExpires,
        string Summary,
        int Changed,
        string Error);

    internal bool UuSessionFixEnabled => RdpSettings.UuSessionFixEnabled;

    private readonly object _settingsBooleanGate = new();
    private readonly long[] _settingsBooleanRevisions = new long[Enum.GetValues<SettingKey>().Length];
    private readonly string[] _settingsBooleanRequestIds = Enumerable.Repeat(string.Empty, Enum.GetValues<SettingKey>().Length).ToArray();
    private int _settingsBooleanWatchAttached;
    private long _settingsBooleanRequestRevision;
    private string _settingsBooleanRequestId = "";

    public SettingsReadOnlySnapshot SettingsSnapshot => CaptureSettingsReadOnlySnapshot();

    internal SettingsReadOnlySnapshot CaptureSettingsReadOnlySnapshot()
    {
        EnsureSettingsBooleanWatch();
        lock (_settingsBooleanGate)
        {
            return new(
                Config.AutoStartTasks,
                Config.ShutdownAfterDone,
                Config.AutoExitAfterDone,
                Config.EnableTimeoutScreenshot,
                Config.EnableLogErrorScreenshot,
                Config.TrimWorkingSetOnIdle,
                Config.Rdp.NotifyOnTaskDone,
                Config.Rdp.NotifyOnChannelDone,
                Config.Rdp.NotifyOnAllDone,
                Config.Rdp.NotifyLocalTaskDone,
                Config.Rdp.AudioEnabled,
                Config.Rdp.GfxEnabled,
                _settingsBooleanRevisions[(int)SettingKey.AutoStartTasks],
                _settingsBooleanRevisions[(int)SettingKey.ShutdownAfterDone],
                _settingsBooleanRevisions[(int)SettingKey.AutoExitAfterDone],
                _settingsBooleanRevisions[(int)SettingKey.EnableTimeoutScreenshot],
                _settingsBooleanRevisions[(int)SettingKey.EnableLogErrorScreenshot],
                _settingsBooleanRevisions[(int)SettingKey.TrimWorkingSetOnIdle],
                _settingsBooleanRevisions[(int)SettingKey.NotifyOnTaskDone],
                _settingsBooleanRevisions[(int)SettingKey.NotifyOnChannelDone],
                _settingsBooleanRevisions[(int)SettingKey.NotifyOnAllDone],
                _settingsBooleanRevisions[(int)SettingKey.NotifyLocalTaskDone],
                _settingsBooleanRevisions[(int)SettingKey.AudioEnabled],
                _settingsBooleanRevisions[(int)SettingKey.GfxEnabled],
                _settingsBooleanRequestIds[(int)SettingKey.AutoStartTasks],
                _settingsBooleanRequestIds[(int)SettingKey.ShutdownAfterDone],
                _settingsBooleanRequestIds[(int)SettingKey.AutoExitAfterDone],
                _settingsBooleanRequestIds[(int)SettingKey.EnableTimeoutScreenshot],
                _settingsBooleanRequestIds[(int)SettingKey.EnableLogErrorScreenshot],
                _settingsBooleanRequestIds[(int)SettingKey.TrimWorkingSetOnIdle],
                _settingsBooleanRequestIds[(int)SettingKey.NotifyOnTaskDone],
                _settingsBooleanRequestIds[(int)SettingKey.NotifyOnChannelDone],
                _settingsBooleanRequestIds[(int)SettingKey.NotifyOnAllDone],
                _settingsBooleanRequestIds[(int)SettingKey.NotifyLocalTaskDone],
                _settingsBooleanRequestIds[(int)SettingKey.AudioEnabled],
                _settingsBooleanRequestIds[(int)SettingKey.GfxEnabled],
                _settingsBooleanRequestRevision,
                _settingsBooleanRequestId);
        }
    }

    private void EnsureSettingsBooleanWatch()
    {
        lock (_settingsBooleanGate)
        {
            if (_settingsBooleanWatchAttached != 0) return;
            _settingsBooleanWatchAttached = 1;
            Config.PropertyChanged += OnSettingsBooleanPropertyChanged;
            Config.Rdp.PropertyChanged += OnSettingsBooleanPropertyChanged;
        }
    }

    private void OnSettingsBooleanPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!TryGetSettingKey(args.PropertyName, out var key)) return;
        var isRdpSetting = key is SettingKey.NotifyOnTaskDone or SettingKey.NotifyOnChannelDone or
            SettingKey.NotifyOnAllDone or SettingKey.NotifyLocalTaskDone or SettingKey.AudioEnabled or SettingKey.GfxEnabled;
        if (isRdpSetting ? !ReferenceEquals(sender, Config.Rdp) : !ReferenceEquals(sender, Config)) return;
        var index = (int)key;
        lock (_settingsBooleanGate)
        {
            _settingsBooleanRevisions[index]++;
            _settingsBooleanRequestIds[index] = "";
        }

        Post(() => OnPropertyChanged(nameof(SettingsSnapshot)));
    }

    private static bool TryGetSettingKey(string? propertyName, out SettingKey key)
    {
        switch (propertyName)
        {
            case nameof(AppConfig.AutoStartTasks):
                key = SettingKey.AutoStartTasks;
                return true;
            case nameof(AppConfig.ShutdownAfterDone):
                key = SettingKey.ShutdownAfterDone;
                return true;
            case nameof(AppConfig.AutoExitAfterDone):
                key = SettingKey.AutoExitAfterDone;
                return true;
            case nameof(AppConfig.EnableTimeoutScreenshot):
                key = SettingKey.EnableTimeoutScreenshot;
                return true;
            case nameof(AppConfig.EnableLogErrorScreenshot):
                key = SettingKey.EnableLogErrorScreenshot;
                return true;
            case nameof(AppConfig.TrimWorkingSetOnIdle):
                key = SettingKey.TrimWorkingSetOnIdle;
                return true;
            case nameof(RdpConfig.NotifyOnTaskDone):
                key = SettingKey.NotifyOnTaskDone;
                return true;
            case nameof(RdpConfig.NotifyOnChannelDone):
                key = SettingKey.NotifyOnChannelDone;
                return true;
            case nameof(RdpConfig.NotifyOnAllDone):
                key = SettingKey.NotifyOnAllDone;
                return true;
            case nameof(RdpConfig.NotifyLocalTaskDone):
                key = SettingKey.NotifyLocalTaskDone;
                return true;
            case nameof(RdpConfig.AudioEnabled):
                key = SettingKey.AudioEnabled;
                return true;
            case nameof(RdpConfig.GfxEnabled):
                key = SettingKey.GfxEnabled;
                return true;
            default:
                key = default;
                return false;
        }
    }

    private bool ReadSettingsBoolean(SettingKey key) => key switch
    {
        SettingKey.AutoStartTasks => Config.AutoStartTasks,
        SettingKey.ShutdownAfterDone => Config.ShutdownAfterDone,
        SettingKey.AutoExitAfterDone => Config.AutoExitAfterDone,
        SettingKey.EnableTimeoutScreenshot => Config.EnableTimeoutScreenshot,
        SettingKey.EnableLogErrorScreenshot => Config.EnableLogErrorScreenshot,
        SettingKey.TrimWorkingSetOnIdle => Config.TrimWorkingSetOnIdle,
        SettingKey.NotifyOnTaskDone => Config.Rdp.NotifyOnTaskDone,
        SettingKey.NotifyOnChannelDone => Config.Rdp.NotifyOnChannelDone,
        SettingKey.NotifyOnAllDone => Config.Rdp.NotifyOnAllDone,
        SettingKey.NotifyLocalTaskDone => Config.Rdp.NotifyLocalTaskDone,
        SettingKey.AudioEnabled => Config.Rdp.AudioEnabled,
        SettingKey.GfxEnabled => Config.Rdp.GfxEnabled,
        _ => false,
    };

    private void WriteSettingsBoolean(SettingKey key, bool value)
    {
        switch (key)
        {
            case SettingKey.AutoStartTasks:
                Config.AutoStartTasks = value;
                return;
            case SettingKey.ShutdownAfterDone:
                Config.ShutdownAfterDone = value;
                return;
            case SettingKey.AutoExitAfterDone:
                Config.AutoExitAfterDone = value;
                return;
            case SettingKey.EnableTimeoutScreenshot:
                Config.EnableTimeoutScreenshot = value;
                return;
            case SettingKey.EnableLogErrorScreenshot:
                Config.EnableLogErrorScreenshot = value;
                return;
            case SettingKey.TrimWorkingSetOnIdle:
                Config.TrimWorkingSetOnIdle = value;
                return;
            case SettingKey.NotifyOnTaskDone:
                Config.Rdp.NotifyOnTaskDone = value;
                return;
            case SettingKey.NotifyOnChannelDone:
                Config.Rdp.NotifyOnChannelDone = value;
                return;
            case SettingKey.NotifyOnAllDone:
                Config.Rdp.NotifyOnAllDone = value;
                return;
            case SettingKey.NotifyLocalTaskDone:
                Config.Rdp.NotifyLocalTaskDone = value;
                return;
            case SettingKey.AudioEnabled:
                Config.Rdp.AudioEnabled = value;
                return;
            case SettingKey.GfxEnabled:
                Config.Rdp.GfxEnabled = value;
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(key));
        }
    }

    private static string SettingsBooleanOperation(SettingKey key) => key switch
    {
        SettingKey.AutoStartTasks => "settings.auto-start-tasks",
        SettingKey.ShutdownAfterDone => "settings.shutdown-after-done",
        SettingKey.AutoExitAfterDone => "settings.auto-exit-after-done",
        SettingKey.EnableTimeoutScreenshot => "settings.timeout-screenshot",
        SettingKey.EnableLogErrorScreenshot => "settings.log-error-screenshot",
        SettingKey.TrimWorkingSetOnIdle => "settings.trim-working-set-on-idle",
        SettingKey.NotifyOnTaskDone => "settings.notify-task",
        SettingKey.NotifyOnChannelDone => "settings.notify-channel",
        SettingKey.NotifyOnAllDone => "settings.notify-all",
        SettingKey.NotifyLocalTaskDone => "settings.notify-local-task",
        SettingKey.AudioEnabled => "settings.rdp-audio",
        SettingKey.GfxEnabled => "settings.rdp-gfx",
        _ => throw new ArgumentOutOfRangeException(nameof(key)),
    };

    internal SetSettingsBooleanResult SetSettingsBoolean(SetSettingsBooleanCommand command)
    {
        var requestId = command.RequestId ?? "";
        if (!Enum.IsDefined(command.Key))
        {
            return new(false, 0, false, false, "未知设置项。", requestId);
        }

        EnsureSettingsBooleanWatch();
        var index = (int)command.Key;
        if (string.IsNullOrWhiteSpace(requestId))
        {
            lock (_settingsBooleanGate)
            {
                return new(ReadSettingsBoolean(command.Key), _settingsBooleanRevisions[index],
                    false, false, "请求编号不能为空。", requestId);
            }
        }

        bool previous;
        lock (_settingsBooleanGate)
        {
            var currentRevision = _settingsBooleanRevisions[index];
            if (command.ExpectedRevision != currentRevision)
            {
                return new(ReadSettingsBoolean(command.Key), currentRevision, false, false,
                    "设置版本已变化，请按最新值重试。", requestId);
            }
            _settingsBooleanRevisions[index]++;
            previous = ReadSettingsBoolean(command.Key);
        }

        var actual = previous;
        var saved = false;
        var rolledBack = false;
        var error = "";
        if (previous == command.Value)
        {
            saved = true;
        }
        else
        {
            try
            {
                saved = TrySaveEdit(
                    SettingsBooleanOperation(command.Key),
                    requestId,
                    () => WriteSettingsBoolean(command.Key, command.Value),
                    () => WriteSettingsBoolean(command.Key, previous));
            }
            catch (Exception exception)
            {
                FailureLog.Write(SettingsBooleanOperation(command.Key) + "-exception", exception, requestId);
                error = exception.Message.Length == 0 ? exception.GetType().Name : exception.Message;
            }

            actual = ReadSettingsBoolean(command.Key);
            if (!saved)
            {
                if (actual != previous)
                {
                    try
                    {
                        WriteSettingsBoolean(command.Key, previous);
                        actual = ReadSettingsBoolean(command.Key);
                    }
                    catch (Exception exception)
                    {
                        FailureLog.Write(SettingsBooleanOperation(command.Key) + "-rollback-exception",
                            exception, requestId);
                        var detail = exception.Message.Length == 0
                            ? exception.GetType().Name
                            : exception.Message;
                        error = error.Length == 0
                            ? "恢复旧值异常：" + detail
                            : error + "；恢复旧值异常：" + detail;
                    }
                }

                if (actual == previous)
                {
                    rolledBack = previous != command.Value;
                    if (error.Length == 0) error = "设置未能保存，已恢复原值。";
                }
                else
                {
                    error = error.Length == 0
                        ? "设置未能保存，且恢复原值失败。"
                        : error + "；恢复原值失败。";
                }
            }
        }

        long revision;
        lock (_settingsBooleanGate)
        {
            revision = _settingsBooleanRevisions[index];
            _settingsBooleanRequestRevision++;
            _settingsBooleanRequestId = requestId;
            _settingsBooleanRequestIds[index] = requestId;
        }

        OnPropertyChanged(nameof(SettingsSnapshot));
        return new(actual, revision, saved, rolledBack, error, requestId);
    }

    internal SettingsUiSnapshot CaptureSettingsUiSnapshot()
    {
        EnsureSettingsNumericWatch();
        return new(
        Config.Theme,
        Config.Backdrop,
        Config.BackdropOpacity,
        RdpSettings.ClientMode,
        RdpSettings.RenderBackend,
        RdpSettings.DecodeBackend,
        Config.UpdateChannel,
        Config.Window.CloseAction,
        Config.UpdateCheckMode,
        Config.UpdateProxyMode,
        Config.UpdateProxyUrl,
        Config.DeveloperMode,
        Config.ShowEmbeddedRdpFps,
        RdpSettings.AutoReturnToControllerSession,
        RdpSettings.LowChromaAvc444,
        RdpSettings.ChannelPasswordNeverExpires,
        Config.ExternalLogKeepFiles,
        Config.ShutdownDelaySeconds,
        RdpSettings.ConnectTimeoutSeconds,
        Config.TelemetryUploadEnabled,
        Config.RdpAccelerationPrefix);
    }

    internal void SetShutdownDelaySeconds(int seconds) => Config.ShutdownDelaySeconds = seconds;

    internal void SetConnectTimeoutSeconds(int seconds) => RdpSettings.ConnectTimeoutSeconds = seconds;

    internal bool TrySaveExternalLogKeepFiles(int value, string correlation)
    {
        var previous = Config.ExternalLogKeepFiles;
        if (previous == value) return true;
        return TrySaveEdit("settings.external-log-keep", correlation,
            () => Config.ExternalLogKeepFiles = value,
            () => Config.ExternalLogKeepFiles = previous);
    }

    internal UpdateNetworkSettings CaptureUpdateNetworkSettings() => UpdateNetworkSettings.FromConfig(Config);

    internal AppConfig CaptureOnboardingConfigSnapshot() => Config.CloneWithTasks([]);

    internal bool RdpEnabled => RdpSettings.Enabled;

    internal bool ScriptPreferMirrorChyan => Config.PreferMirrorChyanForScripts;

    internal bool IsRemoteRdpChannel(string channelId)
    {
        if (!RdpSettings.Enabled || channelId.Length == 0) return false;
        var channel = Config.Rdp.Channels.FirstOrDefault(item =>
            string.Equals(item.Id, channelId, StringComparison.OrdinalIgnoreCase));
        return channel is not null && !RdpTargets.IsLocal(channel.Host);
    }

    internal bool TrySetScriptPreferMirrorChyan(bool enabled, string correlation)
    {
        var previous = Config.PreferMirrorChyanForScripts;
        if (previous == enabled) return true;
        return TrySaveEdit("settings.script-mirror-chyan", correlation,
            () => Config.PreferMirrorChyanForScripts = enabled,
            () => Config.PreferMirrorChyanForScripts = previous);
    }

    private int _settingsNumericWatchAttached;

    internal event Action? SettingsNumericValuesChanged;

    private void EnsureSettingsNumericWatch()
    {
        if (Interlocked.Exchange(ref _settingsNumericWatchAttached, 1) != 0) return;
        Config.PropertyChanged += OnSettingsNumericPropertyChanged;
        RdpSettings.PropertyChanged += OnSettingsNumericPropertyChanged;
    }

    private void OnSettingsNumericPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is "ShutdownDelaySeconds" or "ConnectTimeoutSeconds" or "ExternalLogKeepFiles"
            or "McpPort" or "McpWindowVideoFps" or null or "")
            SettingsNumericValuesChanged?.Invoke();
    }

    internal bool TrySaveTheme(string theme, string correlation)
    {
        var previous = Config.Theme;
        if (previous == theme) return true;
        return TrySaveEdit("settings.theme", correlation,
            () => Config.Theme = theme,
            () => Config.Theme = previous);
    }

    internal bool TrySaveBackdrop(string backdrop, string correlation)
    {
        var previous = Config.Backdrop;
        if (previous == backdrop) return true;
        return TrySaveEdit("settings.backdrop", correlation,
            () => Config.Backdrop = backdrop,
            () => Config.Backdrop = previous);
    }

    internal void SetBackdropOpacity(int opacity) => Config.BackdropOpacity = opacity;

    internal bool TrySaveDeveloperMode(bool enabled, string correlation)
    {
        var previous = Config.DeveloperMode;
        if (previous == enabled) return true;
        return TrySaveEdit("settings.developer-mode", correlation,
            () => Config.DeveloperMode = enabled,
            () => Config.DeveloperMode = previous);
    }

    internal bool TrySaveShowEmbeddedRdpFps(bool enabled, string correlation)
    {
        var previous = Config.ShowEmbeddedRdpFps;
        if (previous == enabled) return true;
        return TrySaveEdit("settings.embedded-fps", correlation,
            () => Config.ShowEmbeddedRdpFps = enabled,
            () => Config.ShowEmbeddedRdpFps = previous);
    }

    internal bool TrySaveAutoReturnToControllerSession(bool enabled, string correlation)
    {
        var previous = RdpSettings.AutoReturnToControllerSession;
        if (previous == enabled) return true;
        return TrySaveEdit("settings.auto-return", correlation,
            () => RdpSettings.AutoReturnToControllerSession = enabled,
            () => RdpSettings.AutoReturnToControllerSession = previous);
    }

    internal bool TrySaveLowChromaAvc444(bool enabled, string correlation)
    {
        var previous = RdpSettings.LowChromaAvc444;
        if (previous == enabled) return true;
        return TrySaveEdit("settings.avc444-low-chroma", correlation,
            () => RdpSettings.LowChromaAvc444 = enabled,
            () => RdpSettings.LowChromaAvc444 = previous);
    }

    internal bool TrySaveChannelPasswordNeverExpires(bool enabled, string correlation)
    {
        var previous = RdpSettings.ChannelPasswordNeverExpires;
        if (previous == enabled) return true;
        return TrySaveEdit("settings.account-policy", correlation,
            () => RdpSettings.ChannelPasswordNeverExpires = enabled,
            () => RdpSettings.ChannelPasswordNeverExpires = previous);
    }

    internal async Task<ChannelPasswordPolicyApplyResult> ApplyChannelPasswordPolicyToggleAsync(
        bool neverExpires, string correlation, Func<bool>? stillCurrent = null)
    {
        var previous = CaptureSettingsUiSnapshot().ChannelPasswordNeverExpires;
        if (stillCurrent is not null && !stillCurrent())
            return new(false, false, false, true, previous, "", 0, "设置版本已变化。");
        IReadOnlyList<string> accounts;
        try
        {
            accounts = GetChannelPolicyAccounts();
        }
        catch (Exception ex)
        {
            FailureLog.Write("settings.account-policy-apply", ex, correlation);
            var detail = ex.Message.Length == 0 ? ex.GetType().Name : ex.Message;
            AppendLog($"[账户策略] 读取通道账户失败：{detail} 诊断编号 {correlation}。");
            return new(false, false, false, true, previous, "", 0, "执行异常：" + detail);
        }

        (bool AllOk, string Summary, int Changed) applied;
        try
        {
            applied = await ApplyChannelPasswordPolicyAsync(accounts, neverExpires, correlation).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FailureLog.Write("settings.account-policy-apply", ex, correlation);
            var detail = ex.Message.Length == 0 ? ex.GetType().Name : ex.Message;
            applied = (false, "执行异常：" + detail, 0);
        }

        AppendLog($"[账户策略] {(neverExpires ? "开启" : "关闭")}：{applied.Summary}");
        if (!applied.AllOk)
        {
            FailureLog.Write("settings.account-policy-incomplete", correlation: correlation, observations: applied.Changed);
            var currentPolicy = CaptureSettingsUiSnapshot().ChannelPasswordNeverExpires;
            var partialRollback = accounts.Count > 0
                && await TryRollbackChannelPasswordPolicyAsync(accounts, currentPolicy, correlation).ConfigureAwait(false);
            var aligned = accounts.Count == 0 || partialRollback;
            var verifiedPolicy = CaptureSettingsUiSnapshot().ChannelPasswordNeverExpires;
            aligned &= verifiedPolicy == currentPolicy;
            currentPolicy = verifiedPolicy;
            AppendLog($"[账户策略] 执行未全部成功。已确认变更 {applied.Changed} 个 Windows 账户，配置保持原值。"
                + $"{(aligned ? "Windows 账户已恢复原状态" : "Windows 账户未能全部恢复原状态")}。"
                + $"诊断编号 {correlation}。");
            return new(false, false, partialRollback, aligned, currentPolicy, applied.Summary, applied.Changed,
                applied.Summary.Length > 0 ? applied.Summary : "账户策略执行未全部成功。");
        }

        var saved = false;
        var actual = previous;
        string saveError;
        try
        {
            await RunOnUiThreadAsync(() =>
            {
                if (stillCurrent is null || stillCurrent())
                    saved = TrySaveChannelPasswordNeverExpires(neverExpires, correlation);
                actual = RdpSettings.ChannelPasswordNeverExpires;
            }, correlation, "settings.account-policy-config-save").ConfigureAwait(false);
            saveError = "";
            if (!saved)
            {
                FailureLog.Write("settings.account-policy-config-not-saved", correlation: correlation,
                    observations: applied.Changed);
                saveError = "账户策略配置未能保存。";
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("settings.account-policy-config-not-saved", ex, correlation,
                observations: applied.Changed);
            saveError = ex.Message.Length == 0 ? ex.GetType().Name : ex.Message;
        }

        if (saved)
        {
            AppendLog($"[账户策略] 已确认 Windows 账户变更 {applied.Changed} 个，配置已保存。诊断编号 {correlation}。");
            return new(true, true, false, true, actual, applied.Summary, applied.Changed, "");
        }

        var needsRollback = actual != neverExpires && accounts.Count > 0;
        var rollbackOk = !needsRollback
            || await TryRollbackChannelPasswordPolicyAsync(accounts, actual, correlation).ConfigureAwait(false);
        var rolledBack = needsRollback && rollbackOk;
        var systemAligned = !needsRollback || rollbackOk;
        var verifiedActual = CaptureSettingsUiSnapshot().ChannelPasswordNeverExpires;
        systemAligned &= verifiedActual == actual;
        actual = verifiedActual;
        AppendLog($"[账户策略] Windows 已确认变更 {applied.Changed} 个账户，Yomori 配置未能保存。"
            + (needsRollback
                ? rollbackOk
                    ? "已按原配置恢复 Windows 账户。"
                    : "Windows 账户未能全部恢复原状态。"
                : "当前配置与 Windows 账户状态一致，但配置未写入磁盘。")
            + $"请重试开关保存。诊断编号 {correlation}。");
        return new(true, false, rolledBack, systemAligned, actual, applied.Summary, applied.Changed,
            saveError.Length > 0 ? saveError : "账户策略配置未能保存。");
    }

    private async Task<bool> TryRollbackChannelPasswordPolicyAsync(
        IReadOnlyList<string> accounts, bool neverExpires, string correlation)
    {
        try
        {
            var restored = await ApplyChannelPasswordPolicyAsync(accounts, neverExpires, correlation).ConfigureAwait(false);
            if (!restored.AllOk)
            {
                FailureLog.Write("settings.account-policy-rollback-incomplete", correlation: correlation,
                    observations: restored.Changed);
                AppendLog($"[账户策略] 恢复原状态未全部成功：{restored.Summary} 诊断编号 {correlation}。");
                return false;
            }

            AppendLog($"[账户策略] 已按配置恢复 Windows 账户：{restored.Summary} 诊断编号 {correlation}。");
            return true;
        }
        catch (Exception ex)
        {
            FailureLog.Write("settings.account-policy-rollback", ex, correlation);
            var detail = ex.Message.Length == 0 ? ex.GetType().Name : ex.Message;
            AppendLog($"[账户策略] 恢复 Windows 账户异常：{detail} 诊断编号 {correlation}。");
            return false;
        }
    }

    internal bool TrySaveUpdateChannel(string channel, string correlation)
    {
        var previous = Config.UpdateChannel;
        if (previous == channel) return true;
        return TrySaveEdit("settings.update-channel", correlation,
            () => Config.UpdateChannel = channel,
            () => Config.UpdateChannel = previous);
    }

    internal bool TrySaveUpdateCheckMode(string mode, string correlation)
    {
        var previous = Config.UpdateCheckMode;
        if (previous == mode) return true;
        return TrySaveEdit("settings.update-check-mode", correlation,
            () => Config.UpdateCheckMode = mode,
            () => Config.UpdateCheckMode = previous);
    }

    internal bool TrySaveUpdateProxyMode(string mode, string correlation)
    {
        var previous = Config.UpdateProxyMode;
        if (previous == mode) return true;
        return TrySaveEdit("settings.update-proxy-mode", correlation,
            () => Config.UpdateProxyMode = mode,
            () => Config.UpdateProxyMode = previous);
    }

    internal bool TrySaveUpdateProxyUrl(string url, string correlation)
    {
        var previous = Config.UpdateProxyUrl;
        if (previous == url) return true;
        return TrySaveEdit("settings.update-proxy-url", correlation,
            () => Config.UpdateProxyUrl = url,
            () => Config.UpdateProxyUrl = previous);
    }

    internal bool TrySaveRdpAccelerationPrefix(string prefix, string correlation)
    {
        var previous = Config.RdpAccelerationPrefix;
        if (previous == prefix) return true;
        return TrySaveEdit("settings.rdp-acceleration-prefix", correlation,
            () => Config.RdpAccelerationPrefix = prefix,
            () => Config.RdpAccelerationPrefix = previous);
    }

    internal bool TrySaveClientMode(string mode, string correlation)
    {
        var previousMode = RdpSettings.ClientMode;
        var previousRender = RdpSettings.RenderBackend;
        var render = ClientModes.ResolveRenderBackend(mode, previousRender);
        if (previousMode == mode && previousRender == render) return true;
        return TrySaveEdit("settings.client-mode", correlation,
            () =>
            {
                RdpSettings.ClientMode = mode;
                RdpSettings.RenderBackend = render;
            },
            () =>
            {
                RdpSettings.ClientMode = previousMode;
                RdpSettings.RenderBackend = previousRender;
            });
    }

    internal McpUiSnapshot CaptureMcpUiSnapshot()
    {
        EnsureSettingsNumericWatch();
        var server = App.McpServer;
        var port = Config.McpPort;
        return new(
            server?.IsEnabled ?? Config.McpEnabled,
            server?.IsEnvOverridden == true,
            port,
            Config.McpWindowVideoEnabled,
            Config.McpWindowVideoFps,
            RdpSettings.UuSessionFixEnabled,
            server?.Endpoint ?? $"http://127.0.0.1:{Math.Clamp(port, 1024, 65535)}/mcp/");
    }

    internal McpApplyResult TryApplyMcpEnabled(bool enabled, string correlation)
    {
        var previous = Config.McpEnabled;
        if (previous == enabled)
        {
            if (TryApplyMcpRuntime(Config.McpEnabled, Config.McpPort, out var applyError))
                return new(false, true, true, false, CaptureMcpUiSnapshot(), "");
            return new(false, true, false, false, CaptureMcpUiSnapshot(), applyError);
        }

        if (!TrySaveEdit("settings.mcp-enabled", correlation,
                () => Config.McpEnabled = enabled,
                () => Config.McpEnabled = previous))
        {
            return new(true, false, false, false, CaptureMcpUiSnapshot(), "MCP 开关未能保存。");
        }

        if (TryApplyMcpRuntime(Config.McpEnabled, Config.McpPort, out var error))
            return new(true, true, true, false, CaptureMcpUiSnapshot(), "");

        var rolledBack = TrySaveEdit("settings.mcp-enabled-rollback", correlation,
            () => Config.McpEnabled = previous,
            () => Config.McpEnabled = enabled);
        var restored = rolledBack && TryApplyMcpRuntime(Config.McpEnabled, Config.McpPort, out _);
        return new(true, true, false, restored, CaptureMcpUiSnapshot(), error);
    }

    internal McpApplyResult TryApplyMcpPort(int port, string correlation)
    {
        var previous = Config.McpPort;
        if (previous == port)
        {
            if (TryApplyMcpRuntime(Config.McpEnabled, Config.McpPort, out var applyError))
                return new(false, true, true, false, CaptureMcpUiSnapshot(), "");
            return new(false, true, false, false, CaptureMcpUiSnapshot(), applyError);
        }

        if (!TrySaveEdit("settings.mcp-port", correlation,
                () => Config.McpPort = port,
                () => Config.McpPort = previous))
        {
            return new(true, false, false, false, CaptureMcpUiSnapshot(), "MCP 端口未能保存。");
        }

        if (TryApplyMcpRuntime(Config.McpEnabled, Config.McpPort, out var error))
            return new(true, true, true, false, CaptureMcpUiSnapshot(), "");

        var rolledBack = TrySaveEdit("settings.mcp-port-rollback", correlation,
            () => Config.McpPort = previous,
            () => Config.McpPort = port);
        var restored = rolledBack && TryApplyMcpRuntime(Config.McpEnabled, Config.McpPort, out _);
        return new(true, true, false, restored, CaptureMcpUiSnapshot(), error);
    }

    internal McpApplyResult TryApplyMcpWindowVideo(bool enabled, string correlation)
    {
        var previous = Config.McpWindowVideoEnabled;
        if (previous == enabled)
            return new(false, true, true, false, CaptureMcpUiSnapshot(), "");

        if (!TrySaveEdit("settings.window-video", correlation,
                () => Config.McpWindowVideoEnabled = enabled,
                () => Config.McpWindowVideoEnabled = previous))
        {
            return new(true, false, false, false, CaptureMcpUiSnapshot(), "连续视频流开关未能保存。");
        }

        App.McpServer?.ApplyWindowVideo(Config.McpWindowVideoEnabled, Config.McpWindowVideoFps);
        return new(true, true, true, false, CaptureMcpUiSnapshot(), "");
    }

    internal McpApplyResult TryApplyMcpWindowVideoFps(int fps, string correlation)
    {
        var previous = Config.McpWindowVideoFps;
        if (previous == fps)
            return new(false, true, true, false, CaptureMcpUiSnapshot(), "");

        if (!TrySaveEdit("settings.window-video-fps", correlation,
                () => Config.McpWindowVideoFps = fps,
                () => Config.McpWindowVideoFps = previous))
        {
            return new(true, false, false, false, CaptureMcpUiSnapshot(), "连续视频流帧率未能保存。");
        }

        App.McpServer?.ApplyWindowVideo(Config.McpWindowVideoEnabled, Config.McpWindowVideoFps);
        return new(true, true, true, false, CaptureMcpUiSnapshot(), "");
    }

    internal bool TrySaveUuSessionFix(bool enabled, string correlation, out bool actual)
    {
        var previous = RdpSettings.UuSessionFixEnabled;
        actual = previous;
        if (previous == enabled) return true;

        if (!TrySaveEdit("settings.uu-session-fix", correlation,
                () => RdpSettings.UuSessionFixEnabled = enabled,
                () => RdpSettings.UuSessionFixEnabled = previous))
        {
            actual = RdpSettings.UuSessionFixEnabled;
            return false;
        }

        if (!enabled) CancelUuFixSchedule();
        actual = RdpSettings.UuSessionFixEnabled;
        OnPropertyChanged(nameof(UuSessionFixEnabled));
        return true;
    }

    internal bool TryRestoreUuSessionFix(bool expected, bool target, string correlation)
    {
        if (RdpSettings.UuSessionFixEnabled != expected) return false;
        if (!TrySaveEdit("settings.uu-session-fix-rollback", correlation,
                () => RdpSettings.UuSessionFixEnabled = target,
                () => RdpSettings.UuSessionFixEnabled = expected))
            return false;

        if (!target) CancelUuFixSchedule();
        OnPropertyChanged(nameof(UuSessionFixEnabled));
        return true;
    }

    internal Task<bool> RestoreUuSessionFixAsync(bool expected, bool target, string correlation)
    {
        var restored = false;
        RunOnUiThreadSync(() => restored = TryRestoreUuSessionFix(expected, target, correlation),
            correlation, "settings.uu-session-fix-rollback");
        return Task.FromResult(restored);
    }

    internal Task<UuFixResult> ApplyUuSessionFixHookAsync(string correlation) =>
        UuSessionFixService.InjectOnlyAsync(CancellationToken.None, correlation);

    private bool TryApplyMcpRuntime(bool enabled, int port, out string error)
    {
        var server = App.McpServer;
        if (server is null)
        {
            error = "";
            return true;
        }

        return server.TryApplyConfig(enabled, port, out error);
    }

    internal void RefreshMcpDisplayPreferences(bool clientModeChanged)
    {
        if (clientModeChanged && !ClientModes.UsesMstscax(RdpSettings.ClientMode))
            CloseIdleMstscaxChannels();
        RequestSurfaceRefresh();
        Post(() => McpDisplayPreferencesChanged?.Invoke());
    }

    internal void RefreshMcpAppearance() => Post(() =>
    {
        App.MainWindow?.ApplyThemePreference(Config.Theme);
        App.MainWindow?.ApplyBackdrop();
        McpDisplayPreferencesChanged?.Invoke();
    });

    internal bool SaveMcpConfiguration(Action apply, Action rollback, bool channelsChanged = false, bool tasksChanged = false)
    {
        if (!CanEditMcpConfiguration) return false;
        var orders = Tasks.Select(t => (t, t.Order)).ToArray();
        var saved = TrySaveEdit("mcp.config-edit", Guid.NewGuid().ToString("N"), apply, () =>
        {
            rollback();
            foreach (var (task, order) in orders) task.Order = order;
            Config.Tasks = new(Tasks);
        }, syncStartup: false);
        if (!saved) return false;
        if (channelsChanged) ReloadChannels(refreshReadiness: false);
        if (tasksChanged)
        {
            TaskListRevision++;
            RefreshChannelScopes();
        }
        return true;
    }

    internal (bool Started, string Message, string[] Channels) StartFromMcp(string? channelId, IReadOnlyList<TaskConfig>? selectedTasks)
    {
        if (ScriptTransferGate.BlocksStart) return (false, "脚本正在下载或更新，请稍后再启动。", []);

        SaveConfig();

        IEnumerable<TaskConfig> source;
        if (selectedTasks is { Count: > 0 })
        {
            var picked = new List<TaskConfig>(selectedTasks.Count + 4);
            var scopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in selectedTasks)
            {
                var clone = t.Clone();
                clone.Enabled = true;
                picked.Add(clone);
                scopes.Add(TaskScopePlanner.NormalizeId(t.ChannelId));
            }
            foreach (var finish in Tasks.Where(t => t.IsFinishTask &&
                TaskCompatibilityGuard.IsEffectivelyEnabled(t) &&
                scopes.Contains(TaskScopePlanner.NormalizeId(t.ChannelId))))
                picked.Add(finish.Clone());
            source = picked;
        }
        else if (!string.IsNullOrWhiteSpace(channelId))
        {
            var scope = TaskScopePlanner.NormalizeId(channelId);
            source = Tasks.Where(t => string.Equals(TaskScopePlanner.NormalizeId(t.ChannelId), scope, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            source = Tasks;
        }

        var plan = RdpChannelPlanner.Plan(
            source, Config.Rdp.Channels, RdpSettings.Enabled, localEnabled: Config.LocalExecutionEnabled);

        if (plan.IsEmpty)
        {
            return (false, string.IsNullOrWhiteSpace(channelId)
                ? "当前没有可执行的启用任务。"
                : $"通道「{channelId}」没有可执行的任务。", []);
        }

        var blocked = TaskCompatibilityGuard.FirstEnabledIssue(
            plan.LocalTasks.Concat(plan.ToLaunch.SelectMany(entry => entry.Tasks)));
        if (blocked is not null)
        {
            LogCompatibilityRejection("mcp-start", blocked);
            return (false, blocked.Reason, []);
        }

        var launched = plan.ToLaunch.Select(p => p.Channel.Id).ToList();
        if (plan.LocalTasks.Count > 0) launched.Add("local");

        if (string.IsNullOrWhiteSpace(channelId) && selectedTasks is not { Count: > 0 })
        {
            if (IsRunning) return (false, "任务队列已在运行中。", launched.ToArray());
            _ = StartWithChannelAgentsAsync(plan);
            return (true, "已启动日常任务队列。", launched.ToArray());
        }

        if (!IsRunning)
        {
            _ = StartWithChannelAgentsAsync(plan);
            return (true, "已启动指定任务。", launched.ToArray());
        }

        if (plan.ToLaunch.Count == 1 && plan.LocalTasks.Count == 0)
        {
            var target = plan.ToLaunch[0];
            if (ActiveRunForScope(target.Channel.Id) is not null)
                return (false, $"通道「{target.Channel.DisplayName}」已在运行中。", [target.Channel.Id]);
            if (_runAbortRequested)
                return (false, "当前队列正在停止，请稍后再试。", []);
            _ = StartAdditionalScopeFromMcpAsync(target);
            return (true, $"已为通道「{target.Channel.DisplayName}」追加启动任务。", [target.Channel.Id]);
        }

        return (false, "任务队列已在运行中，请先停止或按单个空闲通道启动。", []);
    }

    private async Task StartAdditionalScopeFromMcpAsync(ChannelPlan target)
    {
        var id = target.Channel.Id;
        var previous = _sessions.FindIndex(s => string.Equals(s.ChannelId, id, StringComparison.OrdinalIgnoreCase));
        var next = CreateRunSession(target.Channel, target.Tasks.Count);
        if (previous >= 0)
        {
            var replaceActive = ReferenceEquals(_activeSession, _sessions[previous]);
            _sessions[previous] = next;
            if (replaceActive) ActiveSession = next;
        }
        else _sessions.Add(next);
        RaiseSessionsChanged();

        var run = ActiveRunForScope(id);
        if (run is null || !_runObserver.Register(_runBatch, run, "mcp"))
        {
            FailureLog.Write("run.mcp-scope-registration-rejected", correlation: _runBatch.Id);
            return;
        }
        RunCompletionStep("run.set-running", _runBatch.Id, () => IsRunning = true);
        RunCompletionStep("run.publish-start", _runBatch.Id, RaisePanelChanged);
        var batchId = _runBatch.Id;
        try
        {
            run.SetStatusText("正在检查通道代理…");
            MirrorSessionIfActive(run);
            if (!await EnsureChannelAgentsAsync([target.Channel]) || run.StopBeforeCommand)
            {
                await FinishStartupOnUiAsync(run, run.StopBeforeCommand ? "已停止" : "通道代理未就绪", batchId);
                return;
            }
            await RunChannelsAsync([target], prevalidated: true);
        }
        catch (Exception error)
        {
            FailureLog.Write("run.mcp-scope-start", error, batchId);
            await FinishStartupOnUiAsync(run, "通道启动失败", batchId);
        }
    }
}
