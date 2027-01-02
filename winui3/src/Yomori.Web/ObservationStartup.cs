using Yomori.Lan;

namespace Yomori.Web;

internal static class ObservationStartup
{
    // This optional final switch is only a hint to probe. Leave invalid or duplicate switches
    // for the strict key/value parser to reject and never pass it into ASP.NET configuration.
    internal static bool TakeHint(ref string[] args)
    {
        if (args is not [.., "--observation"] || args.Length % 2 == 0 ||
            Array.IndexOf(args, "--observation") != args.Length - 1) return false;
        args = args[..^1];
        return true;
    }

    internal static async Task<ObservationPipeClient?> ConnectAsync(bool hint, LanEndpointOptions endpoint, int bridgePid)
    {
        if (!hint) return null;
        ObservationPipeClient? client = null;
        try
        {
            client = new(endpoint, bridgePid);
            if (await client.IsAvailableAsync(CancellationToken.None).ConfigureAwait(false)) return client;
        }
        catch (Exception) { /* Optional component. Keep the verified read-only service available. */ }
        client?.Dispose();
        return null;
    }
}
