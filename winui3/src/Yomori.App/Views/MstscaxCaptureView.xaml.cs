using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Yomori.Services;
using Yomori.ViewModels;
using Windows.System;

namespace Yomori.Views;

// This view owns a display lease only. Worker lifetime and remote input belong to Host.
public sealed partial class MstscaxCaptureView : UserControl
{
    private static ICaptureView VM => App.Capture;
    private WorkspaceTile? _tile;
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromMilliseconds(250) };
    internal Window? HostingWindow { get; private set; }
    internal Grid ConsoleOverlay => Overlay;
    internal bool Observer { get; private set; }
    internal bool IsPopup { get; private set; }
    internal bool HasPicture => _tile?.HasPicture == true;
    internal bool Failed => _tile?.Failed == true;
    internal bool Active => _grant != null;
    internal event Action? InputChanged;
    internal event Action? FullScreenRequested;
    internal WorkspaceTile? Display => _tile;
    public MstscaxCaptureView()
    {
        InitializeComponent();
        Unloaded += (_, _) => Detach();
        LostFocus += (_, _) => { if (FocusState == FocusState.Unfocused) Revoke(); };
        _watch.Tick += (_, _) => CheckDisplay();
        PreviewKeyDown += OnKeyDownForHost;
        PreviewKeyUp += (_, e) => { if (_heldKey == (int)e.Key) { _released = true; e.Handled = true; } };
    }
    internal void Attach(SurfaceIdentityKey key, Window window, bool observer, bool popup)
    {
        if (popup && (window is not RdpChannelWindow target || target.Key != key || !MstscaxCaptureWindow.IsRegistered(target))) return;
        if (_tile != null && key.Matches(_tile.Epoch, _tile.Target) && VM.Owns(this, _tile) &&
            Observer == observer && HostingWindow == window) return;
        Detach();
        IsPopup = popup;
        Observer = observer;
        if (VM.Attach(this, key, observer) is not { } tile) return;
        _tile = tile;
        _frozen = false;
        HostingWindow = window;
        window.Activated += OnActivated;
        Mount.Children.Add(tile.Body);
        tile.Picture.PointerPressed += OnPress;
        tile.Picture.PointerMoved += OnMove;
        tile.Picture.PointerReleased += OnRelease;
        tile.Picture.PointerCanceled += OnCancel;
        tile.Picture.PointerCaptureLost += OnCancel;
        if (tile.Target.Mode == "direct_gpu" && !observer) tile.MonitorPicture(true);
        _watch.Start();
    }
    private void OnActivated(object sender, WindowActivatedEventArgs e)
    {
        if (e.WindowActivationState == WindowActivationState.Deactivated) Revoke();
    }
    private void CheckDisplay()
    {
        if (_tile is not { } tile) return;
        if (!VM.Owns(this, tile)) { Detach(); return; }
        if (Active && (Environment.TickCount64 >= _expires || !CanSend(tile))) Revoke();
        if (VM.EmbeddedRdpFpsEnabled && tile.HasPicture && tile.Target.Mode is "embedded" or "direct_gpu" or "mstscax_capture")
        {
            FpsOverlay.Sample(Environment.TickCount64, (ulong)tile.Frames);
            FpsOverlay.UpdatePosition(ActualWidth, ActualHeight, tile.Picture.ActualWidth, tile.Picture.ActualHeight);
        }
        else FpsOverlay.Reset();
    }
    internal void Detach()
    {
        if (_tile is not { } tile) return;
        if (!Observer && tile.Target.Mode == "direct_gpu") ((ISkydivePage)App.PageModels).StopSky();
        Revoke();
        _watch.Stop();
        FpsOverlay.Reset();
        if (HostingWindow != null) HostingWindow.Activated -= OnActivated;
        HostingWindow = null;
        tile.Picture.PointerPressed -= OnPress;
        tile.Picture.PointerMoved -= OnMove;
        tile.Picture.PointerReleased -= OnRelease;
        tile.Picture.PointerCanceled -= OnCancel;
        tile.Picture.PointerCaptureLost -= OnCancel;
        _tile = null;
        Mount.Children.Clear();
        Overlay.Children.Clear();
        _ = VM.DetachAsync(this, tile);
    }

    private long _generation, _expires;
    private bool _busy, _relative, _released, _frozen;
    private Task _releasing = Task.CompletedTask;
    internal Task Releasing => _releasing;
    private string? _grant;
    private uint? _pointer;
    private double _x, _y;
    private int _heldKey, _motion;
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    internal static bool IsForeground(Window window)
    {
        var foreground = GetForegroundWindow();
        return foreground != 0 && foreground == WinRT.Interop.WindowNative.GetWindowHandle(window) &&
            NativeMethods.IsWindowVisible(foreground);
    }
    private long Hwnd => HostingWindow is { } w ? WinRT.Interop.WindowNative.GetWindowHandle(w).ToInt64() : 0;
    private bool CanSend(WorkspaceTile tile) => _tile == tile && !_frozen && IsLoaded && FocusState != FocusState.Unfocused &&
        VM.CanClaim(this, tile) && Hwnd != 0 && GetForegroundWindow().ToInt64() == Hwnd;
    private bool Current(WorkspaceTile tile, long generation) => generation == _generation && _grant != null &&
        Environment.TickCount64 < _expires && CanSend(tile);
    internal async Task ToggleControlAsync(bool relative)
    {
        if (_grant != null) { Revoke(); return; }
        if (_busy || !_releasing.IsCompleted || _tile is not { } tile || !Focus(FocusState.Programmatic) || !CanSend(tile))
        {
            VM.ReportDisplay("请确认后台输入授权和通道锁，在单路窗口获得焦点、呈现首帧后操作。");
            return;
        }
        long generation = ++_generation;
        _busy = true;
        try
        {
            var token = await tile.ClaimAsync(Hwnd, relative);
            if (generation != _generation || !CanSend(tile)) { await ReleaseAsync(tile, token); return; }
            _grant = token;
            _relative = relative;
            _motion = 0;
            _expires = Environment.TickCount64 + 60000;
            VM.ReportDisplay(relative ? "60 秒内按住左键滑动发送相对位移，Esc 停止。" : "手动输入已授权 60 秒，失焦或按 Esc 立即停止。");
            InputChanged?.Invoke();
        }
        catch (Exception ex)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.graphics.claim.47274ee8", handledRoute: true);
            FailInput(tile, ex);
        }
        finally { _busy = false; }
    }
    internal void Revoke()
    {
        ++_generation;
        _released = true;
        var prior = _grant;
        _grant = null;
        if (_tile is { } tile && prior != null)
        {
            tile.Picture.ReleasePointerCaptures();
            InputChanged?.Invoke();
            _releasing = ReleaseAsync(tile, prior);
        }
    }
    private async Task ReleaseAsync(WorkspaceTile tile, string token)
    {
        try { await tile.ReleaseControlAsync(token); }
        catch (Exception ex)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.graphics.release.8d28960f", handledRoute: true);
            FailInput(tile, ex);
        }
    }
    private void FailInput(WorkspaceTile tile, Exception error)
    {
        FailureLog.Write("graphics.manual", error, localOnly: true);
        if (_tile != tile) return;
        _frozen = true;
        Revoke();
        VM.ReportDisplay("未确认输入回执，已停止手动控制。请核对原画面和按键状态后重新挂接，勿重复投递。");
    }
    private bool Position(PointerRoutedEventArgs e, out double x, out double y)
    {
        x = y = 0;
        if (_tile?.Picture is not { ActualWidth: > 0, ActualHeight: > 0 } panel) return false;
        var point = e.GetCurrentPoint(panel).Position;
        x = point.X / panel.ActualWidth;
        y = point.Y / panel.ActualHeight;
        return x is >= 0 and <= 1 && y is >= 0 and <= 1;
    }
    private void OnMove(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer != e.Pointer.PointerId || _released) return;
        if (Position(e, out var x, out var y)) (_x, _y) = (x, y);
        else _released = true;
        e.Handled = true;
    }
    private void OnRelease(object sender, PointerRoutedEventArgs e) { OnMove(sender, e); OnCancel(sender, e); }
    private void OnCancel(object sender, PointerRoutedEventArgs e) { if (e.Pointer.PointerId == _pointer) _released = true; }
    private async void OnPress(object sender, PointerRoutedEventArgs e)
    {
        if (_busy || _tile is not { } tile || !Current(tile, _generation) || e.KeyModifiers != VirtualKeyModifiers.None ||
            !Position(e, out var x, out var y)) return;
        var panel = tile.Picture;
        var point = e.GetCurrentPoint(panel);
        bool left = point.Properties.IsLeftButtonPressed;
        var pointer = e.Pointer;
        if (left == point.Properties.IsRightButtonPressed || _relative && !left || !panel.CapturePointer(pointer)) return;
        e.Handled = true;
        _pointer = pointer.PointerId;
        (_x, _y, _released) = (x, y, false);
        try { await SendGestureAsync(tile, _relative ? "relative" : left ? "hold-left" : "hold-right", x, y, 0); }
        finally
        {
            _pointer = null;
            if (panel.IsLoaded) panel.ReleasePointerCapture(pointer);
        }
    }
    private async Task SendGestureAsync(WorkspaceTile tile, string kind, double x, double y, int key)
    {
        if (_busy || _grant is not { } token || !Current(tile, _generation)) return;
        _busy = true;
        var generation = _generation;
        var op = Guid.NewGuid();
        try
        {
            if (kind == "relative")
            {
                while (!_released && Current(tile, generation))
                {
                    await Task.Delay(24);
                    if (_released || !Current(tile, generation)) break;
                    var dx = (int)Math.Round((_x - x) * tile.Picture.ActualWidth * XamlRoot.RasterizationScale);
                    var dy = (int)Math.Round((_y - y) * tile.Picture.ActualHeight * XamlRoot.RasterizationScale);
                    if (dx == 0 && dy == 0) continue;
                    (x, y) = (_x, _y);
                    await tile.SendAsync(token, Guid.NewGuid(), new(Hwnd, Environment.TickCount64, kind, dx, dy), ++_motion);
                }
                return;
            }
            var completion = tile.SendAsync(token, op, new(Hwnd, Environment.TickCount64, kind, x, y, key));
            try
            {
                int sequence = 0;
                while (kind.StartsWith("hold-", StringComparison.Ordinal) && Current(tile, generation) && !completion.IsCompleted)
                {
                    if (await Task.WhenAny(completion, Task.Delay(40)) == completion || !Current(tile, generation)) break;
                    bool end = _released || kind == "hold-key" && !Pressed((VirtualKey)key);
                    await tile.SendAsync(token, op, new(Hwnd, Environment.TickCount64, end ? "release" : "track", _x, _y), ++sequence);
                    if (end) break;
                }
            }
            finally { await completion; }
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.graphics.gesture.3bace4ac", handledRoute: true);
            FailInput(tile, error);
        }
        finally { _busy = false; }
    }
    private static bool Pressed(VirtualKey key) => (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
    private async void OnKeyDownForHost(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.F11)
        {
            e.Handled = true;
            if (e.KeyStatus.WasKeyDown) return;
            Revoke();
            FullScreenRequested?.Invoke();
            return;
        }
        if (!Active) return;
        if (e.Key == VirtualKey.Escape) { Revoke(); e.Handled = true; return; }
        if (_relative || _tile is not { } tile || !Current(tile, _generation)) return;
        var key = (int)e.Key;
        if (key is not (8 or 9 or 13 or 32 or (>= 37 and <= 40) or (>= 48 and <= 57) or (>= 65 and <= 90))) return;
        bool ctrl = Pressed(VirtualKey.Control), shift = Pressed(VirtualKey.Shift);
        if (Pressed(VirtualKey.Menu) || ctrl && shift || Pressed(VirtualKey.LeftWindows) || Pressed(VirtualKey.RightWindows)) return;
        e.Handled = true;
        if (_busy || e.KeyStatus.WasKeyDown) return;
        (_heldKey, _x, _y, _released) = (key, 0, 0, false);
        try { await SendGestureAsync(tile, ctrl ? "ctrl-key" : shift ? "shift-key" : "hold-key", 0, 0, key); }
        finally { _heldKey = 0; }
    }
}
