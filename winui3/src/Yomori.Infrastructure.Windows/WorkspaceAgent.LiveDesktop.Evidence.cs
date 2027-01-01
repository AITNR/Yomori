namespace Yomori.Backend.Windows;

// The command arms this before releasing the capture gate. Only the producer
// confirms the new GPU sample. A stalled viewer need not return another slot.
internal sealed class DesktopEvidence
{
    private readonly object _gate = new();
    private TaskCompletionSource<long>? _pending;
    private string? _focus;
    private long _release;

    internal Task<long> Arm(string focus, long release)
    {
        lock (_gate)
        {
            _pending?.TrySetResult(0);
            _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _focus = focus;
            _release = release;
            return _pending.Task;
        }
    }

    internal void Confirm(long ticks, string? focus)
    {
        lock (_gate)
        {
            if (_pending == null || ticks <= _release) return;
            _pending.TrySetResult(focus == _focus ? ticks : 0);
            _pending = null;
        }
    }

    internal static async Task<long> WaitAsync(Task<long> task, TimeSpan timeout, CancellationToken token)
    {
        try { return await task.WaitAsync(timeout, token).ConfigureAwait(false); }
        catch (TimeoutException) { return 0; }
    }
}
