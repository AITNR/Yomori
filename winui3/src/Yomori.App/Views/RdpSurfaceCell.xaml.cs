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

            ApplyToolbarLayout();
            UpdatePromoteHitLayer();
        }
    }

    private void UpdatePromoteHitLayer()
    {
        PromoteHitLayer.Visibility = IsPromoteTarget ? Visibility.Visible : Visibility.Collapsed;
        PromoteHitLayer.IsHitTestVisible = IsPromoteTarget;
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
    private string _channelId = string.Empty;
    private bool _multi, _popup;
    private SurfaceIdentityKey? _key;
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
        DisplayView.FullScreenRequested += () => FullScreenRequested?.Invoke(this, _channelId);
        DisplayView.InputChanged += UpdateChrome;
        EnableResponsiveToolbar();
    }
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
        MoreButton.TabIndex = start + 8;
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
        // 拖动期间由 _swapDragging 保持把手可见，松手后按真实悬停状态恢复。
        _swapHover = false;
        UpdateSwapGrip();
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
    public event EventHandler<string>? PopOutRequested;
    public event EventHandler<string>? FullScreenRequested;

    /// <summary>「断开」被点击。</summary>
    public event EventHandler<string>? DisconnectRequested;

    /// <summary>占位里的「连接到这条通道」被点击。</summary>
    public event EventHandler<string>? ConnectRequested;

    // 是否提供全屏入口与该入口是否被移入「更多」是两个独立状态。
    private bool _showFullScreenButton = true;
    public bool ShowFullScreenButton
    {
        get => _showFullScreenButton;
        set
        {
            _showFullScreenButton = value;
            ApplyToolbarLayout();
        }
    }
    /// <summary>全屏状态变化（切图标 + tooltip）。</summary>
    public void SetFullScreenActive(bool active)
    {
        // 图标 = 这条路的当前状态：没全屏显示放大箭头，全屏中显示缩小箭头。
        FullScreenIconEnter.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        FullScreenIconExit.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (_fullScreenMenuItem is not null) _fullScreenMenuItem.Text = FullScreenMenuText;

        SetTipIfChanged(ref _fullScreenTip, FullScreenButton, active
            ? "退出全屏：回到页面里的这一格（F11 亦可退出）"
            : "全屏显示这一路画面（F11 退出，控制需单独授权）");
    }

    private static ISurfaceCell VM => App.SurfaceCell;

    /// <summary>主画面 + 小画面模式下标出主格（Accent 2px 边）。</summary>
    public void SetPrimarySurface(bool primary)
    {
        CellBorder.BorderBrush = primary
            ? (Brush)Application.Current.Resources["YomoriUiAccentBrush"]
            : (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];
        CellBorder.BorderThickness = primary ? new Thickness(2) : new Thickness(1);
    }


    internal void Assign(string channelId, string displayName)
    {
        if (_channelId != channelId) { CloseToolbarMenu(); Detach(); }
        _channelId = channelId;
        TitleText.Text = displayName;
        TopBar.Visibility = channelId.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    internal void Detach()
    {
        DisplayView.Detach();
        _key = null;
        HideFreezeFrame();
        _freeze = null;
    }
    internal void ShowSurface(Window window, bool multi = false, bool popup = false)
    {
        _multi = multi;
        _popup = popup;
        var key = VM.Identity(_channelId);
        if (key != _key || VM.IsSurfacePoppedOut(_channelId) != popup) Detach();
        if (DisplayView.Failed || !DisplayView.HasPicture) { HideFreezeFrame(); _freeze = null; }
        if (key is { } target && VM.IsSurfacePoppedOut(_channelId) == popup &&
            VM.Surface(_channelId) is { State: "connected" or "presenting" or "authorizing" or "waiting-frame" or "connecting", Error: null })
        {
            _key = target;
            DisplayView.Attach(target, window, multi, popup);
        }
        else DisplayView.Detach();
        UpdateChrome();
        if (multi) RefreshFreeze();
    }
    private void UpdateChrome()
    {
        var view = VM.Surface(_channelId);
        var attached = DisplayView.Display != null;
        var live = view is { State: "connected" or "presenting", Error: null };
        var texture = view?.Mode is "direct_gpu" or "mstscax_capture" or "embedded";
        var manual = !_multi && attached && live && texture;
        var status = DisplayView.Active ? "手动输入 · Esc 停止" : VM.StateText(_channelId);
        StateText.Text = status;
        SetTipIfChanged(ref _titleTip, TitleArea, $"{TitleText.Text} · {status}");
        Placeholder.Visibility = attached && !DisplayView.Failed ? Visibility.Collapsed : Visibility.Visible;
        PlaceholderText.Text = DisplayView.Failed ? "画面已停止，请核对连接后重新接回。" : status;
        ConnectButton.Content = view == null || view.State == "ready" ? "连接到这条通道" : "接回画面";
        ConnectButton.IsEnabled = !_popup && (view == null || view.State != "closing");
        PopOutButton.IsEnabled = !_popup && live && texture;
        FullScreenButton.IsEnabled = live && texture;
        DisconnectButton.IsEnabled = view != null && view.State != "closing";
        ApplyIconButtonChrome();
        MuteButton.IsEnabled = live;
        ApplyMuteChrome(view?.Muted == true);
        LockButton.IsEnabled = manual || _multi && live && texture;
        ApplyLockChrome(!DisplayView.Active);
        RelativeMouseButton.IsEnabled = manual;
        SetTipIfChanged(ref _relativeMouseTip, RelativeMouseButton, "本次允许相对鼠标输入，按住左键滑动。Esc 停止。");
    }
    private void OnConnectClicked(object sender, RoutedEventArgs e)
        => ConnectRequested?.Invoke(this, _channelId);

    private void OnPopOutClicked(object sender, RoutedEventArgs e)
        => PopOutRequested?.Invoke(this, _channelId);

    private void OnFullScreenClicked(object sender, RoutedEventArgs e)
        => FullScreenRequested?.Invoke(this, _channelId);

    private void OnDisconnectClicked(object sender, RoutedEventArgs e)
        => DisconnectRequested?.Invoke(this, _channelId);


    private async void OnMuteClicked(object sender, RoutedEventArgs e)
    {
        if (_key is { } target) await VM.ToggleMuteAsync(target);
    }
    private async void OnLockClicked(object sender, RoutedEventArgs e)
    {
        if (_multi) { OnPopOutClicked(sender, e); return; }
        await DisplayView.ToggleControlAsync(false);
    }
    private async void OnRelativeMouseClicked(object sender, RoutedEventArgs e) => await DisplayView.ToggleControlAsync(true);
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
            ? "只读。单路点击申请 60 秒手动控制，多画面点击弹出后再授权。"
            : "点击或按 Esc 停止本次手动输入");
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
