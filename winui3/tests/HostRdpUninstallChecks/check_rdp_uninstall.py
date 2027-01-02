"""Read source and simulate the two journals in memory. No system, Host or tool calls."""
from dataclasses import dataclass, replace
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET

SRC = Path(__file__).resolve().parents[2] / 'src'
APP = SRC / 'Yomori.App'
HOST = SRC / 'Yomori.Host'


def read(path):
    return path.read_text(encoding='utf-8-sig')


class Source(unittest.TestCase):
    def ordered(self, text, *parts):
        for part in parts:
            self.assertIn(part, text, msg='Missing or out of order: ' + part)
            text = text.split(part, 1)[1]

    def test_original_buttons_and_explicit_confirmation(self):
        root = ET.parse(APP / 'Views/SettingsPage.xaml')
        buttons = [e.attrib['Content'] for e in root.iter() if e.get('Click') == 'OnRdpUninstall']
        self.assertEqual(['卸载', '确认卸载'], buttons)
        page = read(APP / 'Views/SettingsPage.xaml.cs')
        self.assertNotIn('当前后台尚未提供卸载操作', page)
        self.ordered(page, 'void OnRdpUninstall', 'IsCurrentLoad(generation)', '_rdpBusy || _rdpDetecting',
                     'await ReviewRdpUninstallAsync')
        ui = read(APP / 'Views/SettingsPage.RdpUninstall.cs')
        self.ordered(ui, 'ReferenceEquals(sender, RdpUninstallButton)', 'RdpUninstallConfirmBar.IsOpen = true',
                     'return;', 'RdpUninstallConfirmBar.ActionButton', '!RdpUninstallConfirmBar.IsOpen',
                     'ReferenceEquals(review.Component, component)', 'DefaultButton = ContentDialogButton.Close',
                     'answer != ContentDialogResult.Primary', 'page.UninstallRdpAsync', 'RefreshRdpSectionAsync',
                     'actual?.WrapperState != RdpWrapperState.NotInstalled', 'InfoBarSeverity.Success')
        for forbidden in ('RdpUninstallService.', 'RdpToolRunner.', 'RdpRegistryService.', 'Process.Start', 'MainViewModel'):
            self.assertNotIn(forbidden, ui)

    def test_paired_peer_and_one_use(self):
        dispatch = read(HOST / 'HostState.cs')
        self.ordered(dispatch, 'webReadOnly && !IsWebReadCommand', 'ChannelRequestAsync(request, peer, wait)')
        route = read(HOST / 'HostState.Channels.cs')
        self.ordered(route, '"rdp-uninstall" => ValidRdpUninstall(a)', 'ValidChannelCommand(c)',
                     'request.Epoch != Epoch', 'c.Version != _config.Version', 'c.Revision != _calendar.Revision',
                     'frontend.StartTime.ToFileTimeUtc()', '"Yomori.exe"', 'frontend.HasExited',
                     'PromptRdpUninstallAsync', 'approval.Ticket != c.Instance', 'approval.Peer != peer',
                     'approval.Started != started', 'TimeSpan.FromSeconds(60)', 'approval.Basis != new Command',
                     '_entries.ContainsKey(c.Operation)', '_channelPrompt = null', 'BeginRdpUninstall')
        host = read(HOST / 'HostState.RdpUninstall.cs')
        self.assertIn('action == new ChannelAction("rdp-uninstall", Generation: action.Generation)', host)
        self.ordered(host, 'RdpUninstallBusy => ExitBusy', 'ShutdownPending', '_window != null', '_surfaces.Count != 0',
                     'PromptRdpUninstallAsync', 'if (RdpUninstallBusy)', '_gate.Release()', 'InspectBundledTarget',
                     'await _gate.WaitAsync()', 'if (RdpUninstallBusy)', 'ReadFrontend(peer) != started',
                     'BeginRdpUninstall', 'if (RdpUninstallBusy)', 'approval.Uninstall', '_config.PinCurrent()',
                     'Save(entry)', '_repairOperation = c.Operation', 'Task.Run(() => RunRdpUninstallAsync')
        for forbidden in ('Process.Start', 'RdpToolRunner', 'AllowDownload = true', 'AllowMismatchedUninstaller = true',
                          'result.Summary', 'result.Detail', 'result.Steps'):
            self.assertNotIn(forbidden, host)

    def test_system_lease_and_no_legacy_fallback(self):
        service = read(APP / 'Services/RdpUninstallService.cs')
        self.ordered(service, 'InspectBundledTarget(', 'RdpWrapperState.Installed', 'RdpSystemIntegrity.Check()',
                     'ReadCatalog()', 'catalog.Failed != 0', 'RdpTransactionStatus.Running', 'FindInstallation(',
                     'InstalledByUs: true', 'BackupAclVerified: true', 'LedgerIncomplete: false',
                     'RdpTransactionStatus.Completed', 'RdpRegistryService.IsAllowed', 'ReadPackage().DllSha256',
                     'VerifyInstalledDll(installation)', 'FileAttributes.ReparsePoint', 'Sha256File(manifest)')
        self.ordered(service, 'RdpOperationLock.TryAcquire', 'using (lease)', 'RdpReadOnlyDetector.Detect()',
                     'request.ExpectedBundledTarget is { } expected', 'request.AllowDownload || request.AllowMismatchedUninstaller',
                     'InspectBundledTarget(before) != expected', 'return UninstallBundled(',
                     'RdpTransactionStore.ResolveStale', 'FindUninstallerAsync(')
        self.ordered(service, 'private static RdpOperationResult UninstallBundled', 'File.OpenRead(',
                     'RdpTransactionStore.Begin(RdpTransactionKind.Uninstall', 'transaction.BackupAclVerified',
                     'RdpTransactionStore.BackupIni', 'RdpTransactionStore.TrySaveCritical',
                     'InspectBundledTarget(RdpReadOnlyDetector.Detect(), transaction.Id) != expected',
                     'restoreStarted = true', 'RdpBundledWrapper.Restore', 'RdpWrapperState.NotInstalled')

    def test_acceptance_is_not_completion(self):
        vm = read(APP / 'ViewModels/HostPageModels.Settings.RdpUninstall.cs')
        self.assertEqual(vm.count('"channel-apply"'), 1)
        self.ordered(vm, 'SettingsSame(basis)', 'Current?.Settings.Revision', '"channel-prompt"',
                     'Guid.TryParseExact', 'if (!await confirm())', 'if (!Same() || !Idle())', '"channel-apply"',
                     'accepted.ObjectId != operation.ToString("N")', 'new Command("operation", operation)',
                     'Stage: "rdp-uninstall"', '"rdp-uninstall-completed"', 'await _session.RefreshAsync()',
                     'RdpUninstallOutcome.Completed')
        host = read(HOST / 'HostState.RdpUninstall.cs')
        self.ordered(host, 'RdpTransactionStore.Load(result.TransactionId)', 'RdpTransactionKind.Uninstall',
                     'receipt.Status != RdpTransactionStatus.Completed', 'receipt.BundledInstallationId',
                     'receipt.BundledDllSha256', 'result.Final', 'RdpReadOnlyDetector.Detect()',
                     'actual.WrapperState != RdpWrapperState.NotInstalled', 'ReadNativeServiceDll()', 'return "partial";')
        self.ordered(host, 'RdpUninstallService.UninstallAsync', 'ExpectedBundledTarget = target',
                     'AllowDownload = false', 'AllowMismatchedUninstaller = false', 'VerifyRdpUninstall(result, target)',
                     'if (state == "uncertain") Block()', 'Save(entry with', '_repairOperation = null')

    def test_project_ownership(self):
        self.assertIn('Include="../Yomori.App/Services/RdpUninstallService.cs"', read(HOST / 'Yomori.Host.csproj'))
        self.assertIn('Remove="Services/RdpUninstallService.cs"', read(APP / 'Yomori.App.csproj'))
        shared = read(SRC / 'Yomori.Shared.Windows/Yomori.Shared.Windows.csproj')
        self.assertIn('RdpBundledWrapper.cs', shared)
        self.assertIn('Yomori.RdpWrapper.manifest.json', shared)

    def test_lookup_key_survives_acceptance_and_partial_is_terminal(self):
        commands = read(APP / 'ViewModels/HostSession.Commands.cs')
        self.ordered(commands, 'Endpoint.Journal.Save(pending)', 'await ExchangeAsync(command, epoch, token)',
                     'if (durable && reply.Error == null)', 'new(command.Operation, epoch, true)',
                     'reply.Error?.MayHaveApplied == false) ClearPending()')
        self.assertIn('_pending is { Accepted: true }', read(APP / 'ViewModels/HostSession.cs'))
        self.ordered(read(APP / 'ViewModels/HostSession.Pending.cs'), 'QueryOperationAsync(Guid operation',
                     'if (result.Error == null', 'ClearPending()', 'await RefreshCoreAsync')
        host = read(HOST / 'HostState.RdpUninstall.cs')
        self.ordered(host, 'new Fault("pending", "rdp-uninstall"', 'true));', 'Save(entry)',
                     'return new(id, Position, entry.Error, ObjectId: c.Operation',
                     '"completed" or "partial" ? "rdp-uninstall-" + state', '"completed" or "partial" => null')
        vm = read(APP / 'ViewModels/HostPageModels.Settings.RdpUninstall.cs')
        self.ordered(vm, 'accepted.Error is not { Code: "pending", Stage: "rdp-uninstall", MayHaveApplied: true }',
                     'new Command("operation", operation)', '"rdp-uninstall-partial"', 'RdpUninstallOutcome.Partial')


