"""Private runtime entry. Privileged parent never imports third-party adapters."""
import asyncio
import ctypes as ct
from ctypes import wintypes as wt
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import tempfile
import threading
import time
from urllib.parse import urlsplit

from yomori_worker_runtime import (
    execution_session_spec,
    normalize_slot_indexes,
    validate_session_envelope,
    verify_loaded_plugin_class,
)
from yomori_admin import (
    authorize_execution,
    install_launch_guard,
    verify_script_type,
    verify_service_plan,
)

HOME = Path(sys.executable).resolve().parent
_PIPE = re.compile(r'YomoriMas_[0-9a-f]{32}')
_PACKAGE = re.compile(r'auto-mas-[a-z0-9][a-z0-9-]{0,80}')
_COMMUNITY_PACKAGE = re.compile(r'[a-z0-9](?:[a-z0-9-]{0,158}[a-z0-9])?')
_COMMUNITY_ROOT_NAME = 'MAS-Community'
_COMMUNITY_MANAGEMENT = frozenset(('.ready', '.files', '.component.json'))
_COMMUNITY_MAX_FILES = 20000
_COMMUNITY_MAX_SEAL_BYTES = 16 * 1024 * 1024
_COMMUNITY_MAX_REGISTRY_BYTES = 1024 * 1024
_FILE_ATTRIBUTE_REPARSE_POINT = 0x400
_MODULE = re.compile(r'[a-z_][a-z0-9_]{0,63}')
_DIGEST = re.compile(r'[a-f0-9]{64}')
_TERMINAL_CODES = frozenset(('ok', 'error', 'cancelled', 'fluxdown_cancel_unconfirmed'))
_MODULE_PATH = re.compile(
    r'[A-Za-z_][A-Za-z0-9_]{0,63}(?:\.[A-Za-z_][A-Za-z0-9_]{0,63}){0,7}')
_CLASS_NAME = re.compile(r'[A-Za-z_][A-Za-z0-9_]{0,63}')
_SERVICE_SPEC = re.compile(_MODULE_PATH.pattern + r':(' + _CLASS_NAME.pattern + r')')
_MAX_SERVICE_PLUGINS = 64
_SERVICE_PLUGIN_KEYS = frozenset((
    'name', 'module', 'phase', 'config', 'plugin_package', 'plugin_hash',
))
_SETTING_SOURCE_GROUPS = frozenset(('Notify', 'notify', 'custom_webhooks', 'Notify_CustomWebhooks'))
_GLOBAL_NOTIFY_BOOLS = frozenset(('IfSendStatistic', 'IfSendSixStar', 'IfPushPlyer'))
_GLOBAL_NOTIFY_RESULT_TIMES = frozenset(('不推送', '任何时刻', '仅失败时'))
_PROXY_URL_SCHEMES = ('http://', 'https://', 'socks5://', 'socks5h://', 'socks4://')
_SECRET_KEY = re.compile(
    r'(?i)(?:password|passwd|pwd|token|secret|cookie|authorization|credential'
    r'|api[_-]?key|access[_-]?key|private[_-]?key|cdk|webhook|key$)')
_LOG_SECRET_EXTRA = re.compile(r'(?i)(?:cdk|webhook|session[_-]?id)')
_LOG_SECRET_KEYS = frozenset(('id', 'uid', 'user_id', 'account_id', 'accountid', 'key'))


def _is_secret_key(name):
    if not isinstance(name, str) or not name.strip():
        return False
    lower = name.strip().lower()
    if lower in _LOG_SECRET_KEYS:
        return True
    return _SECRET_KEY.search(name) is not None or _LOG_SECRET_EXTRA.search(name) is not None


def _valid_token(value):
    return isinstance(value, str) and 0 < len(value) <= 128 and all(32 <= ord(ch) < 127 for ch in value)
_MAX_FRAME = 32 * 1024 * 1024
_PIPE_CLOSED_ERRORS = frozenset((6, 109, 232, 233))
_LIMITED_CHILD_BOOTSTRAP = (
    "import os,runpy,sys;"
    "p=sys.argv.pop(1);"
    "f=open(p,'a',encoding='utf-8',errors='replace');"
    "sys.stdout=f;sys.stderr=f;"
    "sys.path.insert(0,os.getcwd());"
    "runpy.run_module('yomori_worker',run_name='__main__')"
)


class _PipeWire:
    """Non-blocking reads over the Worker's synchronous duplex named pipe.

    A synchronous ReadFile waiting for input on a duplex named pipe can prevent
    a simultaneous WriteFile on the same handle from making progress. The
    protocol keeps one reader pending while the main thread sends frames, so
    wait with PeekNamedPipe and issue ReadFile only after bytes are available.
    """

    def __init__(self, stream):
        import msvcrt
        self.stream = stream
        self.handle = msvcrt.get_osfhandle(stream.fileno())
        self.closed = threading.Event()
        self.kernel32 = ct.WinDLL('kernel32', use_last_error=True)
        self.kernel32.PeekNamedPipe.argtypes = [
            wt.HANDLE, wt.LPVOID, wt.DWORD, wt.LPVOID,
            ct.POINTER(wt.DWORD), ct.POINTER(wt.DWORD),
        ]
        self.kernel32.PeekNamedPipe.restype = wt.BOOL

    def read(self, count):
        if count <= 0:
            return b''
        available = wt.DWORD()
        while not self.closed.is_set():
            if self.kernel32.PeekNamedPipe(
                    self.handle, None, 0, None, ct.byref(available), None):
                if available.value:
                    return self.stream.read(min(count, int(available.value)))
                self.closed.wait(0.005)
                continue
            error = ct.get_last_error()
            if error in _PIPE_CLOSED_ERRORS:
                return b''
            raise ct.WinError(error)
        return b''

    def write(self, data):
        return self.stream.write(data)

    def flush(self):
        return self.stream.flush()

    def close(self):
        self.closed.set()
        return self.stream.close()


def parse_options(args):
    options = {'limited': False, 'inherit_admin': False, 'community': False}
    index = 0
    while index < len(args):
        name = args[index]
        if name == '--limited':
            if options['limited']:
                raise ValueError('duplicate worker argument')
            options['limited'] = True
            index += 1
        elif name == '--inherit-admin':
            if options['inherit_admin']:
                raise ValueError('duplicate worker argument')
            options['inherit_admin'] = True
            index += 1
        elif name == '--mas-community':
            if options['community']:
                raise ValueError('duplicate worker argument')
            options['community'] = True
            index += 1
        elif name in ('--mas-package', '--mas-module', '--mas-hash', '--mas-runtime') and index + 1 < len(args):
            if name in options:
                raise ValueError('duplicate worker argument')
            options[name] = args[index + 1]
            index += 2
        else:
            raise ValueError('unexpected worker argument')
    return options


def _process_session_id(pid):
    kernel32 = ct.WinDLL('kernel32', use_last_error=True)
    kernel32.ProcessIdToSessionId.argtypes = [wt.DWORD, ct.POINTER(wt.DWORD)]
    kernel32.ProcessIdToSessionId.restype = wt.BOOL
    session = wt.DWORD()
    if not kernel32.ProcessIdToSessionId(pid, ct.byref(session)):
        return 0
    return int(session.value)


def _ordinary_primary_token():
    """Return a primary token of this account's ordinary desktop process.

    TokenLinkedToken on an elevated split token yields an identification-level
    impersonation token, which CreateProcessWithTokenW rejects. Use the shell
    process of the same interactive session first, then any other ordinary
    same-user process in that session, and duplicate it as a primary token.
    """
    import win32api
    import win32con
    import win32security
    import win32process
    adv = ct.WinDLL('advapi32', use_last_error=True)
    adv.GetTokenInformation.argtypes = [
        wt.HANDLE, ct.c_int, ct.c_void_p, wt.DWORD, ct.POINTER(wt.DWORD)]
    adv.GetTokenInformation.restype = wt.BOOL
    adv.DuplicateTokenEx.argtypes = [
        wt.HANDLE, wt.DWORD, ct.c_void_p, ct.c_int, ct.c_int, ct.POINTER(wt.HANDLE)]
    adv.DuplicateTokenEx.restype = wt.BOOL
    user32 = ct.WinDLL('user32', use_last_error=True)
    user32.GetShellWindow.restype = wt.HWND
    user32.GetWindowThreadProcessId.argtypes = [wt.HWND, ct.POINTER(wt.DWORD)]

    def token_u32(token, information_class):
        value = wt.DWORD()
        returned = wt.DWORD()
        handle = token.value if isinstance(token, ct.c_void_p) else int(token)
        if not adv.GetTokenInformation(
                wt.HANDLE(handle), information_class, ct.byref(value), 4, ct.byref(returned)) \
                or returned.value != 4:
            return None
        return int(value.value)

    def token_sid(token):
        sid, _attributes = win32security.GetTokenInformation(token, win32security.TokenUser)
        return win32security.ConvertSidToStringSid(sid)

    current = win32security.OpenProcessToken(
        win32api.GetCurrentProcess(), win32con.TOKEN_QUERY)
    try:
        current_sid = token_sid(current)
    finally:
        win32api.CloseHandle(int(current))
    current_session = _process_session_id(os.getpid())
    if current_session <= 0:
        raise RuntimeError('limited_child: 无法确认当前登录会话（WinError 1312）')
    candidates = []
    shell = user32.GetShellWindow()
    if shell:
        shell_pid = wt.DWORD()
        if user32.GetWindowThreadProcessId(shell, ct.byref(shell_pid)) and shell_pid.value > 4:
            candidates.append(int(shell_pid.value))
    candidates.extend(win32process.EnumProcesses())
    seen = set()
    for pid in candidates:
        if pid <= 4 or pid == os.getpid() or pid in seen:
            continue
        seen.add(pid)
        if _process_session_id(pid) != current_session:
            continue
        process = None
        token = None
        duplicate = wt.HANDLE()
        try:
            process = win32api.OpenProcess(
                win32con.PROCESS_QUERY_LIMITED_INFORMATION, False, pid)
            token = win32security.OpenProcessToken(
                process, win32con.TOKEN_QUERY | win32con.TOKEN_DUPLICATE)
            if token_sid(token) != current_sid:
                continue
            if token_u32(token, 20) != 0 or token_u32(token, 8) != 1:
                continue
            if not adv.DuplicateTokenEx(
                    wt.HANDLE(int(token)), win32con.TOKEN_ALL_ACCESS, None,
                    win32security.SecurityImpersonation, win32security.TokenPrimary,
                    ct.byref(duplicate)):
                duplicate = wt.HANDLE()
                continue
            if token_u32(duplicate, 20) != 0 or token_u32(duplicate, 8) != 1:
                win32api.CloseHandle(int(duplicate.value))
                duplicate = wt.HANDLE()
                continue
            result = int(duplicate.value)
            duplicate = wt.HANDLE()
            return result
        except Exception:
            if duplicate.value:
                try:
                    win32api.CloseHandle(int(duplicate.value))
                except Exception:
                    pass
        finally:
            if token is not None:
                try:
                    win32api.CloseHandle(int(token))
                except Exception:
                    pass
            if process is not None:
                try:
                    win32api.CloseHandle(int(process))
                except Exception:
                    pass
    raise RuntimeError('limited_child: 当前登录会话没有可用的普通权限令牌（WinError 1312）')


