using System.Drawing;
using Yomori.Models;

internal static class SurfaceSwapChecks
{
    public static Task Run()
    {
        var layout = new RectangleF(0, 0, 312, 212);
        SurfaceSwap.Slot[] slots =
        [
            new(new RectangleF(0, 0, 200, 212), true),
            new(new RectangleF(212, 0, 100, 100), true),
            new(new RectangleF(212, 112, 100, 100), true),
        ];
        var start = new PointF(10, 10);
        void Check(int expected, float x, float y, int previous = -1)
        {
            var actual = SurfaceSwap.FindTarget(slots, 0, previous, start, new PointF(x, y), layout);
            if (actual != expected) throw new InvalidOperationException($"Drop at {x},{y}: {actual} != {expected}");
        }

        Check(-1, 51, 10); // 29% of the smaller cell
        Check(1, 52, 10);  // 30%, pointer still inside the source
        Check(2, 90, 80);  // larger overlap wins
        Check(1, 220, 90, 2); // pointer overrides both overlap and previous target
        Check(2, 212, 112);
        Check(1, 206, 10); // splitter gap
        Check(-1, 10, 10, 1);
        Check(-1, 220, -1, 1);
        start = new PointF(10, 106);
        Check(-1, 80, 106);
        Check(2, 80, 106, 2);
        slots[1] = slots[1] with { Enabled = false };
        Check(-1, 220, 90, 2);
        if (SurfaceSwap.FindTarget(slots, 2, -1, new PointF(222, 122), new PointF(80, 100), layout) != 0)
            throw new InvalidOperationException("Thumbnail to main");

        string[] ids = ["A", "B", "C"];
        foreach (var main in new string?[] { null, "", "A", "B", "C" })
        {
            var order = new SurfacePageOrder(ids, main);
            var visible = order.Display(ids);
            for (var i = 0; i < ids.Length; i++)
            for (var j = 0; j < ids.Length; j++)
            {
                if (i == j) continue;
                var expected = visible.ToArray();
                (expected[i], expected[j]) = (expected[j], expected[i]);
                var result = order.Exchange(ids, 4, 0, visible, i, j) ?? throw new InvalidOperationException("No swap");
                var saved = new SurfacePageOrder(result.Order, result.NewMain ?? main);
                if (!saved.Display(ids).SequenceEqual(expected) ||
                    result.NewMain != (main != null && (i == 0 || j == 0) ? expected[0] : null))
                    throw new InvalidOperationException($"Wrong slot after reload: main={main}, {i} -> {j}");
            }
        }

        string[] channels = ["A", "B", "C", "D", "E", "F", "G"];
        var paged = new SurfacePageOrder(["F", "B", "A", "E"], "G");
        var page = paged.Exchange(channels, 4, 1, ["G", "F", "E"], 0, 2);
        if (page is not { } swap || swap.NewMain != "E" || string.Concat(swap.Order) != "BACDEFG")
            throw new InvalidOperationException("Page-local order or primary lost");
        if (paged.Exchange(channels, 4, 1, ["G", "E", "F"], 0, 2) != null)
            throw new InvalidOperationException("Stale visible order accepted");
        return Task.CompletedTask;
    }
}
