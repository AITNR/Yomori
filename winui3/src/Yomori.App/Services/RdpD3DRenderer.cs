// RdpD3DRenderer：M4 生产渲染（计划书 §5.2 / §6 M4）。
//
// 架构（防退化，改前必读）：
//   - swap chain 尺寸 == 远端帧分辨率（CopyResource 同尺寸，**绝不**让 backbuffer 与
//     staging 尺寸不一致——那是不对齐 CopyResource，未定义行为，表现为竖直条纹）；
//   - 「缩放 + 黑边居中」由 XAML 层完成：SwapChainPanel（DIP 尺寸 = 远端分辨率）包在
//     Viewbox(Stretch=Uniform) 里，框架自动维护 CompositionScale 并由 DWM 组合器采样缩放；
//     不要改回手动 COM SetCompositionScale——它会被 XAML 布局重置为 1，画面变 1:1 裁切；
//   - Present(0,0)：不等待 vsync——vsync 阻塞会卡住 FreeRDP 事件循环线程（网络/输入同线程）；
//   - 🔴 整条管线**在 UI 线程上**跑（Present 由 RdpView 的 DispatcherTimer 驱动，
//     16ms 一拍）。原先这里写着「零 UI 线程参与」——**那是错的**，实现早已是UI 线程驱动，
//     而这条错注释会让下一个人以为可以随便从别的线程调 Initialize/Present/Dispose。
//     D3D11 设备与 immediate context 不是线程安全的：从原生帧线程直接调 ResizeRemote，
//     会与 UI 线程的 CopyResource/Present 撞在一起，驱动内部互锁 →
//     **整窗假死**（进程活着、Responding=False、UI 线程卡在 Wait=LpcReply、CPU 零增长），
//     用户实测为**偶发**（竞态特征）。修法是把尺寸与 D3D 写点全部收口到 UI 线程，
//     并在类内用 _gate 串行化作纵深防御；回归防线见 _smoke/RenderThreadAffinityCheck.cs。
//   - 初始化或呈现失败时记录 LastError 并由 RdpView 覆盖层显式报错，不静默回退软渲染。
using System;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using WinRT;

