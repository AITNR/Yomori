using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private readonly TextBox _filter = new() { Header = "搜索脚本", PlaceholderText = "项目、游戏或入口名", MaxLength = 120, Width = 250 };
    private readonly ComboBox _projects = new() { Header = "支持的脚本", Width = 380 };
    private readonly TextBlock _projectInfo = Text(13);
    private readonly TextBlock _transfer = Text(14);
    private readonly ToggleSwitch _scriptMirror = new() { Header = "优先使用 Mirror 酱下载脚本" };
    private readonly ComboBox _releaseChannel = new() { Header = "应用更新渠道", Width = 200, ItemsSource = new[] { "正式版", "测试版" } };
    private CatalogItem[] _catalog = [];
    private CatalogItem? SelectedProject => _catalog.ElementAtOrDefault(_projects.SelectedIndex);
    private sealed record ManualTarget(Guid Epoch, string Version, string Scope, string Slot, string Channel);
    private ManualTarget? _manual;
    private void AddPackageControls()
    {
        var panel = new StackPanel { Spacing = 10 };
        _online.Children.Add(new Expander { Header = "脚本目录与更新", Content = panel, HorizontalAlignment = HorizontalAlignment.Stretch });
        panel.Children.Add(Row(_filter, ButtonFor("搜索", SearchAsync), ButtonFor("手动添加", () =>
        {
            RequireClean();
            var target = EditingSlot is { } slot ? new ManualTarget(View.Position.Epoch,
                View.Profile?.Version ?? throw new InvalidOperationException("请先刷新工作区设置。"),
                _scope, slot.Id, TargetChannel) : null;
            _tasks.SelectedIndex = -1;
            MarkDirty();
            _manual = target;
            if (target != null)
            {
                _channel.IsEnabled = _ruleSlots.IsEnabled = false;
                RenderEntries();
            }
            _message.Text = target == null ? "未选择时段，添加后仅保存到任务库。" :
                $"已在{ChannelName(target.Channel)}末尾选择草稿。填写名称和程序后点击添加任务，或放弃草稿。";
            _name.Text = "";
            _scripts.SelectedIndex = -1;
            _name.Focus(FocusState.Programmatic);
            return Task.CompletedTask;
        })));
        panel.Children.Add(_projects);
        _projects.SelectionChanged += (_, _) =>
        {
            var p = SelectedProject;
            _projectInfo.Text = p == null ? "请选择脚本。" : $"入口  {string.Join("、", p.Entries)}\n" +
                (p.Download ? "支持上游下载。" : "未配置自动上游下载。") + (p.Mirror ? "可查询 Mirror 酱。" : "");
        };
        panel.Children.Add(_projectInfo);
        panel.Children.Add(Row(ButtonFor("查找已安装入口", () => RequestPackageAsync("package-inspect")),
            ButtonFor("检查脚本版本", () => RequestPackageAsync("package-check")), ButtonFor("下载或更新", InstallAsync)));
        panel.Children.Add(Row(ButtonFor("更新与下载设置", () =>
        {
            ShowProfileSection("updates");
            _profileSection.StartBringIntoView();
            return Task.CompletedTask;
        }), ButtonFor("检查应用更新", () => RequestPackageAsync("update-check")), ButtonFor("下载应用安装包", DownloadUpdateAsync)));
        panel.Children.Add(Text(13, "检查版本不会申请付费下载地址。安装或更新前请先以未启用执行与代理的方式启动后台。"));
        panel.Children.Add(_transfer);
        panel.Children.Add(Row(ButtonFor("使用已安装入口", UseEntryAsync), ButtonFor("取消传输", CancelTransferAsync)));
        _scriptMirror.Toggled += async (_, _) =>
        {
            if (!_rendering) await GuardAsync(() => SavePreferenceAsync("script-mirror", _scriptMirror.IsOn));
        };
        _releaseChannel.SelectionChanged += async (_, _) =>
        {
            if (!_rendering && _releaseChannel.SelectedIndex >= 0)
                await GuardAsync(() => SavePreferenceAsync("update-channel", name: _releaseChannel.SelectedIndex == 1 ? "beta" : "stable"));
        };
    }
    private async Task PickProgramAsync()
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(AppWindow.Id);
        picker.FileTypeFilter.Add(".exe");
        var chosen = await picker.PickSingleFileAsync();
        if (chosen == null || _closed.IsCancellationRequested) return;
        var folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Yomori", "HostWorkspaces", _id.ToString("N"), "scripts");
        var key = WorkspaceProgramSelection.Match(folder, chosen.Path, _scripts.Items.OfType<string>());
        if (key == null)
            throw new InvalidOperationException($"请选择此工作区 scripts 目录中已列出的程序。新文件请刷新后再选。已安装的脚本请使用「使用已安装入口」。目录为 {folder}");
        _scripts.SelectedItem = key;
        if (string.IsNullOrWhiteSpace(_name.Text)) _name.Text = System.IO.Path.GetFileNameWithoutExtension(key);
        _name.Focus(FocusState.Programmatic);
    }
    private async Task EditMirrorAsync()
    {
        var basis = View;
        var epoch = basis.Position.Epoch;
        var version = basis.Profile?.Version ?? throw new InvalidOperationException("请先刷新工作区设置。");
        var prompt = await SendSessionCommandAsync(new("mirror-credential-prompt", Revision: basis.Revision, Version: version), epoch);
        if (!Guid.TryParseExact(prompt.ObjectId, "N", out var ticket) || ticket == Guid.Empty || _closed.IsCancellationRequested)
            throw new InvalidOperationException("未取得凭据操作确认，请重新接入。");
        var secret = new PasswordBox { Header = "仅用于本工作区。请在 60 秒内确认，将由后台保存到 Windows 凭据管理器。" };
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "脚本下载 CDK", Content = secret,
            PrimaryButtonText = "保存", SecondaryButtonText = "清除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        try
        {
            var choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.None || _closed.IsCancellationRequested) return;
            bool save = choice == ContentDialogResult.Primary;
            if (save && string.IsNullOrWhiteSpace(secret.Password)) throw new InvalidOperationException("请填写凭据，或选择清除。");
            if (save && (secret.Password.Length > 1280 || secret.Password.Any(char.IsControl)))
                throw new InvalidOperationException("凭据过长或包含控制字符，请检查输入。");
            if (basis.Revision != View.Revision || version != View.Profile?.Version)
                throw new InvalidOperationException("工作区已变化，请重新确认。");
            await SendSessionCommandAsync(new("mirror-credential", Revision: basis.Revision, Version: version, Instance: ticket,
                Enabled: save, MirrorCredential: save ? secret.Password : null), epoch);
            _message.Text = save ? "本工作区的 Mirror 酱凭据已保存。" : "本工作区的 Mirror 酱凭据已清除。";
        }
        finally { secret.Password = ""; }
    }
    private async Task SearchAsync()
    {
        var items = new List<CatalogItem>();
        var epoch = View.Position.Epoch;
        var term = _filter.Text.Trim();
        Reply reply;
        do
        {
            reply = await ReadAsync(new("catalog", Name: term, Offset: items.Count), epoch);
            items.AddRange(reply.Catalog!);
        } while (reply.More && reply.Catalog!.Length != 0);
        _catalog = items.ToArray();
        _projects.ItemsSource = items.Select(p => p.Name + " · " + p.Game).ToArray();
        _projects.SelectedIndex = items.Count == 1 ? 0 : -1;
        if (items.Count != 1) _projectInfo.Text = items.Count == 0 ? "没有匹配项目。" : $"找到 {items.Count} 个项目，请选择脚本。";
    }
    private Task RequestPackageAsync(string method, Guid preview = default)
    {
        var project = method is "update-check" or "update-download" ? null : SelectedProject?.Id ?? throw new InvalidOperationException("请先搜索并选择脚本。");
        return SendAsync(new(method, Guid.NewGuid(), View.Revision, project, Enabled: true, Version: View.Profile!.Version, Instance: preview));
    }
    private async Task DownloadUpdateAsync()
    {
        if (View.Package is not { Phase: "update-ready", Project: null } preview)
            throw new InvalidOperationException("请先检查应用更新，并确认有可用的新版安装包。");
        if (await ConfirmGraphicsAsync("下载应用安装包？", $"Yomori {preview.Version} · 将保存到工作区 updates 目录。已配置凭据时优先使用 Mirror 酱，失败后尝试 GitHub。不会自动安装。"))
            await RequestPackageAsync("update-download", preview.Operation);
    }
    private async Task InstallAsync()
    {
        if (View.Package is not { Phase: "preview" } preview || preview.Project != SelectedProject?.Id)
            throw new InvalidOperationException("请先检查所选脚本的版本。");
        if (await ConfirmGraphicsAsync("安装或更新脚本？", $"{SelectedProject!.Name} · {preview.Version} · {preview.Source}\n将下载到工作区并核对安装入口。已有程序会在原目录更新。安装器需要手动运行。"))
            await RequestPackageAsync("package-install", preview.Operation);
    }
    private Task CancelTransferAsync() => SendAsync(new("package-cancel", Instance: View.Package?.Operation ?? Guid.Empty, Enabled: true));
    private async Task UseEntryAsync()
    {
        RequireClean();
        var project = SelectedProject;
        if (project == null || View.Package is not { Programs: { Length: > 0 } programs } current || current.Project != project.Id)
            throw new InvalidOperationException("请先查找所选脚本的安装入口。");
        var select = new ComboBox { Width = 410, ItemsSource = programs, SelectedIndex = programs.Length == 1 ? 0 : -1 };
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "选择已核实的程序", Content = select,
            PrimaryButtonText = "填入任务", CloseButtonText = "取消" };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || select.SelectedItem is not string key) return;
        _tasks.SelectedIndex = -1;
        _scripts.SelectedItem = key;
        if (_scripts.SelectedIndex < 0) throw new InvalidOperationException("入口已改变，请刷新。");
        _name.Text = project.Name;
        _name.Focus(FocusState.Programmatic);
    }
    private void RenderPackage(PackageView? p)
    {
        _transfer.Text = p == null ? "暂无传输。" : $"{p.Project ?? "Yomori"} · {p.Message}" +
            (p.Installed == null ? "" : $"  已装 {p.Installed}") + (p.Version == null ? "" : $"  目标 {p.Version}") +
            (p.Phase == "downloading" ? $"  {p.Percent}%" : "");
    }
}
