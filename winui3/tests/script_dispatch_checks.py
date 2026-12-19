"""Windows-only, no build. Exercise the embedded worker without launching any game."""
import http.server
import json
import os
from pathlib import Path
import queue
import time
import hashlib
import uuid
import socket
import subprocess
import sys
import tempfile
import threading
import urllib.request
import unittest


ROOT = Path(__file__).resolve().parents[1]
CODE = (ROOT / 'tools/ScriptDispatch.ps1').read_text(encoding='utf8')
HOST = (ROOT / 'src/Yomori.App/Services/ScriptDispatch.cs').read_text(encoding='utf8')
BOOT = next(line.split('"')[1] for line in HOST.splitlines() if 'const string Bootstrap' in line)
PS = Path(os.environ['SystemRoot']) / 'System32/WindowsPowerShell/v1.0/powershell.exe'


def invoke(request, operation='probe', attempt=''):
    packet = json.dumps(dict(request=request, operation=operation, code=CODE, attempt=attempt)).encode()
    proc = subprocess.run([str(PS), '-NoProfile', '-NonInteractive', '-Command', BOOT], input=packet,
                          capture_output=True, timeout=24, check=True)
    return json.loads(proc.stdout.decode('utf-8-sig'))


class Fixture(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def answer(self, value):
        data = json.dumps(value).encode()
        self.send_response(200)
        self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        if self.path.startswith('/sse'):
            self.send_response(200)
            self.send_header('Content-Type', 'text/event-stream')
            self.end_headers()
            self.wfile.write(b'event: endpoint\ndata: /mcp/messages?session_id=abcdef\n\n')
            self.wfile.flush()
            while True:
                item = self.server.events.get(timeout=20)
                if item is None:
                    return
                self.wfile.write(b'event: message\ndata: ' + json.dumps(item).encode() + b'\n\n')
                self.wfile.flush()
        else:
            assert self.path == '/api/instances'
            self.answer([dict(name='demo', state=self.server.states.pop(0))])

    def do_POST(self):
        data = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        if self.path.startswith('/api/'):
            self.server.writes.append(self.path)
            return self.answer({'status': 'success'})
        method = data['method']
        if method == 'initialize':
            result = {'protocolVersion': '2025-03-26', 'capabilities': {'tools': {}}}
        elif method == 'notifications/initialized':
            return self.answer({})
        elif method == 'tools/list':
            specs = {'sra_task_status': [], 'sra_task_run': ['configNames'], 'run_one_dragon': ['block'],
                     'run_standalone_app': ['app_id', 'block'], 'azurpilot_get_context': ['instance'],
                     'azurpilot_start_instance': ['instance', 'request_id']}
            result = {'tools': [dict(name=k, inputSchema=dict(type='object', properties={p: {} for p in v}))
                                for k, v in specs.items() if k != self.server.omit]}
        else:
            assert method == 'tools/call'
            tool = data['params']['name']
            if tool == 'sra_task_status':
                busy = bool(self.server.writes)
                state = dict(status='completed' if busy else 'idle', session_id='new' if busy else 'old', configs=['demo'])
                result = {'content': [{'text': json.dumps(dict(success=True, data=state))}]}
            elif tool == 'azurpilot_get_context':
                result = {'structuredContent': {'instance_status': 'stopped'}}
            else:
                self.server.writes.append(tool)
                if self.server.drop:
                    return
                if tool == 'sra_task_run':
                    result = {'content': [{'text': 'Successfully started tasks.'}]}
                elif tool == 'azurpilot_start_instance':
                    result = {'structuredContent': {'instance_status': 'running', 'instance': 'demo'}}
                else:
                    result = {'structuredContent': {'success': True}}
        body = dict(jsonrpc='2.0', id=data['id'], result=result)
        if self.path.startswith('/mcp/messages'):
            self.server.events.put(body)
            return self.answer({})
        self.answer(body)


class Checks(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.exe = self.root / '测试 入口.exe'
        self.exe.touch()

    def request(self, kind, **values):
        req = dict(schema=1, kind=kind, project=kind, profile='demo', path=str(self.exe), quit=True)
        req.update(values)
        probe = invoke(req)
        self.assertNotIn('error', probe)
        req['token'] = probe['token']
        return req

    def test_commands(self):
        self.assertIn(BOOT, (ROOT / 'agent-rs/src/dispatch.rs').read_text(encoding='utf8'))
        for mode, profile, expected in [('oks','2','-t 2 -e'), ('bun','日常 A','--autostart -i "日常 A" -q'),
                                        ('mfw','c01','--direct-run --config-id "c01"'), ('mfaa','','--autostart -q')]:
            with self.subTest(mode=mode):
                req = self.request(mode, profile=profile)
                self.assertEqual(invoke(req, 'run').get('arguments'), expected)
                req['profile'] = 'broken"arg'
                self.assertIn('error', invoke(req, 'run'))

    def test_config_identity(self):
        folder = self.root / 'config'
        folder.mkdir()
        f = folder / 'mxu-project.json'
        f.write_text(json.dumps(dict(instances=[dict(id='a1',name='测试'),dict(id='a2',name='每日任务')])), encoding='utf8')
        req = self.request('mxu', profile='a2', selected=True)
        self.assertEqual(len(invoke(req)['profiles']), 2)
        self.assertIn('每日任务', invoke(req, 'run')['arguments'])
        other = folder / 'mxu-other.json'
        other.write_text('{}', encoding='utf8')
        self.assertIn('error', invoke(req, 'run'))
        other.unlink()
        f.write_text(json.dumps(dict(instances=[dict(id='a1',name='同名'),dict(id='a2',name='同名')])), encoding='utf8')
        self.assertIn('error', invoke(req, 'run'))
        f.unlink()
        self.assertIn('error', invoke(req, 'run'))
        self.exe.write_text('changed')
        self.assertIn('error', invoke(dict(req, selected=False), 'run'))

    def test_literal_tasks_and_baah(self):
        config = self.root / 'config.py'
        config.write_text('"onetime_tasks": [\n["src.a", "LauncherTask"],\n["src.b", "DailyTask"],\n*dynamic(),\n["src.c", "Extra"],\n]', encoding='utf8')
        req = self.request('oks', profile='2', selected=True)
        self.assertEqual([i['name'] for i in invoke(req)['profiles']], ['LauncherTask', 'DailyTask'])
        self.assertEqual(invoke(req, 'run')['arguments'], '-t 2 -e')
        folder = self.root / 'BAAH_CONFIGS'
        folder.mkdir()
        (folder / '国服.json').write_text('{}')
        req = self.request('baah', profile='国服.json')
        self.assertEqual(invoke(req, 'run')['arguments'], '"国服.json"')
        self.assertIn('error', invoke(dict(req, profile='missing.json'), 'run'))

    def test_frontend_profiles(self):
        folder = self.root / 'config'
        (folder / 'configs').mkdir(parents=True)
        (folder / 'instances').mkdir()
        (folder / 'configs' / 'c1.json').write_text(json.dumps({'name':'one'}))
        (folder / 'instances' / 'id1.json').write_text(json.dumps({'InstanceName':'one'}))
        (folder / 'configurations.json').write_text(json.dumps({'Configurations':[{'Id':'id2','Name':'two'}]}))
        for kind, key in [('mfw','c1'), ('mfaa','id1'), ('bun','id2')]:
            req = self.request(kind, profile=key, reuse=True, selected=True)
            resolved = invoke(req, 'run')['arguments']
            self.assertIn(key, resolved)
            if kind == 'mfw':
                self.assertIn('--reuse-existing', resolved)

    def test_reservation(self):
        req = self.request('oks', profile='2')
        key = uuid.uuid4().hex
        record = Path(os.environ['LOCALAPPDATA']) / 'Yomori' / 'dispatch' / (hashlib.sha256(key.encode()).hexdigest().upper() + '.sent')
        self.addCleanup(record.unlink, missing_ok=True)
        self.assertIn('arguments', invoke(req, 'run', key))
        self.assertIn('error', invoke(req, 'run', key))

    def test_companion(self):
        (self.root / 'SRA-cli.exe').touch()
        req = self.request('sraCli')
        self.assertTrue(invoke(req, 'run')['entry'].endswith('SRA-cli.exe'))
        self.assertIn('error', invoke(dict(req, profile='demo + exit'), 'run'))
        self.assertIn('error', invoke(dict(req, entry=str(self.exe)), 'run'))

    def service(self, kind, **values):
        server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Fixture)
        server.events = queue.Queue()
        server.writes, server.states, server.omit, server.drop = [], [2,1,2], '', False
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        self.addCleanup(server.events.put, None)
        req = self.request(kind, path=sys.executable, port=server.server_port, **values)
        return req, server

    def test_maa_once(self):
        with socket.socket() as sock:
            sock.bind(('127.0.0.1', 0))
            port = sock.getsockname()[1]
        req = self.request('maa', path=sys.executable, port=port, task='LinkStart')
        result = []
        worker = threading.Thread(target=lambda: result.append(invoke(req, 'run')), daemon=True)
        worker.start()
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        def post(endpoint, **extra):
            body = dict(user='demo',device='test-device', **extra)
            url = f'http://127.0.0.1:{port}/maa/{endpoint}'
            with opener.open(url, json.dumps(body).encode(),timeout=8) as response:
                return json.loads(response.read() or b'{}')
        for i in range(25):
            try:
                tasks = post('getTask')['tasks']
                break
            except urllib.error.URLError:
                if result or i == 24:
                    self.fail(str(result))
                time.sleep(.2)
        self.assertEqual(len(tasks), 1)
        self.assertEqual(post('getTask')['tasks'], [])
        post('report', task=tasks[0]['id'], status='SUCCESS')
        worker.join(8)
        self.assertIn('message', result[0])

    def test_services(self):
        for mode in ['sra','zzz','nikke','pilot']:
            with self.subTest(mode=mode):
                req, server = self.service(mode)
                result = invoke(req, 'run')
                self.assertIn('message', result)
                self.assertEqual(len(server.writes), 1)

    def test_busy_missing_and_lost_reply(self):
        req, server = self.service('nikke')
        server.states = [1]
        self.assertIn('error', invoke(req, 'run'))
        self.assertEqual(server.writes, [])
        req, server = self.service('zzz', profile='')
        server.omit = 'run_one_dragon'
        self.assertIn('error', invoke(req, 'run'))
        self.assertEqual(server.writes, [])
        server.omit, server.drop = '', True
        self.assertIn('error', invoke(req, 'run'))
        self.assertEqual(server.writes, ['run_one_dragon'])


if __name__ == '__main__':
    unittest.main(verbosity=2)
