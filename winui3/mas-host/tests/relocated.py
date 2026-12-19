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
sys.path.insert(0, sys.argv[1])
from app.execution_session.services import WorkerServices, install_worker_services
install_worker_services(WorkerServices(*(object() for _ in range(7))))
from app.plugin.base.script import ScriptAdapterPlugin
plugin = importlib.import_module(sys.argv[2]).PLUGIN
assert issubclass(plugin, ScriptAdapterPlugin)
print(plugin.script_type_key, plugin.decl.expander_class, flush=True)
'''
        subprocess.run([home / 'python.exe', '-I', '-B', '-c', code, home / name / 'src', entry['module']],
                       cwd=home, check=True, timeout=60)
