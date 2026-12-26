// -*- coding: utf-8 -*-
// 多画面与全屏的相对鼠标控制器（3D 视角锁定模式）：
// 1. 独立隐藏 HWND_MESSAGE 窗口接收 WM_INPUT（RIDEV_INPUTSINK），不修改 WinUI 主窗口 WndProc；
// 2. WH_MOUSE_LL 抑制本地鼠标移动/点击穿透，并捕获左右中/侧键与滚轮；
// 3. ClipCursor + 精确计数 ShowCursor 锁住并隐藏本地光标；
// 4. 复用 LowLevelKeyboardHook 仅监听 F9 / F11 / Ctrl+Alt 退出热键，其余按键完全放行；
// 5. 后台双信号线程按 ~4ms 合并位移、0ms 优先下发按键，经 AgentSessionServer 发送单向 rel_mouse 帧；
// 6. 150ms UI 看门狗守卫失焦、锁输入、弹窗、断连，杜绝任何场景下卡死本机鼠标。
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Yomori.Services;

internal sealed class RelativeMouseController : IDisposable
{
    public static RelativeMouseController Instance { get; } = new();

    private const int WhMouseLl = 14;
    private const int WmInput = 0x00FF;
    private const uint RidInput = 0x10000003;
    private const uint RidevRemove = 0x00000001;
    private const uint RidevInputSink = 0x00000100;
    private const int ErrorInvalidHookHandle = 1404;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int VkLControl = 0xA2;
    private const int VkRControl = 0xA3;
    private const int VkLMenu = 0xA4;
    private const int VkRMenu = 0xA5;
    private const int VkF9 = 0x78;
    private const int VkF11 = 0x7A;
    private const string RawWindowClassName = "YomoriRelativeMouseRawSink";
    private static readonly IntPtr HwndMessage = new(-3);

    private static readonly WndProcDelegate RawWindowProcedure = RawWndProc;
    private static bool s_rawClassRegistered;

    private readonly byte[] _rawBuffer = new byte[64];
    private readonly LowLevelMouseProc _mouseHookProc;

    private IntPtr _rawHwnd;
    private bool _rawInputRegistered;
    private IntPtr _mouseHook;
    private GCHandle _mouseHookRoot;
    private LowLevelKeyboardHook? _escapeHook;
    private DispatcherQueue? _dispatcher;
    private DispatcherQueueTimer? _watchdog;

    private RelativeMouseCoalescer? _sessionCoalescer;
    private AutoResetEvent? _urgentSignal;
    private AutoResetEvent? _moveSignal;
    private CancellationTokenSource? _flushCts;
    private Task? _flushTask;

    private bool _active;
    private string _channelId = string.Empty;
    private IntPtr _targetWindowHwnd;
    private CodexObservationGuard.Writer? _relativeOwner;
    private AgentSessionServer? _activeServer;
    private Func<bool>? _canStayActive;
    private int _cursorHideCount;
    private bool _exitQueued;
    private bool _disposed;

    private RelativeMouseController()
    {
        _mouseHookProc = MouseHookProc;
    }

    public bool IsActive => _active;
    public string ActiveChannelId => _active ? _channelId : string.Empty;

    public bool IsActiveFor(string? channelId) =>
        _active && !string.IsNullOrEmpty(channelId) &&
        string.Equals(_channelId, channelId, StringComparison.OrdinalIgnoreCase);

    /// <summary>当前激活相对鼠标的通道 ID 变化（退出时为 null）。</summary>
    public event EventHandler<string?>? ActiveChannelChanged;

    public bool Toggle(
        string channelId,
        IntPtr targetWindowHwnd,
        DispatcherQueue dispatcher,
        Func<bool>? canStayActive = null,
        Action? beforeEnter = null,
        Action? onEntered = null,
        Func<(int Left, int Top, int Right, int Bottom)?>? getClipRect = null)
    {
        if (IsActiveFor(channelId))
        {
            Exit("已关闭相对鼠标模式");
            return false;
        }
        return Enter(channelId, targetWindowHwnd, dispatcher, canStayActive, beforeEnter, onEntered, getClipRect);
    }

