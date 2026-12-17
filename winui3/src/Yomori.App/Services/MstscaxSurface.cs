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
/// 宿主窗口的呈现形态。
/// </summary>
public enum MstscaxPresentation
{
    /// <summary>
    /// 原生子窗口：宿主以主控窗口为父窗口创建（WS_CHILD），控件直接接收键鼠 ——
    /// 现有 <see cref="ClientModes.Mstscax"/> 用的就是这种。
    /// </summary>
    ChildWindow,

    /// <summary>
    /// 纹理模式：两层窗口 —— 外层是无边框顶层容器（普通 <c>STATIC</c>，不占任务栏、无 owner），
    /// 创建后立刻用 <c>DWMWA_CLOAK</c> 隐身，主控用 Windows.Graphics.Capture 采它的画面；
    /// 内层是 ATL 宿主，作为容器的 <c>WS_CHILD | WS_VISIBLE</c> 子窗口承载控件
    /// （ATL 的 OLE 就地激活只接受子窗口）。
    /// <para>窗口仍处于「可见」状态（连接要求），只是 DWM 不把它画到桌面上。</para>
    /// </summary>
    CaptureTopLevel,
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
public sealed class MstscaxSurface : IMstscaxSurface, IDisposable
{
    private object? _ocx;
    private Type? _ocxType;

    /// <summary>
    /// ATL ActiveX 宿主窗口（类 <c>AtlAxWin</c>）。
    /// 原生子窗口形态与调试弹窗形态下它就是根窗口；纹理形态下它是**外层容器里的 WS_CHILD 子窗口**，
    /// 控件挂载、<c>AtlAxGetControl</c>、EnableWindow 都走它。
    /// </summary>
    private IntPtr _hostHwnd;

    /// <summary>
    /// 纹理形态专用的外层顶层容器（普通 <c>STATIC</c>，无边框、不占任务栏）。
    ///
    /// <para><b>为什么必须多这一层：</b>ATL 的 OLE 就地激活要求宿主是子窗口；把
    /// <c>AtlAxWin</c> 直接建成顶层 <c>WS_POPUP</c>，<c>DoVerb(OLEIVERB_INPLACEACTIVATE)</c>
    /// 会返回 <c>E_UNEXPECTED(0x8000FFFF)</c>，表现为「参数能设、Connect 也返回成功、
    /// 状态却永远停在连接中」。所以外层只做「普通顶层容器」，ATL 在那个容器里当子窗口。</para>
    ///
    /// <para>DWM cloak、显隐、WGC 捕获都作用在这一层；其他形态该字段恒为 0。</para>
    /// </summary>
    private IntPtr _containerHwnd;

    private IntPtr _controlHwnd;
    private IntPtr _captureInputHwnd;
    private int _captureMouseButtons;
    private readonly string? _diagnosticChannelId;
    private readonly FailureLog.RepeatedStatus _inputClientRect = new("mstscax-input.get-client-rect");
    private readonly FailureLog.RepeatedStatus _inputClientToScreen = new("mstscax-input.client-to-screen");
    private readonly FailureLog.RepeatedStatus _inputScreenToClient = new("mstscax-input.screen-to-client");
    private readonly FailureLog.RepeatedStatus _inputPointer = new("mstscax-input.post-pointer");
    private readonly FailureLog.RepeatedStatus _inputPointerUp = new("mstscax-input.post-pointer-up");
    private readonly FailureLog.RepeatedStatus _inputKeyDown = new("mstscax-input.post-key-down");
    private readonly FailureLog.RepeatedStatus _inputKeyUp = new("mstscax-input.post-key-up");
    private readonly FailureLog.RepeatedStatus _inputKeyMapping = new("mstscax-input.map-key");
    private readonly FailureLog.RepeatedStatus _inputKeyInterface = new("mstscax-input.query-send-keys");
    private readonly FailureLog.RepeatedStatus _inputSendKeys = new("mstscax-input.com-send-keys");
    private IntPtr _parentHwnd;
    private bool _isLayeredChild;
    private bool _stealthHidden;
    private MstscaxSurfaceState _state = MstscaxSurfaceState.Idle;
    private bool _disposed;
    private bool _hasForcedFirstFrameRefresh;
    private bool _activationPrewarmed;
    private bool _connectedEventRaised;
    private bool _connectedRefreshPending;
    private DateTime _lastParentRefreshAttemptUtc;
    private Action? _connectedDispatchSink;
    private Action? _loginCompleteDispatchSink;
    private Action<int>? _disconnectedDispatchSink;
    private bool _loginComplete;
    private Action<string>? _connectionLog;

    public MstscaxSurface(string? diagnosticChannelId = null) => _diagnosticChannelId = diagnosticChannelId;

    /// <summary>本实例的呈现形态（决定窗口样式、是否隐身、是否跟随布局）。</summary>
    public MstscaxPresentation Presentation { get; private set; } = MstscaxPresentation.ChildWindow;

    /// <summary>
    /// 供 Windows.Graphics.Capture 使用的顶层窗口句柄。
    ///
    /// <para>纹理模式下 = DWM 隐身的**外层顶层容器**（普通 STATIC 窗口，ATL 宿主是它的子窗口）；
    /// 其他模式返回 0，主控不会用它去捕获（原生子窗口不是有效捕获目标）。</para>
    /// </summary>
    public IntPtr CaptureHwnd => Presentation == MstscaxPresentation.CaptureTopLevel ? _containerHwnd : IntPtr.Zero;

    /// <summary>
    /// 该呈现形态的根窗口：纹理模式是外层顶层容器，其他模式就是 ATL 宿主本身。
    /// 生命周期判断（是否还存在）与销毁都应作用在它上面。
    /// </summary>
    public IntPtr RootHwnd => _containerHwnd != IntPtr.Zero ? _containerHwnd : _hostHwnd;

    /// <summary>是否纹理模式（宿主 DWM 隐身、画面由主控用 WGC 取走）。</summary>
    public bool IsCapturePresentation => Presentation == MstscaxPresentation.CaptureTopLevel;

    /// <summary>DWM 隐身是否真的生效（<c>DWMWA_CLOAKED</c> 回读为 1）。</summary>
    public bool IsCloaked { get; private set; }

    /// <summary>隐身失败的原始原因（hr 或回读值），便于日志与界面提示。</summary>
    public string CloakDiagnostic { get; private set; } = string.Empty;

    // AdvancedSettings 是控件的另一个 COM 对象，取一次留着复用：
    // 宿主尺寸变化时要重新下发 SmartSizing，每次重取会多一次 IDispatch 往返。
    private object? _advanced;
    private Type? _advancedType;
    private bool _smartSizing = true;
    private int _smartSizingReapplies;

    /// <summary>
    /// 宿主窗口类的黑色背景刷（类级，进程内共享，只需建一次）。
    /// 用来顶替 AtlAxWin 默认的白刷，消除「首次点击画面闪一帧白」。
    /// </summary>
    private static IntPtr s_hostBackgroundBrush;

    private static readonly Guid IidMsTscAxEvents = new("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");
    private const int DispIdLoginComplete = 3;
    private const int DispIdDisconnected = 4;

    /// <summary>
    /// ATL ActiveX 原生宿主窗口（控件挂载与 <c>AtlAxGetControl</c> 的对象）。
    /// 纹理形态下它是外层容器里的子窗口，<b>不是</b>捕获目标。
    /// </summary>
    public IntPtr HostHwnd => _hostHwnd;

    /// <summary>控件自身的子窗口（类名 <c>ATL:...</c>）。仅用于诊断。</summary>
    public IntPtr ControlHwnd => _controlHwnd;

    public MstscaxSurfaceState State => _state;

    public bool IsLoginComplete => _state == MstscaxSurfaceState.Connected && _loginComplete;

    public string LastError { get; private set; } = string.Empty;

    /// <summary>实际用到的 CLSID 的 ProgID（本机可能不是最高版本）。</summary>
    public string ClsidUsed { get; private set; } = string.Empty;

    /// <summary>由 <see cref="Poll"/> 在检测到状态跃迁时触发。</summary>
    public event Action? Connected;

    public event Action? LoginCompleted;

    /// <summary>断开时触发，参数为原因描述。</summary>
    public event Action<string>? Disconnected;

    /// <summary>最近一次 <see cref="Poll"/> 读到的断开原因码（0 = 尚未失败）。</summary>
    public int ExtendedDisconnectReason { get; private set; }

    private DateTime _lastFrameSampleUtc;
    private int _frameSampleCount;

    /// <summary>
    /// 宿主窗口建好后的临时位置（父窗口之外）。
    ///
    /// <para>mstscax 的 <c>Connect</c> 要求窗口可见，但又不能让它以默认尺寸出现在界面上，
    /// 所以先显示在窗口外，等首次 <see cref="SetWindowBounds"/> 搬回来。</para>
    /// </summary>
    private const int OffscreenOffset = -32000;

