using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Host;
using Yomori.Lan;
using Yomori.Models;
using Yomori.Services;
using Yomori.WebBridge;

internal static class HostRolloverChecks
{
    private const string Before = "2032-02-28", After = "2032-02-29";
    private const string Allowed = "a0000001", Hidden = "b0000002";

    // Midnight in this zone is still the previous UTC day, independent of the machine's zone.
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _utc = new(2032, 2, 28, 15, 59, 59, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.CreateCustomTimeZone(
            "fixture", TimeSpan.FromHours(8), "fixture", "fixture");
        public override DateTimeOffset GetUtcNow() => _utc;
        internal void Step() => _utc = _utc.AddSeconds(1);
    }

    internal static async Task RunAsync(Guid id, Workspace workspace, Action<bool, string> check)
    {
        var config = new AppConfig();
        config.Rdp.Channels = [new() { Id = Allowed, Name = "Visible" }, new() { Id = Hidden, Name = "Private" }];
        new ConfigManager(Path.Combine(workspace.Root, "config.json")).Save(config);
        var path = Path.Combine(workspace.Root, "daily_orchestration.v2.json");
        var calendar = new CalendarDocument();
        foreach (var day in new[] { Before, After })
        {
            CalendarQueue Queue(string channel)
            {
                var task = day + "-" + channel;
                calendar.Library.Add(new() { Id = task, Task = new() { Name = task } });
                return new() { ChannelId = channel, Entries = [new() { TaskId = task }] };
            }
            var hidden = Queue(Hidden);
            calendar.Days[day] = [new() { Id = day, Queues = [hidden, Queue(Allowed)] },
                new() { Id = day + "-private", Queues = [hidden.Copy()] }];
        }
        if (!new CalendarStore(path).Save(calendar, 0)) throw new IOException("Failed to seed rollover calendar.");
        var original = File.ReadAllBytes(path);
        var clock = new Clock();
        using var host = new HostState(workspace, false, clock, null, false, false);
        using var sessions = new PairingSessionStore(id, clock);
        var ticket = sessions.Exchange(sessions.IssueCode().Code!, "rollover")!;
        if (!sessions.Approve(sessions.State().Devices.Single().DeviceId, [Allowed]))
            throw new InvalidOperationException("Failed to approve rollover fixture.");
        DeviceGrant Grant() => sessions.Authorize(ticket.Token) ?? throw new InvalidOperationException("Missing read grant.");
        Task<Reply> Read(Command command) => host.DispatchAsync(new(Guid.NewGuid(), host.Epoch, command),
            Environment.ProcessId, default, webReadOnly: true);

        async Task<Cursor> SnapshotAsync(string day)
        {
            var reply = await Read(new("snapshot"));
            var raw = reply.Snapshot ?? throw new InvalidOperationException("Missing rollover snapshot.");
            string visible = day + "-" + Allowed, hidden = day + "-" + Hidden;
            check(reply.Error == null && !reply.More && raw.Position == reply.Position && raw.Position.Epoch == host.Epoch &&
                raw.Revision == calendar.Revision && raw.TodayKey == day && raw.TodayScope == day &&
                raw.Active == null && raw.Latest == null && !raw.Maintenance, $"idle Host snapshot mismatch on {day}");
            check(raw.Profile?.Channels is [{ Id: Allowed }, { Id: Hidden }] && raw.Tasks.Length == 4 &&
                raw.Today is [{ Id: var slot, Queues: [{ Channel: Hidden, Tasks: [var b] }, { Channel: Allowed, Tasks: [var a] }] },
                    { Id: var other, Queues: [{ Channel: Hidden, Tasks: [var only] }] }] &&
                slot == day && other == day + "-private" && a == visible && b == hidden && only == hidden,
                $"Host did not resolve both queues and the private slot on {day}");
            var view = WebProjection.Snapshot(raw, Grant(), clock.GetUtcNow());
            check(view.Position == new WebCursor(raw.Position.Epoch, raw.Position.Sequence) && view.TodayKey == day &&
                view.Revision == calendar.Revision && view.Channels is [{ Id: Allowed }] &&
                view.Today is [{ Id: var key, Channels: [Allowed], Tasks: [var task], Queues: [{ Channel: Allowed, Tasks: [var entry] }] }] &&
                key == day && task == visible && entry == visible && view.Tasks is [{ Id: var item, Name: var name }] &&
                item == visible && name == visible, $"Web projection leaked or lost a slot, queue or task on {day}");
            return new(view.Position.Epoch, view.Position.Sequence);
        }

        async Task ChangesAsync(Cursor from, bool changed, string phase)
        {
            var reply = await Read(new("changes", After: from));
            var request = new BridgeRequest(Guid.NewGuid(), "changes", Epoch: from.Epoch, Sequence: from.Sequence);
            var bridge = HostReadBridge.ProjectReply(request, Grant(), reply);
            check(reply.Error == null && reply.Position.Epoch == host.Epoch && (changed
                ? reply.Position.Sequence == from.Sequence + 1 && reply.Changes is [{ Kind: "day", Id: After, Sequence: var seq }] &&
                    seq == reply.Position.Sequence
                : reply.Position == from && reply.Changes is []), $"unexpected Host changes at {phase}");
            check(bridge.Status == "ok" && (changed
                ? bridge.Changes is [{ Kind: "refresh", Sequence: 0, Id: null }]
                : bridge.Changes is []), $"unexpected Web invalidation at {phase}");
        }

        // Program.cs finishes the first tick before accepting Web reads. That tick must establish
        // the baseline even if the very next tick is already on the following local date.
        var start = new Cursor(host.Epoch, 0);
        await ChangesAsync(start, false, "construction");
        await host.TickAsync(default);
        var previous = await SnapshotAsync(Before);
        check(previous == start, "startup tick emitted a change");
        await ChangesAsync(previous, false, "startup");
        clock.Step();
        await host.TickAsync(default);
        await ChangesAsync(previous, true, "midnight");
        var current = await SnapshotAsync(After);
        check(current == (previous with { Sequence = previous.Sequence + 1 }), "snapshot missed the day cursor");
        await ChangesAsync(current, false, "refreshed snapshot");
        clock.Step();
        await host.TickAsync(default);
        await ChangesAsync(previous, true, "old cursor replay");
        await ChangesAsync(current, false, "next same-day tick");
        check(!Directory.EnumerateFiles(workspace.Operations).Any() && File.ReadAllBytes(path).SequenceEqual(original),
            "idle rollover wrote an operation, claim or calendar edit");
    }
}
