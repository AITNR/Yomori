using Yomori.UseCases.Runs;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private readonly SemaphoreSlim _runWaiters = new(16, 16);

    private bool SupportsScriptOnly(string id) => ListRuntimesUnsafe().Any(ch => ch.Id == id && ch.AgentOnline &&
        ch.AgentImpl == "rust" && Version.TryParse(ch.AgentVersion, out var v) && v >= new Version(3, 2, 29));

    private async Task<object> RunStatusAsync(ToolArgs args, CancellationToken listener, bool wait)
    {
        var channel = args.EffectiveChannel;
        var after = args.AfterSeq ?? 0;
        if (after < 0 || args.TimeoutMs is < 1 or > 15000 || (!wait && args.TimeoutMs != null) ||
            (args.RunId == null && (string.IsNullOrWhiteSpace(channel) || wait && string.IsNullOrWhiteSpace(args.BatchId))) ||
            args.RunId != null && !InputId(args.RunId) || args.BatchId is { Length: not 12 } ||
            args.DiagnosticId != null || args.Tasks != null || args.Task != null || args.StopScriptOnly != null ||
            args.ChannelId != null || args.LogLines != null || args.Cursor != null || args.Limit != null) return Err("RUN_ARGUMENTS_INVALID");
        if (wait && !_runWaiters.Wait(0)) return Err("RUN_WAIT_LIMIT");
        try
        {
            // Check cursor and capture the signal in one owner-thread turn. Never
            // block the UI or switch to a replacement run while awaiting changes.
            var snapshot = await OnUiAsync(() =>
            {
                var scope = _queue.Evidence?.Find(channel, args.BatchId, args.RunId);
                return (scope, signal: wait && scope != null && scope.End == null && scope.Seq == after &&
                    (args.RunId == null || scope.Items.Any(x => x.Id == args.RunId && !x.Terminal)) ? scope.Changed.Task : null);
            }).ConfigureAwait(false);
            if (snapshot.scope == null) return Err("RUN_NOT_FOUND");
            if (snapshot.signal != null)
            {
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(listener);
                await Task.WhenAny(snapshot.signal, Task.Delay(args.TimeoutMs ?? 5000, timer.Token)).ConfigureAwait(false);
                timer.Cancel();
            }
            return await OnUiAsync(() => SkyListenerCurrent(listener) ?
                Ok(snapshot.scope.Snapshot(after, args.Detail ?? wait, args.RunId)) : Err("RUN_RETIRED")).ConfigureAwait(false);
        }
        finally { if (wait) _runWaiters.Release(); }
    }
}
