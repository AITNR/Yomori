using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal bool CanEditMcpConfiguration => CanEditScripts && !IsRdpBusy
        && !ScriptTransferGate.BlocksStart && !BlocksManualQueueStart();

    internal byte[]? ReadManagedScriptSettingsBaseline() => Config.ManagedScriptProfiles is { } profiles
        ? ManagedScriptSettingsStore.Capture(_configManager.ConfigPath, profiles) : null;

    internal bool SaveManagedScriptSettings(byte[] expected, ManagedScriptProfile current, ManagedScriptProfile next)
    {
        if (!CanEditMcpConfiguration || Config.ManagedScriptProfiles is not { } profiles) return false;
        var at = profiles.IndexOf(current);
        if (at < 0) return false;
        List<ManagedScriptProfile> updated = new(profiles);
        updated[at] = next;
        if (!ManagedScriptSettingsStore.Commit(_configManager.ConfigPath, expected, updated)) return false;
        Config.ManagedScriptProfiles = updated;
        return true;
    }

    internal event Action? McpDisplayPreferencesChanged;

    internal void RefreshMcpDisplayPreferences(bool clientModeChanged)
    {
        if (clientModeChanged && !ClientModes.UsesMstscax(RdpSettings.ClientMode))
            CloseIdleMstscaxChannels();
        RequestSurfaceRefresh();
        Post(() => McpDisplayPreferencesChanged?.Invoke());
    }

    internal void RefreshMcpAppearance() => Post(() =>
    {
        App.MainWindow?.ApplyThemePreference(Config.Theme);
        App.MainWindow?.ApplyBackdrop();
        McpDisplayPreferencesChanged?.Invoke();
    });

    internal bool SaveMcpConfiguration(Action apply, Action rollback, bool channelsChanged = false, bool tasksChanged = false)
    {
        if (!CanEditMcpConfiguration) return false;
        var orders = Tasks.Select(t => (t, t.Order)).ToArray();
        var saved = TrySaveEdit("mcp.config-edit", Guid.NewGuid().ToString("N"), apply, () =>
        {
            rollback();
            foreach (var (task, order) in orders) task.Order = order;
            Config.Tasks = new(Tasks);
        }, syncStartup: false);
        if (!saved) return false;
        if (channelsChanged) ReloadChannels(refreshReadiness: false);
        if (tasksChanged)
        {
            TaskListRevision++;
            RefreshChannelScopes();
        }
        return true;
    }
}
