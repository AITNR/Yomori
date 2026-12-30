// RDP 内嵌客户端：ycn_rdp.dll 的 C# 生命周期封装（计划书 §6 M2）。
// 纯 .NET、不碰 XAML —— 帧数据以「原生指针 + 尺寸」形式经 FrameArrived 事件外送，
// 由 UI 层（RdpView）负责调度到 UI 线程并渲染。
//
// 线程约定：
//   - Connected/FrameArrived/Disconnected/ErrorOccurred 可能来自原生事件循环线程；
//   - 消费方若要碰 UI，必须自行切 DispatcherQueue；
//   - 回调里禁止调用 Disconnect()（原生侧死锁保护，见 ycn_rdp.h）。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Services
{
    /// <summary>连接参数（结构化，避免散参）。</summary>
    public sealed record RdpConnectInfo
    {
        public required string Host { get; init; }
        public ushort Port { get; init; } = 3389;
        public required string Username { get; init; }
        public string? Domain { get; init; }
        public required string Password { get; init; }
        public uint DesktopWidth { get; init; } = 1280;
        public uint DesktopHeight { get; init; } = 720;
        public bool AllowSelfsigned { get; init; } = true;
        public bool EnableAudio { get; init; } = true;
        public bool UseGfx { get; init; }
        /// <summary>显存直传模式：使用支持输出抑制的 GFX 管线（UseGfx=2）。</summary>
        public bool DirectGpuGfx { get; init; }
        /// <summary>AVC444 低色度模式（只解主流、跳过 aux 与色度重建）。默认关闭。</summary>
        public bool LowChromaAvc444 { get; init; }
        public string DecodeBackend { get; init; } = DecodeBackends.Auto;
        public string RenderBackend { get; init; } = RenderBackends.Auto;
    }

    /// <summary>一帧就绪的通知（携带可立即 grab 的会话）。</summary>
    public sealed class RdpFrameEventArgs : EventArgs
    {
        public int Session { get; init; }
        public uint Width { get; init; }
        public uint Height { get; init; }
        public uint Stride { get; init; }
    }

    internal enum RdpMappedFrameCopyResult
    {
        Success,
        NoFrame,
        ResizeRequired,
        Unsupported,
        Error,
    }

    /// <summary>
    /// 内嵌 RDP 客户端。一次实例对应一条会话；Disconnected/Failed 后可重用实例再次 Connect。
    /// </summary>
    public sealed partial class RdpEmbeddedClient : IDisposable
    {
        // ---- P/Invoke 回调必须保活，否则 GC 回收后原生回调野指针 ----
        private YcnRdpCallbacks? _nativeCallbacks;

        private readonly object _gate = new();
        private readonly RdpDirtyPathStats _dirtyStats = new();
        private RdpClientState _state = RdpClientState.Idle;
        private int _session;
        private readonly FailureLog.RepeatedStatus _mouseEnqueue = new("rdp-input.enqueue-pointer");
        private readonly FailureLog.RepeatedStatus _keyDownEnqueue = new("rdp-input.enqueue-key-down");
        private readonly FailureLog.RepeatedStatus _keyUpEnqueue = new("rdp-input.enqueue-key-up");
        private readonly FailureLog.RepeatedStatus _syncEnqueue = new("rdp-input.enqueue-keyboard-sync");
        private readonly FailureLog.RepeatedStatus _outputModeEnqueue = new("rdp-graphics.enqueue-output-mode");
        private readonly object _nativeLogGate = new();
        private readonly Queue<NativeLogEntry> _nativeLog = new();
        private bool _nativeLogScheduled;
        private int _nativeLogOverflow;
        private const int NativeSendDiagnostic = -30;
        private const int NativeLogCapacity = 128;
        private const string FrameCallbackOperation = "rdp-native.callback-frame-ready";
        private EventHandler<RdpFrameEventArgs>? _frameArrived;
        private FrameSubscription[] _frameSubscriptions = Array.Empty<FrameSubscription>();

        private readonly record struct NativeLogEntry(string Operation, int Code, int Count, FailureLog.Level Level, Exception? Error)
        {
            public DateTimeOffset At { get; } = DateTimeOffset.Now;
        }

        private sealed class FrameSubscription(EventHandler<RdpFrameEventArgs> handler)
        {
            public EventHandler<RdpFrameEventArgs> Handler { get; } = handler;
            // Mutated under _nativeLogGate. A zero count is also read on the successful frame path.
            public int FailureCount;
            public int FailureSession;
            public Exception? LastError;
            public int? LastNativeCode;
            public bool Retired;
        }
        private bool _disconnectRequested;
        private string _decodeBackend = DecodeBackends.Auto;
        private string _renderBackend = RenderBackends.Auto;
        private uint _requestedDecodePolicy;
        private uint _decodeApiVersion;
        private uint _decodeCapabilities;
        private bool _usedVersionedDecodeEntry;
        // AVC444 低色度：requested = 用户配置；active = 能力确认后真正下发的模式。
        private bool _lowChromaAvc444Requested;
        private bool _lowChromaAvc444Active;
        private static readonly bool s_forceSoftwareFromCommandLine = Array.Exists(
            Environment.GetCommandLineArgs(), a => a == "--embed-nod3d");
        private static readonly bool s_enableAvc444Direct =
            !Array.Exists(Environment.GetCommandLineArgs(), a => a == "--embed-no-avc444-direct");

        internal bool Avc444DirectRequested { get; private set; }
        // 最近一次「静音意图」。原生 ycn_rdp_set_muted 在会话不是 RUNNING 时**直接拒绝**，
        // 而调用方普遍在 Connect() 之前就下发（见 MainViewModel.TryStartEmbeddedConnect /
        // RdpSurfaceCell.SetClient）——那一刻 session 还是 0，必然被拒。
        // 不把意图记住，就会出现「按钮亮着已静音、实际还有声音」，只能靠用户手动关一次再开。
        private volatile bool _requestedMuted;
        // Native callbacks must remain rooted even if asynchronous disposal times out.
        private System.Runtime.InteropServices.GCHandle _callbackRoot;
        private System.Threading.Tasks.TaskCompletionSource _completion = CompletedSource();
        public System.Threading.Tasks.Task Completion { get { lock (_gate) { return _completion.Task; } } }

        private static System.Threading.Tasks.TaskCompletionSource CompletedSource()
        {
            var source = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            source.SetResult();
            return source;
        }

        private void ReleaseCallbackRoot()
        {
            lock (_gate)
            {
                if (_callbackRoot.IsAllocated) { _callbackRoot.Free(); }
            }
        }

        /// <summary>抓帧复用缓冲（避免每帧分配 8MB 触发 GC）。长度 ≥ 最近一帧的 stride*height。</summary>
        private byte[] _frameBuffer = Array.Empty<byte>();

        // ---- 归因计数（只加计数，不改变行为）----
        // 用途：分清「托管帧缓冲常驻」与「native/解码表面」各占多少；配合每分钟 [memory] 行判断
        // Private Bytes 上涨到底跟着谁走。进程级静态量，断开后必须归零。
        private static long s_liveFrameBuffers;
        private static long s_liveFrameBufferBytes;
        private static long s_fullFrameCopies;
        private static long s_fullFrameCopyBytes;

        /// <summary>当前存活的托管帧缓冲数量与总字节（归因用）。</summary>
        public static (long Buffers, long Bytes) LiveFrameBuffers()
            => (System.Threading.Interlocked.Read(ref s_liveFrameBuffers),
                System.Threading.Interlocked.Read(ref s_liveFrameBufferBytes));

        /// <summary>整帧托管拷贝的累计次数与字节（归因用，累计不清零）。</summary>
        public static (long Copies, long Bytes) FullFrameCopyTotals()
            => (System.Threading.Interlocked.Read(ref s_fullFrameCopies),
                System.Threading.Interlocked.Read(ref s_fullFrameCopyBytes));

        /// <summary>托管帧缓冲与整帧拷贝的一行摘要（挂到每分钟的 [memory] 日志）。</summary>
        public static string FrameCopySummary()
        {
            var (buffers, bufferBytes) = LiveFrameBuffers();
            var (copies, copyBytes) = FullFrameCopyTotals();
            return $"frame_bufs={buffers} frame_buf_mib={bufferBytes / 1048576} "
                   + $"frame_copies={copies} frame_copy_mib={copyBytes / 1048576}";
        }

        /// <summary>本实例当前占用的托管帧缓冲字节数（切换/释放时按差额结算）。</summary>
        private long _frameBufferBytes;

        private void SetFrameBuffer(byte[] buffer)
        {
            var previous = _frameBufferBytes;
            _frameBuffer = buffer;
            _frameBufferBytes = buffer.Length;
            if (previous != buffer.Length)
            {
                System.Threading.Interlocked.Add(ref s_liveFrameBufferBytes, buffer.Length - previous);
                if (previous == 0 && buffer.Length > 0) { System.Threading.Interlocked.Increment(ref s_liveFrameBuffers); }
                else if (previous > 0 && buffer.Length == 0) { System.Threading.Interlocked.Decrement(ref s_liveFrameBuffers); }
            }
        }

        public RdpClientState State { get { lock (_gate) { return _state; } } }
        public int Session => _session;

        /// <summary>会话建立（画面尺寸已定）。可能在原生线程触发。</summary>
        public event EventHandler<(int Session, uint Width, uint Height)>? Connected;
        /// <summary>有新帧可取。高频、可能在原生线程触发；用 TryGrabFrame 拷贝。</summary>
        public event EventHandler<RdpFrameEventArgs>? FrameArrived
        {
            add => ChangeFrameSubscription(value, add: true);
            remove => ChangeFrameSubscription(value, add: false);
        }
        /// <summary>远端桌面分辨率变更（M4：D3D 交换链需要跟着 Resize）。</summary>
        public event EventHandler<(int Session, uint Width, uint Height)>? DesktopResized;
        /// <summary>断开（每会话恰好一次）。reason 见 YcnDisconnectReason。</summary>
        public event EventHandler<(int Session, int Reason, string Detail)>? Disconnected;
        /// <summary>非致命错误通报。</summary>
        public event EventHandler<(int Session, int Code, string Message)>? ErrorOccurred;

        internal Action<bool>? SurfaceLifecycle { get; set; }
        private static long s_nextConnectionInstance;
        internal long ConnectionInstance { get; } = Interlocked.Increment(ref s_nextConnectionInstance);
        private readonly string _diagnosticChannelId = Guid.NewGuid().ToString("N")[..8];
        internal string DiagnosticChannelId
        {
            get => _diagnosticChannelId;
            init
            {
                if (value is { Length: 8 or 12 or 32 } && Array.TrueForAll(value.ToCharArray(), Uri.IsHexDigit))
                    _diagnosticChannelId = value;
            }
        }

        /// <summary>发起连接。成功返回 true 并进入 Connecting；失败返回 false 并进入 Failed。</summary>
        public bool Connect(RdpConnectInfo info)
        {
            if (info is null)
            {
                FailureLog.Write("rdp-native.connect-missing-parameters", correlation: DiagnosticChannelId, level: FailureLog.Level.Warning);
                return false;
            }

            if (!TryBeginConnection()) return false;
            var connection = _completion;

            var p = new YcnRdpParams
            {
                Host = info.Host,
                Port = info.Port,
                Username = info.Username,
                Domain = info.Domain,
                Password = info.Password,
                DesktopWidth = info.DesktopWidth,
                DesktopHeight = info.DesktopHeight,
                ColorDepth = 32,
                UseNla = -1,
                AllowSelfsigned = info.AllowSelfsigned ? 1 : 0,
                EnableAudio = info.EnableAudio ? 1 : 0,
                UseGfx = info.DirectGpuGfx ? 2 : (info.UseGfx ? 1 : 0),
            };

            int session;
            try
            {
                _nativeCallbacks = CreateNativeCallbacks();
                var cb = _nativeCallbacks.Value;
                var requestedPolicy = RdpDecodePolicy.Resolve(
                    info.DecodeBackend, info.RenderBackend, s_forceSoftwareFromCommandLine);
                var useVersionedEntry = RdpNativeInterop.TryProbeDecodeApi(
                    out var decodeApiVersion, out var decodeCapabilities, DiagnosticChannelId);

                // AVC444 GPU 直显默认开启，但必须确认 native 能力、硬件解码策略和 GFX 管线。
                // 显存直传（direct_gpu）由 WGC + Composition Swapchain 独占呈现，不静默回退 RDP 渲染。
                var wantDirect = !info.DirectGpuGfx && useVersionedEntry && s_enableAvc444Direct && info.UseGfx
                    && requestedPolicy == YcnDecodePolicies.AutoHardwarePreferred
                    && (decodeCapabilities & (uint)YcnDecodeCapabilities.Avc444Direct) != 0;
                var wantLowChroma = !wantDirect && info.UseGfx
                                    && info.LowChromaAvc444
                                    && (decodeCapabilities
                                        & (uint)YcnDecodeCapabilities.Avc444LowChroma) != 0;
                var gfxOptions = wantDirect ? YcnGfxOptions.Avc444Direct
                    : (wantLowChroma ? YcnGfxOptions.LowChromaAvc444 : YcnGfxOptions.None);

                lock (_gate)
                {
                    _decodeBackend = DecodeBackends.Normalize(info.DecodeBackend);
                    _renderBackend = RenderBackends.Normalize(info.RenderBackend);
                    _requestedDecodePolicy = requestedPolicy;
                    _decodeApiVersion = decodeApiVersion;
                    _decodeCapabilities = decodeCapabilities;
                    _usedVersionedDecodeEntry = useVersionedEntry;
                    _lowChromaAvc444Requested = info.LowChromaAvc444;
                    _lowChromaAvc444Active = wantLowChroma;
                    Avc444DirectRequested = wantDirect;
                }

                if (useVersionedEntry)
                {
                    session = gfxOptions != YcnGfxOptions.None
                        ? RdpNativeInterop.ycn_rdp_connect_ex2(
                            ref p, ref cb, IntPtr.Zero, requestedPolicy, gfxOptions)
                        : RdpNativeInterop.ycn_rdp_connect_ex(
                            ref p, ref cb, IntPtr.Zero, requestedPolicy);
                }
                else
                {
                    FailureLog.Write("rdp-native.decode-api-version", correlation: DiagnosticChannelId, code: unchecked((int)decodeApiVersion));
                    FailureLog.Write("rdp-native.decode-capabilities", correlation: DiagnosticChannelId, code: unchecked((int)decodeCapabilities));
                    throw new InvalidOperationException(
                        $"原生桥接 ycn_rdp.dll 不满足版本化解码 ABI（api={decodeApiVersion}, caps=0x{decodeCapabilities:X}）；拒绝静默降级旧入口。");
                }
            }
            catch (Exception error)
            {
                FailureLog.Write("rdp-native.connect-call", error, DiagnosticChannelId);
                lock (_gate)
                {
                    _state = RdpClientState.Failed;
                    ReleaseCallbackRoot();
                    _completion.TrySetResult();
                }
                throw;
            }
            if (session <= 0)
            {
                // The native reason is thread-local and can be overwritten by another native call.
                RdpNativeInterop.ReportConnectFailure(DiagnosticChannelId);
                FailureLog.Write("rdp-native.connect-rejected", correlation: DiagnosticChannelId, code: session);
                lock (_gate)
                {
                    _state = RdpClientStateMachine.Transition(_state, RdpClientEvent.ConnectRejected);
                    ReleaseCallbackRoot();
                    _completion.TrySetResult();
                }
                var buf = new byte[512];
                try { RdpNativeInterop.ycn_rdp_last_error(0, buf, (UIntPtr)buf.Length); }
                catch (Exception error) { FailureLog.Write("rdp-native.read-connect-error", error, DiagnosticChannelId); }
                throw new InvalidOperationException(
                    $"ycn_rdp_connect 失败（{session}）：{System.Text.Encoding.UTF8.GetString(buf).TrimEnd('\0')}");
            }

            bool disconnect;
            lock (_gate)
            {
                var active = ReferenceEquals(connection, _completion) &&
                    _state is RdpClientState.Connecting or RdpClientState.Connected;
                if (active) { _session = session; }
                disconnect = _disconnectRequested && active;
            }
            if (disconnect) { RdpNativeInterop.Disconnect(session, DiagnosticChannelId); }
            return true;
        }

        internal bool TryBeginConnection()
        {
            RdpClientState state;
            try
            {
                lock (_gate)
                {
                    state = _state;
                    var next = RdpClientStateMachine.Transition(state, RdpClientEvent.ConnectRequested);
                    if (next != state && _completion.Task.IsCompleted)
                    {
                        var completion = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                        _callbackRoot = GCHandle.Alloc(this);
                        _completion = completion;
                        _disconnectRequested = false;
                        _state = next;
                        return true;
                    }
                }
            }
            catch (Exception error)
            {
                FailureLog.Write("rdp-native.prepare-connection", error, DiagnosticChannelId);
                throw;
            }
            QueueNativeLog("rdp-native.connect-already-active", (int)state, 1, FailureLog.Level.Warning);
            return false;
        }

        internal YcnRdpCallbacks CreateNativeCallbacks() => new()
        {
            Connected = OnNativeConnected,
            FrameReady = OnNativeFrameReady,
            DesktopResize = (_, session, w, h) =>
            {
                lock (_gate) if (session == _session) _skyDesktop = new(session, w, h);
                NotifyCallbacks(DesktopResized, (session, w, h), "rdp-native.callback-desktop-resize", session);
            },
            Disconnected = OnNativeDisconnected,
            Error = OnNativeError,
        };

        private void OnNativeConnected(IntPtr user, int session, uint width, uint height)
        {
            System.Threading.Tasks.TaskCompletionSource connection;
            lock (_gate)
            {
                _session = session;
                _skyDesktop = new(session, width, height);
                _state = RdpClientStateMachine.Transition(_state, RdpClientEvent.NativeConnected);
                connection = _completion;
            }

            try { ApplyDecodePause(); }
            catch (Exception error) { QueueNativeLog("rdp-native.callback-apply-decode-pause", session, 1, FailureLog.Level.Error, error); }

            if (_requestedMuted)
            {
                // Reapply the latest intent off the FreeRDP PostConnect thread.
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        lock (_gate)
                        {
                            if (_session != session || !ReferenceEquals(connection, _completion)) return;
                        }
                        ApplyNativeMute(session, _requestedMuted, "rdp-native.reapply-mute");
                    }
                    catch (Exception error)
                    {
                        FailureLog.Write("rdp-native.reapply-mute", error, DiagnosticChannelId, session);
                    }
                });
            }

            NotifyCallbacks(Connected, (session, width, height), "rdp-native.callback-connected", session);
        }

        private void OnNativeDisconnected(IntPtr user, int session, int reason, string detail)
        {
            try
            {
                lock (_gate)
                {
                    _state = RdpClientStateMachine.Transition(_state, RdpClientEvent.NativeDisconnected);
                    _gestureHeld.Clear();
                    FinishManual(0, false, false);
                    _session = 0;
                    _skyDesktop = null;
                    SetFrameBuffer(Array.Empty<byte>());
                }
                RdpNativeInterop.ObserveTeardown(session, DiagnosticChannelId);
                EndFrameFailures(Volatile.Read(ref _frameSubscriptions), retire: false, session: session);
                QueueEnqueueDiagnosticsEnd();
                if (reason == YcnDisconnectReason.Error)
                    QueueNativeLog("rdp-native.disconnected-error", reason, 1, FailureLog.Level.Error);
                NotifyCallbacks(Disconnected, (session, reason, detail ?? string.Empty), "rdp-native.callback-disconnected", session);
            }
            catch (Exception error)
            {
                QueueNativeLog("rdp-native.callback-disconnect-cleanup", session, 1, FailureLog.Level.Error, error);
            }
            finally
            {
                // Native detaches the callbacks before reporting disconnect and freeing the session.
                lock (_gate)
                {
                    try { ReleaseCallbackRoot(); }
                    catch (Exception error) { QueueNativeLog("rdp-native.callback-release-root", session, 1, FailureLog.Level.Error, error); }
                    finally
                    {
                        _session = 0;
                        _completion.TrySetResult();
                    }
                }
            }
        }

        private void OnNativeError(IntPtr user, int session, int code, string message)
        {
            if (code != NativeSendDiagnostic)
            {
                QueueNativeLog("rdp-native.error-callback", code, 1, FailureLog.Level.Error);
                NotifyCallbacks(ErrorOccurred, (session, code, message ?? string.Empty), "rdp-native.callback-error", session);
            }
            else if (TryParseNativeSendDiagnostic(message, out var operation, out var nativeCode, out var count, out var recovered))
            {
                var terminal = operation.StartsWith("rdp-native.event-loop-", StringComparison.Ordinal) ||
                    operation.StartsWith("rdp-native.connect-setup-", StringComparison.Ordinal) ||
                    operation.StartsWith("rdp-native.avc444-", StringComparison.Ordinal) ||
                    operation.StartsWith("rdp-native.gfx-", StringComparison.Ordinal);
                QueueNativeLog(operation, nativeCode, count,
                    recovered ? FailureLog.Level.Info : terminal ? FailureLog.Level.Error : FailureLog.Level.Warning);
            }
            else QueueNativeLog("rdp-native.invalid-send-diagnostic", code, 1, FailureLog.Level.Warning);
        }

        private void NotifyCallbacks<T>(EventHandler<T>? handlers, T args, string operation, int session)
        {
            if (handlers is null) return;
            foreach (EventHandler<T> handler in handlers.GetInvocationList())
            {
                try { handler(this, args); }
                catch (Exception error) { QueueNativeLog(operation, session, 1, FailureLog.Level.Error, error); }
            }
        }

        private void ChangeFrameSubscription(EventHandler<RdpFrameEventArgs>? handler, bool add)
        {
            FrameSubscription[] previous;
            lock (_gate)
            {
                var next = add ? _frameArrived + handler : _frameArrived - handler;
                if (ReferenceEquals(next, _frameArrived)) return;
                var subscriptions = next is null ? Array.Empty<FrameSubscription>() :
                    Array.ConvertAll(next.GetInvocationList(), static item => new FrameSubscription((EventHandler<RdpFrameEventArgs>)item));
                _frameArrived = next;
                previous = Interlocked.Exchange(ref _frameSubscriptions, subscriptions);
            }
            EndFrameFailures(previous, retire: true);
        }

        private void OnNativeFrameReady(IntPtr user, int session, uint width, uint height, uint stride)
        {
            var subscribers = Volatile.Read(ref _frameSubscriptions);
            if (subscribers.Length == 0) return;
            var args = new RdpFrameEventArgs { Session = session, Width = width, Height = height, Stride = stride };
            foreach (var subscriber in subscribers)
            {
                try { subscriber.Handler(this, args); }
                catch (Exception error)
                {
                    ObserveFrameCallback(subscriber, session, error);
                    continue;
                }
                if (Volatile.Read(ref subscriber.FailureCount) != 0) ObserveFrameCallback(subscriber, session, error: null);
            }
        }

        private void ObserveFrameCallback(FrameSubscription subscriber, int session, Exception? error)
        {
            var nativeCode = FailureLog.FindNativeCode(error);
            bool schedule = false;
            lock (_nativeLogGate)
            {
                if (subscriber.LastError is { } previous &&
                    (subscriber.FailureSession != session || error is null || error.GetType() != previous.GetType() ||
                     error.HResult != previous.HResult || nativeCode != subscriber.LastNativeCode))
                    schedule = EndFrameFailureLocked(subscriber, recovered: error is null && subscriber.FailureSession == session);
                if (error is not null)
                {
                    if (subscriber.FailureCount == 0)
                    {
                        schedule |= EnqueueNativeLogLocked(new(FrameCallbackOperation, session, 1, FailureLog.Level.Error, error));
                        if (!subscriber.Retired && Volatile.Read(ref _session) == session)
                        {
                            subscriber.FailureSession = session;
                            subscriber.LastNativeCode = nativeCode;
                            subscriber.LastError = error;
                            Volatile.Write(ref subscriber.FailureCount, 1);
                        }
                    }
                    else
                    {
                        subscriber.LastError = error;
                        if (subscriber.FailureCount < int.MaxValue) subscriber.FailureCount++;
                    }
                }
            }
            ScheduleNativeLog(schedule);
        }

        private void EndFrameFailures(FrameSubscription[] subscribers, bool retire, int? session = null)
        {
            bool schedule = false;
            lock (_nativeLogGate)
            {
                foreach (var subscriber in subscribers)
                {
                    if (retire) subscriber.Retired = true;
                    if (session is null || subscriber.FailureSession == session)
                        schedule |= EndFrameFailureLocked(subscriber, recovered: false);
                }
            }
            ScheduleNativeLog(schedule);
        }

        private bool EndFrameFailureLocked(FrameSubscription subscriber, bool recovered)
        {
            if (subscriber.FailureCount == 0) return false;
            var schedule = EnqueueNativeLogLocked(new(FrameCallbackOperation + (recovered ? "-recovered" : "-ended"),
                subscriber.FailureSession, subscriber.FailureCount, recovered ? FailureLog.Level.Info : FailureLog.Level.Warning,
                subscriber.LastError));
            subscriber.LastError = null;
            Volatile.Write(ref subscriber.FailureCount, 0);
            return schedule;
        }

        /// <summary>断开会话（语义 = mstsc「断开连接」）。幂等。</summary>
        public void Disconnect()
        {
            int session;
            lock (_gate)
            {
                _disconnectRequested = true;
                session = _session;
                if (session <= 0) { return; }
            }
            RdpNativeInterop.Disconnect(session, DiagnosticChannelId);
        }

        /// <summary>拷贝当前帧到托管数组。返回 false 表示当前无帧/未连接。</summary>
        public bool TryCopyFrame(out uint width, out uint height, out uint stride, out byte[] pixels)
        {
            width = height = stride = 0;
            pixels = Array.Empty<byte>();
            if (DirectBridge is not null) return false; // Do not expose pre-takeover RDP pixels.

            // 第一步只问尺寸：拿不到就快速失败，也顺便决定缓冲大小
            var rc = RdpNativeInterop.ycn_rdp_grab_frame(_session, out var w, out var h, out var st, out _);
            if (rc != 0 || w == 0 || h == 0 || st == 0)
            {
                return false;
            }

            var size = checked((int)(st * h));
            var buffer = _frameBuffer;
            if (buffer.Length < size)
            {
                buffer = new byte[size];
                SetFrameBuffer(buffer);
            }

            // 第二步在原生锁内整帧拷贝：与 end_paint 的写入互斥，
            // 所以绝不会读到「拷贝到一半」的半成品帧（撕裂根源）。
            unsafe
            {
                fixed (byte* dst = buffer)
                {
                    rc = RdpNativeInterop.ycn_rdp_copy_frame(_session, dst, (uint)size, out w, out h, out st);
                }
            }
            if (rc != 0 || w == 0 || h == 0 || st == 0)
            {
                return false;
            }

            width = w;
            height = h;
            stride = st;
            System.Threading.Interlocked.Increment(ref s_fullFrameCopies);
            System.Threading.Interlocked.Add(ref s_fullFrameCopyBytes, size);
            // 注意：pixels 是复用缓冲，长度可能大于 stride*height —— 消费方按 stride/width/height 取值
            pixels = buffer;
            return true;
        }

        internal bool Avc444DirectActive => Avc444DirectRequested &&
            RdpNativeInterop.ycn_rdp_avc444_active_v1(_session) != 0;

        internal int PresentAvc444(ref IntPtr presenter, out IntPtr chain, out uint width, out uint height) =>
            RdpNativeInterop.ycn_rdp_avc444_present_v1(_session, ref presenter, out chain, out width, out height);

        private bool _avc444SampleApiUnavailable;

        internal unsafe int PresentAvc444WithSample(ref IntPtr presenter, out IntPtr chain,
            out uint width, out uint height, long ticket, long after, byte[] buffer, out long sampleTick)
        {
            sampleTick = 0;
            if (!_avc444SampleApiUnavailable)
            {
                try
                {
                    fixed (byte* p = buffer)
                    {
                        var result = RdpNativeInterop.ycn_rdp_avc444_present_sample_v1(_session, ref presenter, out chain,
                            out width, out height, (ulong)ticket, (ulong)after, p, (uint)buffer.Length, out var raw);
                        sampleTick = (long)raw;
                        return result;
                    }
                }
                catch (EntryPointNotFoundException error)
                {
                    _avc444SampleApiUnavailable = true;
                    FailureLog.Write("preview-stall.avc444-sample-export-missing", error, DiagnosticChannelId,
                        level: FailureLog.Level.Info, localOnly: true);
                }
            }
            return PresentAvc444(ref presenter, out chain, out width, out height);
        }

        internal void DisableAvc444Direct() => RdpNativeInterop.ycn_rdp_avc444_disable_v1(_session);

        internal bool SupportsDirtyFrameCopy => RdpNativeInterop.SupportsDirtyApi(DiagnosticChannelId);

        internal bool AttachDirtyRenderer(ulong token)
        {
            if (!SupportsDirtyFrameCopy) { _dirtyStats.RecordUnsupported(); return false; }
            int code;
            try { code = token == 0 ? -1 : RdpNativeInterop.ycn_rdp_dirty_attach(_session, token); }
            catch (Exception error) when (RdpNativeInterop.IsNativeAvailabilityFailure(error))
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-embedded-client.attach-dirty-render.05890b87", handledRoute: true);
                RdpNativeInterop.DisableDirtyApi("rdp-native.dirty-attach-abi-rejected", error, DiagnosticChannelId);
                _dirtyStats.RecordUnsupported();
                return false;
            }
            var ok = code == 0;
            _dirtyStats.RecordAttach(ok);
            if (!ok) FailureLog.Write("rdp-renderer.dirty-attach-native", correlation: DiagnosticChannelId, code: code);
            return ok;
        }

        internal void DetachDirtyRenderer(ulong token)
        {
            if (token == 0) return;
            int code;
            try { code = RdpNativeInterop.ycn_rdp_dirty_detach(_session, token); }
            catch (Exception error) when (RdpNativeInterop.IsNativeAvailabilityFailure(error))
            {
                FailureLog.Write("rdp-native.dirty-detach-abi-rejected", error, DiagnosticChannelId, level: FailureLog.Level.Warning);
                return;
            }
            if (code != 0 && !(code == -4 && State is (RdpClientState.Disconnected or RdpClientState.Failed)))
                FailureLog.Write("rdp-renderer.dirty-detach-native", correlation: DiagnosticChannelId, code: code, level: FailureLog.Level.Warning);
        }

        /// <summary>dirty 路径累计计数（5 秒日志用；watchdog 走完整帧 API，不会计入）。</summary>
        internal RdpDirtyPathSnapshot DirtyPathSnapshot() => _dirtyStats.Snapshot();

        internal unsafe int CopyPendingDirty(
            ulong token, IntPtr destination, uint destinationSize, uint destinationStride,
            out RdpNativeInterop.YcnDirtyFrameInfo info,
            Span<RdpNativeInterop.YcnDirtyRect> rects)
        {
            info = default;
            if (!SupportsDirtyFrameCopy) { _dirtyStats.RecordUnsupported(); return -1; }
            if (token == 0 || destination == IntPtr.Zero)
            {
                _dirtyStats.RecordCopy(-1, 0, 0, 0);
                return -1;
            }

            int rc;
            try
            {
                fixed (RdpNativeInterop.YcnDirtyRect* rectPtr = rects)
                {
                    rc = RdpNativeInterop.ycn_rdp_dirty_copy_pending(
                        _session, token, (byte*)destination, destinationSize,
                        destinationStride, out info, rectPtr, (uint)rects.Length);
                }
            }
            catch (Exception error) when (RdpNativeInterop.IsNativeAvailabilityFailure(error))
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-embedded-client.copy-pending-dirty.9b286e2d", handledRoute: true);
                RdpNativeInterop.DisableDirtyApi("rdp-native.dirty-copy-abi-rejected", error, DiagnosticChannelId);
                _dirtyStats.RecordUnsupported();
                return -1;
            }

            long bytes = 0;
            if (rc == 0)
            {
                if (info.Kind == RdpNativeInterop.DirtyKindFull)
                {
                    bytes = (long)info.Stride * (info.Height - 1) + (long)info.Width * 4;
                }
                else if (info.Kind == RdpNativeInterop.DirtyKindBoxes)
                {
                    var count = Math.Min(info.RectCount, (uint)rects.Length);
                    for (uint i = 0; i < count; i++)
                        bytes += (long)rects[(int)i].W * 4 * rects[(int)i].H;
                }
            }
            _dirtyStats.RecordCopy(rc, info.Kind, info.RectCount, bytes);
            return rc;
        }

        internal enum RdpDirtyAckOutcome
        {
            Ok,
            StaleSequence,
            Fatal,
        }

        /// <summary>
        /// 分类原生 <c>ycn_rdp_dirty_ack</c> 返回码：
        /// <list type="bullet">
        /// <item><c>0</c>：确认成功；</item>
        /// <item><c>-22 (YCN_ERR_DIRTY_STALE_SEQ)</c>：复制与 ACK 之间发生原生刷新/尺寸重置，令牌仍有效，等待下一份 FULL 快照即可恢复；</item>
        /// <item>其余错误码（如 <c>-20</c> 未附着、<c>-21</c> 令牌过期）：不可恢复，显式报错。</item>
        /// </list>
        /// </summary>
        internal static RdpDirtyAckOutcome ClassifyDirtyAckResult(int rc) => rc switch
        {
            0 => RdpDirtyAckOutcome.Ok,
            RdpNativeInterop.ErrDirtyStaleSeq => RdpDirtyAckOutcome.StaleSequence,
            _ => RdpDirtyAckOutcome.Fatal,
        };

        internal int AckDirtyFrame(ulong token, ulong sequence)
        {
            if (token == 0) { _dirtyStats.RecordAck(false); return -1; }
            if (!SupportsDirtyFrameCopy) { _dirtyStats.RecordUnsupported(); return -1; }
            int rc;
            try { rc = RdpNativeInterop.ycn_rdp_dirty_ack(_session, token, sequence); }
            catch (Exception error) when (RdpNativeInterop.IsNativeAvailabilityFailure(error))
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-embedded-client.ack-dirty-frame.2565876b", handledRoute: true);
                RdpNativeInterop.DisableDirtyApi("rdp-native.dirty-ack-abi-rejected", error, DiagnosticChannelId);
                _dirtyStats.RecordUnsupported();
                return -1;
            }
            _dirtyStats.RecordAck(rc == 0);
            return rc;
        }
        internal bool SupportsMappedFrameCopy => RdpNativeInterop.SupportsMappedFrameCopy(DiagnosticChannelId);

        /// <summary>只读取当前帧元数据，不复制像素。供 D3D 首次初始化与旧路径降级使用。</summary>
        internal bool TryGetFrameInfo(out uint width, out uint height, out uint stride)
        {
            var rc = RdpNativeInterop.ycn_rdp_grab_frame(_session, out width, out height, out stride, out _);
            return rc == 0 && width > 0 && height > 0
                && width <= uint.MaxValue / 4u
                && stride >= width * 4u;
        }

        /// <summary>
        /// 在原生锁内把当前帧逐行写入已映射的 D3D staging 纹理。
        /// 失败时仍返回真实尺寸；ResizeRequired 表示按返回尺寸重建 staging 后重试一次。
        /// </summary>
        internal RdpMappedFrameCopyResult TryCopyFrameToMappedBuffer(
            IntPtr destination,
            uint destinationSize,
            uint destinationStride,
            out uint width,
            out uint height,
            out uint stride)
        {
            width = height = stride = 0;
            if (!SupportsMappedFrameCopy)
            {
                return RdpMappedFrameCopyResult.Unsupported;
            }
            if (destination == IntPtr.Zero || destinationSize == 0 || destinationStride == 0 || _session <= 0)
            {
                return RdpMappedFrameCopyResult.NoFrame;
            }

            int rc;
            try
            {
                unsafe
                {
                    rc = RdpNativeInterop.ycn_rdp_copy_frame_strided(
                        _session,
                        (byte*)destination,
                        destinationSize,
                        destinationStride,
                        out width,
                        out height,
                        out stride);
                }
            }
            catch (Exception error) when (RdpNativeInterop.IsNativeAvailabilityFailure(error))
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-embedded-client.try-copy-frame-to-m.496ff760", handledRoute: true);
                RdpNativeInterop.MarkMappedFrameCopyUnsupported(error, DiagnosticChannelId);
                return RdpMappedFrameCopyResult.Unsupported;
            }
            var outcome = ClassifyMappedFrameCopyResult(rc);
            if (outcome == RdpMappedFrameCopyResult.Error)
                FailureLog.Write("rdp-renderer.mapped-copy-native", correlation: DiagnosticChannelId, code: rc);
            return outcome;
        }

        internal static RdpMappedFrameCopyResult ClassifyMappedFrameCopyResult(int rc) => rc switch
        {
            0 => RdpMappedFrameCopyResult.Success,
            -2 => RdpMappedFrameCopyResult.ResizeRequired,
            -4 or -8 => RdpMappedFrameCopyResult.NoFrame,
            _ => RdpMappedFrameCopyResult.Error,
        };

        /// <summary>
        /// 判定脏矩形复制返回码是否属于可恢复的远端分辨率放大：
        /// 原生 <c>ycn_rdp_copy_pending_dirty</c> 在检查行距（-1）与容量（-2）之前已将新尺寸写入
        /// <paramref name="info"/>，当尺寸确实变化且 token 匹配时应先重建交换链与 staging，
        /// 下拍继续走脏矩形路径而非报致命错。
        /// </summary>
        internal static bool ShouldResizeDirtyTarget(
            int rc,
            in RdpNativeInterop.YcnDirtyFrameInfo info,
            ulong expectedToken,
            uint currentWidth,
            uint currentHeight) =>
            rc is -2 or -1
            && info.ApiVersion == 1
            && info.Token == expectedToken
            && info.Width > 0
            && info.Height > 0
            && (info.Width != currentWidth || info.Height != currentHeight);

        /// <summary>
        /// GFX 图形管线状态（诊断）：
        /// 0 未请求 / 1 已订阅但没有任何动态通道连上（服务器没给 GFX）/ 2 已接入 GDI（全帧模式）
        /// / 3 收到了动态通道但没有 GFX 那条 / -1 会话未知。
        /// </summary>
        public int GfxState(out uint dvcCount)
            => RdpNativeInterop.ycn_rdp_gfx_state(_session, out dvcCount);

        /// <summary>已连上的通道名（诊断，逗号分隔）。空串 = 一条都没连上。</summary>
        public string DvcNames()
        {
            var buf = new byte[256];
            RdpNativeInterop.ycn_rdp_dvc_names(_session, buf, (UIntPtr)buf.Length);
            var len = Array.IndexOf(buf, (byte)0);
            if (len < 0)
            {
                len = buf.Length;
            }
            return System.Text.Encoding.UTF8.GetString(buf, 0, len);
        }

        /// <summary>
        /// 本次连接尝试的解码配置与原生入口探测结果。它只说明“请求了什么/走了哪个入口”，
        /// 不把设备创建或入口调用当成硬解已成功；实际 codec/decoder/成功硬解帧看 Diag()。
        /// </summary>
        public string DecodeStatus()
        {
            lock (_gate)
            {
                var entry = _usedVersionedDecodeEntry ? "connect_ex" : "connect";
                var hwCompiled = (_decodeCapabilities & (uint)YcnDecodeCapabilities.HardwareCompiled) != 0;
                var hwDiagnostics = (_decodeCapabilities & (uint)YcnDecodeCapabilities.HardwareDiagnostics) != 0;
                return $"decode_backend={DecodeBackends.Normalize(_decodeBackend)}" +
                       $", render_backend={RenderBackends.Normalize(_renderBackend)}" +
                       $", requested_policy={RdpDecodePolicy.Label(_requestedDecodePolicy)}" +
                       $", decode_api={_decodeApiVersion}" +
                       $", decode_caps=0x{_decodeCapabilities:X}" +
                       $", hw_compiled={(hwCompiled ? "yes" : "no")}" +
                       $", hw_diagnostics={(hwDiagnostics ? "yes" : "no")}" +
                       $", avc444_low_chroma={(_lowChromaAvc444Requested ? (_lowChromaAvc444Active ? "on" : "unsupported") : "off")}" +
                       $", decode_paused={DecodePausedFlag()}" +
                       $", consumers={System.Threading.Volatile.Read(ref _frameConsumers)}" +
                       $", entry={entry}";
            }
        }

        /// <summary>
        /// 诊断用：本会话解码是否被暂停（0/1）。
        ///
        /// 两个来源都会让原生层丢帧：本会话没有画面消费者（切走页面 / 摘掉画面，
        /// 由 <see cref="AddFrameConsumer"/> / <see cref="RemoveFrameConsumer"/> 维护），
        /// 或整个窗口不可见（进程级环境变量 YOMORI_DECODE_PAUSED）。
        /// 这里合成成一个值，正好是原生层实际的判据。
        ///
        /// 暂停期间没有帧呈现，这一行本来就不会打；它主要用来确认「恢复后确实回到 0」，
        /// 以及排查"以为暂停了其实没有"。
        /// </summary>
        private string DecodePausedFlag()
        {
            if (_decodePaused)
            {
                return "1";
            }

            var v = System.Environment.GetEnvironmentVariable("YOMORI_DECODE_PAUSED");
            return string.IsNullOrEmpty(v) || v == "0" ? "0" : "1";
        }

        /// <summary>原生通道加载诊断（一行文本：load_addins 返回值 / 通道计数 / GFX 状态 / 通道名）。</summary>
        public string Diag()
        {
            // Native diag now appends read-only dirty-rect aggregates; keep enough room for the full line.
            var buf = new byte[8192];
            RdpNativeInterop.ycn_rdp_diag(_session, buf, (UIntPtr)buf.Length);
            var len = Array.IndexOf(buf, (byte)0);
            if (len < 0)
            {
                len = buf.Length;
            }
            return System.Text.Encoding.UTF8.GetString(buf, 0, len);
        }

        internal CodexObservationGuard.Target? InputTarget { get; set; }
        private CodexObservationGuard.Writer? _manualGesture;
        private readonly HashSet<int> _gestureHeld = new();

        private bool AdmitManual(bool release)
        {
            if (release || InputTarget is not { } target) return true;
            _manualGesture ??= CodexObservationGuard.BeginManual(target);
            if (!_manualGesture.Blocked && !_manualGesture.Token.IsCancellationRequested) return true;
            FinishManual(0, false, false);
            return false;
        }

        private void FinishManual(int key, bool down, bool accepted)
        {
            if (key != 0 && accepted)
            {
                if (down) _gestureHeld.Add(key); else _gestureHeld.Remove(key);
            }
            if (_gestureHeld.Count != 0) return;
            _manualGesture?.Dispose();
            _manualGesture = null;
        }

        internal event Action? InputStarting;
        internal sealed record SkyDesktop(int Session, uint Width, uint Height);
        private SkyDesktop? _skyDesktop;
        private object? _skyOwner;
        internal SkyDesktop? ProbeDesktop { get { lock (_gate) return _skyDesktop; } }

        internal bool BeginProbe(object owner, SkyDesktop desktop)
        {
            lock (_gate)
            {
                if (_skyOwner != null || !ReferenceEquals(desktop, _skyDesktop) || _disconnectRequested ||
                    _session != desktop.Session || _state != RdpClientState.Connected) return false;
                _skyOwner = owner;
                return true;
            }
        }

        internal void EndProbe(object owner)
        {
            lock (_gate) if (ReferenceEquals(_skyOwner, owner)) _skyOwner = null;
        }

        internal bool SubmitProbe(object owner, SkyDesktop desktop, CancellationToken stop, Func<int, bool> enqueue)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_skyOwner, owner) || owner == null || !ReferenceEquals(desktop, _skyDesktop) ||
                    _state != RdpClientState.Connected || _session != desktop.Session || _disconnectRequested || stop.IsCancellationRequested)
                    return false;
                return enqueue(desktop.Session);
            }
        }

        /// <summary>注入鼠标事件（flags 取 YcnPtrFlags）。</summary>
        public bool SendMouse(uint flags, ushort x, ushort y)
        {
            lock (_gate)
            {
                // Never swallow a release from a preceding manual gesture.
                if (_skyOwner != null && flags is not (0x1000 or 0x2000 or 0x4000)) return false;
                bool release = flags is 0x1000 or 0x2000 or 0x4000;
                if (InputTarget is { } target && CodexObservationGuard.InControl(target) &&
                    !(release && _gestureHeld.Contains(-((int)flags & 0x7000)))) return false;
                InputStarting?.Invoke();
                if (!AdmitManual(release)) return false;
                bool ok = CheckNativeEnqueue(RdpNativeInterop.ycn_rdp_send_mouse(_session, flags, x, y), _mouseEnqueue) == 0;
                FinishManual(-((int)flags & 0x7000), !release, ok);
                return ok;
            }
        }

        /// <summary>注入键盘事件（VSC 扫描码；扩展键如方向键/Right Ctrl 传 extended=true）。</summary>
        public bool SendKey(bool down, bool extended, ushort scancode) => SendKeyRc(down, extended, scancode) == 0;

        /// <summary>注入键盘事件并返回原生返回码（诊断用）。</summary>
        public int SendKeyRc(bool down, bool extended, ushort scancode)
        {
            lock (_gate)
            {
                if (InputTarget is { } target && CodexObservationGuard.InControl(target) &&
                    (down || !_gestureHeld.Contains(scancode + (extended ? 65536 : 0)))) return -8;
                InputStarting?.Invoke();
                if (_skyOwner != null && down) return -8;
                if (!AdmitManual(!down)) return -8;
                int rc = CheckNativeEnqueue(RdpNativeInterop.ycn_rdp_send_key(_session, down ? 1 : 0, extended ? 1 : 0, scancode),
                    down ? _keyDownEnqueue : _keyUpEnqueue);
                FinishManual(scancode + (extended ? 65536 : 0), down, rc == 0);
                return rc;
            }
        }

        /// <summary>
        /// 把本机键盘 toggle 状态（NumLock/CapsLock/ScrollLock）同步给服务器。
        ///
        /// 为什么必须有：小键盘 0-9 与 Insert/Home/PgUp/End/PgDn/方向键在 Set1 里**共用扫描码**
        /// （Numpad1 与 End 同为 0x4F），只靠 extended 位 + **服务器侧** NumLock 区分。
        /// 服务器不知道本机锁状态时只能按自己那份解释 —— 本机 NumLock 开、服务器关，
        /// 用户按小键盘 1 就变成按 End，光标乱跳。mstsc / xfreerdp 都会发这个同步事件。
        ///
        /// 幂等；连接未就绪返回 false（不抛）。
        /// </summary>
        public bool SyncKeyboardState()
            => SyncKeyboardState(KeyboardToggleState.SnapshotLocal());

        /// <summary>按给定锁状态同步（测试/重连复用；未连接时返回 false）。</summary>
        public bool SyncKeyboardState(KeyboardToggleState state)
        {
            lock (_gate)
            {
                if (InputTarget is { } target && CodexObservationGuard.InControl(target)) return false;
                if (_skyOwner != null) { InputStarting?.Invoke(); return false; }
                return _session > 0 && CheckNativeEnqueue(RdpNativeInterop.ycn_rdp_send_keyboard_sync(_session, state.ToWireFlags()), _syncEnqueue) == 0;
            }
        }

        private int CheckNativeEnqueue(int code, FailureLog.RepeatedStatus diagnostics)
        {
            if (code == 0 || code is not (-4 or -8) || State == RdpClientState.Connected)
                diagnostics.Observe(code, DiagnosticChannelId);
            return code;
        }

        private void QueueEnqueueDiagnosticsEnd() => ThreadPool.UnsafeQueueUserWorkItem(static client =>
        {
            client._mouseEnqueue.End();
            client._keyDownEnqueue.End();
            client._keyUpEnqueue.End();
            client._syncEnqueue.End();
            client._outputModeEnqueue.End();
        }, this, preferLocal: false);

        internal static bool TryParseNativeSendDiagnostic(string? text, out string operation, out int code, out int count, out bool recovered)
        {
            operation = string.Empty;
            code = count = 0;
            recovered = false;
            if (text is not { Length: > 0 and <= 40 }) return false;
            var fields = text.Split(' ');
            if (fields.Length != 4 || fields[1] is not ("0" or "1" or "2") ||
                !uint.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var raw) ||
                !int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out count) || count <= 0) return false;
            if (fields[0] == "4" && fields[1] == "2" && raw == 0)
            {
                operation = "rdp-input.discarded-on-disconnect";
                return true;
            }
            if (fields[0] == "19" && fields[1] == "2" && raw == 0)
            {
                operation = "rdp-native.deferred-send-diagnostic-overflow";
                return true;
            }
            var singleFailure = fields[1] == "0" && count == 1;
            var stage = fields[0] switch
            {
                "0" => "rdp-input.send-keyboard-sync",
                "1" => "rdp-input.send-pointer",
                "2" => "rdp-input.send-key-down",
                "3" => "rdp-input.send-key-up",
                "5" => "rdp-graphics.send-output-clip",
                "6" => "rdp-graphics.send-output-stop",
                "7" => "rdp-graphics.send-output-full",
                "8" => "rdp-graphics.send-idr-suppress",
                "9" => "rdp-graphics.send-idr-resume",
                "10" => "rdp-graphics.send-refresh",
                "11" => "rdp-graphics.send-idr-refresh",
                "12" => "rdp-graphics.send-initial-refresh",
                "13" => "rdp-graphics.send-frame-ack",
                "14" => "rdp-graphics.send-released-frame-ack",
                "15" => "rdp-graphics.send-heartbeat-frame-ack",
                "16" => "rdp-graphics.wake-refresh",
                "17" => "rdp-graphics.wake-output-mode",
                "18" => "rdp-graphics.wake-fault",
                "20" when singleFailure => "rdp-native.event-loop-connect",
                "21" when singleFailure => "rdp-native.event-loop-event-handles",
                "22" when singleFailure => "rdp-native.event-loop-wait",
                "23" when singleFailure => "rdp-native.event-loop-graphics-fault",
                "24" when singleFailure => "rdp-native.event-loop-keyframe-timeout",
                "25" when singleFailure => "rdp-native.event-loop-transport",
                "26" when singleFailure => "rdp-native.connect-setup-pre-context",
                "27" when singleFailure => "rdp-native.connect-setup-pre-setting",
                "28" when singleFailure => "rdp-native.connect-setup-channel-context",
                "29" when singleFailure => "rdp-native.connect-setup-channel-setting",
                "30" when singleFailure => "rdp-native.connect-setup-subscribe-channels",
                "31" when singleFailure => "rdp-native.connect-setup-load-addins",
                "32" when singleFailure => "rdp-native.connect-setup-post-context",
                "33" when singleFailure => "rdp-native.connect-setup-gdi",
                "34" when singleFailure => "rdp-graphics.attach-missing-interface",
                "35" when singleFailure => "rdp-graphics.attach-missing-gdi",
                "36" when singleFailure => "rdp-graphics.attach-initialize-pipeline",
                "37" when singleFailure => "rdp-graphics.attach-allocate-avc444-gpu",
                "38" when singleFailure => "rdp-graphics.probe-rdpgfx-entry",
                "39" when singleFailure => "rdp-graphics.probe-drdynvc-entry",
                "40" when singleFailure => "rdp-native.connect-setup-credential-arguments",
                "41" when singleFailure => "rdp-native.connect-setup-credential-allocation",
                "42" when singleFailure => "rdp-native.connect-setup-certificate-rejected",
                "43" when singleFailure => "rdp-native.avc444-update",
                "44" when singleFailure => "rdp-native.avc444-publish",
                "45" when singleFailure => "rdp-native.avc444-present",
                "46" when singleFailure => "rdp-native.gfx-end-frame",
                "47" when singleFailure => "rdp-native.gfx-end-frame-exception",
                "48" when singleFailure => "rdp-native.gfx-surface-command",
                "49" when singleFailure => "rdp-native.gfx-surface-callback-missing",
                "50" when singleFailure => "rdp-native.gfx-surface-command-invalid",
                _ => null,
            };
            if (stage is null) return false;
            code = unchecked((int)raw);
            recovered = fields[1] == "1";
            operation = stage + (recovered ? "-recovered" : fields[1] == "2" ? "-ended" : string.Empty);
            return true;
        }

        private void QueueNativeLog(string operation, int code, int count, FailureLog.Level level, Exception? error = null)
        {
            bool schedule;
            lock (_nativeLogGate)
                schedule = EnqueueNativeLogLocked(new(operation, code, count, level, error));
            ScheduleNativeLog(schedule);
        }

        private bool EnqueueNativeLogLocked(NativeLogEntry record)
        {
            if (_nativeLog.Count == NativeLogCapacity)
            {
                _nativeLog.Dequeue();
                if (_nativeLogOverflow < int.MaxValue) _nativeLogOverflow++;
            }
            _nativeLog.Enqueue(record);
            if (_nativeLogScheduled) return false;
            _nativeLogScheduled = true;
            return true;
        }

        private void ScheduleNativeLog(bool schedule)
        {
            if (schedule) ThreadPool.UnsafeQueueUserWorkItem(static client => client.FlushNativeLog(), this, preferLocal: false);
        }

        private void FlushNativeLog()
        {
            while (true)
            {
                NativeLogEntry record;
                int dropped;
                lock (_nativeLogGate)
                {
                    if (!_nativeLog.TryDequeue(out record)) { _nativeLogScheduled = false; return; }
                    dropped = _nativeLogOverflow;
                    _nativeLogOverflow = 0;
                }
                if (dropped != 0) FailureLog.Write("rdp-native.callback-diagnostic-overflow", correlation: DiagnosticChannelId, observations: dropped);
                FailureLog.WriteAt(record.At, record.Operation, record.Error, correlation: DiagnosticChannelId, code: record.Code,
                    level: record.Level, observations: record.Count);
            }
        }

        /// <summary>
        /// 本机静音 / 取消静音（远端照常发声，只是本机不放）。
        /// 立即生效、不需要重连；原生侧对 rdpsnd 设备的 SetVolume 做了链式挂钩，
        /// 静音态下服务器下发的音量 PDU 也盖不掉。只影响**本会话**，不波及其他通道。
        /// rdpsnd 通道还没连上时也安全（连上后原生侧会自动装钩子）。
        /// </summary>
        /// <remarks>
        /// ⚠️ 语义是「**意图已被接受**」，不是「已经生效」：会话还没建立（session == 0）时
        /// 原生必然拒绝，这里把意图记进 <see cref="_requestedMuted"/>，等 Connected 补发。
        /// 调用方不要拿返回值当成"现在真的静音了"。
        /// </remarks>
        public bool SetMuted(bool muted)
        {
            _requestedMuted = muted;

            var session = _session;
            if (session <= 0)
            {
                return true; // 会话还没建立：记下意图，连上后补发（见 _onConnected）
            }

            return ApplyNativeMute(session, muted, muted ? "rdp-native.set-mute" : "rdp-native.clear-mute");
        }

        private bool ApplyNativeMute(int session, bool muted, string operation)
        {
            try
            {
                var result = RdpNativeInterop.ycn_rdp_set_muted(session, muted ? 1 : 0);
                if (result == 0) return true;
                FailureLog.Write(operation, correlation: DiagnosticChannelId, code: result);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                FailureLog.Write(operation, ex, DiagnosticChannelId);
            }
            return false;
        }

        /// <summary>
        /// 最近一次下发的静音意图（含**尚未生效**的，例如建连前设的那次）。
        /// 诊断/自检用：与 <see cref="IsMuted"/>（原生真实标志）不一致就说明存在漏发。
        /// </summary>
        public bool RequestedMuted => _requestedMuted;

        /// <summary>原生侧当前静音标志。会话尚未建立时返回最近一次下发的意图。</summary>
        public bool IsMuted
        {
            get
            {
                var session = _session;
                if (session <= 0)
                {
                    return _requestedMuted;
                }

                var rc = RdpNativeInterop.ycn_rdp_get_muted(session);
                return rc == 1;
            }
        }

        public static string GetLastError(int session)
        {
            var buf = new byte[512];
            RdpNativeInterop.ycn_rdp_last_error(session, buf, (UIntPtr)buf.Length);
            return System.Text.Encoding.UTF8.GetString(buf).TrimEnd('\0');
        }

        // ---------------- 画面消费者引用计数（不可见即停解码） ----------------

        /// <summary>
        /// 当前挂着本会话画面的视图数。0 表示没有任何地方需要这些帧。
        ///
        /// <para>为什么按引用计数：同一会话会在页面、全屏窗口、弹出窗口之间交接。
        /// 交接顺序不确定（新视图先挂上、旧视图后摘下，或反之），只有计数能避免
        /// 中间那一瞬被误判成「没人看」而白停一次。</para>
        /// </summary>
        private int _frameConsumers;

        /// <summary>最近一次下发给原生层的暂停状态（诊断用）。</summary>
        private volatile bool _decodePaused;

        /// <summary>本会话是否已因「无消费者」而暂停解码（诊断用）。</summary>
        public bool DecodePaused => _decodePaused;

        /// <summary>
        /// 有一个视图开始使用本会话的画面。第一个消费者出现时恢复解码。
        ///
        /// <para>恢复由原生层在下一帧到达时请求全帧刷新 —— 暂停期间丢掉的 P 帧
        /// 已经让参考链断裂，不刷新会花屏。</para>
        /// </summary>
        public void AddFrameConsumer()
        {
            if (System.Threading.Interlocked.Increment(ref _frameConsumers) != 1)
            {
                return;
            }

            ApplyDecodePause();
        }

        /// <summary>一个视图不再使用本会话的画面。最后一个消费者离开时暂停解码。</summary>
        public void RemoveFrameConsumer()
        {
            if (System.Threading.Interlocked.Decrement(ref _frameConsumers) != 0)
            {
                return;
            }

            ApplyDecodePause();
        }

        /// <summary>
        /// 把「有没有消费者」应用到原生层。
        ///
        /// <para>会话还没建起来时只记状态：<c>_session == 0</c> 时原生侧无从定位连接，
        /// 建连回调里会再调一次本方法。</para>
        ///
        /// <para>优先读取原生应用结果，并记录调用失败。</para>
        /// </summary>
        private void ApplyDecodePause()
        {
            var paused = System.Threading.Volatile.Read(ref _frameConsumers) == 0;
            var session = System.Threading.Volatile.Read(ref _session);
            if (session == 0)
            {
                _decodePaused = paused;
                return;
            }

            try
            {
                var result = RdpNativeInterop.SetSessionDecodePaused(session, paused, DiagnosticChannelId);
                if (result == 0 && System.Threading.Volatile.Read(ref _session) == session) _decodePaused = paused;
                else if (result != 0 && (result is not (-4 or -8) || State == RdpClientState.Connected))
                    QueueNativeLog("rdp-native.session-decode-pause-rejected", result, 1, FailureLog.Level.Warning);
            }
            catch (Exception error)
            {
                QueueNativeLog("rdp-native.session-decode-pause-call", session, 1, FailureLog.Level.Error, error);
            }
        }

        /// <summary>
        /// 显存直传桥接器（仅 client_mode = direct_gpu 时挂载；以 IDisposable 持有，
        /// 避免 RdpEmbeddedClient 耦合 D3D11/WinUI 渲染类型，保持 DecodeChecks 独立编译）。
        /// </summary>
        public IDisposable? DirectBridge { get; set; }

        /// <summary>为显存直传裁剪 RDP 图形或恢复全屏输出。</summary>
        public bool SetSuppressOutput(bool suppress)
        {
            var session = System.Threading.Volatile.Read(ref _session);
            if (session == 0) return false;
            // CLIP keeps remote desktop updates available to WGC while the native client skips decode.
            int mode = suppress ? 0 : 1;
            return CheckNativeEnqueue(RdpNativeInterop.ycn_rdp_suppress_output(session, mode), _outputModeEnqueue) == 0;
        }

        public void Dispose()
        {
            DirectBridge?.Dispose();
            DirectBridge = null;
            Disconnect();
        }
    }

    /// <summary>
    /// 帧阶段计时窗口聚合（RdpView 每 5 秒诊断日志用）。
    ///
    /// 放在这里是因为纯 .NET、无 XAML/Vortice 依赖，DecodeChecks 可直接链接本文件测试。
    /// 所有 Record/TakeSnapshot 都由 UI 线程调用（OnPresentTick 及其 await 续体），
    /// 所以热路径只用普通 long 累加，不做逐字段原子操作；Stopwatch 只读时间戳，不逐帧分配。
    /// ⚠️ 如果将来真的跨线程调用：TakeSnapshot 是逐字段拷贝+清零，不是跨字段原子快照，
    /// 恰在窗口边界的帧可能被算到相邻窗口（或 count/bytes 落在不同窗口），但单帧计时本身不受影响。
    /// </summary>
    internal sealed class RdpFramePhaseStats
    {
        private RdpPhaseTotals _grab;
        private RdpPhaseTotals _d3d;
        private RdpPhaseTotals _softCommit;
        private RdpPhaseTotals _softAwait;
        private RdpPhaseTotals _tick;
        private long _d3dFailures;
        private long _lastResolution = -1; // (width << 32) | height；-1 = 尚未抓到帧
        private uint _lastStride;
        private int _resolutionChanges;

        public void RecordGrab(long elapsedTicks, uint width, uint height, uint stride)
        {
            _grab.Add(elapsedTicks, (long)stride * height);
            var packed = ((long)width << 32) | height;
            if (_lastResolution >= 0 && _lastResolution != packed)
            {
                _resolutionChanges++;
            }
            _lastResolution = packed;
            _lastStride = stride;
        }

        /// <summary>
        /// D3D Present 无论成功失败都计时；失败时 bytes=0 并单独计失败次数，
        /// 避免只采样成功路径把慢失败从 avg/max 里过滤掉。
        /// </summary>
        public void RecordD3D(long elapsedTicks, uint width, uint height, uint stride, bool uploaded)
        {
            _d3d.Add(elapsedTicks, uploaded ? (long)stride * height : 0);
            if (!uploaded)
            {
                _d3dFailures++;
            }
        }

        public void RecordSoftCommit(long elapsedTicks, uint width, uint height, uint stride) =>
            _softCommit.Add(elapsedTicks, (long)stride * height);

        public void RecordSoftAwait(long elapsedTicks) => _softAwait.Add(elapsedTicks, 0);

        public void RecordTick(long elapsedTicks) => _tick.Add(elapsedTicks, 0);

        public void Reset()
        {
            _grab = default;
            _d3d = default;
            _softCommit = default;
            _softAwait = default;
            _tick = default;
            _d3dFailures = 0;
            _lastResolution = -1;
            _lastStride = 0;
            _resolutionChanges = 0;
        }

        /// <summary>
        /// 取走当前窗口并清零计数。仅每 5 秒由 UI 线程调用一次；分辨率/stride 是
        /// 最近一次成功抓帧的真实值（本窗没抓到帧时沿用上一次），字节数按每帧 stride*height 累加。
        /// </summary>
        public RdpFramePhaseSnapshot TakeSnapshot(long elapsedMs)
        {
            var packed = _lastResolution;
            var snapshot = new RdpFramePhaseSnapshot
            {
                ElapsedMs = elapsedMs,
                Grab = _grab,
                D3D = _d3d,
                SoftCommit = _softCommit,
                SoftAwait = _softAwait,
                Tick = _tick,
                Width = packed >= 0 ? (uint)(packed >> 32) : 0u,
                Height = packed >= 0 ? (uint)(packed & 0xFFFFFFFFL) : 0u,
                Stride = _lastStride,
                ResolutionChanges = _resolutionChanges,
                D3DFailures = _d3dFailures,
            };

            _grab = default;
            _d3d = default;
            _softCommit = default;
            _softAwait = default;
            _tick = default;
            _d3dFailures = 0;
            _resolutionChanges = 0;
            return snapshot;
        }
    }

    /// <summary>一个阶段的累加器：次数/总 ticks/最大 ticks/字节。只在 UI 线程读写。</summary>
    internal struct RdpPhaseTotals
    {
        public long Count;
        public long Ticks;
        public long MaxTicks;
        public long Bytes;

        public readonly double AverageMs =>
            Count > 0 ? Ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / Count : 0;

        public readonly double MaxMs => MaxTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        public void Add(long ticks, long bytes)
        {
            Count++;
            Ticks += ticks;
            if (ticks > MaxTicks)
            {
                MaxTicks = ticks;
            }
            Bytes += bytes;
        }

        public readonly double BytesPerSecond(long elapsedMs) =>
            elapsedMs > 0 ? Bytes * 1000.0 / elapsedMs : 0;
    }

    /// <summary>RdpFramePhaseStats 的一次 5 秒窗口快照（值对象，每 5 秒才创建）。</summary>
    internal struct RdpFramePhaseSnapshot
    {
        public long ElapsedMs;
        public RdpPhaseTotals Grab;
        public RdpPhaseTotals D3D;
        public RdpPhaseTotals SoftCommit;
        public RdpPhaseTotals SoftAwait;
        public RdpPhaseTotals Tick;
        public uint Width;
        public uint Height;
        public uint Stride;
        public int ResolutionChanges;
        public long D3DFailures;
    }
}
