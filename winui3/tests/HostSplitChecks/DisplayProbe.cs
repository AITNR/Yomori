using Yomori.Services;

// A sampled test texture is not a presented RDP frame. Only input ownership is simulated.
internal sealed class DisplayProbe
{
    private readonly SurfaceCoordinator _coordinator = new();
    private readonly SurfaceMountLease _lease;
    private readonly long _connection = SurfaceIdentity.NextConnectionInstance();
    private SurfaceMountToken _previous;
    private SurfaceMountToken _input;
    private long _frame;
    private const SurfacePresentationMode Mode = SurfacePresentationMode.EmbeddedD3D;

    internal DisplayProbe() => _lease = new(_coordinator);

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
        _input = default;
        _previous = _lease.Retire(token);
        if (_previous != token || _coordinator.Snapshot.GpuResourceState != SurfaceGpuResourceState.Releasing)
            throw new InvalidOperationException("Retirement lost pending native cleanup");
    }

    internal void CompleteRelease(SurfaceMountToken token, bool released)
    {
        var expected = released ? SurfaceGpuResourceState.Released : SurfaceGpuResourceState.ReleaseFailed;
        if (!_lease.CompleteGpuRelease(token, released) || _coordinator.Snapshot.GpuResourceState != expected)
            throw new InvalidOperationException("Incorrect native teardown state");
        if (!released) return;
        AssertDetached();
    }

    internal void AssertDetached()
    {
        if (!_lease.Current.IsEmpty || !_input.IsEmpty || CanInput(_previous) || _coordinator.IsCurrent(_previous) ||
            (!_previous.IsEmpty && _coordinator.Snapshot.GpuResourceState != SurfaceGpuResourceState.Released))
            throw new InvalidOperationException("Leaked a display or input lease");
    }

    private bool CanInput(SurfaceMountToken token) => _lease.IsCurrent(token) && _input == token &&
        SurfaceInputPolicy.Embedded(true, false, false, true);
}
