namespace Yomori.Services;

// Shared by transfers, local script settings, and MCP until cleanup/rollback has finished.
internal sealed class ScriptTransferGate : IDisposable
{
    private static ScriptTransferGate? _owner;
    private ScriptTransferGate(bool blocksStart) => _blocksStart = blocksStart;
    private readonly bool _blocksStart;
    internal static bool BlocksStart => Volatile.Read(ref _owner)?._blocksStart == true;
    internal static bool Busy => Volatile.Read(ref _owner) is not null;
    internal static ScriptTransferGate? TryEnter(bool fromMcp = false) => TryAcquire(blocksStart: fromMcp);
    internal static ScriptTransferGate? TryEnterSettingsWrite() => TryAcquire(blocksStart: true);

    private static ScriptTransferGate? TryAcquire(bool blocksStart)
    {
        var lease = new ScriptTransferGate(blocksStart);
        return Interlocked.CompareExchange(ref _owner, lease, null) is null ? lease : null;
    }
    public void Dispose() => Interlocked.CompareExchange(ref _owner, null, this);
}
