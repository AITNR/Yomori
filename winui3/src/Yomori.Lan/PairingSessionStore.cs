using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Yomori.Lan;

// The HTTP side has no API for issuing codes, granting access or listing other devices.
public interface IPairingSessionStore
{
    PairingTicket? Exchange(string code, string deviceName);
    DeviceGrant? Authorize(string? token);
    bool IsPending(string? token);
    bool Logout(string? token);
}

public sealed record PairingTicket(string Token, string Confirmation, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(PairingTicket);
}

public sealed record DeviceGrant(Guid DeviceId, string DeviceName, Guid Workspace, string[] Channels,
    DateTimeOffset ExpiresAt, CancellationToken Revoked);

public sealed record LanDevice(Guid DeviceId, string DeviceName, string? Confirmation, string[] Channels,
    DateTimeOffset ExpiresAt)
{
    public Guid? TaskGrantId { get; init; }
    public DateTimeOffset? TasksExpireAt { get; init; }
    public override string ToString() => $"Device {DeviceId:N}";
}

public sealed record PairingState(string? Code, DateTimeOffset? ExpiresAt, LanDevice[] Devices)
{
    public override string ToString() => nameof(PairingState);
}

// A single Bridge owns one store, bound to one desktop connection and Host epoch.
public sealed partial class PairingSessionStore : IPairingSessionStore, IDisposable
{
    private sealed class Session(LanDevice device)
    {
        public LanDevice Device = device;
        public readonly CancellationTokenSource Revoked = new();
        public TaskLease? Tasks;
        public Task Revocations = Task.CompletedTask;

        // CancelAsync flips the token immediately. Never run or wait on callbacks under _gate.
        public void Cancel(CancellationTokenSource source)
        {
            var callbacks = source.CancelAsync();
            Revocations = Revocations.IsCompletedSuccessfully ? callbacks : Task.WhenAll(Revocations, callbacks);
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly Guid _workspace;
    private readonly TimeProvider _clock;
    private string? _code;
    private DateTimeOffset? _expiresAt;
    private int _attempts;
    private bool _stopped;

    public PairingSessionStore(Guid workspace, TimeProvider? clock = null) : this(workspace, Guid.Empty, clock) { }

    internal PairingSessionStore(Guid workspace, Guid taskEpoch, TimeProvider? clock = null)
    {
        if (workspace == Guid.Empty) throw new ArgumentException(nameof(workspace));
        _workspace = workspace;
        _taskEpoch = taskEpoch;
        _clock = clock ?? TimeProvider.System;
        _expiry = _clock.CreateTimer(OnExpiry, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    private static string Digits(int size) => RandomNumberGenerator.GetInt32(size == 6 ? 1000000 : 10000)
        .ToString(size == 6 ? "D6" : "D4", CultureInfo.InvariantCulture);

    public PairingState IssueCode()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            Expire();
            foreach (var pending in _sessions.Where(p => p.Value.Device.Confirmation != null).ToArray())
                Remove(pending.Key, PairingAuditResult.Superseded);
            if (_sessions.Count >= 16)
            {
                Record(PairingAuditResult.IssueDenied);
                throw new InvalidOperationException("设备数量已达上限，请先撤销旧设备。");
            }
            _code = Digits(6);
            _attempts = 5;
            _expiresAt = _clock.GetUtcNow().AddMinutes(2);
            Record(PairingAuditResult.CodeIssued);
            return State();
        }
    }

    public PairingTicket? Exchange(string code, string deviceName)
    {
        lock (_gate)
        {
            Expire();
            if (_code == null || code is not { Length: 6 } || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(code), Encoding.UTF8.GetBytes(_code)))
            {
                var locked = _code != null && --_attempts == 0;
                if (locked) ClearCode();
                Record(locked ? PairingAuditResult.CodeLocked : PairingAuditResult.ExchangeDenied);
                return null;
            }
            if (string.IsNullOrWhiteSpace(deviceName) || deviceName.Length > 48 ||
                deviceName.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format))
            {
                Record(PairingAuditResult.ExchangeDenied);
                return null;
            }
            ClearCode();
            var ticket = new PairingTicket(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                Digits(4), _clock.GetUtcNow().AddMinutes(2));
            var session = new Session(new(Guid.NewGuid(), deviceName.Trim(), ticket.Confirmation, [], ticket.ExpiresAt));
            _sessions.Add(Digest(ticket.Token), session);
            Record(PairingAuditResult.Pending, session);
            return ticket;
        }
    }

