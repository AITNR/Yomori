using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Models;
using Yomori.UseCases.Editing;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class TaskEditorControl
{

    internal TaskWorkspacePage? LibraryOwner { get; private set; }

    internal string LibraryEnvironment { get; set; } = "";

    private readonly TaskEditHistory _subtaskUndo = new();
    private TaskConfig? _undoParent;
    private int _undoEpoch;
    private void BindUndo(TaskConfig parent)
    {
        if (ReferenceEquals(parent, _undoParent)) return;
        _undoParent = parent; _undoEpoch++; _subtaskUndo.Clear();
    }

    private void RecordLibraryUndo(TaskConfig parent, List<SubtaskConfig> previous)
    {
        BindUndo(parent);
        _subtaskUndo.RecordSubtaskEdit("library.subtasks", _undoEpoch, parent, previous, (restore, _) =>
        {
            if (!IsEditorTarget(parent) || LibraryBusy || VM.IsRunning) return false;
            parent.Subtasks = restore;
            EndSubtaskEdit(commit: false);
            return true;
        });
    }
    private void OnUndoLibraryStep(object sender, RoutedEventArgs e) => UndoLibraryEdit();
    private bool UndoLibraryEdit()
    {
        if (EditorTask is not { } parent || LibraryBusy || VM.IsRunning) return false;
        BindUndo(parent);
        if (!CommitPendingFormEdits()) return false;
        return _subtaskUndo.TryUndo(_undoEpoch, NewEditId(), out _);
    }

    private TaskConfig? EditorTask => LibraryOwner?.Draft;
    private bool IsEditorTarget(TaskConfig task) => ReferenceEquals(task, EditorTask);
    internal bool LibraryBusy => _changingSettings || _scriptCatalogOpen || _scriptTransfer != null || _scriptFolderTask != null;

    internal bool EditingLibraryGroup => _settingsGroup != null;

    internal bool EditingStep => _editingSubtaskDraft != null;

    internal bool PendingLibraryInput => _detailDirty;

    internal Task AddLibraryTaskAsync() => ShowScriptCatalogAsync();

    internal void SetLibraryActive(bool active)
    {
        if (_isPageLoaded == active) return;
        _loadGeneration++;
        _isPageLoaded = active;
        if (!active) _scriptTransfer?.Cancel();
    }

    internal void AttachLibrary(TaskWorkspacePage owner)
    {
        LibraryOwner = owner;
        SubtaskHint.Text = "子任务在父任务启动后执行，沿用父任务超时设置。";
        StepSaveHint.Text = "保存后写入任务库。";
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
        if (TaskCompatibilityGuard.IsLegacyMasTask(task))
        {
            LibraryOwner.ShowLegacyTaskNotice();
            return;
        }
        BindUndo(task);
        task.StallLibraryEditor = true;
        _settingsTask = task;
        _settingsGroup = group;

        if (!_isPageLoaded) return;
        SyncForm();
        EnterSettingsGroup(group);
        DetailScrollViewer.ChangeView(null, 0, null, true);
        if (group == "script" && string.IsNullOrWhiteSpace(task.Name))
        {
            var generation = _loadGeneration;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (IsCurrentPage(generation) && IsEditorTarget(task)) TaskNameBox.Focus(FocusState.Programmatic);
            });
        }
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

            _expanderMemory.Clear();
        }
        finally { _syncing = false; }
        return true;
    }

    internal void BackToSteps() => EndSubtaskEdit();

    private SubtaskConfig AddLibraryStep(TaskConfig parent)
    {
        var step = new SubtaskConfig { Name = $"子任务 {parent.Subtasks.Count + 1}" };
        var previous = parent.Subtasks.ToList();
        parent.Subtasks = previous.Append(step).ToList();
        RecordLibraryUndo(parent, previous);
        return step;
    }

}
