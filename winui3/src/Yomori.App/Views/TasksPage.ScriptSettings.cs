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
    internal bool HasScriptSettingsDraft => _settingsTask is not null;

    internal async Task<bool> SaveScriptSettingsDraftAsync()
    {
        if (_changingSettings) return false;
        if (!HasMasDraft)
        {
            FlushTaskToggles();
            return CommitPendingFormEdits();
        }
        _changingSettings = true;
        try
        {
            return await SaveMasDraftAsync();
        }
        finally { _changingSettings = false; }
    }

    private bool IsSettingsTarget(TaskConfig task) =>
        LibraryOwner is not null ? task.IsScriptTask && ReferenceEquals(EditorTask, task) :
        task.IsScriptTask && VM.Tasks.Contains(task) && VM.ScopeTasks.Contains(task)
        && ReferenceEquals(VM.SelectedTask, task) && task.ChannelId == _settingsChannel;

    private void OnOpenScriptSettings(object sender, RoutedEventArgs e)
    {
        if (VM.SelectedTask is { IsScriptTask: true } task) OpenScriptSettings(task);
    }

    // 手动添加和目录添加在任务创建并选中后也走这一入口。
    private void OpenScriptSettings(TaskConfig task, string? group = null)
    {
        if (!_isPageLoaded || _changingSettings || !task.IsScriptTask || !VM.ScopeTasks.Contains(task)
            || !ReferenceEquals(VM.SelectedTask, task) || !CommitPendingFormEdits()) return;

        FlushTaskToggles();
        if (_settingsTask is null) _quickScroll = DetailScrollViewer.VerticalOffset;
        _detailStoryboard?.Stop();
        DetailContent.Opacity = 1;
        DetailTranslate.X = 0;
        _settingsTask = task;
        _settingsChannel = task.ChannelId;
        _settingsGroup = null;
        ApplySettingsLayout();
        // 新任务先选中，随后才写入目录或 MAS 元数据。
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
        SettingsContext.Text = $"{(task.MasPlugin is null ? "普通脚本" : "MAS 插件")}  ·  {VM.ScopeOwnerText}  ·  第 {task.ScopeOrder} 项";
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
            foreach (var item in VM.ScopeTasks.Where(t => t.IsScriptTask))
            {
                var entry = new ComboBoxItem
                {
                    Content = $"{item.ScopeOrder:00}  {item.DisplayName} · {(item.MasPlugin is null ? "普通" : "MAS")}",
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
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isPageLoaded || _changingSettings || _settingsTask is not { } task ||
                !IsSettingsTarget(task)) return;
            RefreshSettingsTaskPicker(task);
        });
    }

    private void SyncSettingsSections(TaskConfig task)
    {
        var open = ReferenceEquals(task, _settingsTask);
        var overview = open && _settingsGroup is null;
        var mas = task.MasPlugin is not null;
        var host = open && _settingsGroup == "host";
        var launch = open && !mas && _settingsGroup == "script";
        var plugin = open && mas && _settingsGroup is "script" or "account" or "plan";
        static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

        SettingsOverview.Visibility = Show(overview);
        MasGroupHost.Visibility = Show(plugin);
        MasGroupHost.IsEnabled = VM.CanEdit && !VM.IsRunning;
        FormHost.Visibility = Show(!overview && !plugin && _editingSubtaskDraft is null);
        OwnerBar.Visibility = Show(!open && _editingSubtaskDraft is null);
        TaskTiming.Visibility = Show(task.IsScriptTask && (!open || host));
        TaskNameBox.Visibility = Show(task.IsWaitTask || launch || (host && mas));
        OpenSettingsButton.Visibility = Show(!open);
        BasicSection.Visibility = JudgeSection.Visibility = Show(launch);
        AdvancedRoot.Visibility = Show(host);
        AdvancedSection.Visibility = Show(host && !mas);
        LogSection.Visibility = Show(open && !mas && _settingsGroup == "log");
        SettingsSteps.Visibility = Show(open && !mas && _settingsGroup == "subtask");
        MasDetails.Visibility = Show(host && mas);
        if (!open)
        {
            DetailTitle.Text = task.IsScriptTask ? "快捷设置" : task.IsWaitTask ? "等待设置" : "收尾设置";
            return;
        }

        SettingsBackLabel.Text = overview ? "返回编排" : "返回总览";
        SettingsHome.Visibility = Show(!overview);
        SettingsOverviewTitle.Visibility = Show(overview);
        SettingsSavePanel.Visibility = Show(!overview && !plugin);
        SettingsSeparator.Visibility = SettingsGroupTitle.Visibility = Show(!overview);
        SettingsGroupTitle.Text = _settingsGroup switch
        {
            "script" => mas ? "脚本" : "启动与完成判断",
            "account" => "账号",
            "plan" => "计划",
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
        var mas = task.MasPlugin is not null;
        var hasPlan = true;
        var source = mas ? "MAS 插件" : "普通脚本";
        LaunchBadge.Text = AccountBadge.Text = PlanBadge.Text = source;
        HostBadge.Text = "Yomori 管理";
        LaunchTitle.Text = mas ? "脚本" : "启动与完成判断";
        AccountTitle.Text = mas ? "账号" : "外部日志";
        AccountGlyph.Glyph = mas ? "\uE77B" : "\uE8A5";
        PlanTitle.Text = mas ? "计划" : "子任务";
        PlanGlyph.Glyph = mas ? "\uE787" : "\uE8FD";
        HostTitle.Text = "Yomori 管理";
        if (mas)
        {
            var profileSummary = GetMasCardSummary(task);
            hasPlan = profileSummary.HasPlan;
            LaunchSummary.Text = $"{profileSummary.Script}  ·  仅本任务内的账号共享脚本设置";
            AccountSummary.Text = profileSummary.Account;
            PlanSummary.Text = profileSummary.Plan;
        }
        else
        {
            LaunchSummary.Text = $"{(task.HasScriptPath ? "已配置脚本路径" : "待配置脚本路径")}  ·  {WaitModes.Label(task.WaitMode)}";
            AccountSummary.Text = task.ExternalLogEnabled
                ? (task.ExternalLogActive ? "已启用日志采集" : "已启用 · 待配置日志路径")
                : "未启用 · 可设置日志路径、编码和关键词";
            PlanSummary.Text = task.HasSubtasks
                ? $"共 {task.Subtasks.Count} 项，已启用 {task.Subtasks.Count(step => step.Enabled)} 项"
                : "尚无子任务 · 可添加脚本或截图操作";
        }
        PlanCard.Visibility = hasPlan ? Visibility.Visible : Visibility.Collapsed;
        var timeout = task.TimeoutMinutes == 0 ? "不限时" : $"{task.TimeoutMinutes} 分钟 · {TimeoutActions.Label(task.TimeoutAction)}";
        HostSummary.Text = $"{(task.Enabled ? "已启用" : "已停用")}  ·  {timeout}";
        LaunchCard.IsEnabled = AccountCard.IsEnabled = PlanCard.IsEnabled = !mas || (VM.CanEdit && !VM.IsRunning);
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
        var mas = task.MasPlugin is not null;
        EnterSettingsGroup(sender == LaunchCard ? "script" : sender == HostCard ? "host"
            : sender == AccountCard ? (mas ? "account" : "log") : (mas ? "plan" : "subtask"));
    }

    private async void EnterSettingsGroup(string group)
    {
        if (_changingSettings || _settingsTask is not { } task || !IsSettingsTarget(task)) return;
        if (task.MasPlugin is not null && group != "host" && (!VM.CanEdit || VM.IsRunning)) return;
        _changingSettings = true;
        try
        {
            _settingsGroup = group;
            SyncSettingsSections(task);
            if (task.MasPlugin is not null && group != "host")
            {
                await ShowMasGroupAsync(task, group);
                if (!_isPageLoaded || !IsSettingsTarget(task) || _settingsGroup != group) return;
                if (MasGroupHost.Content is null)
                {
                    _settingsGroup = null;
                    SyncSettingsSections(task);
                }
            }
            else if (group == "log") LogSection.IsExpanded = true;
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
                ShowToggleNotice("无法打开设置，请确认脚本配置和插件组件可用。", "知道了", null);
            }
        }
        finally { _changingSettings = false; }
    }

    private void FocusSettings(Control control, double offset = 0)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isPageLoaded || control.Visibility != Visibility.Visible) return;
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
        var from = _settingsGroup;
        if (!await FinishSettingsEditAsync() || !_isPageLoaded) return;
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

    private async Task<bool> FinishSettingsEditAsync()
    {
        if (_changingSettings) return false;
        _changingSettings = true;
        try
        {
            if (!HasMasDraft && !CommitPendingFormEdits()) return false;
            FlushTaskToggles();
            if (HasMasDraft && !await ConfirmMasDraftLeaveAsync()) return false;
            MasGroupHost.Content = null;
            ClearSubtaskEditState();
            return true;
        }
        finally { _changingSettings = false; }
    }

    internal async Task<bool> TryLeaveScriptSettingsAsync()
    {
        if (_settingsTask is null) return true;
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
        SettingsOverview.Visibility = MasGroupHost.Visibility = Visibility.Collapsed;
        MasGroupHost.Content = null;
        _settingsTaskPickerRefreshPending = false;
        ApplySettingsLayout();
    }

    private async void OnSettingsTaskChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSettingsPicker || _settingsTask is not { } current ||
            SettingsTaskPicker.SelectedItem is not ComboBoxItem { Tag: TaskConfig target }
            || ReferenceEquals(target, current)) return;

        // 先处理旧任务的未保存内容，再切换实际选中项。
        if (!await FinishSettingsEditAsync())
        {
            SyncSettingsHeader(current);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isPageLoaded || _changingSettings || !ReferenceEquals(_settingsTask, current)) return;
                SelectSettingsTaskPickerItem(current);
            });
            return;
        }
        if (!_isPageLoaded) return;
        if (!IsSettingsTarget(current) || !VM.ScopeTasks.Contains(target) || !target.IsScriptTask ||
            target.ChannelId != _settingsChannel)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isPageLoaded || _changingSettings || !ReferenceEquals(_settingsTask, current)) return;
                CloseSettingsView();
                ShowToggleNotice("通道任务已变更，请重新选择脚本。", "知道了", null);
            });
            return;
        }
        _settingsGroup = null;
        _quickScroll = 0;
        _settingsTask = target;
        VM.SelectedTask = target;
        SyncSettingsHeader(target);
        FocusSettings(LaunchCard);
    }
}
