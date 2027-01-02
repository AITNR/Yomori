global using LanEndpoint = WebApiChecks.FixtureEndpoint;
global using WebApplication = WebApiChecks.FixtureBuilder;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Yomori.Lan;
using Yomori.WebBridge;
using App = Microsoft.AspNetCore.Builder.WebApplication;

namespace WebApiChecks
{
    // Only the linked copy of Program.cs uses these two aliases. TestServer never
    // binds the address, opens a certificate store or connects to the Host.
    internal sealed class FixtureBuilder(WebApplicationBuilder builder)
    {
        internal static App Application { get; private set; } = null!;
        public static FixtureBuilder CreateBuilder(WebApplicationOptions options)
        {
            var builder = App.CreateBuilder(options);
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<Yomori.Web.IObservationService>(new MediaCapabilityChecks.NoCapture());
            return new(builder);
        }
        public ILoggingBuilder Logging => builder.Logging;
        public ConfigureWebHostBuilder WebHost => builder.WebHost;
        public IServiceCollection Services => builder.Services;
        public App Build()
        {
            Application = builder.Build();
            var options = FixtureEndpoint.Options;
            Application.Urls.Add($"https://{options.Address}:{options.Port}");
            return Application;
        }
    }

    internal sealed class FixtureEndpoint(LanEndpointOptions options) : IDisposable
    {
        internal static LanEndpointOptions Options { get; private set; } = null!;
        public static FixtureEndpoint ResolveEndpoint(LanEndpointOptions options) => new(Options = options);
        public IPAddress Address { get; } = IPAddress.Parse(options.Address);
        public X509Certificate2 Certificate => throw new InvalidOperationException("Unexpected real listener");
        public bool Allows(IPAddress? local, IPAddress? remote) => local == null && remote == null;
        public bool IsCurrent() => true;
        public void Dispose() { }
    }
}

namespace Yomori.Web
{
    using WebApiChecks;

    // Use the real pairing store. Only Host data and the pipe transport are simulated.
    internal sealed class BridgeClient(Guid workspace, string pipe, int bridgePid) : IDisposable
    {
        public Task VerifyStartupAsync(string serverDirectory, Guid epoch)
        {
            if (bridgePid != 12345 || pipe != "fixture" || serverDirectory != "." || epoch != Snapshot.Position.Epoch ||
                FixtureBuilder.Application != null) throw new InvalidOperationException("Expected pre-listen bridge check");
            Sessions = new(workspace, taskEpoch: epoch);
            TaskHost = new(epoch, trackEdits: _browser is TaskBrowserRelay);
            return Task.CompletedTask;
        }
        public void Dispose() { }
        internal readonly WebSnapshot Snapshot = JsonSerializer.Deserialize<WebSnapshot>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "remote-web-overview.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        internal PairingSessionStore Sessions { get; private set; } = null!;
        internal TaskHostFixture TaskHost { get; private set; } = null!;
        private BridgeTaskDispatcher? _tasks;
        internal readonly TaskCompletionSource Exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WaitForExitAsync(CancellationToken ct) => Exited.Task.WaitAsync(ct);
        private long _sequence = 42;
        internal int ChangePolls, RefreshSignals, SnapshotReads;
        internal long Advance() => Interlocked.Increment(ref _sequence);
        private WebSnapshot Project(BridgeGrant grant)
        {
            Interlocked.Increment(ref SnapshotReads);
            var snapshot = Snapshot with { Position = Snapshot.Position with { Sequence = Interlocked.Read(ref _sequence) } };
            if (grant.Channels.Length == 2) return snapshot;
            return snapshot with
            {
                Channels = snapshot.Channels.Where(c => grant.Channels.Contains(c.Id)).ToArray(),
                Tasks = [], Today = [], Active = null, Latest = null
            };
        }
        internal BridgeRequest? Last { get; private set; }
        internal Exception? StatusFailure { get; set; }
        internal BridgeMediaProjection? Media { get; set; }
        private readonly IBrowserRelay? _browser = (IBrowserRelay?)TaskBrowserRelay.Create() ?? BrowserRelay.Create();
        public async Task<BridgeResponse> CallAsync(BridgeRequest request, CancellationToken ct)
        {
            var response = await DispatchAsync(request, ct);
            return Media?.Project(request, response) ?? response;
        }

