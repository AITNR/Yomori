"""Verify relocated production archives without importing the runner's Python packages."""
from datetime import datetime, timedelta, timezone
import hashlib
import json
from pathlib import Path
from pathlib import PurePosixPath, PureWindowsPath
import re
import subprocess
import tempfile
import uuid
import zipfile

UTC4 = timezone(timedelta(hours=4))
CANARY = 'RELOCATED-CANARY-93ad'
INSTALL_ONLY_NOTE = '插件未声明本地用户执行会话支持（需同时声明 AutoProxy 模式与有效的 execution_session_check），仅可安装检查文件，不会加入执行队列。'
ELEVATION_NOTE = '插件运行时强制要求管理员权限或触发 UAC 提权，Yomori 仅以当前账户普通权限运行插件，无法满足该权限要求，因此仅可安装检查文件，不会加入执行队列。'
MAIN_SESSION_ONLY_NOTE = '插件声明有效但仅支持与主控同一用户的主会话，可加入主控本机任务队列，不能用于独立用户会话或跨机执行。'
NON_SCRIPT_NOTE = '该插件不是脚本适配插件，作为游戏、工具或服务依赖安装，不能直接加入任务队列。'
NOTE_TEXTS = (INSTALL_ONLY_NOTE, ELEVATION_NOTE, MAIN_SESSION_ONLY_NOTE, NON_SCRIPT_NOTE)
ALL_MODES = {'AutoProxy', 'ScriptConfig', 'ScriptView'}
PACKAGE_NAME = re.compile(r'^auto-mas-[a-z0-9][a-z0-9-]{0,80}$')
MODULE_NAME = re.compile(r'^[A-Za-z_][A-Za-z0-9_]{0,79}$')
SHA256 = re.compile(r'^[0-9a-f]{64}$')
SERVICE_SPEC = re.compile(
    r'^(?:[A-Za-z_][A-Za-z0-9_]{0,63}\.){0,7}'
    r'[A-Za-z_][A-Za-z0-9_]{0,63}:[A-Za-z_][A-Za-z0-9_]{0,63}$'
)
SERVICE_FIELDS = {'name', 'module', 'phase', 'config', 'plugin_package', 'plugin_hash'}
EXPECTED_PLUGINS = {
    'auto-mas-bettergi-adapter': {
        'module': 'bettergi_adapter', 'script_type': 'BetterGI', 'modes': ALL_MODES,
        'declared': True, 'elevation': False, 'supports': True,
    },
    'auto-mas-maa-adapter': {
        'module': 'maa_adapter', 'script_type': 'MAA', 'modes': ALL_MODES,
        'declared': False, 'elevation': False, 'supports': False,
    },
    'auto-mas-okww-adapter': {
        'module': 'okww_adapter', 'script_type': 'Okww', 'modes': ALL_MODES,
        'declared': True, 'elevation': False, 'supports': True,
    },
    'auto-mas-whimbox-adapter': {
        'module': 'whimbox_adapter', 'script_type': 'Whimbox', 'modes': {'AutoProxy', 'ScriptConfig'},
        'declared': True, 'elevation': True, 'supports': False,
    },
    'auto-mas-zzzod-adapter': {
        'module': 'zzzod_adapter', 'script_type': 'ZzzOd', 'modes': ALL_MODES,
        'declared': True, 'elevation': True, 'supports': False,
    },
    'auto-mas-oknte-adapter': {
        'module': 'auto_mas_oknte_adapter', 'script_type': 'OkNte', 'modes': ALL_MODES,
        'declared': True, 'elevation': False, 'supports': True,
    },
    'auto-mas-src-adapter': {
        'module': 'src_adapter', 'script_type': 'SRC', 'modes': ALL_MODES,
        'declared': False, 'elevation': False, 'supports': False,
    },
    'auto-mas-baah-adapter': {
        'module': 'baah_adapter', 'script_type': 'BAAH', 'modes': {'AutoProxy'},
        'declared': False, 'elevation': False, 'supports': False,
    },
}
assets = Path(__file__).resolve().parents[3] / 'mas-assets'


def verify_asset(path, entry, label):
    assert path.is_file(), (label, path)
    digest = hashlib.sha256()
    size = 0
    with path.open('rb') as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b''):
            digest.update(chunk)
            size += len(chunk)
    expected_hash = entry.get('sha256')
    expected_bytes = entry.get('bytes')
    assert isinstance(expected_hash, str) and SHA256.fullmatch(expected_hash), (
        label, 'sha256', expected_hash)
    assert type(expected_bytes) is int and expected_bytes > 0, (
        label, 'bytes', expected_bytes)
    assert size == expected_bytes, (label, 'bytes', size, expected_bytes)
    assert digest.hexdigest() == expected_hash, (label, 'sha256', digest.hexdigest(), expected_hash)


def safe_extract(archive, destination, label):
    destination = Path(destination).resolve()
    destination.mkdir(parents=True, exist_ok=True)
    seen = set()
    for info in archive.infolist():
        name = info.filename
        assert isinstance(name, str) and name and '\x00' not in name, (label, 'zip entries', name)
        assert '\\' not in name, (label, 'backslash entry', name)
        pure = PurePosixPath(name)
        windows = PureWindowsPath(name)
        assert not pure.is_absolute() and not windows.drive and not windows.root, (
            label, 'absolute entry', name)
        parts = pure.parts
        assert parts and all(
            part not in ('', '.', '..') and ':' not in part and not part.endswith((' ', '.'))
            for part in parts
        ), (label, 'unsafe entry', name)
        assert name not in seen, (label, 'duplicate entry', name)
        seen.add(name)
        assert info.flag_bits & 0x1 == 0, (label, 'encrypted entry', name)
        mode = (info.external_attr >> 16) & 0o170000
        assert mode != 0o120000, (label, 'symlink entry', name)
        target = (destination.joinpath(*parts)).resolve()
        assert target.is_relative_to(destination), (label, 'escaping entry', name)
        if info.is_dir():
            assert not target.exists() or target.is_dir(), (label, 'entry type conflict', name)
            target.mkdir(parents=True, exist_ok=True)
            continue
        assert not target.exists(), (label, 'duplicate target', name)
        target.parent.mkdir(parents=True, exist_ok=True)
        with archive.open(info) as source, target.open('xb') as output:
            while True:
                chunk = source.read(1024 * 1024)
                if not chunk:
                    break
                output.write(chunk)
    return destination


