namespace Yomori.Lan;

public enum PairingAuditResult
{
    CodeIssued = 1, IssueDenied = 2, CodeExpired = 3, CodeLocked = 4,
    Pending = 5, ExchangeDenied = 6, Approved = 7, ApprovalDenied = 8,
    Rejected = 9, Revoked = 10, RevokeDenied = 11, LoggedOut = 12, LogoutDenied = 13,
    PendingExpired = 14, SessionExpired = 15, Superseded = 16, Stopped = 17,
    TasksGranted = 18, TasksDenied = 19, TasksRevoked = 20, TasksExpired = 21
}

// Neither identifier comes from a request. Before pairing there is no device to attribute.
public readonly record struct PairingAuditEntry(DateTimeOffset Time, Guid? DeviceId, int ChannelCount,
    Guid OperationId, PairingAuditResult Result);

public sealed partial class PairingSessionStore
{
    internal const int AuditCapacity = 256;
    private readonly Queue<PairingAuditEntry> _audit = new(AuditCapacity);

    // Called under the same lock as the transition. Never accept request text or an unverified ID.
    private void Record(PairingAuditResult result, Session? session = null, int? channelCount = null)
    {
        if (_audit.Count == AuditCapacity) _audit.Dequeue();
        _audit.Enqueue(new(_clock.GetUtcNow(), session?.Device.DeviceId, channelCount ?? session?.Device.Channels.Length ?? 0,
            Guid.NewGuid(), result));
    }

    // Local management only. Polling status and authorizing reads do not consume audit capacity.
    public PairingAuditEntry[] ReadAudit()
    {
        lock (_gate)
        {
            Expire();
            return _audit.ToArray();
        }
    }
}
