using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Yomori.Contracts;
using Yomori.Lan;
using Yomori.Transport;

internal static class TaskAccessChecks
{
    private static WebTaskAccess Example(LanEndpointOptions options, Guid id, DateTimeOffset expires) =>
        new(WebTaskAccess.CurrentVersion, options.Workspace, id, options.Epoch, Guid.NewGuid(), expires,
            [new("slot", "a", true, true, false), new("slot", "", false, false, true)],
            [new("daily", "slot", "a", ["one", "two"], true, true, true)]);

    public static async Task RunAsync(LanEndpointOptions options, LanNetwork network, Action<bool, string> check)
    {
        check(!new LanControlPipe.Start(LocalPipe.Build, options).AllowWebTasks, "tasks-off-by-default");
        using (var startFrame = new MemoryStream())
        {
            var start = new LanControlPipe.Start(LocalPipe.Build, options, AllowWebTasks: true);
            await LocalPipe.WriteAsync(startFrame, start, default);
            startFrame.Position = 0;
            check(await LocalPipe.ReadAsync<LanControlPipe.Start>(startFrame, default) == start,
                "explicit-task-choice-on-verified-start-frame");
        }
        check(typeof(IPairingSessionStore).GetMethods().Select(m => m.Name).Order().SequenceEqual(
            new[] { "Authorize", "Exchange", "IsPending", "Logout" }), "no-task-management-on-web-session-interface");
        var clock = new TestClock();
        using var store = new PairingSessionStore(options.Workspace, options.Epoch, clock);
        var ticket = store.Exchange(store.IssueCode().Code!, "sample")!;
        var id = store.State().Devices.Single().DeviceId;
        var access = Example(options, id, clock.GetUtcNow().AddMinutes(10));
        bool Grant(WebTaskAccess proposal) => store.GrantTasks(id, proposal.ToUtf8());
        check(!Grant(access), "unapproved-device-has-no-task-rights");
        check(store.Approve(id, ["a", ""]), "visible-local-and-remote");
        var device = store.Authorize(ticket.Token)!;
        check(store.AuthorizeTasks(device) == null && store.State().Devices.Single().TaskGrantId == null,
            "pairing-alone-remains-read-only");
        check(!Grant(access with { Epoch = Guid.NewGuid() }) && !Grant(access with { Workspace = Guid.NewGuid() }) &&
            !Grant(access with { DeviceId = Guid.NewGuid() }), "mismatched-approval-identity");
        check(!Grant(access with { ExpiresAt = clock.GetUtcNow() }) &&
            !Grant(access with { ExpiresAt = device.ExpiresAt.AddTicks(1) }), "expiry-bound-to-session");
        check(!Grant(access with { Control = [.. access.Control, new("slot", "b", true, true, true)] }) &&
            !Grant(access with { Arrangement = [access.Arrangement[0] with { Channel = "A" }] }), "no-partial-or-case-fallback");
        var json = Encoding.UTF8.GetString(access.ToUtf8());
        check(!store.GrantTasks(id, Encoding.UTF8.GetBytes(json.Replace("\"channel\":\"\"", "\"channel\":null"))) &&
            !store.GrantTasks(id, Encoding.UTF8.GetBytes(json.Insert(1, "\"version\":1,"))) &&
            !store.GrantTasks(id, new byte[LanControlPipe.MaxTaskAccessBytes + 1]), "strict-approval-bytes");
        check(Grant(access), "grant-control-and-arrangement");
        var first = store.AuthorizeTasks(device)!.Value;
        check(first.Revoked.CanBeCanceled && !first.Revoked.IsCancellationRequested && first.Revoked != device.Revoked &&
            first.Access.GrantId == store.State().Devices.Single().TaskGrantId && first.Access.GrantId != access.GrantId,
            "separate-trusted-task-lifetime");
        check(store.AuthorizeTasks(device with { Workspace = Guid.NewGuid() }) == null &&
            store.AuthorizeTasks(device with { DeviceId = Guid.NewGuid() }) == null &&
            store.AuthorizeTasks(device with { Channels = ["a", "", "b"] }) == null &&
            store.AuthorizeTasks(device with { Revoked = default }) == null &&
            store.AuthorizeTasks(device with { ExpiresAt = device.ExpiresAt.AddTicks(-1) }) == null,
            "recheck-live-pairing-snapshot");
        var policy = new WebTaskAccessPolicy(options.Workspace, id, options.Epoch, device.ExpiresAt,
            [.. device.Channels], device.Revoked, first.Access, first.Revoked, clock);
        var grant = first.Access.GrantId;
        check(policy.CanControl(grant, WebTaskControlAction.Start, "slot", ["a"]) &&
            !policy.CanControl(grant, WebTaskControlAction.Start, "slot", ["a", ""]) &&
            policy.CanControl(grant, WebTaskControlAction.Stop, "slot", [""]) &&
            !policy.CanControl(grant, WebTaskControlAction.Stop, "slot", ["a"]) &&
            !policy.CanControl(grant, WebTaskControlAction.Stop, "slot", ["", "a"]), "explicit-local-is-a-single-queue");
        check(policy.CanEdit(grant, WebTaskEditAction.UndoMove, "daily", "slot", "a", ["one", "two"]) &&
            !policy.CanEdit(grant, WebTaskEditAction.Move, "daily", "slot", "a", ["one", "other"]) &&
            !policy.CanEdit(grant, WebTaskEditAction.Toggle, "week-0", "slot", "a", ["one"]), "edit-only-listed-existing-range");
        check(!Grant(access with { Control = [new("slot", "b", true, true, false)] }) &&
            !first.Revoked.IsCancellationRequested, "bad-replacement-does-not-apply");
        check(Grant(access with { Control = [], Arrangement = [access.Arrangement[0] with { TaskIds = ["one"], Move = false }] }) &&
            first.Revoked.IsCancellationRequested && !policy.CanControl(grant, WebTaskControlAction.Start, "slot", ["a"]) &&
            policy.CanRead("a"), "narrowing-cancels-old-task-actions-only");
        var second = store.AuthorizeTasks(device)!.Value;
        check(second.Access.GrantId != grant && second.Access.Control.IsEmpty && second.Access.Arrangement[0].TaskIds.Length == 1,
            "narrowed-grant-gets-new-generation");
        check(store.ReadAudit()[^2] is { Result: PairingAuditResult.TasksRevoked, ChannelCount: 2 } &&
            store.ReadAudit()[^1] is { Result: PairingAuditResult.TasksGranted, ChannelCount: 1 }, "audit-actual-channel-counts");
        check(store.RevokeTasks(id) && second.Revoked.IsCancellationRequested && !device.Revoked.IsCancellationRequested &&
            store.AuthorizeTasks(device) == null && store.Authorize(ticket.Token) != null, "revoke-just-tasks");
        check(Grant(access with { Arrangement = [] }), "control-only");
        var third = store.AuthorizeTasks(device)!.Value;
        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(1));
        check(store.AuthorizeTasks(device) != null, "before-task-deadline");
        clock.Advance(TimeSpan.FromTicks(1));
        check(store.AuthorizeTasks(device) == null && third.Revoked.IsCancellationRequested &&
            store.State().Devices.Single().TaskGrantId == null && !device.Revoked.IsCancellationRequested &&
            store.ReadAudit()[^1].Result == PairingAuditResult.TasksExpired, "task-deadline-preserves-read");
        check(Grant(access with { ExpiresAt = device.ExpiresAt }), "same-session-deadline");
        var final = store.AuthorizeTasks(device)!.Value;
        clock.Advance(device.ExpiresAt - clock.GetUtcNow());
        check(store.AuthorizeTasks(device) == null && final.Revoked.IsCancellationRequested && device.Revoked.IsCancellationRequested,
            "pairing-deadline-unbinds-all");
        foreach (string[] channels in new string[][] { [], ["a"], ["A", "a", ""], ["local", "a", ""] })
        {
            var pending = store.Exchange(store.IssueCode().Code!, "sample")!;
            var key = store.State().Devices.Single(d => d.Confirmation != null).DeviceId;
            var proposal = Example(options, key, clock.GetUtcNow().AddMinutes(5));
            check(store.Approve(key, channels) && !store.GrantTasks(key, proposal.ToUtf8()) &&
                store.Authorize(pending.Token) != null, "read-only-legacy-scope-cannot-imply-task-access");
        }
        await PipeAsync(options, network, check, enabled: false);
        await PipeAsync(options, network, check, enabled: true);
    }

    private static async Task PipeAsync(LanEndpointOptions options, LanNetwork network, Action<bool, string> check, bool enabled)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        var name = "Yomori.Lan.TaskChecks." + Guid.NewGuid().ToString("N");
        using var desktop = LocalPipe.Listen(name);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(desktop.WaitForConnectionAsync(ct), client.ConnectAsync(ct));
        await using var control = new LanControl(client, Process.GetCurrentProcess(), options, () => [network], enabled);
        await Task.WhenAll(control.ReadyAsync(null, ct), LocalPipe.ReadAsync<LanControlPipe.Ready>(desktop, ct));
        async Task<LanControlPipe.Response> Send(LanControlPipe.Request request)
        {
            await LocalPipe.WriteAsync(desktop, request, ct);
            return await LocalPipe.ReadAsync<LanControlPipe.Response>(desktop, ct);
        }
        async Task<bool> HoldCallback(CancellationToken revoked, DeviceGrant affected, Func<Task<bool>> change, string scenario)
        {
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var callback = revoked.Register(() =>
            {
                entered.TrySetResult();
                release.Wait(ct);
            });
            var result = change();
            try
            {
                await entered.Task.WaitAsync(ct);
                var query = Task.Run(() => control.AuthorizeTasks(affected), ct);
                check(await query.WaitAsync(ct) == null && revoked.IsCancellationRequested,
                    scenario + "-no-access-or-lock-held-during-notification");
                // Give the pipe reader an opportunity to receive an incorrect early reply.
                check(await Task.WhenAny(result, Task.Delay(100, ct)) != result, scenario + "-no-early-success");
            }
            finally { release.Set(); }
            return await result.WaitAsync(ct);
        }
        async Task<(DeviceGrant Device, string Token)> Pair(string[] channels)
        {
            var ticket = control.Sessions.Exchange((await Send(new("issue"))).State.Code!, "sample")!;
            var id = (await Send(new("status"))).State.Devices.Single(d => d.Confirmation != null).DeviceId;
            check((await Send(new("approve", id, channels))).Accepted, "desktop-read-approval");
            return (control.Sessions.Authorize(ticket.Token)!, ticket.Token);
        }
        var (device, token) = await Pair(["a", ""]);
        var id = device.DeviceId;
        var access = Example(options, id, DateTimeOffset.UtcNow.AddMinutes(5));
        var grant = new LanControlPipe.Request("grant-tasks", id, TaskAccess: access.ToUtf8());
        check(!(await Send(grant with { Channels = ["a"] })).Accepted && !(await Send(grant with { Method = "approve" })).Accepted &&
            !(await Send(grant with { TaskAccess = null })).Accepted, "reject-mixed-management-frames");
        var result = await Send(grant);
        if (!enabled)
        {
            check(!result.Accepted && control.AuthorizeTasks(device) == null && control.Sessions.Authorize(token) != null,
                "desktop-switch-required-even-with-valid-approval");
            return;
        }
        var first = control.AuthorizeTasks(device)!.Value;
        check(result.Accepted && result.State.Devices.Single().TaskGrantId == first.Access.GrantId &&
            !JsonSerializer.Serialize(result.State).Contains("TaskIds"), "management-status-has-no-task-payload");
        check(await HoldCallback(first.Revoked, device, async () => (await Send(grant)).Accepted, "replace") &&
            first.Revoked.IsCancellationRequested &&
            control.AuthorizeTasks(device)!.Value.Access.GrantId != first.Access.GrantId, "identical-grant-still-rotates");
        var renewed = control.AuthorizeTasks(device)!.Value;
        var (other, _) = await Pair(["a"]);
        check(!(await Send(grant with { DeviceId = other.DeviceId })).Accepted &&
            !(await Send(grant with { DeviceId = other.DeviceId, TaskAccess = (access with { DeviceId = other.DeviceId }).ToUtf8() })).Accepted &&
            control.AuthorizeTasks(other) == null, "other-device-has-no-local-rights");
        var otherGrant = grant with { DeviceId = other.DeviceId,
            TaskAccess = (access with { DeviceId = other.DeviceId, Control = [] }).ToUtf8() };
        check((await Send(otherGrant)).Accepted && await HoldCallback(renewed.Revoked, device,
            async () => (await Send(new("revoke-tasks", id))).Accepted, "tasks-only") &&
            renewed.Revoked.IsCancellationRequested && !device.Revoked.IsCancellationRequested &&
            control.AuthorizeTasks(other) != null, "task-revoke-is-device-local");
        var otherLease = control.AuthorizeTasks(other)!.Value;
        check(await HoldCallback(otherLease.Revoked, other,
            async () => (await Send(new("revoke", other.DeviceId))).Accepted, "unpair") && otherLease.Revoked.IsCancellationRequested &&
            other.Revoked.IsCancellationRequested && control.AuthorizeTasks(other) == null, "unpair-cancels-both");
        var shortGrant = grant with { TaskAccess = (access with { ExpiresAt = DateTimeOffset.UtcNow.AddMilliseconds(650) }).ToUtf8() };
        check((await Send(shortGrant)).Accepted, "short-lived-grant");
        var shortLease = control.AuthorizeTasks(device)!.Value;
        var notification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = shortLease.Revoked.Register(() => notification.TrySetResult());
        await notification.Task.WaitAsync(ct);
        check(control.AuthorizeTasks(device) == null && !device.Revoked.IsCancellationRequested, "autonomous-expiry-without-polling");
        check((await Send(grant)).Accepted, "grant-again");
        var current = control.AuthorizeTasks(device)!.Value;
        check(await HoldCallback(current.Revoked, device, () => Task.Run(() => control.Sessions.Logout(token), ct), "logout") &&
            current.Revoked.IsCancellationRequested && device.Revoked.IsCancellationRequested &&
            control.AuthorizeTasks(device) == null, "logout-notifies-both");
        var (last, _) = await Pair(["a", ""]);
        check((await Send(grant with { DeviceId = last.DeviceId,
            TaskAccess = (access with { DeviceId = last.DeviceId }).ToUtf8() })).Accepted, "grant-before-disconnect");
        var lastLease = control.AuthorizeTasks(last)!.Value;
        desktop.Dispose();
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var shutdown = control.Stopping.Register(() => disconnected.TrySetResult());
        await disconnected.Task.WaitAsync(ct);
        check(lastLease.Revoked.IsCancellationRequested && last.Revoked.IsCancellationRequested &&
            control.AuthorizeTasks(last) == null, "pipe-loss-drops-task-and-pairing");
    }
}
