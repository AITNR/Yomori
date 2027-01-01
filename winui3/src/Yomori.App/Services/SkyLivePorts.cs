namespace Yomori.Services;

// The media loop must never infer input permission from a valid video frame.
internal interface ISkyLiveControl
{
    bool AtLimit { get; }
    string? SampleBlock { get; }
    bool CanSample { get; }
    SkyZeroRead? InFlight { get; }
    bool NeedsRefresh { get; }
    bool ReleaseOnChange { get; }
    bool AwaitingDestination { get; }
    bool AwaitingReleasedFrame { get; }
    bool ObserveOnly { get; }
    int Confirmed { get; }
    int Writes { get; }
    int Reports { get; }
    int Dispatched { get; }
    int ReleasedReports { get; }
    SkyStageTimings? Timings { get; set; }
    Task<SkySampleGate.Lease> ReadAsync(CancellationToken token);
    void EndRound();
    Task OpenAsync(CancellationToken ct);
    Task CloseAsync();
    void NoFrame();
    void Sent(int width, int height);
    Task ReleaseAsync(CancellationToken ct);
    Task AwaitDestinationAsync(CancellationToken ct);
    Task<int> DispatchAsync(SkyCommandGroup group, Func<long,bool> authorized, CancellationToken ct, Func<bool>? voiceCurrent = null);
}

internal abstract class SkyLiveSource
{
    internal abstract string? AgentVersion { get; }
    internal abstract string? ConfirmedBinding { get; }
    internal abstract bool FreshPreview { get; }
    internal abstract bool LocalConsole { get; }
    internal abstract bool ForegroundChanged { get; }
    internal abstract bool Sampled { get; }
    internal abstract DirectFrameSlot OpenVideoSlot();
    internal abstract Task VerifyIdleAsync(CancellationToken ct);
    internal abstract ValueTask CommitAsync(Func<ValueTask> start);
    internal abstract Task<long?> ReadVideoAsync(DirectFrameSlot slot, Action<IntPtr, long> encode, bool reopen,
        CodexIssue phase, CancellationToken ct, bool adaptive, bool urgent, int serial, bool shortPoll, SkyStageTimings? timings);
}

internal sealed class WindowLiveSource(WindowGpuCapture capture) : SkyLiveSource
{
    internal override string? AgentVersion => capture.Window.Target.Server.AgentVersion;
    internal override string? ConfirmedBinding => capture.ConfirmedBinding;
    internal override bool FreshPreview => capture.FreshPreview;
    internal override bool LocalConsole => capture.LocalConsole;
    internal override bool ForegroundChanged => capture.ForegroundChanged;
    internal override bool Sampled => capture.Sampled;
    internal override DirectFrameSlot OpenVideoSlot() => capture.OpenVideoSlot();
    internal override Task VerifyIdleAsync(CancellationToken ct) => capture.VerifyIdleAsync(ct);
    internal override ValueTask CommitAsync(Func<ValueTask> start)
    {
        var target = capture.Window.Target;
        return target.Server.CommitObservation(target.Generation, target.Epoch, start);
    }
    internal override Task<long?> ReadVideoAsync(DirectFrameSlot slot, Action<IntPtr, long> encode, bool reopen,
        CodexIssue phase, CancellationToken ct, bool adaptive, bool urgent, int serial, bool shortPoll, SkyStageTimings? timings) =>
        capture.ReadVideoAsync(slot, encode, reopen, phase, ct, adaptive, urgent, serial, shortPoll, timings);
}
