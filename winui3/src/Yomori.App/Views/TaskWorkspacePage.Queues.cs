using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class TaskWorkspacePage
{
    private (string Key, int Slot, int Queue, int Row)? _drag;
    private string ChannelName(string id) => ChannelName(id, VM.CaptureCalendarPageChannels());
    private static string ChannelName(string id, IReadOnlyList<CalendarPageChannel> channels) =>
        id.Length == 0 ? "本地执行" : channels.FirstOrDefault(c => c.Id == id)?.DisplayName ?? "通道已移除";
    private TaskDefinition? Definition(string id) => _calendar.Document.Library.FirstOrDefault(t => t.Id == id);
    private string EntryName(CalendarEntry entry)
    {
        if (entry.TaskId.Length == 0) return $"{WaitTimings.Label(entry.WaitTiming)}等待 {entry.WaitSeconds} 秒";
        var item = Definition(entry.TaskId);
        if (item == null) return "任务已移除";
        var suffix = TaskCompatibilityGuard.IsLegacyMasTask(item.Task)
            ? " · " + TaskCompatibilityGuard.LegacyMasUnavailableLabel
            : item.Archived ? " · 已归档" : "";
        return item.Task.DisplayName + suffix;
    }

    private ComboBox ChannelPicker(IEnumerable<string>? excluded = null)
    {
        var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        var channels = VM.CaptureCalendarPageChannels();
        void Add(string id)
        {
            if (excluded?.Contains(id, StringComparer.OrdinalIgnoreCase) != true)
                combo.Items.Add(new ComboBoxItem { Content = ChannelName(id, channels), Tag = id });
        }
        Add("");
        foreach (var channel in channels) Add(channel.Id);
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
        return combo;
    }

    private async Task AddChannelAsync()
    {
        var select = ChannelPicker(Slots[_slotIndex].Queues.Select(q => q.ChannelId));
        if (select.Items.Count == 0)
        {
            Inform("没有更多通道", "已加入当前时段的通道不会重复出现。");
            return;
        }
        if (!Yes(await Ask("选择执行通道", select, "添加")) || select.SelectedItem is not ComboBoxItem { Tag: string id }) return;
        Edit(list => list[_slotIndex].Queues.Add(new CalendarQueue { ChannelId = id, Enabled = true }));
        if (_calendarQueues?.Children.OfType<Border>().FirstOrDefault(card => Equals(card.Tag, id)) is { } added)
            _workspaceMotion.Show(added);
    }

    private void EditQueue(int index, Action<CalendarQueue> change) => Edit(list => change(list[_slotIndex].Queues[index]));

    private Border QueueCard(CalendarQueue q, int c)
    {
        var title = ChannelName(q.ChannelId);
        var body = Stack();
        var tools = Row(ActionButton("添加任务", () => AddEntriesAsync(c), "\uE710", subtle: true),
            Switch(title, q.Enabled, enabled => { EditQueue(c, x => x.Enabled = enabled); return Task.CompletedTask; }),
            ActionButton("移除通道", async () =>
            {
                if (q.Entries.Count != 0 && !Yes(await DialogHelper.ShowMessageAsync("移除此通道？",
                    $"将移除{title}在当前时段的 {q.Entries.Count} 项安排，任务库内容不变。", "取消", "移除"))) return;
                Edit(list => list[_slotIndex].Queues.RemoveAt(c));
            }, "\uE711", subtle: true, iconOnly: true));
        body.Children.Add(Line(Glyph("\uE7F4"), Label($"{title}   ·   {q.Entries.Count} 项", 15, bold: true), tools));
        for (int j = 0; j < q.Entries.Count; j++)
        {
            var entry = q.Entries[j];
            var n = j;
            var task = Definition(entry.TaskId)?.Task;
            var drag = Glyph("\uE700", 14);
            drag.CanDrag = true;
            drag.DragStarting += (_, e) =>
            {
                _drag = (Key, _slotIndex, c, n);
                e.Data.RequestedOperation = DataPackageOperation.Move;
                e.Data.SetText("Yomori.CalendarEntry");
            };
            drag.DropCompleted += (_, _) => _drag = null;
            var order = Row(drag, Label($"{j + 1}", 12, true));
            if (task != null) order.Children.Add(Logo(task, 28));
            var name = EntryName(entry);
            var edit = Tile(name, Label(name, 14, bold: true), async () =>
            {
                if (entry.TaskId.Length == 0) await WaitAsync(c, n);
                else if (task != null) OpenDefinition(entry.TaskId);
            });
            if (task is not null && TaskCompatibilityGuard.IsLegacyMasTask(task))
                ToolTipService.SetToolTip(edit, TaskCompatibilityGuard.ReasonFor(task));
            edit.Opacity = entry.Enabled && q.Enabled ? 1 : .55;
            edit.KeyDown += (_, e) =>
            {
                if (!Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
                if (e.Key != VirtualKey.Up && e.Key != VirtualKey.Down) return;
                e.Handled = true;
                Move(c, n, c, n + (e.Key == VirtualKey.Up ? -1 : 1));
            };
            var rowActions = Row();
            if (j > 0) rowActions.Children.Add(IconButton("上移 (Alt+↑)", "\uE70E", () => Move(c, n, c, n - 1)));
            if (j + 1 < q.Entries.Count) rowActions.Children.Add(IconButton("下移 (Alt+↓)", "\uE70D", () => Move(c, n, c, n + 1)));
            rowActions.Children.Add(ActionButton("执行与环境设置", () => EntryOptionsAsync(c, n), "\uE713", subtle: true, iconOnly: true));
            rowActions.Children.Add(IconButton("从安排移除", "\uE711", () => EditQueue(c, x => x.Entries.RemoveAt(n))));
            var row = Line(order, edit, rowActions);
            AcceptDrop(row, c, n);
            body.Children.Add(row);
        }
        var foot = Row(ActionButton("插入等待", () => WaitAsync(c, -1), subtle: true));
        if (IsToday) foot.Children.Add(ActionButton("启动此通道", () => StartAsync(q.ChannelId), "\uE768", subtle: true));
        var finish = q.Finish == SessionFinishModes.Keep ? "保持会话" : SessionFinishModes.Label(q.Finish);
        body.Children.Add(Line(null, foot, ActionButton($"收尾 · {finish}", () => FinishAsync(c), subtle: true)));
        var card = Card(body, 10);
        AcceptDrop(card, c, q.Entries.Count);
        return card;
    }

    private void AcceptDrop(FrameworkElement target, int c, int n)
    {
        target.AllowDrop = true;
        target.DragOver += (_, e) =>
        {
            if (_drag is null) return;
            e.AcceptedOperation = DataPackageOperation.Move;
            e.Handled = true;
        };
        target.Drop += (_, e) =>
        {
            if (_drag is not { } from || from.Key != Key || from.Slot != _slotIndex) return;
            e.Handled = true;
            _drag = null;
            _ = RunAsync(() =>
            {
                Move(from.Queue, from.Row, c, n);
                return Task.CompletedTask;
            });
        };
    }

    private void Move(int fromQueue, int from, int toQueue, int to)
    {
        if (!VM.CanEdit || !VM.IsCurrentEditor(_calendar) || to < 0 || fromQueue == toQueue && from == to) return;
        Edit(list =>
        {
            var queues = list[_slotIndex].Queues;
            var source = queues[fromQueue].Entries;
            var dest = queues[toQueue].Entries;
            var entry = source[from];
            if (fromQueue != toQueue && entry.TaskId != "" && dest.Any(t => string.Equals(t.TaskId, entry.TaskId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("该通道在此时段已包含此任务。");
            source.RemoveAt(from);
            dest.Insert(Math.Min(to, dest.Count), entry);
            if (CalendarEntryRules.InvalidBeforeConnectWaitCount(source) != 0 ||
                CalendarEntryRules.InvalidBeforeConnectWaitCount(dest) != 0)
                throw new InvalidOperationException("连接前等待只能放在第一条启用的步骤。");
        });
        if (fromQueue != toQueue) Inform("已移至目标通道", "执行时将使用目标通道的环境配置，请在预览中确认。");
    }

    private void OpenDefinition(string? id)
    {
        _openId = id;
        _returnTo = _page;
        Jump(LibraryTag);
    }

    private async Task AddEntriesAsync(int c)
    {
        var queue = Slots[_slotIndex].Queues[c];
        var candidates = _calendar.Document.Library.Where(x => !x.Archived &&
            !TaskCompatibilityGuard.IsLegacyMasTask(x.Task) &&
            !queue.Entries.Any(e => string.Equals(e.TaskId, x.Id, StringComparison.OrdinalIgnoreCase))).ToList();
        var query = new TextBox { PlaceholderText = "搜索任务名称或脚本" };
        var selected = new List<string>();
        var panel = Stack(query);
        foreach (var item in candidates)
        {
            var task = item.Task;
            var subtitle = task.ScriptProjectId ?? "";
            var choice = new CheckBox
            {
                Content = Row(Logo(task, 28), Label(task.DisplayName), Label(subtitle, 12, true)),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            choice.Checked += (_, _) => selected.Add(item.Id);
            choice.Unchecked += (_, _) => selected.Remove(item.Id);
            query.TextChanged += (_, _) => choice.Visibility = Show(
                $"{task.DisplayName} {subtitle}".Contains(query.Text.Trim(), StringComparison.OrdinalIgnoreCase));
            panel.Children.Add(choice);
        }
        if (candidates.Count == 0) panel.Children.Add(Label("没有可添加的任务，可前往任务设置新建。", 13, true));
        var result = await Ask($"添加到{ChannelName(queue.ChannelId)}", panel, "添加所选", "前往新建");
        if (result == ContentDialogResult.Secondary) { _createOnReturn = true; OpenDefinition(null); return; }
        if (Yes(result) && selected.Count > 0)
            EditQueue(c, x => x.Entries.AddRange(selected.Select(id => new CalendarEntry { TaskId = id, Enabled = true })));
    }

    private bool _createOnReturn;
    private async Task WaitAsync(int c, int n)
    {
        var old = n < 0 ? new CalendarEntry() : Slots[_slotIndex].Queues[c].Entries[n];
        var seconds = new NumberBox { Header = "等待秒数", Minimum = 0, Maximum = 3600, Value = old.WaitSeconds };
        var timing = new ComboBox { Header = "等待位置", HorizontalAlignment = HorizontalAlignment.Stretch };
        timing.Items.Add("连接前");
        timing.Items.Add("连接后");
        timing.SelectedIndex = old.WaitTiming == WaitTimings.BeforeConnect ? 0 : 1;
        if (!Yes(await Ask("等待步骤", Stack(timing, seconds), "确定")) || double.IsNaN(seconds.Value)) return;
        EditQueue(c, q =>
        {
            var step = n < 0 ? new CalendarEntry { TaskId = "" } : q.Entries[n];
            step.WaitSeconds = (int)Math.Round(seconds.Value);
            step.WaitTiming = timing.SelectedIndex == 0 ? WaitTimings.BeforeConnect : WaitTimings.AfterConnect;
            if (n < 0) q.Entries.Add(step);
        });
    }

    private async Task FinishAsync(int c)
    {
        var box = new ComboBox { Header = "通道最后一项执行完成后", HorizontalAlignment = HorizontalAlignment.Stretch };
        var current = Slots[_slotIndex].Queues[c].Finish;
        foreach (var item in SessionFinishModes.Items)
        {
            box.Items.Add(new ComboBoxItem { Content = item.Value, Tag = item.Key });
            if (item.Key == current) box.SelectedIndex = box.Items.Count - 1;
        }
        if (Yes(await Ask("通道收尾", box, "确定")) && box.SelectedItem is ComboBoxItem { Tag: string finish })
            EditQueue(c, q => q.Finish = finish);
    }

    private async Task EntryOptionsAsync(int c, int n)
    {
        var queues = Slots[_slotIndex].Queues;
        var q = queues[c];
        var entry = q.Entries[n];
        var task = Definition(entry.TaskId)?.Task;
        var legacy = task is not null && TaskCompatibilityGuard.IsLegacyMasTask(task);
        var enabled = new ToggleSwitch { Header = "参与本次执行", IsOn = entry.Enabled };
        var dest = new ComboBox { Header = "移动到当前时段的通道", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var queue in queues) dest.Items.Add(ChannelName(queue.ChannelId));
        dest.SelectedIndex = c;
        var panel = Stack(enabled, Label("关闭后只跳过这一项。", 12, true), dest);
        if (legacy) panel.Children.Add(Label(TaskCompatibilityGuard.ReasonFor(task!), 12, true));
        var result = await Ask(EntryName(entry), panel, "确定", entry.TaskId == "" || legacy ? null : "环境覆盖");
        if (result == ContentDialogResult.Secondary) { await BindingAsync(entry.TaskId, q.ChannelId); return; }
        if (!Yes(result) || dest.SelectedIndex < 0) return;
        var target = dest.SelectedIndex;
        if (target == c && enabled.IsOn == entry.Enabled) return;
        Edit(list =>
        {
            var src = list[_slotIndex].Queues[c].Entries;
            var item = src[n];
            item.Enabled = enabled.IsOn;
            if (target == c) return;
            var items = list[_slotIndex].Queues[target].Entries;
            if (item.TaskId != "" && items.Any(x => string.Equals(x.TaskId, item.TaskId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("目标通道已包含此任务。");
            src.RemoveAt(n);
            items.Add(item);
        });
    }

    private async Task BindingAsync(string taskId, string channelId)
    {
        var target = VM.CalendarTargetKey(channelId);
        if (target.Length == 0) throw new InvalidOperationException("通道已移除，请先更换执行通道。");
        bool Match(CalendarBinding x) => string.Equals(x.ChannelId, channelId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.TaskId, taskId, StringComparison.OrdinalIgnoreCase);
        var old = _calendar.Document.Bindings.FirstOrDefault(Match);
        var path = new TextBox { Header = "脚本入口", Text = old?.ScriptPath ?? "" };
        var directory = new TextBox { Header = "工作目录", Text = old?.WorkingDirectory ?? "" };
        var log = new TextBox { Header = "日志路径", Text = old?.LogPath ?? "" };
        var note = new TextBlock
        {
            Text = $"影响「{ChannelName(channelId)}」中引用此任务的全部时段。留空使用任务默认值。" +
                (old != null && old.TargetKey != target ? " 目标账户或主机已变化，请重新确认。" : ""),
            TextWrapping = TextWrapping.Wrap,
        };
        if (!Yes(await Ask("环境覆盖", Stack(note, path, directory, log), "确认覆盖"))) return;
        if (target != VM.CalendarTargetKey(channelId)) throw new InvalidOperationException("目标已变化，请重新打开设置。");
        _calendar.Update(doc =>
        {
            doc.Bindings.RemoveAll(x => Match(x));
            if (new[] { path.Text, directory.Text, log.Text }.All(string.IsNullOrWhiteSpace)) return;
            doc.Bindings.Add(new CalendarBinding
            {
                TaskId = taskId, ChannelId = channelId, TargetKey = target, ScriptPath = path.Text.Trim(),
                WorkingDirectory = directory.Text.Trim(), LogPath = log.Text.Trim(),
            });
        });
        RenderPage();
    }
}
