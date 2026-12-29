using System;

namespace Yomori.Services;

// No renderers, window handles, task control or session disconnect capabilities.
internal interface ISurfaceMountLifetime
{
    SurfaceMountToken Mount(string channelId, long connectionInstance, string windowTarget,
        SurfacePresentationMode mode, bool captureActive, Action<SurfaceMountToken>? superseded);
    SurfaceMountToken Mount(object connectionOwner, string channelId, long connectionInstance,
        string windowTarget, SurfacePresentationMode mode, bool captureActive, Action<SurfaceMountToken>? superseded);
    bool IsCurrent(SurfaceMountToken token);
    bool Release(SurfaceMountToken token);
    bool CompleteGpuRelease(SurfaceMountToken token, bool released);
}

/// <summary>One display owner's UI-thread binding. Retirement and native cleanup are separate events.</summary>
internal sealed class SurfaceMountLease(ISurfaceMountLifetime lifetime)
{
    internal SurfaceMountToken Current { get; private set; }

    internal void Mount(object? owner, string channelId, long instance, string windowTarget,
        SurfacePresentationMode mode, bool captureActive = false, Action<SurfaceMountToken>? superseded = null)
    {
        Retire(Current);
        Current = owner is null
            ? lifetime.Mount(channelId, instance, windowTarget, mode, captureActive, superseded)
            : lifetime.Mount(owner, channelId, instance, windowTarget, mode, captureActive, superseded);
    }

    internal bool IsCurrent(SurfaceMountToken token) =>
        !token.IsEmpty && token == Current && lifetime.IsCurrent(token);

    internal SurfaceMountToken Retire(SurfaceMountToken expected)
    {
        if (expected.IsEmpty || expected != Current) return default;
        Current = default;
        // A superseded slot may already be inactive. Its renderer still needs the original token.
        lifetime.Release(expected);
        return expected;
    }

    internal bool CompleteGpuRelease(SurfaceMountToken retired, bool released) =>
        !retired.IsEmpty && retired != Current && lifetime.CompleteGpuRelease(retired, released);
}
