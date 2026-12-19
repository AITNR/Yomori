"""Private runtime entry. Privileged parent never imports third-party adapters."""
import asyncio
import ctypes as ct
from ctypes import wintypes as wt
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time

HOME = Path(sys.executable).resolve().parent
_PIPE = re.compile(r'YomoriMas_[0-9a-f]{32}')
_PACKAGE = re.compile(r'auto-mas-[a-z0-9][a-z0-9-]{0,80}')
_MODULE = re.compile(r'[a-z_][a-z0-9_]{0,63}')
_DIGEST = re.compile(r'[a-f0-9]{64}')


def _valid_token(value):
    return isinstance(value, str) and 0 < len(value) <= 128 and all(32 <= ord(ch) < 127 for ch in value)
_MAX_FRAME = 32 * 1024 * 1024


def parse_options(args):
    options = {'limited': False}
    index = 0
    while index < len(args):
        name = args[index]
        if name == '--limited':
            options['limited'] = True
            index += 1
        elif name in ('--mas-package', '--mas-module', '--mas-hash', '--mas-runtime') and index + 1 < len(args):
            options[name] = args[index + 1]
            index += 2
        else:
            raise ValueError('unexpected worker argument')
    return options


def limited_child(pipe, extra):
    # Only the linked, non-elevated token of this same interactive account is allowed.
    import win32api
    import win32con
    import win32security
    import win32job
    import win32event
    import win32process
    if not ct.windll.shell32.IsUserAnAdmin():
        return None
    token = win32security.OpenProcessToken(win32api.GetCurrentProcess(), win32con.TOKEN_QUERY)
    adv = ct.WinDLL('advapi32', use_last_error=True)
    linked = wt.HANDLE()
    returned = wt.DWORD()
    if not adv.GetTokenInformation(wt.HANDLE(int(token)), 19, ct.byref(linked), ct.sizeof(linked), ct.byref(returned)):
        raise ct.WinError(ct.get_last_error())

    class Startup(ct.Structure):
        _fields_ = [('cb', wt.DWORD), ('reserved', wt.LPWSTR), ('desktop', wt.LPWSTR),
                    ('title', wt.LPWSTR), ('values', wt.DWORD * 8), ('show', wt.WORD),
                    ('size', wt.WORD), ('extra', wt.LPVOID), ('handles', wt.HANDLE * 3)]

    class Process(ct.Structure):
        _fields_ = [('process', wt.HANDLE), ('thread', wt.HANDLE), ('pid', wt.DWORD), ('tid', wt.DWORD)]

    si = Startup()
    si.cb = ct.sizeof(si)
    pi = Process()
    args = [sys.executable, '-I', '-B', '-X', 'utf8', '-m', 'yomori_worker', pipe, *extra, '--limited']
    cmd = ct.create_unicode_buffer(subprocess.list2cmdline(args))
    job = win32job.CreateJobObject(None, None)
    info = win32job.QueryInformationJobObject(job, win32job.JobObjectExtendedLimitInformation)
    info['BasicLimitInformation']['LimitFlags'] |= win32job.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    win32job.SetInformationJobObject(job, win32job.JobObjectExtendedLimitInformation, info)
    try:
        if not adv.CreateProcessWithTokenW(linked, 0, sys.executable, cmd, 0x08000004, None,
                                            str(HOME), ct.byref(si), ct.byref(pi)):
            raise ct.WinError(ct.get_last_error())
        try:
            win32job.AssignProcessToJobObject(job, pi.process)
            win32process.ResumeThread(pi.thread)
            win32event.WaitForSingleObject(pi.process, win32event.INFINITE)
            return win32process.GetExitCodeProcess(pi.process)
        except BaseException:
            win32api.TerminateProcess(pi.process, 1)
            raise
        finally:
            win32api.CloseHandle(pi.thread)
            win32api.CloseHandle(pi.process)
    finally:
        win32api.CloseHandle(linked.value)
        job.Close()


