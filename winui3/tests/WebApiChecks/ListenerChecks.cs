using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Yomori.Lan;
using Yomori.Web;
using App = Microsoft.AspNetCore.Builder.WebApplication;

namespace WebApiChecks;

internal static class ListenerChecks
{
    public static async Task RunAsync(Action<bool, string> check, CancellationToken ct)
    {
        // Windows Schannel needs a named key. Use a unique, non-exportable test key just
        // like CreateLocal, but never install a certificate or persist the public issuer.
        var name = "WebApiChecks." + Guid.NewGuid().ToString("N");
        using var serverKey = CngKey.Create(CngAlgorithm.ECDsaP256, name, new()
        {
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.Signing
        });
        try { await CheckListenerAsync(serverKey, check, ct); }
        finally
        {
            serverKey.Delete();
            check(!CngKey.Exists(name), "temporary Schannel test key removed");
        }
    }

    private static async Task CheckListenerAsync(CngKey serverKey, Action<bool, string> check, CancellationToken ct)
    {
        var options = FixtureEndpoint.Options;
        var selected = new IPEndPoint(IPAddress.Parse(options.Address), options.Port);
        using var key = new ECDsaCng(serverKey);
        using var certificate = LanCertificates.Issue(selected.Address, key, out var issuer);
        using var root = new X509Certificate2(issuer);
        var now = DateTimeOffset.UtcNow;
        var expired = new DateTimeOffset(certificate.NotAfter).AddMinutes(1);
        var other = IPAddress.Parse("192.168.3.132");
        check(!root.HasPrivateKey && expired < root.NotAfter && LanCertificates.Matches(certificate, selected.Address, now) &&
            !LanCertificates.Matches(certificate, other, now) && !LanCertificates.Matches(certificate, selected.Address, expired),
            "LAN issuer produces a valid IP-specific leaf that expires before the public root");

        var builder = App.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.Logging.ClearProviders();
        builder.Configuration["Kestrel:Endpoints:Unexpected:Url"] = "http://127.0.0.1:5301";
        builder.WebHost.UseUrls("http://127.0.0.1:5302").PreferHostingUrls(true);
        WebLifetime.ConfigureLimits(builder.WebHost, builder.Services);
        builder.WebHost.ConfigureKestrel(server => server.Listen(selected, listen => listen.UseHttps(certificate)));
        var transport = new MemoryTransport();
        builder.Services.RemoveAll<IConnectionListenerFactory>();
        builder.Services.AddSingleton<IConnectionListenerFactory>(transport);
        await using var app = builder.Build();
        var requests = 0;
        app.Use(WebPrivacy.HandleAsync);
        app.Use(async (context, next) =>
        {
            Interlocked.Increment(ref requests);
            if (context.Request.Host.Value != selected.ToString() || !Yomori.Lan.LanEndpoint.Allows(selected.Address,
                    options.PrefixLength, context.Connection.LocalIpAddress, context.Connection.RemoteIpAddress))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await next(context);
        });
        app.UseRateLimiter();
        app.MapStaticSite(options);
        await app.StartAsync(ct);
        try
        {
            check(transport.Bound.SequenceEqual([selected]) && WebLifetime.IsOnlyListener(app.Urls, options),
                "Kestrel ignores extra configured URLs and endpoints and binds only the approved HTTPS listener");
            check(!WebLifetime.IsOnlyListener([$"http://{selected}"], options) &&
                !WebLifetime.IsOnlyListener([$"https://{selected}", "https://127.0.0.1"], options),
                "listener check rejects HTTP and duplicate addresses");
            var limits = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits;
            check(limits.MaxRequestBodySize == WebLifetime.MaxBodyBytes, "Kestrel bounds chunked bodies");

            await RejectAsync("untrusted issuer", selected.Address, now, null, SslPolicyErrors.RemoteCertificateChainErrors,
                X509ChainStatusFlags.PartialChain | X509ChainStatusFlags.UntrustedRoot);
            await RejectAsync("wrong IP", other, now, root, SslPolicyErrors.RemoteCertificateNameMismatch, X509ChainStatusFlags.NoError);
            await RejectAsync("expired leaf", selected.Address, expired, root, SslPolicyErrors.RemoteCertificateChainErrors,
                X509ChainStatusFlags.NotTimeValid);

            var shutdown = app.WaitForShutdownAsync(ct);
            await transport.ExchangeAsync(async stream =>
            {
                using var tls = new SslStream(stream);
                await tls.AuthenticateAsClientAsync(ClientOptions(selected.Address, now, root), ct);
                check(tls.IsAuthenticated && tls.IsEncrypted && certificate.Equals(tls.RemoteCertificate),
                    "Kestrel presents the LAN leaf for its trusted IP");
                // HEAD exercises the production homepage over HTTP/1.1 and leaves no body before EOF.
                await tls.WriteAsync(Encoding.ASCII.GetBytes($"HEAD / HTTP/1.1\r\nHost: {selected}\r\n\r\n"), ct);
                using var reader = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
                var status = await reader.ReadLineAsync(ct);
                var headers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (await reader.ReadLineAsync(ct) is { Length: > 0 } line) headers.Add(line);
                check(status == "HTTP/1.1 200 OK" && headers.Contains("Content-Type: text/html; charset=utf-8") &&
                    headers.Contains("X-Frame-Options: DENY") && Volatile.Read(ref requests) == 1,
                    "one HTTPS request reaches the production homepage on the selected listener");
                var eof = reader.ReadLineAsync(ct);
                check(!eof.IsCompleted, "HTTPS connection remains open before certificate expiry");
                await WebLifetime.WatchEndpointAsync(() => LanCertificates.Matches(certificate, selected.Address, expired),
                    app.Lifetime).WaitAsync(ct);
                check(await eof == null, "expiry closes the idle HTTPS connection");
            }, ct);
            await shutdown.WaitAsync(ct);
            check(transport.Unbound && app.Lifetime.ApplicationStopped.IsCancellationRequested && Volatile.Read(ref requests) == 1,
                "invalid network or certificate stops the only listener");
        }
        finally { if (!app.Lifetime.ApplicationStopped.IsCancellationRequested) await app.StopAsync(ct); }

        async Task RejectAsync(string reason, IPAddress ip, DateTimeOffset time, X509Certificate2? trustedRoot,
            SslPolicyErrors expected, X509ChainStatusFlags expectedStatus)
        {
            SslPolicyErrors? errors = null;
            var status = X509ChainStatusFlags.NoError;
            var presented = false;
            var rejected = false;
            await transport.ExchangeAsync(async stream =>
            {
                using var tls = new SslStream(stream, false, (_, remote, chain, policyErrors) =>
                {
                    presented = certificate.Equals(remote);
                    errors = policyErrors;
                    if (chain != null)
                        foreach (var failure in chain.ChainStatus) status |= failure.Status;
                    return presented && policyErrors == SslPolicyErrors.None;
                });
                try { await tls.AuthenticateAsClientAsync(ClientOptions(ip, time, trustedRoot), ct); }
                catch (AuthenticationException) { rejected = !tls.IsAuthenticated; }
            }, ct);
            check(presented && rejected && errors == expected && (status & ~expectedStatus) == 0 &&
                (expectedStatus == X509ChainStatusFlags.NoError || status != X509ChainStatusFlags.NoError),
                $"TLS handshake rejects {reason} for the expected certificate error");
            check(Volatile.Read(ref requests) == 0, $"no application request after rejecting {reason}");
        }
    }

    private static SslClientAuthenticationOptions ClientOptions(IPAddress ip, DateTimeOffset time, X509Certificate2? root)
    {
        // The single-use LAN issuer has no revocation endpoint. Match the local issuer policy
        // without installing it, contacting a CA or changing the system clock.
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            DisableCertificateDownloads = true,
            RevocationMode = X509RevocationMode.NoCheck,
            VerificationTime = time.UtcDateTime,
            ApplicationPolicy = { new Oid("1.3.6.1.5.5.7.3.1") }
        };
        if (root != null) policy.CustomTrustStore.Add(root);
        return new SslClientAuthenticationOptions
        {
            TargetHost = ip.ToString(),
            CertificateChainPolicy = policy,
            AllowTlsResume = false,
            ApplicationProtocols = [SslApplicationProtocol.Http11]
        };
    }
}
