using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    private MainViewModel.StartupPreference? _startupDisplayed;
    private bool? _startupPending;
    private bool _syncStartupToggle;

    private void ResetStartupPreference()
    {
        _startupDisplayed = null;
        _startupPending = null;
    }

    private void SyncStartupPreference()
    {
        if (_unloaded || _startupPending is not null) return;
        var snapshot = VM.StartupSettings;
        _startupDisplayed = snapshot;
        RenderStartupToggle(snapshot.Enabled);
    }

    private void RenderStartupToggle(bool enabled)
    {
        var prior = _syncStartupToggle;
        _syncStartupToggle = true;
        try { WindowsStartupSwitch.IsOn = enabled; }
        finally { _syncStartupToggle = prior; }
    }

    private void OnWindowsStartupToggled(object sender, RoutedEventArgs e)
    {
        if (_unloaded || _syncStartupToggle || sender is not ToggleSwitch toggle ||
            _startupDisplayed is not { } displayed) return;
        if (_startupPending is { } pending)
        {
            RenderStartupToggle(pending);
            return;
        }
        if (toggle.IsOn == displayed.Enabled) return;
        var generation = _loadGeneration;
        var command = new MainViewModel.StartupPreferenceCommand(toggle.IsOn,
            displayed.Revision, Guid.NewGuid().ToString("N")[..12]);
        _startupPending = toggle.IsOn;
        if (!DispatcherQueue.TryEnqueue(() => SubmitStartupPreference(command, generation)))
        {
            _startupPending = null;
            SyncStartupPreference();
            ShowSaveStatus(false, command.RequestId);
        }
    }

    private void SubmitStartupPreference(MainViewModel.StartupPreferenceCommand command, long generation)
    {
        if (!IsCurrentLoad(generation)) return;
        try
        {
            var result = VM.SetStartupPreference(command);
            if (!IsCurrentLoad(generation)) return;
            if (!result.Saved) ShowSaveStatus(false, command.RequestId);
            if (!result.RegistryRestored)
                VM.AppendLog($"开机自启动注册表恢复未确认，请查看此诊断编号：{command.RequestId}。");
        }
        catch (Exception error)
        {
            FailureLog.Write("settings.windows-startup-command", error, command.RequestId);
            if (IsCurrentLoad(generation)) ShowSaveStatus(false, command.RequestId);
        }
        finally
        {
            if (IsCurrentLoad(generation))
            {
                _startupPending = null;
                SyncStartupPreference();
            }
        }
    }
}
