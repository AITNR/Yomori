using System;

namespace Yomori.Services;

/// <summary>Concrete resource shutdown; endpoint registration and close fences stay with the registry.</summary>
internal static class ChannelSessionRelease
{
    internal static void Close(AgentSessionGateway gateway)
    {
        CloseListener(gateway.Server);
        try { gateway.Dispose(); }
        catch (Exception error) { FailureLog.Write("agent-manager.close-gateway", error, gateway.Server.ChannelId, gateway.Port); }
    }

    internal static void CloseListener(AgentSessionServer server)
    {
        try { server.Dispose(); }
        catch (Exception error) { FailureLog.Write("agent-manager.close-listener", error, server.ChannelId, server.BoundPort); }
    }
}
