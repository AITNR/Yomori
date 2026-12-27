// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Yomori.Models;
using Microsoft.UI.Windowing;
using Yomori.Services;

namespace Yomori.Views;

/// <summary>
/// 在独立全屏窗口中托管原生 mstscax 子窗口，并接管前台键盘输入。
/// </summary>
internal sealed class MstscaxFullScreenCoordinator : IDisposable
{
    private const int VkF9 = 0x78;
    private const int VkF11 = 0x7A;

    /// <summary>全局唯一的「当前全屏者」。页面被导航重建后新实例也能把旧的全屏收掉。</summary>
    private static MstscaxFullScreenCoordinator? s_active;

    private readonly Action<string> _log;
    private readonly Action<bool>? _onStateChanged;

    private LowLevelKeyboardHook? _kbdHook;
    private MstscaxOverlayWindow? _overlay;
    private IMstscaxSurface? _surface;
    private string? _diagnosticId;
    private readonly Dictionary<int, int> _pressedKeys = new();
    private bool _exitQueued;
    private bool _overlayShown;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <param name="log">写运行日志。</param>
    /// <param name="onStateChanged">全屏状态变化（true = 已进入），页面据此收起 / 恢复周围布局。</param>
    public MstscaxFullScreenCoordinator(Action<string> log, Action<bool>? onStateChanged = null)
    {
        _log = log ?? (_ => { });
        _onStateChanged = onStateChanged;
    }

    public bool IsFullScreen { get; private set; }

    /// <summary>
    /// 退出当前正在全屏的那一路（没有则什么也不做）。
    ///
    /// <para>给「关闭窗口 / 切页 / 断开」这些**不在画面页里**的路径用：
    /// 主窗口带着全屏 presenter 去弹确认框，对话框会显示不正常（点关闭像没反应）。</para>
    /// </summary>
    public static void ExitActive() => s_active?.Exit();

    public void Toggle()
    {
        // 进入需要宿主句柄与远端尺寸，由调用方直接调 Enter(...)；这里只负责退出这一半
        if (IsFullScreen)
        {
            Exit();
        }
    }

    /// <summary>
    /// 进入全屏：新建一个独立的无边框全屏窗口，把 mstscax 的宿主 reparent 进去。
    ///
    /// <para><b>主窗口不动</b> —— 不切 presenter、不改尺寸，导航栏和工具栏都保持原样，
    /// 全屏窗口盖在最上层，像播放视频那样。</para>
    /// </summary>
    /// <param name="hostHwnd">mstscax 的宿主窗口（会被搬进全屏窗口）。</param>
    /// <param name="remoteWidth">远端桌面宽（通道配置的分辨率）。</param>
    /// <param name="remoteHeight">远端桌面高。</param>
    public bool Enter(IntPtr hostHwnd, int remoteWidth, int remoteHeight, IMstscaxSurface? surface = null,
        string? diagnosticId = null)
    {
        if (IsFullScreen)
        {
            return _overlayShown;
        }

        _diagnosticId = diagnosticId ?? Guid.NewGuid().ToString("N")[..12];
        RelativeMouseController.Instance.Exit(null);
        // 同一时刻只允许一个全屏：换一条通道再点全屏时，先把前一个收掉
        if (s_active is { } other && !ReferenceEquals(other, this))
        {
            other.Exit();
            if (other.IsFullScreen)
            {
                FailureLog.Write("mstscax-fullscreen.previous-close-pending", correlation: _diagnosticId);
                _log("上一条通道的全屏窗口退出尚未完成，请重试退出后再切换。");
                return false;
            }
        }

        if (App.MainWindow is not { } window)
        {
            FailureLog.Write("mstscax-fullscreen.main-window-unavailable", correlation: _diagnosticId);
            _log("主窗口还没就绪，无法进入全屏。");
            return false;
        }

        if (hostHwnd == IntPtr.Zero)
        {
            FailureLog.Write("mstscax-fullscreen.host-unavailable", correlation: _diagnosticId);
            _log("画面还没连上，无法全屏。");
            return false;
        }

        var overlay = new MstscaxOverlayWindow(_log, _diagnosticId);
        var shown = overlay.Show(window.NativeHandle, hostHwnd, remoteWidth, remoteHeight);
        if (!shown && overlay.TryClose())
        {
            _log("全屏窗口创建失败，画面保持内嵌显示。");
            return false;
        }

        _overlay = overlay;
        _surface = shown ? surface : null;
        _overlayShown = shown;
        overlay.Deactivated += () =>
        {
            RelativeMouseController.Instance.ExitIfWindow(overlay.Hwnd, null);
            ReleaseKeys();
        };
        overlay.CloseRequested += QueueExit;
        IsFullScreen = true;
        s_active = this;

        if (!shown)
        {
            FailureLog.Write("mstscax-fullscreen.open-rollback-pending", correlation: _diagnosticId);
            _log("全屏打开失败且窗口清理尚未完成，请重试退出全屏。");
            return false;
        }

        _kbdHook = new LowLevelKeyboardHook(Intercept, _log, _diagnosticId);
        _kbdHook.Install();
        _onStateChanged?.Invoke(true);
        _log($"mstscax 画面进入独立全屏窗口（远端 {remoteWidth}x{remoteHeight}，F11 退出）");
        return true;
    }

