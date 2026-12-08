using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class StatsPage
{
    private readonly List<(double Top, double Height)> _timelineHoverLanes = new();
    private Canvas? _timelineHoverGuide;
    private Border? _timelineHoverLane;
    private Border? _timelineHoverLine;
    private Border? _timelineHoverLabel;
    private Border? _timelineHoverStart;
    private Border? _timelineHoverEnd;
    private bool _timelineHoverVisible;

    private void ResetTimelineHover()
    {
        if (_timelineHoverGuide is { } guide) StopStatsMotion(guide);
        _timelineHoverGuide = null;
        _timelineHoverLane = null;
        _timelineHoverLine = null;
        _timelineHoverLabel = null;
        _timelineHoverStart = null;
        _timelineHoverEnd = null;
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
        var endpointBrush = dark ? Rgb(177, 213, 255) : Rgb(27, 89, 186);
        _timelineHoverStart = AddTimelineRect(guide, 0, 0, 7, 7, endpointBrush);
        _timelineHoverEnd = AddTimelineRect(guide, 0, 0, 7, 7, endpointBrush);
        foreach (var endpoint in new[] { _timelineHoverStart, _timelineHoverEnd })
        {
            endpoint.CornerRadius = new CornerRadius(4);
            endpoint.Visibility = Visibility.Collapsed;
        }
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

    private void UpdateTimelineHoverGuide(PointerRoutedEventArgs e, Button? enteredRun = null)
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
        var origin = enteredRun ?? e.OriginalSource as DependencyObject;
        while (origin is not null && origin is not Button && !ReferenceEquals(origin, TimelineLanes))
            origin = VisualTreeHelper.GetParent(origin);
        var runButton = origin as Button;
        var run = runButton?.Tag as RuntimeStatsRun;
        if (_viewportMotion is not null || (run is null && !ReferenceEquals(e.OriginalSource, TimelineLanes)) ||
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
        var text = time;
        if (run is not null && runButton is not null)
        {
            text += $"\n开始 {FormatHoverTime(run.StartedAt)}  ·  结束 {FormatHoverTime(run.CompletedAt)}";
            var centerY = Canvas.GetTop(runButton) + runButton.Height / 2;
            PlaceTimelineEndpoint(_timelineHoverStart, run.StartedAt, centerY, left, right);
            PlaceTimelineEndpoint(_timelineHoverEnd, run.CompletedAt, centerY, left, right);
        }
        else
        {
            if (_timelineHoverStart is { } start) start.Visibility = Visibility.Collapsed;
            if (_timelineHoverEnd is { } end) end.Visibility = Visibility.Collapsed;
        }

        if (clock.Text != text)
        {
            clock.Text = text;
            label.Width = run is null ? 66 : Math.Min(265, width - 8);
            label.Height = run is null ? 22 : 39;
        }
        var labelX = x + 8 + label.Width <= width ? x + 8 : x - 8 - label.Width;
        Canvas.SetLeft(label, Math.Clamp(labelX, 0, Math.Max(0, width - label.Width)));
        var offset = TimelineLaneScroll.VerticalOffset;
        var bottom = Math.Min(TimelineLanes.Height, offset + TimelineLaneScroll.ViewportHeight);
        var labelY = y + 11 + label.Height <= bottom ? y + 11 : y - 11 - label.Height;
        Canvas.SetTop(label, Math.Max(offset, labelY));
        if (_timelineHoverVisible) return;
        _timelineHoverVisible = true;
        FadeTimelineHover(guide, 1);
    }

    private string FormatHoverTime(DateTime time) => time.ToString(time.Date == _timelineDay ? "HH:mm:ss" : "MM/dd HH:mm:ss");

    private void PlaceTimelineEndpoint(Border? endpoint, DateTime time, double y, double left, double right)
    {
        if (endpoint is null) return;
        var fraction = (SecondsAt(time) - _viewStart) / _viewSpan;
        endpoint.Visibility = fraction is >= 0 and <= 1 ? Visibility.Visible : Visibility.Collapsed;
        if (endpoint.Visibility == Visibility.Collapsed) return;
        Canvas.SetLeft(endpoint, left + fraction * (right - left) - endpoint.Width / 2);
        Canvas.SetTop(endpoint, y - endpoint.Height / 2);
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

    private void AddRunHover(Button button, RuntimeStatsRun run, SolidColorBrush fill, SolidColorBrush edge)
    {
        button.Tag = run;
        var dark = ActualTheme == ElementTheme.Dark;
        var color = fill.Color;
        var highlight = dark
            ? Rgb((byte)(color.R + 21), (byte)(color.G + 21), (byte)(color.B + 21))
            : Rgb((byte)(color.R - 12), (byte)(color.G - 9), color.B);
        button.PointerEntered += (_, args) =>
        {
            button.Background = highlight;
            button.BorderBrush = dark ? Rgb(171, 202, 255) : Rgb(59, 115, 206);
            UpdateTimelineHoverGuide(args, button);
        };
        button.PointerExited += (_, _) =>
        {
            button.Background = fill;
            button.BorderBrush = edge;
        };
    }

    private void AddErrorHover(Button button, Border dot, SolidColorBrush yellow, TimelineEvent item)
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
        if (item.Error.ScreenshotPath is { } path)
            AttachErrorThumbnail(button, item, path);
        else
            ToolTipService.SetToolTip(button, $"{item.Task} · {item.Error.PreviewLabel}");
    }

    private static void AttachErrorThumbnail(Button button, TimelineEvent item, string path)
    {
        var image = new Image { Width = 236, MaxHeight = 132, Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
        var status = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap };
        var content = new StackPanel { Spacing = 6, Width = 236 };
        content.Children.Add(new TextBlock { Text = $"{item.Task} · {item.Error.TimeText} · {item.Error.Label}", TextWrapping = TextWrapping.Wrap });
        content.Children.Add(image);
        content.Children.Add(status);
        var tooltip = new ToolTip
        {
            Content = content,
            Placement = Microsoft.UI.Xaml.Controls.Primitives.PlacementMode.Bottom,
            PlacementTarget = button,
            IsHitTestVisible = false,
        };
        var request = 0;
        tooltip.Opened += async (_, _) =>
        {
            var version = ++request;
            status.Text = "正在加载截图…";
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(path);
                if (version != request) return;
                using var stream = await file.OpenReadAsync();
                if (version != request) return;
                var thumbnail = new BitmapImage { DecodePixelWidth = 480 };
                await thumbnail.SetSourceAsync(stream);
                if (version != request) return;
                image.Source = thumbnail;
                image.Visibility = Visibility.Visible;
                status.Text = "点击黄点查看原图";
            }
            catch (Exception)
            {
                if (version == request) status.Text = "无法读取截图";
            }
        };
        void ResetPreview()
        {
            request++;
            image.Source = null;
            image.Visibility = Visibility.Collapsed;
        }
        tooltip.Closed += (_, _) => ResetPreview();

        var pendingOpen = 0;
        async Task OpenPreviewAsync()
        {
            var version = ++pendingOpen;
            await Task.Delay(GetErrorThumbnailHoverDelay());
            if (version != pendingOpen || button.XamlRoot is not { } root) return;
            tooltip.XamlRoot = root;
            tooltip.IsOpen = true;
        }

        void ClosePreview()
        {
            pendingOpen++;
            tooltip.IsOpen = false;
        }

        button.PointerEntered += async (_, args) =>
        {
            if (args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse)
                await OpenPreviewAsync();
        };
        button.PointerExited += (_, _) => ClosePreview();
        button.PointerCanceled += (_, _) => ClosePreview();
        button.GotFocus += async (_, _) =>
        {
            if (button.FocusState == FocusState.Keyboard)
                await OpenPreviewAsync();
        };
        button.LostFocus += (_, _) => ClosePreview();
        button.Click += (_, _) => ClosePreview();
        button.Unloaded += (_, _) => ClosePreview();
    }

    private static TimeSpan GetErrorThumbnailHoverDelay()
    {
        const uint getMouseHoverTime = 0x0066;
        const uint defaultMouseHoverTime = 400;
        var hoverTime = SystemParametersInfo(getMouseHoverTime, 0, out var milliseconds, 0)
            ? milliseconds
            : defaultMouseHoverTime;

        // WinUI opens ordinary mouse tooltips after twice the system hover time.
        return TimeSpan.FromMilliseconds(hoverTime * (2.0 / 3));
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, out uint value, uint flags);
}
