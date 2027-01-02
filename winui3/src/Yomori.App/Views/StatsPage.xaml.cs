using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.UI;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class StatsPage : Page
{
    private readonly IStatsPage? _workspaceSource;
    internal IStatsPage VM => _workspaceSource ?? App.Stats;

    private RuntimeStatsTrend _trend = new(Array.Empty<RuntimeStatsRun>());
    private DateTime _selectedDate = DateTime.Today;
    private const string AllSources = "全部";
    private const double PlotHeight = 104;

    private readonly List<(Border Line, TextBlock Label)> _trendTicks = new();
    private readonly Dictionary<DateTime, Button> _trendButtons = new();
    private readonly Border _trendSelection = new() { IsHitTestVisible = false, CornerRadius = new CornerRadius(4) };
    private DateTime _trendSelectedDate;
    private double _trendMaxSeconds;
    private DispatcherQueueTimer? _refreshStatusTimer;
    private bool _active;
    private bool _updatingSources;
    private bool _manualRefresh;
    private bool _showingErrorScreenshot;

    public StatsPage() : this(null) { }
    internal StatsPage(IStatsPage? source)
    {
        _workspaceSource = source;
        InitializeComponent();
        if (source != null) PageHelp.Visibility = StatsFolderAction.Visibility = BridgeFolderAction.Visibility = Visibility.Collapsed;
        var wheelHandler = new PointerEventHandler(OnTimelinePointerWheelChanged);
        TimelineLanes.AddHandler(UIElement.PointerWheelChangedEvent, wheelHandler, true);
        TimelineLanes.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnTimelinePointerMoved), true);
        TimelineAxis.Background = Rgb(0, 0, 0, 0);
        TimelineAxis.AddHandler(UIElement.PointerWheelChangedEvent, wheelHandler, true);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_active) return;
        _active = true;
        VM.StatsUpdated += OnStatsUpdated;
        VM.StatsRefreshFailed += OnStatsRefreshFailed;
        if (_workspaceSource == null) StartTimelineAnalysis();
        if (VM.HasStatsTimeline) OnStatsUpdated();
        else
        {
            CountText.Text = AverageText.Text = TotalText.Text = "—";
            ShowLoading();
        }
        RevealStatsElement(StatsMetrics, 180, offset: 5, opacity: 0);
        RevealStatsElement(StatsTimelineCard, 180, offset: 5, opacity: 0, delay: 20);
        RevealStatsElement(StatsTrendCard, 180, offset: 5, opacity: 0, delay: 40);
        VM.RefreshStats();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        CloseErrorPreview();
        EndTimelinePan();
        VM.StatsUpdated -= OnStatsUpdated;
        VM.StatsRefreshFailed -= OnStatsRefreshFailed;
        VM.ReleaseUnusedTimeline();
        LoadStatusText.Visibility = Visibility.Collapsed;
        _active = false;
        if (_workspaceSource == null) StopTimelineAnalysis();
        StopAllStatsMotion();
        _statsRefreshDeferred = false;
        _manualRefresh = false;
        _refreshStatusTimer?.Stop();
        RefreshStatusText.Visibility = Visibility.Collapsed;
    }

    private void ShowLoading()
    {
        _refreshStatusTimer?.Stop();
        RefreshStatusText.Visibility = Visibility.Collapsed;
        LoadStatusText.Text = "正在读取记录…";
        LoadStatusText.Visibility = Visibility.Visible;
    }

    private void OnStatsRefreshFailed()
    {
        if (!_active) return;
        _manualRefresh = false;
        RefreshStatusText.Visibility = Visibility.Collapsed;
        LoadStatusText.Text = "读取失败，请刷新";
        LoadStatusText.Visibility = Visibility.Visible;
    }

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        _manualRefresh = true;
        ShowLoading();
        _analysisRetryAt = default;
        SpinStatsRefreshIcon();
        VM.RefreshStats();
    }

    private void OnStatsUpdated()
    {
        if (!_active) return;
        LoadStatusText.Visibility = Visibility.Collapsed;
        if (_panPointer is not null)
        {
            _statsRefreshDeferred = true;
            return;
        }

        var first = VM.StatsThrough.AddDays(1 - RuntimeStatsTimeline.TrendDays);
        if (_selectedDate < first || _selectedDate > VM.StatsThrough) _selectedDate = VM.StatsThrough;

        var selected = SourcePicker.SelectedItem as string;
        var sources = VM.StatsRuns.Select(run => run.Source)
            .Concat(VM.CaptureStatsPageSourceLabels())
            .Append(StatsSourcePlanner.LocalLabel)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(source => source, StringComparer.CurrentCulture).Prepend(AllSources).ToArray();
        _updatingSources = true;
        SourcePicker.ItemsSource = sources;
        SourcePicker.SelectedIndex = Math.Max(0, Array.IndexOf(sources, selected));
        _updatingSources = false;
        RenderHistory();

        if (!_manualRefresh) return;
        _manualRefresh = false;
        RefreshStatusText.Text = $"更新于 {DateTime.Now:HH:mm:ss}";
        RefreshStatusText.Visibility = Visibility.Visible;
        RevealStatsElement(RefreshStatusText, HoverMotionMs, opacity: 0);
        _refreshStatusTimer?.Stop();
        _refreshStatusTimer = DispatcherQueue.CreateTimer();
        _refreshStatusTimer.Interval = TimeSpan.FromSeconds(2);
        _refreshStatusTimer.IsRepeating = false;
        _refreshStatusTimer.Tick += (_, _) => RefreshStatusText.Visibility = Visibility.Collapsed;
        _refreshStatusTimer.Start();
    }

    private void OnSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_active && VM.HasStatsTimeline && !_updatingSources) RenderHistory(animateTimeline: true);
    }

    private void OnThemeChanged(FrameworkElement sender, object args)
    {
        if (_active && VM.HasStatsTimeline) RenderHistory();
    }

    private void OnToday(object sender, RoutedEventArgs e)
    {
        _selectedDate = DateTime.Today;
        if (_selectedDate != VM.StatsThrough)
        {
            VM.RefreshStats();
            return;
        }
        UpdateSelectedDate();
    }

    private void OnDateClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DateTime date }) return;
        _selectedDate = date;
        UpdateSelectedDate();
    }

    private async Task ShowTimelineErrorAsync(TimelineEvent item)
    {
        if (_showingErrorScreenshot || XamlRoot is not { } root) return;
        if (_workspaceSource is WorkspacePageSource source && item.Run != null)
        {
            await source.ShowErrorsAsync(root, item.Run);
            return;
        }

        _showingErrorScreenshot = true;
        try
        {
            var error = item.Error;
            var logs = LoadTimelineErrorLogAsync(item);
            FrameworkElement screenshot = new TextBlock { Text = "这次异常没有保存截图。", TextWrapping = TextWrapping.Wrap };
            if (error.ScreenshotPath is { } path)
            {
                try
                {
                    var file = await StorageFile.GetFileFromPathAsync(path);
                    using var stream = await file.OpenReadAsync();
                    var bitmap = new BitmapImage();
                    await bitmap.SetSourceAsync(stream);
                    screenshot = new Image
                    {
                        Source = bitmap,
                        Stretch = Stretch.Uniform,
                    };
                    AutomationProperties.SetName(screenshot, error.PreviewLabel);
                }
                catch (Exception ex)
                {
                    FailureLog.Write("stats-page.open-error-screenshot", ex, item.Run?.ArchiveCorrelation);
                    VM.AppendLog($"无法打开错误截图：{ex.Message}");
                    screenshot = new TextBlock { Text = "无法读取这张错误截图。", TextWrapping = TextWrapping.Wrap };
                }
            }

            var log = await logs;
            var analysis = await Task.Run(() => ReadTimelineLogAnalysis(log, item.Task));
            if (!_active || !ReferenceEquals(XamlRoot, root)) return;

            using var projectionLifetime = new CancellationTokenSource();
            var cancellation = projectionLifetime.Token;
            Task? projectionTask = null;
            var needsAnalysis = analysis is { Projection: null } && TaskLogModel.Installed;
            var findingText = $"[{error.TimeText}] ✘ {error.Label}";
            string WithFinding(string? projection) => string.IsNullOrWhiteSpace(projection) ? findingText
                : projection.Contains(findingText, StringComparison.Ordinal) ? projection
                : findingText + Environment.NewLine + projection;
            var projectedLog = WithFinding(needsAnalysis ? "正在使用 GPU 模型整理日志…" : analysis?.Projection);
            var canSwitchLog = needsAnalysis || analysis?.Projection is { Length: > 0 };
            var showOriginal = !canSwitchLog;

            var content = new Grid
            {
                Width = Math.Min(1200, Math.Max(1, root.Size.Width - 96)),
                Height = Math.Min(720, Math.Max(1, root.Size.Height - 176)),
                ColumnSpacing = 16,
                RowSpacing = 8,
            };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var imageHeading = new TextBlock
            {
                Text = "错误截图", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            };
            var logHeading = new TextBlock
            {
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var logHeader = new Grid { ColumnSpacing = 8 };
            logHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            logHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var logMode = new Button { Content = "原始日志", Visibility = canSwitchLog ? Visibility.Visible : Visibility.Collapsed };
            Grid.SetColumn(logMode, 1);
            logHeader.Children.Add(logHeading);
            logHeader.Children.Add(logMode);
            Grid.SetColumn(logHeader, 1);
            Grid.SetRow(screenshot, 1);
            var logBody = new TextBlock
            {
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas"),
            };
            var logView = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = logBody,
            };
            void RefreshLogView(bool resetScroll = false)
            {
                logHeading.Text = showOriginal ? "异常附近的原始日志" : "异常附近的脚本日志";
                var text = showOriginal ? log.Original : projectedLog;
                if (logBody.Text != text) logBody.Text = text;
                logMode.Content = showOriginal ? "整理后日志" : "原始日志";
                if (resetScroll) logView.ChangeView(null, 0, null, true);
            }
            logMode.Click += (_, _) =>
            {
                showOriginal = !showOriginal;
                RefreshLogView(resetScroll: true);
            };
            RefreshLogView();

            Grid.SetRow(logView, 1);
            Grid.SetColumn(logView, 1);
            content.Children.Add(imageHeading);
            content.Children.Add(logHeader);
            content.Children.Add(screenshot);
            content.Children.Add(logView);

            var dialog = new ContentDialog
            {
                Title = $"{error.TimeText} · {error.Label}",
                Content = content,
                XamlRoot = root,
                CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Close,
            };
            dialog.Resources["ContentDialogMaxWidth"] = Math.Max(240, root.Size.Width - 40);
            if (screenshot is Image)
                dialog.Opened += (_, _) => RevealStatsElement(screenshot, TimelineMotionMs, opacity: 0.3, scale: 0.96);
            if (needsAnalysis && analysis is not null)
            {
                dialog.Opened += (_, _) => projectionTask = ProjectAsync(analysis);
                dialog.Closed += (_, _) => projectionLifetime.Cancel();
            }
            try { await DialogHelper.ShowAsync(dialog); }
            finally
            {
                projectionLifetime.Cancel();
                if (projectionTask is not null) await projectionTask;
            }

            async Task ProjectAsync(TimelineLogAnalysis request)
            {
                try
                {
                    projectedLog = WithFinding(await Task.Run(() => FormatTimelineErrorLogAsync(log, item.Task, request, cancellation), cancellation));
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.normal.stats-page-xaml.project-async.0a51b118", handledRoute: true);
                    return;
                }
                catch (Exception ex)
                {
                    FailureLog.Write("stats-page.format-screenshot-log", ex, item.Run?.ArchiveCorrelation);
                    VM.AppendLog($"无法整理错误截图日志：{ex.Message}");
                    projectedLog = findingText;
                }
                if (cancellation.IsCancellationRequested) return;
                RefreshLogView();
            }
        }
        finally
        {
            _showingErrorScreenshot = false;
        }
    }

    private void RenderHistory(bool animateTimeline = false)
    {
        var source = SourcePicker.SelectedIndex == 0 ? null : SourcePicker.SelectedItem as string;
        _trend = new RuntimeStatsTrend(VM.StatsRuns, source);
        var count = _trend.Runs.Count;
        var total = _trend.TotalSeconds;
        UpdateMetric(CountText, $"{count:N0} 次");
        UpdateMetric(AverageText, count == 0 ? "—" : FormatHelper.FormatSeconds(total / count));
        UpdateMetric(TotalText, FormatHelper.FormatSeconds(total));

        var today = VM.StatsThrough;
        var first = today.AddDays(1 - RuntimeStatsTimeline.TrendDays);
        PeriodText.Text = $"近 60 天 · {first:yyyy/MM/dd} – {today:MM/dd}";
        RenderTrend(first);
        UpdateSelectedDate(animateTimeline);
    }

    private long SecondsOn(DateTime date) => _trend.On(date).Seconds;

    private string DescribeDate(DateTime date)
    {
        var count = _trend.On(date).Count;
        return count == 0 ? $"{date:MM/dd} · 暂无执行记录"
            : $"{date:MM/dd} · {count} 次 · 累计 {FormatHelper.FormatSeconds(SecondsOn(date))}";
    }

    private Button CreateDateButton(DateTime date)
    {
        var label = DescribeDate(date);
        var button = new Button
        {
            Tag = date,
            Style = (Style)Resources["StatsDateButtonStyle"],
            CornerRadius = new CornerRadius(4),
        };
        button.Click += OnDateClick;
        AutomationProperties.SetName(button, $"{date:yyyy} 年 {label}");
        ToolTipService.SetToolTip(button, label);
        return button;
    }

    private void RenderTrend(DateTime first)
    {
        var previousHeights = new Dictionary<DateTime, double>();
        foreach (var (date, button) in _trendButtons)
        {
            var bar = (Border)button.Content;
            var scale = bar.RenderTransform is ScaleTransform transform ? transform.ScaleY : 1;
            if (double.IsFinite(bar.Height)) previousHeights[date] = bar.Height * scale;
            StopStatsMotion(bar);
        }
        TrendPlot.Children.Clear();
        TrendPlot.ColumnDefinitions.Clear();
        _trendButtons.Clear();
        _trendTicks.Clear();
        TrendPlot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(35) });
        var days = Enumerable.Range(0, RuntimeStatsTimeline.TrendDays).Select(offset => first.AddDays(offset)).ToArray();
        foreach (var _ in days) TrendPlot.ColumnDefinitions.Add(new ColumnDefinition());
        StopStatsMotion(_trendSelection);
        _trendSelection.RenderTransform = null;
        TrendPlot.Children.Add(_trendSelection);
        _trendMaxSeconds = Math.Max(3600, Math.Ceiling(days.Max(SecondsOn) / 3600.0) * 3600);
        var gridBrush = ActualTheme == ElementTheme.Dark ? Rgb(67, 75, 91) : Rgb(218, 225, 237);
        var textBrush = ActualTheme == ElementTheme.Dark ? Rgb(166, 176, 194) : Rgb(82, 96, 117);
        for (var tick = 0; tick < 3; tick++)
        {
            var line = new Border
            {
                Background = gridBrush,
                Height = 1,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
            };
            Grid.SetColumn(line, 1);
            Grid.SetColumnSpan(line, days.Length);
            TrendPlot.Children.Add(line);
            var label = new TextBlock
            {
                Text = $"{(_trendMaxSeconds / 3600) * (2 - tick) / 2:0.#}h",
                FontSize = 10,
                Foreground = textBrush,
                VerticalAlignment = VerticalAlignment.Top,
                TextAlignment = TextAlignment.Right,
            };
            TrendPlot.Children.Add(label);
            _trendTicks.Add((line, label));
        }

        for (var index = 0; index < days.Length; index++)
        {
            var date = days[index];
            var button = CreateDateButton(date);
            button.Content = new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0.5, 0, 0.5, 0),
                CornerRadius = new CornerRadius(2, 2, 0, 0),
                IsHitTestVisible = false,
            };
            Grid.SetColumn(button, index + 1);
            TrendPlot.Children.Add(button);
            _trendButtons.Add(date, button);
        }
        TrendFirst.Text = $"{days[0]:MM/dd}";
        TrendMiddle.Text = $"{days[days.Length / 2]:MM/dd}";
        TrendLast.Text = $"{days[^1]:MM/dd}";
        UpdateTrendGeometry(TrendPlot.ActualHeight > 0 ? TrendPlot.ActualHeight : PlotHeight);
        foreach (var (date, button) in _trendButtons)
            if (previousHeights.TryGetValue(date, out var height)) AnimateTrendBar((Border)button.Content, height);
    }

    private void OnTrendPlotSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Height != e.PreviousSize.Height) UpdateTrendGeometry(e.NewSize.Height);
    }

    private void UpdateTrendGeometry(double height)
    {
        if (height < 1) return;

        for (var tick = 0; tick < _trendTicks.Count; tick++)
        {
            var (line, label) = _trendTicks[tick];
            var top = tick * (height - 1) / 2;
            line.Margin = new Thickness(0, top, 0, 0);
            label.Margin = new Thickness(0, Math.Clamp(top - 7, 0, Math.Max(0, height - 15)), 4, 0);
        }
        foreach (var (date, button) in _trendButtons)
        {
            ((Border)button.Content).Height = Math.Clamp(height * SecondsOn(date) / _trendMaxSeconds, 1, height);
        }
    }

    private void UpdateSelectedDate(bool animateTimeline = false)
    {
        UpdateTrendSelection();
        if (_workspaceSource == null) RefreshTimelineFindings();
        else _findings = VM.StatsRuns.Where(r => r.Status is "失败" or "已超时" or "待核实")
            .Select(r => new TimelineEvent(r.Source, r.TaskName, r, new RuntimeStatsError(r.CompletedAt, r.Status, null)
            { Channel = r.Channel, AnalysisId = r.Record.SessionId + "/" + r.Channel + "/" + r.Record.TaskIndex })).ToArray();
        RenderTimeline(animateTimeline);
    }
    private static SolidColorBrush Rgb(byte red, byte green, byte blue, byte alpha = 255) =>
        new(Color.FromArgb(alpha, red, green, blue));

    private void UpdateTrendSelection()
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var accent = dark ? Rgb(79, 140, 255) : Rgb(37, 99, 235);
        var tint = dark ? Rgb(79, 140, 255, 52) : Rgb(37, 99, 235, 36);
        var transparent = Rgb(0, 0, 0, 0);
        var barBrush = dark ? Rgb(64, 113, 209) : Rgb(130, 170, 241);
        var empty = dark ? Rgb(67, 75, 91) : Rgb(218, 225, 237);
        foreach (var (date, button) in _trendButtons)
        {
            var selected = date == _selectedDate;
            button.Background = transparent;
            ((Border)button.Content).Background = selected ? accent : _trend.On(date).Count != 0 ? barBrush : empty;
        }
        TrendSelectedText.Text = DescribeDate(_selectedDate);
        _trendSelection.Background = tint;
        if (!_trendButtons.TryGetValue(_selectedDate, out var selectedButton))
        {
            _trendSelection.Visibility = Visibility.Collapsed;
            return;
        }
        _trendSelection.Visibility = Visibility.Visible;
        var column = Grid.GetColumn(selectedButton);
        Grid.SetColumn(_trendSelection, column);
        if (_trendSelectedDate == _selectedDate) return;

        var runningOffset = (_trendSelection.RenderTransform as CompositeTransform)?.TranslateX ?? 0;
        StopStatsMotion(_trendSelection);
        if (StatsMotionEnabled && _trendButtons.TryGetValue(_trendSelectedDate, out var previous) && selectedButton.ActualWidth > 0)
        {
            var shift = (Grid.GetColumn(previous) - column) * selectedButton.ActualWidth + runningOffset;
            var motion = new Storyboard();
            AnimateTimelinePosition(motion, _trendSelection, shift);
            StartStatsMotion(_trendSelection, motion);
            RevealStatsElement(TrendSelectedText, TimelineMotionMs, offset: 3, opacity: 0.35);
        }
        _trendSelectedDate = _selectedDate;
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e) => VM.OpenDirectory(AppPaths.StatsDir);

    private void OnOpenBridgeFolder(object sender, RoutedEventArgs e) => VM.OpenDirectory(RdpChannelPaths.BridgeRoot());
}
