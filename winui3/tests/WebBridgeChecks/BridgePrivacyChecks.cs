using System.Text.Json;
using Yomori.Contracts;
using Yomori.Lan;
using Yomori.WebBridge;

internal static class BridgePrivacyChecks
{
    private const string Private = "private-fixture-marker";
    private static bool IsPublic(object response) => !JsonSerializer.Serialize(response).Contains(Private, StringComparison.Ordinal);

    internal static async Task RunAsync(Action<bool, string> check, Snapshot snapshot, DeviceGrant grant)
    {
        var at = snapshot.Active!.Started;
        var mixed = snapshot.Active with
        {
            State = "failed", ExitCode = 91, Reason = Private, Finished = at.AddMinutes(4),
            Channels = [new("channel-a", Private, Private, Private, "completed", 0, Private, at.AddMinutes(1)),
                new("channel-b", null, null, null, "failed", 91, Private, at.AddMinutes(4))]
        };
        var legacy = mixed with { Channel = "channel-a", Channels = null, State = Private };
        var source = snapshot with
        {
            Warning = Private, Unread = 37, Active = mixed, Latest = legacy,
            Profile = snapshot.Profile! with { Channels = [new("channel-a", Private, true, Private, "fixture.invalid", Private)] },
            Agents = [new("channel-a", true, Private, Private, Private), new("agent-only", true, "ready", Private, Private),
                new(Private, true, "ready")]
        };
        var projected = WebProjection.Snapshot(source, grant, at);
        check(IsPublic(projected) && projected is { Warning: null, Unread: 0, Channels: [{ Id: "channel-a", Readiness: "unknown" }] },
            "snapshot exposed desktop diagnostics, account fallback or agent-only metadata");
        check(projected.Active is { State: "unknown", Finished: null, ExitCode: null, Reason: null,
            Channels: [{ Channel: "channel-a", State: "completed", ExitCode: 0, Reason: null }] },
            "partial access exposed a hidden channel's aggregate result or dropped the visible result");
        check(projected.Latest is { State: "unknown", Reason: null, Channels: [{ State: "unknown", Reason: null }] },
            "legacy single-channel run leaked raw state or reason");
        var full = WebProjection.History([mixed], grant with { Channels = ["channel-a", "channel-b"] });
        check(IsPublic(full) && full is [{ State: "failed", ExitCode: 91, Finished: not null, Channels.Length: 2 }],
            "full grant lost the structured batch result or retained raw reasons");
        var visible = WebProjection.History([mixed], grant);
        check(IsPublic(visible) && visible is [{ State: "unknown", ExitCode: null, Finished: null }], "history leaked aggregate result");

        WebChannel[] Channels(params string[] ids) => WebProjection.Snapshot(source, grant with { Channels = ids }, at).Channels;
        check(Channels().Length == 0 && Channels("absent").Length == 0, "an empty or stale grant synthesized channels");
        check(Channels("") is [{ Id: "", Name: "本机" }], "explicit local queue was not represented");
        check(Channels("agent-only") is [{ Id: "agent-only", Online: true, Readiness: "ready" }], "agent-only channel was dropped");
        var combined = Channels("agent-only", "channel-a", "", "agent-only");
        check(IsPublic(combined) && combined is [{ Id: "" }, { Id: "channel-a" }, { Id: "agent-only" }],
            "channel summaries are duplicated, out of order or leaking private agent fields");

        var id = Guid.NewGuid();
        var reply = new Reply(id, snapshot.Position, Run: mixed, ObjectId: mixed.Batch, More: true,
            Changes: [new(7, Private, Private), new(8, Private, Private)],
            Lines: [new("channel-a", Private, Private, Private, Private)],
            Activity: [new("channel-a", 1, "Task A", "started", at, 50, 0, Private),
                new("channel-b", 2, Private, "failed", at, 60, 91, Private),
                new("agent-only", 3, Private, "started", at, null, null, null)]);
        BridgeResponse Project(string method, Reply data) => HostReadBridge.ProjectReply(
            new(id, method, Batch: mixed.Batch), grant with { Channels = ["channel-a", "agent-only"] }, data);
        var activity = Project("activity", reply);
        check(IsPublic(activity) && activity is { More: true, Lines: null, Activity: [{ Channel: "channel-a", Name: "Task A",
            State: "started", DurationMs: 50, ExitCode: 0 }] }, "events did not match both grant and batch membership");
        check(Project("activity", reply with { Activity = [reply.Activity![0] with { State = Private }] }).Activity
            is [{ State: "unknown" }], "unexpected activity state was sent as raw text");
        foreach (var mismatch in new[] { reply with { Run = null }, reply with { ObjectId = "other" },
            reply with { Run = mixed with { Batch = "other" } }, reply with { Run = mixed with { Channels = [mixed.Channels![1]] } },
            reply with { Error = new("unknown", Private, Private, Private) } })
            check(Project("activity", mismatch) is { Status: "ok", Activity.Length: 0, More: false },
                "missing, mismatched or hidden batch exposed activity or pagination");
        var changed = Project("changes", reply);
        check(IsPublic(changed) && changed is { More: false, Changes: [{ Sequence: 0, Kind: "refresh", Id: null }] },
            "changes exposed Host event details, count or cursor");
        check(Project("changes", reply with { Changes = [] }).Changes is [], "empty changes triggered a refresh");
        foreach (var code in new[] { "resync", "storage" })
        {
            var failure = Project("changes", reply with { Error = new(code, Private, Private, Private) });
            check(IsPublic(failure) && failure.Changes == null && failure.Status == (code == "resync" ? "resync" : "error"),
                "Host error details were forwarded or resync was lost");
        }

        using var host = new HostReadBridge(grant.Workspace, AppContext.BaseDirectory);
        // No Host exists. A disabled endpoint must return locally, even with a cancelled transport.
        var logs = await host.ReadAsync(new(id, "logs", Batch: mixed.Batch, Offset: 50), grant, new CancellationToken(true));
        check(logs is { Status: "ok", Lines.Length: 0, More: false }, "script logs were fetched or returned");
        var empty = grant with { Channels = [] };
        check(await host.ReadAsync(new(id, "activity", Batch: mixed.Batch), empty, new CancellationToken(true))
            is { Status: "ok", Activity.Length: 0, More: false }, "empty scope exposed activity pagination");
        check(await host.ReadAsync(new(id, "history"), empty, new CancellationToken(true))
            is { Status: "ok", History.Length: 0, More: false }, "empty scope exposed history pagination");
        await CheckSessionsAsync(check, grant.Workspace);
    }

