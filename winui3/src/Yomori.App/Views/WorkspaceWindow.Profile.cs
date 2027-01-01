using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private readonly ComboBox _theme = new() { Header = "工作区主题", Width = 180 };
    private readonly ToggleSwitch _autoExit = new() { Header = "任务全部成功后退出工作区" };
    private readonly ToggleSwitch _localQueue = new() { Header = "允许编排使用本机队列" };
    private readonly ToggleSwitch _historyModel = new() { Header = "查看历史异常时使用 GPU 日志模型" };
    private readonly ToggleSwitch _model = new() { Header = "使用已导入的 GPU 日志模型" };
    private readonly TextBlock _modelState = Text(13);
    private readonly ToggleSwitch _taskNotices = new() { Header = "任务结束通知" };
    private readonly ToggleSwitch _channelNotices = new() { Header = "通道结束通知" };
    private readonly ComboBox _configured = new() { Header = "配置副本中的通道", Width = 360 };
    private readonly TextBlock _configState = Text(13);
    private ProfileChannel[] _configuredRows = [];
    private static readonly string[] Themes = ["system", "light", "dark"];
    private readonly Expander _profileSection = new() { Header = "工作区设置与通道", HorizontalAlignment = HorizontalAlignment.Stretch };
    private void ShowProfileSection(string key)
    {
        _profileSection.IsExpanded = true;
        if (_profileSection.Content is Views.SettingsPage page) page.SelectWorkspaceSection(key);
    }
    private void AddProfileControls()
    {
        var sections = new List<(string Key, string Title, StackPanel Panel)>();
        StackPanel Section(string key, string title)
        {
            var section = new StackPanel { Spacing = 10 };
            section.Children.Add(Text(20, title));
            sections.Add((key, title, section));
            return section;
        }
        var panel = Section("general", "常规");
        _online.Children.Add(_profileSection);
        _theme.ItemsSource = new[] { "跟随系统", "浅色", "深色" };
        panel.Children.Add(_theme);
        AddPolicyControls(panel, Section("privacy", "隐私与诊断"));
        panel.Children.Add(_autoExit);
        panel.Children.Add(Text(13, "整批成功且空闲时退出界面和后台，后续日历不再运行。有未保存草稿、图形连接或未决操作时取消本次自动退出。"));
        _autoExit.Toggled += async (_, _) =>
        {
            if (_rendering) return;
            await GuardAsync(() => SavePreferenceAsync("auto-exit", _autoExit.IsOn));
            if (!_closed.IsCancellationRequested && _view?.Profile is { } current)
            {
                _rendering = true;
                try { _autoExit.IsOn = current.AutoExit; }
                finally { _rendering = false; }
            }
        };
        panel.Children.Add(_localQueue);
        panel.Children.Add(Text(13, "关闭后，含启用中本机队列的时段将无法启动。打开后仍需在启动后端时授权本机执行。"));
        panel = Section("logs", "日志模型");
        panel.Children.Add(_model);
        panel.Children.Add(_modelState);
        panel.Children.Add(_historyModel);
        panel.Children.Add(Text(13, "仅在查看已结束批次的异常时补充分析最近 500 行面板记录。优先复用已整理结果，不改变运行状态。"));
        _historyModel.Toggled += async (_, _) =>
        {
            if (!_rendering) await GuardAsync(() => SavePreferenceAsync("history-model", _historyModel.IsOn));
        };
        panel = Section("notifications", "通知");
        panel.Children.Add(_taskNotices);
        panel.Children.Add(Text(13, "每个脚本任务结束后通知一次。等待步骤和子任务只记入运行记录。开启托盘后，系统提醒可打开对应批次。"));
        panel.Children.Add(_channelNotices);
        panel.Children.Add(Text(13, "每条通道结束后写入一条工作区通知。整批通知可单独设置。"));
        panel.Children.Add(_notifications);
        panel.Children.Add(Text(13, "开启后，批次结束会写入此工作区的通知历史。"));
        AddSkyPreferences(Section("skydive", "Skydive"));
        panel = Section("updates", "更新与下载");
        panel.Children.Add(_releaseChannel);
        panel.Children.Add(Text(13, "仅影响此工作区检查应用更新的渠道。在脚本目录与更新中发起检查。"));
        panel.Children.Add(_scriptMirror);
        panel.Children.Add(Text(13, "只影响脚本下载。应用检查更新仍优先查询 Mirror 酱。"));
        panel.Children.Add(ButtonFor("工作区 Mirror 酱凭据", EditMirrorAsync));
        panel = Section("channels", "通道");
        _configured.Width = 290;
        panel.Children.Add(Row(_configured, ButtonFor("预览删除影响", RemoveConfiguredAsync)));
        panel.Children.Add(_configState);
        _profileSection.Content = new Views.SettingsPage(sections);
        _theme.SelectionChanged += async (_, _) =>
        {
            if (!_rendering && _theme.SelectedIndex >= 0)
                await GuardAsync(() => SavePreferenceAsync("theme", name: Themes[_theme.SelectedIndex]));
        };
        _localQueue.Toggled += async (_, _) =>
        {
            if (!_rendering) await GuardAsync(() => SavePreferenceAsync("local", _localQueue.IsOn));
        };
        _model.Toggled += async (_, _) =>
        {
            if (!_rendering) await GuardAsync(() => SavePreferenceAsync("log-model", _model.IsOn));
        };
        _taskNotices.Toggled += async (_, _) =>
        {
            if (!_rendering) await GuardAsync(() => SavePreferenceAsync("task-notices", _taskNotices.IsOn));
        };
        _channelNotices.Toggled += async (_, _) =>
        {
            if (!_rendering) await GuardAsync(() => SavePreferenceAsync("channel-notices", _channelNotices.IsOn));
        };
    }
    private Task SavePreferenceAsync(string key, bool? enabled = null, string? name = null) =>
        SendAsync(new("profile", Guid.NewGuid(), View.Revision, key, name, Enabled: enabled, Version: View.Profile!.Version));
    private void RenderPreferences(ProfileView profile)
    {
        _theme.SelectedIndex = Math.Max(0, Array.IndexOf(Themes, profile.Theme));
        var theme = profile.Theme switch
        {
            "light" => ElementTheme.Light, "dark" => ElementTheme.Dark, _ => ElementTheme.Default
        };
        ((FrameworkElement)Content).RequestedTheme = theme;
        foreach (var page in _pages.Values.ToArray())
            if (page.Content is FrameworkElement root) root.RequestedTheme = theme;
        RenderPolicy(profile.Policy);
        RenderSkyPreferences(profile.Sky);
        _autoExit.IsOn = profile.AutoExit;
        _localQueue.IsOn = profile.Local;
        _scriptMirror.IsOn = profile.ScriptMirror;
        _releaseChannel.SelectedIndex = profile.UpdateChannel == "beta" ? 1 : 0;
        _model.IsOn = profile.LogModel;
        _historyModel.IsEnabled = profile.LogModel && profile.ModelInstalled;
        _historyModel.IsOn = profile.AnalyzeHistory && _historyModel.IsEnabled;
        _modelState.Text = (profile.ModelInstalled ? "已检测到模型。" : "未检测到可用模型，使用原有日志规则。") +
            "仅在有脚本面板日志时使用显卡，不改变任务结果或通知。";
        _taskNotices.IsOn = profile.TaskNotices;
        _channelNotices.IsOn = profile.ChannelNotices;
    }
    private void RenderProfile(ProfileView profile)
    {
        RenderPreferences(profile);
        var previous = _configuredRows.ElementAtOrDefault(_configured.SelectedIndex)?.Id;
        _configuredRows = profile.Channels;
        _configured.ItemsSource = profile.Channels.Select(c => c.Name + (c.Enabled ? "" : "（已停用）") + " · " +
            (c.Credential switch { "found" => "已有工作区凭据", "missing" => "无工作区凭据", _ => "凭据状态未知" })).ToArray();
        _configured.SelectedIndex = Array.FindIndex(_configuredRows, row => row.Id == previous);
        _configState.Text = (profile.Migrated ? "旧队列已迁移，原文件保存在工作区 backups 目录。" : "") +
            "仅显示此工作区的凭据状态。删除配置不会删除系统凭据，也不会自动更改独立代理配置。";
    }
    private async Task RemoveConfiguredAsync()
    {
        RequireClean();
        var selected = _configuredRows.ElementAtOrDefault(_configured.SelectedIndex)
            ?? throw new InvalidOperationException("请先选择配置通道。");
        var preview = (await ReadAsync(new("preview-removal", Channel: selected.Id), View.Position.Epoch)).Removal!;
        if (preview.Revision != View.Revision || preview.Version != View.Profile!.Version)
            throw new InvalidOperationException("数据已改变，请重新载入再预览。");
        var choices = new ComboBox { Header = "原任务引用", Width = 320 };
        choices.ItemsSource = preview.Targets.Select(target => target switch
        {
            "__keep__" => "保留原引用，不自动改派", "" => "改派到本机",
            _ => "改派到 " + (_configuredRows.FirstOrDefault(c => c.Id == target)?.Name ?? target)
        }).ToArray();
        choices.SelectedIndex = 0;
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(Text(14, $"共有 {preview.References} 处引用，今天有 {preview.EnabledToday} 项已启用任务。改派会清除该通道的环境绑定。"));
        content.Children.Add(choices);
        var confirm = new ContentDialog { XamlRoot = Content.XamlRoot, Title = $"删除通道 {preview.Name}？", Content = content,
            PrimaryButtonText = "确认删除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await confirm.ShowAsync() == ContentDialogResult.Primary && choices.SelectedIndex >= 0)
            await SendAsync(new("remove-channel", Guid.NewGuid(), preview.Revision, preview.Targets[choices.SelectedIndex],
                Enabled: true, Channel: preview.Id, Version: preview.Version));
    }
}
