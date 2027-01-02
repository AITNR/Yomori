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
    }

    private void OnSearch(object sender, TextChangedEventArgs e)
    {
        if (_workspaceView != null) { RenderWorkspaceList(); return; }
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
        if (!VM.CanEdit || VM.IsRunning)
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
        if (Draft is not { } task) return;
        var box = new TextBox { Text = task.Name, Header = "任务名称", MaxLength = 120 };
        if (Yes(await Ask("修改名称", box, "确定")) && !string.IsNullOrWhiteSpace(box.Text))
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
        if (VM.IsRunning || !VM.CanEdit) { Inform("暂时无法创建", "请先等待运行结束。"); return; }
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

    internal bool PersistDraft()
    {
        try
        {
            if (Draft is null || string.IsNullOrWhiteSpace(Draft.Name))
            {
                Inform("请输入任务名称", "可在设置总览点击名称右侧的编辑按钮。", InfoBarSeverity.Warning);
                return false;
            }
            _library.Save();
            VM.RefreshCalendarClock();
            RenderList();
            if (!_form.EditingLibraryGroup) ShowOverview();
            Inform("任务已保存", "后续执行会使用新配置，已启动的任务不受影响。", InfoBarSeverity.Success);
            return true;
        }
        catch (Exception ex) { FailureLog.Write("task-library.persist-draft", ex); Report(ex); return false; }
    }

    internal async Task<bool> SaveLibraryAsync()
    {
        if (Draft is null) return true;
        if (_form.LibraryBusy || !_form.CommitLibraryFields()) return false;
        if (!_library.IsNew && !_library.IsDirty && !_form.PendingLibraryInput) return true;
        var count = References().Count();
        if (count > 0 && !Yes(await DialogHelper.ShowMessageAsync("更新共享任务？",
            $"该任务用于 {count} 条安排，保存会影响它们后续的执行。可返回总览另存为独立任务。", "取消", "保存"))) return false;
        if (_form.EditingLibraryGroup && !await _form.SaveScriptSettingsDraftAsync()) return false;
        return (!_library.IsNew && !_library.IsDirty) || PersistDraft();
    }

    private async Task<bool> LeaveLibraryAsync()
    {
        if (_form.LibraryBusy) return false;
        if (_form.EditingLibraryGroup)
        {
            if (!await _form.FinishLibraryGroupAsync()) return false;
            ShowOverview();
        }
        if (!_library.IsNew && !_library.IsDirty) return true;
        var choice = await DialogHelper.ShowMessageAsync("保存任务修改？",
            $"「{Draft?.DisplayName}」有未保存的内容，涉及 {References().Count()} 条安排。", "继续编辑", "保存", "放弃");
        if (choice == ContentDialogResult.Primary) return PersistDraft();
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

    private async Task MoreAsync()
    {
        if (_library.IsNew || _library.IsDirty || _calendar.IsDirty)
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
            _library.ReplaceReferences(item.Id, targets[target.SelectedIndex].Id);
        }
        else
        {
            if (!Yes(await DialogHelper.ShowMessageAsync(choices.SelectedItem.ToString()!,
                $"「{item.Task.DisplayName}」当前用于 {References().Count()} 条安排。归档后将跳过执行，有引用的任务无法删除。", "取消", "确认"))) return;
            if (choices.SelectedIndex == 2) _library.Delete(item.Id);
            else _library.Archive(item.Id, !item.Archived);
        }
        VM.RefreshCalendarClock();
        _calendar.Reload();
        _library.Reload();
        RenderPage();
    }

    private async void OnImport(object sender, RoutedEventArgs e) => await RunAsync(ImportAsync);
    private async Task ImportAsync()
    {
        if (_calendar.IsDirty || VM.IsRunning)
        {
            Inform("暂时无法导入", "请先保存排期并等待执行结束。");
            return;
        }
        bool Clean() => IsLoaded && !VM.IsRunning && !_calendar.IsDirty && !_library.IsDirty && !_library.IsNew &&
            !_form.LibraryBusy && !_form.EditingLibraryGroup && !_form.PendingLibraryInput;
        if (!Clean()) { Inform("暂时无法导入", "请先保存任务定义和排期草稿。"); return; }
        var revision = _calendar.Document.Revision;
        var pending = VM.PendingQueueMigration;
        if (pending is { Complete: false })
        {
            if (VM.InspectQueueIdentities(null) is not { } installed)
            { Inform("安装目录迁移尚未完成", string.Join(Environment.NewLine, pending.Problems)); return; }
            var decided = await ChooseMappings(installed, pending);
            if (decided is null || !Clean()) return;
            var resolved = VM.ResolveInstalledQueue(decided);
            Inform(resolved.Complete ? "已完成迁移，请重启" : "迁移仍未完成",
                resolved.Complete ? "历史数据和备份已保留。请重启再执行或保存，当前不会派发任务。" :
                    string.Join(Environment.NewLine, resolved.Problems));
            return;
        }
        var picker = await DialogHelper.PickOpenFileAsync(("历史设置或备份", "*.json"));
        if (string.IsNullOrWhiteSpace(picker) || !Clean()) return;
        if (!Yes(await DialogHelper.ShowMessageAsync("导入所选历史备份？",
            "只读取所选文件。旧队列转成每日循环里的手动时段，不修改源文件，也不会开始执行。", "取消", "备份并导入"))) return;
        if (!Clean()) return;
        var result = VM.ImportHistoricalQueue(picker, revision);
        if (!result.Complete && VM.InspectQueueIdentities(picker) is { } selected)
        {
            var decisions = await ChooseMappings(selected, result);
            if (decisions is null || !Clean()) return;
            result = VM.ImportHistoricalQueue(picker, revision, decisions);
        }
        if (!result.Complete) { Inform("未导入", string.Join(Environment.NewLine, result.Problems)); return; }
        _calendar.Reload();
        _library.Reload();
        RenderPage();
        Inform("导入完成", result.Backup is null ? "所选文件没有旧队列，未修改编排。" : "已保留原文件和备份，可在每日循环查看手动时段。");
    }

    private async Task<QueueIdentityDecisions?> ChooseMappings(QueueIdentityView view, QueueUpgradeResult pending)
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
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = string.Join(Environment.NewLine, pending.Problems) +
            (pending.Backup is null ? "" : Environment.NewLine + "备份：" + pending.Backup) });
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
        if (_ready && !_form.LibraryBusy && !_form.EditingLibraryGroup && !_library.IsDirty && !_library.IsNew &&
            !_calendar.IsDirty && !VM.IsRunning) return true;
        Inform("暂时无法操作", "请等待任务结束，保存任务和排期后返回设置总览。");
        return false;
    }

    private async void OnBackup(object sender, RoutedEventArgs e) => await RunAsync(() =>
    {
        if (CanManageBackup())
        {
            VM.BackupCalendarImport();
            Inform("已备份磁盘上的任务与排期", Path.Combine(AppPaths.BaseDir, "backups", "calendar-import"), InfoBarSeverity.Success);
        }
        return Task.CompletedTask;
    });

    private async void OnRestoreBackup(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!CanManageBackup()) return;
        var folder = await DialogHelper.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(folder)) return;
        if (!Yes(await DialogHelper.ShowMessageAsync("恢复任务库与日历？",
            "恢复前会自动备份当前文件。保留现有派发记录及启动模式，不修改旧版任务。仅选择你信任的本机备份。", "取消", "备份并恢复"))) return;
        if (!CanManageBackup()) return;
        VM.BackupCalendarImport();
        if (!OrchestrationBackup.RestoreCalendarV2(folder, Path.Combine(AppPaths.BaseDir, OrchestrationBackup.CalendarV2FileName)))
            throw new InvalidOperationException("恢复期间配置发生变化，请刷新后重试。");
        VM.RefreshCalendarClock();
        LoadWorkspace();
        if (_ready) Inform("已恢复任务库与日历", "请预览后续安排并核对通道路径。", InfoBarSeverity.Success);
    });
    private void ReturnToCalendar() { _retainLocation = true; Jump(_returnTo ?? DayTag); }
}
