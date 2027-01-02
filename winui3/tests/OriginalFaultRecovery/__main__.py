"""Run from winui3/tests on a disposable Windows Actions runner. No local mode."""
import ctypes
import json
import os
from pathlib import Path
import re
import subprocess
import sys

import check_workspace_input_recovery as inputs
import prepare_host_soak as files
from . import ancestor, scenarios
from .evidence import JOB, SCENARIOS, hex_string, require, validate_report


def guard(env, action):
    require(action in (*SCENARIOS, 'prepare', 'seal', 'fetch'), 'action')
    require(sys.platform == 'win32' and sys.version_info >= (3, 12) and __debug__, 'windows-python')
    branch = env['GITHUB_REF_NAME']
    require(env['GITHUB_ACTIONS'] == 'true' and env['RUNNER_ENVIRONMENT'] == 'github-hosted' and
            env['RUNNER_OS'] == 'Windows' and env['GITHUB_JOB'] == JOB and env['GITHUB_EVENT_NAME'] == 'push' and
            env['GITHUB_REPOSITORY'] == ancestor.REPO and re.fullmatch('codex/host-split-[^/]+', branch) and
            env['GITHUB_REF'] == 'refs/heads/' + branch and env['GITHUB_WORKFLOW_REF'] ==
            f"{ancestor.REPO}/{ancestor.WORKFLOW}@{env['GITHUB_REF']}", 'hosted-push')
    require(all(re.fullmatch('[1-9][0-9]*', env[k]) for k in
                ('GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT', 'GITHUB_REPOSITORY_ID')), 'run-identity')
    require(bool(env.get('GH_TOKEN')) == (action == 'fetch') and not env.get('GITHUB_TOKEN') and
            not env.get('YOMORI_PROGRAM_APPROVAL'), 'ambient-permission')
    sha = env['GITHUB_SHA']
    require(hex_string(sha, 40) and env['GITHUB_WORKFLOW_SHA'] == sha, 'workflow-revision')
    return dict(headSha=sha, runId=int(env['GITHUB_RUN_ID']), attempt=int(env['GITHUB_RUN_ATTEMPT']))


def clean_environment():
    # Also restrict inherited environments of Control and the approval fixture.
    allowed = {'SYSTEMROOT', 'WINDIR', 'PATH', 'TEMP', 'TMP', 'LOCALAPPDATA', 'APPDATA', 'USERPROFILE',
               'PROGRAMDATA', 'PROGRAMFILES', 'PROGRAMFILES(X86)', 'PROGRAMW6432', 'DOTNET_ROOT', 'DOTNET_ROOT_X64'}
    for key in list(os.environ):
        if key.upper() not in allowed:
            del os.environ[key]


def known_base():
    value = ctypes.create_unicode_buffer(32768)
    require(ctypes.windll.shell32.SHGetFolderPathW(None, 28, None, 0, value) == 0, 'known-folder')
    local = inputs.source_path(value.value)
    require(local == Path(os.environ['LOCALAPPDATA']) and local.resolve(strict=True) == local, 'local-data')
    base = inputs.workspace_base()
    require(base == local / 'Yomori' / 'HostWorkspaces' and base.resolve(strict=True) == base, 'workspace-parent')
    return base


def manifest(work, source):
    result = {'source': source, 'backend': ancestor.inspect_pair(work / 'backend')}
    for role, app in [('worker', 'HostWorker'), ('program-fixture', 'HostProgramFixture')]:
        paths = dict(files.inventory(work / role))
        require(all(paths[app + ext].stat().st_size > 0 for ext in files.SUFFIXES), 'fixture')
        result[role] = {k: files.digest(p) for k, p in paths.items()}
    return result


def run_case(action, work, source, checkout, output):
    record = dict(schema=1, scenario=action, job=JOB, **source, checkout=checkout, mode='hosted-isolated',
                  status='failed', reason='setup', observations={}, ancestor=None)
    try:
        clean_environment()
        require(json.loads(files.ordinary(work / 'manifest.json').read_bytes()) == manifest(work, source),
                'changed-publish')
        if action == 'ack_recovery':
            record['reason'] = 'ancestor'
            record['ancestor'] = ancestor.stage(work, source)
            if record['ancestor'] is None:
                record.update(status='blocked', reason='no-compatible-ancestor')
                print('::warning::ACK recovery blocked. No compatible successful backend ancestor.')
                return 0
        record['reason'] = 'workspace'
        base = known_base()
        record['reason'] = 'scenario'
        observations = scenarios.execute(action, work, base)
        candidate = dict(record, observations=observations, status='passed', reason='')
        validate_report(candidate, scenario=action, head_sha=source['headSha'],
                        run_id=source['runId'], attempt=source['attempt'])
        record = candidate
        return 0
    except Exception as error:
        print('::error::', action, record['reason'], type(error).__name__)
        return 1
    finally:
        with (output / (action + '.json')).open('x', encoding='utf-8') as dest:
            json.dump(record, dest, sort_keys=True, allow_nan=False)
        print(action, record['status'], record['reason'])


def main(action):
    env = os.environ
    source = guard(env, action)
    root = Path(__file__).resolve().parents[3]
    require(root == Path(env['GITHUB_WORKSPACE']).resolve(strict=True), 'checkout-path')
    checkout = subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=root, text=True, timeout=15).strip()
    require(checkout == source['headSha'], 'checkout-head')
    temp = inputs.source_path(env['RUNNER_TEMP'])
    work = temp / f"fault-{source['runId']}-{source['attempt']}"
    output = temp / JOB
    if action == 'prepare':
        work.mkdir()
        output.mkdir()
        return 0
    for path in (work, output):
        require(files.ordinary(path, directory=True).resolve(strict=True) == path, 'scratch')
    if action == 'seal':
        with (work / 'manifest.json').open('x', encoding='ascii') as dest:
            json.dump(manifest(work, source), dest)
        return 0
    if action == 'fetch':
        ancestor.fetch(work, source, env)
        return 0
    return run_case(action, work, source, checkout, output)


if __name__ == '__main__':
    try:
        command, = sys.argv[1:]
        raise SystemExit(main(command))
    except Exception as exc:
        print('::error::Fault recovery prerequisite failed', type(exc).__name__)
        raise SystemExit(1) from None
