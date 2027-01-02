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

namespace Yomori.Views;

public sealed partial class DailyOrchestrationPage
{
    private sealed record SlotSource(CalendarEditor Editor, long Generation, long Revision, DateOnly Day,
        string Rule, string Origin, int Index, string Id, string? Time);

    private void RenderSlotActions(IReadOnlyList<CalendarSlot> slots)
    {
        if (_editor is null || slots.ElementAtOrDefault(_slotIndex) is not { } slot) return;
        var source = new SlotSource(_editor, _loadGeneration, _document.Revision, _day, RuleKey,
            _editor.SourceKey(RuleKey), _slotIndex, slot.Id, slot.Time);
        Add("时段上移", "BoardSlotMoveUp", Symbol.Back, _slotIndex > 0, () => MoveSlotAsync(source, -1));
        Add("时段下移", "BoardSlotMoveDown", Symbol.Forward, _slotIndex + 1 < slots.Count, () => MoveSlotAsync(source, 1));
        Add("复制时段", "BoardSlotCopy", Symbol.Copy, true, () => CopySlotAsync(source));

        void Add(string name, string id, Symbol icon, bool available, Func<Task> action)
        {
            var button = new Button
            {
                Style = (Style)Resources["QuietAction"], Content = new SymbolIcon(icon),
                VerticalAlignment = VerticalAlignment.Center, IsEnabled = available && Editable,
            };
            ToolTipService.SetToolTip(button, name);
            AutomationProperties.SetName(button, name);
            AutomationProperties.SetAutomationId(button, id);
            button.Click += async (_, _) => await WithDialog(action);
            SlotStrip.Children.Add(button);
        }
    }

    private CalendarSlot? CurrentSlotForEdit(SlotSource source)
    {
        if (!IsLoaded || _loadGeneration != source.Generation || !ReferenceEquals(_editor, source.Editor)) return null;
        var slots = CurrentSlots();
        if (Editable && source.Editor.Document.Revision == source.Revision && _day == source.Day &&
            RuleKey == source.Rule && source.Editor.SourceKey(source.Rule) == source.Origin &&
            _slotIndex == source.Index && slots.ElementAtOrDefault(source.Index) is { } slot &&
            slot.Id == source.Id && slot.Time == source.Time && slots.Count(s => Ids.Equals(s.Id, source.Id)) == 1)
            return slot;
        Inform("无法调整时段", "当前安排已变化或暂时只读。请核对后重新选择时段。");
        return null;
    }

    private async Task MoveSlotAsync(SlotSource source, int delta)
    {
        if (CurrentSlotForEdit(source) is null) return;
        var focus = CaptureSelectorFocus();
        if (source.Rule != source.Origin)
        {
            var confirm = Dialog("单独调整时段顺序？", $"{Target}将保留当前所有时段，保存后不再跟随上级安排。", "调整顺序");
            confirm.DefaultButton = ContentDialogButton.Close;
            if (await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary ||
                CurrentSlotForEdit(source) is null) return;
        }
        var to = source.Index + delta;
        if (!source.Editor.TryEdit(source.Rule, list =>
        {
            if (to < 0 || to >= list.Count || list[source.Index].Id != source.Id) return false;
            var moving = list[source.Index];
            list.RemoveAt(source.Index);
            list.Insert(to, moving);
            return true;
        })) return;
        _document = source.Editor.Document;
        _slotIndex = to;
        Notice.IsOpen = false;
        Render();
        RestoreSelectorFocus(focus);
    }

    private sealed record SlotCopyTarget(string Rule, string? Time, bool Inherited);

    private async Task CopySlotAsync(SlotSource source)
    {
        if (CurrentSlotForEdit(source) is null) return;
        var focus = CaptureSelectorFocus();
        var target = await ChooseSlotCopyAsync(source);
        if (target is null || CurrentSlotForEdit(source) is not { } original) return;
        if (!TryParseRoute(RouteForRule(target.Rule), out var scope, out var day) ||
            (scope == PlanScope.Date && day < Today) || (target.Rule != source.Rule && Dirty) ||
            source.Editor.IsInherited(target.Rule) != target.Inherited)
        {
            Inform("未复制时段", "目标规则或日期已变化，请核对当前草稿后重试。");
            return;
        }
        var copy = original.Copy();
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Time = target.Time;
        if (!source.Editor.TryEdit(target.Rule, list =>
        {
            // TryEdit supplies effective slots. Only a different inherited target starts empty.
            if (target.Inherited && target.Rule != source.Rule) list.Clear();
            if (list.Any(s => s.Time == copy.Time)) return false;
            list.Add(copy);
            return true;
        })) return;
        _document = source.Editor.Document;
        if (target.Rule != source.Rule)
        {
            _scope = scope;
            _day = day;
        }
        _slotIndex = CurrentSlots().FindIndex(s => s.Id == copy.Id);
        Notice.IsOpen = false;
        Render();
        RestoreSelectorFocus(focus);
    }

