"""Read-only candidate evidence check. See OriginalAcceptance/README.md for the trust boundary."""
import argparse
import hashlib
import json
import math
from pathlib import Path
import re
import stat
import tomllib

import check_original_batch_recovery as batch
import check_original_delivery as delivery
from OriginalPhaseUiChecks import evidence as phases
from OriginalPlanUiChecks.evidence import EXPECTED as PLAN_COUNTS
import prepare_host_soak as soak
from summarize_host_soak import summarize
from test_modular_host_delivery import preflight


HERE = Path(__file__).resolve().parent
BASELINE = '71c13dd4496fdf55abe6c57006b74721edaeffd3'
REPO = 'AITNR/Yomori'
MODES = ('mstsc', 'mstscax', 'mstscax_capture', 'embedded', 'direct_gpu')
TOPICS = ('independent', 'ownership', 'resume', 'matrix', 'safety-and-stability', 'migration-and-rollback')
CASES = tuple(f'A{i:02}' for i in range(1, 19)) + ('performance', 'ui-soak')
MAX_REPORT = 8 * 1024 * 1024
# Keep the acceptance criteria independent of the hosted undo writer.
UNDO_COUNTS = dict(moves=11, childReorders=10, undoSteps=20, checkedRevisions=41,
                   exhausted=True, unexpectedStarts=0)
FAULT_CASES = ('locked_terminal_check', 'disconnect_during_dispatch', 'concurrent_control_checks',
               'input_recovery', 'ack_recovery')
WORKFLOWS = {'package': '验证原版 WinUI 与独立后台整包', 'split': '验证前后端分离试验'}
CHECKOUT = 'Run actions/checkout@11d5960a326750d5838078e36cf38b85af677262'
CONTRACT_PATHS = ('winui3/src/Yomori.Contracts/Protocol.cs', 'winui3/src/Yomori.Contracts/HostMigration.cs',
                  'winui3/src/Yomori.Host/HostMigrationTransaction.cs', 'winui3/src/Yomori.Host/HostMigrationStorage.cs')
# REST lists display names (including the reusable workflow prefix), not YAML job IDs.
JOBS = {
    'package': {
        'native': ('desktop / 准备锁定的共享 FreeRDP', '下载并验证共享 FreeRDP 桥接', '上传原生层产物'),
        'package': ('desktop / 编译 + 打包', '上传发布包', '核对并记录两份交付包的版本、字节数和 SHA-256'),
        'candidate': ('候选包同源、原版界面与升级验证', '验证回退清单、隔离与恢复的离线夹具',
                      '核对当前构建与同分支成功祖先的来源及归档摘要',
                      '按运行、尝试次数、提交、版本、大小与 SHA-256 复核两份候选包', '绿色版与安装版升级验证，独立判定冷回退资格',
                      '复验当前绿色包的离线回退兼容性', '在交付包外构建无害测试进程',
                      '核对原版无参主窗口、各页、执行中退出和重接', '复核长期计划回执与候选包身份',
                      '复核原版界面四阶段退出边界与候选包身份', '复核原版跨通道任务与子任务连续撤销及候选包身份'),
        'rollback': ('冷回退独立验收报告 · verified', '核对冷回退资格与实际验证结果'),
    },
    'split': {
        'remote-web': ('remote-web', 'Run ./.github/actions/remote-web-checks'),
        'web-media': ('单路视频发送与同机接收专项', '验证合成帧、实际 RTP 时间戳和连接释放', '验证隐藏候选地址时的端口确认、媒体发送与撤销'),
        'isolated': ('isolated', '校验当前提交的唯一 WinUI 入口、启动路由与整包交付边界',
                     '校验隔离边界与测试工程引用', 'Run ./.github/actions/host-split-checks'),
        'backend': ('backend', '构建独立后端和命令行客户端', 'Rust 代理半帧断开、忙碌拒收和重连接管检查',
                    '临时脚本包中断、取消、锁定回滚和重试', '正式后端无授权拒绝、隔离审批、重连、实际计时与故障恢复',
                    '单独归档长测所需的无害进程并绑定已上传的后端'),
        'original-batches': ('original-batches', '构建百批次专用后端、客户端和无害审批夹具', '百批次恢复离线模拟',
                             '原版百批次恢复、分页、重接防重发和结算判据', '归档百批次来源、日志与脱敏证据'),
        'original-contracts': ('original-contracts', '验证完整模块化、日历 V2、Runner 与 Rust golden',
                               '核对长期计划选择标签', '归档原版契约验证结果'),
        'original-fault-recovery': ('original-fault-recovery', '核对故障恢复来源与离线模拟', '构建隔离故障恢复夹具',
                                    *FAULT_CASES[:-1], '核对 ACK 后端祖先', 'ack_recovery', '归档隔离故障恢复证据'),
    },
}


