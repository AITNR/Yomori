using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class TasksPage
{
    // 队列保留在原可视树中，返回时沿用通道、滚动位置和撤销栈。
    private TaskConfig? _settingsTask;
    private string? _settingsGroup;
    private string? _settingsChannel;
    private bool _changingSettings;
    private bool _syncingSettingsPicker;
    private bool _settingsTaskPickerRefreshPending;
    private bool _narrowTasks;
    private double _quickScroll;

    // 切换通道前总览也要退出，否则任务选择与旧页标题可能不一致。
    internal bool HasScriptSettingsDraft => LibraryOwner is null && (_settingsTask is not null ||
        _detailDirty || LegacyTasks.HasPendingDrafts || _editingSubtaskDraft is not null ||
        _pendingTaskToggles.Count != 0 || _pendingScopeToggles.Count != 0);

    internal async Task<bool> SaveScriptSettingsDraftAsync()
    {
        if (LibraryBusy) return false;
        if (!FlushScopeToggles() || !FlushTaskToggles()) return false;
        return CommitPendingFormEdits();
    }

    private bool IsSettingsTarget(TaskConfig task)
    {
        if (TaskCompatibilityGuard.IsLegacyMasTask(task) || !task.IsScriptTask) return false;
        if (LibraryOwner is not null) return ReferenceEquals(EditorTask, task);
        return LegacyTasks.Tasks.Contains(task) && LegacyTasks.ScopeTasks.Contains(task)
            && ReferenceEquals(LegacyTasks.SelectedTask, task) && task.ChannelId == _settingsChannel;
    }

    private void OnOpenScriptSettings(object sender, RoutedEventArgs e)
    {
        if (LegacyTasks.SelectedTask is { IsScriptTask: true } task) OpenScriptSettings(task);
    }

    // 手动添加和目录添加在任务创建并选中后也走这一入口。
    private void OpenScriptSettings(TaskConfig task, string? group = null)
    {
        if (TaskCompatibilityGuard.IsLegacyMasTask(task))
        {
            LegacyTaskNotice.IsOpen = true;
            return;
        }
        if (!_isPageLoaded || _changingSettings || !task.IsScriptTask || !LegacyTasks.ScopeTasks.Contains(task)
            || !ReferenceEquals(LegacyTasks.SelectedTask, task) || !CommitPendingFormEdits()) return;

        if (!FlushTaskToggles() || !FlushScopeToggles()) return;
        if (_settingsTask is null) _quickScroll = DetailScrollViewer.VerticalOffset;
        _detailStoryboard?.Stop();
        DetailContent.Opacity = 1;
        DetailTranslate.X = 0;
        _settingsTask = task;
        _settingsChannel = task.ChannelId;
        _settingsGroup = null;
        ApplySettingsLayout();
        SyncForm();
        RefreshSettingsTaskPicker(task);
        SyncSettingsHeader(task);
        if (group is not null) EnterSettingsGroup(group);
        else FocusSettings(LaunchCard);
    }

    private void ApplySettingsLayout()
    {
        var open = _settingsTask is not null;
        ChannelPane.Visibility = QueuePane.Visibility = DetailHeading.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        SettingsHeader.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(DetailPane, open ? 0 : 2);
        Grid.SetColumnSpan(DetailPane, open ? 3 : 1);
        DetailPane.MaxWidth = open ? 1040 : double.PositiveInfinity;
        SetNarrowLayout(_narrowTasks);
    }

    private void SyncSettingsHeader(TaskConfig task)
    {
        SettingsTaskName.Text = task.DisplayName;
        SettingsContext.Text = $"普通脚本  ·  {VM.ScopeOwnerText}  ·  第 {task.ScopeOrder} 项";
        SettingsIcon.ProjectId = task.ScriptProjectId;
        SettingsIcon.TaskName = task.Name;
        SettingsIcon.ScriptPath = task.ScriptPath;
    }

    private void RefreshSettingsTaskPicker(TaskConfig task)
    {
        if (SettingsTaskPicker.IsDropDownOpen)
        {
            _settingsTaskPickerRefreshPending = true;
            return;
        }
        _settingsTaskPickerRefreshPending = false;
        _syncingSettingsPicker = true;
        try
        {
            SettingsTaskPicker.Items.Clear();
            foreach (var item in LegacyTasks.ScopeTasks.Where(t => t.IsScriptTask && !TaskCompatibilityGuard.IsLegacyMasTask(t)))
            {
                var entry = new ComboBoxItem
                {
                    Content = $"{item.ScopeOrder:00}  {item.DisplayName} · 普通",
                    Tag = item,
                };
                SettingsTaskPicker.Items.Add(entry);
                if (ReferenceEquals(task, item)) SettingsTaskPicker.SelectedItem = entry;
            }
            SettingsTaskPicker.IsEnabled = SettingsTaskPicker.Items.Count > 1;
        }
        finally { _syncingSettingsPicker = false; }
    }

    private void SelectSettingsTaskPickerItem(TaskConfig task)
    {
        object? selected = null;
        foreach (var entry in SettingsTaskPicker.Items)
        {
            if (entry is ComboBoxItem { Tag: TaskConfig tagged } && ReferenceEquals(tagged, task))
            {
                selected = entry;
                break;
            }
        }
        if (ReferenceEquals(SettingsTaskPicker.SelectedItem, selected)) return;

        _syncingSettingsPicker = true;
        try
        {
            SettingsTaskPicker.SelectedItem = selected;
        }
        finally { _syncingSettingsPicker = false; }
    }

    private void OnSettingsTaskPickerDropDownClosed(object sender, object e)
    {
        if (!_settingsTaskPickerRefreshPending) return;
        var generation = _loadGeneration;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsCurrentPage(generation) || _changingSettings || _settingsTask is not { } task ||
                !IsSettingsTarget(task)) return;
            RefreshSettingsTaskPicker(task);
        });
    }

    private void SyncSettingsSections(TaskConfig task)
    {
        var open = ReferenceEquals(task, _settingsTask);
        var overview = open && _settingsGroup is null;
        var legacy = TaskCompatibilityGuard.IsLegacyMasTask(task);
        var host = open && _settingsGroup == "host";
        var launch = open && _settingsGroup == "script";
        static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

        SettingsOverview.Visibility = Show(overview);
        FormHost.Visibility = Show(!overview && _editingSubtaskDraft is null);
        OwnerBar.Visibility = Show(!open && _editingSubtaskDraft is null);
        TaskTiming.Visibility = Show(task.IsScriptTask && (legacy ? !open : (!open || host)));
        TaskTimeoutSettings.Visibility = Show(!legacy);
        TaskNameBox.Visibility = Show(task.IsWaitTask || launch || host || (legacy && !open));
        OpenSettingsButton.Visibility = Show(!open && !legacy);
        BasicSection.Visibility = JudgeSection.Visibility = Show(launch);
        AdvancedRoot.Visibility = Show(host);
        AdvancedSection.Visibility = Show(host);
        LogSection.Visibility = Show(open && _settingsGroup == "log");
        SettingsSteps.Visibility = Show(open && _settingsGroup == "subtask");
        if (!open)
        {
            DetailTitle.Text = task.IsScriptTask ? "快捷设置" : task.IsWaitTask ? "等待设置" : "收尾设置";
            return;
        }

        SettingsBackLabel.Text = overview ? "返回编排" : "返回总览";
        SettingsHome.Visibility = Show(!overview);
        SettingsOverviewTitle.Visibility = Show(overview);
        SettingsSavePanel.Visibility = Show(!overview);
        SettingsSeparator.Visibility = SettingsGroupTitle.Visibility = Show(!overview);
        SettingsGroupTitle.Text = _settingsGroup switch
        {
            "script" => "启动与完成判断",
            "log" => "外部日志",
            "subtask" => "子任务",
            "host" => "Yomori 管理",
            _ => string.Empty,
        };
        if (overview) RefreshSettingsOverview(task);
        if (LibraryOwner is not null)
        {
            LegacyTaskToggle.Visibility = Visibility.Collapsed;
            SettingsOverview.Visibility = Visibility.Collapsed;
            SettingsHeader.Visibility = Visibility.Collapsed;
            if (overview) LibraryOwner.ShowOverview();
        }
        if (_editingSubtaskDraft is not null) SettingsBackLabel.Text = "返回子任务";
    }

    private void RefreshSettingsOverview(TaskConfig task)
    {
        var source = "普通脚本";
        LaunchBadge.Text = AccountBadge.Text = PlanBadge.Text = source;
        HostBadge.Text = "Yomori 管理";
        LaunchTitle.Text = "启动与完成判断";
        AccountTitle.Text = "外部日志";
        AccountGlyph.Glyph = "\uE8A5";
        PlanTitle.Text = "子任务";
        PlanGlyph.Glyph = "\uE8FD";
        HostTitle.Text = "Yomori 管理";
        LaunchSummary.Text = $"{(task.HasScriptPath ? "已配置脚本路径" : "待配置脚本路径")}  ·  {WaitModes.Label(task.WaitMode)}";
        AccountSummary.Text = task.ExternalLogEnabled
            ? (task.ExternalLogActive ? "已启用日志采集" : "已启用 · 待配置日志路径")
            : "未启用 · 可设置日志路径、编码和关键词";
        PlanSummary.Text = task.HasSubtasks
            ? $"共 {task.Subtasks.Count} 项，已启用 {task.Subtasks.Count(step => step.Enabled)} 项"
            : "尚无子任务 · 可添加脚本或截图操作";
        PlanCard.Visibility = Visibility.Visible;
        var timeout = task.TimeoutMinutes == 0 ? "不限时" : $"{task.TimeoutMinutes} 分钟 · {TimeoutActions.Label(task.TimeoutAction)}";
        HostSummary.Text = $"{(task.Enabled ? "已启用" : "已停用")}  ·  {timeout}";
        LaunchCard.IsEnabled = AccountCard.IsEnabled = PlanCard.IsEnabled = true;
        ArrangeSettingsCards(SettingsOverview.ActualWidth);
        foreach (var (card, title, summary) in new[]
        {
            (LaunchCard, LaunchTitle, LaunchSummary), (AccountCard, AccountTitle, AccountSummary),
            (PlanCard, PlanTitle, PlanSummary), (HostCard, HostTitle, HostSummary),
        })
        {
            AutomationProperties.SetName(card, $"{title.Text}，{summary.Text}");
        }
    }

    private void OnSettingsHeaderSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 高 DPI 或侧边状态区展开时，先为任务切换留出空间。
        var compact = e.NewSize.Width < 590;
        SettingsTaskPicker.MaxWidth = compact ? 142 : 255;
        SettingsSaveStatus.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        SettingsIcon.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        SettingsTaskName.FontSize = compact ? 15 : 18;
    }

    private void OnOverviewSizeChanged(object sender, SizeChangedEventArgs e) => ArrangeSettingsCards(e.NewSize.Width);

    private void ArrangeSettingsCards(double width)
    {
        var columns = width < 610 ? 1 : 2;
        var index = 0;
        foreach (var card in new[] { LaunchCard, AccountCard, PlanCard, HostCard })
        {
            if (card.Visibility == Visibility.Collapsed) continue;
            Grid.SetColumnSpan(card, 2 / columns);
            Grid.SetColumn(card, index % columns);
            Grid.SetRow(card, index / columns);
            index++;
        }
    }

    private void OnSettingsCardClick(object sender, RoutedEventArgs e)
    {
        if (_settingsTask is not { } task || _settingsGroup is not null) return;
        EnterSettingsGroup(sender == LaunchCard ? "script" : sender == HostCard ? "host"
            : sender == AccountCard ? "log" : "subtask");
    }

    private async void EnterSettingsGroup(string group)
    {
        if (_changingSettings || _settingsTask is not { } task || !IsSettingsTarget(task)) return;
        _changingSettings = true;
        try
        {
            _settingsGroup = group;
            SyncSettingsSections(task);
            if (group == "log") LogSection.IsExpanded = true;
            else if (group == "host") AdvancedRoot.IsExpanded = true;
            else if (group == "script") BasicSection.IsExpanded = true;

            if (LibraryOwner is null) FocusSettings(SettingsBack);
        }
        catch (Exception error)
        {
            FailureLog.Write("task-edit.settings-group", error);
            if (_isPageLoaded)
            {
                _settingsGroup = null;
                SyncSettingsSections(task);
                ShowToggleNotice("无法打开脚本设置，请稍后重试。", "知道了", null);
            }
        }
        finally { _changingSettings = false; }
    }

    private void FocusSettings(Control control, double offset = 0)
    {
        var generation = _loadGeneration;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsCurrentPage(generation) || control.Visibility != Visibility.Visible) return;
            control.Focus(FocusState.Programmatic);
            DetailScrollViewer.ChangeView(null, offset, null, true);
        });
    }

    private async void OnSettingsBack(object sender, RoutedEventArgs e)
    {
        if (_editingSubtaskDraft is not null)
        {
            if (CommitPendingFormEdits()) EndSubtaskEdit(commit: false);
            return;
        }
        if (_settingsGroup is null) await TryLeaveScriptSettingsAsync();
        else await ReturnToOverviewAsync();
    }

    private async void OnSettingsHome(object sender, RoutedEventArgs e) => await ReturnToOverviewAsync();

    private async Task ReturnToOverviewAsync()
    {
        if (_settingsTask is not { } task) return;
        var generation = _loadGeneration;
        var from = _settingsGroup;
        if (!await FinishSettingsEditAsync() || !IsCurrentPage(generation)) return;
        if (!IsSettingsTarget(task))
        {
            CloseSettingsView();
            return;
        }
        _settingsGroup = null;
        RefreshSettingsTaskPicker(task);
        SyncSettingsHeader(task);
        RefreshScriptSummary(task);
        SyncSettingsSections(task);
        FocusSettings(from switch
        {
            "host" => HostCard,
            "plan" or "subtask" => PlanCard,
            "account" or "log" => AccountCard,
            _ => LaunchCard,
        });
    }

    private Task<bool> FinishSettingsEditAsync()
    {
        if (_changingSettings) return Task.FromResult(false);
        _changingSettings = true;
        try
        {
            if (!CommitPendingFormEdits()) return Task.FromResult(false);
            if (!FlushTaskToggles() || !FlushScopeToggles()) return Task.FromResult(false);
            ClearSubtaskEditState();
            return Task.FromResult(true);
        }
        finally { _changingSettings = false; }
    }

    internal async Task<bool> TryLeaveScriptSettingsAsync()
    {
        if (_settingsTask is null) return !HasScriptSettingsDraft || await FinishSettingsEditAsync();
        if (!await FinishSettingsEditAsync()) return false;
        if (!_isPageLoaded) return true;
        CloseSettingsView();
        FocusSettings(OpenSettingsButton, _quickScroll);
        return true;
    }

    private void CloseSettingsView()
    {
        ResetSettingsLayout();
        SyncForm();
    }

    private void ResetSettingsLayout()
    {
        _settingsTask = null;
        _settingsChannel = null;
        _settingsGroup = null;
        SettingsOverview.Visibility = Visibility.Collapsed;
        _settingsTaskPickerRefreshPending = false;
        ApplySettingsLayout();
    }

    private async void OnSettingsTaskChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSettingsPicker || _settingsTask is not { } current ||
            SettingsTaskPicker.SelectedItem is not ComboBoxItem { Tag: TaskConfig target }
            || ReferenceEquals(target, current)) return;

        var generation = _loadGeneration;
        // 先处理旧任务的未保存内容，再切换实际选中项。
        if (!await FinishSettingsEditAsync())
        {
            SyncSettingsHeader(current);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsCurrentPage(generation) || _changingSettings || !ReferenceEquals(_settingsTask, current)) return;
                SelectSettingsTaskPickerItem(current);
            });
            return;
        }
        if (!IsCurrentPage(generation)) return;
        if (!IsSettingsTarget(current) || !LegacyTasks.ScopeTasks.Contains(target) || !target.IsScriptTask ||
            target.ChannelId != _settingsChannel)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsCurrentPage(generation) || _changingSettings || !ReferenceEquals(_settingsTask, current)) return;
                CloseSettingsView();
                ShowToggleNotice("通道任务已变更，请重新选择脚本。", "知道了", null);
            });
            return;
        }
        _settingsGroup = null;
        _quickScroll = 0;
        _settingsTask = target;
        LegacyTasks.SelectedTask = target;
        SyncSettingsHeader(target);
        FocusSettings(LaunchCard);
    }
}
