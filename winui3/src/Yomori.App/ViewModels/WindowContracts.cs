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
    bool CanResume { get; }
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
    (ChannelRunAction Action, bool CanAct, bool ShowStop, bool CanStop) GetChannelRunControls(string id);
    void Start();

    Task StartScopeAsync(string id);
    void Pause();
    void Resume();
    void ToggleScopePause(string id);
    Task<bool> StopAsync(Yomori.Contracts.Snapshot? expected = null);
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
    bool SidebarCollapsed { get; }
    string WindowCloseAction { get; }
    string WindowWallpaperPath { get; }
    SettingsReadOnlySnapshot SettingsSnapshot { get; }
    bool HasUnreadNotifications { get; }
    NotificationCenter Notifications { get; }
    Task ClearNotificationsAsync();
    Task RemoveNotificationAsync(AppNotification item);
    Task ReadAllNotificationsAsync();
    void AppendLog(string message);
    void OpenDirectory(string path);
    void SaveSidebarCollapsed(bool collapsed);
    void SaveWindowPlacement(WindowPlacement.Placement? bounds, bool maximized);
    Task<bool> SaveCloseActionAsync(string action);
    Task<bool> SaveHomeBannerAsync(string path);
    Task FlushWindowPreferencesAsync();
}
