"""Run with ISCC.exe and a new archive path. Compile only inert fixtures, never run setup."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess


TOOLS = Path(__file__).resolve().parents[1] / 'tools'
DESKTOP = {'Yomori.exe': b'app', 'uu_session_fix.dll': b'inert'}
WORKSPACE = {**DESKTOP, 'server/Yomori.Host.exe': b'host', 'client/Yomori.Control.exe': b'control'}
SITE = {'web/Yomori.Web.exe': b'web', 'webbridge/Yomori.WebBridge.exe': b'bridge',
        'web/wwwroot/index.html': b'html', 'web/wwwroot/assets/app.js': b'js',
        'web/wwwroot/assets/app.css': b'css'}


def cases():
    yield 'desktop', DESKTOP, None
    yield 'desktop-with-runtime', {**DESKTOP, 'System.Private.CoreLib.dll': b'runtime'}, None
    # No CoreLib in these cases. A framework-dependent workspace still needs Web.
    complete = {**WORKSPACE, **SITE}
    yield 'workspace', complete, None
    yield 'workspace-without-site', WORKSPACE, 'workspace Web payload'
    for path in SITE:
        name = Path(path).name
        reason = {'.js': 'staged Web script', '.css': 'staged Web style sheet'}.get(
            Path(path).suffix, 'workspace Web payload')
        yield 'missing-' + name, {k: v for k, v in complete.items() if k != path}, reason
        yield 'empty-' + name, {**complete, path: b''}, reason
        if name.endswith(('.js', '.css')):
            yield 'empty-sibling-' + name, {**complete, path.replace('app.', 'other.'): b''}, reason


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def check(iscc, folder, files, reason):
    app, out, tmp = (folder / name for name in ('app', 'out', 'tmp'))
    out.mkdir(parents=True)
    tmp.mkdir()
    for name, contents in files.items():
        path = app / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(contents)
    result = subprocess.run([iscc, '/Q', '/DSrcDir=' + str(app), '/DOutDir=' + str(out),
                             folder.parent / 'installer.iss'], cwd=folder, env=dict(os.environ, TMP=str(tmp), TEMP=str(tmp)),
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=100)
    outputs = {p.name: digest(p) for p in out.glob('*.exe')}
    if reason is None:
        passed = result.returncode == 0 and len(outputs) == 1
    else:
        passed = result.returncode != 0 and not outputs and reason.encode() in result.stdout
    record = dict(case=folder.name, expected=reason or 'success', exit_code=result.returncode, passed=passed,
                  sources={name: digest(app / name) for name in files}, outputs=outputs)
    (folder / 'result.json').write_text(json.dumps(record, indent=2), encoding='utf-8')
    return record


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('iscc', type=Path)
    parser.add_argument('archive', type=Path)
    args = parser.parse_args()
    iscc = args.iscc.resolve(strict=True)
    if iscc.name.lower() != 'iscc.exe':
        parser.error('Expected ISCC.exe')
    root = args.archive.resolve()
    root.mkdir(parents=True, exist_ok=False)
    script = root / 'installer.iss'
    shutil.copyfile(TOOLS / script.name, script)
    (root / 'lang').mkdir()
    shutil.copyfile(TOOLS / 'lang/ChineseSimplified.isl', root / 'lang/ChineseSimplified.isl')
    for name in re.findall(r'^Source: "(Gui[^"/\\]+)"', script.read_text(encoding='utf-8-sig'), re.M):
        (root / name).write_bytes(b'inert')
    results = [check(iscc, root / label, files, reason) for label, files, reason in cases()]
    summary = dict(installer_sha256=digest(script), cases=results)
    (root / 'summary.json').write_text(json.dumps(summary, indent=2), encoding='utf-8')
    failed = [row['case'] for row in results if not row['passed']]
    if failed:
        raise SystemExit('Unexpected ISCC results for ' + ', '.join(failed))
    print(f'{len(results)} installer checks passed')


if __name__ == '__main__':
    main()
