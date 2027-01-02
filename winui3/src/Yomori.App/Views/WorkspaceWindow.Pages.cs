using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.ViewModels;
using Yomori.Services;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private readonly Dictionary<string, Window> _pages = [];

    private Views.ChannelsPage? _channelPage;
    private Task OpenChannelsAsync()
    {
        if (_pages.TryGetValue("channels", out var existing))
        {
            existing.Activate();
            return Task.CompletedTask;
        }
        var page = new Views.ChannelsPage(View, async (basis, command) =>
        {
            if (_busy || !_connected || _unconfirmed.HasValue || _closed.IsCancellationRequested ||
                basis.Position.Epoch != View.Position.Epoch || basis.Revision != View.Revision || basis.Profile?.Version != View.Profile?.Version)
                return (false, "当前后台不可用或配置已变化。请回工作区核对后再试。");
            bool applied = false;
            await GuardAsync(async () =>
            {
                if (command.Method == "snapshot") await RefreshAsync();
                else await SendAsync(command);
                applied = true;
                _message.Text = command.Method == "snapshot" ? "已刷新通道状态。" : "已保存工作区通道设置。";
            });
            return (applied, _message.Text);
        }) { RequestedTheme = ((FrameworkElement)Content).RequestedTheme };
        var window = new Window { Title = $"Yomori · 工作区 {_id:N} · 通道管理", Content = page };
        window.Closed += (_, _) => { _pages.Remove("channels"); _channelPage = null; };
        try
        {
            window.AppWindow.Resize(new Windows.Graphics.SizeInt32(890, 780));
            _pages.Add("channels", window);
            _channelPage = page;
            window.Activate();
        }
        catch (Exception ex)
        {
            FailureLog.Write("workspace.channels-page", ex, localOnly: true);
            window.Close();
            throw;
        }
        return Task.CompletedTask;
    }

    private Views.TaskWorkspacePage? _taskPage;

    private Task OpenTasksAsync(bool today)
    {
        if (_pages.TryGetValue("tasks", out var existing))
        {
            _taskPage!.ShowWorkspaceTab(today);
            existing.Activate();
            return Task.CompletedTask;
        }
        var page = new Views.TaskWorkspacePage(View, today, WorkspaceTaskActionAsync, WorkspaceDayEditAsync)
        {
            RequestedTheme = ((FrameworkElement)Content).RequestedTheme
        };
        var window = new Window { Title = $"Yomori · 工作区 {_id:N} · 任务与日历", Content = page };
        window.Closed += (_, _) => { _pages.Remove("tasks"); _taskPage = null; };
        try
        {
            window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1050, 780));
            _pages.Add("tasks", window);
            _taskPage = page;
            window.Activate();
        }
        catch (Exception ex)
        {
            FailureLog.Write("workspace.task-page", ex, localOnly: true);
            window.Close();
            throw;
        }
        return Task.CompletedTask;
    }

    private async Task WorkspaceDayEditAsync(Yomori.Contracts.Snapshot basis, Yomori.Contracts.Command command)
    {
        RequireClean();
        if (_busy || !_connected || _closed.IsCancellationRequested || _unconfirmed.HasValue ||
            basis.Position.Epoch != View.Position.Epoch || basis.Revision != View.Revision ||
            basis.TodayKey == null || basis.TodayKey != View.TodayKey || basis.TodayScope == null ||
            basis.TodayScope != View.TodayScope || basis.Profile == null || basis.Profile.Version != View.Profile?.Version)
            throw new InvalidOperationException("工作区繁忙或安排已变化，请核对后重试。");
        bool applied = false;
        await GuardAsync(async () =>
        {
            await SendAsync(command with { Operation = Guid.NewGuid(), Revision = basis.Revision,
                ExpectedDay = basis.TodayKey, Scope = basis.TodayScope, Version = basis.Profile.Version });
            applied = true;
        });
        if (!applied) throw new InvalidOperationException(_message.Text);
    }

    private async Task WorkspaceTaskActionAsync(Yomori.Contracts.Snapshot basis, string action, string id, string? channel)
    {
        if (_busy || !_connected || _unconfirmed.HasValue || _closed.IsCancellationRequested)
            throw new InvalidOperationException("请先回工作区核对连接和待确认操作，之后再试。");
        RequireClean();
        if (basis.Position.Epoch != View.Position.Epoch || basis.Revision != View.Revision ||
            basis.TodayKey != View.TodayKey || basis.Profile?.Version != View.Profile?.Version)
            throw new InvalidOperationException("工作区安排已变化，请重新选择。");
        if (action == "start" && channel != null && basis.TodayKey != null)
        {
            var slot = basis.Today.Single(s => s.Id == id);
            if (slot.Queues?.Any(q => q.Channel == channel && q.Enabled) != true)
                throw new InvalidOperationException("当前通道已停用或不在此时段。");
            var page = _taskPage ?? throw new InvalidOperationException("请重新打开任务页。");
            await GuardAsync(async () =>
            {
                var check = await CheckQueuesAsync(basis, id, channel);
                if (_taskPage != page || _closed.IsCancellationRequested) return;
                if (!check.Ready)
                {
                    await new ContentDialog { XamlRoot = page.XamlRoot, Title = "通道尚未就绪", Content = check.Text,
                        CloseButtonText = "关闭" }.ShowAsync();
                    return;
                }
                var dialog = new ContentDialog { XamlRoot = page.XamlRoot, Title = "仅启动所选通道？",
                    Content = $"{basis.TodayKey} · {slot.Time ?? "手动"} · {check.Text}\n这会立即执行该通道的已启用步骤，其他通道不会启动。",
                    PrimaryButtonText = "启动", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || _taskPage != page || _closed.IsCancellationRequested) return;
                Activate();
                await SendAsync(new("start", Guid.NewGuid(), basis.Revision, id, Channel: channel, Scope: basis.TodayKey, Version: basis.Profile?.Version));
            });
            return;
        }
        if (action is "archive" or "restore")
        {
            var archive = action == "archive";
            var name = archive ? basis.Tasks.Single(t => t.Id == id).Name : basis.Archived!.Single(t => t.Id == id).Name;
            var page = _taskPage ?? throw new InvalidOperationException("请重新打开任务库。");
            await GuardAsync(async () =>
            {
                var prompt = new ContentDialog { XamlRoot = page.XamlRoot, Title = (archive ? "归档 · " : "恢复 · ") + name,
                    Content = archive ? "保留原有安排，所有排期跳过此任务。可以从已归档列表恢复。" : "恢复后，启用的排期将再次执行此任务。请核对原有安排和授权。",
                    PrimaryButtonText = archive ? "归档" : "恢复", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
                if (await prompt.ShowAsync() != ContentDialogResult.Primary || page != _taskPage || _closed.IsCancellationRequested) return;
                RequireClean();
                if (View.Position.Epoch != basis.Position.Epoch || View.Revision != basis.Revision)
                    throw new InvalidOperationException("任务已变化，请重新选择。");
                await SendAsync(new("archive-task", Guid.NewGuid(), basis.Revision, id, Enabled: archive));
            });
            return;
        }
        int index = Array.FindIndex(View.Tasks, t => t.Id == id);
        if (index < 0 || action is not ("copy" or "edit")) throw new InvalidOperationException("请重新选择任务。");
        Activate();
        _tasks.SelectedIndex = index;
        if (action == "copy") await GuardAsync(CopyTaskAsync);
        _name.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.25 });
        _name.Focus(FocusState.Programmatic);
    }

    private Task OpenWorkspacePageAsync(bool stats)
    {
        string? batch = stats ? null : _selectedRun;
        string key = stats ? "stats" : "logs/" + batch;
        if (_pages.TryGetValue(key, out var existing))
        {
            existing.Activate();
            return Task.CompletedTask;
        }
        var source = new WorkspacePageSource(_client, View.Position.Epoch, batch);
        var window = new Window { Title = $"Yomori · 工作区 {_id:N} · " + (stats ? "耗时统计" : "日志") };
        window.Closed += (_, _) =>
        {
            _pages.Remove(key);
            source.Dispose();
        };
        try
        {
            var layout = new Grid { Padding = new Thickness(18), RowSpacing = 12 };
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            layout.Children.Add(Text(14, stats
                ? "仅统计本工作区最近 60 天有耗时记录的主任务。旧版未单独记录的任务不计入。点击异常标记查看同通道的批次日志。"
                : (batch == null ? "跟随最新批次" : $"批次 {batch}") + " · 每批读取最近 500 行脚本日志。清空仅影响当前窗口。"));
            Page page = stats ? new Views.StatsPage(source) : new Views.LogsPage(source);
            Grid.SetRow(page, 1);
            layout.Children.Add(page);
            layout.RequestedTheme = ((FrameworkElement)Content).RequestedTheme;
            window.Content = layout;
            window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1150, 820));
            _pages.Add(key, window);
            window.Activate();
        }
        catch (Exception error)
        {
            FailureLog.Write("workspace.open-page", error, localOnly: true);
            window.Close();
            throw;
        }
        return Task.CompletedTask;
    }

    private void CloseWorkspacePages()
    {
        foreach (var (key, window) in _pages.ToArray())
        {
            if (key == "channels" && !_closed.IsCancellationRequested && _channelPage?.EditingChannel == true)
            {
                _channelPage.SetWorkspaceWritable(false);
                continue;
            }
            window.Close();
        }
    }
}