def limited_child(pipe, extra, error_stream=None):
    # Only an ordinary primary token of this same interactive account is allowed.
    import win32api
    import win32job
    import win32event
    import win32process
    if not ct.windll.shell32.IsUserAnAdmin():
        return None
    if error_stream is None:
        error_stream = sys.stderr
    token = _ordinary_primary_token()

    class Startup(ct.Structure):
        _fields_ = [('cb', wt.DWORD), ('reserved', wt.LPWSTR), ('desktop', wt.LPWSTR),
                    ('title', wt.LPWSTR), ('values', wt.DWORD * 8), ('show', wt.WORD),
                    ('size', wt.WORD), ('extra', wt.LPVOID), ('handles', wt.HANDLE * 3)]

    class Process(ct.Structure):
        _fields_ = [('process', wt.HANDLE), ('thread', wt.HANDLE), ('pid', wt.DWORD), ('tid', wt.DWORD)]

    adv = ct.WinDLL('advapi32', use_last_error=True)
    adv.CreateProcessWithTokenW.argtypes = [
        wt.HANDLE, wt.DWORD, wt.LPCWSTR, wt.LPWSTR, wt.DWORD, ct.c_void_p, wt.LPCWSTR,
        ct.POINTER(Startup), ct.POINTER(Process)]
    adv.CreateProcessWithTokenW.restype = wt.BOOL
    si = Startup()
    si.cb = ct.sizeof(si)
    pi = Process()
    job = win32job.CreateJobObject(None, '')
    info = win32job.QueryInformationJobObject(job, win32job.JobObjectExtendedLimitInformation)
    info['BasicLimitInformation']['LimitFlags'] |= win32job.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    win32job.SetInformationJobObject(job, win32job.JobObjectExtendedLimitInformation, info)
    report_path = None
    try:
        fd, report_path = tempfile.mkstemp(prefix='YomoriMas-error-', suffix='.log')
        os.close(fd)
        args = [
            sys.executable, '-I', '-B', '-X', 'utf8', '-c', _LIMITED_CHILD_BOOTSTRAP,
            report_path, pipe, *extra, '--limited',
        ]
        cmd = ct.create_unicode_buffer(subprocess.list2cmdline(args))
        if not adv.CreateProcessWithTokenW(wt.HANDLE(token), 0, sys.executable, cmd, 0x08000004,
                                            None, str(HOME), ct.byref(si), ct.byref(pi)):
            raise ct.WinError(ct.get_last_error())
        try:
            win32job.AssignProcessToJobObject(job, pi.process)
            win32process.ResumeThread(pi.thread)
            win32event.WaitForSingleObject(pi.process, win32event.INFINITE)
            exit_code = win32process.GetExitCodeProcess(pi.process)
            _forward_limited_child_error(report_path, exit_code, error_stream)
            return exit_code
        except BaseException:
            win32api.TerminateProcess(pi.process, 1)
            raise
        finally:
            win32api.CloseHandle(pi.thread)
            win32api.CloseHandle(pi.process)
    finally:
        win32api.CloseHandle(token)
        job.Close()
        if report_path is not None:
            try:
                Path(report_path).unlink(missing_ok=True)
            except OSError:
                pass


class Channel:
    def __init__(self, wire, work):
        self.wire = wire
        self.work = work
        self.result = 1
        self.terminal = False
        self.terminal_sent = False
        self.terminal_code = None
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
                self.result = 0 if self.terminal_code == 'ok' and reply['ok'] is True else 1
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
        if len(data) < 4 or int.from_bytes(data[:4], 'big') != len(data) - 4 or \
                len(data) - 4 > _MAX_FRAME:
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
            if body.get('code') not in _TERMINAL_CODES or not isinstance(body.get('message'), str):
                raise ValueError('invalid MAS terminal frame')
            self.terminal_sent = True
            self.terminal = True
            self.terminal_code = body['code']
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


def _sanitize_proxy_address(value):
    if not isinstance(value, str):
        return None
    text = value.strip()
    if not text:
        return None
    if not text.lower().startswith(_PROXY_URL_SCHEMES):
        text = 'http://' + text
    try:
        parsed = urlsplit(text)
    except ValueError:
        return None
    if not parsed.hostname or parsed.username is not None or parsed.password is not None:
        return None
    return text


def _strip_secret_fields(value):
    if isinstance(value, dict):
        result = {}
        for key, item in value.items():
            if not isinstance(key, str):
                continue
            if _SECRET_KEY.search(key):
                continue
            result[key] = _strip_secret_fields(item)
        return result
    if isinstance(value, list):
        return [_strip_secret_fields(item) for item in value]
    return value


def _sanitize_global_setting_fallback(raw):
    if not isinstance(raw, dict):
        return {}
    try:
        data = json.loads(json.dumps(raw))
    except (TypeError, ValueError):
        return {}
    if not isinstance(data, dict):
        return {}
    data.pop('Replay', None)
    data_group = data.get('Data')
    if isinstance(data_group, dict):
        data_group.pop('ShareAppearanceUploads', None)
    for group in _SETTING_SOURCE_GROUPS:
        data.pop(group, None)
    notify_raw = raw.get('Notify') if isinstance(raw.get('Notify'), dict) else {}
    notify = {}
    for name in _GLOBAL_NOTIFY_BOOLS:
        value = notify_raw.get(name)
        if type(value) is bool:
            notify[name] = value
    result_time = notify_raw.get('SendTaskResultTime')
    if isinstance(result_time, str) and result_time in _GLOBAL_NOTIFY_RESULT_TIMES:
        notify['SendTaskResultTime'] = result_time
    data['Notify'] = notify
    update = data.get('Update')
    if not isinstance(update, dict):
        update = {}
        data['Update'] = update
    update.pop('MirrorChyanCDK', None)
    update.pop('LastUpdateHistory', None)
    update['ProxyAddress'] = _sanitize_proxy_address(update.get('ProxyAddress')) or ''
    return _strip_secret_fields(data)


async def _sanitize_request_setting(request):
    raw = request.get('setting')
    raw_dict = raw if isinstance(raw, dict) else {}
    sanitized = None
    try:
        from app.execution_session.remote_runner import sanitize_config_entry
        from app.models.config import GlobalConfig
        from app.models.notification import report_view
    except Exception:
        sanitize_config_entry = None
        GlobalConfig = None
        report_view = None
    if sanitize_config_entry is not None and GlobalConfig is not None and report_view is not None:
        try:
            setting = GlobalConfig.build(payload=raw_dict)
            await setting.activate()
            candidate = sanitize_config_entry(setting)
            if isinstance(candidate, dict):
                candidate.pop('Replay', None)
                for group in _SETTING_SOURCE_GROUPS - {'Notify'}:
                    candidate.pop(group, None)
                candidate.update(report_view.global_view(setting) or {})
                data = candidate.get('Data')
                if isinstance(data, dict):
                    data.pop('ShareAppearanceUploads', None)
                update = candidate.get('Update')
                if not isinstance(update, dict):
                    update = {}
                    candidate['Update'] = update
                update.pop('MirrorChyanCDK', None)
                update.pop('LastUpdateHistory', None)
                update['ProxyAddress'] = _sanitize_proxy_address(update.get('ProxyAddress')) or ''
                notify = candidate.get('Notify')
                if not isinstance(notify, dict):
                    notify = {}
                candidate['Notify'] = {
                    name: value
                    for name, value in notify.items()
                    if name in _GLOBAL_NOTIFY_BOOLS or name == 'SendTaskResultTime'
                }
                sanitized = candidate
        except Exception:
            sanitized = None
    if sanitized is None:
        sanitized = _sanitize_global_setting_fallback(raw_dict)
    request['setting'] = sanitized
    update = raw_dict.get('Update') if isinstance(raw_dict.get('Update'), dict) else {}
    explicit_proxy = request.get('proxy')
    proxy_source = explicit_proxy if explicit_proxy is not None else update.get('ProxyAddress')
    request['proxy'] = _sanitize_proxy_address(proxy_source)


def _module_exists(root, module_name):
    root = Path(root).resolve()
    target = root.joinpath(*module_name.split('.'))
    for candidate in (target / '__init__.py', target.with_suffix('.py')):
        try:
            resolved = candidate.resolve()
        except OSError:
            continue
        if _within(resolved, root) and resolved.is_file():
            return True
    return False


def _trusted_component_marker(package_root, digest):
    marker = package_root / '.ready'
    if not marker.is_file():
        return False
    try:
        return marker.read_text('utf8').strip() == digest
    except OSError:
        return False


