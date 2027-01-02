using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Yomori.Lan;
using Yomori.WebBridge;
using Yomori.WebCapture;
using Yomori.WebMedia;

// The only window and capture provider in the fixture. No HWND lookup or native capture.
internal sealed class SyntheticHost : IObservationHost
{
    private readonly CancellationTokenSource _lost = new();
    internal readonly HostObservationWindow Window;
    internal InputProbe? Input { get; }

    internal SyntheticHost(LanEndpointOptions options, Process snapshot, string scene)
    {
        using var doc = JsonDocument.Parse(scene);
        var w = doc.RootElement.GetProperty("Window");
        Window = new(options.Workspace, options.Epoch, "sample", w.GetProperty("TargetGeneration").GetGuid(),
            w.GetProperty("Title").GetString()!, w.GetProperty("Width").GetInt32(), w.GetProperty("Height").GetInt32(),
            w.GetProperty("GraphicsInstance").GetGuid(), w.GetProperty("Hwnd").GetInt64(), w.GetProperty("ProcessId").GetInt32(),
            w.GetProperty("SessionId").GetInt32(), w.GetProperty("ProcessCreatedUtcTicks").GetInt64(), _lost.Token);
        if (Window is not { Width: 1280, Height: 720 }) throw new InvalidDataException();
        Input = new(snapshot, doc.RootElement.GetProperty("Binding").GetGuid());
    }
    internal readonly ConcurrentDictionary<uint, (long Sequence, bool Black)> Receipts = new();
    private readonly ConcurrentDictionary<uint, long> _senderReturnedAt = new();
    private EncodedVideoFrame? _latest;
    internal int Sources, Senders, Releases, Watches;
    internal bool Preparing, Prepared, Confirmed;

    internal long SenderReturnAgeMilliseconds(uint timestamp) =>
        _senderReturnedAt.TryGetValue(timestamp, out var at)
            ? (long)Math.Max(0, Stopwatch.GetElapsedTime(at).TotalMilliseconds)
            : -1;

    internal bool SenderReturnedBefore(uint timestamp, long commandAt) =>
        _senderReturnedAt.TryGetValue(timestamp, out var returnedAt) && returnedAt <= commandAt;

    internal SyntheticHost(LanEndpointOptions options) => Window = new(options.Workspace, options.Epoch,
        "sample", Guid.NewGuid(), "Synthetic colors", 1280, 720, Guid.NewGuid(), 11, 12, 13,
        DateTime.UnixEpoch.Ticks, _lost.Token);

    public HostObservationWindow? Inspect(string channel) => channel == Window.Channel ? Window : null;
    public void Release(Guid generation)
    {
        if (generation != Window.TargetGeneration) throw new InvalidDataException();
        Interlocked.Increment(ref Watches);
    }
    public void Dispose() => _lost.Dispose();

    internal ObservationComponents Components(string address) => new((target, clock) =>
    {
        if (target.TargetGeneration != Window.TargetGeneration || Interlocked.Increment(ref Sources) != 1)
            throw new InvalidOperationException();
        return new Source(this, target, clock);
    }, (id, local, peer) =>
    {
        if (!peer.Equals(local) || local.ToString() != address || Interlocked.Increment(ref Senders) != 1)
            throw new InvalidOperationException();
        return new Meter(this, new WebMediaSender(id, local, peer));
    });

    private sealed class Source(SyntheticHost host, DedicatedWindowCaptureRequest target, WebCaptureClock clock)
        : IWebCaptureFrameSource
    {
        private readonly byte[] _black = Load("black"), _bright = Load("bright");
        private ulong _sequence;
        public DedicatedWindowCaptureRequest Target => target;
        public CancellationToken Lost => host._lost.Token;
        private static byte[] Load(string name)
        {
            using var stream = typeof(Source).Assembly.GetManifestResourceStream(name)!;
            using var gzip = new GZipStream(stream, CompressionMode.Decompress);
            using var output = new MemoryStream();
            gzip.CopyTo(output);
            return output.ToArray();
        }
        public Task<bool> OpenAsync(CancellationToken stopped) => Task.FromResult(!stopped.IsCancellationRequested);
        public async ValueTask<EncodedVideoFrame?> ReadLatestAsync(CancellationToken stopped)
        {
            await Task.Delay(125, stopped);
            var now = clock.Sample();
            bool key = ++_sequence % 2 == 1;
            var frame = new EncodedVideoFrame(target.TargetGeneration, _sequence, now.Ticks, now.Microseconds, now.Frequency,
                target.Width, target.Height, key, key ? _black : _bright);
            if (host.Input != null) await host.Input.PublishAsync(frame, stopped);
            return host._latest = frame;
        }
        public Task<bool> ReleaseAsync() => Task.FromResult(Interlocked.Increment(ref host.Releases) == 2);
        public async ValueTask DisposeAsync() => await ReleaseAsync();
    }

    // Observe actual worker results. Never create an answer, confirm a port or assign an RTP timestamp here.
    private sealed class Meter(SyntheticHost host, IWebMediaSender sender) : IWebMediaSender
    {
        public long LastMarkerWrittenAt => sender.LastMarkerWrittenAt;
        public CancellationToken Lost => sender.Lost;
        public Task<string?> CreateOfferAsync(CancellationToken stopped) => sender.CreateOfferAsync(stopped);
        public Task<bool> AcceptAnswerAsync(string sdp, CancellationToken stopped) => sender.AcceptAnswerAsync(sdp, stopped);
        public async Task<bool> PrepareMaskedAnswerAsync(string sdp, CancellationToken stopped)
        {
            host.Preparing = true;
            return host.Prepared = await sender.PrepareMaskedAnswerAsync(sdp, stopped);
        }
        public async Task<bool> ConfirmMaskedPortAsync(int port, CancellationToken stopped) =>
            host.Confirmed = await sender.ConfirmMaskedPortAsync(port, stopped);
        public async ValueTask<uint?> SendH264Async(ReadOnlyMemory<byte> data, long us, bool key, CancellationToken stopped)
        {
            // The production pump reads and sends serially. Match the original sample, not
            // a send count, since a skipped frame must not shift the expected pixel color.
            if (!host.Prepared || !host.Confirmed || host._latest is not { } frame || frame.CaptureTimestampUs != us ||
                !frame.AnnexB.Equals(data) || frame.KeyFrame != key) throw new InvalidOperationException();
            var stamp = await sender.SendH264Async(data, us, key, stopped);
            if (stamp.HasValue)
            {
                host._senderReturnedAt[stamp.Value] = Stopwatch.GetTimestamp();
                if (!host.Receipts.TryAdd(stamp.Value, (checked((long)frame.FrameSequence), frame.KeyFrame)))
                    throw new InvalidDataException();
            }
            return stamp;
        }
        public async Task<bool> ReleaseAsync() => await sender.ReleaseAsync() && Interlocked.Increment(ref host.Releases) == 1;
    }
}
