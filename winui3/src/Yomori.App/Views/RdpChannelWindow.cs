using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Yomori.Services;
using Yomori.ViewModels;
using Windows.System;

namespace Yomori.Views;

internal sealed class RdpChannelWindow : Window
{
    private readonly RdpSurfaceCell _cell = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _standalone;
    private bool _closed;
    internal SurfaceIdentityKey Key { get; }
    internal bool IsClosed => _closed;
    internal object? FullScreenOwner { get; init; }
    internal bool IsFullScreen => !_closed && AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
    internal bool IsFullScreenFor(object owner) => !_standalone && ReferenceEquals(FullScreenOwner, owner) && IsFullScreen;
    internal RdpChannelWindow(SurfaceIdentityKey key, string name)
    {
        Key = key;
        Title = $"Yomori · {name}";
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1120, 700));
        Content = _cell;
        _cell.Assign(key.Channel, name);
        _cell.SetSwapEnabled(false);
        _cell.FullScreenRequested += (_, _) => ToggleFullScreen();
        _cell.DisconnectRequested += async (_, id) => await App.RemoteChannel.DisconnectAsync(id, _cell.XamlRoot);
        _cell.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.F8 && App.Shell.SkyBusy)
            {
                App.Shell.StopSky();
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.F11 || e.Key == VirtualKey.Escape && IsFullScreen)
            {
                e.Handled = true;
                if (!e.KeyStatus.WasKeyDown) ToggleFullScreen();
            }
        };
        _timer.Tick += (_, _) => Refresh();
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            App.Capture.SurfaceRefreshRequested -= Refresh;
            _cell.Detach();
        };
        App.Capture.SurfaceRefreshRequested += Refresh;
    }
    private void ToggleFullScreen()
    {
        try
        {
            if (!MstscaxCaptureWindow.IsRegistered(this)) return;
            if (IsFullScreen && !_standalone) Close();
            else Show(!IsFullScreen);
        }
        catch (Exception error)
        {
            FailureLog.Write("graphics.toggle-full-screen", error, localOnly: true);
            App.Capture.ReportDisplay("无法切换全屏，请核对当前画面。");
        }
    }
    internal void Show(bool fullScreen)
    {
        if (!MstscaxCaptureWindow.IsRegistered(this) || App.SurfaceCell.Identity(Key.Channel) != Key)
            throw new InvalidOperationException("独立画面已被替换。");
        if (fullScreen && (App.MainWindow is not { GraphicsHardPaused: false } ||
            !SurfaceIdentityKey.CanPopOut(App.SurfaceCell.Surface(Key.Channel))))
            throw new InvalidOperationException("当前画面尚不能进入全屏。");
        var wasFullScreen = IsFullScreen;
        try
        {
            SetPresentation(fullScreen);
            Activate();
            if (!MstscaxCaptureWindow.IsRegistered(this)) return;
            Refresh();
            if (_closed) return;
            _timer.Start();
            _standalone |= !fullScreen;
        }
        catch
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.graphics.show.bc9d55d7", handledRoute: true);
            if (MstscaxCaptureWindow.IsRegistered(this))
            {
                try { SetPresentation(wasFullScreen); }
                catch (Exception error) { FailureLog.Write("graphics.restore-presenter", error, localOnly: true); }
            }
            throw;
        }
    }
    private void SetPresentation(bool fullScreen)
    {
        AppWindow.SetPresenter(fullScreen ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);
        _cell.SetFullScreenActive(fullScreen);
    }
    internal void CancelFailedOpen()
    {
        // Close may throw or complete later. An unregistered view must not keep input or refresh subscriptions.
        if (_closed) return;
        _timer.Stop();
        App.Capture.SurfaceRefreshRequested -= Refresh;
        _cell.Detach();
    }
    private void Refresh()
    {
        if (_closed || App.SurfaceCell.Identity(Key.Channel) != Key) return;
        if (!MstscaxCaptureWindow.IsRegistered(this)) return;
        _cell.ShowSurface(this, popup: true);
    }
}
