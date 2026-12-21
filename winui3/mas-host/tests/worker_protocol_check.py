"""Pure-Python protocol checks for yomori_worker; no MAS runtime packages required."""
import asyncio
import contextlib
import ctypes as ct
from ctypes import wintypes as wt
import dataclasses
import importlib
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import threading
import types

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import yomori_worker as worker


def frame(value):
    body = json.dumps(value, separators=(',', ':')).encode()
    return len(body).to_bytes(4, 'big') + body


class Wire:
    def __init__(self):
        self.incoming = bytearray()
        self.outgoing = []

    def feed(self, value):
        self.incoming.extend(frame(value))

    def read(self, count):
        if not self.incoming:
            return b''
        chunk = bytes(self.incoming[:count])
        del self.incoming[:count]
        return chunk

    def write(self, data):
        self.outgoing.append(bytes(data))
        return len(data)

    def flush(self):
        pass

    def close(self):
        pass


class ChunkedWire(Wire):
    def __init__(self, max_chunk=3):
        Wire.__init__(self)
        self.max_chunk = max_chunk

    def write(self, data):
        chunk = bytes(data[:self.max_chunk])
        self.outgoing.append(chunk)
        return len(chunk)


class ZeroWriteWire(Wire):
    def write(self, data):
        return 0


class OSErrorWriteWire(Wire):
    def write(self, data):
        raise OSError('broken pipe')


def raw_frame(body):
    return len(body).to_bytes(4, 'big') + body


async def expect_failure(kinds, label, awaitable):
    try:
        await asyncio.wait_for(awaitable, 2)
    except kinds:
        return
    except Exception as error:
        raise AssertionError((label, type(error).__name__, str(error)))
    raise AssertionError('expected failure: ' + label)


async def channel_failure_checks():
    with tempfile.TemporaryDirectory() as folder:
        work = Path(folder)
        for label, incoming in (
            ('zero frame size', (0).to_bytes(4, 'big')),
            ('oversized frame', (worker._MAX_FRAME + 1).to_bytes(4, 'big')),
            ('truncated header', b'\x00\x00'),
            ('truncated body', (10).to_bytes(4, 'big') + b'abc'),
            ('empty stream', b''),
        ):
            wire = Wire()
            wire.incoming.extend(incoming)
            channel = worker.Channel(wire, work)
            kinds = EOFError if label != 'zero frame size' and label != 'oversized frame' else ValueError
            await expect_failure(kinds, label, channel.readexactly(1))
            channel.close()

        wire = ChunkedWire(max_chunk=2)
        channel = worker.Channel(wire, work)
        payload = frame({'type': 'ready', 'version': 1, 'token': 't'})
        channel.write(payload)
        assert b''.join(wire.outgoing) == payload
        assert all(len(chunk) <= 2 for chunk in wire.outgoing)
        before = len(wire.outgoing)
        log_payload = frame({'type': 'log', 'content': 'x'})
        channel.write(log_payload)
        assert b''.join(wire.outgoing[before:]) == log_payload
        channel.close()

        for wire_type in (ZeroWriteWire, OSErrorWriteWire):
            wire = wire_type()
            channel = worker.Channel(wire, work)

            async def invoke_write():
                channel.write(frame({'type': 'ready', 'version': 1, 'token': 't'}))

            await expect_failure(EOFError, wire_type.__name__, invoke_write())
            channel.close()

        for label, data in (
            ('short output', b'abc'),
            ('malformed output json', raw_frame(b'not-json')),
            ('non-object output', raw_frame(b'[1,2]')),
            ('missing output type', raw_frame(json.dumps({'value': 1}).encode())),
            ('non-string output type', raw_frame(json.dumps({'type': 3}).encode())),
            ('oversized output', b'\x00' * (4 + worker._MAX_FRAME + 1)),
        ):
            wire = Wire()
            channel = worker.Channel(wire, work)
            try:
                channel.write(data)
            except ValueError:
                pass
            else:
                raise AssertionError(label)
            channel.close()

        # Invalid settlement frames must never settle the channel successfully.
        for label, body, settles in (
            ('malformed settlement json', b'{bad', False),
            ('non-object settlement', b'[1]', True),
            ('wrong settlement type', json.dumps({'type': 'terminal', 'ok': True}).encode(), True),
            ('non-bool settlement ok', json.dumps({'type': 'settled', 'ok': 'yes'}).encode(), True),
            ('missing settlement ok', json.dumps({'type': 'settled'}).encode(), True),
        ):
            wire = Wire()
            channel = worker.Channel(wire, work)
            channel.write(frame({'type': 'terminal', 'code': 'ok', 'message': ''}))
            wire.incoming.extend(raw_frame(body))
            await expect_failure(ValueError, label, channel.readexactly(1))
            assert channel.settled.is_set() is settles, (label, channel.settled.is_set())
            assert channel.result == 1, (label, channel.result)
            channel.close()

        wire = Wire()
        channel = worker.Channel(wire, work)
        channel.write(frame({'type': 'terminal', 'code': 'ok', 'message': ''}))
        await expect_failure(EOFError, 'eof before settlement', channel.readexactly(1))
        assert not channel.settled.is_set()
        channel.close()


def component_failure_checks():
    old_home = worker.HOME
    with tempfile.TemporaryDirectory() as scratch:
        root = Path(scratch)
        hash_value = 'a' * 64
        home = root / 'mas-runtime' / hash_value
        package = root / 'auto-mas-probe-adapter' / hash_value
        module_dir = package / 'src' / 'probe_adapter'
        module_dir.mkdir(parents=True)
        home.mkdir(parents=True)
        init = module_dir / '__init__.py'
        init.write_text('', 'utf8')
        worker.HOME = home
        request = {'module': 'probe_adapter', 'plugin_hash': hash_value,
                   'plugin_package': 'auto-mas-probe-adapter'}
        try:
            module, path = worker._verify_component(dict(request), {})
            assert module == 'probe_adapter' and path == (package / 'src').resolve()
            assert worker._verify_component(dict(request), {'--mas-package': 'auto-mas-probe-adapter',
                '--mas-module': 'probe_adapter', '--mas-hash': hash_value,
                '--mas-runtime': hash_value})[0] == 'probe_adapter'
            for options in (
                {'--mas-module': 'other_adapter'},
                {'--mas-hash': 'b' * 64},
                {'--mas-runtime': 'not-a-digest'},
                {'--mas-runtime': 'b' * 64},
            ):
                try:
                    worker._verify_component(dict(request), options)
                except ValueError:
                    pass
                else:
                    raise AssertionError(('options accepted', options))
            marker = package / '.ready'
            marker.write_text('b' * 64, 'utf8')
            try:
                worker._verify_component(dict(request), {})
            except ValueError:
                pass
            else:
                raise AssertionError('bad plugin marker accepted')
            marker.write_text(hash_value, 'utf8')
            assert worker._verify_component(dict(request), {})[0] == 'probe_adapter'
            runtime_marker = home / '.ready'
            runtime_marker.write_text('b' * 64, 'utf8')
            try:
                worker._verify_component(dict(request), {})
            except ValueError:
                pass
            else:
                raise AssertionError('bad runtime marker accepted')
            runtime_marker.write_text(hash_value, 'utf8')
            assert worker._verify_component(dict(request), {})[0] == 'probe_adapter'
            init.unlink()
            try:
                worker._verify_component(dict(request), {})
            except FileNotFoundError:
                pass
            else:
                raise AssertionError('missing module init accepted')
            init.write_text('', 'utf8')
            for bad_request in (
                {'module': 'Probe_Adapter', 'plugin_hash': hash_value, 'plugin_package': 'auto-mas-probe-adapter'},
                {'module': 'a' * 65, 'plugin_hash': hash_value, 'plugin_package': 'auto-mas-probe-adapter'},
                {'module': 'probe_adapter', 'plugin_hash': hash_value.upper(), 'plugin_package': 'auto-mas-probe-adapter'},
                {'module': 'probe_adapter', 'plugin_hash': hash_value, 'plugin_package': 'Bad Package!'},
                {'module': None, 'plugin_hash': hash_value},
                {'module': 'probe_adapter', 'plugin_hash': None},
                {'module': 'probe_adapter', 'plugin_hash': hash_value, 'plugin_package': '../probe'},
            ):
                try:
                    worker._verify_component(dict(bad_request), {})
                except ValueError:
                    pass
                else:
                    raise AssertionError(('bad component accepted', bad_request))
        finally:
            worker.HOME = old_home


