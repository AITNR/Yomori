using System.Diagnostics;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    // Never follow a channel name to a replacement client, even on the same agent.
    private sealed record FrameOrigin(string User, RdpEmbeddedClient Client, int Native, DirectGpuBridge Bridge,
        AgentSessionServer Server, string Generation, int Epoch, int Session)
    {
        internal bool Current(long luid) => Client.State == RdpClientState.Connected && Client.Session == Native &&
            ReferenceEquals(Client.DirectBridge, Bridge) && Bridge.WindowSessionActive &&
            (luid == 0 || Bridge.PreferredAdapterLuid == 0 || Bridge.PreferredAdapterLuid == luid) &&
            Server.CaptureEpoch(Generation) == Epoch && Server.CurrentWindowsSession(Generation) == Session;
    }

    private async Task<FrameOrigin> FrameOriginAsync(string id, string user, AgentSessionServer server, DirectGpuBridge bridge)
    {
        var generation = server.CurrentGeneration ?? throw new InvalidOperationException("MCP_DESKTOP_SESSION_CHANGED");
        using var host = Process.GetCurrentProcess();
        if (server.CaptureEpoch(generation) is not int epoch || server.CurrentWindowsSession(generation) is not int session ||
            session == host.SessionId) throw new InvalidOperationException("MCP_DESKTOP_SESSION_CHANGED");
        var client = await OnUiAsync(() => _desktop.GetSurfaceClient(id)).ConfigureAwait(false);
        if (client == null || client.Session <= 0) throw new InvalidOperationException("MCP_DESKTOP_SESSION_CHANGED");
        var origin = new FrameOrigin(user, client, client.Session, bridge, server, generation, epoch, session);
        await ValidateOriginAsync(id, origin, 0).ConfigureAwait(false);
        return origin;
    }

    private async Task ValidateOriginAsync(string id, FrameOrigin origin, long luid)
    {
        if (!origin.Current(luid) || !await OnUiAsync(() =>
        {
            var c = _desktop.Settings().Channels.SingleOrDefault(c => c != null && c.Id == id);
            return c != null && c.Enabled && c.IsConfigured && c.User == origin.User && RdpTargets.IsLocal(c.Host) &&
                _desktop.IsDirectGpuMode && ReferenceEquals(_desktop.GetSurfaceClient(id), origin.Client) &&
                ReferenceEquals(_desktop.FindExistingAgentServer(c), origin.Server);
        }).ConfigureAwait(false) || RdpSessionService.FindSession(origin.User) is not { IsActive: true } live ||
            live.Id != (uint)origin.Session || !origin.Current(luid))
            throw new InvalidOperationException("MCP_DESKTOP_SESSION_CHANGED");
    }
}
