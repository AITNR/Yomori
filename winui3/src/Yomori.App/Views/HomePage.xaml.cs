// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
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
using SettingKey = Yomori.ViewModels.SettingKey;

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
    private IDisposable? _homeChannelsSubscription;
    private bool _showingQueueTab;
    private readonly ViewMotion _hudMotion = new();
    private bool _syncingDrawerSwitches;
    private long _drawerNavigationGeneration;
    private SettingsReadOnlySnapshot? _drawerDisplayedSettings;
    private readonly Dictionary<SettingKey, bool> _drawerPendingSettings = new();
    private DispatcherQueueTimer? _bannerNoticeTimer;
    private Storyboard? _drawerBoard;

    public HomePage()
    {
        InitializeComponent();
        if (Program.HostWorkspace.HasValue)
        {
            StageRoot.ContextFlyout = null;
            HeroQuickGearButton.Visibility = BottomQuickDrawerChip.Visibility = HeroPauseResumeBtn.Visibility = Visibility.Collapsed;
            HeroStopLabel.Text = "查看运行";
            HeroStopIcon.Glyph = "";
            HeroStopButton.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            Grid.SetColumn(HeroStopButton, 0);
            Grid.SetColumnSpan(HeroStopButton, 2);
            Unloaded += OnWorkspaceUnloaded;
        }
    }

    public HomePageModel VM => App.Home;

    private void OnWorkspaceUnloaded(object sender, RoutedEventArgs e)
    {
        // Closing a secondary window does not navigate away from its root Frame.
        DeactivateHome();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (_isPageActive) return;
        _isPageActive = true;
        _drawerNavigationGeneration++;

        VM.PropertyChanged += OnVmPropertyChanged;
        VM.ChannelMenuChanged += OnChannelsOrScopeChanged;
        _homeChannelsSubscription = VM.WatchHomeChannels(OnChannelsCollectionChanged);
        if (App.MainWindow is not null)
        {
            App.MainWindow.WallpaperStateChanged += OnWindowWallpaperStateChanged;
        }

        UpdateHudTabVisuals();
        RefreshAllStageWidgets();
        SyncWallpaperEmptyState();

        if (!VM.IsWorkspace && AutoOpenDrawerOnPreview)
        {
            AutoOpenDrawerOnPreview = false;
            SetQuickDrawerOpen(true, animate: false);
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        DeactivateHome();
        base.OnNavigatedFrom(e);
    }

    private void DeactivateHome()
    {
        if (!_isPageActive) return;
        _isPageActive = false;
        _hudMotion.Stop();
        _drawerNavigationGeneration++;
        _drawerDisplayedSettings = null;
        _drawerPendingSettings.Clear();
        _bannerNoticeTimer?.Stop();
        _drawerBoard?.Stop();
        _drawerBoard = null;

        VM.PropertyChanged -= OnVmPropertyChanged;
        VM.ChannelMenuChanged -= OnChannelsOrScopeChanged;
        _homeChannelsSubscription?.Dispose();
        _homeChannelsSubscription = null;
        if (App.MainWindow is not null)
        {
            App.MainWindow.WallpaperStateChanged -= OnWindowWallpaperStateChanged;
        }
    }

    // ---------------- 状态监听与刷新 ----------------

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isPageActive)
        {
            return;
        }

        if (e.PropertyName is nameof(HomePageModel.SettingsSnapshot) or nameof(HomePageModel.CalendarModeActive))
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

        if (e.PropertyName is nameof(PageChange.Channels))
        {
            _homeChannelsSubscription?.Dispose();
            _homeChannelsSubscription = VM.WatchHomeChannels(OnChannelsCollectionChanged);
            RefreshAllStageWidgets();
            return;
        }

        if (e.PropertyName is nameof(HomePageModel.StatsAverageText)
            or nameof(HomePageModel.IsRunning)
            or nameof(HomePageModel.CanPause)
            or nameof(HomePageModel.PanelCurrentTask)
            or nameof(HomePageModel.PanelProgressText))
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

    private void OnChannelsCollectionChanged()
    {
        if (_isPageActive)
        {
            RefreshAllStageWidgets();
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

        var channels = VM.CaptureHomeChannels();
        if (channels.Count == 0)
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

        foreach (var ch in channels)
        {
            var mstscaxLoggedIn = ch.MstscaxLoggedIn;
            var connected = ch.Connected;
            var loginPending = ch.LoginPending;
            var connecting = ch.Connecting;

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
            ToolTipService.SetToolTip(avatarBtn, VM.IsWorkspace ? $"{ch.DisplayName} · {stateWord}（查看画面选项）" : $"{ch.DisplayName} · {stateWord}（点击进入单通道实时画面）");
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
        ShowCalendarTasks();
    }

    private string TaskDestination => "date-orchestration";

    private void ShowCalendarTasks()
    {
        HeroStartLabel.Text = VM.IsWorkspace ? "选择今日时段" : "执行今日安排";
        DrawerTasksLabel.Text = "查看今日安排";
        DrawerScopeHeaderText.Text = "今日日历";
        ToolTipService.SetToolTip(HeroLaunchButton, VM.IsWorkspace ? "回到工作区选择时段，确认后再启动" : "按今天所选编排执行；只启动通过预检的通道");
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

        HeroRunningProgressBar.Value = VM.ProgressFraction;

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
        if (VM.IsWorkspace) VM.Navigate("running");
        else App.MainWindow?.RetryStop();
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
            RightChannelDock.Visibility = VM.HasHomeChannels ? Visibility.Visible : Visibility.Collapsed;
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
        if (VM.IsWorkspace) return;
        var snapshot = VM.SettingsSnapshot;
        var wasSyncing = _syncingDrawerSwitches;
        _syncingDrawerSwitches = true;
        try
        {
            _drawerDisplayedSettings = snapshot;
            DrawerShutdownSwitch.IsOn = _drawerPendingSettings.GetValueOrDefault(SettingKey.ShutdownAfterDone, snapshot.ShutdownAfterDone);
            DrawerTrimRamSwitch.IsOn = _drawerPendingSettings.GetValueOrDefault(SettingKey.TrimWorkingSetOnIdle, snapshot.TrimWorkingSetOnIdle);
        }
        finally
        {
            _syncingDrawerSwitches = wasSyncing;
        }
    }

    private void OnDrawerShutdownToggled(object sender, RoutedEventArgs e) =>
        RequestDrawerSetting(SettingKey.ShutdownAfterDone, sender);

    private void OnDrawerTrimRamToggled(object sender, RoutedEventArgs e) =>
        RequestDrawerSetting(SettingKey.TrimWorkingSetOnIdle, sender);

    private void RequestDrawerSetting(SettingKey key, object sender)
    {
        if (!_isPageActive || _syncingDrawerSwitches || sender is not ToggleSwitch toggle ||
            _drawerDisplayedSettings is not { } displayed) return;
        if (_drawerPendingSettings.ContainsKey(key))
        {
            SyncDrawerSwitches();
            return;
        }

        var (actual, revision) = key switch
        {
            SettingKey.ShutdownAfterDone => (displayed.ShutdownAfterDone, displayed.ShutdownAfterDoneRevision),
            SettingKey.TrimWorkingSetOnIdle => (displayed.TrimWorkingSetOnIdle, displayed.TrimWorkingSetOnIdleRevision),
            _ => throw new ArgumentOutOfRangeException(nameof(key)),
        };
        var requested = toggle.IsOn;
        if (requested == actual) return;
        var generation = _drawerNavigationGeneration;
        var command = new SetSettingsBooleanCommand(key, requested, revision, Guid.NewGuid().ToString("N"));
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

    private void SubmitDrawerSetting(SetSettingsBooleanCommand command, long generation)
    {
        if (!_isPageActive || generation != _drawerNavigationGeneration) return;
        try
        {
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
