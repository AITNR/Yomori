// RdpView：内嵌远程桌面画面控件。
//
// M4 生产渲染：D3D11 SwapChainPanel（交换链 = 远端分辨率；缩放/居中由 CompositionScale
// + 布局完成，GPU 组合器采样）。D3D 初始化或呈现失败时在覆盖层显式报错，不静默回退软渲染；
// 仅在用户显式选择软件渲染（render_backend=software / --embed-nod3d）时走 SoftwareBitmap。
// D3D 采用**惰性初始化**：第一帧到达时按真实帧尺寸创建（Connect/AttachClient 两用）。
//
// 输入：指针/键盘事件经 RdpInputMapper 转发；全屏接管见 ChannelsPage 的 LL 钩子。
using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views
{
    public sealed partial class RdpView : UserControl, IPreviewStallStateSink
    {
        private RdpEmbeddedClient? _client;
        private readonly SurfaceCoordinator _surfaceCoordinator = new();
        private readonly SurfaceMountLease _mountLease;
        private SurfaceMountToken _surfaceMount => _mountLease.Current;
        private SoftRenderState? _softRenderState;
        /// <summary>
        /// 软渲染复用的 SoftwareBitmap（由 SoftRenderState 持有；尺寸不变就原地更新内容）。
        /// 🔑 2026-10-16 修：原来是每帧 <c>CreateCopyFromBuffer</c> new 一个 8.3MB 对象，
        /// 每秒 ~200MB 内存压力全涌进 <c>GC.AddMemoryPressure</c>，UI 线程最终堵死在该调用里
        /// （dump 实证：栈顶 <c>System.GC._AddMemoryPressure</c>，LOH 16.7MB = 2×8.3MB 帧缓冲）。
        /// 现在整条连接只建一次，内存压力从「每帧 8.3MB」降到「每连接一次」。
        /// </summary>
        private Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher;
        private RdpD3DRenderer? _renderer;
        private bool _gpuTeardownFailed;
        private bool _avc444PanelBindingAttempted;
        private bool _d3dFailed;               // D3D 初始化/呈现失败后本实例停用并在界面显式报错（不静默回退软渲染）
        private bool _avc444Failed;            // AVC444 GPU 直显失败后本实例显式报错（不静默降级 GDI）
        private string? _lastDirectOverlay;    // DirectGpu 进度/错误覆盖层去重（避免 120Hz 重复写 XAML）
        private bool _initQueued;              // 惰性初始化已排队（防高频帧重复排队泄漏渲染器）
        private int _initQueueRejected;
        private bool _renderSuspended;         // 全屏时页面内渲染器挂起，避免双路渲染
        private bool _occlusionLogged;         // 遮挡闸门变化诊断只记一次（不逐拍刷屏）
        private long _lastFrameArrivedTick;    // 最近一次 end_paint（原生线程写，帧节奏统计用）
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _presentTimer;  // 16ms 呈现节拍器（≈60Hz）
        internal double FpsOverlayTopInset { set => PartFpsOverlay.TopInset = value; }
        private static long s_liveSoftRenderStates;
        private static long s_softRendersInFlight;

        /// <summary>
        /// 主窗口不可见（最小化 / 收进托盘）时为 true：所有 RdpView 停止抓帧与呈现。
        ///
        /// <para>为什么需要它：呈现节拍器是 16ms 一跳，每跳都要 Map staging、写纹理、Present。
        /// 窗口看不见时这些工作对用户没有任何价值，却让整条 D3D 表面链一直处于"热"状态，
        /// 系统没法把专用工作集裁下去（实测：窗口正常时专用工作集约 730 MiB，
        /// 没人碰的时候能掉到 238 MiB）。停掉呈现后，页面自然变冷，裁剪才有意义。</para>
        ///
        /// <para>会话与网络不受影响；<b>解码也一并暂停</b>：H.264 解码才是每帧 4–5 ms 的大头，
        /// 只停呈现能省下的不到两成。不可见时整帧丢弃（见 SuspendAllForHiddenWindow）。</para>
        /// </summary>
        private static volatile bool s_windowOccluded;
        private static int s_independentViews;
        private bool _independentWindow;
        private bool IsWindowOccluded => s_windowOccluded && !_independentWindow;
        private static int s_nextPreviewConsumerId;
        private readonly int _previewConsumerId = System.Threading.Interlocked.Increment(ref s_nextPreviewConsumerId);
        private static event Action? s_windowOcclusionChanged;

        /// <summary>本实例上次 tick 时是否被窗口可见性挡住；恢复后要补一帧。</summary>
        private bool _resumeNeedsFirstFrame;

        /// <summary>主窗口隐藏/最小化：暂停所有画面的抓帧、呈现与解码。</summary>
        public static void SuspendAllForHiddenWindow()
        {
            s_windowOccluded = true;
            SetDecodePaused(s_independentViews == 0);
            s_windowOcclusionChanged?.Invoke();
        }

        /// <summary>主窗口恢复可见：恢复解码并允许各画面继续呈现（下一拍自行补首帧）。</summary>
        public static void ResumeAllForHiddenWindow()
        {
            s_windowOccluded = false;
            SetDecodePaused(false);
            s_windowOcclusionChanged?.Invoke();
        }

        internal void SetIndependentWindow(bool value)
        {
            if (_independentWindow == value) return;
            _independentWindow = value;
            s_independentViews += value ? 1 : -1;
            if (s_windowOccluded) SetDecodePaused(s_independentViews == 0);
            SyncDirectPreviewConsumer();
        }

        /// <summary>
        /// 把「不可见就停解码」交给原生层。
        ///
        /// <para>解码发生在 freerdp3.dll 内部，托管侧碰不到，只能经 ycn_rdp.dll 写进程环境
        /// 变量转达。开关是**进程级**的，所以前提必须是「整个窗口都不可见」——这正是
        /// Suspend/Resume 的语义。</para>
        ///
        /// <para>原生状态写入失败和版本不匹配记录到运行诊断。</para>
        /// </summary>
        private static void SetDecodePaused(bool paused)
        {
            RdpNativeInterop.SetGlobalDecodePaused(paused);
        }

        /// <summary>
        /// 渲染世代号。每次 DetachClient / Disconnect 自增；
        /// AwaitSoftRenderAsync 在 await 前后比对自己那一代的号，不匹配就立即放弃。
        ///
        /// 🔑 为什么必须有（2026-10-16 实测）：原来 OnPresentTick 用
        /// <c>_ = RenderFrameAsync(...)</c> 即发即弃，而旧的全局防重入标志无法区分连接世代。
        /// 页面切走 / 弹出窗口 / 每次重连都会留下一批卡在 await SetBitmapAsync 的任务，
        /// 它们持着已废弃的 SoftwareBitmapSource / SoftwareBitmap 无法回收。
        /// dump 实证：健康进程仅运行 3 分钟就堆到 36 个
        /// AsyncStateMachineBox&lt;RenderFrameAsync&gt;（而 RdpView 只有 14 个），卡死现场是 32 个。
        /// 这些僵尸任务持续调 SetBitmapAsync → XAML 反复重绑合成表面
        /// （卡死栈顶正是 WUCBrushManager::GetSurfaceBrush →
        /// CompositionSurfaceBrush::SetSurface），把渲染线程挤占干净。
        /// </summary>
        private int _renderGeneration;

        /// <summary>
        /// 「还没呈现过第一帧」标记（2026-10-23 修「切页回来黑屏」）。
        ///
        /// 原生侧只在 end_paint（服务器真的画了东西）时回调 FrameArrived，
        /// **远端桌面完全静止时一帧都不来**。而 D3D 渲染器与首次呈现都挂在「新帧到达」上，
        /// 于是：页面切走 → 解挂并 Dispose 渲染器；切回来 → 远端静止 → 没有新帧 →
        /// 渲染器永远不建、画面永远空着，只有断开重连（重连必有一次全屏重绘）才恢复。
        ///
        /// 原生侧始终保留最后一帧（<c>s-&gt;frame</c> + <c>frame_valid</c>），
        /// 所以这里只要允许节拍器在「没有新帧」时也主动抓一次即可恢复画面。
        /// </summary>
        private bool _pendingFirstFrame;

        /// <summary><see cref="_pendingFirstFrame"/> 的重试次数（抓帧失败时的退避上限）。</summary>
        private int _pendingFirstFrameTries;

        /// <summary>首帧重试上限：约 10 秒（16ms 一拍）。超过就停手，避免会话已断时空转 P/Invoke。</summary>
        private const int PendingFirstFrameMaxTries = 600;

        /// <summary>
        /// 「画面已结束」兜底覆盖层是否正在显示。
        ///
        /// <para>首帧重试耗尽仍取不到帧时挂上它（见 <see cref="MarkFrameUnavailable"/>）；
        /// 只要之后又能取到帧（重新连上、会话恢复），就必须撤掉 —— 否则会一直盖着画面。</para>
        /// </summary>
        private bool _endingOverlayShown;

        /// <summary>本实例当前在飞（已发出、尚未结束）的渲染任务数；仅供诊断。</summary>
        private int _renderInFlight;

        /// <summary>当前尚未释放的软渲染资源状态数，供 VM 的周期诊断采样。</summary>
        public static long LiveSoftRenderStates => System.Threading.Interlocked.Read(ref s_liveSoftRenderStates);

        /// <summary>所有 RdpView 当前在飞的软渲染任务数，供 VM 的周期诊断采样。</summary>
        public static long SoftRendersInFlight => System.Threading.Interlocked.Read(ref s_softRendersInFlight);

        /// <summary>
        /// 一次连接的软渲染资源。断开时先使状态失效并取消 WinRT 操作；若仍有
        /// SetBitmapAsync 在飞，则由最后一个退出的渲染任务释放其 bitmap。
        /// </summary>
        private sealed class SoftRenderState
        {
            private int _inFlight;
            private int _rendering;
            private int _retired;
            private int _disposed;

            public SoftRenderState(SoftwareBitmapSource source, string? channelId)
            {
                Source = source;
                ChannelId = channelId;
                CommitFailure = new FailureLog.RepeatedFailure("rdp-renderer.software-commit", correlation: channelId);
                PresentFailure = new FailureLog.RepeatedFailure("rdp-renderer.software-present", correlation: channelId);
                System.Threading.Interlocked.Increment(ref RdpView.s_liveSoftRenderStates);
            }

            public SoftwareBitmapSource? Source { get; private set; }
            public string? ChannelId { get; }
            public FailureLog.RepeatedFailure CommitFailure { get; }
            public FailureLog.RepeatedFailure PresentFailure { get; }
            public SoftwareBitmap? Bitmap { get; set; }
            public int BitmapWidth { get; set; }
            public int BitmapHeight { get; set; }
            public System.Threading.CancellationTokenSource Cancellation { get; } = new();
            public bool IsRetired => System.Threading.Volatile.Read(ref _retired) != 0;

            public bool IsRendering => System.Threading.Volatile.Read(ref _rendering) != 0;

            public bool TryBeginRender() =>
                !IsRetired && System.Threading.Interlocked.CompareExchange(ref _rendering, 1, 0) == 0;

            public void EndRender() => System.Threading.Volatile.Write(ref _rendering, 0);

            public void Enter()
            {
                System.Threading.Interlocked.Increment(ref _inFlight);
                System.Threading.Interlocked.Increment(ref RdpView.s_softRendersInFlight);
            }

            public void Exit()
            {
                var remaining = System.Threading.Interlocked.Decrement(ref _inFlight);
                System.Threading.Interlocked.Decrement(ref RdpView.s_softRendersInFlight);
                if (remaining == 0 && IsRetired)
                {
                    DisposeResources();
                }
            }

            public void Retire()
            {
                if (System.Threading.Interlocked.Exchange(ref _retired, 1) != 0)
                {
                    return;
                }

                try { Cancellation.Cancel(); }
                catch (Exception ex) { FailureLog.Write("rdp-renderer.software-cancel", ex, ChannelId); }
                if (System.Threading.Volatile.Read(ref _inFlight) == 0)
                {
                    DisposeResources();
                }
            }

            private void DisposeResources()
            {
                if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                var bitmap = Bitmap;
                Bitmap = null;
                BitmapWidth = 0;
                BitmapHeight = 0;
                Source = null;
                CommitFailure.End(recovered: false);
                PresentFailure.End(recovered: false);
                try
                {
                    bitmap?.Dispose();
                }
                catch (Exception ex) { FailureLog.Write("rdp-renderer.software-release-bitmap", ex, ChannelId); }
                finally
                {
                    try
                    {
                        Cancellation.Dispose();
                    }
                    catch (Exception ex) { FailureLog.Write("rdp-renderer.software-release-cancellation", ex, ChannelId); }
                    finally
                    {
                        System.Threading.Interlocked.Decrement(ref RdpView.s_liveSoftRenderStates);
                    }
                }
            }
        }
        private bool _renderPathLogged;        // 「当前渲染路径」只写一次日志
        private long _frameArrivals;           // 统计窗口内的帧到达次数（原生线程写）
        private long _maxArrivalGapMs;         // 统计窗口内最大帧间隔（原生线程写）
        private long _statsWindowStart;        // 统计窗口起点（UI 线程写）
        private int _frameSeq;                 // 帧到达序号（原生线程递增）
        private int _stallPaintSeq;            // 只标记仍属于当前原生 session 的预览更新
        private IntPtr _avc444Presenter;
        private IntPtr _avc444SwapChain;
        private byte[]? _avc444StallBuffer;
        private int _presentedSeq;             // 已呈现到的序号（UI 线程写）
        private long _windowStartFrames;       // 统计窗口起点时的 FramesRendered（算呈现帧率用）
        private long _directFramesInWindow;
        private readonly RdpFramePhaseStats _phaseStats = new(); // 5 秒窗口的分阶段计时/字节聚合
        private int _lastGfxState = -1;        // 上次打印过的 GFX 状态
        private uint _lastDvcCount;            // 上次打印过的通道数
        private double _remoteWidth;
        private double _remoteHeight;
        private bool _inputLocked;             // 锁定：鼠标穿透 + 键盘映射全部停用
        private bool _layoutLocked;            // 布局强制锁（缩略格）：与用户手锁分离，不进配置、不亮锁图标
        private readonly System.Collections.Generic.Dictionary<(RdpEmbeddedClient Client, int Session, ushort ScanCode, bool Extended), byte> _windowedKeysHeld = new();

        private const ulong VkNumLock = 0x90;  // 见 OnKeyDown：切换后需补发锁状态快照

        /// <summary>画面刷新次数（诊断/验收计数）。</summary>
        public ulong FramesRendered { get; private set; }

        /// <summary>已转投远端的按键次数（诊断/验收计数）。</summary>
        public ulong KeysForwarded { get; private set; }

        /// <summary>会话断开（含原生 reason 与详情）。</summary>
        public event EventHandler<(int Session, int Reason, string Detail)>? SessionDisconnected;

        /// <summary>全屏切换请求（F11）。由页面/宿主决定是否进入全屏。</summary>
        public event EventHandler? FullScreenToggleRequested;

        /// <summary>相对鼠标切换请求（F9）。由页面/宿主决定是否进入或退出相对鼠标模式。</summary>
        public event EventHandler? RelativeMouseToggleRequested;

        /// <summary>诊断日志出口（页面注入 VM.AppendLog）。</summary>
        public Action<string>? DiagnosticLog;

        public RdpView()
        {
            _mountLease = new SurfaceMountLease(_surfaceCoordinator);
            InitializeComponent();
            Loaded += (_, _) =>
            {
                _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
                IsTabStop = true;
                IsHitTestVisible = true;
            };
            Unloaded += (_, _) => PartFpsOverlay.Reset();
            SizeChanged += (_, _) => UpdateFpsOverlayPosition();

            // ---- 指针（M3）----
            PointerMoved += OnPointerMoved;
            PointerPressed += OnPointerPressed;
            PointerReleased += OnPointerReleased;
            PointerWheelChanged += OnPointerWheel;
            PointerExited += OnPointerReleased; // 拖拽中移出画面 → 释放按键，防远端卡键

            // ---- 键盘（M3）----
            KeyDown += OnKeyDown;
            KeyUp += OnKeyUp;
            LostFocus += (_, _) => ReleaseWindowedKeys();

            // 画面上的双击**不做**任何本地动作：双击要原样转投远端（双击图标、选中文字），
            // 全屏只留「F11 + 全屏按钮」两个显式入口。
        }

        /// <summary>连接目标。返回 false 表示发起失败（错误经状态文本显示）。</summary>
        public bool Connect(RdpConnectInfo info)
        {
            DetachClient();

            // 渲染后端选择必须在任何判断之前同步进来（DisableD3D 本来只看命令行，
            // 现在覆盖 render_backend 配置项）。
            Yomori.Services.RdpD3DRenderer.PushRenderBackend(
                App.Renderer.RdpSurfaceSoftwareOnly);

            PrepareRenderSurface();

            _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            _client = new RdpEmbeddedClient();
            MountSurface(_client);
            HookClient(_client);
            _client.AddFrameConsumer();
            MarkPendingFirstFrame();
            StartPresentTimer();

            ShowOverlay("连接中…", progress: true);
            try
            {
                var connected = _client.Connect(info);
                if (!connected) _surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount);
                return connected;
            }
            catch (Exception ex)
            {
                FailureLog.Write("rdp-view.connect", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                _surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount);
                ShowOverlay($"连接失败：{ex.Message}", progress: false);
                return false;
            }
        }

        /// <summary>接管外部 client（全屏窗口复用同一会话时用）。</summary>
        public void AttachClient(RdpEmbeddedClient client)
        {
            // DetachClient 会顺带复位 _renderSuspended / _occlusionLogged，
            // 保证接管一条已连上的会话时不会继承上一个实例的挂起态。
            DetachClient();

            // 同 Connect：入口处同步一次渲染后端选择。
            Yomori.Services.RdpD3DRenderer.PushRenderBackend(
                App.Renderer.RdpSurfaceSoftwareOnly);
            PrepareRenderSurface();

            _client = client;
            MountSurface(_client);
            HookClient(_client);
            // 挂上即恢复解码（若之前因「没人看」被暂停，原生层会在下一帧请求全帧刷新）。
            var wasPaused = client.DecodePaused;
            _client.AddFrameConsumer();
            client.SurfaceLifecycle?.Invoke(true);
            if (wasPaused && !client.DecodePaused)
            {
                DiagnosticLog?.Invoke("[embed] 已挂上画面：本通道恢复解码（首帧请求全帧刷新）");
            }

            _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            // 切页回来 / 全屏接管：远端可能自始至终没画过任何东西（静止桌面），
            // FrameArrived 一次都不会来，必须允许节拍器主动抓一次原生缓存或共享显存的最后一帧。
            (client.DirectBridge as DirectGpuBridge)?.RequestRepaintOnReattach();
            MarkPendingFirstFrame();
            StartPresentTimer();
            ShowOverlay("全屏会话", progress: false, hide: true);
            UpdatePanelLayout();
            s_windowOcclusionChanged -= OnWindowOcclusionChanged;
            s_windowOcclusionChanged += OnWindowOcclusionChanged;
            SyncDirectSuppressPolicy("画面视图已挂接");
            SyncDirectPreviewConsumer();
        }

        private void MountSurface(RdpEmbeddedClient client)
        {
            _gpuTeardownFailed = false;
            var mode = client.DirectBridge is DirectGpuBridge
                ? SurfacePresentationMode.DirectGpu
                : RdpD3DRenderer.ShouldUseSoftware
                    ? SurfacePresentationMode.EmbeddedSoftware
                    : SurfacePresentationMode.Unknown;
            _mountLease.Mount(
                client,
                string.IsNullOrWhiteSpace(client.DiagnosticChannelId) ? "rdp" : client.DiagnosticChannelId,
                client.ConnectionInstance,
                SurfaceIdentity.ForWindow(PartPanel),
                mode,
                captureActive: client.State == RdpClientState.Connected,
                superseded: OnSurfaceSuperseded);
        }

        internal bool IsSurfaceCurrent => _mountLease.IsCurrent(_surfaceMount);

        void IPreviewStallStateSink.SetPreviewStallState(RdpPreviewStallTap source, SurfaceStallState state)
        {
            if (ReferenceEquals(_client?.StallPreview, source))
                _surfaceCoordinator.SetStall(_surfaceMount, state);
        }

        private void OnSurfaceSuperseded(SurfaceMountToken token)
        {
            if (!_surfaceMount.Equals(token)) return;
            try { DetachClient(); }
            catch (Exception error)
            {
                FailureLog.Write("rdp-view.surface-superseded", error, token.ChannelId);
            }
        }

        /// <summary>
        /// 按当前渲染后端选择准备画面。
        ///
        /// 🔑 <b>这个方法必须在连接前调</b>（2026-10-15 修）。
        ///
        /// 之前的疏漏：软渲染只被当成“回退方案”—— <c>_bitmapSource</c> 只在
        /// <c>OnFrameArrived</c> 的 D3D 初始化分支里创建（初始化失败 / Present 失败两处）。
        /// 用户主动选 <c>render_backend=software</c> 时，这两条分支都不走，
        /// <c>_bitmapSource</c> 永远是 null，而 <c>OnPresentTick</c> 的软渲染分支要求
        /// <c>_bitmapSource is not null</c> —— 结果就是「帧一直在来（日志 40+ 次/秒）但呈现 0 帧、黑屏」。
        ///
        /// 现在把它提前到入口：选了软渲染就立即把 SoftwareBitmapSource 挂好，
        /// 不再依赖 D3D 先失败。
        /// </summary>
        private void PrepareRenderSurface()
        {
            if (Yomori.Services.RdpD3DRenderer.ShouldUseSoftware)
            {
                // 软渲染：直接把 Image 挂上 SoftwareBitmapSource（不用等 D3D 先失败）
                if (_softRenderState is null || _softRenderState.IsRetired)
                {
                    CreateSoftRenderState();
                }

                PartFrame.Visibility = Visibility.Visible;
                PartPanel.Visibility = Visibility.Collapsed;
                PartViewbox.Visibility = Visibility.Collapsed;

                LogRenderPathOnce("SoftwareBitmap（主动选择的软渲染）");
                return;
            }

            // D3D 路线：画面由 OnFrameArrived 惰性初始化（要用第一帧的真实尺寸），
            // 这里只确保 Image 不会把交换链面板遮住。
            PartFrame.Source = null;
            PartFrame.Visibility = Visibility.Collapsed;
        }

        /// <summary>只解除事件绑定与画面，不断开会话（交还另一处 RdpView 时用）。</summary>
        public void DetachClient()
        {
            s_windowOcclusionChanged -= OnWindowOcclusionChanged;
            ReleaseWindowedKeys();
            var oldClient = _client;
            var releasingMount = _mountLease.Retire(_surfaceMount);
            if (oldClient is not null)
            {
                try
                {
                    oldClient.StallPreview?.Invalidate(this);
                    (oldClient.DirectBridge as DirectGpuBridge)?.RemovePreviewConsumer(_previewConsumerId);
                    _renderer?.DetachDirtyClient(oldClient);
                }
                catch (Exception error)
                {
                    FailureLog.Write("rdp-view.detach-render-consumer", error, oldClient.DiagnosticChannelId);
                }
                finally
                {
                    UnhookClient(oldClient);
                    // 不论前面的资源清理是否异常，都必须先摘掉事件与消费者，避免半挂载双消费者。
                    try { oldClient.RemoveFrameConsumer(); }
                    catch (Exception error)
                    {
                        FailureLog.Write("rdp-view.remove-frame-consumer", error, oldClient.DiagnosticChannelId);
                    }
                    try { oldClient.SurfaceLifecycle?.Invoke(false); }
                    catch (Exception error)
                    {
                        FailureLog.Write("rdp-view.surface-lifecycle-detach", error, oldClient.DiagnosticChannelId);
                    }
                    _client = null;
                }
                if (oldClient.DecodePaused)
                {
                    DiagnosticLog?.Invoke("[embed] 已摘除画面：本通道无消费者，暂停解码（服务端仍推帧，带宽不变）");
                    (oldClient.DirectBridge as DirectGpuBridge)?.SetSuppressAllowed(true, "画面视图已摘除");
                }
            }
            // 推进世代号：让已在飞的软渲染任务在下一个检查点自行退出
            System.Threading.Interlocked.Increment(ref _renderGeneration);
            // 交接/切页后本实例不再处于全屏挂起态；该标志原先从不复位，
            // 会像遮挡闸门一样跨重建残留，使新 renderer 永不呈现（2026-11-08）。
            _renderSuspended = false;
            _occlusionLogged = false;
            ReleaseAvc444Presenter(oldClient?.DiagnosticChannelId, releasingMount, retired: true);
            ReleaseRenderer(releasingMount, retired: true);
            _initQueued = false;
            System.Threading.Interlocked.Exchange(ref _initQueueRejected, 0);
            _d3dFailed = false;
            _avc444Failed = false;
            _lastDirectOverlay = null;
            _renderPathLogged = false;
            _statsWindowStart = 0;
            System.Threading.Interlocked.Exchange(ref _frameArrivals, 0);
            System.Threading.Interlocked.Exchange(ref _maxArrivalGapMs, 0);
            _phaseStats.Reset();
            RetireSoftRenderState();
            _presentTimer?.Stop();
            _presentTimer = null;
            _pendingFirstFrame = false;
            _pendingFirstFrameTries = 0;
            _endingOverlayShown = false;
            _lastFrameArrivedTick = 0;
            _frameSeq = 0;
            _stallPaintSeq = 0;
            _presentedSeq = 0;
            _windowStartFrames = 0;
            _directFramesInWindow = 0;
            _lastGfxState = -1;
            _lastDvcCount = 0;
            PartFrame.Source = null;
            PartFrame.Visibility = Visibility.Collapsed;
            PartPanel.Visibility = Visibility.Collapsed;
            PartViewbox.Visibility = Visibility.Collapsed;
            FramesRendered = 0;
            KeysForwarded = 0;
            ShowOverlay("未连接", progress: false);
        }

        /// <summary>断开会话并复位画面。幂等。</summary>
        public void Disconnect()
        {
            s_windowOcclusionChanged -= OnWindowOcclusionChanged;
            ReleaseWindowedKeys();
            if (_client is null)
            {
                return;
            }
            var oldClient = _client;
            var releasingMount = _mountLease.Retire(_surfaceMount);
            oldClient.StallPreview?.Invalidate(this);
            (oldClient.DirectBridge as DirectGpuBridge)?.RemovePreviewConsumer(_previewConsumerId);
            UnhookClient(oldClient);
            _renderer?.DetachDirtyClient(oldClient);
            oldClient.Dispose();
            _client = null;
            // 推进世代号：让已在飞的软渲染任务在下一个检查点自行退出
            System.Threading.Interlocked.Increment(ref _renderGeneration);
            // 交接/切页后本实例不再处于全屏挂起态；该标志原先从不复位，
            // 会像遮挡闸门一样跨重建残留，使新 renderer 永不呈现（2026-11-08）。
            _renderSuspended = false;
            _occlusionLogged = false;
            ReleaseAvc444Presenter(oldClient.DiagnosticChannelId, releasingMount, retired: true);
            ReleaseRenderer(releasingMount, retired: true);
            _initQueued = false;
            System.Threading.Interlocked.Exchange(ref _initQueueRejected, 0);
            _d3dFailed = false;
            _avc444Failed = false;
            _lastDirectOverlay = null;
            _renderPathLogged = false;
            _statsWindowStart = 0;
            System.Threading.Interlocked.Exchange(ref _frameArrivals, 0);
            System.Threading.Interlocked.Exchange(ref _maxArrivalGapMs, 0);
            _phaseStats.Reset();
            RetireSoftRenderState();
            _presentTimer?.Stop();
            _presentTimer = null;
            _pendingFirstFrame = false;
            _pendingFirstFrameTries = 0;
            _endingOverlayShown = false;
            _lastFrameArrivedTick = 0;
            _frameSeq = 0;
            _stallPaintSeq = 0;
            _presentedSeq = 0;
            _windowStartFrames = 0;
            _directFramesInWindow = 0;
            _lastGfxState = -1;
            _lastDvcCount = 0;
            PartFrame.Source = null;
            PartFrame.Visibility = Visibility.Collapsed;
            PartPanel.Visibility = Visibility.Collapsed;
            PartViewbox.Visibility = Visibility.Collapsed;
            FramesRendered = 0;
            KeysForwarded = 0;
            ShowOverlay("未连接", progress: false);
        }

        /// <summary>暂停本渲染器（全屏时页面内实例用），恢复用 ResumeRendering。</summary>
        public void SuspendRendering()
        {
            _renderSuspended = true;
            _renderer?.PauseDirectCadence();
            _client?.StallPreview?.Invalidate(this);
            PartFpsOverlay.Reset();
            SyncDirectPreviewConsumer();
        }

        public void ResumeRendering()
        {
            _renderSuspended = false;
            if (_client is not null) MarkPendingFirstFrame();
            SyncDirectPreviewConsumer();
        }

        private void OnWindowOcclusionChanged()
        {
            if (IsWindowOccluded) _client?.StallPreview?.Invalidate(this);
            SyncDirectPreviewConsumer();
        }

        private void SyncDirectPreviewConsumer()
        {
            if (_client?.DirectBridge is not DirectGpuBridge bridge) return;
            var active = !IsWindowOccluded && !_renderSuspended;
            var fpsCap = _layoutLocked ? 30 : 60;
            bridge.UpdatePreviewConsumer(_previewConsumerId, active, fpsCap);
        }

        private void RetireSoftRenderState()
        {
            var state = _softRenderState;
            _softRenderState = null;
            state?.Retire();
        }

        /// <summary>
        /// 标记「本实例还没呈现过画面」——节拍器会因此在没有新帧的情况下也主动抓一帧。
        /// 接管一条已经连上的会话（切页回来 / 全屏接管）时必须调，否则远端静止就永远黑着。
        /// </summary>
        private void MarkPendingFirstFrame()
        {
            _pendingFirstFrame = true;
            _pendingFirstFrameTries = 0;
            _endingOverlayShown = false;
            _surfaceCoordinator.SetFirstFrame(_surfaceMount, SurfaceFirstFrameState.Waiting);
        }

        /// <summary>
        /// 用给定帧尺寸建 D3D 渲染器并挂到面板上；已建好则直接返回 true。
        ///
        /// ⚠️ <b>必须在 UI 线程调用</b>（<see cref="RdpD3DRenderer.Initialize"/> 内部要 SetSwapChain 碰 XAML 面板）。
        /// ⚠️ <b>幂等</b>：OnFrameArrived 的排队体和呈现节拍器两条路都可能走到这里。
        /// </summary>
        private bool EnsureRendererOnUi(uint width, uint height)
        {
            if (_renderer is { Initialized: true })
            {
                return true;
            }

            if (_d3dFailed || Yomori.Services.RdpD3DRenderer.ShouldUseSoftware)
            {
                return false;
            }

            if (!_surfaceCoordinator.BeginTrackedGpuAllocation(_surfaceMount)) return false;
            _renderer = new RdpD3DRenderer(_client?.DiagnosticChannelId);
            var direct = _client?.DirectBridge as DirectGpuBridge;
            var preferredLuid = direct?.PreferredAdapterLuid ?? 0;
            if (_renderer.Initialize(PartPanel, width, height, preferredLuid != 0 ? preferredLuid : null,
                                     directOnly: direct is not null))
            {
                PartPanel.Visibility = Visibility.Visible;
                PartViewbox.Visibility = Visibility.Visible;
                PartFrame.Visibility = Visibility.Collapsed;
                _surfaceCoordinator.SetGpuResources(_surfaceMount, SurfaceGpuResourceState.Ready);
                DiagnosticLog?.Invoke($"[embed] D3D 渲染器初始化成功（{width}×{height}，adapter={_renderer.AdapterName}，luid=0x{_renderer.AdapterLuid:X16}）");
                LogRenderPathOnce("D3D11 / SwapChainPanel");
            }
            else
            {
                var err = _renderer.LastError ?? "未知错误";
                DiagnosticLog?.Invoke($"[embed] D3D11 初始化失败（{err}；未静默回退 SoftwareBitmap）");
                ReleaseRenderer(_surfaceMount);
                _d3dFailed = true;
                _surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount);
                _surfaceCoordinator.SetFallback(_surfaceMount, SurfaceFallbackState.Unavailable);
                PartFrame.Visibility = Visibility.Collapsed;
                PartPanel.Visibility = Visibility.Collapsed;
                PartViewbox.Visibility = Visibility.Collapsed;
                ShowOverlay($"D3D11 渲染器初始化失败：{err}\n未静默回退软渲染；如需软件渲染请在设置中手动切换。", progress: false);
            }

            // 面板 DIP 尺寸 = 帧尺寸；Viewbox(Uniform) 负责缩放与居中
            PartPanel.Width = width;
            PartPanel.Height = height;
            PartViewbox.Visibility = PartPanel.Visibility;
            // Connected 事件可能被错过（HookClient 晚于连接），这里补写尺寸 ——
            // 必须写，否则 UpdatePanelLayout / 坐标映射会一直拿到 0（M5 黑屏同源问题）。
            _remoteWidth = width;
            _remoteHeight = height;

            return _renderer is { Initialized: true };
        }

        private void ReleaseRenderer(SurfaceMountToken token, bool retired = false)
        {
            var renderer = _renderer;
            if (renderer is null) return;
            _renderer = null;
            if (!retired && _avc444Presenter == IntPtr.Zero)
                _surfaceCoordinator.SetGpuResources(token, SurfaceGpuResourceState.Releasing);
            var released = false;
            try
            {
                renderer.Dispose();
                released = renderer.ReleaseSucceeded;
            }
            catch (Exception error)
            {
                FailureLog.Write("rdp-view.dispose-renderer", error, token.ChannelId);
            }
            CompleteLocalGpuRelease(token, retired, released);
        }

        // The managed renderer and native AVC presenter may briefly coexist during handoff.
        // Their final local release must not be reported until both have been retired.
        private void CompleteLocalGpuRelease(SurfaceMountToken token, bool retired, bool released)
        {
            _gpuTeardownFailed |= !released;
            if (_renderer is not null || _avc444Presenter != IntPtr.Zero) return;
            if (retired)
                _mountLease.CompleteGpuRelease(token, !_gpuTeardownFailed);
            else
                _surfaceCoordinator.SetGpuResources(token, _gpuTeardownFailed
                    ? SurfaceGpuResourceState.ReleaseFailed : SurfaceGpuResourceState.Released);
        }

        private bool IsCurrentClient(RdpEmbeddedClient client, int generation) =>
            ReferenceEquals(_client, client) &&
            generation == System.Threading.Volatile.Read(ref _renderGeneration);

        private void CreateSoftRenderState()
        {
            RetireSoftRenderState();
            _softRenderState = new SoftRenderState(new SoftwareBitmapSource(), _client?.DiagnosticChannelId);
            PartFrame.Source = _softRenderState.Source;
        }

        /// <summary>启动 16ms 呈现节拍器（静默检测 + 兑底节流，见 OnPresentTick）。</summary>
        private void StartPresentTimer()
        {
            if (_presentTimer is not null)
            {
                return;
            }
            _presentTimer = _dispatcher?.CreateTimer();
            if (_presentTimer is null)
            {
                return;
            }
            // 8ms 轮询节拍（仅在 PublishedSeq / _frameSeq 变化时才 Present，空拍零拷贝），
            // 避免 16ms 定时与 60Hz（16.67ms）DWM VSync 产生拍频抖动。
            _presentTimer.Interval = TimeSpan.FromMilliseconds(8);
            _presentTimer.Tick += OnPresentTick;
            _presentTimer.Start();
        }

        /// <summary>当前绑定的客户端（全屏窗口接管同一会话时读取）。</summary>
        public RdpEmbeddedClient? CurrentClient => _client;

        /// <summary>注入鼠标事件（flags 取 YcnPtrFlags 常量）。</summary>
        public bool SendMouse(uint flags, ushort x, ushort y) => _client?.SendMouse(flags, x, y) ?? false;

        /// <summary>注入键盘事件。</summary>
        public bool SendKey(bool down, bool extended, ushort scancode)
            => _inputLocked || _layoutLocked ? false : (_client?.SendKey(down, extended, scancode) ?? false);

        internal string? InputDiagnosticChannelId => _client?.DiagnosticChannelId;

        /// <summary>
        /// 锁定 / 解锁本画面的输入转发。
        /// 锁定时鼠标穿透（指针事件不再转投远端）与键盘映射（含全屏钩子里的 SendKey）都停用，
        /// 但画面照常接收与渲染 —— 只是本机不再往里送输入。
        /// 事件用来让宿主刷新顶部条（锁定按钮的文案/图标）。
        /// </summary>
        public bool IsInputLocked
        {
            get => _inputLocked;
            set
            {
                if (_inputLocked == value)
                {
                    return;
                }

                _inputLocked = value;

                // 锁定瞬间把「按下的键」补一个释放，免得远端卡键（拖拽中的鼠标同理）
                if (value)
                {
                    RelativeMouseController.Instance.ExitIfChannel(_client?.DiagnosticChannelId, "画面输入已锁定，已自动退出相对鼠标模式");
                    ReleaseWindowedKeys();
                    ReleaseStuckButtons();
                }

                InputLockChanged?.Invoke(this, value);
                SyncDirectSuppressPolicy(value ? "用户锁定输入" : "用户解锁可操作");
            }
        }

        /// <summary>
        /// 布局级强制锁：多画面的缩略格恒为 true，主格恒为 false。
        ///
        /// <para><b>为什么不能复用 <see cref="IsInputLocked"/></b>：那个状态会写回
        /// <c>RdpChannel.InputLocked</c>（用户的持久化偏好），并驱动顶条的锁图标。
        /// 缩略格被布局强制锁住是「暂时的、由布局决定的」，绝不能污染用户的设置，
        /// 也不该让锁图标亮起来 —— 否则用户会以为是自己锁的，切回主画面后还留着。</para>
        ///
        /// <para>与手锁是**或**关系：两者任一为真都不送输入。</para>
        /// </summary>
        public bool IsLayoutInputLocked
        {
            get => _layoutLocked;
            set
            {
                if (_layoutLocked == value)
                {
                    return;
                }

                _layoutLocked = value;

                if (value)
                {
                    ReleaseWindowedKeys();
                    ReleaseStuckButtons();
                }

                SyncDirectSuppressPolicy(value ? "缩略格布局锁定" : "切回主画面可操作");
                SyncDirectPreviewConsumer();
            }
        }

        private void SyncDirectSuppressPolicy(string reason)
        {
            if (_client?.DirectBridge is not DirectGpuBridge bridge)
            {
                return;
            }
            bridge.SetSuppressAllowed(true, reason);
        }

        /// <summary>锁定状态变化（参数 = 新的锁定状态）。</summary>
        public event EventHandler<bool>? InputLockChanged;

        /// <summary>锁定前把可能卡住的按键 / 鼠标按钮释放掉，避免远端一直按着。</summary>
        internal void ReleaseStuckButtons()
        {
            var client = _client;
            if (client is null)
            {
                _leftDown = _rightDown = _middleDown = false;
                return;
            }

            var failed = 0;
            if (_leftDown && !client.SendMouse(YcnPointerFlags.Button1, 0, 0)) failed++;
            if (_rightDown && !client.SendMouse(YcnPointerFlags.Button2, 0, 0)) failed++;
            if (_middleDown && !client.SendMouse(YcnPointerFlags.Button3, 0, 0)) failed++;
            if (failed != 0) FailureLog.Write("rdp-input.release-pointer-incomplete", correlation: client.DiagnosticChannelId, observations: failed);
            _leftDown = _rightDown = _middleDown = false;
        }

        /// <summary>
        /// 释放本视图在窗口化模式下已记账的按键（仅键盘）。幂等，可在原会话仍绑定时调用。
        /// 只向记账时的连接实例和会话补发松开；已断线或代际已变化时仅清理本地状态。
        /// 鼠标按钮由独立的 ReleaseStuckButtons 负责，不随键盘释放一起发出。
        /// </summary>
        internal void ReleaseWindowedKeys()
        {
            if (_windowedKeysHeld.Count == 0)
            {
                return;
            }

            var client = _client;
            var failed = 0;
            foreach (var key in _windowedKeysHeld.Keys)
            {
                if (client is null
                    || !ReferenceEquals(key.Client, client)
                    || key.Session != client.Session
                    || client.State != RdpClientState.Connected)
                {
                    continue;
                }

                try
                {
                    if (!client.SendKey(false, key.Extended, key.ScanCode))
                    {
                        failed++;
                    }
                }
                catch (Exception error)
                {
                    failed++;
                    FailureLog.Write("rdp-input.release-windowed-key", error, client.DiagnosticChannelId);
                }
            }

            _windowedKeysHeld.Clear();
            if (failed != 0)
            {
                FailureLog.Write("rdp-input.release-windowed-key-incomplete",
                    correlation: client?.DiagnosticChannelId, observations: failed);
            }
        }

        private static bool IsWindowedWinKey(Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e, ushort sc, bool ext)
        {
            if ((sc == 0x5B || sc == 0x5C) && ext)
            {
                return true;
            }
            var vk = (ulong)e.Key;
            return vk == 0x5B || vk == 0x5C;
        }

        private readonly SurfaceFrameSubscription _frames = new();

        private void HookClient(RdpEmbeddedClient client)
        {
            client.Connected += OnClientConnected;
            _frames.Bind(client, () => client.FrameArrived += OnFrameArrived, () => client.FrameArrived -= OnFrameArrived);
            client.DesktopResized += OnDesktopResized;
            client.Disconnected += OnClientDisconnected;
        }

        private void UnhookClient(RdpEmbeddedClient client)
        {
            client.Connected -= OnClientConnected;
            _frames.Release(client);
            client.DesktopResized -= OnDesktopResized;
            client.Disconnected -= OnClientDisconnected;
        }

        private void OnClientConnected(object? sender, (int Session, uint Width, uint Height) e)
        {
            if (sender is not RdpEmbeddedClient client || !ReferenceEquals(_client, client))
            {
                return;
            }

            var generation = System.Threading.Volatile.Read(ref _renderGeneration);
            // 锁状态必须在**任何按键之前**同步过去：小键盘与方向键共用扫描码，
            // 差异全靠服务器侧 NumLock（见 KeyboardToggleState 注释）。
            // 事件在原生线程触发，同步是线程安全的入队操作，直接调即可。
            client.SyncKeyboardState();
            // 🔑 尺寸写入与其他 D3D 操作一样排到 UI 线程，与 OnDesktopResized /
            // OnFrameArrived 的写点收口到同一线程 —— 三处曾各写各的，双线程可见性不一致
            // 时 Present 会拿旧尺寸比对帧尺寸，误判成「需要重建交换链」。
            var enqueued = _dispatcher?.TryEnqueue(() =>
            {
                if (!IsCurrentClient(client, generation))
                {
                    return;
                }

                _surfaceCoordinator.SetCapture(_surfaceMount, SurfaceCaptureState.Active);
                _remoteWidth = e.Width;
                _remoteHeight = e.Height;
                if (client.DirectBridge is DirectGpuBridge)
                {
                    _lastDirectOverlay = null;
                }
                else
                {
                    ShowOverlay($"已连接 {e.Width}×{e.Height}", progress: false, hide: true);
                }
            });
            if (enqueued != true && IsCurrentClient(client, generation))
                FailureLog.Write("rdp-renderer.enqueue-connected", correlation: client.DiagnosticChannelId, code: client.Session);
        }

        private void OnDesktopResized(object? sender, (int Session, uint Width, uint Height) e)
        {
            if (sender is not RdpEmbeddedClient client || !ReferenceEquals(_client, client))
            {
                return;
            }

            var generation = System.Threading.Volatile.Read(ref _renderGeneration);
            // 🔑 远端分辨率**只在 UI 线程改**。本回调由原生帧线程触发，
            // 而 D3D 设备的其余全部操作（Initialize / Present / 回退时Dispose）都在 UI 线程
            // —— 一个隐式「单线程独占」的资源曾被这里从第二个线程戳了一下，
            // 于是 ResizeBuffers 与 Present/CopyResource 撞在一起（偶发，表现为整个窗口假死）。
            // 原代码把 _remoteWidth/_remoteHeight 也在原生线程直接写，双线程同时改同一组尺寸，
            // 正好让 Present 里的尺寸不一致分支（自己也会 ResizeRemote）与这里互相踩。
            var enqueued = _dispatcher?.TryEnqueue(() =>
            {
                if (!IsCurrentClient(client, generation))
                {
                    return;
                }

                _remoteWidth = e.Width;
                _remoteHeight = e.Height;
                client.StallPreview?.Invalidate(this);
                _renderer?.ResizeRemote(e.Width, e.Height);
                UpdatePanelLayout();
            });
            if (enqueued != true && IsCurrentClient(client, generation))
                FailureLog.Write("rdp-renderer.enqueue-resize", correlation: client.DiagnosticChannelId, code: client.Session);
        }

        private void OnFrameArrived(object? sender, RdpFrameEventArgs e)
        {
            if (_renderSuspended)
            {
                return; // 全屏期间页面内渲染器挂起，全屏窗口的渲染器接管
            }

            if (sender is not RdpEmbeddedClient client || !ReferenceEquals(_client, client))
            {
                return;
            }
            var generation = System.Threading.Volatile.Read(ref _renderGeneration);

            // 服务器按条带逐步重绘，条带中途快照会撕裂（M5 实测）：这里只记录到达时间，
            // 实际取帧交给呈现节拍器（16ms tick）：等 end_paint 静默 ≥8ms（一轮画完）
            // 或兜底节流 60ms（持续动画 16fps，撕裂均匀化）再抓帧呈现
            var arrival = Environment.TickCount64;
            var prevArrival = System.Threading.Volatile.Read(ref _lastFrameArrivedTick);
            if (prevArrival != 0)
            {
                var gap = arrival - prevArrival;
                if (gap > System.Threading.Interlocked.Read(ref _maxArrivalGapMs))
                {
                    System.Threading.Interlocked.Exchange(ref _maxArrivalGapMs, gap);
                }
            }
            System.Threading.Interlocked.Increment(ref _frameArrivals);
            System.Threading.Volatile.Write(ref _lastFrameArrivedTick, arrival);
            // 用序号而不是 bool：bool 的「读-清」之间有竞争窗口，会丢掉正好落在那里的帧
            // （实测：服务器 37 帧/秒 → 呈现只有 31 帧/秒，就是被这个窗口吃掉的）
            var sequence = System.Threading.Interlocked.Increment(ref _frameSeq);
            if (client.StallPreview is not null && e.Session == client.Session)
                System.Threading.Volatile.Write(ref _stallPaintSeq, sequence);

            // 🔑 远端尺寸只在 UI 线程写（本回调与 OnDesktopResized 都排到 dispatcher 上），
            // 原生线程**只读不写**。原代码在这里直接赋值，等于两个线程同时写同一组字段，
            // 而 Present 要拿它跟帧尺寸比对后决定是否重建交换链 —— 读到撕裂值就会误判。

            // 惰性初始化 D3D（用事件参数里的尺寸，无需 memcpy）；失败后在本实例覆盖层显式报错。
            // 注意：panel 尺寸直接用帧尺寸 —— VM 路径下 Connected 事件可能在挂钩前
            // 已错过（_remoteWidth 为 0），不能依赖它（M5 黑屏根因）
            if (_renderer is null && !_initQueued && !_d3dFailed && !client.Avc444DirectRequested
                && !RdpD3DRenderer.ShouldUseSoftware)
            {
                _initQueued = true;
                if (!IsCurrentClient(client, generation))
                {
                    _initQueued = false;
                    return;
                }

                var initW = e.Width;
                var initH = e.Height;
                var enqueued = _dispatcher?.TryEnqueue(() =>
                {
                    if (!IsCurrentClient(client, generation))
                    {
                        return;
                    }

                    EnsureRendererOnUi(initW, initH);
                });
                if (enqueued != true)
                {
                    //排队失败（无dispatcher / 页面已卸载）：必须复位，否则再也不会有初始化，
                    // 且下面那个补写分支会误以为「已排队」而只写尺寸、不建渲染器。
                    if (IsCurrentClient(client, generation))
                    {
                        if (System.Threading.Interlocked.Exchange(ref _initQueueRejected, 1) == 0)
                            FailureLog.Write("rdp-renderer.enqueue-initialize", correlation: client.DiagnosticChannelId, code: client.Session);
                        _initQueued = false;
                        _remoteWidth = e.Width;
                        _remoteHeight = e.Height;
                    }
                }
                else if (System.Threading.Interlocked.Exchange(ref _initQueueRejected, 0) != 0)
                {
                    FailureLog.Write("rdp-renderer.enqueue-initialize-recovered", correlation: client.DiagnosticChannelId,
                        code: client.Session, level: FailureLog.Level.Info);
                }
            }
            else if (_remoteWidth == 0 || _remoteHeight == 0)
            {
                // ⚠️ 走软渲染（--embed-nod3d）或渲染器已存在但尺寸还没落地时，
                // 上面的初始化分支不会执行，尺寸就永远停在 0 —— UpdatePanelLayout 会直接 return，
                // 坐标映射也会拿到 0 视口。
                // 🔑 本方法由**原生帧线程**触发，所以必须排到 UI 线程写 —— 直接赋值正是我们
                // 刚修掉的那个竞态（原生线程与 UI 线程双写尺寸，Present 读到撕裂值会误判成
                // 「帧尺寸变了」而重建交换链）。判据也放进UI 线程里读，保证读写同线程。
                _dispatcher?.TryEnqueue(() =>
                {
                    if (!IsCurrentClient(client, generation))
                    {
                        return;
                    }

                    if (_remoteWidth == 0 || _remoteHeight == 0)
                    {
                        _remoteWidth = e.Width;
                        _remoteHeight = e.Height;
                    }
                });
            }

            if (_renderer is { Initialized: true })
            {
                return; // D3D 路线：呈现交给节拍器（OnPresentTick）
            }

            if (!_d3dFailed && !Yomori.Services.RdpD3DRenderer.ShouldUseSoftware)
            {
                return; // 初始化排队中：下一拍就有了
            }

            // 软渲染回退路线也**不在这里直接渲染** —— 同样交给呈现节拍器节流。
            // （原先这里每帧 TryEnqueue 直渲，等于撕裂修复在回退路线上完全没生效。）
            // 本方法只负责记 _lastFrameArrivedTick，抓帧时机由 OnPresentTick 决定。
        }

        /// <summary>
        /// 呈现节拍器 tick：**固定 60Hz 节拍**（16ms 定时器）。
        ///
        /// 只在「两拍之间收到过新帧」时抓帧呈现（_frameDirty），故实际呈现帧率 =
        /// min(60, 服务器推帧率)；静止画面不重复 Present（重复送同一帧没有意义）。
        ///
        /// 早先那套「等 end_paint 静默 ≥8ms 才算一轮画完」的启发式已删除：服务器持续推帧时
        /// 它永远不成立，只会退化成「每 60ms 兜底抓一次」—— 那正是最后那点撕裂的来源之一。
        /// 「抓到的必然是完整帧」现在由原生侧保证：托管回退走 ycn_rdp_copy_frame，
        /// D3D 直填走 ycn_rdp_copy_frame_strided，二者都在 g_lock 内拷贝稳定快照；
        /// 直填路线还省掉了每帧一个托管 byte[] 中间缓冲。
        /// </summary>
        private void OnPresentTick(object? sender, object e)
        {
            // 闸门翻转只记一行诊断：这次故障最难查的就是「静默黑屏」——
            // 帧与解码都在跑、日志里却没有任何线索（2026-11-08）。
            long directTick = System.Diagnostics.Stopwatch.GetTimestamp();
            var occluded = IsWindowOccluded;
            if (occluded && !_occlusionLogged) _renderer?.PauseDirectCadence();
            if (occluded != _occlusionLogged)
            {
                _occlusionLogged = occluded;
                DiagnosticLog?.Invoke(occluded
                    ? "[embed] 已暂停：窗口隐藏闸门生效，呈现与解码一并停止（服务端仍在推帧，带宽不变）"
                    : "[embed] 已恢复：窗口隐藏闸门解除，恢复解码并请求一次全帧刷新");
                SyncDirectSuppressPolicy(occluded ? "主控窗口隐藏" : "主控窗口恢复");
            }

            if (_renderSuspended)
            {
                return;
            }

            // 窗口看不见时不做任何抓帧/上传/Present：会话与解码照常跑，只是不往屏幕上画。
            // 恢复后必须补一帧 —— 远端桌面可能自始至终没变化，拿不到新的 FrameArrived。
            if (occluded)
            {
                _resumeNeedsFirstFrame = true;
                _client?.StallPreview?.Invalidate(this);
                PartFpsOverlay.Reset();
                return;
            }
            if (_resumeNeedsFirstFrame)
            {
                _resumeNeedsFirstFrame = false;
                MarkPendingFirstFrame();
            }

            // 还没上屏（刚 Attach、布局尚未完成）：交换链和软件位图都要往可视树上挂，
            // 这时候抓帧只会白抓 —— 让 _pendingFirstFrame 留着，下一拍再来。
            if (!IsLoaded)
            {
                return;
            }
            var now = Environment.TickCount64;
            EmitFrameRhythmStats(now);

            var client = _client;
            if (client is null)
            {
                return;
            }

            var stall = client.StallPreview;
            // Complete optional reads before the presenter can retire a shared texture slot.
            stall?.CollectGpu(this);
            UpdateFpsOverlay(now, client);

            // 跨会话共享显存直传（direct_gpu）：严格纯 GPU Composition Swapchain 直呈，
            // 启动中显示明确状态，失败/超时直接在覆盖层报错，绝不静默回退到底层 RDP 渲染。
            if (client.DirectBridge is DirectGpuBridge gpuBridge)
            {
                if (client.State is RdpClientState.Disconnected or RdpClientState.Failed)
                {
                    _surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount);
                    return;
                }
                if (RdpD3DRenderer.ShouldUseSoftware)
                {
                    gpuBridge.NotifySoftwareRenderBlocked();
                    _surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount);
                    const string msg = "显存直传不支持软件渲染，请在「设置 → 连接 → 内嵌解码 → 画面渲染」中切回 D3D11 硬件加速（未静默回退 RDP）。";
                    if (!string.Equals(_lastDirectOverlay, msg, StringComparison.Ordinal))
                    {
                        _lastDirectOverlay = msg;
                        ShowOverlay(msg, progress: false);
                    }
                    return;
                }

                if (_renderer is null && !_d3dFailed && gpuBridge.Width > 0 && gpuBridge.Height > 0)
                {
                    EnsureRendererOnUi(gpuBridge.Width, gpuBridge.Height);
                }

                if (_d3dFailed || _renderer is not { Initialized: true } activeRenderer)
                {
                    return;
                }

                activeRenderer.NoteDirectTick(directTick, gpuBridge, _layoutLocked ? 30 : 60, DiagnosticLog);
                var gpuOutcome = gpuBridge.Tick(activeRenderer, out var gpuPresented, stall, this);
                if (gpuOutcome == DirectTickOutcome.Fatal)
                {
                    stall?.Invalidate(this);
                    _surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount);
                    _surfaceCoordinator.SetFallback(_surfaceMount, SurfaceFallbackState.Unavailable);
                    var msg = $"显存直传失败：{gpuBridge.FatalError ?? "未知错误"}\n（已禁用静默回退 RDP）";
                    if (!string.Equals(_lastDirectOverlay, msg, StringComparison.Ordinal))
                    {
                        _lastDirectOverlay = msg;
                        ShowOverlay(msg, progress: false);
                    }
                    return;
                }
                if (gpuOutcome == DirectTickOutcome.Starting)
                {
                    stall?.Invalidate(this);
                    var msg = gpuBridge.StatusMessage;
                    if (!string.Equals(_lastDirectOverlay, msg, StringComparison.Ordinal))
                    {
                        _lastDirectOverlay = msg;
                        ShowOverlay(msg, progress: true);
                    }
                    return;
                }
                if (gpuOutcome == DirectTickOutcome.KeepLastFrame)
                {
                    return;
                }
                if (gpuPresented && gpuOutcome == DirectTickOutcome.NewDirectFrame)
                {
                    if (_lastDirectOverlay is not null)
                    {
                        _lastDirectOverlay = null;
                        ShowOverlay(string.Empty, progress: false, hide: true);
                    }
                    LogRenderPathOnce("跨会话共享显存直传（WGC → Composition Swapchain）");
                    _pendingFirstFrame = false;
                    _surfaceCoordinator.CommitPresent(_surfaceMount, SurfacePresentationMode.DirectGpu,
                        gpuBridge.LastPresentedSequence);
                    FramesRendered++;
                    _directFramesInWindow++;
                    ClearEndingOverlay();
                    return;
                }
                return;
            }

            if (_d3dFailed || _avc444Failed)
            {
                return;
            }

            var seq = System.Threading.Volatile.Read(ref _frameSeq);

            // 「还没呈现过第一帧」时不受 _frameSeq 约束：远端静止的桌面永远不会触发
            // FrameArrived（原生只在 end_paint 回调），光等新帧就是永久黑屏。
            // 原生缓存里始终有最后一帧，抓它即可。
            if (seq == _presentedSeq && !_pendingFirstFrame)
            {
                return; // 还没有新帧：保留最后一帧即可
            }

            // 只计「真正开始取帧之后」的同步工作：EmitFrameRhythmStats 每 5 秒一次，
            // 不属于逐帧渲染成本。tick 计时用于区分 UI 线程忙与等待 SetBitmapAsync。
            var tickStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                if (client.Avc444DirectRequested && PresentAvc444(client, seq))
                {
                    return;
                }

                if (!RdpD3DRenderer.ShouldUseSoftware)
                {
                    if (!client.SupportsDirtyFrameCopy)
                    {
                        _d3dFailed = true;
                        _surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount);
                        FailureLog.Write("rdp-renderer.dirty-api-unavailable", correlation: client.DiagnosticChannelId, code: client.Session);
                        DiagnosticLog?.Invoke("[embed] 原生桥接缺少 D3D 脏矩形导出（未静默回退托管整帧拷贝）");
                        ShowOverlay("原生桥接 ycn_rdp.dll 缺少 D3D 脏矩形导出（版本不匹配，未静默降级）。", progress: false);
                        return;
                    }

                    if (_renderer is not { Initialized: true })
                    {
                        if (!client.TryGetFrameInfo(out var initW, out var initH, out _)) { MarkFrameUnavailable(); return; }
                        if (!EnsureRendererOnUi(initW, initH)) { return; }
                    }

                    if (_renderer is { Initialized: true } dirtyRenderer)
                    {
                        if (!dirtyRenderer.AttachDirtyClient(client))
                        {
                            _d3dFailed = true;
                            _surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount);
                            DiagnosticLog?.Invoke("[embed] 挂接 D3D 脏矩形客户端失败（未静默回退）");
                            ShowOverlay("挂接 D3D 脏矩形渲染客户端失败（未静默降级）。", progress: false);
                            return;
                        }

                        var dirtyStart = System.Diagnostics.Stopwatch.GetTimestamp();
                        stall?.Bind(this, PreviewStallRoute.Dirty, System.Threading.Volatile.Read(ref _renderGeneration));
                        var stallSource = stall?.FreshPaintSource(seq == System.Threading.Volatile.Read(ref _stallPaintSeq) ? seq : _presentedSeq, _presentedSeq,
                            System.Threading.Volatile.Read(ref _lastFrameArrivedTick)) ?? 0;
                        var dirtyResult = dirtyRenderer.TryPresentDirty(
                            client, out var dw, out var dh, out var ds, out var dirtyCopyTicks, out var dirtyPresentTicks,
                            stall, stallSource);
                        if (dirtyResult == RdpDirtyPresentResult.Presented)
                        {
                            _phaseStats.RecordGrab(dirtyCopyTicks, dw, dh, ds);
                            _phaseStats.RecordD3D(dirtyPresentTicks, dw, dh, ds, uploaded: true);
                            _presentedSeq = seq;
                            _pendingFirstFrame = false;
                            _surfaceCoordinator.CommitPresent(_surfaceMount, SurfacePresentationMode.EmbeddedD3D, seq);
                            FramesRendered++;
                            ClearEndingOverlay();
                            return;
                        }
                        if (dirtyResult == RdpDirtyPresentResult.NoFrame)
                        {
                            MarkFrameUnavailable();
                            return;
                        }

                        _phaseStats.RecordD3D(
                            System.Diagnostics.Stopwatch.GetTimestamp() - dirtyStart,
                            dw, dh, ds, uploaded: false);
                        var err = dirtyRenderer.LastError ?? "未知错误";
                        DiagnosticLog?.Invoke($"[embed] D3D 脏矩形渲染失败（未静默回退整帧拷贝或软渲染）：{err}");
                        dirtyRenderer.DetachDirtyClient(client);
                        ReleaseRenderer(_surfaceMount);
                        _d3dFailed = true;
                        _surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount);
                        ShowOverlay($"D3D11 渲染失败：{err}\n未静默回退软渲染。", progress: false);
                        return;
                    }
                    return;
                }

                // 以下仅在用户显式选择软件渲染（render_backend=software / --embed-nod3d）时执行。
                if (_softRenderState is { IsRendering: true })
                {
                    return;
                }

                var grabStart = System.Diagnostics.Stopwatch.GetTimestamp();
                var copied = client.TryCopyFrame(out var mw, out var mh, out var mstride, out var pixels);
                var grabTicks = System.Diagnostics.Stopwatch.GetTimestamp() - grabStart;
                if (!copied)
                {
                    MarkFrameUnavailable();
                    return;
                }

                _phaseStats.RecordGrab(grabTicks, mw, mh, mstride);

                if (_softRenderState is { IsRetired: false } state && state.TryBeginRender())
                {
                    LogRenderPathOnce("SoftwareBitmap（显式软件渲染）");
                    stall?.Bind(this, PreviewStallRoute.Software, _renderGeneration);
                    var stallSource = stall?.FreshPaintSource(seq == System.Threading.Volatile.Read(ref _stallPaintSeq) ? seq : _presentedSeq, _presentedSeq,
                        System.Threading.Volatile.Read(ref _lastFrameArrivedTick)) ?? 0;
                    if (!BeginSoftRender(state, _surfaceMount, _renderGeneration, seq, pixels, mw, mh, mstride, stall, stallSource))
                    {
                        MarkFrameUnavailable();
                    }
                }
            }
            finally
            {
                _phaseStats.RecordTick(System.Diagnostics.Stopwatch.GetTimestamp() - tickStart);
            }
        }

        private bool PresentAvc444(RdpEmbeddedClient client, int seq)
        {
            if (RdpD3DRenderer.ShouldUseSoftware)
            {
                client.DisableAvc444Direct();
                return false;
            }

            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var stall = client.StallPreview;
            var ticket = 0L;
            var nativeSampleTick = 0L;
            IntPtr chain;
            uint width, height;
            int result;
            var previousPresenter = _avc444Presenter;
            if (stall is not null && client.Avc444DirectActive)
            {
                stall.Bind(this, PreviewStallRoute.Avc444, _renderGeneration);
                ticket = stall.Ticket;
            }
            if (ticket != 0)
            {
                var buffer = _avc444StallBuffer ??= new byte[PreviewStallDetector.Side * PreviewStallDetector.Side];
                result = client.PresentAvc444WithSample(ref _avc444Presenter, out chain, out width, out height,
                    ticket, stall!.NativeRequestAfter, buffer, out nativeSampleTick);
            }
            else result = client.PresentAvc444(ref _avc444Presenter, out chain, out width, out height);
            if (_avc444Presenter != IntPtr.Zero && _avc444Presenter != previousPresenter && _renderer is null)
            {
                // Native creation/replacement may have happened even if Present returned busy/error.
                if (!_surfaceCoordinator.BeginTrackedGpuAllocation(_surfaceMount))
                {
                    ReleaseAvc444Presenter();
                    return true;
                }
            }
            if (result == 0)
            {
                var wasDirect = _avc444SwapChain != IntPtr.Zero;
                ReleaseAvc444Presenter();
                if (wasDirect)
                {
                    _avc444Failed = true;
                    _surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount);
                    FailureLog.Write("rdp-renderer.avc444-direct-interrupted", correlation: client.DiagnosticChannelId, code: client.Session);
                    DiagnosticLog?.Invoke("[embed] AVC444 GPU 直显已中断（未静默降级 GDI）");
                    ShowOverlay("AVC444 GPU 直显已中断（未静默降级 GDI）。", progress: false);
                    return true;
                }
                return false;
            }
            if (result == 2)
            {
                return true;
            }
            if (result < 0)
            {
                _avc444Failed = true;
                _surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount);
                FailureLog.Write("rdp-renderer.avc444-present-native", correlation: client.DiagnosticChannelId, code: result);
                var detail = RdpEmbeddedClient.GetLastError(client.Session);
                ReleaseAvc444Presenter();
                DiagnosticLog?.Invoke($"[embed] AVC444 GPU 直显呈现失败（session={client.Session}，rc={result}）：{detail}");
                ShowOverlay($"AVC444 GPU 直显呈现失败（rc={result}，未静默降级 GDI）。", progress: false);
                return true;
            }

            if (chain != _avc444SwapChain)
            {
                _renderer?.DetachDirtyClient(client);
                ReleaseRenderer(_surfaceMount);
                try
                {
                    _avc444PanelBindingAttempted = true;
                    RdpD3DRenderer.SetPanelSwapChain(PartPanel, chain);
                    _avc444SwapChain = chain;
                    _surfaceCoordinator.SetGpuResources(_surfaceMount, SurfaceGpuResourceState.Ready);
                }
                catch (Exception ex)
                {
                    _avc444Failed = true;
                    _surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount);
                    FailureLog.Write("rdp-renderer.avc444-bind-swap-chain", ex, client.DiagnosticChannelId);
                    DiagnosticLog?.Invoke($"[embed] AVC444 直显交换链绑定失败（0x{ex.HResult:X8}，未静默降级 GDI）");
                    client.DisableAvc444Direct();
                    ReleaseAvc444Presenter();
                    ShowOverlay($"AVC444 GPU 直显交换链绑定失败（0x{ex.HResult:X8}）。", progress: false);
                    return true;
                }

                RetireSoftRenderState();
                _remoteWidth = width;
                _remoteHeight = height;
                PartPanel.Visibility = Visibility.Visible;
                PartFrame.Visibility = Visibility.Collapsed;
                UpdatePanelLayout();
                DiagnosticLog?.Invoke($"[embed] AVC444 / D3D11VA 直显（{width}×{height}）");
            }

            if (nativeSampleTick > 0 && _avc444StallBuffer is { } pixels && IsLoaded && !_renderSuspended && !IsWindowOccluded)
                stall?.DeliverNative(ticket, nativeSampleTick, (int)width, (int)height, (byte[])pixels.Clone());
            _phaseStats.RecordD3D(System.Diagnostics.Stopwatch.GetTimestamp() - start,
                width, height, width * 4, uploaded: false);
            _presentedSeq = seq;
            _pendingFirstFrame = false;
            _surfaceCoordinator.CommitPresent(_surfaceMount, SurfacePresentationMode.Avc444Direct, seq);
            FramesRendered++;
            ClearEndingOverlay();
            return true;
        }

        private void ReleaseAvc444Presenter(string? channelId = null, SurfaceMountToken token = default,
            bool retired = false)
        {
            if (_avc444Presenter == IntPtr.Zero)
            {
                return;
            }

            channelId ??= _client?.DiagnosticChannelId;
            if (token.IsEmpty) token = _surfaceMount;
            if (!retired && _renderer is null)
                _surfaceCoordinator.SetGpuResources(token, SurfaceGpuResourceState.Releasing);
            var released = true;
            _client?.StallPreview?.Invalidate(this);
            _avc444StallBuffer = null;
            try
            {
                if (_avc444PanelBindingAttempted || _avc444SwapChain != IntPtr.Zero)
                {
                    RdpD3DRenderer.SetPanelSwapChain(PartPanel, IntPtr.Zero);
                }
            }
            catch (Exception ex)
            {
                released = false;
                FailureLog.Write("rdp-renderer.avc444-unbind-swap-chain", ex, channelId);
                DiagnosticLog?.Invoke($"[embed] AVC444 直显交换链解绑失败（0x{ex.HResult:X8}）");
            }
            finally
            {
                _avc444PanelBindingAttempted = false;
                _avc444SwapChain = IntPtr.Zero;
                var presenter = _avc444Presenter;
                _avc444Presenter = IntPtr.Zero;
                try { RdpNativeInterop.ycn_rdp_avc444_release_v1(presenter); }
                catch (Exception ex)
                {
                    released = false;
                    FailureLog.Write("rdp-renderer.avc444-release-presenter", ex, channelId);
                }
                // The void native API proves only that local presenter teardown returned.
                CompleteLocalGpuRelease(token, retired, released);
            }
        }

        /// <summary>
        /// 本拍没有可呈现的帧。绝不能推进 <see cref="_presentedSeq"/>：会话还在 CONNECTING /
        /// 尺寸切换瞬间抓帧会失败，一旦推进就再也等不到这一帧了（切页回来黑屏的一半原因）。
        /// 仅首帧等待有尝试上限，避免会话已断时无限空转。
        /// </summary>
        private void MarkFrameUnavailable()
        {
            if (!_pendingFirstFrame || ++_pendingFirstFrameTries <= PendingFirstFrameMaxTries)
            {
                return;
            }

            _pendingFirstFrame = false;
            _surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount);

            // 10 秒都取不到「最后一帧」：原生侧已经没有可用的画面缓冲了
            // （会话被注销 / teardown 卡住时 s->frame 已释放，grab 恒失败）。
            //
            // 这时只把 _pendingFirstFrame 关掉，控件就是一片纯灰底 ——
            // 用户分不出「画面卡住」和「会话已经没了」（2026-11-03 实测：切页回来一直灰屏）。
            // 宁可显式说一句，也不要留一块让人猜的灰。
            if (!_endingOverlayShown)
            {
                _endingOverlayShown = true;
                // 分两种话说：连上过再取不到帧 = 画面结束了；压根没连上 = 连接没建立起来。
                // 混成一句会把"目标账户还没登录"报成"画面已结束"，那是误导。
                var connected = _client?.State == Yomori.Models.RdpClientState.Connected;
                FailureLog.Write("rdp-renderer.first-frame-retry-exhausted", correlation: _client?.DiagnosticChannelId,
                    code: _client?.Session, observations: _pendingFirstFrameTries);
                ShowOverlay(
                    connected
                        ? "画面已结束：连接已失效，请重新连接这条通道。"
                        : "连接未完成：没有收到任何画面，请确认目标账户已登录后重试。",
                    progress: false);
                DiagnosticLog?.Invoke($"[embed] 首帧重试耗尽（connected={connected}）：显示无画面提示");
            }
        }

        /// <summary>
        /// 又能取到帧了 → 撤掉「画面已结束」覆盖层。
        /// 只在它确实挂着时动 DOM（避免每帧都去写一次覆盖层属性）。
        /// </summary>
        private void ClearEndingOverlay()
        {
            if (!_endingOverlayShown)
            {
                return;
            }

            _endingOverlayShown = false;
            FailureLog.Write("rdp-renderer.frame-recovered", correlation: _client?.DiagnosticChannelId,
                code: _client?.Session, level: FailureLog.Level.Info);
            ShowOverlay(string.Empty, progress: false, hide: true);
        }

        /// <summary>把当前实际渲染路径写一次日志（撕裂排查的第一手依据）。</summary>
        private void LogRenderPathOnce(string path)
        {
            if (_renderPathLogged)
            {
                return;
            }
            _renderPathLogged = true;
            DiagnosticLog?.Invoke($"[embed] 当前渲染路径：{path}");
        }

        /// <summary>
        /// 每 5 秒把「帧到达节奏 / 实际呈现帧率」写一行日志（撕裂与帧率定位用）。
        ///
        /// 判读方式：条带（legacy bitmap）路径下服务器把一次桌面更新拆成大量碎帧，
        /// 到达频率会远高于画面帧率、且间隔参差；走 GFX 全帧管线时每次 end_paint
        /// 就是完整一帧，到达频率贴近真实画面帧率、间隔整齐。
        /// 「呈现」一栏是节拍器真正 Present 出去的帧率，上限就是节拍器频率（16ms ≈ 60Hz）。
        /// </summary>
        private void EmitFrameRhythmStats(long now)
        {
            if (_statsWindowStart == 0)
            {
                _statsWindowStart = now;
                _windowStartFrames = (long)FramesRendered;
                return;
            }
            var elapsed = now - _statsWindowStart;
            if (elapsed < 5000)
            {
                return;
            }
            var arrivals = System.Threading.Interlocked.Read(ref _frameArrivals);
            var maxGap = System.Threading.Interlocked.Read(ref _maxArrivalGapMs);
            System.Threading.Interlocked.Exchange(ref _frameArrivals, 0);
            System.Threading.Interlocked.Exchange(ref _maxArrivalGapMs, 0);
            _statsWindowStart = now;

            var directFps = _directFramesInWindow * 1000.0 / elapsed;
            _directFramesInWindow = 0;
            var presented = (long)FramesRendered - _windowStartFrames;
            _windowStartFrames = (long)FramesRendered;

            var diagClient = _client;
            if (diagClient is { } gfxClient)
            {
                var st = gfxClient.GfxState(out var dvc);
                if (st != _lastGfxState || dvc != _lastDvcCount)
                {
                    _lastGfxState = st;
                    _lastDvcCount = dvc;
                    var desc = st switch
                    {
                        0 => "未请求图形管线",
                        1 => "已订阅通道事件，但一条动态通道都没连上 —— 服务器没给 GFX",
                        2 => "GFX 通道已接入 GDI（全帧模式）",
                        3 => "动态通道连上了，但没有 GFX 那条（通道名不匹配）",
                        4 => "GFX 通道已连上，但 gdi_graphics_pipeline_init 失败（看 gfx_init / codecs_null）",
                        _ => "会话未知",
                    };
                    DiagnosticLog?.Invoke(
                        $"[embed] GFX 管线状态：{st}（{desc}）｜{gfxClient.Diag()}");
                }
            }

            var decodeStatus = diagClient?.DecodeStatus() ?? "decode_backend=unknown";
            var nativeDiag = diagClient?.Diag() ?? "native_diag=unavailable";
            DiagnosticLog?.Invoke(
                $"[embed] 帧到达节奏：{arrivals} 次 / {elapsed / 1000.0:F0}s" +
                $"（≈{arrivals * 1000.0 / elapsed:F1} 次/秒，最大间隔 {maxGap} ms）｜" +
                $"呈现 ≈{presented * 1000.0 / elapsed:F1} 帧/秒｜GPU 直呈提交 ≈{directFps:F1} 帧/秒｜{decodeStatus}｜{nativeDiag}");

            // 分阶段聚合：只在 5 秒窗口边界取一次快照；热路径只累加 long，不逐帧打日志/分配。
            // 抓帧=TryCopyFrame（原生抓帧+整帧拷贝）；D3D=Map/Unmap+CopyResource+Present；
            // 软提交=CopyFromBuffer+SetBitmapAsync 发起；软等待=SetBitmapAsync 完成等待；
            // tick=OnPresentTick 同步工作总时长。这样能区分 UI 忙、复制与等待。
            var phase = _phaseStats.TakeSnapshot(elapsed);
            var dirtyPathSummary = diagClient?.DirtyPathSnapshot().ToLogString() ?? "unavailable";
            var resolution = phase.Width == 0 || phase.Height == 0
                ? "分辨率未知"
                : $"分辨率 {phase.Width}×{phase.Height} stride {phase.Stride}";
            var resolutionChanges = phase.ResolutionChanges > 0
                ? $"，本窗变化 {phase.ResolutionChanges} 次"
                : string.Empty;
            DiagnosticLog?.Invoke(
                $"[embed] 帧阶段（{elapsed / 1000.0:F1}s，{resolution}{resolutionChanges}）：" +
                $"抓帧 {phase.Grab.Count} 次 avg {phase.Grab.AverageMs:F2} / max {phase.Grab.MaxMs:F2} ms，" +
                $"拷贝 {phase.Grab.BytesPerSecond(elapsed) / 1048576.0:F1} MB/s｜" +
                $"D3D {phase.D3D.Count} 次（失败 {phase.D3DFailures}）avg {phase.D3D.AverageMs:F2} / max {phase.D3D.MaxMs:F2} ms，" +
                $"上载 {phase.D3D.BytesPerSecond(elapsed) / 1048576.0:F1} MB/s｜" +
                $"软提交 {phase.SoftCommit.Count} 次 avg {phase.SoftCommit.AverageMs:F2} / max {phase.SoftCommit.MaxMs:F2} ms，" +
                $"{phase.SoftCommit.BytesPerSecond(elapsed) / 1048576.0:F1} MB/s｜" +
                $"软等待 {phase.SoftAwait.Count} 次 avg {phase.SoftAwait.AverageMs:F2} / max {phase.SoftAwait.MaxMs:F2} ms｜" +
                $"tick {phase.Tick.Count} 次 avg {phase.Tick.AverageMs:F2} / max {phase.Tick.MaxMs:F2} ms｜" +
                $"dirty路径 {dirtyPathSummary}");
        }

        /// <summary>
        /// 软渲染提交一帧。
        ///
        /// 🔑 <b>复用 SoftwareBitmap，不要每帧 new</b>（2026-10-16 修，dump 实证的假死根因）。
        ///
        /// 原来的写法每帧 <c>SoftwareBitmap.CreateCopyFromBuffer(...)</c>，即每秒新建约 24 个
        /// 8.3MB 的 WinRT 对象。.NET 的 WinRT 投影在 <c>SoftwareBitmap</c> 构造时会调
        /// <c>GC.AddMemoryPressure(8.3MB)</c>（这块内存不受 GC 直接管理，得靠压力通知催它回收）。
        /// 于是每秒约 200MB 的压力涌进 GC，累积到阈值后 <c>AddMemoryPressure</c> 内部强制完整 GC，
        /// 而 GC 又要处理 LOH 上的帧缓冲与大量 WinRT 包装 —— UI 线程最终堵死在该调用里，
        /// 整窗假死、无任何日志（进程内看门狗也一起被拖住，所以它也没记录）。
        ///
        /// 现在：bitmap 尺寸不变就复用同一个实例，每帧只 <c>CopyFromBuffer</c> 原地更新内容，
        /// 内存压力从「每帧 8.3MB」降到「每连接一次 8.3MB」。
        ///
        /// 2026-10-31：只消费 <see cref="OnPresentTick"/> 已经抓到的 pixels，不再二次
        /// <c>TryCopyFrame</c>。CopyFromBuffer/CreateCopyFromBuffer 在第一次 await 之前同步完成；
        /// 之后只 await SetBitmapAsync。pixels（客户端复用缓冲）不会跨 await 被读取，
        /// 因此不会出现复用数组被下一拍覆盖导致的撕裂，客户端生命周期也与旧实现一致。
        /// </summary>
        private bool BeginSoftRender(SoftRenderState state, SurfaceMountToken mount, int generation, int sequence,
            byte[] pixels, uint width, uint height, uint stride,
            RdpPreviewStallTap? stall, long stallSource)
        {
            PreviewStallSample? stallSample = null;
            var stallTicket = stallSource > 0 ? stall?.Ticket ?? 0 : 0;
            System.Threading.Interlocked.Increment(ref _renderInFlight);
            state.Enter();
            Windows.Foundation.IAsyncAction? operation = null;
            try
            {
                // 世代/生命周期校验：本拍发出后连接可能已被换掉。
                // 这里绝不能 return —— Enter()/renderInFlight 已经计数，必须统一走下方 cleanup。
                if (!state.IsRetired
                    && generation == System.Threading.Volatile.Read(ref _renderGeneration)
                    && state.Source is not null)
                {
                    var commitStart = System.Diagnostics.Stopwatch.GetTimestamp();

                    // pixels 是复用缓冲，长度可能大于本帧实际字节数 —— 必须按 stride*height 切
                    var byteCount = checked((int)(stride * height));
                    var buffer = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(
                        pixels, 0, byteCount);

                    // 尺寸变化（远端改分辨率）才重建；否则原地更新，避免每帧触发 AddMemoryPressure
                    if (state.Bitmap is null || state.BitmapWidth != (int)width || state.BitmapHeight != (int)height)
                    {
                        state.Bitmap?.Dispose();
                        state.Bitmap = SoftwareBitmap.CreateCopyFromBuffer(
                            buffer, BitmapPixelFormat.Bgra8, (int)width, (int)height, BitmapAlphaMode.Ignore);
                        state.BitmapWidth = (int)width;
                        state.BitmapHeight = (int)height;
                    }
                    else
                    {
                        state.Bitmap.CopyFromBuffer(buffer);
                    }

                    // SetBitmapAsync 接收的是 SoftwareBitmap 本身。上面的同步拷贝已经完成；
                    // 从这里开始不再读取 pixels，所以复用帧缓冲不会跨 await。
                    operation = state.Source.SetBitmapAsync(state.Bitmap);
                    if (operation is not null && stallTicket != 0 && PreviewStallDetector.SampleCpu(pixels, width, height, stride) is { } luma)
                        stallSample = new(stall!.Revision, (int)width, (int)height, stallSource, luma);
                    if (operation is not null) state.CommitFailure.End(recovered: true);
                    else state.CommitFailure.Report(new InvalidOperationException("SetBitmapAsync returned null."));
                    _phaseStats.RecordSoftCommit(
                        System.Diagnostics.Stopwatch.GetTimestamp() - commitStart, width, height, stride);
                }
            }
            catch (Exception ex)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-view-xaml.begin-soft-render.faebac5e", handledRoute: true);
                state.CommitFailure.Report(ex);
            }

            if (operation is null)
            {
                // 没有异步接管：本方法自己收尾（Exit/EndRender 各一次）。
                state.Exit();
                state.EndRender();
                System.Threading.Interlocked.Decrement(ref _renderInFlight);
                return false;
            }

            // operation 非空后由 AwaitSoftRenderAsync 的 finally 接管收尾（Exit/EndRender 仍各一次）。
            _ = AwaitSoftRenderAsync(state, mount, generation, sequence, operation, stall, stallTicket, stallSample);
            return true;
        }

        /// <summary>等待 SetBitmapAsync 完成并收尾软渲染生命周期（与旧 RenderFrameAsync 一致）。</summary>
        private async System.Threading.Tasks.Task AwaitSoftRenderAsync(
            SoftRenderState state, SurfaceMountToken mount, int generation, int sequence,
            Windows.Foundation.IAsyncAction operation,
            RdpPreviewStallTap? stall, long stallTicket, PreviewStallSample? stallSample)
        {
            var awaitStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                using (state.Cancellation.Token.Register(() => operation.Cancel()))
                {
                    await operation;
                }
                state.PresentFailure.End(recovered: true);

                // await 回来后再校验：等待期间可能已断开 / 换过实例。
                // 不校验的话，后续计数会记到已废弃的对象上（无害但误导）。
                if (state.IsRetired || generation != System.Threading.Volatile.Read(ref _renderGeneration) ||
                    !_mountLease.IsCurrent(mount))
                {
                    return;
                }

                // 只有 SetBitmapAsync 真正完成才算这一序号呈现成功；失败绝不推进，
                // 否则会把没上屏的帧永久跳过（旧实现就在抓帧后无条件推进）。
                _presentedSeq = sequence;
                _pendingFirstFrame = false;
                _surfaceCoordinator.CommitPresent(mount, SurfacePresentationMode.EmbeddedSoftware, sequence);
                if (stallSample is not null && IsLoaded && !_renderSuspended && !IsWindowOccluded)
                    stall?.DeliverCpu(stallTicket, stallSample);
                FramesRendered++;
                ClearEndingOverlay();
            }
            catch (OperationCanceledException) when (state.IsRetired)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.rdp-view-xaml.await-soft-render-a.43b77dcf", handledRoute: true);
            }
            catch (Exception ex)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-view-xaml.await-soft-render-a.e0306c0f", handledRoute: true);
                state.PresentFailure.Report(ex);
                if (!state.IsRetired
                    && generation == System.Threading.Volatile.Read(ref _renderGeneration)
                    && _mountLease.IsCurrent(mount))
                {
                    MarkFrameUnavailable();
                }
            }
            finally
            {
                _phaseStats.RecordSoftAwait(System.Diagnostics.Stopwatch.GetTimestamp() - awaitStart);
                state.Exit();
                state.EndRender();
                System.Threading.Interlocked.Decrement(ref _renderInFlight);
            }
        }

        private void OnClientDisconnected(object? sender, (int Session, int Reason, string Detail) e)
        {
            if (sender is not RdpEmbeddedClient client || !ReferenceEquals(_client, client))
            {
                return;
            }

            var generation = System.Threading.Volatile.Read(ref _renderGeneration);
            var enqueued = _dispatcher?.TryEnqueue(() =>
            {
                if (!IsCurrentClient(client, generation))
                {
                    return;
                }

                _windowedKeysHeld.Clear();
                _surfaceCoordinator.SetCapture(_surfaceMount, SurfaceCaptureState.Faulted);
                _surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount);
                ReleaseAvc444Presenter();
                ShowOverlay($"已断开：{e.Detail}", progress: false);
                SessionDisconnected?.Invoke(this, e);
            });
            if (enqueued != true && IsCurrentClient(client, generation))
                FailureLog.Write("rdp-renderer.enqueue-disconnect", correlation: client.DiagnosticChannelId, code: e.Reason);
        }

        /// <summary>按 letterbox 计算面板 DIP 尺寸与 CompositionScale（swap 像素↔DIP）。</summary>
        private void UpdatePanelLayout()
        {
            if (_remoteWidth == 0 || _remoteHeight == 0)
            {
                return;
            }
            // 面板 DIP 尺寸 = 远端分辨率（整数）；等比缩放+居中全部交给 Viewbox(Uniform)，
            // CompositionScale 由框架按渲染变换自动维护（手动 COM 设置会被布局重置 → 1:1 裁切）
            PartPanel.Width = _remoteWidth;
            PartPanel.Height = _remoteHeight;
            PartViewbox.Visibility = PartPanel.Visibility;
            UpdateFpsOverlayPosition();
        }

        private void UpdateFpsOverlay(long now, RdpEmbeddedClient client)
        {
            if (!App.Renderer.EmbeddedRdpFpsEnabled || FramesRendered == 0
                || PartOverlay.Visibility == Visibility.Visible || client.State != RdpClientState.Connected)
            {
                PartFpsOverlay.Reset();
                return;
            }

            var wasHidden = PartFpsOverlay.Visibility == Visibility.Collapsed;
            PartFpsOverlay.Sample(now, FramesRendered);
            if (wasHidden)
            {
                UpdateFpsOverlayPosition();
            }
        }

        private void UpdateFpsOverlayPosition() =>
            PartFpsOverlay.UpdatePosition(ActualWidth, ActualHeight, _remoteWidth, _remoteHeight);

        private void ShowOverlay(string text, bool progress, bool hide = false)
        {
            PartStatusText.Text = text;
            PartProgress.IsActive = progress;
            PartProgress.Visibility = progress ? Visibility.Visible : Visibility.Collapsed;
            PartOverlay.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
            if (!hide)
            {
                PartFpsOverlay.Reset();
            }
        }

        // ---- 输入映射（M3）----
        private bool _leftDown;      // 左键按下（拖拽 = 移动时带 Button1 down 位）
        private bool _rightDown;
        private bool _middleDown;

        /// <summary>
        /// 当前指针是否可直接转发远端（画面未就绪/遮罩在时/已锁定时都不转发）。
        /// ⚠️ 锁定也走这里 —— 但**只拦转发**，不拦「锁定」按钮自己（它在格子顶部条上，不走本控件）。
        /// </summary>
        private bool InputForwardingEnabled =>
            SurfaceInputPolicy.Embedded(_client is not null, _inputLocked, _layoutLocked, PartOverlay.Visibility == Visibility.Collapsed);

        private bool TryForwardPointer(Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e, uint extraFlags)
        {
            var client = _client;
            if (client is null || !InputForwardingEnabled)
            {
                return false;
            }
            var pt = e.GetCurrentPoint(this);
            var (x, y) = RdpInputMapper.MapPointerToRemote(
                pt.Position.X, pt.Position.Y, ActualWidth, ActualHeight, _remoteWidth, _remoteHeight);
            return client.SendMouse(extraFlags, x, y);
        }

        private void OnPointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            var flags = YcnPointerFlags.Move | (_leftDown ? YcnPointerFlags.Button1 : 0);
            TryForwardPointer(e, flags);
        }

        private void OnPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            Focus(FocusState.Pointer);
            var props = e.GetCurrentPoint(this).Properties;
            uint flags;
            if (props.IsRightButtonPressed)
            {
                flags = YcnPointerFlags.Button2 | YcnPointerFlags.Down;
                _rightDown = true;
            }
            else if (props.IsMiddleButtonPressed)
            {
                flags = YcnPointerFlags.Button3 | YcnPointerFlags.Down;
                _middleDown = true;
            }
            else
            {
                flags = YcnPointerFlags.Button1 | YcnPointerFlags.Down;
                _leftDown = true;
            }
            e.Handled = TryForwardPointer(e, flags);
        }

        private void OnPointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            var props = e.GetCurrentPoint(this).Properties;
            uint flags;
            if (props.IsRightButtonPressed || _rightDown)
            {
                flags = YcnPointerFlags.Button2;
                _rightDown = false;
            }
            else if (props.IsMiddleButtonPressed || _middleDown)
            {
                flags = YcnPointerFlags.Button3;
                _middleDown = false;
            }
            else
            {
                flags = YcnPointerFlags.Button1;
                _leftDown = false;
            }
            e.Handled = TryForwardPointer(e, flags);
        }

        private void OnPointerWheel(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            var client = _client;
            if (client is null || !InputForwardingEnabled)
            {
                return;
            }
            var delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
            var (flags, units, repeats) = RdpInputMapper.MapWheel(delta);
            if (flags == 0 || repeats <= 0)
            {
                return;
            }
            var pt = e.GetCurrentPoint(this);
            var (x, y) = RdpInputMapper.MapPointerToRemote(
                pt.Position.X, pt.Position.Y, ActualWidth, ActualHeight, _remoteWidth, _remoteHeight);
            // units 是**旋转单位**（1 格 = 120），直接叠在 bit0-8（WheelRotationMask），**不能左移**：
            // bit8=WHEEL_NEGATIVE、bit9=WHEEL，移上去会把方向标志本身改写，
            // 向上/向下会编码成同一个值（表现为两个方向滚出一样的效果）。
            // 也不能发格数：服务器按 120 单位/格解释，发 1 格(=1单位)只会滚 1/120 的距离。
            var wire = flags | units;
            for (var i = 0; i < repeats; i++)
            {
                client.SendMouse(wire, x, y);
            }
            e.Handled = true;
        }

        private void OnKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if ((ulong)e.Key == 0x77 && Yomori.Services.CodexObservationGuard.StopAutomation()) { e.Handled = true; return; }
            // F11：全屏切换
            if ((ulong)e.Key == 0x7A)
            {
                e.Handled = true;
                FullScreenToggleRequested?.Invoke(this, EventArgs.Empty);
                return;
            }
            // F9：相对鼠标模式切换（3D 锁视角）
            if ((ulong)e.Key == 0x78)
            {
                e.Handled = true;
                if (!e.KeyStatus.WasKeyDown)
                {
                    RelativeMouseToggleRequested?.Invoke(this, EventArgs.Empty);
                }
                return;
            }
            if (!InputForwardingEnabled)
            {
                return;
            }
            var (sc, ext) = RdpInputMapper.MapKey((ushort)e.KeyStatus.ScanCode, e.KeyStatus.IsExtendedKey, (ulong)e.Key);
            if (IsWindowedWinKey(e, sc, ext))
            {
                return;
            }
            if (sc == 0)
            {
                return;
            }
            var client = _client;
            if (client is null)
            {
                return;
            }
            var session = client.Session;
            if (client.SendKey(true, ext, sc))
            {
                KeysForwarded++;
                e.Handled = true;
                if (client.State == RdpClientState.Connected && client.Session == session)
                {
                    _windowedKeysHeld[(client, session, sc, ext)] = 1;
                }
                // NumLock 键本身照常转发给服务器（它会跟着切），
                // 随后补一次状态快照，让本机锁状态与服务器对齐 ——
                // 否则用户在本机切了 NumLock，远端仍按旧状态解释小键盘（0-9 ↔ 方向键）。
                if ((ulong)e.Key == VkNumLock)
                {
                    client.SyncKeyboardState();
                }
            }
        }

        private void OnKeyUp(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            // 锁定时不转发 —— 但按下时已经发出去的键，在锁定的瞬间由 ReleaseWindowedKeys 兜底
            if (!InputForwardingEnabled)
            {
                return;
            }
            var (sc, ext) = RdpInputMapper.MapKey((ushort)e.KeyStatus.ScanCode, e.KeyStatus.IsExtendedKey, (ulong)e.Key);
            if (IsWindowedWinKey(e, sc, ext))
            {
                return;
            }
            if (sc == 0)
            {
                return;
            }
            var client = _client;
            if (client is null)
            {
                return;
            }
            var key = (client, client.Session, sc, ext);
            if (!_windowedKeysHeld.ContainsKey(key))
            {
                return;
            }
            if (client.SendKey(false, ext, sc))
            {
                KeysForwarded++;
                e.Handled = true;
                _windowedKeysHeld.Remove(key);
            }
        }
    }
}