namespace Yomori.Services
{
    [ComImport]
    [Guid("63aad0b8-7c24-40ff-85a8-640d944cc325")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ISwapChainPanelNative
    {
        [PreserveSig]
        void SetSwapChain(IntPtr swapChain);
    }

    internal enum RdpD3DPresentResult
    {
        Presented,
        /// <summary>这一拍没有可用的完整帧（会话未就绪 / 尺寸竞态）：只丢本拍。</summary>
        NoFrame,
        /// <summary>DLL 实际没有直填导出。</summary>
        Unsupported,
        /// <summary>D3D 资源或呈现真失败：调用方显式报错（不静默回退软渲染）。</summary>
        FatalFailure,
    }

    internal enum RdpDirtyPresentResult
    {
        Presented,
        /// <summary>当前无新帧、会话未就绪（-4/-8）或刚完成分辨率调整，等待下一拍。</summary>
        NoFrame,
        /// <summary>脏矩形拷贝、ACK 或 D3D 呈现发生真实错误：调用方显式报错。</summary>
        FatalFailure,
    }

    internal sealed class RdpD3DRenderer : IDisposable
    {
        /// <summary>
        /// 命令行 <c>--embed-nod3d</c> 强制 SoftwareBitmap 路线（诊断开关，优先级最高）。
        /// </summary>
        public static bool DisableD3D { get; } = Array.Exists(
            Environment.GetCommandLineArgs(), a => a == "--embed-nod3d");

        /// <summary>
        /// 配置项的渲染后端选择（render_backend）。
        ///
        /// 与 <see cref="DisableD3D"/> 的关系：
        ///   · 命令行开关优先（早于配置项存在，且用于无人值守验收）；
        ///   · 否则看配置：<c>software</c> = 不建 D3D 设备，直接走软渲染。
        ///
        /// 为什么不是一个属性：此处不能引用 Yomori.Models.RdpConfig（Services → Models 的依赖方向可以，
        /// 但这个类是静态工具类，拿不到当前实例）。因此由 RdpView 在创建渲染器前
        /// 把配置值推进来（见 <c>PushRenderBackend</c>）。
        /// </summary>
        internal static bool ForceSoftware { get; private set; }

        /// <summary>把配置的渲染后端选择同步进来（RdpView 挂画面前调一次）。</summary>
        internal static void PushRenderBackend(bool useSoftware)
        {
            ForceSoftware = useSoftware;
        }

        /// <summary>本次连接到底该不该用 D3D。</summary>
        public static bool ShouldUseSoftware => DisableD3D || ForceSoftware;

        /// <summary>🔒 序列化本实例的全部状态变更（Initialize / ResizeRemote / Present / Dispose）。
        ///
        /// D3D11 设备与 immediate context **不是线程安全的**，而这些方法的调用来源曾经不统一：
        /// 多数在 UI 线程（Present 由 DispatcherTimer 驱动），但 OnDesktopResized 一度从
        /// 原生帧线程直接调 ResizeRemote。ResizeBuffers 与 CopyResource/Present 撞在一起
        /// 表现为偶发的整窗假死（UI 线程 Responding=False，栈上LpcReply 等GPU/合成器回复）。
        ///
        /// 注意：这把锁只保证**本对象内部**一致，**不能**让 D3D 调用变成可跨线程的——
        /// SetSwapChain 仍必须在 UI 线程调。调用方纪律见RdpView 的尺寸/D3D 写点注释。
        /// 锁用 Monitor 是因为 Present 内部有 unsafe/fixed 块（不能跨 await 持锁，Present 也不 await）。
        /// </summary>
        private readonly object _gate = new();
        private readonly string? _diagnosticChannelId;

        private ID3D11Device? _device;
        private ID3D11DeviceContext? _context;
        private IDXGISwapChain1? _swapChain;
        private ID3D11Texture2D? _staging;
        private ID3D11Texture2D? _frameTexture;
        private ID3D11Texture2D? _sharedTexture;
        private IDXGIKeyedMutex? _sharedMutex;
        private IntPtr _sharedHandle;
        private string? _sharedName;
        private long _adapterLuid;
        private string _adapterName = string.Empty;
        private bool _frameTextureValid;
        private bool _dirtyAttachAttempted;
        private bool _dirtyAttached;
        private ulong _dirtyToken;
        private static long s_dirtyTokenSource;
        // Dirty rects are only needed after the native dirty API is attached. Keep the
        // common renderer path free of a permanent 2048-entry managed allocation.
        private RdpNativeInterop.YcnDirtyRect[]? _dirtyRects;
        private long _dirtyBoxCalls, _dirtyBoxBytes, _dirtyFullUploads, _dirtyTextureResets;
        private ID3D11Texture2D? _backBuffer;
        private Microsoft.UI.Xaml.Controls.SwapChainPanel? _panel;
        private DirectGpuPresentation? _directPresentation;
        internal void NoteDirectTick(long at, DirectGpuBridge bridge, int requested, Action<string>? log) =>
            _directPresentation?.Cadence.Tick(at, bridge.TextureGeneration, requested, bridge.EffectivePreviewCap, bridge.CadenceLog ?? log);
        internal void PauseDirectCadence() => _directPresentation?.PauseCadence();
        private bool _directSurfaceBound;
        private IntPtr _boundDirectSurfaceHandle;

        private IntPtr _panelPtr;                 // SwapChainPanel 原生指针（SetCompositionScale 用）
        private uint _remoteWidth;
        private uint _remoteHeight;

        private static int _liveRenderers;
        public static int LiveRenderers => System.Threading.Volatile.Read(ref _liveRenderers);

        // ---- 归因计数（只加计数，不改变行为）----
        // 每路 D3D 固定占用 = 2 张 backbuffer + staging + frame texture，1080p 每张约 7.91 MiB。
        // 断开后这些数字必须回落到 0；不回落即为资源未释放的直接证据。
        private static long s_deviceCreates, s_deviceDisposes;
        private static long s_swapChainCreates, s_swapChainDisposes;
        private static long s_liveStagingBytes, s_liveFrameTextureBytes;
        private static long s_stagingAllocs, s_frameTextureAllocs;
        private long _stagingBytes, _frameTextureBytes;

        /// <summary>D3D 固定资源的存活字节与累计创建次数（归因用）。</summary>
        public static string ResourceSummary()
        {
            var staging = System.Threading.Interlocked.Read(ref s_liveStagingBytes) / 1048576;
            var frame = System.Threading.Interlocked.Read(ref s_liveFrameTextureBytes) / 1048576;
            return $"d3d_dev={System.Threading.Interlocked.Read(ref s_deviceCreates)}/"
                   + $"{System.Threading.Interlocked.Read(ref s_deviceDisposes)} "
                   + $"d3d_sc={System.Threading.Interlocked.Read(ref s_swapChainCreates)}/"
                   + $"{System.Threading.Interlocked.Read(ref s_swapChainDisposes)} "
                   + $"staging_mib={staging} frame_mib={frame} "
                   + $"staging_alloc={System.Threading.Interlocked.Read(ref s_stagingAllocs)} "
                   + $"frame_alloc={System.Threading.Interlocked.Read(ref s_frameTextureAllocs)}";
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Win32SecurityAttributes
        {
            public uint nLength;
            public IntPtr lpSecurityDescriptor;
            public int bInheritHandle;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        private const int DxgiErrorWasStillDrawing = unchecked((int)0x887A000A);
        private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
        private const int DxgiErrorDeviceRemoved = unchecked((int)0x887A0005);
        private const int DxgiErrorDeviceHung = unchecked((int)0x887A0006);
        private const int DxgiErrorDeviceReset = unchecked((int)0x887A0007);
        private const int WaitTimeoutHr = 0x00000102;
        private const uint DxgiSharedResourceReadWrite = 0x80000001u;

        public bool Initialized { get; private set; }
        public long AdapterLuid => _adapterLuid;
        public string AdapterName => _adapterName;
        internal DeviceCreationFlags RequestedDeviceFlags { get; private set; }
        internal DeviceCreationFlags ActualDeviceFlags { get; private set; }
        public uint RemoteWidth => _remoteWidth;
        public uint RemoteHeight => _remoteHeight;
        public bool HasSharedTexture => _sharedTexture is not null && _sharedMutex is not null;

        public string? LastError { get; private set; }

        // Managed release evidence accumulates over this renderer's lifetime.
        internal bool ReleaseSucceeded { get; private set; } = true;

        internal RdpD3DRenderer(string? diagnosticChannelId = null) => _diagnosticChannelId = diagnosticChannelId;

        private void ReportFailure(string stage, int? code = null, Exception? error = null)
        {
            FailureLog.Write("rdp-renderer." + stage, error, _diagnosticChannelId, code);
            if ((code ?? error?.HResult) is not (DxgiErrorDeviceRemoved or DxgiErrorDeviceHung or DxgiErrorDeviceReset) || _device is null)
                return;
            try
            {
                var reason = _device.DeviceRemovedReason;
                FailureLog.Write("rdp-renderer.device-removed-reason", correlation: _diagnosticChannelId, code: reason.Code);
            }
            catch (Exception failure)
            {
                FailureLog.Write("rdp-renderer.query-device-removed-reason", failure, _diagnosticChannelId);
            }
        }

        private void SetFailure(string stage, string detail, int? code = null, Exception? error = null)
        {
            LastError = detail;
            ReportFailure(stage, code, error);
        }

        /// <summary>直呈只创建设备，普通 RDP 才创建 DXGI 后缓冲。
        /// ⚠️ **必须在 UI 线程调**：内部 SetSwapChain 要触碰 XAML 面板。</summary>
        public bool Initialize(Microsoft.UI.Xaml.Controls.SwapChainPanel panel,
            uint remoteWidth, uint remoteHeight, long? preferredAdapterLuid = null, bool directOnly = false)
        {
            lock (_gate)
            {
                return InitializeLocked(panel, remoteWidth, remoteHeight, preferredAdapterLuid, directOnly);
            }
        }

        private bool InitializeLocked(Microsoft.UI.Xaml.Controls.SwapChainPanel panel,
            uint remoteWidth, uint remoteHeight, long? preferredAdapterLuid, bool directOnly)
        {
            var stage = "create-device";
            try
            {
                ID3D11Device? device = null;
                // Composition Swapchain requires disabling driver-internal threading optimizations.
                // This is not Singlethreaded: keep D3D11's own thread-safety guarantees.
                var flags = DeviceCreationFlags.BgraSupport;
                if (directOnly) flags |= DeviceCreationFlags.PreventInternalThreadingOptimizations;
                RequestedDeviceFlags = flags;
                if (preferredAdapterLuid is long wantedLuid && wantedLuid != 0)
                {
                    stage = "create-adapter-factory";
                    using var enumFactory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
                    var foundAdapter = false;
                    for (uint idx = 0; ; idx++)
                    {
                        stage = "enumerate-adapters";
                        var enumerated = enumFactory.EnumAdapters1(idx, out var cand);
                        if (enumerated.Failure || cand is null)
                        {
                            if (enumerated.Code != DxgiErrorNotFound)
                            {
                                SetFailure(stage, $"EnumAdapters1 failed: 0x{enumerated.Code:X8}", enumerated.Code);
                                return false;
                            }
                            break;
                        }
                        using (cand)
                        {
                            var ad = cand.Description1;
                            var candLuid = ((long)ad.Luid.HighPart << 32) | (uint)ad.Luid.LowPart;
                            if (candLuid == wantedLuid)
                            {
                                foundAdapter = true;
                                stage = "create-adapter-device";
                                var rcMatch = D3D11.D3D11CreateDevice(
                                    cand,
                                    DriverType.Unknown,
                                    flags,
                                    new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 },
                                    out device);
                                if (rcMatch.Failure || device is null)
                                {
                                    SetFailure(stage, $"D3D11CreateDevice(luid=0x{wantedLuid:X16}) failed: 0x{rcMatch.Code:X8}", rcMatch.Code);
                                    return false;
                                }
                                break;
                            }
                        }
                    }
                    if (!foundAdapter)
                    {
                        SetFailure("adapter-not-found", $"未找到目标 GPU 适配器（luid=0x{wantedLuid:X16}）");
                        return false;
                    }
                }

                if (device is null)
                {
                    stage = "create-hardware-device";
                    var rc = D3D11.D3D11CreateDevice(
                        null,
                        DriverType.Hardware,
                        flags,
                        new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 },
                        out device);
                    if (rc.Failure || device is null)
                    {
                        SetFailure(stage, $"D3D11CreateDevice(Hardware) failed: 0x{rc.Code:X8}", rc.Code);
                        return false;
                    }
                }

                _device = device;
                System.Threading.Interlocked.Increment(ref s_deviceCreates);
                stage = "get-device-context";
                _context = device.ImmediateContext;

                stage = "get-device-adapter";
                using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
                using var adapter = dxgiDevice.GetAdapter();
                var adapterDesc = adapter.Description;
                _adapterName = (adapterDesc.Description ?? string.Empty).Trim('\0', ' ');
                _adapterLuid = ((long)adapterDesc.Luid.HighPart << 32) | (uint)adapterDesc.Luid.LowPart;
                _panel = panel;
                _panelPtr = ((IWinRTObject)panel).NativeObject.ThisPtr;

                _remoteWidth = remoteWidth;
                _remoteHeight = remoteHeight;
                if (directOnly)
                {
                    // TryPresentDirect binds the composition surface after a verified first frame.
                    ActualDeviceFlags = device.CreationFlags;
                    if (!Initialized) System.Threading.Interlocked.Increment(ref _liveRenderers);
                    Initialized = true;
                    return true;
                }
                using var factory = adapter.GetParent<IDXGIFactory2>();

                var desc = new SwapChainDescription1
                {
                    Width = remoteWidth,
                    Height = remoteHeight,
                    Format = Format.B8G8R8A8_UNorm,
                    Stereo = false,
                    SampleDescription = new SampleDescription(1, 0),
                    BufferUsage = Usage.RenderTargetOutput,
                    BufferCount = 2,
                    Scaling = Scaling.Stretch,
                    SwapEffect = SwapEffect.FlipSequential,
                    AlphaMode = AlphaMode.Ignore,
                };
                stage = "create-swap-chain";
                _swapChain = factory.CreateSwapChainForComposition(device, desc);
                if (_swapChain is null)
                {
                    SetFailure(stage, "CreateSwapChainForComposition returned null");
                    return false;
                }
                System.Threading.Interlocked.Increment(ref s_swapChainCreates);

                SetPanelSwapChain(_swapChain.NativePointer);

                // _staging 与 _frameTexture 按需懒创建：direct_gpu 共享显存零拷贝模式不分配闲置显存。
                stage = "get-back-buffer";
                _backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
                if (!Initialized) { System.Threading.Interlocked.Increment(ref _liveRenderers); }
                Initialized = true;
                LastError = null;
                return true;
            }
            catch (Exception ex)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.initialize-locked.96387925", handledRoute: true);
                SetFailure(stage, ex.Message, error: ex);
                return false;
            }
        }

        private void SetPanelSwapChain(IntPtr swapChain) => SetPanelSwapChain(_panel, _panelPtr, swapChain);

        internal static void SetPanelSwapChain(Microsoft.UI.Xaml.Controls.SwapChainPanel panel, IntPtr swapChain) =>
            SetPanelSwapChain(panel, ((IWinRTObject)panel).NativeObject.ThisPtr, swapChain);

        private static unsafe void SetPanelSwapChain(object? panel, IntPtr panelPtr, IntPtr swapChain)
        {
            if (panelPtr == IntPtr.Zero) { return; }
            var iid = new Guid("63aad0b8-7c24-40ff-85a8-640d944cc325");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(panelPtr, ref iid, out var native));
            try
            {
                // Balance QueryInterface directly; an RCW would hold another COM reference
                // until finalization, keeping the panel and its swap chain alive.
                var vtable = *(IntPtr**)native;
                var setSwapChain = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtable[3];
                Marshal.ThrowExceptionForHR(setSwapChain(native, swapChain));
            }
            finally
            {
                Marshal.Release(native);
                GC.KeepAlive(panel);
            }
        }

