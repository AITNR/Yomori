using Yomori.Lan;
using Yomori.Transport;
using Yomori.WebBridge;

namespace Yomori.Web;

// Require both the locally verified observation service and the Bridge decision from the
// same response. A channel, Host flag or task permission alone never exposes a media action.
internal sealed class WebMediaProjection(LanEndpointOptions endpoint, IObservationService? observation = null)
{
    internal BridgeMediaScope? Scope(BridgeResponse response)
    {
        if (observation == null || response.Status is not ("paired" or "ok") ||
            response.Media is not { } scope || response.Grant is not { } grant ||
            grant.Workspace != endpoint.Workspace || scope.Epoch != endpoint.Epoch || scope.DeviceId == Guid.Empty ||
            scope.DeviceId != grant.DeviceId || grant.ExpiresAt <= DateTimeOffset.UtcNow ||
            !grant.Channels.Any(id => Allows(scope, id))) return null;
        return scope;
    }

    private static bool Allows(BridgeMediaScope scope, string channel) =>
        ObservationWire.Channel(channel) && (scope.Channel == null || scope.Channel == channel);

    private static WebCapabilities Flags(BridgeMediaScope scope) => new(new(true), scope.Input ? new(true) : null);

    internal object Status(BridgeResponse response)
    {
        bool ready = response.Status is "ready" or "paired" or "pending", paired = response.Status == "paired",
            pending = response.Status == "pending";
        if (paired && Scope(response) is { } scope)
            return new { ready, paired, pending, capabilities = Flags(scope) };
        return new { ready, paired, pending };
    }

    internal WebSnapshot Snapshot(BridgeResponse response)
    {
        var snapshot = response.Snapshot!;
        var scope = response.Status == "ok" && snapshot.Position.Epoch == endpoint.Epoch ? Scope(response) : null;
        if (scope == null && snapshot.Capabilities == null && snapshot.Channels.All(c => c.Capabilities == null))
            return snapshot;
        var flags = scope == null ? null : Flags(scope);
        var channels = snapshot.Channels.Select(channel =>
        {
            bool allowed = scope != null && channel.Enabled && channel.Online && Allows(scope, channel.Id) &&
                response.Grant!.Channels.Contains(channel.Id, StringComparer.Ordinal);
            return channel with { Capabilities = allowed ? flags : null };
        }).ToArray();
        return snapshot with { Channels = channels, Capabilities = channels.Any(c => c.Capabilities != null) ? flags : null };
    }
}
