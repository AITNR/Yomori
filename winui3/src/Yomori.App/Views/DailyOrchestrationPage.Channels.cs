using System;
using System.Collections.Generic;
using System.Globalization;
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

public sealed record PlanScriptRow(string Channel, string Id, int EntryIndex, int Total, string Name, string? Project,
    string? Path, string Reason, Visibility Actions, bool IsWait = false, bool Disabled = false)
{
    public object Row => this;
    public override string ToString() => Name;
    public string Number => (EntryIndex + 1).ToString("00");
    public bool CanMoveUp => EntryIndex > 0;
    public bool CanMoveDown => EntryIndex + 1 < Total;
    public string UpId => "BoardUp-" + (Channel.Length == 0 ? "local" : Channel) + "-" + EntryIndex + "-" + Id;
    public string UpLabel => "上移 " + Name;
    public string DownLabel => "下移 " + Name;
    public string RemoveLabel => (IsWait ? "移除等待 " : "移除 ") + Name;
    public string EditLabel => (IsWait ? "编辑等待 " : "编辑 ") + Name;
    public Visibility Warning => Reason.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ScriptIconVisibility => IsWait ? Visibility.Collapsed : Visibility.Visible;
    public Visibility WaitIconVisibility => IsWait ? Visibility.Visible : Visibility.Collapsed;
    public double RowOpacity => Disabled ? 0.55 : 1.0;
}

public sealed record PlanChannelRow(string Id, string Name, string Summary, bool Enabled, bool Editable,
    bool CanAdd, bool Expanded, Visibility AddVisibility, List<PlanScriptRow> Scripts, bool CanConfigure = false,
    bool HasQueue = false)
{
    public string AddId => "BoardAdd-" + (Id.Length == 0 ? "local" : Id);
    public string Icon => Id.Length == 0 ? "\uE770" : "\uE968";
    public string Chevron => Scripts.Count == 0 ? "" : Expanded ? "\uE70D" : "\uE76C";
    public string ExpandLabel => (Scripts.Count == 0 ? "" : Expanded ? "折叠 " : "展开 ") + Name + "，" + Summary;
    public string AddLabel => $"向{Name}添加脚本";
    public string ToggleLabel => $"在编排中启用{Name}";
    public string WaitLabel => $"向{Name}插入等待步骤";
    public string FinishLabel => $"设置{Name}收尾";
    public Visibility WaitVisibility => CanConfigure ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FinishVisibility => CanConfigure && HasQueue ? Visibility.Visible : Visibility.Collapsed;
    public Visibility QueueVisibility => Expanded && Scripts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
}

public sealed partial class DailyOrchestrationPage
{
    private Dictionary<string, TaskConfig> _scripts = new(Ids);
    private Dictionary<string, TaskDefinition> _definitions = new(Ids);
    private readonly Dictionary<string, string> _channels = new(Ids);
    private (string Channel, int Index)? _focus;

    private string ChannelName(string id)
    {
        var key = TaskScopePlanner.NormalizeId(id);
        if (key.Length == 0) return "本地执行";
        return _channels.TryGetValue(key, out var name) ? name : "已移除通道";
    }

    private void IndexScripts()
    {
        _scripts = new Dictionary<string, TaskConfig>(Ids);
        _definitions = new Dictionary<string, TaskDefinition>(Ids);
        foreach (var definition in _document.Library ?? new List<TaskDefinition>())
        {
            if (definition is null || definition.Task is null || string.IsNullOrWhiteSpace(definition.Id)) continue;
            var id = definition.Id.Trim();
            if (_definitions.ContainsKey(id)) continue;
            _definitions[id] = definition;
            _scripts[id] = definition.Task;
        }
    }

    private static string DisplayName(TaskDefinition definition)
    {
        if (!string.IsNullOrWhiteSpace(definition.Task?.Name)) return definition.Task.Name.Trim();
        return string.IsNullOrWhiteSpace(definition.Id) ? "未命名任务" : definition.Id.Trim();
    }

    private static CalendarQueue? FindQueue(CalendarSlot? slot, string channelId) =>
        slot?.Queues?.FirstOrDefault(queue => queue is not null &&
            Ids.Equals(TaskScopePlanner.NormalizeId(queue.ChannelId), channelId));

