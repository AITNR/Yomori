// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Threading.Tasks;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Streams;
using Yomori.Services;
using Yomori.Models;
using Yomori.ViewModels;

namespace Yomori.Views;

/// <summary>
/// 「会话通道」的多画面页（计划书 docs/channel-menu-multiview-plan.md §4.2）：
/// 左侧菜单点父项「会话通道」或子项「多画面（全部通道）」进来的**全部通道同屏**页面。
///
/// 网格逻辑原先长在 <see cref="RdpChannelPage"/> 里、还要靠一个「单画面 / 多画面」开关切换 ——
/// "在一条通道里看全部通道"本身概念就是拧的，现在整块搬到这里，通道页只管自己那一路。
///
/// <list type="bullet">
/// <item>网格 2×2、每页最多 4 格（4 路同时渲染是有意的上限），>4 分页；</item>
/// <item>列出的通道 = 配置里启用中的 + 本轮在跑的（见 <see cref="MainViewModel.SurfaceGridChannelIds"/>），
///       没连接的格子会给「连接到这条通道」，所以不跑任务时也能先看画面；</item>
/// <item>每格可以独立全屏，页头可注销已连接的会话。</item>
/// </list>
/// </summary>
public sealed partial class RdpMultiViewPage : Page
{
    /// <summary>网格每页的格数（2×2）。</summary>
    private const int GridPageSize = 4;

    private readonly List<RdpSurfaceCell> _cells = new();

    /// <summary>槽位号 → 格子。<see cref="_cells"/> 的顺序是控件创建顺序，不等于槽位。</summary>
    private readonly List<RdpSurfaceCell> _slotCells = new();

    /// <summary>格子 → 槽位号。格子跟着通道走之后，槽位与控件下标不再等价。</summary>
    private readonly Dictionary<RdpSurfaceCell, int> _slotOf = new();

    private DispatcherQueueTimer? _refreshTimer;
    private IntPtr HostHwnd => App.MainWindow?.NativeHandle ?? IntPtr.Zero;

    /// <summary>本页是否还挂在可视树里（弹出窗口关闭回调据此决定要不要立即刷界面）。</summary>
    private bool _pageAlive;

    /// <summary>分页页码（0 起）。</summary>
    private int _gridPage;

    /// <summary>翻页时才给网格播入场动画；1Hz 重排不播（否则每秒闪一次）。</summary>
    private bool _animateNextLayout;

    /// <summary>网格入场动画挂字段保活（Storyboard 不自持引用）。</summary>
    private Storyboard? _surfaceLayoutBoard;

    // M1：布局模式、菜单与签名去重。
    private string _layoutMode = WindowConfig.SurfaceLayoutAuto;
    private string _effectiveLayoutMode = WindowConfig.SurfaceLayoutAuto;
    private bool _narrowDegraded;
    private string _modeBeforeNarrow = WindowConfig.SurfaceLayoutAuto;
    private string CurrentLayoutMode => _effectiveLayoutMode;
    private string _lastLayoutSignature = string.Empty;
    private ListView? _layoutModeList;
    private Flyout? _layoutFlyout;
    private readonly Dictionary<string, FontIcon> _layoutChecks = new(StringComparer.Ordinal);
    private bool _syncingLayoutList;
    private Storyboard? _layoutFlyoutStoryboard;

    // M2：分隔条拖动与冻结。
    private bool _splitterDragging;
    private bool _splitterPressing;
    private bool _splitterFrozen;
    private SplitterThumbOrientation _splitterOrientation;
    private uint _splitterPointerId;
    private double _splitterStartRatio;
    private double _splitterStartPosition;
    private double _splitterLastRatio;
    private bool _splitterBlocked;

    // M3：槽位交换拖动与窄窗降级。
    private bool _swapDragging;
    private bool _swapFrozen;
    private int _swapFrom = -1;
    private int _swapTo = -1;
    private uint _swapPointerId;
    private double _swapStartX;
    private double _swapStartY;
    private FrameworkElement? _swapDragElement;
    private TranslateTransform? _swapTransform;

    /// <summary>
    /// 每格上一次同步给宿主的屏幕矩形（物理像素）。
    /// <see cref="OnLayoutUpdatedForHosts"/> 每帧都会来一次，靠它把「没变化」的帧短路掉。
    /// </summary>
    private readonly Dictionary<string, (int X, int Y, int Width, int Height)> _hostRectCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 画面缓存：通道 → 压到 1/8 的静态帧。运行时每 750ms 刷新一次，
    /// 拖动时直接拿最近一张显示 —— 不用现场抓帧，所以拖动首帧零延迟。
    /// </summary>
    private readonly Dictionary<string, ImageSource> _freezeCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>清晰缓存：拖动过渡的第一帧用它（然后淡入模糊版）。</summary>
    private readonly Dictionary<string, ImageSource> _sharpCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>画面缓存刷新定时器（只有 mstscax 模式、有画面时才跑）。</summary>
    private DispatcherQueueTimer? _cacheTimer;

    /// <summary>是否处于「拖动冻结」：宿主已藏，格子里显示缓存的静态帧。</summary>
    private bool _hostsFrozen;

    /// <summary>拖动期间盯着左键的定时器（松开才解冻）。</summary>
    private DispatcherQueueTimer? _keyWatcher;

    /// <summary>本次冻结开始的时刻，用于 8 秒兜底。</summary>
    private long _freezeWatchStart;

    private readonly Dictionary<(string Phase, int? Slot), FailureLog.RepeatedFailure> _freezeCacheFailures = new();
    private readonly Dictionary<int, IntPtr> _freezeCacheWindowBySlot = new();
    private int _freezeCacheGeneration;
    private int _cacheBusy;

    private readonly record struct FreezeAttempt(int Generation, string Correlation);

    private sealed record FreezeCell(int Slot, RdpSurfaceCell Cell, string ChannelId, IMstscaxSurface Surface,
        IntPtr ControlHwnd, Rectangle Content, Rectangle Window);

    public RdpMultiViewPage()
    {
        InitializeComponent();

        _cells.AddRange(new[] { Cell0, Cell1, Cell2, Cell3 });
        foreach (var cell in _cells)
        {
            // 同通道页：把画面诊断日志接进运行日志，否则多画面下看不出渲染路径
            cell.View.DiagnosticLog = App.ViewModel.AppendLog;
            cell.ShowFullScreenButton = true;
            _embeddedFullScreens.Add(cell, new RdpFullScreenCoordinator(cell.View, VM.AppendLog, listenForHostToggle: false));
            cell.PopOutRequested += OnCellPopOut;
            cell.FullScreenRequested += OnCellFullScreen;
            cell.CaptureView.FullScreenToggleRequested += (_, _) =>
                MstscaxCaptureWindow.Show(cell.ChannelId, cell.CaptureView, fullScreen: true, OnSurfaceRefreshRequested);
            cell.DisconnectRequested += OnCellDisconnect;
            cell.ConnectRequested += OnCellConnect;
            cell.MstscaxLockRequested += OnCellMstscaxLock;
            cell.SwapGripPressed += OnSwapGripPressed;
            cell.SwapGripMoved += OnSwapGripMoved;
            cell.SwapGripReleased += OnSwapGripReleased;
            cell.SwapGripCanceled += OnSwapGripCanceled;
            cell.PromoteRequested += OnCellPromoteRequested;
            cell.KeyDown += OnCellKeyDown;
        }

        _layoutMode = WindowConfig.NormalizeSurfaceLayoutMode(VM.Config.Window.SurfaceLayoutMode);
        _effectiveLayoutMode = _layoutMode;
        _modeBeforeNarrow = _layoutMode;
        InitializeLayoutPicker();
        LayoutButtonText.Text = $"布局：{LayoutModeLabel(_layoutMode)}";
        AutomationProperties.SetName(LayoutButton, $"布局，当前{LayoutModeLabel(_layoutMode)}");
        LayoutButton.TabIndex = 1;
        ConnectAllButton.TabIndex = 2;
        ChannelManagerButton.TabIndex = 3;
        LogoffButton.TabIndex = 4;
        VerticalSplitter.TabIndex = 100;
        HorizontalSplitter.TabIndex = 101;
        PrevPageButton.TabIndex = 110;
        NextPageButton.TabIndex = 111;
        for (var i = 0; i < _cells.Count; i++)
        {
            _cells[i].SetOsdTabIndices(10 + i * 10);
        }
        SurfaceLayout.SizeChanged += (_, _) =>
        {
            ApplyNarrowLayoutPolicy();
            ApplyRatios();
        };
        UpdateSplitterVisibility();

        // SurfaceRefreshRequested 改在 OnNavigatedTo 成对订阅：OnNavigatedFrom 会退订，
        // 只在构造函数订一次的话，切页回来后这条即时刷新就永久失效。
    }

    private void OnSurfaceRefreshRequested()
        => DispatcherQueue.TryEnqueue(() =>
        {
            if (_pageAlive)
            {
                SyncLayoutModeFromModel();
                LayoutSurfaces();
            }
        });

