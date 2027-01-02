using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Yomori.Lan;
using Yomori.Transport;
using static Yomori.Web.ObservationProtocol;

namespace Yomori.Web;

internal static class ObservationRoutes
{
    // The host must supply the selected endpoint's Allows predicate and a separately
    // authenticated, lifetime-bound service. W4 alone provides no input capability.
    internal static void MapObservationRoutes(this IEndpointRouteBuilder app, string cookie,
        LanEndpointOptions endpoint, Func<IPAddress?, IPAddress?, bool> allows, TimeProvider? time = null)
    {
        var clock = time ?? TimeProvider.System;
        var origin = new UriBuilder(Uri.UriSchemeHttps, endpoint.Address, endpoint.Port)
            .Uri.GetLeftPart(UriPartial.Authority);
        var stopping = app.ServiceProvider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        var limits = new Attempts(clock);
        app.Map("/api/v1/observation", async (HttpContext context) =>
        {
            var request = context.Request;
            var response = context.Response;
            response.Headers.CacheControl = "no-store";
            if (context.RequestServices.GetService<IObservationService>() is not { } service)
            {
                response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (!request.IsHttps || !string.Equals(request.Headers.Origin.ToString(), origin, StringComparison.OrdinalIgnoreCase) ||
                request.Headers["Sec-Fetch-Site"].ToString() is not ("" or "same-origin") ||
                request.Host.Host != endpoint.Address || (request.Host.Port ?? 443) != endpoint.Port ||
                context.Connection.RemoteIpAddress is not { } peer || !allows(context.Connection.LocalIpAddress, peer))
            {
                response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (!context.WebSockets.IsWebSocketRequest || request.QueryString.HasValue ||
                request.Headers.ContainsKey("Authorization") ||
                request.Headers.ContainsKey("Sec-WebSocket-Protocol") || request.ContentLength > 0 ||
                request.Headers.ContainsKey("Transfer-Encoding"))
            {
                response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            if (request.Cookies[cookie] is not { Length: 64 } token || !token.All(char.IsAsciiHexDigit) ||
                request.Headers.Cookie.ToString().Split(';').Count(part =>
                    part.TrimStart().StartsWith(cookie + "=", StringComparison.OrdinalIgnoreCase)) != 1)
            {
                response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), clock);
            using var disconnected = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted, stopping, timeout.Token);
            IObservationConnection? connection = null;
            try
            {
                connection = await service.BindAsync(token, Guid.NewGuid(), peer, disconnected.Token);
                if (connection?.Grant is not { } grant || grant.DeviceId == Guid.Empty ||
                    grant.Workspace != endpoint.Workspace || grant.Workspace == Guid.Empty ||
                    !grant.Revoked.CanBeCanceled || grant.Revoked.IsCancellationRequested ||
                    grant.ExpiresAt <= clock.GetUtcNow() || !connection.Stopped.CanBeCanceled ||
                    connection.Stopped.IsCancellationRequested || disconnected.IsCancellationRequested)
                {
                    response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                if (!limits.TryStart(grant.DeviceId))
                {
                    response.StatusCode = StatusCodes.Status429TooManyRequests;
                    return;
                }
                using var expiry = new CancellationTokenSource(grant.ExpiresAt - clock.GetUtcNow(), clock);
                using var revoked = CancellationTokenSource.CreateLinkedTokenSource(grant.Revoked, connection.Stopped, expiry.Token);
                using var registration = revoked.Token.Register(() => disconnected.CancelAsync());
                disconnected.Token.ThrowIfCancellationRequested();
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                var session = new SocketSession(socket, connection, grant, disconnected, timeout, clock);
                await session.RunAsync(endpoint.Address, peer.ToString());
            }
            catch (Exception)
            {
                // The adapter's exception may contain SDP, ICE credentials or pairing material.
                if (!response.HasStarted) response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            }
            finally
            {
                // A failed callback must not prevent joining the independent owner's cleanup.
                // Only that owner can certify release and allow the next observation.
                try { await disconnected.CancelAsync(); }
                catch (Exception) { }
                try { if (connection != null) await connection.DisposeAsync(); }
                catch (Exception) { /* Never expose adapter exception text. */ }
            }
        });
    }

    // Bound repeated reconnects as well as traffic on each socket. Keep only a minute of
    // attempt timestamps, never session cookies or a permanent list of previously used IDs.
    private sealed class Attempts(TimeProvider clock)
    {
        private readonly Queue<(Guid Device, long At)> _recent = new();

        internal bool TryStart(Guid device)
        {
            lock (_recent)
            {
                var now = clock.GetTimestamp();
                while (_recent.TryPeek(out var first) && clock.GetElapsedTime(first.At, now) >= TimeSpan.FromMinutes(1))
                    _recent.Dequeue();
                if (_recent.Count >= 64 || _recent.Count(item => item.Device == device) >= 6) return false;
                _recent.Enqueue((device, now));
                return true;
            }
        }
    }

    private sealed class SocketSession(WebSocket socket, IObservationConnection connection, DeviceGrant grant,
        CancellationTokenSource disconnected, CancellationTokenSource timeout, TimeProvider clock)
    {
        private readonly Channel<Signal> _messages = Channel.CreateBounded<Signal>(new BoundedChannelOptions(8)
            { SingleReader = true, SingleWriter = true });
        private enum Phase { Request, Pending, Answer, Confirm, Streaming }
        private volatile Phase _phase = Phase.Request;
        private WebSocketCloseStatus _status = WebSocketCloseStatus.PolicyViolation;
        private readonly IObservationInput? _input = connection.Input;
        private readonly object _inputGate = new();
        private enum InputPhase { Idle, Pending, Approved, Sending, Ending, Frozen }
        private InputPhase _inputPhase;
        private bool _stopping;
        private long _requestSequence, _step;
        private Guid _operation;
        private bool _continuous;

        // Check at socket read time, before the bounded W4 queue. No early gesture can
        // become valid by sitting behind a frame receipt while desktop approval completes.
        private bool Reserve(ObservationMessage command)
        {
            lock (_inputGate)
            {
                if (_input == null || _stopping) return false;
                switch (command.Type)
                {
                    case "inputRequest" when _inputPhase == InputPhase.Idle:
                        _inputPhase = InputPhase.Pending;
                        _step = 0;
                        return true;
                    case "inputAction" when _inputPhase == InputPhase.Approved &&
                        command.Operation == _operation && command.Step == _step + 1:
                        _step++;
                        _continuous = command.Value is "begin" or "update";
                        _inputPhase = InputPhase.Sending;
                        return true;
                    case "inputStop" when _inputPhase is InputPhase.Pending or InputPhase.Approved or InputPhase.Sending:
                        _stopping = true;
                        return true;
                    case "inputStop" when _inputPhase == InputPhase.Ending:
                        // Cancellation can cross a terminal receipt in transit.
                        return true;
                    default: return false;
                }
            }
        }

        // Produce only the closed browser shapes. The binding, request sequence, target
        // and desktop prompt are never serialized to the socket.
        private object BrowserReply(ObservationMessage reply)
        {
            lock (_inputGate)
            {
                if (_requestSequence == 0 || reply.Sequence != _requestSequence || !reply.InputEvent)
                    throw new InvalidDataException();
                switch (reply.Type)
                {
                    case "inputApproved" when _inputPhase == InputPhase.Pending:
                        _operation = reply.Operation!.Value;
                        _inputPhase = InputPhase.Approved;
                        return new { type = reply.Type, operation = _operation };
                    case "inputDenied" when _inputPhase == InputPhase.Pending:
                        _inputPhase = InputPhase.Ending;
                        return new { type = reply.Type };
                    case "inputResult" when _inputPhase == InputPhase.Sending &&
                        reply.Operation == _operation && reply.Step == _step:
                        _inputPhase = reply.Ok == true && _continuous ? InputPhase.Approved : InputPhase.Ending;
                        return new { type = reply.Type, operation = _operation, sequence = _step, ok = reply.Ok };
                    case "inputStopped":
                        _requestSequence = 0;
                        _stopping = false;
                        _inputPhase = reply.Released == true ? InputPhase.Idle : InputPhase.Frozen;
                        return new { type = reply.Type, released = reply.Released };
                    default: throw new InvalidDataException();
                }
            }
        }

        // Keep one independent read outstanding throughout local approval and negotiation.
        // A close, stop, or invalid message must cancel an in-flight open immediately.
        private async Task ReadAsync(CancellationToken io)
        {
            var buffer = new byte[MaxMessageBytes];
            var frames = new Queue<long>();
            long? heartbeat = null;
            try
            {
                while (!disconnected.IsCancellationRequested)
                {
                    var message = await ReceiveAsync(socket, buffer, io);
                    var now = clock.GetTimestamp();
                    switch (message.Type)
                    {
                        case "stop":
                            _status = WebSocketCloseStatus.NormalClosure;
                            return;
                        case "request" when _phase == Phase.Request:
                        case "answer" when _phase == Phase.Answer:
                        case "confirm" when _phase == Phase.Confirm:
                            _phase = Phase.Pending;
                            break;
                        case "heartbeat" when _phase == Phase.Streaming:
                            if (heartbeat is { } last && clock.GetElapsedTime(last, now) < TimeSpan.FromSeconds(1)) return;
                            heartbeat = now;
                            break;
                        case "frame" when _phase == Phase.Streaming:
                            while (frames.TryPeek(out var at) && clock.GetElapsedTime(at, now) >= TimeSpan.FromSeconds(1))
                                frames.Dequeue();
                            if (frames.Count >= 60) return;
                            frames.Enqueue(now);
                            break;
                        case "inputRequest" or "inputAction" or "inputStop" when _phase == Phase.Streaming:
                            if (!Reserve(message.Input!)) return;
                            break;
                        default: return;
                    }
                    if (!_messages.Writer.TryWrite(message)) return;
                }
            }
            catch (Exception) { /* No payload, close reason or parser diagnostics in logs. */ }
            finally { await disconnected.CancelAsync(); }
        }

        internal async Task RunAsync(string local, string peer)
        {
            using var io = new CancellationTokenSource();
            var read = ReadAsync(io.Token);
            var ct = disconnected.Token;
            try
            {
                var request = await _messages.Reader.ReadAsync(ct);
                if (!Current() || !grant.Channels.Contains(request.Value!, StringComparer.Ordinal)) return;
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var offer = await connection.RequestOfferAsync(request.Value!, ct).WaitAsync(ct);
                if (!VideoOnly(offer, local, "a=sendonly")) return;
                using var duration = new CancellationTokenSource(TimeSpan.FromMinutes(5), clock);
                using var registration = duration.Token.Register(() => disconnected.CancelAsync());
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                _phase = Phase.Answer;
                await SendAsync(new { type = "offer", offerSdp = offer, peerAddress = peer }, ct);
                var answer = await _messages.Reader.ReadAsync(ct);
                if (!Current()) return;
                if (ObservationSdp.VideoOnly(answer.Value, peer, "a=recvonly", offer))
                {
                    if (!await connection.AcceptAnswerAsync(answer.Value!, ct).WaitAsync(ct)) return;
                }
                else
                {
                    // Preparation authenticates the transport only. Keep reading for stop/EOF
                    // and spend the original answer budget on both legs of the proof.
                    if (!ObservationSdp.MaskedAnswer(answer.Value, offer, local) ||
                        !await connection.PrepareMaskedAnswerAsync(answer.Value!, ct).WaitAsync(ct) || !Current()) return;
                    await SendAsync(new { type = "verify" }, ct);
                    _phase = Phase.Confirm;
                    var confirmation = await _messages.Reader.ReadAsync(ct);
                    if (!Current() || !await connection.ConfirmMaskedPortAsync(confirmation.Port, ct).WaitAsync(ct)) return;
                }
                if (!Current()) return;
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                _phase = Phase.Streaming;
                await SendAsync(new { type = "ready" }, ct);
                var next = _messages.Reader.ReadAsync(ct).AsTask();
                var notification = _input?.Events.ReadAsync(ct).AsTask();
                while (true)
                {
                    if (notification != null && await Task.WhenAny(notification, next) == notification)
                    {
                        await SendAsync(BrowserReply(await notification), ct);
                        notification = _input!.Events.ReadAsync(ct).AsTask();
                        continue;
                    }
                    var message = await next;
                    if (!Current()) return;
                    if (message.Input is { } command)
                    {
                        // A local stop can overtake a command still waiting behind a W4
                        // receipt. Retire it here, never transfer it to a subsequent request.
                        if (command.Type == "inputRequest") _requestSequence = await _input!.SubmitAsync(command, ct);
                        else if (_requestSequence != 0) await _input!.SubmitAsync(command, ct);
                    }
                    else if (message.Type == "frame")
                    {
                        if (message.ReceivedAt <= 0) return;
                        await connection.AcknowledgeAsync(message.Timestamp, message.ReceivedAt, ct).WaitAsync(ct);
                    }
                    else
                    {
                        if (!await connection.HeartbeatAsync(ct).WaitAsync(ct)) return;
                        timeout.CancelAfter(TimeSpan.FromSeconds(15));
                        await SendAsync(new { type = "heartbeat" }, ct);
                    }
                    next = _messages.Reader.ReadAsync(ct).AsTask();
                }
            }
            finally
            {
                // Closing the socket must never delay the stop signal to the media owner.
                var cancelled = disconnected.CancelAsync();
                try
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                        await socket.CloseOutputAsync(_status, "closed", deadline.Token);
                }
                finally
                {
                    await io.CancelAsync();
                    await Task.WhenAll(read, cancelled);
                }
            }
        }

        // Revocation tokens may already be cancelled while their async callbacks are queued.
        private bool Current() => !disconnected.IsCancellationRequested && !connection.Stopped.IsCancellationRequested &&
            !grant.Revoked.IsCancellationRequested && grant.ExpiresAt > clock.GetUtcNow();

        private async Task SendAsync(object data, CancellationToken ct)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
            if (bytes.Length > MaxMessageBytes) throw new InvalidDataException();
            if (!Current()) throw new OperationCanceledException();
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
    }
}
