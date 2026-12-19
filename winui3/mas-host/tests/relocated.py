"""Verify relocated production archives without importing the runner's Python packages."""
from datetime import datetime, timedelta, timezone
import json
from pathlib import Path
import subprocess
import tempfile
import uuid
import zipfile

UTC4 = timezone(timedelta(hours=4))
CANARY = 'RELOCATED-CANARY-93ad'
INSTALL_ONLY_NOTE = '插件未声明本地用户执行会话支持（需同时声明 AutoProxy 模式与有效的 execution_session_check），仅可安装检查文件，不会加入执行队列。'
ELEVATION_NOTE = '插件运行时强制要求管理员权限或触发 UAC 提权，Yomori 仅以当前账户普通权限运行插件，无法满足该权限要求，因此仅可安装检查文件，不会加入执行队列。'
ALL_MODES = {'AutoProxy', 'ScriptConfig', 'ScriptView'}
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
manifest = json.loads((assets / 'mas-components.json').read_text('utf8'))
assert manifest['schema'] == 2, manifest
assert manifest['runtime']['entry'] == 'python.exe'
assert manifest['runtime']['license'] and manifest['runtime']['source'].startswith('https://')
sdk = manifest.get('sdk')
assert isinstance(sdk, str) and sdk.strip(), manifest.get('sdk')
assert set(manifest['plugins']) == set(EXPECTED_PLUGINS), manifest['plugins'].keys()
with tempfile.TemporaryDirectory(prefix='MAS 验证 ') as scratch:
    home = Path(scratch) / 'mas-runtime' / manifest['runtime']['sha256']
    with zipfile.ZipFile(assets / 'mas-runtime.zip') as archive:
        archive.extractall(home)
    assert any(path.is_file() and path.name.upper().startswith('LICENSE') for path in home.iterdir())
    for name, entry in manifest['plugins'].items():
        expected = EXPECTED_PLUGINS[name]
        for field in ('plugin_id', 'display_name', 'version', 'module', 'entry', 'script_type',
                      'sha256', 'bytes', 'license', 'source', 'repository', 'permissions', 'editor'):
            assert entry.get(field), (name, field)
        assert entry['module'] == expected['module'], (name, entry['module'])
        assert entry['script_type'] == expected['script_type'], (name, entry['script_type'])
        assert entry['entry'] == f"src/{expected['module']}/__init__.py", (name, entry['entry'])
        assert set(entry['supported_modes']) == expected['modes'], (name, entry['supported_modes'])
        assert entry['dependencies'] == [f'auto-mas-core=={sdk}'], (name, entry['dependencies'])
        assert isinstance(entry['declared_supports_execution'], bool)
        assert isinstance(entry['requires_elevation'], bool)
        assert isinstance(entry['supports_execution'], bool)
        assert entry['declared_supports_execution'] is expected['declared'], name
        assert entry['requires_elevation'] is expected['elevation'], name
        assert entry['supports_execution'] is expected['supports'], name
        assert entry['supports_execution'] == (
            entry['declared_supports_execution'] and not entry['requires_elevation']
        ), name
        permissions = entry['permissions']
        assert isinstance(permissions, list) and all(isinstance(item, str) and item for item in permissions), name
        if expected['elevation']:
            assert ELEVATION_NOTE in permissions, (name, permissions)
            assert INSTALL_ONLY_NOTE not in permissions, name
        elif not expected['supports']:
            assert INSTALL_ONLY_NOTE in permissions, (name, permissions)
            assert ELEVATION_NOTE not in permissions, name
        else:
            assert INSTALL_ONLY_NOTE not in permissions and ELEVATION_NOTE not in permissions, name
        assert entry['source'].startswith('https://') and entry['repository'].startswith('https://'), name
        root = Path(scratch) / name / entry['sha256']
        with zipfile.ZipFile(assets / (name + '.zip')) as archive:
            assert archive.testzip() is None
            archive.extractall(root)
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
assert project['dependencies'] == ['auto-mas-core==' + sys.argv[8]], project['dependencies']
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
loaded = importlib.import_module(sys.argv[2])
assert Path(loaded.__file__).resolve() == entry_path, (loaded.__file__, entry_path)
module = loaded.PLUGIN
assert module.script_type_key == sys.argv[3], (module.script_type_key, sys.argv[3])
check = module.decl.execution_session_check
declared = sys.argv[4] == '1'
elevation = sys.argv[9] == '1'
supports = sys.argv[10] == '1'
if declared:
    assert callable(check), sys.argv[2]
else:
    assert check is None, sys.argv[2]
assert declared and not elevation if supports else True
if elevation:
    assert declared and not supports, 'elevation plugin must stay install-only'
if not declared:
    assert not elevation and not supports, 'undeclared plugin must stay install-only'
print('Isolated plugin contract:', sys.argv[2], sys.argv[7], 'declared=', declared,
      'elevation=', elevation, 'supports=', supports, flush=True)
'''
        subprocess.run([home / 'python.exe', '-I', '-B', '-X', 'utf8', '-c', code,
                        str(root / 'src'), entry['module'], entry['script_type'],
                        '1' if entry['declared_supports_execution'] else '0',
                        str(root), str(module_entry), name, sdk,
                        '1' if entry['requires_elevation'] else '0',
                        '1' if entry['supports_execution'] else '0'],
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
