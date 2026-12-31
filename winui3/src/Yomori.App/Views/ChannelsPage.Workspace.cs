using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class ChannelsPage
{
    // Do not start ordinary account scans, the embedded viewer or the main VM.
    private Action<Snapshot>? _renderWorkspaceChannels;
    internal bool EditingChannel { get; private set; }
    internal void UpdateWorkspace(Snapshot view) => _renderWorkspaceChannels?.Invoke(view);

    internal ChannelsPage(Snapshot initial, Func<Command, Task<string>> apply)
    {
        var body = new StackPanel { Padding = new Thickness(24), Spacing = 14, MaxWidth = 950 };
        var cards = new StackPanel { Spacing = 12 };
        var message = Note("");
        var refresh = new Button { Content = "刷新通道状态" };
        body.Children.Add(new TextBlock { Text = "工作区通道", FontSize = 24 });
        body.Children.Add(Note("仅编辑当前工作区的名称、固定分辨率和启用状态。检查不会连接桌面、部署代理或更改系统凭据。"));
        body.Children.Add(refresh);
        body.Children.Add(message);
        body.Children.Add(cards);
        Content = new ScrollViewer { Content = body };
        Snapshot current = initial;
        bool saving = false;
        async Task SaveAsync(Command command)
        {
            if (saving) return;
            saving = true;
            cards.IsHitTestVisible = refresh.IsEnabled = false;
            try { message.Text = await apply(command); }
            finally
            {
                saving = false;
                cards.IsHitTestVisible = refresh.IsEnabled = true;
                Render(current);
            }
        }
        refresh.Click += async (_, _) => await SaveAsync(new("snapshot"));
        static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
        static string Readiness(AgentInfo? agent) => agent?.Readiness switch
        {
            "offline" => "未连接。请检查目标会话和代理是否运行。",
            "ready" => "代理可接收任务。派发时将重新检查通道和脚本。",
            "busy" => "正在处理任务，请等待当前任务结束。",
            "pending" => "暂未确认上次任务终态，请核对运行记录。",
            "session" => "会话编号不匹配，请核对目标会话。",
            "privilege" => "权限不足，请核对代理是否以管理员权限运行。",
            "incompatible" => "代理能力不匹配，请检查配套代理版本。",
            "identity" or "target" => "代理目标不符，请核对主机、账户、端口和当前会话。",
            "disabled" => "通道已停用。",
            _ => "后台未启用此通道的代理监听。"
        };
        void Render(Snapshot view)
        {
            current = view;
            if (saving || view.Profile is not { } profile) return;
            cards.Children.Clear();
            if (profile.Channels.Length == 0) cards.Children.Add(Note("工作区配置中没有远程通道。"));
            foreach (var channel in profile.Channels)
            {
                var panel = new StackPanel { Spacing = 8 };
                var agent = view.Agents?.FirstOrDefault(a => a.Channel == channel.Id);
                var surface = view.Surfaces?.FirstOrDefault(s => s.Channel == channel.Id);
                var enabled = new ToggleSwitch { Header = "启用通道", IsOn = channel.Enabled };
                var edit = new Button { Content = "编辑名称和分辨率" };
                edit.IsEnabled = enabled.IsEnabled = surface == null && view.Active == null && !view.Unresolved.HasValue && !view.Maintenance;
                panel.Children.Add(new TextBlock { Text = channel.Name + " · " + channel.Id, FontSize = 18, TextWrapping = TextWrapping.Wrap });
                panel.Children.Add(Note($"{channel.Host} · {channel.Account} · {channel.Width} × {channel.Height}"));
                if (channel.InputLocked) panel.Children.Add(Note("输入已锁定。请选择纹理预览，原生窗口不可用。"));
                panel.Children.Add(enabled);
                panel.Children.Add(Note("停用后保留原队列，包含该通道的启用队列会阻止整段启动。重新启用前请核对自动安排。"));
                panel.Children.Add(Note(channel.Credential switch { "found" => "已有工作区凭据", "missing" => "没有工作区凭据，连接时需手动输入。", _ => "无法读取工作区凭据，请核对权限。" }));
                panel.Children.Add(Note((agent?.Online == true ? "代理在线 · " : "代理未在线 · ") + Readiness(agent)));
                if (surface != null) panel.Children.Add(Note($"{WorkspaceWindow.SurfaceLabel(surface)} · 请先断开此通道的画面再修改。"));
                panel.Children.Add(edit);
                cards.Children.Add(new Border { Padding = new Thickness(16), Style = (Style)Application.Current.Resources["YomoriCardStyle"], Child = panel });
                enabled.Toggled += async (_, _) => await SaveAsync(new("configure-channel", Guid.NewGuid(), view.Revision,
                    Channel: channel.Id, Version: profile.Version, Enabled: enabled.IsOn));
                edit.Click += async (_, _) =>
                {
                    if (saving) return;
                    var name = new TextBox { Header = "名称", Text = channel.Name, MaxLength = 80 };
                    var width = new TextBox { Header = "宽度（640 至 4096）", Text = channel.Width.ToString(), MaxLength = 4 };
                    var height = new TextBox { Header = "高度（480 至 4096）", Text = channel.Height.ToString(), MaxLength = 4 };
                    var form = new StackPanel { Spacing = 10 };
                    form.Children.Add(name); form.Children.Add(width); form.Children.Add(height);
                    form.Children.Add(Note("更改分辨率可能影响坐标定位，下一次连接时生效。"));
                    var validation = Note("");
                    form.Children.Add(validation);
                    var dialog = new ContentDialog { Title = "编辑通道 · " + channel.Id, XamlRoot = XamlRoot,
                        Content = form, PrimaryButtonText = "保存", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
                    dialog.PrimaryButtonClick += (_, args) =>
                    {
                        if (string.IsNullOrWhiteSpace(name.Text) || name.Text.Any(char.IsControl) ||
                            !int.TryParse(width.Text, out int w) || w is < 640 or > 4096 ||
                            !int.TryParse(height.Text, out int h) || h is < 480 or > 4096)
                        {
                            validation.Text = "请填写名称，并检查宽度和高度的取值范围。";
                            args.Cancel = true;
                        }
                    };
                    EditingChannel = true;
                    try
                    {
                        if (await dialog.ShowAsync() == ContentDialogResult.Primary && IsLoaded)
                            await SaveAsync(new("configure-channel", Guid.NewGuid(), view.Revision, width.Text + "x" + height.Text,
                                name.Text, Channel: channel.Id, Version: profile.Version));
                    }
                    catch (Exception error)
                    {
                        FailureLog.Write("workspace.channel-editor", error, localOnly: true);
                        message.Text = "未确认通道修改，请刷新后核对。";
                    }
                    finally { EditingChannel = false; }
                };
            }
            foreach (var agent in view.Agents ?? [])
                if (!profile.Channels.Any(c => c.Id == agent.Channel)) cards.Children.Add(Note(agent.Channel + " · 独立监听 · " + Readiness(agent)));
        }
        _renderWorkspaceChannels = Render;
        Render(initial);
    }
}
