"""Build a relocatable, isolated MAS component on the Windows Actions runner."""
import ast
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tomllib
import zipfile

ROOT = Path(__file__).resolve().parents[2]
UPSTREAM = ROOT / 'upstream'
OUT = ROOT / 'mas-assets'
MAS = UPSTREAM / 'mas'
RUNTIME = ROOT / 'mas-stage'

# Pinned checkouts are verified below before anything is archived. supports_execution mirrors
# ScriptTypeDecl.execution_session_check at the pinned commits: MAA has no local_user check.
PLUGINS = [
    {
        'folder': 'bettergi',
        'module': 'bettergi_adapter',
        'script_type': 'BetterGI',
        'supports_execution': True,
        'display_name': 'BetterGI 专项',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '读写所选 BetterGI 目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'maa',
        'module': 'maa_adapter',
        'script_type': 'MAA',
        'supports_execution': False,
        'display_name': 'MAA 专项',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '安装后可浏览和检查文件，当前版本不会加入执行队列',
        ],
    },
    {
        'folder': 'okww',
        'module': 'okww_adapter',
        'script_type': 'Okww',
        'supports_execution': True,
        'display_name': 'ok-ww 专项',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '读写所选 ok-ww 目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
]


def git_commit(source):
    try:
        result = subprocess.run(['git', '-C', str(source), 'rev-parse', 'HEAD'], check=True,
                                capture_output=True, text=True, timeout=15)
        value = result.stdout.strip()
        if len(value) == 40 and all(ch in '0123456789abcdef' for ch in value):
            return value
    except Exception:
        pass
    return None


def source_url(repository, source):
    repository = (repository or '').strip().rstrip('/')
    if not repository:
        raise ValueError('Plugin repository URL missing')
    commit = git_commit(source)
    return f'{repository}/tree/{commit}' if commit else repository


def package(source, name):
    if not any(path.is_file() and path.name.upper().startswith('LICENSE') for path in source.iterdir()):
        raise ValueError(f'Missing license file in {source}')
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


def execution_check_returns_none(value, module):
    if isinstance(value, ast.Lambda):
        body = value.body
        return isinstance(body, ast.Constant) and body.value is None
    if isinstance(value, ast.Name):
        for node in module.body:
            if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)) and node.name == value.id:
                statements = [item for item in node.body if not isinstance(item, ast.Expr) or not isinstance(item.value, ast.Constant)]
                return len(statements) == 1 and isinstance(statements[0], ast.Return) and isinstance(statements[0].value, ast.Constant) and statements[0].value.value is None
    return False


def verify_declaration(source, module, script_type, supports_execution):
    found = False
    for file in sorted((source / 'src' / module).glob('*.py')):
        tree = ast.parse(file.read_text('utf8'), filename=str(file))
        for node in ast.walk(tree):
            if not isinstance(node, ast.ClassDef):
                continue
            key = None
            decl = None
            for item in node.body:
                if not isinstance(item, ast.Assign) or len(item.targets) != 1 or not isinstance(item.targets[0], ast.Name):
                    continue
                if item.targets[0].id == 'script_type_key' and isinstance(item.value, ast.Constant):
                    key = item.value.value
                if item.targets[0].id == 'decl' and isinstance(item.value, ast.Call):
                    decl = item.value
            if key != script_type or decl is None:
                continue
            found = True
            check = next((kw for kw in decl.keywords if kw.arg == 'execution_session_check'), None)
            if supports_execution:
                if check is None or not execution_check_returns_none(check.value, tree):
                    raise ValueError(f'{module}: execution session check does not accept local_user configs')
            elif check is not None:
                raise ValueError(f'{module}: manifest marks unsupported but plugin declares execution_session_check')
            return
    if not found:
        raise ValueError(f'{module}: ScriptTypeDecl for {script_type} not found')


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
    mas_project = tomllib.loads((MAS / 'pyproject.toml').read_text('utf8'))['project']
    runtime = package(RUNTIME, 'mas-runtime')
    runtime.update(
        entry='python.exe',
        sdk=sdk,
        license='PSF-2.0 AND AGPL-3.0-or-later',
        source=source_url(mas_project.get('urls', {}).get('Repository') or 'https://github.com/AUTO-MAS-Project/AUTO-MAS', MAS),
        display_name='私有 Python 和 MAS SDK',
        permissions=[
            '仅在任务 Worker 中按需运行，不加入系统 PATH 或注册表',
            '只读加载固定运行环境与插件，运行数据写入本次任务的私有目录',
        ],
    )
    manifest = {'schema': 2, 'tag': 'unpublished', 'runtime': runtime, 'sdk': sdk, 'plugins': {}}
    for spec in PLUGINS:
        source = UPSTREAM / spec['folder']
        project = tomllib.loads((source / 'pyproject.toml').read_text('utf8'))['project']
        if project['dependencies'] != ['auto-mas-core==' + sdk]:
            raise ValueError(f"Unverified dependency set: {project}")
        if not str(project.get('requires-python', '')).startswith('>=3.12'):
            raise ValueError(f"Unverified Python requirement: {project}")
        module = spec['module']
        if not (source / 'src' / module / '__init__.py').is_file():
            raise ValueError(module)
        keywords = project.get('keywords') or []
        if f'auto-mas-id:{module}' not in keywords:
            raise ValueError(f'{module}: plugin identity keyword missing')
        verify_declaration(source, module, spec['script_type'], spec['supports_execution'])
        license_name = project.get('license')
        if not isinstance(license_name, str) or not license_name.strip() or '\n' in license_name:
            raise ValueError(f'{module}: license metadata missing')
        repository = (project.get('urls') or {}).get('Repository') or (project.get('urls') or {}).get('Homepage') or ''
        item = package(source, project['name'])
        item.update(
            version=project['version'],
            module=module,
            script_type=spec['script_type'],
            supports_execution=spec['supports_execution'],
            display_name=spec['display_name'],
            license=license_name.strip(),
            source=source_url(repository, source),
            repository=repository,
            permissions=spec['permissions'],
        )
        manifest['plugins'][project['name']] = item
    (OUT / 'mas-components.json').write_text(json.dumps(manifest, indent=2, ensure_ascii=False), 'utf8')


if __name__ == '__main__':
    build()
