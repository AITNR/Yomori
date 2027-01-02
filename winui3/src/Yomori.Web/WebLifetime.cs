using System.Threading.RateLimiting;
using Yomori.Lan;

namespace Yomori.Web;

internal static class WebLifetime
{
    internal const int MaxBodyBytes = 4096;

    internal static void ConfigureLimits(IWebHostBuilder webHost, IServiceCollection services)
    {
        // Replace the default Kestrel loader before Listen/UseHttps. No settings
        // file or environment URL can add or reload a second endpoint.
        webHost.PreferHostingUrls(false);
        webHost.ConfigureKestrel(server =>
        {
            server.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
            server.Limits.MaxRequestBodySize = MaxBodyBytes;
        });
        services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(3));
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                var path = context.Request.Path;
                if (!path.StartsWithSegments("/api")) return RateLimitPartition.GetNoLimiter("static");
                var pairing = path.StartsWithSegments("/api/v1/pairing");
                var key = (pairing ? "pair:" : "api:") + context.Connection.RemoteIpAddress;
                return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
                {
                    Window = TimeSpan.FromMinutes(1),
                    PermitLimit = pairing ? 8 : 240,
                    QueueLimit = 0
                });
            });
        });
    }

    internal static bool IsOnlyListener(ICollection<string> urls, LanEndpointOptions options) =>
        urls.Count == 1 && Uri.TryCreate(urls.Single(), UriKind.Absolute, out var url) &&
        url.Scheme == Uri.UriSchemeHttps && url.Host == options.Address && url.Port == options.Port;

    internal static async Task WatchEndpointAsync(Func<bool> isCurrent, IHostApplicationLifetime lifetime)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(lifetime.ApplicationStopping))
                if (!isCurrent()) break;
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested) { }
        finally { lifetime.StopApplication(); }
    }

    // Monitor the verified process handle independently of HTTP traffic and subscriptions.
    internal static async Task WatchBridgeAsync(BridgeClient bridge, IHostApplicationLifetime lifetime)
    {
        try { await bridge.WaitForExitAsync(lifetime.ApplicationStopping); }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested) { }
        finally { lifetime.StopApplication(); }
    }
}
