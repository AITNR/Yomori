using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Yomori.Services;

internal enum SurfacePresentationMode
{
    None,
    Unknown,
    EmbeddedD3D,
    EmbeddedSoftware,
    Avc444Direct,
    DirectGpu,
    MstscaxNative,
    MstscaxCapture,
}

internal enum SurfaceCaptureState
{
    Inactive,
    Waiting,
    Active,
    Faulted,
    Released,
}

internal enum SurfaceFirstFrameState
{
    Unknown,
    Waiting,
    Presented,
    Unavailable,
}

internal enum SurfaceStallState
{
    Unknown,
    Healthy,
    Stalled,
}

internal enum SurfaceGpuResourceState
{
    Unknown,
    NotAllocated,
    Allocating,
    Ready,
    Releasing,
    Released,
    ReleaseFailed,
}

internal enum SurfaceFallbackState
{
    None,
    Available,
    Offered,
    Active,
    Declined,
    Unavailable,
    Accepted, // Explicit selection persisted; the new presentation is not yet proved.
}

/// <summary>
/// 一次画面挂载的只读身份。通道相同并不代表同一连接、同一窗口或同一轮挂载。
/// </summary>
internal readonly record struct SurfaceMountToken(
    string ChannelId,
    long ConnectionInstance,
    string WindowTarget,
    long MountGeneration)
{
    internal bool IsEmpty => string.IsNullOrEmpty(ChannelId) || ConnectionInstance <= 0 ||
                             string.IsNullOrEmpty(WindowTarget) || MountGeneration <= 0;
}

/// <summary>
/// 画面状态快照。它只描述画面路径和证据，不携带任务完成、通道结算或通知状态。
/// LastFrameSequence 与 LastPresentAt 为空表示还没有逐次成功提交的证据。
/// </summary>
internal sealed record SurfaceState
{
    internal static SurfaceState Empty { get; } = new();

    internal string ChannelId { get; init; } = string.Empty;
    internal long ConnectionInstance { get; init; }
    internal string WindowTarget { get; init; } = string.Empty;
    internal long MountGeneration { get; init; }
    internal SurfacePresentationMode PresentationMode { get; init; } = SurfacePresentationMode.None;
    internal SurfaceCaptureState CaptureState { get; init; } = SurfaceCaptureState.Inactive;
    internal SurfaceFirstFrameState FirstFrameState { get; init; } = SurfaceFirstFrameState.Unknown;
    internal long? LastFrameSequence { get; init; }
    internal long? LastPresentAt { get; init; }
    internal SurfaceStallState StallState { get; init; } = SurfaceStallState.Unknown;
    internal SurfaceGpuResourceState GpuResourceState { get; init; } = SurfaceGpuResourceState.Unknown;
    internal SurfaceFallbackState FallbackState { get; init; } = SurfaceFallbackState.None;
}

/// <summary>
/// 为同一条会话连接和同一个承载窗口分配稳定身份，不用可复用的原生会话号充当身份。
/// </summary>
internal static class SurfaceIdentity
{
    private static long s_nextConnection;
    private static long s_nextWindow;
    private static long s_nextWindowTarget;
    private static readonly ConditionalWeakTable<object, WindowIdentity> s_windows = new();

    private sealed class WindowIdentity(long value)
    {
        internal long Value { get; } = value;
    }

    internal static long NextConnectionInstance() => Interlocked.Increment(ref s_nextConnection);

    internal static string ForWindow(object target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var identity = s_windows.GetValue(target,
            _ => new WindowIdentity(Interlocked.Increment(ref s_nextWindow)));
        return $"xaml:{identity.Value}";
    }

    internal static string ForHandle(IntPtr handle) =>
        handle == IntPtr.Zero ? string.Empty : $"hwnd:0x{handle.ToInt64():X}";

    internal static string NewWindowTarget() =>
        $"window:{Interlocked.Increment(ref s_nextWindowTarget)}";
}