def read_root_services(manifest):
    raw = manifest.get('services')
    if raw is None:
        return {}
    if isinstance(raw, dict):
        entries = list(raw.items())
    elif isinstance(raw, list):
        entries = []
        for item in raw:
            assert isinstance(item, dict), ('root services item', item)
            alias = item.get('name') or item.get('plugin_package') or item.get('package')
            entries.append((alias, item))
    else:
        raise AssertionError(('root services type', type(raw).__name__))
    refs = {}
    for alias, item in entries:
        assert isinstance(alias, str) and alias and isinstance(item, dict), (
            'root services entry', alias, item)
        package = item.get('plugin_package') or item.get('package')
        digest = item.get('plugin_hash') or item.get('hash') or item.get('sha256')
        assert package in manifest['plugins'] and isinstance(digest, str), (
            'root services package', alias, package, digest)
        assert digest == manifest['plugins'][package]['sha256'], (
            'root services hash', alias, digest, manifest['plugins'][package]['sha256'])
        refs[alias] = (package, digest)
        refs[package] = (package, digest)
    return refs


def validate_service_plugins(owner, plugin, manifest, service_refs):
    raw = plugin.get('service_plugins')
    if raw is None:
        return
    assert isinstance(raw, list) and len(raw) <= 64, (owner, 'service_plugins', raw)
    names = set()
    for index, item in enumerate(raw):
        label = (owner, 'service_plugins', index)
        assert isinstance(item, dict), (label, item)
        assert set(item) == SERVICE_FIELDS, (label, set(item))
        name = item.get('name')
        assert isinstance(name, str) and name.strip() and len(name) <= 128 and \
            all(ord(character) >= 32 and ord(character) != 127 for character in name), (
                label, 'name', name)
        assert name not in names, (label, 'duplicate name', name)
        names.add(name)
        spec = item.get('module')
        assert isinstance(spec, str) and SERVICE_SPEC.fullmatch(spec), (label, 'module', spec)
        module_root = spec.partition(':')[0]
        phase = item['phase']
        assert phase in ('before', 'after'), (label, 'phase', phase)
        config = item.get('config')
        if config is not None:
            assert isinstance(config, dict), (label, 'config', type(config).__name__)
            encoded = json.dumps(config, ensure_ascii=False, separators=(',', ':')).encode('utf8')
            assert len(encoded) <= 512 * 1024, (label, 'config bytes', len(encoded))
        package = item.get('plugin_package')
        digest = item.get('plugin_hash')
        assert isinstance(package, str) and PACKAGE_NAME.fullmatch(package), (
            label, 'plugin_package', package)
        assert isinstance(digest, str) and SHA256.fullmatch(digest), (
            label, 'plugin_hash', digest)
        assert package in manifest['plugins'], (label, 'unknown package', package)
        assert package != owner, (label, 'self dependency', package)
        target = manifest['plugins'][package]
        assert digest == target['sha256'], (label, 'hash mismatch', digest, target['sha256'])
        assert target.get('requires_elevation') is not True, (label, 'elevated dependency', package)
        target_module = target['module']
        assert module_root == target_module or module_root.startswith(target_module + '.'), (
            label, 'module ownership', module_root, target_module)
        reference = (
            service_refs.get(package)
            or service_refs.get(name)
            or service_refs.get(target.get('plugin_id'))
        )
        assert reference == (package, digest), (
            label, 'root services reference', reference, (package, digest))