def limited_child_error_checks():
    with tempfile.TemporaryDirectory() as scratch:
        root = Path(scratch)
        report = root / 'worker-error.log'
        password_secret = 'pass' + 'word-value'
        token_secret = 'tok' + 'en-value'
        hex_secret = '0' * 8 + 'a' * 24
        report.write_text(
            'first line\n'
            f'ValueError: password={password_secret} token={token_secret} {hex_secret}\n',
            'utf8',
        )
        summary = worker._read_error_report(str(report))
        assert summary.startswith('ValueError: '), summary
        for secret in (password_secret, token_secret, hex_secret):
            assert secret not in summary, (secret, summary)
        assert 'password=***' in summary and 'token=***' in summary, summary
        assert len(summary) <= 300, len(summary)

        output = io.StringIO()
        worker._forward_limited_child_error(str(report), 7, output)
        assert output.getvalue().strip() == summary, output.getvalue()
        output = io.StringIO()
        worker._forward_limited_child_error(str(report), 0, output)
        assert output.getvalue() == '', output.getvalue()
        output = io.StringIO()
        worker._forward_limited_child_error(str(root / 'missing.log'), 9, output)
        assert output.getvalue() == 'worker failed: exit code 9\n', output.getvalue()

        original_limited_child = worker.limited_child
        try:
            limited_password = 'limited' + '-password-value'
            limited_token = 'limited' + '-token-value'

            def fail_limited_child(pipe, extra, error_stream):
                raise RuntimeError(
                    f'password={limited_password} token={limited_token}')

            worker.limited_child = fail_limited_child
            output = io.StringIO()
            assert worker._run_limited_child(
                'YomoriMas_' + 'a' * 32, ['--mas-community'], output) == 1
            text = output.getvalue()
            assert text.startswith('worker failed: RuntimeError: '), text
            assert limited_password not in text and limited_token not in text, text
            assert 'password=***' in text and 'token=***' in text, text

            worker.limited_child = lambda pipe, extra, error_stream: 0
            output = io.StringIO()
            assert worker._run_limited_child(
                'YomoriMas_' + 'b' * 32, ['--mas-community'], output) == 0
            assert output.getvalue() == '', output.getvalue()
        finally:
            worker.limited_child = original_limited_child

        bootstrap_dir = root / 'bootstrap'
        bootstrap_dir.mkdir()
        bootstrap_password = 'bootstrap' + '-password-value'
        bootstrap_token = 'bootstrap' + '-token-value'
        stdout_secret = 'stdout' + '-password-value'
        hex_secret = '0' * 8 + 'a' * 24
        (bootstrap_dir / 'yomori_worker.py').write_text(
            'import sys\n'
            "assert sys.argv[1].startswith('YomoriMas_'), sys.argv\n"
            "assert sys.argv[2:] == ['--limited'], sys.argv\n"
            f"print('stdout password=' + {stdout_secret!r})\n"
            f"sys.stderr.write('RuntimeError: token=' + {bootstrap_token!r} + ' ' + {hex_secret!r} + '\\n')\n"
            f"raise RuntimeError('password=' + {bootstrap_password!r} + ' token=' + {bootstrap_token!r})\n",
            'utf8',
        )
        bootstrap_report = root / 'bootstrap-error.log'
        process = subprocess.run(
            [
                sys.executable, '-I', '-B', '-X', 'utf8', '-c',
                worker._LIMITED_CHILD_BOOTSTRAP, str(bootstrap_report),
                'YomoriMas_' + 'c' * 32, '--limited',
            ],
            cwd=bootstrap_dir,
            capture_output=True,
            text=True,
            encoding='utf-8',
            errors='replace',
            timeout=30,
        )
        assert process.returncode != 0, process.returncode
        assert process.stdout == '' and process.stderr == '', (process.stdout, process.stderr)
        summary = worker._read_error_report(str(bootstrap_report))
        assert summary.startswith('RuntimeError: '), summary
        for secret in (bootstrap_password, bootstrap_token, stdout_secret, hex_secret):
            assert secret not in summary, (secret, summary)
        assert 'password=***' in summary and 'token=***' in summary, summary
        output = io.StringIO()
        worker._forward_limited_child_error(str(bootstrap_report), process.returncode, output)
        forwarded = output.getvalue()
        assert forwarded.strip() == summary, (forwarded, summary)
        assert bootstrap_password not in forwarded, forwarded


async def terminal_and_settlement_checks():
    with tempfile.TemporaryDirectory() as folder:
        work = Path(folder)
        for code in sorted(worker._TERMINAL_CODES):
            for settled_ok in (True, False):
                wire = Wire()
                channel = worker.Channel(wire, work)
                channel.write(frame({'type': 'terminal', 'code': code, 'message': 'result'}))
                wire.feed({'type': 'settled', 'ok': settled_ok})
                reader = asyncio.create_task(channel.readexactly(1))
                await asyncio.wait_for(channel.drain(), 1)
                expected = 0 if code == 'ok' and settled_ok else 1
                assert channel.result == expected, (code, settled_ok, channel.result)
                reader.cancel()
                await asyncio.gather(reader, return_exceptions=True)
                channel.close()

        for label, body in (
            ('missing code', {'type': 'terminal', 'message': ''}),
            ('unknown code', {'type': 'terminal', 'code': 'cancelled_by_user', 'message': ''}),
            ('uppercase code', {'type': 'terminal', 'code': 'OK', 'message': ''}),
            ('non-string code', {'type': 'terminal', 'code': 0, 'message': ''}),
            ('missing message', {'type': 'terminal', 'code': 'ok'}),
            ('non-string message', {'type': 'terminal', 'code': 'error', 'message': 1}),
        ):
            wire = Wire()
            channel = worker.Channel(wire, work)
            try:
                channel.write(frame(body))
            except ValueError:
                pass
            else:
                raise AssertionError(('invalid terminal frame accepted', label))
            assert not channel.terminal and not channel.terminal_sent, label
            assert channel.result == 1, label
            channel.close()

        wire = Wire()
        channel = worker.Channel(wire, work)
        channel.write(frame({'type': 'terminal', 'code': 'error', 'message': 'failed'}))
        try:
            channel.write(frame({'type': 'terminal', 'code': 'ok', 'message': ''}))
        except ValueError:
            pass
        else:
            raise AssertionError('duplicate non-ok terminal accepted')
        channel.close()


def setting_sanitization_checks():
    proxy_cases = (
        ('http://127.0.0.1:7890', 'http://127.0.0.1:7890'),
        (' https://proxy.example:8443 ', 'https://proxy.example:8443'),
        ('127.0.0.1:7890', 'http://127.0.0.1:7890'),
        ('socks5h://proxy.example:1080', 'socks5h://proxy.example:1080'),
        ('socks4://10.0.0.2:1080', 'socks4://10.0.0.2:1080'),
    )
    for raw, expected in proxy_cases:
        assert worker._sanitize_proxy_address(raw) == expected, raw
    for raw in (
        None,
        123,
        '',
        '   ',
        'http://',
        'http://user:hunter2@127.0.0.1:7890',
        'user@127.0.0.1:7890',
        'https://token@proxy.example:443',
        '://broken',
    ):
        assert worker._sanitize_proxy_address(raw) is None, raw

    canary = 'SETTING-CANARY-91c2'
    raw = {
        'Replay': {'path': canary},
        'Data': {'ShareAppearanceUploads': canary, 'IfShowNotice': True},
        'Notify': {
            'IfSendStatistic': True,
            'IfSendSixStar': False,
            'IfPushPlyer': 'invalid',
            'SendTaskResultTime': '仅失败时',
            'ServerChanKey': canary,
            'KoishiToken': canary,
            'IfSendMail': True,
            'Nested': {'Token': canary, 'Visible': 'kept'},
        },
        'notify': {'Secret': canary},
        'custom_webhooks': [{'url': f'https://invalid.example/{canary}'}],
        'Notify_CustomWebhooks': {'webhook': canary},
        'Update': {
            'ProxyAddress': '127.0.0.1:7897',
            'MirrorChyanCDK': canary,
            'LastUpdateHistory': [{'path': canary}],
            'Channel': 'beta',
        },
        'Plugin': {'max_operations': 8},
    }
    sanitized = worker._sanitize_global_setting_fallback(raw)
    assert raw['Replay']['path'] == canary, 'fallback mutated input'
    assert 'Replay' not in sanitized
    assert sanitized['Data'] == {'IfShowNotice': True}, sanitized['Data']
    assert sanitized['Notify'] == {
        'IfSendStatistic': True,
        'IfSendSixStar': False,
        'SendTaskResultTime': '仅失败时',
    }, sanitized['Notify']
    assert sanitized['Update'] == {
        'ProxyAddress': 'http://127.0.0.1:7897',
        'Channel': 'beta',
    }, sanitized['Update']
    assert sanitized['Plugin'] == {'max_operations': 8}
    assert canary not in json.dumps(sanitized, ensure_ascii=False)
    for group in worker._SETTING_SOURCE_GROUPS - {'Notify'}:
        assert group not in sanitized, group

    invalid_proxy = worker._sanitize_global_setting_fallback({
        'Update': {'ProxyAddress': 'user:hunter2@127.0.0.1:7890'},
    })
    assert invalid_proxy['Update']['ProxyAddress'] == ''
    assert worker._sanitize_global_setting_fallback('not-an-object') == {}
    assert worker._sanitize_global_setting_fallback({
        'Update': 'invalid',
    }) == {'Notify': {}, 'Update': {'ProxyAddress': ''}}


@contextlib.contextmanager
def blocked_app_imports():
    names = (
        'app',
        'app.execution_session',
        'app.execution_session.remote_runner',
        'app.models',
        'app.models.config',
        'app.models.notification',
        'app.models.notification.report_view',
    )
    saved = {name: sys.modules.get(name) for name in names}
    for name in names:
        sys.modules[name] = None
    try:
        yield
    finally:
        for name, module in saved.items():
            if module is None:
                sys.modules.pop(name, None)
            else:
                sys.modules[name] = module


