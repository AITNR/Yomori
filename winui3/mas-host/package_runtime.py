"""Build a relocatable, isolated MAS component on the Windows Actions runner.

Trusted plugin checkouts are pinned by repository and commit. Module, entry,
version, supported task modes, execution-session capability and dependencies
are read from the real plugin declaration instead of a fixed plugin table.
"""
import argparse
import ast
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import shutil
import subprocess
import sys
import tempfile
import tomllib
import zipfile

HOST_DIR = Path(__file__).resolve().parent
if str(HOST_DIR) not in sys.path:
    sys.path.insert(0, str(HOST_DIR))

ROOT = Path(__file__).resolve().parents[2]
UPSTREAM = ROOT / 'upstream'
OUT = ROOT / 'mas-assets'
MAS = UPSTREAM / 'mas'
RUNTIME = ROOT / 'mas-stage'

MODE_ATTRIBUTES = {
    'AUTO_PROXY': 'AutoProxy',
    'SCRIPT_CONFIG': 'ScriptConfig',
    'SCRIPT_VIEW': 'ScriptView',
}
DEFAULT_MODES = ['AutoProxy', 'ScriptConfig', 'ScriptView']
ALLOWED_SESSION_REASONS = {'unsupported_config'}
PLUGIN_ID = re.compile(r'^(?!\.{1,2}$)[^/\\:*?"<>|\s\x00-\x1f]{1,80}$')
PACKAGE_NAME = re.compile(r'^auto-mas-[a-z0-9][a-z0-9-]{0,70}$')
MODULE_NAME = re.compile(r'^[A-Za-z_][A-Za-z0-9_]{0,63}$')
FIELD_NAME = re.compile(r'^[A-Za-z_][A-Za-z0-9_]{0,63}$')
REPOSITORY = re.compile(r'^https://github\.com/AUTO-MAS-Project/[A-Za-z0-9._-]+$')
TAG = re.compile(r'^[0-9A-Za-z][0-9A-Za-z._+-]{0,119}$')
I18N_HEADER = re.compile(r'^\s*<!--\s*auto-mas:i18n\s+(.*?)\s*-->', re.S)
SOURCE_URL = re.compile(r'^https://github\.com/AUTO-MAS-Project/[A-Za-z0-9._-]+/tree/[0-9a-f]{40}$')
SERVICE_MODULE = re.compile(
    r'^[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*:[A-Za-z_][A-Za-z0-9_]*$')
REQUIREMENT_NAME = re.compile(r'^([A-Za-z0-9][A-Za-z0-9._-]*)(.*)$')
ALLOWED_MODES = {'AutoProxy', 'ScriptConfig', 'ScriptView'}
ALLOWED_THIRD_PARTY = {
    'pillow', 'psutil', 'pywin32', 'websockets', 'fastapi', 'httpx', 'pydantic',
    'loguru', 'starlette', 'uvicorn', 'aiofiles', 'gitpython', 'plyer', 'windows-toasts',
    'jinja2', 'comtypes', 'pycaw', 'pycryptodome', 'truststore', 'packaging',
    'rapidocr-onnxruntime', 'pyautogui', 'numpy', 'opencv-python', 'maafw', 'mss',
    'json5', 'protobuf', 'pyyaml', 'sentry-sdk', 'tomli-w', 'tzdata', 'zstandard',
    'pyzipper', 'blinker', 'python-socks', 'pyproject-metadata', 'watchdog',
}
MAX_ARCHIVE_BYTES = 8 * 1024 * 1024 * 1024
MAX_ARCHIVE_ENTRY_BYTES = 4 * 1024 * 1024 * 1024
MAX_ARCHIVE_ENTRIES = 100_000
RUNTIME_PERMISSIONS = [
    '仅在任务 Worker 中按需运行，不加入系统 PATH 或注册表',
    '只读加载固定运行环境与插件，运行数据写入本次任务的私有目录',
]
RUNTIME_DISPLAY_NAME = '私有 Python 和 MAS SDK'
RUNTIME_LICENSE = 'PSF-2.0 AND AGPL-3.0-or-later'
RUNTIME_PTH = 'Lib\nDLLs\n.\nLib/site-packages\nsdk\nimport site\n'
RUNTIME_CACHE_SCHEMA = 1
RUNTIME_CACHE_ARCHIVE = 'mas-runtime.zip'
RUNTIME_CACHE_METADATA = 'runtime-cache.json'
ADMIN_POLICY_FILE = 'admin_policy.json'
ADMIN_POLICY_PATH = HOST_DIR / ADMIN_POLICY_FILE
POLICY_VERSION = 1
EXECUTION_PRIVILEGES = {'ordinary', 'inherit-admin'}
ADMIN_POLICY_FIELDS = {'module', 'script_type', 'repository', 'ref'}
TREE_HASH_ROOT_MARKERS = {'.ready', '.component.json'}
RUNTIME_CACHE_RUNTIME_FIELDS = {
    'entry', 'sdk', 'license', 'source', 'permissions', 'sha256', 'bytes', 'tree_sha256',
}
RUNTIME_BASE_PATTERNS = ('python.exe', '*.dll', 'LICENSE.txt')
RUNTIME_LIB_IGNORED = {'site-packages', 'test', 'idlelib', 'ensurepip'}
# T06 reads the pinned SDK's static identity; no additional executable content.
RUNTIME_MAS_FILES = ('LICENSE', 'pyproject.toml', 'uv.lock', 'interface.json',
                     'plugins/auto_mas_core/pyproject.toml')
RUNTIME_REQUIREMENTS = 'requirements-runtime.txt'
RUNTIME_MAS_TREES = (
    ('app', 'app'),
    ('res', 'res'),
    ('plugins/auto_mas_core/src', 'sdk'),
)
RUNTIME_IGNORED_NAMES = {'.git', '__pycache__', '.venv'}
RUNTIME_TEMP_SUFFIXES = ('.tmp', '.temp', '.swp', '.swo', '~')

