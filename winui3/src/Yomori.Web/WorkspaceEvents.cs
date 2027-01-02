using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Yomori.Lan;
using Yomori.WebBridge;

namespace Yomori.Web;

// Each Web process serves one workspace. Only the refresh signal is shared
// across devices. Each snapshot comes from a separate Bridge authorization.
internal sealed class WorkspaceEvents(BridgeClient bridge, LanEndpointOptions endpoint, WebMediaProjection media,
    IHostApplicationLifetime lifetime, IOptions<JsonOptions> json) : BackgroundService
{
    private readonly HashSet<Subscription> _subscriptions = [];
    private readonly SemaphoreSlim _wake = new(0, 1);

    public async Task ConnectAsync(HttpContext context, string token)
    {
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, lifetime.ApplicationStopping);
        var ct = connection.Token;
        var initial = await bridge.CallAsync(new(Guid.NewGuid(), "snapshot", token), ct);
        if (!ValidSnapshot(initial))
        {
            context.Response.StatusCode = initial.Status == "unauthorized" ? StatusCodes.Status401Unauthorized : StatusCodes.Status503ServiceUnavailable;
            return;
        }
        var sub = new Subscription(token, initial.Grant!.DeviceId, initial.Snapshot!.Position, media.Scope(initial));
        lock (_subscriptions)
        {
            if (_subscriptions.Count >= 64 || _subscriptions.Count(s => s.Device == sub.Device) >= 4)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                return;
            }
            // A revoked socket can still be completing its close handshake when
            // the next subscriber arrives. Only active sockets keep polling alive.
            if (_subscriptions.All(s => s.Closed) && _wake.CurrentCount == 0) _wake.Release();
            _subscriptions.Add(sub);
        }
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await StreamAsync(socket, sub, media.Snapshot(initial), ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException) { }
        finally
        {
            lock (_subscriptions) _subscriptions.Remove(sub);
            sub.Close();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        var ct = stop.Token;
        while (!ct.IsCancellationRequested)
        {
            await _wake.WaitAsync(ct);
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(750, ct);
                Subscription[] current;
                lock (_subscriptions) current = _subscriptions.Where(s => !s.Closed).ToArray();
                if (current.Length == 0) break;
                try { await PollAsync(current, ct); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or
                    OperationCanceledException or UnauthorizedAccessException or JsonException)
                {
                    foreach (var sub in current) sub.Close();
                }
            }
        }
    }

    private async Task PollAsync(Subscription[] current, CancellationToken ct)
    {
        // A tab can join during a refresh. Poll from the oldest snapshot position,
        // never from the Bridge's opaque change marker.
        var first = current.MinBy(s => s.Position.Sequence)!;
        var cursor = first.Position;
        var change = await bridge.CallAsync(new(Guid.NewGuid(), "changes", first.Token,
            Epoch: cursor.Epoch, Sequence: cursor.Sequence), ct);
        var refresh = change.Status == "resync" || change is { Status: "ok", Changes.Length: > 0 };
        if (change.Status is not ("ok" or "resync" or "unauthorized"))
            throw new InvalidDataException("无法确认工作区变化。");
        foreach (var group in current.GroupBy(s => s.Token, StringComparer.Ordinal))
        {
            if (group.All(s => s.Closed)) continue;
            // Even with no changes every device has to prove its grant again.
            var useChange = !refresh && group.Key == first.Token;
            var reply = useChange ? change : await bridge.CallAsync(
                new(Guid.NewGuid(), refresh ? "snapshot" : "status", group.Key), ct);
            var valid = refresh ? ValidSnapshot(reply) : reply.Status == (useChange ? "ok" : "paired");
            // Desktop toggles and owner loss do not advance the Host cursor. Compare only
            // this device's scope, then obtain a fresh authorized snapshot before publishing.
            var scope = media.Scope(reply);
            var publish = refresh;
            if (!refresh && valid && group.Any(sub => sub.Scope != scope))
            {
                reply = await bridge.CallAsync(new(Guid.NewGuid(), "snapshot", group.Key), ct);
                valid = ValidSnapshot(reply);
                scope = media.Scope(reply);
                publish = true;
            }
            var snapshot = valid && publish ? media.Snapshot(reply) : null;
            foreach (var sub in group)
            {
                if (!valid || reply.Grant?.DeviceId != sub.Device || reply.Grant.Workspace != endpoint.Workspace)
                    sub.Close();
                else if (snapshot != null) sub.Publish(snapshot, scope);
            }
        }
    }

    private bool ValidSnapshot(BridgeResponse response) => response.Status == "ok" &&
        response.Grant?.Workspace == endpoint.Workspace && response.Snapshot?.Position.Epoch == endpoint.Epoch;

    private async Task StreamAsync(WebSocket socket, Subscription sub, WebSnapshot initial, CancellationToken ct)
    {
        // A single read detects disconnects on an idle stream. Clients may only close.
        using var io = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var peer = socket.ReceiveAsync(new ArraySegment<byte>(new byte[1]), io.Token);
        try
        {
            if (!sub.Closed) await SendAsync(socket, initial, false, io.Token);
            while (!sub.Closed && !peer.IsCompleted)
            {
                var available = sub.Reader.WaitToReadAsync(io.Token).AsTask();
                if (await Task.WhenAny(peer, available) == peer || !await available || sub.Closed) break;
                if (sub.Reader.TryRead(out var snapshot))
                    await SendAsync(socket, snapshot, sub.TakeResync(), io.Token);
            }
            io.CancelAfter(TimeSpan.FromSeconds(1));
            var reason = peer.IsCompleted && (await peer).MessageType != WebSocketMessageType.Close
                ? WebSocketCloseStatus.InvalidMessageType : WebSocketCloseStatus.NormalClosure;
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(reason, "closing", io.Token);
            await peer.WaitAsync(io.Token);
        }
        finally { io.Cancel(); }
    }

    private async Task SendAsync(WebSocket socket, WebSnapshot data, bool resync, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var bytes = resync
            ? JsonSerializer.SerializeToUtf8Bytes(new { kind = "snapshot", data, resync = true }, json.Value.SerializerOptions)
            : JsonSerializer.SerializeToUtf8Bytes(new { kind = "snapshot", data }, json.Value.SerializerOptions);
        await socket.SendAsync(bytes, WebSocketMessageType.Text, true, timeout.Token);
    }

    internal sealed class Subscription
    {
        private readonly Channel<WebSnapshot> _queue;
        private int _resync;
        public string Token { get; }
        public Guid Device { get; }
        public WebCursor Position { get; private set; }
        public BridgeMediaScope? Scope { get; private set; }
        public ChannelReader<WebSnapshot> Reader => _queue.Reader;
        private volatile bool _closed;
        public bool Closed => _closed;

        public Subscription(string token, Guid device, WebCursor position, BridgeMediaScope? scope = null)
        {
            (Token, Device, Position, Scope) = (token, device, position, scope);
            _queue = Channel.CreateBounded<WebSnapshot>(new BoundedChannelOptions(1)
            {
                SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
            }, _ => Interlocked.Exchange(ref _resync, 1));
        }

        public bool TakeResync() => Interlocked.Exchange(ref _resync, 0) != 0;
        public void Publish(WebSnapshot snapshot, BridgeMediaScope? scope = null)
        {
            Position = snapshot.Position;
            Scope = scope;
            _queue.Writer.TryWrite(snapshot);
        }
        public void Close()
        {
            _closed = true;
            _queue.Writer.TryComplete();
        }
    }
}
