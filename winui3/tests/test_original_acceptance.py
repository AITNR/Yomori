"""Synthetic REST, ZIP, device and review records only. Never start any executable or socket."""
from contextlib import redirect_stdout
from copy import deepcopy
import hashlib
import io
import json
from pathlib import Path
import re
import tempfile
import tomllib
import unittest
from unittest.mock import patch
from zipfile import ZipFile

import check_original_acceptance as check
from check_original_contracts import GOLDEN, RUNNER_PASS
from OriginalFaultRecovery import evidence as faults


ROOT = Path(__file__).resolve().parents[2]
SHA = 'b' * 40
OTHER = 'c' * 40
VERSION = '2.6.6-dev.998'
BRANCH = 'codex/host-split-offline'
DEVICE = 'd' * 16
DONE = dict(status='completed', conclusion='success')
ORIGIN = dict(head_branch=BRANCH, repository_id=51, head_repository_id=51)
STAMP = '2027-01-01T10:15:30.1234567Z '
CHECKOUT = STAMP + r'''[command]"C:\Program Files\Git\bin\git.exe" log -1 --format='%H' ''' + '\n' + STAMP + "'" + SHA + "'\n"


def encode(value):
    return json.dumps(value).encode('utf-8')


def info(data):
    return dict(sha256=hashlib.sha256(data).hexdigest(), bytes=len(data))


def workflow_jobs(kind):
    # Parse the actual, small subset used here, independently of the checker's step names.
    path = ROOT / '.github/workflows' / f'{kind}.yml'
    blocks = re.split(r'^  ([a-z0-9-]+):\s*$', path.read_text('utf-8-sig').split('\njobs:\n', 1)[1], flags=re.M)
    return dict(zip(blocks[1::2], blocks[2::2], strict=True))


