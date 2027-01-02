using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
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

public sealed partial class DailyOrchestrationPage : Page, ITaskDraftPage
{
    private enum PlanScope { Date, Weekly, Daily }

    private static ICalendarPage VM => App.Calendar;
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private static DateOnly Today => DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local);
    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(20) };
    private readonly ObservableCollection<PlanChannelRow> _rows = new();
    private readonly HashSet<string> _collapsed = new(Ids);
    private CalendarEditor? _editor;
    private CalendarDocument _document = new();
    private int _slotIndex;
    private PlanScope _scope;
    private DateOnly _day = Today;
    private DateOnly _lastToday;
    private bool _ready, _sync, _busy, _conflict, _calendarRefreshPending;
    private long _loadGeneration;
    private string? _pendingRoute;
    private int Weekday => DailyCalendar.Weekday(_day);
    private string WeekName => DailyCalendar.WeekNames[Weekday];
    private string Key => DailyCalendar.Key(_day);
    private string RuleKey => _scope switch
    {
        PlanScope.Daily => "daily",
        PlanScope.Weekly => "w" + Weekday.ToString(CultureInfo.InvariantCulture),
        _ => Key,
    };
    private bool Single => _scope == PlanScope.Date;
    private bool History => Single && _day < Today;
    private bool Dirty => _editor?.IsDirty == true;
    private bool Editable => _ready && !History && !_conflict && VM.CanEdit &&
        _editor != null && VM.IsCurrentEditor(_editor);
    private bool CanSave => Editable && Dirty;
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

    internal const string RuleRoutePrefix = "calendar-rule:";
    internal static string RouteForRule(string key) => RuleRoutePrefix + key;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var route = e.Parameter as string;
        if (string.IsNullOrWhiteSpace(route))
        {
            _pendingRoute = null;
            return;
        }
        if (IsLoaded)
        {
            if (TryParseRoute(route, out var scope, out var day))
            {
                if (_ready) _ = SwitchTo(scope, day, animate: false);
                else { _scope = scope; _day = day; ReadCurrent(); }
            }
            return;
        }
        _pendingRoute = route;
    }

    private static bool TryParseRoute(string? route, out PlanScope scope, out DateOnly day)
    {
        scope = PlanScope.Date;
        day = Today;
        if (string.IsNullOrWhiteSpace(route)) return false;
        if (route.StartsWith(RuleRoutePrefix, StringComparison.Ordinal))
        {
            var key = route[RuleRoutePrefix.Length..].Trim();
            if (key.Equals("daily", StringComparison.OrdinalIgnoreCase))
            {
                scope = PlanScope.Daily;
                return true;
            }
            if (key.Length == 2 && (key[0] == 'w' || key[0] == 'W') && key[1] >= '0' && key[1] <= '6')
            {
                scope = PlanScope.Weekly;
                var weekday = DailyCalendar.Weekday(Today);
                day = Today.AddDays(key[1] - '0' - weekday);
                return true;
            }
            if (DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsed))
            {
                scope = PlanScope.Date;
                day = parsed;
                return true;
            }
            return false;
        }
        if (string.Equals(route, "date-orchestration", StringComparison.Ordinal))
        {
            scope = PlanScope.Date;
            day = Today;
            return true;
        }
        if (string.Equals(route, "weekly-orchestration", StringComparison.Ordinal))
        {
            scope = PlanScope.Weekly;
            day = Today;
            return true;
        }
        return false;
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        ++_loadGeneration;
        VM.SessionsChanged -= OnHostCalendarChanged;
        VM.SessionsChanged += OnHostCalendarChanged;
        _lastToday = Today;
        _clock.Start();
        SubscribeMotionPreferences();
        var routeBlocked = false;
        if (TryParseRoute(_pendingRoute, out var scope, out var day))
        {
            if (!Dirty)
            {
                _scope = scope;
                _day = day;
            }
            else if (_scope != scope || _day != day)
            {
                routeBlocked = true;
            }
        }
        _pendingRoute = null;
        ReadCurrent(keepDraft: Dirty);
        if (routeBlocked) Inform("保留当前修改", "当前草稿尚未保存，未切换指定的日期安排。");
    }

    private void OnHostCalendarChanged(object? sender, EventArgs e)
    {
        if (!IsLoaded) return;
        if (_busy) { _calendarRefreshPending = true; return; }
        if (_drag != null && Editable) return;
        if (!VM.CalendarReady)
        {
            if (_ready) Render();
            else UpdateFooter();
            return;
        }
        if (!_ready || _editor == null || !VM.IsCurrentEditor(_editor))
        {
            ReadCurrent(keepDraft: Dirty, preserveSlot: true);
            return;
        }
        _conflict = false;
        _document = _editor.Document;
        _document.Runs = VM.ReadCalendar().Runs;
        Render();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        ++_loadGeneration;
        _calendarRefreshPending = false;
        VM.SessionsChanged -= OnHostCalendarChanged;
        VM.TrackTaskDraft("calendar", false);
        _clock.Stop();
        UnsubscribeMotionPreferences();
        ResetBoardMotion();
        CancelDrag();
    }

    private void OnLayoutChanged(object sender, SizeChangedEventArgs args)
    {
        CancelDrag();
        var compact = args.NewSize.Width < 600;
        LayoutRoot.Padding = compact ? new Thickness(10, 6, 10, 10) : new Thickness(22, 8, 22, 16);
        TitleGroup.Visibility = Show(!compact);
        LayoutRoot.RowSpacing = args.NewSize.Height < 460 ? 5 : 10;
    }

    private void ReadCurrent(bool keepDraft = false, PlanScope? nextScope = null, DateOnly? nextDate = null, bool preserveSlot = false)
    {
        ResetBoardMotion();
        CancelDrag();
        try
        {
            var editor = VM.CreateCalendarEditor();
            var saved = editor.Document;
            _ready = true;
            _conflict = keepDraft && _editor is not null && !VM.IsCurrentEditor(_editor);
            Notice.IsOpen = false;
            if (!keepDraft)
            {
                _scope = nextScope ?? _scope;
                _day = nextDate ?? _day;
                _editor = editor;
                _document = saved;
                if (!preserveSlot) _slotIndex = 0;
                BoardScroll.ChangeView(null, 0, null, true);
            }
            else if (_editor != null)
            {
                _document = _editor.Document;
                if (!_conflict) _document.Runs = saved.Runs;
            }
            ClampSlotIndex();
            Render();
            if (_conflict) Inform("编排已变化", "当前草稿已保留。核对后请重新读取。");
        }
        catch (Exception error)
        {
            FailureLog.Write("daily-plan.read", error);
            if (_editor is not null && (keepDraft || !VM.CalendarReady))
            {
                _document = _editor.Document;
                _conflict = true;
                Render();
                Inform("无法读取编排", error.Message + " 当前草稿已保留，请修复文件后重试。");
                return;
            }
            _ready = false;
            _editor = null;
            _slotIndex = 0;
            SyncInputs();
            RenderPlanBar(new List<CalendarSlot>());
            _rows.Clear();
            UpdateFooter();

            Inform("无法读取编排", error.Message + " 请检查文件后重新读取，原安排未被覆盖。");
        }
    }

    private static List<CalendarSlot> SlotsFor(CalendarDocument document, PlanScope scope, DateOnly date)
    {
        var weekday = DailyCalendar.Weekday(date);
        List<CalendarSlot>? slots;
        if (scope == PlanScope.Daily) slots = document.Daily;
        else if (scope == PlanScope.Weekly)
            slots = document.Week is not null && document.Week.TryGetValue(weekday, out var weekSlots)
                ? weekSlots : document.Daily;
        else if (document.Days is not null && document.Days.TryGetValue(DailyCalendar.Key(date), out var daySlots))
            slots = daySlots;
        else if (document.Week is not null && document.Week.TryGetValue(weekday, out var fallbackWeek))
            slots = fallbackWeek;
        else slots = document.Daily;
        return (slots ?? new()).Where(slot => slot is not null).ToList();
    }

    private static (int Channels, int Scripts, int Waits) CountSlots(IEnumerable<CalendarSlot>? slots)
    {
        var list = (slots ?? Array.Empty<CalendarSlot>()).Where(slot => slot is not null).ToList();
        var enabledQueues = list.SelectMany(slot => slot.Queues ?? new())
            .Where(queue => queue is not null && queue.Enabled).ToList();
        var channels = enabledQueues.Select(queue => TaskScopePlanner.NormalizeId(queue.ChannelId))
            .Distinct(Ids).Count();
        var scripts = enabledQueues.Sum(queue => (queue.Entries ?? new())
            .Count(entry => entry is not null && entry.Enabled && !string.IsNullOrWhiteSpace(entry.TaskId)));
        var waits = enabledQueues.Sum(queue => (queue.Entries ?? new())
            .Count(entry => entry is not null && entry.Enabled && string.IsNullOrWhiteSpace(entry.TaskId)));
        return (channels, scripts, waits);
    }

    private static bool HasRuns(CalendarDocument document, string day) =>
        (document.Runs ?? new()).Any(run => run is not null &&
            string.Equals(run.Day, day, StringComparison.Ordinal));

    private void SyncInputs()
    {
        _sync = true;
        try
        {
            Scope.SelectedIndex = (int)_scope;
            Calendar.Date = new DateTimeOffset(_day.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Local));
            BaseDay.SelectedIndex = Weekday;
            CalendarModeSwitch.IsOn = _editor?.Document.CalendarMode == true;
        }
        finally { _sync = false; }
    }

    private void Render()
    {
        ResetBoardMotion();
        CancelDrag();
        SyncInputs();
        var slots = CurrentSlots();
        ClampSlotIndex();
        WeekPanel.Visibility = Show(_scope != PlanScope.Daily);
        DateTools.Visibility = Show(Single);
        BaseDay.Visibility = Visibility.Collapsed;
        RestoreButton.Visibility = Show(Single && Editable && _document.Days?.ContainsKey(Key) == true);
        RenderPlanBar(slots);
        RefreshStrip(slots);
        BuildChannels();
        UpdateFooter();

    }

    private void RefreshStrip(List<CalendarSlot>? selectedSlots = null)
    {
        WeekStrip.Children.Clear();
        if (_scope == PlanScope.Daily) return;
        var monday = _day.AddDays(-Weekday);
        for (var i = 0; i < 7; i++)
        {
            var date = monday.AddDays(i);
            var selected = i == Weekday;
            var today = Single && date == Today;
            var exception = Single && _document.Days?.ContainsKey(DailyCalendar.Key(date)) == true;
            var slots = selected ? selectedSlots ?? CurrentSlots() : SlotsFor(_document, _scope, date);
            var (channels, scripts, waits) = CountSlots(slots);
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
                    scripts == 0 ? (waits > 0 ? "仅等待" : "空") : $"{scripts} 项",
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

    private string DescribeSource()
    {
        if (_scope == PlanScope.Daily) return "每天使用同一份安排，单独设置的星期和日期除外。";
        if (_scope == PlanScope.Weekly) return $"每{WeekName}重复   ·   只修改{WeekName}模板，单日设置优先";
        if (History && HasRuns(_document, Key)) return "历史只读   ·   当天派发记录";
        var origin = _document.Days?.ContainsKey(Key) == true ? "已单独设置" :
            _document.Week?.ContainsKey(Weekday) == true ? $"继承{WeekName}模板" : "继承每日循环";
        if (History) return $"历史只读   ·   无派发记录，按当前安排显示（{origin}）";
        if (Dirty) return $"只修改{_day:M月d日}   ·   {origin}";
        return $"{WeekName}   ·   {origin}";
    }

    private void UpdateFooter()
    {
        SourceLabel.Text = DescribeSource();
        var (channels, scripts, _) = CountSlots(CurrentSlots());
        Counts.Text = $"已启用 {channels} 条通道   ·   {scripts} 个脚本";
        var claimed = Single && HasRuns(_document, Key);
        SaveState.Text = !VM.CalendarReady ? "后台未就绪，当前只读" :
            !_ready ? "读取失败" : _conflict ? "安排已变化，请重新读取" :
            History ? "历史只读" : Dirty ? "有未保存的修改" :
            claimed ? "已保存   ·   当天已有派发记录" : "已保存";
        SaveLabel.Text = _scope switch
        {
            PlanScope.Daily => "保存每日循环",
            PlanScope.Weekly => $"保存{WeekName}模板",
            _ => "只保存这天",
        };
        SaveButton.IsEnabled = CanSave;
        UndoButton.IsEnabled = Editable && _editor != null &&
            (_editor.CanUndo || !Dirty && VM.SavedUndoTarget(_editor).HasValue);
        VM.TrackTaskDraft("calendar", IsLoaded && Dirty);
        RunButton.Visibility = Show(Single && _day == Today);
        RunButton.IsEnabled = Editable && !Dirty;
        ToolTipService.SetToolTip(RunButton, Dirty ? "请先保存今天的修改" : "查看当前选中时段可运行的通道并确认");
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
        finally
        {
            _busy = false;
            if (_calendarRefreshPending && IsLoaded)
            {
                _calendarRefreshPending = false;
                OnHostCalendarChanged(this, EventArgs.Empty);
            }
        }
    }

    private Task SwitchTo(PlanScope scope, DateOnly date, bool refresh = false, bool animate = true)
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
            if (!IsLoaded) return;
            if (refresh) await VM.ReloadCalendarAsync();
            if (!IsLoaded) return;
            var previous = MotionSelection();
            var focused = CaptureSelectorFocus();
            ReadCurrent(nextScope: scope, nextDate: date);
            RestoreSelectorFocus(focused);
            if (_ready && !_conflict && !refresh && animate && previous != MotionSelection())
                PlayBoardMotion();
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
    internal void ShowToday()
    {
        if (!IsLoaded)
        {
            _pendingRoute = "date-orchestration";
            return;
        }
        _ = SwitchTo(PlanScope.Date, Today);
    }
    private async void OnRefresh(object sender, RoutedEventArgs e) => await SwitchTo(_scope, _day, refresh: true);
    private async void OnSave(object sender, RoutedEventArgs e) => await WithDialog(SaveAsync);

    private static bool IsSaveConflict(Exception error) =>
        error is InvalidOperationException &&
        error.Message.Contains("冲突", StringComparison.Ordinal);

    private async Task<bool> SaveAsync()
    {
        if (!CanSave || _editor is null) return false;
        var editor = _editor;
        var generation = _loadGeneration;
        try
        {
            await VM.SaveCalendarAsync(_editor);
            if (!IsLoaded || generation != _loadGeneration || !ReferenceEquals(editor, _editor)) return false;
            _document = editor.Document;
            Notice.IsOpen = false;
            Render();
            if (!Dirty) return _ready && !_conflict;
            Inform("仍有未保存的修改", "保存期间的排期调整已保留，请再次核对。");
            return false;
        }
        catch (Exception error)
        {
            FailureLog.Write("daily-plan.save", error);
            if (!IsLoaded || generation != _loadGeneration || !ReferenceEquals(editor, _editor)) return false;
            var conflict = IsSaveConflict(error);
            if (conflict) _conflict = true;
            // Keep the CalendarEditor draft intact: replacing it loses every unsaved slot/wait edit.
            _document = _editor.Document;
            Render();
            Inform(conflict ? "保存冲突" : "保存失败",
                error.Message + " 当前草稿已保留，请核对后" + (conflict ? "重新读取或放弃。" : "重试或重新读取。"));
            return false;
        }
    }

    private async void OnRestore(object sender, RoutedEventArgs e) => await WithDialog(async () =>
    {
        if (!Single || !Editable || _editor is null) return;
        var source = _document.Week?.ContainsKey(Weekday) == true ? $"{WeekName}模板" : "每日循环";
        var confirm = Dialog("恢复继承？", $"移除{Target}的单独设置和当前草稿，重新跟随{source}。已派发的任务不受影响。", "恢复继承");
        var editor = _editor;
        var generation = _loadGeneration;
        if (await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || !IsLoaded ||
            generation != _loadGeneration || !ReferenceEquals(editor, _editor) || !Editable) return;
        // Keep the original draft and all twenty undo entries until confirmation.
        // An unsaved override may have no corresponding saved rule to remove.
        var restore = VM.CreateCalendarEditor();
        restore.Restore(Key);
        if (restore.IsDirty) await VM.SaveCalendarAsync(restore);
        if (IsLoaded && generation == _loadGeneration && ReferenceEquals(editor, _editor)) ReadCurrent();
    });

    private async void OnPreview(object sender, RoutedEventArgs args) => await WithDialog(async () =>
    {
        if (!Single || _day != Today || Dirty || !Editable) return;
        var saved = VM.ReadCalendar();
        if (_editor is null || saved.Revision != _editor.Document.Revision) { ReportConflict(); return; }
        var selected = SelectedSlot();
        if (selected is null)
        {
            var empty = Dialog("今天可运行 0 条通道", new ScrollViewer
            {
                MaxHeight = Math.Max(100, XamlRoot.Size.Height - 300),
                Content = new TextBlock
                {
                    Text = "还没有安排任何时段和任务。请先添加时段、任务或导入旧版配置。",
                    TextWrapping = TextWrapping.Wrap,
                },
            }, "", "返回");
            await DialogHelper.ShowAsync(empty);
            return;
        }
        var slot = saved.Resolve(_day).FirstOrDefault(candidate => candidate is not null &&
            Ids.Equals(candidate.Id, selected.Id));
        if (slot is null) { ReportConflict(); return; }
        var preview = await VM.CheckCalendarSlotAsync(saved, slot, _day);
        if (!IsLoaded) return;
        var check = Dialog($"今天可运行 {preview.ReadyChannels} 条通道", new ScrollViewer
        {
            MaxHeight = Math.Max(100, XamlRoot.Size.Height - 300),
            Content = new TextBlock { Text = preview.Message, TextWrapping = TextWrapping.Wrap },
        }, preview.ReadyChannels == 0 ? "" : "确认运行", "返回");
        if (await DialogHelper.ShowAsync(check) != ContentDialogResult.Primary || !IsLoaded) return;
        IsEnabled = false;
        try
        {
            var result = await VM.StartCalendarSlotAsync(_day, slot.Id, saved.Revision);
            ReadCurrent(preserveSlot: true);
            if (_ready) Inform("手动运行", result, InfoBarSeverity.Informational);
        }
        finally { IsEnabled = true; }
    });

    private static bool Pressed(VirtualKey key) => Microsoft.UI.Input.InputKeyboardSource
        .GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private async void OnShortcut(object sender, KeyRoutedEventArgs args)
    {
        if (_busy || args.Handled || args.KeyStatus.WasKeyDown) return;
        if (args.Key == VirtualKey.Escape && _drag != null) { CancelDrag(); args.Handled = true; return; }
        if (!Pressed(VirtualKey.Control)) return;
        if (args.Key == VirtualKey.S)
        {
            args.Handled = true;
            await WithDialog(SaveAsync);
        }
        else if (args.Key == VirtualKey.Z && FocusManager.GetFocusedElement(XamlRoot) is not (TextBox or RichEditBox or PasswordBox))
        {
            args.Handled = true;
            await WithDialog(UndoAsync);
        }
    }
}
