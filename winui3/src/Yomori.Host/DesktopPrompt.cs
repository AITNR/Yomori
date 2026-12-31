namespace Yomori.Host;

// Serialized by HostState. The target is immutable for the lifetime of this host.
internal sealed record DesktopPrompt(Guid Operation, int Peer, long Revision, long Started)
{
    internal bool Current(long now) => unchecked(now - Started) is >= 0 and < 60000;
    internal bool Matches(Guid operation, int peer, long revision, long now) =>
        Current(now) && operation == Operation && peer == Peer && revision == Revision;
}
