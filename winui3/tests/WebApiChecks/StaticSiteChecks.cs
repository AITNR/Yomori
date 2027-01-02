using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using App = Microsoft.AspNetCore.Builder.WebApplication;

namespace WebApiChecks;

internal static class StaticSiteChecks
{
    internal static async Task RunAsync(App app, Action<bool, string> check)
    {
        var endpoint = FixtureEndpoint.Options;
        var origin = new UriBuilder(Uri.UriSchemeHttps, endpoint.Address, endpoint.Port).Uri;
        var source = Environment.GetEnvironmentVariable("YOMORI_WEB_DIST") ?? Path.Combine(AppContext.BaseDirectory, "wwwroot");
        using var client = app.GetTestClient();
        client.BaseAddress = origin;
        using var home = await client.GetAsync("/");
        var index = await home.Content.ReadAsByteArrayAsync();
        const string manifestPath = "/manifest.webmanifest";
        var original = File.ReadAllBytes(Path.Combine(source, "index.html"));
        var head = original.AsSpan().IndexOf("</head>"u8);
        byte[] expectedIndex = [.. original.AsSpan(0, head), .. "<link rel=\"manifest\" href=\"/manifest.webmanifest\">"u8,
            .. original.AsSpan(head)];
        check(home.StatusCode == HttpStatusCode.OK && home.Content.Headers.ContentType?.MediaType == "text/html" &&
            index.SequenceEqual(expectedIndex), "entry page changes only by the fixed manifest link");
        CheckHeaders(home);
        var links = Regex.Matches(Encoding.UTF8.GetString(index), @"\b(?:src|href)\s*=\s*[""']?([^\s""'>]+)", RegexOptions.IgnoreCase)
            .Select(match => match.Groups[1].Value).ToArray();
        check(links.Any(path => path.EndsWith(".js")) && links.Any(path => path.EndsWith(".css")), "entry links JS and CSS");
        check(links.Count(path => path == manifestPath) == 1, "one installation manifest link");
        foreach (var path in links.Where(path => path != manifestPath))
        {
            if (!Regex.IsMatch(path, @"^/assets/[\w-]+\.(js|css)$"))
            {
                check(false, "entry must only link local build assets");
                continue;
            }
            var expected = File.ReadAllBytes(Path.Combine(source, "assets", Path.GetFileName(path)));
            var bytes = await CheckResource(path, path.EndsWith(".js") ? "text/javascript" : "text/css");
            check(bytes.SequenceEqual(expected), "built asset bytes unchanged");
        }

        var manifest = JsonNode.Parse(await CheckResource(manifestPath, "application/manifest+json"))!;
        check(manifest["id"]?.ToString() == "/" && manifest["scope"]?.ToString() == "/" && manifest["start_url"]?.ToString() == "/" &&
            manifest["display"]?.ToString() == "standalone" && manifest["name"]?.ToString() == "Yomori 远程工作区" &&
            manifest["short_name"]?.ToString() == "Yomori", "installation always opens the same origin without session data");
        var icons = manifest["icons"]!.AsArray();
        check(icons.Count == 2, "exactly two installation icons");
        foreach (var size in new[] { 192, 512 })
        {
            var path = $"/icon-{size}.png";
            check(icons.Any(icon => icon?["src"]?.ToString() == path && icon["type"]?.ToString() == "image/png" &&
                icon["sizes"]?.ToString() == $"{size}x{size}"), "manifest describes " + path);
            var png = await CheckResource(path, "image/png");
            check(png.Length > 32 && png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
                png.AsSpan(12, 4).SequenceEqual("IHDR"u8) && BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) == size &&
                BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)) == size, "PNG signature and actual dimensions " + path);
        }

        async Task<byte[]> CheckResource(string path, string type)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
            using var response = await client.SendAsync(request);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            check(response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType == type,
                "expected status and MIME " + path);
            CheckHeaders(response);
            using var headRequest = new HttpRequestMessage(HttpMethod.Head, path);
            using var head = await client.SendAsync(headRequest);
            check(head.StatusCode == HttpStatusCode.OK && head.Content.Headers.ContentLength == bytes.Length &&
                (await head.Content.ReadAsByteArrayAsync()).Length == 0, "HEAD returns only headers");
            await CheckDenied(path + ".map", HttpStatusCode.NotFound);
            await CheckDenied(path + "/", HttpStatusCode.NotFound);
            await CheckDenied(path.ToUpperInvariant(), HttpStatusCode.NotFound);
            await CheckDenied(path, HttpStatusCode.Forbidden, "https://other.invalid");
            await CheckDenied("http://" + origin.Authority + path, HttpStatusCode.Forbidden);
            await CheckDenied("https://other.invalid:" + origin.Port + path, HttpStatusCode.Forbidden);
            await CheckDenied("https://" + origin.Host + ":9443" + path, HttpStatusCode.Forbidden);
            using var write = new HttpRequestMessage(HttpMethod.Post, path);
            write.Headers.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
            using var rejected = await client.SendAsync(write);
            check(rejected.StatusCode == HttpStatusCode.MethodNotAllowed, "resource is read only " + path);
            return bytes;
        }

        foreach (var path in new[] { "/index.html", "/assets/", "/assets/unreferenced.js", "/remote-web-overview.json",
            "/manifest.json", "/icon-256.png", "/sw.js", "/service-worker.js",
            "/api/v1/missing", "/assets/%2e%2e%2fremote-web-overview.json", "/assets/..%5Cremote-web-overview.json" })
            await CheckDenied(path, HttpStatusCode.NotFound);
        await CheckDenied("http://" + origin.Authority + "/", HttpStatusCode.Forbidden);
        await CheckDenied("https://other.invalid/", HttpStatusCode.Forbidden);
        await CheckDenied("https://" + origin.Host + "/", HttpStatusCode.Forbidden);
        await CheckDenied("https://" + origin.Host + ":9443/", HttpStatusCode.Forbidden);
        await CheckDenied("/", HttpStatusCode.Forbidden, "https://other.invalid");
        using var post = new HttpRequestMessage(HttpMethod.Post, "/");
        post.Headers.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
        using var denied = await client.SendAsync(post);
        check(denied.StatusCode == HttpStatusCode.MethodNotAllowed, "entry is read only");

        // TestServer normally leaves IPs null and HttpClient normalizes dot segments.
        // Supply both the decoded path and raw target as Kestrel would for these cases.
        foreach (var path in new[] { "/", manifestPath, "/icon-192.png", "/icon-512.png" })
        foreach (var outside in new[] { true, false })
        {
            var result = await app.GetTestServer().SendAsync(context =>
            {
                context.Request.Scheme = origin.Scheme;
                context.Request.Host = new HostString(origin.Authority);
                context.Request.Method = HttpMethods.Get;
                context.Request.Path = path;
                if (outside) context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
                else context.Features.Get<IHttpRequestFeature>()!.RawTarget = "/assets/%2e%2e" + path;
            });
            check(result.Response.StatusCode == (outside ? 403 : 404), outside ? "network gate covers site" : "reject normalized alias");
        }

        async Task CheckDenied(string path, HttpStatusCode status, string? requestOrigin = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (requestOrigin != null) request.Headers.Add("Origin", requestOrigin);
            using var response = await client.SendAsync(request);
            check(response.StatusCode == status && (await response.Content.ReadAsByteArrayAsync()).Length == 0,
                "static request denied " + path);
        }

        void CheckHeaders(HttpResponseMessage response)
        {
            string? Header(string name) => response.Headers.TryGetValues(name, out var values) ? values.Single() : null;
            var policy = Header("Content-Security-Policy") ?? "";
            var directives = policy.Split(';', StringSplitOptions.TrimEntries);
            check(directives.Contains("manifest-src 'self'") && directives.Contains("img-src 'self'") &&
                directives.Contains("worker-src 'none'"), "same-origin installation resources and no workers");
            check(policy.Contains("default-src 'none'") && policy.Contains("frame-ancestors 'none'") &&
                policy.Contains("connect-src 'self' wss://" + origin.Authority) && !policy.Contains('*') && !policy.Contains("unsafe-"),
                "same-origin CSP including WSS");
            check(response.Headers.CacheControl?.NoStore == true && Header("X-Content-Type-Options") == "nosniff" &&
                Header("Referrer-Policy") == "no-referrer" && Header("X-Frame-Options") == "DENY" &&
                Header("Cross-Origin-Resource-Policy") == "same-origin" && Header("Cross-Origin-Opener-Policy") == "same-origin" &&
                !response.Headers.Contains("Access-Control-Allow-Origin") && !response.Headers.Contains("Set-Cookie"),
                "static response security headers");
        }
    }
}
