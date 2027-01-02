using System.Threading.Channels;
using Yomori.Backend;
using Yomori.Contracts;

namespace Yomori.Host;

// Link the real tray and run controls. Only the journal, other Host operations and
// the two waiting queues are fixtures. No shell, persistent workspace or agent.
internal sealed partial class HostState : ICalendar, IExecutor
{
    private sealed record Entry(Command Intent, string State, RunInfo Run);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly RunOwner _owner;
    private readonly Channel<(Work, Completion)> _results = Channel.CreateUnbounded<(Work, Completion)>();
    private readonly List<(string Kind, string? Batch)> _changes = [];
    private Guid? _active;
    private bool _blocked, _maintenance;
    private bool ShuttingDown { get; set; }
    private bool ShutdownPending { get; set; }
    private Guid? _autoExit => null;
    private Guid? _repairOperation => null;
    private Guid? _inputOperation => null;
    private Guid? _modelImport => null;
    private bool _readingReplay => false;
    private sealed record Packages(bool Busy);
    private Packages _packages = new(false);
    private bool Unresolved(Entry entry) => entry.State == "uncertain" ||
        (entry.State == "running" && _active != entry.Intent.Operation);
    private Cursor Position { get; } = new(Guid.NewGuid(), 0);
    private void Changed(string kind, string? batch) => _changes.Add((kind, batch));
    private Reply Failure(Guid id, string code, string stage, string message, string action, bool uncertain = false) =>
        new(id, Position, new(code, stage, message, action, uncertain));
    private Reply Busy(Guid id) => Failure(id, "busy", "admission", "", "");

    private HostState() => _owner = new(this, this, TimeProvider.System);
    public long Revision => 1;
    public IReadOnlyList<Work> Claim(string batch, string slot, long revision, bool automatic, DateTimeOffset now,
        string? channel, string? day, string? rule)
    {
        Launch[] steps = [new(null, 0, 3600, "wait", [])];
        return [new(batch, slot, "local", steps, "", null, null),
                new(batch, slot, "remote", steps, "r", "generation", "cmd")];
    }
    public void Bind(Work work) { }
    public Task AdvanceAsync(DateTimeOffset now, Action<string, long> due, Action<string> diagnostic) => Task.CompletedTask;
    public async Task<Completion> ExecuteAsync(Work work, CancellationToken stop, Func<bool> scriptOnly, RunPause pause)
    {
        await Task.Delay(Timeout.Infinite, stop);
        throw new InvalidOperationException("Unexpected completion");
    }

    private Func<bool> Begin(Guid op, string batch)
    {
        _owner.Start(batch, "slot", Revision, false, plans =>
        {
            var lanes = plans.Select(w => new ChannelRun(w.Channel, w.Claim, w.Command, w.Generation, "running")).ToArray();
            _entries[op] = new(new Command("start", op), "running",
                new(op, batch, "slot", "running", DateTimeOffset.UnixEpoch, Channels: lanes));
        }, (work, result) => _results.Writer.TryWrite((work, result)));
        _active = op;
        return ReadTrayMenu().Stop ?? throw new InvalidOperationException("Active queues must be stoppable");
    }

    private async Task StopAndSettle(Func<bool> stop)
    {
        var batch = _owner.ActiveBatch;
        var before = _changes.Count;
        Check(stop() && !stop() && ReadTrayMenu().Stop == null, "one request per batch");
        Check(_changes.Count == before + 1 && _changes[^1] == ("stop-requested", batch), "one change");
        Check(_owner.ActiveBatch == batch, "request is not settlement");
        for (int i = 0; i < 2; i++)
        {
            var (work, result) = await _results.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Check(work.Batch == batch && result.State == "stopped", "both queues cancelled");
            Check(_owner.Settle(work, result, out var final) && final == (i == 1), "single settlement");
        }
        _entries.Clear();
        _active = null;
        Check(!stop() && ReadTrayMenu().Stop == null, "idle never starts");
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    public static async Task Main()
    {
        var host = new HostState();
        Check(host.ReadTrayMenu().Stop == null, "empty");
        var first = host.Begin(Guid.NewGuid(), "batch-a");
        void Denied(string reason) => Check(host.ReadTrayMenu().Stop == null && !first() && host._changes.Count == 0, reason);
        Check(host._gate.Wait(0), "menu released gate");
        try { Denied("busy"); }
        finally { host._gate.Release(); }
        host._blocked = true;
        Denied("blocked");
        host._blocked = false;
        host._maintenance = true;
        Denied("maintenance");
        host._maintenance = false;
        host.ShuttingDown = true;
        Denied("closing");
        host.ShuttingDown = false;
        host.ShutdownPending = true;
        Denied("shutdown pending");
        host.ShutdownPending = false;
        host._packages = new(true);
        Denied("package busy");
        host._packages = new(false);
        var other = Guid.NewGuid();
        var running = host._entries.Single().Value;
        host._entries.Add(other, running with { State = "uncertain", Intent = new Command("start", other) });
        Denied("unresolved journal");
        host._entries.Remove(other);
        await host.StopAndSettle(first);
        var next = host.Begin(other, "batch-b");
        Check(!first(), "new run while menu open");
        await host.StopAndSettle(next);
        var sameBatch = host.Begin(Guid.NewGuid(), "batch-b");
        Check(!next(), "operation changed");
        await host.StopAndSettle(sameBatch);
        var sameOperation = host.Begin(other, "batch-c");
        Check(!next(), "batch changed");
        await host.StopAndSettle(sameOperation);
    }
}
