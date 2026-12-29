// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Storage.Streams;
using Windows.UI;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;
using Yomori.Views;
using Yomori.Views.Controls;
using Yomori.Views.Converters;

namespace Yomori;

public sealed partial class MainWindow : Window
{
    internal IntPtr NativeHandle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    /// <summary>
    /// 拖拽改大小/挪位置时 AppWindow.Changed 会连续触发，这里等手停下来再落盘，
    /// 免得一次拖拽往 config.json 写几十遍。
    /// </summary>
    private const int PlacementSaveDebounceMs = 800;

    private readonly DispatcherQueueTimer _placementSaveTimer;


    // ---------------- 关闭按钮 / 状态栏 ----------------

    /// <summary>状态栏图标（首次隐藏时创建；从未收进托盘的用户不会多一个图标）。</summary>
    private TrayIcon? _tray;

    /// <summary>程序自己发起的退出（自动退出 / 托盘菜单退出）。为 true 时关闭拦截一律放行。</summary>
    private bool _exiting;
    private volatile bool _windowSubscriptionsClosed;
    private IDisposable? _windowChannelsSubscription;

    /// <summary>收到 WM_QUERYENDSESSION：系统要关机/注销，必须放行，不能拦。</summary>
    private bool _systemShuttingDown;

    /// <summary>关闭确认弹窗已经开着（连点关闭时不重复弹）。</summary>
    private bool _closeDialogOpen;

    /// <summary>窗口当前是不是"收在状态栏里"（而不是被用户最小化到任务栏）。</summary>
    private bool _hiddenToTray;

    /// <summary>隐藏前是否最大化，恢复时照原样还原。</summary>
    private bool _wasMaximizedBeforeHide;

    /// <summary>"已收进状态栏"的提示只发一次（会话内），避免每次隐藏都弹一条。</summary>
    private bool _trayHintShown;

    /// <summary>"任务跑完自动退出"的延时器（智能模式）。</summary>
    private DispatcherQueueTimer? _autoExitTimer;

    /// <summary>
    /// 正在播放的「子菜单入场动画」。
    ///
    /// <para>🔑 必须挂字段保活。Storyboard 不自持引用：<c>board.Begin()</c> 返回后，
    /// 若没人引用它，它连同动画时钟一起可能被回收，而元素上的动画状态不会跟着清干净 ——
    /// 之后命中测试调用 <c>CUIElement::GetLocalTransform</c> 算这个元素的变换时，
    /// 读到的就是失效对象（2026-10-27 两次崩溃的栈顶就是这个函数）。</para>
    /// </summary>
    private readonly List<Storyboard> _menuEntranceBoards = new();

    /// <summary>
    /// 上一次生成的子菜单内容签名。内容没变就不重建 —— 跑任务时
    /// <c>SessionsChanged</c> 会频繁触发，反复清空重建会让 NavigationView 内部
    /// 不停销毁/重建这些项，既闪，也把动画状态带进已脱离可视树的元素里。
    /// </summary>
    private string _channelMenuSignature = string.Empty;

    /// <summary>子菜单重建是否已排队（合并同一拍内的多次触发）。</summary>
    private bool _menuRebuildQueued;

    /// <summary>窗口是否收在状态栏里（供外部判断，例如单实例激活时决定要不要 Show）。</summary>
    public bool IsHiddenToTray => _hiddenToTray;

    public MainWindow(bool needsInitialization)
    {
        InitializeComponent();

        Title = "Yomori";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        // 背景（云母 / 纯色）与不透明度统一由 ApplyBackdrop 决定 —— 配置在 ViewModel.Initialize 里才读到，
        // 所以启动时会再调一次（App.OnLaunched）。这里只订阅"明暗变了要重算着色层颜色"。
        RootGrid.ActualThemeChanged += (_, _) => ApplyBackdrop();

        // 记忆上次窗口大小：先把上次记下的位置/尺寸恢复到当前显示器工作区内，
        // 之后再监听变化持续记录（恢复过程本身不触发写盘，注册顺序即是这个意思）。
        try { RestoreWindowPlacement(); }
        catch (Exception error) { FailureLog.Write("window.restore-placement", error); }

        _placementSaveTimer = DispatcherQueue.CreateTimer();
        _placementSaveTimer.Interval = TimeSpan.FromMilliseconds(PlacementSaveDebounceMs);
        _placementSaveTimer.IsRepeating = false;
        _placementSaveTimer.Tick += (_, _) => PersistWindowPlacement();

        AppWindow.Changed += OnAppWindowChanged;

        // 窗口重新可见/激活是「把画面叫回来」的可靠信号：AppWindow.Changed 在最小化还原时
        // 不一定带 DidPresenterChange，单靠它会把遮挡闸门永久停在暂停态（2026-11-08 黑屏）。
        Activated += OnWindowActivated;

        // 关闭按钮不再等于退出：先按策略决定"收进状态栏"还是"真退"。
        // 注意这是**同步**事件，处理器里不能 await —— 处理方式是先 Cancel 拦下来，再去问。
        AppWindow.Closing += OnAppWindowClosing;

        try
        {
            var iconPath = System.IO.Path.Combine(Services.AppPaths.AssetsDir, "icon.ico");
            if (System.IO.File.Exists(iconPath))
            {
                AppWindow.SetIcon(iconPath);
            }

            // 标题栏左侧徽标。用 png 而不是 icon.ico：18 DIP 下多尺寸 ico 的选档由
            // Windows 自己决定，容易挑到细节糊掉的那一档；png 交给 XAML 缩放更可控。
            var logoPath = System.IO.Path.Combine(Services.AppPaths.AssetsDir, "logo.png");
            if (System.IO.File.Exists(logoPath))
            {
                TitleBarLogo.Source = new BitmapImage
                {
                    DecodePixelType = DecodePixelType.Physical,
                    DecodePixelWidth = 90, // 18 DIP × 500%，缩放移屏不必重新取文件。
                    UriSource = new Uri(logoPath, UriKind.Absolute),
                };
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("window.load-branding", error, level: FailureLog.Level.Warning);
        }

        VM.ShutdownPromptRequested += OnShutdownPromptRequested;
        VM.RequestNavigation += OnVmNavigationRequested;
        VM.CalendarStartRequested += OnVmCalendarStartRequested;

        // 会话通道（M4 / 计划书 §8.1）：「会话通道」是**父项**，下面挂子菜单 ——
        //   父项本身        = 只负责展开/收起子菜单，点击**不导航**（否则和子项重复）；
        //   子项「多画面」  = 多画面页（全部通道的网格），唯一的菜单入口；
        //   子项「通道名」  = 该通道单独的画面页；
        //   子项「通道管理…」= 通道配置（增删改 / 凭据 / 桥目录 / 分辨率）；部署代理与预检在设置页。
        // 子项按「配置里启用的通道 + 本轮在跑的通道」重建，配置一改就跟着变。
        //
        // ⚠️ 三条信号缺一不可：
        //   SessionsChanged        = 本轮会话集合变了（开始/结束）；
        //   Channels.CollectionChanged = 通道管理页增删通道（ReloadChannels 重建镜像）；
        //   ChannelMenuChanged     = 只改了某条通道的 enabled（任务执行页那个开关），
        //                            集合一点没动 —— 少了它就会出现「通道关掉了，左下角还挂着」。
        VM.SessionsChanged += OnVmChannelMenuChanged;
        VM.ChannelMenuChanged += OnVmChannelMenuChanged;
        VM.PropertyChanged += OnViewModelPropertyChanged;
        _windowChannelsSubscription = VM.WatchWindowChannels(OnVmChannelsCollectionChanged);

        // M5：窗口关闭时释放内嵌连接（ycn_rdp_disconnect 语义 = 会话保留；原生事件循环线程须退出，
        // 否则非后台线程会拖住进程退出）
        Closed += (_, _) =>
        {
            _windowSubscriptionsClosed = true;
            VM.ShutdownPromptRequested -= OnShutdownPromptRequested;
            VM.RequestNavigation -= OnVmNavigationRequested;
            VM.CalendarStartRequested -= OnVmCalendarStartRequested;
            VM.SessionsChanged -= OnVmChannelMenuChanged;
            VM.ChannelMenuChanged -= OnVmChannelMenuChanged;
            VM.PropertyChanged -= OnViewModelPropertyChanged;
            _windowChannelsSubscription?.Dispose();
            _windowChannelsSubscription = null;
            VM.Notifications.Changed -= OnVmNotificationsChanged;
            Interlocked.Increment(ref _wallpaperRequestVersion);
            var correlation = Guid.NewGuid().ToString("N")[..12];
            TryFlushAutoSave();
            StopNotificationBell(correlation);
            GlassEffectSettings.LevelChanged -= OnGlassLevelChanged;
            RunWindowCleanup("window.save-glass-settings", GlassEffectSettings.FlushSave, correlation);

            // 关窗时把最后一次几何同步写掉：防抖定时器很可能还来不及触发
            _placementSaveTimer.Stop();
            RunWindowCleanup("window.save-final-placement", PersistWindowPlacement, correlation);
            VM.FlushWindowPreferences();

            // 托盘图标必须在进程结束前摘掉：NIM_DELETE 没跑的话，
            // 通知区域会留一个点不动的僵尸图标，直到用户把鼠标划过去才消失。
            _autoExitTimer?.Stop();
            _autoExitTimer = null;

            // 状态栏计时器同理：窗口都没了还每秒取一次快照纯属白烧
            _sideStatusTimer?.Stop();
            _sideStatusTimer = null;
            _errorBadgeFlashTimer?.Stop();
            _errorBadgeFlashTimer = null;

            RunWindowCleanup("window.dispose-tray", () => _tray?.Dispose(), correlation);
            _tray = null;

            _captionColorFailures.End(recovered: false);
            _passthroughFailures.End(recovered: false);
            _bellAnimationFailures.End(recovered: false);
            RunWindowCleanup("window.dispose-mcp", () => App.McpServer?.Dispose(), correlation);
            RunWindowCleanup("window.dispose-rel-mouse", RelativeMouseController.Instance.Dispose, correlation);
            RunWindowCleanup("window.close-mstscax-capture", MstscaxCaptureWindow.CloseAll, correlation);
            RunWindowCleanup("window.dispose-working-set-trim", VM.DisposeWorkingSetTrim, correlation);
            RunWindowCleanup("window.dispose-embedded-client", VM.DisposeEmbedClient, correlation);
            RunWindowCleanup("window.dispose-mstscax-surfaces", VM.DisposeAllMstscaxSurfaces, correlation);
            RunWindowCleanup("window.dispose-agent-sessions", VM.DisposeAgentSessions, correlation);
        };

        if (Content is FrameworkElement root)
        {
            root.KeyDown += OnRootKeyDown;
        }

        InitializeDriveHeader();
        NavigateTo("home");

        // 子菜单与顶栏中央通道胶囊先按当前配置铺一遍
        RebuildChannelMenuItems();
        UpdateCurrentChannelButton();

        // 右侧执行状态栏：建行对象、恢复上次的展开/收起、起 1Hz 刷新
        InitializeSideStatus();

        // Collapse 54px 极窄半透明纯图标侧轨 + 监听全局毛玻璃浓度变更
        GlassEffectSettings.LevelChanged += OnGlassLevelChanged;
        InitializeNavPane();
        RootGrid.SizeChanged += OnRootGridSizeChanged;
        HeaderBarHost.Loaded += (_, _) => UpdateHeaderSpace();
        HeaderCenterCapsule.SizeChanged += (_, _) => RefreshTitleBarPassthroughRegions();
        HeaderBarHost.SizeChanged += (_, _) => UpdateHeaderSpace();
        HeaderRightCluster.SizeChanged += (_, _) => UpdateHeaderSpace();
        HeaderBrand.SizeChanged += (_, _) => UpdateHeaderSpace();
        HeaderSubpageRunGroup.SizeChanged += (_, _) => UpdateHeaderSpace();

        // 启动时异步解码唯一一张跨窗壁纸（限宽 1366px，无多图缓存）
        _ = UpdateWindowWallpaperAsync(DispatcherQueue, VM.WindowWallpaperPath, persistSelection: false);

        _errorBadgeFlashTimer = DispatcherQueue.CreateTimer();
        _errorBadgeFlashTimer.Interval = TimeSpan.FromMilliseconds(700);
        _errorBadgeFlashTimer.IsRepeating = false;
        _errorBadgeFlashTimer.Tick += (_, _) =>
        {
            SideCollapsedErrorBadge.Visibility = Visibility.Collapsed;
            _errorBadgeFlashTimer?.Stop();
        };

        // 通知铃铛：未读时每 2 秒轻摇一次（读完全部立刻停）
        InitializeNotificationBell();

        // 启动时按设置检查一次更新（后台跑，6 秒后开始；结论进铃铛）
        VM.BeginStartupUpdateCheck();
        ScheduleScriptAdaptationChecks();

        // M5/M6 自检通道：自动导航到「通道管理」页（页面 Loaded 里自动连接、画面挂在本页）
        if (Program.EmbedVmArgs is not null)
        {
            DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => NavigateTo(ChannelMgmtTag));
        }
    }

    // ---------------- Collapse 跨窗单壁纸低内存引擎 + 透明顶栏交互区 ----------------

    private const long MaxWallpaperBytes = 32L * 1024 * 1024;

    /// <summary>
    /// 单张全窗壁纸物理像素限宽（1366px 对应 ~4.1MB BGRA 位图，比旧版 3×2048px 静态缓存省约 24MB 常驻内存）。
    /// </summary>
    private const int WallpaperDecodeWidth = 1366;

    private readonly FailureLog.RepeatedFailure _captionColorFailures = new("window.caption-colors");
    private readonly FailureLog.RepeatedFailure _passthroughFailures = new("window.title-bar-passthrough");
    private readonly FailureLog.RepeatedFailure _bellAnimationFailures = new("window.notification-animation");
    private static string? _lastRandomWallpaper;
    private long _wallpaperRequestVersion;
    private bool _hasWindowWallpaper;

    public bool HasWindowWallpaper => _hasWindowWallpaper;

    public object? CurrentPage => ContentFrame?.Content;

    private bool _didInitialRemoteScopeSelect;

    public event EventHandler? WallpaperStateChanged;

    private static string WallpaperFolder => Path.Combine(AppPaths.AssetsDir, "home_banners");

