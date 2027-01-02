using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Yomori.Lan;
using Yomori.Transport;
using static Yomori.Lan.PairingAuditResult;

internal static class PairingAuditChecks
{
    private const string DeviceName = "fixture-private-device";
    private const string Channel = @"C:\fixture-private-account\channel";

    internal static async Task RunAsync(LanEndpointOptions options, LanNetwork network, Action<bool, string> check)
    {
        var clock = new TestClock();
        using var store = new PairingSessionStore(options.Workspace, clock);
        var foreign = Guid.NewGuid();
        check(!store.Approve(foreign, [Channel]) && !store.Revoke(foreign) && !store.Logout(new string('x', 64)),
            "unknown-device-refused");
        var code = store.IssueCode().Code!;
        check(store.Exchange(code, DeviceName + "\n") == null, "invalid-device-name");
        for (int i = 0; i < 5; i++) store.Exchange("xxxxxx", DeviceName);
        var refused = store.ReadAudit();
        check(refused.All(e => e.DeviceId == null && e.ChannelCount == 0) && refused[^1].Result == CodeLocked &&
            refused.Count(e => e.Result == ExchangeDenied) == 5, "refusal-never-echoes-device-or-input");
        store.IssueCode();
        clock.Advance(TimeSpan.FromMinutes(2));
        check(store.ReadAudit()[^1].Result == CodeExpired, "audit-observes-code-expiry");

        (Guid Id, PairingTicket Ticket) Pair()
        {
            var ticket = store.Exchange(store.IssueCode().Code!, DeviceName)!;
            return (store.State().Devices.Single(d => d.Confirmation != null).DeviceId, ticket);
        }
        var denied = Pair();
        check(store.Revoke(denied.Id) && store.ReadAudit()[^1] is { Result: Rejected, ChannelCount: 0 },
            "desktop-rejection-distinct-from-revocation");
        var expired = Pair();
        clock.Advance(TimeSpan.FromMinutes(2));
        check(!store.Revoke(expired.Id) && store.ReadAudit()[^2].Result == PendingExpired &&
            store.ReadAudit()[^1].Result == RevokeDenied, "pending-expiry-before-revoke");
        var prior = Pair();
        var approved = Pair();
        check(store.ReadAudit().Any(e => e.DeviceId == prior.Id && e.Result == Superseded), "refresh-invalidates-pending");
        check(store.Approve(approved.Id, [Channel, Channel, ""]) && store.Revoke(approved.Id), "scoped-revoke");
        var lifecycle = store.ReadAudit().Where(e => e.DeviceId == approved.Id).ToArray();
        check(lifecycle is [{ Result: Pending, ChannelCount: 0 }, { Result: Approved, ChannelCount: 2 },
            { Result: Revoked, ChannelCount: 2 }], "random-device-correlates-deduplicated-scope");
        var logout = Pair();
        check(store.Approve(logout.Id, []) && store.Logout(logout.Ticket.Token) &&
            store.ReadAudit()[^1] is { Result: LoggedOut, ChannelCount: 0 }, "status-only-logout");
        var stale = Pair();
        store.Approve(stale.Id, [Channel]);
        clock.Advance(TimeSpan.FromHours(8));
        check(!store.Logout(stale.Ticket.Token) && store.ReadAudit()[^2] is { Result: SessionExpired, ChannelCount: 1 }
            && store.ReadAudit()[^1].Result == LogoutDenied, "session-expiration-before-logout");
        var pending = Pair();
        var entries = store.ReadAudit();
        for (int i = 0; i < 300; i++)
        {
            store.State();
            store.Authorize(pending.Ticket.Token);
            store.IsPending(pending.Ticket.Token);
        }
        check(store.ReadAudit().SequenceEqual(entries), "polls-do-not-evict-audit");
        check(entries.All(e => e.OperationId != Guid.Empty && Enum.IsDefined(e.Result)) &&
            entries.Select(e => e.OperationId).Distinct().Count() == entries.Length && entries[^1].Time == clock.GetUtcNow(),
            "unique-local-operation-and-clock");
        var data = JsonSerializer.Serialize(entries);
        using var parsed = JsonDocument.Parse(data);
        check(parsed.RootElement.EnumerateArray().All(item => item.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(
            new[] { "ChannelCount", "DeviceId", "OperationId", "Result", "Time" })) &&
            !new[] { DeviceName, "fixture-private-account", pending.Ticket.Token, foreign.ToString(), options.Address,
                options.Workspace.ToString(), "xxxxxx" }.Any(data.Contains), "audit-field-allowlist");
        check(typeof(IPairingSessionStore).GetMethod("ReadAudit") == null, "no-audit-on-web-interface");
        entries[^1] = default;
        check(store.ReadAudit()[^1].DeviceId == pending.Id, "snapshot-is-a-copy");
        store.Dispose();
        check(store.ReadAudit()[^1].Result == Stopped, "stopping-invalidates-device");

        using var full = new PairingSessionStore(options.Workspace, clock);
        for (int i = 0; i < 16; i++)
        {
            full.Exchange(full.IssueCode().Code!, DeviceName);
            full.Approve(full.State().Devices.Single(d => d.Confirmation != null).DeviceId, [Channel]);
        }
        try { full.IssueCode(); }
        catch (InvalidOperationException) { }
        check(full.ReadAudit()[^1].Result == IssueDenied, "capacity-error-is-only-a-result-code");
        var old = full.ReadAudit()[^1];
        Parallel.For(0, 255, _ => full.Exchange("xxxxxx", DeviceName));
        check(full.ReadAudit().Length == 256 && full.ReadAudit()[0] == old, "bounded-queue-retains-newest-256");
        full.Logout(null);
        check(full.ReadAudit() is { Length: 256 } kept && !kept.Contains(old) && kept[^1].Result == LogoutDenied,
            "bounded-queue-drops-oldest");
        await CheckLocalPipeAsync(options, network, check);
    }

