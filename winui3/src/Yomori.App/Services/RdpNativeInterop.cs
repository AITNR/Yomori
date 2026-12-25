// Yomori.RdpNative 的 C# P/Invoke 声明（对应 src/Yomori.RdpNative/ycn_rdp.h）
// 纯 .NET，无 WinUI 依赖 —— _smoke 直接链入做「C ABI 签名一致性断言」（计划书 M1 验收）。
//
// 线程模型（见 ycn_rdp.h 头注释）：
//   - on_* 回调全部在原生事件循环线程触发，C# 侧必须自行调度回 UI 线程；
//   - 回调里禁止调用 ycn_rdp_disconnect（死锁）；
//   - ycn_rdp_grab_frame 返回的指针必须立即拷贝，下一次 grab / disconnect 后失效。
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services
{
    /// <summary>连接参数（ycn_rdp_params，平铺布局，与 C 端 StructLayout 对齐）。</summary>
    /// <remarks>
    /// <para>⚠️ 每个 <c>string</c> 字段都必须显式声明 <see cref="UnmanagedType.LPUTF8Str"/>。</para>
    /// <para>C 侧声明是 <c>const char*</c>、注释约定 UTF-8；而 .NET 默认按**ANSI 代码页**封送
    /// 字符串（中文系统上是 GBK）。非 ASCII 的主机名、用户名、域、密码会因此变成另一串字节，
    /// 表现是「认证失败」而不是「编码错误」，极难查（2026-10-26 检查记录 P2）。</para>
    /// <para>声明成 LPUTF8Str 不改变结构体大小（仍是一个指针），所以 ABI 断言不受影响。</para>
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    internal struct YcnRdpParams
    {
        [MarshalAs(UnmanagedType.LPUTF8Str)]
        public string Host;            /* "127.0.0.1" */
        public ushort Port;            /* 0 = 3389 */
        [MarshalAs(UnmanagedType.LPUTF8Str)]
        public string Username;
        [MarshalAs(UnmanagedType.LPUTF8Str)]
        public string Domain;          /* 可 null */
        [MarshalAs(UnmanagedType.LPUTF8Str)]
        public string Password;        /* 来自 RdpCredentialStore.CredRead */
        public uint DesktopWidth;      /* 0 = 1280 */
        public uint DesktopHeight;     /* 0 = 720 */
        public uint ColorDepth;        /* 0 = 32 */
        public int UseNla;             /* -1 自动 / 0 禁 / 1 强制 */
        public int AllowSelfsigned;    /* 1 = 放行自签证书（指纹 UI 是 M6） */
        public int EnableAudio;        /* 1 = 远端声音在本机播放（rdpsnd） */
        public int UseGfx;             /* 1 = GFX 全帧管线（M6，撕裂根治） */
    }

    /// <summary>回调委托（命名空间级，供 interop 与消费方共用；Cdecl 必须与 C 端一致）。</summary>
    /// <remarks>
    /// 带 <c>string</c> 的两个回调同样要写明 UTF-8：原生层给的是 <c>const char*</c>（UTF-8），
    /// 不声明的话中文错误详情会按 ANSI 解出来变成乱码。
    /// </remarks>
    internal static class YcnCallbacks
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void OnConnected(IntPtr user, int session, uint width, uint height);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void OnFrameReady(IntPtr user, int session, uint width, uint height, uint stride);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void OnDesktopResize(IntPtr user, int session, uint width, uint height);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void OnDisconnected(IntPtr user, int session, int reason, [MarshalAs(UnmanagedType.LPUTF8Str)] string detail);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void OnError(IntPtr user, int session, int code, [MarshalAs(UnmanagedType.LPUTF8Str)] string message);
    }

    /// <summary>回调表（ycn_rdp_callbacks）。全部可为 null。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct YcnRdpCallbacks
    {
        public YcnCallbacks.OnConnected Connected;
        public YcnCallbacks.OnFrameReady FrameReady;
        public YcnCallbacks.OnDesktopResize DesktopResize;
        public YcnCallbacks.OnDisconnected Disconnected;
        public YcnCallbacks.OnError Error;
    }

    /// <summary>断开原因（on_disconnected 的 reason 参数）。</summary>
    internal static class YcnDisconnectReason
    {
        public const int Local = 1;   // 本端主动 ycn_rdp_disconnect
        public const int Remote = 2;  // 服务器/网络侧断开
        public const int Error = 3;   // 协议层错误
    }

    /// <summary>ycn_rdp_connect_ex 的 decode_policy 取值（冻结契约）。</summary>
    internal static class YcnDecodePolicies
    {
        public const uint LegacyNonAvc = 0;
        public const uint AutoHardwarePreferred = 1;
        public const uint SoftwareAvc = 2;
    }

    /// <summary>ycn_rdp_connect_ex2 的 graphics_options 位（与 ycn_rdp.h 同值）。</summary>
    internal static class YcnGfxOptions
    {
        public const uint None = 0;

        /// <summary>AVC444 低色度：只解主流并直接 YUV420→BGRA，跳过 aux 与色度重建。
        /// 协议仍是 AVC444，带宽不降；色度-only 更新的区域保留旧颜色。</summary>
        public const uint LowChromaAvc444 = 1u << 0;
        public const uint Avc444Direct = 1u << 1;
    }

    /// <summary>ycn_rdp_decode_capabilities 的位定义。</summary>
    [Flags]
    internal enum YcnDecodeCapabilities : uint
    {
        None = 0,
        AvcDecode = 1u << 0,
        HardwareDiagnostics = 1u << 1,
        HardwareCompiled = 1u << 2,
        /// <summary>上游补丁已编入：支持 AVC444 低色度模式（connect_ex2）。</summary>
        Avc444LowChroma = 1u << 3,
        Avc444Direct = 1u << 4,
    }

    /// <summary>P/Invoke 入口（签名与 ycn_rdp.h 冻结版一致，勿单独改动）。</summary>
    internal static class RdpNativeInterop
    {
        private const string Lib = "ycn_rdp";
        private const CallingConvention CC = CallingConvention.Cdecl;

        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_connect(ref YcnRdpParams parameters, ref YcnRdpCallbacks callbacks, IntPtr user);

        // 新入口必须通过版本/能力探测后才可调用。旧 DLL 没有这些导出时，
        // 上面的 ycn_rdp_connect 仍是完整、可用的回退入口；不能给旧参数结构追加字段。
        [DllImport(Lib, CallingConvention = CC, EntryPoint = "ycn_rdp_connect_ex")]
        internal static extern int ycn_rdp_connect_ex(ref YcnRdpParams parameters, ref YcnRdpCallbacks callbacks, IntPtr user, uint decodePolicy);

        // 带 graphics 选项的入口。只有能力位确认后才调用；不支持时必须当作「未启用」，
        // 不能静默忽略选项继续按已开启处理。
        [DllImport(Lib, CallingConvention = CC, EntryPoint = "ycn_rdp_connect_ex2")]
        internal static extern int ycn_rdp_connect_ex2(ref YcnRdpParams parameters, ref YcnRdpCallbacks callbacks, IntPtr user, uint decodePolicy, uint gfxOptions);

        [DllImport(Lib, CallingConvention = CC)]
        internal static extern int ycn_rdp_avc444_present_v1(int session, ref IntPtr presenter, out IntPtr swapChain, out uint width, out uint height);
        [DllImport(Lib, CallingConvention = CC)]
        internal static extern unsafe int ycn_rdp_avc444_present_sample_v1(int session, ref IntPtr presenter,
            out IntPtr swapChain, out uint width, out uint height, ulong sampleTicket, ulong sampleAfter,
            byte* sampleLuma, uint sampleCapacity, out ulong sampleTick);

        [DllImport(Lib, CallingConvention = CC)]
        internal static extern void ycn_rdp_avc444_release_v1(IntPtr presenter);

        [DllImport(Lib, CallingConvention = CC)]
        internal static extern void ycn_rdp_avc444_disable_v1(int session);

        [DllImport(Lib, CallingConvention = CC)]
        internal static extern int ycn_rdp_avc444_active_v1(int session);

        [DllImport(Lib, CallingConvention = CC)]
        internal static extern int ycn_rdp_suppress_output(int session, int allow);
        [DllImport(Lib, CallingConvention = CC, EntryPoint = "ycn_rdp_decode_api_version")]
        private static extern uint ycn_rdp_decode_api_version();
        [DllImport(Lib, CallingConvention = CC, EntryPoint = "ycn_rdp_decode_capabilities")]
        private static extern uint ycn_rdp_decode_capabilities();

        [DllImport(Lib, CallingConvention = CC)] private static extern void ycn_rdp_disconnect(int session);
        [DllImport(Lib, CallingConvention = CC)]
        private static extern void ycn_rdp_disconnect_with_diagnostics_v1(int session, out DisconnectDiagnostics diagnostics);

        [DllImport(Lib, CallingConvention = CC)]
        private static extern int ycn_rdp_get_teardown_diagnostics_v1(int session, out TeardownDiagnostics diagnostics);

        [StructLayout(LayoutKind.Sequential)]
        internal struct TeardownDiagnostics
        {
            public uint Stage;
            public uint ElapsedMs;
            public uint Flags;
            public uint AbortError;
            public uint DisconnectError;
            public uint CloseStopError;
            public uint CloseInputError;
            public uint CloseThreadError;
        }

        [DllImport(Lib, CallingConvention = CC)]
        private static extern void ycn_rdp_get_connect_diagnostics_v1(out ConnectDiagnostics diagnostics);

        [StructLayout(LayoutKind.Sequential)]
        internal struct ConnectDiagnostics
        {
            public uint Stage;
            public uint Code;
            public uint CloseStopError;
            public uint CloseInputError;
            public uint WinsockCleanupError;
        }

        private static int _legacyConnectDiagnostics;

        internal static void ReportConnectFailure(string correlation)
        {
            if (Volatile.Read(ref _legacyConnectDiagnostics) != 0) return;
            try
            {
                ycn_rdp_get_connect_diagnostics_v1(out var diagnostics);
                if (ConnectFailureOperation(diagnostics.Stage) is { } operation)
                    FailureLog.Write(operation, correlation: correlation, code: unchecked((int)diagnostics.Code));
                ReportCleanup("rdp-native.connect-close-stop", diagnostics.CloseStopError);
                ReportCleanup("rdp-native.connect-close-input", diagnostics.CloseInputError);
                ReportCleanup("rdp-native.connect-winsock-cleanup", diagnostics.WinsockCleanupError);
            }
            catch (EntryPointNotFoundException error)
            {
                if (Interlocked.Exchange(ref _legacyConnectDiagnostics, 1) == 0)
                    FailureLog.Write("rdp-native.connect-diagnostics-legacy-abi", error, correlation, level: FailureLog.Level.Info);
            }
            catch (Exception error) { FailureLog.Write("rdp-native.read-connect-diagnostics", error, correlation); }

            void ReportCleanup(string operation, uint code)
            {
                if (code != 0) FailureLog.Write(operation, correlation: correlation, code: unchecked((int)code));
            }
        }

        internal static string? ConnectFailureOperation(uint stage) => stage switch
        {
            0 => null,
            1 => "rdp-native.connect-invalid-arguments",
            2 => "rdp-native.connect-invalid-decode-policy",
            3 => "rdp-native.connect-invalid-graphics-options",
            4 => "rdp-native.connect-session-capacity",
            5 => "rdp-native.connect-session-ids",
            6 => "rdp-native.connect-winsock-startup",
            7 => "rdp-native.connect-openssl-module-path",
            8 => "rdp-native.connect-openssl-crt-environment",
            9 => "rdp-native.connect-openssl-win32-environment",
            10 => "rdp-native.connect-addin-provider",
            11 => "rdp-native.connect-init-once",
            12 => "rdp-native.connect-create-instance",
            13 => "rdp-native.connect-create-context",
            14 => "rdp-native.connect-setting-rejected",
            15 => "rdp-native.connect-create-stop-event",
            16 => "rdp-native.connect-create-input-event",
            17 => "rdp-native.connect-create-worker",
            _ => "rdp-native.connect-unknown-stage",
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct DisconnectDiagnostics
        {
            public uint DuplicateThreadError;
            public uint DuplicateStopError;
            public uint SignalStopError;
            public uint WaitResult;
            public uint WaitError;
            public uint CloseThreadError;
            public uint CloseStopError;
        }

        private static int _legacyDisconnect;
        private static int _legacyTeardownDiagnostics;

        internal static void Disconnect(int session, string? correlation = null)
        {
            var id = correlation ?? session.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                if (Volatile.Read(ref _legacyDisconnect) == 0)
                {
                    try
                    {
                        ycn_rdp_disconnect_with_diagnostics_v1(session, out var diagnostics);
                        Report("rdp-native.disconnect-duplicate-thread", diagnostics.DuplicateThreadError);
                        Report("rdp-native.disconnect-duplicate-stop", diagnostics.DuplicateStopError);
                        Report("rdp-native.disconnect-signal-stop", diagnostics.SignalStopError);
                        if (diagnostics.WaitResult == 258)
                            Report("rdp-native.disconnect-wait-timeout", diagnostics.WaitResult);
                        else if (diagnostics.WaitResult != 0)
                            Report("rdp-native.disconnect-wait-failed", diagnostics.WaitError != 0 ? diagnostics.WaitError : diagnostics.WaitResult);
                        Report("rdp-native.disconnect-close-thread", diagnostics.CloseThreadError);
                        Report("rdp-native.disconnect-close-stop", diagnostics.CloseStopError);
                        return;
                    }
                    catch (EntryPointNotFoundException)
                    {
                        if (Interlocked.Exchange(ref _legacyDisconnect, 1) == 0)
                            FailureLog.Write("rdp-native.disconnect-legacy-abi", correlation: id, level: FailureLog.Level.Info);
                    }
                }
                ycn_rdp_disconnect(session);
            }
            catch (Exception error)
            {
                FailureLog.Write("rdp-native.disconnect-call", error, id);
                throw;
            }

            void Report(string operation, uint error)
            {
                if (error != 0) FailureLog.Write(operation, correlation: id, code: unchecked((int)error));
            }
        }

        internal static void ObserveTeardown(int session, string correlation)
        {
            if (session <= 0 || Volatile.Read(ref _legacyTeardownDiagnostics) != 0) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    await TrackTeardownAsync(session, correlation, () =>
                    {
                        var status = ycn_rdp_get_teardown_diagnostics_v1(session, out var diagnostics);
                        return (status, diagnostics);
                    }, Task.Delay).ConfigureAwait(false);
                }
                catch (EntryPointNotFoundException error)
                {
                    if (Interlocked.Exchange(ref _legacyTeardownDiagnostics, 1) == 0)
                        FailureLog.Write("rdp-native.teardown-legacy-abi", error, correlation, level: FailureLog.Level.Info);
                }
                catch (Exception error) { FailureLog.Write("rdp-native.read-teardown", error, correlation, session); }
            });
        }

        internal static async Task TrackTeardownAsync(int session, string correlation,
            Func<(int Status, TeardownDiagnostics Diagnostics)> read, Func<int, Task> delay)
        {
            const uint slowMs = 5_000;
            const uint repeatMs = 60_000;
            const uint abortFailed = 1;
            const uint disconnectFailed = 2;
            uint seenFlags = 0;
            uint lastStage = 0;
            uint lastReportAt = 0;
            while (true)
            {
                var (status, diagnostics) = read();
                if (status is not (1 or 2))
                {
                    FailureLog.Write("rdp-native.teardown-snapshot-unavailable", correlation: correlation,
                        code: session, level: FailureLog.Level.Warning);
                    return;
                }

                var newFlags = diagnostics.Flags & ~seenFlags;
                seenFlags |= diagnostics.Flags;
                if ((newFlags & abortFailed) != 0)
                    Report("rdp-native.teardown-abort-connect", diagnostics.AbortError);
                if ((newFlags & disconnectFailed) != 0)
                    Report("rdp-native.teardown-protocol-disconnect", diagnostics.DisconnectError);

                if (status == 2)
                {
                    if (diagnostics.CloseStopError != 0) Report("rdp-native.teardown-close-stop", diagnostics.CloseStopError);
                    if (diagnostics.CloseInputError != 0) Report("rdp-native.teardown-close-input", diagnostics.CloseInputError);
                    if (diagnostics.CloseThreadError != 0) Report("rdp-native.teardown-close-thread", diagnostics.CloseThreadError);
                    if (diagnostics.ElapsedMs >= slowMs)
                        FailureLog.Write("rdp-native.teardown-completed-after-delay", correlation: correlation, code: session,
                            level: FailureLog.Level.Info, elapsedMs: diagnostics.ElapsedMs);
                    return;
                }

                if (diagnostics.ElapsedMs >= slowMs &&
                    (lastReportAt == 0 || diagnostics.Stage != lastStage || diagnostics.ElapsedMs - lastReportAt >= repeatMs))
                {
                    var stage = diagnostics.Stage switch
                    {
                        1 => "notify-disconnected",
                        2 => "wait-references",
                        3 => "protocol-disconnect",
                        4 => "free-gdi",
                        5 => "free-instance",
                        7 => "free-context",
                        8 => "close-handles",
                        9 => "release-gpu",
                        _ => "unknown-stage",
                    };
                    FailureLog.Write("rdp-native.teardown-waiting-" + stage, correlation: correlation, code: session,
                        level: FailureLog.Level.Warning, elapsedMs: diagnostics.ElapsedMs);
                    lastStage = diagnostics.Stage;
                    lastReportAt = diagnostics.ElapsedMs;
                }
                await delay(diagnostics.ElapsedMs < slowMs ? 250 : 5_000).ConfigureAwait(false);

                void Report(string operation, uint code) => FailureLog.Write(operation, correlation: correlation,
                    code: unchecked((int)code), level: FailureLog.Level.Warning, elapsedMs: diagnostics.ElapsedMs);
            }
        }

        [DllImport(Lib, CallingConvention = CC)] private static extern void ycn_rdp_set_decode_paused(int paused);
        [DllImport(Lib, CallingConvention = CC)] private static extern uint ycn_rdp_set_decode_paused_v1(int paused);
        [DllImport(Lib, CallingConvention = CC)] private static extern void ycn_rdp_set_session_decode_paused(int session, int paused);
        [DllImport(Lib, CallingConvention = CC)] private static extern int ycn_rdp_set_session_decode_paused_v1(int session, int paused);

        private static int s_legacyDecodePause;
        private static int s_legacySessionDecodePause;
        private static readonly FailureLog.RepeatedStatus s_decodePauseFailure = new("rdp-native.global-decode-pause");

        internal static void SetGlobalDecodePaused(bool paused)
        {
            var value = paused ? 1 : 0;
            try
            {
                if (Volatile.Read(ref s_legacyDecodePause) == 0)
                {
                    try
                    {
                        s_decodePauseFailure.Observe(unchecked((int)ycn_rdp_set_decode_paused_v1(value)));
                        return;
                    }
                    catch (EntryPointNotFoundException error)
                    {
                        if (Interlocked.Exchange(ref s_legacyDecodePause, 1) == 0)
                            FailureLog.Write("rdp-native.global-decode-pause-legacy-abi", error, level: FailureLog.Level.Info);
                    }
                }
                ycn_rdp_set_decode_paused(value);
            }
            catch (Exception error) when (IsNativeAvailabilityFailure(error))
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-native-interop.set-global-decode-p.83cd54c4", handledRoute: true);
                s_decodePauseFailure.Observe(error.HResult, error: error);
            }
        }

        internal static int SetSessionDecodePaused(int session, bool paused, string correlation)
        {
            var value = paused ? 1 : 0;
            if (Volatile.Read(ref s_legacySessionDecodePause) == 0)
            {
                try { return ycn_rdp_set_session_decode_paused_v1(session, value); }
                catch (EntryPointNotFoundException error)
                {
                    if (Interlocked.Exchange(ref s_legacySessionDecodePause, 1) == 0)
                        FailureLog.Write("rdp-native.session-decode-pause-legacy-abi", error, correlation, level: FailureLog.Level.Info);
                }
            }
            ycn_rdp_set_session_decode_paused(session, value);
            return 0;
        }
        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_send_mouse(int session, uint flags, ushort x, ushort y);
        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_send_key(int session, int down, int extended, ushort scancode);
        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_probe_mouse_v1(int session, uint flags, ushort x, ushort y, long id);
        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_probe_key_v1(int session, int down, int extended, ushort scancode, long id);
        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_probe_read_v1(int session, long cancelThrough, out long id, out long qpc);

        internal static bool HasInputProbe()
        {
            if (!NativeLibrary.TryLoad(Lib, typeof(RdpNativeInterop).Assembly,
                    DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories, out var handle)) return false;
            try
            {
                return NativeLibrary.TryGetExport(handle, nameof(ycn_rdp_probe_read_v1), out _) &&
                       NativeLibrary.TryGetExport(handle, nameof(ycn_rdp_probe_mouse_v1), out _) &&
                       NativeLibrary.TryGetExport(handle, nameof(ycn_rdp_probe_key_v1), out _);
            }
            finally { NativeLibrary.Free(handle); }
        }

        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_send_keyboard_sync(int session, uint flags);
        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_set_muted(int session, int muted);
        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_get_muted(int session);
        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_grab_frame(int session, out uint out_width, out uint out_height, out uint out_stride, out IntPtr out_data);
        [DllImport(Lib, CallingConvention = CC)] internal static extern unsafe int ycn_rdp_copy_frame(int session, byte* dst, uint dst_size, out uint out_width, out uint out_height, out uint out_stride);
        [DllImport(Lib, CallingConvention = CC, EntryPoint = "ycn_rdp_copy_frame_strided")]
        internal static extern unsafe int ycn_rdp_copy_frame_strided(int session, byte* dst, uint dst_size, uint dst_stride, out uint out_width, out uint out_height, out uint out_stride);
        [DllImport(Lib, CallingConvention = CC)] internal static extern uint ycn_rdp_dirty_api_version();
        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_dirty_attach(int session, ulong token);
        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_dirty_detach(int session, ulong token);
        [DllImport(Lib, CallingConvention = CC)] internal static extern unsafe int ycn_rdp_dirty_copy_pending(int session, ulong token, byte* dst, uint dst_size, uint dst_stride, out YcnDirtyFrameInfo info, YcnDirtyRect* rects, uint rect_capacity);
        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_dirty_ack(int session, ulong token, ulong seq);
        [DllImport(Lib, CallingConvention = CC)] internal static extern void ycn_rdp_last_error(int session, [Out] byte[] buf, UIntPtr buflen);
        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_gfx_state(int session, out uint out_dvc_count);
        [DllImport(Lib, CallingConvention = CC)] internal static extern void ycn_rdp_dvc_names(int session, [Out] byte[] buf, UIntPtr buflen);
        [DllImport(Lib, CallingConvention = CC)] internal static extern void ycn_rdp_diag(int session, [Out] byte[] buf, UIntPtr buflen);
        [DllImport(Lib, CallingConvention = CC)] internal static extern IntPtr ycn_rdp_version(); // const char*

        /// <summary>静音链路自验证（本地构造假设备，不依赖服务器推音频）。返回位掩码，31=全过。</summary>
        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_selftest_mute();

        private static readonly object s_decodeProbeGate = new();
        private static bool s_decodeProbeDone;
        private static uint s_decodeApiVersion;
        private static uint s_decodeCapabilities;
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct YcnDirtyRect
        {
            public int X;
            public int Y;
            public uint W;
            public uint H;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct YcnDirtyFrameInfo
        {
            public uint ApiVersion;
            public uint Width;
            public uint Height;
            public uint Stride;
            public uint Kind;
            public uint RectCount;
            public ulong Seq;
            public ulong Token;
        }

        internal const uint DirtyKindEmpty = 0;
        internal const uint DirtyKindBoxes = 1;
        internal const uint DirtyKindFull = 2;
        internal const int ErrDirtyNotAttached = -20;
        internal const int ErrDirtyStaleToken = -21;
        internal const int ErrDirtyStaleSeq = -22;
        private const uint DirtyApiVersion = 1;
        private static readonly object s_dirtyProbeGate = new();
        private static bool s_dirtyProbeDone;
        private static bool s_dirtySupported;
        internal static bool IsNativeAvailabilityFailure(Exception error) =>
            error is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException;

        internal static bool SupportsDirtyApi(string correlation)
        {
            lock (s_dirtyProbeGate)
            {
                if (!s_dirtyProbeDone)
                {
                    try
                    {
                        var version = ycn_rdp_dirty_api_version();
                        s_dirtySupported = version == DirtyApiVersion;
                        if (!s_dirtySupported)
                            FailureLog.Write("rdp-native.probe-dirty-version", correlation: correlation,
                                code: unchecked((int)version), level: FailureLog.Level.Warning);
                    }
                    catch (Exception error) when (IsNativeAvailabilityFailure(error))
                    {
                        s_dirtySupported = false;
                        FailureLog.Write("rdp-native.probe-dirty-api", error, correlation, level: FailureLog.Level.Warning);
                    }
                    s_dirtyProbeDone = true;
                }
                return s_dirtySupported;
            }
        }
        internal static void DisableDirtyApi(string operation, Exception error, string correlation)
        {
            lock (s_dirtyProbeGate)
            {
                if (s_dirtyProbeDone && !s_dirtySupported) return;
                s_dirtyProbeDone = true;
                s_dirtySupported = false;
                FailureLog.Write(operation, error, correlation, level: FailureLog.Level.Warning);
            }
        }
        private static readonly object s_mappedCopyProbeGate = new();
        private static bool s_mappedCopyProbeDone;
        private static bool s_mappedCopySupported;

        /// <summary>新 DLL 是否提供直接写入 D3D staging 的受控导出。结果进程级缓存。</summary>
        internal static bool SupportsMappedFrameCopy(string correlation)
        {
            lock (s_mappedCopyProbeGate)
            {
                if (!s_mappedCopyProbeDone)
                {
                    var handle = IntPtr.Zero;
                    try
                    {
                        if (!NativeLibrary.TryLoad(Lib, out handle))
                            handle = NativeLibrary.Load(Lib, typeof(RdpNativeInterop).Assembly,
                                DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories);
                        s_mappedCopySupported = NativeLibrary.TryGetExport(handle, "ycn_rdp_copy_frame_strided", out _);
                        if (!s_mappedCopySupported)
                            FailureLog.Write("rdp-native.probe-mapped-copy-export", correlation: correlation, level: FailureLog.Level.Warning);
                    }
                    catch (Exception error) when (IsNativeAvailabilityFailure(error) || error is ArgumentException)
                    {
                        s_mappedCopySupported = false;
                        FailureLog.Write("rdp-native.probe-mapped-copy", error, correlation, level: FailureLog.Level.Warning);
                    }
                    finally
                    {
                        if (handle != IntPtr.Zero)
                        {
                            try { NativeLibrary.Free(handle); }
                            catch (Exception error) { FailureLog.Write("rdp-native.release-mapped-copy-probe", error, correlation); }
                        }
                        s_mappedCopyProbeDone = true;
                    }
                }
                return s_mappedCopySupported;
            }
        }

        /// <summary>
        /// 实调用才发现缺导出（探测与实际加载到的 DLL 不一致）时降级缓存：
        /// 下一拍回到托管 byte[] 拷贝，而不是一直把帧丢掉。
        /// </summary>
        internal static void MarkMappedFrameCopyUnsupported(Exception error, string correlation)
        {
            lock (s_mappedCopyProbeGate)
            {
                if (s_mappedCopyProbeDone && !s_mappedCopySupported) return;
                s_mappedCopyProbeDone = true;
                s_mappedCopySupported = false;
                FailureLog.Write("rdp-native.mapped-copy-abi-rejected", error, correlation, level: FailureLog.Level.Warning);
            }
        }

        /// <summary>
        /// 版本化连接入口要求 API 1、AVC 解码和硬件诊断能力。
        /// </summary>
        internal static bool ShouldUseVersionedConnect(uint apiVersion, uint capabilities) =>
            apiVersion == 1
            && (capabilities & (uint)YcnDecodeCapabilities.AvcDecode) != 0
            && (capabilities & (uint)YcnDecodeCapabilities.HardwareDiagnostics) != 0;

        [DllImport(Lib, CallingConvention = CC)]
        private static extern void ycn_rdp_get_decode_probe_diagnostics_v1(out DecodeProbeDiagnostics diagnostics);

        [StructLayout(LayoutKind.Sequential)]
        internal struct DecodeProbeDiagnostics
        {
            public uint InitOnceError;
            public uint ModuleError;
            public uint VersionExportError;
            public uint CapabilitiesExportError;
            public uint PolicyExportError;
            public uint DiagnosticsExportError;
            public uint UpstreamVersion;
            public uint UpstreamCapabilities;
        }

        internal static void ReportDecodeProbeDiagnostics(DecodeProbeDiagnostics diagnostics, string? correlation)
        {
            var failed = false;
            Report("rdp-native.decode-probe-initialize", diagnostics.InitOnceError);
            Report("rdp-native.decode-probe-freerdp-module", diagnostics.ModuleError);
            Report("rdp-native.decode-probe-version-export", diagnostics.VersionExportError);
            Report("rdp-native.decode-probe-capabilities-export", diagnostics.CapabilitiesExportError);
            Report("rdp-native.decode-probe-policy-export", diagnostics.PolicyExportError);
            Report("rdp-native.decode-probe-diagnostics-export", diagnostics.DiagnosticsExportError);
            if (failed) return;
            if (diagnostics.UpstreamVersion != 1)
                FailureLog.Write("rdp-native.decode-probe-upstream-version", correlation: correlation,
                    code: unchecked((int)diagnostics.UpstreamVersion));
            else if (!ShouldUseVersionedConnect(diagnostics.UpstreamVersion, diagnostics.UpstreamCapabilities))
                FailureLog.Write("rdp-native.decode-probe-upstream-capabilities", correlation: correlation,
                    code: unchecked((int)diagnostics.UpstreamCapabilities));

            void Report(string operation, uint code)
            {
                if (code == 0) return;
                failed = true;
                FailureLog.Write(operation, correlation: correlation, code: unchecked((int)code));
            }
        }

        /// <summary>
        /// 探测并记录原生加载异常。结果在进程内缓存，供连接入口决定是否继续。
        /// </summary>
        internal static bool TryProbeDecodeApi(out uint apiVersion, out uint capabilities, string? correlation = null)
        {
            lock (s_decodeProbeGate)
            {
                if (!s_decodeProbeDone)
                {
                    uint version = 0;
                    uint caps = 0;
                    try
                    {
                        version = ycn_rdp_decode_api_version();
                        caps = ycn_rdp_decode_capabilities();
                        if (version == 1 && !ShouldUseVersionedConnect(version, caps))
                        {
                            try
                            {
                                ycn_rdp_get_decode_probe_diagnostics_v1(out var diagnostics);
                                ReportDecodeProbeDiagnostics(diagnostics, correlation);
                            }
                            catch (Exception error) when (IsNativeAvailabilityFailure(error))
                            {
                                FailureLog.Write("rdp-native.read-decode-probe-diagnostics", error, correlation);
                            }
                        }
                    }
                    catch (Exception ex) when (IsNativeAvailabilityFailure(ex))
                    {
                        FailureLog.Write("rdp-native.probe-decode-exports", ex, correlation);
                    }

                    s_decodeApiVersion = version;
                    s_decodeCapabilities = caps;
                    s_decodeProbeDone = true;
                }

                apiVersion = s_decodeApiVersion;
                capabilities = s_decodeCapabilities;
                return ShouldUseVersionedConnect(apiVersion, capabilities);
            }
        }
    }
}
