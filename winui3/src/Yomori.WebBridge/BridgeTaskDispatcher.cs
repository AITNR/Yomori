using System.Globalization;
using Yomori.Contracts;
using Yomori.Lan;

namespace Yomori.WebBridge;

// A ledger lives for exactly one desktop approval. Neither re-pairing nor renewing a grant
// can inherit an old confirmation, an operation lookup or a pending edit.
internal sealed class BridgeTaskDispatcher(LanEndpointOptions options, IPairingSessionStore sessions,
    Func<DeviceGrant, (WebTaskAccess Access, CancellationToken Revoked)?> authorize,
    IWebTaskHost host, IWebArrangementHost editor, Func<CancellationToken, Task<Snapshot>> snapshot)
{
    private sealed record Approval(DeviceGrant Device, WebTaskAccess Access, CancellationToken Revoked)
    {
        internal bool Live => !Device.Revoked.IsCancellationRequested && !Revoked.IsCancellationRequested &&
            DateTimeOffset.UtcNow < Access.ExpiresAt && DateTimeOffset.UtcNow < Device.ExpiresAt;
        internal BridgeTaskAccess Control() => new(Device, new(Access.Workspace, Access.DeviceId, Access.Epoch,
            Access.GrantId, Access.ExpiresAt, [.. Access.Control.Select(q =>
                new WebQueueGrant(q.Slot, q.Channel, q.Preflight, q.Start, q.Stop))], Revoked));
    }

    private sealed class Ledger(Approval approval, IWebTaskHost host)
    {
        internal readonly Approval Approval = approval;
        internal readonly WebTaskOperations Operations = new(approval.Access.Workspace, approval.Access.Epoch, host);
        internal readonly Dictionary<Guid, EditEntry> Edits = [];
    }
    private sealed record EditEntry(BridgeTaskInput Input, Guid Operation)
    {
        internal string Status = "ok";
        internal WebReceipt Receipt = new(Operation, "unknown");
    }
    private readonly Dictionary<Guid, Ledger> _ledgers = [];

    internal static bool Handles(string method) => method is "permissions" or "preflight" or "start" or
        "stop-preflight" or "stop" or "operation" or "arrangement";

    private Approval? Authorize(DeviceGrant device)
    {
        if (authorize(device) is not { } pair) return null;
        var access = pair.Access;
        var policy = new WebTaskAccessPolicy(options.Workspace, device.DeviceId, options.Epoch, device.ExpiresAt,
            [.. device.Channels], device.Revoked, access, pair.Revoked);
        // The policy validates the complete grant, including that every queue belongs to this read session.
        if (access.Control.IsDefault || access.Arrangement.IsDefault || access.Control.IsEmpty && access.Arrangement.IsEmpty ||
            access.Control.Any(q => q == null || !policy.CanControl(access.GrantId,
                q.Start ? WebTaskControlAction.Start : q.Preflight ? WebTaskControlAction.Preflight : WebTaskControlAction.Stop,
                q.Slot, [q.Channel])) || access.Arrangement.Any(q => q == null || q.TaskIds.IsDefaultOrEmpty ||
                !policy.CanEdit(access.GrantId, q.Move ? WebTaskEditAction.Move : WebTaskEditAction.Toggle,
                    q.Scope, q.Slot, q.Channel, [q.TaskIds[0]]))) return null;
        return new(device, access, pair.Revoked);
    }

    private Ledger GetLedger(Approval current)
    {
        lock (_ledgers)
        {
            foreach (var id in _ledgers.Where(p => !p.Value.Approval.Live).Select(p => p.Key).ToArray()) _ledgers.Remove(id);
            var key = current.Device.DeviceId;
            if (!_ledgers.TryGetValue(key, out var ledger) || ledger.Approval.Access.GrantId != current.Access.GrantId ||
                ledger.Approval.Revoked != current.Revoked || ledger.Approval.Device.Revoked != current.Device.Revoked)
                _ledgers[key] = ledger = new(current, host);
            return ledger;
        }
    }

    internal async Task<BridgeResponse> DispatchAsync(BridgeRequest request, CancellationToken ct)
    {
        var id = request.Id;
        if (id == Guid.Empty || !Handles(request.Method) || request.DeviceName != null || request.Code != null ||
            request.Sequence != 0 || request.Offset != 0) return new(id, "invalid");
        var device = sessions.Authorize(request.Token);
        if (device == null || device.Workspace != options.Workspace) return new(id, "unauthorized");
        var permissions = request.Method == "permissions";
        var query = request.Method == "operation";
        if (permissions || query)
        {
            if (request.TaskInput != null || request.Batch != null || request.Epoch != Guid.Empty ||
                query != (request.Operation != Guid.Empty)) return new(id, "invalid");
        }
        else if (request.Operation != Guid.Empty || request.TaskInput == null || request.TaskInput.Intent == Guid.Empty ||
            request.TaskInput.Generation == Guid.Empty) return new(id, "invalid");
        else if (request.Epoch != options.Epoch) return new(id, "resync");

        BridgeResponse Refused() => new(id, device.Revoked.IsCancellationRequested ? "unauthorized" : "denied");
        BridgeResponse ReadOnly() => permissions && !device.Revoked.IsCancellationRequested
            ? new(id, "ok", Permissions: new(null, options.Epoch, null, [], [], null, null, null)) : Refused();
        var approval = Authorize(device);
        if (approval == null) return ReadOnly();
        Approval? Current()
        {
            var live = sessions.Authorize(request.Token);
            if (!approval.Live || live == null || live.DeviceId != device.DeviceId || live.Workspace != options.Workspace ||
                live.Revoked != device.Revoked || !live.Channels.SequenceEqual(device.Channels)) return null;
            var granted = Authorize(live);
            return granted != null && granted.Access.GrantId == approval.Access.GrantId &&
                granted.Revoked == approval.Revoked ? granted : null;
        }
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, device.Revoked, approval.Revoked);
        try
        {
            if (!await editor.IsEnabledAsync(options.Epoch, wait.Token).ConfigureAwait(false)) return ReadOnly();
            if (Current() == null) return Refused();
            var ledger = GetLedger(approval);
            BridgeResponse result;
            if (permissions)
            {
                var view = await snapshot(wait.Token).ConfigureAwait(false);
                if (view.Position.Epoch != options.Epoch || view.Profile == null || string.IsNullOrEmpty(view.Profile.Version) ||
                    string.IsNullOrEmpty(view.TodayKey)) return new(id, "resync");
                result = new(id, "ok", Permissions: Project(ledger, view));
            }
            else if (query)
            {
                var receipt = await ledger.Operations.QueryAsync(() => Current()?.Control(), request.Operation, wait.Token)
                    .ConfigureAwait(false);
                result = Project(id, receipt);
            }
            else if (request.TaskInput!.Generation != ledger.Operations.Generation) return new(id, "denied");
            else if (request.Method == "arrangement")
                result = await EditAsync(request, ledger, Current, wait.Token).ConfigureAwait(false);
            else result = await ControlAsync(request, ledger.Operations, () => Current()?.Control(), wait.Token).ConfigureAwait(false);
            return Current() != null ? result : Refused();
        }
        catch (Exception ex) when (WebTaskResults.Unavailable(ex) || ex is System.ComponentModel.Win32Exception)
        {
            // A failed peer verification or an interrupted call must not take down the Bridge listener.
            return approval.Live ? new(id, "unavailable") : Refused();
        }
    }

    private static WebPermissions Project(Ledger ledger, Snapshot view)
    {
        var grant = ledger.Approval.Access;
        var editable = new List<WebEditPermission>();
        foreach (var row in grant.Arrangement.Where(a => a.Scope == view.TodayScope))
        {
            var queues = view.Today.Where(s => s.Id == row.Slot).SelectMany(s => s.Queues ?? [])
                .Where(q => q.Channel == row.Channel).Take(2).ToArray();
            if (queues.Length != 1 || queues[0].EnabledEntries is not { } enabled || enabled.Length != queues[0].Tasks.Length) continue;
            var ids = row.TaskIds.ToHashSet(StringComparer.Ordinal);
            var entries = queues[0].Tasks.Select((task, i) => new WebEditableEntry(i, task, enabled[i]))
                .Where(e => ids.Contains(e.TaskId)).ToArray();
            if (entries.Length != 0) editable.Add(new(row.Scope, row.Slot, row.Channel,
                entries.Select(e => e.TaskId).Distinct(StringComparer.Ordinal).ToArray(), row.Move, row.Toggle, row.Undo, entries));
        }
        return new(ledger.Operations.Generation, grant.Epoch, grant.ExpiresAt,
            [.. grant.Control.Select(q => new WebControlPermission(q.Slot, q.Channel, q.Preflight, q.Start, q.Stop))],
            [.. editable], view.Revision, view.TodayKey, view.Profile!.Version);
    }

    private static bool Versioned(BridgeTaskInput input) => input.Revision is >= 0 &&
        input.ProfileVersion is { Length: > 0 and <= 160 } && input.Slot is { Length: > 0 and <= 160 } &&
        DateOnly.TryParseExact(input.TodayKey, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private async Task<BridgeResponse> ControlAsync(BridgeRequest request, WebTaskOperations ledger,
        Func<BridgeTaskAccess?> current, CancellationToken ct)
    {
        var id = request.Id;
        var input = request.TaskInput!;
        var intent = new WebTaskIntent(input.Generation, input.Intent);
        if (input.Edit != null) return new(id, "invalid");
        WebStopTarget? stop = null;
        if (request.Method is "stop" or "stop-preflight")
        {
            if (input.Channel == null || !Guid.TryParseExact(request.Batch, "N", out var batch) || batch == Guid.Empty ||
                request.Batch != batch.ToString("N")) return new(id, "invalid");
            stop = new(options.Workspace, options.Epoch, request.Batch, input.Channel);
        }
        else if (request.Batch != null) return new(id, "invalid");
        if (request.Method != "preflight" && input != new BridgeTaskInput(intent.Generation, intent.Id,
            stop?.Channel, Confirmation: input.Confirmation)) return new(id, "invalid");
        if (request.Method is "start" or "stop")
        {
            if (input.Confirmation is not Guid confirmation || confirmation == Guid.Empty) return new(id, "invalid");
            return Project(id, await ledger.ConfirmAsync(current, intent, confirmation, ct, stop).ConfigureAwait(false));
        }
        if (input.Confirmation != null || stop == null && !Versioned(input)) return new(id, "invalid");
        var ticket = stop != null ? await ledger.PrepareStopAsync(current, intent, stop, ct).ConfigureAwait(false) :
            await ledger.PrepareStartAsync(current, intent, new(options.Workspace, options.Epoch, input.TodayKey!,
                input.Revision!.Value, input.ProfileVersion!, input.Slot!, input.Channel), ct).ConfigureAwait(false);
        if (ticket == null) return new(id, "denied");
        return new(id, "ok", Confirmation: new(intent.Generation, intent.Id, ticket.Confirmation, ticket.Operation,
            ticket.ExpiresAt, ticket.Slot, [.. ticket.Queues.Select(q => new WebPlannedQueue(q.Channel,
                [.. q.Steps.Select(s => new WebPlannedStep(s.TaskId, s.WaitSeconds, s.BeforeConnect))]))],
            ticket.Stop?.Batch, input.Channel));
    }

    private static BridgeResponse Project(Guid id, WebTaskReceipt receipt) => receipt.State == WebTaskState.Denied
        ? new(id, "denied") : new(id, "ok", Receipt: new(receipt.Operation,
            System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(receipt.State.ToString()), receipt.Batch));

    private async Task<BridgeResponse> EditAsync(BridgeRequest request, Ledger ledger, Func<Approval?> current,
        CancellationToken ct)
    {
        var id = request.Id;
        var input = request.TaskInput!;
        if (!Versioned(input) || input.Channel == null || input.Confirmation != null || request.Batch != null ||
            input.Edit is not { } edit || string.IsNullOrWhiteSpace(edit.Scope)) return new(id, "invalid");
        var action = edit switch
        {
            { Action: "move", TaskId.Length: > 0, Index: >= 0, Destination: >= 0, Enabled: null, Original: null }
                when edit.Index != edit.Destination => "move-entry",
            { Action: "toggle", TaskId.Length: > 0, Index: >= 0, Destination: null, Enabled: not null, Original: null }
                => "toggle-entry",
            { Action: "undo", TaskId: null, Index: null, Destination: null, Enabled: null, Original: Guid target }
                when target != Guid.Empty => "undo",
            _ => null
        };
        if (action == null) return new(id, "invalid");
        var approval = ledger.Approval;
        var row = approval.Access.Arrangement.FirstOrDefault(a => a.Scope == edit.Scope && a.Slot == input.Slot &&
            a.Channel == input.Channel);
        if (row == null || action == "undo" && !row.Undo || action == "move-entry" && !row.Move ||
            action == "toggle-entry" && !row.Toggle || edit.TaskId != null && !row.TaskIds.Contains(edit.TaskId))
            return new(id, "denied");

        EditEntry entry;
        lock (ledger.Edits)
        {
            if (ledger.Edits.TryGetValue(input.Intent, out var previous))
                return previous.Input == input ? new(id, previous.Status, Receipt: previous.Receipt) : new(id, "conflict");
            if (ledger.Edits.Count >= 512) return new(id, "unavailable");
            if (action == "undo" && !ledger.Edits.Values.Any(e => e.Operation == edit.Original &&
                e.Receipt.State == "applied" && e.Input.Edit?.Action is "move" or "toggle" &&
                e.Input.Edit.Scope == row.Scope && e.Input.Slot == row.Slot && e.Input.Channel == row.Channel))
                return new(id, "denied");
            // Reserve before the first write. An interrupted call stays unknown and may never be replayed.
            ledger.Edits.Add(input.Intent, entry = new(input, Guid.NewGuid()));
        }
        var change = new WebArrangementRequest(action, entry.Operation, input.TodayKey!, input.Revision!.Value,
            input.ProfileVersion!, edit.Scope, input.Slot!, input.Channel, edit.TaskId, edit.Index,
            edit.Destination, edit.Enabled, edit.Original);
        if (current() == null || ct.IsCancellationRequested) return new(id, "denied");
        Reply reply;
        try
        {
            // The Host rechecks ownership, the entire affected interval and this grant under its writer gate.
            reply = await editor.ApplyArrangementAsync(approval.Access, change, approval.Revoked, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (WebTaskResults.Unavailable(ex) || ex is System.ComponentModel.Win32Exception)
        {
            return new(id, "ok", Receipt: entry.Receipt);
        }
        lock (ledger.Edits)
        {
            if (reply.Position?.Epoch == options.Epoch && reply.Error?.MayHaveApplied != true)
            {
                if (reply.Error == null && reply.Revision > change.Revision)
                    entry.Receipt = new(entry.Operation, "applied", Revision: reply.Revision);
                else if (reply.Error?.Code is "denied" or "invalid") entry.Status = "denied";
                else if (reply.Error?.Code is "busy" or "revision" or "stale" or "resync" or "conflict" or "rejected")
                    entry.Status = "conflict";
            }
            return new(id, entry.Status, Receipt: entry.Receipt);
        }
    }
}
