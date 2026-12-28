using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;
internal interface IScriptEditObserver
{
    string? ScriptEditBlocker { get; }
    void ScriptEditSaved(Func<bool>? undo);
}

internal static class PageChange
{
    internal const string Channels = "Channels", SelectedScope = "SelectedScope", ActiveSession = "ActiveSession";
    internal const string ScopeTasks = "ScopeTasks", SelectedTask = "SelectedTask", RdpStatusText = "RdpStatusText";
}


// Only binding sources and owner-thread commands. The host retains collection and resource ownership.
internal interface IHomePageSource : INotifyPropertyChanged
{
    event EventHandler? ChannelMenuChanged;
    bool CanStart { get; }
    bool CanPause { get; }
    bool IsRunning { get; }
    string StatsAverageText { get; }
    string ScopeOwnerText { get; }
    string PanelCurrentTask { get; }
    string PanelProgressText { get; }
    string WindowWallpaperPath { get; }
    bool HasHomeChannels { get; }
    (long Done, long Total) CaptureProgress();
    IDisposable WatchHomeScopeTasks(Action changed);
    IDisposable WatchHomeChannels(Action changed);
    IReadOnlyList<HomeChannelView> CaptureHomeChannels();
    IReadOnlyList<HomeQuickTaskView> CaptureHomeQuickTasks();
    void ReleaseHomeQuickTasks();
    HomeCalendarView CaptureHomeCalendar();
    bool SetHomeQuickTaskEnabled(Guid token, bool expected, bool desired, string correlation);
    void Navigate(string target);
    void Start();
    void Pause();
    void Resume();
}

internal interface ILogsPage
{
    void AttachLogPage();
    void DetachLogPage();
    string[] ClearLogsWithUndo();
    void RestoreClearedLogs(IEnumerable<string> lines);
    ReadOnlyObservableCollection<LogLineView> FilteredLogLines { get; }
    string LogLevelFilter { get; set; }
    void OpenDirectory(string path);
}

internal interface IStatsPage
{
    event Action? StatsUpdated;
    event Action? StatsRefreshFailed;
    IReadOnlyList<RuntimeStatsRun> StatsRuns { get; }
    DateTime StatsThrough { get; }
    bool HasStatsTimeline { get; }
    void RefreshStats();
    void ReleaseUnusedTimeline();
    IReadOnlyList<string> CaptureStatsPageSourceLabels();
    TaskLogArchiveReplay.Source[] CaptureStatsTimelineArchiveSources();
    StatsTimelineLogSource CaptureStatsTimelineLogSource(string source, string taskName, string errorChannel, string? screenshotPath);
    void AppendLog(string message);
    void OpenDirectory(string path);
}

internal interface ICalendarPage
{
    event EventHandler? SessionsChanged;
    bool CanEdit { get; }
    bool IsRunning { get; }
    SettingsReadOnlySnapshot SettingsSnapshot { get; }
    CalendarDocument ReadCalendar();
    CalendarEditor CreateCalendarEditor();
    TaskLibrarySession CreateTaskLibrary();
    bool SaveCalendarImport(CalendarDocument document, long revision);
    void RefreshCalendarClock();
    void BackupCalendarImport();
    bool HasLegacyImportData();
    (CalendarDocument Document, string Summary) PreviewCalendarImport(CalendarDocument current, bool includeQueues);
    IReadOnlyList<CalendarPageChannel> CaptureCalendarPageChannels();
    string CalendarTargetKey(string channelId);
    string? CalendarTaskBlockedReason(CalendarDocument doc, string taskId, string channelId, TaskConfig task);
    string PreviewCalendarSlot(CalendarDocument doc, CalendarSlot slot, string? channelId = null);
    CalendarSlotPreview PreviewCalendarSlotDetail(CalendarDocument doc, CalendarSlot slot, string? channelId = null);
    CalendarSlotPreview PreviewCalendarSlotStart(CalendarDocument doc, CalendarSlot slot, DateOnly day,
        ChannelLaunchPolicy policy = ChannelLaunchPolicy.OnlineOnly, string? channelId = null);
    Task<string> StartCalendarSlotAsync(DateOnly day, string slotId, long expectedRevision, string? channelId = null);
    void Navigate(string target);
}

internal interface IChannelSelection : INotifyPropertyChanged
{
    ReadOnlyObservableCollection<RdpChannel> Channels { get; }
    RdpChannel? SelectedChannel { get; set; }
    void RefreshChannelReadiness();
}

