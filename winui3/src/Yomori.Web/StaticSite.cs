using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Yomori.Lan;

namespace Yomori.Web;

internal static class StaticSite
{
    private const string Manifest = """
        {
          "id": "/", "start_url": "/", "scope": "/", "display": "standalone",
          "name": "Yomori 远程工作区", "short_name": "Yomori", "lang": "zh-CN",
          "theme_color": "#11182f", "background_color": "#11182f",
          "icons": [
            { "src": "/icon-192.png", "sizes": "192x192", "type": "image/png" },
            { "src": "/icon-512.png", "sizes": "512x512", "type": "image/png" }
          ]
        }
        """;

    public static void MapStaticSite(this IEndpointRouteBuilder app, LanEndpointOptions endpoint)
    {
        var origin = new UriBuilder(Uri.UriSchemeHttps, endpoint.Address, endpoint.Port).Uri;
        var authority = origin.GetLeftPart(UriPartial.Authority);
        var policy = "default-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'; " +
            "manifest-src 'self'; img-src 'self'; worker-src 'none'; " +
            $"script-src 'self'; style-src 'self'; connect-src 'self' wss://{origin.Authority}";

        // The QR code points to the origin. Load a complete Vite build before announcing ready.
        // Only the entry page can name assets. No request path is ever passed to the filesystem.
        var root = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var assets = Path.Combine(root, "assets");
        RejectLink(root);
        RejectLink(assets);
        var index = ReadFile(Path.Combine(root, "index.html"));
        var html = Encoding.UTF8.GetString(index);
        var paths = Regex.Matches(html,
                @"\b(?:src|href)\s*=\s*(?:[""']([^""']*)[""']|[^\s>]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            .Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal).ToArray();
        if (paths.Any(path => !Regex.IsMatch(path, @"\A/assets/[a-zA-Z0-9_-]+\.(?:js|css)\z")) ||
            !paths.Any(path => path.EndsWith(".js", StringComparison.Ordinal)) ||
            !paths.Any(path => path.EndsWith(".css", StringComparison.Ordinal)))
            throw new InvalidDataException("远程网页只能引用本地构建的脚本和样式。");

        // Keep the packaged site unchanged. Only the server supplies installation metadata.
        var head = index.AsSpan().IndexOf("</head>"u8);
        if (head < 0 || head != index.AsSpan().LastIndexOf("</head>"u8) ||
            Regex.IsMatch(html, @"\brel\s*=\s*(?:[""'][^""']*\bmanifest\b|manifest\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new InvalidDataException("远程网页安装清单入口无效。");
        Map("/", [.. index.AsSpan(0, head), .. "<link rel=\"manifest\" href=\"/manifest.webmanifest\">"u8, .. index.AsSpan(head)],
            "text/html; charset=utf-8");
        Map("/manifest.webmanifest", Encoding.UTF8.GetBytes(Manifest), "application/manifest+json; charset=utf-8");
        Map("/icon-192.png", ReadIcon("Yomori.Web.icon-192.png"), "image/png");
        Map("/icon-512.png", ReadIcon("Yomori.Web.icon-512.png"), "image/png");
        foreach (var path in paths)
            Map(path, ReadFile(Path.Combine(assets, Path.GetFileName(path))),
                path.EndsWith(".js", StringComparison.Ordinal) ? "text/javascript; charset=utf-8" : "text/css; charset=utf-8");

        void Map(string path, byte[] content, string contentType)
        {
            app.MapMethods(path, [HttpMethods.Get, HttpMethods.Head], (HttpContext context) =>
            {
                var request = context.Request;
                if (!request.IsHttps || request.Host.Port.GetValueOrDefault(443) != endpoint.Port ||
                    (request.Headers.ContainsKey("Origin") && request.Headers.Origin != authority))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                // Routing otherwise accepts case variants, trailing slashes and normalized paths.
                var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
                if (request.Path.Value != path || (!string.IsNullOrEmpty(target) && target.Split('?', 2)[0] != path))
                    return Results.NotFound();

                var headers = context.Response.Headers;
                headers.ContentSecurityPolicy = policy;
                headers.XFrameOptions = "DENY";
                headers["Referrer-Policy"] = "no-referrer";
                headers["Cross-Origin-Resource-Policy"] = "same-origin";
                headers["Cross-Origin-Opener-Policy"] = "same-origin";
                return Results.Bytes(content, contentType);
            });
        }
    }

    private static byte[] ReadIcon(string name)
    {
        using var stream = typeof(StaticSite).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException("远程网页图标缺失。");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static byte[] ReadFile(string path)
    {
        RejectLink(path);
        var bytes = File.ReadAllBytes(path);
        return bytes.Length > 0 ? bytes : throw new InvalidDataException("远程网页资源为空。");
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("远程网页资源不允许使用重解析点。");
    }
}
