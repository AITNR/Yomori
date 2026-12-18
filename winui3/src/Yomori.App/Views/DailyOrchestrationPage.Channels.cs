using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.ViewModels;
using Yomori.Views.Controls;

namespace Yomori.Views;

public sealed record PlanScriptRow(string Channel, string Id, int Index, int Total, string Name, string? Project,
    string? Path, string Reason, Visibility Actions)
{
    public object Row => this;
    public override string ToString() => Name;
    public string Number => (Index + 1).ToString("00");
    public bool CanMoveUp => Index > 0;
    public bool CanMoveDown => Index + 1 < Total;
    public string UpId => "BoardUp-" + Id;
    public string UpLabel => "上移 " + Name;
    public string DownLabel => "下移 " + Name;
    public string RemoveLabel => "移除 " + Name;
    public Visibility Warning => Reason.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
}

public sealed record PlanChannelRow(string Id, string Name, string Summary, bool Enabled, bool Editable,
    bool CanAdd, bool Expanded, Visibility AddVisibility, List<PlanScriptRow> Scripts)
{
    public string AddId => "BoardAdd-" + (Id.Length == 0 ? "local" : Id);
    public string Icon => Id.Length == 0 ? "\uE770" : "\uE968";
    public string Chevron => Scripts.Count == 0 ? "" : Expanded ? "\uE70D" : "\uE76C";
    public string ExpandLabel => (Scripts.Count == 0 ? "" : Expanded ? "折叠 " : "展开 ") + Name + "，" + Summary;
    public string AddLabel => $"向{Name}添加脚本";
    public string ToggleLabel => $"在编排中启用{Name}";
    public Visibility QueueVisibility => Expanded && Scripts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
}

public sealed partial class DailyOrchestrationPage
{
    private Dictionary<string, TaskConfig> _scripts = new(Ids);
    private readonly Dictionary<string, string> _channels = new(Ids);
    private List<DailyInventoryTask> _inventory = new();
    private (string Channel, string Id)? _focus;

    private void IndexScripts()
    {
        _scripts = VM.DailyScripts().OrderBy(t => t.Order).ToDictionary(t => t.DailyPlanId!, Ids);
        _inventory = _scripts.Values.Select(t => new DailyInventoryTask(t.DailyPlanId!,
            TaskScopePlanner.NormalizeId(t.ChannelId), t.DisplayName, MainViewModel.DailyTaskBlocked(t))).ToList();
    }

    private void BuildChannels()
    {
        IndexScripts();
        _channels.Clear();
        _channels.Add("", "本地执行");
        foreach (var channel in VM.Config.Rdp.Channels)
            _channels.TryAdd(channel.Id, channel.DisplayName);
        var ids = _channels.Keys.Concat(_draft.Channels.Select(c => c.ChannelId)).Distinct(Ids);
        var checks = History ? null : VM.PreviewDailyPlan(_draft);
        _rows.Clear();
        foreach (var id in ids) _rows.Add(ChannelRow(id, checks));
    }

