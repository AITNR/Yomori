namespace Yomori.Services;

// Identity only: never create a listener or open a connection while checking admission.
internal static class ChannelControlTarget
{
    internal static string BareUserName(string? user)
    {
        var text = (user ?? string.Empty).Trim();
        var slash = text.LastIndexOf('\\');
        if (slash >= 0) text = text[(slash + 1)..];
        var at = text.IndexOf('@');
        return at > 0 ? text[..at] : text;
    }

    internal static CodexObservationGuard.Target Resolve(string id, string user, bool local, AgentSessionServer server) =>
        new(id, local ? BareUserName(user) : "", local ? server.CurrentWindowsSession(server.CurrentGeneration) : null, server);
}
