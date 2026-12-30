namespace Yomori.Services;

internal static class FreezeBlur
{
    // Three separable box passes, extending edge pixels and truncating each channel after each axis.
    internal static void Apply(byte[] pixels, int width, int height, int stride)
    {
        int radius = Math.Min(6, Math.Min(width, height) / 2);
        if (radius <= 0) return;
        var scratch = new byte[pixels.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            Axis(pixels, scratch, height, width, stride, 4, radius);
            Axis(scratch, pixels, width, height, 4, stride, radius);
        }
    }

    private static void Axis(byte[] source, byte[] destination, int lines, int length, int lineStep, int pixelStep, int radius)
    {
        int window = radius * 2 + 1;
        for (int line = 0; line < lines; line++)
        for (int channel = 0; channel < 4; channel++)
        {
            int start = line * lineStep + channel;
            int sum = 0;
            for (int k = -radius; k <= radius; k++)
                sum += source[start + Math.Clamp(k, 0, length - 1) * pixelStep];
            for (int i = 0; i < length; i++)
            {
                destination[start + i * pixelStep] = (byte)(sum / window);
                int leaving = Math.Max(0, i - radius);
                int entering = Math.Min(length - 1, i + radius + 1);
                sum += source[start + entering * pixelStep] - source[start + leaving * pixelStep];
            }
        }
    }
}
