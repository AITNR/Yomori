using Yomori.Contracts;
using Yomori.WebBridge;
using static Yomori.WebBridge.WebTaskState;

internal static partial class Program
{
    private static int _checks;
    private static void Check(bool ok, string message)
    {
        _checks++;
        if (!ok) throw new InvalidOperationException(message);
    }

    private static async Task Main()
    {
        Check(typeof(IWebTaskHost).GetMethods().Concat(typeof(WebTaskOperations).GetMethods(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic))
            .All(m => m.GetParameters().All(p => p.ParameterType != typeof(Command))), "generic command accepted");
        await Concurrency();
        await Binding();
        await Revocation();
        await Limits();
        await StartRecovery();
        await StopRecovery();
        Console.WriteLine($"WebTaskOperationChecks PASS ({_checks} checks)");
    }

    private static async Task Limits()
    {
        using var f = new Fixture();
        var original = f.Grant;
        f.Grant = original with { ExpiresAt = f.Time.GetUtcNow().AddSeconds(5) };
        var shortApproval = await f.Ticket();
        Check(shortApproval.ExpiresAt == f.Grant.ExpiresAt, "approval outlived grant");
        f.Time.Elapsed += TimeSpan.FromSeconds(5);
        Check((await f.Submit(shortApproval)).State == Denied && f.Starts == 0, "grant expiry boundary");
        f.Grant = original with { GrantId = Guid.NewGuid() };
        var lost = await f.Ticket();
        f.OnStart = _ => throw new TimeoutException();
        await f.Submit(lost);
        var count = 1;
        while (count < 514 && await f.Prepare(f.Bridge.NewIntent()) != null) count++;
        Check(count == 512 && (await f.Submit(lost)).State == Unknown && f.Starts == 1,
            "capacity evicted an uncertain operation or reused a live intent");
        f.Revoked.Cancel();
        using var next = new CancellationTokenSource();
        f.Grant = original with { GrantId = Guid.NewGuid(), Revoked = next.Token };
        Check(await f.Prepare(f.Bridge.NewIntent()) != null && (await f.Poll(lost)).State == Denied,
            "revoked entries not reclaimed or old operation transferred");
    }