@contextlib.contextmanager
def stubbed_app_modules():
    names = (
        'app',
        'app.execution_session',
        'app.execution_session.remote_runner',
        'app.models',
        'app.models.config',
        'app.models.notification',
        'app.models.notification.report_view',
    )
    saved = {name: sys.modules.get(name) for name in names}
    app = types.ModuleType('app')
    app.__path__ = []
    session = types.ModuleType('app.execution_session')
    session.__path__ = []
    remote = types.ModuleType('app.execution_session.remote_runner')
    models = types.ModuleType('app.models')
    models.__path__ = []
    config = types.ModuleType('app.models.config')
    notification = types.ModuleType('app.models.notification')
    notification.__path__ = []
    report_view = types.ModuleType('app.models.notification.report_view')

    class FakeSetting:
        def __init__(self, payload):
            self.payload = payload

        async def activate(self):
            return None

    class GlobalConfig:
        @classmethod
        def build(cls, payload=None):
            return FakeSetting(payload or {})

    def sanitize_config_entry(_entry):
        return {
            'Replay': {'path': 'stub'},
            'Data': {'ShareAppearanceUploads': 'stub'},
            'Notify': {'ServerChanKey': 'stub'},
            'notify': {'secret': 'stub'},
            'custom_webhooks': [{'url': 'stub'}],
            'Update': {
                'ProxyAddress': '127.0.0.1:7897',
                'MirrorChyanCDK': 'stub',
                'LastUpdateHistory': [{'path': 'stub'}],
            },
        }

    def global_view(_entry):
        return {
            'Notify': {
                'IfSendStatistic': True,
                'IfSendSixStar': False,
                'IfPushPlyer': True,
                'SendTaskResultTime': '仅失败时',
                'ServerChanKey': 'stub',
            }
        }

    remote.sanitize_config_entry = sanitize_config_entry
    config.GlobalConfig = GlobalConfig
    report_view.global_view = global_view
    sys.modules.update({
        'app': app,
        'app.execution_session': session,
        'app.execution_session.remote_runner': remote,
        'app.models': models,
        'app.models.config': config,
        'app.models.notification': notification,
        'app.models.notification.report_view': report_view,
    })
    try:
        yield
    finally:
        for name, module in saved.items():
            if module is None:
                sys.modules.pop(name, None)
            else:
                sys.modules[name] = module


async def request_setting_checks():
    canary = 'REQUEST-CANARY-b8e1'
    raw_setting = {
        'Replay': {'path': canary},
        'Data': {'ShareAppearanceUploads': canary, 'IfShowNotice': False},
        'Notify': {
            'IfSendStatistic': True,
            'IfSendSixStar': False,
            'IfPushPlyer': True,
            'SendTaskResultTime': '任何时刻',
            'KoishiToken': canary,
        },
        'custom_webhooks': [{'url': canary}],
        'Update': {
            'ProxyAddress': '127.0.0.1:7897',
            'MirrorChyanCDK': canary,
            'LastUpdateHistory': [{'path': canary}],
        },
    }
    with blocked_app_imports():
        request = {'setting': raw_setting}
        await worker._sanitize_request_setting(request)
        assert request['proxy'] == 'http://127.0.0.1:7897'
        assert request['setting']['Update']['ProxyAddress'] == 'http://127.0.0.1:7897'
        assert request['setting']['Notify'] == {
            'IfSendStatistic': True,
            'IfSendSixStar': False,
            'IfPushPlyer': True,
            'SendTaskResultTime': '任何时刻',
        }, request['setting']['Notify']
        assert canary not in json.dumps(request['setting'], ensure_ascii=False)
        assert request['setting'] is not raw_setting
        assert raw_setting['Replay']['path'] == canary

        request = {
            'setting': raw_setting,
            'proxy': ' socks5://127.0.0.1:1080 ',
        }
        await worker._sanitize_request_setting(request)
        assert request['proxy'] == 'socks5://127.0.0.1:1080'
        assert request['setting']['Update']['ProxyAddress'] == 'http://127.0.0.1:7897'

        request = {
            'setting': raw_setting,
            'proxy': 'http://user@127.0.0.1:7890',
        }
        await worker._sanitize_request_setting(request)
        assert request['proxy'] is None

        request = {'proxy': '127.0.0.1:7897'}
        await worker._sanitize_request_setting(request)
        assert request['proxy'] == 'http://127.0.0.1:7897'
        assert request['setting'] == {'Notify': {}, 'Update': {'ProxyAddress': ''}}

    with stubbed_app_modules():
        request = {'setting': raw_setting, 'proxy': ' 127.0.0.1:7897 '}
        await worker._sanitize_request_setting(request)
        assert request['proxy'] == 'http://127.0.0.1:7897'
        assert request['setting']['Notify'] == {
            'IfSendStatistic': True,
            'IfSendSixStar': False,
            'IfPushPlyer': True,
            'SendTaskResultTime': '仅失败时',
        }, request['setting']['Notify']
        assert request['setting']['Update']['ProxyAddress'] == 'http://127.0.0.1:7897'
        assert 'Replay' not in request['setting']
        assert 'ShareAppearanceUploads' not in request['setting']['Data']
        for group in worker._SETTING_SOURCE_GROUPS - {'Notify'}:
            assert group not in request['setting'], group
        assert canary not in json.dumps(request['setting'], ensure_ascii=False)


def service_plugin_checks():
    old_home = worker.HOME
    with tempfile.TemporaryDirectory() as scratch:
        root = Path(scratch)
        runtime = 'a' * 64
        worker.HOME = root / 'mas-runtime' / runtime
        worker.HOME.mkdir(parents=True)
        main_root = root / 'auto-mas-main' / ('1' * 64) / 'src'
        (main_root / 'main_mod').mkdir(parents=True)
        (main_root / 'main_mod' / '__init__.py').write_text('', 'utf8')
        (main_root / 'local_svc.py').write_text('class Service: pass\n', 'utf8')
        try:
            assert worker._validate_service_plugins({}, 'main_mod', main_root) == []
            assert worker._validate_service_plugins({'service_plugins': []}, 'main_mod', main_root) == []

            plan = worker._validate_service_plugins({
                'service_plugins': [{
                    'name': 'local',
                    'module': 'local_svc:Service',
                    'config': {'x': 1},
                }],
            }, 'main_mod', main_root)
            assert len(plan) == 1
            assert plan[0] == {
                'name': 'local',
                'module': 'local_svc:Service',
                'phase': 'before',
                'config': {'x': 1},
                'module_name': 'local_svc',
                'class_name': 'Service',
                'root': main_root.resolve(),
            }, plan

            exact_digest = 'c' * 64
            exact_pkg = root / 'auto-mas-exact' / exact_digest
            (exact_pkg / 'src' / 'svc_pkg').mkdir(parents=True)
            (exact_pkg / 'src' / 'svc_pkg' / '__init__.py').write_text('', 'utf8')
            (exact_pkg / 'src' / 'svc_pkg' / 'sub.py').write_text('class Nested: pass\n', 'utf8')
            (exact_pkg / '.ready').write_text(exact_digest, 'utf8')
            plan = worker._validate_service_plugins({
                'service_plugins': [{
                    'name': 'exact',
                    'module': 'svc_pkg.sub:Nested',
                    'phase': 'after',
                    'plugin_package': 'auto-mas-exact',
                    'plugin_hash': exact_digest,
                }],
            }, 'main_mod', main_root)
            assert plan[0]['root'] == (exact_pkg / 'src').resolve(), plan
            assert plan[0]['phase'] == 'after' and plan[0]['config'] is None

            scan_digest = 'd' * 64
            scan_pkg = root / 'auto-mas-scan' / scan_digest
            (scan_pkg / 'src' / 'scan_svc').mkdir(parents=True)
            (scan_pkg / 'src' / 'scan_svc' / '__init__.py').write_text('', 'utf8')
            (scan_pkg / '.ready').write_text(scan_digest, 'utf8')
            plan = worker._validate_service_plugins({
                'service_plugins': [{'name': 'scan', 'module': 'scan_svc:Plugin'}],
            }, 'main_mod', main_root)
            assert plan[0]['root'] == (scan_pkg / 'src').resolve(), plan

            ambiguous_digest = 'e' * 64
            for package in ('auto-mas-scan-a', 'auto-mas-scan-b'):
                ambiguous_pkg = root / package / ambiguous_digest
                (ambiguous_pkg / 'src' / 'ambiguous_svc').mkdir(parents=True)
                (ambiguous_pkg / 'src' / 'ambiguous_svc' / '__init__.py').write_text('', 'utf8')
                (ambiguous_pkg / '.ready').write_text(ambiguous_digest, 'utf8')
            bad_cases = [
                ('non-list', {'service_plugins': {}}),
                ('string list', {'service_plugins': 'local_svc:Service'}),
                ('too many', {'service_plugins': [
                    {'name': f'p{i}', 'module': 'local_svc:Service'} for i in range(worker._MAX_SERVICE_PLUGINS + 1)
                ]}),
                ('non-dict entry', {'service_plugins': ['local_svc:Service']}),
                ('empty name', {'service_plugins': [{'name': '', 'module': 'local_svc:Service'}]}),
                ('blank name', {'service_plugins': [{'name': '   ', 'module': 'local_svc:Service'}]}),
                ('non-string name', {'service_plugins': [{'name': 3, 'module': 'local_svc:Service'}]}),
                ('long name', {'service_plugins': [{'name': 'x' * 129, 'module': 'local_svc:Service'}]}),
                ('control name', {'service_plugins': [{'name': 'bad\nname', 'module': 'local_svc:Service'}]}),
                ('duplicate name', {'service_plugins': [
                    {'name': 'same', 'module': 'local_svc:Service'},
                    {'name': 'same', 'module': 'local_svc:Other'},
                ]}),
                ('non-string module', {'service_plugins': [{'name': 'x', 'module': 1}]}),
                ('missing colon', {'service_plugins': [{'name': 'x', 'module': 'local_svc'}]}),
                ('empty module', {'service_plugins': [{'name': 'x', 'module': ':Service'}]}),
                ('empty class', {'service_plugins': [{'name': 'x', 'module': 'local_svc:'}]}),
                ('bad module name', {'service_plugins': [{'name': 'x', 'module': 'local-svc:Service'}]}),
                ('bad class name', {'service_plugins': [{'name': 'x', 'module': 'local_svc:Bad-Class'}]}),
                ('too deep module', {'service_plugins': [{'name': 'x', 'module': 'a.b.c.d.e.f.g.h.i:Service'}]}),
                ('main module duplicate', {'service_plugins': [{'name': 'x', 'module': 'main_mod:Other'}]}),
                ('bad phase', {'service_plugins': [{'name': 'x', 'module': 'local_svc:Service', 'phase': 'during'}]}),
                ('list config', {'service_plugins': [{'name': 'x', 'module': 'local_svc:Service', 'config': []}]}),
                ('string config', {'service_plugins': [{'name': 'x', 'module': 'local_svc:Service', 'config': 'x'}]}),
                ('package only', {'service_plugins': [{
                    'name': 'x', 'module': 'svc_pkg:Plugin', 'plugin_package': 'auto-mas-exact',
                }]}),
                ('hash only', {'service_plugins': [{
                    'name': 'x', 'module': 'svc_pkg:Plugin', 'plugin_hash': exact_digest,
                }]}),
                ('bad package', {'service_plugins': [{
                    'name': 'x', 'module': 'svc_pkg:Plugin',
                    'plugin_package': '../auto-mas-exact', 'plugin_hash': exact_digest,
                }]}),
                ('bad hash', {'service_plugins': [{
                    'name': 'x', 'module': 'svc_pkg:Plugin',
                    'plugin_package': 'auto-mas-exact', 'plugin_hash': 'C' * 64,
                }]}),
                ('missing exact module', {'service_plugins': [{
                    'name': 'x', 'module': 'missing_svc:Plugin',
                    'plugin_package': 'auto-mas-exact', 'plugin_hash': exact_digest,
                }]}),
                ('untrusted scan', {'service_plugins': [{'name': 'x', 'module': 'missing_svc:Plugin'}]}),
                ('ambiguous scan', {'service_plugins': [{'name': 'x', 'module': 'ambiguous_svc:Plugin'}]}),
            ]
            for label, request in bad_cases:
                try:
                    worker._validate_service_plugins(request, 'main_mod', main_root)
                except ValueError:
                    pass
                else:
                    raise AssertionError(('bad service plugin accepted', label))

            bad_marker_pkg = root / 'auto-mas-bad-marker' / ('f' * 64)
            (bad_marker_pkg / 'src' / 'bad_marker').mkdir(parents=True)
            (bad_marker_pkg / 'src' / 'bad_marker' / '__init__.py').write_text('', 'utf8')
            (bad_marker_pkg / '.ready').write_text('e' * 64, 'utf8')
            try:
                worker._validate_service_plugins({'service_plugins': [{
                    'name': 'x', 'module': 'bad_marker:Plugin',
                    'plugin_package': 'auto-mas-bad-marker', 'plugin_hash': 'f' * 64,
                }]}, 'main_mod', main_root)
            except ValueError:
                pass
            else:
                raise AssertionError('bad exact marker accepted')
        finally:
            worker.HOME = old_home


