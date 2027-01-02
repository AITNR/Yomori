using System.Globalization;
using System.Text.Json;
using Yomori.Contracts;

namespace Yomori.Services;

internal sealed class WorkspaceLiveSource : SkyLiveSource, IDisposable
{
    private readonly WorkspaceFrameReader _reader;
    private readonly CancellationToken _lifetime;
    private readonly Action _check;
    private readonly object _gate = new();
    private DirectFrameSlot? _slot;
    private long _last;
    // Read under the video pump's sample lease after the matching peer ACK.
    internal WorkspaceVideoFrame ReturnedFrame { get; private set; }
    private bool _closed;
    private WorkspaceLiveSource(WorkspaceFrameReader reader, Action check, CancellationToken lifetime) =>
        (_reader, _check, _lifetime) = (reader, check, lifetime);

    internal static async Task<WorkspaceLiveSource> ConnectAsync(SkyLivePipe pipe, Guid ticket, Action check, CancellationToken ct)
    {
        check();
        var status = JsonSerializer.SerializeToElement(new
        {
            stream = ticket.ToString("N"), phase = "ready", protocol = LocalFramePipe.Protocol,
            pipe = pipe.Pipe, secret = pipe.Secret, serverPid = pipe.ServerPid,
            serverStarted = pipe.ServerStarted.ToString(CultureInfo.InvariantCulture), channelId = pipe.Channel,
            sessionGeneration = pipe.Generation, width = pipe.Width, height = pipe.Height,
            adapterLuid = pipe.AdapterLuid.ToString(CultureInfo.InvariantCulture), format = "d3d11", forInput = false,
            connected = false, confirmed = 0, dropped = 0, video = (object?)null
        });
        var reader = await WorkspaceFrameReader.ConnectAsync(status, ct);
        try
        {
            check();
            if (reader.Stream != ticket.ToString("N") || reader.ChannelId != pipe.Channel || reader.SessionGeneration != pipe.Generation ||
                reader.Width != pipe.Width || reader.Height != pipe.Height || reader.AdapterLuid != pipe.AdapterLuid)
                throw new InvalidDataException();
            return new(reader, check, ct);
        }
        catch
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.live-source.connect.7096867f", handledRoute: true);
            reader.Dispose();
            throw;
        }
    }
    internal override string? AgentVersion => null;
    internal override string ConfirmedBinding => "window-only";
    internal override bool FreshPreview => !_lifetime.IsCancellationRequested &&
        SkyFramePolicy.Fresh(Volatile.Read(ref _last), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    internal override bool LocalConsole => true;
    internal override bool ForegroundChanged => false;
    internal override bool Sampled => false;
    internal override DirectFrameSlot OpenVideoSlot() => _slot = new(_reader.AdapterLuid, _reader.Width, _reader.Height,
        "", "publisher-d3d11", null, _reader.ChannelId, video: true);
    internal override async Task VerifyIdleAsync(CancellationToken ct)
    {
        _check();
        if (!FreshPreview)
            await Task.Run(() => ReadAsync(_slot ?? throw new InvalidOperationException(), static (_, _) => { }, ct), ct);
        _check();
        if (!FreshPreview) throw SkyFramePolicy.Failure(CodexIssue.BeforeSignal);
    }
    internal override ValueTask CommitAsync(Func<ValueTask> start)
    {
        lock (_gate)
        {
            _lifetime.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_closed, this);
            return start();
        }
    }
    internal override Task<long?> ReadVideoAsync(DirectFrameSlot slot, Action<IntPtr, long> encode, bool reopen,
        CodexIssue phase, CancellationToken ct, bool adaptive, bool urgent, int serial, bool shortPoll, SkyStageTimings? timings) =>
        ReadAsync(slot, encode, ct);

    private async Task<long?> ReadAsync(DirectFrameSlot slot, Action<IntPtr, long> encode, CancellationToken ct)
    {
        WorkspaceVideoFrame returned = default;
        await _reader.ReadAsync((frame, token) =>
        {
            token.ThrowIfCancellationRequested();
            _lifetime.ThrowIfCancellationRequested();
            slot.ConsumeReadOnly(frame.ResourceName, texture =>
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (frame.CapturedAtMs <= Volatile.Read(ref _last) || now - frame.CapturedAtMs is < 0 or >= 1500) return;
                encode(texture, frame.CapturedAtMs);
                returned = new(frame.Version, frame.Sequence, frame.CapturedAtMs);
            });
            return ValueTask.CompletedTask;
        }, ct).ConfigureAwait(false);
        // ReadAsync validates the returned ticket and the Host ACK before
        // control can see this frame. A texture copy alone is insufficient.
        ct.ThrowIfCancellationRequested();
        _lifetime.ThrowIfCancellationRequested();
        if (returned == default) return null;
        ReturnedFrame = returned;
        Volatile.Write(ref _last, returned.CapturedAtMs);
        return returned.CapturedAtMs;
    }
    public void Dispose()
    {
        lock (_gate) _closed = true;
        _reader.Dispose();
    }
}

// No input lease accompanies a viewer texture. An action must be explicitly rejected,
// even if it arrives in the same group as a valid inspection or completion message.
internal sealed class WorkspaceLiveObserver(Action check) : ISkyLiveControl
{
    private readonly SkySampleGate _samples = new();
    public bool AtLimit => false;
    public string? SampleBlock => null;
    public bool CanSample => true;
    public SkyZeroRead? InFlight => null;
    public bool NeedsRefresh => false;
    public bool ReleaseOnChange => false;
    public bool AwaitingDestination => false;
    public bool AwaitingReleasedFrame => false;
    public bool ObserveOnly => true;
    public int Confirmed => 0;
    public int Writes => 0;
    public int Reports => 0;
    public int Dispatched => 0;
    public int ReleasedReports => 0;
    public SkyStageTimings? Timings { get; set; }
    public Task<SkySampleGate.Lease> ReadAsync(CancellationToken token) => _samples.ReadAsync(token);
    public void EndRound() { }
    public Task OpenAsync(CancellationToken ct) { ct.ThrowIfCancellationRequested(); check(); return Task.CompletedTask; }
    public Task CloseAsync() => Task.CompletedTask;
    public void NoFrame() { }
    public void Sent(int width, int height) => check();
    public Task ReleaseAsync(CancellationToken ct) => Task.CompletedTask;
    public Task AwaitDestinationAsync(CancellationToken ct) => throw new SkyRefusal(SkyDeny.Policy);
    public Task<int> DispatchAsync(SkyCommandGroup group, Func<long, bool> authorized, CancellationToken ct,
        Func<bool>? voiceCurrent = null) => throw new SkyRefusal(SkyDeny.Policy);
}
