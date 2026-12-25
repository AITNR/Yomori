using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class DailyOrchestrationPage
{
    internal bool HeaderStartAvailable => IsLoaded && _ready && !_busy && !_conflict && _editor is not null;
    internal long HeaderRevision => _document.Revision;
    internal (string Rule, DateOnly Day, string? Slot) HeaderSelection(DateOnly today) =>
        (RuleKey, _day, Single && _day == today ? CurrentSlots().ElementAtOrDefault(_slotIndex)?.Id ?? "" : null);

    private List<CalendarSlot> CurrentSlots() => _editor?.Slots(RuleKey) ?? new List<CalendarSlot>();

    private void ClampSlotIndex()
    {
        var count = CurrentSlots().Count;
        _slotIndex = count == 0 ? 0 : Math.Clamp(_slotIndex, 0, count - 1);
    }

    private CalendarSlot? SelectedSlot(IReadOnlyList<CalendarSlot>? source = null)
    {
        var slots = source ?? CurrentSlots();
        if (slots.Count == 0) return null;
        _slotIndex = Math.Clamp(_slotIndex, 0, slots.Count - 1);
        return slots[_slotIndex];
    }

    private void ApplySlots(Action<List<CalendarSlot>> change, bool render = true)
    {
        if (_editor is null || !Editable) return;
        _editor.Edit(RuleKey, change);
        _document = _editor.Document;
        ClampSlotIndex();
        if (render) Render();
    }

    private void ApplySelectedSlot(Action<CalendarSlot> change, bool createIfMissing, bool render = true)
    {
        if (_editor is null || !Editable) return;
        _editor.Edit(RuleKey, list =>
        {
            if (list.Count == 0)
            {
                if (!createIfMissing) return;
                list.Add(new CalendarSlot { Id = Guid.NewGuid().ToString("N"), Time = null });
                _slotIndex = 0;
            }
            _slotIndex = Math.Clamp(_slotIndex, 0, list.Count - 1);
            change(list[_slotIndex]);
        });
        _document = _editor.Document;
        ClampSlotIndex();
        if (render) Render();
    }

    private void RenderPlanBar(List<CalendarSlot> slots)
    {
        PlanPanel.Visibility = Show(_ready);
        SlotStrip.Children.Clear();
        ClampSlotIndex();
        if (slots.Count == 0)
        {
            SlotStrip.Children.Add(new TextBlock
            {
                Text = "尚未添加时段；添加或打开通道后会自动建立手动时段",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.72,
            });
        }
        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            var index = i;
            var selected = i == _slotIndex;
            var entries = (slot.Queues ?? new()).Where(queue => queue is not null && queue.Enabled)
                .SelectMany(queue => queue.Entries ?? new())
                .Count(entry => entry is not null && entry.Enabled);
            var content = new StackPanel { Spacing = 1, HorizontalAlignment = HorizontalAlignment.Center };
            content.Children.Add(new TextBlock
            {
                Text = slot.Time ?? "手动启动",
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            content.Children.Add(new TextBlock
            {
                Text = entries == 0 ? "空" : $"{entries} 项",
                FontSize = 11,
                Opacity = 0.72,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            var button = new Button
            {
                Content = content,
                Tag = index,
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(10, 4, 10, 4),
                MinWidth = 0,
                Style = (Style)Resources[selected ? "SelectedDayStyle" : "OtherDayStyle"],
            };
            var label = $"时段 {slot.Time ?? "手动启动"}，{entries} 项";
            ToolTipService.SetToolTip(button, label);
            AutomationProperties.SetName(button, label + (selected ? "，已选择" : ""));
            AutomationProperties.SetAutomationId(button, "BoardSlot" + index);
            button.Click += OnSelectSlot;
            SlotStrip.Children.Add(button);
        }
        AddSlotButton.IsEnabled = Editable;
        EditSlotButton.IsEnabled = Editable && slots.Count > 0;
        CalendarModeSwitch.IsEnabled = _ready && !_conflict && !History && _editor is not null;
        ToolTipService.SetToolTip(CalendarModeSwitch, _editor?.Document.CalendarMode == true
            ? "日历模式已开启：定时时段由主控按本地时间自动触发，需保持程序运行"
            : "日历模式已关闭：定时时段不会自动触发，仍可手动确认启动");
    }

    private void OnSelectSlot(object sender, RoutedEventArgs e)
    {
        if (_editor is null || _busy || sender is not Button { Tag: int index }) return;
        var slots = CurrentSlots();
        if (index < 0 || index >= slots.Count || index == _slotIndex) return;
        var previous = MotionSelection();
        var focused = CaptureSelectorFocus();
        _slotIndex = index;
        Render();
        RestoreSelectorFocus(focused);
        if (_ready && !_conflict && previous != MotionSelection()) PlayBoardMotion();
    }

    private async void OnAddSlot(object sender, RoutedEventArgs e) =>
        await WithDialog(() => EditSlotAsync(add: true));

    private async void OnEditSlot(object sender, RoutedEventArgs e) =>
        await WithDialog(() => EditSlotAsync(add: false));

    private async Task EditSlotAsync(bool add)
    {
        if (!Editable || _editor is null) return;
        var slots = CurrentSlots();
        if (!add && slots.Count == 0)
        {
            Inform("没有可编辑的时段", "请先添加时段。");
            return;
        }
        var selected = add ? null : SelectedSlot(slots);
        var selectedId = selected?.Id;
        var initialTime = add ? "08:00" : selected?.Time;
        var type = new ComboBox { Header = "触发方式", HorizontalAlignment = HorizontalAlignment.Stretch };
        type.Items.Add("定时启动");
        type.Items.Add("手动启动");
        type.SelectedIndex = initialTime is null ? 1 : 0;
        var clock = new TimePicker
        {
            ClockIdentifier = "24HourClock",
            Header = "主控本地时间",
            Time = TimeSpan.Parse(initialTime ?? "08:00", CultureInfo.InvariantCulture),
            Visibility = Show(initialTime is not null),
        };
        type.SelectionChanged += (_, _) => clock.Visibility = Show(type.SelectedIndex == 0);
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(type);
        body.Children.Add(clock);
        body.Children.Add(new TextBlock
        {
            Text = "定时时段需要开启日历模式并保持程序运行；手动时段随时可确认启动。一个规则可保存多个时段。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75,
        });
        var dialog = Dialog(add ? "添加时段" : "编辑时段", body, "确定");
        if (!add) dialog.SecondaryButtonText = "删除时段";
        var result = await DialogHelper.ShowAsync(dialog);
        if (!IsLoaded || !Editable) return;
        if (result == ContentDialogResult.Secondary && !add)
        {
            await DeleteSlotAsync(selectedId);
            return;
        }
        if (result != ContentDialogResult.Primary) return;
        var next = type.SelectedIndex == 0
            ? clock.Time.ToString(@"hh\:mm", CultureInfo.InvariantCulture) : null;
        var timeChanged = add || !string.Equals(selected?.Time, next, StringComparison.Ordinal);
        if (timeChanged && slots.Any(slot => slot is not null && !Ids.Equals(slot.Id, selectedId) &&
                string.Equals(slot.Time, next, StringComparison.Ordinal)))
        {
            Inform("此时段已存在", "请在已有时段中添加通道。", InfoBarSeverity.Warning);
            return;
        }
        ApplySlots(list =>
        {
            if (add)
            {
                var created = new CalendarSlot { Id = Guid.NewGuid().ToString("N"), Time = next };
                var order = next ?? "99";
                var insert = list.FindIndex(slot => string.CompareOrdinal(slot.Time ?? "99", order) > 0);
                if (insert < 0) list.Add(created);
                else list.Insert(insert, created);
                _slotIndex = list.FindIndex(slot => Ids.Equals(slot.Id, created.Id));
                return;
            }
            var target = list.FirstOrDefault(slot => Ids.Equals(slot.Id, selectedId));
            if (target is null) throw new InvalidOperationException("时段已变化，请重新读取后再编辑。");
            target.Time = next;
            _slotIndex = list.FindIndex(slot => Ids.Equals(slot.Id, target.Id));
        });
        Notice.IsOpen = false;
    }

    private async Task DeleteSlotAsync(string? selectedId)
    {
        if (!Editable || _editor is null) return;
        var slots = CurrentSlots();
        if (slots.Count == 0) return;
        var index = selectedId is null ? Math.Clamp(_slotIndex, 0, slots.Count - 1)
            : slots.FindIndex(slot => Ids.Equals(slot.Id, selectedId));
        if (index < 0) return;
        var slot = slots[index];
        var only = slots.Count == 1;
        var message = only
            ? "移除最后一个时段后，当前规则将不再执行任何任务（继承规则会保存为显式休息），任务库内容保留。"
            : $"将移除时段「{slot.Time ?? "手动启动"}」及其通道队列，任务库内容保留。";
        var confirm = Dialog("删除时段？", new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, "删除时段", "取消");
        if (await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || !IsLoaded || !Editable) return;
        var targetId = slot.Id;
        ApplySlots(list =>
        {
            var target = list.FindIndex(item => Ids.Equals(item.Id, targetId));
            if (target >= 0) list.RemoveAt(target);
            _slotIndex = Math.Clamp(target < 0 ? _slotIndex : target, 0, Math.Max(0, list.Count - 1));
        });
        Notice.IsOpen = false;
    }

    private async void OnCalendarModeToggled(object sender, RoutedEventArgs e)
    {
        if (_sync || sender is not ToggleSwitch toggle || _editor is null) return;
        var active = toggle.IsOn;
        if (History)
        {
            ResetCalendarModeSwitch();
            Inform("历史日期只读", "请回到今天或可编辑日期后再切换全局日历模式。");
            return;
        }
        if (active == _editor.Document.CalendarMode) return;
        if (_busy || VM.IsRunning || _editor.IsDirty)
        {
            ResetCalendarModeSwitch();
            if (_busy) return;
            Inform(VM.IsRunning ? "暂时不能切换日历模式" : "请先保存排期",
                VM.IsRunning ? "请等待当前任务结束后再切换。" : "请先保存或放弃当前排期修改，再切换日历模式。");
            return;
        }
        var title = active ? "启用日历模式？" : "切回旧版启动方式？";
        var message = active
            ? "定时时段会在主控运行期间按本地时间自动触发，程序启动后不再自动运行旧队列。已保存的手动时段仍需手动确认。"
            : $"停止后续定时自动触发，保留日历安排与任务库。程序启动后自动执行旧队列沿用现有设置（当前{(VM.Config.AutoStartTasks ? "开启" : "关闭")}）。";
        var confirm = Dialog(title, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, "确认切换", "取消");
        if (await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || !IsLoaded)
        {
            ResetCalendarModeSwitch();
            return;
        }
        try
        {
            _editor.SetMode(active);
            _document = _editor.Document;
            VM.RefreshCalendarClock();
            Notice.IsOpen = false;
            Render();
        }
        catch (Exception error)
        {
            FailureLog.Write("daily-plan.mode", error);
            ResetCalendarModeSwitch();
            Inform("日历模式未切换", error.Message + " 原设置已恢复。");
        }
    }

    private void ResetCalendarModeSwitch()
    {
        _sync = true;
        try { CalendarModeSwitch.IsOn = _editor?.Document.CalendarMode == true; }
        finally { _sync = false; }
    }

    private async void OnAddWait(object sender, RoutedEventArgs e)
    {
        if (!Editable || sender is not Button { Tag: string id } || !_channels.TryGetValue(id, out var channel)) return;
        await WithDialog(() => EditWaitAsync(id, channel, -1));
    }

    private async void OnEditEntry(object sender, RoutedEventArgs e)
    {
        if (!Editable || sender is not Button { Tag: PlanScriptRow row }) return;
        if (row.IsWait)
        {
            var name = _channels.TryGetValue(row.Channel, out var channel) ? channel : "已移除通道";
            await WithDialog(() => EditWaitAsync(row.Channel, name, row.EntryIndex));
            return;
        }
        await WithDialog(() => EditEntryAsync(row));
    }

    private async Task EditWaitAsync(string channelId, string channelName, int entryIndex)
    {
        if (!Editable || _editor is null) return;
        var adding = entryIndex < 0;
        var slot = SelectedSlot();
        var existing = adding ? null : slot?.Queues?
            .FirstOrDefault(queue => queue is not null && Ids.Equals(TaskScopePlanner.NormalizeId(queue.ChannelId), channelId))?
            .Entries?.ElementAtOrDefault(entryIndex);
        if (!adding && (existing is null || !string.IsNullOrWhiteSpace(existing.TaskId)))
        {
            Inform("等待步骤已变化", "请重新读取后再编辑。");
            return;
        }
        var seconds = new NumberBox
        {
            Header = "等待秒数",
            Minimum = 0,
            Maximum = 3600,
            Value = existing?.WaitSeconds ?? new CalendarEntry().WaitSeconds,
        };
        var timing = new ComboBox { Header = "等待位置", HorizontalAlignment = HorizontalAlignment.Stretch };
        timing.Items.Add("连接前");
        timing.Items.Add("连接后");
        timing.SelectedIndex = existing?.WaitTiming == WaitTimings.BeforeConnect ? 0 : 1;
        var enabled = new ToggleSwitch { Header = "参与本次执行", IsOn = existing?.Enabled ?? true };
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock
        {
            Text = adding ? $"{Target} · {channelName}" : $"{Target} · {channelName} · 第 {entryIndex + 1} 项",
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(enabled);
        body.Children.Add(timing);
        body.Children.Add(seconds);
        body.Children.Add(new TextBlock
        {
            Text = "等待步骤按队列顺序执行。连接前等待只有启用队列的首项且秒数大于 0 时生效；其余位置请选择连接后。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75,
        });
        var dialog = Dialog(adding ? "插入等待" : "编辑等待", body, "确定");
        if (await DialogHelper.ShowAsync(dialog) != ContentDialogResult.Primary || !IsLoaded || !Editable) return;
        if (double.IsNaN(seconds.Value))
        {
            Inform("等待秒数无效", "请输入 0 到 3600 之间的秒数。");
            return;
        }
        var waitSeconds = (int)Math.Clamp(Math.Round(seconds.Value), 0, 3600);
        var waitTiming = timing.SelectedIndex == 0 ? WaitTimings.BeforeConnect : WaitTimings.AfterConnect;
        var waitEnabled = enabled.IsOn;
        var currentQueue = FindQueue(SelectedSlot(), channelId);
        var currentEntries = (currentQueue?.Entries ?? new()).Where(entry => entry is not null).ToList();
        if (waitTiming == WaitTimings.BeforeConnect)
        {
            if (!waitEnabled)
            {
                Inform("连接前等待无效", "连接前等待必须启用并位于通道队列首项；请改为连接后等待，或先启用该项。");
                return;
            }
            if (waitSeconds <= 0)
            {
                Inform("连接前等待无效", "请把等待秒数设为大于 0，或改为连接后等待。");
                return;
            }
            var targetIndex = adding ? currentEntries.Count : entryIndex;
            if (!IsFirstEnabledEntry(currentEntries, targetIndex))
            {
                Inform("连接前等待位置无效", "连接前等待只能位于启用队列的首项；请先将它移到开头，或改为连接后等待。");
                return;
            }
        }
        var slotId = slot?.Id;
        var changed = false;
        ApplySlots(list =>
        {
            var target = list.FirstOrDefault(item => Ids.Equals(item.Id, slotId));
            if (target is null && adding)
            {
                target = new CalendarSlot { Id = Guid.NewGuid().ToString("N"), Time = null };
                list.Add(target);
                _slotIndex = list.Count - 1;
            }
            if (target is null) throw new InvalidOperationException("时段已变化，请重新读取。");
            var queue = target.Queues.FirstOrDefault(item => item is not null &&
                Ids.Equals(TaskScopePlanner.NormalizeId(item.ChannelId), channelId));
            if (queue is null)
            {
                if (!adding) throw new InvalidOperationException("通道路由已变化，请重新读取。");
                queue = new CalendarQueue
                {
                    ChannelId = channelId,
                    Enabled = true,
                    Finish = SessionFinishModes.Keep,
                };
                target.Queues.Add(queue);
            }
            if (adding)
            {
                queue.Entries.Add(new CalendarEntry
                {
                    TaskId = string.Empty,
                    Enabled = waitEnabled,
                    WaitSeconds = waitSeconds,
                    WaitTiming = waitTiming,
                });
                changed = true;
                return;
            }
            if (entryIndex < 0 || entryIndex >= queue.Entries.Count ||
                !string.IsNullOrWhiteSpace(queue.Entries[entryIndex].TaskId))
                throw new InvalidOperationException("等待步骤已变化，请重新读取。");
            queue.Entries[entryIndex].Enabled = waitEnabled;
            queue.Entries[entryIndex].WaitSeconds = waitSeconds;
            queue.Entries[entryIndex].WaitTiming = waitTiming;
            changed = true;
        }, render: false);
        if (changed) Notice.IsOpen = false;
        Render();
    }

    private async Task EditEntryAsync(PlanScriptRow row)
    {
        if (!Editable || _editor is null) return;
        var slot = SelectedSlot();
        var queue = slot?.Queues?.FirstOrDefault(item => item is not null &&
            Ids.Equals(TaskScopePlanner.NormalizeId(item.ChannelId), row.Channel));
        var entry = queue?.Entries is { } entries && row.EntryIndex >= 0 && row.EntryIndex < entries.Count
            ? entries[row.EntryIndex] : null;
        if (entry is null || !Ids.Equals((entry.TaskId ?? string.Empty).Trim(), row.Id))
        {
            Inform("任务项已变化", "请重新读取后再编辑。");
            return;
        }
        var enabled = new ToggleSwitch { Header = "参与本次执行", IsOn = entry.Enabled };
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock { Text = row.Name, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        body.Children.Add(enabled);
        body.Children.Add(new TextBlock
        {
            Text = "关闭后本次执行会跳过这一项，任务库内容不受影响。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75,
        });
        var dialog = Dialog("编辑任务项", body, "确定");
        dialog.SecondaryButtonText = "环境覆盖";
        var result = await DialogHelper.ShowAsync(dialog);
        if (!IsLoaded || !Editable) return;
        if (result == ContentDialogResult.Secondary)
        {
            await BindingAsync(row.Id, row.Channel);
            return;
        }
        if (result != ContentDialogResult.Primary) return;
        var slotId = slot?.Id;
        var nextEnabled = enabled.IsOn;
        var latestEntries = FindQueue(SelectedSlot(), row.Channel)?.Entries;
        if (latestEntries is not null && nextEnabled)
        {
            var proposed = latestEntries.Where(entry => entry is not null).Select(entry => entry.Copy()).ToList();
            if (row.EntryIndex >= 0 && row.EntryIndex < proposed.Count)
            {
                proposed[row.EntryIndex].Enabled = true;
                if (InvalidBeforeConnectWaitCount(proposed) > InvalidBeforeConnectWaitCount(latestEntries))
                {
                    Inform("连接前等待将会失效", "启用此任务会使后面的连接前等待不再是启用首项；请先调整等待步骤或改为连接后。");
                    return;
                }
            }
        }
        var changed = false;
        ApplySlots(list =>
        {
            var target = list.FirstOrDefault(item => Ids.Equals(item.Id, slotId));
            var targetQueue = target?.Queues.FirstOrDefault(item => item is not null &&
                Ids.Equals(TaskScopePlanner.NormalizeId(item.ChannelId), row.Channel));
            if (targetQueue?.Entries is not { } entries || row.EntryIndex < 0 || row.EntryIndex >= entries.Count)
                throw new InvalidOperationException("任务项已变化，请重新读取。");
            var current = entries[row.EntryIndex];
            if (!Ids.Equals((current.TaskId ?? string.Empty).Trim(), row.Id))
                throw new InvalidOperationException("任务项已变化，请重新读取。");
            if (current.Enabled == nextEnabled) return;
            current.Enabled = nextEnabled;
            changed = true;
        }, render: false);
        if (changed) Notice.IsOpen = false;
        Render();
    }

    private async void OnFinish(object sender, RoutedEventArgs e)
    {
        if (!Editable || sender is not Button { Tag: string id } || !_channels.TryGetValue(id, out var name)) return;
        await WithDialog(async () =>
        {
            var slot = SelectedSlot();
            var queue = slot?.Queues?.FirstOrDefault(item => item is not null &&
                Ids.Equals(TaskScopePlanner.NormalizeId(item.ChannelId), id));
            var current = SessionFinishModes.Normalize(queue?.Finish);
            var box = new ComboBox { Header = "通道最后一项执行完成后", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var item in SessionFinishModes.Items)
            {
                box.Items.Add(new ComboBoxItem { Content = item.Value, Tag = item.Key });
                if (item.Key == current) box.SelectedIndex = box.Items.Count - 1;
            }
            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(new TextBlock { Text = $"{Target} · {name}", TextWrapping = TextWrapping.Wrap });
            body.Children.Add(box);
            body.Children.Add(new TextBlock
            {
                Text = "只影响最终整理时该通道的会话；不会改写任务库的共用配置。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.75,
            });
            if (await DialogHelper.ShowAsync(Dialog("通道收尾", body, "确定")) != ContentDialogResult.Primary ||
                !IsLoaded || !Editable) return;
            if (box.SelectedItem is not ComboBoxItem { Tag: string finish }) return;
            var slotId = slot?.Id;
            ApplySlots(list =>
            {
                var target = list.FirstOrDefault(item => Ids.Equals(item.Id, slotId));
                var targetQueue = target?.Queues.FirstOrDefault(item => item is not null &&
                    Ids.Equals(TaskScopePlanner.NormalizeId(item.ChannelId), id));
                if (targetQueue is null) throw new InvalidOperationException("通道队列已变化，请重新读取。");
                targetQueue.Finish = SessionFinishModes.Normalize(finish);
            });
            Notice.IsOpen = false;
        });
    }

    private async Task BindingAsync(string taskId, string channelId)
    {
        if (_editor is null) return;
        var target = VM.CalendarTargetKey(channelId);
        if (target.Length == 0)
        {
            Inform("无法设置环境覆盖", "通道已移除，请先更换执行通道。");
            return;
        }
        bool Match(CalendarBinding binding) =>
            string.Equals(binding.ChannelId, channelId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(binding.TaskId, taskId, StringComparison.OrdinalIgnoreCase);
        var old = _editor.Document.Bindings?.FirstOrDefault(Match);
        var path = new TextBox { Header = "脚本入口", Text = old?.ScriptPath ?? string.Empty };
        var directory = new TextBox { Header = "工作目录", Text = old?.WorkingDirectory ?? string.Empty };
        var log = new TextBox { Header = "日志路径", Text = old?.LogPath ?? string.Empty };
        var name = _channels.TryGetValue(channelId, out var channelName) ? channelName : channelId;
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock
        {
            Text = $"影响「{name}」中引用此任务的全部时段；留空使用任务默认值。" +
                (old is not null && old.TargetKey != target ? " 目标账户或主机已变化，请重新确认。" : string.Empty),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(new TextBlock
        {
            Text = $"任务 ID：{taskId}",
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(path);
        body.Children.Add(directory);
        body.Children.Add(log);
        if (await DialogHelper.ShowAsync(Dialog("环境覆盖", body, "确认覆盖")) != ContentDialogResult.Primary ||
            !IsLoaded || !Editable) return;
        if (target != VM.CalendarTargetKey(channelId))
        {
            Inform("环境覆盖未保存", "目标账户或主机已变化，请重新打开设置。");
            return;
        }
        _editor.Update(document =>
        {
            document.Bindings ??= new List<CalendarBinding>();
            document.Bindings.RemoveAll(Match);
            if (new[] { path.Text, directory.Text, log.Text }.All(string.IsNullOrWhiteSpace)) return;
            document.Bindings.Add(new CalendarBinding
            {
                TaskId = taskId,
                ChannelId = channelId,
                TargetKey = target,
                ScriptPath = path.Text.Trim(),
                WorkingDirectory = directory.Text.Trim(),
                LogPath = log.Text.Trim(),
            });
        });
        _document = _editor.Document;
        Notice.IsOpen = false;
        Render();
    }

    private static bool HasAnyRules(CalendarDocument document) =>
        (document.Daily?.Count ?? 0) > 0 ||
        (document.Week?.Count ?? 0) > 0 ||
        (document.Days?.Count ?? 0) > 0;

    private bool ShouldOfferLegacyImport =>
        _ready && !_conflict && !History && _editor is not null &&
        !HasAnyRules(_editor.Document) && VM.HasLegacyImportData();

    private void UpdateImportNotice()
    {
        ImportNotice.IsOpen = ShouldOfferLegacyImport;
    }

    private async void OnImportLegacy(object sender, RoutedEventArgs e)
    {
        await WithDialog(ImportLegacyAsync);
    }

    private async Task ImportLegacyAsync()
    {
        if (!Editable || _editor is null) return;
        if (!VM.HasLegacyImportData())
        {
            Inform("没有可导入的旧版数据", "未检测到旧版任务或日历规则，未修改任何文件。");
            return;
        }
        if (_editor.IsDirty)
        {
            Inform("请先保存当前修改", "导入需要重新读取排期；请先保存或放弃当前草稿。");
            return;
        }
        var include = new ToggleSwitch { Header = "同时将旧队列转为手动安排", IsOn = false };
        var intro = new StackPanel { Spacing = 10 };
        intro.Children.Add(include);
        intro.Children.Add(new TextBlock
        {
            Text = "关闭时只导入任务定义与旧日历。导入前会备份当前配置，不改写旧版文件；已有新版规则时不会覆盖。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        });
        if (await DialogHelper.ShowAsync(Dialog("导入旧版任务与日历", intro, "预览")) != ContentDialogResult.Primary ||
            !IsLoaded || !Editable) return;
        var current = VM.CalendarPlans.Read();
        if (current.Revision != _editor.Document.Revision)
        {
            ReadCurrent();
            Inform("安排已变化", "已刷新到最新版本，请重新预览导入。");
            return;
        }
        if (HasAnyRules(current))
        {
            Inform("已有新版排期", "为避免覆盖现有规则，原编排页不再导入；请到任务设置中预览合并导入。");
            return;
        }
        var preview = VM.PreviewCalendarImport(current, include.IsOn);
        var summary = new ScrollViewer
        {
            MaxHeight = Math.Max(120, Math.Min(420, XamlRoot.Size.Height - 260)),
            Content = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(preview.Summary) ? "没有可导入的旧版数据。" : preview.Summary,
                TextWrapping = TextWrapping.Wrap,
            },
        };
        var confirm = Dialog("确认导入", summary, "备份并导入");
        if (string.IsNullOrWhiteSpace(preview.Summary) ||
            await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || !IsLoaded) return;
        var latest = VM.CalendarPlans.Read();
        if (latest.Revision != current.Revision || HasAnyRules(latest))
            throw new InvalidOperationException("配置已变化，请重新预览导入。");
        VM.BackupCalendarImport();
        if (!VM.CalendarPlans.SaveImport(preview.Document, current.Revision))
            throw new InvalidOperationException("配置已变化，请重新预览导入。");
        VM.RefreshCalendarClock();
        ReadCurrent();
        if (_ready) Inform("导入完成", "已备份原配置，旧版文件保持不变；可继续在原编排页编辑。", InfoBarSeverity.Success);
    }

    private bool HasPendingDraft =>
        _ready && (_busy || _conflict || _editor?.IsDirty == true);

    internal bool HasScriptSettingsDraft => HasPendingDraft;

    internal async Task<bool> SaveScriptSettingsDraftAsync()
    {
        if (!HasPendingDraft) return true;
        if (_busy || _editor is null) return false;
        if (!_editor.IsDirty && !_conflict) return true;
        if (_conflict) return false;
        return await SaveAsync();
    }

    internal async Task<bool> TryLeaveScriptSettingsAsync()
    {
        if (!HasPendingDraft) return true;
        if (_busy || _editor is null) return false;
        if (!_editor.IsDirty && !_conflict) return true;

        var result = await DialogHelper.ShowMessageAsync(
            "保存排期修改？",
            "当前编排有尚未保存的修改。保存失败、发生冲突或取消时会保留当前草稿。",
            "继续编辑", "保存", "放弃");
        if (_busy || _editor is null) return false;
        if (result == ContentDialogResult.Primary)
        {
            if (_conflict) return false;
            return await SaveAsync();
        }
        if (result != ContentDialogResult.Secondary) return false;
        try
        {
            _editor.Reload();
            _document = _editor.Document;
            _conflict = false;
            Notice.IsOpen = false;
            ClampSlotIndex();
            Render();
            return true;
        }
        catch (Exception error)
        {
            FailureLog.Write("daily-plan.discard", error);
            Inform("放弃修改失败", error.Message + " 当前草稿已保留，请稍后重试。");
            return false;
        }
    }

    bool ITaskDraftPage.HasScriptSettingsDraft => HasScriptSettingsDraft;
    Task<bool> ITaskDraftPage.SaveScriptSettingsDraftAsync() => SaveScriptSettingsDraftAsync();
    Task<bool> ITaskDraftPage.TryLeaveScriptSettingsAsync() => TryLeaveScriptSettingsAsync();
}
