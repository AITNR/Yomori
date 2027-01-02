"""Only the fetch step uses Actions read access. No fetched program runs in that step."""
import json
import shutil
import stat
import subprocess
from urllib.parse import quote

import check_workspace_rollback as rollback
import prepare_host_soak as files
from .evidence import hex_string, positive, require, validate_ancestor

REPO = 'AITNR/Yomori'
WORKFLOW = '.github/workflows/verify-host-split.yml'


def trusted_run(run, branch, repository_id):
    return (run['repository']['full_name'] == run['head_repository']['full_name'] == REPO and
            run['repository']['id'] == run['head_repository']['id'] == repository_id and
            run['head_branch'] == branch and run['path'] == WORKFLOW and run['event'] == 'push' and
            run['name'] == '验证前后端分离试验' and
            all(positive(run[k]) for k in ('id', 'run_attempt', 'run_number', 'workflow_id')) and
            hex_string(run['head_sha'], 40))


def select(source, branch, repository_id):
    current = rollback.api(f"actions/runs/{source['runId']}")
    head = source['headSha']
    require(trusted_run(current, branch, repository_id) and current['id'] == source['runId'] and
            current['run_attempt'] == source['attempt'] and current['head_sha'] == head, 'current-run')
    legacy, contract = rollback.source_contract(head)
    require(not legacy and contract and len(contract) == 4 and all(hex_string(k, 40) for k in contract),
            'current-contract')
    workflow = current['workflow_id']
    route = f'actions/workflows/{workflow}/runs?event=push&status=success&branch={quote(branch, safe="")}&per_page=30'
    for old in rollback.api(route)['workflow_runs']:
        if not (trusted_run(old, branch, repository_id) and old['workflow_id'] == workflow and
                old['run_number'] < current['run_number'] and old['id'] != current['id'] and
                old['status'] == 'completed' and old['conclusion'] == 'success' and old['head_sha'] != head):
            continue
        run, attempt, sha = old['id'], old['run_attempt'], old['head_sha']
        name = f'backend-{run}-{attempt}-{sha}'
        items = rollback.api(f'actions/runs/{run}/artifacts?name={name}')['artifacts']
        if not items:
            continue
        require(len(items) == 1 and items[0]['name'] == name, 'ambiguous-archive')
        item = items[0]
        if item['expired'] is True:
            continue
        origin = item['workflow_run']
        require(item['expired'] is False and origin['id'] == run and origin['head_sha'] == sha and
                origin['repository_id'] == origin['head_repository_id'] == repository_id and
                origin['head_branch'] == branch and item['digest'].startswith('sha256:'), 'archive-origin')
        meta = dict(runId=run, attempt=attempt, headSha=sha, artifactId=item['id'],
                    size=item['size_in_bytes'], sha256=item['digest'][7:])
        validate_ancestor(meta, head, current['id'])
        compare = rollback.api(f'compare/{sha}...{head}')
        if compare['status'] != 'ahead':
            continue
        commits = [commit['sha'] for commit in compare['commits']]
        require(compare['base_commit']['sha'] == compare['merge_base_commit']['sha'] == sha and
                commits and commits[-1] == head and sha not in commits and len(set(commits)) == len(commits) and
                all(hex_string(value, 40) for value in commits) and positive(compare['ahead_by']) and
                len(commits) <= compare['ahead_by'] == compare['total_commits'] and
                positive(compare['total_commits']) and type(compare['behind_by']) is int and
                compare['behind_by'] == 0, 'ancestor-compare')
        if rollback.source_contract(sha) == (False, contract):
            return meta
    return None


def fetch(work, source, env):
    meta = select(source, env['GITHUB_REF_NAME'], int(env['GITHUB_REPOSITORY_ID']))
    if meta is not None:
        path = work / 'ancestor.zip'
        with path.open('xb') as output:
            subprocess.run(['gh', 'api', f"repos/{REPO}/actions/artifacts/{meta['artifactId']}/zip",
                            '--allow-escape-sequences'], stdout=output, stderr=subprocess.DEVNULL,
                           timeout=180, check=True)
        require(files.ordinary(path).stat().st_size == meta['size'] and files.digest(path) == meta['sha256'],
                'archive-download')
    with (work / 'ancestor.json').open('x', encoding='ascii') as receipt:
        json.dump(dict(source=source, ancestor=meta), receipt)


def inspect_pair(package):
    paths = dict(files.inventory(package))
    for role, name in files.ROLES.items():
        for leaf in [name + ext for ext in files.SUFFIXES] + ['Yomori.Contracts.dll', 'Yomori.Transport.dll']:
            require(paths[f'{role}/{leaf}'].stat().st_size > 0, 'incomplete-pair')
    for key, path in paths.items():
        leaf = path.name.lower()
        require(key.startswith(('server/', 'client/')) and
                not leaf.startswith(('hostworker.', 'hostprogramfixture.', 'microsoft.ui.xaml.', 'yomori.app.')) and
                leaf not in ('yomori.dll', 'yomori.exe'), 'foreign-payload')
        if leaf.endswith('.exe'):
            require(key in ('server/Yomori.Host.exe', 'client/Yomori.Control.exe'), 'foreign-executable')
    hashes = {key: files.digest(path) for key, path in paths.items()}
    for assembly in ('Yomori.Contracts.dll', 'Yomori.Transport.dll'):
        require(hashes['server/' + assembly] == hashes['client/' + assembly], 'mixed-pair')
    return hashes


def stage(work, source):
    receipt = json.loads(files.ordinary(work / 'ancestor.json').read_bytes())
    require(receipt['source'] == source, 'ancestor-receipt')
    meta = receipt['ancestor']
    archive = work / 'ancestor.zip'
    previous = work / 'previous'
    if meta is None:
        require(not archive.exists() and not previous.exists(), 'unexpected-ancestor')
        return None
    validate_ancestor(meta, source['headSha'], source['runId'])
    item = dict(size_in_bytes=meta['size'], digest='sha256:' + meta['sha256'])
    with files.archive(archive, item) as bundle:
        require(all(not entry.external_attr & stat.FILE_ATTRIBUTE_REPARSE_POINT for entry in bundle.infolist()),
                'linked-archive-member')
        require(bundle.testzip() is None, 'corrupt-archive')
        files.check_source(bundle.read('source.txt'), meta)
        previous.mkdir()
        for entry in bundle.infolist():
            if entry.is_dir():
                continue
            name = entry.filename
            if not name.startswith(('server/', 'client/')):
                require(name == 'source.txt' or name in files.DIAGNOSTICS, 'foreign-archive-member')
                continue
            target = previous / name
            require(target.resolve().is_relative_to(previous), 'archive-target')
            target.parent.mkdir(parents=True, exist_ok=True)
            with bundle.open(entry) as src, target.open('xb') as dst:
                shutil.copyfileobj(src, dst)
    inspect_pair(previous)
    return meta
