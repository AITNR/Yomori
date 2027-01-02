using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace Yomori.Domain.Skydive;

// Tokens include the original client geometry. An approval cannot switch gestures or destinations.
public readonly record struct ReviewedPointer(int X, int Y, int Width, int Height, string Gesture = "click", int EndX = -1, int EndY = -1)
{
    public static readonly System.Collections.Generic.IReadOnlyList<string> Gestures = Array.AsReadOnly(new[]
        { "click", "right_click", "middle_click", "move", "scroll_up", "scroll_down", "drag" });
    public bool Valid => TryGrid(out _);
    public bool TryGrid(out (int X, int Y, int Width, int Height, int EndX, int EndY) grid)
    {
        grid = default;
        bool drag = Gesture == "drag";
        if (!Gestures.Contains(Gesture) ||
            (drag ? EndX < 0 || EndY < 0 || X == EndX && Y == EndY : EndX != -1 || EndY != -1) ||
            !Axis(X, EndX, Width, out int x, out int ex, out int w) ||
            !Axis(Y, EndY, Height, out int y, out int ey, out int h)) return false;
        grid = (x, y, w, h, ex, ey);
        return true;
    }
    // Geometry::point uses a single grid for every point in a row. Require both endpoints to round-trip.
    private static bool Axis(int pixel, int end, int size, out int index, out int last, out int cells)
    {
        index = last = cells = 0;
        if (size is < 1 or > 8192 || pixel < 0 || pixel >= size || end >= size) return false;
        for (cells = Math.Clamp(size, 64, 1280); cells >= 64; cells--)
        {
            double scale = (double)size / cells;
            index = (int)((pixel + 0.5) * cells / size);
            if ((int)Math.Floor((index + 0.5) * scale) != pixel) continue;
            if (end < 0) return true;
            last = (int)((end + 0.5) * cells / size);
            if ((int)Math.Floor((last + 0.5) * scale) == end) return true;
        }
        return false;
    }
    public string Token => FormattableString.Invariant($"{Gesture}:{X}:{Y}:{Width}:{Height}") +
        (Gesture == "drag" ? FormattableString.Invariant($":{EndX}:{EndY}") : "");
    public static bool TryRead(string? text, out ReviewedPointer point)
    {
        point = default;
        if (text == null || text.Length > 64) return false;
        var parts = text.Split(':');
        if (parts.Length != (parts[0] == "drag" ? 7 : 5)) return false;
        Span<int> numbers = stackalloc int[6];
        numbers.Fill(-1);
        for (int i = 1; i < parts.Length; i++)
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i - 1])) return false;
        point = new(numbers[0], numbers[1], numbers[2], numbers[3], parts[0], numbers[4], numbers[5]);
        return point.Valid && point.Token == text;
    }
    public static string Confirmation(string action) => TryRead(action, out _) ? "confirm-" + action : "confirm-key-" + action;
    public string Payload()
    {
        if (!TryGrid(out var grid)) throw new InvalidOperationException();
        var (x, y, _, _, endX, endY) = grid;
        object row = Gesture switch
        {
            "move" => new { type = "move", x, y },
            "scroll_up" or "scroll_down" => new { type = "scroll", x, y, dx = 0, dy = Gesture == "scroll_up" ? 120 : -120 },
            "drag" => new { type = "drag", button = "left", ms = 300, points = new[] { new { x, y }, new { x = endX, y = endY } } },
            _ => new { type = "click", x, y, button = Gesture switch { "right_click" => "right", "middle_click" => "middle", _ => "left" },
                count = 1, modifiers = Array.Empty<string>(), ms = 40 }
        };
        return JsonSerializer.Serialize(new[] { row });
    }
}

public static class ReviewedKey
{
    // Keep modifiers in canonical order. The Rust sky owner accepts one ordinary key
    // with Ctrl for editing, Alt for arrows, or Shift for selection and typing.
    private static readonly string[] Arrows = ["up", "down", "left", "right"];
    private static readonly string[] Editing = [.. Arrows, "home", "end", "backspace", "delete", "a", "f", "z", "y", "b", "i", "u"];
    private static readonly string[] Singles = new[]
    {
        "up", "down", "left", "right", "enter", "escape", "space", "backspace", "tab", "home", "end",
        "pageup", "pagedown", "insert", "delete", "f1", "f2", "f3", "f4", "f5", "f6", "f7", "f10", "f11", "f12"
    }.Concat("abcdefghijklmnopqrstuvwxyz0123456789".Select(c => c.ToString())).ToArray();
    public static readonly System.Collections.Generic.IReadOnlyList<string> Names = Array.AsReadOnly(Singles
        .Concat(Singles.Select(key => "shift+" + key))
        .Concat(Editing.Select(key => "ctrl+" + key))
        .Concat(Editing.Select(key => "ctrl+shift+" + key))
        .Concat(Arrows.Select(key => "alt+" + key))
        .Concat(Arrows.Select(key => "alt+shift+" + key))
        // The agent rejects Shift together with either clipboard scan code, even with Ctrl.
        .Where(key => key is not ("shift+insert" or "shift+delete" or "ctrl+shift+delete")).ToArray());
    public static bool Allowed(string? key) => key != null && Names.Contains(key);
}