def _exact_service_root(root, package, digest, module_name):
    if not isinstance(package, str) or not _PACKAGE.fullmatch(package):
        raise ValueError('bad service plugin package')
    if not isinstance(digest, str) or not _DIGEST.fullmatch(digest):
        raise ValueError('bad service plugin hash')
    package_root = (root / package / digest).resolve()
    if not _within(package_root, root):
        raise ValueError('bad service plugin path')
    src = (package_root / 'src').resolve()
    if not _within(src, package_root):
        raise ValueError('bad service plugin path')
    if not _trusted_component_marker(package_root, digest):
        raise ValueError('bad service plugin marker')
    if not _module_exists(src, module_name):
        raise ValueError('service plugin module missing')
    return src


def _scan_service_root(root, module_name):
    candidates = []
    try:
        packages = sorted(root.iterdir(), key=lambda item: item.name)
    except OSError:
        packages = []
    for package_dir in packages:
        try:
            if not package_dir.is_dir() or not _PACKAGE.fullmatch(package_dir.name):
                continue
            versions = sorted(package_dir.iterdir(), key=lambda item: item.name)
        except OSError:
            continue
        for version_dir in versions:
            try:
                if not version_dir.is_dir() or not _DIGEST.fullmatch(version_dir.name):
                    continue
                package_root = (root / package_dir.name / version_dir.name).resolve()
            except OSError:
                continue
            if not _within(package_root, root):
                continue
            if not _trusted_component_marker(package_root, version_dir.name):
                continue
            src = (package_root / 'src').resolve()
            if not _within(src, root) or not _module_exists(src, module_name):
                continue
            if src not in candidates:
                candidates.append(src)
    if not candidates:
        raise ValueError('untrusted service plugin module')
    if len(candidates) != 1:
        raise ValueError('ambiguous service plugin module')
    return candidates[0]


def _validate_service_plugins(request, main_module, main_root):
    raw = request.get('service_plugins')
    if raw is None:
        items = []
    elif isinstance(raw, list):
        items = raw
    else:
        raise ValueError('invalid service plugin list')
    if len(items) > _MAX_SERVICE_PLUGINS:
        raise ValueError('too many service plugins')
    root = HOME.parent.parent.resolve()
    main_root = Path(main_root).resolve()
    names = set()
    module_roots = {}
    plan = []
    for item in items:
        if not isinstance(item, dict):
            raise ValueError('invalid service plugin entry')
        if set(item) - _SERVICE_PLUGIN_KEYS:
            raise ValueError('invalid service plugin field')
        name = item.get('name')
        if not isinstance(name, str) or not name.strip() or len(name) > 128 or \
                not all(ord(ch) >= 32 and ord(ch) != 127 for ch in name):
            raise ValueError('invalid service plugin name')
        if name in names:
            raise ValueError('duplicate service plugin name')
        names.add(name)
        spec = item.get('module')
        if not isinstance(spec, str):
            raise ValueError('invalid service plugin module')
        match = _SERVICE_SPEC.fullmatch(spec)
        if match is None:
            raise ValueError('invalid service plugin module')
        module_name = spec.partition(':')[0]
        class_name = match.group(1)
        if module_name == main_module:
            raise ValueError('service plugin duplicates main plugin')
        phase = item.get('phase', 'before')
        if phase not in ('before', 'after'):
            raise ValueError('invalid service plugin phase')
        config = item.get('config')
        if config is not None and not isinstance(config, dict):
            raise ValueError('invalid service plugin config')
        has_package = 'plugin_package' in item
        has_hash = 'plugin_hash' in item
        if has_package or has_hash:
            if not (has_package and has_hash):
                raise ValueError('incomplete service plugin metadata')
            src = _exact_service_root(root, item.get('plugin_package'), item.get('plugin_hash'), module_name)
        elif _module_exists(main_root, module_name):
            src = main_root
        else:
            src = _scan_service_root(root, module_name)
        previous_root = module_roots.get(module_name)
        if previous_root is not None and previous_root != src:
            raise ValueError('ambiguous service plugin module')
        module_roots[module_name] = src
        plan.append({
            'name': name,
            'module': spec,
            'phase': phase,
            'config': config,
            'module_name': module_name,
            'class_name': class_name,
            'root': src,
        })
    return plan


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
    if not _within(package_root, root) or not _within(plugin, package_root):
        raise ValueError('bad plugin path')
    init_file = (plugin / module / '__init__.py').resolve()
    if not _within(init_file, plugin) or not init_file.is_file():
        raise FileNotFoundError(package)
    marker = package_root / '.ready'
    if marker.is_file() and marker.read_text('utf8').strip() != digest:
        raise ValueError('bad plugin marker')
    runtime_marker = HOME / '.ready'
    home_digest = HOME.name
    if runtime_marker.is_file() and _DIGEST.fullmatch(home_digest) and runtime_marker.read_text('utf8').strip() != home_digest:
        raise ValueError('bad runtime marker')
    return module, plugin


def _community_plain_stat(path):
    try:
        info = os.lstat(str(path))
    except OSError as error:
        raise ValueError('community component path missing') from error
    if getattr(info, 'st_file_attributes', 0) & _FILE_ATTRIBUTE_REPARSE_POINT or stat.S_ISLNK(info.st_mode):
        raise ValueError('community component path contains reparse point')
    return info


def _community_directory(root, parts):
    root = Path(root)
    info = _community_plain_stat(root)
    if not stat.S_ISDIR(info.st_mode):
        raise ValueError('community component root missing')
    root = root.resolve()
    current = root
    for part in parts:
        if not isinstance(part, str) or not part or part in ('.', '..') or \
                '/' in part or '\\' in part or ':' in part:
            raise ValueError('invalid community component path')
        current = current / part
        info = _community_plain_stat(current)
        if not stat.S_ISDIR(info.st_mode):
            raise ValueError('community component directory missing')
    resolved = current.resolve()
    if not _within(resolved, root):
        raise ValueError('community component path escapes root')
    return resolved


def _community_read_bytes(path, limit):
    info = _community_plain_stat(path)
    if not stat.S_ISREG(info.st_mode):
        raise ValueError('community component file invalid')
    if info.st_size > limit:
        raise ValueError('community component file too large')
    with open(path, 'rb') as handle:
        data = handle.read(limit + 1)
    if len(data) > limit:
        raise ValueError('community component file too large')
    return data


def _community_sha256_file(path):
    info = _community_plain_stat(path)
    if not stat.S_ISREG(info.st_mode):
        raise ValueError('community component file invalid')
    digest = hashlib.sha256()
    with open(path, 'rb') as handle:
        while True:
            chunk = handle.read(1024 * 1024)
            if not chunk:
                break
            digest.update(chunk)
    return digest.hexdigest()


def _community_relative_ok(relative):
    if not isinstance(relative, str) or not relative or \
            len(relative.encode('utf-16-le', 'surrogatepass')) // 2 > 1024:
        return False
    if '\\' in relative or ':' in relative or \
            any(ord(ch) < 32 or 127 <= ord(ch) <= 159 for ch in relative):
        return False
    try:
        relative.encode('utf-8')
    except UnicodeEncodeError:
        return False
    for part in relative.split('/'):
        if not part or part in ('.', '..') or part.endswith('.') or part.endswith(' '):
            return False
        stem = part.split('.', 1)[0].rstrip(' ').upper()
        if stem in ('CON', 'PRN', 'AUX', 'NUL'):
            return False
        if len(stem) == 4 and stem[:3] in ('COM', 'LPT') and stem[3] in '123456789':
            return False
    return True


def _community_parse_seal(data, expected_tree):
    if not data or len(data) > _COMMUNITY_MAX_SEAL_BYTES:
        raise ValueError('community component seal size invalid')
    if hashlib.sha256(data).hexdigest() != expected_tree:
        raise ValueError('community component seal digest mismatch')
    if not data.endswith(b'\n'):
        raise ValueError('community component seal format invalid')
    entries = {}
    previous = None
    for line in data[:-1].split(b'\n'):
        if len(line) < 67 or line[64:66] != b'  ':
            raise ValueError('community component seal line invalid')
        digest_bytes = line[:64]
        if len(digest_bytes) != 64 or any(
                not (48 <= byte <= 57 or 97 <= byte <= 102) for byte in digest_bytes):
            raise ValueError('community component seal file digest invalid')
        path_bytes = line[66:]
        if previous is not None and previous >= path_bytes:
            raise ValueError('community component seal paths not sorted or duplicated')
        previous = path_bytes
        try:
            relative = path_bytes.decode('utf-8')
        except UnicodeDecodeError as error:
            raise ValueError('community component seal path is not UTF-8') from error
        if not _community_relative_ok(relative) or relative in _COMMUNITY_MANAGEMENT:
            raise ValueError('community component seal path invalid')
        if relative in entries:
            raise ValueError('community component seal path duplicated')
        entries[relative] = digest_bytes.decode('ascii')
        if len(entries) > _COMMUNITY_MAX_FILES:
            raise ValueError('community component seal too many entries')
    if not entries:
        raise ValueError('community component seal empty')
    return entries


def _community_walk_files(directory):
    files = {}
    count = 0

    def visit(current, prefix):
        nonlocal count
        try:
            with os.scandir(str(current)) as iterator:
                entries = sorted(
                    ((entry.name, entry.path) for entry in iterator),
                    key=lambda item: item[0],
                )
        except OSError as error:
            raise ValueError('community component directory unreadable') from error
        for name, path_text in entries:
            relative = name if not prefix else prefix + '/' + name
            if not _community_relative_ok(relative):
                raise ValueError('community component path invalid')
            path = Path(path_text)
            info = _community_plain_stat(path)
            if stat.S_ISDIR(info.st_mode):
                visit(path, relative)
            elif stat.S_ISREG(info.st_mode):
                count += 1
                if count > _COMMUNITY_MAX_FILES:
                    raise ValueError('community component too many files')
                files[relative] = path
            else:
                raise ValueError('community component file type unsupported')

    visit(Path(directory), '')
    return files


