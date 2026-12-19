"""Pure-Python protocol checks for yomori_worker; no MAS runtime packages required."""
import asyncio
import io
import json
from pathlib import Path
import sys
import tempfile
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

def host_policy_checks():
    """Guard the host-side invariants that cannot be executed without building the WinUI app."""
    root = Path(__file__).resolve().parents[3]
    host = (root / 'winui3/src/Yomori.App/Services/MasRunHost.cs').read_text('utf8')
    gateway = (root / 'winui3/src/Yomori.App/Services/AgentSessionGateway.cs').read_text('utf8')
    script_runner = (root / 'winui3/src/Yomori.App/Services/ScriptRunner.cs').read_text('utf8')
    assert 'AllowedUserValue' in host and 'ReservedScriptField' in host
    assert 'case "patch_script" when uid == _script && _locked:' in host
    projected = host[host.index('private JsonObject ProjectScript()'):host.index('private JsonObject UserSnapshot()')]
    assert projected.index('_state["script"]') < projected.index('["RootPath"]')
    assert projected.index('_state["script"]') < projected.index('["UseAdmin"] = false')
    history = host[host.index('private JsonObject RecordHistory'):host.index('private object? Dispatch')]
    assert 'HistoryRecordLimit' in history and '["storage_errors"]' in history
    dispatch = gateway[gateway.index('private bool WriteCommandCore'):gateway.index('public bool SupportsAck')]
    assert dispatch.index('_server.SendCommand(') < dispatch.index('previousRound?.Cancel()')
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


async def main():
    host_policy_checks()
    log_redaction_checks()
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

            async def serve(request, bridge):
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
                        'plugin_hash': hash_value, 'plugin_package': 'auto-mas-probe-adapter'})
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

                async def drive(wire):
                    with tempfile.TemporaryDirectory() as work:
                        return await worker.run(wire, Path(work))

                wire = wire_for(settle_ok=True)
                assert await drive(wire) == 0
                assert json.loads(wire.outgoing[1][4:])['type'] == 'terminal'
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
