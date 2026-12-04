// -*- coding: utf-8 -*-
using System;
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
/// <para><b>不负责连接</b>：连接、锁定、断开仍由页面通过 <c>MainViewModel</c> 驱动，
/// 与原生 mstscax 完全共用一套生命周期 —— 两种方式只差呈现与输入投递。</para>
///
/// <para><b>⚠️ 未验证项</b>：真实 RDP 会话上的鼠标抓取、松键、滚轮与组合键尚未实测
/// （见计划书 §5）。视图里所有输入转发都用 <c>_attached</c> 关住，未挂通道时是纯空操作。</para>
/// </summary>
public sealed partial class MstscaxCaptureView : UserControl
{
    private string _channelId = string.Empty;
    private MstscaxCaptureSession? _session;
    private bool _attached;

    /// <summary>本轮连续自动重绑次数（成功后清零）。防止源窗口已销毁时每秒重试刷屏。</summary>
    private int _bindAttempts;

    private const int MaxBindAttempts = 5;

    public MstscaxCaptureView()
    {
        InitializeComponent();

        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCanceled += OnPointerCanceled;
        PointerCaptureLost += OnPointerCanceled;
        PointerWheelChanged += OnPointerWheelChanged;
        KeyDown += OnKeyDown;
        KeyUp += OnKeyUp;

        // OnNavigatedTo 可能早于 SwapChainPanel 真正挂上视觉树；那时 SetSwapChain 会失败。
        // 加载完成后再补一次绑定：先把状态复位再 Attach，走的是同一条重建路径。
        Loaded += (_, _) =>
        {
            if (!_attached || _session is null)
            {
                return;
            }

            if (_session.IsRunning)
            {
                return;
            }

            var channelId = _channelId;
            Detach();
            Attach(channelId);
        };
    }

    /// <summary>本视图当前展示的通道（空串 = 未占用）。</summary>
    public string ChannelId => _channelId;

    private static MainViewModel VM => App.ViewModel;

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

        // 同一条通道重复 Attach（切页回来 / 1Hz 重排）时短路，但没有活跃会话要重试：
        // 首次 Attach 往往发生在「还没点连接」的时候，短路过早会把状态永久钉在等待文案上。
        if (_attached && string.Equals(_channelId, channelId, StringComparison.OrdinalIgnoreCase) && _session is not null)
        {
            return;
        }

        if (_attached && !string.Equals(_channelId, channelId, StringComparison.OrdinalIgnoreCase))
        {
            Detach();
        }

        _channelId = channelId;
        _attached = true;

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

        if (_bindAttempts >= MaxBindAttempts)
        {
            // 已经连续失败多次：别再自动重试，改成明确的人工入口（重新连接会重建宿主）。
            ShowStatus("纹理画面连续启动失败。请点上面的「连接本通道」重新建立连接；原因见运行日志。");
            return;
        }

        _bindAttempts++;

