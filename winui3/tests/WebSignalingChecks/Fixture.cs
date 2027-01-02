using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Yomori.Lan;
using Yomori.Web;

// Real ASP.NET handlers, pairing, desktop approval, observation session and lease. Addresses are
// TestServer connection metadata. No socket listener, desktop capture, encoder, or ICE.
internal sealed class Fixture : IObservationService, IWebObservationApproval, IWebObservationPlatform, IAsyncDisposable
{
    internal const string Origin = "https://192.168.10.5:8443";
    private const string Endpoint = "wss://192.168.10.5:8443/api/v1/observation";
    internal const string Local = "192.168.10.5", Peer = "192.168.10.6";
    private const string Cookie = "yomori_lan_session";
    internal readonly Clock Clock = new();
    internal readonly CancellationTokenSource Lost = new();
    internal readonly PairingSessionStore Sessions;
    internal readonly LanObservationApproval Approval;
    internal readonly WebObservationSession Owner;
    internal readonly WebApplication App;
    internal readonly LanEndpointOptions Options = new(Guid.NewGuid(), Guid.NewGuid(), "fixture", Guid.NewGuid(),
        Local, 24, 8443, "fixture");
    internal readonly Guid Generation = Guid.NewGuid();
    internal readonly TaskCompletionSource<WebObservationPrompt> Prompt = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly CancellationToken Ct;
    internal int Binds, Prompts, Opens, Answers, Releases, Receipts, Disposals;
    internal long LastReceivedAt;
    internal bool Accept = true, ThrowOnAnswer;
    internal string? Offer = Sdp(Local, "sendonly");
    internal Binding Last = null!;

    internal Fixture(CancellationToken ct, bool service = true, bool enabled = true)
    {
        Ct = ct;
        Sessions = new(Options.Workspace, Clock);
        Approval = new(Options, Sessions, Clock);
        Owner = new(Sessions, Options, this, this, input: null, enabled: enabled, clock: Clock);
        // Only the in-memory fixture simulates these three host prerequisites.
        if (enabled && (!Approval.Bind(Owner.StopAsync, hostAuthorized: true, trustedComponentsReady: true,
            realFramesVerified: true) || !Approval.Handle(new("observation-enable")).Accepted))
            throw new InvalidOperationException("Unable to initialize the isolated approval owner.");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        if (service) builder.Services.AddSingleton<IObservationService>(this);
        App = builder.Build();
        App.UseWebSockets();
        App.MapObservationRoutes(Cookie, Options,
            (local, remote) => LanEndpoint.Allows(IPAddress.Parse(Local), Options.PrefixLength, local, remote), Clock);
    }

    internal string Pair(string channel = "ch-a", bool approve = true)
    {
        var ticket = Sessions.Exchange(Sessions.IssueCode().Code!, "test device")!;
        var id = Sessions.State().Devices.Single(d => d.Confirmation != null).DeviceId;
        if (approve && !Sessions.Approve(id, [channel])) throw new InvalidOperationException("Fixture pairing failed");
        return ticket.Token;
    }

    internal Task<WebSocket> ConnectAsync(string? token, string? origin = Origin, string suffix = "",
        Action<HttpRequest>? configure = null, bool secure = true)
    {
        var client = App.GetTestServer().CreateWebSocketClient();
        client.ConfigureRequest = req =>
        {
            req.HttpContext.Connection.LocalIpAddress = IPAddress.Parse(Local);
            req.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse(Peer);
            if (token != null) req.Headers.Cookie = Cookie + "=" + token;
            if (origin != null) req.Headers.Origin = origin;
            configure?.Invoke(req);
        };
        return client.ConnectAsync(new Uri((secure ? Endpoint : Endpoint.Replace("wss:", "ws:")) + suffix), Ct);
    }

    public ValueTask<IObservationConnection?> BindAsync(string cookie, Guid id, IPAddress peer, CancellationToken disconnected)
    {
        Interlocked.Increment(ref Binds);
        var connection = Owner.Bind(cookie, id, peer, disconnected);
        return ValueTask.FromResult<IObservationConnection?>(connection == null ? null :
            Last = new Binding(this, connection, id, disconnected));
    }