    private List<TaskDefinition> CandidateDefinitions(string channelId)
    {
        var queue = FindQueue(SelectedSlot(), channelId);
        var used = new HashSet<string>((queue?.Entries ?? new())
            .Where(entry => entry is not null && !string.IsNullOrWhiteSpace(entry.TaskId))
            .Select(entry => entry.TaskId.Trim()), Ids);
        return (_document.Library ?? new List<TaskDefinition>())
            .Where(definition => definition is not null && definition.Task is not null &&
                !string.IsNullOrWhiteSpace(definition.Id))
            .Where(definition => !definition.Archived && !definition.Task!.IsFinishTask)
            .Where(definition => !used.Contains(definition.Id.Trim()))
            .GroupBy(definition => definition.Id.Trim(), Ids).Where(group => group.Count() == 1)
            .Select(group => group.First()).ToList();
    }

    private string? TaskReason(string taskId, CalendarEntry entry, string channelId, TaskConfig? task, bool queueEnabled)
    {
        if (task is null || !_definitions.TryGetValue(taskId, out var definition) || definition.Task is null)
            return "脚本已移除或配置缺失";
        if (definition.Archived) return "脚本已归档";
        var reasons = new List<string>();
        if (!queueEnabled) reasons.Add("通道队列已停用");
        if (!entry.Enabled) reasons.Add("已停用，本次执行将跳过");
        if (!History)
        {
            var blocked = VM.CalendarTaskBlockedReason(_document, taskId, channelId, task);
            if (!string.IsNullOrWhiteSpace(blocked)) reasons.Add(blocked);
        }
        return reasons.Count == 0 ? null : string.Join("；", reasons);
    }

    private static bool EntryMatches(CalendarEntry entry, PlanScriptRow row) =>
        row.IsWait
            ? string.IsNullOrWhiteSpace(entry.TaskId)
            : Ids.Equals((entry.TaskId ?? string.Empty).Trim(), row.Id);

    private static bool IsBeforeConnectWait(CalendarEntry entry) =>
        string.IsNullOrWhiteSpace(entry.TaskId) && WaitTimings.IsBeforeConnect(entry.WaitTiming);

    private static bool IsFirstEnabledEntry(IReadOnlyList<CalendarEntry> entries, int index)
    {
        if (index < 0 || index > entries.Count) return false;
        for (var i = 0; i < entries.Count; i++)
        {
            if (i == index) return true;
            var entry = entries[i];
            if (entry is not null && entry.Enabled) return false;
        }
        return index == entries.Count;
    }

    private static int InvalidBeforeConnectWaitCount(IEnumerable<CalendarEntry> entries)
    {
        var invalid = 0;
        var firstEnabledSeen = false;
        foreach (var entry in entries)
        {
            if (entry is null || !entry.Enabled) continue;
            if (!firstEnabledSeen)
            {
                firstEnabledSeen = true;
                if (IsBeforeConnectWait(entry) && Math.Clamp(entry.WaitSeconds, 0, 3600) <= 0) invalid++;
                continue;
            }
            if (IsBeforeConnectWait(entry)) invalid++;
        }
        return invalid;
    }

    private void BuildChannels()
    {
        IndexScripts();
        _channels.Clear();
        _channels.Add("", "本地执行");
        foreach (var channel in VM.Config.Rdp.Channels)
            if (channel is not null && !string.IsNullOrWhiteSpace(channel.Id))
                _channels.TryAdd(channel.Id.Trim(), channel.DisplayName);
        var slot = SelectedSlot();
        var ids = _channels.Keys.Concat((slot?.Queues ?? new())
                .Where(queue => queue is not null)
                .Select(queue => TaskScopePlanner.NormalizeId(queue.ChannelId)))
            .Distinct(Ids);
        var checks = History || slot is null ? null : VM.PreviewCalendarSlotDetail(_document, slot);
        _rows.Clear();
        foreach (var id in ids) _rows.Add(ChannelRow(id, slot, checks));
    }