class Rejected(ValueError):
    """Only fixed public labels, never input values, paths or log contents."""


def require(ok, label):
    if not ok:
        raise Rejected(label)


def exact(value, expected, label):
    # Strict even for nested bool/int/float fields, unlike Python dict equality.
    require(json.dumps(value, sort_keys=True, allow_nan=False) ==
            json.dumps(expected, sort_keys=True, allow_nan=False), label)


def parse(data):
    def unique(pairs):
        result = dict(pairs)
        require(len(result) == len(pairs), 'duplicate-json-key')
        return result

    def number(raw):
        value = float(raw)
        require(math.isfinite(value), 'non-finite')
        return value

    return json.loads(data, object_pairs_hook=unique, parse_float=number, parse_constant=number)


def read(path):
    with soak.ordinary(path).open('rb') as stream:
        data = stream.read(MAX_REPORT + 1)
    require(0 < len(data) <= MAX_REPORT, 'empty-or-oversized-record')
    return data


def file_info(data):
    return dict(bytes=len(data), sha256=hashlib.sha256(data).hexdigest())


def member(archive, name):
    require(0 < archive.getinfo(name).file_size <= MAX_REPORT, 'empty-or-oversized-member')
    return archive.read(name)


def successful(row):
    return row['status'] == 'completed' and row['conclusion'] == 'success'


def records(root, key):
    page = parse(read(root / (key + '.json')))
    rows = page[key]
    require(isinstance(rows, list) and soak.positive(page['total_count']) and
            page['total_count'] == len(rows), 'missing-or-truncated-' + key)
    require(all(soak.positive(row['id']) for row in rows) and
            len({row['id'] for row in rows}) == len(rows), 'duplicate-or-invalid-' + key)
    return rows


def checked_out(path, sha):
    # Keep only checkout v4's final command and its output. A SHA elsewhere in
    # the log or in REST head_sha cannot establish what that command returned.
    lines = [re.sub(r'^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?Z\s+', '', line.strip())
             for line in read(path).decode('utf-8-sig').splitlines()]
    git = r'(?:(?:[A-Za-z]:[\\/]|/)[^"\r\n]*[\\/])?git(?:\.exe)?'
    command = rf'''(?:\[command\])?(?:"{git}"|{git}) log -1 --format=(?:%H|'%H'|"%H")'''
    require(len(lines) == 2 and re.fullmatch(command, lines[0]), 'checkout-command')
    require(lines[1] in (sha, "'" + sha + "'"), 'actual-checkout')
    return lines[1].strip("'")


def checkout_step(role):
    return 'Run actions/checkout@v4' if role in ('native', 'package') else CHECKOUT


class Run:
    """Authenticated REST snapshots are supplied out of band. Never load them from ZIPs."""

    def __init__(self, kind, trusted, evidence, sha):
        root = soak.ordinary(trusted / kind, directory=True)
        self.evidence = evidence
        run = parse(read(root / 'run.json'))
        self.run = run
        self.branch = run['head_branch']
        self.workflow = f'.github/workflows/verify-host-{kind}.yml'
        require(run['repository']['full_name'] == run['head_repository']['full_name'] == REPO and
                soak.positive(run['repository']['id']) and soak.positive(run['head_repository']['id']) and
                run['repository']['id'] == run['head_repository']['id'] and
                run['event'] == 'push' and run['path'] == self.workflow and run['name'] == WORKFLOWS[kind] and
                run['head_sha'] == sha and
                re.fullmatch('codex/host-split-[^/]+', self.branch) and successful(run) and
                soak.positive(run['id']) and soak.positive(run['run_attempt']), kind + '-run')
        self.identity = dict(runId=run['id'], attempt=run['run_attempt'], headSha=sha)
        self.jobs = {}
        jobs = records(root, 'jobs')
        by_name = {job['name']: job for job in jobs}
        require(len(by_name) == len(jobs) and all(successful(job) for job in jobs), kind + '-jobs')
        for job in jobs:
            exact([job['run_id'], job['run_attempt'], job['head_sha']],
                  [run['id'], run['run_attempt'], sha], kind + '-job-source')
        for role, (name, *required) in JOBS[kind].items():
            require(name in by_name, 'missing-job-' + role)
            job = by_name[name]
            steps = job['steps']
            checkout = [row for row in steps if row['name'].startswith('Run actions/checkout@')]
            require(len(checkout) == 1 and checkout[0]['name'] == checkout_step(role) and
                    successful(checkout[0]), 'checkout-' + role)
            selected = [row for row in steps if row['name'] in required or row is checkout[0]]
            require([row['name'] for row in selected] == [checkout_step(role), *required] and
                    all(successful(row) and soak.positive(row['number']) for row in selected) and
                    all(a['number'] < b['number'] for a, b in zip(selected, selected[1:])), 'step-' + role)
            actual = checked_out(root / f"checkout-{job['id']}.log", sha)
            self.jobs[role] = dict(id=job['id'], checkoutSha=actual)
        require(len(self.jobs) == len(jobs), kind + '-unknown-job')
        self.items = records(root, 'artifacts')

    def item(self, kind):
        return artifact(self.items, self.identity, kind, self.run)

    def archive(self, kind):
        return soak.archive(self.evidence / (kind + '.zip'), self.item(kind))

    def report(self, kind):
        with self.archive(kind) as archive:
            require(archive.namelist() == [kind + '.json'], 'report-layout-' + kind)
            return parse(member(archive, kind + '.json'))

    def provenance(self):
        return dict(self.identity, workflow=self.workflow, jobs=self.jobs)


