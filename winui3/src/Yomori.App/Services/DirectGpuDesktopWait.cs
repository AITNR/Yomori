using System;
using Yomori.Models;

namespace Yomori.Services;

internal enum DirectGpuWaitKind
{
    None = 0,
    Rebuild = 1,
    SecureDesktop = 2,
}

internal enum DirectGpuWaitDisposition
{
    Wait = 0,
    ProbeLegacy = 1,
    FailOffline = 2,
}

// Tracks transient desktop switches (UAC / lock screen / monitor change / WGC rebuild)
// so DirectGpuBridge keeps the session alive while the agent heartbeat is fresh.
internal sealed class DirectGpuDesktopWait
{
    internal const uint FlagGpuDesktopWaiting = 1u << 8;
    internal const uint FlagGpuSecureDesktop = 1u << 9;
    internal const string NativeFlagsAgentVersion = "3.2.21";
    internal const long LegacyProbeIntervalMs = 1_000;
    internal const long LegacyConfirmationTtlMs = 2_500;

    private long _legacyConfirmedUntil;
    private long _nextLegacyProbeAt;
    private bool _legacySecureDesktop;

    public bool Active { get; private set; }
    public DirectGpuWaitKind Kind { get; private set; }
    public long StartedAt { get; private set; }
    public ulong BaselineSequence { get; private set; }
    public bool WaitingForFirstFrame { get; private set; }

    public string StatusMessage => WaitingForFirstFrame
        ? "显存直传恢复中：交互桌面已就绪，正在等待新画面…"
        : Kind == DirectGpuWaitKind.SecureDesktop
            ? "远端处于 UAC 或锁屏安全桌面，显存直传已暂停，处理后自动恢复（WGC 无法捕获安全桌面，可在副会话关闭 UAC 调暗桌面或设为从不通知）"
            : "显存直传恢复中：副会话桌面变化或正在重建 WGC，请稍候…";

    public static bool SupportsNativeFlags(string? agentVersion) =>
        AgentVersionInfo.IsAtLeast(agentVersion, NativeFlagsAgentVersion);

    public static DirectGpuWaitKind KindFromFlags(uint flags)
    {
        if ((flags & FlagGpuDesktopWaiting) == 0) return DirectGpuWaitKind.None;
        return (flags & FlagGpuSecureDesktop) != 0 ? DirectGpuWaitKind.SecureDesktop : DirectGpuWaitKind.Rebuild;
    }

    public static bool IsWaitingStateName(string? state, out bool secureDesktop)
    {
        secureDesktop = false;
        if (string.IsNullOrEmpty(state)) return false;
        if (state is "waiting_desktop" or "waiting_unlock")
        {
            secureDesktop = true;
            return true;
        }
        return state is "waiting_monitor_size"
            or "waiting_shell"
            or "settling"
            or "rebuilding_monitor_changed"
            or "rebuilding_after_error"
            or "resetting_wgc";
    }

    public DirectGpuWaitDisposition EvaluateNative(
        bool connected,
        bool heartbeatFresh,
        bool connectionCurrent,
        uint flags,
        bool nativeFlagsSupported,
        long now,
        ulong sequence,
        out bool stateChanged)
    {
        stateChanged = false;
        if (!connected || !heartbeatFresh || !connectionCurrent)
        {
            Reset();
            return DirectGpuWaitDisposition.FailOffline;
        }

        var nativeKind = KindFromFlags(flags);
        if (nativeKind != DirectGpuWaitKind.None)
        {
            stateChanged = Enter(nativeKind, now, sequence);
            return DirectGpuWaitDisposition.Wait;
        }

        if (nativeFlagsSupported)
        {
            Reset();
            return DirectGpuWaitDisposition.FailOffline;
        }

        return DirectGpuWaitDisposition.ProbeLegacy;
    }

    public bool Enter(DirectGpuWaitKind kind, long now, ulong sequence)
    {
        if (kind == DirectGpuWaitKind.None) return false;
        var changed = !Active || Kind != kind;
        if (!Active)
        {
            StartedAt = now;
            BaselineSequence = sequence;
        }
        Active = true;
        Kind = kind;
        WaitingForFirstFrame = false;
        return changed;
    }

    public void MarkProducerReady()
    {
        if (!Active) return;
        WaitingForFirstFrame = true;
        _legacyConfirmedUntil = 0;
        _nextLegacyProbeAt = 0;
    }

    public bool CanPresent(ulong sequence) => !Active || sequence > BaselineSequence;

    public bool CompleteOnPresent(long now, ulong sequence, out long elapsedMs, out ulong baselineSequence)
    {
        if (!Active || sequence <= BaselineSequence)
        {
            elapsedMs = 0;
            baselineSequence = 0;
            return false;
        }
        elapsedMs = Math.Max(0, now - StartedAt);
        baselineSequence = BaselineSequence;
        Reset();
        return true;
    }

    public bool HasValidLegacyConfirmation(long now, out DirectGpuWaitKind kind)
    {
        if (now < _legacyConfirmedUntil)
        {
            kind = _legacySecureDesktop ? DirectGpuWaitKind.SecureDesktop : DirectGpuWaitKind.Rebuild;
            return true;
        }
        kind = DirectGpuWaitKind.None;
        return false;
    }

    public bool ShouldProbeLegacy(long now) => now >= _nextLegacyProbeAt;

    public void RecordLegacyProbeResult(long now, bool isWaiting, bool secureDesktop)
    {
        if (isWaiting)
        {
            _legacySecureDesktop = secureDesktop;
            _legacyConfirmedUntil = now + LegacyConfirmationTtlMs;
            _nextLegacyProbeAt = now + LegacyProbeIntervalMs;
        }
        else
        {
            _legacyConfirmedUntil = 0;
            _nextLegacyProbeAt = 0;
            _legacySecureDesktop = false;
        }
    }

    public void Reset()
    {
        Active = false;
        Kind = DirectGpuWaitKind.None;
        StartedAt = 0;
        BaselineSequence = 0;
        WaitingForFirstFrame = false;
        _legacyConfirmedUntil = 0;
        _nextLegacyProbeAt = 0;
        _legacySecureDesktop = false;
    }
}
