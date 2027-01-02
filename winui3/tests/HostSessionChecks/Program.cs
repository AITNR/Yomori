using System.Collections.Concurrent;
using Yomori.Contracts;
using Yomori.ViewModels;

if (args.Length != 1 || !Path.IsPathFullyQualified(args[0])) throw new ArgumentException("Pass a dedicated scratch directory.");
var root = Directory.CreateDirectory(Path.Combine(args[0], Guid.NewGuid().ToString("N"))).FullName;
var workspace = Guid.NewGuid();
var fixture = new Fixture(root, workspace);
var posted = new ConcurrentQueue<Action>();
HostSession Session(TimeSpan? interval = null, bool unbound = false) => new(unbound ? Guid.Empty : workspace,
    posted.Enqueue, id => id == workspace ? fixture : throw new InvalidOperationException(), interval ?? TimeSpan.FromMinutes(1));
int count = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAILED: " + name);
    count++;
}
async Task Reject<T>(Func<Task> action, string name) where T : Exception
{
    try { await action(); }
    catch (T) { count++; return; }
    throw new Exception("Expected " + typeof(T).Name + ": " + name);
}
async Task Until(Func<bool> ready)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    while (!ready()) await Task.Delay(10, timeout.Token);
}
Command Edit() => new("profile", Guid.NewGuid(), fixture.View.Revision, "settings-import", "synthetic-digest", Version: "v1");
var basic = Session(unbound: true);
int notifications = 0;
basic.Changed += () => notifications++;
await Reject<InvalidOperationException>(() => basic.StartAsync(), "unbound");
basic.Bind(workspace);
await Reject<InvalidOperationException>(() => { basic.Bind(workspace); return Task.CompletedTask; }, "no rebind");
await basic.StartAsync(false);
Check(basic.Connected && basic.Current == fixture.View && basic.LaunchedEpoch == null, "attach only");
Check(notifications == 0 && !posted.IsEmpty, "notifications posted");
while (posted.TryDequeue(out var callback)) callback();
Check(notifications >= 1, "dispatcher delivery");
basic.SetDraft("calendar", true);
basic.SetDraft("channel", true);
basic.SetDraft("calendar", false);
basic.HasDrafts = false;
Check(basic.HasDrafts, "draft owners");
basic.SetDraft("channel", false);
Check(!basic.HasDrafts, "last owner released");
await Reject<InvalidOperationException>(() => basic.QueryAsync(Edit()), "readonly gate");
await Reject<InvalidOperationException>(() => basic.SendAsync(new("shutdown")), "no direct shutdown");
await Reject<InvalidOperationException>(() => basic.SendForEpochAsync(Edit(), Guid.NewGuid()), "retired epoch");
await Reject<InvalidOperationException>(() => basic.SendAsync(Edit() with { Revision = 4 }), "stale draft");
await Reject<InvalidOperationException>(() => basic.SendAsync(Edit() with { Version = "v0" }), "stale version");
await Reject<InvalidOperationException>(() => basic.SendAsync(new("settings", Guid.NewGuid(), 5)), "wrong settings baseline");
await Reject<InvalidOperationException>(() => basic.SendAsync(new("save-slot", Guid.NewGuid(), 5, Scope: "daily", ExpectedDay: "2029-12-31", Version: "v1")), "old day");
await Reject<InvalidOperationException>(() => basic.SendAsync(new("start", Guid.NewGuid(), 5, "slot", Scope: "daily", Version: "v1")), "wrong preflight day");
Check(fixture.Calls.IsEmpty, "invalid requests never sent");
await basic.SendAsync(new("settings-import", Revision: 5, Version: "v1"));
await basic.SendAsync(Edit());
Check(!basic.HasPending && fixture.Journal.Read() == null, "confirmed import");
await basic.DisposeAsync();
await basic.DisposeAsync();
while (posted.TryDequeue(out var callback)) callback();
Check(!basic.Connected && fixture.Calls.SequenceEqual(["settings-import", "profile"]), "frontend exit never shuts down Host");
await Until(() => !basic.Connected);
// A lost response must be recoverable by the original ID, even across a frontend restart.
var prompt = new Command("channel-prompt", Revision: 5, Channel: "ch", Version: "v1", ChannelAction: new("credential-save"));
var apply = prompt with { Method = "channel-apply", Operation = Guid.NewGuid(), Instance = Guid.NewGuid(),
    ChannelAction = new("credential-save", Secret: Guid.NewGuid().ToString("N")) };
