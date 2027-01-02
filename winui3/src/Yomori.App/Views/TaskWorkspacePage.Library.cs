using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Scheduling;

namespace Yomori.Views;

public sealed partial class TaskWorkspacePage
{
    private string _filter = "all";
    private Button? _listSwitch;
    private Button? _newTaskButton;
    private Button? _undoSavedButton;
    private bool _savingLibrary;
    private bool _libraryUnavailable;

    private void UpdateLibraryActions()
    {
        var editable = CanEditLibrary && !_savingLibrary;
        if (_undoSavedButton != null) _undoSavedButton.IsEnabled = editable && !_busy &&
            !_form.LibraryBusy && !LibraryDraft && VM.SavedUndoTarget(_calendar).HasValue;
        if (_newTaskButton != null) _newTaskButton.IsEnabled = editable;
        LocalImport.IsEnabled = editable;
        _form.RefreshLibraryUndo();
        foreach (var button in LibraryFooter.Children.OfType<Button>()) button.IsEnabled = editable && button.Tag is not false;
        IdentityCard.IsHitTestVisible = editable;
        OverviewScroll.IsEnabled = editable;
        // Let text input continue while this form's own save is awaiting its reply.
        FormSlot.IsEnabled = editable || _savingLibrary && VM.CalendarReady;
    }

    private void RefreshLibrarySession()
    {
        var current = VM.IsCurrentEditor(_library);
        if (!current && VM.CalendarReady && !_busy && !_savingLibrary && !_form.LibraryBusy && !LibraryDraft)
        {
            LoadWorkspace();
            return;
        }
        UpdateLibraryActions();
        if (_savingLibrary) return;
        if (!current)
        {
            _libraryUnavailable = true;
            Inform("任务设置只读", VM.CalendarReady
                ? "后台或配置已变化。草稿仍保留，核对后可点重新读取。"
                : "等待后台重新接入并核对任务与日历，草稿已保留。", InfoBarSeverity.Warning);
        }
        else if (_libraryUnavailable)
        {
            _libraryUnavailable = false;
            if (Notice.Title == "任务设置只读") Notice.IsOpen = false;
        }
    }

    private async Task ReloadLibraryAsync()
    {
        if (_form.LibraryBusy || _savingLibrary) return;
        var generation = _loadGeneration;
        // Do the read before the user decides to discard. A failed read leaves all
        // form fields attached, and typing while it is pending is covered by the prompt.
        await VM.ReloadCalendarAsync();
        if (!IsLoaded || generation != _loadGeneration || _form.LibraryBusy) return;
        if (LibraryDraft && !Yes(await DialogHelper.ShowMessageAsync("重新读取任务设置？",
            "将放弃当前未保存的任务和子任务编辑，读取后台最新内容。", "取消", "放弃并重新读取"))) return;
        if (IsLoaded && generation == _loadGeneration && VM.CalendarReady) LoadWorkspace();
    }
    private MenuFlyout? _newTaskMenu;
    private TaskDefinition? Selected => _library.Document.Library.FirstOrDefault(x => x.Id == _library.SelectedId);

    private void ArrangeLibrary()
    {
        var listOnly = _compact && (_showList || Draft is null);
        LibraryColumn.Width = !_compact ? new GridLength(Math.Clamp(ActualWidth * .27, 206, 300))
            : listOnly ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        LibraryArea.ColumnSpacing = _compact ? 0 : 16;
        LibraryCard.Visibility = Show(!_compact || listOnly);
        Detail.Visibility = Show(!listOnly);
        if (_listSwitch != null) _listSwitch.Visibility = Show(_compact && Draft != null);
        Grid.SetColumnSpan(LibraryCard, listOnly ? 2 : 1);
    }