@contextlib.contextmanager
def fake_execution_session_modules():
    names = (
        'app',
        'app.execution_session',
        'app.execution_session.errors',
        'app.execution_session.rpc_bridge',
        'app.models',
        'app.models.task',
        'app.plugin',
        'app.plugin.base',
        'app.plugin.base.script',
    )
    saved = {name: sys.modules.get(name) for name in names}
    app = types.ModuleType('app')
    execution_session = types.ModuleType('app.execution_session')
    errors = types.ModuleType('app.execution_session.errors')
    rpc_bridge = types.ModuleType('app.execution_session.rpc_bridge')
    models = types.ModuleType('app.models')
    task = types.ModuleType('app.models.task')
    plugin = types.ModuleType('app.plugin')
    base = types.ModuleType('app.plugin.base')
    script = types.ModuleType('app.plugin.base.script')
    for package in (app, execution_session, models, plugin, base):
        package.__path__ = []

    class SessionUnsupported(Exception):
        pass

    class SessionUnavailable(Exception):
        pass

    class ExecutionSessionSpec:
        def __init__(self, kind='main', channel_id=None):
            self.kind = kind
            self.channel_id = channel_id

        @classmethod
        def model_validate(cls, raw):
            if not isinstance(raw, dict):
                raise ValueError('session spec must be object')
            if set(raw) - {'kind', 'channel_id'}:
                raise ValueError('unknown session spec field')
            kind = raw.get('kind', 'main')
            channel_id = raw.get('channel_id')
            if kind not in ('main', 'child_session', 'local_user'):
                raise ValueError('invalid session kind')
            if (kind == 'local_user') != (channel_id is not None):
                raise ValueError('invalid channel id')
            if kind == 'local_user' and (
                not isinstance(channel_id, str)
                or not channel_id
                or ':' in channel_id
                or any(character.isspace() for character in channel_id)
            ):
                raise ValueError('invalid channel id')
            return cls(kind, channel_id)

    class TaskMode:
        AUTO_PROXY = 'AUTO_PROXY'
        SCRIPT_CONFIG = 'SCRIPT_CONFIG'
        SCRIPT_VIEW = 'SCRIPT_VIEW'

    class ExecutionSessionCheckContext:
        def __init__(self, session):
            self.session = session

    errors.SessionUnsupported = SessionUnsupported
    errors.SessionUnavailable = SessionUnavailable

    class Accounts:
        used_slots = None

    rpc_bridge.Accounts = Accounts
    execution_session.ExecutionSessionSpec = ExecutionSessionSpec
    execution_session.rpc_bridge = rpc_bridge
    task.TaskMode = TaskMode
    script.ExecutionSessionCheckContext = ExecutionSessionCheckContext
    app.execution_session = execution_session
    app.models = models
    app.plugin = plugin
    execution_session.errors = errors
    models.task = task
    plugin.base = base
    base.script = script
    sys.modules.update({
        'app': app,
        'app.execution_session': execution_session,
        'app.execution_session.errors': errors,
        'app.execution_session.rpc_bridge': rpc_bridge,
        'app.models': models,
        'app.models.task': task,
        'app.plugin': plugin,
        'app.plugin.base': base,
        'app.plugin.base.script': script,
    })
    try:
        yield types.SimpleNamespace(
            SessionUnsupported=SessionUnsupported,
            SessionUnavailable=SessionUnavailable,
            ExecutionSessionSpec=ExecutionSessionSpec,
            TaskMode=TaskMode,
            ExecutionSessionCheckContext=ExecutionSessionCheckContext,
            rpc_bridge=rpc_bridge,
        )
    finally:
        for name, module in saved.items():
            if module is None:
                sys.modules.pop(name, None)
            else:
                sys.modules[name] = module


