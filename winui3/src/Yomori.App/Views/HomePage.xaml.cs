// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;
using SettingKey = Yomori.ViewModels.MainViewModel.SettingKey;

namespace Yomori.Views;

/// <summary>
/// Collapse Launcher / Starward 风格全屏无界主舞台：
/// 壁纸统一由 <see cref="MainWindow"/> 单实例限宽承载（零页面重复解码、零多图常驻缓存）；
/// 本页仅承载轻量毛玻璃 HUD 卡片、巨型流光启动胶囊、右侧通道头像坞与滑出式快捷编排抽屉。
/// </summary>
public sealed partial class HomePage : Page
{
    internal static bool AutoOpenDrawerOnPreview { get; set; }

    public void OpenQuickDrawerForPreview() => SetQuickDrawerOpen(true, animate: false);

    private bool _isPageActive;
    private bool _showingQueueTab;
    private readonly ViewMotion _hudMotion = new();
    private bool _syncingDrawerSwitches;
    private long _drawerNavigationGeneration;
    private MainViewModel.SettingsReadOnlySnapshot? _drawerDisplayedSettings;
    private readonly Dictionary<SettingKey, bool> _drawerPendingSettings = new();
    private DispatcherQueueTimer? _bannerNoticeTimer;
    private Storyboard? _drawerBoard;

    public HomePage()
    {
        InitializeComponent();
    }

    public MainViewModel VM => App.ViewModel;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (_isPageActive) return;
        _isPageActive = true;
        _drawerNavigationGeneration++;

        VM.PropertyChanged += OnVmPropertyChanged;
        VM.ChannelMenuChanged += OnChannelsOrScopeChanged;
        VM.Channels.CollectionChanged += OnChannelsCollectionChanged;
        VM.ScopeTasks.CollectionChanged += OnScopeTasksCollectionChanged;
        if (App.MainWindow is not null)
        {
            App.MainWindow.WallpaperStateChanged += OnWindowWallpaperStateChanged;
        }

        UpdateHudTabVisuals();
        RefreshAllStageWidgets();
        SyncWallpaperEmptyState();

        if (AutoOpenDrawerOnPreview)
        {
            AutoOpenDrawerOnPreview = false;
            SetQuickDrawerOpen(true, animate: false);
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _isPageActive = false;
        _drawerNavigationGeneration++;
        _drawerDisplayedSettings = null;
        _drawerPendingSettings.Clear();
        VM.ReleaseHomeQuickTasks();
        _bannerNoticeTimer?.Stop();
        _drawerBoard?.Stop();
        _drawerBoard = null;

        VM.PropertyChanged -= OnVmPropertyChanged;
        VM.ChannelMenuChanged -= OnChannelsOrScopeChanged;
        VM.Channels.CollectionChanged -= OnChannelsCollectionChanged;
        VM.ScopeTasks.CollectionChanged -= OnScopeTasksCollectionChanged;
        if (App.MainWindow is not null)
        {
            App.MainWindow.WallpaperStateChanged -= OnWindowWallpaperStateChanged;
        }

        base.OnNavigatedFrom(e);
    }

