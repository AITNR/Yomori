using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;
using Windows.System;

namespace Yomori.Views;

internal interface ITaskDraftPage
{
    bool HasScriptSettingsDraft { get; }
    Task<bool> SaveScriptSettingsDraftAsync();
    Task<bool> TryLeaveScriptSettingsAsync();
}

public sealed partial class TaskWorkspacePage : Page, ITaskDraftPage
{
    private ICalendarPage VM => App.Calendar;
    private readonly TaskEditorControl _form = new();
    private readonly ViewMotion _workspaceMotion = new();
    private TaskLibrarySession _library = null!;
    private CalendarEditor _calendar = null!;
    private string _page = "";
    private bool _ready, _busy, _compact, _showList;
    private string? _returnTo, _openId;
    private const string LibraryTag = "task-library", DayTag = "daily-orchestration",
        WeekTag = "weekly-orchestration", DateTag = "date-orchestration";

    internal static bool Supports(string tag) => tag is LibraryTag;
    internal TaskConfig? Draft => _library?.Draft;
    internal bool CanEditLibrary => _ready && VM.CanEdit && VM.IsCurrentEditor(_library);
    internal bool HeaderStartAvailable => IsLoaded && CanEditLibrary && !_busy && !_savingLibrary && !_form.LibraryBusy;
    // An open editor is a navigation guard, not necessarily a dirty draft after saving.
    internal bool HeaderDraftSaved => HeaderStartAvailable && !_calendar.IsDirty && !_library.IsNew &&
        !_library.IsDirty && !_form.PendingLibraryInput;

    public TaskWorkspacePage()
    {
        InitializeComponent();
        _form.AttachLibrary(this);
        FormSlot.Content = _form;
        Loaded += (_, _) =>
        {
            _loadGeneration++;
            _form.SetLibraryActive(true);
            VM.SessionsChanged -= OnSessionsChanged;
            VM.SessionsChanged += OnSessionsChanged;
            OnSessionsChanged(this, EventArgs.Empty);
        };
        Unloaded += (_, _) =>
        {
            _loadGeneration++;
            _workspaceMotion.Stop();
            VM.SessionsChanged -= OnSessionsChanged;
            _form.SetLibraryActive(false);
            VM.TrackTaskDraft("library", false);
        };
    }

    private bool LibraryDraft => _calendar.IsDirty || _library.IsNew || _library.IsDirty ||
        _form.PendingLibraryInput || _form.EditingLibraryGroup;

    internal void TrackDraft()
    {
        VM.TrackTaskDraft("library", IsLoaded && _ready && LibraryDraft);
        if (_ready && _page == LibraryTag) UpdateLibraryActions();
    }

