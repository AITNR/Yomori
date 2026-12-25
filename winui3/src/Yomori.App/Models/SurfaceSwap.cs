using System.Drawing;

namespace Yomori.Models;

/// <summary>按下时的格子位置不随拖动预览移动。所有坐标均相对 SurfaceLayout，单位 DIP。</summary>
internal static class SurfaceSwap
{
    internal readonly record struct Slot(RectangleF Bounds, bool Enabled);

    public static bool PastThreshold(PointF start, PointF point) =>
        Math.Abs(point.X - start.X) >= 4 || Math.Abs(point.Y - start.Y) >= 4;

    public static int FindTarget(Slot[] slots, int from, int previous, PointF start, PointF point, RectangleF layout)
    {
        if (!layout.Contains(point) || !PastThreshold(start, point) || !slots[from].Enabled)
            return -1;

        var preview = slots[from].Bounds;
        preview.Offset(point.X - start.X, point.Y - start.Y);
        var best = -1;
        var bestRatio = 0f;
        var bestDistance = float.MaxValue;
        var tied = false;
        for (var i = 0; i < slots.Length; i++)
        {
            if (i == from) continue;
            var (bounds, enabled) = slots[i];
            // 指针明确落在某格时，不让其他格的重叠面积抢走目标。
            if (bounds.Contains(point)) return enabled ? i : -1;
            if (!enabled) continue;

            var overlap = RectangleF.Intersect(preview, bounds);
            var area = Math.Min(preview.Width * preview.Height, bounds.Width * bounds.Height);
            if (area <= 0) continue;
            var ratio = overlap.Width * overlap.Height / area;
            if (ratio < 0.30f) continue;

            // 大格可能同时盖住右侧两格。覆盖率接近时，选更靠近指针的那个。
            var dx = bounds.Left + bounds.Width / 2 - point.X;
            var dy = bounds.Top + bounds.Height / 2 - point.Y;
            var distance = dx * dx + dy * dy;
            var close = Math.Abs(ratio - bestRatio) <= 0.02f;
            if (close && distance == bestDistance)
            {
                if (previous == i) best = i;
                tied = best != previous;
            }
            else if (close ? distance < bestDistance : ratio > bestRatio)
            {
                best = i;
                bestRatio = ratio;
                bestDistance = distance;
                tied = false;
            }
        }
        return tied ? -1 : best;
    }
}

/// <summary>先分页，后排序、提主。渲染和提交交换必须看到同一组槽位。</summary>
internal sealed class SurfacePageOrder
{
    private readonly Dictionary<string, int> _rank = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? _main;

    // null 表示非主画面模式；空字符串表示本页默认第一格为主。
    public SurfacePageOrder(IReadOnlyList<string> order, string? main)
    {
        _main = main;
        for (var i = 0; i < order.Count; i++) _rank.TryAdd(order[i], i);
    }

    public List<string> Display(IEnumerable<string> page) => page
        .OrderBy(id => string.Equals(id, _main, StringComparison.OrdinalIgnoreCase)
            ? -1 : _rank.GetValueOrDefault(id, int.MaxValue))
        .ToList();

    public (List<string> Order, string? NewMain)? Exchange(IReadOnlyList<string> channels, int pageSize,
        int pageIndex, IReadOnlyList<string> visible, int from, int to)
    {
        if (from == to || from < 0 || to < 0 || from >= visible.Count || to >= visible.Count) return null;
        var start = pageIndex * pageSize;
        var ordered = channels.Chunk(pageSize).SelectMany(page => Display(page)).ToList();
        if (!ordered.Skip(start).Take(pageSize).SequenceEqual(visible, StringComparer.OrdinalIgnoreCase))
            return null; // 列表已经改变，但 UI 还没刷新，不能把旧下标用于新通道。

        var i = start + from;
        var j = start + to;
        (ordered[i], ordered[j]) = (ordered[j], ordered[i]);
        var newMain = _main != null && (from == 0 || to == 0) ? ordered[start] : null;
        return (ordered, newMain);
    }
}