class Channel:
    def __init__(self, wire, work):
        self.wire = wire
        self.work = work
        self.result = 1
        self.terminal = False
        self.terminal_sent = False
        self.settled = asyncio.Event()
        self.buffer = b''

    async def readexactly(self, count):
        if not self.buffer:
            header = await self.read_bytes(4)
            size = int.from_bytes(header, 'big')
            if not 0 < size <= _MAX_FRAME:
                raise ValueError('invalid MAS frame size')
            body = await self.read_bytes(size)
            if self.terminal:
                try:
                    reply = json.loads(body)
                except Exception as error:
                    raise ValueError('invalid settlement frame') from error
                if not isinstance(reply, dict) or reply.get('type') != 'settled' or not isinstance(reply.get('ok'), bool):
                    self.settled.set()
                    raise ValueError('invalid settlement frame')
                self.result = 0 if reply['ok'] else 1
                self.settled.set()
                await asyncio.Future()  # serve() cancels this reader after outbox.join()
            self.buffer = header + body
        data, self.buffer = self.buffer[:count], self.buffer[count:]
        return data

    async def read_bytes(self, count):
        data = bytearray()
        while len(data) < count:
            chunk = await asyncio.get_running_loop().run_in_executor(None, self.wire.read, count - len(data))
            if not chunk:
                raise EOFError
            data.extend(chunk)
        return bytes(data)

    def write(self, data):
        if len(data) < 4 or len(data) - 4 > _MAX_FRAME:
            raise ValueError('invalid MAS frame size')
        try:
            body = json.loads(data[4:])
        except Exception as error:
            raise ValueError('invalid MAS output frame') from error
        if not isinstance(body, dict) or not isinstance(body.get('type'), str):
            raise ValueError('invalid MAS output frame')
        is_terminal = body['type'] == 'terminal'
        if is_terminal:
            if self.terminal_sent:
                raise ValueError('duplicate MAS terminal frame')
            self.terminal_sent = True
            self.terminal = True
        try:
            while data:
                n = self.wire.write(data)
                if not n:
                    raise EOFError
                data = data[n:]
        except OSError as error:
            raise EOFError from error

    async def drain(self):
        self.wire.flush()
        if self.terminal:
            try:
                await asyncio.wait_for(self.settled.wait(), 15)
            except asyncio.TimeoutError as error:
                raise EOFError('host did not settle terminal frame') from error

    def close(self):
        try:
            self.wire.close()
        except OSError:
            pass


def _within(path, root):
    try:
        path.relative_to(root)
        return True
    except ValueError:
        return False


def _verify_component(request, options):
    module = request.get('module')
    if not isinstance(module, str) or not _MODULE.fullmatch(module):
        raise ValueError('bad adapter module')
    digest = request.pop('plugin_hash', None)
    if not isinstance(digest, str) or not _DIGEST.fullmatch(digest):
        raise ValueError('bad plugin version')
    package = request.pop('plugin_package', None)
    if package is None:
        package = 'auto-mas-' + module.replace('_', '-')
    if not isinstance(package, str) or not _PACKAGE.fullmatch(package):
        raise ValueError('bad plugin package')
    if options.get('--mas-package') not in (None, package) or \
            options.get('--mas-module') not in (None, module) or \
            options.get('--mas-hash') not in (None, digest):
        raise ValueError('worker launch metadata mismatch')
    if '--mas-runtime' in options:
        runtime_option = options['--mas-runtime']
        if not isinstance(runtime_option, str) or not _DIGEST.fullmatch(runtime_option):
            raise ValueError('worker launch metadata mismatch')
        if _DIGEST.fullmatch(HOME.name) and runtime_option != HOME.name:
            raise ValueError('worker launch metadata mismatch')
    root = HOME.parent.parent.resolve()
    package_root = (root / package / digest).resolve()
    plugin = (package_root / 'src').resolve()
    if not _within(package_root, root) or not _within(plugin, root):
        raise ValueError('bad plugin path')
    if not (plugin / module / '__init__.py').is_file():
        raise FileNotFoundError(package)
    marker = package_root / '.ready'
    if marker.is_file() and marker.read_text('utf8').strip() != digest:
        raise ValueError('bad plugin marker')
    runtime_marker = HOME / '.ready'
    home_digest = HOME.name
    if runtime_marker.is_file() and _DIGEST.fullmatch(home_digest) and runtime_marker.read_text('utf8').strip() != home_digest:
        raise ValueError('bad runtime marker')
    return module, plugin


