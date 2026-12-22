// -*- coding: utf-8 -*-
// 64 字节跨会话显存直传控制块（Direct GPU 专用，零像素槽，仅占 64 字节 / 1 内存页）。
// 内存布局与 winui3/agent-rs/src/gpu_direct_capture.rs::DirectGpuControlHeader 逐字节一致。
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;

namespace Yomori.Services;

public sealed unsafe class DirectGpuControlBlock : IDisposable
{
    public const uint Magic = 0x594D_4743; // "YMGC"
    public const uint Version = 1;
    public const int HeaderBytes = 64;

    public const uint FlagWgcActive = 1u << 2;
    public const uint FlagGpuSharedActive = 1u << 3;
    public const uint FlagProducerPaused = 1u << 4;
    public const uint FlagGpuFatalError = 1u << 5;
    public const uint FlagGpuRecovering = 1u << 6;
    public const uint FlagGpuRebindRequired = 1u << 7;
    public const uint FlagGpuDesktopWaiting = DirectGpuDesktopWait.FlagGpuDesktopWaiting;
    public const uint FlagGpuSecureDesktop = DirectGpuDesktopWait.FlagGpuSecureDesktop;

    private const uint ProducerFlagMask = 0x0000_FFFFu;
    private const uint CtrlManaged = 1u << 16;
    private const uint CtrlPreviewActive = 1u << 17;
    private const int CtrlFpsShift = 18;
    private const uint CtrlFpsMask = 0x3Fu << CtrlFpsShift;

    private const uint PageReadWrite = 0x04;
    private const uint FileMapReadWrite = 0x0006;
    private const uint SddlRevision1 = 1;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public uint nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [StructLayout(LayoutKind.Explicit, Size = HeaderBytes)]
    private struct ControlHeader
    {
        [FieldOffset(0)] public uint Magic;
        [FieldOffset(4)] public uint Version;
        [FieldOffset(8)] public uint Width;
        [FieldOffset(12)] public uint Height;
        [FieldOffset(16)] public uint Stride;
        [FieldOffset(20)] public uint SlotCount;
        [FieldOffset(24)] public uint SlotBytes;
        [FieldOffset(28)] public int ProducerOnline;
        [FieldOffset(32)] public long PublishedSeq;
        [FieldOffset(40)] public long AckedSeq;
        [FieldOffset(48)] public long HeartbeatMs;
        [FieldOffset(56)] public int LatestSlot;
        [FieldOffset(60)] public int Flags;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileMappingW(
        IntPtr hFile,
        IntPtr lpAttributes,
        uint flProtect,
        uint dwMaximumSizeHigh,
        uint dwMaximumSizeLow,
        string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(
        IntPtr hFileMappingObject,
        uint dwDesiredAccess,
        uint dwFileOffsetHigh,
        uint dwFileOffsetLow,
        nuint dwNumberOfBytesToMap);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    private IntPtr _handle;
    private byte* _basePtr;
    private bool _disposed;
    private readonly string? _correlation;

    public string MappingName { get; }
    public uint Width { get; }
    public uint Height { get; }

    private DirectGpuControlBlock(string mappingName, IntPtr handle, byte* basePtr, uint width, uint height, string? correlation)
    {
        MappingName = mappingName;
        _handle = handle;
        _basePtr = basePtr;
        Width = width;
        Height = height;
        _correlation = correlation;
    }

    internal static string SanitizeName(string channelSlug)
    {
        Span<char> buf = stackalloc char[Math.Min(Math.Max(channelSlug.Length, 1), 48)];
        var len = 0;
        foreach (var ch in channelSlug)
        {
            if (len >= buf.Length) break;
            buf[len++] = char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_';
        }
        return len == 0 ? "default" : new string(buf[..len]);
    }

    public static string BuildName(string channelSlug, uint width, uint height, bool global = true)
    {
        var safe = SanitizeName(channelSlug);
        var prefix = global ? @"Global\" : @"Local\";
        return $"{prefix}YomoriGpuCtrl_{safe}_{width}x{height}";
    }

    public static string BuildGpuSharedName(string channelSlug, uint width, uint height, bool global = true)
    {
        var safe = SanitizeName(channelSlug);
        var prefix = global ? @"Global\" : @"Local\";
        return $"{prefix}YomoriGpu_{safe}_{width}x{height}";
    }

    public static string? TryResolveUserSid(string? username, string? correlation = null)
    {
        var u = (username ?? string.Empty).Trim();
        if (u.Length == 0) return null;
        try
        {
            var account = new NTAccount(u);
            var sid = (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
            return sid.Value;
        }
        catch (Exception error)
        {
            FailureLog.Write("direct-gpu.resolve-user-sid", error, correlation);
            return null;
        }
    }

    /// <summary>
    /// 构造受保护每用户 SID ACL（D:P 切断继承，仅授予 SYSTEM / Administrators / 目标用户 SID，拒绝 Everyone）。
    /// </summary>
    internal static bool TryCreateSecurityDescriptorForSid(string? targetUserSid, out IntPtr securityDescriptor, out int lastError, bool readOnly = false)
    {
        securityDescriptor = IntPtr.Zero;
        lastError = 0;
        var sid = (targetUserSid ?? string.Empty).Trim();
        if (!sid.StartsWith("S-1-", StringComparison.Ordinal))
        {
            lastError = 87;
            return false;
        }
        foreach (var ch in sid)
        {
            if (!(ch == 'S' || ch == '-' || char.IsAsciiDigit(ch)))
            {
                lastError = 87;
                return false;
            }
        }
        var sddl = readOnly ? $"D:P(A;;GA;;;SY)(A;;GR;;;{sid})" : $"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;{sid})";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SddlRevision1, out securityDescriptor, out _))
        {
            lastError = Marshal.GetLastWin32Error();
            return false;
        }
        return true;
    }

