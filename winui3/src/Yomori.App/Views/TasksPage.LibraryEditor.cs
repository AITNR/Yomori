using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

// 旧页和独立任务库共享实际表单。任务库只向表单提供工作副本，绝不切换 VM 的选中队列。
public sealed partial class TasksPage
{
    bool ITaskDraftPage.HasScriptSettingsDraft => HasScriptSettingsDraft;
    Task<bool> ITaskDraftPage.SaveScriptSettingsDraftAsync() => SaveScriptSettingsDraftAsync();
    Task<bool> ITaskDraftPage.TryLeaveScriptSettingsAsync() => TryLeaveScriptSettingsAsync();

    internal TaskWorkspacePage? LibraryOwner { get; private set; }
    internal string LibraryEnvironment { get; set; } = "";
    private TaskConfig? EditorTask => LibraryOwner is null ? VM.SelectedTask : LibraryOwner.Draft;
    private bool IsEditorTarget(TaskConfig task) => LibraryOwner is null
        ? VM.Tasks.Contains(task) : ReferenceEquals(task, EditorTask);
    internal bool LibraryBusy => _changingSettings || _scriptCatalogOpen || _scriptTransfer != null || _scriptFolderTask != null;
    internal bool EditingLibraryGroup => _settingsGroup != null;
    internal bool EditingStep => _editingSubtaskDraft != null;
    internal bool PendingLibraryInput => _detailDirty || _masDraft?.HasPendingChanges() == true;
    internal Task AddLibraryTaskAsync(bool mas) => mas ? ShowMasPluginCenterAsync(null) : ShowScriptCatalogAsync();
    internal void SetLibraryActive(bool active) => _isPageLoaded = active;
    internal (bool HasPlan, string Script, string Account, string Plan) LibraryMasSummary(TaskConfig task)
        => GetMasCardSummary(task);

    internal void AttachLibrary(TaskWorkspacePage owner)
    {
        LibraryOwner = owner;
        TaskLayout.Padding = new Thickness(0);
        TaskLayout.ColumnSpacing = 0;
        ChannelPane.Visibility = QueuePane.Visibility = DetailHeading.Visibility = Visibility.Collapsed;
        ChannelColumn.MinWidth = QueueColumn.MinWidth = DetailColumn.MinWidth = 0;
        ChannelColumn.Width = QueueColumn.Width = new GridLength(0);
        DetailColumn.Width = new GridLength(1, GridUnitType.Star);
        SubtaskHint.Text = "子任务在父任务启动后执行，沿用父任务超时设置。";
        StepSaveHint.Text = "最大运行时间、超时处理与完成判断沿用父任务。点击保存更改后写入任务库。";
        LibraryStepControls.Visibility = Visibility.Visible;
    }

    private void OnMoveLibraryStep(object sender, RoutedEventArgs e)
    {
        if (LibraryOwner != null && sender is Button { Tag: string direction } && CommitPendingFormEdits())
            MoveEditingSubtask(direction == "-1" ? -1 : 1);
    }

    internal void EditLibraryGroup(string group)
    {
        if (EditorTask is not { } task || LibraryOwner is null) return;
        _settingsTask = task;
        _settingsGroup = group;
        _settingsChannel = null;
        _isPageLoaded = true;
        SyncForm();
        EnterSettingsGroup(group);
        DetailScrollViewer.ChangeView(null, 0, null, true);
        if (group == "script" && task.MasPlugin is null && string.IsNullOrWhiteSpace(task.Name))
            DispatcherQueue.TryEnqueue(() => TaskNameBox.Focus(FocusState.Programmatic));
    }

    internal bool CommitLibraryFields() => _settingsTask is null || CommitPendingFormEdits();
    internal async Task<bool> FinishLibraryGroupAsync()
    {
        if (LibraryBusy) return false;
        if (_settingsTask is null) return true;
        if (!await FinishSettingsEditAsync()) return false;
        _syncing = true;
        try
        {
            FormHost.DataContext = null;
            _settingsGroup = null;
            _settingsTask = null;
            _detailDirty = false;
            _undoActions.Clear();
            _expanderMemory.Clear();
        }
        finally { _syncing = false; }
        return true;
    }

    internal void BackToSteps() => EndSubtaskEdit();
    private static SubtaskConfig AddLibraryStep(TaskConfig parent)
    {
        var step = new SubtaskConfig { Name = $"子任务 {parent.Subtasks.Count + 1}" };
        parent.Subtasks = parent.Subtasks.Append(step).ToList();
        return step;
    }

    private bool ApplyEditorChange(string operation, string correlation, Action apply, Action rollback)
    {
        if (LibraryOwner is null) return VM.TrySaveEdit(operation, correlation, apply, rollback);
        try { apply(); return true; }
        catch (Exception error)
        {
            FailureLog.Write("task-library.editor-apply", error);
            rollback();
            throw;
        }
    }
}
