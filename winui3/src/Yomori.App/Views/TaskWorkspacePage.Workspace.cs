using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using HostCommand = Yomori.Contracts.Command;
using HostSnapshot = Yomori.Contracts.Snapshot;
using HostTask = Yomori.Contracts.TaskInfo;

namespace Yomori.Views;

public sealed partial class TaskWorkspacePage
{
    // This constructor never creates the local task editor, sessions or calendar store.
    private readonly Func<HostSnapshot, string, string, string?, Task>? _workspaceAction;
    private readonly Func<HostSnapshot, HostCommand, Task>? _editDay;
    private sealed record DayDrag(HostSnapshot Basis, string Slot, string Channel, int Index, string Id);
    private DayDrag? _dayDrag;
    private HostSnapshot? _workspaceView;
    private string? _workspaceSelection;
    private bool _showToday;
    private readonly ComboBox? _workspaceFilter;

    internal TaskWorkspacePage(HostSnapshot view, bool today, Func<HostSnapshot, string, string, string?, Task> action, Func<HostSnapshot, HostCommand, Task> editDay)
    {
        _workspaceAction = action;
        _editDay = editDay;
        InitializeComponent();
        LocalNavigation.Visibility = LocalFilter.Visibility = LocalImport.Visibility = Visibility.Collapsed;
        LocalNavigation.IsEnabled = LocalFilter.IsEnabled = LocalImport.IsEnabled = false;
        Actions.Children.Add(Command("工作区任务库", () => ShowWorkspaceTab(false)));
        Actions.Children.Add(Command("今日安排", () => ShowWorkspaceTab(true)));
        _workspaceFilter = new ComboBox { ItemsSource = new[] { "全部任务", "今日已安排", "今日未安排", "含子任务", "已归档" }, SelectedIndex = 0 };
        _workspaceFilter.SelectionChanged += (_, _) => { if (_workspaceView != null && !_showToday) RenderWorkspaceList(); };
        Actions.Children.Add(_workspaceFilter);
        _showToday = today;
        UpdateWorkspace(view);
    }

    internal void UpdateWorkspace(HostSnapshot view)
    {
        var previous = _workspaceView;
        _workspaceView = view;
        if (previous != null && previous.Position.Epoch == view.Position.Epoch && previous.Revision == view.Revision && previous.TodayKey == view.TodayKey &&
            previous.Active?.Batch == view.Active?.Batch && previous.Maintenance == view.Maintenance &&
            previous.Unresolved == view.Unresolved && previous.Profile?.Version == view.Profile?.Version) return;
        ShowWorkspaceTab(_showToday);
    }

    internal void ShowWorkspaceTab(bool today)
    {
        _dayDrag = null;
        _showToday = today;
        Heading.Text = today ? $"今日安排 · {_workspaceView!.TodayKey}" : "任务设置";
        _workspaceFilter!.Visibility = Show(!today);
        LibraryArea.Visibility = Show(!today);
        CalendarArea.Visibility = Show(today);
        if (today) RenderWorkspaceDay(); else RenderWorkspaceList();
    }

