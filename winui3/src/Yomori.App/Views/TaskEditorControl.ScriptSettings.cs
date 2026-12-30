using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class TaskEditorControl
{
    // 队列保留在原可视树中，返回时沿用通道、滚动位置和撤销栈。
    private TaskConfig? _settingsTask;

    private string? _settingsGroup;

    private bool _changingSettings;

    internal Task<bool> SaveScriptSettingsDraftAsync() => Task.FromResult(!LibraryBusy && CommitPendingFormEdits());
    private bool IsSettingsTarget(TaskConfig task) => IsEditorTarget(task);
    private void SyncSettingsSections(TaskConfig task)
    {
        static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
        FormHost.Visibility = Show(_editingSubtaskDraft is null);
        var script = _settingsGroup == "script";
        var host = _settingsGroup == "host";
        TaskTiming.Visibility = Show(host);
        TaskTimeoutSettings.Visibility = Show(host);
        TaskNameBox.Visibility = Show(script || host);
        BasicSection.Visibility = JudgeSection.Visibility = Show(script);
        AdvancedRoot.Visibility = AdvancedSection.Visibility = Show(host);
        LogSection.Visibility = Show(_settingsGroup == "log");
        SettingsSteps.Visibility = Show(_settingsGroup == "subtask");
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

    private Task<bool> FinishSettingsEditAsync()
    {
        if (_changingSettings) return Task.FromResult(false);
        _changingSettings = true;
        try
        {
            if (!CommitPendingFormEdits()) return Task.FromResult(false);

            ClearSubtaskEditState();
            return Task.FromResult(true);
        }
        finally { _changingSettings = false; }
    }

}