        internal unsafe bool TryCreateDirectPresentation(string name, string? sid, out string? error)
        {
            lock (_gate)
            {
                var stage = "direct-get-panel-interface";
                try
                {
                    if (!Initialized || _device is null || _panelPtr == IntPtr.Zero)
                        throw new InvalidOperationException("SwapChainPanel 尚未就绪");
                    var iid = new Guid("88fd8248-10da-4810-bb4c-010dd27faea9");
                    Marshal.ThrowExceptionForHR(Marshal.QueryInterface(_panelPtr, ref iid, out var native));
                    try
                    {
                        // 换绑新 DirectGpuPresentation（例如全屏 F11 退出回到原宿主渲染器）前，
                        // 先在 UI 线程把旧 DCompositionSurfaceHandle 从 SwapChainPanel 摘下再 CloseHandle：
                        // 1) 重置 _directSurfaceBound，确保 TryPresentDirect 会把新句柄重新挂回面板；
                        // 2) 防止 Windows 立即复用相同句柄数值时被 SwapChainPanel 判为“未变化”而继续冻在旧帧。
                        if (_directSurfaceBound)
                        {
                            stage = "direct-detach-old-surface";
                            var setHandle = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)(*(IntPtr**)native)[4];
                            Marshal.ThrowExceptionForHR(setHandle(native, IntPtr.Zero));
                            _directSurfaceBound = false;
                            _boundDirectSurfaceHandle = IntPtr.Zero;
                        }
                    }
                    finally { Marshal.Release(native); }
                    stage = "direct-release-old-presentation";
                    ReleaseSharedTextureLocked();
                    stage = "direct-create-presentation";
                    _directPresentation = new DirectGpuPresentation(_device, _remoteWidth, _remoteHeight, name, sid, _diagnosticChannelId);
                    error = null;
                    return true;
                }
                catch (Exception ex)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.try-create-direct-p.8d2d2075", handledRoute: true);
                    // A throwing constructor may have failed to release a partially created presentation.
                    if (stage == "direct-create-presentation") ReleaseSucceeded = false;
                    ReportFailure(stage, error: ex);
                    error = ex.Message;
                    return false;
                }
            }
        }

        internal bool TryDiscardPendingDirectFrames(out string? error)
        {
            lock (_gate)
            {
                error = null;
                var presentation = _directPresentation;
                if (presentation is null) return true;
                try
                {
                    for (int i = 0; i < 2; i++)
                    {
                        if (presentation.TakeReadyTexture() is null) break;
                        presentation.RejectReadyTexture();
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    FailureLog.Write("direct-presentation.discard-pending-frames", ex, _diagnosticChannelId);
                    error = ex.Message;
                    return false;
                }
            }
        }

        internal unsafe bool TryPresentDirect(DirectBgraSpanConsumer? warmup, out string? error, RdpPreviewStallTap? stall = null)
        {
            lock (_gate)
            {
                error = null;
                var presentation = _directPresentation;
                if (presentation is null) return false;
                var stage = "direct-take-ready-texture";
                var queuedStall = false;
                try
                {
                    var texture = presentation.TakeReadyTexture();
                    if (texture is null) return false;
                    stage = "direct-warmup-readback";
                    if (warmup is not null && !CaptureTextureBgraLocked(texture, warmup, sampleGrid: true))
                    {
                        stage = "direct-return-rejected-texture";
                        presentation.RejectReadyTexture();
                        return false;
                    }
                    stage = "direct-present";
                    if (stall is not null && _device is { } device && _context is { } context &&
                        presentation.CaptureReadyOwnership() is { } ownsSlot)
                        queuedStall = stall.QueueGpu(device, context, texture, PreviewStallDetector.NowMs(), ownsSlot);
                    presentation.PresentReadyTexture();
                    if (!_directSurfaceBound || _boundDirectSurfaceHandle != presentation.Handle)
                    {
                        stage = "direct-bind-surface";
                        var iid = new Guid("88fd8248-10da-4810-bb4c-010dd27faea9");
                        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(_panelPtr, ref iid, out var native));
                        try
                        {
                            var setHandle = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)(*(IntPtr**)native)[4];
                            Marshal.ThrowExceptionForHR(setHandle(native, presentation.Handle));
                            _directSurfaceBound = true;
                            _boundDirectSurfaceHandle = presentation.Handle;
                        }
                        finally { Marshal.Release(native); }
                    }
                    if (queuedStall)
                    {
                        stall!.CommitGpu();
                        queuedStall = false;
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.try-present-direct.529a2166", handledRoute: true);
                    ReportFailure(stage, error: ex);
                    error = ex.Message;
                    return false;
                }
                finally
                {
                    if (queuedStall) stall!.DropGpu();
                }
            }
        }

        internal bool RestoreRdpSurface()
        {
            lock (_gate)
            {
                if (!_directSurfaceBound) return false;
                try
                {
                    UnbindDirectSurface();
                    SetPanelSwapChain(_swapChain?.NativePointer ?? IntPtr.Zero);
                }
                catch (Exception ex)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.restore-rdp-surface.71d2de38", handledRoute: true);
                    ReportFailure("direct-restore-rdp-surface", error: ex);
                    throw;
                }
                _directSurfaceBound = false;
                _boundDirectSurfaceHandle = IntPtr.Zero;
                return true;
            }
        }

        private unsafe bool CaptureTextureBgraLocked(ID3D11Texture2D texture, DirectBgraSpanConsumer consumer, bool sampleGrid = false)
        {
            // Preserve the bridge's 4x4 sample positions (1/5 ... 4/5), not a resized image.
            uint width = sampleGrid ? 10u : _remoteWidth, height = sampleGrid ? 10u : _remoteHeight;
            if (sampleGrid && (_remoteWidth < 8 || _remoteHeight < 8)) return false;
            using var staging = _device!.CreateTexture2D(new Texture2DDescription
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Read,
            });
            if (sampleGrid)
            {
                for (uint r = 1; r <= 4; r++)
                for (uint c = 1; c <= 4; c++)
                {
                    int x = (int)(_remoteWidth * c / 5), y = (int)(_remoteHeight * r / 5);
                    var box = new Vortice.Mathematics.Box(x, y, 0, x + 1, y + 1, 1);
                    _context!.CopySubresourceRegion(staging, 0, c * 2, r * 2, 0, texture, 0, box);
                }
            }
            else _context!.CopyResource(staging, texture);
            var mapped = _context!.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                var span = new ReadOnlySpan<byte>((void*)mapped.DataPointer, checked((int)(mapped.RowPitch * height)));
                return consumer(span, width, height, mapped.RowPitch);
            }
            finally { _context.Unmap(staging, 0); }
        }

        private void EnsureStagingLocked()
        {
            if (_staging is null && _device is not null && _remoteWidth > 0 && _remoteHeight > 0)
            {
                CreateStaging();
            }
        }

        private void EnsureFrameTextureLocked()
        {
            if (_frameTexture is null && _device is not null && _remoteWidth > 0 && _remoteHeight > 0)
            {
                CreateFrameTexture();
            }
        }

        /// <summary>切入共享显存直传后释放 RDP dirty 路径临时创建的 _frameTexture（每路立省 7.91 MiB 显存）。</summary>
        public void ReleaseDirtyFrameTexture()
        {
            lock (_gate)
            {
                if (_frameTexture is null) return;
                _frameTexture.Dispose();
                _frameTexture = null;
                _frameTextureValid = false;
                TrackFrameTextureBytes();
            }
        }

        /// <summary>切入共享显存直传后释放预热期/补画期临时创建的 _staging（每路再省 7.91 MiB）。</summary>
        public void ReleaseStaging()
        {
            lock (_gate)
            {
                if (_staging is null) return;
                _staging.Dispose();
                _staging = null;
                TrackStagingBytes();
            }
        }

        private bool PresentSwapChainLocked()
        {
            // 使用 DoNotWait 避免 3D 游戏打满 GPU 时阻塞 WinUI 3 主线程。
            var presentResult = _swapChain!.Present(0, PresentFlags.DoNotWait);
            if (presentResult.Code == DxgiErrorWasStillDrawing)
            {
                return true;
            }
            if (presentResult.Failure)
            {
                SetFailure("present-swap-chain", $"Present failed: 0x{presentResult.Code:X8}", presentResult.Code);
                return false;
            }
            return true;
        }

        /// <summary>
        /// 创建带目标用户 SID ACL 的跨会话命名 NT 共享纹理（Global\YomoriGpu_*），供副会话 WGC 零 CPU 拷贝直写。
        /// </summary>
        public bool TryCreateSharedTexture(string globalName, string? targetUserSid, out string? error)
        {
            lock (_gate)
            {
                return TryCreateSharedTextureLocked(globalName, targetUserSid, out error);
            }
        }

        private unsafe bool TryCreateSharedTextureLocked(string globalName, string? targetUserSid, out string? error)
        {
            error = null;
            if (!Initialized || _device is null || _remoteWidth == 0 || _remoteHeight == 0)
            {
                error = "renderer not initialized";
                ReportFailure("shared-create-not-ready");
                return false;
            }
            if (_sharedTexture is not null && _sharedMutex is not null && string.Equals(_sharedName, globalName, StringComparison.Ordinal))
            {
                return true;
            }

            ReleaseSharedTextureLocked();

            IntPtr sd = IntPtr.Zero;
            ID3D11Texture2D? tex = null;
            IDXGIKeyedMutex? mutex = null;
            IntPtr handle = IntPtr.Zero;
            var stage = "shared-create-texture";
            try
            {
                tex = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = _remoteWidth,
                    Height = _remoteHeight,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                    CPUAccessFlags = CpuAccessFlags.None,
                    MiscFlags = ResourceOptionFlags.SharedNTHandle | ResourceOptionFlags.SharedKeyedMutex,
                });

                stage = "shared-get-keyed-mutex";
                mutex = tex.QueryInterface<IDXGIKeyedMutex>();

                if (!DirectGpuControlBlock.TryCreateSecurityDescriptorForSid(targetUserSid, out sd, out var sdErr))
                {
                    error = $"构造显存共享 SDDL 失败（err={sdErr}）";
                    ReportFailure("shared-create-security-descriptor", sdErr);
                    return false;
                }

                stage = "shared-create-handle";
                handle = CreateNamedTextureHandle(tex, globalName, sd);

                _sharedTexture = tex;
                _sharedMutex = mutex;
                _sharedHandle = handle;
                _sharedName = globalName;
                tex = null;
                mutex = null;
                handle = IntPtr.Zero;
                return true;
            }
            catch (Exception ex)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.try-create-shared-t.527a7511", handledRoute: true);
                ReportFailure(stage, error: ex);
                error = $"创建跨会话共享纹理异常：{ex.Message}";
                return false;
            }
            finally
            {
                DirectGpuControlBlock.FreeSecurityDescriptor(sd, _diagnosticChannelId);
                if (handle != IntPtr.Zero && !CloseHandle(handle))
                {
                    ReleaseSucceeded = false;
                    ReportFailure("shared-close-unpublished-handle", Marshal.GetLastPInvokeError());
                }
                DisposeResource(mutex, "shared-release-unpublished-mutex");
                DisposeResource(tex, "shared-release-unpublished-texture");
            }
        }

        internal static unsafe IntPtr CreateNamedTextureHandle(ID3D11Texture2D texture, string name, IntPtr descriptor, bool readOnly = false)
        {
            var iid = new Guid("30961379-4609-4a41-998e-54fe567ee0c1");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(texture.NativePointer, ref iid, out var resource));
            try
            {
                var createHandle = (delegate* unmanaged[Stdcall]<IntPtr, Win32SecurityAttributes*, uint, char*, IntPtr*, int>)(*(IntPtr**)resource)[13];
                var security = new Win32SecurityAttributes
                {
                    nLength = (uint)sizeof(Win32SecurityAttributes),
                    lpSecurityDescriptor = descriptor,
                };
                IntPtr handle = IntPtr.Zero;
                fixed (char* namePtr = name)
                {
                    const uint dxgiSharedResourceRead = 0x80000000u;
                    Marshal.ThrowExceptionForHR(createHandle(resource, &security, readOnly ? dxgiSharedResourceRead : DxgiSharedResourceReadWrite, namePtr, &handle));
                }
                if (handle == IntPtr.Zero) throw new InvalidOperationException("CreateSharedHandle returned a null handle");
                return handle;
            }
            finally { Marshal.Release(resource); }
        }

        /// <summary>释放跨会话共享纹理（断开连接或分辨率变更时调用，确保零显存残留）。</summary>
        public void ReleaseSharedTexture()
        {
            lock (_gate)
            {
                ReleaseSharedTextureLocked();
            }
        }

        private void ReleaseSharedTextureLocked()
        {
            DisposeResource(_directPresentation, "direct-release-presentation");
            if (_directPresentation is not null) ReleaseSucceeded &= _directPresentation.ReleaseSucceeded;
            _directPresentation = null;
            // Bridge teardown may run off UI; keep panel-bound identity until the UI
            // explicitly detaches/changes the handle, rather than declaring it unbound.
            DisposeResource(_sharedMutex, "shared-release-keyed-mutex");
            _sharedMutex = null;
            DisposeResource(_sharedTexture, "shared-release-texture");
            _sharedTexture = null;
            if (_sharedHandle != IntPtr.Zero)
            {
                if (!CloseHandle(_sharedHandle))
                {
                    ReleaseSucceeded = false;
                    ReportFailure("shared-close-handle", Marshal.GetLastPInvokeError());
                }
                _sharedHandle = IntPtr.Zero;
            }
            _sharedName = null;
        }

        private void DisposeResource(IDisposable? resource, string stage)
        {
            if (resource is null) return;
            try { resource.Dispose(); }
            catch (Exception error) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.dispose-resource.dcd69db8", handledRoute: true);
                ReleaseSucceeded = false;
                ReportFailure(stage, error: error);
            }
        }

        /// <summary>
        /// 显存零拷贝直出：直接从跨会话共享纹理 CopyResource 到 SwapChain BackBuffer 并 DoNotWait Present。
        /// </summary>
        public bool TryPresentFromSharedTexture(out bool skippedBusy)
        {
            lock (_gate)
            {
                return TryPresentFromSharedTextureLocked(out skippedBusy);
            }
        }

        private unsafe bool TryPresentFromSharedTextureLocked(out bool skippedBusy)
        {
            skippedBusy = false;
            if (!Initialized || _sharedTexture is null || _sharedMutex is null || _backBuffer is null || _context is null)
            {
                return false;
            }
            try
            {
                var mutexPtr = _sharedMutex.NativePointer;
                var vtbl = *(IntPtr**)mutexPtr;
                var acquireSync = (delegate* unmanaged[Stdcall]<IntPtr, ulong, uint, int>)vtbl[8];
                var releaseSync = (delegate* unmanaged[Stdcall]<IntPtr, ulong, int>)vtbl[9];
                // 给 GPU 命令队列（尤其 NVIDIA Laptop 异步队列）留 2ms 同步余量，避免 0ms 瞬时 WAIT_TIMEOUT 掉帧。
                var hrAcq = acquireSync(mutexPtr, 1, 2);
                if (hrAcq == WaitTimeoutHr)
                {
                    skippedBusy = true;
                    return false;
                }
                if (hrAcq != 0)
                {
                    SetFailure("shared-acquire-mutex", $"Shared AcquireSync failed: 0x{hrAcq:X8}", hrAcq);
                    return false;
                }
                int released;
                try
                {
                    _context.CopyResource(_backBuffer, _sharedTexture);
                }
                finally
                {
                    released = releaseSync(mutexPtr, 0);
                    if (released != 0)
                        SetFailure("shared-release-mutex", $"Shared ReleaseSync failed: 0x{released:X8}", released);
                }
                if (released != 0) return false;
                return PresentSwapChainLocked();
            }
            catch (Exception ex)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.try-present-from-sh.f2926fd4", handledRoute: true);
                SetFailure("shared-present", "TryPresentFromSharedTexture: " + ex.Message, error: ex);
                return false;
            }
        }

        /// <summary>
        /// 按需从跨会话共享显存纹理回读一帧 BGRA32：
        /// 仅在本次调用期间临时创建并立即释放 staging 纹理（平时零 staging 显存残留），
        /// 兼容 key=0 与 key=1 两种锁态，且原样归还 key 不打扰渲染状态机。
        /// </summary>
        public unsafe bool TryCaptureSharedTextureBgra(DirectBgraSpanConsumer consumer, bool releaseKey0OnReject = false)
        {
            lock (_gate)
            {
                if (Initialized && _directPresentation?.CurrentTexture is { } current)
                {
                    try { return CaptureTextureBgraLocked(current, consumer); }
                    catch (Exception ex)
                    {
                        if (FailureLog.HandledRouteTraceEnabled)
                            FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.try-capture-shared.9396652d", handledRoute: true);
                        SetFailure("direct-preview-readback", "CaptureTextureBgra: " + ex.Message, error: ex);
                        return false;
                    }
                }
                if (!Initialized || _device is null || _context is null || _sharedTexture is null || _sharedMutex is null)
                {
                    return false;
                }
                ID3D11Texture2D? tempStaging = null;
                try
                {
                    var mutexPtr = _sharedMutex.NativePointer;
                    var vtbl = *(IntPtr**)mutexPtr;
                    var acquireSync = (delegate* unmanaged[Stdcall]<IntPtr, ulong, uint, int>)vtbl[8];
                    var releaseSync = (delegate* unmanaged[Stdcall]<IntPtr, ulong, int>)vtbl[9];

                    ulong acquiredKey = ulong.MaxValue;
                    foreach (var key in new ulong[] { 1, 0 })
                    {
                        var hr = acquireSync(mutexPtr, key, 16);
                        if (hr == 0)
                        {
                            acquiredKey = key;
                            break;
                        }
                        if (hr != WaitTimeoutHr)
                        {
                            SetFailure("shared-preview-acquire-mutex", $"Shared AcquireSync failed: 0x{hr:X8}", hr);
                            return false;
                        }
                    }
                    if (acquiredKey == ulong.MaxValue)
                    {
                        return false;
                    }

                    int released;
                    try
                    {
                        tempStaging = _device.CreateTexture2D(new Texture2DDescription
                        {
                            Width = _remoteWidth,
                            Height = _remoteHeight,
                            MipLevels = 1,
                            ArraySize = 1,
                            Format = Format.B8G8R8A8_UNorm,
                            SampleDescription = new SampleDescription(1, 0),
                            Usage = ResourceUsage.Staging,
                            BindFlags = BindFlags.None,
                            CPUAccessFlags = CpuAccessFlags.Read,
                        });
                        _context.CopyResource(tempStaging, _sharedTexture);
                    }
                    finally
                    {
                        released = releaseSync(mutexPtr, acquiredKey);
                        if (released != 0)
                            SetFailure("shared-preview-release-mutex", $"Shared ReleaseSync failed: 0x{released:X8}", released);
                    }
                    if (released != 0) return false;

                    var mapped = _context.Map(tempStaging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                    bool accepted;
                    try
                    {
                        int totalBytes = checked((int)(mapped.RowPitch * _remoteHeight));
                        var span = new ReadOnlySpan<byte>((void*)mapped.DataPointer, totalBytes);
                        accepted = consumer(span, _remoteWidth, _remoteHeight, mapped.RowPitch);
                    }
                    finally
                    {
                        _context.Unmap(tempStaging, 0);
                    }
                    if (releaseKey0OnReject && !accepted && acquiredKey == 1)
                    {
                        // 预热拒收黑帧时必须把 KeyedMutex 归还为 key=0，否则 WGC 生产者会一直 WAIT_TIMEOUT，永远写不出第 2 帧。
                        var acquired = acquireSync(mutexPtr, 1, 4);
                        if (acquired == 0)
                        {
                            var returned = releaseSync(mutexPtr, 0);
                            if (returned != 0) ReportFailure("shared-preview-return-rejected-mutex", returned);
                        }
                        else if (acquired != WaitTimeoutHr) ReportFailure("shared-preview-retake-rejected-mutex", acquired);
                    }
                    return accepted;
                }
                catch (Exception ex)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.try-capture-shared.6bb0487a", handledRoute: true);
                    SetFailure("shared-preview-readback", "TryCaptureSharedTextureBgra: " + ex.Message, error: ex);
                    return false;
                }
                finally
                {
                    tempStaging?.Dispose();
                }
            }
        }

        private void CreateStaging()
        {
            _staging?.Dispose();
            _staging = _device!.CreateTexture2D(new Texture2DDescription
            {
                Width = _remoteWidth,
                Height = _remoteHeight,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Write,
                MiscFlags = ResourceOptionFlags.None,
            });
            TrackStagingBytes();
        }

        private void CreateFrameTexture()
        {
            _frameTexture?.Dispose();
            _frameTexture = _device!.CreateTexture2D(new Texture2DDescription
            {
                Width = _remoteWidth, Height = _remoteHeight, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None,
            });
            _frameTextureValid = false;
            _dirtyTextureResets++;
            TrackFrameTextureBytes();
        }

        /// <summary>把本实例 staging 纹理的字节变动结算到进程级计数（归因用）。</summary>
        private void TrackStagingBytes()
        {
            var bytes = _staging is null ? 0 : (long)_remoteWidth * _remoteHeight * 4;
            var delta = bytes - _stagingBytes;
            _stagingBytes = bytes;
            if (delta != 0) { System.Threading.Interlocked.Add(ref s_liveStagingBytes, delta); }
            if (bytes > 0) { System.Threading.Interlocked.Increment(ref s_stagingAllocs); }
        }

        /// <summary>把本实例 frame texture 的字节变动结算到进程级计数（归因用）。</summary>
        private void TrackFrameTextureBytes()
        {
            var bytes = _frameTexture is null ? 0 : (long)_remoteWidth * _remoteHeight * 4;
            var delta = bytes - _frameTextureBytes;
            _frameTextureBytes = bytes;
            if (delta != 0) { System.Threading.Interlocked.Add(ref s_liveFrameTextureBytes, delta); }
            if (bytes > 0) { System.Threading.Interlocked.Increment(ref s_frameTextureAllocs); }
        }

        internal bool AttachDirtyClient(RdpEmbeddedClient client)
        {
            lock (_gate)
            {
                if (_dirtyAttached) return true;
                if (_dirtyAttachAttempted) return false;
                if (!client.SupportsDirtyFrameCopy) return false;
                var token = unchecked((ulong)System.Threading.Interlocked.Increment(ref s_dirtyTokenSource));
                if (token == 0) token = unchecked((ulong)System.Threading.Interlocked.Increment(ref s_dirtyTokenSource));
                if (!client.AttachDirtyRenderer(token)) return false;
                _dirtyAttachAttempted = true;
                _dirtyToken = token;
                _dirtyAttached = true;
                return true;
            }
        }

        internal void DetachDirtyClient(RdpEmbeddedClient client, bool disableRetry = false)
        {
            lock (_gate)
            {
                if (_dirtyAttached) client.DetachDirtyRenderer(_dirtyToken);
                _dirtyAttached = false;
                _dirtyAttachAttempted = disableRetry;
                _dirtyToken = 0;
            }
        }

        internal RdpDirtyPresentResult TryPresentDirty(RdpEmbeddedClient client, out uint width, out uint height, out uint stride, out long copyTicks, out long presentTicks,
            RdpPreviewStallTap? stall = null, long stallSource = 0)
        {
            lock (_gate) return TryPresentDirtyLocked(client, out width, out height, out stride, out copyTicks, out presentTicks, stall, stallSource);
        }

        private RdpDirtyPresentResult TryPresentDirtyLocked(RdpEmbeddedClient client, out uint width, out uint height, out uint stride, out long copyTicks, out long presentTicks,
            RdpPreviewStallTap? stall, long stallSource)
        {
            width = height = stride = 0; copyTicks = presentTicks = 0;
            if (!_dirtyAttached || !Initialized || _backBuffer is null || _context is null)
            {
                SetFailure("dirty-not-ready", "dirty renderer not attached or initialized");
                return RdpDirtyPresentResult.FatalFailure;
            }
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var mapped = false;
            var stage = "dirty-create-staging";
            var queuedStall = false;
            try
            {
                EnsureStagingLocked();
                stage = "dirty-create-frame-texture";
                EnsureFrameTextureLocked();
                if (_frameTexture is null || _staging is null)
                {
                    SetFailure("dirty-texture-unavailable", "dirty staging/frame texture unavailable");
                    return RdpDirtyPresentResult.FatalFailure;
                }
                stage = "dirty-map-staging";
                var map = _context.Map(_staging, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
                mapped = true;
                stage = "dirty-frame-capacity";
                var capacity64 = (ulong)(uint)map.RowPitch * _remoteHeight;
                if (capacity64 == 0 || capacity64 > uint.MaxValue) throw new InvalidOperationException("staging capacity overflow");
                var dirtyRects = _dirtyRects ??= new RdpNativeInterop.YcnDirtyRect[2048];
                stage = "dirty-copy-native";
                var rc = client.CopyPendingDirty(_dirtyToken, map.DataPointer, (uint)capacity64, (uint)map.RowPitch, out var info, dirtyRects);
                copyTicks = System.Diagnostics.Stopwatch.GetTimestamp() - start;
                if (rc is -4 or -8)
                {
                    // -4 = 会话未找到 / -8 = 连接尚无首帧（正常等待态，不报错、不刷日志）
                    return RdpDirtyPresentResult.NoFrame;
                }
                if (RdpEmbeddedClient.ShouldResizeDirtyTarget(rc, in info, _dirtyToken, _remoteWidth, _remoteHeight))
                {
                    stage = "dirty-unmap-staging";
                    _context.Unmap(_staging, 0); mapped = false;
                    if (!ResizeRemoteLocked(info.Width, info.Height))
                    {
                        LastError = $"dirty resize failed ({info.Width}x{info.Height}): {LastError}";
                        return RdpDirtyPresentResult.FatalFailure;
                    }
                    _frameTextureValid = false;
                    return RdpDirtyPresentResult.NoFrame;
                }
                if (rc != 0)
                {
                    SetFailure(stage, $"dirty copy failed: {rc}", rc);
                    _frameTextureValid = false;
                    return RdpDirtyPresentResult.FatalFailure;
                }
                width = info.Width; height = info.Height; stride = info.Stride;
                if (info.ApiVersion != 1 || info.Token != _dirtyToken || info.RectCount > dirtyRects.Length || width == 0 || height == 0)
                {
                    SetFailure("dirty-invalid-frame-info", "invalid dirty frame info");
                    _frameTextureValid = false;
                    return RdpDirtyPresentResult.FatalFailure;
                }
                if (width != _remoteWidth || height != _remoteHeight)
                {
                    stage = "dirty-unmap-staging";
                    _context.Unmap(_staging, 0); mapped = false;
                    if (!ResizeRemoteLocked(width, height)) return RdpDirtyPresentResult.FatalFailure;
                    _frameTextureValid = false;
                    return RdpDirtyPresentResult.NoFrame;
                }
                if (info.Kind == RdpNativeInterop.DirtyKindEmpty)
                {
                    stage = "dirty-unmap-staging";
                    _context.Unmap(_staging, 0); mapped = false;
                    return RdpDirtyPresentResult.NoFrame;
                }
                stage = "dirty-unmap-staging";
                _context.Unmap(_staging, 0); mapped = false;
                stage = "dirty-upload-frame";
                if (info.Kind == RdpNativeInterop.DirtyKindFull)
                {
                    _context.CopyResource(_frameTexture, _staging);
                    _frameTextureValid = true;
                    _dirtyFullUploads++;
                }
                else if (!_frameTextureValid)
                {
                    SetFailure("dirty-missing-full-frame", "dirty D3D texture invalid without FULL snapshot");
                    return RdpDirtyPresentResult.FatalFailure;
                }
                else if (info.Kind == RdpNativeInterop.DirtyKindBoxes)
                {
                    for (uint i = 0; i < info.RectCount; i++)
                    {
                        var b = dirtyRects[i];
                        var box = new Vortice.Mathematics.Box(b.X, b.Y, 0, b.X + (int)b.W, b.Y + (int)b.H, 1);
                        _context.CopySubresourceRegion(_frameTexture, 0, (uint)b.X, (uint)b.Y, 0, _staging, 0, box);
                        _dirtyBoxCalls++;
                        _dirtyBoxBytes += (long)b.W * b.H * 4;
                    }
                }
                else
                {
                    SetFailure("dirty-unknown-frame-kind", "unknown dirty frame kind", unchecked((int)info.Kind));
                    _frameTextureValid = false;
                    return RdpDirtyPresentResult.FatalFailure;
                }
                stage = "dirty-copy-back-buffer";
                _context.CopyResource(_backBuffer, _frameTexture);
                stage = "dirty-present";
                if (stall is not null && stallSource != 0 && _device is { } device)
                    queuedStall = stall.QueueGpu(device, _context, _frameTexture, stallSource);
                var presentResult = _swapChain!.Present(0, 0);
                if (presentResult.Failure)
                {
                    SetFailure(stage, $"dirty Present failed: 0x{presentResult.Code:X8}", presentResult.Code);
                    _frameTextureValid = false;
                    return RdpDirtyPresentResult.FatalFailure;
                }
                stage = "dirty-ack";
                var ackRc = client.AckDirtyFrame(_dirtyToken, info.Seq);
                var ackOutcome = RdpEmbeddedClient.ClassifyDirtyAckResult(ackRc);
                if (ackOutcome == RdpEmbeddedClient.RdpDirtyAckOutcome.Ok)
                {
                    if (queuedStall && presentResult.Code == 0)
                    {
                        stall!.CommitGpu();
                        queuedStall = false;
                    }
                    presentTicks = System.Diagnostics.Stopwatch.GetTimestamp() - start;
                    return RdpDirtyPresentResult.Presented;
                }
                if (ackOutcome == RdpEmbeddedClient.RdpDirtyAckOutcome.StaleSequence)
                {
                    // 复制与 ACK 之间发生原生刷新/尺寸重置时，令牌仍有效但未确认批次已被原生丢弃并切为 FULL。
                    // 本帧已成功 Present，将持久纹理标为失效并等待下一拍 FULL 快照。
                    _frameTextureValid = false;
                    presentTicks = System.Diagnostics.Stopwatch.GetTimestamp() - start;
                    return RdpDirtyPresentResult.Presented;
                }
                SetFailure(stage, $"dirty frame ack rejected: {ackRc}", ackRc);
                _frameTextureValid = false;
                return RdpDirtyPresentResult.FatalFailure;
            }
            catch (Exception ex)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.try-present-dirty-l.a0cf74e2", handledRoute: true);
                SetFailure(stage, "dirty D3D failure: " + ex.Message, error: ex);
                _frameTextureValid = false;
                return RdpDirtyPresentResult.FatalFailure;
            }
            finally
            {
                if (queuedStall) stall!.DropGpu();
                if (mapped)
                {
                    try { _context.Unmap(_staging, 0); }
                    catch (Exception ex) {
                        if (FailureLog.HandledRouteTraceEnabled)
                            FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.try-present-dirty-l.359fbdd9", handledRoute: true);
                        ReportFailure("dirty-unmap-cleanup", error: ex);
                    }
                }
            }
        }

        /// <summary>远端分辨率变化：重建交换链、staging 与持久帧纹理（同尺寸原则）。
        /// ⚠️ 必须在 UI 线程调（会重建 D3D 资源）。锁是 Monitor（可重入），
        /// 因为 Present 在尺寸不一致时会调用本方法。</summary>
        public bool ResizeRemote(uint width, uint height)
        {
            lock (_gate)
            {
                return ResizeRemoteLocked(width, height);
            }
        }

        private bool ResizeRemoteLocked(uint width, uint height)
        {
            if (RdpResizePolicy.IsNoOp(Initialized, _swapChain is not null, _backBuffer is not null,
                _remoteWidth, _remoteHeight, width, height))
            {
                return true;
            }
            var stage = "resize-restore-surface";
            try
            {
                RestoreRdpSurface();
                stage = "resize-release-old-resources";
                _backBuffer?.Dispose();
                _backBuffer = null;
                ReleaseSharedTextureLocked();
                _staging?.Dispose();
                _staging = null;
                TrackStagingBytes();
                _frameTexture?.Dispose();
                _frameTexture = null;
                _frameTextureValid = false;
                TrackFrameTextureBytes();
                stage = "resize-buffers";
                var result = _swapChain?.ResizeBuffers(0, width, height, Format.B8G8R8A8_UNorm, 0);
                if (result is { Failure: true } failure)
                {
                    SetFailure(stage, $"ResizeBuffers failed: 0x{failure.Code:X8}", failure.Code);
                    TryRecoverBackBuffer();
                    return false;
                }
                _remoteWidth = width;
                _remoteHeight = height;
                stage = "resize-get-back-buffer";
                _backBuffer = _swapChain?.GetBuffer<ID3D11Texture2D>(0);
                return true;
            }
            catch (Exception ex)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.resize-remote-locke.d2a9a8f3", handledRoute: true);
                SetFailure(stage, "ResizeRemote: " + ex.Message, error: ex);
                TryRecoverBackBuffer();
                return false;
            }
        }

        private void TryRecoverBackBuffer()
        {
            if (_backBuffer is not null || _swapChain is null) return;
            try { _backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0); }
            catch (Exception ex) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.try-recover-back-bu.15cdb982", handledRoute: true);
                ReportFailure("resize-reacquire-back-buffer", error: ex);
            }
        }

        /// <summary>
        /// D3D 直填：原生锁内把帧逐行写入已映射 staging，再 CopyResource/Present。
        /// 不创建托管 byte[]；尺寸竞态或目标不足时按原生返回尺寸重建并重试一次。
        /// 始终 Unmap；只有 D3D 资源重建/呈现真失败才返回 FatalFailure。
        /// </summary>
        internal RdpD3DPresentResult TryPresentFromClient(
            RdpEmbeddedClient client,
            out uint width,
            out uint height,
            out uint stride,
            out long copyTicks,
            out long presentTicks)
        {
            lock (_gate)
            {
                return TryPresentFromClientLocked(client, out width, out height, out stride,
                    out copyTicks, out presentTicks);
            }
        }

        private RdpD3DPresentResult TryPresentFromClientLocked(
            RdpEmbeddedClient client,
            out uint width,
            out uint height,
            out uint stride,
            out long copyTicks,
            out long presentTicks)
        {
            width = height = stride = 0;
            copyTicks = 0;
            var totalStart = System.Diagnostics.Stopwatch.GetTimestamp();
            presentTicks = 0;

            if (!Initialized || _backBuffer is null || _context is null)
            {
                SetFailure("mapped-not-ready", "renderer not initialized");
                return RdpD3DPresentResult.FatalFailure;
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var mapped = false;
                var needsResize = false;
                var mappedDimensions = false;
                var stage = "mapped-create-staging";
                try
                {
                    EnsureStagingLocked();
                    if (_staging is null)
                    {
                        SetFailure("mapped-staging-unavailable", "staging texture unavailable");
                        return RdpD3DPresentResult.FatalFailure;
                    }
                    stage = "mapped-map-staging";
                    var map = _context.Map(_staging, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
                    mapped = true; // Map 已成功；任何后续失败和 return 都必须在 finally 中 Unmap

                    var capacity = (ulong)(uint)map.RowPitch * _remoteHeight;
                    if (capacity == 0 || capacity > uint.MaxValue)
                    {
                        SetFailure("mapped-invalid-capacity", "staging capacity overflow");
                        return RdpD3DPresentResult.FatalFailure;
                    }

                    var copyStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    stage = "mapped-copy-native";
                    var copyResult = client.TryCopyFrameToMappedBuffer(
                        map.DataPointer,
                        (uint)capacity,
                        (uint)map.RowPitch,
                        out width,
                        out height,
                        out stride);
                    copyTicks += System.Diagnostics.Stopwatch.GetTimestamp() - copyStart;

                    if (copyResult == RdpMappedFrameCopyResult.ResizeRequired)
                    {
                        needsResize = width > 0 && height > 0;
                    }
                    else if (copyResult == RdpMappedFrameCopyResult.Unsupported)
                    {
                        SetFailure("mapped-api-unavailable", "native strided frame copy unavailable");
                        return RdpD3DPresentResult.Unsupported;
                    }
                    else if (copyResult == RdpMappedFrameCopyResult.NoFrame)
                    {
                        // 原生 -4/-8 是会话/尺寸竞态，只丢本拍，不能关闭 D3D。
                        LastError = "native frame unavailable";
                        return RdpD3DPresentResult.NoFrame;
                    }
                    else if (copyResult != RdpMappedFrameCopyResult.Success)
                    {
                        // 其余原生错误表示帧状态或参数真实损坏：回退软渲染，避免永久静默丢帧。
                        LastError = "native strided frame copy failed";
                        return RdpD3DPresentResult.FatalFailure;
                    }
                    else
                    {
                        mappedDimensions = width == _remoteWidth && height == _remoteHeight;
                        needsResize = !mappedDimensions;
                    }

                    if (mappedDimensions)
                    {
                        stage = "mapped-unmap-staging";
                        _context.Unmap(_staging, 0);
                        mapped = false;
                        stage = "mapped-copy-back-buffer";
                        _context.CopyResource(_backBuffer, _staging);
                        stage = "mapped-present";
                        var presentResult = _swapChain!.Present(0, 0);
                        if (presentResult.Failure)
                        {
                            SetFailure(stage, $"Present failed: 0x{presentResult.Code:X8}", presentResult.Code);
                            return RdpD3DPresentResult.FatalFailure;
                        }
                        presentTicks = System.Diagnostics.Stopwatch.GetTimestamp() - totalStart;
                        return RdpD3DPresentResult.Presented;
                    }
                }
                catch (Exception ex)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.try-present-from-cl.ab2b3118", handledRoute: true);
                    SetFailure(stage, ex.Message, error: ex);
                    presentTicks = System.Diagnostics.Stopwatch.GetTimestamp() - totalStart;
                    return RdpD3DPresentResult.FatalFailure;
                }
                finally
                {
                    if (mapped)
                    {
                        try { _context.Unmap(_staging, 0); }
                        catch (Exception ex) {
                            if (FailureLog.HandledRouteTraceEnabled)
                                FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.try-present-from-cl.c6e968d8", handledRoute: true);
                            ReportFailure("mapped-unmap-cleanup", error: ex);
                        }
                    }
                }

                if (!needsResize)
                {
                    LastError = "native frame has no dimensions";
                    presentTicks = System.Diagnostics.Stopwatch.GetTimestamp() - totalStart;
                    return RdpD3DPresentResult.NoFrame;
                }
                if (!ResizeRemoteLocked(width, height))
                {
                    presentTicks = System.Diagnostics.Stopwatch.GetTimestamp() - totalStart;
                    return RdpD3DPresentResult.FatalFailure;
                }
            }

            // 分辨率在两次尝试之间仍在变化：本拍不呈现，下一拍重来；不升级为 D3D 永久故障。
            LastError = "remote resolution changed during direct present";
            presentTicks = System.Diagnostics.Stopwatch.GetTimestamp() - totalStart;
            return RdpD3DPresentResult.NoFrame;
        }

        /// <summary>上传一帧（同尺寸 CopyResource）并呈现。失败返回 false。
        /// ⚠️ 必须在 UI 线程调（本方法整体在一个 GPU 阻塞段里，绝不能拖到后台线程 ——
        /// 那会让 UI 线程与 GPU 互相等，成假死）。</summary>
        public bool Present(ReadOnlySpan<byte> pixels, uint width, uint height, uint stride)
        {
            lock (_gate)
            {
                return PresentLocked(pixels, width, height, stride);
            }
        }

        private bool PresentLocked(ReadOnlySpan<byte> pixels, uint width, uint height, uint stride)
        {
            if (!Initialized || _backBuffer is null || _context is null)
            {
                SetFailure("upload-not-ready", "renderer not initialized");
                return false;
            }
            if (width != _remoteWidth || height != _remoteHeight)
            {
                if (!ResizeRemoteLocked(width, height))
                {
                    return false;
                }
            }
            var stage = "upload-create-staging";
            try
            {
                EnsureStagingLocked();
                if (_staging is null)
                {
                    SetFailure("upload-staging-unavailable", "staging texture unavailable");
                    return false;
                }
                // 上传远端帧：Map/Unmap 手动拷贝。不用 UpdateSubresource 的 span 重载——
                // 每帧 new 的数组若在原生执行期间被 GC 回收会 AV（M4 崩溃 bug），fixed 显式固定
                stage = "upload-map-staging";
                var mapped = _context.Map(_staging, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
                var unmapped = true;
                try
                {
                    unsafe
                    {
                        stage = "upload-copy-pixels";
                        fixed (byte* src = pixels)
                        {
                            var dst = (byte*)mapped.DataPointer;
                            var rowBytes = (int)(width * 4);
                            if ((uint)mapped.RowPitch == stride)
                            {
                                Buffer.MemoryCopy(src, dst, (long)mapped.RowPitch * height, (long)stride * height);
                            }
                            else
                            {
                                for (var row = 0; row < height; row++)
                                {
                                    Buffer.MemoryCopy(
                                        src + (ulong)(stride * row),
                                        dst + (ulong)(mapped.RowPitch * row),
                                        rowBytes,
                                        rowBytes);
                                }
                            }
                        }
                    }
                }
                finally
                {
                    try { _context.Unmap(_staging, 0); }
                    catch (Exception ex)
                    {
                        if (FailureLog.HandledRouteTraceEnabled)
                            FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.present-locked.e27ee653", handledRoute: true);
                        unmapped = false;
                        SetFailure("upload-unmap-staging", ex.Message, error: ex);
                    }
                }
                if (!unmapped) return false;
                stage = "upload-copy-back-buffer";
                _context.CopyResource(_backBuffer, _staging);
                stage = "upload-present";
                return PresentSwapChainLocked();
            }
            catch (Exception ex)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.present-locked.03996470", handledRoute: true);
                SetFailure(stage, ex.Message, error: ex);
                return false;
            }
        }

        private unsafe void UnbindDirectSurface()
        {
            var iid = new Guid("88fd8248-10da-4810-bb4c-010dd27faea9");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(_panelPtr, ref iid, out var native));
            try
            {
                var setHandle = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)(*(IntPtr**)native)[4];
                Marshal.ThrowExceptionForHR(setHandle(native, IntPtr.Zero));
            }
            finally { Marshal.Release(native); GC.KeepAlive(_panel); }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_dirtyAttached) { _frameTextureValid = false; }
                if (Initialized) { System.Threading.Interlocked.Decrement(ref _liveRenderers); }
                Initialized = false;
                if (_directSurfaceBound)
                {
                    try { UnbindDirectSurface(); }
                    catch (Exception error)
                    {
                        if (FailureLog.HandledRouteTraceEnabled)
                            FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.dispose.6adc15e3", handledRoute: true);
                        ReleaseSucceeded = false;
                        ReportFailure("dispose-unbind-direct-surface", error: error);
                    }
                }
                try { SetPanelSwapChain(IntPtr.Zero); }
                catch (Exception ex) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.rdp-d3-drenderer.dispose.9a6d762a", handledRoute: true);
                    ReleaseSucceeded = false;
                    ReportFailure("dispose-unbind-swap-chain", error: ex);
                }
                finally
                {
                    _directSurfaceBound = false;
                    _boundDirectSurfaceHandle = IntPtr.Zero;
                    _panelPtr = IntPtr.Zero;
                    _panel = null;
                }
                ReleaseSharedTextureLocked();
                DisposeResource(_staging, "dispose-staging");
                DisposeResource(_frameTexture, "dispose-frame-texture");
                DisposeResource(_backBuffer, "dispose-back-buffer");
                DisposeResource(_swapChain, "dispose-swap-chain");
                DisposeResource(_context, "dispose-device-context");
                DisposeResource(_device, "dispose-device");
                // 计数结算必须在字段清空之前：清零后就看不出这一路曾持有多少固定资源。
                if (_stagingBytes != 0) { System.Threading.Interlocked.Add(ref s_liveStagingBytes, -_stagingBytes); _stagingBytes = 0; }
                if (_frameTextureBytes != 0) { System.Threading.Interlocked.Add(ref s_liveFrameTextureBytes, -_frameTextureBytes); _frameTextureBytes = 0; }
                if (_swapChain is not null) { System.Threading.Interlocked.Increment(ref s_swapChainDisposes); }
                if (_device is not null) { System.Threading.Interlocked.Increment(ref s_deviceDisposes); }
                _staging = null;
                _frameTexture = null;
                _frameTextureValid = false;
            _dirtyTextureResets++;
                _backBuffer = null;
                _swapChain = null;
                _context = null;
                _device = null;
                _panelPtr = IntPtr.Zero;
            }
        }
    }
}