fixture.Calls.Clear();
await using (var client = Session())
{
    await client.StartAsync();
    await Reject<InvalidOperationException>(() => client.QueryAsync(prompt), "prompt is not a query");
    await Reject<InvalidOperationException>(() => client.SendAsync(prompt with { Operation = Guid.NewGuid() }), "prompt cannot journal");
    await Reject<InvalidOperationException>(() => client.SendAsync(apply with { Operation = Guid.Empty }), "apply must journal");
    await Reject<InvalidOperationException>(() => client.SendAsync(apply with { Instance = Guid.Empty }), "apply needs ticket");
    await Reject<InvalidOperationException>(() => client.QueryAsync(new("history", ChannelAction: apply.ChannelAction)), "read payload smuggling");
    await client.SendForEpochAsync(prompt, fixture.View.Position.Epoch);
    Check(fixture.Journal.Read() == null, "no prompt journal");
    fixture.Respond = (command, epoch, _) =>
    {
        Check(fixture.Journal.Read() == new HostSession.Pending(apply.Operation, epoch, false), "journal precedes dispatch");
        var index = File.ReadAllBytes(Directory.GetFiles(root, "pending", SearchOption.AllDirectories).Single());
        Check(index.Length == 65 && !System.Text.Encoding.ASCII.GetString(index).Contains(apply.ChannelAction!.Secret!), "index has no secret");
        throw new IOException();
    };
    await Reject<IOException>(() => client.SendForEpochAsync(apply, fixture.View.Position.Epoch), "lost channel response");
    Check(!client.Connected && client.Current != null && client.PendingOperation == apply.Operation, "offline retains trusted state");
}
fixture.Respond = null;
fixture.FailRead = true;
await using (var client = Session())
{
    await Reject<IOException>(() => client.StartAsync(), "first snapshot unavailable");
    Check(!client.Connected && client.PendingOperation == apply.Operation, "first read preserves prior intent");
    fixture.FailRead = false;
    await client.RefreshAsync();
    await Reject<InvalidOperationException>(() => client.SendAsync(Edit()), "pending blocks new writes");
    fixture.Respond = (command, _, _) => fixture.Default(command, new("unknown", "lookup", "unknown", "verify"));
    await client.QueryPendingAsync();
    Check(client.HasPending && fixture.Journal.Read()?.Operation == apply.Operation, "unknown is not proof of no effect");
    fixture.Respond = (command, _, _) =>
    {
        Check(command == new Command("operation", apply.Operation), "only query original operation");
        return fixture.Default(command);
    };
    await client.QueryPendingAsync();
    Check(!client.HasPending && fixture.Journal.Read() == null && fixture.Calls.Count(m => m == "channel-apply") == 1, "recovered without replay");
}
fixture.Respond = null;
await using (var client = Session())
{
    await client.StartAsync();
    var first = Edit();
    fixture.FailRead = true;
    await Reject<IOException>(() => client.SendAsync(first), "accepted refresh failed");
    Check(client.PendingOperation == first.Operation && fixture.Journal.Read()?.Accepted == true, "acceptance persisted");
    fixture.FailRead = false;
    var before = fixture.Calls.Count;
    await client.RefreshAsync();
    Check(!client.HasPending && fixture.Calls.Count == before, "same epoch only rereads snapshot");
    var other = Edit();
    fixture.FailRead = true;
    await Reject<IOException>(() => client.SendAsync(other), "second ack with lost refresh");
    fixture.View = Fixture.Initial();
    fixture.FailRead = false;
    await client.RefreshAsync();
    Check(client.PendingOperation == other.Operation && client.LaunchedEpoch == null, "another epoch does not erase accepted receipt");
    await client.QueryPendingAsync();
    Check(!client.HasPending, "original intent checked on new Host");
    fixture.Respond = (command, _, _) => fixture.Default(command, new("uncertain", "write", "unknown", "verify", true));
    var uncertain = Edit();
    var reply = await client.SendAsync(uncertain);
    Check(reply.Error?.MayHaveApplied == true && client.PendingOperation == uncertain.Operation, "ambiguous failure retains ID");
    fixture.Respond = (command, _, _) => fixture.Default(command, new("rejected", "write", "rejected", "verify"));
    await client.QueryPendingAsync();
    Check(!client.HasPending, "terminal rejection reconciled");
}
fixture.Respond = null;
var newRun = new RunInfo(Guid.NewGuid(), "new", "slot", "running", DateTimeOffset.UtcNow);
fixture.View = Fixture.Initial() with { Active = newRun, Latest = newRun, ShutdownBatch = "prior" };
fixture.Calls.Clear();
await using (var client = Session())
{
    await client.StartAsync();
    await Reject<InvalidOperationException>(() => client.SendAsync(new("cancel-shutdown", Target: "new")), "do not target active batch");
    await Reject<InvalidOperationException>(() => client.SendAsync(new("cancel-shutdown", Target: "prior", Channel: "ch")), "plan is not a channel");
    await Reject<InvalidOperationException>(() => client.SendAsync(new("cancel-shutdown")), "plan requires target");
    await client.SendAsync(new("cancel-shutdown", Target: "prior"));
    await Reject<InvalidOperationException>(() => client.ShutdownAsync(), "active batch prevents shutdown");
    Check(fixture.Calls.Count(c => c == "cancel-shutdown") == 1 && fixture.Calls.All(c => c is "cancel-shutdown" or "confirm-idle"),
        "only previous plan canceled");
}
fixture.View = Fixture.Initial();
fixture.Calls.Clear();
await using (var client = Session())
{
    await client.StartAsync();
    await client.ShutdownAsync();
    Check(fixture.Calls.SequenceEqual(["prepare-shutdown", "shutdown"]) && !client.Connected && fixture.Witnesses == 0 && fixture.ExitChecks == 1,
        "confirmed process and lock release");
}
fixture.View = Fixture.Initial();
fixture.Calls.Clear();
fixture.FailExit = true;
await using (var client = Session())
{
    await client.StartAsync();
    await Reject<InvalidOperationException>(() => client.ShutdownAsync(), "unconfirmed process exit");
    Check(!client.Connected && client.Status.Contains("未确认") && fixture.Witnesses == 0 && !fixture.Calls.Contains("resume"), "no false success or blind resume");
}
fixture.FailExit = false;
foreach (var priorMaintenance in new[] { false, true })
{
    fixture.View = Fixture.Initial() with { Maintenance = priorMaintenance };
    fixture.Calls.Clear();
    fixture.Respond = (command, _, _) => fixture.Default(command, command.Method == "shutdown" ? new("busy", "shutdown", "busy", "wait") : null);
    await using var client = Session();
    await client.StartAsync();
    await Reject<InvalidOperationException>(() => client.ShutdownAsync(), "reject before shutdown");
    Check(fixture.Calls.Contains("resume") != priorMaintenance, "only release own maintenance");
}
fixture.View = Fixture.Initial();
fixture.Calls.Clear();
fixture.Respond = (command, _, _) =>
{
    var reply = fixture.Default(command);
    fixture.View = Fixture.Initial();
    return reply;
};
await using (var client = Session())
{
    await client.StartAsync();
    await Reject<InvalidDataException>(() => client.ShutdownAsync(), "changed epoch while freezing");
    Check(fixture.Calls.SequenceEqual(["prepare-shutdown"]), "no shutdown or resume to replacement");
}
fixture.Respond = null;
// Poll from the last accepted cursor. No automatic launch or old command replay on a reconnect.
fixture.Calls.Clear();
fixture.View = Fixture.Initial();
await using (var client = Session(TimeSpan.FromMilliseconds(25)))
{
    int attempts = fixture.Attachments;
    await client.StartAsync();
    var old = fixture.View;
    fixture.View = old with { Position = old.Position with { Sequence = 150 }, Revision = 6 };
    await Until(() => client.Current?.Revision == 6);
    int reads = fixture.Reads;
    fixture.Respond = (c, _, _) => fixture.Default(c, new("resync", "subscription", "resync", "read"));
    await Until(() => fixture.Reads > reads);
    fixture.Respond = null;
    fixture.View = old;
    await Until(() => !client.Connected);
    Check(client.Current?.Revision == 6, "cursor regression cannot overwrite the display");
    fixture.View = Fixture.Initial();
    await Until(() => client.Connected && client.Current?.Position.Epoch == fixture.View.Position.Epoch);
    Check(fixture.Attachments == attempts + 1 && fixture.Calls.All(name => name == "changes"), "resync is read-only");
    await Reject<InvalidOperationException>(() => client.SendForEpochAsync(Edit(), old.Position.Epoch), "old form after reconnect");
}
fixture.Calls.Clear();
fixture.View = Fixture.Initial();
var originalView = fixture.View;
await using (var client = Session())
{
    await client.StartAsync();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Respond = async (c, _, ct) =>
    {
        entered.TrySetResult();
        await unblock.Task.WaitAsync(ct);
        return await fixture.Default(c);
    };
    var awaiting = client.QueryAsync(new("history"));
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    var pendingRefresh = client.RefreshAsync();
    var queued = client.SendAsync(Edit());
    fixture.View = Fixture.Initial();
    unblock.SetResult();
    await Reject<InvalidDataException>(() => awaiting, "late read from replacement discarded");
    await pendingRefresh;
    await Reject<InvalidOperationException>(() => queued, "queued write cannot jump epochs");
    Check(fixture.Calls.SequenceEqual(["history"]) && client.Current?.Position.Epoch != originalView.Position.Epoch, "no stale send");
}
fixture.Calls.Clear();
fixture.View = Fixture.Initial() with { AutoExitBatch = "completed" };
int vetoAttempts = 0, lastRead = -1;
fixture.Respond = (c, epoch, _) =>
{
    if (c.Method != "cancel-auto-exit") return fixture.Default(c);
    if (c.Target != fixture.View.AutoExitBatch || fixture.Reads == lastRead || fixture.View.Position.Epoch != epoch)
        throw new Exception("Veto without a new matching snapshot.");
    lastRead = fixture.Reads;
    if (++vetoAttempts == 1) throw new IOException();
    fixture.View = fixture.View with { AutoExitBatch = null };
    return fixture.Default(c);
};
await using (var client = Session(TimeSpan.FromMilliseconds(40)))
{
    client.SetDraft("settings", true);
    await Reject<InvalidDataException>(() => client.StartAsync(), "lost veto reply");
    Check(!client.Status.Contains("已取消") && client.HasDrafts, "no false cancellation");
    await Until(() => client.Status.Contains("已取消") && client.Connected);
    Check(client.HasDrafts && vetoAttempts == 2 && client.Current?.AutoExitBatch == null, "bounded retry after fresh evidence");
}
fixture.Calls.Clear();
fixture.View = Fixture.Initial() with { AutoExitBatch = "completed" };
fixture.Respond = (c, _, _) =>
{
    if (c.Method == "cancel-auto-exit") throw new IOException();
    return fixture.Default(c);
};
await using (var client = Session(TimeSpan.FromMilliseconds(45)))
{
    client.HasDrafts = true;
    await Reject<InvalidDataException>(() => client.StartAsync(), "no veto receipt");
    await Until(() => fixture.Calls.Count(name => name == "cancel-auto-exit") == 3);
    await Task.Delay(620);
    Check(fixture.Calls.Count(name => name == "cancel-auto-exit") == 3 && client.HasDrafts && !client.AutoExited && !client.Status.Contains("已取消"),
        "veto capped and draft preserved");
}
fixture.Respond = null;
var tempGrant = new HostSession.McpGrant(48001, Guid.NewGuid().ToString("N"));
var withMcp = HostSession.LaunchInfo(root, workspace, ["--allow-mcp"], tempGrant);
var ordinary = HostSession.LaunchInfo(root, workspace, [], null);
Check(withMcp.Environment["YOMORI_WORKSPACE_MCP_PORT"] == "48001" && withMcp.Environment["YOMORI_WORKSPACE_MCP_TOKEN"] == tempGrant.Token &&
    !withMcp.ArgumentList.Contains(tempGrant.Token) && !ordinary.Environment.ContainsKey("YOMORI_WORKSPACE_MCP_PORT") &&
    !ordinary.Environment.ContainsKey("YOMORI_WORKSPACE_MCP_TOKEN"), "MCP environment scoped to one launch");
