using Yomori.Contracts;
using static Yomori.ViewModels.HostShellProjection;

// Synthetic snapshots only. Do not attach to a live Host or modify the user's data.
static void Require(bool ok, string label)
{
    if (!ok) throw new InvalidOperationException(label);
}
static void Reject(Func<Command> request, string label)
{
    try { _ = request(); }
    catch (InvalidOperationException) { return; }
    throw new InvalidOperationException(label);
}
var epoch = Guid.NewGuid();
var local = new ChannelRun("", "local-claim", null, null, "running", CanPause: true);
var remote = new ChannelRun("channel-a", "claim-a", "current-command", "generation-a", "paused", CanResume: true);
var running = new RunInfo(Guid.NewGuid(), "active", "slot", "running", DateTimeOffset.UnixEpoch, Channels: [local, remote]);
var finished = running with { Batch = "previous", State = "completed", Finished = DateTimeOffset.UnixEpoch.AddMinutes(1) };
var snapshot = new Snapshot(new(epoch, 10), 4, true, new(2, true),
    [new("a", "任务甲", true, 1, null), new("b", "任务乙", true, 1, null)],
    [new("slot", null, [], [], [new("", true, ["a", "b", "archived"], EnabledEntries: [true, false, true]),
        new("channel-a", false, ["b"])])], running, finished, 0, false, null, TodayKey: "2027-01-01", ShutdownBatch: "shutdown");

var (count, rows) = Calendar(snapshot);
Require(count == 1 && rows.Single() == "手动 · 本机　任务甲", "disabled and archived entries");
Require(CanPause(local) && !CanResume(local) && CanResume(remote) && !CanPause(remote), "per-lane receipts");
Require(!CanResume(remote with { CanPause = true }) && !CanPause(remote with { CanPause = true }), "contradictory receipt");
Require(RunCommand(running, "pause-run", null) == new Command("pause-run", Target: "active"), "whole batch");
Require(RunCommand(running, "pause-run", "") == new Command("pause-run", Target: "active", Channel: ""), "local queue");
Require(RunCommand(running, "resume-run", "channel-a") == new Command("resume-run", Target: "active", Channel: "channel-a"), "resume lane");
Require(RunCommand(running, "stop", "channel-a") == new Command("stop", Target: "active", Channel: "channel-a"), "stop lane");
foreach (var state in new[] { "running", "paused", "uncertain" })
{
    var view = running with { Channels = [remote with { State = state }] };
    Require(RunCommand(view, "stop-script", "channel-a") == new Command("stop-script", Target: "active",
        Channel: "channel-a", Name: "current-command", Enabled: true), "stop only current script");
}
Reject(() => RunCommand(running, "resume", null), "maintenance command used as task resume");
Reject(() => RunCommand(running, "stop-script", ""), "local script-only stop");
Reject(() => RunCommand(running, "stop-script", null), "untargeted script-only stop");
Reject(() => RunCommand(running, "stop", "missing"), "retargeted command");
Reject(() => RunCommand(finished, "stop", null), "terminal batch");
Reject(() => RunCommand(running, "pause-run", "channel-a"), "already paused");
Reject(() => RunCommand(running with { Channels = [local with { CanPause = false }] }, "pause-run", null), "missing capability");
Require(SameRun(snapshot, snapshot) && !SameRun(snapshot, snapshot with { Active = running with { Batch = "new" } }), "different batch");
var restarted = snapshot with { Position = new(Guid.NewGuid(), 1) };
Require(!SameRun(snapshot, restarted), "stale Host");
Require(!Settled(snapshot, epoch, running.Batch), "active batch is not terminal");
var done = snapshot with { Active = null, Latest = finished with { Batch = running.Batch } };
Require(Settled(done, epoch, running.Batch), "confirmed terminal receipt");
Require(!Settled(done, epoch, "other") && !Settled(done, Guid.NewGuid(), running.Batch), "mismatched receipt");
Require(!Settled(done with { Latest = running with { State = "acknowledged" } }, epoch, running.Batch), "manual check is not terminal");
Require(StillCurrent(done, done) && !StillCurrent(done, done with { Revision = 5 }) &&
    !StillCurrent(done, done with { TodayKey = "2027-01-02" }) && !StillCurrent(done, done with { Unresolved = Guid.NewGuid() }), "preflight invalidation");
Require(CancelShutdown(snapshot, snapshot) == new Command("cancel-shutdown", Target: "shutdown"), "shutdown differs from active and latest");
Reject(() => CancelShutdown(snapshot, restarted), "shutdown on different Host");
Reject(() => CancelShutdown(snapshot, snapshot with { ShutdownBatch = "future" }), "new shutdown request");
Reject(() => CancelShutdown(snapshot, snapshot with { ShutdownBatch = null }), "withdrawn shutdown");
Console.WriteLine("Original UI shell snapshot checks passed.");
