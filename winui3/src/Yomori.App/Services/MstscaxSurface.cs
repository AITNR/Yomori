// -*- coding: utf-8 -*-
using System;
using System.Runtime.InteropServices;
using System.Text;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>mstscax 内嵌会话的状态。与 FreeRDP 侧的状态机分开，互不影响。</summary>
public enum MstscaxSurfaceState
{
    /// <summary>尚未创建宿主/控件。</summary>
    Idle,

    /// <summary>宿主窗口与控件已就绪，未连接。</summary>
    Hosting,

    /// <summary>已调用 Connect，等待 Connected 变真。</summary>
    Connecting,

    /// <summary>已连上。</summary>
    Connected,

    /// <summary>曾连上后断开（或连接被中断）。</summary>
    Disconnected,

    /// <summary>创建/配置/连接过程失败，<see cref="MstscaxSurface.LastError"/> 有原因。</summary>
    Failed,
}

/// <summary>一路 mstscax 会话的连接参数。密码字段只用于一次性下发，不持久化。</summary>
public sealed class MstscaxConnectOptions
{
    // 默认值取环回别名（127.0.0.2）：控件同样拒绝连向本机 127.0.0.1。
    public string Server { get; set; } = RdpTargets.DefaultHost;
    public int Port { get; set; } = 3389;
    public int DesktopWidth { get; set; } = 1280;
    public int DesktopHeight { get; set; } = 720;
    public int ColorDepth { get; set; } = 32;
    public string UserName { get; set; } = string.Empty;
    public string Domain { get; set; } = string.Empty;

    /// <summary>明文密码。只走 <c>AdvancedSettings.ClearTextPassword</c>，禁止进日志。</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>缩略显示场景：由 mstscax 本地缩放，不重协商远端分辨率。</summary>
    public bool SmartSizing { get; set; } = true;

    /// <summary>
    /// 只下发「连通必需」的四项（服务器 / 账号 / 密码 / CredSSP），
    /// 跳过分辨率、色深、SmartSizing。用于定位「某个显示参数导致连上即断」的问题。
    /// </summary>
    public bool MinimalSettings { get; set; }
}

/// <summary>
/// 一路 mstscax 内嵌会话的完整生命周期：ATL 宿主窗口 → 挂控件 → 设连接参数 → Connect →
/// 状态轮询 → Disconnect → 释放。
///
/// <para><b>与 FreeRDP 那条链的关系：</b>完全独立。本类不引用
/// <see cref="RdpEmbeddedClient"/> / <see cref="RdpD3DRenderer"/>，也不被它们引用。
/// 上层按连接方式二选一。</para>
///
/// <para><b>线程要求：</b>必须在 STA 线程创建并调用（mstscax.dll 的 ThreadingModel=Apartment），
/// 且该线程要已 <c>OleInitialize</c>。WinUI 的 UI 线程满足这两点。</para>
///
/// <para><b>画面为什么不能 SetParent 到主窗口：</b>实测过——WinUI 3 的 XAML 内容由
/// <c>Microsoft.UI.Content.DesktopChildSiteBridge</c> 经 DirectComposition 合成到整个窗口表面，
/// DWM 合成顺序压过 GDI 子窗口 Z-order，任何 WS_CHILD 放进去都不可见。所以宿主窗口必须独立，
/// 由上层将真实子窗口定位到 WinUI 视觉锚点，控件直接接收键鼠输入。</para>
/// </summary>
public sealed class MstscaxSurface : IDisposable
{
    private object? _ocx;
    private Type? _ocxType;
    private IntPtr _hostHwnd;
    private IntPtr _controlHwnd;
    private IntPtr _parentHwnd;
    private MstscaxSurfaceState _state = MstscaxSurfaceState.Idle;
    private bool _disposed;
    private bool _hasForcedFirstFrameRefresh;
    private bool _connectedEventRaised;
    private bool _connectedRefreshPending;
    private DateTime _lastParentRefreshAttemptUtc;
    private Action? _connectedDispatchSink;
    private Action<string>? _connectionLog;