    internal static void FreeSecurityDescriptor(IntPtr securityDescriptor, string? correlation = null)
    {
        if (securityDescriptor != IntPtr.Zero && LocalFree(securityDescriptor) != IntPtr.Zero)
            FailureLog.Write("direct-gpu.free-security-descriptor", correlation: correlation, code: Marshal.GetLastPInvokeError());
    }

    public static DirectGpuControlBlock Create(string mappingName, uint width, uint height, string? targetUserSid,
        string? correlation = null)
    {
        IntPtr sd = IntPtr.Zero;
        IntPtr saPtr = IntPtr.Zero;
        SecurityAttributes sa = default;
        if (!string.IsNullOrWhiteSpace(targetUserSid))
        {
            if (!TryCreateSecurityDescriptorForSid(targetUserSid, out sd, out var sdErr))
            {
                FailureLog.Write("direct-gpu.control-create-acl", correlation: correlation, code: sdErr);
                throw new Win32Exception(sdErr, "构建跨会话显存控制块 ACL 失败");
            }
            sa = new SecurityAttributes
            {
                nLength = (uint)Marshal.SizeOf<SecurityAttributes>(),
                lpSecurityDescriptor = sd,
                bInheritHandle = 0,
            };
        }

        try
        {
            IntPtr handle;
            if (sd != IntPtr.Zero)
            {
                saPtr = Marshal.AllocHGlobal(Marshal.SizeOf<SecurityAttributes>());
                Marshal.StructureToPtr(sa, saPtr, false);
                handle = CreateFileMappingW(InvalidHandleValue, saPtr, PageReadWrite, 0, HeaderBytes, mappingName);
            }
            else
            {
                handle = CreateFileMappingW(InvalidHandleValue, IntPtr.Zero, PageReadWrite, 0, HeaderBytes, mappingName);
            }

            if (handle == IntPtr.Zero)
            {
                var error = new Win32Exception(Marshal.GetLastPInvokeError(), "创建显存控制块映射失败");
                FailureLog.Write("direct-gpu.control-create-mapping", error, correlation);
                throw error;
            }

            var view = MapViewOfFile(handle, FileMapReadWrite, 0, 0, HeaderBytes);
            if (view == IntPtr.Zero)
            {
                var error = new Win32Exception(Marshal.GetLastPInvokeError(), "映射显存控制块失败");
                if (!CloseHandle(handle))
                    FailureLog.Write("direct-gpu.control-close-on-map-failure", correlation: correlation, code: Marshal.GetLastPInvokeError());
                FailureLog.Write("direct-gpu.control-map-view", error, correlation);
                throw error;
            }

            var basePtr = (byte*)view;
            new Span<byte>(basePtr, HeaderBytes).Clear();
            var hdr = (ControlHeader*)basePtr;
            hdr->Magic = Magic;
            hdr->Version = Version;
            hdr->Width = width;
            hdr->Height = height;
            hdr->Stride = width * 4;
            hdr->SlotCount = 0;
            hdr->SlotBytes = 0;

            return new DirectGpuControlBlock(mappingName, handle, basePtr, width, height, correlation);
        }
        finally
        {
            if (saPtr != IntPtr.Zero) Marshal.FreeHGlobal(saPtr);
            if (sd != IntPtr.Zero) FreeSecurityDescriptor(sd, correlation);
        }
    }

    private ControlHeader* Header => (ControlHeader*)_basePtr;

    public bool ProducerOnline => !_disposed && Volatile.Read(ref Header->ProducerOnline) != 0;
    public ulong PublishedSeq => _disposed ? 0 : (ulong)Math.Max(0, Volatile.Read(ref Header->PublishedSeq));
    public long HeartbeatMs => _disposed ? 0 : Volatile.Read(ref Header->HeartbeatMs);
    public uint Flags => _disposed ? 0 : (uint)Volatile.Read(ref Header->Flags) & ProducerFlagMask;
    public bool IsWgcActive => (Flags & FlagWgcActive) != 0;
    public bool IsGpuSharedActive => (Flags & FlagGpuSharedActive) != 0;
    public bool IsProducerPaused => (Flags & FlagProducerPaused) != 0;
    public bool HasFatalError => (Flags & FlagGpuFatalError) != 0;
    public bool IsDesktopWaiting => (Flags & FlagGpuDesktopWaiting) != 0;
    public bool IsSecureDesktop => (Flags & FlagGpuSecureDesktop) != 0;

    public void SetConsumerControl(bool previewActive, int fpsCap)
    {
        if (_disposed) return;
        uint clamped = (uint)Math.Clamp(fpsCap, 0, 60);
        uint ctrlBits = CtrlManaged
            | (previewActive ? CtrlPreviewActive : 0u)
            | ((clamped << CtrlFpsShift) & CtrlFpsMask);
        const uint mask = CtrlManaged | CtrlPreviewActive | CtrlFpsMask;
        while (true)
        {
            int oldVal = Volatile.Read(ref Header->Flags);
            int newVal = (int)(((uint)oldVal & ~mask) | ctrlBits);
            if (Interlocked.CompareExchange(ref Header->Flags, newVal, oldVal) == oldVal)
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_basePtr != null)
        {
            if (!UnmapViewOfFile((IntPtr)_basePtr))
                FailureLog.Write("direct-gpu.control-unmap-view", correlation: _correlation, code: Marshal.GetLastPInvokeError());
            _basePtr = null;
        }
        if (_handle != IntPtr.Zero)
        {
            if (!CloseHandle(_handle))
                FailureLog.Write("direct-gpu.control-close-mapping", correlation: _correlation, code: Marshal.GetLastPInvokeError());
            _handle = IntPtr.Zero;
        }
    }
}
