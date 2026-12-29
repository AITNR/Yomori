namespace Yomori.Services;

// Constructed per RunAsync, for one expected account/workspace, segment and cancellation scope.
// Seal admission BEFORE the RPC. Never lend an in-flight or previous check to a later caller.
internal sealed class SkyAccountBatch(Func<CancellationToken, Task> verify, CancellationToken token)
{
    private readonly object _gate = new();
    private Task? _pending;

    internal Task CheckAsync()
    {
        token.ThrowIfCancellationRequested();
        lock (_gate) return _pending ??= StartAsync();
    }

    private async Task StartAsync()
    {
        await Task.Yield();
        lock (_gate) _pending = null;
        token.ThrowIfCancellationRequested();
        await verify(token);
        token.ThrowIfCancellationRequested();
    }
}
