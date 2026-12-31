// -*- coding: utf-8 -*-
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Yomori.Services;

/// <summary>
/// 纹理模式（<see cref="Models.ClientModes.MstscaxCapture"/>）的画面管道：
/// 用 Windows.Graphics.Capture 按 HWND 捕获**宿主进程里那个 DWM 隐身窗口**，
/// 帧直接进 D3D11 纹理与同设备的合成交换链，再交给 WinUI 的 <see cref="SwapChainPanel"/>。
///
/// <para><b>为什么不是截图 + 编码</b>：计划书 §4 明确禁止 CPU 像素回读 / 图片编码 / 管道传图 ——
/// 那套做法在 60fps 下会把主控和内存都拖垮。这里全程 GPU：捕获帧给的是 ID3D11Texture2D，
/// 直接 <c>CopyResource</c> 到交换链后台缓冲，<c>Present</c> 后由 DWM 合进 XAML 树。
/// 默认关闭的卡关提醒仅从这些现成帧中低频抽样小块，不改变呈现链路。</para>
///
/// <para><b>线程纪律</b>：D3D 设备与交换链只在 UI 线程碰（与 <see cref="RdpD3DRenderer"/> 同一纪律，
/// 那条链上曾因跨线程调用导致整窗假死）。<c>FrameArrived</c> 在捕获线程回调，
/// 那里只取帧并投递，不做任何 D3D 调用。</para>
///
/// <para><b>生命周期</b>：一路一源、一源一活动视图（计划书 §4）。视图解绑即停捕获、释放 GPU 资源，
/// 但<u>不</u>影响 RDP 连接 —— 重新绑定会从当前画面继续。</para>
/// </summary>
public sealed class MstscaxCaptureSession : IDisposable
{
    private const string ChannelTag = "[mstscax-capture]";

    private readonly string _channelId;
    private readonly IMstscaxSurface? _surface;
    private readonly DispatcherQueue _dispatcher;
    private readonly Action<string>? _log;
    private static long s_nextSessionInstance;
    private readonly SurfaceCoordinator _surfaceState = new();
    private readonly SurfaceMountLease _mountLease;
    private SurfaceMountToken _surfaceMount => _mountLease.Current;
    private SurfaceMountToken _lastFailedMount;
    private long SessionInstance { get; } = Interlocked.Increment(ref s_nextSessionInstance);
    private IntPtr _sourceHwnd;
    private volatile bool _disposed;

    private SwapChainPanel? _panel;
    private IntPtr _panelPtr;

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDirect3DDevice? _rtDevice;
    private IDXGISwapChain1? _swapChain;
    private ID3D11Texture2D? _backBuffer;
    private bool _swapChainAttached;
    private const int CaptureBufferCount = 2;

    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private readonly object _frameGate = new();
    private Direct3D11CaptureFrame? _pendingFrame;
    private bool _presentQueued;
    private bool _faultQueued;
    private bool _resizing;
    private int _captureRevision;
    private int _queueDrops;
    private Exception? _lastQueueError;
    private SizeInt32 _size;
    private long _frames;
    private PreviewStallTextureProbe? _stallProbe;
    private string? _lastFault;
    private FailureLog.RepeatedFailure? _textureQueryFailure;
    private string? _textureQueryFailureStage;
    private DispatcherQueueTimer? _firstFrameTimer;
    private long _firstFrameStarted;
    private bool _firstFrameLate;
    private int _acquiredSinceSwapChain;
    private int _mismatchedFrames;
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(10);

    public MstscaxCaptureSession(string channelId, IMstscaxSurface surface, DispatcherQueue dispatcher,
        Action<string>? log)
    {
        _mountLease = new SurfaceMountLease(_surfaceState);
        _channelId = channelId;
        _surface = surface;
        _sourceHwnd = surface.CaptureHwnd;
        _dispatcher = dispatcher;
        _log = log;
    }

    // Viewer-only attachment to an existing cloaked top-level window. Never creates or reconnects an ActiveX session.
    internal MstscaxCaptureSession(string channelId, IntPtr source, DispatcherQueue dispatcher, Action<string>? log)
    {
        if (source == IntPtr.Zero) throw new ArgumentException(nameof(source));
        _mountLease = new SurfaceMountLease(_surfaceState);
        _channelId = channelId;
        _sourceHwnd = source;
        _dispatcher = dispatcher;
        _log = log;
    }

    // ---------------- 定向输入透传 ----------------
    //
    // 捕获只负责「看」，输入必须回到宿主进程才有意义（控件在那边）。
    // 会话本身不重新实现坐标换算，直接交给 surface —— 它知道控件客户区尺寸。

