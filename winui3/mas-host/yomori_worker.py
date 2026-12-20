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
    options = {'limited': False, 'inherit_admin': False}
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
        elif name in ('--mas-package', '--mas-module', '--mas-hash', '--mas-runtime') and index + 1 < len(args):
            if name in options:
                raise ValueError('duplicate worker argument')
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
    module, plugin = _verify_component(request, options)
    request_package = declared_package
    if request_package is None:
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
    for item in service_plan:
        root = str(item['root'])
        if root not in import_roots:
            import_roots.append(root)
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
    if options['inherit_admin'] and options['limited']:
        return 2
    if not options['inherit_admin'] and not options['limited'] and ct.windll.shell32.IsUserAnAdmin():
        # Ordinary tasks always drop to the linked token. Only an executor-confirmed
        # --inherit-admin Worker may import an allowlisted plugin with existing rights.
        extra = []
        for name in ('--mas-package', '--mas-module', '--mas-hash', '--mas-runtime'):
            if name in options:
                extra.extend((name, options[name]))
        return limited_child(pipe, extra)
    with tempfile.TemporaryDirectory(prefix='YomoriMas-', ignore_cleanup_errors=True) as folder:
        stream = None
        safe = None
        try:
            stream = _log_file()
            safe = _SafeLog(stream)
            sys.stdout = safe
            sys.stderr = safe
            with open('\\\\.\\pipe\\' + pipe, 'r+b', buffering=0) as stream:
                wire = _PipeWire(stream)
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
