namespace Yomori.Services;

// Shared by UI and MCP. A lease is held until cleanup/rollback has finished.
internal sealed class ScriptTransferGate : IDisposable
{
    private static ScriptTransferGate? _owner;
    private ScriptTransferGate(bool fromMcp) => _fromMcp = fromMcp;
    private readonly bool _fromMcp;
    internal static bool BlocksStart => Volatile.Read(ref _owner)?._fromMcp == true;
    internal static bool Busy => Volatile.Read(ref _owner) is not null;
    internal static ScriptTransferGate? TryEnter(bool fromMcp = false)
    {
        var lease = new ScriptTransferGate(fromMcp);
        return Interlocked.CompareExchange(ref _owner, lease, null) is null ? lease : null;
    }
    public void Dispose() => Interlocked.CompareExchange(ref _owner, null, this);
}