    /// <summary>退出全屏：宿主还回主窗口，销毁全屏窗口。主窗口本身没被改过，不用恢复。</summary>
    public void Exit()
    {
        if (!IsFullScreen) return;
        _exitQueued = false;

        // 钩子纪律：先摘钩子，再动窗口
        if (_overlay is { } activeOverlay)
        {
            RelativeMouseController.Instance.ExitIfWindow(activeOverlay.Hwnd, null);
        }
        var hadKeyboardHook = _kbdHook?.Active == true;
        _kbdHook?.Remove();
        ReleaseKeys();
        if (_overlay is { } overlay && !overlay.TryClose())
        {
            if (hadKeyboardHook) _kbdHook?.Install();
            FailureLog.Write("mstscax-fullscreen.close-pending", correlation: _diagnosticId);
            _log("全屏窗口退出尚未完成，请重试。");
            return;
        }

        IsFullScreen = false;
        _overlayShown = false;
        _kbdHook = null;
        _surface = null;
        _overlay = null;

        if (ReferenceEquals(s_active, this))
        {
            s_active = null;
        }

        // 页面据此把宿主重新摆回画面区（reparent 回来时位置是旧值）
        _onStateChanged?.Invoke(false);
        _log("mstscax 画面退出全屏，已交回内嵌显示");
    }

    private bool Intercept(ulong virtualKey, ushort scanCode, bool extended, bool isDown)
    {
        if (!IsFullScreen || _overlay is not { } overlay || GetForegroundWindow() != overlay.Hwnd) return false;
        if (virtualKey == 0x77 && isDown && Yomori.Services.CodexObservationGuard.StopAutomation()) return true;
        if (virtualKey == VkF11)
        {
            if (isDown) QueueExit();
            return _exitQueued;
        }
        if (virtualKey == VkF9)
        {
            if (isDown && _diagnosticId is { Length: > 0 } channelId && App.MainWindow is { } main)
            {
                main.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!IsFullScreen || !ReferenceEquals(overlay, _overlay)) return;
                    if (_surface is not { State: MstscaxSurfaceState.Connected, InputEnabled: true }) return;
                    RelativeMouseController.Instance.Toggle(
                        channelId,
                        overlay.Hwnd,
                        main.DispatcherQueue,
                        canStayActive: () => IsFullScreen && ReferenceEquals(overlay, _overlay) &&
                            _surface is { State: MstscaxSurfaceState.Connected, InputEnabled: true });
                });
            }
            return true;
        }

        if (_surface is not { State: MstscaxSurfaceState.Connected, InputEnabled: true } surface) return false;
        var (code, isExtended) = RdpInputMapper.MapKey(scanCode, extended, virtualKey);
        if (code == 0) return false;
        var scan = isExtended ? code | 0xE000 : code;
        if (!isDown && !_pressedKeys.ContainsKey(scan)) return false;
        if (!surface.SendKey((int)virtualKey, scan, isDown, 0, _log)) return false;
        if (isDown) _pressedKeys[scan] = (int)virtualKey;
        else _pressedKeys.Remove(scan);

        return true;
    }

    private void QueueExit()
    {
        if (_exitQueued || _overlay is not { } overlay) return;
        if (App.MainWindow is not { } main)
        {
            _kbdHook?.ReportExitDispatchRejected();
            return;
        }
        _exitQueued = main.DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(overlay, _overlay)) Exit();
        });
        if (!_exitQueued) _kbdHook?.ReportExitDispatchRejected();
    }

    private void ReleaseKeys()
    {
        var failed = 0;
        foreach (var (scan, vk) in _pressedKeys)
        {
            try { if (_surface?.SendKey(vk, scan, false, 0, null) != true) failed++; }
            catch (Exception error)
            {
                failed++;
                FailureLog.Write("mstscax-fullscreen.release-key", error, _diagnosticId);
            }
        }
        _pressedKeys.Clear();
        if (failed > 0)
            FailureLog.Write("mstscax-fullscreen.release-incomplete", correlation: _diagnosticId, observations: failed);
    }

    public void Dispose() => Exit();
}