    private bool _refreshPending;
    private long _loadGeneration;
    private void OnSessionsChanged(object? sender, EventArgs args)
    {
        var generation = _loadGeneration;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (generation == _loadGeneration && IsLoaded) OnSessionsChanged(sender, args);
            });
            return;
        }
        if (!_ready && IsLoaded && VM.CalendarReady && !_busy) { LoadWorkspace(); return; }
        if (_ready && IsLoaded && _page == LibraryTag)
        {
            RefreshLibrarySession();
            return;
        }
        if (_refreshPending || !_ready || !IsLoaded || !IsToday || _busy || _drag != null || _calendar.IsDirty) return;
        _refreshPending = DispatcherQueue.TryEnqueue(() =>
        {
            _refreshPending = false;
            if (generation != _loadGeneration || !IsLoaded || !IsToday || _busy || _drag != null || _calendar.IsDirty) return;
            try
            {
                var current = VM.ReadCalendar();
                if (current.Revision != _calendar.Document.Revision) return;
                var runs = current.Runs.Where(r => r.Day == Key);
                if (runs.Select(r => (r.Token, r.Status, r.BatchId)).SequenceEqual(
                    _calendar.Document.Runs.Where(r => r.Day == Key).Select(r => (r.Token, r.Status, r.BatchId)))) return;
                _calendar.Document.Runs = current.Runs;
                RenderPage();
            }
            catch (Exception ex) { FailureLog.Write("task-workspace.sessions-refresh", ex); Report(ex); }
        });
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _page = e.Parameter as string ?? LibraryTag;
        LoadWorkspace();
    }

    private void LoadWorkspace()
    {
        try
        {
            var calendar = VM.CreateCalendarEditor();
            var library = VM.CreateTaskLibrary();
            if (_library?.SelectedId is { } selected && library.Document.Library.Any(t => t.Id == selected))
                library.Select(selected);
            if (_form.EditingLibraryGroup) _form.CloseLibraryGroup();
            _calendar = calendar;
            _library = library;
            _form.LibraryEnvironment = "";
            SelectFirst();
            _showList = Draft is null;
            _ready = true;
            TrackDraft();
            Notice.IsOpen = false;
            RenderPage();
        }
        catch (Exception ex)
        {
            FailureLog.Write("task-workspace.load", ex);
            if (_ready) { Report(ex); return; }
            _ready = false;
            Actions.Children.Clear();
            Actions.Children.Add(ActionButton("重新读取", async () =>
            {
                await VM.ReloadCalendarAsync();
                if (IsLoaded) LoadWorkspace();
            }, "↺"));
            LibraryArea.Visibility = CalendarArea.Visibility = Visibility.Collapsed;
            Report(ex);
        }
    }

    private void SelectFirst()
    {
        if (Draft is null && _library.Document.Library.FirstOrDefault(x => !x.Archived) is { } first)
            _library.Select(first.Id);
    }

    internal async Task<bool> SwitchPageAsync(string tag)
    {
        if (!_ready) { _page = tag; LoadWorkspace(); return true; }
        if (_page == tag) return true;
        if (_busy || _savingLibrary || _form.LibraryBusy) return false;
        if (!_ready) return true;
        if (_page == LibraryTag && !await LeaveLibraryAsync()) return false;
        if (tag == LibraryTag)
        {
            _library = VM.CreateTaskLibrary();
            _form.LibraryEnvironment = "";
            if (_openId != null) _library.Select(_openId);
            _openId = null;
            SelectFirst();
            _showList = Draft is null;
        }
        else
        {
            if (_calendar.IsDirty) _calendar.RefreshLibrary();
            else _calendar = VM.CreateCalendarEditor();
            if (tag == DateTag && !_retainLocation) _date = Today;
            if (!_retainLocation) _slotIndex = 0;
            _retainLocation = false;
            _returnTo = null;
        }
        _page = tag;
        Notice.IsOpen = false;
        RenderPage();
        if (_page == LibraryTag && _createOnReturn)
        {
            _createOnReturn = false;
            DispatcherQueue.TryEnqueue(ShowNewTaskMenu);
        }
        else _workspaceMotion.Show(_page == LibraryTag ? LibraryArea : CalendarArea);
        return true;
    }

    private void RenderPage()
    {
        if (!_ready) return;
        _workspaceMotion.Stop();
        Heading.Text = _page switch
        {
            LibraryTag => "任务设置", WeekTag => "每周循环", DateTag => "指定日期", _ => "每日循环",
        };
        Actions.Children.Clear();
        EnvironmentMenu.Visibility = Show(_page == LibraryTag);
        LibraryArea.Visibility = Show(_page == LibraryTag);
        CalendarArea.Visibility = Show(_page != LibraryTag);
        TrackDraft();
        if (_page == LibraryTag) RenderLibrary();
        else RenderCalendar();
    }

    private void OnLayoutChanged(object sender, SizeChangedEventArgs e)
    {
        _compact = e.NewSize.Width < 710;
        if (_ready && _page == LibraryTag) ArrangeLibrary();
    }

    bool ITaskDraftPage.HasScriptSettingsDraft => _ready &&
        (_busy || _savingLibrary || _form.LibraryBusy || LibraryDraft);

    async Task<bool> ITaskDraftPage.SaveScriptSettingsDraftAsync()
    {
        if (_busy || _savingLibrary || _form.LibraryBusy) return false;
        if (!_ready) return true;
        if (_page == LibraryTag && Draft != null && !await SaveLibraryAsync()) return false;
        return !_calendar.IsDirty || await SaveCalendarAsync();
    }

    async Task<bool> ITaskDraftPage.TryLeaveScriptSettingsAsync()
    {
        if (_busy || _savingLibrary || _form.LibraryBusy) return false;
        if (!_ready) return true;
        if (_page == LibraryTag && !await LeaveLibraryAsync()) return false;
        if (!_calendar.IsDirty) return true;
        var result = await DialogHelper.ShowMessageAsync("保存排期修改？", "所有尚未保存的日期规则将一起处理。", "继续编辑", "保存", "放弃");
        if (result == ContentDialogResult.Primary) return await SaveCalendarAsync();
        if (result != ContentDialogResult.Secondary) return false;
        _calendar = VM.CreateCalendarEditor();
        RenderPage();
        return true;
    }

    private void OnShortcut(object sender, KeyRoutedEventArgs e)
    {
        if (!_ready || e.Handled || e.KeyStatus.WasKeyDown ||
            !Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
        if (e.Key == VirtualKey.S)
        {
            e.Handled = true;
            _ = RunAsync(async () =>
            {
                if (_page == LibraryTag) await SaveLibraryAsync();
                else await SaveCalendarAsync();
            });
        }
        else if (e.Key == VirtualKey.Z && _page == LibraryTag && !_form.EditingLibraryGroup &&
            FocusManager.GetFocusedElement(XamlRoot) is not (TextBox or RichEditBox or PasswordBox))
        {
            e.Handled = true;
            _ = RunAsync(UndoSavedAsync);
        }
        else if (e.Key == VirtualKey.Z && _page != LibraryTag && FocusManager.GetFocusedElement(XamlRoot) is not (TextBox or RichEditBox or PasswordBox))
        {
            e.Handled = true;
            _ = RunAsync(() => { Undo(); return Task.CompletedTask; });
        }
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy || _savingLibrary || !IsLoaded) return;
        _busy = true;
        try { await action(); }
        catch (Exception ex) { FailureLog.Write("task-workspace.action", ex); Report(ex); }
        finally
        {
            _busy = false;
            if (IsLoaded && _ready && _page == LibraryTag) RefreshLibrarySession();
            if (IsLoaded) TrackDraft();
        }
    }

    private void Report(Exception ex)
    {
        Inform("操作未完成", ex is InvalidOperationException or System.IO.InvalidDataException
            ? ex.Message : "请检查文件权限或配置内容，修复后重试。详情已记录到日志。", InfoBarSeverity.Error);
    }

    private void Inform(string title, string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        Notice.Title = title;
        Notice.Message = message;
        Notice.Severity = severity;
        Notice.IsOpen = true;
    }

    private static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
    private static Style UiStyle(string name) => (Style)Application.Current.Resources[name];
    private static Brush UiBrush(string name) => (Brush)Application.Current.Resources[name];
    private static FontIcon Glyph(string glyph, double size = 16) => new()
    {
        Glyph = glyph, FontSize = size, VerticalAlignment = VerticalAlignment.Center,
    };
    private static TextBlock Label(string text, double size = 14, bool muted = false, bool bold = false)
    {
        var label = new TextBlock
        {
            Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
        };
        if (muted) label.Foreground = UiBrush("YomoriTextSecondaryBrush");
        if (bold) label.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        return label;
    }

    private static StackPanel Stack(params UIElement[] children)
    {
        var stack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var child in children) stack.Children.Add(child);
        return stack;
    }

    private static StackPanel Row(params UIElement[] children)
    {
        var row = Stack(children);
        row.Orientation = Orientation.Horizontal;
        row.Spacing = 7;
        return row;
    }

    private static Grid Line(FrameworkElement? left, FrameworkElement body, FrameworkElement? right = null)
    {
        var grid = new Grid { ColumnSpacing = 9 };
        void Add(FrameworkElement item, GridLength width)
        {
            Grid.SetColumn(item, grid.ColumnDefinitions.Count);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            grid.Children.Add(item);
        }
        if (left != null) Add(left, GridLength.Auto);
        Add(body, new GridLength(1, GridUnitType.Star));
        if (right != null) Add(right, GridLength.Auto);
        return grid;
    }

    private static Border Card(UIElement content, double padding = 12) => new()
    {
        Style = UiStyle("YomoriCardStyle"), Padding = new Thickness(padding), Child = content,
    };

    private static Controls.ScriptProjectIcon Logo(TaskConfig task, double size = 34) => new()
    {
        Width = size, Height = size, ProjectId = task.ScriptProjectId, ScriptPath = task.ScriptPath, TaskName = task.Name,
    };

    private Button ActionButton(string label, Func<Task> action, string? glyph = null,
        bool primary = false, bool subtle = false, bool iconOnly = false)
    {
        var button = new Button { VerticalAlignment = VerticalAlignment.Center };
        if (primary || subtle) button.Style = UiStyle(primary ? "AccentButtonStyle" : "SubtleButtonStyle");
        if (glyph is null) button.Content = label;
        else if (iconOnly) { button.Content = Glyph(glyph); button.Padding = new Thickness(7); }
        else button.Content = Row(Glyph(glyph, 14), Label(label));
        AutomationProperties.SetName(button, label);
        if (iconOnly) ToolTipService.SetToolTip(button, label);
        button.Click += async (_, _) => await RunAsync(action);
        return button;
    }

    private Button Command(string text, Action action, string? glyph = null, bool primary = false, bool subtle = false)
        => ActionButton(text, () => { action(); return Task.CompletedTask; }, glyph, primary, subtle);

    private Button IconButton(string title, string glyph, Action action)
        => ActionButton(title, () => { action(); return Task.CompletedTask; }, glyph, subtle: true, iconOnly: true);

    private Button Tile(string name, UIElement content, Func<Task> action)
    {
        var button = ActionButton(name, action, subtle: true);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Padding = new Thickness(9, 10, 9, 10);
        button.Content = content;
        return button;
    }

    private static Task<ContentDialogResult> Ask(string title, UIElement content, string primary, string? secondary = null)
        => DialogHelper.ShowAsync(new ContentDialog
        {
            Title = title, Content = new ScrollViewer { Content = content, MaxHeight = 420, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            PrimaryButtonText = primary, SecondaryButtonText = secondary, CloseButtonText = "取消",
        });

    private static bool Yes(ContentDialogResult result) => result == ContentDialogResult.Primary;
}
