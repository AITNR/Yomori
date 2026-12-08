// -*- coding: utf-8 -*-
using System;
using System.Runtime.InteropServices;

namespace Yomori.Services;

/// <summary>
/// mstscax 画面的「独立全屏窗口」：一个无边框顶层窗口覆盖整个显示器，
/// 把 mstscax 的宿主窗口 reparent 进来，按远端桌面比例等比放大铺满。
///
/// <para><b>为什么不改主窗口</b>：用户要的是「像播放视频那样单独一个全屏窗口」，
/// 主窗口（导航 / 工具栏 / 事件栏）保持原样不动。</para>
///
/// <para><b>为什么 reparent 而不是新开会话</b>：新开会话要断开重连、重新认证；
/// reparent 只是换个父窗口，会话和画面流都不中断。</para>
///
/// <para><b>画面为什么会自动放大</b>：宿主窗口变大后，mstscax 的 SmartSizing 会按客户区
/// 等比缩放 —— 但默认只允许缩小，必须先在连接前写入 <c>EnableZoom=true</c>
/// （见 <see cref="MstscaxInterop.TrySetExtendedProperty"/>）。</para>
///
/// <para><b>纪律（血泪）</b>：本类不画任何东西、不起定时器、不抓帧 —— 窗口过程只做
/// <c>DefWindowProc</c> 兜底 + 销毁清理，任何托管异常都在最外层吞掉。
/// 之前那套「全屏子窗口 + 抓帧 + GDI 拉伸」把整个桌面搞挂过两次，这里绝不重蹈覆辙。</para>
/// </summary>
internal sealed class MstscaxOverlayWindow : IDisposable
{
    private const uint WsPopup = 0x80000000;
    private const uint WsVisible = 0x10000000;
    private const uint WsClipChildren = 0x02000000;
    private const uint WsClipSiblings = 0x04000000;
    private const uint WsChild = 0x40000000;

    private const int GwlStyle = -16;
    private const int GwlpUserData = -21;

    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;

    private const uint MonitorDefaultToNearest = 0x00000002;

    private static string ClassName => "YomoriMstscaxOverlay";
    private static bool s_registered;
    private static WndProcDelegate? s_wndProc;
    private static IntPtr s_backgroundBrush;

    private readonly Action<string> _log;

    private IntPtr _hwnd;
    private IntPtr _hostHwnd;
    private IntPtr _originalParent;
    private long _originalStyle;
    private bool _hostReparented;
    private GCHandle _selfHandle;
    private bool _disposed;

    public MstscaxOverlayWindow(Action<string>? log)
    {
        _log = log ?? (_ => { });
    }

    public IntPtr Hwnd => _hwnd;

    public event Action? Deactivated;
    public event Action? CloseRequested;

    public bool IsVisible => _hwnd != IntPtr.Zero;

    /// <summary>宿主当前被搬进 overlay 的目标尺寸（等比后的物理像素）。</summary>
    public int TargetWidth { get; private set; }

    public int TargetHeight { get; private set; }

    /// <summary>
    /// 在全屏窗口里显示 RDP 宿主。
    /// </summary>
    /// <param name="ownerHwnd">主窗口（用作 overlay 的 owner，保证 Z 序在主窗口之上）。</param>
    /// <param name="hostHwnd">mstscax 的宿主窗口（会被 reparent）。</param>
    /// <param name="remoteWidth">远端桌面宽（程序配置的分辨率，不是屏幕尺寸）。</param>
    /// <param name="remoteHeight">远端桌面高。</param>
    public bool Show(IntPtr ownerHwnd, IntPtr hostHwnd, int remoteWidth, int remoteHeight)
    {
        if (hostHwnd == IntPtr.Zero || remoteWidth <= 0 || remoteHeight <= 0)
        {
            _log("[overlay] 参数无效，无法全屏");
            return false;
        }

        if (!RegisterWindowClass())
        {
            return false;
        }

        // 覆盖主窗口所在显示器（物理像素）
        var monitor = MonitorFromWindow(ownerHwnd, MonitorDefaultToNearest);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(monitor, ref info))
        {
            _log($"[overlay] GetMonitorInfo 失败 err={Marshal.GetLastWin32Error()}");
            return false;
        }

        var screenX = info.rcMonitor.Left;
        var screenY = info.rcMonitor.Top;
        var screenWidth = info.rcMonitor.Right - info.rcMonitor.Left;
        var screenHeight = info.rcMonitor.Bottom - info.rcMonitor.Top;
        if (screenWidth <= 0 || screenHeight <= 0)
        {
            _log($"[overlay] 显示器尺寸无效 {screenWidth}x{screenHeight}");
            return false;
        }

        // 按远端桌面比例等比放大，居中，余下留黑边（不拉伸变形）
        var scale = Math.Min((double)screenWidth / remoteWidth, (double)screenHeight / remoteHeight);
        var targetWidth = Math.Max(1, (int)Math.Round(remoteWidth * scale));
        var targetHeight = Math.Max(1, (int)Math.Round(remoteHeight * scale));
        var targetX = (screenWidth - targetWidth) / 2;
        var targetY = (screenHeight - targetHeight) / 2;

