using System;

namespace Yomori.Services;

// UI-thread event ownership only. No session shutdown or renderer/GPU lifetime authority.
internal sealed class SurfaceFrameSubscription
{
    private object? _source;
    private Action? _unsubscribe;

    internal void Bind(object source, Action subscribe, Action unsubscribe)
    {
        if (ReferenceEquals(_source, source)) return;
        if (_source is not null) Release(_source);
        try { subscribe(); }
        catch (Exception error)
        {
            FailureLog.Write("surface.frame-subscribe", error);
            // An event accessor may throw after attaching the handler.
            unsubscribe();
            throw;
        }
        _source = source;
        _unsubscribe = unsubscribe;
    }

    internal void Release(object source)
    {
        if (!ReferenceEquals(source, _source)) return;
        var release = _unsubscribe;
        _source = null;
        _unsubscribe = null;
        release?.Invoke();
    }
}

// A frame notification is never input authorization. Fullscreen affects only capture locks.
internal static class SurfaceInputPolicy
{
    internal static bool Embedded(bool connected, bool inputLocked, bool layoutLocked, bool overlayHidden) =>
        connected && !inputLocked && !layoutLocked && overlayHidden;

    internal static bool Capture(bool ownsRunningPanel, bool suspended, bool fullScreen, bool inputLocked, bool layoutLocked) =>
        ownsRunningPanel && !suspended && (fullScreen || (!inputLocked && !layoutLocked));
}
