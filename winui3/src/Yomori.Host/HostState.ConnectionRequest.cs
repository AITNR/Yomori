using System.Text.Json;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    // An invitation cannot create a graphics worker or confirm a connection. Only the
    // trusted viewer may claim it and complete the usual local confirmation flow.
    private sealed record ConnectionRequest(Guid Caller, Guid Request, Guid Review, string Channel, string Mode,
        bool Disconnect, string Version, long Revision, Guid Instance, long Started, int Peer = 0, Guid Prompt = default);
    private ConnectionRequest? _connectionRequest;
    private readonly List<(ConnectionRequest Request, string Phase, long Ended)> _connectionReceipts = [];
    private void FinishConnectionRequest(string phase)
    {
        if (_connectionRequest is not { } pending) return;
        if (pending.Prompt != Guid.Empty && _desktopPrompt?.Operation == pending.Prompt) _desktopPrompt = null;
        _connectionReceipts.Add((pending, phase, Environment.TickCount64));
        _connectionRequest = null;
    }
    private bool CanInvite => McpMode == "write" && SkyConfigured && !ShuttingDown && !_blocked && !_maintenance &&
        !_config.WizardPending && !_active.HasValue && !_inputOperation.HasValue && _manualGrant == null &&
        _skyReview == null && !_repairOperation.HasValue && !_packages.Busy;
    private void CheckInvitation()
    {
        if (_connectionRequest is not { } invite) return;
        if (Environment.TickCount64 - invite.Started is < 0 or >= 60000) FinishConnectionRequest("expired");
        else if (!CanInvite || invite.Version != _config.Version || invite.Revision != _calendar.Revision ||
            invite.Prompt != Guid.Empty && _desktopPrompt?.Operation != invite.Prompt) FinishConnectionRequest("revoked");
    }
    private static object ConnectionStatus(ConnectionRequest invite, string phase) => new
    {
        phase, review = invite.Review.ToString("N"), disconnect = invite.Disconnect,
        expires_in_ms = phase == "pending_local_confirmation" ? Math.Max(0, 60000 - (Environment.TickCount64 - invite.Started)) : 0
    };
    private (object, bool) ConnectionCall(Guid caller, JsonElement args)
    {
        if (caller == Guid.Empty || !SkyConfigured || !args.TryGetProperty("action", out var a) || a.ValueKind != JsonValueKind.String)
            throw new ArgumentException();
        var action = a.GetString();
        var count = args.EnumerateObject().Count();
        string Read(string name) => args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String &&
            v.GetString() is { Length: > 0 and <= 64 } text && !text.Any(char.IsControl) ? text : throw new ArgumentException();
        var key = Read(action == "request" ? "request" : "review");
        if (!Guid.TryParseExact(key, "N", out var id) || id == Guid.Empty || key != id.ToString("N")) throw new ArgumentException();
        var channel = "";
        var mode = "";
        bool disconnect = false;
        if (action == "request")
        {
            channel = Read("channel");
            mode = Read("mode");
            if (count != 5 || mode is not ("mstscax" or "mstscax_capture" or "embedded" or "direct_gpu") ||
                !args.TryGetProperty("disconnect", out var flag) || flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ArgumentException();
            disconnect = flag.GetBoolean();
        }
        else if (count != 2 || action is not ("status" or "cancel")) throw new ArgumentException();
        static (object, bool) Denied() => (new { error = "unavailable" }, true);
        bool Matches(ConnectionRequest item) => item.Caller == caller && (action == "request" ? item.Request == id : item.Review == id);
        bool Same(ConnectionRequest item) => action != "request" || (item.Channel == channel && item.Mode == mode && item.Disconnect == disconnect);
        CheckInvitation();
        _connectionReceipts.RemoveAll(entry => Environment.TickCount64 - entry.Ended >= 300000);
        foreach (var entry in _connectionReceipts)
            if (Matches(entry.Request)) return Same(entry.Request) ? (ConnectionStatus(entry.Request, entry.Phase), false) : Denied();
        if (_connectionRequest is { } current)
        {
            if (!Matches(current) || !Same(current)) return Denied();
            if (action != "cancel") return (ConnectionStatus(current, "pending_local_confirmation"), false);
            FinishConnectionRequest("cancelled");
            return (ConnectionStatus(current, "cancelled"), false);
        }
        if (action != "request" || !CanInvite || _connectionReceipts.Count >= 64) return Denied();
        _config.CheckCurrent();
        try
        {
            var target = _config.Target(channel, mode);
            var existing = _surfaces.Values.SingleOrDefault(s => s.Target.Channel == channel);
            if (existing != null && existing.Target != target || (disconnect ? existing == null : existing != null && existing.View.State != "ready")) return Denied();
            _connectionRequest = new(caller, id, Guid.NewGuid(), channel, mode, disconnect, target.Version,
                _calendar.Revision, existing?.Instance ?? Guid.Empty, Environment.TickCount64);
            return (ConnectionStatus(_connectionRequest, "pending_local_confirmation"), false);
        }
        catch (InvalidOperationException) { return Denied(); }
    }
    private bool InviteMatches(Command c, int peer, bool disconnect)
    {
        CheckInvitation();
        return _connectionRequest is { } invite && invite.Peer == peer && peer > 0 && invite.Disconnect == disconnect &&
            invite.Review.ToString("N") == c.Target && invite.Channel == c.Channel && invite.Mode == c.Name &&
            invite.Version == c.Version && invite.Revision == c.Revision && invite.Instance == c.Instance;
    }
    private Reply ClaimConnection(Guid id, Command c, int peer)
    {
        CheckInvitation();
        if (_connectionRequest is not { } invite || peer <= 0 || invite.Peer != 0 && invite.Peer != peer ||
            invite.Channel != c.Channel || invite.Mode != c.Name || invite.Revision != c.Revision || invite.Version != c.Version ||
            c.Instance == Guid.Empty || invite.Instance != Guid.Empty && invite.Instance != c.Instance ||
            invite.Prompt != Guid.Empty || c.Operation != Guid.Empty)
            return Failure(id, "unavailable", "graphics", "没有可核对的外部申请。", "请核对通道、模式与申请时限。");
        _connectionRequest = invite with { Peer = peer, Instance = c.Instance };
        return new(id, Position, ObjectId: (invite.Disconnect ? "disconnect:" : "connect:") + invite.Review.ToString("N"));
    }
}
