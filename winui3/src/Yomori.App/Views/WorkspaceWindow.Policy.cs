using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private readonly ToggleSwitch _loginTray = new() { Header = "登录 Windows 时启动此工作区托盘" };
    private readonly TextBlock _runtime = Text(13);
    private readonly TextBlock _privacy = Text(13);
    private readonly TextBlock _operations = Text(13);
    private int _operationOffset;
    private void AddPolicyControls(StackPanel panel, StackPanel privacy)
    {
        panel.Children.Add(_loginTray);
        panel.Children.Add(Text(13, "仅登记当前用户的启动项。登录后不会自动执行脚本、连接会话或打开 MCP。移动或卸载程序前请先关闭。"));
        privacy.Children.Add(_privacy);
        privacy.Children.Add(ButtonFor("撤销副本中的上传许可", async () =>
        {
            if (View.Profile?.Policy?.UploadChoice != true) { _message.Text = "此副本没有已开启的上传许可。"; return; }
            if (await ConfirmGraphicsAsync("撤销工作区配置副本中的上传许可？", "只修改此工作区。原程序配置和已保留在本机的日志不变。"))
                await SavePreferenceAsync("revoke-upload", false);
        }));
        privacy.Children.Add(_runtime);
        privacy.Children.Add(Row(ButtonFor("查看操作记录", () => OperationsAsync(0)),
            ButtonFor("下一页", () => OperationsAsync(_operationOffset)),
            ButtonFor("收起", () => { _operations.Text = ""; _operationOffset = 0; return Task.CompletedTask; })));
        privacy.Children.Add(_operations);
        _loginTray.Toggled += async (_, _) =>
        {
            if (!_rendering) await GuardAsync(() => SavePreferenceAsync("startup", _loginTray.IsOn, View.Profile!.Policy!.Startup));
        };
    }
    private void RenderPolicy(WorkspacePolicy? policy)
    {
        _loginTray.IsEnabled = policy?.Startup is "on" or "off";
        _loginTray.IsOn = policy?.Startup == "on";
        if (policy == null) { _privacy.Text = _runtime.Text = "请使用配套版本的后端。"; return; }
        var choice = policy.UploadChoice switch { true => "允许", false => "关闭", _ => "尚未选择" };
        var wizard = policy.WizardPending ? "未完成引导" : "已完成引导";
        _privacy.Text = $"配置副本{wizard}，上传选择为{choice}。独立工作区不上传统计或日志。";
        var mcp = policy.Mcp switch { "write" => "可操作队列", "read" => "只读", _ => "关闭" };
        var startup = policy.Startup switch { "unavailable" => "无法读取启动项。", "conflict" => "同名启动项属于其他路径，已阻止修改。", _ => "" };
        _runtime.Text = $"{startup}后端 PID {policy.HostPid} · {policy.Started.ToLocalTime():yyyy-MM-dd HH:mm:ss} 启动 · MCP {mcp}" +
            $" · 画面租约 {policy.Viewers} · 待核实 {policy.Pending} · 代理{(policy.AgentEnabled ? "已启用" : "关闭")} · 系统远程桌面{(policy.DesktopEnabled ? "已授权" : "未授权")}";
    }
    private async Task OperationsAsync(int offset)
    {
        var reply = await ReadAsync(new("diagnostics", Offset: offset), View.Position.Epoch);
        _operationOffset = reply.More ? offset + Protocol.PageSize : 0;
        _operations.Text = $"第 {offset / Protocol.PageSize + 1} 页，待核实操作优先。" + (reply.More ? "" : "已到末页。") + Environment.NewLine +
            string.Join(Environment.NewLine, (reply.Operations ?? []).Select(row =>
                $"{row.Id:N} · {row.Method} · {Label(row.State)} {row.Error} {row.Batch}"));
    }
}
