using System.Text.Json;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private volatile WorkspaceDelegation _delegation = new();
    private bool MayDelegate => SkyConfigured && McpMode == "write" && LocalLiveAvailable;
    private void RevokeDelegation()
    {
        if (_skyReview?.Delegated == true) EndSkyReview("revoked");
        _delegation.Revoke();
        _delegation = new();
    }

    private async Task<(object, bool)> DelegateAsync(Guid caller, JsonElement args, bool write, CancellationToken ct)
    {
        static (object, bool) Denied() => (new { error = "unavailable" }, true);
        if (!write) return Denied();
        await _gate.WaitAsync(ct);
        try
        {
            ExpireSkyReview();
            if (!MayDelegate) return Denied();
            var target = _skyReview is { Delegated: true, Viewer.Channel: { } channel } live
                ? new WorkspaceDelegation.Target(channel, live.Desktop ? "desktop" : "window", live.Code, live.Started) : null;
            var value = _delegation.Execute(caller, args, target == null ? [] : [target],
                available: target != null && _skyReview?.Approved == false, input: AllowInput);
            ExpireSkyReview();
            return value == null ? Denied() : (value, false);
        }
        finally { _gate.Release(); }
    }

    private Reply LocalInstruction(Guid id, Command c, int peer)
    {
        Reply Denied() => Failure(id, "denied", "sky", "委派已停止或目标发生变化。", "重新核对窗口和操作编号。");
        ExpireSkyReview();
        if (_skyReview is not { Delegated: true, Viewer: { } viewer } live || peer != live.Peer || !MayDelegate ||
            c != new Command("sky-live-instruction", Target: live.Code.ToString("N"), Name: c.Name, Enabled: c.Enabled,
                Channel: viewer.Channel, Instance: viewer.Instance, Lease: viewer.Lease, Binding: viewer.Binding,
                ViewerWindow: viewer.ViewerWindow, Child: c.Child, FromChannel: c.Name == "ack" ? c.FromChannel : null)) return Denied();
        var op = _delegation.ActiveOperation;
        if (c.Name == "preview" && !live.Approved && c.Enabled == null && c.Child == null)
        {
            if (op == Guid.Empty) return new(id, Position, ObjectId: "waiting");
            if (_delegation.Preview(op, live.Code) is not { } preview) return Denied();
            return new(id, Position, Instruction: new(op, preview.Request, preview.Text, preview.Strategy));
        }
        if (!live.Approved || op == Guid.Empty || c.Child != op.ToString("N") || !_delegation.Running(live.Code)) return Denied();
        if (c.Name == "take" && c.Enabled == null && c.FromChannel == null)
        {
            var next = _delegation.Take(op, live.Code);
            return new(id, Position, Instruction: next == null ? null : new(op, next.Request, next.Text, next.Strategy));
        }
        if (c.Name == "ack" && c.Enabled is bool sent && Guid.TryParseExact(c.FromChannel, "N", out var request) &&
            _delegation.Acknowledge(op, live.Code, request, sent)) return new(id, Position);
        return Denied();
    }
}
