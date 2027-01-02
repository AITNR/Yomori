using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Scheduling;

namespace Yomori.ViewModels;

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
    string PanelCurrentTask { get; }
    string PanelProgressText { get; }
    string WindowWallpaperPath { get; }
    bool HasHomeChannels { get; }
    (long Done, long Total) CaptureProgress();
    IDisposable WatchHomeChannels(Action changed);
    IReadOnlyList<HomeChannelView> CaptureHomeChannels();
    HomeCalendarView CaptureHomeCalendar();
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
    void AppendLog(string message);
    void OpenDirectory(string path);
}

internal interface ICalendarPage
{
    event EventHandler? SessionsChanged;
    bool CanEdit { get; }
    bool IsRunning { get; }
    bool CalendarReady { get; }
    bool IsCurrentEditor(object editor);
    Guid? SavedUndoTarget(CalendarEditor editor);
    Task ReloadCalendarAsync();
    Task SaveCalendarAsync(CalendarEditor editor);
    Task SetCalendarModeAsync(CalendarEditor editor, bool active);
    Task UndoSavedAsync(CalendarEditor editor, Guid operation);
    Task SaveTaskAsync(TaskLibrarySession library);
    Task ArchiveTaskAsync(TaskLibrarySession library, string id, bool archived);
    Task DeleteTaskAsync(TaskLibrarySession library, string id);
    Task ReplaceReferencesAsync(TaskLibrarySession library, string id, string replacement);
    Task ImportHistoricalQueueAsync(CalendarEditor editor, string path, QueueIdentityDecisions decisions);
    Task BackupCalendarAsync(CalendarEditor editor);
    Task RestoreCalendarAsync(CalendarEditor editor, string path);
    Task<CalendarSlotPreview> CheckCalendarSlotAsync(CalendarDocument doc, CalendarSlot slot, DateOnly day, string? channelId = null);
    void TrackTaskDraft(string owner, bool dirty);
    CalendarDocument ReadCalendar();
    CalendarEditor CreateCalendarEditor();
    TaskLibrarySession CreateTaskLibrary();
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

internal interface ILegacyCalendarPage
{
    event EventHandler? SessionsChanged;
    bool CanEdit { get; }
    bool IsRunning { get; }
    SettingsReadOnlySnapshot SettingsSnapshot { get; }
    CalendarDocument ReadCalendar();
    CalendarEditor CreateCalendarEditor();
    TaskLibrarySession CreateTaskLibrary();
    QueueUpgradeResult ImportHistoricalQueue(string path, long expectedRevision, QueueIdentityDecisions? choices = null);
    QueueIdentityView? InspectQueueIdentities(string? selectedFile);
    QueueUpgradeResult? PendingQueueMigration { get; }
    QueueUpgradeResult ResolveInstalledQueue(QueueIdentityDecisions choices);
    void RefreshCalendarClock();
    void BackupCalendarImport();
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
    bool HasSelectedChannel { get; }
    bool ChannelBusy { get; }
    bool ChannelDirty { get; }
    string ChannelStatus { get; }
    string ChannelCredentialText { get; }
    string ChannelGrantText { get; }
    string ChannelAgentActionText { get; }
    string ChannelAgentStatusText { get; }
    string ChannelReadinessText { get; }
    string ChannelSessionSummary { get; }
    ICommand DeployChannelAgentCommand { get; }
    ICommand RemoveAgentCommand { get; }
    IReadOnlyList<KeyValuePair<string, string>> ChannelResolutionItems { get; }
    string ChannelResolutionKey { get; }
    string ChannelBridgeDir { get; }
    void NewChannel();
    void DiscardChannel();
    Task<bool> SaveChannelAsync(RdpChannel channel);
    Task RemoveChannelAsync();
    Task ChangeChannelEnabledAsync(bool enabled);
    Task<bool> ChangeChannelLockAsync(RdpChannel channel, bool locked);
    Task UpdateCredentialAsync(string? password);
    Task GrantChannelAsync();
    Task<Yomori.Contracts.ChannelDetails?> InspectChannelsAsync();
    Task CreateChannelAccountAsync(string name, string password, bool admin, bool hide, bool save);
    Task ConnectChannelAsync();
    Task OpenChannelBridgeAsync();
    void AppendLog(string message);
    void Navigate(string target);
}

internal interface ILegacyChannelsPage : IChannelSelection
{
    bool SetControlLock(RdpChannel channel, bool locked);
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
    Yomori.Contracts.Snapshot? WizardSnapshot { get; }
    Task<bool> SaveWizardChoiceAsync(Yomori.Contracts.Snapshot basis, bool upload);
    Task<Yomori.Contracts.WizardProgress> ConfirmWizardSetupAsync(Yomori.Contracts.Snapshot basis,
        Yomori.Contracts.WizardSupplement? supplement, IProgress<Yomori.Contracts.WizardProgress> progress,
        CancellationToken cancellationToken);
    Task<bool> CompleteWizardAsync(Yomori.Contracts.Snapshot basis, Guid setup);
}

internal interface ILegacyWizardPage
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
    bool CanEdit { get; }
    bool IsRunning { get; }
    IReadOnlyList<KeyValuePair<string, string>> TimeoutActionItems { get; }
    IReadOnlyList<KeyValuePair<string, string>> WaitModeItems { get; }
    bool RdpEnabled { get; }
    bool IsRemoteRdpChannel(string channelId);
    bool ScriptPreferMirrorChyan { get; }
    Task SetScriptPreferMirrorChyanAsync(bool enabled, string correlation);
    Task<string?> InspectPackageAsync(string project, Func<IReadOnlyList<string>, Task<string?>> confirm, CancellationToken ct);
    Task<Yomori.Contracts.PackageView> ManagePackageAsync(string project, string? selected,
        Yomori.Contracts.PackageView? preview, IProgress<Yomori.Contracts.PackageView> progress, CancellationToken ct);
    Task<string[]> PackageEntriesAsync(Yomori.Contracts.PackageView package);
    UpdateNetworkSettings CaptureUpdateNetworkSettings();
    IReadOnlyList<ProcessSnapshotEntry> CandidateProcessesFor(string? taskName);
    Task ExportGuiImageProfileAsync(string output, string imagePath, string process, string title, int width, int height,
        bool annotated, IReadOnlyList<GuiProfileArtifactStore.Marker> marks, string correlation);
    GuiProfileArtifactStore.ScreenshotSaveResult SaveSubtaskScreenshotProfile(SubtaskWindowCapture.Snapshot snapshot,
        double x, double y, string diagnosticId, Func<string, bool> commit, Func<string, bool?> isReferenced);
    void AppendLog(string message);
    void Navigate(string target);
    void OpenDirectory(string path);
}

