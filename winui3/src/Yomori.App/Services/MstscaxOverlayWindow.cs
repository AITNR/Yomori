// -*- coding: utf-8 -*-
using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;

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
/// <c>DefWindowProc</c> 兜底 + 销毁清理，托管异常在窗口过程边界转交后台诊断。
/// 之前那套「全屏子窗口 + 抓帧 + GDI 拉伸」把整个桌面搞挂过两次，这里绝不重蹈覆辙。</para>
/// </summary>
internal sealed class MstscaxOverlayWindow : IDisposable
{
    private const uint WsPopup = 0x80000000;
    private const uint WsVisible = 0x10000000;
    private const uint WsClipChildren = 0x02000000;
    private const uint WsChild = 0x40000000;

    private const int GwlStyle = -16;

    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;

    private const uint MonitorDefaultToNearest = 0x00000002;

    private static string ClassName => "YomoriMstscaxOverlay";
    private const int WmClose = 0x0010;
    private const int WmNcDestroy = 0x0082;
    private static readonly ConcurrentDictionary<IntPtr, MstscaxOverlayWindow> Windows = new();
    private static readonly WndProcDelegate WindowProcedure = WndProc;
    private static bool s_registered;

    private readonly Action<string> _log;
    private readonly string _diagnosticId;

    private IntPtr _hwnd;
    private IntPtr _hostHwnd;
    private IntPtr _originalParent;
    private long _originalStyle;
    private bool _hostReparented;
    private bool _disposed;

    public MstscaxOverlayWindow(Action<string>? log, string diagnosticId)
    {
        _log = log ?? (_ => { });
        _diagnosticId = diagnosticId;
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
        try { return ShowCore(ownerHwnd, hostHwnd, remoteWidth, remoteHeight); }
        catch (Exception error)
        {
            FailureLog.Write("mstscax-overlay.show", error, _diagnosticId);
            return false;
        }
    }

    private bool ShowCore(IntPtr ownerHwnd, IntPtr hostHwnd, int remoteWidth, int remoteHeight)
    {
        if (_disposed || _hwnd != IntPtr.Zero || hostHwnd == IntPtr.Zero || remoteWidth <= 0 || remoteHeight <= 0)
        {
            Report("mstscax-overlay.show-invalid-state", "全屏窗口状态或画面尺寸无效");
            return false;
        }

        var module = GetModuleHandleW(null);
        if (module == IntPtr.Zero)
        {
            Report("mstscax-overlay.get-module", "无法获取全屏窗口的程序模块", Marshal.GetLastPInvokeError());
            return false;
        }
        if (!RegisterWindowClass(module)) return false;

        // 覆盖主窗口所在显示器（物理像素）
        var monitor = MonitorFromWindow(ownerHwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            Report("mstscax-overlay.find-monitor", "找不到全屏窗口所在的显示器");
            return false;
        }
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(monitor, ref info))
        {
            Report("mstscax-overlay.read-monitor", "无法获取全屏显示器的信息");
            return false;
        }

        var screenX = info.rcMonitor.Left;
        var screenY = info.rcMonitor.Top;
        var screenWidth = info.rcMonitor.Right - info.rcMonitor.Left;
        var screenHeight = info.rcMonitor.Bottom - info.rcMonitor.Top;
        if (screenWidth <= 0 || screenHeight <= 0)
        {
            Report("mstscax-overlay.monitor-size-invalid", "全屏显示器的尺寸无效");
            return false;
        }

        // 按远端桌面比例等比放大，居中，余下留黑边（不拉伸变形）
        var scale = Math.Min((double)screenWidth / remoteWidth, (double)screenHeight / remoteHeight);
        var targetWidth = Math.Max(1, (int)Math.Round(remoteWidth * scale));
        var targetHeight = Math.Max(1, (int)Math.Round(remoteHeight * scale));
        var targetX = (screenWidth - targetWidth) / 2;
        var targetY = (screenHeight - targetHeight) / 2;

        _originalParent = GetParent(hostHwnd);
        if (_originalParent == IntPtr.Zero)
        {
            var error = Marshal.GetLastPInvokeError();
            Report("mstscax-overlay.read-parent", "无法确认画面宿主的原父窗口", error == 0 ? null : error);
            return false;
        }
        _originalStyle = GetWindowLongPtrW(hostHwnd, GwlStyle).ToInt64();
        var styleError = Marshal.GetLastPInvokeError();
        if (_originalStyle == 0 && styleError != 0)
        {
            Report("mstscax-overlay.read-style", "无法读取画面宿主的窗口样式", styleError);
            return false;
        }

