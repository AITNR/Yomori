using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using HostSnapshot = Yomori.Contracts.Snapshot;
using HostTask = Yomori.Contracts.TaskInfo;

namespace Yomori.Views;

public sealed partial class TaskWorkspacePage
{
    // This constructor never creates the local task editor, sessions or calendar store.
    private readonly Func<HostSnapshot, string, string, string?, Task>? _workspaceAction;
    private HostSnapshot? _workspaceView;
    private string? _workspaceSelection;
    private bool _showToday;

    internal TaskWorkspacePage(HostSnapshot view, bool today, Func<HostSnapshot, string, string, string?, Task> action)
    {
        _workspaceAction = action;
        InitializeComponent();
        LocalNavigation.Visibility = LocalFilter.Visibility = LocalImport.Visibility = Visibility.Collapsed;
        LocalNavigation.IsEnabled = LocalFilter.IsEnabled = LocalImport.IsEnabled = false;
        Actions.Children.Add(Command("工作区任务库", () => ShowWorkspaceTab(false)));
        Actions.Children.Add(Command("今日安排", () => ShowWorkspaceTab(true)));
        _showToday = today;
        UpdateWorkspace(view);
    }

    internal void UpdateWorkspace(HostSnapshot view)
    {
        var previous = _workspaceView;
        _workspaceView = view;
        if (previous != null && previous.Revision == view.Revision && previous.TodayKey == view.TodayKey &&
            previous.Active?.Batch == view.Active?.Batch && previous.Maintenance == view.Maintenance &&
            previous.Unresolved == view.Unresolved && previous.Profile?.Version == view.Profile?.Version) return;
        ShowWorkspaceTab(_showToday);
    }

    internal void ShowWorkspaceTab(bool today)
    {
        _showToday = today;
        Heading.Text = today ? $"今日安排 · {_workspaceView!.TodayKey}" : "任务设置";
        LibraryArea.Visibility = Show(!today);
        CalendarArea.Visibility = Show(today);
        if (today) RenderWorkspaceDay(); else RenderWorkspaceList();
    }

    private void RenderWorkspaceList()
    {
        var view = _workspaceView!;
        var keyword = Search.Text.Trim();
        var matches = view.Tasks.Where(t => t.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            t.Executable?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true).ToArray();
        TaskCount.Text = $"任务库 · {matches.Length}/{view.Tasks.Length}";
        LibraryItems.Children.Clear();
        foreach (var task in matches)
        {
            var item = Command(task.Name, () => ShowWorkspaceTask(view, task), subtle: true);
            item.HorizontalAlignment = HorizontalAlignment.Stretch;
            item.HorizontalContentAlignment = HorizontalAlignment.Left;
            LibraryItems.Children.Add(item);
        }
        ShowWorkspaceTask(view, matches.FirstOrDefault(t => t.Id == _workspaceSelection) ?? matches.FirstOrDefault());
    }

    private void ShowWorkspaceTask(HostSnapshot view, HostTask? task)
    {
        Identity.Children.Clear();
        Overview.Children.Clear();
        LibraryFooter.Children.Clear();
        if (task == null)
        {
            Identity.Children.Add(Label(view.Tasks.Length == 0 ? "请在工作区添加任务" : "没有匹配的任务"));
            return;
        }
        _workspaceSelection = task.Id;
        Identity.Children.Add(Stack(Label(task.Name, 20, bold: true), Label(task.Executable ?? "未找到工作区程序", muted: true)));
        Overview.Children.Add(Card(Stack(Label(task.TimeoutMinutes == 0 ? "不限时" : $"超时 · {task.TimeoutMinutes} 分钟"),
            Label(task.Log == null ? "未启用脚本日志" : $"脚本日志 · {task.Log}", muted: true))));
        Overview.Children.Add(Label($"子任务 · {task.Children?.Length ?? 0}", bold: true));
        foreach (var child in task.Children ?? [])
            Overview.Children.Add(Card(Stack(Label(child.Name), Label($"{child.DelaySeconds} 秒后 · {(child.Enabled ? "启用" : "停用")} · {child.Executable}", muted: true))));
        Overview.Children.Add(Label("今日引用", bold: true));
        int references = 0;
        foreach (var slot in view.Today)
            foreach (var queue in slot.Queues ?? [])
                if (queue.Tasks.Contains(task.Id))
                {
                    references++;
                    Overview.Children.Add(Label($"{slot.Time ?? "手动"} · {WorkspaceChannel(view, queue.Channel)}{(queue.Enabled ? "" : "（队列停用）")}"));
                }
        if (references == 0) Overview.Children.Add(Label("今天没有安排", muted: true));
        LibraryFooter.Children.Add(ActionButton("在工作区编辑", () => _workspaceAction!(view, "edit", task.Id, null), primary: true));
        LibraryFooter.Children.Add(ActionButton("复制到任务库", () => _workspaceAction!(view, "copy", task.Id, null)));
    }

    private static string WorkspaceChannel(HostSnapshot view, string id) => id.Length == 0 ? "本机" :
        view.Profile?.Channels.FirstOrDefault(c => c.Id == id)?.Name ?? id;

    private void RenderWorkspaceDay()
    {
        var view = _workspaceView!;
        Board.Children.Clear();
        if (view.Today.Length == 0) Board.Children.Add(Label("今天没有安排。可在工作区设置日历规则。"));
        var names = view.Tasks.ToDictionary(t => t.Id, t => t.Name);
        foreach (var slot in view.Today)
        {
            var rows = new StackPanel { Spacing = 10 };
            rows.Children.Add(Label(slot.Time ?? "手动启动", 18, bold: true));
            foreach (var queue in slot.Queues ?? [])
            {
                var steps = Stack(Label(WorkspaceChannel(view, queue.Channel) + (queue.Enabled ? "" : "（队列停用）"), bold: true));
                for (int i = 0; i < queue.Tasks.Length; i++)
                {
                    var id = queue.Tasks[i];
                    var name = id.Length == 0 ? $"等待 {queue.Waits?[i]} 秒" : names.GetValueOrDefault(id, "任务已移除");
                    var off = queue.EnabledEntries?[i] == false;
                    steps.Children.Add(Label($"{i + 1}. {name}{(off ? "（停用）" : "")}", muted: off));
                }
                var run = ActionButton("仅启动此通道", () => _workspaceAction!(view, "start", slot.Id, queue.Channel));
                run.IsEnabled = queue.Enabled && view.Active == null && !view.Maintenance && !view.Unresolved.HasValue;
                rows.Children.Add(Line(null, steps, run));
            }
            Board.Children.Add(Card(rows));
        }
    }
}