    public bool Enter(
        string channelId,
        IntPtr targetWindowHwnd,
        DispatcherQueue dispatcher,
        Func<bool>? canStayActive = null,
        Action? beforeEnter = null,
        Action? onEntered = null,
        Func<(int Left, int Top, int Right, int Bottom)?>? getClipRect = null)
    {
        if (_disposed || string.IsNullOrEmpty(channelId) || targetWindowHwnd == IntPtr.Zero || dispatcher is null)
        {
            return false;
        }

        var vm = App.ViewModel;
        var displayName = vm.ChannelDisplayName(channelId);
        if (vm.IsSurfaceInputLocked(channelId))
        {
            vm.AppendLog($"[通道：{displayName}] 画面输入已锁定，请先解锁再开启相对鼠标模式。");
            return false;
        }
        if (MstscaxVisibilityGate.IsSuspended)
        {
            return false;
        }
        var server = vm.TryGetAgentServer(channelId);
        if (server is not { IsOnline: true })
        {
            vm.AppendLog($"[通道：{displayName}] 会话代理离线，无法开启相对鼠标模式。");
            return false;
        }
        if (!server.SupportsRelativeMouse)
        {
            vm.AppendLog($"[通道：{displayName}] 相对鼠标模式需要 Rust {AgentSessionServer.MinimumRelativeMouseVersion}+ 会话代理（当前 {server.Implementation} {server.AgentVersion}），请在设置页重新部署代理并重连。");
            return false;
        }
        if (canStayActive is not null && !canStayActive())
        {
            return false;
        }

        if (_active)
        {
            Exit(null);
        }

        var channel = vm.Config.Rdp.Channels.FirstOrDefault(c => c != null && string.Equals(c.Id, channelId, StringComparison.OrdinalIgnoreCase));
        if (channel == null) return false;
        var sharing = CodexObservationGuard.BeginRelative(ViewModels.MainViewModel.SharingTarget(
            channelId, channel.User, Models.RdpTargets.IsLocal(channel.Host), server));
        if (sharing.Blocked)
        {
            sharing.Dispose();
            vm.AppendLog($"[通道：{displayName}] {CodexObservationGuard.BusyReason}");
            return false;
        }
        try { beforeEnter?.Invoke(); }
        catch (Exception error)
        {
            sharing.Dispose();
            FailureLog.Write("rel-mouse.prepare", code: error.HResult, level: FailureLog.Level.Warning);
            throw;
        }
        _relativeOwner = sharing;

        _dispatcher = dispatcher;
        _channelId = channelId;
        _targetWindowHwnd = targetWindowHwnd;
        _activeServer = server;
        _canStayActive = canStayActive;
        _exitQueued = false;
        var coalescer = new RelativeMouseCoalescer();
        _sessionCoalescer = coalescer;

        if (!EnsureRawInputWindow(channelId) || !RegisterRawMouse(channelId))
        {
            CleanupHandles(releaseRemote: false);
            vm.AppendLog($"[通道：{displayName}] 无法注册 Raw Input 相对鼠标采集。");
            return false;
        }

        var module = GetModuleHandleW(null);
        if (module == IntPtr.Zero)
        {
            FailureLog.Write("rel-mouse.get-module", correlation: channelId, code: Marshal.GetLastPInvokeError());
            CleanupHandles(releaseRemote: false);
            vm.AppendLog($"[通道：{displayName}] 无法获取模块句柄，未能开启相对鼠标模式。");
            return false;
        }

        _mouseHook = SetWindowsHookExW(WhMouseLl, _mouseHookProc, module, 0);
        if (_mouseHook == IntPtr.Zero)
        {
            FailureLog.Write("rel-mouse.install-mouse-hook", correlation: channelId, code: Marshal.GetLastPInvokeError());
            CleanupHandles(releaseRemote: false);
            vm.AppendLog($"[通道：{displayName}] 鼠标锁定钩子挂载失败。");
            return false;
        }

        _escapeHook = new LowLevelKeyboardHook(InterceptEscapeKey, _ => { }, channelId);
        _escapeHook.Install();
        if (!_escapeHook.Active)
        {
            FailureLog.Write("rel-mouse.install-escape-hook", correlation: channelId);
            CleanupHandles(releaseRemote: false);
            vm.AppendLog($"[通道：{displayName}] 退出快捷键监听挂载失败，已取消锁定光标以防无法退出。");
            return false;
        }

        var clip = ResolveClipRect(targetWindowHwnd, getClipRect);
        if (clip is { } rect)
        {
            var cx = rect.Left + Math.Max(0, (rect.Right - rect.Left) / 2);
            var cy = rect.Top + Math.Max(0, (rect.Bottom - rect.Top) / 2);
            SetCursorPos(cx, cy);
            var pin = new Win32Rect { Left = cx, Top = cy, Right = cx + 1, Bottom = cy + 1 };
            ClipCursor(ref pin);
        }

        while (_cursorHideCount < 16 && ShowCursor(false) >= 0)
        {
            _cursorHideCount++;
        }

        _urgentSignal = new AutoResetEvent(false);
        _moveSignal = new AutoResetEvent(false);
        _flushCts = new CancellationTokenSource();
        var flushToken = _flushCts.Token;
        var urgent = _urgentSignal;
        var move = _moveSignal;
        _flushTask = Task.Run(() => FlushLoop(server, channelId, coalescer, urgent, move, flushToken, sharing.Token));

        _watchdog = dispatcher.CreateTimer();
        _watchdog.Interval = TimeSpan.FromMilliseconds(150);
        _watchdog.IsRepeating = true;
        _watchdog.Tick += OnWatchdogTick;
        _watchdog.Start();

        _active = true;
        onEntered?.Invoke();
        vm.AppendLog($"[通道：{displayName}] 已开启相对鼠标模式（按 F9 或 Ctrl+Alt 退出，失焦自动解除）。");
        ActiveChannelChanged?.Invoke(this, channelId);
        return true;
    }

