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
    policy_behavior_checks()
    host_policy_checks()
    log_redaction_checks()
    await channel_failure_checks()
    component_failure_checks()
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