def _verify_community_directory(directory, marker, expected_tree, required_entry=None):
    if not isinstance(marker, str) or not _DIGEST.fullmatch(marker):
        raise ValueError('community component marker invalid')
    if not isinstance(expected_tree, str) or not _DIGEST.fullmatch(expected_tree):
        raise ValueError('community component tree digest invalid')
    info = _community_plain_stat(directory)
    if not stat.S_ISDIR(info.st_mode):
        raise ValueError('community component directory invalid')
    ready = _community_read_bytes(directory / '.ready', 128)
    if ready != marker.encode('ascii'):
        raise ValueError('community component marker mismatch')
    seal = _community_parse_seal(
        _community_read_bytes(directory / '.files', _COMMUNITY_MAX_SEAL_BYTES),
        expected_tree,
    )
    actual = _community_walk_files(directory)
    seen = 0
    for relative, path in actual.items():
        if relative in _COMMUNITY_MANAGEMENT:
            continue
        expected = seal.get(relative)
        if expected is None:
            raise ValueError('community component unsealed file')
        if _community_sha256_file(path) != expected:
            raise ValueError('community component file digest mismatch')
        seen += 1
    if seen != len(seal):
        raise ValueError('community component seal count mismatch')
    if required_entry is not None:
        if not _community_relative_ok(required_entry) or required_entry not in seal:
            raise ValueError('community component entry not sealed')
        entry_path = directory.joinpath(*required_entry.split('/'))
        entry_info = _community_plain_stat(entry_path)
        if not stat.S_ISREG(entry_info.st_mode):
            raise ValueError('community component entry invalid')


def _community_load_record(root, package, wheel_hash):
    if not isinstance(package, str) or not _COMMUNITY_PACKAGE.fullmatch(package):
        raise ValueError('community plugin package invalid')
    if not isinstance(wheel_hash, str) or not _DIGEST.fullmatch(wheel_hash):
        raise ValueError('community plugin hash invalid')
    registry_dir = _community_directory(root, ('registry', 'packages', package))
    record_path = registry_dir / (wheel_hash + '.json')
    raw = _community_read_bytes(record_path, _COMMUNITY_MAX_REGISTRY_BYTES)
    try:
        document = json.loads(raw.decode('utf-8'))
    except (UnicodeDecodeError, ValueError) as error:
        raise ValueError('community plugin registry invalid') from error
    if not isinstance(document, dict):
        raise ValueError('community plugin registry invalid')
    if type(document.get('schema')) is not int or document['schema'] != 1:
        raise ValueError('community plugin registry schema unsupported')
    values = {}
    for key in (
            'package', 'module', 'entry', 'import_root', 'wheel_hash',
            'runtime_hash', 'env_id', 'plugin_tree', 'env_tree'):
        value = document.get(key)
        if not isinstance(value, str):
            raise ValueError('community plugin registry missing field')
        value = value.strip()
        if not value:
            raise ValueError('community plugin registry missing field')
        values[key] = value
    if values['package'] != package or values['wheel_hash'] != wheel_hash:
        raise ValueError('community plugin registry mismatch')
    if not _MODULE.fullmatch(values['module']):
        raise ValueError('community plugin module invalid')
    import_root = values['import_root']
    if import_root == '.':
        expected_entry = values['module'] + '/__init__.py'
    elif import_root == 'src':
        expected_entry = 'src/' + values['module'] + '/__init__.py'
    else:
        raise ValueError('community plugin import root invalid')
    if values['entry'] != expected_entry or not _community_relative_ok(values['entry']):
        raise ValueError('community plugin entry invalid')
    for key in ('runtime_hash', 'env_id', 'plugin_tree', 'env_tree'):
        if not _DIGEST.fullmatch(values[key]):
            raise ValueError('community plugin digest invalid')
    record = dict(document)
    record.update(values)
    return record


def _verify_community_package(root, package, wheel_hash):
    record = _community_load_record(root, package, wheel_hash)
    plugin_directory = _community_directory(root, ('plugins', package, wheel_hash))
    _verify_community_directory(plugin_directory, wheel_hash, record['plugin_tree'], record['entry'])
    if record['import_root'] == 'src':
        plugin_root = _community_directory(plugin_directory, ('src',))
    else:
        plugin_root = plugin_directory
    entry_path = plugin_directory.joinpath(*record['entry'].split('/'))
    entry_info = _community_plain_stat(entry_path)
    if not stat.S_ISREG(entry_info.st_mode) or not _within(entry_path.resolve(), plugin_root):
        raise FileNotFoundError(package)
    env_directory = _community_directory(root, ('envs', record['env_id']))
    _verify_community_directory(env_directory, record['env_id'], record['env_tree'])
    env_site = _community_directory(env_directory, ('site-packages',))
    return record, plugin_root, env_site


def _verify_community_component(request, options, *, with_environment=False):
    if options.get('inherit_admin'):
        raise ValueError('community plugin requires ordinary privilege')
    if not (options.get('community') or options.get('--mas-community')):
        raise ValueError('community worker option missing')
    module = request.get('module')
    if not isinstance(module, str) or not _MODULE.fullmatch(module):
        raise ValueError('bad adapter module')
    digest = request.pop('plugin_hash', None)
    if not isinstance(digest, str) or not _DIGEST.fullmatch(digest):
        raise ValueError('bad plugin version')
    package = request.pop('plugin_package', None)
    if package is None:
        package = options.get('--mas-package')
    if not isinstance(package, str) or not _COMMUNITY_PACKAGE.fullmatch(package):
        raise ValueError('bad plugin package')
    if options.get('--mas-package') not in (None, package) or \
            options.get('--mas-module') not in (None, module) or \
            options.get('--mas-hash') not in (None, digest):
        raise ValueError('worker launch metadata mismatch')
    home_path = Path(HOME)
    home_info = _community_plain_stat(home_path)
    if not stat.S_ISDIR(home_info.st_mode):
        raise ValueError('bad trusted runtime path')
    home = home_path.resolve()
    if not _DIGEST.fullmatch(home.name):
        raise ValueError('bad trusted runtime path')
    runtime_marker = home / '.ready'
    runtime_marker_info = _community_plain_stat(runtime_marker)
    if not stat.S_ISREG(runtime_marker_info.st_mode):
        raise ValueError('bad runtime marker')
    try:
        runtime_text = _community_read_bytes(runtime_marker, 128).decode('utf-8').strip()
    except UnicodeDecodeError as error:
        raise ValueError('bad runtime marker') from error
    if runtime_text != home.name:
        raise ValueError('bad runtime marker')
    runtime_option = options.get('--mas-runtime')
    if runtime_option is not None:
        if not isinstance(runtime_option, str) or not _DIGEST.fullmatch(runtime_option) or \
                runtime_option != home.name:
            raise ValueError('worker launch metadata mismatch')
    root = _community_directory(home.parent.parent.parent / _COMMUNITY_ROOT_NAME, ())
    record, plugin_root, env_site = _verify_community_package(root, package, digest)
    if record['module'] != module:
        raise ValueError('community plugin module mismatch')
    if record['runtime_hash'] != home.name:
        raise ValueError('community plugin runtime mismatch')
    if with_environment:
        return module, plugin_root, env_site, record
    return module, plugin_root


def _community_resolve_service(root, module_name):
    packages_dir = _community_directory(root, ('registry', 'packages'))
    try:
        with os.scandir(str(packages_dir)) as iterator:
            package_entries = sorted(
                ((entry.name, entry.path) for entry in iterator),
                key=lambda item: item[0],
            )
    except OSError as error:
        raise ValueError('community service registry unreadable') from error
    candidates = []
    for package_name, package_path_text in package_entries:
        if not _COMMUNITY_PACKAGE.fullmatch(package_name):
            continue
        package_path = Path(package_path_text)
        try:
            info = _community_plain_stat(package_path)
        except ValueError:
            continue
        if not stat.S_ISDIR(info.st_mode):
            continue
        try:
            with os.scandir(str(package_path)) as iterator:
                version_entries = sorted(
                    ((entry.name, entry.path) for entry in iterator),
                    key=lambda item: item[0],
                )
        except OSError:
            continue
        for version_name, version_path_text in version_entries:
            if not version_name.endswith('.json'):
                continue
            wheel_hash = version_name[:-5]
            if not _DIGEST.fullmatch(wheel_hash):
                continue
            version_path = Path(version_path_text)
            try:
                info = _community_plain_stat(version_path)
                if not stat.S_ISREG(info.st_mode):
                    continue
                record, plugin_root, _env_site = _verify_community_package(
                    root, package_name, wheel_hash)
            except (ValueError, OSError):
                continue
            if not (module_name == record['module'] or module_name.startswith(record['module'] + '.')):
                continue
            if not _module_exists(plugin_root, module_name):
                continue
            identity = (package_name, wheel_hash)
            if identity not in candidates:
                candidates.append(identity)
    if not candidates:
        raise ValueError('community service plugin missing')
    if len(candidates) != 1:
        raise ValueError('ambiguous community service plugin module')
    return candidates[0]