        _hwnd = CreateWindowExW(0, ClassName, "RDP 全屏", WsPopup | WsClipChildren,
            screenX, screenY, screenWidth, screenHeight, ownerHwnd, IntPtr.Zero, module, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
        {
            Report("mstscax-overlay.create-window", "无法创建全屏窗口", Marshal.GetLastPInvokeError());
            return false;
        }
        Windows[_hwnd] = this;

        _hostHwnd = hostHwnd;
        var previousParent = SetParent(hostHwnd, _hwnd);
        var parentError = Marshal.GetLastPInvokeError();
        if (previousParent == IntPtr.Zero && parentError != 0)
        {
            Report("mstscax-overlay.attach-host", "无法将画面宿主迁移到全屏窗口", parentError);
            return false;
        }
        // Use the parent actually returned by SetParent if a host move raced with the snapshot.
        if (previousParent != _originalParent)
            FailureLog.Write("mstscax-overlay.parent-changed-before-attach", correlation: _diagnosticId, level: FailureLog.Level.Warning);
        _originalParent = previousParent;
        _hostReparented = true;

        // reparent 到 overlay：窗口样式必须同时改成 WS_CHILD，否则不参与父窗口的布局与裁剪
        if (!TrySetStyle(hostHwnd, (_originalStyle & ~(long)WsPopup) | WsChild | WsVisible,
                "mstscax-overlay.set-host-style", "无法设置全屏宿主的窗口样式")) return false;
        if (!SetWindowPos(hostHwnd, IntPtr.Zero, targetX, targetY, targetWidth, targetHeight,
                SwpNoZOrder | SwpNoActivate | SwpFrameChanged | SwpShowWindow))
        {
            Report("mstscax-overlay.position-host", "无法设置全屏宿主的位置和尺寸", Marshal.GetLastPInvokeError());
            return false;
        }
        if (!SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpShowWindow))
        {
            Report("mstscax-overlay.show-window", "无法显示全屏窗口", Marshal.GetLastPInvokeError());
            return false;
        }

        TargetWidth = targetWidth;
        TargetHeight = targetHeight;

        if (!SetForegroundWindow(_hwnd))
            Report("mstscax-overlay.foreground-rejected", "全屏窗口未取得前台焦点", level: FailureLog.Level.Warning);
        var previousFocus = SetFocus(hostHwnd);
        var focusError = Marshal.GetLastPInvokeError();
        if (previousFocus == IntPtr.Zero && focusError != 0)
            Report("mstscax-overlay.focus-host", "画面宿主未取得输入焦点", focusError, FailureLog.Level.Warning);

        Log($"[overlay] 显示器 {screenWidth}x{screenHeight}，远端 {remoteWidth}x{remoteHeight}，画面 {targetWidth}x{targetHeight}");

