"""Source checks and isolated decision simulations. Does not start Host or touch production data."""
import hashlib
import json
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2] / 'src'
APP = ROOT / 'Yomori.App'

def read(path):
    return path.read_text(encoding='utf-8-sig')

HOST = read(ROOT / 'Yomori.Host/HostState.cs')
OPERATIONS = read(ROOT / 'Yomori.Host/HostState.Settings.cs')
GRANTS = read(ROOT / 'Yomori.Host/HostState.ProgramApprovals.cs')
WORKSPACE = read(ROOT / 'Yomori.Infrastructure.Windows/Workspace.cs')
CONFIG = read(ROOT / 'Yomori.Infrastructure.Windows/WorkspaceConfiguration.Settings.cs')
UI = '\n'.join(read(f) for f in (APP / 'Views').glob('SettingsPage*.cs') if 'Workspace' not in f.name)
MODEL = '\n'.join(read(f) for f in (APP / 'ViewModels').glob('HostPageModels.Settings*.cs'))

class SettingsChecks(unittest.TestCase):
    def test_window_defaults(self):
        window = read(APP / 'Models/WindowConfig.cs')
        self.assertIn('_closeAction = CloseActionAsk', window)
        self.assertIn('CloseActionUi => CloseActionUi', window)
        factory = read(APP / 'Services/ConfigManager.cs').split('private static AppConfig CreateDefaultConfig()', 1)[1]
        self.assertIn('CloseAction = WindowConfig.CloseActionUi', factory.split('};', 1)[0])
        choices = read(APP / 'Models/CloseDecision.cs')
        for key, outcome in [('Exit','Exit'), ('Ui','ExitUi'), ('Tray','HideToTray')]:
            self.assertIn(f'CloseAction{key} => CloseOutcome.{outcome}', choices)

    def test_original_xaml_events(self):
        root = ET.parse(APP / 'Views/SettingsPage.xaml').getroot()
        handlers = {v for node in root.iter() for k,v in node.attrib.items() if k in {
            'Toggled','Click','SelectionChanged','Loaded','ValueChanged','LostFocus','TextChanged'}}
        self.assertGreater(len(handlers), 20)
        for method in handlers:
            self.assertRegex(UI, r'\b' + re.escape(method) + r'\s*\(')
        for call in ['InitializeLanSettings(LanSection)', 'AddLanGrantOptions(panel, boxes)', 'RememberLanGrants(now, grants)']:
            self.assertIn(call, UI + MODEL)

    def test_async_contracts(self):
        body = read(APP / 'ViewModels/SettingsPageContracts.cs').split('// Explicit bindings retained')[0]
        for interface, members in re.findall(r'interface (I\w+)[^\{]*\{(.*?)\n\}', body, re.S):
            for name in re.findall(r'\b(\w+)\s*(?:\(|\{ get;|;\s*$)', members, re.M):
                if name in ('get', 'set'): continue
                self.assertIn(f'{interface}.{name}', MODEL)
        for forbidden in ['App.ViewModel', 'new MainViewModel', 'AppPaths.', 'MirrorChyanUpdate.ReadCdk(',
                          'SettingsNetworkCommands.', 'RdpUnlockService.', 'RdpUninstallService.', '.GetAwaiter().GetResult()']:
            self.assertNotIn(forbidden, UI + MODEL)
        self.assertIn('basis.Settings.Revision', MODEL)
        self.assertIn('command.ExpectedRevision == _settingsGeneration', MODEL)
        self.assertIn('SendForEpochAsync', MODEL)
        self.assertIn('HostSession.ValidateGrants', MODEL)
        self.assertIn('_session.LaunchedEpoch != now.Position.Epoch', MODEL)

    def test_credentials(self):
        self.assertNotIn('Save(entry', OPERATIONS)
        for token in ['request.Epoch != Epoch', 'c.Version != _config.Version', 'c.Revision != _calendar.Revision',
                      'approval.Peer != peer', 'approval.Started != started', '_settingsPrompt = null',
                      'TimeSpan.FromSeconds(60)', 'ReadSecretWithStatus', 'CredentialReadStatus.Missing => "empty"']:
            self.assertIn(token, OPERATIONS)
        self.assertIn('mirror-credential-prompt', MODEL)
        self.assertIn('MirrorCredential: value', MODEL)
        self.assertNotIn('MirrorCredential: value', HOST)
        self.assertNotIn('Exception error', OPERATIONS)

    def test_layout_limit(self):
        self.assertIn('Length: > 0 and <= 12000', CONFIG)
        self.assertIn('"window-layout"', HOST)
        self.assertIn('JsonUnmappedMemberHandling.Disallow', CONFIG)
        self.assertIn('w.SurfaceLayoutRatios.Any', CONFIG)
        self.assertIn('w.SurfaceSlotOrder.Distinct', CONFIG)
        value = dict(SurfaceSlotOrder=[f'c{x:03}' for x in range(256)],
                     SurfaceLayoutRatios={f'r{x:03}':0.5 for x in range(256)}, WallpaperPath='')
        def length(): return len(json.dumps(value, separators=(',',':')))
        self.assertLess(length(), 12000)
        value['SurfaceSlotOrder'] = ['c' * 48 + str(x) for x in range(256)]
        self.assertGreater(length(), 12000)

    def test_approval_is_closed_by_default(self):
        self.assertNotIn('workspace.AuthorizeInstalledPrograms()', HOST)
        self.assertIn('_approvedProgramCount > 0', HOST)
        self.assertIn('自动计划暂停', HOST)
        for token in ['item.Task.Subtasks', 'doc.Bindings', 'binding.TargetKey ==', 'MigrationStorage.Seal(',
                      'MigrationStorage.Read<ProgramManifest>', 'File.Delete(path)', 'manifest.Revision != _calendar.Revision',
                      'manifest.Version != _config.Version', 'manifest.Local != local', 'manifest.Agent != agent',
                      'manifest.Expires <= now', 'Workspace.InspectProgram(image.Path) != image']:
            self.assertIn(token, GRANTS)
        self.assertLess(GRANTS.index('File.Delete(path)'), GRANTS.index('AuthorizeInstalledPrograms('))
        for token in ['ReadProgramIdentity(image) != approval','FileShare.Read','SHA256.HashData(image)',
                      'Identity(image) != Identity(current)', 'info.Links != 1', 'ExternalProgramKey(path)']:
            self.assertIn(token, WORKSPACE)

    def test_replacement_simulation(self):
        def image(path, identity, data):
            return path, identity, len(data), hashlib.sha256(data).hexdigest()
        accepted = image('one.exe', 1, b'a')
        for candidate in [image('two.exe',1,b'a'), image('one.exe',2,b'a'), image('one.exe',1,b'b')]:
            self.assertNotIn(candidate, {accepted})
        self.assertEqual({accepted}.intersection([accepted, image('added.exe',3,b'a')]), {accepted})

if __name__ == '__main__':
    unittest.main(verbosity=2)
