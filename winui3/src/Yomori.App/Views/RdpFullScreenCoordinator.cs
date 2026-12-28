// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

/// <summary>
/// 内嵌画面的「全屏」编排：全屏窗口 + WH_KEYBOARD_LL 键盘接管 + 宿主渲染挂起/恢复。
///
/// 抽成独立类的原因：这段逻辑**与画面控件挂在哪个页面无关**，只依赖一个 <see cref="RdpView"/> 宿主。
/// 实际有两处在用 —— 通道页（正常路径）与管理页（<c>--embed-vm</c> 自检路径）。
/// 原先它内联在管理页里，导致正常模式下用户在通道页点不到全屏（VK_F11 无处响应）。
///
/// 纪律（沿用原 RdpPage 在真机上验证过的做法）：
/// <list type="bullet">
/// <item>全屏 ≠ 搬运控件 —— WinUI 3 不允许跨窗口移动可视树元素，
///       所以是**第二个 RdpView 接管同一个 client**，会话与画面流不中断；</item>
/// <item>全屏期间宿主 <see cref="RdpView.SuspendRendering"/>，否则两路渲染把 CPU 翻倍；</item>
/// <item>退出全屏**先摘钩子再关窗** —— 顺序反了会让本地键盘在窗口关闭前被吞掉；</item>
/// <item>窗口被系统关掉（Alt+F4）也走同一条复位路径，用 <c>Closed</c> 统一收口。</item>
/// </list>
/// </summary>
internal sealed class RdpFullScreenCoordinator : IDisposable
{
    /// <summary>
    /// 全局唯一的"当前全屏者"。
    /// 内嵌画面全屏后，主窗口的页面仍可被导航重建，新页面会创建**新的**协调器实例；
    /// 没有这道守卫，用户在另一条通道页再点一次全屏就会出现两个窗口抢同一个 client。
    /// </summary>
    private static RdpFullScreenCoordinator? s_active;

    private readonly RdpView _host;
    private readonly Action<string> _log;
    private readonly Action<bool>? _onStateChanged;

    private LowLevelKeyboardHook? _kbdHook;
    private RdpFullScreenWindow? _fullWindow;
    private Action? _finishActiveWindow;
    private bool _detached;

    private readonly HashSet<(ushort ScanCode, bool Extended)> _pressedKeys = new();
    private bool _exitQueued;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <param name="host">页面内的画面控件（全屏期間它挂起渲染，退出后恢复）。</param>
    /// <param name="log">写运行日志（进主控端日志区）。</param>
    /// <param name="onStateChanged">全屏状态变化回调：true = 已进入。用于切按钮文案。</param>
    public RdpFullScreenCoordinator(RdpView host, Action<string> log, Action<bool>? onStateChanged = null,
        bool listenForHostToggle = true)
    {
        _host = host;
        _log = log;
        _onStateChanged = onStateChanged;
        if (listenForHostToggle) _host.FullScreenToggleRequested += OnHostToggleRequested;
    }

    /// <summary>当前是否处于全屏（全屏窗口还活着）。</summary>
    public bool IsFullScreen { get; private set; }

    /// <summary>有没有可全屏的画面（没连上就没得全屏）。</summary>
    public bool CanEnter => _host.CurrentClient is not null;

    public void Toggle()
    {
        if (IsFullScreen)
        {
            Exit();
        }
        else
        {
            Enter();
        }
    }