    private PlanChannelRow ChannelRow(string id, CalendarSlot? slot, CalendarSlotPreview? checks)
    {
        var queue = FindQueue(slot, id);
        var enabled = queue?.Enabled == true;
        var known = _channels.TryGetValue(id, out var name);
        var expanded = !_collapsed.Contains(id);
        var entries = (queue?.Entries ?? new()).Where(entry => entry is not null).ToList();
        var scripts = new List<PlanScriptRow>();
        for (var n = 0; n < entries.Count; n++)
        {
            var entry = entries[n];
            var disabled = !entry.Enabled || !enabled;
            if (string.IsNullOrWhiteSpace(entry.TaskId))
            {
                var seconds = Math.Clamp(entry.WaitSeconds, 0, 3600);
                var timing = WaitTimings.Label(entry.WaitTiming);
                var waitName = $"等待 {seconds} 秒";
                var reason = timing + (enabled ? string.Empty : "；通道队列已停用") +
                    (entry.Enabled ? string.Empty : "；已停用，本次执行将跳过");
                if (enabled && entry.Enabled && WaitTimings.IsBeforeConnect(entry.WaitTiming))
                {
                    if (seconds <= 0) reason += "；连接前等待时长为 0，不会按连接前生效";
                    else if (!IsFirstEnabledEntry(entries, n))
                        reason += "；连接前等待不在启用首项，本次会按队列内等待";
                }
                scripts.Add(new PlanScriptRow(id, "wait:" + n.ToString(CultureInfo.InvariantCulture), n, entries.Count,
                    waitName, null, null, reason, Show(Editable), IsWait: true, Disabled: disabled));
                continue;
            }
            var taskId = entry.TaskId.Trim();
            _scripts.TryGetValue(taskId, out var task);
            _definitions.TryGetValue(taskId, out var definition);
            var scriptName = definition is not null ? DisplayName(definition) : "已移除的脚本";
            var itemReason = TaskReason(taskId, entry, id, task, enabled) ?? string.Empty;
            scripts.Add(new PlanScriptRow(id, taskId, n, entries.Count, scriptName,
                task?.ScriptProjectId, task?.ScriptPath, itemReason, Show(Editable),
                IsWait: false, Disabled: disabled));
        }

        var available = CandidateDefinitions(id).Count;
        string? blocked = null;
        if (checks is not null && checks.Blocked.TryGetValue(id, out var blockedText)) blocked = blockedText;
        var activeRows = scripts.Count(row => !row.Disabled);
        var suspendedRows = scripts.Count - activeRows;
        var rowCount = suspendedRows > 0 ? $"{activeRows} 项 · {suspendedRows} 停用" : $"{activeRows} 项";
        var summary = !known ? "此通道已删除，无法运行" :
            scripts.Count == 0 ? History ? "未安排脚本" : available > 0 ? $"{available} 个脚本可添加" : "请先在「任务设置」中添加脚本" :
            expanded ? rowCount : string.Join(" → ", scripts.Select(s => s.Name)) +
                (suspendedRows > 0 ? $"（{suspendedRows} 停用）" : string.Empty);
        if (enabled && !History && known)
        {
            if (scripts.Count == 0) summary += "   ·   没有脚本时将跳过";
            else if (blocked != null) summary = blocked + "   ·   " + summary;
        }
        return new PlanChannelRow(id, name ?? "已移除通道", summary, enabled, Editable && (known || enabled),
            available > 0, expanded, Show(known && Editable), scripts, known && Editable, queue is not null);
    }

    private void RefreshChannel(string id)
    {
        // 只重建改变的行，保留其他通道的滚动位置和键盘焦点。
        var slot = SelectedSlot();
        var checks = History || slot is null ? null : VM.PreviewCalendarSlotDetail(_document, slot);
        for (var i = 0; i < _rows.Count; i++)
        {
            var old = _rows[i];
            var next = ChannelRow(old.Id, slot, checks);
            if (Ids.Equals(old.Id, id) || old.Summary != next.Summary || old.Scripts.Count != next.Scripts.Count)
                _rows[i] = next;
        }
    }

    private bool Edit(string id, Func<CalendarQueue, bool> change, bool createQueue)
    {
        if (!Editable || _editor is null) return false;
        CancelDrag();
        var changed = false;
        var createdQueue = false;
        ApplySelectedSlot(slot =>
        {
            var queue = FindQueue(slot, id);
            if (queue is null)
            {
                if (!createQueue) return;
                queue = new CalendarQueue
                {
                    ChannelId = id,
                    Enabled = true,
                    Finish = SessionFinishModes.Keep,
                };
                slot.Queues.Add(queue);
                createdQueue = true;
            }
            changed = change(queue) || createdQueue;
        }, createIfMissing: createQueue, render: false);
        return changed;
    }

