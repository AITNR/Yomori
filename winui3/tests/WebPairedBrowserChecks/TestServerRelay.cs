global using WebApplication = TestBuilder;
global using LanEndpoint = TestEndpoint;
global using WebPrivacy = PairedChecks;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Yomori.Lan;
using Yomori.Web;
using App = Microsoft.AspNetCore.Builder.WebApplication;

// Aliases apply to the linked Web entry point. It builds its own complete pipeline.
// No Kestrel listener, certificate store, real workspace or browser control route.
internal sealed class TestEndpoint(LanEndpointOptions options) : IDisposable
{
    public static TestEndpoint ResolveEndpoint(LanEndpointOptions options) => new(options);
    public IPAddress Address { get; } = IPAddress.Parse(options.Address);
    public X509Certificate2 Certificate => throw new InvalidOperationException();
    public bool IsCurrent() => true;
    public bool Allows(IPAddress? local, IPAddress? peer) => Address.Equals(peer) &&
        Yomori.Lan.LanEndpoint.Allows(Address, options.PrefixLength, local, peer);
    public void Dispose() { }
}

internal sealed class TestBuilder(WebApplicationBuilder builder)
{
    internal static readonly TaskCompletionSource<App> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static TestBuilder CreateBuilder(WebApplicationOptions options)
    {
        var builder = App.CreateBuilder(options);
        builder.WebHost.UseTestServer();
        return new(builder);
    }
    internal ILoggingBuilder Logging => builder.Logging;
    internal ConfigureWebHostBuilder WebHost => builder.WebHost;
    internal IServiceCollection Services => builder.Services;
    internal App Build()
    {
        var observation = builder.Services.LastOrDefault(item => item.ServiceType == typeof(IObservationService) &&
            item.ImplementationInstance is IObservationService);
        if (observation?.ImplementationInstance is IObservationService service)
        {
            builder.Services.Remove(observation);
            builder.Services.AddSingleton<IObservationService>(PairedPipeDiagnostics.Wrap(service));
        }
        var app = builder.Build();
        var endpoint = app.Services.GetRequiredService<LanEndpointOptions>();
        app.Urls.Add($"https://{endpoint.Address}:{endpoint.Port}");
        app.Use((context, next) =>
        {
            context.Connection.LocalIpAddress = context.Connection.RemoteIpAddress = IPAddress.Parse(endpoint.Address);
            return next(context);
        });
        app.Lifetime.ApplicationStarted.Register(() => Started.SetResult(app));
        return app;
    }
}

internal static partial class PairedChecks
{
    private static int _wssFrameWrites;

    private static object Trace(uint stamp) => new { wssFrameWrites = Volatile.Read(ref _wssFrameWrites),
        pipe = PairedPipeDiagnostics.Snapshot(stamp) };

    internal static Task HandleAsync(HttpContext context, RequestDelegate next) =>
        Yomori.Web.WebPrivacy.HandleAsync(context, next);

