namespace Yomori.WebMedia;

// One inert handle per approved observation. The caller serializes operations and
// releases the handle even when negotiation fails or the lease is revoked.
public interface IWebMediaSender
{
    CancellationToken Lost { get; }
    // Raw Windows Stopwatch/QPC ticks for the last marker packet that was
    // actually written and passed the sender's final readiness check.
    long LastMarkerWrittenAt { get => 0; }
    Task<string?> CreateOfferAsync(CancellationToken stopped);
    // Existing explicit IPv4 host answer only. A masked answer never falls back to it.
    Task<bool> AcceptAnswerAsync(string answerSdp, CancellationToken stopped);
    // Preparation proves the transport only. The browser must independently confirm
    // its selected port on the same observation before the sender may emit media.
    Task<bool> PrepareMaskedAnswerAsync(string answerSdp, CancellationToken stopped) => Task.FromResult(false);
    Task<bool> ConfirmMaskedPortAsync(int port, CancellationToken stopped) => Task.FromResult(false);
    ValueTask<uint?> SendH264Async(ReadOnlyMemory<byte> annexB, long captureTimestampUs,
        bool keyFrame, CancellationToken stopped);
    Task<bool> ReleaseAsync();
}
