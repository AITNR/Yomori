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
            if (!updateTrayState && tasksPage is Views.TasksPage) VM.StartLegacyTasks();
            else VM.Start();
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

    private void BeginSwitchCurrentChannelScope(string scopeId)
    {
        var target = VM.ChannelScopes.FirstOrDefault(scope => scope.Enabled && scope.CanAddTask &&
            string.Equals(scope.Id, scopeId, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            return;
        }

        if (!TryGetScriptSettingsDraftTasksPage(out var tasksPage))
        {
            CompleteCurrentChannelScopeSwitch(target);
            return;
        }

        CurrentChannelFlyout.Hide();
        _ = SwitchCurrentChannelScopeAfterScriptSettingsAsync(scopeId, tasksPage!);
    }

    private async Task SwitchCurrentChannelScopeAfterScriptSettingsAsync(string scopeId, Views.ITaskDraftPage tasksPage)
    {
        if (!await GuardScriptSettingsLeaveAsync(tasksPage))
        {
            return;
        }

        var target = VM.ChannelScopes.FirstOrDefault(scope => scope.Enabled && scope.CanAddTask &&
            string.Equals(scope.Id, scopeId, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            return;
        }

        try
        {
            CompleteCurrentChannelScopeSwitch(target);
        }
        catch (Exception error)
        {
            FailureLog.Write("window.switch-scope-after-script-settings", error);
        }
    }

    private void CompleteCurrentChannelScopeSwitch(ChannelScope target)
    {
        if (ContentFrame.Content is Views.TasksPage)
        {
            TryFlushAutoSave();
        }

        CurrentChannelFlyout.Hide();
        VM.SelectedScope = target;
        NavigateTo("tasks");
        UpdateCurrentChannelButton();
    }

    private void BeginCurrentChannelFlyoutAction(string scopeId)
    {
        if (VM.GetChannelRunControls(scopeId).Action != ChannelRunAction.Start)
        {
            VM.ToggleScopePause(scopeId);
            RefreshChannelFlyoutControls();
            return;
        }

        if (IsPlanPage) return; // 动作可能已由暂停变回开始，不能意外启动旧队列。

        if (TryGetScriptSettingsDraftTasksPage(out var tasksPage))
        {
            _ = StartScopeAfterSavingScriptSettingsAsync(scopeId, tasksPage!);
            return;
        }

        _ = RunScopeStartAsync(scopeId);
    }

    private async Task StartScopeAfterSavingScriptSettingsAsync(string scopeId, Views.ITaskDraftPage tasksPage)
    {
        if (!await GuardScriptSettingsSaveAsync(tasksPage))
        {
            return;
        }

        if (!IsPlanPage && ReferenceEquals(ContentFrame.Content, tasksPage)) await RunScopeStartAsync(scopeId);
    }

    private async Task RunScopeStartAsync(string scopeId)
    {
        try
        {
            await VM.StartScopeAsync(scopeId);
        }
        catch (Exception error)
        {
            FailureLog.Write("window.start-scope-from-flyout", error);
        }
        finally
        {
            RefreshChannelFlyoutControls();
        }
    }
}
