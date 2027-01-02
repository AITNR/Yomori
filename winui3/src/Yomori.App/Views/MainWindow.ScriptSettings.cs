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

    private bool TryGetTaskSettingsDraftPage(out Views.ITaskDraftPage? tasksPage)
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
        if (!TryGetTaskSettingsDraftPage(out var tasksPage))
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

    internal bool CalendarRequestClean => !StartBlocked && !TryGetTaskSettingsDraftPage(out _) &&
        (ContentFrame?.Content is not Views.TaskWorkspacePage workspace || workspace.HeaderDraftSaved) &&
        (ContentFrame?.Content is not Views.DailyOrchestrationPage planner || planner.ExternalExecutionClean);

    private bool StartBlocked => _headerStarting || _stopPending || _scriptSettingsTransitionActive || _exiting;
}
