using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.ViewModels;
using Yomori.Services;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private readonly Dictionary<string, Window> _pages = [];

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
        foreach (var window in _pages.Values.ToArray()) window.Close();
    }
}
