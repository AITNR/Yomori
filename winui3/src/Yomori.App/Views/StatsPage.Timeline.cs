using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class StatsPage
{
    private const double DaySeconds = 86400;
    private const double MarkerSize = 24;
    private const double MinimumTimelineSpan = 30;
    private static readonly int[] TickSteps = { 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200 };

    private sealed record TimelineEvent(string Source, string Task, RuntimeStatsRun? Run, RuntimeStatsError Error);
    private readonly record struct TimelineViewport(double Start, double Span);

    private RuntimeStatsRun[] _dayRuns = Array.Empty<RuntimeStatsRun>();
    private TimelineEvent[] _dayEvents = Array.Empty<TimelineEvent>();
    private RuntimeStatsRun? _focusedRun;
    private TimelineEvent? _focusedEvent;
    private DateTime _timelineDay;
    private bool _syncingTimelineControls;
    private double _rangeStart;
    private double _rangeEnd = DaySeconds;
    private double _viewStart;
    private double _viewSpan = DaySeconds;
    private Pointer? _panPointer;
    private double _panX;
    private double _panStart;
    private bool _statsRefreshDeferred;
    private Button? _selectedErrorMarker;

    private bool HasTimelineData => _dayRuns.Length != 0 || _dayEvents.Length != 0;
    private double TimelineGutter(double width) => Math.Min(126, width * 0.29);
    private double SecondsAt(DateTime time) => (time - _timelineDay).TotalSeconds;

    private void RenderTimeline(bool animateChange)
    {
        var previousStart = _rangeStart;
        var previousEnd = _rangeEnd;
        var dateChanged = _timelineDay != _selectedDate;
        var dateDirection = _timelineDay == default ? 0 : Math.Sign(_selectedDate.CompareTo(_timelineDay));
        var wasFitted = _viewSpan >= previousEnd - previousStart;
        _timelineDay = _selectedDate;
        var tomorrow = _timelineDay.AddDays(1);
        _dayRuns = _trend.Runs.Where(run => run.CompletedAt >= _timelineDay && run.StartedAt < tomorrow)
            .OrderBy(run => run.StartedAt).ThenBy(run => run.CompletedAt).ToArray();
        var source = SourcePicker.SelectedIndex > 0 ? SourcePicker.SelectedItem as string : null;
        var events = _findings;
        var attached = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _dayEvents = events.Where(item => item.Error.Time.Date == _timelineDay && (source is null || item.Source == source))
            .Where(item => item.Error.ScreenshotPath is not { } path || attached.Add(path))
            .OrderBy(item => item.Error.Time).ThenBy(item => item.Source).ThenBy(item => item.Task)
            .ThenBy(item => item.Error.AnalysisId, StringComparer.OrdinalIgnoreCase).ToArray();

        _focusedEvent = dateChanged || _focusedEvent is not { } oldEvent ? null : _dayEvents.FirstOrDefault(item =>
            item.Error.AnalysisId == oldEvent.Error.AnalysisId);
        _focusedRun = _focusedEvent?.Run ?? (dateChanged || _focusedRun is not { } oldRun ? null : _dayRuns.FirstOrDefault(run =>
            run.Record.SessionId == oldRun.Record.SessionId && run.Record.TaskIndex == oldRun.Record.TaskIndex &&
            run.Source == oldRun.Source && run.TaskName == oldRun.TaskName && run.StartedAt == oldRun.StartedAt &&
            run.CompletedAt == oldRun.CompletedAt && run.Status == oldRun.Status));

        SetTimelineRange();
        UpdateTimelineInspector();
        _syncingTimelineControls = true;
        TimelineDate.MaxDate = new DateTimeOffset(VM.StatsThrough.Date);
        TimelineDate.MinDate = TimelineDate.MaxDate.AddDays(1 - RuntimeStatsTimeline.TrendDays);
        TimelineDate.Date = new DateTimeOffset(_timelineDay);
        _syncingTimelineControls = false;
        SetTimelineView(dateChanged || wasFitted ? _rangeStart : _viewStart,
            dateChanged || wasFitted ? _rangeEnd - _rangeStart : _viewSpan, animate: dateDirection != 0,
            expandedGroup: dateChanged || animateChange ? null : _expandedErrorGroup);
        if (dateChanged) TimelineLaneScroll.ChangeView(null, 0, null, true);
        if (dateChanged || animateChange)
        {
            RevealStatsElement(TimelinePlotSurface, 220, offset: dateDirection * 10, opacity: 0.15);
            RevealStatsElement(TimelineInspector, TimelineMotionMs, offset: 3);
            RevealStatsElement(TimelineOverview, TimelineMotionMs, opacity: 0.3);
        }
    }

    private void SetTimelineRange()
    {
        if (!HasTimelineData)
        {
            _rangeStart = 0;
            _rangeEnd = DaySeconds;
            return;
        }

        var start = _dayRuns.Select(run => SecondsAt(run.StartedAt)).Concat(_dayEvents.Select(item => SecondsAt(item.Error.Time))).Min();
        var end = _dayRuns.Select(run => SecondsAt(run.CompletedAt)).Concat(_dayEvents.Select(item => SecondsAt(item.Error.Time))).Max();
        _rangeStart = Math.Clamp(Math.Floor((start - 60) / 900) * 900, 0, DaySeconds - 900);
        _rangeEnd = Math.Clamp(Math.Ceiling((end + 60) / 900) * 900, _rangeStart + 900, DaySeconds);
    }

    private void SetTimelineView(double start, double span, bool followSelection = false, bool animate = false,
        TimelineEvent? expandedGroup = null)
    {
        var previous = new TimelineViewport(_viewStart, _viewSpan);
        _viewSpan = Math.Clamp(span, MinimumTimelineSpan, _rangeEnd - _rangeStart);
        _viewStart = Math.Clamp(start, _rangeStart, _rangeEnd - _viewSpan);
        _expandedErrorGroup = expandedGroup;
        StopViewportMotion();
        var useMotion = animate && StatsMotionEnabled && previous != new TimelineViewport(_viewStart, _viewSpan);
        var motion = useMotion ? new Storyboard() : null;
        var travel = _rangeEnd - _rangeStart - _viewSpan;
        _syncingTimelineControls = true;
        TimelinePan.IsEnabled = HasTimelineData && travel > 0;
        TimelinePan.Value = travel > 0 ? TimelinePan.Maximum * (_viewStart - _rangeStart) / travel : 0;
        TimelineZoomIn.IsEnabled = HasTimelineData && _viewSpan > MinimumTimelineSpan;
        TimelineZoomOut.IsEnabled = TimelineFit.IsEnabled = HasTimelineData && travel > 0;
        _syncingTimelineControls = false;
        DrawTimelineOverview(previous, motion);
        DrawTimelineBoard(followSelection, previous, motion);
        if (motion is { Children.Count: > 0 })
        {
            _viewportMotion = motion;
            motion.Completed += (_, _) =>
            {
                if (ReferenceEquals(_viewportMotion, motion)) _viewportMotion = null;
            };
            motion.Begin();
        }
    }

    private void DrawTimelineOverview(TimelineViewport previous = default, Storyboard? motion = null)
    {
        var width = TimelineOverview.ActualWidth;
        if (width < 2) return;
        TimelineOverview.Children.Clear();
        double X(double seconds) => width * (Math.Clamp(seconds, _rangeStart, _rangeEnd) - _rangeStart) / (_rangeEnd - _rangeStart);
        var dark = ActualTheme == ElementTheme.Dark;
        var track = dark ? Rgb(55, 65, 82) : Rgb(222, 229, 239);
        var blue = dark ? Rgb(96, 156, 255) : Rgb(37, 99, 235);
        var yellow = Rgb(245, 177, 29);
        AddTimelineRect(TimelineOverview, 0, 6, width, 5, track);
        foreach (var run in _dayRuns)
        {
            var x = Math.Min(width - 1, X(SecondsAt(run.StartedAt)));
            AddTimelineRect(TimelineOverview, x, 6, Math.Max(1, X(SecondsAt(run.CompletedAt)) - x), 5, blue);
        }
        foreach (var item in _dayEvents)
        {
            AddTimelineRect(TimelineOverview, Math.Clamp(X(SecondsAt(item.Error.Time)) - 1, 0, Math.Max(0, width - 2)), 3, 2, 11, yellow);
        }
        var left = X(_viewStart);
        var window = new Border
        {
            Width = Math.Max(1, X(_viewStart + _viewSpan) - left), Height = 16,
            BorderBrush = blue, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
            Background = dark ? Rgb(96, 156, 255, 42) : Rgb(37, 99, 235, 31), IsHitTestVisible = false,
        };
        PlaceTimelineElement(TimelineOverview, window, left, 0);
        AnimateTimelinePosition(motion, window, X(previous.Start) - left,
            (X(previous.Start + previous.Span) - X(previous.Start)) / window.Width);
    }

    private void DrawTimelineBoard(bool followSelection = false, TimelineViewport previous = default, Storyboard? motion = null)
    {
        var width = TimelineLanes.ActualWidth;
        ResetTimelineHover();
        _selectedErrorMarker = null;
        TimelineLanes.Children.Clear();
        TimelineAxis.Children.Clear();
        if (width < 120) return;
        var dark = ActualTheme == ElementTheme.Dark;
        var text = dark ? Rgb(188, 200, 218) : Rgb(68, 81, 103);
        var divider = dark ? Rgb(83, 95, 117, 140) : Rgb(139, 154, 179, 115);
        var gutter = TimelineGutter(width);
        var left = gutter + MarkerSize / 2;
        var right = width - MarkerSize / 2 - 2;
        var scale = (right - left) / _viewSpan;
        var viewEnd = _viewStart + _viewSpan;
        double X(double seconds) => left + (Math.Clamp(seconds, _viewStart, viewEnd) - _viewStart) * scale;
        double PreviousX(double seconds) => motion is null ? X(seconds) :
            left + Math.Clamp((seconds - previous.Start) / previous.Span, 0, 1) * (right - left);
        var step = TickSteps.FirstOrDefault(candidate => candidate * scale >= 66, TickSteps[^1]);
        var ticks = new List<(double X, double Shift)>();
        PlaceTimelineElement(TimelineAxis, TimelineText("通道", text, gutter - 12), 8, 8);
        for (var tick = Math.Ceiling(_viewStart / step) * step; tick <= viewEnd; tick += step)
        {
            var x = X(tick);
            var labelWidth = step < 60 ? 60 : 43;
            var label = tick == DaySeconds ? "24:00" : _timelineDay.AddSeconds(tick).ToString(step < 60 ? "HH:mm:ss" : "HH:mm");
            var labelX = Math.Clamp(x - labelWidth / 2.0, gutter, width - labelWidth);
            var tickLabel = TimelineText(label, text, labelWidth);
            PlaceTimelineElement(TimelineAxis, tickLabel, labelX, 8);
            AnimateTimelinePosition(motion, tickLabel, Math.Clamp(PreviousX(tick) - labelWidth / 2.0, gutter, width - labelWidth) - labelX);
            ticks.Add((x, PreviousX(tick) - x));
        }

        if (!HasTimelineData)
        {
            TimelineLanes.Height = 64;
            PlaceTimelineElement(TimelineLanes, TimelineText("当天暂无脚本执行或异常记录", text, width - 24), 12, 18);
            return;
        }

        var runs = _dayRuns.ToLookup(run => run.Source);
        var errors = _dayEvents.ToLookup(item => item.Source);
        var sources = runs.Select(group => group.Key).Concat(errors.Select(group => group.Key)).Distinct()
            .OrderBy(source => source, StringComparer.CurrentCulture);
        var y = 0.0;
        double? focusY = null;
        var fullScale = (right - left) / (_rangeEnd - _rangeStart);
        foreach (var source in sources)
        {
            var laneTop = y;
            var runTracks = new List<double>();
            var runPositions = runs[source].Select(run =>
            {
                var start = Math.Max(0, SecondsAt(run.StartedAt));
                var end = Math.Min(DaySeconds, SecondsAt(run.CompletedAt));
                return (Run: run, Start: start, End: end,
                    Row: ReserveTimelineTrack(runTracks, start, Math.Max(end, start + 8 / fullScale) + 4 / fullScale));
            }).ToArray();
            var visibleErrors = errors[source].Where(item =>
                SecondsAt(item.Error.Time) >= _viewStart && SecondsAt(item.Error.Time) <= viewEnd).ToArray();
            var expanded = _expandedErrorGroup?.Source == source ||
                (_viewSpan == MinimumTimelineSpan && HasErrorMarkerCollisions(visibleErrors, scale));
            var scrollErrors = expanded && (visibleErrors.Length - 1) * ErrorMarkerSpacing > right - left;
            var errorTop = laneTop + 8 + runTracks.Count * 30;
            var errorHeight = errors.Contains(source) ? MarkerSize : 0;
            var laneHeight = Math.Max(48, errorTop - laneTop + errorHeight + (scrollErrors ? ErrorScrollBarHeight : 0) + 8);
            var surface = dark ? Rgb(30, 40, 57, 170) : Rgb(249, 251, 255, 220);
            _timelineHoverLanes.Add((laneTop, laneHeight));
            AddTimelineRect(TimelineLanes, 0, laneTop, width, laneHeight, surface);
            AddTimelineRect(TimelineLanes, 0, laneTop, width, 1, divider);
            foreach (var (x, shift) in ticks)
                AnimateTimelinePosition(motion, AddTimelineRect(TimelineLanes, x, laneTop, 1, laneHeight, divider), shift);
            AddTimelineRect(TimelineLanes, gutter, laneTop, 1, laneHeight, divider);
            var channel = TimelineText(source, text, gutter - 13);
            ToolTipService.SetToolTip(channel, source);
            PlaceTimelineElement(TimelineLanes, channel, 8, laneTop + 13);

            foreach (var (run, start, end, row) in runPositions)
            {
                if (end < _viewStart || start > viewEnd) continue;
                var selected = ReferenceEquals(run, _focusedRun);
                var runWidth = Math.Max(8, X(end) - X(start));
                var warning = run.Status.StartsWith("超时", StringComparison.Ordinal) || run.Status.Contains("失败") || run.Status.Contains("异常");
                var fill = warning ? (dark ? Rgb(105, 62, 63) : Rgb(254, 222, 219)) : (dark ? Rgb(40, 73, 120) : Rgb(216, 233, 255));
                var ink = dark ? Rgb(238, 244, 255) : Rgb(29, 49, 76);
                var edge = warning ? Rgb(210, 123, 113) : Rgb(89, 147, 239);
                var button = TimelineButton(runWidth, 26, fill, selected ? ink : edge, 5);
                if (runWidth >= 32) button.Content = new TextBlock
                {
                    Text = runWidth >= 130 ? $"{run.TaskName}  ·  {run.DurationText}" : run.TaskName,
                    Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
                    Foreground = ink, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false,
                };
                var label = $"{run.TaskName} · {run.StartedAt:MM/dd HH:mm:ss} → {run.CompletedAt:MM/dd HH:mm:ss} · {run.DurationText} · {run.Status}";
                SetTimelineButtonLabel(button, label);
                AddRunHover(button, run, fill, selected ? ink : edge);
                button.Click += (_, _) => SelectTimelineRun(run);
                PlaceTimelineElement(TimelineLanes, button, X(start), laneTop + 8 + row * 30);
                AnimateTimelinePosition(motion, button, PreviousX(start) - X(start), Math.Max(8, PreviousX(end) - PreviousX(start)) / runWidth);
            }

            if (_focusedEvent is { } focused && focused.Source == source)
            {
                var time = SecondsAt(focused.Error.Time);
                if (time >= _viewStart && time <= viewEnd)
                {
                    var x = X(time);
                    var line = AddTimelineRect(TimelineLanes, x, laneTop, 1, laneHeight, Rgb(245, 177, 29));
                    AnimateTimelinePosition(motion, line, PreviousX(time) - x);
                    focusY = errorTop;
                }
            }
            DrawTimelineErrorMarkers(visibleErrors, errorTop, left, right, X, PreviousX, motion, expanded, scrollErrors);
            y += laneHeight;
        }
        TimelineLanes.Height = y;
        CreateTimelineHoverGuide();
        if (followSelection && focusY is { } markerTop && TimelineLaneScroll.ViewportHeight > 0)
        {
            var offset = TimelineLaneScroll.VerticalOffset;
            var viewport = TimelineLaneScroll.ViewportHeight;
            if (markerTop < offset || markerTop + MarkerSize > offset + viewport)
                TimelineLaneScroll.ChangeView(null, Math.Clamp(markerTop - 28, 0, Math.Max(0, y - viewport)), null, !StatsMotionEnabled);
        }
    }

    private static int ReserveTimelineTrack(List<double> tracks, double start, double nextAvailable)
    {
        var row = tracks.FindIndex(end => end <= start);
        if (row < 0)
        {
            row = tracks.Count;
            tracks.Add(nextAvailable);
        }
        else tracks[row] = nextAvailable;
        return row;
    }

    private static TextBlock TimelineText(string label, Brush brush, double width) => new()
    {
        Text = label, Foreground = brush, Width = width, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private Button TimelineButton(double width, double height, Brush fill, Brush? edge, double radius) => new()
    {
        Style = (Style)Resources["StatsDateButtonStyle"], Width = width, Height = height, Background = fill,
        BorderBrush = edge, BorderThickness = new Thickness(edge is null ? 0 : 1), CornerRadius = new CornerRadius(radius),
    };

    private static void SetTimelineButtonLabel(Button button, string label)
    {
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
    }

    private static Border AddTimelineRect(Canvas layer, double x, double y, double width, double height, Brush brush)
    {
        var border = new Border { Width = width, Height = height, Background = brush, IsHitTestVisible = false };
        PlaceTimelineElement(layer, border, x, y);
        return border;
    }

    private static void PlaceTimelineElement(Canvas layer, UIElement element, double x, double y)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
        layer.Children.Add(element);
    }

    private void SelectTimelineRun(RuntimeStatsRun run)
    {
        _focusedRun = run;
        _focusedEvent = null;
        UpdateTimelineInspector();
        RevealStatsElement(TimelineInspector, TimelineMotionMs, offset: 3);
        StopViewportMotion();
        DrawTimelineBoard();
    }

    private async System.Threading.Tasks.Task SelectTimelineEventAsync(TimelineEvent item, bool openScreenshot)
    {
        _focusedEvent = item;
        _focusedRun = item.Run;
        UpdateTimelineInspector();
        RevealStatsElement(TimelineInspector, TimelineMotionMs, offset: 3);
        var position = SecondsAt(item.Error.Time);
        var keepExpanded = (_expandedErrorGroup?.Source == item.Source || _viewSpan == MinimumTimelineSpan) &&
            position >= _viewStart && position <= _viewStart + _viewSpan;
        SetTimelineView(keepExpanded ? _viewStart : position - _viewSpan / 2, _viewSpan,
            followSelection: true, animate: true, expandedGroup: keepExpanded ? _expandedErrorGroup : null);
        if (_selectedErrorMarker?.Content is Grid marker)
            RevealStatsElement(marker, TimelineMotionMs, opacity: 0.55, scale: 1.17);
        if (!openScreenshot) return;
        await ShowTimelineErrorAsync(item);
        if (_active && _focusedEvent?.Error == item.Error)
            _selectedErrorMarker?.Focus(FocusState.Programmatic);
    }

    private void UpdateTimelineInspector()
    {
        TimelineEvents.Children.Clear();
        var index = Array.IndexOf(_dayEvents, _focusedEvent);
        TimelinePreviousError.IsEnabled = _dayEvents.Length > 0 && index != 0;
        TimelineNextError.IsEnabled = _dayEvents.Length > 0 && index < _dayEvents.Length - 1;
        TimelineErrorCount.Text = index >= 0 ? $"异常 {index + 1} / {_dayEvents.Length}" : $"{_dayEvents.Length} 个异常";
        var run = _focusedRun;
        var item = _focusedEvent;
        if (run is null && item is null)
        {
            TimelineSelectionTitle.Text = "脚本与异常";
            TimelineSelectionText.Text = HasTimelineData ? "选择脚本查看起止时间，点击黄色标记查看异常详情。" : "选择有记录的日期查看执行情况。";
            return;
        }

        TimelineSelectionTitle.Text = run?.TaskName ?? item!.Task;
        TimelineSelectionText.Text = run is not null
            ? $"{run.Source} · {run.Status} · {run.DurationText}\n开始  {run.StartedAt:MM/dd HH:mm:ss}\n结束  {run.CompletedAt:MM/dd HH:mm:ss}"
            : $"{item!.Source}\n{item.Error.TimeText} · {item.Error.Label}\n等待执行记录归档";
        if (run != null && !Guid.TryParseExact(run.Record.SessionId, "N", out _))
        {
            TimelineSelectionText.Text += "\n旧版只读记录，未关联后台批次。";
            return;
        }
        if (run != null && VM is Yomori.ViewModels.HostPageModels)
        {
            var details = new Button { Content = "批次异常与日志", HorizontalAlignment = HorizontalAlignment.Stretch };
            details.Click += async (_, _) => await ShowRunHistoryAsync(run);
            TimelineEvents.Children.Add(details);
        }
        var events = run is not null ? _dayEvents.Where(entry => ReferenceEquals(entry.Run, run)) : new[] { item! };
        foreach (var entry in events)
        {
            var button = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Content = new TextBlock { Text = $"{(ReferenceEquals(entry, item) ? "●" : "•")}  {entry.Error.TimeText} · {entry.Error.Label}", TextWrapping = TextWrapping.Wrap },
            };
            button.Click += async (_, _) => await SelectTimelineEventAsync(entry, true);
            TimelineEvents.Children.Add(button);
        }
    }

    private void OnTimelineDateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (!_active || _syncingTimelineControls) return;
        if (args.NewDate is { } date) _selectedDate = date.Date;
        UpdateSelectedDate();
    }

    private void OnTimelineWorkspaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width == e.PreviousSize.Width) return;
        var wide = e.NewSize.Width >= 770;
        TimelineInspectorColumn.Width = new GridLength(wide ? 230 : 0);
        TimelineWorkspace.ColumnSpacing = wide ? 12 : 0;
        Grid.SetColumn(TimelineInspector, wide ? 1 : 0);
        Grid.SetRow(TimelineInspector, wide ? 0 : 1);
    }

    private void OnTimelineOverviewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        StopViewportMotion();
        DrawTimelineOverview();
    }
    private void OnTimelineLanesSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width != e.PreviousSize.Width)
        {
            StopViewportMotion();
            DrawTimelineBoard();
        }
    }

    private void ZoomTimeline(double factor, double anchor)
    {
        var span = Math.Clamp(_viewSpan * factor, MinimumTimelineSpan, _rangeEnd - _rangeStart);
        if (span == _viewSpan) return;
        SetTimelineView(_viewStart + (_viewSpan - span) * anchor, span, animate: true);
    }

    private void OnTimelineZoomIn(object sender, RoutedEventArgs e) => ZoomTimeline(0.5, 0.5);
    private void OnTimelineZoomOut(object sender, RoutedEventArgs e) => ZoomTimeline(2, 0.5);
    private void OnTimelineFit(object sender, RoutedEventArgs e) => SetTimelineView(_rangeStart, _rangeEnd - _rangeStart, animate: true);
    private void OnTimelinePanChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_active && !_syncingTimelineControls)
            SetTimelineView(_rangeStart + e.NewValue / TimelinePan.Maximum * (_rangeEnd - _rangeStart - _viewSpan), _viewSpan);
    }

    private async void OnTimelinePreviousError(object sender, RoutedEventArgs e) => await StepTimelineErrorAsync(-1);
    private async void OnTimelineNextError(object sender, RoutedEventArgs e) => await StepTimelineErrorAsync(1);
    private async System.Threading.Tasks.Task StepTimelineErrorAsync(int step)
    {
        var index = Array.IndexOf(_dayEvents, _focusedEvent);
        var next = index < 0 ? (step > 0 ? 0 : _dayEvents.Length - 1) : index + step;
        if (next >= 0 && next < _dayEvents.Length) await SelectTimelineEventAsync(_dayEvents[next], false);
    }

    private void OnTimelinePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!TimelinePan.IsEnabled || _panPointer is not null || !ReferenceEquals(e.OriginalSource, TimelineLanes)) return;
        var point = e.GetCurrentPoint(TimelineLanes);
        if (!point.Properties.IsLeftButtonPressed || !TimelineLanes.CapturePointer(e.Pointer)) return;
        StopViewportMotion();
        HideTimelineHoverGuide(immediate: true);
        _panPointer = e.Pointer;
        _panX = point.Position.X;
        _panStart = _viewStart;
        e.Handled = true;
    }

    private void OnTimelinePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_panPointer is null)
        {
            UpdateTimelineHoverGuide(e);
            return;
        }
        if (_panPointer.PointerId != e.Pointer.PointerId) return;
        var width = TimelineLanes.ActualWidth;
        var delta = e.GetCurrentPoint(TimelineLanes).Position.X - _panX;
        SetTimelineView(_panStart - delta * _viewSpan / Math.Max(1, width - TimelineGutter(width) - MarkerSize - 2), _viewSpan);
        e.Handled = true;
    }

    private void OnTimelinePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_panPointer?.PointerId != e.Pointer.PointerId) return;
        EndTimelinePan();
        ApplyDeferredStatsRefresh();
        e.Handled = true;
    }

    private void OnTimelinePointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_panPointer?.PointerId != e.Pointer.PointerId) return;
        _panPointer = null;
        ApplyDeferredStatsRefresh();
    }

    private void EndTimelinePan()
    {
        var pointer = _panPointer;
        _panPointer = null;
        if (pointer is not null) TimelineLanes.ReleasePointerCapture(pointer);
    }

    private void ApplyDeferredStatsRefresh()
    {
        if (!_statsRefreshDeferred) return;
        _statsRefreshDeferred = false;
        OnStatsUpdated();
    }

    private void OnTimelinePointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!_active || !HasTimelineData || _panPointer is not null) return;
        var point = e.GetCurrentPoint(TimelineLanes);
        var delta = point.Properties.MouseWheelDelta;
        if (delta == 0) return;
        var width = TimelineLanes.ActualWidth;
        var left = TimelineGutter(width) + MarkerSize / 2;
        var right = width - MarkerSize / 2 - 2;
        if (right <= left || point.Position.X < left || point.Position.X > right) return;
        e.Handled = true;
        var anchor = (point.Position.X - left) / (right - left);
        ZoomTimeline(Math.Pow(0.75, delta / 120.0), anchor);
    }
}
