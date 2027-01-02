using System.Text.Json.Serialization;
using Yomori.Contracts;
using Yomori.Lan;

namespace Yomori.WebBridge;

public static class WebBridgePipe
{
    public const int Version = 2;
    public static string Name(Guid workspace, string serverDirectory)
    {
        var host = Yomori.Transport.LocalPipe.Name(workspace, serverDirectory);
        return "Yomori.WebBridge." + host["Yomori.Host.".Length..];
    }
}

public sealed record BridgeHello(Guid Workspace, int Version, string Build);
public sealed record BridgeRequest(Guid Id, string Method, string? Token = null, string? DeviceName = null, string? Code = null,
    Guid Epoch = default, long Sequence = 0, string? Batch = null, int Offset = 0,
    BridgeTaskInput? TaskInput = null, Guid Operation = default)
{
    public override string ToString() => nameof(BridgeRequest);
}
public sealed record BridgeGrant(Guid DeviceId, string DeviceName, Guid Workspace, string[] Channels, DateTimeOffset ExpiresAt);
public sealed record BridgeResponse(Guid Id, string Status, string? Error = null, BridgeGrant? Grant = null,
    PairingTicket? Ticket = null, WebSnapshot? Snapshot = null, Change[]? Changes = null, WebRun[]? History = null,
    WebActivity[]? Activity = null, WebLogLine[]? Lines = null, bool More = false,
    WebPermissions? Permissions = null, WebConfirmation? Confirmation = null, WebReceipt? Receipt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BridgeMediaScope? Media = null);

// Bridge-only availability for this grant. Never a lease or a desktop approval.
public sealed record BridgeMediaScope(Guid Epoch, Guid DeviceId, string? Channel, bool Input);
public sealed record WebCapability(bool Enabled);
public sealed record WebCapabilities(WebCapability Observation,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WebCapability? Input = null);

// The medium-integrity Web process can name a target or consume an existing confirmation.
// Desktop approvals, Host commands, profile contents and plan digests never cross this boundary.
public sealed record BridgeTaskInput(Guid Generation, Guid Intent, string? Channel = null,
    string? Slot = null, string? TodayKey = null, long? Revision = null, string? ProfileVersion = null,
    Guid? Confirmation = null, BridgeEdit? Edit = null)
{
    public override string ToString() => nameof(BridgeTaskInput);
}
public sealed record BridgeEdit(string Scope, string Action, string? TaskId, int? Index,
    int? Destination, bool? Enabled, Guid? Original);
public sealed record WebPermissions(Guid? Generation, Guid Epoch, DateTimeOffset? ExpiresAt,
    WebControlPermission[] Control, WebEditPermission[] Arrangement, long? Revision, string? TodayKey, string? ProfileVersion);
public sealed record WebControlPermission(string Slot, string Channel, bool Preflight, bool Start, bool Stop);
public sealed record WebEditPermission(string Scope, string Slot, string Channel, string[] TaskIds,
    bool Move, bool Toggle, bool Undo, WebEditableEntry[] Entries);
public sealed record WebEditableEntry(int Index, string TaskId, bool Enabled);
public sealed record WebConfirmation(Guid Generation, Guid Intent, Guid Confirmation, Guid Operation,
    DateTimeOffset ExpiresAt, string Slot, WebPlannedQueue[] Queues, string? Batch, string? Channel)
{
    public override string ToString() => nameof(WebConfirmation);
}
public sealed record WebPlannedQueue(string Channel, WebPlannedStep[] Steps);
public sealed record WebPlannedStep(string TaskId, int WaitSeconds, bool BeforeConnect);
public sealed record WebReceipt(Guid Operation, string State, string? Batch = null, long? Revision = null);

public sealed record WebCursor(Guid Epoch, long Sequence);
public sealed record WebTask(string Id, string Name, bool Enabled);
public sealed record WebChannel(string Id, string Name, bool Enabled, bool Online, string Readiness,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WebCapabilities? Capabilities = null);
public sealed record WebQueue(string Channel, string[] Tasks);
public sealed record WebSlot(string Id, string? Time, string[] Tasks, string[] Channels, WebQueue[] Queues);
public sealed record WebChannelRun(string Channel, string State, int? ExitCode, string? Reason, DateTimeOffset? Finished);
public sealed record WebRun(string Batch, string Slot, string State, DateTimeOffset Started, DateTimeOffset? Finished,
    int? ExitCode, string? Reason, WebChannelRun[] Channels);
public sealed record WebActivity(string Channel, int Index, string Name, string State, DateTimeOffset At, long? DurationMs, int? ExitCode);
public sealed record WebLogLine(string Channel, string Task, string Text, string Kind, string Time);
public sealed record WebSnapshot(WebCursor Position, DateTimeOffset ServerTime, long Revision, bool Automatic, bool Maintenance,
    string? Warning, string? TodayKey, int Unread, WebTask[] Tasks, WebSlot[] Today, WebChannel[] Channels,
    WebRun? Active, WebRun? Latest,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WebCapabilities? Capabilities = null);

internal static class WebReadCapabilities
{
    internal static readonly string[] Required =
        ["snapshot", "changes", "history", "activity", "paired-build"];
}
