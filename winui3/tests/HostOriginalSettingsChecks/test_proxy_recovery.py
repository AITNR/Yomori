"""Offline recovery model and production wiring checks. No app, real files or credential APIs.

Only opaque fixture revisions cross the subprocess boundary. Restarting the Python worker
for each interruption prevents a retained prompt or other process-local state hiding a bug.
"""
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import unittest


SRC = Path(__file__).resolve().parents[2] / 'src'
INFRA = SRC / 'Yomori.Infrastructure.Windows'
APP = SRC / 'Yomori.App'
HOST = SRC / 'Yomori.Host'


def read(path):
    return path.read_text(encoding='utf-8-sig')


def digest(text):
    return hashlib.sha256(text.encode()).hexdigest()


def prepare(before='A', desired='B', same_address=False, absent=False):
    # Comments and spelling verify that compensation restores bytes, not a reserialized document.
    token = '' if absent else '"old"'
    prefix = '\ufeff{ /*untouched*/ ' if absent else '\ufeff{ "Update_Proxy_Url" : '
    suffix = ('', ', ')[not absent] + '"foreign": [1,2,], }'
    new = ('"update_proxy_url":' if absent else '') + ('"old"' if same_address else '"new"') + (',' if absent else '')
    original = prefix + token + suffix
    published = prefix + new + suffix
    prior = [7 if before else 0, before]
    intent = dict(workspace=1, ticket=12, marker=23, staged=32, before=digest(original), after=digest(published),
                  offset=len(prefix), original=token, length=len(new), prior=prior, desired=desired)
    disk = dict(workspace=1, marker=23, file=31, text=original, vault=prior, record=intent)
    return disk, original, published


def proof(disk):
    return [disk['marker'], digest(json.dumps([disk['record'], disk.get('corrupt')], sort_keys=True))]


def classify(disk, *, cleared=False):
    if 'pause' in disk:
        pause = disk['pause']
        if not pause or pause['workspace'] != disk['workspace'] or disk['receipt'] != pause['id']:
            return 'pause-unavailable'
        active = disk['record'] is not None
        evidence = proof(disk) if active else disk.get('archive')
        if evidence != pause['proof'] or active and 'archive' in disk:
            return 'pause-unavailable'
        return 'resume-isolation' if active else 'isolated'
    j = disk['record']
    if j is None:
        return 'clean'
    if disk.get('corrupt') or disk['workspace'] != j['workspace'] or disk['marker'] != j['marker']:
        return 'invalid'
    if disk.get('busy') or disk.get('read_failed') or disk['text'] is None:
        return 'unavailable'
    current = digest(disk['text'])
    if disk['file'] == j['staged'] and current == j['after']:
        if disk['vault'][1] == j['desired']:
            if j['prior'][0] and not j['desired'] and not cleared:
                return 'conflict'
            return 'applied'
        if disk['vault'] == j['prior']:
            return 'rollback' if digest(reverse(disk)) == j['before'] else 'invalid'
    if current == j['before'] and disk['vault'] == j['prior']:
        return 'unchanged'
    return 'conflict'


def reverse(disk):
    j = disk['record']
    left = j['offset']
    return disk['text'][:left] + j['original'] + disk['text'][left + j['length']:]


def manual(disk, action, *, stop=None, change=None, cancel=False, desired='B', same=False, wrong=False):
    # The prompt lives in this process only. Changing an ID without changing bytes, or the
    # reverse, must defeat it. Only simulated storage is carried into the next process.
    state = classify(disk)
    states = {'isolate': {'invalid', 'conflict', 'resume-isolation'}, 'reset': {'isolated'}}
    if state not in states[action] or cancel or wrong:
        return 'refused', disk
    observed = json.dumps(disk, sort_keys=True)
    disk.update(change or {})
    if (json.dumps(disk, sort_keys=True) != observed or disk.get('read_failed') or disk.get('busy') or
            disk['text'] is None or stop == 'before-write'):
        return 'refused', disk
    if action == 'isolate':
        if 'pause' not in disk:
            disk.update(receipt=72, pause=dict(id=72, workspace=disk['workspace'], proof=proof(disk)))
        if stop == 'after-pause' or 'archive' in disk:
            return 'paused', disk
        disk.update(archive=proof(disk), original=disk['record'], record=None)
        return ('paused' if stop == 'after-rename' else 'isolated'), disk
    disk.update(file=61, text=disk['text'] if same else 'explicit-address' if desired else 'explicit-empty')
    if stop in ('after-address', 'reload', 'credential-failed'):
        return 'paused', disk
    disk['vault'] = [10 if desired else 0, desired]
    if stop in ('after-credential', 'verify-failed', 'before-unpause'):
        return 'paused', disk
    del disk['pause'], disk['receipt']
    return 'reset', disk


