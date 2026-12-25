using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI.ViewManagement;
using Yomori.Helpers;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class DailyOrchestrationPage
{
    private const int DetailDuration = 180;
    private const int ShiftDuration = 120;
    private const double DragThreshold = 4;
    private readonly Dictionary<PlanChannelRow, ChannelMotion> _channelMotions = new();
    private MotionRun? _boardMotion;
    private UISettings? _motionSettings;
    private long _selectorVersion;

    private (PlanScope Scope, string Rule, DateOnly Day, string? Slot) MotionSelection() =>
        (_scope, RuleKey, _day, SelectedSlot()?.Id);

    private void SubscribeMotionPreferences()
    {
        if (_motionSettings is not null) return;
        try
        {
            _motionSettings = new UISettings();
            _motionSettings.AnimationsEnabledChanged += OnMotionPreferenceChanged;
        }
        catch (Exception error)
        {
            _motionSettings = null;
            FailureLog.Write("daily-plan.motion.preference", error, level: FailureLog.Level.Warning, coalesce: true);
        }
    }

    private void UnsubscribeMotionPreferences()
    {
        if (_motionSettings is not { } settings) return;
        _motionSettings = null;
        settings.AnimationsEnabledChanged -= OnMotionPreferenceChanged;
    }

    private void OnMotionPreferenceChanged(UISettings sender, object args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(sender, _motionSettings) || !IsLoaded || ViewMotion.IsEnabled()) return;
            ResetBoardMotion();
            CancelDrag();
        });
    }

    // Only explicit committed selection switches call this. Render/clock/save never start a board animation.
    private void PlayBoardMotion()
    {
        _boardMotion?.Stop();
        _boardMotion = null;
        if (!IsLoaded || BoardMotionHost.XamlRoot is null || !ViewMotion.IsEnabled()) return;
        var transform = (TranslateTransform)BoardMotionHost.RenderTransform;
        _boardMotion = new MotionRun(BoardMotionHost, transform, true, 0, 1, 8, 0, DetailDuration,
            run => { if (ReferenceEquals(_boardMotion, run)) _boardMotion = null; });
        _boardMotion.Begin();
    }

    private void ResetBoardMotion()
    {
        _selectorVersion++;
        _boardMotion?.Stop();
        _boardMotion = null;
        foreach (var row in _channelMotions.Keys.ToArray()) FinishChannelMotion(row);
    }

    // RefreshStrip/RenderPlanBar recreate their buttons. Only restore focus if that exact selector was focused.
    private (Button Button, bool Slot, FocusState State)? CaptureSelectorFocus()
    {
        if (XamlRoot is null || FocusManager.GetFocusedElement(XamlRoot) is not Button button) return null;
        var id = AutomationProperties.GetAutomationId(button) ?? "";
        if (id.StartsWith("BoardSlot", StringComparison.Ordinal)) return (button, true, button.FocusState);
        if (id.StartsWith("BoardDay", StringComparison.Ordinal)) return (button, false, button.FocusState);
        return null;
    }

    private void RestoreSelectorFocus((Button Button, bool Slot, FocusState State)? captured)
    {
        if (captured is not { } focus) return;
        var version = _selectorVersion;
        var index = focus.Slot ? _slotIndex : Weekday;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsLoaded || version != _selectorVersion || XamlRoot is null || focus.Button.Parent is not null) return;
            if (FocusManager.GetFocusedElement(XamlRoot) is FrameworkElement element &&
                !ReferenceEquals(element, focus.Button) && element.FocusState == FocusState.Keyboard &&
                (element is not Button current ||
                 !(AutomationProperties.GetAutomationId(current) ?? "").StartsWith(focus.Slot ? "BoardSlot" : "BoardDay", StringComparison.Ordinal)))
                return;
            var children = focus.Slot ? SlotStrip.Children : WeekStrip.Children;
            foreach (var child in children)
            {
                if (child is Button { Tag: int value } target && value == index)
                {
                    target.Focus(focus.State == FocusState.Unfocused ? FocusState.Programmatic : focus.State);
                    return;
                }
            }
        });
    }

    private static T? NamedChild<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T candidate && candidate.Name == name) return candidate;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (NamedChild<T>(VisualTreeHelper.GetChild(root, i), name) is { } found) return found;
        return null;
    }

    private static T? NamedParent<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        for (DependencyObject? node = root; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is T parent && parent.Name == name) return parent;
        return null;
    }

    private static bool Inside(DependencyObject? node, DependencyObject root)
    {
        for (; node is not null; node = VisualTreeHelper.GetParent(node))
            if (ReferenceEquals(node, root)) return true;
        return false;
    }

    private void MoveFocusBeforeCollapse(Button header)
    {
        if (XamlRoot is not null && NamedParent<Border>(header, "ChannelCardRoot") is { } card &&
            NamedChild<StackPanel>(card, "QueueBodyHost") is { } body &&
            Inside(FocusManager.GetFocusedElement(XamlRoot) as DependencyObject, body))
            header.Focus(FocusState.Programmatic);
    }

    private sealed record ChannelMotion(StackPanel Body, MotionRun Run);

    private void AnimateChannelBody(Button header, PlanChannelRow row)
    {
        var card = NamedParent<Border>(header, "ChannelCardRoot");
        if (card is null || NamedChild<StackPanel>(card, "QueueBodyHost") is not { } body ||
            !ReferenceEquals(body.Tag, row)) return;

        var expanded = row.Expanded;
        // Expanded's OneWay bindings already update hit testing and child enabled state for the whole collapse.
        var transform = (TranslateTransform)body.RenderTransform;
        var fromOpacity = expanded ? 0.0 : 1.0;
        var fromY = expanded ? -6.0 : 0.0;
        if (_channelMotions.Remove(row, out var previous))
        {
            if (ReferenceEquals(previous.Body, body)) (fromOpacity, fromY) = previous.Run.Sample();
            previous.Run.Stop();
        }

        if (!IsLoaded || !ViewMotion.IsEnabled() || body.XamlRoot is null)
        {
            SetBodyState(row, body);
            return;
        }
        // A collapsed body may have zero ActualHeight; Visibility is opened before starting its entrance.
        body.Visibility = Visibility.Visible;
        var run = new MotionRun(body, transform, false, fromOpacity, expanded ? 1 : 0,
            fromY, expanded ? 0 : -6, DetailDuration, completed =>
            {
                if (!_channelMotions.TryGetValue(row, out var current) || !ReferenceEquals(current.Run, completed)) return;
                _channelMotions.Remove(row);
                if (ReferenceEquals(body.Tag, row)) SetBodyState(row, body);
            });
        _channelMotions[row] = new ChannelMotion(body, run);
        run.Begin();
    }

    private static void SetBodyState(PlanChannelRow row, StackPanel body)
    {
        var open = row.Expanded && row.Scripts.Count > 0;
        body.Opacity = 1;
        ((TranslateTransform)body.RenderTransform).Y = 0;
        body.Visibility = Show(open);
    }

    private void FinishChannelMotion(PlanChannelRow row)
    {
        if (!_channelMotions.Remove(row, out var state)) return;
        state.Run.Stop();
        if (ReferenceEquals(state.Body.Tag, row)) SetBodyState(row, state.Body);
    }

    private void OnQueueBodyLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is StackPanel { Tag: PlanChannelRow row } body && !_channelMotions.ContainsKey(row))
            SetBodyState(row, body);
    }

    private void OnQueueBodyUnloaded(object sender, RoutedEventArgs args)
    {
        if (sender is StackPanel { Tag: PlanChannelRow row } body &&
            _channelMotions.TryGetValue(row, out var state) && ReferenceEquals(state.Body, body))
            FinishChannelMotion(row);
    }

    /// <summary>One owned storyboard per visual. Retarget from a sampled cubic progress, not a stale base value.</summary>
    private sealed class MotionRun
    {
        private readonly FrameworkElement _element;
        private readonly TranslateTransform _transform;
        private readonly bool _horizontal, _animateOpacity;
        private readonly double _fromOpacity, _toOpacity, _fromOffset, _toOffset;
        private readonly int _duration;
        private readonly Action<MotionRun>? _completed;
        private Storyboard? _board;
        private long _started;

        internal MotionRun(FrameworkElement element, TranslateTransform transform, bool horizontal,
            double? fromOpacity, double? toOpacity, double fromOffset, double toOffset, int duration,
            Action<MotionRun>? completed = null)
        {
            _element = element; _transform = transform; _horizontal = horizontal;
            _animateOpacity = fromOpacity.HasValue && toOpacity.HasValue;
            _fromOpacity = fromOpacity ?? 1; _toOpacity = toOpacity ?? 1;
            _fromOffset = fromOffset; _toOffset = toOffset; _duration = duration; _completed = completed;
        }

        internal (double Opacity, double Offset) Sample()
        {
            if (_board is null) return (_toOpacity, _toOffset);
            var t = Math.Clamp(Stopwatch.GetElapsedTime(_started).TotalMilliseconds / _duration, 0, 1);
            var eased = 1 - Math.Pow(1 - t, 3);
            return (_fromOpacity + (_toOpacity - _fromOpacity) * eased,
                _fromOffset + (_toOffset - _fromOffset) * eased);
        }

        internal void Begin()
        {
            try
            {
                SetFinal();
                var board = new Storyboard { FillBehavior = FillBehavior.Stop };
                board.Children.Add(Animation(_transform, _horizontal ? "X" : "Y", _fromOffset, _toOffset));
                if (_animateOpacity) board.Children.Add(Animation(_element, "Opacity", _fromOpacity, _toOpacity));
                _board = board;
                board.Completed += OnCompleted;
                _started = Stopwatch.GetTimestamp();
                board.Begin();
            }
            catch (Exception error)
            {
                FailureLog.Write("daily-plan.motion.start", error, level: FailureLog.Level.Warning, coalesce: true);
                Stop();
                _completed?.Invoke(this);
            }
        }

        private DoubleAnimation Animation(DependencyObject target, string property, double from, double to)
        {
            var animation = new DoubleAnimation
            {
                From = from, To = to, Duration = new Duration(TimeSpan.FromMilliseconds(_duration)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            return animation;
        }

        private void OnCompleted(object? sender, object args)
        {
            if (!ReferenceEquals(sender, _board)) return;
            Stop();
            _completed?.Invoke(this);
        }

        private void SetFinal()
        {
            if (_animateOpacity) _element.Opacity = _toOpacity;
            if (_horizontal) _transform.X = _toOffset;
            else _transform.Y = _toOffset;
        }

        internal void Stop()
        {
            var board = _board;
            _board = null;
            if (board is not null)
            {
                board.Completed -= OnCompleted;
                try { board.Stop(); }
                catch (Exception error)
                {
                    FailureLog.Write("daily-plan.motion.stop", error, level: FailureLog.Level.Warning, coalesce: true);
                }
            }
            SetFinal();
        }
    }

    private sealed class DragRow(FrameworkElement container, Grid slot, Grid visual, Border line,
        CalendarDragGeometry.Slot geometry)
    {
        internal readonly FrameworkElement Container = container;
        internal readonly Grid Slot = slot, Visual = visual;
        internal readonly Border Line = line;
        internal readonly CalendarDragGeometry.Slot Geometry = geometry;
        internal readonly TranslateTransform Translate = (TranslateTransform)visual.RenderTransform;
        internal readonly int ZIndex = Canvas.GetZIndex(container);
        internal MotionRun? Shift;
        internal double Goal;
    }

    private sealed class DragSession(Border grip, uint pointer, PlanChannelRow channel, PlanScriptRow source,
        ItemsControl queue, Point pressed, Point viewport, (PlanScope Scope, string Rule, DateOnly Day, string? Slot) selection,
        bool animate)
    {
        internal readonly Border Grip = grip;
        internal readonly uint Pointer = pointer;
        internal readonly PlanChannelRow Channel = channel;
        internal readonly PlanScriptRow Source = source;
        internal readonly ItemsControl Queue = queue;
        internal readonly Point Pressed = pressed;
        internal readonly Point PressedViewport = viewport;
        internal Point LastViewport = viewport;
        internal readonly (PlanScope Scope, string Rule, DateOnly Day, string? Slot) Selection = selection;
        internal readonly bool Animate = animate;
        internal DragRow[]? Rows;
        internal CalendarDragGeometry.Slot[]? Geometry;
        internal int Destination = -1;
    }

    private DragSession? _drag;

    private void OnGripPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!Editable || _busy || _drag is not null || sender is not Border { Tag: PlanScriptRow row } grip ||
            row.Total < 2 || !e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed ||
            NamedParent<ItemsControl>(grip, "QueueRows") is not { } queue ||
            NamedParent<Border>(grip, "ChannelCardRoot")?.Tag is not PlanChannelRow channel ||
            !channel.Expanded || !LiveRow(channel, row)) return;

        _boardMotion?.Stop();
        _boardMotion = null;
        FinishChannelMotion(channel);
        if (!grip.CapturePointer(e.Pointer)) return;
        _drag = new DragSession(grip, e.Pointer.PointerId, channel, row, queue,
            e.GetCurrentPoint(queue).Position, e.GetCurrentPoint(BoardScroll).Position, MotionSelection(), ViewMotion.IsEnabled());
        e.Handled = true;
    }

    private bool LiveRow(PlanChannelRow channel, PlanScriptRow row) =>
        _rows.Contains(channel) && channel.Expanded && row.EntryIndex >= 0 &&
        row.EntryIndex < channel.Scripts.Count && ReferenceEquals(channel.Scripts[row.EntryIndex], row);

    // Snapshot the original layout before any movement. No subsequent hit test against translated rows.
    private bool BeginDrag(DragSession session)
    {
        var total = session.Channel.Scripts.Count;
        if (session.Queue.Items.Count != total) return false;
        var rows = new DragRow[total];
        for (var i = 0; i < total; i++)
        {
            if (session.Queue.ContainerFromIndex(i) is not FrameworkElement container ||
                NamedChild<Grid>(container, "DragRowSlot") is not { } slot ||
                !ReferenceEquals(slot.Tag, session.Channel.Scripts[i]) ||
                NamedChild<Grid>(slot, "DragRowVisual") is not { } visual ||
                NamedChild<Border>(slot, "DragDropLine") is not { } line ||
                slot.ActualHeight <= 0) return false;
            var top = slot.TransformToVisual(session.Queue).TransformPoint(new Point()).Y;
            if (!double.IsFinite(top) || (i > 0 && top < rows[i - 1].Geometry.Bottom - .5)) return false;
            rows[i] = new DragRow(container, slot, visual, line, new CalendarDragGeometry.Slot(top, slot.ActualHeight));
        }
        session.Rows = rows;
        session.Geometry = rows.Select(row => row.Geometry).ToArray();
        session.Queue.SizeChanged += OnDragGeometryChanged;
        foreach (var row in rows) row.Slot.SizeChanged += OnDragGeometryChanged;
        var source = rows[session.Source.EntryIndex];
        if (session.Animate)
        {
            source.Visual.Opacity = .4;
            Canvas.SetZIndex(source.Container, 100);
        }
        else session.Grip.Opacity = .5;
        return true;
    }

    private void OnDragGeometryChanged(object sender, SizeChangedEventArgs args) => CancelDrag();

    private void OnGripMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is not { } session || !ReferenceEquals(sender, session.Grip) || e.Pointer.PointerId != session.Pointer) return;
        if (!Editable || _busy || !LiveRow(session.Channel, session.Source))
        {
            CancelDrag();
            return;
        }
        try
        {
            var point = e.GetCurrentPoint(session.Queue).Position;
            var viewport = e.GetCurrentPoint(BoardScroll).Position;
            session.LastViewport = viewport;
            if (session.Rows is null)
            {
                if (Math.Abs(viewport.Y - session.PressedViewport.Y) < DragThreshold) return;
                if (!BeginDrag(session)) { CancelDrag(); return; }
            }
            UpdateDragVisual(session, point, viewport);
            e.Handled = true;
        }
        catch (Exception error)
        {
            FailureLog.Write("daily-plan.motion.drag", error, level: FailureLog.Level.Warning, coalesce: true);
            CancelDrag();
        }
    }

    private void OnBoardViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        if (_drag is not { Rows: not null } session) return;
        try
        {
            // During scrolling the pointer may stay still. Reproject it into the original queue coordinate system.
            var point = BoardScroll.TransformToVisual(session.Queue).TransformPoint(session.LastViewport);
            UpdateDragVisual(session, point, session.LastViewport);
        }
        catch (Exception error)
        {
            FailureLog.Write("daily-plan.motion.drag-scroll", error, level: FailureLog.Level.Warning, coalesce: true);
            CancelDrag();
        }
    }

    private void UpdateDragVisual(DragSession session, Point point, Point boardPoint)
    {
        var rows = session.Rows!;
        var geometry = session.Geometry!;
        var sourceIndex = session.Source.EntryIndex;
        var target = point.X >= 0 && point.X <= session.Queue.ActualWidth
            ? CalendarDragGeometry.Destination(geometry, sourceIndex, point.Y) : -1;
        // Also reject a point outside the visible board viewport, even if it maps onto hidden rows.
        if (boardPoint.X < 0 || boardPoint.Y < 0 || boardPoint.X > BoardScroll.ViewportWidth ||
            boardPoint.Y > BoardScroll.ViewportHeight) target = -1;
        if (session.Animate)
            rows[sourceIndex].Translate.Y = target < 0 ? 0 : point.Y - session.Pressed.Y;

        if (target != session.Destination)
        {
            session.Destination = target;
            for (var i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                row.Line.Visibility = Visibility.Collapsed;
                if (i != sourceIndex && session.Animate)
                    ShiftRow(row, CalendarDragGeometry.Offset(geometry, sourceIndex, target, i));
            }
            if (target >= 0 && target != sourceIndex)
            {
                rows[target].Line.VerticalAlignment = target < sourceIndex ? VerticalAlignment.Top : VerticalAlignment.Bottom;
                rows[target].Line.Visibility = Visibility.Visible;
            }
        }
    }

    private static void ShiftRow(DragRow row, double target)
    {
        if (Math.Abs(row.Goal - target) < .5) return;
        var from = row.Shift is { } previous ? previous.Sample().Offset : row.Translate.Y;
        row.Shift?.Stop();
        row.Goal = target;
        var run = new MotionRun(row.Visual, row.Translate, false, null, null, from, target, ShiftDuration,
            completed => { if (ReferenceEquals(row.Shift, completed)) row.Shift = null; });
        row.Shift = run;
        run.Begin();
    }

    private void OnGripReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is not { } session || !ReferenceEquals(sender, session.Grip) || e.Pointer.PointerId != session.Pointer) return;
        OnGripMoved(sender, e);
        if (!ReferenceEquals(_drag, session)) return;
        var to = session.Destination;
        var from = session.Source;
        var valid = session.Rows is not null && to >= 0 && to < from.Total && to != from.EntryIndex &&
            session.Selection == MotionSelection() && LiveRow(session.Channel, from);
        CancelDrag();
        if (valid) CommitDragMove(from, to);
        e.Handled = true;
    }

    private void OnGripLost(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is { } session && ReferenceEquals(sender, session.Grip) && e.Pointer.PointerId == session.Pointer)
            CancelDrag();
    }

    private void CancelDrag()
    {
        if (_drag is not { } session) return;
        _drag = null; // ReleasePointerCaptures can synchronously call OnGripLost.
        session.Queue.SizeChanged -= OnDragGeometryChanged;
        if (session.Rows is { } rows)
        {
            foreach (var row in rows)
            {
                row.Slot.SizeChanged -= OnDragGeometryChanged;
                row.Shift?.Stop();
                row.Shift = null;
                row.Translate.Y = 0;
                row.Visual.Opacity = 1;
                row.Line.Visibility = Visibility.Collapsed;
                Canvas.SetZIndex(row.Container, row.ZIndex);
            }
        }
        session.Grip.Opacity = 1;
        session.Grip.ReleasePointerCaptures();
    }
}