async def run(wire, work, options=None, log=None):
    from app.execution_session.protocol import VERSION, encode, receive
    from app.execution_session.worker_entry import serve, Bridge
    options = options or {}
    channel = Channel(wire, work)
    hello = await receive(channel)
    if hello.get('type') != 'hello' or hello.get('version') != VERSION:
        raise ValueError('protocol mismatch')
    token = hello.get('token')
    if not _valid_token(token):
        raise ValueError('invalid handshake token')
    channel.write(encode(dict(type='ready', token=token, version=VERSION, pid=os.getpid())))
    request = await receive(channel)
    if request.get('type') != 'run':
        raise ValueError('missing run request')
    if log is not None:
        log.add_secrets_from(request)
    module, plugin = _verify_component(request, options)
    request['module'] = module
    request['import_roots'] = [str(plugin), *sys.path]
    request['paths'] = dict(source_root=str(HOME), work_path=str(work), data_path=str(work / 'data'), cwd=str(work))
    (work / 'data').mkdir(exist_ok=True)
    await serve(request, Bridge(channel, channel))
    return channel.result


_safe_secret_key = r'(?:password|passwd|pwd|token|secret|cookie|authorization|credential|api[_-]?key|session[_-]?token)'
_quoted_secret = re.compile(
    r'(?i)((?:["\']?(?:' + _safe_secret_key + r'|id)["\']?)\s*[:=]\s*)(["\'])(.*?)\2')
_unquoted_secret = re.compile(
    r'(?i)((?:' + _safe_secret_key + r')\s*[:=]\s*)(?!["\']|Bearer\b)([^\s,;]+)')
_bearer_secret = re.compile(r'(?i)(Bearer\s+)[A-Za-z0-9._~+/=-]{8,}')
_hex_token = re.compile(r'\b[0-9a-fA-F]{32}\b')
_prefixed_secret = re.compile(r'(?i)\b(?:sk|ghp|github_pat|xox[baprs])[-_][A-Za-z0-9_-]{12,}\b')


class _SafeBinaryLog:
    def __init__(self, owner):
        self._owner = owner

    def write(self, data):
        return self._owner.write(data)

    def flush(self):
        self._owner.flush()

    def close(self):
        pass


