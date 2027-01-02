using System.Threading.Channels;
using Yomori.Backend;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Host;

// Link the production run-control partial and owner. No listeners, processes, files or devices.
internal sealed partial class HostState
{
    private sealed record Entry(RunInfo Run);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, Entry> _entries = [];
    private Guid? _active;
    private readonly RunOwner _owner;
    private readonly bool _blocked = false, _maintenance = false;
    private Cursor Position { get; set; } = new(Guid.NewGuid(), 0);
    private void Changed(string kind, string? batch) => Position = Position with { Sequence = Position.Sequence + 1 };
    private Reply Failure(Guid id, string code, string stage, string message, string action, bool uncertain = false) =>
        new(id, Position, new(code, stage, message, action, uncertain));
    private Reply Busy(Guid id) => Failure(id, "busy", "admission", "", "");
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private const string Batch = "batch";
    private readonly Fixture _fixture = new();
    private HostState()
    {
        _owner = new(_fixture, _fixture, _fixture);
        _active = Guid.NewGuid();
        _owner.Start(Batch, "slot", 1, false, plans =>
        {
            var lanes = plans.Select(w => new ChannelRun(w.Channel, w.Claim, w.Command, w.Generation, "running")).ToArray();
            _entries.Add(_active.Value, new(new(_active.Value, Batch, "slot", "running", DateTimeOffset.UnixEpoch, Channels: lanes)));
        }, (work, result) => _fixture.Results.Writer.TryWrite((work, result)));
    }
    private async Task<Reply> SendAsync(Command c)
    {
        await _gate.WaitAsync();
        try { return await PauseRunAsync(Guid.NewGuid(), c, CancellationToken.None); }
        finally { _gate.Release(); }
    }
    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
    }
    public static async Task Main()
    {
        var old = (StatusFrame)AgentProtocol.Deserialize("""{"type":"status","id":"cmd","phase":"running"}""");
        Check(old.Paused == null && old.PauseRevision == null, "missing fields do not mean running");
        var legacy = AgentProtocol.Serialize(new SetPausedFrame { Id = "cmd", Paused = true });
        Check(!legacy.Contains("pauseRevision"), "legacy command shape");
        var state = AgentProtocol.Serialize(new StatusFrame { Id = "cmd", Paused = false, PauseRevision = 0 });
        Check(AgentProtocol.Deserialize(state) is StatusFrame { Paused: false, PauseRevision: 0 }, "explicit false preserved");
        var request = AgentProtocol.Serialize(new SetPausedFrame { Id = "cmd", Paused = false, PauseRevision = 2 });
        Check(AgentProtocol.Deserialize(request) is SetPausedFrame { Paused: false, PauseRevision: 2 }, "revision roundtrip");
        await new HostState().ExerciseAsync();
        Console.WriteLine("Run control checks passed");
    }
    private async Task ExerciseAsync()
    {
        var local = await _fixture.Local.Task.WaitAsync(Limit);
        await _fixture.Remote.Task.WaitAsync(Limit);
        var all = new Command("pause-run", Target: Batch);
        var one = all with { Channel = "r" };
        var resume = one with { Method = "resume-run" };
        ChannelRun Lane(string channel) => ProjectActiveRun()!.Channels!.Single(l => l.Channel == channel);
        Check(Lane("").CanPause && !Lane("r").CanPause, "missing receipt");
        Check((await SendAsync(one with { Name = "extra" })).Error?.Code == "invalid", "strict shape");
        Check((await SendAsync(one with { Target = "prior" })).Error?.Code == "stale", "wrong batch");
        Check((await SendAsync(one with { Channel = "missing" })).Error?.Code == "stale", "wrong channel");
        Check((await SendAsync(one)).Error?.Code == "unavailable", "no agent capability");
        Check((await SendAsync(all)).Error?.Code == "partial" && Lane("").CanResume, "batch reports unsupported member");
        Check((await SendAsync(resume with { Channel = "" })).Error == null, "local resume during admission");
        var deferred = _fixture.Deferred;
        Check(!_owner.BindAgent(deferred with { }, "wrong") && _owner.BindAgent(deferred, "g"), "original claim binds once");
        Check(!_owner.BindAgent(deferred, "other"), "generation cannot be replaced");
        _fixture.Report(new(0, false));
        Check(!Lane("r").CanPause, "stale projection cannot use bound generation");
        var op = _active!.Value;
        var run = _entries[op].Run;
        _entries[op] = new(run with { Channels = run.Channels!.Select(c => c.Channel == "r" ? c with { Generation = "g" } : c).ToArray() });
        Check(Lane("r").CanPause, "initial evidence");
        Check(_owner.SetPaused(Batch, "r", "claim-r", "other", "g", true) == null, "wrong command");
        Check(_owner.SetPaused(Batch, "r", "other", "cmd", "g", true) == null, "wrong claim");
        Check(_owner.SetPaused(Batch, "r", "claim-r", "cmd", "prior", true) == null, "wrong generation");
        Check(_fixture.Writes == 0, "no invalid writes");
        var batch = SendAsync(all);
        Check(await _fixture.TakeAsync() == new PauseReceipt(1, true), "first pause");
        var atPause = local.Elapsed;
        _fixture.Advance(60);
        Check(local.Elapsed == atPause && Lane("") is { State: "paused", CanResume: true, CanPause: false }, "local clock frozen");
        Check(Lane("r") is { State: "uncertain", CanPause: false, CanResume: false }, "write alone insufficient");
        Check(_entries.Values.Single().Run.Channels!.All(c => c.State == "running" && !c.CanPause && !c.CanResume), "journal intact");
        Check((await SendAsync(one)).Error != null && _fixture.Writes == 1, "pending intent not repeated");
        _fixture.Report(new(1, false));
        Check(!Lane("r").CanResume, "wrong state");
        _fixture.Report(new(0, true));
        Check(!Lane("r").CanResume, "stale revision");
        _fixture.Report(new(1, true));
        Check((await batch.WaitAsync(Limit)).Error == null && Lane("r").CanResume, "confirmed pause");
        var prior = Position;
        Check(Lane("r").CanResume && Position == prior, "stable snapshot");
        Check((await SendAsync(resume with { Channel = "" })).Error == null, "empty id only resumes local");
        _fixture.Advance(2);
        Check(local.Elapsed - atPause == TimeSpan.FromSeconds(2) && Lane("r").CanResume, "local duration and scope");
        var continuing = SendAsync(resume);
        Check(await _fixture.TakeAsync() == new PauseReceipt(2, false), "continue revision");
        _fixture.Report(null);
        var unknown = await continuing.WaitAsync(Limit);
        Check(unknown.Error is { Code: "uncertain", MayHaveApplied: true }, "disconnect is uncertain");
        _fixture.Report(new(1, true));
        Check(!Lane("r").CanResume && (await SendAsync(resume)).Error != null && _fixture.Writes == 2, "no replay after loss");
        _fixture.Report(new(2, false));
        Check(Lane("r").CanPause && _fixture.Writes == 2, "later evidence only updates observation");
        var last = SendAsync(all);
        Check(await _fixture.TakeAsync() == new PauseReceipt(3, true), "third intent");
        await _gate.WaitAsync().WaitAsync(Limit);
        try
        {
            Check(_owner.StopScript(Batch, "r", "cmd", g => g == "g"), "script-only stop");
            Check(_owner.Stop(Batch, null), "stop all while paused");
            _fixture.Report(new(3, true));
            Check(Lane("r") is { State: "stopping", CanResume: false } && Lane("").State == "stopping", "stop wins");
        }
        finally { _gate.Release(); }
        Check((await last.WaitAsync(Limit)).Error != null && _fixture.Writes == 3, "late receipt does not undo stop");
        for (var i = 0; i < 2; i++)
        {
            var (work, result) = await _fixture.Results.Reader.ReadAsync().AsTask().WaitAsync(Limit);
            Check(result.State == "stopped", "worker unblocked");
            Check(_owner.Settle(work, result, out var final) && final == (i == 1), "single finalization");
            Check(!_owner.Settle(work, result, out _), "duplicate ignored");
        }
        Check(_owner.ActiveBatch == null && (await SendAsync(one)).Error?.Code == "stale", "settled cannot be resumed");
    }

    private sealed class Fixture : TimeProvider, ICalendar, IExecutor
    {
        private long _seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Interlocked.Read(ref _seconds);
        internal void Advance(int seconds) => Interlocked.Add(ref _seconds, seconds);
        internal readonly TaskCompletionSource<RunPause> Local = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Remote = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Channel<(Work, Completion)> Results = Channel.CreateUnbounded<(Work, Completion)>();
        private readonly Channel<PauseReceipt> _requests = Channel.CreateUnbounded<PauseReceipt>();
        private readonly object _sync = new();
        private PauseReceipt? _status;
        internal int Writes;
        internal Work Deferred { get; private set; } = null!;
        internal void Report(PauseReceipt? status) { lock (_sync) _status = status; }
        internal Task<PauseReceipt> TakeAsync() => _requests.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        public long Revision => 1;
        public IReadOnlyList<Work> Claim(string batch, string slot, long revision, bool automatic, DateTimeOffset now,
            string? channel, string? day, string? rule)
        {
            Launch[] steps = [new(null, 0, 3600, "wait", [])];
            Deferred = new(batch, slot, "claim-r", steps, "r", null, "cmd", Admission: new(1, new(2027, 1, 1), "v"));
            return [new(batch, slot, "claim-local", steps, "", null, null), Deferred];
        }
        public void Bind(Work work) { }
        public Task AdvanceAsync(DateTimeOffset now, Action<string, long> due, Action<string> diagnostic) => Task.CompletedTask;
        public async Task<Completion> ExecuteAsync(Work work, CancellationToken stop, Func<bool> scriptOnly, RunPause pause)
        {
            if (work.Channel == "")
            {
                var wait = pause.WaitLocalAsync(TimeSpan.FromHours(1), stop);
                Local.SetResult(pause);
                await wait;
            }
            else
            {
                pause.BindRemote(() => { lock (_sync) return _status; }, (request, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref Writes);
                    return _requests.Writer.TryWrite(request);
                });
                Remote.SetResult();
                await Task.Delay(Timeout.Infinite, stop);
            }
            return new("completed", 0, null);
        }
    }
}
