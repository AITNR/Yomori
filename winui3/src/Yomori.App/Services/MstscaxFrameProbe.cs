// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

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

    /// <summary>PrintWindow 抓到空白这件事只记一次日志（每 0.75 秒会走一遍）。</summary>
    private static bool s_printWindowBlankLogged;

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

        var bmp = CaptureBitmap(controlHwnd, log);
        if (bmp is null)
        {
            return new MstscaxFrameSample(false, w, h, 0, 0);
        }

        using (bmp)
        {
            return Analyze(bmp, bmp.Width, bmp.Height);
        }
    }

    /// <summary>
    /// 抓一帧控件画面，返回位图（调用方负责 Dispose）。
    ///
    /// <para>与 <see cref="Capture"/> 的区别：那个只做统计判据，这个把像素交出来 ——
    /// 全屏放大层要拿它当帧源。同进程调用 <c>PrintWindow</c> 不受 UIPI 限制，
    /// 也不受「窗口被遮挡」影响（取的是窗口内容，不是屏幕像素）。</para>
    /// </summary>
    public static Bitmap? CaptureBitmap(IntPtr controlHwnd, Action<string>? log = null)
    {
        try { return CaptureBitmapCore(controlHwnd); }
        catch (Exception error)
        {
            FailureLog.Write("mstscax-frame.capture-bitmap", error, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            log?.Invoke($"[frame] 抓帧异常: {error.GetType().Name}: {error.Message}");
            return null;
        }
    }

    private static Bitmap? CaptureBitmapCore(IntPtr controlHwnd)
    {
        if (controlHwnd == IntPtr.Zero) return null;
        if (!NativeMethods.GetClientRect(controlHwnd, out var rc))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "GetClientRect 失败。");

        var w = rc.Right - rc.Left;
        var h = rc.Bottom - rc.Top;
        if (w <= 0 || h <= 0) { return null; }

        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        try
        {
            using (var g = Graphics.FromImage(bmp))
            {
                var hdc = g.GetHdc();
                try
                {
                    if (!NativeMethods.PrintWindow(controlHwnd, hdc, NativeMethods.PwRenderFullContent))
                    {
                        var error = Marshal.GetLastPInvokeError();
                        if (error != 0) throw new Win32Exception(error, "PrintWindow 失败。");
                        throw new InvalidOperationException("PrintWindow 返回失败，未提供扩展错误码。");
                    }
                }
                finally { g.ReleaseHdc(hdc); }
            }
            return bmp;
        }
        catch
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.mstscax-frame-probe.capture-bitmap-core.790b80bb", handledRoute: true);
            bmp.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 用 <c>PrintWindow</c> 抓窗口内容；抓到的是空白（D3D 渲染常见）返回 <c>null</c>。
    ///
    /// <para>这是**不受遮挡影响**的抓法：取的是窗口自己的内容，不是屏幕像素。
    /// 调用方拿到 <c>null</c> 时才退回屏幕抓取。</para>
    ///
    /// <para>代价：会给目标窗口的 UI 线程发 <c>WM_PRINT</c>。低频调用（0.75 秒一拍）可以接受，
    /// 但不要用在 15 fps 以上的场景 —— 那会把 mstscax 所在的 UI 线程压到无响应。</para>
    /// </summary>
    public static Bitmap? CaptureWindowContent(IntPtr hwnd, Action<string>? log = null)
    {
        try { return CaptureWindowContentChecked(hwnd); }
        catch (Exception error)
        {
            FailureLog.Write("mstscax-frame.capture-window", error, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            log?.Invoke($"[frame] 抓帧异常: {error.GetType().Name}: {error.Message}");
            return null;
        }
    }

    internal static Bitmap? CaptureWindowContentChecked(IntPtr hwnd)
    {
        var bmp = CaptureBitmapCore(hwnd);
        if (bmp is null) return null;

        var keep = false;
        try
        {
            keep = Analyze(bmp, bmp.Width, bmp.Height).HasContent;
            return keep ? bmp : null;
        }
        finally
        {
            if (!keep) bmp.Dispose();
        }
    }

    /// <summary>
    /// 从**屏幕像素**抓一帧控件画面（按窗口的屏幕矩形）。
    ///
    /// <para><b>为什么不用 PrintWindow：</b>它会给目标窗口发 <c>WM_PRINT</c>，
    /// 而 mstscax 是 STA 控件、跑在 UI 线程上 —— 高频调用（放大层 15–20fps）会把那个线程
    /// 压到没有响应，表现就是整个界面卡死、进程还在。屏幕抓取只是 GDI 读像素，不发消息。</para>
    ///
    /// <para>前置条件：控件窗口在屏幕上（不能被最小化），且**遮挡它的窗口要对自己排除捕获**
    /// （<c>SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)</c>），否则抓到的是遮挡层自己。</para>
    /// </summary>
    public static Bitmap? CaptureBitmapFromScreen(IntPtr controlHwnd, Action<string>? log = null)
    {
        if (controlHwnd == IntPtr.Zero) { return null; }

        // 优先用 PrintWindow：取的是**窗口内容**，不受遮挡影响 ——
        // 屏幕抓取会把盖在上面的别的应用一起拍进来。
        //
        // 代价是给目标窗口的 UI 线程发 WM_PRINT。注释里警告的「压死线程」说的是
        // 放大层 15–20 fps 的场景；这里只有 0.75 秒一拍（1.3 fps），量级差 15 倍。
        var direct = CaptureWindowContent(controlHwnd, log);
        if (direct is not null)
        {
            return direct;
        }

        // 只记一次：这条路每 0.75 秒走一遍，每次都记会把日志刷爆
        if (!s_printWindowBlankLogged)
        {
            s_printWindowBlankLogged = true;
            log?.Invoke("[frame] PrintWindow 抓到空白（疑似 D3D 内容），改用屏幕抓取");
        }

        if (!NativeMethods.GetWindowRect(controlHwnd, out var rc)) { return null; }

        var w = rc.Right - rc.Left;
        var h = rc.Bottom - rc.Top;
        if (w <= 0 || h <= 0) { return null; }

        try
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(rc.Left, rc.Top, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
            return bmp;
        }
        catch (Exception ex)
        {
            FailureLog.Write("mstscax-frame.capture-screen", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            log?.Invoke($"[frame] 屏幕抓取异常: {ex.GetType().Name}: {ex.Message}");
            return null;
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
