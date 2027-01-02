namespace Yomori.Host;

// Serialized by HostState's gate. No authorization material is persisted or projected.
internal sealed record ManualGrant(Guid Token, int Peer, long Window, Guid Instance, Guid Lease, Guid Binding, long Started, string? MotionGeneration = null, int Sequence = 0)
{
    internal bool AcceptMotion(int? index, double x, double y) => MotionGeneration != null && index == Sequence + 1 &&
        x is >= -2048 and <= 2048 && y is >= -2048 and <= 2048 && x == (int)x && y == (int)y && (x != 0 || y != 0);
    internal bool Current(long now) => unchecked(now - Started) is >= 0 and < 60000;
    internal bool Matches(string? token, int peer, long window, Guid instance, Guid lease, Guid binding, long now) =>
        Current(now) && peer == Peer && window == Window && instance == Instance && lease == Lease && binding == Binding &&
        Guid.TryParseExact(token, "N", out var value) && value == Token;
}
