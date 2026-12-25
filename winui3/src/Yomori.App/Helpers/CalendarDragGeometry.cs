using System;
using System.Collections.Generic;

namespace Yomori.Helpers;

/// <summary>Drag targets are insertion positions in the original, unmoved queue, never the moving visuals.</summary>
internal static class CalendarDragGeometry
{
    internal readonly record struct Slot(double Top, double Height)
    {
        internal double Bottom => Top + Height;
    }

    internal static int Destination(IReadOnlyList<Slot> rows, int from, double y)
    {
        if (from < 0 || from >= rows.Count || !double.IsFinite(y) || rows.Count < 2 ||
            y < rows[0].Top || y > rows[rows.Count - 1].Bottom) return -1;

        var before = rows.Count;
        for (var i = 0; i < rows.Count; i++)
        {
            if (i == from) continue;
            if (y < rows[i].Top + rows[i].Height / 2)
            {
                before = i;
                break;
            }
        }
        return before > from ? before - 1 : before;
    }

    internal static double Offset(IReadOnlyList<Slot> rows, int from, int to, int row)
    {
        if (from < 0 || from >= rows.Count || to < 0 || to >= rows.Count || from == to || row == from)
            return 0;
        if (to > from && row > from && row <= to) return -rows[from].Height;
        if (to < from && row >= to && row < from) return rows[from].Height;
        return 0;
    }
}
