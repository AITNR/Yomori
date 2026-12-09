using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

internal static class MirrorChyanUpdate
{
    private const string CredentialTarget = "Yomori/MirrorChyan/CDK";
    private const string LatestUrl = "https://mirrorchyan.com/api/resources";
    internal const string WindowsX64 = "&os=win&arch=x64";
    internal const string WindowsArm64 = "&os=win&arch=arm64";
    private const string DevVersionSeparator = "-dev.";
    public const string Website = "https://mirrorchyan.com/?source=yomori_settings";

    internal sealed record Release(string Version, string Tag, string Notes, string? Url, string? Sha256);

    internal sealed record ScriptRelease(string Version, string Platform, string? Url, string? Sha256);

    public static string? ReadCdk() => RdpCredentialStore.ReadSecret(CredentialTarget);

    public static bool SaveCdk(string value) =>
        RdpCredentialStore.WriteSecret(CredentialTarget, "mirrorchyan-cdk", value.Trim());

    public static bool ClearCdk()
    {
        RdpCredentialStore.DeleteSecret(CredentialTarget);
        return string.IsNullOrEmpty(ReadCdk());
    }

    public static string InstallerName(string version) => $"Yomori-{version}-setup.exe";

    public static string ReleasePage(string tag) => $"{UpdateService.RepoUrl}/releases/tag/{tag}";

    public static string InstallerUrl(string tag, string version) =>
        $"{UpdateService.RepoUrl}/releases/download/{tag}/{InstallerName(version)}";

