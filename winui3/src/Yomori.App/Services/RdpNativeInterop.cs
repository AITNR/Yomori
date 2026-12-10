// Yomori.RdpNative 的 C# P/Invoke 声明（对应 src/Yomori.RdpNative/ycn_rdp.h）
// 纯 .NET，无 WinUI 依赖 —— _smoke 直接链入做「C ABI 签名一致性断言」（计划书 M1 验收）。
//
// 线程模型（见 ycn_rdp.h 头注释）：
//   - on_* 回调全部在原生事件循环线程触发，C# 侧必须自行调度回 UI 线程；
//   - 回调里禁止调用 ycn_rdp_disconnect（死锁）；
//   - ycn_rdp_grab_frame 返回的指针必须立即拷贝，下一次 grab / disconnect 后失效。
using System;
using System.Runtime.InteropServices;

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

        [DllImport(Lib, CallingConvention = CC)] internal static extern void ycn_rdp_disconnect(int session);
        [DllImport(Lib, CallingConvention = CC)] internal static extern void ycn_rdp_set_decode_paused(int paused);
        [DllImport(Lib, CallingConvention = CC)] internal static extern void ycn_rdp_set_session_decode_paused(int session, int paused);
        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_send_mouse(int session, uint flags, ushort x, ushort y);
        [DllImport(Lib, CallingConvention = CC)] internal static extern int ycn_rdp_send_key(int session, int down, int extended, ushort scancode);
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
        internal static bool SupportsDirtyApi
        {
            get
            {
                lock (s_dirtyProbeGate)
                {
                    if (!s_dirtyProbeDone)
                    {
                        try { s_dirtySupported = ycn_rdp_dirty_api_version() == DirtyApiVersion; }
                        catch (Exception ex) when (ex is EntryPointNotFoundException || ex is DllNotFoundException || ex is BadImageFormatException)
                        { s_dirtySupported = false; }
                        s_dirtyProbeDone = true;
                    }
                    return s_dirtySupported;
                }
            }
        }
        internal static void DisableDirtyApi()
        {
            lock (s_dirtyProbeGate)
            {
                s_dirtyProbeDone = true;
                s_dirtySupported = false;
            }
        }
        private static readonly object s_mappedCopyProbeGate = new();
        private static bool s_mappedCopyProbeDone;
        private static bool s_mappedCopySupported;

        /// <summary>新 DLL 是否提供直接写入 D3D staging 的受控导出。结果进程级缓存。</summary>
        internal static bool SupportsMappedFrameCopy
        {
            get
            {
                lock (s_mappedCopyProbeGate)
                {
                    if (!s_mappedCopyProbeDone)
                    {
                        var handle = IntPtr.Zero;
                        try
                        {
                            // 先按 P/Invoke 同款默认搜索，再退回程序集目录；打包版与开发版都能命中。
                            var loaded = NativeLibrary.TryLoad(Lib, out handle)
                                         || NativeLibrary.TryLoad(
                                             Lib,
                                             typeof(RdpNativeInterop).Assembly,
                                             DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories,
                                             out handle);
                            s_mappedCopySupported = loaded
                                && NativeLibrary.TryGetExport(handle, "ycn_rdp_copy_frame_strided", out _);
                        }
                        catch (Exception ex) when (ex is DllNotFoundException
                                                   || ex is BadImageFormatException
                                                   || ex is ArgumentException)
                        {
                            s_mappedCopySupported = false;
                        }
                        finally
                        {
                            // TryLoad 成功会多持一次引用；探测完立刻平衡，避免进程寿命内挂一个句柄。
                            if (handle != IntPtr.Zero)
                            {
                                NativeLibrary.Free(handle);
                            }
                        }
                        s_mappedCopyProbeDone = true;
                    }
                    return s_mappedCopySupported;
                }
            }
        }

        /// <summary>
        /// 实调用才发现缺导出（探测与实际加载到的 DLL 不一致）时降级缓存：
        /// 下一拍回到托管 byte[] 拷贝，而不是一直把帧丢掉。
        /// </summary>
        internal static void MarkMappedFrameCopyUnsupported()
        {
            lock (s_mappedCopyProbeGate)
            {
                s_mappedCopyProbeDone = true;
                s_mappedCopySupported = false;
            }
        }

        /// <summary>
        /// 版本化连接入口是否可用。只有 API == 1 且构建同时声明 AVC 解码与真实硬件
        /// 诊断补丁时才走 connect_ex；否则退回旧的非 AVC ycn_rdp_connect，包括旧 DLL
        /// 缺导出、能力不完整的情况。HardwareCompiled 位只表示“编进了硬解”，
        /// 没有诊断补丁时托管侧也不会把这条路径当成可观测的硬解链路。
        /// </summary>
        internal static bool ShouldUseVersionedConnect(uint apiVersion, uint capabilities) =>
            apiVersion == 1
            && (capabilities & (uint)YcnDecodeCapabilities.AvcDecode) != 0
            && (capabilities & (uint)YcnDecodeCapabilities.HardwareDiagnostics) != 0;

        /// <summary>
        /// 探测新导出。缺导出/旧 DLL/坏镜像都按“不支持版本化入口”处理，随后完整走旧
        /// ycn_rdp_connect；探测结果进程级缓存，DLL 本身也无法在已加载后安全热替换。
        /// </summary>
        internal static bool TryProbeDecodeApi(out uint apiVersion, out uint capabilities)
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
                    }
                    catch (Exception ex) when (ex is EntryPointNotFoundException
                                               || ex is DllNotFoundException
                                               || ex is BadImageFormatException)
                    {
                        version = 0;
                        caps = 0;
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