    internal sealed class Binding(Fixture f, WebObservationSession.Connection connection, Guid id, CancellationToken disconnected)
        : IObservationConnection
    {
        internal readonly Guid Id = id;
        internal readonly CancellationToken Disconnected = disconnected;
        internal readonly TaskCompletionSource<bool> Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DeviceGrant Grant => connection.Grant;
        public CancellationToken Stopped => connection.Stopped;
        public Task<string?> RequestOfferAsync(string channelId, CancellationToken ct) => connection.RequestOfferAsync(channelId, ct);
        public Task<bool> AcceptAnswerAsync(string answerSdp, CancellationToken ct)
        {
            Interlocked.Increment(ref f.Answers);
            if (f.ThrowOnAnswer) throw new InvalidDataException(answerSdp);
            return connection.AcceptAnswerAsync(answerSdp, ct);
        }
        public Task<bool> HeartbeatAsync(CancellationToken ct) => connection.HeartbeatAsync(ct);
        public async Task AcknowledgeAsync(uint rtpTimestamp, long receivedAt, CancellationToken ct)
        {
            await connection.AcknowledgeAsync(rtpTimestamp, receivedAt, ct);
            Interlocked.Increment(ref f.Receipts);
            f.LastReceivedAt = receivedAt;
        }
        public async ValueTask DisposeAsync()
        {
            await connection.DisposeAsync();
            Interlocked.Increment(ref f.Disposals);
            Released.TrySetResult(await connection.Released);
        }
    }

    public Task<bool> ApproveAsync(WebObservationPrompt prompt, CancellationToken stopped)
    {
        Interlocked.Increment(ref Prompts);
        var result = Approval.ApproveAsync(prompt, stopped);
        Prompt.TrySetResult(prompt);
        return result;
    }

    internal LanObservationReview Review => Approval.Handle(new("observation-status")).Status.Review
        ?? throw new InvalidOperationException("Expected a desktop review.");
    internal bool Decide(LanObservationReview review, bool allow) => Approval.Handle(
        new(allow ? "observation-approve" : "observation-deny", Observation: review)).Accepted;
    public void Complete(Guid id, bool released) => Approval.Complete(id, released);
    public WebObservationWindow Inspect(string channel) => new(Options.Workspace, Options.Epoch, channel, Generation,
        "Synthetic window", 320, 180, true, Lost.Token);
    public IWebObservationSource CreateSource(WebObservationWindow window, TimeProvider clock) => new Media(this);
    public IWebObservationSender CreateSender(Guid id, IPAddress local, IPAddress peer) =>
        local.ToString() == Local && peer.ToString() == Peer ? new Media(this) : throw new InvalidOperationException();

    private sealed class Media(Fixture f) : IWebObservationSource, IWebObservationSender
    {
        private bool _read;
        public CancellationToken Lost => f.Lost.Token;
        public Task<bool> OpenAsync(CancellationToken stopped)
        {
            Interlocked.Increment(ref f.Opens);
            return Task.FromResult(true);
        }
        public async ValueTask<WebObservationH264?> ReadLatestAsync(CancellationToken stopped)
        {
            if (_read)
            {
                f.Sent.TrySetResult(); // The previous send has already been recorded by the owner.
                await Task.Delay(Timeout.Infinite, stopped);
            }
            _read = true;
            return new(f.Generation, 7, f.Clock.GetTimestamp(), 1000, 320, 180, true,
                new byte[] { 0, 0, 1, 0x67, 1, 0, 0, 1, 0x68, 2, 0, 0, 1, 0x65, 3 });
        }
        public Task<string?> CreateOfferAsync(CancellationToken stopped) => Task.FromResult(f.Offer);
        public Task<bool> AcceptAnswerAsync(string sdp, CancellationToken stopped) =>
            Task.FromResult(f.Accept && sdp == Sdp(Peer, "recvonly"));
        public ValueTask<uint?> SendH264Async(WebObservationH264 frame, CancellationToken stopped) => new(uint.MaxValue);
        public Task<bool> ReleaseAsync()
        {
            Interlocked.Increment(ref f.Releases);
            return Task.FromResult(true);
        }
    }

    internal static string Sdp(string address, string direction) => string.Join("\r\n",
        "v=0", "o=- 1 1 IN IP4 0.0.0.0", "s=-", "t=0 0", "m=video 51000 UDP/TLS/RTP/SAVPF 96",
        "c=IN IP4 " + address, "a=mid:0", "a=" + direction, "a=rtcp-mux", "a=rtpmap:96 H264/90000",
        "a=ice-ufrag:fixture", "a=ice-pwd:" + new string('z', 24), "a=setup:" + (direction == "recvonly" ? "active" : "actpass"),
        "a=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("00", 32)),
        "a=candidate:1 1 UDP 1234 " + address + " 51000 typ host", "");

    internal Task SendAsync(WebSocket socket, string json, bool last = true) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, last, Ct);

    internal async Task<JsonElement> ReceiveAsync(WebSocket socket)
    {
        var data = new byte[ObservationProtocol.MaxMessageBytes];
        var result = await socket.ReceiveAsync(data, Ct);
        if (result.MessageType != WebSocketMessageType.Text || !result.EndOfMessage)
            throw new InvalidDataException("Expected a text signaling response.");
        return JsonSerializer.Deserialize<JsonElement>(data.AsSpan(0, result.Count));
    }

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync(Ct);
        await App.DisposeAsync();
        Approval.Close();
        await Owner.DisposeAsync();
        Sessions.Dispose();
        Lost.Dispose();
    }
}