        return true;
    }

    /// <summary>确认画面宿主已脱离全屏窗口后，再销毁全屏窗口。</summary>
    public bool TryClose()
    {
        if (_disposed) return true;
        try
        {
            var host = _hostHwnd;
            if (_hostReparented && !TryRestoreHost()) return false;
            var hwnd = _hwnd;
            if (hwnd != IntPtr.Zero && host != IntPtr.Zero && IsChild(hwnd, host))
            {
                _hostHwnd = host;
                _hostReparented = true;
                Report("mstscax-overlay.host-reattached", "画面宿主重新挂接到全屏窗口，退出尚未完成");
                return false;
            }
            if (hwnd != IntPtr.Zero && !DestroyWindow(hwnd))
            {
                Report("mstscax-overlay.destroy-window", "无法销毁全屏窗口", Marshal.GetLastPInvokeError());
                if (IsWindow(hwnd)) return false;
            }
            if (hwnd != IntPtr.Zero && _hwnd == hwnd) Windows.TryRemove(hwnd, out _);
            _hwnd = IntPtr.Zero;
            _disposed = true;
            return true;
        }
        catch (Exception error)
        {
            FailureLog.Write("mstscax-overlay.close", error, _diagnosticId);
            return false;
        }
    }

    private bool TryRestoreHost()
    {
        var host = _hostHwnd;
        if (IsWindow(host) && _hwnd != IntPtr.Zero && IsChild(_hwnd, host))
        {
            if (_originalParent == IntPtr.Zero)
            {
                Report("mstscax-overlay.original-parent-missing", "无法确认宿主的原父窗口，已保留全屏窗口以便重试");
                return false;
            }

            var previous = SetParent(host, _originalParent);
            var error = Marshal.GetLastPInvokeError();
            if (previous == IntPtr.Zero && error != 0)
            {
                Report("mstscax-overlay.restore-parent", "画面宿主还原失败，已保留全屏窗口以便重试", error);
                return false;
            }

            if (IsChild(_hwnd, host))
            {
                Report("mstscax-overlay.host-still-attached", "宿主仍在全屏窗口内，退出尚未完成");
                return false;
            }

            TrySetStyle(host, _originalStyle, "mstscax-overlay.restore-style", "画面宿主已迁回，窗口样式未能还原");
            if (!SetWindowPos(host, IntPtr.Zero, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged))
                Report("mstscax-overlay.restore-layout", "画面宿主已迁回，未能刷新窗口布局", Marshal.GetLastPInvokeError());
            if (!InvalidateRect(host, IntPtr.Zero, true))
                Report("mstscax-overlay.invalidate-host", "画面宿主已迁回，未能请求重绘", level: FailureLog.Level.Warning);
        }

        _hostReparented = false;
        _hostHwnd = IntPtr.Zero;
        return true;
    }

    private bool RegisterWindowClass(IntPtr module)
    {
        if (s_registered)
        {
            return true;
        }

        const int BlackBrush = 4;
        var background = GetStockObject(BlackBrush);
        if (background == IntPtr.Zero)
            Report("mstscax-overlay.background-brush", "无法获取全屏窗口的黑色背景", level: FailureLog.Level.Warning);
        var cursor = LoadCursorW(IntPtr.Zero, (IntPtr)32512);
        if (cursor == IntPtr.Zero)
            Report("mstscax-overlay.load-cursor", "无法加载全屏窗口的默认指针", Marshal.GetLastPInvokeError(), FailureLog.Level.Warning);

        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            style = 0,
            lpfnWndProc = WindowProcedure,
            hInstance = module,
            hCursor = cursor,
            hbrBackground = background,
            lpszClassName = ClassName,
        };

        if (RegisterClassExW(ref wc) == 0)
        {
            Report("mstscax-overlay.register-class", "无法注册全屏窗口类", Marshal.GetLastPInvokeError());
            return false;
        }

        s_registered = true;
        return true;
    }

    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
    {
        const int WmActivate = 0x0006;

        if (msg == WmClose)
        {
            CloseRequested?.Invoke();
            return IntPtr.Zero;
        }

        if (msg == WmActivate && (wParam.ToInt64() & 0xffff) == 0) Deactivated?.Invoke();

        if (msg == WmNcDestroy)
        {
            Windows.TryRemove(hwnd, out _);
            _hwnd = IntPtr.Zero;
            if (_hostReparented) QueueWindowFailure("mstscax-overlay.destroyed-with-host", null, _diagnosticId, msg);
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose() => TryClose();

    private bool TrySetStyle(IntPtr hwnd, long style, string operation, string message)
    {
        var previous = SetWindowLongPtrW(hwnd, GwlStyle, (IntPtr)style);
        var error = Marshal.GetLastPInvokeError();
        if (previous != IntPtr.Zero || error == 0) return true;
        Report(operation, message, error);
        return false;
    }

    private void Report(string operation, string message, int? code = null, FailureLog.Level level = FailureLog.Level.Error)
    {
        FailureLog.Write(operation, correlation: _diagnosticId, code: code, level: level);
        Log(code is { } value ? $"[overlay] {message}（Win32 {value}）" : $"[overlay] {message}");
    }

    private void Log(string message)
    {
        try { _log(message); }
        catch (Exception error) { FailureLog.Write("mstscax-overlay.log-callback", error, _diagnosticId, level: FailureLog.Level.Warning); }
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
        if (!Windows.TryGetValue(hwnd, out var instance)) return DefWindowProcW(hwnd, msg, wParam, lParam);
        try
        {
            return instance.OnMessage(hwnd, msg, wParam, lParam);
        }
        catch (Exception error)
        {
            QueueWindowFailure("mstscax-overlay.window-procedure", error, instance._diagnosticId, msg);
            if (msg == WmClose) return IntPtr.Zero;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void QueueWindowFailure(string operation, Exception? error, string diagnosticId, int message)
    {
        try
        {
            ThreadPool.UnsafeQueueUserWorkItem(static report => FailureLog.Write(report.Operation, report.Error,
                report.Id, report.Message), (Operation: operation, Error: error, Id: diagnosticId, Message: message), preferLocal: false);
        }
        catch (Exception enqueueError)
        {
            FailureLog.Write("mstscax-overlay.enqueue-diagnostic", enqueueError, diagnosticId, message);
            FailureLog.Write(operation, error, diagnosticId, message);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEX wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName,
        uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr LoadCursorW(IntPtr instance, IntPtr cursorName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr child, IntPtr newParent);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetParent(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter,
        int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFO info);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr parent, IntPtr child);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int index);
}