    public bool SendPointer(string action, string? button, double normalizedX, double normalizedY, int delta,
        Action<string>? log) => _surface != null && _surface.SendPointer(action, button, normalizedX, normalizedY, delta, log);

    public bool SendKey(int virtualKey, int scanCode, bool down, int modifiers, Action<string>? log)
        => _surface != null && _surface.SendKey(virtualKey, scanCode, down, modifiers, log);

    public bool SendText(string text, Action<string>? log) => _surface != null && _surface.SendText(text, log);

    /// <summary>捕获是否正在跑（已绑视图且会话已启动）。</summary>
    public bool IsRunning => _session is not null;

    /// <summary>当前绑定的面板（null = 没有视图）。</summary>
    public SwapChainPanel? BoundPanel => _panel;

    internal SurfaceMountToken LastFailedMount => _lastFailedMount;

    internal bool IsCurrentFallbackFailure(SurfaceMountToken failedMount, IntPtr currentSourceHwnd)
        => !failedMount.IsEmpty && failedMount == _lastFailedMount && _lastFault is not null && !IsRunning &&
            _sourceHwnd == currentSourceHwnd;

    internal void MarkFallbackOutcome(SurfaceMountToken failedMount, SurfaceFallbackState outcome)
    {
        if (!failedMount.IsEmpty && failedMount == _lastFailedMount)
            _surfaceState.SetRetiredFallback(failedMount, outcome);
    }

    internal bool IsForSurface(IMstscaxSurface surface) => ReferenceEquals(_surface, surface);

    // Same UI dispatcher as PresentPending; never creates or binds a preview.
    internal bool RequestStallSample(object owner, long nowMs)
    {
        if (_disposed || !IsRunning || _panel is not { IsLoaded: true } ||
            !_swapChainAttached || _surface?.State != MstscaxSurfaceState.Connected) return false;
        (_stallProbe ??= new(_channelId)).Request(owner, _captureRevision, nowMs);
        return true;
    }

    internal PreviewStallSample? TakeStallSample(object owner, long nowMs)
        => _context is null || !IsRunning || _panel is not { IsLoaded: true } ||
            _surface?.State != MstscaxSurfaceState.Connected
                ? null : _stallProbe?.TryTake(owner, _context, _captureRevision, nowMs);

    internal void ReportPreviewStallState(int revision, SurfaceStallState state)
    {
        if (revision == _captureRevision)
            _surfaceState.SetStall(_surfaceMount, state);
    }

    internal void CancelStallSample(object owner) => _stallProbe?.Cancel(owner);
    internal int StallPreviewRevision => _captureRevision;

    /// <summary>最近一次致命错误（源窗口关闭 / 设备丢失 / 启动失败）。</summary>
    public string LastError => _lastFault ?? string.Empty;

    /// <summary>已呈现的帧数（诊断用；判断画面是否在动必须以远端内容变化为准）。</summary>
    public long PresentedFrames => Interlocked.Read(ref _frames);

    /// <summary>捕获源不可用（窗口被销毁、捕获被系统停掉、设备丢失）时触发，参数为原因。</summary>
    public event Action<string>? Faulted;

    /// <summary>画面尺寸（捕获到的内容像素）变化时触发，供上层记录/诊断。</summary>
    public event Action<int, int>? FrameSizeChanged;

    /// <summary>至少一帧已复制并呈现到交换链（在 UI 线程触发）。</summary>
    public event Action? FramePresented;