    public void ExitIfChannel(string? channelId, string? reason = null)
    {
        if (IsActiveFor(channelId))
        {
            Exit(reason);
        }
    }

    public void ExitIfWindow(IntPtr windowHwnd, string? reason = null)
    {
        if (_active && windowHwnd != IntPtr.Zero && _targetWindowHwnd == windowHwnd)
        {
            Exit(reason);
        }
    }

    public void Exit(string? reason = null)
    {
        if (!_active && _mouseHook == IntPtr.Zero && _escapeHook is null && _cursorHideCount == 0 && !_rawInputRegistered)
        {
            return;
        }

        var prevChannel = _channelId;
        CleanupHandles(releaseRemote: true);

        if (!string.IsNullOrEmpty(reason) && !string.IsNullOrEmpty(prevChannel))
        {
            var displayName = App.ViewModel.ChannelDisplayName(prevChannel);
            App.ViewModel.AppendLog($"[通道：{displayName}] {reason}");
        }

        ActiveChannelChanged?.Invoke(this, null);
    }

    private void CleanupHandles(bool releaseRemote)
    {
        var owner = _relativeOwner;
        _relativeOwner = null;
        var server = _activeServer;
        var channelId = _channelId;

        _active = false;
        _exitQueued = false;
        _channelId = string.Empty;
        _targetWindowHwnd = IntPtr.Zero;
        _activeServer = null;
        _canStayActive = null;

        _watchdog?.Stop();
        _watchdog = null;

        if (_mouseHook != IntPtr.Zero)
        {
            var error = !UnhookWindowsHookEx(_mouseHook) ? Marshal.GetLastPInvokeError() : (int?)null;
            if (error is null or ErrorInvalidHookHandle)
            {
                _mouseHook = IntPtr.Zero;
                if (_mouseHookRoot.IsAllocated) _mouseHookRoot.Free();
            }
            else if (!_mouseHookRoot.IsAllocated)
            {
                _mouseHookRoot = GCHandle.Alloc(_mouseHookProc);
            }
            if (error is not null)
            {
                FailureLog.Write("rel-mouse.unhook-mouse", correlation: channelId, code: error);
            }
        }

        _escapeHook?.Remove();
        _escapeHook = null;

        UnregisterRawMouse(channelId);
        ClipCursor(IntPtr.Zero);

        while (_cursorHideCount > 0)
        {
            ShowCursor(true);
            _cursorHideCount--;
        }

        var coalescer = _sessionCoalescer;
        var cts = _flushCts;
        var urgent = _urgentSignal;
        var move = _moveSignal;
        var task = _flushTask;
        _sessionCoalescer = null;
        _flushCts = null;
        _urgentSignal = null;
        _moveSignal = null;
        _flushTask = null;

        if (releaseRemote)
        {
            coalescer?.RequestReleaseAll();
        }
        else
        {
            coalescer?.Reset();
        }

        try { urgent?.Set(); }
        catch (Exception ex) { FailureLog.Write("rel-mouse.signal-urgent-exit", ex, channelId, level: FailureLog.Level.Warning); }

        try { cts?.Cancel(); }
        catch (Exception ex) { FailureLog.Write("rel-mouse.cancel-flush", ex, channelId, level: FailureLog.Level.Warning); }

        if (releaseRemote && server is not null)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    task?.GetAwaiter().GetResult();
                    // 若后台循环在取消前尚未发掉 releaseAll，此处兜底补发一次。
                    if (coalescer is null || (coalescer.TryDequeue(out var pkt) && pkt.ReleaseAll))
                    {
                        server.SendRelativeMouse(0, 0, releaseAll: true);
                    }
                }
                catch (Exception ex)
                {
                    FailureLog.Write("rel-mouse.release-remote", ex, channelId, level: FailureLog.Level.Warning);
                }
                finally
                {
                    owner?.Dispose();
                    cts?.Dispose();
                    urgent?.Dispose();
                    move?.Dispose();
                }
            });
        }
        else
        {
            _ = Task.Run(() =>
            {
                try { task?.GetAwaiter().GetResult(); }
                catch (Exception ex) { FailureLog.Write("rel-mouse.wait-flush", ex, channelId, level: FailureLog.Level.Warning); }
                finally
                {
                    owner?.Dispose();
                    cts?.Dispose();
                    urgent?.Dispose();
                    move?.Dispose();
                }
            });
        }
    }

    private static void FlushLoop(
        AgentSessionServer server,
        string channelId,
        RelativeMouseCoalescer coalescer,
        AutoResetEvent urgent,
        AutoResetEvent move,
        CancellationToken token, CancellationToken revoked)
    {
        var waitHandles = new WaitHandle[] { urgent, move };
        try
        {
            while (true)
            {
                var sentAny = false;
                while (coalescer.TryDequeue(out var pkt))
                {
                    sentAny = true;
                    if (revoked.IsCancellationRequested && !pkt.ReleaseAll) continue;
                    server.SendRelativeMouse(pkt.Dx, pkt.Dy, pkt.DownMask, pkt.UpMask, pkt.Wheel, pkt.ReleaseAll);
                    if (pkt.ReleaseAll)
                    {
                        return;
                    }
                    // 纯移动帧做 ~4ms 微批合并，按钮与退出信号则通过 urgent 零延迟唤醒。
                    if (pkt.DownMask == 0 && pkt.UpMask == 0 && !token.IsCancellationRequested)
                    {
                        urgent.WaitOne(4);
                    }
                }

                if (token.IsCancellationRequested)
                {
                    return;
                }

                if (!sentAny)
                {
                    WaitHandle.WaitAny(waitHandles, 50);
                }
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("rel-mouse.flush-loop", ex, channelId, level: FailureLog.Level.Warning);
        }
    }

    private void OnWatchdogTick(DispatcherQueueTimer sender, object args)
    {
        if (!_active) return;
        if (GetForegroundWindow() != _targetWindowHwnd)
        {
            Exit("窗口失去焦点，已自动退出相对鼠标模式");
            return;
        }
        if (MstscaxVisibilityGate.IsSuspended)
        {
            Exit("应用弹窗已打开，已自动退出相对鼠标模式");
            return;
        }
        if (_relativeOwner?.Token.IsCancellationRequested == true || App.ViewModel.IsSurfaceInputLocked(_channelId))
        {
            Exit("画面输入已锁定，已自动退出相对鼠标模式");
            return;
        }
        if (_canStayActive is { } check && !check())
        {
            Exit("画面状态变化，已自动退出相对鼠标模式");
            return;
        }
        var server = App.ViewModel.TryGetAgentServer(_channelId);
        if (server is not { IsOnline: true, SupportsRelativeMouse: true } || !ReferenceEquals(server, _activeServer))
        {
            Exit("通道会话代理已断开或重连，已自动退出相对鼠标模式");
        }
    }

    private bool InterceptEscapeKey(ulong virtualKey, ushort scanCode, bool extended, bool isDown)
    {
        if (!_active) return false;
        if (GetForegroundWindow() != _targetWindowHwnd)
        {
            QueueExit("窗口失去焦点，已自动退出相对鼠标模式");
            return false;
        }

        if (virtualKey == VkF9)
        {
            if (isDown) QueueExit("快捷键 F9 退出相对鼠标模式");
            return true;
        }
        if (virtualKey == VkF11)
        {
            if (isDown) QueueExit("切换全屏，已退出相对鼠标模式");
            return false;
        }

        if (isDown && IsCtrlAltChord(virtualKey))
        {
            QueueExit("快捷键 Ctrl+Alt 退出相对鼠标模式");
            return false;
        }

        return false;
    }

    private static bool IsCtrlAltChord(ulong virtualKey)
    {
        var isCtrl = virtualKey is VkControl or VkLControl or VkRControl;
        var isAlt = virtualKey is VkMenu or VkLMenu or VkRMenu;
        if (isCtrl && (GetAsyncKeyState(VkMenu) & 0x8000) != 0) return true;
        if (isAlt && (GetAsyncKeyState(VkControl) & 0x8000) != 0) return true;
        return false;
    }

    private void QueueExit(string reason)
    {
        if (_exitQueued || _dispatcher is not { } dispatcher) return;
        _exitQueued = true;
        if (!dispatcher.TryEnqueue(() => Exit(reason)))
        {
            _exitQueued = false;
            FailureLog.Write("rel-mouse.enqueue-exit", correlation: _channelId, level: FailureLog.Level.Warning);
        }
    }

    private IntPtr MouseHookProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (_active && code >= 0)
        {
            try
            {
                if (GetForegroundWindow() != _targetWindowHwnd)
                {
                    QueueExit("窗口失去焦点，已自动退出相对鼠标模式");
                    return CallNextHookEx(_mouseHook, code, wParam, lParam);
                }

                var info = Marshal.PtrToStructure<RelativeMouseNativeLayout.MsllHookStruct>(lParam);
                var message = unchecked((int)wParam.ToInt64());
                if (RelativeMouseNativeLayout.TryMapHookMouseMessage(
                    message, info.MouseData, info.Flags, out var downMask, out var upMask, out var wheel))
                {
                    var coalescer = _sessionCoalescer;
                    if (coalescer is not null)
                    {
                        if (downMask != 0)
                        {
                            coalescer.RecordButton(downMask, isDown: true);
                            _urgentSignal?.Set();
                        }
                        else if (upMask != 0)
                        {
                            coalescer.RecordButton(upMask, isDown: false);
                            _urgentSignal?.Set();
                        }
                        else if (wheel != 0)
                        {
                            coalescer.AddWheel(wheel);
                            _moveSignal?.Set();
                        }
                    }
                    return new IntPtr(1);
                }
            }
            catch (Exception ex)
            {
                FailureLog.Write("rel-mouse.mouse-hook", ex, _channelId, level: FailureLog.Level.Warning);
            }
        }
        return CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    private bool EnsureRawInputWindow(string correlation)
    {
        if (_rawHwnd != IntPtr.Zero) return true;
        var module = GetModuleHandleW(null);
        if (module == IntPtr.Zero)
        {
            FailureLog.Write("rel-mouse.raw-window-module", correlation: correlation, code: Marshal.GetLastPInvokeError());
            return false;
        }
        if (!s_rawClassRegistered)
        {
            var wc = new WndClassExW
            {
                Size = (uint)Marshal.SizeOf<WndClassExW>(),
                WndProc = Marshal.GetFunctionPointerForDelegate(RawWindowProcedure),
                Instance = module,
                ClassName = RawWindowClassName,
            };
            var atom = RegisterClassExW(ref wc);
            if (atom == 0 && Marshal.GetLastPInvokeError() != 1410) // ERROR_CLASS_ALREADY_EXISTS
            {
                FailureLog.Write("rel-mouse.raw-window-class", correlation: correlation, code: Marshal.GetLastPInvokeError());
                return false;
            }
            s_rawClassRegistered = true;
        }

        _rawHwnd = CreateWindowExW(0, RawWindowClassName, string.Empty, 0, 0, 0, 0, 0, HwndMessage, IntPtr.Zero, module, IntPtr.Zero);
        if (_rawHwnd == IntPtr.Zero)
        {
            FailureLog.Write("rel-mouse.raw-window-create", correlation: correlation, code: Marshal.GetLastPInvokeError());
            return false;
        }
        return true;
    }

    private bool RegisterRawMouse(string correlation)
    {
        if (_rawInputRegistered) return true;
        var device = new RawInputDevice
        {
            UsagePage = 0x01,
            Usage = 0x02,
            Flags = RidevInputSink,
            Target = _rawHwnd,
        };
        if (!RegisterRawInputDevices(ref device, 1, (uint)Marshal.SizeOf<RawInputDevice>()))
        {
            FailureLog.Write("rel-mouse.register-raw-input", correlation: correlation, code: Marshal.GetLastPInvokeError());
            return false;
        }
        _rawInputRegistered = true;
        return true;
    }

    private void UnregisterRawMouse(string correlation)
    {
        if (!_rawInputRegistered) return;
        _rawInputRegistered = false;
        var device = new RawInputDevice
        {
            UsagePage = 0x01,
            Usage = 0x02,
            Flags = RidevRemove,
            Target = IntPtr.Zero,
        };
        if (!RegisterRawInputDevices(ref device, 1, (uint)Marshal.SizeOf<RawInputDevice>()))
        {
            FailureLog.Write("rel-mouse.unregister-raw-input", correlation: correlation, code: Marshal.GetLastPInvokeError(),
                level: FailureLog.Level.Warning);
        }
    }

    private static IntPtr RawWndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == WmInput)
        {
            Instance.HandleRawInput(lParam);
            return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    private void HandleRawInput(IntPtr lParam)
    {
        if (!_active || GetForegroundWindow() != _targetWindowHwnd) return;
        try
        {
            var size = (uint)_rawBuffer.Length;
            var headerSize = (uint)Marshal.SizeOf<RelativeMouseNativeLayout.RawInputHeader>();
            var copied = GetRawInputData(lParam, RidInput, _rawBuffer, ref size, headerSize);
            if (copied == uint.MaxValue || copied < Marshal.SizeOf<RelativeMouseNativeLayout.RawInputMouse>()) return;
            if (RelativeMouseNativeLayout.TryParseRawMouse(_rawBuffer.AsSpan(0, (int)copied), out var dx, out var dy))
            {
                _sessionCoalescer?.AddMove(dx, dy);
                _moveSignal?.Set();
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("rel-mouse.raw-input", ex, _channelId, level: FailureLog.Level.Warning);
        }
    }

    private static (int Left, int Top, int Right, int Bottom)? ResolveClipRect(
        IntPtr windowHwnd, Func<(int Left, int Top, int Right, int Bottom)?>? getClipRect)
    {
        if (getClipRect?.Invoke() is { } rect && rect.Right > rect.Left && rect.Bottom > rect.Top)
        {
            return rect;
        }
        if (GetWindowRect(windowHwnd, out var winRect) && winRect.Right > winRect.Left && winRect.Bottom > winRect.Top)
        {
            return (winRect.Left, winRect.Top, winRect.Right, winRect.Bottom);
        }
        return null;
    }

    internal static (int Left, int Top, int Right, int Bottom)? TryGetElementScreenRect(FrameworkElement element, IntPtr windowHwnd)
    {
        if (windowHwnd == IntPtr.Zero || element.ActualWidth <= 0 || element.ActualHeight <= 0) return null;
        try
        {
            var scale = element.XamlRoot?.RasterizationScale ?? 1.0;
            var origin = element.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point());
            var pt = new Win32Point
            {
                X = (int)Math.Round(origin.X * scale),
                Y = (int)Math.Round(origin.Y * scale),
            };
            if (!ClientToScreen(windowHwnd, ref pt)) return null;
            var width = Math.Max(1, (int)Math.Round(element.ActualWidth * scale));
            var height = Math.Max(1, (int)Math.Round(element.ActualHeight * scale));
            return (pt.X, pt.Y, pt.X + width, pt.Y + height);
        }
        catch (Exception ex)
        {
            FailureLog.Write("rel-mouse.element-rect", ex, level: FailureLog.Level.Warning);
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Exit(null);
        if (_rawHwnd != IntPtr.Zero)
        {
            DestroyWindow(_rawHwnd);
            _rawHwnd = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassExW
    {
        public uint Size;
        public uint Style;
        public IntPtr WndProc;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string? MenuName;
        public string ClassName;
        public IntPtr SmallIcon;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern ushort RegisterClassExW(ref WndClassExW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(ref RawInputDevice pRawInputDevices, uint uiNumDevices, uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(
        IntPtr hRawInput, uint uiCommand, [Out] byte[] pData, ref uint pcbSize, uint cbSizeHeader);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClipCursor(ref Win32Rect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClipCursor(IntPtr lpRect);

    [DllImport("user32.dll")]
    private static extern int ShowCursor(bool bShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hwnd, out Win32Rect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClientToScreen(IntPtr hwnd, ref Win32Point lpPoint);
}
