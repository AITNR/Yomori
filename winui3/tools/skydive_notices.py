"""Collect the Windows peer's locked dependency tree and upstream notices without running project code."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
PIN = 'ce92d3455ad58a07003ce7226f57e3b81c0dd61d'
UPSTREAM = ROOT / 'third_party/opendive'


def main():
    data = json.loads(subprocess.check_output([
        'cargo', '+1.95.0', 'metadata', '--format-version=1', '--locked', '--filter-platform',
        'x86_64-pc-windows-msvc', '--manifest-path', str(ROOT / 'skydive-rs/Cargo.toml')]))
    agent = json.loads(subprocess.check_output([
        'cargo', '+1.95.0', 'metadata', '--format-version=1', '--locked', '--filter-platform',
        'x86_64-pc-windows-msvc', '--manifest-path', str(ROOT / 'agent-rs/Cargo.toml')]))
    # Include the agent's UI Automation bindings and their locked dependencies.
    packages = list({p['id']: p for p in data['packages'] + agent['packages']
                     if p['name'] not in {'yomori-agent', 'yomori-skydive'}}.values())
    if {'webrtc', 'opus', 'audiopus_sys'} & {p['name'] for p in packages}:
        raise SystemExit('Independent WebRTC or Opus transport must not reappear')
    if {'enigo', 'xcap', 'cpal', 'screenshots', 'rdev'} & {p['name'] for p in packages}:
        raise SystemExit('Unexpected capture, audio or input library')
    text = [(UPSTREAM / 'NOTICE').read_text('utf-8'),
            'https://github.com/MARYCOMPLEX/OpenDive/tree/' + PIN, (UPSTREAM / 'LICENSE').read_text('utf-8'),
            'Cargo.lock SHA-256: ' + hashlib.sha256((ROOT / 'skydive-rs/Cargo.lock').read_bytes()).hexdigest()]
    text.append('Agent Cargo.lock SHA-256: ' + hashlib.sha256((ROOT / 'agent-rs/Cargo.lock').read_bytes()).hexdigest())
    for pkg in sorted(packages, key=lambda p: (p['name'], p['version'])):
        name, source = pkg['name'], pkg['source'] or ''
        if source != 'registry+https://github.com/rust-lang/crates.io-index':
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
    print(f'Skydive: {len(packages)} peer and agent dependency records, OpenDive MIT transport adapter; external runtime not redistributed')


if __name__ == '__main__':
    main()
