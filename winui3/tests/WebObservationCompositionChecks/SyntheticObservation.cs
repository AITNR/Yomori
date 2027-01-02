using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using Yomori.Lan;
using Yomori.WebBridge;
using Yomori.WebCapture;
using Yomori.WebMedia;

// No native components, device, user window, transport socket or real desktop requests.
// Keep a nonstandard monotonic frequency to catch conversions to UTC or Stopwatch ticks.
internal sealed class Clock : TimeProvider
{
    private long _ticks = 123456789;
    public override long TimestampFrequency => 3_000_000;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());
    internal void Advance(long microseconds = 40_000) => Interlocked.Add(ref _ticks, 3 * microseconds);
}

internal sealed class SyntheticObservation : IObservationHost, IAsyncDisposable
{
    internal readonly Clock Time = new();
    internal readonly CancellationTokenSource WindowLost = new(), SourceLost = new(), SenderLost = new(), Disconnected = new();
    internal readonly LanEndpointOptions Options = new(Guid.NewGuid(), Guid.NewGuid(), "fixture", Guid.NewGuid(),
        "192.168.7.10", 24, 8443, "fixture");
    internal static readonly IPAddress Peer = IPAddress.Parse("192.168.7.11");
    internal readonly PairingSessionStore Pairing;
    internal readonly LanObservationApproval Approval;
    internal readonly Guid ConnectionId = Guid.NewGuid();
    internal readonly string Cookie;
    internal readonly Guid Device;
    internal readonly ConcurrentQueue<string> Events = new();
    internal readonly Channel<CaptureTimestamp> Samples = Channel.CreateBounded<CaptureTimestamp>(1);
    internal readonly Channel<bool> Reads = Channel.CreateBounded<bool>(1);
    internal readonly List<(long Us, bool Idr)> Sent = [];
    internal readonly ObservationComponents Components;
    internal HostObservationWindow Window;
    internal DedicatedWindowCaptureRequest? Capture;
    internal WebCaptureClock CaptureClock = null!;
    internal ObservationComposition Owner = null!;
    internal WebObservationTarget Target => new(Device, ConnectionId, Options.Workspace, Options.Epoch,
        Window.Channel, Window.TargetGeneration);
    internal bool FailEncoder, FailRelease, RejectPair, MissingWindow, ForceIdr, SuppressReceipt;
    internal int Probes, Disposals, Releases;
    internal Guid MediaId;
    internal uint Timestamp = uint.MaxValue;
    internal readonly CancellationToken Ct;

    internal SyntheticObservation(CancellationToken ct)
    {
        Ct = ct;
        Pairing = new(Options.Workspace, Time);
        Cookie = Pairing.Exchange(Pairing.IssueCode().Code!, "fixture-device")!.Token;
        Device = Pairing.State().Devices.Single().DeviceId;
        if (!Pairing.Approve(Device, ["channel-a", "channel-b"])) throw new InvalidOperationException();
        Approval = new(Options, Pairing, Time);
        Window = new(Options.Workspace, Options.Epoch, "channel-a", Guid.NewGuid(), "Synthetic window", 1280, 720,
            Guid.NewGuid(), 11, 12, 13, DateTime.UnixEpoch.Ticks, WindowLost.Token);
        Components = new((target, clock) =>
        {
            Capture = target;
            CaptureClock = clock;
            return TargetSessionFrames.Create(target, clock, (t, _) => new Textures(this, t),
                t => t != Capture || FailEncoder ? throw new InvalidOperationException() : new Encoder(this));
        },
        (id, local, peer) =>
        {
            if (local.ToString() != Options.Address || !peer.Equals(Peer)) throw new InvalidOperationException();
            MediaId = id;
            return new Media(this);
        });
    }

    internal async Task InitializeAsync(bool enable = true)
    {
        Owner = await ObservationComposition.BindAsync(Pairing, Options, Approval, this, Components, true, true, Time)
            ?? throw new InvalidOperationException();
        if (enable && !Approval.Handle(new("observation-enable")).Accepted) throw new InvalidOperationException();
    }

    internal WebObservationSession.Connection Bind() =>
        Owner.Session.Bind(Cookie, ConnectionId, Peer, Disconnected.Token) ?? throw new InvalidOperationException();

