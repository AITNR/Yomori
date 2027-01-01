using System;
using System.Globalization;

namespace Yomori.Domain.Skydive;

// A single reviewed left click in original client pixels. Never rescale after confirmation.
public readonly record struct ReviewedClick(int X, int Y, int Width, int Height)
{
    public bool Valid => TryGrid(out _);
    public bool TryGrid(out (int X, int Y, int Width, int Height) grid)
    {
        grid = default;
        if (!Axis(X, Width, out int x, out int w) || !Axis(Y, Height, out int y, out int h)) return false;
        grid = (x, y, w, h);
        return true;
    }
    // Match automation.rs Geometry::point exactly. Never round to a neighbouring source pixel.
    private static bool Axis(int pixel, int size, out int index, out int cells)
    {
        index = cells = 0;
        if (size is < 1 or > 8192 || pixel < 0 || pixel >= size) return false;
        for (cells = Math.Clamp(size, 64, 1280); cells >= 64; cells--)
        {
            index = (int)((pixel + 0.5) * cells / size);
            if ((int)Math.Floor((index + 0.5) * ((double)size / cells)) == pixel) return true;
        }
        return false;
    }
    public string Token => FormattableString.Invariant($"click:{X}:{Y}:{Width}:{Height}");
    public static bool TryRead(string? text, out ReviewedClick point)
    {
        point = default;
        if (text?.Split(':') is not ["click", var x, var y, var width, var height]) return false;
        static bool Number(string s, out int n) => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out n);
        if (!Number(x, out int px) || !Number(y, out int py) || !Number(width, out int w) || !Number(height, out int h)) return false;
        point = new(px, py, w, h);
        return point.Valid && point.Token == text;
    }
    public static string Confirmation(string action) => TryRead(action, out _) ? "confirm-" + action : "confirm-key-" + action;
}