def artifact(items, identity, kind, run):
    name = kind if kind == 'app-package' else kind + '-{runId}-{attempt}-{headSha}'.format(**identity)
    matches = [row for row in items if row['name'] == name]
    require(len(matches) == 1, 'missing-or-ambiguous-' + kind)
    row, = matches
    origin = row['workflow_run']
    exact([origin['id'], origin['head_sha'], origin['head_branch'], origin['repository_id'], origin['head_repository_id']],
          [identity['runId'], identity['headSha'], run['head_branch'], run['repository']['id'], run['head_repository']['id']],
          'artifact-source-' + kind)
    require(row['expired'] is False and soak.positive(row['size_in_bytes']) and
            re.fullmatch('sha256:[0-9a-f]{64}', row['digest']), 'artifact-' + kind)
    return row


def phase_report(run, identity):
    report = run.report('original-phases')
    local = {}
    for mode in phases.MODES:
        elapsed = report['localUi'].get(mode, {}).get('elapsedMs')
        require(soak.positive(elapsed), 'phase-duration')
        points = {name: dict(claims=int(i > 0), starts=int(i >= 2), settlements=0, workerExited=int(i == 3),
                             paused=int(i in (1, 3)), frontendExit=int(mode == 'crash'), reconnected=1, viewers=0)
                  for i, name in enumerate(phases.PHASES)}
        local[mode] = dict(points=points, final=phases.FINAL, elapsedMs=elapsed)
    # A modal confirmation before claim is not an in-flight preflight exit.
    coverage = dict(batches=2, preflightInFlight=0, twoChannels=0, mediaAndInputRelease=0)
    exact(report, dict(identity, localUi=local, coverage=coverage), 'phase-boundaries')


def packages(run):
    item = run.item('app-package')
    identity = dict(run.identity, artifactId=item['id'])
    env = dict(GITHUB_RUN_ID=str(identity['runId']), GITHUB_RUN_ATTEMPT=str(identity['attempt']),
               GITHUB_SHA=identity['headSha'], PACKAGE_ID=str(identity['artifactId']), CANDIDATE_RESULT='success',
               ROLLBACK_STATUS='verified', ROLLBACK_SOURCE='previous')
    exact(run.report('original-rollback'), delivery.rollback_report(env), 'cold-rollback')
    data = run.report('original-delivery')
    version = data['version']
    require(re.fullmatch(r'[0-9]+(?:[.][0-9]+){2}(?:-[0-9A-Za-z.-]+)?', version), 'package-version')
    names = delivery.package_names(version)
    files = {}
    with run.archive('app-package') as archive:
        require(set(archive.namelist()) == set(names.values()), 'package-layout')
        for name in names.values():
            size = archive.getinfo(name).file_size
            require(size > 0, 'empty-package')
            with archive.open(name) as stream:
                files[name] = dict(bytes=size, sha256=hashlib.file_digest(stream, 'sha256').hexdigest())
    require(len({entry['sha256'] for entry in files.values()}) == 2, 'duplicate-package')
    identity['artifactSha256'] = item['digest'][7:]
    exact(data, dict(identity, version=version, artifact='app-package', files=files), 'delivery')
    ui = run.report('original-ui')
    groups = [delivery.sanitize_ui(ui.pop(group)) for group in delivery.UI_GROUPS]
    require(all(320 <= p['width'] <= 8192 and 240 <= p['height'] <= 8192
                for group in groups for p in group.values()), 'ui-dimensions')
    require({p['sha256'] for p in groups[0].values()} != {p['sha256'] for p in groups[1].values()}, 'ui-reuse')
    pair = {role: files[name] for role, name in names.items()}
    exact(ui, dict(identity, packages=pair), 'ui-source')
    candidate = dict(identity, version=version)
    exact(run.report('original-plan'), dict(candidate, counts=PLAN_COUNTS), 'plan')
    phase_report(run, candidate)
    exact(run.report('original-undo'), dict(candidate, counts=UNDO_COUNTS), 'undo')
    return dict(candidate, packages=pair)


