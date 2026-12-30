using System.Threading;
using Yomori.Models;

namespace Yomori.Services;

// Preview-only WinUI integration. DecodeChecks links the RDP client without this partial.
public sealed partial class RdpEmbeddedClient
{
    internal RdpPreviewStallTap? StallPreview { get; private set; }

    // Observation doesn't attach a view, subscribe, resume decoding, or request a refresh.
    internal bool RequestStallSample(object owner, long now)
    {
        if (Volatile.Read(ref _frameConsumers) <= 0 || DecodePaused || State != RdpClientState.Connected) return false;
        (StallPreview ??= new(DiagnosticChannelId ?? string.Empty)).Request(owner, now);
        return true;
    }

    internal PreviewStallSample? TakeStallSample(object owner, long now) =>
        State == RdpClientState.Connected && !DecodePaused ? StallPreview?.Take(owner, now) : null;

    internal void ReportPreviewStallState(int revision, SurfaceStallState state)
        => StallPreview?.ReportState(revision, state);

    internal void CancelStallSample(object owner) => StallPreview?.Cancel(owner);
    internal int StallPreviewRevision => StallPreview?.Revision ?? 0;
}