class _SafeLog:
    """Bounded, redacted writer for third-party stdout/stderr inside the Worker."""

    encoding = 'utf-8'
    errors = 'replace'

    def __init__(self, raw, max_bytes=2 * 1024 * 1024):
        self._raw = raw
        self._max_bytes = max_bytes
        self._written = 0
        self._buffer = ''
        self._secrets = []
        self._truncated = False
        self._closed = False
        self.buffer = _SafeBinaryLog(self)

    def isatty(self):
        return False

    def writable(self):
        return True

    def add_secret(self, value):
        if isinstance(value, str) and len(value) >= 3 and value not in self._secrets:
            self._secrets.append(value)
            self._secrets.sort(key=len, reverse=True)
            self._secrets = self._secrets[:32]

    def add_secrets_from(self, node, depth=0):
        if depth > 8:
            return
        if isinstance(node, dict):
            for key, value in node.items():
                name = str(key).lower()
                if name in ('password', 'passwd', 'pwd', 'token', 'secret', 'cookie', 'id'):
                    if isinstance(value, str):
                        self.add_secret(value)
                else:
                    self.add_secrets_from(value, depth + 1)
        elif isinstance(node, (list, tuple)):
            for value in node:
                self.add_secrets_from(value, depth + 1)

    def _redact(self, text):
        for secret in self._secrets:
            text = text.replace(secret, '***')
        text = _quoted_secret.sub(lambda m: m.group(1) + m.group(2) + '***' + m.group(2), text)
        text = _bearer_secret.sub(lambda m: m.group(1) + '***', text)
        text = _unquoted_secret.sub(lambda m: m.group(1) + '***', text)
        text = _prefixed_secret.sub('***', text)
        return _hex_token.sub('***', text)

    def _emit(self, text):
        if self._truncated:
            return
        text = self._redact(text)
        if len(text) > 4000:
            text = text[:4000] + '...[truncated]\n'
        data = text.encode('utf-8', 'replace')
        remaining = self._max_bytes - self._written
        if len(data) > remaining:
            marker = b'\n[log truncated]\n'
            room = max(0, remaining - len(marker))
            if room:
                self._raw.write(data[:room])
                self._written += room
            if remaining > room:
                self._raw.write(marker[:remaining - room])
                self._written += min(len(marker), remaining - room)
            self._truncated = True
            try:
                self._raw.flush()
            except OSError:
                pass
            return
        self._raw.write(data)
        self._written += len(data)

    def write(self, data):
        if self._closed:
            return len(data) if not isinstance(data, str) else len(data)
        if isinstance(data, (bytes, bytearray)):
            text = bytes(data).decode('utf-8', 'replace')
            size = len(data)
        else:
            text = str(data)
            size = len(text)
        self._buffer += text
        while '\n' in self._buffer:
            line, self._buffer = self._buffer.split('\n', 1)
            self._emit(line + '\n')
        if len(self._buffer) > 16384:
            part, self._buffer = self._buffer, ''
            self._emit(part)
        return size

    def flush(self):
        if self._buffer and not self._closed:
            part, self._buffer = self._buffer, ''
            self._emit(part)
        try:
            self._raw.flush()
        except (OSError, ValueError):
            pass

    def close(self):
        if self._closed:
            return
        self.flush()
        self._closed = True
        try:
            self._raw.close()
        except (OSError, ValueError):
            pass


def _log_file():
    stamp = time.strftime('%Y%m%d-%H%M%S')
    base = os.environ.get('LOCALAPPDATA')
    try:
        directory = Path(base) / 'Yomori' / 'MAS' / 'logs' if base else Path(tempfile.gettempdir()) / 'Yomori-MAS-logs'
        directory.mkdir(parents=True, exist_ok=True)
        try:
            os.chmod(directory, 0o700)
        except OSError:
            pass
        path = directory / f'worker-{os.getpid()}-{stamp}.log'
        fd = os.open(str(path), os.O_WRONLY | os.O_CREAT | os.O_APPEND, 0o600)
        return os.fdopen(fd, 'ab', buffering=0)
    except OSError:
        return open(os.devnull, 'ab', buffering=0)


def main():
    if len(sys.argv) < 2:
        return 2
    pipe = sys.argv[1]
    if not _PIPE.fullmatch(pipe):
        return 2
    try:
        options = parse_options(sys.argv[2:])
    except ValueError:
        return 2
    if not options['limited'] and ct.windll.shell32.IsUserAnAdmin():
        # The elevated agent only spawns the linked ordinary-token Worker; the Worker itself
        # never imports third-party adapters with administrator rights.
        extra = []
        for name in ('--mas-package', '--mas-module', '--mas-hash', '--mas-runtime'):
            if name in options:
                extra.extend((name, options[name]))
        return limited_child(pipe, extra)
    if not options['limited'] and ct.windll.shell32.IsUserAnAdmin():
        return 3
    with tempfile.TemporaryDirectory(prefix='YomoriMas-', ignore_cleanup_errors=True) as folder:
        stream = None
        safe = None
        try:
            stream = _log_file()
            safe = _SafeLog(stream)
            sys.stdout = safe
            sys.stderr = safe
            with open('\\\\.\\pipe\\' + pipe, 'r+b', buffering=0) as wire:
                return asyncio.run(run(wire, Path(folder), options, log=safe))
        except BaseException as error:
            # Do not let a Python traceback become the protocol stream.
            try:
                print(f'worker failed: {type(error).__name__}', file=safe or stream or sys.stderr)
            except Exception:
                pass
            raise
        finally:
            os.chdir(HOME)
            try:
                if safe is not None:
                    safe.close()
                elif stream is not None:
                    stream.close()
            except Exception:
                pass


if __name__ == '__main__':
    sys.exit(main())
