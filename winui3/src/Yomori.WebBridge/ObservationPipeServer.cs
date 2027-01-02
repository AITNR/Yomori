using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Runtime.CompilerServices;
using Yomori.Lan;
using Yomori.Transport;

[assembly: InternalsVisibleTo("WebObservationPipeChecks")]

namespace Yomori.WebBridge;

// Owned by the Bridge, alongside (and independent of) BridgeServer. Supply one
// trusted session per workspace and link stopping to LanControl.Stopping.
// Never dispatch observations via the read or task pipe.
internal sealed class ObservationPipeServer(WebObservationSession session, WebInputSession? input = null)
{
    private readonly string _name = ObservationWire.Name(session.Endpoint.Workspace,
        Path.GetFullPath("../server", AppContext.BaseDirectory));
    private readonly string _webImage = Path.GetFullPath("../web/Yomori.Web.exe", AppContext.BaseDirectory);
    private readonly ConcurrentDictionary<Guid, byte> _bindings = new();

    internal async Task RunAsync(Process web, CancellationToken stopping)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        // Bound both idle handshakes and established pipes. A pending local decision does
        // not prevent another device from connecting. Only the session can claim media.
        var workers = Enumerable.Range(0, 4).Select(_ => ListenAsync(web, lifetime.Token)).ToArray();
        try { await Task.WhenAny(Task.WhenAny(workers), web.WaitForExitAsync(lifetime.Token)).ConfigureAwait(false); }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
    }

    private async Task ListenAsync(Process web, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            using var pipe = LocalPipe.ListenForMediumClient(_name);
            try
            {
                await pipe.WaitForConnectionAsync(stopping).ConfigureAwait(false);
                var pid = LocalPipe.VerifyWebClient(pipe, web, _webImage);
                await HandleAsync(pipe, pid, stopping).ConfigureAwait(false);
            }
            catch (Exception) { /* One failure closes only this pipe. No credentials or SDP in diagnostics. */ }
        }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, int pid, CancellationToken stopping)
    {
        using var disconnected = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        disconnected.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = disconnected.Token;
        var endpoint = session.Endpoint;
        var expected = new ObservationHello(endpoint.Workspace, endpoint.Epoch, ObservationWire.Version,
            LocalPipe.Build, pid, Environment.ProcessId);
        if (await ObservationWire.ReadAsync<ObservationHello>(pipe, ct).ConfigureAwait(false) != expected) return;
        await ObservationWire.WriteAsync(pipe, expected, ct).ConfigureAwait(false);
        var bind = await ObservationWire.ReadAsync<ObservationBind>(pipe, ct).ConfigureAwait(false);
        var connectionId = bind.ConnectionId;
        if (!ObservationWire.ValidCookie(bind.Cookie) || connectionId == Guid.Empty ||
            !IPAddress.TryParse(bind.Peer, out var peer) || bind.Peer != peer.ToString() ||
            !_bindings.TryAdd(connectionId, 0)) return;
        try
        {
            // Bind rechecks the selected private subnet and consumes the original pairing
            // cookie. Only this connection's grant and trusted target snapshots can be used.
            await using var owner = session.Bind(bind.Cookie, connectionId, peer, ct);
            bind = null; // No pairing material retained by the long-lived async state machine.
            if (owner == null) return;
            using var revoked = owner.Stopped.Register(() => disconnected.CancelAsync());
            var grant = owner.Grant;
            var channels = grant.Channels.Where(ObservationWire.Channel).ToArray();
            if (channels.Length == 0 || owner.Invalidated) return;
            var binding = Guid.NewGuid();
            await ObservationWire.WriteAsync(pipe, new ObservationGrant(connectionId, binding, grant.DeviceId,
                grant.DeviceName, channels, grant.ExpiresAt, Input: input != null), ct).ConfigureAwait(false);
            await ExchangeAsync(pipe, owner, binding, endpoint.Address, peer.ToString(), disconnected).ConfigureAwait(false);
        }
        finally { _bindings.TryRemove(connectionId, out _); }
    }

    private static async Task<ObservationMessage> ReadCommandAsync(Stream pipe, CancellationTokenSource disconnected)
    {
        try { return await ObservationWire.ReadAsync<ObservationMessage>(pipe, disconnected.Token).ConfigureAwait(false); }
        catch
        {
            // Invalidate even when an adapter has not returned its Task yet.
            await disconnected.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task ExchangeAsync(NamedPipeServerStream pipe, WebObservationSession.Connection owner,
        Guid binding, string local, string peer, CancellationTokenSource disconnected)
    {
        var ct = disconnected.Token;
        disconnected.CancelAfter(TimeSpan.FromSeconds(5));
        var next = ReadCommandAsync(pipe, disconnected);
        var inputs = input == null ? null : new ObservationInputFlow(input, owner, binding);
        var frames = new Queue<long>();
        long? heartbeat = null;
        string? offer = null;
        bool verifying = false, streaming = false;
        try
        {
            long sequence = 0;
            while (!owner.Invalidated)
            {
                // One writer for all replies. A desktop decision can take up to a minute.
                // Keep receiving frames, heartbeats, cancellation and EOF throughout.
                if (inputs?.Notification is { } notification &&
                    await Task.WhenAny(next, notification).ConfigureAwait(false) == notification)
                {
                    var update = await inputs.TakeAsync().ConfigureAwait(false);
                    if (owner.Invalidated) return;
                    await ObservationWire.WriteAsync(pipe, update, ct).ConfigureAwait(false);
                    continue;
                }
                var command = await next.ConfigureAwait(false);
                if (owner.Invalidated || command.Binding != binding || command.Sequence != ++sequence ||
                    (!command.Plain && !command.Confirmation && !command.FrameReceipt && !command.InputCommand)) return;
                // Keep a read outstanding during local review, acquisition and negotiation.
                // EOF or a pipelined command interrupts the wait without an approval timeout.
                next = ReadCommandAsync(pipe, disconnected);
                if (owner.Invalidated || next.IsCompleted) return;
                ObservationMessage reply;
                switch (command)
                {
                    case { Type: "request", Value: { } channel, Timestamp: null } when sequence == 1 &&
                        ObservationWire.Channel(channel) && owner.Grant.Channels.Contains(channel, StringComparer.Ordinal):
                        disconnected.CancelAfter(TimeSpan.FromSeconds(30));
                        var request = owner.RequestOfferAsync(channel, ct);
                        if (await Task.WhenAny(next, request).ConfigureAwait(false) == next) return;
                        offer = await request.ConfigureAwait(false);
                        if (!ObservationSdp.VideoOnly(offer, local, "a=sendonly")) return;
                        disconnected.CancelAfter(TimeSpan.FromSeconds(10));
                        reply = new(binding, sequence, "offer", offer);
                        break;
                    case { Type: "prepare", Value: { } masked, Timestamp: null } when sequence == 2 &&
                        ObservationSdp.MaskedAnswer(masked, offer, local):
                        var prepared = owner.PrepareMaskedAnswerAsync(masked, ct);
                        if (await Task.WhenAny(next, prepared).ConfigureAwait(false) == next || !await prepared.ConfigureAwait(false)) return;
                        offer = null;
                        verifying = true;
                        reply = new(binding, sequence, "verify");
                        break;
                    case { Confirmation: true } when sequence == 3 && verifying:
                    case { Type: "answer", Value: { } sdp, Timestamp: null } when sequence == 2 && offer != null &&
                        ObservationSdp.VideoOnly(sdp, peer, "a=recvonly", offer):
                        var accepted = verifying ? owner.ConfirmMaskedPortAsync(command.Port!.Value, ct) :
                            owner.AcceptAnswerAsync(command.Value!, ct);
                        if (await Task.WhenAny(next, accepted).ConfigureAwait(false) == next || !await accepted.ConfigureAwait(false)) return;
                        offer = null;
                        verifying = false;
                        streaming = true;
                        disconnected.CancelAfter(TimeSpan.FromSeconds(15));
                        reply = new(binding, sequence, "ready");
                        break;
                    case { Type: "heartbeat", Value: null, Timestamp: null } when streaming:
                        if (heartbeat.HasValue && Stopwatch.GetElapsedTime(heartbeat.Value) < TimeSpan.FromSeconds(1)) return;
                        heartbeat = Stopwatch.GetTimestamp();
                        if (!await owner.HeartbeatAsync(ct).ConfigureAwait(false)) return;
                        disconnected.CancelAfter(TimeSpan.FromSeconds(15));
                        reply = new(binding, sequence, "heartbeat");
                        break;
                    case { Type: "frame", Value: null, Timestamp: { } timestamp, ReceivedAt: { } receivedAt }
                        when streaming && command.FrameReceipt:
                        var now = Stopwatch.GetTimestamp();
                        while (frames.TryPeek(out var at) && Stopwatch.GetElapsedTime(at, now) >= TimeSpan.FromSeconds(1))
                            frames.Dequeue();
                        if (frames.Count >= 60) return;
                        frames.Enqueue(now);
                        await owner.AcknowledgeAsync(timestamp, receivedAt, ct).ConfigureAwait(false);
                        // Local flow control only. A receipt is never a heartbeat or proof of a frame.
                        reply = new(binding, sequence, "received");
                        break;
                    case { Type: "inputRequest" or "inputAction" or "inputStop" } when streaming && inputs != null:
                        if (!inputs.Accept(command)) return;
                        reply = new(binding, sequence, "inputReceived");
                        break;
                    default: return;
                }
                if (owner.Invalidated || next.IsCompleted) return;
                await ObservationWire.WriteAsync(pipe, reply, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            // Notify both peers before joining the owner's potentially late resource release.
            var cancel = disconnected.CancelAsync();
            pipe.Dispose();
            if (inputs != null) await inputs.CloseAsync().ConfigureAwait(false);
            try { await next.ConfigureAwait(false); } catch (Exception) { }
            await cancel.ConfigureAwait(false);
        }
    }
}