WGC = 'PASS WGC fixture: visible and cloaked, first, resize, cover, uncover, stop, reattach, release'
PROBE = (
    'PASS continuous calendar eight dates, seven offers, duplicate ticks, year rollover',
    'PASS calendar edit while preflight suspended, stale offer and late diagnostics suppressed',
    'PASS calendar midnight, daily/weekly/date/rest, 20s vs 21s, sleep, zone, DST gap/fold, stale generation, manual rerun',
    'PASS controlled calendars=100 claims=100 replays=100 starts=100 results=100 simulated-notices=300',
    'PASS control reconnects=50 duplicates=50 conflicts=50 unknown=50 stale=50 bookmarks=630 starts=1 results=1',
    'PASS isolated owner, timer, V2 claim, simulated execution, detach, drop, replay and reattach',
)
BACKEND = (
    'PASS handshake, exclusive owner, local authorization, revisions, settings and V2 edits',
    'PASS headless real clock, starts=3 results=3 claims=3',
    'PASS agent loopback: offline before claim, ACK, stale terminal, conditional stop, lost connection',
    'PASS live worker after host crash, changed evidence held, exit observed without replay or settlement',
    'PASS full calendar snapshot: 53 tasks, 103 slots, three ordered pages',
    'PASS slow watch across host restart, full replacement snapshot and no write replay',
)
RECOVERY = ('interrupted', 'mismatch', 'stale', 'cancel before publish', 'locked final marker', 'retry')
WIRE_CASES = [
    dict(case='cancelled', phase='stopped', finished_on_same_frame=True),
    dict(case='idle_after_terminal', phase='stopped'),
    dict(case='completed', phase='done', finished_on_same_frame=True),
    dict(case='busy_rejection', ack=False, runner_frames=0),
    dict(case='idle_after_terminal', phase='done'),
    dict(case='active_reconnect_stop', active_id_matched=True, historic_id_distinct=True,
         agent_stopped=True, controller_receipt_verified=False),
    dict(case='completed', phase='done', finished_on_same_frame=True),
    dict(case='unterminated_command', no_active_or_last_id=True),
]


def log(data, label, expected=()):
    lines = data.decode('utf-8-sig').splitlines()
    require(lines and all(lines.count(line) == 1 for line in expected) and not any(
        re.match(r'\s*(?:LIMITED|BLOCKED|SKIP(?:PED)?|CANCEL(?:L?ED)?|FAIL(?:ED)?|ERROR)\b', line, re.I)
        for line in lines), label)
    return lines


