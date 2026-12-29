using System.Collections.ObjectModel;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel : IHomePageSource, ILogsPage, IStatsPage, ICalendarPage,
    IChannelsPage, ITaskPage, ITaskPersistenceProbe, IWizardPage, INotificationDetails, ISettingsPage,
    ICaptureView, ISurfaceCell, IRdpChannelPage, IMultiViewPage
{
    private ReadOnlyObservableCollection<LogLineView>? _logRows;
    private ReadOnlyObservableCollection<RdpChannel>? _channelRows;
    private ReadOnlyObservableCollection<ChannelScope>? _scopeRows;
    ReadOnlyObservableCollection<LogLineView> ILogsPage.FilteredLogLines => _logRows ??= new(FilteredLogLines);
    ReadOnlyObservableCollection<RdpChannel> IChannelSelection.Channels => _channelRows ??= new(Channels);
    ReadOnlyObservableCollection<ChannelScope> ITaskPage.ChannelScopes => _scopeRows ??= new(ChannelScopes);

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

    CalendarDocument ICalendarPage.ReadCalendar() => CalendarPlans.Read();
    CalendarEditor ICalendarPage.CreateCalendarEditor() => new(CalendarPlans);
    TaskLibrarySession ICalendarPage.CreateTaskLibrary() => new(CalendarPlans);
    bool ICalendarPage.SaveCalendarImport(CalendarDocument document, long revision) => CalendarPlans.SaveImport(document, revision);
    Task<string> ICalendarPage.StartCalendarSlotAsync(DateOnly day, string slotId, long expectedRevision, string? channelId) =>
        StartCalendarSlotAsync(day, slotId, expectedRevision, channelId);

    bool IChannelsPage.ChannelPasswordNeverExpires => RdpSettings.ChannelPasswordNeverExpires;
    void IChannelsPage.PrepareEmbeddedProbe(string host, string user, string password)
    {
        RdpSettings.TargetHost = host;
        RdpSettings.TargetUser = user;
        RdpSettings.ClientMode = ClientModes.Embedded;
        RdpCredentialStore.Write(host, user, password);
    }

    void INotificationDetails.MarkRead(AppNotification item) => Notifications.MarkRead(item);
    bool IUpdateSettings.ContainsNotification(AppNotification item) => Notifications.Items.Contains(item);
    TaskConfig? ITaskPersistenceProbe.FindProbeTask(string name) => Tasks.FirstOrDefault(task => task.Name == name);

    RdpChannelSession? IRdpChannelPage.FindRemoteSession(string id) => Sessions.FirstOrDefault(session =>
        session.IsRemote && string.Equals(session.ChannelId, id, StringComparison.OrdinalIgnoreCase));
    bool ISurfaceCell.SupportsRelativeMouse(string? channelId) =>
        TryGetAgentServer(channelId) is { IsOnline: true, SupportsRelativeMouse: true };

    string IHomePageSource.WindowWallpaperPath => WindowWallpaperPath;
    bool IHomePageSource.HasHomeChannels => HasHomeChannels;
    IDisposable IHomePageSource.WatchHomeScopeTasks(Action changed) => WatchHomeScopeTasks(changed);
    IDisposable IHomePageSource.WatchHomeChannels(Action changed) => WatchHomeChannels(changed);
    IReadOnlyList<HomeChannelView> IHomePageSource.CaptureHomeChannels() => CaptureHomeChannels();
    IReadOnlyList<HomeQuickTaskView> IHomePageSource.CaptureHomeQuickTasks() => CaptureHomeQuickTasks();
    void IHomePageSource.ReleaseHomeQuickTasks() => ReleaseHomeQuickTasks();
    HomeCalendarView IHomePageSource.CaptureHomeCalendar() => CaptureHomeCalendar();
    bool IHomePageSource.SetHomeQuickTaskEnabled(Guid token, bool expected, bool desired, string correlation) =>
        SetHomeQuickTaskEnabled(token, expected, desired, correlation);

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
    TaskLogArchiveReplay.Source[] IStatsPage.CaptureStatsTimelineArchiveSources() => CaptureStatsTimelineArchiveSources();
    StatsTimelineLogSource IStatsPage.CaptureStatsTimelineLogSource(string source, string taskName, string errorChannel, string? screenshotPath) =>
        CaptureStatsTimelineLogSource(source, taskName, errorChannel, screenshotPath);

    void ICalendarPage.RefreshCalendarClock() => RefreshCalendarClock();
    void ICalendarPage.BackupCalendarImport() => BackupCalendarImport();
    bool ICalendarPage.HasLegacyImportData() => HasLegacyImportData();
    (CalendarDocument Document, string Summary) ICalendarPage.PreviewCalendarImport(CalendarDocument current, bool includeQueues) =>
        PreviewCalendarImport(current, includeQueues);
    IReadOnlyList<CalendarPageChannel> ICalendarPage.CaptureCalendarPageChannels() => CaptureCalendarPageChannels();
    string ICalendarPage.CalendarTargetKey(string channelId) => CalendarTargetKey(channelId);
    string? ICalendarPage.CalendarTaskBlockedReason(CalendarDocument doc, string taskId, string channelId, TaskConfig task) =>
        CalendarTaskBlockedReason(doc, taskId, channelId, task);
    string ICalendarPage.PreviewCalendarSlot(CalendarDocument doc, CalendarSlot slot, string? channelId) =>
        PreviewCalendarSlot(doc, slot, channelId);
    CalendarSlotPreview ICalendarPage.PreviewCalendarSlotDetail(CalendarDocument doc, CalendarSlot slot, string? channelId) =>
        PreviewCalendarSlotDetail(doc, slot, channelId);
    CalendarSlotPreview ICalendarPage.PreviewCalendarSlotStart(CalendarDocument doc, CalendarSlot slot, DateOnly day, ChannelLaunchPolicy policy, string? channelId) =>
        PreviewCalendarSlotStart(doc, slot, day, policy, channelId);

    bool IChannelsPage.SaveChannelEdits(RdpChannel channel, (int Width, int Height)? resolution) =>
        SaveChannelEdits(channel, resolution);
    void IChannelsPage.SaveChannelResolutionPreset(RdpChannel channel, string key) => SaveChannelResolutionPreset(channel, key);

    bool IWizardPage.TrySetTelemetryUpload(bool enabled, bool uploadOnStartup, string correlation) =>
        TrySetTelemetryUpload(enabled, uploadOnStartup, correlation);

    bool ITaskPage.IsUpdatingMoveSelection => IsUpdatingMoveSelection;
    int ITaskPage.TaskListRevision => TaskListRevision;
    bool ITaskPage.SetScopeEnabled(ChannelScope scope, bool enabled, string correlation) =>
        SetScopeEnabled(scope, enabled, correlation);
    bool ITaskPage.RdpEnabled => RdpEnabled;
    bool ITaskPage.IsRemoteRdpChannel(string channelId) => IsRemoteRdpChannel(channelId);
    bool ITaskPage.ScriptPreferMirrorChyan => ScriptPreferMirrorChyan;
    bool ITaskPage.TrySetScriptPreferMirrorChyan(bool enabled, string correlation) =>
        TrySetScriptPreferMirrorChyan(enabled, correlation);
    UpdateNetworkSettings ITaskPage.CaptureUpdateNetworkSettings() => CaptureUpdateNetworkSettings();
    void ITaskPage.OpenManualScriptInstaller(string installerPath, string correlation) =>
        OpenManualScriptInstaller(installerPath, correlation);
    Task ITaskPage.ExportGuiImageProfileAsync(string output, string imagePath, string process, string title, int width, int height, bool annotated, IReadOnlyList<GuiProfileArtifactStore.Marker> marks, string correlation) =>
        ExportGuiImageProfileAsync(output, imagePath, process, title, width, height, annotated, marks, correlation);
    GuiProfileArtifactStore.ScreenshotSaveResult ITaskPage.SaveSubtaskScreenshotProfile(SubtaskWindowCapture.Snapshot snapshot, double x, double y, string diagnosticId, Func<string, bool> commit, Func<string, bool?> isReferenced) =>
        SaveSubtaskScreenshotProfile(snapshot, x, y, diagnosticId, commit, isReferenced);

    IReadOnlyList<TaskConfig> ITaskPersistenceProbe.ReadPersistedTaskSnapshotForSelfTest() =>
        ReadPersistedTaskSnapshotForSelfTest();

    void IDisplaySettings.SetBackdropOpacity(int opacity) => SetBackdropOpacity(opacity);
    bool IDisplaySettings.TrySaveBackdrop(string backdrop, string correlation) => TrySaveBackdrop(backdrop, correlation);
    bool IDisplaySettings.TrySaveTheme(string theme, string correlation) => TrySaveTheme(theme, correlation);

    SettingsProxyAddressResult IUpdateSettings.ApplySettingsProxyAddress(string typed, string correlation) =>
        ApplySettingsProxyAddress(typed, correlation);
    SettingsProxyModeResult IUpdateSettings.ApplySettingsProxyMode(string requested, string correlation) =>
        ApplySettingsProxyMode(requested, correlation);
    UpdateNetworkSettings IUpdateSettings.CaptureUpdateNetworkSettings() => CaptureUpdateNetworkSettings();
    bool IUpdateSettings.TrySaveUpdateChannel(string channel, string correlation) => TrySaveUpdateChannel(channel, correlation);
    bool IUpdateSettings.TrySaveUpdateCheckMode(string mode, string correlation) => TrySaveUpdateCheckMode(mode, correlation);

    RdpBackendSnapshot IRemoteSettings.RdpBackendSettings => RdpBackendSettings;
    SetRdpBackendResult IRemoteSettings.SetRdpBackend(SetRdpBackendCommand command) => SetRdpBackend(command);
    void IRemoteSettings.SetConnectTimeoutSeconds(int seconds) => SetConnectTimeoutSeconds(seconds);
    bool IRemoteSettings.TrySaveClientMode(string mode, string correlation) => TrySaveClientMode(mode, correlation);
    bool IRemoteSettings.TrySaveRdpAccelerationPrefix(string prefix, string correlation) =>
        TrySaveRdpAccelerationPrefix(prefix, correlation);

    event Action? IMcpSettings.McpDisplayPreferencesChanged
    {
        add => McpDisplayPreferencesChanged += value;
        remove => McpDisplayPreferencesChanged -= value;
    }
    McpUiSnapshot IMcpSettings.CaptureMcpUiSnapshot() => CaptureMcpUiSnapshot();
    McpApplyResult IMcpSettings.TryApplyMcpEnabled(bool enabled, string correlation) => TryApplyMcpEnabled(enabled, correlation);
    McpApplyResult IMcpSettings.TryApplyMcpPort(int port, string correlation) => TryApplyMcpPort(port, correlation);
    McpApplyResult IMcpSettings.TryApplyMcpWindowVideo(bool enabled, string correlation) =>
        TryApplyMcpWindowVideo(enabled, correlation);
    McpApplyResult IMcpSettings.TryApplyMcpWindowVideoFps(int fps, string correlation) =>
        TryApplyMcpWindowVideoFps(fps, correlation);

    event Action? ISettingsPage.SettingsNumericValuesChanged
    {
        add => SettingsNumericValuesChanged += value;
        remove => SettingsNumericValuesChanged -= value;
    }
    event Action? ISettingsPage.SpecialSettingsChanged
    {
        add => SpecialSettingsChanged += value;
        remove => SpecialSettingsChanged -= value;
    }
    SettingsUiSnapshot ISettingsPage.CaptureSettingsUiSnapshot() => CaptureSettingsUiSnapshot();
    AppConfig ISettingsPage.CaptureOnboardingConfigSnapshot() => CaptureOnboardingConfigSnapshot();
    SpecialSettingSnapshot ISettingsPage.CaptureSpecialSetting(SpecialSettingKey key) => CaptureSpecialSetting(key);
    Task<SpecialSettingResult> ISettingsPage.ApplySpecialSettingAsync(SpecialSettingCommand command) =>
        ApplySpecialSettingAsync(command);
    StartupPreference ISettingsPage.StartupSettings => StartupSettings;
    StartupPreferenceResult ISettingsPage.SetStartupPreference(StartupPreferenceCommand command) => SetStartupPreference(command);
    void ISettingsPage.SetShutdownDelaySeconds(int seconds) => SetShutdownDelaySeconds(seconds);
    string? ISettingsPage.SetTaskLogModelEnabled(bool enabled) => SetTaskLogModelEnabled(enabled);
    string? ISettingsPage.SetTaskLogModelErrorsEnabled(bool enabled) => SetTaskLogModelErrorsEnabled(enabled);
    void ISettingsPage.RefreshOpenStatsPage(string? correlation) => RefreshOpenStatsPage(correlation);
    bool ISettingsPage.TrySaveExternalLogKeepFiles(int value, string correlation) =>
        TrySaveExternalLogKeepFiles(value, correlation);

    bool IRenderView.RdpSurfaceSoftwareOnly => RdpSurfaceSoftwareOnly;
    bool IRenderView.EmbeddedRdpFpsEnabled => EmbeddedRdpFpsEnabled;

    event Action ICaptureView.EmbeddedRdpFpsChanged
    {
        add => EmbeddedRdpFpsChanged += value;
        remove => EmbeddedRdpFpsChanged -= value;
    }
    bool ICaptureView.SetMstscaxFullScreenInput(string channelId, bool enabled) => SetMstscaxFullScreenInput(channelId, enabled);
    ConnectedSurfaceTarget? ICaptureView.GetConnectedSurfaceTarget(string channelId) => GetConnectedSurfaceTarget(channelId);
    Task ICaptureView.OfferFreeRdpFallbackAsync(string channelId, MstscaxCaptureSession failedSession, SurfaceMountToken failedMount, ConnectedSurfaceTarget target, Func<bool> viewStillCurrent) =>
        OfferFreeRdpFallbackAsync(channelId, failedSession, failedMount, target, viewStillCurrent);

    bool ISurfaceCell.IsCurrentSurfaceFreeze(string channelId, SurfaceFreezeCache.Frame frame) =>
        IsCurrentSurfaceFreeze(channelId, frame);
    bool ISurfaceCell.TryReadSurfaceFreeze(string channelId, out SurfaceFreezeCache.Frame frame) =>
        TryReadSurfaceFreeze(channelId, out frame);

    string ISurfacePage.DescribeMstscaxConnection(string? channelId) => DescribeMstscaxConnection(channelId);
    SurfaceFreezeCache.Capture? ISurfacePage.BeginSurfaceFreezeCapture(string channelId) => BeginSurfaceFreezeCapture(channelId);
    bool ISurfacePage.TryPublishSurfaceFreeze(SurfaceFreezeCache.Capture capture, Microsoft.UI.Xaml.Media.ImageSource sharp, Microsoft.UI.Xaml.Media.ImageSource blurred) =>
        TryPublishSurfaceFreeze(capture, sharp, blurred);
    bool ISurfacePage.TryReadSurfaceFreeze(string channelId, out SurfaceFreezeCache.Frame frame) =>
        TryReadSurfaceFreeze(channelId, out frame);

    RdpChannelPageSnapshot? IRdpChannelPage.CaptureRdpChannelPage(RdpChannelSession? session, string channelId) =>
        CaptureRdpChannelPage(session, channelId);
    bool IRdpChannelPage.HasRdpPagePreview(RdpChannelSession? session, string channelId) => HasRdpPagePreview(session, channelId);
    void IRdpChannelPage.OpenRdpPageBridge(RdpChannelSession? session, string channelId) => OpenRdpPageBridge(session, channelId);
    int IRdpChannelPage.RdpChannelEventsWidth => RdpChannelEventsWidth;
    bool IRdpChannelPage.TrySaveRdpChannelEventsWidth(int width) => TrySaveRdpChannelEventsWidth(width);
    bool IRdpChannelPage.IsCurrentSurfaceFreeze(string channelId, SurfaceFreezeCache.Frame frame) =>
        IsCurrentSurfaceFreeze(channelId, frame);

    string IMultiViewPage.RdpSurfaceLayoutMode => RdpSurfaceLayoutMode;
    string IMultiViewPage.RdpSurfaceMainChannel => RdpSurfaceMainChannel;
    SurfacePageOrder IMultiViewPage.CaptureRdpSurfaceOrder(string layout) => CaptureRdpSurfaceOrder(layout);
    double? IMultiViewPage.ReadRdpSurfaceLayoutRatio(string layout, string axis) => ReadRdpSurfaceLayoutRatio(layout, axis);
    bool IMultiViewPage.TrySaveRdpSurfaceLayoutMode(string mode) => TrySaveRdpSurfaceLayoutMode(mode);
    bool IMultiViewPage.TrySaveRdpSurfaceLayoutRatio(string layout, string axis, double ratio, SurfaceRatioChange change) =>
        TrySaveRdpSurfaceLayoutRatio(layout, axis, ratio, change);
    bool IMultiViewPage.TrySaveRdpSurfaceMainChannel(string channelId) => TrySaveRdpSurfaceMainChannel(channelId);
    bool IMultiViewPage.TrySwapRdpSurfaceSlots(string layout, int pageSize, int pageIndex, IReadOnlyList<string> visible, int from, int to) =>
        TrySwapRdpSurfaceSlots(layout, pageSize, pageIndex, visible, from, to);
    bool IMultiViewPage.SetMstscaxFullScreenInput(string channelId, bool enabled) => SetMstscaxFullScreenInput(channelId, enabled);
    nint IMultiViewPage.GetMultiViewMstscWindow(string channelId, bool reportUnavailable) =>
        GetMultiViewMstscWindow(channelId, reportUnavailable);
    ConnectedSurfaceTarget? IMultiViewPage.GetConnectedSurfaceTarget(string channelId) => GetConnectedSurfaceTarget(channelId);
    Task IMultiViewPage.LogoffConnectedSurfacesAsync(IReadOnlyList<(string Id, ConnectedSurfaceTarget Target)> targets) =>
        LogoffConnectedSurfacesAsync(targets);
}
