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
using Yomori.Services;
using static Yomori.Models.CalendarEntryRules;
using Yomori.Views.Controls;

namespace Yomori.Views;

public sealed record PlanScriptRow(string Channel, string Id, int EntryIndex, int Total, string Name, string? Project,
    string? Path, string Reason, Visibility Actions, string Rule, string Slot, bool EntryEnabled, bool CanToggle,
    string ChannelName, bool CanEditName, int WaitSeconds, string WaitTiming, bool IsWait = false, bool Disabled = false)
{
    public object Row => this;
    public override string ToString() => Name;
    public string Number => (EntryIndex + 1).ToString("00");
    public string ToggleId => $"BoardEntry-{Rule}-{Slot}-{(Channel.Length == 0 ? "local" : Channel)}-{EntryIndex}";
    public string ToggleLabel => $"{ChannelName}第 {EntryIndex + 1} 项 {Name}，参与本时段执行";
    public string RemoveLabel => (IsWait ? "移除等待 " : "移除 ") + Name;
    public string EditLabel => IsWait ? $"修改{Name}的时长和时机" : $"设置{Name}在此通道的环境覆盖（影响其他日期）";
    public Visibility Warning => Reason.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ScriptIconVisibility => IsWait ? Visibility.Collapsed : Visibility.Visible;
    public Visibility WaitIconVisibility => IsWait ? Visibility.Visible : Visibility.Collapsed;
    public double RowOpacity => Disabled ? 0.55 : 1.0;
}

public sealed class PlanChannelRow : ObservableObject
{
    public PlanChannelRow(string id, string name, string expandedSummary, string collapsedSummary, bool enabled,
        bool editable, bool canAdd, bool expanded, Visibility addVisibility, List<PlanScriptRow> scripts,
        bool canConfigure, bool hasQueue)
    {
        Id = id; Name = name; _expandedSummary = expandedSummary; _collapsedSummary = collapsedSummary;
        Enabled = enabled; Editable = editable; CanAdd = canAdd; Expanded = expanded; AddVisibility = addVisibility;
        Scripts = scripts; CanConfigure = canConfigure; HasQueue = hasQueue;
    }

    private readonly string _expandedSummary, _collapsedSummary;
    public string Id { get; }
    public string Name { get; }
    public string Summary => Expanded ? _expandedSummary : _collapsedSummary;
    public bool Enabled { get; }
    public bool Editable { get; }
    public bool CanAdd { get; }
    public bool CanOpenPicker => CanConfigure;
    public bool Expanded { get; private set; }
    public Visibility AddVisibility { get; }
    public List<PlanScriptRow> Scripts { get; }
    public bool CanConfigure { get; }
    public bool HasQueue { get; }
    public object Row => this;

