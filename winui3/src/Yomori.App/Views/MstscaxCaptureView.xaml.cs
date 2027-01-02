// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;
using Windows.Foundation;
using Windows.System;

namespace Yomori.Views;

/// <summary>
/// 纹理模式（<see cref="ClientModes.MstscaxCapture"/>）的画面视图。
///
/// <para><b>它负责三件事</b>：把 <see cref="SwapChainPanel"/> 交给捕获会话、
/// 在会话出问题时把原因显示出来、把本机的指针/键盘按「有效内容矩形」换算成
/// 归一化坐标后交给宿主（宿主再用 PostMessage 定向投给控件）。</para>
///
/// <para><b>不负责连接</b>：连接、锁定、断开仍由页面通过 <c>ICaptureView</c> 驱动，
/// 与原生 mstscax 完全共用一套生命周期 —— 两种方式只差呈现与输入投递。</para>
///
/// <para><b>⚠️ 未验证项</b>：真实 RDP 会话上的鼠标抓取、松键、滚轮与组合键尚未实测
/// （见计划书 §5）。视图里所有输入转发都用 <c>_attached</c> 关住，未挂通道时是纯空操作。</para>
/// </summary>
public sealed partial class MstscaxCaptureView : UserControl
{
    private string _channelId = string.Empty;
    private MstscaxCaptureSession? _session;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _fpsTimer;
    private bool _attached;
    private readonly Dictionary<int, int> _pressedKeys = new();
    private readonly HashSet<string> _pressedButtons = new();
    private Point _lastPointerPosition;
    private uint? _capturedPointerId;

    /// <summary>本轮连续自动重绑次数（成功后清零）。防止源窗口已销毁时每秒重试刷屏。</summary>
    private int _bindAttempts;
    private object? _fallbackOffer;

    private const int MaxBindAttempts = 2;