# Trusted plugin sources. Only these repositories at these exact commits may
# contribute code to the embedded component manifest. Permissions describe the
# file and process scope shown before installation.
TRUSTED_PLUGINS = [
    {
        'folder': 'bettergi',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-BetterGI-Adapter',
        'ref': '53683fc707f85769c0d412fc15ab8b6b854683b3',
        'display_name': 'BetterGI 专项',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '读写所选 BetterGI 目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'maa',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-MAA-Adapter',
        'ref': '5ef50a4576407df22592cad7983c12b9c324d41f',
        'display_name': 'MAA 专项',
        'permissions': [
            '读取所选 MAA 目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'okww',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-Okww-Adapter',
        'ref': '735e6331b3e1db2a0c9a2aea740aaacfd11820ba',
        'display_name': 'ok-ww 专项',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '读写所选 ok-ww 目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'whimbox',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-Whimbox-Adapter',
        'ref': '515aecf3b5b8ecb228958769bf8af5ab399d5670',
        'display_name': '奇想盒专项',
        'execution_privilege': 'inherit-admin',
        'requires_elevation': True,
        'permissions': [
            '沿用目标会话代理已有的管理员权限，不触发 UAC',
            '读写所选奇想盒目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'zzzod',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-ZzzOd-Adapter',
        'ref': 'b3da3ef0420c74ebb99ec82b272421670ebf86e4',
        'display_name': '绝区零一条龙专项',
        'execution_privilege': 'inherit-admin',
        'requires_elevation': True,
        'permissions': [
            '沿用目标会话代理已有的管理员权限，不触发 UAC',
            '读写所选绝区零一条龙目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'oknte',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-OkNte-Adapter',
        'ref': '15cb5bdba34d91183e2145a08ea8fce9776a1d07',
        'display_name': 'ok-nte 专项',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '读写所选 ok-nte 目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'src',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-SRC-Adapter',
        'ref': '3ebe763343064598c8ed11653b34f855ca7568b1',
        'display_name': 'SRC 专项',
        'permissions': [
            '读取所选 SRC 目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'baah',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-BAAH-Adapter',
        'ref': '2a369074f4d620e1a788673adc6f4205a700b766',
        'display_name': 'BAAH 专项',
        'permissions': [
            '读取所选 BAAH 目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
]

OFFICIAL_PLUGINS = [
    {
        'folder': 'general_emulator',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-General-Emulator-Adapter',
        'ref': '53234a935e0983b7f6ec13cfe747cd4c962c5b23',
        'display_name': '通用模拟器适配',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '读取本机模拟器或 Android 设备的安装目录与配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'ldplayer',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-LDPlayer-Adapter',
        'ref': '01547a9027e6568e60a90ab5de1dee5707efd28d',
        'display_name': '雷电模拟器适配',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '读取雷电模拟器的安装目录与实例配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'mod_avd',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-ModAVD-Adapter',
        'ref': '3257203ae6d45c7ccde84fe9793e22117587ff3b',
        'display_name': 'ModAVD 模拟器适配',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '读取 ModAVD 的安装目录与实例配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'mumu',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-MuMu-Adapter',
        'ref': '78a6fa13845b62695a2ed6db247df3579c010b1b',
        'display_name': 'MuMu 模拟器适配',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '读取 MuMu 模拟器的安装目录与实例配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'win_process',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-Win-Process-Adapter',
        'ref': 'b8767724815a393c2177367011e604bb1ee828ee',
        'display_name': '通用 Windows 进程适配',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '枚举并读取本机 Windows 游戏进程信息',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'running_overview',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-Running-Overview',
        'ref': 'afaca6f2c2ac10289818eb60c43e3489693db654',
        'display_name': '运行总览',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '读取当前桌面与模拟器画面用于本地预览',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'obs_replay',
        'repository': 'https://github.com/AUTO-MAS-Project/auto-mas-plugin-tool-obs-replay',
        'ref': 'b7d399445f2005d10b6ecfb25da8ea616cad1cdc',
        'display_name': 'OBS 失败回放',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '连接本机 OBS WebSocket 并保存失败任务的回放视频',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'virtual_display',
        'repository': 'https://github.com/AUTO-MAS-Project/auto-mas-plugin-tool-virtual-display',
        'ref': '603ab17b0455e9400b83f16254ca39212e7bfd20',
        'display_name': '虚拟显示器',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '读取并调整本机虚拟显示器或桌面会话状态',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
]

ALL_PLUGIN_SPECS = TRUSTED_PLUGINS + OFFICIAL_PLUGINS

INSTALL_ONLY_NOTE = '插件未声明本地用户执行会话支持（需同时声明 AutoProxy 模式与有效的 execution_session_check），仅可安装检查文件，不会加入执行队列。'
ELEVATION_NOTE = '插件运行时强制要求管理员权限或触发 UAC 提权，Yomori 仅以当前账户普通权限运行插件，无法满足该权限要求，因此仅可安装检查文件，不会加入执行队列。'
MAIN_SESSION_ONLY_NOTE = '插件声明有效但仅支持与主控同一用户的主会话，可加入主控本机任务队列，不能用于独立用户会话或跨机执行。'
NON_SCRIPT_NOTE = '该插件不是脚本适配插件，作为游戏、工具或服务依赖安装，不能直接加入任务队列。'


def git_value(source, *args):
    try:
        result = subprocess.run(['git', '-C', str(source), *args], check=True,
                                capture_output=True, text=True, timeout=15)
        return result.stdout.strip()
    except Exception:
        return None


def git_commit(source):
    value = git_value(source, 'rev-parse', 'HEAD')
    if value and len(value) == 40 and all(ch in '0123456789abcdef' for ch in value):
        return value
    return None


def normalize_repository(value):
    text = (value or '').strip().rstrip('/')
    if text.lower().endswith('.git'):
        text = text[:-4]
    return text.lower()


def _load_json_strict(text, label):
    def object_pairs(pairs):
        result = {}
        for key, value in pairs:
            if key in result:
                raise ValueError(f'{label}: duplicate JSON key {key!r}')
            result[key] = value
        return result
    try:
        return json.loads(text, object_pairs_hook=object_pairs)
    except json.JSONDecodeError as exc:
        raise ValueError(f'{label}: invalid JSON') from exc


def load_admin_policy(path=None):
    path = Path(ADMIN_POLICY_PATH if path is None else path)
    if not path.is_file():
        raise ValueError(f'Missing admin policy: {path}')
    raw = _load_json_strict(path.read_text('utf8'), str(path))
    if not isinstance(raw, dict) or set(raw) != {'version', 'plugins'}:
        raise ValueError('Admin policy must contain exactly version and plugins')
    if type(raw['version']) is not int or raw['version'] != POLICY_VERSION:
        raise ValueError(f'Unsupported admin policy version: {raw["version"]!r}')
    plugins = raw['plugins']
    admin_specs = [
        spec for spec in ALL_PLUGIN_SPECS
        if spec.get('execution_privilege', 'ordinary') == 'inherit-admin'
    ]
    if not isinstance(plugins, dict) or len(plugins) != len(admin_specs):
        raise ValueError('Admin policy plugin table must cover the fixed admin identities')
    specs_by_origin = {}
    for spec in admin_specs:
        origin = (spec['repository'], spec['ref'])
        if origin in specs_by_origin:
            raise ValueError(f'Duplicate pinned admin identity: {origin}')
        specs_by_origin[origin] = spec
    normalized = {}
    seen_modules = set()
    seen_script_types = set()
    seen_repositories = set()
    seen_refs = set()
    for name, entry in plugins.items():
        if not isinstance(name, str) or not PACKAGE_NAME.fullmatch(name):
            raise ValueError(f'Invalid admin policy package name: {name!r}')
        if not isinstance(entry, dict) or set(entry) != ADMIN_POLICY_FIELDS:
            raise ValueError(f'{name}: admin policy entry must contain exactly {sorted(ADMIN_POLICY_FIELDS)}')
        module = entry['module']
        script_type = entry['script_type']
        repository = entry['repository']
        ref = entry['ref']
        if not isinstance(module, str) or not MODULE_NAME.fullmatch(module):
            raise ValueError(f'{name}: invalid admin policy module')
        if not isinstance(script_type, str) or not script_type or script_type != script_type.strip() or \
                len(script_type) > 80 or any(ord(ch) < 32 or ord(ch) == 127 for ch in script_type):
            raise ValueError(f'{name}: invalid admin policy script type')
        if not isinstance(repository, str) or not REPOSITORY.fullmatch(repository) or \
                repository.lower().endswith('.git'):
            raise ValueError(f'{name}: invalid admin policy repository')
        if not isinstance(ref, str) or not re.fullmatch(r'[0-9a-f]{40}', ref):
            raise ValueError(f'{name}: invalid admin policy commit')
        if module in seen_modules or script_type in seen_script_types or \
                repository in seen_repositories or ref in seen_refs:
            raise ValueError(f'{name}: duplicate admin policy identity')
        origin = (repository, ref)
        if origin not in specs_by_origin:
            raise ValueError(f'{name}: admin policy does not match a pinned admin plugin')
        seen_modules.add(module)
        seen_script_types.add(script_type)
        seen_repositories.add(repository)
        seen_refs.add(ref)
        normalized[name] = {
            'module': module,
            'script_type': script_type,
            'repository': repository,
            'ref': ref,
        }
    if {(entry['repository'], entry['ref']) for entry in normalized.values()} != set(specs_by_origin):
        raise ValueError('Admin policy does not cover exactly the pinned admin identities')
    return {'version': raw['version'], 'plugins': normalized}


def _resolve_execution_privilege(name, module, script_type, spec, policy):
    expected = spec.get('execution_privilege', 'ordinary')
    if expected not in EXECUTION_PRIVILEGES:
        raise ValueError(f'{name}: invalid pinned execution privilege {expected!r}')
    entry = policy['plugins'].get(name)
    if expected == 'inherit-admin':
        if entry is None:
            raise ValueError(f'{name}: package is not a pinned inherit-admin identity')
        if entry['repository'] != spec['repository'] or entry['ref'] != spec['ref']:
            raise ValueError(f'{name}: admin policy repository or commit does not match pinned plugin')
        if entry['module'] != module or entry['script_type'] != script_type:
            raise ValueError(f'{name}: admin policy module or script type does not match plugin declaration')
        return 'inherit-admin'
    if entry is not None:
        raise ValueError(f'{name}: ordinary package cannot claim an inherit-admin identity')
    return 'ordinary'


def verify_trusted_checkout(source, spec):
    if not source.is_dir():
        raise ValueError(f"Missing trusted plugin checkout: {source}")
    commit = git_value(source, 'rev-parse', 'HEAD')
    if not commit or commit.lower() != spec['ref'].lower():
        raise ValueError(f"{source.name}: checkout commit does not match trusted manifest")
    origin = normalize_repository(git_value(source, 'config', '--get', 'remote.origin.url'))
    if origin != normalize_repository(spec['repository']):
        raise ValueError(f"{source.name}: checkout origin does not match trusted repository")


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
            if not file.is_file():
                continue
            relative = file.relative_to(source)
            if set(relative.parts).intersection({'.git', '__pycache__', '.venv'}):
                continue
            if len(relative.parts) == 1 and relative.name in TREE_HASH_ROOT_MARKERS:
                continue
            # Checkout times differ on every runner. The archive hash is also the install key.
            entry = zipfile.ZipInfo(relative.as_posix())
            entry.compress_type = zipfile.ZIP_DEFLATED
            entry.create_system = 0
            entry.external_attr = 0x20
            with file.open('rb') as src, archive.open(entry, 'w') as dest:
                shutil.copyfileobj(src, dest, length=1024 * 1024)
    with path.open('rb') as stream:
        digest = hashlib.file_digest(stream, 'sha256').hexdigest()
    print(name, path.stat().st_size, digest)
    return {
        'sha256': digest,
        'bytes': path.stat().st_size,
        'tree_sha256': _tree_sha256_zip(path),
    }


def _sha256_file(path):
    with Path(path).open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def _tree_sha256_entries(entries):
    prepared = []
    for path, digest in entries:
        if not isinstance(path, str) or not isinstance(digest, str) or \
                not re.fullmatch(r'[0-9a-f]{64}', digest):
            raise ValueError(f'Invalid tree hash entry: {path!r}')
        normalized = path.replace('\\', '/')
        if normalized in TREE_HASH_ROOT_MARKERS:
            continue
        prepared.append((normalized.encode('utf8'), normalized, digest))
    prepared.sort(key=lambda item: item[0])
    payload = b''.join(
        f'{digest}  {path}\n'.encode('utf8')
        for _, path, digest in prepared
    )
    return hashlib.sha256(payload).hexdigest()


def _tree_sha256_zip(path):
    path = Path(path)
    entries = []
    seen = set()
    with zipfile.ZipFile(path) as archive:
        for info in archive.infolist():
            if info.is_dir():
                continue
            name = info.filename
            _verify_zip_name(name)
            normalized = name.replace('\\', '/')
            if normalized in seen:
                raise ValueError(f'Duplicate archive entry: {path}:{name}')
            seen.add(normalized)
            if normalized in TREE_HASH_ROOT_MARKERS:
                continue
            digest = hashlib.sha256()
            with archive.open(info) as stream:
                for chunk in iter(lambda: stream.read(1024 * 1024), b''):
                    digest.update(chunk)
            entries.append((normalized, digest.hexdigest()))
    return _tree_sha256_entries(entries)


def _is_runtime_temp_name(name):
    lowered = name.lower()
    return lowered.startswith('~$') or lowered.endswith(RUNTIME_TEMP_SUFFIXES)


def _is_runtime_ignored(relative, extra=()):
    ignored = {name.lower() for name in RUNTIME_IGNORED_NAMES}
    ignored.update(name.lower() for name in extra)
    for part in Path(relative).parts:
        if part.lower() in ignored or _is_runtime_temp_name(part):
            return True
    return False


def _iter_runtime_files(root, extra=()):
    root = Path(root)
    if not root.is_dir():
        return []
    result = []
    for path in sorted(root.rglob('*')):
        if not path.is_file():
            continue
        relative = path.relative_to(root)
        if _is_runtime_ignored(relative, extra):
            continue
        result.append((path, relative))
    return result


def _base_runtime_files(base):
    base = Path(base)
    found = {}
    for pattern in RUNTIME_BASE_PATTERNS:
        for path in base.glob(pattern):
            if not path.is_file():
                continue
            relative = path.relative_to(base)
            if _is_runtime_ignored(relative):
                continue
            logical = relative.as_posix()
            found[logical] = (path, logical)
    for folder, extra in (('DLLs', ()), ('Lib', RUNTIME_LIB_IGNORED)):
        directory = base / folder
        if not directory.is_dir():
            raise ValueError(f'Missing Python runtime directory: {directory}')
        for path, relative in _iter_runtime_files(directory, extra):
            logical = (Path(folder) / relative).as_posix()
            found[logical] = (path, logical)
    return [found[key] for key in sorted(found)]


def _mas_runtime_files(mas_root):
    mas_root = Path(mas_root)
    found = {}
    for name in RUNTIME_MAS_FILES:
        path = mas_root / name
        if not path.is_file() or _is_runtime_ignored(Path(name)):
            raise ValueError(f'Missing MAS runtime file: {path}')
        found[name] = (path, name, name)
    for folder, target in RUNTIME_MAS_TREES:
        directory = mas_root / folder
        if not directory.is_dir():
            raise ValueError(f'Missing MAS runtime tree: {directory}')
        for path, relative in _iter_runtime_files(directory):
            logical = (Path(folder) / relative).as_posix()
            runtime_path = (Path(target) / relative).as_posix()
            found[logical] = (path, logical, runtime_path)
    return [found[key] for key in sorted(found)]


def _host_runtime_files(host_dir):
    host_dir = Path(host_dir)
    found = {}
    for path in sorted(host_dir.glob('yomori_*.py')):
        if path.is_file() and not _is_runtime_ignored(Path(path.name)):
            found[path.name] = path
    editor_fields = host_dir / 'editor_fields.py'
    if not editor_fields.is_file():
        raise ValueError(f'Missing packaging helper: {editor_fields}')
    found[editor_fields.name] = editor_fields
    admin_policy = host_dir / ADMIN_POLICY_FILE
    if not admin_policy.is_file():
        raise ValueError(f'Missing admin policy: {admin_policy}')
    found[admin_policy.name] = admin_policy
    return sorted(found.items())


def _runtime_file_record(path, logical_path, runtime_path):
    path = Path(path)
    return {
        'path': logical_path,
        'runtime_path': runtime_path,
        'bytes': path.stat().st_size,
        'sha256': _sha256_file(path),
    }


def _canonical_json_bytes(value):
    return json.dumps(
        value, ensure_ascii=False, sort_keys=True, separators=(',', ':')
    ).encode('utf8')


def _run_quiet(args, cwd=None):
    result = subprocess.run(
        args, cwd=cwd, capture_output=True, text=True, encoding='utf8', errors='replace')
    if result.returncode:
        detail = (result.stderr or result.stdout).strip()
        raise RuntimeError(f"{' '.join(args)} failed: {detail}")
    return result.stdout.strip()


def _uv_version():
    version = _run_quiet(['uv', '--version'])
    if not version:
        raise RuntimeError('uv version missing')
    return version


def _export_runtime_requirements():
    output = Path(MAS) / RUNTIME_REQUIREMENTS
    _run_quiet([
        'uv', 'export', '--frozen', '--no-dev', '--no-emit-project', '--no-header',
        '--output-file', RUNTIME_REQUIREMENTS,
    ], cwd=MAS)
    if not output.is_file():
        raise RuntimeError('uv export did not produce requirements-runtime.txt')
    return output.read_bytes()


def _runtime_platform_info():
    system = 'windows' if sys.platform == 'win32' else platform.system().lower()
    machine = platform.machine().lower()
    arch = {
        'amd64': 'x64',
        'x86_64': 'x64',
    }.get(machine, machine)
    return {'os': system or sys.platform, 'arch': arch}


def _runtime_python_info():
    return {
        'implementation': sys.implementation.name,
        'version': platform.python_version(),
        'build': ' '.join(sys.version.split()),
    }


def runtime_cache_identity(
    *,
    base=None,
    mas_root=None,
    host_dir=None,
    package_path=None,
    uv_version=None,
    requirements_sha256=None,
    platform_info=None,
    python_info=None,
    mas_repository=None,
    mas_commit=None,
):
    base = Path(sys.base_prefix if base is None else base)
    mas_root = Path(MAS if mas_root is None else mas_root)
    host_dir = Path(HOST_DIR if host_dir is None else host_dir)
    package_path = Path(Path(__file__) if package_path is None else package_path)
    if platform_info is None:
        platform_info = _runtime_platform_info()
    if python_info is None:
        python_info = _runtime_python_info()
    if uv_version is None:
        uv_version = _uv_version()
    if requirements_sha256 is None:
        requirements_sha256 = hashlib.sha256(_export_runtime_requirements()).hexdigest()
    if not isinstance(requirements_sha256, str) or not re.fullmatch(r'[0-9a-f]{64}', requirements_sha256):
        raise ValueError('Runtime requirements hash invalid')

    if mas_repository is None or mas_commit is None:
        mas_project = tomllib.loads((mas_root / 'pyproject.toml').read_text('utf8')).get('project') or {}
        repository = (mas_project.get('urls') or {}).get('Repository') or \
            'https://github.com/AUTO-MAS-Project/AUTO-MAS'
        if mas_repository is None:
            mas_repository = normalize_repository(repository)
        if mas_commit is None:
            mas_commit = git_commit(mas_root)
    if isinstance(mas_repository, str):
        mas_repository = normalize_repository(mas_repository)
    if isinstance(mas_commit, str):
        mas_commit = mas_commit.strip().lower()
    if not isinstance(mas_repository, str) or not re.fullmatch(
            REPOSITORY.pattern, mas_repository, re.IGNORECASE):
        raise ValueError('MAS repository invalid for runtime cache')
    if not isinstance(mas_commit, str) or not re.fullmatch(r'[0-9a-f]{40}', mas_commit):
        raise ValueError('MAS checkout commit missing for runtime cache')

    inputs = {
        'schema': RUNTIME_CACHE_SCHEMA,
        'platform': platform_info,
        'python': python_info,
        'base_files': [
            _runtime_file_record(path, logical, logical)
            for path, logical in _base_runtime_files(base)
        ],
        'mas': {
            'repository': mas_repository,
            'commit': mas_commit,
            'files': [
                _runtime_file_record(path, logical, runtime_path)
                for path, logical, runtime_path in _mas_runtime_files(mas_root)
            ],
        },
        'host_files': [
            _runtime_file_record(path, name, name)
            for name, path in _host_runtime_files(host_dir)
        ],
        'package_runtime': _runtime_file_record(
            package_path, 'winui3/mas-host/package_runtime.py', 'winui3/mas-host/package_runtime.py'),
        'uv': {
            'version': uv_version,
            'requirements_sha256': requirements_sha256,
        },
    }
    return {
        'cache_key': hashlib.sha256(_canonical_json_bytes(inputs)).hexdigest(),
        'inputs': inputs,
    }


def _node_name(node):
    if isinstance(node, ast.Name):
        return node.id
    if isinstance(node, ast.Attribute):
        return node.attr
    return ''


def _dotted(node):
    if isinstance(node, ast.Name):
        return node.id
    if isinstance(node, ast.Attribute):
        prefix = _dotted(node.value)
        return f'{prefix}.{node.attr}' if prefix else node.attr
    return ''


def _constant_str(node):
    if isinstance(node, ast.Constant) and isinstance(node.value, str):
        return node.value
    return None


def _literal_strings(node):
    if isinstance(node, ast.Constant) and isinstance(node.value, str):
        return [node.value]
    return [value for child in ast.walk(node) for value in [_constant_str(child)] if value is not None]


def _parse_module_trees(module_root):
    trees = []
    for path in sorted(module_root.rglob('*.py')):
        if '__pycache__' in path.parts:
            continue
        trees.append((path, ast.parse(path.read_text('utf8'), filename=str(path))))
    return trees


def _top_classes(trees):
    classes = {}
    for _, tree in trees:
        for node in tree.body:
            if isinstance(node, ast.ClassDef):
                classes.setdefault(node.name, []).append(node)
    return classes


def _find_class(name, classes):
    matches = classes.get(name, [])
    if len(matches) != 1:
        raise ValueError(f'Expected one declaration class {name}, found {len(matches)}')
    return matches[0]


def _functions(trees):
    functions = {}
    for _, tree in trees:
        for node in tree.body:
            if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)):
                functions.setdefault(node.name, node)
    return functions


def _nested_class(cls_node, type_name):
    for item in cls_node.body:
        if isinstance(item, ast.ClassDef) and item.name == type_name:
            return item
    return None


def _direct_fields(cls_node):
    fields = {}
    for item in cls_node.body:
        if isinstance(item, ast.AnnAssign) and isinstance(item.target, ast.Name):
            fields[item.target.id] = (item.annotation, item.value)
        elif isinstance(item, ast.Assign):
            for target in item.targets:
                if isinstance(target, ast.Name):
                    fields[target.id] = (None, item.value)
    return fields


def _class_fields(cls_node, classes, seen=None):
    seen = set() if seen is None else seen
    if id(cls_node) in seen:
        return {}
    seen.add(id(cls_node))
    fields = {}
    for base in cls_node.bases:
        base_name = _node_name(base)
        if base_name in classes and len(classes[base_name]) == 1:
            fields.update(_class_fields(classes[base_name][0], classes, seen))
    fields.update(_direct_fields(cls_node))
    return fields


def _nested_groups(cls_node):
    """Map nested group classes to their outer field names on cls_node."""
    groups = []
    for item in cls_node.body:
        target = None
        annotation = None
        if isinstance(item, ast.AnnAssign) and isinstance(item.target, ast.Name):
            target, annotation = item.target.id, item.annotation
        elif isinstance(item, ast.Assign):
            annotation = item.value
            if len(item.targets) == 1 and isinstance(item.targets[0], ast.Name):
                target = item.targets[0].id
        if target is None or annotation is None:
            continue
        type_name = _node_name(annotation)
        nested = _nested_class(cls_node, type_name)
        if nested is not None:
            groups.append((target, nested))
    return groups


def _operator_modes(node, module_functions):
    if not isinstance(node, (ast.Tuple, ast.List, ast.Set)):
        raise ValueError('supported_modes must be a literal tuple/list/set')
    modes = []
    for item in node.elts:
        attr = _node_name(item) if isinstance(item, ast.Attribute) else None
        if attr not in MODE_ATTRIBUTES:
            value = _constant_str(item)
            if value not in DEFAULT_MODES:
                raise ValueError(f'Unknown supported_modes entry: {ast.dump(item)}')
            mode = value
        else:
            mode = MODE_ATTRIBUTES[attr]
        if mode not in modes:
            modes.append(mode)
    if not modes:
        raise ValueError('supported_modes must not be empty')
    return modes


def _collect_returns(node):
    returns = []

    def walk(current):
        if isinstance(current, (ast.FunctionDef, ast.AsyncFunctionDef, ast.Lambda, ast.ClassDef)):
            return
        if isinstance(current, ast.Return):
            returns.append(current.value)
        for child in ast.iter_child_nodes(current):
            walk(child)

    for statement in node.body:
        walk(statement)
    return returns


def _return_value_ok(value):
    if value is None:
        return True, True
    if isinstance(value, ast.Constant):
        if value.value is None:
            return True, True
        if isinstance(value.value, str) and value.value in ALLOWED_SESSION_REASONS:
            return False, True
        return False, False
    if isinstance(value, ast.IfExp):
        body_none, body_ok = _return_value_ok(value.body)
        else_none, else_ok = _return_value_ok(value.orelse)
        return body_none or else_none, body_ok and else_ok
    return False, False


def _approved_execution_check(node, local_functions, all_functions):
    if node is None:
        return False
    if isinstance(node, ast.Constant) and node.value is None:
        return False
    if isinstance(node, ast.Lambda):
        can_none, valid = _return_value_ok(node.body)
        return can_none and valid
    if isinstance(node, ast.Name):
        function = local_functions.get(node.id) or all_functions.get(node.id)
        if function is None:
            return False
        returns = _collect_returns(function)
        if not returns:
            return True
        can_none = False
        for value in returns:
            allows_none, valid = _return_value_ok(value)
            if not valid:
                return False
            can_none = can_none or allows_none
        return can_none
    return False


def _parse_declaration(trees):
    classes = _top_classes(trees)
    all_functions = _functions(trees)
    found = None
    for path, tree in trees:
        local_functions = {
            node.name: node for node in tree.body
            if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef))
        }
        for cls_node in [node for node in ast.walk(tree) if isinstance(node, ast.ClassDef)]:
            if not any(_node_name(base) == 'ScriptAdapterPlugin' for base in cls_node.bases):
                continue
            assignments = {}
            for item in cls_node.body:
                if isinstance(item, ast.Assign):
                    for target in item.targets:
                        if isinstance(target, ast.Name):
                            assignments[target.id] = item.value
                elif isinstance(item, ast.AnnAssign) and isinstance(item.target, ast.Name) and item.value is not None:
                    assignments[item.target.id] = item.value
            decl = assignments.get('decl')
            if not isinstance(decl, ast.Call) or _node_name(decl.func) != 'ScriptTypeDecl':
                continue
            script_key = _constant_str(assignments.get('script_type_key'))
            if not script_key:
                continue
            if found is not None:
                raise ValueError('Multiple ScriptAdapterPlugin declarations found')
            keywords = {keyword.arg: keyword.value for keyword in decl.keywords if keyword.arg}
            script_type = _node_name(keywords.get('script_type'))
            user_type = _node_name(keywords.get('user_type'))
            if not script_type or not user_type:
                raise ValueError('ScriptTypeDecl requires script_type and user_type')
            plan_node = keywords.get('plan_type')
            plan_type = None
            if plan_node is not None and not (isinstance(plan_node, ast.Constant) and plan_node.value is None):
                plan_type = _node_name(plan_node)
                if not plan_type:
                    raise ValueError('ScriptTypeDecl plan_type must be a class name or None')
            modes = _operator_modes(keywords['supported_modes'], local_functions) \
                if 'supported_modes' in keywords else list(DEFAULT_MODES)
            check_ok = _approved_execution_check(keywords.get('execution_session_check'),
                                                 local_functions, all_functions)
            found = {
                'script_type': script_key,
                'script_type_class': script_type,
                'user_type_class': user_type,
                'plan_type_class': plan_type,
                'supported_modes': modes,
                'check_declared': 'execution_session_check' in keywords and not (
                    isinstance(keywords.get('execution_session_check'), ast.Constant)
                    and keywords['execution_session_check'].value is None),
                'supports_execution': 'AutoProxy' in modes and check_ok,
                'classes': classes,
            }
    if found is None:
        raise ValueError('ScriptAdapterPlugin declaration not found')
    return found


def _find_plan_ref(annotation):
    if annotation is None:
        return None
    for node in ast.walk(annotation):
        if isinstance(node, ast.Call) and _node_name(node.func) == 'ref':
            args = node.args
            target = _constant_str(args[0]) if args else None
            if target != 'PlanConfig':
                continue
            keywords = {keyword.arg: keyword.value for keyword in node.keywords if keyword.arg}
            default = _constant_str(keywords.get('default')) if 'default' in keywords else ''
            if default is None:
                default = ''
            display = _constant_str(keywords.get('display_field')) if 'display_field' in keywords else ''
            return default.strip(), (display or '').strip()
    return None


def _base_user_plan(mas_root):
    path = Path(mas_root) / 'app/models/config/plugin_script.py'
    if not path.is_file():
        return 'plan_id', '-'
    try:
        tree = ast.parse(path.read_text('utf8'), filename=str(path))
        for node in tree.body:
            if isinstance(node, ast.ClassDef) and node.name == 'UserEntry':
                for item in node.body:
                    if isinstance(item, ast.ClassDef) and item.name == 'Info':
                        for name, (annotation, _) in _direct_fields(item).items():
                            result = _find_plan_ref(annotation)
                            if result is not None:
                                return name, result[0] or '-'
    except Exception:
        pass
    return 'plan_id', '-'


def _path_policy_kind(annotation, aliases=None, seen=None):
    if annotation is None:
        return 'dir'
    seen = set() if seen is None else seen
    if isinstance(annotation, ast.Name):
        if annotation.id in seen:
            return 'dir'
        seen.add(annotation.id)
        if aliases and annotation.id in aliases:
            return _path_policy_kind(aliases[annotation.id], aliases, seen)
    for node in ast.walk(annotation):
        if isinstance(node, ast.Call) and _node_name(node.func) == 'path_policy':
            for keyword in node.keywords:
                if keyword.arg == 'kind' and _constant_str(keyword.value) in ('dir', 'file'):
                    return _constant_str(keyword.value)
    return 'dir'


def _editor_metadata(decl, module_root, mas_root):
    trees = _parse_module_trees(module_root)
    classes = _top_classes(trees)
    aliases = {}
    for _, tree in trees:
        for node in tree.body:
            if isinstance(node, ast.Assign):
                for target in node.targets:
                    if isinstance(target, ast.Name):
                        aliases[target.id] = node.value
            elif isinstance(node, ast.AnnAssign) and isinstance(node.target, ast.Name) and node.value is not None:
                aliases[node.target.id] = node.value
    script_cls = _find_class(decl['script_type_class'], classes)
    user_cls = _find_class(decl['user_type_class'], classes)
    plan_cls = _find_class(decl['plan_type_class'], classes) if decl['plan_type_class'] else None

    editor = {
        'script_root_group': None,
        'script_root_field': None,
        'script_root_kind': None,
        'script_name_group': None,
        'script_name_field': None,
        'account_group': 'info',
        'account_name_field': 'name',
        'account_id_field': None,
        'account_password_field': None,
        'account_enabled_field': 'enabled',
        'account_plan_field': None,
        'account_plan_fixed': None,
        'plan_name_group': None,
        'plan_name_field': None,
        'account_plan_json_group': None,
        'account_plan_json_field': None,
    }

    # Script root path and name fields from the declared script config model.
    candidates = []
    script_name_candidates = []
    for group_name, nested in _nested_groups(script_cls):
        fields = _class_fields(nested, classes)
        for field_name, (annotation, _) in fields.items():
            lower = field_name.lower()
            annotation_text = ast.unparse(annotation) if annotation is not None else ''
            if ('path' in annotation_text.lower() and
                    (lower in ('rootpath', 'path') or lower.endswith('path'))):
                if lower == 'rootpath':
                    rank = 0
                elif lower == 'path' and group_name.lower() == 'info':
                    rank = 1
                elif lower.endswith('path') and group_name.lower() in ('info', 'script'):
                    rank = 2
                else:
                    rank = 3
                candidates.append((rank, group_name, field_name, annotation))
            if lower == 'name' and ('str' in annotation_text.lower()):
                script_name_candidates.append((0 if group_name.lower() == 'info' else 1,
                                               group_name, field_name))
    if candidates:
        candidates.sort(key=lambda item: item[:3])
        if len(candidates) > 1 and candidates[0][0] == candidates[1][0] and \
                candidates[0][1:3] != candidates[1][1:3]:
            raise ValueError('Ambiguous script root path declaration')
        _, group_name, field_name, annotation = candidates[0]
        if not FIELD_NAME.fullmatch(group_name) or not FIELD_NAME.fullmatch(field_name):
            raise ValueError('Invalid script root field metadata')
        editor['script_root_group'] = group_name
        editor['script_root_field'] = field_name
        editor['script_root_kind'] = _path_policy_kind(annotation, aliases)
    if script_name_candidates:
        script_name_candidates.sort()
        _, group_name, field_name = script_name_candidates[0]
        if FIELD_NAME.fullmatch(group_name) and FIELD_NAME.fullmatch(field_name):
            editor['script_name_group'] = group_name
            editor['script_name_field'] = field_name

    # Account fields from the declared user info model.
    user_info = None
    user_group_name = None
    for group_name, nested in _nested_groups(user_cls):
        fields = _class_fields(nested, classes)
        if group_name.lower() == 'info' or any(name.lower() == 'name' for name in fields):
            if user_info is None or group_name.lower() == 'info':
                user_info, user_group_name = fields, group_name
    if user_info is None:
        raise ValueError('User info fields not found')
    if not FIELD_NAME.fullmatch(user_group_name):
        raise ValueError('Invalid account group metadata')
    editor['account_group'] = user_group_name
    for key, field in (
        ('account_name_field', 'name'),
        ('account_enabled_field', 'enabled'),
        ('account_id_field', 'id'),
        ('account_password_field', 'password'),
    ):
        for name in user_info:
            if name.lower() == field:
                editor[key] = name
                break
    if editor['account_name_field'] is None or editor['account_enabled_field'] is None:
        raise ValueError('Account name/enabled declaration missing')

    if decl['plan_type_class']:
        plan_ref = None
        for name, (annotation, _) in user_info.items():
            found = _find_plan_ref(annotation)
            if found is not None:
                plan_ref = (name, found[0])
                break
        if plan_ref is None:
            plan_ref = _base_user_plan(mas_root)
        editor['account_plan_field'] = plan_ref[0]
        editor['account_plan_fixed'] = plan_ref[1] or '-'
        plan_fields = []
        for group_name, nested in _nested_groups(plan_cls):
            fields = _class_fields(nested, classes)
            for field_name, (annotation, _) in fields.items():
                if field_name.lower() == 'name':
                    plan_fields.append((group_name, field_name))
        if not plan_fields:
            raise ValueError('Plan display name declaration missing')
        group_name, field_name = plan_fields[0]
        if not FIELD_NAME.fullmatch(group_name) or not FIELD_NAME.fullmatch(field_name):
            raise ValueError('Invalid plan display metadata')
        editor['plan_name_group'] = group_name
        editor['plan_name_field'] = field_name
        if not FIELD_NAME.fullmatch(plan_ref[0]):
            raise ValueError('Invalid account plan field metadata')

    # Optional account group carrying a JSON one-dragon plan string.
    for group_name, nested in _nested_groups(user_cls):
        if group_name.lower() == 'info':
            continue
        fields = _class_fields(nested, classes)
        if 'Plan' not in fields:
            continue
        annotation, value = fields['Plan']
        annotation_text = ast.unparse(annotation) if annotation is not None else ''
        value_text = ast.unparse(value) if value is not None else ''
        if 'str' in annotation_text.lower() and ('一条龙' in value_text or '计划' in value_text):
            if FIELD_NAME.fullmatch(group_name):
                editor['account_plan_json_group'] = group_name
                editor['account_plan_json_field'] = 'Plan'
                break

    for key in ('script_root_group', 'script_root_field', 'script_root_kind',
                'script_name_group', 'script_name_field',
                'account_group', 'account_name_field', 'account_id_field', 'account_password_field',
                'account_enabled_field', 'account_plan_field',
                'plan_name_group', 'plan_name_field', 'account_plan_json_group', 'account_plan_json_field'):
        value = editor[key]
        if value is not None and not FIELD_NAME.fullmatch(value):
            raise ValueError(f'Invalid editor metadata {key}: {value!r}')
    if editor['script_root_kind'] not in (None, 'dir', 'file'):
        raise ValueError(f"Invalid editor metadata script_root_kind: {editor['script_root_kind']!r}")
    if (editor['script_root_group'] is None) != (editor['script_root_kind'] is None):
        raise ValueError('Incomplete editor metadata: script root kind')
    fixed = editor['account_plan_fixed']
    if fixed is not None and (not fixed or len(fixed) > 40 or any(ord(ch) < 32 or ch in chr(13) + chr(10) for ch in fixed)):
        raise ValueError(f'Invalid editor metadata account_plan_fixed: {fixed!r}')
    for left, right in (('script_root_group', 'script_root_field'),
                        ('script_name_group', 'script_name_field'),
                        ('account_plan_field', 'account_plan_fixed'),
                        ('plan_name_group', 'plan_name_field'),
                        ('account_plan_json_group', 'account_plan_json_field')):
        if (editor[left] is None) != (editor[right] is None):
            raise ValueError(f'Incomplete editor metadata pair: {left}/{right}')
    from editor_fields import collect_editor_fields
    editor['fields'] = collect_editor_fields(decl, module_root, mas_root)
    return editor


def _read_readme_display_name(source):
    readme = source / 'README.md'
    if not readme.is_file():
        return None
    match = I18N_HEADER.match(readme.read_text('utf8', errors='ignore'))
    if not match:
        return None
    try:
        payload = json.loads(match.group(1))
        names = payload.get('display_name_i18n') if isinstance(payload, dict) else None
    except (ValueError, TypeError):
        return None
    if not isinstance(names, dict):
        return None
    for locale in ('zh_CN', 'zh-CN', 'en', 'en_US', 'en-US'):
        value = names.get(locale)
        if isinstance(value, str):
            text = value.strip()
            if 0 < len(text) <= 80 and all(ord(ch) >= 32 and ch not in '\r\n\t' for ch in text):
                return text
    return None


def _normalize_package_name(value):
    return re.sub(r'[-_.]+', '-', value).lower()


def _validate_dependencies(dependencies, sdk, is_script):
    if not isinstance(dependencies, list):
        raise ValueError(f'Invalid dependency list: {dependencies!r}')
    result = []
    seen = set()
    has_core = False
    for item in dependencies:
        if not isinstance(item, str) or not item.strip() or '\n' in item:
            raise ValueError(f'Invalid dependency entry: {item!r}')
        text = item.strip()
        match = REQUIREMENT_NAME.fullmatch(text)
        if not match:
            raise ValueError(f'Invalid dependency requirement: {text!r}')
        name = _normalize_package_name(match.group(1))
        rest = match.group(2)
        if name == 'auto-mas-core':
            expected = f'=={sdk}'
            if rest.strip() != expected or has_core:
                raise ValueError(f'Unverified SDK dependency: {text!r}')
            has_core = True
            normalized = f'auto-mas-core=={sdk}'
            key = name
        else:
            if name.startswith('auto-mas-') or name not in ALLOWED_THIRD_PARTY:
                raise ValueError(f'Unverified dependency set: {text!r}')
            normalized = text
            key = name
        if key in seen:
            raise ValueError(f'Duplicate dependency entry: {text!r}')
        seen.add(key)
        result.append(normalized)
    if is_script and not has_core:
        raise ValueError(f'Script dependency set must include auto-mas-core=={sdk}')
    return result


class _ModuleIndex:
    def __init__(self, module_root):
        self.root = Path(module_root)
        self.trees = {}
        self.classes = {}
        self.values = {}
        self.imports = {}
        for path in sorted(self.root.rglob('*.py')):
            if '__pycache__' in path.parts:
                continue
            tree = ast.parse(path.read_text('utf8'), filename=str(path))
            self.trees[path] = tree
            classes, values, imports = {}, {}, {}
            for node in tree.body:
                if isinstance(node, ast.ClassDef):
                    classes[node.name] = node
                elif isinstance(node, ast.Assign):
                    for target in node.targets:
                        if isinstance(target, ast.Name):
                            values[target.id] = node.value
                elif isinstance(node, ast.AnnAssign) and isinstance(node.target, ast.Name) and node.value is not None:
                    values[node.target.id] = node.value
                elif isinstance(node, ast.ImportFrom):
                    for alias in node.names:
                        if alias.name == '*':
                            continue
                        imports[alias.asname or alias.name] = (node.module or '', node.level, alias.name)
                elif isinstance(node, ast.Import):
                    for alias in node.names:
                        imports[alias.asname or alias.name.split('.')[0]] = (alias.name, 0, '')
            self.classes[path] = classes
            self.values[path] = values
            self.imports[path] = imports

    def _target_file(self, base):
        if base.is_dir() and (base / '__init__.py').is_file():
            return base / '__init__.py'
        candidate = base.with_suffix('.py')
        return candidate if candidate.is_file() else None

    def _resolve_import(self, path, module, level):
        if level:
            anchor = path.parent
            for _ in range(level - 1):
                anchor = anchor.parent
            if not anchor.is_relative_to(self.root):
                return None
            target = anchor.joinpath(*module.split('.')) if module else anchor
        else:
            parts = [part for part in module.split('.') if part]
            if not parts or parts[0] != self.root.name:
                return None
            target = self.root.joinpath(*parts[1:]) if len(parts) > 1 else self.root
        return self._target_file(target)

    def resolve_symbol(self, path, symbol, depth=0, seen=None):
        seen = set() if seen is None else seen
        key = (path, symbol)
        if key in seen or depth > 16:
            return None
        seen.add(key)
        node = self.classes.get(path, {}).get(symbol)
        if isinstance(node, ast.ClassDef):
            return path, node
        if symbol in self.values.get(path, {}):
            return self.resolve_expr(path, self.values[path][symbol], depth + 1, seen)
        if symbol in self.imports.get(path, {}):
            module, level, name = self.imports[path][symbol]
            if not name:
                return None
            target = self._resolve_import(path, module, level)
            if target is None:
                return None
            return self.resolve_symbol(target, name, depth + 1, seen)
        return None

    def resolve_expr(self, path, node, depth=0, seen=None):
        if isinstance(node, ast.Name):
            return self.resolve_symbol(path, node.id, depth, seen)
        if isinstance(node, ast.Attribute):
            if isinstance(node.value, ast.Name) and node.value.id in self.imports.get(path, {}):
                module, level, name = self.imports[path][node.value.id]
                target = self._resolve_import(path, module, level)
                if target is not None:
                    resolved = self.resolve_symbol(target, node.attr, depth, seen)
                    if resolved is not None:
                        return resolved
            return self.resolve_symbol(path, node.attr, depth, seen)
        return None

    def plugin_class(self):
        init = self.root / '__init__.py'
        if not init.is_file():
            raise ValueError(f'{self.root.name}: __init__.py missing')
        resolved = self.resolve_symbol(init, 'PLUGIN')
        if resolved is None:
            raise ValueError(f'{self.root.name}: PLUGIN entry export missing')
        path, cls = resolved
        if not isinstance(cls, ast.ClassDef):
            raise ValueError(f'{self.root.name}: PLUGIN entry is not a class')
        relative = path.relative_to(self.root)
        if relative.name == '__init__.py':
            suffix = relative.parent.parts
        else:
            suffix = (*relative.parent.parts, relative.stem)
        dotted = '.'.join((self.root.name, *suffix)) if suffix else self.root.name
        return path, cls, dotted

    def _local_base(self, path, base):
        if not isinstance(base, ast.Name):
            return None
        if base.id in self.classes.get(path, {}):
            return path, self.classes[path][base.id]
        imported = self.imports.get(path, {}).get(base.id)
        if not imported:
            return None
        module, level, name = imported
        if not name:
            return None
        target = self._resolve_import(path, module, level)
        if target is None:
            return None
        target_cls = self.classes.get(target, {}).get(name)
        return (target, target_cls) if target_cls is not None else None

    def class_kind(self, path, cls, seen=None):
        seen = set() if seen is None else seen
        if id(cls) in seen:
            return None
        seen.add(id(cls))
        kinds = set()
        for base in cls.bases:
            name = _node_name(base)
            imported_name = None
            if isinstance(base, ast.Name) and base.id in self.imports.get(path, {}):
                module, level, original = self.imports[path][base.id]
                if original:
                    imported_name = original
            if name in ('ScriptAdapterPlugin',):
                kinds.add('script')
            elif name in ('GameAdapterPlugin',):
                kinds.add('game')
            elif name in ('ToolPlugin',):
                kinds.add('tool')
            elif name in ('ExtensionPlugin', 'BasePlugin'):
                kinds.add('extension')
            elif imported_name in ('ScriptAdapterPlugin', 'GameAdapterPlugin', 'ToolPlugin',
                                   'ExtensionPlugin', 'BasePlugin'):
                kinds.add({
                    'ScriptAdapterPlugin': 'script',
                    'GameAdapterPlugin': 'game',
                    'ToolPlugin': 'tool',
                    'ExtensionPlugin': 'extension',
                    'BasePlugin': 'extension',
                }[imported_name])
            local = self._local_base(path, base)
            if local is not None:
                sub = self.class_kind(local[0], local[1], seen)
                if sub:
                    kinds.add(sub)
        for kind in ('script', 'game', 'tool', 'extension'):
            if kind in kinds:
                return kind
        return None

    def class_fields(self, path, cls, seen=None):
        seen = set() if seen is None else seen
        if id(cls) in seen:
            return {}
        seen.add(id(cls))
        fields = {}
        for base in cls.bases:
            local = self._local_base(path, base)
            if local is not None:
                fields.update(self.class_fields(local[0], local[1], seen))
        fields.update(_direct_fields(cls))
        return fields

    def _resolve_value(self, path, node, depth=0, seen=None):
        seen = set() if seen is None else seen
        if node is None:
            return None
        if isinstance(node, ast.Constant):
            return node.value
        if isinstance(node, ast.Name):
            key = (path, node.id)
            if key in seen or depth > 16:
                return None
            seen.add(key)
            if node.id in self.values.get(path, {}):
                return self._resolve_value(path, self.values[path][node.id], depth + 1, seen)
            if node.id in self.imports.get(path, {}):
                module, level, name = self.imports[path][node.id]
                if not name:
                    return None
                target = self._resolve_import(path, module, level)
                if target is None:
                    return None
                if name in self.values.get(target, {}):
                    return self._resolve_value(target, self.values[target][name], depth + 1, seen)
                if name in self.trees.get(target, ast.Module(body=[], type_ignores=[])).body:
                    return None
            return None
        if isinstance(node, (ast.Tuple, ast.List, ast.Set)):
            return [self._resolve_value(path, item, depth + 1, seen) for item in node.elts]
        if isinstance(node, ast.Dict):
            result = {}
            for key, value in zip(node.keys, node.values):
                resolved_key = self._resolve_value(path, key, depth + 1, seen)
                resolved_value = self._resolve_value(path, value, depth + 1, seen)
                result[resolved_key] = resolved_value
            return result
        if isinstance(node, ast.Call):
            name = _node_name(node.func)
            if name in ('MappingProxyType', 'dict', 'tuple', 'list', 'frozenset') and node.args:
                return self._resolve_value(path, node.args[0], depth + 1, seen)
        return None

    def _string_sequence(self, path, value, label):
        if value is None:
            return []
        resolved = self._resolve_value(path, value)
        if not isinstance(resolved, list) or any(not isinstance(item, str) for item in resolved):
            raise ValueError(f'{label} must be a literal string tuple/list/set')
        return resolved

    def _service_mapping(self, path, value):
        if value is None:
            return {}
        resolved = self._resolve_value(path, value)
        if not isinstance(resolved, dict):
            raise ValueError('provides_services must be a literal mapping')
        result = {}
        for key, item in resolved.items():
            if not isinstance(key, str) or not isinstance(item, str) or not key or not item:
                raise ValueError('provides_services must map service names to method names')
            result[key] = item
        return result

    def functions(self):
        result = {}
        for path, tree in self.trees.items():
            local = {node.name: node for node in tree.body
                     if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef))}
            result[path] = local
            for name, node in local.items():
                result.setdefault(name, node)
        return result


def _parse_plugin_declaration(index):
    path, cls, service_dotted = index.plugin_class()
    kind = index.class_kind(path, cls)
    if kind is None:
        raise ValueError(f'{index.root.name}: unsupported plugin base class')
    fields = index.class_fields(path, cls)
    values = {name: value for name, (_, value) in fields.items()}
    requires = index._string_sequence(path, values.get('requires'), 'requires')
    wants = index._string_sequence(path, values.get('wants'), 'wants')
    provides = index._service_mapping(path, values.get('provides_services'))
    decl_node = values.get('decl')
    all_functions = index.functions()
    local_functions = {node.name: node for node in index.trees[path].body
                       if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef))}
    common = {
        'kind': kind,
        'class_module': service_dotted,
        'class_name': cls.name,
        'requires': requires,
        'wants': wants,
        'provides_services': provides,
        'script_type': '',
        'supported_modes': [],
        'declared_supports_execution': False,
    }
    if kind == 'script':
        if not isinstance(decl_node, ast.Call) or _node_name(decl_node.func) != 'ScriptTypeDecl':
            raise ValueError(f'{index.root.name}: ScriptTypeDecl declaration not found')
        script_key = index._resolve_value(path, values.get('script_type_key'))
        if not isinstance(script_key, str) or not script_key:
            raise ValueError(f'{index.root.name}: script_type_key must be a literal string')
        keywords = {keyword.arg: keyword.value for keyword in decl_node.keywords if keyword.arg}
        script_type = _node_name(keywords.get('script_type'))
        user_type = _node_name(keywords.get('user_type'))
        if not script_type or not user_type:
            raise ValueError('ScriptTypeDecl requires script_type and user_type')
        plan_node = keywords.get('plan_type')
        plan_type = None
        if plan_node is not None and not (isinstance(plan_node, ast.Constant) and plan_node.value is None):
            plan_type = _node_name(plan_node)
            if not plan_type:
                raise ValueError('ScriptTypeDecl plan_type must be a class name or None')
        modes = _operator_modes(keywords['supported_modes'], local_functions) \
            if 'supported_modes' in keywords else list(DEFAULT_MODES)
        check_ok = _approved_execution_check(keywords.get('execution_session_check'),
                                             local_functions, all_functions)
        common.update({
            'script_type': script_key,
            'script_type_class': script_type,
            'user_type_class': user_type,
            'plan_type_class': plan_type,
            'supported_modes': modes,
            'check_declared': 'execution_session_check' in keywords and not (
                isinstance(keywords.get('execution_session_check'), ast.Constant)
                and keywords['execution_session_check'].value is None),
            'declared_supports_execution': 'AutoProxy' in modes and check_ok,
            'classes': _top_classes(_parse_module_trees(index.root)),
        })
    elif kind == 'game':
        if not isinstance(decl_node, ast.Call) or _node_name(decl_node.func) != 'GameTypeDecl':
            raise ValueError(f'{index.root.name}: GameTypeDecl declaration not found')
    elif kind == 'tool':
        if not isinstance(decl_node, ast.Call) or _node_name(decl_node.func) != 'ToolDecl':
            raise ValueError(f'{index.root.name}: ToolDecl declaration not found')
    return common