        private async Task<BridgeResponse> DispatchAsync(BridgeRequest request, CancellationToken ct)
        {
            if (request.Id == Guid.Empty || workspace != FixtureEndpoint.Options.Workspace || pipe != "fixture")
                throw new InvalidOperationException("Invalid bridge request identity");
            Last = request;
            if (request.Method == "status" && StatusFailure != null) throw StatusFailure;
            if (request.Method == "ready")
            {
                _tasks = new(FixtureEndpoint.Options, Sessions, Sessions.AuthorizeTasks, TaskHost, TaskHost, TaskHost.SnapshotAsync);
                var app = FixtureBuilder.Application;
                if (!app.Lifetime.ApplicationStarted.IsCancellationRequested || request.Epoch != FixtureEndpoint.Options.Epoch)
                    throw new InvalidOperationException("Web ready requires a started application with the selected Host epoch");
                try
                {
                    if (_browser != null) await _browser.RunAsync(app, Sessions, TaskHost, ct).WaitAsync(TimeSpan.FromSeconds(60));
                    else await RouteChecks.RunAsync(app, this).WaitAsync(TimeSpan.FromSeconds(25));
                }
                finally { Sessions.Dispose(); app.Lifetime.StopApplication(); }
                return new(request.Id, "ready");
            }
            if (request.Method == "pair")
            {
                var ticket = Sessions.Exchange(request.Code!, request.DeviceName!);
                return new(request.Id, ticket == null ? "error" : "pending", Ticket: ticket);
            }
            if (request.Method == "logout")
                return await BridgeServer.DispatchSessionAsync(request, Sessions, FixtureEndpoint.Options,
                    (_, _, _) => throw new InvalidOperationException("Logout must not read the Host"), ct);
            if (BridgeTaskDispatcher.Handles(request.Method)) return await _tasks!.DispatchAsync(request, ct);
            if (_browser != null && request.Method != "status")
                return await BridgeServer.DispatchSessionAsync(request, Sessions, FixtureEndpoint.Options, _browser.ReadAsync, ct);
            var device = Sessions.Authorize(request.Token);
            if (request.Method == "status")
                return device == null ? new(request.Id, Sessions.IsPending(request.Token) ? "pending" : "ready")
                    : new(request.Id, "paired", Grant: new(device.DeviceId, device.DeviceName, workspace, device.Channels, device.ExpiresAt));
            if (device == null) return new(request.Id, "unauthorized");
            var grant = new BridgeGrant(device.DeviceId, device.DeviceName, workspace, device.Channels, device.ExpiresAt);
            if (request.Method == "changes")
            {
                Interlocked.Increment(ref ChangePolls);
                if (Interlocked.CompareExchange(ref _sequence, 43, 42) == 42) return new(request.Id, "resync");
                if (request.Sequence != Interlocked.Read(ref _sequence))
                {
                    Interlocked.Increment(ref RefreshSignals);
                    return new(request.Id, "ok", Grant: grant, Changes: [new(0, "refresh", null)]);
                }
            }
            return request.Method switch
            {
                "snapshot" => new(request.Id, "ok", Grant: grant, Snapshot: Project(grant)),
                "history" => new(request.Id, "ok", History: [Snapshot.Active!], More: true),
                "activity" => new(request.Id, "ok", Activity: []),
                "logs" => new(request.Id, "ok", Lines: []),
                "changes" => new(request.Id, "ok", Grant: grant, Changes: []),
                _ => new(request.Id, "error")
            };
        }
    }
}
