"""Offline soak provenance checks. All binaries and GitHub records are inert test data."""
from contextlib import redirect_stderr, redirect_stdout
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile

import prepare_host_soak as soak
from summarize_host_soak import summarize


HERE = Path(__file__).resolve().parent
SHA = 'a' * 40


class HostSoakTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch('subprocess.Popen', side_effect=AssertionError('no process')))
        self.enterContext(patch('socket.socket', side_effect=AssertionError('no network')))
        self.base = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.out = self.base / '隔离 归档'
        self.trust = self.base / 'split'
        self.archives = self.base / 'downloads'
        self.trust.mkdir()
        self.archives.mkdir()
        backend = self.base / 'backend'
        for folder, entry in [('backend/server', 'Yomori.Host'), ('backend/client', 'Yomori.Control'),
                              ('worker', 'HostWorker'), ('program-fixture', 'HostProgramFixture')]:
            path = self.base / folder
            path.mkdir(parents=True)
            for suffix in ('.exe', '.dll', '.deps.json', '.runtimeconfig.json', '.pdb'):
                (path / (entry + suffix)).write_bytes((entry + suffix).encode())
            if folder.startswith('backend/'):
                for lib in ('Yomori.Transport.dll', 'Yomori.Contracts.dll'):
                    (path / lib).write_bytes(lib.encode())
        (backend / 'source.txt').write_bytes(f'sha={SHA} run=73 attempt=2\r\n'.encode())
        (backend / 'backend.log').write_bytes(b'log')
        (backend / 'agent-rust/gui').mkdir(parents=True)
        for name in ('GuiReplay.ps1', 'GuiLocatorMath.cs', 'GuiTemplateMatch.cs'):
            (backend / 'agent-rust/gui' / name).write_bytes(b'inert auxiliary data')
        (backend / 'original-batch-recovery').mkdir()
        (backend / 'original-batch-recovery/evidence.json').write_bytes(b'{}')
        self.run = dict(id=73, run_attempt=2, head_sha=SHA, head_branch='codex/host-split-test',
                        path='.github/workflows/verify-host-split.yml', event='push', status='completed',
                        conclusion='success', repository={'full_name': 'AITNR/Yomori'},
                        head_repository={'full_name': 'AITNR/Yomori'})
        self.backend = self.pack('backend', 9)
        self.env = dict(GITHUB_ACTIONS='true', GITHUB_JOB='backend', RUNNER_TEMP=str(self.base),
                        GITHUB_RUN_ID='73', GITHUB_RUN_ATTEMPT='2', GITHUB_SHA=SHA,
                        BACKEND_ID='9', BACKEND_SHA256=self.backend['digest'][7:])
        soak.stage(self.env)
        self.kit = self.pack('host-soak', 10)
        self.manifest = self.base / 'host-soak/soak.json'
        self.save_trust()

    def pack(self, kind, ident, extra=None):
        path = self.archives / (kind + '.zip')
        with ZipFile(path, 'w') as bundle:
            for name, source in soak.inventory(self.base / kind):
                bundle.write(source, name)
            if extra:
                bundle.writestr(extra, b'foreign file')
        if extra and '\\' in extra:
            # Windows ZipInfo canonicalizes separators on write. Exercise the raw
            # member name in both the local and central directory headers.
            normalized = extra.replace('\\', '/').encode()
            path.write_bytes(path.read_bytes().replace(normalized, extra.encode()))
        return dict(id=ident, name=f'{kind}-73-2-{SHA}', expired=False, size_in_bytes=path.stat().st_size,
                    digest='sha256:' + soak.digest(path), workflow_run={'id': 73, 'head_sha': SHA})

    def save_trust(self, *, run=None, artifacts=None):
        (self.trust / 'run.json').write_text(json.dumps(run or self.run), 'utf-8')
        records = dict(artifacts=artifacts or [self.backend, self.kit])
        (self.trust / 'artifacts.json').write_text(json.dumps(records), 'utf-8')

    def prepare(self, head_sha=SHA):
        soak.prepare(self.out, self.archives, self.trust, head_sha)

    def rejected(self, reason, head_sha=SHA):
        with self.assertRaisesRegex(ValueError, reason):
            self.prepare(head_sha)
        self.assertFalse(self.out.exists())
        self.assertFalse(list(self.base.glob('.soak-*')))

    def test_pair_only_prepares_and_can_be_rechecked_for_either_mode(self):
        self.prepare()
        self.assertEqual({item.name for item in self.out.iterdir()}, {'backend', 'worker', 'host-soak.zip'})
        self.assertEqual({name for name, _ in soak.inventory(self.out / 'worker')},
                         {'HostWorker.exe', 'HostWorker.dll', 'HostWorker.deps.json', 'HostWorker.runtimeconfig.json'})
        self.assertEqual({item.name for item in (self.out / 'backend').iterdir()}, {'client', 'server', 'source.txt'})
        with ZipFile(self.out / 'host-soak.zip') as archive:
            self.assertFalse(any('Fixture' in name or 'backend/' in name for name in archive.namelist()))
        self.assertTrue((self.base / 'backend/backend.log').is_file())
        self.assertTrue((self.base / 'backend/agent-rust/gui/GuiReplay.ps1').is_file())
        for mode in ('smoke', '8h'):
            args = [str(self.out), mode, '--trusted', str(self.trust), '--head-sha', SHA]
            root, checked_mode, files, source = soak.verify_soak(args)
            self.assertEqual((root, checked_mode), (self.out.resolve(), mode))
            self.assertEqual(source['mode'], mode)
            self.assertEqual(files['worker/HostWorker.dll'], soak.digest(root / 'worker/HostWorker.dll'))
        with self.assertRaisesRegex(ValueError, 'new directory'):
            self.prepare()
        soak.verify(self.out, self.trust, SHA)

    def test_private_copies_preserve_separation_and_reject_changes_after_preflight(self):
        self.prepare()
        files, _ = soak.verify(self.out, self.trust, SHA)
        package, worker = soak.copy_soak_inputs(self.out, self.base / 'scratch', files)
        self.assertNotIn(package, worker.parents)
        self.assertEqual(soak.digest(worker / 'HostWorker.dll'), files['worker/HostWorker.dll'])
        (self.out / 'backend/client/Yomori.Control.exe').write_bytes(b'replaced')
        with self.assertRaisesRegex(ValueError, 'changed while copying'):
            soak.copy_soak_inputs(self.out, self.base / 'changed', files)

    def soak_log(self, mode='8h'):
        args = [str(self.out), mode, '--trusted', str(self.trust), '--head-sha', SHA]
        *_, record = soak.verify_soak(args)
        self.assertEqual(record, dict(runId=73, attempt=2, headSha=SHA, backendId=9, soakId=10, mode=mode,
                                      backendSha256=self.backend['digest'][7:], soakSha256=self.kit['digest'][7:]))
        host = dict(Id=23, Start=30, Threads=2, HandleCount=55, PrivateMemorySize64=512, WorkingSet64=256)
        duration = 28800 if mode == '8h' else 1
        lines = ['SOAK_SOURCE ' + json.dumps(record, sort_keys=True),
                 'ready pid=17 workers=0', 'ready pid=23 workers=0']
        for i in range(51):
            row = dict(cycle=i, elapsed=duration * i / 50 + .001, client_ns=(i + 1) * 1000000, host=host,
                       retired=100 + i, viewers=1 + i % 2, epoch='bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb')
            lines.append('SOAK_SAMPLE ' + json.dumps(row))
        return [*lines, f'PASS isolated reopen duration_seconds {duration}']

    def test_new_log_requires_exact_external_pair_and_legacy_is_unverified(self):
        self.prepare()
        log = self.soak_log()
        header, *body = log
        record = json.loads(header.split(' ', 1)[1])
        check = dict(trusted=self.trust, head_sha=SHA)
        result = summarize(log, '8h', **check)
        self.assertEqual(result['source'], record)
        self.assertEqual(result['sourceStatus'], 'matches-actions-records')
        for legacy in (body, body[2:], ['legacy output', '', *body]):
            self.assertEqual(summarize(legacy, '8h')['sourceStatus'], 'legacy-unverified')
            with self.assertRaisesRegex(ValueError, 'no source'):
                summarize(legacy, '8h', **check)
        with self.assertRaisesRegex(ValueError, 'require --trusted'):
            summarize(log, '8h')
        for invalid in ([header, *log], ['ready', *log], ['SOAK_SOURCE bad', *body],
                        [header.replace('"attempt": 2', '"attempt": 2.0'), *body]):
            with self.assertRaises(ValueError):
                summarize(invalid, '8h', **check)
        for key in record:
            with self.subTest(field=key), self.assertRaisesRegex(ValueError, 'does not match'):
                forged = 'SOAK_SOURCE ' + json.dumps(dict(record, **{key: 'different'}))
                summarize([forged, *body], '8h', **check)
        self.save_trust(artifacts=[self.backend, dict(self.kit, digest='sha256:' + '1' * 64)])
        with self.assertRaisesRegex(ValueError, 'does not match'):
            summarize(log, '8h', **check)

    def test_exact_boot_sample_and_completion_order(self):
        self.prepare()
        log = self.soak_log()
        header, first, second, *tail = log
        for boots in ([], [first], [second], [first, second, second], [second, first],
                      ['ready pid=0 workers=0', second], [first, 'ready pid=023 workers=0'],
                      ['ready pid=17 workers=1', second], [first, 'ready pid=23 workers=1'],
                      [first, 'ready pid=24 workers=0'], [' ' + first, second], [first, second + ' ']):
            with self.subTest(boots=boots), self.assertRaises(ValueError):
                summarize([header, *boots, *tail], '8h', trusted=self.trust, head_sha=SHA)
        for i in range(len(log)):
            with self.subTest(missing=i), self.assertRaises(ValueError):
                summarize(log[:i] + log[i+1:], '8h', trusted=self.trust, head_sha=SHA)
        for i, extra in ((0, ''), (2, 'noise'), (3, first), (4, tail[0]), (20, ''), (26, 'ERROR injected'),
                         (54, 'unrecognized'), (55, ''), (55, log[-1])):
            with self.subTest(index=i, extra=extra), self.assertRaises(ValueError):
                summarize([*log[:i], extra, *log[i:]], '8h', trusted=self.trust, head_sha=SHA)
        for i in (1, 2, 3, 26, 53):
            swapped = log.copy()
            swapped[i], swapped[i+1] = log[i+1], log[i]
            with self.subTest(swapped=i), self.assertRaises(ValueError):
                summarize(swapped, '8h', trusted=self.trust, head_sha=SHA)

    def test_sourced_json_requires_unique_keys_exact_shapes_and_types(self):
        self.prepare()
        log = self.soak_log()
        sample = json.loads(log[3].split(' ', 1)[1])
        host = sample['host']
        for index, key in ((0, 'attempt'), (3, 'cycle'), (3, 'Id')):
            copy = log.copy()
            copy[index] = log[index].replace(f'"{key}":', f'"{key}": 0, "{key}":')
            with self.subTest(duplicate=key), self.assertRaisesRegex(ValueError, 'duplicate'):
                summarize(copy, '8h', trusted=self.trust, head_sha=SHA)
        changes = [dict(cycle=False), dict(cycle=0.0), dict(viewers=True), dict(viewers=1.0),
                   dict(elapsed=False), dict(elapsed='0'), dict(elapsed=float('nan')), dict(elapsed=float('inf')),
                   dict(elapsed=10**400), dict(epoch=[]), dict(epoch='0'*32), dict(retired=False),
                   dict(client_ns=True), dict(client_ns=10**400), dict(host=dict(host, Threads=10**400)),
                   dict(extra=1), dict(host=[]), dict(host=dict(host, extra=1)),
                   dict(host=dict(host, Id=23.0)), dict(host=dict(host, Threads=True))]
        invalid = [None, [], {}, *(dict(sample, **change) for change in changes)]
        invalid.extend({k: v for k, v in sample.items() if k != key} for key in sample)
        invalid.extend(dict(sample, host={k: v for k, v in host.items() if k != key}) for key in host)
        for index, row in enumerate(invalid):
            with self.subTest(invalid=index), self.assertRaises(ValueError):
                summarize([*log[:3], 'SOAK_SAMPLE ' + json.dumps(row), *log[4:]], '8h',
                          trusted=self.trust, head_sha=SHA)
        for i in (3, 26, 53):
            copy = log.copy()
            copy[i] = copy[i].replace('"Id": 23', '"Id": 17')
            with self.subTest(wrong_pid=i), self.assertRaisesRegex(ValueError, 'PID'):
                summarize(copy, '8h', trusted=self.trust, head_sha=SHA)

    def test_prepare_verify_summary_cli_and_isolated_acceptance(self):
        from check_original_acceptance import isolated_soak
        from summarize_host_soak import main as summary_main

        def cli(main, *arguments):
            output = io.StringIO()
            with patch('sys.argv', ['offline', *map(str, arguments)]), redirect_stdout(output):
                main()
            return output.getvalue()

        def rejected(*arguments):
            with redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as error:
                cli(summary_main, path, *arguments)
            self.assertEqual(error.exception.code, 2)

        options = ['--trusted', self.trust, '--head-sha', SHA]
        cli(soak.main, 'prepare', self.out, '--archives', self.archives, *options)
        cli(soak.main, 'verify', self.out, *options)
        path = self.base / 'soak.log'
        for mode in ('smoke', '8h'):
            lines = self.soak_log(mode)
            data = ('\r\n'.join(lines) + '\r\n').encode('utf-8-sig')
            path.write_bytes(data)
            result = json.loads(cli(summary_main, path, mode, *options))
            self.assertEqual((result['mode'], result['samples'], result['host']), (mode, 51, 23))
            self.assertEqual(result['client_ms']['p95'], 49)
            self.assertEqual(result['sourceStatus'], 'matches-actions-records')
            rejected(mode, *options[:2])
            rejected(mode, *options[2:])
            rejected('8h' if mode == 'smoke' else 'smoke', *options)
            if mode == '8h':
                isolated_soak(data, self.base, SHA)
            else:
                with self.assertRaises(ValueError):
                    isolated_soak(data, self.base, SHA)
            wrong_seconds = 28800 if mode == 'smoke' else 1
            for bad in (lines[:1] + lines[3:], [*lines, ''], [*lines[:5], 'noise', *lines[5:]],
                        [*lines[:-1], f'PASS isolated reopen duration_seconds {wrong_seconds}']):
                path.write_bytes(('\n'.join(bad) + '\n').encode())
                rejected(mode, *options)
                with self.assertRaises(ValueError):
                    isolated_soak(path.read_bytes(), self.base, SHA)

    def test_failed_or_unrelated_run_never_qualifies_even_if_archived(self):
        for change in [dict(status='in_progress'), dict(conclusion='failure'), dict(conclusion='cancelled'),
                       dict(head_sha='b' * 40), dict(path='.github/workflows/build.yml'), dict(event='pull_request'),
                       dict(head_branch='main'), dict(repository={'full_name': 'other/Yomori'}),
                       dict(head_repository={'full_name': 'other/Yomori'}), dict(run_attempt=1), dict(id=74)]:
            with self.subTest(change=change):
                self.save_trust(run=dict(self.run, **change))
                self.rejected('source|succeed|missing')
        self.save_trust()
        self.rejected('full head SHA', SHA[:8])
        self.rejected('wrong Actions source', 'b' * 40)

    def test_external_artifact_identity_required(self):
        for change in [dict(id=9), dict(expired=True), dict(name='host-soak-73-1-' + SHA),
                       dict(workflow_run={'id': 74, 'head_sha': SHA}),
                       dict(workflow_run={'id': 73, 'head_sha': 'b' * 40}), dict(size_in_bytes=1),
                       dict(digest='sha256:' + 'c' * 64)]:
            with self.subTest(change=change):
                self.save_trust(artifacts=[self.backend, dict(self.kit, **change)])
                self.rejected('artifact|host-soak')
        for records in [[self.backend], [self.kit], [self.backend, self.kit, self.kit]]:
            self.save_trust(artifacts=records)
            self.rejected('missing or ambiguous')

    def test_backend_pin_and_attempt_are_checked_inside_the_verified_kit(self):
        data = json.loads(self.manifest.read_bytes())
        for change in [dict(runId=74), dict(attempt=3), dict(headSha='c' * 40), dict(backendId=42),
                       dict(backendSha256='0' * 64)]:
            with self.subTest(change=change):
                self.manifest.write_text(json.dumps(dict(data, **change)), 'utf-8')
                self.kit = self.pack('host-soak', 10)
                self.save_trust()
                self.rejected('mixed backend')

    def test_self_consistent_zip_cannot_replace_the_external_digest(self):
        for name in ('host-soak.zip', 'backend.zip'):
            path = self.archives / name
            original = path.read_bytes()
            with ZipFile(path, 'a') as archive:
                archive.writestr('run.json', json.dumps(self.run))
            self.rejected('artifact digest')
            path.write_bytes(original)

    def test_worker_incomplete_modified_or_paired_with_different_scripts(self):
        for relative in (*sorted(soak.WORKER), 'scripts/backend_programs.py'):
            path = self.base / 'host-soak' / relative
            original = path.read_bytes()
            path.unlink()
            self.kit = self.pack('host-soak', 10)
            self.save_trust()
            self.rejected('kit layout')
            path.write_bytes(b'wrong candidate')
            self.kit = self.pack('host-soak', 10)
            self.save_trust()
            self.rejected('worker mismatch|matching checkout')
            path.write_bytes(original)

    def test_reject_traversal_aliased_filenames_and_extra_test_programs(self):
        for name in ('../outside.txt', '/absolute', 'C:/payload', 'worker/HostWorker.exe:other',
                     'worker\\escape', 'worker/HOSTWORKER.exe', 'worker/CON.txt', 'worker/file. '):
            with self.subTest(name=name):
                self.kit = self.pack('host-soak', 10, name)
                self.save_trust()
                self.rejected('unsafe ZIP')
        self.kit = self.pack('host-soak', 10, 'program-fixture/HostProgramFixture.exe')
        self.save_trust()
        self.rejected('kit layout')
        self.assertFalse((self.base / 'outside.txt').exists())

    def test_missing_or_mixed_backend_rejected_even_with_a_fresh_zip_digest(self):
        manifest = json.loads(self.manifest.read_bytes())
        for name, replacement, reason in [('server/Yomori.Host.dll', None, 'inventory'),
                                          ('client/Yomori.Control.deps.json', None, 'inventory'),
                                          ('server/Yomori.Transport.dll', b'wrong', 'prepared file'),
                                          ('source.txt', b'sha=wrong run=73 attempt=2', 'source mismatch')]:
            with self.subTest(name=name):
                path = self.base / 'backend' / name
                original = path.read_bytes()
                if replacement is None:
                    path.unlink()
                else:
                    path.write_bytes(replacement)
                self.backend = self.pack('backend', 9)
                manifest['backendSha256'] = self.backend['digest'][7:]
                self.manifest.write_text(json.dumps(manifest), 'utf-8')
                self.kit = self.pack('host-soak', 10)
                self.save_trust()
                self.rejected(reason)
                path.write_bytes(original)

    def test_unrelated_backend_files_are_not_accepted_as_diagnostics(self):
        manifest = json.loads(self.manifest.read_bytes())
        for extra in ('worker/HostWorker.deps.json', 'agent-rust/gui/other.ps1', 'HostProgramFixture.exe'):
            with self.subTest(extra=extra):
                self.backend = self.pack('backend', 9, extra)
                manifest['backendSha256'] = self.backend['digest'][7:]
                self.manifest.write_text(json.dumps(manifest), 'utf-8')
                self.kit = self.pack('host-soak', 10)
                self.save_trust()
                self.rejected('foreign backend content')

    def test_manifest_cannot_authorize_an_incomplete_runtime_or_backend_test_binary(self):
        names = set(json.loads(self.manifest.read_bytes())['files'])
        for missing in ('backend/client/Yomori.Control.runtimeconfig.json', 'backend/server/Yomori.Host.exe',
                        'backend/client/Yomori.Transport.dll', 'worker/HostWorker.dll'):
            with self.assertRaises(ValueError):
                soak.check_layout(names - {missing})
        for extra in ('HostProgramFixture.dll', 'HostWorker.deps.json', 'other/test.exe', 'Yomori.dll'):
            with self.assertRaises(ValueError):
                soak.check_layout(names | {'backend/server/' + extra})

    def test_launch_preflight_rechecks_trust_and_all_prepared_files(self):
        self.prepare()
        args = [str(self.out), 'smoke', '--trusted', str(self.trust), '--head-sha', SHA]
        with redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
            soak.verify_soak(args[:2])
        with self.assertRaisesRegex(ValueError, 'external'):
            soak.verify(self.out, self.out, SHA)
        for relative in ('host-soak.zip', 'worker/HostWorker.exe', 'backend/server/Yomori.Host.dll',
                         'backend/client/Yomori.Control.runtimeconfig.json'):
            path = self.out / relative
            original = path.read_bytes()
            path.write_bytes(b'changed')
            with self.assertRaisesRegex(ValueError, 'digest|prepared file'):
                soak.verify_soak(args)
            path.write_bytes(original)
        self.save_trust(run=dict(self.run, conclusion='failure'))
        with self.assertRaisesRegex(ValueError, 'did not succeed'):
            soak.verify_soak(args)
        self.save_trust()
        (self.out / 'backend/server/HostProgramFixture.exe').write_bytes(b'foreign')
        with self.assertRaisesRegex(ValueError, 'extra prepared'):
            soak.verify_soak(args)

    def test_guards_precede_any_workspace_or_build_and_keep_failure_diagnostics(self):
        legacy = (HERE / 'check_host_local.ps1').read_text('utf-8-sig')
        self.assertLess(legacy.index('if ($env:GITHUB_ACTIONS'), legacy.index('Push-Location'))
        self.assertIn('prepare_host_soak.py --help', legacy)
        driver = (HERE / 'check_backend.py').read_text('utf-8-sig')
        self.assertLess(driver.index('copy_soak_inputs(build,'), driver.index('print("SOAK_SOURCE"'))
        self.assertLess(driver.index('print("SOAK_SOURCE"'), driver.index('workspace = uuid.uuid4().hex'))
        for side_effect in ('tempfile.TemporaryDirectory', 'shutil.copytree', 'socket.socket()'):
            self.assertLess(driver.index('verify_soak(sys.argv[2:])'), driver.index(side_effect))
        workflow = (HERE.parents[1] / '.github/workflows/verify-host-split.yml').read_text('utf-8-sig')
        upload = workflow.split('id: backend_archive', 1)[1]
        self.assertIn('!cancelled()', upload)
        self.assertIn('steps.backend_archive.outputs.artifact-id', upload)
        self.assertIn('steps.backend_archive.outputs.artifact-digest', upload)
        self.assertLess(upload.index('prepare_host_soak.py stage'), upload.index('name: host-soak-'))
        self.assertEqual(upload.count('success()'), 2)
        self.assertNotIn('program-fixture', upload)
        self.assertIn('test_original_*.py', workflow)


if __name__ == '__main__':
    unittest.main()
