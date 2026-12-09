// -*- coding: utf-8 -*-
using System;
using System.Runtime.CompilerServices;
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
/// 直接 <c>CopyResource</c> 到交换链后台缓冲，<c>Present</c> 后由 DWM 合进 XAML 树。</para>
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

    // 捕获重试会重建会话。同一宿主的相同错误只记一次，换宿主或恢复捕获后重新记录。
    private static readonly ConditionalWeakTable<IMstscaxSurface, string> LastCaptureItemFailure = new();

    private readonly string _channelId;
    private readonly IMstscaxSurface _surface;
    private readonly DispatcherQueue _dispatcher;
    private readonly Action<string>? _log;
    private IntPtr _sourceHwnd;
    private bool _disposed;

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
    private Direct3D11CaptureFrame? _pendingFrame;
    private int _presentQueued;
    private SizeInt32 _size;
    private long _frames;
    private string? _lastFault;

    public MstscaxCaptureSession(string channelId, IMstscaxSurface surface, DispatcherQueue dispatcher,
        Action<string>? log)
    {
        _channelId = channelId;
        _surface = surface;
        _sourceHwnd = surface.CaptureHwnd;
        _dispatcher = dispatcher;
        _log = log;
    }

    // ---------------- 定向输入透传 ----------------
    //
    // 捕获只负责「看」，输入必须回到宿主进程才有意义（控件在那边）。
    // 会话本身不重新实现坐标换算，直接交给 surface —— 它知道控件客户区尺寸。

    public bool SendPointer(string action, string? button, double normalizedX, double normalizedY, int delta,
        Action<string>? log) => _surface.SendPointer(action, button, normalizedX, normalizedY, delta, log);

    public bool SendKey(int virtualKey, int scanCode, bool down, int modifiers, Action<string>? log)
        => _surface.SendKey(virtualKey, scanCode, down, modifiers, log);

    public bool SendText(string text, Action<string>? log) => _surface.SendText(text, log);

    /// <summary>捕获是否正在跑（已绑视图且会话已启动）。</summary>
    public bool IsRunning => _session is not null;

    /// <summary>当前绑定的面板（null = 没有视图）。</summary>
    public SwapChainPanel? BoundPanel => _panel;

    internal bool IsForSurface(IMstscaxSurface surface) => ReferenceEquals(_surface, surface);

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
        if (_disposed || _sourceHwnd == IntPtr.Zero || panel is null) { return false; }

        if (ReferenceEquals(_panel, panel) && _session is not null) { return true; }

        if (_panel is not null) { Unbind(_panel); }

        _panel = panel;
        _panelPtr = ((IWinRTObject)panel).NativeObject.ThisPtr;
        _lastFault = null;
        Interlocked.Exchange(ref _frames, 0);

        try
        {
            if (!GraphicsCaptureSession.IsSupported())
            {
                return Fault("本系统不支持窗口捕获（Windows.Graphics.Capture 不可用）。");
            }

            if (!CreateDevice())
            {
                return false;
            }

            var (raw, stage, hr) = CreateItemForWindow(_sourceHwnd);
            if (raw == IntPtr.Zero)
            {
                return ReportCaptureItemFailure(stage, hr);
            }
            try
            {
                _item = GraphicsCaptureItem.FromAbi(raw);
            }
            finally
            {
                Marshal.Release(raw);
            }

            _item.Closed += OnItemClosed;

            _size = _item.Size;
            if (_size.Width < 1 || _size.Height < 1)
            {
                return Fault($"捕获源尺寸无效 {_size.Width}x{_size.Height}。");
            }

            _pool = Direct3D11CaptureFramePool.Create(
                _rtDevice!, DirectXPixelFormat.B8G8R8A8UIntNormalized, CaptureBufferCount, _size);
            if (_pool is null) { return Fault("创建捕获帧池失败。"); }

            if (!CreateSwapChain(_size.Width, _size.Height)) { return false; }

            _pool.FrameArrived += OnFrameArrived;
            _session = _pool.CreateCaptureSession(_item);

            // 捕获边框（IsBorderRequired）是 20348+ 才进投影的成员：本工程目标 19041，
            // 直接编译会 CS1061，所以用反射写；属性不存在时静默跳过（画面内容不受影响）。
            try
            {
                _session.GetType().GetProperty("IsBorderRequired")?.SetValue(_session, false);
            }
            catch (Exception ex) { Log($"关闭捕获边框失败（可忽略）：{ex.GetType().Name}"); }

            // 远端光标已经画在 mstscax 的画面里，再叠一个本机光标会变成双指针。
            try { _session.IsCursorCaptureEnabled = false; }
            catch (Exception ex) { Log($"关闭光标捕获失败（可忽略）：{ex.GetType().Name}"); }

            _session.StartCapture();
            LastCaptureItemFailure.Remove(_surface);
            Log($"已开始捕获 0x{_sourceHwnd.ToInt64():X} {_size.Width}x{_size.Height}");
            return true;
        }
        catch (Exception ex)
        {
            return Fault($"启动捕获失败：{ex.GetType().Name}: {ex.Message}");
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

    private bool CreateDevice()
    {
        var rc = D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 },
            out var device);
        if (rc.Failure || device is null)
        {
            rc = D3D11.D3D11CreateDevice(
                null,
                DriverType.Warp,
                DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_0 },
                out device);
            if (rc.Failure || device is null)
            {
                return Fault("D3D11CreateDevice 失败（硬件与 WARP 都不可用）。");
            }
        }

        _device = device;
        _context = device.ImmediateContext;

        // WGC 的帧池只认 WinRT 的 IDirect3DDevice：用 d3d11.dll 的桥接导出把 DXGI 设备包一层。
        // 两者必须指向同一个设备，否则帧纹理无法被本设备的上下文直接 CopyResource。
        using (var dxgiDevice = device.QueryInterface<IDXGIDevice>())
        {
            var hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var inspectable);
            if (hr != 0 || inspectable == IntPtr.Zero)
            {
                return Fault($"CreateDirect3D11DeviceFromDXGIDevice 失败 0x{hr:X8}。");
            }

            try
            {
                _rtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
            }
            finally
            {
                Marshal.Release(inspectable);
            }
        }

        return _rtDevice is not null;
    }

    private bool CreateSwapChain(int width, int height)
    {
        if (_device is null || _context is null) return false;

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

        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();

        _swapChain = factory.CreateSwapChainForComposition(_device, desc);
        if (_swapChain is null) { return Fault("CreateSwapChainForComposition 返回空。"); }

        _backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        if (_panelPtr == IntPtr.Zero || _panel is null) { return Fault("视图面板已失效。"); }

        // 首帧成功 Present 后再挂交换链，避免显示未写入的后台缓冲。
        _swapChainAttached = false;

        // 面板 DIP 尺寸 = 捕获像素尺寸，外层 Viewbox(Uniform) 负责等比缩放 + 黑边。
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
        if (sender != _pool || _disposed) { return; }

        Direct3D11CaptureFrame? frame;
        try
        {
            frame = sender.TryGetNextFrame();
        }
        catch (Exception ex)
        {
            PostFault($"取帧失败：{ex.GetType().Name}: {ex.Message}", sender);
            return;
        }

        if (frame is null) { return; }

        // 只保留最新一帧：慢一拍就丢，宁可跳帧也不排队积压（积压会让画面越拖越远）。
        var replaced = Interlocked.Exchange(ref _pendingFrame, frame);
        replaced?.Dispose();

        if (Interlocked.Exchange(ref _presentQueued, 1) == 0)
        {
            if (!_dispatcher.TryEnqueue(() => PresentPending(sender)))
            {
                Interlocked.Exchange(ref _pendingFrame, null)?.Dispose();
                Interlocked.Exchange(ref _presentQueued, 0);
            }
        }
    }

    /// <summary>UI 线程：把最新帧拷进交换链并呈现。</summary>
    private void PresentPending(Direct3D11CaptureFramePool sender)
    {
        if (_disposed || sender != _pool) return;
        Interlocked.Exchange(ref _presentQueued, 0);

        var frame = Interlocked.Exchange(ref _pendingFrame, null);
        if (frame is null) return;

        try
        {
            var content = frame.ContentSize;
            if (content.Width < 1 || content.Height < 1) { return; }

            if (content.Width != _size.Width || content.Height != _size.Height)
            {
                // Recreate 会回收池中的纹理，本帧必须先归还，且不能继续拷贝旧尺寸表面。
                frame.Dispose();
                frame = null;
                Resize(content);
                return;
            }

            if (_swapChain is null || _context is null || _backBuffer is null) { return; }

            using var source = GetTexture(frame.Surface);
            if (source is null) { return; }

            // Recreate 后池中可能还有旧尺寸表面，等下一张匹配的帧，避免越界拷贝和呈现残留像素。
            var sourceDesc = source.Description;
            if (sourceDesc.Width != (uint)content.Width || sourceDesc.Height != (uint)content.Height) return;
            _context.CopyResource(_backBuffer, source);

            // 不等待 vsync：UI 线程在这里阻塞会拖慢整个 XAML 树；
            // 帧节奏本来就由捕获源决定，合成器自己会在下一次合成时取最新内容。
            _swapChain.Present(0, PresentFlags.None).CheckError();
            var firstForChain = !_swapChainAttached;
            if (firstForChain)
            {
                SetPanelSwapChain(_swapChain.NativePointer);
                _swapChainAttached = true;
            }
            Interlocked.Increment(ref _frames);
            if (firstForChain) FramePresented?.Invoke();
        }
        catch (Exception ex)
        {
            Fault($"呈现失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            frame?.Dispose();
        }
    }

    private bool Resize(SizeInt32 size)
    {
        Log($"内容尺寸变化 {_size.Width}x{_size.Height} → {size.Width}x{size.Height}，重建捕获与交换链");

        try
        {
            Interlocked.Exchange(ref _pendingFrame, null)?.Dispose();
            _pool?.Recreate(_rtDevice!, DirectXPixelFormat.B8G8R8A8UIntNormalized, CaptureBufferCount, size);

            _backBuffer?.Dispose();
            _backBuffer = null;

            if (_swapChain is not null)
            {
                SetPanelSwapChain(IntPtr.Zero);
                _swapChain.Dispose();
                _swapChain = null;
            }

            _size = size;
            var ok = CreateSwapChain(size.Width, size.Height);
            if (ok) { FrameSizeChanged?.Invoke(size.Width, size.Height); }
            return ok;
        }
        catch (Exception ex)
        {
            return Fault($"重建捕获缓冲失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>从捕获帧的 <c>IDirect3DSurface</c> 取出底层 D3D11 纹理（零拷贝）。</summary>
    private static unsafe ID3D11Texture2D? GetTexture(IDirect3DSurface surface)
    {
        var surfacePtr = ((IWinRTObject)surface).NativeObject.ThisPtr;

        var accessIid = new Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"); // IDirect3DDxgiInterfaceAccess
        var hr = Marshal.QueryInterface(surfacePtr, ref accessIid, out var access);
        if (hr != 0 || access == IntPtr.Zero) { return null; }

        try
        {
            var textureIid = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c"); // ID3D11Texture2D
            var vtable = *(IntPtr**)access;
            var getInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtable[3];
            IntPtr texture = IntPtr.Zero;
            var result = getInterface(access, &textureIid, &texture);
            if (result != 0 || texture == IntPtr.Zero) { return null; }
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
    private static unsafe (IntPtr Item, string Stage, int HResult) CreateItemForWindow(IntPtr hwnd)
    {
        // GraphicsCaptureItem 是「激活工厂」而不是实例：用 RoGetActivationFactory 拿它的静态工厂。
        var className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        var hr = NativeMethods.WindowsCreateString(className, className.Length, out var hstring);
        if (hr != 0 || hstring == IntPtr.Zero) { return (IntPtr.Zero, "WindowsCreateString", hr); }

        try
        {
            var interopIid = new Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"); // IGraphicsCaptureItemInterop
            hr = NativeMethods.RoGetActivationFactory(hstring, ref interopIid, out var factory);
            if (hr != 0 || factory == IntPtr.Zero) { return (IntPtr.Zero, "RoGetActivationFactory", hr); }

            try
            {
                var vtable = *(IntPtr**)factory;
                // IUnknown 之后：CreateForWindow、CreateForMonitor
                var createForWindow = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)vtable[3];
                var itemIid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760"); // IGraphicsCaptureItem
                IntPtr item = IntPtr.Zero;
                hr = createForWindow(factory, hwnd, &itemIid, &item);
                return (hr == 0 ? item : IntPtr.Zero, "CreateForWindow", hr);
            }
            finally
            {
                Marshal.Release(factory);
            }
        }
        finally
        {
            NativeMethods.WindowsDeleteString(hstring);
        }
    }

    private bool ReportCaptureItemFailure(string stage, int hr)
    {
        var hwnd = _sourceHwnd;
        var exists = NativeMethods.IsWindow(hwnd);
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        var visible = NativeMethods.IsWindowVisible(hwnd);
        var minimized = NativeMethods.IsIconic(hwnd);
        var size = NativeMethods.GetWindowRect(hwnd, out var rect)
            ? $"{rect.Right - rect.Left}x{rect.Bottom - rect.Top}"
            : $"unavailable(win32={Marshal.GetLastWin32Error()})";
        var cloakHr = NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DwmwaCloaked, out var cloaked, sizeof(int));
        var cloak = cloakHr == 0 ? $"{cloaked}" : $"unavailable(hr=0x{cloakHr:X8})";
        var detail = $"WGC {stage} 未取得捕获对象（HRESULT=0x{hr:X8}） hwnd=0x{hwnd.ToInt64():X} " +
                     $"pid={pid} isWindow={exists} visible={visible} minimized={minimized} size={size} cloaked={cloak}";
        if (!LastCaptureItemFailure.TryGetValue(_surface, out var previous) || previous != detail)
        {
            LastCaptureItemFailure.AddOrUpdate(_surface, detail);
            Log($"!! {detail}");
        }

        return Fault("无法创建窗口捕获对象（原因见运行日志）。", writeLog: false);
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args)
        => PostFault("捕获源窗口已关闭（宿主可能已退出）。", sender);

    private void PostFault(string reason, object source)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed || (!ReferenceEquals(source, _pool) && !ReferenceEquals(source, _item))) return;
            Fault(reason);
        });
    }

    private bool Fault(string reason, bool writeLog = true)
    {
        _lastFault = reason;
        if (writeLog) Log($"!! {reason}");
        try { Faulted?.Invoke(reason); } catch { }
        return false;
    }

    private void StopCapture()
    {
        var pool = _pool;
        var item = _item;
        var session = _session;
        _pool = null;
        _item = null;
        _session = null;

        if (pool is not null)
        {
            try { pool.FrameArrived -= OnFrameArrived; } catch { }
        }
        if (item is not null)
        {
            try { item.Closed -= OnItemClosed; } catch { }
        }

        try { Interlocked.Exchange(ref _pendingFrame, null)?.Dispose(); } catch { }
        Interlocked.Exchange(ref _presentQueued, 0);
        try { session?.Dispose(); } catch { }
        try { pool?.Dispose(); } catch { }

        // 先摘交换链再释放：面板还引用着它的时候释放会掉进 DComp 的悬空引用
        if (_panelPtr != IntPtr.Zero)
        {
            try { SetPanelSwapChain(IntPtr.Zero); } catch { }
        }

        _backBuffer?.Dispose();
        _backBuffer = null;
        _swapChain?.Dispose();
        _swapChain = null;

        _swapChainAttached = false;
        (_rtDevice as IDisposable)?.Dispose();
        _rtDevice = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
    }

    private void Log(string message) => _log?.Invoke($"{ChannelTag} [{_channelId}] {message}");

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