    private static async Task Concurrency()
    {
        using var f = new Fixture();
        var intent = f.Bridge.NewIntent();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.OnCheck = () => ready.Task;
        var preparing = Enumerable.Range(0, 16).Select(_ => f.Prepare(intent)).ToArray();
        ready.SetResult();
        var tickets = await Task.WhenAll(preparing);
        var t = tickets[0]!;
        Check(tickets.All(ticket => ticket == t) && t.Operation != Guid.Empty && t.Confirmation != t.Operation,
            "concurrent preflight split one intent");
        Check(t.Queues.Length == 2 && t.Queues[0].Steps[0].BeforeConnect, "incomplete queue display");
        Check((await f.Poll(t)).State == Denied && f.Reads == 0, "read before submit");
        Check(await f.Bridge.PrepareStartAsync(f.Access, intent, f.Start with { Channel = "a" }) == null,
            "intent reused for new target");
        Check(await f.Bridge.PrepareStopAsync(f.Access, intent, f.Stop) == null, "intent reused across methods");
        Check((await f.Submit(t with { Intent = f.Bridge.NewIntent() })).State == Denied, "wrong intent");
        Check((await f.Submit(t with { Confirmation = Guid.NewGuid() })).State == Denied, "wrong confirmation");
        Check((await f.Submit(t with { Stop = f.Stop })).State == Denied && f.Starts == 0, "start as stop");
        var written = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.OnStart = _ => written.Task;
        var first = f.Submit(t);
        var duplicates = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => f.Submit(t))));
        Check(duplicates.All(r => r.Operation == t.Operation && r.State == Checking) && f.Starts == 1,
            "double click issued multiple writes");
        written.SetResult(f.Run(t.Operation));
        var response = await first;
        Check(response.State == Running && response.Batch == f.Batch && f.Sent == t.Operation, "lost original operation");
        f.Time.Elapsed = TimeSpan.FromMinutes(2);
        Check(await f.Submit(t) == response && await f.Prepare(intent) == t && f.Starts == 1, "late retry dispatched");
        var restarted = new WebTaskOperations(f.Workspace, f.Epoch, f, f.Time);
        Check(await restarted.PrepareStartAsync(f.Access, intent, f.Start) == null && restarted.Generation != intent.Generation,
            "restarted Bridge accepted old intent");
        Check((await restarted.ConfirmAsync(f.Access, intent, t.Confirmation)).State == Denied &&
            (await restarted.QueryAsync(f.Access, t.Operation)).State == Denied && f.Starts == 1 && f.Reads == 0,
            "missing volatile index treated as permission");
    }

    private static async Task Binding()
    {
        using var f = new Fixture();
        var original = f.Plan!;
        var basis = f.Start;
        var targets = new[] { basis with { Workspace = Guid.NewGuid() }, basis with { Epoch = Guid.NewGuid() },
            basis with { TodayKey = "1970-01-02" }, basis with { ProfileVersion = "profile-2" },
            basis with { Revision = 4 }, basis with { Slot = "other" }, basis with { Channel = "a" } };
        foreach (var target in targets)
        {
            Check(await f.Bridge.PrepareStartAsync(f.Access, f.Bridge.NewIntent(), target) == null, "different target prepared");
            var t = await f.Ticket();
            f.Plan = original with { Target = target };
            Check((await f.Submit(t)).State == Rejected, "stale target confirmed");
            f.Plan = original;
        }
        var a = original.Queues[0];
        var b = original.Queues[1];
        foreach (var changed in new WebStartPlan?[] { null, original with { Digest = new string('B', 64) },
            original with { Queues = [a] }, original with { Queues = [b, a] }, original with { Queues = [a, a] },
            original with { Queues = [a, b with { Steps = [new("other", 0, false)] }] },
            original with { Queues = [a with { Steps = [new("", 8, true), new("alpha", 0, false)] }, b] } })
        {
            var ticket = await f.Ticket();
            f.Plan = changed;
            Check((await f.Submit(ticket)).State == Rejected, "plan not revalidated");
            f.Plan = original;
            Check((await f.Submit(ticket)).State == Rejected, "failed recheck did not consume confirmation");
        }
        Check(f.Starts == 0, "stale plan wrote to host");
        foreach (var invalid in new[] { original with { Digest = "bad" }, original with { Queues = [] },
            original with { Queues = [a, b with { Channel = "other" }] }, original with { Queues = [a, a] },
            original with { Queues = [a with { Steps = [] }] }, original with { Queues = [a with { Steps = [new("", 10, false)] }] },
            original with { Queues = [a with { Steps = [new("a", 0, false), new("", 1, true)] }] } })
        {
            f.Plan = invalid;
            Check(await f.Prepare(f.Bridge.NewIntent()) == null, "malformed preflight allowed");
        }
        f.Plan = original;
        var expires = await f.Ticket();
        f.Time.Elapsed = TimeSpan.FromSeconds(60);
        Check((await f.Submit(expires)).State == Denied && await f.Prepare(expires.Intent) == null, "expiry boundary");
        var rollback = await f.Ticket();
        f.Time.Elapsed += TimeSpan.FromSeconds(61);
        f.Time.WallOffset = TimeSpan.FromMinutes(-1);
        Check((await f.Submit(rollback)).State == Denied, "clock rollback extended confirmation");
        var delayed = await f.Ticket();
        f.OnCheck = () => { f.Time.Elapsed += TimeSpan.FromMinutes(2); return Task.CompletedTask; };
        Check((await f.Submit(delayed)).State == Rejected && f.Starts == 0, "expired during recheck");
    }

    private static async Task Revocation()
    {
        using var f = new Fixture();
        var t = await f.Ticket();
        var a = f.Access()!;
        var d = a.Device;
        var g = f.Grant;
        var other = Guid.NewGuid();
        foreach (var bad in new BridgeTaskAccess?[] { null,
            new(d with { DeviceId = other }, g with { DeviceId = other }), new(d with { Channels = ["a"] }, g),
            new(d with { Channels = ["a", "b", "", "extra"] }, g), new(d with { Workspace = other }, g),
            new(d with { Revoked = default }, g), new(d, g with { Revoked = default }), new(d, g with { GrantId = other }),
            new(d, g with { Epoch = other }), new(d, g with { Workspace = other }), new(d, g with { Queues = [] }),
            new(d, g with { ExpiresAt = g.ExpiresAt.AddMinutes(1) }), new(d, g with { ExpiresAt = f.Time.GetUtcNow() }),
            new(d, g with { Queues = [g.Queues[0], g.Queues[1]] }),
            new(d, g with { Queues = [g.Queues[0], g.Queues[1], g.Queues[2] with { Stop = false }] }) })
            Check((await f.Bridge.ConfirmAsync(() => bad, t.Intent, t.Confirmation)).State == Denied, "authorization drift");
        foreach (var bad in new[] { g with { Queues = [g.Queues[0]] },
            g with { Queues = [g.Queues[0], g.Queues[1] with { Start = false }] },
            g with { Queues = [g.Queues[0], g.Queues[1] with { Preflight = false }] },
            g with { Queues = [.. g.Queues, g.Queues[0] with { Channel = "A" }] } })
        {
            f.Grant = bad;
            Check(await f.Prepare(f.Bridge.NewIntent()) == null, "partial or ambiguous permission");
        }
        f.Grant = g with { Queues = [.. g.Queues.Reverse()] };
        var r = await f.Submit(t);
        Check(r.State == Running && f.Starts == 1, "equivalent authorization rejected");
        Check((await f.Bridge.QueryAsync(() => new(d with { DeviceId = other }, g with { DeviceId = other }), t.Operation))
            .State == Denied && f.Reads == 0, "cross-device read");
        f.Sessions.Revoke(d.DeviceId);
        Check((await f.Poll(t)).State == Denied && (await f.Submit(t)).State == Denied && f.Reads == 0, "cached after logout");

        using var duringCheck = new Fixture();
        var first = await duringCheck.Ticket();
        duringCheck.OnCheck = () => { duringCheck.Revoked.Cancel(); return Task.CompletedTask; };
        Check((await duringCheck.Submit(first)).State == Denied && duringCheck.Starts == 0, "revoked during preflight");
        using var duringWrite = new Fixture();
        var second = await duringWrite.Ticket();
        duringWrite.OnStart = op => { duringWrite.Revoked.Cancel(); return Task.FromResult(duringWrite.Run(op)); };
        Check((await duringWrite.Submit(second)).State == Denied && duringWrite.WriteCancelled &&
            (await duringWrite.Poll(second)).State == Denied && duringWrite.Starts == 1, "revoked while sending");
        using var duringPoll = new Fixture();
        var third = await duringPoll.Ticket();
        await duringPoll.Submit(third);
        duringPoll.OnRead = op => { duringPoll.Revoked.Cancel(); return Task.FromResult(duringPoll.Run(op, "completed")); };
        Check((await duringPoll.Poll(third)).State == Denied, "revoked during reply");
    }
}