    /// <summary>
    /// 绑定一个视图并开始捕获。重复绑定同一个面板是空操作；换面板会先解绑旧的。
    /// <b>必须在 UI 线程调用。</b>
    /// </summary>
    public bool Bind(SwapChainPanel panel)
    {
        if (_disposed || panel is null) { return false; }
        _lastFailedMount = default;
        if (_sourceHwnd == IntPtr.Zero) return Fault("bind-source-missing", "捕获源窗口尚未就绪。");

        if (ReferenceEquals(_panel, panel) && _session is not null) { return true; }

        if (_panel is not null) { Unbind(_panel); }

        _panel = panel;
        _lastFault = null;
        Interlocked.Exchange(ref _frames, 0);
        _mountLease.Mount(null, _channelId, SessionInstance, SurfaceIdentity.ForWindow(panel),
            SurfacePresentationMode.MstscaxCapture);

        var stage = "get-panel-interop";
        try
        {
            _panelPtr = ((IWinRTObject)panel).NativeObject.ThisPtr;
            stage = "check-support";
            if (!GraphicsCaptureSession.IsSupported())
            {
                return Fault(stage, "本系统不支持窗口捕获（Windows.Graphics.Capture 不可用）。");
            }

            _surfaceState.BeginTrackedGpuAllocation(_surfaceMount);
            stage = "create-device";
            if (!CreateDevice(ref stage))
            {
                return false;
            }

            stage = "create-item-for-window";
            var iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760"); // IGraphicsCaptureItem
            var raw = CreateItemForWindow(_sourceHwnd, iid);
            try
            {
                stage = "project-capture-item";
                _item = GraphicsCaptureItem.FromAbi(raw) ?? throw new CaptureInteropException(stage, 0);
            }
            finally
            {
                Marshal.Release(raw);
            }

            stage = "subscribe-item-closed";
            _item.Closed += OnItemClosed;

            _size = _item.Size;
            if (_size.Width < 1 || _size.Height < 1)
            {
                return Fault("invalid-capture-size", $"捕获源尺寸无效 {_size.Width}x{_size.Height}。");
            }

            stage = "create-frame-pool";
            var pool = Direct3D11CaptureFramePool.Create(
                _rtDevice!, DirectXPixelFormat.B8G8R8A8UIntNormalized, CaptureBufferCount, _size);
            if (pool is null) return Fault(stage, "创建捕获帧池失败。");
            lock (_frameGate) { _pool = pool; }

            stage = "create-swap-chain";
            if (!CreateSwapChain(_size.Width, _size.Height, ref stage)) { return false; }

            stage = "subscribe-frame-arrived";
            pool.FrameArrived += OnFrameArrived;
            stage = "create-capture-session";
            _session = pool.CreateCaptureSession(_item);

            // 捕获边框（IsBorderRequired）是 20348+ 才进投影的成员：本工程目标 19041，
            // 直接编译会 CS1061，所以用反射写；属性不存在时静默跳过（画面内容不受影响）。
            try
            {
                _session.GetType().GetProperty("IsBorderRequired")?.SetValue(_session, false);
            }
            catch (Exception ex) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.bind.bc0370f0", handledRoute: true);
                Record("disable-capture-border", ex, level: FailureLog.Level.Warning);
            }

            // 远端光标已经画在 mstscax 的画面里，再叠一个本机光标会变成双指针。
            try { _session.IsCursorCaptureEnabled = false; }
            catch (Exception ex) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.bind.aee68faf", handledRoute: true);
                Record("disable-capture-cursor", ex, level: FailureLog.Level.Warning);
            }

