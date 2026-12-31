using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.ViewModels;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private readonly WorkspaceHomeSource _homeSource;
    internal HomePageModel Home { get; }
    private Task OpenHomeAsync()
    {
        if (_pages.TryGetValue("home", out var page))
        {
            page.Activate();
            return Task.CompletedTask;
        }
        var frame = new Frame();
        if (!frame.Navigate(typeof(Views.HomePage))) throw new InvalidOperationException("无法打开工作区首页。");
        var grid = new Grid { Padding = new Thickness(16), RowSpacing = 8 };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RequestedTheme = ((FrameworkElement)Content).RequestedTheme;
        grid.Children.Add(Text(14, "今日时段与画面状态跟随后台。均耗取最近 50 个批次中已完成批次的平均时长。启动、停止和连接请回到工作区确认。"));
        Grid.SetRow(frame, 1);
        grid.Children.Add(frame);
        var window = new Window { Title = $"Yomori · 工作区 {_id:N} · 首页", Content = grid };
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1180, 810));
        // A theme change can unload a visual without closing its window.
        window.Closed += (_, _) =>
        {
            if (frame.Content is Views.HomePage home) home.DeactivateHome();
            _pages.Remove("home");
        };
        _pages.Add("home", window);
        window.Activate();
        return Task.CompletedTask;
    }
    private void NavigateHome(string target)
    {
        if (_closed.IsCancellationRequested || !_connected || !_pages.ContainsKey("home")) return;
        if (target == "stats") { _ = GuardAsync(() => OpenWorkspacePageAsync(true)); return; }
        if (target is "date-orchestration" or "task-library") { _ = GuardAsync(() => OpenTasksAsync(target == "date-orchestration")); return; }
        if (target == "channels" && _board != null) { _board.Activate(); return; }
        Activate();
        FrameworkElement section = _slots;
        if (target == "channel-mgmt") { _ = GuardAsync(OpenChannelsAsync); return; }
        if (target == "settings")
        {
            ShowProfileSection("general");
            section = _profileSection;
        }
        else if (target == "running") section = _running;
        else if (target == "channels") section = _displayChannel;
        else if (target.StartsWith("ch:", StringComparison.Ordinal))
        {
            int index = Array.FindIndex(_displayTargets, row => row.Id == target[3..]);
            if (index >= 0)
            {
                _displayChannel.SelectedIndex = index;
                section = _displayChannel;
            }
            else
            {
                ShowProfileSection("channels");
                section = _profileSection;
            }
        }
        section.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.3 });
    }
}
