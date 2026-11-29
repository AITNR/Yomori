// -*- coding: utf-8 -*-
using System;
using Microsoft.UI.Windowing;
using Yomori.Services;

namespace Yomori.Views;

/// <summary>
/// mstscax 画面的「全屏」编排。
///
/// <para><b>为什么不能像 FreeRDP 那样开第二个窗口：</b>mstscax 的宿主必须是主窗口的
/// <c>WS_CHILD</c> —— 一旦离开主窗口，OLE 就地激活就失败（<c>DoVerb</c> 返
/// <c>E_UNEXPECTED</c>），控件状态永远停在「连接中」。所以全屏只能是
/// **主窗口切 FullScreen presenter**，画面宿主随页面布局一起铺满。</para>
///
/// <para><b>纪律：</b></para>
/// <list type="bullet">
/// <item>全局只允许一个全屏者（<see cref="s_active"/>）：切到另一条通道再点全屏时先收掉前一个；</item>
/// <item>全屏期间不落盘窗口几何（<see cref="MainWindow.SuppressPlacementPersist"/>），
///       否则全屏尺寸会被当成正常窗口尺寸写进 config.json，下次启动窗口比屏幕还大；</item>
/// <item>F11 用 <c>WH_KEYBOARD_LL</c> 接 —— 焦点在原生控件窗口上，XAML 收不到这个键；</item>
/// <item>页面离开前必须 <see cref="Exit"/>：主窗口不能带着全屏状态被销毁。</item>
/// </list>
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
    public bool Enter(IntPtr hostHwnd, int remoteWidth, int remoteHeight)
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
        if (!IsFullScreen)
        {
            return;
        }

        // 钩子纪律：先摘钩子，再动窗口
        _kbdHook?.Remove();
        _kbdHook = null;

        _overlay?.Dispose();
        _overlay = null;

        IsFullScreen = false;
        if (ReferenceEquals(s_active, this))
        {
            s_active = null;
        }

        // 页面据此把宿主重新摆回画面区（reparent 回来时位置是旧值）
        _onStateChanged?.Invoke(false);
        _log("mstscax 画面退出全屏，已交回内嵌显示");
    }

    /// <summary>
    /// LL 钩子回调（UI 线程）。只吃 F11 —— 其余按键全部放行给原生控件，
    /// 画面自己就在接收输入，这里不需要转投。
    /// </summary>
    private bool Intercept(ulong virtualKey, ushort scanCode, bool extended, bool isDown)
    {
        if (!IsFullScreen || virtualKey != VkF11)
        {
            return false;
        }

        if (isDown)
        {
            Exit();
        }

        return true;
    }

    public void Dispose() => Exit();
}
