using System.Text.Json;
using Yomori;
using Yomori.Host;
using Yomori.Services;
using Mic = Yomori.WorkspaceSkyConsoleSession.MicAction;

// State machines only. No UI, device, media peer, graphics transport or input endpoint.
int count = 0;
void Check(bool value, string label)
{
    if (!value) throw new InvalidOperationException(label);
    count++;
}

SkyRunControl Connect(CancellationTokenSource segment, bool external = false)
{
    var control = new SkyRunControl(external ? null : "fixture") { LocalConsole = !external };
    control.Attach(segment);
    control.PublishedVideo(false, 1);
    control.Ready();
    return control;
}

using var stop = new CancellationTokenSource();
using var first = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
var callbacks = new Queue<Action>();
var old = Connect(first);
using var before = new WorkspaceSkyConsoleSession(old, () => !first.IsCancellationRequested, stop.Cancel, false, callbacks.Enqueue);
before.Edit("未发送", false);
Check(before.Submit() && before.ApplyMic(Mic.Open), "local text and microphone live");
var epoch = old.Voice.ActiveEpoch;
old.ShowProgress("旧段");
Check(before.Pause() && first.IsCancellationRequested && !stop.IsCancellationRequested, "pause cancels only the segment");
Check(old.Paused && !old.Connected && !old.Sending && !old.Voice.Current(epoch) && epoch > 0, "pause retires text and sound");
Check(!before.Pause() && !before.Stop() && !before.ApplyMic(Mic.Open) && !before.Submit(), "old handlers inert");
Check(!old.SubmitLocal("暂停中") && old.TakeInstruction() == null && !old.HasInstruction, "no paused queue");
old.ToggleMic(3);
Check(!old.PreparingMic && !old.Voice.Enabled && old.MicRequests == 1, "cannot rearm a paused microphone");

long frames = 7;
bool current = true;
var gate = new WorkspaceSkyResume(old, () => current, () => frames);
var pending = old.WaitForResumeAsync(stop.Token);
Check(!gate.Resume(0) && !gate.Resume(200), "an unchanged frame cannot resume");
frames++;
Check(gate.CanResume(400) && !gate.Resume(1900), "a stalled UI must obtain new evidence");
frames++;
Check(gate.CanResume(2100), "fresh frame after stall");
current = false;
Check(!gate.Resume(2110) && !pending.IsCompleted, "lost ownership rejects the click");
current = true;
frames--;
Check(!gate.Resume(2200), "regressed presentation counter");
frames++;
Check(gate.Resume(2300) && !gate.Resume(2301), "exactly one local resume gesture");
await pending.WaitAsync(TimeSpan.FromSeconds(2));
Check(!old.Connected && !old.CanResume && !old.Voice.Enabled && !old.Sending, "resume does not reconnect a retired controller");

using var second = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
var next = Connect(second);
using var after = new WorkspaceSkyConsoleSession(next, () => !second.IsCancellationRequested, stop.Cancel, false, a => a());
after.Edit("新草稿", false);
while (callbacks.TryDequeue(out var callback)) callback();
Check(after.Draft == "新草稿" && !next.Sending && !next.Voice.Enabled && !second.IsCancellationRequested, "old callbacks isolated");
next.WaitForFrame();
Check(!after.Pause() && !after.ApplyMic(Mic.Open) && !after.Submit(), "no active gestures during frame loss");
next.PublishedVideo(false, 2);
after.Edit("组字中", true);
Check(after.Pause() && !after.Composing && after.Draft == "", "pause clears IME state");
var waiting = next.WaitForResumeAsync(stop.Token);
stop.Cancel();
try { await waiting; throw new InvalidOperationException("F8 did not interrupt the pause"); }
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
Check(!next.CanResume && !next.Paused && !next.Connected, "outer stop remains terminal");

using var lost = new CancellationTokenSource();
var disconnected = Connect(lost);
using var stale = new WorkspaceSkyConsoleSession(disconnected, () => true, lost.Cancel, false, a => a());
disconnected.Disconnect();
Check(!stale.Pause() && !stale.ApplyMic(Mic.Open) && !stale.Stop(), "silent disconnect is not a pause");

// Simulate the same review retirement used by HostState.EndLiveReview. A new
// local gesture cannot resurrect an old operation or approve a new offer.
var host = new WorkspaceDelegation(() => 100);
var caller = Guid.NewGuid();
var target = new WorkspaceDelegation.Target("test", "window", Guid.NewGuid(), 100);
object? Send(object data) => host.Execute(caller, JsonSerializer.SerializeToElement(data), [target]);
Guid Offer()
{
    var ticket = JsonSerializer.SerializeToElement(Send(new { action = "targets" })).GetProperty("targets")[0].GetProperty("target").GetString();
    var result = Send(new { action = "start", channel = "test", scope = "window", target = ticket,
        request = Guid.NewGuid().ToString("N"), strategy = "auto", text = "新申请" });
    Check(result != null && host.ActivePhase == "pending_local_preview", "a new offer needs review");
    return host.ActiveOperation;
}
var op = Offer();
Check(host.Approve(op, target.Binding) && host.Take(op, target.Binding) != null, "confirmed offer only");
using var externalSegment = new CancellationTokenSource();
var delegated = Connect(externalSegment, true);
using var local = new WorkspaceSkyConsoleSession(delegated, () => !externalSegment.IsCancellationRequested, externalSegment.Cancel, true, a => a());
Check(!local.CanEdit && !local.ApplyMic(Mic.Open) && local.Pause(), "local interruption of a silent delegation");
Check(host.Finish(op, target.Binding, "handed_off"), "retire original review");
var wait = delegated.WaitForResumeAsync(CancellationToken.None);
var oldResume = new { action = "resume", operation = op.ToString("N") };
Check(Send(oldResume) == null && !wait.IsCompleted, "external resume cannot release local wait");
var resume = new WorkspaceSkyResume(delegated, () => true, () => frames);
Check(!resume.CanResume(0), "new wait starts without frame credit");
frames++;
Check(resume.Resume(100), "local user may request another review");
await wait.WaitAsync(TimeSpan.FromSeconds(2));
target = target with { Binding = Guid.NewGuid() };
var fresh = Offer();
Check(fresh != op && Send(oldResume) == null && !host.Running(target.Binding) && host.Take(fresh, target.Binding) == null,
    "no old resume or new instruction before renewed confirmation");
Console.WriteLine($"OriginalLocalPauseChecks OK ({count})");
