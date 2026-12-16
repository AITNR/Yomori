"""Distribute published Yomori stable releases only. Run from the main Actions workflow."""
import hashlib
import http.client
import json
import os
import re
import secrets
import subprocess
import sys
import time
from pathlib import Path
from urllib.parse import urlencode, urljoin, urlsplit

REPO = 'AITNR/Yomori'
BASE = 'https://gitee.com/' + REPO
STABLE = re.compile(r'v[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}')


class Stop(Exception):
    pass


def require(ok, message):
    if not ok:
        raise Stop(message)


def run(*args, timeout=120):
    result = subprocess.run(args, check=False, capture_output=True, timeout=timeout)
    require(result.returncode == 0, f'{args[0]} {args[1]} failed (exit {result.returncode})')
    return result.stdout.decode().strip()


def github(path):
    return json.loads(run('gh', 'api', f'repos/{REPO}/{path}'))


def stable(rel):
    return (bool(STABLE.fullmatch(rel['tag_name'])) and rel['draft'] is False
            and rel['prerelease'] is False and bool(rel['published_at']))


def resolve_release(event, payload):
    if event == 'workflow_run':
        job = payload['workflow_run']
        matches = [r for r in github('releases?per_page=100') if stable(r)
                   and r['target_commitish'] == job['head_sha']
                   and job['created_at'] <= r['published_at'] <= job['updated_at']]
        if not matches:
            print('No public stable release from this run; skipping.')
            return None
        require(len(matches) == 1, 'Ambiguous release for this run')
        tag = matches[0]['tag_name']
    elif event == 'release':
        if not stable(payload['release']):
            return None
        tag = payload['release']['tag_name']
    else:
        require(event == 'workflow_dispatch', 'Unexpected event')
        tag = payload['inputs']['tag']
    require(STABLE.fullmatch(tag), 'Expected a stable vX.Y.Z tag')
    rel = github('releases/tags/' + tag)
    require(stable(rel) and rel['tag_name'] == tag and rel['author']['login'] == 'github-actions[bot]',
            'Not a public stable release from the official build')
    if event != 'workflow_dispatch':
        original = matches[0] if event == 'workflow_run' else payload['release']
        require(rel['id'] == original['id'], 'Release changed')
    sha = rel['target_commitish']
    require(re.fullmatch('[a-f0-9]{40}', sha) and
            run('git', 'rev-parse', 'refs/tags/' + tag + '^{commit}') == sha, 'GitHub tag mismatch')
    run('git', 'merge-base', '--is-ancestor', sha, 'HEAD')
    builds = github('actions/workflows/release.yml/runs?branch=main&event=workflow_dispatch&status=success&head_sha=' + sha)
    require(any(r['head_sha'] == sha and r['head_branch'] == 'main' and r['conclusion'] == 'success'
                and r['path'] == '.github/workflows/release.yml' and r['created_at'] <= rel['published_at']
                and (event != 'workflow_run' or r['id'] == job['id']) for r in builds['workflow_runs']),
            'No matching successful main release build')
    print('Verified GitHub release:', tag, sha, rel['id'], flush=True)
    return rel


def verify_assets(rel, folder, download):
    tag = rel['tag_name']
    require(stable(rel), 'Not stable')
    version = tag[1:]
    names = [f'Yomori-{version}-setup.exe', f'Yomori-winui3-{version}-x64.zip']
    assets = rel['assets']
    require(sorted(a['name'] for a in assets) == sorted(names), 'Unexpected or missing GitHub assets')
    for asset in assets:
        name = asset['name']
        require(asset['state'] == 'uploaded' and 0 < asset['size'] <= 100_000_000
                and re.fullmatch('sha256:[a-f0-9]{64}', asset['digest'] or ''), 'Invalid asset metadata')
        if download:
            run('gh', 'release', 'download', tag, '--repo', REPO, '--pattern', name, '--dir', str(folder), timeout=360)
        path = folder / name
        require(not path.is_symlink() and path.stat().st_size == asset['size'], 'Wrong file size')
        with path.open('rb') as f:
            require('sha256:' + hashlib.file_digest(f, 'sha256').hexdigest() == asset['digest'], 'SHA-256 mismatch')
        print(name, asset['size'], asset['digest'], flush=True)


def remote_tag(tag):
    ref = 'refs/tags/' + tag
    lines = run('git', 'ls-remote', BASE + '.git', ref, ref + '^{}').splitlines()
    refs = {key: sha for sha, key in (line.split() for line in lines)}
    return refs.get(ref + '^{}', refs.get(ref))


