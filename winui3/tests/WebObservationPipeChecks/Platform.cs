using System.Net;
using System.Threading.Channels;
using Yomori.Lan;
using Yomori.WebBridge;

internal static partial class PipeChecks
{
    private static string Sdp(string address, string direction) => string.Join("\r\n",
        "v=0", "o=- 1 1 IN IP4 0.0.0.0", "s=-", "t=0 0", "m=video 51000 UDP/TLS/RTP/SAVPF 96",
        "c=IN IP4 " + address, "a=mid:0", "a=" + direction, "a=rtcp-mux", "a=rtpmap:96 H264/90000",
        "a=ice-ufrag:fixture", "a=ice-pwd:" + new string('z', 24), "a=setup:" + (direction == "recvonly" ? "active" : "actpass"),
        "a=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("00", 32)),
        "a=candidate:1 1 UDP 1234 " + address + " 51000 typ host", "");

    // Use fake desktop decisions, a test window and sample frames. The pairing
    // store, session, lease, process identity checks, WSS handlers and observation IPC are real.
    private sealed class Platform(LanEndpointOptions options) : IWebObservationApproval, IWebObservationPlatform, IDisposable
    {
        internal Guid Generation = Guid.NewGuid();
        internal MaskedProbe? Probe;
        internal readonly TaskCompletionSource Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Answering = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> AnswerStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Channel<bool> Completed = Channel.CreateUnbounded<bool>();
        internal readonly Channel<bool> Publish = Channel.CreateUnbounded<bool>();
        internal readonly Channel<uint> Published = Channel.CreateUnbounded<uint>();
        internal WebObservationPrompt? Last;
        internal int Prompts, Opens, Answers, Releases;
        private readonly CancellationTokenSource _lost = new();
        public void Dispose() => _lost.Dispose();

        public async Task<bool> ApproveAsync(WebObservationPrompt prompt, CancellationToken stopped)
        {
            Last = prompt;
            Prompts++;
            if (prompt.Channel == "hold")
            {
                Pending.TrySetResult();
                await Task.Delay(Timeout.Infinite, stopped);
            }
            return prompt.Channel is "live" or "wait-answer";
        }
        public void Complete(Guid id, bool released) => Completed.Writer.TryWrite(released && id == Last?.ObservationId);
        public WebObservationWindow Inspect(string channel) => new(options.Workspace, options.Epoch, channel, Generation,
            "Synthetic target", 320, 180, true, _lost.Token);
        public IWebObservationSource CreateSource(WebObservationWindow window, TimeProvider clock) => new Media(this, clock);
        public IWebObservationSender CreateSender(Guid id, IPAddress local, IPAddress peer) =>
            local.ToString() == Local && peer.ToString() == Peer && id == Last?.ObservationId
                ? Probe is { } probe ? new ObservationMediaSender(probe) : new Media(this, TimeProvider.System)
                : throw new InvalidOperationException();

        private sealed class Media(Platform fixture, TimeProvider clock) : IWebObservationSource, IWebObservationSender
        {
            private ulong _sequence = 6;
            public CancellationToken Lost => fixture._lost.Token;
            public Task<bool> OpenAsync(CancellationToken stopped)
            {
                Interlocked.Increment(ref fixture.Opens);
                return Task.FromResult(true);
            }
            public async ValueTask<WebObservationH264?> ReadLatestAsync(CancellationToken stopped)
            {
                if (fixture.Probe is { } probe)
                {
                    if (Interlocked.Increment(ref probe.Reads) > 1) await Task.Delay(Timeout.Infinite, stopped);
                }
                if (_sequence >= 7)
                {
                    fixture.Sent.TrySetResult();
                    fixture.Published.Writer.TryWrite(unchecked((uint)(_sequence - 8)));
                    await fixture.Publish.Reader.ReadAsync(stopped);
                }
                return new(fixture.Generation, ++_sequence, clock.GetTimestamp(), 1000, 320, 180, true,
                    new byte[] { 0, 0, 1, 0x67, 1, 0, 0, 1, 0x68, 2, 0, 0, 1, 0x65, 3 });
            }
            public Task<string?> CreateOfferAsync(CancellationToken stopped) => Task.FromResult<string?>(Sdp(Local, "sendonly"));
            public async Task<bool> AcceptAnswerAsync(string sdp, CancellationToken stopped)
            {
                if (fixture.Last?.Channel == "wait-answer")
                {
                    fixture.Answering.TrySetResult();
                    try { await Task.Delay(Timeout.Infinite, stopped); }
                    finally { fixture.AnswerStopped.TrySetResult(stopped.IsCancellationRequested); }
                }
                Interlocked.Increment(ref fixture.Answers);
                return sdp == Sdp(Peer, "recvonly");
            }
            public ValueTask<uint?> SendH264Async(WebObservationH264 frame, CancellationToken stopped) =>
                new(unchecked((uint)(frame.Sequence - 8)));
            public Task<bool> ReleaseAsync()
            {
                Interlocked.Increment(ref fixture.Releases);
                return Task.FromResult(true);
            }
        }
    }
}
