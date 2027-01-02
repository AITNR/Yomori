using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using Yomori.Lan;

// No sockets, HWNDs, device drivers, input injection or OS timeouts. A blocked operation can
// deliberately ignore cancellation to simulate a late native callback.
internal sealed class SyntheticWindow : IWebObservationPlatform, IWebObservationApproval,
    IWebObservationSource, IWebInputHost, IAsyncDisposable
{
    internal readonly TestClock Clock = new();
    internal readonly PairingSessionStore Pairing;
    internal readonly WebObservationSession Owner;
    internal readonly WebInputLease Input;
    internal readonly ConcurrentQueue<string> Events = new();
    internal readonly CancellationTokenSource Disconnect = new(), Changed = new(), SourceLost = new(), PeerLost = new();
    internal readonly Guid Workspace = Guid.NewGuid(), Epoch = Guid.NewGuid(), ConnectionId = Guid.NewGuid();
    internal readonly string Cookie;
    internal readonly Guid DeviceId;
    internal WebObservationWindow Window;
    internal WebObservationPrompt? Prompt;
    internal bool NoWindow, ThrowInspect, InputUnknown;
    internal Task<bool> Approval = Task.FromResult(true), Open = Task.FromResult(true), Answer = Task.FromResult(true);
    internal Task<string?> Offer = Task.FromResult<string?>("offer");
    internal Task<bool> CloseSender = Task.FromResult(true), CloseSource = Task.FromResult(true);
    internal Task<uint?>? Send;
    internal uint NextRtp;
    internal long MarkerWrittenAt { get; set; }
    internal readonly TaskCompletionSource OpenEntered = Signal(), OfferEntered = Signal(), AnswerEntered = Signal(),
        SendEntered = Signal(), Closing = Signal(), InputReleased = Signal(), SlowSend = Signal();
    internal CancellationToken NativeStop;
    internal readonly Channel<WebObservationH264> Frames = Channel.CreateBounded<WebObservationH264>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Channel<bool> _reads = Channel.CreateUnbounded<bool>();
    private Guid _held;
    internal WebObservationTarget Target => new(DeviceId, ConnectionId, Workspace, Epoch, "visible", Window.TargetGeneration);

    internal static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static TaskCompletionSource<T> Pending<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal SyntheticWindow(bool enabled = true)
    {
        Pairing = new(Workspace, Clock);
        Cookie = Pair("paired");
        DeviceId = Pairing.Authorize(Cookie)!.DeviceId;
        Window = new(Workspace, Epoch, "visible", Guid.NewGuid(), "Synthetic", 320, 240, true, Changed.Token);
        var endpoint = new LanEndpointOptions(Workspace, Epoch, "simulated", Guid.NewGuid(), "192.168.20.5", 24, 443, "");
        Input = new(this, ReadFrame, Clock, enabled: true);
        Owner = new(Pairing, endpoint, this, this, Input, enabled, Clock);
    }

    private bool ReadFrame(WebObservationTarget target, out WebObservationFrame? frame) =>
        Owner.TryGetAcknowledgedFrame(target, out frame);

    internal string Pair(string name)
    {
        var ticket = Pairing.Exchange(Pairing.IssueCode().Code!, name)!;
        var pending = Pairing.State().Devices.Single(d => d.Confirmation == ticket.Confirmation);
        if (!Pairing.Approve(pending.DeviceId, ["visible", ""])) throw new Exception("pair");
        return ticket.Token;
    }

    internal WebObservationSession.Connection Bind(string? cookie = null, Guid? connection = null) =>
        Owner.Bind(cookie ?? Cookie, connection ?? ConnectionId, IPAddress.Parse("192.168.20.6"), Disconnect.Token)
        ?? throw new Exception("bind");

    public WebObservationWindow? Inspect(string channel) => ThrowInspect ? throw new IOException() : NoWindow ? null : Window;

    public Task<bool> ApproveAsync(WebObservationPrompt prompt, CancellationToken stopped)
    {
        Prompt = prompt;
        Events.Enqueue("prompt");
        return Approval;
    }

    public void Complete(Guid observationId, bool released)
    {
        if (Prompt != null && Prompt.ObservationId != observationId) throw new Exception("wrong completion");
        Events.Enqueue(released ? "released" : "uncertain");
    }

    public IWebObservationSource CreateSource(WebObservationWindow window, TimeProvider clock) =>
        window == Window && clock == Clock ? this : throw new Exception("wrong window or clock");
    public IWebObservationSender CreateSender(Guid observationId, IPAddress local, IPAddress peer) =>
        observationId == Prompt?.ObservationId && local.ToString() == "192.168.20.5" && peer.ToString() == "192.168.20.6"
            ? new Sender(this) : throw new Exception("wrong transport binding");

    private sealed class Sender(SyntheticWindow fixture) : IWebObservationSender, IWebObservationDispatchEvidence
    {
        public long LastMarkerWrittenAt => fixture.MarkerWrittenAt;
        public CancellationToken Lost => fixture.PeerLost.Token;
        public Task<string?> CreateOfferAsync(CancellationToken stopped) => fixture.CreateOfferAsync(stopped);
        public Task<bool> AcceptAnswerAsync(string answerSdp, CancellationToken stopped) => fixture.AcceptAnswerAsync(answerSdp, stopped);
        public ValueTask<uint?> SendH264Async(WebObservationH264 frame, CancellationToken stopped) => fixture.SendH264Async(frame, stopped);
        public Task<bool> ReleaseAsync()
        {
            fixture.Events.Enqueue("sender");
            fixture.Closing.TrySetResult();
            return fixture.CloseSender;
        }
    }

    CancellationToken IWebObservationResource.Lost => SourceLost.Token;
    Task<bool> IWebObservationResource.ReleaseAsync() { Events.Enqueue("source"); return CloseSource; }
    public Task<bool> OpenAsync(CancellationToken stopped)
    {
        NativeStop = stopped;
        Events.Enqueue("open");
        OpenEntered.TrySetResult();
        return Open;
    }

    public ValueTask<WebObservationH264?> ReadLatestAsync(CancellationToken stopped)
    {
        _reads.Writer.TryWrite(true);
        return ReadAsync(stopped);
    }

    private async ValueTask<WebObservationH264?> ReadAsync(CancellationToken stopped) =>
        await Frames.Reader.ReadAsync(stopped);

    internal async Task ReadingAsync() => await _reads.Reader.ReadAsync();

    internal WebObservationH264 Frame(ulong sequence) => new(Window.TargetGeneration, sequence, Clock.GetTimestamp(),
        Clock.GetTimestamp() * 1000, 320, 240, true,
        new byte[] { 0, 0, 0, 1, 0x67, 1, 0, 0, 1, 0x68, 2, 0, 0, 1, 0x65, 3 });

    internal async Task PublishAsync(ulong sequence, uint timestamp)
    {
        NextRtp = timestamp;
        Frames.Writer.TryWrite(Frame(sequence));
        await ReadingAsync();
    }

    public Task<string?> CreateOfferAsync(CancellationToken stopped)
    {
        NativeStop = stopped;
        Events.Enqueue("offer");
        OfferEntered.TrySetResult();
        return Offer;
    }
    public Task<bool> AcceptAnswerAsync(string answerSdp, CancellationToken stopped)
    {
        Events.Enqueue("answer");
        AnswerEntered.TrySetResult();
        return answerSdp == "answer" ? Answer : Task.FromResult(false);
    }

    public ValueTask<uint?> SendH264Async(WebObservationH264 frame, CancellationToken stopped)
    {
        stopped.ThrowIfCancellationRequested();
        Events.Enqueue($"send-{frame.Sequence}");
        SendEntered.TrySetResult();
        if (Send != null) SlowSend.TrySetResult();
        return Send == null ? ValueTask.FromResult<uint?>(NextRtp) : new(Send);
    }

    public object Gate { get; } = new();
    public WebInputProof Inspect(WebObservationTarget source) => new(new(source, "v1", "host", "simulated", 1,
        _agent, 10, 1, 100, 12, 101, _instance, _viewer, _binding, new(1, 96, 0, 0, 320, 240, 0, 0, 320, 240)),
        true, true, true, true, true);
    private readonly Guid _agent = Guid.NewGuid(), _instance = Guid.NewGuid(), _viewer = Guid.NewGuid(), _binding = Guid.NewGuid();
    public bool TryOccupy(WebInputTarget target, Guid operation) { _held = operation; return true; }
    public bool Owns(WebInputTarget target, Guid operation) => _held == operation;
    public void Vacate(WebInputTarget target, Guid operation) { _held = default; Events.Enqueue("vacate"); }
    public Task<bool> Submit(WebInputTarget target, Guid operation, WebInputIntent intent, WebInputSignal signal, int x, int y)
    {
        Events.Enqueue(signal.ToString());
        return Task.FromResult(true);
    }
    public bool ReleaseOriginal(WebInputTarget target, Guid operation, WebInputIntent intent, WebInputSignal signal, int x, int y)
    {
        Events.Enqueue(signal.ToString());
        if (signal == WebInputSignal.Up) InputReleased.TrySetResult();
        return !InputUnknown;
    }
    public bool VerifiedReleasedLocally(WebInputTarget target, Guid operation) => false;

    public async ValueTask DisposeAsync()
    {
        await Owner.DisposeAsync();
        Input.Dispose();
        Pairing.Dispose();
        Disconnect.Dispose();
        Changed.Dispose();
        SourceLost.Dispose();
        PeerLost.Dispose();
    }
}