    private PlanChannelRow ChannelRow(string id, DailyPlanResolution? checks)
    {
        var choice = _draft.Find(id);
        var enabled = choice?.Enabled == true;
        var known = _channels.TryGetValue(id, out var name);
        var expanded = !_collapsed.Contains(id);
        var tasks = choice?.TaskIds ?? new List<string>();
        var scripts = new List<PlanScriptRow>();
        foreach (var taskId in tasks)
        {
            _scripts.TryGetValue(taskId, out var task);
            var reason = task == null ? "脚本已移除或不再是脚本任务" :
                !Ids.Equals(id, TaskScopePlanner.NormalizeId(task.ChannelId)) ? "脚本已移至其他通道" :
                History ? null : MainViewModel.DailyTaskBlocked(task);
            scripts.Add(new(id, taskId, scripts.Count, tasks.Count, task?.DisplayName ?? "已移除的脚本",
                task?.ScriptProjectId, task?.ScriptPath, reason ?? "", Show(Editable)));
        }

        var available = DailyBoardEditor.Candidates(_draft, id, _inventory).Count();
        var blocked = checks?.Lines.FirstOrDefault(line => Ids.Equals(id, line.ChannelId) && !line.CanStart)?.Status;
        var summary = !known ? "此通道已删除，无法运行" :
            scripts.Count == 0 ? History ? "未安排脚本" : available > 0 ? $"{available} 个脚本可添加" : "请先在「任务」中添加脚本" :
            expanded ? $"{scripts.Count} 个脚本" : string.Join(" → ", scripts.Select(s => s.Name));
        if (enabled && !History && known)
        {
            if (scripts.Count == 0) summary += "   ·   没有脚本时将跳过";
            else if (blocked != null) summary = blocked.Replace("跳过：", "") + "   ·   " + summary;
        }
        return new(id, name ?? "已移除通道", summary, enabled, Editable && (known || enabled),
            available > 0, expanded, Show(known && Editable), scripts);
    }

    private void RefreshChannel(string id)
    {
        // 只重建改变的行，保留其他通道的滚动位置和键盘焦点。
        var checks = History ? null : VM.PreviewDailyPlan(_draft);
        for (var i = 0; i < _rows.Count; i++)
        {
            var old = _rows[i];
            var next = ChannelRow(old.Id, checks);
            if (Ids.Equals(old.Id, id) || old.Summary != next.Summary) _rows[i] = next;
        }
    }

    private void Edit(string id, Func<DailyChannelChoice, bool> change)
    {
        if (!Editable) return;
        CancelDrag();
        var next = _draft.Copy();
        if (!change(next.GetOrAdd(id)) || next.SameAs(_draft)) return;
        if (_undo.Count == 20) _undo.RemoveAt(0);
        _undo.Add(_draft);
        _draft = next;
        RefreshChannel(id);
        RefreshStrip();
        UpdateFooter();
    }

    private void Undo()
    {
        if (!Editable || _undo.Count == 0) return;
        _draft = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        Render();
    }

    private void OnUndo(object sender, RoutedEventArgs e) => Undo();

