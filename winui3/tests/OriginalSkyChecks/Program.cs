using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Contracts;
using Yomori.Services;

static void Require(bool value)
{
    if (!value) throw new InvalidOperationException("Skydive assertion failed");
}
static async Task Reject<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception("expected rejection");
}
var rows = Enumerable.Range(0, 5).Select(i => new SkyWindowProfile(Guid.NewGuid().ToString("N"),
    $"测试 {i}", "sample", "demo.exe", "relative", 150, 50, true, "test")).ToArray();
var first = new SkyProfilesPage("version", 0, 5, rows[0].Id, rows[..4]);
var last = first with { Offset = 4, Rows = rows[4..] };
Task<SkyProfilesPage> Read(SkyProfilesPage tail) => SkyProfilesPage.ReadAsync("version", offset =>
    Task.FromResult<string?>(JsonSerializer.Serialize(offset == 0 ? first : tail)));
Require((await Read(last)).Rows.SequenceEqual(rows));
foreach (var bad in new[] { last with { Version = "other" }, last with { Selected = "" }, last with { Offset = 0 },
    last with { Total = 2000 }, last with { Rows = [] }, last with { Rows = [rows[0]] } })
    await Reject<InvalidDataException>(() => Read(bad));
var edit = new SkyProfileEdit(rows[0].Id, rows[0]);
Require(SkyProfileEdit.Parse(JsonSerializer.Serialize(edit)) == edit);
Require(SkyProfileEdit.Parse(JsonSerializer.Serialize(edit with { Value = null })).Value == null);
foreach (var bad in new[] { JsonSerializer.Serialize(new { edit.Id }), JsonSerializer.Serialize(edit with { Id = rows[1].Id }),
    new string('x', SkyProfileEdit.MaxLength + 1), "{}" })
    await Reject<InvalidOperationException>(() => Task.FromResult(SkyProfileEdit.Parse(bad)));