        if (session.Bind(CapturePanel))
        {
            _bindAttempts = 0;
            HideStatus();
        }
        else
        {
            ShowStatus(session.LastError.Length > 0
                ? $"纹理画面不可用：{session.LastError}"
                : "纹理画面启动失败（原因见运行日志）。");
        }
    }

    /// <summary>解绑并停止呈现（连接保留）。</summary>
    public void Detach()
    {
        if (_session is not null)
        {
            _session.Faulted -= OnSessionFaulted;
            try { _session.Unbind(CapturePanel); } catch { }
            _session = null;
        }

        _attached = false;
        _channelId = string.Empty;
        _bindAttempts = 0;
    }

    /// <summary>宿主重启 / 换了捕获窗口后，让会话改抓新句柄。</summary>
    public void Retarget(IntPtr captureHwnd)
    {
        if (_session is null || captureHwnd == IntPtr.Zero) return;
        _session.RetargetWindow(captureHwnd);
        if (_session.IsRunning) { HideStatus(); }
    }

    private void OnSessionFaulted(string reason)
    {
        // 事件可能来自捕获线程 / 宿主读线程：必须回 UI 线程再碰 XAML
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_attached) return;

            // 把这条会话从 VM 里丢掉并置空本视图的引用：状态提示照常显示，
            // 下一次布局刷新（1 Hz）会重新 Attach 并对**同一个宿主窗口**重建捕获 ——
            // 这就是「捕获失败后的重试入口」，不需要用户去点断开再连接。
            VM.DisposeCaptureSession(_channelId);
            _session = null;
            ShowStatus($"画面已停止：{reason}\n正在等待重连（1 秒后自动重试捕获）。");
        });
    }

    private void ShowStatus(string text)
    {
        StatusText.Text = text;
        StatusPanel.Visibility = Visibility.Visible;
    }

    private void HideStatus() => StatusPanel.Visibility = Visibility.Collapsed;

    // ---------------- 输入转发 ----------------

    /// <summary>XAML 上的指针坐标 → 捕获画面内的归一化坐标（0..1）。</summary>
    private bool TryGetNormalized(Point point, out double x, out double y)
    {
        x = 0;
        y = 0;
        var width = Root.ActualWidth;
        var height = Root.ActualHeight;
        if (width <= 0 || height <= 0) return false;

        // Viewbox 是等比内缩的：把黑边去掉再归一化，否则坐标会整体偏移。
        var sourceWidth = CapturePanel.Width > 0 ? CapturePanel.Width : 16.0;
        var sourceHeight = CapturePanel.Height > 0 ? CapturePanel.Height : 9.0;
        var scale = Math.Min(width / sourceWidth, height / sourceHeight);
        var displayWidth = sourceWidth * scale;
        var displayHeight = sourceHeight * scale;
        var offsetX = (width - displayWidth) / 2;
        var offsetY = (height - displayHeight) / 2;

        if (point.X < offsetX || point.Y < offsetY ||
            point.X > offsetX + displayWidth || point.Y > offsetY + displayHeight)
        {
            return false;
        }

        x = (point.X - offsetX) / displayWidth;
        y = (point.Y - offsetY) / displayHeight;
        return true;
    }

    /// <summary>这一路此刻是否允许把输入送进远端（未挂通道 / 用户锁定 → 不转发）。</summary>
    private bool InputAllowed
        => _attached && _session is not null && !VM.IsMstscaxInputLocked(_channelId);

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!InputAllowed || _session is null) return;

        // 键盘要往这里送，必须先拿到焦点；纹理是 XAML 元素，可以正常抢焦点。
        Focus(FocusState.Pointer);

        var point = e.GetCurrentPoint(Root);
        if (!TryGetNormalized(point.Position, out var x, out var y)) return;

        var button = point.Properties.IsRightButtonPressed ? "right"
            : point.Properties.IsMiddleButtonPressed ? "middle"
            : "left";

        CapturePointer(e.Pointer);
        _session.SendPointer("down", button, x, y, 0, VM.AppendLog);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!InputAllowed || _session is null) return;

        var point = e.GetCurrentPoint(Root);
        if (!TryGetNormalized(point.Position, out var x, out var y)) return;

        _session.SendPointer("move", null, x, y, 0, null);
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!InputAllowed || _session is null) return;

        var point = e.GetCurrentPoint(Root);
        if (!TryGetNormalized(point.Position, out var x, out var y)) return;

        // 松键必须按「之前按下的是哪个键」发，不然远端会卡住一个按钮。
        var button = point.Properties.IsRightButtonPressed ? "right"
            : point.Properties.IsMiddleButtonPressed ? "middle"
            : "left";

        _session.SendPointer("up", button, x, y, 0, VM.AppendLog);
        ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_attached || _session is null) return;

        // 指针被系统抢走（切换窗口 / 触控取消）：把三个键都抬起，别在远端留下按下的状态。
        var point = e.GetCurrentPoint(Root);
        TryGetNormalized(point.Position, out var x, out var y);
        _session.SendPointer("up", "left", x, y, 0, null);
        _session.SendPointer("up", "right", x, y, 0, null);
        _session.SendPointer("up", "middle", x, y, 0, null);
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!InputAllowed || _session is null) return;

        var point = e.GetCurrentPoint(Root);
        if (!TryGetNormalized(point.Position, out var x, out var y)) return;

        _session.SendPointer("wheel", null, x, y, point.Properties.MouseWheelDelta, null);
        e.Handled = true;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!InputAllowed || _session is null) return;
        if (TryMapKey(e.Key, out var vk))
        {
            _session.SendKey(vk, 0, down: true, modifiers: 0, VM.AppendLog);
            e.Handled = true;
        }
    }

    private void OnKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (!InputAllowed || _session is null) return;
        if (TryMapKey(e.Key, out var vk))
        {
            _session.SendKey(vk, 0, down: false, modifiers: 0, null);
            e.Handled = true;
        }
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
