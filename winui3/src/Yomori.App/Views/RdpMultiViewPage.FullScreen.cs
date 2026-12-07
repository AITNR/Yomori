using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class RdpMultiViewPage
{
    private void OnMultiViewFullScreenClicked(object sender, RoutedEventArgs e) => ToggleMultiViewFullScreen();

    private void ToggleMultiViewFullScreen()
    {
        if (_exitFullScreen is { } exit)
        {
            exit();
            return;
        }
        if (_fullScreenWindow is { } existing)
        {
            existing.Activate();
            return;
        }
        if (!_pageAlive || App.MainWindow is not { } mainWindow) return;

        Window? window = null;
        try
        {
            window = new Window { Title = "Yomori · 同屏画面（全部通道）" };
            var page = new RdpMultiViewPage
            {
                _fullScreenHost = window,
                _exitFullScreen = () => CloseMultiViewFullScreen(restoreOrigin: true),
                _gridPage = _gridPage,
                _layoutMode = _layoutMode,
                _effectiveLayoutMode = _layoutMode,
                RequestedTheme = ActualTheme,
            };
            page.MultiViewFullScreenButton.Content = "退出全屏";
            ToolTipService.SetToolTip(page.MultiViewFullScreenButton, "退出全屏，回到同屏画面（F11）");
            window.Content = page;
            window.AppWindow.Move(mainWindow.AppWindow.Position);
            window.AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            var openedWindow = window;
            window.AppWindow.Closing += (_, args) => args.Cancel = !page.ReleaseFullScreenSurfaces();
            window.Closed += (_, _) =>
            {
                page.DeactivateSurfaces();
                if (ReferenceEquals(_fullScreenWindow, openedWindow)) RestoreFromFullScreen(page);
            };

            // 主窗口保留原页面。先解绑原页面，再让全屏页接手现有会话。
            _fullScreenWindow = window;
            DeactivateSurfaces();
            page.ActivateSurfaces();
            window.Activate();
        }
        catch (Exception ex)
        {
            if (window is not null && ReferenceEquals(_fullScreenWindow, window))
                CloseMultiViewFullScreen(restoreOrigin: true);
            else
                window?.Close();
            VM.AppendLog($"同屏画面无法进入全屏：{ex.Message}");
        }
    }

    internal void CloseMultiViewFullScreen(bool restoreOrigin)
    {
        if (_fullScreenWindow is not { Content: RdpMultiViewPage page } window) return;
        if (!page.ReleaseFullScreenSurfaces()) return;
        _fullScreenWindow = null;
        window.Close();
        if (restoreOrigin) RestoreFromFullScreen(page);
    }

    private void RestoreFromFullScreen(RdpMultiViewPage page)
    {
        _fullScreenWindow = null;
        _gridPage = page._gridPage;
        _layoutMode = WindowConfig.NormalizeSurfaceLayoutMode(VM.Config.Window.SurfaceLayoutMode);
        _effectiveLayoutMode = _layoutMode;
        _narrowDegraded = false;
        _lastLayoutSignature = string.Empty;
        ActivateSurfaces();
        ApplyNarrowLayoutPolicy();
    }

    private bool AttachNativeHost(IntPtr host, IntPtr parent)
    {
        if (_fullScreenHost is null) return true;
        var originalParent = GetParent(host);
        if (originalParent == parent) return true;
        if (originalParent == IntPtr.Zero || SetParent(host, parent) == IntPtr.Zero) return false;
        _nativeHostParents.TryAdd(host, originalParent);
        return true;
    }

    private bool ReleaseFullScreenSurfaces()
    {
        DeactivateSurfaces();
        // 原生 mstscax 是跨进程子窗口。销毁全屏窗口前先交还宿主，保留当前连接。
        var hostWindow = HostHwnd;
        foreach (var (host, parent) in _nativeHostParents)
        {
            if (!NativeMethods.IsWindow(host) || GetParent(host) != hostWindow) continue;
            NativeMethods.ShowWindow(host, 0);
            if (NativeMethods.IsWindow(parent) && SetParent(host, parent) == IntPtr.Zero)
            {
                VM.AppendLog($"同屏全屏无法归还画面宿主：Win32 {Marshal.GetLastWin32Error()}。");
                ActivateSurfaces();
                return false;
            }
        }
        _nativeHostParents.Clear();
        return true;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr child, IntPtr parent);
}
