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
    private RdpEmbeddedClient? _sessionClient;
    private Action? _finishActiveWindow;
    private bool _detached;
    private bool _inputReady;

    // 键被远端接受按下时归属的会话实例。切换/重连后只对旧实例补发松开。
    private readonly Dictionary<(ushort ScanCode, bool Extended), (RdpEmbeddedClient Client, int Session, ulong VirtualKey)> _pressedKeys = new();
    // 初次按下被本地接管的键：重复事件与松开继续归本地，绝不转成远端的半截按键。
    private readonly HashSet<ulong> _localHeld = new();
    private bool _exitQueued;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private const int VkF9 = 0x78;
    private const int VkF11 = 0x7A;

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

        // 先把窗口化已记账的按键在原目标上释放，再创建全屏视图、转移归属。
        try { _host.ReleaseWindowedKeys(); }
        catch (Exception error) { FailureLog.Write("rdp-fullscreen.release-windowed-keys", error, client.DiagnosticChannelId); }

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
            ReleasePressedKeys);
        _fullWindow = window;
        _sessionClient = client;
        s_active = this;
        _inputReady = false;
        _localHeld.Clear();
        window.View.FullScreenToggleRequested += OnFullScreenViewToggleRequested;
        void OnViewInputLockChanged(object? sender, bool locked) => OnFullScreenInputLockChanged(window, client, locked);
        window.View.InputLockChanged += OnViewInputLockChanged;
        void OnDisconnected(object? sender, (int Session, int Reason, string Detail) args)
        {
            if (!window.DispatcherQueue.TryEnqueue(() =>
            {
                if (!ReferenceEquals(_fullWindow, window)) return;
                ReleasePressedKeys();
                _inputReady = false;
                Exit();
            })) FailureLog.Write("rdp-fullscreen.enqueue-disconnect", correlation: client.DiagnosticChannelId, code: args.Reason);
        }
        void OnConnected(object? sender, (int Session, uint Width, uint Height) args)
        {
            // 原生事件线程：不能在这里碰钩子或 UI；入队后再校验仍是同一窗口和同一会话。
            if (!window.DispatcherQueue.TryEnqueue(() =>
            {
                if (!ReferenceEquals(_fullWindow, window) || !IsFullScreen) return;
                if (!ReferenceEquals(_sessionClient, sender)) return;
                ReleasePressedKeys();
                RefreshReady(window, "reconnected");
            })) FailureLog.Write("rdp-fullscreen.enqueue-connected", correlation: client.DiagnosticChannelId, code: args.Session);
        }
        client.Disconnected += OnDisconnected;
        client.Connected += OnConnected;
        _host.ReleaseStuckButtons();
        var hook = _kbdHook ??= new LowLevelKeyboardHook(Intercept, _log, client.DiagnosticChannelId);
        window.Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
            {
                _inputReady = false;
                _localHeld.Clear();
                RelativeMouseController.Instance.ExitIfWindow(window.Handle, null);
                ReleasePressedKeys();
                window.View.ReleaseStuckButtons();
                hook.Remove();
            }
            else if (ReferenceEquals(_fullWindow, window) && IsFullScreen)
            {
                if (!hook.Active)
                {
                    SeedLocalHeldKeys();
                    hook.Install();
                }
                client.SyncKeyboardState();
                RefreshReady(window, "activated");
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
            client.Connected -= OnConnected;
            window.View.InputLockChanged -= OnViewInputLockChanged;
            window.View.FullScreenToggleRequested -= OnFullScreenViewToggleRequested;
            RunStep("rdp-fullscreen.exit-rel-mouse", () => RelativeMouseController.Instance.ExitIfWindow(window.Handle, null), client.DiagnosticChannelId);
            RunStep("rdp-fullscreen.remove-hook", hook.Remove, client.DiagnosticChannelId);
            _kbdHook = null;
            // 先用原会话的客户端发已按下的键，再退回视图的鼠标释放与视图锁。
            RunStep("rdp-fullscreen.release-input", ReleasePressedKeys, client.DiagnosticChannelId);
            RunStep("rdp-fullscreen.release-input-view", () => ReleaseInput(window.View), client.DiagnosticChannelId);

            // 全屏窗自己的渲染器先摘下来，再归还原宿主渲染
            RunStep("rdp-fullscreen.detach-view", window.View.DetachClient, client.DiagnosticChannelId);

            if (!ReferenceEquals(_fullWindow, window)) return;
            _fullWindow = null;
            _sessionClient = null;
            _finishActiveWindow = null;
            IsFullScreen = false;
            _exitQueued = false;
            _inputReady = false;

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
            SeedLocalHeldKeys();
            stage = "rdp-fullscreen.activate-window";
            if (!hook.Active) hook.Install();
            window.Activate();
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error, client.DiagnosticChannelId);
            Exit();
            return;
        }
        RunStep("rdp-fullscreen.notify-open", () => _onStateChanged?.Invoke(true), client.DiagnosticChannelId);
        // Activate() 返回与随后的 Activated 事件顺序不固定：两条路径都走同一个幂等检查。
        RefreshReady(window, "activate-return");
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
    /// 只在当前全屏窗实际位于前台且目标可输入时接管；其余情况一律返回 false 放行本地。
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

        if (virtualKey == 0x77 && isDown && GetForegroundWindow() == window.Handle &&
            Yomori.Services.CodexObservationGuard.StopAutomation()) return true;
        // F11（0x7A）：退出全屏。只看全屏窗是否前台，不看会话是否就绪。
        if (GetForegroundWindow() == window.Handle && virtualKey == VkF11)
        {
            if (!isDown && _localHeld.Remove(virtualKey)) return false;
            if (isDown && !_exitQueued)
            {
                _exitQueued = window.DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_fullWindow, window)) Exit();
                });
                if (!_exitQueued) _kbdHook?.ReportExitDispatchRejected();
            }
            // down（含重复）拦下；若首次入队失败则整体放行，避免本地失灵也避免吞键无动作。
            return _exitQueued;
        }

        var foreground = GetForegroundWindow() == window.Handle;

        // 其余键：走与页面内 KeyDown 同一张映射表，转投远端。
        var (sc, ext) = RdpInputMapper.MapKey(scanCode, extended, virtualKey);
        if (sc == 0)
        {
            return false;   // 未知键放行，避免本地彻底失灵
        }
        var key = (ScanCode: sc, Extended: ext);

        if (!foreground)
        {
            // 不在前台：放行本地。初次在本地的键，其松开也只归本地；
            // 若按下曾由本窗口接受，这里顺带补发松开，避免失活瞬间卡键。
            if (isDown && (virtualKey == 0x5B || virtualKey == 0x5C))
            {
                if (_localHeld.Count < 64) _localHeld.Add(virtualKey);
                return false;
            }
            if (!isDown)
            {
                _localHeld.Remove(virtualKey);
                if (_pressedKeys.TryGetValue(key, out var stale) &&
                    (!IsSameSession(stale.Client, stale.Session) || SendRelease(stale.Client, ext, sc)))
                    _pressedKeys.Remove(key);
            }
            return false;
        }

        var client = _sessionClient;
        var ready = client is not null && client.State == RdpClientState.Connected && !view.IsInputLocked;

        // F9（0x78）：全屏下直接开启/切换相对鼠标模式（3D 锁视角）。
        if (virtualKey == VkF9)
        {
            if (!isDown && _localHeld.Remove(virtualKey)) return false;
            if (!ready) return false;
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

        if (!isDown)
        {
            // 初次在本地的键：重复事件与松开继续归本地，不转给远端。
            if (_localHeld.Remove(virtualKey)) return false;
            if (!_pressedKeys.TryGetValue(key, out var owner)) return false;
            if (!IsSameSession(owner.Client, owner.Session) || SendRelease(owner.Client, ext, sc))
                _pressedKeys.Remove(key);
            return true;
        }

        // 重复事件跟着初次归属走：初次在本地就继续放行本地。
        if (_localHeld.Contains(virtualKey)) return false;

        if (!ready || client is null)
        {
            // 尚未就绪 / 连接中 / 已锁定：放行本地，不抢走其他前台键。
            // 记成本地持有后，这个键的重复事件与松开都不会再转给远端。
            if (_localHeld.Count < 64) _localHeld.Add(virtualKey);
            return false;
        }

        if (_pressedKeys.TryGetValue(key, out var existing))
        {
            if (ReferenceEquals(existing.Client, client) && existing.Session == client.Session)
            {
                // 同一会话的自动重复：即使转发失败也保持远端归属，避免漏给本地。
                view.SendKey(true, ext, sc);
                return true;
            }
            // 旧目标还挂着这个键：先对旧会话补发松开，再按新会话记录，绝不交叉。
            _pressedKeys.Remove(key);
            if (IsSameSession(existing.Client, existing.Session)) SendRelease(existing.Client, ext, sc);
        }

        if (!view.SendKey(true, ext, sc))
        {
            if (_localHeld.Count < 64) _localHeld.Add(virtualKey);
            return false;
        }
        _pressedKeys[key] = (client, client.Session, virtualKey);
        return true;
    }

    private void ReleaseInput(RdpView view)
    {
        ReleasePressedKeys();
        view.ReleaseStuckButtons();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    /// <summary>
    /// 进入就绪的那一刻，把本机仍按着、但不是钩子转发的键记成本地持有：
    /// 它们的重复与松开继续归本地，避免把切进全屏前已在本机处理的键混成远端事件。
    /// 只在 UI 线程调用。
    /// </summary>
    private void SeedLocalHeldKeys()
    {
        for (var vk = 7; vk < 0xFF; vk++)
        {
            if ((GetAsyncKeyState(vk) & 0x8000) == 0) continue;
            if (IsForwardedByHook(vk)) continue;
            if (_localHeld.Count < 64) _localHeld.Add((ulong)vk);
        }
    }

    private bool IsForwardedByHook(int virtualKey)
    {
        foreach (var (_, owner) in _pressedKeys)
        {
            if (owner.VirtualKey == (ulong)virtualKey) return true;
        }
        return false;
    }

    private static bool IsSameSession(RdpEmbeddedClient client, int session) =>
        session > 0 && client.State == RdpClientState.Connected && client.Session == session;

    private static bool SendRelease(RdpEmbeddedClient client, bool extended, ushort scanCode)
    {
        try { return client.SendKey(false, extended, scanCode); }
        catch (Exception error)
        {
            FailureLog.Write("rdp-input.release-fullscreen-key", error, client.DiagnosticChannelId);
            return false;
        }
    }

    /// <summary>
    /// 幂等的接管检查：Activate() 返回、Activated、输入锁定/解锁与 Connecting→Connected 都走这里。
    /// 只有全屏窗实际位于前台、当前目标可输入、钩子安装成功时才报告键盘接管已启用。
    /// </summary>
    private void RefreshReady(RdpFullScreenWindow window, string trigger)
    {
        if (!ReferenceEquals(_fullWindow, window) || !IsFullScreen) return;
        var client = _sessionClient;
        var view = window.View;
        var hook = _kbdHook;
        if (client is null || hook is null) return;

        var wasReady = _inputReady;
        string reason;
        // 前台时先挂好钩子（连接中也能用 F11 退出）；暂不可输入时只逐键放行，不抢其他前台键。
        if (!hook.Active && !hook.Install()) reason = "hook-install-failed";
        else if (GetForegroundWindow() != window.Handle) reason = "not-foreground";
        else if (view.IsInputLocked) reason = "input-locked";
        else if (client.State != RdpClientState.Connected)
            reason = client.State is RdpClientState.Connecting or RdpClientState.Idle ? "session-connecting" : "session-not-ready";
        else reason = "ready";

        _inputReady = reason == "ready";
        if (_inputReady)
        {
            if (!wasReady)
            {
                SeedLocalHeldKeys();
                _log($"全屏键盘接管已启用（{trigger}，F11 退出）");
            }
            return;
        }
        if (wasReady || trigger is "activate-return" or "activated")
            _log($"全屏键盘暂未接管（{trigger}）：{ReadyReasonLabel(reason)}；F11 可退出");
    }

    private static string ReadyReasonLabel(string reason) => reason switch
    {
        "not-foreground" => "窗口不在前台",
        "input-locked" => "输入已锁定",
        "session-connecting" => "会话仍在连接",
        "session-not-ready" => "会话当前不可发送输入",
        "hook-install-failed" => "键盘钩子安装失败",
        _ => "就绪",
    };

    private void OnFullScreenInputLockChanged(RdpFullScreenWindow window, RdpEmbeddedClient client, bool locked)
    {
        if (!ReferenceEquals(_fullWindow, window) || !ReferenceEquals(_sessionClient, client)) return;
        _inputReady = false;
        if (locked)
        {
            // 先用原会话的客户端补发已接受按下的松开（绕过视图锁），再停住新键。
            ReleasePressedKeys();
            window.View.ReleaseStuckButtons();
            _log("全屏输入已锁定，已释放按下的键，新按键放行本地");
            return;
        }
        RefreshReady(window, "input-unlocked");
    }

    /// <summary>
    /// 对所有已接受过按下的键，向当时接受它的那个会话实例补发松开。
    /// 直接走客户端，绕过仅限制新输入的视图锁；已断开的会话只清理本地记录，不跨会话重发。
    /// </summary>
    private void ReleasePressedKeys()
    {
        if (_pressedKeys.Count == 0) return;
        var failed = 0;
        var skipped = 0;
        foreach (var (key, owner) in _pressedKeys)
        {
            if (!IsSameSession(owner.Client, owner.Session))
            {
                skipped++;
                continue;
            }
            if (!SendRelease(owner.Client, key.Extended, key.ScanCode)) failed++;
        }
        _pressedKeys.Clear();
        if (failed != 0)
            FailureLog.Write("rdp-input.release-fullscreen-incomplete", correlation: _sessionClient?.DiagnosticChannelId,
                observations: failed * 100 + skipped);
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