Check(ordinary.ArgumentList.SequenceEqual(["--workspace", workspace.ToString("N"), "--tray"]) && !ordinary.UseShellExecute,
    "default launch grants no execution");
foreach (string[] invalid in new string[][] { ["--allow-agent-replay"], ["--allow-input"], ["--allow-web-input"],
    ["--allow-mcp"], ["--allow-mcp-write"], ["--allow-local", "--allow-local"], ["--workspace"], ["--tray"] })
    await Reject<InvalidOperationException>(() => { HostSession.ValidateGrants(invalid, null); return Task.CompletedTask; }, "invalid grant rejected");
foreach (bool stale in new[] { false, true })
{
    fixture.View = Fixture.Initial() with { Active = newRun, ShutdownBatch = "earlier", ShutdownSeconds = 6 };
    fixture.Calls.Clear();
    fixture.Respond = (c, epoch, _) =>
    {
        Check(c == new Command("cancel-shutdown", Target: "earlier") && epoch == fixture.View.Position.Epoch, "cancel only the pending plan");
        fixture.View = fixture.View with { ShutdownBatch = null, ShutdownSeconds = 0 };
        return fixture.Default(c, stale ? new("stale", "cancel", "gone", "refresh") : null);
    };
    await using var client = Session();
    client.HasDrafts = true;
    await client.StartAsync();
    Check(client.Connected && client.HasDrafts && client.Current?.ShutdownBatch == null &&
        (stale ? client.Status.Contains("取消关机未确认") && client.Status.Contains("可能已提交") && !client.Status.Contains("已取消")
               : client.Status.Contains("已取消本次关机")), "a missing countdown can mean power was submitted");
}
fixture.View = Fixture.Initial() with { ShutdownBatch = "earlier", ShutdownSeconds = 6, Unresolved = Guid.NewGuid() };
fixture.Respond = (c, _, _) => fixture.Default(c, new("denied", "shutdown", "denied", "verify"));
await using (var client = Session())
{
    await client.StartAsync();
    Check(client.Status.Contains("取消关机未确认") && client.HasPending && client.Current?.ShutdownBatch == "earlier", "veto denied is visible");
}
fixture.Respond = null;
fixture.View = Fixture.Initial() with { ShutdownBatch = "first", AutoExitBatch = "first", ShutdownSeconds = 6 };
fixture.Calls.Clear();
fixture.Respond = (c, epoch, _) =>
{
    Check(c == new Command("confirm-idle", Target: "first", Instance: fixture.Observation) && c.Instance != Guid.Empty &&
        epoch == fixture.View.Position.Epoch, "first attachment pins both countdowns to the verified read");
    return fixture.Default(c);
};
await using (var client = Session())
{
    await client.StartAsync();
    Check(fixture.Calls.SequenceEqual(["confirm-idle"]), "one proof per batch and snapshot");
    await Reject<InvalidOperationException>(() => client.SendAsync(new("confirm-idle", Target: "first")), "no manual proof");
    await Reject<InvalidOperationException>(() => client.SendAsync(new("confirm-idle", Target: "first", Instance: fixture.Observation)),
        "even an exact observation cannot be submitted manually");
    await Reject<InvalidOperationException>(() => client.QueryAsync(new("history", TaskEdit: new("backup"))), "no task envelope on other commands");
    fixture.Respond = null;
    client.SetDraft("editor", true);
    await Until(() => fixture.Calls.Contains("cancel-shutdown") && fixture.Calls.Contains("cancel-auto-exit"));
    Check(fixture.Calls.Count(c => c == "confirm-idle") == 1, "new draft immediately vetoes both plans");
}
// The endpoint deliberately returns the same Snapshot reference and cursor on every read.
fixture.Calls.Clear();
await using (var client = Session())
{
    var sent = new List<Guid>();
    fixture.Respond = (c, epoch, _) =>
    {
        Check(c == new Command("confirm-idle", Target: "first", Instance: fixture.Observation) &&
            c.Instance != Guid.Empty && epoch == fixture.View.Position.Epoch, "each proof belongs to this read");
        sent.Add(c.Instance);
        return sent.Count switch
        {
            2 => Task.FromException<Reply>(new TimeoutException()),
            3 => fixture.Default(c, new("stale", "exit", "stale", "refresh")),
            _ => fixture.Default(c)
        };
    };
    await client.StartAsync(false);
    int attached = fixture.Attachments;
    await Reject<TimeoutException>(() => client.RefreshAsync(), "lost confirmation");
    Check(!client.Connected && sent.Count == 2, "no immediate replay after timeout");
    await client.RefreshAsync();
    Check(client.Connected && client.Status.Contains("已变化") && sent.Count == 3, "stale proof is not retried");
    await client.RefreshAsync();
    Check(sent.Count == 4 && sent.Distinct().Count() == 4 && fixture.Attachments == attached,
        "same-batch reconnect and refresh require independent proofs without relaunch");
    fixture.EmptyObservation = true;
    await Reject<InvalidDataException>(() => client.RefreshAsync(), "missing first-page id");
    Check(sent.Count == 4 && !client.Connected, "never use a prior id for incomplete reads");
    fixture.EmptyObservation = false;
    fixture.Respond = null;
}
await DraftVetoChecks.RunAsync(root, Check);
Console.WriteLine($"HostSessionChecks passed {count} assertions.");
