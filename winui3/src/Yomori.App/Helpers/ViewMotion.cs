using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;
using Yomori.Services;

namespace Yomori.Helpers;

/// <summary>只在用户切换内容后使用。由视图持有，避免一个视图同时叠加多次退场/入场。</summary>
internal sealed class ViewMotion
{
    private static readonly Duration FadeDuration = new(TimeSpan.FromMilliseconds(160));
    private FrameworkElement? _target;
    private Storyboard? _fade;

    internal static bool IsEnabled()
    {
        try
        {
            return new UISettings().AnimationsEnabled;
        }
        catch (Exception error)
        {
            FailureLog.Write("view-motion.read-preference", error, level: FailureLog.Level.Warning, coalesce: true);
            return false;
        }
    }

    internal void Show(FrameworkElement target)
    {
        Stop();
        if (target.Visibility != Visibility.Visible) return;

        _target = target;
        target.Unloaded += OnUnloaded;
        if (target.IsLoaded) Start(target);
        else target.Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement target || !ReferenceEquals(_target, target)) return;
        target.Loaded -= OnLoaded;
        Start(target);
    }

    private void Start(FrameworkElement target)
    {
        if (target.XamlRoot is null || target.Visibility != Visibility.Visible || !IsEnabled())
        {
            Stop();
            return;
        }

        try
        {
            // 不设置元素属性基值。结束或中断时原有样式/绑定立即生效。
            var fade = new DoubleAnimation
            {
                From = target.Opacity * .80,
                To = target.Opacity,
                Duration = FadeDuration,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            };
            Storyboard.SetTarget(fade, target);
            Storyboard.SetTargetProperty(fade, "Opacity");
            var board = new Storyboard { FillBehavior = FillBehavior.Stop };
            board.Children.Add(fade);
            _fade = board;
            board.Completed += OnCompleted;
            board.Begin();
        }
        catch (Exception error)
        {
            FailureLog.Write("view-motion.start", error, level: FailureLog.Level.Warning, coalesce: true);
            Stop();
        }
    }

    private void OnCompleted(object? sender, object args)
    {
        if (ReferenceEquals(sender, _fade)) Stop();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, _target)) Stop();
    }

    internal void Stop()
    {
        if (_target is { } target)
        {
            _target = null;
            target.Loaded -= OnLoaded;
            target.Unloaded -= OnUnloaded;
        }

        if (_fade is not { } board) return;
        _fade = null;
        board.Completed -= OnCompleted;
        try
        {
            board.Stop();
        }
        catch (Exception error)
        {
            FailureLog.Write("view-motion.stop", error, level: FailureLog.Level.Warning, coalesce: true);
        }
    }
}
