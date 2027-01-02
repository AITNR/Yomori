using System.Collections.Concurrent;
using Yomori.Contracts;
using Yomori.ViewModels;
using static Yomori.ViewModels.HostSession;

internal sealed class Fixture(string root, Guid workspace) : IEndpoint
{
    internal static Snapshot Initial() => new(new(Guid.NewGuid(), 10), 5, false, new(2, true), [],
        [new("slot", null, [], [])], null, null, 0, false, null, TodayKey: "2030-01-01", TodayScope: "daily",
        Profile: new("v1", "system", false, false, true, [], Policy: new("off", false, false, false,
            "off", 1234, DateTimeOffset.UtcNow, 0, 0, false, false)));
    internal volatile Snapshot View = Initial();
    internal Func<Command, Guid, CancellationToken, Task<Reply>>? Respond;
    internal int Reads, Attachments, Witnesses, ExitChecks;
    internal Guid Observation { get; private set; }
    internal bool EmptyObservation { get; set; }
    internal bool FailRead { get; set; }
    internal bool FailExit { get; set; }
    internal Action? OnRead { get; set; }
    internal ConcurrentQueue<string> Calls = new();
    public PendingStore Journal { get; } = new(root, workspace);
    public async Task<Attachment> AttachAsync(bool launch, string[] grants, McpGrant? mcp, CancellationToken token)
    {
        Attachments++;
        var (view, observation) = await ReadAsync(token);
        return new(view, observation, launch, "online");
    }
    public Task<(Snapshot View, Guid Observation)> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Reads++;
        OnRead?.Invoke();
        if (FailRead) return Task.FromException<(Snapshot, Guid)>(new IOException());
        Observation = EmptyObservation ? Guid.Empty : Guid.NewGuid();
        return Task.FromResult((View, Observation));
    }
    public Task<Reply> SendAsync(Command c, Guid epoch, CancellationToken token)
    {
        Calls.Enqueue(c.Method);
        return Respond != null ? Respond(c, epoch, token) : Default(c);
    }
    internal Task<Reply> Default(Command c, Fault? fault = null)
    {
        if (fault == null && c.Method is "prepare-shutdown" or "resume")
            View = View with { Maintenance = c.Method == "prepare-shutdown", Position = View.Position with { Sequence = View.Position.Sequence + 1 } };
        return Task.FromResult(new Reply(Guid.NewGuid(), View.Position, fault, Changes: []));
    }
    public IExitWitness Track(Snapshot view)
    {
        Witnesses++;
        return new Witness(this);
    }
    private sealed class Witness(Fixture fixture) : IExitWitness
    {
        public Task ConfirmExitAsync(CancellationToken ct)
        {
            fixture.ExitChecks++;
            return fixture.FailExit ? Task.FromException(new TimeoutException()) : Task.CompletedTask;
        }
        public void Dispose() => fixture.Witnesses--;
    }
}
