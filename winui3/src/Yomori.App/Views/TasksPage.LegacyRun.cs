using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class TasksPage
{
    private string? _lastLegacyScopeId;
    internal long LegacyScopeSelectionVersion { get; private set; }

    private void ObserveLegacyScopeSelection()
    {
        var id = VM.SelectedScope?.Id;
        if (!string.Equals(id, _lastLegacyScopeId, StringComparison.OrdinalIgnoreCase))
        {
            _lastLegacyScopeId = id;
            LegacyScopeSelectionVersion++;
        }
    }

    internal bool HeaderStartAvailable => _isPageLoaded && IsLoaded && LibraryOwner is null &&
        !LibraryBusy && _dragTask is null && _dragSubtaskParent is null;

    // "HasScriptSettingsDraft" also means the legacy settings view is open, even after saving.
    // For today's calendar dispatch, check actual pending input rather than that view state.
    internal bool HeaderDraftSaved => HeaderStartAvailable && !_detailDirty && !LegacyTasks.HasPendingDrafts &&
        _pendingScopeToggles.Count == 0 && _pendingTaskToggles.Count == 0 &&
        (_editingSubtaskDraft is not { } draft ||
            _editingSubtaskParent?.Subtasks.Any(step => SameSubtask(step, draft)) == true);

    internal void RefreshLegacyStartControls()
    {
        if (LegacyRunPanel is null) return;
        var window = App.MainWindow;
        var independent = LibraryOwner is null && _isPageLoaded && IsLoaded &&
            window?.IsIndependentLegacyPage(this) == true;
        LegacyRunPanel.Visibility = independent ? Visibility.Visible : Visibility.Collapsed;
        var available = independent && HeaderStartAvailable && window?.LegacyStartBlocked == false;
        LegacyStartAllButton.IsEnabled = available && VM.CanStart;
        LegacyStartScopeButton.IsEnabled = available && VM.SelectedScope is { Enabled: true, CanAddTask: true } current &&
            VM.GetChannelRunControls(current.Id) is { Action: ChannelRunAction.Start, CanAct: true };
    }

    private async void OnLegacyStartAllClicked(object sender, RoutedEventArgs args)
    {
        if (LibraryOwner is null && App.MainWindow is { } window)
            await window.StartLegacyFromTasksPageAsync(this, null);
    }

    private async void OnLegacyStartScopeClicked(object sender, RoutedEventArgs args)
    {
        if (LibraryOwner is null && App.MainWindow is { } window && VM.SelectedScope is { } scope)
            await window.StartLegacyFromTasksPageAsync(this, scope.Id);
    }

    // The full-size legacy ScopeList is collapsed in narrow layout. Keep channel selection
    // inside the legacy page rather than depending on the now calendar-only global flyout.
    private void OnLegacyScopePickerOpening(object sender, object args)
    {
        if (sender is not MenuFlyout menu) return;
        menu.Items.Clear();
        if (LibraryOwner is not null || App.MainWindow?.IsIndependentLegacyPage(this) != true) return;
        foreach (var scope in VM.ChannelScopes)
        {
            var item = new MenuFlyoutItem
            {
                Text = scope.Name,
                Icon = string.Equals(VM.SelectedScope?.Id, scope.Id, StringComparison.OrdinalIgnoreCase)
                    ? new FontIcon { Glyph = "\uE73E" } : null,
            };
            var id = scope.Id;
            item.Click += (_, _) =>
            {
                if (!_isPageLoaded || LibraryOwner is not null || _settingsTask is not null ||
                    App.MainWindow?.IsIndependentLegacyPage(this) != true) return;
                var target = VM.ChannelScopes.FirstOrDefault(candidate =>
                    string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));
                if (target is null || !CommitPendingFormEdits()) return;
                VM.SelectedScope = target;
                LegacyTasks.Refresh();
                LegacyTasks.SelectedTask = LegacyTasks.ScopeTasks.FirstOrDefault();
            };
            menu.Items.Add(item);
        }
    }
}
