namespace Yomori.Modules.Extensions;

// Only source-defined, non-payload stages. No static observer or host dependency.
internal enum ExtensionTraceStage
{
    OpenRoot,
    OpenDirectory,
    ReadManifestCandidate,
    ReadJson,
    CaptureIdentifier,
    Discover,
    Check,
    ReadCandidate,
}

// Scope is one reader/scan; no trace object is persisted or exposed through snapshots.
internal sealed class ExtensionTraceSink(Action<ExtensionTraceStage> notify)
{
    internal void Report(ExtensionTraceStage stage)
    {
        try { notify(stage); }
        catch
        {
            // Optional diagnostics cannot replace the real rejection, cancellation or cleanup.
            // A failing diagnostics sink must not recursively report itself.
        }
    }
}
