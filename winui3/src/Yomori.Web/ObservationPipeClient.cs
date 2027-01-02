using System.IO.Pipes;
using System.Net;
using System.Security.Principal;
using System.Threading.Channels;
using Yomori.Lan;
using Yomori.Transport;

namespace Yomori.Web;

// Register only after verifying the ordinary Web process and checking availability.
// Each BindAsync owns a separate duplex pipe. Closing it stops the whole observation.
internal sealed class ObservationPipeClient : IObservationService, IDisposable
{
    private readonly string _name;
    private readonly LocalPipe.WebBridgePeer _bridge;
    private readonly ObservationHello _hello;
    private readonly CancellationTokenSource _shutdown = new();

    internal ObservationPipeClient(LanEndpointOptions endpoint, int bridgePid)
    {
        LocalPipe.RequireOrdinaryWebProcess();
        if (endpoint.Epoch == Guid.Empty) throw new ArgumentException(nameof(endpoint));
        _name = ObservationWire.Name(endpoint.Workspace, Path.GetFullPath("../server", AppContext.BaseDirectory));
        _hello = new(endpoint.Workspace, endpoint.Epoch, ObservationWire.Version, LocalPipe.Build, Environment.ProcessId, bridgePid);
        _bridge = new(bridgePid, Path.GetFullPath("../webbridge/Yomori.WebBridge.exe", AppContext.BaseDirectory));
    }

    private NamedPipeClientStream CreatePipe() => new(".", _name, PipeDirection.InOut,
        PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);