    public void Enter()
    {
        if (IsFullScreen || _fullWindow is not null)
        {
            return;
        }

        var client = _host.CurrentClient;
        if (client is null)
        {
            _log("内嵌画面还没连接，无法进入全屏。");
            return;
        }

        // 同一时刻只允许一个全屏窗口：换一条通道再点全屏时，先把前一个收掉
        RelativeMouseController.Instance.Exit(null);
        if (s_active is not null && !ReferenceEquals(s_active, this))
        {
            s_active.Exit();
            if (s_active is { IsFullScreen: true })
            {
                FailureLog.Write("rdp-fullscreen.previous-close-pending", correlation: client.DiagnosticChannelId);
                return;
            }
        }

        // 进入全屏时对齐一次锁状态（NumLock / CapsLock / ScrollLock）。
        //
        // 为什么必须有：小键盘 0-9 与 Insert/Home/PgUp/End/PgDn/方向键在 Set1 里**共用扫描码**，
        // 只靠 extended 位 + **服务器侧 NumLock** 区分。连接时 RdpView 同步过一次，
        // 但用户可能在窗口模式里改过本机锁状态（窗口模式的同步时机与全屏不同），
        // 进全屏时补一次，避免"全屏后小键盘变成方向键"。
        // 连接未就绪时原生侧直接拒（返回 false，不抛），安全。
        client.SyncKeyboardState();

        RdpFullScreenWindow window;
        try { window = new RdpFullScreenWindow(client); }
        catch (Exception error)
        {
            FailureLog.Write("rdp-fullscreen.create-window", error, client.DiagnosticChannelId);
            if (_host.IsLoaded && !_host.IsSurfaceCurrent)
            {
                RunStep("rdp-fullscreen.restore-host-after-create-failure",
                    () => _host.AttachClient(client), client.DiagnosticChannelId);
            }
            _log("无法打开独立全屏窗口，画面保留在当前页面。");
            return;
        }
        var stopFollowingLock = window.View.FollowManualInputLock(client.DiagnosticChannelId,
            () => ReleaseInput(window.View));
        _fullWindow = window;
        s_active = this;
        window.View.FullScreenToggleRequested += OnFullScreenViewToggleRequested;
        void OnDisconnected(object? sender, (int Session, int Reason, string Detail) args)
        {
            if (!window.DispatcherQueue.TryEnqueue(() =>
            {
                if (ReferenceEquals(_fullWindow, window)) Exit();
            })) FailureLog.Write("rdp-fullscreen.enqueue-disconnect", correlation: client.DiagnosticChannelId, code: args.Reason);
        }
        client.Disconnected += OnDisconnected;
        _host.ReleaseStuckButtons();
        var hook = _kbdHook ??= new LowLevelKeyboardHook(Intercept, _log, client.DiagnosticChannelId);
        window.Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
            {
                RelativeMouseController.Instance.ExitIfWindow(window.Handle, null);
                hook.Remove();
                ReleaseInput(window.View);
            }
            else if (ReferenceEquals(_fullWindow, window) && IsFullScreen)
            {
                client.SyncKeyboardState();
                hook.Install();
            }
        };

        var cleanedUp = false;
        void FinishWindow()
        {
            if (cleanedUp) return;
            cleanedUp = true;
            var windowWasCurrent = window.View.IsSurfaceCurrent;
            RunStep("rdp-fullscreen.stop-following-lock", stopFollowingLock, client.DiagnosticChannelId);
            client.Disconnected -= OnDisconnected;
            window.View.FullScreenToggleRequested -= OnFullScreenViewToggleRequested;
            RunStep("rdp-fullscreen.exit-rel-mouse", () => RelativeMouseController.Instance.ExitIfWindow(window.Handle, null), client.DiagnosticChannelId);
            RunStep("rdp-fullscreen.remove-hook", hook.Remove, client.DiagnosticChannelId);
            _kbdHook = null;
            RunStep("rdp-fullscreen.release-input", () => ReleaseInput(window.View), client.DiagnosticChannelId);

            // 全屏窗自己的渲染器先摘下来，再归还原宿主渲染
            RunStep("rdp-fullscreen.detach-view", window.View.DetachClient, client.DiagnosticChannelId);

            if (ReferenceEquals(_fullWindow, window)) _fullWindow = null;
            _finishActiveWindow = null;
            IsFullScreen = false;
            _exitQueued = false;

            if (ReferenceEquals(s_active, this))
            {
                s_active = null;
            }

            var current = App.RemoteChannel.GetSurfaceClient(client.DiagnosticChannelId);
            var canRestoreHost = windowWasCurrent && _host.IsLoaded && ReferenceEquals(current, client) &&
                                 (client.State is RdpClientState.Connected or RdpClientState.Connecting);
            if (canRestoreHost)
            {
                RunStep("rdp-fullscreen.attach-host", () => _host.AttachClient(client), client.DiagnosticChannelId);
            }
            else
            {
                RunStep("rdp-fullscreen.resume-host", _host.ResumeRendering, client.DiagnosticChannelId);
            }
            RunStep("rdp-fullscreen.notify-close", () => _onStateChanged?.Invoke(false), client.DiagnosticChannelId);
            _log("内嵌画面退出全屏，键盘接管已停用");
        }

        _finishActiveWindow = FinishWindow;
        // Alt+F4 / 系统关闭：与 Exit() 走同一条复位路径（免得出现"窗口没了但钩子还在"）
        window.Closed += (_, _) => FinishWindow();

