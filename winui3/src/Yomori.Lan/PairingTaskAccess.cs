using Yomori.Contracts;

namespace Yomori.Lan;

public sealed partial class PairingSessionStore
{
    private sealed class TaskLease(WebTaskAccess access)
    {
        public WebTaskAccess Access { get; } = access;
        public CancellationTokenSource Revoked { get; } = new();
        public int ChannelCount { get; } = access.Control.Select(q => q.Channel)
            .Concat(access.Arrangement.Select(q => q.Channel)).Distinct(StringComparer.Ordinal).Count();
    }

    private readonly Guid _taskEpoch;
    private readonly ITimer _expiry;

    // Polling may pause while a confirmation is in flight. Notify holders even without a new request.
    private void ScheduleExpiry()
    {
        DateTimeOffset? next = _sessions.Values.Where(s => s.Device.Confirmation == null)
            .Min(s => (DateTimeOffset?)(s.Tasks?.Access.ExpiresAt ?? s.Device.ExpiresAt));
        var delay = next - _clock.GetUtcNow();
        _expiry.Change(delay == null ? Timeout.InfiniteTimeSpan :
            delay.Value < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : delay.Value, Timeout.InfiniteTimeSpan);
    }

    private void OnExpiry(object? state)
    {
        lock (_gate)
        {
            if (_stopped) return;
            Expire();
            ScheduleExpiry();
        }
    }

    // The Bridge registers the Host's revocation event on the original token. A completed
    // management reply must mean that all such callbacks have finished, even on replacement.
    private static async Task<bool> ConfirmRevocationAsync(Task callbacks, CancellationToken ct)
    {
        try { await callbacks.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { throw new InvalidDataException("无法确认权限撤销。"); }
        return true;
    }

    internal bool GrantTasks(Guid deviceId, ReadOnlyMemory<byte> data) =>
        GrantTasksAsync(deviceId, data, default).GetAwaiter().GetResult();

    internal async Task<bool> GrantTasksAsync(Guid deviceId, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        Task callbacks;
        lock (_gate)
        {
            Expire();
            var session = _sessions.Values.SingleOrDefault(s => s.Device.DeviceId == deviceId);
            if (_stopped || _taskEpoch == Guid.Empty || session == null || session.Device.Confirmation != null ||
                data.Length > LanControlPipe.MaxTaskAccessBytes ||
                !WebTaskAccess.TryRead(data, _clock.GetUtcNow(), out var access) ||
                access.Workspace != _workspace || access.Epoch != _taskEpoch || access.DeviceId != deviceId ||
                access.ExpiresAt > session.Device.ExpiresAt)
            {
                Record(PairingAuditResult.TasksDenied, session);
                return false;
            }

            // Even an identical re-approval gets a fresh identity, allocated by the session owner.
            var lease = new TaskLease(access with { GrantId = Guid.NewGuid() });
            var policy = new WebTaskAccessPolicy(_workspace, deviceId, _taskEpoch, session.Device.ExpiresAt,
                [.. session.Device.Channels], session.Revoked.Token, lease.Access, lease.Revoked.Token, _clock);
            // TryRead validated every row. Reject the entire proposal if any channel is outside this pairing.
            if (access.Control.Any(q => !policy.CanRead(q.Channel)) ||
                access.Arrangement.Any(q => !policy.CanRead(q.Channel)) || access.ExpiresAt <= _clock.GetUtcNow())
            {
                lease.Revoked.Dispose();
                Record(PairingAuditResult.TasksDenied, session);
                return false;
            }
            ClearTasks(session, PairingAuditResult.TasksRevoked);
            callbacks = session.Revocations;
            session.Tasks = lease;
            ScheduleExpiry();
            Record(PairingAuditResult.TasksGranted, session, lease.ChannelCount);
        }
        return await ConfirmRevocationAsync(callbacks, ct).ConfigureAwait(false);
    }

    internal (WebTaskAccess Access, CancellationToken Revoked)? AuthorizeTasks(DeviceGrant device)
    {
        lock (_gate)
        {
            Expire();
            if (_stopped || device == null || device.Workspace != _workspace || device.Revoked.IsCancellationRequested)
                return null;
            var session = _sessions.Values.SingleOrDefault(s => s.Device.DeviceId == device.DeviceId);
            if (session?.Tasks is not { } lease || !session.Revocations.IsCompletedSuccessfully ||
                session.Revoked.Token != device.Revoked ||
                session.Device.ExpiresAt != device.ExpiresAt || device.Channels == null ||
                !session.Device.Channels.SequenceEqual(device.Channels) || lease.Access.ExpiresAt <= _clock.GetUtcNow())
                return null;
            return (lease.Access, lease.Revoked.Token);
        }
    }

    internal bool RevokeTasks(Guid deviceId) => RevokeTasksAsync(deviceId, default).GetAwaiter().GetResult();

    internal async Task<bool> RevokeTasksAsync(Guid deviceId, CancellationToken ct)
    {
        Task callbacks;
        lock (_gate)
        {
            Expire();
            var session = _sessions.Values.SingleOrDefault(s => s.Device.DeviceId == deviceId);
            if (session?.Tasks == null) return false;
            ClearTasks(session, PairingAuditResult.TasksRevoked);
            callbacks = session.Revocations;
        }
        return await ConfirmRevocationAsync(callbacks, ct).ConfigureAwait(false);
    }

    private void ClearTasks(Session session, PairingAuditResult reason)
    {
        if (session.Tasks is not { } old) return;
        session.Tasks = null;
        session.Cancel(old.Revoked);
        Record(reason, session, old.ChannelCount);
    }
}
