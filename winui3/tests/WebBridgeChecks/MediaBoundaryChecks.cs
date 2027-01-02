using System.Text.Json;
using Yomori.Contracts;
using Yomori.Lan;
using Yomori.WebBridge;

internal static class MediaBoundaryChecks
{
    internal static async Task RunAsync(Action<bool, string> check, Guid workspace, Cursor cursor,
        Func<Command, Task<Reply>> sendWeb)
    {
        // Use a genuinely approved read session. An unpaired request would only test authentication.
        using var sessions = new PairingSessionStore(workspace);
        var ticket = sessions.Exchange(sessions.IssueCode().Code!, "fixture")!;
        check(sessions.Approve(sessions.State().Devices.Single().DeviceId, ["channel-a"]), "approve read-only fixture");
        var grant = sessions.Authorize(ticket.Token)!;
        var options = new LanEndpointOptions(workspace, cursor.Epoch, "fixture", Guid.NewGuid(), "192.0.2.1", 24, 443, "fixture");
        static Task<BridgeResponse> NoRead(BridgeRequest request, DeviceGrant grant, CancellationToken ct) =>
            throw new InvalidOperationException("A local media command reached the Bridge read callback");

        async Task Denied(Command command)
        {
            var reply = await sendWeb(command);
            check(reply is { Error: { Code: "denied", Stage: "web" }, Snapshot: null, ObjectId: null,
                Surface: null, Gpu: null, Sky: null, LivePipe: null, LiveResult: null, ImageChunk: null },
                $"Host did not reject {command.Method} at the Web boundary");
        }
        string[] localOnly = ["surface-prompt", "surface-invite", "surface-prepare", "surface-connect",
            "surface-mount", "surface-renew", "surface-unmount",
            "surface-released", "surface-observe", "surface-close", "sky-inspect", "sky-review", "sky-progress",
            "sky-live-prepare", "sky-live-open", "sky-live-instruction", "control.live", "manual-input", "release-manual"];
        foreach (var method in localOnly)
        {
            var response = await BridgeServer.DispatchSessionAsync(new(Guid.NewGuid(), method, ticket.Token),
                sessions, options, NoRead, default);
            check(response is { Status: "error", Grant: null, Snapshot: null }, $"Bridge accepted {method}");
            await Denied(new(method));
        }

        // Test populated requests too. The Host must stop them before local lease or focus validation.
        var viewer = new Command("surface-mount", Channel: "channel-a", Instance: Guid.NewGuid(), Lease: Guid.NewGuid());
        await Denied(viewer with { Name = "observer" });
        await Denied(viewer with { Method = "surface-observe", Enabled = true, Lease = Guid.Empty });
        await Denied(viewer with { Method = "sky-live-open", Name = "confirm-live-video", ViewerWindow = 1,
            Enabled = true, Binding = Guid.NewGuid(), Target = Guid.NewGuid().ToString("N") });
        await Denied(viewer with { Method = "manual-input", Enabled = true, Operation = Guid.NewGuid(),
            Gesture = new(1, 1, "claim", 0, 0) });

        // Each extra field must fail independently, before any local viewer, gesture or live-control checks.
        Command[] reads = [new("health"), new("snapshot"), new("changes", After: cursor), new("history"), new("activity", Target: "batch")];
        foreach (var read in reads)
        {
            await Denied(read with { Instance = Guid.NewGuid() });
            await Denied(read with { Lease = Guid.NewGuid() });
            await Denied(read with { Binding = Guid.NewGuid() });
            await Denied(read with { Adapter = 1 });
            await Denied(read with { ViewerWindow = 1 });
            await Denied(read with { Name = "observer" });
            await Denied(read with { Picture = new(1, 1, 1, 1) });
            await Denied(read with { Gesture = new(1, 1, "claim", 0, 0) });
            await Denied(read with { LiveControl = new("", 1, 1, false, 1, 1) });
        }
        CheckProjection(check, cursor, grant);
    }

