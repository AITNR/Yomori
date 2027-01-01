using System;
using System.Globalization;

namespace Yomori.Domain.Skydive;

// A single reviewed left click in original client pixels. Never rescale after confirmation.
public readonly record struct ReviewedClick(int X, int Y, int Width, int Height)
{
    public bool Valid => Width is > 0 and <= 16384 && Height is > 0 and <= 16384 &&
        X >= 0 && X < Width && Y >= 0 && Y < Height;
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