def _validate_community_service_plugins(request, main_module, main_record, main_digest):
    raw = request.get('service_plugins')
    if raw is None:
        items = []
    elif isinstance(raw, list):
        items = raw
    else:
        raise ValueError('invalid service plugin list')
    if len(items) > _MAX_SERVICE_PLUGINS:
        raise ValueError('too many service plugins')
    home = Path(HOME).resolve()
    root = _community_directory(home.parent.parent.parent / _COMMUNITY_ROOT_NAME, ())
    names = set()
    module_roots = {}
    plan = []
    for item in items:
        if not isinstance(item, dict):
            raise ValueError('invalid service plugin entry')
        if set(item) - _SERVICE_PLUGIN_KEYS:
            raise ValueError('invalid service plugin field')
        name = item.get('name')
        if not isinstance(name, str) or not name.strip() or len(name) > 128 or \
                not all(ord(ch) >= 32 and ord(ch) != 127 for ch in name):
            raise ValueError('invalid service plugin name')
        if name in names:
            raise ValueError('duplicate service plugin name')
        names.add(name)
        spec = item.get('module')
        if not isinstance(spec, str):
            raise ValueError('invalid service plugin module')
        match = _SERVICE_SPEC.fullmatch(spec)
        if match is None:
            raise ValueError('invalid service plugin module')
        module_name = spec.partition(':')[0]
        class_name = match.group(1)
        if module_name == main_module:
            raise ValueError('service plugin duplicates main plugin')
        phase = item.get('phase', 'before')
        if phase not in ('before', 'after'):
            raise ValueError('invalid service plugin phase')
        config = item.get('config')
        if config is not None and not isinstance(config, dict):
            raise ValueError('invalid service plugin config')
        has_package = 'plugin_package' in item
        has_hash = 'plugin_hash' in item
        if has_package or has_hash:
            if not (has_package and has_hash):
                raise ValueError('incomplete service plugin metadata')
            service_package = item.get('plugin_package')
            service_hash = item.get('plugin_hash')
        else:
            service_package, service_hash = _community_resolve_service(root, module_name)
        if service_package == main_record['package'] and service_hash == main_digest:
            raise ValueError('service plugin cannot reference main plugin')
        record, service_root, service_env_site = _verify_community_package(
            root, service_package, service_hash)
        if record['runtime_hash'] != main_record['runtime_hash']:
            raise ValueError('service plugin runtime mismatch')
        package_module = record['module']
        if not (module_name == package_module or module_name.startswith(package_module + '.')):
            raise ValueError('service plugin module mismatch')
        if not _module_exists(service_root, module_name):
            raise ValueError('service plugin module missing')
        previous_root = module_roots.get(module_name)
        if previous_root is not None and previous_root != service_root:
            raise ValueError('ambiguous service plugin module')
        module_roots[module_name] = service_root
        plan.append({
            'name': name,
            'module': spec,
            'phase': phase,
            'config': config,
            'module_name': module_name,
            'class_name': class_name,
            'root': service_root,
            'env_site': str(service_env_site),
        })
    return plan


_SCHEMA_VERSION = 1
_SCHEMA_NAME = re.compile(r'[A-Za-z_][A-Za-z0-9_]{0,95}')
_SCHEMA_MAX_GROUPS = 96
_SCHEMA_MAX_FIELDS = 1024
_SCHEMA_MAX_TOTAL = 8192


def _annotation_meta(annotation, depth=0):
    if depth > 8:
        return ()
    try:
        from app.config.fields.ann import unwrap_ann
    except Exception:
        return ()
    try:
        core, metadata = unwrap_ann(annotation)
    except Exception:
        return ()
    result = list(metadata)
    try:
        from types import UnionType
        from typing import Union, get_args, get_origin
        origin = get_origin(core)
        if origin is Union or origin is UnionType:
            for arg in get_args(core):
                if arg is type(None):
                    continue
                result.extend(_annotation_meta(arg, depth + 1))
    except Exception:
        pass
    return tuple(result)


def _wire_kind(annotation):
    try:
        from decimal import Decimal
        from datetime import date, datetime, time, timedelta
        from enum import Enum
        from pathlib import Path
        from types import UnionType
        from typing import Any, Literal, Union, get_args, get_origin
        from uuid import UUID
        from pydantic import BaseModel
        from app.config.fields.ann import unwrap_ann
    except Exception:
        return 'any', True
    current = annotation
    nullable = False
    for _ in range(8):
        try:
            core, _metadata = unwrap_ann(current)
        except Exception:
            return 'any', True
        origin = get_origin(core)
        if origin is Union or origin is UnionType:
            args = list(get_args(core))
            if type(None) in args:
                nullable = True
                args = [item for item in args if item is not type(None)]
            if len(args) == 1:
                current = args[0]
                continue
            return 'any', nullable
        if core is type(None):
            return 'any', True
        if core is bool:
            return 'bool', nullable
        if core is int:
            return 'int', nullable
        if core is float or core is Decimal:
            return 'number', nullable
        if core in (str, UUID, date, datetime, time, timedelta, Path):
            return 'string', nullable
        if isinstance(core, type) and issubclass(core, Enum):
            values = [member.value for member in core]
            if values and all(isinstance(value, bool) for value in values):
                return 'bool', nullable
            if values and all(type(value) is int for value in values):
                return 'int', nullable
            if values and all(type(value) in (int, float) for value in values):
                return 'number', nullable
            return 'string', nullable
        if origin is Literal:
            values = get_args(core)
            if values and all(isinstance(value, bool) for value in values):
                return 'bool', nullable
            if values and all(type(value) is int for value in values):
                return 'int', nullable
            if values and all(type(value) in (int, float) for value in values):
                return 'number', nullable
            if values and all(isinstance(value, str) for value in values):
                return 'string', nullable
            return 'any', nullable
        if origin in (list, tuple, set, frozenset):
            return 'array', nullable
        if origin is dict or core is dict:
            return 'object', nullable
        if isinstance(core, type) and issubclass(core, BaseModel):
            return 'object', nullable
        if core is Any or core is object:
            return 'any', True
        return 'any', True
    return 'any', True


def _path_policy_kind(field):
    try:
        from app.config.types import PathPolicy
    except Exception:
        try:
            from app.config import PathPolicy
        except Exception:
            return None
    markers = list(getattr(field, 'metadata', ())) + list(_annotation_meta(field.annotation))
    for marker in markers:
        if isinstance(marker, PathPolicy):
            return marker.kind
    return None


def _masked_visibility(cls, group, name):
    spec = getattr(cls, '_cfg_ui_visibility', {}).get((group, name))
    if spec is None or callable(spec):
        return False
    try:
        from app.config.fields import UiVisibility
    except Exception:
        try:
            from app.config import UiVisibility
        except Exception:
            return False
    return isinstance(spec, UiVisibility) and spec == UiVisibility.MASKED


def _legacy_task_json_result(cls, group_cls):
    try:
        from app.models.config import ScriptEntry, UserEntry
    except Exception:
        return False
    if isinstance(cls, type) and issubclass(cls, UserEntry):
        if getattr(cls, 'update', None) is getattr(UserEntry, 'update', None):
            return True
        try:
            from app.models.config.shared import AccountDataFields
            if isinstance(AccountDataFields, type) and isinstance(group_cls, type) and \
                    issubclass(group_cls, AccountDataFields):
                return True
        except Exception:
            pass
        return False
    if isinstance(cls, type) and issubclass(cls, ScriptEntry):
        return getattr(cls, 'update', None) is getattr(ScriptEntry, 'update', None)
    return False


def _classify_model_field(cls, group, group_cls, name, field, private_groups):
    from app.config.fields import is_reactive_model_field
    from app.config.fields.exposure import can_project_field, is_secret_field
    from app.config.task_fields import (
        _TaskField, _contains_restricted_member, _field_roles, _field_specs, _group_roles,
        _group_specs, _has_legacy_json_codec, _legacy_aliases,
    )
    roles = _group_roles(cls, group) | _field_roles(cls, group_cls, group, name)
    host = group in private_groups or _TaskField.HOST in roles
    secret = is_secret_field(field)
    reactive = is_reactive_model_field(field)
    excluded = bool(getattr(field, 'exclude', False)) or bool(getattr(field, 'frozen', False))
    masked = _masked_visibility(cls, group, name)
    restricted_private = _contains_restricted_member(field.annotation, private=True, metadata=field.metadata)
    specs = _field_specs(cls, group_cls, group, name)
    group_specs = _group_specs(cls, group)
    restricted = any(
        _contains_restricted_member(spec.annotation, private=False, metadata=spec.metadata)
        for spec in specs
    )
    group_input = any(
        spec.exclude or spec.frozen or is_secret_field(spec)
        for spec in group_specs
    )
    secret_like = secret or masked or any(is_secret_field(spec) for spec in specs)
    field_input = any(
        is_secret_field(spec) or is_reactive_model_field(spec) or spec.exclude or spec.frozen
        or _contains_restricted_member(spec.annotation, private=False, metadata=spec.metadata)
        for spec in specs
    )
    if host:
        role = 'host'
    elif _TaskField.PREPARED in roles:
        role = 'prepared'
    elif _TaskField.INPUT in roles:
        role = 'input'
    elif _TaskField.BINDING in roles:
        role = 'binding'
    elif secret or reactive or excluded or masked or restricted or group_input or field_input or \
            (group, name) in _legacy_aliases(cls):
        role = 'input'
    elif _TaskField.RESULT not in roles and _has_legacy_json_codec(field):
        role = 'result' if _legacy_task_json_result(cls, group_cls) else 'prepared'
    else:
        role = 'result'
    script_project = (not host and not restricted_private and not masked and can_project_field(field))
    user_project = (not host and not restricted_private and not reactive and not excluded)
    return role, script_project, user_project, secret_like


def _group_models(cls):
    from app.config.fields.ann import strip_optional, unwrap_ann
    result = []
    for group in getattr(cls, '_cfg_group_fields', ()):
        field = getattr(cls, 'model_fields', {}).get(group)
        if field is None:
            continue
        try:
            core, _metadata = unwrap_ann(field.annotation)
            core = strip_optional(core)
        except Exception:
            continue
        if isinstance(core, type) and hasattr(core, 'model_fields'):
            result.append((group, core))
    return result


def _add_projection_aliases(projection, field):
    try:
        from app.config.fields.hints import LegacyMarker
    except Exception:
        try:
            from app.config.fields import LegacyMarker
        except Exception:
            return
    markers = list(getattr(field, 'metadata', ())) + list(_annotation_meta(field.annotation))
    for marker in markers:
        if not isinstance(marker, LegacyMarker):
            continue
        group, name = marker.group, marker.name
        if isinstance(group, str) and isinstance(name, str) and \
                _SCHEMA_NAME.fullmatch(group) and _SCHEMA_NAME.fullmatch(name):
            projection.setdefault(group, set()).add(name)


