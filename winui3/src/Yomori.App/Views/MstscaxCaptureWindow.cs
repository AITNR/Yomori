using System;
using System.Collections.Generic;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Services;

namespace Yomori.Views;

/// <summary>独立窗口接管同一条纹理会话，远端连接和隐身宿主保留。</summary>
internal sealed class MstscaxCaptureWindow : Window
{
    private static readonly Dictionary<string, MstscaxCaptureWindow> OpenWindows =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _channelId;
    private readonly MstscaxCaptureView _view = new();
    private readonly Button _fullScreenButton = new();
    private readonly bool _returnToPageOnExit;

    private MstscaxCaptureWindow(string channelId, bool fullScreen)
    {
        _channelId = channelId;
        _returnToPageOnExit = fullScreen;
        Title = $"Yomori · {App.ViewModel.ChannelDisplayName(channelId)}";

        var root = new Grid();
        root.Children.Add(_view);
        _fullScreenButton.HorizontalAlignment = HorizontalAlignment.Right;
        _fullScreenButton.VerticalAlignment = VerticalAlignment.Top;
        _fullScreenButton.Margin = new Thickness(8);
        _fullScreenButton.Click += (_, _) => ToggleFullScreen();
        root.Children.Add(_fullScreenButton);
        _view.FullScreenToggleRequested += (_, _) => ToggleFullScreen();
        root.KeyDown += (_, e) =>
        {
            if (e.Handled || e.Key != Windows.System.VirtualKey.F11) return;
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) ToggleFullScreen();
        };

        Content = root;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1024, 640));
        if (fullScreen) AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        UpdateButton();
    }

    private bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    private void ToggleFullScreen()
    {
        SetFullScreen(!IsFullScreen);
    }

    private void SetFullScreen(bool fullScreen)
    {
        if (fullScreen == IsFullScreen) return;
        if (!fullScreen && _returnToPageOnExit)
        {
            Close();
            return;
        }

        AppWindow.SetPresenter(fullScreen ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);
        UpdateButton();
    }

    private void UpdateButton() => _fullScreenButton.Content = IsFullScreen ? "退出全屏 (F11)" : "全屏 (F11)";

    internal static bool HasWindow(string channelId) => OpenWindows.ContainsKey(channelId);

    internal static bool OwnsView(string channelId, MstscaxCaptureView view)
        => !OpenWindows.TryGetValue(channelId, out var window) || ReferenceEquals(window._view, view);

    internal static void Show(string channelId, MstscaxCaptureView source, bool fullScreen, Action refreshOrigin)
    {
        var vm = App.ViewModel;
        if (!vm.IsMstscaxCaptureMode || vm.MstscaxState(channelId) != MstscaxSurfaceState.Connected) return;
        if (OpenWindows.TryGetValue(channelId, out var existing))
        {
            if (fullScreen) existing.SetFullScreen(true);
            existing.Activate();
            return;
        }

        MstscaxCaptureWindow? window = null;
        try
        {
            window = new MstscaxCaptureWindow(channelId, fullScreen);
            OpenWindows.Add(channelId, window);
            window.Closed += (_, _) =>
            {
                vm.SurfaceRefreshRequested -= window.Refresh;
                window._view.Detach();
                OpenWindows.Remove(channelId);
                refreshOrigin();
            };
            vm.SurfaceRefreshRequested += window.Refresh;
            source.Detach();
            vm.SetMstscaxLayoutLocked(channelId, false);
            window._view.Attach(channelId);
            window.Activate();
            refreshOrigin();
        }
        catch (Exception ex)
        {
            window?.Close();
            vm.AppendLog($"[通道：{vm.ChannelDisplayName(channelId)}] 无法打开纹理画面窗口：{ex.Message}");
        }
    }

    private void Refresh() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!OpenWindows.TryGetValue(_channelId, out var window) || !ReferenceEquals(window, this)) return;
        var vm = App.ViewModel;
        if (!vm.IsMstscaxCaptureMode || vm.MstscaxState(_channelId) != MstscaxSurfaceState.Connected)
        {
            Close();
            return;
        }

        _view.Attach(_channelId);
    });

    internal static void CloseAll()
    {
        foreach (var window in new List<MstscaxCaptureWindow>(OpenWindows.Values)) window.Close();
    }
}
