using System;
using System.Net;
using System.Net.Http;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// MAS 宿主网络入口。沿用应用更新设置的代理语义，并把重定向交给调用方逐跳校验。
/// </summary>
internal static class MasHostNetwork
{
    internal static HttpClient CreateClient(UpdateNetworkSettings network, string? secretPassword = null,
        TimeSpan? timeout = null)
    {
        var handler = CreateHandler(network, secretPassword);
        var client = new HttpClient(handler)
        {
            Timeout = timeout ?? System.Threading.Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Yomori/1.0");
        return client;
    }

    internal static HttpClientHandler CreateHandler(UpdateNetworkSettings network, string? secretPassword = null)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
        };
        var mode = UpdateProxyModes.Normalize(network.ProxyMode);
        var proxyUrl = (network.ProxyUrl ?? string.Empty).Trim();
        switch (mode)
        {
            case UpdateProxyModes.None:
                handler.UseProxy = false;
                break;
            case UpdateProxyModes.Custom:
                if (proxyUrl.Length == 0)
                {
                    handler.UseProxy = false;
                    break;
                }
                if (!UpdateProxyModes.TryParse(proxyUrl, out var address))
                {
                    handler.UseProxy = true;
                    handler.Proxy = HttpClient.DefaultProxy;
                    break;
                }
                var proxy = new WebProxy(address.Address);
                if (address.HasUser)
                {
                    var password = address.Password.Length > 0 ? address.Password : (secretPassword ?? string.Empty);
                    proxy.Credentials = new NetworkCredential(address.User, password);
                }
                handler.Proxy = proxy;
                handler.UseProxy = true;
                break;
            default:
                handler.UseProxy = true;
                handler.Proxy = HttpClient.DefaultProxy;
                break;
        }
        return handler;
    }

    /// <summary>
    /// 同机 Worker 只接收不含凭据的代理地址；跨机不传递控制端本机回环代理，
    /// 避免把本机端口或代理认证带到另一台机器。
    /// </summary>
    internal static string? ResolveWorkerProxy(UpdateNetworkSettings network, bool remote)
    {
        if (remote) return null;
        var mode = UpdateProxyModes.Normalize(network.ProxyMode);
        if (mode == UpdateProxyModes.None) return null;
        if (mode == UpdateProxyModes.Custom)
        {
            var raw = (network.ProxyUrl ?? string.Empty).Trim();
            if (raw.Length == 0) return null;
            return UpdateProxyModes.TryParse(raw, out var address)
                ? SanitizeWorkerProxy(address.Address)
                : ResolveSystemWorkerProxy();
        }
        return ResolveSystemWorkerProxy();
    }

    private static string? ResolveSystemWorkerProxy()
    {
        try
        {
            var probe = new Uri("https://data.auto-mas.top/");
            var proxy = HttpClient.DefaultProxy;
            if (proxy.IsBypassed(probe)) return null;
            var endpoint = proxy.GetProxy(probe);
            return endpoint is null || endpoint == probe ? null : SanitizeWorkerProxy(endpoint);
        }
        catch (Exception error) when (error is UriFormatException or InvalidOperationException or
                                          NotSupportedException or PlatformNotSupportedException or
                                          System.Net.WebException)
        {
            FailureLog.Write("mas.host.proxy-resolve", level: FailureLog.Level.Info,
                code: error.GetType().Name.GetHashCode(StringComparison.Ordinal));
            return null;
        }
    }

    private static string? SanitizeWorkerProxy(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri || string.IsNullOrWhiteSpace(endpoint.Host)) return null;
        var scheme = endpoint.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https" or "socks4" or "socks5" or "socks5h")) return null;
        var builder = new UriBuilder(endpoint)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Path = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty,
        };
        return builder.Uri.GetLeftPart(UriPartial.Authority);
    }
}