    private void RenderWorkspaceList()
    {
        var view = _workspaceView!;
        var keyword = Search.Text.Trim();
        if (_workspaceFilter?.SelectedIndex == 4)
        {
            var archived = view.Archived ?? [];
            var found = archived.Where(t => t.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToArray();
            TaskCount.Text = $"已归档 · {found.Length}/{archived.Length}";
            LibraryItems.Children.Clear();
            foreach (var item in found)
                LibraryItems.Children.Add(Command(item.Name, () => ShowArchived(view, item), subtle: true));
            ShowArchived(view, found.FirstOrDefault(t => t.Id == _workspaceSelection) ?? found.FirstOrDefault());
            return;
        }
        var planned = view.Today.SelectMany(s => s.Queues ?? []).SelectMany(q => q.Tasks).ToHashSet();
        var matches = view.Tasks.Where(t => _workspaceFilter?.SelectedIndex switch
        {
            1 => planned.Contains(t.Id), 2 => !planned.Contains(t.Id), 3 => t.Children is { Length: > 0 }, _ => true
        }).Where(t => t.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            t.Executable?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true ||
            t.Children?.Any(c => c.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)) == true).ToArray();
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

    private void ShowArchived(HostSnapshot view, Yomori.Contracts.ArchivedTask? item)
    {
        Identity.Children.Clear();
        Overview.Children.Clear();
        LibraryFooter.Children.Clear();
        if (item == null) { Identity.Children.Add(Label("没有匹配的归档任务")); return; }
        _workspaceSelection = item.Id;
        Identity.Children.Add(Label(item.Name, 20, bold: true));
        Overview.Children.Add(Label("已归档 · 所有排期跳过此任务。恢复后保留原有安排，参数和回放需要重新授权。", muted: true));
        LibraryFooter.Children.Add(ActionButton("恢复到任务库", () => _workspaceAction!(view, "restore", item.Id, null), primary: true));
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
        LibraryFooter.Children.Add(ActionButton("归档", () => _workspaceAction!(view, "archive", task.Id, null)));
        LibraryFooter.Children.Add(ActionButton("在工作区编辑", () => _workspaceAction!(view, "edit", task.Id, null), primary: true));
        LibraryFooter.Children.Add(ActionButton("复制到任务库", () => _workspaceAction!(view, "copy", task.Id, null)));
    }

    private static string WorkspaceChannel(HostSnapshot view, string id) => id.Length == 0 ? "本机" :
        view.Profile?.Channels.FirstOrDefault(c => c.Id == id)?.Name ?? id;

    private void AcceptDayDrop(FrameworkElement target, string slot, string channel, int before)
    {
        target.AllowDrop = true;
        target.DragOver += (_, args) =>
        {
            if (_dayDrag?.Slot != slot) return;
            args.AcceptedOperation = DataPackageOperation.Move;
            args.Handled = true;
        };
        target.Drop += (_, args) =>
        {
            if (_dayDrag is not { } source || source.Slot != slot) return;
            args.Handled = true;
            _dayDrag = null;
            int destination = source.Channel == channel && source.Index < before ? before - 1 : before;
            if (source.Channel == channel && source.Index == destination) return;
            _ = RunAsync(() => _editDay!(source.Basis, new("move-entry", Target: slot, Name: source.Id,
                FromChannel: source.Channel, Index: source.Index, Channel: channel, Destination: destination)));
        };
    }

    private void RenderWorkspaceDay()
    {
        var view = _workspaceView!;
        Board.Children.Clear();
        if (view.Today.Length == 0) Board.Children.Add(Label("今天没有安排。可在工作区设置日历规则。"));
        bool editable = view.Active == null && !view.Maintenance && !view.Unresolved.HasValue && view.TodayScope != null;
        var scope = view.TodayScope switch { "daily" => "每日规则", null => "只读", var key when key.StartsWith("week-") => "每周规则", _ => "指定日期规则" };
        if (view.Today.Length > 0)
            Board.Children.Add(Label($"修改范围 · {scope}。拖动步骤到同一时段的另一行前，或拖到通道标题放在末尾。", muted: true));
        var names = view.Tasks.ToDictionary(t => t.Id, t => t.Name);
        foreach (var item in view.Archived ?? []) names[item.Id] = item.Name + "（已归档，跳过）";
        foreach (var slot in view.Today)
        {
            var rows = new StackPanel { Spacing = 10 };
            rows.Children.Add(Label(slot.Time ?? "手动启动", 18, bold: true));
            foreach (var queue in slot.Queues ?? [])
            {
                var steps = Stack(Label(WorkspaceChannel(view, queue.Channel) + (queue.Enabled ? "" : "（队列停用）"), bold: true));
                if (editable) AcceptDayDrop((FrameworkElement)steps.Children[0], slot.Id, queue.Channel, queue.Tasks.Length);
                for (int i = 0; i < queue.Tasks.Length; i++)
                {
                    var id = queue.Tasks[i];
                    var name = id.Length == 0 ? $"{(queue.BeforeConnect?[i] == true ? "连接前" : "")}等待 {queue.Waits?[i]} 秒" : names.GetValueOrDefault(id, "任务已移除");
                    var off = queue.EnabledEntries?[i] == false;
                    var title = Label($"{i + 1}. {name}{(off ? "（停用）" : "")}", muted: off);
                    if (!editable) { steps.Children.Add(title); continue; }
                    int index = i;
                    var drag = Glyph((char)0xE700 + "", 14);
                    drag.CanDrag = true;
                    drag.DragStarting += (_, args) =>
                    {
                        _dayDrag = new(view, slot.Id, queue.Channel, index, id);
                        args.Data.RequestedOperation = DataPackageOperation.Move;
                        args.Data.SetText("Yomori.WorkspaceStep");
                    };
                    drag.DropCompleted += (_, _) => _dayDrag = null;
                    var toggle = ActionButton(off ? "启用步骤" : "停用步骤", () => _editDay!(view,
                        new("toggle-entry", Target: slot.Id, Name: id, Channel: queue.Channel,
                            FromChannel: queue.Channel, Index: index, Enabled: off)), subtle: true);
                    var row = Line(drag, title, toggle);
                    AcceptDayDrop(row, slot.Id, queue.Channel, index);
                    steps.Children.Add(row);
                }
                var run = ActionButton("仅启动此通道", () => _workspaceAction!(view, "start", slot.Id, queue.Channel));
                run.IsEnabled = queue.Enabled && view.Active == null && !view.Maintenance && !view.Unresolved.HasValue;
                rows.Children.Add(Line(null, steps, run));
            }
            Board.Children.Add(Card(rows));
        }
    }
}