            stage = "start-capture";
            _session.StartCapture();
            _surfaceState.SetGpuResources(_surfaceMount, SurfaceGpuResourceState.Ready);
            ArmFirstFrameTimer();
            Log($"已开始捕获 0x{_sourceHwnd.ToInt64():X} {_size.Width}x{_size.Height}");
            return true;
        }
        catch (Exception ex)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.bind.a0c2c0be", handledRoute: true);
            return Fault(stage, $"启动捕获失败：{ex.GetType().Name}: {ex.Message}", ex);
        }
    }

    /// <summary>解开视图并停止捕获。<b>必须在 UI 线程调用。</b></summary>
    public void Unbind(SwapChainPanel? panel)
    {
        if (panel is not null && !ReferenceEquals(_panel, panel))
        {
            return;
        }

        StopCapture();
        _panel = null;
        _panelPtr = IntPtr.Zero;
    }

    /// <summary>换源窗口（宿主重启后同一个通道拿到新句柄时用）。</summary>
    public void RetargetWindow(IntPtr sourceHwnd)
    {
        if (sourceHwnd == _sourceHwnd) return;
        var panel = _panel;
        Unbind(panel);
        _sourceHwnd = sourceHwnd;
        if (panel is not null) Bind(panel);
    }

    private bool CreateDevice(ref string stage)
    {
        stage = "create-hardware-device";
        var rc = D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 },
            out var device);
        if (rc.Failure || device is null)
        {
            Record("create-hardware-device", code: rc.Code, level: FailureLog.Level.Warning);
            DisposeResource(device, "dispose-unusable-hardware-device");
            stage = "create-warp-device";
            rc = D3D11.D3D11CreateDevice(
                null,
                DriverType.Warp,
                DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_0 },
                out device);
            if (rc.Failure || device is null)
            {
                DisposeResource(device, "dispose-unusable-warp-device");
                return Fault("create-warp-device", "D3D11CreateDevice 失败（硬件与 WARP 都不可用）。", code: rc.Code);
            }
            Record("using-warp-device", level: FailureLog.Level.Info);
        }

        _device = device;
        stage = "get-immediate-context";
        _context = device.ImmediateContext;

        // WGC 的帧池只认 WinRT 的 IDirect3DDevice：用 d3d11.dll 的桥接导出把 DXGI 设备包一层。
        // 两者必须指向同一个设备，否则帧纹理无法被本设备的上下文直接 CopyResource。
        stage = "query-dxgi-device";
        using (var dxgiDevice = device.QueryInterface<IDXGIDevice>())
        {
            stage = "wrap-winrt-device";
            var hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var inspectable);
            if (hr != 0 || inspectable == IntPtr.Zero)
            {
                return Fault("wrap-winrt-device", $"CreateDirect3D11DeviceFromDXGIDevice 失败 0x{hr:X8}。", code: hr);
            }

            try
            {
                stage = "project-winrt-device";
                _rtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
            }
            finally
            {
                Marshal.Release(inspectable);
            }
        }

        return _rtDevice is not null || Fault("project-winrt-device", "D3D11 WinRT 设备为空。");
    }

    private bool CreateSwapChain(int width, int height, ref string stage)
    {
        if (_device is null || _context is null) return Fault("swap-chain-device-missing", "创建交换链时 D3D11 设备尚未就绪。");

        var desc = new SwapChainDescription1
        {
            Width = (uint)width,
            Height = (uint)height,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Ignore,
        };

        stage = "query-swap-chain-adapter";
        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();

        stage = "create-swap-chain";
        _swapChain = factory.CreateSwapChainForComposition(_device, desc);
        if (_swapChain is null) return Fault("create-swap-chain-empty", "CreateSwapChainForComposition 返回空。");

        stage = "get-back-buffer";
        _backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        if (_panelPtr == IntPtr.Zero || _panel is null) return Fault("swap-chain-panel-unavailable", "视图面板已失效。");

        // 首帧成功 Present 后再挂交换链，避免显示未写入的后台缓冲。
        _swapChainAttached = false;

        // 面板 DIP 尺寸 = 捕获像素尺寸，外层 Viewbox(Uniform) 负责等比缩放 + 黑边。
        stage = "set-panel-dimensions";
        _panel.Width = width;
        _panel.Height = height;
        return true;
    }

    private unsafe void SetPanelSwapChain(IntPtr swapChain)
    {
        if (_panelPtr == IntPtr.Zero) { return; }

        var iid = new Guid("63aad0b8-7c24-40ff-85a8-640d944cc325"); // ISwapChainPanelNative
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(_panelPtr, ref iid, out var native));
        try
        {
            var vtable = *(IntPtr**)native;
            var setSwapChain = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtable[3];
            Marshal.ThrowExceptionForHR(setSwapChain(native, swapChain));
        }
        finally
        {
            Marshal.Release(native);
            GC.KeepAlive(_panel);
        }
    }

    /// <summary>帧到达时只取最新帧，D3D 操作统一排到 UI 调度队列。</summary>
    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        int revision;
        lock (_frameGate)
        {
            if (_disposed || _resizing || _faultQueued || !ReferenceEquals(sender, _pool)) return;
            revision = _captureRevision;
        }

        Direct3D11CaptureFrame? frame;
        try
        {
            frame = sender.TryGetNextFrame();
        }
        catch (Exception ex)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.on-frame-arrived.cfe035f4", handledRoute: true);
            PostFault("get-next-frame", $"取帧失败：{ex.GetType().Name} (0x{ex.HResult:X8}): {ex.Message}", sender, ex, revision);
            return;
        }

        if (frame is null) { return; }

        Direct3D11CaptureFrame? replaced = frame;
        var enqueue = false;
        lock (_frameGate)
        {
            if (!_disposed && !_resizing && !_faultQueued && ReferenceEquals(sender, _pool) && revision == _captureRevision)
            {
                // Retain only the newest frame for this binding and this pool revision.
                replaced = _pendingFrame;
                _pendingFrame = frame;
                if (_acquiredSinceSwapChain < int.MaxValue) _acquiredSinceSwapChain++;
                enqueue = !_presentQueued;
                _presentQueued = true;
            }
        }
        DisposeResource(replaced, "dispose-replaced-frame");
        if (!enqueue || TryEnqueue(() => PresentPending(sender, revision), out var enqueueError)) return;

        Direct3D11CaptureFrame? rejected;
        bool firstRejection;
        lock (_frameGate)
        {
            if (!ReferenceEquals(sender, _pool) || revision != _captureRevision) return;
            rejected = _pendingFrame;
            _pendingFrame = null;
            _presentQueued = false;
            firstRejection = _queueDrops == 0;
            _lastQueueError = enqueueError;
            if (_queueDrops < int.MaxValue) _queueDrops++;
        }
        if (firstRejection) Record("enqueue-present", enqueueError, level: FailureLog.Level.Warning);
        DisposeResource(rejected, "dispose-unpublished-frame");
    }

    /// <summary>UI 线程：把最新帧拷进交换链并呈现。</summary>
    private void PresentPending(Direct3D11CaptureFramePool sender, int revision)
    {
        Direct3D11CaptureFrame? frame;
        int queueDrops;
        Exception? lastQueueError;
        lock (_frameGate)
        {
            if (_disposed || !ReferenceEquals(sender, _pool) || revision != _captureRevision) return;
            _presentQueued = false;
            frame = _pendingFrame;
            _pendingFrame = null;
            queueDrops = _queueDrops;
            _queueDrops = 0;
            lastQueueError = _lastQueueError;
            _lastQueueError = null;
        }
        if (queueDrops != 0) Record("enqueue-present-recovered", lastQueueError, observations: queueDrops, level: FailureLog.Level.Info);
        if (frame is null) return;

        var stage = "read-frame-size";
        try
        {
            var content = frame.ContentSize;
            if (content.Width < 1 || content.Height < 1) { return; }

            if (content.Width != _size.Width || content.Height != _size.Height)
            {
                // Recreate 会回收池中的纹理，本帧必须先归还，且不能继续拷贝旧尺寸表面。
                DisposeResource(frame, "dispose-frame-before-resize");
                frame = null;
                Resize(content);
                return;
            }

            if (_swapChain is null || _context is null || _backBuffer is null)
            {
                DisposeResource(frame, "dispose-frame-without-resources");
                frame = null;
                Fault("present-resources-unavailable", "捕获帧已到达，呈现资源未就绪。");
                return;
            }

            stage = "read-texture";
            using var source = TryGetFrameTexture(frame.Surface);
            if (source is null) { return; }

            // Recreate 后池中可能还有旧尺寸表面，等下一张匹配的帧，避免越界拷贝和呈现残留像素。
            stage = "read-texture-dimensions";
            var sourceDesc = source.Description;
            if (sourceDesc.Width != (uint)content.Width || sourceDesc.Height != (uint)content.Height)
            {
                if (_mismatchedFrames < int.MaxValue) _mismatchedFrames++;
                return;
            }
            stage = "copy-back-buffer";
            _context.CopyResource(_backBuffer, source);
            // Stage the actual frame going to the swap chain. A failed Present goes through
            // Fault/StopCapture and drops the pending sample before the UI can consume it.
            if (_stallProbe is { } probe && _device is { } device)
                probe.QueueForPresent(frame, static value => value.SystemRelativeTime, device, _context, source, revision);

            // 不等待 vsync：UI 线程在这里阻塞会拖慢整个 XAML 树；
            // 帧节奏本来就由捕获源决定，合成器自己会在下一次合成时取最新内容。
            stage = "present-swap-chain";
            var result = _swapChain.Present(0, PresentFlags.None);
            result.CheckError();
            if (result.Code != 0) _stallProbe?.Dispose();
            var firstForChain = !_swapChainAttached;
            if (firstForChain)
            {
                stage = "bind-first-frame-swap-chain";
                SetPanelSwapChain(_swapChain.NativePointer);
                _swapChainAttached = true;
            }
            var committed = !result.Failure;
            var sequence = Interlocked.Increment(ref _frames);
            if (committed)
                _surfaceState.CommitPresent(_surfaceMount, SurfacePresentationMode.MstscaxCapture, sequence);
            if (firstForChain)
            {
                if (_firstFrameLate)
                    Record("first-frame-recovered", elapsedMs: FirstFrameElapsed(), level: FailureLog.Level.Info);
                StopFirstFrameTimer();
                DisposeResource(frame, "dispose-presented-frame");
                frame = null;
                Notify(FramePresented, handler => handler(), "frame-presented-subscriber");
            }
        }
        catch (Exception ex)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.present-pending.6baed5fe", handledRoute: true);
            // Return this checked-out frame before Fault disposes the pool.
            DisposeResource(frame, "dispose-frame-after-present-failure");
            frame = null;
            Fault(stage, $"呈现失败：{ex.GetType().Name} (0x{ex.HResult:X8}): {ex.Message}", ex);
        }
        finally
        {
            DisposeResource(frame, "dispose-presented-frame");
        }
    }

    private bool Resize(SizeInt32 size)
    {
        Log($"内容尺寸变化 {_size.Width}x{_size.Height} → {size.Width}x{size.Height}，重建捕获与交换链");
        _stallProbe?.Dispose();

        Direct3D11CaptureFrame? pending;
        lock (_frameGate)
        {
            _resizing = true;
            _captureRevision++;
            pending = _pendingFrame;
            _pendingFrame = null;
            _presentQueued = false;
            _acquiredSinceSwapChain = 0;
            _surfaceState.InvalidateFrameEvidence(_surfaceMount);
        }
        StopFirstFrameTimer();
        _surfaceState.BeginTrackedGpuAllocation(_surfaceMount);
        var stage = "recreate-pool";
        try
        {
            DisposeResource(pending, "dispose-pending-frame-before-resize");
            _pool?.Recreate(_rtDevice!, DirectXPixelFormat.B8G8R8A8UIntNormalized, CaptureBufferCount, size);

            stage = "release-old-back-buffer";
            _backBuffer?.Dispose();
            _backBuffer = null;

            if (_swapChain is not null)
            {
                stage = "unbind-old-swap-chain";
                if (_swapChainAttached) SetPanelSwapChain(IntPtr.Zero);
                _swapChainAttached = false;
                stage = "release-old-swap-chain";
                _swapChain.Dispose();
                _swapChain = null;
            }

            _size = size;
            stage = "recreate-swap-chain";
            var ok = CreateSwapChain(size.Width, size.Height, ref stage);
            if (ok)
            {
                _surfaceState.SetGpuResources(_surfaceMount, SurfaceGpuResourceState.Ready);
                ArmFirstFrameTimer();
                Notify(FrameSizeChanged, handler => handler(size.Width, size.Height), "frame-size-subscriber");
            }
            return ok;
        }
        catch (Exception ex)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.resize.2daf635a", handledRoute: true);
            return Fault(stage, $"重建捕获缓冲失败：{ex.GetType().Name}: {ex.Message}", ex);
        }
        finally
        {
            lock (_frameGate) { _resizing = false; }
        }
    }

    /// <summary>从捕获帧的 <c>IDirect3DSurface</c> 取出底层 D3D11 纹理（零拷贝）。</summary>
    private sealed class CaptureInteropException(string stage, int hr)
        : COMException($"{stage}: 0x{hr:X8}", hr)
    {
        internal string Stage { get; } = stage;
    }

    private ID3D11Texture2D? TryGetFrameTexture(IDirect3DSurface surface)
    {
        try
        {
            var texture = GetTexture(surface);
            FinishTextureQueryFailure(recovered: true);
            return texture;
        }
        catch (CaptureInteropException ex) when (!IsDeviceLoss(ex.HResult))
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.try-get-frame-textu.57af06d2", handledRoute: true);
            // A single unusable frame can be followed by a valid one, especially after a pool resize.
            if (_textureQueryFailureStage != ex.Stage)
            {
                FinishTextureQueryFailure(recovered: false);
                _textureQueryFailureStage = ex.Stage;
                _textureQueryFailure = new FailureLog.RepeatedFailure("mstscax-capture." + ex.Stage, correlation: _channelId);
            }
            _textureQueryFailure!.Report(ex);
            return null;
        }
    }

    private void FinishTextureQueryFailure(bool recovered)
    {
        _textureQueryFailure?.End(recovered);
        _textureQueryFailure = null;
        _textureQueryFailureStage = null;
    }

    private static unsafe ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        var surfacePtr = ((IWinRTObject)surface).NativeObject.ThisPtr;

        var accessIid = new Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"); // IDirect3DDxgiInterfaceAccess
        var hr = Marshal.QueryInterface(surfacePtr, ref accessIid, out var access);
        RequireInteropObject("query-dxgi-surface-access", hr, access);

        try
        {
            var textureIid = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c"); // ID3D11Texture2D
            var vtable = *(IntPtr**)access;
            var getInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtable[3];
            IntPtr texture = IntPtr.Zero;
            var result = getInterface(access, &textureIid, &texture);
            RequireInteropObject("get-d3d-texture-interface", result, texture);
            return new ID3D11Texture2D(texture);
        }
        finally
        {
            Marshal.Release(access);
        }
    }

    /// <summary>
    /// 用 QI 取 <c>IGraphicsCaptureItemInterop</c> 再 <c>CreateForWindow</c>。
    ///
    /// <para>不走 <c>As&lt;T&gt;</c>：它是非 WinRT 的 [ComImport] 接口，直接按 vtable 调更可控，
    /// 也不用猜投影层对未知 IID 的包装方式。</para>
    /// </summary>
    private unsafe IntPtr CreateItemForWindow(IntPtr hwnd, Guid itemIid)
    {
        // GraphicsCaptureItem 是「激活工厂」而不是实例：用 RoGetActivationFactory 拿它的静态工厂。
        var className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        var hr = NativeMethods.WindowsCreateString(className, className.Length, out var hstring);
        RequireInteropObject("create-hstring", hr, hstring);

        try
        {
            var interopIid = new Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"); // IGraphicsCaptureItemInterop
            hr = NativeMethods.RoGetActivationFactory(hstring, ref interopIid, out var factory);
            RequireInteropObject("get-capture-activation-factory", hr, factory);

            try
            {
                var vtable = *(IntPtr**)factory;
                // IUnknown 之后：CreateForWindow、CreateForMonitor
                var createForWindow = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)vtable[3];
                IntPtr item = IntPtr.Zero;
                var result = createForWindow(factory, hwnd, &itemIid, &item);
                RequireInteropObject("create-item-for-window", result, item);
                return item;
            }
            finally
            {
                Marshal.Release(factory);
            }
        }
        finally
        {
            var deleted = NativeMethods.WindowsDeleteString(hstring);
            if (deleted != 0) Record("delete-hstring", code: deleted);
        }
    }

    private static void RequireInteropObject(string stage, int hr, IntPtr value)
    {
        if (hr != 0 || value == IntPtr.Zero) throw new CaptureInteropException(stage, hr);
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args)
        => PostFault("source-closed", "捕获源窗口已关闭（宿主可能已退出）。", sender);

    private bool IsCurrentSource(object source, int? revision) =>
        !_disposed && (ReferenceEquals(source, _pool) || ReferenceEquals(source, _item)) &&
        (revision is null || revision == _captureRevision);

    private void PostFault(string stage, string reason, object source, Exception? error = null, int? revision = null)
    {
        lock (_frameGate)
        {
            if (_faultQueued || !IsCurrentSource(source, revision)) return;
            _faultQueued = true;
        }
        if (TryEnqueue(() =>
        {
            lock (_frameGate)
            {
                if (!IsCurrentSource(source, revision))
                {
                    if (ReferenceEquals(source, _pool)) _faultQueued = false;
                    return;
                }
            }
            Fault(stage, reason, error);
        }, out var enqueueError)) return;

        Record(stage, error);
        Record("enqueue-fault", enqueueError);
    }

    private bool TryEnqueue(DispatcherQueueHandler action, out Exception? error)
    {
        error = null;
        try { return _dispatcher.TryEnqueue(action); }
        catch (Exception ex) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.try-enqueue.970dca05", handledRoute: true);
            error = ex; return false;
        }
    }

    private static bool IsDeviceLoss(int code) => code is unchecked((int)0x887A0005)
        or unchecked((int)0x887A0006) or unchecked((int)0x887A0007) or unchecked((int)0x887A0020);

    private bool Fault(string stage, string reason, Exception? error = null, int? code = null)
    {
        if (error is CaptureInteropException interop) stage = interop.Stage;
        Record(stage, error, code);
        if ((code ?? error?.HResult) is { } result && IsDeviceLoss(result) && _device is not null)
        {
            try { Record("device-removed-reason", code: _device.DeviceRemovedReason.Code); }
            catch (Exception ex) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.fault.f19cae5a", handledRoute: true);
                Record("query-device-removed-reason", ex);
            }
        }
        _lastFault = reason;
        _lastFailedMount = _surfaceMount;
        StopCapture();
        Log($"!! {reason}");
        Notify(Faulted, handler => handler(reason), "fault-subscriber");
        return false;
    }

    private void StopCapture()
    {
        var releasingMount = _surfaceMount;
        var ownedResources = _device is not null || _context is not null || _rtDevice is not null
            || _swapChain is not null || _backBuffer is not null || _session is not null
            || _pool is not null || _stallProbe is not null;
        _surfaceState.SetGpuResources(releasingMount, ownedResources
            ? SurfaceGpuResourceState.Releasing : SurfaceGpuResourceState.NotAllocated);
        var released = DisposeResource(_stallProbe, "dispose-stall-probe");
        _stallProbe = null;
        StopFirstFrameTimer();
        FinishTextureQueryFailure(recovered: false);
        Direct3D11CaptureFramePool? pool;
        GraphicsCaptureItem? item;
        Direct3D11CaptureFrame? pending;
        int queueDrops;
        Exception? lastQueueError;
        lock (_frameGate)
        {
            pool = _pool;
            item = _item;
            pending = _pendingFrame;
            queueDrops = _queueDrops;
            lastQueueError = _lastQueueError;
            _pool = null;
            _item = null;
            _pendingFrame = null;
            _presentQueued = false;
            _faultQueued = false;
            _queueDrops = 0;
            _lastQueueError = null;
            _acquiredSinceSwapChain = 0;
            _captureRevision++;
        }
        _mountLease.Retire(releasingMount);
        if (queueDrops != 0) Record("enqueue-present-ended", lastQueueError, observations: queueDrops, level: FailureLog.Level.Warning);
        var session = _session;
        _session = null;

        if (pool is not null)
        {
            try { pool.FrameArrived -= OnFrameArrived; }
            catch (Exception ex) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.stop-capture.a5e4edeb", handledRoute: true);
                released = false;
                Record("remove-frame-handler", ex);
            }
        }
        if (item is not null)
        {
            try { item.Closed -= OnItemClosed; }
            catch (Exception ex) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.stop-capture.a70dc688", handledRoute: true);
                released = false;
                Record("remove-closed-handler", ex);
            }
        }

        released &= DisposeResource(pending, "dispose-pending-frame");
        released &= DisposeResource(session, "dispose-session");
        released &= DisposeResource(pool, "dispose-pool");

        // 先摘交换链再释放：面板还引用着它的时候释放会掉进 DComp 的悬空引用
        released &= !_swapChainAttached || _panelPtr != IntPtr.Zero;
        if (_panelPtr != IntPtr.Zero && _swapChainAttached)
        {
            try { SetPanelSwapChain(IntPtr.Zero); }
            catch (Exception ex) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.stop-capture.2282925a", handledRoute: true);
                released = false;
                Record("detach-swap-chain", ex);
            }
        }

        released &= DisposeResource(_backBuffer, "dispose-back-buffer");
        _backBuffer = null;
        released &= DisposeResource(_swapChain, "dispose-swap-chain");
        _swapChain = null;

        _swapChainAttached = false;
        released &= DisposeResource(_rtDevice as IDisposable, "dispose-winrt-device");
        _rtDevice = null;
        released &= DisposeResource(_context, "dispose-context");
        _context = null;
        released &= DisposeResource(_device, "dispose-device");
        _device = null;
        // Callback retirement is not evidence that native resources were disposed.
        _mountLease.CompleteGpuRelease(releasingMount, released);
    }

    private void ArmFirstFrameTimer()
    {
        _mismatchedFrames = 0;
        _firstFrameStarted = Stopwatch.GetTimestamp();
        try
        {
            var timer = _dispatcher.CreateTimer();
            timer.Interval = FirstFrameTimeout;
            timer.IsRepeating = false;
            timer.Tick += OnFirstFrameTimeout;
            _firstFrameTimer = timer;
            timer.Start();
        }
        catch (Exception ex) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.arm-first-frame-tim.f048b3f9", handledRoute: true);
            Record("start-first-frame-timer", ex);
        }
    }

    private long FirstFrameElapsed() => (long)Stopwatch.GetElapsedTime(_firstFrameStarted).TotalMilliseconds;

    private void OnFirstFrameTimeout(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || !ReferenceEquals(sender, _firstFrameTimer) || _swapChainAttached || _session is null) return;
        int acquired;
        lock (_frameGate) { acquired = _acquiredSinceSwapChain; }
        _firstFrameLate = true;
        _surfaceState.MarkFirstFrameUnavailable(_surfaceMount);
        Record(acquired == 0 ? "first-frame-not-captured" : "first-frame-not-presented", observations: acquired,
            elapsedMs: FirstFrameElapsed(), level: FailureLog.Level.Warning);
        if (_mismatchedFrames != 0)
            Record("first-frame-size-mismatch", observations: _mismatchedFrames,
                elapsedMs: FirstFrameElapsed(), level: FailureLog.Level.Warning);
    }

    private void StopFirstFrameTimer()
    {
        var timer = _firstFrameTimer;
        _firstFrameTimer = null;
        _firstFrameLate = false;
        if (timer is null) return;
        try { timer.Stop(); timer.Tick -= OnFirstFrameTimeout; }
        catch (Exception ex) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.stop-first-frame-ti.8b4e8cbc", handledRoute: true);
            Record("stop-first-frame-timer", ex);
        }
    }

    private void Record(string stage, Exception? error = null, int? code = null, FailureLog.Level level = FailureLog.Level.Error,
        int? observations = null, long? elapsedMs = null) =>
        FailureLog.Write("mstscax-capture." + stage, error, _channelId, code, level, observations, elapsedMs);

    private bool DisposeResource(IDisposable? value, string stage)
    {
        try { value?.Dispose(); return true; }
        catch (Exception ex) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.dispose-resource.136818f2", handledRoute: true);
            Record(stage, ex);
            return false;
        }
    }

    private void Notify<T>(T? subscribers, Action<T> invoke, string stage) where T : Delegate
    {
        if (subscribers is null) return;
        foreach (T handler in subscribers.GetInvocationList())
        {
            try { invoke(handler); }
            catch (Exception ex) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.notify.78fb68e0", handledRoute: true);
                Record(stage, ex);
            }
        }
    }

    private void Log(string message)
    {
        try { _log?.Invoke($"{ChannelTag} [{_channelId}] {message}"); }
        catch (Exception ex) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.mstscax-capture-sessio.log.8101d1de", handledRoute: true);
            Record("log-callback", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopCapture();
        _panel = null;
        _panelPtr = IntPtr.Zero;
        Faulted = null;
        FrameSizeChanged = null;
        FramePresented = null;
    }

    /// <summary>把 DXGI 设备包成 WinRT 的 <see cref="IDirect3DDevice"/>（WGC 帧池要求）。</summary>
    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);
}
