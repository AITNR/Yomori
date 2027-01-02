using Yomori.Contracts;
using Yomori.Lan;

namespace Yomori.WebBridge;

internal static class WebProjection
{
    internal static WebSnapshot Snapshot(Snapshot snapshot, DeviceGrant grant, DateTimeOffset now)
    {
        var channels = grant.Channels.ToHashSet(StringComparer.Ordinal);
        bool visible(string channel) => channels.Contains(channel);
        var today = snapshot.Today.Select(slot =>
        {
            if (slot.Queues is { Length: > 0 })
            {
                var queues = slot.Queues.Where(queue => visible(queue.Channel))
                    .Select(queue => new WebQueue(queue.Channel, [.. queue.Tasks])).ToArray();
                return new WebSlot(slot.Id, slot.Time, queues.SelectMany(queue => queue.Tasks).Distinct(StringComparer.Ordinal).ToArray(),
                    queues.Select(queue => queue.Channel).Distinct(StringComparer.Ordinal).ToArray(), queues);
            }
            // Aggregate task IDs have no channel ownership without per-queue data.
            var allowed = slot.Channels.Where(visible).ToArray();
            return new WebSlot(slot.Id, slot.Time,
                allowed.Length > 0 && allowed.Length == slot.Channels.Length ? slot.Tasks : [], allowed, []);
        }).Where(slot => slot.Channels.Length != 0).ToArray();
        var visibleTaskIds = today.SelectMany(slot => slot.Tasks).ToHashSet(StringComparer.Ordinal);
        var tasks = snapshot.Tasks.Where(t => visibleTaskIds.Contains(t.Id))
            .Select(t => new WebTask(t.Id, t.Name, t.Enabled)).ToArray();
        // Desktop warnings and the unread counter cover all channels, including hidden ones.
        return new(new(snapshot.Position.Epoch, snapshot.Position.Sequence), now, snapshot.Revision, snapshot.Automatic,
            snapshot.Maintenance, null, snapshot.TodayKey, 0, tasks, today, Channels(snapshot, visible),
            Run(snapshot.Active, visible), Run(snapshot.Latest, visible));
    }

    private static WebChannel[] Channels(Snapshot snapshot, Func<string, bool> visible)
    {
        var configured = snapshot.Profile?.Channels ?? [];
        var agents = snapshot.Agents ?? [];
        var ids = configured.Select(c => c.Id).Concat(agents.Select(a => a.Channel)).Prepend("");
        return ids.Where(visible).Distinct(StringComparer.Ordinal).Select(id =>
        {
            if (id.Length == 0)
                return new WebChannel("", "本机", snapshot.CanRunLocal, true, snapshot.CanRunLocal ? "local" : "disabled");
            var channel = configured.FirstOrDefault(c => c.Id == id);
            var agent = agents.FirstOrDefault(a => a.Channel == id);
            // RdpChannel.DisplayName falls back to the Windows account for unnamed channels.
            var name = channel?.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Equals(channel?.Account?.Trim(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals(channel?.Host?.Trim(), StringComparison.OrdinalIgnoreCase)) name = "未命名通道";
            var readiness = agent?.Readiness switch
            {
                "ready" or "offline" or "pending" or "busy" or "disabled" or "target" or "manifest" or
                    "incompatible" or "privilege" or "session" or "identity" => agent.Readiness,
                _ => "unknown"
            };
            return new WebChannel(id, name, channel?.Enabled ?? readiness != "disabled", agent?.Online == true, readiness);
        }).ToArray();
    }

    internal static string State(string state) => state switch
    {
        "running" or "started" or "launched" or "completed" or "done" or "failed" or "stopped" or "timeout" or
            "uncertain" or "interrupted" or "acknowledged" => state,
        _ => "unknown"
    };

    internal static WebRun[] History(IEnumerable<RunInfo> runs, DeviceGrant grant)
    {
        var allowed = grant.Channels.ToHashSet(StringComparer.Ordinal);
        return runs.Select(run => Run(run, allowed.Contains)).Where(run => run != null).Cast<WebRun>().ToArray();
    }

    internal static WebRun? Run(RunInfo? run, Func<string, bool> visible)
    {
        if (run == null) return null;
        var source = run.Channels ?? [new ChannelRun(run.Channel, null, null, null, run.State, run.ExitCode, Finished: run.Finished)];
        var channels = source
            .Where(c => visible(c.Channel))
            .Select(c => new WebChannelRun(c.Channel, State(c.State), c.ExitCode, null, c.Finished)).ToArray();
        if (channels.Length == 0) return null;
        // Host settles the batch from the worst channel. Its result is private on a partial grant.
        var complete = channels.Length == source.Length;
        return new(run.Batch, run.Slot, complete ? State(run.State) : "unknown", run.Started,
            complete ? run.Finished : null, complete ? run.ExitCode : null, null, channels);
    }
}
