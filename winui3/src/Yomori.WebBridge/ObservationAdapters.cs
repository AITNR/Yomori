using Yomori.Lan;
using Yomori.WebCapture;
using Yomori.WebMedia;

namespace Yomori.WebBridge;

internal sealed class ObservationCaptureSource(DedicatedWindowCaptureRequest target, WebCaptureClock clock,
    IWebCaptureFrameSource source) : IWebObservationSource
{
    public CancellationToken Lost => source.Lost;
    private bool Current(CancellationToken stopped) => !stopped.IsCancellationRequested &&
        Lost.CanBeCanceled && !Lost.IsCancellationRequested && target.IsValid && source.Target == target;

    public async Task<bool> OpenAsync(CancellationToken stopped) => Current(stopped) &&
        await source.OpenAsync(stopped).ConfigureAwait(false) && Current(stopped);

    public async ValueTask<WebObservationH264?> ReadLatestAsync(CancellationToken stopped)
    {
        if (!Current(stopped)) return null;
        var frame = await source.ReadLatestAsync(stopped).ConfigureAwait(false);
        if (frame == null || !Current(stopped) || !frame.IsValid || frame.Width != target.Width || frame.Height != target.Height ||
            frame.TargetGeneration != target.TargetGeneration || frame.CaptureTimestampFrequency != clock.Frequency ||
            frame.CaptureTimestampTicks < clock.OriginTicks) return null;
        // Preserve both the original monotonic ticks for frame evidence and relative microseconds
        // for media pacing. The UTC timestamp in the window identity is never a capture clock.
        var delta = checked(frame.CaptureTimestampTicks - clock.OriginTicks);
        if (frame.CaptureTimestampUs != checked((long)((decimal)delta * 1_000_000m / clock.Frequency))) return null;
        return new(frame.TargetGeneration, frame.FrameSequence, frame.CaptureTimestampTicks, frame.CaptureTimestampUs,
            frame.Width, frame.Height, frame.KeyFrame, frame.AnnexB);
    }

    public Task<bool> ReleaseAsync() => source.ReleaseAsync();
}

// The trusted media implementation verifies the selected ICE pair before accepting an answer.
// Only the completed send result is a wire timestamp. Neither the clock nor an enqueue is a receipt.
internal sealed class ObservationMediaSender(IWebMediaSender media) : IWebObservationSender, IWebObservationDispatchEvidence
{
    public long LastMarkerWrittenAt => media.LastMarkerWrittenAt;
    public CancellationToken Lost => media.Lost;
    public Task<string?> CreateOfferAsync(CancellationToken stopped) => media.CreateOfferAsync(stopped);
    public Task<bool> AcceptAnswerAsync(string answerSdp, CancellationToken stopped) =>
        media.AcceptAnswerAsync(answerSdp, stopped);
    public Task<bool> PrepareMaskedAnswerAsync(string answerSdp, CancellationToken stopped) =>
        media.PrepareMaskedAnswerAsync(answerSdp, stopped);
    public Task<bool> ConfirmMaskedPortAsync(int port, CancellationToken stopped) =>
        media.ConfirmMaskedPortAsync(port, stopped);
    public ValueTask<uint?> SendH264Async(WebObservationH264 frame, CancellationToken stopped) =>
        media.SendH264Async(frame.AnnexB, frame.CaptureTimestampUs, frame.KeyFrame, stopped);
    public Task<bool> ReleaseAsync() => media.ReleaseAsync();
}