def _describe_entry(cls, project_script, project_user):
    from app.config.task_fields import _TaskField
    projections = {
        'script': {},
        'user': {},
    }
    writeback = {}
    root_candidates = []
    elevation_fields = []
    identity_fields = []
    secret_fields = []
    seen_secret_fields = set()
    private_groups = frozenset(getattr(cls, '_task_host_private_groups', frozenset()))
    total_groups = 0
    total_fields = 0
    for group, group_cls in _group_models(cls):
        if not isinstance(group, str) or not _SCHEMA_NAME.fullmatch(group):
            continue
        total_groups += 1
        if total_groups > _SCHEMA_MAX_GROUPS:
            raise ValueError('too many config groups')
        group_write = {}
        group_fields = 0
        for name, field in getattr(group_cls, 'model_fields', {}).items():
            if not isinstance(name, str) or not _SCHEMA_NAME.fullmatch(name):
                continue
            total_fields += 1
            group_fields += 1
            if total_fields > _SCHEMA_MAX_TOTAL or group_fields > _SCHEMA_MAX_FIELDS:
                raise ValueError('too many config fields')
            role, script_ok, user_ok, secret_like = _classify_model_field(
                cls, group, group_cls, name, field, private_groups)
            if secret_like or _is_secret_key(name):
                key = (group, name)
                if key not in seen_secret_fields:
                    seen_secret_fields.add(key)
                    secret_fields.append({'group': group, 'field': name})
            if project_script and script_ok:
                projections['script'].setdefault(group, set()).add(name)
                _add_projection_aliases(projections['script'], field)
            if project_user and user_ok:
                projections['user'].setdefault(group, set()).add(name)
                _add_projection_aliases(projections['user'], field)
            if role == 'result':
                wire, nullable = _wire_kind(field.annotation)
                try:
                    from app.execution_session.projection import _round_trips
                    round_trip = _round_trips(field.annotation, field.metadata)
                except Exception:
                    round_trip = True
                if round_trip:
                    group_write[name] = {'wire': wire, 'nullable': bool(nullable)}
            if project_script and role != 'host':
                lowered = name.lower()
                path_kind = _path_policy_kind(field)
                if path_kind is not None:
                    if lowered == 'rootpath':
                        root_candidates.append((0, group, name))
                    elif lowered == 'path' and group.lower() == 'info':
                        root_candidates.append((1, group, name))
                    elif lowered.endswith('path') and group.lower() in ('info', 'script'):
                        root_candidates.append((2, group, name))
                    elif lowered.endswith('path'):
                        root_candidates.append((3, group, name))
                if lowered in ('useadmin', 'runasadmin', 'run_as_admin'):
                    pair = {'group': group, 'field': name}
                    if pair not in elevation_fields:
                        elevation_fields.append(pair)
            if project_user and role != 'host':
                lowered = name.lower()
                if lowered in ('id', 'user_id', 'uid', 'account_id', 'accountid'):
                    pair = {'group': group, 'field': name}
                    if pair not in identity_fields:
                        identity_fields.insert(0, pair)
                elif lowered == 'name' and len(identity_fields) < 12:
                    pair = {'group': group, 'field': name}
                    if pair not in identity_fields:
                        identity_fields.append(pair)
        if group_write:
            writeback[group] = group_write
    root = None
    if root_candidates:
        root_candidates.sort()
        _, group, field = root_candidates[0]
        root = {'group': group, 'field': field}
    return {        'projection': {key: {group: sorted(fields) for group, fields in value.items()}
                       for key, value in projections.items()},
        'writeback': writeback,
        'root': root,
        'elevation': elevation_fields[:16],
        'identity': identity_fields[:16],
        'secret': secret_fields,
    }


def _build_plugin_schema(plugin_cls, request, module, plugin_hash):
    decl = getattr(plugin_cls, 'decl', None)
    if decl is None:
        raise ValueError('plugin declaration missing')
    script_type = getattr(plugin_cls, 'script_type_key', '')
    if not isinstance(script_type, str) or not script_type or len(script_type) > 80:
        raise ValueError('plugin script type missing')
    script_info = _describe_entry(decl.script_type, True, False)
    user_info = _describe_entry(decl.user_type, False, True)
    plan_info = None
    if getattr(decl, 'plan_type', None) is not None:
        plan_info = _describe_entry(decl.plan_type, False, False)
    schema = {
        'version': _SCHEMA_VERSION,
        'module': module,
        'script_type': script_type,
        'plugin_hash': plugin_hash if isinstance(plugin_hash, str) else '',
        'capabilities': {
            'used_slots': getattr(decl, 'execution_session_used_slots', None) is not None,
        },
        'script_root': script_info['root'],
        'elevation_fields': script_info['elevation'],
        'identity_fields': user_info['identity'],
        'secret_fields': {
            'script': script_info['secret'],
            'user': user_info['secret'],
            'plan': (plan_info or {}).get('secret', []),
        },
        'projection': {
            'script': script_info['projection']['script'],
            'user': user_info['projection']['user'],
            'plan': (plan_info or {}).get('projection', {}).get('script', {}),
        },
        'writeback': {
            'script': script_info['writeback'],
            'user': user_info['writeback'],
        },
    }
    if len(json.dumps(schema, ensure_ascii=False, separators=(',', ':')).encode('utf-8')) > 3 * 1024 * 1024:
        raise ValueError('plugin schema too large')
    return schema


def _project_section(value, projection):
    if not isinstance(value, dict):
        return {}
    result = {}
    for group, content in value.items():
        allowed = projection.get(group)
        if allowed is None:
            continue
        if isinstance(content, dict):
            result[group] = {name: item for name, item in content.items() if name in allowed}
        else:
            result[group] = content
    return result


def _apply_script_constraints(config, schema, root):
    if not isinstance(config, dict):
        return {}
    result = json.loads(json.dumps(config))
    root_info = schema.get('script_root')
    if isinstance(root, str) and root.strip() and isinstance(root_info, dict):
        group_name = root_info.get('group')
        field_name = root_info.get('field')
        if isinstance(group_name, str) and isinstance(field_name, str) and \
                _SCHEMA_NAME.fullmatch(group_name) and _SCHEMA_NAME.fullmatch(field_name):
            group = result.get(group_name)
            if not isinstance(group, dict):
                group = {}
            group[field_name] = root.strip()
            result[group_name] = group
    for item in schema.get('elevation_fields') or ():
        if not isinstance(item, dict):
            continue
        group_name, field_name = item.get('group'), item.get('field')
        if isinstance(group_name, str) and isinstance(field_name, str) and \
                _SCHEMA_NAME.fullmatch(group_name) and _SCHEMA_NAME.fullmatch(field_name):
            group = result.get(group_name)
            if not isinstance(group, dict):
                group = {}
            group[field_name] = False
            result[group_name] = group
    return result


async def _validate_execution_session(decl, config, request):
    from app.execution_session import ExecutionSessionSpec
    from app.execution_session.errors import SessionUnsupported
    from app.models.task import TaskMode
    from app.plugin.base.script import ExecutionSessionCheckContext
    spec = execution_session_spec(request, ExecutionSessionSpec, SessionUnsupported)
    if spec.kind == 'main':
        return spec
    check = getattr(decl, 'execution_session_check', None)
    if not callable(check) or TaskMode.AUTO_PROXY not in getattr(decl, 'supported_modes', ()):
        raise SessionUnsupported('当前配置不支持目标执行会话（unsupported_config）')
    result = check(config, ExecutionSessionCheckContext(session=spec))
    if callable(result):
        to_thread = getattr(asyncio, 'to_thread', None)
        if to_thread is None:
            result = await asyncio.get_running_loop().run_in_executor(None, result)
        else:
            result = await to_thread(result)
    if result is None:
        return spec
    if result == 'unsupported_config':
        raise SessionUnsupported('当前配置不支持目标执行会话（unsupported_config）')
    if asyncio.iscoroutine(result):
        result.close()
    raise ValueError('执行会话能力检查返回无效结果')


def _install_host_hooks(plugin_cls, decl, request):
    import dataclasses
    try:
        original_expander = decl.expander_class
        prepare = getattr(decl, 'execution_session_prepare', None)

        def expander_factory(script, config, *, device=None):
            expander = original_expander(script, config, device=device)
            original_main = expander.main_task
            prepared = False

            async def checked_main():
                nonlocal prepared
                spec = await _validate_execution_session(decl, config, request)
                if spec.kind != 'main' and not prepared and callable(prepare):
                    await prepare(script, config)
                    prepared = True
                await original_main()

            expander.main_task = checked_main
            return expander

        plugin_cls.decl = dataclasses.replace(decl, expander_class=expander_factory)
    except Exception as error:
        raise RuntimeError('MAS 执行会话检查接入失败') from error
    try:
        from app.execution_session import rpc_bridge
        accounts = getattr(rpc_bridge, 'Accounts', None)
    except Exception as error:
        if callable(getattr(decl, 'execution_session_used_slots', None)):
            raise RuntimeError('MAS 共享槽查询接入失败') from error
        return
    if accounts is None or getattr(accounts.used_slots, '_yomori_patched', False):
        return

    async def used_slots(self, users):
        from app.execution_session.errors import SessionUnavailable, SessionUnsupported
        if not isinstance(users, (list, tuple, set, frozenset)) or \
                any(not isinstance(uid, str) or not uid for uid in users):
            raise SessionUnavailable('共享槽查询账号列表无效')
        selected = frozenset(users)
        if not selected:
            raise SessionUnavailable('共享槽查询账号列表无效')
        mounted = {
            str(entry.uid)
            for entry in getattr(self, '_mounted_users', {}).values()
            if entry is not None
        }
        if not selected.issubset(mounted):
            raise SessionUnavailable('共享槽查询超出账号租约')
        callback = getattr(decl, 'execution_session_used_slots', None)
        if not callable(callback):
            raise SessionUnsupported('专项未声明共享槽查询')
        script_entry = getattr(self, 'script_entry', None)
        if script_entry is None:
            raise SessionUnavailable('共享槽查询缺少脚本配置')
        local_slots = normalize_slot_indexes(
            callback(script_entry, selected), SessionUnavailable, '共享槽计算结果无效')
        merged = await self.bridge.call(
            'used_slots',
            local_slots=local_slots,
            uids=sorted(selected),
        )
        return set(normalize_slot_indexes(merged, SessionUnavailable, '共享槽合并结果无效'))

    used_slots._yomori_patched = True
    accounts.used_slots = used_slots


