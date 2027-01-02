"""Bind the two artifacts to this Actions attempt and export only numeric UI evidence."""
import hashlib
import json
import linecache
import os
from pathlib import Path
import re
import struct
import subprocess
import sys
import zlib


PAGES = {'home', 'multiview', 'tasks', 'board', 'channels', 'stats', 'logs', 'settings'}
UI_GROUPS = ('ui-evidence', 'ui-running')
UI_DRIVER = Path(__file__).resolve().with_name('check_workspace_ui.py')
SHA256 = re.compile('[a-f0-9]{64}')


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def read_manifest(path):
    def unique(pairs):
        result = dict(pairs)
        require(len(result) == len(pairs), 'duplicate manifest key')
        return result
    return json.loads(path.read_text('utf-8'), object_pairs_hook=unique)


def digest(path):
    require(path.is_file() and path.stat().st_size > 0, 'missing package')
    with path.open('rb') as source:
        return hashlib.file_digest(source, 'sha256').hexdigest()


def package_names(version):
    return {'setup': f'Yomori-{version}-setup.exe', 'portable': f'Yomori-winui3-{version}-x64.zip'}


def identity(folder, env):
    version = env['PACKAGE_VERSION']
    require(re.fullmatch(r'[0-9]+(?:[.][0-9]+){2}(?:-[0-9A-Za-z.-]+)?', version), 'package version')
    require(re.fullmatch('[a-f0-9]{40}', env['GITHUB_SHA']), 'head SHA')
    return {'runId': int(env['GITHUB_RUN_ID']), 'attempt': int(env['GITHUB_RUN_ATTEMPT']),
            'headSha': env['GITHUB_SHA'], 'version': version, 'artifact': 'app-package',
            'files': {name: {'sha256': digest(folder / name), 'bytes': (folder / name).stat().st_size}
                      for name in package_names(version).values()}}


def record(folder, env):
    data = identity(folder, env)
    sha = env['PACKAGE_DIGEST'].removeprefix('sha256:')
    require(SHA256.fullmatch(sha) and int(env['PACKAGE_ID']) > 0, 'artifact identity')
    return dict(data, artifactId=int(env['PACKAGE_ID']), artifactSha256=sha)


def verify(candidate, manifest, env):
    data = identity(candidate, env)
    data.update(artifactId=int(env['PACKAGE_ID']), artifactSha256=digest(candidate / 'app-package.zip'))
    require(manifest == data and all(type(manifest[key]) is int and manifest[key] > 0
                                     for key in ('runId', 'attempt', 'artifactId')) and
            all(type(item['bytes']) is int for item in manifest['files'].values()), 'candidate identity')
    expected = {name: item['sha256'] for name, item in data['files'].items()}
    require(read_manifest(candidate / 'verified.json') == expected, 'download hashes')
    return data


def sanitize_ui(data):
    require(type(data) is dict and data.keys() == PAGES, 'UI pages')
    for page in data.values():
        require(type(page) is dict and page.keys() == {'width', 'height', 'frames', 'sha256'}, 'UI fields')
        # Initial frame plus at most 1.2 s / 15 ms samples in capture_pages.
        require(all(type(page[key]) is int and page[key] > 0 for key in ('width', 'height', 'frames'))
                and 3 <= page['frames'] <= 81 and type(page['sha256']) is str
                and SHA256.fullmatch(page['sha256']), 'UI values')
    require(len({page['sha256'] for page in data.values()}) == len(PAGES), 'duplicate UI page')
    return data


def page_pixels(path, page):
    # Only the RGB8, unfiltered, single-IDAT format emitted by check_workspace_ui.encode_page.
    width, height = page['width'], page['height']
    require(320 <= width <= 8192 and 240 <= height <= 8192, 'UI dimensions')
    stride = 1 + 3 * width
    size = stride * height
    require(path.stat().st_size <= size * 2, 'oversized PNG')
    image = memoryview(path.read_bytes())
    require(hashlib.sha256(image).hexdigest() == page['sha256'], 'UI digest')
    require(image[:8] == b'\x89PNG\x0d\x0a\x1a\x0a', 'PNG signature')
    offset = 8

    def chunk(tag):
        nonlocal offset
        length = int.from_bytes(image[offset:offset + 4], 'big')
        start = offset + 4
        end = start + 4 + length
        offset = end + 4
        require(offset <= len(image) and image[start:start + 4] == tag and
                zlib.crc32(image[start:end]) == int.from_bytes(image[end:offset], 'big'), 'PNG chunk')
        return image[start + 4:end]

    require(chunk(b'IHDR') == struct.pack('>IIBBBBB', width, height, 8, 2, 0, 0, 0), 'PNG header')
    decoder = zlib.decompressobj()
    try:
        rows = decoder.decompress(chunk(b'IDAT'), size + 1)
    except zlib.error:
        raise ValueError('PNG compression') from None
    require(decoder.eof and not decoder.unused_data and len(rows) == size and not any(rows[::stride]), 'PNG rows')
    require(not chunk(b'IEND') and offset == len(image), 'PNG end')
    # Sample every 37th RGB byte just like the driver, skipping each row's filter byte.
    colors = set()
    for y in range(height):
        first = y * stride + 1 + (-y * 3 * width) % 37
        colors.update(rows[first:(y + 1) * stride:37])
        if len(colors) >= 16:
            break
    require(len(colors) >= 16, 'flat UI capture')
    return hashlib.sha256(rows).digest()


