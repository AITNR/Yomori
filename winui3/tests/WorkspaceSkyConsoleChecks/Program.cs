using Yomori;
using Yomori.Services;
using MicAction = Yomori.WorkspaceSkyConsoleSession.MicAction;

// The real console and SkyRunControl are compiled together. No XAML application, device or peer is started.
int checkedCount = 0;
void Check(bool ok, string scenario)
{
    if (!ok) throw new InvalidOperationException(scenario);
    ++checkedCount;
}

using var connection = new CancellationTokenSource();
SkyRunControl Control(bool local = true, string? device = "simulated", bool ready = true)
{
    var control = new SkyRunControl(device) { LocalConsole = local, MediaReady = true };
    control.Attach(connection);
    if (ready) control.Ready();
    return control;
}

WorkspaceSkyConsoleSession Bind(SkyRunControl control, bool external = false, Func<bool>? current = null,
    Action? stop = null, Action<Action>? dispatch = null) =>
    new(control, current ?? (() => true), stop ?? (() => { }), external, dispatch ?? (action => action()));

{
    int stopped = 0;
    var control = Control(ready: false);
    using var ui = Bind(control, stop: () => stopped++);
    ui.Edit("草稿", false);
    Check(ui.Preparing && !ui.Submit() && !ui.ApplyMic(MicAction.Open), "preparing forbids sending and recording");
    Check(ui.Stop() && !ui.Stop() && stopped == 1, "cancel preparation once");
    control.Ready();
    Check(!ui.CanEdit && !ui.Submit() && !ui.ApplyMic(MicAction.Open), "late ready after cancellation");
}
{
    var control = Control(ready: false);
    var phases = new List<string>();
    int changed = 0;
    Action onChange = () => changed++;
    Action<string, string> onReceipt = (_, phase) => phases.Add(phase);
    control.Changed = onChange;
    control.InstructionStatus = onReceipt;
    using var ui = Bind(control);
    control.Ready();
    Check(!ui.Preparing && changed == 1 && !control.Voice.Enabled && control.MicRequests == 0, "ready preserves silence and callbacks");
    foreach (string invalid in new[] { "   ", "test" + (char)1, new string('x', 801) })
    {
        ui.Edit(invalid, false);
        Check(!ui.Submit() && !control.Sending, "invalid text rejected");
    }
    ui.Edit("  文字  ", true);
    Check(!ui.Submit(), "IME composing");
    ui.Edit("  文字  ", false);
    Check(ui.Submit() && !ui.Submit() && ui.Draft.Length > 0, "queue once and retain draft");
    var first = control.TakeInstruction()!.Value;
    Check(first.Text == "文字" && control.MicRequests == 0, "trimmed text never requests microphone");
    control.Sent(first.Id);
    Check(ui.Draft == "" && phases.SequenceEqual(new[] { "queued", "sent" }), "confirmed send clears only matching draft");
    ui.Edit("旧文字", false);
    Check(ui.Submit(), "second round");
    ui.Edit("新文字", false);
    Check(control.TakeInstruction() == null && phases.Last() == "discarded" && ui.Draft == "新文字", "edit cancels pending text");
    Check(ui.Submit(), "send revised draft");
    var second = control.TakeInstruction()!.Value;
    ui.Edit("下一轮", false);
    control.Sent(second.Id);
    Check(ui.Draft == "下一轮" && ui.CanSend, "receipt preserves newer draft");
    ui.Dispose();
    Check(control.Changed == onChange && control.InstructionStatus == onReceipt, "detach only owned handlers");
}
{
    int stopped = 0;
    var control = Control();
    using var ui = Bind(control, stop: () => stopped++);
    ui.Refresh();
    Check(ui.Microphone == MicAction.Open && !control.Voice.Enabled, "refresh remains silent");
    Check(ui.ApplyMic(MicAction.Open) && control.Voice.Enabled && control.MicRequests == 1, "explicit open");
    Check(!ui.ApplyMic(MicAction.Open) && control.Voice.Enabled, "repeat open does not toggle");
    control.WaitForFrame();
    ui.Edit("等待", false);
    Check(!ui.Submit() && ui.ApplyMic(MicAction.Close) && !control.Voice.Enabled, "can mute during frame loss");
    Check(!ui.ApplyMic(MicAction.Open) && !ui.ApplyMic(MicAction.Close), "cannot start during frame loss");
    control.FrameReady();
    Check(!control.Voice.Enabled && ui.ApplyMic(MicAction.Open), "fresh frame never reopens automatically");
    control.MicError(unchecked((int)0x80070005));
    Check(!ui.ApplyMic(MicAction.Close) && !control.Voice.Enabled && control.MicRequests == 2, "stale mute cannot reopen after error");
    Check(ui.Status.Contains("权限"), "permission notice");
    control.BeginClosing();
    Check(!ui.Submit() && !ui.ApplyMic(MicAction.Open), "closing round");
    control.Idle();
    Check(ui.ApplyMic(MicAction.Open) && ui.Submit(), "explicit local concurrent input");
    Check(ui.Stop() && stopped == 1 && !control.Voice.Enabled && !control.Sending, "stop mutes and discards queued text");
    Check(!ui.Stop() && !ui.Submit() && !ui.ApplyMic(MicAction.Open), "stop is terminal");
}
{
    var control = Control(local: false);
    using var ui = Bind(control);
    Check(!ui.ApplyMic(MicAction.Open), "non-local controls cannot request audio");
    long now = Environment.TickCount64;
    control.ToggleMic(now);
    Check(control.PreparingMic && ui.Microphone == MicAction.Cancel, "staged audio recognized");
    Check(ui.ApplyMic(MicAction.Cancel) && !control.PreparingMic && !ui.ApplyMic(MicAction.Cancel), "cancel staged audio once");
    control.PublishedVideo(true, now + 10);
    control.PublishedVideo(true, now + 20);
    Check(!control.Voice.Enabled && control.MicStarts == 0, "future frames cannot revive cancellation");
}
foreach (bool local in new[] { false, true })
{
    var control = Control(local);
    using var ui = Bind(control, external: true);
    ui.Edit("拒绝", false);
    Check(!ui.CanEdit && !ui.Submit() && !ui.ApplyMic(MicAction.Open) && control.MicRequests == 0, "external delegation denied even if misconfigured");
    Check(ui.Stop(), "external session can still be stopped");
}
foreach (bool local in new[] { false, true })
{
    var control = Control(local);
    long now = Environment.TickCount64;
    control.ToggleMic(now);
    using var ui = Bind(control, external: true);
    control.PublishedVideo(true, now + 10);
    control.PublishedVideo(true, now + 20);
    Check(!control.PreparingMic && !control.Voice.Enabled && control.MicRequests == 1,
        "external binding never inherits active or pending audio");
}
{
    bool current = true;
    int stopped = 0;
    var control = Control();
    control.InstructionStatus = (_, phase) => { if (phase == "discarded") current = false; };
    using var ui = Bind(control, current: () => current, stop: () => stopped++);
    ui.Edit("待撤销", false);
    Check(ui.Submit() && ui.Stop() && stopped == 0 && !control.Sending, "discard callback cannot stop replacement");
}
{
    var control = Control(device: null);
    using var ui = Bind(control);
    ui.Edit(new string('文', 800), false);
    Check(!ui.ApplyMic(MicAction.Open) && ui.Submit(), "text without microphone, exact length limit");
    control.Disconnect();
    Check(!ui.Submit() && !ui.Stop() && !ui.CanEdit && !control.Sending, "disconnect revokes queued draft");
}
{
    var control = Control();
    using var ui = Bind(control);
    ui.Edit("已断开", false);
    control.Disconnect(); // no Changed callback
    Check(!ui.ApplyMic(MicAction.Open) && !ui.Submit() && !ui.Stop(), "disconnect checked on click without a refresh");
    control.Ready();
    Check(!ui.Submit() && !ui.ApplyMic(MicAction.Open), "revoked binding cannot be resurrected by Ready");
}
{
    bool current = true;
    var control = Control();
    using var ui = Bind(control, current: () => current);
    ui.Edit("过期", false);
    Check(ui.ApplyMic(MicAction.Open) && ui.Submit(), "active generation");
    current = false;
    Check(!ui.Stop() && !ui.Submit() && !ui.ApplyMic(MicAction.Open) && !control.Sending && !control.Voice.Enabled, "expired target rejects actions and revokes pending work");
}
{
    var callbacks = new Queue<Action>();
    var old = Control();
    using var previous = Bind(old, dispatch: callbacks.Enqueue);
    previous.Edit("旧连接", false);
    Check(previous.Submit(), "async receipt queued");
    old.Sent(old.TakeInstruction()!.Value.Id);
    old.ShowProgress("模拟状态");
    previous.Dispose();
    var replacement = Control();
    using var current = Bind(replacement);
    current.Edit("新连接", false);
    while (callbacks.TryDequeue(out var action)) action();
    Check(!previous.Submit() && !previous.Stop() && !previous.ApplyMic(MicAction.Open), "released events rejected");
    Check(current.Draft == "新连接" && !replacement.Sending && !replacement.Voice.Enabled, "delayed callbacks isolated");
}
{
    var control = Control();
    using var ui = Bind(control);
    ui.Edit("组合中", true);
    control.Pause();
    Check(!ui.CanEdit && !ui.Composing && ui.Draft == "" && !ui.ApplyMic(MicAction.Open), "pause clears composition and rejects stale actions");
}
Console.WriteLine($"WorkspaceSkyConsoleChecks OK ({checkedCount})");
