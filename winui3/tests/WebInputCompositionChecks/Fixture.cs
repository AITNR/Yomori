using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using System.Threading.Channels;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.WebBridge;
using Yomori.WebCapture;
using Yomori.WebMedia;

// Exercise production framing against a private, randomly named test peer. No installed
// process, real window, device, media worker, network listener or input backend is used.
internal sealed class Fixture : IObservationHost, IWebCaptureFrameSource, IWebMediaSender, IAsyncDisposable
{
    internal readonly TestClock Clock = new();
    internal readonly LanEndpointOptions Options = new(Guid.NewGuid(), Guid.NewGuid(), "fake", Guid.NewGuid(),
        "192.168.20.5", 24, 443, "fake");
    internal readonly PairingSessionStore Pairing;
    internal readonly LanObservationApproval Observations;
    internal readonly LanInputApproval Inputs;
    internal readonly CancellationTokenSource LostWindow = new(), Disconnected = new();
    internal readonly ConcurrentQueue<InputHostCall> Calls = new();
    internal readonly ConcurrentQueue<string> Events = new();
    internal Guid ConnectionId = Guid.NewGuid();
    internal readonly Guid DeviceId;
    internal HostObservationWindow Window;
    internal bool MediaUnknown;
    internal InputHostTarget Proof;
    internal InputHostPipe? Pipe;
    internal ObservationComposition? Owner;
    internal WebObservationSession.Connection Connection = null!;
    internal WebInputSession Input => Owner!.Input!;
    internal Func<InputHostCall, Task<InputHostReply>>? Respond;
    internal uint Timestamp;
    private readonly string _cookie;
    private readonly CancellationToken _ct;
    private readonly CancellationTokenSource _peerStop;
    private readonly Channel<bool> _frames = Channel.CreateBounded<bool>(1), _reads = Channel.CreateBounded<bool>(1);
    private Task? _server;
    private WebCaptureClock _capture = null!;
    private ulong _sequence;

    internal Fixture(CancellationToken ct)
    {
        _ct = ct;
        _peerStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Pairing = new(Options.Workspace, Clock);
        _cookie = Pairing.Exchange(Pairing.IssueCode().Code!, "fixture-device")!.Token;
        DeviceId = Pairing.State().Devices.Single().DeviceId;
        if (!Pairing.Approve(DeviceId, ["visible"])) throw new InvalidOperationException();
        Observations = new(Options, Pairing, Clock);
        Inputs = new(Options, Pairing, Clock);
        Window = new(Options.Workspace, Options.Epoch, "visible", Guid.NewGuid(), "Synthetic", 320, 240,
            Guid.NewGuid(), 11, 12, 13, DateTime.UnixEpoch.Ticks, LostWindow.Token);
        Proof = new(Guid.NewGuid(), "version", "host", "account", Window.SessionId, Guid.NewGuid(), Window.ProcessId,
            Window.ProcessCreatedUtcTicks, Window.Hwnd, 14, 15, Window.GraphicsInstance, Guid.NewGuid(), Guid.NewGuid(),
            new(1, 144, -400, 100, 320, 240, -396, 128, 312, 208));
    }

