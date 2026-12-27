using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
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
    private readonly LowLevelKeyboardHook _keyboard;
    private bool _exitQueued;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private MstscaxCaptureWindow(string channelId, bool fullScreen)
    {
        _channelId = channelId;
        _returnToPageOnExit = fullScreen;
        _keyboard = new LowLevelKeyboardHook(InterceptKey, App.ViewModel.AppendLog, channelId);
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
            {
                RelativeMouseController.Instance.ExitIfWindow(WinRT.Interop.WindowNative.GetWindowHandle(this), null);
                _keyboard.Remove();
                _view.ReleaseRemoteInput();
            }
            else if (IsFullScreen)
            {
                _keyboard.Install();
            }
        };
        Title = $"Yomori · {App.ViewModel.ChannelDisplayName(channelId)}";

        var root = new Grid();
        root.Children.Add(_view);
        _fullScreenButton.HorizontalAlignment = HorizontalAlignment.Right;
        _fullScreenButton.VerticalAlignment = VerticalAlignment.Top;
        _fullScreenButton.Margin = new Thickness(8);
        _fullScreenButton.Click += (_, _) => ToggleFullScreen();
        root.Children.Add(_fullScreenButton);
        _view.FullScreenToggleRequested += (_, _) => ToggleFullScreen();
        _view.RelativeMouseToggleRequested += (_, _) => ToggleRelativeMouse();
        root.KeyDown += (_, e) =>
        {
            if (e.Handled || e.Key != Windows.System.VirtualKey.F11) return;
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) ToggleFullScreen();
        };

        Content = root;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1024, 640));
        UpdateButton();
    }

    private bool InterceptKey(ulong virtualKey, ushort scanCode, bool extended, bool down)
    {
        if (!IsFullScreen || GetForegroundWindow() != WinRT.Interop.WindowNative.GetWindowHandle(this)) return false;
        if (virtualKey == 0x77 && down && Yomori.Services.CodexObservationGuard.StopAutomation()) return true;
        if (virtualKey == 0x78)
        {
            if (down) DispatcherQueue.TryEnqueue(ToggleRelativeMouse);
            return true;
        }
        if (virtualKey != 0x7A) return _view.ForwardFullScreenKey(virtualKey, scanCode, extended, down);
        if (down && !_exitQueued)
        {
            _exitQueued = DispatcherQueue.TryEnqueue(() =>
            {
                _exitQueued = false;
                if (IsFullScreen) SetFullScreen(false);
            });
            if (!_exitQueued) _keyboard.ReportExitDispatchRejected();
        }
        return _exitQueued;
    }

    private bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    private void ToggleRelativeMouse()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd == IntPtr.Zero || App.ViewModel.IsSurfaceInputLocked(_channelId)) return;
        RelativeMouseController.Instance.Toggle(
            _channelId,
            hwnd,
            DispatcherQueue,
            canStayActive: () => App.ViewModel.MstscaxState(_channelId) == MstscaxSurfaceState.Connected && !App.ViewModel.IsSurfaceInputLocked(_channelId),
            beforeEnter: _view.ReleaseRemoteInput,
            onEntered: () => _view.Focus(FocusState.Programmatic),
            getClipRect: () => RelativeMouseController.TryGetElementScreenRect(_view, hwnd));
    }

    private void ToggleFullScreen()
    {
        RelativeMouseController.Instance.ExitIfWindow(WinRT.Interop.WindowNative.GetWindowHandle(this), null);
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

        if (fullScreen)
        {
            if (!App.ViewModel.SetMstscaxFullScreenInput(_channelId, true)) return;
            _view.FullScreenInput = true;
            try
            {
                AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            }
            catch (Exception error)
            {
                FailureLog.Write("mstscax-fullscreen.set-presenter", error, _channelId);
                StopFullScreenInput();
                throw;
            }
            if (GetForegroundWindow() == WinRT.Interop.WindowNative.GetWindowHandle(this)) _keyboard.Install();
        }
        else
        {
            StopFullScreenInput();
            AppWindow.SetPresenter(AppWindowPresenterKind.Default);
        }
        UpdateButton();
    }

    private void StopFullScreenInput()
    {
        RelativeMouseController.Instance.ExitIfWindow(WinRT.Interop.WindowNative.GetWindowHandle(this), null);
        _keyboard.Remove();
        if (!_view.FullScreenInput) return;
        _view.ReleaseRemoteInput();
        _view.FullScreenInput = false;
        App.ViewModel.SetMstscaxFullScreenInput(_channelId, false);
    }

    private void UpdateButton() => _fullScreenButton.Content = IsFullScreen ? "退出全屏 (F11)" : "全屏 (F11)";

    internal static bool HasWindow(string channelId) => OpenWindows.ContainsKey(channelId);

    internal static bool HasOrdinaryWindow(string channelId)
        => OpenWindows.TryGetValue(channelId, out var window) && !window.IsFullScreen;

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
                RelativeMouseController.Instance.ExitIfWindow(WinRT.Interop.WindowNative.GetWindowHandle(window), null);
                vm.SurfaceRefreshRequested -= window.Refresh;
                window.StopFullScreenInput();
                window._view.Detach();
                OpenWindows.Remove(channelId);
                refreshOrigin();
            };
            vm.SurfaceRefreshRequested += window.Refresh;
            source.Detach();
            window._view.Attach(channelId);
            if (fullScreen)
            {
                if (App.MainWindow is { } origin) window.AppWindow.Move(origin.AppWindow.Position);
                window.SetFullScreen(true);
                if (!window.IsFullScreen)
                {
                    window.Close();
                    vm.AppendLog($"[通道：{vm.ChannelDisplayName(channelId)}] 无法启用全屏输入。");
                    return;
                }
            }
            window.Activate();
            refreshOrigin();
        }
        catch (Exception ex)
        {
            FailureLog.Write("mstscax-fullscreen.open-window", ex, channelId);
            try { window?.Close(); }
            catch (Exception cleanupError) { FailureLog.Write("mstscax-fullscreen.close-failed-window", cleanupError, channelId); }
            vm.AppendLog($"[通道：{vm.ChannelDisplayName(channelId)}] 无法打开纹理画面窗口：{ex.Message}");
        }
    }

    private void Refresh()
    {
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (!OpenWindows.TryGetValue(_channelId, out var window) || !ReferenceEquals(window, this)) return;
            var vm = App.ViewModel;
            if (!vm.IsMstscaxCaptureMode || vm.MstscaxState(_channelId) != MstscaxSurfaceState.Connected)
            {
                Close();
                return;
            }

            _view.Attach(_channelId);
        })) FailureLog.Write("mstscax-fullscreen.enqueue-refresh", correlation: _channelId, level: FailureLog.Level.Warning);
    }

    internal static void CloseAll()
    {
        foreach (var window in new List<MstscaxCaptureWindow>(OpenWindows.Values)) window.Close();
    }
}
