using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class ChannelsPage
{
    // Do not start ordinary account scans, the embedded viewer or the main VM.
    private Action<Snapshot>? _renderWorkspaceChannels;
    private Action<bool>? _setWorkspaceWritable;
    internal void SetWorkspaceWritable(bool writable) => _setWorkspaceWritable?.Invoke(writable);
    internal bool EditingChannel { get; private set; }
    internal void UpdateWorkspace(Snapshot view) => _renderWorkspaceChannels?.Invoke(view);

    internal ChannelsPage(Snapshot initial, Func<Snapshot, Command, Task<(bool Applied, string Message)>> apply)
    {
        var body = new StackPanel { Padding = new Thickness(24), Spacing = 14, MaxWidth = 950 };
        var cards = new StackPanel { Spacing = 12 };
        var message = Note("");
        var refresh = new Button { Content = "刷新通道状态" };
        var create = new Button { Content = "添加通道" };
        body.Children.Add(new TextBlock { Text = "工作区通道", FontSize = 24 });
        body.Children.Add(Note("仅修改当前工作区。添加和更换目标不会创建 Windows 账户、连接桌面、部署代理或更改系统凭据。"));
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { create, refresh } });
        message.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(message);
        body.Children.Add(cards);
        Content = new ScrollViewer { Content = body };
        Snapshot current = initial;
        bool saving = false, writable = true;
        Action? checkDraft = null;
        async Task<bool> SaveAsync(Snapshot basis, Command command)
        {
            if (saving || !writable || !IsLoaded) return false;
            saving = true;
            cards.IsHitTestVisible = refresh.IsEnabled = false;
            try
            {
                var result = await apply(basis, command);
                message.Text = result.Message;
                return result.Applied;
            }
            finally
            {
                saving = false;
                cards.IsHitTestVisible = refresh.IsEnabled = writable;
                Render(current);
            }
        }
        async Task ShowDraftAsync(ContentDialog dialog, TextBlock note, Snapshot basis, Func<Command> build)
        {
            // Retain the actual controls until the Host confirms the edit. A replacement Host
            // may show fresh cards, but must never silently adopt the previous editor's target.
            checkDraft = () =>
            {
                bool stale = current.Position.Epoch != basis.Position.Epoch || current.Revision != basis.Revision ||
                    current.Profile?.Version != basis.Profile?.Version;
                dialog.IsPrimaryButtonEnabled = writable && !stale;
                note.Text = !writable ? "草稿已保留。请回到工作区重新接入或查询上次操作。" :
                    stale ? "后台或配置已变化。请复制要保留的内容，取消后重新核对通道。" : "";
            };
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                if (args.Cancel) return;
                var deferral = args.GetDeferral();
                args.Cancel = true;
                try
                {
                    if (dialog.IsPrimaryButtonEnabled && await SaveAsync(basis, build())) args.Cancel = false;
                    else if (dialog.IsPrimaryButtonEnabled) note.Text = message.Text;
                }
                catch (Exception error)
                {
                    FailureLog.Write("workspace.channel-save", error, localOnly: true);
                    note.Text = "未确认通道修改，请回到工作区核对。";
                }
                finally { deferral.Complete(); }
            };
            checkDraft();
            try { await dialog.ShowAsync(); }
            finally { checkDraft = null; }
        }
        refresh.Click += async (_, _) => await SaveAsync(current, new("snapshot"));
        create.Click += async (_, _) => await EditTargetAsync(current, null);
        async Task EditTargetAsync(Snapshot view, ProfileChannel? original)
        {
            if (saving || !writable || EditingChannel || view.Profile is not { } profile) return;
            EditingChannel = true;
            try
            {
                var name = new TextBox { Header = "通道名称", MaxLength = 80, Text = original?.Name ?? "" };
                var host = new TextBox { Header = "主机或主机:端口", MaxLength = 160, Text = original?.Host ?? "127.0.0.2" };
                var account = new TextBox { Header = "Windows 账户", MaxLength = 128, Text = original?.Account ?? "" };
                var errorText = Note("");
                var panel = new StackPanel { Spacing = 10 };
                panel.Children.Add(name);
                panel.Children.Add(host);
                panel.Children.Add(account);
                panel.Children.Add(Note(original == null ? "新通道默认停用，分辨率为 1920 × 1080。请核对目标后再启用。" :
                    $"原目标 {original.Host} · {original.Account}。将保留原通道编号、端口、任务和日历。重新启用后，这些任务将使用新目标。"));
                panel.Children.Add(errorText);
                var dialog = new ContentDialog { Title = original == null ? "添加工作区通道" : "更换通道目标", XamlRoot = XamlRoot,
                    Content = panel, PrimaryButtonText = "保存并保持停用", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
                dialog.PrimaryButtonClick += (_, args) =>
                {
                    if (new[] { name.Text, host.Text, account.Text }.Any(string.IsNullOrWhiteSpace))
                    {
                        args.Cancel = true;
                        errorText.Text = "请填写名称、主机和账户。";
                    }
                };
                await ShowDraftAsync(dialog, errorText, view, () => new("channel-target", Guid.NewGuid(), view.Revision, Name: name.Text.Trim(),
                    Channel: original?.Id, Version: profile.Version, Enabled: true, Endpoint: new(host.Text.Trim(), account.Text.Trim())));
            }
            catch (Exception error)
            {
                FailureLog.Write("workspace.channel-target", error, localOnly: true);
                message.Text = "未确认通道目标，请刷新后核对。";
            }
            finally { EditingChannel = false; }
        }
        static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
        static string Readiness(AgentInfo? agent) => agent?.Readiness switch
        {
            "manifest" => "存在两套代理配置，请退出后台并只保留 agent-target.json 或 agent-targets.json。",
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
            checkDraft?.Invoke();
            if (saving || view.Profile is not { } profile) return;
            create.IsEnabled = writable && view.Active == null && !view.Unresolved.HasValue && !view.Maintenance;
            cards.Children.Clear();
            if (profile.Channels.Length == 0) cards.Children.Add(Note("工作区配置中没有远程通道。"));
            foreach (var channel in profile.Channels)
            {
                var panel = new StackPanel { Spacing = 8 };
                var agent = view.Agents?.FirstOrDefault(a => a.Channel == channel.Id);
                var surface = view.Surfaces?.FirstOrDefault(s => s.Channel == channel.Id);
                var enabled = new ToggleSwitch { Header = "启用通道", IsOn = channel.Enabled };
                var edit = new Button { Content = "编辑名称和分辨率" };
                edit.IsEnabled = enabled.IsEnabled = writable && surface == null && view.Active == null && !view.Unresolved.HasValue && !view.Maintenance;
                panel.Children.Add(new TextBlock { Text = channel.Name + " · " + channel.Id, FontSize = 18, TextWrapping = TextWrapping.Wrap });
                panel.Children.Add(Note($"{channel.Host} · {channel.Account} · {channel.Width} × {channel.Height}"));
                if (channel.InputLocked) panel.Children.Add(Note("输入已锁定。请选择纹理预览，原生窗口不可用。"));
                panel.Children.Add(enabled);
                panel.Children.Add(Note("停用后保留原队列，包含该通道的启用队列会阻止整段启动。重新启用前请核对自动安排。"));
                panel.Children.Add(Note(channel.Credential switch { "found" => "已有工作区凭据", "missing" => "没有工作区凭据，连接时需手动输入。", _ => "无法读取工作区凭据，请核对权限。" }));
                panel.Children.Add(Note((agent?.Online == true ? "代理在线 · " : "代理未在线 · ") + Readiness(agent)));
                if (surface != null) panel.Children.Add(Note($"{WorkspaceWindow.SurfaceLabel(surface)} · 请先断开此通道的画面再修改。"));
                panel.Children.Add(Note($"通道代理端口 {channel.AgentPort}。更换目标前请先停用通道、断开画面并关闭该通道的代理监听。"));
                var retarget = new Button { Content = "更换目标", IsEnabled = edit.IsEnabled && !channel.Enabled && agent == null };
                retarget.Click += async (_, _) => await EditTargetAsync(view, channel);
                panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { edit, retarget } });
                cards.Children.Add(new Border { Padding = new Thickness(16), Style = (Style)Application.Current.Resources["YomoriCardStyle"], Child = panel });
                enabled.Toggled += async (_, _) => await SaveAsync(view, new("configure-channel", Guid.NewGuid(), view.Revision,
                    Channel: channel.Id, Version: profile.Version, Enabled: enabled.IsOn));
                edit.Click += async (_, _) =>
                {
                    if (saving || !writable || EditingChannel) return;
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
                        await ShowDraftAsync(dialog, validation, view, () => new("configure-channel", Guid.NewGuid(), view.Revision,
                            width.Text + "x" + height.Text, name.Text, Channel: channel.Id, Version: profile.Version));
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
        _setWorkspaceWritable = next =>
        {
            if (writable == next) return;
            writable = next;
            cards.IsHitTestVisible = refresh.IsEnabled = writable && !saving;
            Render(current);
        };
        Render(initial);
    }
}
