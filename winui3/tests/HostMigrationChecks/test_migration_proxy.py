"""Offline migration boundary checks. All virtual files are just names and opaque IDs."""
import re
import unittest
from pathlib import Path


SRC = Path(__file__).resolve().parents[2] / 'src'


def host(part):
    return (SRC / 'Yomori.Host' / f'HostMigration{part}.cs').read_text(encoding='utf-8-sig')


def ordered(case, body, *tokens):
    offset = 0
    for token in tokens:
        index = body.find(token, offset)
        case.assertNotEqual(index, -1, token)
        offset = index + len(token)


CONFIG = 'config.json'
PENDING = CONFIG + '.proxy.pending'
PAUSED = CONFIG + '.proxy.paused'
ACTIVE = (PENDING, PAUSED)
INERT = (PAUSED + '.isolated.' + 'a' * 32, PENDING + '.' + 'b' * 32 + '.tmp',
         PAUSED + '.' + 'c' * 32 + '.tmp')


def stamp(files, include_proxy=True):
    names = (CONFIG, *ACTIVE) if include_proxy else (CONFIG,)
    return tuple((key, files[key]) for key in names if key in files)


def decide(files, action):
    if CONFIG not in files:
        return 'repair' if stamp(files) else 'new'
    if action == 'attach':
        return 'original'
    if any(key in files for key in ACTIVE):
        return 'blocked'
    return 'allowed'


def withdraw(files, original, *, in_place):
    return stamp(files) == original or (in_place and stamp(files, False) == original)


def may_switch(roots, bound, owner, target):
    return all(not set(roots.get(source, ())).intersection(ACTIVE) for source in {bound, owner} - {None, target})


class ProxyMigrationScenarios(unittest.TestCase):
    def test_prior_binding_or_owner_cannot_be_stranded_by_an_existing_clean_target(self):
        for name in ACTIVE:
            roots = {'A': {CONFIG: 1, name: 2}, 'B': {CONFIG: 3}}
            for bound, owner in [('A', None), ('A', 'A'), (None, 'A'), ('B', 'A')]:
                with self.subTest(name=name, bound=bound, owner=owner):
                    self.assertFalse(may_switch(roots, bound, owner, 'B'))
                    self.assertFalse(may_switch(roots, bound, owner, 'new'))
                    self.assertTrue(may_switch(roots, bound, owner, 'A'))
            self.assertTrue(withdraw(roots['A'], stamp({CONFIG: 1}), in_place=True))
            self.assertTrue(may_switch(roots, 'B', 'B', 'B'))
            del roots['A'][name]
            roots['A'][INERT[0]] = 2
            self.assertTrue(may_switch(roots, 'A', 'A', 'B'))

    def test_active_and_unreadable_markers_preserve_original_only(self):
        for names in ((PENDING,), (PAUSED,), ACTIVE):
            for state in ('sealed', 'corrupt', 'zero-length', 'locked', 'reparse', 'access-denied'):
                with self.subTest(names=names, state=state):
                    files = {CONFIG: 1, **dict.fromkeys(names, state)}
                    before = files.copy()
                    for action in ('legacy-copy', 'replace', 'monolith', 'paired'):
                        self.assertEqual(decide(files, action), 'blocked')
                    self.assertEqual(decide(files, 'attach'), 'original')
                    self.assertEqual(files, before)

    def test_interrupted_isolation_and_reset_never_release_early(self):
        files = {CONFIG: 1, PENDING: 2}
        for changes in ({}, {PAUSED: 3}, {INERT[0]: 2, PENDING: None},
                        {PENDING: 4, CONFIG: 5}, {PENDING: None}):
            files.update(changes)
            files = {key: value for key, value in files.items() if value is not None}
            self.assertEqual(decide(files.copy(), 'paired'), 'blocked')
            self.assertEqual(decide(files.copy(), 'attach'), 'original')
        del files[PAUSED]
        self.assertEqual(decide(files, 'paired'), 'allowed')
        self.assertIn(INERT[0], files)

    def test_marker_only_never_initializes_and_inert_files_do_not_migrate(self):
        for name in ACTIVE:
            self.assertEqual(decide({name: 1}, 'legacy-copy'), 'repair')
        files = {CONFIG: 1, **dict.fromkeys(INERT, 2)}
        self.assertEqual(decide(files, 'legacy-copy'), 'allowed')
        self.assertEqual(dict(stamp(files)), {CONFIG: 1})
        self.assertEqual(decide(files, 'monolith'), 'allowed')

    def test_changed_marker_invalidates_preview_but_original_can_withdraw(self):
        for name in ACTIVE:
            files = {CONFIG: 1}
            old = stamp(files)
            files[name] = ('new-id', 'same-bytes')
            self.assertNotEqual(stamp(files), old)
            self.assertTrue(withdraw(files, old, in_place=True))
            self.assertFalse(withdraw(files, old, in_place=False))
            restricted = stamp(files)
            for replacement in (('other-id', 'same-bytes'), ('new-id', 'changed-bytes')):
                files[name] = replacement
                self.assertFalse(withdraw(files, restricted, in_place=True))
            del files[name]
            self.assertFalse(withdraw(files, restricted, in_place=True))
            files.update({CONFIG: 9, name: 'new'})
            self.assertFalse(withdraw(files, old, in_place=True))


