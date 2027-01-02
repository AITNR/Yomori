"""Offline checks for the original desktop's Host-owned application updates."""
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET

from _csharp_checks import method, read_csharp


SRC = Path(__file__).resolve().parents[1] / 'src'
APP = SRC / 'Yomori.App'
HOST = SRC / 'Yomori.Host'
WINDOWS = SRC / 'Yomori.Infrastructure.Windows'
STATE = read_csharp(HOST / 'HostState.cs')
UPDATES = read_csharp(HOST / 'HostState.StartupUpdates.cs')
PACKAGES = read_csharp(WINDOWS / 'WorkspacePackages.cs')
TICK = method(UPDATES, 'TickStartupUpdates')
FINISH = method(UPDATES, 'CompleteStartupUpdate')
PAGE = read_csharp(APP / 'Views/SettingsPage.xaml.cs')
SELECT = method(PAGE, 'OnUpdateCheckModeChanged')


def ordered(case, source, *fragments):
    pos = 0
    for fragment in fragments:
        found = source.find(fragment, pos)
        case.assertGreaterEqual(found, 0, fragment)
        pos = found + len(fragment)


class StartupUpdateChecks(unittest.TestCase):
    def test_matches_existing_modes_and_settings_round_trip(self):
        controls = [e for e in ET.parse(APP / 'Views/SettingsPage.xaml').iter()
                    if e.get('{http://schemas.microsoft.com/winfx/2006/xaml}Name') == 'UpdateCheckModeBox']
        self.assertEqual(len(controls), 1)
        self.assertNotEqual(controls[0].get('IsEnabled'), 'False')
        self.assertEqual(controls[0].get('SelectionChanged'), 'OnUpdateCheckModeChanged')
        model = read_csharp(APP / 'ViewModels/HostPageModels.Settings.Network.cs')
        self.assertIn('SavePreferenceAsync("update-check-mode", mode)', model)
        prefs = read_csharp(WINDOWS / 'WorkspaceConfiguration.Settings.cs')
        self.assertIn('v.UpdateCheckMode', prefs)
        self.assertIn('root["update_check_mode"] = name', prefs)
        config = read_csharp(APP / 'Models/AppConfig.cs')
        self.assertIn('_updateCheckMode = UpdateCheckModes.Notify', config)
        self.assertIn('ref _updateCheckMode, UpdateCheckModes.Normalize(value)', config)

    def test_repeated_selection_and_snapshot_reentry_cannot_send_another_save(self):
        ordered(self, SELECT, 'if (_syncing || _unloaded || !IsLoaded || !UpdateCheckModeBox.IsEnabled ||',
                'return;', 'UpdateCheckModes.Normalize(item.Key)',
                'if (VM.CaptureSettingsUiSnapshot().UpdateCheckMode == mode)', 'return;',
                'UpdateCheckModeBox.IsEnabled = false;', 'VM.SettingsOnline && await VM.TrySaveUpdateCheckModeAsync',
                '_syncing = true;', 'UpdateCheckModeBox.SelectedIndex = IndexOfItem(UpdateCheckModes.Items, actual)',
                '_syncing = wasSyncing;', 'UpdateCheckModeBox.IsEnabled = true;')
        self.assertEqual(SELECT.count('TrySaveUpdateCheckModeAsync('), 1)

    def test_late_failure_uses_current_value_and_leaves_other_drafts_untouched(self):
        ordered(self, SELECT, 'var epoch = VM.SettingsState?.Position.Epoch;', 'var saved = false;',
                'await VM.TrySaveUpdateCheckModeAsync(mode, correlation); } '
                'catch (Exception error) { if (IsCurrentLoad(generation)) '
                'FailureLog.Write("settings.ui-update-check-mode", code: error.HResult, localOnly: true, coalesce: true); } '
                'RunOnUi(queue, () => { if (!IsCurrentLoad(generation)) return;',
                'var actual = UpdateCheckModes.Normalize(VM.CaptureSettingsUiSnapshot().UpdateCheckMode);',
                'UpdateCheckModeBox.SelectedIndex = IndexOfItem(UpdateCheckModes.Items, actual)',
                'if (VM.SettingsState?.Position.Epoch != epoch) return;',
                'if (saved && VM.SettingsOnline && actual == mode)', 'VM.AppendLog(', 'else ShowSaveStatus(false, correlation);')
        self.assertEqual(SELECT.count('FailureLog.Write('), 1)
        self.assertNotIn('SyncSettingsSnapshot()', SELECT)

    def test_reloaded_page_releases_the_selector_and_ignores_the_old_callback(self):
        loaded = PAGE.split('Loaded += async (_, _) =>', 1)[1].split('SyncSettingsSnapshot();', 1)[0]
        ordered(self, loaded, '++_loadGeneration', '_unloaded = false;', 'UpdateCheckModeBox.IsEnabled = true;')
        ordered(self, SELECT, 'var queue = DispatcherQueue;', 'var generation = _loadGeneration;',
                'await VM.TrySaveUpdateCheckModeAsync', 'RunOnUi(queue, () => { if (!IsCurrentLoad(generation)) return;',
                'UpdateCheckModeBox.SelectedIndex =', 'UpdateCheckModeBox.IsEnabled = true;')

    def test_only_existing_serialized_tick_runs_after_recovery_and_exit_decisions(self):
        ordered(self, method(STATE, 'TickAsync'), 'await _gate.WaitAsync(ct)', 'TickRecovery();',
                'TickPackages();', 'TickScriptAdaptations();', 'CheckShutdown();', 'CheckAutoExit();',
                'if (!ct.IsCancellationRequested) TickStartupUpdates();', '_gate.Release();')
        self.assertEqual(STATE.count('TickStartupUpdates('), 1)
        for forbidden in ('Task.Run(', 'Task.Delay(', 'Timer(', 'ScriptAdaptation', 'Process.Start(',
                          'UpdateService.CheckAsync(', 'UpdateService.DownloadAsync(', '_packages.Start('):
            self.assertNotIn(forbidden, UPDATES)
        self.assertNotIn('BeginStartupUpdateCheck(', read_csharp(APP / 'App.xaml.cs'))

    def test_no_headless_probe_unready_client_or_busy_host(self):
        guard = ' '.join(UPDATES.split('private bool ReadyForStartupUpdate =>', 1)[1].split(';', 1)[0].split())
        self.assertEqual(guard, '!_config.WizardPending && !_maintenance && !ShutdownPending && '
                         '!_autoExit.HasValue && !_autoClosing.HasValue && _frontends.Any(pair => '
                         'pair.Value.Created is > 0 && _clock.GetElapsedTime(pair.Value.Observed) <= TimeSpan.FromSeconds(45) && '
                         'ReadFrontend(pair.Key) == pair.Value.Created) && !ExitBusy')
        exits = read_csharp(HOST / 'HostState.Shutdown.cs')
        busy = exits.split('private bool ExitBusy =>', 1)[1].split(';', 1)[0]
        for gate in ('_blocked', 'ShuttingDown', '_active.HasValue', '_owner.ActiveBatch != null',
                     '_inputOperation.HasValue', '_packages.Busy', 'ExitProtectionActive'):
            self.assertIn(gate, busy)
        self.assertIn('ExitWorkInProgress || FirstUnresolved.HasValue', exits)
        self.assertIn('created is 0 or ControlPeer', method(exits, 'ObserveFrontend'))

    def test_one_shot_manual_first_and_preview_preservation(self):
        ordered(self, TICK, 'if (_startupUpdateConsumed && _startupUpdateRequest == null) return;',
                'if (_startupUpdateRequest is { } request)', 'if (_packages.Busy) return;',
                '_startupUpdateRequest = null;', 'CompleteStartupUpdate(request); return;',
                'if (_packages.View != null || _config.Preferences.UpdateCheckMode == UpdateCheckModes.Off)',
                '_startupUpdateConsumed = true; return;', 'if (!ReadyForStartupUpdate)',
                '_startupUpdateReady = null; return;', '_startupUpdateReady ??= _clock.GetTimestamp();',
                'if (_clock.GetElapsedTime(_startupUpdateReady.Value) < TimeSpan.FromSeconds(6)) return;',
                '_startupUpdateConsumed = true;', '_config.PinCurrent();', 'StartStartupUpdate(new("update-check"')
        self.assertNotIn('_startupUpdateConsumed = false', UPDATES)
        self.assertNotIn('_view =', method(PACKAGES, 'Collect'))
        write = method(STATE, 'Write')
        ordered(self, write, '_entries.TryGetValue(c.Operation', '_packages.Busy && c.Method is "profile"',
                'or "update-check" or "update-download") return Busy(id);', 'c.Version != _config.Version || c.Enabled != true',
                'c.Revision != revision', 'Save(entry);', '_packages.Start(c,', 'State = "transferring"', 'Save(entry);')

    def test_proxy_veto_precedes_worker_and_does_not_reschedule(self):
        config = read_csharp(WINDOWS / 'WorkspaceConfiguration.cs')
        ordered(self, method(config, 'PinCurrent'), 'CheckCurrent();', 'return handle;')
        self.assertIn('RequireProxyReady();', method(config, 'CheckCurrent'))
        network = config.split('internal UpdateNetworkSettings Network', 1)[1].split('}', 1)[0]
        ordered(self, network, 'CheckCurrent();', 'UpdateNetworkSettings.FromConfig(_value)')
        proxy = read_csharp(WINDOWS / 'WorkspaceConfiguration.Proxy.cs')
        self.assertIn('class ProxyRecoveryRequiredException : InvalidOperationException', proxy)
        self.assertIn('if (ProxyRecoveryPending) throw new ProxyRecoveryRequiredException();',
                      method(proxy, 'RequireProxyReady'))
        ordered(self, proxy, 'public bool ProxyRecoveryPending', '_proxyPending || ProxySettingsJournal.Exists(ProxyMarker)',
                'catch (Exception', 'return true;')
        start = method(UPDATES, 'StartStartupUpdate')
        ordered(self, start, 'Write(Guid.NewGuid(), request, automatic: true)', 'reply.Error == null',
                'Project: null', 'view.Operation == request.Operation', '_startupUpdateRequest = request;',
                'workspace.startup-update-rejected')
        ordered(self, method(STATE, 'Write'), '_packages.Start(c,', 'catch (InvalidOperationException', 'State = "rejected"')
        ordered(self, TICK, 'catch (Exception error) when (error is InvalidOperationException',
                '_startupUpdateConsumed = true;', 'localOnly: true')
        ordered(self, method(PACKAGES, 'Start'), 'config.CheckCurrent();', 'var network = config.Network;',
                'var channel = config.UpdateChannel;', '_worker = Task.Run(', 'if (project == null)',
                'DownloadUpdateAsync(update!, network, basis, token)', 'UpdateService.CheckAsync(channel, network, token)')
        check = method(read_csharp(APP / 'Services/UpdateService.cs'), 'CheckAsync')
        ordered(self, check, 'MirrorChyanUpdate.QueryAsync(network, normalized', 'cancellationToken.ThrowIfCancellationRequested();',
                'if (mirror is null)', 'CheckGitHubAsync(normalized, network, cancellationToken, correlation)')

    def test_only_collected_matching_app_result_may_notify_and_follow_up(self):
        ordered(self, method(STATE, 'TickPackages'), '_packages.Finished', '_entries[view.Operation]',
                'Save(entry with { Package = view', '_packages.Collect();')
        ordered(self, FINISH, 'request.Version != _config.Version', '_entries.TryGetValue(request.Operation',
                'entry.Intent != request', 'entry.State != "completed"', 'entry.Error != null',
                'entry.Package is not { Project: null', 'view.Operation != request.Operation', 'view != _packages.View',
                'request.Method == "update-check" && view.Phase == "update-ready"',
                'request.Method == "update-download" && view.Phase == "downloaded"',
                'if (!checkedUpdate && !downloaded) return;', '_config.PinCurrent();',
                'var mode = _config.Preferences.UpdateCheckMode;', 'if (mode == UpdateCheckModes.Off) return;',
                '_inbox.Center.UpsertUpdate(', 'Changed("notices", null);',
                'if (!checkedUpdate || mode != UpdateCheckModes.Download || !ReadyForStartupUpdate) return;',
                'new("update-download", Guid.NewGuid(), _calendar.Revision, Enabled: true, Version: request.Version, Instance: request.Operation)')
        self.assertEqual(re.findall('StartStartupUpdate[(]new[(]"([a-z-]+)"', UPDATES), ['update-check', 'update-download'])
        self.assertNotIn('view.Message', FINISH)
        self.assertNotIn('view.Source', FINISH)

    def test_existing_trusted_preview_download_and_receipt_are_still_required(self):
        ordered(self, method(PACKAGES, 'Start'), 'update.Id != command.Instance', 'update.Config != config.Version',
                'Environment.TickCount64 - update.Created > 600000', 'UpdateCheckStatus.UpdateAvailable',
                'MirrorChyanUpdate.MatchInstaller', 'matched.Channel == UpdateChannels.Normalize(channel)',
                'matched.Version == latest.Version', '_update = new(command.Operation, command.Version!',
                'Phase = _update != null ? "update-ready"')
        download = method(PACKAGES, 'DownloadUpdateAsync')
        ordered(self, download, 'UpdateService.DownloadAsync(url, part, network', 'expectedSha256: hash',
                'mirror.Version == preview.Version', 'budget.Token, hash)', 'token.ThrowIfCancellationRequested();',
                'Fetch(preview.Url, "GitHub", token)', '!ScriptPackageService.IsWindowsExecutable(part)',
                'config.Version != preview.Config', 'SHA256.HashDataAsync', 'new DownloadReceipt(basis.Operation, preview.Id',
                'config.CheckCurrent();', 'token.ThrowIfCancellationRequested();', 'File.Move(part, target', 'Phase = "downloaded"')
        self.assertNotIn('Process.Start(', download)


if __name__ == '__main__':
    unittest.main()