def resume(disk, *, inspect=False, ticket=None, expected=None, stop=None, change=None, action=None, **options):
    if action:
        return manual(disk, action, stop=stop, change=change, **options)
    state = classify(disk)
    if inspect or state not in {'applied', 'unchanged', 'rollback'}:
        return state, disk
    if ticket is not None and (ticket != disk['record']['ticket'] or expected != state):
        return 'refused', disk
    if state == 'rollback':
        disk.update(change or {})
        if classify(disk) != state or stop == 'before-replace':
            return 'pending', disk
        disk.update(file=33, text=reverse(disk))
        if stop == 'after-replace':
            return 'pending', disk
    final = 'unchanged' if state == 'rollback' else state
    if classify(disk) != final or stop in ('reload', 'delete'):
        return 'pending', disk
    disk['record'] = None
    return state, disk


def restart(*cases):
    request = json.dumps(cases)
    reply = subprocess.run([sys.executable, '-I', '-B', str(Path(__file__).resolve()), '--resume-fixtures'],
                           input=request, text=True, capture_output=True, check=True, timeout=20)
    return json.loads(reply.stdout)


class InterruptedProxyTests(unittest.TestCase):
    def test_fresh_process_before_config_after_config_and_after_vault(self):
        for prior, desired in [('A', 'B'), ('A', ''), ('', 'B'), ('', '')]:
            with self.subTest(prior=prior, desired=desired):
                start, old, new = prepare(prior, desired, absent=not prior)
                pending = dict(start, file=32, text=new)
                written = dict(pending, vault=[8 if desired else 0, desired])
                cases = [dict(start, record=None), start, pending, written]
                results = restart(*[(case, {}) for case in cases])
                ambiguous_clear = bool(prior and not desired)
                want = [('clean', old), ('unchanged', old),
                        ('rollback', old) if prior or desired else ('applied', new),
                        ('conflict' if ambiguous_clear else 'applied', new)]
                for (state, final), case, expected in zip(results, cases, want):
                    self.assertEqual((state, final['text']), expected)
                    self.assertEqual(final['vault'], case['vault'])
                    if state == 'conflict':
                        self.assertEqual(final, case)
                        self.assertEqual(classify(case, cleared=True), 'applied')
                    else:
                        self.assertIsNone(final['record'])
                for (state, _), (original, _) in zip(restart(*[(end, {}) for _, end in results]), results):
                    self.assertEqual(state, 'conflict' if original == 'conflict' else 'clean')

    def test_recovery_itself_interrupted_and_retried(self):
        disk, old, new = prepare()
        disk.update(file=32, text=new)
        attempts = restart(*[(disk, {'stop': step}) for step in ('before-replace', 'after-replace', 'reload', 'delete')])
        for state, held in attempts:
            self.assertEqual(state, 'pending')
            self.assertEqual(held['record'], disk['record'])
        for state, final in restart(*[(held, {}) for _, held in attempts]):
            self.assertIn(state, ('unchanged', 'rollback'))
            self.assertEqual(final['text'], old)
            self.assertIsNone(final['record'])
            self.assertEqual(final['vault'], disk['vault'])

    def test_unknown_or_foreign_state_never_writes(self):
        disk, _, new = prepare()
        disk.update(file=32, text=new)
        cases = [dict(disk, **change) for change in (
            dict(vault=[9, 'A']), dict(vault=[9, 'same-value-foreign-stamp']), dict(vault=[0, '']),
            dict(file=71), dict(text=new + ' '), dict(text=None), dict(read_failed=True), dict(busy=True),
            dict(workspace=4), dict(marker=12), dict(corrupt=True), dict(record=dict(disk['record'], original='x')))]
        for source, (state, final) in zip(cases, restart(*[(case, {}) for case in cases])):
            self.assertIn(state, ('invalid', 'conflict', 'unavailable'))
            self.assertEqual(source, final)

    def test_compensation_rechecks_immediately_before_replace(self):
        disk, _, new = prepare()
        disk.update(file=32, text=new)
        for change in (dict(text='external'), dict(file=41), dict(vault=[8, 'A']), dict(read_failed=True)):
            [(state, held)] = restart((disk, {'change': change}))
            self.assertEqual((state, held), ('pending', dict(disk, **change)))

    def test_inspect_and_wrong_confirmations_preserve_marker(self):
        source, _, new = prepare(same_address=True)
        disk = dict(source, file=32, text=new)
        crashed = dict(disk, vault=[10, 'B'])
        checks = restart((disk, dict(inspect=True)), (disk, dict(ticket=11, expected='rollback')),
                         (crashed, dict(ticket=12, expected='rollback')), (crashed, dict(inspect=True)))
        self.assertEqual(checks, [['rollback', disk], ['refused', disk], ['refused', crashed], ['applied', crashed]])
        [(state, final)] = restart((disk, dict(ticket=12, expected='rollback')))
        self.assertEqual(state, 'rollback')
        self.assertEqual(final['vault'], disk['vault'])
        self.assertIsNone(final['record'])


