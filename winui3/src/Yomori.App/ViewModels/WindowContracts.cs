using System.ComponentModel;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

internal readonly record struct WindowPlacementSnapshot(int? X, int? Y, int Width, int Height, bool Maximized);
internal sealed record WindowAppearance(string Theme, string Backdrop, int BackdropOpacity);
internal readonly record struct WindowSessionRow(string DisplayName, int Progress, int Total, string StatusText,
    bool IsActive, bool IsStale, string TaskDisplay, string Phase, bool CompletionReported);

internal interface IWindowRunPanel
{
    event Action? CalendarStartRequested;
    event EventHandler? SessionsChanged;
    event EventHandler<int>? ShutdownPromptRequested;
    bool CanPause { get; }
    bool CanStart { get; }
    bool CanStop { get; }
    bool IsRunning { get; }
    bool IsRunFocus { get; }
    string CurrentTaskDisplay { get; }
    string PanelAbnormalDetail { get; }
    string PanelAbnormalMoreText { get; }
    string PanelAbnormalReason { get; }
    string PanelCurrentTask { get; }
    string PanelElapsedText { get; }
    bool PanelHasAbnormal { get; }
    string PanelProgressText { get; }
    string PanelStatusText { get; }
    IReadOnlyList<WindowSessionRow> CaptureSessions();
    IReadOnlyList<ChannelScope> ChannelScopes { get; }
    int LegacyScopeTaskCount { get; }
    bool CanStartCurrentLegacyScope(string scopeId);
    void EnsureInitialLegacyRemoteScope();
    (ChannelRunAction Action, bool CanAct, bool ShowStop, bool CanStop) GetChannelRunControls(string id);
    void Start();
    void StartLegacyTasks();
    Task StartScopeAsync(string id);
    void Pause();
    void Resume();
    void ToggleScopePause(string id);
    void Stop(bool stopScriptOnly = false);
    void StopScope(string id, bool stopScriptOnly = false);
    void NotifyStopFallback();
    void NotifyStopNotice(string message);
    Task CancelShutdownAsync();
    string DescribeRunningForClose();
    CalendarDocument ReadCalendar();
    CalendarSlotPreview PreviewCalendarSlotStart(CalendarDocument doc, CalendarSlot slot, DateOnly day, ChannelLaunchPolicy policy);
    Task<string> StartCalendarSlotAsync(DateOnly day, string slotId, long expectedRevision, string? channelId,
        bool automatic, Func<bool> stillCurrent, ChannelLaunchPolicy policy, CalendarExecutionScope executionScope);
}

internal interface IWindowShell : INotifyPropertyChanged, IWindowRunPanel, ISkydivePage
{
    string SkyMainChannel { get; }
    bool AllInputLocked(string? id);
    event EventHandler? ChannelMenuChanged;
    event EventHandler<string>? RequestNavigation;
    IDisposable WatchWindowChannels(Action changed);
    List<(string Id, string Name, string Tooltip)> CaptureChannelMenuEntries();
    WindowAppearance CaptureAppearance();
    WindowPlacementSnapshot CaptureWindowPlacement();
    string WindowCloseAction { get; }
    string WindowWallpaperPath { get; }
    SettingsReadOnlySnapshot SettingsSnapshot { get; }
    bool HasUnreadNotifications { get; }
    NotificationCenter Notifications { get; }
    Task ConfirmClearNotificationsAsync();
    void AppendLog(string message);
    void OpenDirectory(string path);
    void BeginStartupUpdateCheck();
    (Task<string> Result, string Correlation) CheckScriptAdaptations(string correlation);
    bool SaveCloseAction(string action);
    bool SaveConfig();
    bool SaveHomeBanner(string path, string correlation);
    void SaveSidebarCollapsed(bool collapsed);
    void SaveWindowPlacement(WindowPlacement.Placement? bounds, bool maximized);
    void FlushAutoSave();
    void FlushWindowPreferences();
    void SuppressControllerSessionReturn();
    void DisposeAgentSessions();
    void DisposeAllMstscaxSurfaces();
    void DisposeEmbedClient();
    void DisposeWorkingSetTrim();
}

public sealed partial class MainViewModel : IWindowShell
{
    WindowAppearance IWindowShell.CaptureAppearance() => new(Config.Theme, Config.Backdrop, Config.BackdropOpacity);
    WindowPlacementSnapshot IWindowShell.CaptureWindowPlacement() => CaptureWindowPlacement();
    string IWindowShell.WindowCloseAction => WindowCloseAction;
    string IWindowShell.WindowWallpaperPath => WindowWallpaperPath;
    IDisposable IWindowShell.WatchWindowChannels(Action changed) => WatchWindowChannels(changed);
    List<(string Id, string Name, string Tooltip)> IWindowShell.CaptureChannelMenuEntries() => CaptureChannelMenuEntries();
    (Task<string> Result, string Correlation) IWindowShell.CheckScriptAdaptations(string correlation) => CheckScriptAdaptations(correlation);
    bool IWindowShell.SaveHomeBanner(string path, string correlation) => SaveHomeBanner(path, correlation);
    void IWindowShell.FlushWindowPreferences() => FlushWindowPreferences();
    void IWindowShell.DisposeWorkingSetTrim() => DisposeWorkingSetTrim();
    event Action? IWindowRunPanel.CalendarStartRequested
    {
        add => CalendarStartRequested += value;
        remove => CalendarStartRequested -= value;
    }
    IReadOnlyList<WindowSessionRow> IWindowRunPanel.CaptureSessions() => Sessions.Select(s => new WindowSessionRow(
        s.DisplayName, s.Progress, s.Total, s.StatusText, s.IsActive, s.IsStale, s.TaskDisplay, s.Phase, s.CompletionReported)).ToArray();
    IReadOnlyList<ChannelScope> IWindowRunPanel.ChannelScopes => ((ITaskPage)this).ChannelScopes;
    int IWindowRunPanel.LegacyScopeTaskCount => LegacyScopeTaskCount;
    bool IWindowRunPanel.CanStartCurrentLegacyScope(string scopeId) => CanStartCurrentLegacyScope(scopeId);
    void IWindowRunPanel.EnsureInitialLegacyRemoteScope() => EnsureInitialLegacyRemoteScope();
    CalendarDocument IWindowRunPanel.ReadCalendar() => CalendarPlans.Read();
    CalendarSlotPreview IWindowRunPanel.PreviewCalendarSlotStart(CalendarDocument doc, CalendarSlot slot, DateOnly day,
        ChannelLaunchPolicy policy) => _calendar.PreviewCalendarSlotStart(doc, slot, day, policy);
    Task<string> IWindowRunPanel.StartCalendarSlotAsync(DateOnly day, string slotId, long expectedRevision,
        string? channelId, bool automatic, Func<bool> stillCurrent, ChannelLaunchPolicy policy, CalendarExecutionScope executionScope) =>
        _calendar.StartCalendarSlotAsync(day, slotId, expectedRevision, channelId, automatic, stillCurrent, policy, executionScope);
}
