using System.Threading.Channels;
using Yomori.Transport;
using Yomori.WebBridge;
using Yomori.WebCapture;
using Yomori.WebMedia;

internal static partial class Checks
{
    private static string Sdp(string address, string direction) => string.Join("\r\n",
        "v=0", "o=- 1 1 IN IP4 0.0.0.0", "s=-", "t=0 0", "m=video 51000 UDP/TLS/RTP/SAVPF 96",
        "c=IN IP4 " + address, "a=mid:0", "a=" + direction, "a=rtcp-mux", "a=rtpmap:96 H264/90000",
        "a=ice-ufrag:fixture", "a=ice-pwd:" + new string('z', 24), "a=setup:" + (direction == "recvonly" ? "active" : "actpass"),
        "a=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("00", 32)),
        "a=candidate:1 1 UDP 1234 " + address + " 51000 typ host", "");

    // The next ReadLatestAsync call is the synchronization point
    // proving that the previous RTP timestamp has entered the real session's sent ring.
    private sealed class Media : IObservationHost, IWebCaptureFrameSource, IWebMediaSender
    {
        private readonly CancellationTokenSource _lost = new();
        private readonly HostObservationWindow _window;
        private readonly Channel<bool> _request = Channel.CreateBounded<bool>(1);
        private readonly Channel<FrameHeader> _sent = Channel.CreateBounded<FrameHeader>(1);
        private WebCaptureClock _clock = null!;
        private FrameHeader _header;
        private ulong _sequence;
        private uint _timestamp = uint.MaxValue - 1;
        internal int Released, Opened;
        public DedicatedWindowCaptureRequest Target { get; private set; } = null!;
        public CancellationToken Lost => _lost.Token;

        internal Media(Run test, ObservationHostWindow w) => _window = new(test.Workspace, test.Epoch, ChannelId,
            w.TargetGeneration, w.Title, w.Width, w.Height, w.GraphicsInstance, w.Hwnd, w.ProcessId, w.SessionId,
            w.ProcessCreatedUtcTicks, Lost);
        internal ObservationComponents Components => new((target, clock) =>
        {
            Target = target;
            _clock = clock;
            return this;
        }, (_, local, peer) => local.ToString() == Local && peer.ToString() == Peer ? this : throw new InvalidDataException());
        public HostObservationWindow? Inspect(string channel) => channel == ChannelId ? _window : null;
        public void Release(Guid generation)
        {
            Check(generation == _window.TargetGeneration && Released == 2, "original watch released last");
            Interlocked.Increment(ref Released);
        }
        public void Dispose() => _lost.Dispose();
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        public Task<bool> OpenAsync(CancellationToken stopped) => Task.FromResult(Interlocked.Increment(ref Opened) == 1);
        public async ValueTask<EncodedVideoFrame?> ReadLatestAsync(CancellationToken stopped)
        {
            if (_sequence > 0) await _sent.Writer.WriteAsync(_header, stopped);
            await _request.Reader.ReadAsync(stopped);
            var stamp = _clock.Sample();
            byte[] bytes = [0, 0, 1, 0x67, 1, 0, 0, 1, 0x68, 2, 0, 0, 1, 0x65, 3];
            _header = new(Target.TargetGeneration, ++_sequence, stamp.Ticks, stamp.Frequency, Target.Width,
                Target.Height, true, bytes.Length);
            return new(Target.TargetGeneration, _sequence, stamp.Ticks, stamp.Microseconds, stamp.Frequency,
                Target.Width, Target.Height, true, bytes);
        }
        public Task<string?> CreateOfferAsync(CancellationToken stopped) => Task.FromResult<string?>(Sdp(Local, "sendonly"));
        public Task<bool> AcceptAnswerAsync(string answer, CancellationToken stopped) =>
            Task.FromResult(answer == Sdp(Peer, "recvonly"));
        public ValueTask<uint?> SendH264Async(ReadOnlyMemory<byte> bytes, long us, bool idr, CancellationToken stopped) =>
            new(unchecked(++_timestamp));
        Task<bool> IWebMediaSender.ReleaseAsync() => Task.FromResult(Interlocked.Increment(ref Released) == 1);
        Task<bool> IWebCaptureFrameSource.ReleaseAsync() => Task.FromResult(Interlocked.Increment(ref Released) == 2);
        internal async Task<(FrameHeader Frame, uint Timestamp)> PublishAsync(CancellationToken ct)
        {
            await _request.Writer.WriteAsync(true, ct);
            var frame = await _sent.Reader.ReadAsync(ct).AsTask().WaitAsync(Timeout, ct);
            return (frame, _timestamp);
        }
    }
}
