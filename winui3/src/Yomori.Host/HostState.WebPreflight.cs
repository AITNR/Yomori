using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Backend;
using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Models;

namespace Yomori.Host;

// Internal only. The trusted caller must resolve the current device grant again on each call.
// None of these types is a Command, a wire contract, or a grant obtained from a browser.
internal sealed record WebQueueGrant(string Slot, string Channel, bool Preflight = false, bool Start = false, bool Stop = false);
internal sealed record WebTaskGrant(Guid Workspace, Guid DeviceId, Guid Epoch, Guid GrantId, DateTimeOffset ExpiresAt,
    ImmutableArray<WebQueueGrant> Queues, CancellationToken Revoked);
internal sealed record WebStartTarget(Guid Workspace, Guid Epoch, string TodayKey, long Revision, string ProfileVersion,
    string Slot, string? Channel);
internal sealed record WebStopTarget(Guid Workspace, Guid Epoch, string Batch, string Channel);
internal sealed record WebStep(string TaskId, int WaitSeconds, bool BeforeConnect);
internal sealed record WebQueuePlan(string Channel, ImmutableArray<WebStep> Steps);
internal sealed record WebStartPlan(WebStartTarget Target, string Digest, ImmutableArray<WebQueuePlan> Queues)
{
    // Only a successful recheck produces a candidate for the beforeLaunch guard.
    internal string? CheckedWork { get; init; }
    internal Func<bool>? StillCurrent { get; init; }
}
internal sealed record WebRunBinding(WebStartTarget Target, Guid Operation, string Batch, string ChannelsDigest);

internal sealed partial class HostState
{
    private static bool WebId(string? id) => id is { Length: > 0 and <= 160 } && id != "*" &&
        id.Trim() == id && !id.Any(char.IsControl);
    private static bool WebChannel(string? id) => id is { Length: <= 64 } &&
        !id.Equals("local", StringComparison.OrdinalIgnoreCase) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'); // "" means local. null never does.
    private static bool WebGuid(string? id) => Guid.TryParseExact(id, "N", out var value) && value != Guid.Empty &&
        id == value.ToString("N");
    private static string WebDigest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private bool CurrentWebGrant(WebTaskGrant? grant, Guid workspace, Guid epoch) =>
        grant != null && workspace != Guid.Empty && grant.Workspace == workspace && epoch == Epoch && grant.Epoch == Epoch &&
        Path.GetFileName(_workspace.Root) == workspace.ToString("N") && grant.DeviceId != Guid.Empty && grant.GrantId != Guid.Empty &&
        grant.Revoked.CanBeCanceled && !grant.Revoked.IsCancellationRequested && _clock.GetUtcNow() < grant.ExpiresAt &&
        !grant.Queues.IsDefaultOrEmpty && grant.Queues.All(q => q != null && WebId(q.Slot) && WebChannel(q.Channel)) &&
        grant.Queues.DistinctBy(q => (q.Slot.ToUpperInvariant(), q.Channel.ToUpperInvariant())).Count() == grant.Queues.Length;