    private void RenderLibrary()
    {
        _listSwitch = IconButton("切换列表与详情", "\uE8FD", () =>
        {
            _showList = !_showList;
            ArrangeLibrary();
            _workspaceMotion.Show(_showList ? LibraryCard : Detail);
        });
        Actions.Children.Add(_listSwitch);
        _undoSavedButton = ActionButton("撤销上次保存的编排或任务调整", UndoSavedAsync, "↶", subtle: true, iconOnly: true);
        Actions.Children.Add(_undoSavedButton);
        Actions.Children.Add(ActionButton("重新读取任务设置", ReloadLibraryAsync, "↺", subtle: true, iconOnly: true));
        if (_returnTo != null) Actions.Children.Add(Command("返回编排", ReturnToCalendar, "\uE72B"));
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        _newTaskMenu = menu;
        var native = new MenuFlyoutItem { Text = "Yomori 适配" };
        native.Click += (_, _) => QueueNewTask(menu);
        menu.Items.Add(native);
        _newTaskButton = ActionButton("新建任务", () => { ShowNewTaskMenu(); return Task.CompletedTask; },
            "\uE710", primary: true);
        _newTaskButton.Content = Row(Glyph("\uE710", 14), Label("新建任务"), Glyph("\uE70D", 10));
        Actions.Children.Add(_newTaskButton);
        ArrangeLibrary();
        RenderList();
        ShowOverview();
        UpdateLibraryActions();
    }

    private void OnSearch(object sender, TextChangedEventArgs e)
    {
        if (_ready) RenderList();
    }

