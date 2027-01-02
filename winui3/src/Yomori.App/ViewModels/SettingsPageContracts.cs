using System.Windows.Input;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

internal interface IDisplaySettings
{
    IReadOnlyList<KeyValuePair<string, string>> BackdropItems { get; }
    IReadOnlyList<KeyValuePair<string, string>> ThemeItems { get; }
    IReadOnlyList<KeyValuePair<string, string>> CloseActionItems { get; }
    void SetBackdropOpacity(int opacity);
    bool TrySaveBackdrop(string backdrop, string correlation);
    bool TrySaveTheme(string theme, string correlation);
    bool SaveCloseAction(string action);
}

internal interface IUpdateSettings
{
    IReadOnlyList<KeyValuePair<string, string>> UpdateChannelItems { get; }
    IReadOnlyList<KeyValuePair<string, string>> UpdateCheckModeItems { get; }
    IReadOnlyList<KeyValuePair<string, string>> UpdateProxyModeItems { get; }
    SettingsProxyAddressResult ApplySettingsProxyAddress(string typed, string correlation);
    SettingsProxyModeResult ApplySettingsProxyMode(string requested, string correlation);
    UpdateNetworkSettings CaptureUpdateNetworkSettings();
    bool TrySaveUpdateChannel(string channel, string correlation);
    bool TrySaveUpdateCheckMode(string mode, string correlation);
    AppNotification PublishUpdateNotification(GitHubRelease release, string channel);
    Task ExecuteNotificationActionAsync(AppNotification item);
    bool ContainsNotification(AppNotification item);
}

internal interface IRemoteSettings : IChannelSelection
{
    IReadOnlyList<KeyValuePair<string, string>> ClientModeItems { get; }
    string ChannelAgentActionText { get; }
    string ChannelAgentStatusText { get; }
    string ChannelReadinessText { get; }
    string ChannelSessionSummary { get; }
    ICommand DeployChannelAgentCommand { get; }
    ICommand RemoveAgentCommand { get; }
    RdpBackendSnapshot RdpBackendSettings { get; }
    SetRdpBackendResult SetRdpBackend(SetRdpBackendCommand command);
    void SetConnectTimeoutSeconds(int seconds);
    bool TrySaveClientMode(string mode, string correlation);
    bool TrySaveRdpAccelerationPrefix(string prefix, string correlation);
    void CloseIdleMstscaxChannels();
}

internal interface IMcpSettings
{
    event Action? McpDisplayPreferencesChanged;
    McpUiSnapshot CaptureMcpUiSnapshot();
    McpApplyResult TryApplyMcpEnabled(bool enabled, string correlation);
    McpApplyResult TryApplyMcpPort(int port, string correlation);
    McpApplyResult TryApplyMcpWindowVideo(bool enabled, string correlation);
    McpApplyResult TryApplyMcpWindowVideoFps(int fps, string correlation);
}

internal interface ISettingsPage : IDisplaySettings, IRemoteSettings, IMcpSettings, IUpdateSettings, ISkydivePage
{
    bool SaveSkydive(SkydiveConfig previous, SkydiveConfig next, string correlation);
    event Action? SettingsNumericValuesChanged;
    event Action? SpecialSettingsChanged;
    SettingsUiSnapshot CaptureSettingsUiSnapshot();
    AppConfig CaptureOnboardingConfigSnapshot();
    SpecialSettingSnapshot CaptureSpecialSetting(SpecialSettingKey key);
    Task<SpecialSettingResult> ApplySpecialSettingAsync(SpecialSettingCommand command);
    StartupPreference StartupSettings { get; }
    StartupPreferenceResult SetStartupPreference(StartupPreferenceCommand command);
    void SetShutdownDelaySeconds(int seconds);
    string? SetTaskLogModelEnabled(bool enabled);
    string? SetTaskLogModelErrorsEnabled(bool enabled);
    void RefreshOpenStatsPage(string? correlation = null);
    bool TrySaveExternalLogKeepFiles(int value, string correlation);
    void AppendLog(string message);
    void OpenDirectory(string path);
    Task ExportConfigAsync();
    Task ImportConfigAsync();
}