def inspect_plugin(source, spec, sdk, mas_root, policy=None):
    source = Path(source)
    mas_root = Path(mas_root)
    policy = load_admin_policy() if policy is None else policy
    pyproject = tomllib.loads((source / 'pyproject.toml').read_text('utf8'))
    project = pyproject.get('project')
    if not isinstance(project, dict):
        raise ValueError('Plugin pyproject missing [project]')
    name = project.get('name')
    version = project.get('version')
    if not isinstance(name, str) or not PACKAGE_NAME.fullmatch(name):
        raise ValueError(f'Unverified plugin package name: {name!r}')
    if not isinstance(version, str) or not version.strip() or len(version) > 80 or '\n' in version:
        raise ValueError('Plugin version missing')
    keywords = project.get('keywords') or []
    if not isinstance(keywords, list) or 'auto-mas-plugin' not in keywords:
        raise ValueError(f'{name}: auto-mas-plugin keyword missing')
    ids = [item.removeprefix('auto-mas-id:') for item in keywords
           if isinstance(item, str) and item.startswith('auto-mas-id:')]
    if len(ids) != 1 or not PLUGIN_ID.fullmatch(ids[0]):
        raise ValueError(f'{name}: plugin identity keyword missing or invalid')
    plugin_id = ids[0]
    if not str(project.get('requires-python', '')).startswith('>=3.12'):
        raise ValueError(f'Unverified Python requirement: {project.get("requires-python")!r}')
    license_raw = project.get('license')
    license_name = None
    if isinstance(license_raw, str) and license_raw.strip() and '\n' not in license_raw:
        license_name = license_raw.strip()
    elif isinstance(license_raw, dict):
        text = license_raw.get('text')
        if isinstance(text, str) and text.strip() and '\n' not in text:
            license_name = text.strip()
        else:
            file_name = license_raw.get('file')
            if isinstance(file_name, str) and file_name.strip():
                candidate = source / file_name.strip()
                if candidate.is_file():
                    content = candidate.read_text('utf8', errors='ignore')[:8192]
                    if 'AFFERO GENERAL PUBLIC LICENSE' in content.upper():
                        license_name = 'AGPL-3.0-or-later'
                    elif 'MIT LICENSE' in content.upper():
                        license_name = 'MIT'
                    elif 'GNU GENERAL PUBLIC LICENSE' in content.upper():
                        license_name = 'GPL-3.0-or-later'
                    else:
                        license_name = file_name.strip()
    if not isinstance(license_name, str) or not license_name.strip() or '\n' in license_name:
        raise ValueError(f'{name}: license metadata missing')
    license_name = license_name.strip()
    urls = project.get('urls') or {}
    repository = urls.get('Repository') or urls.get('Homepage') or ''
    if not isinstance(repository, str) or not REPOSITORY.fullmatch(repository.strip().rstrip('/')):
        raise ValueError(f'{name}: repository is not a trusted AUTO-MAS project URL')
    repository = repository.strip().rstrip('/')

    src = source / 'src'
    modules = sorted(path.name for path in src.iterdir()
                     if path.is_dir() and (path / '__init__.py').is_file() and not path.name.startswith('.'))
    if len(modules) != 1 or not MODULE_NAME.fullmatch(modules[0]):
        raise ValueError(f'{name}: expected one importable module under src')
    module = modules[0]
    module_root = source / 'src' / module
    index = _ModuleIndex(module_root)
    decl = _parse_plugin_declaration(index)
    is_script = decl['kind'] == 'script'
    dependencies = _validate_dependencies(project.get('dependencies') or [], sdk, is_script)
    entry = f'src/{module}/__init__.py'
    editor = _editor_metadata(decl, module_root, mas_root) if is_script else None

    display_name = _read_readme_display_name(source) or spec['display_name']
    execution_privilege = _resolve_execution_privilege(
        name, module, decl['script_type'], spec, policy)
    if execution_privilege == 'inherit-admin':
        repository = policy['plugins'][name]['repository']
    requires_elevation = bool(spec.get('requires_elevation', False))
    blocked_by_elevation = requires_elevation and execution_privilege != 'inherit-admin'
    declared_supports_execution = bool(decl['declared_supports_execution'])
    supports_execution = declared_supports_execution and not blocked_by_elevation
    supports_main_execution = is_script and not blocked_by_elevation
    permissions = list(spec['permissions'])
    if blocked_by_elevation:
        permissions.append(ELEVATION_NOTE)
    elif is_script and not supports_execution:
        permissions.append(MAIN_SESSION_ONLY_NOTE)
    elif not is_script:
        permissions.append(NON_SCRIPT_NOTE)
    elif not supports_execution:
        permissions.append(INSTALL_ONLY_NOTE)
    return {
        'plugin_id': plugin_id,
        'display_name': display_name,
        'version': version.strip(),
        'module': module,
        'entry': entry,
        'script_type': decl['script_type'],
        'supported_modes': decl['supported_modes'],
        'declared_supports_execution': declared_supports_execution,
        'requires_elevation': requires_elevation,
        'execution_privilege': execution_privilege,
        'policy_version': policy['version'],
        'supports_execution': supports_execution,
        'supports_main_execution': supports_main_execution,
        'dependencies': dependencies,
        'license': license_name.strip(),
        'source': f"{spec['repository']}/tree/{spec['ref']}",
        'repository': repository,
        'permissions': permissions,
        'editor': editor,
        '_kind': decl['kind'],
        '_requires': list(decl['requires']),
        '_wants': list(decl['wants']),
        '_provides_services': dict(decl['provides_services']),
        '_service_module': decl['class_module'],
        '_service_class': decl['class_name'],
    }