class Candidate(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch('subprocess.Popen', side_effect=AssertionError('no processes')))
        self.enterContext(patch('socket.socket', side_effect=AssertionError('no network')))
        root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.enterContext(patch.object(check.soak, 'HERE', root))
        self.trust, self.data = root / 'trust', root / '候选 测试'
        self.data.mkdir()
        self.members, self.items, self.jobs, self.runs = {}, {}, {}, {}
        self.review = dict(schema=1, branch=BRANCH, productSha=SHA, testSha=SHA, checkoutSha=SHA,
                           reviewerId='e' * 16, deviceId=DEVICE, localExecution=True, targetChannels=2,
                           authorized=True, limitations=[], files={}, topics={k: 'approved' for k in check.TOPICS})
        for kind, run_id, attempt in [('split', 81, 2), ('package', 93, 1)]:
            trusted = self.trust / kind
            trusted.mkdir(parents=True)
            repo = dict(full_name='AITNR/Yomori', id=51)
            workflow = f'.github/workflows/verify-host-{kind}.yml'
            self.runs[kind] = dict(id=run_id, run_attempt=attempt, head_sha=SHA, head_branch=BRANCH,
                                   path=workflow, event='push', repository=repo, head_repository=repo,
                                   name=check.WORKFLOWS[kind], workflow_id=run_id+100, run_number=3, **DONE)
            self.review[kind] = dict(runId=run_id, attempt=attempt, headSha=SHA, workflow=workflow, jobs={})
            self.jobs[kind] = []
            for number, (role, (name, *steps)) in enumerate(check.JOBS[kind].items()):
                job_id = run_id * 100 + number
                steps = [dict(name=s, number=i, **DONE)
                         for i, s in enumerate([check.checkout_step(role), *steps], 2)]
                job = dict(id=job_id, name=name, steps=steps, run_id=run_id, run_attempt=attempt, head_sha=SHA, **DONE)
                self.jobs[kind].append(job)
                log = CHECKOUT if role != 'rollback' else STAMP + '[command]/usr/bin/git log -1 --format=%H\n' + STAMP + SHA
                (trusted / f'checkout-{job_id}.log').write_text(log, encoding='utf-8')
                self.review[kind]['jobs'][role] = dict(id=job_id, checkoutSha=SHA)
        self.make_packages()
        self.make_split()
        self.make_ancestor()
        self.make_faults()
        self.make_external()

    def upload(self, kind, members):
        self.members[kind] = members
        target = self.data / (kind + '.zip')
        with ZipFile(target, 'w') as archive:
            for name, data in members.items():
                archive.writestr(name, data if isinstance(data, (bytes, str)) else encode(data))
        identity = info(target.read_bytes())
        package = kind in ('app-package', 'original-delivery', 'original-ui', 'original-plan', 'original-rollback',
                           'original-phases', 'original-undo')
        run_id, attempt = (93, 1) if package else (81, 2)
        name = kind if kind == 'app-package' else f'{kind}-{run_id}-{attempt}-{SHA}'
        row = self.items.setdefault(kind, dict(id=101 + len(self.items)))
        row.update(name=name, expired=False, workflow_run=dict(ORIGIN, id=run_id, head_sha=SHA),
                   size_in_bytes=identity['bytes'], digest='sha256:' + identity['sha256'])
        return row

    def report(self, name, data):
        self.upload('original-' + name, {'original-' + name + '.json': data})

    def make_packages(self, setup_bytes=b'inert setup fixture'):
        setup, portable = f'Yomori-{VERSION}-setup.exe', f'Yomori-winui3-{VERSION}-x64.zip'
        files = {setup: setup_bytes, portable: b'inert portable fixture'}
        app = self.upload('app-package', files)
        base = dict(runId=93, attempt=1, headSha=SHA, artifactId=app['id'])
        self.rollback = dict(base, accepted=True, status='verified', reason='compatible-ancestor-tested', source='previous')
        self.report('rollback', self.rollback)
        base['artifactSha256'] = app['digest'][7:]
        self.delivery = dict(base, version=VERSION, artifact='app-package', files={k: info(v) for k, v in files.items()})
        self.report('delivery', self.delivery)
        self.plan = dict(base, version=VERSION, counts=dict(unselectedClaims=0, selectedClaims=1, starts=1,
                                                         settlements=1, taskStats=1, epochs=3, revokedRestartClaims=0))
        self.report('plan', self.plan)
        receipt = dict(package=dict(base, version=VERSION), cases={})
        for m, mode in enumerate(('normal', 'crash')):
            case = dict(host=10, started='2027-01-01T01:00:00+00:00', worker=11, workerStarted=42,
                        final=deepcopy(check.phases.FINAL), elapsedMs=12000 + m, points={})
            for j, key in enumerate(('epoch', 'operation', 'batch', 'claim')):
                case[key] = f'{1+j+4*m:032x}'
            for i, phase in enumerate(check.phases.PHASES):
                counts = dict(claims=int(i != 0), starts=i//2, settlements=0, workerExited=int(i == 3),
                              paused=i%2, frontendExit=m, reconnected=1, viewers=0)
                case['points'][phase] = dict(closed=i+20, opened=i+21, counts=counts)
            receipt['cases'][mode] = case
        # The exporter uses a shared FINAL object. Negative cases must not edit its expectations.
        self.phases = deepcopy(check.phases.validate(receipt, receipt['package']))
        self.report('phases', self.phases)
        self.undo = dict(base, version=VERSION, counts=dict(moves=11, childReorders=10, undoSteps=20,
                                                          checkedRevisions=41, exhausted=True, unexpectedStarts=0))
        self.report('undo', self.undo)
        pair = dict(setup=info(files[setup]), portable=info(files[portable]))
        self.review['delivery'] = dict(base, version=VERSION, packages=pair)
        self.ui = dict(base, packages=deepcopy(pair))
        for group in ('ui-evidence', 'ui-running'):
            self.ui[group] = {page: dict(width=900, height=600, frames=4, sha256=info((group + page).encode())['sha256'])
                              for page in ('home', 'multiview', 'tasks', 'board', 'channels', 'stats', 'logs', 'settings')}
        self.report('ui', self.ui)

    def make_split(self):
        self.contracts = dict(schema=1, runId=81, attempt=2, headSha=SHA, modularTests=501,
                              calendarAssertions=230, runner=RUNNER_PASS, goldenTests=GOLDEN)
        self.report('contracts', self.contracts)
        self.source = f'sha={SHA} run=81 attempt=2\r\n'
        self.upload('host-split', {'source.txt': self.source, 'wgc.log': check.WGC, 'probe.log': '\n'.join(check.PROBE)})
        self.batch = dict(schema=1, batches=100, launches=100, settled=100, historyRows=100, historyUnique=True,
                          snapshotRows=100, snapshotPageSize=50, changeCapacity=128, staleCursorRejected=True,
                          lostReplyLookedUp=True, duplicateStartRejected=True, conflictRejected=True, notices=100,
                          noticesUnique=True, settlementState='completed')
        stages = ('calendar', 'settled=25', 'settled=50', 'settled=75', 'settled=100',
                  'PASS 100 batches, 100 notices per category, caller discarded Control output')
        live = '\n'.join(f'batch recovery {name} requests={n*100} elapsed_s={n}.5' for n, name in enumerate(stages, 1))
        self.upload('original-batches', {'source.txt': self.source, 'original-batch-recovery/evidence.json': self.batch,
                                         'original-batch-recovery/offline.log': 'Ran 15 tests in 1.011s\n\nOK\n',
                                         'original-batch-recovery/live.log': live})
        cargo = tomllib.loads((ROOT / 'winui3/agent-rs/Cargo.toml').read_text('utf-8'))
        self.wire = dict(agent_sha256='d' * 64, agent_version=cargo['package']['version'],
                         test_scope='rust_binary_loopback_tcp_current_windows_session', cases=deepcopy(check.WIRE_CASES))
        rows = [dict(round=i, method=m, host=1, client=2, worker=3, p50_ns=100, p95_ns=190, max_ns=200,
                     samples_ns=list(range(1, 201))) for i in range(1, 4) for m in ('snapshot', 'surface-renew')]
        payload = {}
        for role, entry in (('server', 'Yomori.Host'), ('client', 'Yomori.Control')):
            for suffix in check.soak.SUFFIXES:
                payload[f'{role}/{entry}{suffix}'] = b'fixture'
            for lib in ('Yomori.Contracts', 'Yomori.Transport'):
                payload[f'{role}/{lib}.dll'] = b'fixture'
        backend = self.upload('backend', {**payload,
            'source.txt': self.source, 'agent-wire.json': self.wire,
            'package-recovery.log': '\n'.join('PASS package recovery ' + s for s in check.RECOVERY),
            'backend.log': '\n'.join([*check.BACKEND, *['CONTROL_TIMING ' + json.dumps(r) for r in rows]])})
        workers = {name: b'inert' for name in check.soak.WORKER}
        files = {'backend/' + k: info(v)['sha256'] for k, v in payload.items()}
        files['backend/source.txt'] = info(self.source.encode())['sha256']
        files.update({k: info(v)['sha256'] for k, v in workers.items()})
        scripts = {}
        for script in check.soak.SCRIPTS:
            scripts['scripts/' + script] = b'# fixture'
            (check.soak.HERE / script).write_bytes(b'# fixture')
        manifest = dict(schema=1, files=files, runId=81, attempt=2, headSha=SHA,
                        backendId=backend['id'], backendSha256=backend['digest'][7:])
        kit = self.upload('host-soak', {'soak.json': manifest, **workers, **scripts})
        header = dict(runId=81, attempt=2, headSha=SHA, backendId=backend['id'], backendSha256=backend['digest'][7:],
                      soakId=kit['id'], soakSha256=kit['digest'][7:], mode='8h')
        host = dict(Id=1, Start=3, HandleCount=4, Threads=5, PrivateMemorySize64=100, WorkingSet64=80)
        self.soak = ['SOAK_SOURCE ' + json.dumps(header), 'ready pid=4 workers=0', 'ready pid=1 workers=0']
        for i in range(51):
            self.soak.append('SOAK_SAMPLE ' + json.dumps(dict(cycle=i, elapsed=i*576, viewers=1+i%2, host=host,
                                                              retired=i+5, client_ns=8, epoch='b'*32)))
        self.soak.append('PASS isolated reopen duration_seconds 28800')

    def make_ancestor(self):
        trusted = self.trust / 'ancestor'
        trusted.mkdir()
        old = dict(self.runs['split'], id=60, head_sha=OTHER, run_attempt=1, run_number=1)
        for kind, run, tree_id in [('split', self.runs['split'], 'a' * 40), ('ancestor', old, 'd' * 40)]:
            run['head_commit'] = dict(id=run['head_sha'], tree_id=tree_id)
            entries = [dict(path=path, type='blob', sha=str(i) * 40)
                       for i, path in enumerate(check.CONTRACT_PATHS, 1)]
            tree = dict(sha=tree_id, truncated=False, tree=entries)
            (self.trust / kind / 'tree.json').write_bytes(encode(tree))
        (trusted / 'run.json').write_bytes(encode(old))
        self.compare = dict(status='ahead', base_commit=dict(sha=OTHER), merge_base_commit=dict(sha=OTHER),
                            ahead_by=1, total_commits=1, behind_by=0, commits=[dict(sha=SHA)])
        self.old_files = {'source.txt': f'sha={OTHER} run=60 attempt=1\n'}
        for role, app in [('server', 'Yomori.Host'), ('client', 'Yomori.Control')]:
            for suffix in ('.exe', '.dll', '.deps.json', '.runtimeconfig.json'):
                self.old_files[f'{role}/{app}{suffix}'] = b'inert ancestor'
            for library in ('Yomori.Contracts.dll', 'Yomori.Transport.dll'):
                self.old_files[f'{role}/{library}'] = library.encode()
        self.upload_ancestor(self.old_files)

    def upload_ancestor(self, files):
        target = self.data / 'ancestor-backend.zip'
        with ZipFile(target, 'w') as archive:
            for name, data in files.items():
                archive.writestr(name, data)
        digest = info(target.read_bytes())
        self.ancestor = dict(runId=60, attempt=1, headSha=OTHER, artifactId=95,
                             size=digest['bytes'], sha256=digest['sha256'])
        item = dict(id=95, name=f'backend-60-1-{OTHER}', expired=False, size_in_bytes=digest['bytes'],
                    digest='sha256:'+digest['sha256'], workflow_run=dict(ORIGIN, id=60, head_sha=OTHER))
        (self.trust / 'ancestor/artifacts.json').write_bytes(encode(dict(total_count=1, artifacts=[item])))

    def make_faults(self):
        # Independent observations. A changed producer must be reviewed before accepting new counts.
        observed = {
            'locked_terminal_check': dict(launches=2, epochs=2, admissionRejected=True, journalPreserved=True,
                                          unresolvedAfterRestart=True, falseNotices=0),
            'disconnect_during_dispatch': dict(beforeAck=1, atTerminal=1, commands=2, historyRows=2,
                                               duplicateStarts=0, localLaunches=0),
            'concurrent_control_checks': dict(clients=4, samplesPerClient=1000, snapshots=4000, writes=8,
                                              readersSawChange=4, finalStateRestored=True),
            'input_recovery': dict(records=6, invalidConfirmations=4, boots=4, cleanExits=4, requests=86,
                                   noReplayObservations=4, workspaceRemoved=True),
            'ack_recovery': dict(epochs=4, launches=1, holdPersisted=True, replacementRejected=True,
                                 ancestorAcknowledged=True, duplicateIdempotent=True, falseNotices=0),
        }
        self.faults = {case + '.json': dict(schema=1, scenario=case, job='original-fault-recovery',
                                            headSha=SHA, checkout=SHA, runId=81, attempt=2,
                                            mode='hosted-isolated', status='passed', reason='', observations=values,
                                            ancestor=self.ancestor.copy() if case == 'ack_recovery' else None)
                       for case, values in observed.items()}
        self.upload('original-fault-recovery', self.faults)

    def pin(self, name, data):
        raw = data if isinstance(data, bytes) else encode(data)
        (self.data / name).write_bytes(raw)
        self.review['files'][name] = info(raw)

    def make_external(self):
        (self.trust / 'device-checkout.log').write_text('git log -1 --format=%H\n' + SHA, encoding='ascii')
        self.pin('soak.log', '\n'.join(self.soak).encode())
        source = dict(productSha=SHA, testSha=SHA, checkoutSha=SHA, package=self.review['delivery'],
                      workflow=self.review['package']['workflow'], candidateJobId=self.review['package']['jobs']['candidate']['id'])
        samples = dict(fps=59.8, frameP95Us=17000, inputP95Us=21000, cpuPercent=2.5, privateBytes=100,
                       dedicatedGpuBytes=0, sharedGpuBytes=88)
        obs = deepcopy(check.OBSERVATIONS)
        obs['performance'] = dict(querySamples=200, commandSamples=200, rounds=3, queryP95Us=10, commandP95Us=20,
                                  restoreP95Us=200, baseline=samples, candidate=samples, sameWorkload=True, warmedUp=True)
        obs['ui-soak'] = dict(continuousSeconds=28800, reopens=50, alternatedSingleMulti=True,
                              resourceTrendReviewed=True, orphanHosts=0, leakedLeases=0, sustainedGrowth=False)
        for case, key in [('A11', 'pixelsSha256'), ('A12', 'landingSha256')]:
            obs[case] = {mode: dict(obs[case], targetSha256='8'*64, **{key: info((mode+key).encode())['sha256']})
                         for mode in ('mstsc', 'mstscax', 'mstscax_capture', 'embedded', 'direct_gpu')}
        self.cases = {}
        for case, details in obs.items():
            self.cases[case] = dict(id=case, mode='authorized-device', deviceId=DEVICE, limitations=[],
                                    result='passed', scope='isolated-copy', source=source, observations=details)
            self.pin(case + '.json', self.cases[case])

    def save_records(self):
        for kind, run in self.runs.items():
            root = self.trust / kind
            (root / 'run.json').write_bytes(encode(run))
            jobs = self.jobs[kind]
            items = [row for row in self.items.values() if row['workflow_run']['id'] == run['id']]
            (root / 'jobs.json').write_bytes(encode(dict(total_count=len(jobs), jobs=jobs)))
            (root / 'artifacts.json').write_bytes(encode(dict(total_count=len(items), artifacts=items)))
        (self.trust / 'review.json').write_bytes(encode(self.review))
        (self.trust / 'ancestor/compare.json').write_bytes(encode(self.compare))

    def verify(self, sha=SHA):
        self.save_records()
        check.verify(self.data, self.trust, sha)

    def rejected(self, label):
        with self.assertRaisesRegex((ValueError, check.batch.CheckFailed), label):
            self.verify()

    def test_complete_two_runs_distinct_attempts_and_manual_gate_still_required(self):
        self.verify()
        args = [str(self.data), '--trusted', str(self.trust), '--head-sha', SHA]
        for code in (0, 1, 2):
            with patch.object(check, 'preflight', return_value=(code, 'strict')) as strict, redirect_stdout(io.StringIO()):
                self.assertEqual(check.main(args), code)
                strict.assert_called_once_with(['--require-acceptance'])

    def test_missing_review_cannot_pass_even_with_green_preflight(self):
        self.verify()
        (self.trust / 'review.json').unlink()
        output = io.StringIO()
        with redirect_stdout(output), patch.object(check, 'preflight', return_value=(0, 'ok')) as strict:
            self.assertEqual(check.main([str(self.data), '--trusted', str(self.trust), '--head-sha', SHA]), 1)
            strict.assert_not_called()
        self.assertNotIn(str(self.trust), output.getvalue())
        self.assertIn('BLOCKED', output.getvalue())

    def test_old_heads_or_nested_trust_are_not_eligible(self):
        for sha in (SHA[:8], OTHER, '0'*40, check.BASELINE):
            with self.assertRaises(check.Rejected):
                self.verify(sha)
        for trusted in (self.data, self.data / 'inside'):
            trusted.mkdir(exist_ok=True)
            with self.assertRaisesRegex(check.Rejected, 'external-trust'):
                check.verify(self.data, trusted, SHA)

    def test_run_and_job_sources(self):
        for key, bad in [('head_sha', OTHER), ('status', 'running'), ('event', 'pull_request'),
                         ('name', 'build'),
                         ('path', '.github/workflows/ci.yml'), ('head_repository', {'full_name': 'other/fork'}),
                         ('run_attempt', True), ('conclusion', 'cancelled')]:
            with self.subTest(key=key), patch.dict(self.runs['split'], {key: bad}):
                self.rejected('split-run')
        with patch.dict(self.runs['package'], head_branch=BRANCH + '-other'):
            self.rejected('run-pair')
        for key, bad in [('run_id', 81), ('head_sha', OTHER), ('run_attempt', 2), ('run_attempt', True)]:
            with patch.dict(self.jobs['package'][0], {key: bad}):
                self.rejected('package-job-source')

    def test_missing_skipped_cancelled_or_wrong_steps(self):
        for kind, jobs in self.jobs.items():
            for job in jobs:
                with self.subTest(job=job['name']), patch.dict(job, conclusion='skipped'):
                    self.rejected(kind + '-jobs')
                with patch.dict(job, name='other'):
                    self.rejected('missing-job')
                with patch.dict(job['steps'][0], conclusion='cancelled'):
                    self.rejected('checkout')
                if len(job['steps']) > 1:
                    with patch.dict(job['steps'][-1], conclusion='skipped'):
                        self.rejected('step-')

    def test_actual_checkout_not_inferred_from_head(self):
        self.save_records()
        for path in [self.trust / 'split/checkout-8100.log', self.trust / 'package/checkout-9300.log',
                     self.trust / 'device-checkout.log']:
            original = path.read_bytes()
            self.assertEqual(check.checked_out(path, SHA), SHA)
            for value in (CHECKOUT.replace(SHA, OTHER), SHA, CHECKOUT * 2,
                          CHECKOUT.replace('[command]', 'echo '), CHECKOUT.replace('\n', '\nignored\n', 1),
                          CHECKOUT + OTHER, 'git log -1 --format=%H\n' + SHA[:8]):
                path.write_text(value, encoding='utf-8')
                with self.assertRaisesRegex(check.Rejected, 'checkout'):
                    check.checked_out(path, SHA)
            path.write_bytes(original)
        for kind in self.jobs:
            run = check.Run(kind, self.trust, self.data, SHA)
            self.assertEqual(run.jobs, self.review[kind]['jobs'])
            for job in self.jobs[kind]:
                path = self.trust / kind / f"checkout-{job['id']}.log"
                original = path.read_bytes()
                path.write_bytes(original.replace(SHA.encode(), OTHER.encode()))
                with self.assertRaisesRegex(check.Rejected, 'actual-checkout'):
                    check.Run(kind, self.trust, self.data, SHA)
                path.write_bytes(original)

    def test_mandatory_step_order_and_success_including_portable_compatibility(self):
        for kind, role in [('package', 'candidate'), ('package', 'rollback'), ('split', 'original-fault-recovery')]:
            job = next(j for j in self.jobs[kind] if j['id'] == self.review[kind]['jobs'][role]['id'])
            steps = job['steps']
            if role == 'candidate':
                self.assertIn('复验当前绿色包的离线回退兼容性', [s['name'] for s in steps])
                self.assertIn('复核原版跨通道任务与子任务连续撤销及候选包身份', [s['name'] for s in steps])
            for index, step in enumerate(steps[1:], 1):
                with self.subTest(role=role, step=step['name']):
                    for bad in (dict(conclusion='failure'), dict(conclusion='skipped'), dict(number=True)):
                        with patch.dict(step, bad):
                            self.rejected('step-' + role)
                    with patch.dict(job, steps=steps[:index] + steps[index+1:]):
                        self.rejected('step-' + role)
            for bad in (steps[::-1], steps + [steps[-1]]):
                with patch.dict(job, steps=bad):
                    self.rejected('step-' + role)
            with patch.dict(steps[0], name='Run actions/checkout@wrong'):
                self.rejected('checkout-' + role)

    def test_non_unique_ids_and_truncated_list(self):
        with patch.dict(self.items['backend'], id=self.items['original-batches']['id']):
            self.rejected('duplicate-or-invalid-artifacts')
        with patch.dict(self.items['backend'], id=self.items['app-package']['id']):
            self.rejected('cross-run-id-reuse')
        with patch.dict(self.jobs['split'][1], id=self.jobs['split'][0]['id']):
            self.rejected('duplicate-or-invalid-jobs')
        path = self.trust / 'split/jobs.json'
        path.write_bytes(encode(dict(total_count=11, jobs=self.jobs['split'])))
        with self.assertRaisesRegex(check.Rejected, 'truncated-jobs'):
            check.records(path.parent, 'jobs')

    def test_artifact_digest_origin_attempt_and_expiry(self):
        for key, bad, label in [('digest', 'sha256:'+'b'*64, 'digest mismatch'), ('expired', True, 'artifact-'),
                                ('size_in_bytes', 1, 'digest mismatch'), ('name', f'original-ui-93-2-{SHA}', 'missing'),
                                ('workflow_run', dict(ORIGIN, id=93, head_sha=OTHER), 'artifact-source')]:
            with patch.dict(self.items['original-ui'], {key: bad}):
                self.rejected(label)
        with patch.dict(self.items['original-rollback'], name=self.items['app-package']['name']):
            self.rejected('ambiguous-app-package')

    def test_real_member_digests_are_recomputed_inside_authenticated_zip(self):
        # Re-pin the outer ZIP. A same-length replacement still must fail the inner digest check.
        files = self.members['app-package'].copy()
        for name in files:
            changed = {**files, name: b'x' * len(files[name])}
            self.delivery['artifactSha256'] = self.upload('app-package', changed)['digest'][7:]
            self.report('delivery', self.delivery)
            self.rejected('delivery')
        portable = next(k for k in files if k.endswith('.zip'))
        self.upload('app-package', {**files, portable: next(v for k, v in files.items() if k.endswith('.exe'))})
        self.rejected('duplicate-package')
        files.pop(portable)
        self.upload('app-package', files)
        self.rejected('package-layout')
        files[portable] = b''
        self.upload('app-package', files)
        self.rejected('empty-package')

    def test_delivery_and_ui_reject_wrong_size_version_and_shape(self):
        for key, value in [('version', '3.0.0'), ('artifactId', 999), ('attempt', True), ('headSha', OTHER)]:
            self.report('delivery', dict(self.delivery, **{key: value}))
            self.rejected('package-layout|delivery')
        self.report('delivery', self.delivery)
        for change in (dict(frames=1), dict(width=True), dict(sha256='short'), dict(extra='unsupported')):
            with patch.dict(self.ui['ui-evidence']['board'], change):
                self.report('ui', self.ui)
                self.rejected('UI')
        with patch.dict(self.ui['packages']['setup'], bytes=1):
            self.report('ui', self.ui)
            self.rejected('ui-source')
        self.ui['ui-running'] = self.ui['ui-evidence']
        self.report('ui', self.ui)
        self.rejected('ui-reuse')

    def test_blocked_or_mixed_rollback_and_plan_cannot_pass(self):
        for change in (dict(source='upgrade-source'), dict(status='blocked'), dict(accepted=False),
                       dict(reason='no-compatible-ancestor'), dict(accepted=1), dict(runId=81), dict(artifactId=404)):
            self.report('rollback', dict(self.rollback, **change))
            self.rejected('cold-rollback')
        self.report('rollback', self.rollback)
        for bad in (dict(starts=True), dict(epochs=2), dict(unselectedClaims=1), dict(revokedRestartClaims=1)):
            self.report('plan', dict(self.plan, counts=dict(self.plan['counts'], **bad)))
            self.rejected('plan')

    def test_local_boundaries_cannot_claim_preflight_or_replace_device_observations(self):
        for bad in ('preflightInFlight', 'twoChannels', 'mediaAndInputRelease'):
            with patch.dict(self.phases['coverage'], {bad: 1}):
                self.report('phases', self.phases)
                self.rejected('phase-boundaries')
        self.phases['localUi']['normal']['points']['workerRunning']['starts'] = True
        self.report('phases', self.phases)
        self.rejected('phase-boundaries')

    def test_plan_and_phase_identity_counts_and_durations(self):
        self.save_records()
        package = check.Run('package', self.trust, self.data, SHA)
        self.assertEqual(check.packages(package), self.review['delivery'])
        for kind, value in [('plan', self.plan), ('phases', self.phases)]:
            for wrong in (dict(headSha=OTHER), dict(version='1.0.0'), dict(artifactId=999),
                          dict(artifactSha256='7' * 64), dict(runId=81), dict(attempt=True)):
                self.report(kind, dict(value, **wrong))
                self.rejected('plan|phase-boundaries')
            self.report(kind, value)
        for mode in ('normal', 'crash'):
            row = self.phases['localUi'][mode]
            for value in (None, False, True, 0, -1, 1.0, '123'):
                bad = dict(row, elapsedMs=value)
                if value is None:
                    del bad['elapsedMs']
                with patch.dict(self.phases['localUi'], {mode: bad}):
                    self.report('phases', self.phases)
                    self.rejected('phase-duration')
            for key in ('preflightConfirmation', 'dispatchedWait', 'workerRunning', 'workerExitedBeforeSettlement'):
                with patch.dict(row['points'][key], reconnected=0):
                    self.report('phases', self.phases)
                    self.rejected('phase-boundaries')
            with patch.dict(row['final'], batchSettlements=2):
                self.report('phases', self.phases)
                self.rejected('phase-boundaries')

    def test_undo_writer_export_against_the_verified_pair_still_requires_device_a09(self):
        from OriginalUndoJourneyChecks import evidence as writer

        # Feed the actual exporter inert bytes and a temporary hosted scratch directory.
        scratch = self.data.parent.resolve() / 'rollback-93-1'
        candidate = scratch / 'candidate'
        candidate.mkdir(parents=True)
        for name, data in self.members['app-package'].items():
            (candidate / name).write_bytes(data)
        (candidate / 'app-package.zip').write_bytes((self.data / 'app-package.zip').read_bytes())
        hashes = {name: entry['sha256'] for name, entry in self.delivery['files'].items()}
        (candidate / 'verified.json').write_bytes(encode(hashes))
        (scratch.parent / 'original-delivery.json').write_bytes(encode(self.delivery))
        env = dict(GITHUB_RUN_ID='93', GITHUB_RUN_ATTEMPT='1', GITHUB_SHA=SHA,
                   PACKAGE_ID=str(self.delivery['artifactId']), PACKAGE_VERSION=VERSION)
        with patch.object(writer, 'hosted_scratch', return_value=scratch), patch.dict('os.environ', env, clear=True):
            writer.record(scratch, writer.identity(scratch), self.undo['counts'])
            writer.export()
        self.report('undo', (scratch.parent / 'original-undo.json').read_bytes())
        self.verify()
        self.pin('A09.json', dict(self.cases['A09'], observations=self.undo['counts']))
        self.rejected('^A09$')

    def test_undo_requires_package_attempt_metadata_and_untampered_archive(self):
        item = self.items['original-undo']
        for change, label in [({'name': f'original-undo-93-2-{SHA}'}, 'missing-or-ambiguous-original-undo'),
                              ({'workflow_run': dict(ORIGIN, id=93, head_sha=OTHER)}, 'artifact-source-original-undo'),
                              ({'expired': True}, 'artifact-original-undo'),
                              ({'size_in_bytes': 1}, 'digest mismatch'),
                              ({'digest': 'sha256:' + '0' * 64}, 'digest mismatch')]:
            with self.subTest(change=change), patch.dict(item, change):
                self.rejected(label)
        with patch.dict(self.items, duplicate=dict(item, id=999)):
            self.rejected('missing-or-ambiguous-original-undo')
        with patch.dict(item['workflow_run'], id=81):
            self.rejected('missing-or-ambiguous-original-undo')
        with patch.dict(self.items):
            del self.items['original-undo']
            self.rejected('missing-or-ambiguous-original-undo')
        path = self.data / 'original-undo.zip'
        data = path.read_bytes()
        path.write_bytes(data[:-1] + bytes([data[-1] ^ 1]))
        self.rejected('digest mismatch')
        path.unlink()
        with self.assertRaises(FileNotFoundError):
            self.verify()

    def test_undo_requires_only_the_root_report_even_after_repinning(self):
        for files in ({}, {'other/original-undo.json': self.undo}, {'original-plan.json': self.plan},
                      {'original-undo.json': self.undo, 'extra.json': {}}):
            self.upload('original-undo', files)
            self.rejected('report-layout-original-undo')
        self.report('undo', b'{"attempt":2,' + encode(self.undo)[1:])
        self.rejected('duplicate-json-key')
        self.report('undo', self.plan)
        self.rejected('^undo$')

    def test_undo_rejects_replay_after_replacing_the_package_under_the_same_version(self):
        previous = self.undo
        self.make_packages(setup_bytes=b'different inert setup')
        self.make_external()
        self.verify()
        self.assertNotEqual(previous['artifactSha256'], self.undo['artifactSha256'])
        self.report('undo', previous)
        self.rejected('^undo$')

    def test_undo_cannot_reuse_another_attempt_or_package(self):
        other = self.items['original-plan']
        for change in (dict(runId=81), dict(attempt=2), dict(headSha=OTHER), dict(version='1.0.0'),
                       dict(artifactId=other['id']), dict(artifactSha256=other['digest'][7:]),
                       dict(runId=93.0), dict(attempt=True), dict(artifactId=float(self.undo['artifactId'])),
                       dict(status='passed')):
            with self.subTest(change=change):
                self.report('undo', dict(self.undo, **change))
                self.rejected('^undo$')
        for field in self.undo:
            with self.subTest(missing=field):
                self.report('undo', {k: v for k, v in self.undo.items() if k != field})
                self.rejected('^undo$')

    def test_undo_exact_counts_types_exhaustion_and_no_starts(self):
        counts = self.undo['counts']
        for key, value in counts.items():
            wrong = (False, 1, 'true') if key == 'exhausted' else (value + 1, float(value), str(value))
            for bad in wrong:
                with self.subTest(field=key, bad=bad):
                    self.report('undo', dict(self.undo, counts=dict(counts, **{key: bad})))
                    self.rejected('^undo$')
            with self.subTest(missing=key):
                self.report('undo', dict(self.undo, counts={k: v for k, v in counts.items() if k != key}))
                self.rejected('^undo$')
        for change in (dict(unexpectedStarts=False), dict(undoSteps=19), dict(extra=0)):
            self.report('undo', dict(self.undo, counts=dict(counts, **change)))
            self.rejected('^undo$')

    def test_contract_results_must_come_from_split_and_include_all_golden_tests(self):
        for bad in (dict(runId=93), dict(attempt=True), dict(goldenTests=GOLDEN[:-1]), dict(modularTests=0),
                    dict(calendarAssertions=False), dict(runner='skipped')):
            self.report('contracts', dict(self.contracts, **bad))
            self.rejected('contracts-')

    def test_five_fault_reports_match_actual_contract_and_archive(self):
        self.assertEqual(faults.JOB, 'original-fault-recovery')
        self.assertEqual(set(check.FAULT_CASES), set(faults.SCENARIOS))
        for name, row in self.faults.items():
            scenario = name.removesuffix('.json')
            self.assertEqual(row['observations'], faults.EXPECTED[scenario])
            self.assertEqual(row, faults.read_report(encode(row), scenario=scenario, head_sha=SHA, run_id=81, attempt=2))
        self.save_records()
        split, package = (check.Run(kind, self.trust, self.data, SHA) for kind in ('split', 'package'))
        self.assertEqual(check.ack_ancestor(self.trust, split, package), self.ancestor)
        check.fault_checks(split, self.trust, package)

    def test_hosted_report_writer_integration_and_blocked_ack_with_success_exit(self):
        from OriginalFaultRecovery import __main__ as driver

        source = dict(headSha=SHA, runId=81, attempt=2)
        # Match the driver's canonical scratch path even when Windows TEMP uses an 8.3 alias.
        work = self.data.parent.resolve(strict=True) / 'writer'
        work.mkdir()
        (work / 'manifest.json').write_bytes(encode(dict(source=source)))
        # Exercise the actual JSON writer, without starting any scenario or touching a real workspace.
        self.enterContext(patch.object(driver, 'clean_environment'))
        self.enterContext(patch.object(driver, 'manifest', return_value=dict(source=source)))
        self.enterContext(patch.object(driver, 'known_base', return_value=work))
        self.enterContext(patch.object(driver.scenarios, 'execute', side_effect=lambda action, *_:
                                       self.faults[action + '.json']['observations']))
        log = self.enterContext(redirect_stdout(io.StringIO()))
        for state, ancestor in [('blocked', None), ('passed', self.ancestor)]:
            out = work / state
            out.mkdir()
            (work / 'ancestor.json').write_bytes(encode(dict(source=source, ancestor=ancestor)))
            if ancestor:
                (work / 'ancestor.zip').write_bytes((self.data / 'ancestor-backend.zip').read_bytes())
            for scenario in faults.SCENARIOS:
                self.assertEqual(driver.run_case(scenario, work, source, SHA, out), 0,
                                 f'{state}/{scenario}: {log.getvalue()}')
            reports = {path.name: path.read_bytes() for path in out.iterdir()}
            self.assertEqual(json.loads(reports['ack_recovery.json'])['status'], state)
            self.upload('original-fault-recovery', reports)
            if state == 'blocked':
                self.rejected('report-source-or-status')
            else:
                self.verify()

    def test_fault_archive_requires_all_and_only_five_root_reports(self):
        for name in self.faults:
            missing = self.faults.copy()
            del missing[name]
            self.upload('original-fault-recovery', missing)
            self.rejected('fault-layout')
        for bad in ({'extra.json': {}}, {'reports/ack_recovery.json': self.faults['ack_recovery.json']}):
            self.upload('original-fault-recovery', {**self.faults, **bad})
            self.rejected('fault-layout')
        del self.items['original-fault-recovery']
        self.rejected('missing-or-ambiguous-original-fault-recovery')

    def test_green_job_cannot_override_non_passing_or_misbound_fault_report(self):
        for name, row in self.faults.items():
            for status in ('failed', 'blocked', 'skipped', 'cancelled', 'limited'):
                with self.subTest(name=name, status=status):
                    self.upload('original-fault-recovery', {**self.faults, name: dict(row, status=status)})
                    self.rejected('report-source-or-status')
        name = 'ack_recovery.json'
        ack = self.faults[name]
        for change in (dict(scenario='input_recovery'), dict(headSha=OTHER), dict(checkout=OTHER), dict(runId=93),
                       dict(job='backend'), dict(attempt=1), dict(schema=True), dict(reason='no-ancestor'),
                       dict(mode='offline'), dict(status='blocked', reason='no-compatible-ancestor', ancestor=None,
                                                  observations={}),
                       dict(status='failed', reason='scenario', ancestor=None, observations={})):
            with self.subTest(change=change):
                self.upload('original-fault-recovery', {**self.faults, name: dict(ack, **change)})
                self.rejected('report-source-or-status')
        for bad, reason in (({k: v for k, v in ack.items() if k != 'checkout'}, 'report-fields'),
                            (b'{"status":"failed",' + encode(ack)[1:], 'duplicate-key'),
                            (dict(ack, ancestor=None), 'ancestor-fields')):
            self.upload('original-fault-recovery', {**self.faults, name: bad})
            self.rejected(reason)

    def test_fault_observations_are_typed_per_scenario(self):
        changes = {'locked_terminal_check': {'falseNotices': False},
                   'disconnect_during_dispatch': {'duplicateStarts': 1},
                   'concurrent_control_checks': {'snapshots': 3999},
                   'input_recovery': {'workspaceRemoved': 1},
                   'ack_recovery': {'replacementRejected': False}}
        for name, row in self.faults.items():
            for obs in ({}, dict(row['observations'], extra=1), dict(row['observations'], **changes[row['scenario']])):
                with self.subTest(name=name, keys=list(obs)):
                    self.upload('original-fault-recovery', {**self.faults, name: dict(row, observations=obs)})
                    self.rejected('observations')

    def test_only_ack_can_use_the_trusted_ancestor_and_every_field_must_match(self):
        name = 'input_recovery.json'
        self.upload('original-fault-recovery', {**self.faults, name: dict(self.faults[name], ancestor=self.ancestor)})
        self.rejected('unexpected-ancestor')
        name = 'ack_recovery.json'
        for key, value in [('headSha', 'a' * 40), ('runId', 59), ('attempt', 2), ('artifactId', 80),
                           ('sha256', '1' * 64), ('size', self.ancestor['size'] + 1)]:
            with self.subTest(field=key):
                ack = dict(self.faults[name], ancestor=dict(self.ancestor, **{key: value}))
                self.upload('original-fault-recovery', {**self.faults, name: ack})
                self.rejected('fault-ancestor')

    def test_wrong_ancestor_or_non_ancestor_is_never_a_cold_rollback(self):
        for bad in (dict(status='diverged'), dict(commits=[dict(sha=OTHER)]), dict(merge_base_commit=dict(sha=SHA)),
                    dict(commits=[]), dict(behind_by=False), dict(total_commits=True), dict(ahead_by=0),
                    dict(base_commit=dict(sha=SHA)), dict(commits=[dict(sha=OTHER), dict(sha=SHA)])):
            with patch.dict(self.compare, bad):
                self.rejected('ack-ancestry')
        path = self.trust / 'ancestor/run.json'
        old = json.loads(path.read_bytes())
        for bad in (dict(head_sha=SHA), dict(id=93), dict(event='workflow_dispatch'), dict(workflow_id=1),
                    dict(name='build'), dict(path=self.runs['package']['path']), dict(head_branch=BRANCH + '-other'),
                    dict(run_number=3), dict(conclusion='failure'), dict(run_attempt=True), dict(head_sha='0' * 40)):
            path.write_bytes(encode(dict(old, **bad)))
            self.rejected('ack-ancestor')
        path.write_bytes(encode(old))
        (self.data / 'ancestor-backend.zip').write_bytes(b'wrong')
        self.rejected('digest mismatch')

    def test_ack_ancestor_artifact_must_come_from_the_same_branch_repository_and_attempt(self):
        path = self.trust / 'ancestor/artifacts.json'
        page = json.loads(path.read_bytes())
        item, = page['artifacts']
        for wrong in (dict(head_sha=SHA), dict(id=81), dict(head_branch='main'), dict(repository_id=50),
                      dict(head_repository_id=52)):
            with patch.dict(item['workflow_run'], wrong):
                path.write_bytes(encode(page))
                self.rejected('artifact-source-backend')
        for bad, expected in [(dict(id=self.items['app-package']['id']), 'ack-archive-reuse'),
                              (dict(digest=self.items['backend']['digest']), 'ack-archive-reuse'),
                              (dict(name=f'backend-60-2-{OTHER}'), 'missing-or-ambiguous-backend'),
                              (dict(expired=True), 'artifact-backend')]:
            with patch.dict(item, bad):
                path.write_bytes(encode(page))
                self.rejected(expected)

    def test_ack_ancestor_requires_verified_matching_source_contract(self):
        for role in ('split', 'ancestor'):
            path = self.trust / role / 'tree.json'
            tree = json.loads(path.read_bytes())
            entries = tree['tree']
            legacy = dict(path='winui3/src/Yomori.App/Views/WorkspaceWindow.cs', type='blob', sha='7' * 40)
            for change in (dict(truncated=True), dict(sha='8' * 40), dict(tree=entries[:-1]),
                           dict(tree=entries + [legacy]), dict(tree=entries + entries[:1])):
                path.write_bytes(encode(dict(tree, **change)))
                self.rejected('ack-tree|ack-contract')
            for entry in entries:
                with patch.dict(entry, sha='9' * 40):
                    path.write_bytes(encode(tree))
                    self.rejected('ack-contract')
            path.write_bytes(encode(tree))

    def test_ancestor_archive_contents_checked_after_repinning_both_digests(self):
        for field, value, reason in [('source.txt', self.source, 'source mismatch'),
                                     ('server/Yomori.Host.dll', None, 'ack-archive'),
                                     ('client/Yomori.Control.runtimeconfig.json', b'', 'ack-archive'),
                                     ('server/Yomori.Contracts.dll', b'mixed', 'ack-mixed-pair'),
                                     ('client/Yomori.Transport.dll', b'mixed', 'ack-mixed-pair'),
                                     ('client/HostWorker.exe', b'inert', 'ack-member'),
                                     ('other.json', b'{}', 'ack-member')]:
            files = dict(self.old_files)
            if value is None:
                del files[field]
            else:
                files[field] = value
            self.upload_ancestor(files)
            self.faults['ack_recovery.json']['ancestor'] = self.ancestor
            self.upload('original-fault-recovery', self.faults)
            with self.subTest(field=field):
                self.rejected(reason)

    def test_batch_log_and_soak_kit_are_evidence_too(self):
        for name, value in [('live.log', 'PASS 100 batches'), ('offline.log', 'OK (skipped=1)')]:
            with patch.dict(self.members['original-batches'], {'original-batch-recovery/'+name: value}):
                self.upload('original-batches', self.members['original-batches'])
                self.rejected('batch-')
        self.upload('original-batches', self.members['original-batches'])
        self.members['host-soak']['soak.json']['backendId'] = 42
        self.upload('host-soak', self.members['host-soak'])
        self.rejected('mixed backend')

    def test_independent_batch_source_and_strict_counts(self):
        for change in (dict(notices=300), dict(launches=99), dict(settled=100.0), dict(noticesUnique=1),
                       dict(conflictRejected=False), dict(settlementState='unknown'), dict(extra=1)):
            with patch.dict(self.batch, change):
                self.upload('original-batches', self.members['original-batches'])
                self.rejected('evidence-')
        self.upload('original-batches', dict(self.members['original-batches'], **{'source.txt': self.source.replace('81', '93')}))
        self.rejected('source mismatch')
        self.upload('backend', {**self.members['backend'], 'original-batch-recovery/evidence.json': self.batch})
        del self.items['original-batches']
        self.rejected('missing-or-ambiguous-original-batches')

    def test_calendar_boundary_probe_must_run_even_with_a_passed_device_record(self):
        required = 'PASS calendar midnight, daily/weekly/date/rest, 20s vs 21s, sleep, zone, DST gap/fold, stale generation, manual rerun'
        probe = self.members['host-split']['probe.log']
        self.assertEqual(probe.splitlines().count(required), 1)
        for bad in ('', required.split(', DST')[0], required + '\n' + required):
            self.upload('host-split', {**self.members['host-split'], 'probe.log': probe.replace(required, bad)})
            self.rejected('isolated-probe')

    def test_limited_or_partial_logs_and_wire(self):
        for name, bad in [('wgc.log', check.WGC + '\nLIMITED WGC unsupported'), ('wgc.log', 'PASS WGC fixture:'),
                          ('probe.log', 'LIMITED no shell\n' + '\n'.join(check.PROBE)), ('probe.log', 'PASS'),
                          ('wgc.log', '')]:
            with patch.dict(self.members['host-split'], {name: bad}):
                self.upload('host-split', self.members['host-split'])
                self.rejected('wgc|probe|empty')
        self.upload('host-split', self.members['host-split'])
        for name, bad in [('package-recovery.log', 'PASS package recovery retry'), ('agent-wire.json', dict(self.wire, cases=[])),
                          ('backend.log', self.members['backend']['backend.log'].replace('"p95_ns": 190', '"p95_ns": 189'))]:
            with patch.dict(self.members['backend'], {name: bad}):
                self.upload('backend', self.members['backend'])
                self.rejected('package-recovery|agent-wire|timing')

    def test_device_record_id_scope_source_and_result_are_not_trusted_by_digest_alone(self):
        row = self.cases['A05']
        for change in (dict(id='A04'), dict(deviceId='mock'), dict(scope='production'), dict(mode='simulated'),
                       dict(limitations=['unsupported']), dict(source=dict(row['source'], testSha=OTHER)),
                       dict(source=dict(row['source'], candidateJobId=8101)), dict(source=dict(row['source'], checkoutSha=OTHER)),
                       *(dict(result=s) for s in ('skipped', 'blocked', 'cancelled', 'limited', 'failed', 'pending'))):
            self.pin('A05.json', dict(row, **change))
            self.rejected('A05-record')
        self.pin('A05.json', b'{"id":"A04","id":"A05"}')
        self.rejected('duplicate-json-key')
        self.pin('A05.json', b'')
        self.rejected('empty')
        self.pin('A05.json', row)
        (self.data / 'A05.json').unlink()
        with self.assertRaises(FileNotFoundError):
            self.verify()

    def test_bad_measured_results_and_boundary_instead_of_preflight(self):
        for case, change in [('A01', dict(windows=False)), ('A03', dict(duplicateClaims=1)),
                             ('A04', dict(preflight={'boundary': True})), ('A09', dict(undoSteps=19)),
                             ('A11', dict(embedded={})), ('A12', dict(direct_gpu={'result': 'limited'})),
                             ('A14', dict(absentCombinations=7)), ('A17', dict(portable={'coldRollback': False})),
                             ('performance', dict(commandSamples=199)), ('performance', dict(candidate={})),
                             ('ui-soak', dict(reopens=49)), ('ui-soak', dict(continuousSeconds=28799))]:
            row = self.cases[case]
            self.pin(case + '.json', dict(row, observations=dict(row['observations'], **change)))
            with self.subTest(case=case), self.assertRaises((KeyError, check.Rejected)):
                self.verify()
            self.pin(case + '.json', row)
        self.cases['A12']['observations']['mstsc']['targetSha256'] = '9'*64
        self.pin('A12.json', self.cases['A12'])
        self.rejected('graphics-input-targets')

    def test_all_five_modes_required_and_no_missing_or_self_approved_review(self):
        for case in ('A11', 'A12'):
            row = self.cases[case]
            for mode in check.MODES:
                details = row['observations'].copy()
                del details[mode]
                self.pin(case + '.json', dict(row, observations=details))
                self.rejected(case + '-modes')
            self.pin(case + '.json', row)
        for key in check.TOPICS:
            with patch.dict(self.review['topics'], {key: 'pending'}):
                self.rejected('independent-review')
        for bad in (dict(authorized=False), dict(targetChannels=1), dict(localExecution=False),
                    dict(limitations=['blocked']), dict(files={}), dict(testSha=OTHER), dict(deviceId='unknown')):
            with patch.dict(self.review, bad):
                self.rejected('independent-review|device-id')
        with patch.dict(self.review['files']['A01.json'], sha256='1'*64):
            self.rejected('independent-review')

    def test_soak_requires_two_boots_then_only_samples_of_the_second_host(self):
        self.save_records()

        def verify_soak(lines):
            check.isolated_soak('\r\n'.join(lines).encode(), self.trust, SHA)

        verify_soak(self.soak)
        header, first, second, *rest = self.soak
        for boots in ([], [second], [first, second, second], [second, first], [first, 'ready pid=2 workers=0'],
                      ['ready pid=0 workers=0', second], [first, 'ready pid=1 workers=1'], ['extra', second],
                      [first, second + ' more'], [first, second, 'extra']):
            with self.subTest(boots=boots), self.assertRaisesRegex(check.Rejected, 'soak-'):
                verify_soak([header, *boots, *rest])
        for index, line in ((3, first), (7, 'unrecognized'), (8, self.soak[8].replace('"Id": 1', '"Id": 4')),
                            (12, self.soak[12].replace('"viewers": 2', '"viewers": true'))):
            with self.subTest(index=index), self.assertRaisesRegex(check.Rejected, 'soak-'):
                verify_soak([*self.soak[:index], line, *self.soak[index+1:]])

    def test_soak_requires_sample_and_host_objects(self):
        self.save_records()
        sample = json.loads(self.soak[3].removeprefix('SOAK_SAMPLE '))

        def verify_sample(row):
            lines = self.soak.copy()
            lines[3] = 'SOAK_SAMPLE ' + json.dumps(row)
            check.isolated_soak('\n'.join(lines).encode(), self.trust, SHA)

        verify_sample(sample)
        for value in (None, [], 'text', False, 1, 1.5, {}):
            for field, row in (('sample', value), ('host', dict(sample, host=value))):
                with self.subTest(field=field, value=value), self.assertRaisesRegex(check.Rejected, '^soak-types$'):
                    verify_sample(row)

    def test_real_ui_soak_cannot_replace_isolated_soak_or_vice_versa(self):
        for lines in (self.soak[1:], self.soak[:-1], self.soak[:3] + self.soak[4:],
                      [self.soak[0].replace(SHA, OTHER), *self.soak[1:]],
                      [*self.soak[:-1], 'PASS isolated reopen duration_seconds 1'],
                      [*self.soak, 'LIMITED no desktop']):
            self.pin('soak.log', '\n'.join(lines).encode())
            with self.assertRaises(ValueError):
                self.verify()
        self.pin('soak.log', '\n'.join(self.soak).encode())
        (self.data / 'ui-soak.json').unlink()
        with self.assertRaises(FileNotFoundError):
            self.verify()

    def test_unsafe_duplicate_or_foreign_zip_members(self):
        for name in ('../escape', 'Source.TXT'):
            self.upload('host-split', dict(self.members['host-split'], **{name: b'x'}))
            self.rejected('unsafe ZIP member')
            del self.members['host-split'][name]
        self.upload('host-split', self.members['host-split'])
        self.upload('original-rollback', {'original-rollback.json': self.rollback, 'review.json': self.review})
        self.rejected('report-layout')