    public static (string Version, string Channel)? MatchInstaller(string url, string fileName)
    {
        const string prefix = "Yomori-";
        const string suffix = "-setup.exe";
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal)
            || !fileName.EndsWith(suffix, StringComparison.Ordinal)
            || fileName.Length <= prefix.Length + suffix.Length)
        {
            return null;
        }

        var version = fileName[prefix.Length..^suffix.Length];
        var channel = version.Contains(DevVersionSeparator, StringComparison.Ordinal)
            ? UpdateChannels.Beta : UpdateChannels.Stable;
        var tag = ReleaseTag(version, channel);
        if (tag is null)
        {
            return null;
        }

        return url == InstallerUrl(tag, version)
            || (channel == UpdateChannels.Beta && url == InstallerUrl("test-build", version))
            ? (version, channel) : null;
    }

    private static bool IsStableVersion(string version) =>
        Version.TryParse(version, out var parsed)
        && parsed.Build >= 0 && parsed.Revision < 0 && parsed.ToString(3) == version;

    private static string? ReleaseTag(string version, string channel)
    {
        if (channel == UpdateChannels.Stable)
        {
            return IsStableVersion(version) ? $"v{version}" : null;
        }

        var separator = version.IndexOf(DevVersionSeparator, StringComparison.Ordinal);
        if (separator < 0 || !IsStableVersion(version[..separator]))
        {
            return null;
        }

        var runNumber = version[(separator + DevVersionSeparator.Length)..];
        return runNumber.Length > 0 && runNumber[0] != '0' && runNumber.All(char.IsAsciiDigit)
            ? $"build-{runNumber}" : null;
    }

    public static async Task<(Release? Release, string? Error)> QueryAsync(
        UpdateNetworkSettings network, string channel, string? cdk, CancellationToken cancellationToken = default)
    {
        channel = UpdateChannels.Normalize(channel);
        var (data, error, _) = await QueryResourceAsync("Yomori", network, channel, cdk, WindowsX64, cancellationToken)
            .ConfigureAwait(false);
        if (data is not { } release) return (null, error);

        var version = ReadString(release, "version_name")?.Trim().TrimStart('v', 'V');
        if (channel == UpdateChannels.Beta && version is not null && IsStableVersion(version))
            return (null, null);
        if (version is null || ReleaseTag(version, channel) is not { } tag)
            return (null, $"Mirror 酱返回了无法识别的{UpdateChannels.Label(channel)}版本号。");
        if (string.IsNullOrEmpty(cdk))
            return (new Release(version, tag, ReadString(release, "release_note") ?? "", null, null), null);

        return ReadFullPackage(release) is { } package
            ? (new Release(version, tag, "", package.Url, package.Sha256), null)
            : (null, "Mirror 酱未返回可校验的完整安装包。");
    }

    public static string ScriptPage(string resourceId) =>
        $"https://mirrorchyan.com/zh/projects?rid={Uri.EscapeDataString(resourceId)}";

    public static async Task<(ScriptRelease? Release, string? Error)> QueryScriptAsync(
        string resourceId, UpdateNetworkSettings network, string? cdk, CancellationToken cancellationToken,
        string? platform = null)
    {
        var selectedPlatform = platform ?? WindowsX64;
        var (data, error, code) = await QueryResourceAsync(resourceId, network, UpdateChannels.Stable, cdk,
            selectedPlatform, cancellationToken).ConfigureAwait(false);
        // 有些项目把完整 Windows 包注册为不区分平台的资源。
        if (platform is null && code == 8001)
        {
            selectedPlatform = "";
            (data, error, _) = await QueryResourceAsync(resourceId, network, UpdateChannels.Stable, cdk, "", cancellationToken)
                .ConfigureAwait(false);
        }
        if (data is not { } release) return (null, error);
        var version = ReadString(release, "version_name")?.Trim();
        if (string.IsNullOrEmpty(version)) return (null, "Mirror 酱未返回版本信息。");
        if (string.IsNullOrEmpty(cdk)) return (new ScriptRelease(version, selectedPlatform, null, null), null);

        return ReadFullPackage(release) is { } package
            ? (new ScriptRelease(version, selectedPlatform, package.Url, package.Sha256), null)
            : (null, "Mirror 酱未返回可校验的完整脚本包。");
    }

    private static (string Url, string Sha256)? ReadFullPackage(JsonElement release)
    {
        var url = ReadString(release, "url");
        var sha256 = ReadString(release, "sha256");
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0
            && sha256 is { Length: 64 } && sha256.All(Uri.IsHexDigit) && ReadString(release, "update_type") == "full"
            ? (uri.AbsoluteUri, sha256) : null;
    }

    private static async Task<(JsonElement? Release, string? Error, int? Code)> QueryResourceAsync(
        string resourceId, UpdateNetworkSettings network, string channel, string? cdk, string platform,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var url = $"{LatestUrl}/{Uri.EscapeDataString(resourceId)}/latest?current_version=&user_agent=yomori_desktop&channel={channel}{platform}";
            if (!string.IsNullOrEmpty(cdk))
            {
                url += "&cdk=" + Uri.EscapeDataString(cdk);
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await UpdateService.NetworkClient(network)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            using var data = await ReadJsonAsync(response, budget.Token).ConfigureAwait(false);
            var root = data.RootElement;
            var code = ReadErrorCode(root);
            if (!response.IsSuccessStatusCode || code != 0)
            {
                return (null, DescribeError(code, (int)response.StatusCode), code);
            }

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var release))
            {
                return (null, "Mirror 酱未返回版本信息。", null);
            }

            return (release.Clone(), null, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, "Mirror 酱查询超时。", null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            return (null, "Mirror 酱暂时无法连接或响应格式异常。", null);
        }
    }

    public static async Task<string> DescribeDownloadErrorAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var data = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            return DescribeError(ReadErrorCode(data.RootElement), (int)response.StatusCode);
        }
        catch (JsonException)
        {
            return DescribeError(null, (int)response.StatusCode);
        }
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static string? ReadString(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
        && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static int? ReadErrorCode(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var code)
        && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var number) ? number : null;

    private static string DescribeError(int? code, int status) => code switch
    {
        7001 => "Mirror 酱 CDK 已过期。",
        7002 => "Mirror 酱 CDK 无效，请检查设置中的 CDK。",
        7003 => "Mirror 酱 CDK 今日下载次数已达上限。",
        7004 => "此 CDK 不适用于当前项目。",
        7005 => "Mirror 酱 CDK 已被封禁。",
        8001 => "Mirror 酱暂无适用于当前平台的安装包。",
        8002 or 8003 or 8004 => "Mirror 酱不支持当前更新平台或通道参数。",
        8009 => "Mirror 酱流程测试 CDK 无法下载，请使用正式 CDK。",
        _ => $"Mirror 酱请求失败（HTTP {status}，错误码 {code?.ToString() ?? "未知"}）。",
    };
}