def timing(lines):
    rows = [parse(line.removeprefix('CONTROL_TIMING ')) for line in lines if line.startswith('CONTROL_TIMING ')]
    require(len(rows) == 6, 'timing-rounds')
    for i, row in enumerate(rows):
        samples = row['samples_ns']
        ids = [row[key] for key in ('host', 'client', 'worker')]
        require(len(samples) == 200 and all(map(soak.positive, samples)) and len(set(ids)) == 3 and
                all(map(soak.positive, ids)) and ids == [rows[0][k] for k in ('host', 'client', 'worker')], 'timing-samples')
        values = sorted(samples)
        exact([row[k] for k in ('round', 'method', 'p50_ns', 'p95_ns', 'max_ns')],
              [1 + i // 2, ('snapshot', 'surface-renew')[i % 2], values[99], values[189], values[-1]], 'timing')


def source_contract(root, run):
    # Mirror check_workspace_rollback.source_contract using independent, offline REST snapshots.
    tree = parse(read(root / 'tree.json'))
    commit = run['head_commit']
    require(commit['id'] == run['head_sha'] and tree['sha'] == commit['tree_id'] and
            re.fullmatch('[a-f0-9]{40}', tree['sha']) and tree['sha'] != '0' * 40 and
            tree['truncated'] is False and type(tree['tree']) is list, 'ack-tree')
    entries = {item['path']: item for item in tree['tree']}
    require(len(entries) == len(tree['tree']) and 'winui3/src/Yomori.App/Views/WorkspaceWindow.cs' not in entries,
            'ack-tree-layout')
    require(all(path in entries and entries[path]['type'] == 'blob' and
                re.fullmatch('[a-f0-9]{40}', entries[path]['sha']) and entries[path]['sha'] != '0' * 40
                for path in CONTRACT_PATHS), 'ack-contract')
    return tuple(entries[path]['sha'] for path in CONTRACT_PATHS)


def check_ancestor_payload(archive):
    # OriginalFaultRecovery.ancestor.stage and inspect_pair, without extracting or running the payload.
    programs = {f'{role}/{app}.exe' for role, app in soak.ROLES.items()}
    for entry in archive.infolist():
        require(not entry.external_attr & stat.FILE_ATTRIBUTE_REPARSE_POINT, 'ack-linked-member')
        if entry.is_dir() or entry.filename == 'source.txt' or entry.filename in soak.DIAGNOSTICS:
            continue
        leaf = entry.filename.rsplit('/', 1)[-1].lower()
        require(entry.filename.startswith(('server/', 'client/')) and
                not leaf.startswith(('hostworker.', 'hostprogramfixture.', 'microsoft.ui.xaml.', 'yomori.app.')) and
                leaf != 'yomori.dll' and (not leaf.endswith('.exe') or entry.filename in programs), 'ack-member')
    members = set(archive.namelist())
    for role, program in soak.ROLES.items():
        required = [program + suffix for suffix in soak.SUFFIXES] + ['Yomori.Contracts.dll', 'Yomori.Transport.dll']
        for leaf in required:
            path = f'{role}/{leaf}'
            require(path in members and archive.getinfo(path).file_size > 0, 'ack-archive')
    for assembly in ('Yomori.Contracts.dll', 'Yomori.Transport.dll'):
        hashes = set()
        for role in soak.ROLES:
            path = f'{role}/{assembly}'
            with archive.open(path) as stream:
                hashes.add(hashlib.file_digest(stream, 'sha256').digest())
        require(len(hashes) == 1, 'ack-mixed-pair')
    require(archive.testzip() is None, 'ack-corrupt-archive')


def ack_ancestor(trusted, run, package):
    # A separate backend archive for ACK recovery, never a cold rollback decision.
    root = soak.ordinary(trusted / 'ancestor', directory=True)
    old = parse(read(root / 'run.json'))
    sha, head = old['head_sha'], run.identity['headSha']
    repo_id = run.run['repository']['id']
    exact([old['repository']['id'], old['head_repository']['id']], [repo_id, repo_id], 'ack-ancestor')
    require(old['repository']['full_name'] == old['head_repository']['full_name'] == REPO and
            old['name'] == WORKFLOWS['split'] and
            old['path'] == run.workflow and old['head_branch'] == run.branch and old['event'] == 'push' and
            successful(old) and re.fullmatch('[a-f0-9]{40}', sha) and sha not in (head, '0' * 40) and
            all(soak.positive(old[k]) for k in ('id', 'run_attempt', 'run_number', 'workflow_id')) and
            soak.positive(run.run['run_number']) and old['run_number'] < run.run['run_number'] and
            soak.positive(run.run['workflow_id']) and old['workflow_id'] == run.run['workflow_id'] and
            old['id'] not in (run.identity['runId'], package.identity['runId']), 'ack-ancestor')
    compare = parse(read(root / 'compare.json'))
    commits = [commit['sha'] for commit in compare['commits']]
    require(compare['status'] == 'ahead' and compare['base_commit']['sha'] == compare['merge_base_commit']['sha'] == sha
            and commits and commits[-1] == head and sha not in commits and len(set(commits)) == len(commits)
            and all(re.fullmatch('[a-f0-9]{40}', s) and s != '0' * 40 for s in commits)
            and soak.positive(compare['ahead_by']) and len(commits) <= compare['ahead_by'], 'ack-ancestry')
    exact([compare['behind_by'], compare['total_commits']], [0, compare['ahead_by']], 'ack-ancestry')
    require(source_contract(root, old) == source_contract(trusted / 'split', run.run), 'ack-contract')
    identity = dict(runId=old['id'], attempt=old['run_attempt'], headSha=sha)
    item = artifact(records(root, 'artifacts'), identity, 'backend', old)
    require(all(item['id'] != other['id'] and item['digest'] != other['digest']
                for other in run.items + package.items), 'ack-archive-reuse')
    with soak.archive(run.evidence / 'ancestor-backend.zip', item) as archive:
        soak.check_source(member(archive, 'source.txt'), identity)
        check_ancestor_payload(archive)
    return dict(identity, artifactId=item['id'], size=item['size_in_bytes'], sha256=item['digest'][7:])


def fault_checks(run, trusted, package):
    from OriginalFaultRecovery.evidence import read_report

    with run.archive('original-fault-recovery') as archive:
        require(set(archive.namelist()) == {case + '.json' for case in FAULT_CASES}, 'fault-layout')
        for case in FAULT_CASES:
            row = read_report(member(archive, case + '.json'), scenario=case, head_sha=run.identity['headSha'],
                              run_id=run.identity['runId'], attempt=run.identity['attempt'])
            expected = ack_ancestor(trusted, run, package) if case == 'ack_recovery' else None
            exact(row['ancestor'], expected, 'fault-ancestor')


def split_checks(run, trusted, package):
    from check_original_contracts import validate_evidence

    validate_evidence(run.report('original-contracts'), run.identity)
    fault_checks(run, trusted, package)
    with run.archive('host-split') as archive:
        soak.check_source(member(archive, 'source.txt'), run.identity)
        log(member(archive, 'probe.log'), 'isolated-probe', PROBE)
        require(log(member(archive, 'wgc.log'), 'wgc') == [WGC], 'wgc')
    with run.archive('original-batches') as archive:
        soak.check_source(member(archive, 'source.txt'), run.identity)
        batch.validate_evidence(parse(member(archive, 'original-batch-recovery/evidence.json')))
        offline = log(member(archive, 'original-batch-recovery/offline.log'), 'batch-offline')
        require(offline[-1] == 'OK' and any(re.fullmatch(r'Ran [1-9][0-9]* tests in [0-9.]+s', s)
                                           for s in offline), 'batch-offline')
        live = log(member(archive, 'original-batch-recovery/live.log'), 'batch-live')
        stages = ['calendar', 'settled=25', 'settled=50', 'settled=75', 'settled=100',
                  'PASS 100 batches, 100 notices per category, caller discarded Control output']
        require(len(live) == len(stages) and all(re.fullmatch(
            'batch recovery ' + re.escape(stage) + r' requests=[1-9][0-9]* elapsed_s=[0-9]+\.[0-9]', line)
            for line, stage in zip(live, stages)), 'batch-live')
    with run.archive('backend') as archive:
        soak.check_source(member(archive, 'source.txt'), run.identity)
        wire = parse(member(archive, 'agent-wire.json'))
        cargo = tomllib.loads((HERE.parent / 'agent-rs/Cargo.toml').read_text('utf-8'))
        exact(wire, dict(test_scope='rust_binary_loopback_tcp_current_windows_session',
                         agent_version=cargo['package']['version'], agent_sha256=soak.sha256(wire['agent_sha256']),
                         cases=WIRE_CASES), 'agent-wire')
        log(member(archive, 'package-recovery.log'), 'package-recovery', ['PASS package recovery ' + s for s in RECOVERY])
        timing(log(member(archive, 'backend.log'), 'backend', BACKEND))
        source, _, kit = soak.read_trust(trusted / 'split', run.identity['headSha'])
        files = soak.read_kit(run.evidence / 'host-soak.zip', source, kit)
        with run.archive('host-soak') as bundle:
            exact(parse(member(bundle, 'soak.json')), dict(source, schema=1, files=files), 'soak-manifest')
        payload = {name for name in archive.namelist() if not name.endswith('/') and
                   (name == 'source.txt' or name.startswith(('server/', 'client/')))}
        require({'backend/' + name for name in payload} == files.keys() - soak.WORKER, 'soak-inventory')
        for name in payload:
            with archive.open(name) as stream:
                require(hashlib.file_digest(stream, 'sha256').hexdigest() == files['backend/' + name], 'soak-payload')


def isolated_soak(data, trusted, sha):
    lines = log(data, 'soak')
    require(lines[0].startswith('SOAK_SOURCE '), 'soak-source')
    parse(lines[0].split(' ', 1)[1])
    # check_backend boots once to complete the wizard, then boots the sampled host.
    require(len(lines) == 1 + 2 + 51 + 1 and lines[-1] == 'PASS isolated reopen duration_seconds 28800',
            'soak-output')
    ready = [re.fullmatch(r'ready pid=([1-9][0-9]*) workers=0', line) for line in lines[1:3]]
    require(all(ready), 'soak-ready')
    pid = int(ready[1][1])
    for line in lines[3:-1]:
        require(line.startswith('SOAK_SAMPLE '), 'soak-output')
        row = parse(line.split(' ', 1)[1])
        require(isinstance(row, dict) and isinstance(row.get('host'), dict), 'soak-types')
        require(row.keys() == {'cycle', 'viewers', 'elapsed', 'host', 'retired', 'client_ns', 'epoch'} and
                row['host'].keys() == {'Id', 'Start', 'HandleCount', 'Threads', 'PrivateMemorySize64', 'WorkingSet64'}
                and type(row['cycle']) is int and type(row['viewers']) is int and
                type(row['elapsed']) in (int, float), 'soak-types')
        require(row['host']['Id'] == pid, 'soak-ready-pid')
    summarize(lines, '8h', trusted=trusted / 'split', head_sha=sha)


# Minimum redacted observations for external, authorized tests. The reviewer checks
# their underlying records as well as the remaining details of sections 12 and 13.
OBSERVATIONS = {
    'A01': dict(frontendModules=0, windows=0, standaloneReadWrite=True, exited=True),
    'A02': dict(writers=1, clocks=1, listeners=1, concurrent=True, otherSessionRejected=True,
                otherDirectoryRejected=True, legacyConflictBlocked=True),
    'A03': dict(daily=True, weekly=True, date=True, restStarts=0, duplicateClaims=0, missingResults=0),
    'A04': {phase: {exit_mode: dict(sameHost=True, sameBatch=True, duplicateStarts=0,
                                   duplicateSettlements=0, released=True)
                    for exit_mode in ('close', 'terminate')}
            for phase in ('preflight', 'dispatched', 'running', 'settling')},
    'A05': dict(slowSubscriber=True, cache=True, paging=True, resync=True, newEpoch=True, staleWrites=0),
    'A06': dict(conflictRejected=True, lostReplyRecovered=True, lateAck=True, refusedAck=True,
                postWriteFailure=True, duplicateStarts=0),
    'A07': dict(channel=True, batch=True, scriptOnly=True, pauseResume=True, preflightSettlements=1,
                otherChannelContinued=True, duplicateSettlements=0),
    'A08': dict(midnight=True, timeZone=True, dst=True, resume=True, editDuringPreflight=True,
                manualRerun=True, unintendedStarts=0),
    'A09': dict(undoSteps=20, tasksAndChildren=True, restoredChannelsAndOrder=True, conflict=True,
                migrationInterruptions=True, originalsIntact=True, unexpectedStarts=0),
    'A10': dict(intent=True, write=True, receipt=True, release=True, recovered=True,
                unresolvedVisible=True, replays=0, falseCompletions=0),
    'A11': dict(firstFrame=True, switched=True, poppedOut=True, fullscreen=True, minimized=True,
                reattached=True, released=True, wrongTargets=0),
    'A12': dict(dpi=True, relative=True, focusLoss=True, disconnect=True, arbitration=True,
                expiredGrantRejected=True, correctLanding=True, released=True, stuckKeys=0, wrongTargets=0),
    'A13': dict(identity=True, integrity=True, protocol=True, mixedPackage=True, staleActivation=True,
                unapprovedRepairs=0, privilegedSideEffects=0),
    'A14': dict(absentCombinations=8, openCombinations=8, reconnectCombinations=8, agentNotices=0,
                duplicateNotices=0, archive=True, replay=True, modelReleased=True),
    'A15': dict(chineseAndSpaces=True, mirrorUnavailable=True, cancelled=True, interruption=True,
                credentialsIsolated=True, programRestored=True, configPreserved=True),
    'A16': dict(wizard=True, privacyDeclined=True, trayUnavailable=True, exitUi=True, exitAll=True,
                autoExit=True, signOutAndIn=True),
    'A17': {role: dict(fresh=True, overwrite=True, moved=True, legacyUpgrade=True, locked=True,
                       interrupted=True, mixedRejected=True, coldRollback=True, dataPreserved=True, originalUiOnly=True)
            for role in ('setup', 'portable')},
    'A18': dict(localAndRemoteSeparate=True, pageLeft=True, emergencyStop=True, revoked=True, staleRequestsApplied=0),
}


def observations(case, data):
    if case in ('A11', 'A12'):
        require(data.keys() == set(MODES), case + '-modes')
        targets = {}
        for mode in MODES:
            row = data[mode]
            targets[mode] = soak.sha256(row.pop('targetSha256'))
            soak.sha256(row.pop('pixelsSha256' if case == 'A11' else 'landingSha256'))
            exact(row, OBSERVATIONS[case], case + '-' + mode)
        return targets
    if case == 'ui-soak':
        seconds, cycles = data.pop('continuousSeconds'), data.pop('reopens')
        require(soak.positive(seconds) and seconds >= 28800 and soak.positive(cycles) and cycles >= 50, case)
        exact(data, dict(alternatedSingleMulti=True, resourceTrendReviewed=True, orphanHosts=0,
                         leakedLeases=0, sustainedGrowth=False), case)
    elif case == 'performance':
        # Require actual measurements and a paired comparison. Suggested thresholds stay with the reviewer.
        for key in ('querySamples', 'commandSamples', 'rounds'):
            n = data.pop(key)
            require(soak.positive(n) and n >= (3 if key == 'rounds' else 200), case)
        for key in ('queryP95Us', 'commandP95Us', 'restoreP95Us'):
            require(soak.positive(data.pop(key)), case)
        for name in ('baseline', 'candidate'):
            row = data.pop(name)
            require(row.keys() == {'fps', 'frameP95Us', 'inputP95Us', 'cpuPercent', 'privateBytes',
                                   'dedicatedGpuBytes', 'sharedGpuBytes'} and
                    all(type(n) in (int, float) and math.isfinite(n) and n >= 0 for n in row.values()) and
                    all(row[k] > 0 for k in ('fps', 'frameP95Us', 'inputP95Us', 'privateBytes')), case)
        exact(data, dict(sameWorkload=True, warmedUp=True), case)
    else:
        exact(data, OBSERVATIONS[case], case)


def device_records(evidence, trusted, sha, package, split, pair):
    review = parse(read(trusted / 'review.json'))
    require(re.fullmatch('[0-9a-f]{16}', review['reviewerId']), 'anonymous-reviewer-id')
    device = review['deviceId']
    require(re.fullmatch('[0-9a-f]{16}', device), 'anonymous-device-id')
    checkout = checked_out(trusted / 'device-checkout.log', sha)
    source = dict(productSha=sha, testSha=sha, checkoutSha=checkout, package=pair,
                  workflow=package.workflow, candidateJobId=package.jobs['candidate']['id'])
    channels = review['targetChannels']
    require(soak.positive(channels) and channels >= 2, 'independent-review-channels')
    hashes = {}
    targets = {}
    for case in CASES:
        name = case + '.json'
        raw = read(evidence / name)
        hashes[name] = file_info(raw)
        row = parse(raw)
        details = row.pop('observations')
        exact(row, dict(id=case, source=source, result='passed', mode='authorized-device',
                        deviceId=device, scope='isolated-copy', limitations=[]), case + '-record')
        targets[case] = observations(case, details)
    require(targets['A11'] == targets['A12'], 'graphics-input-targets')
    data = read(evidence / 'soak.log')
    hashes['soak.log'] = file_info(data)
    isolated_soak(data, trusted, sha)
    exact(review, dict(schema=1, branch=package.branch, productSha=sha, testSha=sha, checkoutSha=checkout,
                       package=package.provenance(), split=split.provenance(), delivery=pair,
                       reviewerId=review['reviewerId'], deviceId=device, localExecution=True,
                       targetChannels=channels, authorized=True, limitations=[], files=hashes,
                       topics={topic: 'approved' for topic in TOPICS}), 'independent-review')


def verify(evidence, trusted, sha):
    require(re.fullmatch('[a-f0-9]{40}', sha) and sha not in (BASELINE, '0' * 40), 'candidate-sha')
    roots = [soak.ordinary(p, directory=True).resolve(strict=True) for p in (evidence, trusted)]
    require(not roots[0].is_relative_to(roots[1]) and not roots[1].is_relative_to(roots[0]), 'external-trust')
    package, split = (Run(kind, trusted, evidence, sha) for kind in ('package', 'split'))
    require(package.branch == split.branch and package.identity['runId'] != split.identity['runId'] and
            package.run['repository']['id'] == split.run['repository']['id'], 'run-pair')
    require(not {v['id'] for v in package.jobs.values()} & {v['id'] for v in split.jobs.values()} and
            not {v['id'] for v in package.items} & {v['id'] for v in split.items}, 'cross-run-id-reuse')
    pair = packages(package)
    split_checks(split, trusted, package)
    device_records(evidence, trusted, sha, package, split, pair)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('evidence', type=Path)
    parser.add_argument('--trusted', type=Path, required=True)
    parser.add_argument('--head-sha', required=True)
    args = parser.parse_args(argv)
    try:
        verify(args.evidence, args.trusted, args.head_sha)
    except Exception as error:
        # Filesystem and parser errors can contain paths, account names and raw evidence.
        print('BLOCKED candidate evidence:', str(error) if isinstance(error, Rejected) else type(error).__name__)
        return 1
    code, status = preflight(['--require-acceptance'])
    print('Evidence checked. Separate human decision required.', status)
    return code


if __name__ == '__main__':
    raise SystemExit(main())