def validate_plugin_entry(name, entry, expected=None):
    assert isinstance(name, str) and PACKAGE_NAME.fullmatch(name), ('package', name)
    assert isinstance(entry, dict), (name, 'entry', type(entry).__name__)
    for field in ('plugin_id', 'display_name', 'version', 'module', 'entry',
                  'sha256', 'bytes', 'license', 'source', 'repository',
                  'permissions', 'dependencies'):
        assert field in entry and entry[field] is not None, (name, field)
    script_type = entry.get('script_type') or ''
    assert isinstance(script_type, str), (name, 'script_type', script_type)
    if expected is not None:
        for field in ('plugin_id', 'display_name', 'version', 'module', 'entry',
                      'script_type', 'sha256', 'bytes', 'license', 'source',
                      'repository', 'permissions', 'editor'):
            assert entry.get(field), (name, field)
    for field in ('plugin_id', 'display_name', 'version', 'module', 'entry',
                  'license', 'source', 'repository'):
        assert isinstance(entry[field], str) and entry[field].strip(), (name, field, entry[field])
    assert MODULE_NAME.fullmatch(entry['module']), (name, 'module', entry['module'])
    assert entry['entry'] == f"src/{entry['module']}/__init__.py", (name, entry['entry'])
    assert isinstance(entry['sha256'], str) and SHA256.fullmatch(entry['sha256']), (
        name, 'sha256', entry['sha256'])
    assert type(entry['bytes']) is int and entry['bytes'] > 0, (name, 'bytes', entry['bytes'])
    modes = entry.get('supported_modes', [])
    assert isinstance(modes, list) and all(isinstance(item, str) for item in modes), (
        name, 'supported_modes', modes)
    assert len(set(modes)) == len(modes) and set(modes) <= ALL_MODES, (
        name, 'supported_modes', modes)
    if script_type:
        assert modes, (name, 'supported_modes empty for script')
    for field in ('declared_supports_execution', 'requires_elevation', 'supports_execution'):
        assert type(entry.get(field)) is bool, (name, field, entry.get(field))
    assert type(entry.get('supports_main_execution')) is bool, (
        name, 'supports_main_execution', entry.get('supports_main_execution'))
    assert entry['supports_execution'] == (
        entry['declared_supports_execution'] and not entry['requires_elevation']
    ), name
    assert entry['supports_main_execution'] == (
        bool(script_type) and not entry['requires_elevation']
    ), (name, 'supports_main_execution', entry['supports_main_execution'])
    if entry['supports_execution']:
        assert 'AutoProxy' in modes, (name, 'supports_execution without AutoProxy', modes)
    if not script_type and entry['supports_execution']:
        raise AssertionError((name, 'service package cannot support script execution'))
    permissions = entry['permissions']
    assert isinstance(permissions, list) and permissions and all(
        isinstance(item, str) and item.strip() for item in permissions
    ), (name, 'permissions', permissions)
    dependencies = entry['dependencies']
    assert isinstance(dependencies, list) and all(
        isinstance(item, str) and item.strip() for item in dependencies
    ), (name, 'dependencies', dependencies)
    if script_type:
        assert isinstance(entry.get('editor'), dict), (name, 'editor', entry.get('editor'))
    assert entry['source'].startswith('https://') and entry['repository'].startswith('https://'), name
    if expected is not None:
        assert entry['module'] == expected['module'], (name, entry['module'])
        assert entry['script_type'] == expected['script_type'], (name, entry['script_type'])
        assert entry['entry'] == f"src/{expected['module']}/__init__.py", (name, entry['entry'])
        assert set(entry['supported_modes']) == expected['modes'], (name, entry['supported_modes'])
        assert entry['dependencies'] == [f'auto-mas-core=={sdk}'], (name, entry['dependencies'])
        assert entry['declared_supports_execution'] is expected['declared'], name
        assert entry['requires_elevation'] is expected['elevation'], name
        assert entry['supports_execution'] is expected['supports'], name
        if expected['elevation']:
            assert ELEVATION_NOTE in permissions, (name, permissions)
            assert MAIN_SESSION_ONLY_NOTE not in permissions and NON_SCRIPT_NOTE not in permissions, name
        elif not expected['supports']:
            assert MAIN_SESSION_ONLY_NOTE in permissions, (name, permissions)
            assert ELEVATION_NOTE not in permissions and NON_SCRIPT_NOTE not in permissions, name
        else:
            assert MAIN_SESSION_ONLY_NOTE not in permissions and ELEVATION_NOTE not in permissions, name
            assert NON_SCRIPT_NOTE not in permissions, name
    if expected is not None:
        assert entry['supports_main_execution'] is (not expected['elevation']), name
    for note in NOTE_TEXTS:
        if expected is not None and note == INSTALL_ONLY_NOTE:
            assert note not in permissions, (name, note, permissions)
    if expected is None:
        if entry['requires_elevation']:
            expected_note = ELEVATION_NOTE
        elif script_type and not entry['supports_execution']:
            expected_note = MAIN_SESSION_ONLY_NOTE
        elif not script_type:
            expected_note = NON_SCRIPT_NOTE
        else:
            expected_note = None
        if expected_note is not None:
            assert expected_note in permissions, (name, permissions)
        for note in NOTE_TEXTS:
            if note != expected_note:
                assert note not in permissions, (name, note, permissions)


manifest = json.loads((assets / 'mas-components.json').read_text('utf8'))
assert manifest['schema'] == 2, manifest
assert manifest['runtime']['entry'] == 'python.exe'
assert manifest['runtime']['license'] and manifest['runtime']['source'].startswith('https://')
sdk = manifest.get('sdk')
assert isinstance(sdk, str) and sdk.strip(), manifest.get('sdk')
assert isinstance(manifest.get('plugins'), dict) and set(EXPECTED_PLUGINS) <= set(manifest['plugins']), (
    manifest.get('plugins'))
service_refs = read_root_services(manifest)
for plugin_name, plugin_entry in manifest['plugins'].items():
    validate_plugin_entry(
        plugin_name, plugin_entry, EXPECTED_PLUGINS.get(plugin_name))
for plugin_name, plugin_entry in manifest['plugins'].items():
    validate_service_plugins(
        plugin_name, plugin_entry, manifest, service_refs)
