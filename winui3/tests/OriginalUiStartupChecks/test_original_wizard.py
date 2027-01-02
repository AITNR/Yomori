"""Offline wiring and admission checks. No Windows changes, executables or user data."""
from pathlib import Path
import re
import sys
import unittest
import xml.etree.ElementTree as ET

TESTS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TESTS))
from _csharp_checks import method, read_csharp

SRC = TESTS.parent / 'src'
APP = SRC / 'Yomori.App'
HOST = SRC / 'Yomori.Host'


class OriginalWizard(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.host = read_csharp(HOST / 'HostState.Wizard.cs')
        cls.state = read_csharp(HOST / 'HostState.cs')
        cls.channels = read_csharp(HOST / 'HostState.Channels.cs')
        cls.page = read_csharp(APP / 'ViewModels/HostPageModels.Wizard.cs')
        cls.controller = read_csharp(APP / 'Views/InitWizardController.cs')
        cls.dialog = read_csharp(APP / 'Views/InitWizardDialog.xaml.cs')

    def ordered(self, body, *fragments):
        cursor = 0
        for fragment in fragments:
            pos = body.find(fragment, cursor)
            self.assertGreaterEqual(pos, 0, fragment)
            cursor = pos + len(fragment)

    def test_real_dialog_event_and_name_binding(self):
        root = ET.parse(APP / 'Views/InitWizardDialog.xaml')
        names, events = set(), set()
        for element in root.iter():
            for k, v in element.attrib.items():
                if k.endswith('}Name'):
                    self.assertNotIn(v, names)
                    names.add(v)
                if k in ('Click', 'Toggled', 'Checked', 'Unchecked'):
                    events.add(v)
                    self.assertRegex(self.dialog, rf'void {v}\(object sender, RoutedEventArgs e\)')
        self.assertTrue({'RdpChangeConfirm', 'PrivacyConsentCheckBox', 'HostRightsText', 'ScheduleText'} <= names)
        self.assertTrue({'OnNextClick', 'OnFinishClick', 'OnSubmitIniClick', 'OnExitClick'} <= events)
        self.assertIn('public void Start(bool replay = false)', self.dialog)
        self.assertIn('dialog.Start(replay: true)', read_csharp(APP / 'Views/SettingsPage.xaml.cs'))
        self.assertNotIn('McpServer', read_csharp(APP / 'App.xaml.cs'))

    def test_no_frontend_execution_or_legacy_marker(self):
        for forbidden in ('RdpUnlockService', 'RdpReadOnlyDetector', 'RdpSystemIntegrity', 'InitWizardState',
                          'Application.Current.Exit', 'MarkCompleted(', 'AppConfig', 'TrySetTelemetryUpload'):
            self.assertNotIn(forbidden, self.dialog + self.controller + self.page)
        self.assertNotIn('RunSetupAsync', method(self.dialog, 'Start'))
        self.ordered(method(self.dialog, 'OnNextClick'), '_privacyPolicyLoaded', 'controller.ChooseAsync',
                     'RdpChangeConfirm.IsOn', 'await RunSetupAsync(null)')
        self.assertIn('UploadChoice == upload', self.page)
        self.assertIn('RdpChangeConfirm.IsOn = false', method(self.dialog, 'OnRetryClick'))

    def test_apply_ticket_and_private_supplement(self):
        self.ordered(self.channels, 'ValidChannelCommand(c)', 'WizardTargetValid(c, peer, started)',
                     '_channelPrompt is not', 'approval.Ticket != c.Instance', 'approval.Peer != peer',
                     'approval.Started != started', 'Ini = null', '_channelPrompt = null', 'BeginWizard(id, c, peer, started)')
        self.assertIn('a != new ChannelAction("wizard-setup", Supplement: a.Supplement)', self.host)
        self.assertIn('s.Ini is { Length: > 0 and <= 65536 } : s.Ini == null', self.host)
        begin = method(self.host, 'BeginWizard')
        self.ordered(begin, 'new Entry(new Command("channel-apply"', 'Save(entry)', '_repairOperation = c.Operation',
                     'Task.Run(', 'WizardReply(id, job)')
        self.assertNotIn('Supplement', begin.partition('new Entry(')[2].partition('Save(entry)')[0])
        self.assertEqual(self.page.count('new Command("channel-apply"'), 1)

    def test_execute_only_after_checks_and_recheck_before_success(self):
        run = method(self.host, 'CheckWizardAsync')
        self.ordered(run, 'RdpSystemIntegrity.Check(', 'RdpReadOnlyDetector.Detect(', 'if (initial.AllPass)',
                     'initial.MatchesIniTarget(previous)', 'RdpIniMerge.ValidateSubmitted(',
                     'ct.ThrowIfCancellationRequested()', 'RdpUnlockService.ApplyManualIniAsync(',
                     'RdpUnlockService.UnlockAsync(', 'ExpectedIniTarget = previous',
                     'RdpReadOnlyDetector.Detect(', 'if (final.AllPass)', '"ready"')
        self.assertNotIn('result.Success', run)
        self.assertIn('job.Operation == s.Previous', self.host)
        self.assertIn('target.TermsrvVersion == s.Version', self.host)

    def test_cancel_and_stale_peer(self):
        self.assertIn('_controller?.Dispose()', self.dialog)
        self.assertIn('_lifetime.Cancel()', self.controller)
        self.ordered(self.page, 'await Task.Delay(500, cancellationToken)', '"wizard-status"', 'finally',
                     'if (!terminal)', '"wizard-cancel", Instance: operation')
        self.ordered(method(self.host, 'WizardControlAsync'), 'IsTaskEditorPeer(peer)', 'request.Epoch != Epoch',
                     'job.Peer != peer', 'job.Operation != c.Instance', 'owner.StartTime.ToFileTimeUtc() != job.Started',
                     '"wizard-cancel"', 'job.Stop.Cancel()', 'job.Stop.CancelAfter(')
        self.ordered(method(self.host, 'RunWizardAsync'), 'ct.IsCancellationRequested', 'result = cancelled',
                     'job.Progress = result', 'finally', '_repairOperation = null', 'job.Stop.Dispose()')

    def test_control_acknowledges_only_calendar(self):
        write = method(self.state, 'Write')
        self.ordered(write, 'automatic || web != null', 'c.Instance == Guid.Empty ? !PairedControl(peer) : !IsTaskEditorPeer(peer)',
                     '_entries.TryGetValue', '!CanCompleteWizard(c, peer)', 'case "complete-wizard":',
                     'c.Enabled != true', '"automatic" : "manual"', '_config.CompleteWizard(')
        paired = method(self.host, 'PairedControl')
        self.ordered(paired, 'peer <= 0', 'Process.GetProcessById', '"client", "Yomori.Control.exe"',
                     '!owner.HasExited', 'owner.MainModule?.FileName', 'FileAttributes.ReparsePoint', 'catch { return false; }')
        ack = method(self.host, 'CanCompleteWizard').partition('if (_wizardJob')[0]
        self.assertIn('return PairedControl(peer) && c == new Command("complete-wizard"', ack)
        self.assertNotIn('BeginWizard', ack)
        self.assertNotIn('RdpUnlock', ack)
        self.assertIn('webReadOnly && !IsWebReadCommand', self.state)

    def test_desktop_no_receipt_no_success(self):
        admission = method(self.host, 'CanCompleteWizard')
        self.ordered(admission, 'Progress.State: "ready"', 'job.Operation != c.Instance', 'job.Peer != peer',
                     'job.Version != c.Version', 'job.Revision != c.Revision', 'TimeSpan.FromMinutes(10)',
                     '!IsTaskEditorPeer(peer)', 'owner.StartTime.ToFileTimeUtc() == job.Started')
        self.ordered(self.page, '"complete-wizard"', 'basis.Automatic ? "automatic" : "manual"', 'Instance: setup',
                     'reply.Error == null', 'now.Profile?.Policy?.WizardPending == false')
        self.ordered(method(self.dialog, 'OnFinishClick'), 'if (_replay) { Hide(); return; }',
                     'await controller.CompleteAsync()', 'if (!confirmed)', 'return;', 'Completed?.Invoke()')


if __name__ == '__main__':
    unittest.main()
