using System;
using System.Linq;
using System.Threading.Tasks;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori;

public sealed partial class MainWindow
{
    private bool _scriptSettingsTransitionActive;
    private bool _restoringNavigationSelection;

    private bool TryGetScriptSettingsDraftTasksPage(out Views.ITaskDraftPage? tasksPage)
    {
        tasksPage = ContentFrame?.Content as Views.ITaskDraftPage;
        return tasksPage is not null && tasksPage.HasScriptSettingsDraft;
    }

    private void RestoreNavigationSelection()
    {
        _restoringNavigationSelection = true;
        try
        {
            SyncNavigationSelection(_currentTag);
        }
        finally
        {
            _restoringNavigationSelection = false;
        }
    }

    private async Task<bool> GuardScriptSettingsLeaveAsync(Views.ITaskDraftPage tasksPage)
    {
        if (_scriptSettingsTransitionActive)
        {
            return false;
        }

        _scriptSettingsTransitionActive = true;
        try
        {
            return await tasksPage.TryLeaveScriptSettingsAsync();
        }
        catch (Exception error)
        {
            FailureLog.Write("script-settings.leave-check", error);
            return false;
        }
        finally
        {
            _scriptSettingsTransitionActive = false;
        }
    }

    private async Task<bool> GuardScriptSettingsSaveAsync(Views.ITaskDraftPage tasksPage)
    {
        if (_scriptSettingsTransitionActive)
        {
            return false;
        }

        _scriptSettingsTransitionActive = true;
        try
        {
            return await tasksPage.SaveScriptSettingsDraftAsync();
        }
        catch (Exception error)
        {
            FailureLog.Write("script-settings.save-check", error);
            return false;
        }
        finally
        {
            _scriptSettingsTransitionActive = false;
        }
    }

    private async Task NavigateToAfterScriptSettingsAsync(Views.ITaskDraftPage tasksPage, string tag, bool animate)
    {
        if (!await GuardScriptSettingsLeaveAsync(tasksPage)
            || !ReferenceEquals(ContentFrame.Content, tasksPage))
        {
            RestoreNavigationSelection();
            return;
        }

        try
        {
            NavigateToCore(tag, animate);
        }
        catch (Exception error)
        {
            FailureLog.Write("window.navigate-after-script-settings", error);
        }
    }

    private async Task LeaveScriptSettingsWithoutNavigationAsync(Views.ITaskDraftPage tasksPage)
    {
        if (!await GuardScriptSettingsLeaveAsync(tasksPage))
        {
            RestoreNavigationSelection();
        }
    }

    private async Task<bool> TryLeaveScriptSettingsBeforeCloseAsync()
    {
        if (!TryGetScriptSettingsDraftTasksPage(out var tasksPage))
        {
            return true;
        }

        return await GuardScriptSettingsLeaveAsync(tasksPage!);
    }

    private async Task RequestExitAfterScriptSettingsAsync(Views.ITaskDraftPage tasksPage, string? diagnosticCorrelation)
    {
        if (!await GuardScriptSettingsLeaveAsync(tasksPage) || _exiting)
        {
            return;
        }

        try
        {
            BeginRequestExit(diagnosticCorrelation);
        }
        catch (Exception error)
        {
            FailureLog.Write("window.exit-after-script-settings", error, diagnosticCorrelation);
        }
    }

    private async Task StartAfterSavingScriptSettingsAsync(Views.ITaskDraftPage tasksPage, bool updateTrayState = false)
    {
        if (!await GuardScriptSettingsSaveAsync(tasksPage))
        {
            return;
        }

        try
        {
            VM.Start();
        }
        catch (Exception error)
        {
            FailureLog.Write(updateTrayState
                ? "window.tray-start-after-script-settings-save"
                : "window.start-after-script-settings-save", error);
        }
        finally
        {
            if (updateTrayState)
            {
                UpdateTrayState();
            }
        }
    }

    private void BeginCurrentChannelFlyoutAction(string scopeId, ChannelRunAction expected)
    {
        var state = VM.GetChannelRunControls(scopeId);
        if (state.Action == ChannelRunAction.Start) return;
        if (state.Action == expected && state.CanAct &&
            state.Action is ChannelRunAction.Pause or ChannelRunAction.Resume)
            VM.ToggleScopePause(scopeId);
        RefreshChannelFlyoutControls();
    }

    private bool _legacyPageStarting;

    internal bool LegacyStartBlocked => _headerStarting || _legacyPageStarting || _stopPending ||
        _scriptSettingsTransitionActive || _exiting;

    internal bool IsIndependentLegacyPage(Views.TasksPage page) =>
        _currentTag == "tasks" && ReferenceEquals(ContentFrame?.Content, page) && page.LibraryOwner is null;

    // The legacy queue's initial channel choice belongs to that page, not the global calendar header.
    internal void EnsureInitialLegacyScopeSelection(Views.TasksPage page)
    {
        if (_didInitialRemoteScopeSelect || !IsIndependentLegacyPage(page)) return;
        _didInitialRemoteScopeSelect = true;
        if (VM.SelectedScope is { Id.Length: > 0 } || VM.Channels.Count == 0 || VM.ChannelScopes.Count <= 1) return;
        if (VM.Config.Tasks.Any(t => !t.IsFinishTask && string.IsNullOrEmpty(t.ChannelId))) return;
        if (VM.ChannelScopes.FirstOrDefault(s => !string.IsNullOrEmpty(s.Id) && s.Enabled && s.CanAddTask) is { } firstRemote)
            VM.SelectedScope = firstRemote;
    }

    // Only the explicit controls inside the independent legacy page can call this.
    internal async Task StartLegacyFromTasksPageAsync(Views.TasksPage page, string? scopeId)
    {
        var selectionVersion = page.LegacyScopeSelectionVersion;
        bool SamePage() => ReferenceEquals(ContentFrame.Content, page) && IsIndependentLegacyPage(page) &&
            page.HeaderStartAvailable && !_headerStarting && !_stopPending && !_scriptSettingsTransitionActive && !_exiting;
        bool TargetReady() => scopeId is null ? VM.CanStart :
            selectionVersion == page.LegacyScopeSelectionVersion && VM.SelectedScope is { Enabled: true, CanAddTask: true } current &&
            string.Equals(current.Id, scopeId, StringComparison.OrdinalIgnoreCase) &&
            VM.ChannelScopes.Contains(current) &&
            VM.GetChannelRunControls(scopeId) is { Action: ChannelRunAction.Start, CanAct: true };

        if (_legacyPageStarting || !SamePage() || !TargetReady()) return;
        _legacyPageStarting = true;
        try
        {
            SyncHeaderRunVisibility();
            if (!await GuardScriptSettingsSaveAsync(page) || !SamePage() || !TargetReady() ||
                !page.HeaderDraftSaved || !VM.SaveConfig()) return;
            if (!SamePage() || !TargetReady()) return;
            if (scopeId is null) VM.StartLegacyTasks();
            else await VM.StartScopeAsync(scopeId);
        }
        catch (Exception error)
        {
            FailureLog.Write("window.start-legacy-from-page", error);
        }
        finally
        {
            _legacyPageStarting = false;
            SyncHeaderRunVisibility();
        }
    }

}
