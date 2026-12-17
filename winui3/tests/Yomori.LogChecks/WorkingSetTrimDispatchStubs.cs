namespace Microsoft.UI.Dispatching;

// Only the UI queue and timer are substituted. Tests link the real scheduler and inject a trim recorder.
internal sealed class DispatcherQueue
{
    private readonly Queue<Action> _queued = new();

    public bool HasThreadAccess { get; set; } = true;
    public DispatcherQueueTimer? Timer { get; private set; }

    public bool TryEnqueue(Action action)
    {
        _queued.Enqueue(action);
        return true;
    }

    public DispatcherQueueTimer CreateTimer() => Timer = new();

    public void Drain()
    {
        HasThreadAccess = true;
        while (_queued.TryDequeue(out var action)) action();
    }
}

internal sealed class DispatcherQueueTimer
{
    public bool IsRepeating { get; set; }
    public TimeSpan Interval { get; set; }
    public bool IsRunning { get; private set; }
    public event Action<DispatcherQueueTimer, object>? Tick;

    public void Start() => IsRunning = true;
    public void Stop() => IsRunning = false;

    // Capture callbacks before stop or disposal to simulate a tick already queued on the UI thread.
    public Action CaptureTick()
    {
        var tick = Tick;
        return () => tick?.Invoke(this, EventArgs.Empty);
    }

    public void Fire()
    {
        if (!IsRunning) return;
        if (!IsRepeating) IsRunning = false;
        Tick?.Invoke(this, EventArgs.Empty);
    }
}
