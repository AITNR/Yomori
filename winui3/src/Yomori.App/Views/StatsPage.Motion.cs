using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;

namespace Yomori.Views;

public sealed partial class StatsPage
{
    private const int HoverMotionMs = 120;
    private const int TimelineMotionMs = 180;

    private readonly UISettings _statsUiSettings = new();
    private readonly Dictionary<UIElement, Storyboard> _statsMotions = new();
    private Storyboard? _viewportMotion;

    private bool StatsMotionEnabled => _active && _statsUiSettings.AnimationsEnabled;

    private static void AddStatsMotion(Storyboard storyboard, DependencyObject target, string property,
        double from, double to, int milliseconds, int delay = 0)
    {
        if (Math.Abs(from - to) < 0.001) return;
        var duration = TimeSpan.FromMilliseconds(milliseconds + delay);
        Timeline animation;
        if (delay > 0)
        {
            var keyframes = new DoubleAnimationUsingKeyFrames();
            keyframes.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = from });
            keyframes.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay)), Value = from });
            keyframes.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(duration),
                Value = to,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
            animation = keyframes;
        }
        else
        {
            animation = new DoubleAnimation
            {
                From = from,
                To = to,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
        }
        animation.Duration = new Duration(duration);
        animation.FillBehavior = FillBehavior.Stop;
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        storyboard.Children.Add(animation);
    }

    private void StartStatsMotion(UIElement element, Storyboard storyboard)
    {
        StopStatsMotion(element);
        if (storyboard.Children.Count == 0) return;
        _statsMotions[element] = storyboard;
        storyboard.Completed += (_, _) =>
        {
            if (_statsMotions.TryGetValue(element, out var current) && ReferenceEquals(current, storyboard))
                _statsMotions.Remove(element);
        };
        storyboard.Begin();
    }

    private void StopStatsMotion(UIElement element)
    {
        if (_statsMotions.Remove(element, out var storyboard)) storyboard.Stop();
    }

    private void StopAllStatsMotion()
    {
        StopViewportMotion();
        var storyboards = new List<Storyboard>(_statsMotions.Values);
        _statsMotions.Clear();
        foreach (var storyboard in storyboards) storyboard.Stop();
    }

    private void StopViewportMotion()
    {
        var current = _viewportMotion;
        _viewportMotion = null;
        current?.Stop();
    }

    private static void AnimateTimelinePosition(Storyboard? storyboard, UIElement element, double shift, double scale = 1)
    {
        if (storyboard is null || (Math.Abs(shift) < 0.25 && Math.Abs(scale - 1) < 0.005)) return;
        var transform = new CompositeTransform();
        element.RenderTransform = transform;
        AddStatsMotion(storyboard, transform, "TranslateX", shift, 0, TimelineMotionMs);
        AddStatsMotion(storyboard, transform, "ScaleX", scale, 1, TimelineMotionMs);
    }

    private void RevealStatsElement(UIElement element, int milliseconds, double offset = 0,
        double opacity = 0.65, double scale = 1, int delay = 0)
    {
        if (!StatsMotionEnabled) return;
        var storyboard = new Storyboard();
        AddStatsMotion(storyboard, element, "Opacity", opacity, 1, milliseconds, delay);
        if (offset != 0 || scale != 1)
        {
            var transform = new CompositeTransform();
            element.RenderTransform = transform;
            element.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
            AddStatsMotion(storyboard, transform, "TranslateY", offset, 0, milliseconds, delay);
            AddStatsMotion(storyboard, transform, "ScaleX", scale, 1, milliseconds, delay);
            AddStatsMotion(storyboard, transform, "ScaleY", scale, 1, milliseconds, delay);
        }
        StartStatsMotion(element, storyboard);
    }

    private void UpdateMetric(TextBlock metric, string value)
    {
        if (metric.Text == value) return;
        var hadValue = !string.IsNullOrEmpty(metric.Text);
        metric.Text = value;
        if (hadValue) RevealStatsElement(metric, HoverMotionMs);
    }

    private void AnimateTrendBar(Border bar, double previousHeight)
    {
        if (!StatsMotionEnabled || Math.Abs(bar.Height - previousHeight) < 0.5) return;
        var scale = new ScaleTransform();
        bar.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 1);
        bar.RenderTransform = scale;
        var storyboard = new Storyboard();
        AddStatsMotion(storyboard, scale, "ScaleY", previousHeight / bar.Height, 1, TimelineMotionMs);
        StartStatsMotion(bar, storyboard);
    }

    private void SpinStatsRefreshIcon()
    {
        if (!StatsMotionEnabled) return;
        var rotation = new RotateTransform();
        RefreshIcon.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        RefreshIcon.RenderTransform = rotation;
        var storyboard = new Storyboard();
        AddStatsMotion(storyboard, rotation, "Angle", 0, 360, 240);
        StartStatsMotion(RefreshIcon, storyboard);
    }
}