    // ---------------- 状态监听与刷新 ----------------

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isPageActive)
        {
            return;
        }

        if (e.PropertyName is nameof(MainViewModel.SettingsSnapshot) or nameof(MainViewModel.CalendarModeActive))
        {
            var generation = _drawerNavigationGeneration;
            if (DispatcherQueue.HasThreadAccess) SyncDrawerSwitches();
            else if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (_isPageActive && generation == _drawerNavigationGeneration) SyncDrawerSwitches();
            }))
                FailureLog.Write("home.drawer-settings-refresh", level: FailureLog.Level.Warning);
            return;
        }

        if (e.PropertyName is nameof(MainViewModel.Channels))
        {
            VM.Channels.CollectionChanged -= OnChannelsCollectionChanged;
            VM.Channels.CollectionChanged += OnChannelsCollectionChanged;
            RefreshAllStageWidgets();
            return;
        }

        if (e.PropertyName is nameof(MainViewModel.SelectedScope)
            or nameof(MainViewModel.ScopeOwnerText)
            or nameof(MainViewModel.StatsAverageText)
            or nameof(MainViewModel.IsRunning)
            or nameof(MainViewModel.CanPause)
            or nameof(MainViewModel.PanelCurrentTask)
            or nameof(MainViewModel.PanelProgressText))
        {
            RefreshAllStageWidgets();
        }
    }

    private void OnChannelsOrScopeChanged(object? sender, EventArgs e)
    {
        if (_isPageActive)
        {
            RefreshAllStageWidgets();
        }
    }

    private void OnChannelsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_isPageActive)
        {
            RefreshAllStageWidgets();
        }
    }

    private void OnScopeTasksCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_isPageActive)
        {
            RefreshTaskListsAndCta();
        }
    }

    private void OnWindowWallpaperStateChanged(object? sender, EventArgs e)
    {
        if (_isPageActive)
        {
            SyncWallpaperEmptyState();
        }
    }

    private void SyncWallpaperEmptyState()
    {
        var hasWallpaper = App.MainWindow?.HasWindowWallpaper ?? true;
        EmptyWallpaperCard.Visibility = hasWallpaper ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshAllStageWidgets()
    {
        RefreshChannelsAndDock();
        RefreshTaskListsAndCta();
        RefreshRunningState();
        SyncDrawerSwitches();

        var avg = VM.StatsAverageText;
        HomeAvgDurationText.Text = string.IsNullOrWhiteSpace(avg) || avg == "—"
            ? "均耗 —"
            : $"均耗 {avg}";
    }

    // ---------------- 左下角 HUD 微标签切换 ----------------

    private void OnHudTabChannelsClicked(object sender, RoutedEventArgs e)
    {
        if (!_showingQueueTab) return;
        _showingQueueTab = false;
        UpdateHudTabVisuals();
        _hudMotion.Show(HudChannelsScroller);
    }

    private void OnHudTabQueueClicked(object sender, RoutedEventArgs e)
    {
        if (_showingQueueTab) return;
        _showingQueueTab = true;
        UpdateHudTabVisuals();
        _hudMotion.Show(HudQueueScroller);
    }

    private void OnHudManageLinkClicked(object sender, RoutedEventArgs e)
    {
        VM.Navigate(_showingQueueTab ? TaskDestination : "channel-mgmt");
    }

    private static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);

    private void UpdateHudTabVisuals()
    {
        var resources = Application.Current.Resources;
        var activeBg = (Brush)resources["YomoriAccentTintBrush"];
        var activeFg = (Brush)resources["YomoriUiAccentBrush"];
        var idleFg = (Brush)resources["YomoriTextSecondaryBrush"];

        HudTabChannelsBtn.Background = _showingQueueTab ? TransparentBrush : activeBg;
        HudTabChannelsBtn.Foreground = _showingQueueTab ? idleFg : activeFg;
        HudTabChannelsBtn.BorderThickness = new Thickness(0);

        HudTabQueueBtn.Background = _showingQueueTab ? activeBg : TransparentBrush;
        HudTabQueueBtn.Foreground = _showingQueueTab ? activeFg : idleFg;
        HudTabQueueBtn.BorderThickness = new Thickness(0);

        HudChannelsScroller.Visibility = _showingQueueTab ? Visibility.Collapsed : Visibility.Visible;
        HudQueueScroller.Visibility = _showingQueueTab ? Visibility.Visible : Visibility.Collapsed;
        HudManageLinkText.Text = _showingQueueTab ? "编排" : "管理";
    }

    // ---------------- 会话通道行 + 右侧竖向通道头像坞 ----------------

    private void RefreshChannelsAndDock()
    {
        HomeChannelRows.Children.Clear();
        RightAvatarStrip.Children.Clear();
        var resources = Application.Current.Resources;

        if (VM.Channels.Count == 0)
        {
            var addBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 8, 12, 8),
                Content = "+ 新建首条后台通道账户",
            };
            addBtn.Click += OnOpenChannels;
            HomeChannelRows.Children.Add(addBtn);
            RightChannelDock.Visibility = Visibility.Collapsed;
            return;
        }

        RightChannelDock.Visibility = Visibility.Visible;

        foreach (var ch in VM.Channels)
        {
            var embedClient = VM.GetSurfaceClient(ch.Id);
            var mstscaxState = VM.MstscaxState(ch.Id);
            var mstscaxLoggedIn = VM.GetMstscaxSurface(ch.Id)?.IsLoginComplete == true;
            var connected = embedClient?.State == RdpClientState.Connected || mstscaxLoggedIn;
            var loginPending = mstscaxState == MstscaxSurfaceState.Connected && !mstscaxLoggedIn;
            var connecting = embedClient?.State == RdpClientState.Connecting
                             || mstscaxState == MstscaxSurfaceState.Connecting;

            var dotBrush = (Brush)resources[connected
                ? "YomoriSuccessBrush"
                : connecting || loginPending
                    ? "YomoriWarningBrush"
                    : ch.Enabled ? "YomoriUiAccentBrush" : "YomoriIdleDecorBrush"];

            var stateWord = mstscaxLoggedIn ? "已登录" : connected ? "已连接"
                : loginPending ? "登录待确认" : connecting ? "连接中" : ch.Enabled ? "已启用" : "已停用";
            var channelId = ch.Id;

            // 1. 左下角紧凑行
            var rowGrid = new Grid { ColumnSpacing = 8, Padding = new Thickness(6, 4, 4, 4) };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Ellipse
            {
                Width = 7,
                Height = 7,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = dotBrush,
            };
            Grid.SetColumn(dot, 0);
            rowGrid.Children.Add(dot);

            var nameStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            nameStack.Children.Add(new TextBlock
            {
                Text = ch.DisplayName,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)resources["YomoriTextPrimaryBrush"],
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            nameStack.Children.Add(new TextBlock
            {
                Text = stateWord,
                FontSize = 11.5,
                Foreground = (Brush)resources["YomoriTextTertiaryBrush"],
                VerticalAlignment = VerticalAlignment.Center,
            });
            Grid.SetColumn(nameStack, 1);
            rowGrid.Children.Add(nameStack);

            var screenBtn = new Button
            {
                Height = 24,
                Padding = new Thickness(9, 0, 9, 0),
                CornerRadius = new CornerRadius(12),
                FontSize = 11.5,
                Content = "画面 ↗",
            };
            screenBtn.Click += (_, _) => VM.Navigate("ch:" + channelId);
            Grid.SetColumn(screenBtn, 2);
            rowGrid.Children.Add(screenBtn);

            HomeChannelRows.Children.Add(rowGrid);

            // 2. 右侧 Collapse 风圆形通道头像胶囊
            var monogram = BuildMonogram(ch.DisplayName);
            var avatarHost = new Grid { Width = 34, Height = 34 };
            var avatarBtn = new Button
            {
                Width = 34,
                Height = 34,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(17),
                Background = (Brush)resources["YomoriSurface2Brush"],
                BorderBrush = connected ? (Brush)resources["YomoriSuccessBrush"] : (Brush)resources["YomoriSemanticBorderBrush"],
                BorderThickness = new Thickness(1),
                Content = new TextBlock
                {
                    Text = monogram,
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    Foreground = (Brush)resources["YomoriTextPrimaryBrush"],
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            ToolTipService.SetToolTip(avatarBtn, $"{ch.DisplayName} · {stateWord}（点击进入单通道实时画面）");
            avatarBtn.Click += (_, _) => VM.Navigate("ch:" + channelId);
            avatarHost.Children.Add(avatarBtn);

            avatarHost.Children.Add(new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = dotBrush,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 1, 1),
                IsHitTestVisible = false,
            });
            RightAvatarStrip.Children.Add(avatarHost);
        }
    }

    private static string BuildMonogram(string? name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return "CH";
        }

        // 若格式如「Gamer · 绝区零 / 终末地」，优先取分隔符右侧首个游戏简称字符（如「绝」「星」）
        var dotIdx = trimmed.IndexOf('·');
        if (dotIdx >= 0 && dotIdx + 1 < trimmed.Length)
        {
            var suffix = trimmed[(dotIdx + 1)..].Trim();
            if (suffix.Length > 0)
            {
                return suffix[..1].ToUpperInvariant();
            }
        }

        // 若末尾带数字编号（如 Gamer2），取首字母 + 尾号（G2）以区分多通道
        if (trimmed.Length >= 2 && char.IsDigit(trimmed[^1]))
        {
            return (char.ToUpperInvariant(trimmed[0]).ToString() + trimmed[^1]);
        }

        return trimmed[0] > 127
            ? trimmed[..1]
            : (trimmed.Length <= 2 ? trimmed.ToUpperInvariant() : trimmed[..2].ToUpperInvariant());
    }

    // ---------------- 待跑队列与快捷抽屉任务列表 ----------------

    private void RefreshTaskListsAndCta()
    {
        HomeQuickTaskRows.Children.Clear();
        DrawerTaskRows.Children.Clear();
        if (VM.CalendarModeActive)
        {
            ShowCalendarTasks();
            return;
        }

        HeroStartLabel.Text = "一键开始日常";
        DrawerTasksLabel.Text = "完整任务编排";
        ToolTipService.SetToolTip(HeroLaunchButton, "按已启用通道与脚本队列在后台开始执行");
        var resources = Application.Current.Resources;
        var tasks = VM.CaptureHomeQuickTasks();

        var enabledCount = tasks.Count(t => t.Enabled);
        HeroTaskCountText.Text = tasks.Count == 0 ? "待添加" : $"{enabledCount} 项就绪";
        DrawerScopeHeaderText.Text = string.IsNullOrWhiteSpace(VM.ScopeOwnerText)
            ? "当前脚本队列"
            : $"{VM.ScopeOwnerText} · 脚本队列";
        DrawerScopeCountText.Text = $"{enabledCount} / {tasks.Count} 启用";

        if (tasks.Count == 0)
        {
            HomeQuickTaskRows.Children.Add(CreateAddTaskPlaceholderButton());
            DrawerTaskRows.Children.Add(CreateAddTaskPlaceholderButton());
            return;
        }

        foreach (var task in tasks)
        {
            HomeQuickTaskRows.Children.Add(BuildQuickTaskRow(task, resources, compact: true));
            DrawerTaskRows.Children.Add(BuildQuickTaskRow(task, resources, compact: false));
        }
    }

    private string TaskDestination => VM.CalendarModeActive ? "date-orchestration" : "tasks";

    private void ShowCalendarTasks()
    {
        HeroStartLabel.Text = DrawerTasksLabel.Text = "查看今日安排";
        DrawerScopeHeaderText.Text = "今日日历";
        ToolTipService.SetToolTip(HeroLaunchButton, "查看今天的时段与通道，确认后再启动");
        try
        {
            var today = VM.CaptureHomeCalendar();
            var count = today.Count;
            foreach (var caption in today.Rows) AddRow(caption);
            HeroTaskCountText.Text = DrawerScopeCountText.Text = $"{count} 项安排";
            if (count == 0) AddRow("今日暂无安排，点击编排");
        }
        catch (Exception ex)
        {
            FailureLog.Write("home.calendar", ex);
            HeroTaskCountText.Text = DrawerScopeCountText.Text = "日历读取失败";
            AddRow("打开今日安排检查");
        }

        void AddRow(string text)
        {
            foreach (var panel in new[] { HomeQuickTaskRows, DrawerTaskRows })
            {
                var row = new Button
                {
                    Content = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis },
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                };
                ToolTipService.SetToolTip(row, text);
                row.Click += OnOpenTasks;
                panel.Children.Add(row);
            }
        }
    }

    private Button CreateAddTaskPlaceholderButton()
    {
        var btn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 8, 12, 8),
            Content = "+ 添加日常自动化脚本",
        };
        btn.Click += OnOpenTasks;
        return btn;
    }

    private UIElement BuildQuickTaskRow(MainViewModel.HomeQuickTaskView task, ResourceDictionary resources, bool compact)
    {
        var row = new Grid
        {
            ColumnSpacing = 8,
            Padding = compact ? new Thickness(4, 2, 4, 2) : new Thickness(6, 5, 6, 5),
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var check = new CheckBox
        {
            MinWidth = 0,
            Padding = new Thickness(0),
            IsChecked = task.Enabled,
            IsEnabled = !VM.IsRunning && task.CanToggleEnabled,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var generation = _drawerNavigationGeneration;
        check.Click += (s, _) =>
        {
            if (s is not CheckBox cb)
            {
                return;
            }
            var desired = cb.IsChecked == true;
            if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isPageActive || generation != _drawerNavigationGeneration) return;
                var saved = VM.SetHomeQuickTaskEnabled(task.Token, task.Enabled, desired, Guid.NewGuid().ToString("N"));
                if (!_isPageActive || generation != _drawerNavigationGeneration) return;
                if (!saved) ShowWallpaperToast(DispatcherQueue, "任务开关未保存，已恢复当前值。");
                RefreshTaskListsAndCta();
            }))
                RefreshTaskListsAndCta();
        };
        Grid.SetColumn(check, 0);
        row.Children.Add(check);

        var title = new TextBlock
        {
            Text = task.DisplayName,
            FontSize = compact ? 12.5 : 13,
            Foreground = (Brush)resources[task.Enabled ? "YomoriTextPrimaryBrush" : "YomoriTextTertiaryBrush"],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(title, 1);
        row.Children.Add(title);

        return row;
    }

    // ---------------- 主启动胶囊与运行态切换 ----------------

    private void RefreshRunningState()
    {
        var running = VM.IsRunning;
        HeroIdleBar.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        HeroRunningBar.Visibility = running ? Visibility.Visible : Visibility.Collapsed;

        if (!running)
        {
            return;
        }

        var current = VM.PanelCurrentTask;
        HeroRunningTaskText.Text = string.IsNullOrWhiteSpace(current) || current is "—" or "－"
            ? "正在调度队列…"
            : current;
        HeroRunningProgressText.Text = VM.PanelProgressText;

        var done = 0;
        var total = 0;
        foreach (var s in VM.Sessions)
        {
            done += s.Progress;
            total += s.Total;
        }
        HeroRunningProgressBar.Value = total > 0 ? Math.Clamp((double)done / total, 0d, 1d) : 0d;

        var paused = !VM.CanPause;
        HeroPauseResumeGlyph.Glyph = paused ? "\uE768" : "\uE769";
        HeroPauseResumeText.Text = paused ? "继续" : "暂停";
    }

    private void OnHeroStartClicked(object sender, RoutedEventArgs e)
    {
        if (VM.CanStart)
        {
            VM.Start();
            RefreshRunningState();
        }
    }

    private void OnHeroPauseResumeClicked(object sender, RoutedEventArgs e)
    {
        if (!VM.IsRunning)
        {
            return;
        }

        if (VM.CanPause)
        {
            VM.Pause();
        }
        else
        {
            VM.Resume();
        }
        RefreshRunningState();
    }

    private void OnHeroStopClicked(object sender, RoutedEventArgs e)
    {
        App.MainWindow?.RetryStop();
    }

    // ---------------- 右侧滑出式毛玻璃快捷抽屉 ----------------

    private void OnToggleQuickDrawerClicked(object sender, RoutedEventArgs e)
    {
        SetQuickDrawerOpen(HomeQuickDrawer.Visibility != Visibility.Visible, animate: true);
    }

    private void OnCloseQuickDrawerClicked(object sender, RoutedEventArgs e)
    {
        SetQuickDrawerOpen(false, animate: true);
    }

    private void SetQuickDrawerOpen(bool open, bool animate)
    {
        _drawerBoard?.Stop();
        _drawerBoard = null;

        if (!open)
        {
            HomeQuickDrawer.Visibility = Visibility.Collapsed;
            HomeQuickDrawer.Opacity = 1;
            HomeQuickDrawer.RenderTransform = null;
            RightChannelDock.Visibility = VM.Channels.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        RightChannelDock.Visibility = Visibility.Collapsed;
        SyncDrawerSwitches();
        RefreshTaskListsAndCta();
        HomeQuickDrawer.Visibility = Visibility.Visible;

        if (!animate)
        {
            HomeQuickDrawer.Opacity = 1;
            HomeQuickDrawer.RenderTransform = null;
            return;
        }

        var transform = new CompositeTransform { TranslateX = 36 };
        HomeQuickDrawer.RenderTransform = transform;
        HomeQuickDrawer.Opacity = 0;

        var duration = new Duration(TimeSpan.FromMilliseconds(200));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var fade = new DoubleAnimation { To = 1, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(fade, HomeQuickDrawer);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var slide = new DoubleAnimation
        {
            To = 0,
            Duration = duration,
            EasingFunction = ease,
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "TranslateX");

        var board = new Storyboard();
        board.Children.Add(fade);
        board.Children.Add(slide);
        board.Completed += (_, _) =>
        {
            _drawerBoard = null;
            board.Stop();
            if (HomeQuickDrawer.IsLoaded)
            {
                HomeQuickDrawer.Opacity = 1;
                HomeQuickDrawer.RenderTransform = null;
            }
        };
        _drawerBoard = board;
        board.Begin();
    }

    private void SyncDrawerSwitches()
    {
        if (!_isPageActive) return;
        var snapshot = VM.SettingsSnapshot;
        var calendar = VM.CalendarModeActive;
        var wasSyncing = _syncingDrawerSwitches;
        _syncingDrawerSwitches = true;
        try
        {
            _drawerDisplayedSettings = snapshot;
            DrawerShutdownSwitch.IsOn = _drawerPendingSettings.GetValueOrDefault(SettingKey.ShutdownAfterDone, snapshot.ShutdownAfterDone);
            DrawerAutoStartSwitch.IsEnabled = !calendar;
            DrawerAutoStartLabel.Text = calendar ? "日历模式下停用旧版自启" : "启动软件后自动开跑";
            DrawerAutoStartSwitch.IsOn = !calendar && _drawerPendingSettings.GetValueOrDefault(SettingKey.AutoStartTasks, snapshot.AutoStartTasks);
            DrawerTrimRamSwitch.IsOn = _drawerPendingSettings.GetValueOrDefault(SettingKey.TrimWorkingSetOnIdle, snapshot.TrimWorkingSetOnIdle);
        }
        finally
        {
            _syncingDrawerSwitches = wasSyncing;
        }
    }

    private void OnDrawerShutdownToggled(object sender, RoutedEventArgs e) =>
        RequestDrawerSetting(SettingKey.ShutdownAfterDone, sender);

    private void OnDrawerAutoStartToggled(object sender, RoutedEventArgs e) =>
        RequestDrawerSetting(SettingKey.AutoStartTasks, sender);

    private void OnDrawerTrimRamToggled(object sender, RoutedEventArgs e) =>
        RequestDrawerSetting(SettingKey.TrimWorkingSetOnIdle, sender);

    private void RequestDrawerSetting(SettingKey key, object sender)
    {
        if (!_isPageActive || _syncingDrawerSwitches || sender is not ToggleSwitch toggle ||
            _drawerDisplayedSettings is not { } displayed) return;
        if (_drawerPendingSettings.ContainsKey(key) ||
            (key == SettingKey.AutoStartTasks && VM.CalendarModeActive))
        {
            SyncDrawerSwitches();
            return;
        }

        var (actual, revision) = key switch
        {
            SettingKey.ShutdownAfterDone => (displayed.ShutdownAfterDone, displayed.ShutdownAfterDoneRevision),
            SettingKey.AutoStartTasks => (displayed.AutoStartTasks, displayed.AutoStartTasksRevision),
            SettingKey.TrimWorkingSetOnIdle => (displayed.TrimWorkingSetOnIdle, displayed.TrimWorkingSetOnIdleRevision),
            _ => throw new ArgumentOutOfRangeException(nameof(key)),
        };
        var requested = toggle.IsOn;
        if (requested == actual) return;
        var generation = _drawerNavigationGeneration;
        var command = new MainViewModel.SetSettingsBooleanCommand(key, requested, revision, Guid.NewGuid().ToString("N"));
        _drawerPendingSettings.Add(key, requested);
        // Trim 必须立即取消待执行回收，不得排在已到期的 Tick 后。
        if (key == SettingKey.TrimWorkingSetOnIdle)
        {
            SubmitDrawerSetting(command, generation);
            return;
        }
        if (!DispatcherQueue.TryEnqueue(() => SubmitDrawerSetting(command, generation)))
        {
            _drawerPendingSettings.Remove(key);
            SyncDrawerSwitches();
            FailureLog.Write("home.drawer-settings-dispatch", correlation: command.RequestId, level: FailureLog.Level.Warning);
        }
    }

    private void SubmitDrawerSetting(MainViewModel.SetSettingsBooleanCommand command, long generation)
    {
        if (!_isPageActive || generation != _drawerNavigationGeneration) return;
        try
        {
            if (command.Key == SettingKey.AutoStartTasks && VM.CalendarModeActive) return;
            var result = VM.SetSettingsBoolean(command);
            if (!result.Saved && _isPageActive && generation == _drawerNavigationGeneration)
                ShowWallpaperToast(DispatcherQueue, result.Error);
        }
        catch (Exception error)
        {
            FailureLog.Write("home.drawer-settings", error, command.RequestId);
        }
        finally
        {
            if (_isPageActive && generation == _drawerNavigationGeneration)
            {
                _drawerPendingSettings.Remove(command.Key);
                SyncDrawerSwitches(); // 重新读取实际值和修订号，而不是显示请求值。
            }
        }
    }

    // ---------------- 页面导航与壁纸右键菜单 ----------------

    private void OnOpenTasks(object sender, RoutedEventArgs e) => VM.Navigate(TaskDestination);

    private void OnOpenStats(object sender, RoutedEventArgs e) => VM.Navigate("stats");

    private void OnOpenChannels(object sender, RoutedEventArgs e) => VM.Navigate("channel-mgmt");

    private void OnOpenMultiView(object sender, RoutedEventArgs e) => VM.Navigate("channels");

    private void OnOpenSettings(object sender, RoutedEventArgs e) => VM.Navigate("settings");

    private void OnStageContextMenuOpening(object sender, object e)
    {
        var pinned = VM.WindowWallpaperPath.Length > 0;
        StageShuffleItem.IsEnabled = !pinned;
        StageRestoreRandomItem.IsEnabled = pinned;
    }

    private async void OnShuffleWallpaperClicked(object sender, RoutedEventArgs e) =>
        await RunWallpaperCommandAsync(
            () => App.MainWindow?.ShuffleWallpaperAsync() ?? Task.FromResult(false),
            "已切换全屏壁纸");

    private async void OnPinWallpaperClicked(object sender, RoutedEventArgs e) =>
        await RunWallpaperCommandAsync(
            () => App.MainWindow?.PickPinnedWallpaperAsync() ?? Task.FromResult(false),
            toast: null);

    private async void OnRestoreRandomWallpaperClicked(object sender, RoutedEventArgs e) =>
        await RunWallpaperCommandAsync(
            () => App.MainWindow?.RestoreRandomWallpaperAsync() ?? Task.FromResult(false),
            "已恢复随机壁纸轮换");

    /// <summary>
    /// 壁纸命令的统一出口。
    /// <para>两个作用：① 异常就地收口 —— 这几个都是 <c>async void</c>，漏出去就是未处理异常直接掀进程
    /// （2026-12-04 实测：点「换一张随机壁纸」→ InfoBar 跨线程 → 0x8001010E → 0xE0434352）；
    /// ② 提示由 <see cref="ShowWallpaperToast"/> 自己判断线程，调用方不必关心 await 之后落在哪。</para>
    /// </summary>
    private async Task RunWallpaperCommandAsync(Func<Task<bool>> command, string? toast)
    {
        var queue = DispatcherQueue;
        try
        {
            if (await command() && toast is not null)
            {
                ShowWallpaperToast(queue, toast);
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("home.wallpaper-command", ex);
        }
    }

    private void OnOpenBannerFolder(object sender, RoutedEventArgs e) =>
        App.MainWindow?.OpenWallpaperFolder();

    private void ShowWallpaperToast(Microsoft.UI.Dispatching.DispatcherQueue queue, string message)
    {
        // 续体可能在非 UI 线程（本工程界面线程没有 SynchronizationContext）：
        // InfoBar 是 DependencyObject，跨线程 set_Message 直接 0x8001010E。
        if (!queue.HasThreadAccess)
        {
            if (!queue.TryEnqueue(() =>
                {
                    try { ShowWallpaperToast(queue, message); }
                    catch (Exception error) { FailureLog.Write("home.wallpaper-toast", error); }
                }))
                FailureLog.Write("home.wallpaper-toast-dispatch-rejected", level: FailureLog.Level.Warning);
            return;
        }

        if (!BannerNoticeBar.IsLoaded) return;
        _bannerNoticeTimer?.Stop();
        BannerNoticeBar.Message = message;
        BannerNoticeBar.IsOpen = true;
        _bannerNoticeTimer = queue.CreateTimer();
        _bannerNoticeTimer.Interval = TimeSpan.FromSeconds(1.8);
        _bannerNoticeTimer.IsRepeating = false;
        _bannerNoticeTimer.Tick += (timer, _) =>
        {
            timer.Stop();
            BannerNoticeBar.IsOpen = false;
        };
        _bannerNoticeTimer.Start();
    }
}
