// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Editing;
using Yomori.ViewModels;
using TaskMoveSource = Yomori.ViewModels.MainViewModel.LegacyTaskPageSession.MoveSource;
using SubtaskMoveSource = Yomori.ViewModels.MainViewModel.LegacyTaskPageSession.SubMoveSource;
using SubtaskEditToken = Yomori.ViewModels.MainViewModel.LegacyTaskPageSession.SubtaskEditToken;

namespace Yomori.Views;

/// <summary>
/// 任务执行页 —— **按执行通道编排任务**（计划书 <c>docs/tasks-by-channel-plan.md</c>）。
///
/// 页面只做三件事：把 VM 的「通道 / 通道内任务」视图显示出来、把按钮转发给 VM、同步选中态。
/// 排序、改归属、重编序号这些逻辑全在 <see cref="TaskScopePlanner"/>（纯函数，可脱离 WinUI 测）——
/// 塞进页面里就没法写冒烟了。
/// </summary>
public sealed partial class TasksPage : Page, ITaskDraftPage
{
    private readonly TaskEditHistory _undoActions = new();
    private bool _syncing;
    private bool _isPageLoaded;
    private long _loadGeneration;
    private bool _syncingExpander;
    private TaskConfig? _expanderTask;
    private readonly Dictionary<TaskConfig, DetailExpandState> _expanderMemory = new();

    private readonly record struct DetailExpandState(bool Basic, bool Judge, bool Advanced, bool Subtask);

    /// <summary>
    /// VM.PropertyChanged 的处理器 —— **必须是具名字段并在 Unloaded 里退订**。
    /// </summary>
    private readonly PropertyChangedEventHandler _vmPropertyChanged;
    private readonly Action _onConfigSaved;

