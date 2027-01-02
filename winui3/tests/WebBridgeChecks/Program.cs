using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Contracts;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.WebBridge;

var failures = new List<string>();
int checks = 0;
void Check(bool condition, string message)
{
    checks++;
    if (!condition) failures.Add(message);
}

if (await LocalWebTaskChecks.ChildAsync(args) is int taskExit) return taskExit;
if (await SnapshotPipeChecks.RunAsync(args, Check) is int exitCode) return exitCode;
var workspace = Guid.NewGuid();
var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
using var sessions = new PairingSessionStore(workspace, clock);
var state = sessions.IssueCode();
Check(state.Code is { Length: 6 }, "pairing code was not issued");
var ticket = sessions.Exchange(state.Code!, "test-phone");
Check(ticket is { Token.Length: 64, Confirmation.Length: 4 }, "pairing exchange did not create a ticket");
Check(sessions.IsPending(ticket!.Token), "unapproved device was not pending");
Check(sessions.Approve(sessions.State().Devices.Single().DeviceId, ["channel-a"]), "device approval failed");
var grant = sessions.Authorize(ticket.Token);
Check(grant is { Channels.Length: 1 } && grant.Channels[0] == "channel-a", "approved channel scope changed");
Check(sessions.Logout(ticket.Token) && sessions.Authorize(ticket.Token) == null, "logout did not revoke the session");

var visibleGrant = new DeviceGrant(Guid.NewGuid(), "test-phone", workspace, ["channel-a"], clock.GetUtcNow().AddHours(1), CancellationToken.None);
var snapshot = new Snapshot(new(Guid.NewGuid(), 7), 3, false, new(1, false),
    [new("task-a", "Task A", true, 1, null), new("task-b", "Task B", true, 1, null)],
    [new("slot-a", "09:00", ["task-a", "task-b"], ["channel-a", "channel-b"],
        [new QueueInfo("channel-a", true, ["task-a"]), new QueueInfo("channel-b", true, ["task-b"])])],
    new(Guid.NewGuid(), "batch-a", "slot-a", "running", clock.GetUtcNow(), Channel: "channel-a",
        Channels: [new("channel-a", null, null, null, "running"), new("channel-b", null, null, null, "done")]),
    new(Guid.NewGuid(), "batch-b", "slot-b", "done", clock.GetUtcNow(), Channel: "channel-b"),
    0, false, null, Profile: new("v", "theme", false, false, false,
        [new("channel-a", "A", true, "secret-is-not-projected"), new("channel-b", "B", true, "secret-is-not-projected")]),
    Agents: [new("channel-a", true, "ready"), new("channel-b", true, "ready")]);
var projected = WebProjection.Snapshot(snapshot, visibleGrant, clock.GetUtcNow());
Check(projected.Channels.Length == 1 && projected.Channels[0].Id == "channel-a", "projection leaked an unauthorized channel");
Check(projected.Today.Length == 1 && projected.Today[0].Channels.SequenceEqual(["channel-a"]), "today projection leaked an unauthorized channel");
Check(projected.Today is [{ Tasks: ["task-a"] }], "mixed queue projection leaked an unauthorized task");
Check(projected.Today is [{ Queues: [{ Channel: "channel-a", Tasks: ["task-a"] }] }],
    "mixed queue projection leaked unauthorized queue details");
var both = visibleGrant with { Channels = ["channel-b", "channel-a"] };
var pairedQueues = WebProjection.Snapshot(snapshot, both, clock.GetUtcNow());
Check(pairedQueues.Today is [{ Queues: [{ Channel: "channel-a", Tasks: ["task-a"] }, { Channel: "channel-b", Tasks: ["task-b"] }] }],
    "two approved queues lost task ownership or changed order to match the grant");
using (var wire = new MemoryStream())
{
    await LocalPipe.WriteAsync(wire, new BridgeResponse(Guid.NewGuid(), "ok", Snapshot: pairedQueues), default);
    wire.Position = 0;
    var received = await LocalPipe.ReadAsync<BridgeResponse>(wire, default);
    Check(received.Snapshot?.Today is [{ Queues: [{ Channel: "channel-a", Tasks: ["task-a"] }, { Channel: "channel-b", Tasks: ["task-b"] }] }],
        "bridge transport changed per-channel queue assignments");
}
var repeated = snapshot with
{
    Today = [snapshot.Today[0] with
    {
        Queues = [new("channel-a", true, ["task-b", "task-a", "task-b"]), new("channel-b", true, ["task-a"])]
    }]
};
Check(WebProjection.Snapshot(repeated, both, clock.GetUtcNow()).Today is
    [{ Tasks: ["task-b", "task-a"], Queues: [{ Tasks: ["task-b", "task-a", "task-b"] }, { Tasks: ["task-a"] }] }],
    "queue order or repeated tasks were lost during aggregation");
Check(projected.Tasks is [{ Id: "task-a", Name: "Task A" }], "task library was not filtered with the queue");
Check(projected.Latest == null, "single-channel run outside grant was retained");
Check(projected.Active?.Channels.Length == 1 && projected.Active.Channels[0].Channel == "channel-a", "run projection leaked an unauthorized channel");
Check(!JsonSerializer.Serialize(projected).Contains("secret-is-not-projected", StringComparison.Ordinal), "projection leaked a credential");