    /// <summary>首帧确认完毕后永久停采（抓帧会与控件渲染线程抢表面）。</summary>
    private bool _frameProbeDone;

    /// <summary>迟迟确认不了画面时的采样上限，避免无限抓下去。</summary>
    private const int MaxFrameSamples = 60;

    /// <summary>
    /// 采样 ActiveX 子窗口 —— 只做到「首帧确认」为止。
    ///
    /// <para><b>为什么不再持续采样：</b><see cref="MstscaxFrameProbe.Capture"/> 走的是
    /// <c>PrintWindow</c> + <c>PW_RENDERFULLCONTENT</c>，本质是对 mstscax 的窗口发同步
    /// <c>WM_PRINT</c> 去读它的合成表面，与控件自己的渲染线程抢同一块 surface。
    /// 2026-11-29 的四次崩溃全部落在 mstscax 的工作线程里（rip=0 跳空指针，
    /// 见 dump <c>yomori_crash_20261129_213512</c>），抓帧是头号嫌疑。</para>
    ///
    /// <para>这里保留的唯一职责：连接后强制刷新一次主窗口，否则画面不出来。</para>
    /// </summary>
    public void SampleFrame(Action<string>? log)
    {
        if (_frameProbeDone || _controlHwnd == IntPtr.Zero) return;

        if (_frameSampleCount >= MaxFrameSamples)
        {
            _frameProbeDone = true;
            Log(log, $"[mstscax-frame] 采样 {MaxFrameSamples} 次仍未确认首帧，停止采样");
            return;
        }

        if (DateTime.UtcNow - _lastFrameSampleUtc < TimeSpan.FromSeconds(5)) return;
        _lastFrameSampleUtc = DateTime.UtcNow;

        var sample = MstscaxFrameProbe.Capture(_controlHwnd);
        _frameSampleCount++;
        Log(log, $"[mstscax-frame] sample={_frameSampleCount} hwnd=0x{_controlHwnd:X} state={_state} " +
                  $"{sample.Describe()} HasContent={sample.HasContent}");

        if (_hasForcedFirstFrameRefresh)
        {
            _frameProbeDone = true;
            return;
        }

        if (sample.HasContent &&
            _state is (MstscaxSurfaceState.Connecting or MstscaxSurfaceState.Connected))
        {
            _hasForcedFirstFrameRefresh = TryRefreshParentWindow(log, "first nonblank sample");
            if (_hasForcedFirstFrameRefresh)
            {
                _frameProbeDone = true;
                Log(log, "[mstscax-frame] 首帧确认完成，停止采样（不再与控件渲染线程抢表面）");
            }

            // ⚠️ 首帧刚确认时**不能**强制重绘预热（InvalidateRect + UpdateWindow + SetFocus + DwmFlush）：
            // 实测白帧从一帧变成三秒（强制重绘把还没画好内容的白色表面留住了），已撤回。
            // 「第一次点击闪一帧白」改由宿主在连接稳定后单独预热一次焦点，
            // 见 PrewarmFirstActivation —— 那里只给焦点、不碰重绘与合成。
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
    /// 建宿主窗口 + 挂 mstscax 控件（原生子窗口形态，等价于
    /// <see cref="MstscaxPresentation.ChildWindow"/>）。
    ///
    /// <para><paramref name="belowHwnd"/> 非零时把宿主压到该窗口之下（正常使用时传主窗口句柄，
    /// 用户就看不见这个中间窗口了）；为零时留在屏幕可见处 —— 居中于屏幕上方一点，便于调试。</para>
    /// </summary>
    public bool CreateHost(int width, int height, IntPtr belowHwnd, Action<string>? log)
        => CreateHost(width, height, belowHwnd, MstscaxPresentation.ChildWindow, log);

    /// <summary>
    /// 建宿主窗口 + 挂 mstscax 控件。
    ///
    /// <para><b>纹理模式与原生子窗口的差别只在建窗这一段</b>：控件、参数、事件、轮询完全一样。
    /// 纹理模式是两层结构 —— 外层顶层容器（<c>STATIC</c>，创建后立刻 DWM 隐身，WGC 捕获对象）
    /// + 内部 ATL 子宿主（<c>WS_CHILD | WS_VISIBLE</c>，控件挂载点）。外层必须真实可见
    /// （<c>Connect</c> 的硬要求），但用户看不见，画面由主控采走。</para>
    /// </summary>
    public bool CreateHost(int width, int height, IntPtr belowHwnd, MstscaxPresentation presentation,
        Action<string>? log)
    {
        if (_disposed) { return false; }
        if (RootHwnd != IntPtr.Zero) { return true; }
        if (width <= 0 || height <= 0)
        {
            Fail($"宿主初始尺寸无效 {width}x{height}", log);
            return false;
        }

        // 纹理模式不使用主控窗口做父窗口 —— 传进来的句柄只当作「主控窗口还活着」的校验，
        // 拿到 capture 的顶层窗口必须与主控解耦（否则跨进程 SetParent 会并输入队列）。
        var capture = presentation == MstscaxPresentation.CaptureTopLevel;
        if (!capture && belowHwnd != IntPtr.Zero && !NativeMethods.IsWindow(belowHwnd))
        {
            Fail($"宿主父窗口无效 0x{belowHwnd.ToInt64():X}", log);
            return false;
        }

        Presentation = presentation;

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

        // ATL 的 OLE 就地激活**要求宿主是子窗口**：把 AtlAxWin 直接建成顶层 WS_POPUP，
        // IOleObject::DoVerb(OLEIVERB_INPLACEACTIVATE) 会返回 E_UNEXPECTED(0x8000FFFF)，
        // 控件的内部会话管理器根本起不来 —— 表现就是「参数能设、密码能下发、Connect() 也
        // 返回成功，但状态永远停在连接中」。
        //
        // 因此纹理形态必须两层：
        //  ① 外层：普通顶层无边框容器（STATIC，不占任务栏、不激活）—— DWM cloak 与 WGC 捕获的对象；
        //  ② 内层：ATL 宿主，作为容器的 WS_CHILD|WS_VISIBLE 子窗口 —— 控件的挂载点。
        // 外层先建好并摆到有效显示器区域（屏幕外 DWM 不合成，WGC 采不到帧），但**先不显示**；
        // 内层建好、控件激活完成后，先 cloak 再显示外层，用户全程看不到它。
        uint style;
        uint extendedStyle;
        IntPtr parent;

        if (capture)
        {
            // Win10(19045) 的 Windows.Graphics.Capture 不接受带 WS_EX_TOOLWINDOW / WS_EX_NOACTIVATE
            // 的窗口：这样建出来的容器再走 IGraphicsCaptureItemInterop::CreateForWindow 会返回
            // E_INVALIDARG(0x80070057)，纹理模式因此必然启动失败。这两个样式只在 Win11 上无副作用，
            // 所以按系统 build 门控；隐身仍由 DWM cloak 负责，ShowWindow(SW_SHOWNOACTIVATE)
            // 已经保证不抢焦点。
            var containerExStyle = Environment.OSVersion.Version.Build >= 22000
                ? CaptureNative.WsExToolWindow | CaptureNative.WsExNoActivate
                : 0u;

            _containerHwnd = NativeMethods.CreateWindowExW(
                containerExStyle,
                CaptureNative.ContainerClass, string.Empty,
                NativeMethods.WsPopup | NativeMethods.WsClipChildren,
                0, 0, width, height,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

            if (_containerHwnd == IntPtr.Zero)
            {
                Fail($"CreateWindowEx({CaptureNative.ContainerClass} 容器) failed error={Marshal.GetLastWin32Error()}", log);
                return false;
            }

            // ATL 宿主是容器的子窗口：样式与原生子窗口形态一致（WS_CHILD | WS_VISIBLE），
            // 但不加 WS_EX_LAYERED —— 分层是为了对抗 WinUI 的 DComp 合成，容器是独立顶层，不需要。
            style = NativeMethods.WsChild | NativeMethods.WsVisible;
            extendedStyle = 0;
            parent = _containerHwnd;
        }
        else if (belowHwnd != IntPtr.Zero)
        {
            // Match the working reference host styles exactly: WS_CHILD | WS_VISIBLE only.
            // WS_CLIPCHILDREN changes the host to 0x52000000 and was present in the failed build.
            style = NativeMethods.WsChild | NativeMethods.WsVisible;
            extendedStyle = NativeMethods.WsExLayered | NativeMethods.WsExTransparent;
            parent = belowHwnd;
        }
        else
        {
            style = NativeMethods.WsPopup | NativeMethods.WsClipChildren;
            extendedStyle = 0;
            parent = IntPtr.Zero;
        }

        // Match the working reference: WS_EX_LAYERED + WS_CHILD | WS_VISIBLE.
        // The HWND is displayed directly; no PrintWindow snapshot is used for live content.
        // ✅ 采用 castorix（微软 issue #4670 里的可运行示例）的写法：
        //    **窗口文本直接传 ProgID**，让 ATL 在 WM_CREATE 里自己把控件建出来并完成激活。
        //    先试这条路；失败再退回「空宿主 + AtlAxCreateControlEx」。
        // ⚠️ WS_EX_LAYERED 是必需的（原生子窗口形态）：去掉之后画面整个不显示（实测 2026-11-29）。
        // 原因应是 WinUI 的 DComp 合成路径只认分层子窗口，普通子窗口会被 XAML 层盖住。
        // 白闪问题不能靠去 layered 解决，改用「连接稳定后预热一次控件焦点」（见 PrewarmFirstActivation）。
        var initX = !capture && belowHwnd != IntPtr.Zero ? OffscreenOffset : 0;
        var initY = !capture && belowHwnd != IntPtr.Zero ? OffscreenOffset : 0;
        var created = false;
        foreach (var (windowText, _) in MstscaxInterop.Candidates)
        {
            _hostHwnd = NativeMethods.CreateWindowExW(
                extendedStyle, NativeMethods.AtlAxWindowClass, windowText, style,
                initX, initY, width, height,
                parent, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

            if (_hostHwnd == IntPtr.Zero)
            {
                Log(log, $"[mstscax] CreateWindowExW class={NativeMethods.AtlAxWindowClass} title={windowText} " +
                    $"parent=0x{parent.ToInt64():X} style=0x{style:X8} exStyle=0x{extendedStyle:X8} " +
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
                initX, initY, width, height,
                parent, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        }

        if (_hostHwnd == IntPtr.Zero)
        {
            var parentClass = string.Empty;
            if (parent != IntPtr.Zero)
            {
                var className = new StringBuilder(128);
                NativeMethods.GetClassNameW(parent, className, className.Capacity);
                parentClass = className.ToString();
            }

            // 容器已经建出来了但没有可用的 ATL 宿主：整层销毁，别在桌面上留一个空壳窗口
            if (_containerHwnd != IntPtr.Zero)
            {
                NativeMethods.DestroyWindow(_containerHwnd);
                _containerHwnd = IntPtr.Zero;
            }

            Fail($"CreateWindowEx(AtlAxWin) failed; parent=0x{parent.ToInt64():X} " +
                $"parentClass={parentClass} style=0x{style:X8} exStyle=0x{extendedStyle:X8} hInstance=0 " +
                $"error={Marshal.GetLastWin32Error()}", log);
            return false;
        }

        _parentHwnd = capture ? IntPtr.Zero : belowHwnd;
        _isLayeredChild = !capture && belowHwnd != IntPtr.Zero;
        if (_isLayeredChild)
        {
            // 初始设为全透明 + 鼠标穿透：在页面尚未下发 visible=true 锚点前绝不露出白块或拦截首页点击
            _stealthHidden = true;
            if (!NativeMethods.SetLayeredWindowAttributes(_hostHwnd, 0, 0, NativeMethods.LwaAlpha))
            {
                Log(log, $"[mstscax] SetLayeredWindowAttributes(alpha=0) 失败 err={Marshal.GetLastWin32Error()}");
            }
        }

        // 宿主窗口（AtlAxWin 类）默认用系统**白刷**擦背景：控件第一次获得焦点重绘时，
        // 系统先把整块客户区擦成白色再画内容 —— 用户看到的就是「画面出现后第一次点击闪一帧白」。
        // 把类背景刷换成黑色，擦出来的就是黑底，视觉上完全无感（远端桌面本身接近黑）。
        if (capture || belowHwnd != IntPtr.Zero)
        {
            s_hostBackgroundBrush = s_hostBackgroundBrush == IntPtr.Zero
                ? NativeMethods.CreateSolidBrush(0)
                : s_hostBackgroundBrush;

            if (s_hostBackgroundBrush != IntPtr.Zero)
            {
                NativeMethods.SetClassLongPtrW(_hostHwnd, NativeMethods.GclpHbrBackground, s_hostBackgroundBrush);

                // 控件自己的窗口（ATL:xxxx 动态类）也换黑刷：它才是真正画画面的那一层，
                // 首次重绘时同样会先擦背景 —— 白刷就闪白。
                if (_controlHwnd != IntPtr.Zero)
                {
                    NativeMethods.SetClassLongPtrW(_controlHwnd, NativeMethods.GclpHbrBackground, s_hostBackgroundBrush);
                }
            }
        }

        if (capture)
        {
            // 纹理模式：外层容器先摆到一块**有效显示器区域**（不能是屏幕外 ——
            // DWM 不会合成完全在可见区域之外的窗口，WGC 也采不到帧），
            // 然后 cloak，再显示。顺序不能反：先 ShowWindow 再 cloak 会闪出一帧源窗口。
            var placement = CaptureNative.PlaceOnPrimaryMonitor(_containerHwnd, width, height);
            Log(log, $"[mstscax] 纹理容器摆位 {width}x{height} @({placement.X},{placement.Y})");

            // ⚠️ 隐身失败必须在**显示之前**中止并销毁窗口：否则源窗口会直接出现在桌面上。
            var cloak = CaptureNative.TryCloak(_containerHwnd, out var cloakDetail);
            IsCloaked = cloak;
            CloakDiagnostic = cloakDetail;
            if (!cloak)
            {
                Log(log, $"[mstscax] ⚠ 纹理容器隐身失败（{cloakDetail}），销毁窗口并中止（不能露出桌面）");
                NativeMethods.DestroyWindow(_containerHwnd);
                _containerHwnd = IntPtr.Zero;
                _hostHwnd = IntPtr.Zero;
                _controlHwnd = IntPtr.Zero;
                Fail($"纹理宿主 DWM 隐身失败（{cloakDetail}）", log);
                return false;
            }

            Log(log, $"[mstscax] 纹理容器已 DWM 隐身（{cloakDetail}）");

            // Connect 要求窗口处于可见状态；cloak 之后的 ShowWindow 不会让用户看见。
            NativeMethods.ShowWindow(_containerHwnd, NativeMethods.SwShowNoActivate);
            _hostHidden = false;

            // 显示后再回读一次：窗口真正进入合成之后 DWMWA_CLOAKED 才是权威值。
            // 万一被系统/组策略放行成未隐身，立刻隐藏销毁，绝不留一个可见的源窗口。
            if (CaptureNative.TryReadCloaked(_containerHwnd, out var cloakedNow) && cloakedNow == 0)
            {
                Log(log, "[mstscax] ⚠ 显示后回读 DWMWA_CLOAKED=0，立即隐藏并中止");
                NativeMethods.ShowWindow(_containerHwnd, NativeMethods.SwHide);
                NativeMethods.DestroyWindow(_containerHwnd);
                _containerHwnd = IntPtr.Zero;
                _hostHwnd = IntPtr.Zero;
                _controlHwnd = IntPtr.Zero;
                IsCloaked = false;
                CloakDiagnostic = "cloaked=0 after show";
                Fail("纹理宿主显示后不再是隐身状态（DWMWA_CLOAKED=0）", log);
                return false;
            }
        }
        else
        {
            // 建好之后**先挪到窗口外，再显示**。
            //
            // ① 不能干脆不显示：mstscax 的 Connect 要求窗口处于可见状态，
            //    在隐藏窗口上调用会直接失败（TargetInvocationException 0x80131604）——
            //    随后 surface 变 Failed、主控丢弃重建，变成「连接失败 → 重建 → 再失败」的死循环。
            // ② 也不能原地显示：此刻窗口还是默认位置/尺寸（父窗口左上角 1920x1080），
            //    会先露出一帧黑底再被搬走 —— 多画面页切页时看到的就是这个。
            // 挪到父窗口之外的坐标既满足「可见」，又不会让用户看到；
            // 首次 SetWindowBounds 再把它搬进锚点区。
            NativeMethods.SetWindowPos(_hostHwnd, IntPtr.Zero, OffscreenOffset, OffscreenOffset, width, height,
                NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
            NativeMethods.ShowWindow(_hostHwnd, NativeMethods.SwShowNoActivate);
            _hostHidden = false;
        }

        Log(log, $"[mstscax] 宿主窗口 0x{_hostHwnd:X} {width}x{height} " +
                 $"mode={(capture ? $"capture-container=0x{_containerHwnd.ToInt64():X} atl-child" : belowHwnd != IntPtr.Zero ? "layered-child" : "popup")} " +
                 $"style=0x{style:X8} exStyle=0x{extendedStyle:X8}");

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

        if (capture || belowHwnd != IntPtr.Zero)
        {
            // 子窗口：位置固定 (0,0)，由父窗口/上层 MoveWindow 控制。
            // 纹理形态下这里铺满的是外层容器，WGC 捕获的整块内容就是它。
            NativeMethods.MoveWindow(_hostHwnd, 0, 0, width, height, true);
        }

        _state = MstscaxSurfaceState.Hosting;
        // 纹理模式下宿主与主控窗口无关：绝不能把主控窗口当成「父窗口」去做刷新
        _parentHwnd = capture ? IntPtr.Zero : belowHwnd;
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
                FailureLog.Write("mstscax-surface.create-atl-control", ex,
                    level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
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
        _advanced = advanced;
        _advancedType = advType;
        ok &= MstscaxInterop.TrySet(advanced, advType, "RDPPort", options.Port, log);
        if (!options.MinimalSettings)
        {
            _smartSizing = options.SmartSizing;
            ok &= MstscaxInterop.TrySet(advanced, advType, "SmartSizing", options.SmartSizing, log);
        }

        // ⚠️ SmartSizing 默认只允许**缩小**：显示区域比远端桌面大时，控件按原像素居中，
        // 四周留背景 —— 全屏看上去就是「窗口全屏了但画面没铺满」。微软文档写明：向 EnableZoom
        // 写 True 之后，SmartSizing 才允许把画面放大到本机分辨率之上。必须在 Connect 之前写。
        MstscaxInterop.TrySetExtendedProperty(_ocx, "EnableZoom", true, log);

        if (IsCapturePresentation)
        {
            // 纹理画面由 WinUI 接收键盘焦点，隐藏的 ActiveX 控件需要在后台接受转发的输入。
            if (MstscaxInterop.TrySet(advanced, advType, "allowBackgroundInput", 1, log))
            {
                Log(log, "[mstscax] 纹理模式已启用 ActiveX 后台输入");
            }

            // 纹理全屏由 WinUI 呈现，隐身的 ActiveX 控件本身仍处于窗口模式。
            // 建连前允许远端使用 Win 键，并让控件在窗口模式下也允许重定向系统快捷键。
            var keyboardSettings = MstscaxInterop.TryGet(_ocx, _ocxType, "AdvancedSettings2", log) ?? advanced;
            MstscaxInterop.TrySet(keyboardSettings, keyboardSettings.GetType(), "EnableWindowsKey", 1, log);
            var securedSettings = MstscaxInterop.TryGet(_ocx, _ocxType, "SecuredSettings2", log);
            if (securedSettings is not null)
            {
                const int redirectShortcutsToRemote = 1;
                MstscaxInterop.TrySet(securedSettings, securedSettings.GetType(), "KeyboardHookMode", redirectShortcutsToRemote, log);
            }

            // 远端程序移动光标时，Windows RDP 控件默认也会移动本机光标。
            // 忽略纹理模式服务器生成的光标更新，避免隐身宿主抢走桌面鼠标。
            MstscaxInterop.TrySetExtendedProperty(_ocx, "IgnoreServerGeneratedMouseMoves", true, log);
        }

        // ⚠️ 必须开 CredSSP：关着的时候，要求 NLA 的服务器即使连上也只给一片空白
        // （社区经验 + 本机实测白屏都指向这一点）。
        ok &= MstscaxInterop.TrySet(advanced, advType, "EnableCredSspSupport", true, log);

        // 音频重定向到本机播放：0 = 在本机播放，1 = 留在远程计算机，2 = 不播放。
        //
        // 之前一直没设过这一项。而「按通道静音」的前提是本机确实在播这条通道的声音 ——
        // WASAPI 的音频会话要等媒体流建立才出现，没有会话就无从静音（点了只会得到
        // 「该进程当前没有音频会话」）。显式开成 0，行为才可控。
        //
        // ⚠️ 只设 AudioRedirectionMode。同一个接口上的 AudioRedirectionQuality 在本机的
        // 控件版本里不存在（DISP_E_UNKNOWNNAME 0x80020006），写进去会让整条连接失败。
        // 音频质量保留控件默认即可。
        ok &= MstscaxInterop.TrySet(advanced, advType, "AudioRedirectionMode", 0, log);

        DesktopWidth = options.DesktopWidth;
        DesktopHeight = options.DesktopHeight;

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
        var smartBack = MstscaxInterop.TryGet(advanced, advType, "SmartSizing", null);
        var widthBack = MstscaxInterop.TryGet(_ocx, _ocxType, "DesktopWidth", null);
        var heightBack = MstscaxInterop.TryGet(_ocx, _ocxType, "DesktopHeight", null);

        // 音频重定向回读：写成功不等于控件接受（IDispatch 常返回 S_OK 却忽略）。
        // 值应为 0；若读回 1 或 2 说明本机根本收不到这条通道的声音，静音也就无从谈起。
        var audioBack = MstscaxInterop.TryGet(advanced, advType, "AudioRedirectionMode", null);

        Log(log, $"[mstscax] 回读 Server='{serverBack}' UserName='{userBack}' EnableCredSspSupport={credSspBack} " +
                 $"SmartSizing={smartBack} Desktop={widthBack}x{heightBack} AudioRedirectionMode={audioBack}");

        if (!ok)
        {
            // 失败时留个原因：否则宿主只会打印「下发连接参数失败：」后面空着，
            // 排查时看不出是哪一项被控件拒了（具体项在运行日志里）。
            LastError = "连接参数下发失败（具体项见运行日志）";
        }

        return ok;
    }

    private void SubscribeConnectionEvents(Action<string>? log)
    {
        if (_ocx is null) return;
        _connectionLog = log;
        try
        {
            _connectedDispatchSink = OnConnectedDispatch;
            ComEventsHelper.Combine(_ocx, IidMsTscAxEvents, 2, _connectedDispatchSink);
            Log(log, "[mstscax] 已订阅 OnConnected 事件");
        }
        catch (Exception ex)
        {
            FailureLog.Write("mstscax-surface.subscribe-connected", ex,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            _connectedDispatchSink = null;
            Log(log, $"[mstscax] OnConnected 事件订阅失败 0x{ex.HResult:X8}");
        }

        try
        {
            _loginCompleteDispatchSink = OnLoginCompleteDispatch;
            ComEventsHelper.Combine(_ocx, IidMsTscAxEvents, DispIdLoginComplete, _loginCompleteDispatchSink);
        }
        catch (Exception ex)
        {
            FailureLog.Write("mstscax-surface.subscribe-login", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            _loginCompleteDispatchSink = null;
            Log(log, $"[mstscax] OnLoginComplete 事件订阅失败 0x{ex.HResult:X8}");
        }

        try
        {
            _disconnectedDispatchSink = OnDisconnectedDispatch;
            ComEventsHelper.Combine(_ocx, IidMsTscAxEvents, DispIdDisconnected, _disconnectedDispatchSink);
        }
        catch (Exception ex)
        {
            FailureLog.Write("mstscax-surface.subscribe-disconnected", ex,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            _disconnectedDispatchSink = null;
            Log(log, $"[mstscax] OnDisconnected 事件订阅失败 0x{ex.HResult:X8}");
        }
    }

    private void OnConnectedDispatch()
    {
        if (_disposed || _connectedEventRaised || _state != MstscaxSurfaceState.Connecting) return;
        _connectedEventRaised = true;
        _connectedRefreshPending = true;
        _state = MstscaxSurfaceState.Connected;
        Log(_connectionLog, "[mstscax] 收到 OnConnected 事件");
        Connected?.Invoke();
    }

    private void OnLoginCompleteDispatch()
    {
        if (_disposed || IsLoginComplete || _state is not (MstscaxSurfaceState.Connecting or MstscaxSurfaceState.Connected)) return;

        // 登录事件本身也证明已建立连接，即使未收到 OnConnected。
        if (_state == MstscaxSurfaceState.Connecting) OnConnectedDispatch();
        _loginComplete = true;
        LoginCompleted?.Invoke();
    }

    private void OnDisconnectedDispatch(int reason)
    {
        if (_disposed || _ocx is null) return;

        // 握手重试也可能发出此事件，保留原因码供排查，终态由现有轮询确认。
        Log(_connectionLog, $"[mstscax] 收到 OnDisconnected 事件（DisconnectReason={reason}，"
            + $"ExtendedDisconnectReason={ReadExtendedDisconnectReason()}）");
    }

    /// <summary>
    /// 强制刷新一次父窗口。
    ///
    /// <para><b>为什么需要它：</b>分层子窗口（<c>WS_EX_LAYERED</c>）里的 mstscax 连上之后
    /// 不会自己把第一帧推上去，父窗口不重绘就一直黑着 —— 表现为「连接后要拖一下窗口才有画面」。
    /// 抓帧路线能判出首帧，但抓帧本身会与控件渲染线程抢表面，所以改成「连上之后定时刷新几次」。</para>
    ///
    /// <para>内部有 1 秒节流，连续调用不会真的连续抖动窗口。</para>
    /// </summary>
    public bool ForceRefreshParentWindow(Action<string>? log)
        => TryRefreshParentWindow(log, "connected-refresh");

    /// <summary>
    /// 进程内形态无法按通道静音：WASAPI 音频会话按进程归属，多路共用一个会话，静一路等于全静。
    /// 需要按通道静音时请走宿主进程承载（默认路径）。
    /// </summary>
    public bool SetLocalMuted(bool muted, Action<string>? log)
    {
        Log(log, "[mstscax] 进程内承载无法按通道静音（多路共用一个音频会话），请使用独立宿主进程。");
        return false;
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
        _loginComplete = false;
        _state = MstscaxSurfaceState.Connecting;
        _connectedRefreshPending = false;
        _hasForcedFirstFrameRefresh = false;
        _activationPrewarmed = false;
        _captureInputHwnd = IntPtr.Zero;
        _captureMouseButtons = 0;
        EndInputFailures();
        if (!MstscaxInterop.TryCall(_ocx, _ocxType, "Connect", null, log))
        {
            Fail("Connect 调用失败", log);
            return false;
        }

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

        ExtendedDisconnectReason = ReadExtendedDisconnectReason();
        if (ExtendedDisconnectReason != 0)
        {
            ReportDisconnect($"ExtendedDisconnectReason={ExtendedDisconnectReason}", log);
        }
    }

    private int ReadExtendedDisconnectReason()
    {
        if (_ocx is null || _ocxType is null) return 0;

        var reasonRaw = MstscaxInterop.TryGet(_ocx, _ocxType, "ExtendedDisconnectReason", null);
        var reason = reasonRaw is short s ? s : (reasonRaw is int i ? i : 0);
        return reason;
    }

    private void ReportDisconnect(string reason, Action<string>? log)
    {
        if (_state is not (MstscaxSurfaceState.Connecting or MstscaxSurfaceState.Connected)) return;

        var wasConnecting = _state == MstscaxSurfaceState.Connecting;
        _state = wasConnecting ? MstscaxSurfaceState.Failed : MstscaxSurfaceState.Disconnected;
        EndInputFailures();
        var action = wasConnecting ? "连接失败" : "会话已断开";
        LastError = $"{action}（{reason}）";
        Log(log, $"[mstscax] {LastError}");
        Disconnected?.Invoke(LastError);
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
            EndInputFailures();
            Disconnected?.Invoke("主动断开");
        }
    }

    /// <summary>
    /// 关掉这一路：断开 → 销毁宿主 → 释放控件。
    ///
    /// <para>只调 <see cref="Disconnect"/> 是不够的：控件内部线程与 GDI 对象不会回收，
    /// 页面上留一片黑底，句柄还挂着（实测残留数百）。这里走完整释放。</para>
    /// </summary>
    public void CloseSession(Action<string>? log)
    {
        if (_disposed) { return; }
        Log(log, "[mstscax] 关闭画面会话：断开并销毁宿主与控件");
        try { Disconnect(log); }
        catch (Exception error) { FailureLog.Write("mstscax.disconnect-before-dispose", error); }
        Dispose();
    }

    // ---------------- 输入锁定 ----------------

    /// <summary>
    /// 本机是否还能把输入送进画面（false = 已锁定）。
    ///
    /// <para>锁定只停**输入**：画面照常刷新、会话照常保持、远端进程照常跑。</para>
    /// </summary>
    public bool InputEnabled { get; private set; } = true;

    /// <summary>
    /// 锁定 / 解锁本机输入。
    ///
    /// <para>两条路按可靠性降级：</para>
    /// <list type="number">
    /// <item>控件自身的 <c>Enabled</c> 属性 —— 语义最正，mstscax 自己进入不处理输入的状态；</item>
    /// <item><c>EnableWindow(宿主, FALSE)</c> —— 控件属性不可用时兜底。宿主被禁用后
    ///      鼠标键盘消息都到不了控件，代价是画面会带上禁用外观。</item>
    /// </list>
    ///
    /// <para>解锁按钮在画面之外的 XAML 里，不受宿主禁用影响，所以锁上还能解开。</para>
    /// </summary>
    public bool SetInputEnabled(bool enabled, Action<string>? log)
    {
        if (_hostHwnd == IntPtr.Zero) { return false; }

        if (IsCapturePresentation)
        {
            InputEnabled = enabled;
            Log(log, $"[mstscax] 纹理模式本机输入闸门已{(enabled ? "解锁" : "锁定")}（不改变 ActiveX 窗口状态）");
            return true;
        }

        if (_ocx is not null && _ocxType is not null &&
            MstscaxInterop.TrySet(_ocx, _ocxType, "Enabled", enabled, null))
        {
            InputEnabled = enabled;
            Log(log, $"[mstscax] 画面输入已{(enabled ? "解锁" : "锁定")}（控件 Enabled）");
            return true;
        }

        // ⚠️ EnableWindow 的返回值是「调用前窗口是否处于启用状态」，不是成功标志。
        // 重复锁定时它会返回 FALSE（因为之前就已经禁用了），按返回值判断会误报失败。
        NativeMethods.EnableWindow(_hostHwnd, enabled);
        var applied = NativeMethods.IsWindowEnabled(_hostHwnd) == enabled;
        InputEnabled = applied;
        Log(log, applied
            ? $"[mstscax] 画面输入已{(enabled ? "解锁" : "锁定")}（EnableWindow）"
            : $"[mstscax] 锁定画面输入失败：宿主启用状态没有变成 {enabled}");
        return applied;
    }

    /// <summary>
    /// 把一次指针事件定向投递给控件窗口（纹理模式专用）。
    ///
    /// <para><b>为什么不是 SendInput</b>：纹理模式的宿主窗口对用户不可见，也不拥有前台焦点，
    /// 全局 <c>SendInput</c> 只会打进主控自己的窗口。这里按「有效内容矩形」把 XAML 上的
    /// 归一化坐标换算成控件客户区坐标，再 <c>PostMessage</c> 给控件 HWND。</para>
    ///
    /// <para>优先投递到当前控件内部的 IHWindowClass。该窗口类名属于实现细节，
    /// 需要在真实会话中验证点击、拖动和滚轮。</para>
    /// </summary>
    /// <param name="action">move / down / up / wheel</param>
    /// <param name="button">left / right / middle</param>
    /// <param name="normalizedX">0..1，相对捕获画面宽度。</param>
    /// <param name="normalizedY">0..1，相对捕获画面高度。</param>
    /// <param name="delta">滚轮量（120 = 一格）。</param>
    public bool SendPointer(string action, string? button, double normalizedX, double normalizedY, int delta,
        Action<string>? log)
    {
        if (!IsCapturePresentation || _state != MstscaxSurfaceState.Connected ||
            (!InputEnabled && action != "up")) return false;
        var rectOk = NativeMethods.GetClientRect(_controlHwnd, out var client);
        var rectStatus = rectOk ? (client.Right > 0 && client.Bottom > 0 ? 0 : -1) : LastWin32Failure();
        _inputClientRect.Observe(rectStatus, _diagnosticChannelId);
        if (rectStatus != 0) return false;

        var target = ResolveCaptureInputWindow();
        if (target == IntPtr.Zero)
        {
            (action == "up" ? _inputPointerUp : _inputPointer).Observe(-1, _diagnosticChannelId);
            return false;
        }

        var mask = button switch
        {
            "left" => CaptureNative.MkLButton,
            "right" => CaptureNative.MkRButton,
            "middle" => CaptureNative.MkMButton,
            _ => 0,
        };
        var message = (action, button) switch
        {
            ("down", "left") => CaptureNative.WmLButtonDown,
            ("down", "right") => CaptureNative.WmRButtonDown,
            ("down", "middle") => CaptureNative.WmMButtonDown,
            ("up", "left") => CaptureNative.WmLButtonUp,
            ("up", "right") => CaptureNative.WmRButtonUp,
            ("up", "middle") => CaptureNative.WmMButtonUp,
            ("wheel", _) => CaptureNative.WmMouseWheel,
            ("move", _) => CaptureNative.WmMouseMove,
            _ => 0u,
        };
        if (message == 0 || (action == "up" && (_captureMouseButtons & mask) == 0)) return false;

        var point = new NativeMethods.POINT
        {
            X = (int)Math.Round(Math.Clamp(normalizedX, 0, 1) * (client.Right - 1)),
            Y = (int)Math.Round(Math.Clamp(normalizedY, 0, 1) * (client.Bottom - 1)),
        };
        var converted = NativeMethods.ClientToScreen(_controlHwnd, ref point);
        _inputClientToScreen.Observe(converted ? 0 : LastWin32Failure(), _diagnosticChannelId);
        if (!converted) return false;
        if (action != "wheel")
        {
            converted = CaptureNative.ScreenToClient(target, ref point);
            _inputScreenToClient.Observe(converted ? 0 : LastWin32Failure(), _diagnosticChannelId);
            if (!converted) return false;
        }

        var buttons = action switch
        {
            "down" => _captureMouseButtons | mask,
            "up" => _captureMouseButtons & ~mask,
            _ => _captureMouseButtons,
        };
        var wParam = (uint)buttons;
        if (action == "wheel") wParam |= (uint)(delta & 0xFFFF) << 16;
        var ok = NativeMethods.PostMessageW(target, message, (IntPtr)wParam,
            (IntPtr)CaptureNative.MakeLParam(point.X, point.Y));
        var status = ok ? 0 : LastWin32Failure();
        (action == "up" ? _inputPointerUp : _inputPointer).Observe(status, _diagnosticChannelId);
        if (ok) _captureMouseButtons = buttons;
        return ok;
    }

    private IntPtr ResolveCaptureInputWindow()
    {
        if (_captureInputHwnd != IntPtr.Zero && CaptureNative.IsChild(_controlHwnd, _captureInputHwnd))
        {
            return _captureInputHwnd;
        }

        _captureInputHwnd = IntPtr.Zero;
        NativeMethods.EnumChildWindows(_controlHwnd, (hwnd, _) =>
        {
            if (ClassOf(hwnd) != "IHWindowClass") return true;
            _captureInputHwnd = hwnd;
            return false;
        }, IntPtr.Zero);
        if (_captureInputHwnd != IntPtr.Zero)
        {
            Log(_connectionLog, $"[mstscax] 纹理输入目标 IHWindowClass=0x{_captureInputHwnd:X}");
        }
        return _captureInputHwnd != IntPtr.Zero ? _captureInputHwnd : _controlHwnd;
    }

    /// <summary>转发物理键。纹理模式向控件的输入子窗口投递。</summary>
    public bool SendKey(int virtualKey, int scanCode, bool down, int modifiers, Action<string>? log)
    {
        if (_state != MstscaxSurfaceState.Connected || _ocx is null ||
            virtualKey is <= 0 or > 255 || (!InputEnabled && down)) return false;

        // IPC 的扫描码用 0xE0 前缀携带物理扩展键标志。缺少扫描码时用 MAPVK_VK_TO_VSC_EX。
        var scan = scanCode > 0 ? (uint)scanCode : CaptureNative.MapVirtualKey((uint)virtualKey, 4);
        var mapped = (scan & 0xFF) != 0;
        _inputKeyMapping.Observe(mapped ? 0 : -1, _diagnosticChannelId);
        if (!mapped) return false;
        var keyData = 1u | ((scan & 0xFF) << 16);
        if ((scan & 0xFF00) == 0xE000) keyData |= 1u << 24;
        if (!down) keyData |= 3u << 30;
        var keyParam = unchecked((int)keyData);
        if (IsCapturePresentation)
        {
            // 隐藏控件的 SendKeys 已在连接期间返回 E_FAIL。纹理模式只走输入子窗口，
            // 确保每次按下和抬起都使用同一种转发方式。
            var target = ResolveCaptureInputWindow();
            var message = down ? CaptureNative.WmKeyDown : CaptureNative.WmKeyUp;
            var queued = target != IntPtr.Zero &&
                NativeMethods.PostMessageW(target, message, (IntPtr)virtualKey, (IntPtr)keyParam);
            var status = queued ? 0 : target == IntPtr.Zero ? -1 : LastWin32Failure();
            (down ? _inputKeyDown : _inputKeyUp).Observe(status, _diagnosticChannelId);
            return queued;
        }

        var result = MstscaxInterop.SendPhysicalKey(_ocx, keyParam, down, _diagnosticChannelId);
        _inputKeyInterface.Observe(result.InterfaceStatus, _diagnosticChannelId);
        if (result.InterfaceStatus == 0) _inputSendKeys.Observe(result.SendStatus, _diagnosticChannelId);
        return result.InterfaceStatus == 0 && result.SendStatus == 0;
    }

    /// <summary>把一段文本按 <c>WM_CHAR</c> 送进控件（IME / 粘贴路径）。同样待真机验证。</summary>
    public bool SendText(string text, Action<string>? log)
    {
        if (!InputEnabled || string.IsNullOrEmpty(text)) return false;
        if (_controlHwnd == IntPtr.Zero)
        {
            FailureLog.Write("mstscax-input.text-target-missing", correlation: _diagnosticChannelId);
            return false;
        }

        var failed = 0;
        var firstError = 0;
        var lastError = 0;
        foreach (var ch in text)
        {
            if (NativeMethods.PostMessageW(_controlHwnd, CaptureNative.WmChar, (IntPtr)ch, (IntPtr)1)) continue;
            lastError = LastWin32Failure();
            if (failed++ == 0) firstError = lastError;
        }

        if (failed == 0) return true;
        FailureLog.Write("mstscax-input.post-text", correlation: _diagnosticChannelId, code: firstError, observations: failed);
        if (lastError != firstError) FailureLog.Write("mstscax-input.post-text-last", correlation: _diagnosticChannelId, code: lastError);
        return false;
    }

    private static int LastWin32Failure()
    {
        var code = Marshal.GetLastPInvokeError();
        return code == 0 ? -1 : code;
    }

    private void EndInputFailures()
    {
        _inputClientRect.End();
        _inputClientToScreen.End();
        _inputScreenToClient.End();
        _inputPointer.End();
        _inputPointerUp.End();
        _inputKeyDown.End();
        _inputKeyUp.End();
        _inputKeyMapping.End();
        _inputKeyInterface.End();
        _inputSendKeys.End();
    }

    /// <summary>
    /// 提前消费「首次点击画面闪白」的那一次焦点切换。
    ///
    /// <para><b>白闪怎么来的：</b>点画面内部 → 控件第一次得到焦点 → 分层子窗口整块重绘，
    /// 这一帧露出还没画好的表面（白）。只在**第一次**点击时出现，说明这是控件的
    /// 一次性激活动作，不是持续性的绘制错误。</para>
    ///
    /// <para><b>做法：</b>连接稳定后由宿主在消息泵线程上先给控件一次焦点，
    /// 把这次一次性重绘挪到用户点击之前。<b>只给焦点，不做任何强制重绘</b> ——
    /// 2026-11-29 试过 <c>InvalidateRect + UpdateWindow + SetFocus + DwmFlush</c> 组合，
    /// 白帧反而从一帧变成三秒（强制重绘把还没画好的白表面留住了）。</para>
    ///
    /// <para>每个连接周期只做一次；<see cref="Connect"/> 会重置标志。
    /// 设环境变量 <c>YOMORI_MSTSCAX_NO_FOCUS_PREWARM=1</c> 可关掉做 A/B 对照。</para>
    /// </summary>
    public bool PrewarmFirstActivation(Action<string>? log)
    {
        if (_disposed || _activationPrewarmed || _controlHwnd == IntPtr.Zero ||
            _state != MstscaxSurfaceState.Connected || !InputEnabled)
        {
            return false;
        }

        if (string.Equals(
                Environment.GetEnvironmentVariable("YOMORI_MSTSCAX_NO_FOCUS_PREWARM"),
                "1", StringComparison.Ordinal))
        {
            _activationPrewarmed = true;
            Log(log, "[mstscax] 首次焦点预热已按环境变量关闭（A/B 对照）");
            return false;
        }

        _activationPrewarmed = true;
        var previous = NativeMethods.SetFocus(_controlHwnd);
        Log(log, $"[mstscax] 首次焦点预热：SetFocus 控件=0x{_controlHwnd:X} previous=0x{previous.ToInt64():X}");
        return true;
    }

    /// <summary>当前下发给远端的桌面尺寸（<see cref="Configure"/> 时记录，动态改尺寸后同步更新）。</summary>
    public int DesktopWidth { get; private set; }

    public int DesktopHeight { get; private set; }

    /// <summary>
    /// 请求远端会话按新尺寸重新协商分辨率（RDP 动态分辨率，<c>IMsRdpClient9::UpdateSessionDisplaySettings</c>）。
    ///
    /// <para><b>为什么必须有它：</b>控件只会**缩小**画面（SmartSizing），一旦显示区域大于远端桌面
    /// 分辨率，它就按原像素居中、四周留背景 —— 全屏看上去就是「窗口全屏了，画面没铺满」。
    /// 想真正铺满，只能把远端桌面改成显示区域的尺寸。</para>
    ///
    /// <para>走 IDispatch 名字调用：成功就没有黑屏；接口不可用（老版本 / 非 dual）返回 false，
    /// 由上层退回「重建连接」。</para>
    /// </summary>
    public bool TryUpdateSessionDisplay(int width, int height, Action<string>? log)
    {
        if (_ocx is null || _ocxType is null || width <= 0 || height <= 0) { return false; }

        // 参数：宽、高、物理宽、物理高、方向(0=横)、桌面缩放因子、设备缩放因子（百分比）
        var args = new object[] { width, height, width, height, 0, 100, 100 };
        if (!MstscaxInterop.TryCall(_ocx, _ocxType, "UpdateSessionDisplaySettings", args, null))
        {
            Log(log, "[mstscax] 控件不支持动态分辨率（UpdateSessionDisplaySettings 不可用）");
            return false;
        }

        DesktopWidth = width;
        DesktopHeight = height;
        Log(log, $"[mstscax] 已请求远端按 {width}x{height} 重新协商分辨率");
        return true;
    }

    /// <summary>
    /// 重新下发 SmartSizing，让控件按当前客户区等比缩放画面。
    ///
    /// <para><b>为什么要补发：</b>MSDN 明确「与大多数属性不同，可以在连接控件时设置」，
    /// 但控件只在收到这个属性时重排一次 —— 宿主窗口随后被放大（例如全屏），
    /// 它不会自己跟着缩放，画面就停在原分辨率居中、四周留背景。</para>
    ///
    /// <para>⚠️ 已知限制：部分 msrdp 版本对「放大到超过远端桌面分辨率」不真正放大，
    /// 只对缩小有效。那种情况只能改远端会话分辨率（要重连）。</para>
    /// </summary>
    private void ReapplySmartSizing(Action<string>? log)
    {
        if (_disposed || !_smartSizing || _advanced is null || _advancedType is null)
        {
            return;
        }

        if (!MstscaxInterop.TrySet(_advanced, _advancedType, "SmartSizing", true, log))
        {
            Log(log, "[mstscax] 尺寸变化后重发 SmartSizing 失败");
            return;
        }

        _smartSizingReapplies++;
    }

    private (int X, int Y, int Width, int Height)? _lastHostBounds;
    private bool _hostHidden;

    /// <summary>
    /// 清掉宿主位置缓存，逼下一次 <see cref="SetWindowBounds"/> 真的调 <c>MoveWindow</c>。
    ///
    /// <para>宿主被外部搬动过（全屏窗口 reparent 进出）之后必须调一次：
    /// 缓存还以为窗口在旧位置，页面请求同一个矩形时会被判成「没变」而跳过，
    /// 窗口就停在被改坏的地方不动（表现为退出全屏后画面一片黑）。</para>
    /// </summary>
    /// <summary>
    /// 窗口此刻是否真的就在这个矩形上。
    ///
    /// <para>child 窗口的 <c>GetWindowRect</c> 给的是屏幕坐标，而入参是父窗口客户区坐标，
    /// 所以要先把父客户区原点换算到屏幕再比。</para>
    /// </summary>
    private bool WindowMatchesBounds((int X, int Y, int Width, int Height) bounds)
    {
        if (_hostHwnd == IntPtr.Zero) return false;
        if (!NativeMethods.GetWindowRect(_hostHwnd, out var rect)) return false;

        if (rect.Right - rect.Left != bounds.Width || rect.Bottom - rect.Top != bounds.Height)
        {
            return false;
        }

        var originX = 0;
        var originY = 0;
        if (_parentHwnd != IntPtr.Zero)
        {
            var pt = new NativeMethods.POINT { X = 0, Y = 0 };
            if (NativeMethods.ClientToScreen(_parentHwnd, ref pt))
            {
                originX = pt.X;
                originY = pt.Y;
            }
        }

        return rect.Left - originX == bounds.X && rect.Top - originY == bounds.Y;
    }

    public void InvalidateBoundsCache() => _lastHostBounds = null;

    /// <summary>弹窗期间的待恢复矩形（由 <see cref="SuspendForDialog"/> 记下）。</summary>
    private (int X, int Y, int Width, int Height)? _dialogSuspendedBounds;

    /// <summary>弹窗要盖住画面：藏起宿主窗口并记住矩形。</summary>
    public void SuspendForDialog()
    {
        // 纹理模式：宿主本来就不上屏，也不参与 XAML 的 airspace 争夺 ——
        // 对话框能正常盖在 WinUI 纹理上，绝不能在这里 SW_HIDE（一藏 WGC 立刻断流）。
        if (Presentation == MstscaxPresentation.CaptureTopLevel)
        {
            return;
        }

        // 连接中不藏窗口：Connect 要求窗口保持可见，藏起来会直接打断连接。
        if (_state is MstscaxSurfaceState.Connecting)
        {
            return;
        }

        _dialogSuspendedBounds = _lastHostBounds;

        if (_hostHwnd != IntPtr.Zero && !_hostHidden)
        {
            NativeMethods.ShowWindow(_hostHwnd, 0);
            _hostHidden = true;
        }
    }

    /// <summary>弹窗关闭：按记下的矩形重新显示。</summary>
    public void ResumeFromDialog()    {
        if (_dialogSuspendedBounds is not { } bounds) return;
        _dialogSuspendedBounds = null;

        // 清缓存：否则同矩形会被判成「没变」而跳过，画面停在隐藏状态
        _lastHostBounds = null;
        SetWindowBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height, true);
    }

    private void SetLayeredStealth(bool stealth)
    {
        if (!_isLayeredChild || _hostHwnd == IntPtr.Zero || _stealthHidden == stealth)
        {
            return;
        }

        var exStyle = (ulong)NativeMethods.GetWindowLongPtrW(_hostHwnd, NativeMethods.GwlExStyle).ToInt64();
        var nextEx = stealth
            ? (exStyle | NativeMethods.WsExLayered | NativeMethods.WsExTransparent)
            : ((exStyle | NativeMethods.WsExLayered) & ~NativeMethods.WsExTransparent);
        NativeMethods.SetWindowLongPtrW(_hostHwnd, NativeMethods.GwlExStyle, new IntPtr((long)nextEx));
        NativeMethods.SetLayeredWindowAttributes(_hostHwnd, 0, stealth ? (byte)0 : (byte)255, NativeMethods.LwaAlpha);
        _stealthHidden = stealth;
    }

    /// <summary>
    /// 在页面锚点尚未可见（如首页直接点击「开始执行」）时，以全透明 + 鼠标穿透形态置于有效客户区，
    /// 既满足 mstscax <c>Connect()</c> 对可见子窗口的要求，又保证首页不出现任何白窗或遮挡点击。
    /// </summary>
    public void PrepareHiddenConnect()
    {
        if (_hostHwnd == IntPtr.Zero)
        {
            return;
        }

        SetLayeredStealth(true);
        var w = Math.Max(320, DesktopWidth > 0 ? Math.Min(DesktopWidth, 640) : 320);
        var h = Math.Max(180, DesktopHeight > 0 ? Math.Min(DesktopHeight, 360) : 180);
        NativeMethods.MoveWindow(_hostHwnd, 0, 0, w, h, false);
        if (_controlHwnd != IntPtr.Zero)
        {
            NativeMethods.MoveWindow(_controlHwnd, 0, 0, w, h, false);
        }

        NativeMethods.ShowWindow(_hostHwnd, NativeMethods.SwShowNoActivate);
        _hostHidden = false;
        _lastHostBounds = null;
    }

    public void SetWindowBounds(int x, int y, int width, int height, bool visible)
    {
        if (_hostHwnd == IntPtr.Zero) return;

        // 纹理模式不跟随布局：宿主是隐身的固定顶层窗口，位置/尺寸与会话无关。
        // 关键是不能响应 visible=false 去 SW_HIDE —— 窗口一隐藏，WGC 就停流，
        // 页面切走再回来时得重建整条捕获链，代价远大于让它继续隐身跑着。
        if (Presentation == MstscaxPresentation.CaptureTopLevel)
        {
            return;
        }

        if (!visible || width <= 0 || height <= 0)
        {
            // 连接中途不能 SW_HIDE（会打断 mstscax Connect），改用全透明 + 穿透保持连接不断
            if (_isLayeredChild && _state == MstscaxSurfaceState.Connecting)
            {
                SetLayeredStealth(true);
                return;
            }

            SetLayeredStealth(true);
            // 不能只看 _hostHidden：全屏 overlay 会把窗口搬来搬去，可见性可能被外部改过，
            // 标记却还停在旧值 —— 那样这次的隐藏会被跳过，窗口就留在屏幕上变成黑块。
            var visibleNow = NativeMethods.IsWindowVisible(_hostHwnd);
            if (!_hostHidden || visibleNow)
            {
                NativeMethods.ShowWindow(_hostHwnd, 0);
                if (visibleNow)
                {
                    Log(_connectionLog, "[mstscax] 已隐藏宿主窗口");
                }
            }

            _hostHidden = true;
            return;
        }

        var wasStealth = _stealthHidden;
        var bounds = (X: x, Y: y, Width: width, Height: height);

        // 去重要同时核对窗口的真实位置。
        //
        // 只比缓存是不够的：全屏时宿主窗口被 overlay 搬走并改过尺寸，缓存里却还是旧矩形；
        // 退出全屏后主控下发的恰好是「同一个矩形」，于是被判成没变、跳过 MoveWindow，
        // 窗口就停在全屏尺寸上（表现为退出全屏后画面铺满整个程序）。
        if (_lastHostBounds != bounds || !WindowMatchesBounds(bounds))
        {
            var sizeChanged = _lastHostBounds is not { } previous || previous.Width != width || previous.Height != height;

            // 宿主坐标相对于主窗口，控件坐标相对于宿主。
            // 同一次同步只移动宿主一次，避免随后的尺寸更新将宿主移回 (0, 0)。
            if (!NativeMethods.MoveWindow(_hostHwnd, x, y, width, height, true)) return;

            if (sizeChanged && _controlHwnd != IntPtr.Zero)
            {
                NativeMethods.MoveWindow(_controlHwnd, 0, 0, width, height, true);
            }

            _lastHostBounds = bounds;

            // ⚠️ 只在**尺寸**变化时补发：控件收下 SmartSizing 后只重排一次，
            // 宿主随后被放大（全屏）时它不会自己跟着缩，画面就停在原分辨率居中。
            if (sizeChanged)
            {
                ReapplySmartSizing(_connectionLog);
            }
        }

        SetLayeredStealth(false);

        if (_hostHidden || wasStealth || !NativeMethods.IsWindowVisible(_hostHwnd))
        {
            var wasHidden = !NativeMethods.IsWindowVisible(_hostHwnd) || wasStealth;
            NativeMethods.ShowWindow(_hostHwnd, NativeMethods.SwShowNoActivate);
            _hostHidden = false;
            if (wasHidden)
            {
                Log(_connectionLog, $"[mstscax] 已显示宿主窗口 {width}x{height} @({x},{y})");
            }

            // 隐藏再显示后控件不会自动重画，补一次 GDI 重绘即可
            // （多画面页长期验证过这条路径是够的；不需要尺寸抖动）
            NativeMethods.InvalidateRect(_hostHwnd, IntPtr.Zero, true);
            NativeMethods.UpdateWindow(_hostHwnd);
            if (_controlHwnd != IntPtr.Zero)
            {
                NativeMethods.InvalidateRect(_controlHwnd, IntPtr.Zero, true);
                NativeMethods.UpdateWindow(_controlHwnd);
            }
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

    /// <summary>
    /// 纹理模式专用的 Win32 声明与辅助（DWM 隐身、有效区域摆位、定向输入常量）。
    ///
    /// <para>就近声明而不动 <see cref="NativeMethods"/>：那个文件被整条 RDP 链共享，
    /// 这里的常量/导出只服务「宿主 TopLevel + 隐身」这一种形态，放一起便于审查影响面。</para>
    /// </summary>
    private static class CaptureNative
    {
        public const uint WsExToolWindow = 0x00000080;
        public const uint WsExNoActivate = 0x08000000;

        /// <summary>
        /// 纹理形态外层容器用的系统窗口类：普通 STATIC —— 无边框、无标题、无默认输入处理，
        /// 只当「顶层容器 + WGC 捕获目标 + DWM cloak 对象」。不能用 AtlAxWin：
        /// 那正是本类要拆开的两种职责。
        /// </summary>
        public const string ContainerClass = "STATIC";

        public const int DwmwaCloak = 13;
        public const int DwmwaCloaked = 14;

        public const uint WmKeyDown = 0x0100;
        public const uint WmKeyUp = 0x0101;
        public const uint WmChar = 0x0102;
        public const uint WmMouseMove = 0x0200;
        public const uint WmLButtonDown = 0x0201;
        public const uint WmLButtonUp = 0x0202;
        public const uint WmRButtonDown = 0x0204;
        public const uint WmRButtonUp = 0x0205;
        public const uint WmMButtonDown = 0x0207;
        public const uint WmMButtonUp = 0x0208;
        public const uint WmMouseWheel = 0x020A;

        public const int MkLButton = 0x0001;
        public const int MkRButton = 0x0002;
        public const int MkMButton = 0x0010;

        private const int SmCxScreen = 0;
        private const int SmCyScreen = 1;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool ScreenToClient(IntPtr hwnd, ref NativeMethods.POINT point);

        [DllImport("user32.dll")]
        public static extern bool IsChild(IntPtr parent, IntPtr child);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKeyW(uint code, uint mapType);

        /// <summary>
        /// 把宿主摆到主显示器中央。
        ///
        /// <para>为什么必须落在可见区域：完全位于屏幕外的窗口 DWM 不做合成，WGC 也就没有帧 ——
        /// 这是「纹理模式一片黑」最容易被误判成捕获失败的原因之一。</para>
        /// </summary>
        public static (int X, int Y) PlaceOnPrimaryMonitor(IntPtr hwnd, int width, int height)
        {
            var screenWidth = Math.Max(GetSystemMetrics(SmCxScreen), width);
            var screenHeight = Math.Max(GetSystemMetrics(SmCyScreen), height);
            var x = Math.Max(0, (screenWidth - width) / 2);
            var y = Math.Max(0, (screenHeight - height) / 2);
            NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, x, y, width, height,
                NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
            return (x, y);
        }

        /// <summary>
        /// 设置 <c>DWMWA_CLOAK</c> 并用 <c>DWMWA_CLOAKED</c> 回读校验。
        ///
        /// <para>只信 SetWindowAttribute 的返回值不够：系统 / 组策略可能显式允许或拒绝，
        /// 回读才是「窗口此刻确实不可见」的证据。回读为 2（被父窗口带隐）也视为成功。</para>
        /// </summary>
        public static bool TryCloak(IntPtr hwnd, out string detail)
        {
            var value = 1;
            var hr = DwmSetWindowAttribute(hwnd, DwmwaCloak, ref value, sizeof(int));
            if (hr != 0)
            {
                detail = $"DwmSetWindowAttribute(DWMWA_CLOAK) hr=0x{hr:X8}";
                return false;
            }

            var read = 0;
            var readHr = DwmGetWindowAttribute(hwnd, DwmwaCloaked, out read, sizeof(int));
            if (readHr != 0)
            {
                detail = $"DwmSetWindowAttribute 成功，但回读 DWMWA_CLOAKED 失败 hr=0x{readHr:X8}";
                return false;
            }

            detail = $"cloaked={read}";
            return read == 1 || read == 2;
        }

        /// <summary>只回读 <c>DWMWA_CLOAKED</c>（用于显示之后再确认一次隐身状态）。</summary>
        public static bool TryReadCloaked(IntPtr hwnd, out int value)
            => DwmGetWindowAttribute(hwnd, DwmwaCloaked, out value, sizeof(int)) == 0;

        public static int MakeLParam(int low, int high) => (high << 16) | (low & 0xFFFF);

        public static uint MapVirtualKey(uint code, uint mapType) => MapVirtualKeyW(code, mapType);

    }

    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;
        EndInputFailures();

        if (_ocx is not null)
        {
            if (_connectedDispatchSink is not null)
            {
                try { ComEventsHelper.Remove(_ocx, IidMsTscAxEvents, 2, _connectedDispatchSink); }
                catch (Exception error) { FailureLog.Write("mstscax.remove-connected-handler", error); }
                _connectedDispatchSink = null;
            }
            if (_loginCompleteDispatchSink is not null)
            {
                try { ComEventsHelper.Remove(_ocx, IidMsTscAxEvents, DispIdLoginComplete, _loginCompleteDispatchSink); }
                catch (Exception error) { FailureLog.Write("mstscax.remove-login-handler", error); }
                _loginCompleteDispatchSink = null;
            }
            if (_disconnectedDispatchSink is not null)
            {
                try { ComEventsHelper.Remove(_ocx, IidMsTscAxEvents, DispIdDisconnected, _disconnectedDispatchSink); }
                catch (Exception error) { FailureLog.Write("mstscax.remove-disconnected-handler", error); }
                _disconnectedDispatchSink = null;
            }
            _connectionLog = null;
            try { MstscaxInterop.TryCall(_ocx, _ocx.GetType(), "Disconnect", null, null); }
            catch (Exception error) { FailureLog.Write("mstscax.disconnect-control", error); }
        }

        // 断开是异步的：立刻 DestroyWindow 会让 mstscax 来不及回收内部线程与 GDI 对象。
        // 实测不等这一下，句柄数会残留数百个。
        System.Threading.Thread.Sleep(600);

        // 先销毁根窗口：纹理形态销毁外层容器（ATL 子宿主随父窗口一起销毁），
        // 原生形态销毁 ATL 宿主本身。
        if (_hostHwnd != IntPtr.Zero || _containerHwnd != IntPtr.Zero)
        {
            var root = RootHwnd;
            if (root != IntPtr.Zero) { NativeMethods.DestroyWindow(root); }
            _containerHwnd = IntPtr.Zero;
            _hostHwnd = IntPtr.Zero;
            _controlHwnd = IntPtr.Zero;
        }

        if (_ocx is not null)
        {
            try
            {
                if (Marshal.IsComObject(_ocx)) { Marshal.ReleaseComObject(_ocx); }
            }
            catch (Exception error) { FailureLog.Write("mstscax.release-control", error); }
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
