using Yomori.Services;

internal static class SurfaceMountChecks
{
    public static Task Run()
    {
        var owner = new object();
        var frames = new SurfaceFrameSubscription();
        var other = new object();
        var changes = new List<int>();
        frames.Bind(owner, () => changes.Add(1), () => changes.Add(-1));
        frames.Bind(owner, () => changes.Add(99), () => changes.Add(-99));
        Check(changes.SequenceEqual(new[] { 1 }), "same source must not double subscribe");
        frames.Bind(other, () => changes.Add(2), () => changes.Add(-2));
        frames.Release(owner);
        Check(changes.SequenceEqual(new[] { 1, -1, 2 }), "stale detach preserves the new source");
        frames.Release(other);
        frames.Release(other);
        Check(changes.SequenceEqual(new[] { 1, -1, 2, -2 }), "release once");
        var attached = 0;
        try { frames.Bind(owner, () => { attached++; throw new IOException("fixture"); }, () => attached--); }
        catch (IOException) { }
        frames.Release(owner);
        Check(attached == 0, "partially failed subscription must detach exactly once");
        frames.Bind(owner, () => attached++, () => attached--);
        Check(attached == 1, "a failed bind cannot block a later mount");
        frames.Release(owner);
        Check(SurfaceInputPolicy.Embedded(true, false, false, true) && !SurfaceInputPolicy.Embedded(true, false, false, false)
            && !SurfaceInputPolicy.Embedded(true, true, false, true) && !SurfaceInputPolicy.Embedded(true, false, true, true),
            "embedded input requires an unobscured unlocked view");
        Check(SurfaceInputPolicy.Capture(true, false, true, true, true) && !SurfaceInputPolicy.Capture(false, false, true, false, false)
            && !SurfaceInputPolicy.Capture(true, true, true, false, false) && !SurfaceInputPolicy.Capture(true, false, false, false, true),
            "fullscreen cannot bypass capture ownership or suspension");
        var firstState = new SurfaceCoordinator(() => 1);
        var secondState = new SurfaceCoordinator(() => 2);
        var first = new SurfaceMountLease(firstState);
        var second = new SurfaceMountLease(secondState);
        var capture = new SurfaceMountLease(new SurfaceCoordinator());
        var mode = SurfacePresentationMode.EmbeddedD3D;
        var retired = default(SurfaceMountToken);
        first.Mount(owner, "A", 7, "panel", mode, superseded: token => retired = first.Retire(token));
        var original = first.Current;
        Check(firstState.BeginTrackedGpuAllocation(original) && firstState.CommitPresent(original, mode, 1), "first frame");
        Check(!first.CompleteGpuRelease(original, true), "active owner cannot complete disposal");
        capture.Mount(null, "a", 7, "capture", SurfacePresentationMode.MstscaxCapture);
        Check(first.IsCurrent(original), "WGC and embedded instance counters are independent");
        second.Mount(owner, "a", 7, "fullscreen", mode);
        var full = second.Current;
        Check(retired == original && first.Current.IsEmpty && second.IsCurrent(full), "handoff retires only the old owner");
        Check(firstState.Snapshot.GpuResourceState == SurfaceGpuResourceState.Releasing
            && !firstState.CommitPresent(original, mode, 2), "retirement rejects late frames but is not a GPU release");
        Check(first.CompleteGpuRelease(retired, false) && !first.CompleteGpuRelease(retired, true)
            && firstState.Snapshot.GpuResourceState == SurfaceGpuResourceState.ReleaseFailed, "first release outcome wins");
        Check(secondState.BeginTrackedGpuAllocation(full), "new owner can allocate independently");
        second.Mount(owner, "a", 7, "restored", mode);
        var restored = second.Current;
        Check(second.Retire(full).IsEmpty && !second.CompleteGpuRelease(full, true) && second.IsCurrent(restored),
            "late release cannot clear the next mount");
        Check(secondState.BeginTrackedGpuAllocation(restored) && second.Retire(restored) == restored
            && second.Retire(restored).IsEmpty && second.CompleteGpuRelease(restored, true)
            && secondState.Snapshot.GpuResourceState == SurfaceGpuResourceState.Released, "retire and complete once");
        var oldPanel = capture.Current;
        capture.Mount(null, "a", 7, "other", SurfacePresentationMode.MstscaxCapture);
        Check(capture.Retire(oldPanel).IsEmpty && capture.IsCurrent(capture.Current), "old panel cannot unbind new panel");
        capture.Retire(capture.Current);
        return Task.CompletedTask;
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Surface lease: " + message);
    }
}
