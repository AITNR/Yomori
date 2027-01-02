using Yomori.Contracts;
using Yomori.Lan;
using Yomori.WebBridge;

// Real in-memory pairing and revocation, fake Host. No IPC, disk journal or executor.
internal sealed class Fixture : IWebTaskHost, IDisposable
{
    internal sealed class Clock : TimeProvider
    {
        internal TimeSpan Elapsed;
        internal TimeSpan WallOffset;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + Elapsed + WallOffset;
    }
    internal readonly Clock Time = new();
    internal readonly Guid Workspace = Guid.NewGuid(), Epoch = Guid.NewGuid(), Original = Guid.NewGuid();
    internal readonly string Batch = Guid.NewGuid().ToString("N");
    internal readonly CancellationTokenSource Revoked = new();
    internal readonly PairingSessionStore Sessions;
    private readonly string _token;
    internal readonly WebTaskOperations Bridge;
    internal readonly WebStartTarget Start;
    internal readonly WebStopTarget Stop;
    internal WebStartPlan? Plan;
    internal WebStopPlan? Active;
    internal WebTaskGrant Grant;
    internal int Starts, Stops, Checks, Reads, HistoryReads, ChannelReads;
    internal Guid Sent, Read;
    internal WebStopTarget? Stopped, ChannelRead;
    internal Func<Guid, Task<Reply>>? OnStart;
    internal Func<Task<Reply>>? OnStop;
    internal Func<Guid, Task<Reply>>? OnRead;
    internal Func<int, Reply>? History;
    internal Func<Reply>? OnChannel;
    internal Func<Task>? OnCheck;
    internal bool WriteCancelled;

    internal Fixture()
    {
        Sessions = new(Workspace, Time);
        _token = Sessions.Exchange(Sessions.IssueCode().Code!, nameof(Fixture))!.Token;
        var device = Sessions.State().Devices.Single().DeviceId;
        if (!Sessions.Approve(device, ["a", "b", ""])) throw new InvalidOperationException();
        Grant = new(Workspace, device, Epoch, Guid.NewGuid(), Time.GetUtcNow().AddHours(1),
            [new("slot", "a", true, true, true), new("slot", "b", true, true, true), new("slot", "", true, true, true)],
            Revoked.Token);
        Bridge = new(Workspace, Epoch, this, Time);
        Start = new(Workspace, Epoch, "1970-01-01", 3, "profile-1", "slot", null);
        Stop = new(Workspace, Epoch, Batch, "a");
        Plan = new(Start, new string('A', 64),
            [new("a", [new("", 5, true), new("alpha", 0, false)]), new("b", [new("beta", 0, false)])]);
        Active = new(Stop, Start.Slot, Original);
    }

    internal BridgeTaskAccess? Access() => Sessions.Authorize(_token) is { } device ? new(device, Grant) : null;
    internal Task<WebTaskConfirmation?> Prepare(WebTaskIntent intent) => Bridge.PrepareStartAsync(Access, intent, Start);
    internal async Task<WebTaskConfirmation> Ticket(bool stop = false) => (stop
        ? await Bridge.PrepareStopAsync(Access, Bridge.NewIntent(), Stop)
        : await Prepare(Bridge.NewIntent())) ?? throw new InvalidOperationException("Missing test approval");
    internal Task<WebTaskReceipt> Submit(WebTaskConfirmation ticket) =>
        Bridge.ConfirmAsync(Access, ticket.Intent, ticket.Confirmation, stop: ticket.Stop);
    internal Task<WebTaskReceipt> Poll(WebTaskConfirmation ticket) => Bridge.QueryAsync(Access, ticket.Operation);
    internal Reply Fault(string code, bool maybe = false) => new(Guid.NewGuid(), new(Epoch, 1),
        new(code, "stage", "do not project", "do not project", maybe));
    internal Reply Run(Guid operation, string state = "running", string? batch = null)
    {
        batch ??= Batch;
        DateTimeOffset? end = state == "running" ? null : Time.GetUtcNow();
        return new(Guid.NewGuid(), new(Epoch, 2), Run: new(operation, batch, Start.Slot, state, Time.GetUtcNow(), end,
            Channels: [new("a", null, null, null, state, Finished: end), new("b", null, null, null, state, Finished: end)]),
            ObjectId: batch, Revision: Start.Revision);
    }

    public async Task<WebStartPlan?> PreflightAsync(WebTaskGrant grant, WebStartTarget target, CancellationToken ct)
    {
        Interlocked.Increment(ref Checks);
        if (OnCheck != null) await OnCheck();
        return Plan;
    }
    public Task<WebStopPlan?> CheckStopAsync(WebTaskGrant grant, WebStopTarget target, CancellationToken ct) => Task.FromResult(Active);
    public Task<Reply> StartCheckedAsync(WebTaskGrant grant, WebStartPlan plan, Guid operation, CancellationToken ct)
    {
        Interlocked.Increment(ref Starts);
        Sent = operation;
        ct.Register(() => WriteCancelled = true);
        return OnStart?.Invoke(operation) ?? Task.FromResult(Run(operation));
    }
    public Task<Reply> StopCheckedAsync(WebTaskGrant grant, WebStopPlan plan, CancellationToken ct)
    {
        Interlocked.Increment(ref Stops);
        Stopped = plan.Target;
        return OnStop?.Invoke() ?? Task.FromResult(new Reply(Guid.NewGuid(), new(Epoch, 2), ObjectId: plan.Target.Batch));
    }
    public Task<Reply> ReadOperationAsync(Guid epoch, Guid operation, CancellationToken ct)
    {
        Interlocked.Increment(ref Reads);
        Read = operation;
        return OnRead?.Invoke(operation) ?? Task.FromResult(Fault("unknown"));
    }
    public Task<Reply> ReadHistoryAsync(Guid epoch, int offset, CancellationToken ct)
    {
        Interlocked.Increment(ref HistoryReads);
        return Task.FromResult(History?.Invoke(offset) ?? new Reply(Guid.NewGuid(), new(epoch, 1), History: []));
    }
    public Task<Reply> ReadChannelAsync(WebStopTarget target, CancellationToken ct)
    {
        Interlocked.Increment(ref ChannelReads);
        ChannelRead = target;
        return Task.FromResult(OnChannel?.Invoke() ?? Run(Original));
    }
    public void Dispose()
    {
        Sessions.Dispose();
        Revoked.Dispose();
    }
}
