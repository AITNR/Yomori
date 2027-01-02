namespace Yomori.Contracts;

// Snapshot contains only identities. A signed envelope can be 1 MiB before base64 expansion.
public sealed record ScriptAdaptationAsset(int Revision, string PayloadHash, int Length);
public sealed record ScriptAdaptationState(bool Configured, bool Checking, string Correlation, string Message,
    ScriptAdaptationAsset? Library, ScriptAdaptationAsset? Icons);
public sealed record ScriptAdaptationPart(string Target, ScriptAdaptationAsset Asset, int Offset, byte[] Data)
{
    public const int ChunkBytes = 192 * 1024;
}