    private void OnEmbedClientChanged()
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            if (_pageAlive)
            {
                LayoutSurfaces();
            }
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_pageAlive)
            {
                LayoutSurfaces();
            }
        });
    }

    private static MainViewModel VM => App.ViewModel;

    // ---------------- 生命周期 ----------------

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _gridPage = 0;
        ActivateSurfaces();
    }

    private void ActivateSurfaces()
    {
        if (_pageAlive) return;
        // 与 OnNavigatedFrom 成对：先退后订保证重复导航时也只订一次。
        VM.SurfaceRefreshRequested -= OnSurfaceRefreshRequested;
        VM.SurfaceRefreshRequested += OnSurfaceRefreshRequested;
        VM.EmbedClientChanged -= OnEmbedClientChanged;
        VM.EmbedClientChanged += OnEmbedClientChanged;

        _pageAlive = true;
        SyncLayoutModeFromModel();
        LayoutSurfaces();

        // 拖动窗口边框 / 拖分隔条时，XAML 每帧重排，但原生宿主（mstscax 是真实 HWND）
        // 只靠 1Hz 定时器同步 → 画面明显滞后，会越出格子甚至压住相邻格。
        // 挂到 LayoutUpdated 上：每帧布局结束后立即重定位，且只在矩形真的变了才动手。
        LayoutUpdated -= OnLayoutUpdatedForHosts;
        LayoutUpdated += OnLayoutUpdatedForHosts;

        // 尺寸一变就进冻结（用缓存帧顶住，零延迟）
        foreach (var cell in _cells)
        {
            cell.MstscaxHostTarget.SizeChanged -= OnHostSizeChanged;
            cell.MstscaxHostTarget.SizeChanged += OnHostSizeChanged;
        }

        StartCacheTimer();

        // 回来时先用各格「离开前那一帧」顶上，再渐变到清晰
        BeginReturnTransitions();

        // 与主控端 1Hz 轮询同节奏刷新展示。重复导航先停掉上一实例，
        // 否则旧定时器不会自动回收，会累积成每拍多次重排。
        _refreshTimer?.Stop();
        _refreshTimer = null;
        _refreshTimer = DispatcherQueue.CreateTimer();
        _refreshTimer.Interval = TimeSpan.FromSeconds(1);
        _refreshTimer.IsRepeating = true;
        _refreshTimer.Tick += (_, _) => LayoutSurfaces();
        _refreshTimer.Start();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        try { CloseCellFullScreens(); }
        catch (Exception error) { FailureLog.Write("surface-freeze.leave-fullscreen", error); }
        try { DeactivateSurfaces(); }
        finally { base.OnNavigatedFrom(e); }
    }

    private void DeactivateSurfaces()
    {
        if (!_pageAlive) return;
        _pageAlive = false;
        RelativeMouseController.Instance.Exit(null);
        lock (_freezeCacheFailures)
        {
            Interlocked.Increment(ref _freezeCacheGeneration);
            foreach (var failure in _freezeCacheFailures.Values) failure.End(recovered: false);
            _freezeCacheFailures.Clear();
            _freezeCacheWindowBySlot.Clear();
        }
        _animateNextLayout = false;
        LayoutUpdated -= OnLayoutUpdatedForHosts;
        _hostRectCache.Clear();

        // 画面宿主是原生窗口，不随 XAML 页面消失 —— 离开前全部藏起来，
        // 否则会留在原屏幕位置，变成盖在下一个页面上的黑块。
        foreach (var cell in _cells) HideMstscaxHost(cell.ChannelId);

        foreach (var cell in _cells)
        {
            cell.MstscaxHostTarget.SizeChanged -= OnHostSizeChanged;
        }

        _cacheTimer?.Stop();
        _cacheTimer = null;
        _keyWatcher?.Stop();
        _keyWatcher = null;
        _freezeCache.Clear();
        _sharpCache.Clear();
        UnfreezeHosts();
        // 页面卸载后动画回调不能再碰控件
        CancelSurfaceLayoutAnimation();
        _refreshTimer?.Stop();
        _refreshTimer = null;
        VM.SurfaceRefreshRequested -= OnSurfaceRefreshRequested;
        VM.EmbedClientChanged -= OnEmbedClientChanged;

        // 只解挂、不断开：会话与画面流照旧，切回来继续用同一个 client
        foreach (var cell in _cells)
        {
            // 布局强制锁只属于「多画面页的缩略格」这一处境：离开页面必须解除，
            // 否则同一条通道在单画面页里也点不动（那种「点了没反应」极难自查）。
            cell.SetLayoutInputLocked(false);
            // 纹理视图随页面销毁自动不可见，但捕获要显式解绑（GPU 资源不能跟着泄漏）
            cell.CaptureView.Detach();
            // mstscax 宿主是真实窗口，离开页面必须藏起来，否则会留在屏幕上
            if (cell.IsMstscaxMode && cell.ChannelId.Length > 0)
            {
                // 藏之前先把模糊帧留在原位：新页面盖上来之前能看到一眼「刚才的画面」
                if (VM.SurfaceFreezeCache.TryGetValue(cell.ChannelId, out var leaving))
                {
                    cell.ShowFreezeTransition(leaving.Sharp, leaving.Blurred);
                }

                HideMstscaxHost(cell.ChannelId);
            }

            cell.SetClient(null);
        }

        // 页面退场：布局强制锁全部收回。逐格 SetLayoutInputLocked(false) 只覆盖当前页的
        // 可见格，字典里其它通道（别的页 / 已折叠）的 true 会留到下次进单画面页才发作。
        VM.ClearMstscaxLayoutLocks();
    }

    // ---------------- 画面网格 ----------------

    /// <summary>
    /// 主窗口收进状态栏时暂停 1Hz 重排。
    ///
    /// <para>窗口隐藏期间各格位的实际尺寸可能变成 0，那一拍纯属白跑；更要紧的是
    /// <see cref="LayoutSurfaces"/> 会去碰画面元素的尺寸与可见性 —— 隐藏时这些值不可信，
    /// 属于"摸到失效对象"的高风险路径（见 MEMORY 里多画面页 1Hz 重排的崩溃记录）。
    /// 只停不拆：会话与画面流都保留，恢复时接着用同一个 client。</para>
    /// </summary>
    public void SuspendRefresh() => _refreshTimer?.Stop();

    /// <summary>主窗口恢复时重启重排，并立刻补一拍（否则要等最多 1 秒画面才对齐）。</summary>
    public void ResumeRefresh()
    {
        if (!_pageAlive)
        {
            return;
        }

        LayoutSurfaces();
        _refreshTimer?.Start();
    }

    /// <summary>
    /// 按当前页摆放格位、挂上各通道的内嵌画面，并刷新角标。
    /// 每拍调用是安全的：<see cref="RdpSurfaceCell.SetClient"/> 对同一实例会短路，不会把画面重挂成闪断。
    /// </summary>
    // ---------------- M1：布局模式入口 ----------------

    private static readonly (string Mode, string Title, string Hint)[] LayoutModeOptions =
    {
        (WindowConfig.SurfaceLayoutAuto, "自动", "按通道数选最合适摆法"),
        (WindowConfig.SurfaceLayoutGrid, "均等网格", "每格等大，整齐排列"),
        (WindowConfig.SurfaceLayoutMain, "主画面 + 小画面", "一路为主，其余缩略"),
        (WindowConfig.SurfaceLayoutLeftRight, "左右分栏", "两路左右并排（仅 2 画面）"),
        (WindowConfig.SurfaceLayoutTopBottom, "上下分栏", "两路上下并排（仅 2 画面）"),
        (WindowConfig.SurfaceLayoutFree, "自由", "拖动分隔条与槽位（M2/M3 才生效）"),
    };

    private static string LayoutModeLabel(string mode) =>
        LayoutModeOptions.FirstOrDefault(option => option.Mode == mode).Title ?? "自动";

    private void InitializeLayoutPicker()
    {
        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            MaxHeight = 360,
            MinWidth = 180,
            MaxWidth = 180,
        };

        foreach (var option in LayoutModeOptions)
        {
            var title = new TextBlock
            {
                Text = option.Title,
                FontSize = 14,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var hint = new TextBlock
            {
                Text = option.Hint,
                FontSize = 11,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                TextWrapping = TextWrapping.Wrap,
            };
            var check = new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 14,
                Visibility = Visibility.Collapsed,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["YomoriUiAccentBrush"],
            };
            _layoutChecks[option.Mode] = check;

            var content = new Grid { ColumnSpacing = 6 };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var texts = new StackPanel { Spacing = 2 };
            texts.Children.Add(title);
            texts.Children.Add(hint);
            Grid.SetColumn(texts, 0);
            content.Children.Add(texts);
            Grid.SetColumn(check, 1);
            content.Children.Add(check);

            var item = new ListViewItem
            {
                Tag = option.Mode,
                Content = content,
                MinHeight = 48,
                Padding = new Thickness(10, 6, 10, 6),
            };
            list.Items.Add(item);
        }

        list.SelectionChanged += (_, _) =>
        {
            if (_syncingLayoutList || list.SelectedItem is not ListViewItem { Tag: string mode })
            {
                return;
            }

            ApplyLayoutMode(mode);
            _layoutFlyout?.Hide();
        };

        var root = new StackPanel { Spacing = 6, Padding = new Thickness(6) };
        root.Children.Add(list);
        root.Children.Add(new TextBlock
        {
            Text = "布局与比例会记住，下次打开保持",
            FontSize = 11,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
            TextWrapping = TextWrapping.Wrap,
        });

        var presenterStyle = new Style(typeof(FlyoutPresenter));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.BackgroundProperty,
            new SolidColorBrush(Windows.UI.Color.FromArgb(0xD9, 0x24, 0x24, 0x28))));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.BorderBrushProperty,
            new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x3A, 0x3A, 0x42))));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.BorderThicknessProperty, new Thickness(1)));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.CornerRadiusProperty, new CornerRadius(8)));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.MinWidthProperty, 180.0));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.MaxWidthProperty, 180.0));

        var flyout = new Flyout
        {
            Content = root,
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft,
            FlyoutPresenterStyle = presenterStyle,
        };
        flyout.Opening += (_, _) => RefreshLayoutPicker();
        flyout.Opened += (_, _) => PlayLayoutFlyoutFade(root);
        _layoutFlyout = flyout;
        _layoutModeList = list;
        LayoutButton.Flyout = flyout;
    }

    private void RefreshLayoutPicker()
    {
        if (_layoutModeList is not { } list)
        {
            return;
        }

        _syncingLayoutList = true;
        var onlyTwo = VM.SurfaceGridChannelIds.Count == 2;
        var narrow = SurfaceLayout.ActualWidth > 0 && SurfaceLayout.ActualWidth < 920;
        foreach (var item in list.Items.OfType<ListViewItem>())
        {
            if (item.Tag is not string mode)
            {
                continue;
            }

            var twoOk = mode is not (WindowConfig.SurfaceLayoutLeftRight or WindowConfig.SurfaceLayoutTopBottom) || onlyTwo;
            var widthOk = !narrow || mode is WindowConfig.SurfaceLayoutAuto
                or WindowConfig.SurfaceLayoutGrid
                or WindowConfig.SurfaceLayoutMain;
            var enabled = twoOk && widthOk;
            item.IsEnabled = enabled;
            ToolTipService.SetToolTip(item,
                !widthOk ? "宽窗口下可用" : !twoOk ? "仅 2 个画面时可用" : null);
            if (_layoutChecks.TryGetValue(mode, out var check))
            {
                check.Visibility = mode == _layoutMode ? Visibility.Visible : Visibility.Collapsed;
            }

            if (mode == _layoutMode)
            {
                list.SelectedItem = item;
            }
        }
        _syncingLayoutList = false;
    }

    private void PlayLayoutFlyoutFade(FrameworkElement root)
    {
        _layoutFlyoutStoryboard?.Stop();
        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            root.Opacity = 1;
            return;
        }

        root.Opacity = 0;
        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, root);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var board = new Storyboard();
        board.Children.Add(fade);
        _layoutFlyoutStoryboard = board;
        board.Begin();
    }

    private void ApplyLayoutMode(string mode)
    {
        mode = WindowConfig.NormalizeSurfaceLayoutMode(mode);
        if (mode == _layoutMode)
        {
            return;
        }

        VM.Config.Window.SurfaceLayoutMode = mode;
        SaveSurfaceLayoutPreference("surface-layout.save-mode");
        SyncLayoutModeFromModel();

        // 换布局也走 FLIP：每格从旧形态插值到新形态，比整块淡入更能说明
        // 「谁被挪到哪了」—— 从 2×2 切到主画面+缩略栏时尤其明显。
        RelayoutWithFlip(announce: $"布局已切换为{LayoutModeLabel(mode)}");
    }

    private void SyncLayoutModeFromModel()
    {
        var mode = WindowConfig.NormalizeSurfaceLayoutMode(VM.Config.Window.SurfaceLayoutMode);
        if (_layoutMode == mode) return;
        _layoutMode = mode;
        LayoutButtonText.Text = $"布局：{LayoutModeLabel(mode)}";
        AutomationProperties.SetName(LayoutButton, $"布局，当前{LayoutModeLabel(mode)}");
        _modeBeforeNarrow = mode;
        _narrowDegraded = false;
        _effectiveLayoutMode = mode;
        ApplyNarrowLayoutPolicy();
        _lastLayoutSignature = string.Empty;
    }

    /// <summary>
    /// 重排并播 FLIP 动画：先记每格旧矩形 → 重排 → 从旧矩形插值回新矩形。
    ///
    /// <para>原生宿主（mstscax）在动画期间要冻住，否则它会按新矩形立刻跳位，
    /// 而 XAML 层还在动画，两层错位看起来像分裂。</para>
    /// </summary>
    private void RelayoutWithFlip(string? announce = null)
    {
        // 上一轮 FLIP 还没播完就又重排（连点布局 / 连按 Ctrl+方向键）：
        // 先把旧动画停掉并复位变换，否则旧 board 的 Completed 会在新一轮中途
        // 把 RenderTransform 清空，新动画当场定在半路。
        CancelPromoteAnimation();

        var freeze = VM.IsMstscaxMode && _cells.Any(c => c.Visibility == Visibility.Visible && c.IsMstscaxMode);
        if (freeze)
        {
            // 只铺模糊帧，不播清晰→模糊过渡：换主的语义是「这一格换位置」，
            // 画面本体不参与动画（原生宿主本来就动不了，让它跟着淡变就是撕裂）。
            FreezeWithCache(blurFreeze: true);
        }

        // 必须在复位之后再量旧矩形：RenderTransform 会算进 TransformToVisual，
        // 带着上一次的位移去量，FLIP 的起点就是错的。
        var before = CaptureCellBounds();

        _promoteAnimating = true;
        LayoutSurfaces();
        SurfaceLayout.UpdateLayout();

        PlayPromoteAnimation(before, freeze ? () => UnfreezeHosts() : (Action?)null);

        if (announce is not null)
        {
            AnnounceLayout(announce);
        }
    }

    /// <summary>停掉进行中的换主动画并把变换复位。</summary>
    private void CancelPromoteAnimation()
    {
        if (_promoteBoard is Storyboard board)
        {
            _promoteBoard = null;
            board.Stop();
        }

        foreach (var cell in _cells)
        {
            cell.RenderTransform = null;
        }

        _promoteAnimating = false;

        // 上一轮是靠 Completed 解冻的；动画被中途掐断就不会有 Completed，
        // 不在这里补一次，原生宿主会一直藏着（画面冻在缓存帧上）。
        UnfreezeHosts();
    }

    // ---- 「主画面 + 小画面」：点缩略画面把它变主画面 ----

    /// <summary>换主动画进行中：挡住重复点击与 1Hz 重排的干扰。</summary>
    private bool _promoteAnimating;

    private void OnCellPromoteRequested(object? sender, string channelId)
    {
        if (_promoteAnimating || channelId.Length == 0)
        {
            return;
        }

        if (string.Equals(channelId, VM.Config.Window.SurfaceMainChannel, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        PromoteToMain(channelId);
    }

    /// <summary>
    /// 把指定通道切成主画面，并播 FLIP 动画。
    /// <para>mstscax 路径先冻结（复用 750ms 缓存帧，不新增抓帧），换完再解冻重定位；
    /// FreeRDP / D3D 没有原生宿主，直接换。</para>
    /// </summary>
    private void PromoteToMain(string channelId)
    {
        if (!_pageAlive || _promoteAnimating)
        {
            return;
        }

        VM.Config.Window.SurfaceMainChannel = channelId;
        SaveSurfaceLayoutPreference("surface-layout.save-main-channel");

        // 重排 + FLIP 由 RelayoutWithFlip 统一处理（冻结、记录旧矩形、动画、解冻）。
        _lastLayoutSignature = string.Empty; // 强制重排
        RelayoutWithFlip($"已将{VM.ChannelDisplayName(channelId)}设为主画面");
    }

    /// <summary>记录每格当前在 SurfaceLayout 坐标系里的位置（FLIP 的 First）。</summary>
    private List<(RdpSurfaceCell Cell, Windows.Foundation.Rect Bounds)> CaptureCellBounds()
    {
        var list = new List<(RdpSurfaceCell, Windows.Foundation.Rect)>();
        foreach (var cell in _cells)
        {
            if (cell.Visibility != Visibility.Visible || cell.ActualWidth <= 0 || cell.ActualHeight <= 0)
            {
                continue;
            }

            var bounds = cell
                .TransformToVisual(SurfaceLayout)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, cell.ActualWidth, cell.ActualHeight));
            list.Add((cell, bounds));
        }

        return list;
    }

    /// <summary>
    /// FLIP 动画：把每格从旧位置/旧尺寸动画到新位置/新尺寸。
    /// 280ms + 三次曲线收尾，足够看出「谁换到哪去了」又不拖沓。
    ///
    /// <para>只做平移不够：换主时格子的大小同时从缩略图尺寸跳到主画面尺寸，
    /// 位置插值而尺寸不插值，看起来仍是「瞬间变大 + 慢慢移位」的错位感。
    /// 所以同时插值 ScaleX/ScaleY，并把变换原点钉在左上角 —— 与 Translate 组合即标准 FLIP。</para>
    ///
    /// <para>动画结束后才解冻原生宿主，否则宿主会在动画中途按旧矩形重定位。</para>
    /// </summary>
    private void PlayPromoteAnimation(List<(RdpSurfaceCell Cell, Windows.Foundation.Rect Bounds)> before, Action? onCompleted)
    {
        if (before.Count == 0)
        {
            onCompleted?.Invoke();
            _promoteAnimating = false;
            UpdateSplitterVisibility();
            return;
        }

        var board = new Storyboard();
        var animated = 0;

        foreach (var (cell, oldBounds) in before)
        {
            if (cell.Visibility != Visibility.Visible || cell.ActualWidth <= 0)
            {
                continue;
            }

            var newBounds = cell
                .TransformToVisual(SurfaceLayout)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, cell.ActualWidth, cell.ActualHeight));
            var dx = oldBounds.X - newBounds.X;
            var dy = oldBounds.Y - newBounds.Y;

            // 尺寸比：1 表示大小没变（同级槽位互换），动画退化为纯平移。
            var scaleX = newBounds.Width > 1 ? oldBounds.Width / newBounds.Width : 1;
            var scaleY = newBounds.Height > 1 ? oldBounds.Height / newBounds.Height : 1;
            var sizeChanged = Math.Abs(scaleX - 1) > 0.01 || Math.Abs(scaleY - 1) > 0.01;

            if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5 && !sizeChanged)
            {
                continue;
            }

            // 原点钉在左上角：否则缩放绕中心进行，画面会额外漂移一段，
            // 看起来像「先弹一下再归位」。
            var transform = new CompositeTransform
            {
                CenterX = 0,
                CenterY = 0,
                TranslateX = dx,
                TranslateY = dy,
                ScaleX = scaleX,
                ScaleY = scaleY,
            };
            cell.RenderTransform = transform;
            animated++;

            var targets = sizeChanged
                ? new (string Property, double From, double To)[]
                {
                    ("TranslateX", dx, 0), ("TranslateY", dy, 0), ("ScaleX", scaleX, 1), ("ScaleY", scaleY, 1),
                }
                : new (string Property, double From, double To)[]
                {
                    ("TranslateX", dx, 0), ("TranslateY", dy, 0),
                };

            foreach (var (property, from, to) in targets)
            {
                var animation = new DoubleAnimation
                {
                    From = from,
                    To = to,
                    Duration = new Duration(TimeSpan.FromMilliseconds(280)),
                    EasingFunction = new ExponentialEase { Exponent = 3, EasingMode = EasingMode.EaseOut },
                    // 必须开：RenderTransform 属于依赖动画，不开就整段不动。
                    EnableDependentAnimation = true,
                };
                Storyboard.SetTarget(animation, transform);
                Storyboard.SetTargetProperty(animation, property);
                board.Children.Add(animation);
            }
        }

        if (animated == 0)
        {
            foreach (var (cell, _) in before)
            {
                cell.RenderTransform = null;
            }

            onCompleted?.Invoke();
            _promoteAnimating = false;
            UpdateSplitterVisibility();
            return;
        }

        board.Completed += (_, _) =>
        {
            foreach (var (cell, _) in before)
            {
                cell.RenderTransform = null;
            }

            onCompleted?.Invoke();
            _promoteAnimating = false;
            UpdateSplitterVisibility();
        };

        // Storyboard 不自持引用，挂字段保活，否则动画可能被 GC 掉停下。
        _promoteBoard = board;
        board.Begin();
    }

    /// <summary>换主动画挂字段保活。</summary>
    private Storyboard? _promoteBoard;

    private void LayoutSurfaces()
    {
        // 定时器的一拍可能排在 OnNavigatedFrom 之后：那时页面已离开，再改画面元素的
        // 尺寸 / 可见性 / tooltip 都是作用在脱离的树上。
        // 这里只判 _pageAlive 而不判 IsLoaded —— OnNavigatedTo 里第一次调用时页面
        // 还没上屏（IsLoaded 为 false），判 IsLoaded 会把首次布局也挡掉。
        if (!_pageAlive)
        {
            return;
        }

        var ids = VM.SurfaceGridChannelIds;
        if (_nativeFullScreenChannel is { } fullScreenChannel &&
            (!VM.IsMstscaxMode || VM.MstscaxState(fullScreenChannel) != MstscaxSurfaceState.Connected))
            _nativeFullScreen?.Exit();
        RefreshLogoffButton(ids);

        var pageCount = Math.Max(1, (ids.Count + GridPageSize - 1) / GridPageSize);
        _gridPage = Math.Clamp(_gridPage, 0, pageCount - 1);

        var pageIds = ApplySlotOrder(ids.Skip(_gridPage * GridPageSize).Take(GridPageSize).ToList());

        // 「主画面 + 小画面」：主通道排到显示顺序首位，其余保持原槽位顺序。
        // 只改显示用的数组，不回写 SurfaceSlotOrder —— 别的模式不该被这次换主影响。
        var displayIds = BuildDisplayOrder(pageIds);

        // M1：布局签名去重 —— 1Hz 定时器每秒都来，但模式和槽位没变就不再重排格子。
        // 显示顺序进签名：换主必须重排，否则签名不变会被短路掉。
        var signature = $"{CurrentLayoutMode}|{_gridPage}|{string.Join(",", displayIds)}";
        var layoutChanged = !string.Equals(signature, _lastLayoutSignature, StringComparison.Ordinal);
        _lastLayoutSignature = signature;
        if (layoutChanged)
        {
            RefreshLayoutPicker();
        }

        // 格子跟着通道走 —— 这是换主动画能看见位移的前提。
        //
        // 以前按 index 摆放（第 i 格恒在第 i 个槽位，只换里面的通道），
        // 换主时格子位置一个像素都没变、只有内容换人，FLIP 算出的位移恒为 0，
        // 于是每次都走 animated == 0 的短路分支，280ms 动画从来没播过。
        // 现在先按「每格当前装的是谁」建映射，再按新顺序把同一个格子摆到新槽位：
        // 格子真的会移动，位移才有得插值。
        var cellByChannel = new Dictionary<string, RdpSurfaceCell>(StringComparer.OrdinalIgnoreCase);
        var claimed = new HashSet<RdpSurfaceCell>();

        // 两趟：先让「当前可见」的格子认领自己的通道，再轮到折叠着的格子。
        // 折叠格的 ChannelId 不会在隐藏时清空（Assign 只在显示路径上调），
        // 不清两趟的话，一个上一页留下的折叠格可能先把通道认领走，
        // 真正在显示的那格反而被挤进 spareCells 折叠掉。
        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var cell in _cells)
            {
                if (claimed.Contains(cell))
                {
                    continue;
                }

                var visible = cell.Visibility == Visibility.Visible;
                if ((pass == 0) != visible)
                {
                    continue;
                }

                var current = cell.ChannelId;
                if (current.Length > 0
                    && displayIds.Contains(current, StringComparer.OrdinalIgnoreCase)
                    && !cellByChannel.ContainsKey(current))
                {
                    cellByChannel[current] = cell;
                    claimed.Add(cell);
                }
            }
        }

        var spareCells = _cells.Where(c => !claimed.Contains(c)).ToList();

        var placed = new List<(RdpSurfaceCell Cell, string Id)>(displayIds.Count);
        foreach (var id in displayIds)
        {
            if (!cellByChannel.TryGetValue(id, out var seat))
            {
                if (spareCells.Count == 0)
                {
                    // 格子不够（不该发生：_cells 恒 4 个，每页最多 4 路）
                    break;
                }

                seat = spareCells[0];
                spareCells.RemoveAt(0);
            }

            placed.Add((seat, id));
        }

        // 槽位归属每次重排都重建：交换把手、命中测试、键盘导航都按槽位号算，
        // 而格子已经跟着通道走了，控件下标不再等于槽位号。
        _slotCells.Clear();
        _slotOf.Clear();
        for (var slot = 0; slot < placed.Count; slot++)
        {
            _slotCells.Add(placed[slot].Cell);
            _slotOf[placed[slot].Cell] = slot;
        }

        // 本页用不到的格位：解挂 + 折叠，别让它在后台白渲染。
        // 折叠放在这里而不是统一前置，是为了不动那些马上要被摆放的格子 ——
        // 先折再放会让它们中途掉一帧宽高为 0 的布局，FLIP 的旧矩形就白记了。
        foreach (var cell in spareCells)
        {
            cell.SetClient(null);
            cell.SetPrimarySurface(false);
            cell.IsPromoteTarget = false;
            // 折叠起来的格子不属于「缩略画面」，别让它带着布局锁回场：
            // 下一轮它可能被当成主格，锁着就操作不了。
            cell.SetLayoutInputLocked(false);
            if (cell.IsMstscaxFamily && cell.ChannelId.Length > 0)
            {
                // mstscax 宿主是真实窗口，不藏起来就会悬在画面上当幽灵；
                // 纹理视图是 XAML 元素，折叠即可，但捕获要解绑省 GPU。
                HideMstscaxHost(cell.ChannelId);
                cell.CaptureView.Detach();
            }

            cell.Visibility = Visibility.Collapsed;
        }

        // 先摘后挂：两格互换通道时，若边遍历边挂，目标 client 会短暂被两个
        // RdpView 同时持有（原生侧一个 client 只允许挂一个渲染视图）。
        // 这里凡是「即将换人」的格子一律先解挂，主循环里再按新通道逐个挂回去。
        foreach (var (cell, id) in placed)
        {
            if (!string.Equals(cell.ChannelId, id, StringComparison.OrdinalIgnoreCase))
            {
                cell.SetClient(null);
            }
        }

        for (var i = 0; i < placed.Count; i++)
        {
            var (cell, id) = placed[i];

            // 主画面模式下格位 0 恒为主格。
            var isMainCell = CurrentLayoutMode == WindowConfig.SurfaceLayoutMain && displayIds.Count >= 2 && i == 0;

            // 换通道 / 换槽位 / 从折叠里回来 —— 三种情况都要重新 Assign 并定位。
            // 「换槽位」不能漏：同一个格子换了槽位却不再 PlaceCell，它会留在旧位置。
            var cellMoved = layoutChanged
                            || !string.Equals(cell.ChannelId, id, StringComparison.OrdinalIgnoreCase)
                            || cell.Visibility != Visibility.Visible;
            if (cellMoved)
            {
                cell.Assign(id, VM.ChannelDisplayName(id));
                PlaceCell(cell, i, displayIds.Count, CurrentLayoutMode, isMainCell);
            }

            cell.SetPrimarySurface(isMainCell);

            // 缩略画面直接禁止操作 RDP，只有主画面能操作。
            // 只在「主画面 + 小画面」布局下成立 —— 其它布局里各格地位平等，
            // 锁掉任意一格都是砍功能。
            cell.SetLayoutInputLocked(
                CurrentLayoutMode == WindowConfig.SurfaceLayoutMain
                && displayIds.Count >= 2
                && !isMainCell
                && !(VM.IsMstscaxCaptureMode && MstscaxCaptureWindow.HasOrdinaryWindow(id)));

            // OSD 的 Tab 序跟着槽位走（格子会换位置，控件下标不再等于槽位号）。
            cell.SetOsdTabIndices(10 + i * 10);
            // 「点我变大画面」只挂在缩略画面上；主格必须关掉，否则透明命中层会盖住原生 HWND。
            cell.IsPromoteTarget = CurrentLayoutMode == WindowConfig.SurfaceLayoutMain
                                   && displayIds.Count >= 2
                                   && !isMainCell;
            var columnRatio = GetRatio("vertical");
            AutomationProperties.SetName(cell,
                $"画面 {i + 1}，{VM.ChannelDisplayName(id)}，{DescribeChannelState(id)}，宽度 {(Grid.GetColumn(cell) == 0 ? columnRatio : 1 - columnRatio) * 100:0}%");

            if (VM.UsesMstscaxMode)
            {
                // mstscax 后端：FreeRDP 的 client 一律解挂。
                //  · 原生子窗口 → 宿主按格定位；
                //  · 纹理模式   → 格子里的 SwapChainPanel 直接绑捕获会话，宿主不参与布局。
                cell.SetClient(null);
                cell.SetMstscaxMode(true, VM.IsMstscaxCaptureMode);

                if (VM.IsMstscaxCaptureMode)
                {
                    HideMstscaxHost(id);
                    if (!VM.HasMstscaxSession(id))
                    {
                        // 断开后会话已销毁：旧视图必须先解绑，Attach 才会重建
                        cell.CaptureView.Detach();
                    }

                    cell.CaptureView.Attach(id);
                }
                else
                {
                    cell.CaptureView.Detach();
                    PlaceMstscaxHost(cell, id);
                }

                cell.ApplyMstscaxChrome(
                    VM.MstscaxState(id) is MstscaxSurfaceState.Connected,
                    VM.IsMstscaxInputLocked(id),
                    DescribeChannelState(id), allowNativeFullScreen: true);
                continue;
            }

            // 切回 FreeRDP 后端：把 mstscax 宿主 / 纹理视图都收掉
            if (cell.IsMstscaxFamily)
            {
                HideMstscaxHost(cell.ChannelId);
                cell.CaptureView.Detach();
                cell.SetMstscaxMode(false);
            }

            // 画面已被独立窗口占用的通道：本格让位（两个渲染器不能挂同一个 client）
            cell.SetClient(VM.IsSurfacePoppedOut(id) ? null : VM.GetSurfaceClient(id));
            cell.UpdateChrome();
            if (!VM.IsEmbeddedMode) cell.EnableExternalFullScreen(VM.GetMultiViewMstscWindow(id) != 0);
        }

        // 分页条：不止一页时出现
        PagerBar.Visibility = pageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        PageText.Text = $"{_gridPage + 1} / {pageCount}";
        PrevPageButton.IsEnabled = _gridPage > 0;
        NextPageButton.IsEnabled = _gridPage < pageCount - 1;

        UpdateSplitterVisibility();
        ApplyRatios();

        // 一条可显示的通道都没有时的空态
        var empty = ids.Count == 0;
        SurfaceEmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty)
        {
            // ⚠️ 三态，不是二选一：原来只判 IsEmbeddedMode，mstscax（内嵌控件）
            // 也被算成「独立窗口（mstsc）」，用户选了内嵌控件却一直被告知是 mstsc 模式。
            SurfaceEmptyText.Text = VM.IsEmbeddedMode || VM.UsesMstscaxMode
                ? "还没有可显示的通道。到「通道管理…」新建并启用一条通道，或者直接开始执行任务。"
                : "当前客户端模式是「独立窗口（mstsc）」，画面在系统自带的远程桌面窗口里，应用内不显示。";
        }

        MultiViewHintText.Text = VM.IsEmbeddedMode || VM.UsesMstscaxMode
            ? "点击画面顶部的全屏按钮，可单独全屏显示该通道，按 F11 返回。"
            : "画面在 Windows 远程桌面窗口中显示，可从对应通道切换全屏。";

        // 只在翻页那一拍播入场动画；1Hz 的常规重排不播，否则每秒闪一次。
        if (_animateNextLayout)
        {
            _animateNextLayout = false;
            PlaySurfaceLayoutEntrance();
        }
    }

    /// <summary>M1：按配置里的槽位顺序排当前页通道；没记录的通道按原顺序排在后面。</summary>
    private static List<string> ApplySlotOrder(List<string> ids)
    {
        var order = VM.Config.Window.SurfaceSlotOrder;
        if (order.Count == 0)
        {
            return ids;
        }

        var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < order.Count; i++)
        {
            rank.TryAdd(order[i], i);
        }

        return ids.OrderBy(id => rank.TryGetValue(id, out var index) ? index : int.MaxValue).ToList();
    }

    /// <summary>
    /// 算出本页实际显示顺序。
    /// <para>「主画面 + 小画面」模式把配置指定的主通道提到首位（格位 0 即主格），
    /// 其余保持槽位顺序；其他模式原样返回。<b>不要回写</b> <see cref="WindowConfig.SurfaceSlotOrder"/>
    /// —— 那是跨模式共用的排序，为换主去改它会让自动/均等模式的排列跟着变。</para>
    /// </summary>
    private List<string> BuildDisplayOrder(List<string> pageIds)
    {
        if (pageIds.Count < 2 || CurrentLayoutMode != WindowConfig.SurfaceLayoutMain)
        {
            return pageIds;
        }

        var mainIndex = IndexOfMainChannel(pageIds);
        if (mainIndex <= 0)
        {
            return pageIds;
        }

        var result = new List<string>(pageIds);
        var mainId = result[mainIndex];
        result.RemoveAt(mainIndex);
        result.Insert(0, mainId);
        return result;
    }

    /// <summary>
    /// 找到当前页里应当占据大画面的通道下标。
    /// <para>配置里的 <see cref="WindowConfig.SurfaceMainChannel"/> 不在本页时回落到 0
    /// （即第 0 路），保证任何时候都有主画面。</para>
    /// </summary>
    private static int IndexOfMainChannel(List<string> pageIds)
    {
        if (pageIds.Count == 0)
        {
            return -1;
        }

        var configured = VM.Config.Window.SurfaceMainChannel;
        if (string.IsNullOrWhiteSpace(configured))
        {
            return 0;
        }

        for (var i = 0; i < pageIds.Count; i++)
        {
            if (string.Equals(pageIds[i], configured, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    /// <summary>把第 index 格按当前模式放进 2×2 网格（1 / 2 / 3 格时自动跨行列）。</summary>
    /// <summary>逻辑 0/1 行列映射到物理 0/2（中间的 1 行/列是 12px 分隔条让位）。</summary>
    private static void SetCellPlacement(RdpSurfaceCell cell, int row, int column, int rowSpan, int columnSpan)
    {
        Grid.SetRow(cell, row == 0 ? 0 : 2);
        Grid.SetColumn(cell, column == 0 ? 0 : 2);
        Grid.SetRowSpan(cell, rowSpan >= 2 ? 3 : 1);
        Grid.SetColumnSpan(cell, columnSpan >= 2 ? 3 : 1);
    }

    /// <summary>
    /// 「主画面 + 小画面」的排版：主格占满左列全部 5 行，缩略画面竖排在右列。
    ///
    /// <para>右列物理行 0/2/4，行间 12px 让位带不带分隔条（缩略画面固定等分，不给拖动）。
    /// 第 4 行平时是 0 高（见 <see cref="ApplyRatios"/>），只有 3 个缩略画面时才展开。</para>
    /// </summary>
    private static void SetMainPlacement(RdpSurfaceCell cell, bool isMain, int smallIndex, int smallCount)
    {
        if (isMain)
        {
            Grid.SetRow(cell, 0);
            Grid.SetRowSpan(cell, 5);
            Grid.SetColumn(cell, 0);
            Grid.SetColumnSpan(cell, 1);
            return;
        }

        // 缩略画面：按数量均分右列可见高度，第 4 行没展开时 smallIndex 不会到 2。
        var slot = smallCount <= 1 ? 0 : smallIndex % 3;
        Grid.SetRow(cell, slot * 2);
        Grid.SetRowSpan(cell, 1);
        Grid.SetColumn(cell, 2);
        Grid.SetColumnSpan(cell, 1);
    }

    private static void PlaceCell(RdpSurfaceCell cell, int index, int count, string mode, bool isMain)
    {
        if ((mode is WindowConfig.SurfaceLayoutLeftRight or WindowConfig.SurfaceLayoutTopBottom) && count != 2)
        {
            // 入口已禁用；万一配置里残留旧模式，回落到自动，不让画面消失。
            mode = WindowConfig.SurfaceLayoutAuto;
        }

        switch (mode)
        {
            case WindowConfig.SurfaceLayoutGrid when count == 3:
                // 3 格等分：按 2×2 摆，空槽不画虚假格。
                SetCellPlacement(cell, index == 2 ? 1 : 0, index == 2 ? 0 : index, index == 0 ? 2 : 1, 1);
                break;

            case WindowConfig.SurfaceLayoutMain when count >= 2:
                // 主格铺满左列，其余全部竖排进右列缩略栏（最多 3 个）。
                // displayIds 已把主通道排在 0 位，所以 index 0 就是主格。
                SetMainPlacement(cell, isMain, index == 0 ? 0 : index - 1, Math.Min(3, count - 1));
                break;

            case WindowConfig.SurfaceLayoutLeftRight:
                SetCellPlacement(cell, 0, index, 2, 1);
                break;

            case WindowConfig.SurfaceLayoutTopBottom:
                SetCellPlacement(cell, index, 0, 1, 2);
                break;

            default:
                // 自动 / 自由 / 2 路均等：沿用原来的 1/2/3/4 分支。
                switch (count)
                {
                    case 1:
                        SetCellPlacement(cell, 0, 0, 2, 2);
                        break;
                    case 2:
                        SetCellPlacement(cell, 0, index, 2, 1);
                        break;
                    case 3 when index == 0:
                        SetCellPlacement(cell, 0, 0, 2, 1);
                        break;
                    case 3:
                        SetCellPlacement(cell, index == 1 ? 0 : 1, 1, 1, 1);
                        break;
                    default:
                        SetCellPlacement(cell, index / 2, index % 2, 1, 1);
                        break;
                }
                break;
        }

        cell.Visibility = Visibility.Visible;
    }

    private void AnnounceLayout(string message, bool assertive = false)
    {
        var peer = FrameworkElementAutomationPeer.FromElement(this)
                   ?? new FrameworkElementAutomationPeer(this);
        peer.RaiseNotificationEvent(
            AutomationNotificationKind.ActionCompleted,
            assertive ? AutomationNotificationProcessing.ImportantMostRecent : AutomationNotificationProcessing.MostRecent,
            message,
            "YomoriMultiViewLayout");
    }

    // ---------------- M3：槽位交换 ----------------

    private void OnSwapGripPressed(object? sender, PointerRoutedEventArgs e)
    {
        if (sender is not RdpSurfaceCell cell)
        {
            return;
        }

        var from = _slotOf.TryGetValue(cell, out var slot) ? slot : -1;
        if (from < 0)
        {
            return;
        }

        if (string.IsNullOrEmpty(cell.ChannelId) || VM.IsSurfacePoppedOut(cell.ChannelId))
        {
            return;
        }

        _swapFrom = from;
        _swapTo = -1;
        _swapPointerId = e.Pointer.PointerId;
        var point = e.GetCurrentPoint(SurfaceLayout).Position;
        _swapStartX = point.X;
        _swapStartY = point.Y;
        cell.SwapGrip.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnSwapGripMoved(object? sender, PointerRoutedEventArgs e)
    {
        if (_swapFrom < 0 || e.Pointer.PointerId != _swapPointerId || sender is not RdpSurfaceCell cell)
        {
            return;
        }

        var point = e.GetCurrentPoint(SurfaceLayout).Position;
        var deltaX = point.X - _swapStartX;
        var deltaY = point.Y - _swapStartY;
        if (!_swapDragging && Math.Abs(deltaX) < 4 && Math.Abs(deltaY) < 4)
        {
            return;
        }

        if (!_swapDragging)
        {
            _swapDragging = true;
            _swapTransform = new TranslateTransform();
            cell.RenderTransform = _swapTransform;
            cell.Opacity = 0.6;
            cell.SetSwapGripDragging(true);
            cell.SetSwapPlaceholder(true);
            if (VM.IsMstscaxMode)
            {
                _swapFrozen = true;
                FreezeWithCache();
            }
        }

        _swapTransform!.X = deltaX;
        _swapTransform.Y = deltaY;
        _swapTo = FindSwapTarget(point);
        foreach (var target in _cells)
        {
            target.SetSwapCursor(_swapTo < 0);
        }
        ShowSwapInsertLine(_swapTo, point);
        e.Handled = true;
    }

    private int FindSwapTarget(Windows.Foundation.Point point)
    {
        for (var slot = 0; slot < _slotCells.Count; slot++)
        {
            var cell = _slotCells[slot];
            if (slot == _swapFrom || cell.Visibility != Visibility.Visible || string.IsNullOrEmpty(cell.ChannelId)
                || VM.IsSurfacePoppedOut(cell.ChannelId))
            {
                continue;
            }

            var origin = cell.TransformToVisual(SurfaceLayout).TransformPoint(new Windows.Foundation.Point(0, 0));
            if (point.X >= origin.X && point.X <= origin.X + cell.ActualWidth
                && point.Y >= origin.Y && point.Y <= origin.Y + cell.ActualHeight)
            {
                return slot;
            }
        }

        return -1;
    }

    private void ShowSwapInsertLine(int targetIndex, Windows.Foundation.Point point)
    {
        if (targetIndex < 0 || targetIndex >= _slotCells.Count)
        {
            SwapInsertLine.Visibility = Visibility.Collapsed;
            return;
        }

        var cell = _slotCells[targetIndex];
        var origin = cell.TransformToVisual(SurfaceLayout).TransformPoint(new Windows.Foundation.Point(0, 0));
        var centerX = origin.X + cell.ActualWidth / 2;
        var centerY = origin.Y + cell.ActualHeight / 2;
        SwapInsertLine.Visibility = Visibility.Visible;
        if (Math.Abs(point.X - centerX) > Math.Abs(point.Y - centerY))
        {
            SwapInsertLine.Width = 2;
            SwapInsertLine.Height = Math.Max(24, cell.ActualHeight - 8);
            SwapInsertLine.Margin = new Thickness(point.X < centerX ? origin.X - 1 : origin.X + cell.ActualWidth - 1, origin.Y + 4, 0, 0);
        }
        else
        {
            SwapInsertLine.Width = Math.Max(24, cell.ActualWidth - 8);
            SwapInsertLine.Height = 2;
            SwapInsertLine.Margin = new Thickness(origin.X + 4, point.Y < centerY ? origin.Y - 1 : origin.Y + cell.ActualHeight - 1, 0, 0);
        }
    }

    private void OnSwapGripReleased(object? sender, PointerRoutedEventArgs e)
        => EndSwapDrag(commit: true);

    private void OnSwapGripCanceled(object? sender, PointerRoutedEventArgs e)
        => EndSwapDrag(commit: true);

    private void EndSwapDrag(bool commit)
    {
        if (_swapFrom < 0)
        {
            return;
        }

        var from = _swapFrom;
        var to = _swapTo;
        _swapFrom = -1;
        _swapTo = -1;
        _swapPointerId = 0;
        SwapInsertLine.Visibility = Visibility.Collapsed;

        if (_swapDragging && from >= 0 && from < _slotCells.Count)
        {
            var cell = _slotCells[from];
            cell.RenderTransform = null;
            cell.Opacity = 1;
            cell.SetSwapGripDragging(false);
            cell.SetSwapPlaceholder(false);
            _swapTransform = null;
        }
        foreach (var target in _cells)
        {
            target.SetSwapCursor(false);
        }

        if (_swapFrozen)
        {
            _swapFrozen = false;
            UnfreezeHosts();
        }

        _swapDragging = false;
        if (commit && to >= 0 && to != from)
        {
            SwapSlots(from, to, announce: true);
        }
    }

    private void SwapSlots(int from, int to, bool announce)
    {
        var ordered = ApplySlotOrder(VM.SurfaceGridChannelIds.ToList());
        var start = _gridPage * GridPageSize;
        var i = start + from;
        var j = start + to;
        if (i < 0 || j < 0 || i >= ordered.Count || j >= ordered.Count)
        {
            return;
        }

        (ordered[i], ordered[j]) = (ordered[j], ordered[i]);
        VM.Config.Window.SurfaceSlotOrder = ordered;
        SaveSurfaceLayoutPreference("surface-layout.save-slot-order");

        _lastLayoutSignature = string.Empty;
        // 交换也走 FLIP：两格互换本身就是位移，动画比淡入更能说明「换到哪了」。
        RelayoutWithFlip();
        if (announce)
        {
            AnnounceLayout($"已与画面 {to + 1} 交换");
        }
    }

    private void OnCellKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not RdpSurfaceCell cell
            || e.Key is not (Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right
                or Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down)
            || !Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            return;
        }

        var from = _slotOf.TryGetValue(cell, out var keySlot) ? keySlot : -1;
        if (from < 0 || !cell.SwapEnabled)
        {
            return;
        }

        var to = e.Key switch
        {
            Windows.System.VirtualKey.Left => from - 1,
            Windows.System.VirtualKey.Right => from + 1,
            Windows.System.VirtualKey.Up => from - 2,
            _ => from + 2,
        };
        if (to < 0 || to >= _slotCells.Count)
        {
            return;
        }

        SwapSlots(from, to, announce: true);
        e.Handled = true;
    }

    // ---------------- M3：窄窗功能判据降级 ----------------

    /// <summary>
    /// &lt;920px 且配置为「主画面+小画面」时临时降级为均等网格，记住原模式；变宽恢复。
    /// 只改生效模式，不写 config，避免窄窗反复写盘。
    /// </summary>
    private void ApplyNarrowLayoutPolicy()
    {
        var width = SurfaceLayout.ActualWidth;
        if (width <= 0)
        {
            return;
        }

        var narrow = width < 920;
        if (narrow && _layoutMode == WindowConfig.SurfaceLayoutMain)
        {
            _modeBeforeNarrow = _layoutMode;
            _narrowDegraded = true;
        }
        else if (!narrow && _narrowDegraded)
        {
            _narrowDegraded = false;
            _modeBeforeNarrow = _layoutMode;
        }

        var nextEffective = _narrowDegraded ? WindowConfig.SurfaceLayoutGrid : _layoutMode;
        if (!string.Equals(nextEffective, _effectiveLayoutMode, StringComparison.Ordinal))
        {
            _effectiveLayoutMode = nextEffective;
            _lastLayoutSignature = string.Empty;
            RefreshLayoutPicker();
            LayoutSurfaces();
        }

        var swapEnabled = width >= 720;
        foreach (var cell in _cells)
        {
            cell.SetSwapEnabled(swapEnabled);
        }
    }

    // ---------------- M2：分隔条拖动 ----------------

    private string RatioKey(string axis) => $"{CurrentLayoutMode}:{axis}";

    private double GetRatio(string axis)
    {
        var key = RatioKey(axis);
        if (VM.Config.Window.SurfaceLayoutRatios.TryGetValue(key, out var ratio))
        {
            return Math.Clamp(ratio, 0.05, 0.95);
        }

        // 「主画面 + 小画面」的主区默认占 72%，其余模式左右/上下均分。
        return CurrentLayoutMode == WindowConfig.SurfaceLayoutMain && axis == "vertical" ? 0.72 : 0.5;
    }

    private double AvailablePixels(string axis)
    {
        var padding = axis == "vertical"
            ? SurfaceLayout.Padding.Left + SurfaceLayout.Padding.Right
            : SurfaceLayout.Padding.Top + SurfaceLayout.Padding.Bottom;
        var size = axis == "vertical" ? SurfaceLayout.ActualWidth : SurfaceLayout.ActualHeight;
        return Math.Max(0, size - padding - 12);
    }

    private double ClampRatio(string axis, double value)
    {
        var available = AvailablePixels(axis);
        if (available <= 0)
        {
            return Math.Clamp(value, 0.2, 0.8);
        }

        var minPixels = Math.Max(axis == "vertical" ? 160d : 90d, available * 0.2);
        var min = Math.Min(0.49, minPixels / available);

        // 「主画面 + 小画面」：主区不窄于 160，右栏（缩略栏）同样不窄于 160。
        if (CurrentLayoutMode == WindowConfig.SurfaceLayoutMain && axis == "vertical")
        {
            var minSide = Math.Min(0.45, 160d / available);
            min = Math.Max(min, minSide);
        }

        return Math.Clamp(value, min, 1 - min);
    }

    private bool CanDrag(string axis)
    {
        var available = AvailablePixels(axis);
        if (available <= 0)
        {
            return false;
        }

        var minPixels = Math.Max(axis == "vertical" ? 160d : 90d, available * 0.2);
        return available - 2 * minPixels >= 40;
    }

    private void ApplyRatios()
    {
        if (_splitterDragging || SurfaceLayout.ColumnDefinitions.Count < 3 || SurfaceLayout.RowDefinitions.Count < 3)
        {
            return;
        }

        // 第 4 行（索引 4）平时是 0 高；只有「主画面 + 小画面」放满 3 个缩略画面时才展开。
        if (SurfaceLayout.RowDefinitions.Count >= 5)
        {
            var needThirdRail = CurrentLayoutMode == WindowConfig.SurfaceLayoutMain
                                && VM.SurfaceGridChannelIds.Count >= 4;
            SurfaceLayout.RowDefinitions[4].Height = needThirdRail
                ? new GridLength(1, GridUnitType.Star)
                : new GridLength(0);
        }

        var vertical = ClampRatio("vertical", GetRatio("vertical"));
        SurfaceLayout.ColumnDefinitions[0].Width = new GridLength(vertical, GridUnitType.Star);
        SurfaceLayout.ColumnDefinitions[2].Width = new GridLength(1 - vertical, GridUnitType.Star);

        if (CurrentLayoutMode == WindowConfig.SurfaceLayoutMain)
        {
            // 主格跨全部行，行高交给缩略画面：右栏可见的每一行都取 1*，才可能等分。
            SurfaceLayout.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
            SurfaceLayout.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            var horizontal = ClampRatio("horizontal", GetRatio("horizontal"));
            SurfaceLayout.RowDefinitions[0].Height = new GridLength(horizontal, GridUnitType.Star);
            SurfaceLayout.RowDefinitions[2].Height = new GridLength(1 - horizontal, GridUnitType.Star);
        }

        UpdateRatioBubbles(vertical, GetRatio("horizontal"));
    }

    private void UpdateRatioBubbles(double vertical, double horizontal)
    {
        var left = (int)Math.Round(vertical * 100);
        var top = (int)Math.Round(horizontal * 100);
        VerticalRatioText.Text = $"{left} : {100 - left}";
        HorizontalRatioText.Text = $"{top} : {100 - top}";
        AutomationProperties.SetName(VerticalSplitter,
            $"竖向分隔条，左右比例 {left}:{100 - left}，方向键调整，Shift 微调，双击均分");
        AutomationProperties.SetName(HorizontalSplitter,
            $"横向分隔条，上下比例 {top}:{100 - top}，方向键调整，Shift 微调，双击均分");
    }

    private void UpdateSplitterVisibility()
    {
        var count = VM.SurfaceGridChannelIds.Count;
        var effectiveMode = (CurrentLayoutMode is WindowConfig.SurfaceLayoutLeftRight or WindowConfig.SurfaceLayoutTopBottom) && count != 2
            ? WindowConfig.SurfaceLayoutAuto
            : CurrentLayoutMode;
        var showVertical = !_promoteAnimating && count >= 2 && effectiveMode != WindowConfig.SurfaceLayoutTopBottom;
        // 2 路并排只用一条线；主画面 + 小画面只用竖线控制主区 vs 小栏
        //（右栏内部是固定等分的缩略画面，不给横分隔条）。
        var showHorizontal = !_promoteAnimating
                             && ((count >= 3 && effectiveMode != WindowConfig.SurfaceLayoutMain)
                                 || (count == 2 && effectiveMode == WindowConfig.SurfaceLayoutTopBottom));
        VerticalSplitter.Visibility = showVertical ? Visibility.Visible : Visibility.Collapsed;
        HorizontalSplitter.Visibility = showHorizontal ? Visibility.Visible : Visibility.Collapsed;
        if (!showVertical)
        {
            VerticalRatioBubble.Visibility = Visibility.Collapsed;
        }
        if (!showHorizontal)
        {
            HorizontalRatioBubble.Visibility = Visibility.Collapsed;
        }
    }

    private void SetSplitterChrome(SplitterThumb thumb, bool hover, bool dragging, bool blocked)
    {
        var vertical = ReferenceEquals(thumb, VerticalSplitter);
        var line = vertical ? VerticalSplitterLine : HorizontalSplitterLine;
        var bubble = vertical ? VerticalRatioBubble : HorizontalRatioBubble;
        var color = blocked
            ? Windows.UI.Color.FromArgb(0xFF, 0xE8, 0xA3, 0x3A)
            : dragging || hover
                ? Windows.UI.Color.FromArgb(0x99, 0x7C, 0xC4, 0xFF)
                : Windows.UI.Color.FromArgb(0xFF, 0x3A, 0x3A, 0x42);
        line.Background = new SolidColorBrush(color);
        bubble.Visibility = dragging && !blocked ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(thumb, blocked ? "画面最小 160×90" : null);
    }

    private void OnSplitterPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is SplitterThumb thumb && !_splitterDragging)
        {
            SetSplitterChrome(thumb, hover: true, dragging: false, blocked: !CanDrag(thumb.Orientation == SplitterThumbOrientation.Vertical ? "vertical" : "horizontal"));
        }
    }

    private void OnSplitterPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is SplitterThumb thumb && !_splitterDragging)
        {
            SetSplitterChrome(thumb, hover: false, dragging: false, blocked: false);
        }
    }

    private void OnSplitterPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not SplitterThumb thumb || thumb.Visibility != Visibility.Visible)
        {
            return;
        }

        var axis = thumb.Orientation == SplitterThumbOrientation.Vertical ? "vertical" : "horizontal";
        _splitterOrientation = thumb.Orientation;
        _splitterPointerId = e.Pointer.PointerId;
        _splitterPressing = true;
        _splitterStartRatio = GetRatio(axis);
        _splitterLastRatio = _splitterStartRatio;
        _splitterStartPosition = e.GetCurrentPoint(SurfaceLayout).Position.X;
        if (_splitterOrientation == SplitterThumbOrientation.Horizontal)
        {
            _splitterStartPosition = e.GetCurrentPoint(SurfaceLayout).Position.Y;
        }

        _splitterBlocked = !CanDrag(axis);
        thumb.CapturePointer(e.Pointer);
        SetSplitterChrome(thumb, hover: true, dragging: false, blocked: _splitterBlocked);
        e.Handled = true;
    }

    private void OnSplitterPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_splitterPressing || e.Pointer.PointerId != _splitterPointerId)
        {
            return;
        }

        if (sender is not SplitterThumb thumb)
        {
            return;
        }

        var axis = _splitterOrientation == SplitterThumbOrientation.Vertical ? "vertical" : "horizontal";
        var position = axis == "vertical"
            ? e.GetCurrentPoint(SurfaceLayout).Position.X
            : e.GetCurrentPoint(SurfaceLayout).Position.Y;
        var delta = position - _splitterStartPosition;

        if (!_splitterDragging)
        {
            if (Math.Abs(delta) < 4 || _splitterBlocked)
            {
                return;
            }

            _splitterDragging = true;
            if (VM.IsMstscaxMode)
            {
                _splitterFrozen = true;
                FreezeWithCache();
            }
        }

        var available = AvailablePixels(axis);
        _splitterLastRatio = ClampRatio(axis, _splitterStartRatio + delta / Math.Max(1, available));
        var vertical = axis == "vertical" ? _splitterLastRatio : GetRatio("vertical");
        var horizontal = axis == "horizontal" ? _splitterLastRatio : GetRatio("horizontal");
        SurfaceLayout.ColumnDefinitions[0].Width = new GridLength(vertical, GridUnitType.Star);
        SurfaceLayout.ColumnDefinitions[2].Width = new GridLength(1 - vertical, GridUnitType.Star);
        SurfaceLayout.RowDefinitions[0].Height = new GridLength(horizontal, GridUnitType.Star);
        SurfaceLayout.RowDefinitions[2].Height = new GridLength(1 - horizontal, GridUnitType.Star);
        UpdateRatioBubbles(vertical, horizontal);
        SetSplitterChrome(thumb, hover: true, dragging: true, blocked: false);
        e.Handled = true;
    }

    private void OnSplitterPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        EndSplitterDrag(sender as SplitterThumb, e.Pointer, commit: true);
    }

    private void OnSplitterPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        EndSplitterDrag(sender as SplitterThumb, e.Pointer, commit: true);
    }

    private void EndSplitterDrag(SplitterThumb? thumb, Pointer pointer, bool commit)
    {
        if (!_splitterPressing && !_splitterDragging)
        {
            return;
        }

        var axis = _splitterOrientation == SplitterThumbOrientation.Vertical ? "vertical" : "horizontal";
        var ratio = _splitterLastRatio;
        _splitterDragging = false;
        _splitterPressing = false;
        _splitterBlocked = false;
        _splitterPointerId = 0;

        if (thumb is not null)
        {
            thumb.ReleasePointerCapture(pointer);
            SetSplitterChrome(thumb, hover: false, dragging: false, blocked: false);
        }

        StopKeyWatcher();
        if (_splitterFrozen)
        {
            _splitterFrozen = false;
            UnfreezeHosts();
        }

        if (commit && ratio >= 0)
        {
            VM.Config.Window.SurfaceLayoutRatios[RatioKey(axis)] = ratio;
            SaveSurfaceLayoutPreference("surface-layout.save-drag-ratio");

            ApplyRatios();
        }
    }

    private void StopKeyWatcher() => _keyWatcher?.Stop();

    private void OnSplitterKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not SplitterThumb thumb
            || thumb.Visibility != Visibility.Visible
            || !CanDrag(thumb.Orientation == SplitterThumbOrientation.Vertical ? "vertical" : "horizontal"))
        {
            return;
        }

        var axis = thumb.Orientation == SplitterThumbOrientation.Vertical ? "vertical" : "horizontal";
        var decrease = axis == "vertical" ? Windows.System.VirtualKey.Left : Windows.System.VirtualKey.Up;
        var increase = axis == "vertical" ? Windows.System.VirtualKey.Right : Windows.System.VirtualKey.Down;
        var shift = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var step = e.Key == Windows.System.VirtualKey.Home ? 0.5
            : Math.Clamp(GetRatio(axis) + (e.Key == decrease ? -1 : 1) * (shift ? 0.01 : 0.05), 0.05, 0.95);
        if (e.Key != decrease && e.Key != increase && e.Key != Windows.System.VirtualKey.Home)
        {
            return;
        }

        VM.Config.Window.SurfaceLayoutRatios[RatioKey(axis)] = ClampRatio(axis, step);
        SaveSurfaceLayoutPreference("surface-layout.save-keyboard-ratio");

        ApplyRatios();
        e.Handled = true;
    }

    private void OnSplitterDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        => ResetSplitterRatio();

    private void ResetSplitterRatio()
    {
        var axis = _splitterOrientation == SplitterThumbOrientation.Horizontal ? "horizontal" : "vertical";
        VM.Config.Window.SurfaceLayoutRatios[RatioKey(axis)] = 0.5;
        SaveSurfaceLayoutPreference("surface-layout.save-reset-ratio");

        ApplyRatios();
    }

    private void SaveSurfaceLayoutPreference(string operation)
    {
        var correlation = Guid.NewGuid().ToString("N")[..12];
        try
        {
            if (!VM.SaveConfig(correlation)) FailureLog.Write(operation, correlation: correlation);
        }
        catch (Exception error) { FailureLog.Write(operation, error, correlation); }
    }

    // ---------------- 交互 ----------------

    private void OnPrevPageClicked(object sender, RoutedEventArgs e)
    {
        _gridPage = Math.Max(0, _gridPage - 1);
        _animateNextLayout = true;
        LayoutSurfaces();
    }

    private void OnNextPageClicked(object sender, RoutedEventArgs e)
    {
        _gridPage++;
        _animateNextLayout = true;
        LayoutSurfaces();
    }

    /// <summary>
    /// 翻页后给整个画面网格播入场动画（淡入 + 轻微上移，200ms）。
    /// 只在翻页时播：LayoutSurfaces 每 1Hz 也会跑，那次不播，否则每秒闪一次。
    /// </summary>
    private void PlaySurfaceLayoutEntrance()
    {
        CancelSurfaceLayoutAnimation();

        if (!_pageAlive || !SurfaceLayout.IsLoaded)
        {
            return;
        }

        var duration = new Duration(TimeSpan.FromMilliseconds(180));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var transform = new CompositeTransform { TranslateY = 10 };
        SurfaceLayout.RenderTransform = transform;
        SurfaceLayout.Opacity = 0;

        var board = new Storyboard();

        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = duration,
            EasingFunction = ease,
        };
        Storyboard.SetTarget(fade, SurfaceLayout);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var slide = new DoubleAnimation
        {
            To = 0,
            Duration = duration,
            EasingFunction = ease,
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "TranslateY");

        board.Children.Add(fade);
        board.Children.Add(slide);
        board.Completed += OnSurfaceLayoutAnimationCompleted;

        _surfaceLayoutBoard = board;
        board.Begin();
    }

    /// <summary>停掉网格动画并复原：撤 HoldEnd、摘掉动画专用的 RenderTransform。</summary>
    private void CancelSurfaceLayoutAnimation()
    {
        if (_surfaceLayoutBoard is Storyboard board)
        {
            board.Completed -= OnSurfaceLayoutAnimationCompleted;
            board.Stop();
            _surfaceLayoutBoard = null;
        }

        if (SurfaceLayout.IsLoaded)
        {
            SurfaceLayout.Opacity = 1;
            SurfaceLayout.RenderTransform = null;
        }
    }

    private void OnSurfaceLayoutAnimationCompleted(object? sender, object e) => CancelSurfaceLayoutAnimation();

    private void OnOpenChannelManagerClicked(object sender, RoutedEventArgs e) => VM.Navigate("channel-mgmt");

    /// <summary>给当前网格里还没画面的通道各建一条内嵌连接（只看画面，不下发任务）。</summary>
    private async void OnConnectAllClicked(object sender, RoutedEventArgs e)
    {
        var pending = VM.SurfaceGridChannelIds.Where(id => !VM.HasSurface(id)).ToList();
        if (pending.Count == 0)
        {
            VM.AppendLog("[汇总] 全部通道都已经有画面了。");
            return;
        }

        try
        {
            if (await VM.ConfirmSingleSessionBeforeConnectAsync($"「连接全部通道」（{pending.Count} 条）"))
                await VM.ConnectChannelsSurfaceNowAsync(pending);
        }
        catch (Exception ex)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.rdp-multi-view-page-xa.on-connect-all-clic.7e1496d1", handledRoute: true);
            AppPaths.WriteStartupError(ex);
        }
    }

    private void OnCellConnect(object? sender, string channelId)
    {
        if (!VM.UsesMstscaxMode)
        {
            VM.ConnectChannelSurface(channelId);
            return;
        }

        // mstscax：按该格锚点的物理尺寸建宿主，免得先生成一个大窗口再缩回来（会闪）
        var cell = _cells.FirstOrDefault(c => c.ChannelId == channelId);
        var scale = XamlRoot?.RasterizationScale ?? 1.0;
        var target = cell?.MstscaxHostTarget;
        var width = target is not null && target.ActualWidth > 0
            ? (int)Math.Round(target.ActualWidth * scale)
            : 1280;
        var height = target is not null && target.ActualHeight > 0
            ? (int)Math.Round(target.ActualHeight * scale)
            : 720;

        VM.ConnectChannelSurface(channelId, width, height);
    }

    /// <summary>「断开」：只释放该通道的内嵌连接，目标会话与代理照常保留。</summary>
    private void OnCellDisconnect(object? sender, string channelId)
    {
        var fullScreen = string.Equals(_nativeFullScreenChannel, channelId, StringComparison.OrdinalIgnoreCase)
            ? _nativeFullScreen : null;
        fullScreen?.Exit();
        if (VM.UsesMstscaxMode)
        {
            // mstscax：断开 = 销毁这一路的宿主与控件（远端会话保留）
            VM.CloseMstscaxChannel(channelId);
            if (fullScreen?.IsFullScreen == true) fullScreen.Exit();
            LayoutSurfaces();
            return;
        }

        VM.DisposeSurface(channelId);
        LayoutSurfaces();
    }

    /// <summary>某格点了「锁定」：把状态取反并落到该通道的宿主窗口上。</summary>
    private void OnCellMstscaxLock(object? sender, string channelId)
    {
        VM.SetMstscaxInputLocked(channelId, !VM.IsMstscaxInputLocked(channelId));
        LayoutSurfaces();
    }

    /// <summary>
    /// 把某格的 mstscax 宿主摆到该格锚点的屏幕矩形上（物理像素）。
    ///
    /// <para>页面本身在 DIP 坐标里排版，宿主要物理像素 —— 必须乘 <c>RasterizationScale</c>，
    /// 否则高 DPI 下每格画面会偏小且错位。</para>
    /// </summary>
    private void PlaceMstscaxHost(RdpSurfaceCell cell, string channelId)
    {
        // 纹理模式的宿主是固定位置的隐身窗口，不参与格子布局。
        if (VM.IsMstscaxCaptureMode)
        {
            return;
        }

        // 冻结期间宿主是故意藏着的（显示的是缓存帧）。
        // 1Hz 的 LayoutSurfaces 也会走到这里 —— 不拦住它会把宿主又显示出来。
        if (_hostsFrozen)
        {
            return;
        }

        var hwnd = HostHwnd;
        if (!_pageAlive || hwnd == IntPtr.Zero)
        {
            return;
        }

        var surface = VM.GetMstscaxSurface(channelId);
        if (surface is null || surface.HostHwnd == IntPtr.Zero)
        {
            return;
        }

        var target = cell.MstscaxHostTarget;
        if (target.ActualWidth <= 0 || target.ActualHeight <= 0)
        {
            return;
        }

        var scale = XamlRoot?.RasterizationScale ?? 1.0;
        var origin = target.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point());
        var x = (int)Math.Round(origin.X * scale);
        var y = (int)Math.Round(origin.Y * scale);
        var width = (int)Math.Round(target.ActualWidth * scale);
        var height = (int)Math.Round(target.ActualHeight * scale);

        VM.SyncMstscaxBounds(channelId, hwnd, x, y, width, height, visible: true);
        // 记下来，LayoutUpdated 那一侧据此判断「没变就别再调」
        _hostRectCache[channelId] = (x, y, width, height);
    }

    /// <summary>
    /// 每帧布局结束后把宿主窗口对齐到锚点的屏幕矩形。
    ///
    /// <para>为什么要挂在 <c>LayoutUpdated</c> 上：拖动窗口边框 / 拖分隔条时，XAML 是每帧重排的，
    /// 而原生 HWND 只能靠我们主动 <c>SetWindowPos</c>。只走 1Hz 定时器会明显滞后 ——
    /// 画面拖在旧位置，越出格子甚至压住相邻格。</para>
    ///
    /// <para>短路：锚点矩形没变就不调（<c>LayoutUpdated</c> 每帧都来，不判会白白刷 SetWindowPos）。</para>
    /// </summary>
    private void OnLayoutUpdatedForHosts(object? sender, object e)
    {
        // 冻结期间宿主是隐藏的，位置等解冻时一次性对齐
        if (!_pageAlive || !VM.IsMstscaxMode || _hostsFrozen)
        {
            return;
        }

        var hwnd = HostHwnd;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var scale = XamlRoot?.RasterizationScale ?? 1.0;

        foreach (var cell in _cells)
        {
            if (cell.Visibility != Visibility.Visible || !cell.IsMstscaxMode)
            {
                continue;
            }

            var channelId = cell.ChannelId;
            if (channelId.Length == 0)
            {
                continue;
            }

            var surface = VM.GetMstscaxSurface(channelId);
            if (surface is null || surface.HostHwnd == IntPtr.Zero)
            {
                continue;
            }

            var target = cell.MstscaxHostTarget;
            if (target.ActualWidth <= 0 || target.ActualHeight <= 0)
            {
                continue;
            }

            var origin = target.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point());
            var rect = (
                X: (int)Math.Round(origin.X * scale),
                Y: (int)Math.Round(origin.Y * scale),
                Width: (int)Math.Round(target.ActualWidth * scale),
                Height: (int)Math.Round(target.ActualHeight * scale));

            if (_hostRectCache.TryGetValue(channelId, out var previous) && previous == rect)
            {
                continue;
            }

            _hostRectCache[channelId] = rect;
            VM.SyncMstscaxBounds(channelId, hwnd,
                rect.X, rect.Y, rect.Width, rect.Height, visible: true);
        }
    }

    /// <summary>
    /// 回到页面时每格各自做「模糊 → 清晰」渐变，全部结束后把画面交回宿主。
    /// 缓存从 <see cref="MainViewModel.SurfaceFreezeCache"/> 取 —— 页面重建后页面字段已经没了。
    /// </summary>
    private void BeginReturnTransitions()
    {
        var any = false;

        foreach (var cell in _cells)
        {
            if (cell.Visibility != Visibility.Visible || !cell.IsMstscaxMode)
            {
                continue;
            }

            var channelId = cell.ChannelId;
            if (channelId.Length == 0)
            {
                continue;
            }

            if (!VM.SurfaceFreezeCache.TryGetValue(channelId, out var cache))
            {
                continue;
            }

            cell.ShowReturnTransition(cache.Sharp, cache.Blurred);
            any = true;
        }

        if (!any)
        {
            return;
        }

        // 过渡期间宿主保持隐藏（airspace：HWND 会盖住 XAML 帧）
        _hostsFrozen = true;

        _returnTimer?.Stop();
        _returnTimer = DispatcherQueue.CreateTimer();
        _returnTimer.Interval = TimeSpan.FromMilliseconds(840);
        _returnTimer.IsRepeating = false;
        _returnTimer.Tick += (sender, _) =>
        {
            sender.Stop();
            _hostsFrozen = false;
            UnfreezeHosts();
        };
        _returnTimer.Start();
    }

    /// <summary>回来过渡的收尾定时器（保活，局部变量会被 GC）。</summary>
    private DispatcherQueueTimer? _returnTimer;

    // ---------------- 画面缓存 + 拖动冻结 ----------------

    /// <summary>
    /// 每 750ms 给每格存一张 1/8 的静态帧。
    ///
    /// <para>为什么要缓存：拖动时如果现场抓帧，4 路要 100ms+，用户按下边框后要等一阵才看到东西。
    /// 缓存好之后拖动首帧直接拿最近一张显示 —— 零延迟。代价是缓存最多 750ms 旧，
    /// 但模糊帧本来就是过渡画面，看不出差别。</para>
    /// </summary>
    private void StartCacheTimer()
    {
        _cacheTimer?.Stop();
        _cacheTimer = DispatcherQueue.CreateTimer();
        _cacheTimer.Interval = TimeSpan.FromMilliseconds(750);
        _cacheTimer.IsRepeating = true;
        _cacheTimer.Tick += (_, _) => RefreshFreezeCache();
        _cacheTimer.Start();
    }

    /// <summary>
    /// 刷新一次缓存。
    ///
    /// <para>UI 线程抓图，后台缩放、模糊和编码。创建位图、发起解码及发布都显式投递到 UI 线程。</para>
    ///
    /// <para>为什么必须显式 enqueue：WinUI 3 桌面版的 <c>await Task.Run(...)</c> 续体
    /// **不保证回到 UI 线程**（实测 <c>RPC_E_WRONG_THREAD / 0x8001010E</c>，
    /// <c>DispatcherQueue.GetForCurrentThread() is null</c>）。<c>BitmapImage.SetSourceAsync</c>
    /// 在非 UI 线程上必失败。</para>
    /// </summary>
    private void RefreshFreezeCache()
    {
        // 冻结期间宿主是藏着的，抓到的是黑底 —— 跳过，保住上一张好图。
        // 弹窗期间同理：画面窗口已被闸门藏起来，这时候抓会把模糊底图刷成黑的。
        if (!_pageAlive || !VM.IsMstscaxMode || _hostsFrozen || MstscaxVisibilityGate.IsSuspended)
        {
            return;
        }

        // 上一拍还没跑完就跳过这一拍（避免堆积）
        if (Interlocked.CompareExchange(ref _cacheBusy, 1, 0) != 0)
        {
            return;
        }

        var attempt = new FreezeAttempt(Volatile.Read(ref _freezeCacheGeneration), Guid.NewGuid().ToString("N")[..12]);
        Bitmap? screen = null;
        var handedOff = false;
        try
        {
            var cells = CollectCells(attempt);
            if (cells.Count == 0) return;

            // 两个矩形不是一回事，别混用：
            //   Window  = 控件窗口的屏幕矩形（PrintWindow 抓的是这个尺寸，用来对齐）
            //   Content = 其中「远端桌面内容」的那块（16:9 等比，裁帧用这个）
            var bounds = Rectangle.Empty;
            foreach (var cell in cells)
            {
                bounds = bounds.IsEmpty ? cell.Window : Rectangle.Union(bounds, cell.Window);
            }

            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                ReportFreezeFailure("prepare", attempt, new InvalidOperationException("缓存抓取区域无效。"));
                return;
            }

            var dispatcher = DispatcherQueue;
            screen = CaptureScreenSnapshot(bounds, cells, attempt);
            EndFreezeFailure("prepare", attempt);
            if (screen is null) return;

            var captured = screen;
            _ = Task.Run(() => ProcessFreezeFramesAsync(captured, bounds, cells, dispatcher, attempt));
            handedOff = true;
        }
        catch (Exception error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.rdp-multi-view-page-xa.refresh-freeze-cach.4b73aec8", handledRoute: true);
            ReportFreezeFailure("prepare", attempt, error);
        }
        finally
        {
            if (!handedOff)
            {
                try { screen?.Dispose(); }
                catch (Exception error) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.rdp-multi-view-page-xa.refresh-freeze-cach.744a400d", handledRoute: true);
                    ReportFreezeFailure("dispose-bitmap", attempt, error);
                }
                finally { Interlocked.Exchange(ref _cacheBusy, 0); }
            }
        }
    }

    private async Task ProcessFreezeFramesAsync(Bitmap screen, Rectangle bounds, List<FreezeCell> cells,
        DispatcherQueue dispatcher, FreezeAttempt attempt)
    {
        try
        {
            var encoded = new (byte[] Sharp, byte[] Blurred)?[cells.Count];
            using (screen)
            {
                for (var i = 0; i < cells.Count; i++)
                {
                    if (attempt.Generation != Volatile.Read(ref _freezeCacheGeneration)) return;
                    var cell = cells[i];
                    var content = cell.Content;
                    content.Offset(-bounds.X, -bounds.Y);
                    try
                    {
                        encoded[i] = CropAndEncodeFreezePair(screen, content);
                        if (encoded[i] is not null) EndFreezeFailure("encode", attempt, cell.Slot);
                    }
                    catch (Exception error) {
                        if (FailureLog.HandledRouteTraceEnabled)
                            FailureLog.Write("catch-route.delegated.rdp-multi-view-page-xa.process-freeze-fram.7c9c1e71", handledRoute: true);
                        ReportFreezeFailure("encode", attempt, error, cell.Slot);
                    }
                }
            }

            for (var i = 0; i < encoded.Length; i++)
            {
                if (attempt.Generation != Volatile.Read(ref _freezeCacheGeneration)) return;
                if (encoded[i] is not { } pair) continue;
                var cell = cells[i];
                var phase = "decode-sharp";
                try
                {
                    var sharp = await DecodeFreezeImageAsync(pair.Sharp, dispatcher, attempt, cell.Slot).ConfigureAwait(false);
                    EndFreezeFailure(phase, attempt, cell.Slot);
                    phase = "decode-blurred";
                    var blurred = await DecodeFreezeImageAsync(pair.Blurred, dispatcher, attempt, cell.Slot).ConfigureAwait(false);
                    EndFreezeFailure(phase, attempt, cell.Slot);
                    phase = "publish";
                    var published = await DispatchFreezeCacheAsync(dispatcher, attempt, cell.Slot, () =>
                    {
                        if (!CanPublishFreezeFrame(attempt, cell)) return false;
                        _sharpCache[cell.ChannelId] = sharp;
                        _freezeCache[cell.ChannelId] = blurred;
                        VM.SurfaceFreezeCache[cell.ChannelId] = (sharp, blurred);
                        return true;
                    }).ConfigureAwait(false);
                    if (published) EndFreezeFailure(phase, attempt, cell.Slot);
                }
                catch (FreezeDispatchException) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.forwarded.rdp-multi-view-page-xa.process-freeze-fram.0ae6dcfb", handledRoute: true);
                    return;
                }
                catch (Exception error) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.rdp-multi-view-page-xa.process-freeze-fram.8c032efe", handledRoute: true);
                    ReportFreezeFailure(phase, attempt, error, cell.Slot);
                }
            }
            EndFreezeFailure("process-frames", attempt);
        }
        catch (Exception error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.rdp-multi-view-page-xa.process-freeze-fram.72663ffe", handledRoute: true);
            ReportFreezeFailure("process-frames", attempt, error);
        }
        finally { Interlocked.Exchange(ref _cacheBusy, 0); }
    }

    private bool CanPublishFreezeFrame(FreezeAttempt attempt, FreezeCell cell) =>
        attempt.Generation == Volatile.Read(ref _freezeCacheGeneration) && _pageAlive && !_hostsFrozen && VM.IsMstscaxMode
        && !MstscaxVisibilityGate.IsSuspended && cell.Cell.Visibility == Visibility.Visible && cell.Cell.IsMstscaxMode
        && string.Equals(cell.Cell.ChannelId, cell.ChannelId, StringComparison.OrdinalIgnoreCase)
        && ReferenceEquals(VM.GetMstscaxSurface(cell.ChannelId), cell.Surface) && cell.Surface.ControlHwnd == cell.ControlHwnd;

    private void ReportFreezeFailure(string phase, FreezeAttempt attempt, Exception error, int? slot = null)
    {
        lock (_freezeCacheFailures)
        {
            var operation = "surface-freeze." + phase;
            if (attempt.Generation != _freezeCacheGeneration)
            {
                FailureLog.Write(operation, error, attempt.Correlation, code: slot);
                return;
            }
            if (!_freezeCacheFailures.TryGetValue((phase, slot), out var failure))
            {
                failure = new FailureLog.RepeatedFailure(operation, code: slot);
                _freezeCacheFailures.Add((phase, slot), failure);
            }
            failure.Report(error, attempt.Correlation);
        }
    }

    private void EndFreezeFailure(string phase, FreezeAttempt attempt, int? slot = null)
    {
        lock (_freezeCacheFailures)
        {
            if (attempt.Generation == _freezeCacheGeneration && _freezeCacheFailures.Remove((phase, slot), out var failure))
                failure.End(recovered: true);
        }
    }

    /// <summary>
    /// 收集本次要处理的格：可见 + mstscax 模式 + 有通道 + 有画面。
    ///
    /// <para>返回两个矩形：<c>Window</c> = 控件窗口的屏幕矩形（PrintWindow 抓图对齐用），
    /// <c>Content</c> = 其中远端桌面内容所占的等比子矩形（裁帧用）。</para>
    /// </summary>
    private List<FreezeCell> CollectCells(FreezeAttempt attempt)
    {
        var cells = new List<FreezeCell>(_cells.Count);

        for (var i = 0; i < _cells.Count; i++)
        {
            var cell = _cells[i];
            var slot = i + 1;
            if (cell.Visibility != Visibility.Visible || !cell.IsMstscaxMode)
            {
                UpdateFreezeSlot(slot, IntPtr.Zero);
                continue;
            }

            var channelId = cell.ChannelId;
            if (channelId.Length == 0)
            {
                UpdateFreezeSlot(slot, IntPtr.Zero);
                continue;
            }

            var surface = VM.GetMstscaxSurface(channelId);
            var controlHwnd = surface?.ControlHwnd ?? IntPtr.Zero;
            UpdateFreezeSlot(slot, controlHwnd);
            if (surface is null || surface.HostHwnd == IntPtr.Zero || controlHwnd == IntPtr.Zero)
            {
                continue;
            }

            // 只抓画面本身（控件窗口的屏幕矩形），不抓格子的留白和黑边。
            if (!NativeMethods.GetWindowRect(controlHwnd, out var windowRect))
            {
                var error = Marshal.GetLastPInvokeError();
                ReportFreezeFailure("get-window-rect", attempt, new Win32Exception(error), slot);
                continue;
            }
            EndFreezeFailure("get-window-rect", attempt, slot);

            var width = windowRect.Right - windowRect.Left;
            var height = windowRect.Bottom - windowRect.Top;
            if (width <= 0 || height <= 0)
            {
                continue;
            }

            // ⚠️ 控件窗口 ≠ 远端桌面内容：mstscax 的 SmartSizing 会把远端桌面按**原比例**
            // 缩放后**居中**放进控件，控件多出来的部分是控件自己画的黑色边条。
            // 直接把整个控件矩形抓下来，缓存帧的宽高比就成了「格子比例」——
            // 回到别的格子（换主 / 换布局）时再怎么设 Stretch 都对不上，看着就是被拉伸铺满。
            // 这里按远端桌面比例把内容区裁出来，缓存帧从此恒为 16:9（或该分辩率本身的比），
            // 显示端 Uniform 就能原样等比摆回去，黑边由黑底锚点补 —— 和实时画面完全一致。
            var content = FitContentRect(windowRect.Left, windowRect.Top, width, height,
                surface.DesktopWidth, surface.DesktopHeight);
            if (content.Width < 8 || content.Height < 8)
            {
                continue;
            }

            var window = new Rectangle(windowRect.Left, windowRect.Top, width, height);
            cells.Add(new FreezeCell(slot, cell, channelId, surface, controlHwnd, content, window));
        }

        return cells;
    }

    private void UpdateFreezeSlot(int slot, IntPtr controlHwnd)
    {
        if (_freezeCacheWindowBySlot.GetValueOrDefault(slot) == controlHwnd) return;
        _freezeCacheWindowBySlot[slot] = controlHwnd;
        lock (_freezeCacheFailures)
        {
            foreach (var key in _freezeCacheFailures.Keys.Where(key => key.Slot == slot).ToArray())
            {
                _freezeCacheFailures[key].End(recovered: false);
                _freezeCacheFailures.Remove(key);
            }
        }
    }

    /// <summary>
    /// 在 widget 矩形里算出「远端桌面内容」所占的子矩形（居中、等比）。
    ///
    /// <para>mstscax 的 SmartSizing 语义：把远端桌面（<paramref name="desktopWidth"/>×
    /// <paramref name="desktopHeight"/>）按原比例缩放到能放进控件，居中，四周留黑。
    /// 所以内容区就是控件矩形里最大的那个同比例居中矩形。</para>
    ///
    /// <para>远端分辨率缺失（0）时退回整个矩形 —— 宁可按格子比例抓，也别返回空。</para>
    /// </summary>
    private static Rectangle FitContentRect(int x, int y, int width, int height, int desktopWidth, int desktopHeight)
    {
        if (desktopWidth <= 0 || desktopHeight <= 0)
        {
            return new Rectangle(x, y, width, height);
        }

        var aspect = (double)desktopWidth / desktopHeight;
        var contentWidth = width;
        var contentHeight = (int)Math.Round(width / aspect);
        if (contentHeight > height)
        {
            contentHeight = height;
            contentWidth = (int)Math.Round(height * aspect);
        }

        if (contentWidth <= 0 || contentHeight <= 0)
        {
            return new Rectangle(x, y, width, height);
        }

        return new Rectangle(
            x + (width - contentWidth) / 2,
            y + (height - contentHeight) / 2,
            contentWidth,
            contentHeight);
    }

    /// <summary>某一格尺寸变了 → 进入拖动冻结（用缓存帧顶住，零延迟）。</summary>
    private void OnHostSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!_pageAlive || !VM.IsMstscaxMode)
        {
            return;
        }

        if (!_hostsFrozen)
        {
            FreezeWithCache();
        }
    }

    /// <summary>
    /// 进入冻结：立刻藏宿主 + 显示缓存帧。两者都是同步操作，按下边框那一刻就生效。
    /// 没缓存过的格留黑底（等价于 letterbox）。
    /// </summary>
    private void FreezeWithCache()
    {
        FreezeWithCache(blurFreeze: false);
    }

    /// <summary>
    /// 进入冻结：藏宿主 + 显示缓存帧。
    ///
    /// <para><paramref name="blurFreeze"/>=true 用于「换主 / 换布局」：只铺模糊帧、不播
    /// 清晰→模糊的 280ms 过渡。换主动画自己也 280ms，两者叠在一起会变成
    /// 「画面一边缩放一边变糊」，也就是用户说的「画面跟着动画跑」。</para>
    ///
    /// <para><paramref name="blurFreeze"/>=false 用于拖动分隔条 / 交换槽位这类手势：
    /// 那里需要「拖着慢慢变糊」的手感。</para>
    /// </summary>
    private void FreezeWithCache(bool blurFreeze)
    {
        _hostsFrozen = true;

        // 手势冻结的「松手就解冻」守望要停掉：换主时它会第一拍就看到左键已松开，
        // 当场解冻，把宿主放回动画中途的位置。
        if (blurFreeze)
        {
            _keyWatcher?.Stop();
        }

        foreach (var cell in _cells)
        {
            if (cell.Visibility != Visibility.Visible || !cell.IsMstscaxMode)
            {
                continue;
            }

            var channelId = cell.ChannelId;
            if (channelId.Length == 0)
            {
                continue;
            }

            if (blurFreeze)
            {
                // 换主：直接定格在模糊帧上，画面本体不参与动画。
                _freezeCache.TryGetValue(channelId, out var blurredFrame);
                cell.ShowBlurFreeze(blurredFrame);
            }
            // 有清晰+模糊两份就走「清晰 → 模糊」过渡；只有模糊版就直接铺上
            else if (_sharpCache.TryGetValue(channelId, out var sharp) &&
                     _freezeCache.TryGetValue(channelId, out var blurred))
            {
                cell.ShowFreezeTransition(sharp, blurred);
            }
            else if (_freezeCache.TryGetValue(channelId, out var onlyBlurred))
            {
                cell.ShowFreezeTransition(onlyBlurred, onlyBlurred);
            }

            HideMstscaxHost(channelId);
        }

        // ⚠️ 手势冻结才起「松手就解冻」的守望。
        //
        // 换主/换布局是程序主动的重排，与鼠标按键毫无关系：那个 60ms 计时器
        // 第一拍就会看到左键已松开（点按钮/按 Ctrl+方向键之后），当场解冻 ——
        // 于是宿主动画中途就跳位，两层错位，正是「画面跟着动画跑」的现场。
        // 这条路径的冻结只由动画的 Completed 解除。
        if (!blurFreeze)
        {
            StartKeyWatcher();
        }
    }

    /// <summary>退出冻结：撤掉静态帧，宿主摆回锚点。</summary>
    private void UnfreezeHosts()
    {
        if (!_hostsFrozen)
        {
            return;
        }

        _hostsFrozen = false;

        foreach (var cell in _cells)
        {
            cell.HideFreezeFrame();
        }

        _hostRectCache.Clear();

        foreach (var cell in _cells)
        {
            if (cell.Visibility != Visibility.Visible || !cell.IsMstscaxMode)
            {
                continue;
            }

            if (cell.ChannelId.Length > 0)
            {
                PlaceMstscaxHost(cell, cell.ChannelId);
            }
        }
    }

    /// <summary>盯着鼠标左键：松开才解冻。8 秒兜底防止一直冻着。</summary>
    private void StartKeyWatcher()
    {
        _keyWatcher ??= DispatcherQueue.CreateTimer();
        _keyWatcher.Stop();
        _keyWatcher.Interval = TimeSpan.FromMilliseconds(60);
        _keyWatcher.IsRepeating = true;
        _keyWatcher.Tick -= OnKeyWatchTick;
        _keyWatcher.Tick += OnKeyWatchTick;
        _freezeWatchStart = Environment.TickCount64;
        _keyWatcher.Start();
    }

    private void OnKeyWatchTick(DispatcherQueueTimer sender, object args)
    {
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

    /// <summary>
    /// 抓屏幕上的一块区域成一张**独立**位图（调用方负责 Dispose）。
    /// 给后台线程用时必须走这个，不能复用缓冲。
    /// </summary>
    private Bitmap? CaptureScreenSnapshot(Rectangle bounds, List<FreezeCell> cells, FreezeAttempt attempt)
    {
        Bitmap? bitmap = null;
        var phase = "screen-copy";
        try
        {
            bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen(bounds.X, bounds.Y, 0, 0,
                    new Size(bounds.Width, bounds.Height), CopyPixelOperation.SourceCopy);
                EndFreezeFailure(phase, attempt);

                // PrintWindow 取得窗口自身的画面。空白、尺寸变化或失败时沿用屏幕像素。
                foreach (var cell in cells)
                {
                    var cellPhase = "window-copy";
                    try
                    {
                        using var direct = MstscaxFrameProbe.CaptureWindowContentChecked(cell.ControlHwnd);
                        EndFreezeFailure(cellPhase, attempt, cell.Slot);
                        if (direct is null) continue;

                        var local = cell.Window;
                        local.Offset(-bounds.X, -bounds.Y);
                        if (Math.Abs(direct.Width - local.Width) > 4 || Math.Abs(direct.Height - local.Height) > 4) continue;
                        cellPhase = "window-overlay";
                        graphics.DrawImage(direct, local);
                        EndFreezeFailure(cellPhase, attempt, cell.Slot);
                    }
                    catch (Exception error) {
                        if (FailureLog.HandledRouteTraceEnabled)
                            FailureLog.Write("catch-route.delegated.rdp-multi-view-page-xa.capture-screen-snap.019743fd", handledRoute: true);
                        ReportFreezeFailure(cellPhase, attempt, error, cell.Slot);
                    }
                }
                phase = "release-graphics";
            }
            EndFreezeFailure(phase, attempt);
            return bitmap;
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.rdp-multi-view-page-xa.capture-screen-snap.4305095d", handledRoute: true);
            ReportFreezeFailure(phase, attempt, error);
            try { bitmap?.Dispose(); }
            catch (Exception disposeError) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-multi-view-page-xa.capture-screen-snap.550f3298", handledRoute: true);
                ReportFreezeFailure("dispose-bitmap", attempt, disposeError);
            }
            return null;
        }
    }

    /// <summary>
    /// 从大图里裁出一格，缩到 1/2 后生成两张 PNG：一张清晰、一张高斯近似模糊。
    ///
    /// <para>为什么要两张：拖动过渡需要「先清晰、再慢慢模糊」。只有模糊版的话，
    /// 一进去就是糊的，没有过渡感。</para>
    /// </summary>
    private static (byte[] Sharp, byte[] Blurred)? CropAndEncodeFreezePair(Bitmap source, Rectangle rect)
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
        using var blurred = new MemoryStream();
        small.Save(blurred, ImageFormat.Png);
        return (sharp, blurred.ToArray());
    }

    /// <summary>
    /// 三次箱式模糊近似高斯（原地）。每次「水平一遍 + 垂直一遍」是一遍，
    /// 三遍的卷积核已经非常接近高斯分布，但比真高斯快得多。
    /// </summary>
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

    /// <summary>沿一个方向做滑动窗口均值（可分离卷积的一半）。</summary>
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
                    // 初始化窗口（边界按最左像素延展）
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

    private sealed class FreezeDispatchException() : InvalidOperationException("静止帧缓存的 UI 操作已结束。") { }

    private Task<T> DispatchFreezeCacheAsync<T>(DispatcherQueue dispatcher, FreezeAttempt attempt, int slot, Func<T> action)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(() =>
            {
                try
                {
                    if (attempt.Generation != Volatile.Read(ref _freezeCacheGeneration) || !_pageAlive)
                    {
                        completion.TrySetException(new FreezeDispatchException());
                        return;
                    }
                    EndFreezeFailure("ui-dispatch", attempt, slot);
                    completion.TrySetResult(action());
                }
                catch (Exception error) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.forwarded.rdp-multi-view-page-xa.dispatch-freeze-cac.be7e359d", handledRoute: true);
                    completion.TrySetException(error);
                }
            }))
        {
            var rejected = new FreezeDispatchException();
            ReportFreezeFailure("ui-dispatch", attempt, rejected, slot);
            completion.TrySetException(rejected);
        }
        return completion.Task;
    }

    /// <summary>后台写内存流，在 UI 线程创建 XAML 位图并发起解码。</summary>
    private async Task<BitmapImage> DecodeFreezeImageAsync(byte[] png, DispatcherQueue dispatcher, FreezeAttempt attempt, int slot)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(png);
            var written = await writer.StoreAsync();
            if (written != png.Length || !await writer.FlushAsync())
                throw new IOException("静止帧内存流未完整写入。");
            writer.DetachStream();
        }

        stream.Seek(0);
        var decoding = await DispatchFreezeCacheAsync(dispatcher, attempt, slot, () =>
        {
            var image = new BitmapImage();
            return (Image: image, Action: image.SetSourceAsync(stream));
        }).ConfigureAwait(false);
        await decoding.Action;
        return decoding.Image;
    }

    /// <summary>把某路的宿主藏起来（翻页 / 离开页面 / 切回 FreeRDP 后端时）。</summary>
    private void HideMstscaxHost(string channelId)
    {
        if (channelId.Length == 0)
        {
            return;
        }

        VM.SetMstscaxBounds(channelId, HostHwnd, 0, 0, 0, 0, visible: false);
    }

    /// <summary>
    /// 格子顶条的状态文字：**画面（RDP）状态 + 目标机会话代理状态**。
    ///
    /// <para>两者分开看很重要：画面连着但代理没起（连的是上次残留的会话）、
    /// 代理在跑但画面没连（可以连），是两种完全不同的处境。</para>
    /// </summary>
    private string DescribeChannelState(string channelId)
    {
        var rdp = VM.DescribeMstscaxConnection(channelId);

        var agent = VM.IsChannelAgentOnline(channelId) switch
        {
            true => "代理在线",
            false => "代理离线",
            _ => "代理…",
        };

        return $"{rdp} · {agent}";
    }

    /// <summary>「弹出窗口」：把这路画面交到一个普通独立窗口，用户自己并排摆放。</summary>
    private void OnCellPopOut(object? sender, string channelId)
    {
        if (VM.IsMstscaxCaptureMode && sender is RdpSurfaceCell cell)
        {
            MstscaxCaptureWindow.Show(channelId, cell.CaptureView, fullScreen: false, OnSurfaceRefreshRequested);
            return;
        }
        PopOutSurface(channelId);
    }

    private void PopOutSurface(string channelId)
    {
        var client = VM.GetSurfaceClient(channelId);
        if (client is null)
        {
            return;
        }

        if (VM.IsSurfacePoppedOut(channelId))
        {
            VM.AppendLog($"[通道：{VM.ChannelDisplayName(channelId)}] 这路画面已经在独立窗口里了。");
            return;
        }

        // 顺序要紧：先把本格让出来（解挂），再让新窗口接管同一个 client，
        // 否则两个渲染器会同时挂在一条会话上互相打架。
        VM.MarkSurfacePoppedOut(channelId, true);
        LayoutSurfaces();

        var window = new RdpChannelWindow(client, channelId);

        window.Closed += (_, _) =>
        {
            // 同样先解挂、再归还，页面才会重新接管
            window.DetachView();
            VM.MarkSurfacePoppedOut(channelId, false);

            if (_pageAlive)
            {
                LayoutSurfaces();
            }
        };

        window.Activate();
        VM.AppendLog($"[通道：{VM.ChannelDisplayName(channelId)}] 画面已弹出到独立窗口。");
    }
}
