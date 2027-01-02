using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace Yomori.Views;

public sealed partial class StatsPage
{
    private const double ErrorMarkerSpacing = MarkerSize + 3;
    private const double ErrorScrollBarHeight = 12;
    private TimelineEvent? _expandedErrorGroup;

    private void DrawTimelineErrorMarkers(TimelineEvent[] errors, double top, double left, double right,
        Func<double, double> x, Func<double, double> previousX, Storyboard? motion, bool expanded, bool scrollErrors)
    {
        if (errors.Length == 0) return;
        var focusedIndex = Array.IndexOf(errors, _focusedEvent);
        var yellow = Rgb(245, 177, 29);

        if (expanded)
        {
            DrawExpandedErrorRow(errors, focusedIndex, top, left, right, x, previousX, motion, yellow, scrollErrors);
            return;
        }

        for (var first = 0; first < errors.Length;)
        {
            var firstTime = SecondsAt(errors[first].Error.Time);
            var last = first;
            var lastTime = firstTime;
            while (last + 1 < errors.Length)
            {
                var nextTime = SecondsAt(errors[last + 1].Error.Time);
                if (x(nextTime) - x(lastTime) >= ErrorMarkerSpacing) break;
                last++;
                lastTime = nextTime;
            }

            var selected = focusedIndex >= first && focusedIndex <= last;
            var centerTime = (firstTime + lastTime) / 2;
            var button = first == last
                ? CreateErrorMarker(errors[first], yellow, selected)
                : CreateErrorCluster(errors[first..(last + 1)], yellow, selected, right - left);
            if (selected) _selectedErrorMarker = button;
            PlaceTimelineElement(TimelineLanes, button, x(centerTime) - MarkerSize / 2, top);
            AnimateTimelinePosition(motion, button, previousX(centerTime) - x(centerTime));
            first = last + 1;
        }
    }

    private Button CreateErrorMarker(TimelineEvent item, SolidColorBrush yellow, bool selected)
    {
        var button = TimelineButton(MarkerSize, MarkerSize, selected ? Rgb(245, 177, 29, 65) : Rgb(0, 0, 0, 0), null, MarkerSize / 2);
        var dot = new Border
        {
            Width = selected ? 12 : 9, Height = selected ? 12 : 9, CornerRadius = new CornerRadius(8),
            Background = yellow, BorderBrush = Rgb(95, 58, 8), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
        };
        AddErrorHover(button, dot, yellow, item);
        AutomationProperties.SetName(button, $"{item.Task} · {item.Error.TimeText} · {item.Error.Label} · 查看批次异常");
        button.Click += async (_, _) => await SelectTimelineEventAsync(item, true);
        return button;
    }

    private Button CreateErrorCluster(TimelineEvent[] group, SolidColorBrush yellow, bool selected, double plotWidth)
    {
        var button = TimelineButton(MarkerSize, MarkerSize, yellow, selected ? Rgb(255, 249, 211) : Rgb(95, 58, 8), MarkerSize / 2);
        button.Content = new TextBlock
        {
            Text = group.Length > 99 ? "99+" : group.Length.ToString(),
            FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Rgb(40, 25, 6), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
        };
        SetTimelineButtonLabel(button, $"{group.Length} 个异常 · 点击放大展开");
        button.Click += (_, _) => ExpandErrorCluster(group, plotWidth);
        return button;
    }

    private void ExpandErrorCluster(TimelineEvent[] group, double plotWidth)
    {
        var first = SecondsAt(group[0].Error.Time);
        var last = SecondsAt(group[^1].Error.Time);
        var span = Math.Clamp((last - first) / 0.8, MinimumTimelineSpan, _viewSpan);
        var needsExtraSpace = HasErrorMarkerCollisions(group, plotWidth / span);
        SetTimelineView((first + last - span) / 2, span, animate: true,
            expandedGroup: needsExtraSpace ? group[group.Length / 2] : null);
    }

    private static bool HasErrorMarkerCollisions(TimelineEvent[] errors, double scale)
    {
        for (var index = 1; index < errors.Length; index++)
        {
            var gap = (errors[index].Error.Time - errors[index - 1].Error.Time).TotalSeconds;
            if (gap * scale < ErrorMarkerSpacing) return true;
        }
        return false;
    }

    private void DrawExpandedErrorRow(TimelineEvent[] errors, int focusedIndex, double top, double left,
        double right, Func<double, double> x, Func<double, double> previousX, Storyboard? motion,
        SolidColorBrush yellow, bool scrollErrors)
    {
        Canvas row = TimelineLanes;
        if (scrollErrors)
        {
            row = new Canvas { Width = (errors.Length - 1) * ErrorMarkerSpacing + MarkerSize, Height = MarkerSize };
            var scroll = new ScrollViewer
            {
                Width = right - left + MarkerSize,
                Height = MarkerSize + ErrorScrollBarHeight,
                HorizontalScrollMode = ScrollMode.Enabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = row,
            };
            var anchorTime = _expandedErrorGroup?.Error.Time ?? errors[0].Error.Time;
            var anchor = focusedIndex >= 0 ? focusedIndex : Array.FindIndex(errors, item => item.Error.Time >= anchorTime);
            scroll.Loaded += (_, _) => scroll.ChangeView(
                Math.Max(0, anchor * ErrorMarkerSpacing - (right - left) / 2), null, null, true);
            AutomationProperties.SetName(scroll, "横向滚动查看异常点");
            PlaceTimelineElement(TimelineLanes, scroll, left - MarkerSize / 2, top);
        }

        var nextCenter = left;
        for (var index = 0; index < errors.Length; index++)
        {
            var selected = index == focusedIndex;
            var button = CreateErrorMarker(errors[index], yellow, selected);
            if (selected) _selectedErrorMarker = button;
            if (scrollErrors)
            {
                PlaceTimelineElement(row, button, index * ErrorMarkerSpacing, 0);
                continue;
            }

            var time = SecondsAt(errors[index].Error.Time);
            var latestCenter = right - (errors.Length - 1 - index) * ErrorMarkerSpacing;
            var center = Math.Clamp(x(time), Math.Min(nextCenter, latestCenter), latestCenter);
            PlaceTimelineElement(row, button, center - MarkerSize / 2, top);
            AnimateTimelinePosition(motion, button, previousX(time) - center);
            nextCenter = center + ErrorMarkerSpacing;
        }
    }
}
