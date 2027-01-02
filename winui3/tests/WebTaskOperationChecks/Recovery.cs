using Yomori.Contracts;
using Yomori.WebBridge;
using static Yomori.WebBridge.WebTaskState;

internal static partial class Program
{
    private static async Task StartRecovery()
    {
        using var f = new Fixture();
        f.OnStart = _ => throw new TimeoutException();
        var t = await f.Ticket();
        Check((await f.Submit(t)).State == Unknown && f.Sent == t.Operation, "timeout treated as rejected");
        Check((await f.Submit(t)).State == Unknown && f.Starts == 1, "timeout replay");
        Check((await f.Poll(t)).State == Unknown && f.Read == t.Operation && f.HistoryReads == 1, "operation miss proved failure");
        var done = f.Run(t.Operation, "completed");
        foreach (var bad in new[] { done with { Position = new(Guid.NewGuid(), 1) }, done with { Revision = 8 },
            done with { ObjectId = "bad" }, f.Run(Guid.NewGuid(), "completed"), done with { Run = done.Run! with { Slot = "wrong" } },
            done with { Run = done.Run! with { Channels = [done.Run.Channels![0]] } },
            done with { Run = done.Run! with { Finished = null } },
            done with { Run = done.Run! with { Channels = [done.Run.Channels![0],
                done.Run.Channels[1] with { State = "running", Finished = null }] } },
            done with { Run = done.Run! with { Channels = [done.Run.Channels![0],
                done.Run.Channels[1] with { State = "failed" }] } },
            done with { Error = f.Fault("uncertain", true).Error }, f.Fault("busy"), f.Fault("interrupted") })
        {
            f.OnRead = _ => Task.FromResult(bad);
            Check((await f.Poll(t)).State == Unknown && f.Starts == 1, "inconclusive record changed outcome");
        }
        f.OnRead = _ => throw new IOException();
        Check((await f.Poll(t)).State == Unknown, "read error changed outcome");
        f.OnRead = null;
        f.History = offset => offset switch
        {
            0 => new(Guid.NewGuid(), new(f.Epoch, 8), History: Enumerable.Range(0, Protocol.PageSize)
                .Select(_ => f.Run(Guid.NewGuid(), "completed").Run!).ToArray(), More: true),
            Protocol.PageSize => new(Guid.NewGuid(), new(f.Epoch, 8), History: [done.Run!]),
            _ => throw new InvalidOperationException("incorrect history offset")
        };
        var final = await f.Poll(t);
        Check(final.State == Completed && final.Batch == f.Batch && f.HistoryReads == 3, "paged recovery");
        Check(await f.Submit(t) == final && await f.Poll(t) == final && f.Starts == 1 && f.HistoryReads == 3,
            "settled start was dispatched or polled again");

        using var g = new Fixture();
        var maybe = await g.Ticket();
        g.OnStart = op => Task.FromResult(g.Run(op, "completed") with { Error = g.Fault("rejected", true).Error });
        Check((await g.Submit(maybe)).State == Unknown && (await g.Submit(maybe)).State == Unknown && g.Starts == 1,
            "MayHaveApplied was definitive or replayed");
        g.OnRead = op => Task.FromResult(g.Run(op));
        Check((await g.Poll(maybe)).State == Running, "journal did not recover original operation");
        g.OnRead = op => Task.FromResult(g.Run(op, "completed", Guid.NewGuid().ToString("N")));
        Check((await g.Poll(maybe)).State == Unknown, "batch changed after acceptance");
        var slow = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        g.OnRead = _ => slow.Task;
        var stale = g.Poll(maybe);
        g.OnRead = op => Task.FromResult(g.Run(op, "failed"));
        Check((await g.Poll(maybe)).State == Failed, "failed launch projected as success");
        slow.SetResult(g.Run(maybe.Operation));
        Check((await stale).State == Failed && g.Starts == 1, "late response rolled back settlement");

        using var h = new Fixture();
        foreach (var error in new Exception[] { new OperationCanceledException(), new IOException(), new InvalidDataException() })
        {
            var lost = await h.Ticket();
            h.OnStart = _ => Task.FromException<Reply>(error);
            Check((await h.Submit(lost)).State == Unknown && (await h.Submit(lost)).Operation == lost.Operation,
                "transport error caused replay");
        }
        Check(h.Starts == 3, "unexpected write count after lost replies");
        h.OnStart = _ => Task.FromResult(h.Fault("revision"));
        var rejected = await h.Ticket();
        Check((await h.Submit(rejected)).State == Rejected && (await h.Poll(rejected)).State == Rejected && h.Reads == 0,
            "definitive rejection not retained");
    }

