using Yomori.Backend;
using Yomori.Contracts;
using Yomori.Services;
using Yomori.Transport;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private sealed record WebAdmission(WebStartPlan Plan, WebTaskGrant Grant, Func<bool> Current);
    private sealed record WebLaunchReceipt(string Digest, Guid Device, Guid Grant, WebRunBinding Binding);
    // The journal remains authoritative. This epoch-local index is only a binding for Web operations.
    private readonly Dictionary<Guid, WebLaunchReceipt> _webLaunches = [];

    internal async Task<TaskAnswer> HandleWebTaskAsync(TaskCall call, Func<bool>? recheck, CancellationToken wait)
    {
        var denied = new TaskAnswer(call.Id, "denied");
        if (!call.Valid()) return denied;
        if (call.Access == null) return await ReadWebResultAsync(call, wait);
        if (!WebTaskAccess.TryRead(call.Access, _clock.GetUtcNow(), out var access) || access.Epoch != Epoch ||
            access.Workspace.ToString("N") != Path.GetFileName(_workspace.Root)) return denied;

        using var revoked = new CancellationTokenSource();
        bool Current()
        {
            try
            {
                if (!revoked.IsCancellationRequested && !wait.IsCancellationRequested &&
                    access.ExpiresAt > _clock.GetUtcNow() && recheck?.Invoke() == true) return true;
            }
            catch (Exception) { }
            revoked.Cancel();
            return false;
        }
        if (!Current()) return denied;
        if (call.Edit is { } edit)
        {
            var row = access.Arrangement.SingleOrDefault(a => a.Scope == edit.Scope && a.Slot == edit.Slot && a.Channel == edit.Channel);
            if (row == null || EditCommand(call.Operation, edit) is not { } command) return denied;
            var approval = new WebArrangementGrant(access.Workspace, access.DeviceId, Epoch, access.GrantId, access.ExpiresAt,
                revoked.Token, edit.ProfileVersion, row.Scope, row.Slot, row.Channel, row.TaskIds, row.Move, row.Toggle, row.Undo, Current);
            return Report(await ApplyWebArrangementAsync(new(call.Id, Epoch, command), approval, wait));
        }

        var grant = new WebTaskGrant(access.Workspace, access.DeviceId, Epoch, access.GrantId, access.ExpiresAt,
            [.. access.Control.Select(q => new WebQueueGrant(q.Slot, q.Channel, q.Preflight, q.Start, q.Stop))], revoked.Token);
        await _gate.WaitAsync(wait);
        try
        {
            if (!Current() || !CurrentWebGrant(grant, access.Workspace, Epoch)) return denied;
            if (call.Launch is { } launch)
            {
                var target = new WebStartTarget(access.Workspace, Epoch, launch.TodayKey, launch.Revision,
                    launch.ProfileVersion, launch.Slot, launch.Channel);
                if (call.Action == "start" && _entries.TryGetValue(call.Operation, out var prior))
                {
                    if (!_webLaunches.TryGetValue(call.Operation, out var receipt) || receipt.Binding.Target != target ||
                        receipt.Device != access.DeviceId || receipt.Grant != access.GrantId || receipt.Digest != launch.Digest ||
                        prior.Run?.Channels == null || !prior.Run.Channels.All(c => WebPermission(grant, target.Slot, c.Channel)
                            is { Preflight: true, Start: true })) return new(call.Id, "conflict");
                    return Report(Describe(call.Id, prior));
                }
                var plan = WebPreflightLocked(target, grant, call.Action == "start", launch.Digest);
                if (plan == null || !Current()) return denied;
                if (call.Action == "preflight") return new(call.Id, Digest: plan.Digest,
                    Queues: [.. plan.Queues.Select(q => new TaskQueue(q.Channel,
                        [.. q.Steps.Select(s => new TaskStep(s.TaskId, s.WaitSeconds, s.BeforeConnect))]))]);
                using var profile = _config.PinCurrent();
                var start = new Command("start", call.Operation, target.Revision, target.Slot,
                    Channel: target.Channel, Scope: target.TodayKey, Version: target.ProfileVersion);
                return Report(Write(call.Id, start, automatic: false, web: new(plan, grant, Current)));
            }
            if (call.Halt is not { } halt || _active is not Guid operation ||
                !_webLaunches.TryGetValue(operation, out var active)) return denied;
            var binding = active.Binding;
            var stop = new WebStopTarget(access.Workspace, Epoch, halt.Batch, halt.Channel);
            if (!WebStopLocked(stop, grant, binding) || !Current()) return denied;
            if (call.Action == "check-stop")
                return new(call.Id, Batch: binding.Batch, Slot: binding.Target.Slot, RunOperation: binding.Operation);
            if (halt.Slot != binding.Target.Slot || halt.RunOperation != binding.Operation || !Current() ||
                !_owner.Stop(stop.Batch, stop.Channel)) return denied;
            Changed("stop-requested", stop.Batch);
            return new(call.Id, Batch: stop.Batch);
        }
        finally { _gate.Release(); }
    }

    private static Command? EditCommand(Guid op, TaskEdit e)
    {
        if (e.Action == "undo" && e.UndoOperation is Guid original && original != Guid.Empty && e.TaskId == null &&
            e.Index == null && e.Destination == null && e.Enabled == null)
            return new("undo", op, e.Revision, original.ToString("N"), Scope: e.Scope, Channel: e.Channel,
                Version: e.ProfileVersion, ExpectedDay: e.TodayKey);
        if (e.UndoOperation != null || e.TaskId == null || e.Index == null ||
            !(e.Action == "move-entry" && e.Destination != null && e.Enabled == null ||
              e.Action == "toggle-entry" && e.Destination == null && e.Enabled != null)) return null;
        return new(e.Action, op, e.Revision, e.Slot, e.TaskId, Enabled: e.Enabled, Scope: e.Scope,
            Channel: e.Channel, FromChannel: e.Channel, Index: e.Index, Destination: e.Destination,
            Version: e.ProfileVersion, ExpectedDay: e.TodayKey);
    }

    // Invoked by the original writer both before saving a running entry and after all durable binds.
    // Only the second invocation may publish the Web binding, still under _gate, before worker launch.
    private bool CheckWebLaunch(WebAdmission web, Guid operation, string batch, IReadOnlyList<Work> works, bool bound)
    {
        var target = web.Plan.Target;
        var binding = BindWebRun(web.Plan, operation, batch, works);
        if (binding != null && target.TodayKey == DayKey && target.ProfileVersion == _config.Version &&
            CurrentWebGrant(web.Grant, target.Workspace, Epoch) && web.Current())
        {
            if (bound) _webLaunches.Add(operation, new(web.Plan.Digest, web.Grant.DeviceId, web.Grant.GrantId, binding));
            return true;
        }
        // This callback is synchronous. RunOwner has not installed _current or started any worker.
        try
        {
            if (!ReleaseWebClaims(_workspace.Root, target, batch, works, bound))
                throw new InvalidDataException("无法确认本次未派发的编排占用。");
        }
        catch (InvalidOperationException ex)
        {
            // A storage interlock must take the uncertain/recovery path, never a clean rejection.
            throw new InvalidDataException("未能回滚编排占用。", ex);
        }
        return false;
    }

    internal static bool ReleaseWebClaims(string root, WebStartTarget target, string batch, IReadOnlyList<Work> works, bool bound)
    {
        if (Path.GetFileName(root) != target.Workspace.ToString("N") || works.Count == 0 ||
            works.Any(w => w.Batch != batch || w.Slot != target.Slot || target.Channel != null && w.Channel != target.Channel) ||
            works.Select(w => w.Claim).Distinct(StringComparer.Ordinal).Count() != works.Count) return false;
        var store = new CalendarStore(Path.Combine(root, "daily_orchestration.v2.json"));
        return store.ReleaseBeforeDispatch(target.Revision, target.TodayKey, target.Slot, batch,
            works.ToDictionary(w => w.Claim, w => w.Channel, StringComparer.Ordinal), bound);
    }

    private static RunInfo Summary(RunInfo run, string? channel = null) =>
        new(run.Operation, run.Batch, run.Slot, run.State, run.Started, run.Finished,
            Channels: run.Channels?.Where(c => channel == null || c.Channel == channel)
                .Select(c => new ChannelRun(c.Channel, null, null, null, c.State, Finished: c.Finished)).ToArray());

    private static TaskAnswer Report(Reply r) => new(r.Id, r.Error?.Code, r.Error?.MayHaveApplied == true,
        r.Revision, r.Run?.Batch, r.Run == null ? null : Summary(r.Run));

    private async Task<TaskAnswer> ReadWebResultAsync(TaskCall call, CancellationToken wait)
    {
        await _gate.WaitAsync(wait);
        try
        {
            if (call.Action == "operation" && _entries.TryGetValue(call.Operation, out var entry) &&
                entry.Intent.Method == "start") return Report(Describe(call.Id, entry));
            if (call.Action == "history")
            {
                var page = Runs.Skip(call.Offset).Take(Protocol.PageSize + 1).ToArray();
                return new(call.Id, History: [.. page.Take(Protocol.PageSize).Select(r => Summary(r))], More: page.Length > Protocol.PageSize);
            }
            if (call.Halt is { } h && WebGuid(h.Batch) && WebChannel(h.Channel) &&
                Runs.SingleOrDefault(r => r.Batch == h.Batch) is { } run && run.Channels?.Count(c => c.Channel == h.Channel) == 1)
                return new(call.Id, Batch: h.Batch, Run: Summary(run, h.Channel));
            return new(call.Id, "unknown");
        }
        finally { _gate.Release(); }
    }
}
