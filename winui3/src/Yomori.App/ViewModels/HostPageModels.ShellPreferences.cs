using System.Diagnostics;
using System.IO;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    private WindowPreferences? ShellWindow => Current?.Profile?.Window;
    string IWindowShell.SkyMainChannel => ShellWindow?.SurfaceMainChannel ?? "";
    bool IWindowShell.AllInputLocked(string? id) => !ShellWritable ||
        Current?.Profile?.Channels.FirstOrDefault(c => c.Id == id)?.InputLocked != false;
    WindowAppearance IWindowShell.CaptureAppearance() => new(Current?.Profile?.Theme ?? "system",
        ShellWindow?.Backdrop ?? "mica", ShellWindow?.BackdropOpacity ?? WindowBackdrops.DefaultOpacity);
    WindowPlacementSnapshot IWindowShell.CaptureWindowPlacement() => ShellWindow is { } w
        ? new(w.X, w.Y, w.Width, w.Height, w.Maximized)
        : new(null, null, WindowPlacement.DefaultWidth, WindowPlacement.DefaultHeight, false);
    string IWindowShell.WindowCloseAction => ShellWindow?.CloseAction ?? "ui";
    bool IWindowShell.SidebarCollapsed => ShellWindow?.SidebarCollapsed ?? true;
    string IWindowShell.WindowWallpaperPath => ShellWindow?.WallpaperPath ?? "";
    SettingsReadOnlySnapshot IWindowShell.SettingsSnapshot => BooleanSettings.SettingsSnapshot;
    bool IWindowShell.HasUnreadNotifications => Notifications.UnreadCount > 0;
    NotificationCenter IWindowShell.Notifications => Notifications;
    Task IWindowShell.ClearNotificationsAsync() => ClearNotificationsAsync();
    Task IWindowShell.RemoveNotificationAsync(AppNotification item) => RemoveNotificationAsync(item);
    Task IWindowShell.ReadAllNotificationsAsync() => ReadAllNotificationsAsync();
    void IWindowShell.AppendLog(string message) => Report(message);
    void IWindowShell.OpenDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) { Report("未找到壁纸目录。"); return; }
            using var folder = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.shell.open-directory.51cefdac", handledRoute: true);
            ShellFailure("打开壁纸目录", error);
        }
    }

    // Queue small changes on the UI context. A queued edit never crosses a Host restart.
    private Task _shellPreferences = Task.CompletedTask;
    private Task<bool> ShellSaveAsync(Func<WindowPreferences, WindowPreferences> edit)
    {
        var epoch = Current?.Position.Epoch;
        async Task<bool> SaveAsync(Task previous)
        {
            try
            {
                await previous;
                if (_detached || !ShellWritable || epoch == null || Current?.Position.Epoch != epoch || ShellWindow is not { } window)
                    return false;
                var next = edit(window);
                if (next == window) return true;
                if (await SaveWindowAsync(window, next)) return true;
                Report("窗口偏好未保存，当前仍使用后台记录的设置。");
            }
            catch (Exception error)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.shell.preferences.f60c333b", handledRoute: true);
                ShellFailure("保存窗口偏好", error);
            }
            return false;
        }
        var save = SaveAsync(_shellPreferences);
        _shellPreferences = save;
        return save;
    }
    Task IWindowShell.FlushWindowPreferencesAsync() => _shellPreferences;
    Task<bool> IWindowShell.SaveHomeBannerAsync(string path) => ShellSaveAsync(w => w with { WallpaperPath = path });
    Task<bool> IWindowShell.SaveCloseActionAsync(string action) => ShellSaveAsync(w => w with { CloseAction = action });
    void IWindowShell.SaveSidebarCollapsed(bool collapsed) => _ = ShellSaveAsync(w => w with { SidebarCollapsed = collapsed });
    void IWindowShell.SaveWindowPlacement(WindowPlacement.Placement? bounds, bool maximized) =>
        _ = ShellSaveAsync(w => bounds is { } rect
            ? w with { X = rect.X, Y = rect.Y, Width = rect.Width, Height = rect.Height, Maximized = maximized }
            : w with { Maximized = maximized });
}
