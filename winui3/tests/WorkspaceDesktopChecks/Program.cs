using Yomori.Backend.Windows;
using Yomori.Services;
using Buffer = Yomori.Services.ReadOnlyFrameBuffer;

static void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
}

const string move = """[{"type":"move","x":1279,"y":719}]""";
var batch = LiveWindowBatch.Read(move, 1280, 720, false) ?? throw new InvalidOperationException();
Check(LiveWindowBatch.Read(move, 1281, 720, false) == null && LiveWindowBatch.Read(move, 1280, 1281, false) == null &&
    LiveWindowBatch.Read(move, 1279, 720, false) == null && LiveWindowBatch.Read(move, 1280, 720, true) == null, "grid");
const string scene = """{"client":[0,0,1920,1080],"cursor":[1919,1079],"mode":"absolute","shell":true}""";
bool Matches(string json) => DesktopFrameHistory.MatchesScene(json, 1920, 1080, batch);
Check(Matches(scene) && !Matches(scene.Replace("0,0,", "1,0,")) && !Matches(scene.Replace("1080", "1081")) &&
    !Matches(scene.Replace("1919", "1920")) && !Matches("monitor-only"), "scene");
var history = new DesktopFrameHistory();
history.Observe(1, 100, "a");
history.Observe(2, 101, "a");
Check(history.Focus(1, 100, 200) == "a" && history.Focus(1, 101, 200) == null, "exact frame pair");
Check(history.Focus(2, 101, 100) == null && history.Focus(2, 101, 1600) == "a" &&
    history.Focus(2, 101, 1601) == null, "frame age in [0, 1500)");
history.Observe(3, 102, "b");
history.Observe(4, 103, "a");
Check(history.Focus(1, 100, 200) == null && history.Focus(3, 102, 200) == null, "focus changed and returned");
history.Observe(5, 104, null);
Check(history.Focus(4, 103, 200) == null && history.Focus(5, 104, 200) == null, "waiting");
history.Observe(6, 105, "a");
history.Consume();
Check(history.Focus(6, 105, 200) == null, "replay");

// Simulate a reader paused behind SkySampleGate. Join the real fanout, publish
// to both slots, then never borrow or return either before the receipt resolves.
var source = new Buffer.Source("channel", "generation", 1, "monitor", 1, 1920, 1080);
var key = new WindowFrameFanout.Key(source, "sid", "Yomori.SessionDesktop");
using var group = new WindowFrameFanout(key, TimeProvider.System);
var slots = new HashSet<int>();
var reader = group.Join(key, (index, _) => slots.Add(index));
var proof = new DesktopEvidence();
long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
async Task Capture(long ticks, string? focus, Task? publishAfter = null)
{
    var frame = new Buffer.Frame(source, ticks, now);
    history.Observe(ticks, now, focus);
    if (publishAfter != null) await publishAfter;
    // The history drops an unbound focus. The producer sees the raw change marker.
    int published = await group.TickAsync(_ => Task.FromResult(frame), () => key, default,
        publish => { proof.Confirm(ticks, focus ?? "desk3:change"); publish(); });
    Check(published == 1, $"publish frame {ticks}");
}

await Capture(10, "a");
await Capture(11, "a");
Check(slots.SetEquals([0, 1]), "two unread slots");
var after = proof.Arm("a", 12);
await Capture(12, "a");
Check(!after.IsCompleted, "QPC release floor");
await Capture(13, "a");
Check(await DesktopEvidence.WaitAsync(after, TimeSpan.FromMilliseconds(100), default) == 13, "independent proof");

// A frame sampled before the second release can reach the input mutex late.
// Keep both focus and wall time identical so only the QPC floor distinguishes it.
var expired = proof.Arm("a", 14);
var allowPublish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var delayed = Capture(15, "a", allowPublish.Task);
Check(!delayed.IsCompleted && history.Focus(15, now, now) == "a", "sampled but not published");
Check(await DesktopEvidence.WaitAsync(expired, TimeSpan.FromMilliseconds(20), default) == 0, "timeout");
var next = proof.Arm("a", 16);
allowPublish.SetResult();
await delayed;
Check(expired.IsCompletedSuccessfully && await expired == 0, "retired wait cannot acquire late evidence");
Check(!next.IsCompleted, "late sample from previous batch");
await Capture(16, "a");
Check(!next.IsCompleted, "release equality after timeout");
await Capture(17, "a");
Check(next.IsCompletedSuccessfully && await next == 17, "only fresh evidence completes next batch");

async Task CheckFocusGap(long release, string? intervening)
{
    var ticket = reader.Borrow(source) ?? throw new InvalidOperationException("missing reader frame");
    var old = ticket.Image;
    Check(reader.Return(ticket, _ => source) && history.Focus(old.Sequence, old.CapturedAtMs, now) == "a",
        "returned frame initially valid");
    var pending = proof.Arm("a", release);
    await Capture(release + 1, intervening);
    Check(pending.IsCompletedSuccessfully && await pending == 0, "first mismatched sample denies proof");
    await Capture(release + 2, "a");
    Check(await pending == 0 && history.Focus(old.Sequence, old.CapturedAtMs, now) == null,
        "restored focus cannot revive old proof or returned frame");
    Check(history.Focus(release + 2, now, now) == "a", "restored focus has its own frame");
}

await CheckFocusGap(18, "b");
await CheckFocusGap(21, null);
Check(reader.Reason == null, "reader still connected");
Console.WriteLine("PASS desktop grid, scene, history, focus, replay, two unread slots, QPC, timeout, late evidence, focus loss and return");