class ProxyIsolationTests(unittest.TestCase):
    def setUp(self):
        disk, _, new = prepare()
        self.disk = dict(disk, file=32, text=new, vault=[9, 'A'])

    def test_cancel_substitution_and_unavailable_never_isolate(self):
        for disk in (self.disk, dict(self.disk, corrupt=True)):
            changes = [dict(marker=42), dict(file=53), dict(vault=[10, 'A']), dict(text='foreign'),
                       dict(record=dict(disk['record'], ticket=17)), dict(read_failed=True), dict(text=None)]
            options = [dict(cancel=True), dict(wrong=True)] + [dict(change=c) for c in changes]
            for opt, (result, held) in zip(options, restart(*[(disk, dict(action='isolate', **x)) for x in options])):
                self.assertEqual((result, held), ('refused', dict(disk, **opt.get('change', {}))))

    def test_crash_before_and_after_each_isolation_step(self):
        for disk in (self.disk, dict(self.disk, corrupt=True)):
            cases = restart(*[(disk, dict(action='isolate', stop=step)) for step in
                              ('before-write', 'after-pause', 'after-rename', None)])
            results = restart(*[(held, {}) for _, held in cases])
            self.assertEqual([state for state, _ in results], [classify(disk), 'resume-isolation', 'isolated', 'isolated'])
            for (_, before), (_, after) in zip(cases, results):
                self.assertEqual(before, after)
                self.assertEqual((after['text'], after['vault']), (disk['text'], disk['vault']))
            interrupted = results[1][1]
            cancelled, resumed = restart((interrupted, dict(action='isolate', cancel=True)),
                                         (interrupted, dict(action='isolate')))
            self.assertEqual(cancelled, ['refused', interrupted])
            self.assertEqual(resumed[1], results[3][1])
            self.assertEqual(resumed[1]['original'], disk['record'])
            self.assertEqual(resumed[1]['archive'], proof(disk))

    def test_foreign_or_broken_receipt_and_archive_remain_blocked(self):
        (_, partial), (_, done) = restart((self.disk, dict(action='isolate', stop='after-pause')),
                                         (self.disk, dict(action='isolate')))
        cases = [dict(partial, archive='occupied'), dict(partial, marker=82), dict(done, receipt=74),
                 dict(done, archive=None), dict(done, archive=[23, 'changed']), dict(done, pause=None),
                 dict(done, workspace=2), dict(done, record=self.disk['record'])]
        for original, (state, held) in zip(cases, restart(*[(case, {}) for case in cases])):
            self.assertEqual((state, held), ('pause-unavailable', original))
        for action in ('isolate', 'reset'):
            for original, (state, held) in zip(cases, restart(*[(case, dict(action=action)) for case in cases])):
                self.assertEqual((state, held), ('refused', original))

    def test_reset_has_own_consent_and_no_restart_replay(self):
        [(_, paused)] = restart((self.disk, dict(action='isolate')))
        cancelled, wrong, old = restart((paused, dict(action='reset', cancel=True)),
                                        (paused, dict(action='reset', wrong=True)), (paused, dict(action='isolate')))
        self.assertEqual([cancelled, wrong, old], [['refused', paused]] * 3)
        changes = [dict(file=44), dict(vault=[15, 'A']), dict(text='external'), dict(receipt=3),
                   dict(archive='substituted'), dict(read_failed=True), dict(text=None)]
        for change, (state, held) in zip(changes, restart(*[(paused, dict(action='reset', change=c)) for c in changes])):
            self.assertEqual((state, held), ('refused', dict(paused, **change)))
        stages = ('before-write', 'after-address', 'reload', 'credential-failed', 'after-credential',
                  'verify-failed', 'before-unpause')
        failures = restart(*[(paused, dict(action='reset', stop=step)) for step in stages])
        for (_, held), (state, after) in zip(failures, restart(*[(held, {}) for _, held in failures])):
            self.assertEqual((state, after), ('isolated', held))
            self.assertEqual(after['archive'], paused['archive'])
        other = dict(paused, text='other-preference')
        self.assertEqual(restart((other, {})), [['isolated', other]])
        same, clear = restart((paused, dict(action='reset', same=True)), (paused, dict(action='reset', desired='')))
        self.assertEqual(same[1]['text'], paused['text'])
        self.assertEqual(clear[1]['vault'], [0, ''])
        for state, disk in restart((same[1], {}), (clear[1], {})):
            self.assertEqual(state, 'clean')
            self.assertEqual(disk['archive'], paused['archive'])

    def test_generation_cache_and_inflight_bodies(self):
        class Generation:
            def __init__(self):
                self.cache, self.revoked = {}, False

            def get(self, route):
                if self.revoked:
                    raise RuntimeError
                return self.cache.setdefault(route, object())

            def stream(self, client):
                for phase in ('send', 'headers', 'body', 'publish'):
                    if self.revoked or client not in self.cache.values():
                        raise RuntimeError
                    yield phase

            def revoke(self):
                self.revoked = True
                self.cache.clear()

        regular = Generation()
        ordinary = regular.get('same')
        for route in ('system', 'direct', 'custom'):
            for count in (0, 1, 2, 3):
                old = Generation()
                client = old.get(route)
                self.assertIs(client, old.get(route))
                body = old.stream(client)
                for _ in range(count):
                    next(body)
                old.revoke()
                new = Generation()
                self.assertIsNot(client, new.get(route))
                self.assertFalse(old.cache)
                with self.assertRaises(RuntimeError):
                    next(body)
                with self.assertRaises(RuntimeError):
                    old.get(route)
                self.assertIs(ordinary, regular.get('same'))