def _full_runtime_snapshot(entry):
    """Build the complete model view so default result fields remain writable.

    Yomori stores only the user's edited subset in the task profile; the plugin model
    fills the rest with its own defaults. Upstream RuntimeChanges expects the full
    projection that the main process used to send, so reconstruct it in the Worker.
    """
    from app.models.config import ScriptEntry, UserEntry
    if isinstance(entry, UserEntry):
        from app.config.task_projection import _export_task_input
        return _export_task_input(entry)
    if isinstance(entry, ScriptEntry):
        from app.execution_session.remote_runner import project_worker_script
        return project_worker_script(entry)
    return None


def _bind_log_bridge(bridge, log):
    if log is None:
        return bridge
    original = getattr(bridge, 'call', None)
    if not callable(original):
        return bridge

    async def call(method, *args, **kwargs):
        log.add_secrets_from(kwargs)
        result = await original(method, *args, **kwargs)
        log.add_secrets_from(result)
        return result

    try:
        bridge.call = call
        return bridge
    except (AttributeError, TypeError):
        class _LogBridge:
            def __init__(self, inner):
                self._inner = inner

            async def call(self, method, *args, **kwargs):
                log.add_secrets_from(kwargs)
                result = await self._inner.call(method, *args, **kwargs)
                log.add_secrets_from(result)
                return result

            def __getattr__(self, name):
                return getattr(self._inner, name)

        return _LogBridge(bridge)


async def run(wire, work, options=None, log=None):
    os.environ['AUTO_MAS_LOGFLOW_WORKER'] = '1'
    from app.execution_session.protocol import VERSION, encode, receive
    from app.execution_session import worker_entry as _worker_entry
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
        log.add_secret_fields(request)
        log.add_secrets_from(request)
    try:
        from app.execution_session.errors import SessionUnsupported as _SessionUnsupported
    except Exception:
        _SessionUnsupported = ValueError
    validate_session_envelope(request, _SessionUnsupported)
    request_digest = request.get('plugin_hash')
    declared_package = request.get('plugin_package')
    community = bool(options.get('community') or options.get('--mas-community'))
    schema_probe = request.get('yomori_schema_probe') is True
    if schema_probe and not community:
        raise ValueError('schema probe requires community worker')
    community_record = None
    community_site = None
    if community:
        module, plugin, community_site, community_record = _verify_community_component(
            request, options, with_environment=True)
    else:
        module, plugin = _verify_component(request, options)
    request_package = declared_package
    if request_package is None:
        if community:
            request_package = community_record['package']
        else:
            request_package = 'auto-mas-' + module.replace('_', '-')
    admin_policy = authorize_execution(
        HOME,
        request_package,
        module,
        request.get('execution_privilege'),
        request.get('policy_version'),
        bool(options.get('inherit_admin', False)),
    )
    request['module'] = module
    if community:
        service_plan = _validate_community_service_plugins(
            request, module, community_record, request_digest)
    else:
        service_plan = _validate_service_plugins(request, module, plugin)
    verify_service_plan(admin_policy, service_plan)
    request['service_plugins'] = [
        {
            'name': item['name'],
            'module': item['module'],
            'phase': item['phase'],
            'config': item['config'],
        }
        for item in service_plan
    ]
    await _sanitize_request_setting(request)
    import_roots = [str(plugin)]
    if community_site is not None:
        site_text = str(community_site)
        if site_text not in import_roots:
            import_roots.append(site_text)
    for item in service_plan:
        root = str(item['root'])
        if root not in import_roots:
            import_roots.append(root)
        env_site = item.get('env_site')
        if env_site and env_site not in import_roots:
            import_roots.append(env_site)
    home_text = str(HOME)
    if home_text not in import_roots:
        import_roots.append(home_text)
    for entry in sys.path:
        if entry and entry not in import_roots:
            import_roots.append(entry)
    request['import_roots'] = import_roots
    import_guard = {module: (Path(plugin).resolve(), module)}
    for item in service_plan:
        import_guard[item['module']] = (item['root'], item['module_name'])
    request['paths'] = dict(source_root=str(HOME), work_path=str(work), data_path=str(work / 'data'), cwd=str(work))
    (work / 'data').mkdir(exist_ok=True)
    original_import = getattr(_worker_entry, '_import_plugin_class', None)
    schema_emitted = False
    changes_module = None
    original_runtime_paths = None
    try:
        from app.execution_session import changes as _changes
        original_runtime_paths = _changes.runtime_paths

        def complete_runtime_paths(entry, payload):
            try:
                full = _full_runtime_snapshot(entry)
                if isinstance(full, dict):
                    payload = full
            except Exception:
                pass
            return original_runtime_paths(entry, payload)

        _changes.runtime_paths = complete_runtime_paths
        changes_module = _changes
    except Exception:
        changes_module = None
        original_runtime_paths = None
    if callable(original_import):
        def import_with_host_schema(spec):
            nonlocal schema_emitted
            if not isinstance(spec, str) or spec not in import_guard:
                raise ValueError('untrusted plugin import')
            allowed_root, expected_module = import_guard[spec]
            plugin_cls = original_import(spec)
            verify_loaded_plugin_class(plugin_cls, expected_module, allowed_root)
            if not schema_emitted and isinstance(spec, str) and spec == module:
                schema_emitted = True
                decl = getattr(plugin_cls, 'decl', None)
                verify_script_type(admin_policy, getattr(plugin_cls, 'script_type_key', None))
                schema = _build_plugin_schema(plugin_cls, request, module, request_digest)
                if schema_probe:
                    tree = request.get('tree')
                    info = tree.get('info') if isinstance(tree, dict) else None
                    if not isinstance(info, dict):
                        raise ValueError('schema probe tree info missing')
                    info['script_type'] = schema['script_type']
                request['config'] = _apply_script_constraints(
                    _project_section(request.get('config'), schema['projection']['script']),
                    schema, request.get('yomori_script_root'))
                if log is not None:
                    log.add_secret_fields(schema)
                    log.add_secrets_from(request)
                if decl is not None:
                    _install_host_hooks(plugin_cls, decl, request)
                channel.write(encode({'type': 'host_schema', 'version': _SCHEMA_VERSION, 'schema': schema}))
            return plugin_cls
        _worker_entry._import_plugin_class = import_with_host_schema
    try:
        if schema_probe:
            if not callable(original_import):
                raise RuntimeError('MAS schema probe import hook unavailable')
            saved_cwd = os.getcwd()
            saved_path = list(sys.path)
            try:
                os.chdir(request['paths']['cwd'])
                sys.path[:] = request['import_roots']
                with install_launch_guard(admin_policy is not None):
                    _worker_entry._import_plugin_class(module)
            finally:
                os.chdir(saved_cwd)
                sys.path[:] = saved_path
            if not schema_emitted:
                raise RuntimeError('MAS schema probe did not emit host_schema')
            return 0
        bridge = Bridge(channel, channel)
        if log is not None:
            bridge = _bind_log_bridge(bridge, log)
        with install_launch_guard(admin_policy is not None):
            await serve(request, bridge)
    finally:
        if callable(original_import):
            _worker_entry._import_plugin_class = original_import
        if changes_module is not None and original_runtime_paths is not None:
            changes_module.runtime_paths = original_runtime_paths
    return channel.result


_safe_secret_key = (
    r'(?:password|passwd|pwd|token|secret|cookie|authorization|credential'
    r'|api[_-]?key|access[_-]?key|private[_-]?key|cdk|webhook|session[_-]?token)')
_quoted_secret = re.compile(
    r'(?i)((?:["\']?(?:' + _safe_secret_key + r'|id)["\']?)\s*[:=]\s*)(["\'])(.*?)\2')
_unquoted_secret = re.compile(
    r'(?i)((?:' + _safe_secret_key + r')\s*[:=]\s*)(?!["\']|Bearer\b)([^\s,;]+)')
_bearer_secret = re.compile(r'(?i)(Bearer\s+)[A-Za-z0-9._~+/=-]{8,}')
_hex_token = re.compile(r'\b[0-9a-fA-F]{32}\b')
_prefixed_secret = re.compile(r'(?i)\b(?:sk|ghp|github_pat|xox[baprs])[-_][A-Za-z0-9_-]{12,}\b')


def _redact_patterns(text):
    text = _quoted_secret.sub(lambda m: m.group(1) + m.group(2) + '***' + m.group(2), text)
    text = _bearer_secret.sub(lambda m: m.group(1) + '***', text)
    text = _unquoted_secret.sub(lambda m: m.group(1) + '***', text)
    text = _prefixed_secret.sub('***', text)
    return _hex_token.sub('***', text)


def _normalize_error_summary(text, limit=300):
    text = ''.join(
        ' ' if ord(ch) < 32 or 127 <= ord(ch) <= 159 or 0xD800 <= ord(ch) <= 0xDFFF else ch
        for ch in str(text)
    )
    return ' '.join(text.split())[:limit]


def _error_summary(error, log=None):
    try:
        detail = str(error).strip()
    except Exception:
        detail = ''
    text = f'worker failed: {type(error).__name__}'
    if detail:
        text += ': ' + detail
    try:
        text = log._redact(text) if log is not None else _redact_patterns(text)
    except Exception:
        text = 'worker failed'
    return _normalize_error_summary(text) or 'worker failed'


