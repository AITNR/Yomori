"""Verify relocated production archives without importing the runner's Python packages."""
import json
from pathlib import Path
import subprocess
import tempfile
import zipfile

assets = Path(__file__).resolve().parents[3] / 'mas-assets'
manifest = json.loads((assets / 'mas-components.json').read_text('utf8'))
assert manifest['schema'] == 2, manifest
assert manifest['runtime']['entry'] == 'python.exe'
assert manifest['runtime']['license'] and manifest['runtime']['source'].startswith('https://')
assert set(manifest['plugins']) == {
    'auto-mas-bettergi-adapter', 'auto-mas-maa-adapter', 'auto-mas-okww-adapter',
}, manifest['plugins'].keys()
with tempfile.TemporaryDirectory(prefix='MAS 验证 ') as scratch:
    home = Path(scratch) / 'mas-runtime' / manifest['runtime']['sha256']
    with zipfile.ZipFile(assets / 'mas-runtime.zip') as archive:
        archive.extractall(home)
    assert any(path.is_file() and path.name.upper().startswith('LICENSE') for path in home.iterdir())
    for name, entry in manifest['plugins'].items():
        for field in ('version', 'module', 'script_type', 'sha256', 'bytes', 'license', 'source', 'permissions'):
            assert entry.get(field), (name, field)
        assert isinstance(entry['supports_execution'], bool)
        assert entry['source'].startswith('https://')
        root = Path(scratch) / name / entry['sha256']
        with zipfile.ZipFile(assets / (name + '.zip')) as archive:
            assert archive.testzip() is None
            archive.extractall(root)
        assert any(path.is_file() and path.name.upper().startswith('LICENSE') for path in root.iterdir()), name
        assert (root / 'src' / entry['module'] / '__init__.py').is_file(), name
        code = '''
import sys, importlib
from pathlib import Path
assert sys.flags.isolated and sys.flags.ignore_environment
root = Path(sys.executable).resolve().parent
outside = [p for p in sys.path if not Path(p).resolve().is_relative_to(root)]
assert not outside, (root, outside)
import asyncio, os
from app.execution_session.worker_entry import execute
from app.execution_session.errors import SessionUnsupported
from app.execution_session.rpc_bridge import Bridge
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
module = importlib.import_module(sys.argv[2]).PLUGIN
assert module.script_type_key == sys.argv[3], (module.script_type_key, sys.argv[3])
check = module.decl.execution_session_check
if sys.argv[4] == '1':
    assert callable(check), sys.argv[2]
else:
    assert check is None, sys.argv[2]
'''
        subprocess.run([home / 'python.exe', '-I', '-B', '-X', 'utf8', '-c', code,
                        str(root / 'src'), entry['module'], entry['script_type'],
                        '1' if entry['supports_execution'] else '0'],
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