def _locate_trusted_checkout(spec, upstream=UPSTREAM):
    direct = Path(upstream) / spec['folder']
    if direct.is_dir():
        verify_trusted_checkout(direct, spec)
        return direct
    if Path(upstream).is_dir():
        for child in sorted(Path(upstream).iterdir()):
            if not child.is_dir() or not (child / '.git').exists():
                continue
            commit = git_value(child, 'rev-parse', 'HEAD')
            origin = normalize_repository(git_value(child, 'config', '--get', 'remote.origin.url'))
            if commit and commit.lower() == spec['ref'].lower() and \
                    origin == normalize_repository(spec['repository']):
                return child
    raise ValueError(f"Missing trusted plugin checkout: {spec['folder']} ({spec['repository']}@{spec['ref']})")


def _build_service_catalog(plugins, analyses, tag):
    providers = {}
    for name, info in analyses.items():
        for service in info['_provides_services']:
            if service in providers:
                raise ValueError(f'Duplicate service provider {service}: {providers[service]} / {name}')
            if info.get('execution_privilege', 'ordinary') == 'inherit-admin' or info['requires_elevation']:
                raise ValueError(f'Admin or elevated plugin {name} cannot provide services')
            providers[service] = name
    package_order = list(plugins)
    for name in package_order:
        root_info = analyses[name]
        visited = {name}
        visiting = set()
        ordered = []

        def visit(provider_name, phase):
            if provider_name in visited or provider_name in visiting:
                return
            info = analyses[provider_name]
            if info['_kind'] == 'game':
                return
            if info.get('execution_privilege', 'ordinary') == 'inherit-admin' or info['requires_elevation']:
                raise ValueError(f'Service dependency {provider_name} requires admin inheritance or elevation')
            visiting.add(provider_name)
            for service_name in info['_requires']:
                provider = providers.get(service_name)
                if provider is not None:
                    visit(provider, phase)
            visiting.remove(provider_name)
            visited.add(provider_name)
            ordered.append((provider_name, phase))

        for service_name in root_info['_requires']:
            provider = providers.get(service_name)
            if provider is not None:
                visit(provider, 'before')

        provided_services = set(root_info['_provides_services'])
        if root_info.get('execution_privilege', 'ordinary') == 'inherit-admin' and ordered:
            raise ValueError(f'Admin plugin {name} cannot load service plugins')
        grown = bool(provided_services)
        while grown:
            grown = False
            for other in package_order:
                if other in visited:
                    continue
                info = analyses[other]
                if info['_kind'] not in ('extension', 'tool'):
                    continue
                provides = info['_provides_services']
                if not provides:
                    continue
                deps = info['_requires']
                if not any(service_name in provided_services for service_name in deps):
                    continue
                for service_name in deps:
                    provider = providers.get(service_name)
                    if provider is not None and provider not in visited:
                        visit(provider, 'after')
                if other not in visited:
                    if info.get('execution_privilege', 'ordinary') == 'inherit-admin' or info['requires_elevation']:
                        raise ValueError(f'Service dependency {other} requires admin inheritance or elevation')
                    visited.add(other)
                    ordered.append((other, 'after'))
                    provided_services.update(provides)
                    grown = True

        services = []
        for provider_name, phase in ordered:
            info = analyses[provider_name]
            services.append({
                'name': info['plugin_id'],
                'module': f"{info['_service_module']}:{info['_service_class']}",
                'phase': phase,
                'config': None,
                'plugin_package': provider_name,
                'plugin_hash': plugins[provider_name]['sha256'],
            })
        plugins[name]['service_plugins'] = services

    root_services = {}
    for name in package_order:
        if analyses[name]['_provides_services']:
            root_services[name] = {
                'plugin_package': name,
                'plugin_hash': plugins[name]['sha256'],
            }
    return root_services


