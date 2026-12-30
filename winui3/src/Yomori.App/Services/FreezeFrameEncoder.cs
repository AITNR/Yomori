using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Yomori.Services;

// Static transitions need sharp and blurred versions of the same crop. Never used for live frames.
internal static class FreezeFrameEncoder
{
    internal static (byte[] Sharp, byte[] Blurred)? Encode(Bitmap source, Rectangle rect)
    {
        var crop = Rectangle.Intersect(rect, new Rectangle(0, 0, source.Width, source.Height));
        if (crop.Width < 8 || crop.Height < 8) return null;
        int width = Math.Max(8, crop.Width / 2), height = Math.Max(8, crop.Height / 2);
        var bounds = new Rectangle(0, 0, width, height);
        using var small = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(small))
        {
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.DrawImage(source, bounds, crop, GraphicsUnit.Pixel);
        }
        var sharp = Png(small);
        var data = small.LockBits(bounds, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            var buffer = new byte[data.Stride * height];
            Marshal.Copy(data.Scan0, buffer, 0, buffer.Length);
            FreezeBlur.Apply(buffer, width, height, data.Stride);
            Marshal.Copy(buffer, 0, data.Scan0, buffer.Length);
        }
        finally { small.UnlockBits(data); }
        return (sharp, Png(small));
    }

    private static byte[] Png(Bitmap bitmap)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }
}