    internal void SetExpanded(bool expanded)
    {
        if (Expanded == expanded) return;
        Expanded = expanded;
        OnPropertyChanged(nameof(Expanded));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(Chevron));
        OnPropertyChanged(nameof(ExpandLabel));
    }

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
    private (string Channel, int Index, string Control)? _focus;
    private bool _restoringEntryToggle;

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
        if (!queueEnabled) reasons.Add("通道已关闭，保留各项设置");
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
            ? string.IsNullOrWhiteSpace(entry.TaskId) && entry.WaitSeconds == row.WaitSeconds &&
              string.Equals(entry.WaitTiming, row.WaitTiming, StringComparison.Ordinal)
            : Ids.Equals((entry.TaskId ?? string.Empty).Trim(), row.Id);

    private bool IsCurrentEntry(PlanScriptRow row) =>
        RuleKey == row.Rule && SelectedSlot() is { } slot && slot.Id == row.Slot &&
        _rows.Any(channel => Ids.Equals(channel.Id, row.Channel) && LiveRow(channel, row)) &&
        FindQueue(slot, row.Channel)?.Entries?.ElementAtOrDefault(row.EntryIndex) is { } entry &&
        EntryMatches(entry, row) && entry.Enabled == row.EntryEnabled;

    private void BuildChannels()
    {
        IndexScripts();
        _channels.Clear();
        _channels.Add("", "本地执行");
        foreach (var channel in VM.CaptureCalendarPageChannels())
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
                var reason = timing + (enabled ? string.Empty : "；通道已关闭，保留各项设置") +
                    (entry.Enabled ? string.Empty : "；已停用，本次执行将跳过");
                if (enabled && entry.Enabled && WaitTimings.IsBeforeConnect(entry.WaitTiming))
                {
                    if (seconds <= 0) reason += "；连接前等待时长为 0，不会按连接前生效";
                    else if (!IsFirstEnabledEntry(entries, n))
                        reason += "；连接前等待不在启用首项，本次会按队列内等待";
                }
                scripts.Add(new PlanScriptRow(id, "wait:" + n.ToString(CultureInfo.InvariantCulture), n, entries.Count,
                    waitName, null, null, reason, Show(Editable), RuleKey, slot!.Id, entry.Enabled,
                    Editable && known, ChannelName(id), Editable && known, entry.WaitSeconds, entry.WaitTiming, IsWait: true, Disabled: disabled));
                continue;
            }
            var taskId = entry.TaskId.Trim();
            _scripts.TryGetValue(taskId, out var task);
            _definitions.TryGetValue(taskId, out var definition);
            var scriptName = definition is not null ? DisplayName(definition) : "已移除的脚本";
            var itemReason = TaskReason(taskId, entry, id, task, enabled) ?? string.Empty;
            scripts.Add(new PlanScriptRow(id, taskId, n, entries.Count, scriptName,
                task?.ScriptProjectId, task?.ScriptPath, itemReason, Show(Editable), RuleKey, slot!.Id, entry.Enabled,
                Editable && known, ChannelName(id), Editable && known && task is not null,
                entry.WaitSeconds, entry.WaitTiming, IsWait: false, Disabled: disabled));
        }

        var available = CandidateDefinitions(id).Count;
        string? blocked = null;
        if (checks is not null && checks.Blocked.TryGetValue(id, out var blockedText)) blocked = blockedText;
        var activeRows = scripts.Count(row => !row.Disabled);
        var suspendedRows = scripts.Count - activeRows;
        var rowCount = suspendedRows > 0 ? $"{activeRows} 项 · {suspendedRows} 停用" : $"{activeRows} 项";
        string Summary(bool isExpanded)
        {
            var summary = !known ? "此通道已删除，无法运行" :
                scripts.Count == 0 ? History ? "未安排脚本" : available > 0 ? $"{available} 个脚本可添加" : "可在「添加脚本」中手动新建" :
                isExpanded ? rowCount : string.Join(" → ", scripts.Select(s => s.Name)) +
                    (suspendedRows > 0 ? $"（{suspendedRows} 停用）" : string.Empty);
            if (enabled && !History && known)
            {
                if (scripts.Count > 0 && activeRows == 0) summary = "全部停用，本时段跳过 · " + summary;
                else if (scripts.Count == 0) summary += "   ·   没有脚本时将跳过";
                else if (blocked != null) summary = blocked + "   ·   " + summary;
            }
            return summary;
        }
        return new PlanChannelRow(id, name ?? "已移除通道", Summary(true), Summary(false),
            enabled, Editable && (known || enabled), available > 0, expanded, Show(known && Editable),
            scripts, known && Editable, queue is not null);
    }

    private void RefreshChannel(string id)
    {
        CancelDrag();
        // 只重建改变的行，保留其他通道的滚动位置和键盘焦点。
        var slot = SelectedSlot();
        var checks = History || slot is null ? null : VM.PreviewCalendarSlotDetail(_document, slot);
        for (var i = 0; i < _rows.Count; i++)
        {
            var old = _rows[i];
            var next = ChannelRow(old.Id, slot, checks);
            if (Ids.Equals(old.Id, id) || old.Summary != next.Summary || old.Scripts.Count != next.Scripts.Count)
            {
                FinishChannelMotion(old);
                _rows[i] = next;
            }
        }
    }

    private bool Edit(string id, Func<CalendarQueue, bool> change, bool createQueue)
    {
        if (!Editable || _editor is null) return false;
        CancelDrag();
        return ApplySelectedSlot(slot =>
        {
            var queue = FindQueue(slot, id);
            if (queue is not null) return change(queue);
            if (!createQueue) return false;
            queue = new CalendarQueue { ChannelId = id, Enabled = true, Finish = SessionFinishModes.Keep };
            slot.Queues.Add(queue);
            change(queue);
            return true;
        }, createIfMissing: createQueue);
    }

    private async Task UndoAsync()
    {
        if (!Editable || _editor is null) return;
        if (!_editor.CanUndo)
        {
            if (Dirty || VM.SavedUndoTarget(_editor) is not { } operation) return;
            var editor = _editor;
            var confirm = Dialog("撤销上次保存的调整？", "将恢复上次编辑前的任务和排期，运行记录和画面布局保持不变。", "撤销");
            if (await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || !IsLoaded) return;
            if (!ReferenceEquals(editor, _editor) || !Editable || Dirty) return;
            await VM.UndoSavedAsync(editor, operation);
            if (IsLoaded) ReadCurrent(preserveSlot: true);
            return;
        }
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

    private async void OnUndo(object sender, RoutedEventArgs e) => await WithDialog(UndoAsync);

    private void OnExpand(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } button ||
            FindQueue(SelectedSlot(), id)?.Entries.Count is not > 0 ||
            _rows.FirstOrDefault(row => Ids.Equals(row.Id, id)) is not { } row) return;
        CancelDrag();
        if (!_collapsed.Add(id)) _collapsed.Remove(id);
        if (_collapsed.Contains(id)) MoveFocusBeforeCollapse(button);
        row.SetExpanded(!_collapsed.Contains(id));
        AnimateChannelBody(button, row);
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
        RenderPlanBar(CurrentSlots());
        RefreshStrip();
        UpdateFooter();
    }

    private void OnEntryEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (_restoringEntryToggle || sender is not ToggleSwitch { IsLoaded: true, Tag: PlanScriptRow row } toggle)
            return;
        var next = toggle.IsOn;
        if (next == row.EntryEnabled) return; // initial binding/recycling
        void Restore()
        {
            _restoringEntryToggle = true;
            try
            {
                // A stale/recycled visual may still be finishing its event after the card was replaced.
                // Never infer the live item from an index shared by two adjacent waits.
                var bound = toggle.Tag as PlanScriptRow;
                toggle.IsOn = bound?.EntryEnabled ?? false;
            }
            finally { _restoringEntryToggle = false; }
        }
        if (!Editable || _busy || !row.CanToggle || !IsCurrentEntry(row)) { Restore(); return; }
        var entries = FindQueue(SelectedSlot(), row.Channel)!.Entries;
        if (!CanSetEnabled(entries, row.EntryIndex, next))
        {
            Restore();
            Inform("连接前等待无效", "连接前等待必须是首个启用项，时长为 1～3600 秒。请把它拖到最前面，或点等待名称改为连接后。");
            return;
        }
        try
        {
            var changed = Edit(row.Channel, queue =>
            {
                if (!IsCurrentEntry(row) || queue.Entries.ElementAtOrDefault(row.EntryIndex) is not { } entry ||
                    !EntryMatches(entry, row) || entry.Enabled != row.EntryEnabled ||
                    !CanSetEnabled(queue.Entries, row.EntryIndex, next)) return false;
                entry.Enabled = next;
                return true;
            }, createQueue: false);
            if (!changed) { Restore(); return; }
        }
        catch (Exception error)
        {
            Restore();
            FailureLog.Write("daily-plan.entry-toggle", error);
            Inform("未能修改任务开关", error.Message);
            return;
        }
        if (toggle.FocusState != FocusState.Unfocused) _focus = (row.Channel, row.EntryIndex, "toggle");
        Notice.IsOpen = false;
        RefreshChannel(row.Channel);
        RenderPlanBar(CurrentSlots());
        RefreshStrip();
        UpdateFooter();
    }

    private async void OnAdd(object sender, RoutedEventArgs e)
    {
        if (!Editable || sender is not Button { Tag: string id } || !_channels.TryGetValue(id, out var channel)) return;
        var generation = _loadGeneration;
        ManualTarget? target = null;
        var openManual = false;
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
            var dialog = Dialog("添加脚本", body, "添加");
            target = CaptureManualTarget(id);
            var manual = false;
            body.Children.Add(ManualSearchRow(search, () => { manual = true; dialog.Hide(); }));
            dialog.Closed += (_, args) => openManual = manual && args.Result == ContentDialogResult.None;
            body.Children.Add(new ScrollViewer
            {
                Content = options, MaxHeight = Math.Clamp(XamlRoot.Size.Height - 342, 100, 340),
                HorizontalScrollMode = ScrollMode.Disabled,
            });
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
            if (manual || generation != _loadGeneration) return;

            IndexScripts();
            var allowed = CandidateDefinitions(id).Select(definition => definition.Id.Trim()).ToHashSet(Ids);
            var chosen = candidates.Select(definition => definition.Id.Trim())
                .Where(taskId => boxes.TryGetValue(taskId, out var box) && box.IsChecked == true).ToList();
            if (chosen.Any(task => !allowed.Contains(task)) ||
                id.Length != 0 && !VM.CaptureCalendarPageChannels().Any(c => Ids.Equals(id, c.Id)))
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
            RenderPlanBar(CurrentSlots());
            RefreshStrip();
            UpdateFooter();
        });
        if (!openManual || !IsLoaded || generation != _loadGeneration) return;
        var manualResult = ManualResult.None;
        await WithDialog(async () => { manualResult = await AddManualTaskAsync(target, channel); });
        // WithDialog drains pending Host refreshes, which can clear the previous notice.
        if (IsLoaded && generation == _loadGeneration) ReportManualResult(manualResult);
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (_busy || !Editable || sender is not Button { Tag: PlanScriptRow row } || !IsCurrentEntry(row)) return;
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
        RenderPlanBar(CurrentSlots());
        RefreshStrip();
        UpdateFooter();
    }

    private void OnRowKey(object sender, KeyRoutedEventArgs e)
    {
        if (!Pressed(VirtualKey.Menu) || e.Key is not (VirtualKey.Up or VirtualKey.Down)) return;
        e.Handled = true;
        Move((FrameworkElement)sender, e.Key == VirtualKey.Up ? -1 : 1);
    }

    private void Move(FrameworkElement element, int offset)
    {
        if (element.Tag is not PlanScriptRow row || !Editable || _busy) return;
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        var kind = focused is ToggleSwitch ? "toggle" : focused is Button { Name: "RemoveEntryButton" } ? "remove" : "name";
        CommitDragMove(row, row.EntryIndex + offset, kind);
    }

    private void OnEntryControlLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: PlanScriptRow row, IsEnabled: true } control ||
            _focus is not { } focus || !Ids.Equals(row.Channel, focus.Channel) || row.EntryIndex != focus.Index ||
            (control is ToggleSwitch ? "toggle" : control.Name == "RemoveEntryButton" ? "remove" : "name") != focus.Control)
            return;
        _focus = null;
        control.Focus(FocusState.Keyboard);
    }

    // 仅在拖放完成且目标已复核后，由动效层调用；所有排期约束留在原编辑事务。
    private void OnMoveEntryToChannel(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: PlanScriptRow from } anchor || !Editable || _busy) return;
        var menu = new MenuFlyout();
        foreach (var destination in _rows.Where(c => c.CanAdd && !Ids.Equals(c.Id, from.Channel)))
        {
            var target = destination.Id;
            var item = new MenuFlyoutItem { Text = destination.Name };
            item.Click += (_, _) =>
            {
                if (!Editable || _busy || !_rows.Any(c => Ids.Equals(c.Id, from.Channel) && LiveRow(c, from)) ||
                    !_rows.Any(c => c.CanAdd && Ids.Equals(c.Id, target))) return;
                CancelDrag();
                var moved = ApplySelectedSlot(slot =>
                {
                    var source = FindQueue(slot, from.Channel);
                    return source is not null && from.EntryIndex >= 0 && from.EntryIndex < source.Entries.Count &&
                        EntryMatches(source.Entries[from.EntryIndex], from) &&
                        CalendarEntryRules.TryMoveAcross(slot, from.Channel, from.EntryIndex, target);
                }, createIfMissing: false);
                if (moved) { Render(); return; }
                Inform("未移动", "目标通道已有该任务、队列已改变，或移动后连接前等待不再位于首项。");
            };
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) { Inform("没有其他可用通道", "请先启用目标通道。"); return; }
        menu.ShowAt(anchor);
    }

    private void CommitDragMove(PlanScriptRow from, int destination, string focusControl = "toggle")
    {
        if (!Editable || _busy || from.EntryIndex < 0 || destination == from.EntryIndex ||
            !_rows.Any(channel => Ids.Equals(channel.Id, from.Channel) && LiveRow(channel, from))) return;
        var existing = FindQueue(SelectedSlot(), from.Channel)?.Entries;
        if (existing is null || from.EntryIndex >= existing.Count || destination < 0 ||
            destination >= existing.Count || !EntryMatches(existing[from.EntryIndex], from)) return;

        // Validate before Edit: even a no-op edit would materialize an inherited rule.
        // Rejected moves must leave the original rule and undo history untouched.
        var proposed = existing.ToList();
        var entry = proposed[from.EntryIndex];
        proposed.RemoveAt(from.EntryIndex);
        proposed.Insert(destination, entry);
        if (InvalidBeforeConnectWaitCount(proposed) > InvalidBeforeConnectWaitCount(existing))
        {
            Inform("连接前等待位置受限", "连接前等待只能位于启用队列的首项；请先将它改为连接后，再调整位置。");
            return;
        }
        var changed = Edit(from.Channel, queue =>
        {
            var entries = queue.Entries;
            var moving = entries[from.EntryIndex];
            entries.RemoveAt(from.EntryIndex);
            entries.Insert(destination, moving);
            _focus = (from.Channel, destination, focusControl);
            return true;
        }, createQueue: false);
        if (!changed) return;
        Notice.IsOpen = false;
        RefreshChannel(from.Channel);
        RefreshStrip();
        UpdateFooter();
    }
}
