using System.Diagnostics;
using System.IO;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private void AddWorkspaceSelector(StackPanel body)
    {
        var status = Text(13, "设为默认后，下次打开此目录的 Yomori 时生效。");
        status.VerticalAlignment = VerticalAlignment.Center;
        var choose = ButtonFor("选择工作区", () => ChooseWorkspaceAsync(status));
        _sessionActions.IsEnabledChanged += (_, _) => choose.IsEnabled = _sessionActions.IsEnabled;
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(status, 1);
        row.Children.Add(choose);
        row.Children.Add(status);
        body.Children.Add(row);
        _launch.Children.Add(Text(13, WorkspaceLaunchHint()));
    }

    private async Task ChooseWorkspaceAsync(TextBlock status)
    {
        // A local binding error must not reach GuardAsync's transport disconnect path.
        IReadOnlyList<Guid> ids;
        try { ids = await Task.Run(WorkspaceLaunchStore.List, _closed.Token); }
        catch (Exception)
        {
            if (!_closed.IsCancellationRequested) status.Text = "无法读取工作区列表，请检查工作区目录和读取权限后重试。";
            return;
        }
        if (_closed.IsCancellationRequested) return;
        if (ids.Count == 0)
        {
            status.Text = "暂无可选的工作区。新工作区首次启动独立后端后才会出现在列表中。";
            return;
        }

        var picker = new ListView { ItemsSource = ids.Select(id => id.ToString("N")).ToArray(),
            SelectionMode = ListViewSelectionMode.Single, SelectedIndex = -1, MaxHeight = 240 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(picker, "已有工作区编号");
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(Text(14, $"当前工作区  {_id:N}"));
        panel.Children.Add(Text(13, "请核对编号。下次打开此目录的 Yomori 时使用所选工作区，当前窗口和运行中的任务不受影响。"));
        panel.Children.Add(picker);
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "选择工作区", Content = panel,
            PrimaryButtonText = "设为默认", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false };
        picker.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = picker.SelectedIndex >= 0;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed.IsCancellationRequested) return;
        var selected = ids.ElementAtOrDefault(picker.SelectedIndex);
        if (selected == Guid.Empty) return;
        try
        {
            await Task.Run(() => WorkspaceLaunchStore.SetDefault(selected), _closed.Token);
            if (!_closed.IsCancellationRequested) status.Text = $"下次打开此目录的 Yomori 时将使用工作区 {selected:N}。";
        }
        catch (Exception error)
        {
            if (_closed.IsCancellationRequested) return;
            status.Text = error switch
            {
                DirectoryNotFoundException => "工作区目录已变更，请重新选择工作区。",
                TimeoutException => "默认工作区正在被其他窗口更新，请稍后重试。",
                InvalidDataException => "默认工作区记录损坏，已保留原记录。请修复后重试。",
                _ => "无法保存默认工作区，请检查工作区目录和写入权限后重试。"
            };
        }
    }

    private string WorkspaceLaunchHint()
    {
        var host = Path.Combine(_server, "Yomori.Host.exe");
        if (!File.Exists(host)) return "缺少配套后端。请重新安装或完整解压 Yomori，确认 server 目录中有 Yomori.Host.exe 后再打开。";
        try
        {
            var build = typeof(WorkspaceWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (string.IsNullOrEmpty(build) || FileVersionInfo.GetVersionInfo(host).ProductVersion != build)
                return "前后端版本不匹配。请用同一份安装包修复，或将完整绿色版解压到新目录后重新打开。";
        }
        catch (Exception) { return "无法核对后端版本，请检查 server 目录的读取权限或重新安装完整程序。"; }
        return "首次使用请按需选择权限，再点「启动独立后端」。已有后台请点「重新接入」。若原目录的后台正忙，请等任务结束，在原界面退出后台后再试。";
    }
}
