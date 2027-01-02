using System.Collections.ObjectModel;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel : IHomePageSource, ILogsPage, IStatsPage, ILegacyCalendarPage,
    ILegacyChannelsPage, ILegacyTaskPage, ILegacyWizardPage, INotificationDetails, ILegacySettingsPage
{
    private ReadOnlyObservableCollection<LogLineView>? _logRows;
    private ReadOnlyObservableCollection<RdpChannel>? _channelRows;
    private ReadOnlyObservableCollection<ChannelScope>? _scopeRows;
    ReadOnlyObservableCollection<LogLineView> ILogsPage.FilteredLogLines => _logRows ??= new(FilteredLogLines);
    ReadOnlyObservableCollection<RdpChannel> IChannelSelection.Channels => _channelRows ??= new(Channels);

    (long Done, long Total) IHomePageSource.CaptureProgress()
    {
        long done = 0, total = 0;
        foreach (var session in Sessions)
        {
            done += session.Progress;
            total += session.Total;
        }
        return (done, total);
    }

    internal async Task<McpCalendarAdmission> StartMcpCalendarAsync(DateOnly day, string slot, long revision, string? channel,
        CalendarExecutionScope scope, IReadOnlyList<int>? steps, CancellationToken cancellationToken)
    {
        string[] accepted = [], unconfirmed = [];
        var message = await _calendar.StartCalendarSlotAsync(day, slot, revision, channel, policy: ChannelLaunchPolicy.CalendarConnect,
            executionScope: scope, cancellationToken: cancellationToken, stepOrdinals: steps,
            stillCurrent: () => App.MainWindow?.CalendarRequestClean == true,
            reportAdmission: (started, unknown) => (accepted, unconfirmed) = (started, unknown));
        return new(message, accepted, unconfirmed);
    }
    internal string PreviewMcpCalendar(CalendarDocument doc, CalendarSlot slot, DateOnly day, string? channel) =>
        _calendar.PreviewCalendarSlotStart(doc, slot, day, ChannelLaunchPolicy.CalendarConnect, channel).Message;

    CalendarDocument ILegacyCalendarPage.ReadCalendar() => CalendarPlans.Read();
    CalendarEditor ILegacyCalendarPage.CreateCalendarEditor() => new(CalendarPlans);
    TaskLibrarySession ILegacyCalendarPage.CreateTaskLibrary() => new(CalendarPlans);
    Task<string> ILegacyCalendarPage.StartCalendarSlotAsync(DateOnly day, string slotId, long expectedRevision, string? channelId) =>
        _calendar.StartCalendarSlotAsync(day, slotId, expectedRevision, channelId);

    bool ILegacyChannelsPage.ChannelPasswordNeverExpires => RdpSettings.ChannelPasswordNeverExpires;
    void ILegacyChannelsPage.PrepareEmbeddedProbe(string host, string user, string password)
    {
        RdpSettings.TargetHost = host;
        RdpSettings.TargetUser = user;
        RdpSettings.ClientMode = ClientModes.Embedded;
        RdpCredentialStore.Write(host, user, password);
    }

    void INotificationDetails.MarkRead(AppNotification item) => Notifications.MarkRead(item);
    bool ILegacyUpdateSettings.ContainsNotification(AppNotification item) => Notifications.Items.Contains(item);

    string IHomePageSource.WindowWallpaperPath => WindowWallpaperPath;
    bool IHomePageSource.HasHomeChannels => HasHomeChannels;
    IDisposable IHomePageSource.WatchHomeChannels(Action changed) => WatchHomeChannels(changed);
    IReadOnlyList<HomeChannelView> IHomePageSource.CaptureHomeChannels() => CaptureHomeChannels();
    HomeCalendarView IHomePageSource.CaptureHomeCalendar() => CaptureHomeCalendar();

    void ILogsPage.AttachLogPage() => AttachLogPage();
    void ILogsPage.DetachLogPage() => DetachLogPage();
    string[] ILogsPage.ClearLogsWithUndo() => ClearLogsWithUndo();

    event Action? IStatsPage.StatsUpdated
    {
        add => StatsUpdated += value;
        remove => StatsUpdated -= value;
    }
    event Action? IStatsPage.StatsRefreshFailed
    {
        add => StatsRefreshFailed += value;
        remove => StatsRefreshFailed -= value;
    }
    IReadOnlyList<RuntimeStatsRun> IStatsPage.StatsRuns => StatsRuns;
    DateTime IStatsPage.StatsThrough => StatsThrough;
    bool IStatsPage.HasStatsTimeline => HasStatsTimeline;
    void IStatsPage.ReleaseUnusedTimeline() => ReleaseUnusedTimeline();
    IReadOnlyList<string> IStatsPage.CaptureStatsPageSourceLabels() => CaptureStatsPageSourceLabels();

    void ILegacyCalendarPage.RefreshCalendarClock() => RefreshCalendarClock();
    void ILegacyCalendarPage.BackupCalendarImport() => BackupCalendarImport();
    IReadOnlyList<CalendarPageChannel> ILegacyCalendarPage.CaptureCalendarPageChannels() => CaptureCalendarPageChannels();
    string ILegacyCalendarPage.CalendarTargetKey(string channelId) => _calendar.CalendarTargetKey(channelId);
    string? ILegacyCalendarPage.CalendarTaskBlockedReason(CalendarDocument doc, string taskId, string channelId, TaskConfig task) =>
        _calendar.CalendarTaskBlockedReason(doc, taskId, channelId, task);
    string ILegacyCalendarPage.PreviewCalendarSlot(CalendarDocument doc, CalendarSlot slot, string? channelId) =>
        _calendar.PreviewCalendarSlot(doc, slot, channelId);
    CalendarSlotPreview ILegacyCalendarPage.PreviewCalendarSlotDetail(CalendarDocument doc, CalendarSlot slot, string? channelId) =>
        _calendar.PreviewCalendarSlotDetail(doc, slot, channelId);
    CalendarSlotPreview ILegacyCalendarPage.PreviewCalendarSlotStart(CalendarDocument doc, CalendarSlot slot, DateOnly day, ChannelLaunchPolicy policy, string? channelId) =>
        _calendar.PreviewCalendarSlotStart(doc, slot, day, policy, channelId);

    bool ILegacyChannelsPage.SaveChannelEdits(RdpChannel channel, (int Width, int Height)? resolution) =>
        SaveChannelEdits(channel, resolution);
    void ILegacyChannelsPage.SaveChannelResolutionPreset(RdpChannel channel, string key) => SaveChannelResolutionPreset(channel, key);

    bool ILegacyWizardPage.TrySetTelemetryUpload(bool enabled, bool uploadOnStartup, string correlation) =>
        TrySetTelemetryUpload(enabled, uploadOnStartup, correlation);

    bool ILegacyTaskPage.RdpEnabled => RdpEnabled;
    bool ILegacyTaskPage.IsRemoteRdpChannel(string channelId) => IsRemoteRdpChannel(channelId);
    bool ILegacyTaskPage.ScriptPreferMirrorChyan => ScriptPreferMirrorChyan;
    bool ILegacyTaskPage.TrySetScriptPreferMirrorChyan(bool enabled, string correlation) =>
        TrySetScriptPreferMirrorChyan(enabled, correlation);
    UpdateNetworkSettings ILegacyTaskPage.CaptureUpdateNetworkSettings() => CaptureUpdateNetworkSettings();
    void ILegacyTaskPage.OpenManualScriptInstaller(string installerPath, string correlation) =>
        OpenManualScriptInstaller(installerPath, correlation);
    Task ILegacyTaskPage.ExportGuiImageProfileAsync(string output, string imagePath, string process, string title, int width, int height, bool annotated, IReadOnlyList<GuiProfileArtifactStore.Marker> marks, string correlation) =>
        ExportGuiImageProfileAsync(output, imagePath, process, title, width, height, annotated, marks, correlation);
    GuiProfileArtifactStore.ScreenshotSaveResult ILegacyTaskPage.SaveSubtaskScreenshotProfile(SubtaskWindowCapture.Snapshot snapshot, double x, double y, string diagnosticId, Func<string, bool> commit, Func<string, bool?> isReferenced) =>
        SaveSubtaskScreenshotProfile(snapshot, x, y, diagnosticId, commit, isReferenced);


    void ILegacyDisplaySettings.SetBackdropOpacity(int opacity) => SetBackdropOpacity(opacity);
    bool ILegacyDisplaySettings.TrySaveBackdrop(string backdrop, string correlation) => TrySaveBackdrop(backdrop, correlation);
    bool ILegacyDisplaySettings.TrySaveTheme(string theme, string correlation) => TrySaveTheme(theme, correlation);

    SettingsProxyAddressResult ILegacyUpdateSettings.ApplySettingsProxyAddress(string typed, string correlation) =>
        ApplySettingsProxyAddress(typed, correlation);
    SettingsProxyModeResult ILegacyUpdateSettings.ApplySettingsProxyMode(string requested, string correlation) =>
        ApplySettingsProxyMode(requested, correlation);
    UpdateNetworkSettings ILegacyUpdateSettings.CaptureUpdateNetworkSettings() => CaptureUpdateNetworkSettings();
    bool ILegacyUpdateSettings.TrySaveUpdateChannel(string channel, string correlation) => TrySaveUpdateChannel(channel, correlation);
    bool ILegacyUpdateSettings.TrySaveUpdateCheckMode(string mode, string correlation) => TrySaveUpdateCheckMode(mode, correlation);

    RdpBackendSnapshot ILegacyRemoteSettings.RdpBackendSettings => RdpBackendSettings;
    SetRdpBackendResult ILegacyRemoteSettings.SetRdpBackend(SetRdpBackendCommand command) => SetRdpBackend(command);
    void ILegacyRemoteSettings.SetConnectTimeoutSeconds(int seconds) => SetConnectTimeoutSeconds(seconds);
    bool ILegacyRemoteSettings.TrySaveClientMode(string mode, string correlation) => TrySaveClientMode(mode, correlation);
    bool ILegacyRemoteSettings.TrySaveRdpAccelerationPrefix(string prefix, string correlation) =>
        TrySaveRdpAccelerationPrefix(prefix, correlation);

    event Action? ILegacyMcpSettings.McpDisplayPreferencesChanged
    {
        add => McpDisplayPreferencesChanged += value;
        remove => McpDisplayPreferencesChanged -= value;
    }
    McpUiSnapshot ILegacyMcpSettings.CaptureMcpUiSnapshot() => CaptureMcpUiSnapshot();
    McpApplyResult ILegacyMcpSettings.TryApplyMcpEnabled(bool enabled, string correlation) => TryApplyMcpEnabled(enabled, correlation);
    McpApplyResult ILegacyMcpSettings.TryApplyMcpPort(int port, string correlation) => TryApplyMcpPort(port, correlation);
    McpApplyResult ILegacyMcpSettings.TryApplyMcpWindowVideo(bool enabled, string correlation) =>
        TryApplyMcpWindowVideo(enabled, correlation);
    McpApplyResult ILegacyMcpSettings.TryApplyMcpWindowVideoFps(int fps, string correlation) =>
        TryApplyMcpWindowVideoFps(fps, correlation);

    event Action? ILegacySettingsPage.SettingsNumericValuesChanged
    {
        add => SettingsNumericValuesChanged += value;
        remove => SettingsNumericValuesChanged -= value;
    }
    event Action? ILegacySettingsPage.SpecialSettingsChanged
    {
        add => SpecialSettingsChanged += value;
        remove => SpecialSettingsChanged -= value;
    }
    SettingsUiSnapshot ILegacySettingsPage.CaptureSettingsUiSnapshot() => CaptureSettingsUiSnapshot();
    AppConfig ILegacySettingsPage.CaptureOnboardingConfigSnapshot() => CaptureOnboardingConfigSnapshot();
    SpecialSettingSnapshot ILegacySettingsPage.CaptureSpecialSetting(SpecialSettingKey key) => CaptureSpecialSetting(key);
    Task<SpecialSettingResult> ILegacySettingsPage.ApplySpecialSettingAsync(SpecialSettingCommand command) =>
        ApplySpecialSettingAsync(command);
    StartupPreference ILegacySettingsPage.StartupSettings => StartupSettings;
    StartupPreferenceResult ILegacySettingsPage.SetStartupPreference(StartupPreferenceCommand command) => SetStartupPreference(command);
    void ILegacySettingsPage.SetShutdownDelaySeconds(int seconds) => SetShutdownDelaySeconds(seconds);
    string? ILegacySettingsPage.SetTaskLogModelEnabled(bool enabled) => SetTaskLogModelEnabled(enabled);
    string? ILegacySettingsPage.SetTaskLogModelErrorsEnabled(bool enabled) => SetTaskLogModelErrorsEnabled(enabled);
    void ILegacySettingsPage.RefreshOpenStatsPage(string? correlation) => RefreshOpenStatsPage(correlation);
    bool ILegacySettingsPage.TrySaveExternalLogKeepFiles(int value, string correlation) =>
        TrySaveExternalLogKeepFiles(value, correlation);

}
