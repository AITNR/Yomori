"""Collect the Windows peer's locked dependency tree and upstream notices without running project code."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
PIN = 'a5ab2084ee5e2ef029bcac5bb662a683be9431a6'
UPSTREAM = ROOT / 'third_party/opendive'


def main():
    data = json.loads(subprocess.check_output([
        'cargo', '+1.95.0', 'metadata', '--format-version=1', '--locked', '--filter-platform',
        'x86_64-pc-windows-msvc', '--manifest-path', str(ROOT / 'skydive-rs/Cargo.toml')]))
    packages = data['packages']
    if [p['version'] for p in packages if p['name'] == 'webrtc'] != ['0.14.0']:
        raise SystemExit('Unexpected WebRTC dependency')
    if {p['name']: p['version'] for p in packages if p['name'] in ('opus', 'audiopus_sys')} != {'opus': '0.3.1', 'audiopus_sys': '0.2.2'}:
        raise SystemExit('Unexpected Opus codec dependency')
    if {'enigo', 'xcap', 'cpal', 'screenshots', 'rdev'} & {p['name'] for p in packages}:
        raise SystemExit('Unexpected capture, audio or input library')
    text = [(UPSTREAM / 'NOTICE').read_text('utf-8'),
            'https://github.com/MARYCOMPLEX/OpenDive/tree/' + PIN, (UPSTREAM / 'LICENSE').read_text('utf-8'),
            'Cargo.lock SHA-256: ' + hashlib.sha256((ROOT / 'skydive-rs/Cargo.lock').read_bytes()).hexdigest()]
    for pkg in sorted(packages, key=lambda p: (p['name'], p['version'])):
        name, source = pkg['name'], pkg['source'] or ''
        if name == 'yomori-skydive':
            continue
        if source != 'registry+https://github.com/rust-lang/crates.io-index':
            raise SystemExit('Unexpected dependency source: ' + name)
        path = Path(pkg['manifest_path']).parent
        text.append(f"{name} {pkg['version']} | {pkg['license'] or 'see license file'} | {source}")
        files = [p for p in path.iterdir() if p.is_file() and p.name.upper().startswith(('LICENSE', 'COPYING', 'NOTICE', 'COPYRIGHT', 'LICENCE'))]
        if name == 'audiopus_sys':
            files.extend([path / 'opus/COPYING', path / 'opus/LICENSE_PLEASE_READ.txt'])
        if pkg.get('license_file'):
            files.append(path / pkg['license_file'])
        if not files and not pkg['license']:
            raise SystemExit('Missing license: ' + name)
        for item in sorted(set(files)):
            text.append(item.read_text('utf-8', errors='replace'))
    Path(sys.argv[1]).write_text('\n\n'.join(text), 'utf-8')
    print(f'Skydive: {len(packages)-1} dependency records, locked transport and MIT protocol reference, no desktop client')


if __name__ == '__main__':
    main()
