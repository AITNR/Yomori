using System;
using System.Collections.Generic;
using System.Threading;

namespace Yomori.Services;

/// <summary>
/// 画面承载者的共享协调器。状态和令牌归各自视图所有，但同一连接的活动挂载
/// 在进程内只允许一个；全屏、弹窗、页面重建或另一个 RdpView 接管时，
/// 旧令牌立即失效并主动解挂旧消费者，不能靠各自局部 Detach/挂起互相猜测。
/// </summary>
internal sealed class SurfaceCoordinator : ISurfaceMountLifetime
{
    private readonly record struct ClientKey(
        string ChannelId,
        long ConnectionInstance,
        object? ConnectionOwner);

    private sealed class ActiveMount
    {
        internal ActiveMount(SurfaceCoordinator coordinator, SurfaceMountToken token,
            Action<SurfaceMountToken>? superseded)
        {
            Coordinator = coordinator;
            Token = token;
            Superseded = superseded;
        }

        internal SurfaceCoordinator Coordinator { get; }
        internal SurfaceMountToken Token { get; }
        internal Action<SurfaceMountToken>? Superseded { get; }
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<ClientKey, ActiveMount> ActiveByClient = new();
    private static long s_nextMountGeneration;

    private readonly Func<long> _now;
    private SurfaceState _state = SurfaceState.Empty;
    private ClientKey? _currentKey;
    private SurfaceMountToken _currentToken;
    private long _mountGeneration;
    private bool _active;
    private bool _requiresGpuReleaseEvidence;

    internal SurfaceCoordinator(Func<long>? now = null)
    {
        _now = now ?? (() => Environment.TickCount64);
    }

    internal SurfaceState Snapshot
    {
        get { lock (Gate) return _state; }
    }

    public SurfaceMountToken Mount(string channelId, long connectionInstance, string windowTarget,
        SurfacePresentationMode mode, bool captureActive = false,
        Action<SurfaceMountToken>? superseded = null)
        => MountCore(null, channelId, connectionInstance, windowTarget, mode, captureActive, superseded);

    /// <summary>
    /// 按真实连接对象协调挂载。同一个 RdpEmbeddedClient 的 RdpView 即使各自拥有
    /// SurfaceCoordinator 实例，也会竞争同一个活动槽位。
    /// </summary>
    public SurfaceMountToken Mount(object connectionOwner, string channelId, long connectionInstance,
        string windowTarget, SurfacePresentationMode mode, bool captureActive = false,
        Action<SurfaceMountToken>? superseded = null)
    {
        ArgumentNullException.ThrowIfNull(connectionOwner);
        return MountCore(connectionOwner, channelId, connectionInstance, windowTarget, mode, captureActive, superseded);
    }

    private SurfaceMountToken MountCore(object? connectionOwner, string channelId, long connectionInstance,
        string windowTarget, SurfacePresentationMode mode, bool captureActive,
        Action<SurfaceMountToken>? superseded)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        if (connectionInstance <= 0) throw new ArgumentOutOfRangeException(nameof(connectionInstance));
        ArgumentException.ThrowIfNullOrWhiteSpace(windowTarget);

        ActiveMount? previous;
        SurfaceMountToken token;
        lock (Gate)
        {
            var normalizedChannel = channelId.Trim().ToUpperInvariant();
            var key = new ClientKey(normalizedChannel, connectionInstance, connectionOwner);
            ActiveByClient.TryGetValue(key, out previous);

            var generation = Interlocked.Increment(ref s_nextMountGeneration);
            token = new SurfaceMountToken(channelId, connectionInstance, windowTarget, generation);
            _mountGeneration = generation;
            _currentKey = key;
            _currentToken = token;
            _requiresGpuReleaseEvidence = false;
            _active = true;
            _state = new SurfaceState
            {
                ChannelId = token.ChannelId,
                ConnectionInstance = token.ConnectionInstance,
                WindowTarget = token.WindowTarget,
                MountGeneration = token.MountGeneration,
                PresentationMode = mode,
                CaptureState = captureActive ? SurfaceCaptureState.Active : SurfaceCaptureState.Waiting,
                FirstFrameState = SurfaceFirstFrameState.Waiting,
                LastFrameSequence = null,
                LastPresentAt = null,
                StallState = SurfaceStallState.Unknown,
                GpuResourceState = SurfaceGpuResourceState.Unknown,
                FallbackState = SurfaceFallbackState.None,
            };
            ActiveByClient[key] = new ActiveMount(this, token, superseded);

            if (previous is not null)
            {
                previous.Coordinator.MarkSupersededLocked(previous.Token);
            }
        }