async def execution_session_checks():
    with fake_execution_session_modules() as stubs:
        unsupported = stubs.SessionUnsupported
        auto_proxy = stubs.TaskMode.AUTO_PROXY

        for label, request in (
            ('empty envelope', {}),
            ('missing tree', {'session_kind': 'main'}),
            ('missing info', {'session_kind': 'main', 'tree': {}}),
            ('missing session', {'session_kind': 'main', 'tree': {'info': {}}}),
        ):
            try:
                worker.validate_session_envelope(request, ValueError)
            except ValueError:
                pass
            else:
                raise AssertionError(('invalid session envelope accepted', label))

        def request_for(raw=None, session_kind=None):
            info = {} if raw is None else {'execution_session': raw}
            request = {'tree': {'info': info}}
            if session_kind is not None:
                request['session_kind'] = session_kind
            return request

        async def validate(decl, config, raw=None, session_kind=None):
            return await worker._validate_execution_session(
                decl, config, request_for(raw, session_kind))

        def decl(**kwargs):
            return types.SimpleNamespace(**kwargs)

        local = {'kind': 'local_user', 'channel_id': 'one'}
        main = await validate(
            decl(execution_session_check=None), object(), {'kind': 'main'}, 'main')
        assert main.kind == 'main' and main.channel_id is None
        for label, raw, session_kind in (
            ('missing execution session', None, 'main'),
            ('missing execution session kind', {}, 'main'),
            ('empty execution session kind', {'kind': ''}, 'main'),
            ('missing main declaration', {'kind': 'main'}, None),
            ('empty main declaration', {'kind': 'main'}, ''),
            ('conflicting session kind', local, 'main'),
        ):
            await expect_failure(
                unsupported,
                label,
                validate(decl(execution_session_check=None), object(), raw, session_kind),
            )
        accepting = decl(
            execution_session_check=lambda *_: None, supported_modes=(auto_proxy,))
        assert (await validate(accepting, object(), local)).kind == 'local_user'
        assert (await validate(accepting, object(), local, 'local_user')).kind == 'local_user'
        await expect_failure(
            unsupported,
            'invalid execution session spec',
            validate(decl(execution_session_check=None), object(), {'kind': 'bad'}),
        )
        for label, candidate in (
            ('missing check', decl(execution_session_check=None, supported_modes=(auto_proxy,))),
            ('non-callable check', decl(execution_session_check=True, supported_modes=(auto_proxy,))),
            ('missing mode', decl(execution_session_check=lambda *_: None, supported_modes=())),
        ):
            await expect_failure(
                unsupported, label, validate(candidate, object(), local)
            )

        seen = []

        def accepts(config, context):
            seen.append((config, context.session))
            return None

        candidate = decl(execution_session_check=accepts, supported_modes=(auto_proxy,))
        spec = await validate(candidate, 'config', local)
        assert spec.kind == 'local_user' and spec.channel_id == 'one'
        assert seen == [('config', spec)]

        candidate = decl(
            execution_session_check=lambda *_: (lambda: None),
            supported_modes=(auto_proxy,),
        )
        assert (await validate(candidate, object(), local)).kind == 'local_user'

        candidate = decl(
            execution_session_check=lambda *_: (lambda: 'unsupported_config'),
            supported_modes=(auto_proxy,),
        )
        await expect_failure(unsupported, 'probe unsupported', validate(candidate, object(), local))

        candidate = decl(
            execution_session_check=lambda *_: 'unsupported_config',
            supported_modes=(auto_proxy,),
        )
        await expect_failure(unsupported, 'check unsupported', validate(candidate, object(), local))

        for invalid in ('other', True, 3, object()):
            candidate = decl(
                execution_session_check=lambda *_, value=invalid: value,
                supported_modes=(auto_proxy,),
            )
            await expect_failure(
                ValueError,
                f'invalid check result {invalid!r}',
                validate(candidate, object(), local),
            )

        async def unawaited():
            await asyncio.sleep(0)

        coroutine = unawaited()
        candidate = decl(
            execution_session_check=lambda *_: coroutine,
            supported_modes=(auto_proxy,),
        )
        await expect_failure(ValueError, 'coroutine check result', validate(candidate, object(), local))
        assert coroutine.cr_frame is None, 'invalid coroutine probe was not closed'

        class BaseExpander:
            def __init__(self, script, config, *, device=None):
                self.script = script
                self.config = config
                self.device = device
                self.original_calls = 0

            async def main_task(self):
                self.original_calls += 1

        @dataclasses.dataclass
        class Decl:
            expander_class: object
            execution_session_check: object = None
            execution_session_prepare: object = None
            supported_modes: tuple = (auto_proxy,)

        class Plugin:
            decl = None

        async def install_and_run(
            raw_session, *, check=None, prepare=None, calls=1, session_kind=None
        ):
            Plugin.decl = None
            original_decl = Decl(BaseExpander, check, prepare, (auto_proxy,))
            request = request_for(raw_session, session_kind)
            worker._install_host_hooks(Plugin, original_decl, request)
            expander = Plugin.decl.expander_class('script', 'config')
            for _ in range(calls):
                await expander.main_task()
            return expander

        main_check_calls = []
        main_prepare_calls = []

        async def fail_if_called(*args):
            main_check_calls.append(args)
            raise AssertionError('main session hook called')

        async def main_prepare(*args):
            main_prepare_calls.append(args)
            raise AssertionError('main session prepare called')

        expander = await install_and_run(
            {'kind': 'main'}, check=fail_if_called, prepare=main_prepare, calls=2,
            session_kind='main',
        )
        assert expander.original_calls == 2
        assert not main_check_calls and not main_prepare_calls

        prepare_calls = []

        async def prepare(script, config):
            prepare_calls.append((script, config))

        expander = await install_and_run(
            local, check=accepts, prepare=prepare, calls=2
        )
        assert expander.original_calls == 2
        assert prepare_calls == [('script', 'config')], prepare_calls

        expander = await install_and_run(local, check=accepts, prepare=None)
        assert expander.original_calls == 1

        prepare_attempts = []

        async def flaky_prepare(script, config):
            prepare_attempts.append((script, config))
            if len(prepare_attempts) == 1:
                raise RuntimeError('prepare failed')

        expander = await install_and_run(local, check=accepts, prepare=flaky_prepare, calls=0)
        await expect_failure(
            RuntimeError, 'prepare failure', expander.main_task()
        )
        assert expander.original_calls == 0
        await expander.main_task()
        assert expander.original_calls == 1
        assert len(prepare_attempts) == 2

        started = asyncio.Event()
        release = asyncio.Event()
        cancelled_prepare_calls = []

        async def blocking_prepare(script, config):
            cancelled_prepare_calls.append((script, config))
            if len(cancelled_prepare_calls) == 1:
                started.set()
                await release.wait()

        expander = await install_and_run(local, check=accepts, prepare=blocking_prepare, calls=0)
        task = asyncio.create_task(expander.main_task())
        await started.wait()
        task.cancel()
        await expect_failure(asyncio.CancelledError, 'cancelled prepare', task)
        assert expander.original_calls == 0
        release.set()
        await expander.main_task()
        assert expander.original_calls == 1
        assert len(cancelled_prepare_calls) == 2

        prepare_never_called = []

        async def should_not_prepare(*args):
            prepare_never_called.append(args)

        candidate = lambda *_: 'unsupported_config'
        expander = await install_and_run(
            local, check=candidate, prepare=should_not_prepare, calls=0
        )
        await expect_failure(
            unsupported, 'unsupported check skips prepare', expander.main_task()
        )
        assert expander.original_calls == 0 and not prepare_never_called


async def used_slots_hook_checks():
    with fake_execution_session_modules() as stubs:
        available = stubs.SessionUnavailable
        unsupported = stubs.SessionUnsupported
        auto_proxy = stubs.TaskMode.AUTO_PROXY
        rpc_bridge = stubs.rpc_bridge

        class BaseExpander:
            def __init__(self, script, config, *, device=None):
                pass

            async def main_task(self):
                pass

        @dataclasses.dataclass
        class Decl:
            expander_class: object
            execution_session_used_slots: object
            supported_modes: tuple = (auto_proxy,)

        class Plugin:
            decl = None

        class FakeBridge:
            def __init__(self, replies):
                self.replies = list(replies)
                self.calls = []

            async def call(self, method, **data):
                self.calls.append((method, data))
                reply = self.replies.pop(0)
                if isinstance(reply, Exception):
                    raise reply
                return reply

        class FakeAccounts:
            def __init__(self, bridge, script_entry=None, mounted=None):
                self.bridge = bridge
                self.script_entry = script_entry
                self._mounted_users = mounted or {}

        script_entry = object()
        mounted = {
            't1': types.SimpleNamespace(uid='u1'),
            't2': types.SimpleNamespace(uid='u2'),
            't3': None,
        }
        original = rpc_bridge.Accounts.used_slots
        try:
            def install(callback):
                rpc_bridge.Accounts.used_slots = original
                Plugin.decl = None
                worker._install_host_hooks(
                    Plugin, Decl(BaseExpander, callback), {})
                return rpc_bridge.Accounts.used_slots

            calls = []

            def callback(entry, selected):
                calls.append((entry, selected))
                return [5, 2, 5]

            patched = install(callback)
            assert patched is not original

            bridge = FakeBridge([[9, 2, 2]])
            accounts = FakeAccounts(bridge, script_entry, mounted)
            result = await patched(accounts, ['u2', 'u1'])
            assert result == {2, 9}, result
            assert calls == [(script_entry, frozenset({'u1', 'u2'}))], calls
            assert bridge.calls == [
                ('used_slots', {'local_slots': [2, 5], 'uids': ['u1', 'u2']}),
            ], bridge.calls

            bridge = FakeBridge([[]])
            accounts = FakeAccounts(bridge, script_entry, mounted)
            assert await patched(accounts, ['u1']) == set()
            assert bridge.calls == [
                ('used_slots', {'local_slots': [2, 5], 'uids': ['u1']}),
            ], bridge.calls
            assert calls[-1] == (script_entry, frozenset({'u1'})), calls[-1]

            bridge = FakeBridge([])
            for label, selected in (
                ('empty users', []),
                ('blank uid', ['']),
                ('non-string uid', [3]),
                ('unleased uid', ['u1', 'u9']),
                ('removed mount', []),
            ):
                if label == 'removed mount':
                    accounts = FakeAccounts(
                        bridge, script_entry,
                        {'t1': types.SimpleNamespace(uid='u1'), 't2': None},
                    )
                    await expect_failure(
                        available, label, patched(accounts, ['u2'])
                    )
                else:
                    accounts = FakeAccounts(bridge, script_entry, mounted)
                    await expect_failure(
                        available, label, patched(accounts, selected)
                    )
            assert not bridge.calls, bridge.calls

            accounts = FakeAccounts(FakeBridge([]), None, mounted)
            await expect_failure(
                available, 'missing script entry', patched(accounts, ['u1'])
            )

            patched = install(None)
            await expect_failure(
                unsupported, 'missing callback',
                patched(FakeAccounts(FakeBridge([]), script_entry, mounted), ['u1']),
            )

            for label, returned in (
                ('negative', [-1]),
                ('bool', [True]),
                ('string', '3'),
                ('non-list', 3),
            ):
                patched = install(lambda *_, value=returned: value)
                await expect_failure(
                    available, 'callback ' + label,
                    patched(FakeAccounts(FakeBridge([]), script_entry, mounted), ['u1']),
                )

            for label, merged in (
                ('negative merge', [-1]),
                ('bool merge', [True]),
                ('string merge', ['2']),
                ('non-list merge', {}),
            ):
                patched = install(lambda *_: [1])
                await expect_failure(
                    available, label,
                    patched(FakeAccounts(FakeBridge([merged]), script_entry, mounted), ['u1']),
                )
        finally:
            rpc_bridge.Accounts.used_slots = original