def ensure_tag(rel):
    tag, sha = rel['tag_name'], rel['target_commitish']
    existing = remote_tag(tag)
    if existing is None:
        # Pass the secret through a transient Git credential helper, never a URL or argv.
        helper = '!f() { if [ "$1" = get ]; then printf "username=AITNR\\npassword=%s\\n" "$GITEE_TOKEN"; fi; }; f'
        try:
            run('git', '-c', 'http.followRedirects=false', '-c', 'credential.helper=', '-c',
                'credential.helper=' + helper, 'push', '--no-follow-tags', '--no-verify', BASE + '.git',
                f'{sha}:refs/tags/{tag}', timeout=300)
        except (Stop, subprocess.TimeoutExpired):
            print('Tag push uncertain; checking remote tag without retrying.', flush=True)
        existing = remote_tag(tag)
    require(existing == sha, 'Gitee tag missing or conflicting; check token Git access and tag protection')
    print('Gitee tag verified:', tag, sha, flush=True)


def multipart(path, prefix, suffix):
    yield prefix
    sent = 0
    started = last = time.monotonic()
    with path.open('rb') as stream:
        while chunk := stream.read(256 * 1024):
            yield chunk
            sent += len(chunk)
            now = time.monotonic()
            if now - started > 1800:
                raise TimeoutError
            if now - last >= 30:
                print('Sending', path.name, sent, 'bytes after', round(now - started), 's', flush=True)
                last = now
    yield suffix
    print('Sent', path.name, sent, 'bytes; waiting for response', flush=True)


def api(endpoint, *, fields=None, path=None, missing=False):
    headers = {'Accept': 'application/json'}
    body = None
    if path is not None:
        boundary = secrets.token_hex(24)
        mime = 'application/zip' if path.suffix == '.zip' else 'application/octet-stream'
        prefix = (f'--{boundary}\r\nContent-Disposition: form-data; name="access_token"\r\n\r\n'
                  f'{os.environ["GITEE_TOKEN"]}\r\n--{boundary}\r\nContent-Disposition: form-data; name="file"; '
                  f'filename="{path.name}"\r\nContent-Type: {mime}\r\n\r\n').encode()
        suffix = f'\r\n--{boundary}--\r\n'.encode()
        headers['Content-Type'] = 'multipart/form-data; boundary=' + boundary
        headers['Content-Length'] = str(len(prefix) + path.stat().st_size + len(suffix))
        body = multipart(path, prefix, suffix)
    elif fields is not None:
        headers['Content-Type'] = 'application/x-www-form-urlencoded'
        body = urlencode(dict(fields, access_token=os.environ['GITEE_TOKEN'])).encode()
    conn = http.client.HTTPSConnection('gitee.com', timeout=90)
    method = 'GET' if body is None else 'POST'
    try:
        conn.request(method, '/api/v5/repos/' + REPO + endpoint, body, headers)
        response = conn.getresponse()
        print('Gitee', method, endpoint, response.status, flush=True)
        if missing and response.status == 404:
            return None
        require(response.status in (200, 201), f'Gitee HTTP {response.status}; inspect permissions or quota')
        return json.loads(response.read(2_000_000))
    finally:
        conn.close()


def lookup(rel, ident=None):
    tag = rel['tag_name']
    target = api('/releases/tags/' + tag, missing=ident is None)
    if target is not None:
        require(type(target['id']) is int and target['id'] > 0 and target['tag_name'] == tag
                and target['prerelease'] is False and (ident is None or target['id'] == ident),
                'Conflicting Gitee release')
        require(isinstance(target.get('assets'), list), 'Missing Gitee attachment list')
    return target


def exists(target, name):
    matches = [a['name'] for a in target['assets'] if a['name'].casefold() == name.casefold()]
    require(not matches or matches == [name], 'Ambiguous Gitee attachment')
    return bool(matches)


