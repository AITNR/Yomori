using System.Windows.Input;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

internal interface IDisplaySettings
{
    IReadOnlyList<KeyValuePair<string, string>> BackdropItems { get; }
    IReadOnlyList<KeyValuePair<string, string>> ThemeItems { get; }
    IReadOnlyList<KeyValuePair<string, string>> CloseActionItems { get; }
    Task<bool> SetBackdropOpacityAsync(int opacity);
    Task<bool> TrySaveBackdropAsync(string backdrop, string correlation);
    Task<bool> TrySaveThemeAsync(string theme, string correlation);
    Task<bool> SaveCloseActionAsync(string action);
}

internal interface IUpdateSettings
{
    IReadOnlyList<KeyValuePair<string, string>> UpdateChannelItems { get; }
    IReadOnlyList<KeyValuePair<string, string>> UpdateCheckModeItems { get; }
    IReadOnlyList<KeyValuePair<string, string>> UpdateProxyModeItems { get; }
    Task<SettingsProxyAddressResult> ApplySettingsProxyAddressAsync(string typed, Func<Task<bool>> confirm);
    Task<SettingsProxyModeResult> ApplySettingsProxyModeAsync(string requested, string correlation);
    UpdateNetworkSettings CaptureUpdateNetworkSettings();
    Task<bool> TrySaveUpdateChannelAsync(string channel, string correlation);
    Task<bool> TrySaveUpdateCheckModeAsync(string mode, string correlation);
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
    Task<SetRdpBackendResult> SetRdpBackendAsync(SetRdpBackendCommand command);
    Task<bool> SetConnectTimeoutSecondsAsync(int seconds);
    Task<bool> TrySaveClientModeAsync(string mode, string correlation);
    Task<bool> TrySaveRdpAccelerationPrefixAsync(string prefix, string correlation);
}

internal interface IMcpSettings
{
    event Action? McpDisplayPreferencesChanged;
    McpUiSnapshot CaptureMcpUiSnapshot();
    Task<McpApplyResult> TryApplyMcpEnabledAsync(bool enabled, string correlation);
    Task<McpApplyResult> TryApplyMcpPortAsync(int port, string correlation);
    Task<McpApplyResult> TryApplyMcpWindowVideoAsync(bool enabled, string correlation);
    Task<McpApplyResult> TryApplyMcpWindowVideoFpsAsync(int fps, string correlation);
}

internal interface ISettingsPage : IDisplaySettings, IRemoteSettings, IMcpSettings, IUpdateSettings, ISkydivePage
{
    event Action? SettingsNumericValuesChanged;
    event Action? SpecialSettingsChanged;
    SettingsUiSnapshot CaptureSettingsUiSnapshot();
    SpecialSettingSnapshot CaptureSpecialSetting(SpecialSettingKey key);
    Task<SpecialSettingResult> ApplySpecialSettingAsync(SpecialSettingCommand command);
    StartupPreference StartupSettings { get; }
    Task<StartupPreferenceResult> SetStartupPreferenceAsync(StartupPreferenceCommand command);
    Task<bool> SetShutdownDelaySecondsAsync(int seconds);
    Task<string?> SetTaskLogModelEnabledAsync(bool enabled);
    Task<string?> SetTaskLogModelErrorsEnabledAsync(bool enabled);
    Task<bool> TrySaveExternalLogKeepFilesAsync(int value, string correlation);
    void AppendLog(string message);
    Task OpenDirectoryAsync(string purpose);
    (bool Installed, bool Enabled, bool ErrorsEnabled, string DisplayName) LogModel { get; }
    bool SettingsOnline { get; }
    long SettingsGeneration { get; }
    void SetSettingsDraft(string owner, bool dirty);
    Task<bool?> CredentialStatusAsync(string target);
    Task<string?> CheckProxyRecoveryAsync(Func<string, Task<bool>> confirm);
    Task<string?> ResetProxyAsync(Func<Task<(bool Accepted, string? Value)>> input, Func<string, Task<bool>> confirm);
    Task<bool> ChangeCredentialAsync(string target, string? value, Func<Task<bool>> confirm);
    Task<string> ChangeGitHubTokenAsync(string? value, Func<Task<bool>> confirm);
    Task<bool> AuthorizeAsync(IReadOnlyCollection<string> grants, int port, string? token, CancellationToken consent);
    Task<bool> LimitAccessAsync(bool revokeWrite, int seconds);
    Yomori.Contracts.Snapshot? SettingsState { get; }
    OperationHistoryReader OpenOperationHistory();
    Task<bool> CheckUpdateAsync(Guid? download = null);
    Task<string?> MaintenanceAsync(string action, string? value = null);
    Task ExportConfigAsync();
    Task ImportConfigAsync();
}

// Explicit bindings retained for the uninstantiated legacy view model.
internal interface ILegacyDisplaySettings
{
    IReadOnlyList<KeyValuePair<string, string>> BackdropItems { get; }
    IReadOnlyList<KeyValuePair<string, string>> ThemeItems { get; }
    IReadOnlyList<KeyValuePair<string, string>> CloseActionItems { get; }
    void SetBackdropOpacity(int opacity);
    bool TrySaveBackdrop(string backdrop, string correlation);
    bool TrySaveTheme(string theme, string correlation);
    bool SaveCloseAction(string action);
}

internal interface ILegacyUpdateSettings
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

internal interface ILegacyRemoteSettings : IChannelSelection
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

internal interface ILegacyMcpSettings
{
    event Action? McpDisplayPreferencesChanged;
    McpUiSnapshot CaptureMcpUiSnapshot();
    McpApplyResult TryApplyMcpEnabled(bool enabled, string correlation);
    McpApplyResult TryApplyMcpPort(int port, string correlation);
    McpApplyResult TryApplyMcpWindowVideo(bool enabled, string correlation);
    McpApplyResult TryApplyMcpWindowVideoFps(int fps, string correlation);
}

internal interface ILegacySettingsPage : ILegacyDisplaySettings, ILegacyRemoteSettings, ILegacyMcpSettings, ILegacyUpdateSettings
{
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