var policy = new InputPolicy("relative", 150, 50, true);
bool focused = true;
int sent = 0;
var frame = new WorkspaceVideoFrame(1, 100, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
WorkspaceLiveControl Make(WorkspaceLiveMode mode, bool external, InputPolicy local) => new(mode, external,
    () => { if (!focused) throw new OperationCanceledException(); }, () => frame,
    (id, request, token) => { ++sent; throw new Exception("unexpected input after focus loss"); }, local);
foreach (var bad in new[] { policy with { Horizontal = 9 }, policy with { Vertical = 201 }, policy with { Strategy = "auto" } })
    await Reject<SkyRefusal>(() => Task.FromResult(Make(WorkspaceLiveMode.Relative, false, bad)));
await Reject<SkyRefusal>(() => Task.FromResult(Make(WorkspaceLiveMode.Absolute, false, policy)));
await Reject<SkyRefusal>(() => Task.FromResult(Make(WorkspaceLiveMode.Relative, true, policy)));
var action = new SkydiveCommands.Ready("sample", new JsonObject { ["type"] = "computer.move_relative", ["dx"] = 10, ["dy"] = 20 }, Environment.TickCount64);
var delta = SkyPointer.ForInput(action, "relative", true, policy);
Require(delta["dx"]!.GetValue<int>() == 15 && delta["dy"]!.GetValue<int>() == -10);
var control = Make(WorkspaceLiveMode.Relative, false, policy);
await control.OpenAsync(CancellationToken.None);
control.Sent(800, 600);
focused = false;
await Reject<OperationCanceledException>(() => control.DispatchAsync(new SkyCommandGroup(1, 1, [action]), _ => true, CancellationToken.None, null));
Require(sent == 0);

// In-memory metadata and receipt traces only. No desktop, native input, pipe, audio or GPU.
var list = new Command("sky-local", Revision: 2, Name: Guid.NewGuid().ToString("N"), Channel: "test", Scope: "list",
    Version: "v", Instance: Guid.NewGuid(), Lease: Guid.NewGuid(), Binding: Guid.NewGuid(), ViewerWindow: 7);
var preview = list with { Scope = "preview", Target = Guid.NewGuid().ToString("N") };
var ticket = Guid.NewGuid();
var one = list with { Operation = Guid.NewGuid(), Target = ticket.ToString("N"), Scope = "one", Enabled = true };
foreach (var cmd in new[] { list, list with { Scope = "cancel" }, preview, one, one with { Scope = "five" }, one with { Scope = "next" } })
    Require(SkyLocalRequest.Valid(cmd) && SkyLocalRequest.SameViewer(list, cmd));
foreach (var bad in new[] { list with { Enabled = true }, list with { Target = preview.Target }, preview with { Enabled = true },
    one with { Enabled = null }, one with { Operation = Guid.Empty }, one with { Scope = "click" }, one with { Target = "right" },
    one with { ViewerWindow = null }, one with { Binding = Guid.Empty }, one with { Index = 0 }, one with { Executable = "demo.exe" } })
    Require(!SkyLocalRequest.Valid(bad));
foreach (var changed in new[] { one with { Channel = "other" }, one with { Version = "other" }, one with { ViewerWindow = 8 },
    one with { Lease = Guid.NewGuid() }, one with { Binding = Guid.NewGuid() }, one with { Instance = Guid.NewGuid() },
    one with { Name = Guid.NewGuid().ToString("N") }, one with { Revision = 3 } })
    Require(!SkyLocalRequest.SameViewer(list, changed));
Require(SkyLocalRequest.MayAdvance(ticket, ticket, 0, 0, "one"));
Require(SkyLocalRequest.MayAdvance(ticket, ticket, 0, 0, "five"));
Require(!SkyLocalRequest.MayAdvance(ticket, ticket, 0, 0, "next"));
Require(!SkyLocalRequest.MayAdvance(Guid.Empty, Guid.Empty, 0, 0, "one"));
Require(!SkyLocalRequest.MayAdvance(ticket, ticket, 1, 1, "next"));
Require(!SkyLocalRequest.MayAdvance(ticket, ticket, 5, 5, "next"));
for (int i = 1; i < 5; i++)
{
    var next = Guid.NewGuid();
    Require(SkyLocalRequest.MayAdvance(next, next, i, 5, "next"));
    Require(!SkyLocalRequest.MayAdvance(next, ticket, i, 5, "next"));
    Require(!SkyLocalRequest.MayAdvance(next, next, i, 5, "five"));
    ticket = next;
}
var fixedStart = new SkyProbeState { Run = Guid.NewGuid().ToString("N"), Window = 2, Focus = 1, Step = 0,
    Events = 0, Held = 0, X = 320, Y = 180, Invalid = false, Painted = 0 };
var baseline = new SkyReceipt { State = fixedStart, Seq = "1", Width = 1280, Height = 720, Dpi = 96,
    X = 640, Y = 360, AtPoint = true, Pending = false };
int[] expectedEvents = [0, 2, 4, 5, 7, 9];
for (int i = 1; i <= 5; i++)
{
    var state = fixedStart with { Step = i, Painted = i, Events = expectedEvents[i] };
    var after = baseline with { State = state, Seq = (i + 1).ToString() };
    after.SameTarget(baseline);
    Require(after.Complete(i, 320, 180));
    Require(!(after with { Pending = true }).Complete(i, 320, 180));
    Require(!(after with { State = state with { Painted = i - 1 } }).Complete(i, 320, 180));
    await Reject<CodexFailure>(() => Task.FromResult((after with { State = state with { Held = 1 } }).Complete(i, 320, 180)));
    await Reject<CodexFailure>(() => { (after with { State = state with { Focus = 2 } }).SameTarget(baseline); return Task.CompletedTask; });
}
Console.WriteLine("Original Skydive editor, local windows, fixed probe and control checks passed");
