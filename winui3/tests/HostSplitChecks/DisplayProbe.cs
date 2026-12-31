using Yomori.Services;

// A sampled test texture is not a presented RDP frame. Only input ownership is simulated.
internal sealed class DisplayProbe
{
    private readonly SurfaceCoordinator _coordinator = new();
    private readonly SurfaceMountLease _lease;
    private readonly long _connection = SurfaceIdentity.NextConnectionInstance();
    private SurfaceMountToken _previous;
    private SurfaceMountToken _input;
    private SurfaceMountToken _pendingInputRelease;
    private long _frame;
    private const SurfacePresentationMode Mode = SurfacePresentationMode.EmbeddedD3D;

    internal DisplayProbe() => _lease = new(_coordinator);

    internal bool ReleaseFailed => _coordinator.Snapshot.GpuResourceState == SurfaceGpuResourceState.ReleaseFailed;

    internal void AssertFailedRelease()
    {
        if (!ReleaseFailed || _previous.IsEmpty || _pendingInputRelease != _previous ||
            !_lease.Current.IsEmpty || !_input.IsEmpty || CanInput(_previous) || _coordinator.IsCurrent(_previous))
            throw new InvalidOperationException("Lost failed release evidence or retained input authority");
    }

    internal (SurfaceMountToken Token, long Frame) Attach(int pid)
    {
        AssertDetached();
        _lease.Mount(this, "isolated", _connection, $"client-{pid}", Mode);
        var token = _lease.Current;
        if (_coordinator.Snapshot.LastFrameSequence != null || CanInput(token))
            throw new InvalidOperationException("A new attachment inherited a frame or input");
        if (!_previous.IsEmpty && (_coordinator.CommitPresent(_previous, Mode, _frame + 1) ||
            !_lease.Retire(_previous).IsEmpty || !_lease.IsCurrent(token)))
            throw new InvalidOperationException("An old consumer affected its replacement");
        if (!_coordinator.BeginTrackedGpuAllocation(token)) throw new InvalidOperationException("Allocation rejected");
        return (token, ++_frame);
    }

    internal void ObserveSample(SurfaceMountToken token, long sequence)
    {
        if (sequence != _frame || !_lease.IsCurrent(token) || !_coordinator.CommitPresent(token, Mode, sequence))
            throw new InvalidOperationException("Sample does not belong to this attachment");
        if (CanInput(token)) throw new InvalidOperationException("A frame granted input");
    }

    internal void GrantSimulatedInput(SurfaceMountToken token)
    {
        if (!_input.IsEmpty || !_lease.IsCurrent(token) || _coordinator.Snapshot.LastFrameSequence != _frame)
            throw new InvalidOperationException("Input request lacks current frame evidence");
        _input = token;
        if (!CanInput(token) || CanInput(_previous)) throw new InvalidOperationException("Wrong input owner");
    }

    internal void Detach(SurfaceMountToken token)
    {
        if (!_lease.IsCurrent(token) || (!_input.IsEmpty && _input != token))
            throw new InvalidOperationException("Unexpected detach");
        _pendingInputRelease = _input;
        _input = default;
        _previous = _lease.Retire(token);
        if (_previous != token || _coordinator.Snapshot.GpuResourceState != SurfaceGpuResourceState.Releasing)
            throw new InvalidOperationException("Retirement lost pending native cleanup");
    }

    internal bool ConfirmInputRelease(SurfaceMountToken token)
    {
        if (token.IsEmpty || token != _pendingInputRelease || token != _previous) return false;
        _pendingInputRelease = default;
        return true;
    }

    internal void CompleteRelease(SurfaceMountToken token, bool released)
    {
        var expected = released ? SurfaceGpuResourceState.Released : SurfaceGpuResourceState.ReleaseFailed;
        if (!_lease.CompleteGpuRelease(token, released) || _coordinator.Snapshot.GpuResourceState != expected)
            throw new InvalidOperationException("Incorrect native teardown state");
        if (released && _pendingInputRelease.IsEmpty) AssertDetached();
    }

    internal void AssertDetached()
    {
        if (!_lease.Current.IsEmpty || !_input.IsEmpty || !_pendingInputRelease.IsEmpty ||
            CanInput(_previous) || _coordinator.IsCurrent(_previous) ||
            (!_previous.IsEmpty && _coordinator.Snapshot.GpuResourceState != SurfaceGpuResourceState.Released))
            throw new InvalidOperationException("Leaked a display or input lease");
    }

    // Rule-only cases. Run after real media tests so the global mount counter can advance independently.
    internal static void CheckReleaseBarriers()
    {
        var display = new DisplayProbe();
        var first = display.Attach(11);
        Reject(() => display.GrantSimulatedInput(first.Token));
        display.ObserveSample(first.Token, first.Frame);
        display.GrantSimulatedInput(first.Token);
        display.Detach(first.Token);
        if (display.CanInput(first.Token)) throw new InvalidOperationException("Retired input still enabled");
        display.CompleteRelease(first.Token, true);
        Reject(() => display.Attach(12)); // GPU success alone cannot confirm an input release.
        if (display.ConfirmInputRelease(first.Token with { ConnectionInstance = first.Token.ConnectionInstance + 1 }) ||
            !display.ConfirmInputRelease(first.Token) || display.ConfirmInputRelease(first.Token))
            throw new InvalidOperationException("Incorrect input acknowledgement identity");

        var next = display.Attach(12);
        Reject(() => display.ObserveSample(first.Token, next.Frame));
        Reject(() => display.ObserveSample(next.Token, first.Frame));
        display.ObserveSample(next.Token, next.Frame);
        display.GrantSimulatedInput(next.Token);
        display.Detach(next.Token);
        if (display.ConfirmInputRelease(first.Token) || display._lease.CompleteGpuRelease(first.Token, true) ||
            !display.ConfirmInputRelease(next.Token))
            throw new InvalidOperationException("Late receipt changed another mount");
        Reject(() => display.Attach(13));
        display.CompleteRelease(next.Token, false);
        if (display._lease.CompleteGpuRelease(next.Token, true))
            throw new InvalidOperationException("A late success rewrote failed cleanup");
        Reject(() => display.Attach(13));
        Console.WriteLine("PASS simulated input pending blocks reattach, stale receipts rejected, failed cleanup retained");

        static void Reject(Action action)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("Expected the operation to be blocked");
        }
    }

    private bool CanInput(SurfaceMountToken token) => _lease.IsCurrent(token) && _input == token &&
        SurfaceInputPolicy.Embedded(true, false, false, true);
}