def policy_behavior_checks():
    """Exercise the executable worker side of config projection and constraint enforcement."""
    projection = {'Info': ['RootPath', 'Name'], 'Run': ['UseAdmin', 'Limit']}
    original = {
        'Info': {'RootPath': 'redirected', 'Name': '任务', 'Secret': 'drop'},
        'Run': {'UseAdmin': True, 'Limit': 3, 'Extra': 'drop'},
        'Other': {'Value': 1},
    }
    projected = worker._project_section(original, projection)
    assert projected == {
        'Info': {'RootPath': 'redirected', 'Name': '任务'},
        'Run': {'UseAdmin': True, 'Limit': 3},
    }, projected
    assert original['Info']['Secret'] == 'drop' and original['Run']['Extra'] == 'drop'
    expected = {
        'Info': {'RootPath': 'C:\\Verified Root', 'Name': '任务'},
        'Run': {'UseAdmin': False, 'Limit': 3},
    }
    constrained = worker._apply_script_constraints(
        projected,
        {'script_root': {'group': 'Info', 'field': 'RootPath'},
         'elevation_fields': [{'group': 'Run', 'field': 'UseAdmin'}]},
        '  C:\\Verified Root  ')
    assert constrained == expected, constrained
    assert projected['Run']['UseAdmin'] is True, 'constraints must not mutate projected input'

    malformed = worker._apply_script_constraints(
        {'Info': {'RootPath': 'redirected'}},
        {'script_root': {'group': 'bad-name', 'field': 'RootPath'},
         'elevation_fields': [{'group': 'Run', 'field': 'UseAdmin'}]},
        'C:\\Verified Root')
    assert malformed == {'Info': {'RootPath': 'redirected'}, 'Run': {'UseAdmin': False}}, malformed
    assert worker._project_section({'Info': {'RootPath': 'x'}}, {}) == {}
    assert worker._project_section('not-an-object', projection) == {}


def host_policy_checks():
    """Guard host-side wiring; executable MasHostSchema behavior is covered by MasProfileChecks."""
    root = Path(__file__).resolve().parents[3]
    host = (root / 'winui3/src/Yomori.App/Services/MasRunHost.cs').read_text('utf8')
    gateway = (root / 'winui3/src/Yomori.App/Services/AgentSessionGateway.cs').read_text('utf8')
    script_runner = (root / 'winui3/src/Yomori.App/Services/ScriptRunner.cs').read_text('utf8')
    schema = (root / 'winui3/src/Yomori.App/Services/MasHostSchema.cs').read_text('utf8')
    community_install = (
        root / 'winui3/src/Yomori.App/Services/MasCommunity.Install.cs'
    ).read_text('utf8')
    assert '["yomori_schema_probe"] = true' in community_install
    assert '["script_type"] = "Community"' not in community_install
    assert 'catch (Exception error) when (error is EndOfStreamException || error is IOException)' in community_install
    assert 'mas.community.worker-eof' in community_install
    assert 'mas.community.worker-handshake-timeout' in community_install
    assert 'if (!ProcessHasExited(process)) throw;' in community_install
    assert 'WorkerExitFallback(process)' in community_install
    assert 'MasHostSchema' in host and 'ValidateValue' in schema
    assert 'ValidateValue("script", group, field, value)' in host
    assert 'ValidateValue("user", group, field, value)' in host
    assert 'FilterState(' in host and 'schema.Project(' in host
    assert 'ReservedScriptField' in host
    validate_patch = host[host.index('private void ValidatePatch('):host.index('private static void MergeInto(')]
    assert 'if (ReservedScriptField(group, field))' in validate_patch
    assert validate_patch.index('ReservedScriptField(group, field)') < validate_patch.index(
        'ValidateValue("script", group, field, value)')
    assert 'ValidateValue("user", group, field, value)' in validate_patch
    save_script = host[host.index('private void SaveScriptPatch('):host.index('private void HandleSchema(')]
    assert 'ValidatePatch("script", patch)' in save_script
    assert save_script.index('ValidatePatch("script", patch)') < save_script.index(
        'schema.FilterState(next, "script")')
    handle_schema = host[host.index('private void HandleSchema('):host.index('private static string UserDisplayName(')]
    assert 'schema.FilterState(_scriptPatch, "script")' in handle_schema
    assert 'schema.FilterState(new JsonObject { ["user"] = userPatch }, "user")' in handle_schema
    load_user = host[host.index('private void LoadUserState('):host.index('private void SaveUserState(')]
    assert 'schema.FilterState(new JsonObject { ["user"] = userPatch }, "user")' in load_user
    assert 'FilterFallback(userPatch, "user")' in load_user
    save_user = host[host.index('private void SaveUserPatch('):host.index('private JsonObject RecordHistory(')]
    assert 'ValidatePatch("user", patch)' in save_user
    assert 'schema.FilterState(new JsonObject { ["user"] = next["user"] }, "user")' in save_user
    assert save_user.index('ValidatePatch("user", patch)') < save_user.index('schema.FilterState')
    fallback = host[host.index('private static JsonObject FilterFallback('):host.index('private void LoadScriptPatch(')]
    assert 'SensitiveName(field)' in fallback and 'ReservedScriptField' not in fallback
    assert 'case "patch_script" when uid == _script && _locked:' in host
    projected = host[host.index('private JsonObject ProjectScript()'):host.index('private (JsonObject Snapshot, JsonObject Policy, bool Statistics) BuildUserSnapshot(UserSlot slot)')]
    assert projected.index('_scriptPatch') < projected.index('schema.Project(config, script: true)')
    assert projected.index('schema.Project(config, script: true)') < projected.index('ApplyScriptConstraints(config, schema)')
    constraints = host[host.index('private void ApplyScriptConstraints'):host.index('private static JsonObject ExtractReportPolicy')]
    assert 'schema.ScriptRoot' in constraints and 'schema.ElevationFields' in constraints
    assert '[field] = false' in constraints
    snapshot = host[host.index('private (JsonObject Snapshot, JsonObject Policy, bool Statistics) BuildUserSnapshot(UserSlot slot)'):host.index('private JsonObject SnapshotResult')]
    assert 'schema.Project(merged, script: false)' in snapshot
    history = host[host.index('private JsonObject RecordHistory'):host.index('private object? Dispatch')]
    assert 'HistoryRecordLimit' in history and '["storage_errors"]' in history
    dispatch = gateway[gateway.index('private bool WriteCommandCore'):gateway.index('public bool SupportsAck')]
    assert dispatch.index('_server.SendCommand(') < dispatch.index('previousRound?.Cancel()')
    assert 'ResolveRemoteAssets(targetPackage)' in dispatch
    assert 'DownloadTrustedAssetAsync(plan.PackageName, plan.Runtime' in gateway
    remote_assets = gateway[gateway.index('internal static List<'):gateway.index('private static bool ServiceModuleBelongs')]
    assert 'Queue<MasComponents.Package>' in remote_assets
    assert 'owner.ServicePlugins' in remote_assets
    assert 'MasComponents.FindTarget(service.Package)' in remote_assets
    assert 'dependency.RequiresElevation' in remote_assets
    remote_services = host[host.index('private static JsonArray ResolveRemoteServicePlugins'):
                          host.index('private static bool ServiceModuleBelongs')]
    assert 'main.ServicePlugins' in remote_services
    assert 'Queue<MasComponents.Package>' in remote_services
    assert 'ResolveRemoteServiceDependency(owner, item)' in remote_services
    assert 'MasComponents.FindTarget(item.Package)' in remote_services
    assert 'dependency.RequiresElevation' in remote_services
    assert '? ResolveRemoteServicePlugins(_package)' in host
    assert ': MasServicePlugins.Normalize(MasComponents.ServicePluginsFor(_packageName))' in host
    timeout = script_runner[script_runner.index('private RunOutcome HandleTimeout'):script_runner.index('// ---------------- 进程清理 ----------------')]
    assert 'TimeoutActions.SkipAndContinue when task.MasPlugin != null' in timeout
    assert timeout.index('TimeoutActions.SkipAndContinue when task.MasPlugin != null') < timeout.index('case TimeoutActions.SkipAndContinue:')


def log_redaction_checks():
    raw = io.BytesIO()
    log = worker._SafeLog(raw, max_bytes=4096)
    log.add_secret('super-secret-value')
    log.write('{"password":"hunter2","id":"account-123","token":"abcdef0123456789abcdef0123456789"}\n')
    log.write('password=plain-secret token=abc123 Authorization: Bearer abcdefghijklmnop\n')
    log.write('raw super-secret-value and sk-abcdefghijklmnop\n')
    log.buffer.write(b'buffer token=buffer-secret\n')
    log.flush()
    output = raw.getvalue().decode('utf8')
    for secret in ('hunter2', 'account-123', 'abcdef0123456789abcdef0123456789', 'plain-secret', 'abc123',
                   'abcdefghijklmnop', 'super-secret-value', 'buffer-secret'):
        assert secret not in output, (secret, output)
    assert output.count('***') >= 7, output

    raw = io.BytesIO()
    log = worker._SafeLog(raw, max_bytes=1200)
    for index in range(400):
        log.write(f'line {index} ' + 'x' * 80 + chr(10))
    log.flush()
    data = raw.getvalue()
    assert len(data) <= 1200, len(data)
    assert b'[log truncated]' in data
    log.close()
    assert log.write('after close' + chr(10)) >= 0