var noChannels = visibleGrant with { Channels = [] };
var hidden = WebProjection.Snapshot(snapshot, noChannels, clock.GetUtcNow());
Check(hidden.Channels.Length == 0 && hidden.Tasks.Length == 0 && hidden.Today.Length == 0, "empty scope exposed workspace data");
Check(hidden.Active == null && hidden.Latest == null, "empty scope retained run details");
var history = new[] { snapshot.Active!, snapshot.Latest! };
Check(WebProjection.History(history, noChannels).Length == 0, "empty scope retained history");
Check(WebProjection.History(history, visibleGrant) is [{ Batch: "batch-a", Channels: [{ Channel: "channel-a" }] }],
    "history did not filter both batches and channels");
var other = WebProjection.Snapshot(snapshot, visibleGrant with { Channels = ["channel-b"] }, clock.GetUtcNow());
Check(other.Tasks is [{ Id: "task-b" }] && other.Today is [{ Tasks: ["task-b"], Channels: ["channel-b"] }]
    && other.Latest?.Batch == "batch-b", "two devices did not receive independent task lists");
var local = snapshot with { Today = [new("local", null, ["task-a"], [""], [new("", true, ["task-a"])])] };
Check(WebProjection.Snapshot(local, noChannels, clock.GetUtcNow()).Today.Length == 0, "empty grant included local queue");
Check(WebProjection.Snapshot(local, visibleGrant with { Channels = [""] }, clock.GetUtcNow()).Today
    is [{ Channels: [""], Tasks: ["task-a"] }], "explicit local grant lost its queue");

// Some older slot contracts only have aggregate task IDs. A partial grant cannot
// establish which of those tasks belong to its channel without per-queue data.
foreach (var queues in new QueueInfo[]?[] { null, [] })
{
    var aggregate = snapshot with { Today = [snapshot.Today[0] with { Queues = queues }] };
    var partial = WebProjection.Snapshot(aggregate, visibleGrant, clock.GetUtcNow());
    var shape = queues == null ? "missing" : "empty";
    Check(partial.Today.All(s => s.Tasks.Length == 0 && s.Queues.Length == 0) && partial.Tasks.Length == 0,
        $"{shape} queues: partial grant retained unassigned aggregate task IDs or task details");
    var full = WebProjection.Snapshot(aggregate, visibleGrant with { Channels = ["channel-a", "channel-b"] }, clock.GetUtcNow());
    Check(full.Today is [{ Tasks: ["task-a", "task-b"], Queues: [] }] && full.Tasks.Length == 2,
        $"{shape} queues: full grant lost the aggregate tasks");
    var unassigned = aggregate with { Today = [aggregate.Today[0] with { Channels = [] }] };
    var none = WebProjection.Snapshot(unassigned, visibleGrant, clock.GetUtcNow());
    Check(none.Today.Length == 0 && none.Tasks.Length == 0, $"{shape} queues: empty channel list exposed tasks");
}

// The first slot points to a task on the second page, and the final slot points back.
var indexes = Enumerable.Range(0, Protocol.PageSize + 1);
var crossPage = snapshot with
{
    Tasks = indexes.Select(i => new TaskInfo($"task-{i}", $"Task {i}", true, 1, null)).ToArray(),
    Today = indexes.Select(i => new SlotInfo($"slot-{i}", null, [$"task-{Protocol.PageSize - i}"], ["channel-a"])).ToArray()
};
var complete = WebProjection.Snapshot(crossPage, visibleGrant, clock.GetUtcNow());
Check(complete.Today.Length == Protocol.PageSize + 1 && complete.Tasks.Length == Protocol.PageSize + 1 &&
    complete.Today[0].Tasks.Single() == complete.Tasks[^1].Id && complete.Today[^1].Tasks.Single() == complete.Tasks[0].Id,
    "cross-page slot references did not retain both ends of the task library");
Check(WebBridgePipe.Name(workspace, @"C:\Yomori\server").StartsWith("Yomori.WebBridge.", StringComparison.Ordinal), "bridge pipe name is not namespaced");
await BridgeHandshakeChecks.RunAsync(Check);
await BridgePrivacyChecks.RunAsync(Check, snapshot, visibleGrant);
await HostReadChecks.RunAsync(Check);
await LocalWebTaskChecks.RunAsync(Check);
await HostWebPreflightChecks.RunAsync(Check);

// This exact JSON is also consumed by HttpRemoteApi in the Vitest suite.
var payload = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "remote-web-overview.json"));
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var overview = JsonSerializer.Deserialize<WebSnapshot>(payload, json);
Check(JsonNode.DeepEquals(JsonNode.Parse(payload), JsonSerializer.SerializeToNode(overview, json)),
    "overview fixture no longer matches the WebSnapshot JSON contract");
if (failures.Count > 0)
{
    foreach (var failure in failures) Console.Error.WriteLine("FAIL " + failure);
    return 1;
}
Console.WriteLine($"WebBridgeChecks PASS ({checks} checks)");
return 0;

file sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;
    public override DateTimeOffset GetUtcNow() => _now;
}