def publish(rel, folder):
    require(os.getenv('GITEE_TOKEN'), 'Missing Gitee secret')
    verify_assets(rel, folder, False)
    tag = rel['tag_name']
    target = lookup(rel)
    ensure_tag(rel)
    if target is None:
        created = api('/releases', fields={'tag_name': tag, 'target_commitish': rel['target_commitish'],
                      'name': rel['name'], 'body': rel['body'] or tag, 'prerelease': 'false'})
        target = lookup(rel, created['id'])
    ident = target['id']
    for asset in rel['assets']:
        name = asset['name']
        if exists(target, name):
            print('Already present; will verify without overwriting:', name)
            continue
        try:
            api(f'/releases/{ident}/attach_files', path=folder / name)
        except (OSError, http.client.HTTPException, json.JSONDecodeError):
            print('Uncertain upload; checking remote once, no repeat POST.', flush=True)
        target = lookup(rel, ident)
        require(exists(target, name), 'Upload not confirmed; inspect Gitee before recovery')


def verify_public(tag, asset):
    name = asset['name']
    start = url = f'{BASE}/releases/download/{tag}/{name}'
    for _ in range(5):
        u = urlsplit(url)
        official = u.netloc == 'gitee.com' and not u.query and (url == start or re.fullmatch(
            f'/{REPO}/attach_files/[0-9]+/download/' + re.escape(name), u.path, re.IGNORECASE))
        cdn = u.netloc == 'foruda.gitee.com' and re.fullmatch('/attach_file/[0-9]+/[^/]+', u.path) and (
            u.path.split('/')[-1].lower() == name.lower())
        require(u.scheme == 'https' and not u.fragment and (official or cdn), 'Unexpected download redirect')
        conn = http.client.HTTPSConnection(u.netloc, timeout=90)
        try:
            conn.request('GET', u.path + ('?' + u.query if u.query else ''))
            response = conn.getresponse()
            print('Anonymous GET', name, response.status, flush=True)
            if response.status in (301, 302, 303, 307, 308):
                url = urljoin(url, response.getheader('Location'))
                continue
            require(response.status == 200, 'Anonymous download unavailable')
            digest, size = hashlib.sha256(), 0
            while chunk := response.read(256 * 1024):
                size += len(chunk)
                require(size <= asset['size'], 'Oversize response')
                digest.update(chunk)
            require(size == asset['size'] and 'sha256:' + digest.hexdigest() == asset['digest'], 'Readback mismatch')
            print('Verified', name, size, digest.hexdigest(), flush=True)
            return
        finally:
            conn.close()
    raise Stop('Too many redirects')


def main(mode):
    require(os.environ['GITHUB_REPOSITORY'] == REPO, 'Unexpected repository')
    os.environ['GIT_TERMINAL_PROMPT'] = '0'
    folder = Path(os.environ['RUNNER_TEMP']) / 'yomori-gitee'
    plan = folder / 'release.json'
    if mode == 'check':
        rel = resolve_release(os.environ['GITHUB_EVENT_NAME'], json.loads(Path(os.environ['GITHUB_EVENT_PATH']).read_bytes()))
        if not rel:
            return
        folder.mkdir()
        verify_assets(rel, folder, True)
        repo = api('')
        require(repo['full_name'].lower() == REPO.lower() and repo['id'] == 52155631, 'Unexpected Gitee repository')
        sha = remote_tag(rel['tag_name'])
        require(sha in (None, rel['target_commitish']), 'Conflicting Gitee tag')
        target = lookup(rel)
        if target:
            for asset in rel['assets']:
                print(asset['name'], 'present:', exists(target, asset['name']))
        print('Read-only check passed. Tag present:', bool(sha), 'Release present:', bool(target))
        plan.write_text(json.dumps(rel))
        with open(os.environ['GITHUB_OUTPUT'], 'a') as f:
            print('ready=true', file=f)
    elif mode == 'publish':
        publish(json.loads(plan.read_bytes()), folder)
    elif mode == 'verify':
        rel = json.loads(plan.read_bytes())
        for asset in rel['assets']:
            verify_public(rel['tag_name'], asset)
        require(remote_tag(rel['tag_name']) == rel['target_commitish'], 'Gitee tag changed')
        with open(os.environ['GITHUB_STEP_SUMMARY'], 'a') as f:
            print('Gitee', rel['tag_name'], 'EXE + ZIP: anonymous_verified=true', file=f)
    else:
        raise Stop('Unknown operation')


if __name__ == '__main__':
    try:
        main(sys.argv[1])
    except (Stop, OSError, http.client.HTTPException, subprocess.SubprocessError, ValueError, LookupError, TypeError) as exc:
        print('Stopped:', str(exc) if isinstance(exc, Stop) else type(exc).__name__, file=sys.stderr)
        sys.exit(1)
