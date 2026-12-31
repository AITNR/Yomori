namespace Yomori.Host;

// Serialized by HostState's gate. No authorization material is persisted or projected.
internal sealed record ManualGrant(Guid Token, int Peer, long Window, Guid Instance, Guid Lease, Guid Binding, long Started)
{
    internal bool Current(long now) => unchecked(now - Started) is >= 0 and < 60000;
    internal bool Matches(string? token, int peer, long window, Guid instance, Guid lease, Guid binding, long now) =>
        Current(now) && peer == Peer && window == Window && instance == Instance && lease == Lease && binding == Binding &&
        Guid.TryParseExact(token, "N", out var value) && value == Token;
}