        if (_hwnd == IntPtr.Zero)
        {
            _hwnd = CreateWindowExW(
                0, ClassName, "RDP 全屏",
                WsPopup | WsVisible | WsClipChildren,
                screenX, screenY, screenWidth, screenHeight,
                ownerHwnd, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
            {
                _log($"[overlay] 创建全屏窗口失败 err={Marshal.GetLastWin32Error()}");
                return false;
            }

            _selfHandle = GCHandle.Alloc(this);
            SetWindowLongPtrW(_hwnd, GwlpUserData, GCHandle.ToIntPtr(_selfHandle));
        }
        else
        {
            SetWindowPos(_hwnd, IntPtr.Zero, screenX, screenY, screenWidth, screenHeight,
                SwpNoZOrder | SwpNoActivate | SwpShowWindow);
        }

        // 每次进入都重新采集父窗口与样式：
        // 上一次 Hide 已经把宿主还回主窗口，父窗口/样式可能都变过 ——
        // 沿用第一次记下的旧值会在第二次进入时把宿主塞进一个错误的父窗口（进程直接崩）。
        _hostHwnd = hostHwnd;
        _originalParent = GetParent(hostHwnd);
        _originalStyle = GetWindowLongPtrW(hostHwnd, GwlStyle).ToInt64();
        if (_originalParent == IntPtr.Zero || SetParent(hostHwnd, _hwnd) == IntPtr.Zero)
        {
            _log($"[overlay] 无法迁移画面宿主，错误 {Marshal.GetLastWin32Error()}。");
            return false;
        }
        _hostReparented = true;

        // reparent 到 overlay：窗口样式必须同时改成 WS_CHILD，否则不参与父窗口的布局与裁剪
        SetWindowLongPtrW(hostHwnd, GwlStyle, (IntPtr)((_originalStyle & ~(long)WsPopup) | WsChild | WsVisible));
        if (!SetWindowPos(hostHwnd, IntPtr.Zero, targetX, targetY, targetWidth, targetHeight,
                SwpNoZOrder | SwpNoActivate | SwpFrameChanged | SwpShowWindow)) return false;

        TargetWidth = targetWidth;
        TargetHeight = targetHeight;

        SetForegroundWindow(_hwnd);
        SetFocus(hostHwnd);

        _log($"[overlay] 全屏窗口 0x{_hwnd:X} {screenWidth}x{screenHeight} @({screenX},{screenY})；" +
             $"远端 {remoteWidth}x{remoteHeight} → 画面 {targetWidth}x{targetHeight} @({targetX},{targetY})");

        return true;
    }

    /// <summary>退出全屏：把宿主还回原来的父窗口，销毁 overlay。</summary>
    public void Hide()
    {
        if (_hostReparented && _hostHwnd != IntPtr.Zero)
        {
            // 原父窗口为空说明宿主已经不在可视树里了（页面卸载 / 控件销毁）——
            // 这种情况下 SetParent(hwnd, 0) 会把宿主挂到桌面，是个危险动作，必须跳过。
            if (_originalParent != IntPtr.Zero)
            {
                SetParent(_hostHwnd, _originalParent);
                SetWindowLongPtrW(_hostHwnd, GwlStyle, (IntPtr)_originalStyle);

                // ⚠️ 必须带 SWP_NOSIZE：不带时 cx/cy 传 0 会把宿主缩成 0×0；
                // 而页面的位置缓存又以为「位置没变」不会重设 —— 结果就是退出全屏后画面一直是黑的。
                SetWindowPos(_hostHwnd, IntPtr.Zero, 0, 0, 0, 0,
                    SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);

                // reparent 回来强制重绘一次：控件可能还留着全屏时的绘制状态
                InvalidateRect(_hostHwnd, IntPtr.Zero, true);
            }
            else
            {
                _log("[overlay] 原父窗口为空，跳过还原（宿主可能已销毁）");
            }
        }

        _hostReparented = false;
        _hostHwnd = IntPtr.Zero;

        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        _log("[overlay] 已退出全屏，画面宿主交回主窗口");
    }

    private bool RegisterWindowClass()
    {
        if (s_registered)
        {
            return true;
        }

        s_wndProc = WndProc;
        if (s_backgroundBrush == IntPtr.Zero)
        {
            s_backgroundBrush = CreateSolidBrush(0);   // 黑底：letterbox 的黑边就是它
        }

        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            style = 0,
            lpfnWndProc = s_wndProc,
            hInstance = GetModuleHandleW(null),
            hCursor = LoadCursorW(IntPtr.Zero, (IntPtr)32512),
            hbrBackground = s_backgroundBrush,
            lpszClassName = ClassName,
        };

        if (RegisterClassExW(ref wc) == 0)
        {
            _log($"[overlay] RegisterClassEx 失败 err={Marshal.GetLastWin32Error()}");
            return false;
        }

        s_registered = true;
        return true;
    }

    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
    {
        const int WmActivate = 0x0006;
        const int WmDestroy = 0x0002;
        const int WmClose = 0x0010;

        if (msg == WmClose)
        {
            CloseRequested?.Invoke();
            return IntPtr.Zero;
        }

        if (msg == WmActivate && (wParam.ToInt64() & 0xffff) == 0) Deactivated?.Invoke();

        if (msg == WmDestroy)
        {
            _hwnd = IntPtr.Zero;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;

        Hide();

        if (_selfHandle.IsAllocated)
        {
            _selfHandle.Free();
        }
    }

    // ---------------- Win32 ----------------

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
    {
        // 托管异常绝不能穿过原生窗口过程（穿过 = 进程崩，2026-11-29 已经因此挂过整台机器）
        try
        {
            var self = GetWindowLongPtrW(hwnd, GwlpUserData);
            if (self != IntPtr.Zero && GCHandle.FromIntPtr(self).Target is MstscaxOverlayWindow instance)
            {
                return instance.OnMessage(hwnd, msg, wParam, lParam);
            }
        }
        catch
        {
            // 只丢这一次消息处理，不丢进程
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEX wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName,
        uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr instance, IntPtr cursorName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr child, IntPtr newParent);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter,
        int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFO info);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);
}
