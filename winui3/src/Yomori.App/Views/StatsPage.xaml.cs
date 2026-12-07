using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class StatsPage : Page
{
    private const double SingleColumnWidth = 680;
    private const double CardDragThreshold = 4;
    private const string AllSources = "全部通道";
    private const double PlotHeight = 104;
    private const double HeatmapCellSize = 24;
    private static readonly string[] Weekdays = ["一", "二", "三", "四", "五", "六", "日"];

    private readonly List<Border> _cards = new();
    private readonly Dictionary<DateTime, Button> _trendButtons = new();
    private readonly Dictionary<DateTime, Button> _heatButtons = new();
    private ILookup<DateTime, RuntimeStatsRun> _runsByDay = Array.Empty<RuntimeStatsRun>().ToLookup(run => run.CompletedAt.Date);
    private DateTime _selectedDate = DateTime.Today;
    private Border? _dragHandle;
    private Border? _draggedCard;
    private Border? _cardDropTarget;
    private uint _cardDragPointerId;
    private Point _cardDragStart;
    private bool _cardDragStarted;
    private DispatcherQueueTimer? _refreshStatusTimer;
    private bool _active;
    private bool _updatingSources;
    private bool _manualRefresh;

    public StatsPage()
    {
        InitializeComponent();
        _cards.AddRange([TrendCard, HeatmapCard, DetailCard]);
        RestoreCardOrder();
        ArrangeCards(CardBoard.ActualWidth);
    }

    public MainViewModel VM => App.ViewModel;

    private static string LayoutPath => Path.Combine(AppPaths.StatsDir, "stats-layout.json");

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_active) return;
        _active = true;
        VM.StatsUpdated += OnStatsUpdated;
        OnStatsUpdated();
        VM.RefreshStats();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        VM.StatsUpdated -= OnStatsUpdated;
        _active = false;
        _manualRefresh = false;
        ClearCardDrag();
        _refreshStatusTimer?.Stop();
        RefreshStatusText.Visibility = Visibility.Collapsed;
    }

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        _manualRefresh = true;
        VM.RefreshStats();
    }

    private void OnStatsUpdated()
    {
        var first = VM.StatsThrough.AddDays(1 - RuntimeStatsTimeline.TrendDays);
        if (_selectedDate < first || _selectedDate > VM.StatsThrough) _selectedDate = VM.StatsThrough;

        var selected = SourcePicker.SelectedItem as string;
        var sources = VM.StatsRuns.Select(run => run.Source).Distinct(StringComparer.Ordinal)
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
        _refreshStatusTimer?.Stop();
        _refreshStatusTimer = DispatcherQueue.CreateTimer();
        _refreshStatusTimer.Interval = TimeSpan.FromSeconds(2);
        _refreshStatusTimer.IsRepeating = false;
        _refreshStatusTimer.Tick += (_, _) => RefreshStatusText.Visibility = Visibility.Collapsed;
        _refreshStatusTimer.Start();
    }

    private void OnSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_active && !_updatingSources) RenderHistory();
    }

    private void OnThemeChanged(FrameworkElement sender, object args)
    {
        if (_active) RenderHistory();
    }

    private void OnToday(object sender, RoutedEventArgs e)
    {
        _selectedDate = DateTime.Today;
        if (_selectedDate != VM.StatsThrough) VM.RefreshStats();
        UpdateSelectedDate();
    }

    private void OnDateClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DateTime date }) return;
        _selectedDate = date;
        UpdateSelectedDate();
    }

    private void RenderHistory()
    {
        var source = SourcePicker.SelectedItem as string;
        var runs = VM.StatsRuns.Where(run => source is null || SourcePicker.SelectedIndex == 0 || run.Source == source).ToArray();
        _runsByDay = runs.ToLookup(run => run.CompletedAt.Date);
        var total = runs.Sum(run => run.Seconds);
        CountText.Text = $"{runs.Length:N0} 次";
        AverageText.Text = runs.Length == 0 ? "—" : FormatHelper.FormatSeconds(total / runs.Length);
        TotalText.Text = FormatHelper.FormatSeconds(total);

        var today = VM.StatsThrough;
        var first = today.AddDays(1 - RuntimeStatsTimeline.TrendDays);
        var heatStart = today.AddDays(1 - RuntimeStatsTimeline.HeatmapDays);
        PeriodText.Text = $"近 60 天 · {first:yyyy/MM/dd} – {today:MM/dd}";
        HeatmapPeriod.Text = $"{heatStart:MM/dd} – {today:MM/dd} · 每日累计耗时";
        RenderTrend(first);
        RenderHeatmap(heatStart);
        UpdateSelectedDate();
    }

    private long SecondsOn(DateTime date) => _runsByDay[date].Sum(run => run.Seconds);

    private string DescribeDate(DateTime date)
    {
        var count = _runsByDay[date].Count();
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
        TrendPlot.Children.Clear();
        TrendPlot.ColumnDefinitions.Clear();
        _trendButtons.Clear();
        TrendPlot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(35) });
        var days = Enumerable.Range(0, RuntimeStatsTimeline.TrendDays).Select(offset => first.AddDays(offset)).ToArray();
        foreach (var _ in days) TrendPlot.ColumnDefinitions.Add(new ColumnDefinition());
        var maxSeconds = Math.Max(3600, Math.Ceiling(days.Max(SecondsOn) / 3600.0) * 3600);
        var gridBrush = ActualTheme == ElementTheme.Dark ? Rgb(67, 75, 91) : Rgb(218, 225, 237);
        var textBrush = ActualTheme == ElementTheme.Dark ? Rgb(166, 176, 194) : Rgb(82, 96, 117);
        for (var tick = 0; tick < 3; tick++)
        {
            var top = tick * (PlotHeight - 1) / 2;
            var line = new Border
            {
                Background = gridBrush,
                Height = 1,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, top, 0, 0),
                IsHitTestVisible = false,
            };
            Grid.SetColumn(line, 1);
            Grid.SetColumnSpan(line, days.Length);
            TrendPlot.Children.Add(line);
            TrendPlot.Children.Add(new TextBlock
            {
                Text = $"{(maxSeconds / 3600) * (2 - tick) / 2:0.#}h",
                FontSize = 10,
                Foreground = textBrush,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, Math.Clamp(top - 7, 0, PlotHeight - 15), 4, 0),
                TextAlignment = TextAlignment.Right,
            });
        }

        for (var index = 0; index < days.Length; index++)
        {
            var date = days[index];
            var seconds = SecondsOn(date);
            var button = CreateDateButton(date);
            button.Content = new Border
            {
                Height = Math.Max(2, PlotHeight * seconds / maxSeconds),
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
    }

    private void RenderHeatmap(DateTime first)
    {
        HeatmapGrid.Children.Clear();
        HeatmapGrid.ColumnDefinitions.Clear();
        HeatmapGrid.RowDefinitions.Clear();
        HeatSwatches.Children.Clear();
        _heatButtons.Clear();
        var palette = HeatPalette();
        var labelBrush = ActualTheme == ElementTheme.Dark ? Rgb(166, 176, 194) : Rgb(82, 96, 117);
        var daysPerWeek = Weekdays.Length;
        var startRow = (int)first.DayOfWeek;
        var weeks = (startRow + RuntimeStatsTimeline.HeatmapDays + daysPerWeek - 1) / daysPerWeek;
        HeatmapGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        for (var week = 0; week < weeks; week++)
        {
            HeatmapGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(HeatmapCellSize) });
        }

        HeatmapGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var day = 0; day < daysPerWeek; day++)
        {
            HeatmapGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(HeatmapCellSize) });
        }
        for (var day = 1; day <= 5; day += 2)
        {
            var weekday = new TextBlock
            {
                Text = $"周{Weekdays[day - 1]}",
                FontSize = 11,
                Foreground = labelBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetRow(weekday, day + 1);
            HeatmapGrid.Children.Add(weekday);
        }

        var monthsByColumn = new Dictionary<int, int>();
        for (var index = 0; index < RuntimeStatsTimeline.HeatmapDays; index++)
        {
            var date = first.AddDays(index);
            var slot = startRow + index;
            var column = 1 + slot / daysPerWeek;
            if (index == 0 || date.Day == 1) monthsByColumn[column] = date.Month;

            var button = CreateDateButton(date);
            button.Background = palette[HeatLevel(date)];
            Grid.SetColumn(button, column);
            Grid.SetRow(button, 1 + slot % daysPerWeek);
            HeatmapGrid.Children.Add(button);
            _heatButtons.Add(date, button);
        }
        foreach (var (column, month) in monthsByColumn)
        {
            var monthLabel = new TextBlock
            {
                Text = $"{month}月",
                FontSize = 10,
                Foreground = labelBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            Grid.SetColumn(monthLabel, column);
            HeatmapGrid.Children.Add(monthLabel);
        }

        string[] labels = ["无记录", "不足 30 分钟", "30 至不足 60 分钟", "60 至不足 90 分钟", "90 分钟及以上"];
        for (var level = 0; level < palette.Length; level++)
        {
            var swatch = new Border { Width = 10, Height = 10, Background = palette[level], CornerRadius = new CornerRadius(2) };
            ToolTipService.SetToolTip(swatch, labels[level]);
            HeatSwatches.Children.Add(swatch);
        }
    }

    private int HeatLevel(DateTime date)
    {
        if (!_runsByDay.Contains(date)) return 0;
        return SecondsOn(date) switch { < 1800 => 1, < 3600 => 2, < 5400 => 3, _ => 4 };
    }

    private SolidColorBrush[] HeatPalette() => ActualTheme == ElementTheme.Dark
        ? [Rgb(43, 51, 65), Rgb(40, 59, 89), Rgb(48, 80, 128), Rgb(55, 88, 146), Rgb(42, 93, 181)]
        : [Rgb(237, 241, 246), Rgb(219, 232, 252), Rgb(180, 206, 251), Rgb(130, 170, 241), Rgb(44, 98, 193)];

    private static SolidColorBrush Rgb(byte red, byte green, byte blue, byte alpha = 255) =>
        new(Color.FromArgb(alpha, red, green, blue));

    private void UpdateSelectedDate()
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
            button.Background = selected ? tint : transparent;
            ((Border)button.Content).Background = selected ? accent : _runsByDay.Contains(date) ? barBrush : empty;
        }
        foreach (var (date, button) in _heatButtons)
        {
            button.BorderThickness = new Thickness(2);
            button.BorderBrush = date == _selectedDate ? accent : transparent;
        }
        TrendSelectedText.Text = DescribeDate(_selectedDate);
        DetailTitle.Text = $"{_selectedDate:MM/dd} 周{Weekdays[((int)_selectedDate.DayOfWeek + 6) % 7]} · 执行明细";
        DetailSummary.Text = DescribeDate(_selectedDate);
        var records = _runsByDay[_selectedDate].ToArray();
        RunList.ItemsSource = records;
        RunList.Visibility = records.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnBoardSizeChanged(object sender, SizeChangedEventArgs e) => ArrangeCards(e.NewSize.Width);

    private void ArrangeCards(double width)
    {
        var singleColumn = width < SingleColumnWidth;
        for (var index = 0; index < _cards.Count; index++)
        {
            var card = _cards[index];
            Grid.SetRow(card, singleColumn ? index : Math.Min(index, 1));
            Grid.SetColumn(card, !singleColumn && index == 2 ? 1 : 0);
            Grid.SetColumnSpan(card, singleColumn || index == 0 ? 2 : 1);
        }
    }

    private void OnCardHandlePressed(object sender, PointerRoutedEventArgs e)
    {
        if (_dragHandle is not null || sender is not Border { Tag: string name } handle ||
            _cards.Find(card => Equals(card.Tag, name)) is not { } card) return;

        var point = e.GetCurrentPoint(StatsScrollViewer);
        if (!point.Properties.IsLeftButtonPressed || !handle.CapturePointer(e.Pointer)) return;

        _draggedCard = card;
        _dragHandle = handle;
        _cardDragPointerId = e.Pointer.PointerId;
        _cardDragStart = point.Position;
        handle.CancelDirectManipulations();
        e.Handled = true;
    }

    private void OnCardHandleMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_draggedCard is not { } card || e.Pointer.PointerId != _cardDragPointerId) return;

        e.Handled = true;
        var point = e.GetCurrentPoint(StatsScrollViewer).Position;
        if (!_cardDragStarted)
        {
            if (Math.Abs(point.X - _cardDragStart.X) < CardDragThreshold &&
                Math.Abs(point.Y - _cardDragStart.Y) < CardDragThreshold) return;

            _cardDragStarted = true;
            card.Opacity = 0.6;
        }

        SetCardDropTarget(FindCardDropTarget(point));
    }

    private void OnCardHandleReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_draggedCard is not { } card || e.Pointer.PointerId != _cardDragPointerId) return;

        var target = _cardDragStarted ? FindCardDropTarget(e.GetCurrentPoint(StatsScrollViewer).Position) : null;
        ClearCardDrag();
        e.Handled = true;
        if (target is null) return;

        var targetIndex = _cards.IndexOf(target);
        _cards.Remove(card);
        _cards.Insert(targetIndex, card);
        ArrangeCards(CardBoard.ActualWidth);
        SaveCardOrder();
    }

    private void OnCardHandleCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_dragHandle is not null && e.Pointer.PointerId == _cardDragPointerId) ClearCardDrag();
    }

    private Border? FindCardDropTarget(Point point)
    {
        var viewport = new Rect(0, 0, StatsScrollViewer.ViewportWidth, StatsScrollViewer.ViewportHeight);
        if (!viewport.Contains(point)) return null;

        foreach (var card in _cards)
        {
            if (ReferenceEquals(card, _draggedCard)) continue;

            var bounds = card.TransformToVisual(StatsScrollViewer)
                .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
            if (bounds.Contains(point)) return card;
        }
        return null;
    }

    private void SetCardDropTarget(Border? target)
    {
        if (ReferenceEquals(_cardDropTarget, target)) return;

        _cardDropTarget?.ClearValue(Border.BorderBrushProperty);
        _cardDropTarget = target;
        if (target is not null)
        {
            target.BorderBrush = ActualTheme == ElementTheme.Dark ? Rgb(79, 140, 255) : Rgb(37, 99, 235);
        }
    }

    private void ClearCardDrag()
    {
        var handle = _dragHandle;
        _dragHandle = null;
        if (_cardDragStarted) _draggedCard?.ClearValue(OpacityProperty);
        _draggedCard = null;
        _cardDragStarted = false;
        SetCardDropTarget(null);
        handle?.ReleasePointerCaptures();
    }

    private void RestoreCardOrder()
    {
        try
        {
            if (!File.Exists(LayoutPath)) return;
            var order = JsonSerializer.Deserialize<string[]>(File.ReadAllText(LayoutPath));
            if (order is null || order.Length != _cards.Count || order.Distinct(StringComparer.Ordinal).Count() != _cards.Count ||
                _cards.Any(card => !order.Contains((string)card.Tag, StringComparer.Ordinal))) return;
            _cards.Sort((left, right) => Array.IndexOf(order, (string)left.Tag).CompareTo(Array.IndexOf(order, (string)right.Tag)));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
    }

    private void SaveCardOrder()
    {
        var path = LayoutPath;
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            try
            {
                Directory.CreateDirectory(AppPaths.StatsDir);
                File.WriteAllText(temporary, JsonSerializer.Serialize(_cards.Select(card => (string)card.Tag).ToArray()));
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        catch (IOException ex) { VM.AppendLog($"保存统计卡片布局失败：{ex.Message}"); }
        catch (UnauthorizedAccessException ex) { VM.AppendLog($"保存统计卡片布局失败：{ex.Message}"); }
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e) => VM.OpenDirectory(AppPaths.StatsDir);

    private void OnOpenBridgeFolder(object sender, RoutedEventArgs e) => VM.OpenDirectory(RdpChannelPaths.BridgeRoot());
}
