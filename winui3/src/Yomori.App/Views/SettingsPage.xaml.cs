// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Configuration;
using MaintenanceAction = Yomori.UseCases.Configuration.SettingsMaintenanceCommands.MaintenanceAction;
using MaintenanceLease = Yomori.UseCases.Configuration.SettingsMaintenanceCommands.MaintenanceLease;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class SettingsPage : Page
{
    private bool _syncing;
    private bool _syncingGeneralBooleanSettings;
    private bool _syncingSpecialSettings;
    private readonly SpecialSettingSnapshot?[] _specialDisplayed = new SpecialSettingSnapshot?[Enum.GetValues<SpecialSettingKey>().Length];
    private readonly int[] _generalBooleanPendingCommands = new int[Enum.GetValues<SettingKey>().Length];
    private readonly bool[] _generalBooleanPendingValues = new bool[Enum.GetValues<SettingKey>().Length];
    private readonly SettingsReadOnlySnapshot?[] _generalBooleanDisplayed = new SettingsReadOnlySnapshot?[Enum.GetValues<SettingKey>().Length];
    private CancellationTokenSource? _themeHintCts;
    private DispatcherQueueTimer? _saveStatusTimer;

    /// <summary>上一次「检查更新」的结果，用来决定「前往下载」按钮指哪儿。</summary>
    private GitHubRelease? _latestRelease;
    private AppNotification? _latestUpdateNotification;

    /// <summary>最近一次 RDP 解锁只读检测的结果；「查看诊断」按它出文本，不再重新跑一遍检测。</summary>
    private RdpUnlockSnapshot? _rdpSnapshot;

    /// <summary>上一次修改操作的完整报告（含逐步现场）。「查看诊断」优先把它带出来。</summary>
    private string _rdpLastReport = "";

    /// <summary>
    /// 只读检测是否正在进行。互斥有两层意义：按钮连点不会叠起两次检测；
    /// 以及「移动中」的结果不乱序盖掉上一份（检测本身是毫秒级，但服务状态的读取是 Win32 调用）。
    /// </summary>
    private bool _rdpDetecting;

    /// <summary>
    /// 是否正在跑修改操作（解锁 / 还原）。与 <see cref="_rdpDetecting"/> 分开记，
    /// 因为两者不能互相覆盖：检测可以单独跑，修改期间检测只在流程内部做。
    /// </summary>
    private bool _rdpBusy;

    /// <summary>页面是否已经卸载。卸载之后不能再往控件上写（会摸到失效元素）。</summary>
    private bool _unloaded;
    private long _loadGeneration;

    /// <summary>外部日志占用统计的请求序号。连改「最多保留」时只让最后一次结果落地。</summary>
    private int _externalLogUsageSeq;

    /// <summary>GitHub 令牌状态刷新的请求序号。清除 / 保存后紧跟重读时不能让旧结果盖回来。</summary>
    private int _tokenStateSeq;
    private int _tokenActionSeq;
    private bool _syncingClientMode;

    /// <summary>
    /// 首次 Loaded 才自动检测。
    /// 为什么不用构造函数：构造函数里控件树还没挂到窗口上，检测结果返回时若页面尚未 Loaded，
    /// 写入的内容会被后续的布局重建覆盖掉。为什么只认第一次：改主题会让根元素的
    /// RequestedTheme 变化、内容树重建，Loaded 会再来一次 —— 那时重跑检测纯属浪费。
    /// </summary>
    private bool _rdpAutoDetectDone;

    /// <summary>通道预检下拉正在程序性同步选中项，避免 SelectionChanged 回写造成循环。</summary>
    private bool _syncingReadinessChannel;

    /// <summary>预检结果只在本页首次加载时刷一次（改主题会让 Loaded 重来）。</summary>
    private bool _readinessRefreshed;

    // ---------------- 分类导航（2026-11-14 重构） ----------------

    /// <summary>分类键。与 XAML 里 Section_&lt;key&gt; 面板、导航项 Tag 一一对应。</summary>
    private static readonly string[] SectionKeys =
    {
        "general", "appearance", "connection", "skydive", "notifications", "environment",
        "updates", "data", "developer", "about",
    };

    /// <summary>外部跳转指定首次进入时展开的分类（例如 "appearance"）。</summary>
    public static string? PendingInitialSection { get; set; }

    /// <summary>当前显示的分类。主题切换会重建内容树、Loaded 再来一次，靠它把分类补回去。</summary>
    private string _currentSection = SectionKeys[0];

    /// <summary>InitializeComponent 期间 ListView 的初始化 SelectionChanged 不算用户操作。</summary>
    private bool _sectionsReady;

    /// <summary>ShowSection 同步导航选中态时，挡住 SelectionChanged 回灌造成递归。</summary>
    private bool _syncingSection;

    /// <summary>
    /// 分类入场动画必须挂字段保活。Storyboard 不自持引用，Begin() 返回后没人引用
    /// 就会被 GC，动画静默不播（MainWindow 的菜单入场动画踩过同一个坑）。
    /// </summary>
    private Storyboard? _sectionEntranceBoard;

    /// <summary>正在播入场动画的分类面板。收尾要摘掉它身上动画专用的 RenderTransform。</summary>
    private FrameworkElement? _sectionEntrancePanel;

    /// <summary>
    /// 用户点左侧分类：只切 Visibility，不重建任何集合。
    /// 动态 Clear() 再 Add 会撞上树进入期的 stowed exception。
    /// </summary>
    private void OnSectionNavSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_sectionsReady || _syncingSection || _unloaded)
        {
            return;
        }

        if (e.AddedItems.Count > 0
            && e.AddedItems[0] is ListViewItem item
            && item.Tag is string key)
        {
            ShowSection(key);
        }
    }

    /// <summary>
    /// 切到指定分类：显示对应面板、更新页眉、同步导航选中态、滚动回顶部，
    /// 并给新面板播一段入场动画。
    /// </summary>
    /// <param name="animate">是否播放入场动画；需要精确测量坐标时传 false，
    /// 位移会让 TransformToVisual 量到的坐标偏十几像素。</param>
    private void ShowSection(string key, bool resetScroll = true, bool animate = true)
    {
        if (key is "skydive" or "skydrive") key = SkyConfig.Enabled ? "skydive" : "developer";
        if (Array.IndexOf(SectionKeys, key) < 0 || _unloaded)
        {
            return;
        }

        if (key != _currentSection) EndNumberEdit();
        // 连点分类时先收掉上一次动画，不能让两个 Storyboard 同时压着同一批属性。
        CancelSectionAnimation();

        if (_currentSection == "skydive" && key != _currentSection) LeaveSkydive();
        _currentSection = key;

        FrameworkElement? entering = null;

        // 一律用 FindName 取控件：主题切换会重建内容树，生成字段可能指向失效元素。
        _syncingSection = true;
        try
        {
            foreach (var k in SectionKeys)
            {
                if (FindName("Section_" + k) is FrameworkElement panel)
                {
                    var visible = k == key;
                    panel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                    if (visible)
                    {
                        entering = panel;
                    }
                }
            }

            if (FindName("SectionTitle") is TextBlock title)
            {
                title.Text = SectionTitleOf(key);
            }

            if (FindName("SectionSubtitle") is TextBlock subtitle)
            {
                subtitle.Text = SectionSubtitleOf(key);
            }

            if (FindName("SectionNav") is ListView nav)
            {
                foreach (var navItem in nav.Items)
                {
                    if (navItem is ListViewItem li && li.Tag is string tag && tag == key)
                    {
                        nav.SelectedItem = li;
                        break;
                    }
                }
            }
        }
        finally
        {
            _syncingSection = false;
        }

        if (resetScroll && FindName("SettingsScroll") is ScrollViewer scroll)
        {
            scroll.ChangeView(null, 0, null, true);
        }
        if (key == "skydive" && IsLoaded) EnterSkydive();

        if (animate && entering is not null)
        {
            StartSectionEntranceAnimation(entering);
        }
    }

    /// <summary>
    /// 停掉入场动画并复原状态。打断了要调，自然播完了也要调。
    /// HoldEnd 会长期压住 Opacity / TranslateY，不 Stop 掉之后谁再改都不生效。
    /// </summary>
    private void CancelSectionAnimation()
    {
        if (_sectionEntranceBoard is Storyboard board)
        {
            board.Completed -= OnSectionEntranceCompleted;
            board.Stop();
            _sectionEntranceBoard = null;
        }

        if (_sectionEntrancePanel is FrameworkElement panel && panel.IsLoaded)
        {
            panel.Opacity = 1;
            // 铁律：动画专用的变换必须摘掉。留着的话命中测试算局部变换时
            // 会摸到失效对象（GetLocalTransform 崩溃，2026-10-27 两次同签名）。
            panel.RenderTransform = null;
        }

        _sectionEntrancePanel = null;
    }

    /// <summary>
    /// 新分类入场：淡入 + 轻微上移，220ms。写法照 MainWindow 的菜单入场动画
    /// （CompositeTransform.TranslateY 是依赖动画，必须 EnableDependentAnimation）。
    /// </summary>
    private void StartSectionEntranceAnimation(FrameworkElement panel)
    {
        var duration = new Duration(TimeSpan.FromMilliseconds(220));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var transform = new CompositeTransform { TranslateY = 12 };
        panel.RenderTransform = transform;
        panel.Opacity = 0;

        var board = new Storyboard();

        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = duration,
            EasingFunction = ease,
        };
        Storyboard.SetTarget(fade, panel);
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
        board.Completed += OnSectionEntranceCompleted;

        // 挂字段保活：Storyboard 不自持引用。
        _sectionEntranceBoard = board;
        _sectionEntrancePanel = panel;
        board.Begin();
    }

    private void OnSectionEntranceCompleted(object? sender, object e) => CancelSectionAnimation();

    private static string SectionTitleOf(string key) => key switch
    {
        "general" => "常规",
        "appearance" => "外观与壁纸",
        "connection" => "连接与显示",
        "skydive" => "Skydive",
        "notifications" => "通知",
        "environment" => "环境检查",
        "updates" => "更新",
        "data" => "数据与日志",
        "developer" => "开发者",
        "about" => "关于",
        _ => "全局设置",
    };

    private static string SectionSubtitleOf(string key) => key switch
    {
        "general" => "程序启动、收尾与窗口常驻相关的常用设置。",
        "appearance" => "界面明暗主题、卡片亚克力毛玻璃浓度与全局背景壁纸。",
        "connection" => "远程桌面的连接方式、画面解码与会话行为；改动大多在下次连接生效。",
        "skydive" => "一个 ChatGPT 账号，多份窗口配置，每次只共享一个窗口。",
        "notifications" => "任务与通道跑完时，本机主控端弹出的通知。",
        "environment" => "连接前的通道预检，以及本机多账户远程桌面（RDP）的只读检测与解锁。",
        "updates" => "版本信息、更新渠道、启动检查方式与下载代理。",
        "data" => "配置文件的导入导出、外部脚本日志归档与常用目录。",
        "developer" => "诊断开关与 GitHub 访问令牌。",
        "about" => "关于 Yomori 与开源许可。",
        _ => string.Empty,
    };

    public SettingsPage()
    {
        InitializeComponent();

        // 离开页面就别再往回写提示控件了
        Unloaded += (_, __) =>
        {
            _unloaded = true;
            _loadGeneration++;
            ResetExtensionPreflightOnUnload();
            ResetRdpBackendSelection();
            Array.Clear(_generalBooleanPendingCommands);
            Array.Clear(_generalBooleanDisplayed);
            Array.Clear(_specialDisplayed);
            ResetStartupPreference();
            _saveStatusTimer?.Stop();
            _saveStatusTimer = null;
            LeaveSkydive();
            // 页面卸载后不能再往控件上写：动画回调里会碰 Opacity / RenderTransform。
            CancelSectionAnimation();
            _themeHintCts?.Cancel();
            // 单例 VM：页面切换时解绑，别把本页的控件留在订阅链上
            VM.PropertyChanged -= OnReadinessPropertyChanged;
            VM.SpecialSettingsChanged -= OnSpecialSettingsChanged;
            VM.McpDisplayPreferencesChanged -= OnMcpDisplayPreferencesChanged;
            GlassEffectSettings.LevelChanged -= SyncCardGlassFromExternal;
            ScriptAdaptationUpdates.Changed -= OnScriptAdaptationChanged;
            SettingsMaintenanceCommands.BusyChanged -= OnMaintenanceBusyChanged;
            if (_latestUpdateNotification is { } update)
            {
                update.PropertyChanged -= OnUpdateNotificationChanged;
            }
        };
        Loaded += async (_, _) =>
        {
            var queue = DispatcherQueue;
            var generation = ++_loadGeneration;
            ResetRdpBackendSelection();
            Array.Clear(_generalBooleanPendingCommands);
            Array.Clear(_generalBooleanDisplayed);
            Array.Clear(_specialDisplayed);
            ResetStartupPreference();
            _unloaded = false;
            VM.PropertyChanged -= OnReadinessPropertyChanged;
            VM.PropertyChanged += OnReadinessPropertyChanged;
            VM.SpecialSettingsChanged -= OnSpecialSettingsChanged;
            VM.SpecialSettingsChanged += OnSpecialSettingsChanged;
            VM.McpDisplayPreferencesChanged -= OnMcpDisplayPreferencesChanged;
            VM.McpDisplayPreferencesChanged += OnMcpDisplayPreferencesChanged;
            GlassEffectSettings.LevelChanged -= SyncCardGlassFromExternal;
            GlassEffectSettings.LevelChanged += SyncCardGlassFromExternal;
            ScriptAdaptationUpdates.Changed -= OnScriptAdaptationChanged;
            ScriptAdaptationUpdates.Changed += OnScriptAdaptationChanged;
            SettingsMaintenanceCommands.BusyChanged -= OnMaintenanceBusyChanged;
            SettingsMaintenanceCommands.BusyChanged += OnMaintenanceBusyChanged;
            SetUpdateNotification(_latestUpdateNotification);
            SyncSettingsSnapshot();
            SyncSpecialSettings();
            // 测试版构建在 OnLaunched 里自动拉起采集；等它结束再同步开关，显示才不会骗人。
            if (SettingsMaintenanceCommands.WatchdogStartup is { } startup)
            {
                try { await startup; }
                catch (Exception error) { FailureLog.Write("settings.watchdog-startup", error); }
            }
            RunOnUi(queue, () =>
            {
                if (_unloaded) return;
                if (generation != _loadGeneration) return;
                SyncWatchdogSnapshotStatus();
            });
        };

        InitializeNumberFields();
        Loaded += OnPageLoaded;
        InitializeSkydive();

        // 2026-11-12：执行与通知 / 通道预检从通道管理页迁入。
        // 两个下拉的 ItemsSource 必须早于 SelectedValue 生效（x:Bind 求值顺序坑），
        // 所以在构造函数里显式赋值；Loaded 再补一次选中值。
        RenderBackendCombo.ItemsSource = RenderBackends.Items;
        SyncRenderBackendSelection();
        DecodeBackendCombo.ItemsSource = DecodeBackends.Items;
        SyncDecodeBackendSelection();
        ClientModeCombo.ItemsSource = VM.ClientModeItems;
        SyncClientModeSelection();

        // 预检的通道下拉完全在代码里管：绑 TwoWay 会在列表还是空的时候把
        // SelectedItem 的赋值丢掉，甚至把 null 回写进 VM.SelectedChannel。
        ReadinessChannelCombo.ItemsSource = VM.Channels;
        SyncReadinessChannelSelection();

        Loaded += OnReadinessSectionLoaded;

        _syncing = true;
        try
        {
            CardGlassSlider.Value = GlassEffectSettings.Level;
            CardGlassValueText.Text = GlassEffectSettings.FormatBadge(GlassEffectSettings.Level);
            SyncMcpControlsUnsafe();

            var snapshot = VM.CaptureSettingsUiSnapshot();
            var theme = snapshot.Theme;
            var index = 0;
            var found = 0;
            foreach (var item in AppConfig.ThemeItems)
            {
                if (item.Key == theme)
                {
                    found = index;
                    break;
                }

                index++;
            }

            ThemeBox.SelectedIndex = found;

            BackdropBox.SelectedIndex = IndexOfItem(
                WindowBackdrops.Items, WindowBackdrops.Normalize(snapshot.Backdrop));
            BackdropOpacitySlider.Value = WindowBackdrops.NormalizeOpacity(snapshot.BackdropOpacity);
            UpdateBackdropUi();

            UpdateChannelBox.SelectedIndex = IndexOfUpdateChannel(snapshot.UpdateChannel);
            CloseActionBox.SelectedIndex = IndexOfCloseAction(snapshot.CloseAction);

            // 启动检查方式 / 下载代理：同样在 _syncing 里摆初值，别让 SelectionChanged 把
            // "读配置"当成"用户改设置"而反复写盘。
            UpdateCheckModeBox.SelectedIndex = IndexOfItem(
                UpdateCheckModes.Items, UpdateCheckModes.Normalize(snapshot.UpdateCheckMode));
            UpdateProxyModeBox.SelectedIndex = IndexOfItem(
                UpdateProxyModes.Items, UpdateProxyModes.Normalize(snapshot.UpdateProxyMode));
            UpdateProxyUrlBox.Text = snapshot.UpdateProxyUrl;
            ApplyProxyMode(snapshot.UpdateProxyMode, DescribeStoredProxy(snapshot.UpdateProxyUrl));
        }
        finally
        {
            _syncing = false;
        }

        RefreshVersionText();
        RefreshMirrorChyanCdkState();
        RefreshExternalLogSection();
        RefreshTaskLogModelSettings();

        // 分类导航初始化完毕，此后 SelectionChanged 才算用户操作。
        // XAML 里第一项带 IsSelected="True"，构造期间那次回调要挡掉。
        SyncSkydiveNav();
        _sectionsReady = true;

        if (!string.IsNullOrWhiteSpace(PendingInitialSection))
        {
            var initial = PendingInitialSection!;
            PendingInitialSection = null;
            ShowSection(initial, resetScroll: true, animate: false);
        }
    }

    private bool IsCurrentLoad(long generation) =>
        !_unloaded && generation == _loadGeneration;

    /// <summary>
    /// 重新进入设置页时把非模板绑定的控件拉回当前配置快照，避免沿用旧页面
    /// 或上一次加载时留下的显示值。所有写入都在 _syncing 内完成，不触发保存。
    /// </summary>
    private void SyncSettingsSnapshot()
    {
        var snapshot = VM.CaptureSettingsUiSnapshot();
        var wasSyncing = _syncing;
        _syncing = true;
        try
        {
            SyncMcpControlsUnsafe();
            ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot);
            SyncStartupPreference();
            ChannelPasswordPolicySwitch.IsEnabled = true;
            SyncMaintenanceBusyControls();
            SyncClientModeSelection();
            SyncRenderBackendSelection();
            SyncDecodeBackendSelection();
            SyncReadinessChannelSelection();

            var theme = snapshot.Theme;
            var index = 0;
            var found = 0;
            foreach (var item in AppConfig.ThemeItems)
            {
                if (item.Key == theme)
                {
                    found = index;
                    break;
                }
                index++;
            }
            ThemeBox.SelectedIndex = found;
            BackdropBox.SelectedIndex = IndexOfItem(
                WindowBackdrops.Items, WindowBackdrops.Normalize(snapshot.Backdrop));
            BackdropOpacitySlider.Value = WindowBackdrops.NormalizeOpacity(snapshot.BackdropOpacity);
            UpdateBackdropUi();

            UpdateChannelBox.SelectedIndex = IndexOfUpdateChannel(snapshot.UpdateChannel);
            CloseActionBox.SelectedIndex = IndexOfCloseAction(snapshot.CloseAction);
            UpdateCheckModeBox.SelectedIndex = IndexOfItem(
                UpdateCheckModes.Items, UpdateCheckModes.Normalize(snapshot.UpdateCheckMode));
            UpdateProxyModeBox.SelectedIndex = IndexOfItem(
                UpdateProxyModes.Items, UpdateProxyModes.Normalize(snapshot.UpdateProxyMode));
            UpdateProxyUrlBox.Text = snapshot.UpdateProxyUrl;
            ApplyProxyMode(snapshot.UpdateProxyMode, DescribeStoredProxy(snapshot.UpdateProxyUrl));

            CardGlassSlider.Value = GlassEffectSettings.Level;
            CardGlassValueText.Text = GlassEffectSettings.FormatBadge(GlassEffectSettings.Level);
        }
        finally
        {
            _syncing = wasSyncing;
        }

        RefreshScriptAdaptationStatus();
        RefreshExternalLogSection();
        RefreshTaskLogModelSettings();
        SyncExtensionPreflightView();
    }

    private static SettingKey? GeneralBooleanSettingKeyFor(ToggleSwitch toggle) => toggle.Name switch
    {
        "LegacyAutoStartSwitch" => SettingKey.AutoStartTasks,
        "ShutdownAfterDoneSwitch" => SettingKey.ShutdownAfterDone,
        "AutoExitAfterDoneSwitch" => SettingKey.AutoExitAfterDone,
        "EnableTimeoutScreenshotSwitch" => SettingKey.EnableTimeoutScreenshot,
        "EnableLogErrorScreenshotSwitch" => SettingKey.EnableLogErrorScreenshot,
        "TrimWorkingSetOnIdleSwitch" => SettingKey.TrimWorkingSetOnIdle,
        "NotifyOnTaskDoneSwitch" => SettingKey.NotifyOnTaskDone,
        "NotifyOnChannelDoneSwitch" => SettingKey.NotifyOnChannelDone,
        "NotifyOnAllDoneSwitch" => SettingKey.NotifyOnAllDone,
        "NotifyLocalTaskDoneSwitch" => SettingKey.NotifyLocalTaskDone,
        "RdpAudioEnabledSwitch" => SettingKey.AudioEnabled,
        "RdpGfxEnabledSwitch" => SettingKey.GfxEnabled,
        _ => null,
    };

    private static bool ReadGeneralBooleanSetting(SettingsReadOnlySnapshot snapshot, SettingKey key) => key switch
    {
        SettingKey.AutoStartTasks => snapshot.AutoStartTasks,
        SettingKey.ShutdownAfterDone => snapshot.ShutdownAfterDone,
        SettingKey.AutoExitAfterDone => snapshot.AutoExitAfterDone,
        SettingKey.EnableTimeoutScreenshot => snapshot.EnableTimeoutScreenshot,
        SettingKey.EnableLogErrorScreenshot => snapshot.EnableLogErrorScreenshot,
        SettingKey.TrimWorkingSetOnIdle => snapshot.TrimWorkingSetOnIdle,
        SettingKey.NotifyOnTaskDone => snapshot.NotifyOnTaskDone,
        SettingKey.NotifyOnChannelDone => snapshot.NotifyOnChannelDone,
        SettingKey.NotifyOnAllDone => snapshot.NotifyOnAllDone,
        SettingKey.NotifyLocalTaskDone => snapshot.NotifyLocalTaskDone,
        SettingKey.AudioEnabled => snapshot.AudioEnabled,
        SettingKey.GfxEnabled => snapshot.GfxEnabled,
        _ => false,
    };

    private static long ReadGeneralBooleanSettingRevision(SettingsReadOnlySnapshot snapshot, SettingKey key) => key switch
    {
        SettingKey.AutoStartTasks => snapshot.AutoStartTasksRevision,
        SettingKey.ShutdownAfterDone => snapshot.ShutdownAfterDoneRevision,
        SettingKey.AutoExitAfterDone => snapshot.AutoExitAfterDoneRevision,
        SettingKey.EnableTimeoutScreenshot => snapshot.EnableTimeoutScreenshotRevision,
        SettingKey.EnableLogErrorScreenshot => snapshot.EnableLogErrorScreenshotRevision,
        SettingKey.TrimWorkingSetOnIdle => snapshot.TrimWorkingSetOnIdleRevision,
        SettingKey.NotifyOnTaskDone => snapshot.NotifyOnTaskDoneRevision,
        SettingKey.NotifyOnChannelDone => snapshot.NotifyOnChannelDoneRevision,
        SettingKey.NotifyOnAllDone => snapshot.NotifyOnAllDoneRevision,
        SettingKey.NotifyLocalTaskDone => snapshot.NotifyLocalTaskDoneRevision,
        SettingKey.AudioEnabled => snapshot.AudioEnabledRevision,
        SettingKey.GfxEnabled => snapshot.GfxEnabledRevision,
        _ => 0,
    };

    private ToggleSwitch? GeneralBooleanSettingToggle(SettingKey key) => key switch
    {
        SettingKey.AutoStartTasks => LegacyAutoStartSwitch,
        SettingKey.ShutdownAfterDone => ShutdownAfterDoneSwitch,
        SettingKey.AutoExitAfterDone => AutoExitAfterDoneSwitch,
        SettingKey.EnableTimeoutScreenshot => EnableTimeoutScreenshotSwitch,
        SettingKey.EnableLogErrorScreenshot => EnableLogErrorScreenshotSwitch,
        SettingKey.TrimWorkingSetOnIdle => TrimWorkingSetOnIdleSwitch,
        SettingKey.NotifyOnTaskDone => NotifyOnTaskDoneSwitch,
        SettingKey.NotifyOnChannelDone => NotifyOnChannelDoneSwitch,
        SettingKey.NotifyOnAllDone => NotifyOnAllDoneSwitch,
        SettingKey.NotifyLocalTaskDone => NotifyLocalTaskDoneSwitch,
        SettingKey.AudioEnabled => RdpAudioEnabledSwitch,
        SettingKey.GfxEnabled => RdpGfxEnabledSwitch,
        _ => null,
    };

    private void ApplyGeneralBooleanSettingToggle(ToggleSwitch toggle, bool value)
    {
        var wasSyncing = _syncingGeneralBooleanSettings;
        _syncingGeneralBooleanSettings = true;
        try
        {
            toggle.IsOn = value;
        }
        finally
        {
            _syncingGeneralBooleanSettings = wasSyncing;
        }
    }

    private void ApplyGeneralBooleanSettings(
        SettingsReadOnlySnapshot snapshot,
        bool skipPendingCommands = false)
    {
        LegacyAutoStartSwitch.IsEnabled = !Preferences.CalendarModeActive;
        foreach (SettingKey key in Enum.GetValues<SettingKey>())
        {
            if (skipPendingCommands && _generalBooleanPendingCommands[(int)key] > 0)
            {
                continue;
            }

            if (GeneralBooleanSettingToggle(key) is { } toggle)
            {
                _generalBooleanDisplayed[(int)key] = snapshot;
                ApplyGeneralBooleanSettingToggle(toggle, ReadGeneralBooleanSetting(snapshot, key));
            }
        }
    }

    private void OnGeneralBooleanSettingToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing || _syncingGeneralBooleanSettings || _unloaded || !IsLoaded ||
            sender is not ToggleSwitch toggle ||
            GeneralBooleanSettingKeyFor(toggle) is not { } key)
        {
            return;
        }

        var index = (int)key;
        if (_generalBooleanPendingCommands[index] > 0)
        {
            if (toggle.IsOn != _generalBooleanPendingValues[index])
            {
                ApplyGeneralBooleanSettingToggle(toggle, _generalBooleanPendingValues[index]);
            }

            return;
        }

        var generation = _loadGeneration;
        if (_generalBooleanDisplayed[index] is not { } snapshot) return;
        if (key == SettingKey.AutoStartTasks && Preferences.CalendarModeActive)
        {
            ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot, skipPendingCommands: true);
            return;
        }
        var current = ReadGeneralBooleanSetting(snapshot, key);
        var requested = toggle.IsOn;
        if (current == requested) return;

        _generalBooleanPendingValues[index] = requested;
        _generalBooleanPendingCommands[index]++;
        var command = new SetSettingsBooleanCommand(
            key,
            requested,
            ReadGeneralBooleanSettingRevision(snapshot, key),
            Guid.NewGuid().ToString("N")[..12]);
        // Trim is immediately observable by the idle scheduler; do not queue behind its due tick.
        if (key == SettingKey.TrimWorkingSetOnIdle)
        {
            SubmitGeneralBooleanSetting(command, generation, toggle);
            return;
        }
        var queue = DispatcherQueue;
        if (!queue.TryEnqueue(() => SubmitGeneralBooleanSetting(command, generation, toggle)))
        {
            ReleaseGeneralBooleanCommand(key);
            FailureLog.Write("settings.general-boolean-dispatch", correlation: command.RequestId);
            if (IsCurrentLoad(generation))
            {
                ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot, skipPendingCommands: true);
            }
        }
    }

    private void SubmitGeneralBooleanSetting(
        SetSettingsBooleanCommand command,
        long generation,
        ToggleSwitch toggle)
    {
        if (!IsCurrentLoad(generation)) return;
        try
        {
            if (command.Key == SettingKey.AutoStartTasks && Preferences.CalendarModeActive) return;
            var result = Preferences.SetSettingsBoolean(command);
            if (!IsCurrentLoad(generation)) return;

            if (!result.Saved)
            {
                if (!string.IsNullOrWhiteSpace(result.Error))
                    ShowSettingsStatus($"{result.Error} 诊断编号 {command.RequestId}");
                else
                    ShowSaveStatus(false, command.RequestId);
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("settings.general-boolean-submit", error, command.RequestId);
            if (IsCurrentLoad(generation)) ShowSaveStatus(false, command.RequestId);
        }
        finally
        {
            if (IsCurrentLoad(generation))
            {
                ReleaseGeneralBooleanCommand(command.Key);
                ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot, skipPendingCommands: true);
            }
        }
    }

    private void ReleaseGeneralBooleanCommand(SettingKey key)
    {
        var index = (int)key;
        if (_generalBooleanPendingCommands[index] > 0)
        {
            _generalBooleanPendingCommands[index]--;
        }
    }

    internal ISettingsPage VM => App.Settings;
    private BooleanSettingsModel Preferences => App.BooleanSettings;
    public bool LegacyAutoStartAvailable => !Preferences.CalendarModeActive;

    public IReadOnlyList<KeyValuePair<string, string>> ThemeItems => AppConfig.ThemeItems;

    private void SyncCardGlassFromExternal(int level)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            var generation = _loadGeneration;
            RunOnUi(DispatcherQueue, () =>
            {
                if (IsCurrentLoad(generation)) ApplyCardGlassLevel(level);
            });
            return;
        }

        if (_unloaded) return;
        ApplyCardGlassLevel(level);
    }

    private void ApplyCardGlassLevel(int level)
    {
        _syncing = true;
        try
        {
            CardGlassSlider.Value = level;
            CardGlassValueText.Text = GlassEffectSettings.FormatBadge(level);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnCardGlassChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncing || _unloaded)
        {
            return;
        }

        var v = (int)Math.Round(e.NewValue);
        CardGlassValueText.Text = GlassEffectSettings.FormatBadge(v);
        GlassEffectSettings.SetLevel(v, persist: true);
    }

    private void OnCardGlassPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string raw } || !int.TryParse(raw, out var preset))
        {
            return;
        }

        _syncing = true;
        try
        {
            CardGlassSlider.Value = preset;
            CardGlassValueText.Text = GlassEffectSettings.FormatBadge(preset);
        }
        finally
        {
            _syncing = false;
        }
        GlassEffectSettings.SetLevel(preset, persist: true);
    }

    private async void OnSettingsShuffleWallpaper(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is { } win)
        {
            await win.ShuffleWallpaperAsync();
        }
    }

    private async void OnSettingsPinWallpaper(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is { } win)
        {
            await win.PickPinnedWallpaperAsync();
        }
    }

    private async void OnSettingsRestoreRandomWallpaper(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is { } win)
        {
            await win.RestoreRandomWallpaperAsync();
        }
    }

    private void OnSettingsOpenWallpaperFolder(object sender, RoutedEventArgs e) =>
        App.MainWindow?.OpenWallpaperFolder();

    private void ShowSaveStatus(bool saved = true, string? correlation = null) =>
        ShowSettingsStatus(saved ? $"已保存 {DateTime.Now:HH:mm}" :
            correlation is null ? "保存失败" : $"保存失败 · 诊断编号 {correlation}");

    private void ShowSettingsStatus(string message)
    {
        if (_unloaded) return;
        _saveStatusTimer?.Stop();
        SaveStatusText.Text = message;
        SaveStatusText.Visibility = Visibility.Visible;
        _saveStatusTimer = DispatcherQueue.CreateTimer();
        _saveStatusTimer.Interval = TimeSpan.FromSeconds(2);
        _saveStatusTimer.IsRepeating = false;
        _saveStatusTimer.Tick += (timer, _) =>
        {
            timer.Stop();
            if (_unloaded) return;
            SaveStatusText.Visibility = Visibility.Collapsed;
        };
        _saveStatusTimer.Start();
    }

    private void RestoreSettingToggle(ToggleSwitch toggle, bool current, string correlation)
    {
        var wasSyncing = _syncing;
        _syncing = true;
        try { toggle.IsOn = current; }
        catch (Exception error) { FailureLog.Write("settings.restore-toggle", error, correlation); }
        finally { _syncing = wasSyncing; }
    }

    /// <summary>
    /// 切换窗口背景（云母 / 亚克力 / 纯色）。离散选择，改完立刻落盘。
    /// </summary>
    private void OnBackdropChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || BackdropBox.SelectedItem is not KeyValuePair<string, string> item)
        {
            return;
        }

        var snapshot = VM.CaptureSettingsUiSnapshot();
        // 值没变 = 程序性重设（见 OnThemeChanged 的同款说明），别当成用户操作
        if (WindowBackdrops.Normalize(snapshot.Backdrop) == item.Key)
        {
            UpdateBackdropUi();
            return;
        }

        var correlation = Guid.NewGuid().ToString("N")[..12];
        var saved = VM.TrySaveBackdrop(item.Key, correlation);
        App.MainWindow?.ApplyBackdrop();
        UpdateBackdropUi();
        ShowSaveStatus(saved, saved ? null : correlation);
    }

    /// <summary>拖动「背景不透明度」。滑块是连续值，这里只在整数变化时落一次。</summary>
    private void OnBackdropOpacityChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        var snapshot = VM.CaptureSettingsUiSnapshot();
        var value = (int)Math.Round(e.NewValue);
        if (WindowBackdrops.NormalizeOpacity(snapshot.BackdropOpacity) == value)
        {
            return;
        }

        VM.SetBackdropOpacity(value);

        // ⚠️ 这里**不写盘**：拖动时这个处理器每帧都会进来，每帧同步写一次 config.json
        // 会把界面卡出闪烁。配置的自动保存（600ms 去抖）会接手落盘。
        App.MainWindow?.ApplyBackdrop();
        UpdateBackdropUi();
    }

    /// <summary>把"这个模式下滑块有没有用、当前是多少"讲清楚。纯色模式下不透明度不生效，滑块禁用但不清零。</summary>
    private void UpdateBackdropUi()
    {
        var snapshot = VM.CaptureSettingsUiSnapshot();
        var kind = WindowBackdrops.Normalize(snapshot.Backdrop);
        var usesBackdrop = WindowBackdrops.UsesBackdrop(kind);
        var acrylic = WindowBackdrops.IsAcrylic(kind);
        var supported = acrylic ? Yomori.MainWindow.IsAcrylicSupported : Yomori.MainWindow.IsMicaSupported;
        var opacity = WindowBackdrops.NormalizeOpacity(snapshot.BackdropOpacity);

        // 滑块对云母和亚克力都有效，只有纯色下不生效
        BackdropOpacitySlider.IsEnabled = usesBackdrop;

        BackdropOpacityText.Text = $"{opacity}%";

        BackdropHintText.Text = !supported
            ? $"这台机器画不了{(acrylic ? "亚克力" : "云母")}（需要 Windows 11 22H2 及以上）："
              + "选了会自动退回纯色，运行日志里会记一条。"
            : acrylic
                ? "亚克力会把窗口后面的桌面真模糊掉，效果最明显；拖动不透明度可以调它压多厚。"
                  + "明暗跟着上面的「主题」走。"
                : "云母只取壁纸的色调、不显示壁纸本身，深色主题下系统会把它压到接近 #202020 —— "
                  + "在深色桌面上几乎看不出变化，这是 Mica 的设计。想要看得出「玻璃感」请选亚克力。"
                  + "明暗跟着上面的「主题」走；不透明度调的是背景之上那层着色：100% 等于纯色，0% 完全透出。";
    }

    /// <summary>
    /// ⚠️ 这里**不能**用 ContentDialog 报"已切换"。
    /// 改窗口根元素的 <c>RequestedTheme</c> 会让 ComboBox 重新模板化，SelectionChanged 会再触发一次；
    /// 于是同一个交互里连着两次 ShowAsync —— 第二次必抛 COMException 0x80000019
    /// （"Only a single ContentDialog can be open at any time"）。调用方若是 <c>_ = …</c> 的
    /// fire-and-forget 写法，未观察异常直接掀掉进程：实测表现就是"知道了"点不动，过一会儿窗口崩掉。
    /// 切换效果本来就肉眼可见，反馈改成页面内的一行文字，几秒后自动收起。
    /// </summary>
    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || ThemeBox.SelectedItem is not KeyValuePair<string, string> item)
        {
            return;
        }

        var snapshot = VM.CaptureSettingsUiSnapshot();
        // 值没变 = 程序性重设（改 RequestedTheme 会让 ComboBox 重新模板化，进而再触发一次
        // SelectionChanged），别当成用户操作 —— 否则会重复落盘 + 重复提示。
        if (snapshot.Theme == item.Key)
        {
            return;
        }

        _syncing = true;
        try
        {
            var correlation = Guid.NewGuid().ToString("N")[..12];
            var saved = VM.TrySaveTheme(item.Key, correlation);
            ApplyTheme(item.Key);

            ShowThemeHint(saved ? $"已切换到「{item.Value}」。" : $"当前已切换到「{item.Value}」，配置暂未保存。");
            ShowSaveStatus(saved, saved ? null : correlation);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void ShowThemeHint(string text)
    {
        ThemeHintText.Text = text;
        ThemeHintText.Visibility = Visibility.Visible;

        // 连点下拉框时只留最后一次的计时
        _themeHintCts?.Cancel();
        var cts = new CancellationTokenSource();
        _themeHintCts = cts;
        var generation = _loadGeneration;

        _ = HideThemeHintLaterAsync(cts, generation);
    }

    private async Task HideThemeHintLaterAsync(CancellationTokenSource cts, long generation)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4), cts.Token);

            if (!cts.IsCancellationRequested && IsCurrentLoad(generation))
            {
                ThemeHintText.Visibility = Visibility.Collapsed;
            }
        }
        catch (TaskCanceledException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.settings-page-xaml.hide-theme-hint-lat.284ebe98", handledRoute: true);
            // 已被下一次切换取代
        }
    }

    private static void ApplyTheme(string theme)
        => App.MainWindow?.ApplyThemePreference(theme);

    /// <summary>
    /// 开发者模式：改完立刻生效（主控端 <c>Config.PropertyChanged</c> 那边重排日志页）
    /// 并立刻落盘 —— 它跟主题、更新渠道一样是"拨了就能看见"的开关，等自动保存的去抖窗口
    /// 走完再存的话，重启后悄悄回到关闭状态会很难理解。
    ///
    /// 两道 guard 各管一种情形：
    /// · <see cref="_syncing"/> —— 本页自己做的程序性赋值（构造期间的控件初始化）；
    /// · "值没变" —— <c>x:Bind</c> 把配置里的值写进 <c>IsOn</c> 时控件也会抛 <c>Toggled</c>
    ///   （构造期 <see cref="_syncing"/> 还没置位，挡不住这一类），那会儿两个值相等，
    ///   直接返回即可，不然会白写一次盘、白追一条日志。
    /// </summary>
    private async void OnDeveloperModeToggled(object sender, RoutedEventArgs e)
    {
        await SubmitSpecialSettingAsync(sender, SpecialSettingKey.DeveloperMode);
    }

    private async void OnShowEmbeddedRdpFpsToggled(object sender, RoutedEventArgs e)
    {
        await SubmitSpecialSettingAsync(sender, SpecialSettingKey.EmbeddedRdpFps);
    }

    private async void OnAutoReturnToggled(object sender, RoutedEventArgs e)
    {
        await SubmitSpecialSettingAsync(sender, SpecialSettingKey.AutoReturnToControllerSession);
    }

    private async void OnUuFixToggled(object sender, RoutedEventArgs e)
    {
        await SubmitSpecialSettingAsync(sender, SpecialSettingKey.UuSessionFix);
    }

    private async void OnAvc444LowChromaToggled(object sender, RoutedEventArgs e)
    {
        await SubmitSpecialSettingAsync(sender, SpecialSettingKey.LowChromaAvc444);
    }

    private async void OnChannelPasswordPolicyToggled(object sender, RoutedEventArgs e)
    {
        await SubmitSpecialSettingAsync(sender, SpecialSettingKey.ChannelPasswordNeverExpires);
    }

    private ToggleSwitch SpecialSettingToggle(SpecialSettingKey key) => key switch
    {
        SpecialSettingKey.LowChromaAvc444 => Avc444LowChromaSwitch,
        SpecialSettingKey.AutoReturnToControllerSession => AutoReturnSwitch,
        SpecialSettingKey.UuSessionFix => UuFixSwitch,
        SpecialSettingKey.ChannelPasswordNeverExpires => ChannelPasswordPolicySwitch,
        SpecialSettingKey.Telemetry => TelemetryUploadSwitch,
        SpecialSettingKey.DeveloperMode => DeveloperModeSwitch,
        SpecialSettingKey.EmbeddedRdpFps => EmbeddedFpsSwitch,
        _ => throw new ArgumentOutOfRangeException(nameof(key)),
    };

    private void OnSpecialSettingsChanged()
    {
        var generation = _loadGeneration;
        RunOnUi(DispatcherQueue, () =>
        {
            if (!IsCurrentLoad(generation)) return;
            SyncSpecialSettings();
        });
    }

    private void SyncSpecialSettings()
    {
        if (_unloaded) return;
        var prior = _syncingSpecialSettings;
        _syncingSpecialSettings = true;
        try
        {
            foreach (var key in Enum.GetValues<SpecialSettingKey>())
            {
                var snapshot = VM.CaptureSpecialSetting(key);
                var toggle = SpecialSettingToggle(key);
                _specialDisplayed[(int)key] = snapshot;
                toggle.IsEnabled = !snapshot.Busy;
                toggle.IsOn = snapshot.Value;
                if (key == SpecialSettingKey.Telemetry) TelemetryStatusText.Text = snapshot.Status;
                if (key == SpecialSettingKey.UuSessionFix)
                {
                    UuFixStatusText.Text = snapshot.Status;
                    UuFixStatusText.Visibility = snapshot.Status.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                }
            }
        }
        finally { _syncingSpecialSettings = prior; }
    }

    private async Task SubmitSpecialSettingAsync(object sender, SpecialSettingKey key)
    {
        if (_syncing || _syncingSpecialSettings || _unloaded || !IsLoaded ||
            sender is not ToggleSwitch { IsEnabled: true } toggle) return;
        var generation = _loadGeneration;
        if (!IsCurrentLoad(generation)) return;
        if (_specialDisplayed[(int)key] is not { } displayed || displayed.Busy)
        {
            SyncSpecialSettings();
            return;
        }
        if (toggle.IsOn == displayed.Value) return;
        var command = new SpecialSettingCommand(key, toggle.IsOn, displayed.Revision, Guid.NewGuid().ToString("N")[..12]);
        toggle.IsEnabled = false;
        SpecialSettingResult result;
        try { result = await VM.ApplySpecialSettingAsync(command).ConfigureAwait(false); }
        catch (Exception error)
        {
            FailureLog.Write("settings.special-page-command", error, command.RequestId);
            RunOnUi(DispatcherQueue, () =>
            {
                if (!IsCurrentLoad(generation)) return;
                SyncSpecialSettings();
                ShowSettingsStatus($"设置操作出现异常。诊断编号 {command.RequestId}");
            }, command.RequestId);
            return;
        }
        RunOnUi(DispatcherQueue, () =>
        {
            if (!IsCurrentLoad(generation)) return;
            SyncSpecialSettings();
            var actual = VM.CaptureSpecialSetting(key);
            // An old result must not overwrite or announce success/failure for a newer setting.
            if (actual.Revision != result.Snapshot.Revision || actual.RequestId != result.Snapshot.RequestId) return;
            if (!result.Saved || !result.Applied)
                ShowSettingsStatus(!result.SystemAligned
                    ? $"设置未全部生效，系统状态未能全部恢复。诊断编号 {command.RequestId}"
                    : $"{(result.Error.Length == 0 ? "设置未能完成" : result.Error)} 诊断编号 {command.RequestId}");
        }, command.RequestId);
    }

    private async void OnExport(object sender, RoutedEventArgs e) => await VM.ExportConfigAsync();

    private async void OnImport(object sender, RoutedEventArgs e) => await VM.ImportConfigAsync();

    private void OnOpenConfigFolder(object sender, RoutedEventArgs e) => VM.OpenDirectory(AppPaths.BaseDir);

    private void OnOpenLogFolder(object sender, RoutedEventArgs e) => VM.OpenDirectory(AppPaths.LogDir);

    private void OnOpenStatsFolder(object sender, RoutedEventArgs e) => VM.OpenDirectory(AppPaths.StatsDir);

    private async void OnTelemetryUploadToggled(object sender, RoutedEventArgs e)
    {
        await SubmitSpecialSettingAsync(sender, SpecialSettingKey.Telemetry);
    }

    private bool _syncingHangDump;

    private const string DiagnosticExportPending = "诊断导出操作进行中…";
    private const string DiagnosticExportCollecting = "正在收集诊断记录…";

    private void SyncMaintenanceBusyControls()
    {
        HangDumpToggle.IsEnabled = !SettingsMaintenanceCommands.IsBusy(MaintenanceAction.Watchdog);
        var exporting = SettingsMaintenanceCommands.IsBusy(MaintenanceAction.DiagnosticExport);
        ExportDiagnosticButton.IsEnabled = !exporting;
        if (exporting && DiagnosticExportStatus.Text is not (DiagnosticExportPending or DiagnosticExportCollecting))
            DiagnosticExportStatus.Text = DiagnosticExportPending;
        else if (!exporting && DiagnosticExportStatus.Text is (DiagnosticExportPending or DiagnosticExportCollecting))
            DiagnosticExportStatus.Text = string.Empty;
        ExternalLogPruneButton.IsEnabled = !SettingsMaintenanceCommands.IsBusy(MaintenanceAction.ExternalLogPrune);
    }

    private void SyncWatchdogSnapshotStatus()
    {
        _syncingHangDump = true;
        try
        {
            var snapshot = SettingsMaintenanceCommands.ReadWatchdog();
            HangDumpToggle.IsOn = snapshot.Enabled;
            HangDumpStatus.Text = snapshot.Enabled
                ? (snapshot.EnabledByDefault ? "测试版默认启用转储。" : "已启用转储。")
                : "已关闭转储。";
        }
        finally { _syncingHangDump = false; }
    }

    private void OnMaintenanceBusyChanged(MaintenanceAction action)
    {
        var generation = _loadGeneration;
        RunOnUi(DispatcherQueue, () =>
        {
            if (!IsCurrentLoad(generation)) return;
            SyncMaintenanceBusyControls();
            if (action != MaintenanceAction.Watchdog || SettingsMaintenanceCommands.IsBusy(action)) return;
            SyncWatchdogSnapshotStatus();
        });
    }

    private async void OnHangDumpToggled(object sender, RoutedEventArgs e)
    {
        if (_syncingHangDump || _unloaded || !IsLoaded || sender is not ToggleSwitch toggle) return;
        var queue = DispatcherQueue;
        var generation = _loadGeneration;
        var requested = toggle.IsOn;
        var lease = SettingsMaintenanceCommands.TryBegin(MaintenanceAction.Watchdog);
        if (lease is null) { SyncMaintenanceBusyControls(); return; }
        var status = requested ? "已启用转储。" : "已关闭转储。";
        try
        {
            toggle.IsEnabled = false;
            var hwnd = App.MainWindow is { } window ? WindowHelper.GetHwnd(window) : IntPtr.Zero;
            await SettingsMaintenanceCommands.SetWatchdogEnabledAsync(lease, requested, hwnd);
        }
        catch (Exception ex)
        {
            FailureLog.Write("settings.hang-dump-toggle", ex);
            status = "未能更改转储开关：" + ex.Message;
        }
        finally
        {
            lease.Dispose();
            RunOnUi(queue, () =>
            {
                if (!IsCurrentLoad(generation) || !lease.IsLatest || SettingsMaintenanceCommands.IsBusy(MaintenanceAction.Watchdog)) return;
                _syncingHangDump = true;
                try { toggle.IsOn = SettingsMaintenanceCommands.ReadWatchdog().Enabled; }
                finally { _syncingHangDump = false; SyncMaintenanceBusyControls(); }
                HangDumpStatus.Text = status;
            });
        }
    }

    private async void OnExportDiagnostic(object sender, RoutedEventArgs e)
    {
        if (_unloaded || !IsLoaded) return;
        var lease = SettingsMaintenanceCommands.TryBegin(MaintenanceAction.DiagnosticExport);
        if (lease is null) { SyncMaintenanceBusyControls(); return; }
        var queue = DispatcherQueue;
        var generation = _loadGeneration;
        var status = string.Empty;
        try
        {
            ExportDiagnosticButton.IsEnabled = false;
            DiagnosticExportStatus.Text = DiagnosticExportPending;
            var destination = await DialogHelper.PickSaveFileAsync($"Yomori-diagnostic-{DateTime.Now:yyyyMMdd-HHmmss}.zip", ("诊断 ZIP", ".zip"));
            if (destination is null || !IsCurrentLoad(generation)) return;
            RunOnUi(queue, () =>
            {
                if (IsCurrentLoad(generation)) DiagnosticExportStatus.Text = DiagnosticExportCollecting;
            });
            await SettingsMaintenanceCommands.ExportDiagnosticAsync(lease, destination);
            status = "诊断包已保存：" + destination;
        }
        catch (Exception ex)
        {
            FailureLog.Write("settings.diagnostic-export", ex);
            status = $"导出失败（0x{ex.HResult:X8}）。请确认保存位置可写，且目标文件未被占用。";
        }
        finally
        {
            lease.Dispose();
            RunOnUi(queue, () =>
            {
                if (!IsCurrentLoad(generation) || !lease.IsLatest || SettingsMaintenanceCommands.IsBusy(MaintenanceAction.DiagnosticExport)) return;
                DiagnosticExportStatus.Text = status;
                SyncMaintenanceBusyControls();
            });
        }
    }

    // ---------------- 外部脚本日志：占用 / 清理 ----------------

    private bool _importingTaskLogModel;
    private bool _syncingTaskLogModel;

    private void RefreshTaskLogModelSettings(string? status = null)
    {
        _syncingTaskLogModel = true;
        try
        {
            var snapshot = SettingsMaintenanceCommands.ReadLogModel();
            TaskLogModelToggle.IsOn = snapshot.Enabled;
            TaskLogModelErrorToggle.IsOn = snapshot.ErrorsEnabled;
            TaskLogModelToggle.IsEnabled = snapshot.Installed && !_importingTaskLogModel;
            TaskLogModelErrorToggle.IsEnabled = TaskLogModelToggle.IsEnabled && TaskLogModelToggle.IsOn;
            ImportTaskLogModelButton.IsEnabled = !_importingTaskLogModel;
            TaskLogModelStatus.Text = status ?? (snapshot.Installed ? $"已导入 {snapshot.DisplayName}"
                : "未导入 GPU 日志模型");
        }
        finally { _syncingTaskLogModel = false; }
    }

    private void OnTaskLogModelToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing || _syncingTaskLogModel || sender is not ToggleSwitch { IsEnabled: true } toggle) return;
        var error = ReferenceEquals(toggle, TaskLogModelToggle)
            ? VM.SetTaskLogModelEnabled(toggle.IsOn) : VM.SetTaskLogModelErrorsEnabled(toggle.IsOn);
        if (error is not null) VM.AppendLog(error);
        RefreshTaskLogModelSettings(error);
    }

    private async void OnImportTaskLogModel(object sender, RoutedEventArgs e)
    {
        if (_importingTaskLogModel) return;
        var queue = DispatcherQueue;
        var generation = _loadGeneration;
        _importingTaskLogModel = true;
        RefreshTaskLogModelSettings("请选择 GPU 日志模型 ZIP。");
        string? status = null;
        try
        {
            var path = await DialogHelper.PickOpenFileAsync(("Yomori GPU 日志模型", ".zip"));
            if (string.IsNullOrEmpty(path) || !IsCurrentLoad(generation)) return;
            RunOnUi(queue, () =>
            {
                if (IsCurrentLoad(generation)) RefreshTaskLogModelSettings("正在校验并导入 GPU 日志模型…");
            });
            var displayName = await SettingsMaintenanceCommands.ImportLogModelAsync(path);
            status = $"已导入 {displayName}。开启后有日志需要整理时才加载。";
            RunOnUi(queue, () =>
            {
                if (!IsCurrentLoad(generation)) return;
                VM.AppendLog($"已导入 GPU 日志模型 {displayName}。");
                VM.RefreshOpenStatsPage();
            });
        }
        catch (Exception ex)
        {
            FailureLog.Write("settings.log-model-import", ex);
            status = $"模型导入失败：{ex.Message}";
            RunOnUi(queue, () => VM.AppendLog(status));
        }
        finally
        {
            RunOnUi(queue, () =>
            {
                _importingTaskLogModel = false;
                if (IsCurrentLoad(generation)) RefreshTaskLogModelSettings(status);
                else if (!_unloaded) RefreshTaskLogModelSettings();
            });
        }
    }

    /// <summary>
    /// 刷新「最多保留」输入框与占用概览。
    ///
    /// 每次进设置页都重算，不缓存 —— 日志文件是外部程序在写，
    /// 缓存会在用户刚跑完一轮时给出过期数字。
    /// </summary>
    private void RefreshExternalLogSection()
    {
        SyncNumberFields();

        // 占用统计要遍历两处日志目录（本机 + 目标账户会话），同步扫会拖住切页。
        // 丢线程池，结果用 RunOnUi 搬回界面线程；序号防连改时旧结果盖新结果。
        var seq = ++_externalLogUsageSeq;
        var keepFiles = VM.CaptureSettingsUiSnapshot().ExternalLogKeepFiles;
        var queue = DispatcherQueue;
        var generation = _loadGeneration;
        _ = RefreshExternalLogUsageAsync(seq, keepFiles, queue, generation, showDetail: false, announce: false);
    }

    private async Task RefreshExternalLogUsageAsync(
        int seq, int keepFiles, Microsoft.UI.Dispatching.DispatcherQueue? queue, long generation,
        bool showDetail, bool announce)
    {
        var correlation = Guid.NewGuid().ToString("N")[..12];
        try
        {
            var usage = await SettingsMaintenanceCommands.ReadExternalLogUsageAsync(correlation);

            RunOnUi(queue, () =>
            {
                if (seq != _externalLogUsageSeq || !IsCurrentLoad(generation)) return;
                ExternalLogInfoText.Text = usage.ScanFailures > 0 ? DescribePartialUsage(usage) : usage.FileCount == 0
                    ? "还没有外部日志文件。任务跑起来、并且任务上配了外部日志路径之后，这里会显示占用。"
                      + "（占用统计与清理同时覆盖两处：本机执行的那份，以及目标账户会话里代理写的那份。）"
                    : $"共 {usage.FileCount} 份，占用 {usage.TotalText}。每通道每天一份，超出 {keepFiles} 份的会在启动时自动清理。";
                if (showDetail) RenderExternalLogUsageDetail(usage, announce);
            }, correlation);
        }
        catch (Exception error)
        {
            FailureLog.Write("settings.external-log-usage", error, correlation);
            RunOnUi(queue, () =>
            {
                if (seq != _externalLogUsageSeq || !IsCurrentLoad(generation)) return;
                var status = $"无法刷新外部日志占用。诊断编号 {correlation}。";
                ExternalLogInfoText.Text = status;
                if (announce) SetExternalLogAction(status);
            }, correlation);
        }
    }

    /// <summary>改「最多保留」—— 只落盘，清理交给启动流程或手动按钮。</summary>
    private void SaveExternalLogKeep(int value)
    {
        var correlation = Guid.NewGuid().ToString("N")[..12];
        if (!VM.TrySaveExternalLogKeepFiles(value, correlation)) ShowSaveStatus(false, correlation);
        RefreshExternalLogSection();
    }

    /// <summary>手动清理超出保留份数的外部日志。</summary>
    private void OnExternalLogPrune(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { IsEnabled: true } button) return;
        if (_unloaded || !IsLoaded) return;
        var keep = VM.CaptureSettingsUiSnapshot().ExternalLogKeepFiles;
        var lease = SettingsMaintenanceCommands.TryBegin(MaintenanceAction.ExternalLogPrune);
        if (lease is null) { SyncMaintenanceBusyControls(); return; }
        _ = PruneExternalLogsAsync(lease, keep, button, DispatcherQueue, _loadGeneration);
    }

    private async Task PruneExternalLogsAsync(
        MaintenanceLease lease, int keep, Button button, Microsoft.UI.Dispatching.DispatcherQueue? queue, long generation)
    {
        var correlation = Guid.NewGuid().ToString("N")[..12];
        string status;
        try
        {
            // Prune 要遍历两处目录并删文件，丢线程池。
            button.IsEnabled = false;
            var result = await SettingsMaintenanceCommands.PruneExternalLogsAsync(lease, keep, correlation);
            status = result.Summary();
        }
        catch (Exception ex)
        {
            FailureLog.Write("settings.external-log-prune", ex, correlation);
            status = $"外部日志清理未完成。诊断编号 {correlation}。";
        }
        finally { lease.Dispose(); }
        RunOnUi(queue, () =>
        {
            VM.AppendLog("外部日志清理：" + status);
            if (!IsCurrentLoad(generation) || !lease.IsLatest || SettingsMaintenanceCommands.IsBusy(MaintenanceAction.ExternalLogPrune)) return;
            SyncMaintenanceBusyControls();
            SetExternalLogAction($"清理：{status} {DateTime.Now:HH:mm:ss}");
            if (ExternalLogUsagePanel.Visibility == Visibility.Visible) RefreshExternalLogUsageDetail(announce: false);
            else RefreshExternalLogSection();
        }, correlation);
    }

    /// <summary>
    /// 刷新占用概览，并在本页展开占用明细。
    ///
    /// <para>⛔ 只往「运行日志」页追加一行是不够的 —— 用户站在设置页，
    /// 那一行在别的页面里，视觉上就是「点了没反应」。
    /// 所以反馈必须落在本页：明细列表 + 带时间戳的结果文字。</para>
    /// </summary>
    private void OnExternalLogUsage(object sender, RoutedEventArgs e)
    {
        RefreshExternalLogUsageDetail(announce: true);
    }

    /// <summary>填充并展开占用明细。<paramref name="announce"/> 为 false 时不覆盖结果文字（供清理后同步用）。</summary>
    private void RefreshExternalLogUsageDetail(bool announce)
    {
        var seq = ++_externalLogUsageSeq;
        _ = RefreshExternalLogUsageAsync(seq, VM.CaptureSettingsUiSnapshot().ExternalLogKeepFiles, DispatcherQueue,
            _loadGeneration,
            showDetail: true, announce: announce);
    }

    private static string DescribePartialUsage(ExternalLogUsage usage) =>
        $"占用统计不完整，已读取 {usage.FileCount} 份、{usage.TotalText}，{usage.ScanFailures} 处失败。诊断编号 {usage.Correlation}。";

    private void RenderExternalLogUsageDetail(ExternalLogUsage usage, bool announce)
    {
        // 每次重建，不复用旧元素 —— 文件可能整批被删掉，复用容易把过期行留在界面上
        ExternalLogUsageLines.Children.Clear();

        if (usage.FileCount == 0)
        {
            ExternalLogUsageTitle.Text = usage.ScanFailures == 0 ? "占用明细：暂无文件" : "占用明细：没有可读取的文件";

            var hint = new TextBlock
            {
                Text = usage.ScanFailures > 0 ? DescribePartialUsage(usage)
                    : "还没有外部日志文件。任务跑起来、并且任务上配了「外部日志路径」之后，再回来看。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.65,
            };
            ExternalLogUsageLines.Children.Add(hint);
        }
        else
        {
            ExternalLogUsageTitle.Text = usage.ScanFailures > 0 ? DescribePartialUsage(usage)
                : $"占用明细：共 {usage.FileCount} 份，合计 {usage.TotalText}";

            foreach (var file in usage.Files)
            {
                var line = new TextBlock
                {
                    Text = $"{file.SourceLabel} · {file.ChannelTag}  ·  {file.FileName}  ·  {file.SizeText}  ·  {file.LastWriteTime:yyyy-MM-dd HH:mm}",
                    FontSize = 12,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Opacity = 0.8,
                };
                ExternalLogUsageLines.Children.Add(line);
            }
        }

        ExternalLogUsagePanel.Visibility = Visibility.Visible;

        if (!announce)
        {
            return;
        }

        if (usage.ScanFailures > 0)
        {
            var status = DescribePartialUsage(usage);
            VM.AppendLog("外部日志占用：" + status);
            SetExternalLogAction(status);
            return;
        }
        VM.AppendLog(usage.FileCount == 0
            ? "外部日志占用：暂无文件。"
            : $"外部日志占用：共 {usage.FileCount} 份，{usage.TotalText}。");

        SetExternalLogAction(usage.FileCount == 0
            ? $"已刷新：暂无外部日志文件 —— {DateTime.Now:HH:mm:ss}"
            : $"已刷新：共 {usage.FileCount} 份，{usage.TotalText} —— {DateTime.Now:HH:mm:ss}");
    }

    /// <summary>把一次操作的结果写到本页（设置页没有别的即时报错渠道）。</summary>
    private void SetExternalLogAction(string text)
    {
        ExternalLogActionText.Text = text;
        ExternalLogActionText.Visibility = Visibility.Visible;
    }

    private void OnOpenExternalLogFolder(object sender, RoutedEventArgs e)
    {
        // 打开"真正在写日志的那一处"，不是本进程的安装目录。
        // 目标账户会话里的日志是**代理**写的，落在 %ProgramData%\Yomori\agent\external_logs；
        // 以前这里打开 <程序目录>\external_logs，对绝大多数用户来说是个永远不长的空文件夹。
        var root = SettingsMaintenanceCommands.ReadPreferredExternalLogFolder();
        VM.OpenDirectory(root.Path);
        SetExternalLogAction($"已请求打开：{root.Path}（{root.Label}）");
    }

    // ---------------- 关于：版本号 + 检查更新 ----------------

    /// <summary>
    /// 把「关于」卡片里的版本号刷成当前程序集版本。
    ///
    /// 版本号来自程序集信息版本（CI 用 <c>-p:Version=</c> 写进去，本机编译则是 csproj 的兜底值），
    /// 不是写死的字面量 —— 以前这里硬编码「开发基线：v2.0」，发布版也照抄，等于没版本号。
    /// 提交哈希只在本机自编译（<c>-dev.local</c>）时显示：正式发布里有版本号就够了。
    /// </summary>
    private void RefreshVersionText()
    {
        VersionText.Text = $"版本 {UpdateService.CurrentVersion}";

        var detail = $"运行环境：.NET {Environment.Version} · WinUI 3";
        if (UpdateService.IsLocalBuild && UpdateService.CurrentCommit.Length > 0)
        {
            detail += $" · 提交 {UpdateService.CurrentCommit}";
        }

        VersionDetailText.Text = detail;
    }

    private void RefreshMirrorChyanCdkState(string? message = null)
    {
        var configured = App.MirrorCredentials.Configured();
        ClearMirrorChyanCdkButton.IsEnabled = configured == true;
        MirrorChyanCdkState.Text = message ?? (configured switch
        {
            true => "已保存 CDK",
            false => "未配置 CDK",
            null => "无法读取 Windows 凭据管理器中的 CDK 状态。",
        });
    }

    private void OnSaveMirrorChyanCdk(object sender, RoutedEventArgs e)
    {
        var result = App.MirrorCredentials.Save(MirrorChyanCdkBox.Password);
        if (result == CredentialResult.Empty)
        {
            RefreshMirrorChyanCdkState("请输入 Mirror 酱 CDK。");
            return;
        }

        if (result != CredentialResult.Saved)
        {
            RefreshMirrorChyanCdkState("无法将 CDK 保存到 Windows 凭据管理器。");
            return;
        }

        MirrorChyanCdkBox.Password = "";
        RefreshMirrorChyanCdkState();
    }

    private void OnClearMirrorChyanCdk(object sender, RoutedEventArgs e)
    {
        MirrorChyanCdkBox.Password = "";
        var cleared = App.MirrorCredentials.Clear() == CredentialResult.Cleared;
        RefreshMirrorChyanCdkState(cleared ? null : "无法从 Windows 凭据管理器清除 CDK。");
    }

    private void OnOpenMirrorChyan(object sender, RoutedEventArgs e) =>
        UpdateService.OpenUrl(MirrorChyanUpdate.Website);

    /// <summary>
    /// 在更新渠道下拉项里找当前配置对应的下标（找不到就回到第一项 —— 正式版）。
    /// 与主题下拉同一套路：<c>SelectedIndex</c> 不依赖 <c>SelectedValue</c> 的绑定解析，最稳。
    /// </summary>
    private static int IndexOfUpdateChannel(string? channel)
    {
        var normalized = UpdateChannels.Normalize(channel);
        for (var i = 0; i < UpdateChannels.Items.Count; i++)
        {
            if (UpdateChannels.Items[i].Key == normalized)
            {
                return i;
            }
        }

        return 0;
    }

    /// <summary>在「关闭按钮」下拉项里找当前配置对应的下标（找不到回到"每次询问"）。</summary>
    private static int IndexOfCloseAction(string? action)
    {
        var normalized = WindowConfig.NormalizeCloseAction(action);

        for (var i = 0; i < CloseDecision.Items.Count; i++)
        {
            if (CloseDecision.Items[i].Key == normalized)
            {
                return i;
            }
        }

        return 0;
    }

    /// <summary>
    /// 改「关闭按钮」行为。只落盘、不弹对话框：
    /// 这里改的是下次关窗口时的行为，当下没有任何可见效果，弹窗只会打断人。
    /// </summary>
    private void OnCloseActionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || CloseActionBox.SelectedItem is not KeyValuePair<string, string> item)
        {
            return;
        }

        if (VM.CaptureSettingsUiSnapshot().CloseAction == item.Key)
        {
            return;
        }

        var saved = VM.SaveCloseAction(item.Key);
        if (!saved)
        {
            _syncing = true;
            try { CloseActionBox.SelectedIndex = IndexOfCloseAction(VM.CaptureSettingsUiSnapshot().CloseAction); }
            finally { _syncing = false; }
        }
        ShowSaveStatus(saved);
    }

    /// <summary>切更新渠道：落盘 + 收起上一次的结果（那份结果是按旧渠道查的，留着会误导）。</summary>
    private void OnUpdateChannelChanged(object sender, SelectionChangedEventArgs e)    {
        if (_syncing || UpdateChannelBox.SelectedItem is not KeyValuePair<string, string> item)
        {
            return;
        }

        var channel = item.Key;

        if (VM.CaptureSettingsUiSnapshot().UpdateChannel == channel)
        {
            return;
        }

        var correlation = Guid.NewGuid().ToString("N")[..12];
        var saved = VM.TrySaveUpdateChannel(channel, correlation);

        HideUpdateResult();
        if (saved) VM.AppendLog($"检查更新渠道已切换为「{UpdateChannels.Label(channel)}」。");
        else ShowSaveStatus(false, correlation);
    }

    /// <summary>
    /// 在一组 (Key, Value) 选项里找 Key 对应的下标；找不到回落到 0。
    /// 用 SelectedIndex 而不是 SelectedValue —— 后者在列表还没填好的时候赋值会被丢弃
    /// （本页两次踩过：渲染后端下拉框、通道页的会话处理下拉框）。
    /// </summary>
    private static int IndexOfItem(IReadOnlyList<KeyValuePair<string, string>> items, string key)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Key == key)
            {
                return i;
            }
        }

        return 0;
    }

    // ---------------- 启动检查更新 / 下载代理 ----------------

    private void OnUpdateCheckModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || UpdateCheckModeBox.SelectedItem is not KeyValuePair<string, string> item)
        {
            return;
        }

        var mode = UpdateCheckModes.Normalize(item.Key);
        if (VM.CaptureSettingsUiSnapshot().UpdateCheckMode == mode)
        {
            return;
        }

        var correlation = Guid.NewGuid().ToString("N")[..12];
        if (VM.TrySaveUpdateCheckMode(mode, correlation))
            VM.AppendLog($"启动时检查更新已设为「{UpdateCheckModes.Label(mode)}」。");
        else ShowSaveStatus(false, correlation);
    }

    private void OnUpdateProxyModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _unloaded || !IsLoaded || UpdateProxyModeBox.SelectedItem is not KeyValuePair<string, string> item)
        {
            return;
        }

        var correlation = Guid.NewGuid().ToString("N")[..12];
        var result = VM.ApplySettingsProxyMode(item.Key, correlation);
        var wasSyncing = _syncing;
        _syncing = true;
        try { UpdateProxyModeBox.SelectedIndex = IndexOfItem(UpdateProxyModes.Items, result.ActualMode); }
        finally { _syncing = wasSyncing; }
        if (!result.Saved) ShowSaveStatus(false, correlation);
        // 只有实际的"自定义"模式显示地址与说明；切走时保留已填内容。
        ApplyProxyMode(result.ActualMode, DescribeStoredProxy(result.ActualUrl));
    }

    private void ApplyProxyMode(string mode, string status = "")
    {
        var custom = UpdateProxyModes.Normalize(mode) == UpdateProxyModes.Custom;
        CustomProxyPanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        if (custom) SetProxyHint(status);
    }

    private void SetProxyHint(string status)
    {
        UpdateProxyUrlHint.Text = status;
        UpdateProxyUrlHint.Visibility = string.IsNullOrWhiteSpace(status) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>页面打开时说明"现在存的是什么"（已配认证 / 地址可疑 / 没配）。</summary>
    private static string DescribeStoredProxy(string storedUrl)
    {
        var text = (storedUrl ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return string.Empty;
        }

        if (!UpdateProxyModes.TryParse(text, out var address))
        {
            return "现在存的地址解析不出来，检查更新时会退回系统代理 —— 请重新填写。";
        }

        return address.HasUser
            ? $"当前认证：用户 {address.User}"
            : string.Empty;
    }

    private void OnUpdateProxyUrlLostFocus(object sender, RoutedEventArgs e)
    {
        if (_syncing || _unloaded || !IsLoaded) return;
        var typed = (UpdateProxyUrlBox.Text ?? string.Empty).Trim();
        var correlation = Guid.NewGuid().ToString("N")[..12];
        var result = VM.ApplySettingsProxyAddress(typed, correlation);
        // 读回实际落盘值；正常解析的代理地址已移除密码，旧无效地址编辑行为不变。
        if (typed != result.ActualUrl) UpdateProxyUrlBox.Text = result.ActualUrl;
        if (!result.Saved || result.CredentialConfirmed == false) ShowSaveStatus(false, correlation);
        SetProxyHint(result.Status);
    }

    private bool _checkingScriptAdaptation;

    private void OnScriptAdaptationChanged(string correlation)
    {
        var generation = _loadGeneration;
        RunOnUi(DispatcherQueue, () =>
        {
            if (IsCurrentLoad(generation)) RefreshScriptAdaptationStatus();
        }, correlation);
    }

    private void RefreshScriptAdaptationStatus()
    {
        ScriptAdaptationVersionText.Text = $"脚本适配 v{LaunchPresetStore.Library.Rev}";
        var configured = ScriptAdaptationUpdates.IsConfigured;
        CheckScriptAdaptationButton.IsEnabled = configured && !_checkingScriptAdaptation;
        ScriptAdaptationStatusText.Text = _checkingScriptAdaptation ? "正在检查…"
            : ScriptAdaptationUpdates.LastResult is { Length: > 0 } result ? result
            : configured ? string.Empty : "当前构建使用内置脚本适配。";
        ScriptAdaptationStatusText.Visibility = string.IsNullOrEmpty(ScriptAdaptationStatusText.Text)
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnCheckScriptAdaptation(object sender, RoutedEventArgs e)
    {
        var queue = DispatcherQueue;
        var generation = _loadGeneration;
        var correlation = Guid.NewGuid().ToString("N")[..12];
        _checkingScriptAdaptation = true;
        RefreshScriptAdaptationStatus();
        try
        {
            var check = ScriptAdaptationUpdates.CheckAsync(VM.CaptureUpdateNetworkSettings(), correlation);
            correlation = check.Correlation;
            var result = await check.Result;
            RunOnUi(queue, () => VM.AppendLog($"[脚本适配] {result}"), correlation);
        }
        catch (Exception error)
        {
            FailureLog.Write("settings.script-adaptation-check", error, correlation);
            RunOnUi(queue, () => VM.AppendLog($"[脚本适配] 检查失败。诊断编号 {correlation}。"), correlation);
        }
        finally
        {
            RunOnUi(queue, () =>
            {
                _checkingScriptAdaptation = false;
                if (IsCurrentLoad(generation)) RefreshScriptAdaptationStatus();
            }, correlation);
        }
    }

    // 下载节点不再在设置页配置：改为解锁流程里的测速选节点弹窗（RdpNodePickerDialog）。

    /// <summary>
    /// 查一次更新。查询是网络 IO，所以丢到线程池；结果用 <see cref="RunOnUi"/> 搬回 UI 线程再画 ——
    /// 控件只能在 UI 线程上碰，而 await 之后的续体落在哪个线程**不能靠假设**
    /// （工程里已经栽过一次：Windows App SDK 的选择器 await 之后就不在 UI 线程了）。
    /// <see cref="UpdateService.CheckAsync"/> 自己不抛异常（网络/限流都变成一条结果），catch 只是兜底。
    /// </summary>
    private async void OnCheckUpdate(object sender, RoutedEventArgs e)
    {
        var channel = UpdateChannels.Normalize(VM.CaptureSettingsUiSnapshot().UpdateChannel);

        // 先在本线程（UI 线程）拿到派发器：await 之后就未必还在这条线程上了
        var queue = DispatcherQueue;
        var generation = _loadGeneration;

        SetUpdateBusy(true);
        HideUpdateResult();

        try
        {
            // 带上网代理设置：用户在这里配的代理同样作用于手动检查（否则"自定义代理"
            // 只在启动自动检查时生效，手动点一下反而连不上，像是代理没配好）。
            var network = VM.CaptureUpdateNetworkSettings();
            var result = await Task.Run(() => UpdateService.CheckAsync(channel, network));
            RunOnUi(queue, () =>
            {
                if (!IsCurrentLoad(generation)) return;
                SetUpdateBusy(false);
                if (string.Equals(channel, UpdateChannels.Normalize(VM.CaptureSettingsUiSnapshot().UpdateChannel),
                        StringComparison.Ordinal))
                {
                    ShowUpdateResult(result, channel);
                }
            });
        }
        catch (Exception ex)
        {
            FailureLog.Write("settings.update-check", ex);
            // 兜底：真出了意外也要把按钮恢复可点（这是用户唯一的重试入口），并如实报出来
            var detail = $"{ex.GetType().Name}: {ex.Message}";
            RunOnUi(queue, () =>
            {
                if (!IsCurrentLoad(generation)) return;
                SetUpdateBusy(false);
                if (!string.Equals(channel, UpdateChannels.Normalize(VM.CaptureSettingsUiSnapshot().UpdateChannel),
                        StringComparison.Ordinal))
                {
                    return;
                }

                UpdateResultText.Text = $"检查更新时出错：{detail}";
                UpdateResultBar.Title = "检查更新失败";
                UpdateResultBar.Severity = InfoBarSeverity.Error;
                UpdateResultBar.IsOpen = true;
            });
            VM.AppendLog($"[更新检查] 异常：{detail}");
        }
    }

    /// <summary>检查进行中：按钮禁用 + 转圈，避免重复点。</summary>
    private void SetUpdateBusy(bool busy)
    {
        CheckUpdateButton.IsEnabled = !busy;
        UpdateProgress.IsActive = busy;
        UpdateProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 已经在 UI 线程就直接执行，否则投递过去。
    /// 为什么不用「await 之后自然回到 UI 线程」：那个假设在 WinUI 3 里不成立
    /// （见 <see cref="OnCheckUpdate"/> 的注释）。
    /// </summary>
    private static void RunOnUi(Microsoft.UI.Dispatching.DispatcherQueue? queue, Action action, string? correlation = null)
    {
        if (queue is null || queue.HasThreadAccess)
        {
            SafeUiInvoke(action, correlation);
            return;
        }

        if (!queue.TryEnqueue(() => SafeUiInvoke(action, correlation)))
            FailureLog.Write("settings.ui-dispatch-rejected", correlation: correlation, level: FailureLog.Level.Warning);
    }

    /// <summary>把检查结果画进 InfoBar，并把「前往下载」指向这一份发布。</summary>
    private void ShowUpdateResult(UpdateCheckResult result, string channel)
    {
        _latestRelease = result.Latest;
        VM.AppendLog(result.LogLine);

        // 诊断行：不管结论是什么都记下「发布说明抓没抓到、摘要出几行」。
        // 「通知里没有更新内容」这种反馈，只看着上面那行结论分不清是没拿到 body
        // 还是摘要规则没命中 —— 多这一行就能一眼判定（2026-10-29 为此查过一轮）。
        if (result.Latest is { } probed)
        {
            VM.AppendLog($"[更新检查] 发布说明 {probed.Body.Length} 字符，摘要 {UpdateNotes.Summarize(probed.Body).Count} 行。");
        }

        UpdateResultText.Text = BuildUpdateResultText(result);
        UpdateResultBar.Severity = result.Status switch
        {
            UpdateCheckStatus.UpdateAvailable => InfoBarSeverity.Success,
            UpdateCheckStatus.UpToDate => InfoBarSeverity.Success,
            UpdateCheckStatus.Failed => InfoBarSeverity.Error,
            UpdateCheckStatus.LocalNewer => InfoBarSeverity.Informational,
            _ => InfoBarSeverity.Informational,
        };
        UpdateResultBar.Title = result.Status switch
        {
            UpdateCheckStatus.UpdateAvailable => "有新版本",
            UpdateCheckStatus.UpToDate => "已是最新",
            UpdateCheckStatus.LocalBuild => "本机自编译版",
            UpdateCheckStatus.LocalNewer => "本地版本更新",
            UpdateCheckStatus.NoRelease => "该渠道暂无发布",
            _ => "检查更新失败",
        };

        if (result.Status == UpdateCheckStatus.UpdateAvailable && result.Latest is { } found)
        {
            SetUpdateNotification(VM.PublishUpdateNotification(found, channel));
            VM.AppendLog($"[更新检查] 已在通知中心挂上「发现新版本 {found.Version}」。");
        }

        UpdateDetailsButton.Visibility = _latestUpdateNotification is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateInstallerButton.Visibility = _latestUpdateNotification is not null && result.Latest is { SetupUrl.Length: > 0 }
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateDownloadButton.Visibility = result.Latest is { PageUrl.Length: > 0 }
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateResultBar.IsOpen = true;
    }

    /// <summary>
    /// InfoBar 里那段话：结论 + 更新内容要点。
    ///
    /// <para>原来只有一句「发现新版本 X —— 当前是 Y。发布日期：…」，用户点完「检查更新」
    /// 仍然不知道这次改了什么，还得自己开浏览器去翻发布页。发布说明本来就在手上
    /// （<see cref="GitHubRelease.Body"/>），这里和铃铛里那条通知共用
    /// <see cref="UpdateNotes"/> 的同一套摘要，两处才不会各说各的。</para>
    /// </summary>
    private static string BuildUpdateResultText(UpdateCheckResult result)
    {
        if (result is not { Status: UpdateCheckStatus.UpdateAvailable, Latest: { } release })
        {
            return result.Message;
        }

        var notes = UpdateNotes.Summarize(release.Body);
        if (notes.Count == 0)
        {
            return result.Message;
        }

        var text = new System.Text.StringBuilder(result.Message);
        text.Append("\n更新内容：");
        foreach (var note in notes)
        {
            text.Append("\n· ").Append(note);
        }

        return text.ToString();
    }

    private void HideUpdateResult()
    {
        _latestRelease = null;
        SetUpdateNotification(null);
        UpdateResultBar.IsOpen = false;
        UpdateDetailsButton.Visibility = Visibility.Collapsed;
        UpdateInstallerButton.Visibility = Visibility.Collapsed;
        UpdateDownloadButton.Visibility = Visibility.Collapsed;
    }

    private AppNotification? GetUpdateNotification()
    {
        if (_latestRelease is not { } release || _latestUpdateNotification is not { Update: { } update } item)
        {
            return null;
        }

        if (!item.HasProgress && item.DownloadedFile.Length == 0 && !VM.ContainsNotification(item))
        {
            SetUpdateNotification(VM.PublishUpdateNotification(release, update.Channel));
        }

        return _latestUpdateNotification;
    }

    private void SetUpdateNotification(AppNotification? item)
    {
        if (_latestUpdateNotification is { } previous)
        {
            previous.PropertyChanged -= OnUpdateNotificationChanged;
        }

        _latestUpdateNotification = item;
        if (!_unloaded && item is not null)
        {
            item.PropertyChanged += OnUpdateNotificationChanged;
        }

        RefreshUpdateDownloadProgress();
    }

    private void OnUpdateNotificationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(AppNotification.Progress) or nameof(AppNotification.DownloadStatus)
            or nameof(AppNotification.DownloadedFile))
        {
            if (!DispatcherQueue.HasThreadAccess)
            {
                var generation = _loadGeneration;
                if (!DispatcherQueue.TryEnqueue(() =>
                    {
                        if (IsCurrentLoad(generation)) RefreshUpdateDownloadProgress();
                    }))
                    FailureLog.Write("settings.update-progress-dispatch-rejected", level: FailureLog.Level.Warning);
                return;
            }

            RefreshUpdateDownloadProgress();
        }
    }

    private void RefreshUpdateDownloadProgress()
    {
        if (_unloaded || !IsLoaded)
        {
            return;
        }

        var item = _latestUpdateNotification;
        var downloading = item?.HasProgress == true;
        UpdateInstallerButton.Content = item switch
        {
            { HasProgress: true } => "正在下载…",
            { DownloadedFile.Length: > 0 } completed when App.IsInstaller(completed.DownloadedFile) => "退出并更新",
            { DownloadedFile.Length: > 0 } => "打开所在文件夹",
            _ => "下载安装包",
        };
        UpdateInstallerButton.IsEnabled = !downloading;
        UpdatePackageProgress.Value = item?.ProgressValue ?? 0;
        UpdatePackageProgress.IsIndeterminate = item?.IsProgressIndeterminate == true;
        UpdatePackageProgress.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        UpdatePackageStatus.Text = item?.DownloadStatus ?? string.Empty;
        UpdatePackageStatus.Visibility = UpdatePackageStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnOpenUpdateDetails(object sender, RoutedEventArgs e)
    {
        if (GetUpdateNotification() is { } item)
        {
            await Controls.NotificationDetailsView.ShowDialogAsync(XamlRoot, item);
        }
    }

    private void OnUpdateInstallerClicked(object sender, RoutedEventArgs e)
    {
        if (GetUpdateNotification() is { HasProgress: false } item)
        {
            _ = VM.ExecuteNotificationActionAsync(item);
        }
    }

    /// <summary>
    /// 打开这一份发布的页面。
    ///
    /// ⚠️ 只开浏览器，**不下载、不安装、不替换任何文件** —— 程序安装在 Program Files、
    /// 且带 requireAdministrator，"自动更新"要么得写提权代码路径，要么会覆盖正在运行的本体。
    /// 那是另一件事，不在这一步里做。
    /// </summary>
    private void OnOpenUpdatePage(object sender, RoutedEventArgs e)
    {
        if (_latestRelease is not { } release)
        {
            return;
        }

        var target = release.PageUrl;
        if (UpdateService.OpenUrl(target))
        {
            VM.AppendLog($"已在浏览器打开下载页：{target}");
            return;
        }

        VM.AppendLog($"打开下载页失败，请手动访问：{target}");
        _ = DialogHelper.ShowMessageAsync("打不开浏览器", $"请手动访问：{Environment.NewLine}{target}");
    }

    private async void OnSponsor(object sender, RoutedEventArgs e)
    {
        await DialogHelper.ShowMessageAsync(
            "赞赏支持",
            "感谢喜欢Yomori～\n\n如果它确实帮你省下了时间，可以在 Bilibili 主页找到支持入口，或者到 GitHub 点个 Star、提个 Issue。\n\n每一份反馈都会变成下一个版本的动力。");
    }

    /// <summary>
    /// 列出随包分发的第三方组件与各自许可证。
    ///
    /// 这不是"顺手加的致谢"：包里带着 FreeRDP / WinPR / OpenSSL 的 DLL，三者都是
    /// Apache-2.0，该许可证 §4 要求分发时附上许可证副本 —— 用户得能在程序里查到用了什么。
    /// 完整原文在发布包的 THIRD-PARTY-NOTICES.txt（由 tools/gen_third_party_notices.py 生成）。
    ///
    /// 必须走 DialogHelper 的全局闸门：同一时刻只允许一个 ContentDialog，直接 ShowAsync
    /// 会抛 COMException，而这是 async void —— 异常没人接就是掀进程。
    /// </summary>
    private async void OnOpenThirdPartyNotices(object sender, RoutedEventArgs e)
    {
        await DialogHelper.ShowAsync(new ThirdPartyNoticesDialog());
    }

    private async void OnOpenPrivacyPolicy(object sender, RoutedEventArgs e)
    {
        await DialogHelper.ShowAsync(new ContentDialog
        {
            Title = "隐私政策",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer
            {
                Content = PrivacyPolicyView.CreateContent(out _),
                MaxHeight = 420,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            },
        });
    }

    // ---------------- 远程桌面解锁：只读检测（计划书 M1） ----------------

    /// <summary>
    /// 首次进入设置页时的统一入口：刷新 GitHub 令牌状态 + 自动跑一次 RDP 只读检测。
    /// 用户点「重新检测」不经过这里，走 <see cref="OnRdpRedetect"/>（同一条检测路径）。
    /// </summary>
    /// <remarks>
    /// 为什么不用构造函数：构造函数里控件树还没挂到窗口上，检测结果返回时若页面尚未 Loaded，
    /// 写入的内容会被后续的布局重建覆盖掉。为什么只认第一次：改主题会让根元素的
    /// RequestedTheme 变化、内容树重建，Loaded 会再来一次 —— 那时重跑检测纯属浪费。
    /// <para>令牌区 2026-10-26 从「远程桌面解锁」卡挪进了「开发者」卡，但状态刷新仍然挂在
    /// 这个页面级入口上 —— 它和 RDP 检测本来就没有因果关系。</para>
    /// </remarks>
    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        var generation = _loadGeneration;
        LegacyAutoStartSwitch.IsEnabled = LegacyAutoStartAvailable;
        SyncClientModeSelection();
        SyncRenderBackendSelection();
        SyncDecodeBackendSelection();
        SyncSkydiveNav();
        ShowSection(_currentSection, resetScroll: false, animate: false);
        if (_rdpAutoDetectDone)
        {
            return;
        }

        _rdpAutoDetectDone = true;

        // 令牌状态在构造时读不出来（PasswordBox 还没进树），放在首次加载
        RunOnUi(DispatcherQueue, () =>
        {
            if (IsCurrentLoad(generation)) RefreshGitHubTokenState();
        });
        await RefreshRdpSectionAsync(announce: false, generation);
    }

    // ---------------- 执行与通知 / 通道预检（2026-11-12 从通道管理页迁入） ----------------

    /// <summary>
    /// 把渲染后端下拉框拉回配置里的当前值。x:Bind 求值顺序是 SelectedValue 先、
    /// ItemsSource 后，Items 还空着时那次赋值会被丢弃；构造函数和 Loaded 各补一次。
    /// 空配置一律归一成 auto（D3D11），所以不会出现"没有选中项"的状态。
    /// </summary>
    private void SyncClientModeSelection()
    {
        var mode = ClientModes.Normalize(VM.CaptureSettingsUiSnapshot().ClientMode);
        var index = -1;
        for (var i = 0; i < ClientModeCombo.Items.Count; i++)
        {
            if (ClientModeCombo.Items[i] is KeyValuePair<string, string> item && item.Key == mode)
            {
                index = i;
                break;
            }
        }

        _syncingClientMode = true;
        try
        {
            ClientModeCombo.SelectedIndex = index;
        }
        finally
        {
            _syncingClientMode = false;
        }

        SyncDecodeCardVisibility();
    }

    /// <summary>
    /// 「画面与解码」卡片在所有基于 FreeRDP + RdpView 的模式（embedded / direct_gpu）下均生效：
    /// 解码后端、渲染后端、GFX、AVC444 低色度都会被 FreeRDP 客户端读取，
    /// 其中 direct_gpu 依赖 D3D11 硬件渲染（若此前切过软渲染，必须能在这里改回自动）；
    /// mstscax（系统控件）与独立 mstsc 窗口不读这些配置，隐藏以避免误导。
    /// 构造与 Loaded 各调一次 SyncClientModeSelection，用户切换时走 OnClientModeChanged，
    /// 三条路径都经这里，不会出现「配置已切、卡片还在」的状态。
    /// </summary>
    private void SyncDecodeCardVisibility()
    {
        DecodeCard.Visibility = ClientModes.UsesEmbeddedSurface(VM.CaptureSettingsUiSnapshot().ClientMode)
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    private void OnClientModeChanged(object sender, SelectionChangedEventArgs e)
    {
        var snapshot = VM.CaptureSettingsUiSnapshot();
        if (_syncingClientMode || _unloaded || !IsLoaded ||
            ClientModeCombo.SelectedItem is not KeyValuePair<string, string> item ||
            ClientModes.Normalize(snapshot.ClientMode) == item.Key)
        {
            return;
        }

        var render = ClientModes.ResolveRenderBackend(item.Key, snapshot.RenderBackend);
        var autoSwitchedRender = render != RenderBackends.Normalize(snapshot.RenderBackend);
        var correlation = Guid.NewGuid().ToString("N")[..12];
        var saved = VM.TrySaveClientMode(item.Key, correlation);
        if (autoSwitchedRender)
        {
            SyncRenderBackendSelection();
        }
        if (saved && !ClientModes.UsesMstscax(item.Key))
        {
            VM.CloseIdleMstscaxChannels();
        }
        SyncDecodeCardVisibility();
        if (!saved)
        {
            SyncClientModeSelection();
            ShowSaveStatus(false, correlation);
            return;
        }
        VM.AppendLog($"[设置] 连接方式已切换为「{ClientModes.Label(item.Key)}」（对之后建立的连接生效）。");
        if (autoSwitchedRender)
        {
            VM.AppendLog("[设置] 显存直传依赖 D3D11 硬件渲染，已自动将「画面渲染」切回 D3D11 硬件加速（自动）。");
        }
    }

    private void OnMcpDisplayPreferencesChanged()
    {
        var generation = _loadGeneration;
        if (!DispatcherQueue.HasThreadAccess)
        {
            if (!DispatcherQueue.TryEnqueue(() => ApplyMcpDisplayPreferences(generation)))
                FailureLog.Write("settings.mcp-display-dispatch-rejected", level: FailureLog.Level.Warning);
            return;
        }

        ApplyMcpDisplayPreferences(generation);
    }

    private void ApplyMcpDisplayPreferences(long generation)
    {
        if (!IsCurrentLoad(generation)) return;
        if (_unloaded || !IsLoaded) return;
        var snapshot = VM.CaptureSettingsUiSnapshot();
        var previous = _syncing;
        _syncing = true;
        try
        {
            SyncClientModeSelection();
            SyncRenderBackendSelection();
            SyncDecodeBackendSelection();
            SyncMcpControlsUnsafe();
            ThemeBox.SelectedIndex = IndexOfItem(AppConfig.ThemeItems, snapshot.Theme);
            BackdropBox.SelectedIndex = IndexOfItem(WindowBackdrops.Items, WindowBackdrops.Normalize(snapshot.Backdrop));
            BackdropOpacitySlider.Value = WindowBackdrops.NormalizeOpacity(snapshot.BackdropOpacity);
            UpdateBackdropUi();
        }
        finally { _syncing = previous; }
    }

    /// <summary>解码方式下拉框与渲染后端一样受 x:Bind 求值顺序影响，ctor 和 Loaded 都补一次。</summary>
    /// <summary>把预检下拉的选中项拉回 VM 当前选中的通道（同一份全局状态，两页共用）。</summary>
    private void SyncReadinessChannelSelection()
    {
        _syncingReadinessChannel = true;
        try
        {
            if (!ReferenceEquals(ReadinessChannelCombo.SelectedItem, VM.SelectedChannel))
            {
                ReadinessChannelCombo.SelectedItem = VM.SelectedChannel;
            }
        }
        finally
        {
            _syncingReadinessChannel = false;
        }
    }

    /// <summary>用户在预检卡里换通道：回写 VM，setter 会顺带刷新该通道的预检结论。</summary>
    private void OnReadinessChannelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingReadinessChannel)
        {
            return;
        }

        if (ReadinessChannelCombo.SelectedItem is RdpChannel channel
            && !ReferenceEquals(channel, VM.SelectedChannel))
        {
            VM.SelectedChannel = channel;
        }
    }

    /// <summary>预检结论变了就换 InfoBar 颜色（就绪=绿，否则=黄）。</summary>
    private void SyncReadinessChrome()
    {
        ChannelReadinessBar.Severity = VM.ChannelReadinessText.Contains("就绪")
            ? InfoBarSeverity.Success
            : InfoBarSeverity.Warning;
    }

    /// <summary>
    /// 页面加载时把迁入的两块界面摆好。与 RDP 检测的 OnPageLoaded 分开 ——
    /// 那个有 _rdpAutoDetectDone 早退，主题切换导致 Loaded 再来一次时不该跳过这里的同步。
    /// </summary>
    private void OnReadinessSectionLoaded(object sender, RoutedEventArgs e)
    {
        SyncRenderBackendSelection();
        SyncDecodeBackendSelection();
        SyncReadinessChannelSelection();

        if (!_readinessRefreshed)
        {
            _readinessRefreshed = true;
            // 启动后直接进设置页时，SelectedChannel 的预检文本还没算过（Initialize 里
            // ReloadChannels(refreshReadiness:false) 故意不跑），这里补一次。
            VM.RefreshChannelReadiness();
        }

        SyncReadinessChrome();
    }

    /// <summary>
    /// VM 里的预检 / 选中通道变了，同步本页的显示。
    /// 统一调度到 UI 线程：这些属性也可能由后台任务写，直接碰控件会踩跨线程 COM 异常。
    /// Unloaded 时解绑，避免单例 VM 订阅泄漏。
    /// </summary>
    private void OnReadinessPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var generation = _loadGeneration;
        switch (e.PropertyName)
        {
            case nameof(ISettingsPage.ChannelReadinessText):
            case nameof(PageChange.RdpStatusText):
                RunOnUi(DispatcherQueue, () =>
                {
                    if (IsCurrentLoad(generation))
                    {
                        SyncReadinessChrome();
                    }
                });
                break;
            case nameof(ISettingsPage.SelectedChannel):
            case nameof(ISettingsPage.Channels):
                RunOnUi(DispatcherQueue, () =>
                {
                    if (IsCurrentLoad(generation))
                    {
                        SyncReadinessChannelSelection();
                    }
                });
                break;
            case nameof(ISettingsPage.StartupSettings):
                RunOnUi(DispatcherQueue, () =>
                {
                    if (IsCurrentLoad(generation)) SyncStartupPreference();
                });
                break;
            case nameof(ISettingsPage.RdpBackendSettings):
                RunOnUi(DispatcherQueue, () =>
                {
                    if (!IsCurrentLoad(generation)) return;
                    SyncRenderBackendSelection();
                    SyncDecodeBackendSelection();
                });
                break;
            case nameof(BooleanSettingsModel.SettingsSnapshot):
            case nameof(BooleanSettingsModel.CalendarModeActive):
                RunOnUi(DispatcherQueue, () =>
                {
                    if (IsCurrentLoad(generation))
                    {
                        ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot, skipPendingCommands: true);
                    }
                });
                break;
        }
    }

    private void OnRefreshChannelReadiness(object sender, RoutedEventArgs e)
    {
        VM.RefreshChannelReadiness();
        SyncReadinessChrome();
    }

    private void OnDeployChannelAgent(object sender, RoutedEventArgs e)
    {
        VM.DeployChannelAgentCommand.Execute(null);
        SyncReadinessChrome();
    }

    private void OnRemoveAgent(object sender, RoutedEventArgs e)
    {
        VM.RemoveAgentCommand.Execute(null);
        SyncReadinessChrome();
    }

    /// <summary>把「令牌配没配」写到界面上。只显示掩码，绝不回显整串。</summary>
    private void RefreshGitHubTokenState()
    {
        var seq = ++_tokenStateSeq;
        var queue = DispatcherQueue;
        _ = RefreshGitHubTokenStateAsync(seq, queue, _loadGeneration, Guid.NewGuid().ToString("N")[..12]);
    }

    private async Task RefreshGitHubTokenStateAsync(
        int seq, Microsoft.UI.Dispatching.DispatcherQueue? queue, long generation, string correlation)
    {
        try
        {
            // DescribeState 内部读凭据管理器，同步跑会拖住进页。
            var text = await SettingsNetworkCommands.ReadGitHubTokenStatusAsync(correlation);
            if (seq != _tokenStateSeq || !IsCurrentLoad(generation)) return;

            RunOnUi(queue, () =>
            {
                if (seq != _tokenStateSeq || !IsCurrentLoad(generation)) return;
                GitHubTokenState.Text = text;
            }, correlation);
        }
        catch (Exception error)
        {
            FailureLog.Write("settings.github-token-status", error, correlation);
        }
    }

    /// <summary>
    /// 保存令牌并顺手验证一次。
    /// </summary>
    /// <remarks>
    /// 顺序是「先落盘，再验证」：断网时用户仍然能把令牌存好，界面如实说「暂时无法验证」。
    /// 只有 GitHub 配额接口明确返回 401 才尝试清除这次保存的令牌。
    /// <para>这里不再等 RDP 操作（解锁 / 还原）跑完：令牌与解锁流程无关，原来那道
    /// <c>_rdpBusy</c> 门禁只是当年放在同一张卡里的副产物。</para>
    /// </remarks>
    private async void OnSaveGitHubToken(object sender, RoutedEventArgs e)
    {
        if (_unloaded || !IsLoaded) return;
        var action = ++_tokenActionSeq;
        ++_tokenStateSeq;
        var queue = DispatcherQueue;
        var generation = _loadGeneration;
        var correlation = Guid.NewGuid().ToString("N")[..12];
        var stage = "settings.github-token-save";
        try
        {
            var (verification, error) = SettingsNetworkCommands.BeginGitHubTokenSave(GitHubTokenBox.Password, correlation);
            if (verification is null)
            {
                ShowStatus("没有保存：" + error + $" 诊断编号 {correlation}。");
                return;
            }

            GitHubTokenBox.Password = "";
            ShowStatus("已保存，正在向 GitHub 验证…");
            stage = "settings.github-token-verify";
            var network = VM.CaptureUpdateNetworkSettings();
            var result = await verification.VerifyAsync(network);
            if (result.Status == SettingsNetworkCommands.GitHubVerificationStatus.RejectedSuperseded)
            {
                RunOnUi(queue, () =>
                {
                    if (action == _tokenActionSeq && IsCurrentLoad(generation)) RefreshGitHubTokenState();
                }, correlation);
                return;
            }
            ShowStatus(result.Status switch
            {
                SettingsNetworkCommands.GitHubVerificationStatus.Valid => result.Message,
                SettingsNetworkCommands.GitHubVerificationStatus.RejectedCleared => "验证失败，已清除：" + result.Message,
                SettingsNetworkCommands.GitHubVerificationStatus.RejectedRetained => $"GitHub 拒绝了令牌，清除未完成。诊断编号 {correlation}。",
                SettingsNetworkCommands.GitHubVerificationStatus.Failed => $"令牌操作未完成。诊断编号 {correlation}。",
                _ => $"{result.Message} 令牌已保存。诊断编号 {correlation}。",
            });
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error, correlation);
            ShowStatus($"令牌操作未完成。诊断编号 {correlation}。");
        }

        void ShowStatus(string text) => RunOnUi(queue, () =>
        {
            if (action != _tokenActionSeq || !IsCurrentLoad(generation)) return;
            ++_tokenStateSeq;
            GitHubTokenState.Text = text;
        }, correlation);
    }

    /// <summary>清除令牌。</summary>
    private void OnClearGitHubToken(object sender, RoutedEventArgs e)
    {
        if (_unloaded || !IsLoaded) return;
        ++_tokenActionSeq;
        ++_tokenStateSeq;
        var correlation = Guid.NewGuid().ToString("N")[..12];
        if (!SettingsNetworkCommands.ClearGitHubToken(correlation))
        {
            RunOnUi(DispatcherQueue, () => GitHubTokenState.Text = $"令牌清除失败。诊断编号 {correlation}。", correlation);
            return;
        }
        PostUi(() => GitHubTokenBox.Password = "");
        // 状态文案走异步刷新（内部读凭据管理器），别在 UI 线程同步读回来。
        RefreshGitHubTokenState();
    }

    private async void OnRdpRedetect(object sender, RoutedEventArgs e)
    {
        await RefreshRdpSectionAsync(announce: true);
    }

    /// <summary>
    /// 跑一次只读检测并刷新本页。
    /// </summary>
    /// <remarks>
    /// ⚠️ 检测读注册表、查 SCM、枚举会话，都是可能阻塞几十毫秒的 Win32 调用 ——
    /// 一律丢到线程池，结果用 <see cref="RunOnUi"/> 搬回来再碰控件。
    /// 「await 之后自然回到 UI 线程」在这个工程里不成立（见 OnCheckUpdate 的注释），
    /// 而这里改的是 TextBlock.Text / Children，跨线程就是 RPC_E_WRONG_THREAD + 掀进程。
    /// <para>检测器自己不抛异常，catch 只是兜底；兜底时也要把按钮恢复可点，那是用户唯一的重试入口。</para>
    /// </remarks>
    private async Task<RdpUnlockSnapshot?> RefreshRdpSectionAsync(bool announce, long? loadGeneration = null)
    {
        if (_rdpDetecting || _rdpBusy)
        {
            return null;
        }

        _rdpDetecting = true;
        var queue = DispatcherQueue;
        var generation = loadGeneration ?? _loadGeneration;

        RdpProbeSummaryText.Text = "正在检测…";
        SetRdpBusy(true);

        try
        {
            var snapshot = await Task.Run(RdpReadOnlyDetector.Detect);
            RunOnUi(queue, () =>
            {
                if (!IsCurrentLoad(generation)) return;

                if (announce || _rdpSnapshot is null || !snapshot.MatchesIniTarget(_rdpSnapshot))
                {
                    RdpSupplementIniButton.Visibility = Visibility.Collapsed;
                }

                _rdpSnapshot = snapshot;

                // 先放开 detecting 再刷按钮：UpdateRdpButtonStates 会读这个标志，
                // 顺序反了的话按钮会停在禁用态（这一处踩过：检测完成后「重新检测」点不动）
                _rdpDetecting = false;
                try { RenderRdpSnapshot(snapshot); }
                finally { SetRdpBusy(false); }

                if (announce)
                {
                    var line = RdpUnlockDiagnostics.FormatLogLine(snapshot);
                    VM.AppendLog(line);
                    SetRdpAction(line);
                }
            });
            return snapshot;
        }
        catch (Exception ex)
        {
            FailureLog.Write("settings.rdp-probe", ex);
            var detail = $"{ex.GetType().Name}: {ex.Message}";
            RunOnUi(queue, () =>
            {
                if (!IsCurrentLoad(generation)) return;

                _rdpDetecting = false;
                RdpSupplementIniButton.Visibility = Visibility.Collapsed;
                SetRdpBusy(false);
                RdpProbeSummaryText.Text = $"检测失败：{detail}";
                VM.AppendLog($"[RDP 解锁] 检测异常：{detail}");
                SetRdpAction($"检测失败：{detail}");
            });
            return null;
        }
        finally
        {
            _rdpDetecting = false;
        }
    }

    private void SetRdpBusy(bool busy)
    {
        RdpProbeProgress.IsActive = busy;
        RdpProbeProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

        UpdateRdpButtonStates();
    }

    /// <summary>
    /// 三个修改按钮 + 两个只读入口的可用性。
    /// </summary>
    /// <remarks>
    /// 「还原注册表」没有备份时必须禁用并说明原因（计划书 5.3 第 2 条：无有效备份时
    /// 禁用按钮，不猜 Windows 默认值）。所以这里每次都要问一次账本 ——
    /// 磁盘上的一目录扫描，比在内存里维护一份可能过期的"有没有备份"可靠。
    /// </remarks>
    private void UpdateRdpButtonStates()
    {
        var busy = _rdpBusy || _rdpDetecting;

        RdpRedetectButton.IsEnabled = !busy;
        RdpUnlockButton.IsEnabled = !busy;

        // 卸载只在"确实装着"的时候可点：没装的时候点它是无意义的（服务也会直接返回"无需卸载"）
        RdpUninstallButton.IsEnabled = !busy && _rdpSnapshot?.WrapperState == RdpWrapperState.Installed;

        var hasBaseline = false;
        var hasAnyTransaction = false;
        try
        {
            var catalog = RdpTransactionStore.ReadCatalog();
            hasBaseline = catalog.FirstBaseline is not null;
            hasAnyTransaction = catalog.Items.Count > 0 || catalog.Failed > 0;
        }
        catch (Exception error)
        {
            FailureLog.Write("settings.rdp-transaction-availability", error);
        }

        RdpRestoreRegistryButton.IsEnabled = !busy && hasBaseline;
        RdpBackupButton.IsEnabled = !busy && hasAnyTransaction;
        RdpDiagnoseButton.IsEnabled = !busy && _rdpSnapshot is not null;
        RdpPickIniButton.IsEnabled = !busy;
        RdpSupplementIniButton.IsEnabled = !busy;

        // 令牌按钮不跟着 RDP 忙闲走：令牌区已挪进「开发者」卡，和解锁流程没有关系。
    }

    /// <summary>提交手工 INI 后直接启用组件或更新已安装的配置。</summary>
    private async void OnRdpPickIni(object sender, RoutedEventArgs e)
    {
        if (_rdpBusy || _rdpDetecting)
        {
            return;
        }

        var queue = DispatcherQueue;
        var generation = _loadGeneration;
        var previousTarget = ReferenceEquals(sender, RdpSupplementIniButton) ? _rdpSnapshot : null;
        var snapshot = await RefreshRdpSectionAsync(announce: false, generation);
        if (snapshot is null || !IsCurrentLoad(generation))
        {
            return;
        }

        if (previousTarget is not null && !snapshot.MatchesIniTarget(previousTarget))
        {
            SetRdpAction("远程桌面服务配置或系统版本已变化。请按当前状态重新打开 INI 配置窗口。");
            return;
        }

        if (snapshot.WrapperState is not (RdpWrapperState.NotInstalled or RdpWrapperState.Installed)
            || snapshot.TermsrvVersion.Length == 0)
        {
            SetRdpAction(snapshot.WrapperState == RdpWrapperState.ThirdParty
                ? "远程桌面服务已被第三方组件接管，无法应用 INI 配置。"
                : "无法确认远程桌面服务配置或系统版本，请查看诊断。");
            return;
        }

        var network = VM.CaptureUpdateNetworkSettings();
        var text = await RunOnUiAsync(queue, () => ShowRdpIniDialogAsync(snapshot));
        if (string.IsNullOrWhiteSpace(text) || !IsCurrentLoad(generation) || _rdpDetecting)
        {
            return;
        }

        var firstInstall = snapshot.WrapperState == RdpWrapperState.NotInstalled;
        await RunRdpOperationAsync(firstInstall ? "解锁 RDP" : "应用 INI 配置", (progress, token) =>
        {
            var validation = RdpIniMerge.ValidateSubmitted(text, snapshot.TermsrvVersion);
            if (!validation.Ok)
            {
                return Task.FromResult(new RdpOperationResult
                {
                    Summary = validation.Message,
                    Final = snapshot,
                    Steps = new[]
                    {
                        new RdpStepRecord
                        {
                            Key = "ini-required",
                            Title = "校验配置文本",
                            Outcome = RdpStepOutcome.Fail,
                            Detail = validation.Message,
                        },
                    },
                });
            }

            return firstInstall
                ? RdpUnlockService.UnlockAsync(new RdpUnlockRequest
                {
                    ManualIniText = text,
                    UpdateIni = false,
                    ExpectedIniTarget = snapshot,
                }, network, progress, token)
                : RdpUnlockService.ApplyManualIniAsync(text, progress, token, snapshot);
        }, requiresLoginVerification: true);
    }

    private async Task<string?> ShowRdpIniDialogAsync(RdpUnlockSnapshot snapshot)
    {
        if (_unloaded || _rdpBusy || _rdpDetecting)
        {
            return null;
        }

        const string issuesUrl = "https://github.com/stascorp/rdpwrap/issues";
        var version = snapshot.TermsrvVersion;
        var firstInstall = snapshot.WrapperState == RdpWrapperState.NotInstalled;

        var box = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            MinHeight = 240,
            MaxHeight = 320,
            IsSpellCheckEnabled = false,
            PlaceholderText = $"在这里粘贴包含 [{version}] 段的 INI 配置",
        };

        var latest = new Button { Content = "获取最新", HorizontalAlignment = HorizontalAlignment.Left };
        latest.Click += (_, _) =>
        {
            if (UpdateService.OpenUrl(issuesUrl))
            {
                SetRdpAction("已在浏览器打开 rdpwrap issues；找到当前系统版本的补丁段后复制粘贴到下面。");
            }
            else
            {
                SetRdpAction($"打不开浏览器，请手动访问：{issuesUrl}");
            }
        };

        var scroll = new ScrollViewer
        {
            Content = box,
            MaxWidth = 640,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(latest);
        panel.Children.Add(new TextBlock
        {
            Text = firstInstall
                ? "应用后将启用随包 RDP Wrapper，并配置本机远程桌面。操作可能重启远程桌面服务并断开现有远程会话。"
                : "应用后将合并 INI 配置。操作可能重启远程桌面服务并断开现有远程会话。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.7,
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"本机 termsrv.dll 版本为 {version}。请粘贴包含 [{version}] 段的配置。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.7,
        });
        panel.Children.Add(scroll);

        var dialog = new ContentDialog
        {
            Title = "指定 INI 配置",
            Content = panel,
            PrimaryButtonText = firstInstall ? "应用并解锁" : "应用 INI 配置",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
        };

        string? submittedText = null;
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(box.Text);
        dialog.PrimaryButtonClick += (_, _) => submittedText = box.Text;
        return await DialogHelper.ShowAsync(dialog) == ContentDialogResult.Primary ? submittedText : null;
    }

    /// <summary>
    /// 把快照画进本页：四行状态 + 一行汇总 + 一行补充信息。
    /// </summary>
    /// <remarks>
    /// 颜色与文字同时表达（计划书 3.1）：色块只起快速定位作用，真正可读的信息是
    /// 「已安装（通过）」这类文字。只给颜色的话，色觉障碍用户拿不到任何信息。
    /// </remarks>
    private void RenderRdpSnapshot(RdpUnlockSnapshot snapshot)
    {
        // 整体重建，不复用旧元素 —— 四项的等级每次都可能变，复用容易把上一轮的颜色留在界面上
        RdpProbeRows.Children.Clear();
        foreach (var item in snapshot.Items)
        {
            RdpProbeRows.Children.Add(BuildProbeRow(item, snapshot.WrapperState));
        }

        RdpProbeSummaryText.Text = RdpUnlockDiagnostics.FormatSummaryLine(snapshot);

        var details = new List<string>
        {
            $"termsrv.dll {Dash(snapshot.TermsrvVersion)}",
            $"INI Updated {Dash(snapshot.IniUpdated)}",
            $"安装目录 {Dash(snapshot.InstallDirectory)}",
            snapshot.ListenerSessionId > 0 ? $"RDP-Tcp 会话 ID {snapshot.ListenerSessionId}" : "RDP-Tcp 会话 ID —",
            $"3389 {snapshot.Tcp3389Status}",
            "最近事务：尚无（解锁流程未接入）",
            "恢复状态：无备份",
        };

        if (!snapshot.IsElevated)
        {
            details.Add("本进程不是管理员：部分注册表值可能读不到，结果会标为未知");
        }

        RdpProbeDetailText.Text = string.Join("　·　", details);
    }

    private static FrameworkElement BuildProbeRow(RdpProbeItem item, RdpWrapperState wrapperState)
    {
        var (statusText, displayLevel) = (item.Key, wrapperState, item.Level) switch
        {
            ("wrapper", RdpWrapperState.NotInstalled, _) => ("解锁状态 · 未启用", RdpProbeLevel.Unknown),
            ("wrapper", RdpWrapperState.Installed, RdpProbeLevel.Pass) => ("解锁状态 · 组件已安装", item.Level),
            ("wrapper", RdpWrapperState.Installed, RdpProbeLevel.Warn) => ("解锁状态 · 组件文件缺失", item.Level),
            _ => ($"{item.Title}　{item.StateText}（{RdpProbeText.LevelLabel(item.Level)}）", item.Level),
        };

        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var dot = new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(4),
            Background = LevelBrush(displayLevel),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(2, 7, 0, 0),
        };
        Grid.SetColumn(dot, 0);

        var stack = new StackPanel { Spacing = 2 };

        stack.Children.Add(new TextBlock
        {
            Text = statusText,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });

        stack.Children.Add(new TextBlock
        {
            Text = item.ValueText,
            FontSize = 12,
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        });

        Grid.SetColumn(stack, 1);
        row.Children.Add(dot);
        row.Children.Add(stack);
        return row;
    }

    /// <summary>
    /// 等级 → 色块。四色在两套主题下都要能看清，所以取饱和度较高的固定色，
    /// 不跟主题色走（主题资源里的 Accent 在深色主题下偏暗，做小圆点会糊成背景）。
    /// </summary>
    private static SolidColorBrush LevelBrush(RdpProbeLevel level) => level switch
    {
        RdpProbeLevel.Pass => new SolidColorBrush(Color.FromArgb(0xFF, 0x2F, 0xAE, 0x5B)),
        RdpProbeLevel.Warn => new SolidColorBrush(Color.FromArgb(0xFF, 0xC9, 0x9A, 0x00)),
        RdpProbeLevel.Fail => new SolidColorBrush(Color.FromArgb(0xFF, 0xC4, 0x2B, 0x1C)),
        _ => new SolidColorBrush(Color.FromArgb(0xFF, 0x8A, 0x8A, 0x8A)),
    };

    /// <summary>
    /// 诊断详情：只读文本框 + 复制。
    /// </summary>
    /// <remarks>
    /// 用 TextBox 而不是 TextBlock：需要 Ctrl+C 与拖动选择，而 ContentDialog 的
    /// Content 直接放字符串时用户没法选中。只读 + 无边框，视觉上仍是一段文字。
    /// </remarks>
    private async void OnRdpDiagnose(object sender, RoutedEventArgs e)
    {
        var generation = _loadGeneration;
        if (_rdpSnapshot is not { } snapshot)
        {
            await DialogHelper.ShowMessageAsync("还没有检测结果", "先点「重新检测」拿到一份结果，再看诊断。");
            return;
        }

        var text = _rdpLastReport.Length > 0
            ? _rdpLastReport + Environment.NewLine + Environment.NewLine
              + "--- 当前状态 ---" + Environment.NewLine
              + RdpUnlockDiagnostics.FormatDetail(snapshot)
            : RdpUnlockDiagnostics.FormatDetail(snapshot);

        var box = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            BorderThickness = new Thickness(0),
        };

        var scroll = new ScrollViewer
        {
            Content = box,
            MaxHeight = 420,
            MaxWidth = 640,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        var dialog = new ContentDialog
        {
            Title = "RDP 解锁诊断",
            Content = scroll,
            CloseButtonText = "关闭",
            PrimaryButtonText = "复制诊断",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await DialogHelper.ShowAsync(dialog) == ContentDialogResult.Primary && IsCurrentLoad(generation))
        {
            CopyRdpDiagnostics(text);
        }
    }

    /// <summary>
    /// 复制诊断文本。
    /// </summary>
    /// <remarks>
    /// 整段经 <see cref="PostUi"/> 走界面线程：调用点在「诊断对话框关闭之后」，
    /// 那里可能已经在别的线程上 —— 而剪贴板与 <c>VM.AppendLog</c>（改 ObservableCollection）
    /// 都只能在界面线程上碰。
    /// </remarks>
    private void CopyRdpDiagnostics(string text) => PostUi(() =>
    {
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);

            SetRdpAction($"诊断已复制到剪贴板（{text.Length} 字）—— {DateTime.Now:HH:mm:ss}");
            VM.AppendLog("[RDP 解锁] 诊断文本已复制到剪贴板。");
        }
        catch (Exception ex)
        {
            FailureLog.Write("settings.rdp-diagnostic-clipboard", ex);
            // 剪贴板被别的进程独占时 SetContent 会抛 —— 这条路径是 async void 的上游，绝不能放出去
            SetRdpAction($"复制失败：{ex.GetType().Name}: {ex.Message}");
        }
    });

    /// <summary>
    /// 手动兜底方案：一键解锁反复失败时，按第三方教程自己装。
    /// 打不开就直说。教程只在用户点的时候才开浏览器（计划书 3.4）。
    /// </summary>
    private void OnRdpTutorial(object sender, RoutedEventArgs e)
    {
        const string url = "https://www.bettergi.com/tutorial/rdp.html";

        if (UpdateService.OpenUrl(url))
        {
            SetRdpAction("已在浏览器打开手动解锁方案（第三方教程）。");
            return;
        }

        SetRdpAction($"打不开浏览器，请手动访问：{url}");
        _ = DialogHelper.ShowMessageAsync("打不开浏览器", $"请手动访问：{Environment.NewLine}{url}");
    }

    private static string Dash(string text) => string.IsNullOrWhiteSpace(text) ? "—" : text;

    // ---------------- 远程桌面解锁：修改动作（M2–M4） ----------------

    /// <summary>
    /// 解锁：系统修改风险确认 → （缺组件时）下载前的杀软人工确认 → 选择下载节点 → 开始。
    /// </summary>
    /// <remarks>
    /// <para>三个对话框的**顺序**是计划书定的，不能合并：系统修改风险（3.2 第一层）、
    /// 下载前的人肉确认（3.2 第二层，只在需要下载时）、下载节点测速选择。</para>
    /// <para>最后一道是测速界面，按钮「确定并开始下载」—— 点它才真正开始下载。
    /// 两个前置确认的按钮都是「继续」，不再许诺「开始下载」。</para>
    /// </remarks>
    private async void OnRdpUnlock(object sender, RoutedEventArgs e)
    {
        if (_rdpBusy || _rdpDetecting)
        {
            return;
        }

        var generation = _loadGeneration;
        await EnsureRdpSnapshotAsync(generation);
        if (!IsCurrentLoad(generation)) return;

        // 对话框必须在界面线程上创建（见 RunOnUiAsync 的说明），而这里已经在 await 之后
        var queue = DispatcherQueue;
        var firstInstall = _rdpSnapshot?.WrapperState == RdpWrapperState.NotInstalled;

        if (!await RunOnUiAsync(queue, () => ConfirmUnlockRiskAsync(firstInstall)))
        {
            return;
        }
        if (!IsCurrentLoad(generation)) return;

        var network = VM.CaptureUpdateNetworkSettings();
        var savedPrefix = VM.CaptureSettingsUiSnapshot().RdpAccelerationPrefix;

        RdpAccelerationSettings acceleration;
        if (firstInstall || _rdpSnapshot is not { WrapperState: RdpWrapperState.Installed }
            || RdpBundledWrapper.IsManagedPath(_rdpSnapshot.ServiceDllPath)
            || _rdpSnapshot.IniState == RdpSupportState.FullySupported)
        {
            acceleration = RdpAccelerationSettings.Disabled;
        }
        else
        {
            // 连续弹窗留一拍：前一个 ContentDialog 关闭动画没走完就显示下一个，
            // WinUI 会「Only a single ContentDialog can be open at any time」把前一个顶掉。
            // 延迟放在调用方；后续对话框仍由 RunOnUiAsync 搬回界面线程，线程安全。
            // （绝不能把 Task.Delay 放进 DialogHelper.ShowAsync：那里 await 后不保证回界面线程。）
            await Task.Delay(150);

            var pick = await RunOnUiAsync(queue, async () =>
            {
                var picker = new RdpNodePickerDialog(network, savedPrefix);
                return await picker.ShowDialogAsync();
            });

            if (!IsCurrentLoad(generation)) return;
            if (pick is null)
            {
                SetRdpAction("已取消：没有下载任何东西，也没有改动系统。");
                return;
            }

            // 配置写入必须回界面线程：SetProperty 会触发绑定的 PropertyChanged，
            // 跨线程改绑定会抛 0x8001010E 并掀掉进程。
            if (VM.CaptureSettingsUiSnapshot().RdpAccelerationPrefix != pick.CustomPrefix)
            {
                RunOnUi(queue, () =>
                {
                    if (!IsCurrentLoad(generation)) return;
                    var correlation = Guid.NewGuid().ToString("N")[..12];
                    if (!VM.TrySaveRdpAccelerationPrefix(pick.CustomPrefix, correlation))
                        ShowSaveStatus(false, correlation);
                });
                UpdateService.InvalidateClients();
            }

            acceleration = pick.Acceleration;
        }

        var request = new RdpUnlockRequest
        {
            Acceleration = acceleration,
        };

        await RunRdpOperationAsync("解锁 RDP",
            (progress, token) => RdpUnlockService.UnlockAsync(request, network, progress, token),
            requiresLoginVerification: true);
    }

    /// <summary>还原注册表：默认用最早那份基线，用户也可以从「历史备份」里挑。</summary>
    private async void OnRdpRestoreRegistry(object sender, RoutedEventArgs e)
    {
        if (_rdpBusy || _rdpDetecting)
        {
            return;
        }

        var generation = _loadGeneration;
        RdpTransactionStore.TransactionCatalog catalog;
        try
        {
            catalog = RdpTransactionStore.ReadCatalog();
        }
        catch (Exception ex)
        {
            FailureLog.Write("settings.rdp-read-registry-baseline", ex);
            SetRdpAction($"读不到备份账本：{ex.GetType().Name}: {ex.Message}");
            return;
        }

        var baseline = catalog.FirstBaseline;
        if (baseline is null)
        {
            SetRdpAction(catalog.Failed == 0 ? "没有可用的注册表备份。"
                : $"备份账本读取不完整，未找到可读的注册表备份。诊断编号 {catalog.Correlation}。");
            return;
        }

        var confirmed = await DialogHelper.ShowMessageAsync(
            "还原注册表",
            $"将把本功能改过的注册表值恢复成解锁前的状态。{Environment.NewLine}{Environment.NewLine}"
            + $"使用备份：{baseline.SummaryText}{Environment.NewLine}"
            + (catalog.Failed > 0 ? $"部分备份无法读取，当前为最早可读的一份。诊断编号 {catalog.Correlation}。{Environment.NewLine}" : "")
            + "变更范围：仅 fDenyTSConnections / fSingleSessionPerUser 等白名单键值。"
            + Environment.NewLine + Environment.NewLine
            + "注意：这**不会**卸载解锁组件，也不会删除 Windows 用户、Yomori 通道或凭据。"
            + "恢复可能需要重启远程桌面服务，正在连接的远程会话会断开。",
            closeText: "取消",
            primaryText: "确认还原");

        if (!IsCurrentLoad(generation)) return;
        if (confirmed != ContentDialogResult.Primary)
        {
            return;
        }

        var id = baseline.Id;
        await RunRdpOperationAsync("还原注册表",
            (progress, token) => RdpUnlockService.RestoreRegistryAsync(id, progress, token));
    }

    /// <summary>
    /// 卸载：确认后果 →（缺卸载器时）杀软人工确认 → 调官方卸载器 → 回读 ServiceDll。
    /// </summary>
    /// <remarks>
    /// 与「还原注册表」的分界写在确认框里：卸载只移除组件，不还原注册表、不删账户与凭据。
    /// 两个动作都会断会话，所以也都不能静默执行。
    /// </remarks>
    private async void OnRdpUninstall(object sender, RoutedEventArgs e)
    {
        if (_rdpBusy || _rdpDetecting)
        {
            return;
        }

        var generation = _loadGeneration;
        await EnsureRdpSnapshotAsync(generation);
        if (!IsCurrentLoad(generation)) return;

        if (_rdpSnapshot?.WrapperState != RdpWrapperState.Installed)
        {
            SetRdpAction("本机没有安装解锁组件，无需卸载。");
            return;
        }

        var hasLocalTool = RdpUninstallService.HasLocalUninstaller(out var toolDetail);

        var confirmed = await DialogHelper.ShowMessageAsync(
            "卸载 RDP 解锁",
            "将移除本机 RDP Wrapper 解锁组件，可能断开所有相关远程桌面会话。"
            + Environment.NewLine + Environment.NewLine
            + "不会删除：Windows 用户、密码、Yomori 通道配置、凭据、恢复备份。"
            + Environment.NewLine + Environment.NewLine
            + "家庭版卸载后可能不再提供远程桌面服务端；专业版的原生远程桌面不受影响。"
            + Environment.NewLine + Environment.NewLine
            + $"卸载器：{toolDetail}",
            closeText: "取消",
            primaryText: "确认卸载");

        if (!IsCurrentLoad(generation)) return;
        if (confirmed != ContentDialogResult.Primary)
        {
            return;
        }

        var allowDownload = false;
        if (!hasLocalTool)
        {
            if (!await RunOnUiAsync(DispatcherQueue, ConfirmLegacyUninstallerDownloadAsync))
            {
                SetRdpAction("已取消：没有下载任何东西，也没有改动系统。");
                return;
            }
            if (!IsCurrentLoad(generation)) return;

            allowDownload = true;
        }

        // 卸载不弹测速界面：沿用已保存的自定义节点，其余交给内置候选轮换兜底。
        // 同样走 network 里的代理设置。
        var request = new RdpUninstallRequest
        {
            AllowDownload = allowDownload,
            Acceleration = new RdpAccelerationSettings(true, VM.CaptureSettingsUiSnapshot().RdpAccelerationPrefix),
        };
        var network = VM.CaptureUpdateNetworkSettings();

        await RunRdpOperationAsync("卸载 RDP 解锁",
            (progress, token) => RdpUninstallService.UninstallAsync(request, network, progress, token));
    }

    /// <summary>历史备份：列出所有事务，允许挑一份还原。</summary>
    private async void OnRdpBackups(object sender, RoutedEventArgs e)
    {
        if (_rdpBusy || _rdpDetecting)
        {
            return;
        }

        var generation = _loadGeneration;
        RdpTransactionStore.TransactionCatalog catalog;
        try
        {
            catalog = RdpTransactionStore.ReadCatalog();
        }
        catch (Exception ex)
        {
            FailureLog.Write("settings.rdp-list-transactions", ex);
            SetRdpAction($"读不到备份账本：{ex.GetType().Name}: {ex.Message}");
            return;
        }

        var scanWarning = catalog.Failed > 0
            ? $"备份账本读取不完整，已读取 {catalog.Items.Count} 条。诊断编号 {catalog.Correlation}。"
            : string.Empty;
        if (catalog.Items.Count == 0)
        {
            SetRdpAction(catalog.Failed == 0 ? "暂无事务记录。" : scanWarning);
            return;
        }

        var picker = new ComboBox
        {
            ItemsSource = catalog.Items,
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 460,
        };

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = $"备份目录：{RdpTransactionStore.RootDir}",
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "「未完成」的事务是崩溃或强杀留下的半截记录；它本身也能还原，"
                   + "但删除前请先看诊断确认它做到哪一步。",
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        });
        if (scanWarning.Length > 0) panel.Children.Add(new TextBlock { Text = scanWarning, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(picker);

        var dialog = new ContentDialog
        {
            Title = "历史备份",
            Content = panel,
            PrimaryButtonText = "还原这一份",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await DialogHelper.ShowAsync(dialog) != ContentDialogResult.Primary || !IsCurrentLoad(generation))
        {
            return;
        }

        if (picker.SelectedItem is not RdpTransactionInfo selected)
        {
            return;
        }

        var confirmed = await RunOnUiAsync(DispatcherQueue, () => DialogHelper.ShowMessageAsync(
            "还原注册表",
            $"将按 {selected.SummaryText} 恢复注册表。"
            + Environment.NewLine + Environment.NewLine
            + "这不会卸载解锁组件，也不会动 Windows 用户与通道凭据。",
            closeText: "取消",
            primaryText: "确认还原"));

        if (confirmed != ContentDialogResult.Primary || !IsCurrentLoad(generation))
        {
            return;
        }

        var id = selected.Id;
        await RunRdpOperationAsync("还原注册表",
            (progress, token) => RdpUnlockService.RestoreRegistryAsync(id, progress, token));
    }

    /// <summary>没有检测结果时先补一次，避免"按 Wrapper 状态分岔"的判断基于 null。</summary>
    private async Task EnsureRdpSnapshotAsync(long generation)
    {
        if (_rdpSnapshot is not null || _rdpDetecting)
        {
            return;
        }

        await RefreshRdpSectionAsync(announce: false, generation);
    }

    private async Task<bool> ConfirmUnlockRiskAsync(bool firstInstall)
    {
        var scope = new System.Text.StringBuilder();
        scope.AppendLine(firstInstall
            ? "Yomori 会启用随包 RDP Wrapper，并设置本机允许远程桌面连接、每个账户保留一个会话。"
            : "Yomori 会检查已安装的 RDP Wrapper 和当前 Windows 构建的 INI 配置。");
        scope.AppendLine("如果缺少适配，会通过设置中的更新代理同步 INI。");
        scope.AppendLine("应用变更可能重启远程桌面服务并断开现有远程会话。请先保存正在进行的工作。");
        scope.AppendLine();
        scope.AppendLine("操作记录与恢复备份保存在 " + RdpTransactionStore.RootDir + "。");

        var dialog = new ContentDialog
        {
            Title = "确认本机 RDP 解锁",
            Content = new ScrollViewer
            {
                Content = new TextBlock
                {
                    Text = scope.ToString(),
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13,
                },
                MaxHeight = 420,
            },
            PrimaryButtonText = "继续",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };

        return await DialogHelper.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    private async Task<bool> ConfirmLegacyUninstallerDownloadAsync() =>
        await DialogHelper.ShowMessageAsync(
            "下载旧版 RDP Wrapper 卸载器",
            "本机没有可用的旧版卸载器。继续后将尝试从上游发布页获取匹配版本。",
            closeText: "取消", primaryText: "继续") == ContentDialogResult.Primary;

    /// <summary>
    /// 跑一次修改操作并渲染结果。
    /// </summary>
    /// <remarks>
    /// <para>⛔ 这里**不能**用 <see cref="Progress{T}"/>。它把回调交给构造时捕获的
    /// <see cref="System.Threading.SynchronizationContext"/>，而 WinUI 3 的界面线程上
    /// <c>SynchronizationContext.Current</c> 是 <c>null</c> —— 于是 <c>Progress</c> 退回线程池：
    /// 回调在后台线程直接写 <c>TextBlock.Text</c>，抛 COMException 0x8001010E（RPC_E_WRONG_THREAD），
    /// 而这条回调没人接异常 → 未观察异常 → <b>直接掀进程</b>。</para>
    /// <para>2026-10-26 真机实测：点「确定并开始下载」后立刻崩，栈就是
    /// <c>Progress`1.InvokeHandlers → TextBlock.set_Text → SettingsPage.RunRdpOperationAsync</c>，
    /// 而且一次连崩两个线程（两次进度回调同时在飞）。</para>
    /// <para>所以进度一律走 <see cref="DispatcherProgress{T}"/>：显式投递到 DispatcherQueue 并吞掉异常；
    /// 本方法开头那几行 UI 赋值同样不假设自己在界面线程上。</para>
    /// </remarks>
    private async Task RunRdpOperationAsync(
        string title,
        Func<IProgress<RdpProgressInfo>, CancellationToken, Task<RdpOperationResult>> operation,
        bool requiresLoginVerification = false)
    {
        if (_rdpBusy)
        {
            return;
        }

        var queue = DispatcherQueue;
        var correlation = Guid.NewGuid().ToString("N")[..12];
        var generation = _loadGeneration;
        _rdpBusy = true;

        RunOnUi(queue, () =>
        {
            if (!IsCurrentLoad(generation)) return;
            SetRdpBusy(true);
            RdpResultBar.IsOpen = false;
            RdpSupplementIniButton.Visibility = Visibility.Collapsed;
        }, correlation);

        var progress = new DispatcherProgress<RdpProgressInfo>(queue, info =>
        {
            if (!IsCurrentLoad(generation))
            {
                return;
            }

            RdpProbeSummaryText.Text = $"{title}：第 {info.Step}/{info.Total} 步 —— {info.Text}";
        }, correlation);

        try
        {
            // 必须在后台线程起步：解锁流程里有注册表写入与 SCM 停启（最长两轮 45 秒等待），
            // 而"不需要下载"这条分支在第一个 await 之前就会走到它们 —— 直接在 UI 线程调用等于界面卡死。
            var result = await Task.Run(() => operation(progress, CancellationToken.None));
            if (!result.Success)
                FailureLog.Write("settings.rdp-operation-rejected", correlation: correlation, code: (int)result.Blocker,
                    observations: result.Steps.Count);
            RunOnUi(queue, () =>
            {
                _rdpBusy = false;
                if (!IsCurrentLoad(generation)) return;
                try { RenderRdpOperationResult(title, result, requiresLoginVerification); }
                finally { SetRdpBusy(false); }
            }, correlation);
        }
        catch (Exception ex)
        {
            FailureLog.Write("settings.rdp-operation", ex, correlation);
            // 服务层设计上不抛异常；真抛出来也要把按钮恢复可点，并把异常本身说清楚
            var detail = $"{ex.GetType().Name}: {ex.Message}";
            RunOnUi(queue, () =>
            {
                _rdpBusy = false;
                VM.AppendLog($"[RDP 解锁] {title} 异常：{detail}");
                if (!IsCurrentLoad(generation)) return;
                SetRdpBusy(false);
                RdpResultBar.Severity = InfoBarSeverity.Error;
                RdpResultBar.Title = title + "：出现未预期错误";
                RdpResultBar.Message = detail;
                RdpResultBar.IsOpen = true;
                SetRdpAction($"{title} 失败：{detail}");
            }, correlation);
        }
    }

    /// <summary>把一次操作的结果画出来：结果条 + 步骤列表 + 用流程内的最终检测刷新四项。</summary>
    private void RenderRdpOperationResult(string title, RdpOperationResult result, bool requiresLoginVerification)
    {
        var loginPending = result.Success && requiresLoginVerification;
        var outcome = loginPending ? "操作完成，登录待验证" : result.Success ? "完成" : "没有全部成功";
        RdpResultBar.Severity = result.Success
            ? InfoBarSeverity.Success
            : HasWarningStep(result.Steps)
                ? InfoBarSeverity.Warning
                : InfoBarSeverity.Error;
        RdpResultBar.Title = $"{title}：{outcome}";
        RdpResultBar.Message = result.Summary;
        // 步骤：页面与运行日志都只记短行，完整明细留在「查看诊断」的报告里
        RdpStepsLines.Children.Clear();
        var needsIni = false;
        foreach (var step in result.Steps)
        {
            needsIni |= step.Key == "ini-required";
            RdpStepsLines.Children.Add(BuildStepLine(step));
            VM.AppendLog($"[RDP 解锁] {step.BriefLine()}");
        }

        RdpSupplementIniButton.Visibility = !result.Success && needsIni && result.Final is { TermsrvVersion.Length: > 0 }
            ? Visibility.Visible
            : Visibility.Collapsed;
        RdpResultBar.IsOpen = true;

        RdpStepsTitle.Text = result.Steps.Count > 0
            ? $"执行步骤（{result.Steps.Count} 步）· 明细见「查看诊断」"
            : "执行步骤";
        RdpStepsPanel.Visibility = result.Steps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // 用流程内部的最终检测刷新四项，不重跑一次检测（重跑可能读到中间态）
        if (result.Final is not null)
        {
            _rdpSnapshot = result.Final;
            RenderRdpSnapshot(result.Final);
        }

        SetRdpAction($"{title}：{outcome} —— {DateTime.Now:HH:mm:ss}");

        VM.AppendLog($"[RDP 解锁] {title}：{outcome}");

        // 失败时把完整报告留一份，用户点「查看诊断」就能拿到逐步现场
        _rdpLastReport = result.FormatReport();
    }

    /// <summary>
    /// 一行步骤。
    /// </summary>
    /// <remarks>
    /// 所有等级统一只画「等级 + 标题」的短行（十个字以内）。本页要回答的是
    /// 「走到第几步、哪一步出事」，不是审计正文；完整说明只留在「查看诊断」的报告里。
    /// 以前 Warn / Fail 会把整段 Detail 直接铺在本页，十几步展开后整列都是长句，
    /// 反而看不清。
    /// </remarks>
    private static FrameworkElement BuildStepLine(RdpStepRecord step)
    {
        var panel = new StackPanel { Spacing = 1 };

        panel.Children.Add(new TextBlock
        {
            Text = step.BriefLine(),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = StepBrush(step.Outcome),
        });

        return panel;
    }

    /// <summary>
    /// 把一行操作反馈写到本页。
    /// </summary>
    /// <remarks>
    /// 调用点散落在多个 await 之后 —— 本工程没在界面线程上装 SynchronizationContext，
    /// 续体可能落在**线程池**上（2026-10-26 那次崩溃就是这条链）。所以这里不假设自己在
    /// 界面线程上，统一经 <see cref="PostUi"/> 投递。
    /// </remarks>
    private void SetRdpAction(string text) => PostUi(() =>
    {
        RdpProbeActionText.Text = text;
        RdpProbeActionText.Visibility = Visibility.Visible;
    });

    /// <summary>
    /// 把一个 UI 动作安全地送到界面线程。
    /// </summary>
    /// <remarks>
    /// 三件事一起做：页面已卸载就丢弃；已在界面线程就地执行；否则投递。
    /// 执行期异常写入运行诊断 —— 这些调用点的上游多是 <c>async void</c>，
    /// 放出去就是未观察异常，而"一行提示没显示出来"远不值得让进程消失。
    /// </remarks>
    private void PostUi(Action action)
    {
        if (_unloaded)
        {
            return;
        }

        var generation = _loadGeneration;
        RunOnUi(DispatcherQueue, () =>
        {
            if (IsCurrentLoad(generation)) action();
        });
    }

    /// <summary>
    /// 在界面线程上跑一段返回 Task 的代码，并把结果带回调用方。
    /// </summary>
    /// <remarks>
    /// 专给「对话框必须在界面线程上创建」用。调用点常常在某个 <c>await</c> 之后，
    /// 而 WinUI 的 <see cref="ContentDialog"/> 从别的线程 new 出来会抛 RPC_E_WRONG_THREAD；
    /// 更糟的是 <see cref="DialogHelper.ShowAsync"/> 会把异常吞掉并返回 <c>None</c> ——
    /// 表现成"按钮点了没反应"，比崩溃还难查。
    /// </remarks>
    private static Task<T> RunOnUiAsync<T>(Microsoft.UI.Dispatching.DispatcherQueue? queue, Func<Task<T>> func)
    {
        if (queue is null || queue.HasThreadAccess)
        {
            return func();
        }

        var tcs = new TaskCompletionSource<T>();

        if (!queue.TryEnqueue(async () =>
            {
                try
                {
                    tcs.TrySetResult(await func());
                }
                catch (Exception ex)
                {
                    FailureLog.Write("settings.ui-async-callback", ex);
                    tcs.TrySetException(ex);
                }
            }))
        {
            FailureLog.Write("settings.ui-async-dispatch-rejected", level: FailureLog.Level.Warning);
            tcs.TrySetException(new InvalidOperationException("界面消息队列已关闭"));
        }

        return tcs.Task;
    }

    private static void SafeUiInvoke(Action action, string? correlation = null)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            FailureLog.Write("settings.ui-callback", ex, correlation);
        }
    }

    /// <summary>
    /// 显式投递到 <see cref="Microsoft.UI.Dispatching.DispatcherQueue"/> 的 <see cref="IProgress{T}"/>。
    /// </summary>
    /// <remarks>
    /// <para>为什么不直接用 <see cref="Progress{T}"/>（2026-10-26 血的教训）：
    /// 它依赖构造时捕获的 <see cref="System.Threading.SynchronizationContext"/>，
    /// 而 WinUI 3 的界面线程上它是 <c>null</c> —— <c>Progress</c> 于是退回线程池，
    /// 回调里碰任何控件都是 RPC_E_WRONG_THREAD，而且回调没有异常接收方，一次进度更新就能掀进程。</para>
    /// <para>为什么回调里要吞异常：进度的调用方是后台流程，它们<b>不</b>会在 Report 外面套 try。
    /// 一条进度没画出来是可忽略的，进程消失不是。</para>
    /// </remarks>
    private sealed class DispatcherProgress<T> : IProgress<T>
    {
        private readonly Microsoft.UI.Dispatching.DispatcherQueue? _queue;
        private readonly Action<T> _action;
        private readonly string? _correlation;
        private int _dispatchRejected;

        public DispatcherProgress(Microsoft.UI.Dispatching.DispatcherQueue? queue, Action<T> action, string? correlation = null)
        {
            _queue = queue;
            _action = action;
            _correlation = correlation;
        }

        public void Report(T value)
        {
            if (_queue is null || _queue.HasThreadAccess)
            {
                SafeUiInvoke(() => _action(value), _correlation);
                return;
            }

            if (!_queue.TryEnqueue(() => SafeUiInvoke(() => _action(value), _correlation)) &&
                System.Threading.Interlocked.Exchange(ref _dispatchRejected, 1) == 0)
                FailureLog.Write("settings.progress-dispatch-rejected", correlation: _correlation, level: FailureLog.Level.Warning);
        }
    }

    /// <summary>结果条用 Warning 还是 Error：有「注意」级步骤时说明不是硬失败，别一律报红。</summary>
    private static bool HasWarningStep(IReadOnlyList<RdpStepRecord> steps)
    {
        foreach (var step in steps)
        {
            if (step.Outcome == RdpStepOutcome.Warn)
            {
                return true;
            }
        }

        return false;
    }

    private static SolidColorBrush StepBrush(RdpStepOutcome outcome) => outcome switch    {
        RdpStepOutcome.Ok => new SolidColorBrush(Color.FromArgb(0xFF, 0x2F, 0xAE, 0x5B)),
        RdpStepOutcome.Warn => new SolidColorBrush(Color.FromArgb(0xFF, 0xC9, 0x9A, 0x00)),
        RdpStepOutcome.Fail => new SolidColorBrush(Color.FromArgb(0xFF, 0xC4, 0x2B, 0x1C)),
        RdpStepOutcome.Skipped => new SolidColorBrush(Color.FromArgb(0xFF, 0x8A, 0x8A, 0x8A)),
        _ => new SolidColorBrush(Color.FromArgb(0xFF, 0x8A, 0x8A, 0x8A)),
    };

    /// <summary>
    /// 「重新观看引导」：以重看模式打开初始化向导 —— 每步都能跳过、不写 completed、关弹窗回设置页。
    /// 与首次启动共用同一个弹窗和同一套真实检测/解锁流程（用户确认重看时第三步真跑）。
    /// </summary>
    private void OnRestartOnboarding(object sender, RoutedEventArgs e)
    {
        var dialog = new InitWizardDialog();
        dialog.Start(VM.CaptureOnboardingConfigSnapshot(), replay: true);
        _ = DialogHelper.ShowAsync(dialog);
    }

    private void SyncMcpControls()
    {
        var prev = _syncing;
        _syncing = true;
        try
        {
            SyncMcpControlsUnsafe();
        }
        finally
        {
            _syncing = prev;
        }
    }

    private void SyncMcpControlsUnsafe()
    {
        var snapshot = VM.CaptureMcpUiSnapshot();
        McpEnabledSwitch.IsOn = snapshot.Enabled;
        McpPortBox.IsEnabled = !snapshot.Locked;
        McpEnabledSwitch.IsEnabled = !snapshot.Locked;
        WindowVideoSwitch.IsOn = snapshot.WindowVideoEnabled;
        WindowVideoFpsBox.IsEnabled = snapshot.WindowVideoEnabled;
        SyncNumberFields();
    }

    private void OnWindowVideoToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing || _unloaded || !IsLoaded || sender is not ToggleSwitch toggle) return;
        var generation = _loadGeneration;
        var correlation = Guid.NewGuid().ToString("N")[..12];
        var result = VM.TryApplyMcpWindowVideo(toggle.IsOn, correlation);
        if (!IsCurrentLoad(generation)) return;
        if (!result.Saved)
        {
            RestoreSettingToggle(toggle, result.Snapshot.WindowVideoEnabled, correlation);
            ShowSaveStatus(false, correlation);
        }
        else if (!result.Applied)
        {
            RestoreSettingToggle(toggle, result.Snapshot.WindowVideoEnabled, correlation);
            ShowSettingsStatus($"连续视频流设置已保存，但应用失败。诊断编号 {correlation}");
        }
        SyncMcpControls();
    }

    private void SaveWindowVideoFps(int fps)
    {
        var generation = _loadGeneration;
        var correlation = Guid.NewGuid().ToString("N")[..12];
        var result = VM.TryApplyMcpWindowVideoFps(fps, correlation);
        if (IsCurrentLoad(generation))
        {
            if (!result.Saved)
                ShowSaveStatus(false, correlation);
            else if (!result.Applied)
                ShowSettingsStatus($"连续视频流帧率已保存，但应用失败。诊断编号 {correlation}");
            SyncMcpControls();
        }
    }

    private void OnMcpEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing || _unloaded || !IsLoaded || sender is not ToggleSwitch toggle) return;
        var snapshot = VM.CaptureMcpUiSnapshot();
        if (snapshot.Enabled == toggle.IsOn)
        {
            SyncMcpControls();
            return;
        }

        var generation = _loadGeneration;
        var correlation = Guid.NewGuid().ToString("N")[..12];
        var result = VM.TryApplyMcpEnabled(toggle.IsOn, correlation);
        if (!IsCurrentLoad(generation)) return;
        if (!result.Saved)
        {
            RestoreSettingToggle(toggle, result.Snapshot.Enabled, correlation);
            ShowSaveStatus(false, correlation);
        }
        else if (!result.Applied)
        {
            RestoreSettingToggle(toggle, result.Snapshot.Enabled, correlation);
            ShowSettingsStatus(result.RolledBack
                ? $"本机 AI 接入未能应用，已恢复原设置。诊断编号 {correlation}"
                : $"本机 AI 接入未能应用，设置未能回退。诊断编号 {correlation}");
            if (result.Error.Length > 0)
                VM.AppendLog($"[MCP] 应用失败：{result.Error} 诊断编号 {correlation}。");
        }
        SyncMcpControls();
    }

    private void SaveMcpPort(int port)
    {
        var generation = _loadGeneration;
        var correlation = Guid.NewGuid().ToString("N")[..12];
        var result = VM.TryApplyMcpPort(port, correlation);
        if (!IsCurrentLoad(generation)) return;
        if (!result.Saved)
            ShowSaveStatus(false, correlation);
        else if (!result.Applied)
        {
            ShowSettingsStatus(result.RolledBack
                ? $"MCP 端口未能应用，已恢复原端口。诊断编号 {correlation}"
                : $"MCP 端口未能应用，设置未能回退。诊断编号 {correlation}");
            if (result.Error.Length > 0)
                VM.AppendLog($"[MCP] 端口应用失败：{result.Error} 诊断编号 {correlation}。");
        }
        SyncMcpControls();
    }

    private void OnCopyMcpEndpoint(object sender, RoutedEventArgs e)
    {
        var url = VM.CaptureMcpUiSnapshot().Endpoint;
        var pkg = new DataPackage();
        pkg.SetText(url);
        Clipboard.SetContent(pkg);
        VM.AppendLog($"[MCP] 已复制接入地址：{url}");
    }
}
