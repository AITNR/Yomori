// -*- coding: utf-8 -*-
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

namespace Yomori.Services;

/// <summary>超时现场截图（全屏，对应 Python 版 QScreen.grabWindow）。</summary>
public static class ScreenshotService
{
    public static string? CaptureFullScreen(string directory, string fileName, string? correlation = null)
    {
        var stage = "create-directory";
        try
        {
            Directory.CreateDirectory(directory);

            stage = "desktop-bounds";
            var x = NativeMethods.GetSystemMetrics(NativeMethods.SmXVirtualScreen);
            var y = NativeMethods.GetSystemMetrics(NativeMethods.SmYVirtualScreen);
            var width = NativeMethods.GetSystemMetrics(NativeMethods.SmCxVirtualScreen);
            var height = NativeMethods.GetSystemMetrics(NativeMethods.SmCyVirtualScreen);

            if (width <= 0 || height <= 0)
            {
                FailureLog.Write("task-screenshot.desktop-unavailable", correlation: correlation);
                return null;
            }

            stage = "allocate-bitmap";
            using var bitmap = new Bitmap(width, height);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                stage = "copy-desktop";
                graphics.CopyFromScreen(x, y, 0, 0, new Size(width, height));
            }

            stage = "resolve-path";
            var path = Path.Combine(directory, fileName);
            return ArtifactFileWriter.Publish(path, stream => bitmap.Save(stream, ImageFormat.Png), "task-screenshot", "png", correlation)
                ? path : null;
        }
        catch (Exception ex)
        {
            FailureLog.Write($"task-screenshot.{stage}", ex, correlation);
            return null;
        }
    }
}
