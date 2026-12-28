using System.Collections.ObjectModel;
using Microsoft.UI.Dispatching;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class TasksPage
{
    private MainViewModel.LegacyTaskPageSession? _legacyTasks;
    private MainViewModel.LegacyTaskPageSession LegacyTasks => _legacyTasks ??= VM.CreateLegacyTaskPageSession();
    public ReadOnlyObservableCollection<TaskConfig> LegacyScopeRows => LegacyTasks.ScopeTasks;

    private DispatcherQueueTimer? _legacyDraftTimer;

    private void StartLegacyProjection()
    {
        LegacyTasks.DraftChanged -= QueueLegacyDraftCommit;
        LegacyTasks.DraftChanged += QueueLegacyDraftCommit;
        LegacyTasks.ProjectionChanged -= OnLegacyProjectionChanged;
        LegacyTasks.ProjectionChanged += OnLegacyProjectionChanged;
        LegacyTasks.Start();
    }

    private void StopLegacyProjection()
    {
        _legacyDraftTimer?.Stop();
        _legacyDraftTimer = null;
        if (_legacyTasks is not { } tasks) return;
        tasks.DraftChanged -= QueueLegacyDraftCommit;
        tasks.ProjectionChanged -= OnLegacyProjectionChanged;
        tasks.Stop();
    }

    private void QueueLegacyDraftCommit()
    {
        if (!_isPageLoaded || LibraryOwner is not null || _syncing) return;
        var generation = _loadGeneration;
        if (!DispatcherQueue.HasThreadAccess)
        {
            if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (IsCurrentPage(generation)) QueueLegacyDraftCommit();
            })) FailureLog.Write("task-edit.detached-draft-dispatch", level: FailureLog.Level.Warning);
            return;
        }

        if (_settingsTask is { } editing && IsSettingsTarget(editing)) SettingsTaskName.Text = editing.DisplayName;
        ShowLegacyUnsavedStatus();
        _legacyDraftTimer?.Stop();
        _legacyDraftTimer = DispatcherQueue.CreateTimer();
        _legacyDraftTimer.Interval = TimeSpan.FromMilliseconds(400);
        _legacyDraftTimer.IsRepeating = false;
        _legacyDraftTimer.Tick += (timer, _) =>
        {
            timer.Stop();
            if (!ReferenceEquals(_legacyDraftTimer, timer) || !IsCurrentPage(generation)) return;
            _legacyDraftTimer = null;
            CommitLegacyDrafts();
        };
        _legacyDraftTimer.Start();
    }

    private void ShowLegacyUnsavedStatus()
    {
        if (LibraryOwner is not null || SaveStatusText is null) return;
        SaveStatusText.Text = "有未保存的修改";
        SaveStatusText.ClearValue(Microsoft.UI.Xaml.Controls.TextBlock.ForegroundProperty);
    }

    private bool CommitLegacyDrafts()
    {
        _legacyDraftTimer?.Stop();
        _legacyDraftTimer = null;
        var correlation = NewEditId();
        if (LegacyTasks.CommitDrafts(correlation)) return true;
        ShowToggleNotice($"任务设置未能保存，请确认最新配置后重试。诊断编号 {correlation}", "重试", () =>
        {
            if (_isPageLoaded && LibraryOwner is null) CommitLegacyDrafts();
        });
        return false;
    }

    private void OnLegacyProjectionChanged()
    {
        if (!_isPageLoaded || LibraryOwner is not null) return;
        var previous = FormHost?.DataContext as TaskConfig;
        SyncTaskSelection();
        if (!ReferenceEquals(previous, LegacyTasks.SelectedTask)) SyncForm();
        if (_settingsTask is { } editing && IsSettingsTarget(editing)) SyncSettingsHeader(editing);
    }
}