class WorkflowContract(unittest.TestCase):
    def test_job_and_step_names_are_present_in_workflows(self):
        for kind, expected in check.JOBS.items():
            workflow = 'verify-host-' + kind
            source = (ROOT / '.github/workflows' / (workflow + '.yml')).read_text('utf-8-sig')
            self.assertEqual(re.search(r'^name: (.+)$', source, re.M)[1], check.WORKFLOWS[kind])
            jobs = workflow_jobs(workflow)
            if kind == 'package':
                self.assertIn('uses: ./.github/workflows/build.yml', jobs.pop('desktop'))
                jobs.update(workflow_jobs('build'))
            self.assertEqual(set(jobs), set(expected))
            for role, body in jobs.items():
                with self.subTest(kind=kind, role=role):
                    title = re.search(r'^    name: (.+)$', body, flags=re.M)
                    actual = title[1] if title else role
                    if kind == 'package' and role in ('native', 'package'):
                        actual = 'desktop / ' + actual
                    if role == 'rollback':
                        actual = actual.replace("$" + "{{ needs.candidate.outputs.rollback || 'failed' }}", 'verified')
                    steps = [value if key == 'name' else 'Run ' + value.split(' #', 1)[0]
                             for key, value in re.findall(r'^      - (name|uses): (.+)$', body, flags=re.M)]
                    self.assertEqual(actual, expected[role][0])
                    required = [check.checkout_step(role), *expected[role][1:]]
                    self.assertEqual([s for s in steps if s in required or s.startswith('Run actions/checkout@')], required)
                    if role == 'candidate':
                        setup = next(step for step in steps if step.startswith('Run actions/setup-dotnet@'))
                        self.assertLess(steps.index(setup), steps.index('复验当前绿色包的离线回退兼容性'))
                        self.assertIn('winui3/tests/HostMigrationChecks/Package/verify.py', body)
                    if role == 'original-fault-recovery':
                        commands = re.findall(r'^\s*(?:run: )?python -X utf8 -B -m OriginalFaultRecovery (\w+)$', body, re.M)
                        self.assertEqual(commands, ['prepare', 'seal', *check.FAULT_CASES[:-1], 'fetch', 'ack_recovery'])
                        self.assertIn('name: original-fault-recovery-${{ github.run_id }}-${{ github.run_attempt }}-${{ github.sha }}', body)
                        self.assertIn('path: ${{ runner.temp }}/original-fault-recovery/*.json', body)


if __name__ == '__main__':
    unittest.main()
