"""Offline contract checks and isolated simulations only. No Host, user files, secrets or network."""
from copy import deepcopy
from hashlib import sha256
import json
from pathlib import Path
import re
import tempfile
import unittest
import xml.etree.ElementTree as ET


SRC = Path(__file__).resolve().parents[2] / 'src'


def read(path):
    return (SRC / path).read_text(encoding='utf-8-sig')


CONFIG = read('Yomori.Infrastructure.Windows/WorkspaceConfiguration.Settings.cs')
HOST = read('Yomori.Host/HostState.cs')
MODEL = read('Yomori.App/ViewModels/HostPageModels.Settings.Network.cs')
PAGE = read('Yomori.App/Views/SettingsPage.xaml.cs')
V1 = dict(Format=1, Theme='dark', Backdrop='mica', Opacity=0, CloseAction='ask',
          UpdateChannel='stable', UpdateCheck='off', LogKeep=1, Timeout=15, Audio=False, Gfx=True)
EXTRA = dict(SidebarCollapsed=True, NavPaneCollapsed=False, ChannelEventsWidth=340,
             TaskNotices=True, LocalTaskNotices=False, ChannelNotices=True)
V2 = dict(V1, Format=2, Options=EXTRA)


def ordered(case, source, *steps):
    cursor = -1
    for step in steps:
        found = source.find(step, cursor + 1)
        case.assertGreater(found, cursor, step)
        cursor = found


def fixture_merge(original, data):
    """Replay the scalar assignments extracted from the production allowlist on detached dicts."""
    result = deepcopy(original)
    area = CONFIG.split('private void ImportSettings(', 1)[1].split('replacement = ', 1)[0]
    groups = {'root': result, 'window': result['window'], 'remote': result['rdp']}
    for target, key, obj, attr in re.findall(r'(root|window|remote)\["(\w+)"\] = (backup|options)\.(\w+);', area):
        if obj == 'options' and data['Format'] == 1:
            continue
        groups[target][key] = (data if obj == 'backup' else data['Options'])[attr]
    return result


