global using WebPrivacy = WebDualBrowserChecks.SendGate;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Http.Features;

namespace WebDualBrowserChecks;

// TestServer buffers frames even when its client stops reading. Pause a real
// server-side SendAsync instead, leaving WorkspaceEvents' queue and timeout intact.
internal sealed class SendGate
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _armed;

    internal void Arm() => Interlocked.Exchange(ref _armed, 1);
    internal Task WaitAsync(CancellationToken ct) => _entered.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
    internal void Release() => _release.TrySetResult();

    // WebPrivacy is the first middleware in the linked Web entry point. Decorate
    // only the TestServer socket explicitly tagged by our in-memory client.
    internal static Task<int> RunAsync(Func<Task<int>> run) => Yomori.Web.WebPrivacy.RunAsync(run);
    internal static Task HandleAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Items[typeof(SendGate)] is SendGate gate)
        {
            var feature = context.Features.Get<IHttpWebSocketFeature>() ?? throw new InvalidDataException();
            context.Features.Set<IHttpWebSocketFeature>(new Feature(feature, gate));
        }
        return Yomori.Web.WebPrivacy.HandleAsync(context, next);
    }

    private sealed class Feature(IHttpWebSocketFeature inner, SendGate gate) : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => inner.IsWebSocketRequest;
        public async Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) => new Socket(await inner.AcceptAsync(context), gate);
    }

    private sealed class Socket(WebSocket inner, SendGate gate) : WebSocket
    {
        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref gate._armed, 0) == 1)
            {
                gate._entered.TrySetResult();
                await gate._release.Task.WaitAsync(ct);
            }
            await inner.SendAsync(buffer, type, end, ct);
        }

        public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;
        public override string? CloseStatusDescription => inner.CloseStatusDescription;
        public override WebSocketState State => inner.State;
        public override string? SubProtocol => inner.SubProtocol;
        public override void Abort() => inner.Abort();
        public override void Dispose() => inner.Dispose();
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct) =>
            inner.ReceiveAsync(buffer, ct);
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) =>
            inner.CloseAsync(status, description, ct);
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) =>
            inner.CloseOutputAsync(status, description, ct);
    }
}
