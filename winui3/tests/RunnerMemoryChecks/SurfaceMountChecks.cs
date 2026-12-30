using Yomori.Services;

internal static class SurfaceMountChecks
{
    public static Task Run()
    {
        var owner = new object();
        // Golden vectors from direct edge-clamped averaging, independent of the rolling-sum implementation.
        foreach (var (width, height, padding, digest) in new[]
        {
            (8, 8, 0, "BC9D344F60560DB29719CC071120F50AD327F5CE11E86FDF60FF1DEC2A1EE34B"),
            (9, 17, 4, "84BE4E4FD2BB59A48DB3AB0055CA52BFC80BAEE99F798030D179B40F2557BA32"),
            (19, 11, 8, "2CF5900D9A7B00F8E9ADBB344D94E8BCC8C52C852ED58E01CD024A848BA6D8D1"),
            (41, 23, 0, "AE21C484D7809133CB5A9A0AABA98C426681015425A1CA30D50FE0C3C19A3C6D"),
            (32, 48, 4, "2695D07BF7F6D1B3F70E5CCCAD8E1056D0A63A5CB99B7BAC5420B7210A88E0E6"),
            (16, 16, 0, "1B417A16D6C546CC9624E85F4655A09B46F0E0BA64D13567C5C5F26998A5404C"),
            (23, 23, 0, "4E2BA4DA89B26793B4E4B57857C7348B8FA1AA7EE341C34294FB882282E50C9A"),
            (8, 32, 12, "1D62BBABD37AB1953676F5D32465995B18665EA70574B3FCEAF3171F13FA4E54")
        })
        {
            var stride = width * 4 + padding;
            var pixels = Enumerable.Range(0, height * stride).Select(i => (byte)((i * 31 + i / 7 + 9) % 256)).ToArray();
            FreezeBlur.Apply(pixels, width, height, stride);
            Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels)) == digest, "Freeze-frame pixel mismatch");
        }
        var windows = new SurfaceWindowLease();
        Check(windows.TryAcquire(" A ", 7, "old", out var oldWindow), "First window acquires its surface");
        Check(!windows.TryAcquire("a", 7, "other", out _), "Same connection cannot have two windows");
        Check(windows.TryAcquire("A", 8, "new", out var newWindow), "Replacement connection is independent");
        Check(!windows.Release("a", 7, "old", newWindow, out var held) && held, "Wrong owner cannot release");
        Check(windows.Release("A", 7, "old", oldWindow, out held) && !held && windows.HasOwner("A", 8), "Release only old mount");
        Check(!windows.Release("A", 7, "old", oldWindow, out _) && windows.Release("A", 8, "new", newWindow, out _),
            "Repeated close does not clear replacement");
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