    private void OnExpand(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || _draft.Find(id)?.TaskIds.Count is not > 0) return;
        if (!_collapsed.Add(id)) _collapsed.Remove(id);
        RefreshChannel(id);
    }

    private void OnToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { IsLoaded: true, Tag: string id } toggle ||
            toggle.IsOn == (_draft.Find(id)?.Enabled == true)) return;
        if (!Editable || _busy) { toggle.IsOn = _draft.Find(id)?.Enabled == true; return; }
        Edit(id, choice => { choice.Enabled = toggle.IsOn; return true; });
    }

    private async void OnAdd(object sender, RoutedEventArgs e)
    {
        if (!Editable || sender is not Button { Tag: string id } || !_channels.TryGetValue(id, out var channel)) return;
        await WithDialog(async () =>
        {
            IndexScripts();
            var candidates = DailyBoardEditor.Candidates(_draft, id, _inventory).ToList();
            var search = new TextBox { PlaceholderText = "搜索此通道的脚本", CornerRadius = new CornerRadius(9) };
            AutomationProperties.SetAutomationId(search, "BoardCandidateSearch");
            AutomationProperties.SetName(search, "搜索脚本");
            var options = new StackPanel { Spacing = 4 };
            var empty = new TextBlock
            {
                Text = candidates.Count == 0 ? "这个通道没有更多脚本。" : "没有匹配的脚本",
                Margin = new Thickness(8, 18, 8, 18), HorizontalAlignment = HorizontalAlignment.Center,
            };
            var body = new StackPanel { Spacing = 12, Width = Math.Min(408, Math.Max(240, XamlRoot.Size.Width - 120)) };
            body.Children.Add(new TextBlock { Text = Target + "   ·   " + channel, TextWrapping = TextWrapping.Wrap });
            body.Children.Add(search);
            body.Children.Add(new ScrollViewer
            {
                Content = options, MaxHeight = Math.Clamp(XamlRoot.Size.Height - 342, 100, 340),
                HorizontalScrollMode = ScrollMode.Disabled,
            });
            var dialog = Dialog("添加脚本", body, "添加");
            dialog.IsPrimaryButtonEnabled = false;
            var boxes = new Dictionary<string, CheckBox>(Ids);
            foreach (var item in candidates)
            {
                var task = _scripts[item.Id];
                var line = new Grid { ColumnSpacing = 10 };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                line.Children.Add(new ScriptProjectIcon
                {
                    Width = 32, Height = 32, TaskName = item.Name, ProjectId = task.ScriptProjectId, ScriptPath = task.ScriptPath,
                });
                var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                labels.Children.Add(new TextBlock { Text = item.Name, TextTrimming = TextTrimming.CharacterEllipsis });
                if (item.Blocked != null) labels.Children.Add(new TextBlock { Text = item.Blocked, FontSize = 12, Opacity = 0.78 });
                Grid.SetColumn(labels, 1);
                line.Children.Add(labels);
                var box = new CheckBox
                {
                    Content = line, Padding = new Thickness(8, 7, 10, 7), HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(10),
                    Background = (Brush)Application.Current.Resources["YomoriTaskCardGlassBrush"],
                };
                AutomationProperties.SetAutomationId(box, "BoardCandidate-" + item.Id);
                AutomationProperties.SetName(box, item.Name);
                ToolTipService.SetToolTip(box, item.Name);
                boxes.Add(item.Id, box);
                options.Children.Add(box);
                void UpdateCount(object sender, RoutedEventArgs args)
                {
                    var count = boxes.Values.Count(b => b.IsChecked == true);
                    dialog.PrimaryButtonText = count == 0 ? "添加" : $"添加 {count} 项";
                    dialog.IsPrimaryButtonEnabled = count > 0;
                }
                box.Checked += UpdateCount;
                box.Unchecked += UpdateCount;
            }
            options.Children.Add(empty);
            empty.Visibility = Show(candidates.Count == 0);
            search.TextChanged += (_, _) =>
            {
                foreach (var item in candidates) boxes[item.Id].Visibility = Show(DailyBoardEditor.Matches(item.Name, search.Text));
                empty.Visibility = Show(boxes.Values.All(b => b.Visibility == Visibility.Collapsed));
            };
            dialog.Opened += (_, _) => search.Focus(FocusState.Programmatic);
            if (await DialogHelper.ShowAsync(dialog) != ContentDialogResult.Primary || !IsLoaded || !Editable) return;

            IndexScripts();
            var allowed = DailyBoardEditor.Candidates(_draft, id, _inventory).Select(t => t.Id).ToHashSet(Ids);
            var chosen = candidates.Where(t => boxes[t.Id].IsChecked == true).Select(t => t.Id).ToList();
            if (chosen.Any(task => !allowed.Contains(task)) ||
                id.Length != 0 && !VM.Config.Rdp.Channels.Any(c => Ids.Equals(id, c.Id)))
            {
                Inform("候选脚本已变化", "没有添加任何脚本，请重新读取后再选择。");
                return;
            }
            _collapsed.Remove(id);
            Edit(id, choice =>
            {
                if (_draft.Find(id) == null) choice.Enabled = true;
                return DailyBoardEditor.Append(choice.TaskIds, chosen) > 0;
            });
        });
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PlanScriptRow row })
            Edit(row.Channel, choice => choice.TaskIds.RemoveAll(t => Ids.Equals(t, row.Id)) > 0);
    }

    private void OnMoveUp(object sender, RoutedEventArgs e) => Move((FrameworkElement)sender, -1);
    private void OnMoveDown(object sender, RoutedEventArgs e) => Move((FrameworkElement)sender, 1);

    private void OnRowKey(object sender, KeyRoutedEventArgs e)
    {
        if (!Pressed(VirtualKey.Menu) || e.Key is not (VirtualKey.Up or VirtualKey.Down)) return;
        e.Handled = true;
        Move((FrameworkElement)sender, e.Key == VirtualKey.Up ? -1 : 1);
    }

    private void Move(FrameworkElement element, int offset)
    {
        if (element.Tag is not PlanScriptRow row || !Editable) return;
        Edit(row.Channel, choice =>
        {
            var index = choice.TaskIds.FindIndex(id => Ids.Equals(id, row.Id));
            if (!DailyBoardEditor.TryMove(choice.TaskIds, index, offset)) return false;
            _focus = (row.Channel, row.Id);
            return true;
        });
    }

    private void OnUpLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PlanScriptRow row } up ||
            _focus is not { } focus || !Ids.Equals(row.Channel, focus.Channel) || !Ids.Equals(row.Id, focus.Id)) return;
        _focus = null;
        if (up.IsEnabled) up.Focus(FocusState.Keyboard);
        else if (up.Parent is StackPanel actions && actions.Children[1] is Button down) down.Focus(FocusState.Keyboard);
    }

    // 提权窗口内使用指针捕获。拖动时只画落点，松手时才提交同一通道内的完整排列。
    private Border? _grip;
    private uint _pointer;
    private Grid? _drop;
    private Brush? _previousBorder;
    private Thickness _previousThickness;

    private void OnGripPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!Editable || _busy || _grip != null || sender is not Border { Tag: PlanScriptRow row } grip ||
            row.Total < 2 || !e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed || !grip.CapturePointer(e.Pointer)) return;
        _pointer = e.Pointer.PointerId;
        _grip = grip;
        grip.Opacity = 0.5;
        e.Handled = true;
    }

    private void OnGripMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, _grip) || e.Pointer.PointerId != _pointer || _grip?.Tag is not PlanScriptRow row) return;
        var point = e.GetCurrentPoint(null).Position;
        var target = VisualTreeHelper.FindElementsInHostCoordinates(point, ChannelCards)
            .OfType<Grid>().FirstOrDefault(g => g.Tag is PlanScriptRow to && Ids.Equals(to.Channel, row.Channel) &&
                to.Index != row.Index);
        if (_drop == target) return;
        ClearDrop();
        if (target?.Tag is not PlanScriptRow other) return;
        _drop = target;
        _previousBorder = target.BorderBrush;
        _previousThickness = target.BorderThickness;
        target.BorderBrush = (Brush)Application.Current.Resources["YomoriUiAccentBrush"];
        target.BorderThickness = other.Index < row.Index ? new Thickness(0, 2, 0, 0) : new Thickness(0, 0, 0, 2);
    }

    private void OnGripReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, _grip) || e.Pointer.PointerId != _pointer) return;
        OnGripMoved(sender, e);
        var from = _grip?.Tag as PlanScriptRow;
        var to = _drop?.Tag as PlanScriptRow;
        CancelDrag();
        if (from == null || to == null || !Ids.Equals(from.Channel, to.Channel)) return;
        Edit(from.Channel, choice =>
        {
            var proposed = choice.TaskIds.ToList();
            if (proposed.Count != from.Total || !Ids.Equals(proposed[from.Index], from.Id) ||
                !Ids.Equals(proposed[to.Index], to.Id)) return false;
            proposed.RemoveAt(from.Index);
            proposed.Insert(to.Index, from.Id);
            return DailyBoardEditor.TryReorder(choice.TaskIds, proposed);
        });
    }

    private void ClearDrop()
    {
        if (_drop == null) return;
        _drop.BorderBrush = _previousBorder;
        _drop.BorderThickness = _previousThickness;
        _drop = null;
    }

    private void OnGripLost(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _grip) && e.Pointer.PointerId == _pointer) CancelDrag();
    }

    private void CancelDrag()
    {
        ClearDrop();
        var grip = _grip;
        _grip = null;
        if (grip == null) return;
        grip.Opacity = 1;
        grip.ReleasePointerCaptures();
    }
}