    private void Undo()
    {
        if (!Editable || _editor is null || !_editor.CanUndo) return;
        var key = _editor.Undo();
        _document = _editor.Document;
        if (!string.IsNullOrEmpty(key))
        {
            if (key == "daily") _scope = PlanScope.Daily;
            else if (key.Length == 2 && (key[0] == 'w' || key[0] == 'W') && key[1] >= '0' && key[1] <= '6')
            {
                _scope = PlanScope.Weekly;
                var weekday = DailyCalendar.Weekday(Today);
                _day = Today.AddDays(key[1] - '0' - weekday);
            }
            else if (DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                         DateTimeStyles.None, out var parsed))
            {
                _scope = PlanScope.Date;
                _day = parsed;
            }
        }
        ClampSlotIndex();
        Notice.IsOpen = false;
        Render();
    }

    private void OnUndo(object sender, RoutedEventArgs e) => Undo();

    private void OnExpand(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || FindQueue(SelectedSlot(), id)?.Entries.Count is not > 0) return;
        if (!_collapsed.Add(id)) _collapsed.Remove(id);
        RefreshChannel(id);
    }

    private void OnToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { IsLoaded: true, Tag: string id } toggle) return;
        var current = FindQueue(SelectedSlot(), id)?.Enabled == true;
        if (toggle.IsOn == current) return;
        if (!Editable || _busy)
        {
            toggle.IsOn = current;
            return;
        }
        var next = toggle.IsOn;
        var changed = Edit(id, queue =>
        {
            if (queue.Enabled == next) return false;
            queue.Enabled = next;
            return true;
        }, createQueue: next);
        if (!changed)
        {
            toggle.IsOn = current;
            return;
        }
        Notice.IsOpen = false;
        RefreshChannel(id);
        RefreshStrip();
        UpdateFooter();
        UpdateImportNotice();
    }

    private async void OnAdd(object sender, RoutedEventArgs e)
    {
        if (!Editable || sender is not Button { Tag: string id } || !_channels.TryGetValue(id, out var channel)) return;
        await WithDialog(async () =>
        {
            IndexScripts();
            var candidates = CandidateDefinitions(id);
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
            foreach (var definition in candidates)
            {
                var taskId = definition.Id.Trim();
                var task = definition.Task!;
                var name = DisplayName(definition);
                var blocked = VM.CalendarTaskBlockedReason(_document, taskId, id, task);
                var line = new Grid { ColumnSpacing = 10 };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                line.Children.Add(new ScriptProjectIcon
                {
                    Width = 32, Height = 32, TaskName = name, ProjectId = task.ScriptProjectId, ScriptPath = task.ScriptPath,
                });
                var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                labels.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis });
                if (blocked != null) labels.Children.Add(new TextBlock { Text = blocked, FontSize = 12, Opacity = 0.78 });
                Grid.SetColumn(labels, 1);
                line.Children.Add(labels);
                var box = new CheckBox
                {
                    Content = line, Padding = new Thickness(8, 7, 10, 7), HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(10),
                    Background = (Brush)Application.Current.Resources["YomoriTaskCardGlassBrush"],
                };
                AutomationProperties.SetAutomationId(box, "BoardCandidate-" + taskId);
                AutomationProperties.SetName(box, name);
                ToolTipService.SetToolTip(box, name);
                boxes.Add(taskId, box);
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
                foreach (var definition in candidates)
                    boxes[definition.Id.Trim()].Visibility = Show(DailyBoardEditor.Matches(DisplayName(definition), search.Text));
                empty.Visibility = Show(boxes.Values.All(b => b.Visibility == Visibility.Collapsed));
            };
            dialog.Opened += (_, _) => search.Focus(FocusState.Programmatic);
            if (await DialogHelper.ShowAsync(dialog) != ContentDialogResult.Primary || !IsLoaded || !Editable) return;

            IndexScripts();
            var allowed = CandidateDefinitions(id).Select(definition => definition.Id.Trim()).ToHashSet(Ids);
            var chosen = candidates.Select(definition => definition.Id.Trim())
                .Where(taskId => boxes.TryGetValue(taskId, out var box) && box.IsChecked == true).ToList();
            if (chosen.Any(task => !allowed.Contains(task)) ||
                id.Length != 0 && !VM.Config.Rdp.Channels.Any(c => Ids.Equals(id, c.Id)))
            {
                Inform("候选脚本已变化", "没有添加任何脚本，请重新读取后再选择。");
                return;
            }
            _collapsed.Remove(id);
            var changed = Edit(id, queue =>
            {
                var used = new HashSet<string>((queue.Entries ?? new())
                    .Where(entry => entry is not null && !string.IsNullOrWhiteSpace(entry.TaskId))
                    .Select(entry => entry.TaskId.Trim()), Ids);
                var added = 0;
                foreach (var taskId in chosen)
                {
                    if (!used.Add(taskId)) continue;
                    queue.Entries.Add(new CalendarEntry
                    {
                        TaskId = taskId,
                        Enabled = true,
                        WaitSeconds = 30,
                        WaitTiming = WaitTimings.AfterConnect,
                    });
                    added++;
                }
                return added > 0;
            }, createQueue: true);
            if (!changed)
            {
                Inform("没有添加脚本", "候选脚本已变化，请重新读取后再选择。");
                return;
            }
            Notice.IsOpen = false;
            RefreshChannel(id);
            RefreshStrip();
            UpdateFooter();
            UpdateImportNotice();
        });
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PlanScriptRow row }) return;
        var changed = Edit(row.Channel, queue =>
        {
            if (row.EntryIndex < 0 || row.EntryIndex >= queue.Entries.Count) return false;
            var entry = queue.Entries[row.EntryIndex];
            if (!EntryMatches(entry, row)) return false;
            queue.Entries.RemoveAt(row.EntryIndex);
            return true;
        }, createQueue: false);
        if (!changed) return;
        Notice.IsOpen = false;
        RefreshChannel(row.Channel);
        RefreshStrip();
        UpdateFooter();
        UpdateImportNotice();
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
        var destination = row.EntryIndex + offset;
        var rejected = false;
        var changed = Edit(row.Channel, queue =>
        {
            var entries = queue.Entries;
            if (row.EntryIndex < 0 || row.EntryIndex >= entries.Count ||
                destination < 0 || destination >= entries.Count) return false;
            var proposed = entries.ToList();
            var entry = proposed[row.EntryIndex];
            if (!EntryMatches(entry, row)) return false;
            proposed.RemoveAt(row.EntryIndex);
            proposed.Insert(destination, entry);
            if (InvalidBeforeConnectWaitCount(proposed) > InvalidBeforeConnectWaitCount(entries))
            {
                rejected = true;
                return false;
            }
            entries.Clear();
            entries.AddRange(proposed);
            _focus = (row.Channel, destination);
            return true;
        }, createQueue: false);
        if (rejected)
        {
            Inform("连接前等待位置受限", "连接前等待只能位于启用队列的首项；请先将它改为连接后，再调整位置。");
            return;
        }
        if (!changed) return;
        Notice.IsOpen = false;
        RefreshChannel(row.Channel);
        RefreshStrip();
        UpdateFooter();
        UpdateImportNotice();
    }

    private void OnUpLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PlanScriptRow row } up ||
            _focus is not { } focus || !Ids.Equals(row.Channel, focus.Channel) ||
            row.EntryIndex != focus.Index) return;
        _focus = null;
        if (up.IsEnabled) up.Focus(FocusState.Keyboard);
        else if (up.Parent is StackPanel actions && actions.Children.Count > 1 && actions.Children[1] is Button down)
            down.Focus(FocusState.Keyboard);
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
                to.EntryIndex != row.EntryIndex);
        if (_drop == target) return;
        ClearDrop();
        if (target?.Tag is not PlanScriptRow other) return;
        _drop = target;
        _previousBorder = target.BorderBrush;
        _previousThickness = target.BorderThickness;
        target.BorderBrush = (Brush)Application.Current.Resources["YomoriUiAccentBrush"];
        target.BorderThickness = other.EntryIndex < row.EntryIndex ? new Thickness(0, 2, 0, 0) : new Thickness(0, 0, 0, 2);
    }

    private void OnGripReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, _grip) || e.Pointer.PointerId != _pointer) return;
        OnGripMoved(sender, e);
        var from = _grip?.Tag as PlanScriptRow;
        var to = _drop?.Tag as PlanScriptRow;
        CancelDrag();
        if (from == null || to == null || !Ids.Equals(from.Channel, to.Channel)) return;
        var rejected = false;
        var changed = Edit(from.Channel, queue =>
        {
            var entries = queue.Entries;
            if (from.EntryIndex < 0 || from.EntryIndex >= entries.Count ||
                to.EntryIndex < 0 || to.EntryIndex >= entries.Count) return false;
            var proposed = entries.ToList();
            var entry = proposed[from.EntryIndex];
            if (!EntryMatches(entry, from)) return false;
            proposed.RemoveAt(from.EntryIndex);
            proposed.Insert(Math.Clamp(to.EntryIndex, 0, proposed.Count), entry);
            if (InvalidBeforeConnectWaitCount(proposed) > InvalidBeforeConnectWaitCount(entries))
            {
                rejected = true;
                return false;
            }
            entries.Clear();
            entries.AddRange(proposed);
            _focus = (from.Channel, to.EntryIndex);
            return true;
        }, createQueue: false);
        if (rejected)
        {
            Inform("连接前等待位置受限", "连接前等待只能位于启用队列的首项；请先将它改为连接后，再调整位置。");
            return;
        }
        if (!changed) return;
        Notice.IsOpen = false;
        RefreshChannel(from.Channel);
        RefreshStrip();
        UpdateFooter();
        UpdateImportNotice();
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
