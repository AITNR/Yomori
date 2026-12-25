"""Collect the Windows peer's locked dependency tree and upstream notices without running project code."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
PIN = 'a196242a360f39ad1f83852f32fdfa8f34313915'
UPSTREAM = ROOT / 'third_party/opendyv'


def main():
    data = json.loads(subprocess.check_output([
        'cargo', '+1.95.0', 'metadata', '--format-version=1', '--locked', '--filter-platform',
        'x86_64-pc-windows-msvc', '--manifest-path', str(ROOT / 'skydive-rs/Cargo.toml')]))
    packages = data['packages']
    modules = {p['name'] for p in packages if p['name'].startswith('opendyv-')}
    if modules != {'opendyv-transceiver', 'opendyv-protocol', 'opendyv-auth'}:
        raise SystemExit('Unexpected opendyv dependency set')
    if {'enigo', 'xcap', 'cpal', 'screenshots', 'rdev'} & {p['name'] for p in packages}:
        raise SystemExit('Unexpected capture, audio or input library')
    text = [(UPSTREAM / 'NOTICE').read_text('utf-8'),
            'Yomori: Windows-only adaptation of discovery and signaling. Unmodified protocol and transport libraries.',
            'https://github.com/OttoOps/opendyv/tree/' + PIN, (UPSTREAM / 'LICENSE').read_text('utf-8'),
            'Cargo.lock SHA-256: ' + hashlib.sha256((ROOT / 'skydive-rs/Cargo.lock').read_bytes()).hexdigest()]
    for pkg in sorted(packages, key=lambda p: (p['name'], p['version'])):
        name, source = pkg['name'], pkg['source'] or ''
        if name == 'yomori-skydive':
            continue
        if name in modules:
            if source != f'git+https://github.com/OttoOps/opendyv?rev={PIN}#{PIN}':
                raise SystemExit('Unpinned opendyv source')
        elif source != 'registry+https://github.com/rust-lang/crates.io-index':
            raise SystemExit('Unexpected dependency source: ' + name)
        path = Path(pkg['manifest_path']).parent
        text.append(f"{name} {pkg['version']} | {pkg['license'] or 'see license file'} | {source}")
        files = [p for p in path.iterdir() if p.is_file() and p.name.upper().startswith(('LICENSE', 'COPYING', 'NOTICE', 'COPYRIGHT', 'LICENCE'))]
        if pkg.get('license_file'):
            files.append(path / pkg['license_file'])
        if not files and not pkg['license']:
            raise SystemExit('Missing license: ' + name)
        for item in sorted(set(files)):
            text.append(item.read_text('utf-8', errors='replace'))
    Path(sys.argv[1]).write_text('\n\n'.join(text), 'utf-8')
    print(f'Skydive: {len(packages)-1} dependency records, pinned transport and protocol, no desktop client')


if __name__ == '__main__':
    main()
