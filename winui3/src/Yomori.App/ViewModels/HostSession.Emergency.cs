using System.IO;
using Yomori.Contracts;

namespace Yomori.ViewModels;

internal sealed partial class HostSession
{
    // Never hold this lock across a pipe exchange. The regular gate still owns the journal and cursor.
    private readonly object _emergencySync = new();
    private long _connection;
    private long _interaction;
    internal long InteractionGeneration { get { lock (_emergencySync) return _interaction; } }
    private CancellationTokenSource _permissions = new();
    private int _revoking;
    private readonly HashSet<(long Connection, Guid? Run, Command Request)> _inFlight = [];

    internal CancellationToken PermissionReview
    {
        get { lock (_emergencySync) return _revoking == 0 ? _permissions.Token : new CancellationToken(true); }
    }

    internal void CancelPermissionReview()
    {
        CancellationTokenSource old;
        lock (_emergencySync) { ++_interaction; old = _permissions; _permissions = new(); }
        old.Cancel();
    }

    private async Task StartApprovedMcpAsync(IReadOnlyCollection<string> grants, McpGrant mcp, CancellationToken ct)
    {
        using var review = CancellationTokenSource.CreateLinkedTokenSource(ct, PermissionReview);
        await StartCoreAsync(true, grants, mcp, review.Token).ConfigureAwait(false);
    }

    private static int Access(string? mode) => mode switch { "write" => 2, "read" => 1, _ => 0 };

    private static Snapshot LimitAccess(Snapshot view, string mode)
    {
        if (view.Profile is not { Policy: { } policy } profile || Access(policy.Mcp) <= Access(mode)) return view;
        return view with { Profile = profile with
        {
            Policy = policy with { Mcp = mode, McpUntil = mode == "off" ? null : policy.McpUntil },
            Preferences = mode == "off" && profile.Preferences is { } prefs ? prefs with { ListeningMcpPort = null } : profile.Preferences
        } };
    }

    private void PublishConnection(State next)
    {
        CancellationTokenSource? retired = null;
        lock (_emergencySync)
        {
            var last = _state;
            var changed = last.View?.Position.Epoch != next.View?.Position.Epoch;
            if (changed || last.Online != next.Online) { ++_connection; ++_interaction; }
            // A confirmed shutdown and its subsequent authorized start share a review.
            bool cancel = last.Online && (changed || !next.Online && !_halted);
            if (!changed && last.View?.Profile?.Policy is { } prior && next.View is { } view)
            {
                // A read can have started before revoke-mcp. Grants can only decrease in this epoch.
                cancel |= Access(view.Profile?.Policy?.Mcp) < Access(prior.Mcp);
                next = next with { View = LimitAccess(view, prior.Mcp) };
            }
            if (cancel) { retired = _permissions; _permissions = new(); }
            next = PublishCountdowns(next);
            _state = next;
        }
        retired?.Cancel();
    }

    internal readonly record struct EmergencyTarget(Snapshot Basis, long Connection);

    internal EmergencyTarget EmergencyFor(Snapshot basis)
    {
        lock (_emergencySync)
        {
            var target = new EmergencyTarget(basis, _connection);
            RequireConnection(target);
            return target;
        }
    }

    private Snapshot RequireConnection(EmergencyTarget target)
    {
        var current = RequireOnline();
        if (target.Connection != _connection || target.Basis.Position.Epoch != current.Position.Epoch ||
            target.Basis.Profile?.Policy is not { } original || current.Profile?.Policy is not { } live ||
            original.HostPid != live.HostPid || original.Started != live.Started)
            throw new InvalidOperationException("后台连接已变化，请重新核对。");
        return current;
    }