internal interface ILegacyTaskPage : INotifyPropertyChanged
{
    bool CanEdit { get; }
    bool IsRunning { get; }
    IReadOnlyList<KeyValuePair<string, string>> TimeoutActionItems { get; }
    IReadOnlyList<KeyValuePair<string, string>> WaitModeItems { get; }
    bool RdpEnabled { get; }
    bool IsRemoteRdpChannel(string channelId);
    bool ScriptPreferMirrorChyan { get; }
    bool TrySetScriptPreferMirrorChyan(bool enabled, string correlation);
    UpdateNetworkSettings CaptureUpdateNetworkSettings();
    void OpenManualScriptInstaller(string installerPath, string correlation);
    IReadOnlyList<ProcessSnapshotEntry> CandidateProcessesFor(string? taskName);
    Task ExportGuiImageProfileAsync(string output, string imagePath, string process, string title, int width, int height,
        bool annotated, IReadOnlyList<GuiProfileArtifactStore.Marker> marks, string correlation);
    GuiProfileArtifactStore.ScreenshotSaveResult SaveSubtaskScreenshotProfile(SubtaskWindowCapture.Snapshot snapshot,
        double x, double y, string diagnosticId, Func<string, bool> commit, Func<string, bool?> isReferenced);
    void AppendLog(string message);
    void Navigate(string target);
    void OpenDirectory(string path);
}
