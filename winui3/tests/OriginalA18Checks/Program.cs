using Yomori.Contracts;
using Yomori.ViewModels;

// The production session and command projection run against an in-memory endpoint only.
// Each barrier represents an outstanding reply. No server, window or input device is used.
internal static class Program
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static readonly Command Write = new("revoke-mcp", Target: "write", Enabled: false);
    private static readonly Command All = Write with { Target = "all" };
    private static TaskCompletionSource<Reply> Barrier() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
    }
    private static async Task Refused(Task work)
    {
        try { await work.WaitAsync(Deadline); }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or OperationCanceledException) { return; }
        throw new InvalidOperationException("Expected rejection");
    }
    private static Reply Ack(Snapshot view, string id) => new(Guid.NewGuid(), view.Position, ObjectId: id);
    private static Snapshot WithRun(Snapshot view) => view with
    {
        Profile = view.Profile! with { Policy = view.Profile!.Policy! with { Mcp = "write" } },
        Active = new(Guid.NewGuid(), "batch", "slot", "running", DateTimeOffset.UtcNow, Channels:
            [new("a", "claim", "cmd", "g", "running"), new("", "local", "local-command", null, "running")])
    };
    private static async Task<(HostSession, Fixture)> Open()
    {
        var id = Guid.NewGuid();
        var endpoint = new Fixture(Path.Combine(Path.GetTempPath(), id.ToString("N")), id);
        endpoint.View = WithRun(endpoint.View);
        var session = new HostSession(id, notify => notify(), _ => endpoint, TimeSpan.FromHours(1));
        await session.StartAsync(allowLaunch: false);
        return (session, endpoint);
    }

    private static async Task BusyAndPending()
    {
        var (session, endpoint) = await Open();
        await using var cleanup = session;
        var unresolved = Guid.NewGuid();
        endpoint.View = endpoint.View with { Unresolved = unresolved };
        await session.RefreshAsync();
        var basis = session.Current!;
        var target = session.EmergencyFor(basis);
        var normal = Barrier();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        endpoint.Respond = (command, epoch, token) =>
        {
            Check(epoch == basis.Position.Epoch, "wrong epoch");
            if (command.Method == "health") { entered.SetResult(); return normal.Task.WaitAsync(token); }
            return Task.FromResult(Ack(basis, command == All ? "off" : command == Write ? "read" : "batch"));
        };
        var blocked = session.QueryAsync(new("health"));
        await entered.Task.WaitAsync(Deadline);
        foreach (var command in new[] { HostShellProjection.RunCommand(basis.Active!, "stop", null),
            HostShellProjection.RunCommand(basis.Active!, "stop", ""), HostShellProjection.RunCommand(basis.Active!, "stop", "a"),
            HostShellProjection.RunCommand(basis.Active!, "stop-script", "a"), Write, All })
        {
            var reply = await session.SendEmergencyAsync(command, target).WaitAsync(Deadline);
            Check(reply.Error == null && !normal.Task.IsCompleted, "waited for ordinary command");
        }
        Check(session.PendingOperation == unresolved && session.Current!.Active == basis.Active, "pending or active changed");
        Check(session.Current!.Position == basis.Position && endpoint.Reads == 2 && endpoint.Attachments == 1, "unexpected resync");
        Check(endpoint.Calls.SequenceEqual(new[] { "health", "stop", "stop", "stop", "stop-script", "revoke-mcp", "revoke-mcp" }), "retry");
        normal.SetResult(Ack(basis, "ok"));
        await blocked.WaitAsync(Deadline);
        await session.RefreshAsync(); // intentionally stale snapshot with write permission
        Check(session.Current!.Profile!.Policy!.Mcp == "off" && session.PendingOperation == unresolved, "old grant restored");
    }

    private static async Task RejectedShapesAndTargets()
    {
        var (session, endpoint) = await Open();
        await using var cleanup = session;
        var basis = session.Current!;
        var target = session.EmergencyFor(basis);
        var script = HostShellProjection.RunCommand(basis.Active!, "stop-script", "a");
        var stop = HostShellProjection.RunCommand(basis.Active!, "stop", "a");
        foreach (var invalid in new Command[] { new("health"), new("pause-run", Target: "batch"), new("limit-mcp", Seconds: 3),
            All with { Enabled = true }, Write with { Name = "extra" }, All with { Target = "other" }, All with { Scope = "extra" },
            script with { Name = "other" }, script with { Channel = "" }, script with { Enabled = null }, script with { Index = 1 },
            stop with { Channel = "other" }, stop with { Target = "old" }, stop with { Version = "v1" }, stop with { Name = "extra" } })
            await Refused(session.SendEmergencyAsync(invalid, target));
        var run = basis.Active!;
        var lane = run.Channels![0];
        foreach (var next in new[] { run with { Operation = Guid.NewGuid() }, run with { Channels = [lane with { CommandId = "next" }] },
            run with { Channels = [lane with { Generation = "new" }] }, run with { Channels = [lane with { Claim = "other" }] },
            run with { Channels = [lane with { Finished = DateTimeOffset.UtcNow }] }, run with { Channels = [lane, lane] } })
        {
            endpoint.View = basis with { Active = next };
            await session.RefreshAsync();
            await Refused(session.SendEmergencyAsync(script, target));
        }
        Check(endpoint.Calls.IsEmpty && endpoint.Attachments == 1, "invalid request reached the endpoint");
    }

    private static async Task ConcurrentRevocation()
    {
        var (session, endpoint) = await Open();
        await using var cleanup = session;
        var basis = session.Current!;
        var target = session.EmergencyFor(basis);
        var late = Barrier();
        endpoint.Respond = (c, _, _) => c == Write ? late.Task : Task.FromResult(Ack(basis, "off"));
        var request = session.SendEmergencyAsync(Write, target);
        await Refused(session.SendEmergencyAsync(Write, target));
        Check(session.PermissionReview.IsCancellationRequested, "new approval during revocation");
        await session.SendEmergencyAsync(All, target).WaitAsync(Deadline);
        late.SetResult(Ack(basis, "read"));
        await request.WaitAsync(Deadline);
        Check(session.Current!.Profile!.Policy!.Mcp == "off", "late reduction restored read");
        endpoint.View = WithRun(Fixture.Initial());
        await session.RefreshAsync();
        Check(session.Current!.Profile!.Policy!.Mcp == "write", "independent epoch was masked");
        await Refused(session.SendEmergencyAsync(All, target));
        Check(endpoint.Calls.Count == 2, "stale request replayed");
    }

    private static async Task FullStopOvertakesScriptOnly()
    {
        var (session, endpoint) = await Open();
        await using var cleanup = session;
        var basis = session.Current!;
        var target = session.EmergencyFor(basis);
        var script = HostShellProjection.RunCommand(basis.Active!, "stop-script", "a");
        var full = HostShellProjection.RunCommand(basis.Active!, "stop", null);
        var late = Barrier();
        endpoint.Respond = (c, _, _) => c == script ? late.Task : Task.FromResult(Ack(basis, "batch"));
        var first = session.SendEmergencyAsync(script, target);
        var secondEntry = session.EmergencyFor(session.Current!);
        await Refused(session.SendEmergencyAsync(HostShellProjection.RunCommand(basis.Active!, "stop-script", "a"), secondEntry));
        await session.SendEmergencyAsync(HostShellProjection.RunCommand(basis.Active!, "stop", ""), target).WaitAsync(Deadline);
        await session.SendEmergencyAsync(HostShellProjection.RunCommand(basis.Active!, "stop", "a"), target).WaitAsync(Deadline);
        var done = await session.SendEmergencyAsync(full, target).WaitAsync(Deadline);
        Check(done.Error == null && !first.IsCompleted && endpoint.Calls.SequenceEqual(new[] { "stop-script", "stop", "stop", "stop" }),
            "duplicate sent or full stop blocked");
        late.SetResult(Ack(basis, "batch"));
        await first.WaitAsync(Deadline);
    }

    private static async Task ConcurrentChannelStops()
    {
        var (session, endpoint) = await Open();
        await using var cleanup = session;
        var basis = session.Current!;
        var target = session.EmergencyFor(basis);
        var late = Barrier();
        var remote = HostShellProjection.RunCommand(basis.Active!, "stop", "a");
        var local = HostShellProjection.RunCommand(basis.Active!, "stop", "");
        endpoint.Respond = (c, _, _) => c == remote ? late.Task : Task.FromResult(Ack(endpoint.View, "batch"));
        var first = session.SendEmergencyAsync(remote, target);
        endpoint.View = basis with { Position = basis.Position with { Sequence = basis.Position.Sequence + 1 } };
        await session.RefreshAsync();
        var fresh = session.EmergencyFor(session.Current!);
        await Refused(session.SendEmergencyAsync(new("stop", Target: "batch", Channel: "a"), fresh));
        await session.SendEmergencyAsync(local, fresh).WaitAsync(Deadline);
        Check(!first.IsCompleted && endpoint.Calls.Count == 2, "unrelated channel blocked");
        late.SetResult(Ack(endpoint.View, "batch"));
        await first.WaitAsync(Deadline);
        // A separate, explicit user action is allowed only after the previous call has returned.
        await session.SendEmergencyAsync(remote, fresh).WaitAsync(Deadline);
        Check(endpoint.Calls.Count == 3, "completed operation left a reservation");
    }

    private static async Task CancelApprovals(bool revoke)
    {
        var (session, endpoint) = await Open();
        await using var cleanup = session;
        var basis = session.Current!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = Barrier();
        endpoint.Respond = (command, _, token) =>
        {
            if (command == Write) return Task.FromResult(Ack(basis, "read"));
            entered.SetResult();
            return held.Task.WaitAsync(token);
        };
        var blocking = session.QueryAsync(new("health"));
        await entered.Task.WaitAsync(Deadline);
        var consent = session.PermissionReview;
        var mcp = session.StartWithMcpAsync(["--allow-mcp", "--allow-mcp-write"], 5000, new string('x', 32));
        var ordinary = session.StartAsync(grants: ["--allow-graphics"], ct: consent);
        var shutdown = session.ShutdownAsync(consent);
        if (revoke) await session.SendEmergencyAsync(Write, session.EmergencyFor(basis)).WaitAsync(Deadline);
        else session.CancelPermissionReview();
        Check(consent.IsCancellationRequested && !session.PermissionReview.IsCancellationRequested, "review did not expire");
        held.SetResult(Ack(basis, "ok"));
        await blocking.WaitAsync(Deadline);
        await Refused(mcp);
        await Refused(ordinary);
        await Refused(shutdown);
        Check(endpoint.Attachments == 1 && !endpoint.Calls.Contains("prepare-shutdown"), "old approval restarted host");
    }

    private static async Task FreshApprovalAfterExit(bool mcp)
    {
        var (session, endpoint) = await Open();
        await using var cleanup = session;
        endpoint.View = endpoint.View with { Active = null };
        await session.RefreshAsync();
        var consent = session.PermissionReview;
        await session.ShutdownAsync(consent);
        Check(!session.Connected && !consent.IsCancellationRequested, "approved restart canceled");
        endpoint.View = Fixture.Initial();
        if (mcp)
        {
            endpoint.View = endpoint.View with { Profile = endpoint.View.Profile! with { Policy = endpoint.View.Profile!.Policy! with { Mcp = "read" } } };
            await session.StartWithMcpAsync(["--allow-mcp"], 5000, new string('x', 32), consent);
        }
        else await session.StartAsync(grants: ["--allow-graphics"], ct: consent);
        Check(session.Connected && session.LaunchedEpoch == endpoint.View.Position.Epoch && endpoint.Attachments == 2 &&
            session.Current!.Profile!.Policy!.Mcp == (mcp ? "read" : "off"), "approved restart changed scope");
    }

    private static async Task ReplacedStopTarget(bool replaceRun)
    {
        var (session, endpoint) = await Open();
        await using var cleanup = session;
        var basis = session.Current!;
        var run = basis.Active!;
        var late = Barrier();
        endpoint.Respond = (_, _, _) => late.Task;
        var stop = HostShellProjection.RunCommand(run, "stop-script", "a");
        var request = session.SendEmergencyAsync(stop, session.EmergencyFor(basis));
        endpoint.View = basis with { Active = replaceRun ? run with { Operation = Guid.NewGuid() } :
            run with { Channels = [run.Channels![0] with { CommandId = "replacement" }] } };
        await session.RefreshAsync();
        late.SetResult(Ack(basis, run.Batch));
        await Refused(request);
        Check(endpoint.Calls.Count == 1 && session.Current!.Active == endpoint.View.Active, "late stop switched scope");
    }

    private static async Task LateReply(string cause)
    {
        var (session, endpoint) = await Open();
        await using var cleanup = session;
        var basis = session.Current!;
        var target = session.EmergencyFor(basis);
        var late = Barrier();
        endpoint.Respond = (_, _, _) => late.Task;
        var request = session.SendEmergencyAsync(All, target);
        switch (cause)
        {
            case "disconnect":
                endpoint.FailRead = true;
                try { await session.RefreshAsync(); } catch (IOException) { }
                endpoint.FailRead = false;
                await session.RefreshAsync();
                break;
            case "epoch": endpoint.View = WithRun(Fixture.Initial()); await session.RefreshAsync(); break;
            case "dispose": await session.DisposeAsync(); break;
        }
        late.SetResult(Ack(cause == "foreign" ? Fixture.Initial() : basis, cause == "wrong-mode" ? "read" : "off"));
        await Refused(request);
        Check(session.Current!.Profile!.Policy!.Mcp == "write" && endpoint.Calls.Count == 1 && endpoint.Attachments == 1, cause);
    }

    public static async Task Main()
    {
        await BusyAndPending();
        await RejectedShapesAndTargets();
        await ConcurrentRevocation();
        await FullStopOvertakesScriptOnly();
        await ConcurrentChannelStops();
        await CancelApprovals(true);
        await CancelApprovals(false);
        await FreshApprovalAfterExit(true);
        await FreshApprovalAfterExit(false);
        await ReplacedStopTarget(true);
        await ReplacedStopTarget(false);
        foreach (string cause in new[] { "disconnect", "epoch", "dispose", "foreign", "wrong-mode" }) await LateReply(cause);
        Console.WriteLine("A18 session checks passed");
    }
}
