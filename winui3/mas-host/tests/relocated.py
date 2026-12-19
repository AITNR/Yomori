"""Verify relocated production archives without importing the runner's Python packages."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import zipfile

assets = Path(__file__).resolve().parents[3] / 'mas-assets'
manifest = json.loads((assets / 'mas-components.json').read_text('utf8'))
with tempfile.TemporaryDirectory(prefix='MAS 验证 ') as scratch:
    home = Path(scratch)
    with zipfile.ZipFile(assets / 'mas-runtime.zip') as archive:
        archive.extractall(home)
    for name, entry in manifest['plugins'].items():
        with zipfile.ZipFile(assets / (name + '.zip')) as archive:
            archive.extractall(home / name)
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
'''
        subprocess.run([home / 'python.exe', '-I', '-B', '-X', 'utf8', '-c', code, home / name / 'src', entry['module']],
                       cwd=home, check=True, timeout=60)