class ProxyWiringTests(unittest.TestCase):
    def test_isolation_and_reset_bindings(self):
        isolation = read(INFRA / 'WorkspaceConfiguration.ProxyIsolation.cs')
        journal = read(INFRA / 'ProxySettingsJournal.cs')
        change = read(INFRA / 'WorkspaceConfiguration.Proxy.cs')
        recovery = read(INFRA / 'WorkspaceConfiguration.ProxyRecovery.cs')
        host = read(HOST / 'HostState.Settings.cs')
        view = read(APP / 'Views/SettingsPage.ProxyRecovery.cs')
        for token in ('original != approval.Marker', 'VerifyProxyObservation(approval, pin)',
                      'saved != approval.Receipt', 'pause.Original', 'receipt.Original != Evidence.Capture(marker)'):
            self.assertIn(token, isolation)
        self.assertLess(isolation.index('.Publish(ProxyPause)'), isolation.index('ProxySettingsJournal.Rename(marker,'))
        for token in ('File.Delete', 'DeleteSecret(', 'WriteStampedSecret(', 'Complete(marker)', 'Reload()'):
            self.assertNotIn(token, isolation)
        self.assertIn('replacePinnedConfig ? replace | posix : 0', journal)
        self.assertIn('pause.ReceiptId != Workspace.ProxyFileId(file)', journal)
        boot = recovery.split('private void RecoverProxyOnOpen()', 1)[1]
        self.assertLess(boot.index('Exists(ProxyPause)'), boot.index('ResolveProxy(null'))
        self.assertIn('journal.PriorRevision != 0 && !cleared', recovery)
        self.assertIn('requireExisting: true', change)
        reset = change.split('private bool PublishProxy', 1)[1]
        steps = ['VerifyProxyArchive(pause, approval)', 'RevokeProxyNetwork()', 'if (!reset)', 'journal.Publish(ProxyMarker)',
                 'VerifyProxyObservation(approval, before)', 'Rename(staged, config', 'Reload();', '!PriorMatches(saved)',
                 'WriteStampedSecret(', 'ProxyEvidence(saved, pin, cleared)', 'Complete(pause)', '_proxyPaused = false']
        at = 0
        for token in steps:
            at = reset.index(token, at) + len(token)
        for token in ('approval.Target != c.Target', 'approval.Id != c.Instance', 'approval.Save != c.Enabled',
                      '_settingsPrompt = null;', 'TimeSpan.FromSeconds(60)', 'wait.ThrowIfCancellationRequested()'):
            self.assertLess(host.index(token), host.index('_config.IsolateProxy('))
        self.assertIn('"proxy-reset" => _config.PrepareProxyIsolation(ticket, reset: true)', host)
        self.assertIn('Click="OnResetProxy"', read(APP / 'Views/SettingsPage.xaml'))
        self.assertIn('await VM.ResetProxyAsync(InputAsync', view)
        self.assertIn('DefaultButton = ContentDialogButton.Close', view)

    def test_revoked_clients_and_response_bodies(self):
        service = read(APP / 'Services/UpdateService.cs')
        scripts = read(APP / 'Services/ScriptAdaptationUpdates.cs')
        self.assertLess(service.index('host?.Check();'), service.index('cache.TryGetValue(key'))
        for token in ('host?.Cache ?? Clients', 'client.Dispose()', 'Cache.Clear()', 'host.Check();',
                      'new HostContent(response.Content, host.Revoked)', 'revoked.Register(', '_registration.Dispose()',
                      'CreateLinkedTokenSource(cancellationToken, network.Revoked)', 'cancellationToken = lifetime.Token'):
            self.assertIn(token, service)
        self.assertEqual(scripts.count('CreateLinkedTokenSource(stop, network.Revoked)'), 2)
        self.assertEqual(scripts.count('ReadBoundedAsync(stream, budget.Token)'), 2)
        self.assertIn('stream.ReadAsync(chunk.AsMemory(), token)', scripts)
        self.assertIn('CancellationToken Revoked => default;', read(SRC.parent / 'tests/RunnerMemoryChecks/TestStubs.cs'))

    def test_write_ahead_and_credential_scope(self):
        change = read(INFRA / 'WorkspaceConfiguration.Proxy.cs')
        journal = read(INFRA / 'ProxySettingsJournal.cs')
        fields = journal.split('record ProxySettingsJournal(', 1)[1].split(')', 1)[0]
        for banned in ('Password', 'UserName', 'Credential', 'ConfigPath', 'ConfigBytes', 'Secret'):
            self.assertNotIn(banned, fields)
        for token in ('CryptProtectData(ref input', 'CryptUnprotectData(ref input', 'CryptographicOperations.ZeroMemory',
                      'j.MarkerId != Workspace.ProxyFileId(file)', 'j.WorkspaceId != workspace', 'j.Ticket == Guid.Empty',
                      'FileAttributes.ReparsePoint', 'SetFileInformationByHandle(marker.SafeFileHandle'):
            self.assertIn(token, journal)
        self.assertLess(journal.index('output.Flush(true)'), journal.index('File.Move(temp, path, overwrite: false)'))
        for token in ('HostWorkspaces/{_id:N}/Update/ProxyPassword', 'ReadStampedSecret(', 'ProxyProof(key, user, password, stamp',
                      'prior.Password.Length != 0', 'JsonSerializer.SerializeToUtf8Bytes(stored)', 'IncrementalHash.CreateHMAC',
                      'ReadProxyProof(approval.Key, approval.Ticket) != (approval.Revision, approval.Proof)',
                      'Workspace.ProxyFileId(pin) != publishedId', 'PriorMatches(saved)'):
            self.assertIn(token, change)
        self.assertNotIn('JsonSerializer.SerializeToUtf8Bytes(root)', change)
        self.assertNotIn('root["update_proxy_url"] =', read(INFRA / 'WorkspaceConfiguration.Settings.cs'))

    def test_boot_and_all_network_readers_are_guarded(self):
        config = read(INFRA / 'WorkspaceConfiguration.cs')
        self.assertLess(config.index('RecoverProxyOnOpen();'), config.index('_manager.LoadForWorkspace()'))
        self.assertIn('_proxyPending ? _manager.LoadExisting()', config)
        network = config.split('internal UpdateNetworkSettings Network', 1)[1].split('public bool AnalyzeHistory', 1)[0]
        steps = ['RequireProxyReady();', 'CheckCurrent();', 'UpdateNetworkSettings.FromConfig(_value)',
                 'new UpdateService.HostNetwork(RequireProxyReady)']
        self.assertEqual([network.index(x) for x in steps], sorted(network.index(x) for x in steps))
        self.assertIn('RequireProxyReady();', config.split('public void CheckCurrent()', 1)[1].split('}', 1)[0])
        self.assertIn('WizardNetwork => Network', read(INFRA / 'WorkspaceConfiguration.Wizard.cs'))
        self.assertIn('var network = config.Network;', read(INFRA / 'WorkspacePackages.cs'))
        self.assertIn('NetworkClient(Network,', read(INFRA / 'WorkspaceConfiguration.Settings.cs'))
        self.assertIn('_config.WizardNetwork', read(HOST / 'HostState.ScriptAdaptations.cs'))

    def test_status_is_read_only_and_recovery_is_confirmed(self):
        host = read(HOST / 'HostState.Settings.cs')
        logic = read(INFRA / 'WorkspaceConfiguration.ProxyRecovery.cs')
        inspect = logic.split('public string InspectProxyRecovery', 1)[1].split('private void RecoverProxyOnOpen', 1)[0]
        for token in ('HoldProxyLock(', 'ResolveProxy(', 'Complete(', 'LoadExisting(', 'Write(', 'File.Delete('):
            self.assertNotIn(token, inspect)
        self.assertLess(host.index('frontend.MainModule'), host.index('_config.InspectProxyRecovery(out _)'))
        self.assertLess(host.index('_config.InspectProxyRecovery(out _)'), host.index('_config.CheckCurrent();'))
        for token in ('request.Epoch != Epoch', 'approval.Peer != peer', 'approval.Started != started',
                      '_settingsPrompt = null;', 'value != approval.RecoveryState', 'approval.RecoveryTicket == Guid.Empty'):
            self.assertLess(host.index(token), host.index('_config.ConfirmProxyRecovery('))
        self.assertIn('journal.Ticket != ticket', logic)
        self.assertIn('expected != null && result != expected', logic)
        self.assertIn('current.Digest == journal.After && Workspace.ProxyFileId(pin) == journal.PublishedId', logic)
        self.assertIn('original.Digest != journal.Before', logic)
        for token in ('WriteStampedSecret(', 'DeleteSecret(', 'UpdateProxySecretStore.', 'WriteSecret('):
            self.assertNotIn(token, logic)
        self.assertIn('{ Method: "settings-usage", Target: "proxy-recovery" }', read(APP / 'ViewModels/HostSession.Commands.cs'))
        ui = read(APP / 'ViewModels/HostPageModels.Settings.ProxyRecovery.cs')
        self.assertLess(ui.index('"settings-usage"'), ui.index('ConfirmSettingsRequestAsync('))
        self.assertNotIn('reply.Error.Message', ui)
        self.assertIn('Click="OnCheckProxyRecovery"', read(APP / 'Views/SettingsPage.xaml'))


if __name__ == '__main__':
    if sys.argv[1:] == ['--resume-fixtures']:
        print(json.dumps([resume(disk, **opts) for disk, opts in json.load(sys.stdin)]))
    else:
        unittest.main()
