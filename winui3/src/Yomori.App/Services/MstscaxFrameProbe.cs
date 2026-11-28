// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;

namespace Yomori.Services;

/// <summary>一次画面采样的结果。</summary>
/// <param name="Ok">采样是否成功（窗口有效且有尺寸）。</param>
/// <param name="Width">控件客户区宽（像素）。</param>
/// <param name="Height">控件客户区高（像素）。</param>
/// <param name="BrightRatio">「非接近黑」像素的占比 0..1。</param>
/// <param name="DistinctColors">采样到的不同颜色数量（上限见实现）。</param>
public readonly record struct MstscaxFrameSample(
    bool Ok, int Width, int Height, double BrightRatio, int DistinctColors)
{
    /// <summary>
    /// 是否认为「有画面了」。
    /// <para>mstscax 未连接 / 正在连接时是一块接近纯黑的区域；连上后会出现桌面内容。
    /// 两个条件同时成立才算：亮度占比过了下限，且颜色足够杂
    /// （只判亮度会把一块灰底也算成有画面）。</para>
    /// </summary>
    public bool HasContent => Ok && BrightRatio >= 0.02 && DistinctColors >= 32;

    public string Describe() =>
        Ok ? $"{Width}x{Height} bright={BrightRatio:P1} colors={DistinctColors}"
           : $"采样失败 {Width}x{Height}";
}

/// <summary>
/// mstscax 的画面判据：抓控件窗口内容，判断「有没有画面」。
///
/// <para><b>为什么需要它：</b>mstscax 的状态观测全部不可靠 ——
/// <c>Connected</c> 对不可达地址也返回 2、<c>ExtendedDisconnectReason</c> 恒为 0、
/// <c>ConnectionState</c> 不在 IDispatch 上、事件汇订阅成功但收不到事件（详见计划书 §6.7 / §6.8）。
/// 与其继续推断控件内部状态，不如直接看它画出了什么。</para>
///
/// <para><b>为什么用 <c>PrintWindow</c> + <c>PW_RENDERFULLCONTENT</c>：</b>
/// mstscax 的内容是 DirectX/合成层渲染的，普通的 WM_PRINT 只能拿到 GDI 部分（全黑）。
/// <c>PW_RENDERFULLCONTENT(2)</c> 才能把合成内容抓下来。</para>
/// </summary>
public static class MstscaxFrameProbe
{
    /// <summary>判定「非黑」的亮度下限（RGB 之和）。低于它的算背景。</summary>
    private const int BrightSumThreshold = 36;

    /// <summary>颜色种类统计上限，防止在噪点画面上把 HashSet 撑大。</summary>
    private const int MaxDistinctColors = 4096;

    /// <summary>采样步长：每隔 step 个像素取一个，1Hz 调用时开销可忽略。</summary>
    private const int SampleStep = 3;

    public static MstscaxFrameSample Capture(IntPtr controlHwnd, Action<string>? log = null)
    {
        if (controlHwnd == IntPtr.Zero)
        {
            log?.Invoke("[frame] 控件窗口为空");
            return new MstscaxFrameSample(false, 0, 0, 0, 0);
        }

        if (!NativeMethods.GetClientRect(controlHwnd, out var rc))
        {
            log?.Invoke($"[frame] GetClientRect 失败 err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
            return new MstscaxFrameSample(false, 0, 0, 0, 0);
        }

        var w = rc.Right - rc.Left;
        var h = rc.Bottom - rc.Top;
        if (w <= 0 || h <= 0)
        {
            log?.Invoke($"[frame] 客户区为空 {w}x{h}");
            return new MstscaxFrameSample(false, w, h, 0, 0);
        }

        try
        {
            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                var hdc = g.GetHdc();
                try
                {
                    if (!NativeMethods.PrintWindow(controlHwnd, hdc, NativeMethods.PwRenderFullContent))
                    {
                        // 失败不致命：有些阶段控件还没开始渲染，下一拍再试
                        log?.Invoke("[frame] PrintWindow 返回 false（控件尚未渲染？）");
                    }
                }
                finally { g.ReleaseHdc(hdc); }
            }

            return Analyze(bmp, w, h);
        }
        catch (Exception ex)
        {
            log?.Invoke($"[frame] 采样异常: {ex.GetType().Name}: {ex.Message}");
            return new MstscaxFrameSample(false, w, h, 0, 0);
        }
    }

    private static unsafe MstscaxFrameSample Analyze(Bitmap bmp, int w, int h)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var colors = new HashSet<int>();
            long sampled = 0;
            long bright = 0;

            for (var y = 0; y < h; y += SampleStep)
            {
                var row = (byte*)data.Scan0 + y * data.Stride;
                for (var x = 0; x < w; x += SampleStep)
                {
                    var p = row + x * 4;
                    int b = p[0], g = p[1], r = p[2];
                    sampled++;
                    if (r + g + b >= BrightSumThreshold) { bright++; }
                    if (colors.Count < MaxDistinctColors) { colors.Add((r << 16) | (g << 8) | b); }
                }
            }

            var ratio = sampled == 0 ? 0.0 : (double)bright / sampled;
            return new MstscaxFrameSample(true, w, h, ratio, colors.Count);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }
}
