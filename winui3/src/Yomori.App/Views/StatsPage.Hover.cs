using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace Yomori.Views;

public sealed partial class StatsPage
{
    private readonly List<(double Top, double Height)> _timelineHoverLanes = new();
    private Canvas? _timelineHoverGuide;
    private Border? _timelineHoverLane;
    private Border? _timelineHoverLine;
    private Border? _timelineHoverLabel;
    private bool _timelineHoverVisible;

    private void ResetTimelineHover()
    {
        if (_timelineHoverGuide is { } guide) StopStatsMotion(guide);
        _timelineHoverGuide = null;
        _timelineHoverLane = null;
        _timelineHoverLine = null;
        _timelineHoverLabel = null;
        _timelineHoverVisible = false;
        _timelineHoverLanes.Clear();
    }

    private void CreateTimelineHoverGuide()
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var guide = new Canvas { Opacity = 0, IsHitTestVisible = false };
        _timelineHoverGuide = guide;
        _timelineHoverLane = AddTimelineRect(guide, 0, 0, TimelineLanes.ActualWidth, 1,
            dark ? Rgb(164, 196, 255, 22) : Rgb(66, 112, 194, 20));
        _timelineHoverLine = AddTimelineRect(guide, 0, 0, 1, TimelineLanes.Height,
            dark ? Rgb(134, 179, 255, 155) : Rgb(41, 93, 178, 155));
        _timelineHoverLabel = new Border
        {
            Width = 66,
            Height = 22,
            CornerRadius = new CornerRadius(4),
            Background = dark ? Rgb(48, 67, 99) : Rgb(223, 235, 255),
            Child = new TextBlock
            {
                FontSize = 11,
                Foreground = dark ? Rgb(243, 247, 255) : Rgb(25, 51, 96),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        PlaceTimelineElement(guide, _timelineHoverLabel, 0, 0);
        PlaceTimelineElement(TimelineLanes, guide, 0, 0);
    }

    private void UpdateTimelineHoverGuide(PointerRoutedEventArgs e)
    {
        var guide = _timelineHoverGuide;
        var surface = _timelineHoverLane;
        var line = _timelineHoverLine;
        var label = _timelineHoverLabel;
        if (guide is null || surface is null || line is null || label?.Child is not TextBlock clock) return;
        var point = e.GetCurrentPoint(TimelineLanes);
        var (x, y) = (point.Position.X, point.Position.Y);
        var width = TimelineLanes.ActualWidth;
        var left = TimelineGutter(width) + MarkerSize / 2;
        var right = width - MarkerSize / 2 - 2;
        if (_viewportMotion is not null || !ReferenceEquals(e.OriginalSource, TimelineLanes) ||
            point.Properties.IsLeftButtonPressed || x < left || x > right)
        {
            HideTimelineHoverGuide();
            return;
        }

        var lane = _timelineHoverLanes.Find(item => y >= item.Top && y < item.Top + item.Height);
        if (lane.Height <= 0)
        {
            HideTimelineHoverGuide();
            return;
        }

        Canvas.SetTop(surface, lane.Top);
        surface.Height = lane.Height;
        Canvas.SetLeft(line, x);
        var seconds = (int)Math.Round(_viewStart + (x - left) / (right - left) * _viewSpan);
        var time = seconds == DaySeconds ? "24:00:00" : _timelineDay.AddSeconds(seconds).ToString("HH:mm:ss");
        if (clock.Text != time) clock.Text = time;
        var labelX = x + 8 + label.Width <= width ? x + 8 : x - 8 - label.Width;
        Canvas.SetLeft(label, Math.Max(left, labelX));
        var offset = TimelineLaneScroll.VerticalOffset;
        var bottom = Math.Min(TimelineLanes.Height, offset + TimelineLaneScroll.ViewportHeight);
        var labelY = y + 11 + label.Height <= bottom ? y + 11 : y - 11 - label.Height;
        Canvas.SetTop(label, Math.Max(offset, labelY));
        if (_timelineHoverVisible) return;
        _timelineHoverVisible = true;
        FadeTimelineHover(guide, 1);
    }

    private void HideTimelineHoverGuide(bool immediate = false)
    {
        if (!_timelineHoverVisible || _timelineHoverGuide is not { } guide) return;
        _timelineHoverVisible = false;
        FadeTimelineHover(guide, 0, immediate);
    }

    private void OnTimelinePointerExited(object sender, PointerRoutedEventArgs e) => HideTimelineHoverGuide();

    private void FadeTimelineHover(UIElement element, double opacity, bool immediate = false)
    {
        var from = element.Opacity;
        StopStatsMotion(element);
        element.Opacity = opacity;
        if (immediate || !StatsMotionEnabled) return;
        var storyboard = new Storyboard();
        AddStatsMotion(storyboard, element, "Opacity", from, opacity, HoverMotionMs);
        StartStatsMotion(element, storyboard);
    }

    private void AddRunHover(Button button, SolidColorBrush fill, SolidColorBrush edge)
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var color = fill.Color;
        var highlight = dark
            ? Rgb((byte)(color.R + 21), (byte)(color.G + 21), (byte)(color.B + 21))
            : Rgb((byte)(color.R - 12), (byte)(color.G - 9), color.B);
        button.PointerEntered += (_, _) =>
        {
            HideTimelineHoverGuide();
            button.Background = highlight;
            button.BorderBrush = dark ? Rgb(171, 202, 255) : Rgb(59, 115, 206);
        };
        button.PointerExited += (_, _) =>
        {
            button.Background = fill;
            button.BorderBrush = edge;
        };
    }

    private void AddErrorHover(Button button, Border dot, SolidColorBrush yellow)
    {
        var marker = new Grid { IsHitTestVisible = false };
        var ring = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = yellow,
            Background = Rgb(245, 177, 29, 42),
            Opacity = 0,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        marker.Children.Add(ring);
        marker.Children.Add(dot);
        button.Content = marker;
        var scale = new ScaleTransform();
        dot.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        dot.RenderTransform = scale;

        void SetHover(bool hovered)
        {
            var from = scale.ScaleX;
            var to = hovered ? 1.3 : 1;
            StopStatsMotion(dot);
            scale.ScaleX = scale.ScaleY = to;
            if (StatsMotionEnabled)
            {
                var storyboard = new Storyboard();
                AddStatsMotion(storyboard, scale, "ScaleX", from, to, HoverMotionMs);
                AddStatsMotion(storyboard, scale, "ScaleY", from, to, HoverMotionMs);
                StartStatsMotion(dot, storyboard);
            }
            FadeTimelineHover(ring, hovered ? 1 : 0);
        }

        button.PointerEntered += (_, _) =>
        {
            HideTimelineHoverGuide();
            SetHover(true);
        };
        button.PointerExited += (_, _) => SetHover(false);
    }
}
