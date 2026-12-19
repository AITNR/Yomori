using System.Text.Json;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private static async Task<string?> PickLocalScriptAsync(string project)
    {
        var result = await Yomori.Helpers.DialogHelper.ShowMessageAsync("登记本地脚本", $"选择 {project} 的安装目录、入口或 ZIP。仅登记，不验证发布来源，不运行。", "取消", "选择文件", "选择目录");
        return result switch
        {
            Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary => await Yomori.Helpers.DialogHelper.PickOpenFileAsync(("入口", ".exe"), ("便携包", ".zip")),
            Microsoft.UI.Xaml.Controls.ContentDialogResult.Secondary => await Yomori.Helpers.DialogHelper.PickFolderAsync(),
            _ => null,
        };
    }

    private object RuntimeDiagnostics(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Undefined && !McpConfiguration.Fields(args, "diagnosticId"))
            return Err("MCP_DIAGNOSTICS_INVALID_ARGUMENTS");
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("diagnosticId", out var key))
        {
            if (key.ValueKind != JsonValueKind.String || key.GetString() is not { Length: 12 } id)
                return Err("MCP_DIAGNOSTICS_INVALID_ID");
            lock (_scriptFailures)
                if (_scriptFailures.TryGetValue(id, out var item) && item.Expires > Environment.TickCount64) return Ok(item.Detail);
            var job = _scriptJobs.Values.FirstOrDefault(j => j.DiagnosticId == id &&
                (j.FinishedAt == 0 || Environment.TickCount64 - j.FinishedAt < 3_600_000));
            return job is null ? Err("MCP_DIAGNOSTICS_NOT_FOUND") : Ok(job.Describe());
        }
        var config = _vm.Config;
        var busy = _vm.ScriptEditBlocker ?? (ScriptTransferGate.Busy ? "transfer_active" : null);
        var enabled = config.McpAllowControl && config.ConditionalQueueEnabled;
        return Ok(new
        {
            protocol = "yomori-runtime-v1", mcp_protocols = SupportedProtocols,
            controller_version = System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(YomoriMcpServer).Assembly.Location).ProductVersion,
            control_allowed = config.McpAllowControl, queue_enabled = enabled, contract = ConditionalQueueJournal.Contract,
            capabilities = new[] { "selected_tasks_v1", "queue_blockers_v1", "local_import_v1", "task_receipts_v1" },
            finish_modes = new[] { "keep" }, script_editable = config.McpAllowControl && busy is null, edit_blocker = busy,
            transfer_active = ScriptTransferGate.Busy, settings_adapters = ManagedScriptSettings.Adapters.Select(a => a.Script).ToArray(),
            settings = new { rdp_enabled = config.Rdp.Enabled, uu_session_fix_enabled = config.Rdp.UuSessionFixEnabled,
                auto_return_to_controller_session = config.Rdp.AutoReturnToControllerSession,
                auto_exit_after_done = config.AutoExitAfterDone, shutdown_after_done = config.ShutdownAfterDone },
            channels = ListRuntimesUnsafe(createAgent: false).Select(c => new { channel_id = c.Id, agent_version = c.AgentVersion,
                agent_online = c.AgentOnline, mcp_ready = c.McpReady, preflight = enabled ? "snapshot" : null }).ToArray(),
        });
    }
}
