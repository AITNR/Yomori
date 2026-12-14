// -*- coding: utf-8 -*-
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

/// <summary>
/// 验证特定写入的令牌，并读回当前配额。
/// </summary>
/// <remarks>
/// 凭据写入由 <see cref="GitHubTokenStore"/> 负责。验证请求沿用调用方选定的网络代理。
/// </remarks>
internal static class GitHubTokenProbeRunner
{
    /// <summary>
    /// 用令牌查一次配额，确认它真的有效。
    /// </summary>
    /// <remarks>
    /// 打的是 <c>/rate_limit</c>：这个端点**不消耗核心配额**，
    /// 又恰好能同时回答「令牌有效吗」和「现在还剩多少」。
    /// 保存时先落盘再验证 —— 断网时用户仍然可以先把令牌存好，
    /// 只是界面会如实说「暂时无法验证」。
    /// </remarks>
    public static async Task<(GitHubTokenProbe State, string Message)> ProbeAsync(
        HttpClient client,
        GitHubTokenStore.SavedToken saved,
        string correlation,
        CancellationToken cancellationToken = default)
    {
        var stage = "github-token.probe-request";
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get, "https://api.github.com/rate_limit");
            request.Headers.UserAgent.ParseAdd("Yomori-RdpUnlock");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", saved.Value);

            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);

            var finalRequest = response.RequestMessage;
            var uri = finalRequest?.RequestUri;
            if (uri is null || uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 ||
                !uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) || uri.AbsolutePath != "/rate_limit")
            {
                FailureLog.Write("github-token.probe-unexpected-endpoint", correlation: correlation,
                    code: (int)response.StatusCode, level: FailureLog.Level.Warning);
                return (GitHubTokenProbe.Unverified, "验证响应来自其他地址，暂时无法验证令牌。");
            }

            var authorization = finalRequest?.Headers.Authorization;
            if (authorization is null || !authorization.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(authorization.Parameter, saved.Value, StringComparison.Ordinal))
            {
                FailureLog.Write("github-token.probe-authorization-missing", correlation: correlation,
                    code: (int)response.StatusCode, level: FailureLog.Level.Warning);
                return (GitHubTokenProbe.Unverified, "最终验证请求未携带本次保存的令牌。");
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                FailureLog.Write("github-token.probe-rejected", correlation: correlation, code: (int)response.StatusCode);
                return (GitHubTokenProbe.Invalid, "令牌被 GitHub 拒绝（401）。请确认没有过期、没有被撤销，且复制完整。");
            }

            if (!response.IsSuccessStatusCode)
            {
                FailureLog.Write("github-token.probe-http", correlation: correlation, code: (int)response.StatusCode,
                    level: FailureLog.Level.Warning);
                return (GitHubTokenProbe.Unverified, $"验证请求失败：HTTP {(int)response.StatusCode}。");
            }

            stage = "github-token.probe-read-response";
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            stage = "github-token.probe-parse-response";
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("resources", out var resources) ||
                resources.ValueKind != JsonValueKind.Object || !resources.TryGetProperty("core", out var core) ||
                core.ValueKind != JsonValueKind.Object || !TryReadCount(core, "limit", out var limit) ||
                !TryReadCount(core, "remaining", out var remaining) || remaining > limit)
            {
                FailureLog.Write("github-token.probe-invalid-quota", correlation: correlation, level: FailureLog.Level.Warning);
                return (GitHubTokenProbe.Unverified, "GitHub 配额响应缺少有效的配额字段。");
            }

            if (limit <= 60)
            {
                FailureLog.Write("github-token.probe-quota-unconfirmed", correlation: correlation, code: limit,
                    level: FailureLog.Level.Warning);
                return (GitHubTokenProbe.Unverified, $"GitHub 返回的配额为 {limit}/小时，暂时无法确认令牌是否已生效。");
            }

            FailureLog.Write("github-token.probe-validated", correlation: correlation, level: FailureLog.Level.Info);
            return (GitHubTokenProbe.Valid, $"令牌有效：配额 {limit}/小时，当前剩余 {remaining} 次。");
        }
        catch (OperationCanceledException error)
        {
            var cancelled = cancellationToken.IsCancellationRequested;
            FailureLog.Write(cancelled ? "github-token.probe-cancelled" : "github-token.probe-timeout", error, correlation,
                level: cancelled ? FailureLog.Level.Info : FailureLog.Level.Warning);
            return (GitHubTokenProbe.Unverified, cancelled ? "验证已取消。" : "验证超时。");
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, correlation, level: FailureLog.Level.Warning);
            return (GitHubTokenProbe.Unverified, "暂时无法验证 GitHub 令牌。");
        }
    }

    private static bool TryReadCount(JsonElement core, string name, out int count)
    {
        count = 0;
        return core.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out count) && count >= 0;
    }
}