    internal async Task ConnectAsync(Func<InputHostWelcome, InputHostWelcome>? mutate = null, Guid? epoch = null)
    {
        var name = "SyntheticInput-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        _server = ServeAsync(server, mutate, _peerStop.Token);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await client.ConnectAsync(_ct);
            Pipe = await InputHostPipe.HandshakeAsync(client, Options.Workspace, epoch ?? Options.Epoch,
                Environment.ProcessId, _ct);
        }
        catch { client.Dispose(); throw; }
    }

    private async Task ServeAsync(NamedPipeServerStream peer, Func<InputHostWelcome, InputHostWelcome>? mutate,
        CancellationToken ct)
    {
        using (peer)
        try
        {
            await peer.WaitForConnectionAsync(ct);
            var hello = await WebTaskWire.ReadAsync<InputHostHello>(peer, ct);
            if (hello.Role != WebInputHostWire.Role || hello.Build != LocalPipe.Build || hello.Pid != Environment.ProcessId)
                throw new InvalidOperationException("bad W5 hello");
            var welcome = new InputHostWelcome(hello, true);
            await LocalPipe.WriteAsync(peer, mutate?.Invoke(welcome) ?? welcome, ct);
            while (true)
            {
                var call = await WebTaskWire.ReadAsync<InputHostCall>(peer, ct);
                if (!call.Valid()) throw new InvalidOperationException("malformed input call");
                Calls.Enqueue(call);
                Events.Enqueue(call.Action);
                var reply = Respond == null ? Reply(call) : await Respond(call).WaitAsync(ct);
                await LocalPipe.WriteAsync(peer, reply, ct);
            }
        }
        catch (IOException) { }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal InputHostReply Reply(InputHostCall call) => new(call.Id, true, call.Action == "inspect" ? Proof : null);
    internal void DisconnectHost() => _peerStop.Cancel();

    internal async Task BindAsync(bool w4 = true, bool verified = true)
    {
        var components = new ObservationComponents((target, clock) => { Target = target; _capture = clock; return this; },
            (_, _, _) => this);
        Owner = await ObservationComposition.BindAsync(Pairing, Options, Observations, this, components,
            true, w4, Clock, Inputs, Pipe, verified);
    }

    internal async Task StartAsync(bool enable = true)
    {
        await ConnectAsync();
        await BindAsync();
        if (Owner?.Input == null || !Inputs.SealRegistration()) throw new InvalidOperationException("registration");
        await OpenObservationAsync(enable);
    }

    internal LanObservationStatus ObservationStatus => Observations.Handle(new("observation-status")).Status;
    internal WebObservationSession.Connection? BindConnection(Guid connectionId) =>
        Owner!.Session.Bind(_cookie, connectionId, IPAddress.Parse("192.168.20.6"), Disconnected.Token);

    internal async Task OpenObservationAsync(bool enable = true)
    {
        if (Connection != null)
        {
            await Connection.DisposeAsync();
            ConnectionId = Guid.NewGuid();
            Window = Window with { TargetGeneration = Guid.NewGuid() };
            Proof = Proof with { Proof = Guid.NewGuid() };
        }
        if (!Observations.Handle(new("observation-enable")).Accepted || enable && !Local("input-enable").Accepted)
            throw new InvalidOperationException("enable");
        Connection = BindConnection(ConnectionId) ?? throw new InvalidOperationException("bind");
        var offer = Connection.RequestOfferAsync(Window.Channel, _ct);
        var review = Observations.Handle(new("observation-status")).Status.Review;
        if (!Observations.Handle(new("observation-approve", Observation: review)).Accepted ||
            await offer.WaitAsync(_ct) != "offer" || !await Connection.AcceptAnswerAsync("answer", _ct))
            throw new InvalidOperationException("W4");
        await _reads.Reader.ReadAsync(_ct);
    }

    internal async Task FrameAsync(bool acknowledge = true)
    {
        Clock.Advance(10);
        await _frames.Writer.WriteAsync(true, _ct);
        await _reads.Reader.ReadAsync(_ct);
        if (acknowledge) await Connection.AcknowledgeAsync(Timestamp, _ct);
    }

    internal LanControlPipe.InputResponse Local(string method, LanInputReview? review = null) =>
        Inputs.Handle(new(method, Input: review));
    internal LanInputStatus Status => Local("input-status").Status;
    internal Task<Guid?> RequestAsync(WebInputIntent? intent = null) => Input.RequestAsync(Connection,
        Connection.ApprovedPrompt!, Timestamp, intent ?? new(WebInputMode.Key, 65, Shift: true));
    internal async Task WaitForAsync(Func<bool> ready)
    {
        while (!ready())
        {
            if (_server?.IsFaulted == true) await _server;
            await Task.Delay(1, _ct);
        }
    }

    internal async Task<Guid> ApproveAsync(WebInputIntent? intent = null)
    {
        await FrameAsync();
        var request = RequestAsync(intent);
        await WaitForAsync(() => Status.Phase == LanInputPhase.Pending || request.IsCompleted);
        if (!Local("input-approve", Status.Review).Accepted || await request.WaitAsync(_ct) is not { } operation)
            throw new InvalidOperationException("W5 approval");
        return operation;
    }

    internal Task<bool> SendAsync(Guid operation, long step, WebInputAction action, double x = 0, double y = 0) =>
        Input.SendAsync(Connection, operation, step, Timestamp, action, x, y).WaitAsync(_ct);

    public HostObservationWindow? Inspect(string channel) => channel == Window.Channel ? Window : null;
    public void Release(Guid generation) => Events.Enqueue("watch");
    public void Dispose() => Events.Enqueue("host");
    public DedicatedWindowCaptureRequest Target { get; private set; } = null!;
    public CancellationToken Lost => LostWindow.Token;
    public Task<bool> OpenAsync(CancellationToken stopped) => Task.FromResult(true);
    public async ValueTask<EncodedVideoFrame?> ReadLatestAsync(CancellationToken stopped)
    {
        await _reads.Writer.WriteAsync(true, stopped);
        await _frames.Reader.ReadAsync(stopped);
        var stamp = _capture.Sample();
        byte[] bytes = [0, 0, 1, 0x67, 1, 0, 0, 1, 0x68, 2, 0, 0, 1, 0x65, 3];
        return new(Window.TargetGeneration, ++_sequence, stamp.Ticks, stamp.Microseconds, stamp.Frequency,
            Window.Width, Window.Height, true, bytes);
    }
    public Task<string?> CreateOfferAsync(CancellationToken stopped) => Task.FromResult<string?>("offer");
    public Task<bool> AcceptAnswerAsync(string answer, CancellationToken stopped) => Task.FromResult(answer == "answer");
    public ValueTask<uint?> SendH264Async(ReadOnlyMemory<byte> bytes, long us, bool idr, CancellationToken stopped) =>
        ValueTask.FromResult<uint?>(++Timestamp);
    Task<bool> IWebMediaSender.ReleaseAsync() { Events.Enqueue("media"); return Task.FromResult(!MediaUnknown); }
    Task<bool> IWebCaptureFrameSource.ReleaseAsync() { Events.Enqueue("source"); return Task.FromResult(true); }

    public async ValueTask DisposeAsync()
    {
        if (Connection != null) await Connection.DisposeAsync();
        if (Owner != null) await Owner.DisposeAsync();
        Pipe?.Dispose();
        _peerStop.Cancel();
        if (_server != null) await _server;
        _peerStop.Dispose();
        Pairing.Dispose();
        Disconnected.Dispose();
        LostWindow.Dispose();
    }
}
