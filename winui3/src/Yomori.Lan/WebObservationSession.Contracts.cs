using System.Net;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("WebObservationSessionChecks")]
[assembly: InternalsVisibleTo("WebSignalingChecks")]

namespace Yomori.Lan;

// Trusted desktop only. No window identity, local decision or observation ID comes from the browser.
internal sealed record WebObservationPrompt(Guid ObservationId, Guid DeviceId, string DeviceName,
    Guid ConnectionId, Guid Workspace, Guid Epoch, string Channel, Guid TargetGeneration,
    string WindowTitle, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(WebObservationPrompt);
}

internal interface IWebObservationApproval
{
    Task<bool> ApproveAsync(WebObservationPrompt prompt, CancellationToken stopped);
    void Complete(Guid observationId, bool released);
}

// A stable snapshot of one already displayed window. Invalidate on any identity, binding,
// geometry, display lease or selected network change, even if no further frames arrive.
internal sealed record WebObservationWindow(Guid Workspace, Guid Epoch, string Channel, Guid TargetGeneration,
    string Title, int Width, int Height, bool DedicatedWindow, CancellationToken Invalidated)
{
    public override string ToString() => nameof(WebObservationWindow);
}

internal interface IWebObservationPlatform
{
    WebObservationWindow? Inspect(string channel);
    // Factories allocate inert handles. Acquire resources only in Open/CreateOffer so even a
    // partially successful or cancelled open has an owner that can confirm release.
    IWebObservationSource CreateSource(WebObservationWindow window, TimeProvider clock);
    IWebObservationSender CreateSender(Guid observationId, IPAddress local, IPAddress peer);
}

internal interface IWebObservationResource
{
    CancellationToken Lost { get; }
    // Called exactly once, after all in-flight calls have completed. Never use the cancelled
    // connection token for cleanup. False or an exception means release could not be verified.
    Task<bool> ReleaseAsync();
}

// CapturedAt is the original Host TimeProvider timestamp, never the time of encoding or dispatch.
internal sealed record WebObservationH264(Guid TargetGeneration, ulong Sequence, long CapturedAt,
    long CaptureTimestampUs, int Width, int Height, bool KeyFrame, ReadOnlyMemory<byte> AnnexB);

internal interface IWebObservationSource : IWebObservationResource
{
    Task<bool> OpenAsync(CancellationToken stopped);
    // Latest only. The returned access unit remains owned by this reader until the next read.
    ValueTask<WebObservationH264?> ReadLatestAsync(CancellationToken stopped);
}

internal interface IWebObservationSender : IWebObservationResource
{
    // One H.264 sendonly track. The explicit IPv4 path requires a verified host pair.
    Task<string?> CreateOfferAsync(CancellationToken stopped);
    Task<bool> AcceptAnswerAsync(string answerSdp, CancellationToken stopped);
    // Hidden candidates require proof of the authenticated peer-reflexive endpoint, then
    // comparison with the browser's selected port. Older implementations fail closed.
    Task<bool> PrepareMaskedAnswerAsync(string answerSdp, CancellationToken stopped) => Task.FromResult(false);
    Task<bool> ConfirmMaskedPortAsync(int port, CancellationToken stopped) => Task.FromResult(false);
    // Return the actual wire RTP timestamp only after sending this entire access unit, never on
    // enqueue. Observe cancellation at dispatch and discard any buffered frames on cancellation.
    ValueTask<uint?> SendH264Async(WebObservationH264 frame, CancellationToken stopped);
}
