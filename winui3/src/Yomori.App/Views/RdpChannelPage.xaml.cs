// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Drawing.Drawing2D;
using Bitmap = System.Drawing.Bitmap;
using Graphics = System.Drawing.Graphics;
using Rectangle = System.Drawing.Rectangle;
using Size = System.Drawing.Size;
using CopyPixelOperation = System.Drawing.CopyPixelOperation;
using GraphicsUnit = System.Drawing.GraphicsUnit;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Linq;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

/// <summary>通道页实时日志的显示行，不改变桥接事件模型。</summary>
public sealed class RdpLogRow
{
    public RdpLogRow(RdpLiveLog source)
    {
        Seq = source.Seq;
        Time = source.Time;
        Compact = source.Compact;
        Kind = source.Kind ?? string.Empty;

        // 深度适配行：正文已是精简文本（自带符号），不再重复脚本名与级别文字，
        // 时间由界面在正文行首给一列（见计划书 §3.1 / §7）。
        if (Compact)
        {
            Task = string.Empty;
            Level = string.Empty;
            Body = source.Message;
            return;
        }

        Task = string.IsNullOrWhiteSpace(source.TaskName) ? "－" : source.TaskName;

        if (source.IsAbnormal || string.Equals(source.Level, "error", StringComparison.OrdinalIgnoreCase))
        {
            Level = "错误";
            Body = source.Message;
        }
        else if (string.Equals(source.Level, "warn", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(source.Level, "warning", StringComparison.OrdinalIgnoreCase))
        {
            Level = "警告";
            Body = source.Message;
        }
        else
        {
            Level = string.IsNullOrWhiteSpace(source.Level) ||
                    string.Equals(source.Level, "unknown", StringComparison.OrdinalIgnoreCase)
                ? "信息"
                : source.Level;
            Body = source.Message;
        }
    }

    public long Seq { get; }
    public string Time { get; }
    public string Task { get; }
    public string Level { get; }
    public string Body { get; }

    /// <summary>是否深度适配行（单行形态：时间 + 精简正文）。</summary>
    public bool Compact { get; }

    /// <summary>语义类别（TaskStart / TaskDone / Warn / TaskFail / Notice / Node / Heartbeat）。</summary>
    public string Kind { get; }

    // ---------------- 供 DataTemplate 绑定的派生属性 ----------------

    /// <summary>元信息行（时间 / 脚本名 / 级别）：只有旧形态才需要，Compact 时整行收起。</summary>
    public Visibility MetaVisibility => Compact ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>正文行首那一列时间：只有 Compact 需要（旧形态的时间在元信息行里）。</summary>
    public Visibility CompactTimeVisibility => Compact ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Compact 单行不折行，旧形态照旧折行。</summary>
    public TextWrapping BodyWrapping => Compact ? TextWrapping.NoWrap : TextWrapping.Wrap;

    /// <summary>Compact 超出栏宽用省略号截断，旧形态不截断（与原行为一致）。</summary>
    public TextTrimming BodyTrimming => Compact ? TextTrimming.CharacterEllipsis : TextTrimming.None;
}

/// <summary>
/// 一条会话通道的页面：**只显示本通道**的画面 + 进度 / 心跳 / 事件。
///
/// 状态直接取自 <see cref="RdpChannelSession"/>（每通道一份，不是全局单例），
/// 所以两条通道的页面各看各的，不会互相覆盖 —— 这正是 M3 把状态下沉的目的。
///
/// 画面：本通道一格（占满，可全屏、键盘一并接管、可弹成独立窗口）。
/// 「一眼看到全部通道」的网格在 <see cref="RdpMultiViewPage"/>（左侧菜单的「会话通道」父项）——
/// 原先它挤在本页的「单画面 / 多画面」开关后面，概念上就是拧的（详见
/// docs/channel-menu-multiview-plan.md）。
/// </summary>
public sealed partial class RdpChannelPage : Page, System.ComponentModel.INotifyPropertyChanged
{
    private readonly ObservableCollection<RdpTaskEvent> _emptyEvents = new();
    private readonly ObservableCollection<RdpLogRow> _externalLogRows = new();
    private readonly ObservableCollection<RdpLiveLog> _emptyExternalLogs = new();
    private long _clearThroughSeq;
    private string _renderedCommandId = string.Empty;

    private RdpChannelSession? _session;
    private RdpChannelSession? _renderedLogSession;

    /// <summary>导航参数带来的通道 id（<c>_sessions</c> 里还没有时用它兜底）。</summary>
    private string _channelId = string.Empty;

    private DispatcherQueueTimer? _refreshTimer;

    /// <summary>本页是否还挂在可视树里（弹出窗口关闭回调据此决定要不要立即刷界面）。</summary>
    private bool _pageAlive;
    private int _pageGeneration;

    // ---------------- 拖动冻结（单通道版） ----------------

    /// <summary>当前铺在页面上的静态帧及其真实连接身份。</summary>
    private SurfaceFreezeCache.Frame? _displayedFreeze;

    /// <summary>缓存刷新定时器（750ms）。</summary>
    private DispatcherQueueTimer? _freezeCacheTimer;

    /// <summary>拖动冻结中：宿主已藏，画面区显示静态帧。</summary>
    private bool _hostsFrozen;

    /// <summary>盯着左键的定时器，松开才解冻。</summary>
    private DispatcherQueueTimer? _freezeKeyWatcher;

    /// <summary>本次冻结开始时刻，8 秒兜底。</summary>
    private long _freezeWatchStart;

    /// <summary>抓图复用缓冲（避免每 750ms 分配一张几 MB 的位图）。</summary>
    private Bitmap? _captureBuffer;

    /// <summary>过渡动画保活（Storyboard 不自持引用）。</summary>
    private Storyboard? _freezeTransition;

    /// <summary>
    /// 全屏编排（全屏窗口 + 键盘接管 + 宿主渲染挂起），宿主固定为唯一那一格。
    /// 这是 FreeRDP 那条链的做法（第二个渲染窗口）。
    /// </summary>
    private RdpFullScreenCoordinator? _fullScreen;

    /// <summary>
    /// mstscax 的全屏：只能是**主窗口切 FullScreen presenter**（同 FreeRDP 的第二个窗口方案不适用）。
    /// </summary>
    private MstscaxFullScreenCoordinator? _mstscaxFullScreen;

    /// <summary>全屏切换后延迟一次同步宿主位置（等布局稳定）。</summary>
    private DispatcherQueueTimer? _mstscaxLayoutTimer;

    /// <summary>运行信息栏展开时的宽度上限（px）。实际宽度按页面宽度比例算，见 ApplyEventsColumnWidth。</summary>
    private const double ExpandedEventsColumnWidthMax = 420;

    /// <summary>展开时的宽度下限：再窄 TabView 里的日志行就没法看了。</summary>
    private const double ExpandedEventsColumnWidthMin = 260;

    /// <summary>
    /// 收起后的宽度 = 左内边距 12 + 那个 32×32 的图标。
    /// 为什么不是更窄：图标必须停在**展开时它所在的那个位置**（x=12），
    /// 内边距一撤，图标就跟着往左跳 12px，切换时看着像"按钮挪窝了"。
    /// ⚠️ 不能收成 0 —— 展开按钮就在栏里，栏宽归零按钮跟着消失，就再也展不开了。
    /// </summary>
    private const double CollapsedEventsColumnWidth = 44;

    /// <summary>
    /// 展开态的内边距（与 XAML 里 <c>Padding="12,8"</c> 一致）。
    /// 收起时改成只留左边 12px —— 图标位置不变，右半边整块省掉。
    /// </summary>
    private static readonly Thickness ExpandedEventsPanelPadding = new(12, 8, 12, 8);

    /// <summary>收起态的内边距：左右不对称，就为了让图标停在展开时那个 x 上。</summary>
    private static readonly Thickness CollapsedEventsPanelPadding = new(12, 8, 0, 8);

    /// <summary>
    /// 右栏宽度的动画时长（秒）。再长显得拖沓，再短就看不出是"滑"过去的。
    /// 动画的是列宽本身（逐帧写 <see cref="EventsColumn"/>），不是视觉变换 ——
    /// 因为要让画面真的跟着变宽，只动 Visual 会溢出到画面上去。
    /// </summary>
    private const double EventsWidthAnimationSeconds = 0.18;

    /// <summary>右栏宽度动画的计时器。<b>必须挂字段</b> —— 局部变量会被 GC，Tick 就再也不来了。</summary>
    private DispatcherQueueTimer? _eventsWidthAnimator;

    private double _animFromWidth;
    private double _animToWidth;
    private DateTimeOffset _animStartedAt;
    private Action? _animCompleted;

    /// <summary>运行信息栏是否收起（收起后整栏只剩一个图标，画面多占约 332px）。</summary>
    private bool _eventsCollapsed;

    /// <summary>拖动分隔条：按下那一刻的右栏宽度（null = 当前没在拖）。</summary>
    private double? _dragStartWidth;

    /// <summary>拖动分隔条：按下那一刻的指针 X（页面坐标）。</summary>
    private double _dragStartPointerX;