    private async Task<bool> UpdateWindowWallpaperAsync(DispatcherQueue queue, string selection, bool persistSelection,
        string? correlation = null)
    {
        var generation = Interlocked.Increment(ref _wallpaperRequestVersion);
        correlation ??= Guid.NewGuid().ToString("N")[..12];
        var stage = "window.wallpaper-select";
        var failure = "无法选择壁纸。";
        try
        {
            var avoid = _lastRandomWallpaper;
            var pinned = selection.Length > 0;
            var usePinned = pinned && (persistSelection || CanReadPinnedWallpaper(selection, correlation));
            string? path = usePinned ? selection : null;
            if (!usePinned)
            {
                var catalog = await Task.Run(() => HomeBannerPicker.ReadCatalog(WallpaperFolder, correlation)).ConfigureAwait(false);
                if (generation != Interlocked.Read(ref _wallpaperRequestVersion)) return false;
                path = HomeBannerPicker.PickRandomImage(catalog.Images, avoid);
                if (path is null)
                {
                    failure = catalog.State switch
                    {
                        HomeBannerPicker.CatalogState.Missing => "找不到壁纸图库目录。",
                        HomeBannerPicker.CatalogState.Failed => "无法读取壁纸图库，请检查目录和权限。",
                        _ => "壁纸图库里没有支持的图片。",
                    };
                    if (persistSelection || pinned)
                        FailureLog.Write("window.wallpaper-no-candidate", correlation: correlation, code: (int)catalog.State,
                            level: FailureLog.Level.Warning);
                    if (persistSelection) await ReportWallpaperCommandFailureAsync(queue, generation, failure, correlation).ConfigureAwait(false);
                    return false;
                }
            }

            if (string.IsNullOrWhiteSpace(path)) return false;
            stage = "window.wallpaper-open";
            failure = "无法读取所选壁纸，请检查文件和权限。";
            byte[]? bytes = null;
            await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, options: FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var length = stream.Length;
                if (length > 0 && length <= MaxWallpaperBytes)
                {
                    stage = "window.wallpaper-read";
                    bytes = new byte[(int)length];
                    await stream.ReadExactlyAsync(bytes).ConfigureAwait(false);
                }
            }
            if (bytes is null)
            {
                FailureLog.Write("window.wallpaper-size-rejected", correlation: correlation, level: FailureLog.Level.Warning);
                if (persistSelection)
                    await ReportWallpaperCommandFailureAsync(queue, generation, "壁纸文件为空或超过 32 MB。", correlation).ConfigureAwait(false);
                return false;
            }

            if (generation != Interlocked.Read(ref _wallpaperRequestVersion)) return false;
            stage = "window.wallpaper-decode";
            failure = "无法解码所选壁纸，请检查图片格式或换一张再试。";
            var bitmap = await DecodeWallpaperAsync(queue, bytes, generation, correlation).ConfigureAwait(false);
            if (bitmap is null) return false;

            stage = "window.wallpaper-apply";
            failure = "壁纸解码完成，但未能在主窗口显示。";
            var applied = await DispatchWallpaperAsync(queue, correlation, () =>
            {
                if (generation != Interlocked.Read(ref _wallpaperRequestVersion)) return false;
                if (persistSelection && !VM.SaveHomeBanner(selection, correlation)) return false;
                ApplyWindowWallpaper(bitmap, correlation);
                if (!usePinned) _lastRandomWallpaper = path;
                return true;
            }).ConfigureAwait(false);

            if (!applied && persistSelection)
                await ReportWallpaperCommandFailureAsync(queue, generation,
                    "无法保存壁纸设置，请检查配置文件的权限或占用。", correlation).ConfigureAwait(false);
            return applied;
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error, correlation);
            if (persistSelection) await ReportWallpaperCommandFailureAsync(queue, generation, failure, correlation).ConfigureAwait(false);
            return false;
        }
    }

    private static bool CanReadPinnedWallpaper(string path, string correlation)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.Directory) == 0) return true;
            FailureLog.Write("window.wallpaper-pinned-is-directory", correlation: correlation, level: FailureLog.Level.Warning);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            FailureLog.Write("window.wallpaper-pinned-unavailable", error, correlation, level: FailureLog.Level.Warning);
        }
        return false;
    }

    private async Task<BitmapImage?> DecodeWallpaperAsync(DispatcherQueue queue, byte[] bytes, long generation, string correlation)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(bytes);
            if (await writer.StoreAsync() != bytes.Length || !await writer.FlushAsync())
                throw new IOException("壁纸解码的内存流未完整写入。");
            writer.DetachStream();
        }
        stream.Seek(0);

        var decode = await DispatchWallpaperAsync<(BitmapImage? Image, Windows.Foundation.IAsyncAction? Action)>(queue, correlation, () =>
        {
            if (generation != Interlocked.Read(ref _wallpaperRequestVersion)) return default;
            var image = new BitmapImage { DecodePixelType = DecodePixelType.Physical, DecodePixelWidth = WallpaperDecodeWidth };
            return (Image: image, Action: image.SetSourceAsync(stream));
        }).ConfigureAwait(false);
        if (decode.Action is null) return null;
        await decode.Action;
        return decode.Image;
    }

    private static Task<T> DispatchWallpaperAsync<T>(DispatcherQueue queue, string correlation, Func<T> action)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (queue.HasThreadAccess) Run();
        else if (!queue.TryEnqueue(Run))
        {
            FailureLog.Write("window.wallpaper-dispatch-rejected", correlation: correlation, level: FailureLog.Level.Warning);
            completion.TrySetException(new InvalidOperationException("壁纸操作未能投递到 UI 线程。"));
        }
        return completion.Task;

        void Run()
        {
            try { completion.TrySetResult(action()); }
            catch (Exception error) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.forwarded.main-window-xaml.run.fdc07809", handledRoute: true);
                completion.TrySetException(error);
            }
        }
    }

    private async Task ReportWallpaperCommandFailureAsync(DispatcherQueue queue, long generation, string message, string correlation)
    {
        try
        {
            await DispatchWallpaperAsync<Task>(queue, correlation, () =>
            {
                if (generation != Interlocked.Read(ref _wallpaperRequestVersion)) return Task.CompletedTask;
                var detail = $"{message} 诊断编号 {correlation}。";
                VM.AppendLog(detail);
                return DialogHelper.ShowMessageAsync("壁纸操作失败", detail);
            }).Unwrap().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            FailureLog.Write("window.wallpaper-failure-feedback", error, correlation);
        }
    }

    private void ApplyWindowWallpaper(BitmapImage bitmap, string correlation)
    {
        WindowWallpaperImage.Source = bitmap;
        WindowWallpaperImage.Visibility = Visibility.Visible;
        _hasWindowWallpaper = true;
        try { SyncWallpaperVeilAndRunBar(); }
        catch (Exception error) { FailureLog.Write("window.wallpaper-sync-veil", error, correlation); }
        try { ApplyBackdrop(); }
        catch (Exception error) { FailureLog.Write("window.wallpaper-sync-backdrop", error, correlation); }
        if (WallpaperStateChanged is not { } observers) return;
        foreach (EventHandler observer in observers.GetInvocationList())
        {
            try { observer(this, EventArgs.Empty); }
            catch (Exception error) { FailureLog.Write("window.wallpaper-state-observer", error, correlation); }
        }
    }

    private void SyncWallpaperVeilAndRunBar()
    {
        var isHome = string.IsNullOrEmpty(_currentTag) || string.Equals(_currentTag, "home", StringComparison.Ordinal);
        WindowWallpaperStageVignette.Visibility = _hasWindowWallpaper && isHome
            ? Visibility.Visible
            : Visibility.Collapsed;
        WindowWallpaperSubpageVeil.Visibility = _hasWindowWallpaper && !isHome
            ? Visibility.Visible
            : Visibility.Collapsed;

        SyncHeaderRunVisibility();
        UpdateTitleBarCaptionColors(RootGrid.ActualTheme == ElementTheme.Dark);
    }

    private void SyncHeaderRunVisibility()
    {
        if (_headerDrive && (_external != null || _driveTarget is { Controlled: false }) && OtherWork) SetDriveHeader(false);
        HeaderSubpageRunGroup.Visibility = _headerDrive ? Visibility.Collapsed : Visibility.Visible;
        HeaderDriveGroup.Visibility = _headerDrive ? Visibility.Visible : Visibility.Collapsed;
        if (HeaderStartLabel.Text != HeaderStartCaption) HeaderStartLabel.Text = HeaderStartCaption;
        StartButton.Visibility = VM.IsRunning || VM.CanStop || _stopPending ? Visibility.Collapsed : Visibility.Visible;
        StartButton.IsEnabled = !_headerDrive && !VM.CodexSessions.HeaderOwns && VM.CanStart && !LegacyStartBlocked;
        if (ContentFrame?.Content is Views.TasksPage page) page.RefreshLegacyStartControls();
    }

    private void UpdateTitleBarCaptionColors(bool dark)
    {
        try
        {
            if (!AppWindowTitleBar.IsCustomizationSupported())
            {
                return;
            }

            var tb = AppWindow.TitleBar;
            var isHome = string.IsNullOrEmpty(_currentTag) || string.Equals(_currentTag, "home", StringComparison.Ordinal);
            var lightForeground = dark || (isHome && _hasWindowWallpaper);
            var fg = lightForeground
                ? Color.FromArgb(0xF0, 0xF8, 0xFA, 0xFC)
                : Color.FromArgb(0xE8, 0x0F, 0x17, 0x2A);

            tb.ButtonBackgroundColor = Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Colors.Transparent;
            tb.ButtonForegroundColor = fg;
            tb.ButtonInactiveForegroundColor = Color.FromArgb(0x88, fg.R, fg.G, fg.B);
            tb.ButtonHoverForegroundColor = lightForeground ? Colors.White : Color.FromArgb(0xFF, 0x0F, 0x17, 0x2A);
            tb.ButtonHoverBackgroundColor = lightForeground
                ? Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0x18, 0x0F, 0x17, 0x2A);
            _captionColorFailures.End(recovered: true);
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.main-window-xaml.update-title-bar-ca.3268806a", handledRoute: true);
            _captionColorFailures.Report(error);
        }
    }

    private void RefreshTitleBarPassthroughRegions()
    {
        try
        {
            if (Content?.XamlRoot is null || AppWindow is null)
            {
                return;
            }

            var scale = Content.XamlRoot.RasterizationScale;
            if (scale <= 0)
            {
                scale = 1.0;
            }

            var rects = new List<RectInt32>(2);
            TryAddPassthroughRect(HeaderCenterCapsule, scale, rects);
            TryAddPassthroughRect(HeaderRightCluster, scale, rects);

            var nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            nonClient.SetRegionRects(NonClientRegionKind.Passthrough, rects.ToArray());
            _passthroughFailures.End(recovered: true);
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.main-window-xaml.refresh-title-bar-p.bdc33a3f", handledRoute: true);
            _passthroughFailures.Report(error);
        }
    }

    private void TryAddPassthroughRect(FrameworkElement element, double scale, List<RectInt32> target)
    {
        if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return;
        }

        var transform = element.TransformToVisual(RootGrid);
        var bounds = transform.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        target.Add(new RectInt32(
            (int)Math.Floor(bounds.X * scale),
            (int)Math.Floor(bounds.Y * scale),
            (int)Math.Ceiling(bounds.Width * scale),
            (int)Math.Ceiling(bounds.Height * scale)));
    }

    public Task<bool> ShuffleWallpaperAsync() =>
        UpdateWindowWallpaperAsync(DispatcherQueue, string.Empty, persistSelection: true);

    public async Task<bool> PickPinnedWallpaperAsync()
    {
        var queue = DispatcherQueue;
        var generation = Interlocked.Read(ref _wallpaperRequestVersion);
        var correlation = Guid.NewGuid().ToString("N")[..12];
        try
        {
            var path = await DialogHelper.PickOpenFileAsync(
                ("图片", ".png"),
                ("图片", ".jpg"),
                ("图片", ".jpeg"),
                ("图片", ".bmp"),
                ("图片", ".gif"),
                ("图片", ".webp"));
            if (string.IsNullOrWhiteSpace(path)) return false;
            return await UpdateWindowWallpaperAsync(queue, path.Trim(), persistSelection: true, correlation: correlation).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            FailureLog.Write("window.wallpaper-pick-file", error, correlation);
            await ReportWallpaperCommandFailureAsync(queue, generation, "未能打开壁纸文件选择器。", correlation).ConfigureAwait(false);
            return false;
        }
    }

    public Task<bool> RestoreRandomWallpaperAsync() => ShuffleWallpaperAsync();

    public void OpenWallpaperFolder() => VM.OpenDirectory(WallpaperFolder);

    private void OnWindowWallpaperMenuOpening(object sender, object e)
    {
        var pinned = VM.WindowWallpaperPath.Length > 0;
        WindowShuffleMenuItem.IsEnabled = !pinned;
        WindowRestoreRandomMenuItem.IsEnabled = pinned;
    }

    private async void OnWindowShuffleWallpaperClicked(object sender, RoutedEventArgs e) =>
        await ShuffleWallpaperAsync();

    private void OnHeaderSettingsClicked(object sender, RoutedEventArgs e) =>
        NavigateTo("settings");

    private async void OnWindowPinWallpaperClicked(object sender, RoutedEventArgs e) =>
        await PickPinnedWallpaperAsync();

    private void OnWindowOpenWallpaperFolderClicked(object sender, RoutedEventArgs e) =>
        OpenWallpaperFolder();

    private async void OnWindowRestoreRandomWallpaperClicked(object sender, RoutedEventArgs e) =>
        await RestoreRandomWallpaperAsync();

    // ---------------- 窗口背景（云母 / 纯色） ----------------

    /// <summary>
    /// 上一次真正落到窗口上的背景（<c>模式|是否启用</c>）。用它挡住"拖不透明度也重建
    /// SystemBackdrop"——那会让 DWM 每帧拆装一次背景，窗口一直闪。
    /// </summary>
    private string _appliedBackdropKey = string.Empty;

    /// <summary>着色层画刷（复用，只改 Color，不换实例）。</summary>
    private SolidColorBrush? _tintBrush;

    /// <summary>纯色模式的底板画刷（复用，只改 Color，不换实例）。</summary>
    private SolidColorBrush? _solidBrush;

    /// <summary>保持侧轨透明的共享画刷，避免每次 ApplyBackdrop 反复分配。</summary>
    private static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);

    /// <summary>
    /// 当前系统是否支持云母。<c>MicaController</c> 要 Windows 11 22H2 起才有；
    /// Win10 与某些无合成环境返回 false。
    /// </summary>
    public static bool IsMicaSupported => MicaController.IsSupported();

    /// <summary>当前系统是否支持亚克力（真模糊）。同样要 Windows 11 22H2 起。</summary>
    public static bool IsAcrylicSupported => DesktopAcrylicController.IsSupported();

    internal void ApplyThemePreference(string theme)
    {
        if (Content is not FrameworkElement root) return;
        root.RequestedTheme = theme switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
    }

    public void ApplyBackdrop()
    {
        var config = App.Shell?.CaptureAppearance();
        if (config is null)
        {
            return;
        }

        var kind = WindowBackdrops.Normalize(config.Backdrop);
        var opacity = WindowBackdrops.NormalizeOpacity(config.BackdropOpacity);
        var acrylic = WindowBackdrops.IsAcrylic(kind);
        var wantsBackdrop = WindowBackdrops.UsesBackdrop(kind);
        var supported = acrylic ? IsAcrylicSupported : IsMicaSupported;

        // 全窗无界壁纸已加载时跳过底层 DWM Mica/Acrylic 合成表面分配，节省显存与工作集内存
        var useBackdrop = !_hasWindowWallpaper && wantsBackdrop && supported;

        var desiredTheme = (config.Theme ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        if (RootGrid.RequestedTheme != desiredTheme)
        {
            RootGrid.RequestedTheme = desiredTheme;
        }

        var dark = RootGrid.ActualTheme == ElementTheme.Dark;
        SyncSemanticThemePalette(dark, GlassEffectSettings.Level);
        UpdateTitleBarCaptionColors(dark);
        var (r, g, b) = WindowBackdrops.TintColor(dark);

        var key = useBackdrop ? kind + "|on" : kind + "|off";
        if (!string.Equals(_appliedBackdropKey, key, StringComparison.Ordinal))
        {
            _appliedBackdropKey = key;

            if (useBackdrop)
            {
                SystemBackdrop = acrylic
                    ? new DesktopAcrylicBackdrop()
                    : new MicaBackdrop
                    {
                        Kind = WindowBackdrops.IsAlt(kind) ? MicaKind.BaseAlt : MicaKind.Base,
                    };

                RootGrid.Background = null;
                BackdropTint.Visibility = Visibility.Visible;
            }
            else
            {
                SystemBackdrop = null;
                BackdropTint.Background = null;
                BackdropTint.Visibility = Visibility.Collapsed;

                if (!_hasWindowWallpaper && wantsBackdrop && !supported)
                {
                    App.Shell?.AppendLog(acrylic
                        ? "[界面] 当前系统不支持亚克力（需要 Windows 11 22H2 及以上），已退回纯色背景。"
                        : "[界面] 当前系统不支持云母（需要 Windows 11 22H2 及以上），已退回纯色背景。");
                }
            }
        }

        // NavView 始终保持全透明，让底层全窗壁纸无接缝贯通侧轨与画布
        NavView.Background = TransparentBrush;

        var alpha = WindowBackdrops.ToAlphaByte(opacity);

        if (useBackdrop)
        {
            _tintBrush ??= new SolidColorBrush();
            _tintBrush.Color = Color.FromArgb(alpha, r, g, b);
            BackdropTint.Background = _tintBrush;
        }
        else
        {
            _solidBrush ??= new SolidColorBrush();
            _solidBrush.Color = Color.FromArgb(byte.MaxValue, r, g, b);
            RootGrid.Background = _solidBrush;
        }
    }

    internal IWindowShell VM => App.Shell;

    // ---------------- 窗口位置 / 尺寸记忆 ----------------

    /// <summary>
    /// 按 config.json 里记录的几何恢复窗口；首次运行（没记录过）则用默认尺寸并在主屏居中。
    /// </summary>
    private void RestoreWindowPlacement()
    {
        var saved = VM.CaptureWindowPlacement();

        // 记过位置就按那个坐标找显示器（多屏场景），否则用主屏
        DisplayArea? area = null;
        if (saved.X is not null && saved.Y is not null)
        {
            area = DisplayArea.GetFromPoint(
                new PointInt32(saved.X.Value, saved.Y.Value),
                DisplayAreaFallback.Nearest);
        }

        var work = GetScreenWorkArea(area);
        if ((work.Width <= 0 || work.Height <= 0) && saved.X is not null && saved.Y is not null)
        {
            work = GetNearestScreenWorkArea(saved.X.Value, saved.Y.Value);
        }

        if (work.Width <= 0 || work.Height <= 0)
        {
            work = GetScreenWorkArea(DisplayArea.Primary);
        }

        if (work.Width > 0 && work.Height > 0)
        {
            var placement = WindowPlacement.Resolve(
                saved.X, saved.Y, saved.Width, saved.Height, work);
            AppWindow.MoveAndResize(new RectInt32(placement.X, placement.Y, placement.Width, placement.Height));
        }
        else
        {
            FailureLog.Write("window.restore-no-work-area", level: FailureLog.Level.Warning);
        }

        if (AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            return;
        }

        // 兜住"手一抖把窗口拖到 400x300"这种再也调不回来的情况；
        // 小屏上最小值不能超过工作区，否则窗口会被强制撑出屏幕。
        if (work.Width > 0)
        {
            presenter.PreferredMinimumWidth = Math.Min(WindowPlacement.MinWidth, work.Width);
        }

        if (work.Height > 0)
        {
            presenter.PreferredMinimumHeight = Math.Min(WindowPlacement.MinHeight, work.Height);
        }

        if (saved.Maximized)
        {
            presenter.Maximize();
        }
    }

    private static WindowPlacement.Bounds GetScreenWorkArea(DisplayArea? area)
    {
        if (area is null)
        {
            return default;
        }

        var work = area.WorkArea;
        var outer = area.OuterBounds;
        // WorkArea 的原点相对显示器，窗口位置使用虚拟桌面的屏幕坐标。
        return new WindowPlacement.Bounds(outer.X + work.X, outer.Y + work.Y, work.Width, work.Height);
    }

    private static WindowPlacement.Bounds GetNearestScreenWorkArea(int x, int y)
    {
        var monitor = MonitorFromPoint(new POINT { X = x, Y = y }, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            return default;
        }

        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(monitor, ref info))
        {
            return default;
        }

        var work = info.Work;
        return new WindowPlacement.Bounds(
            work.Left,
            work.Top,
            work.Right - work.Left,
            work.Bottom - work.Top);
    }

    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int Size;
        public RECT Monitor;
        public RECT Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT point, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFO info);

    /// <summary>
    /// 按窗口当前实际状态同步内嵌画面的遮挡闸门。幂等，所有窗口状态入口都调它。
    ///
    /// <para>判据必须同时含 <c>_hiddenToTray</c>：<c>AppWindow.Hide()</c> 不改变
    /// <c>OverlappedPresenter.State</c>，只看 State 会把「已收进状态栏」误判成可见。</para>
    ///
    /// <para>不依赖 <c>AppWindowChangedEventArgs</c> 的任何标志位：最小化还原时
    /// <c>DidPresenterChange</c> 可能不触发，事件回调里读 State 也可能有竞态，
    /// 那种情况下闸门会永久停在「暂停」，表现为画面定格、切页后全黑（2026-11-08）。</para>
    /// </summary>
    private void SyncOcclusionGate()
    {
        var minimized = (AppWindow.Presenter as OverlappedPresenter)?.State
                        == OverlappedPresenterState.Minimized;
        if (_hiddenToTray || minimized)
        {
            RdpView.SuspendAllForHiddenWindow();
        }
        else
        {
            RdpView.ResumeAllForHiddenWindow();
        }
    }

    /// <summary>窗口获得焦点即可视为可见，兜底解除遮挡闸门。失焦分支不做任何 Suspend。</summary>
    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        // 焦点变化不等于窗口隐藏，也不等于会话锁定 —— Deactivated 绝不能拿来置暂停。
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            ReleaseWindowedKeysInCurrentPage();
            if (LocalSharing) return;
            if (VM.CodexSessions.HeaderOwns) CancelHeaderDrive("主控已失焦，已撤销本轮授权。", SkyStopReason.Focus);
            else if (VM.CodexSessions.Testing) _ = VM.CodexSessions.StopAsync(SkyStopReason.Focus);
        }
        else
        {
            SyncOcclusionGate();
        }
    }

    private void ReleaseWindowedKeysInCurrentPage()
    {
        if (ContentFrame?.Content is not DependencyObject root) return;
        if (root is RdpView view) view.ReleaseWindowedKeys();

        var visited = new HashSet<DependencyObject> { root };
        var pending = new Queue<DependencyObject>(new[] { root });
        while (pending.Count > 0 && visited.Count < 4096)
        {
            var node = pending.Dequeue();
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var index = 0; index < count; index++)
            {
                var child = VisualTreeHelper.GetChild(node, index);
                if (!visited.Add(child)) continue;
                if (child is RdpView childView) childView.ReleaseWindowedKeys();
                pending.Enqueue(child);
            }
        }
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        // 闸门同步放在最前：任何 AppWindow 变化都按当前实际状态重判一次，
        // 不受下面「只关心几何变化」的 early-return 影响。
        SyncOcclusionGate();

        if (!args.DidSizeChange && !args.DidPositionChange && !args.DidPresenterChange)
        {
            return;
        }

        // 全屏期间连去抖计时器都不启动：退出全屏后它会在下一拍把全屏尺寸写盘
        if (SuppressPlacementPersist)
        {
            return;
        }

        // 重复调用即刷新倒计时：手停下 PlacementSaveDebounceMs 后才真正写盘
        _placementSaveTimer.Stop();
        _placementSaveTimer.Start();
    }

    /// <summary>
    /// 临时全屏（mstscax 画面全屏）期间禁止落盘窗口几何。
    ///
    /// <para>为什么必须拦：全屏时 <c>AppWindow.Presenter</c> 是 <c>FullScreenPresenter</c>，
    /// 下面那句 <c>as OverlappedPresenter</c> 拿到 null，switch 一路走到 default ——
    /// 于是**全屏尺寸会被当成正常窗口尺寸写进 config.json**，下次启动窗口就比屏幕还大。
    /// 只加这个标志不够，<see cref="OnAppWindowChanged"/> 那边也要一起跳过，否则去抖计时器
    /// 仍会在退出全屏后补一拍。</para>
    /// </summary>
    public bool SuppressPlacementPersist { get; set; }

    /// <summary>
    /// 切回 Overlapped presenter 后重建最小尺寸约束。
    ///
    /// <para><c>SetPresenter</c> 会换掉 presenter 实例，之前设的 <c>PreferredMinimum*</c>
    /// 跟着丢了 —— 不重建的话，全屏回来后窗口能被拖成一条缝。</para>
    /// </summary>
    public void RestoreOverlappedMinimums()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            return;
        }

        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var work = area?.WorkArea ?? default;
        if (work.Width > 0)
        {
            presenter.PreferredMinimumWidth = Math.Min(WindowPlacement.MinWidth, work.Width);
        }

        if (work.Height > 0)
        {
            presenter.PreferredMinimumHeight = Math.Min(WindowPlacement.MinHeight, work.Height);
        }
    }

    /// <summary>
    /// 把当前窗口几何交给 ViewModel 落盘。
    /// 最小化状态的坐标是假的（约 -32000），跳过；最大化/全屏时只记"是不是最大化"，
    /// 保留上一次的还原尺寸。
    /// </summary>
    private void PersistWindowPlacement()
    {
        // 全屏（mstscax 画面）期间不落盘：presenter 不是 Overlapped 时下面的 switch
        // 会把全屏尺寸当正常尺寸写进去。
        if (SuppressPlacementPersist)
        {
            return;
        }

        try
        {
            var presenter = AppWindow.Presenter as OverlappedPresenter;

            switch (presenter?.State)
            {
                case OverlappedPresenterState.Minimized:
                    return;
                case OverlappedPresenterState.Maximized:
                    VM.SaveWindowPlacement(null, maximized: true);
                    return;
                default:
                    var position = AppWindow.Position;
                    var size = AppWindow.Size;
                    VM.SaveWindowPlacement(
                        new WindowPlacement.Placement(position.X, position.Y, size.Width, size.Height),
                        maximized: false);
                    return;
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("window.capture-placement", error);
        }
    }

    // ---------------- 关闭按钮 / 状态栏 ----------------

    /// <summary>
    /// 关闭拦截。**先 Cancel，再去问** —— <see cref="AppWindow.Closing"/> 是同步事件，
    /// 处理器里不能 await，所以顺序只能是"先拦下来，再异步决定"。
    ///
    /// <para>放行的只有两种情况：程序自己发起的退出（<see cref="_exiting"/>）、
    /// 以及系统要关机/注销（<see cref="_systemShuttingDown"/>，由托盘窗口的
    /// <c>WM_QUERYENDSESSION</c> 置位）。后者绝不能拦 —— 拦了 Windows 会判定
    /// "此应用阻止关机"，用户看到的是关机卡住。</para>
    /// </summary>
    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_exiting || _systemShuttingDown)
        {
            StopNotificationBell(Guid.NewGuid().ToString("N")[..12]);
            if (ContentFrame.Content is RdpMultiViewPage multiView)
                multiView.CloseCellFullScreens();
            // 系统关机/注销不会再走 RequestExit，自动保存的去抖窗口里的改动只能在这里落盘
            TryFlushAutoSave();
            return;
        }

        args.Cancel = true;

        // 先退掉 mstscax 的全屏：主窗口带着 FullScreen presenter 弹确认框，
        // 对话框会显示异常 —— 用户看到的就是「点了关闭没反应」。
        try { RelativeMouseController.Instance.Exit(null); }
        catch (Exception error) { FailureLog.Write("window.close-exit-rel-mouse", error); }
        try { MstscaxFullScreenCoordinator.ExitActive(); }
        catch (Exception error) { FailureLog.Write("window.close-exit-fullscreen", error); }

        // 弹窗已经开着时用户又点了一次关闭（或连点）：直接忽略这次，别再排一个
        if (_closeDialogOpen)
        {
            return;
        }

        if (_scriptSettingsTransitionActive)
        {
            return;
        }

        _closeDialogOpen = true;
        _ = HandleCloseRequestAsync();
    }

    /// <summary>
    /// 按 <c>window.close_action</c> 决定这次关闭怎么处理。
    ///
    /// <para>三种策略直接执行；<c>ask</c> 才弹窗。弹窗里的勾选决定"要不要记住"以及"记成什么"，
    /// 具体规则全在 <see cref="CloseDecision"/>（纯函数，冒烟里覆盖）。</para>
    /// </summary>
    private async Task HandleCloseRequestAsync()
    {
        try
        {
            if (!await TryLeaveScriptSettingsBeforeCloseAsync())
            {
                return;
            }

            var action = VM.WindowCloseAction;
            var outcome = CloseDecision.Decide(action, VM.IsRunning);

            if (outcome is CloseOutcome.Exit or CloseOutcome.HideToTray)
            {
                ApplyCloseOutcome(outcome);
                return;
            }

            var dialog = new CloseConfirmDialog(() => VM.IsRunning, VM.DescribeRunningForClose());
            var result = await DialogHelper.ShowAsync(dialog);

            // 取消（右上角叉 / Esc / 点空白）：什么都不做，窗口留着
            if (result == ContentDialogResult.None)
            {
                return;
            }

            var clicked = result == ContentDialogResult.Secondary ? CloseOutcome.Exit : CloseOutcome.HideToTray;

            // 勾了智能模式时按钮上写的是"当前状态下会发生的事"，这里按**点下去那一刻**的状态
            // 再算一次，避免弹窗开着时任务刚好结束导致动作和文案不一致。
            var actual = dialog.SmartMode
                ? CloseDecision.Decide(WindowConfig.CloseActionAuto, VM.IsRunning)
                : clicked;

            var persist = CloseDecision.PersistFor(clicked, dialog.RememberChoice, dialog.SmartMode);
            if (persist is not null)
            {
                VM.SaveCloseAction(persist);
            }

            ApplyCloseOutcome(actual);
        }
        catch (Exception ex)
        {
            // 关闭路径出错最糟的表现就是「点了没反应」—— 用户只能强杀，然后可能带出一堆副作用。
            // 这里的兜底是收进状态栏，让程序至少有一个明确的去处。
            FailureLog.Write("window.close", ex);
            try { VM.AppendLog($"[关闭] 处理失败：{ex.GetType().Name}: {ex.Message}"); }
            catch (Exception error) { FailureLog.Write("window.close-business-log", error); }
            try { HideToTray(); }
            catch (Exception error) { FailureLog.Write("window.close-hide-tray", error); }
        }
        finally
        {
            _closeDialogOpen = false;
        }
    }

    private void ApplyCloseOutcome(CloseOutcome outcome)
    {
        switch (outcome)
        {
            case CloseOutcome.Exit:
                RequestExit();
                break;
            case CloseOutcome.HideToTray:
                HideToTray();
                break;
        }
    }

    /// <summary>
    /// 创建状态栏图标（幂等）。失败返回 false，调用方必须回退到"最小化到任务栏"，
    /// **绝不能静默隐藏窗口** —— 那样用户会以为程序被关掉了，其实进程还在跑任务，再也找不回来。
    /// </summary>
    private bool _skyHotkeyReady;
    private bool EnsureTray()
    {
        if (_tray is { IsInstalled: true })
        {
            return true;
        }

        _tray?.Dispose();
        var iconPath = Path.Combine(AppPaths.AssetsDir, "icon.ico");
        var tray = new TrayIcon(iconPath);

        tray.StopSkydiveRequested += (_, _) =>
        {
            if (LocalSharing && ReferenceEquals(_tray, tray)) CancelHeaderDrive("已紧急停止 Skydive。", SkyStopReason.Emergency);
        };
        tray.ShowRequested += (_, _) => RestoreFromTray();
        tray.ExitRequested += (_, _) => RequestExit();
        tray.CloseBehaviorRequested += (_, _) =>
        {
            RestoreFromTray();
            NavigateTo("settings");
        };
        tray.StartStopRequested += (_, _) => OnTrayStartStop();
        tray.RegistrationLost += (_, _) =>
        {
            if (!_hiddenToTray) return;
            RestoreFromTray();
        };

        // 系统关机/注销：这个标记必须由托盘窗口的 WM_QUERYENDSESSION 置位，
        // 因为 WinUI 的窗口没有可挂钩的 WndProc。
        tray.SystemSessionEnding += (_, _) => _systemShuttingDown = true;

        _tray = tray;

        if (tray.TryInstall())
        {
            UpdateTrayState();
            return true;
        }

        var reason = tray.LastError;
        tray.Dispose();
        _tray = null;

        VM.AppendLog($"⚠ 无法创建状态栏图标，本次改为最小化到任务栏：{reason}。诊断编号 {tray.DiagnosticId}。");
        return false;
    }

    /// <summary>同步托盘图标的提示与菜单文案（运行状态变化时调用）。</summary>
    private void UpdateTrayState()
    {
        if (_tray is not { IsInstalled: true })
        {
            return;
        }

        var running = VM.IsRunning;
        _tray.SetStartStopLabel(running);
        var active = LocalSharing;
        _skyHotkeyReady = _tray.SetSkydive(active);
        _tray.Tip = active ? "Yomori — Skydive · " + (_driveControl?.Paused == true ? "暂停" :
            _driveControl?.Voice.Enabled == true ? "共享中 · 正在发送麦克风" : _driveControl?.Connected == true ? "共享中 · 静音" : "连接中") +
            (_skyHotkeyReady ? " · F8 停止" : " · 后台 F8 不可用，右键停止") : running ? "Yomori — 正在执行任务" : "Yomori — 空闲";
    }

    /// <summary>收进状态栏：窗口隐藏、进程继续跑。</summary>
    public void HideToTray()
    {
        if (_hiddenToTray)
        {
            return;
        }

        if (!EnsureTray())
        {
            // 托盘不可用时的退路：最小化。至少用户还能从任务栏点回来。
            TryMinimizeToTaskbar();
            return;
        }

        // 隐藏前把几何写掉：隐藏后 AppWindow 的几何不一定还能读到可信值
        PersistWindowPlacement();
        _wasMaximizedBeforeHide = (AppWindow.Presenter as OverlappedPresenter)?.State == OverlappedPresenterState.Maximized;

        // 窗口不可见期间不要再按 1Hz 重排画面（多画面页的 LayoutSurfaces）。
        // 隐藏时 surface 尺寸可能为 0，那一拍纯属白跑，还可能摸到失效对象 ——
        // 与本机头号未修问题同族，这里先把它停掉。
        SuspendSurfaceRefresh();

        // 顺序要紧：先置 _hiddenToTray，再 Hide，最后统一同步闸门。
        // AppWindow.Hide() 会触发 AppWindow.Changed → SyncOcclusionGate()；
        // 若置位晚于 Hide，那一拍会把「已隐藏」误判成可见，把刚停的呈现又打开，
        // 隐藏期间继续 Present，工作集裁剪就失效了（2026-11-08）。
        _hiddenToTray = true;
        try { AppWindow.Hide(); }
        catch (Exception error)
        {
            FailureLog.Write("window.hide-to-tray", error, _tray?.DiagnosticId);
            _hiddenToTray = false;
            ResumeSurfaceRefresh();
            TryMinimizeToTaskbar();
            SyncOcclusionGate();
            return;
        }
        SyncOcclusionGate();

        UpdateTrayState();

        if (!_trayHintShown)
        {
            _trayHintShown = true;
            NotificationService.Show("已收进状态栏", "任务仍在继续。双击状态栏里的Yomori图标可以回到主界面。");
        }
    }

    private void TryMinimizeToTaskbar()
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.Minimize();
            else FailureLog.Write("window.minimize-presenter-unavailable", level: FailureLog.Level.Warning);
        }
        catch (Exception error) { FailureLog.Write("window.minimize-to-taskbar", error); }
    }

    /// <summary>
    /// 从状态栏恢复窗口。单实例激活、托盘双击、托盘菜单都会调到这里。
    /// 恢复后必须做三件事：还原最大化、把窗口钳回可见区域（防显示器拔掉后跑到屏幕外）、
    /// 重启画面重排。
    /// </summary>
    public void RestoreFromTray()
    {
        _autoExitTimer?.Stop();
        _autoExitTimer = null;

        if (!_hiddenToTray)
        {
            ActivateWindow();
            return;
        }

        _hiddenToTray = false;

        try { AppWindow.Show(); }
        catch (Exception error)
        {
            _hiddenToTray = true;
            FailureLog.Write("window.show-from-tray", error, _tray?.DiagnosticId);
            return;
        }

        try
        {
            if (_wasMaximizedBeforeHide && AppWindow.Presenter is OverlappedPresenter presenter)
                presenter.Maximize();
        }
        catch (Exception error) { FailureLog.Write("window.restore-maximized", error, _tray?.DiagnosticId); }

        ClampWindowIntoView();
        ResumeSurfaceRefresh();
        ActivateWindow();
        // 收口放在最后：Maximize / Restore / Activate 都可能触发 AppWindow.Changed，
        // 由 SyncOcclusionGate 按最终状态统一判定，避免中途把闸门又置回暂停。
        SyncOcclusionGate();
    }

    private void ActivateWindow()
    {
        try
        {
            // 窗口可能只是被最小化（不是收进托盘）：先还原，否则 Activate 只会闪一下任务栏
            if (AppWindow.Presenter is OverlappedPresenter presenter &&
                presenter.State == OverlappedPresenterState.Minimized)
            {
                presenter.Restore();
            }

            var hwnd = WindowHelper.GetHwnd(this);
            if (hwnd != IntPtr.Zero && !TrayNative.SetForegroundWindow(hwnd))
                FailureLog.Write("window.foreground-denied", correlation: _tray?.DiagnosticId, level: FailureLog.Level.Warning);

            Activate();
        }
        catch (Exception error)
        {
            FailureLog.Write("window.activate", error, _tray?.DiagnosticId);
        }

        // 放在 try/catch 外：即便抢焦点抛异常被吞，闸门也必须按当前状态同步一次。
        SyncOcclusionGate();
    }

    /// <summary>把窗口完整钳制回某个显示器的工作区内。</summary>
    private void ClampWindowIntoView()
    {
        try
        {
            // 最小化窗口的 AppWindow.Position 是任务栏按钮处的伪坐标（约 -32000）。
            // 此时钳制会把还原位置改到屏幕中央，还会覆盖系统自己的还原过程。
            if (AppWindow.Presenter is OverlappedPresenter presenter &&
                (presenter.State == OverlappedPresenterState.Minimized || IsIconic(NativeHandle)))
            {
                return;
            }

            var position = AppWindow.Position;
            var size = AppWindow.Size;

            var area = DisplayArea.GetFromPoint(
                new PointInt32(position.X, position.Y),
                DisplayAreaFallback.Primary);

            var work = GetScreenWorkArea(area);
            if (work.Width <= 0 || work.Height <= 0)
            {
                work = GetNearestScreenWorkArea(position.X, position.Y);
            }

            if (work.Width <= 0 || work.Height <= 0)
            {
                FailureLog.Write("window.clamp-no-work-area", correlation: _tray?.DiagnosticId, level: FailureLog.Level.Warning);
                return;
            }

            var placement = WindowPlacement.Resolve(
                position.X,
                position.Y,
                size.Width,
                size.Height,
                work);

            if (placement.X != position.X || placement.Y != position.Y ||
                placement.Width != size.Width || placement.Height != size.Height)
            {
                AppWindow.MoveAndResize(new RectInt32(placement.X, placement.Y, placement.Width, placement.Height));
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("window.clamp-placement", error, _tray?.DiagnosticId);
        }
    }

    private void SuspendSurfaceRefresh()
    {
        try
        {
            if (ContentFrame.Content is RdpMultiViewPage page)
            {
                page.SuspendRefresh();
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("window.suspend-surface-refresh", error, _tray?.DiagnosticId);
        }
    }

    private void ResumeSurfaceRefresh()
    {
        try
        {
            if (ContentFrame.Content is RdpMultiViewPage page)
            {
                page.ResumeRefresh();
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("window.resume-surface-refresh", error, _tray?.DiagnosticId);
        }
    }

    /// <summary>
    /// 程序发起退出的**唯一出口**。
    ///
    /// <para>为什么必须统一：关闭拦截装上之后，任何一处直接 <c>Close()</c> 都会被自己的弹窗挡住 ——
    /// 典型受害者是"任务完成后自动退出"（否则用户每次都会看到一个莫名其妙的"关闭Yomori？"）。
    /// 这里先置 <see cref="_exiting"/>，让 <see cref="OnAppWindowClosing"/> 直接放行。</para>
    /// </summary>
    public void RequestExit() => RequestExit(diagnosticCorrelation: null);

    internal void RequestExit(string? diagnosticCorrelation)
    {
        if (_exiting)
        {
            return;
        }

        if (TryGetScriptSettingsDraftTasksPage(out var tasksPage))
        {
            _ = RequestExitAfterScriptSettingsAsync(tasksPage!, diagnosticCorrelation);
            return;
        }

        BeginRequestExit(diagnosticCorrelation);
    }

    private void BeginRequestExit(string? diagnosticCorrelation)
    {
        if (_exiting)
        {
            return;
        }

        CancelHeaderDrive("正在退出。", SkyStopReason.Exit);
        _exiting = true;
        var correlation = diagnosticCorrelation ?? Guid.NewGuid().ToString("N")[..12];
        Services.TelemetryService.FinalizeSession();
        StopNotificationBell(correlation);

        // 自动保存走 600 毫秒去抖，这个窗口期内关程序会把最近的改动一起带走 —— 先落盘。
        // 放在最前面：后面几步（摘托盘、关窗口）任何一步抛异常都不该让改动留在内存里。
        TryFlushAutoSave();

        // 退出流程一开始就掐掉「切回主控会话」的排队请求：再等窗口 Closed 才处理，
        // 切换命令可能已经和关闭时序抢在一起了。
        RunWindowCleanup("window.cancel-controller-return", () => App.Shell?.SuppressControllerSessionReturn(), correlation);
        RunWindowCleanup("window.dispose-working-set-trim", VM.DisposeWorkingSetTrim, correlation);

        RunWindowCleanup("window.stop-auto-exit-timer", () => _autoExitTimer?.Stop(), correlation);
        _autoExitTimer = null;

        RunWindowCleanup("window.save-final-placement", PersistWindowPlacement, correlation);
        RunWindowCleanup("window.flush-final-preferences", VM.FlushWindowPreferences, correlation);
        RunWindowCleanup("window.dispose-tray", () => _tray?.Dispose(), correlation);

        _tray = null;

        RunWindowCleanup("window.close-cell-fullscreens", () =>
        {
            if (ContentFrame.Content is RdpMultiViewPage multiView)
                multiView.CloseCellFullScreens();
        }, correlation);
        try { Close(); }
        catch (Exception error)
        {
            FailureLog.Write("window.force-exit-after-close-failed", error, correlation);
            RunWindowCleanup("window.finish-diagnostic-run", () => DiagnosticRun.Finish(), correlation);
            Environment.Exit(0);
        }
    }

    private static void RunWindowCleanup(string operation, Action action, string correlation)
    {
        try { action(); }
        catch (Exception error) { FailureLog.Write(operation, error, correlation); }
    }

    /// <summary>
    /// 退出前把自动保存的待存改动写完。
    ///
    /// <para>失败只吞掉不抛：退出路径上任一步抛异常都会变成"程序关不掉"或
    /// "改动留在内存里"两种糟糕结果，而落盘失败自有
    /// 由自动保存失败处理链路留痕。</para>
    /// </summary>
    private void OnGlassLevelChanged(int level)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            if (!DispatcherQueue.TryEnqueue(() => OnGlassLevelChanged(level)))
                FailureLog.Write("window.glass-dispatch-rejected", level: FailureLog.Level.Warning);
            return;
        }

        SyncSemanticThemePalette(RootGrid.ActualTheme == ElementTheme.Dark, level);
    }

    private void TryFlushAutoSave()
    {
        try
        {
            if (ContentFrame?.Content is Views.TasksPage leavingTasks)
            {
                leavingTasks.CommitAndFlushBeforeLeaving();
            }
            else if (ContentFrame?.Content is Views.ChannelsPage leavingChannels)
            {
                leavingChannels.CommitAndFlushBeforeLeaving();
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("config.commit-page-on-window-transition", error);
        }

        // 页面草稿提交失败时，仍要保存已进入视图模型的改动。
        try { VM.FlushAutoSave(); }
        catch (Exception error)
        {
            FailureLog.Write("config.flush-on-window-transition", error);
        }
    }

    /// <summary>托盘菜单里的「开始执行 / 停止执行」。开始时把窗口叫回来，免得用户在看不见界面时误以为没反应。</summary>
    private void OnTrayStartStop()
    {
        var running = VM.IsRunning;

        RestoreFromTray();

        if (running)
        {
            VM.Stop();
            UpdateTrayState();
            return;
        }

        if (TryGetScriptSettingsDraftTasksPage(out var tasksPage))
        {
            _ = StartAfterSavingScriptSettingsAsync(tasksPage!, updateTrayState: true);
            return;
        }

        VM.Start();
        UpdateTrayState();
    }

    /// <summary>
    /// 智能模式：任务跑完（<see cref="IWindowRunPanel.IsRunning"/> 由 true→false）且窗口仍在状态栏里，
    /// 延迟几秒后退出。延迟是为了让"本轮结束"的汇总通知先弹出来。
    ///
    /// <para>三个取消条件缺一不可：窗口已被叫回来（用户正在看）、又开始跑了、策略被改成别的。
    /// 少一个都会出现"用户盯着界面，窗口自己关了"。</para>
    /// </summary>
    private void ScheduleAutoExit()
    {
        if (_autoExitTimer is not null)
        {
            return;
        }

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(3);
        timer.IsRepeating = false;

        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _autoExitTimer = null;

            if (_exiting || !_hiddenToTray || VM.IsRunning)
            {
                return;
            }

            if (VM.WindowCloseAction != WindowConfig.CloseActionAuto)
            {
                return;
            }

            NotificationService.Show("Yomori", "任务已结束，程序即将退出。");
            RequestExit();
        };

        _autoExitTimer = timer;
        timer.Start();
    }

    // ---------------- 右侧执行状态栏：展开 / 收起 / 1Hz 刷新 ----------------

    /// <summary>展开态宽度（与 XAML 里的初值保持一致）。</summary>
    private const double SideStatusExpandedWidth = 196;

    /// <summary>收起态宽度：0 DIP（完全收进顶栏状态胶囊，零视觉占位）。</summary>
    private const double SideStatusCollapsedWidth = 0;

    /// <summary>
    /// 状态栏覆盖并发通道上限，再为本地执行组预留一行。
    /// </summary>
    private const int SideStatusMaxRows = RdpNativeLimits.MaxSessions + 1;

    /// <summary>状态栏的轮询计时器。只在主窗口生命周期内跑。</summary>
    private DispatcherQueueTimer? _sideStatusTimer;

    /// <summary>展开/收起的宽度过渡时长。</summary>
    private const int SideStatusSlideMs = 200;

    // ---------------- 通知铃铛 ----------------

    /// <summary>未读期间的摇动间隔（用户要求：每 2 秒轻摇一次，读完全部立刻停）。</summary>
    private static readonly TimeSpan BellShakeInterval = TimeSpan.FromSeconds(2);

    /// <summary>铃铛的 2 秒计时器。<b>必须是字段</b>，局部变量会被 GC 回收且不报错。</summary>
    private DispatcherQueueTimer? _bellTimer;

    private bool _notificationBellStopped;

    /// <summary>摇动动画。<b>必须是字段</b>：Storyboard 只存局部变量时可能播到一半被回收。</summary>
    private Storyboard? _bellShake;

    private bool _notifyFlyoutOpen;

    /// <summary>初始化通知列表、摇动动画与未读提醒。</summary>
    private void InitializeNotificationBell()
    {
        _bellShake = BuildBellShake();

        _bellTimer = DispatcherQueue.CreateTimer();
        _bellTimer.Interval = BellShakeInterval;
        _bellTimer.IsRepeating = true;
        _bellTimer.Tick += (_, _) =>
        {
            if (!_notificationBellStopped && VM.HasUnreadNotifications && !_notifyFlyoutOpen)
            {
                PlayBellShake();
            }
        };
        _bellTimer.Start();

        VM.Notifications.Changed += OnVmNotificationsChanged;
        UpdateNotifyChrome();
    }

    /// <summary>
    /// 一记轻摇：0 → +9° → -9° → +6° → -4° → 0，共 0.5 秒。
    /// 动的是 <see cref="RotateTransform"/>（渲染变换），属独立动画 ——
    /// **不需要** <c>EnableDependentAnimation</c>（只有 Width/Height 那类布局属性才需要）。
    /// </summary>
    private Storyboard BuildBellShake()
    {
        var animate = new DoubleAnimationUsingKeyFrames();

        animate.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 0 });
        animate.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90)), Value = 9 });
        animate.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200)), Value = -9 });
        animate.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(310)), Value = 6 });
        animate.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(420)), Value = -4 });
        animate.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(500)), Value = 0 });

        Storyboard.SetTarget(animate, NotifyRotate);
        Storyboard.SetTargetProperty(animate, "Angle");

        var storyboard = new Storyboard();
        storyboard.Children.Add(animate);
        return storyboard;
    }

    private void PlayBellShake()
    {
        if (_notificationBellStopped || _exiting || _systemShuttingDown || _bellShake is null)
        {
            return;
        }

        // HoldEnd 会让动画结束后继续压住 Angle：先 Stop 再显式归零，
        // 否则下一轮会从上一轮的终点起算，越摇越歪。
        try
        {
            _bellShake.Stop();
            NotifyRotate.Angle = 0;
            _bellShake.Begin();
            _bellAnimationFailures.End(recovered: true);
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.main-window-xaml.play-bell-shake.c3794bdd", handledRoute: true);
            _bellAnimationFailures.Report(error);
        }
    }

    private void StopNotificationBell(string correlation)
    {
        _notificationBellStopped = true;

        var timer = _bellTimer;
        _bellTimer = null;
        RunWindowCleanup("window.stop-notification-bell-timer", () => timer?.Stop(), correlation);

        var animation = _bellShake;
        _bellShake = null;
        RunWindowCleanup("window.stop-notification-bell-animation", () => animation?.Stop(), correlation);
    }

    /// <summary>刷新红点、空列表提示与 tooltip；未读清零时立刻停止摇动并归零。</summary>
    private void UpdateNotifyChrome()
    {
        if (_windowSubscriptionsClosed) return;
        var unread = VM.HasUnreadNotifications;
        var items = VM.Notifications.Items.OrderByDescending(item => item.HasProgress).ToList();
        if (!NotifyList.Items.Cast<AppNotification>().SequenceEqual(items))
        {
            NotifyList.ItemsSource = items;
        }

        NotifyDot.Visibility = unread ? Visibility.Visible : Visibility.Collapsed;
        NotifyEmptyHint.Visibility = VM.Notifications.Items.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        ToolTipService.SetToolTip(NotifyButton, unread
            ? $"通知（{VM.Notifications.UnreadCount} 条未读）"
            : "通知");

        if (!_notificationBellStopped && (!unread || _notifyFlyoutOpen))
        {
            _bellShake?.Stop();
            NotifyRotate.Angle = 0;
        }
    }

    private async void OnNotificationClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is AppNotification item)
        {
            var queue = DispatcherQueue;
            NotifyFlyout.Hide();
            await NotificationDetailsView.ShowDialogAsync(RootGrid.XamlRoot, item);
            queue.TryEnqueue(() => NotifyButton.Focus(FocusState.Programmatic));
        }
    }

    private void OnNotifyFlyoutOpened(object? sender, object e)
    {
        _notifyFlyoutOpen = true;
        UpdateNotifyChrome();
    }

    private void OnNotifyFlyoutClosed(object? sender, object e) => _notifyFlyoutOpen = false;

    /// <summary>删除单条通知。点的是"这一条"，所以不弹确认 —— 删错了再等下一次启动检查即可。</summary>
    private void OnDeleteNotificationClicked(object sender, RoutedEventArgs e)
    {
        // 不用 e.Handled：Button.Click 的 RoutedEventArgs 根本没有这个属性（那是
        // PointerRoutedEventArgs 等才有的）。也不担心冒泡成 ListView 的 ItemClick ——
        // Button 自己会吃掉指针事件，ItemClick 不会跟着触发。
        if (sender is not FrameworkElement element || element.Tag is not AppNotification item)
        {
            return;
        }

        VM.Notifications.Remove(item);
    }

    private void OnMarkAllNotificationsRead(object sender, RoutedEventArgs e) => VM.Notifications.MarkAllRead();

    private async void OnClearNotifications(object sender, RoutedEventArgs e)
    {
        NotifyFlyout.Hide();
        await VM.ConfirmClearNotificationsAsync();
    }

    /// <summary>切换过程中"旧内容淡出"的时长（短于宽度过渡，先看不见再变窄，避免文字被挤成一团）。</summary>
    private const int SideStatusFadeOutMs = 90;

    /// <summary>切换完成后"新内容淡入"的时长。</summary>
    private const int SideStatusFadeInMs = 140;

    /// <summary>正在跑的过渡动画（重复点击时先停掉它，不等它自己结束）。</summary>
    private Storyboard? _sideStatusBoard;

    /// <summary>状态栏当前是否收起（与配置里的 <c>window.sidebar_collapsed</c> 同步）。</summary>
    private bool _sideStatusCollapsed;

    /// <summary>导航栏是否收起（200 ↔ 48 DIP），与 window.nav_pane_collapsed 同步。</summary>
    private bool _navPaneCollapsed;
    private bool _syncingNavPane;

    /// <summary>收起竖条上的错误角标「闪一次」定时器（一次性，字段持有防 GC）。</summary>
    private DispatcherQueueTimer? _errorBadgeFlashTimer;

    /// <summary>上一拍是否有异常，用来抓「无→有」的上升沿，避免每秒都闪。</summary>
    private bool _lastPanelHasAbnormal;

    /// <summary>
    /// 上一拍写进控件的内容签名。拼字符串比对而不是无条件重设 ——
    /// 见 <see cref="RefreshSideStatus"/> 的注释。
    /// </summary>
    private string _sideStatusSignature = string.Empty;

    /// <summary>复用的「执行项目」行对象（固定 <see cref="SideStatusMaxRows"/> 个）。</summary>
    public ObservableCollection<SideStatusRow> SideStatusRows { get; } = new();

    /// <summary>
    /// 状态栏的一次性初始化：建行对象、恢复上次的展开/收起状态、起 1Hz 计时器。
    /// </summary>
    private void InitializeSideStatus()
    {
        for (var i = 0; i < SideStatusMaxRows; i++)
        {
            SideStatusRows.Add(new SideStatusRow());
        }

        // 直接赋 ItemsSource，不走 x:Bind：Window 上的 x:Bind 求值时机比这行更早，
        // 集合内容不可靠；属性赋值则一定会让 ItemsControl 重新取一次。
        SideRowList.ItemsSource = SideStatusRows;

        // 收起态那份用的是**同一个集合**：两套界面显示同一批行，才不会出现
        // "收起时 3/7、展开时 5/7" 这种对不上的情况。
        SideCollapsedRows.ItemsSource = SideStatusRows;

        // 默认保持空闲态极简无侧栏（用户点顶栏状态胶囊可随时滑出）
        SetSideStatusCollapsed(true, persist: false);

        _sideStatusTimer = DispatcherQueue.CreateTimer();
        _sideStatusTimer.Interval = TimeSpan.FromSeconds(1);
        _sideStatusTimer.IsRepeating = true;
        _sideStatusTimer.Tick += (_, _) => RefreshSideStatus();
        _sideStatusTimer.Start();

        // 先刷一次，别让用户看到"空闲 / 0 / 0"闪一下
        RefreshSideStatus();
    }

    // ---------------- P0-B：导航栏收起 / 内容区宽度守卫 ----------------

    private void InitializeNavPane()
    {
        SetNavPaneCollapsed(true, persist: false);
        ApplyContentWidthGuard();
    }

    /// <summary>
    /// Collapse 风格固定采用 54px 极窄半透明纯图标侧轨，不再展开 200px 宽文字面板。
    /// </summary>
    private void SetNavPaneCollapsed(bool collapsed, bool persist)
    {
        _ = collapsed;
        _ = persist;
        _syncingNavPane = true;
        try
        {
            _navPaneCollapsed = true;
            NavView.PaneDisplayMode = NavigationViewPaneDisplayMode.LeftCompact;
            NavView.IsPaneOpen = false;
        }
        finally
        {
            _syncingNavPane = false;
        }
    }

    private void OnNavPaneOpening(NavigationView sender, object args)
    {
        if (_syncingNavPane)
        {
            return;
        }

        _syncingNavPane = true;
        try
        {
            _navPaneCollapsed = true;
            NavView.PaneDisplayMode = NavigationViewPaneDisplayMode.LeftCompact;
            NavView.IsPaneOpen = false;
        }
        finally
        {
            _syncingNavPane = false;
        }
    }

    private void OnNavPaneClosed(NavigationView sender, object args)
    {
        _navPaneCollapsed = true;
    }

    private void ApplyContentWidthGuard()
    {
        if (RootGrid.ActualWidth <= 0)
        {
            return;
        }

        var contentWidth = RootGrid.ActualWidth - 54d;
        ApplyNarrowLayout(contentWidth < 860d);
    }

    private bool _isNarrowLayout;

    private void ApplyNarrowLayout(bool narrow)
    {
        if (_isNarrowLayout == narrow && BottomStatusStrip.Visibility == (narrow ? Visibility.Visible : Visibility.Collapsed))
        {
            return;
        }

        _isNarrowLayout = narrow;
        SideStatusPanel.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        BottomStatusStrip.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        if (ContentFrame.Content is Views.TasksPage page)
        {
            page.SetNarrowLayout(narrow);
        }

        UpdateCurrentChannelButton();
    }

    // Manual execution source only; viewing or editing another calendar rule must never change it.
    private CalendarExecutionScope _headerExecutionScope = CalendarExecutionScope.Date;

    private static string PlanScopeLabel(CalendarExecutionScope scope) => scope switch
    {
        CalendarExecutionScope.Date => "指定日期",
        CalendarExecutionScope.Weekly => "每周循环",
        _ => "每日循环",
    };

    private void UpdateCurrentChannelButton()
    {
        if (CurrentChannelButton is null || CurrentChannelLabel is null) return;
        var title = _headerDrive ? "Skydive" : PlanScopeLabel(_headerExecutionScope);
        AutomationProperties.SetName(CurrentChannelButton, title + (VM.SkySettings.Enabled ? "：选择日历来源或 Skydive" : "：选择日历来源"));
        if (CurrentChannelLabel.Text != title)
        {
            CurrentChannelLabel.Text = title;
            if (!_headerDrive) ToolTipService.SetToolTip(StartButton, $"按「{title}」启动今日日历任务");
        }
    }

    private StackPanel? _planRunGroup;
    private readonly List<(ChannelScope Scope, Grid Row, Button Action, Button Stop)> _channelFlyoutControls = new();
    private DispatcherQueueTimer? _channelFlyoutTimer;
    private long _channelFlyoutGeneration;

    private void OnCurrentChannelFlyoutOpening(object? sender, object e)
    {
        CurrentChannelFlyoutPanel.Children.Clear();
        _channelFlyoutControls.Clear();
        _channelFlyoutGeneration++;

        var scopes = VM.ChannelScopes.Where(scope => scope.Enabled && scope.CanAddTask).ToList();
        var enabledScopeIds = scopes.Select(scope => scope.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        AddCalendarScopeChoice(CalendarExecutionScope.Date);
        AddCalendarScopeChoice(CalendarExecutionScope.Weekly);
        AddCalendarScopeChoice(CalendarExecutionScope.Daily);
        AddSkydiveChoice();
        AddParallelTaskChoice();
        _planRunGroup = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed };
        _planRunGroup.Children.Add(CreateChannelFlyoutSeparator());
        CurrentChannelFlyoutPanel.Children.Add(_planRunGroup);
        var generation = _channelFlyoutGeneration;
        foreach (var scope in scopes)
        {
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(new TextBlock { Text = scope.Name, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 2, 0), TextTrimming = TextTrimming.CharacterEllipsis });

            var action = new Button { MinWidth = 68 };
            action.Click += (_, _) =>
            {
                if (generation == _channelFlyoutGeneration && action.Tag is ChannelRunAction expected)
                    BeginCurrentChannelFlyoutAction(scope.Id, expected);
            };
            Grid.SetColumn(action, 1);
            row.Children.Add(action);

            var stop = new Button { MinWidth = 56 };
            ApplyFlyoutRunButtonStyle(stop, StopButton, "停止", "\uE71A", iconSize: 9);
            AutomationProperties.SetName(stop, $"停止 {scope.Name}");
            stop.Click += (_, _) =>
            {
                if (generation == _channelFlyoutGeneration && VM.GetChannelRunControls(scope.Id).CanStop) VM.StopScope(scope.Id);
                RefreshChannelFlyoutControls();
            };
            Grid.SetColumn(stop, 2);
            row.Children.Add(stop);

            _channelFlyoutControls.Add((scope, row, action, stop));
            _planRunGroup.Children.Add(row);
        }

        var entries = EnumerateChannelMenuEntries().Where(entry => enabledScopeIds.Contains(entry.Id)).ToList();
        AddChannelFlyoutSeparator();
        foreach (var (id, name, _) in entries)
        {
            AddChannelFlyoutLink($"查看「{name}」实时画面", "\uE7F4", ChannelTagPrefix + id);
        }
        if (entries.Count > 0) AddChannelFlyoutSeparator();
        AddChannelFlyoutLink("同屏画面（全部通道）", "\uE80A", MultiViewTag);
        AddChannelFlyoutLink("通道与账户管理…", "\uE77B", ChannelMgmtTag);

        RefreshChannelFlyoutControls();
        if (_channelFlyoutTimer is null)
        {
            _channelFlyoutTimer = DispatcherQueue.CreateTimer();
            _channelFlyoutTimer.Interval = TimeSpan.FromMilliseconds(250);
            _channelFlyoutTimer.Tick += (_, _) => RefreshChannelFlyoutControls();
        }
        _channelFlyoutTimer.Start();
    }

    private void OnCurrentChannelFlyoutClosed(object? sender, object e) => _channelFlyoutTimer?.Stop();

    private void RefreshChannelFlyoutControls()
    {
        var hasRunControl = false;
        foreach (var (scope, row, action, stop) in _channelFlyoutControls)
        {
            var state = VM.GetChannelRunControls(scope.Id);
            var hiddenStart = state.Action == ChannelRunAction.Start;
            if (!Equals(action.Tag, state.Action) && !hiddenStart)
            {
                var (toolbarButton, label, glyph) = state.Action switch
                {
                    ChannelRunAction.Pause => (PauseButton, "暂停", "\uE769"),
                    ChannelRunAction.Resume => (ResumeButton, "继续", "\uE768"),
                    ChannelRunAction.Starting => (PauseButton, "启动中", "\uE768"),
                    _ => (StopButton, "停止中", "\uE71A"),
                };
                ApplyFlyoutRunButtonStyle(action, toolbarButton, label, glyph,
                    iconSize: toolbarButton == StopButton ? 9 : 10);
                AutomationProperties.SetName(action, $"{label} {scope.Name}");
                action.Tag = state.Action;
            }
            action.Visibility = hiddenStart ? Visibility.Collapsed : Visibility.Visible;
            action.IsEnabled = !hiddenStart && state.CanAct && (state.Action is ChannelRunAction.Pause or ChannelRunAction.Resume);
            stop.Visibility = state.ShowStop ? Visibility.Visible : Visibility.Collapsed;
            stop.IsEnabled = state.CanStop;
            var show = !hiddenStart || state.ShowStop;
            row.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            hasRunControl |= show;
        }
        if (_planRunGroup is not null)
            _planRunGroup.Visibility = hasRunControl ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyFlyoutRunButtonStyle(Button button, Button toolbarButton, string label, string glyph, double iconSize)
    {
        button.Style = toolbarButton.Style;
        button.Height = toolbarButton.Height;
        button.Padding = toolbarButton.Padding;
        button.CornerRadius = toolbarButton.CornerRadius;

        var icon = new FontIcon { Glyph = glyph, FontSize = iconSize };
        if (toolbarButton == ResumeButton)
        {
            icon.Foreground = (Brush)Application.Current.Resources["YomoriUiAccentBrush"];
        }

        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        content.Children.Add(icon);
        content.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = toolbarButton == StartButton ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
        });
        button.Content = content;
    }

    private void AddParallelTaskChoice()
    {
        var generation = _channelFlyoutGeneration;
        var page = ContentFrame.Content;
        if (LocalSharing)
        {
            var action = new Button { Content = VM.CanStop ? "停止普通任务" : $"启动今日安排 · {PlanScopeLabel(_headerExecutionScope)}",
                IsEnabled = !_stopPending && (VM.CanStop || VM.CanStart && !LegacyStartBlocked) };
            bool stop = VM.CanStop;
            action.Click += (_, _) =>
            {
                CurrentChannelFlyout.Hide();
                if (!LocalSharing || stop != VM.CanStop || generation != _channelFlyoutGeneration || !ReferenceEquals(page, ContentFrame.Content)) return;
                if (stop) BeginStopPending();
                else _ = StartTodayFromHeaderAsync();
            };
            CurrentChannelFlyoutPanel.Children.Add(action);
        }
    }

    private void AddCalendarScopeChoice(CalendarExecutionScope scope)
    {
        var origin = ContentFrame.Content;
        var title = PlanScopeLabel(scope);
        var selected = !_headerDrive && _headerExecutionScope == scope;
        var generation = _channelFlyoutGeneration;
        var option = new Button
        {
            Content = (selected ? "✓　" : "　　") + title,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        AutomationProperties.SetName(option, title + (selected ? "，已选择" : ""));
        option.Click += (_, _) =>
        {
            CurrentChannelFlyout.Hide();
            if (!ReferenceEquals(origin, ContentFrame.Content) || generation != _channelFlyoutGeneration ||
                origin is not FrameworkElement { IsLoaded: true } ||
                _headerStarting || _legacyPageStarting || _scriptSettingsTransitionActive || _exiting) return;
            if (_headerDrive && !LocalSharing)
            {
                SetDriveHeader(false);
                SyncHeaderRunVisibility();
            }
            if (_headerExecutionScope == scope) return;
            _headerExecutionScope = scope;
            UpdateCurrentChannelButton();
        };
        CurrentChannelFlyoutPanel.Children.Add(option);
    }

    private static Border CreateChannelFlyoutSeparator() => new()
    {
        Height = 1,
        Margin = new Thickness(0, 4, 0, 4),
        Background = new SolidColorBrush(Color.FromArgb(64, 128, 128, 128)),
    };

    private void AddChannelFlyoutSeparator() => CurrentChannelFlyoutPanel.Children.Add(CreateChannelFlyoutSeparator());

    private void AddChannelFlyoutLink(string title, string glyph, string tag)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 16 });
        content.Children.Add(new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis });
        var link = new Button
        {
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        AutomationProperties.SetName(link, title);
        link.Click += (_, _) =>
        {
            CurrentChannelFlyout.Hide();
            NavigateTo(tag);
        };
        CurrentChannelFlyoutPanel.Children.Add(link);
    }

    private void OnBottomStatusStripTapped(object sender, TappedRoutedEventArgs e) => NavigateTo("logs");

    private void OnRootGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyContentWidthGuard();
        RefreshTitleBarPassthroughRegions();
    }

    // ---------------- P0-B：状态栏收起态的语义显示 ----------------

    private static readonly StatusToneToBrushConverter ToneBrushConverter = new();
    private static readonly StatusToneToGlyphConverter ToneGlyphConverter = new();

    private static string ToneFor(bool abnormal, bool running, bool paused) =>
        abnormal ? "Failed" : running ? "Running" : paused ? "Paused" : "Idle";

    private void UpdateCollapsedStatusVisuals(string tone, string percent)
    {
        var brush = (Brush)ToneBrushConverter.Convert(tone, typeof(Brush), null, string.Empty);
        SideCollapsedDot.Fill = brush;
        SideCollapsedGlyph.Foreground = brush;
        SideCollapsedGlyph.Glyph = (string)ToneGlyphConverter.Convert(tone, typeof(string), null, string.Empty);
        SideCollapsedProgressText.Text = percent;
    }

    /// <summary>失败时竖条 Danger 角标只闪一次（700ms 后收起），不展开、不弹窗、不抢焦点。</summary>
    private void FlashErrorBadgeOnce()
    {
        if (!_sideStatusCollapsed || _errorBadgeFlashTimer is null)
        {
            return;
        }

        SideCollapsedErrorBadge.Visibility = Visibility.Visible;
        _errorBadgeFlashTimer.Stop();
        _errorBadgeFlashTimer.Start();
    }

    private void OnSideStripTapped(object sender, TappedRoutedEventArgs e)
    {
        // 竖条里的展开按钮自己处理 Click；这里不再重复切一次，否则一点就展开又折回。
        if (e.OriginalSource is Button)
        {
            return;
        }

        // 唯一能展开收起态的入口是用户点击；运行态绝不自动展开。
        if (_sideStatusCollapsed)
        {
            SetSideStatusCollapsed(false, persist: true);
        }
    }

    /// <summary>
    /// 切换展开/收起。
    ///
    /// <para>用户点击时播一段过渡：旧内容淡出 → 宽度滑到目标值 → 新内容淡入。
    /// 宽度是**布局属性**，动画必须开 <c>EnableDependentAnimation</c>，否则整段会被静默跳过
    /// （项目里切子菜单那套动画踩过同一个坑）。</para>
    ///
    /// <para><paramref name="persist"/> 为 false 时只在界面上应用（启动时按配置恢复用），
    /// 不写盘 —— 否则启动那一刻会把"配置里本来就是 false"再写一遍。</para>
    /// </summary>
    private void SetSideStatusCollapsed(bool collapsed, bool persist)
    {
        var changed = _sideStatusCollapsed != collapsed;
        _sideStatusCollapsed = collapsed;

        if (persist)
        {
            VM.SaveSidebarCollapsed(collapsed);
        }

        // 启动恢复（状态没变）或控件还没进过布局树：直接落终态，不播动画
        // —— 否则程序一起手就自己"啪"地缩一下。
        if (changed && SideStatusPanel.IsLoaded)
        {
            PlaySideStatusTransition(collapsed);
            return;
        }

        _sideStatusBoard?.Stop();
        _sideStatusBoard = null;
        ApplySideStatusLayout(collapsed);
    }

    private bool _lastRunFocus;

    /// <summary>
    /// P0-C2：运行态状态栏临时加宽（20%→28%），左边框 2px Accent；空闲恢复。
    /// 收起态不改变 28 DIP 竖条宽度，只换左边框。
    /// </summary>
    private void ApplyRunFocusLayout(bool focus)
    {
        if (_lastRunFocus == focus)
        {
            return;
        }

        _lastRunFocus = focus;

        SideStatusPanel.BorderThickness = new Thickness(focus ? 2 : 1);
        SideStatusPanel.BorderBrush = focus
            ? (Brush)Application.Current.Resources["YomoriUiAccentBrush"]
            : (Brush)Application.Current.Resources["YomoriSemanticBorderBrush"];

        if (_sideStatusCollapsed || _isNarrowLayout || SideStatusPanel.Parent is not Grid host || host.ColumnDefinitions.Count < 2)
        {
            return;
        }

        host.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        host.ColumnDefinitions[1].Width = GridLength.Auto;
    }

    /// <summary>把状态栏直接摆成某个终态（不带动画）。两套内容各留 Opacity=1。</summary>
    private void ApplySideStatusLayout(bool collapsed)
    {
        SideStatusPanel.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        SideStatusExpanded.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        SideStatusCollapsed.Visibility = Visibility.Collapsed;
        SideStatusPanel.Width = collapsed ? 0 : SideStatusExpandedWidth;
        SideStatusExpanded.Opacity = 1;
        SideStatusCollapsed.Opacity = 1;

        if (SideStatusPanel.Parent is Grid host && host.ColumnDefinitions.Count > 1 && !_isNarrowLayout)
        {
            host.ColumnDefinitions[1].Width = GridLength.Auto;
            host.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        }

        SideHeaderChevron.Glyph = collapsed ? "\uE76C" : "\uE76B";
        if (collapsed)
        {
            SideCollapsedErrorBadge.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// 播一段展开/收起过渡。
    ///
    /// <para>顺序刻意是"先淡出、再变宽、最后淡入"：宽度过渡期间内容仍参与布局，
    /// 如果它还是可见的，264px 的文字会被一路挤扁，看起来像在抽搐。
    /// 90ms 内淡到看不见，剩下的变宽过程就是干净的一条空面板在滑。</para>
    ///
    /// <para>两段动画分开播（Completed 里接第二段），而不是塞进一个 Storyboard 用 BeginTime：
    /// 第二段依赖第一段的终态（切换 Visibility），用一个 board 就得靠延迟猜时间。</para>
    /// </summary>
    private void PlaySideStatusTransition(bool collapsed)
    {
        // 上一次过渡还没结束（用户连点）：直接停掉，接着播这一次。
        // Stop 会把动画值释放回基础值，所以下面显式把两边的 Opacity 归 1 再重新淡出。
        _sideStatusBoard?.Stop();
        _sideStatusBoard = null;
        if (!collapsed)
        {
            SideStatusPanel.Visibility = Visibility.Visible;
            SideStatusExpanded.Visibility = Visibility.Visible;
        }
        SideStatusExpanded.Opacity = 1;
        SideStatusCollapsed.Opacity = 1;

        var outgoing = collapsed ? (FrameworkElement)SideStatusExpanded : SideStatusCollapsed;
        var incoming = collapsed ? (FrameworkElement)SideStatusCollapsed : SideStatusExpanded;

        var board = new Storyboard();

        var fadeOut = new DoubleAnimation
        {
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(SideStatusFadeOutMs)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fadeOut, outgoing);
        Storyboard.SetTargetProperty(fadeOut, "Opacity");
        board.Children.Add(fadeOut);

        // 宽度属于依赖动画：不开这个开关，这一条会被静默丢弃，面板会"瞬移"而不是滑过去
        var slide = new DoubleAnimation
        {
            To = collapsed ? SideStatusCollapsedWidth : SideStatusExpandedWidth,
            Duration = new Duration(TimeSpan.FromMilliseconds(SideStatusSlideMs)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(slide, SideStatusPanel);
        Storyboard.SetTargetProperty(slide, "Width");
        board.Children.Add(slide);

        board.Completed += (_, _) =>
        {
            board.Stop();
            _sideStatusBoard = null;

            // 先落终态（切 Visibility + 把宽度钉到目标值），再让新内容淡入
            ApplySideStatusLayout(collapsed);
            incoming.Opacity = 0;

            var fadeIn = new DoubleAnimation
            {
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(SideStatusFadeInMs)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(fadeIn, incoming);
            Storyboard.SetTargetProperty(fadeIn, "Opacity");

            var inBoard = new Storyboard();
            inBoard.Children.Add(fadeIn);

            // HoldEnd 会让动画值长期压住 Opacity，这之后谁再改它都不生效 —— 必须卸载
            inBoard.Completed += (_, _) =>
            {
                inBoard.Stop();
                incoming.Opacity = 1;
            };

            inBoard.Begin();
        };

        _sideStatusBoard = board;
        board.Begin();
    }

    private void OnToggleSideStatus(object sender, RoutedEventArgs e) =>
        SetSideStatusCollapsed(!_sideStatusCollapsed, persist: true);

    /// <summary>
    /// 刷一次状态栏。
    ///
    /// <para>**为什么是轮询而不是绑定**：<see cref="RdpChannelSession"/> 的
    /// Progress / StatusText / HeartbeatText 都是不可观察的普通属性，只在主控端
    /// 轮询桥里的 status.json 时就地改写 —— 绑不上去，只能定时取快照。
    /// 主页「会话通道」概览用的也是这个办法。</para>
    ///
    /// <para>**但不做每拍无条件重设**：先把整屏要显示的内容拼成一个签名，
    /// 和上一拍一样就立刻返回。项目里多画面页那套 1Hz 全量重设已经三次掀掉进程，
    /// 状态栏宁可多拼一个字符串，也不每秒重写一遍控件属性。</para>
    /// </summary>
    /// <summary>把「合计 2 / 5」压成「2/5」，避免状态栏一行放不下。</summary>
    private static string CompactProgress(string text) =>
        text.Replace("合计", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);

    private void RefreshSideStatus()
    {
        // 计时器在 UI 线程上跑，但留一道闸：这条链上以后若有人从后台调它，也不至于炸。
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(RefreshSideStatus);
            return;
        }

        var vm = VM;
        var sessions = vm.CaptureSessions();

        var statusText = vm.PanelStatusText;
        var taskText = vm.PanelCurrentTask;
        var progressText = vm.PanelProgressText;
        var elapsedText = vm.PanelElapsedText;
        var abnormalReason = vm.PanelAbnormalReason;
        var abnormalMore = vm.PanelAbnormalMoreText;

        var done = 0;
        var total = 0;
        var anyActive = false;

        for (var i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            done += session.Progress;
            total += session.Total;
            anyActive |= session.IsActive;
        }

        SyncToolbarContextualButtons();

        // 「有异常」由 VM 统一判（多块并行时那是整轮汇总的结论，单块各有各的收尾时机）
        var anyAbnormal = vm.PanelHasAbnormal;

        var ratio = total > 0 ? Math.Clamp((double)done / total, 0d, 1d) : 0d;
        var rowCount = Math.Min(sessions.Count, SideStatusMaxRows);

        // 签名要覆盖"看得见的每一个取值的来源"
        var signature = new System.Text.StringBuilder(160)
            .Append(statusText).Append('\n')
            .Append(taskText).Append('\n')
            .Append(progressText).Append('\n')
            .Append(elapsedText).Append('\n')
            .Append(ratio.ToString("F4")).Append('\n')
            .Append(anyActive ? '1' : '0')
            .Append(anyAbnormal ? '1' : '0')
            // 收起态的各通道进度只在执行中出现，这个开关也属于"看得见的取值"
            .Append(vm.IsRunning ? '1' : '0')
            .Append('\n')
            .Append(abnormalReason).Append('\n')
            .Append(abnormalMore).Append('\n')
            .Append(rowCount);

        for (var i = 0; i < rowCount; i++)
        {
            var session = sessions[i];
            signature.Append('\n')
                     .Append(session.DisplayName)
                     .Append('|').Append(session.Progress).Append('/').Append(session.Total)
                     .Append('|').Append(session.StatusText)
                     .Append('|').Append(session.IsStale ? '1' : '0')
                     .Append('|').Append(session.IsActive ? '1' : '0')
                     .Append('|').Append(GetSideStatusTaskName(session));
        }

        var key = signature.ToString();
        if (string.Equals(key, _sideStatusSignature, StringComparison.Ordinal))
        {
            return;
        }

        _sideStatusSignature = key;

        SideStatusValue.Text = statusText;
        SideProgressText.Text = $"{CompactProgress(progressText)} · {ratio * 100:0}%";
        SideElapsedText.Text = elapsedText;
        if (!vm.IsRunning && sessions.Count == 0)
        {
            SideProgressText.Text = "0 / 0 项";
            SideElapsedText.Text = "--:--:--";
        }
        ApplyRunFocusLayout(vm.IsRunFocus);

        // 窄窗底部状态条显示当前选中通道的任务。
        BottomStatusText.Text = statusText;
        BottomCurrentTask.Text = taskText;
        BottomPercentText.Text = $"{ratio * 100:0}%";
        BottomProgressBar.Value = ratio;
        BottomStatusDot.Fill = (Brush)Application.Current.Resources[
            vm.IsRunFocus ? "YomoriUiAccentBrush" : anyAbnormal ? "YomoriDangerSemanticBrush" : "YomoriIdleDecorBrush"];
        BottomStatusStrip.BorderThickness = new Thickness(vm.IsRunFocus ? 3 : 0, 1, 0, 0);
        BottomStatusStrip.BorderBrush = (Brush)Application.Current.Resources[
            vm.IsRunFocus ? "YomoriUiAccentBrush" : "YomoriSemanticBorderBrush"];

        if (_isNarrowLayout)
        {
            UpdateCurrentChannelButton();
        }

        // 收起态 28px 竖条：语义色点 + 同色字形 + 竖排百分比。
        // tone 与展开态的色点取自同一批语义色，绝不互相染色。
        var tone = ToneFor(anyAbnormal, vm.IsRunning, statusText.Contains("暂停", StringComparison.Ordinal));
        UpdateCollapsedStatusVisuals(tone, $"{ratio * 100:0}%");

        // 旧的行列表在 28px 竖条里放不下，收起态改看上面的语义组合；
        // ItemsSource 仍共用同一集合，展开后内容不会不一致。
        SideCollapsedRows.Visibility = Visibility.Collapsed;

        // 异常从无到有的那一拍：角标闪一次，不展开、不抢焦点。
        if (anyAbnormal && !_lastPanelHasAbnormal)
        {
            FlashErrorBadgeOnce();
        }
        _lastPanelHasAbnormal = anyAbnormal;

        SideProgressBar.Value = ratio;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            SideProgressBar,
            $"执行进度 {done}/{total}，{ratio * 100:0}%");

        // 三个色点互斥显示：颜色由主题资源给，代码只负责选哪一个露出来
        SideDotActive.Visibility = anyActive ? Visibility.Visible : Visibility.Collapsed;
        SideDotAbnormal.Visibility = anyAbnormal ? Visibility.Visible : Visibility.Collapsed;
        SideDotIdle.Visibility = anyActive || anyAbnormal ? Visibility.Collapsed : Visibility.Visible;

        if (TopStatusPillDot is not null && TopStatusPillText is not null)
        {
            TopStatusPillDot.Fill = (Brush)Application.Current.Resources[
                anyAbnormal ? "YomoriDangerSemanticBrush" : anyActive || vm.IsRunning ? "YomoriUiAccentBrush" : "YomoriIdleDecorBrush"];
            TopStatusPillText.Text = vm.IsRunning && total > 0 ? $"{statusText} · {done}/{total}" : statusText;
        }

        RefreshSideAbnormalBox(vm);

        SideEmptyHint.Visibility = rowCount == 0 ? Visibility.Visible : Visibility.Collapsed;

        for (var i = 0; i < SideStatusRows.Count; i++)
        {
            var row = SideStatusRows[i];

            if (i >= rowCount)
            {
                row.Hide();
                continue;
            }

            var session = sessions[i];
            row.Show(
                session.DisplayName,
                GetSideStatusTaskName(session),
                session.Progress,
                session.Total,
                session.IsStale ? $"{session.StatusText}（失联）" : session.StatusText,
                session.IsActive);
        }
    }

    private static string GetSideStatusTaskName(WindowSessionRow session)
    {
        var taskName = session.TaskDisplay;
        return (session.Phase is "running" or "paused") && !session.IsStale && !session.CompletionReported
            && taskName is not ("-" or "－")
            ? taskName
            : string.Empty;
    }

    /// <summary>
    /// 状态栏的「异常原因」块。
    ///
    /// <para>调用方（<see cref="RefreshSideStatus"/>）已经做过整屏签名比对，
    /// 所以这里可以直接写控件，不必再逐项比 —— 唯一的例外是 ToolTip：
    /// <c>ToolTipService.SetToolTip</c> 每次都会重建悬浮窗口，
    /// 项目里反复设置它掀掉过进程（多画面页 1Hz 全量重设那三次），
    /// 因此它单独按文本去重、且复用同一个 TextBlock 实例。</para>
    /// </summary>
    private void RefreshSideAbnormalBox(IWindowRunPanel vm)
    {
        var reason = vm.PanelAbnormalReason;
        var show = vm.PanelHasAbnormal && !string.IsNullOrWhiteSpace(reason);

        SideAbnormalBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            return;
        }

        SideAbnormalReason.Text = reason;

        var more = vm.PanelAbnormalMoreText;
        SideAbnormalMore.Text = more;
        SideAbnormalMore.Visibility = string.IsNullOrEmpty(more) ? Visibility.Collapsed : Visibility.Visible;

        SetSideAbnormalTip(vm.PanelAbnormalDetail);
    }

    /// <summary>异常原因悬浮提示里那个 TextBlock（一次创建、之后只改 Text）。</summary>
    private TextBlock? _sideAbnormalTip;

    /// <summary>上一次设进悬浮提示的文本（内容没变就不重设）。</summary>
    private string _sideAbnormalTipText = string.Empty;

    /// <summary>把全部异常原因挂成悬浮提示 —— 状态栏最多显示 4 行，剩下的靠它看完。</summary>
    private void SetSideAbnormalTip(string detail)
    {
        if (string.Equals(detail, _sideAbnormalTipText, StringComparison.Ordinal))
        {
            return;
        }

        _sideAbnormalTipText = detail;

        if (string.IsNullOrEmpty(detail))
        {
            ToolTipService.SetToolTip(SideAbnormalBox, null);
            return;
        }

        _sideAbnormalTip ??= new TextBlock
        {
            MaxWidth = 420,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };

        _sideAbnormalTip.Text = detail;
        ToolTipService.SetToolTip(SideAbnormalBox, _sideAbnormalTip);
    }

    // ---------------- 导航 ----------------

    private string _currentTag = string.Empty;

    /// <summary>左侧菜单里各条通道项用的 tag 前缀（M4）。</summary>
    private const string ChannelTagPrefix = "ch:";

    /// <summary>
    /// 「通道管理…」子项 tag —— 通道配置（增删改 / 凭据 / 桥目录 / 分辨率，<see cref="Views.ChannelsPage"/>）。部署代理与环境预检在设置页。
    /// 刻意不再叫 "channels"：那个 tag 现在只是「会话通道」父项的标识，
    /// 导航语义已让给「多画面」子项（<see cref="MultiViewTag"/>）。
    /// </summary>
    private const string ChannelMgmtTag = "channel-mgmt";

    /// <summary>
    /// 「多画面（全部通道）」子项 tag —— 多画面页（全部通道网格）唯一的菜单入口。
    /// 「会话通道」父项点击只展开/收起，不导航；旧 tag "channels" 在
    /// <see cref="NavigateTo"/> 里统一映射到这个 tag（外部入口 + 选中态都对得上）。
    /// </summary>
    private const string MultiViewTag = "multiview";

    /// <summary>子菜单展开时的级联入场动画节奏：单项 180ms、每项错开 25ms，总延迟封顶 120ms（通道多也不拖沓）。</summary>
    private const int MenuEntranceDurationMs = 180;
    private const int MenuEntranceStepMs = 25;
    private const int MenuEntranceMaxDelayMs = 120;

    private bool _wasRunning;
    private bool _wasAbnormal;
    private string _lastAnnouncedTask = string.Empty;
    private string _lastPanelStatus = string.Empty;

    /// <summary>
    /// 读屏播报：只在状态跳变时调用，1Hz 刷新不经过这里。
    /// 必须在 UI 线程；AutomationPeer 从状态栏文本元素取。
    /// </summary>
    private void Announce(string message, bool assertive)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => Announce(message, assertive));
            return;
        }

        var peer = FrameworkElementAutomationPeer.FromElement(SideStatusValue)
                   ?? new FrameworkElementAutomationPeer(SideStatusValue);
        peer.RaiseNotificationEvent(
            AutomationNotificationKind.ActionCompleted,
            assertive ? AutomationNotificationProcessing.ImportantMostRecent : AutomationNotificationProcessing.MostRecent,
            message,
            "YomoriStatus");
    }

    // Named subscriptions can be removed at Closed. Queued callbacks recheck ownership on the UI thread.
    private void ReceiveWindowEvent(Action apply)
    {
        if (_windowSubscriptionsClosed) return;
        if (DispatcherQueue.HasThreadAccess) apply();
        else if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (!_windowSubscriptionsClosed) apply();
        })) FailureLog.Write("window.enqueue-view-event", level: FailureLog.Level.Warning);
    }

    private void OnVmNavigationRequested(object? sender, string tag) =>
        ReceiveWindowEvent(() => NavigateTo(tag));

    private void OnVmCalendarStartRequested() => ReceiveWindowEvent(() =>
    {
        if (ContentFrame.Content is Views.DailyOrchestrationPage page) page.ShowToday();
        else NavigateTo("date-orchestration");
    });

    private void OnVmChannelMenuChanged(object? sender, EventArgs e) => RebuildChannelMenuItems();

    private void OnVmChannelsCollectionChanged() => RebuildChannelMenuItems();

    private void OnVmNotificationsChanged(object? sender, EventArgs e) => ReceiveWindowEvent(UpdateNotifyChrome);

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_windowSubscriptionsClosed) return;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => OnViewModelPropertyChanged(sender, e));
            return;
        }

        // 通道配置整体换过（ReloadChannels 会 raise Channels）→ 子菜单跟着重建
        if (e.PropertyName == nameof(IWindowShell.SettingsSnapshot))
        {
            SyncToolbarContextualButtons();
            return;
        }

        if (e.PropertyName == nameof(PageChange.Channels))
        {
            RebuildChannelMenuItems();
            return;
        }

        if (e.PropertyName == nameof(IWindowRunPanel.IsRunning))
        {
            UpdateTrayState();

            if (VM.IsRunning && !_wasRunning)
            {
                Announce($"开始执行，共 {VM.LegacyScopeTaskCount} 项", assertive: false);
            }
            else if (!VM.IsRunning && _wasRunning)
            {
                if (_lastPanelStatus.Contains("停止", StringComparison.Ordinal))
                {
                    Announce($"已停止，完成 {VM.PanelProgressText}", assertive: false);
                }
                else if (VM.PanelHasAbnormal)
                {
                    Announce("执行失败，详见运行日志", assertive: true);
                }
                else
                {
                    Announce($"执行完成，进度 {VM.PanelProgressText}", assertive: false);
                }
            }

            _wasRunning = VM.IsRunning;

            if (!VM.IsRunning && _stopPending)
            {
                EndStop($"已停止（完成 {VM.PanelProgressText}）");
            }

            // 智能模式：躲进状态栏之后任务跑完了 → 到点自动退出。
            // 只有"仍然躲着"才算数；用户中途把窗口叫回来就不再自动关（见 ScheduleAutoExit）。
            if (_hiddenToTray && !VM.IsRunning &&
                VM.WindowCloseAction == WindowConfig.CloseActionAuto)
            {
                ScheduleAutoExit();
            }
        }

        if (e.PropertyName == nameof(IWindowRunPanel.PanelStatusText))
        {
            SyncToolbarContextualButtons();
            var status = VM.PanelStatusText;
            if (VM.IsRunning && status.Contains("暂停", StringComparison.Ordinal)
                && !_lastPanelStatus.Contains("暂停", StringComparison.Ordinal))
            {
                Announce("已暂停", assertive: false);
            }
            else if (VM.IsRunning && !status.Contains("暂停", StringComparison.Ordinal)
                     && _lastPanelStatus.Contains("暂停", StringComparison.Ordinal))
            {
                Announce("继续执行", assertive: false);
            }

            _lastPanelStatus = status;
        }

        // 当前项变化才播报；1Hz 刷新即使重复通知，文本相同也不会再播。
        if (e.PropertyName == nameof(IWindowRunPanel.PanelCurrentTask) && VM.IsRunning)
        {
            var current = VM.CurrentTaskDisplay;
            if (!string.IsNullOrWhiteSpace(current)
                && !string.Equals(current, _lastAnnouncedTask, StringComparison.Ordinal)
                && current is not "—" and not "－")
            {
                _lastAnnouncedTask = current;
                Announce($"当前执行：{current}，进度 {VM.PanelProgressText}", assertive: false);
            }
        }

        if (e.PropertyName == nameof(IWindowRunPanel.PanelHasAbnormal))
        {
            if (VM.PanelHasAbnormal && !_wasAbnormal)
            {
                Announce("执行失败，详见运行日志", assertive: true);
            }

            _wasAbnormal = VM.PanelHasAbnormal;
        }
    }

    /// <summary>
    /// 重建「会话通道」父项下的子菜单（排到下一拍执行）。
    ///
    /// 为什么不在 XAML 里绑集合：子项要先列配置通道、再补在跑的通道、末尾还要钉一个「通道管理…」，
    /// 由窗口统一重建比双向同步可靠得多，也避开 NavigationView 选中态与集合变更的竞态。
    ///
    /// <para>🔑 一律延后一拍：<c>MenuItems</c> 的增删会立刻引发 NavigationView 子树的进出
    /// （<c>Enter</c>/<c>Leave</c>）。触发本方法的都是属性变更 / 集合变更回调，这些回调
    /// 有可能正处在一趟布局或树进入过程里 —— 边遍历边改集合，2026-10-27 19:43 那次
    /// <c>FailFastWithStowedExceptions</c>（栈底是 <c>CUIElementCollection::Append</c> →
    /// <c>EnterImpl</c>）就是这个形状。排到下一拍就不可能落在遍历中间。</para>
    /// </summary>
    private void RebuildChannelMenuItems()
    {
        if (_windowSubscriptionsClosed) return;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(RebuildChannelMenuItems);
            return;
        }

        // 多次触发合并成一次：任务运行期间 SessionsChanged 可能连发好几次。
        if (_menuRebuildQueued)
        {
            return;
        }

        _menuRebuildQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                _menuRebuildQueued = false;
                if (!_windowSubscriptionsClosed) RebuildChannelMenuItemsCore();
            }))
        {
            _menuRebuildQueued = false;
        }
    }

    private void RebuildChannelMenuItemsCore()
    {
        var parent = ChannelsNavItem;

        // 内容没变就整个跳过：不只省事，更是**避免销毁重建**。
        // 这些项上可能正挂着入场动画的 RenderTransform，反复重建等于把带动画的元素
        // 丢进垃圾堆，而动画时钟仍挂在它们身上。
        var entries = EnumerateChannelMenuEntries();
        var signature = BuildChannelMenuSignature(entries);
        if (signature == _channelMenuSignature && parent.MenuItems.Count > 0)
        {
            if (_currentTag.Length > 0)
            {
                SyncNavigationSelection(_currentTag);
            }
            return;
        }

        _channelMenuSignature = signature;

        // 🔑 清空前必须先停动画、摘掉变换：动画的 Completed 回调会晚于元素被移除，
        // 那时再改 Opacity / TranslateY 就是把动画值写进一棵已经不存在的子树。
        // 2026-10-27 两次崩溃的栈顶正是 CUIElement::GetLocalTransform ——
        // 命中测试遍历左侧菜单时，算到某个已失效的 CompositeTransform 上。
        StopChannelMenuAnimations();

        parent.MenuItems.Clear();
        parent.MenuItems.Add(new NavigationViewItem
        {
            Tag = MultiViewTag,
            Content = "同屏画面",
            Icon = new FontIcon { Glyph = "\uE80A" },
        });

        foreach (var (id, name, tooltip) in entries)
        {
            var item = new NavigationViewItem
            {
                Tag = ChannelTagPrefix + id,
                Content = name,
                Icon = new FontIcon { Glyph = "\uE7F4" },
            };

            ToolTipService.SetToolTip(item, tooltip);
            parent.MenuItems.Add(item);
        }

        parent.MenuItems.Add(new NavigationViewItemSeparator());
        parent.MenuItems.Add(new NavigationViewItem
        {
            Tag = ChannelMgmtTag,
            Content = "通道设置",
            Icon = new FontIcon { Glyph = "\uE713" },
        });

        // 重建会把原来的项对象整体换掉 → 选中态需按 tag 复原，
        // 否则用户正停在某条通道页时，菜单会"莫名其妙没选中任何一项"。
        if (_currentTag.Length > 0)
        {
            SyncNavigationSelection(_currentTag);
        }
    }

    /// <summary>
    /// 「会话通道」父项被点击时切换子菜单的展开/收起。
    ///
    /// 为什么延后一拍再看状态：NavigationView 在部分版本里会自己切换 IsExpanded，
    /// 有的版本不会（表现为"点不动"）。这里先记下点击时的状态，下一拍再比对 ——
    /// 状态变了说明框架已经切过（不重复切，避免抵消成"点了没反应"），
    /// 没变则由我们补上切换。两种行为下结果一致。
    /// </summary>
    private void ToggleChannelMenu()
    {
        var parent = ChannelsNavItem;
        var wasExpanded = parent.IsExpanded;

        DispatcherQueue.TryEnqueue(() =>
        {
            if (parent.IsExpanded == wasExpanded)
            {
                parent.IsExpanded = !wasExpanded;
            }

            if (parent.IsExpanded)
            {
                PlayChannelMenuEntrance();
            }
        });
    }

    /// <summary>
    /// 展开时给子项来一段级联入场动画（淡入 + 从上方轻微下滑）。
    ///
    /// 为什么要自己播：NavigationView 自带的只有面板高度撑开和 chevron 旋转，
    /// 子项是"凭空出现"的，通道一多就很生硬。按索引错开、时长压到 180ms，不挡操作。
    /// 只在用户点父项展开时播 —— 子菜单因会话变化重建（跑任务时很频繁）不播，否则菜单会一直闪。
    /// </summary>
    private void PlayChannelMenuEntrance()
    {
        // 上一段还没播完就又展开：先把旧的停掉并摘掉变换，避免同一元素上叠两套动画。
        StopChannelMenuAnimations();

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(MenuEntranceDurationMs));
        var index = 0;

        foreach (var entry in ChannelsNavItem.MenuItems)
        {
            if (entry is not FrameworkElement element)
            {
                continue;
            }

            var delay = TimeSpan.FromMilliseconds(Math.Min(index * MenuEntranceStepMs, MenuEntranceMaxDelayMs));
            index++;

            var transform = new CompositeTransform { TranslateY = -12 };
            element.RenderTransform = transform;
            element.Opacity = 0;

            var board = new Storyboard();

            var fade = new DoubleAnimation
            {
                To = 1,
                Duration = duration,
                BeginTime = delay,
                EasingFunction = ease,
            };

            Storyboard.SetTarget(fade, element);
            Storyboard.SetTargetProperty(fade, "Opacity");

            // 位移属于"依赖动画"（要 UI 线程逐帧算），不开这个开关整段会被静默跳过
            var slide = new DoubleAnimation
            {
                To = 0,
                Duration = duration,
                BeginTime = delay,
                EasingFunction = ease,
                EnableDependentAnimation = true,
            };

            Storyboard.SetTarget(slide, transform);
            Storyboard.SetTargetProperty(slide, "TranslateY");

            board.Children.Add(fade);
            board.Children.Add(slide);

            // 收尾卸掉动画值：HoldEnd 会让动画值长期压住属性，之后谁再改 Opacity 都不生效。
            // 同时把 RenderTransform 摘掉 —— 留着一个只为动画存在的 CompositeTransform，
            // 等于给命中测试留一个随时可能失效的变换对象。
            board.Completed += (_, _) =>
            {
                _menuEntranceBoards.Remove(board);
                board.Stop();

                // 元素可能已经在重建时脱离子树了：那就什么都别碰。
                if (element.IsLoaded)
                {
                    element.Opacity = 1;
                    element.RenderTransform = null;
                }
            };

            // 保活：Storyboard 不自持引用，没人引用它就会被回收（见字段注释）。
            _menuEntranceBoards.Add(board);
            board.Begin();
        }
    }

    /// <summary>
    /// 停掉全部入场动画并摘掉它们挂在元素上的变换。
    ///
    /// <para>调用点只有两处、都是"元素即将离开子树"之前：重建子菜单清空前、
    /// 以及再次展开前。先停再拆，动画的收尾回调就不会摸到已经脱树的元素。</para>
    /// </summary>
    private void StopChannelMenuAnimations()
    {
        if (_menuEntranceBoards.Count == 0)
        {
            return;
        }

        // Stop() 可能同步触发 Completed，而那个回调会从集合里移除自己 —— 先拍快照。
        foreach (var board in _menuEntranceBoards.ToArray())
        {
            board.Stop();
        }

        _menuEntranceBoards.Clear();
    }

    /// <summary>
    /// 子菜单内容签名。只包含会显示出来的东西（id / 名称 / 提示），
    /// 拿它判断"这次重建是不是白干"。
    /// </summary>
    private static string BuildChannelMenuSignature(IReadOnlyList<(string Id, string Name, string Tooltip)> entries)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var (id, name, tooltip) in entries)
        {
            builder.Append(id).Append('\u001f').Append(name).Append('\u001f').Append(tooltip).Append('\u001e');
        }
        return builder.ToString();
    }

    /// <summary>
    /// 子菜单里该列哪些通道：① 配置里启用中的通道（不跑任务也能点进去手动连画面看）；
    /// ② 本轮**还没收尾**的远程会话（含配置里已删 / 已停用的 —— 还在跑就必须看得见）。
    ///
    /// <para>判定全部交给 <see cref="ChannelMenuPolicy"/>（Models 层纯函数），这里只做取数与映射：
    /// 冒烟能脱离 WinUI 直接跑行为断言，不必靠源码文字锚点盯页面里的 if。</para>
    ///
    /// <para>🔑 ② 以前写的是 <c>Where(s => s.IsRemote)</c>，但 <c>IsRemote</c> 只表示
    /// 「这是远程通道」，跟是否在跑无关；<c>_sessions</c> 又只在「开始执行」时清空，
    /// 于是跑过一轮的旧通道会被永久加回菜单 —— 停用也关不掉（2026-11-09 实测）。
    /// 现在按「未收尾」判定，会话结束后就不再常驻。</para>
    /// </summary>
    private List<(string Id, string Name, string Tooltip)> EnumerateChannelMenuEntries()
    {
        return VM.CaptureChannelMenuEntries();
    }

    private void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_restoringNavigationSelection)
        {
            return;
        }

        if (args.SelectedItem is not NavigationViewItem item || item.Tag is not string tag)
        {
            return;
        }

        // 父项「会话通道」只是展开开关，永远不该成为导航目标。
        // XAML 里已经用 SelectsOnInvoked="False" 让它点不动选中态，这里再兜一道：
        // 万一某条路径仍把父项设成 SelectedItem（旧版本框架 / 代码里直接赋值），
        // 别顺手把 tag="channels" 经 NavigateTo 映射到「多画面」—— 那正是"点父项和点子项一个效果"的成因。
        if (item == ChannelsNavItem)
        {
            SyncNavigationSelection(_currentTag);
            return;
        }

        NavigateTo(tag);
    }

    /// <summary>
    /// 父项（「会话通道」）与叶子项都会触发这里：父项只做展开，**不导航也不改选中态**；
    /// 叶子项才导航（<see cref="NavigateTo"/> 按 tag 去重，SelectionChanged 同时来也不会重复导航）。
    /// </summary>
    private void OnNavigationItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is not NavigationViewItem item || item.Tag is not string tag || tag.Length == 0)
        {
            return;
        }

        // 父项与子项各开各的页会让人以为功能重合 —— 父项点击只展开/收起子菜单，
        // 多画面入口由子项「多画面（全部通道）」独自承担。
        if (item == ChannelsNavItem)
        {
            ToggleChannelMenu();
            return;
        }

        if (string.Equals(tag, _currentTag, StringComparison.Ordinal))
        {
            if (ContentFrame.Content is Views.TasksPage && !_scriptSettingsTransitionActive && TryGetScriptSettingsDraftTasksPage(out var tasksPage))
            {
                _ = LeaveScriptSettingsWithoutNavigationAsync(tasksPage!);
            }

            return;
        }

        NavigateTo(tag);
    }

    /// <summary>通道页面入场动画挂字段保活（Storyboard 不自持引用）。</summary>
    private Storyboard? _channelPageEntranceBoard;

    /// <summary>正在播入场动画的页面；收尾要摘掉它身上动画专用的 RenderTransform。</summary>
    private FrameworkElement? _channelPageEntranceTarget;

    private readonly Yomori.Helpers.ViewMotion _homeEntrance = new();

    private void NavigateTo(string tag, bool animate = true)
    {
        tag = NormalizeNavigationTag(tag);

        if (string.Equals(_currentTag, tag, StringComparison.Ordinal))
        {
            return;
        }

        if (_scriptSettingsTransitionActive)
        {
            RestoreNavigationSelection();
            return;
        }

        if (ContentFrame.Content is Views.TaskWorkspacePage workspace && Views.TaskWorkspacePage.Supports(tag))
        {
            _ = SwitchWorkspaceAsync(workspace, tag);
            return;
        }

        if (TryGetScriptSettingsDraftTasksPage(out var tasksPage))
        {
            _ = NavigateToAfterScriptSettingsAsync(tasksPage!, tag, animate);
            return;
        }

        NavigateToCore(tag, animate);
    }

    private async Task SwitchWorkspaceAsync(Views.TaskWorkspacePage workspace, string tag)
    {
        if (!PersistentHeader) CancelHeaderDrive("页面切换，已停止 Drive。", SkyStopReason.Navigation);
        if (CurrentChannelFlyout?.IsOpen == true) CurrentChannelFlyout.Hide();
        _scriptSettingsTransitionActive = true;
        try
        {
            if (await workspace.SwitchPageAsync(tag) && ReferenceEquals(ContentFrame.Content, workspace))
            {
                _currentTag = tag;
                SyncWallpaperVeilAndRunBar();
                UpdateCurrentChannelButton();
                SyncToolbarContextualButtons();
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("task-workspace.navigate", error);
        }
        finally
        {
            _scriptSettingsTransitionActive = false;
            RestoreNavigationSelection();
        }
    }

    private static string NormalizeNavigationTag(string tag)
    {
        if (string.Equals(tag, "channels", StringComparison.Ordinal))
        {
            tag = MultiViewTag;
        }
        else if (tag.StartsWith("channel:", StringComparison.Ordinal))
        {
            tag = ChannelTagPrefix + tag["channel:".Length..];
        }

        return tag;
    }

    private void NavigateToCore(string tag, bool animate)
    {
        if (!PersistentHeader) CancelHeaderDrive("页面切换，已停止 Drive。", SkyStopReason.Navigation);
        if (CurrentChannelFlyout?.IsOpen == true) CurrentChannelFlyout.Hide();
        var returningHome = ContentFrame.Content is not null and not Views.HomePage;
        _homeEntrance.Stop();
        CancelChannelPageEntrance();
        // 切页前先把离开页面上未失焦的输入与 600ms 去抖改动完整落盘，杜绝切页返回后数据回退
        TryFlushAutoSave();

        string? skydiveChannel = Views.SettingsPage.SkydiveChannelFromRoute(tag);
        if (skydiveChannel != null)
        {
            tag = "settings";
            if (!VM.SkySettings.Enabled)
            {
                Views.SettingsPage.PendingInitialSection = "developer";
                skydiveChannel = null;
            }
        }

        var calendarRuleRoute = tag.StartsWith(Views.DailyOrchestrationPage.RuleRoutePrefix, StringComparison.Ordinal);
        var orchestrationRoute = calendarRuleRoute ||
            tag is "daily-orchestration" or "weekly-orchestration" or "date-orchestration" or "legacy-calendar";
        _currentTag = orchestrationRoute ? "daily-orchestration" : tag;
        Services.TelemetryService.RecordPage(_currentTag);
        SyncWallpaperVeilAndRunBar();
        UpdateCurrentChannelButton();
        if (calendarRuleRoute)
        {
            ContentFrame.Navigate(typeof(Views.DailyOrchestrationPage), tag);
            SyncNavigationSelection(_currentTag);
            if (animate) PlayChannelPageEntrance();
            return;
        }

        // 单条通道页：把通道 id 作为导航参数带过去
        if (tag.StartsWith(ChannelTagPrefix, StringComparison.Ordinal))
        {
            ContentFrame.Navigate(typeof(Views.RdpChannelPage), tag[ChannelTagPrefix.Length..]);
            SyncNavigationSelection(tag);
            if (animate)
            {
                PlayChannelPageEntrance();
            }

            return;
        }

        var isSubpage = !string.Equals(tag, "home", StringComparison.Ordinal);

        switch (tag)
        {
            case "tasks":
                ContentFrame.Navigate(typeof(Views.TasksPage));
                if (ContentFrame.Content is Views.TasksPage tasksPage)
                {
                    tasksPage.SetNarrowLayout(_isNarrowLayout);
                }
                break;
            case "task-library":
                ContentFrame.Navigate(typeof(Views.TaskWorkspacePage), tag);
                break;
            case "daily-orchestration":
            case "legacy-calendar":
                ContentFrame.Navigate(typeof(Views.DailyOrchestrationPage));
                break;
            case "weekly-orchestration":
            case "date-orchestration":
                ContentFrame.Navigate(typeof(Views.DailyOrchestrationPage), tag);
                break;
            case "stats":
                ContentFrame.Navigate(typeof(Views.StatsPage));
                break;
            case "logs":
                ContentFrame.Navigate(typeof(Views.LogsPage));
                break;
            case MultiViewTag:
                ContentFrame.Navigate(typeof(Views.RdpMultiViewPage));
                break;
            case ChannelMgmtTag:
                ContentFrame.Navigate(typeof(Views.ChannelsPage));
                break;
            case "settings":
                ContentFrame.Navigate(typeof(Views.SettingsPage), skydiveChannel);
                break;
            default:
                _currentTag = "home";
                SyncWallpaperVeilAndRunBar();
                if (animate && returningHome)
                {
                    // 已用自定义短淡入，不叠加 Frame 的默认入场。
                    if (ContentFrame.Navigate(typeof(Views.HomePage), null, new SuppressNavigationTransitionInfo()) &&
                        ContentFrame.Content is Views.HomePage home)
                    {
                        _homeEntrance.Show(home);
                    }
                }
                else ContentFrame.Navigate(typeof(Views.HomePage));
                isSubpage = false;
                break;
        }

        SyncNavigationSelection(_currentTag);

        if (animate && isSubpage)
        {
            PlayChannelPageEntrance();
        }
    }

    /// <summary>
    /// 通道相关页面切换后给新页面播入场动画（淡入 + 轻微上移，220ms）。
    /// 写法照 PlayChannelMenuEntrance / SettingsPage 的分类入场动画。
    /// </summary>
    private void PlayChannelPageEntrance()
    {
        CancelChannelPageEntrance();

        if (ContentFrame.Content is not FrameworkElement page)
        {
            return;
        }

        _channelPageEntranceTarget = page;

        // Frame.Navigate 刚返回时新页面可能还没上屏，Storyboard.Begin 拿不到 XamlRoot。
        // 等一次 Loaded 再播；切页时由 CancelChannelPageEntrance 解掉未触发的订阅。
        if (!page.IsLoaded)
        {
            page.Loaded += OnChannelPageEntranceLoaded;
            return;
        }

        StartChannelPageEntrance(page);
    }

    private void OnChannelPageEntranceLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement page)
        {
            page.Loaded -= OnChannelPageEntranceLoaded;
            StartChannelPageEntrance(page);
        }
    }

    /// <summary>真正播动画前复核页面还是当前内容（可能已经又切走了）。</summary>
    private void StartChannelPageEntrance(FrameworkElement page)
    {
        if (!ReferenceEquals(ContentFrame.Content, page) || !Yomori.Helpers.ViewMotion.IsEnabled())
        {
            CancelChannelPageEntrance();
            return;
        }

        var duration = new Duration(TimeSpan.FromMilliseconds(220));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var transform = new CompositeTransform { TranslateY = 12 };
        page.RenderTransform = transform;
        page.Opacity = 0;

        var board = new Storyboard();

        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = duration,
            EasingFunction = ease,
        };
        Storyboard.SetTarget(fade, page);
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
        board.Completed += OnChannelPageEntranceCompleted;

        // 挂字段保活：Storyboard 不自持引用。
        _channelPageEntranceBoard = board;
        _channelPageEntranceTarget = page;
        board.Begin();
    }

    /// <summary>停掉页面入场动画并复原：撤 HoldEnd、摘掉动画专用的 RenderTransform。</summary>
    private void CancelChannelPageEntrance()
    {
        var wasAnimating = _channelPageEntranceBoard is not null;
        if (_channelPageEntranceBoard is Storyboard board)
        {
            board.Completed -= OnChannelPageEntranceCompleted;
            board.Stop();
            _channelPageEntranceBoard = null;
        }

        if (_channelPageEntranceTarget is FrameworkElement page)
        {
            page.Loaded -= OnChannelPageEntranceLoaded;
            if (wasAnimating)
            {
                page.Opacity = 1;
                page.RenderTransform = null;
            }
        }

        _channelPageEntranceTarget = null;
    }

    private void OnChannelPageEntranceCompleted(object? sender, object e) => CancelChannelPageEntrance();

    private void SyncNavigationSelection(string tag)
    {
        var lookupTag = tag.StartsWith(ChannelTagPrefix, StringComparison.Ordinal)
            ? MultiViewTag
            : tag.StartsWith(Views.DailyOrchestrationPage.RuleRoutePrefix, StringComparison.Ordinal) ||
              tag is "weekly-orchestration" or "date-orchestration" or "legacy-calendar"
                ? "daily-orchestration"
                : tag;

        var target = FindNavItemByTag(NavView.MenuItems, lookupTag)
            ?? FindNavItemByTag(NavView.FooterMenuItems, lookupTag);

        if (target is not null && target.Visibility == Visibility.Visible)
        {
            NavView.SelectedItem = target;
        }
    }

    /// <summary>按 tag 找菜单项（含父项的子项 —— 通道项现在挂在「会话通道」下面）。</summary>
    private static NavigationViewItem? FindNavItemByTag(IEnumerable<object> items, string tag)
    {
        foreach (var item in items)
        {
            if (item is not NavigationViewItem nav)
            {
                continue;
            }

            if (nav.Tag is string itemTag && string.Equals(itemTag, tag, StringComparison.Ordinal))
            {
                return nav;
            }

            var nested = FindNavItemByTag(nav.MenuItems, tag);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    // ---------------- 控制栏 ----------------

    private void OnStartClicked(object sender, RoutedEventArgs e)
    {
        if (_headerDrive || VM.CodexSessions.HeaderOwns) return;
        if (_headerStarting || _legacyPageStarting || _stopPending || _scriptSettingsTransitionActive || _exiting || !VM.CanStart) return;
        if (HeaderStartLabel.Text != HeaderStartCaption) { SyncHeaderRunVisibility(); return; }
        _ = StartTodayFromHeaderAsync();
    }

    private void OnPauseClicked(object sender, RoutedEventArgs e) => VM.Pause();

    private void OnResumeClicked(object sender, RoutedEventArgs e) => VM.Resume();

    private void OnStopClicked(object sender, RoutedEventArgs e) => BeginStopPending();

    private async void OnCancelShutdownClicked(object sender, RoutedEventArgs e)
    {
        try { await VM.CancelShutdownAsync(); }
        catch (Exception error) { FailureLog.Write("shutdown.cancel-button", error); }
    }

    private async void OnShutdownPromptRequested(object? sender, int delaySeconds)
    {
        if (_windowSubscriptionsClosed) return;
        if (!DispatcherQueue.HasThreadAccess)
        {
            ReceiveWindowEvent(() => OnShutdownPromptRequested(sender, delaySeconds));
            return;
        }
        try
        {
            // The countdown needs a visible window so the operator can cancel the request.
            RestoreFromTray();
            var dialog = new Views.ShutdownCountdownDialog(delaySeconds) { XamlRoot = Content.XamlRoot };
            if (await Helpers.DialogHelper.ShowAsync(dialog) == ContentDialogResult.Primary)
                await VM.CancelShutdownAsync();
        }
        catch (Exception error)
        {
            FailureLog.Write("shutdown.countdown-dialog", error);
        }
    }

    // ---------------- 快捷键：F8 停止 ----------------

    private DispatcherQueueTimer? _stopTimeoutTimer;
    private bool _stopPending;

    private static bool IsTextEntry(DependencyObject? element) =>
        element is TextBox or ComboBox or NumberBox or PasswordBox or AutoSuggestBox;

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.F8)
        {
            return;
        }

        if (VM.CodexSessions.HeaderOwns || _external != null)
        {
            CancelHeaderDrive("已手动停止 Drive。", SkyStopReason.Emergency);
            e.Handled = true;
            return;
        }

        if (CodexObservationGuard.StopAutomation()) { e.Handled = true; return; }

        // 输入控件里 F8 不拦、不停止。
        if (IsTextEntry(FocusManager.GetFocusedElement() as DependencyObject) || !VM.CanStop)
        {
            return;
        }

        BeginStopPending();
        e.Handled = true;
    }

    private void BeginStopPending()
    {
        if (!VM.CanStop || _stopPending)
        {
            return;
        }

        _stopPending = true;
        StopProgress.Visibility = Visibility.Visible;
        StopIcon.Visibility = Visibility.Collapsed;
        StopButtonText.Text = "停止中…";
        StopButton.IsEnabled = false;

        _stopTimeoutTimer ??= CreateStopTimeoutTimer();
        _stopTimeoutTimer.Stop();
        _stopTimeoutTimer.Start();

        try
        {
            VM.Stop();
        }
        catch (Exception ex)
        {
            FailureLog.Write("main-window.stop-tasks", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            var reason = ex.GetType().Name
                         + (string.IsNullOrWhiteSpace(ex.Message) ? "（无错误消息，详见运行日志）" : ex.Message);
            EndStop($"停止失败：{reason}");
        }
    }

    private DispatcherQueueTimer CreateStopTimeoutTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(3);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            // 只给降级入口，不伪造强制停止能力。
            VM.NotifyStopFallback();
        };
        return timer;
    }

    private void EndStop(string message)
    {
        _stopPending = false;
        _stopTimeoutTimer?.Stop();
        StopProgress.Visibility = Visibility.Collapsed;
        StopIcon.Visibility = Visibility.Visible;
        StopButtonText.Text = "停止执行  F8";
        StopButton.IsEnabled = VM.CanStop;
        VM.NotifyStopNotice(message);
    }

    // ---------------- 双主题与毛玻璃画刷实时同步 ----------------

    private static void SyncSemanticThemePalette(bool dark, int glassLevel)
    {
        var resources = Application.Current?.Resources;
        if (resources is null) return;

        var clampedGlass = Math.Clamp(glassLevel, 0, 100);
        var t = clampedGlass / 100.0;
        var fallbackOnly = clampedGlass <= 0;

        static double Lerp(double a, double b, double ratio) => a + (b - a) * ratio;
        static byte LerpByte(byte a, byte b, double ratio) =>
            (byte)Math.Clamp((int)Math.Round(a + (b - a) * ratio), 0, 255);

        static void ApplyGlassToDict(ResourceDictionary dict, bool isDark, double ratio, bool useFallback)
        {
            static void TuneAcrylic(
                ResourceDictionary d, string key, Color tint, Color fallback,
                double tintOpacity, double lumOpacity, bool forceFallback)
            {
                if (d.TryGetValue(key, out var obj) && obj is AcrylicBrush acrylic)
                {
                    acrylic.TintColor = tint;
                    acrylic.FallbackColor = fallback;
                    acrylic.TintOpacity = Math.Clamp(tintOpacity, 0.0, 1.0);
                    acrylic.TintLuminosityOpacity = Math.Clamp(lumOpacity, 0.0, 1.0);
                    acrylic.AlwaysUseFallback = forceFallback;
                }
            }

            static void TuneSolid(ResourceDictionary d, string key, byte a, byte r, byte g, byte b)
            {
                if (d.TryGetValue(key, out var obj) && obj is SolidColorBrush brush)
                {
                    brush.Color = Color.FromArgb(a, r, g, b);
                }
            }

            if (isDark)
            {
                TuneAcrylic(dict, "YomoriTaskCardGlassBrush",
                    Color.FromArgb(0xFF, 0x16, 0x1D, 0x2E),
                    Color.FromArgb(0xF0, 0x17, 0x1C, 0x28),
                    Lerp(0.86, 0.16, ratio), Lerp(0.84, 0.30, ratio), useFallback);
                TuneAcrylic(dict, "YomoriSurface1TranslucentBrush",
                    Color.FromArgb(0xFF, 0x12, 0x17, 0x23),
                    Color.FromArgb(0xF2, 0x15, 0x19, 0x24),
                    Lerp(0.90, 0.28, ratio), Lerp(0.88, 0.40, ratio), useFallback);
                TuneAcrylic(dict, "YomoriGlassHudBrush",
                    Color.FromArgb(0xFF, 0x0E, 0x13, 0x1E),
                    Color.FromArgb(0xEE, 0x10, 0x15, 0x21),
                    Lerp(0.88, 0.24, ratio), Lerp(0.86, 0.36, ratio), useFallback);
                TuneAcrylic(dict, "YomoriGlassChipBrush",
                    Color.FromArgb(0xFF, 0x11, 0x17, 0x26),
                    Color.FromArgb(0xEA, 0x12, 0x18, 0x26),
                    Lerp(0.86, 0.20, ratio), Lerp(0.84, 0.34, ratio), useFallback);

                var veilAlpha = useFallback ? (byte)0xE6 : LerpByte(0xD6, 0x36, ratio);
                var borderAlpha = useFallback ? (byte)0x20 : LerpByte(0x22, 0x52, ratio);
                var specAlpha = useFallback ? (byte)0x08 : LerpByte(0x16, 0x6A, ratio);
                var trayAlpha = useFallback ? (byte)0x88 : LerpByte(0x52, 0x18, ratio);

                TuneSolid(dict, "YomoriSubpageVeilBrush", veilAlpha, 0x08, 0x0B, 0x12);
                TuneSolid(dict, "YomoriGlassBorderBrush", borderAlpha, 0xFF, 0xFF, 0xFF);
                TuneSolid(dict, "YomoriGlassSpecularBrush", specAlpha, 0xFF, 0xFF, 0xFF);
                TuneSolid(dict, "YomoriGlassTrayBrush", trayAlpha, 0x08, 0x0B, 0x12);
                TuneSolid(dict, "YomoriTaskCardSelectedTintBrush", 0x2E, 0x4F, 0x8C, 0xFF);
            }
            else
            {
                TuneAcrylic(dict, "YomoriTaskCardGlassBrush",
                    Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0xF6, 0xFF, 0xFF, 0xFF),
                    Lerp(0.90, 0.22, ratio), Lerp(0.88, 0.42, ratio), useFallback);
                TuneAcrylic(dict, "YomoriSurface1TranslucentBrush",
                    Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0xF8, 0xFF, 0xFF, 0xFF),
                    Lerp(0.92, 0.34, ratio), Lerp(0.90, 0.48, ratio), useFallback);
                TuneAcrylic(dict, "YomoriGlassHudBrush",
                    Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0xF6, 0xFF, 0xFF, 0xFF),
                    Lerp(0.90, 0.30, ratio), Lerp(0.88, 0.46, ratio), useFallback);
                TuneAcrylic(dict, "YomoriGlassChipBrush",
                    Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF),
                    Lerp(0.88, 0.26, ratio), Lerp(0.86, 0.42, ratio), useFallback);

                var veilAlpha = useFallback ? (byte)0xEC : LerpByte(0xE0, 0x42, ratio);
                var borderAlpha = useFallback ? (byte)0x1A : LerpByte(0x1C, 0x38, ratio);
                var specAlpha = useFallback ? (byte)0x30 : LerpByte(0x48, 0xB8, ratio);
                var trayAlpha = useFallback ? (byte)0x98 : LerpByte(0x64, 0x28, ratio);

                TuneSolid(dict, "YomoriSubpageVeilBrush", veilAlpha, 0xF3, 0xF7, 0xFC);
                TuneSolid(dict, "YomoriGlassBorderBrush", borderAlpha, 0x0F, 0x17, 0x2A);
                TuneSolid(dict, "YomoriGlassSpecularBrush", specAlpha, 0xFF, 0xFF, 0xFF);
                TuneSolid(dict, "YomoriGlassTrayBrush", trayAlpha, 0xFF, 0xFF, 0xFF);
                TuneSolid(dict, "YomoriTaskCardSelectedTintBrush", 0x1F, 0x25, 0x63, 0xEB);
            }
        }

        // 同步更新 MergedDictionaries 内的 Dark/Light 主题字典与顶层动态字典，确保 ThemeResource 实时响应
        ApplyGlassToDict(resources, dark, t, fallbackOnly);
        foreach (var md in resources.MergedDictionaries)
        {
            ApplyGlassToDict(md, dark, t, fallbackOnly);
            if (md.ThemeDictionaries.TryGetValue("Dark", out var darkObj) && darkObj is ResourceDictionary darkDict)
            {
                ApplyGlassToDict(darkDict, isDark: true, t, fallbackOnly);
            }
            if (md.ThemeDictionaries.TryGetValue("Light", out var lightObj) && lightObj is ResourceDictionary lightDict)
            {
                ApplyGlassToDict(lightDict, isDark: false, t, fallbackOnly);
            }
        }

        static void SetBrush(ResourceDictionary dict, string key, byte a, byte r, byte g, byte b)
        {
            if (dict.TryGetValue(key, out var item) && item is SolidColorBrush brush)
            {
                brush.Color = Color.FromArgb(a, r, g, b);
            }
        }

        if (dark)
        {
            SetBrush(resources, "YomoriWindowBrush", 0xFF, 0x0B, 0x0E, 0x14);
            SetBrush(resources, "YomoriNavBrush", 0x3D, 0x09, 0x0C, 0x12);
            SetBrush(resources, "YomoriPageBrush", 0x00, 0x00, 0x00, 0x00);
            SetBrush(resources, "YomoriSurface1Brush", 0xFF, 0x16, 0x1A, 0x24);
            SetBrush(resources, "YomoriSurface2Brush", 0xCC, 0x1D, 0x23, 0x31);
            SetBrush(resources, "YomoriSurface3Brush", 0xD9, 0x27, 0x2F, 0x40);
            SetBrush(resources, "YomoriSemanticBorderBrush", 0x24, 0xFF, 0xFF, 0xFF);
            SetBrush(resources, "YomoriSubtleDividerBrush", 0x16, 0xFF, 0xFF, 0xFF);
            SetBrush(resources, "YomoriAccentTintBrush", 0x22, 0x4F, 0x8C, 0xFF);
            SetBrush(resources, "YomoriSuccessTintBrush", 0x20, 0x34, 0xD3, 0x99);
            SetBrush(resources, "YomoriWarningTintBrush", 0x20, 0xFB, 0xBF, 0x24);
            SetBrush(resources, "YomoriPurpleTintBrush", 0x22, 0xA7, 0x8B, 0xFA);
            SetBrush(resources, "YomoriPurpleAccentBrush", 0xFF, 0xA7, 0x8B, 0xFA);
            SetBrush(resources, "YomoriTextPrimaryBrush", 0xFF, 0xF8, 0xFA, 0xFC);
            SetBrush(resources, "YomoriTextSecondaryBrush", 0xFF, 0x9A, 0xA3, 0xB5);
            SetBrush(resources, "YomoriTextTertiaryBrush", 0xFF, 0x69, 0x72, 0x85);
            SetBrush(resources, "YomoriTextIdleBrush", 0xFF, 0x84, 0x8D, 0x9F);
            SetBrush(resources, "YomoriIdleDecorBrush", 0xFF, 0x64, 0x6D, 0x80);
            SetBrush(resources, "YomoriUiAccentBrush", 0xFF, 0x4F, 0x8C, 0xFF);
            SetBrush(resources, "YomoriSuccessBrush", 0xFF, 0x34, 0xD3, 0x99);
            SetBrush(resources, "YomoriStatusConnectedBrush", 0xFF, 0x34, 0xD3, 0x99);
            SetBrush(resources, "YomoriWarningBrush", 0xFF, 0xFB, 0xBF, 0x24);
            SetBrush(resources, "YomoriStatusBusyBrush", 0xFF, 0xFB, 0xBF, 0x24);
            SetBrush(resources, "YomoriDangerSemanticBrush", 0xFF, 0xF8, 0x71, 0x71);
        }
        else
        {
            SetBrush(resources, "YomoriWindowBrush", 0xFF, 0xF4, 0xF7, 0xFC);
            SetBrush(resources, "YomoriNavBrush", 0x66, 0xF1, 0xF5, 0xFB);
            SetBrush(resources, "YomoriPageBrush", 0x00, 0xFF, 0xFF, 0xFF);
            SetBrush(resources, "YomoriSurface1Brush", 0xFF, 0xFF, 0xFF, 0xFF);
            SetBrush(resources, "YomoriSurface2Brush", 0xD9, 0xEF, 0xF4, 0xFB);
            SetBrush(resources, "YomoriSurface3Brush", 0xE6, 0xE2, 0xEA, 0xF5);
            SetBrush(resources, "YomoriSemanticBorderBrush", 0x1A, 0x0F, 0x17, 0x2A);
            SetBrush(resources, "YomoriSubtleDividerBrush", 0x12, 0x0F, 0x17, 0x2A);
            SetBrush(resources, "YomoriAccentTintBrush", 0x14, 0x25, 0x63, 0xEB);
            SetBrush(resources, "YomoriSuccessTintBrush", 0x14, 0x05, 0x96, 0x69);
            SetBrush(resources, "YomoriWarningTintBrush", 0x16, 0xD9, 0x77, 0x06);
            SetBrush(resources, "YomoriPurpleTintBrush", 0x14, 0x7C, 0x3A, 0xED);
            SetBrush(resources, "YomoriPurpleAccentBrush", 0xFF, 0x7C, 0x3A, 0xED);
            SetBrush(resources, "YomoriTextPrimaryBrush", 0xFF, 0x0F, 0x17, 0x2A);
            SetBrush(resources, "YomoriTextSecondaryBrush", 0xFF, 0x47, 0x55, 0x69);
            SetBrush(resources, "YomoriTextTertiaryBrush", 0xFF, 0x64, 0x74, 0x8B);
            SetBrush(resources, "YomoriTextIdleBrush", 0xFF, 0x64, 0x74, 0x8B);
            SetBrush(resources, "YomoriIdleDecorBrush", 0xFF, 0x94, 0xA3, 0xB8);
            SetBrush(resources, "YomoriUiAccentBrush", 0xFF, 0x25, 0x63, 0xEB);
            SetBrush(resources, "YomoriSuccessBrush", 0xFF, 0x05, 0x96, 0x69);
            SetBrush(resources, "YomoriStatusConnectedBrush", 0xFF, 0x05, 0x96, 0x69);
            SetBrush(resources, "YomoriWarningBrush", 0xFF, 0xD9, 0x77, 0x06);
            SetBrush(resources, "YomoriStatusBusyBrush", 0xFF, 0xD9, 0x77, 0x06);
            SetBrush(resources, "YomoriDangerSemanticBrush", 0xFF, 0xDC, 0x26, 0x26);
        }
    }

    private void SyncToolbarContextualButtons()
    {
        var running = VM.IsRunning;
        var localAction = VM.GetChannelRunControls(TaskScopePlanner.LocalScopeId).Action;
        var isPaused = running && localAction == ChannelRunAction.Resume;
        PauseButton.Visibility = running && localAction == ChannelRunAction.Pause ? Visibility.Visible : Visibility.Collapsed;
        ResumeButton.Visibility = isPaused ? Visibility.Visible : Visibility.Collapsed;
        StopButton.Visibility = running || VM.CanStop ? Visibility.Visible : Visibility.Collapsed;
        CancelShutdownButton.Visibility = VM.SettingsSnapshot.ShutdownAfterDone ? Visibility.Visible : Visibility.Collapsed;

        SyncHeaderRunVisibility();
        UpdateCurrentChannelButton();
    }

    /// <summary>P1-A：任务页失败 InfoBar 的「展开状态栏」动作（仅用户点击路径）。</summary>
    public bool IsSideStatusCollapsed => _sideStatusCollapsed;

    public void ExpandSideStatus() => SetSideStatusCollapsed(false, persist: true);

    public void RetryStop() => BeginStopPending();
}