async def worker_environment_checks():
    saved_env = os.environ.pop('AUTO_MAS_LOGFLOW_WORKER', None)
    saved_modules = {
        name: module
        for name, module in list(sys.modules.items())
        if name == 'app' or name.startswith('app.')
    }
    for name in saved_modules:
        sys.modules.pop(name, None)

    class ProbeFinder:
        seen = False

        def find_spec(self, fullname, path=None, target=None):
            if fullname != 'app':
                return None
            self.seen = True
            assert os.environ.get('AUTO_MAS_LOGFLOW_WORKER') == '1'
            raise ImportError('worker environment probe')

    finder = ProbeFinder()
    sys.meta_path.insert(0, finder)
    try:
        try:
            await worker.run(Wire(), Path('.'), {})
        except ImportError:
            pass
        else:
            raise AssertionError('worker environment probe did not stop the app import')
        assert finder.seen
    finally:
        sys.meta_path.remove(finder)
        sys.modules.update(saved_modules)
        if saved_env is None:
            os.environ.pop('AUTO_MAS_LOGFLOW_WORKER', None)
        else:
            os.environ['AUTO_MAS_LOGFLOW_WORKER'] = saved_env


async def duplex_pipe_checks():
    if sys.platform != 'win32':
        return
    kernel32 = ct.WinDLL('kernel32', use_last_error=True)
    kernel32.CreateNamedPipeW.argtypes = [
        wt.LPCWSTR, wt.DWORD, wt.DWORD, wt.DWORD,
        wt.DWORD, wt.DWORD, wt.DWORD, ct.c_void_p,
    ]
    kernel32.CreateNamedPipeW.restype = wt.HANDLE
    kernel32.ConnectNamedPipe.argtypes = [wt.HANDLE, ct.c_void_p]
    kernel32.ConnectNamedPipe.restype = wt.BOOL
    kernel32.ReadFile.argtypes = [
        wt.HANDLE, ct.c_void_p, wt.DWORD, ct.POINTER(wt.DWORD), ct.c_void_p,
    ]
    kernel32.ReadFile.restype = wt.BOOL
    kernel32.CloseHandle.argtypes = [wt.HANDLE]
    kernel32.CloseHandle.restype = wt.BOOL

    name = f'YomoriMasWireProbe-{os.getpid()}-{threading.get_ident()}'
    path = '\\\\.\\pipe\\' + name
    server = kernel32.CreateNamedPipeW(path, 3, 8, 1, 65536, 65536, 0, None)
    if not server or server == wt.HANDLE(-1).value:
        raise ct.WinError(ct.get_last_error())
    stream = None
    started = threading.Event()
    reader = None
    try:
        stream = open(path, 'r+b', buffering=0)
        if not kernel32.ConnectNamedPipe(server, None):
            error = ct.get_last_error()
            if error != 535:  # ERROR_PIPE_CONNECTED
                raise ct.WinError(error)

        wire = worker._PipeWire(stream)
        original_read = wire.read

        def marked_read(count):
            started.set()
            return original_read(count)

        wire.read = marked_read
        channel = worker.Channel(wire, Path('.'))
        reader = asyncio.create_task(channel.readexactly(1))
        assert await asyncio.to_thread(started.wait, 2)
        await asyncio.sleep(0.03)  # Keep one read pending, as serve() does.
        payload = frame({'type': 'host_schema', 'version': 1, 'schema': {}})
        await asyncio.wait_for(asyncio.to_thread(channel.write, payload), 2)

        received = bytearray()
        while len(received) < len(payload):
            buffer = ct.create_string_buffer(len(payload) - len(received))
            count = wt.DWORD()
            if not kernel32.ReadFile(server, buffer, len(buffer), ct.byref(count), None):
                raise ct.WinError(ct.get_last_error())
            assert count.value
            received.extend(buffer.raw[:count.value])
        assert bytes(received) == payload
        channel.close()
        await asyncio.wait_for(asyncio.gather(reader, return_exceptions=True), 2)
    finally:
        if reader is not None and not reader.done():
            reader.cancel()
            await asyncio.gather(reader, return_exceptions=True)
        if stream is not None and not stream.closed:
            stream.close()
        kernel32.CloseHandle(server)