    private async Task<SlotCopyTarget?> ChooseSlotCopyAsync(SlotSource source)
    {
        var rule = new ComboBox
        {
            Header = "复制到", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "每日循环" }.Concat(DailyCalendar.WeekNames.Select(name => $"每{name}模板"))
                .Append("指定日期").ToArray(),
            SelectedIndex = Single ? 8 : _scope == PlanScope.Daily ? 0 : Weekday + 1,
        };
        var date = new CalendarDatePicker
        {
            MinDate = new DateTimeOffset(Today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local)),
            Date = new DateTimeOffset((Single ? _day : Today).ToDateTime(new TimeOnly(12, 0), DateTimeKind.Local)),
            DateFormat = Calendar.DateFormat, FirstDayOfWeek = Calendar.FirstDayOfWeek,
        };
        var trigger = new ComboBox
        {
            Header = "副本触发方式", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "定时启动", "手动启动" }, SelectedIndex = source.Time is null ? 1 : 0,
        };
        var clock = new TimePicker
        {
            ClockIdentifier = "24HourClock", Header = "主控本地时间",
            Time = TimeSpan.Parse(source.Time ?? "08:00", CultureInfo.InvariantCulture),
        };
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock
        {
            Text = $"复制{Target}的「{source.Time ?? "手动启动"}」及全部通道队列，沿用原任务。",
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(rule);
        body.Children.Add(date);
        body.Children.Add(trigger);
        body.Children.Add(clock);
        body.Children.Add(hint);
        var dialog = Dialog("复制时段", body, "确认复制");
        dialog.DefaultButton = ContentDialogButton.Close;
        AutomationProperties.SetAutomationId(rule, "BoardCopySlotRule");
        AutomationProperties.SetAutomationId(date, "BoardCopySlotDate");
        AutomationProperties.SetName(date, "目标日期");
        AutomationProperties.SetAutomationId(trigger, "BoardCopySlotTrigger");
        AutomationProperties.SetAutomationId(clock, "BoardCopySlotTime");
        SlotCopyTarget? choice = null;
        rule.SelectionChanged += (_, _) => Refresh();
        date.DateChanged += (_, _) => Refresh();
        trigger.SelectionChanged += (_, _) => Refresh();
        clock.TimeChanged += (_, _) => Refresh();
        Refresh();
        return await DialogHelper.ShowAsync(dialog) == ContentDialogResult.Primary ? choice : null;

        void Refresh()
        {
            date.Visibility = Show(rule.SelectedIndex == 8);
            clock.Visibility = Show(trigger.SelectedIndex == 0);
            dialog.IsPrimaryButtonEnabled = false;
            choice = null;
            var key = rule.SelectedIndex switch
            {
                0 => "daily",
                >= 1 and <= 7 => "w" + (rule.SelectedIndex - 1).ToString(CultureInfo.InvariantCulture),
                8 when date.Date is { } value && DateOnly.FromDateTime(value.Date) >= Today =>
                    DailyCalendar.Key(DateOnly.FromDateTime(value.Date)),
                _ => null,
            };
            if (key is null) { hint.Text = "请选择今天或以后的日期。"; return; }
            if (trigger.SelectedIndex is not (0 or 1)) { hint.Text = "请选择副本触发方式。"; return; }
            if (key != source.Rule && source.Editor.IsDirty)
            {
                hint.Text = "跨规则复制前，请先保存或撤销当前修改。";
                return;
            }
            var inherited = source.Editor.IsInherited(key);
            var slots = source.Editor.Slots(key);
            var time = trigger.SelectedIndex == 0 ? clock.Time.ToString(@"hh\:mm", CultureInfo.InvariantCulture) : null;
            if (inherited && key != source.Rule)
                hint.Text = "目标正在继承上级安排。复制后将停止继承，只保留此次复制的时段。";
            else if (slots.Any(s => s.Time == time))
            {
                hint.Text = time is null ? "目标已有手动时段，请选择定时启动。" : "目标已有这个时刻，请选择其他时刻。";
                return;
            }
            else if (inherited) hint.Text = "复制后将停止继承，保留当前全部时段并追加副本。";
            else if (key != "daily" && slots.Count == 0) hint.Text = "目标是休息日。复制后将恢复安排。";
            else hint.Text = "副本将追加到目标规则末尾。保存后生效。";
            choice = new SlotCopyTarget(key, time, inherited);
            dialog.IsPrimaryButtonEnabled = true;
        }
    }
}
