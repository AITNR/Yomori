using Microsoft.UI.Xaml.Controls;
using Yomori.Services;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private enum SkyAction { Login, Query, Logout, Check }
    private readonly TextBlock _skyLoginStatus = Text(13);
    private readonly TextBlock _skyEngine = Text(13);
    private CodexAccount? _skyLogin;
    private static string EffortLabel(string effort) => effort switch
    {
        "low" => "低", "medium" => "中", "high" => "高", _ => "待选择"
    };

    private async Task EditSkyEngineAsync()
    {
        var profile = View.Profile!;
        var sky = profile.Sky!;
        string[] levels = ["low", "medium", "high"];
        var model = new TextBox { Header = "实时模型", Text = sky.Model, MaxLength = 64 };
        var effort = new ComboBox { Header = "推理强度", ItemsSource = levels.Select(EffortLabel).ToArray(),
            SelectedIndex = Array.IndexOf(levels, sky.Effort) };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(model);
        panel.Children.Add(effort);
        var dialog = new ContentDialog { XamlRoot = _skyEngine.XamlRoot, Title = "实时服务模型", Content = panel,
            PrimaryButtonText = "保存", CloseButtonText = "取消" };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed.IsCancellationRequested) return;
        if (View.Profile?.Version != profile.Version) throw new InvalidOperationException("设置已变化，请刷新后重新选择模型。");
        var level = levels.ElementAtOrDefault(effort.SelectedIndex) ?? "";
        var name = model.Text.Trim();
        SkydiveEngine.Validate(name, level);
        await SavePreferenceAsync("sky-engine", name: name + ":" + level);
    }

    private async Task SkyAccountAsync(SkyAction action)
    {
        var previous = _skyLogin;
        var initial = View;
        var settings = initial.Profile!.Sky!;
        if (action is SkyAction.Login or SkyAction.Check && !settings.Enabled)
            throw new InvalidOperationException("请先在工作区开启 Skydive。");
        if (action is SkyAction.Logout or SkyAction.Check && previous == null)
            throw new InvalidOperationException("请先查询或登录当前工作区的账号。");
        var root = _skyLoginStatus.XamlRoot;
        if (action == SkyAction.Logout)
        {
            var confirm = new ContentDialog { XamlRoot = root, Title = "注销工作区账号？",
                Content = $"将注销 {Views.SettingsPage.MaskSkyAccount(previous!)}，影响使用同一工作区的所有窗口。",
                PrimaryButtonText = "注销", CloseButtonText = "取消" };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        }
        if (_closed.IsCancellationRequested) return;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        cancel.CancelAfter(TimeSpan.FromSeconds(action == SkyAction.Login ? 180 : action == SkyAction.Check ? 110 : 25));
        var token = cancel.Token;
        var status = Text(14, "正在核对工作区与登录状态…");
        var progress = new ContentDialog { XamlRoot = root, Title = "Skydive", Content = status, CloseButtonText = "取消" };
        bool finished = false;
        progress.Closing += (_, _) => { if (!finished) cancel.Cancel(); };
        var shown = progress.ShowAsync();
        _skyLogin = null;
        _skyLoginStatus.Text = "";
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (!_connected || initial.Position.Epoch != View.Position.Epoch || initial.Profile.Version != View.Profile?.Version)
                throw new InvalidOperationException("工作区已变化，请重新查询。");
        }
        async Task CheckHost(CancellationToken ct)
        {
            Check();
            var reply = await _client.SendAsync(new("snapshot"), initial.Position.Epoch, ct);
            Check();
            if (reply.Error != null || reply.Snapshot?.Profile?.Version != initial.Profile.Version)
                throw new InvalidOperationException("工作区配置已变化，请刷新后重试。");
        }
        try
        {
            await CheckHost(token);
            using var client = await CodexAppServerClient.StartWorkspaceAsync(_id, token);
            Check();
            if (action == SkyAction.Logout)
            {
                await client.LogoutAsync(previous!, token);
                Check();
                _skyLoginStatus.Text = "已注销当前工作区账号。";
                return;
            }
            if (action == SkyAction.Login) status.Text = "请在浏览器中完成登录。";
            var account = action == SkyAction.Login ? await client.LoginAsync(uri =>
            {
                Check();
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }, token) : await client.AccountAsync(token);
            await CheckHost(token);
            if (account == null) { _skyLoginStatus.Text = "此工作区尚未登录。"; return; }
            if (previous != null && account != previous) throw new CodexFailure("账号或登录工作区已变化，请重新查询。", CodexIssue.AccountChanged);
            var summary = "已登录 ChatGPT · " + Views.SettingsPage.MaskSkyAccount(account);
            if (action == SkyAction.Check)
            {
                account.RequireWorkspace();
                SkydiveEngine.Validate(settings.Model, settings.Effort);
                var engine = new SkydiveEngine(account.Workspace!, settings.Model, settings.Effort);
                using var backend = await SkydiveBackend.OpenAsync(client, account, token);
                await CheckHost(token);
                await SkydiveLive.RunAsync(null, backend, engine, Check, async ct =>
                {
                    await client.RequireAccountAsync(account, ct);
                    await CheckHost(ct);
                }, text => { Check(); status.Text = text; }, token);
                await CheckHost(token);
                summary += " · " + status.Text;
            }
            _skyLogin = account;
            _skyLoginStatus.Text = summary;
        }
        catch (Exception error) when (!_closed.IsCancellationRequested)
        {
            _skyLoginStatus.Text = error switch
            {
                CodexFailure known => known.Message,
                OperationCanceledException => "已取消或超时。请重新查询账号状态。",
                _ => "无法确认工作区或实时服务状态，请检查后台、专用 CLI 和网络后重试。"
            };
            FailureLog.Write("workspace.sky-account", code: error.HResult, localOnly: true);
        }
        finally
        {
            finished = true;
            if (shown.Status == Windows.Foundation.AsyncStatus.Started && !_closed.IsCancellationRequested) progress.Hide();
            await shown;
        }
    }
}