    /// <summary>
    /// 页面自身的属性变化通知。
    ///
    /// 这些绑定属性都是从 <see cref="_session"/> 现算的，页面不持有可变状态，
    /// 所以不逐个属性发通知 —— 1Hz 刷一拍、报"全体变了"（属性名传 null）就够了，
    /// 也顺手让 x:Bind 的 OneWay 变得名正言顺（否则编译器会报 WMC1506）。
    /// </summary>
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public RdpChannelPage()
    {
        InitializeComponent();

        // 运行信息栏的宽度跟着页面宽度走（见 ApplyEventsColumnWidth）：
        // 固定值在最小窗口（960）下会把画面挤没，在大屏上又白占地方。
        SizeChanged += (_, _) => ApplyEventsColumnWidth();
        Unloaded += (_, _) =>
        {
            StopMstscaxBoundsTimer();

        // 离开前把「离开前那一帧」留在原位：新页面盖上来之前能看到一眼，而不是瞬间变黑
        if (VM.IsMstscaxMode && VM.TryReadSurfaceFreeze(_channelId, out var leaving))
        {
            _displayedFreeze = leaving;
            MstscaxSharpFrame.Source = leaving.Sharp;
            MstscaxSharpFrame.Opacity = 1;
            MstscaxSharpFrame.Visibility = Visibility.Visible;
            MstscaxFreezeFrame.Source = leaving.Blurred;
            MstscaxFreezeFrame.Opacity = 1;
            MstscaxFreezeFrame.Visibility = Visibility.Visible;
            MstscaxAnchor.Visibility = Visibility.Visible;
        }

        MstscaxAnchor.SizeChanged -= OnMstscaxAnchorSizeChanged;
        _freezeCacheTimer?.Stop();
        _freezeCacheTimer = null;
        _freezeKeyWatcher?.Stop();
        _freezeKeyWatcher = null;
        MstscaxCaptureSurface.Detach();
        UnfreezeHosts();
        };

        ExternalLogList.AddHandler(UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(OnLogPointerWheel), true);

        Cell0.PopOutRequested += OnCellPopOut;
        Cell0.FullScreenRequested += OnCellFullScreen;
        MstscaxCaptureSurface.FullScreenToggleRequested += (_, _) => ShowMstscaxCaptureWindow(fullScreen: true);
        Cell0.DisconnectRequested += OnCellDisconnect;
        Cell0.ConnectRequested += OnCellConnect;

        // 画面诊断日志（D3D 初始化成功/失败、渲染路径、Present 失败）接进运行日志。
        // 不接的话通道页——也就是用户真正看画面的地方——这些关键信息全被丢掉，
        // 出撕裂时根本分不清走的是 D3D 还是软渲染回退。
        Cell0.View.DiagnosticLog = App.ViewModel.AppendLog;

        // 画面上的 F11 也走同一条全屏路径（浮层按钮只是显式入口）
        _fullScreen = new RdpFullScreenCoordinator(Cell0.View, App.ViewModel.AppendLog, OnFullScreenStateChanged);

        // mstscax 全屏走主窗口 presenter（画面宿主离不开主窗口），与上面那条独立窗口路径互不干扰
        _mstscaxFullScreen = new MstscaxFullScreenCoordinator(App.ViewModel.AppendLog, OnMstscaxFullScreenChanged);

        // 本页只有一格，全屏按钮常开
        Cell0.ShowFullScreenButton = true;
    }

    private void OnSurfaceRefreshRequested()
        => DispatcherQueue.TryEnqueue(() =>
        {
            if (_pageAlive)
            {
                UpdateDialogBlur();
                RefreshSurface();
            }
        });