    private static readonly Guid IidMsTscAxEvents = new("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");

    /// <summary>ATL ActiveX 原生宿主窗口。</summary>
    public IntPtr HostHwnd => _hostHwnd;

    /// <summary>控件自身的子窗口（类名 <c>ATL:...</c>）。仅用于诊断。</summary>
    public IntPtr ControlHwnd => _controlHwnd;

    public MstscaxSurfaceState State => _state;

    public string LastError { get; private set; } = string.Empty;

    /// <summary>实际用到的 CLSID 的 ProgID（本机可能不是最高版本）。</summary>
    public string ClsidUsed { get; private set; } = string.Empty;

    /// <summary>由 <see cref="Poll"/> 在检测到状态跃迁时触发。</summary>
    public event Action? Connected;

    /// <summary>断开时触发，参数为原因描述。</summary>
    public event Action<string>? Disconnected;

    /// <summary>最近一次 <see cref="Poll"/> 读到的断开原因码（0 = 尚未失败）。</summary>
    public int ExtendedDisconnectReason { get; private set; }

    private DateTime _lastFrameSampleUtc;
    private int _frameSampleCount;

    /// <summary>低频采样 ActiveX 子窗口，区分控件输出与 DComp 呈现问题。</summary>
    public void SampleFrame(Action<string>? log)
    {
        if (_controlHwnd == IntPtr.Zero || DateTime.UtcNow - _lastFrameSampleUtc < TimeSpan.FromSeconds(5)) return;
        _lastFrameSampleUtc = DateTime.UtcNow;
        var sample = MstscaxFrameProbe.Capture(_controlHwnd);
        _frameSampleCount++;
        Log(log, $"[mstscax-frame] sample={_frameSampleCount} hwnd=0x{_controlHwnd:X} state={_state} " +
                  $"{sample.Describe()} HasContent={sample.HasContent}");
        if (!_hasForcedFirstFrameRefresh && sample.HasContent &&
            _state is (MstscaxSurfaceState.Connecting or MstscaxSurfaceState.Connected))
        {
            _hasForcedFirstFrameRefresh = true;
            _hasForcedFirstFrameRefresh = TryRefreshParentWindow(log, "first nonblank sample");
        }
    }

    /// <summary>
    /// 诊断用：读一个 IDispatch 属性，不改变任何状态。
    /// 典型用途是 <c>DisconnectedText</c> / <c>ConnectingText</c> —— 控件自己会在这里
    /// 写出断开的原因，比 <c>ExtendedDisconnectReason</c>（实测恒为 0）有用得多。
    /// </summary>
    public object? ReadProperty(string name)
        => _ocx is null || _ocxType is null ? null : MstscaxInterop.TryGet(_ocx, _ocxType, name, null);

    private void Log(Action<string>? log, string message) => log?.Invoke(message);

    private void Fail(string reason, Action<string>? log)
    {
        LastError = reason;
        _state = MstscaxSurfaceState.Failed;
        Log(log, $"[mstscax] 失败：{reason}");
    }

