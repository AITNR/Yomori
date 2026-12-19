using System;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 每个 MAS 宿主实例独占的服务集合：下载目录按实例隔离，结束或取消时统一回收。
/// 代理沿用应用更新设置的语义，不修改脚本下载的 Mirror 酱开关。
/// </summary>
internal sealed class MasHostServices : IAsyncDisposable
{
    private readonly MasDownloadService _downloads;
    private readonly MasMaintenanceService _maintenance;
    private readonly string _downloadRoot;
    private readonly string? _workerProxy;

    internal MasHostServices(MasDownloadService downloads, MasMaintenanceService maintenance, string downloadRoot,
        string? workerProxy)
    {
        _downloads = downloads;
        _maintenance = maintenance;
        _downloadRoot = downloadRoot;
        _workerProxy = workerProxy;
    }

    internal static MasHostServices CreateDefault(bool remote)
    {
        var network = LoadNetwork(out var secret);
        var workerProxy = remote ? null : MasHostNetwork.ResolveWorkerProxy(network, remote: false);
        var downloadRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Yomori", "MAS", "downloads", "session-" + Guid.NewGuid().ToString("N"));
        var downloads = new MasDownloadService(downloadRoot, MasHostNetwork.CreateHandler(network, secret));
        MasMaintenanceService? maintenance = null;
        try
        {
            var maintenanceCache = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Yomori", "MAS", "maintenance", "cache.json");
            maintenance = new MasMaintenanceService(MasHostNetwork.CreateHandler(network, secret),
                new MasMaintenanceOptions { CachePath = maintenanceCache });
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.host.services-init", level: FailureLog.Level.Warning,
                code: error.GetType().Name.GetHashCode(StringComparison.Ordinal));
            downloads.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
        return new MasHostServices(downloads, maintenance, downloadRoot, workerProxy);
    }

    /// <summary>
    /// Worker 只接收非敏感全局设置白名单；代理仅同机下发且已去掉凭据，
    /// 其余字段让上游 GlobalConfig 使用默认值。
    /// </summary>
    internal (JsonObject Setting, string? Proxy) WorkerRequestSettings(bool remote)
    {
        var proxy = remote ? null : _workerProxy;
        return (BuildWorkerSetting(proxy), proxy);
    }

    internal static JsonObject BuildWorkerSetting(string? proxy) => new()
    {
        ["Data"] = new JsonObject { ["IfShowNotice"] = false },
        ["Notify"] = new JsonObject
        {
            ["IfSendStatistic"] = false,
            ["IfSendSixStar"] = false,
            ["IfPushPlyer"] = false,
            ["SendTaskResultTime"] = "不推送",
        },
        ["Update"] = new JsonObject
        {
            ["ProxyAddress"] = proxy ?? string.Empty,
        },
    };

    private static UpdateNetworkSettings LoadNetwork(out string secret)
    {
        secret = string.Empty;
        try
        {
            var config = new ConfigManager(AppPaths.ConfigPath).LoadExisting();
            var network = UpdateNetworkSettings.FromConfig(config);
            if (UpdateProxyModes.Normalize(network.ProxyMode) == UpdateProxyModes.Custom &&
                UpdateProxyModes.TryParse(network.ProxyUrl, out var address) &&
                address.HasUser && address.Password.Length == 0)
                secret = UpdateProxySecretStore.Read();
            return network;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
                                          System.Text.Json.JsonException)
        {
            FailureLog.Write("mas.host.network-config", level: FailureLog.Level.Info,
                code: error.GetType().Name.GetHashCode(StringComparison.Ordinal));
            return new UpdateNetworkSettings(UpdateProxyModes.System, string.Empty);
        }
    }

    internal JsonObject HandleDownload(JsonObject data) => _downloads.Handle(data);

    internal Task<JsonArray?> HandleMaintenanceAsync(JsonObject data, CancellationToken token)
    {
        if (data["game"] is not JsonValue gameNode || !gameNode.TryGetValue<string>(out var game) ||
            !MasMaintenanceService.ValidGame(game))
            throw new InvalidDataException("MAS 维护查询游戏标识无效");
        return _maintenance.GetActiveAsync(game, token);
    }

    public async ValueTask DisposeAsync()
    {
        _maintenance.Dispose();
        await _downloads.DisposeAsync().ConfigureAwait(false);
        try
        {
            if (Directory.Exists(_downloadRoot)) Directory.Delete(_downloadRoot, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.download.cleanup-root", level: FailureLog.Level.Info,
                code: error.GetType().Name.GetHashCode(StringComparison.Ordinal));
        }
    }
}