internal interface IChannelsPage : IChannelSelection
{
    event Action? EmbedClientChanged;
    string ActiveEmbedChannelName { get; }
    RdpEmbeddedClient? ActiveEmbedClient { get; }
    ICommand AddChannelCommand { get; }
    ICommand RemoveChannelCommand { get; }
    ICommand OpenChannelBridgeFolderCommand { get; }
    string ChannelBridgeDir { get; }
    string ChannelCredentialText { get; }
    string ChannelGrantText { get; }
    IReadOnlyList<KeyValuePair<string, string>> ChannelResolutionItems { get; }
    string ChannelResolutionKey { get; }
    bool HasSelectedChannel { get; }
    bool IsEmbeddedMode { get; }
    bool UsesMstscaxMode { get; }
    bool RdpTargetIsLocal { get; }
    bool ChannelPasswordNeverExpires { get; }
    void PrepareEmbeddedProbe(string host, string user, string password);
    void ConnectSurface();
    void DisposeEmbedClient();
    void ClearChannelCredential();
    void SaveChannelCredential(string password);
    void PersistChannelEdits();
    bool SaveChannelEdits(RdpChannel channel, (int Width, int Height)? resolution);
    void SaveChannelResolutionPreset(RdpChannel channel, string key);
    void FlushAutoSave();
    void AppendLog(string message);
    void Navigate(string target);
}

internal interface IWizardPage
{
    void AppendLog(string message);
    bool TrySetTelemetryUpload(bool enabled, bool uploadOnStartup, string correlation);
}

internal interface INotificationDetails
{
    void MarkRead(AppNotification item);
    void AppendLog(string message);
    Task ExecuteNotificationActionAsync(AppNotification item);
    void OpenNotificationPage(AppNotification item, string url);
}

internal interface ITaskPage : INotifyPropertyChanged
{
    event Action? ConfigSaved;
    event EventHandler? StopFallbackRequested;
    event EventHandler<string>? StopNoticeRequested;
    bool CanAddTaskToScope { get; }
    bool CanDeleteSelected { get; }
    bool CanMoveSelected { get; }
    bool CanEdit { get; }
    bool CanStart { get; }
    bool IsRunning { get; }
    bool IsRunFocus { get; }
    bool PanelHasAbnormal { get; }
    string PanelAbnormalReason { get; }
    string CurrentTaskDisplay { get; }
    string ScopeOwnerText { get; }
    ReadOnlyObservableCollection<ChannelScope> ChannelScopes { get; }
    ChannelScope? SelectedScope { get; set; }
    bool IsUpdatingMoveSelection { get; }
    int TaskListRevision { get; }
    bool SetScopeEnabled(ChannelScope scope, bool enabled, string correlation);
    (ChannelRunAction Action, bool CanAct, bool ShowStop, bool CanStop) GetChannelRunControls(string id);
    IReadOnlyList<KeyValuePair<string, string>> PostTaskActionItems { get; }
    IReadOnlyList<KeyValuePair<string, string>> TimeoutActionItems { get; }
    IReadOnlyList<KeyValuePair<string, string>> WaitModeItems { get; }
    IReadOnlyList<KeyValuePair<string, string>> WaitTimingItems { get; }
    bool RdpEnabled { get; }
    bool IsRemoteRdpChannel(string channelId);
    bool ScriptPreferMirrorChyan { get; }
    bool TrySetScriptPreferMirrorChyan(bool enabled, string correlation);
    UpdateNetworkSettings CaptureUpdateNetworkSettings();
    IDisposable AttachEditor(IScriptEditObserver editor, Action<Func<bool>> recordUndo);
    void OpenManualScriptInstaller(string installerPath, string correlation);
    IReadOnlyList<ProcessSnapshotEntry> CandidateProcessesFor(string? taskName);
    Task ExportGuiImageProfileAsync(string output, string imagePath, string process, string title, int width, int height,
        bool annotated, IReadOnlyList<GuiProfileArtifactStore.Marker> marks, string correlation);
    GuiProfileArtifactStore.ScreenshotSaveResult SaveSubtaskScreenshotProfile(SubtaskWindowCapture.Snapshot snapshot,
        double x, double y, string diagnosticId, Func<string, bool> commit, Func<string, bool?> isReferenced);
    void AppendLog(string message);
    void Navigate(string target);
    void OpenDirectory(string path);
    bool SaveConfig();
    void FlushAutoSave();
}

// Never passed to normal task bindings. The persistence probe intentionally checks live identities.
internal interface ITaskPersistenceProbe
{
    void Navigate(string target);
    TaskConfig? SelectedTask { get; set; }
    ChannelScope? SelectedScope { get; }
    TaskConfig? AddTaskRelativeToSelection(string kind, LaunchProject? project = null, bool append = false);
    TaskConfig? FindProbeTask(string name);
    IReadOnlyList<TaskConfig> ReadPersistedTaskSnapshotForSelfTest();
}
