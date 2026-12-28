using Microsoft.UI.Xaml.Controls;
using Yomori.Services;
using static Yomori.ViewModels.MainViewModel;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    private bool _syncingRdpBackend;
    private readonly Dictionary<RdpBackendSettingKey, RdpBackendSnapshot> _rdpDisplayedBackends = new();
    private readonly Dictionary<RdpBackendSettingKey, string> _rdpPendingBackends = new();

    private void ResetRdpBackendSelection()
    {
        _rdpDisplayedBackends.Clear();
        _rdpPendingBackends.Clear();
    }

    private void SyncRenderBackendSelection() => SyncRdpBackendSelection(RdpBackendSettingKey.Render);
    private void SyncDecodeBackendSelection() => SyncRdpBackendSelection(RdpBackendSettingKey.Decode);

    private ComboBox RdpBackendCombo(RdpBackendSettingKey key) =>
        key == RdpBackendSettingKey.Render ? RenderBackendCombo : DecodeBackendCombo;

    private void SyncRdpBackendSelection(RdpBackendSettingKey key)
    {
        if (_unloaded) return;
        var snapshot = VM.RdpBackendSettings;
        var value = key == RdpBackendSettingKey.Render ? snapshot.Render : snapshot.Decode;
        // A queued command must use the revision which was actually displayed. External refreshes
        // must not replace the pending value nor the displayed revision while it is outstanding.
        if (_rdpPendingBackends.TryGetValue(key, out var pending)) value = pending;
        else _rdpDisplayedBackends[key] = snapshot;
        var combo = RdpBackendCombo(key);
        var wasSyncing = _syncingRdpBackend;
        _syncingRdpBackend = true;
        try
        {
            if (!string.Equals(combo.SelectedValue as string, value, StringComparison.Ordinal))
                combo.SelectedValue = value;
        }
        finally { _syncingRdpBackend = wasSyncing; }
    }

    private void OnRdpBackendSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _syncingRdpBackend || _unloaded || !IsLoaded || sender is not ComboBox combo) return;
        var key = ReferenceEquals(combo, RenderBackendCombo) ? RdpBackendSettingKey.Render
            : RdpBackendSettingKey.Decode;
        if (!ReferenceEquals(combo, RdpBackendCombo(key))) return;
        if (!_rdpDisplayedBackends.TryGetValue(key, out var displayed)) return;
        if (combo.SelectedValue is not string requested || _rdpPendingBackends.ContainsKey(key))
        {
            SyncRdpBackendSelection(key);
            return;
        }
        var current = key == RdpBackendSettingKey.Render ? displayed.Render : displayed.Decode;
        if (requested == current) return;
        var revision = key == RdpBackendSettingKey.Render ? displayed.RenderRevision : displayed.DecodeRevision;
        var command = new SetRdpBackendCommand(key, requested, revision, Guid.NewGuid().ToString("N")[..12]);
        var generation = _loadGeneration;
        _rdpPendingBackends.Add(key, requested);
        // Avoid rebuilding the selected WinUI item inside SelectionChanged.
        if (!DispatcherQueue.TryEnqueue(() => SubmitRdpBackendSelection(command, generation)))
        {
            _rdpPendingBackends.Remove(key);
            FailureLog.Write("settings.rdp-backend-dispatch", correlation: command.RequestId);
            SyncRdpBackendSelection(key);
        }
    }

    private void SubmitRdpBackendSelection(SetRdpBackendCommand command, long generation)
    {
        if (!IsCurrentLoad(generation)) return;
        try
        {
            var result = VM.SetRdpBackend(command);
            if (!result.Saved && IsCurrentLoad(generation)) ShowSaveStatus(false, command.RequestId);
        }
        catch (Exception error)
        {
            FailureLog.Write("settings.rdp-backend-submit", error, command.RequestId);
            if (IsCurrentLoad(generation)) ShowSaveStatus(false, command.RequestId);
        }
        finally
        {
            if (IsCurrentLoad(generation))
            {
                _rdpPendingBackends.Remove(command.Key);
                SyncRdpBackendSelection(command.Key);
            }
        }
    }
}