    private static async Task<int> RunTestServerAsync(Func<Task<int>> runWeb, CancellationToken ct)
    {
        var run = runWeb();
        var started = TestBuilder.Started.Task;
        if (await Task.WhenAny(run, started).WaitAsync(ct) == run) return await run;
        var app = await started;
        using var http = app.GetTestClient();
        http.BaseAddress = new Uri(app.Urls.Single());
        var sockets = new Dictionary<string, Relay>();
        using var commands = new StreamReader(Console.OpenStandardInput());
        Console.WriteLine("started");
        try
        {
            while (await commands.ReadLineAsync(ct) is { } line)
            {
                using var input = JsonDocument.Parse(line);
                var value = input.RootElement;
                var op = value.GetProperty("op").GetString();
                if (op == "stop") { Require(sockets.Count == 0); break; }
                object result = new { };
                if (op == "http") result = await HttpAsync(http, value, ct);
                else
                {
                    var path = value.GetProperty("path").GetString()!;
                    Require(path is "/api/v1/events" or "/api/v1/observation");
                    if (op == "trace") result = Trace(value.GetProperty("stamp").GetUInt32());
                    else if (op == "open")
                    {
                        var ws = app.GetTestServer().CreateWebSocketClient();
                        ws.ConfigureRequest = request =>
                        {
                            request.Headers.Origin = value.GetProperty("origin").GetString();
                            request.Headers.Cookie = value.GetProperty("cookie").GetString();
                        };
                        var url = new Uri(value.GetProperty("url").GetString()!);
                        Require(url.Scheme == "wss" && url.Authority == http.BaseAddress.Authority && url.PathAndQuery == path);
                        sockets.Add(path, new Relay(await ws.ConnectAsync(url, ct), path == "/api/v1/events", ct));
                    }
                    else if (op == "send" && path == "/api/v1/observation")
                    {
                        var bytes = value.GetProperty("data").GetBytesFromBase64();
                        await sockets[path].SendAsync(bytes, ct);
                        try
                        {
                            using var message = JsonDocument.Parse(bytes);
                            if (message.RootElement.GetProperty("type").GetString() == "frame")
                                Interlocked.Increment(ref _wssFrameWrites);
                        }
                        catch (Exception) { }
                    }
                    else if (op == "poll")
                    {
                        var relay = sockets[path];
                        result = await relay.PollAsync(ct);
                        if (relay.Closed) { sockets.Remove(path); relay.Dispose(); }
                    }
                    else throw new InvalidDataException();
                }
                Console.WriteLine(JsonSerializer.Serialize(result));
            }
        }
        finally
        {
            foreach (var socket in sockets.Values) socket.Dispose();
            app.Lifetime.StopApplication();
        }
        return await run.WaitAsync(ct);
    }

    private static async Task<object> HttpAsync(HttpClient http, JsonElement value, CancellationToken ct)
    {
        var target = value.GetProperty("path").GetString()!;
        var method = value.GetProperty("method").GetString()!;
        Require(method == "GET" && (target is "/" or "/icon-192.png" or "/icon-512.png" or "/manifest.webmanifest"
            or "/api/v1/status" or "/api/v1/overview" or "/api/v1/permissions" || target.StartsWith("/assets/", StringComparison.Ordinal))
            || method == "POST" && target == "/api/v1/pairing/exchange");
        using var request = new HttpRequestMessage(new HttpMethod(method), target);
        if (value.GetProperty("body") is { ValueKind: JsonValueKind.String } body)
            request.Content = new ByteArrayContent(body.GetBytesFromBase64());
        foreach (var header in value.GetProperty("headers").EnumerateObject())
        {
            if (header.Name is "connection" or "content-length") continue;
            if (!request.Headers.TryAddWithoutValidation(header.Name, header.Value.GetString()))
                request.Content?.Headers.TryAddWithoutValidation(header.Name, header.Value.GetString());
        }
        using var response = await http.SendAsync(request, ct);
        var headers = response.Headers.Concat(response.Content.Headers).ToDictionary(h => h.Key.ToLowerInvariant(),
            h => h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) ? h.Value.Single() : string.Join(", ", h.Value));
        return new { status = (int)response.StatusCode, headers, body = await response.Content.ReadAsByteArrayAsync(ct) };
    }

    // Keep a single outstanding read per socket. Never hold up a browser write or
    // a local decision while waiting for the other end to send a message.
    private sealed class Relay(WebSocket socket, bool workspace, CancellationToken lifetime) : IDisposable
    {
        private readonly byte[] _buffer = new byte[65536];
        private Task<WebSocketReceiveResult>? _pending;
        internal bool Closed { get; private set; }
        internal Task SendAsync(byte[] bytes, CancellationToken ct) =>
            socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
        internal async Task<object> PollAsync(CancellationToken ct)
        {
            _pending ??= socket.ReceiveAsync(new ArraySegment<byte>(_buffer), lifetime);
            if (!_pending.IsCompleted) return new { };
            var result = await _pending;
            _pending = null;
            if (result.MessageType == WebSocketMessageType.Close)
            {
                Closed = true;
                // WorkspaceEvents waits for a reply. ObservationRoutes has already
                // canceled its reader and released its TestServer endpoint.
                if (workspace) await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
                return new { close = (int)result.CloseStatus!, reason = result.CloseStatusDescription };
            }
            Require(result.MessageType == WebSocketMessageType.Text && result.EndOfMessage);
            return new { data = _buffer[..result.Count] };
        }
        public void Dispose() => socket.Dispose();
    }
}