@dataclass(frozen=True)
class Evidence:
    peer: int = 1
    started: int = 2
    epoch: int = 3
    revision: int = 4
    profile: int = 5
    version: int = 6
    installation: int = 7
    dll: int = 8
    manifest: int = 9
    service: int = 10


class FakeHost:
    def __init__(self):
        self.prompt = Evidence()
        self.journal = {}
        self.restores = 0
        self.blocked = False

    def apply(self, now, *, confirm=True, busy=False, age=1, trusted=True, locked=None, backed_up=None,
              receipt=True, service='native', residual=False, lose_reply=False):
        if not confirm or busy or age >= 60 or self.blocked or not trusted or now != self.prompt:
            return 'rejected'
        self.prompt = None
        self.journal[1] = 'pending'
        if (locked or now) != now or (backed_up or now) != now:
            self.journal[1] = 'rejected'
        else:
            self.restores += 1
            self.blocked = not receipt or service != 'native'
            self.journal[1] = 'uncertain' if self.blocked else 'partial' if residual else 'completed'
        return 'unknown' if lose_reply else self.journal[1]


class Simulations(unittest.TestCase):
    def test_cancel_busy_expiry_and_untrusted(self):
        for kwargs in [dict(confirm=False), dict(busy=True), dict(age=60), dict(trusted=False)]:
            host = FakeHost()
            self.assertEqual('rejected', host.apply(Evidence(), **kwargs))
            self.assertEqual(({}, 0), (host.journal, host.restores))

    def test_replacements_before_apply_and_inside_lease(self):
        for field in Evidence.__dataclass_fields__:
            changed = replace(Evidence(), **{field: 99})
            for stage in ['now', 'locked', 'backed_up']:
                host = FakeHost()
                args = {'now': Evidence(), stage: changed}
                self.assertEqual('rejected', host.apply(**args), (field, stage))
                self.assertEqual(0, host.restores)

    def test_lost_reply_lookup_and_no_duplicate_apply(self):
        for state, args in [('completed', {}), ('partial', dict(residual=True)), ('uncertain', dict(receipt=False))]:
            host = FakeHost()
            self.assertEqual('unknown', host.apply(Evidence(), lose_reply=True, **args))
            self.assertEqual(state, host.journal[1])
            self.assertEqual('rejected', host.apply(Evidence()))
            self.assertEqual(1, host.restores)

    def test_partial_and_uncertain_results(self):
        for kwargs in [dict(service='unknown'), dict(service='third-party'), dict(service='installed'), dict(receipt=False)]:
            host = FakeHost()
            self.assertEqual('uncertain', host.apply(Evidence(), **kwargs))
            self.assertTrue(host.blocked)
        self.assertEqual('partial', FakeHost().apply(Evidence(), residual=True))


if __name__ == '__main__':
    unittest.main()
