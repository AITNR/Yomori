// -*- coding: utf-8 -*-
using System;
using System.IO;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

/// <summary>
/// 「多画面同屏」里的一格画面（M6）：通道名 + 状态 + 一块 <see cref="RdpView"/> + 无画面时的占位。
///
/// 通道页按「单画面 / 多画面」摆 1 格或最多 2×2 格，每格各挂自己那条通道的内嵌连接。
/// 之所以一通道一连接：原生侧一个 client 同一时刻只能挂一个渲染视图，
/// 让两条通道共用一个 client 会互相打断画面。
/// </summary>
public sealed partial class RdpSurfaceCell : UserControl
{
    /// <summary>槽位交换把手是否启用（窄窗 &lt;720px 时禁用）。</summary>
    private bool _swapEnabled = true;
    private bool _swapHover;
    private bool _swapFocused;
    private bool _swapDragging;

    /// <summary>供页面订阅的槽位交换指针事件（把手在本控件内）。</summary>
    public event EventHandler<PointerRoutedEventArgs>? SwapGripPressed;
    public event EventHandler<PointerRoutedEventArgs>? SwapGripMoved;
    public event EventHandler<PointerRoutedEventArgs>? SwapGripReleased;
    public event EventHandler<PointerRoutedEventArgs>? SwapGripCanceled;

    /// <summary>
    /// 「点我变大画面」被触发（只在主画面布局的缩略画面上挂）。
    /// 参数是本格通道 ID。
    /// </summary>
    public event EventHandler<string>? PromoteRequested;

    private bool _isPromoteTarget;

    /// <summary>
    /// 本格是否作为「点我变大画面」的目标。
    /// 页面只在主画面布局、且本格是缩略画面时置 true。
    /// </summary>
    public bool IsPromoteTarget
    {
        get => _isPromoteTarget;
        set
        {
            if (_isPromoteTarget == value)
            {
                return;
            }

            _isPromoteTarget = value;

            // 顶条上的「设为主画面」按钮：纯 XAML 区，mstscax 的原生宿主盖不到这里，
            // 所以它是连接画面后唯一可靠的切主入口。
            PromoteButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;

            // 缩略格同时切紧凑顶条 —— 右栏只有窗口宽度的 ~28%（约 300px），
            // 四颗 34px 按钮 + 间距就吃掉 154px，再塞「主画面」按钮标题会被挤成 0 宽。
            // 收掉的两颗都是缩略格里本来就点不动的：「弹出窗口」在多画面里被禁用、
            // 「锁定」在这里没有意义（输入已被布局强制锁住）。
            ApplyCompactChrome(value);

            UpdatePromoteHitLayer();
        }
    }

    /// <summary>
    /// 紧凑顶条（缩略格）：收起「弹出窗口」和「锁定」。
    ///
    /// <para>右栏只有 ~250px，四颗 34px 按钮 + 间距就吃掉 154px，再加「主画面」按钮
    /// 标题会被挤成 0 宽。收掉的两颗在缩略格里都不成立：弹出窗口这点宽度弹出去没意义，
    /// 锁定则被布局强制锁盖住了（点了看不到任何变化）。</para>
    ///
    /// <para><b>静音和断开必须留</b>：缩略格也可能在出声、也可能是要单独断掉的那一路，
    /// 逼用户先切主再操作没道理。</para>
    /// </summary>
    private void ApplyCompactChrome(bool compact)
    {
        _compactChrome = compact;
        var chrome = compact ? Visibility.Collapsed : Visibility.Visible;
        PopOutButton.Visibility = chrome;
        RelativeMouseButton.Visibility = chrome;
        LockButton.Visibility = ShowFullScreenButton ? Visibility.Visible : chrome;

        // 紧凑态会改变状态文字的写法（缩略格只留连接状态，丢掉了「· 代理离线」）。
        // 重排时 SetLayoutInputLocked 先跑、IsPromoteTarget 后跑，不在这里补一笔，
        // 顶条就会带着上一拍的长文案停到下一次 1Hz 刷新。
        if (_stateTextBase.Length > 0)
        {
            StateText.Text = ComposeStateText(_stateTextBase);
        }
    }

    /// <summary>本格是否处于紧凑顶条（缩略格）。</summary>
    private bool _compactChrome;

    /// <summary>
    /// 顶条状态文字：缩略格只用前半段（连接状态），丢掉「· 代理在线/离线」。
    ///
    /// <para><b>不再追加「仅主画面可操作」</b>：用户明确说这串字不要了。缩略格点不动
    /// 已经由「主画面」按钮本身 + 无障碍名称表达，多一句话只会把标题挤掉。</para>
    ///
    /// <para>缩略格仍要截掉后缀：右栏约 280px，标题、「主画面」、静音、断开摆完只剩 ~70px，
    /// 「未连接 · 代理离线」放不下，留着会把前半段（真正要看的状态）也一起裁掉。</para>
    /// </summary>
    private string ComposeStateText(string baseText)
    {
        _stateTextBase = baseText;

        if (!_compactChrome)
        {
            return RelativeMouseController.Instance.IsActiveFor(_channelId)
                ? $"{baseText} · 相对鼠标(F9退)"
                : baseText;
        }

        var sep = baseText.IndexOf(" · ", StringComparison.Ordinal);
        return sep > 0 ? baseText[..sep] : baseText;
    }

    /// <summary>上一次算状态文字用的基础文案（紧凑态切换时要重算）。</summary>
    private string _stateTextBase = string.Empty;

    /// <summary>
    /// 铺满画面区的透明命中层只在 **FreeRDP** 下有意义。
    ///
    /// <para>mstscax 的画面是另一个进程的原生 HWND，恒在 XAML 之上 ——
    /// 这层 Border 再透明也收不到鼠标，点击全被原生窗口吃掉。
    /// 「没有画面时能切、连上画面就切不动」就是这个原因。</para>
    /// </summary>
    private void UpdatePromoteHitLayer()
    {
        var active = _isPromoteTarget && !_mstscaxMode;
        PromoteHitLayer.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        PromoteHitLayer.IsHitTestVisible = active;
    }