    private void OnFilter(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string filter } && _filter != filter)
        {
            _filter = filter;
            RenderList();
            _workspaceMotion.Show(LibraryItems);
        }
    }

    private void RenderList()
    {
        LibraryItems.Children.Clear();
        var name = _filter switch { "archive" => "已归档", "script" => "普通脚本", _ => "任务库" };
        var query = Search.Text.Trim();
        foreach (var item in _library.Document.Library)
        {
            var task = item.Task;
            if (item.Archived != (_filter == "archive")) continue;
            var legacy = TaskCompatibilityGuard.IsLegacyMasTask(task);
            if (_filter == "script" && (legacy || !task.IsScriptTask)) continue;
            var subtitle = legacy ? TaskCompatibilityGuard.LegacyMasUnavailableLabel
                : task.ScriptProjectId ?? "普通脚本";
            if (!legacy && !task.HasScriptPath) subtitle += " · 待补全";
            if (!($"{task.DisplayName} {subtitle}").Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            var entry = Tile(task.DisplayName, Line(Logo(task), Stack(Label(task.DisplayName, bold: true),
                Label(subtitle, 12, true))), async () =>
            {
                var changed = item.Id != _library.SelectedId;
                var wasListOnly = _compact && _showList;
                if (changed)
                {
                    if (!await LeaveLibraryAsync()) return;
                    _library.Select(item.Id);
                    _form.LibraryEnvironment = "";
                }
                _showList = false;
                ArrangeLibrary();
                RenderList();
                if (!_form.EditingLibraryGroup) ShowOverview();
                if (changed || wasListOnly) _workspaceMotion.Show(Detail);
            });
            if (item.Id == _library.SelectedId)
            {
                entry.Background = UiBrush("YomoriTaskCardSelectedTintBrush");
                entry.BorderBrush = UiBrush("YomoriUiAccentBrush");
                entry.BorderThickness = new Thickness(2, 0, 0, 0);
            }
            LibraryItems.Children.Add(entry);
        }
        TaskCount.Text = $"{name}  {LibraryItems.Children.Count}";
        if (LibraryItems.Children.Count == 0)
            LibraryItems.Children.Add(Label(query.Length > 0 ? "未找到匹配的任务" : "没有可显示的任务", 12, true));
    }

    internal void ShowOverview()
    {
        FormSlot.Visibility = Visibility.Collapsed;
        OverviewScroll.Visibility = Visibility.Visible;
        Overview.Children.Clear();
        LibraryFooter.Children.Clear();
        Identity.Children.Clear();
        IdentityCard.Visibility = Show(Draft != null);
        if (Draft is not { } task)
        {
            ClearLegacyTaskNotice();
            Overview.Children.Add(Card(Stack(Label("先把任务配置好，再去安排执行时间", 16, bold: true),
                Label("可以从脚本目录新建，也可以从旧版导入。", 13, true),
                ActionButton("从旧版导入", ImportAsync, "\uE8B5"))));
            return;
        }
        var legacy = TaskCompatibilityGuard.IsLegacyMasTask(task);
        if (legacy) ShowLegacyTaskNotice();
        else ClearLegacyTaskNotice();
        var count = References().Count();
        var refs = ActionButton(_library.IsNew ? "新任务 · 尚未保存" : $"用于 {count} 条安排",
            ShowReferencesAsync, "\uE71B", subtle: true);
        refs.Padding = new Thickness(0, 2, 3, 2);
        refs.IsEnabled = count > 0;
        var title = Label(task.DisplayName, 18, bold: true);
        var kind = Label(legacy ? TaskCompatibilityGuard.LegacyMasUnavailableLabel : "普通脚本", 12, true);
        Identity.Children.Add(Line(Logo(task, 46), Stack(Line(null, title, kind), refs),
            ActionButton("重命名", RenameAsync, "\uE70F", subtle: true, iconOnly: true)));
        void Section(string name) => Overview.Children.Add(Label(name, 13, bold: true));
        void Group(StackPanel parent, string id, string glyph, string name, string text, string color)
        {
            var icon = Glyph(glyph, 19);
            icon.Foreground = UiBrush(color);
            var tile = Tile(name, Line(icon, Stack(Label(name, bold: true), Label(text, 12, true)), Glyph("\uE76C", 12)),
                () => { OpenGroup(id, name); return Task.CompletedTask; });
            ToolTipService.SetToolTip(tile, text);
            parent.Children.Add(tile);
        }
        if (legacy)
        {
            Section("任务状态");
            Overview.Children.Add(Card(Stack(
                Label(TaskCompatibilityGuard.LegacyMasUnavailableLabel, bold: true),
                Label("当前版本已移除该执行方式，任务不能运行。你仍可停用、重命名、调整顺序、归档或删除。", 12, true)), 10));
        }
        else
        {
            Section("脚本设置");
            var settings = Stack();
            Group(settings, "script", "\uE943", "启动与完成判断",
                task.HasScriptPath ? WaitModes.Label(task.WaitMode) : "待配置脚本入口", "YomoriUiAccentBrush");
            Group(settings, "log", "\uE8A5", "外部日志",
                task.ExternalLogEnabled ? "已启用日志采集" : "未启用日志采集", "YomoriSuccessBrush");
            Group(settings, "subtask", "\uE8FD", "子任务",
                $"共 {task.Subtasks.Count} 个步骤", "YomoriUiAccentBrush");
            Overview.Children.Add(Card(settings, 4));
            Section("运行管理");
            var host = Stack();
            var timeout = task.TimeoutMinutes == 0 ? "不限时" : $"超时 {task.TimeoutMinutes} 分钟";
            Group(host, "host", "\uE713", "Yomori 管理", $"{timeout} · 看门狗{(task.EnableWatchdog ? "已开启" : "已关闭")}", "YomoriWarningBrush");
            AddTaskPolicy(host);
            AddStepPermissions(host);
            Overview.Children.Add(Card(host, 4));
        }
        if (Selected?.Archived == true)
            Overview.Children.Add(Label("已归档 · 所有排期都会跳过此任务", 13, true));
        LibraryFooter.Children.Add(ActionButton("更多", MoreAsync));
        var duplicate = ActionButton("另存为", async () =>
        {
            _library.Duplicate();
            ShowOverview();
            RenderList();
            await RenameAsync();
        }, "\uE8C8");
        if (legacy)
        {
            duplicate.Tag = false;
            duplicate.IsEnabled = false;
            ToolTipService.SetToolTip(duplicate, "旧 MAS 任务副本会保留旧字段，仍不可执行。");
        }
        LibraryFooter.Children.Add(duplicate);
        AddSaveButton();
    }

    internal void ShowLegacyTaskNotice() =>
        Inform(TaskCompatibilityGuard.LegacyMasUnavailableLabel,
            "当前版本已移除该执行方式，任务不能运行。你仍可停用、重命名、调整顺序、归档或删除。",
            InfoBarSeverity.Warning);

    private void ClearLegacyTaskNotice()
    {
        if (Notice.IsOpen && Notice.Title == TaskCompatibilityGuard.LegacyMasUnavailableLabel)
            Notice.IsOpen = false;
    }

    private void AddSaveButton() => LibraryFooter.Children.Add(ActionButton("保存更改", async () =>
    {
        await SaveLibraryAsync();
    }, "\uE74E", primary: true));

    private void OpenGroup(string group, string title)
    {
        if (_form.LibraryBusy || Draft is null) return;
        if (TaskCompatibilityGuard.IsLegacyMasTask(Draft))
        {
            ShowLegacyTaskNotice();
            return;
        }
        if (!CanEditLibrary || VM.IsRunning)
        {
            Inform("当前无法编辑", "请等待任务结束后再打开设置。");
            return;
        }
        Identity.Children.Clear();
        Identity.Children.Add(Line(Command("返回总览", BackFromEditor, "\uE72B", subtle: true),
            Label($"{Draft.DisplayName}  /  {title}", 15, bold: true)));
        OverviewScroll.Visibility = Visibility.Collapsed;
        FormSlot.Visibility = Visibility.Visible;
        LibraryFooter.Children.Clear();
        AddSaveButton();
        _form.EditLibraryGroup(group);
        _workspaceMotion.Show(FormSlot);
    }

    internal async void BackFromEditor()
    {
        try
        {
            if (_form.EditingStep) { _form.BackToSteps(); return; }
            if (await _form.FinishLibraryGroupAsync())
            {
                ShowOverview();
                _workspaceMotion.Show(OverviewScroll);
            }
        }
        catch (Exception ex) { FailureLog.Write("task-library.editor-back", ex); Report(ex); }
    }

    private async Task RenameAsync()
    {
        if (!CanEditLibrary || Draft is not { } task) return;
        var box = new TextBox { Text = task.Name, Header = "任务名称", MaxLength = 120 };
        if (Yes(await Ask("修改名称", box, "确定")) && CanEditLibrary && ReferenceEquals(Draft, task) &&
            !string.IsNullOrWhiteSpace(box.Text))
        {
            task.Name = box.Text.Trim();
            ShowOverview();
        }
    }

    internal void CreateDraft(TaskConfig task, bool open)
    {
        _library.Create(task);
        _filter = "all";
        Search.Text = "";
        _showList = false;
        RenderPage();
        if (open && !TaskCompatibilityGuard.IsLegacyMasTask(task))
            DispatcherQueue.TryEnqueue(() => OpenGroup("script", "启动与完成判断"));
    }

    private void QueueNewTask(MenuFlyout menu)
    {
        void AfterMenuClosed(object? sender, object args)
        {
            menu.Closed -= AfterMenuClosed;
            if (_page == LibraryTag && ReferenceEquals(_newTaskMenu, menu))
                DispatcherQueue.TryEnqueue(async () =>
                {
                    if (_page == LibraryTag && ReferenceEquals(_newTaskMenu, menu))
                        await RunAsync(NewTaskAsync);
                });
        }

        if (menu.IsOpen) menu.Closed += AfterMenuClosed;
        else AfterMenuClosed(menu, EventArgs.Empty);
    }

    private void ShowNewTaskMenu()
    {
        if (_page == LibraryTag && _newTaskButton is { XamlRoot: not null } anchor)
            _newTaskMenu?.ShowAt(anchor);
    }

    private async Task NewTaskAsync()
    {
        if (!await LeaveLibraryAsync()) return;
        if (VM.IsRunning || !CanEditLibrary) { Inform("暂时无法创建", "请先等待运行结束。"); return; }
        await _form.AddLibraryTaskAsync();
    }

    private async void OnEnvironment(object sender, RoutedEventArgs e) => await RunAsync(ChooseEnvironmentAsync);

    private async Task ChooseEnvironmentAsync()
    {
        if (_page != LibraryTag || _form.LibraryBusy || _form.EditingLibraryGroup)
        {
            Inform("请先返回任务设置总览", "临时配置环境仅用于选择目录和管理普通脚本。");
            return;
        }
        var target = ChannelPicker();
        target.Header = "仅用于目录与脚本操作，不会绑定执行通道";
        foreach (var item in target.Items.OfType<ComboBoxItem>())
            if (Equals(item.Tag, _form.LibraryEnvironment)) target.SelectedItem = item;
        if (!Yes(await Ask("选择临时配置环境", target, "使用"))) return;
        _form.LibraryEnvironment = (string)((ComboBoxItem)target.SelectedItem).Tag;
        ShowOverview();
        Inform("临时配置环境已切换", "当前使用" + ChannelName(_form.LibraryEnvironment) + "，切换任务后恢复本地。");
    }

    internal async Task<bool> PersistDraftAsync()
    {
        if (_savingLibrary || !CanEditLibrary || !IsLoaded) return false;
        var generation = _loadGeneration;
        var library = _library;
        _savingLibrary = true;
        try
        {
            if (Draft is null || string.IsNullOrWhiteSpace(Draft.Name))
            {
                Inform("请输入任务名称", "可在设置总览点击名称右侧的编辑按钮。", InfoBarSeverity.Warning);
                return false;
            }
            if (!await ConfirmDraftPolicyAsync(Draft, Selected?.Task) || !IsLoaded || generation != _loadGeneration ||
                !ReferenceEquals(library, _library) || !CanEditLibrary) return false;
            await VM.SaveTaskAsync(_library);
            if (!IsLoaded || generation != _loadGeneration || !ReferenceEquals(library, _library)) return false;
            if (!_calendar.IsDirty) _calendar = VM.CreateCalendarEditor();
            // Child and numeric inputs may still be held by controls when the reply arrives.
            var committed = _form.CommitLibraryFields();
            RenderList();
            if (!_form.EditingLibraryGroup) ShowOverview();
            if (!committed || _library.IsDirty || _form.PendingLibraryInput)
            {
                Inform("仍有未保存的修改", "上次提交已保存，保存期间的新输入已保留。请核对后再次保存。", InfoBarSeverity.Warning);
                return false;
            }
            Inform("任务已保存", "本次保存已清除旧的参数、回放、退出清理及静止强停授权。执行前请在运行管理中重新核对所需授权。", InfoBarSeverity.Success);
            return true;
        }
        catch (Exception ex)
        {
            FailureLog.Write("task-library.persist-draft", ex);
            if (IsLoaded && generation == _loadGeneration) Report(ex);
            return false;
        }
        finally
        {
            _savingLibrary = false;
            if (IsLoaded && generation == _loadGeneration)
            {
                TrackDraft();
                RefreshLibrarySession();
            }
        }
    }

    internal async Task<bool> SaveLibraryAsync()
    {
        if (Draft is null) return true;
        if (_savingLibrary) return false;
        if (_form.LibraryBusy || !_form.CommitLibraryFields()) return false;
        if (!_library.IsNew && !_library.IsDirty && !_form.PendingLibraryInput) return true;
        var count = References().Count();
        if (count > 0 && !Yes(await DialogHelper.ShowMessageAsync("更新共享任务？",
            $"该任务用于 {count} 条安排，保存会影响它们后续的执行。可返回总览另存为独立任务。", "取消", "保存"))) return false;
        if (_form.EditingLibraryGroup && !await _form.SaveScriptSettingsDraftAsync()) return false;
        return (!_library.IsNew && !_library.IsDirty) || await PersistDraftAsync();
    }

    private async Task<bool> LeaveLibraryAsync()
    {
        if (_savingLibrary || _form.LibraryBusy) return false;
        if (_form.EditingLibraryGroup)
        {
            if (!await _form.FinishLibraryGroupAsync()) return false;
            ShowOverview();
        }
        if (!_library.IsNew && !_library.IsDirty) return true;
        var choice = await DialogHelper.ShowMessageAsync("保存任务修改？",
            $"「{Draft?.DisplayName}」有未保存的内容，涉及 {References().Count()} 条安排。", "继续编辑", "保存", "放弃");
        if (choice == ContentDialogResult.Primary) return await PersistDraftAsync();
        if (choice != ContentDialogResult.Secondary) return false;
        _library.Discard();
        SelectFirst();
        RenderList();
        ShowOverview();
        return true;
    }

    private IEnumerable<(string Key, int Slot, string Caption)> References()
    {
        var doc = _calendar.Document;
        IEnumerable<(string Key, List<CalendarSlot> Slots)> Rules()
        {
            yield return ("daily", doc.Daily);
            foreach (var item in doc.Week) yield return ("w" + item.Key, item.Value);
            foreach (var item in doc.Days) yield return (item.Key, item.Value);
        }
        foreach (var (key, slots) in Rules())
            for (int i = 0; i < slots.Count; i++)
                foreach (var q in slots[i].Queues)
                    if (q.Entries.Any(x => x.TaskId == _library.SelectedId))
                        yield return (key, i, $"{RuleName(key)} · {slots[i].Time ?? "手动"} · {ChannelName(q.ChannelId)}");
    }

    private async Task ShowReferencesAsync()
    {
        var select = new ListView { MaxHeight = 330, SelectionMode = ListViewSelectionMode.Single };
        var items = References().ToList();
        foreach (var item in items) select.Items.Add(item.Caption);
        select.SelectedIndex = 0;
        if (!Yes(await Ask("引用此任务的安排", select, "前往编排")) || select.SelectedIndex < 0) return;
        var location = items[select.SelectedIndex];
        Jump(DailyOrchestrationPage.RouteForRule(location.Key));
    }

    private async Task UndoSavedAsync()
    {
        if (!CanManageBackup() || VM.SavedUndoTarget(_calendar) is not { } operation) return;
        var editor = _calendar;
        if (!Yes(await DialogHelper.ShowMessageAsync("撤销上次保存的调整？", "将恢复上次编辑前的任务和排期。运行记录、日历模式和画面布局保持不变。", "取消", "撤销"))) return;
        if (!IsLoaded || !ReferenceEquals(editor, _calendar) || !CanManageBackup()) return;
        await VM.UndoSavedAsync(editor, operation);
        if (IsLoaded) LoadWorkspace();
    }

    private async Task MoreAsync()
    {
        if (!CanEditLibrary || _library.IsNew || _library.IsDirty || _calendar.IsDirty)
        {
            Inform("请先保存修改", "保存任务和排期后再进行归档、替换或删除。");
            return;
        }
        if (Selected is not { } item) return;
        var choices = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        choices.Items.Add(item.Archived ? "恢复任务" : "归档任务");
        choices.Items.Add("替换全部排期引用");
        choices.Items.Add("删除任务");
        choices.Items.Add("选择配置环境");
        choices.SelectedIndex = 0;
        if (!Yes(await Ask("管理任务", choices, "下一步"))) return;
        if (choices.SelectedIndex == 3)
        {
            await ChooseEnvironmentAsync();
            return;
        }
        if (choices.SelectedIndex == 1)
        {
            var targets = _library.Document.Library.Where(t => !t.Archived && t.Id != item.Id).ToList();
            if (targets.Count == 0)
            {
                Inform("暂无替代任务", "请先新建一个任务，或恢复一个已归档的任务。");
                return;
            }
            var target = new ComboBox { Header = "选择替代任务", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var t in targets) target.Items.Add(t.Task.DisplayName);
            if (!Yes(await Ask($"替换 {References().Count()} 条安排的引用", target, "替换全部")) || target.SelectedIndex < 0) return;
            await VM.ReplaceReferencesAsync(_library, item.Id, targets[target.SelectedIndex].Id);
        }
        else
        {
            if (!Yes(await DialogHelper.ShowMessageAsync(choices.SelectedItem.ToString()!,
                $"「{item.Task.DisplayName}」当前用于 {References().Count()} 条安排。归档后将跳过执行，有引用的任务无法删除。", "取消", "确认"))) return;
            if (choices.SelectedIndex == 2) await VM.DeleteTaskAsync(_library, item.Id);
            else await VM.ArchiveTaskAsync(_library, item.Id, !item.Archived);
        }
        if (!IsLoaded) return;
        LoadWorkspace();
    }

    private async void OnImport(object sender, RoutedEventArgs e) => await RunAsync(ImportAsync);
    private async Task ImportAsync()
    {
        if (_calendar.IsDirty || VM.IsRunning)
        {
            Inform("暂时无法导入", "请先保存排期并等待执行结束。");
            return;
        }
        var editor = _calendar;
        bool Clean() => IsLoaded && CanEditLibrary && ReferenceEquals(editor, _calendar) &&
            VM.IsCurrentEditor(editor) && !_calendar.IsDirty && !_library.IsDirty && !_library.IsNew &&
            !_form.LibraryBusy && !_form.EditingLibraryGroup && !_form.PendingLibraryInput;
        if (!Clean()) { Inform("暂时无法导入", "请先保存任务定义和排期草稿。"); return; }
        var revision = _calendar.Document.Revision;
        var picker = await DialogHelper.PickOpenFileAsync(("历史设置或备份", "*.json"));
        if (string.IsNullOrWhiteSpace(picker) || !Clean()) return;
        var doc = VM.ReadCalendar();
        if (doc.Revision != revision) throw new InvalidOperationException("日历已改变，请刷新再导入。");
        var selected = await Task.Run(() =>
        {
            if (new FileInfo(picker).Length > Yomori.Contracts.TaskEditorWire.Limit)
                throw new InvalidDataException("所选历史文件过大。");
            return LegacyQueueIdentity.Inspect(LegacyQueueSource.Capture(picker), doc);
        });
        if (!Clean()) return;
        if (selected.Rows.Count == 0) { Inform("未导入", "所选文件没有可导入的旧版任务。"); return; }
        var decisions = await ChooseMappings(selected);
        if (decisions is null || !Clean()) return;
        await VM.ImportHistoricalQueueAsync(editor, picker, decisions);
        if (!IsLoaded) return;
        LoadWorkspace();
        if (_ready) Inform("导入完成", "后台已保留备份，请核对每日循环里的手动时段。不会启动任务。");
    }

    private async Task<QueueIdentityDecisions?> ChooseMappings(QueueIdentityView view)
    {
        var decisions = new Dictionary<int, QueueIdentityChoice>();
        var rows = new ComboBox { Header = "原始脚本行", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var row in view.Rows) rows.Items.Add($"第 {row.Row + 1} 行 · {row.Name} · {row.LegacyId}");
        var target = new ComboBox { Header = "明确指定该行的处理方式", HorizontalAlignment = HorizontalAlignment.Stretch };
        target.Items.Add("另存为独立的新定义");
        foreach (var def in view.Definitions) target.Items.Add("关联已有定义：" + def.Value);
        var add = new Button { Content = "记录此行的选择" };
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "尚未选择任何映射。" };
        add.Click += (_, _) =>
        {
            if (rows.SelectedIndex < 0 || target.SelectedIndex < 0) return;
            var row = view.Rows[rows.SelectedIndex];
            decisions[row.Row] = new QueueIdentityChoice(row.Row, target.SelectedIndex == 0 ? null : view.Definitions[target.SelectedIndex-1].Key);
            summary.Text = string.Join("；", decisions.Values.OrderBy(d => d.Row).Select(d =>
                $"第 {d.Row + 1} 行 → {d.DefinitionId ?? "新定义"}"));
        };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"所选文件含 {view.Rows.Count} 个脚本。后台将备份当前任务并导入，保留源文件，不启动任务。" });
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "只对你选中的行应用映射。关联保留目标定义内容；另存保留旧脚本内容。其他冲突不会自动处理，取消不会清理源文件。" });
        panel.Children.Add(rows); panel.Children.Add(target); panel.Children.Add(add); panel.Children.Add(summary);
        var accepted = await Ask("核对历史来源与目标定义", panel, "按选择复核并导入");
        return accepted == ContentDialogResult.Primary
            ? new(view.SourceHash, view.Revision, decisions.Values.OrderBy(x => x.Row).ToList()) : null;
    }

    private void Jump(string tag) => DispatcherQueue.TryEnqueue(() => VM.Navigate(tag));
    private void OnJump(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string tag }) Jump(tag);
    }

    private bool CanManageBackup()
    {
        if (CanEditLibrary && VM.IsCurrentEditor(_calendar) && !_form.LibraryBusy && !LibraryDraft) return true;
        Inform("暂时无法操作", "请等待任务结束，保存任务和排期后返回设置总览。");
        return false;
    }

    private async void OnBackup(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!CanManageBackup()) return;
        await VM.BackupCalendarAsync(_calendar);
        if (IsLoaded) Inform("任务与排期已备份", "备份保存在后台数据目录的 backups/calendar-import 下。", InfoBarSeverity.Success);
    });

    private async void OnRestoreBackup(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!CanManageBackup()) return;
        var editor = _calendar;
        var folder = await DialogHelper.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(folder)) return;
        if (!Yes(await DialogHelper.ShowMessageAsync("恢复任务库与日历？",
            "恢复前会自动备份当前文件。保留现有派发记录及启动模式，不修改旧版任务。仅选择你信任的本机备份。", "取消", "备份并恢复"))) return;
        if (!IsLoaded || !ReferenceEquals(editor, _calendar) || !CanManageBackup()) return;
        await VM.RestoreCalendarAsync(editor, folder);
        if (!IsLoaded) return;
        LoadWorkspace();
        if (_ready) Inform("已恢复任务库与日历", "请预览后续安排并核对通道路径。", InfoBarSeverity.Success);
    });
    private void ReturnToCalendar() { _retainLocation = true; Jump(_returnTo ?? DayTag); }
}