        if (previous is not null &&
            !ReferenceEquals(previous.Coordinator, this) &&
            previous.Superseded is { } callback)
        {
            try { callback(previous.Token); }
            catch (Exception error)
            {
                FailureLog.Write("surface-coordinator.superseded-cleanup", error, previous.Token.ChannelId);
            }
        }

        return token;
    }

    public bool IsCurrent(SurfaceMountToken token)
    {
        lock (Gate) return MatchesLocked(token) && _active;
    }

    internal bool SetCapture(SurfaceMountToken token, SurfaceCaptureState state)
    {
        lock (Gate)
        {
            if (!MatchesLocked(token) || !_active) return false;
            _state = _state with { CaptureState = state };
            return true;
        }
    }

    internal bool SetFirstFrame(SurfaceMountToken token, SurfaceFirstFrameState state)
    {
        lock (Gate)
        {
            if (!MatchesLocked(token) || !_active) return false;
            if (state == SurfaceFirstFrameState.Presented) return false;
            if (_state.FirstFrameState == SurfaceFirstFrameState.Presented &&
                state is SurfaceFirstFrameState.Waiting or SurfaceFirstFrameState.Unavailable)
                return false;
            _state = _state with { FirstFrameState = state };
            return true;
        }
    }

    internal bool SetStall(SurfaceMountToken token, SurfaceStallState state)
    {
        lock (Gate)
        {
            if (!MatchesLocked(token) || !_active) return false;
            _state = _state with { StallState = state };
            return true;
        }
    }

    // An owner opting in must finish its own teardown; retirement/supersession is not evidence of release.
    internal bool BeginTrackedGpuAllocation(SurfaceMountToken token)
    {
        lock (Gate)
        {
            if (!MatchesLocked(token) || !_active) return false;
            _requiresGpuReleaseEvidence = true;
            _state = _state with { GpuResourceState = SurfaceGpuResourceState.Allocating };
            return true;
        }
    }

    internal bool SetGpuResources(SurfaceMountToken token, SurfaceGpuResourceState state)
    {
        lock (Gate)
        {
            if (!MatchesLocked(token) || !_active) return false;
            _state = _state with { GpuResourceState = state };
            return true;
        }
    }

    internal bool SetFallback(SurfaceMountToken token, SurfaceFallbackState state)
    {
        lock (Gate)
        {
            if (!MatchesLocked(token) || !_active) return false;
            _state = _state with { FallbackState = state };
            return true;
        }
    }

    // Fallback belongs to the exact failed (already retired) mount, not a new one.
    internal bool SetRetiredFallback(SurfaceMountToken token, SurfaceFallbackState outcome)
    {
        lock (Gate)
        {
            if (_active || token.IsEmpty || token != _currentToken) return false;
            if (outcome == SurfaceFallbackState.Offered)
            {
                if (_state.FallbackState != SurfaceFallbackState.None) return false;
            }
            else if (_state.FallbackState != SurfaceFallbackState.Offered ||
                outcome is not (SurfaceFallbackState.Declined or SurfaceFallbackState.Unavailable or SurfaceFallbackState.Accepted))
                return false;
            _state = _state with { FallbackState = outcome };
            return true;
        }
    }

    internal bool SwitchPresentation(SurfaceMountToken token, SurfacePresentationMode mode)
    {
        lock (Gate)
        {
            if (!MatchesLocked(token) || !_active) return false;
            if (_state.PresentationMode == mode) return true;
            _state = _state with
            {
                PresentationMode = mode,
                FirstFrameState = SurfaceFirstFrameState.Waiting,
                LastFrameSequence = null,
                LastPresentAt = null,
                StallState = SurfaceStallState.Unknown,
            };
            return true;
        }
    }