def _reused_runtime(zip_path, manifest_path, sdk, expected_source=None):
    zip_path = Path(zip_path)
    metadata = json.loads(Path(manifest_path).read_text('utf8'))
    if not isinstance(metadata, dict):
        raise ValueError('Reused runtime manifest must be a JSON object')
    runtime = metadata.get('runtime', metadata)
    if not isinstance(runtime, dict):
        raise ValueError('Reused runtime manifest missing runtime object')
    metadata_sdk = metadata.get('sdk')
    if metadata_sdk is not None and metadata_sdk != sdk:
        raise ValueError(f'Reused runtime SDK {metadata_sdk!r} does not match {sdk!r}')
    if runtime.get('sdk') != sdk:
        raise ValueError('Reused runtime entry SDK does not match current SDK')
    if not zip_path.is_file():
        raise ValueError(f'Missing reused runtime archive: {zip_path}')
    sha256 = runtime.get('sha256')
    byte_count = runtime.get('bytes')
    if not isinstance(sha256, str) or not re.fullmatch(r'[0-9a-f]{64}', sha256):
        raise ValueError('Reused runtime metadata missing valid sha256')
    if not isinstance(byte_count, int) or byte_count <= 0 or byte_count > MAX_ARCHIVE_BYTES:
        raise ValueError('Reused runtime metadata missing valid bytes')
    if runtime.get('entry') != 'python.exe':
        raise ValueError('Reused runtime entry must be python.exe')
    if not isinstance(runtime.get('license'), str) or not runtime['license'].strip():
        raise ValueError('Reused runtime metadata missing license')
    if not isinstance(runtime.get('source'), str) or not SOURCE_URL.fullmatch(runtime['source']):
        raise ValueError('Reused runtime source is not a pinned AUTO-MAS repository URL')
    if expected_source is not None and runtime['source'] != expected_source:
        raise ValueError(
            f"Reused runtime source {runtime['source']!r} does not match {expected_source!r}")
    permissions = runtime.get('permissions')
    if not isinstance(permissions, list) or not permissions or any(
            not isinstance(item, str) or not item.strip() for item in permissions):
        raise ValueError('Reused runtime metadata missing permissions')
    target = OUT / 'mas-runtime.zip'
    shutil.copy2(zip_path, target)
    _verify_archive(target, sha256, byte_count, ['python.exe'])
    actual_tree = _tree_sha256_zip(target)
    declared_tree = runtime.get('tree_sha256')
    if declared_tree is not None:
        if not isinstance(declared_tree, str) or not re.fullmatch(r'[0-9a-f]{64}', declared_tree):
            raise ValueError('Reused runtime tree_sha256 is invalid')
        if declared_tree != actual_tree:
            raise ValueError('Reused runtime tree_sha256 does not match archive contents')
    result = dict(runtime)
    result['sdk'] = sdk
    result['entry'] = 'python.exe'
    result['tree_sha256'] = actual_tree
    result['display_name'] = result.get('display_name') or '私有 Python 和 MAS SDK'
    return result