def ui_report(scratch, manifest, env):
    data = verify(scratch / 'candidate', manifest, env)
    report = {key: data[key] for key in ('runId', 'attempt', 'headSha', 'artifactId', 'artifactSha256')}
    report['packages'] = {role: data['files'][name] for role, name in package_names(data['version']).items()}
    captures = []
    for group in UI_GROUPS:
        folder = scratch / group
        require(folder.resolve(strict=True) == folder, 'UI folder')
        files = list(folder.iterdir())
        require({p.name for p in files} == {'manifest.json', *(page + '.png' for page in PAGES)} and
                all(p.is_file() and p.resolve(strict=True) == p for p in files), 'UI files')
        pages = sanitize_ui(read_manifest(folder / 'manifest.json'))
        pixels = {page_pixels(folder / (name + '.png'), page) for name, page in pages.items()}
        require(len(pixels) == len(PAGES), 'duplicate UI pixels')
        captures.append(pixels)
        report[group] = pages
    require(captures[0] != captures[1], 'reused UI captures')
    return report


def rollback_report(env):
    status, source = env['ROLLBACK_STATUS'], env['ROLLBACK_SOURCE']
    if env['CANDIDATE_RESULT'] != 'success' or not env['PACKAGE_ID'].isdigit():
        status = 'failed'
    if (status, source) not in {('verified', 'previous'), ('blocked', 'none'), ('blocked', 'upgrade-source')}:
        status = 'failed'
    return {'runId': int(env['GITHUB_RUN_ID']), 'attempt': int(env['GITHUB_RUN_ATTEMPT']),
            'headSha': env['GITHUB_SHA'], 'artifactId': int(env['PACKAGE_ID'] or 0),
            'status': status, 'accepted': status == 'verified', 'source': source,
            'reason': {'verified': 'compatible-ancestor-tested', 'blocked': 'no-compatible-ancestor',
                       'failed': 'candidate-or-evidence-failed'}[status]}


def ui_failure_location(stderr):
    # Never relay traceback text, source snippets, messages or untrusted file/function names.
    scripts = {str(UI_DRIVER): 'ui', str(UI_DRIVER.with_name('check_workspace_rollback.py')): 'rollback'}
    phases = {'hosted_scratch': 'runner', 'check_default_launch': 'launch', 'exercise': 'lifecycle',
              'authorize_worker': 'authorization', 'undo_with_fault': 'undo', 'probe': 'probe',
              'capture_pages': 'capture', 'frame': 'capture', 'encode_page': 'encoding',
              'reject_mixed_package': 'mixed-package', 'interrupted_rollback': 'rollback'}
    stage, location = 'driver', ''
    in_stack = False
    for line in stderr.decode('utf-8', errors='replace').splitlines():
        if line == 'Traceback (most recent call last):':
            stage, location, in_stack = 'driver', '', True
        elif not line.startswith(' '):
            in_stack = False
        elif in_stack:
            match = re.fullmatch(r'  File "([^"]+)", line ([1-9][0-9]{0,4}), in ([a-zA-Z0-9_<>]+)', line)
            if not match:
                continue
            path, number, function = match.groups()
            if os.altsep:
                path = path.replace(os.altsep, os.sep)
            if path in scripts and linecache.getline(path, int(number)):
                stage = phases.get(function, stage)
                location = f' script={scripts[path]} line={int(number)}'
    return f'stage={stage}{location}'


def run_ui_driver():
    result = subprocess.run([sys.executable, '-X', 'utf8', '-B', str(UI_DRIVER)],
                            stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    if result.returncode:
        print(f'Original UI failed {ui_failure_location(result.stderr)} exit={result.returncode}')
        raise SystemExit(result.returncode)


def main(mode, *args):
    if mode == 'run':
        require(args == (UI_DRIVER.name,), 'UI driver')
        return run_ui_driver()
    require(not args, 'mode')
    env = os.environ
    temp = Path(env['RUNNER_TEMP'])
    scratch = temp / f"rollback-{env['GITHUB_RUN_ID']}-{env['GITHUB_RUN_ATTEMPT']}"
    evidence = temp / 'original-delivery.json'
    if mode == 'record':
        data = record(Path('dist'), env)
        evidence.write_text(json.dumps(data, indent=2), encoding='utf-8')
        print(json.dumps(data))
    elif mode == 'verify':
        verify(scratch / 'candidate', read_manifest(evidence), env)
        print('PASS candidate run, attempt, head SHA, artifact and both package digests')
    elif mode == 'report':
        data = rollback_report(env)
        (temp / 'original-rollback.json').write_text(json.dumps(data, indent=2), encoding='utf-8')
        with Path(env['GITHUB_STEP_SUMMARY']).open('a', encoding='utf-8') as summary:
            print(f"Cold rollback **{data['status'].upper()}** · {data['reason']} · S9 requires separate review", file=summary)
        require(data['status'] != 'failed', 'missing or contradictory rollback evidence')
    elif mode == 'ui':
        # Never upload original screenshots, logs, filenames, or arbitrary extra fields.
        data = ui_report(scratch, read_manifest(evidence), env)
        with (temp / 'original-ui.json').open('x', encoding='utf-8') as output:
            json.dump(data, output, sort_keys=True)
    else:
        raise ValueError('mode')


if __name__ == '__main__':
    try:
        main(*sys.argv[1:])
    except (KeyError, OSError, ValueError, TypeError) as error:
        raise SystemExit(f'Original desktop evidence rejected ({type(error).__name__})') from None