with tempfile.TemporaryDirectory(prefix='MAS 验证 ') as scratch:
    home = Path(scratch) / 'mas-runtime' / manifest['runtime']['sha256']
    runtime_archive = assets / 'mas-runtime.zip'
    verify_asset(runtime_archive, manifest['runtime'], 'mas-runtime')
    with zipfile.ZipFile(runtime_archive) as archive:
        assert archive.testzip() is None, 'mas-runtime'
        safe_extract(archive, home, 'mas-runtime')
    assert any(path.is_file() and path.name.upper().startswith('LICENSE') for path in home.iterdir())
    for name, entry in manifest['plugins'].items():
        root = Path(scratch) / name / entry['sha256']
        plugin_archive = assets / (name + '.zip')
        verify_asset(plugin_archive, entry, name)
        with zipfile.ZipFile(plugin_archive) as archive:
            assert archive.testzip() is None, name
            safe_extract(archive, root, name)
        assert any(path.is_file() and path.name.upper().startswith('LICENSE') for path in root.iterdir()), name
        module_entry = root / entry['entry']
        assert module_entry.is_file(), (name, entry['entry'])
        assert module_entry.resolve().is_relative_to(root.resolve()), (name, entry['entry'])
        assert (root / 'pyproject.toml').is_file(), name
        code = r'''
import sys, importlib, tomllib
from pathlib import Path
assert sys.flags.isolated and sys.flags.ignore_environment
root = Path(sys.executable).resolve().parent
outside = [p for p in sys.path if not Path(p).resolve().is_relative_to(root)]
assert not outside, (root, outside)
import asyncio, os
from app.execution_session.worker_entry import execute
from app.execution_session.errors import SessionUnsupported
from app.execution_session.rpc_bridge import Bridge
package_root = Path(sys.argv[1]).resolve()
plugin_root = Path(sys.argv[5]).resolve()
entry_path = Path(sys.argv[6]).resolve()
assert entry_path.is_file() and entry_path.is_relative_to(plugin_root), entry_path
project = tomllib.loads((plugin_root / 'pyproject.toml').read_text('utf8'))['project']
assert project['name'] == sys.argv[7], project['name']
is_script = sys.argv[11] == '1'
supports_main = sys.argv[12]
dependencies = project.get('dependencies') or []
assert isinstance(dependencies, list) and all(isinstance(item, str) and item for item in dependencies), dependencies
core_dependencies = [item for item in dependencies if item.startswith('auto-mas-core')]
assert all(item == 'auto-mas-core==' + sys.argv[8] for item in core_dependencies), dependencies
if is_script:
    assert 'auto-mas-core==' + sys.argv[8] in dependencies, dependencies
    request = dict(paths=dict(source_root=str(root), work_path=str(root), data_path=str(root / 'data'), cwd=str(root)),
                   import_roots=[sys.argv[1], *sys.path], global_statistics=False, module=sys.argv[2],
                   tree={'info': {'script_type': 'InvalidType'}})
    try:
        asyncio.run(execute(request, Bridge(None, None)))
    except SessionUnsupported as exc:
        assert str(exc) == '插件类型与托管不符', str(exc)
        print('Isolated Worker imported:', sys.argv[2], flush=True)
    else:
        raise AssertionError('Worker accepted mismatched task')
if str(package_root) not in sys.path:
    sys.path.insert(0, str(package_root))
loaded = importlib.import_module(sys.argv[2])
assert Path(loaded.__file__).resolve() == entry_path, (loaded.__file__, entry_path)
declared = sys.argv[4] == '1'
elevation = sys.argv[9] == '1'
supports = sys.argv[10] == '1'
if not is_script:
    assert not elevation, 'service package must not require elevation'
    assert not supports, 'service package must not claim script execution'
    assert supports_main != '1', 'service package must not claim main execution'
    plugin = getattr(loaded, 'PLUGIN', None)
    if plugin is not None:
        owner = sys.modules.get(getattr(plugin, '__module__', None))
        owner_file = Path(getattr(owner, '__file__', '')).resolve()
        assert owner_file.is_relative_to(plugin_root), (owner_file, plugin_root)
    print('Isolated service package:', sys.argv[2], sys.argv[7], flush=True)
else:
    module = loaded.PLUGIN
    assert module.script_type_key == sys.argv[3], (module.script_type_key, sys.argv[3])
    check = module.decl.execution_session_check
    if declared:
        assert callable(check), sys.argv[2]
    else:
        assert check is None, sys.argv[2]
    assert declared and not elevation if supports else True
    if elevation:
        assert declared and not supports, 'elevation plugin must stay install-only'
    if not declared:
        assert not elevation and not supports, 'undeclared plugin must stay install-only'
    if supports_main == '1':
        assert not elevation, 'elevation plugin cannot support main execution'
    print('Isolated plugin contract:', sys.argv[2], sys.argv[7], 'declared=', declared,
          'elevation=', elevation, 'supports=', supports, 'main=', supports_main, flush=True)
'''
        subprocess.run([home / 'python.exe', '-I', '-B', '-X', 'utf8', '-c', code,
                        str(root / 'src'), entry['module'], entry.get('script_type') or '',
                        '1' if entry['declared_supports_execution'] else '0',
                        str(root), str(module_entry), name, sdk,
                        '1' if entry['requires_elevation'] else '0',
                        '1' if entry['supports_execution'] else '0',
                        '1' if entry.get('script_type') else '0',
                        '1' if entry.get('supports_main_execution') is True
                        else '0' if entry.get('supports_main_execution') is False else '?'],
                       cwd=home, check=True, timeout=60)
    # Failure boundaries in the shipped isolated worker: component validation and frame handling.
    code = r'''
import asyncio, json, sys, tempfile
from pathlib import Path
assert sys.flags.isolated and sys.flags.ignore_environment
import yomori_worker as worker

def raw_frame(body):
    return len(body).to_bytes(4, 'big') + body

def frame(value):
    return raw_frame(json.dumps(value, separators=(',', ':')).encode())

def expect(kinds, label, action):
    try:
        action()
    except kinds:
        return
    except Exception as error:
        raise AssertionError((label, type(error).__name__, str(error)))
    raise AssertionError(label)

async def expect_async(kinds, label, awaitable):
    try:
        await awaitable
    except kinds:
        return
    except Exception as error:
        raise AssertionError((label, type(error).__name__, str(error)))
    raise AssertionError(label)

old_home = worker.HOME
with tempfile.TemporaryDirectory() as scratch:
    root = Path(scratch)
    digest = 'a' * 64
    home = root / 'mas-runtime' / digest
    package = root / 'auto-mas-probe-adapter' / digest
    module_dir = package / 'src' / 'probe_adapter'
    module_dir.mkdir(parents=True)
    home.mkdir(parents=True)
    init = module_dir / '__init__.py'
    init.write_text('', 'utf8')
    worker.HOME = home
    request = {'module': 'probe_adapter', 'plugin_hash': digest, 'plugin_package': 'auto-mas-probe-adapter'}
    try:
        assert worker._verify_component(dict(request), {'--mas-runtime': digest})[0] == 'probe_adapter'
        for bad, options in (
            ({'module': '../probe_adapter', 'plugin_hash': digest}, {}),
            ({'module': 'probe_adapter', 'plugin_hash': 'x'}, {}),
            ({'module': 'probe_adapter', 'plugin_hash': digest.upper()}, {}),
            ({'module': 'probe_adapter', 'plugin_hash': digest, 'plugin_package': 'Bad Package!'}, {}),
            (dict(request), {'--mas-module': 'other_adapter'}),
            (dict(request), {'--mas-hash': 'b' * 64}),
            (dict(request), {'--mas-runtime': 'b' * 64}),
            (dict(request), {'--mas-runtime': 'bad'}),
        ):
            expect((ValueError, FileNotFoundError), ('component', bad, options),
                   lambda bad=bad, options=options: worker._verify_component(dict(bad), options))
        marker = package / '.ready'
        marker.write_text('b' * 64, 'utf8')
        expect(ValueError, 'plugin marker', lambda: worker._verify_component(dict(request), {}))
        marker.write_text(digest, 'utf8')
        runtime_marker = home / '.ready'
        runtime_marker.write_text('b' * 64, 'utf8')
        expect(ValueError, 'runtime marker', lambda: worker._verify_component(dict(request), {}))
        runtime_marker.write_text(digest, 'utf8')
        init.unlink()
        expect(FileNotFoundError, 'missing module', lambda: worker._verify_component(dict(request), {}))
        init.write_text('', 'utf8')
    finally:
        worker.HOME = old_home

class Wire:
    def __init__(self, incoming=b'', chunk=0, write_mode='ok'):
        self.incoming = bytearray(incoming)
        self.outgoing = []
        self.chunk = chunk
        self.write_mode = write_mode
    def read(self, count):
        chunk = bytes(self.incoming[:count])
        del self.incoming[:count]
        return chunk
    def write(self, data):
        if self.write_mode == 'zero':
            return 0
        if self.write_mode == 'error':
            raise OSError('closed')
        size = min(self.chunk, len(data)) if self.chunk else len(data)
        part = bytes(data[:size])
        self.outgoing.append(part)
        return len(part)
    def flush(self): pass
    def close(self): pass

async def protocol_checks():
    with tempfile.TemporaryDirectory() as folder:
        work = Path(folder)
        for label, incoming in (
            ('zero size', (0).to_bytes(4, 'big')),
            ('oversized', (worker._MAX_FRAME + 1).to_bytes(4, 'big')),
            ('truncated header', b'\x00\x00'),
            ('truncated body', (10).to_bytes(4, 'big') + b'abc'),
        ):
            channel = worker.Channel(Wire(incoming), work)
            await expect_async(ValueError if label in ('zero size', 'oversized') else EOFError,
                               label, channel.readexactly(1))
            channel.close()
        wire = Wire(chunk=2)
        channel = worker.Channel(wire, work)
        payload = frame({'type': 'ready', 'version': 1, 'token': 't'})
        channel.write(payload)
        assert b''.join(wire.outgoing) == payload and all(len(p) <= 2 for p in wire.outgoing)
        channel.close()
        for mode in ('zero', 'error'):
            channel = worker.Channel(Wire(write_mode=mode), work)
            await expect_async(EOFError, mode,
                asyncio.to_thread(channel.write, frame({'type': 'ready', 'version': 1, 'token': 't'})))
            channel.close()
        for data in (b'abc', raw_frame(b'bad'), raw_frame(b'[1]'),
                     raw_frame(json.dumps({'type': 4}).encode()),
                     b'\x00' * (4 + worker._MAX_FRAME + 1)):
            channel = worker.Channel(Wire(), work)
            expect(ValueError, 'output frame', lambda data=data: channel.write(data))
            channel.close()
        channel = worker.Channel(Wire(), work)
        terminal = frame({'type': 'terminal', 'code': 'ok', 'message': ''})
        channel.write(terminal)
        expect(ValueError, 'duplicate terminal', lambda: channel.write(terminal))
        channel.close()
        for label, body, settles in (
            ('malformed settlement', b'{bad', False),
            ('non-object settlement', b'[1]', True),
            ('non-bool settlement', json.dumps({'type': 'settled', 'ok': 'yes'}).encode(), True),
        ):
            wire = Wire(raw_frame(body))
            channel = worker.Channel(wire, work)
            channel.write(terminal)
            await expect_async(ValueError, label, channel.readexactly(1))
            assert channel.settled.is_set() is settles and channel.result == 1, (label, channel.settled.is_set())
            channel.close()
        channel = worker.Channel(Wire(), work)
        channel.write(terminal)
        await expect_async(EOFError, 'eof settlement', channel.readexactly(1))
        channel.close()

asyncio.run(protocol_checks())
print('Isolated worker failure boundaries passed', flush=True)
'''
    subprocess.run([home / 'python.exe', '-I', '-B', '-X', 'utf8', '-c', code],
                   cwd=home, check=True, timeout=60)
    # Drive the shipped entry and a real BetterGI task through preparation. No game is installed.
    code = r'''
import asyncio, json, sys, tempfile, uuid
from pathlib import Path
from yomori_worker import run
from app.execution_session.protocol import encode
mode = sys.argv[2]

uid = lambda: str(uuid.uuid4())
class Wire:
    def __init__(self):
        self.data = bytearray()
        self.sent = []
        self.queue = __import__('queue').Queue()
    def read(self, count):
        if not self.data:
            self.data.extend(self.queue.get(timeout=35))
        chunk = self.data[:count]
        del self.data[:count]
        return chunk
    def write(self, data):
        frame = json.loads(data[4:])
        self.sent.append(frame)
        if frame['type'] == 'terminal':
            self.queue.put(encode(dict(type='settled', ok=False)))
        elif frame['type'] == 'call':
            method = frame['method']
            value = None
            if method == 'try_user':
                value = dict(snapshot={'Data': {'LastProxyDate': '2000-01-01T00:00:00+04:00',
                    'ProxyTimes': 3, 'LastProxyStatus': '未知'}, 'info': {'remained_day': -1},
                    'OneDragon': {'BossClaimCounts': '{}'}}, plans={}, statistics=False)
            elif method == 'acquire_user_game':
                value = {'game': None}
            elif method == 'record_history':
                value = dict(frame['data']['record'], id=uid())
            elif method in ('statistics', 'notify', 'proxy_result'):
                value = dict(attempted=False, queued=False, succeeded=[], failed=[], succeeded_ids=[], failures=[])
            self.queue.put(encode(dict(type='reply', id=frame['id'], value=value)))
        return len(data)
    def flush(self): pass

wire = Wire()
users = {uid(): {'user_id': uid(), 'name': 'CI'}} if mode == 'AutoProxy' else {}
wire.queue.put(encode(dict(type='hello', version=1, token='test')))
wire.queue.put(encode(dict(type='run', module='bettergi_adapter', global_statistics=False,
    plugin_hash=sys.argv[1], config={}, plans={}, game=None,
    tree=dict(task=uid(), task_info=dict(mode=mode), script=uid(), queued=False,
        info=dict(script_type='BetterGI', script_id=uid(), execution_session=dict(kind='local_user',channel_id='one')), users=users))))
work = Path(tempfile.mkdtemp())
assert asyncio.run(run(wire, work)) != 0
assert wire.sent[0]['type'] == 'ready'
last = wire.sent[-1]
print('BetterGI preparation:', last)
if mode == 'ScriptView':
    assert last['type'] == 'terminal' and last['code'] == 'error' and 'BetterGI' in last['message'] and '路径' in last['message'], wire.sent
else:
    calls = [f for f in wire.sent if f['type'] == 'call']
    methods = [f['method'] for f in calls]
    print('BetterGI account lifecycle:', methods)
    assert methods.count('try_user') == methods.count('release_user') == 1, wire.sent
    patches = [f['data']['patch'].get('Data', {}) for f in calls if f['method'] == 'patch_user']
    assert any('LastProxyDate' in p for p in patches) and any(p.get('ProxyTimes') == 0 for p in patches), wire.sent
    assert last['type'] == 'terminal' and not any(f.get('uid') in users and f.get('status') == '完成' for f in wire.sent), wire.sent
'''
    for mode in ('ScriptView', 'AutoProxy'):
        subprocess.run([home / 'python.exe', '-I', '-B', '-X', 'utf8', '-c', code,
                        manifest['plugins']['auto-mas-bettergi-adapter']['sha256'], mode], cwd=home, check=True, timeout=75)

    # Real plugin contracts through extracted runtime + extracted plugin zips, each scenario in a fresh isolated process.
    base = Path(scratch) / '路径 验证'
    bgi_root = base / 'BetterGI test'
    bgi_root.mkdir(parents=True)
    (bgi_root / 'BetterGI.exe').write_text('', 'utf8')
    okww_root = base / 'OK-WW test'
    (okww_root / 'data' / 'apps' / 'ok-ww' / 'working' / 'configs').mkdir(parents=True)
    (okww_root / 'ok-ww.exe').write_text('', 'utf8')
    (okww_root / 'data' / 'apps' / 'ok-ww' / 'app.json').write_text(
        json.dumps({'current_version': '3.6.7'}), 'utf8')
    (okww_root / 'data' / 'apps' / 'ok-ww' / 'working' / 'configs' / 'config.json').write_text('{}', 'utf8')
    packages = {
        'bettergi_adapter': 'auto-mas-bettergi-adapter',
        'okww_adapter': 'auto-mas-okww-adapter',
        'maa_adapter': 'auto-mas-maa-adapter',
    }
    schema_roots = {
        'bettergi_adapter': {'group': 'Info', 'field': 'RootPath'},
        'okww_adapter': {'group': 'Info', 'field': 'RootPath'},
        'maa_adapter': {'group': 'info', 'field': 'path'},
    }
    required_user_fields = {
        'bettergi_adapter': [['Data', 'LastProxyDate', 'string'], ['Data', 'ProxyTimes', 'int'],
                             ['Data', 'LastProxyStatus', 'string']],
        'okww_adapter': [['Data', 'LastTaskName', 'string'], ['Data', 'LastTaskIndex', 'int'],
                         ['Data', 'LastProxyDate', 'string'], ['Data', 'ProxyTimes', 'int'],
                         ['Data', 'LastProxyStatus', 'string']],
        'maa_adapter': [['data', 'last_proxy_date', 'string'], ['data', 'proxy_times', 'int']],
    }
    today = datetime.now(UTC4).isoformat()
    old_date = '2000-01-01T00:00:00+04:00'

    def bgi_config(limit):
        return {
            'Info': {'Name': '验证', 'RootPath': str(bgi_root)},
            'Run': {'AccountSwitchMethod': 'BGI', 'ProxyTimesLimit': limit, 'HardTimeLimit': 120,
                    'RunTimeLimit': 10, 'RunTimesLimit': 3, 'UseAdmin': True,
                    'failure_replay_enabled': False},
            'Update': {'TakeoverEnabled': False, 'Channel': 'stable'},
        }

    def bgi_snapshot(proxy_times=0, last_date=None):
        return {
            'info': {'name': '验证账号', 'remained_day': -1, 'enabled': True, 'id': '',
                     'mode': 'independent', 'if_quick_config': True},
            'Data': {'LastProxyDate': last_date or old_date, 'ProxyTimes': proxy_times,
                     'LastProxyStatus': '未知'},
            'OneDragon': {'BossClaimCounts': '{}'},
            'custom_webhooks': [{'url': 'https://invalid.example/' + CANARY}],
        }

    def okww_config(limit):
        return {
            'Info': {'Name': '验证', 'RootPath': str(okww_root)},
            'Game': {'Enabled': False, 'AccountSwitchMethod': 'MAS', 'Path': None,
                     'ClientPath': None, 'IfAutoUpdate': False},
            'Run': {'ProxyTimesLimit': limit, 'HardTimeLimit': 120, 'RunTimeLimit': 60,
                    'RunTimesLimit': 3, 'failure_replay_enabled': False},
        }

    def okww_snapshot(proxy_times=0, last_date=None):
        return {
            'info': {'name': '验证账号', 'remained_day': -1, 'enabled': True,
                     'plan_mode': 'Fixed', 'mode': 'native', 'if_quick_config': False,
                     'id': '', 'server': '官服'},
            'Data': {'LastTaskName': '', 'LastTaskIndex': 0, 'LastProxyDate': last_date or old_date,
                     'ProxyTimes': proxy_times, 'LastProxyStatus': '未知'},
            'Task': {},
            'custom_webhooks': [{'url': 'https://invalid.example/' + CANARY}],
        }

    def build_case(scenario, module, script_type, root, config, snapshot, queued, stop_on_log):
        package = packages[module]
        entry = manifest['plugins'][package]
        assert entry['module'] == module, (scenario, entry)
        task_uid, script_uid, script_id, task_user_uid, account_uid = (str(uuid.uuid4()) for _ in range(5))
        request = {
            'type': 'run', 'module': module, 'plugin_hash': entry['sha256'],
            'plugin_package': package, 'global_statistics': False, 'config': config,
            'plans': {}, 'game': None, 'yomori_script_root': str(root),
            'tree': {
                'task': task_uid, 'task_info': {'mode': 'AutoProxy', 'name': 'CI 验证'},
                'script': script_uid, 'queued': queued,
                'info': {'script_type': script_type, 'script_id': script_id, 'name': 'CI 验证',
                         'execution_session': {'kind': 'local_user', 'channel_id': 'one'}},
                'users': {task_user_uid: {'user_id': account_uid, 'name': '验证账号'}},
            },
        }
        spec = {
            'scenario': scenario, 'module': module, 'plugin_package': package,
            'home': str(home), 'import_roots': [str(Path(scratch) / package / entry['sha256'] / 'src')],
            'work': str(Path(scratch) / 'work' / scenario), 'request': request,
            'task_user_uid': task_user_uid, 'script_uid': script_uid, 'snapshot': snapshot,
            'stop_on_log': stop_on_log,
            'schema_expectation': {
                'module': module,
                'script_type': entry['script_type'] if scenario == 'maa_mismatch' else script_type,
                'script_root': schema_roots[module],
                'plugin_hash': entry['sha256'],
                'used_slots': False,
                'required_user_fields': required_user_fields[module],
            },
        }
        return {'scenario': scenario, 'module': module, 'script_type': script_type,
                'task_uid': task_uid, 'task_user_uid': task_user_uid, 'script_uid': script_uid, 'spec': spec}

    cases = []
    for prefix, module, script_type, root, make_config, make_snapshot in (
        ('bgi', 'bettergi_adapter', 'BetterGI', bgi_root, bgi_config, bgi_snapshot),
        ('okww', 'okww_adapter', 'Okww', okww_root, okww_config, okww_snapshot),
    ):
        for kind, limit, queued, proxy_times, last_date, stop in (
            ('success', 0, False, 0, None, False),
            ('skip', 1, prefix == 'okww', 1, today, False),
            ('cancel', 0, False, 0, None, True),
            ('exception', 0, False, 0, None, False),
        ):
            scenario = prefix + '_' + kind
            cases.append(build_case(
                scenario, module, script_type, root, make_config(limit),
                make_snapshot(proxy_times, last_date), queued, stop))
    mismatch_root = base / 'MAA mismatch'
    mismatch_root.mkdir(parents=True)
    cases.append(build_case('maa_mismatch', 'maa_adapter', 'BetterGI', mismatch_root,
                            {}, {}, False, False))

    def verify(summary, case):
        scenario = case['scenario']
        task_uid, script_uid = case['task_user_uid'], case['script_uid']
        assert summary['host_errors'] == [], (scenario, summary['host_errors'])
        assert summary['active_locks'] == [], scenario
        assert summary['terminal_count'] == 1, (scenario, summary['terminal_count'])
        assert summary['frame_types'][:2] == ['ready', 'host_schema'], (scenario, summary['frame_types'])
        assert summary['frame_types'][-1] == 'terminal', (scenario, summary['frame_types'])
        assert not summary['script_patches'], scenario
        assert CANARY not in json.dumps(summary, ensure_ascii=False), scenario
        schema = summary['schema']
        assert schema['module'] == case['module'], (scenario, schema['module'])
        expected_type = 'MAA' if scenario == 'maa_mismatch' else case['script_type']
        assert schema['script_type'] == expected_type, (scenario, schema['script_type'])
        assert schema['script_root'] == schema_roots[case['module']], (scenario, schema['script_root'])
        terminal, final = summary['terminal'], summary['final_status']
        histories, proxy = summary['histories'], summary['proxy_results']
        notices, local = summary['notices'], summary['local_notices']
        if scenario == 'maa_mismatch':
            assert summary['result'] != 0 and terminal['code'] == 'error', terminal
            assert '插件类型与托管不符' in terminal['message'], terminal
            assert not summary['calls'] and not histories and not proxy, summary
            assert not summary['statuses'] and not notices and not local, summary
            return
        lock_events = [tuple(event) for event in summary['lock_events'] if event[0] != 'busy']
        assert lock_events == [('lease', task_uid), ('release', task_uid)], lock_events
        assert any(item['admitted'] is True for item in summary['account_admissions']), summary['account_admissions']
        fields = set()
        for item in summary['patches']:
            for group, content in item['patch'].items():
                for field in content:
                    fields.add((group, field))
        if scenario.startswith('bgi_'):
            if scenario == 'bgi_success':
                assert summary['result'] == 0 and terminal['code'] == 'ok', terminal
                assert final.get(task_uid) == '完成' and final.get(script_uid) == '完成', final
                assert len(histories) == 1 and histories[0]['status'] == 'success', histories
                assert 'BetterGI 自动代理完成' in histories[0]['logs'], histories
                assert fields == {('Data', 'LastProxyDate'), ('Data', 'ProxyTimes'), ('Data', 'LastProxyStatus')}, fields
                assert len(proxy) == 1 and '自动代理任务报告' in proxy[0]['title'], proxy
                assert not notices and not local, (notices, local)
            elif scenario == 'bgi_skip':
                assert summary['result'] == 0 and terminal['code'] == 'ok', terminal
                assert final.get(task_uid) == '跳过' and final.get(script_uid) == '完成', final
                assert not histories and not summary['patches'] and not local, summary
                assert len(proxy) == 1, proxy
                assert len(notices) == 1 and notices[0].get('level') == 'error', notices
                assert '今日代理次数已达上限' in str(notices[0].get('message', '')), notices
            elif scenario == 'bgi_cancel':
                assert summary['result'] != 0 and terminal['code'] == 'cancelled', terminal
                assert summary['stop_sent'] is True, scenario
                assert final.get(task_uid) == '已取消' and final.get(script_uid) == '已取消', final
                assert len(histories) == 1 and histories[0]['status'] == 'cancelled', histories
                assert histories[0]['message'] == '任务被用户手动中止', histories
                assert fields == {('Data', 'LastProxyDate'), ('Data', 'LastProxyStatus')}, fields
                assert len(proxy) == 1 and not local, (proxy, local)
            elif scenario == 'bgi_exception':
                assert summary['result'] == 0 and terminal['code'] == 'ok', terminal
                assert final.get(task_uid) == '异常' and final.get(script_uid) == '异常', final
                assert len(histories) == 1 and histories[0]['status'] == 'error', histories
                assert histories[0]['message'] == 'BetterGI 运行异常: 受控异常', histories
                assert fields == {('Data', 'LastProxyDate'), ('Data', 'LastProxyStatus')}, fields
                assert len(notices) == 1 and notices[0].get('level') == 'error', notices
                assert '受控异常' in str(notices[0].get('message', '')), notices
                assert len(local) == 1 and local[0]['title'] == 'BetterGI 运行异常', local
                assert len(proxy) == 1, proxy
        else:
            if scenario == 'okww_success':
                assert summary['result'] == 0 and terminal['code'] == 'ok', terminal
                assert final.get(task_uid) == '完成' and final.get(script_uid) == '完成', final
                assert len(histories) == 1 and histories[0]['status'] == 'success', histories
                assert 'OK-WW 自动代理完成' in histories[0]['logs'], histories
                assert fields == {('Data', 'LastTaskName'), ('Data', 'LastTaskIndex'),
                                  ('Data', 'ProxyTimes'), ('Data', 'LastProxyStatus')}, fields
                assert len(proxy) == 1 and '自动代理任务报告' in proxy[0]['title'], proxy
                assert not notices and not local, (notices, local)
            elif scenario == 'okww_skip':
                assert summary['result'] == 0 and terminal['code'] == 'ok', terminal
                assert final.get(task_uid) == '跳过' and final.get(script_uid) == '完成', final
                assert not histories and not summary['patches'] and not local, summary
                assert len(proxy) == 1, proxy
                assert len(notices) == 1 and notices[0].get('level') == 'warning', notices
                assert '今日代理次数已达上限' in str(notices[0].get('message', '')), notices
            elif scenario == 'okww_cancel':
                assert summary['result'] != 0 and terminal['code'] == 'cancelled', terminal
                assert summary['stop_sent'] is True, scenario
                assert final.get(task_uid) == '异常' and final.get(script_uid) == '已取消', final
                assert len(histories) == 1 and histories[0]['status'] == 'cancelled', histories
                assert histories[0]['message'] == '任务被用户手动中止', histories
                assert fields == {('Data', 'LastTaskName'), ('Data', 'LastTaskIndex'),
                                  ('Data', 'LastProxyStatus')}, fields
                assert len(proxy) == 1 and not local, (proxy, local)
            elif scenario == 'okww_exception':
                assert summary['result'] == 0 and terminal['code'] == 'ok', terminal
                assert final.get(task_uid) == '异常' and final.get(script_uid) == '异常', final
                assert len(histories) == 1 and histories[0]['status'] == 'error', histories
                assert histories[0]['message'] == 'OK-WW 运行异常: 受控异常', histories
                assert fields == {('Data', 'LastTaskName'), ('Data', 'LastTaskIndex'),
                                  ('Data', 'LastProxyStatus')}, fields
                assert len(notices) == 1 and notices[0].get('level') == 'error', notices
                assert '受控异常' in str(notices[0].get('message', '')), notices
                assert len(local) == 1 and local[0]['title'] == 'OK-WW 运行异常', local
                assert len(proxy) == 1, proxy
    wrapper = r'''
import sys
from pathlib import Path
assert sys.flags.isolated and sys.flags.ignore_environment
home = Path(sys.executable).resolve().parent
outside = [p for p in sys.path if not Path(p).resolve().is_relative_to(home)]
assert not outside, (home, outside)
compat, scenario, spec_path, result_path = sys.argv[1:5]
source = Path(compat).read_text('utf8')
sys.argv = [compat, '--worker-scenario', scenario, '--spec', spec_path, '--result', result_path]
scope = {'__name__': '__main__', '__file__': compat, '__package__': None}
exec(compile(source, compat, 'exec'), scope)
'''
    compat_script = str(Path(__file__).resolve().parent / 'compatibility_check.py')
    spec_dir = Path(scratch) / 'specs'
    spec_dir.mkdir(parents=True)
    for case in cases:
        scenario = case['scenario']
        spec_path = spec_dir / (scenario + '.json')
        result_path = spec_dir / (scenario + '.result.json')
        spec_path.write_text(json.dumps(case['spec'], ensure_ascii=False), 'utf8')
        subprocess.run([home / 'python.exe', '-I', '-B', '-X', 'utf8', '-c', wrapper,
                        compat_script, scenario, str(spec_path), str(result_path)],
                       cwd=home, check=True, timeout=120)
        summary = json.loads(result_path.read_text('utf8'))
        verify(summary, case)
        print('Relocated scenario passed:', scenario, flush=True)
