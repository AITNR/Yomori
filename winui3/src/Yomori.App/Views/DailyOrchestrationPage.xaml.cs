using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class DailyOrchestrationPage : Page
{
    private enum PlanScope { Date, Weekly, Daily }
    private readonly ViewMotion _boardMotion = new();

    private static MainViewModel VM => App.ViewModel;
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private static DateOnly Today => DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local);
    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(20) };
    private readonly ObservableCollection<PlanChannelRow> _rows = new();
    private readonly List<DailySchedule> _undo = new();
    private readonly HashSet<string> _collapsed = new(Ids);
    private DailyPlanDocument _document = new();
    private DailySchedule _original = new();
    private DailySchedule _draft = new();
    private PlanScope _scope;
    private DateOnly _day = Today;
    private DateOnly _lastToday;
    private bool _ready, _sync, _busy, _conflict;
    private int Weekday => DailyCalendar.Weekday(_day);
    private string WeekName => DailyCalendar.WeekNames[Weekday];
    private string Key => DailyCalendar.Key(_day);
    private bool Single => _scope == PlanScope.Date;
    private bool History => Single && _day < Today;
    private bool Dirty => !_draft.SameAs(_original);
    private bool Unifying => _scope == PlanScope.Daily && !_document.RepeatsDaily();
    private bool Editable => _ready && !History && !_conflict;
    private bool CanSave => Editable && (Dirty || Unifying);
    private string Target => _scope switch
    {
        PlanScope.Daily => "每日循环",
        PlanScope.Weekly => $"每{WeekName}的模板",
        _ => $"{_day:M月d日}（{WeekName}）"
    };

    public DailyOrchestrationPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        Calendar.DateFormat = "{year.full}年{month.integer}月{day.integer}日";
        BaseDay.ItemsSource = DailyCalendar.WeekNames.Select(name => $"从{name}模板开始").ToList();
        ChannelCards.ItemsSource = _rows;
        for (var i = 0; i < 7; i++)
            WeekStrip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _clock.Tick += (_, _) =>
        {
            if (_busy || !_ready || _lastToday == Today) return;
            _lastToday = Today;
            if (!Dirty) ReadCurrent();
            else
            {
                Render();
                if (History) Inform("日期已切换", "昨天的草稿已保留供查看，历史日期不能再保存。");
            }
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        _lastToday = Today;
        _clock.Start();
        ReadCurrent(keepDraft: Dirty);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _clock.Stop();
        _boardMotion.Stop();
        CancelDrag();
    }

    private void OnLayoutChanged(object sender, SizeChangedEventArgs args)
    {
        var compact = args.NewSize.Width < 600;
        LayoutRoot.Padding = compact ? new Thickness(10, 6, 10, 10) : new Thickness(22, 8, 22, 16);
        TitleGroup.Visibility = Show(!compact);
        LayoutRoot.RowSpacing = args.NewSize.Height < 460 ? 5 : 10;
    }

    private void ReadCurrent(bool keepDraft = false, PlanScope? nextScope = null, DateOnly? nextDate = null)
    {
        try
        {
            var saved = VM.DailyPlans.Read();
            if (!VM.EnsureDailyTaskIds())
                throw new InvalidOperationException("无法保存脚本标识，请检查配置文件权限后重试。");
            _ready = true;
            _conflict = keepDraft && saved.Revision != _document.Revision;
            Notice.IsOpen = false;
            if (!keepDraft)
            {
                _scope = nextScope ?? _scope;
                _day = nextDate ?? _day;
                _document = saved;
                _original = Single ? saved.ForDisplay(_day, Today) : saved.Week[Weekday].Copy();
                _draft = _original.Copy();
                _undo.Clear();
                BoardScroll.ChangeView(null, 0, null, true);
            }
            else if (!_conflict) _document = saved;
            Render();
            if (_conflict) Inform("编排已变化", "当前草稿已保留。核对后请重新读取。");
        }
        catch (Exception error)
        {
            FailureLog.Write("daily-plan.read", error);
            _ready = false;
            SyncInputs();
            _rows.Clear();
            UpdateFooter();
            Inform("无法读取编排", error.Message + " 请检查文件后重新读取，原安排未被覆盖。");
        }
    }

    private void SyncInputs()
    {
        _sync = true;
        try
        {
            Scope.SelectedIndex = (int)_scope;
            Calendar.Date = new DateTimeOffset(_day.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Local));
            BaseDay.SelectedIndex = Weekday;
        }
        finally { _sync = false; }
    }

    private void Render()
    {
        CancelDrag();
        SyncInputs();
        WeekPanel.Visibility = Show(_scope != PlanScope.Daily);
        DateTools.Visibility = Show(Single);
        BaseDay.Visibility = Show(Unifying);
        RestoreButton.Visibility = Show(Single && Editable && _document.Days.ContainsKey(Key));
        RefreshStrip();
        BuildChannels();
        UpdateFooter();
    }

    private void RefreshStrip()
    {
        WeekStrip.Children.Clear();
        if (_scope == PlanScope.Daily) return;
        var monday = _day.AddDays(-Weekday);
        for (var i = 0; i < 7; i++)
        {
            var date = monday.AddDays(i);
            var selected = i == Weekday;
            var today = Single && date == Today;
            var exception = Single && _document.Days.ContainsKey(DailyCalendar.Key(date));
            var plan = selected ? _draft : Single ? _document.ForDisplay(date, Today) : _document.Week[i];
            var (channels, scripts) = Count(plan);
            var name = DailyCalendar.WeekNames[i];
            var stack = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(new TextBlock
            {
                Text = (today ? "今天" : name) + (exception ? " •" : ""),
                FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Opacity = selected ? 1 : 0.78,
            });
            stack.Children.Add(new TextBlock
            {
                Text = Single ? date.ToString("M/d", System.Globalization.CultureInfo.InvariantCulture) :
                    scripts == 0 ? "空" : $"{scripts} 项",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = Single ? 16 : 14,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            var button = new Button
            {
                Content = stack, Tag = i, CornerRadius = new CornerRadius(11), Padding = new Thickness(0, 5, 0, 5),
                Style = (Style)Resources[selected ? "SelectedDayStyle" : "OtherDayStyle"],
                HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0,
            };
            var label = (Single ? $"{date:M月d日} " : "") + name +
                (exception ? "，单日安排" : "") + $"，{channels} 条通道，{scripts} 个脚本";
            ToolTipService.SetToolTip(button, label);
            AutomationProperties.SetName(button, label + (selected ? "，已选择" : ""));
            AutomationProperties.SetAutomationId(button, "BoardDay" + i);
            button.Click += OnWeekDay;
            Grid.SetColumn(button, i);
            WeekStrip.Children.Add(button);
        }
    }

    private static (int Channels, int Scripts) Count(DailySchedule plan)
    {
        var enabled = plan.Channels.Where(c => c.Enabled).ToList();
        return (enabled.Count, enabled.Sum(c => c.TaskIds.Count));
    }

    private string DescribeSource()
    {
        if (Unifying) return "保存后七天都按这份安排执行，保留单日设置。";
        if (_scope == PlanScope.Daily) return "每天使用同一份安排，单独设置的日期除外。";
        if (_scope == PlanScope.Weekly) return $"每{WeekName}重复   ·   只修改{WeekName}模板，单日设置优先";
        if (History && _document.Runs.ContainsKey(Key)) return "历史只读   ·   当天派发快照";
        var origin = _document.Days.ContainsKey(Key) ? "已单独设置" :
            _document.RepeatsDaily() ? "继承每日循环" : $"继承{WeekName}模板";
        if (History) return $"历史只读   ·   无派发记录，按当前安排显示（{origin}）";
        if (Dirty) return $"只修改{_day:M月d日}   ·   {origin}";
        return $"{WeekName}   ·   {origin}";
    }

    private void UpdateFooter()
    {
        SourceLabel.Text = DescribeSource();
        var (channels, scripts) = Count(_draft);
        Counts.Text = $"已启用 {channels} 条通道   ·   {scripts} 个脚本";
        var claimed = Single && _document.Runs.ContainsKey(Key);
        SaveState.Text = !_ready ? "读取失败" : _conflict ? "安排已变化，请重新读取" :
            History ? "历史只读" : Dirty ? "有未保存的修改" : Unifying ? "保存将统一七天模板" :
            claimed ? "当天已派发，编辑不影响本轮" : "已保存";
        SaveLabel.Text = _scope switch
        {
            PlanScope.Daily => "保存每日循环",
            PlanScope.Weekly => $"保存{WeekName}模板",
            _ => "只保存这天",
        };
        SaveButton.IsEnabled = CanSave;
        UndoButton.IsEnabled = Editable && _undo.Count > 0;
        RunButton.Visibility = Show(Single && _day == Today);
        RunButton.IsEnabled = Editable && !Dirty && !claimed;
        ToolTipService.SetToolTip(RunButton, claimed ? "今天已经派发" : Dirty ? "请先保存今天的修改" : "查看今天可运行的通道并确认");
    }

    private ContentDialog Dialog(string title, object content, string primary, string close = "取消") =>
        new()
        {
            XamlRoot = XamlRoot, Style = (Style)Resources["PlanDialog"], RequestedTheme = ActualTheme,
            Title = title, Content = content, PrimaryButtonText = primary, CloseButtonText = close,
        };

    private void Inform(string title, string message, InfoBarSeverity severity = InfoBarSeverity.Warning)
    {
        Notice.Title = title;
        Notice.Message = message;
        Notice.Severity = severity;
        Notice.IsOpen = true;
    }

    private void ReportConflict()
    {
        _conflict = true;
        Render();
        Inform("编排已变化", "当前草稿已保留，无法覆盖新版。请核对后点击右上角重新读取。");
    }

    private async Task WithDialog(Func<Task> action)
    {
        if (_busy || !IsLoaded) return;
        _busy = true;
        CancelDrag();
        try { await action(); }
        catch (Exception error)
        {
            FailureLog.Write("daily-plan.edit", error);
            Inform("操作未完成", error.Message + " 请检查编排文件或重新读取。");
        }
        finally { _busy = false; }
    }

    private Task SwitchTo(PlanScope scope, DateOnly date, bool refresh = false)
    {
        if (!refresh && _scope == scope && _day == date) return Task.CompletedTask;
        if (_busy || Dirty) SyncInputs();
        return WithDialog(async () =>
        {
            if (Dirty)
            {
                var dialog = Dialog("保留这次修改？", $"{Target} 有未保存的修改。", CanSave ? "保存并继续" : "");
                dialog.SecondaryButtonText = "放弃修改";
                var result = await DialogHelper.ShowAsync(dialog);
                if (result == ContentDialogResult.None || !IsLoaded) return;
                if (result == ContentDialogResult.Primary && !await SaveAsync()) return;
            }
            ReadCurrent(nextScope: scope, nextDate: date);
            if (_ready && !refresh) _boardMotion.Show(ChannelCards);
        });
    }

    private async void OnScopeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_sync && IsLoaded && Scope.SelectedIndex >= 0)
            await SwitchTo((PlanScope)Scope.SelectedIndex, _day);
    }

    private async void OnBaseChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_sync && IsLoaded && BaseDay.SelectedIndex >= 0)
            await SwitchTo(_scope, _day.AddDays(BaseDay.SelectedIndex - Weekday));
    }

    private async void OnCalendarChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (_sync || !IsLoaded) return;
        if (args.NewDate is { } selected) await SwitchTo(_scope, DateOnly.FromDateTime(selected.Date));
        else SyncInputs();
    }

    private async void OnWeekDay(object sender, RoutedEventArgs e) =>
        await SwitchTo(_scope, _day.AddDays((int)((Button)sender).Tag - Weekday));

    private async void OnPrevious(object sender, RoutedEventArgs e) => await SwitchTo(_scope, _day.AddDays(-7));
    private async void OnNext(object sender, RoutedEventArgs e) => await SwitchTo(_scope, _day.AddDays(7));
    private async void OnToday(object sender, RoutedEventArgs e) => await SwitchTo(PlanScope.Date, Today);
    private async void OnRefresh(object sender, RoutedEventArgs e) => await SwitchTo(_scope, _day, refresh: true);
    private async void OnSave(object sender, RoutedEventArgs e) => await WithDialog(SaveAsync);

    private async Task<bool> SaveAsync()
    {
        if (!CanSave) return false;
        if (Unifying)
        {
            var confirm = Dialog("统一七天的安排？", "周一至周日的模板目前不同。全部替换为当前队列后，每天将重复这份安排。已单独设置的日期和派发记录会保留。", "替换七天模板");
            if (await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || !IsLoaded) return false;
        }
        var store = VM.DailyPlans;
        var rev = _document.Revision;
        var ok = _scope switch
        {
            PlanScope.Daily => store.SaveEveryDay(_draft, rev),
            PlanScope.Weekly => store.SaveWeekday(Weekday, _draft, rev),
            _ => store.SaveDay(_day, _draft, rev, Today),
        };
        if (!ok)
        {
            if (History) Inform("日期已切换", "不能保存过去的日期。");
            else ReportConflict();
            return false;
        }
        _original = _draft.Copy();
        _undo.Clear();
        _document = store.Read();
        if (_document.Revision != rev + 1) { ReportConflict(); return false; }
        Notice.IsOpen = false;
        Render();
        return _ready && !_conflict;
    }

    private async void OnRestore(object sender, RoutedEventArgs e) => await WithDialog(async () =>
    {
        if (!Single || !Editable) return;
        var source = _document.RepeatsDaily() ? "每日循环" : $"{WeekName}模板";
        var confirm = Dialog("恢复继承？", $"移除{Target}的单独设置和当前草稿，重新跟随{source}。已派发的任务不受影响。", "恢复继承");
        if (await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || !IsLoaded) return;
        if (!VM.DailyPlans.RestoreDay(_day, _document.Revision, Today)) { ReportConflict(); return; }
        ReadCurrent();
    });

    private async void OnPreview(object sender, RoutedEventArgs args) => await WithDialog(async () =>
    {
        if (!Single || _day != Today || Dirty || !Editable) return;
        var saved = VM.DailyPlans.Read();
        if (saved.Revision != _document.Revision) { ReportConflict(); return; }
        if (saved.Runs.ContainsKey(Key)) { ReadCurrent(); return; }
        var preview = VM.PreviewDailyPlan(saved.Resolve(_day));
        var message = preview.Lines.Count == 0 ? "还没有启用通道。请先添加脚本并打开对应通道。" :
            string.Join("\n\n", preview.Lines.Select(line => line.Describe()));
        var ready = preview.Ready.Channels.Count;
        var check = Dialog($"今天可运行 {ready} 条通道", new ScrollViewer
        {
            MaxHeight = Math.Max(100, XamlRoot.Size.Height - 300),
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
        }, ready == 0 ? "" : "确认运行", "返回");
        if (await DialogHelper.ShowAsync(check) != ContentDialogResult.Primary || !IsLoaded) return;
        IsEnabled = false;
        try
        {
            var result = await VM.StartDailyPlanAsync(_day, saved.Revision);
            ReadCurrent();
            if (_ready) Inform("手动运行", result, InfoBarSeverity.Informational);
        }
        finally { IsEnabled = true; }
    });

    private static bool Pressed(VirtualKey key) => Microsoft.UI.Input.InputKeyboardSource
        .GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private async void OnShortcut(object sender, KeyRoutedEventArgs args)
    {
        if (_busy) return;
        if (args.Key == VirtualKey.Escape && _grip != null) { CancelDrag(); args.Handled = true; return; }
        if (!Pressed(VirtualKey.Control)) return;
        if (args.Key == VirtualKey.S)
        {
            args.Handled = true;
            await WithDialog(SaveAsync);
        }
        else if (args.Key == VirtualKey.Z)
        {
            args.Handled = true;
            Undo();
        }
    }
}
