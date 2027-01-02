using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.Models;

namespace Yomori.Views;

public sealed partial class TaskWorkspacePage
{
    private static DateOnly Today => DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local);
    private DateOnly _date = Today;
    private int _weekday = DailyCalendar.Weekday(Today), _slotIndex;
    private bool _retainLocation;
    private StackPanel? _calendarDetails;
    private StackPanel? _calendarQueues;
    private bool Historical => _page == DateTag && _date < Today;
    private bool IsToday => _page == DateTag && _date == Today;
    private string Key => _page == DateTag ? DailyCalendar.Key(_date) : _page == WeekTag ? $"w{_weekday}" : "daily";
    private List<CalendarSlot> Slots => _calendar.Slots(Key);
    private static string RuleName(string key) => key == "daily" ? "每日循环" :
        key.StartsWith('w') ? "每" + DailyCalendar.WeekNames[key[1] - '0'] : key;

    private string SetRule(string key)
    {
        if (key.StartsWith('w')) { _weekday = key[1] - '0'; return WeekTag; }
        if (key == "daily") return DayTag;
        _date = DateOnly.ParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return DateTag;
    }

    internal void GoToday()
    {
        var today = Today;
        var changed = _date != today || _slotIndex != 0;
        _date = today;
        _slotIndex = 0;
        if (_ready && !_busy)
        {
            RenderPage();
            if (changed && _calendarDetails is { } details) _workspaceMotion.Show(details);
        }
    }

    private void RenderCalendar()
    {
        Board.Children.Clear();
        _calendarDetails = null;
        _calendarQueues = null;
        CalendarFooter.Children.Clear();
        var undo = IconButton("撤销最近一次排期调整 (Ctrl+Z)", "\uE7A7", Undo);
        undo.IsEnabled = VM.CanEdit && VM.IsCurrentEditor(_calendar) && _calendar.CanUndo;
        Actions.Children.Add(undo);
        Actions.Children.Add(ActionButton("刷新", ReloadCalendarAsync, "\uE72C", subtle: true, iconOnly: true));
        var save = ActionButton("保存安排", async () => { await SaveCalendarAsync(); }, "\uE74E", primary: true);
        save.IsEnabled = VM.CanEdit && VM.IsCurrentEditor(_calendar) && _calendar.IsDirty;
        Actions.Children.Add(save);

        if (_page == DateTag)
        {
            var picker = new CalendarDatePicker
            {
                Date = new DateTimeOffset(_date.ToDateTime(new TimeOnly(12, 0))),
                DateFormat = "{year.full} 年 {month.integer} 月 {day.integer} 日",
            };
            picker.DateChanged += (_, e) =>
            {
                if (_busy || e.NewDate is not { } value) return;
                SetDate(DateOnly.FromDateTime(value.Date));
            };
            Board.Children.Add(Row(IconButton("上一周", "\uE76B", () => SetDate(_date.AddDays(-7))),
                picker, IconButton("下一周", "\uE76C", () => SetDate(_date.AddDays(7))), Command("今天", GoToday)));
        }
        if (_page != DayTag) RenderWeek();
        var details = new StackPanel { Spacing = Board.Spacing };
        _calendarDetails = details;
        Board.Children.Add(details);
        if (Historical)
        {
            RenderRuns(details, true);
            return;
        }

        if (_page != DayTag)
        {
            bool inherited = _calendar.IsInherited(Key);
            var actions = Row();
            if (inherited) actions.Children.Add(Command("独立编辑", () => Edit(_ => { }), "\uE8C8", subtle: true));
            else actions.Children.Add(ActionButton("恢复继承", RestoreAsync, "\uE7A7", subtle: true));
            if (Slots.Count > 0) actions.Children.Add(ActionButton("当天休息", RestAsync, subtle: true));
            details.Children.Add(Line(null, Label(inherited ? $"沿用{RuleName(_calendar.SourceKey(Key))}" : "独立安排", 13, true), actions));
        }

        var slots = Slots;
        _slotIndex = Math.Clamp(_slotIndex, 0, Math.Max(0, slots.Count - 1));
        details.Children.Add(Line(null, Label("执行时段", bold: true),
            ActionButton("添加时段", () => EditTimeAsync(true), "\uE710", subtle: true)));
        if (slots.Count == 0)
        {
            details.Children.Add(Card(Stack(Label(_page == DayTag ? "还没有每日安排" : "当天休息", 16, bold: true),
                Label("添加时段后，选择执行通道和任务。", 13, true))));
        }
        else
        {
            var times = Row();
            for (int n = 0; n < slots.Count; n++)
            {
                var index = n;
                times.Children.Add(Command(slots[n].Time ?? "手动启动", () => SelectSlot(index),
                    "\uE823", primary: index == _slotIndex));
            }
            times.Children.Add(ActionButton("编辑或删除选中时段", () => EditTimeAsync(false), "\uE70F", subtle: true, iconOnly: true));
            details.Children.Add(new ScrollViewer
            {
                Content = times, HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            });
            var slot = slots[_slotIndex];
            var queues = new StackPanel { Spacing = Board.Spacing };
            _calendarQueues = queues;
            details.Children.Add(queues);
            queues.Children.Add(Line(null, Label("通道与任务", bold: true),
                ActionButton("添加通道", AddChannelAsync, "\uE710", subtle: true)));
            if (slot.Queues.Count == 0) queues.Children.Add(Card(Label("尚未选择执行通道", 13, true)));
            for (var c = 0; c < slot.Queues.Count; c++)
            {
                var card = QueueCard(slot.Queues[c], c);
                card.Tag = slot.Queues[c].ChannelId;
                queues.Children.Add(card);
            }
            if (IsToday) RenderRuns(details, false);
        }

        var tools = Row(ActionButton("预览安排", PreviewAsync, "\uE8FD"));
        if (IsToday && slots.Count > 0)
            tools.Children.Add(ActionButton("启动此时段", () => StartAsync(null), "\uE768", primary: true));
        else if (!IsToday)
            tools.Children.Add(Command("今日安排", () => Jump(DateTag), "\uE787"));
        var mode = Switch("日历模式", _calendar.Document.CalendarMode, SetModeAsync);
        CalendarFooter.Children.Add(Line(null, Stack(Row(Label("日历模式", 13, bold: true), mode),
            Label(_calendar.Document.CalendarMode ? "按主控时间触发，需保持后台运行" : "仅手动运行", 12, true)), tools));
    }

    private void SelectSlot(int index)
    {
        if (_slotIndex == index) return;
        _slotIndex = index;
        RenderPage();
        if (_calendarQueues is { } queues) _workspaceMotion.Show(queues);
    }

    private void SetDate(DateOnly date)
    {
        if (date == _date) return;
        _date = date;
        _slotIndex = 0;
        RenderPage();
        if (_calendarDetails is { } details) _workspaceMotion.Show(details);
    }

    private void RenderWeek()
    {
        var grid = new Grid { ColumnSpacing = 4 };
        var monday = _date.AddDays(-DailyCalendar.Weekday(_date));
        for (var n = 0; n < 7; n++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var index = n;
            var day = monday.AddDays(n);
            var key = _page == WeekTag ? $"w{index}" : DailyCalendar.Key(day);
            var source = _calendar.SourceKey(key);
            var text = _page == DateTag && day < Today ? "历史" : _calendar.Slots(key).Count == 0 ? "休息"
                : source == key ? "独立" : source == "daily" ? "每日" : "每周";
            var name = DailyCalendar.WeekNames[n];
            var content = Stack(Label(name, 13, bold: true));
            if (_page == DateTag) content.Children.Add(Label(day.Day.ToString(), 17, bold: true));
            content.Children.Add(Label(text, 11, true));
            var button = Command(name, () =>
            {
                if (_page == DateTag) SetDate(day);
                else if (_weekday != index || _slotIndex != 0)
                {
                    _weekday = index;
                    _slotIndex = 0;
                    RenderPage();
                    if (_calendarDetails is { } details) _workspaceMotion.Show(details);
                }
            });
            button.Padding = new Thickness(1, 7, 1, 7);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.Content = content;
            if (key == Key)
            {
                button.BorderBrush = UiBrush("YomoriUiAccentBrush");
                button.Background = UiBrush("YomoriTaskCardSelectedTintBrush");
            }
            Grid.SetColumn(button, index);
            grid.Children.Add(button);
        }
        Board.Children.Add(grid);
    }

    private void RenderRuns(Panel target, bool history)
    {
        var runs = _calendar.Document.Runs.Where(x => x.Day == Key).OrderBy(x => x.ClaimedAt).ToList();
        if (history && runs.Count == 0) target.Children.Add(Card(Label("当天没有派发记录", 14, true)));
        foreach (var run in runs)
        {
            var channel = run.ChannelId == "*" ? "旧版日历" : ChannelName(run.ChannelId);
            var state = run.Status switch
            {
                "claimed" => "已登记，等待核实", "dispatched" => "已交给队列",
                "dispatch_failed" => "派发失败", _ => "历史派发记录",
            };
            target.Children.Add(Card(Stack(Label($"{run.Time ?? "手动"} · {channel} · {state}", bold: true),
                Label(string.Join(" → ", run.TaskNames), 12, true),
                Label(run.BatchId == null ? "派发记录不代表已完成" : $"批次 {run.BatchId} · 请在运行态势查看结果", 12, true))));
        }
    }

    private ToggleSwitch Switch(string name, bool value, Func<bool, Task> change)
    {
        var control = new ToggleSwitch { MinWidth = 0, OnContent = "", OffContent = "", IsOn = value };
        AutomationProperties.SetName(control, name);
        bool restoring = false;
        control.Toggled += async (_, _) =>
        {
            if (restoring || control.IsOn == value) return;
            var next = control.IsOn;
            restoring = true;
            control.IsOn = value;
            restoring = false;
            await RunAsync(async () => { await change(next); });
        };
        return control;
    }

    private void Edit(Action<List<CalendarSlot>> change)
    {
        if (Historical || !VM.CanEdit || !VM.IsCurrentEditor(_calendar)) return;
        var inherited = _calendar.IsInherited(Key);
        _calendar.Edit(Key, change);
        if (inherited) Inform("已复制为独立安排", "保存后将覆盖这一天的全部时段。可以撤销或恢复继承。");
        RenderPage();
    }

    private void Undo()
    {
        if (!VM.CanEdit || !VM.IsCurrentEditor(_calendar) || !_calendar.CanUndo) return;
        var key = _calendar.Undo();
        var page = key.Length == 0 ? _page : SetRule(key);
        _slotIndex = 0;
        if (_page == page) RenderPage();
        else { _retainLocation = true; Jump(page); }
    }

    private async Task EditTimeAsync(bool add)
    {
        var slots = Slots;
        string? time = add ? "08:00" : slots[_slotIndex].Time;
        var type = new ComboBox { Header = "触发方式", HorizontalAlignment = HorizontalAlignment.Stretch };
        type.Items.Add("定时启动");
        type.Items.Add("手动启动");
        type.SelectedIndex = time == null ? 1 : 0;
        var clock = new TimePicker
        {
            ClockIdentifier = "24HourClock", Time = TimeSpan.Parse(time ?? "08:00", CultureInfo.InvariantCulture),
            Visibility = Show(time != null), Header = "主控本地时间",
        };
        type.SelectionChanged += (_, _) => clock.Visibility = Show(type.SelectedIndex == 0);
        var result = await Ask(add ? "添加时段" : "修改时段", Stack(type, clock, Label("定时执行需要启用日历模式并保持程序运行。", 12, true)),
            "确定", add ? null : "删除时段");
        if (result == ContentDialogResult.Secondary && !add)
        {
            if (slots.Count == 1 && _page != DayTag) { await RestAsync(); return; }
            if (Yes(await DialogHelper.ShowMessageAsync("删除时段及其队列？", "任务库中的配置会保留。", "取消", "删除")))
                Edit(list => list.RemoveAt(_slotIndex));
            return;
        }
        if (!Yes(result)) return;
        var next = type.SelectedIndex == 0 ? clock.Time.ToString(@"hh\:mm", CultureInfo.InvariantCulture) : null;
        if (slots.Where((_, n) => add || n != _slotIndex).Any(s => s.Time == next))
        {
            Inform("此时段已存在", "请在已有时段中添加通道。", InfoBarSeverity.Warning);
            return;
        }
        Edit(list =>
        {
            var selected = add ? new CalendarSlot() : list[_slotIndex];
            selected.Time = next;
            if (add) list.Add(selected);
            list.Sort((a,b) => string.CompareOrdinal(a.Time ?? "99", b.Time ?? "99"));
            _slotIndex = list.IndexOf(selected);
        });
    }

    private async Task RestAsync()
    {
        if (Yes(await DialogHelper.ShowMessageAsync($"将{RuleName(Key)}设为休息？", "移除这一天的全部时段，保留任务库。", "取消", "当天休息")))
            Edit(list => list.Clear());
    }

    private async Task RestoreAsync()
    {
        var doc = _calendar.Document;
        var week = DailyCalendar.Weekday(_date);
        var source = _page == DateTag && doc.Week.ContainsKey(week) ? $"w{week}" : "daily";
        if (!Yes(await Ask("恢复继承 · " + RuleName(source), Summary(_calendar.Slots(source)), "恢复继承"))) return;
        _calendar.Restore(Key);
        _slotIndex = 0;
        RenderPage();
    }

    private async Task ReloadCalendarAsync()
    {
        if (_calendar.IsDirty && !Yes(await DialogHelper.ShowMessageAsync("放弃所有未保存排期？",
            "重新读取磁盘中的安排，未保存的编辑将丢失。", "取消", "放弃并刷新"))) return;
        await VM.ReloadCalendarAsync();
        if (!IsLoaded) return;
        _calendar = VM.CreateCalendarEditor();
        Notice.IsOpen = false;
        RenderPage();
    }

    private async Task SetModeAsync(bool active)
    {
        if (VM.IsRunning || _calendar.IsDirty)
        {
            Inform("暂时不能切换", "请等待任务结束并保存全部排期后再切换。");
            return;
        }
        if (!Yes(await DialogHelper.ShowMessageAsync(active ? "启用日历模式？" : "关闭日历自动运行？",
            active ? "后台运行时将自动触发已保存且获授权的定时时段。"
                : "停止后续定时触发，保留手动启动与日历安排。",
            "取消", "确认切换"))) return;
        await VM.SetCalendarModeAsync(_calendar, active);
        if (!IsLoaded) return;
        RenderPage();
    }

    private StackPanel Summary(List<CalendarSlot> slots)
    {
        var body = Stack();
        if (slots.Count == 0) body.Children.Add(Label("无执行时段"));
        foreach (var slot in slots)
        {
            body.Children.Add(Label(slot.Time ?? "手动启动", 16, bold: true));
            foreach (var q in slot.Queues)
            {
                var names = q.Entries.Select(entry => (entry.Enabled ? "" : "已停用 · ") + EntryName(entry));
                body.Children.Add(new TextBlock
                {
                    Text = $"{ChannelName(q.ChannelId)}{(q.Enabled ? "" : "（停用）")}　{string.Join(" → ", names)}",
                    TextWrapping = TextWrapping.Wrap,
                });
            }
            body.Children.Add(new TextBlock
            {
                Text = VM.PreviewCalendarSlot(_calendar.Document, slot), TextWrapping = TextWrapping.Wrap,
                FontSize = 12, Foreground = UiBrush("YomoriTextSecondaryBrush"), Margin = new Thickness(0, 0, 0, 10),
            });
        }
        return body;
    }

    private static string NextTime(CalendarDocument doc)
    {
        var now = DateTime.Now;
        var day = DateOnly.FromDateTime(now);
        // 一周内的所有星期都有独立覆盖时，仍要检查以后指定的日期。
        var last = day.AddDays(7 + doc.Days.Count);
        var dates = Enumerable.Range(0, last.DayNumber - day.DayNumber + 1).Select(day.AddDays)
            .Concat(doc.Days.Keys.Select(k => DateOnly.ParseExact(k, "yyyy-MM-dd", CultureInfo.InvariantCulture))
                .Where(d => d > last).OrderBy(d => d));
        foreach (var date in dates)
        {
            var key = DailyCalendar.Key(date);
            foreach (var slot in doc.Resolve(date).Where(s => s.Time != null).OrderBy(s => s.Time, StringComparer.Ordinal))
            {
                if (!TimeOnly.TryParseExact(slot.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                    || date.ToDateTime(time) <= now) continue;
                if (slot.Queues.Any(q => q.Enabled && q.Entries.Any(x => x.Enabled && x.TaskId.Length > 0) &&
                    !doc.Runs.Any(r => r.Day == key && (r.SlotId == "*" || r.ChannelId == "*" ||
                        r.SlotId == slot.Id && r.ChannelId == q.ChannelId))))
                    return $"下个定时时段　{date:yyyy-MM-dd} {slot.Time}";
            }
        }
        return "没有待触发的定时时段";
    }

    private async Task PreviewAsync()
    {
        var preview = Summary(Slots);
        preview.Children.Insert(0, Label(NextTime(_calendar.Document), 13, true));
        await DialogHelper.ShowAsync(new ContentDialog
        {
            Title = "预览 · " + RuleName(Key),
            Content = new ScrollViewer { Content = preview, MaxHeight = 420 },
            CloseButtonText = "关闭",
        });
    }

    private async Task<bool> SaveCalendarAsync()
    {
        if (!_calendar.IsDirty) return true;
        var panel = Stack();
        var doc = _calendar.Document;
        var saved = VM.ReadCalendar();
        var todayKey = DailyCalendar.Key(Today);
        var ran = saved.Runs.Where(x => x.Day == todayKey).ToArray();
        panel.Children.Add(new TextBlock
        {
            Text = $"当前有 {doc.Week.Count} 个星期和 {doc.Days.Count} 个日期使用独立安排。保存不会立即执行。",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(Label(NextTime(doc), 13, true));
        if (ran.Length > 0) panel.Children.Add(new TextBlock
        {
            Text = $"今天已登记 {ran.Length} 次派发，再次启动会按保存后的安排执行；历史记录仍可查看。",
            TextWrapping = TextWrapping.Wrap,
        });
        void Compare(string name, List<CalendarSlot>? before, List<CalendarSlot>? after)
        {
            if (JsonSerializer.Serialize(before) == JsonSerializer.Serialize(after)) return;
            panel.Children.Add(Label(name, 15, bold: true));
            panel.Children.Add(after == null ? Label("恢复继承", 13, true) : Summary(after));
        }
        Compare("每日循环", saved.Daily, doc.Daily);
        foreach (var w in saved.Week.Keys.Union(doc.Week.Keys).OrderBy(k => k))
            Compare(RuleName("w" + w), saved.Week.GetValueOrDefault(w), doc.Week.GetValueOrDefault(w));
        foreach (var d in saved.Days.Keys.Union(doc.Days.Keys).OrderBy(k => k))
            Compare(d, saved.Days.GetValueOrDefault(d), doc.Days.GetValueOrDefault(d));
        if (JsonSerializer.Serialize(saved.Bindings) != JsonSerializer.Serialize(doc.Bindings))
            panel.Children.Add(Label("包含通道环境覆盖修改", 13, true));
        if (!Yes(await Ask("保存全部排期修改", panel, "确认保存"))) return false;
        await VM.SaveCalendarAsync(_calendar);
        if (!IsLoaded) return false;
        RenderPage();
        if (_calendar.IsDirty)
        {
            Inform("仍有未保存的修改", "保存期间的排期调整已保留，请再次核对。", InfoBarSeverity.Warning);
            return false;
        }
        Inform("排期已保存", _calendar.Document.CalendarMode ? "下次触发时使用新安排。" : "开启日历模式后才会执行。", InfoBarSeverity.Success);
        return true;
    }

    private async Task StartAsync(string? channel)
    {
        if (!IsToday || !_calendar.Document.CalendarMode || _calendar.IsDirty)
        {
            Inform("尚未启动", "请先保存安排、开启日历模式并选择今天。");
            return;
        }
        var revision = _calendar.Document.Revision;
        var current = VM.ReadCalendar();
        if (current.Revision != revision)
        {
            _calendar = VM.CreateCalendarEditor();
            RenderPage();
            Inform("安排已变化", "已刷新到最新版本。请核对时段、任务和通道后重新启动。", InfoBarSeverity.Warning);
            return;
        }
        var slot = Slots[_slotIndex];
        var preview = await VM.CheckCalendarSlotAsync(current, slot, _date, channelId: channel);
        if (preview.ReadyChannels == 0)
        {
            Inform("尚未启动", preview.Message);
            return;
        }
        var runnable = slot.Queues
            .Where(q => q.Enabled && (channel == null ||
                string.Equals(TaskScopePlanner.NormalizeId(q.ChannelId), TaskScopePlanner.NormalizeId(channel),
                    StringComparison.OrdinalIgnoreCase)))
            .Select(q => TaskScopePlanner.NormalizeId(q.ChannelId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(id => !preview.Blocked.ContainsKey(id))
            .Select(ChannelName)
            .ToList();
        if (!Yes(await Ask($"启动今天的{slot.Time ?? "手动时段"} · {string.Join("、", runnable)}",
            new TextBlock { Text = preview.Message, TextWrapping = TextWrapping.Wrap }, "确认启动"))) return;
        var message = await VM.StartCalendarSlotAsync(_date, slot.Id, revision, channel);
        _calendar = VM.CreateCalendarEditor();
        RenderPage();
        Inform("今日安排", message);
    }
}