        // 宿主挂起，避免全屏期间双路渲染（CPU 翻倍）
        IsFullScreen = true;
        var stage = "rdp-fullscreen.suspend-host";
        try
        {
            _host.SuspendRendering();
            stage = "rdp-fullscreen.activate-window";
            window.Activate();
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error, client.DiagnosticChannelId);
            Exit();
            return;
        }
        RunStep("rdp-fullscreen.notify-open", () => _onStateChanged?.Invoke(true), client.DiagnosticChannelId);
        _log("内嵌画面进入全屏，键盘接管已启用（F11 退出）");
    }

    public void Exit()
    {
        if (!IsFullScreen)
        {
            return;
        }

        // 钩子纪律：先摘钩子，再关窗。反过来的话关窗那几毫秒里本地键盘会失灵
        if (_fullWindow is { } closingWindow)
        {
            RelativeMouseController.Instance.ExitIfWindow(closingWindow.Handle, null);
        }
        var hadKeyboardHook = _kbdHook?.Active == true;
        _kbdHook?.Remove();
        try { _fullWindow?.Close(); }
        catch (Exception error)
        {
            _exitQueued = false;
            FailureLog.Write("rdp-fullscreen.close-window", error, _fullWindow?.View.InputDiagnosticChannelId);
            RunStep("rdp-fullscreen.force-finish-window",
                () => _finishActiveWindow?.Invoke(), _fullWindow?.View.InputDiagnosticChannelId);
            if (hadKeyboardHook && IsFullScreen) _kbdHook?.Install();
        }
    }

    private static void RunStep(string operation, Action action, string? diagnosticId)
    {
        try { action(); }
        catch (Exception error) { FailureLog.Write(operation, error, diagnosticId); }
    }

    private void OnHostToggleRequested(object? sender, EventArgs e) => Toggle();

    /// <summary>全屏窗口里的画面按 F11 收掉 —— 一律以"退出全屏"处理。</summary>
    private void OnFullScreenViewToggleRequested(object? sender, EventArgs e) => Exit();

    /// <summary>
    /// LL 钩子回调（UI 线程）：全屏期间所有键转投远端，返回 true 表示拦截本地。
    /// 这是"能操作内部"的关键 —— 没有它，Win / Alt+Tab / Ctrl+Esc 会被本地系统吃掉。
    /// </summary>
    private bool Intercept(ulong virtualKey, ushort scanCode, bool extended, bool isDown)
    {
        if (!IsFullScreen)
        {
            return false;
        }

        var window = _fullWindow;
        var view = window?.View;
        if (window is null || view is null)
        {
            return false;
        }

        if (GetForegroundWindow() != window.Handle) return false;

        // F11（0x7A）：退出全屏。down 触发一次，up 只拦不放
        if (virtualKey == 0x7A)
        {
            if (isDown && !_exitQueued)
            {
                _exitQueued = window.DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_fullWindow, window)) Exit();
                });
                if (!_exitQueued) _kbdHook?.ReportExitDispatchRejected();
            }

            return _exitQueued;
        }

        // F9（0x78）：全屏下直接开启/切换相对鼠标模式（3D 锁视角）
        if (virtualKey == 0x78)
        {
            if (isDown)
            {
                window.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!ReferenceEquals(_fullWindow, window) || !IsFullScreen || view.IsInputLocked) return;
                    var channelId = view.InputDiagnosticChannelId;
                    if (string.IsNullOrEmpty(channelId)) return;
                    RelativeMouseController.Instance.Toggle(
                        channelId,
                        window.Handle,
                        window.DispatcherQueue,
                        canStayActive: () => ReferenceEquals(_fullWindow, window) && IsFullScreen && !view.IsInputLocked,
                        beforeEnter: view.ReleaseStuckButtons);
                });
            }
            return true;
        }

        // 其余键：走与页面内 KeyDown 同一张映射表，转投远端
        var (sc, ext) = RdpInputMapper.MapKey(scanCode, extended, virtualKey);
        if (sc == 0)
        {
            return false;   // 未知键放行，避免本地彻底失灵
        }

        if (!isDown && !_pressedKeys.Contains((sc, ext))) return false;
        if (!view.SendKey(isDown, ext, sc)) return false;
        if (isDown) _pressedKeys.Add((sc, ext));
        else _pressedKeys.Remove((sc, ext));
        return true;
    }

    private void ReleaseInput(RdpView view)
    {
        var failed = 0;
        foreach (var (scanCode, extended) in _pressedKeys)
        {
            try { if (!view.SendKey(false, extended, scanCode)) failed++; }
            catch (Exception ex)
            {
                failed++;
                FailureLog.Write("rdp-input.release-fullscreen-key", ex, view.InputDiagnosticChannelId);
            }
        }
        if (failed != 0)
            FailureLog.Write("rdp-input.release-fullscreen-incomplete", correlation: view.InputDiagnosticChannelId, observations: failed);
        _pressedKeys.Clear();
        view.ReleaseStuckButtons();
    }

    /// <summary>
    /// 页面离开时调用：**只解绑宿主事件，不结束全屏**。
    /// 全屏窗口是独立窗口，切页不该把它关掉；它自己的 <c>Closed</c> 回调会完成收尾。
    /// （WinUI 的 Frame 导航默认不缓存页面，切回来是**新实例 + 新协调器**，
    /// 靠 <see cref="s_active"/> 守卫避免出现第二个全屏窗口。）
    /// </summary>
    public void Detach()
    {
        if (_detached)
        {
            return;
        }

        _detached = true;
        _host.FullScreenToggleRequested -= OnHostToggleRequested;
    }

    public void Dispose()
    {
        Detach();

        if (IsFullScreen)
        {
            Exit();
        }

        _kbdHook?.Remove();
        _kbdHook = null;
    }
}