    /// <summary>
    /// 建宿主窗口 + 挂 mstscax 控件。
    ///
    /// <para><paramref name="belowHwnd"/> 非零时把宿主压到该窗口之下（正常使用时传主窗口句柄，
    /// 用户就看不见这个中间窗口了）；为零时留在屏幕可见处 —— 居中于屏幕上方一点，便于调试。</para>
    /// </summary>
    public bool CreateHost(int width, int height, IntPtr belowHwnd, Action<string>? log)
    {
        if (_disposed) { return false; }
        if (_hostHwnd != IntPtr.Zero) { return true; }
        if (width <= 0 || height <= 0)
        {
            Fail($"宿主初始尺寸无效 {width}x{height}", log);
            return false;
        }
        if (belowHwnd != IntPtr.Zero && !NativeMethods.IsWindow(belowHwnd))
        {
            Fail($"宿主父窗口无效 0x{belowHwnd.ToInt64():X}", log);
            return false;
        }

        // ActiveX 需要 OLE；重复调用返回 S_FALSE(1) 也算成功
        var hrOle = NativeMethods.OleInitialize(IntPtr.Zero);
        if (hrOle != 0 && hrOle != 1)
        {
            Fail($"OleInitialize 0x{hrOle:X8}", log);
            return false;
        }

        if (!NativeMethods.AtlAxWinInit())
        {
            Fail($"AtlAxWinInit 失败 err={Marshal.GetLastWin32Error()}", log);
            return false;
        }

        // 宿主窗口的两种形态：
        //  · belowHwnd != 0 → 做成该窗口的 **WS_CHILD**。ATL 的 OLE 就地激活要求宿主是子窗口，
        //    做成顶层 WS_POPUP 会让 IOleObject::DoVerb(OLEIVERB_INPLACEACTIVATE) 返回
        //    E_UNEXPECTED(0x8000FFFF)，控件的内部会话管理器根本起不来 ——
        //    表现就是「参数能设、密码能下发、Connect() 也返回成功，但状态永远停在连接中」。
        //  · belowHwnd == 0 → 顶层无边框窗口（仅用于调试/探针）。
        uint style;
        IntPtr parent;
        if (belowHwnd != IntPtr.Zero)
        {
            // Match the working reference host styles exactly: WS_CHILD | WS_VISIBLE only.
            // WS_CLIPCHILDREN changes the host to 0x52000000 and was present in the failed build.
            style = NativeMethods.WsChild | NativeMethods.WsVisible;
            parent = belowHwnd;
        }
        else
        {
            style = NativeMethods.WsPopup | NativeMethods.WsClipChildren;
            parent = IntPtr.Zero;
        }

        // Match the working reference: WS_EX_LAYERED + WS_CHILD | WS_VISIBLE.
        // The HWND is displayed directly; no PrintWindow snapshot is used for live content.
        // ✅ 采用 castorix（微软 issue #4670 里的可运行示例）的写法：
        //    **窗口文本直接传 ProgID**，让 ATL 在 WM_CREATE 里自己把控件建出来并完成激活。
        //    先试这条路；失败再退回「空宿主 + AtlAxCreateControlEx」。
        var extendedStyle = belowHwnd != IntPtr.Zero ? NativeMethods.WsExLayered : 0u;
        var created = false;
        foreach (var (windowText, _) in MstscaxInterop.Candidates)
        {
            _hostHwnd = NativeMethods.CreateWindowExW(
                extendedStyle, NativeMethods.AtlAxWindowClass, windowText, style,
                0, 0, width, height,
                parent, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

            if (_hostHwnd == IntPtr.Zero)
            {
                Log(log, $"[mstscax] CreateWindowExW class={NativeMethods.AtlAxWindowClass} title={windowText} " +
                    $"parent=0x{belowHwnd.ToInt64():X} style=0x{style:X8} exStyle=0x{extendedStyle:X8} " +
                    $"hInstance=0 error={Marshal.GetLastWin32Error()}");
                continue;
            }

            var ctrl = FindControlWindow(_hostHwnd);
            if (ctrl != IntPtr.Zero)
            {
                _controlHwnd = ctrl;
                ClsidUsed = windowText;
                created = true;
                Log(log, $"[mstscax] ATL 自建控件成功（{windowText}）control=0x{ctrl:X} class={ClassOf(ctrl)}");
                break;
            }

            // 不是 mstscax（ATL 解析失败会回退成 WebBrowser）→ 销毁重来
            NativeMethods.DestroyWindow(_hostHwnd);
            _hostHwnd = IntPtr.Zero;
            Log(log, $"[mstscax] 窗口文本 {windowText} 未建出 mstscax，换下一个");
        }

        if (!created)
        {
            // 退回：空宿主 + AtlAxCreateControlEx
            _hostHwnd = NativeMethods.CreateWindowExW(
                extendedStyle, NativeMethods.AtlAxWindowClass, string.Empty, style,
                0, 0, width, height,
                parent, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        }

        if (_hostHwnd == IntPtr.Zero)
        {
            var parentClass = string.Empty;
            if (belowHwnd != IntPtr.Zero)
            {
                var className = new StringBuilder(128);
                NativeMethods.GetClassNameW(belowHwnd, className, className.Capacity);
                parentClass = className.ToString();
            }
            Fail($"CreateWindowEx(AtlAxWin) failed; parent=0x{belowHwnd.ToInt64():X} " +
                $"parentClass={parentClass} style=0x{style:X8} exStyle=0x{extendedStyle:X8} hInstance=0 " +
                $"error={Marshal.GetLastWin32Error()}", log);
            return false;
        }

        if (extendedStyle == NativeMethods.WsExLayered &&
            !NativeMethods.SetLayeredWindowAttributes(_hostHwnd, 0, 255, NativeMethods.LwaAlpha))
        {
            Log(log, $"[mstscax] SetLayeredWindowAttributes 失败 err={Marshal.GetLastWin32Error()}");
        }

        NativeMethods.ShowWindow(_hostHwnd, NativeMethods.SwShowNoActivate);
        Log(log, $"[mstscax] 宿主窗口 0x{_hostHwnd:X} {width}x{height} mode={(belowHwnd != IntPtr.Zero ? "layered-child" : "popup")} style=0x{style:X8} exStyle=0x{extendedStyle:X8}");

        // ① ATL 自建成功 → 直接用 AtlAxGetControl 拿控件对象
        if (created)
        {
            if (NativeMethods.AtlAxGetControl(_hostHwnd, out var ctrlUnk) == 0 && ctrlUnk != IntPtr.Zero)
            {
                _ocx = Marshal.GetObjectForIUnknown(ctrlUnk);
                Marshal.Release(ctrlUnk);
                _ocxType = _ocx?.GetType();
                Log(log, $"[mstscax] AtlAxGetControl 取到控件（{ClsidUsed}）");
            }
        }
        else if (TryCreateControlViaAtl(log))
        {
            // ② 空宿主 + AtlAxCreateControlEx（它会走完整激活流程）
            Log(log, $"[mstscax] 控件由 AtlAxCreateControlEx 创建（{ClsidUsed}）");
        }
        else
        {
            // ③ 最后回退：手工创建 + AttachControl
            _ocx = MstscaxInterop.CreateControl(out _, out var progId, log);
            if (_ocx is null)
            {
                Fail("所有 CLSID 都不可用", log);
                return false;
            }

            ClsidUsed = progId;
            _ocxType = _ocx.GetType();

            var punk = IntPtr.Zero;
            var hrAttach = -1;
            try
            {
                punk = Marshal.GetIUnknownForObject(_ocx);
                hrAttach = NativeMethods.AtlAxAttachControl(punk, _hostHwnd, IntPtr.Zero);
            }
            finally
            {
                if (punk != IntPtr.Zero) { Marshal.Release(punk); }
            }
            Log(log, $"[mstscax] 回退路径 AtlAxAttachControl => 0x{hrAttach:X8}");
        }

        if (_ocx is null)
        {
            Fail("控件创建失败", log);
            return false;
        }

        if (_controlHwnd == IntPtr.Zero) { _controlHwnd = FindControlWindow(_hostHwnd); }
        if (_controlHwnd == IntPtr.Zero)
        {
            // 诊断：把宿主下的所有子窗口打出来，看看控件窗口到底叫什么（或压根没建）
            var dumped = new System.Text.StringBuilder();
            var count = 0;
            NativeMethods.EnumChildWindows(_hostHwnd, (h, _) =>
            {
                dumped.Append($" [0x{h:X} {ClassOf(h)}]");
                count++;
                return true;
            }, IntPtr.Zero);
            Log(log, $"[mstscax] 宿主子窗口共 {count} 个:{dumped}");

            Fail("未找到 ATL: 控件窗口", log);
            return false;
        }

        NativeMethods.MoveWindow(_controlHwnd, 0, 0, width, height, true);

        if (belowHwnd != IntPtr.Zero)
        {
            // 子窗口：位置固定 (0,0)，由上层 MoveWindow 控制
            NativeMethods.MoveWindow(_hostHwnd, 0, 0, width, height, true);
        }

        _state = MstscaxSurfaceState.Hosting;
        _parentHwnd = belowHwnd;
        Log(log, $"[mstscax] 控件就绪 0x{_controlHwnd:X} class={ClassOf(_controlHwnd)}");
        SubscribeConnectionEvents(log);

        // ⚠️ 不要再手动补 DoVerb(OLEIVERB_INPLACEACTIVATE)：
        // ATL 在 CreateWindowEx 的 WM_CREATE 里已经完成激活，重复调用只会返回
        // E_UNEXPECTED(0x8000FFFF)，日志里那个可疑错误就是这里来的
        // （castorix 的示例也没有这一步）。

        return true;
    }

    /// <summary>
    /// 让 ATL 用 <c>AtlAxCreateControlEx</c> 建控件 —— 它会完整走
    /// CoCreateInstance → SetClientSite → DoVerb(OLEIVERB_INPLACEACTIVATE)。
    /// 成功时把控件 RCW 放进 <see cref="_ocx"/>。
    /// </summary>
    private bool TryCreateControlViaAtl(Action<string>? log)
    {
        foreach (var (windowText, _) in MstscaxInterop.Candidates)
        {
            IntPtr control = IntPtr.Zero;
            var iidSink = Guid.Empty;
            try
            {
                var hr = NativeMethods.AtlAxCreateControlEx(windowText, _hostHwnd, IntPtr.Zero,
                    IntPtr.Zero, out control, ref iidSink, IntPtr.Zero);

                Log(log, $"[mstscax] AtlAxCreateControlEx({windowText}) => 0x{hr:X8} control=0x{control:X}");
                if (hr != 0 || control == IntPtr.Zero) { continue; }

                _ocx = Marshal.GetObjectForIUnknown(control);
                Marshal.Release(control);
                if (_ocx is null) { continue; }

                _ocxType = _ocx.GetType();
                ClsidUsed = windowText;
                return true;
            }
            catch (Exception ex)
            {
                Log(log, $"[mstscax] AtlAxCreateControlEx({windowText}) 异常: {ex.GetType().Name} 0x{ex.HResult:X8}");
            }
        }

        return false;
    }

    /// <summary>下发连接参数。必须在 <see cref="Connect"/> 之前调用。</summary>
    public bool Configure(MstscaxConnectOptions options, Action<string>? log)
    {
        if (_ocx is null || _ocxType is null) { Fail("控件未创建", log); return false; }

        var ok = true;
        ok &= MstscaxInterop.TrySet(_ocx, _ocxType, "Server", options.Server, log);
        if (!string.IsNullOrEmpty(options.UserName))
        {
            ok &= MstscaxInterop.TrySet(_ocx, _ocxType, "UserName", options.UserName, log);
        }
        if (!string.IsNullOrEmpty(options.Domain))
        {
            ok &= MstscaxInterop.TrySet(_ocx, _ocxType, "Domain", options.Domain, log);
        }
        ok &= MstscaxInterop.TrySet(_ocx, _ocxType, "ColorDepth", options.ColorDepth, log);

        // ⚠️ DesktopWidth/DesktopHeight 在**主对象**上，不在 AdvancedSettings 上。
        // 实测 AdvancedSettings 设这两个会得到 DISP_E_UNKNOWNNAME(0x80020006)。
        if (!options.MinimalSettings)
        {
            ok &= MstscaxInterop.TrySet(_ocx, _ocxType, "DesktopWidth", options.DesktopWidth, log);
            ok &= MstscaxInterop.TrySet(_ocx, _ocxType, "DesktopHeight", options.DesktopHeight, log);
        }

        // AdvancedSettings 是另一个对象，单独取
        var advanced = MstscaxInterop.TryGet(_ocx, _ocxType, "AdvancedSettings", log);
        if (advanced is null)
        {
            Fail("取不到 AdvancedSettings", log);
            return false;
        }

        var advType = advanced.GetType();
        ok &= MstscaxInterop.TrySet(advanced, advType, "RDPPort", options.Port, log);
        if (!options.MinimalSettings)
        {
            ok &= MstscaxInterop.TrySet(advanced, advType, "SmartSizing", options.SmartSizing, log);
        }

        // ⚠️ 必须开 CredSSP：关着的时候，要求 NLA 的服务器即使连上也只给一片空白
        // （社区经验 + 本机实测白屏都指向这一点）。
        ok &= MstscaxInterop.TrySet(advanced, advType, "EnableCredSspSupport", true, log);

        // 认证级别与 FullScreen 暂时都不设 ——
        // 23:07 那次「会话真的建出来了（zdh ID 2）」用的就是这套最小配置，
        // 之后加上 AuthenticationLevel / FullScreen 反而连不上了，先回退定位。
        // ok &= MstscaxInterop.TrySet(advanced, advType, "AuthenticationLevel", 0, log);
        // ok &= MstscaxInterop.TrySet(_ocx, _ocxType, "FullScreen", false, log);

        // 凭据：只走内存，绝不写日志（日志里只记「已设置/未设置」）
        if (!string.IsNullOrEmpty(options.Password))
        {
            // 密码只能通过非脚本接口的 vtable 下发 —— IDispatch 上的 ClearTextPassword
            // 返回 DISP_E_UNKNOWNNAME，设不了。
            var pwOk = MstscaxInterop.TrySetClearTextPassword(_ocx, options.Password, log);
            ok &= pwOk;
        }

        Log(log, $"[mstscax] 参数下发 {(ok ? "完成" : "部分失败")}：{options.Server}:{options.Port} " +
                 $"{options.DesktopWidth}x{options.DesktopHeight} smartSizing={options.SmartSizing}");

        // 回读校验：IDispatch 调用返回成功不代表控件真的接受了。
        // 若这里读回空串，说明控件根本没被激活，后续 Connect 是空转。
        var serverBack = MstscaxInterop.TryGet(_ocx, _ocxType, "Server", null) as string;
        var userBack = MstscaxInterop.TryGet(_ocx, _ocxType, "UserName", null) as string;
        var credSspBack = MstscaxInterop.TryGet(advanced, advType, "EnableCredSspSupport", null);
        Log(log, $"[mstscax] 回读 Server='{serverBack}' UserName='{userBack}' EnableCredSspSupport={credSspBack}");

        return ok;
    }

    private void SubscribeConnectionEvents(Action<string>? log)
    {
        if (_ocx is null) return;
        try
        {
            _connectionLog = log;
            _connectedDispatchSink = OnConnectedDispatch;
            ComEventsHelper.Combine(_ocx, IidMsTscAxEvents, 2, _connectedDispatchSink);
            Log(log, "[mstscax] 已订阅 OnConnected 事件");
        }
        catch (Exception ex)
        {
            _connectedDispatchSink = null;
            _connectionLog = null;
            Log(log, $"[mstscax] OnConnected 事件订阅失败 0x{ex.HResult:X8}");
        }
    }

    private void OnConnectedDispatch()
    {
        if (_disposed) return;
        _connectedEventRaised = true;
        _connectedRefreshPending = true;
        _state = MstscaxSurfaceState.Connected;
        Log(_connectionLog, "[mstscax] 收到 OnConnected 事件");
        Connected?.Invoke();
    }

    private bool TryRefreshParentWindow(Action<string>? log, string reason)
    {
        var parent = _parentHwnd;
        if (DateTime.UtcNow - _lastParentRefreshAttemptUtc < TimeSpan.FromSeconds(1) ||
            parent == IntPtr.Zero || _hostHidden || _lastHostBounds is null ||
            NativeMethods.IsIconic(parent) || !NativeMethods.IsWindowVisible(_hostHwnd) ||
            !NativeMethods.GetWindowRect(parent, out var rect)) return false;

        // The reference refreshes the top-level WinUI window that owns the layered child.
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 1 || height <= 1) return false;

        _lastParentRefreshAttemptUtc = DateTime.UtcNow;
        const uint flags = NativeMethods.SwpNoZOrder | NativeMethods.SwpNoMove |
                           NativeMethods.SwpNoActivate | NativeMethods.SwpFrameChanged;
        var shrinkOk = NativeMethods.SetWindowPos(parent, IntPtr.Zero, 0, 0, width - 1, height - 1, flags);
        var shrinkError = shrinkOk ? 0 : Marshal.GetLastWin32Error();
        var restoreOk = NativeMethods.SetWindowPos(parent, IntPtr.Zero, 0, 0, width, height, flags);
        var restoreError = restoreOk ? 0 : Marshal.GetLastWin32Error();
        Log(log, $"[mstscax] parent refresh hwnd=0x{parent:X} reason={reason} shrink={shrinkOk} ({shrinkError}) restore={restoreOk} ({restoreError})");
        return true;
    }

    /// <summary>发起连接。成功后 <see cref="State"/> 为 <see cref="MstscaxSurfaceState.Connecting"/>，
    /// 真正连上要靠 <see cref="Poll"/> 观测。</summary>
    public bool Connect(Action<string>? log)
    {
        if (_ocx is null || _ocxType is null) { Fail("控件未创建", log); return false; }

        _connectedEventRaised = false;
        _connectedRefreshPending = false;
        _hasForcedFirstFrameRefresh = false;
        if (!MstscaxInterop.TryCall(_ocx, _ocxType, "Connect", null, log))
        {
            Fail("Connect 调用失败", log);
            return false;
        }

        _state = _connectedEventRaised ? MstscaxSurfaceState.Connected : MstscaxSurfaceState.Connecting;
        Log(log, _connectedEventRaised
            ? "[mstscax] Connect 调用期间已触发 OnConnected"
            : "[mstscax] 已发起连接，等待 Connected");
        return true;
    }

    /// <summary>
    /// 由外部 1Hz 节拍调用。
    ///
    /// <para><b>⚠️ 不要用 <c>Connected</c> 属性判断连接成功。</b>
    /// 实测（本机 mstscax .12）：连一个**保证不可达**的地址（192.0.2.1）时
    /// <c>Connected</c> 照样返回 <c>Int16 2</c>，与本机真实连接时无差别 ——
    /// 该属性在本版本上不是可靠的成功信号。改用 <c>ExtendedDisconnectReason</c>
    /// （0 表示尚未失败，非 0 表示已失败）作为失败判据；成功判据待事件订阅（见 P1 遗留项）。</para>
    /// </summary>
    public void Poll(Action<string>? log = null)
    {
        if (_disposed || _ocx is null || _ocxType is null) { return; }

        var reasonRaw = MstscaxInterop.TryGet(_ocx, _ocxType, "ExtendedDisconnectReason", null);
        var reason = reasonRaw is short s ? s : (reasonRaw is int i ? i : 0);
        ExtendedDisconnectReason = reason;

        if (_state == MstscaxSurfaceState.Connecting && reason != 0)
        {
            _state = MstscaxSurfaceState.Failed;
            LastError = $"连接失败（ExtendedDisconnectReason={reason}）";
            Log(log, $"[mstscax] {LastError}");
            Disconnected?.Invoke(LastError);
        }
    }

    /// <summary>主动断开。保留宿主与控件，可以再次 <see cref="Connect"/>。</summary>
    public void Disconnect(Action<string>? log)
    {
        if (_ocx is null || _ocxType is null) { return; }

        _connectedRefreshPending = false;
        MstscaxInterop.TryCall(_ocx, _ocxType, "Disconnect", null, log);
        if (_state is MstscaxSurfaceState.Connected or MstscaxSurfaceState.Connecting)
        {
            _state = MstscaxSurfaceState.Disconnected;
            Disconnected?.Invoke("主动断开");
        }
    }

    private (int X, int Y, int Width, int Height)? _lastHostBounds;
    private bool _hostHidden;

    public void SetWindowBounds(int x, int y, int width, int height, bool visible)
    {
        if (_hostHwnd == IntPtr.Zero) return;
        if (!visible || width <= 0 || height <= 0)
        {
            if (!_hostHidden)
            {
                NativeMethods.ShowWindow(_hostHwnd, 0);
                _hostHidden = true;
            }
            return;
        }

        var bounds = (X: x, Y: y, Width: width, Height: height);
        if (_lastHostBounds != bounds)
        {
            // 宿主坐标相对于主窗口，控件坐标相对于宿主。
            // 同一次同步只移动宿主一次，避免随后的尺寸更新将宿主移回 (0, 0)。
            if (!NativeMethods.MoveWindow(_hostHwnd, x, y, width, height, true)) return;

            if ((_lastHostBounds is not { } previous || previous.Width != width || previous.Height != height) &&
                _controlHwnd != IntPtr.Zero)
            {
                NativeMethods.MoveWindow(_controlHwnd, 0, 0, width, height, true);
            }
            _lastHostBounds = bounds;
        }

        if (_hostHidden)
        {
            NativeMethods.ShowWindow(_hostHwnd, NativeMethods.SwShowNoActivate);
            _hostHidden = false;
        }

        if (_connectedRefreshPending)
        {
            _connectedRefreshPending = false;
            _connectedRefreshPending = !TryRefreshParentWindow(_connectionLog, "OnConnected");
        }
    }

    private static bool ToBool(object? value) => value switch
    {
        null => false,
        bool b => b,
        short s => s != 0,
        int i => i != 0,
        _ => false,
    };

    private static IntPtr FindControlWindow(IntPtr host)
    {
        var found = IntPtr.Zero;
        NativeMethods.EnumChildWindows(host, (h, _) =>
        {
            if (ClassOf(h).StartsWith(MstscaxInterop.ControlClassPrefix, StringComparison.Ordinal))
            {
                found = h;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static string ClassOf(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) { return string.Empty; }
        var sb = new StringBuilder(256);
        NativeMethods.GetClassNameW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;

        if (_ocx is not null)
        {
            if (_connectedDispatchSink is not null)
            {
                try { ComEventsHelper.Remove(_ocx, IidMsTscAxEvents, 2, _connectedDispatchSink); } catch { }
                _connectedDispatchSink = null;
                _connectionLog = null;
            }
            try { MstscaxInterop.TryCall(_ocx, _ocx.GetType(), "Disconnect", null, null); } catch { }
        }

        // 断开是异步的：立刻 DestroyWindow 会让 mstscax 来不及回收内部线程与 GDI 对象。
        // 实测不等这一下，句柄数会残留数百个。
        System.Threading.Thread.Sleep(600);

        // 先销毁宿主：控件的子窗口随父窗口一起销毁
        if (_hostHwnd != IntPtr.Zero)
        {
            NativeMethods.DestroyWindow(_hostHwnd);
            _hostHwnd = IntPtr.Zero;
            _controlHwnd = IntPtr.Zero;
        }

        if (_ocx is not null)
        {
            try
            {
                if (Marshal.IsComObject(_ocx)) { Marshal.ReleaseComObject(_ocx); }
            }
            catch { }
            _ocx = null;
        }

        _ocxType = null;
        _state = MstscaxSurfaceState.Idle;

        // RCW 释放后底层 COM 对象仍要等终结器，催一下才看得到句柄回落
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}