async def main():
    await worker_environment_checks()
    policy_behavior_checks()
    host_policy_checks()
    log_redaction_checks()
    setting_sanitization_checks()
    service_plugin_checks()
    await channel_failure_checks()
    component_failure_checks()
    limited_child_error_checks()
    await terminal_and_settlement_checks()
    await request_setting_checks()
    await execution_session_checks()
    await used_slots_hook_checks()
    await duplex_pipe_checks()
    assert worker.parse_options([])['limited'] is False
    assert worker.parse_options(['--mas-package', 'auto-mas-bettergi-adapter', '--limited'])['limited'] is True
    for bad in (['--unknown'], ['--mas-package'], ['--mas-package', 'x', '--mas-module']):
        try:
            worker.parse_options(bad)
        except ValueError:
            pass
        else:
            raise AssertionError(bad)

    # A terminal frame is forwarded once; settlement must be an explicit boolean reply.
    wire = Wire()
    with tempfile.TemporaryDirectory() as folder:
        channel = worker.Channel(wire, Path(folder))
        channel.write(frame({'type': 'ready', 'version': 1, 'token': 't'}))
        assert json.loads(wire.outgoing[0][4:])['type'] == 'ready'

        channel.write(frame({'type': 'terminal', 'code': 'ok', 'message': ''}))
        wire.feed({'type': 'settled', 'ok': True})
        reader = asyncio.create_task(channel.readexactly(1))
        await asyncio.wait_for(channel.drain(), 1)
        assert channel.terminal and channel.result == 0
        reader.cancel()
        await asyncio.gather(reader, return_exceptions=True)
        try:
            channel.write(frame({'type': 'terminal', 'code': 'ok', 'message': ''}))
        except ValueError:
            pass
        else:
            raise AssertionError('duplicate terminal accepted')
        channel.close()

        wire2 = Wire()
        channel2 = worker.Channel(wire2, Path(folder))
        channel2.write(frame({'type': 'terminal', 'code': 'ok', 'message': ''}))
        wire2.feed({'type': 'settled'})
        reader2 = asyncio.create_task(channel2.readexactly(1))
        await asyncio.wait_for(channel2.drain(), 1)
        try:
            await reader2
        except ValueError:
            pass
        else:
            raise AssertionError('invalid settlement accepted')
        assert channel2.result == 1
        channel2.close()

    # Component path validation accepts only validated package/module/digest triples.
    old_home = worker.HOME
    with tempfile.TemporaryDirectory() as scratch:
        root = Path(scratch)
        hash_value = 'a' * 64
        home = root / 'mas-runtime' / hash_value
        plugin = root / 'auto-mas-probe-adapter' / hash_value
        (plugin / 'src' / 'probe_adapter').mkdir(parents=True)
        home.mkdir(parents=True)
        (plugin / 'src' / 'probe_adapter' / '__init__.py').write_text('', 'utf8')
        worker.HOME = home
        try:
            module, path = worker._verify_component(
                {'module': 'probe_adapter', 'plugin_hash': hash_value, 'plugin_package': 'auto-mas-probe-adapter'}, {})
            assert module == 'probe_adapter' and path == (plugin / 'src').resolve()
            for request, options in (
                ({'module': '../probe_adapter', 'plugin_hash': hash_value}, {}),
                ({'module': 'probe_adapter', 'plugin_hash': 'x'}, {}),
                ({'module': 'probe_adapter', 'plugin_hash': hash_value, 'plugin_package': 'other'}, {}),
                ({'module': 'probe_adapter', 'plugin_hash': hash_value}, {'--mas-package': 'auto-mas-other-adapter'}),
                ({'module': 'probe_adapter', 'plugin_hash': hash_value}, {'--mas-runtime': 'b' * 64}),
            ):
                try:
                    worker._verify_component(dict(request), options)
                except (ValueError, FileNotFoundError):
                    pass
                else:
                    raise AssertionError((request, options))
        finally:
            worker.HOME = old_home

    # Drive run() through an in-memory worker_entry stand-in: handshake order, request
    # validation and settlement result must all be enforced before any adapter import.
    old_home = worker.HOME
    with tempfile.TemporaryDirectory() as scratch:
        root = Path(scratch)
        hash_value = 'a' * 64
        home = root / 'mas-runtime' / hash_value
        package = root / 'auto-mas-probe-adapter' / hash_value
        (package / 'src' / 'probe_adapter').mkdir(parents=True)
        service_hash = 'c' * 64
        service_package = root / 'auto-mas-probe-service' / service_hash
        (service_package / 'src').mkdir(parents=True)
        (service_package / 'src' / 'probe_service.py').write_text(
            'class Service:\n    pass\n', 'utf8')
        (service_package / '.ready').write_text(service_hash, 'utf8')
        home.mkdir(parents=True)
        (package / 'src' / 'probe_adapter' / '__init__.py').write_text('', 'utf8')
        worker.HOME = home
        try:
            app = types.ModuleType('app')
            session = types.ModuleType('app.execution_session')
            protocol = types.ModuleType('app.execution_session.protocol')
            worker_entry = types.ModuleType('app.execution_session.worker_entry')
            protocol.VERSION = 1
            protocol.encode = frame

            async def receive(reader):
                header = await reader.readexactly(4)
                size = int.from_bytes(header, 'big')
                return json.loads(await reader.readexactly(size))

            protocol.receive = receive

            class Bridge:
                def __init__(self, reader, writer):
                    self.reader, self.writer = reader, writer

            served = []

            async def serve(request, bridge):
                served.append(json.loads(json.dumps(request)))
                reader = asyncio.create_task(receive(bridge.reader))
                bridge.writer.write(frame({'type': 'terminal', 'code': 'ok', 'message': ''}))
                try:
                    await bridge.writer.drain()
                finally:
                    reader.cancel()
                    await asyncio.gather(reader, return_exceptions=True)

            worker_entry.Bridge = Bridge
            worker_entry.serve = serve
            session.protocol, session.worker_entry = protocol, worker_entry
            app.execution_session = session
            saved = {name: sys.modules.get(name) for name in ('app', 'app.execution_session',
                'app.execution_session.protocol', 'app.execution_session.worker_entry')}
            sys.modules.update({'app': app, 'app.execution_session': session,
                'app.execution_session.protocol': protocol, 'app.execution_session.worker_entry': worker_entry})
            try:
                def wire_for(settle_ok=True, hello=None, request=None):
                    wire = Wire()
                    wire.feed(hello if hello is not None else {'type': 'hello', 'version': 1, 'token': 'token'})
                    wire.feed(request if request is not None else {'type': 'run', 'module': 'probe_adapter',
                        'plugin_hash': hash_value, 'plugin_package': 'auto-mas-probe-adapter',
                        'session_kind': 'main',
                        'tree': {'info': {'execution_session': {'kind': 'main'}}}})
                    result = {}

                    def write(data):
                        result['data'] = bytes(data)
                        wire.outgoing.append(bytes(data))
                        incoming = json.loads(data[4:])
                        if incoming['type'] == 'terminal':
                            wire.feed({'type': 'settled', 'ok': settle_ok})
                        return len(data)

                    wire.write = write
                    return wire

                async def drive(wire, options=None):
                    with tempfile.TemporaryDirectory() as work:
                        return await worker.run(wire, Path(work), options)

                wire = wire_for(settle_ok=True)
                assert await drive(wire) == 0
                assert json.loads(wire.outgoing[1][4:])['type'] == 'terminal'

                # The six-field service metadata is validated to resolve the trusted
                # package; only the cleaned four-field projection reaches serve().
                requested_services = [{
                    'name': 'probe.greeting.v1',
                    'module': 'probe_service:Service',
                    'phase': 'before',
                    'config': {'Greeting': 'hello'},
                    'plugin_package': 'auto-mas-probe-service',
                    'plugin_hash': service_hash,
                }]
                expected_services = [{
                    'name': 'probe.greeting.v1',
                    'module': 'probe_service:Service',
                    'phase': 'before',
                    'config': {'Greeting': 'hello'},
                }]
                service_wire = wire_for(request={
                    'type': 'run', 'module': 'probe_adapter',
                    'plugin_hash': hash_value, 'plugin_package': 'auto-mas-probe-adapter',
                    'session_kind': 'main',
                    'service_plugins': requested_services,
                    'tree': {'info': {'execution_session': {'kind': 'main'}}},
                })
                served.clear()
                assert await drive(service_wire) == 0
                assert served and served[-1]['service_plugins'] == expected_services, served
                expected_service_root = (service_package / 'src').resolve()
                assert any(Path(root_path).resolve() == expected_service_root
                           for root_path in served[-1]['import_roots']), served[-1]['import_roots']
                assert await drive(wire_for(settle_ok=False)) == 1
                for bad_hello in ({'type': 'hello', 'version': 2, 'token': 'token'},
                                  {'type': 'hello', 'version': 1, 'token': ''}):
                    try:
                        await drive(wire_for(hello=bad_hello))
                    except ValueError:
                        pass
                    else:
                        raise AssertionError(bad_hello)
                try:
                    await drive(wire_for(request={'type': 'terminal'}))
                except ValueError:
                    pass
                else:
                    raise AssertionError('out-of-order request accepted')
                for bad_token in (None, 123, '', 'a' * 129, 'bad token\n'):
                    try:
                        await drive(wire_for(hello={'type': 'hello', 'version': 1, 'token': bad_token}))
                    except ValueError:
                        pass
                    else:
                        raise AssertionError(('bad token accepted', bad_token))
                for bad_request in (
                    {'type': 'hello'},
                    {'type': 'run'},
                    {'type': 'run', 'module': '../bad', 'plugin_hash': hash_value},
                    {'type': 'run', 'module': 'probe_adapter', 'plugin_hash': 'x'},
                ):
                    wire = wire_for(request=bad_request)
                    try:
                        await drive(wire)
                    except (ValueError, FileNotFoundError):
                        pass
                    else:
                        raise AssertionError(('bad request accepted', bad_request))
                    assert len(wire.outgoing) == 1, (bad_request, wire.outgoing)
                    assert json.loads(wire.outgoing[0][4:])['type'] == 'ready'

                # The community schema probe must import the plugin with the same
                # roots/cwd as execute(), derive script_type from plugin_cls, emit
                # host_schema, and stop before serve() runs business validation.
                plugin_init = package / 'src' / 'probe_adapter' / '__init__.py'
                plugin_init.write_text(
                    'import dataclasses\n'
                    '@dataclasses.dataclass\n'
                    'class Decl:\n'
                    '    expander_class: object = object\n'
                    '    script_type: object = None\n'
                    '    user_type: object = None\n'
                    '    plan_type: object = None\n'
                    '    execution_session_used_slots: object = None\n'
                    'class Plugin:\n'
                    "    script_type_key = 'MaaEnd'\n"
                    '    decl = Decl()\n'
                    'PLUGIN = Plugin\n',
                    'utf8',
                )
                probe_home = root / 'MAS' / 'mas-runtime' / hash_value
                probe_home.mkdir(parents=True)
                community_root = root / 'MAS-Community'
                community_root.mkdir()
                env_site = root / 'env-site'
                env_site.mkdir()
                saved_verify_community = worker._verify_community_component
                saved_describe = worker._describe_entry
                saved_install_hooks = worker._install_host_hooks
                saved_probe_cwd = os.getcwd()
                saved_probe_path = list(sys.path)
                saved_import_plugin = getattr(worker_entry, '_import_plugin_class', None)
                had_import_plugin = hasattr(worker_entry, '_import_plugin_class')
                sys.modules.pop('probe_adapter', None)
                try:
                    def verify_community(request, options, with_environment=False):
                        request.pop('plugin_hash', None)
                        request.pop('plugin_package', None)
                        return (
                            'probe_adapter',
                            (package / 'src').resolve(),
                            env_site.resolve(),
                            {
                                'package': 'auto-mas-probe-adapter',
                                'module': 'probe_adapter',
                                'runtime_hash': hash_value,
                            },
                        )

                    worker._verify_community_component = verify_community
                    worker._describe_entry = lambda cls, project_script, project_user: {
                        'projection': {'script': {}, 'user': {}},
                        'writeback': {},
                        'root': None,
                        'elevation': [],
                        'identity': [],
                        'secret': [],
                    }
                    captured_requests = []
                    worker._install_host_hooks = (
                        lambda plugin_cls, decl, request: captured_requests.append(request)
                    )
                    worker.HOME = probe_home

                    def import_plugin_class(spec):
                        module_name, _, class_name = spec.partition(':')
                        imported = importlib.import_module(module_name)
                        return getattr(imported, class_name or 'PLUGIN')

                    worker_entry._import_plugin_class = import_plugin_class
                    probe_wire = wire_for(request={
                        'type': 'run',
                        'yomori_schema_probe': True,
                        'module': 'probe_adapter',
                        'plugin_hash': hash_value,
                        'plugin_package': 'auto-mas-probe-adapter',
                        'session_kind': 'local_user',
                        'service_plugins': [],
                        'global_statistics': False,
                        'setting': {},
                        'proxy': None,
                        'plans': {},
                        'game': None,
                        'config': {},
                        'yomori_script_root': '',
                        'tree': {
                            'task': 'probe-task',
                            'task_info': {'name': '声明读取', 'mode': 'AutoProxy'},
                            'script': 'probe-script',
                            'queued': False,
                            'info': {
                                'script_id': 'probe-script-id',
                                'script_type': 'Community',
                                'name': '声明读取',
                                'execution_session': {
                                    'kind': 'local_user',
                                    'channel_id': 'local',
                                },
                            },
                            'users': {},
                        },
                    })
                    served_before = len(served)
                    assert await drive(probe_wire, {'community': True}) == 0
                    assert len(served) == served_before, 'schema probe entered serve()'
                    assert len(probe_wire.outgoing) == 2, probe_wire.outgoing
                    assert json.loads(probe_wire.outgoing[0][4:])['type'] == 'ready'
                    schema_frame = json.loads(probe_wire.outgoing[1][4:])
                    assert schema_frame['type'] == 'host_schema', schema_frame
                    assert schema_frame['schema']['script_type'] == 'MaaEnd', schema_frame
                    assert captured_requests, 'schema probe did not build plugin schema'
                    assert captured_requests[-1]['tree']['info']['script_type'] == 'MaaEnd'
                    imported_file = Path(sys.modules['probe_adapter'].__file__).resolve()
                    imported_file.relative_to((package / 'src').resolve())
                    assert os.getcwd() == saved_probe_cwd, os.getcwd()
                    assert sys.path == saved_probe_path, sys.path
                finally:
                    worker._verify_community_component = saved_verify_community
                    worker._describe_entry = saved_describe
                    worker._install_host_hooks = saved_install_hooks
                    worker.HOME = home
                    sys.path[:] = saved_probe_path
                    os.chdir(saved_probe_cwd)
                    sys.modules.pop('probe_adapter', None)
                    if had_import_plugin:
                        worker_entry._import_plugin_class = saved_import_plugin
                    elif hasattr(worker_entry, '_import_plugin_class'):
                        delattr(worker_entry, '_import_plugin_class')
            finally:
                for name, value in saved.items():
                    if value is None:
                        sys.modules.pop(name, None)
                    else:
                        sys.modules[name] = value
        finally:
            worker.HOME = old_home
    print('worker protocol checks passed')


if __name__ == '__main__':
    asyncio.run(main())