    /// <summary>
    /// 只在当前挂载明确完成一次成功提交、且带有帧序号证据时推进呈现状态。
    /// 帧到达、开始渲染、切换路径或仅收到成功状态而没有序号时，LastPresentAt 保持原值/未知。
    /// </summary>
    internal bool CommitPresent(SurfaceMountToken token, SurfacePresentationMode mode,
        long? frameSequence, long? presentedAt = null)
    {
        lock (Gate)
        {
            if (!MatchesLocked(token) || !_active) return false;
            if (frameSequence is not { } sequence || sequence <= 0) return false;
            var previous = _state;
            var timestamp = presentedAt ?? _now();
            _state = previous with
            {
                PresentationMode = mode,
                CaptureState = SurfaceCaptureState.Active,
                FirstFrameState = SurfaceFirstFrameState.Presented,
                LastFrameSequence = sequence,
                LastPresentAt = timestamp,
                StallState = previous.PresentationMode == mode ? previous.StallState : SurfaceStallState.Unknown,
                FallbackState = SurfaceFallbackState.None,
            };
            return true;
        }
    }

    internal bool MarkFirstFrameUnavailable(SurfaceMountToken token)
    {
        lock (Gate)
        {
            if (!MatchesLocked(token) || !_active) return false;
            if (_state.FirstFrameState == SurfaceFirstFrameState.Presented) return false;
            _state = _state with { FirstFrameState = SurfaceFirstFrameState.Unavailable };
            return true;
        }
    }

    internal bool InvalidateFrameEvidence(SurfaceMountToken token)
    {
        lock (Gate)
        {
            if (!MatchesLocked(token) || !_active) return false;
            _state = _state with
            {
                FirstFrameState = SurfaceFirstFrameState.Waiting,
                LastFrameSequence = null,
                LastPresentAt = null,
                StallState = SurfaceStallState.Unknown,
            };
            return true;
        }
    }

    public bool Release(SurfaceMountToken token)
    {
        lock (Gate)
        {
            if (!MatchesLocked(token) || !_active) return false;
            if (_currentKey is { } key &&
                ActiveByClient.TryGetValue(key, out var active) &&
                active.Token == token)
            {
                ActiveByClient.Remove(key);
            }
            _active = false;
            _mountGeneration++;
            _state = ReleasedState(_state);
            return true;
        }
    }

    // Completes a retired owner's explicit teardown, never a live or remounted surface.
    public bool CompleteGpuRelease(SurfaceMountToken token, bool released)
    {
        lock (Gate)
        {
            if (_active || !_requiresGpuReleaseEvidence || token.IsEmpty || token != _currentToken ||
                _state.GpuResourceState != SurfaceGpuResourceState.Releasing) return false;
            _state = _state with { GpuResourceState = released
                ? SurfaceGpuResourceState.Released : SurfaceGpuResourceState.ReleaseFailed };
            return true;
        }
    }

    private void MarkSupersededLocked(SurfaceMountToken token)
    {
        if (_currentToken != token) return;
        _active = false;
        _mountGeneration++;
        _state = ReleasedState(_state);
    }

    private SurfaceState ReleasedState(SurfaceState state) => state with
    {
        PresentationMode = SurfacePresentationMode.None,
        CaptureState = SurfaceCaptureState.Released,
        FirstFrameState = SurfaceFirstFrameState.Unknown,
        LastFrameSequence = null,
        LastPresentAt = null,
        StallState = SurfaceStallState.Unknown,
        GpuResourceState = state.GpuResourceState is SurfaceGpuResourceState.Ready or SurfaceGpuResourceState.Allocating
            ? (_requiresGpuReleaseEvidence ? SurfaceGpuResourceState.Releasing : SurfaceGpuResourceState.Released)
            : state.GpuResourceState,
        FallbackState = SurfaceFallbackState.None,
    };

    private bool MatchesLocked(SurfaceMountToken token)
    {
        if (token.IsEmpty || _mountGeneration != token.MountGeneration ||
            _currentToken != token || _currentKey is not { } key)
            return false;
        return ActiveByClient.TryGetValue(key, out var active) &&
               active.Coordinator == this &&
               active.Token == token;
    }
}