class ProxyMigrationWiring(unittest.TestCase):
    def test_exact_names_match_writer_no_credential_or_archive_processing(self):
        proxy = host('Proxy')
        writer = SRC / 'Yomori.Infrastructure.Windows'
        self.assertIn('config + ".proxy.pending"', (writer / 'ProxySettingsJournal.cs').read_text(encoding='utf-8-sig'))
        self.assertIn('_manager.ConfigPath + ".proxy.paused"',
                      (writer / 'WorkspaceConfiguration.Proxy.cs').read_text(encoding='utf-8-sig'))
        self.assertEqual(tuple(CONFIG + suffix for suffix in re.findall(r'Config \+ "([^"]+)"', proxy)), ACTIVE)
        for token in ('EnumerateFiles', 'StartsWith', 'File.Exists', 'File.Delete', 'File.Move', 'Credential',
                      'ProxySettingsJournal', 'Unprotect', 'ReadAll', '.isolated.', '.tmp'):
            self.assertNotIn(token, proxy)
        ordered(self, proxy, 'if (Exists(path)) yield return path;', 'if (ProxyInputs(root).Any()) throw')
        storage = host('Storage')
        ordered(self, storage, 'File.GetAttributes(path)', 'FileAttributes.ReparsePoint', 'info.Links == 1',
                'string Stamp(', 'info.IndexHigh', 'SHA256.HashData(input)')

    def test_discovery_stamps_both_markers_without_counting_a_run_or_upgrade(self):
        discovery = host('Discovery')
        ordered(self, discovery, 'LegacyEvidence(', 'ProxyInputs(path).Any()', 'IEnumerable<string> Inputs(',
                'ProxyInputs(root)', 'Digest(string root', 'Inputs(root, host, includeProxy)', 'Stamp(p)',
                'InspectDigest(root, id.HasValue', 'bool upgrade = legacy || recovery;', 'id.HasValue && !upgrade',
                'pending == 0 && proxyReadable && (!proxyRestricted || inPlace)', 'InspectDigest(root, id.HasValue',
                'NeedsUpgrade: upgrade')
        tx = host('Transaction')
        attach = tx.split('request.Action == "match"', 1)[1].split('request.Action is not ("initialize"', 1)[0]
        self.assertNotIn('RequireResolvedProxy', attach)
        self.assertNotIn('Selectable', attach.split('return Ready(active.Id', 1)[0])
        ordered(self, attach, 'wanted != bound', 'Ready(wanted)', 'NeedsUpgrade: false', 'Ready(active.Id')
        ordered(self, host('Proxy'), 'using var pin = Open(file)', 'IOException or UnauthorizedAccessException',
                'readable = false', 'UnavailableProxy = true')

    def test_legacy_projection_does_not_copy_sibling_evidence(self):
        prepare = host('Conversion').split('private void Prepare(', 1)[1].split('ChannelRemovalFiles.Recover', 1)[0]
        ordered(self, prepare, 'if (job.Replace) CopyTree(origin.Path, candidate, Files(origin.Path));',
                'else', 'CopyChecked(Path.Combine(origin.Path, Config), config);', 'new[] { Wizard, Calendar }')
        self.assertEqual(prepare.count('Files(origin.Path)'), 1)
        self.assertNotIn('ProxyInputs', prepare)

    def test_copy_is_checked_before_persistence_at_resume_and_before_each_handoff(self):
        ordered(self, host('Proxy'), 'bound != target && NeedsProxyReview(bound)',
                'owner != bound && owner != target && NeedsProxyReview(owner)',
                'LeavesUnresolvedProxy(job.Previous, job.Prior?.Target, job.Target)', 'throw new MigrationConflict',
                'if (!job.Copy)', 'job.Source?.Id != job.Target', 'Same.Equals(job.Source.Path, Workspace(job.Target))', 'return;',
                'RequireResolvedProxy(legacy.Path)', 'RequireResolvedProxy(Parked(job))',
                'RequireResolvedProxy(target)', 'RequireResolvedProxy(candidate)')
        tx = host('Transaction')
        ordered(self, tx, 'LeavesUnresolvedProxy(found.BoundId, owner?.Target, s.Id)', 'Selectable = false',
                's.View.Selectable', 'pending == null && LeavesUnresolvedProxy(bound, owner?.Target, id)',
                'current.Preview != request.Preview', 'CheckProxyTransfer(pending)',
                'Digest(selected.Path', 'Save(pending, first: true)', 'private MigrationResult Publish(',
                'CheckProxyTransfer(job)', 'Pin(job.Source', '"backed-up"', 'CheckProxyTransfer(job)',
                'Prepare(job, candidate)', 'RequireResolvedProxy(candidate)', 'CheckProxyTransfer(job)',
                'if (job.Stage == "prepared")', 'CheckProxyTransfer(job)', 'Directory.Move(target, Parked(job))',
                '"parked"', 'CheckProxyTransfer(job)', 'Directory.Move(candidate, target)', 'CheckPublished(job)',
                'verifyClient?.Invoke()', 'CheckProxyTransfer(job)', 'Seal(Owner', 'verifyClient?.Invoke()',
                'CheckProxyTransfer(job)', 'Write(Binding', 'CheckProxyTransfer(job)', 'Stage = "bound"',
                'private void CheckPublished(', 'CheckProxyTransfer(job)', 'Digest(Parked(job)',
                'private MigrationResult Accept(', 'verifyClient?.Invoke()', 'CheckPublished(job)', 'File.Delete(Pending)')
        before, revert = tx.split('private MigrationResult Revert(', 1)
        self.assertNotIn('OriginalForRevert(', before)
        self.assertNotIn('CheckProxyTransfer(', revert)
        ordered(self, revert, 'OriginalForRevert(Workspace(', '!job.Copy || job.Replace && !Exists(Parked(job)',
                'OriginalForRevert(path', 'Archive(path', 'Digest(path, true) == job.Verified', 'Directory.Move(path, archive)')

    def test_offline_checks_cover_both_package_kinds_and_existing_gate(self):
        rollback = host('Rollback')
        ordered(self, rollback, 'ProxyInputs(Workspace(target)).Any()', 'Seal(StopReceipt',
                'Export Reverse(', 'RequireResolvedProxy(path)', 'LegacyQueueSource.Capture(',
                'OfflineLocks(target)', 'RequireResolvedProxy(root)', 'Read<Stopped>', 'Pin(source, held)',
                'RequireResolvedProxy(root)', 'package.Monolith ? Reverse(root)', '"rollback-preview"',
                'Archive(root, Files(root)', 'verifyClient?.Invoke()', 'RequireResolvedProxy(root)', 'Seal(prepared',
                '"rollback-release"', 'verifyClient?.Invoke()', 'RequireResolvedProxy(root)', 'Seal(OfflineGate',
                '"offline-frozen"', 'initial: true', 'initial: false', 'private MigrationResult FinalizeOffline(',
                'RequireResolvedProxy(path)', 'verifyClient?.Invoke()', 'RequireResolvedProxy(path)',
                'if (transfer.Package.Monolith)', 'verifyClient?.Invoke()', 'RequireResolvedProxy(path)',
                'Directory.Move(stage, output)', 'transfer.Package.VerifyInstalled', 'verifyClient?.Invoke()',
                'RequireResolvedProxy(path)', 'File.Delete(OfflineGate)')


if __name__ == '__main__':
    unittest.main()
