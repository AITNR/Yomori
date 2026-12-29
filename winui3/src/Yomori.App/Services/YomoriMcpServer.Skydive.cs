using System.Net;
using System.Text.Json;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private static readonly object SkydiveTool = Tool("yomori_skydive", "请求本机授权的副会话操作",
        "需令牌及 X-Yomori-Skydive-Client 请求头（调用方随机 32 位小写十六进制）。先 targets，再用 channel、target、scope、strategy、text、随机 request 请求 start。本机确认后才能运行；每 10 秒内查询 progress。instruct 需新 request 和短 text。operation 标识本轮。效果须人工核对。",
        """{"type":"object","required":["action"],"properties":{"action":{"enum":["status","targets","start","instruct","progress","result","pause","resume","stop","handoff"]},"channel":{"type":"string"},"target":{"type":"string"},"scope":{"enum":["window","desktop"]},"strategy":{"enum":["auto","absolute","relative"]},"text":{"type":"string","maxLength":800},"request":{"type":"string","pattern":"^[0-9a-f]{32}$"},"operation":{"type":"string","pattern":"^[0-9a-f]{32}$"}},"additionalProperties":false}""",
        readOnly: false, destructive: true, idempotent: false, openWorld: true);

    private bool SkyHeader(HttpListenerRequest http) => _access.AuthorizesSkydive(http.Headers["Authorization"],
        http.Headers["X-Yomori-Mcp-Token"], !string.IsNullOrEmpty(http.Url?.Query));

    // Only the listener that accepted this HTTP connection can authorize it. A request
    // queued behind another batch item must not adopt a replacement listener's token.
    private bool SkyListenerCurrent(CancellationToken acceptedBy)
    {
        lock (_lifecycleGate) return acceptedBy.CanBeCanceled && !acceptedBy.IsCancellationRequested &&
            _listenerCts?.Token == acceptedBy;
    }

    private Task<object[]> DiscoverSkyToolsAsync(HttpListenerRequest http, CancellationToken acceptedBy) =>
        !SkyHeader(http) ? Task.FromResult(ToolDefinitions) : OnUiAsync<object[]>(() =>
            SkyListenerCurrent(acceptedBy) && _vm.Config.Skydive is { Enabled: true, ControlEnabled: true, ExternalEnabled: true }
                ? [.. ToolDefinitions, SkydiveTool] : ToolDefinitions);

    private async Task<object> SkyAgentAsync(JsonElement args, HttpListenerRequest http, CancellationToken acceptedBy)
    {
        if (!SkyHeader(http) || !SkyListenerCurrent(acceptedBy) ||
            SkyAgentRequest.Parse(args, http.Headers["X-Yomori-Skydive-Client"]) is not { } request)
            return Err("SKY_ACCESS_OR_ARGUMENTS");
        try
        {
            var result = await OnUiAsync(() => SkyListenerCurrent(acceptedBy) &&
                _vm.Config.Skydive is { Enabled: true, ControlEnabled: true, ExternalEnabled: true } && App.MainWindow is { } window
                    ? window.SkyAgentAsync(request, acceptedBy) : Task.FromResult<object?>(null))
                .Unwrap().ConfigureAwait(false);
            return result == null || !SkyListenerCurrent(acceptedBy) ? Err("SKY_UNAVAILABLE_OR_EXPIRED") : Ok(result);
        }
        catch (Exception)
        {
            FailureLog.Write("sky.agent-request", code: 1, localOnly: true, level: FailureLog.Level.Warning);
            return Err("SKY_REQUEST_FAILED");
        }
    }
}
