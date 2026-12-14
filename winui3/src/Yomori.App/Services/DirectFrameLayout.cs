namespace Yomori.Services;

// The producer always writes a native-size image. Only PNG has a smaller destination.
internal readonly record struct DirectFrameLayout(int X, int Y, int Width, int Height, long Budget)
{
    internal static bool SupportsSize(int width, int height) =>
        width is >= 1 and <= 8192 && height is >= 1 and <= 8192 && (long)width * height <= 16777216;

    internal static DirectFrameLayout Create(int width, int height, string format, int[]? crop)
    {
        if (!SupportsSize(width, height))
            throw new InvalidOperationException("显存帧尺寸超限");
        if (format is not ("png" or "d3d11" or "bgra8")) throw new InvalidOperationException("未知显存交付格式");
        if (crop != null && (format != "png" || crop.Length != 4 || crop[0] < 0 || crop[1] < 0 ||
            crop[2] <= 0 || crop[3] <= 0 || crop[0] > width - crop[2] || crop[1] > height - crop[3]))
            throw new InvalidOperationException("裁剪区域超出显存画面");
        int w = crop?[2] ?? width, h = crop?[3] ?? height;
        long input = 4L * width * height, output = 4L * w * h;
        return new(crop?[0] ?? 0, crop?[1] ?? 0, w, h, input + output + (format == "bgra8" ? output + 16 : 0));
    }

    internal (int Width, int Height) Scaled(int maxWidth)
    {
        int w = maxWidth > 0 ? Math.Min(Width, maxWidth) : Width;
        return (w, Math.Max(1, (int)(((long)Height * w + Width / 2) / Width)));
    }
}
