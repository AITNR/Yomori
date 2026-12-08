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
    private const int VkF11 = 0x7A;

    /// <summary>全局唯一的「当前全屏者」。页面被导航重建后新实例也能把旧的全屏收掉。</summary>
    private static MstscaxFullScreenCoordinator? s_active;

    private readonly Action<string> _log;
    private readonly Action<bool>? _onStateChanged;

    private LowLevelKeyboardHook? _kbdHook;
    private MstscaxOverlayWindow? _overlay;
    private IMstscaxSurface? _surface;
    private readonly Dictionary<int, int> _pressedKeys = new();
    private bool _exitQueued;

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
    public bool Enter(IntPtr hostHwnd, int remoteWidth, int remoteHeight, IMstscaxSurface? surface = null)
    {
        if (IsFullScreen)
        {
            return true;
        }

        // 同一时刻只允许一个全屏：换一条通道再点全屏时，先把前一个收掉
        if (s_active is { } other && !ReferenceEquals(other, this))
        {
            other.Exit();
        }

        if (App.MainWindow is not { } window)
        {
            _log("主窗口还没就绪，无法进入全屏。");
            return false;
        }

        if (hostHwnd == IntPtr.Zero)
        {
            _log("画面还没连上，无法全屏。");
            return false;
        }

        var overlay = new MstscaxOverlayWindow(_log);
        if (!overlay.Show(window.NativeHandle, hostHwnd, remoteWidth, remoteHeight))
        {
            overlay.Dispose();
            _log("全屏窗口创建失败，画面保持内嵌显示。");
            return false;
        }

        _overlay = overlay;
        _surface = surface;
        overlay.Deactivated += ReleaseKeys;
        overlay.CloseRequested += QueueExit;
        _kbdHook ??= new LowLevelKeyboardHook(Intercept, _log);
        _kbdHook.Install();

        IsFullScreen = true;
        s_active = this;
        _onStateChanged?.Invoke(true);
        _log($"mstscax 画面进入独立全屏窗口（远端 {remoteWidth}x{remoteHeight}，F11 退出）");
        return true;
    }

    /// <summary>退出全屏：宿主还回主窗口，销毁全屏窗口。主窗口本身没被改过，不用恢复。</summary>
    public void Exit()
    {
        if (!IsFullScreen) return;
        IsFullScreen = false;
        _exitQueued = false;

        // 钩子纪律：先摘钩子，再动窗口
        _kbdHook?.Remove();
        _kbdHook = null;
        ReleaseKeys();
        _surface = null;

        _overlay?.Dispose();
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
        if (virtualKey == VkF11)
        {
            if (isDown) QueueExit();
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
        if (_exitQueued || _overlay is not { } overlay || App.MainWindow is not { } main) return;
        _exitQueued = main.DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(overlay, _overlay)) Exit();
        });
    }

    private void ReleaseKeys()
    {
        foreach (var (scan, vk) in _pressedKeys) _surface?.SendKey(vk, scan, false, 0, null);
        _pressedKeys.Clear();
    }

    public void Dispose() => Exit();
}
