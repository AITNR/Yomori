using System.Drawing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Yomori.Models;

namespace Yomori.Views;

public sealed partial class RdpMultiViewPage
{
    private sealed record SwapDrag(RdpSurfaceCell Source, int From, uint PointerId, PointF Start,
        string Signature, SurfaceSwap.Slot[] Slots)
    {
        public int Target { get; set; } = -1;
        public TranslateTransform? Transform { get; set; }
        public bool Frozen { get; set; }
    }

    private SwapDrag? _swap;

    private static bool CanSwap(RdpSurfaceCell cell) => cell.SwapEnabled
        && cell.Visibility == Visibility.Visible && cell.ActualWidth > 0 && cell.ActualHeight > 0
        && !string.IsNullOrEmpty(cell.ChannelId) && !VM.IsSurfacePoppedOut(cell.ChannelId);

    private bool SwapSlotsAvailable(SwapDrag drag)
    {
        if (drag.Slots.Length != _slotCells.Count || _slotCells[drag.From] != drag.Source) return false;
        for (var i = 0; i < drag.Slots.Length; i++)
        {
            if (drag.Slots[i].Enabled != CanSwap(_slotCells[i])) return false;
        }
        return true;
    }

    private PointF SwapPoint(PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(SurfaceLayout).Position;
        return new PointF((float)p.X, (float)p.Y);
    }

    private void OnSwapGripPressed(object? sender, PointerRoutedEventArgs e)
    {
        if (!_pageAlive || _swap != null || _promoteAnimating || _surfaceLayoutBoard != null || _splitterPressing
            || sender is not RdpSurfaceCell cell || !_slotOf.TryGetValue(cell, out var from)
            || _slotCells.Count < 2 || !CanSwap(cell)) return;

        var slots = new SurfaceSwap.Slot[_slotCells.Count];
        foreach (var (visible, bounds) in CaptureCellBounds())
        {
            if (!_slotOf.TryGetValue(visible, out var index)) continue;
            var rect = new RectangleF((float)bounds.X, (float)bounds.Y, (float)bounds.Width, (float)bounds.Height);
            slots[index] = new SurfaceSwap.Slot(rect, CanSwap(visible));
        }
        if (!slots[from].Enabled || !cell.SwapGrip.CapturePointer(e.Pointer)) return;

        _swap = new SwapDrag(cell, from, e.Pointer.PointerId, SwapPoint(e), _lastLayoutSignature, slots);
        // 按下到越过拖动门槛之间也保持把手可见，避免快速移出标题栏时丢失捕获。
        cell.SetSwapGripDragging(true);
        e.Handled = true;
    }

    private int FindSwapTarget(SwapDrag drag, PointF point)
    {
        var layout = new RectangleF(0, 0, (float)SurfaceLayout.ActualWidth, (float)SurfaceLayout.ActualHeight);
        return SurfaceSwap.FindTarget(drag.Slots, drag.From, drag.Target, drag.Start, point, layout);
    }

    private void OnSwapGripMoved(object? sender, PointerRoutedEventArgs e)
    {
        if (_swap is not { } drag || sender != drag.Source || drag.PointerId != e.Pointer.PointerId) return;
        e.Handled = true;
        var point = SwapPoint(e);
        if (drag.Transform is null)
        {
            if (!SurfaceSwap.PastThreshold(drag.Start, point)) return;
            drag.Transform = new TranslateTransform();
            drag.Source.RenderTransform = drag.Transform;
            Canvas.SetZIndex(drag.Source, 1);
            drag.Source.Opacity = 0.6;
            drag.Source.SetSwapPlaceholder(true);
            if (VM.IsMstscaxMode)
            {
                drag.Frozen = true;
                FreezeWithCache();
            }
            drag.Source.SetSwapCursor(true);
        }

        drag.Transform.X = point.X - drag.Start.X;
        drag.Transform.Y = point.Y - drag.Start.Y;
        var target = FindSwapTarget(drag, point);
        if (target == drag.Target) return;
        drag.Target = target;
        drag.Source.SetSwapCursor(target < 0);
        if (target < 0)
        {
            SwapTargetOutline.Visibility = Visibility.Collapsed;
            return;
        }

        var cell = _slotCells[target];
        Grid.SetRow(SwapTargetOutline, Grid.GetRow(cell));
        Grid.SetColumn(SwapTargetOutline, Grid.GetColumn(cell));
        Grid.SetRowSpan(SwapTargetOutline, Grid.GetRowSpan(cell));
        Grid.SetColumnSpan(SwapTargetOutline, Grid.GetColumnSpan(cell));
        SwapTargetOutline.Visibility = Visibility.Visible;
    }

    private void OnSwapGripReleased(object? sender, PointerRoutedEventArgs e)
    {
        if (_swap is not { } drag || sender != drag.Source || drag.PointerId != e.Pointer.PointerId) return;
        e.Handled = true;
        // 快速拖放可能没有最后一帧 PointerMoved，不能直接提交上次高亮的格子。
        var target = FindSwapTarget(drag, SwapPoint(e));
        EndSwapDrag();
        if (target >= 0 && drag.Signature == _lastLayoutSignature && SwapSlotsAvailable(drag))
            SwapSlots(drag.From, target);
    }

    private void OnSwapGripCanceled(object? sender, PointerRoutedEventArgs e)
    {
        if (_swap is { } drag && sender == drag.Source && drag.PointerId == e.Pointer.PointerId)
            EndSwapDrag();
    }

    private void EndSwapDrag()
    {
        if (_swap is not { } drag) return;
        _swap = null; // 释放捕获会再次触发 PointerCaptureLost，必须先清掉会话。
        var cell = drag.Source;
        cell.SwapGrip.ReleasePointerCaptures();
        cell.SetSwapGripDragging(false);
        if (drag.Transform is not null)
        {
            SwapTargetOutline.Visibility = Visibility.Collapsed;
            cell.RenderTransform = null;
            Canvas.SetZIndex(cell, 0);
            cell.Opacity = 1;
            cell.SetSwapPlaceholder(false);
            cell.SetSwapCursor(false);
        }
        if (drag.Frozen) UnfreezeHosts();
    }

    private SurfacePageOrder CurrentPageOrder() => new(VM.Config.Window.SurfaceSlotOrder,
        CurrentLayoutMode == WindowConfig.SurfaceLayoutMain ? VM.Config.Window.SurfaceMainChannel : null);

    private void SwapSlots(int from, int to)
    {
        if (!_pageAlive || _swap != null || (uint)from >= (uint)_slotCells.Count || (uint)to >= (uint)_slotCells.Count
            || !CanSwap(_slotCells[from]) || !CanSwap(_slotCells[to])) return;
        var visible = _slotCells.Select(cell => cell.ChannelId).ToArray();
        var swap = CurrentPageOrder().Exchange(VM.SurfaceGridChannelIds, GridPageSize, _gridPage, visible, from, to);
        if (swap is not { } result) return;

        VM.Config.Window.SurfaceSlotOrder = result.Order;
        if (result.NewMain != null) VM.Config.Window.SurfaceMainChannel = result.NewMain;
        SaveSurfaceLayoutPreference("surface-layout.save-slot-order");
        _lastLayoutSignature = string.Empty;
        RelayoutWithFlip(announce: $"已与画面 {to + 1} 交换");
    }
}
