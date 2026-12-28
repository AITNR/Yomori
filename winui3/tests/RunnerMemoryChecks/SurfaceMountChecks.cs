using Yomori.Services;

internal static class SurfaceMountChecks
{
    public static Task Run()
    {
        var owner = new object();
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
