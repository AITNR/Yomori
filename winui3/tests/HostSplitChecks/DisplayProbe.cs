using Yomori.Services;

// Exercise production identity/retirement logic with synthetic frames and input only.
// There is no RDP connection, keyboard injection, window or GPU allocation in this test.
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
        if (!_coordinator.BeginTrackedGpuAllocation(token) || !_coordinator.CommitPresent(token, Mode, ++_frame))
            throw new InvalidOperationException("Synthetic presentation was rejected");
        if (CanInput(token)) throw new InvalidOperationException("A frame granted input");
        _input = token;
        if (!CanInput(token) || CanInput(_previous)) throw new InvalidOperationException("Wrong input owner");
        return (token, _frame);
    }

    internal void Detach(SurfaceMountToken token)
    {
        if (!_lease.IsCurrent(token) || _input != token) throw new InvalidOperationException("Unexpected detach");
        _input = default;
        _previous = _lease.Retire(token);
        if (_previous != token || _coordinator.Snapshot.GpuResourceState != SurfaceGpuResourceState.Releasing ||
            !_lease.CompleteGpuRelease(token, true) || _coordinator.Snapshot.GpuResourceState != SurfaceGpuResourceState.Released)
            throw new InvalidOperationException("Missing simulated teardown acknowledgement");
        AssertDetached();
    }

    internal void AssertDetached()
    {
        if (!_lease.Current.IsEmpty || !_input.IsEmpty || CanInput(_previous) || _coordinator.IsCurrent(_previous))
            throw new InvalidOperationException("Leaked a display or input lease");
    }

    private bool CanInput(SurfaceMountToken token) => _lease.IsCurrent(token) && _input == token &&
        SurfaceInputPolicy.Embedded(true, false, false, true);
}