    public bool Approve(Guid deviceId, string[]? channels)
    {
        lock (_gate)
        {
            Expire();
            var session = _sessions.Values.SingleOrDefault(s => s.Device.DeviceId == deviceId);
            // The workspace uses the empty string as the explicit local queue ID. An empty list grants none.
            if (session?.Device.Confirmation == null || channels == null || channels.Any(c => c == null || c.Length > 0 && string.IsNullOrWhiteSpace(c)))
            {
                Record(PairingAuditResult.ApprovalDenied, session);
                return false;
            }
            session.Device = session.Device with { Confirmation = null, Channels = channels.Distinct(StringComparer.Ordinal).ToArray(),
                ExpiresAt = _clock.GetUtcNow().AddHours(8) };
            ScheduleExpiry();
            Record(PairingAuditResult.Approved, session);
            return true;
        }
    }

    public DeviceGrant? Authorize(string? token)
    {
        lock (_gate)
        {
            Expire();
            if (token is not { Length: 64 } || !_sessions.TryGetValue(Digest(token), out var session) ||
                session.Device.Confirmation != null) return null;
            var device = session.Device;
            return new(device.DeviceId, device.DeviceName, _workspace, [.. device.Channels], device.ExpiresAt, session.Revoked.Token);
        }
    }

    public bool IsPending(string? token)
    {
        lock (_gate)
        {
            Expire();
            return token is { Length: 64 } && _sessions.TryGetValue(Digest(token), out var session) && session.Device.Confirmation != null;
        }
    }

    public bool Logout(string? token)
    {
        Task callbacks;
        lock (_gate)
        {
            Expire();
            if (token is not { Length: 64 } || Remove(Digest(token), PairingAuditResult.LoggedOut) is not { } removed)
            {
                Record(PairingAuditResult.LogoutDenied);
                return false;
            }
            callbacks = removed.Revocations;
        }
        return ConfirmRevocationAsync(callbacks, default).GetAwaiter().GetResult();
    }

    public bool Revoke(Guid deviceId) => RevokeAsync(deviceId, default).GetAwaiter().GetResult();

    internal async Task<bool> RevokeAsync(Guid deviceId, CancellationToken ct)
    {
        Task callbacks;
        lock (_gate)
        {
            Expire();
            var entry = _sessions.SingleOrDefault(p => p.Value.Device.DeviceId == deviceId);
            if (entry.Key == null)
            {
                Record(PairingAuditResult.RevokeDenied);
                return false;
            }
            Remove(entry.Key, entry.Value.Device.Confirmation != null ? PairingAuditResult.Rejected : PairingAuditResult.Revoked);
            callbacks = entry.Value.Revocations;
        }
        return await ConfirmRevocationAsync(callbacks, ct).ConfigureAwait(false);
    }

    public PairingState State()
    {
        lock (_gate)
        {
            Expire();
            return new(_code, _expiresAt, _sessions.Values.Select(s => s.Device with {
                Channels = [.. s.Device.Channels], TaskGrantId = s.Tasks?.Access.GrantId,
                TasksExpireAt = s.Tasks?.Access.ExpiresAt }).ToArray());
        }
    }

    private Session? Remove(string key, PairingAuditResult result)
    {
        if (!_sessions.Remove(key, out var session)) return null;
        ClearTasks(session, PairingAuditResult.TasksRevoked);
        session.Cancel(session.Revoked);
        Record(result, session);
        return session;
    }

    private void ClearCode() => (_code, _expiresAt) = (null, null);

    private void Expire()
    {
        var now = _clock.GetUtcNow();
        if (_expiresAt <= now)
        {
            ClearCode();
            Record(PairingAuditResult.CodeExpired);
        }
        foreach (var entry in _sessions.Where(p => p.Value.Device.ExpiresAt <= now).ToArray())
            Remove(entry.Key, entry.Value.Device.Confirmation != null
                ? PairingAuditResult.PendingExpired : PairingAuditResult.SessionExpired);
        foreach (var session in _sessions.Values)
            if (session.Tasks?.Access.ExpiresAt <= now) ClearTasks(session, PairingAuditResult.TasksExpired);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _stopped = true;
            _expiry.Dispose();
            ClearCode();
            foreach (var key in _sessions.Keys.ToArray()) Remove(key, PairingAuditResult.Stopped);
        }
    }
}