def _atomic_copy_file(source, target):
    source = Path(source)
    target = Path(target)
    target.parent.mkdir(parents=True, exist_ok=True)
    try:
        if source.resolve() == target.resolve():
            return
    except OSError:
        pass
    handle, temp_name = tempfile.mkstemp(
        prefix=f'.{target.name}.', suffix='.tmp', dir=target.parent)
    os.close(handle)
    temp = Path(temp_name)
    try:
        shutil.copy2(source, temp)
        os.replace(temp, target)
    finally:
        try:
            temp.unlink()
        except OSError:
            pass


def _atomic_write_text(target, value):
    target = Path(target)
    target.parent.mkdir(parents=True, exist_ok=True)
    handle, temp_name = tempfile.mkstemp(
        prefix=f'.{target.name}.', suffix='.tmp', dir=target.parent)
    temp = Path(temp_name)
    try:
        with os.fdopen(handle, 'w', encoding='utf8', newline='\n') as stream:
            stream.write(value)
        os.replace(temp, target)
    finally:
        try:
            temp.unlink()
        except OSError:
            pass


def _discard_runtime_cache(cache_dir):
    cache_dir = Path(cache_dir)
    for name in (RUNTIME_CACHE_ARCHIVE, RUNTIME_CACHE_METADATA):
        try:
            (cache_dir / name).unlink()
        except OSError:
            pass
    try:
        cache_dir.rmdir()
    except OSError:
        pass


def _runtime_cache_record(runtime, sdk, expected_source):
    if not isinstance(runtime, dict) or set(runtime) != RUNTIME_CACHE_RUNTIME_FIELDS:
        raise ValueError('Runtime cache runtime fields invalid')
    if runtime['entry'] != 'python.exe':
        raise ValueError('Runtime cache entry must be python.exe')
    if not isinstance(runtime['sdk'], str) or runtime['sdk'] != sdk or not sdk.strip():
        raise ValueError('Runtime cache SDK mismatch')
    if runtime['license'] != RUNTIME_LICENSE:
        raise ValueError('Runtime cache license mismatch')
    if not isinstance(runtime['source'], str) or not SOURCE_URL.fullmatch(runtime['source']):
        raise ValueError('Runtime cache source is not a pinned AUTO-MAS repository URL')
    if not isinstance(expected_source, str) or runtime['source'] != expected_source:
        raise ValueError('Runtime cache source mismatch')
    if runtime['permissions'] != RUNTIME_PERMISSIONS:
        raise ValueError('Runtime cache permissions mismatch')
    sha256 = runtime['sha256']
    byte_count = runtime['bytes']
    tree_sha256 = runtime['tree_sha256']
    if not isinstance(sha256, str) or not re.fullmatch(r'[0-9a-f]{64}', sha256):
        raise ValueError('Runtime cache sha256 invalid')
    if not isinstance(tree_sha256, str) or not re.fullmatch(r'[0-9a-f]{64}', tree_sha256):
        raise ValueError('Runtime cache tree_sha256 invalid')
    if type(byte_count) is not int or byte_count <= 0 or byte_count > MAX_ARCHIVE_BYTES:
        raise ValueError('Runtime cache bytes invalid')
    return {
        'entry': runtime['entry'],
        'sdk': runtime['sdk'],
        'license': runtime['license'],
        'source': runtime['source'],
        'permissions': list(runtime['permissions']),
        'sha256': sha256,
        'bytes': byte_count,
        'tree_sha256': tree_sha256,
    }


def _cached_runtime(cache_dir, identity, sdk, expected_source):
    cache_dir = Path(cache_dir)
    archive = cache_dir / RUNTIME_CACHE_ARCHIVE
    metadata_path = cache_dir / RUNTIME_CACHE_METADATA
    if not archive.exists() and not metadata_path.exists():
        return None
    try:
        if not archive.is_file() or not metadata_path.is_file():
            raise ValueError('incomplete runtime cache')
        metadata = json.loads(metadata_path.read_text('utf8'))
        if not isinstance(metadata, dict) or set(metadata) != {
                'schema', 'cache_key', 'inputs', 'runtime'}:
            raise ValueError('runtime cache metadata fields invalid')
        if type(metadata['schema']) is not int or metadata['schema'] != RUNTIME_CACHE_SCHEMA:
            raise ValueError('runtime cache schema mismatch')
        key = metadata['cache_key']
        if not isinstance(key, str) or not re.fullmatch(r'[0-9a-f]{64}', key) or \
                key != identity['cache_key']:
            raise ValueError('runtime cache key mismatch')
        if _canonical_json_bytes(metadata['inputs']) != _canonical_json_bytes(identity['inputs']):
            raise ValueError('runtime cache inputs mismatch')
        runtime = _runtime_cache_record(metadata['runtime'], sdk, expected_source)
        _verify_archive(archive, runtime['sha256'], runtime['bytes'], ['python.exe'])
        if _tree_sha256_zip(archive) != runtime['tree_sha256']:
            raise ValueError('runtime cache tree hash mismatch')
        target = OUT / RUNTIME_CACHE_ARCHIVE
        _atomic_copy_file(archive, target)
        _verify_archive(target, runtime['sha256'], runtime['bytes'], ['python.exe'])
        runtime['display_name'] = RUNTIME_DISPLAY_NAME
        return runtime
    except Exception as exc:
        _discard_runtime_cache(cache_dir)
        print(f'Runtime cache miss: {exc}', file=sys.stderr)
        return None


def _write_runtime_cache(cache_dir, identity, runtime):
    cache_dir = Path(cache_dir)
    record = _runtime_cache_record(
        {key: runtime[key] for key in RUNTIME_CACHE_RUNTIME_FIELDS},
        runtime.get('sdk'), runtime.get('source'))
    archive = OUT / RUNTIME_CACHE_ARCHIVE
    _verify_archive(archive, record['sha256'], record['bytes'], ['python.exe'])
    if _tree_sha256_zip(archive) != record['tree_sha256']:
        raise ValueError('Runtime cache tree hash mismatch')
    cache_dir.mkdir(parents=True, exist_ok=True)
    _atomic_copy_file(archive, cache_dir / RUNTIME_CACHE_ARCHIVE)
    metadata = {
        'schema': RUNTIME_CACHE_SCHEMA,
        'cache_key': identity['cache_key'],
        'inputs': identity['inputs'],
        'runtime': record,
    }
    _atomic_write_text(
        cache_dir / RUNTIME_CACHE_METADATA,
        json.dumps(metadata, indent=2, ensure_ascii=False, sort_keys=True) + '\n',
    )