    private static void CheckProjection(Action<bool, string> check, Cursor cursor, DeviceGrant grant)
    {
        // In-memory records only. Never open a graphics session, live pipe or input grant.
        const string channel = "channel-a";
        var now = DateTimeOffset.UnixEpoch;
        var surface = new SurfaceView(Guid.NewGuid(), channel, "embedded", "presenting", 1, 1, true, true, null,
            Viewers: 2, BackgroundPicture: true, PictureFresh: true, Observation: Guid.NewGuid());
        var clean = new Snapshot(cursor, 1, false, new(1, false), [], [], null, null, 0, false, null,
            Agents: [new(channel, true, "ready")]);
        var local = clean with { AllowGraphics = true, AllowInput = true, Surfaces = [surface] };
        var visible = WebProjection.Snapshot(local, grant, now);
        check(visible.Channels is [{ Id: channel }] && JsonSerializer.Serialize(visible) ==
            JsonSerializer.Serialize(WebProjection.Snapshot(clean, grant, now)),
            "a visible channel exposed local observation, graphics or input state");

        // Guard the serialized envelopes as well as today's values, including optional null properties.
        static bool Fields(object value, params string[] expected) => JsonSerializer.SerializeToElement(value)
            .EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal));
        check(Fields(new BridgeGrant(grant.DeviceId, grant.DeviceName, grant.Workspace, grant.Channels, grant.ExpiresAt),
            "DeviceId", "DeviceName", "Workspace", "Channels", "ExpiresAt"), "review the device grant before adding capabilities");
        check(Fields(new BridgeResponse(Guid.NewGuid(), "ok", Snapshot: visible), "Id", "Status", "Error", "Grant",
            "Ticket", "Snapshot", "Changes", "History", "Activity", "Lines", "More", "Permissions", "Confirmation", "Receipt"),
            "review changes to the Bridge response envelope");
        CheckTaskProjection(check);

        var run = new RunInfo(Guid.NewGuid(), "batch", "slot", "running", now, Channel: channel);
        var reply = new Reply(Guid.NewGuid(), cursor, Run: run, ObjectId: run.Batch, History: [run],
            Changes: [new(1, "surface", surface.Observation.ToString("N"))],
            Activity: [new(channel, 0, "task", "started", now, null, null, null)]);
        var localReply = reply with
        {
            Snapshot = local, Surface = surface, Gpu = new(Guid.NewGuid(), "fixture-texture", "fixture-owner", 16, 9, "stream"),
            LivePipe = new("fixture-pipe", "fixture-marker", 1, 1, 1, 16, 9, channel, "fixture-generation"),
            Sky = new("fixture-program", 16, 9, Guid.NewGuid(), Observe: true), ImageChunk = [1, 2, 3]
        };
        foreach (var method in new[] { "changes", "history", "activity" })
        {
            var request = new BridgeRequest(reply.Id, method, Batch: run.Batch);
            var expected = HostReadBridge.ProjectReply(request, grant, reply);
            var actual = HostReadBridge.ProjectReply(request, grant, localReply);
            check(actual.Status == "ok" && JsonSerializer.Serialize(actual) == JsonSerializer.Serialize(expected),
                $"{method} forwarded local media or pipe data");
            if (method == "changes")
                check(actual.Changes is [{ Kind: "refresh", Id: null }], "surface change exposed the observation ID");
        }
    }

    private static void CheckTaskProjection(Action<bool, string> check)
    {
        // Inspect the entire DTO graph, including currently-null optional fields and empty arrays.
        // A field rename, native handle, pipe, credential, input or graphics DTO must fail closed.
        var allowed = new Dictionary<Type, string[]>
        {
            [typeof(WebPermissions)] = ["Generation", "Epoch", "ExpiresAt", "Control", "Arrangement", "Revision", "TodayKey", "ProfileVersion"],
            [typeof(WebControlPermission)] = ["Slot", "Channel", "Preflight", "Start", "Stop"],
            [typeof(WebEditPermission)] = ["Scope", "Slot", "Channel", "TaskIds", "Move", "Toggle", "Undo", "Entries"],
            [typeof(WebEditableEntry)] = ["Index", "TaskId", "Enabled"],
            [typeof(WebConfirmation)] = ["Generation", "Intent", "Confirmation", "Operation", "ExpiresAt", "Slot", "Queues", "Batch", "Channel"],
            [typeof(WebPlannedQueue)] = ["Channel", "Steps"],
            [typeof(WebPlannedStep)] = ["TaskId", "WaitSeconds", "BeforeConnect"],
            [typeof(WebReceipt)] = ["Operation", "State", "Batch", "Revision"]
        };
        var visited = new HashSet<Type>();
        bool Safe(Type type)
        {
            if (type.IsSZArray) return Safe(type.GetElementType()!);
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (type == typeof(string) || type == typeof(Guid) || type == typeof(DateTimeOffset) ||
                type == typeof(int) || type == typeof(long) || type == typeof(bool)) return true;
            if (!allowed.TryGetValue(type, out var names) || !visited.Add(type)) return false;
            var fields = JsonSerializerOptions.Default.GetTypeInfo(type).Properties;
            return fields.Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(names.Order(StringComparer.Ordinal)) &&
                fields.All(p => Safe(p.PropertyType));
        }
        foreach (var key in new[] { "Permissions", "Confirmation", "Receipt" })
            check(Safe(typeof(BridgeResponse).GetProperty(key)!.PropertyType), $"review nested task response fields for {key}");
        check(visited.SetEquals(allowed.Keys), "task response did not cover the complete reviewed DTO graph");
    }
}