    private static WebQueueGrant? WebPermission(WebTaskGrant grant, string slot, string channel)
    {
        // Case variants must not create a second interpretation of the same queue.
        var rows = grant.Queues.Where(g => g.Slot.Equals(slot, StringComparison.OrdinalIgnoreCase) &&
            g.Channel.Equals(channel, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return rows is [var row] && row.Slot == slot && row.Channel == channel ? row : null;
    }

    private bool WebBusy => ShuttingDown || _maintenance || _blocked || _config.WizardPending || _config.AutoExit ||
        _autoExit.HasValue || _autoClosing.HasValue || _repairOperation.HasValue || _inputOperation.HasValue || _packages.Busy;

    internal async Task<WebStartPlan?> WebPreflightAsync(WebStartTarget? target, WebTaskGrant? grant, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { return WebPreflightLocked(target, grant, false, null); }
        finally { _gate.Release(); }
    }

    internal async Task<WebStartPlan?> RevalidateWebStartAsync(WebStartTarget? target, WebTaskGrant? grant,
        string? digest, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { return WebPreflightLocked(target, grant, true, digest); }
        finally { _gate.Release(); }
    }

    // These async checks are advisory. Future admission must recheck under the SAME gate as Write,
    // then verify the actual Work objects in RunOwner.Start's beforeLaunch callback before dispatch.
    private WebStartPlan? WebPreflightLocked(WebStartTarget? target, WebTaskGrant? grant, bool starting, string? digest)
    {
        if (target == null || grant == null || !CurrentWebGrant(grant, target.Workspace, target.Epoch) || WebBusy ||
            _active.HasValue || _owner.ActiveBatch != null || _skyReview != null || _navigationStop != null ||
            _desktopPrompt != null || _manualGrant != null || _connectionRequest != null ||
            !WebId(target.Slot) || target.Channel != null && !WebChannel(target.Channel) ||
            target.ProfileVersion != _config.Version || target.TodayKey != DayKey || target.Revision < 0 ||
            starting && digest is not { Length: 64 }) return null;
        try
        {
            // LocalCalendar.Preflight reads independently. Pin both files so the effects inspected here
            // and the Host's real path, grant, executable and agent checks see exactly the same inputs.
            using var profile = _config.PinCurrent();
            var path = Path.Combine(_workspace.Root, "daily_orchestration.v2.json");
            Workspace.CheckPath(path);
            using var calendar = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var doc = _calendar.Read();
            var now = _clock.GetLocalNow();
            var today = DateOnly.FromDateTime(now.DateTime);
            if (doc.Revision != target.Revision || today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) != target.TodayKey)
                return null;
            var slots = doc.Resolve(today).Where(s => s.Id.Equals(target.Slot, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (slots is not [var slot] || slot.Id != target.Slot) return null;
            var planned = InspectWebQueues(target, grant, starting, doc, slot, today, _agent?.AllowShots == true,
                channel => _agent?.Require(channel).Check(channel));
            if (planned == null) return null;
            var checks = _calendar.Preflight(target.Slot, target.Revision, now, target.Channel, target.TodayKey);
            if (!WebChecksMatch(planned.Value.Queues, checks)) return null;
            var work = WebDigest(planned.Value.Expected);
            var actual = WebDigest(new { target, grant.DeviceId, grant.GrantId, calendar = SHA256.HashData(calendar), work });
            if (starting && digest != actual || target.TodayKey != DayKey || !CurrentWebGrant(grant, target.Workspace, target.Epoch))
                return null;
            return new(target, actual, planned.Value.Queues)
            {
                CheckedWork = starting ? work : null,
                // Claim can perform disk I/O. Revocation, expiration and midnight can occur during it.
                StillCurrent = starting ? () => !WebBusy && target.TodayKey == DayKey &&
                    target.ProfileVersion == _config.Version && CurrentWebGrant(grant, target.Workspace, target.Epoch) : null
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or
            UnauthorizedAccessException or ArgumentException or JsonException or NotSupportedException or OverflowException)
        {
            // No paths, arguments, account names, or exception messages cross this boundary.
            return null;
        }
    }

    internal static bool WebChecksMatch(ImmutableArray<WebQueuePlan> queues, QueueCheck[] checks) =>
        !queues.IsDefaultOrEmpty && checks.Length == queues.Length && checks.Select((check, i) =>
            check is { Problem: null, Steps: > 0, AgentWaitSeconds: 0 } && check.Channel == queues[i].Channel &&
            check.Steps == queues[i].Steps.Length).All(ok => ok);

    // Inspect the complete effective slot, never a paged/filtered projection. In particular do not
    // silently discard an enabled archived-only queue that LocalCalendar can skip for desktop use.
    internal static (ImmutableArray<WebQueuePlan> Queues, Work[] Expected)? InspectWebQueues(WebStartTarget target,
        WebTaskGrant grant, bool starting, CalendarDocument doc, CalendarSlot slot, DateOnly today, bool agentShots,
        Func<string, string?> generation)
    {
        if (slot.Id != target.Slot || slot.Queues.Any(q => !WebChannel(q.ChannelId)) ||
            slot.Queues.Select(q => q.ChannelId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != slot.Queues.Count) return null;
        var selected = slot.Queues.Where(q => q.Enabled && (target.Channel == null || target.Channel == q.ChannelId)).ToArray();
        if (selected.Length == 0) return null;
        var queues = ImmutableArray.CreateBuilder<WebQueuePlan>(selected.Length);
        var expected = new List<Work>();
        foreach (var queue in selected)
        {
            var channel = queue.ChannelId;
            var permission = WebPermission(grant, slot.Id, channel);
            if (permission is not { Preflight: true } || starting && !permission.Start || queue.Finish != SessionFinishModes.Keep ||
                channel != "" && agentShots) return null;
            var steps = ImmutableArray.CreateBuilder<WebStep>();
            var launches = new List<Launch>();
            WaitGuard? before = null;
            foreach (var entry in queue.Entries.Where(e => e.Enabled))
            {
                if (entry.TaskId == "")
                {
                    var first = entry.WaitTiming == WaitTimings.BeforeConnect;
                    if (entry.WaitSeconds is < 1 or > 3600 || (first ? steps.Count != 0 : entry.WaitTiming != WaitTimings.AfterConnect)) return null;
                    if (first) before = new(target.Revision, today, target.ProfileVersion);
                    steps.Add(new("", entry.WaitSeconds, first));
                    launches.Add(new(null, 0, entry.WaitSeconds, $"{(first ? "连接前等待" : "等待")} {entry.WaitSeconds} 秒", []));
                    continue;
                }
                // Initial allowlist: a workspace-authorized direct child process with no auxiliary
                // execution, timeout kill, external file monitoring, input, or session actions.
                var items = doc.Library.Where(t => t.Id.Equals(entry.TaskId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (!WebId(entry.TaskId) || items is not [var item] || item.Id != entry.TaskId || item.Archived ||
                    doc.Bindings.Any(b => b.TaskId.Equals(item.Id, StringComparison.OrdinalIgnoreCase) &&
                        b.ChannelId.Equals(channel, StringComparison.OrdinalIgnoreCase))) return null;
                var task = item.Task;
                if (!task.Enabled || task.TaskKind != TaskKinds.Script || task.IsLegacyMasTask || !task.HasScriptPath ||
                    task.PostTaskAction != SessionFinishModes.Keep || task.CloseGameOnScriptExit || task.WorkspaceCleanupPath != null ||
                    task.WaitMode != WaitModes.DirectProcess || task.TimeoutMinutes != 0 || task.TimeoutAction != TimeoutActions.KillAndContinue ||
                    task.EnableWatchdog || task.PreviewStallEnabled || task.PreviewStallForceStop || task.ExternalLogEnabled ||
                    task.UseArgs || task.Subtasks.Any(child => child == null || child.Enabled)) return null;
                steps.Add(new(item.Id, 0, false));
                launches.Add(new(task.ScriptPath, 0, 0, task.Name, []));
            }
            if (!steps.Any(step => step.TaskId != "")) return null;
            var current = channel == "" ? null : generation(channel);
            if (channel != "" && string.IsNullOrWhiteSpace(current)) return null;
            queues.Add(new(channel, steps.ToImmutable()));
            expected.Add(new("", slot.Id, "", launches, channel, current, null, Before: before));
        }
        return (queues.MoveToImmutable(), expected.ToArray());
    }

    // The claim token, command and batch are assigned after preflight. Check them separately and
    // bind them to the actual RunInfo. Every other Work/Launch field must equal the allowlisted plan.
    internal static WebRunBinding? BindWebRun(WebStartPlan? plan, Guid operation, string batch, IReadOnlyList<Work> works)
    {
        if (plan?.CheckedWork == null || operation == Guid.Empty || !WebGuid(batch) || plan.Queues.IsDefaultOrEmpty ||
            works.Count != plan.Queues.Length) return null;
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var work in works)
        {
            if (work == null || work.Batch != batch || !WebGuid(work.Claim) || !identities.Add(work.Claim) ||
                (work.Channel == "" ? work.Command != null : !WebGuid(work.Command) || !identities.Add(work.Command!)) ||
                work.Steps == null || work.Steps.Any(step => step == null || step.StallLive != null)) return null;
        }
        var normalized = works.Select(w => w with { Batch = "", Claim = "", Command = null }).ToArray();
        if (WebDigest(normalized) != plan.CheckedWork) return null;
        var channels = WebDigest(works.Select(w => new { w.Channel, w.Claim, CommandId = w.Command, w.Generation }));
        return plan.StillCurrent?.Invoke() == true ? new(plan.Target, operation, batch, channels) : null;
    }

    internal async Task<bool> WebStopPreflightAsync(WebStopTarget? target, WebTaskGrant? grant, WebRunBinding? binding,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { return WebStopLocked(target, grant, binding); }
        finally { _gate.Release(); }
    }

    // Only the caller holding _gate may act on true, using _owner.Stop(target.Batch, target.Channel).
    // No overload/default, normalization, or fallback to a batch-wide stop is permitted.
    private bool WebStopLocked(WebStopTarget? target, WebTaskGrant? grant, WebRunBinding? binding) =>
        target != null && grant != null && binding != null && CurrentWebGrant(grant, target.Workspace, target.Epoch) &&
        !WebBusy && _active is Guid operation && _entries.TryGetValue(operation, out var entry) &&
        WebStopMatches(target, grant, binding, operation, _owner.ActiveBatch, entry);

    internal static bool WebStopMatches(WebStopTarget target, WebTaskGrant grant, WebRunBinding binding,
        Guid active, string? ownerBatch, Entry entry)
    {
        var original = binding.Target;
        if (!WebChannel(target.Channel) || !WebGuid(target.Batch) || binding.Batch != target.Batch || ownerBatch != target.Batch ||
            original.Workspace != target.Workspace || original.Epoch != target.Epoch || active == Guid.Empty || active != binding.Operation ||
            entry is not { State: "running", Run: { State: "running", Finished: null, Channels: { Length: > 0 } channels } run } ||
            entry.ObjectId != target.Batch || entry.Revision != original.Revision || run.Operation != active || run.Batch != target.Batch ||
            run.Slot != original.Slot || original.Channel != null && original.Channel != target.Channel ||
            entry.Intent != new Command("start", active, original.Revision, original.Slot, Channel: original.Channel,
                Scope: original.TodayKey, Version: original.ProfileVersion) ||
            WebPermission(grant, run.Slot, target.Channel) is not { Stop: true } || channels.Any(c => c == null)) return false;
        return channels.Count(c => c.Channel == target.Channel && c.State == "running" && c.Finished == null) == 1 &&
            WebDigest(channels.Select(c => new { c.Channel, c.Claim, c.CommandId, c.Generation })) == binding.ChannelsDigest;
    }
}