def _build_runtime(sdk, mas_source, requirements=None):
    if requirements is None:
        requirements = _export_runtime_requirements()
    RUNTIME.mkdir()
    base = Path(sys.base_prefix)
    for source, logical in _base_runtime_files(base):
        target = RUNTIME / logical
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(source, target)
    requirements_path = Path(MAS) / RUNTIME_REQUIREMENTS
    requirements_path.write_bytes(requirements)
    subprocess.run([
        'uv', 'pip', 'install', '--target', str(RUNTIME / 'Lib/site-packages'),
        '--require-hashes', '-r', RUNTIME_REQUIREMENTS,
    ], cwd=MAS, check=True)
    (RUNTIME / 'python312._pth').write_text(RUNTIME_PTH, encoding='ascii')
    for source, _logical, runtime_path in _mas_runtime_files(MAS):
        target = RUNTIME / runtime_path
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(source, target)
    for name, source in _host_runtime_files(HOST_DIR):
        shutil.copy2(source, RUNTIME / name)
    runtime = package(RUNTIME, 'mas-runtime')
    runtime.update(
        entry='python.exe',
        sdk=sdk,
        license=RUNTIME_LICENSE,
        source=mas_source,
        display_name=RUNTIME_DISPLAY_NAME,
        permissions=list(RUNTIME_PERMISSIONS),
    )
    return runtime


def _runtime_for_build(sdk, mas_source, reuse_runtime_zip=None, reuse_runtime_manifest=None,
                       runtime_cache_dir=None):
    if reuse_runtime_zip:
        return _reused_runtime(reuse_runtime_zip, reuse_runtime_manifest, sdk, mas_source)
    if runtime_cache_dir is None:
        return _build_runtime(sdk, mas_source)
    requirements = _export_runtime_requirements()
    identity = runtime_cache_identity(
        requirements_sha256=hashlib.sha256(requirements).hexdigest())
    runtime = _cached_runtime(runtime_cache_dir, identity, sdk, mas_source)
    if runtime is not None:
        return runtime
    runtime = _build_runtime(sdk, mas_source, requirements)
    try:
        _write_runtime_cache(runtime_cache_dir, identity, runtime)
    except Exception as exc:
        print(f'Runtime cache write failed; using new archive: {exc}', file=sys.stderr)
    return runtime


def build(tag='unpublished', reuse_runtime_zip=None, reuse_runtime_manifest=None,
          runtime_cache_dir=None):
    if sys.platform != 'win32' or sys.version_info[:2] != (3, 12):
        raise RuntimeError('Windows CPython 3.12 required')
    tag = (tag or '').strip()
    if not TAG.fullmatch(tag):
        raise ValueError(f'Invalid component tag: {tag!r}')
    if bool(reuse_runtime_zip) != bool(reuse_runtime_manifest):
        raise ValueError('--reuse-runtime-zip and --reuse-runtime-manifest must be used together')
    if runtime_cache_dir is not None:
        runtime_cache_dir = str(runtime_cache_dir).strip()
        if not runtime_cache_dir:
            raise ValueError('--runtime-cache-dir must not be empty')
        if reuse_runtime_zip:
            raise ValueError('--runtime-cache-dir cannot be combined with runtime reuse')
    policy = load_admin_policy()
    OUT.mkdir()
    sdk = tomllib.loads((MAS / 'plugins/auto_mas_core/pyproject.toml').read_text('utf8'))['project']['version']
    mas_project = tomllib.loads((MAS / 'pyproject.toml').read_text('utf8'))['project']
    mas_source = source_url(
        mas_project.get('urls', {}).get('Repository') or 'https://github.com/AUTO-MAS-Project/AUTO-MAS', MAS)
    runtime = _runtime_for_build(
        sdk, mas_source, reuse_runtime_zip, reuse_runtime_manifest, runtime_cache_dir)

    analyses = {}
    plugins = {}
    for spec in ALL_PLUGIN_SPECS:
        source = _locate_trusted_checkout(spec)
        info = inspect_plugin(source, spec, sdk, MAS, policy)
        project = tomllib.loads((source / 'pyproject.toml').read_text('utf8'))['project']
        name = project['name']
        if name in plugins:
            raise ValueError(f'Duplicate plugin package: {name}')
        item = package(source, name)
        item.update({key: value for key, value in info.items() if not key.startswith('_')})
        plugins[name] = item
        analyses[name] = info
        print('Plugin', name, 'kind=' + info['_kind'], 'module=' + info['module'],
              'script_type=' + info['script_type'],
              'modes=' + ','.join(info['supported_modes']),
              'privilege=' + info['execution_privilege'],
              'supports_execution=' + str(info['supports_execution']).lower(),
              'supports_main_execution=' + str(info['supports_main_execution']).lower())
    admin_packages = {
        name for name, info in analyses.items()
        if info['execution_privilege'] == 'inherit-admin'
    }
    if admin_packages != set(policy['plugins']):
        raise ValueError('Admin policy identities do not match the generated manifest')
    services = _build_service_catalog(plugins, analyses, tag)
    manifest = {
        'schema': 2,
        'tag': tag,
        'sdk': sdk,
        'runtime': runtime,
        'services': services,
        'plugins': plugins,
    }
    manifest_path = OUT / 'mas-components.json'
    manifest_path.write_text(json.dumps(manifest, indent=2, ensure_ascii=False), 'utf8')
    verify_manifest(manifest, OUT, tag)


def _verify_zip_name(name):
    if not name or '\x00' in name or '\\' in name or name.startswith('/'):
        raise ValueError(f'Unsafe archive entry: {name!r}')
    parts = name.split('/')
    if any(part in ('..', '') for part in parts) and name != '':
        raise ValueError(f'Unsafe archive entry: {name!r}')
    if re.match(r'^[A-Za-z]:', name):
        raise ValueError(f'Unsafe archive entry: {name!r}')


def _verify_archive(path, sha256, byte_count, required_entries):
    path = Path(path)
    if not path.is_file():
        raise ValueError(f'Missing archive: {path}')
    if path.stat().st_size != byte_count:
        raise ValueError(f'Archive size mismatch: {path}')
    with path.open('rb') as stream:
        digest = hashlib.file_digest(stream, 'sha256').hexdigest()
    if digest != sha256:
        raise ValueError(f'Archive hash mismatch: {path}')
    with zipfile.ZipFile(path) as archive:
        infos = archive.infolist()
        if len(infos) > MAX_ARCHIVE_ENTRIES:
            raise ValueError(f'Archive has too many entries: {path}')
        total = 0
        names = set()
        for info in infos:
            _verify_zip_name(info.filename)
            if info.file_size > MAX_ARCHIVE_ENTRY_BYTES:
                raise ValueError(f'Archive entry too large: {path}:{info.filename}')
            if info.file_size < 0:
                raise ValueError(f'Archive entry size invalid: {path}:{info.filename}')
            total += info.file_size
            if total > MAX_ARCHIVE_BYTES * 2:
                raise ValueError(f'Archive expands too large: {path}')
            names.add(info.filename)
        for required in required_entries:
            if required not in names:
                raise ValueError(f'Archive missing entry {required}: {path}')


def _manifest_editor_ok(editor, is_script):
    if editor is None:
        return not is_script
    if not isinstance(editor, dict):
        return False
    for key in ('account_group', 'account_name_field', 'account_enabled_field'):
        value = editor.get(key)
        if not isinstance(value, str) or not FIELD_NAME.fullmatch(value):
            return False
    if editor.get('script_root_group'):
        if not isinstance(editor.get('script_root_field'), str) or not FIELD_NAME.fullmatch(editor['script_root_field']):
            return False
        if editor.get('script_root_kind') not in ('dir', 'file'):
            return False
    elif editor.get('script_root_field') or editor.get('script_root_kind'):
        return False
    if 'fields' in editor and not isinstance(editor['fields'], list):
        return False
    return True


