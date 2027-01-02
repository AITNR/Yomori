using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Helpers;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    private int _mirrorRead;
    private Guid _displayedUpdate;
    private bool _updating;

    internal static async Task<bool> ConfirmHostSettingsAsync(string title, string message)
    {
        if (App.MainWindow?.Content?.XamlRoot is not { } root) return false;
        var dialog = new ContentDialog { XamlRoot = root, Title = title, Content = new TextBlock { Text = message,
            TextWrapping = TextWrapping.Wrap }, PrimaryButtonText = "确认", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close };
        return await DialogHelper.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    private async void RefreshMirrorChyanCdkState(string? message = null)
    {
        var sequence = ++_mirrorRead;
        var generation = _loadGeneration;
        var saved = await App.MirrorCredentials.ConfiguredAsync();
        if (sequence != _mirrorRead || !IsCurrentLoad(generation)) return;
        ClearMirrorChyanCdkButton.IsEnabled = saved == true;
        MirrorChyanCdkState.Text = message ?? (saved switch { true => "已保存 CDK", false => "未配置 CDK", _ => "无法核对 CDK 状态。" });
    }
    private async void OnSaveMirrorChyanCdk(object sender, RoutedEventArgs e)
    {
        var value = MirrorChyanCdkBox.Password;
        MirrorChyanCdkBox.Password = "";
        if (string.IsNullOrWhiteSpace(value)) { RefreshMirrorChyanCdkState("请输入 Mirror 酱 CDK。"); return; }
        var ok = await App.MirrorCredentials.SaveAsync(value, () => ConfirmHostSettingsAsync("保存 Mirror 酱 CDK？",
            "保存到当前后台专用的 Windows 凭据，替换原有 CDK。"));
        RefreshMirrorChyanCdkState(ok ? null : "未确认保存，请核对后台状态。");
    }
    private async void OnClearMirrorChyanCdk(object sender, RoutedEventArgs e)
    {
        MirrorChyanCdkBox.Password = "";
        var ok = await App.MirrorCredentials.ClearAsync(() => ConfirmHostSettingsAsync("清除 Mirror 酱 CDK？",
            "仅清除当前后台的凭据。下次使用镜像下载时需要重新填写。"));
        RefreshMirrorChyanCdkState(ok ? null : "未确认清除，请核对后台状态。");
    }
    private async void RefreshGitHubTokenState()
    {
        var sequence = ++_tokenStateSeq;
        var generation = _loadGeneration;
        var status = await VM.CredentialStatusAsync("github");
        if (!IsCurrentLoad(generation) || sequence != _tokenStateSeq) return;
        GitHubTokenState.Text = status switch { true => "已保存 GitHub 令牌。", false => "未配置令牌。", _ => "无法核对令牌状态。" };
    }
    private async void OnSaveGitHubToken(object sender, RoutedEventArgs e) => await ChangeTokenAsync(true);
    private async void OnClearGitHubToken(object sender, RoutedEventArgs e) => await ChangeTokenAsync(false);
    private async Task ChangeTokenAsync(bool save)
    {
        if (_unloaded || !IsLoaded) return;
        var generation = _loadGeneration;
        var queue = DispatcherQueue;
        var sequence = ++_tokenActionSeq;
        ++_tokenStateSeq;
        var value = save ? GitHubTokenBox.Password : null;
        GitHubTokenBox.Password = "";
        GitHubTokenSaveButton.IsEnabled = GitHubTokenClearButton.IsEnabled = false;
        try
        {
            var message = await VM.ChangeGitHubTokenAsync(value, async () =>
                IsCurrentLoad(generation) && sequence == _tokenActionSeq && await ConfirmHostSettingsAsync(
                    save ? "保存并验证 GitHub 令牌？" : "清除 GitHub 令牌？",
                    save ? "后台保存到当前工作区的 Windows 凭据后，按更新代理设置向 GitHub 验证本次令牌。仅在明确拒绝时清除此版本。" :
                        "仅清除当前工作区保存的 GitHub 令牌。") && IsCurrentLoad(generation) && sequence == _tokenActionSeq);
            RunOnUi(queue, () =>
            {
                if (!IsCurrentLoad(generation) || sequence != _tokenActionSeq) return;
                ++_tokenStateSeq;
                GitHubTokenState.Text = message;
            });
        }
        catch (Exception error)
        {
            if (IsCurrentLoad(generation) && sequence == _tokenActionSeq)
                FailureLog.Write("settings.github-credential-change", code: error.HResult, localOnly: true, coalesce: true);
            RunOnUi(queue, () =>
            {
                if (IsCurrentLoad(generation) && sequence == _tokenActionSeq)
                    GitHubTokenState.Text = "未确认更改，请核对后台连接和凭据状态。";
            });
        }
        finally
        {
            RunOnUi(queue, () =>
            {
                if (IsCurrentLoad(generation) && sequence == _tokenActionSeq)
                    GitHubTokenSaveButton.IsEnabled = GitHubTokenClearButton.IsEnabled = true;
            });
        }
    }

    private async void OnCheckUpdate(object sender, RoutedEventArgs e)
    {
        if (_unloaded || !IsLoaded || _updating || !VM.SettingsOnline) return;
        var generation = _loadGeneration;
        var queue = DispatcherQueue;
        var accepted = false;
        _updating = true;
        SetUpdateBusy(true);
        HideUpdateResult();
        try
        {
            accepted = await VM.CheckUpdateAsync();
        }
        catch (Exception error)
        {
            // Report a fixed message without transport or proxy details.
            if (IsCurrentLoad(generation))
                FailureLog.Write("settings.update-check", code: error.HResult, localOnly: true, coalesce: true);
        }
        finally
        {
            RunOnUi(queue, () =>
            {
                if (!IsCurrentLoad(generation)) return;
                _updating = false;
                SetUpdateBusy(false);
                RenderHostUpdate();
                if (!accepted) ShowSettingsStatus("未能确认更新检查，请核对连接及后台状态。");
            });
        }
    }
    private void HideUpdateResult()
    {
        _displayedUpdate = Guid.Empty;
        UpdateResultBar.IsOpen = false;
        UpdateDetailsButton.Visibility = UpdateInstallerButton.Visibility = UpdateDownloadButton.Visibility = Visibility.Collapsed;
    }
    private void RenderHostUpdate()
    {
        if (!VM.SettingsOnline || VM.SettingsState?.Package is not { Project: null } update)
        {
            HideUpdateResult();
            return;
        }
        _displayedUpdate = update.Operation;
        UpdateResultBar.Title = update.Version is { Length: > 0 } ? $"Yomori {update.Version}" : "应用更新";
        UpdateResultBar.Severity = update.Phase == "failed" ? InfoBarSeverity.Error : InfoBarSeverity.Informational;
        UpdateResultText.Text = update.Message + (update.Percent is > 0 and < 100 ? $" ({update.Percent}%)" : "");
        UpdateResultBar.IsOpen = true;
        UpdateDetailsButton.Visibility = UpdateDownloadButton.Visibility = Visibility.Visible;
        UpdateDetailsButton.Content = "查看详情";
        UpdateInstallerButton.Content = update.Phase == "downloaded" ? "打开安装包目录" : "下载安装包";
        UpdateInstallerButton.Visibility = update.Phase is "downloaded" or "update-ready" ? Visibility.Visible : Visibility.Collapsed;
    }
    private async void OnOpenUpdateDetails(object sender, RoutedEventArgs e)
    {
        if (VM.SettingsState?.Package is { Project: null } update && update.Operation == _displayedUpdate)
            await DialogHelper.ShowMessageAsync("更新详情", $"{update.Version} {update.Source}\n{update.Message}");
    }
    private async void OnUpdateInstallerClicked(object sender, RoutedEventArgs e)
    {
        if (VM.SettingsState?.Package is not { Project: null } update || update.Operation != _displayedUpdate) return;
        if (update.Phase == "downloaded") { await VM.OpenDirectoryAsync("updates"); return; }
        if (update.Phase != "update-ready" || !await ConfirmHostSettingsAsync("下载安装包？",
            $"后台将下载 Yomori {update.Version} 到更新目录。不会自动安装。") || _unloaded) return;
        if (!await VM.CheckUpdateAsync(update.Operation)) ShowSettingsStatus("未确认开始下载，请重新检查更新。");
    }
    private void OnOpenUpdatePage(object sender, RoutedEventArgs e) => UpdateService.OpenUrl(UpdateService.RepoUrl + "/releases");

    private static string DescribeAccess(Snapshot? snapshot)
    {
        if (snapshot?.Profile?.Policy is not { } p) return "正在核对后台权限。";
        var active = new List<string>();
        if (snapshot.CanRunLocal) active.Add("本机执行");
        if (p.AgentEnabled) active.Add("代理");
        if (snapshot.AllowGraphics) active.Add("画面");
        if (snapshot.AllowInput) active.Add("手动输入");
        if (p.DesktopEnabled) active.Add("系统远程桌面");
        if (p.Replay) active.Add("本机回放");
        if (p.AgentReplay) active.Add("通道回放");
        if (p.AgentRepair) active.Add("代理修复");
        if (p.Shots) active.Add("异常截图");
        if (p.SessionFinish) active.Add("通道收尾");
        if (p.AutoConnect) active.Add("定时连接");
        var mcp = p.Mcp switch { "read" => "只读", "write" => "可写", _ => "关闭" };
        return $"本次授权　{(active.Count == 0 ? "无" : string.Join("、", active))}。MCP {mcp}" +
            (p.McpUntil is { } until ? $"，{until.ToLocalTime():MM-dd HH:mm:ss} 到期" : "");
    }

    private async void OnHostPermissions(object sender, RoutedEventArgs e)
    {
        var load = _loadGeneration;
        if (!await RequestHostPermissionsAsync(false) && IsCurrentLoad(load)) ShowSettingsStatus("未确认授权变更，请核对当前后台状态。");
    }
    internal static async Task<bool> RequestHostPermissionsAsync(bool enableMcp)
    {
        var vm = App.Settings;
        var consent = App.Session.PermissionReview;
        if (consent.IsCancellationRequested || App.MainWindow?.CurrentPage is not SettingsPage { IsLoaded: true } page) return false;
        var load = page._loadGeneration;
        if (App.MainWindow?.Content?.XamlRoot is not { } root || !vm.SettingsOnline || vm.SettingsState is not { } basis) return false;
        var generation = vm.SettingsGeneration;
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock { Text = DescribeAccess(basis), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "只能在空闲时重启后台。下列勾选只对本次启动有效，未勾选的旧权限不会保留。请先结束画面和远程 Web 访问。", TextWrapping = TextWrapping.Wrap });
        var boxes = new Dictionary<string, ToggleSwitch>();
        void Option(string flag, string title)
        {
            var toggle = new ToggleSwitch { Header = title, OnContent = "", OffContent = "", IsOn = enableMcp && flag == "mcp" };
            boxes.Add(flag, toggle);
            panel.Children.Add(toggle);
        }
        Option("local", "执行已核准的本机程序");
        Option("agent", "启用通道代理");
        Option("desktop", "系统远程桌面");
        Option("graphics", "连接并查看画面");
        Option("input", "允许申请手动输入");
        Option("shots", "允许异常截图");
        Option("agent-repair", "允许确认修复代理");
        Option("session-finish", "允许确认断开或注销通道");
        Option("auto-connect", "允许计划自动连接");
        Option("replay", "允许确认本机回放");
        Option("agent-replay", "允许确认通道回放");
        AddLanGrantOptions(panel, boxes);
        Option("mcp", "本机 MCP 只读访问");
        Option("mcp-write", "允许 MCP 修改和执行队列");
        var secret = new PasswordBox { Header = "本次 MCP 令牌，32–256 个非空格 ASCII 字符", MaxLength = 256, PasswordRevealMode = PasswordRevealMode.Hidden };
        panel.Children.Add(secret);
        bool On(string key) => boxes[key].IsOn;
        void Set(string key, bool enabled)
        {
            boxes[key].IsEnabled = enabled;
            if (!enabled) boxes[key].IsOn = false;
        }
        void Sync()
        {
            Set("input", On("graphics"));
            Set("auto-connect", On("graphics") && On("agent"));
            foreach (var key in new[] { "shots", "agent-repair", "session-finish" }) Set(key, On("agent"));
            Set("mcp-write", On("mcp"));
            Set("replay", On("local") && !On("mcp-write"));
            Set("agent-replay", On("agent") && !On("mcp-write"));
            secret.IsEnabled = On("mcp");
            if (!secret.IsEnabled) secret.Password = "";
        }
        foreach (var toggle in boxes.Values) toggle.Toggled += (_, _) => Sync();
        Sync();
        var dialog = new ContentDialog { XamlRoot = root, Title = "管理本次后台授权", Content = new ScrollViewer { Content = panel,
            MaxHeight = 460 }, CloseButtonText = "取消", PrimaryButtonText = "重启并核对授权", DefaultButton = ContentDialogButton.Close };
        try
        {
            if (await DialogHelper.ShowAsync(dialog) != ContentDialogResult.Primary || vm.SettingsGeneration != generation ||
                consent.IsCancellationRequested || !page.IsCurrentLoad(load) || !ReferenceEquals(page, App.MainWindow?.CurrentPage)) return false;
            var grants = boxes.Where(pair => pair.Value.IsOn).Select(pair => "--allow-" + pair.Key).ToArray();
            return await vm.AuthorizeAsync(grants, vm.CaptureMcpUiSnapshot().Port, On("mcp") ? secret.Password : null, consent);
        }
        finally { secret.Password = ""; }
    }
    internal static async Task<int[]?> SelectProgramsAsync(ProgramOffer offer, bool local, bool agent)
    {
        if (App.MainWindow?.Content?.XamlRoot is not { } root) return null;
        var target = (local, agent) switch { (true, true) => "本机和已配置的通道", (true, false) => "本机", _ => "已配置的通道" };
        var choices = new List<CheckBox>();
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = $"本次允许在{target}执行勾选的程序。请同时核对子任务。未选择、文件被替换或新安装的程序均不能执行。无法核实 {offer.Unavailable} 项。", TextWrapping = TextWrapping.Wrap });
        foreach (var image in offer.Programs)
        {
            var row = new CheckBox { IsChecked = false, Content = new TextBlock { TextWrapping = TextWrapping.Wrap,
                Text = $"{image.Path}\n文件 ID {image.FileId} · {image.Size:N0} 字节\nSHA-256 {image.Sha256}", MaxWidth = 400 } };
            panel.Children.Add(row);
            choices.Add(row);
        }
        var dialog = new ContentDialog { XamlRoot = root, Title = "核对本次可执行程序", Content = new ScrollViewer { Content = panel,
            MaxHeight = 460 }, CloseButtonText = "取消", PrimaryButtonText = "确认选中项并重启", DefaultButton = ContentDialogButton.Close };
        if (await DialogHelper.ShowAsync(dialog) != ContentDialogResult.Primary) return null;
        return Enumerable.Range(0, choices.Count).Where(i => choices[i].IsChecked == true).ToArray();
    }

    private async void OnMcpRevokeWrite(object sender, RoutedEventArgs e)
    {
        var load = _loadGeneration;
        var interaction = App.Session.InteractionGeneration;
        var basis = VM.SettingsGeneration;
        if (!await ConfirmHostSettingsAsync("撤销本次写权限？", "MCP 将改为只读，已受理任务继续执行。") ||
            !IsCurrentLoad(load) || interaction != App.Session.InteractionGeneration || basis != VM.SettingsGeneration) return;
        if (!await VM.LimitAccessAsync(true, 0) && IsCurrentLoad(load)) ShowSettingsStatus("未确认撤销写权限。");
    }
    private async void OnMcpLimit(object sender, RoutedEventArgs e)
    {
        var basis = VM.SettingsGeneration;
        var minutes = new TextBox { Header = "多少分钟后关闭 MCP（1 至 1440，只能缩短）", Text = "15" };
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "限时访问", Content = minutes,
            PrimaryButtonText = "确认", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await DialogHelper.ShowAsync(dialog) != ContentDialogResult.Primary || basis != VM.SettingsGeneration) return;
        if (!int.TryParse(minutes.Text, out int count) || count is < 1 or > 1440 || !await VM.LimitAccessAsync(false, count * 60))
            ShowSettingsStatus("未确认缩短访问时间，请核对输入与现有期限。");
    }
}