class PreferenceChecks(unittest.TestCase):
    def test_v1_keeps_new_fields_v2_round_trips_explicit_false_and_zero(self):
        original = {'window': {'sidebar_collapsed': False, 'other': 12}, 'rdp': {'notify_local_task_done': True},
                    'unknown': [7], 'shutdown_after_done': False, 'mcp_port': 32000, 'external_log_keep_files': 3}
        old, new = (fixture_merge(original, data) for data in (V1, V2))
        self.assertEqual(old['window'], dict(original['window'], close_action='ask'))
        self.assertEqual(old['rdp'], dict(original['rdp'], audio_enabled=False, gfx_enabled=True, connect_timeout_seconds=15))
        self.assertEqual(new['rdp'], dict(old['rdp'], notify_on_task_done=True, notify_local_task_done=False,
                                          notify_on_channel_done=True))
        self.assertEqual(new['window'], dict(old['window'], sidebar_collapsed=True, nav_pane_collapsed=False,
                                             channel_events_width=340))
        for value in (old, new):
            self.assertEqual({k: v for k, v in value.items() if k not in ('window', 'rdp')},
                             dict(unknown=[7], shutdown_after_done=False, mcp_port=32000, theme='dark', backdrop='mica',
                                  backdrop_opacity=0, update_channel='stable', update_check_mode='off', external_log_keep_files=1))
        self.assertEqual(original['external_log_keep_files'], 3)

    def test_export_schema_is_closed_and_constructor_defaults_are_not_imported(self):
        records = CONFIG.split('private sealed record PortableOptions(', 1)[1].split('private DisplayBackup SettingsBackupView', 1)[0]
        fields = set(re.findall(r'(?:bool|int|string|PortableOptions[?]) (\w+)', records))
        self.assertEqual(fields, set(V2) | set(EXTRA))
        for field in ('Audio', 'Gfx', 'Opacity', *EXTRA.keys()):
            self.assertRegex(records, r'JsonRequired\] (?:bool|int) ' + field + r'\b')
        for token in ['input.Length is < 1 or > 8192', 'data.Format is not (1 or 2)',
                      'fields.ContainsKey(nameof(DisplayBackup.Options))', 'data.Options == null',
                      'JsonUnmappedMemberHandling.Disallow', 'data.LogKeep is < 1 or > 365',
                      'data.Options?.ChannelEventsWidth is < 0 or > 65535']:
            self.assertIn(token, CONFIG)
        ordered(self, CONFIG, 'private static DisplayBackup ParseBackup', '.ParseObject()', 'JsonSerializer.Deserialize<DisplayBackup>')
        self.assertIn('if (!seen.Add(child.Name))', read('Yomori.App/Services/LegacyQueueSource.cs'))

    def test_no_overwrite_and_compare_before_commit_and_restore(self):
        ordered(self, CONFIG, 'private void WriteNewSettingsBackup', 'ParseBackup(bytes)', 'FileMode.CreateNew',
                'stream.Flush(true)', 'File.Move(temp, path, overwrite: false)', 'if (created) File.Delete(temp)')
        ordered(self, CONFIG, 'private void ImportSettings', 'HoldImportLock()', 'source.Digest != Version',
                'ReadSettingsBackup()', 'selected.Digest != digest', 'WriteNewSettingsBackup(SettingsBackupPath + ".before-"',
                'replacement, source.IsCurrent', 'Reload();', 'Version != published.Digest', 'SettingsBackupView(backup.Format) != backup',
                'source.Bytes!, published.IsCurrent', 'Reload();', 'Version != source.Digest')
        ordered(self, HOST, 'Target: "settings-import"', '!IsTaskEditorPeer(peer)', 'Length: 64', 'c.Name.All(char.IsAsciiHexDigitUpper)',
                '_entries.TryGetValue(c.Operation', 'c.Version != _config.Version', 'c.Revision != revision', 'Save(entry)', '_config.Edit(')
        ordered(self, MODEL, 'ISettingsPage.ImportConfigAsync()', '_session.HasDrafts', 'new("settings-import")',
                'SettingsSame(now)', 'ConfirmHostSettingsAsync', '_session.HasDrafts', 'new("profile", operation, now.Revision, "settings-import", digest')

    def test_changed_source_and_recovery_simulation(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / 'fixture.json'
            def encode(value):
                return json.dumps(value, sort_keys=True).encode()

            def replace_if_current(expected, next_value):
                if sha256(path.read_bytes()).digest() != expected:
                    return False
                temp = path.with_suffix('.tmp')
                temp.write_bytes(next_value)
                temp.replace(path)
                return True

            original = encode(V1)
            published = encode(V2)
            path.write_bytes(original)
            previous = sha256(original).digest()
            after = sha256(published).digest()
            self.assertTrue(replace_if_current(previous, published))
            self.assertFalse(replace_if_current(previous, original))
            self.assertTrue(replace_if_current(after, original))
            self.assertEqual(path.read_bytes(), original)
            external = encode(dict(V2, Theme='system'))
            path.write_bytes(external)
            self.assertFalse(replace_if_current(after, original))
            self.assertEqual(path.read_bytes(), external)

    def test_listener_has_to_start_before_exposing_an_endpoint(self):
        ordered(self, read('Yomori.Host/WorkspaceMcp.cs'), '_listener.Start();', 'state.ListeningMcpPort = port;')
        self.assertIn('ListeningMcpPort = McpMode == "off" ? null : ListeningMcpPort', HOST)
        self.assertIn('Target: "mcp-port" } && McpMode != "off"', HOST)
        self.assertIn('active ? s?.ListeningMcpPort ?? 0 : s?.McpPort', MODEL)
        self.assertIn('SettingsOnline && active && port is >= 1024 and <= 65535', MODEL)
        self.assertIn('now.Profile.Preferences?.ListeningMcpPort == port', MODEL)
        self.assertIn('!string.IsNullOrEmpty(snapshot.Endpoint)', PAGE)
        self.assertIn('WindowVideoSwitch.IsEnabled = !snapshot.Locked', PAGE)
        self.assertIn('WindowVideoFpsBox.IsEnabled = !snapshot.Locked && snapshot.WindowVideoEnabled', PAGE)
        controls = {e.get('{http://schemas.microsoft.com/winfx/2006/xaml}Name'): e for e in
                    ET.parse(SRC / 'Yomori.App/Views/SettingsPage.xaml').iter()}
        self.assertNotEqual(controls['UpdateCheckModeBox'].get('IsEnabled'), 'False')
        self.assertEqual(controls['UpdateCheckModeBox'].get('SelectionChanged'), 'OnUpdateCheckModeChanged')

    def test_notifications_and_shutdown_use_independent_sources(self):
        self.assertIn('LocalTaskNotices => _value.Rdp.NotifyLocalTaskDone', CONFIG)
        self.assertIn('TaskNotices => _value.Rdp.NotifyOnTaskDone', read('Yomori.Infrastructure.Windows/WorkspaceConfiguration.cs'))
        self.assertIn('row.Channel.Length == 0 ? _config.LocalTaskNotices : _config.TaskNotices', HOST)
        self.assertIn('if (_config.ChannelNotices) _inbox.ChannelCompleted', HOST)
        self.assertIn('if (_settings.Notifications) _inbox.Completed', HOST)
        self.assertIn('BeginShutdownCountdown(run)', HOST)
        shutdown = read('Yomori.Host/HostState.Shutdown.cs')
        self.assertIn('preferences.ShutdownDelaySeconds == 0 ? 60', shutdown)
        self.assertIn('!_config.Preferences.ShutdownAfterDone', shutdown)

    def test_conflicting_numbers_require_deliberate_resubmission(self):
        numbers = read('Yomori.App/Views/SettingsPage.NumericInput.cs')
        ordered(self, numbers, 'private void SyncNumberFields()', '_conflictingNumbers.Contains(field)', 'field.Box.Text = value')
        ordered(self, numbers, 'private async void EndNumberEdit', '_numberGeneration != VM.SettingsGeneration',
                'conflict && !explicitSubmit', '_conflictingNumbers.Add(field)', 'VM.SetSettingsDraft("number", true)',
                'return;', 'await field.Commit(value)')
        self.assertIn('explicitSubmit: e.Key == VirtualKey.Enter', numbers)


if __name__ == '__main__':
    unittest.main(verbosity=2)