    private static async Task StopRecovery()
    {
        using var f = new Fixture();
        foreach (var channel in new[] { null, " ", "local", "*", "other", "A", "a " })
            Check(await f.Bridge.PrepareStopAsync(f.Access, f.Bridge.NewIntent(), f.Stop with { Channel = channel! }) == null,
                "unspecified channel widened to entire batch");
        var original = f.Active!;
        foreach (var invalid in new WebStopPlan?[] { null, original with { RunOperation = Guid.NewGuid() },
            original with { Slot = "other" }, original with { Target = f.Stop with { Batch = Guid.NewGuid().ToString("N") } } })
        {
            var stale = await f.Ticket(true);
            f.Active = invalid;
            Check((await f.Submit(stale)).State == Rejected && f.Stops == 0, "stopped a changed run");
            f.Active = original;
        }
        var t = await f.Ticket(true);
        Check((await f.Submit(t with { Stop = null })).State == Denied, "stop as start");
        Check((await f.Submit(t with { Stop = t.Stop! with { Channel = "b" } })).State == Denied, "mismatched channel");
        Check((await f.Submit(t with { Stop = t.Stop! with { Batch = Guid.NewGuid().ToString("N") } })).State == Denied,
            "mismatched batch");
        Check((await f.Submit(t)).State == StopRequested && f.Stopped == f.Stop && f.Stops == 1, "stop ACK became terminal");
        Check((await f.Poll(t)).State == StopRequested, "running target reported stopped");
        var finished = f.Run(f.Original, "stopped");
        var other = finished.Run!.Channels![1];
        var selected = finished.Run.Channels[0];
        foreach (var bad in new[] { f.Run(f.Original, "stopped", Guid.NewGuid().ToString("N")), f.Run(Guid.NewGuid(), "stopped"),
            finished with { Run = finished.Run with { Slot = "new" } }, finished with { ObjectId = "bad" },
            finished with { Position = new(Guid.NewGuid(), 1) }, finished with { Run = finished.Run with { Channels = [other] } },
            finished with { Run = finished.Run with { Channels = [selected, selected] } },
            finished with { Run = finished.Run with { Channels = [selected with { Finished = null }] } } })
        {
            f.OnChannel = () => bad;
            Check((await f.Poll(t)).State == Unknown && f.ChannelRead == f.Stop, "mismatched stop proof");
        }
        f.OnChannel = () => finished with { Run = finished.Run with { State = "running", Finished = null,
            Channels = [selected, other with { State = "running", Finished = null }] } };
        Check((await f.Poll(t)).State == Stopped && (await f.Submit(t)).State == Stopped && f.Stops == 1,
            "per-channel settlement lost");
        Check(f.Reads == 0 && f.HistoryReads == 0 && f.Starts == 0, "stop used operation ledger");

        using var g = new Fixture();
        g.OnStop = () => throw new TimeoutException();
        var lost = await g.Ticket(true);
        Check((await g.Submit(lost)).State == Unknown && (await g.Submit(lost)).State == Unknown, "stop timeout replayed");
        Check((await g.Poll(lost)).State == Unknown, "stop timeout plus running became success");
        g.OnChannel = () => g.Run(g.Original, "completed");
        Check((await g.Poll(lost)).State == Completed && g.ChannelRead == g.Stop && g.Stops == 1 &&
            g.Reads == 0 && g.HistoryReads == 0, "natural completion counted as stopped");

        using var h = new Fixture();
        var local = h.Stop with { Channel = "" };
        h.Active = h.Active! with { Target = local };
        var approval = await h.Bridge.PrepareStopAsync(h.Access, h.Bridge.NewIntent(), local);
        Check(approval != null && (await h.Submit(approval)).State == StopRequested && h.Stopped?.Channel == "",
            "explicit local queue lost");
    }
}
