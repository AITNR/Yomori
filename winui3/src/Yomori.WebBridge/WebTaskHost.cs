using System.Collections.Immutable;
using Yomori.Contracts;
using Yomori.Lan;

namespace Yomori.WebBridge;

// Trusted inputs, never deserialized from the browser. A paired read session alone grants
// no task permissions. The authorizer supplies both snapshots on each access.
internal sealed record WebQueueGrant(string Slot, string Channel, bool Preflight = false, bool Start = false, bool Stop = false);
internal sealed record WebTaskGrant(Guid Workspace, Guid DeviceId, Guid Epoch, Guid GrantId,
    DateTimeOffset ExpiresAt, ImmutableArray<WebQueueGrant> Queues, CancellationToken Revoked);
internal sealed record BridgeTaskAccess(DeviceGrant Device, WebTaskGrant Grant)
{
    public override string ToString() => nameof(BridgeTaskAccess);
}

internal sealed record WebStartTarget(Guid Workspace, Guid Epoch, string TodayKey, long Revision,
    string ProfileVersion, string Slot, string? Channel);
internal sealed record WebStep(string TaskId, int WaitSeconds, bool BeforeConnect);
internal sealed record WebQueuePlan(string Channel, ImmutableArray<WebStep> Steps);
internal sealed record WebStartPlan(WebStartTarget Target, string Digest, ImmutableArray<WebQueuePlan> Queues)
{
    public override string ToString() => nameof(WebStartPlan);
}
internal sealed record WebStopTarget(Guid Workspace, Guid Epoch, string Batch, string Channel);
internal sealed record WebStopPlan(WebStopTarget Target, string Slot, Guid RunOperation);

// The adapter must recheck the digest or original active run under the Host writer gate
// before dispatch. Start uses Host's durable Operation journal. Stop has no such journal.
internal interface IWebTaskHost
{
    Task<WebStartPlan?> PreflightAsync(WebTaskGrant grant, WebStartTarget target, CancellationToken ct);
    Task<WebStopPlan?> CheckStopAsync(WebTaskGrant grant, WebStopTarget target, CancellationToken ct);
    Task<Reply> StartCheckedAsync(WebTaskGrant grant, WebStartPlan plan, Guid operation, CancellationToken ct);
    Task<Reply> StopCheckedAsync(WebTaskGrant grant, WebStopPlan plan, CancellationToken ct);
    Task<Reply> ReadOperationAsync(Guid epoch, Guid operation, CancellationToken ct);
    Task<Reply> ReadHistoryAsync(Guid epoch, int offset, CancellationToken ct);
    Task<Reply> ReadChannelAsync(WebStopTarget target, CancellationToken ct);
}

internal readonly record struct WebTaskIntent(Guid Generation, Guid Id);
internal sealed record WebTaskConfirmation(WebTaskIntent Intent, Guid Confirmation, Guid Operation,
    DateTimeOffset ExpiresAt, string Slot, ImmutableArray<WebQueuePlan> Queues, WebStopTarget? Stop)
{
    public override string ToString() => nameof(WebTaskConfirmation);
}
internal enum WebTaskState
{
    Denied, Checking, Rejected, Unknown, Running, StopRequested, Completed, Failed, Timeout, Stopped
}
internal sealed record WebTaskReceipt(Guid Operation, WebTaskState State, string? Batch = null);
