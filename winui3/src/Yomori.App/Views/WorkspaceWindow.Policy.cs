using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private readonly ToggleSwitch _agentReplay = new() { Header = "本次允许通道回放" };
    private readonly ToggleSwitch _replayAccess = new() { Header = "本次允许本机回放" };
    private readonly ToggleSwitch _repairAccess = new() { Header = "本次允许确认修复代理" };
    private readonly ToggleSwitch _finishAccess = new() { Header = "本次允许确认通道收尾" };
    private readonly ToggleSwitch _autoConnectAccess = new() { Header = "本次允许定时连接本机通道" };
    private void AddLaunchPermissions()
    {
        static void Enable(ToggleSwitch option, bool available)
        {
            if (!available) option.IsOn = false;
            option.IsEnabled = available;
        }
        void Sync()
        {
            Enable(_replayAccess, _allow.IsOn);
            Enable(_shots, _agent.IsOn);
            Enable(_agentReplay, _agent.IsOn);
            Enable(_repairAccess, _agent.IsOn);
            Enable(_finishAccess, _agent.IsOn);
            Enable(_autoConnectAccess, _agent.IsOn && _graphics.IsOn);
            Enable(_manualAccess, _graphics.IsOn);
        }
        _agent.Toggled += (_, _) => Sync();
        _allow.Toggled += (_, _) => Sync();
        _graphics.Toggled += (_, _) => Sync();
        Sync();
        _launch.Children.Add(_agentReplay);
        _launch.Children.Add(Text(13, "仅限本机其他会话。每条回放仍须核对程序、账户和文件后单独授权。代理重连后须重新确认。"));
        _launch.Children.Add(_repairAccess);
        _launch.Children.Add(Text(13, "需管理员权限。仍须在代理检查中确认，才会写入本机副本和登录任务。"));
        _launch.Children.Add(_finishAccess);
        _launch.Children.Add(Text(13, "在队列中另行确认后可断开或注销目标会话。注销会关闭该账户的应用。"));
    }
    private static string AdditionalRights(WorkspacePolicy policy)
    {
        var rights = new List<string>();
        if (policy.Shots) rights.Add("异常截图");
        if (policy.AgentReplay) rights.Add("通道回放");
        if (policy.Replay) rights.Add("本机回放");
        if (policy.AgentRepair) rights.Add("代理修复");
        if (policy.AutoConnect) rights.Add("定时连接");
        if (policy.SessionFinish) rights.Add("通道收尾");
        return rights.Count == 0 ? "无" : string.Join("、", rights);
    }
    private readonly ToggleSwitch _loginTray = new() { Header = "登录 Windows 时启动此工作区托盘" };
    private readonly TextBlock _runtime = Text(13);
    private readonly Button _revokeMcpWrites = new() { Content = "撤销 MCP 写权限", IsEnabled = false };
    private readonly Button _limitMcp = new() { Content = "限时访问", IsEnabled = false };
    private readonly Button _closeMcp = new() { Content = "关闭本次 MCP 访问", IsEnabled = false };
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
        privacy.Children.Add(Row(_revokeMcpWrites, _closeMcp, _limitMcp));
        _limitMcp.Click += async (_, _) => await GuardAsync(LimitMcpAsync);
        privacy.Children.Add(Text(13, "撤销后，已受理的任务继续运行。恢复权限需要重新启动后台并明确授权。"));
        _revokeMcpWrites.Click += async (_, _) => await GuardAsync(() => RevokeMcpAsync(false));
        _closeMcp.Click += async (_, _) => await GuardAsync(() => RevokeMcpAsync(true));
        privacy.Children.Add(Row(ButtonFor("查看操作记录", () => OperationsAsync(0)),
            ButtonFor("下一页", () => OperationsAsync(_operationOffset)),
            ButtonFor("收起", () => { _operations.Text = ""; _operationOffset = 0; return Task.CompletedTask; })));
        privacy.Children.Add(_operations);
        _loginTray.Toggled += async (_, _) =>
        {
            if (!_rendering) await GuardAsync(() => SavePreferenceAsync("startup", _loginTray.IsOn, View.Profile!.Policy!.Startup));
        };
    }
    private async Task LimitMcpAsync()
    {
        var epoch = View.Position.Epoch;
        var minutes = new TextBox { Header = "多少分钟后关闭 MCP（1 至 1440）", Text = "15" };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(minutes);
        panel.Children.Add(Text(13, "只能缩短本次访问时间。关闭界面后仍会到期，已受理的任务继续执行。"));
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "限时访问", Content = panel,
            PrimaryButtonText = "设置", CloseButtonText = "取消" };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (!int.TryParse(minutes.Text, out var value) || value is < 1 or > 1440)
            throw new InvalidOperationException("请输入 1 至 1440 之间的整数。");
        await SendSessionCommandAsync(new("limit-mcp", Seconds: value * 60), epoch);
        await RefreshAsync();
    }
    private async Task RevokeMcpAsync(bool all)
    {
        var epoch = View.Position.Epoch;
        var action = all ? "关闭 MCP 访问" : "将 MCP 改为只读";
        if (!await ConfirmGraphicsAsync(action + "？", "仅影响本次启动的工作区后台，已受理任务不会停止。恢复权限需要重启后台并重新授权。")) return;
        await SendSessionCommandAsync(new("revoke-mcp", Target: all ? "all" : "write", Enabled: false), epoch);
        await RefreshAsync();
        _message.Text = View.Position.Epoch == epoch ? "已" + action + "。" : "后台已重启，请检查当前权限。";
    }
    private void RenderPolicy(WorkspacePolicy? policy)
    {
        _revokeMcpWrites.IsEnabled = policy?.Mcp == "write";
        _limitMcp.IsEnabled = _closeMcp.IsEnabled = policy?.Mcp is "read" or "write";
        _loginTray.IsEnabled = policy?.Startup is "on" or "off";
        _loginTray.IsOn = policy?.Startup == "on";
        if (policy == null) { _privacy.Text = _runtime.Text = "请使用配套版本的后端。"; return; }
        var choice = policy.UploadChoice switch { true => "允许", false => "关闭", _ => "尚未选择" };
        var wizard = policy.WizardPending ? "未完成引导" : "已完成引导";
        _privacy.Text = $"配置副本{wizard}，上传选择为{choice}。独立工作区不上传统计或日志。";
        var mcp = policy.Mcp switch { "write" => "可操作队列", "read" => "只读", _ => "关闭" };
        var startup = policy.Startup switch { "unavailable" => "无法读取启动项。", "conflict" => "同名启动项属于其他路径，已阻止修改。", _ => "" };
        if (policy.McpUntil is { } until) mcp += $"（{until.ToLocalTime():MM-dd HH:mm:ss} 关闭）";
        _runtime.Text = $"{startup}后端 PID {policy.HostPid} · {policy.Started.ToLocalTime():yyyy-MM-dd HH:mm:ss} 启动 · MCP {mcp}" +
            $" · 画面租约 {policy.Viewers} · 待核实 {policy.Pending} · 代理{(policy.AgentEnabled ? "已启用" : "关闭")} · 系统远程桌面{(policy.DesktopEnabled ? "已授权" : "未授权")} · 后台额外权限：{AdditionalRights(policy)}";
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
