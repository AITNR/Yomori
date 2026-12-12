// -*- coding: utf-8 -*-
using System;

namespace Yomori.Services;

/// <summary>
/// 一路 RDP 画面在**主控进程**里的抽象。
///
/// <para>存在两个实现：</para>
/// <list type="number">
/// <item><see cref="MstscaxSurface"/> —— 进程内直接承载 ActiveX 控件（历史实现，现作为诊断兜底）；</item>
/// <item><see cref="RemoteMstscaxSurface"/> —— 控件跑在独立的通道宿主进程里，本进程只做指令转发。</item>
/// </list>
///
/// <para><b>为什么需要这一层：</b>同一进程并存两个 mstscax 实例会让控件自身的渲染线程跳到空指针
/// （2026-11-29 两份转储栈逐帧一致，<c>rip=0</c>），单实例则稳定。页面代码不应关心控件到底在哪，
/// 只对着本接口说话；切换承载方式时只需替换工厂里的实现。</para>
/// </summary>
public interface IMstscaxSurface : IDisposable
{
    /// <summary>
    /// ATL ActiveX 宿主窗口句柄（控件挂载点）。远程实现下跨进程只用于诊断，主控不建立父子关系；
    /// 纹理形态下它是外层容器里的子窗口，**不是**捕获目标（见 <see cref="CaptureHwnd"/>）。
    /// </summary>
    IntPtr HostHwnd { get; }

    /// <summary>ActiveX 控件的窗口句柄。</summary>
    IntPtr ControlHwnd { get; }

    /// <summary>
    /// 纹理模式下可用于 <c>Windows.Graphics.Capture</c> 的**外层顶层容器**句柄
    /// （普通 STATIC 窗口，ATL 宿主是它的子窗口）；
    /// 原生子窗口实现返回 <see cref="IntPtr.Zero"/>。
    /// </summary>
    IntPtr CaptureHwnd { get; }

    /// <summary>是否纹理模式（宿主窗口 DWM 隐身、画面经 WGC 取走）。</summary>
    bool IsCapturePresentation { get; }

    MstscaxSurfaceState State { get; }

    bool IsLoginComplete { get; }

    string LastError { get; }

    /// <summary>本机输入是否仍能送进画面（false = 已锁定）。</summary>
    bool InputEnabled { get; }

    /// <summary>下发给远端的桌面宽度。</summary>
    int DesktopWidth { get; }

    /// <summary>下发给远端的桌面高度。</summary>
    int DesktopHeight { get; }

    event Action? Connected;

    event Action? LoginCompleted;

    event Action<string>? Disconnected;

    /// <summary>
    /// 建立承载。进程内实现会真的创建窗口；远程实现会拉起宿主进程并完成管道握手。
    /// </summary>
    /// <param name="width">初始客户区宽（远程实现忽略，宿主自按通道配置建窗）。</param>
    /// <param name="height">初始客户区高。</param>
    /// <param name="belowHwnd">主控窗口句柄：进程内实现用作父窗口；远程实现仅用于坐标换算。</param>
    /// <param name="log">运行日志。</param>
    bool CreateHost(int width, int height, IntPtr belowHwnd, Action<string>? log);

    bool Configure(MstscaxConnectOptions options, Action<string>? log);

    bool Connect(Action<string>? log);

    /// <summary>状态轮询。远程实现为空实现——状态由宿主动推送。</summary>
    void Poll(Action<string>? log = null);

    void Disconnect(Action<string>? log);

    /// <summary>关闭这一路：断开并释放承载。</summary>
    void CloseSession(Action<string>? log);

    bool SetInputEnabled(bool enabled, Action<string>? log);

    /// <summary>
    /// 摆放画面。入参是**主控窗口客户区坐标**，远程实现会换算成屏幕坐标下发。
    /// </summary>
    void SetWindowBounds(int x, int y, int width, int height, bool visible);

    /// <summary>宿主被外部搬动过之后清掉位置缓存，强制下一次重设。</summary>
    void InvalidateBoundsCache();

    /// <summary>
    /// 弹窗即将弹出：先隐藏宿主窗口并记住当前矩形。
    ///
    /// <para>原生子窗口恒在 XAML 之上，不藏起来对话框会被画面压住（airspace）。</para>
    /// </summary>
    void SuspendForDialog();

    /// <summary>弹窗已关闭：把宿主窗口放回原处。</summary>
    void ResumeFromDialog();

    /// <summary>首帧判定用的采样（进程内实现会真的抓帧；远程实现由宿主上报替代）。</summary>
    void SampleFrame(Action<string>? log);

    /// <summary>诊断用：读一个 IDispatch 属性。远程实现返回 null。</summary>
    object? ReadProperty(string name);

    /// <summary>请求远端按新尺寸重新协商分辨率。</summary>
    bool TryUpdateSessionDisplay(int width, int height, Action<string>? log);

    /// <summary>
    /// 按通道静音：只让这台机器不出这条通道的声音，远端照常发声。
    ///
    /// <para>只有「一通道一宿主进程」的形态能真正做到 —— WASAPI 音频会话按进程归属，
    /// 进程内多路共用一个会话，静一路就是全静。</para>
    /// </summary>
    bool SetLocalMuted(bool muted, Action<string>? log);

    // ---------------- 定向输入（纹理模式） ----------------
    //
    // 纹理模式的宿主窗口对用户不可见、也没有前台焦点，用户不可能直接操作它。
    // 这三个方法把 XAML 上的输入按「有效内容矩形」换算后交给宿主，由宿主 PostMessage
    // 到控件 HWND。原生子窗口实现可以返回 false（它本来就能直接接收键鼠）。

    /// <summary>投递一次指针事件。<paramref name="normalizedX"/>/<paramref name="normalizedY"/> 为 0..1。</summary>
    bool SendPointer(string action, string? button, double normalizedX, double normalizedY, int delta,
        Action<string>? log);

    /// <summary>投递一次按键（<paramref name="down"/> = false 为抬起）。</summary>
    bool SendKey(int virtualKey, int scanCode, bool down, int modifiers, Action<string>? log);

    /// <summary>投递一段文本（按 WM_CHAR）。</summary>
    bool SendText(string text, Action<string>? log);
}