    private void OnPromoteLayerTapped(object sender, TappedRoutedEventArgs e)
    {
        if (!_isPromoteTarget || _channelId.Length == 0)
        {
            return;
        }

        e.Handled = true;
        PromoteRequested?.Invoke(this, _channelId);
    }

    /// <summary>
    /// 双击也算一次切主。
    /// <para>用独立处理器而不是复用 Tapped：两者的事件参数类型不同
    /// （<see cref="DoubleTappedRoutedEventArgs"/> vs <see cref="TappedRoutedEventArgs"/>），
    /// 复用会报 CS0123「没有与委托匹配的重载」。</para>
    /// </summary>
    private void OnPromoteLayerDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (!_isPromoteTarget || _channelId.Length == 0)
        {
            return;
        }

        e.Handled = true;
        PromoteRequested?.Invoke(this, _channelId);
    }

    /// <summary>
    /// 顶条上的「设为主画面」。
    ///
    /// <para>与画面区的命中层走同一个事件：页面只认通道 id，不关心是谁触发的。
    /// 这个按钮的存在理由见 <see cref="UpdatePromoteHitLayer"/> —— 原生宿主挡住了画面区。</para>
    /// </summary>
    private void OnPromoteButtonClicked(object sender, RoutedEventArgs e)
    {
        if (_channelId.Length == 0)
        {
            return;
        }

        PromoteRequested?.Invoke(this, _channelId);
    }

    /// <summary>页面用这个引用做 CapturePointer / TabIndex。</summary>
    public FrameworkElement SwapGrip => SwapGripHost;

    /// <summary>当前是否允许槽位交换（窄窗 &lt;720px 时禁用）。</summary>
    public bool SwapEnabled => _swapEnabled;
    private RdpEmbeddedClient? _client;
    private string _channelId = string.Empty;

    /// <summary>本格是否显示 mstscax 后端（画面是原生 HWND，顶条改由页面驱动）。</summary>
    private bool _mstscaxMode;

    /// <summary>本格是否显示 mstscax 纹理后端（画面是 XAML SwapChainPanel）。</summary>
    private bool _mstscaxCaptureMode;

    // 上一次设置过的 tooltip 文案。1Hz 刷新每秒都会走一遍 UpdateChrome，
    // 而 ToolTipService.SetToolTip 每次都会重建 ToolTip 对象；指针恰好停在该按钮上时，
    // 工具提示管理器会在重建过程中访问元素的子树 —— 栈上就是这样崩的：
    //   SetToolTip → Microsoft.UI.Xaml → AccessViolationException
    // （2026-10-27 21:47，RdpChannelPage 的 1Hz 定时器 → RefreshSurface → UpdateChrome）
    // 文案没变就不要再设，既省掉每秒几次的对象重建，也避开那条路径。
    private string? _muteTip;
    private string? _relativeMouseTip;
    private string? _lockTip;
    private string? _fullScreenTip;

    /// <summary>只在文案变化时才设 tooltip（见字段注释）。</summary>
    private static void SetTipIfChanged(ref string? cache, DependencyObject target, string text)
    {
        if (string.Equals(cache, text, StringComparison.Ordinal))
        {
            return;
        }

        cache = text;
        ToolTipService.SetToolTip(target, text);
    }

    public RdpSurfaceCell()
    {
        InitializeComponent();
        // SurfaceView 已通过 Margin="1,44,1,1" 避让 TopBar，不再与顶条重叠，
        // FPS 浮层无需额外下推 TopBar.Height。
        SurfaceView.FpsOverlayTopInset = 0;

        // 画面上的 F11 全屏请求 —— 带上本格通道 id，页面才知道该全屏哪一路
        SurfaceView.FullScreenToggleRequested += (_, _) => FullScreenRequested?.Invoke(this, _channelId);
        SurfaceView.RelativeMouseToggleRequested += (_, _) => ToggleRelativeMouse();
        MstscaxCaptureSurface.RelativeMouseToggleRequested += (_, _) => ToggleRelativeMouse();

        // 锁定状态由画面控件自己维护（它才知道有没有卡住的键要放）；
        // 这里只需要跟着刷新按钮文案。
        SurfaceView.InputLockChanged += (_, locked) =>
        {
            ApplyLockChrome(locked);
            ApplyRelativeMouseChrome(IsSurfaceConnectedForRelativeMouse());
        };

        Loaded += (_, _) => RelativeMouseController.Instance.ActiveChannelChanged += OnRelativeMouseStateChanged;
        Unloaded += (_, _) =>
        {
            RelativeMouseController.Instance.ActiveChannelChanged -= OnRelativeMouseStateChanged;
            RelativeMouseController.Instance.ExitIfChannel(_channelId, null);
        };
    }

    // ---------------- M3：槽位交换把手 ----------------

    public void SetSwapEnabled(bool enabled)
    {
        _swapEnabled = enabled;
        if (!enabled)
        {
            _swapHover = false;
            _swapFocused = false;
            _swapDragging = false;
        }
        UpdateSwapGrip();
    }

    public void SetSwapGripDragging(bool dragging)
    {
        _swapDragging = dragging;
        UpdateSwapGrip();
    }

    public void SetSwapPlaceholder(bool visible) => SwapPlaceholder.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    public void SetSwapCursor(bool noDrop)
    {
        if (SwapGripHost is SwapGripThumb thumb)
        {
            thumb.SetNoDrop(noDrop);
        }
    }

    public void SetOsdTabIndices(int start)
    {
        PromoteButton.TabIndex = start;
        PopOutButton.TabIndex = start + 1;
        MuteButton.TabIndex = start + 2;
        RelativeMouseButton.TabIndex = start + 3;
        LockButton.TabIndex = start + 4;
        FullScreenButton.TabIndex = start + 5;
        DisconnectButton.TabIndex = start + 6;
        SwapGripHost.TabIndex = start + 7;
    }

    private void UpdateSwapGrip()
    {
        SwapGripHost.Visibility = _swapEnabled && (_swapHover || _swapFocused || _swapDragging)
            ? Visibility.Visible
            : Visibility.Collapsed;
        Grid? dots = null;
        for (var i = 0; i < SwapGripHost.Children.Count; i++)
        {
            if (SwapGripHost.Children[i] is Grid grid)
            {
                dots = grid;
                break;
            }
        }

        if (dots is not null)
        {
            var brush = (Brush)Application.Current.Resources[
                _swapDragging || _swapHover || _swapFocused ? "YomoriTextSecondaryBrush" : "YomoriTextTertiaryBrush"];
            foreach (var child in dots.Children)
            {
                if (child is Rectangle dot)
                {
                    dot.Fill = brush;
                }
            }
        }
    }

    private void OnTitleAreaPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _swapHover = true;
        UpdateSwapGrip();
    }

    private void OnTitleAreaPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_swapDragging)
        {
            _swapHover = false;
            UpdateSwapGrip();
        }
    }

    private void OnSwapGripGotFocus(object sender, RoutedEventArgs e)
    {
        _swapFocused = true;
        UpdateSwapGrip();
    }

    private void OnSwapGripLostFocus(object sender, RoutedEventArgs e)
    {
        _swapFocused = false;
        UpdateSwapGrip();
    }

    private void OnSwapGripPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_swapEnabled)
        {
            return;
        }
        SwapGripPressed?.Invoke(this, e);
    }

    private void OnSwapGripPointerMoved(object sender, PointerRoutedEventArgs e)
        => SwapGripMoved?.Invoke(this, e);

    private void OnSwapGripPointerReleased(object sender, PointerRoutedEventArgs e)
        => SwapGripReleased?.Invoke(this, e);

    private void OnSwapGripPointerCanceled(object sender, PointerRoutedEventArgs e)
        => SwapGripCanceled?.Invoke(this, e);

    /// <summary>本格对应的通道 id（空串 = 尚未分配）。</summary>
    public string ChannelId => _channelId;

    /// <summary>本格的画面控件（全屏协调器要用它当宿主）。</summary>
    public RdpView View => SurfaceView;

    /// <summary>本格当前挂着的连接；null = 无画面。</summary>
    public RdpEmbeddedClient? CurrentClient => _client;

    /// <summary>「弹出独立窗口」被点击。</summary>
    public event EventHandler<string>? PopOutRequested;

    /// <summary>mstscax 模式下「锁定」被点击（由页面把锁定转给该通道的宿主窗口）。</summary>
    public event EventHandler<string>? MstscaxLockRequested;

    /// <summary>mstscax 模式的画面锚点：页面把原生宿主摆到这块矩形上。</summary>
    public FrameworkElement MstscaxHostTarget => MstscaxAnchor;

    /// <summary>本格此刻是否 mstscax 原生子窗口后端。</summary>
    public bool IsMstscaxMode => _mstscaxMode;

    /// <summary>本格此刻是否 mstscax 纹理后端。</summary>
    public bool IsMstscaxCaptureMode => _mstscaxCaptureMode;

    /// <summary>本格此刻是否是任何一种 mstscax 后端（原生 / 纹理）。</summary>
    public bool IsMstscaxFamily => _mstscaxMode || _mstscaxCaptureMode;

    /// <summary>纹理视图（多画面页在切格 / 退出时用它解绑）。</summary>
    public MstscaxCaptureView CaptureView => MstscaxCaptureSurface;

    /// <summary>
    /// 切换画面后端：mstscax 用原生锚点，FreeRDP 用 <see cref="RdpView"/>。
    ///
    /// <para>mstscax 模式隐藏静音按钮 —— 那是进程级音频会话，做不到按通道静音，
    /// 摆在那儿只会误导。</para>
    /// </summary>
    public void SetMstscaxMode(bool on) => SetMstscaxMode(on, capture: false);

    /// <summary>
    /// 切换画面后端：<paramref name="capture"/> = true 时用纹理视图（mstscax_capture），
    /// 否则用原生 HWND 锚点（mstscax）。
    ///
    /// <para>两种 mstscax 互斥：切过去之前先解绑另一种，避免原生窗口和纹理同时挂在一路会话上。</para>
    /// </summary>
    public void SetMstscaxMode(bool on, bool capture)
    {
        if (_mstscaxMode == on && _mstscaxCaptureMode == (on && capture))
        {
            return;
        }

        if (!on)
        {
            // 离开 mstscax 家族：两种视图都收掉，纹理视图顺手解绑（停捕获、留连接）
            if (_mstscaxCaptureMode)
            {
                MstscaxCaptureSurface.Detach();
            }

            _mstscaxCaptureMode = false;
        }

        _mstscaxMode = on && !capture;
        _mstscaxCaptureMode = on && capture;

        MstscaxAnchor.Visibility = _mstscaxMode ? Visibility.Visible : Visibility.Collapsed;
        MstscaxCaptureSurface.Visibility = _mstscaxCaptureMode ? Visibility.Visible : Visibility.Collapsed;
        SurfaceView.Visibility = on ? Visibility.Collapsed : Visibility.Visible;

        // 命中层能不能接住点击取决于画背后是谁：原生宿主一上来就要收掉。
        UpdatePromoteHitLayer();

        // 布局强制锁要在这里补一刀：页面重排时先调 SetLayoutInputLocked（那时本格
        // 可能还是 FreeRDP 形态，锁只落在 RdpView 上），紧接着才切到 mstscax。
        // 不补的话缩略格的宿主进程根本不知道要收输入 —— 缩略画面照样能操作，正是要修的症状。
        if (on && _layoutInputLocked && _channelId.Length > 0)
        {
            VM.SetMstscaxLayoutLocked(_channelId, true);
        }

        // 反过来：切回 FreeRDP 时要把 mstscax 那本账上的锁清掉。
        // 上面 SetLayoutInputLocked 遇到 mstscax 形态才会写 VM，而这一拍它是先跑的
        // （那时 _mstscaxMode 还是 true），于是字典里会留一条 true；后端再切回 mstscax
        // 时这条陈旧记录会让画面莫名其妙地不能操作。FreeRDP 不认这本账，直接清。
        if (!on && _channelId.Length > 0)
        {
            VM.SetMstscaxLayoutLocked(_channelId, false);
        }

        // 静音两种承载都支持了：mstscax 走宿主进程的 WASAPI 会话，FreeRDP 走 rdpsnd。
        // 以前 mstscax 模式确实做不到（同进程多路共用一个会话），所以这里会藏掉它；
        // 「一通道一进程」之后按 PID 就能单独静音，不再需要隐藏。
        // 缩略格也保留：那一格可能在出声，不该逼用户先切主再静音。
        MuteButton.Visibility = Visibility.Visible;
    }

    /// <summary>淡入过渡的 Storyboard（必须挂字段，局部变量会被 GC，动画就停在中途）。</summary>
    private Storyboard? _freezeTransition;

    /// <summary>
    /// 进入拖动冻结：先显示清晰缓存帧，再让模糊帧淡入盖住它（280ms），
    /// 这样是「画面慢慢模糊」而不是「啪一下变糊」。
    /// </summary>
    public void ShowFreezeTransition(ImageSource sharp, ImageSource blurred)
    {
        _freezeTransition?.Stop();
        _freezeTransition = null;

        SharpFrame.Source = sharp;
        SharpFrame.Opacity = 1;
        SharpFrame.Visibility = Visibility.Visible;

        FreezeFrame.Source = blurred;
        FreezeFrame.Opacity = 0;
        FreezeFrame.Visibility = Visibility.Visible;

        // 锚点保持可见：它是黑底，当 letterbox 背景
        MstscaxAnchor.Visibility = Visibility.Visible;

        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(280)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            // Opacity 是依赖动画，但这里要的是真实观感，允许它走 UI 线程
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(fade, FreezeFrame);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var board = new Storyboard();
        board.Children.Add(fade);
        board.Completed += (_, _) =>
        {
            // 模糊帧已经完全盖住，清晰层可以收了（省一层合成）
            SharpFrame.Visibility = Visibility.Collapsed;
            SharpFrame.Source = null;
        };

        _freezeTransition = board;
        board.Begin();
    }

    /// <summary>
    /// 回到页面时的过渡：铺「清晰 + 模糊」两层，模糊层从 1 淡到 0（800ms），
    /// 露出的就是清晰缓存。与 <see cref="ShowFreezeTransition"/> 方向相反 ——
    /// 那个是「变糊」，这个是「变清楚」。
    /// </summary>
    public void ShowReturnTransition(ImageSource sharp, ImageSource blurred)
    {
        _freezeTransition?.Stop();
        _freezeTransition = null;

        SharpFrame.Source = sharp;
        SharpFrame.Opacity = 1;
        SharpFrame.Visibility = Visibility.Visible;

        FreezeFrame.Source = blurred;
        FreezeFrame.Opacity = 1;
        FreezeFrame.Visibility = Visibility.Visible;

        MstscaxAnchor.Visibility = Visibility.Visible;

        var fade = new DoubleAnimation
        {
            From = 1,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(800)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(fade, FreezeFrame);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var board = new Storyboard();
        board.Children.Add(fade);
        board.Completed += (_, _) => ClearFreezeFrames();

        _freezeTransition = board;
        board.Begin();
    }

    /// <summary>
    /// 换主 / 换布局时进入冻结：**立刻**把已有模糊帧铺满画面区，不播任何过渡。
    ///
    /// <para><b>为什么不复用 <see cref="ShowFreezeTransition"/></b>：那条会先铺清晰帧、
    /// 再用 280ms 把模糊帧淡上来。换主动画本身也只有 280ms，两者叠加会出现
    /// 「画面一边缩放一边变糊」，看起来就是用户说的「画面跟着动画跑」。
    /// 换主的语义是「这一格换位置」，画面本体不需要参与任何渐变 —— 直接用模糊帧定格。</para>
    ///
    /// <para>没有模糊缓存时保持锚点黑底（等价 letterbox），也比跟着动好。</para>
    /// </summary>
    public void ShowBlurFreeze(ImageSource? blurred)
    {
        _freezeTransition?.Stop();
        _freezeTransition = null;

        SharpFrame.Visibility = Visibility.Collapsed;
        SharpFrame.Source = null;
        SharpFrame.Opacity = 1;

        if (blurred is null)
        {
            FreezeFrame.Visibility = Visibility.Collapsed;
            FreezeFrame.Source = null;
            FreezeFrame.Opacity = 0;
        }
        else
        {
            FreezeFrame.Source = blurred;
            FreezeFrame.Opacity = 1;
            FreezeFrame.Visibility = Visibility.Visible;
        }

        if (_mstscaxMode)
        {
            // 锚点保持可见：它是黑底，当 letterbox 背景
            MstscaxAnchor.Visibility = Visibility.Visible;
        }
    }

    /// <summary>只撤两层静态帧（不碰锚点可见性与宿主）。</summary>
    private void ClearFreezeFrames()
    {
        SharpFrame.Visibility = Visibility.Collapsed;
        SharpFrame.Source = null;
        SharpFrame.Opacity = 1;
        FreezeFrame.Visibility = Visibility.Collapsed;
        FreezeFrame.Source = null;
        FreezeFrame.Opacity = 0;
    }

    /// <summary>拖动结束：撤掉两层静态帧，画面交回原生宿主。</summary>
    public void HideFreezeFrame()
    {
        _freezeTransition?.Stop();
        _freezeTransition = null;

        SharpFrame.Visibility = Visibility.Collapsed;
        SharpFrame.Source = null;
        SharpFrame.Opacity = 1;

        FreezeFrame.Visibility = Visibility.Collapsed;
        FreezeFrame.Source = null;
        FreezeFrame.Opacity = 0;

        if (_mstscaxMode)
        {
            MstscaxAnchor.Visibility = Visibility.Visible;
        }
    }

    /// <summary>
    /// mstscax 模式下刷新顶条：状态文字、按钮可用性、锁定强调色。
    /// FreeRDP 那套 <see cref="UpdateChrome"/> 依赖 <c>RdpEmbeddedClient</c>，这里不能用。
    /// </summary>
    public void ApplyMstscaxChrome(bool connected, bool locked, string stateText, bool allowNativeFullScreen = false)
    {
        Placeholder.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        if (IsMstscaxCaptureMode)
        {
            MstscaxCaptureSurface.SetStatusTextVisible(connected);
        }

        StateText.Text = ComposeStateText(stateText);

        // 未连上时必须刷占位文案 —— 不刷就一直是上一次写的旧文案
        // （「当前客户端模式是独立窗口」那种），用户会以为模式没切过来。
        if (!connected)
        {
            RefreshPlaceholderText();
        }

        // 锁按钮保持可用：锁定是「本机输入闸门」的本地偏好，不是操作远端。
        // （缩略格的紧凑顶条会把它整体收起 —— 那里输入本来就被布局强制锁住了，
        //   留着这颗只会挤掉标题。）
        LockButton.IsEnabled = connected;
        DisconnectButton.IsEnabled = connected;
        MuteButton.IsEnabled = connected;

        // 静音状态在这里补一次：以前这个方法只管锁定，静音图标一直停在初值，
        // 换了页面回来就跟配置对不上。
        ApplyMuteChrome(VM.IsSurfaceMuted(_channelId));
        FullScreenButton.IsEnabled = connected && (IsMstscaxCaptureMode || allowNativeFullScreen);
        PopOutButton.IsEnabled = connected && IsMstscaxCaptureMode;
        PopOutButton.Visibility = IsMstscaxCaptureMode || !_compactChrome
            ? Visibility.Visible : Visibility.Collapsed;

        ApplyLockChrome(locked);
        ApplyRelativeMouseChrome(connected);

        // 弹窗过渡的模糊底图跟着一起刷（每次界面刷新都会调到这里）
        UpdateDialogBlur();
    }

    /// <summary>当前铺在画面区的模糊帧；null 表示没有弹窗。</summary>
    private ImageSource? _dialogBlurSource;

    /// <summary>淡入动画必须挂字段：Storyboard 被 GC 后动画会停在半路。</summary>
    private Storyboard? _dialogBlurFade;

    /// <summary>
    /// 弹窗打开期间把缓存里的模糊帧铺到格子画面区，关闭后撤掉。
    ///
    /// <para>用 <c>VM.SurfaceFreezeCache</c> 里 750ms 一拍的模糊帧，不临时抓图。</para>
    /// </summary>
    private void UpdateDialogBlur()
    {
        if (!MstscaxVisibilityGate.IsSuspended)
        {
            if (DialogBlur.Visibility == Visibility.Visible)
            {
                DialogBlur.Visibility = Visibility.Collapsed;
                DialogBlur.Opacity = 0;
                DialogBlur.Source = null;
                _dialogBlurSource = null;
            }

            return;
        }

        if (!VM.SurfaceFreezeCache.TryGetValue(_channelId, out var frames) || frames.Blurred is null)
        {
            return;
        }

        if (ReferenceEquals(_dialogBlurSource, frames.Blurred))
        {
            return;
        }

        _dialogBlurSource = frames.Blurred;
        DialogBlur.Source = frames.Blurred;
        DialogBlur.Visibility = Visibility.Visible;

        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, DialogBlur);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var storyboard = new Storyboard();
        storyboard.Children.Add(fade);
        _dialogBlurFade = storyboard;
        storyboard.Begin();
    }
    /// <summary>全屏被请求（浮层按钮 / F11）。</summary>
    public event EventHandler<string>? FullScreenRequested;

    /// <summary>「断开」被点击。</summary>
    public event EventHandler<string>? DisconnectRequested;

    /// <summary>占位里的「连接到这条通道」被点击。</summary>
    public event EventHandler<string>? ConnectRequested;

    /// <summary>本格是否在画面工具栏显示「全屏」按钮。</summary>
    public bool ShowFullScreenButton
    {
        get => FullScreenButton.Visibility == Visibility.Visible;
        set => FullScreenButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void EnableExternalFullScreen(bool enabled) => FullScreenButton.IsEnabled = enabled;

    /// <summary>全屏状态变化（切图标 + tooltip）。</summary>
    public void SetFullScreenActive(bool active)
    {
        // 图标 = 这条路的当前状态：没全屏显示放大箭头，全屏中显示缩小箭头。
        FullScreenIconEnter.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        FullScreenIconExit.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

        SetTipIfChanged(ref _fullScreenTip, FullScreenButton, active
            ? "退出全屏：回到页面里的这一格（F11 亦可退出）"
            : "全屏显示这一路画面（键盘一并接管；F11 退出）");
    }

    private static MainViewModel VM => App.ViewModel;

    /// <summary>主画面 + 小画面模式下标出主格（Accent 2px 边）。</summary>
    public void SetPrimarySurface(bool primary)
    {
        CellBorder.BorderBrush = primary
            ? (Brush)Application.Current.Resources["YomoriUiAccentBrush"]
            : (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];
        CellBorder.BorderThickness = primary ? new Thickness(2) : new Thickness(1);
    }

    /// <summary>本格当前是否被布局强制锁住输入（缩略画面）。</summary>
    private bool _layoutInputLocked;

    /// <summary>上次把布局锁下发给了哪个通道（格子会换通道，同一格里换人必须重下发）。</summary>
    private string _layoutLockChannelId = string.Empty;

    /// <summary>
    /// 布局强制锁：缩略画面不允许操作 RDP，只有主画面可以。
    ///
    /// <para><b>与用户「锁定」的区别：</b>这里是布局决定的临时状态，
    /// 不写 <c>RdpChannel.InputLocked</c>、不点亮锁图标、不进配置 ——
    /// 否则切回主画面后锁还留着，用户会以为是自己锁的。</para>
    ///
    /// <para>两种后端各走各的闸门：FreeRDP 用 <see cref="RdpView.IsLayoutInputLocked"/>，
    /// mstscax 交给页面下发到宿主进程（那边有真实 HWND，只能在原生侧拦）。</para>
    /// </summary>
    public void SetLayoutInputLocked(bool locked)
    {
        var changed = _layoutInputLocked != locked;
        _layoutInputLocked = locked;

        // 格子跟着通道走：同一格里换成另一条通道时，即使锁定意图没变，
        // 也必须把新通道的门关掉（否则新通道进来就是可操作的），
        // 且要把**上一条**通道的锁解除（否则它会永久锁在字典里）。
        var channelChanged = !string.Equals(_layoutLockChannelId, _channelId, StringComparison.OrdinalIgnoreCase);
        var previousChannel = _layoutLockChannelId;
        _layoutLockChannelId = _channelId;

        // RdpView 的锁不分通道（一个格子一个 RdpView），每次按当前值刷一遍即可。
        SurfaceView.IsLayoutInputLocked = locked;
        if (locked)
        {
            RelativeMouseController.Instance.ExitIfChannel(_channelId, "画格切换为缩略视图，已自动退出相对鼠标模式");
        }

        if (!changed && !channelChanged)
        {
            return;
        }

        // 旧通道要放行：格子换人之后，上一路已经不在缩略位上了。
        if (channelChanged && previousChannel.Length > 0 && IsMstscaxFamily)
        {
            VM.SetMstscaxLayoutLocked(previousChannel, false);
        }

        if (IsMstscaxFamily)
        {
            VM.SetMstscaxLayoutLocked(_channelId, locked);
            return;
        }

        // 顶条状态文字补一句，否则用户点了没反应会以为卡了
        UpdateChrome();
    }

    /// <summary>把本格分配给某条通道（只设身份与标题，不碰画面）。</summary>
    public void Assign(string channelId, string displayName)
    {
        var next = channelId ?? string.Empty;
        if (!string.Equals(_channelId, next, StringComparison.OrdinalIgnoreCase))
        {
            RelativeMouseController.Instance.ExitIfChannel(_channelId, null);
        }
        _channelId = next;
        TitleText.Text = displayName;
        TopBar.Visibility = _channelId.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 挂上 / 解下画面。传 null 表示本格没有画面（占位会显示出来）。
    /// 同一个实例重复调用是空操作 —— 1Hz 刷新不会把画面重挂成闪断。
    /// </summary>
    public void SetClient(RdpEmbeddedClient? client)
    {
        if (ReferenceEquals(_client, client))
        {
            return;
        }

        _client = client;

        if (client is null)
        {
            RelativeMouseController.Instance.ExitIfChannel(_channelId, null);
            SurfaceView.DetachClient();
        }
        else
        {
            SurfaceView.AttachClient(client);
            // 锁定是纯本机输入闸门，连接一建立就按通道配置恢复，避免重连/重启后失效。
            SurfaceView.IsInputLocked = VM.IsSurfaceInputLocked(_channelId);

            // 静音状态按通道记忆，VM 在发起连接时已下发过一次；这里再下发一次是幂等的。
            // 注意会话此刻通常还没 RUNNING：SetMuted 只会记下意图，由客户端在 Connected 补发。
            if (VM.IsSurfaceMuted(_channelId))
            {
                client.SetMuted(true);
            }
        }

        UpdateChrome();
    }

    /// <summary>刷新状态文案与按钮可用性（1Hz 由页面调）。</summary>
    public void UpdateChrome()
    {
        // mstscax 后端的顶条由页面通过 ApplyMstscaxChrome 驱动（没有 RdpEmbeddedClient）
        if (IsMstscaxFamily)
        {
            return;
        }

        var hasClient = _client is not null;

        Placeholder.Visibility = hasClient ? Visibility.Collapsed : Visibility.Visible;
        DisconnectButton.IsEnabled = hasClient;
        PopOutButton.IsEnabled = hasClient;
        FullScreenButton.IsEnabled = hasClient;
        MuteButton.IsEnabled = hasClient;
        LockButton.IsEnabled = hasClient;

        // ⚠️ 顺序要紧：先刷一遍常态配色，再让 Apply*Chrome 各自上生效态。
        //    反过来会把「已静音 / 已锁定」的强调色又刷回灰色。
        ApplyIconButtonChrome();

        // 状态源是通道。全屏期间仍可能改变手动锁，归位时画面闸门也要同步。
        SurfaceView.IsInputLocked = hasClient && VM.IsSurfaceInputLocked(_channelId);
        ApplyLockChrome(SurfaceView.IsInputLocked);
        ApplyMuteChrome(hasClient && VM.IsSurfaceMuted(_channelId));
        ApplyRelativeMouseChrome(hasClient);

        StateText.Text = ComposeStateText(VM.SurfaceStateText(_channelId));

        if (hasClient)
        {
            return;
        }

        RefreshPlaceholderText();
    }

    /// <summary>
    /// 计算并写入占位文案（两种后端共用）。
    ///
    /// <para><b>为什么必须共用</b>：mstscax 那条路径（<see cref="ApplyMstscaxChrome"/>）
    /// 原来只切占位区可见性、不刷文案，于是文案一直是上一拍留下的 ——
    /// 从 mstsc 切到 mstscax 之后，占位区还在念「当前客户端模式是独立窗口」。
    /// 用户看到的「明明选了内嵌控件，它还说是 mstsc」就是这个。</para>
    /// </summary>
    private void RefreshPlaceholderText()
    {
        if (_channelId.Length == 0)
        {
            PlaceholderText.Text = "这一格还没有分配通道。";
        }
        else if (VM.IsSurfacePoppedOut(_channelId))
        {
            PlaceholderText.Text = "这路画面正在独立窗口里显示。\n关掉那个窗口，画面会自动回到这里。";
        }
        else if (!VM.IsEmbeddedMode && !VM.UsesMstscaxMode)
        {
            // 只有真正选「独立窗口（mstsc）」才走这串提示。
            // 原来只判 !IsEmbeddedMode，把 mstscax 也算成了 mstsc。
            PlaceholderText.Text =
                "当前客户端模式是「独立窗口（mstsc）」，画面在系统自带的远程桌面窗口里，应用内不显示。\n" +
                "想在这里看到内嵌画面，请到「设置 → 执行与通知」把连接方式改为「内嵌」。";
        }
        else if (VM.SurfaceEndReason(_channelId) is { Length: > 0 } endReason)
        {
            // 收尾把会话注销 / 断开之后，这里必须说清"为什么没有画面"——
            // 否则与"从来没连过"长得一模一样，用户会以为连接还在。
            PlaceholderText.Text = $"这路画面已经结束：{endReason}。\n点下面的按钮可以重新连接。";
        }
        else
        {
            PlaceholderText.Text = "这条通道还没有画面。\n点下面的按钮建连（开始执行时也会自动连上）。";
        }
    }

    private void OnConnectClicked(object sender, RoutedEventArgs e)
        => ConnectRequested?.Invoke(this, _channelId);

    private void OnPopOutClicked(object sender, RoutedEventArgs e)
        => PopOutRequested?.Invoke(this, _channelId);

    private void OnFullScreenClicked(object sender, RoutedEventArgs e)
        => FullScreenRequested?.Invoke(this, _channelId);

    private void OnDisconnectClicked(object sender, RoutedEventArgs e)
        => DisconnectRequested?.Invoke(this, _channelId);

    /// <summary>
    /// 静音开关。状态写进 VM（按通道记），原生侧同步把 rdpsnd 音量置 0 / 还原。
    /// 本机静音是「本机不放声」，远端会话照常发声 —— 不是把远端也静掉。
    /// </summary>
    private void OnMuteClicked(object sender, RoutedEventArgs e)
    {
        if (_channelId.Length == 0 && _client is null)
        {
            return;
        }

        var next = !VM.IsSurfaceMuted(_channelId);
        VM.SetSurfaceMuted(_channelId, next);
        ApplyMuteChrome(next);
    }

    /// <summary>
    /// 锁定开关：停用鼠标穿透 + 键盘映射（防误触），再点一次解除。
    /// 注意「锁定」按钮本身仍在顶部条上 —— 它不走画面输入隧道，所以锁定后依然点得动。
    /// </summary>
    private void OnLockClicked(object sender, RoutedEventArgs e)
    {
        // mstscax 后端：锁定由页面驱动（宿主窗口 EnableWindow / 纹理视图拒绝转发），这里只抛事件
        if (IsMstscaxFamily)
        {
            MstscaxLockRequested?.Invoke(this, _channelId);
            return;
        }

        // 让画面控件自己切（它会顺手把可能卡住的键/鼠标按钮释放掉）
        SurfaceView.IsInputLocked = !SurfaceView.IsInputLocked;
        VM.SetSurfaceInputLocked(_channelId, SurfaceView.IsInputLocked);
    }

    private void OnRelativeMouseClicked(object sender, RoutedEventArgs e) => ToggleRelativeMouse();

    private void ToggleRelativeMouse()
    {
        if (_channelId.Length == 0 || _layoutInputLocked || !IsSurfaceConnectedForRelativeMouse())
        {
            return;
        }
        if (App.MainWindow is not { } mainWindow)
        {
            return;
        }

        var targetHwnd = mainWindow.NativeHandle;
        RelativeMouseController.Instance.Toggle(
            _channelId,
            targetHwnd,
            DispatcherQueue,
            canStayActive: () => !_layoutInputLocked && _channelId.Length > 0 && IsSurfaceConnectedForRelativeMouse(),
            beforeEnter: () =>
            {
                if (_mstscaxCaptureMode) MstscaxCaptureSurface.ReleaseRemoteInput();
                else if (!_mstscaxMode) SurfaceView.ReleaseStuckButtons();
            },
            onEntered: () =>
            {
                if (_mstscaxCaptureMode) MstscaxCaptureSurface.Focus(FocusState.Programmatic);
                else if (!_mstscaxMode) SurfaceView.Focus(FocusState.Programmatic);
            },
            getClipRect: () => RelativeMouseController.TryGetElementScreenRect(ActiveSurfaceElement(), targetHwnd));
    }

    private FrameworkElement ActiveSurfaceElement() =>
        _mstscaxCaptureMode ? MstscaxCaptureSurface : (_mstscaxMode ? MstscaxAnchor : SurfaceView);

    private bool IsSurfaceConnectedForRelativeMouse()
    {
        if (_channelId.Length == 0) return false;
        if (IsMstscaxFamily) return VM.MstscaxState(_channelId) == MstscaxSurfaceState.Connected;
        return _client is { State: RdpClientState.Connected };
    }

    private void OnRelativeMouseStateChanged(object? sender, string? activeChannel)
    {
        ApplyRelativeMouseChrome(IsSurfaceConnectedForRelativeMouse());
        if (_stateTextBase.Length > 0)
        {
            StateText.Text = ComposeStateText(_stateTextBase);
        }
    }

    private void ApplyRelativeMouseChrome(bool connected)
    {
        var locked = _layoutInputLocked || VM.IsSurfaceInputLocked(_channelId);
        var active = connected && !locked && RelativeMouseController.Instance.IsActiveFor(_channelId);
        var supports = connected && VM.TryGetAgentServer(_channelId) is { IsOnline: true, SupportsRelativeMouse: true };

        RelativeMouseButton.IsEnabled = connected && !locked;
        RelativeMouseButton.Background = active ? AccentTint : null;
        RelativeMouseButton.Foreground = active ? AccentFg : NormalFg;
        RelativeMouseButton.BorderBrush = active ? AccentBorder : null;

        var tip = active
            ? "相对鼠标模式已开启（3D 锁视角）：按 F9 或 Ctrl+Alt 退出，失焦自动解除"
            : (supports
                ? "开启相对鼠标模式（3D 锁视角，F9 切换 / Ctrl+Alt 退出）"
                : $"相对鼠标模式（3D 锁视角）：需通道代理升级至 Rust {AgentSessionServer.MinimumRelativeMouseVersion}+ 并重连");
        SetTipIfChanged(ref _relativeMouseTip, RelativeMouseButton, tip);
    }

    /// <summary>
    /// 按锁定状态切图标（开锁 ↔ 闭锁）并给生效态加淡强调色底。
    /// 不换 AccentButtonStyle：那个样式会把底色和图标一起染成强调色，
    /// 两个图标就分不出"哪个是当前状态"了。这里只换底色 + 图标色，形状自己说话。
    /// </summary>
    private void ApplyLockChrome(bool locked)
    {
        // 图标 = 这把锁现在的状态：没锁时是开着的锁（E785），锁上了就是闭锁（E72E）。
        LockIconUnlocked.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        LockIconPadlock.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;

        // 锁定是「当前生效」的状态，用淡强调色标出来，避免用户忘了自己锁着
        LockButton.Background = locked ? AccentTint : null;
        LockButton.Foreground = locked ? AccentFg : NormalFg;
        LockButton.BorderBrush = locked ? AccentBorder : null;

        // 按钮上没文字了，tooltip 是唯一说明 —— 必须跟着状态走，
        // 否则悬停看到的永远是同一句、不知道现在是锁着还是没锁。
        SetTipIfChanged(ref _lockTip, LockButton, locked
            ? "已锁定：鼠标穿透与键盘映射已停用，点一下解锁"
            : "锁定画面输入：停用鼠标穿透与键盘映射，防止误操作");
    }

    /// <summary>按静音状态切图标（有声 ↔ 静音）并给生效态加淡强调色底。</summary>
    private void ApplyMuteChrome(bool muted)
    {
        MuteIconSound.Visibility = muted ? Visibility.Collapsed : Visibility.Visible;
        MuteIconMuted.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;

        MuteButton.Background = muted ? AccentTint : null;
        MuteButton.Foreground = muted ? AccentFg : NormalFg;
        MuteButton.BorderBrush = muted ? AccentBorder : null;

        SetTipIfChanged(ref _muteTip, MuteButton, muted
            ? "已静音：这台机器不放这条通道的声音（远端照常发声），点一下恢复"
            : "本机静音：远端照常发声，只是这台机器不放这条通道的声音");
    }

    // ---- 图标按钮的配色 ----
    // 常态用「次要文字」色（比纯白/纯黑柔和，在画面上方不抢戏）；
    // 生效态用强调色，让"正在静音 / 正在锁定"一眼可见。
    // 主题画刷取不到时用兜底色（下面的 ARGB 字面量），避免因缺资源整页崩。

    /// <summary>
    /// 顶条上所有图标按钮统一走这套配色。
    /// 五个按钮（弹出/静音/锁定/全屏/断开）逐个手工设过一遍颜色，后来加按钮很容易漏，
    /// 颜色深浅不一 —— 所以统一在这里刷一遍，各 Apply*Chrome 只管自己的「生效态」。
    /// </summary>
    private void ApplyIconButtonChrome()
    {
        // 单态按钮没有生效态，只需要常态前景色（禁用时由 Button 自己变灰）
        foreach (var b in new[] { PopOutButton, DisconnectButton })
        {
            b.Background = null;
            b.BorderBrush = null;
            b.Foreground = NormalFg;
        }

        // 两态按钮的「未生效」那一态也在这里兜住，
        // 这样即使 Apply*Chrome 还没跑过（首帧）颜色也是对的。
        MuteButton.Foreground = NormalFg;
        RelativeMouseButton.Foreground = NormalFg;
        LockButton.Foreground = NormalFg;
        FullScreenButton.Foreground = NormalFg;
    }

    private static Brush NormalFg =>
        ThemeBrush("TextFillColorSecondaryBrush", C(0xB3, 0xB3, 0xB3));

    private static Brush AccentFg =>
        ThemeBrush("AccentTextFillColorPrimaryBrush", C(0x00, 0x78, 0xD4));

    private static Brush AccentTint =>
        ThemeBrush("AccentFillColorSecondaryBrush", C(0x30, 0x78, 0xD4, 0x40));

    private static Brush AccentBorder =>
        ThemeBrush("AccentControlBorderBrush", C(0x00, 0x78, 0xD4, 0x80));

    private static Windows.UI.Color C(byte r, byte g, byte b, byte a = 0xFF)
        => Windows.UI.Color.FromArgb(a, r, g, b);

    /// <summary>取主题画刷；取不到就用兜底色（避免因缺资源整页崩）。</summary>
    private static Brush ThemeBrush(string key, Windows.UI.Color fallback)
    {
        if (Application.Current.Resources.TryGetValue(key, out var v) && v is Brush b)
        {
            return b;
        }
        return new SolidColorBrush(fallback);
    }
}