def _write_error_summary(stream, summary):
    if stream is None or not summary:
        return
    try:
        stream.write(summary + '\n')
        stream.flush()
    except Exception:
        pass


def _read_error_report(path):
    if not isinstance(path, str) or not path:
        return ''
    try:
        with open(path, 'rb') as handle:
            handle.seek(0, os.SEEK_END)
            size = handle.tell()
            handle.seek(max(0, size - 4096))
            data = handle.read(4096)
    except OSError:
        return ''
    text = data.decode('utf-8', 'replace')
    line = next((item.strip() for item in reversed(text.splitlines()) if item.strip()), '')
    if not line:
        return ''
    return _normalize_error_summary(_redact_patterns(line)) or ''


def _forward_limited_child_error(report_path, exit_code, stream):
    if exit_code == 0:
        return
    summary = _read_error_report(report_path)
    if not summary:
        summary = f'worker failed: exit code {exit_code}'
    _write_error_summary(stream, summary)


def _run_limited_child(pipe, extra, error_stream):
    try:
        return limited_child(pipe, extra, error_stream)
    except Exception as error:
        _write_error_summary(error_stream, _error_summary(error))
        return 1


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

    MAX_SECRETS = 1024
    MAX_SECRET_CHARS = 512 * 1024
    MAX_SECRET_DEPTH = 64
    encoding = 'utf-8'
    errors = 'replace'

    def __init__(self, raw, max_bytes=2 * 1024 * 1024):
        self._raw = raw
        self._max_bytes = max_bytes
        self._written = 0
        self._buffer = ''
        self._secrets = []
        self._secret_set = set()
        self._secret_chars = 0
        self._max_secret_length = 0
        self._secrets_dirty = False
        self._secret_paths = {'script': set(), 'user': set(), 'plan': set()}
        self._overflow = False
        self._truncated = False
        self._closed = False
        self.buffer = _SafeBinaryLog(self)

    def isatty(self):
        return False

    def writable(self):
        return True

    @property
    def overflow(self):
        return self._overflow

    def _mark_overflow(self):
        self._overflow = True
        self._secrets = []
        self._secret_set = set()
        self._secret_chars = 0
        self._max_secret_length = 0
        self._secrets_dirty = False

    def add_secret(self, value):
        if self._overflow or not isinstance(value, str):
            return
        if not value or not value.strip() or value in self._secret_set:
            return
        if len(self._secrets) >= self.MAX_SECRETS or \
                len(value) > self.MAX_SECRET_CHARS - self._secret_chars:
            self._mark_overflow()
            return
        self._secret_set.add(value)
        self._secrets.append(value)
        self._secret_chars += len(value)
        if len(value) > self._max_secret_length:
            self._max_secret_length = len(value)
        self._secrets_dirty = True

    def add_secret_fields(self, schema):
        if self._overflow or not isinstance(schema, dict):
            return

        def add(section, group, field):
            if not isinstance(section, str) or not isinstance(group, str) or not isinstance(field, str):
                return
            normalized = section.strip().lower()
            if normalized in ('user', 'users', 'account', 'accounts'):
                normalized = 'user'
            elif normalized in ('plan', 'plans'):
                normalized = 'plan'
            elif normalized in ('script', 'scripts'):
                normalized = 'script'
            else:
                return
            group = group.strip()
            field = field.strip()
            if group and field:
                self._secret_paths.setdefault(normalized, set()).add((group, field))

        def add_entry(section, item):
            if isinstance(item, dict):
                group = item.get('group') or item.get('group_name')
                field = item.get('field') or item.get('field_name') or item.get('name')
                path = item.get('path')
                if (not isinstance(group, str) or not isinstance(field, str)) and isinstance(path, str):
                    parts = path.split('.')
                    if len(parts) == 2:
                        group, field = parts[0], parts[1]
                add(section, group, field)
            elif isinstance(item, (list, tuple)) and len(item) == 2:
                add(section, item[0], item[1])

        declared = schema.get('secret_fields')
        if isinstance(declared, dict):
            for section, items in declared.items():
                if isinstance(items, (list, tuple)):
                    for item in items:
                        add_entry(section, item)
        elif isinstance(declared, list):
            for item in declared:
                if isinstance(item, dict):
                    section = item.get('section') or item.get('scope')
                    if isinstance(section, str):
                        add_entry(section, item)

        entries = schema.get('fields')
        if isinstance(entries, list):
            for item in entries:
                if not isinstance(item, dict):
                    continue
                section = item.get('section') or item.get('scope')
                if not isinstance(section, str):
                    continue
                field = item.get('field') or item.get('field_name') or item.get('name')
                kind = str(item.get('kind') or item.get('type') or '').strip().lower()
                secret = item.get('secret') is True or kind == 'secret' or \
                    _is_secret_key(field if isinstance(field, str) else '') or \
                    _is_secret_key(kind)
                if secret:
                    add_entry(section, item)

    def _collect_value(self, node, depth):
        if self._overflow:
            return
        if depth > self.MAX_SECRET_DEPTH:
            self._mark_overflow()
            return
        if isinstance(node, str):
            self.add_secret(node)
        elif isinstance(node, dict):
            for value in node.values():
                self._collect_value(value, depth + 1)
        elif isinstance(node, (list, tuple)):
            for value in node:
                self._collect_value(value, depth + 1)

    def _scan_section_collection(self, node, depth, section):
        if self._overflow:
            return
        if depth > self.MAX_SECRET_DEPTH:
            self._mark_overflow()
            return
        if isinstance(node, dict):
            for value in node.values():
                self._scan(value, depth + 1, section, None)
        elif isinstance(node, (list, tuple)):
            for value in node:
                self._scan(value, depth + 1, section, None)
        else:
            self._scan(node, depth + 1, None, None)

    def _scan(self, node, depth, section, group):
        if self._overflow:
            return
        if depth > self.MAX_SECRET_DEPTH:
            self._mark_overflow()
            return
        if isinstance(node, dict):
            if section is None:
                for key, value in node.items():
                    name = str(key)
                    lower = name.lower()
                    if lower == 'config':
                        self._scan(value, depth + 1, 'script', None)
                    elif lower in ('snapshot', 'user', 'account'):
                        self._scan(value, depth + 1, 'user', None)
                    elif lower == 'users':
                        self._scan_section_collection(value, depth + 1, 'user')
                    elif lower == 'plans':
                        self._scan_section_collection(value, depth + 1, 'plan')
                    elif _is_secret_key(name):
                        self._collect_value(value, depth + 1)
                    else:
                        self._scan(value, depth + 1, None, None)
            elif group is None:
                for key, value in node.items():
                    name = str(key)
                    if _is_secret_key(name):
                        self._collect_value(value, depth + 1)
                    elif isinstance(value, dict):
                        self._scan(value, depth + 1, section, name)
                    else:
                        self._scan(value, depth + 1, None, None)
            else:
                paths = self._secret_paths.get(section, ())
                for key, value in node.items():
                    name = str(key)
                    if _is_secret_key(name) or (group, name) in paths:
                        self._collect_value(value, depth + 1)
                    else:
                        self._scan(value, depth + 1, None, None)
        elif isinstance(node, (list, tuple)):
            for item in node:
                if self._overflow:
                    return
                if section is None:
                    self._scan(item, depth + 1, None, None)
                elif group is None:
                    self._scan_section_collection(item, depth + 1, section)
                else:
                    self._scan(item, depth + 1, None, None)

    def add_secrets_from(self, node, depth=0):
        self._scan(node, depth, None, None)

    def _redact(self, text):
        if self._overflow:
            if not text:
                return text
            return '***\n' if text.endswith('\n') else '***'
        if self._secrets_dirty:
            self._secrets.sort(key=len, reverse=True)
            self._secrets_dirty = False
        for secret in self._secrets:
            text = text.replace(secret, '***')
        return _redact_patterns(text)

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
    host_stderr = sys.stderr
    if len(sys.argv) < 2:
        return 2
    pipe = sys.argv[1]
    if not _PIPE.fullmatch(pipe):
        return 2
    try:
        options = parse_options(sys.argv[2:])
    except ValueError:
        return 2
    if options['inherit_admin'] and options['limited']:
        return 2
    if options['community'] and options['inherit_admin']:
        return 2
    if not options['inherit_admin'] and not options['limited'] and ct.windll.shell32.IsUserAnAdmin():
        # Ordinary tasks always drop to the linked token. Only an executor-confirmed
        # --inherit-admin Worker may import an allowlisted plugin with existing rights.
        extra = []
        if options['community']:
            extra.append('--mas-community')
        for name in ('--mas-package', '--mas-module', '--mas-hash', '--mas-runtime'):
            if name in options:
                extra.extend((name, options[name]))
        return _run_limited_child(pipe, extra, host_stderr)
    log_stream = None
    safe = None
    try:
        with tempfile.TemporaryDirectory(prefix='YomoriMas-', ignore_cleanup_errors=True) as folder:
            log_stream = _log_file()
            safe = _SafeLog(log_stream)
            sys.stdout = safe
            sys.stderr = safe
            with open('\\\\.\\pipe\\' + pipe, 'r+b', buffering=0) as pipe_stream:
                wire = _PipeWire(pipe_stream)
                return asyncio.run(run(wire, Path(folder), options, log=safe))
    except BaseException as error:
        # Keep failures on the error channel; never write text into the protocol pipe.
        message = _error_summary(error, safe)
        try:
            if safe is not None:
                safe.write(message + '\n')
                safe.flush()
            elif log_stream is not None:
                log_stream.write((message + '\n').encode('utf-8'))
                log_stream.flush()
        except Exception:
            pass
        _write_error_summary(host_stderr, message)
        return 1
    finally:
        os.chdir(HOME)
        try:
            if safe is not None:
                safe.close()
            elif log_stream is not None:
                log_stream.close()
        except Exception:
            pass


if __name__ == '__main__':
    sys.exit(main())
