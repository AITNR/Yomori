"""Build a relocatable, isolated MAS component on the Windows Actions runner."""
import hashlib
import json
from pathlib import Path
import shutil
import sys
import subprocess
import tomllib
import zipfile

ROOT = Path(__file__).resolve().parents[2]
UPSTREAM = ROOT / 'upstream'
OUT = ROOT / 'mas-assets'
MAS = UPSTREAM / 'mas'
RUNTIME = ROOT / 'mas-stage'


def package(source, name):
    path = OUT / f'{name}.zip'
    with zipfile.ZipFile(path, 'w', zipfile.ZIP_DEFLATED, compresslevel=4) as archive:
        for file in sorted(source.rglob('*')):
            if file.is_file() and not set(file.parts).intersection({'.git', '__pycache__', '.venv'}):
                # Checkout times differ on every runner. The archive hash is also the install key.
                entry = zipfile.ZipInfo(file.relative_to(source).as_posix())
                entry.compress_type = zipfile.ZIP_DEFLATED
                entry.create_system = 0
                entry.external_attr = 0x20
                with file.open('rb') as src, archive.open(entry, 'w') as dest:
                    shutil.copyfileobj(src, dest, length=1024 * 1024)
    with path.open('rb') as stream:
        digest = hashlib.file_digest(stream, 'sha256').hexdigest()
    print(name, path.stat().st_size, digest)
    return {'sha256': digest, 'bytes': path.stat().st_size}


def build():
    if sys.platform != 'win32' or sys.version_info[:2] != (3, 12):
        raise RuntimeError('Windows CPython 3.12 required')
    OUT.mkdir()
    RUNTIME.mkdir()
    base = Path(sys.base_prefix)
    for pattern in ('python.exe', '*.dll', 'LICENSE.txt'):
        for file in base.glob(pattern):
            shutil.copy2(file, RUNTIME)
    shutil.copytree(base / 'DLLs', RUNTIME / 'DLLs')
    shutil.copytree(base / 'Lib', RUNTIME / 'Lib', ignore=shutil.ignore_patterns('site-packages', '__pycache__', 'test', 'idlelib', 'ensurepip'))
    subprocess.run(['uv', 'export', '--frozen', '--no-dev', '--no-emit-project', '-o', 'requirements-runtime.txt'], cwd=MAS, check=True)
    subprocess.run(['uv', 'pip', 'install', '--target', str(RUNTIME / 'Lib/site-packages'),
                    '--require-hashes', '-r', str(MAS / 'requirements-runtime.txt')], check=True)
    # The private interpreter never inherits system Python packages or PYTHONPATH.
    (RUNTIME / 'python312._pth').write_text('Lib\nDLLs\n.\nLib/site-packages\nsdk\nimport site\n', encoding='ascii')
    for folder in ('app', 'res'):
        shutil.copytree(MAS / folder, RUNTIME / folder)
    shutil.copytree(MAS / 'plugins/auto_mas_core/src', RUNTIME / 'sdk')
    for file in ('LICENSE', 'pyproject.toml', 'uv.lock', 'interface.json'):
        shutil.copy2(MAS / file, RUNTIME / file)
    for file in (ROOT / 'winui3/mas-host').glob('yomori_*.py'):
        shutil.copy2(file, RUNTIME / file.name)
    sdk = tomllib.loads((MAS / 'plugins/auto_mas_core/pyproject.toml').read_text('utf8'))['project']['version']
    manifest = {'runtime': package(RUNTIME, 'mas-runtime'), 'sdk': sdk, 'plugins': {}}
    for folder, module in [('bettergi', 'bettergi_adapter'), ('maa', 'maa_adapter')]:
        source = UPSTREAM / folder
        project = tomllib.loads((source / 'pyproject.toml').read_text('utf8'))['project']
        if project['dependencies'] != ['auto-mas-core==' + sdk]:
            raise ValueError(f'Unverified dependency set: {project}')
        if not (source / 'src' / module / '__init__.py').is_file():
            raise ValueError(module)
        item = package(source, project['name'])
        item.update(version=project['version'], module=module)
        manifest['plugins'][project['name']] = item
    (OUT / 'mas-components.json').write_text(json.dumps(manifest, indent=2), 'utf8')


if __name__ == '__main__':
    build()