    private static async Task CheckLocalPipeAsync(LanEndpointOptions options, LanNetwork network, Action<bool, string> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        var name = "Yomori.Lan.AuditChecks." + Guid.NewGuid().ToString("N");
        using var desktop = LocalPipe.Listen(name);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(desktop.WaitForConnectionAsync(ct), client.ConnectAsync(ct));
        await using var control = new LanControl(client, Process.GetCurrentProcess(), options, () => [network]);
        await Task.WhenAll(control.ReadyAsync(null, ct), LocalPipe.ReadAsync<LanControlPipe.Ready>(desktop, ct));
        await LocalPipe.WriteAsync(desktop, new LanControlPipe.Request("issue"), ct);
        var issued = await LocalPipe.ReadAsync<LanControlPipe.Response>(desktop, ct);
        control.Sessions.Exchange(issued.State.Code!, DeviceName);
        await LocalPipe.WriteAsync(desktop, new LanControlPipe.Request("audit"), ct);
        var audit = await LocalPipe.ReadAsync<LanControlPipe.AuditResponse>(desktop, ct);
        check(audit.Entries is [{ Result: CodeIssued }, { Result: Pending }] &&
            !JsonSerializer.Serialize(audit).Contains(DeviceName), "separate-desktop-audit-frame");
        await LocalPipe.WriteAsync(desktop, new LanControlPipe.Request("status"), ct);
        var status = await LocalPipe.ReadAsync<LanControlPipe.Response>(desktop, ct);
        check(status.State.Devices.Single().DeviceId == audit.Entries[1].DeviceId &&
            !JsonSerializer.Serialize(status).Contains("OperationId"), "status-omits-audit");
        var id = status.State.Devices.Single().DeviceId;
        await LocalPipe.WriteAsync(desktop, new LanControlPipe.Request("approve", id), ct);
        check(!(await LocalPipe.ReadAsync<LanControlPipe.Response>(desktop, ct)).Accepted, "missing-scope-refused");
        await LocalPipe.WriteAsync(desktop, new LanControlPipe.Request("audit"), ct);
        var denial = (await LocalPipe.ReadAsync<LanControlPipe.AuditResponse>(desktop, ct)).Entries[^1];
        check(denial is { Result: ApprovalDenied, ChannelCount: 0 } && denial.DeviceId == id, "missing-scope-recorded");
        await LocalPipe.WriteAsync(desktop, new LanControlPipe.Request("audit", Guid.NewGuid(), [Channel]), ct);
        check(!(await LocalPipe.ReadAsync<LanControlPipe.Response>(desktop, ct)).Accepted, "reject-extended-audit-command");
    }
}