    private static void CheckEmergency(Command command, Snapshot basis, Snapshot current, bool receipt = false)
    {
        if (command.Method == "revoke-mcp")
        {
            if (command.Target is "write" or "all" && command == new Command("revoke-mcp", Target: command.Target, Enabled: false) &&
                basis.Profile?.Policy?.Mcp is { } access && (access == "write" || access == "read" && command.Target == "all")) return;
        }
        else if (command.Method is "stop" or "stop-script" && basis.Active is { Finished: null } original &&
            (current.Active ?? (receipt ? current.Latest : null)) is { } live && (receipt || live.Finished == null) &&
            original.Operation == live.Operation && original.Batch == live.Batch &&
            !string.IsNullOrWhiteSpace(live.Batch) && command.Target == live.Batch)
        {
            static ChannelRun[] Lanes(RunInfo run) => run.Channels is { Length: > 0 } lanes ? lanes :
                [new(run.Channel, run.Claim, run.CommandId, run.Generation, run.State, run.ExitCode, run.Reason, run.Finished)];
            var lanes = Lanes(live);
            if (command.Channel == null && command == new Command("stop", Target: live.Batch) &&
                (receipt || lanes.Any(c => c.Finished == null))) return;
            if (command.Channel is { } id &&
                Lanes(original).SingleOrDefault(c => c.Channel == id) is { Finished: null } before &&
                lanes.SingleOrDefault(c => c.Channel == id) is { } lane && (receipt || lane.Finished == null) &&
                before.Claim == lane.Claim && before.Generation == lane.Generation && before.CommandId == lane.CommandId)
            {
                if (command == new Command("stop", Target: live.Batch, Channel: id)) return;
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(lane.CommandId) &&
                    (receipt || lane.State is "running" or "paused" or "uncertain") && before.State is "running" or "paused" or "uncertain" &&
                    command == new Command("stop-script", Target: live.Batch, Channel: id, Name: lane.CommandId, Enabled: true)) return;
            }
        }
        throw new InvalidOperationException("停止或撤权的请求与原目标不符，请重新核对。");
    }

    internal async Task<Reply> SendEmergencyAsync(Command command, EmergencyTarget target, CancellationToken ct = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        var token = stop.Token;
        var revoke = command.Method == "revoke-mcp";
        var epoch = target.Basis.Position.Epoch;
        var key = (target.Connection, revoke ? null : target.Basis.Active?.Operation, command);
        CancellationTokenSource? retired = null;
        lock (_emergencySync)
        {
            token.ThrowIfCancellationRequested();
            var current = RequireConnection(target);
            Validate(command, current);
            CheckEmergency(command, target.Basis, current);
            if (!_inFlight.Add(key)) throw new InvalidOperationException("原请求仍在等待回执，请核对当前状态。");
            if (revoke)
            {
                ++_revoking;
                retired = _permissions;
                _permissions = new();
            }
        }
        try
        {
            retired?.Cancel();
            token.ThrowIfCancellationRequested();
            lock (_emergencySync) CheckEmergency(command, target.Basis, RequireConnection(target));
            // HostClient verifies the peer and reply ID. Never attach, retry or advance the poll cursor here.
            var reply = await Endpoint.SendAsync(command, epoch, token).ConfigureAwait(false);
            lock (_emergencySync)
            {
                token.ThrowIfCancellationRequested();
                var current = RequireConnection(target);
                if (reply.Position.Epoch != epoch || reply.Position.Sequence < target.Basis.Position.Sequence ||
                    reply.Error?.Code is "resync" or "closing" or "auto-exit")
                    throw new InvalidDataException("已无法确认原后台的回执。");
                if (!revoke) CheckEmergency(command, target.Basis, current, receipt: true);
                if (reply.Error != null) return reply;
                if (!revoke)
                {
                    if (reply.ObjectId != command.Target) throw new InvalidDataException("停止回执与批次不符。");
                    return reply;
                }
                if (reply.ObjectId is not ("off" or "read") || command.Target == "all" && reply.ObjectId != "off")
                    throw new InvalidDataException("未确认后台已撤销原授权。");
                _state = _state with { View = LimitAccess(current, reply.ObjectId) };
            }
            _post(() => { if (Connected) Changed?.Invoke(); });
            return reply;
        }
        finally
        {
            lock (_emergencySync)
            {
                _inFlight.Remove(key);
                if (revoke) --_revoking;
            }
        }
    }
}
