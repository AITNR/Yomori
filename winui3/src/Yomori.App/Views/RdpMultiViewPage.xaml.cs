// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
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
/// 「会话通道」的多画面页（见 <c>llmdoc/desktop/surface.mdx</c>）：
/// 左侧菜单点父项「会话通道」或子项「多画面（全部通道）」进来的**全部通道同屏**页面。
///
/// 网格逻辑原先长在 <see cref="RdpChannelPage"/> 里、还要靠一个「单画面 / 多画面」开关切换 ——
/// "在一条通道里看全部通道"本身概念就是拧的，现在整块搬到这里，通道页只管自己那一路。
///
/// <list type="bullet">
/// <item>网格 2×2、每页最多 4 格（4 路同时渲染是有意的上限），>4 分页；</item>
/// <item>列出的通道 = 配置里启用中的 + 本轮在跑的（见 <see cref="IMultiViewPage.SurfaceGridChannelIds"/>），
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
    /// <summary>本页是否还挂在可视树里（弹出窗口关闭回调据此决定要不要立即刷界面）。</summary>
    private bool _pageAlive;
    private int _pageGeneration;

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
    private bool _savingLayout;
    private bool CanFreeze => _cells.Any(cell => cell.Visibility == Visibility.Visible && cell.HasFreeze);
    private void FreezeWithCache(bool blurFreeze = false)
    {
        foreach (var cell in _cells.Where(c => c.Visibility == Visibility.Visible)) cell.Freeze(blurFreeze);
    }
    private void UnfreezeHosts()
    {
        foreach (var cell in _cells) cell.HideFreezeFrame();
    }
    public RdpMultiViewPage()
    {
        InitializeComponent();

        _cells.AddRange(new[] { Cell0, Cell1, Cell2, Cell3 });
        foreach (var cell in _cells)
        {
            cell.ShowFullScreenButton = true;
            cell.EnableResponsiveToolbar();
            cell.PopOutRequested += OnCellPopOut;
            cell.CodexRequested += OnCodexRequested;
            cell.FullScreenRequested += OnCellFullScreen;
            cell.DisconnectRequested += OnCellDisconnect;
            cell.ConnectRequested += OnCellConnect;
            cell.SwapGripPressed += OnSwapGripPressed;
            cell.SwapGripMoved += OnSwapGripMoved;
            cell.SwapGripReleased += OnSwapGripReleased;
            cell.SwapGripCanceled += OnSwapGripCanceled;
            cell.PromoteRequested += OnCellPromoteRequested;
            cell.KeyDown += OnCellKeyDown;
        }

        _layoutMode = VM.RdpSurfaceLayoutMode;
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
            EndSwapDrag();
            ApplyNarrowLayoutPolicy();
            ApplyRatios();
        };
        UpdateSplitterVisibility();

        // SurfaceRefreshRequested 改在 OnNavigatedTo 成对订阅：OnNavigatedFrom 会退订，
        // 只在构造函数订一次的话，切页回来后这条即时刷新就永久失效。
    }

    private void OnSurfaceRefreshRequested()
    {
        var pageGeneration = Volatile.Read(ref _pageGeneration);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_pageAlive && pageGeneration == Volatile.Read(ref _pageGeneration) && !_savingLayout)
            {
                SyncLayoutModeFromModel();
                LayoutSurfaces();
            }
        });
    }

    private static IMultiViewPage VM => App.MultiView;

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
        var pageGeneration = Interlocked.Increment(ref _pageGeneration);
        // 与 OnNavigatedFrom 成对：先退后订保证重复导航时也只订一次。
        VM.SurfaceRefreshRequested -= OnSurfaceRefreshRequested;
        VM.SurfaceRefreshRequested += OnSurfaceRefreshRequested;

        _pageAlive = true;
        SyncLayoutModeFromModel();
        LayoutSurfaces();
        // 与主控端 1Hz 轮询同节奏刷新展示。重复导航先停掉上一实例，
        // 否则旧定时器不会自动回收，会累积成每拍多次重排。
        _refreshTimer?.Stop();
        _refreshTimer = null;
        _refreshTimer = DispatcherQueue.CreateTimer();
        _refreshTimer.Interval = TimeSpan.FromSeconds(1);
        _refreshTimer.IsRepeating = true;
        _refreshTimer.Tick += (_, _) =>
        {
            if (_pageAlive && pageGeneration == Volatile.Read(ref _pageGeneration))
                LayoutSurfaces();
        };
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
        Interlocked.Increment(ref _pageGeneration);
        EndSwapDrag();

        _animateNextLayout = false;
        _refreshTimer?.Stop();
        _refreshTimer = null;
        VM.SurfaceRefreshRequested -= OnSurfaceRefreshRequested;
        CancelPromoteAnimation();
        CancelSurfaceLayoutAnimation();
        foreach (var cell in _cells) cell.Detach();
    }
    public void SuspendRefresh() => _refreshTimer?.Stop();

    /// <summary>主窗口恢复时重启重排，并立刻补一拍（否则要等最多 1 秒画面才对齐）。</summary>
    public void ResumeRefresh()
    {
        if (!_pageAlive || _savingLayout)
        {
            return;
        }

        LayoutSurfaces();
        _refreshTimer?.Start();
    }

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
                Style = (Style)Resources["LayoutPickerTitleStyle"],
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var hint = new TextBlock
            {
                Text = option.Hint,
                FontSize = 11,
                Style = (Style)Resources["LayoutPickerHintStyle"],
                TextWrapping = TextWrapping.Wrap,
            };
            var check = new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 14,
                Visibility = Visibility.Collapsed,
                Style = (Style)Resources["LayoutPickerCheckStyle"],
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
            Style = (Style)Resources["LayoutPickerHintStyle"],
            TextWrapping = TextWrapping.Wrap,
        });

        var flyout = new Flyout
        {
            Content = root,
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft,
            FlyoutPresenterStyle = (Style)Resources["LayoutPickerFlyoutPresenterStyle"],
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

    private async Task<bool> SaveLayoutChangeAsync(Func<Task<bool>> save)
    {
        if (!_pageAlive || _savingLayout) return false;
        var generation = _pageGeneration;
        _savingLayout = true;
        try { return await save() && _pageAlive && _pageGeneration == generation; }
        finally { _savingLayout = false; }
    }

    private async void ApplyLayoutMode(string mode)
    {
        mode = WindowConfig.NormalizeSurfaceLayoutMode(mode);
        if (mode == _layoutMode)
        {
            return;
        }

        if (!await SaveLayoutChangeAsync(() => VM.SaveLayoutAsync(mode)))
        {
            SyncLayoutModeFromModel();
            return;
        }
        SyncLayoutModeFromModel();

        // 换布局也走 FLIP：每格从旧形态插值到新形态，比整块淡入更能说明
        // 「谁被挪到哪了」—— 从 2×2 切到主画面+缩略栏时尤其明显。
        RelayoutWithFlip(announce: $"布局已切换为{LayoutModeLabel(mode)}");
    }

    private void SyncLayoutModeFromModel()
    {
        var mode = VM.RdpSurfaceLayoutMode;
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
    /// <para>动画复用同一通道和实例的缓存帧，避免重排时内容跳动。
    /// 对没有缓存的画面保留实时呈现。</para>
    /// </summary>
    private void RelayoutWithFlip(string? announce = null)
    {
        // 上一轮 FLIP 还没播完就又重排（连点布局 / 连按 Ctrl+方向键）：
        // 先把旧动画停掉并复位变换，否则旧 board 的 Completed 会在新一轮中途
        // 把 RenderTransform 清空，新动画当场定在半路。
        EndSwapDrag();
        CancelPromoteAnimation();

        var freeze = CanFreeze;
        if (freeze)
        {
            // 只铺模糊帧，不播清晰→模糊过渡：换主的语义是「这一格换位置」，
            // 冻结层只覆盖动画时段，底层继续按同一租约呈现。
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

        if (string.Equals(channelId, VM.RdpSurfaceMainChannel, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        PromoteToMain(channelId);
    }

    /// <summary>
    /// 把指定通道切成主画面，并播 FLIP 动画。
    /// <para>优先复用已有同步缓存，换完再撤下过渡帧。
    /// 无缓存时直接播放布局动画。</para>
    /// </summary>
    private async void PromoteToMain(string channelId)
    {
        if (!_pageAlive || _promoteAnimating)
        {
            return;
        }

        if (!await SaveLayoutChangeAsync(() => VM.SaveMainAsync(channelId))) return;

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
        if (!_pageAlive || _savingLayout)
        {
            return;
        }

        var ids = VM.SurfaceGridChannelIds;
        RefreshLogoffButton(ids);

        var pageCount = Math.Max(1, (ids.Count + GridPageSize - 1) / GridPageSize);
        _gridPage = Math.Clamp(_gridPage, 0, pageCount - 1);

        // 单击换主只调整显示顺序，显式交换时才写入槽位配置。
        var displayIds = CurrentPageOrder().Display(ids.Skip(_gridPage * GridPageSize).Take(GridPageSize));

        // M1：布局签名去重 —— 1Hz 定时器每秒都来，但模式和槽位没变就不再重排格子。
        // 显示顺序进签名：换主必须重排，否则签名不变会被短路掉。
        var signature = $"{CurrentLayoutMode}|{_gridPage}|{string.Join(",", displayIds)}";
        if (_swap is { } drag && (drag.Signature != signature || !SwapSlotsAvailable(drag)))
        {
            EndSwapDrag();
        }
        var layoutChanged = !string.Equals(signature, _lastLayoutSignature, StringComparison.Ordinal);
        _lastLayoutSignature = signature;
        if (layoutChanged)
        {
            foreach (var cell in _cells) cell.CloseToolbarMenu();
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
            cell.Detach();
            cell.SetPrimarySurface(false);
            cell.IsPromoteTarget = false;
            cell.Visibility = Visibility.Collapsed;
        }
        // Retire any reassigned slots before a different cell asks for their leases.
        foreach (var (cell, id) in placed) if (cell.ChannelId != id) cell.Detach();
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
            // OSD 的 Tab 序跟着槽位走（格子会换位置，控件下标不再等于槽位号）。
            cell.SetOsdTabIndices(10 + i * 10);
            // 「点我变大画面」只挂在缩略画面上；主格必须关掉，否则透明命中层会盖住原生 HWND。
            cell.IsPromoteTarget = CurrentLayoutMode == WindowConfig.SurfaceLayoutMain
                                   && displayIds.Count >= 2
                                   && !isMainCell;
            var columnRatio = GetRatio("vertical");
            AutomationProperties.SetName(cell,
                $"画面 {i + 1}，{VM.ChannelDisplayName(id)}，{DescribeChannelState(id)}，宽度 {(Grid.GetColumn(cell) == 0 ? columnRatio : 1 - columnRatio) * 100:0}%");

            if (App.MainWindow is { } window) cell.ShowSurface(window, multi: true);
        }

        // 分页条：不止一页时出现
        PagerBar.Visibility = pageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        PageText.Text = $"{_gridPage + 1} / {pageCount}";
        PrevPageButton.IsEnabled = _gridPage > 0;
        NextPageButton.IsEnabled = _gridPage < pageCount - 1;

        UpdateSplitterVisibility();
        ApplyRatios();

        // 一条可显示的通道都没有时的空态
        SurfaceEmptyHint.Visibility = ids.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SurfaceEmptyText.Text = "还没有可显示的通道。请到通道管理新建并启用一条通道。";
        MultiViewHintText.Text = "点击小画面切换主画面。多画面为只读，弹出或全屏后可单独授权控制。";
        // 只在翻页那一拍播入场动画；1Hz 的常规重排不播，否则每秒闪一次。
        if (_animateNextLayout)
        {
            _animateNextLayout = false;
            PlaySurfaceLayoutEntrance();
        }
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
                // 自动、自由和均等网格共用排布：三路时左格跨行，另外两格都在右列。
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

        SwapSlots(from, to);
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

    private double GetRatio(string axis)
    {
        if (VM.ReadRdpSurfaceLayoutRatio(CurrentLayoutMode, axis) is { } ratio)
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
        // 末页可能只有三路，分隔条必须与当前页已放置的格子一致。
        var count = _slotCells.Count;
        var effectiveMode = (CurrentLayoutMode is WindowConfig.SurfaceLayoutLeftRight or WindowConfig.SurfaceLayoutTopBottom) && count != 2
            ? WindowConfig.SurfaceLayoutAuto
            : CurrentLayoutMode;
        var showVertical = !_promoteAnimating && count >= 2 && effectiveMode != WindowConfig.SurfaceLayoutTopBottom;
        // 2 路并排只用一条线；主画面 + 小画面只用竖线控制主区 vs 小栏
        //（右栏内部是固定等分的缩略画面，不给横分隔条）。
        var showHorizontal = !_promoteAnimating
                             && ((count >= 3 && effectiveMode != WindowConfig.SurfaceLayoutMain)
                                 || (count == 2 && effectiveMode == WindowConfig.SurfaceLayoutTopBottom));

        // 三路左格跨行，整个拖动区（包括线和比例提示）只放在右列。
        var rightColumnOnly = count == 3 && effectiveMode != WindowConfig.SurfaceLayoutMain;
        Grid.SetColumn(HorizontalSplitter, rightColumnOnly ? 2 : 0);
        Grid.SetColumnSpan(HorizontalSplitter, rightColumnOnly ? 1 : 3);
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
        if (_swap != null || sender is not SplitterThumb thumb || thumb.Visibility != Visibility.Visible)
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
            if (CanFreeze)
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

    private async void EndSplitterDrag(SplitterThumb? thumb, Pointer pointer, bool commit)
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


        if (_splitterFrozen)
        {
            _splitterFrozen = false;
            UnfreezeHosts();
        }

        if (commit && ratio >= 0)
        {
            await VM.SaveRatioAsync(CurrentLayoutMode, axis, ratio);

            ApplyRatios();
        }
    }



    private async void OnSplitterKeyDown(object sender, KeyRoutedEventArgs e)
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

        e.Handled = true;
        await VM.SaveRatioAsync(CurrentLayoutMode, axis, ClampRatio(axis, step));

        ApplyRatios();
        e.Handled = true;
    }

    private void OnSplitterDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        => ResetSplitterRatio();

    private async void ResetSplitterRatio()
    {
        var axis = _splitterOrientation == SplitterThumbOrientation.Horizontal ? "horizontal" : "vertical";
        await VM.SaveRatioAsync(CurrentLayoutMode, axis, 0.5);

        ApplyRatios();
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
        if (!ConnectAllButton.IsEnabled) return;
        ConnectAllButton.IsEnabled = false;
        var generation = _pageGeneration;
        try
        {
            foreach (var id in VM.SurfaceGridChannelIds)
            {
                if (!_pageAlive || generation != _pageGeneration) break;
                if (!VM.HasSurface(id)) await VM.ConnectChannelSurfaceAsync(id);
            }
        }
        finally { ConnectAllButton.IsEnabled = true; }
    }
    private async void OnCellConnect(object? sender, string channelId) => await VM.ConnectChannelSurfaceAsync(channelId);
    private async void OnCellDisconnect(object? sender, string channelId) => await VM.DisconnectAsync(channelId, XamlRoot);
    private string DescribeChannelState(string channelId) => App.SurfaceCell.StateText(channelId);
    private void OnCellPopOut(object? sender, string channelId) => VM.OpenWindow(channelId, false);
}