    private void OnEmbedClientChanged()
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            if (_pageAlive)
            {
                RefreshSurface();
            }
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_pageAlive)
            {
                RefreshSurface();
            }
        });
    }

    /// <summary>当前铺在画面区的模糊帧；null 表示没有弹窗。</summary>
    private ImageSource? _dialogBlurSource;

    /// <summary>淡入动画必须挂字段：Storyboard 被 GC 后动画会停在半路。</summary>
    private Storyboard? _dialogBlurFade;

    /// <summary>
    /// 弹窗打开期间，把 750ms 缓存里的模糊帧铺到画面区；关闭后撤掉。
    ///
    /// <para>不临时抓图：页面本来就有 <c>VM.SurfaceFreezeCache</c>（拖动冻结用的那份，
    /// 清晰 + 模糊两帧，750ms 一拍），弹窗直接拿模糊那张即可。</para>
    ///
    /// <para>此时原生画面窗口已被闸门藏起来，XAML 才露得出来；顺序反了这张图会被整块盖住。</para>
    /// </summary>
    private void UpdateDialogBlur()
    {
        if (!MstscaxVisibilityGate.IsSuspended)
        {
            if (MstscaxDialogBlur.Visibility == Visibility.Visible)
            {
                MstscaxDialogBlur.Visibility = Visibility.Collapsed;
                MstscaxDialogBlur.Opacity = 0;
                MstscaxDialogBlur.Source = null;
                _dialogBlurSource = null;
            }

            return;
        }

        if (!VM.TryReadSurfaceFreeze(_channelId, out var frames))
        {
            _dialogBlurFade?.Stop();
            _dialogBlurSource = null;
            MstscaxDialogBlur.Visibility = Visibility.Collapsed;
            MstscaxDialogBlur.Opacity = 0;
            MstscaxDialogBlur.Source = null;
            return;
        }

        if (ReferenceEquals(_dialogBlurSource, frames.Blurred))
        {
            return;
        }

        _dialogBlurSource = frames.Blurred;
        MstscaxDialogBlur.Source = frames.Blurred;
        MstscaxDialogBlur.Visibility = Visibility.Visible;

        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, MstscaxDialogBlur);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var storyboard = new Storyboard();
        storyboard.Children.Add(fade);
        _dialogBlurFade = storyboard;
        storyboard.Begin();
    }

    private void RaiseAllChanged() =>
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(null));

    private MainViewModel VM => App.ViewModel;

    // ---------------- 绑定属性（1Hz 由 Bindings.Update() 推送） ----------------

    /// <summary>本页对应的通道配置（<c>_sessions</c> 里没有时回退到配置）。</summary>
    private MainViewModel.RdpChannelPageSnapshot? Channel => VM.CaptureRdpChannelPage(_session, _channelId);

    public string ChannelName =>
        _session?.DisplayName
        ?? (Channel?.DisplayName ?? (string.IsNullOrEmpty(_channelId) ? "会话通道" : _channelId));

    public string TargetText
    {
        get
        {
            var channel = Channel;
            if (channel is null)
            {
                return string.IsNullOrEmpty(_channelId)
                    ? "通道不存在或已从配置里删除。"
                    : $"通道「{_channelId}」已从配置里删除。";
            }

            var host = string.IsNullOrWhiteSpace(channel.Host) ? "本机" : channel.Host;
            var user = string.IsNullOrWhiteSpace(channel.User) ? "（未配账户）" : channel.User;
            var bridgeDir = channel.BridgeDirectory;
            return $"{host}  /  {user}      桥目录：{bridgeDir}";
        }
    }

    // 进度卡已移除（用户要求：那块"任务：－ / 已连接"的横条不再显示，画面让位）。
    // 进度 / 心跳 / 状态这些数据仍在 _session 上，主窗口右侧的执行状态栏与多画面页照常显示，
    // 只是本页不再复述一遍 —— 想加回来时从 _session 现算即可（这里是 1Hz 刷新的）。

    public ObservableCollection<RdpTaskEvent> Events => _session?.Events ?? _emptyEvents;

    public ObservableCollection<RdpLogRow> ExternalLogRows => _externalLogRows;

    public string LiveLogStatusText => _session?.LiveLogStatusText ?? "开始执行后显示本通道的脚本日志。";

    // ---------------- 生命周期 ----------------

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        _channelId = e.Parameter as string ?? string.Empty;
        _session = VM.Sessions.FirstOrDefault(s =>
            s.IsRemote && string.Equals(s.ChannelId, _channelId, StringComparison.OrdinalIgnoreCase));

        // 通道存在就以其 id 为准（大小写 / 空白归一）
        if (_session is not null)
        {
            _channelId = _session.ChannelId;
        }

        HideFreezeTransition();
        var pageGeneration = Interlocked.Increment(ref _pageGeneration);
        _pageAlive = true;
        // 与 OnNavigatedFrom 成对订阅，避免建连后等 1Hz 才挂画面导致首帧被误暂停丢弃。
        VM.SurfaceRefreshRequested -= OnSurfaceRefreshRequested;
        VM.SurfaceRefreshRequested += OnSurfaceRefreshRequested;
        VM.EmbedClientChanged -= OnEmbedClientChanged;
        VM.EmbedClientChanged += OnEmbedClientChanged;
        SyncExternalLogs();
        RefreshSurface();
        if (VM.IsMstscaxMode)
        {
            StartMstscaxBoundsTimer();
            MstscaxAnchor.SizeChanged -= OnMstscaxAnchorSizeChanged;
            MstscaxAnchor.SizeChanged += OnMstscaxAnchorSizeChanged;
            StartFreezeCacheTimer(pageGeneration);

            // 回来时先用「离开前那一帧」顶上，再渐变到真实画面
            BeginReturnTransition(pageGeneration);
        }
        else if (VM.IsMstscaxCaptureMode)
        {
            // 纹理模式：画面是 WinUI 元素，随页面重建自动重新绑定；
            // 没有原生窗口要摆位，也不能用「屏幕抓图」做冻结缓存（宿主是隐身的，抓到的是别的窗口）。
            MstscaxCaptureSurface.Attach(_channelId);
        }
        RaiseAllChanged();

        // 与主控端 1Hz 轮询同节奏刷新展示，避免每通道再开一套通知机制
        _refreshTimer = DispatcherQueue.CreateTimer();
        _refreshTimer.Interval = TimeSpan.FromSeconds(1);
        _refreshTimer.IsRepeating = true;
        _refreshTimer.Tick += (_, _) =>
        {
            // 页面已经离开（或正在被销毁）时不要再碰可视树：
            // 定时器的 Tick 可能排在 OnNavigatedFrom 之后，那时再改 ToolTip / 文本
            // 就是在已脱离的页面上做 XAML 操作（2026-10-27 21:47 就是这样崩的）。
            if (!_pageAlive || pageGeneration != Volatile.Read(ref _pageGeneration) || !IsLoaded)
            {
                return;
            }

            _session = VM.Sessions.FirstOrDefault(s =>
                s.IsRemote && string.Equals(s.ChannelId, _channelId, StringComparison.OrdinalIgnoreCase));
            SyncExternalLogs();
            RefreshSurface();
            RaiseAllChanged();
        };
        _refreshTimer.Start();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _pageAlive = false;
        Interlocked.Increment(ref _pageGeneration);
        RelativeMouseController.Instance.Exit(null);

        // 主窗口不能带着全屏状态被导航走 —— 页面上已经没有退出全屏的入口了
        _mstscaxFullScreen?.Exit();

        // 画面宿主是原生窗口，不会随 XAML 页面一起消失。
        // 不显式藏起来它就一直留在原来的屏幕位置，切到别的页面就是一块黑底盖在界面上。
        if (_mstscaxFullScreen?.IsFullScreen != true && !string.IsNullOrEmpty(_channelId) && App.MainWindow is { } hostWindow)
        {
            VM.SetMstscaxBounds(_channelId, hostWindow.NativeHandle, 0, 0, 0, 0, visible: false);
        }
        _mstscaxLayoutTimer?.Stop();
        _mstscaxLayoutTimer = null;

        // 纹理视图：先解绑（停捕获、释放交换链），连接保留；回来时重新绑。
        MstscaxCaptureSurface.Detach();

        StopMstscaxBoundsTimer();
        _refreshTimer?.Stop();
        _refreshTimer = null;

        // 宽度动画的 Tick 会改列定义，页面走了还跑就是白烧 CPU（也可能碰到已释放的控件）
        StopEventsWidthAnimation();

        VM.SurfaceRefreshRequested -= OnSurfaceRefreshRequested;
        VM.EmbedClientChanged -= OnEmbedClientChanged;

        // 只解绑订阅、不结束全屏：全屏窗口是独立窗口，切页不该把它关掉
        _fullScreen?.Detach();

        // 只解挂、不断开：会话与画面流照旧，切回来（或弹出窗口）继续用同一个 client
        Cell0.SetClient(null);

        base.OnNavigatedFrom(e);
    }

    // ---------------- 画面（本通道一格） ----------------

    /// <summary>
    /// 把本通道这一格挂上/解下画面并刷新角标。每拍调用安全：
    /// <see cref="RdpSurfaceCell.SetClient"/> 对同一实例会短路，不会把画面重挂成闪断。
    /// </summary>
    private void RefreshSurface()
    {
        if (_displayedFreeze is { } frame && !VM.IsCurrentSurfaceFreeze(_channelId, frame))
        {
            if (_hostsFrozen) UnfreezeHosts();
            else HideFreezeTransition();
        }
        // 两种 mstscax 共用连接与工具条，但呈现方式不同：
        //  · mstscax        → 原生子窗口，按锚点摆位置；
        //  · mstscax_capture→ WinUI 里的纹理视图（SwapChainPanel），宿主窗口隐身。
        var showCapture = VM.IsMstscaxCaptureMode && HasPreviewChannel;
        var showNative = VM.IsMstscaxMode && HasPreviewChannel;
        var showMstscax = showCapture || showNative;

        MstscaxAnchor.Visibility = showNative ? Visibility.Visible : Visibility.Collapsed;
        MstscaxCaptureSurface.Visibility = showCapture ? Visibility.Visible : Visibility.Collapsed;
        MstscaxToolbar.Visibility = showMstscax ? Visibility.Visible : Visibility.Collapsed;
        Cell0.Visibility = showMstscax ? Visibility.Collapsed : Visibility.Visible;

        if (showCapture)
        {
            // 纹理模式：解挂 FreeRDP 画面，把 SwapChainPanel 交给捕获会话。
            // 连接由「连接本通道」/ 开始执行驱动，视图自己不会创建连接。
            Cell0.SetClient(null);
            SurfaceEmptyHint.Visibility = Visibility.Collapsed;
            UpdateMstscaxChrome();
            if (!VM.HasMstscaxSession(_channelId))
            {
                // 断开 / 宿主退出后会话已销毁：先把旧视图解绑，Attach 才会重建
                MstscaxCaptureSurface.Detach();
            }

            MstscaxCaptureSurface.Attach(_channelId);
            return;
        }

        MstscaxCaptureSurface.Detach();

        if (showNative)
        {
            Cell0.SetClient(null);
            SurfaceEmptyHint.Visibility = Visibility.Collapsed;
            UpdateMstscaxChrome();
            StartMstscaxBoundsTimer();
            SyncMstscaxBounds();
            return;
        }

        // 退出 mstscax 模式时如果还挂着全屏，先退出来 —— 否则主窗口会一直卡在全屏，
        // 而画面上已经没有东西可看（FreeRDP 那条链有自己的窗口，不受影响）。
        if (_mstscaxFullScreen?.IsFullScreen == true)
        {
            _mstscaxFullScreen.Exit();
        }

        StopMstscaxBoundsTimer();

        if (string.IsNullOrEmpty(_channelId))
        {
            Cell0.Assign(string.Empty, string.Empty);
            Cell0.SetClient(null);
            SurfaceEmptyText.Text = "没有指定通道。请从左侧菜单「会话通道」下面选一条通道。";
            SurfaceEmptyHint.Visibility = Visibility.Visible;
            return;
        }

        Cell0.Assign(_channelId, VM.ChannelDisplayName(_channelId));

        // 画面已被独立窗口占用的通道：本格让位（两个渲染器不能挂同一个 client）
        Cell0.SetClient(VM.IsSurfacePoppedOut(_channelId) ? null : VM.GetSurfaceClient(_channelId));
        Cell0.UpdateChrome();

        // 这一格自己会说明"没画面的原因"（占位文案），这里只在通道配置都没了时补一句
        var channelGone = Channel is null && _session is null;
        SurfaceEmptyHint.Visibility = channelGone ? Visibility.Visible : Visibility.Collapsed;
        if (channelGone)
        {
            SurfaceEmptyText.Text = $"通道「{_channelId}」已从配置里删除，这一页只剩历史事件。";
        }
    }

    private DispatcherQueueTimer? _mstscaxBoundsTimer;

    private bool HasPreviewChannel => VM.HasRdpPagePreview(_session, _channelId);

    private void StopMstscaxBoundsTimer()
    {
        _mstscaxBoundsTimer?.Stop();
        _mstscaxBoundsTimer = null;
        if (!string.IsNullOrEmpty(_channelId))
            VM.SetMstscaxBounds(_channelId, App.MainWindow?.NativeHandle ?? IntPtr.Zero, 0, 0, 0, 0, visible: false);
    }

    private void StartMstscaxBoundsTimer()
    {
        if (_mstscaxBoundsTimer is not null || !_pageAlive || !IsLoaded) return;
        _mstscaxBoundsTimer = DispatcherQueue.CreateTimer();
        _mstscaxBoundsTimer.Interval = TimeSpan.FromMilliseconds(150);
        _mstscaxBoundsTimer.Tick += (_, _) => SyncMstscaxBounds();
        _mstscaxBoundsTimer.Start();
    }

    private void SyncMstscaxBounds()
    {
        // 纹理模式的宿主是固定位置的隐身窗口：不跟随画面区，也不该被隐藏。
        if (VM.IsMstscaxCaptureMode)
        {
            return;
        }

        // 全屏期间宿主已经被搬进独立窗口，这里再按画面区拉一次会把它拽回来
        // 冻结期间宿主是故意藏着的（显示静态帧），同理不能动
        if (_mstscaxFullScreen?.IsFullScreen == true || _hostsFrozen)
        {
            return;
        }

        var surface = VM.GetMstscaxSurface(_channelId);
        if (!_pageAlive || !IsLoaded || !VM.IsMstscaxMode || !HasPreviewChannel ||
            XamlRoot is not { } root || App.MainWindow is not { } window || surface is null)
        {
            if (!string.IsNullOrEmpty(_channelId))
                VM.SetMstscaxBounds(_channelId, App.MainWindow?.NativeHandle ?? IntPtr.Zero, 0, 0, 0, 0, visible: false);
            return;
        }

        var scale = root.RasterizationScale;
        var origin = MstscaxAnchor.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point());
        var width = (int)Math.Round(MstscaxAnchor.ActualWidth * scale);
        var height = (int)Math.Round(MstscaxAnchor.ActualHeight * scale);
        VM.SetMstscaxBounds(_channelId, window.NativeHandle,
            (int)Math.Round(origin.X * scale), (int)Math.Round(origin.Y * scale), width, height,
            visible: width > 0 && height > 0 && MstscaxAnchor.Visibility == Visibility.Visible);
        if (width > 0 && height > 0 && MstscaxAnchor.Visibility == Visibility.Visible)
            surface.SampleFrame(VM.AppendLog);
    }

    // ---------------- mstscax 操作条（锁定 / 全屏 / 断开） ----------------

    /// <summary>
    /// 刷新操作条：按钮可用性 + 锁定态文案 + 会话状态。
    /// 幂等（只改属性），1Hz 刷新与 SurfaceRefreshRequested 都会调。
    /// </summary>
    private void UpdateMstscaxChrome()
    {
        if (MstscaxToolbar.Visibility != Visibility.Visible)
        {
            return;
        }

        var state = VM.MstscaxState(_channelId);
        var live = state is MstscaxSurfaceState.Connected or MstscaxSurfaceState.Connecting;

        MstscaxLockButton.IsEnabled = live;
        MstscaxDisconnectButton.IsEnabled = VM.HasMstscaxSession(_channelId);

        // 图标按钮（与 FreeRDP 顶条一致）：状态变化改图标可见性与强调色，不塞文字
        var locked = VM.IsMstscaxInputLocked(_channelId);
        // 图标 = 这把锁现在的状态：没锁时是开着的锁（E785），锁上了就是闭锁（E72E）
        MstscaxLockIconUnlocked.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        MstscaxLockIconPadlock.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;

        // 锁定是「当前生效」的状态，用淡强调色标出来，避免用户忘了自己锁着
        MstscaxLockButton.Background = locked ? AccentTint : null;
        MstscaxLockButton.Foreground = locked ? AccentFg : NormalFg;
        MstscaxLockButton.BorderBrush = locked ? AccentBorder : null;

        // 静音：图标两态 + 生效态强调色（与锁定的表达方式一致）
        var muted = VM.IsSurfaceMuted(_channelId);
        MstscaxMuteIconSound.Visibility = muted ? Visibility.Collapsed : Visibility.Visible;
        MstscaxMuteIconMuted.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;
        MstscaxMuteButton.Background = muted ? AccentTint : null;
        MstscaxMuteButton.Foreground = muted ? AccentFg : NormalFg;
        MstscaxMuteButton.BorderBrush = muted ? AccentBorder : null;
        MstscaxMuteButton.IsEnabled = live;

        ToolTipService.SetToolTip(MstscaxLockButton, locked
            ? "已锁定：鼠标与键盘不再送进这一路，点一下解锁"
            : "锁定画面输入：停用这一路的鼠标与键盘，防止误操作。远端会话与脚本不受影响");

        // 全屏里这个按钮就是 F11 之外唯一的退出入口，图标与提示都要跟着状态走
        var fullScreen = _mstscaxFullScreen?.IsFullScreen == true;
        var capture = VM.IsMstscaxCaptureMode;
        MstscaxFullScreenIcon.Glyph = fullScreen ? "\uE73F" : "\uE740";
        ToolTipService.SetToolTip(MstscaxFullScreenButton, fullScreen
            ? "退出全屏，回到内嵌显示（也可以按 F11）"
            : "全屏显示这一路画面（独立窗口，F11 退出）");
        MstscaxFullScreenButton.IsEnabled = fullScreen || state is MstscaxSurfaceState.Connected;
        MstscaxPopOutButton.Visibility = capture ? Visibility.Visible : Visibility.Collapsed;
        MstscaxPopOutButton.IsEnabled = capture && state is MstscaxSurfaceState.Connected;

        // 状态文字 = 画面（RDP）状态 + 目标机会话代理状态
        var rdpText = VM.DescribeMstscaxConnection(_channelId);

        var agentText = VM.IsChannelAgentOnline(_channelId) switch
        {
            true => "代理在线",
            false => "代理离线",
            _ => "代理…",
        };

        MstscaxStateText.Text = $"{rdpText} · {agentText}";
    }

    private void OnMstscaxLockClicked(object sender, RoutedEventArgs e)
    {
        var locked = !VM.IsMstscaxInputLocked(_channelId);
        if (VM.SetMstscaxInputLocked(_channelId, locked) is null)
        {
            VM.AppendLog("这一路还没有可用的画面，先点「连接本通道」。");
        }

        UpdateMstscaxChrome();
    }

    private void OnMstscaxFullScreenClicked(object sender, RoutedEventArgs e)
    {
        if (VM.IsMstscaxCaptureMode)
        {
            ShowMstscaxCaptureWindow(fullScreen: true);
            return;
        }

        if (_mstscaxFullScreen?.IsFullScreen == true)
        {
            _mstscaxFullScreen.Exit();
            return;
        }

        if (VM.MstscaxState(_channelId) is not MstscaxSurfaceState.Connected)
        {
            VM.AppendLog("画面还没连上，无法全屏。");
            return;
        }

        var surface = VM.GetMstscaxSurface(_channelId);
        var channel = Channel;
        if (surface is null || channel is null || surface.HostHwnd == IntPtr.Zero)
        {
            VM.AppendLog("画面宿主还没就绪，无法全屏。");
            return;
        }

        // 远端分辨率用通道配置的值（不是屏幕尺寸），全屏窗口按这个比例等比放大
        _mstscaxFullScreen?.Enter(surface.HostHwnd, channel.DesktopWidth, channel.DesktopHeight, diagnosticId: _channelId);
    }

    private void OnMstscaxPopOutClicked(object sender, RoutedEventArgs e)
        => ShowMstscaxCaptureWindow(fullScreen: false);

    private void ShowMstscaxCaptureWindow(bool fullScreen)
        => MstscaxCaptureWindow.Show(_channelId, MstscaxCaptureSurface, fullScreen, OnSurfaceRefreshRequested);

    private void OnMstscaxMuteClicked(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_channelId))
        {
            return;
        }

        var next = !VM.IsSurfaceMuted(_channelId);
        VM.SetSurfaceMuted(_channelId, next);
        UpdateMstscaxChrome();
    }

    private void OnMstscaxDisconnectClicked(object sender, RoutedEventArgs e)
    {
        // 先退全屏：断开后画面没了，还留在全屏里只会看到黑屏
        if (_mstscaxFullScreen?.IsFullScreen == true)
        {
            _mstscaxFullScreen.Exit();
        }

        VM.CloseMstscaxChannel(_channelId);
        if (_mstscaxFullScreen?.IsFullScreen == true) _mstscaxFullScreen.Exit();
        UpdateMstscaxChrome();
    }

    /// <summary>
    /// mstscax 全屏切换后的界面收尾。
    ///
    /// <para>全屏现在是**独立窗口**（<see cref="MstscaxOverlayWindow"/>），主窗口的尺寸、
    /// 位置、布局一概不动 —— 所以这里只切按钮文案；退出时把宿主按画面区重新摆一次
    /// （reparent 回来时它带的是全屏时留下的位置）。</para>
    /// </summary>
    private void OnMstscaxFullScreenChanged(bool entered)
    {
        if (!_pageAlive)
        {
            return;
        }

        UpdateMstscaxChrome();

        if (entered)
        {
            return;
        }

        // 退出全屏的瞬间就先摆回画面区。
        //
        // overlay 退出时把宿主还原到主窗口，此刻它还带着全屏尺寸；
        // 只等下面 120 ms 的布局定时器的话，这段时间能看到「画面铺满整个程序」闪一下。
        // 这里同步摆一次把窗口尺寸收回去，定时器再兜一次（纠正布局还没稳定时的偏差）。
        if (IsLoaded && _pageAlive)
        {
            VM.GetMstscaxSurface(_channelId)?.InvalidateBoundsCache();
            SyncMstscaxBounds();
        }

        _mstscaxLayoutTimer?.Stop();
        var timer = DispatcherQueue.CreateTimer();
        _mstscaxLayoutTimer = timer;   // 挂字段：局部变量会被 GC，Tick 就再也不来
        timer.Interval = TimeSpan.FromMilliseconds(120);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!_pageAlive || !IsLoaded)
            {
                return;
            }

            // 宿主被 reparent 回来时位置是全屏时留下的，缓存还以为在画面区 —— 先清掉再摆
            VM.GetMstscaxSurface(_channelId)?.InvalidateBoundsCache();
            SyncMstscaxBounds();
        };
        timer.Start();
    }

    // ---------------- 强调色（与 RdpSurfaceCell 顶条保持一致） ----------------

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

    // ---------------- 拖动冻结实现（单通道） ----------------

    /// <summary>750ms 刷新一次静态帧缓存（清晰 + 模糊两份）。</summary>
    private void StartFreezeCacheTimer(int pageGeneration)
    {
        _freezeCacheTimer?.Stop();
        _freezeCacheTimer = DispatcherQueue.CreateTimer();
        _freezeCacheTimer.Interval = TimeSpan.FromMilliseconds(750);
        _freezeCacheTimer.IsRepeating = true;
        _freezeCacheTimer.Tick += (_, _) =>
        {
            if (_pageAlive && pageGeneration == Volatile.Read(ref _pageGeneration))
                RefreshFreezeCache();
        };
        _freezeCacheTimer.Start();
    }

    /// <summary>
    /// 刷新静态帧缓存（清晰 + 模糊两份）。
    ///
    /// <para>三段式：UI 抓图 → 后台缩放/模糊/编码 → **显式 enqueue 回 UI** 解码。</para>
    ///
    /// <para>为什么不能 <c>await Task.Run(...)</c> 后直接解码：WinUI 3 桌面版的 await 续体
    /// 不保证回 UI 线程（实测 <c>RPC_E_WRONG_THREAD / 0x8001010E</c>），
    /// 而 <c>BitmapImage.SetSourceAsync</c> 只认 UI 线程。</para>
    /// </summary>
    private void RefreshFreezeCache()
    {
        // 冻结中宿主是藏着的，抓到的是黑底 —— 跳过，保住上一张好图。
        // 弹窗期间同理：画面窗口已经被闸门藏起来，这时候抓只会把模糊底图刷成黑的。
        if (!_pageAlive || !VM.IsMstscaxMode || _hostsFrozen || MstscaxVisibilityGate.IsSuspended)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _cacheBusy, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var channelId = _channelId;
            var pageGeneration = Volatile.Read(ref _pageGeneration);
            var capture = VM.BeginSurfaceFreezeCapture(channelId);
            if (capture is null)
            {
                Interlocked.Exchange(ref _cacheBusy, 0);
                return;
            }

            // 只抓本次连接的控件窗口；异步解码后再核对同一来源。
            var controlHwnd = capture.Source.ControlHwnd;
            if (!NativeMethods.GetWindowRect(controlHwnd, out var windowRect))
            {
                Interlocked.Exchange(ref _cacheBusy, 0);
                return;
            }

            var width = windowRect.Right - windowRect.Left;
            var height = windowRect.Bottom - windowRect.Top;
            if (width <= 0 || height <= 0)
            {
                Interlocked.Exchange(ref _cacheBusy, 0);
                return;
            }

            var rect = new Rectangle(windowRect.Left, windowRect.Top, width, height);

            // ① UI 线程抓图（独立位图：复用缓冲会和后台读者打架）
            var screen = CaptureScreenSnapshot(rect, controlHwnd);
            if (screen is null)
            {
                Interlocked.Exchange(ref _cacheBusy, 0);
                return;
            }

            var dispatcher = DispatcherQueue;
            var local = new Rectangle(0, 0, width, height);

            // ② 后台编码 → ③ enqueue 回 UI 解码
            _ = Task.Run(() =>
            {
                (byte[] Sharp, byte[] Blurred)? pair;
                try
                {
                    pair = CropAndEncodeFreezePair(screen, local);
                }
                catch (Exception ex)
                {
                    FailureLog.Write("rdp-freeze.encode-cache-background", ex,
                        level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                    App.ViewModel.AppendLog($"[缓存] 后台编码异常 {ex.GetType().Name}: {ex.Message}");
                    pair = null;
                }
                finally
                {
                    screen.Dispose();
                }

                if (pair is null)
                {
                    Interlocked.Exchange(ref _cacheBusy, 0);
                    return;
                }

                var queued = dispatcher.TryEnqueue(async () =>
                {
                    try
                    {
                        var sharp = await DecodeFreezeImageAsync(pair.Value.Sharp);
                        var blurred = await DecodeFreezeImageAsync(pair.Value.Blurred);
                        if (sharp is null || blurred is null)
                        {
                            App.ViewModel.AppendLog($"[缓存] 解码失败 sharp={sharp is not null} blurred={blurred is not null}");
                            return;
                        }

                        if (!_pageAlive || _hostsFrozen || pageGeneration != Volatile.Read(ref _pageGeneration) ||
                            !string.Equals(_channelId, channelId, StringComparison.OrdinalIgnoreCase) ||
                            !VM.IsMstscaxMode || MstscaxVisibilityGate.IsSuspended)
                            return;

                        VM.TryPublishSurfaceFreeze(capture, sharp, blurred);
                    }
                    catch (Exception ex)
                    {
                        FailureLog.Write("rdp-freeze.apply-cache", ex,
                            level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                        App.ViewModel.AppendLog($"[缓存] UI 段异常 {ex.GetType().Name}: {ex.Message}");
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _cacheBusy, 0);
                    }
                });

                if (!queued)
                {
                    Interlocked.Exchange(ref _cacheBusy, 0);
                }
            });
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-freeze.refresh-cache", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            App.ViewModel.AppendLog($"[缓存] 刷新异常 {ex.GetType().Name}: {ex.Message}");
            Interlocked.Exchange(ref _cacheBusy, 0);
        }
    }

    /// <summary>缓存刷新是否在跑（1 = 在跑）。</summary>
    private int _cacheBusy;

    /// <summary>抓一块区域成独立位图（调用方 Dispose），给后台线程用。</summary>
    private static Bitmap? CaptureScreenSnapshot(Rectangle bounds, IntPtr hwnd)
    {
        // 优先取**窗口内容**：PrintWindow 画的是窗口自己的东西，不会把盖在上面的
        // 其他应用一起拍进来。mstscax 是 D3D 渲染，这条路常返回空白 —— 那时才退回屏幕像素。
        // 尺寸要与 bounds 对得上才用（PrintWindow 取客户区，和窗口矩形可能差几个像素）。
        if (hwnd != IntPtr.Zero)
        {
            var direct = MstscaxFrameProbe.CaptureWindowContent(hwnd);
            if (direct is not null
                && Math.Abs(direct.Width - bounds.Width) <= 4
                && Math.Abs(direct.Height - bounds.Height) <= 4)
            {
                return direct;
            }

            direct?.Dispose();
        }

        try
        {
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                return null;
            }

            var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            using var graphics = Graphics.FromImage(bitmap);
            graphics.CopyFromScreen(bounds.X, bounds.Y, 0, 0,
                new Size(bounds.Width, bounds.Height), CopyPixelOperation.SourceCopy);
            return bitmap;
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-freeze.capture-screen", error, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return null;
        }
    }

    /// <summary>画面区尺寸变了（拖边框 / 拖分隔条）→ 进入冻结。</summary>
    private void OnMstscaxAnchorSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!_pageAlive || !VM.IsMstscaxMode || _hostsFrozen)
        {
            return;
        }

        FreezeWithCache();
    }

    /// <summary>进冻结：立刻藏宿主 + 显示缓存（清晰 → 淡入模糊）。全是同步操作，零延迟。</summary>
    private void FreezeWithCache()
    {
        if (!VM.TryReadSurfaceFreeze(_channelId, out var frame)) return;

        _hostsFrozen = true;
        _displayedFreeze = frame;

        ShowFreezeTransition(frame.Sharp, frame.Blurred);

        // ⚠️ 必须走 VM 的 SetMstscaxBounds(visible:false)，不能自己调 ShowWindow：
        // MstscaxSurface 内部用 _hostHidden 记录「我隐藏过」，解冻时靠它决定要不要 ShowWindow。
        // 绕过状态机的话 _hostHidden 仍是 false，解冻时它就认为「本来就可见」，
        // 不执行恢复 —— 宿主永远藏着（2026-11-29 单通道拖动后黑屏的根因）。
        VM.SetMstscaxBounds(_channelId,
            App.MainWindow?.NativeHandle ?? IntPtr.Zero,
            0, 0, 0, 0,
            visible: false);

        App.ViewModel.AppendLog("[冻结] 进入冻结，宿主已隐藏（走状态机）");

        StartFreezeKeyWatcher();
    }

    /// <summary>
    /// 回到页面时的过渡：先铺「模糊 + 清晰」两层缓存，再让模糊层淡出（800ms），
    /// 露出清晰缓存；完成后把画面交给真实宿主（两者内容一致，看不出切换）。
    /// </summary>
    private void BeginReturnTransition(int pageGeneration)
    {
        if (!VM.TryReadSurfaceFreeze(_channelId, out var cache))
        {
            return;
        }

        _displayedFreeze = cache;
        MstscaxSharpFrame.Source = cache.Sharp;
        MstscaxSharpFrame.Opacity = 1;
        MstscaxSharpFrame.Visibility = Visibility.Visible;

        MstscaxFreezeFrame.Source = cache.Blurred;
        MstscaxFreezeFrame.Opacity = 1;
        MstscaxFreezeFrame.Visibility = Visibility.Visible;

        MstscaxAnchor.Visibility = Visibility.Visible;

        // 过渡期间宿主保持隐藏，否则它会盖住这两层（airspace）
        _hostsFrozen = true;

        _freezeTransition?.Stop();
        var fade = new DoubleAnimation
        {
            From = 1,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(800)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(fade, MstscaxFreezeFrame);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var board = new Storyboard();
        board.Children.Add(fade);
        board.Completed += (_, _) =>
        {
            if (!_pageAlive || pageGeneration != Volatile.Read(ref _pageGeneration) || !ReferenceEquals(_freezeTransition, board))
            {
                return;
            }

            _hostsFrozen = false;
            HideFreezeTransition();
            SyncMstscaxBounds();
        };

        _freezeTransition = board;
        board.Begin();
    }

    /// <summary>退出冻结：撤静态帧，宿主摆回画面区。</summary>
    private void UnfreezeHosts()
    {
        if (!_hostsFrozen)
        {
            return;
        }

        // 先置位：下面任何一步抛异常都不会让状态卡在「冻结中」
        _hostsFrozen = false;
        App.ViewModel.AppendLog("[冻结] 解冻开始");

        // 撤静态帧与恢复宿主**分开兜**：动画 Stop() 在页面卸载 / 动画已完成时可能抛，
        // 一次异常就会跳过后面的 SyncMstscaxBounds —— 表现就是画面永久黑着不回来。
        try
        {
            HideFreezeTransition();
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-freeze.clear-still", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            App.ViewModel.AppendLog($"[冻结] 撤静态帧异常：{ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            // 宿主是在隐藏状态下被挪过的，位置缓存不可信
            VM.GetMstscaxSurface(_channelId)?.InvalidateBoundsCache();
            SyncMstscaxBounds();
            App.ViewModel.AppendLog($"[冻结] 解冻完成，宿主 0x{VM.GetMstscaxSurface(_channelId)?.HostHwnd.ToInt64():X}");
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-freeze.resume-host", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            App.ViewModel.AppendLog($"[冻结] 恢复宿主异常：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void StartFreezeKeyWatcher()
    {
        _freezeKeyWatcher ??= DispatcherQueue.CreateTimer();
        _freezeKeyWatcher.Stop();
        _freezeKeyWatcher.Interval = TimeSpan.FromMilliseconds(60);
        _freezeKeyWatcher.IsRepeating = true;
        _freezeKeyWatcher.Tick -= OnFreezeKeyTick;
        _freezeKeyWatcher.Tick += OnFreezeKeyTick;
        _freezeWatchStart = Environment.TickCount64;
        _freezeKeyWatcher.Start();
    }

    private void OnFreezeKeyTick(DispatcherQueueTimer sender, object args)
    {
        if (!_pageAlive || !ReferenceEquals(sender, _freezeKeyWatcher))
        {
            sender.Stop();
            return;
        }

        var stillDown = (GetAsyncKeyState(VkLeftButton) & 0x8000) != 0;
        if (stillDown && Environment.TickCount64 - _freezeWatchStart < 8000)
        {
            return;
        }

        sender.Stop();
        UnfreezeHosts();
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    private const int VkLeftButton = 0x01;

    /// <summary>先清晰、再淡入模糊（280ms）。</summary>
    private void ShowFreezeTransition(ImageSource sharp, ImageSource blurred)
    {
        _freezeTransition?.Stop();
        _freezeTransition = null;

        MstscaxSharpFrame.Source = sharp;
        MstscaxSharpFrame.Opacity = 1;
        MstscaxSharpFrame.Visibility = Visibility.Visible;

        MstscaxFreezeFrame.Source = blurred;
        MstscaxFreezeFrame.Opacity = 0;
        MstscaxFreezeFrame.Visibility = Visibility.Visible;

        MstscaxAnchor.Visibility = Visibility.Visible;

        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(280)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(fade, MstscaxFreezeFrame);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var pageGeneration = Volatile.Read(ref _pageGeneration);
        var board = new Storyboard();
        board.Children.Add(fade);
        board.Completed += (_, _) =>
        {
            if (!_pageAlive || pageGeneration != Volatile.Read(ref _pageGeneration) || !ReferenceEquals(_freezeTransition, board))
            {
                return;
            }

            MstscaxSharpFrame.Visibility = Visibility.Collapsed;
            MstscaxSharpFrame.Source = null;
        };

        _freezeTransition = board;
        board.Begin();
    }

    private void HideFreezeTransition()
    {
        _displayedFreeze = null;
        _freezeTransition?.Stop();
        _freezeTransition = null;

        MstscaxSharpFrame.Visibility = Visibility.Collapsed;
        MstscaxSharpFrame.Source = null;
        MstscaxSharpFrame.Opacity = 1;

        MstscaxFreezeFrame.Visibility = Visibility.Collapsed;
        MstscaxFreezeFrame.Source = null;
        MstscaxFreezeFrame.Opacity = 0;
    }

    /// <summary>抓屏幕一块区域到复用缓冲区（返回的对象不要 Dispose）。</summary>
    private Bitmap? CaptureRegion(Rectangle bounds)
    {
        try
        {
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                return null;
            }

            if (_captureBuffer is null ||
                _captureBuffer.Width != bounds.Width ||
                _captureBuffer.Height != bounds.Height)
            {
                _captureBuffer?.Dispose();
                _captureBuffer = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            }

            using var graphics = Graphics.FromImage(_captureBuffer);
            graphics.CopyFromScreen(bounds.X, bounds.Y, 0, 0,
                new Size(bounds.Width, bounds.Height), CopyPixelOperation.SourceCopy);
            return _captureBuffer;
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-freeze.capture-region", error, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return null;
        }
    }

    /// <summary>裁 + 缩到 1/2，生成清晰与模糊两张 PNG。</summary>
    private static (byte[] Sharp, byte[] Blurred)? CropAndEncodeFreezePair(Bitmap source, Rectangle rect)
    {
        try
        {
            var sourceRect = Rectangle.Intersect(rect, new Rectangle(0, 0, source.Width, source.Height));
            if (sourceRect.Width < 8 || sourceRect.Height < 8)
            {
                return null;
            }

            var width = Math.Max(8, sourceRect.Width / 2);
            var height = Math.Max(8, sourceRect.Height / 2);

            using var small = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(small))
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.DrawImage(source, new Rectangle(0, 0, width, height), sourceRect, GraphicsUnit.Pixel);
            }

            byte[] sharp;
            using (var stream = new MemoryStream())
            {
                small.Save(stream, ImageFormat.Png);
                sharp = stream.ToArray();
            }

            BoxBlur(small, radius: 6, passes: 3);
            using (var stream = new MemoryStream())
            {
                small.Save(stream, ImageFormat.Png);
                return (sharp, stream.ToArray());
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-freeze.crop-encode", error, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return null;
        }
    }

    /// <summary>三次箱式模糊近似高斯（原地，滑动窗口 O(1)/像素）。</summary>
    private static void BoxBlur(Bitmap bitmap, int radius, int passes)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;
        if (width <= 1 || height <= 1 || radius <= 0)
        {
            return;
        }

        radius = Math.Min(radius, Math.Min(width, height) / 2);
        if (radius <= 0)
        {
            return;
        }

        var rect = new Rectangle(0, 0, width, height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            var stride = data.Stride;
            var buffer = new byte[stride * height];
            Marshal.Copy(data.Scan0, buffer, 0, buffer.Length);

            var scratch = new byte[buffer.Length];
            for (var pass = 0; pass < passes; pass++)
            {
                BlurAxis(buffer, scratch, width, height, stride, radius, horizontal: true);
                BlurAxis(scratch, buffer, width, height, stride, radius, horizontal: false);
            }

            Marshal.Copy(buffer, 0, data.Scan0, buffer.Length);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private static void BlurAxis(byte[] source, byte[] destination, int width, int height, int stride, int radius, bool horizontal)
    {
        var window = radius * 2 + 1;

        if (horizontal)
        {
            for (var y = 0; y < height; y++)
            {
                var rowStart = y * stride;
                for (var channel = 0; channel < 4; channel++)
                {
                    var sum = 0;
                    for (var k = -radius; k <= radius; k++)
                    {
                        var x = Math.Clamp(k, 0, width - 1);
                        sum += source[rowStart + x * 4 + channel];
                    }

                    for (var x = 0; x < width; x++)
                    {
                        destination[rowStart + x * 4 + channel] = (byte)(sum / window);

                        var outX = Math.Clamp(x - radius, 0, width - 1);
                        var inX = Math.Clamp(x + radius + 1, 0, width - 1);
                        sum += source[rowStart + inX * 4 + channel] - source[rowStart + outX * 4 + channel];
                    }
                }
            }
        }
        else
        {
            for (var x = 0; x < width; x++)
            {
                for (var channel = 0; channel < 4; channel++)
                {
                    var sum = 0;
                    for (var k = -radius; k <= radius; k++)
                    {
                        var y = Math.Clamp(k, 0, height - 1);
                        sum += source[y * stride + x * 4 + channel];
                    }

                    for (var y = 0; y < height; y++)
                    {
                        destination[y * stride + x * 4 + channel] = (byte)(sum / window);

                        var outY = Math.Clamp(y - radius, 0, height - 1);
                        var inY = Math.Clamp(y + radius + 1, 0, height - 1);
                        sum += source[inY * stride + x * 4 + channel] - source[outY * stride + x * 4 + channel];
                    }
                }
            }
        }
    }

    /// <summary>PNG 字节 → XAML 位图。</summary>
    private static async Task<BitmapImage?> DecodeFreezeImageAsync(byte[] png)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(png);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }

            stream.Seek(0);
            var image = new BitmapImage();
            await image.SetSourceAsync(stream);
            return image;
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-freeze.decode-image", error, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return null;
        }
    }

    // ---------------- 交互 ----------------

    private void OnConnectPreviewClicked(object sender, RoutedEventArgs e)
    {
        RefreshSurface();
        SyncMstscaxBounds();
        var scale = XamlRoot?.RasterizationScale ?? 1.0;
        var width = (int)Math.Round(MstscaxAnchor.ActualWidth * scale);
        var height = (int)Math.Round(MstscaxAnchor.ActualHeight * scale);
        VM.ConnectChannelSurface(_channelId, width, height);
    }

    private void OnOpenBridgeClicked(object sender, RoutedEventArgs e)
    {
        VM.OpenRdpPageBridge(_session, _channelId);
    }

    private void OnCellConnect(object? sender, string channelId)
        => VM.ConnectChannelSurface(channelId);

    /// <summary>「断开」：只释放该通道的内嵌连接，目标会话与代理照常保留。</summary>
    private void OnCellDisconnect(object? sender, string channelId)
    {
        VM.DisposeSurface(channelId);
        RefreshSurface();
        RaiseAllChanged();
    }

    /// <summary>「全屏」：新窗口接管本通道的内嵌连接（键盘一并接管，F11 退出）。</summary>
    private void OnCellFullScreen(object? sender, string channelId) => _fullScreen?.Toggle();

    /// <summary>「弹出窗口」：把这路画面交到一个普通独立窗口，用户自己摆放。</summary>
    private void OnCellPopOut(object? sender, string channelId) => PopOutSurface(channelId);

    private void PopOutSurface(string channelId)
    {
        var client = VM.GetSurfaceClient(channelId);
        if (client is null)
        {
            return;
        }

        var windowTarget = SurfaceIdentity.NewWindowTarget();
        if (!SurfaceWindowLease.Shared.TryAcquire(channelId, client.ConnectionInstance, windowTarget,
                out var leaseOwner))
        {
            VM.AppendLog($"[通道：{VM.ChannelDisplayName(channelId)}] 这路画面已经在独立窗口里了。");
            return;
        }

        var pageGeneration = Volatile.Read(ref _pageGeneration);
        RdpChannelWindow? window = null;
        try
        {
            // 顺序要紧：先把本格让出来（解挂），再让新窗口接管同一个 client，
            // 否则两个渲染器会同时挂在一条会话上互相打架。
            VM.MarkSurfacePoppedOut(channelId, true);
            RefreshSurface();

            var createdWindow = new RdpChannelWindow(client, channelId, windowTarget);
            window = createdWindow;
            createdWindow.Closed += (_, _) => OnPopOutWindowClosed(
                channelId, client.ConnectionInstance, windowTarget, leaseOwner, createdWindow, pageGeneration);
            createdWindow.Activate();
            VM.AppendLog($"[通道：{VM.ChannelDisplayName(channelId)}] 画面已弹出到独立窗口。");
        }
        catch (Exception error)
        {
            FailureLog.Write("surface-popout.open", error, channelId);
            try { window?.Close(); }
            catch (Exception closeError)
            {
                FailureLog.Write("surface-popout.close-failed-open", closeError, channelId);
            }
            FinishPopOutWindowClosed(channelId, client.ConnectionInstance, windowTarget, leaseOwner,
                window, pageGeneration);
        }
    }

    private void OnPopOutWindowClosed(string channelId, long connectionInstance, string windowTarget,
        object leaseOwner, RdpChannelWindow window, int pageGeneration)
    {
        FinishPopOutWindowClosed(channelId, connectionInstance, windowTarget, leaseOwner, window, pageGeneration);
    }

    private void FinishPopOutWindowClosed(string channelId, long connectionInstance, string windowTarget,
        object leaseOwner, RdpChannelWindow? window, int pageGeneration)
    {
        if (window is not null)
        {
            try { window.DetachView(); }
            catch (Exception error)
            {
                FailureLog.Write("surface-popout.detach-view", error, channelId);
            }
        }

        var releasedTarget = window?.WindowTarget ?? windowTarget;
        SurfaceWindowLease.Shared.Release(
            channelId, connectionInstance, releasedTarget, leaseOwner, out var connectionStillOwned);

        var currentClient = VM.GetSurfaceClient(channelId);
        if (currentClient?.ConnectionInstance == connectionInstance && !connectionStillOwned)
            VM.MarkSurfacePoppedOut(channelId, false);

        if (_pageAlive && pageGeneration == Volatile.Read(ref _pageGeneration))
        {
            try { RefreshSurface(); }
            catch (Exception error)
            {
                FailureLog.Write("surface-popout.refresh-after-close", error, channelId);
            }
        }
    }

    /// <summary>
    /// 运行信息栏的收起 / 展开。
    ///
    /// 收起时**整栏一起收窄**（不只是隐藏列表）：这个栏在画面右边，留着 360px 的空白
    /// 等于白占画面宽度。窄栏里只留一个图标 —— 所以宽度不能收成 0，
    /// 否则那个图标跟着消失，就再也点不回来了。
    ///
    /// 宽度变化走动画（<see cref="AnimateEventsColumnWidth"/>），收起 / 展开两个图标
    /// 都固定在同一格里，切换时位置不动，只换箭头方向。
    /// </summary>
    private void OnToggleEventsClicked(object sender, RoutedEventArgs e)
    {
        _eventsCollapsed = !_eventsCollapsed;

        EventsTabs.Visibility = _eventsCollapsed ? Visibility.Collapsed : Visibility.Visible;
        EventsTitle.Visibility = _eventsCollapsed ? Visibility.Collapsed : Visibility.Visible;
        FollowExternalLogsToggle.Visibility = _eventsCollapsed ? Visibility.Collapsed : Visibility.Visible;
        CollapseEventsButton.Visibility = _eventsCollapsed ? Visibility.Collapsed : Visibility.Visible;
        ExpandEventsButton.Visibility = _eventsCollapsed ? Visibility.Visible : Visibility.Collapsed;

        if (_eventsCollapsed)
        {
            // 先让栏滑到窄位，到位后再撤卡片底与内边距 ——
            // 反过来做的话，那一条会先"空掉"再慢慢收，看着像闪了一下。
            AnimateEventsColumnWidth(CollapsedEventsColumnWidth, ApplyCollapsedPanelChrome);
            return;
        }

        // 展开：卡片样式先装回去（否则长出来的是一块透明区域），再让宽度长出来
        ApplyExpandedPanelChrome();
        EventsSplitter.Visibility = Visibility.Visible;
        AnimateEventsColumnWidth(ClampExpandedWidth(ExpandedEventsTargetWidth()));
    }

    /// <summary>展开态的目标宽度：用户拖过的值优先，否则按页面宽度取约 1/3。</summary>
    private double ExpandedEventsTargetWidth()
    {
        var saved = VM.RdpChannelEventsWidth;
        return saved > 0 ? saved : ActualWidth * 0.34;
    }

    /// <summary>把展开宽度钳到有效区间：下限保日志可读，上限保画面不被压没。</summary>
    private double ClampExpandedWidth(double width) => Math.Clamp(
        width,
        ExpandedEventsColumnWidthMin,
        Math.Min(ExpandedEventsColumnWidthMax, Math.Max(ExpandedEventsColumnWidthMin, ActualWidth * 0.6)));

    /// <summary>展开态的外观：卡片底 + 边框 + 对称内边距，全部交给 YomoriCardStyle 与本地的 Padding。</summary>
    private void ApplyExpandedPanelChrome()
    {
        EventsPanel.Padding = ExpandedEventsPanelPadding;
        EventsPanel.ClearValue(Border.BackgroundProperty);
        EventsPanel.ClearValue(Border.BorderThicknessProperty);
    }

    /// <summary>收起态的外观：只留左边 12px 内边距（图标位置与展开态一致），卡片底与边框撤掉。</summary>
    private void ApplyCollapsedPanelChrome()
    {
        EventsPanel.Padding = CollapsedEventsPanelPadding;
        EventsPanel.Background = null;
        EventsPanel.BorderThickness = new Thickness(0);

        // 分隔条此刻拖不动（见 OnSplitterPointerPressed），留着只是多占 8px
        EventsSplitter.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 按当前状态把右栏宽度落到列定义上（无动画）。
    ///
    /// 三个来源按优先级：收起（固定窄条）→ 用户拖过的宽度（存配置里）→ 页面宽度的约 1/3。
    /// 挂在 SizeChanged 上，所以窗口缩放时不会跑出有效范围。**只在页面里生效的前提**是：
    /// 拖动过程中的中间值不走这里（否则每次 SizeChanged 都会被"用户宽度"覆盖回去，
    /// 手指一拖就弹回原位）。
    /// </summary>
    private void ApplyEventsColumnWidth()
    {
        // 窗口缩放 / 重新布局时以最终值为准，进行中的动画让位（否则它会和新的目标值打架）
        StopEventsWidthAnimation();

        if (_eventsCollapsed)
        {
            ApplyCollapsedPanelChrome();
            SetEventsColumnWidth(CollapsedEventsColumnWidth);
            return;
        }

        ApplyExpandedPanelChrome();
        EventsSplitter.Visibility = Visibility.Visible;
        SetEventsColumnWidth(ExpandedEventsTargetWidth());
    }

    /// <summary>
    /// 逐帧把列宽从当前值动画到目标值（ease-out cubic，180ms）。
    ///
    /// <para>为什么逐帧写列宽而不做 XAML 动画：<c>ColumnDefinition.Width</c> 不是依赖属性，
    /// Storyboard 动不了；而动画 Visual 的尺寸只会让内容溢出到画面上 —— 这里要的是
    /// **画面真的变宽**，只能改布局。</para>
    ///
    /// <para>逐帧写 <see cref="GridLength"/> 会触发布局，但一次动画只有十来帧、
    /// 每次只算一列，代价可以忽略。</para>
    /// </summary>
    /// <param name="target">目标宽度（px）。</param>
    /// <param name="onCompleted">动画到位后执行（放在这里是为了"缩完再撤样式"）。</param>
    private void AnimateEventsColumnWidth(double target, Action? onCompleted = null)
    {
        StopEventsWidthAnimation();

        var from = EventsColumn?.Width.IsAbsolute == true ? EventsColumn.Width.Value : 0;
        if (Math.Abs(target - from) < 1)
        {
            SetEventsColumnWidthRaw(target);
            onCompleted?.Invoke();
            return;
        }

        _animFromWidth = from;
        _animToWidth = target;
        _animStartedAt = DateTimeOffset.UtcNow;
        _animCompleted = onCompleted;

        var timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(16);
        timer.IsRepeating = true;
        timer.Tick += (_, _) => OnEventsWidthAnimationTick();
        _eventsWidthAnimator = timer;
        timer.Start();
    }

    private void OnEventsWidthAnimationTick()
    {
        var elapsed = (DateTimeOffset.UtcNow - _animStartedAt).TotalSeconds;
        var progress = Math.Clamp(elapsed / EventsWidthAnimationSeconds, 0, 1);
        var eased = 1 - Math.Pow(1 - progress, 3);

        SetEventsColumnWidthRaw(_animFromWidth + (_animToWidth - _animFromWidth) * eased);

        if (progress < 1)
        {
            return;
        }

        var completed = _animCompleted;
        StopEventsWidthAnimation();
        completed?.Invoke();
    }

    /// <summary>停掉进行中的宽度动画（重复点击、窗口缩放、页面离开都要停）。</summary>
    private void StopEventsWidthAnimation()
    {
        if (_eventsWidthAnimator is { } timer)
        {
            timer.Stop();
            _eventsWidthAnimator = null;
        }

        _animCompleted = null;
    }

    /// <summary>动画专用的写入口：绕过钳制，保留帧间的小数宽度。</summary>
    private void SetEventsColumnWidthRaw(double width)
    {
        if (EventsColumn is null)
        {
            return;
        }

        if (Math.Abs(EventsColumn.Width.Value - width) >= 0.1)
        {
            EventsColumn.Width = new GridLength(width);
        }
    }

    /// <summary>
    /// 右栏宽度的唯一出口：先按窗口实际宽度钳制再写列定义。
    /// 下限保底是为了 TabView 里的日志行不至于挤成一列字，
    /// 上限取「页面宽度的 60%」与绝对上限的较小值 —— 窗口窄的时候不能把画面压没。
    /// </summary>
    private void SetEventsColumnWidth(double width)
    {
        if (EventsColumn is null)
        {
            return;
        }

        var clamped = _eventsCollapsed ? CollapsedEventsColumnWidth : ClampExpandedWidth(width);

        if (Math.Abs(EventsColumn.Width.Value - clamped) >= 0.5)
        {
            EventsColumn.Width = new GridLength(clamped);
        }
    }

    private void OnSplitterPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // 收起状态下不拖：右栏只剩一条窄条，拖动没有意义，还会和「展开」按钮抢事件
        if (_eventsCollapsed || !EventsSplitter.CapturePointer(e.Pointer))
        {
            return;
        }

        _dragStartWidth = EventsColumn.Width.Value;
        _dragStartPointerX = e.GetCurrentPoint(this).Position.X;
        e.Handled = true;
    }

    private void OnSplitterPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragStartWidth is not double start)
        {
            return;
        }

        // 指针往右 = 分隔条往右 = 右栏变窄，所以是"起点宽度 - 位移"
        var x = e.GetCurrentPoint(this).Position.X;
        SetEventsColumnWidth(start - (x - _dragStartPointerX));
        e.Handled = true;
    }

    private void OnSplitterPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragStartWidth is null)
        {
            return;
        }

        _dragStartWidth = null;
        EventsSplitter.ReleasePointerCapture(e.Pointer);
        e.Handled = true;

        // 松手才落盘：拖动过程中每一帧都写 config.json 是不可接受的（每帧一次磁盘 IO）
        var width = (int)Math.Round(EventsColumn.Width.Value);
        if (!VM.TrySaveRdpChannelEventsWidth(width))
            SetEventsColumnWidth(ExpandedEventsTargetWidth());
    }

    private void OnClearExternalLogsClicked(object sender, RoutedEventArgs e)
    {
        _clearThroughSeq = (_session?.ExternalLogs ?? _emptyExternalLogs).Select(l => l.Seq).DefaultIfEmpty(0).Max();
        _externalLogRows.Clear();
    }

    private void OnFollowExternalLogsChanged(object sender, RoutedEventArgs e)
    {
        if (FollowExternalLogsToggle?.IsOn == true)
        {
            ScrollExternalLogsToBottom();
        }
    }

    private void OnEventsTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.OfType<TabViewItem>().Contains(ExternalLogsTab) && FollowExternalLogsToggle?.IsOn == true)
        {
            ScrollExternalLogsToBottom();
        }
    }

    private void OnLogPointerWheel(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(ExternalLogList).Properties.MouseWheelDelta > 0)
            FollowExternalLogsToggle.IsOn = false;
    }

    private void OnLogKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is Windows.System.VirtualKey.Up or Windows.System.VirtualKey.PageUp or Windows.System.VirtualKey.Home)
            FollowExternalLogsToggle.IsOn = false;
    }

    private void OnLogLevelChanged(object sender, SelectionChangedEventArgs e) => SyncExternalLogs();

    private void SyncExternalLogs()
    {
        if (ExternalLogList is null) return;
        var source = _session?.ExternalLogs ?? _emptyExternalLogs;
        var commandId = source.FirstOrDefault()?.CommandId ?? _session?.CommandId ?? string.Empty;
        if (!ReferenceEquals(_renderedLogSession, _session) || commandId != _renderedCommandId)
        {
            _renderedLogSession = _session;
            _renderedCommandId = commandId;
            _clearThroughSeq = 0;
            _externalLogRows.Clear();
        }
        var level = (LogLevelFilter?.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        var rows = source.Where(l => l.Seq > _clearThroughSeq &&
            (level == "all" || l.Level == level || level == "warn" && l.Level == "error"))
            .Select(l => new RdpLogRow(l)).ToList();
        // Incremental reconciliation preserves the user's scroll position while following is off.
        var desired = rows.Select(r => r.Seq).ToHashSet();
        for (var i = _externalLogRows.Count - 1; i >= 0; i--)
            if (!desired.Contains(_externalLogRows[i].Seq)) _externalLogRows.RemoveAt(i);
        for (var i = 0; i < rows.Count; i++)
            if (i >= _externalLogRows.Count || _externalLogRows[i].Seq != rows[i].Seq)
                _externalLogRows.Insert(i, rows[i]);
        if (FollowExternalLogsToggle?.IsOn == true && ReferenceEquals(EventsTabs?.SelectedItem, ExternalLogsTab))
            ScrollExternalLogsToBottom();
    }

    private void ScrollExternalLogsToBottom()
    {
        if (ExternalLogList is null || ExternalLogList.Items.Count == 0)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (ExternalLogList.Items.Count > 0)
            {
                ExternalLogList.ScrollIntoView(ExternalLogList.Items[ExternalLogList.Items.Count - 1]);
            }
        });
    }

    /// <summary>全屏状态变化：切本格的按钮文案（画面本身由协调器挂起/恢复渲染）。</summary>
    private void OnFullScreenStateChanged(bool active) => Cell0.SetFullScreenActive(active);
}
