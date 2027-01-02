namespace Yomori.Host;

// Serialized by HostState. The target is immutable for the lifetime of this host.
internal sealed record DesktopPrompt(Guid Operation, int Peer, long Revision, long Started,
    Guid Instance = default, string? Channel = null, string? Mode = null, string? Version = null)
{
    internal bool Current(long now) => unchecked(now - Started) is >= 0 and < 60000;
    internal bool Matches(Guid operation, int peer, long revision, long now, Guid instance = default,
        string? channel = null, string? mode = null, string? version = null) =>
        instance == Instance && channel == Channel && mode == Mode && version == Version &&
        Current(now) && operation == Operation && peer == Peer && revision == Revision;
}