    public TasksPage()
    {
        InitializeComponent();

        TimeoutActionBox.ItemsSource = VM.TimeoutActionItems;
        WaitModeBox.ItemsSource = VM.WaitModeItems;

        // 任务类型由「添加任务」下拉决定，详情不再提供类型单选（P0-C1）。
        WaitTimingBox.ItemsSource = VM.WaitTimingItems;
        PostTaskActionBox.ItemsSource = VM.PostTaskActionItems;

        _vmPropertyChanged = OnViewModelPropertyChanged;
        _onConfigSaved = OnViewModelConfigSaved;

        // WinUI 3 没有 TextBox.TextChangedEvent / UIElement.LostFocusEvent 这种
        // 静态 RoutedEvent 标识符，不能走 AddHandler；改为 Loaded 时遍历子树挂普通事件。
        FormHost.Loaded += (_, _) => WireDetailDirtyTracking();

        // 捕获挂在 TaskList 上，移动/松开/捕获丢失都在这一层接：
        TaskList.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnTaskGripPointerMoved), true);
        TaskList.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnTaskGripPointerReleased), true);
        TaskList.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnDragCaptureLost), true);

        Loaded += (_, _) =>
        {
            _loadGeneration++;
            if (LibraryOwner is not null)
            {
                _isPageLoaded = true;
                return;
            }
            VM.PropertyChanged -= _vmPropertyChanged;
            VM.PropertyChanged += _vmPropertyChanged;
            VM.StopNoticeRequested -= OnStopNoticeRequested;
            VM.StopNoticeRequested += OnStopNoticeRequested;
            VM.StopFallbackRequested -= OnStopFallbackRequested;
            VM.StopFallbackRequested += OnStopFallbackRequested;
            VM.ConfigSaved -= _onConfigSaved;
            VM.ConfigSaved += _onConfigSaved;
            ScriptAdaptationUpdates.LibraryChanged -= OnScriptAdaptationLibraryChanged;
            ScriptAdaptationUpdates.LibraryChanged += OnScriptAdaptationLibraryChanged;

            // 确保 x:Bind 的 ScopeList.ItemsSource / TaskList.ItemsSource 已绑定完成再对齐选中项，
            // 杜绝构造期 ItemsSource 为 null 导致切页返回后通道与任务选中态被重置。
            StartLegacyProjection();
            Bindings.Update();
            App.MainWindow?.EnsureInitialLegacyScopeSelection(this);
            LegacyTasks.Refresh();
            if (VM.SelectedScope is null && VM.ChannelScopes.Count > 0)
            {
                VM.SelectedScope = VM.ChannelScopes[0];
                LegacyTasks.Refresh();
            }
            if ((LegacyTasks.SelectedTask is null || !LegacyTasks.ScopeTasks.Contains(LegacyTasks.SelectedTask)) && LegacyTasks.ScopeTasks.Count > 0)
            {
                LegacyTasks.SelectedTask = LegacyTasks.ScopeTasks[0];
            }

            SyncScopeSelection();
            SyncTaskSelection();
            SyncForm();
            if (_editingSubtaskDraft is { } retainedDraft && _editingSubtaskParent is { } retainedParent &&
                _editingSubtaskSource is { } retainedSource && LegacyTasks.Tasks.Contains(retainedParent) &&
                retainedParent.Subtasks.Contains(retainedSource))
            {
                _syncing = true;
                try { SubtaskFormHost.DataContext = retainedDraft; }
                finally { _syncing = false; }
            }
            else if (_editingSubtaskDraft is not null)
            {
                FailureLog.Write("task-edit.detached-subtask-draft-owner-lost", level: FailureLog.Level.Warning);
                ClearSubtaskEditState();
            }
            SyncRunFocus();
            _isPageLoaded = true;
            if (LegacyTasks.HasPendingDrafts) QueueLegacyDraftCommit();
            ObserveLegacyScopeSelection();
            RefreshLegacyStartControls();
            VM.ScriptEditor = this;
            foreach (var undo in VM.PendingScriptUndo) RecordUndo("script-setup", _ => undo());
            VM.PendingScriptUndo.Clear();
        };
        Unloaded += (_, _) =>
        {
            if (LibraryOwner is not null) { _isPageLoaded = false; _scriptTransfer?.Cancel(); return; }
            CommitAndDetachBeforeUnload();
            VM.PropertyChanged -= _vmPropertyChanged;
            VM.StopNoticeRequested -= OnStopNoticeRequested;
            VM.StopFallbackRequested -= OnStopFallbackRequested;
            VM.ConfigSaved -= _onConfigSaved;
            ScriptAdaptationUpdates.LibraryChanged -= OnScriptAdaptationLibraryChanged;
        };
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        CommitAndDetachBeforeUnload();
        base.OnNavigatedFrom(e);
    }

    private bool IsCurrentPage(long generation) =>
        generation == _loadGeneration && _isPageLoaded;

    private void OnViewModelConfigSaved()
    {
        var generation = _loadGeneration;
        if (!DispatcherQueue.HasThreadAccess)
        {
            if (!DispatcherQueue.TryEnqueue(() =>
                {
                    if (generation == _loadGeneration) OnViewModelConfigSaved();
                }))
                FailureLog.Write("task-edit.saved-status-dispatch-rejected");
            return;
        }

        if (!IsCurrentPage(generation)) return;
        if (LibraryOwner is null)
        {
            // ConfigSaved is also raised by unrelated settings writes, and may run before the
            // detached command has refreshed its baseline. Read the actual editor after that command.
            if (LegacyTasks.IsSynchronizing)
            {
                if (!DispatcherQueue.TryEnqueue(() =>
                    {
                        if (IsCurrentPage(generation)) OnViewModelConfigSaved();
                    }))
                    FailureLog.Write("task-edit.saved-status-dispatch-rejected");
                return;
            }
            OnLegacyProjectionChanged();
            if (LegacyTasks.HasPendingDrafts || _detailDirty || _editingSubtaskDraft is not null ||
                _pendingTaskToggles.Count != 0 || _pendingScopeToggles.Count != 0)
            {
                ShowLegacyUnsavedStatus();
                return;
            }
        }
        if (SaveStatusText is not null)
        {
            SaveStatusText.Text = $"✓ 已保存 {DateTime.Now:HH:mm:ss}";
            if (ThemeBrush("YomoriSuccessBrush") is { } okBrush)
            {
                SaveStatusText.Foreground = okBrush;
            }
        }
    }

    private async void OnManualSaveClicked(object sender, RoutedEventArgs e)
    {
        if (LibraryOwner is not null) { await LibraryOwner.SaveLibraryAsync(); return; }
        var generation = _loadGeneration;
        if (!await SaveScriptSettingsDraftAsync()) return;
        if (VM.SaveConfig()) return;
        if (!IsCurrentPage(generation)) return;
        SaveStatusText.Text = "保存失败";
        SaveStatusText.ClearValue(TextBlock.ForegroundProperty);
    }

    /// <summary>
    /// 切页离开或手动保存前提交所有尚未失焦的文本框 / 数字框 / 子任务草稿，并立即落盘。
    /// </summary>
    public void CommitAndFlushBeforeLeaving()
    {
        TryCommitAndFlushBeforeLeaving();
    }

    private bool TryCommitAndFlushBeforeLeaving()
    {
        if (!_isPageLoaded) return true;
        var draftsSaved = CommitPendingFormEdits();
        var scopesSaved = FlushScopeToggles();
        var tasksSaved = FlushTaskToggles();
        VM.FlushAutoSave();
        return draftsSaved && scopesSaved && tasksSaved;
    }

    private void CommitAndDetachBeforeUnload()
    {
        if (_dragTask is not null) EndDrag(null);
        if (_dragSubtaskParent is not null) EndSubtaskDrag(null);
        if (!_isPageLoaded) return;
        var saved = TryCommitAndFlushBeforeLeaving();
        if (!saved) FailureLog.Write("task-edit.detached-unload-uncommitted", level: FailureLog.Level.Warning);
        StopLegacyProjection();
        _isPageLoaded = false;
        _loadGeneration++;
        _toggleNoticeAction = null;
        _capturingSubtaskScreenshot = false;
        _scriptFolderTask = null;
        _scriptFolderGeneration = 0;
        if (saved)
        {
            _editingSubtaskParent = null;
            _editingSubtaskDraft = null;
            _editingSubtaskSource = null;
            _editingSubtaskExpected = null;
            _editingSubtaskToken = null;
            _editingSubtaskIndex = -1;
        }
        if (ReferenceEquals(VM.ScriptEditor, this)) VM.ScriptEditor = null;
        _scriptTransfer?.Cancel();
        _syncing = true;
        try
        {
            // 先断开详情容器的 DataContext，防止页面卸载时 ComboBox / TextBox 清空子项把 null 回写进 TaskConfig
            if (FormHost is not null)
            {
                FormHost.DataContext = null;
            }
            if (SubtaskFormHost is not null)
            {
                SubtaskFormHost.DataContext = null;
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private bool CommitPendingFormEdits()
    {
        if (!_isPageLoaded)
        {
            return true;
        }

        if (FormHost is not null && FormHost.DataContext is TaskConfig task)
        {
            foreach (var box in FindDescendants<TextBox>(FormHost))
            {
                // 跳过 NumberBox 内部的输入子控件，NumberBox 走下方专用数值解析提交
                if (IsInsideNumberBox(box))
                {
                    continue;
                }
                box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            }

            if (task.IsWaitTask)
            {
                CommitNumberBoxText(WaitSecondsBox, v => task.WaitSeconds = (int)Math.Clamp(v, 0, 3600));
            }
            else if (task.IsScriptTask)
            {
                CommitNumberBoxText(TimeoutBox, v => task.TimeoutMinutes = (int)Math.Clamp(Math.Round(v), 0, int.MaxValue / 60));
                CommitNumberBoxText(ConfirmEnterBox, v => task.ConfirmEnterDelaySeconds = (int)Math.Max(0, Math.Round(v)));
            }
        }

        if (_editingSubtaskDraft is not null && _editingSubtaskParent is not null && SubtaskFormHost is not null)
        {
            foreach (var box in FindDescendants<TextBox>(SubtaskFormHost))
            {
                if (IsInsideNumberBox(box))
                {
                    continue;
                }
                box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            }
            CommitNumberBoxText(SubtaskDelayBox, v => _editingSubtaskDraft.DelaySeconds = (int)Math.Clamp(Math.Round(v), 0, 3600));
            if (!TryCommitSubtaskEditor()) return false;
        }
        return LibraryOwner is not null || CommitLegacyDrafts();
    }

    private static bool IsInsideNumberBox(DependencyObject element)
    {
        var current = VisualTreeHelper.GetParent(element);
        while (current is not null)
        {
            if (current is NumberBox)
            {
                return true;
            }
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private static void CommitNumberBoxText(NumberBox? numberBox, Action<double> apply)
    {
        if (numberBox is null)
        {
            return;
        }

        var inner = FindFirstTextBox(numberBox);
        if (inner is not null && !string.IsNullOrWhiteSpace(inner.Text) &&
            double.TryParse(inner.Text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out var parsed) &&
            !double.IsNaN(parsed))
        {
            numberBox.Value = parsed;
            apply(parsed);
        }
        else if (!double.IsNaN(numberBox.Value))
        {
            apply(numberBox.Value);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        var generation = _loadGeneration;
        if (!DispatcherQueue.HasThreadAccess)
        {
            if (!DispatcherQueue.TryEnqueue(() =>
                {
                    if (generation == _loadGeneration) OnViewModelPropertyChanged(sender, args);
                }))
                FailureLog.Write("task-edit.property-dispatch-rejected");
            return;
        }
        if (!IsCurrentPage(generation)) return;
        switch (args.PropertyName)
        {
            case nameof(MainViewModel.SelectedTask):
                SyncTaskSelection();
                SyncForm();
                break;

            case nameof(MainViewModel.SelectedScope):
                ObserveLegacyScopeSelection();
                RefreshLegacyStartControls();
                SyncScopeSelection();
                SyncTaskSelection();
                SyncForm();
                break;

            // 任务视图被重建（增删 / 排序 / 改派）后要把列表选中态对回去
            case nameof(MainViewModel.ScopeTasks):
                SyncTaskSelection();
                if (_settingsTask is { } current)
                {
                    if (IsSettingsTarget(current))
                    {
                        SyncSettingsHeader(current);
                        RefreshSettingsTaskPicker(current);
                    }
                    else SyncForm();
                }
                break;

            case nameof(MainViewModel.IsRunning):
                SyncForm();
                break;

            case nameof(MainViewModel.IsRunFocus):
            case nameof(MainViewModel.CurrentTaskDisplay):
                SyncRunFocus();
                break;

            case nameof(MainViewModel.PanelHasAbnormal):
                if (VM.PanelHasAbnormal && !_failureNoticeShown)
                {
                    _failureNoticeShown = true;
                    var collapsed = App.MainWindow?.IsSideStatusCollapsed == true;
                    ShowToggleNotice(
                        string.IsNullOrWhiteSpace(VM.PanelAbnormalReason)
                            ? "执行失败，详情见运行日志。"
                            : $"执行失败：{VM.PanelAbnormalReason}",
                        collapsed ? "展开状态栏" : "查看日志",
                        collapsed
                            ? () => App.MainWindow?.ExpandSideStatus()
                            : () => VM.Navigate("logs"));
                }
                else if (!VM.PanelHasAbnormal)
                {
                    _failureNoticeShown = false;
                }
                break;
        }
    }

    public MainViewModel VM => App.ViewModel;

    /// <summary>P1-A：窄窗时通道栏收进顶栏 Flyout，主区队列 40% + 详情 60%。</summary>
    public void SetNarrowLayout(bool narrow)
    {
        _narrowTasks = narrow;
        CompactLegacyScopePicker.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        if (_settingsTask is not null)
        {
            ChannelColumn.MinWidth = QueueColumn.MinWidth = DetailColumn.MinWidth = 0;
            ChannelColumn.Width = QueueColumn.Width = new GridLength(0);
            DetailColumn.Width = new GridLength(1, GridUnitType.Star);
            return;
        }
        QueueColumn.MinWidth = 276;
        DetailColumn.MinWidth = 340;
        ChannelColumn.Width = narrow ? new GridLength(0) : new GridLength(0.24, GridUnitType.Star);
        ChannelColumn.MinWidth = narrow ? 0 : 150;
        QueueColumn.Width = new GridLength(narrow ? 0.4 : 0.38, GridUnitType.Star);
        DetailColumn.Width = new GridLength(narrow ? 0.6 : 0.58, GridUnitType.Star);
    }

    // ---------------- 左：执行通道 ----------------

    private void OnScopeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LibraryOwner is not null || _syncing || LegacyTasks.IsSynchronizing || !_isPageLoaded || VM.IsUpdatingMoveSelection || _settingsTask is not null || ScopeList.SelectedItem is not ChannelScope scope)
        {
            return;
        }

        if (!CommitPendingFormEdits()) { SyncScopeSelection(); return; }
        VM.SelectedScope = scope;
        LegacyTasks.Refresh();

        // 切通道后默认看这条通道的第一个任务 —— 沿用上一条通道的选中项会指向别的通道，看着像串台
        LegacyTasks.SelectedTask = LegacyTasks.ScopeTasks.FirstOrDefault();
    }

    /// <summary>
    /// 通道行右侧的开关：确认这条通道本轮要不要执行。
    ///
    /// 走 <c>Toggled</c> 而不是纯 <c>x:Bind</c> 两向绑定 —— <see cref="ChannelScope"/> 只是展示模型，
    /// 真正要改的是通道配置里的 <c>enabled</c>（「通道管理」页那个开关同一份），必须由 VM 落盘。
    /// 列表项实体化时 x:Bind 也会填一次 IsOn 触发本事件，VM 里对「值没变」做了空转处理。
    ///
    /// ⚠️ <b>不在本事件里同步写回。</b> 同步写回会当场改 <c>scope.Subtitle</c> / <c>IsUsable</c> /
    /// <c>HintText</c> 三个绑定属性，行高与透明度随之重排，而这时控件自己还在 Toggled 的调用栈里 ——
    /// 2026-10-29 主控端就是这样在 <c>Microsoft.UI.Xaml.dll+0x1af9d5</c> 空指针崩的
    /// （`mov r14,[rcx+0x60]; mov rax,[r14]`，读空的模板部件；Toggled 里在改属性，
    /// 同时那个带 x:Load 的开关正被 UnloadObject/FindName 摘掉找回）。
    /// 现在只记下「谁被拨成了什么」，下一拍再统一落盘刷行。
    /// </summary>
    private void OnScopeEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (!_isPageLoaded
            || sender is not ToggleSwitch toggle
            || Controls.SafeToggle.GetIsSyncing(toggle)
            || Controls.SafeToggle.ResolveModel<ChannelScope>(toggle) is not { } scope)
        {
            return;
        }

        if (scope.Enabled == toggle.IsOn && !_pendingScopeToggles.ContainsKey(scope))
        {
            return;
        }

        Controls.SafeToggle.SyncFromControl(toggle);

        // 连拨（快速来回拨）合并成一次：同一行只保留最后一次的值，避免排队执行一串过时的写回，
        // 也避免每拨一下都写一次 config.json。
        _pendingScopeToggles[scope] = (toggle.IsOn, toggle);

        if (_scopeToggleFlushQueued)
        {
            return;
        }

        _scopeToggleFlushQueued = true;
        var generation = _loadGeneration;
        if (!DispatcherQueue.TryEnqueue(() => { if (IsCurrentPage(generation)) FlushScopeToggles(); }))
        {
            FailToggleDispatch(_pendingScopeToggles, "scope-toggle", scope => scope.Enabled);
            _scopeToggleFlushQueued = false;
        }
    }

    private readonly Dictionary<ChannelScope, (bool Enabled, ToggleSwitch Control)> _pendingScopeToggles = new();

    /// <summary>是否已经排过一次 <see cref="FlushScopeToggles"/>，避免连拨时排一长串。</summary>
    private bool _scopeToggleFlushQueued;

    /// <summary>把攒下的开关改动一次性写回配置。必须在 UI 线程、且已脱离控件事件栈。</summary>
    private bool FlushScopeToggles()
    {
        _scopeToggleFlushQueued = false;
        if (_pendingScopeToggles.Count == 0)
        {
            return true;
        }

        var batch = _pendingScopeToggles.ToArray();
        _pendingScopeToggles.Clear();
        var saved = true;

        foreach (var (scope, (enabled, control)) in batch)
        {
            var correlation = NewEditId();
            try
            {
                if (VM.SetScopeEnabled(scope, enabled, correlation)) continue;
            }
            catch (Exception ex)
            {
                FailureLog.Write("task-edit.scope-toggle-apply", ex, correlation);
            }
            RestoreToggle(control, scope, scope.Enabled, correlation);
            ShowEditFailure("通道开关操作未完成", correlation);
            saved = false;
        }
        return saved;
    }

    /// <summary>去「会话通道」父项下的「通道管理…」子项（增删通道、填凭据）。</summary>
    private void OnOpenChannels(object sender, RoutedEventArgs e) => VM.Navigate("channel-mgmt");

    // ---------------- 中：通道内的任务 ----------------

    private void OnAddFirstTaskClick(object sender, RoutedEventArgs e)
    {
        if (AddTaskButton.Flyout is { } flyout)
        {
            flyout.ShowAt(AddTaskButton);
        }
    }

    private void OnAddWaitTaskClick(object sender, RoutedEventArgs e) => AddTaskAndFocus("wait");

    private void OnAddSubtaskClick(object sender, RoutedEventArgs e)
    {
        if (EditorTask is not { IsFinishTask: false } parent || VM.IsRunning)
        {
            ShowToggleNotice("请先停止执行，并选择一个父任务。", "知道了", null);
            return;
        }

        if (!CommitPendingFormEdits()) return;
        var previous = parent.Subtasks.ToList();
        var created = LibraryOwner is null ? LegacyTasks.AddSubtaskToSelectedParent() : AddLibraryStep(parent);
        if (created is null)
        {
            ShowToggleNotice("子任务未能保存，请检查是否正在执行。", "知道了", null);
            return;
        }

        if (LibraryOwner is null) RecordSubtaskUndo("subtask-add", parent, previous);
        var index = parent.Subtasks.IndexOf(created);
        BeginSubtaskEdit(parent, created, index);
    }

    private void AddTaskAndFocus(string kind)
    {
        if (!CommitPendingFormEdits()) return;
        var task = LegacyTasks.AddTaskRelativeToSelection(kind);
        if (task is null)
        {
            return;
        }

        SyncTaskSelection();
        FocusTaskName();
        RecordAddedTask(task);
    }

    private void RecordAddedTask(TaskConfig task)
    {
        RecordUndo("task-add", correlation =>
        {
            return LegacyTasks.RemoveTaskForUndo(task, correlation);
        });
    }

    private void FocusTaskName()
    {
        if (LegacyTasks.SelectedTask is { IsScriptTask: true } script && !TaskCompatibilityGuard.IsLegacyMasTask(script))
            OpenScriptSettings(script, "script");
        var generation = _loadGeneration;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsCurrentPage(generation))
            {
                return;
            }
            var box = TaskNameBox ?? FindFirstTextBox(FormHost);
            if (box is not null)
            {
                box.Focus(FocusState.Programmatic);
                box.SelectAll();
            }
        });
    }

    private static TextBox? FindFirstTextBox(DependencyObject root)
    {
        if (root is TextBox box)
        {
            return box;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindFirstTextBox(VisualTreeHelper.GetChild(root, i));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    // ---------------- 子任务内联编辑（P0-C1，无 ContentDialog / Flyout） ----------------

    private TaskConfig? _editingSubtaskParent;
    private SubtaskConfig? _editingSubtaskDraft;
    private SubtaskConfig? _editingSubtaskSource;
    private SubtaskConfig? _editingSubtaskExpected;
    private SubtaskEditToken? _editingSubtaskToken;
    private int _editingSubtaskIndex = -1;

    private void BeginSubtaskEdit(TaskConfig parent, SubtaskConfig source, int index)
    {
        if (index < 0 || index >= parent.Subtasks.Count || !ReferenceEquals(parent.Subtasks[index], source)) return;
        SubtaskKindBox.SelectedIndex = -1;
        _editingSubtaskParent = parent;
        _editingSubtaskSource = source;
        _editingSubtaskExpected = source.Clone();
        _editingSubtaskToken = LibraryOwner is null ? LegacyTasks.CaptureSubtaskEdit(parent) : null;
        _editingSubtaskDraft = source.Clone();
        _editingSubtaskIndex = index;

        SubtaskFormHost.DataContext = _editingSubtaskDraft;
        SubtaskKindBox.SelectedIndex = GetSubtaskKindIndex(source);
        SubtaskFormHost.Visibility = Visibility.Visible;
        FormHost.Visibility = Visibility.Collapsed;
        OwnerBar.Visibility = Visibility.Collapsed;
        BreadcrumbBar.Visibility = Visibility.Visible;
        DetailTitle.Text = "子任务详情";
        if (_settingsTask is not null) SettingsBackLabel.Text = "返回子任务";
        BreadcrumbParentButton.Content = parent.DisplayName;
        BreadcrumbSubtaskText.Text = $"子任务 {Math.Max(1, index + 1)}";
        FocusSubtaskName();
        PlayDetailTransition();
    }

    private void FocusSubtaskName()
    {
        var generation = _loadGeneration;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsCurrentPage(generation) || _editingSubtaskDraft is null)
            {
                return;
            }
            var box = FindFirstTextBox(SubtaskFormHost);
            if (box is not null)
            {
                box.Focus(FocusState.Programmatic);
                box.SelectAll();
            }
        });
    }

    private void EndSubtaskEdit(bool commit = true)
    {
        if (commit && _editingSubtaskParent is not null && _editingSubtaskDraft is not null)
        {
            if (!TryCommitSubtaskEditor()) return;
        }
        _editingSubtaskParent = null;
        _editingSubtaskDraft = null;
        _editingSubtaskSource = null;
        _editingSubtaskExpected = null;
        _editingSubtaskToken = null;
        _editingSubtaskIndex = -1;
        SubtaskImageEditorHost.Content = null;
        SubtaskFormHost.DataContext = null;
        SubtaskFormHost.Visibility = Visibility.Collapsed;
        BreadcrumbBar.Visibility = Visibility.Collapsed;
        DetailTitle.Text = "快捷设置";
        SyncForm();
        PlayDetailTransition();
    }

    private void CommitSubtaskEditor() => TryCommitSubtaskEditor();

    private bool TryCommitSubtaskEditor()
    {
        if (_editingSubtaskParent is not { } parent || _editingSubtaskDraft is not { } draft)
        {
            return true;
        }

        draft.Sanitize();
        return _editingSubtaskSource is { } source && SaveSubtaskDraft(parent, source, draft, expected: _editingSubtaskExpected, token: _editingSubtaskToken);
    }

    private bool SaveSubtaskDraft(TaskConfig parent, SubtaskConfig source, SubtaskConfig draft, SubtaskConfig? expected, SubtaskEditToken? token)
    {
        var index = parent.Subtasks.IndexOf(source);
        var correlation = NewEditId();
        if (!IsEditorTarget(parent) || index < 0)
        {
            FailureLog.Write("task-edit.subtask-editor-target-missing", correlation: correlation, level: FailureLog.Level.Warning);
            ShowEditFailure("子任务已不存在，无法保存草稿", correlation);
            return false;
        }

        var current = parent.Subtasks[index];
        if (SameSubtask(current, draft)) return true;
        if (expected is not null && !SameSubtask(current, expected))
        {
            FailureLog.Write("task-edit.subtask-editor-retry-conflict", correlation: correlation, level: FailureLog.Level.Warning);
            ShowEditFailure("子任务配置已更新，无法重试旧草稿", correlation);
            return false;
        }
        var updated = parent.Subtasks.ToList();
        updated[index] = draft.Clone();
        // Freeze the exact displayed base before the command can refresh the projection on failure.
        var retryDraft = draft.Clone();
        var retryBase = (expected ?? current).Clone();
        var generation = _loadGeneration;
        if (!SaveSubtasksWithUndo(parent, updated, correlation, token))
        {
            ShowToggleNotice($"子任务未能保存。诊断编号 {correlation}", "重试",
                () =>
                {
                    if (IsCurrentPage(generation) && ReferenceEquals(parent, _editingSubtaskParent) &&
                        ReferenceEquals(source, _editingSubtaskSource) && ReferenceEquals(draft, _editingSubtaskDraft))
                        SaveSubtaskDraft(parent, source, retryDraft, retryBase, token);
                });
            return false;
        }
        return true;
    }

    private static bool SameSubtask(SubtaskConfig left, SubtaskConfig right) => TaskEditHistory.SameSubtask(left, right);

    private bool SaveSubtasksWithUndo(TaskConfig parent, List<SubtaskConfig> updated, string? correlation = null, SubtaskEditToken? token = null)
    {
        if (!IsEditorTarget(parent)) return false;
        var previous = parent.Subtasks.ToList();
        if (LibraryOwner is not null) parent.Subtasks = updated;
        else
        {
            if (token is null || !LegacyTasks.TrySaveSubtasks(parent, updated, correlation, token)) return false;
            RecordSubtaskUndo("subtask-edit", parent, previous);
        }

        // 表单和截图保存会用草稿副本替换这一行。只跟进本次已确认的替换。
        if (ReferenceEquals(_editingSubtaskParent, parent) && _editingSubtaskSource is { } source)
        {
            var index = previous.IndexOf(source);
            if (index >= 0 && index < updated.Count && updated.Count == previous.Count && updated[index].Id == source.Id)
            {
                _editingSubtaskSource = updated[index];
                _editingSubtaskExpected = updated[index].Clone();
                _editingSubtaskToken = LibraryOwner is null ? LegacyTasks.CaptureSubtaskEdit(parent) : null;
            }
        }
        return true;
    }

    private void RecordSubtaskUndo(string operation, TaskConfig parent, List<SubtaskConfig> previous)
    {
        var expected = LegacyTasks.CaptureSubtaskEdit(parent);
        _undoActions.RecordSubtaskEdit(operation, VM.TaskListRevision, parent, previous,
            (items, id) => LegacyTasks.TrySaveSubtasks(parent, items, id, expected));
    }

    private void OnSubtaskEditorChanged(object sender, RoutedEventArgs e) => CommitSubtaskEditor();

    private void OnSubtaskEditorKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            CommitSubtaskEditor();
            e.Handled = true;
        }
    }

    private void OnSubtaskDelayChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        => CommitSubtaskEditor();

    private void OnSubtaskEditorToggled(object sender, RoutedEventArgs e) => CommitSubtaskEditor();

    private static int GetSubtaskKindIndex(SubtaskConfig step) => step.Kind == SubtaskConfig.ScriptKind
        ? 3
        : step.Locator switch { "template" => 1, "uia" => 2, _ => 0 };

    private void OnSubtaskKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_editingSubtaskDraft is not { } draft || SubtaskKindBox.SelectedIndex is < 0 or > 3)
        {
            return;
        }

        var index = SubtaskKindBox.SelectedIndex;
        var isScript = index == 3;
        SubtaskScriptPathRow.Visibility = isScript ? Visibility.Visible : Visibility.Collapsed;
        SubtaskArgsBox.Visibility = SubtaskScriptPathRow.Visibility;
        SubtaskProfilePanel.Visibility = index is 1 or 2 ? Visibility.Visible : Visibility.Collapsed;
        SubtaskImageEditorHost.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        SubtaskImageEditorHost.Content = null;
        if (index == 1)
        {
            var editor = BuildGuiImageEditor(annotated: false, applyProfile: (source, path) =>
            {
                if (!ReferenceEquals(_editingSubtaskDraft, draft)
                    || !ReferenceEquals(SubtaskImageEditorHost.Content, source))
                {
                    return;
                }

                draft.ProfilePath = path;
                CommitSubtaskEditor();
            });
            SubtaskImageEditorHost.Content = editor;
        }

        if (index != GetSubtaskKindIndex(draft))
        {
            draft.Kind = isScript ? SubtaskConfig.ScriptKind : SubtaskConfig.GuiClickKind;
            if (!isScript)
            {
                draft.Locator = index switch { 1 => "template", 2 => "uia", _ => "annotated" };
            }
            CommitSubtaskEditor();
        }

        UpdateSubtaskScreenshotPanel(index == 0 ? draft : null);
    }

    private async void OnBrowseSubtaskProfile(object sender, RoutedEventArgs e)
    {
        if (_editingSubtaskDraft is not { Kind: SubtaskConfig.GuiClickKind } draft)
        {
            return;
        }

        var generation = _loadGeneration;
        var locator = draft.Locator;
        var token = _editingSubtaskToken;
        var path = await DialogHelper.PickOpenFileAsync(("定位配置", ".json"));
        if (App.MainWindow is not { } window || !await DialogHelper.ToUiThreadAsync(window)) return;
        if (string.IsNullOrEmpty(path) || !IsCurrentPage(generation) || !ReferenceEquals(_editingSubtaskDraft, draft)
            || draft.Kind != SubtaskConfig.GuiClickKind || draft.Locator != locator || !ReferenceEquals(token, _editingSubtaskToken))
        {
            return;
        }

        draft.ProfilePath = path;
        CommitSubtaskEditor();
    }

    private async void OnBrowseSubtaskScript(object sender, RoutedEventArgs e)
    {
        if (_editingSubtaskDraft is not { } draft)
        {
            return;
        }

        var generation = _loadGeneration;
        var token = _editingSubtaskToken;
        var path = await DialogHelper.PickOpenFileAsync(
            ("脚本文件", ".exe"),
            ("脚本文件", ".bat"),
            ("脚本文件", ".cmd"),
            ("脚本文件", ".py"),
            ("所有文件", "."));
        if (App.MainWindow is not { } window || !await DialogHelper.ToUiThreadAsync(window)) return;

        // 选文件期间草稿可能已被关闭、或换成了另一条子任务：认准同一个对象再写。
        // 跨 await 直接读字段会把路径写到别的子任务上（也可能撞空引用）。
        if (string.IsNullOrEmpty(path) || !IsCurrentPage(generation) || !ReferenceEquals(_editingSubtaskDraft, draft)
            || draft.Kind != SubtaskConfig.ScriptKind || !ReferenceEquals(token, _editingSubtaskToken))
        {
            return;
        }

        draft.ScriptPath = path;
        if (string.IsNullOrWhiteSpace(draft.Name))
        {
            draft.Name = Path.GetFileNameWithoutExtension(path);
        }
        CommitSubtaskEditor();
    }

    private void OnSubtaskRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SubtaskConfig step })
        {
            return;
        }

        var parent = LibraryOwner is not null ? EditorTask : TaskMoves.FindParent(LegacyTasks.Tasks, step);
        if (parent is null)
        {
            FailureLog.Write("task-edit.subtask-open-missing-parent", level: FailureLog.Level.Warning);
            return;
        }

        if (!CommitPendingFormEdits()) return;
        var index = parent.Subtasks.IndexOf(step);
        if (index < 0) return;
        if (LibraryOwner is null && !ReferenceEquals(LegacyTasks.SelectedTask, parent))
        {
            LegacyTasks.SelectedTask = parent;
        }
        BeginSubtaskEdit(parent, step, index);
    }

    private void OnSubtaskEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (LibraryOwner is not null) return;
        if (!_isPageLoaded || LegacyTasks.IsSynchronizing
            || sender is not ToggleSwitch toggle
            || Controls.SafeToggle.GetIsSyncing(toggle)
            || Controls.SafeToggle.ResolveModel<SubtaskConfig>(toggle) is not { } step)
        {
            return;
        }

        var parent = TaskMoves.FindParent(LegacyTasks.Tasks, step);
        if (parent is null)
        {
            var id = NewEditId();
            FailureLog.Write("task-edit.subtask-toggle-missing-parent", correlation: id, level: FailureLog.Level.Warning);
            RestoreToggle(toggle, step, step.Enabled, id);
            ShowEditFailure("子任务已不存在，无法更改开关", id);
            return;
        }

        var index = parent.Subtasks.IndexOf(step);
        if (index < 0 || parent.Subtasks[index].Enabled == toggle.IsOn)
        {
            return;
        }

        var enabled = toggle.IsOn;
        var token = LegacyTasks.CaptureSubtaskEdit(parent);
        var draft = parent.Subtasks.ToList();
        draft[index] = step.Clone();
        draft[index].Enabled = enabled;
        var correlation = NewEditId();
        if (SaveSubtasksWithUndo(parent, draft, correlation, token))
        {
            if (ReferenceEquals(_editingSubtaskSource, draft[index]) && _editingSubtaskDraft is not null)
            {
                _editingSubtaskDraft.Enabled = enabled;
            }
            Controls.SafeToggle.SyncFromControl(toggle);
            return;
        }

        RestoreToggle(toggle, step, parent.Subtasks[index].Enabled, correlation);
        ShowEditFailure("子任务开关未能保存", correlation);
    }

    private void OnDeleteSubtaskClick(object sender, RoutedEventArgs e)
    {
        if (_editingSubtaskParent is not { } parent || _editingSubtaskSource is not { } source) return;
        var index = parent.Subtasks.IndexOf(source);
        if (index < 0)
        {
            return;
        }

        var updated = parent.Subtasks.ToList();
        updated.RemoveAt(index);
        if (!SaveSubtasksWithUndo(parent, updated, token: _editingSubtaskToken))
        {
            ShowToggleNotice("子任务未能删除，请停止执行后重试。", "知道了", null);
            return;
        }

        EndSubtaskEdit(commit: false);
    }

    private void OnBreadcrumbParentClick(object sender, RoutedEventArgs e) => EndSubtaskEdit();

    // ---------------- 键盘排序（Ctrl+↑/↓ 队内，Alt+↑/↓ 子任务内） ----------------

    private void OnTasksPagePreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (LibraryOwner is not null || _settingsTask is not null || !_isPageLoaded) return;
        const Windows.UI.Core.CoreVirtualKeyStates down = Windows.UI.Core.CoreVirtualKeyStates.Down;
        // 先于 TextBox / NumberBox 处理 Alt+方向键，编辑器未失焦时也能提交草稿。
        if (_editingSubtaskDraft is not null && (e.Key == Windows.System.VirtualKey.Up || e.Key == Windows.System.VirtualKey.Down)
            && Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu).HasFlag(down))
        {
            e.Handled = true;
            MoveEditingSubtask(e.Key == Windows.System.VirtualKey.Up ? -1 : 1);
            return;
        }
        if (e.Key != Windows.System.VirtualKey.Z) return;
        if (!Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control).HasFlag(down)
            || Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift).HasFlag(down)
            || Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu).HasFlag(down))
        {
            return;
        }

        // 新建任务后名称框会自动获得焦点。有文字改动时先让输入框处理撤回。
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        if (focused is TextBox { CanUndo: true } or PasswordBox || _undoActions.Count == 0)
        {
            return;
        }

        e.Handled = true;
        if (!e.KeyStatus.WasKeyDown)
        {
            UndoLastTaskEdit();
        }
    }

    private void OnTasksPageKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrlDown = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (ctrlDown && e.Key == Windows.System.VirtualKey.S)
        {
            OnManualSaveClicked(sender, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (LibraryOwner is not null)
        {
            if (e.Key == Windows.System.VirtualKey.Escape && !e.KeyStatus.WasKeyDown)
            {
                e.Handled = true;
                LibraryOwner.BackFromEditor();
            }
            return;
        }
        var focused = FocusManager.GetFocusedElement() as DependencyObject;
        var textEntry = focused is TextBox or NumberBox or ComboBox or PasswordBox or AutoSuggestBox;

        // 详情页不把删除、排序和添加的快捷键传给隐藏的队列。
        if (_settingsTask is not null)
        {
            if (!textEntry && e.Key == Windows.System.VirtualKey.Escape && !e.KeyStatus.WasKeyDown)
            {
                e.Handled = true;
                OnSettingsBack(sender, new RoutedEventArgs());
            }
            return;
        }

        if (!textEntry && ctrlDown && e.Key == Windows.System.VirtualKey.N)
        {
            OnAddScriptTaskClick(sender, e);
            e.Handled = true;
            return;
        }

        if (!textEntry && e.Key == Windows.System.VirtualKey.Delete)
        {
            OnDeleteTask(sender, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (e.Key == Windows.System.VirtualKey.Escape && AddTaskButton.Flyout is { } flyout)
        {
            flyout.Hide();
            AddTaskButton.Focus(FocusState.Programmatic);
            e.Handled = true;
            return;
        }

        if (!textEntry && e.Key == Windows.System.VirtualKey.Space
            && (focused is ListViewItem || ReferenceEquals(focused, TaskList))
            && LegacyTasks.SelectedTask is { IsFinishTask: false } selected)
        {
            ApplyTaskToggles(new[] { (selected, !selected.Enabled, selected.Enabled) }, NewEditId());
            e.Handled = true;
            return;
        }

        if (_editingSubtaskDraft is not null) return;

        var ctrl = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (ctrl && (e.Key == Windows.System.VirtualKey.Up || e.Key == Windows.System.VirtualKey.Down))
        {
            MoveSelectedTaskWithUndo(e.Key == Windows.System.VirtualKey.Up ? -1 : 1);
            e.Handled = true;
        }
    }

    private void MoveEditingSubtask(int delta)
    {
        // Alt+方向键不触发失焦。先取回输入框、数字框和草稿，再获取保存后的行实例。
        if (LibraryOwner is null && (!CanMoveHere || !PrepareTaskMove())) return;
        if (_editingSubtaskParent is not { } parent || _editingSubtaskSource is not { } item) return;
        var index = parent.Subtasks.IndexOf(item);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= parent.Subtasks.Count) return;
        if (LibraryOwner is not null)
        {
            // 任务库按钮只更新工作副本，交给任务库自己的保存入口。
            if (!IsEditorTarget(parent)) return;
            var updated = parent.Subtasks.ToList();
            updated.RemoveAt(index);
            updated.Insert(target, item);
            parent.Subtasks = updated;
            BeginSubtaskEdit(parent, item, target);
            return;
        }
        MoveSubtaskWithUndo(LegacyTasks.Capture(parent, item), target);
    }

    private void MoveSubtaskWithUndo(SubtaskMoveSource source, int target)
    {
        var correlation = NewEditId();
        var result = LegacyTasks.ReorderSubtask(source, target, correlation);
        if (!result.Succeeded) ShowEditFailure("子任务未能移动", correlation);
        else if (result.Undo is { } undo)
        {
            RecordUndo("subtask-move", undo);
            SyncSubtaskPosition();
        }
    }

    private void SyncSubtaskPosition()
    {
        if (!_isPageLoaded || _editingSubtaskParent is not { } parent || _editingSubtaskSource is not { } source) return;
        var index = parent.Subtasks.IndexOf(source);
        if (index < 0 || !ReferenceEquals(LegacyTasks.SelectedTask, parent)) EndSubtaskEdit(commit: false);
        else
        {
            _editingSubtaskIndex = index;
            BreadcrumbSubtaskText.Text = $"子任务 {index + 1}";
            BreadcrumbParentButton.Content = parent.DisplayName;
            if (_editingSubtaskDraft is { } draft && SameSubtask(source, draft))
            {
                _editingSubtaskExpected = source.Clone();
                _editingSubtaskToken = LegacyTasks.CaptureSubtaskEdit(parent);
            }
        }
    }

    // ---------------- 保存错误和停止提示 ----------------

    private Action? _toggleNoticeAction;

    private void ShowToggleNotice(string message, string actionText, Action? action)
    {
        var generation = _loadGeneration;
        if (!DispatcherQueue.HasThreadAccess)
        {
            if (!DispatcherQueue.TryEnqueue(() =>
                {
                    if (generation == _loadGeneration) ShowToggleNotice(message, actionText, action);
                }))
                FailureLog.Write("task-edit.notice-dispatch-rejected");
            return;
        }
        if (!IsCurrentPage(generation)) return;
        _toggleNoticeAction = action;
        ToggleNoticeBar.Message = message;
        if (ToggleNoticeBar.ActionButton is Button button)
        {
            button.Content = actionText;
        }
        ToggleNoticeBar.IsOpen = true;
    }

    private void OnToggleNoticeActionClicked(object sender, RoutedEventArgs e)
    {
        ToggleNoticeBar.IsOpen = false;
        _toggleNoticeAction?.Invoke();
    }

    private void OnStopNoticeRequested(object? sender, string message)
    {
        var generation = _loadGeneration;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (generation == _loadGeneration) OnStopNoticeRequested(sender, message);
            });
            return;
        }

        if (!IsCurrentPage(generation)) return;
        ShowToggleNotice(message, "知道了", null);
    }

    private void OnStopFallbackRequested(object? sender, EventArgs e)
    {
        var generation = _loadGeneration;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (generation == _loadGeneration) OnStopFallbackRequested(sender, e);
            });
            return;
        }

        if (!IsCurrentPage(generation)) return;
        ShowToggleNotice("停止未在 3 秒内完成。", "重试停止", () => App.MainWindow?.RetryStop());
    }

    internal string? ScriptEditBlocker => _changingSettings ? "editor_dirty"
        : _editingSubtaskDraft is not null ? "subtask_draft"
        : _dragTask is not null || _dragSubtaskParent is not null ? "drag_active"
        : _scriptFolderTask is not null ? "folder_picker"
        : _pendingTaskToggles.Count != 0 || _pendingScopeToggles.Count != 0 ? "toggle_pending"
        : _detailDirty || LegacyTasks.HasPendingDrafts ? "editor_dirty" : null;

    internal void ScriptEditSaved(Func<bool>? undo)
    {
        if (undo is not null) RecordUndo("script-setup", _ => undo());
        LegacyTasks.Refresh();
        SyncTaskSelection();
        SyncForm();
    }

    private static string NewEditId() => Guid.NewGuid().ToString("N")[..12];

    private void ShowEditFailure(string message, string correlation) =>
        ShowToggleNotice($"{message}。诊断编号 {correlation}", "查看日志", () => VM.Navigate("logs"));

    private void RecordUndo(string operation, Func<string, bool> undo) =>
        _undoActions.Record(operation, VM.TaskListRevision, undo);

    private bool CanMoveHere => DispatcherQueue.HasThreadAccess && _isPageLoaded && LibraryOwner is null
        && _settingsTask is null && !VM.IsRunning && !VM.IsUpdatingMoveSelection;

    private bool PrepareTaskMove() => FlushTaskToggles() && FlushScopeToggles() && CommitPendingFormEdits();

    private void UndoLastTaskEdit()
    {
        if (!CanMoveHere || _dragTask is not null || _dragSubtaskParent is not null)
        {
            FailureLog.Write(VM.IsRunning ? "task-edit.undo-running" : "task-edit.undo-unavailable", level: FailureLog.Level.Warning);
            return;
        }
        if (!FlushTaskToggles()) return;
        if (!FlushScopeToggles() || !CommitPendingFormEdits() || _undoActions.Count == 0) return;
        LegacyTasks.Refresh();
        var correlation = NewEditId();
        var operation = "edit";
        var undone = false;
        try
        {
            undone = _undoActions.TryUndo(VM.TaskListRevision, correlation, out operation);
            if (!undone) FailureLog.Write("task-edit.undo-" + operation + "-rejected", correlation: correlation,
                level: FailureLog.Level.Warning);
        }
        catch (Exception error) { FailureLog.Write("task-edit.undo-" + operation, error, correlation); }
        if (undone)
        {
            SyncTaskSelection();
            SyncSubtaskPosition();
            return;
        }
        ShowEditFailure(operation == "replaced-task-list" ? "任务清单已替换，旧改动无法撤回" : "未能撤回任务改动，按 Ctrl+Z 可重试", correlation);
    }

    private void MoveSelectedTaskWithUndo(int delta)
    {
        if (!CanMoveHere || LegacyTasks.SelectedTask is not { IsFinishTask: false } task) return;
        var source = LegacyTasks.Capture(task);
        RecordTaskMove(source, id => LegacyTasks.ByOffset(source, delta, id));
    }

    private bool CurrentQueue(TaskMoveSource source) => CanMoveHere && LegacyTasks.IsCurrent(source)
        && LegacyTasks.MatchesVisibleQueue(source);

    private void RecordTaskMove(TaskMoveSource source, Func<string, TaskMoveResult> move)
    {
        if (!CurrentQueue(source) || !PrepareTaskMove() || !CurrentQueue(source)) return;
        var correlation = NewEditId();
        var result = move(correlation);
        if (!result.Succeeded) ShowEditFailure("任务移动未能保存", correlation);
        else if (result.Undo is { } undo)
        {
            RecordUndo("task-move", undo);
            SyncSubtaskPosition();
        }
    }

    // ---------------- 队列行内开关：UI 线程合并落盘（与通道开关一致，绝不跨线程改绑定属性） ----------------

    private readonly Dictionary<TaskConfig, (bool Enabled, ToggleSwitch Control)> _pendingTaskToggles = new();
    private readonly Dictionary<TaskConfig, bool> _pendingTaskTogglePrevious = new();
    private bool _taskToggleFlushQueued;

    private void OnTaskEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (LibraryOwner is not null) return;
        if (!_isPageLoaded || LegacyTasks.IsSynchronizing
            || sender is not ToggleSwitch toggle
            || Controls.SafeToggle.GetIsSyncing(toggle)
            || Controls.SafeToggle.ResolveModel<TaskConfig>(toggle) is not { } task)
        {
            return;
        }

        if (task.Enabled == toggle.IsOn && !_pendingTaskToggles.ContainsKey(task))
        {
            return;
        }

        if (VM.IsRunning)
        {
            var correlation = NewEditId();
            FailureLog.Write("task-edit.task-toggle-running", correlation: correlation, level: FailureLog.Level.Warning);
            RestoreToggle(toggle, task, task.Enabled, correlation);
            ShowEditFailure("执行中不能修改任务开关，请先停止执行", correlation);
            return;
        }

        Controls.SafeToggle.SyncFromControl(toggle);
        _pendingTaskTogglePrevious.TryAdd(task, task.Enabled);
        _pendingTaskToggles[task] = (toggle.IsOn, toggle);
        if (_taskToggleFlushQueued)
        {
            return;
        }

        _taskToggleFlushQueued = true;
        var generation = _loadGeneration;
        if (!DispatcherQueue.TryEnqueue(() => { if (IsCurrentPage(generation)) FlushTaskToggles(); }))
        {
            FailToggleDispatch(_pendingTaskToggles, "task-toggle", task => task.Enabled);
            _pendingTaskTogglePrevious.Clear();
            _taskToggleFlushQueued = false;
        }
    }

    private bool FlushTaskToggles()
    {
        _taskToggleFlushQueued = false;
        if (_pendingTaskToggles.Count == 0)
        {
            return true;
        }

        var batch = _pendingTaskToggles.ToArray();
        _pendingTaskToggles.Clear();

        var correlation = NewEditId();
        var baselineMissing = batch.Any(item => !_pendingTaskTogglePrevious.ContainsKey(item.Key));
        var changes = baselineMissing ? Array.Empty<(TaskConfig Task, bool Enabled, bool Previous)>() :
            batch.Select(item => (Task: item.Key, Enabled: item.Value.Enabled,
                Previous: _pendingTaskTogglePrevious[item.Key]))
            .Where(item => item.Previous != item.Enabled).ToArray();
        _pendingTaskTogglePrevious.Clear();
        LegacyTasks.Refresh();
        var saved = false;
        try
        {
            if (baselineMissing)
                FailureLog.Write("task-edit.detached-toggle-missing-baseline", correlation: correlation);
            else saved = ApplyTaskToggles(changes, correlation);
        }
        finally
        {
            foreach (var (task, (_, control)) in batch)
            {
                RestoreToggle(control, task, task.Enabled, correlation);
                try { task.TogglePending = false; }
                catch (Exception error) { FailureLog.Write("task-edit.task-toggle-clear-pending", error, correlation); }
            }
        }
        return saved;
    }

    private bool ApplyTaskToggles(IReadOnlyList<(TaskConfig Task, bool Enabled, bool Previous)> changes, string correlation)
    {
        ILegacyTaskToggleEditor editor = LegacyTasks;
        var result = editor.ApplyRows(changes, correlation, out var appliedRows);
        if (!result.Succeeded)
        {
            ShowEditFailure(result.FailureReason == TaskToggleFailureReason.Running
                ? "执行中不能修改任务开关，请先停止执行" : "任务开关未能保存", correlation);
            return false;
        }
        foreach (var (task, enabled, previous) in changes.Where(item => appliedRows.Contains(item.Task)))
            RecordUndo("task-toggle", id => editor.ApplyRows([(task, previous, enabled)], id, out _).Succeeded);
        return true;
    }

    private static void RestoreToggle<T>(ToggleSwitch control, T model, bool enabled, string correlation) where T : class
    {
        try
        {
            if (ReferenceEquals(Controls.SafeToggle.ResolveModel<T>(control), model))
                Controls.SafeToggle.SetSilently(control, enabled);
        }
        catch (Exception error) { FailureLog.Write("task-edit.toggle-restore-control", error, correlation); }
    }

    private static void FailToggleDispatch<T>(Dictionary<T, (bool Enabled, ToggleSwitch Control)> pending,
        string operation, Func<T, bool> getEnabled) where T : class
    {
        var correlation = NewEditId();
        FailureLog.Write("task-edit." + operation + "-dispatch-rejected", correlation: correlation, observations: pending.Count);
        foreach (var (model, (_, control)) in pending)
            RestoreToggle(control, model, getEnabled(model), correlation);
        pending.Clear();
    }

    /// <summary>
    /// 把 UI 动作投递回主窗口的 UI 线程（fire-and-forget）。
    /// <para>WinUI 3 没有 SynchronizationContext：<c>await File.WriteAllTextAsync</c> 之类
    /// 不捕获上下文的 await 之后续体可能落到 ThreadPool，直接访问控件会抛 COMException 0x8001010E。</para>
    /// <para>记录队列拒绝和回调异常，避免 fire-and-forget 产生未观察异常。</para>
    /// </summary>
    private static void DispatchToUi(Action action)
    {
        var queue = App.MainWindow?.DispatcherQueue;
        if (queue is null)
        {
            FailureLog.Write("task-edit.ui-queue-missing", level: FailureLog.Level.Warning);
            return;
        }
        if (queue.HasThreadAccess)
        {
            Invoke();
            return;
        }

        if (!queue.TryEnqueue(Invoke))
            FailureLog.Write("task-edit.ui-dispatch-rejected", level: FailureLog.Level.Warning);

        void Invoke()
        {
            try { action(); }
            catch (Exception ex) { FailureLog.Write("task-edit.ui-callback", ex); }
        }
    }

    /// <summary>
    /// 把带返回值的 UI 动作投递回 UI 线程并等待结果。
    /// <para>BitmapImage 是 DependencyObject，必须在 UI 线程创建；SetSourceAsync 也必须在 UI 线程
    /// 发起，先取回 IAsyncAction 再 await，避免续体回线程不确定性。</para>
    /// </summary>
    private static Task<T> RunOnUiThreadAsync<T>(Func<T> action)
    {
        var queue = App.MainWindow?.DispatcherQueue;
        if (queue is null)
        {
            FailureLog.Write("tasks-page.dispatch-unavailable", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return Task.FromException<T>(new InvalidOperationException("UI 线程队列不可用。"));
        }

        if (queue.HasThreadAccess)
        {
            try { return Task.FromResult(action()); }
            catch (Exception ex) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.forwarded.tasks-page-xaml.run-on-ui-thread-as.23b4c42b", handledRoute: true);
                return Task.FromException<T>(ex);
            }
        }

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(() =>
            {
                try { completion.TrySetResult(action()); }
                catch (Exception ex) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.forwarded.tasks-page-xaml.run-on-ui-thread-as.941db1b9", handledRoute: true);
                    completion.TrySetException(ex);
                }
            }))
        {
            FailureLog.Write("tasks-page.dispatch-rejected", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            completion.TrySetException(new InvalidOperationException("UI 线程队列已关闭。"));
        }
        return completion.Task;
    }

    private static Task RunOnUiThreadAsync(Action action) =>
        RunOnUiThreadAsync(() => { action(); return true; });

    private Expander BuildGuiImageEditor(bool annotated, Action<Expander, string> applyProfile)
    {
        var editor = new StackPanel { Spacing = 8 };
        var expander = new Expander
        {
            Header = "从图片创建定位配置", Content = editor,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        var feedback = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var process = new TextBox { Header = "目标进程名", PlaceholderText = "例如 TRRAS.exe" };
        var title = new TextBox { Header = "窗口标题包含（可选）" };
        var help = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var pick = new Button { Content = "选择图片…" };
        var scan = new Button { Content = "识别红圈", IsEnabled = false };
        var undo = new Button { Content = "撤销上一个点", IsEnabled = false };
        var clear = new Button { Content = "清空标记", IsEnabled = false };
        var removeMark = new ComboBox { PlaceholderText = "选择要移除的标记", Width = 200, HorizontalAlignment = HorizontalAlignment.Left };
        var remove = new Button { Content = "移除所选标记", IsEnabled = false };
        var save = new Button { Content = "导出定位配置…", IsEnabled = false };

        // 按钮改成横向两行：原来竖着一列吃掉约 150px 宽，预览只能缩到 275×215，
        // 红圈在图上就几个像素，根本点不准。横向铺开后预览能占到 460 宽。
        var rowActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var button in new UIElement[] { pick, scan, undo, clear }) rowActions.Children.Add(button);
        var rowMarks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        rowMarks.Children.Add(removeMark);
        rowMarks.Children.Add(remove);
        // 导出按钮单独一行且**任何模式都可见**（模板模式也要导出配置）——
        // 放进 rowMarks 会跟着标注专用按钮一起被藏掉。
        var rowSave = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        rowSave.Children.Add(save);

        // 放大 / 滚动：先整图适应 460×320 的框，再让用户自己放大到 8× 看细节（Ctrl+滚轮也行）。
        var zoom = new Slider
        {
            Minimum = 1, Maximum = 8, StepFrequency = 0.5, Value = 1, Width = 150,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var zoomText = new TextBlock { Text = "1×", FontSize = 12, Width = 40, VerticalAlignment = VerticalAlignment.Center };
        var zoomOut = new Button { Content = "－", FontSize = 12, Padding = new Thickness(10, 2, 10, 2) };
        var zoomIn = new Button { Content = "＋", FontSize = 12, Padding = new Thickness(10, 2, 10, 2) };
        var zoomFit = new Button { Content = "适应窗口", FontSize = 12 };
        var zoomOne = new Button { Content = "1:1", FontSize = 12 };
        var rowZoom = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        foreach (var element in new FrameworkElement[] { zoomOut, zoom, zoomIn, zoomText, zoomFit, zoomOne }) rowZoom.Children.Add(element);

        var preview = new Canvas { HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        var image = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
        var overlay = new Canvas { IsHitTestVisible = false };
        preview.Children.Add(image);
        preview.Children.Add(overlay);
        preview.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        // 放大后图片会超出对话框 → 套一层 ScrollViewer 让用户拖着看，而不是被裁掉。
        var previewHost = new ScrollViewer
        {
            Content = preview,
            MaxWidth = 470,
            MaxHeight = 330,
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollMode = ScrollMode.Auto,
            ZoomMode = ZoomMode.Disabled,
            Visibility = Visibility.Collapsed,
        };
        var marks = new List<double[]>();
        string? path = null;
        byte[]? pixels = null;
        int width = 0, height = 0;
        double fitScale = 1, zoomFactor = 1;
        bool busy = false;

        // 预览尺寸 = 原图尺寸 × 适应比例 × 放大倍数。标记存的是 0~1 比例，
        // 所以放大后位置自动跟着走，导出的数据不用改。
        void ApplySize()
        {
            if (width <= 0 || height <= 0) return;
            var scale = fitScale * zoomFactor;
            preview.Width = image.Width = width * scale;
            preview.Height = image.Height = height * scale;
            zoomText.Text = zoomFactor.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "×";
        }

        void Refresh()
        {
            help.Text = annotated
                ? "选择只包含目标窗口的截图，直接在预览上点选目标位置；点不准就放大（滑块 / Ctrl+滚轮 / 1:1）再点。图上已经画好红圈时，点「识别红圈」会把已有标记吸附到圈心。"
                : "选择裁剪好的按钮小图（应有明显纹理）。回放时在目标窗口内找图，未找到或结果有歧义时不点。";
            rowMarks.Visibility = annotated ? Visibility.Visible : Visibility.Collapsed;
            scan.Visibility = undo.Visibility = clear.Visibility = removeMark.Visibility = remove.Visibility = annotated ? Visibility.Visible : Visibility.Collapsed;
            rowZoom.Visibility = previewHost.Visibility = preview.Visibility = path is null ? Visibility.Collapsed : Visibility.Visible;
            removeMark.ItemsSource = Enumerable.Range(1, marks.Count).Select(i => $"标记 {i}").ToArray();
            removeMark.IsEnabled = !busy && annotated && marks.Count > 0;
            remove.IsEnabled = false;
            pick.IsEnabled = !busy;
            scan.IsEnabled = !busy && annotated && pixels is not null;
            undo.IsEnabled = clear.IsEnabled = !busy && annotated && marks.Count > 0;
            save.IsEnabled = !busy && path is not null && (!annotated || marks.Count > 0);
            overlay.Children.Clear();
            if (!annotated) return;
            for (var i = 0; i < marks.Count; i++)
            {
                var badge = new Border
                {
                    CornerRadius = new CornerRadius(10),
                    Width = 20, Height = 20,
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Firebrick),
                    Child = new TextBlock
                    {
                        Text = (i + 1).ToString(), FontSize = 11,
                        Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    },
                };
                Canvas.SetLeft(badge, marks[i][0] * preview.Width - 10);
                Canvas.SetTop(badge, marks[i][1] * preview.Height - 10);
                overlay.Children.Add(badge);
            }
        }

        zoom.ValueChanged += (_, _) =>
        {
            zoomFactor = zoom.Value;
            ApplySize();
            Refresh();
        };
        zoomIn.Click += (_, _) => zoom.Value = Math.Min(zoom.Maximum, zoom.Value + 1);
        zoomOut.Click += (_, _) => zoom.Value = Math.Max(zoom.Minimum, zoom.Value - 1);
        zoomFit.Click += (_, _) => zoom.Value = zoom.Minimum;
        // 1:1 = 图片像素和屏幕像素 1:1。fitScale 可能极小（1080p 截图缩到 460 宽 ≈ 0.43），
        // 1/fitScale 有时超过滑块上限 —— Math.Clamp 兜住，宁可停在最大倍数。
        zoomOne.Click += (_, _) =>
        {
            if (width <= 0) return;
            zoom.Value = Math.Clamp(1 / fitScale, zoom.Minimum, zoom.Maximum);
        };
        // Ctrl+滚轮缩放：不按 Ctrl 就让外层 ScrollViewer 正常滚。
        // 必须在 Canvas 上吃掉（它是最内层），否则事件冒泡到 ScrollViewer 会变成滚动。
        preview.PointerWheelChanged += (_, e) =>
        {
            if (width <= 0) return;
            var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.LeftControl)
                | Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.RightControl);
            if ((ctrl & Windows.UI.Core.CoreVirtualKeyStates.Down) != Windows.UI.Core.CoreVirtualKeyStates.Down) return;
            var delta = e.GetCurrentPoint(preview).Properties.MouseWheelDelta;
            if (delta == 0) return;
            e.Handled = true;
            zoom.Value = Math.Clamp(zoom.Value * (delta > 0 ? 1.25 : 0.8), zoom.Minimum, zoom.Maximum);
        };
        pick.Click += async (_, _) =>
        {
            busy = true;
            Refresh();
            try
            {
                var selected = await DialogHelper.PickOpenFileAsync(("PNG", ".png"), ("JPEG", ".jpg"), ("JPEG", ".jpeg"));
                if (selected is null) return;
                var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(selected);
                using var stream = await file.OpenReadAsync();
                var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
                var w = checked((int)decoder.OrientedPixelWidth);
                var h = checked((int)decoder.OrientedPixelHeight);
                if (w <= 0 || h <= 0 || (long)w * h > 16_000_000) throw new InvalidDataException("图片过大或尺寸无效。");
                var data = await decoder.GetPixelDataAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                    Windows.Graphics.Imaging.BitmapAlphaMode.Straight, new Windows.Graphics.Imaging.BitmapTransform(),
                    Windows.Graphics.Imaging.ExifOrientationMode.RespectExifOrientation,
                    Windows.Graphics.Imaging.ColorManagementMode.ColorManageToSRgb);
                var raster = data.DetachPixelData();
                var scale = Math.Min(1, Math.Min(460.0 / w, 320.0 / h));

                // BitmapImage 是 DependencyObject + SetSourceAsync 操作 UI 对象，必须在 UI 线程创建/发起。
                var bitmap = await RunOnUiThreadAsync(() => new Microsoft.UI.Xaml.Media.Imaging.BitmapImage());
                stream.Seek(0);
                var decode = await RunOnUiThreadAsync(() => bitmap.SetSourceAsync(stream));
                await decode;

                // 后面的属性赋值同样回 UI 线程。
                await RunOnUiThreadAsync(() =>
                {
                    image.Source = bitmap;
                    path = selected;
                    width = w;
                    height = h;
                    pixels = raster;
                    marks.Clear();
                    // 先落 width/height 再改缩放：ValueChanged 里 ApplySize 用的是这两个值，
                    // 顺序反了会按上一张图的尺寸算预览。
                    fitScale = scale;
                    zoomFactor = zoom.Value = zoom.Minimum;
                    ApplySize();
                    preview.Visibility = Visibility.Visible;
                    previewHost.Visibility = Visibility.Visible;
                    previewHost.ChangeView(0, 0, null, true);
                    feedback.Text = "";
                });
            }
            catch (Exception ex)
            {
                FailureLog.Write("task-edit.gui-image-read", ex);
                DispatchToUi(() => feedback.Text = $"无法读取图片：{ex.Message}");
            }
            finally { busy = false; DispatchToUi(Refresh); }
        };
        preview.PointerPressed += (_, e) =>
        {
            if (busy || !annotated || path is null || preview.Width <= 0 || preview.Height <= 0) return;
            var point = e.GetCurrentPoint(preview);
            if (!point.Properties.IsLeftButtonPressed) return;
            var x = point.Position.X / preview.Width;
            var y = point.Position.Y / preview.Height;
            if (marks.Count >= 32 || x < 0 || x >= 1 || y < 0 || y >= 1) return;
            marks.Add(new[] { x, y });
            // 立刻回一句「第几个点」：之前点了没任何文字反馈，用户会以为点击没生效。
            feedback.Text = $"已添加标记 {marks.Count}。点其它位置继续添加；点歪了用「撤销上一个点」。";
            Refresh();
        };
        scan.Click += async (_, _) =>
        {
            if (pixels is not { } raster) return;
            var w = width;
            var h = height;
            var manual = marks.Select(p => new[] { p[0], p[1] }).ToList();
            busy = true;
            Refresh();
            try
            {
                var found = await Task.Run(() => Yomori.Tools.GuiLocatorMath.FindRedMarks(raster, w, h));
                DispatchToUi(() =>
                {
                    // 以前这里无条件 marks.Clear() + AddRange(found)：只要图里没有红圈，
                    // 用户刚点的点就被抹掉，还弹一句「未找到可用红圈」—— 看着像点击无效。
                    // 现在分两种：没有手动点 → 追加所有候选；已有手动点 → 就近吸附，绝不清空。
                    if (found.Count == 0)
                    {
                        feedback.Text = manual.Count > 0
                            ? "图里没有识别到红圈（需要接近环形的纯红描边）。已点的标记保留，直接在预览上点准即可。"
                            : "图里没有识别到可用的红圈，请直接在预览上点选目标位置。";
                        return;
                    }
                    if (manual.Count == 0)
                    {
                        foreach (var candidate in found.Take(32)) marks.Add(candidate);
                        feedback.Text = $"找到 {found.Count} 个红圈候选，请核对；点错可撤销或单独移除。";
                        return;
                    }
                    // 吸附半径按图的大小走：小截图 24px 起，1080p 约 90px，避免抓到远处的圈。
                    // 吸附本身是纯数学（GuiLocatorMath.SnapMarks），冒烟里能直接断言「没吸上就保留原点」。
                    var limit = Yomori.Tools.GuiLocatorMath.SnapLimitPx(w, h);
                    var absorbed = Yomori.Tools.GuiLocatorMath.SnapMarks(manual, found, w, h, limit, out var snapped);
                    marks.Clear();
                    marks.AddRange(absorbed);
                    feedback.Text = snapped == 0
                        ? $"已点的 {marks.Count} 处附近没有红圈，标记保持原样。放大后直接在预览上点准即可。"
                        : snapped == marks.Count
                            ? $"已把 {snapped} 个标记吸附到红圈中心。"
                            : $"已把 {snapped} 个标记吸附到红圈中心，其余 {marks.Count - snapped} 个保持原样。";
                });
            }
            catch (Exception ex)
            {
                FailureLog.Write("task-edit.gui-image-find-red-marks", ex);
                DispatchToUi(() => feedback.Text = $"无法识别红圈：{ex.Message}");
            }
            finally { busy = false; DispatchToUi(Refresh); }
        };
        undo.Click += (_, _) => { if (marks.Count > 0) marks.RemoveAt(marks.Count - 1); Refresh(); };
        clear.Click += (_, _) => { marks.Clear(); Refresh(); };
        removeMark.SelectionChanged += (_, _) => remove.IsEnabled = !busy && removeMark.SelectedIndex >= 0;
        remove.Click += (_, _) =>
        {
            var index = removeMark.SelectedIndex;
            if (!busy && index >= 0 && index < marks.Count) marks.RemoveAt(index);
            Refresh();
        };
        save.Click += async (_, _) =>
        {
            if (path is not { } selected) return;
            var target = process.Text.Trim();
            if (target.Length == 0 || target.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                feedback.Text = "请填写目标进程名，不要填写路径。";
                return;
            }
            if (annotated && marks.Count == 0) return;
            var windowTitle = title.Text.Trim();
            busy = true;
            Refresh();
            try
            {
                var output = await DialogHelper.PickSaveFileAsync("gui-profile", ("定位配置", ".json"));
                if (output is null) return;
                if (string.Equals(Path.GetFullPath(output), Path.GetFullPath(selected), StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(Path.GetExtension(output), ".json", StringComparison.OrdinalIgnoreCase))
                {
                    feedback.Text = "请选择不同于原图的 .json 文件。";
                    return;
                }
                var profileMarks = marks.Select(p => new GuiProfileArtifactStore.Marker(p[0], p[1])).ToArray();
                await VM.ExportGuiImageProfileAsync(output, selected, target, windowTitle, width, height, annotated,
                    profileMarks, Guid.NewGuid().ToString("N")[..12]);

                DispatchToUi(() =>
                {
                    applyProfile(expander, output);
                    feedback.Text = "定位配置已导出。远程执行时，目标账户需要能读取配置和模板图。";
                });
            }
            catch (Exception ex)
            {
                FailureLog.Write("task-edit.gui-image-profile-export", ex);
                DispatchToUi(() => feedback.Text = $"导出失败：{ex.Message}");
            }
            finally { busy = false; DispatchToUi(Refresh); }
        };
        foreach (var child in new UIElement[] { help, process, title, rowActions, rowMarks, rowSave, rowZoom, previewHost, feedback }) editor.Children.Add(child);
        Refresh();
        return expander;
    }

    private void OnDeleteTask(object sender, RoutedEventArgs e)
    {
        // 子任务编辑态下，工具栏删除作用于当前子任务。
        if (_editingSubtaskDraft is not null)
        {
            OnDeleteSubtaskClick(sender, e);
            return;
        }

        var task = LegacyTasks.SelectedTask;
        if (task is null || task.IsFinishTask)
        {
            return;
        }

        var index = LegacyTasks.Tasks.IndexOf(task);
        if (index < 0)
        {
            return;
        }

        var scopeId = TaskScopePlanner.NormalizeId(task.ChannelId);
        var scopeIndex = TaskScopePlanner.TasksForScope(LegacyTasks.Tasks, scopeId).IndexOf(task);
        if (!CommitPendingFormEdits() || !LegacyTasks.DeleteTask(task, NewEditId())) return;
        RecordUndo("task-delete", correlation =>
        {
            // 恢复原实例，让更早的排序、开关和子任务记录仍能找到这条任务。
            return LegacyTasks.RestoreTaskPosition(task, index, scopeId, scopeIndex, correlation);
        });
    }

    private void OnMoveUp(object sender, RoutedEventArgs e) => MoveSelectedTaskWithUndo(-1);

    private void OnMoveDown(object sender, RoutedEventArgs e) => MoveSelectedTaskWithUndo(1);

    // ---------------- 中：拖放排序（抓手拖动） ----------------

    /// <summary>
    /// 拖动状态。除了「被拖的是谁」，还要记住**起拖那一刻的行布局**：
    /// 拖动期间我们不碰集合，所以每行的布局位置是不变的 —— 缓存一次，
    /// 之后所有落点计算都是纯算术，不用再反复测量（测量还会被位移干扰）。
    /// </summary>
    private TaskConfig? _dragTask;
    private TaskMoveSource? _dragSource;
    private ChannelScope[] _dragChannels = Array.Empty<ChannelScope>();
    private FrameworkElement? _dragContainer;
    private TranslateTransform? _dragTranslate;
    private uint _dragPointerId;
    private bool _dragActive;
    private double _dragStartY;
    private double _dragGrabOffset;
    private double _lastPointerY;
    private double _dragSlotTop;
    private double _rowHeight;
    private double[] _rowTops = Array.Empty<double>();
    private int _dragFrom = -1;
    private int _dropTarget = -1;
    private int _shiftedTarget = -1;
    private DateTimeOffset _dragStartTime;

    // 子任务拖拽会话（与顶层共用 TaskList 的指针捕获与 4px 阈值）
    private TaskConfig? _dragSubtaskParent;
    private SubtaskMoveSource? _dragSubtaskSource;
    private int _dragSubtaskIndex = -1;
    private int _subDropIndex = -1;
    private FrameworkElement? _dragSubtaskRow;
    private FrameworkElement? _dragTaskContainer;
    private double _subDragStartY;
    private DateTimeOffset _subDragStartTime;
    private List<(SubtaskConfig Item, FrameworkElement Row, double Top, double Height)> _subRows = new();

    /// <summary>被「让位」视觉推开的行 → 它身上的位移变换（拖动结束要整批还原）。</summary>
    private readonly Dictionary<FrameworkElement, TranslateTransform> _rowTransforms = new();

    /// <summary>
    /// 正在播的位移动画。Storyboard 必须自己保活：只写局部变量的话可能播到一半被回收，
    /// 表现就是"偶尔动一下、偶尔瞬移"。
    /// </summary>
    private readonly List<Storyboard> _activeAnimations = new();
    private Storyboard? _detailStoryboard;
    private Storyboard? _subtaskBodyStoryboard;
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();

    private static void SetGripHover(FrameworkElement grip, double opacity)
    {
        // 手柄外层是 Border（TasksPage.xaml 里 Tag="TaskGrip"），Child 只在 Border 等类型上。
        if (grip is Border { Child: FrameworkElement dots })
        {
            dots.Opacity = opacity;
        }
    }

    private void OnTaskGripPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement grip)
        {
            SetGripHover(grip, 1.0);
        }
    }

    private void OnTaskGripPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement grip)
        {
            SetGripHover(grip, 0.75);
        }
    }

    private static FrameworkElement? FindAncestorByTag(DependencyObject? node, string tag)
    {
        while (node is FrameworkElement element)
        {
            if (element.Tag is string value && string.Equals(value, tag, StringComparison.Ordinal))
            {
                return element;
            }

            node = VisualTreeHelper.GetParent(element);
        }

        return null;
    }

    /// <summary>子任务手柄按下：与顶层共用 TaskList 捕获，但走独立的落点计算。</summary>
    private void OnSubtaskGripPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement grip || grip.DataContext is not SubtaskConfig item)
        {
            return;
        }

        if (!CanMoveHere || _dragTask is not null || _dragSubtaskParent is not null || !PrepareTaskMove()) return;
        var parent = TaskMoves.FindParent(LegacyTasks.Tasks, item);
        if (parent is null) return;
        var source = LegacyTasks.Capture(parent, item);
        if (!CurrentQueue(source.Parent) || !LegacyTasks.IsCurrent(source)) return;
        var index = source.Index;
        var row = FindAncestorByTag(grip, "SubtaskRow");
        var container = TaskList.ContainerFromItem(parent) as FrameworkElement;
        if (index < 0 || row is null || container is null)
        {
            return;
        }

        BuildSubRows(container);
        if (!_subRows.Select(entry => entry.Item).SequenceEqual(source.Siblings)) return;
        _dragSubtaskSource = source;
        _dragSubtaskParent = parent;
        _dragSubtaskIndex = index;
        _subDropIndex = index;
        _dragSubtaskRow = row;
        _dragTaskContainer = container;
        _subDragStartY = e.GetCurrentPoint(TaskList).Position.Y;
        _subDragStartTime = DateTimeOffset.Now;
        _dragActive = false;
        _dragTranslate = new TranslateTransform();
        row.RenderTransform = _dragTranslate;
        Canvas.SetZIndex(row, 100);
        _dragSlotTop = TopOf(row);
        _dragGrabOffset = _subDragStartY - _dragSlotTop;
        _rowHeight = row.ActualHeight;
        _shiftedTarget = -1;
        _dragPointerId = e.Pointer.PointerId;
        if (!TaskList.CapturePointer(e.Pointer)) { EndSubtaskDrag(null); return; }
        e.Handled = true;
    }

    private void BuildSubRows(FrameworkElement container)
    {
        _subRows = new List<(SubtaskConfig, FrameworkElement, double, double)>();
        foreach (var element in FindDescendants<FrameworkElement>(container))
        {
            if (element.Tag is not string tag || tag != "SubtaskRow" || element.DataContext is not SubtaskConfig step)
            {
                continue;
            }

            var top = element.TransformToVisual(TaskList).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            _subRows.Add((step, element, top, element.ActualHeight));
        }

        // 可视树顺序 = ItemsControl 顺序；保险起见按 Y 排一次。
        _subRows.Sort((a, b) => a.Item3.CompareTo(b.Item3));
    }

    private void HandleSubtaskDragMove(PointerRoutedEventArgs e)
    {
        if (_dragSubtaskParent is null || _dragSubtaskRow is null)
        {
            return;
        }

        var y = e.GetCurrentPoint(TaskList).Position.Y;
        if (!_dragActive)
        {
            if (Math.Abs(y - _subDragStartY) < 4)
            {
                return;
            }

            _dragActive = true;
            _dragSubtaskRow.Opacity = 0.4;
        }

        // 跟手：与顶层一样只改 RenderTransform，不触发布局。
        if (_dragTranslate is not null)
        {
            _dragTranslate.Y = y - _dragGrabOffset - _dragSlotTop;
        }

        UpdateSubtaskDropTarget(y);
        e.Handled = true;
    }

    private void UpdateSubtaskDropTarget(double y)
    {
        if (_dragTaskContainer is null || _subRows.Count == 0)
        {
            HideSubtaskDropLine();
            return;
        }

        var parentTop = TopOf(_dragTaskContainer);
        var firstTop = _subRows[0].Top;
        var lastBottom = _subRows[^1].Top + _subRows[^1].Height;
        var parentBottom = parentTop + _dragTaskContainer.ActualHeight;

        // 指针不在父行范围内，或落在父行标题区之外的顶层行 → 非法
        if (y < parentTop || y > parentBottom)
        {
            _subDropIndex = -1;
            ResetSubtaskShifts();
            HideSubtaskDropLine();
            return;
        }

        if (y < firstTop)
        {
            // 落在父任务行标题上 = 成为末尾子任务
            _subDropIndex = _subRows.Count - 1;
            ShiftSubtaskRows(_dragSubtaskIndex, _subDropIndex);
            ShowSubtaskDropLine(lastBottom);
            return;
        }

        var insertBefore = _subRows.Count;
        for (var i = 0; i < _subRows.Count; i++)
        {
            if (y < _subRows[i].Top + _subRows[i].Height / 2)
            {
                insertBefore = i;
                break;
            }
        }

        _subDropIndex = insertBefore > _dragSubtaskIndex ? insertBefore - 1 : insertBefore;
        ShiftSubtaskRows(_dragSubtaskIndex, _subDropIndex);
        var lineY = insertBefore >= _subRows.Count
            ? lastBottom
            : _subRows[insertBefore].Top;
        ShowSubtaskDropLine(lineY);
    }

    /// <summary>同父兄弟让位：与顶层共用 MoveRowTo/补间，只动子任务行。</summary>
    private void ShiftSubtaskRows(int from, int to)
    {
        if (to < 0 || to == _shiftedTarget || from < 0)
        {
            return;
        }

        _shiftedTarget = to;
        var up = to > from;
        var low = Math.Min(from, to);
        var high = Math.Max(from, to);
        for (var i = 0; i < _subRows.Count; i++)
        {
            if (i == from)
            {
                continue;
            }

            var row = _subRows[i].Row;
            var target = to == from
                ? 0.0
                : i >= low && i <= high ? (up ? -_rowHeight : _rowHeight) : 0.0;
            MoveRowTo(row, target);
        }
    }

    private void ResetSubtaskShifts()
    {
        _shiftedTarget = -1;
        foreach (var (_, row, _, _) in _subRows)
        {
            MoveRowTo(row, 0);
        }
    }

    private void ShowSubtaskDropLine(double y)
    {
        DropLine.Margin = new Thickness(1, Math.Max(0, y), 1, 0);
        DropLine.Visibility = Visibility.Visible;
    }

    private void HideSubtaskDropLine() => DropLine.Visibility = Visibility.Collapsed;

    private void EndSubtaskDrag(PointerRoutedEventArgs? e)
    {
        if (_dragSubtaskRow is not null)
        {
            _dragSubtaskRow.RenderTransform = null;
            _dragSubtaskRow.Opacity = 1;
            Canvas.SetZIndex(_dragSubtaskRow, 0);
        }

        ClearRowTransforms();
        _dragTranslate = null;
        _shiftedTarget = -1;
        _dragSubtaskParent = null;
        _dragSubtaskSource = null;
        _dragSubtaskIndex = -1;
        _subDropIndex = -1;
        _dragSubtaskRow = null;
        _dragTaskContainer = null;
        _subRows = new List<(SubtaskConfig, FrameworkElement, double, double)>();
        _dragActive = false;
        DropLine.Visibility = Visibility.Collapsed;

        if (e is not null)
        {
            TaskList.ReleasePointerCapture(e.Pointer);
        }
    }

    /// <summary>
    /// 抓手按下：抢在 ListViewItem 前面捕获指针。
    ///
    /// 之前两版都栽在这里：① 抓手挂 `CanDrag` 自己做 DragStarting/Drop —— 指针被
    /// ListViewItem 的按下/选择逻辑接走，子元素的拖拽手势根本不启动；② 改用 ListView
    /// 内置重排（`CanReorderItems` + `ReorderMode`）—— 同样按不动。
    ///
    /// 捕获挂在 **`TaskList`** 上而不是抓手/行容器上：拖动中容器可能被回收重建，
    /// 挂在它身上会连带丢失捕获、拖动当场断开。`e.Handled = true` 则挡住 ListViewItem
    /// 自己的按下处理（否则它随后又把指针抢回去）。
    ///
    /// 代价：点抓手不再顺带选中那一行 —— 抓手只有二十来像素宽，点行内文字照常选中。
    /// </summary>
    private void OnTaskGripPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement grip || grip.DataContext is not TaskConfig task)
        {
            return;
        }

        if (!CanMoveHere || _dragTask is not null || _dragSubtaskParent is not null) return;
        var source = LegacyTasks.Capture(task);
        if (!CurrentQueue(source)) return;
        _dragSource = source;
        _dragChannels = VM.ChannelScopes.ToArray();
        _dragTask = task;
        _dragSubtaskParent = null;
        _dragSubtaskIndex = -1;
        _dragSubtaskRow = null;
        _dragPointerId = e.Pointer.PointerId;
        _dragStartY = e.GetCurrentPoint(TaskList).Position.Y;
        _dragStartTime = DateTimeOffset.Now;
        _lastPointerY = _dragStartY;
        _dragFrom = source.Index;
        _dropTarget = _dragFrom;
        _dragActive = false;

        if (!TaskList.CapturePointer(e.Pointer)) { EndDrag(null); return; }
        e.Handled = true;
    }

    /// <summary>
    /// 移动：过 4px 阈值才算起拖，之后 ① 被拖的行追着指针走；② 其余行按落点上下让位。
    ///
    /// ⚠️ **全程不改集合**。改一次 ListView 就会回收/重建那一行的容器，位移和捕获一起失效
    /// （症状：拖过一行就断开、直接跳到新位置）。"让位"是纯视觉的 —— 给别的行加
    /// <c>TranslateTransform</c>，布局一个像素都没动。真正的排序只在松手时做一次。
    /// </summary>
    private void OnTaskGripPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragSubtaskParent is not null && e.Pointer.PointerId == _dragPointerId)
        {
            HandleSubtaskDragMove(e);
            return;
        }

        if (_dragTask is null || e.Pointer.PointerId != _dragPointerId)
        {
            return;
        }

        _lastPointerY = e.GetCurrentPoint(TaskList).Position.Y;

        if (!_dragActive)
        {
            if (Math.Abs(_lastPointerY - _dragStartY) < 4)
            {
                return;
            }

            if (!BeginDragVisual())
            {
                return;
            }

            _dragActive = true;
        }

        FollowPointer();
        UpdateDropTarget();
        e.Handled = true;
    }

    private void HandleSubtaskDragRelease(PointerRoutedEventArgs e)
    {
        var source = _dragSubtaskSource;
        var moved = _dragActive;
        var point = e.GetCurrentPoint(TaskList).Position;
        // 松手可能比最后一次 PointerMoved 更远。只能落到原父项的可见范围内。
        if (moved && source is not null && CurrentQueue(source.Parent) && LegacyTasks.IsCurrent(source)
            && point.X >= 0 && point.X <= TaskList.ActualWidth && point.Y >= 0 && point.Y <= TaskList.ActualHeight
            && ReferenceEquals(_dragTaskContainer, TaskList.ContainerFromItem(source.Parent.Task)))
            UpdateSubtaskDropTarget(point.Y);
        else _subDropIndex = -1;
        var target = _subDropIndex;
        var elapsed = DateTimeOffset.Now - _subDragStartTime;
        EndSubtaskDrag(e);
        if (source is null || !CurrentQueue(source.Parent) || !LegacyTasks.IsCurrent(source)) return;
        if (!moved)
        {
            if (elapsed < TimeSpan.FromMilliseconds(300))
            {
                if (!CommitPendingFormEdits() || !CurrentQueue(source.Parent) || !LegacyTasks.IsCurrent(source)) return;
                LegacyTasks.SelectedTask = source.Parent.Task;
                BeginSubtaskEdit(source.Parent.Task, source.Item, source.Index);
            }
            return;
        }
        // 仅允许按下时的同一父项和同一组兄弟。越界、跨父及已过期的落点全部回弹。
        if (target < 0 || target == source.Index || !PrepareTaskMove()) return;
        MoveSubtaskWithUndo(source, target);
    }

    private void OnTaskGripPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragSubtaskParent is not null && e.Pointer.PointerId == _dragPointerId)
        {
            HandleSubtaskDragRelease(e);
            return;
        }

        if (_dragTask is null || e.Pointer.PointerId != _dragPointerId)
        {
            return;
        }

        var task = _dragTask;
        var moved = _dragActive;
        var point = e.GetCurrentPoint(TaskList).Position;
        var target = point.X >= 0 && point.X <= TaskList.ActualWidth ? _dropTarget : -1;
        var elapsed = DateTimeOffset.Now - _dragStartTime;
        var channel = moved ? HitTestChannelScope(e) : null;
        var source = _dragSource;
        var channels = _dragChannels;
        EndDrag(e);
        if (source is null || !CurrentQueue(source) || !VM.ChannelScopes.SequenceEqual(channels)) return;
        if (moved)
        {
            if (channel is { IsMissing: false })
                RecordTaskMove(source, id => LegacyTasks.AcrossScopes(source, channel.Id, id));
            else if (channel is null && target >= 0)
                RecordTaskMove(source, id => LegacyTasks.ToIndex(source, target, id));
        }
        else if (elapsed < TimeSpan.FromMilliseconds(300))
        {
            // 手柄内短按 = 点击选中（<4px 且 <300ms），不重排。
            if (!CommitPendingFormEdits() || !CurrentQueue(source)) return;
            LegacyTasks.SelectedTask = task;
            SyncTaskSelection();
        }
    }

    /// <summary>指针是否落在某条通道行上（跨通道拖拽的落点）。</summary>
    private ChannelScope? HitTestChannelScope(PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(ScopeList).Position;
        if (point.X < 0 || point.Y < 0
            || point.X > ScopeList.ActualWidth || point.Y > ScopeList.ActualHeight)
        {
            return null;
        }

        for (var i = 0; i < VM.ChannelScopes.Count; i++)
        {
            if (ScopeList.ContainerFromIndex(i) is not FrameworkElement row)
            {
                continue;
            }

            var top = row.TransformToVisual(ScopeList).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            if (point.Y >= top && point.Y <= top + row.ActualHeight)
            {
                return VM.ChannelScopes[i];
            }
        }

        return null;
    }

    /// <summary>
    /// 捕获真丢了（Esc、窗口失焦、被别的元素抢走）才收尾。
    /// 拖动中容器被回收**不会**再走到这里 —— 捕获在 ListView 上，容器挪动不影响它。
    /// </summary>
    private void OnDragCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _dragPointerId) return;
        if (_dragSubtaskParent is not null)
        {
            EndSubtaskDrag(null);
        }
        else if (_dragTask is not null)
        {
            EndDrag(null);
        }
    }

    // ---------------- 拖动的内部逻辑 ----------------

    /// <summary>起拖：挂位移变换、压暗、抬到兄弟之上，并把此刻的行布局缓存下来。</summary>
    private bool BeginDragVisual()
    {
        if (_dragTask is null || _dragSource is null || !CurrentQueue(_dragSource)
            || TaskList.Items.Count != _dragSource.Rows.Length) return false;

        _dragContainer = TaskList.ContainerFromItem(_dragTask) as FrameworkElement;
        if (_dragContainer is null)
        {
            return false;
        }

        _dragTranslate = new TranslateTransform();
        _dragContainer.RenderTransform = _dragTranslate;
        _dragContainer.Opacity = 0.4;
        Canvas.SetZIndex(_dragContainer, 100);

        // 位移此刻还是 0，量到的是真实槽位；抓取偏移按它算，之后一路不变量
        _dragSlotTop = TopOf(_dragContainer);
        _dragGrabOffset = _lastPointerY - _dragSlotTop;
        _rowHeight = _dragContainer.ActualHeight;

        var count = TaskList.Items.Count;
        var tops = new double[count];
        for (var i = 0; i < count; i++)
        {
            tops[i] = TaskList.ContainerFromIndex(i) is FrameworkElement row ? TopOf(row) : double.NaN;
        }

        _rowTops = tops;
        _shiftedTarget = -1;
        return true;
    }

    /// <summary>
    /// 让被拖的行跟住指针：维持「行顶 = 指针 − 抓取偏移」。
    ///
    /// 直接用起拖时缓存的槽位算，不再测量 —— `TransformToVisual` 会把元素自身的
    /// RenderTransform 算进去，边量边改就成了「位移取决于位移」的自指，会越拖越飘。
    /// </summary>
    private void FollowPointer()
    {
        if (!_dragActive || _dragTranslate is null)
        {
            return;
        }

        _dragTranslate.Y = _lastPointerY - _dragGrabOffset - _dragSlotTop;
    }

    /// <summary>
    /// 算落点 + 让别的行让位 + 画提示线。全部按起拖时缓存的行位置算，纯算术。
    /// </summary>
    private void UpdateDropTarget()
    {
        if (_dragTask is null || _dragFrom < 0)
        {
            return;
        }

        var count = _rowTops.Length;
        if (count == 0)
        {
            return;
        }

        var insertBefore = count;
        for (var i = 0; i < count; i++)
        {
            if (i == _dragFrom || double.IsNaN(_rowTops[i]))
            {
                continue;
            }

            if (_lastPointerY < _rowTops[i] + _rowHeight / 2)
            {
                insertBefore = i;
                break;
            }
        }

        if (_dragSource is not { } source || source.Rows.Length != count) return;
        insertBefore = TaskScopePlanner.ClampInsertIndex(source.Rows, insertBefore);
        // 「插到第 i 行之前」抽走被拖项之后要减一，否则往后拖永远差一位
        _dropTarget = insertBefore >= count
            ? count - 1
            : insertBefore > _dragFrom ? insertBefore - 1 : insertBefore;

        ShiftRows(_dragFrom, _dropTarget);

        if (_dropTarget == _dragFrom)
        {
            DropLine.Visibility = Visibility.Collapsed;
            return;
        }

        var y = insertBefore >= count
            ? _rowTops[count - 1] + _rowHeight
            : _rowTops[insertBefore];

        if (double.IsNaN(y)) { DropLine.Visibility = Visibility.Collapsed; return; }
        DropLine.Margin = new Thickness(1, Math.Max(0, y), 1, 0);
        DropLine.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 让位：被拖行原位置与落点之间的其它行整体上移/下移一个行高，**带补间**。
    ///
    /// 只加 `RenderTransform`，布局与集合都不动 —— 这是拖动期间唯一既安全又能出效果的做法。
    /// 目标值没变的行直接跳过，避免每次指针移动都重建动画。
    /// </summary>
    private void ShiftRows(int from, int to)
    {
        if (to == _shiftedTarget)
        {
            return;
        }

        _shiftedTarget = to;

        var up = to > from;
        var low = Math.Min(from, to);
        var high = Math.Max(from, to);

        for (var i = 0; i < _rowTops.Length; i++)
        {
            if (i == from || TaskList.ContainerFromIndex(i) is not FrameworkElement row)
            {
                continue;
            }

            // 落在区间内的行让开一个行高，其余（包括退出区间的）回原位
            var target = to != from && i >= low && i <= high ? (up ? -_rowHeight : _rowHeight) : 0.0;
            MoveRowTo(row, target);
        }
    }

    /// <summary>把某一行推到 <paramref name="target"/>（0 = 原位），带补间。</summary>
    private void MoveRowTo(FrameworkElement row, double target)
    {
        if (!_rowTransforms.TryGetValue(row, out var transform))
        {
            if (Math.Abs(target) < 0.5)
            {
                return;   // 本来就在原位，不用白建一个变换
            }

            transform = new TranslateTransform();
            row.RenderTransform = transform;
            _rowTransforms[row] = transform;
        }

        AnimateShift(transform, target);
    }

    /// <summary>
    /// `TranslateTransform.Y` 的补间。
    ///
    /// 它是**独立动画**（不触发布局），所以不加 `EnableDependentAnimation` 也能跑；
    /// 只给 `To`，起始值就是当前值，连续改变落点时能顺滑接力。
    /// </summary>
    private void AnimateShift(TranslateTransform transform, double target)
    {
        if (Math.Abs(transform.Y - target) < 0.5)
        {
            return;
        }

        var animation = new DoubleAnimation
        {
            To = target,
            Duration = new Duration(TimeSpan.FromMilliseconds(120)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        Storyboard.SetTarget(animation, transform);
        Storyboard.SetTargetProperty(animation, "Y");

        var board = new Storyboard();
        board.Children.Add(animation);
        board.Completed += (_, _) =>
        {
            _activeAnimations.Remove(board);

            // 播完显式落值：HoldEnd 会让动画值长期压住属性，之后谁再改都不生效
            transform.Y = target;
        };

        _activeAnimations.Add(board);
        board.Begin();
    }

    /// <summary>整批还原：停掉动画、把位移归零、摘掉变换。</summary>
    private void ClearRowTransforms()
    {
        foreach (var board in _activeAnimations.ToList())
        {
            board.Stop();
        }

        _activeAnimations.Clear();

        foreach (var pair in _rowTransforms)
        {
            pair.Value.Y = 0;
            pair.Key.RenderTransform = null;
        }

        _rowTransforms.Clear();
        _shiftedTarget = -1;
    }

    /// <summary>收尾：摘位移、还原让位、恢复不透明度与层级、隐藏提示线。排序在调用方做。</summary>
    private void EndDrag(PointerRoutedEventArgs? e)
    {
        if (_dragContainer is not null)
        {
            _dragContainer.RenderTransform = null;
            _dragContainer.Opacity = 1;
            Canvas.SetZIndex(_dragContainer, 0);
        }

        ClearRowTransforms();

        // 先清状态再放捕获：ReleasePointerCapture 会同步抛 PointerCaptureLost，
        // 那时若 _dragTask 还在，就会又走一遍 EndDrag。
        _dragTask = null;
        _dragSource = null;
        _dragChannels = Array.Empty<ChannelScope>();
        _dragContainer = null;
        _dragTranslate = null;
        _dragActive = false;
        _dragFrom = -1;
        _rowTops = Array.Empty<double>();
        DropLine.Visibility = Visibility.Collapsed;

        if (e is not null)
        {
            TaskList.ReleasePointerCapture(e.Pointer);
        }
    }

    private double TopOf(FrameworkElement element) =>
        element.TransformToVisual(TaskList).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LibraryOwner is not null || _syncing || LegacyTasks.IsSynchronizing || !_isPageLoaded || VM.IsUpdatingMoveSelection || _settingsTask is not null)
        {
            return;
        }

        if (!CommitPendingFormEdits()) { SyncTaskSelection(); return; }
        // 换选中项即离开子任务编辑态（同一个父任务下也退出，避免表单串台）。
        ClearSubtaskEditState();
        LegacyTasks.SelectedTask = TaskList.SelectedItem as TaskConfig;
        PlayDetailTransition();
    }

    /// <summary>P1 动效：只在选中项切换时播，字段编辑不播。</summary>
    private void PlayDetailTransition()
    {
        _detailStoryboard?.Stop();

        if (!_uiSettings.AnimationsEnabled)
        {
            DetailContent.Opacity = 1;
            DetailTranslate.X = 0;
            return;
        }

        DetailContent.Opacity = 0;
        DetailTranslate.X = 8;

        var storyboard = new Storyboard();
        var opacity = new DoubleAnimation
        {
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(opacity, DetailContent);
        Storyboard.SetTargetProperty(opacity, "Opacity");

        var slide = new DoubleAnimation
        {
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(slide, DetailTranslate);
        Storyboard.SetTargetProperty(slide, "X");

        storyboard.Children.Add(opacity);
        storyboard.Children.Add(slide);
        _detailStoryboard = storyboard;
        storyboard.Begin();

        var generation = _loadGeneration;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsCurrentPage(generation)) DetailScrollViewer.ChangeView(0, 0, null);
        });
    }

    private void ClearSubtaskEditState()
    {
        _editingSubtaskParent = null;
        _editingSubtaskDraft = null;
        _editingSubtaskSource = null;
        _editingSubtaskExpected = null;
        _editingSubtaskToken = null;
        _editingSubtaskIndex = -1;
        if (SubtaskFormHost is not null)
        {
            SubtaskImageEditorHost.Content = null;
            SubtaskFormHost.DataContext = null;
            SubtaskFormHost.Visibility = Visibility.Collapsed;
            BreadcrumbBar.Visibility = Visibility.Collapsed;
            DetailTitle.Text = "快捷设置";
        }
    }

    // ---------------- 右：任务详情 ----------------

    /// <summary>
    /// 「移到通道…」菜单：点击时现填 —— 通道随时可能被增删改，写死必然过期。
    ///
    /// 顺带说明为什么它是**代码里 new** 的而不是写在 XAML 里：放在 <c>Page.Resources</c> 并带
    /// x:Name 时，XAML 生成的 <c>Connect()</c> 会把具名资源的连接序号与后面控件的序号错位，
    /// 页面一构造就抛 <c>InvalidCastException</c>（把 Flyout 当 Button 转型）—— 页面根本进不去。
    /// </summary>
    private void OnMoveToChannelClick(object sender, RoutedEventArgs e)
    {
        if (!_isPageLoaded || LibraryOwner is not null || _settingsTask is not null) return;
        if (VM.IsRunning)
        {
            ShowToggleNotice("执行中不可移动任务，请先停止。", "知道了", null);
            return;
        }

        // 收尾任务与通道绑定（"这条通道跑完做什么"），换通道没有意义
        if (LegacyTasks.SelectedTask is not { } task || task.IsFinishTask)
        {
            ShowToggleNotice("收尾任务固定属于它所在的那条通道。", "知道了", null);
            return;
        }

        var source = LegacyTasks.Capture(task);
        var flyout = new Flyout();
        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            MaxHeight = 420,
            MinWidth = 300,
        };

        foreach (var scope in VM.ChannelScopes)
        {
            var isCurrent = string.Equals(scope.Id, VM.SelectedScope?.Id, StringComparison.Ordinal);
            var panel = new StackPanel { Spacing = 2, Padding = new Thickness(0, 4, 0, 4) };
            panel.Children.Add(new TextBlock
            {
                Text = $"{scope.Name} · {scope.TaskCount} 个任务{(isCurrent ? "（当前通道）" : string.Empty)}",
                FontSize = 13,
            });
            panel.Children.Add(new TextBlock
            {
                Text = "移动后该任务使用目标通道的全局设置，本地路径不变",
                FontSize = 11,
                Opacity = 0.65,
                TextWrapping = TextWrapping.Wrap,
            });
            if (!scope.IsUsable)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = "该通道当前已停用，移动后不会执行",
                    FontSize = 11,
                    Foreground = (Brush)Application.Current.Resources["YomoriWarningBrush"],
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            list.Items.Add(new ListViewItem
            {
                Content = panel,
                Tag = scope,
                IsEnabled = !isCurrent && !scope.IsMissing,
            });
        }

        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is not ListViewItem { Tag: ChannelScope target }) return;
            flyout.Hide();
            if (CanMoveHere && ReferenceEquals(LegacyTasks.SelectedTask, task) && VM.ChannelScopes.Contains(target) && !target.IsMissing)
                RecordTaskMove(source, id => LegacyTasks.AcrossScopes(source, target.Id, id));
        };

        flyout.Content = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = "移到通道…", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.Medium },
                list,
            },
        };
        flyout.ShowAt((FrameworkElement)sender);
    }

    // ---------------- 选中态同步 ----------------

    private void SyncScopeSelection()
    {
        _syncing = true;
        try
        {
            // 同 SyncTaskSelection：ChannelScopes 每次刷新都被整体重建，
            // 旧引用必然不在集合里 —— 绝不能把它直接塞给 ListView.SelectedItem。
            var scope = VM.SelectedScope;
            if (scope is null || !VM.ChannelScopes.Contains(scope))
            {
                ScopeList.SelectedItem = null;
            }
            else
            {
                ScopeList.SelectedItem = scope;
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private void SyncTaskSelection()
    {
        _syncing = true;
        try
        {
            LegacyTasks.Refresh();
            PruneExpanderMemory();
            // ⚠️ 赋一个「不在 ItemsSource 里」的对象给 ListView.SelectedItem，
            //    WinUI 会反复测量/布局失效把 UI 线程拖进死循环（2026-10-04 导入配置后卡死）。
            //    集合刚被整体替换（增删 / 排序 / 改派 / 导入）时旧引用必然已失效，
            //    所以这里先置空再设 —— 让列表始终回到一个自洽的选中态。
            var selected = LegacyTasks.SelectedTask;
            foreach (var item in LegacyTasks.Tasks)
            {
                item.IsSelected = ReferenceEquals(item, selected);
            }

            if (selected is null || !LegacyTasks.ScopeTasks.Contains(selected))
            {
                TaskList.SelectedItem = null;
            }
            else
            {
                TaskList.SelectedItem = selected;
            }
        }
        finally
        {
            _syncing = false;
        }

        ScopeEmptyState.Visibility = LegacyTasks.ScopeTasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool _followCurrentItem = true;
    private bool _failureNoticeShown;
    private bool _detailDirty;

    private void OnDetailTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_syncing)
        {
            // TextChanged from a programmatic form refresh can arrive after SyncForm returns.
            if (sender is TextBox { FocusState: not FocusState.Unfocused }) _detailDirty = true;
        }
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in FindDescendants<T>(child))
            {
                yield return nested;
            }
        }
    }

    private void WireDetailDirtyTracking()
    {
        foreach (var box in FindDescendants<TextBox>(FormHost))
        {
            box.TextChanged -= OnDetailTextChanged;
            box.TextChanged += OnDetailTextChanged;
            box.LostFocus -= OnDetailLostFocus;
            box.LostFocus += OnDetailLostFocus;
        }

        foreach (var combo in FindDescendants<ComboBox>(FormHost))
        {
            combo.SelectionChanged -= OnDetailSelectionChanged;
            combo.SelectionChanged += OnDetailSelectionChanged;
            combo.LostFocus -= OnDetailLostFocus;
            combo.LostFocus += OnDetailLostFocus;
        }

        foreach (var number in FindDescendants<NumberBox>(FormHost))
        {
            number.ValueChanged -= OnDetailValueChanged;
            number.ValueChanged += OnDetailValueChanged;
            number.LostFocus -= OnDetailLostFocus;
            number.LostFocus += OnDetailLostFocus;
        }
    }

    private void OnDetailSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing)
        {
            if (sender is ComboBox { FocusState: not FocusState.Unfocused } or ComboBox { IsDropDownOpen: true }) _detailDirty = true;
        }
    }

    private void OnDetailValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_syncing)
        {
            if (sender.FocusState != FocusState.Unfocused) _detailDirty = true;
        }
    }

    private void OnDetailLostFocus(object sender, RoutedEventArgs e)
    {
        _detailDirty = false;
        if (LibraryOwner is null && _isPageLoaded) QueueLegacyDraftCommit();
    }

    private void OnFollowChipChanged(object sender, RoutedEventArgs e)
    {
        _followCurrentItem = FollowChip.IsChecked == true;
        if (_followCurrentItem)
        {
            ScrollToCurrentItem();
        }
    }

    private void ScrollToCurrentItem()
    {
        var name = VM.CurrentTaskDisplay;
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var current = LegacyTasks.ScopeTasks.FirstOrDefault(task =>
            string.Equals(task.DisplayName, name, StringComparison.Ordinal));
        if (current is not null)
        {
            var generation = _loadGeneration;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (IsCurrentPage(generation) && LegacyTasks.ScopeTasks.Contains(current) &&
                    string.Equals(VM.CurrentTaskDisplay, name, StringComparison.Ordinal)) TaskList.ScrollIntoView(current);
            });
        }
    }

    /// <summary>
    /// P0-C2：运行态焦点。只改状态呈现与滚动，不改集合；
    /// 详情正在输入（TextBox 有焦点）时绝不自动切选中项。
    /// </summary>
    private void SyncRunFocus()
    {
        var currentName = VM.CurrentTaskDisplay;
        TaskConfig? current = null;
        foreach (var task in LegacyTasks.Tasks)
        {
            var isCurrent = VM.IsRunFocus
                            && !string.IsNullOrWhiteSpace(currentName)
                            && string.Equals(task.DisplayName, currentName, StringComparison.Ordinal);
            task.IsCurrent = isCurrent;
            if (isCurrent)
            {
                current = task;
                task.StatusTone = "Running";
                task.BadgeText = "运行中";
            }
            else if (string.Equals(task.StatusTone, "Running", StringComparison.Ordinal))
            {
                task.StatusTone = "Idle";
                task.BadgeText = "空闲";
            }
        }

        if (current is null || !_followCurrentItem || _settingsTask is not null)
        {
            return;
        }

        // 详情有未提交编辑（文本已改但未失焦）时不抢焦点、不切选中项；Chip 仍可手动恢复滚动。
        if (_detailDirty || FocusManager.GetFocusedElement() is TextBox or ComboBox or NumberBox)
        {
            return;
        }

        var generation = _loadGeneration;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsCurrentPage(generation) || LibraryOwner is not null || _settingsTask is not null ||
                !LegacyTasks.ScopeTasks.Contains(current) || !string.Equals(VM.CurrentTaskDisplay, currentName, StringComparison.Ordinal) ||
                _detailDirty || LegacyTasks.HasPendingDrafts || FocusManager.GetFocusedElement() is TextBox or ComboBox or NumberBox) return;
            TaskList.ScrollIntoView(current);
            if (!ReferenceEquals(LegacyTasks.SelectedTask, current) && _followCurrentItem)
            {
                LegacyTasks.SelectedTask = current;
            }
        });
    }

    private void OnScriptPathTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing || EditorTask is not { } task)
        {
            return;
        }

        UpdatePathValidation(task);
    }

    private void UpdateTimeoutHint(string action)
    {
        TimeoutActionHint.Text = EditorTask?.TimeoutMinutes == 0
            ? "0 表示不限时。已保留超时动作，当前不会触发。"
            : action switch
        {
            TimeoutActions.SkipAndContinue => "不结束：超时后不杀进程，直接执行下一项。",
            TimeoutActions.StopAll => "停止全部任务：超时后结束当前项并停止本轮执行。",
            _ => "强制结束并继续：超时后结束进程并执行下一项。",
        };
    }

    private void UpdatePathValidation(TaskConfig task, bool focusOnMissing = false)
    {
        var missing = task.IsScriptTask && !TaskCompatibilityGuard.IsLegacyMasTask(task)
                      && !string.IsNullOrWhiteSpace(task.ScriptPath)
                      && (task.ScriptProjectId is null || !ScriptRunsOnRemoteHost(task))
                      && !File.Exists(task.ScriptPath);
        if (!missing)
        {
            PathErrorHint.Visibility = Visibility.Collapsed;
            ScriptPathBox.ClearValue(Control.BorderBrushProperty);
            return;
        }

        PathErrorHint.Text = $"找不到文件：{task.ScriptPath}";
        PathErrorHint.Visibility = Visibility.Visible;
        ScriptPathBox.BorderBrush = (Brush)Application.Current.Resources["YomoriDangerSemanticBrush"];
        if (focusOnMissing && FormHost.Visibility == Visibility.Visible)
        {
            ScriptPathBox.Focus(FocusState.Programmatic);
        }
    }

    private void UpdateAdvancedModified(TaskConfig task)
    {
        var modified = task.IsScriptTask
                       && (task.ConfirmEnterDelaySeconds > 0
                           || !string.IsNullOrWhiteSpace(task.ProcessKeywordsText)
                           || !string.IsNullOrWhiteSpace(task.WindowKeywordsText)
                           || !string.IsNullOrWhiteSpace(task.LauncherProcess)
                           || !string.IsNullOrWhiteSpace(task.MainProcess)
                           || !string.IsNullOrWhiteSpace(task.GameProcess));
        AdvancedModifiedDot.Visibility = modified ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSubtaskBodyLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Border body || body.DataContext is not TaskConfig task)
        {
            return;
        }

        if (body.RenderTransform is not TranslateTransform transform)
        {
            transform = new TranslateTransform();
            body.RenderTransform = transform;
        }

        transform.Y = 0;
        body.Opacity = 1;
        body.Visibility = task.IsSubtaskExpanded ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnToggleSubtaskList(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TaskConfig task } button || !task.HasSubtasks)
        {
            return;
        }

        task.IsSubtaskExpanded = !task.IsSubtaskExpanded;
        if (ReferenceEquals(_expanderTask, task))
        {
            _expanderMemory[task] = CaptureExpanderState(task);
        }
        else if (_expanderMemory.TryGetValue(task, out var state))
        {
            _expanderMemory[task] = state with { Subtask = task.IsSubtaskExpanded };
        }

        var container = TaskList.ContainerFromItem(task) as FrameworkElement;
        var body = container is null
            ? null
            : FindDescendants<Border>(container).FirstOrDefault(element =>
                element.Tag is string tag && tag == "SubtaskBody");
        if (body is not null)
        {
            AnimateSubtaskBody(body, task.IsSubtaskExpanded);
        }
    }

    private void AnimateSubtaskBody(Border body, bool expanded)
    {
        _subtaskBodyStoryboard?.Stop();

        if (body.RenderTransform is not TranslateTransform transform)
        {
            transform = new TranslateTransform();
            body.RenderTransform = transform;
        }

        if (!_uiSettings.AnimationsEnabled)
        {
            transform.Y = 0;
            body.Opacity = expanded ? 1 : 0;
            body.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        body.Visibility = Visibility.Visible;
        body.Opacity = expanded ? 0 : 1;
        transform.Y = expanded ? -6 : 0;

        var storyboard = new Storyboard();
        var opacity = new DoubleAnimation
        {
            To = expanded ? 1 : 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(opacity, body);
        Storyboard.SetTargetProperty(opacity, "Opacity");

        var slide = new DoubleAnimation
        {
            To = expanded ? 0 : -6,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "Y");

        storyboard.Children.Add(opacity);
        storyboard.Children.Add(slide);
        if (!expanded)
        {
            storyboard.Completed += (_, _) =>
            {
                if (body.DataContext is TaskConfig { IsSubtaskExpanded: false })
                {
                    body.Visibility = Visibility.Collapsed;
                }
            };
        }

        _subtaskBodyStoryboard = storyboard;
        storyboard.Begin();
    }

    private void OnDetailExpanderChanged(object sender, object e)
    {
        if (_syncingExpander || _expanderTask is not { } task)
        {
            return;
        }

        _expanderMemory[task] = CaptureExpanderState(task);
    }

    private DetailExpandState CaptureExpanderState(TaskConfig task) => new(
        BasicSection.IsExpanded,
        JudgeSection.IsExpanded,
        AdvancedRoot.IsExpanded,
        task.IsSubtaskExpanded);

    private void ApplyExpanderMemory(TaskConfig task)
    {
        if (_expanderTask is { } previous && !ReferenceEquals(previous, task))
        {
            _expanderMemory[previous] = CaptureExpanderState(previous);
        }

        _expanderTask = task;
        _syncingExpander = true;
        try
        {
            if (_expanderMemory.TryGetValue(task, out var state))
            {
                BasicSection.IsExpanded = state.Basic;
                JudgeSection.IsExpanded = state.Judge;
                AdvancedRoot.IsExpanded = state.Advanced;
                task.IsSubtaskExpanded = state.Subtask;
            }
            else
            {
                // 新任务默认：基础/完成判断/子任务展开，高级折叠。
                BasicSection.IsExpanded = true;
                JudgeSection.IsExpanded = true;
                AdvancedRoot.IsExpanded = false;
                task.IsSubtaskExpanded = true;
            }
        }
        finally
        {
            _syncingExpander = false;
        }
    }

    private void PruneExpanderMemory()
    {
        foreach (var task in _expanderMemory.Keys.Where(task => !LegacyTasks.Tasks.Contains(task)).ToArray())
        {
            _expanderMemory.Remove(task);
        }

        if (_expanderTask is not null && !LegacyTasks.Tasks.Contains(_expanderTask))
        {
            _expanderTask = null;
        }
    }

    private void SyncForm()
    {
        if (_settingsTask is { } editing && !IsSettingsTarget(editing))
        {
            // 配置重载可能替换整个任务集合。原编辑会话不能重新绑定到同名的新任务上。
            ClearSubtaskEditState();
            ResetSettingsLayout();
        }
        _syncing = true;
        try
        {
            var task = EditorTask;
            FormHost.DataContext = task;
            LegacyTaskNotice.IsOpen = task is not null && TaskCompatibilityGuard.IsLegacyMasTask(task);
            RefreshScriptSummary(task);

            var hasSelection = task is not null;
            FormHost.Visibility = hasSelection && _editingSubtaskDraft is null ? Visibility.Visible : Visibility.Collapsed;
            EmptyState.Visibility = hasSelection || _editingSubtaskDraft is not null ? Visibility.Collapsed : Visibility.Visible;
            OwnerBar.Visibility = hasSelection && _editingSubtaskDraft is null ? Visibility.Visible : Visibility.Collapsed;

            // 子任务菜单：没有选中父任务（或收尾任务/执行中）时禁用。
            AddSubtaskMenuItem.IsEnabled = task is { IsFinishTask: false } && !VM.IsRunning;
            ToolTipService.SetToolTip(
                AddSubtaskMenuItem,
                AddSubtaskMenuItem.IsEnabled ? "添加到当前选中父任务下" : "请先选择父任务");

            if (task is null)
            {
                DetailTitle.Text = "快捷设置";
                if (LegacyTasks.ScopeTasks.Count == 0)
                {
                    EmptyTitle.Text = "此通道还没有任务";
                    EmptyHint.Text = "添加一个任务开始编排";
                    EmptyAction.Visibility = Visibility.Visible;
                }
                else
                {
                    EmptyTitle.Text = "选择一个任务以查看配置";
                    EmptyHint.Text = "在任务队列中点击任一行";
                    EmptyAction.Visibility = Visibility.Collapsed;
                }
                return;
            }

            TimeoutBox.Value = task.TimeoutMinutes;
            ConfirmEnterBox.Value = task.ConfirmEnterDelaySeconds;
            SelectByKey(TimeoutActionBox, task.TimeoutAction);
            SyncWaitMode(task);
            SelectByTag(ExternalLogViewBox, ExternalLogViews.Normalize(task.ExternalLogView));
            SelectByTag(ExternalLogEncodingBox, ExternalLogEncodings.Normalize(task.ExternalLogEncoding));
            ApplyExpanderMemory(task);
            UpdateTimeoutHint(task.TimeoutAction);
            UpdatePathValidation(task, focusOnMissing: _settingsGroup == "script" && !TaskCompatibilityGuard.IsLegacyMasTask(task) && task.ScriptProjectId is null);
            UpdateAdvancedModified(task);

            SyncTaskKindChrome(task);

            // 换任务或首次进入时刷新启动参数候选：候选依赖脚本路径，路径没变则走缓存（不重复读盘）。
            // 非脚本任务没有路径，直接跳过（否则每次切类型都白读一遍盘）。
            if (task.IsScriptTask && !TaskCompatibilityGuard.IsLegacyMasTask(task))
            {
                ReloadArgsForCurrentTask(autoFillPrimary: false);
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>
    /// 按任务类型刷详情面板：类型单选 / 只读标识 / 三个分区 / 等待区 / 收尾区。
    ///
    /// <para>一律用 <c>Visibility</c> 切换，**不用 <c>x:Load</c>** —— 本项目在
    /// 「x:Load 卸载控件 × Toggled 改绑定属性」交叉处崩过（见左栏开关那段注释），
    /// 控件始终留在树上就没有那条路径。</para>
    /// </summary>
    private void SyncTaskKindChrome(TaskConfig task)
    {
        var isFinish = task.IsFinishTask;
        var isWait = task.IsWaitTask;

        // 收尾任务显示只读标识；普通任务不再有类型单选。
        TaskKindReadOnly.Visibility = isFinish ? Visibility.Visible : Visibility.Collapsed;

        WaitSection.Visibility = isWait ? Visibility.Visible : Visibility.Collapsed;
        FinishSection.Visibility = isFinish ? Visibility.Visible : Visibility.Collapsed;

        SyncSettingsSections(task);

        if (isWait)
        {
            WaitSecondsBox.Value = Math.Clamp(task.WaitSeconds, 0, 3600);
            SelectByKey(WaitTimingBox, task.WaitTiming);
        }

        if (isFinish)
        {
            SelectByKey(PostTaskActionBox, task.PostTaskAction);
        }
    }

    private void OnWaitSecondsChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncing || !_isPageLoaded || EditorTask is not TaskConfig task || double.IsNaN(args.NewValue))
        {
            return;
        }

        task.WaitSeconds = (int)Math.Clamp(args.NewValue, 0, 3600);
    }

    private void OnWaitTimingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing
            || !_isPageLoaded
            || EditorTask is not TaskConfig task
            || WaitTimingBox.SelectedValue is not string key
            || string.Equals(task.WaitTiming, key, StringComparison.Ordinal))
        {
            return;
        }

        task.WaitTiming = key;
    }

    private void OnPostTaskActionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing
            || !_isPageLoaded
            || EditorTask is not TaskConfig task
            || PostTaskActionBox.SelectedValue is not string key
            || string.Equals(task.PostTaskAction, key, StringComparison.Ordinal))
        {
            return;
        }

        task.PostTaskAction = key;
    }

    private static void SelectByTag(ComboBox? box, string tag)
    {
        if (box is null)
        {
            return;
        }

        for (var i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem { Tag: string itemTag } &&
                string.Equals(itemTag, tag, StringComparison.Ordinal))
            {
                box.SelectedIndex = i;
                return;
            }
        }

        if (box.Items.Count > 0)
        {
            box.SelectedIndex = 0;
        }
    }

    private static string? SelectedTag(SelectionChangedEventArgs e) =>
        e.AddedItems.Count > 0 && e.AddedItems[0] is ComboBoxItem { Tag: string tag } ? tag : null;

    private static void SelectByKey(ComboBox box, string key)
    {
        if (box.ItemsSource is not IEnumerable<KeyValuePair<string, string>> items)
        {
            return;
        }

        var index = 0;
        foreach (var item in items)
        {
            if (item.Key == key)
            {
                box.SelectedIndex = index;
                return;
            }

            index++;
        }

        box.SelectedIndex = 0;
    }

    private static string? SelectedKey(ComboBox box, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is KeyValuePair<string, string> pair)
        {
            return pair.Key;
        }

        return null;
    }

    private void OnTimeoutChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncing || !_isPageLoaded || EditorTask is null)
        {
            return;
        }

        EditorTask.TimeoutMinutes = (int)Math.Round(double.IsNaN(args.NewValue) ? 0 : args.NewValue);
        UpdateTimeoutHint(EditorTask.TimeoutAction);
    }

    private void OnConfirmEnterChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncing || !_isPageLoaded || EditorTask is null)
        {
            return;
        }

        EditorTask.ConfirmEnterDelaySeconds = (int)Math.Round(double.IsNaN(args.NewValue) ? 0 : args.NewValue);
    }

    private void OnTimeoutActionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !_isPageLoaded || EditorTask is null)
        {
            return;
        }

        var key = SelectedKey((ComboBox)sender, e);
        if (key is not null)
        {
            EditorTask.TimeoutAction = key;
            UpdateTimeoutHint(key);
        }
    }

    private void OnWaitModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !_isPageLoaded || EditorTask is null)
        {
            return;
        }

        var key = SelectedKey((ComboBox)sender, e);
        if (key is not null)
        {
            EditorTask.WaitMode = key;
            SyncWaitMode(EditorTask);
        }
    }

    private void SyncWaitMode(TaskConfig task)
    {
        var wasSyncing = _syncing;
        _syncing = true;
        try
        {
            SelectByKey(WaitModeBox, task.WaitMode);
            WaitKeywordBox.Visibility = task.UsesOkWindowMonitor ? Visibility.Collapsed : Visibility.Visible;
            OkWindowHint.Visibility = task.UsesOkWindowMonitor ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _syncing = wasSyncing;
        }
    }

    // ---------------- 启动命令 / 参数：可写可下拉（AutoSuggestBox） ----------------
    //
    // ⚠️ 这块**曾经**用 `ComboBox IsEditable="True"`，实测"字能打上、一离开就变回空"：
    //    可编辑 ComboBox 的 Text 不随输入实时提交（只在回车/选项变化时更新），
    //    所以"内部 TextBox 的 TextChanged + 失焦保存"两条补救路径都必须成立才不丢字；
    //    再加上整体替换 ItemsSource 会清空 Text，回填又只能手写 —— 三个坑叠在一起。
    //    换成 AutoSuggestBox 后 Text 是普通 DP、双向绑到 Args，输入即落库，
    //    换脚本时由绑定负责恢复，不再需要任何"回填"代码。**不要再换回 ComboBox。**

    /// <summary>当前脚本可选的启动参数（换脚本时整体替换 —— 候选集本来就随脚本变）。</summary>
    private List<LaunchChoice> _argsChoices = new();
    private int _argsPresetRevision;

    /// <summary>识别依据（「已识别：M9A（依据 interface.json）」），没识别到就是兜底文案。</summary>
    private string _argsBasis = string.Empty;

    /// <summary>项目自己要求"手写补充"的说明（多实例、配置名之类）。</summary>
    private string _argsManualHint = string.Empty;

    /// <summary>
    /// 本次识别出的日志推荐值（勾了「同时套用推荐设置」或点「套用推荐值」才写进任务）。
    /// 为 null 表示没识别到 / 该项目没收录，此时不碰日志字段。
    /// </summary>
    private LaunchLogPlan? _argsLogPlan;

    /// <summary>
    /// 防重入：程序自己套用推荐值时，别把控件的变化当成"用户改了"。
    ///
    /// <para>与 <see cref="_suppressArgsEvents"/> 同类，但用途相反：那一个是防"用户操作被程序误判"，
    /// 这一个是防"程序写值被当成用户手改" —— 一旦误判，<c>ExternalLogTouched</c> 会被置位，
    /// 之后预设永远不再更新，用户会以为功能坏了。</para>
    /// </summary>
    private bool _suppressExternalLogEvents;

    /// <summary>防重入：程序自己换候选时不要把相关事件当成用户操作。</summary>
    private bool _suppressArgsEvents;

    /// <summary>箭头按钮弹出的候选列表（每次点都重建，用完即弃）。</summary>
    private Flyout? _argsFlyout;

    private void OnArgsBoxLoaded(object sender, RoutedEventArgs e) =>
        ReloadArgsForCurrentTask(autoFillPrimary: false);

    /// <summary>
    /// 用户输入。Args 已经由 <c>Text="{Binding Args, Mode=TwoWay}"</c> 落库，
    /// 这里只负责刷新说明行（命中 / 未命中的提示）。
    /// </summary>
    private void OnArgsTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressArgsEvents)
        {
            return;
        }

        RefreshArgsHint();
    }

    /// <summary>
    /// 箭头按钮：把该脚本已知的启动参数列出来。
    ///
    /// 为什么自己 Show 一个 Flyout，而不是用 ComboBox / AutoSuggestBox 自带的下拉：
    /// 那两个控件的候选列表开合由它们内部决定（AutoSuggestBox 在文本为空时会主动关掉列表，
    /// 点箭头也弹不出来）；这里只有几项，开合完全该由我们说了算。
    /// </summary>
    private void OnScriptAdaptationLibraryChanged(string correlation)
    {
        var generation = _loadGeneration;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsCurrentPage(generation)) return;
            try { RefreshScriptAdaptationLibrary(); }
            catch (Exception error) { FailureLog.Write("task-edit.refresh-adaptation-library", error, correlation); }
        })) FailureLog.Write("task-edit.enqueue-adaptation-library", correlation: correlation, level: FailureLog.Level.Warning);
    }

    private void RefreshScriptAdaptationLibrary()
    {
        if (!_isPageLoaded || _argsFlyout is not null || _argsPresetRevision == LaunchPresetStore.Library.Rev) return;
        ReloadArgsForCurrentTask(autoFillPrimary: false);
        RefreshScriptSummary(EditorTask);
    }

    private void OnArgsDropClick(object sender, RoutedEventArgs e)
    {
        RefreshScriptAdaptationLibrary();
        var task = EditorTask;
        if (task is null)
        {
            return;
        }

        if (_argsChoices.Count == 0)
        {
            // 没有候选也要给个交代，不能点了没反应
            var empty = new Flyout
            {
                Content = new TextBlock
                {
                    Text = _argsBasis.Length > 0 ? _argsBasis : "这个脚本没有可选的启动参数，直接手写即可。",
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 320,
                },
            };
            empty.ShowAt(ArgsDropButton);
            return;
        }

        var panel = new StackPanel { Spacing = 2, MinWidth = 340 };
        foreach (var choice in _argsChoices)
        {
            var line = new StackPanel { Spacing = 1 };
            line.Children.Add(new TextBlock
            {
                Text = choice.Args.Length > 0 ? choice.Args : "（不带参数）",
                FontFamily = new FontFamily("Consolas"),
            });
            line.Children.Add(new TextBlock
            {
                Text = choice.Detail,
                FontSize = 11,
                Opacity = 0.65,
                TextWrapping = TextWrapping.Wrap,
            });

            var item = new Button
            {
                Tag = choice,
                Content = line,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 6, 10, 6),
            };
            item.Click += OnArgsChoiceClick;
            panel.Children.Add(item);
        }

        _argsFlyout = new Flyout
        {
            Content = new ScrollViewer { Content = panel, MaxHeight = 420 },
        };
        _argsFlyout.Closed += (_, _) =>
        {
            _argsFlyout = null;
            RefreshScriptAdaptationLibrary();
        };
        _argsFlyout.ShowAt(ArgsDropButton);
    }

    private void OnArgsChoiceClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LaunchChoice choice })
        {
            return;
        }

        ApplyChoice(choice);
        _argsFlyout?.Hide();
        _argsFlyout = null;
    }

    private void OnApplyRecommendedChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressArgsEvents || ApplyRecommendedCheck.IsChecked != true)
        {
            // 取消勾选不回滚：用户可能刚手调过完成判断，自动还原会把他的手改冲掉。
            return;
        }

        var task = EditorTask;
        var match = task is null ? null : LaunchPresetResolver.Match(_argsChoices, task.Args);
        if (match is not null)
        {
            ApplyChoice(match);
        }
    }

    /// <summary>把一条候选写进任务；界面上的 Text 会跟着 Args 由绑定更新。</summary>
    private void ApplyChoice(LaunchChoice choice)
    {
        var task = EditorTask;
        if (task is null)
        {
            return;
        }

        LaunchPresetResolver.Apply(
            choice, task, ApplyRecommendedCheck.IsChecked == true, _argsLogPlan, _argsPresetRevision);

        SyncWaitMode(task);
        RefreshArgsHint();
        RefreshProfileHints();
    }

    /// <summary>
    /// 重新识别 + 换候选。
    /// ⚠️ 这里**不碰 Text** —— 双向绑定负责在换任务时把 Args 显示出来；
    /// 只有"Args 为空"时才主动预填一条主推项（Apply 写 Args，绑定自然跟着变）。
    /// </summary>
    private void ReloadArgsForCurrentTask(bool autoFillPrimary)
    {
        var task = EditorTask;
        var saved = _suppressArgsEvents;
        _suppressArgsEvents = true;
        try
        {
            var library = LaunchPresetStore.Library;
            _argsPresetRevision = library.Rev;
            _argsChoices = new List<LaunchChoice>();
            _argsBasis = string.Empty;
            _argsManualHint = string.Empty;
            _argsLogPlan = null;

            var path = (task?.ScriptPath ?? string.Empty).Trim();
            var project = FindScriptProject(task, library);
            ArgsBox.IsEnabled = task is not null && (path.Length > 0 || project is not null);
            ApplyRecommendedCheck.IsEnabled = task is not null;
            // 没有候选时把箭头也停掉 —— 按钮点了没反应比灰着更让人困惑
            ArgsDropButton.IsEnabled = ArgsBox.IsEnabled;

            if (task is not null && (path.Length > 0 || project is not null))
            {
                var (resolution, profile) = project is not null
                    ? (LaunchPresetResolver.ForProject(library, project, path),
                        ScriptRunsOnRemoteHost(task) ? new LauncherProfile() : LaunchPresetStore.BuildProfile(path, library))
                    : LaunchPresetStore.Resolve(path, library);
                _argsChoices = LaunchPresetResolver.BuildChoices(resolution, profile, out var manualHint);
                _argsBasis = resolution.Basis;
                _argsManualHint = manualHint;
                _argsLogPlan = LaunchPresetResolver.ResolveLog(
                    library, resolution, profile, path, useKnownLogLocation: project is not null);
                ArgsDropButton.IsEnabled = _argsChoices.Count > 0;

                // 只在参数为空时才预填主推项：绝不因为换了脚本就重写用户已经填好的参数。
                if (autoFillPrimary && string.IsNullOrWhiteSpace(task.Args))
                {
                    var primary = LaunchPresetResolver.Primary(project is null ? _argsChoices :
                        _argsChoices.Where(choice => choice.Verified).ToList());
                    if (primary is not null)
                    {
                        LaunchPresetResolver.Apply(primary, task, ApplyRecommendedCheck.IsChecked == true,
                            _argsLogPlan, _argsPresetRevision);
                        SyncWaitMode(task);
                    }
                }
            }
        }
        finally
        {
            _suppressArgsEvents = saved;
        }

        RefreshArgsHint();
        RefreshProfileHints();
    }

    // ---------------------------------------------------------------- 外部日志推荐值

    /// <summary>
    /// 把推荐值写进任务的日志五项。
    ///
    /// <para>为什么写之前先清 <c>ExternalLogTouched</c>：点这个按钮的语义就是"回到推荐值"，
    /// 若保留"已自定义"标记，下一次重算又不会更新，用户会以为按钮没生效。</para>
    ///
    /// <para>无日志项目 / 目录没探测到：一个字段都不写，只刷状态行说明原因 ——
    /// 写一个不存在的路径会静默采集不到，比不启用更难查。</para>
    /// </summary>
    private void ApplyLogPlan()
    {
        var task = EditorTask;
        if (task is null || _argsLogPlan is null || !_argsLogPlan.Enabled || !_argsLogPlan.HasDirectory)
        {
            RefreshProfileHints();
            return;
        }

        var saved = _suppressExternalLogEvents;
        _suppressExternalLogEvents = true;
        try
        {
            task.ExternalLogTouched = false;
            task.ExternalLogEnabled = true;
            task.ExternalLogPath = _argsLogPlan.Directory;
            task.ExternalLogPattern = _argsLogPlan.Pattern;
            task.ExternalLogEncoding = _argsLogPlan.Encoding;
            task.ExternalLogFollowTail = _argsLogPlan.FollowTail;
            task.ExternalLogRecursive = _argsLogPlan.Recursive;
            if (_argsLogPlan.Keywords.Count > 0)
            {
                task.ExternalLogKeywords = new List<string>(_argsLogPlan.Keywords);
            }

            task.ExternalLogPresetId = _argsLogPlan.PresetId;
            task.ExternalLogRev = _argsPresetRevision;
            _syncing = true;
            try
            {
                SelectByTag(ExternalLogEncodingBox, ExternalLogEncodings.Normalize(task.ExternalLogEncoding));
            }
            finally
            {
                _syncing = false;
            }
        }
        finally
        {
            _suppressExternalLogEvents = saved;
        }

        RefreshProfileHints();
    }

    private void OnApplyLogPresetClick(object sender, RoutedEventArgs e) => ApplyLogPlan();

    private void OnRestoreLogPresetClick(object sender, RoutedEventArgs e) => ApplyLogPlan();

    /// <summary>用户在路径 / 模式 / 关键字上编辑结束，或在「末尾开始跟踪」上动过。</summary>
    private void OnExternalLogFieldEdited(object sender, RoutedEventArgs e) => MarkExternalLogTouched();

    private void OnExternalLogViewChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !_isPageLoaded || EditorTask is not { } task)
        {
            return;
        }

        var tag = SelectedTag(e);
        if (!string.IsNullOrEmpty(tag))
        {
            task.ExternalLogView = tag;
        }
    }

    private void OnExternalLogEncodingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !_isPageLoaded || EditorTask is not { } task)
        {
            return;
        }

        var tag = SelectedTag(e);
        if (!string.IsNullOrEmpty(tag))
        {
            task.ExternalLogEncoding = tag;
            MarkExternalLogTouched();
        }
    }

    /// <summary>
    /// 标记「已自定义」——**只在值真的与推荐值不同时才标**。
    ///
    /// <para>为什么不无条件标：焦点进出输入框也会触发 LostFocus。
    /// 若照单全收，用户只是点进去看了一眼，<c>ExternalLogTouched</c> 就被置位，
    /// 之后换脚本再也不更新推荐值，而界面上还会显示"已自定义" —— 看起来像功能坏了。</para>
    /// </summary>
    private void MarkExternalLogTouched()
    {
        if (_suppressExternalLogEvents)
        {
            return;
        }

        var task = EditorTask;
        if (task is null || task.ExternalLogTouched)
        {
            return;
        }

        if (_argsLogPlan is not null && SameAsPlan(task, _argsLogPlan))
        {
            return;
        }

        task.ExternalLogTouched = true;
        RefreshProfileHints();
    }

    private static bool SameAsPlan(TaskConfig task, LaunchLogPlan plan) =>
        string.Equals((task.ExternalLogPath ?? string.Empty).Trim(), plan.Directory ?? string.Empty,
            StringComparison.OrdinalIgnoreCase)
        && string.Equals(ExternalLogDefaults.NormalizePattern(task.ExternalLogPattern), plan.Pattern,
            StringComparison.Ordinal)
        && string.Equals(ExternalLogEncodings.Normalize(task.ExternalLogEncoding), plan.Encoding,
            StringComparison.Ordinal)
        && task.ExternalLogFollowTail == plan.FollowTail
        && task.ExternalLogRecursive == plan.Recursive;

    /// <summary>状态行 + 两个按钮的可用性，全部由"识别结果 + 是否已自定义"推导。</summary>
    private void RefreshLogProfileHint()
    {
        var task = EditorTask;
        ApplyLogPresetButton.IsEnabled = false;
        RestoreLogPresetButton.Visibility = Visibility.Collapsed;

        if (task is null)
        {
            LogProfileHint.Text = "选完脚本路径后，这里会显示识别出的项目与推荐日志位置";
            return;
        }

        if (_argsLogPlan is null)
        {
            LogProfileHint.Text = "未收录这个脚本，日志位置请手动填写";
            return;
        }

        if (!_argsLogPlan.Enabled)
        {
            LogProfileHint.Text = $"该项目不落盘日志：{_argsLogPlan.Summary}";
            return;
        }

        var target = _argsLogPlan.HasDirectory
            ? DescribeLogTarget(task, _argsLogPlan)
            : "（未找到推荐目录，需手填）";

        if (_argsLogPlan.HasDirectory)
        {
            ApplyLogPresetButton.IsEnabled = true;
        }

        if (task.ExternalLogTouched)
        {
            LogProfileHint.Text = $"已自定义（推荐值：{target}）";
            RestoreLogPresetButton.Visibility = Visibility.Visible;
            return;
        }

        var name = string.IsNullOrWhiteSpace(_argsLogPlan.PresetName) ? string.Empty : $" · {_argsLogPlan.PresetName}";
        LogProfileHint.Text = $"{_argsLogPlan.Basis}{name}：{target}";
    }

    // ---------------- 进程清理登记 ----------------

    /// <summary>
    /// 焦点进入某个框时的值快照。**只有"值确实变了"才算用户手改** ——
    /// 光点进去又出来（Tab 划过、点一下看看）不该把自动填写锁死，否则用户
    /// 只是浏览一遍，预设就再也不填了，而界面上看不出发生过什么。
    /// </summary>
    private string _cleanupSnapshot = string.Empty;

    /// <summary>五个框（两个关键词 + 三栏）的联合指纹：它们回答的是同一件事 —— 停止时要清谁。</summary>
    private static string CleanupFingerprint(TaskConfig? task)
    {
        if (task is null)
        {
            return string.Empty;
        }

        return string.Join("\u0001",
            task.ProcessKeywordsText,
            task.WindowKeywordsText,
            task.LauncherProcess,
            task.MainProcess,
            task.GameProcess);
    }

    private void OnCleanupFieldGotFocus(object sender, RoutedEventArgs e)
        => _cleanupSnapshot = CleanupFingerprint(EditorTask);

    private void OnCleanupFieldLostFocus(object sender, RoutedEventArgs e)
    {
        var task = EditorTask;
        if (task is null)
        {
            return;
        }

        var current = CleanupFingerprint(task);
        if (string.Equals(current, _cleanupSnapshot, StringComparison.Ordinal))
        {
            return;
        }

        _cleanupSnapshot = current;
        task.CleanupTouched = true;
        RefreshCleanupHint();
    }

    /// <summary>
    /// 「按预设重填」：丢弃手改、回到预设值。
    ///
    /// <para>【为什么必须先清空再 Apply】`Apply` 的清理三栏是"只填空"的 ——
    /// 不清空的话，用户改过的值会让它一个都不写，按钮点了没反应。
    /// 关键词也一起清：它们与三栏共用 <see cref="TaskConfig.CleanupTouched"/>。</para>
    /// </summary>
    private void OnResetCleanupClick(object sender, RoutedEventArgs e)
    {
        var task = EditorTask;
        if (task is null)
        {
            return;
        }

        var match = LaunchPresetResolver.Match(_argsChoices, task.Args);
        var cleanup = match?.Cleanup;
        if (cleanup is null || !cleanup.IsUsable || ApplyRecommendedCheck.IsChecked != true)
        {
            // 没勾「同时套用推荐设置」时不清空：清了就再也填不回来，等于把用户的配置抹掉
            task.CleanupTouched = false;
            RefreshCleanupHint();
            return;
        }

        task.CleanupTouched = false;
        task.LauncherProcess = string.Empty;
        task.MainProcess = string.Empty;
        task.GameProcess = string.Empty;
        task.ProcessKeywords = new List<string>();
        task.WindowKeywords = new List<string>();

        ApplyChoice(match!);
    }

    /// <summary>
    /// 说明行：只如实说来源，不做"填错"判定（这里没有判定能力）。
    /// 「游戏进程为空」单独点出来 —— 那是"停止后游戏还在跑"最常见的原因。
    /// </summary>
    private void RefreshCleanupHint()
    {
        var task = EditorTask;
        CleanupResetButton.Visibility = Visibility.Collapsed;

        if (task is null)
        {
            CleanupHint.Text = "选完脚本后，这里会显示该项目建议登记的清理进程";
            return;
        }

        var hasGame = task.GameProcess.Trim().Length > 0;
        var gameTail = hasGame ? string.Empty : "；游戏进程为空，停止时不会清理游戏本体";

        if (task.CleanupTouched)
        {
            var cleanupOfTouched = CurrentCleanup();
            CleanupResetButton.Visibility =
                cleanupOfTouched is { IsUsable: true } && ApplyRecommendedCheck.IsChecked == true
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            CleanupHint.Text = $"已手动登记，不再随启动方式变化{gameTail}";
            return;
        }

        var cleanup = CurrentCleanup();
        if (cleanup is null || !cleanup.IsUsable)
        {
            // 没有预设建议时别再让用户自己想办法：直接告诉他"跑一次 + 点采集"。
            // 55 个项目里 46 个属于这种情况（本机没装那些游戏，无法预置名字）。
            var candidateCount = VM.CandidateProcessesFor(task.DisplayName).Count;
            CleanupHint.Text = candidateCount > 0
                ? $"上次运行记到 {candidateCount} 个新进程，可点「从上次运行填入」挑出游戏本体{gameTail}"
                : $"这个脚本没有清理登记建议：先跑一次任务，再用「从上次运行填入」采集游戏进程{gameTail}";
            return;
        }

        var basis = string.IsNullOrWhiteSpace(cleanup.Summary) ? cleanup.Source : cleanup.Summary;
        CleanupHint.Text = $"已按预设登记：{basis}{gameTail}";
    }

    /// <summary>
    /// 已知模拟器进程名。候选里出现时单独标注、默认不勾 ——
    /// 它们是多开共用的，按名清等于把所有实例一起关掉。
    /// </summary>
    private static readonly string[] SimulatorProcessNames =
    {
        "MuMuNxDevice", "MuMuPlayer", "HD-Player", "LdVBoxHeadless",
        "NemuPlayer", "MEmuHeadless", "BlueStacks", "dnplayer", "NoxVMHandle",
    };

    /// <summary>
    /// 「从上次运行填入」：把上次任务运行期间**新出现**的进程列出来，勾一下写进「游戏进程」。
    ///
    /// <para>【为什么是"勾选"而不是自动写】这一栏会被 <c>TerminateProcessKeyword</c> 按名全局匹配，
    /// 填错等于杀别人的程序。采集只能回答"它确实在这段时间冒出来了"，回答不了"它就是游戏"——
    /// 最后这一步必须由人确认。</para>
    /// </summary>
    private void OnFillCleanupFromRunClick(object sender, RoutedEventArgs e)
    {
        var task = EditorTask;
        if (task is null)
        {
            return;
        }

        var candidates = VM.CandidateProcessesFor(task.DisplayName);
        if (candidates.Count == 0)
        {
            CleanupHint.Text = "上次运行没有记录到新进程：本地任务要先跑一次；"
                + "远程通道还需要代理升级到带采集回传的版本并重新连上。";
            return;
        }

        var panel = new StackPanel { Spacing = 8, MinWidth = 300 };
        panel.Children.Add(new TextBlock
        {
            Text = "上次运行期间新出现的进程，勾选后写入「游戏进程」：",
            TextWrapping = TextWrapping.Wrap,
        });

        foreach (var candidate in candidates)
        {
            var bare = ProcessHelper.BareImageName(candidate.Name);
            var isSimulator = SimulatorProcessNames.Any(
                n => string.Equals(n, bare, StringComparison.OrdinalIgnoreCase));

            panel.Children.Add(new CheckBox
            {
                Content = isSimulator
                    ? $"{candidate.Name}（模拟器：会连带关掉里面的其他游戏）"
                    : candidate.Name,
                IsChecked = !isSimulator,
                Tag = candidate.Name,
            });
        }

        var apply = new Button
        {
            Content = "写入游戏进程",
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        panel.Children.Add(apply);

        var flyout = new Flyout { Content = panel };
        apply.Click += (_, _) =>
        {
            var picked = new List<string>();
            foreach (var child in panel.Children)
            {
                if (child is CheckBox { IsChecked: true, Tag: string name })
                {
                    picked.Add(name);
                }
            }

            if (picked.Count > 0)
            {
                task.GameProcess = MergeProcessNames(task.GameProcess, picked);
                // 这是用户主动写入的，与手打等价：置位后预设不再覆盖
                task.CleanupTouched = true;
                RefreshCleanupHint();
            }

            flyout.Hide();
        };

        flyout.ShowAt((FrameworkElement)sender);
    }

    /// <summary>把新名字并进已有的分号串（去重、保持原有顺序）。</summary>
    private static string MergeProcessNames(string existing, List<string> added)
    {
        var parts = new List<string>(KeywordHelper.Normalize(existing));
        foreach (var name in added)
        {
            var text = name.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (!parts.Any(p => string.Equals(p, text, StringComparison.OrdinalIgnoreCase)))
            {
                parts.Add(text);
            }
        }

        return KeywordHelper.ToText(parts);
    }

    /// <summary>当前参数命中的那条预设所带的清理建议（手打参数时可能没有）。</summary>
    private LaunchCleanup? CurrentCleanup()
    {
        var task = EditorTask;
        if (task is null)
        {
            return null;
        }

        return LaunchPresetResolver.Match(_argsChoices, task.Args)?.Cleanup;
    }

    /// <summary>两个说明行一起刷（调用方原先只刷日志那行）。</summary>
    private void RefreshProfileHints()
    {
        RefreshCleanupHint();
        RefreshLogProfileHint();
    }

    /// <summary>
    /// 「目录 + 模式」的显示形态：能相对脚本目录就相对（<c>logs · 模式 log-YYYYMMDD.log</c>），
    /// 否则退回绝对路径。整条 <c>C:\Program Files\...</c> 会把这行挤爆。
    /// </summary>
    private static string DescribeLogTarget(TaskConfig task, LaunchLogPlan plan)
    {
        var directory = plan.Directory;
        try
        {
            var scriptPath = (task.ScriptPath ?? string.Empty).Trim();
            var exeDirectory = OneDragonInstallation.GetSourceRoot(scriptPath) ?? Path.GetDirectoryName(scriptPath);
            if (!string.IsNullOrEmpty(exeDirectory)
                && directory.StartsWith(exeDirectory, StringComparison.OrdinalIgnoreCase))
            {
                directory = directory.Substring(exeDirectory.Length).TrimStart('\\', '/');
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("task-edit.log-target-preview", error, level: FailureLog.Level.Warning);
        }

        return directory.Length == 0 ? plan.Pattern : $"{directory} · 模式 {plan.Pattern}";
    }

    /// <summary>
    /// 说明行 + 完整命令行。
    /// 命中判定**以 Args 的文本反查为准**（不用选中项：手写时压根没有选中项）。
    /// </summary>
    private void RefreshArgsHint()
    {
        var task = EditorTask;
        if (task is null)
        {
            ArgsHintText.Text = string.Empty;
            ArgsCommandText.Text = string.Empty;
            return;
        }

        var text = (task.Args ?? string.Empty).Trim();
        var match = LaunchPresetResolver.Match(_argsChoices, text);
        var parts = new List<string>();

        // ⚠️ 先判命中、后判空：有项目的主推方式就是"不带参数启动"（MaaEnd 依赖自己的设置项），
        //    这种情况空参数**也是**一条命中的预设，不能落到通用的"可留空"提示上，
        //    否则用户选完看不到那条方式的前置条件。
        if (match is not null)
        {
            if (match.Summary.Length > 0)
            {
                parts.Add(match.Summary);
            }

            if (match.Precondition.Length > 0)
            {
                parts.Add(match.Precondition);
            }

            if (match.Volatile)
            {
                parts.Add("参数里的序号随上游版本变化，建议先按界面任务顺序核对。");
            }

            if (!match.Verified)
            {
                parts.Add("该参数未在项目文档中确认。");
            }
        }
        else if (text == LaunchPresetResolver.LegacyMarch7thMainArgs
            && _argsChoices.Any(choice => choice.Key == "m7a:main" && choice.Args == LaunchPresetResolver.March7thMainExitArgs))
        {
            parts.Add("None 会保留游戏。要在完成后退出游戏，请重新选择「完整运行」。Shutdown 会关机。");
        }
        else if (text.Length == 0)
        {
            parts.Add("可留空：留空表示不带任何参数启动。");
        }
        else
        {
            parts.Add("未收录的参数，请确认拼写。");
            var nearest = LaunchPresetResolver.Nearest(_argsChoices, text);
            if (nearest is not null)
            {
                parts.Add($"最接近的已知参数：{nearest.Args}");
            }

            if (text.Contains('{'))
            {
                parts.Add("含 {…} 占位符，运行时会被原样传给程序，记得换成实际名字。");
            }
        }

        if (text.Length > 0 && !task.UseArgs)
        {
            parts.Add("注意：「启用命令 / 参数」是关闭状态，这些参数不会生效。");
        }

        // 候选为空时把「识别依据」补上 —— 那是用户唯一的线索来源。
        if (_argsChoices.Count == 0 && _argsBasis.Length > 0)
        {
            parts.Add(_argsBasis);
        }

        if (_argsManualHint.Length > 0)
        {
            parts.Add(_argsManualHint);
        }

        ArgsHintText.Text = string.Join(" ", parts);
        ArgsHintText.Foreground = text.Length > 0 && match is null
            ? ThemeBrush("SystemFillColorCautionBrush") ?? ArgsHintText.Foreground
            : ThemeBrush("TextFillColorSecondaryBrush") ?? ArgsHintText.Foreground;

        RefreshArgsCommand(task, text);
    }

    private void RefreshArgsCommand(TaskConfig task, string text)
    {
        var path = (task.ScriptPath ?? string.Empty).Trim();
        if (path.Length == 0 || !task.UseArgs)
        {
            ArgsCommandText.Text = task.UseArgs ? string.Empty : "（命令 / 参数未启用，只启动脚本本身）";
            return;
        }

        try
        {
            var (fileName, arguments) = CommandLine.BuildTaskCommand(path, task.UseArgs, text);
            var exe = Path.GetFileName(fileName);
            ArgsCommandText.Text = arguments.Length > 0
                ? $"完整命令：\"{exe}\" {arguments}"
                : $"完整命令：\"{exe}\"（无参数）";
        }
        catch (Exception error)
        {
            FailureLog.Write("task-edit.command-preview", error, level: FailureLog.Level.Warning);
            ArgsCommandText.Text = string.Empty;
        }
    }

    private static Brush? ThemeBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) ? value as Brush : null;

    private async void OnBrowseScript(object sender, RoutedEventArgs e)
    {
        if (EditorTask is not { } task)
        {
            return;
        }

        var generation = _loadGeneration;
        if (LibraryOwner is null && !CommitPendingFormEdits()) return;
        var intent = LibraryOwner is null ? LegacyTasks.CaptureDraftIntent(task) : null;
        var path = await DialogHelper.PickOpenFileAsync(
            ("脚本文件", ".exe"),
            ("脚本文件", ".bat"),
            ("脚本文件", ".cmd"),
            ("脚本文件", ".py"),
            ("所有文件", "."));
        if (App.MainWindow is not { } window || !await DialogHelper.ToUiThreadAsync(window)) return;

        // 选文件期间用户可能切走、删掉或新建了任务：认准同一个对象再写，
        // 否则脚本路径与自动生成的任务名会落到相邻那一条上。
        if (string.IsNullOrEmpty(path) || !IsCurrentPage(generation) || !ReferenceEquals(EditorTask, task) ||
            (intent is not null && !LegacyTasks.IsDraftIntentCurrent(task, intent)))
        {
            return;
        }

        task.ScriptPath = path;

        if (string.IsNullOrWhiteSpace(task.Name) || task.Name.StartsWith("新任务", StringComparison.Ordinal))
        {
            task.Name = Path.GetFileNameWithoutExtension(path);
        }

        // 选了新脚本 = 候选集可能整个换掉：重新识别、换 ItemsSource、回填文本，
        // 并在参数为空时预填主推项（"选完脚本就能跑"）。
        ReloadArgsForCurrentTask(autoFillPrimary: true);
        if (LibraryOwner is null) CommitLegacyDrafts();
    }

    /// <summary>
    /// 端到端界面自检：在真实 WinUI 可视树中编辑表单（含未失焦 TextBox / NumberBox / ComboBox / 子任务开关）
    /// + 同一拍连拨多条任务开关（复现并验证 TogglePending 不再转圈锁死），立即跨页导航再返回逐项核验。
    /// </summary>
    private static Task DelayOnUiAsync(int milliseconds)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = App.MainWindow!.DispatcherQueue;
        queue.TryEnqueue(() =>
        {
            var timer = queue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(milliseconds);
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                queue.TryEnqueue(() => tcs.TrySetResult());
            };
            timer.Start();
        });
        return tcs.Task;
    }

    internal static async Task<string> RunPersistenceSelfTestAsync()
    {
        var vm = App.ViewModel;
        var win = App.MainWindow!;

        return await RunOnUiThreadAsync(() =>
        {
            vm.Navigate("tasks");
            return true;
        }).ContinueWith(async _ =>
        {
            await DelayOnUiAsync(350);
            return await RunOnUiThreadAsync(() =>
            {
                if (win.CurrentPage is not TasksPage page1)
                {
                    return "FAIL: current page is not TasksPage";
                }

                var task = vm.SelectedTask;
                if (task is null || !task.IsScriptTask || TaskCompatibilityGuard.IsLegacyMasTask(task))
                {
                    task = vm.AddTaskRelativeToSelection("script");
                }
                if (task is null)
                {
                    return "FAIL: unable to select or create script task";
                }

                vm.SelectedTask = task;
                page1.SyncTaskSelection();
                page1.SyncForm();
                if (page1.LegacyTasks.SelectedTask is not { } row || ReferenceEquals(row, task))
                    return "FAIL: legacy task row must be detached";

                if (page1.TaskTiming.Visibility != Visibility.Visible || page1.BasicSection.Visibility != Visibility.Collapsed)
                    return "FAIL: quick settings did not isolate launch settings";
                page1.OpenScriptSettings(row);
                if (page1.SettingsOverview.Visibility != Visibility.Visible || page1.QueuePane.Visibility != Visibility.Collapsed)
                    return "FAIL: missing script settings overview";
                page1.EnterSettingsGroup("script");
                if (page1.BasicSection.Visibility != Visibility.Visible)
                    return "FAIL: ordinary launch settings not isolated";

                page1.TaskNameBox.Text = "星铁日常验证项";
                page1.ScriptPathBox.Text = @"C:\Games\March7thAssistant\March7th Assistant.exe";
                row.UseArgs = true;
                page1.ArgsBox.Text = "--verify-persist";
                page1.TimeoutBox.Value = 47;
                SelectByKey(page1.WaitModeBox, WaitModes.WindowTitle);
                page1.OnWaitModeChanged(page1.WaitModeBox, new SelectionChangedEventArgs(Array.Empty<object>(), new object[] { new KeyValuePair<string, string>(WaitModes.WindowTitle, "") }));
                page1.EnterSettingsGroup("log");
                if (page1.LogSection.Visibility != Visibility.Visible || page1.BasicSection.Visibility != Visibility.Collapsed)
                    return "FAIL: log group did not replace launch form";
                SelectByTag(page1.ExternalLogViewBox, "node");
                page1.OnExternalLogViewChanged(page1.ExternalLogViewBox, new SelectionChangedEventArgs(Array.Empty<object>(), new object[] { page1.ExternalLogViewBox.Items[1] }));
                SelectByTag(page1.ExternalLogEncodingBox, "gbk");
                page1.OnExternalLogEncodingChanged(page1.ExternalLogEncodingBox, new SelectionChangedEventArgs(Array.Empty<object>(), new object[] { page1.ExternalLogEncodingBox.Items[2] }));

                page1.EnterSettingsGroup("host");
                if (page1.TaskTiming.Visibility != Visibility.Visible || page1.LogSection.Visibility != Visibility.Collapsed)
                    return "FAIL: host timing controls not shared with quick settings";
                // 展开高级面板并聚焦在未提交的 LostFocus 文本框中，模拟用户打完字不点空白处直接点左侧菜单切页！
                page1.AdvancedRoot.IsExpanded = true;
                page1.AdvancedSection.IsExpanded = true;
                page1.UpdateLayout();
                page1.WindowKeywordsBox.Focus(FocusState.Programmatic);
                page1.WindowKeywordsBox.Text = "崩坏：星穹铁道; 绝区零";

                if (!page1.CommitPendingFormEdits()) return "FAIL: host settings commit";
                page1.CloseSettingsView();

                // 添加一条子任务并通过行内开关关闭它（验证 Mode=OneWay 修复后子任务开关落盘）
                var sub = page1.LegacyTasks.AddSubtaskToSelectedParent();
                if (sub is null)
                {
                    return "FAIL: AddSubtaskToSelectedParent returned null";
                }
                page1.EndSubtaskEdit();

                var subDraft = row.Subtasks.Select(s => s.Clone()).ToList();
                subDraft[0].Name = "前置点击自检";
                subDraft[0].DelaySeconds = 15;
                var reorderProbe = new SubtaskConfig { Kind = SubtaskConfig.ScriptKind, Name = "未失焦排序验证" };
                subDraft.Insert(1, reorderProbe);
                if (!page1.LegacyTasks.TrySaveSubtasks(row, subDraft, null, page1.LegacyTasks.CaptureSubtaskEdit(row))) return "FAIL: prepare subtask reorder";
                page1.BeginSubtaskEdit(row, reorderProbe, 1);
                page1.UpdateLayout();
                page1.SubtaskArgsBox.Focus(FocusState.Programmatic);
                page1.SubtaskArgsBox.Text = "--unfocused-subtask";
                page1.MoveEditingSubtask(-1);
                if (task.Subtasks[0].Id != reorderProbe.Id || task.Subtasks[0].Args != "--unfocused-subtask"
                    || page1._editingSubtaskIndex != 0 || vm.SelectedTask != task)
                    return "FAIL: subtask move lost the focused draft or selection";
                page1.UndoLastTaskEdit();
                if (task.Subtasks[1].Id != reorderProbe.Id || task.Subtasks[1].Args != "--unfocused-subtask"
                    || page1._editingSubtaskIndex != 1 || vm.SelectedTask != task)
                    return "FAIL: subtask undo did not retain the committed draft";
                page1.EndSubtaskEdit();
                var withoutProbe = row.Subtasks.ToList();
                withoutProbe.RemoveAt(1);
                if (!page1.LegacyTasks.TrySaveSubtasks(row, withoutProbe, null, page1.LegacyTasks.CaptureSubtaskEdit(row))) return "FAIL: remove subtask reorder probe";

                var subToggle = new ToggleSwitch { DataContext = row.Subtasks[0], IsOn = false };
                page1.OnSubtaskEnabledToggled(subToggle, new RoutedEventArgs());

                // 模拟同一拍连续拨动 2 条父任务开关（并再次拨关），验证绝不跨线程抛 0x8001010E 或锁死在 TogglePending
                var task2 = vm.AddTaskRelativeToSelection("script");
                if (task2 is null)
                {
                    return "FAIL: unable to create second script task for toggle burst test";
                }
                page1.SyncTaskSelection();
                if (page1.LegacyTasks.SelectedTask is not { } row2 || ReferenceEquals(row2, task2))
                    return "FAIL: second legacy task row must be detached";
                row2.Name = "绝区零连拨验证项";
                if (!page1.CommitLegacyDrafts()) return "FAIL: save second detached row";
                vm.SelectedTask = task;
                page1.SyncTaskSelection();
                page1.SyncForm();

                page1.OnTaskEnabledToggled(new ToggleSwitch { DataContext = row, IsOn = false }, new RoutedEventArgs());
                page1.OnTaskEnabledToggled(new ToggleSwitch { DataContext = row2, IsOn = false }, new RoutedEventArgs());
                page1.FlushTaskToggles();
                if (row.TogglePending || row2.TogglePending || task.Enabled || task2.Enabled)
                {
                    return $"FAIL: toggle burst failed pending=({task.TogglePending},{task2.TogglePending}) enabled=({task.Enabled},{task2.Enabled})";
                }
                // 再把主验证项重新打开，确认不会弹回锁死
                page1.OnTaskEnabledToggled(new ToggleSwitch { DataContext = row, IsOn = true }, new RoutedEventArgs());
                page1.FlushTaskToggles();
                if (!task.Enabled || row.TogglePending)
                {
                    return "FAIL: task could not be toggled back on";
                }

                // 强制生成真实 ListView 行容器后，对「已关闭任务 task2」执行上移、下移与拖拽重排（MoveTaskInScopeTo）：
                // 复现并验证容器复用（ProcessBindings 先于 DataContext 更新）绝不会把已关闭任务误改成 Enabled=true！
                page1.UpdateLayout();
                vm.SelectedTask = task2;
                page1.SyncForm();
                page1.MoveSelectedTaskWithUndo(-1);
                page1.UpdateLayout();
                page1.MoveSelectedTaskWithUndo(1);
                page1.UpdateLayout();
                var firstMove = page1.LegacyTasks.Capture(row2);
                page1.RecordTaskMove(firstMove, id => page1.LegacyTasks.ToIndex(firstMove, 0, id));
                page1.UpdateLayout();
                var lastMove = page1.LegacyTasks.Capture(row2);
                page1.RecordTaskMove(lastMove, id => page1.LegacyTasks.ToIndex(lastMove, Math.Max(0, page1.LegacyTasks.ScopeTasks.Count - 2), id));
                page1.UpdateLayout();
                page1.FlushTaskToggles();
                if (task2.Enabled)
                {
                    return "FAIL: disabled task2 turned ON after moving in scope";
                }

                // 切回主验证项并重新写入未失焦的 LostFocus 文本框，覆盖跨页前未失焦自动提交
                vm.SelectedTask = task;
                page1.SyncForm();
                page1.OpenScriptSettings(row, "host");
                page1.AdvancedRoot.IsExpanded = true;
                page1.AdvancedSection.IsExpanded = true;
                page1.UpdateLayout();
                page1.WindowKeywordsBox.Focus(FocusState.Programmatic);
                page1.WindowKeywordsBox.Text = "崩坏：星穹铁道; 绝区零";

                var expectedScopeId = vm.SelectedScope?.Id ?? string.Empty;
                return "STAGE1A_OK|" + expectedScopeId;
            });
        }).Unwrap().ContinueWith(async prevTask =>
        {
            var stage1a = await prevTask;
            if (!stage1a.StartsWith("STAGE1A_OK|", StringComparison.Ordinal))
            {
                return stage1a;
            }
            var expectedScopeId = stage1a["STAGE1A_OK|".Length..];
            // 等一拍真实 UI 布局与异步 ContainerContentChanging 走完，确认队列里没有任何延迟串写
            await DelayOnUiAsync(180);
            return await RunOnUiThreadAsync(() =>
            {
                var movedDisabled = vm.Tasks.FirstOrDefault(t => t.Name == "绝区零连拨验证项");
                if (movedDisabled is null || movedDisabled.Enabled)
                {
                    return $"FAIL: disabled task2 turned ON after async layout tick (exists={movedDisabled is not null}, enabled={movedDisabled?.Enabled})";
                }

                // 不按回车、不失焦，立即跨页导航：tasks -> settings -> channel-mgmt -> tasks
                vm.Navigate("settings");
                vm.Navigate("channel-mgmt");
                vm.Navigate("tasks");
                return "STAGE1_OK|" + expectedScopeId;
            });
        }).Unwrap().ContinueWith(async prevTask =>
        {
            var stage1 = await prevTask;
            if (!stage1.StartsWith("STAGE1_OK|", StringComparison.Ordinal))
            {
                return stage1;
            }
            var expectedScopeId = stage1["STAGE1_OK|".Length..];
            await DelayOnUiAsync(350);
            return await RunOnUiThreadAsync(() =>
            {
                if (win.CurrentPage is not TasksPage page2)
                {
                    return "FAIL: failed to navigate back to TasksPage";
                }

                if (!string.Equals(vm.SelectedScope?.Id ?? string.Empty, expectedScopeId, StringComparison.Ordinal))
                {
                    return $"FAIL: scope reverted ({vm.SelectedScope?.Id} != {expectedScopeId})";
                }
                if (vm.SelectedTask?.Name != "星铁日常验证项")
                {
                    return $"FAIL: selected task reverted to '{vm.SelectedTask?.Name}'";
                }
                if (page2.ArgsBox.Text != "--verify-persist")
                {
                    return $"FAIL: ArgsBox reverted to '{page2.ArgsBox.Text}'";
                }
                if ((int)Math.Round(page2.TimeoutBox.Value) != 47)
                {
                    return $"FAIL: TimeoutBox reverted to '{page2.TimeoutBox.Value}'";
                }
                if ((page2.ExternalLogViewBox.SelectedItem as ComboBoxItem)?.Tag as string != "node")
                {
                    return $"FAIL: ExternalLogViewBox reverted to '{(page2.ExternalLogViewBox.SelectedItem as ComboBoxItem)?.Tag}'";
                }
                if ((page2.ExternalLogEncodingBox.SelectedItem as ComboBoxItem)?.Tag as string != "gbk")
                {
                    return $"FAIL: ExternalLogEncodingBox reverted to '{(page2.ExternalLogEncodingBox.SelectedItem as ComboBoxItem)?.Tag}'";
                }

                var diskTasks = vm.ReadPersistedTaskSnapshotForSelfTest();
                var diskTask = diskTasks.FirstOrDefault(t => t.Name == "星铁日常验证项");
                var diskDisabledTask = diskTasks.FirstOrDefault(t => t.Name == "绝区零连拨验证项");
                if (diskTask is null || diskDisabledTask is null)
                {
                    return $"FAIL: disk config.json missing edited tasks (main={diskTask is not null}, disabled={diskDisabledTask is not null})";
                }
                if (diskDisabledTask.Enabled)
                {
                    return "FAIL: disk config.json shows moved disabled task turned ON";
                }
                if (diskTask.Args != "--verify-persist"
                    || diskTask.TimeoutMinutes != 47
                    || diskTask.WaitMode != WaitModes.WindowTitle
                    || diskTask.ExternalLogView != "node"
                    || diskTask.ExternalLogEncoding != "gbk"
                    || !diskTask.WindowKeywords.Contains("崩坏：星穹铁道")
                    || diskTask.Subtasks.Count == 0
                    || diskTask.Subtasks[0].Enabled != false
                    || diskTask.Subtasks[0].Name != "前置点击自检")
                {
                    return $"FAIL: disk mismatch args={diskTask.Args}, timeout={diskTask.TimeoutMinutes}, wait={diskTask.WaitMode}, view={diskTask.ExternalLogView}, enc={diskTask.ExternalLogEncoding}, winKw={string.Join(",", diskTask.WindowKeywords)}, subEnabled={diskTask.Subtasks.FirstOrDefault()?.Enabled}";
                }

                return "TASKS_SAVE_VERIFY_PASS";
            });
        }).Unwrap();
    }
}
