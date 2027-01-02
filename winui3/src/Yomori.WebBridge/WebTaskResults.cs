using Yomori.Contracts;
using static Yomori.WebBridge.WebTaskState;

namespace Yomori.WebBridge;

// Project only fixed outcomes. Never return Host fault text, channel details or command IDs.
internal static class WebTaskResults
{
    internal static bool BatchId(string? id) => Guid.TryParseExact(id, "N", out var batch) &&
        batch != Guid.Empty && id == batch.ToString("N");

    internal static bool Unavailable(Exception ex) => ex is IOException or TimeoutException or OperationCanceledException
        or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException;

    private static WebTaskState Outcome(string state, DateTimeOffset? finished) => (state, finished) switch
    {
        ("running", null) => Running,
        ("completed", not null) => Completed,
        ("stopped", not null) => Stopped,
        ("failed", not null) => Failed,
        ("timeout", not null) => WebTaskState.Timeout,
        _ => Unknown
    };

    private static WebTaskReceipt StartResult(WebTaskReceipt pending, WebStartPlan plan, RunInfo? run)
    {
        if (run == null || run.Operation != pending.Operation || !BatchId(run.Batch) ||
            pending.Batch != null && pending.Batch != run.Batch || run.Slot != plan.Target.Slot ||
            run.Channels == null || !run.Channels.Select(c => c?.Channel).SequenceEqual(plan.Queues.Select(q => q.Channel)))
            return pending;
        var state = Outcome(run.State, run.Finished);
        // Host settles the whole batch only after every queue has settled. Never report
        // aggregate success on a partial, inconsistent or interrupted journal record.
        if (state is not (Running or Unknown))
        {
            // Same precedence as HostState.Severity. Unknown or unfinished queues invalidate the aggregate.
            static int Severity(ChannelRun c) => Outcome(c.State, c.Finished) switch
            {
                Completed => 0, Stopped => 1, WebTaskState.Timeout => 2, Failed => 3, _ => 4
            };
            var worst = run.Channels.MaxBy(Severity);
            if (worst == null || Severity(worst) == 4 || worst.State != run.State) return pending;
        }
        return new(pending.Operation, state, run.Batch);
    }

    internal static WebTaskReceipt Submitted(WebTaskConfirmation ticket, WebStartPlan? start, Reply reply)
    {
        var pending = new WebTaskReceipt(ticket.Operation, Unknown, ticket.Stop?.Batch);
        if (reply.Position?.Epoch != (start?.Target.Epoch ?? ticket.Stop!.Epoch)) return pending;
        if (reply.Error is { } error)
            return !error.MayHaveApplied && reply.Run == null && error.Code is
                "denied" or "invalid" or "rejected" or "stale" or "revision" or "storage" or "busy" or "setup-required"
                ? pending with { State = Rejected } : pending;
        if (start == null)
            return reply.ObjectId == ticket.Stop!.Batch ? pending with { State = StopRequested } : pending;
        if (reply.ObjectId != reply.Run?.Batch || reply.Revision != start.Target.Revision) return pending;
        return StartResult(pending, start, reply.Run);
    }

    internal static async Task<WebTaskReceipt> QueryAsync(IWebTaskHost host, WebTaskReceipt previous,
        WebStartPlan? start, WebStopPlan? stop, CancellationToken ct)
    {
        var pending = previous with { State = Unknown };
        if (stop != null)
        {
            // Never ask for the latest run or use the stop receipt as a Host Operation.
            var reply = await host.ReadChannelAsync(stop.Target, ct).WaitAsync(ct).ConfigureAwait(false);
            if (reply.Position?.Epoch != stop.Target.Epoch || reply.Error != null || reply.ObjectId != stop.Target.Batch ||
                reply.Run is not { Channels: { } channels } run || run.Batch != stop.Target.Batch ||
                run.Operation != stop.RunOperation || run.Slot != stop.Slot) return pending;
            var matches = channels.Where(c => c?.Channel == stop.Target.Channel).Take(2).ToArray();
            if (matches.Length != 1) return pending;
            var state = Outcome(matches[0].State, matches[0].Finished);
            return state == Running ? previous : new(previous.Operation, state, stop.Target.Batch);
        }

        var target = start!.Target;
        var record = await host.ReadOperationAsync(target.Epoch, previous.Operation, ct).WaitAsync(ct).ConfigureAwait(false);
        if (record.Position?.Epoch != target.Epoch || record.Error?.MayHaveApplied == true) return pending;
        if (record.Error == null)
        {
            if (record.Revision != target.Revision || record.ObjectId != record.Run?.Batch) return pending;
            return StartResult(pending, start, record.Run);
        }
        if (record.Error.Code == "rejected" && record.Run == null && previous.Batch == null)
            return pending with { State = Rejected };
        if (record.Error.Code != "unknown" || record.Run != null) return pending;

        // A miss is inconclusive even after scanning history. Bound work on a long journal.
        for (int page = 0; page < 20; page++)
        {
            ct.ThrowIfCancellationRequested();
            var reply = await host.ReadHistoryAsync(target.Epoch, page * Protocol.PageSize, ct).WaitAsync(ct).ConfigureAwait(false);
            if (reply.Position?.Epoch != target.Epoch || reply.Error != null || reply.History == null) break;
            var matches = reply.History.Where(r => r?.Operation == previous.Operation).Take(2).ToArray();
            if (matches.Length != 0) return matches.Length == 1 ? StartResult(pending, start, matches[0]) : pending;
            if (!reply.More || reply.History.Length != Protocol.PageSize) break;
        }
        return pending;
    }
}