    public MstscaxCaptureView()
    {
        InitializeComponent();

        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        AddHandler(PointerMovedEvent, new PointerEventHandler(OnPointerMoved), true);
        AddHandler(PointerReleasedEvent, new PointerEventHandler(OnPointerReleased), true);
        PointerCanceled += OnPointerCanceled;
        PointerCaptureLost += OnPointerCanceled;
        AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnPointerWheelChanged), true);
        AddHandler(KeyDownEvent, new KeyEventHandler(OnKeyDown), true);
        AddHandler(KeyUpEvent, new KeyEventHandler(OnKeyUp), true);
        LostFocus += (_, _) => ReleaseRemoteInput();
        SizeChanged += (_, _) => UpdateFpsOverlayPosition();
        CapturePanel.SizeChanged += (_, _) => UpdateFpsOverlayPosition();

        // OnNavigatedTo 可能早于面板挂上视觉树，Loaded 后补绑一次。
        Loaded += (_, _) =>
        {
            VM.EmbeddedRdpFpsChanged -= OnFpsSettingChanged;
            VM.EmbeddedRdpFpsChanged += OnFpsSettingChanged;
            if (_attached) Attach(_channelId);
            UpdateFpsTimer();
        };
        Unloaded += (_, _) =>
        {
            VM.EmbeddedRdpFpsChanged -= OnFpsSettingChanged;
            _fallbackOffer = null;
            StopFpsTimer();
        };
    }

    /// <summary>本视图当前展示的通道（空串 = 未占用）。</summary>
    public string ChannelId => _channelId;

    public event EventHandler? FullScreenToggleRequested;
    public event EventHandler? RelativeMouseToggleRequested;

    private static ICaptureView VM => App.Capture;

    /// <summary>
    /// 绑定通道并开始呈现。重复调用同一条通道是空操作（切页回来 / 1Hz 重排都会走到这里）。
    /// <b>必须在 UI 线程调用。</b>
    /// </summary>
    public void Attach(string channelId)
    {
        if (string.IsNullOrEmpty(channelId))
        {
            Detach();
            return;
        }

        if (!MstscaxCaptureWindow.OwnsView(channelId, this))
        {
            Detach();
            ShowStatus("画面正在独立窗口中显示。");
            return;
        }

        // 同一条通道重复 Attach（切页回来 / 1Hz 重排）时短路，但没有活跃会话要重试：
        // 首次 Attach 往往发生在「还没点连接」的时候，短路过早会把状态永久钉在等待文案上。
        if (_attached && string.Equals(_channelId, channelId, StringComparison.OrdinalIgnoreCase) && _session is not null)
        {
            if (VM.MstscaxState(channelId) == MstscaxSurfaceState.Connected && _session.IsRunning &&
                ReferenceEquals(_session.BoundPanel, CapturePanel))
            {
                _fallbackOffer = null;
                _bindAttempts = 0;
                if (!InputAllowed) ReleaseRemoteInput();
                return;
            }

            ReleaseRemoteInput();
            _session.Faulted -= OnSessionFaulted;
            _frames.Release(_session);
            _session.Unbind(CapturePanel);
            _session = null;
            StopFpsTimer();
        }

        if (_attached && !string.Equals(_channelId, channelId, StringComparison.OrdinalIgnoreCase))
        {
            Detach();
        }

        _channelId = channelId;
        _attached = true;

        var state = VM.MstscaxState(channelId);
        if (!IsLoaded || state != MstscaxSurfaceState.Connected)
        {
            _fallbackOffer = null;
            _bindAttempts = 0;
            ShowStatus(state switch
            {
                MstscaxSurfaceState.Connected => "正在准备远程桌面画面…",
                MstscaxSurfaceState.Connecting => "正在连接远程桌面…",
                MstscaxSurfaceState.Failed => "远程桌面连接失败，请查看运行日志。",
                MstscaxSurfaceState.Disconnected => "远程桌面已断开。",
                _ => "等待远程桌面连接…",
            });
            return;
        }

        if (_bindAttempts >= MaxBindAttempts)
        {
            ShowStatus("纹理画面连续启动失败。请重新连接，或在设置中改用 FreeRDP 内嵌。");
            return;
        }

        var session = VM.GetOrCreateCaptureSession(channelId);
        if (session is null)
        {
            ShowStatus(VM.MstscaxState(channelId) is null
                ? "这一路还没有连接。点上面的「连接本通道」建立连接后，画面会出现在这里。"
                : "捕获会话尚未就绪，正在等待宿主上报画面窗口…");
            return;
        }

        _session = session;
        session.Faulted += OnSessionFaulted;
        void Presented() { if (ReferenceEquals(_session, session)) OnFramePresented(); }
        _frames.Bind(session, () => session.FramePresented += Presented, () => session.FramePresented -= Presented);

        _fallbackOffer = null;
        var target = VM.GetConnectedSurfaceTarget(channelId);
        _bindAttempts++;

        if (session.Bind(CapturePanel))
        {
            _bindAttempts = 0;
            if (session.PresentedFrames > 0) HideStatus();
            else ShowStatus("正在等待远程桌面画面…");
        }
        else
        {
            ShowStatus(session.LastError.Length > 0
                ? $"纹理画面不可用：{session.LastError}"
                : "纹理画面启动失败（原因见运行日志）。");
            if (_bindAttempts == MaxBindAttempts && target is not null && session.LastFailedMount is { IsEmpty: false } failedMount)
            {
                var offer = new object();
                _fallbackOffer = offer;
                bool StillCurrent() => ReferenceEquals(_fallbackOffer, offer) && _attached && IsLoaded &&
                    string.Equals(_channelId, channelId, StringComparison.OrdinalIgnoreCase) &&
                    _bindAttempts == MaxBindAttempts && !session.IsRunning &&
                    MstscaxCaptureWindow.OwnsView(channelId, this);
                if (!DispatcherQueue.TryEnqueue(() =>
                {
                    if (StillCurrent())
                        _ = VM.OfferFreeRdpFallbackAsync(channelId, session, failedMount, target, StillCurrent);
                }))
                {
                    _fallbackOffer = null;
                    FailureLog.Write("mstscax-capture.enqueue-fallback", correlation: channelId, observations: _bindAttempts);
                }
            }
        }
    }

    /// <summary>解绑并停止呈现（连接保留）。</summary>
    public void Detach()
    {
        RelativeMouseController.Instance.ExitIfChannel(_channelId, null);
        if (_session is not null)
        {
            ReleaseRemoteInput();
            _session.Faulted -= OnSessionFaulted;
            _frames.Release(_session);
            try { _session.Unbind(CapturePanel); }
            catch (Exception error) { FailureLog.Write("mstscax-capture.unbind-view", error, _channelId); }
            _session = null;
        }

        _fallbackOffer = null;
        _attached = false;
        _channelId = string.Empty;
        _bindAttempts = 0;
        StopFpsTimer();
    }

    /// <summary>宿主重启 / 换了捕获窗口后，让会话改抓新句柄。</summary>
    public void Retarget(IntPtr captureHwnd)
    {
        if (_session is null || captureHwnd == IntPtr.Zero) return;
        _fallbackOffer = null;
        ReleaseRemoteInput();
        _session.RetargetWindow(captureHwnd);
        if (_session.IsRunning && _session.PresentedFrames == 0) ShowStatus("正在等待远程桌面画面…");
    }

    private void OnSessionFaulted(string reason)
    {
        var failedSession = _session;
        var failedRevision = failedSession?.StallPreviewRevision;
        var failedChannel = _channelId;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (!_attached || failedSession is null || !ReferenceEquals(_session, failedSession) ||
                failedSession.StallPreviewRevision != failedRevision || failedSession.IsRunning || !ReferenceEquals(failedSession.BoundPanel, CapturePanel)) return;

            ReleaseRemoteInput();
            VM.DisposeCaptureSession(_channelId, failedSession);
            _session = null;
            ShowStatus($"画面已停止：{reason}\n正在等待重新捕获。");
        })) FailureLog.Write("mstscax-capture.enqueue-view-fault", correlation: failedChannel);
    }

    // 多画面格子显示连接占位时隐藏状态文字，保留状态面板对捕获和 FPS 的原有控制。
    internal void SetStatusTextVisible(bool visible)
        => StatusText.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    private void ShowStatus(string text)
    {
        StatusText.Text = text;
        StatusPanel.Visibility = Visibility.Visible;
        StopFpsTimer();
    }

    private void HideStatus()
    {
        StatusPanel.Visibility = Visibility.Collapsed;
        UpdateFpsTimer();
    }

    private void OnFpsSettingChanged()
    {
        if (IsLoaded) UpdateFpsTimer();
    }

    private void UpdateFpsTimer()
    {
        if (!IsLoaded || !VM.EmbeddedRdpFpsEnabled || StatusPanel.Visibility == Visibility.Visible
            || _session is not { IsRunning: true } session || !ReferenceEquals(session.BoundPanel, CapturePanel))
        {
            StopFpsTimer();
            return;
        }

        FpsOverlay.Sample(Environment.TickCount64, (ulong)session.PresentedFrames);
        UpdateFpsOverlayPosition();
        if (_fpsTimer is null)
        {
            _fpsTimer = DispatcherQueue.CreateTimer();
            _fpsTimer.Interval = TimeSpan.FromSeconds(1);
            _fpsTimer.Tick += (_, _) => UpdateFpsTimer();
            _fpsTimer.Start();
        }

    }

    private void UpdateFpsOverlayPosition() =>
        FpsOverlay.UpdatePosition(ActualWidth, ActualHeight, CapturePanel.ActualWidth, CapturePanel.ActualHeight);

    private void StopFpsTimer()
    {
        _fpsTimer?.Stop();
        _fpsTimer = null;
        FpsOverlay.Reset();
    }

    private void OnFramePresented()
    {
        if (_attached && ReferenceEquals(_session?.BoundPanel, CapturePanel)) HideStatus();
    }

    internal void ReleaseRemoteInput()
    {
        var session = _session;
        var failed = 0;
        foreach (var button in _pressedButtons)
        {
            try
            {
                if (session?.SendPointer("up", button, _lastPointerPosition.X, _lastPointerPosition.Y, 0, null) != true) failed++;
            }
            catch (Exception error)
            {
                failed++;
                FailureLog.Write("mstscax-input.release-pointer", error, _channelId);
            }
        }
        _pressedButtons.Clear();
        _capturedPointerId = null;
        try { ReleasePointerCaptures(); }
        catch (Exception error) { FailureLog.Write("mstscax-input.release-pointer-capture", error, _channelId); }

        foreach (var (keyId, vk) in _pressedKeys)
        {
            try { if (session?.SendKey(vk, Math.Max(0, keyId), down: false, modifiers: 0, null) != true) failed++; }
            catch (Exception error)
            {
                failed++;
                FailureLog.Write("mstscax-input.release-key", error, _channelId);
            }
        }
        if (failed != 0) FailureLog.Write("mstscax-input.release-incomplete", correlation: _channelId, observations: failed);
        _pressedKeys.Clear();
    }

    // ---------------- 输入转发 ----------------

    /// <summary>XAML 上的指针坐标 → 捕获画面内的归一化坐标（0..1）。</summary>
    private bool TryGetNormalized(PointerRoutedEventArgs e, bool clamp, out double x, out double y)
    {
        x = y = 0;
        if (CapturePanel.ActualWidth <= 0 || CapturePanel.ActualHeight <= 0) return false;

        // 直接用面板坐标，WinUI 会把 Viewbox 的缩放与留边反算进去。
        var point = e.GetCurrentPoint(CapturePanel).Position;
        x = point.X / CapturePanel.ActualWidth;
        y = point.Y / CapturePanel.ActualHeight;
        if (!double.IsFinite(x) || !double.IsFinite(y)) return false;
        if (!clamp && (x < 0 || x > 1 || y < 0 || y > 1)) return false;
        x = Math.Clamp(x, 0, 1);
        y = Math.Clamp(y, 0, 1);
        return true;
    }

    internal bool FullScreenInput { get; set; }

    private readonly SurfaceFrameSubscription _frames = new();

    internal bool InputAllowed
    {
        get
        {
            var ownsPanel = _attached && _session is { IsRunning: true } && ReferenceEquals(_session.BoundPanel, CapturePanel);
            if (ownsPanel && VM.AutomationBlocksManual(_channelId)) return false;
            var checkLocks = ownsPanel && !FullScreenInput;
            return SurfaceInputPolicy.Capture(ownsPanel, MstscaxVisibilityGate.IsSuspended, FullScreenInput,
                checkLocks && VM.IsMstscaxInputLocked(_channelId), checkLocks && VM.IsMstscaxLayoutLocked(_channelId));
        }
    }

    internal bool ForwardFullScreenKey(ulong virtualKey, ushort scanCode, bool extended, bool down)
    {
        if (!InputAllowed || _session is not { } session) return false;
        var (mappedScan, mappedExtended) = Yomori.Models.RdpInputMapper.MapKey(scanCode, extended, virtualKey);
        if (mappedScan == 0) return false;
        var scan = mappedExtended ? mappedScan | 0xE000 : mappedScan;
        var vk = (int)virtualKey;
        if (!down && !_pressedKeys.ContainsKey(scan)) return false;
        if (!session.SendKey(vk, scan, down, modifiers: 0, down ? VM.AppendLog : null)) return false;
        if (down) _pressedKeys[scan] = vk;
        else _pressedKeys.Remove(scan);
        return true;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!InputAllowed || _session is null ||
            (_capturedPointerId is { } id && id != e.Pointer.PointerId) ||
            !TryGetNormalized(e, false, out var x, out var y)) return;

        var button = e.GetCurrentPoint(CapturePanel).Properties.PointerUpdateKind switch
        {
            Microsoft.UI.Input.PointerUpdateKind.RightButtonPressed => "right",
            Microsoft.UI.Input.PointerUpdateKind.MiddleButtonPressed => "middle",
            Microsoft.UI.Input.PointerUpdateKind.LeftButtonPressed => "left",
            _ => null,
        };
        if (button is null || _pressedButtons.Contains(button)) return;

        Focus(FocusState.Pointer);
        if (_capturedPointerId is null)
        {
            if (!CapturePointer(e.Pointer)) return;
            _capturedPointerId = e.Pointer.PointerId;
        }

        _lastPointerPosition = new Point(x, y);
        if (_session.SendPointer("down", button, x, y, 0, VM.AppendLog)) _pressedButtons.Add(button);
        else if (_pressedButtons.Count == 0) ReleaseRemoteInput();
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!InputAllowed || _session is null || (_capturedPointerId is { } id && id != e.Pointer.PointerId) ||
            !TryGetNormalized(e, _capturedPointerId.HasValue, out var x, out var y)) return;

        _lastPointerPosition = new Point(x, y);
        _session.SendPointer("move", null, x, y, 0, null);
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_session is null || _capturedPointerId != e.Pointer.PointerId) return;
        var button = e.GetCurrentPoint(CapturePanel).Properties.PointerUpdateKind switch
        {
            Microsoft.UI.Input.PointerUpdateKind.RightButtonReleased => "right",
            Microsoft.UI.Input.PointerUpdateKind.MiddleButtonReleased => "middle",
            Microsoft.UI.Input.PointerUpdateKind.LeftButtonReleased => "left",
            _ => null,
        };
        if (button is null || !_pressedButtons.Remove(button)) return;

        if (TryGetNormalized(e, true, out var x, out var y)) _lastPointerPosition = new Point(x, y);
        _session.SendPointer("up", button, _lastPointerPosition.X, _lastPointerPosition.Y, 0, VM.AppendLog);
        if (_pressedButtons.Count == 0)
        {
            _capturedPointerId = null;
            ReleasePointerCapture(e.Pointer);
        }
        e.Handled = true;
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_capturedPointerId == e.Pointer.PointerId) ReleaseRemoteInput();
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!InputAllowed || _session is null || !TryGetNormalized(e, false, out var x, out var y)) return;

        _session.SendPointer("wheel", null, x, y, e.GetCurrentPoint(CapturePanel).Properties.MouseWheelDelta, null);
        e.Handled = true;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.F8 && Yomori.Services.CodexObservationGuard.StopAutomation()) { e.Handled = true; return; }
        if (e.Key == VirtualKey.F11 && FullScreenToggleRequested is { } toggle)
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) toggle(this, EventArgs.Empty);
            return;
        }
        if (e.Key == VirtualKey.F9 && RelativeMouseToggleRequested is { } relToggle)
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) relToggle(this, EventArgs.Empty);
            return;
        }

        if (!InputAllowed || _session is null || !TryMapKey(e.Key, out var vk)) return;
        var scan = GetScanCode(e);
        var keyId = scan == 0 ? -vk : scan;
        if (_session.SendKey(vk, scan, down: true, modifiers: 0, VM.AppendLog)) _pressedKeys[keyId] = vk;
        e.Handled = true;
    }

    private void OnKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (_session is null || !TryMapKey(e.Key, out var vk)) return;
        var scan = GetScanCode(e);
        if (!_pressedKeys.Remove(scan == 0 ? -vk : scan)) return;
        _session.SendKey(vk, scan, down: false, modifiers: 0, null);
        e.Handled = true;
    }

    private static int GetScanCode(KeyRoutedEventArgs e)
    {
        var scan = (int)e.KeyStatus.ScanCode & 0xFF;
        return scan != 0 && e.KeyStatus.IsExtendedKey ? scan | 0xE000 : scan;
    }

    /// <summary>
    /// WinRT 虚拟键 → Win32 虚拟键码。
    ///
    /// <para>WinRT 的 <see cref="VirtualKey"/> 数值与 Win32 VK 大部分相同，例外是字母/数字
    /// （WinRT 用字符码，Win32 用大写 ASCII，其实也相同）与几个系统键；这里只做必要的显式映射。</para>
    /// </summary>
    private static bool TryMapKey(VirtualKey key, out int vk)
    {
        vk = key switch
        {
            VirtualKey.None => 0,
            VirtualKey.LeftButton or VirtualKey.RightButton or VirtualKey.MiddleButton => 0,
            _ => (int)key,
        };

        return vk > 0;
    }
}
