namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private static async Task<string?> PickLocalScriptAsync(string project)
    {
        var result = await Yomori.Helpers.DialogHelper.ShowMessageAsync("登记本地脚本", $"选择 {project} 的安装目录、入口或 ZIP。", "取消", "选择文件", "选择目录");
        return result switch
        {
            Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary => await Yomori.Helpers.DialogHelper.PickOpenFileAsync(("入口", ".exe"), ("便携包", ".zip")),
            Microsoft.UI.Xaml.Controls.ContentDialogResult.Secondary => await Yomori.Helpers.DialogHelper.PickFolderAsync(),
            _ => null,
        };
    }

    private object LookupDiagnostic(string id)
    {
        if (id.Length != 12) return Err("MCP_DIAGNOSTICS_INVALID_ID");
        lock (_scriptFailures)
            if (_scriptFailures.TryGetValue(id, out var item) && item.Expires > Environment.TickCount64) return Ok(item.Detail);
        var job = _scriptJobs.Values.FirstOrDefault(j => j.DiagnosticId == id &&
            (j.FinishedAt == 0 || Environment.TickCount64 - j.FinishedAt < 3_600_000));
        return job is null ? Err("MCP_DIAGNOSTICS_NOT_FOUND") : Ok(job.Describe());
    }
}