def verify_manifest(manifest, assets_dir=None, expected_tag=None, policy=None):
    if not isinstance(manifest, dict):
        raise ValueError('Manifest must be a JSON object')
    if manifest.get('schema') != 2:
        raise ValueError('Manifest schema must be 2')
    tag = manifest.get('tag')
    if not isinstance(tag, str) or not TAG.fullmatch(tag):
        raise ValueError('Manifest tag invalid')
    if expected_tag is not None and tag != expected_tag:
        raise ValueError(f'Manifest tag {tag!r} does not match {expected_tag!r}')
    sdk = manifest.get('sdk')
    if not isinstance(sdk, str) or not sdk.strip():
        raise ValueError('Manifest SDK missing')
    policy = load_admin_policy() if policy is None else policy
    if policy.get('version') != POLICY_VERSION:
        raise ValueError('Admin policy version invalid')
    runtime = manifest.get('runtime')
    if not isinstance(runtime, dict):
        raise ValueError('Manifest runtime missing')
    runtime_sha = runtime.get('sha256')
    runtime_bytes = runtime.get('bytes')
    if not isinstance(runtime_sha, str) or not re.fullmatch(r'[0-9a-f]{64}', runtime_sha):
        raise ValueError('Runtime sha256 invalid')
    if not isinstance(runtime_bytes, int) or runtime_bytes <= 0 or runtime_bytes > MAX_ARCHIVE_BYTES:
        raise ValueError('Runtime bytes invalid')
    if runtime.get('entry') != 'python.exe' or runtime.get('sdk') != sdk:
        raise ValueError('Runtime entry or SDK invalid')
    if not isinstance(runtime.get('license'), str) or not runtime['license'].strip():
        raise ValueError('Runtime license missing')
    if not isinstance(runtime.get('source'), str) or not SOURCE_URL.fullmatch(runtime['source']):
        raise ValueError('Runtime source invalid')
    runtime_tree = runtime.get('tree_sha256')
    if not isinstance(runtime_tree, str) or not re.fullmatch(r'[0-9a-f]{64}', runtime_tree):
        raise ValueError('Runtime tree_sha256 invalid')
    runtime_permissions = runtime.get('permissions')
    if not isinstance(runtime_permissions, list) or not runtime_permissions or any(
            not isinstance(item, str) or not item.strip() for item in runtime_permissions):
        raise ValueError('Runtime permissions invalid')
    plugins = manifest.get('plugins')
    if not isinstance(plugins, dict) or not plugins:
        raise ValueError('Manifest plugins table missing or empty')
    pinned = {f"{spec['repository']}/tree/{spec['ref']}": spec for spec in ALL_PLUGIN_SPECS}
    seen_sources = set()
    for name, plugin in plugins.items():
        if not isinstance(name, str) or not PACKAGE_NAME.fullmatch(name) or not isinstance(plugin, dict):
            raise ValueError(f'Invalid plugin entry: {name!r}')
        for key in ('plugin_id', 'display_name', 'version', 'module', 'entry', 'license',
                    'source', 'repository', 'permissions', 'tree_sha256',
                    'execution_privilege', 'policy_version'):
            if key not in plugin:
                raise ValueError(f'{name}: missing field {key}')
        if not isinstance(plugin['version'], str) or not plugin['version'].strip():
            raise ValueError(f'{name}: invalid version')
        if not isinstance(plugin['module'], str) or not MODULE_NAME.fullmatch(plugin['module']):
            raise ValueError(f'{name}: invalid module')
        if plugin['entry'] != f"src/{plugin['module']}/__init__.py":
            raise ValueError(f'{name}: entry does not match module')
        if not isinstance(plugin['source'], str) or not SOURCE_URL.fullmatch(plugin['source']):
            raise ValueError(f'{name}: untrusted source')
        if plugin['source'] not in pinned:
            raise ValueError(f'{name}: source is not a pinned official plugin commit')
        if plugin['source'] in seen_sources:
            raise ValueError(f'{name}: duplicate pinned plugin source')
        seen_sources.add(plugin['source'])
        spec = pinned[plugin['source']]
        execution_privilege = _resolve_execution_privilege(
            name, plugin['module'], plugin.get('script_type') or '', spec, policy)
        if plugin['execution_privilege'] != execution_privilege:
            raise ValueError(f'{name}: execution_privilege does not match fixed admin policy')
        if type(plugin['policy_version']) is not int or plugin['policy_version'] != policy['version']:
            raise ValueError(f'{name}: policy_version does not match fixed admin policy')
        if execution_privilege == 'inherit-admin':
            entry = policy['plugins'][name]
            if plugin['source'] != f"{entry['repository']}/tree/{entry['ref']}":
                raise ValueError(f'{name}: admin source does not match fixed policy')
            if plugin['repository'] != entry['repository']:
                raise ValueError(f'{name}: admin repository does not match fixed policy')
        if not isinstance(plugin['repository'], str) or not REPOSITORY.fullmatch(plugin['repository']):
            raise ValueError(f'{name}: untrusted repository')
        sha = plugin.get('sha256')
        size = plugin.get('bytes')
        tree = plugin.get('tree_sha256')
        if not isinstance(sha, str) or not re.fullmatch(r'[0-9a-f]{64}', sha):
            raise ValueError(f'{name}: invalid sha256')
        if not isinstance(tree, str) or not re.fullmatch(r'[0-9a-f]{64}', tree):
            raise ValueError(f'{name}: invalid tree_sha256')
        if not isinstance(size, int) or size <= 0 or size > MAX_ARCHIVE_BYTES:
            raise ValueError(f'{name}: invalid bytes')
        permissions = plugin['permissions']
        if not isinstance(permissions, list) or not permissions or any(
                not isinstance(item, str) or not item.strip() for item in permissions):
            raise ValueError(f'{name}: invalid permissions')
        for required_permission in spec['permissions']:
            if required_permission not in permissions:
                raise ValueError(f'{name}: pinned permissions missing')
        if not isinstance(plugin['plugin_id'], str) or not PLUGIN_ID.fullmatch(plugin['plugin_id']):
            raise ValueError(f'{name}: invalid plugin_id')
        script_type = plugin.get('script_type')
        if script_type is None:
            script_type = ''
        if not isinstance(script_type, str) or len(script_type) > 80:
            raise ValueError(f'{name}: invalid script_type')
        is_script = bool(script_type)
        modes = plugin.get('supported_modes')
        if not isinstance(modes, list) or any(mode not in ALLOWED_MODES for mode in modes) or \
                len(set(modes)) != len(modes):
            raise ValueError(f'{name}: invalid supported_modes')
        if is_script and not modes:
            raise ValueError(f'{name}: script plugin requires supported_modes')
        if not is_script and modes:
            raise ValueError(f'{name}: non-script plugin must not declare supported_modes')
        supports_execution = plugin.get('supports_execution')
        supports_main_execution = plugin.get('supports_main_execution')
        requires_elevation = plugin.get('requires_elevation')
        declared_supports_execution = plugin.get('declared_supports_execution')
        if not isinstance(supports_execution, bool) or not isinstance(supports_main_execution, bool) or \
                not isinstance(requires_elevation, bool) or not isinstance(declared_supports_execution, bool):
            raise ValueError(f'{name}: capability fields must be booleans')
        if requires_elevation != bool(spec.get('requires_elevation', False)):
            raise ValueError(f'{name}: requires_elevation does not match pinned manifest')
        blocked_by_elevation = requires_elevation and execution_privilege != 'inherit-admin'
        if not is_script and declared_supports_execution:
            raise ValueError(f'{name}: non-script plugin cannot declare execution support')
        if declared_supports_execution and 'AutoProxy' not in modes:
            raise ValueError(f'{name}: declared execution requires AutoProxy')
        if supports_execution != (declared_supports_execution and not blocked_by_elevation):
            raise ValueError(f'{name}: supports_execution does not match verified declaration')
        if supports_execution and 'AutoProxy' not in modes:
            raise ValueError(f'{name}: independent execution requires AutoProxy')
        if supports_main_execution != (is_script and not blocked_by_elevation):
            raise ValueError(f'{name}: supports_main_execution does not match verified script declaration')
        if not is_script and (supports_execution or supports_main_execution):
            raise ValueError(f'{name}: non-script plugin cannot support execution')
        if blocked_by_elevation:
            if ELEVATION_NOTE not in permissions:
                raise ValueError(f'{name}: elevated plugin permission note missing')
        elif execution_privilege == 'inherit-admin' and ELEVATION_NOTE in permissions:
            raise ValueError(f'{name}: inherit-admin plugin must not carry elevation-blocked note')
        elif is_script and not supports_execution:
            if MAIN_SESSION_ONLY_NOTE not in permissions:
                raise ValueError(f'{name}: main-session-only permission note missing')
        elif not is_script:
            if NON_SCRIPT_NOTE not in permissions:
                raise ValueError(f'{name}: non-script permission note missing')
        elif not supports_execution:
            if INSTALL_ONLY_NOTE not in permissions:
                raise ValueError(f'{name}: install-only permission note missing')
        dependencies = _validate_dependencies(plugin.get('dependencies'), sdk, is_script)
        if plugin.get('dependencies') != dependencies:
            raise ValueError(f'{name}: dependencies are not normalized and locked')
        editor = plugin.get('editor')
        if not _manifest_editor_ok(editor, is_script):
            raise ValueError(f'{name}: invalid editor metadata')
    if seen_sources != set(pinned):
        raise ValueError('Manifest does not contain every pinned official plugin')
    manifest_admins = {
        name for name, plugin in plugins.items()
        if plugin.get('execution_privilege') == 'inherit-admin'
    }
    if manifest_admins != set(policy['plugins']):
        raise ValueError('Manifest admin identities do not match the fixed admin policy')

    service_refs = {}
    services = manifest.get('services', {})
    if services is None:
        services = {}
    if isinstance(services, dict):
        entries = list(services.items())
    elif isinstance(services, list):
        entries = []
        for item in services:
            if not isinstance(item, dict):
                raise ValueError('Invalid root services entry')
            alias = item.get('name') or item.get('plugin_package') or item.get('package')
            entries.append((alias, item))
    else:
        raise ValueError('Root services must be an object or array')
    for alias, entry in entries:
        if not isinstance(alias, str) or not alias or not isinstance(entry, dict):
            raise ValueError('Invalid root services entry')
        package = entry.get('plugin_package') or entry.get('package')
        digest = entry.get('plugin_hash') or entry.get('hash') or entry.get('sha256')
        if package not in plugins or not isinstance(digest, str) or plugins[package]['sha256'] != digest:
            raise ValueError(f'Root service {alias!r} does not match a trusted plugin hash')
        if plugins[package].get('execution_privilege') == 'inherit-admin' or \
                plugins[package]['requires_elevation']:
            raise ValueError(f'Root service {alias!r} cannot use an admin or elevated plugin')
        service_refs[alias] = (package, digest)
        if package not in service_refs:
            service_refs[package] = (package, digest)
    for name, plugin in plugins.items():
        items = plugin.get('service_plugins', [])
        if items is None:
            items = []
        if not isinstance(items, list) or len(items) > 64:
            raise ValueError(f'{name}: invalid service_plugins')
        if items and plugin.get('execution_privilege') == 'inherit-admin':
            raise ValueError(f'{name}: inherit-admin plugin cannot load service plugins')
        names = set()
        for item in items:
            if not isinstance(item, dict) or set(item) != {
                    'name', 'module', 'phase', 'config', 'plugin_package', 'plugin_hash'}:
                raise ValueError(f'{name}: service_plugins entry must contain exactly six fields')
            service_name = item['name']
            if not isinstance(service_name, str) or not service_name.strip() or service_name in names:
                raise ValueError(f'{name}: duplicate or invalid service name')
            names.add(service_name)
            if not isinstance(item['module'], str) or not SERVICE_MODULE.fullmatch(item['module']):
                raise ValueError(f'{name}: invalid service module')
            if item['phase'] not in ('before', 'after'):
                raise ValueError(f'{name}: invalid service phase')
            if item['config'] is not None and not isinstance(item['config'], dict):
                raise ValueError(f'{name}: invalid service config')
            if item['config'] is not None:
                config_bytes = json.dumps(
                    item['config'], ensure_ascii=False, separators=(',', ':')).encode('utf8')
                if len(config_bytes) > 512 * 1024:
                    raise ValueError(f'{name}: service config too large')
            dependency = item['plugin_package']
            dependency_hash = item['plugin_hash']
            if dependency not in plugins or dependency == name:
                raise ValueError(f'{name}: invalid service dependency {dependency!r}')
            target = plugins[dependency]
            if dependency_hash != target['sha256']:
                raise ValueError(f'{name}: service dependency hash mismatch')
            if target['requires_elevation'] or target.get('execution_privilege') == 'inherit-admin':
                raise ValueError(f'{name}: service dependency requires admin inheritance or elevation')
            module_root = item['module'].split(':', 1)[0]
            if module_root != target['module'] and not module_root.startswith(target['module'] + '.'):
                raise ValueError(f'{name}: service module does not belong to dependency')
            ref = service_refs.get(dependency) or service_refs.get(service_name) or service_refs.get(target['plugin_id'])
            if ref != (dependency, dependency_hash):
                raise ValueError(f'{name}: service dependency missing from root services table')

    if assets_dir is not None:
        assets = Path(assets_dir)
        _verify_archive(assets / 'mas-runtime.zip', runtime_sha, runtime_bytes, ['python.exe'])
        if _tree_sha256_zip(assets / 'mas-runtime.zip') != runtime_tree:
            raise ValueError('Runtime tree_sha256 does not match archive contents')
        for name, plugin in plugins.items():
            _verify_archive(
                assets / f'{name}.zip', plugin['sha256'], plugin['bytes'],
                ['pyproject.toml', plugin['entry']])
            if _tree_sha256_zip(assets / f'{name}.zip') != plugin['tree_sha256']:
                raise ValueError(f'{name}: tree_sha256 does not match archive contents')
            with zipfile.ZipFile(assets / f'{name}.zip') as archive:
                root_names = [info.filename for info in archive.infolist()]
                if not any(name_.split('/')[-1].upper().startswith('LICENSE') and '/' not in name_.rstrip('/')
                           for name_ in root_names):
                    raise ValueError(f'{name}: archive missing root license file')
    return len(plugins)


def verify_manifest_file(manifest_path, assets_dir=None, expected_tag=None, policy=None):
    path = Path(manifest_path)
    manifest = json.loads(path.read_text('utf8'))
    count = verify_manifest(manifest, assets_dir, expected_tag, policy)
    print(f'Verified {count} plugins in {path}')


def retag_verified_assets(assets, old_tag, new_tag):
    """Consume a previously proven v2 payload; only the top-level tag is derived per run."""
    assets = Path(assets)
    path = assets / 'mas-components.json'
    data = _load_json_strict(path.read_text('utf8'), 'component manifest')
    if set(data) != {'schema', 'tag', 'sdk', 'runtime', 'services', 'plugins'} or data['tag'] != old_tag:
        raise ValueError('Unsupported source manifest shape or tag')
    if not isinstance(new_tag, str) or not TAG.fullmatch(new_tag):
        raise ValueError('Invalid destination tag')
    # Verify the actual legacy payload and current policy. Do not globally replace strings in JSON.
    verify_manifest(data, expected_tag=old_tag)
    expected = {'mas-components.json', 'mas-runtime.zip'} | {f'{name}.zip' for name in data['plugins']}
    if {f.name for f in assets.iterdir()} != expected:
        raise ValueError('Missing or extra component files')
    if old_tag in json.dumps({k: v for k, v in data.items() if k != 'tag'}, ensure_ascii=False):
        raise ValueError('Unsupported additional tag-dependent manifest field')
    data['tag'] = new_tag
    _atomic_write_text(path, json.dumps(data, ensure_ascii=False, indent=2))
    # Same consumer used by the cold build: checks each allowed source, ZIP content, hash,
    # bytes, tree, privilege policy, service references, and this run's exact tag.
    verify_manifest_file(path, assets, new_tag)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--tag', default='unpublished', help='component archive tag')
    parser.add_argument('--reuse-runtime-zip', help='reuse an existing mas-runtime.zip without repackaging')
    parser.add_argument('--reuse-runtime-manifest', help='manifest describing the reused runtime hash and bytes')
    parser.add_argument('--runtime-cache-key', action='store_true',
                        help='print the exact runtime cache key and exit')
    parser.add_argument('--runtime-cache-dir',
                        help='verified runtime cache directory for the regular build')
    parser.add_argument('--verify-manifest', help='verify an existing mas-components.json and its archives')
    parser.add_argument('--assets', default=str(OUT), help='asset directory for --verify-manifest')
    args = parser.parse_args(argv)
    if args.runtime_cache_key:
        if args.verify_manifest or args.reuse_runtime_zip or args.reuse_runtime_manifest or \
                args.runtime_cache_dir is not None:
            parser.error('--runtime-cache-key cannot be combined with build, reuse, or verification options')
        print(runtime_cache_identity()['cache_key'])
        return 0
    if args.runtime_cache_dir is not None and (args.reuse_runtime_zip or args.reuse_runtime_manifest):
        parser.error('--runtime-cache-dir cannot be combined with runtime reuse')
    if args.verify_manifest:
        expected = None if args.tag == 'unpublished' else args.tag
        verify_manifest_file(args.verify_manifest, args.assets, expected)
    else:
        build(args.tag, args.reuse_runtime_zip, args.reuse_runtime_manifest, args.runtime_cache_dir)
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
