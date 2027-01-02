using System.Net;
using System.Text;
using System.Text.Json;
using Yomori.Contracts;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.Web;
using Yomori.WebBridge;
using static System.Net.HttpStatusCode;
using static WebApiChecks.TaskHostFixture;

namespace WebApiChecks;

internal static class TaskRouteChecks
{
    internal static async Task RunAsync(HttpClient client, BridgeClient bridge, Guid device, Action<bool, string> check)
    {
        var host = bridge.TaskHost;
        var sessions = bridge.Sessions;
        var epoch = bridge.Snapshot.Position.Epoch;
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var access = new WebTaskAccess(WebTaskAccess.CurrentVersion, FixtureEndpoint.Options.Workspace, device,
            epoch, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(5), [new(Slot, Channel, true, true, true)],
            [new("daily", Slot, Channel, ["t1", "t2"], true, true, true)]);
        bool Grant() => sessions.GrantTasks(device, access.ToUtf8());
        var generation = Guid.NewGuid();
        var stop = $"runs/{host.Batch}/channels/id-{Channel}/stop";
        object Launch(string? channel = Channel) => new { generation, intent = Guid.NewGuid(), epoch,
            todayKey = Day, revision = 7, profileVersion = Profile, slot = Slot, channel };
        object Confirm(WebConfirmation t) => new { t.Generation, t.Intent, epoch, t.Confirmation };
        object Toggle(string taskId = "t1") => new { generation, intent = Guid.NewGuid(), epoch, todayKey = Day,
            revision = 7, profileVersion = Profile, scope = "daily", slot = Slot, channel = Channel,
            action = "toggle", taskId, index = 0, enabled = false };
        object Undo(Guid original) => new { generation, intent = Guid.NewGuid(), epoch, todayKey = Day, revision = 8,
            profileVersion = Profile, scope = "daily", slot = Slot, channel = Channel, action = "undo", original };

        async Task<string> Send(string path, object? body = null, HttpStatusCode status = OK,
            bool csrf = true, bool crossOrigin = false)
        {
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
            if (body != null) request.Content = body is string raw ? new StringContent(raw, Encoding.UTF8, "application/json") :
                JsonContent.Create(body);
            if (csrf && body != null) request.Headers.Add("X-Yomori-CSRF", "1");
            if (crossOrigin) request.Headers.Add("Origin", "https://invalid.example");
            using var result = await client.SendAsync(request);
            var json = await result.Content.ReadAsStringAsync();
            check(result.StatusCode == status && result.Headers.CacheControl?.NoStore == true &&
                !json.Contains("private", StringComparison.Ordinal) && !json.Contains("digest", StringComparison.OrdinalIgnoreCase) &&
                !json.Contains("grantId", StringComparison.OrdinalIgnoreCase) && !json.Contains("deviceId", StringComparison.OrdinalIgnoreCase),
                $"task route {path.Split('/')[0]} expected {(int)status} got {(int)result.StatusCode}, check redaction and no-store");
            return json;
        }
        async Task<T> Read<T>(string path, object? body = null) => JsonSerializer.Deserialize<T>(await Send(path, body), options)!;
        async Task<WebPermissions> Rights() => await Read<WebPermissions>("permissions");

        check(await Rights() is { Generation: null, Control.Length: 0, Arrangement.Length: 0 }, "paired device defaults to read-only");
        await Send("preflight", Launch(), Forbidden);
        await Send("starts", new { generation, intent = Guid.NewGuid(), epoch, confirmation = Guid.NewGuid() }, Forbidden);
        await Send("arrangement", Toggle(), Forbidden);
        await Send(stop + "/preflight", new { generation, intent = Guid.NewGuid(), epoch }, Forbidden);
        check(host.Probes == 0 && host.Starts + host.Stops + host.Edits == 0, "read-only requests reached the task host");
        check(Grant(), "trusted desktop grant refused");
        check(await Rights() is { Generation: null, Control.Length: 0 }, "missing Host opt-in exposed task rights");
        await Send("preflight", Launch(), Forbidden);
        host.Enabled = true;
        var rights = await Rights();
        check(rights is { Generation: not null, Control: [{ Channel: Channel, Start: true, Stop: true }],
            Arrangement: [{ Entries: [{ Index: 0, Enabled: true }, { Index: 3, Enabled: false }] }],
            Revision: 7, ProfileVersion: Profile, TodayKey: Day }, "approval projection, entry indexes or profile binding changed");
        generation = rights.Generation!.Value;
        await Send("preflight", Launch(), Forbidden, csrf: false);
        await Send("preflight", Launch(), Forbidden, crossOrigin: true);
        await Send("preflight", new { generation, intent = Guid.NewGuid(), epoch, slot = Slot, todayKey = Day,
            profileVersion = Profile, revision = 7 }, BadRequest); // Missing channel must not become whole slot.
        await Send("preflight", new { channel = Channel, access = new { start = true } }, BadRequest);
        await Send("preflight", new { channel = Channel, command = "start" }, BadRequest);
        await Send("preflight", "{\"channel\":null,\"channel\":\"\"}", BadRequest);
        await Send("starts", new { generation, intent = Guid.NewGuid(), epoch = Guid.NewGuid(), confirmation = Guid.NewGuid() }, Conflict);
        await Send("preflight", Launch("channel-b"), Forbidden);
        await Send("preflight", Launch(""), Forbidden);
        host.IncludeHidden = true;
        await Send("preflight", Launch(null), Forbidden);
        host.IncludeHidden = false;
        var intent = Launch();
        var ticket = await Read<WebConfirmation>("preflight", intent);
        var again = await Read<WebConfirmation>("preflight", intent);
        check(ticket is { Channel: Channel, Slot: Slot, Batch: null, Queues: [{ Channel: Channel, Steps.Length: 2 }] } &&
            ticket.Operation == again.Operation && ticket.Confirmation == again.Confirmation, "preflight binding changed on duplicate");
        await Send(stop, Confirm(ticket), Forbidden);
        await Send("starts", new { ticket.Generation, ticket.Intent, epoch, confirmation = Guid.NewGuid() }, Forbidden);
        await Send("operations/" + ticket.Operation, status: Forbidden);
        check(host.Starts == 0 && host.Stops == 0, "incorrect confirmations ran a task");
        host.LoseStartReply = true;
        var submission = await Read<WebReceipt>("starts", Confirm(ticket));
        var duplicate = await Read<WebReceipt>("starts", Confirm(ticket));
        check(submission == duplicate && submission.Operation == ticket.Operation && submission.State == "unknown" && host.Starts == 1,
            "lost reply must never trigger replay or a false success");
        var running = await Read<WebReceipt>("operations/" + ticket.Operation);
        check(running.State == "running" && running.Batch == host.Batch && host.Starts == 1, "operation lookup failed to reconcile");
        await Send("operations/" + Guid.NewGuid(), status: Forbidden);
        var stopIntent = new { generation, intent = Guid.NewGuid(), epoch };
        await Send(stop.Replace("id-" + Channel, "id-"), stopIntent, BadRequest);
        await Send(stop.Replace("id-" + Channel, "local") + "/preflight", stopIntent, Forbidden);
        var halt = await Read<WebConfirmation>(stop + "/preflight", stopIntent);
        check(halt.Batch == host.Batch && halt.Channel == Channel, "stop confirmation changed target");
        await Send("starts", Confirm(halt), Forbidden);
        await Send(stop.Replace(host.Batch, Guid.NewGuid().ToString("N")), Confirm(halt), Forbidden);
        await Send(stop.Replace(Channel, "channel-b"), Confirm(halt), Forbidden);
        var stopping = await Read<WebReceipt>(stop, Confirm(halt));
        check(stopping.State == "stopRequested" && stopping == await Read<WebReceipt>(stop, Confirm(halt)) &&
            host.Stops == 1, "stop acknowledgement mistaken for completion or dispatched twice");
        check((await Read<WebReceipt>("operations/" + halt.Operation)).State == "stopped", "stop missed the original channel result");

        await Send("arrangement", Toggle("private-task"), Forbidden);
        await Send("arrangement", Undo(Guid.NewGuid()), Forbidden);
        var toggle = Toggle();
        var edit = await Read<WebReceipt>("arrangement", toggle);
        check(edit is { State: "applied", Revision: 8 } && edit == await Read<WebReceipt>("arrangement", toggle) &&
            host.Edits == 1 && host.LastEdit is { Action: "toggle-entry", Enabled: false }, "duplicate edit or invalid toggle mapping");
        await Send("arrangement", Undo(edit.Operation));
        check(host.Edits == 2 && host.LastEdit?.UndoOperation == edit.Operation, "undo lost originating operation");
        host.Conflict = true;
        await Send("arrangement", new { generation, intent = Guid.NewGuid(), epoch, todayKey = Day, revision = 7,
            profileVersion = Profile, scope = "daily", slot = Slot, channel = Channel, action = "move", taskId = "t1",
            index = 0, destination = 1 }, Conflict);
        check(host.LastEdit?.Action == "move-entry", "move mapping changed");
        host.Conflict = false;
        host.LoseEditReply = true;
        var lost = Toggle();
        var unknown = await Read<WebReceipt>("arrangement", lost);
        check(unknown.State == "unknown" && unknown == await Read<WebReceipt>("arrangement", lost) && host.Edits == 4,
            "lost edit response was retried");
        var old = await Read<WebConfirmation>("preflight", Launch(null));
        check(old.Channel == null && sessions.RevokeTasks(device), "task-only revocation failed");
        await Send("starts", Confirm(old), Forbidden);
        await Send("operations/" + ticket.Operation, status: Forbidden);
        check((await Rights()).Control.Length == 0 && Grant(), "task-only revocation removed the read session");
        var renewed = await Rights();
        check(renewed.Generation != generation, "replacement approval inherited old generation");
        await Send("starts", Confirm(old), Forbidden);
        await Send("arrangement", toggle, Forbidden);
        generation = renewed.Generation!.Value;
        await Send("arrangement", Undo(edit.Operation), Forbidden);
        var racing = await Read<WebConfirmation>("preflight", Launch());
        host.DuringCheck = () => sessions.RevokeTasks(device);
        await Send("starts", Confirm(racing), Forbidden);
        check(host.Starts == 1 && host.Edits == 4 && host.Stops == 1, "revoked task intent reached the Host");
        await CheckDeviceIsolationAsync(access, check);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task CheckDeviceIsolationAsync(WebTaskAccess template, Action<bool, string> check)
    {
        var clock = new Clock();
        using var sessions = new PairingSessionStore(template.Workspace, template.Epoch, clock);
        var host = new TaskHostFixture(template.Epoch) { Enabled = true };
        var dispatcher = new BridgeTaskDispatcher(FixtureEndpoint.Options, sessions, sessions.AuthorizeTasks,
            host, host, host.SnapshotAsync);
        string Pair()
        {
            var ticket = sessions.Exchange(sessions.IssueCode().Code!, "test-phone")!;
            var id = sessions.State().Devices.Single(d => d.Confirmation != null).DeviceId;
            check(sessions.Approve(id, [Channel]) && sessions.GrantTasks(id, (template with { DeviceId = id }).ToUtf8()),
                "test device authorization failed");
            return ticket.Token;
        }
        async Task<BridgeResponse> Dispatch(BridgeRequest request)
        {
            // Exercise both directions of the same strict length-prefixed serializer used across integrity levels.
            using var input = new MemoryStream();
            await LocalPipe.WriteAsync(input, request, default);
            input.Position = 0;
            var result = await dispatcher.DispatchAsync(await LocalPipe.ReadAsync<BridgeRequest>(input, default), default);
            using var output = new MemoryStream();
            await LocalPipe.WriteAsync(output, result, default);
            output.Position = 0;
            return await LocalPipe.ReadAsync<BridgeResponse>(output, default);
        }
        string a = Pair(), b = Pair();
        var first = (await Dispatch(new(Guid.NewGuid(), "permissions", a))).Permissions!;
        var second = (await Dispatch(new(Guid.NewGuid(), "permissions", b))).Permissions!;
        check(first.Generation != second.Generation, "independent device approvals shared a generation");
        var target = new BridgeTaskInput(first.Generation!.Value, Guid.NewGuid(), Channel, Slot, Day, 7, Profile);
        var prepare = new BridgeRequest(Guid.NewGuid(), "preflight", a, Epoch: template.Epoch, TaskInput: target);
        var ticket = (await Dispatch(prepare)).Confirmation!;
        var confirm = new BridgeRequest(Guid.NewGuid(), "start", a, Epoch: template.Epoch,
            TaskInput: new(ticket.Generation, ticket.Intent, Confirmation: ticket.Confirmation));
        check((await Dispatch(confirm with { Token = b })).Status == "denied" && host.Starts == 0,
            "second authorized device consumed first device confirmation");
        check((await Dispatch(confirm)).Receipt is { State: "running" } && host.Starts == 1,
            "strict pipe round trip lost successful launch");
        var query = new BridgeRequest(Guid.NewGuid(), "operation", a, Operation: ticket.Operation);
        check((await Dispatch(query with { Token = b })).Status == "denied", "operation crossed authorized devices");
        var other = prepare with { Token = b, TaskInput = target with { Generation = second.Generation!.Value } };
        host.DuringCheck = () => throw new System.ComponentModel.Win32Exception();
        check((await Dispatch(other)).Status == "unavailable", "peer verification failure escaped task dispatcher");
        host.DuringCheck = () => sessions.Logout(b);
        check((await Dispatch(other)).Status == "unauthorized", "logout during preflight leaked a confirmation");
        host.DuringCheck = null;
        var pending = (await Dispatch(prepare with { TaskInput = target with { Intent = Guid.NewGuid() } })).Confirmation!;
        clock.Now = template.ExpiresAt;
        check((await Dispatch(confirm with { TaskInput = new(pending.Generation, pending.Intent,
            Confirmation: pending.Confirmation) })).Status == "denied" && host.Starts == 1,
            "task approval remained valid at its expiry boundary");
        check((await Dispatch(query)).Status == "denied" && sessions.Authorize(a) != null,
            "expired task approval leaked an operation or removed the paired read session");
        check(sessions.Logout(a) && (await Dispatch(query)).Status == "unauthorized", "logged-out session reached task APIs");
    }
}