    private static async Task CheckSessionsAsync(Action<bool, string> check, Guid workspace)
    {
        var clock = new TestClock();
        using var sessions = new PairingSessionStore(workspace, clock);
        var options = new LanEndpointOptions(workspace, Guid.NewGuid(), "fixture", Guid.NewGuid(), "192.0.2.1", 24, 443, "fixture");
        PairingTicket Pair() => sessions.Exchange(sessions.IssueCode().Code!, "fixture")!;
        Guid PendingId() => sessions.State().Devices.Single(d => d.Confirmation != null).DeviceId;
        static Task<BridgeResponse> NoRead(BridgeRequest request, DeviceGrant grant, CancellationToken ct) =>
            throw new InvalidOperationException("unexpected Host read");
        Task<BridgeResponse> Dispatch(string method, string? token) => BridgeServer.DispatchSessionAsync(
            new(Guid.NewGuid(), method, token), sessions, options, NoRead, default);
        var approved = Pair();
        check(sessions.Approve(PendingId(), ["channel-a"]), "fixture approval failed");
        var pending = Pair();
        var pendingId = PendingId();
        check((await Dispatch("snapshot", pending.Token)).Status == "unauthorized", "pending device could read the workspace");
        check((await Dispatch("logout", pending.Token)).Status == "ok" && !sessions.IsPending(pending.Token) &&
            !sessions.Approve(pendingId, ["channel-a"]) && sessions.State().Devices.Length == 1,
            "pending logout did not remove desktop approval or allowed later approval");
        check((await Dispatch("logout", pending.Token)).Status == "unauthorized" &&
            (await Dispatch("logout", null)).Status == "unauthorized" && sessions.Authorize(approved.Token) != null,
            "invalid logout affected another device");
        var expired = Pair();
        clock.Now = expired.ExpiresAt;
        check((await Dispatch("logout", expired.Token)).Status == "unauthorized" && !sessions.IsPending(expired.Token),
            "expired ticket was accepted");
        var request = new BridgeRequest(Guid.NewGuid(), "history", approved.Token);
        var current = await BridgeServer.DispatchSessionAsync(request, sessions, options,
            (r, g, ct) => Task.FromResult(new BridgeResponse(r.Id, "ok", History: [])), default);
        check(current is { Status: "ok", Grant.Channels: ["channel-a"] }, "read response lost its current device scope");
        var revoked = await BridgeServer.DispatchSessionAsync(request, sessions, options, async (r, g, ct) =>
        {
            check((await Dispatch("logout", approved.Token)).Status == "ok" && g.Revoked.IsCancellationRequested,
                "approved logout did not revoke its original grant");
            return new(r.Id, "ok", History: []);
        }, default);
        check(revoked is { Status: "unauthorized", Grant: null, History: null } && sessions.State().Devices.Length == 0,
            "a read completed after revocation returned stale data");
    }

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