    internal LanObservationStatus Status => Approval.Handle(new("observation-status")).Status;
    internal bool Decide(string method) => Approval.Handle(new(method, Observation: Status.Review)).Accepted;

    internal async Task<ulong> PublishAsync(bool idr = false, CaptureTimestamp? stamp = null)
    {
        Time.Advance();
        ForceIdr = idr;
        await Samples.Writer.WriteAsync(stamp ?? CaptureClock.Sample(), Ct);
        // The next read starts only after the prior send and the lease's sent-frame commit.
        await Reads.Reader.ReadAsync(Ct);
        return (ulong)Sent.Count;
    }

    public HostObservationWindow? Inspect(string channel)
    {
        Probes++;
        return MissingWindow || channel != Window.Channel ? null : Window;
    }

    public void Release(Guid generation)
    {
        Releases++;
        Events.Enqueue("watch");
    }

    public void Dispose() => Disposals++;
    public async ValueTask DisposeAsync()
    {
        if (Owner != null) await Owner.DisposeAsync();
        Pairing.Dispose();
        Disconnected.Dispose();
        SenderLost.Dispose();
        SourceLost.Dispose();
        WindowLost.Dispose();
    }

    private sealed class Textures(SyntheticObservation f, DedicatedWindowCaptureRequest target) : IWebCaptureTextureSource
    {
        public CancellationToken Lost => f.SourceLost.Token;
        public Task<bool> OpenAsync(CancellationToken stopped) => Task.FromResult(!stopped.IsCancellationRequested);
        public async ValueTask<DedicatedWindowTexture?> ReadLatestAsync(CancellationToken stopped)
        {
            await f.Reads.Writer.WriteAsync(true, stopped);
            var stamp = await f.Samples.Reader.ReadAsync(stopped);
            return new((nint)1, target.Workspace, target.HostEpoch, target.GraphicsInstance, target.Channel,
                target.Title, target.Hwnd, target.ProcessId, target.SessionId, target.ProcessCreatedUtcTicks,
                target.TargetGeneration, target.Width, target.Height, stamp.Ticks, stamp.Microseconds, stamp.Frequency, true);
        }
        public Task<bool> ReleaseAsync() { f.Events.Enqueue("textures"); return Task.FromResult(true); }
        public async ValueTask DisposeAsync() => await ReleaseAsync();
    }

    private sealed class Encoder(SyntheticObservation f) : IWebCaptureH264Encoder
    {
        public void RequestKeyFrame() => f.ForceIdr = true;
        public EncodedVideoFrame Encode(DedicatedWindowTexture texture, ulong sequence, bool keyFrame)
        {
            var idr = keyFrame || f.ForceIdr;
            byte[] annexB = [0, 0, 1, 0x67, 1, 0, 0, 1, 0x68, 2, 0, 0, 1, (byte)(idr ? 0x65 : 0x41), 3];
            return new(texture.TargetGeneration, sequence, texture.CaptureTimestampTicks, texture.CaptureTimestampUs,
                texture.CaptureTimestampFrequency, texture.Width, texture.Height, idr, annexB);
        }
        public void Dispose() => f.Events.Enqueue("encoder");
    }

    private sealed class Media(SyntheticObservation f) : IWebMediaSender
    {
        public CancellationToken Lost => f.SenderLost.Token;
        public Task<string?> CreateOfferAsync(CancellationToken stopped) => Task.FromResult<string?>("test-offer");
        public Task<bool> AcceptAnswerAsync(string answerSdp, CancellationToken stopped) =>
            Task.FromResult(answerSdp == "test-answer" && !f.RejectPair && !stopped.IsCancellationRequested);
        public ValueTask<uint?> SendH264Async(ReadOnlyMemory<byte> bytes, long us, bool idr, CancellationToken stopped)
        {
            stopped.ThrowIfCancellationRequested();
            if (bytes.Span[^2] != (idr ? 0x65 : 0x41)) throw new InvalidOperationException();
            f.Sent.Add((us, idr));
            return ValueTask.FromResult<uint?>(f.SuppressReceipt ? null : f.Timestamp++);
        }
        public Task<bool> ReleaseAsync() { f.Events.Enqueue("media"); return Task.FromResult(!f.FailRelease); }
    }
}