    private async Task VerifyAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        await pipe.ConnectAsync(2500, ct).ConfigureAwait(false);
        _bridge.Verify(pipe);
        await ObservationWire.WriteAsync(pipe, _hello, ct).ConfigureAwait(false);
        if (await ObservationWire.ReadAsync<ObservationHello>(pipe, ct).ConfigureAwait(false) != _hello)
            throw new InvalidDataException();
        ct.ThrowIfCancellationRequested();
    }

    internal async Task<bool> IsAvailableAsync(CancellationToken ct)
    {
        try
        {
            using var pipe = CreatePipe();
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            handshake.CancelAfter(TimeSpan.FromSeconds(5));
            await VerifyAsync(pipe, handshake.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception) { return false; }
    }

    public async ValueTask<IObservationConnection?> BindAsync(string cookie, Guid connectionId, IPAddress peerAddress,
        CancellationToken disconnected)
    {
        if (!ObservationWire.ValidCookie(cookie) || connectionId == Guid.Empty || !disconnected.CanBeCanceled ||
            disconnected.IsCancellationRequested || _shutdown.IsCancellationRequested ||
            peerAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return null;

        var pipe = CreatePipe();
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(disconnected, _shutdown.Token);
            handshake.CancelAfter(TimeSpan.FromSeconds(5));
            var ct = handshake.Token;
            await VerifyAsync(pipe, ct).ConfigureAwait(false);
            // No cookie crosses the boundary until both the OS identity and complete hello match.
            await ObservationWire.WriteAsync(pipe, new ObservationBind(connectionId, cookie, peerAddress.ToString()), ct)
                .ConfigureAwait(false);
            var grant = await ObservationWire.ReadAsync<ObservationGrant>(pipe, ct).ConfigureAwait(false);
            if (grant.ConnectionId != connectionId || grant.Binding == Guid.Empty || grant.DeviceId == Guid.Empty ||
                grant.DeviceName is not { Length: > 0 and <= 48 } || grant.ExpiresAt <= DateTimeOffset.UtcNow ||
                grant.Channels is not { Length: > 0 } || !grant.Channels.All(ObservationWire.Channel))
                throw new InvalidDataException();
            ct.ThrowIfCancellationRequested();
            return new Connection(pipe, _hello.Workspace, grant, disconnected, _shutdown.Token);
        }
        catch (Exception) // Never surface a parser exception, cookie, SDP or close detail.
        {
            pipe.Dispose();
            return null;
        }
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _bridge.Dispose();
    }

    private sealed class Connection : IObservationConnection, IObservationInput
    {
        private readonly NamedPipeClientStream _pipe;
        private readonly Guid _binding;
        private readonly CancellationTokenSource _life;
        private readonly Task _reader;
        private readonly Channel<ObservationMessage>? _events;
        private TaskCompletionSource<ObservationMessage>? _pending;
        private long _sequence;
        private long? _offeredAt;
        public DeviceGrant Grant { get; }
        public CancellationToken Stopped { get; }
        public IObservationInput? Input => _events == null ? null : this;
        public ChannelReader<ObservationMessage> Events => _events!.Reader;

        internal Connection(NamedPipeClientStream pipe, Guid workspace, ObservationGrant grant,
            CancellationToken disconnected, CancellationToken shutdown)
        {
            _pipe = pipe;
            _binding = grant.Binding;
            _life = CancellationTokenSource.CreateLinkedTokenSource(disconnected, shutdown);
            Stopped = _life.Token;
            Grant = new(grant.DeviceId, grant.DeviceName, workspace, grant.Channels, grant.ExpiresAt, Stopped);
            if (grant.Input) _events = Channel.CreateBounded<ObservationMessage>(new BoundedChannelOptions(4)
                { SingleReader = true, SingleWriter = true });
            _reader = ReadAsync();
        }

        // Always read, including while idle. Revocation is signalled by EOF and must not
        // wait for another WSS heartbeat or receipt. No reply can move to a later call.
        private async Task ReadAsync()
        {
            try
            {
                while (!Stopped.IsCancellationRequested)
                {
                    var reply = await ObservationWire.ReadAsync<ObservationMessage>(_pipe, Stopped).ConfigureAwait(false);
                    if (reply.Binding != _binding || reply.Sequence <= 0) break;
                    if (reply.InputEvent)
                    {
                        if (_events == null || !_events.Writer.TryWrite(reply)) break;
                        continue;
                    }
                    if (!reply.Plain) break;
                    var pending = Interlocked.Exchange(ref _pending, null);
                    if (pending == null) break;
                    pending.TrySetResult(reply);
                }
            }
            catch (Exception) { }
            finally
            {
                _pipe.Dispose();
                await _life.CancelAsync().ConfigureAwait(false);
            }
        }

        private async Task<ObservationMessage?> ExchangeAsync(string type, string expected, CancellationToken ct,
            string? value = null, uint? timestamp = null, ObservationMessage? input = null, int? port = null,
            long? receivedAt = null)
        {
            if (Stopped.IsCancellationRequested) return null;
            var pending = new TaskCompletionSource<ObservationMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                if (Interlocked.CompareExchange(ref _pending, pending, null) != null) throw new InvalidOperationException();
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(Stopped, ct);
                if (type is "answer" or "prepare" or "confirm")
                {
                    if (_offeredAt is not { } start) throw new InvalidOperationException();
                    var remaining = TimeSpan.FromSeconds(10) - TimeProvider.System.GetElapsedTime(start);
                    if (remaining <= TimeSpan.Zero) throw new TimeoutException();
                    limit.CancelAfter(remaining);
                }
                else limit.CancelAfter(TimeSpan.FromSeconds(type == "request" ? 30 : 2));
                var request = input == null ? new ObservationMessage(_binding, ++_sequence, type, value, timestamp, Port: port,
                    ReceivedAt: receivedAt) :
                    input with { Binding = _binding, Sequence = ++_sequence };
                await ObservationWire.WriteAsync(_pipe, request, limit.Token).ConfigureAwait(false);
                var reply = await pending.Task.WaitAsync(limit.Token).ConfigureAwait(false);
                if (reply.Binding == _binding && reply.Sequence == request.Sequence && reply.Type == expected &&
                    reply.Timestamp == null && (expected == "offer" ? reply.Value is { Length: > 0 and <= 32768 } : reply.Value == null)
                    && !limit.IsCancellationRequested)
                {
                    if (expected == "offer") _offeredAt = TimeProvider.System.GetTimestamp();
                    if (expected == "ready") _offeredAt = null;
                    return reply;
                }
            }
            catch (Exception) { }
            if (!Stopped.IsCancellationRequested) await _life.CancelAsync().ConfigureAwait(false);
            return null;
        }

        public async Task<string?> RequestOfferAsync(string channelId, CancellationToken ct) =>
            (await ExchangeAsync("request", "offer", ct, channelId).ConfigureAwait(false))?.Value;
        public async Task<bool> AcceptAnswerAsync(string answerSdp, CancellationToken ct) =>
            await ExchangeAsync("answer", "ready", ct, answerSdp).ConfigureAwait(false) != null;
        public async Task<bool> PrepareMaskedAnswerAsync(string answerSdp, CancellationToken ct) =>
            await ExchangeAsync("prepare", "verify", ct, answerSdp).ConfigureAwait(false) != null;
        public async Task<bool> ConfirmMaskedPortAsync(int port, CancellationToken ct) =>
            await ExchangeAsync("confirm", "ready", ct, port: port).ConfigureAwait(false) != null;
        public async Task<bool> HeartbeatAsync(CancellationToken ct) =>
            await ExchangeAsync("heartbeat", "heartbeat", ct).ConfigureAwait(false) != null;
        public async Task AcknowledgeAsync(uint rtpTimestamp, long receivedAt, CancellationToken ct) =>
            _ = await ExchangeAsync("frame", "received", ct, timestamp: rtpTimestamp, receivedAt: receivedAt)
                .ConfigureAwait(false);

        public async Task<long> SubmitAsync(ObservationMessage command, CancellationToken ct)
        {
            if (_events == null || !command.InputCommand) throw new InvalidDataException();
            var ack = await ExchangeAsync(command.Type, "inputReceived", ct, input: command).ConfigureAwait(false);
            return ack?.Sequence ?? throw new InvalidDataException();
        }

        public async ValueTask DisposeAsync()
        {
            await _life.CancelAsync().ConfigureAwait(false);
            await _reader.ConfigureAwait(false);
            _life.Dispose();
        }
    }
}
