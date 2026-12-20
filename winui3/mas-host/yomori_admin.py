"""Trusted execution-privilege policy for MAS Workers."""
import ctypes as ct
from ctypes import wintypes as wt
import json
import os
from pathlib import Path
import re


POLICY_VERSION = 1
INHERIT_ADMIN = 'inherit-admin'
ORDINARY = 'ordinary'
POLICY_FILE = 'admin_policy.json'
MAX_POLICY_BYTES = 64 * 1024
MAX_POLICY_PLUGINS = 64

_PACKAGE = re.compile(r'auto-mas-[a-z0-9][a-z0-9-]{0,80}')
_MODULE = re.compile(r'[a-z_][a-z0-9_]{0,63}')
_DIGEST = re.compile(r'[a-f0-9]{40}')
_REPOSITORY = re.compile(r'https://github\.com/AUTO-MAS-Project/[A-Za-z0-9._-]{1,100}')
_TOP_LEVEL_KEYS = frozenset(('version', 'plugins'))
_PLUGIN_KEYS = frozenset(('module', 'script_type', 'repository', 'ref'))
_NON_USER_SIDS = frozenset(('S-1-5-18', 'S-1-5-19', 'S-1-5-20'))


def _pairs_without_duplicates(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError('duplicate administrator policy field')
        result[key] = value
    return result


def _parse_constant(_value):
    raise ValueError('invalid administrator policy number')


def _within(path, root):
    try:
        path.relative_to(root)
        return True
    except ValueError:
        return False


def _valid_script_type(value):
    return isinstance(value, str) and 0 < len(value) <= 128 and \
        all(ord(ch) >= 32 and ord(ch) != 127 for ch in value)


def _validate_policy(document):
    if not isinstance(document, dict) or set(document) != _TOP_LEVEL_KEYS:
        raise ValueError('invalid administrator policy fields')
    version = document.get('version')
    if type(version) is not int or version != POLICY_VERSION:
        raise ValueError('unsupported administrator policy version')
    plugins = document.get('plugins')
    if not isinstance(plugins, dict) or len(plugins) > MAX_POLICY_PLUGINS:
        raise ValueError('invalid administrator policy plugins')
    normalized = {}
    for package, entry in plugins.items():
        if not isinstance(package, str) or not _PACKAGE.fullmatch(package):
            raise ValueError('invalid administrator policy package')
        if not isinstance(entry, dict) or set(entry) != _PLUGIN_KEYS:
            raise ValueError('invalid administrator policy plugin fields')
        module = entry.get('module')
        script_type = entry.get('script_type')
        repository = entry.get('repository')
        ref = entry.get('ref')
        if not isinstance(module, str) or not _MODULE.fullmatch(module):
            raise ValueError('invalid administrator policy module')
        if not _valid_script_type(script_type):
            raise ValueError('invalid administrator policy script type')
        if not isinstance(repository, str) or not _REPOSITORY.fullmatch(repository) or \
                repository.endswith('.git'):
            raise ValueError('invalid administrator policy repository')
        if not isinstance(ref, str) or not _DIGEST.fullmatch(ref):
            raise ValueError('invalid administrator policy revision')
        normalized[package] = {
            'module': module,
            'script_type': script_type,
            'repository': repository,
            'ref': ref,
        }
    if not normalized:
        raise ValueError('administrator policy has no plugins')
    return {'version': POLICY_VERSION, 'plugins': normalized}


def load_policy(runtime_root):
    root = Path(runtime_root).resolve()
    path = root / POLICY_FILE
    try:
        if path.is_symlink():
            raise ValueError('administrator policy cannot be a symbolic link')
        resolved = path.resolve(strict=True)
    except OSError as error:
        raise ValueError('administrator policy missing') from error
    if not _within(resolved, root) or not resolved.is_file():
        raise ValueError('invalid administrator policy path')
    try:
        size = resolved.stat().st_size
        if size <= 0 or size > MAX_POLICY_BYTES:
            raise ValueError('invalid administrator policy size')
        raw = resolved.read_text('utf8')
        document = json.loads(
            raw,
            object_pairs_hook=_pairs_without_duplicates,
            parse_constant=_parse_constant,
        )
    except (OSError, UnicodeError, json.JSONDecodeError) as error:
        raise ValueError('invalid administrator policy') from error
    return _validate_policy(document)


def _process_identity():
    if os.name != 'nt':
        raise RuntimeError('administrator execution requires Windows')
    kernel32 = ct.WinDLL('kernel32', use_last_error=True)
    advapi32 = ct.WinDLL('advapi32', use_last_error=True)
    kernel32.GetCurrentProcess.restype = wt.HANDLE
    kernel32.CloseHandle.argtypes = [wt.HANDLE]
    kernel32.ProcessIdToSessionId.argtypes = [wt.DWORD, ct.POINTER(wt.DWORD)]
    kernel32.LocalFree.argtypes = [wt.HLOCAL]
    advapi32.OpenProcessToken.argtypes = [wt.HANDLE, wt.DWORD, ct.POINTER(wt.HANDLE)]
    advapi32.GetTokenInformation.argtypes = [
        wt.HANDLE, ct.c_int, ct.c_void_p, wt.DWORD, ct.POINTER(wt.DWORD)]
    advapi32.ConvertSidToStringSidW.argtypes = [ct.c_void_p, ct.POINTER(wt.LPWSTR)]

    class SidAndAttributes(ct.Structure):
        _fields_ = [('sid', ct.c_void_p), ('attributes', wt.DWORD)]

    class TokenUser(ct.Structure):
        _fields_ = [('user', SidAndAttributes)]

    token = wt.HANDLE()
    if not advapi32.OpenProcessToken(kernel32.GetCurrentProcess(), 0x0008, ct.byref(token)):
        raise ct.WinError(ct.get_last_error())
    sid_text = None
    try:
        elevated = wt.DWORD()
        returned = wt.DWORD()
        if not advapi32.GetTokenInformation(
                token, 20, ct.byref(elevated), ct.sizeof(elevated), ct.byref(returned)):
            raise ct.WinError(ct.get_last_error())
        size = wt.DWORD()
        advapi32.GetTokenInformation(token, 1, None, 0, ct.byref(size))
        if not size.value or size.value > 64 * 1024:
            raise ValueError('invalid process user token')
        buffer = (ct.c_ubyte * size.value)()
        if not advapi32.GetTokenInformation(token, 1, buffer, size, ct.byref(returned)):
            raise ct.WinError(ct.get_last_error())
        user = ct.cast(buffer, ct.POINTER(TokenUser)).contents
        sid_pointer = wt.LPWSTR()
        if not advapi32.ConvertSidToStringSidW(user.user.sid, ct.byref(sid_pointer)):
            raise ct.WinError(ct.get_last_error())
        try:
            sid_text = sid_pointer.value
        finally:
            kernel32.LocalFree(sid_pointer)
        session = wt.DWORD()
        if not kernel32.ProcessIdToSessionId(os.getpid(), ct.byref(session)):
            raise ct.WinError(ct.get_last_error())
        return {
            'elevated': bool(elevated.value),
            'sid': sid_text,
            'session': int(session.value),
        }
    finally:
        kernel32.CloseHandle(token)


def _require_admin_identity(identity):
    if not isinstance(identity, dict):
        raise ValueError('administrator Worker identity unavailable')
    if identity.get('elevated') is not True:
        raise ValueError('管理员插件需要已提升的会话代理，当前 Worker 不是管理员身份')
    sid = identity.get('sid')
    if not isinstance(sid, str) or not sid or sid in _NON_USER_SIDS:
        raise ValueError('管理员插件不能以系统服务身份运行')
    session = identity.get('session')
    if type(session) is not int or session <= 0:
        raise ValueError('管理员插件必须在交互用户会话中运行')


def authorize_execution(
        runtime_root, package, module, execution_privilege, policy_version,
        inherit_admin, identity_probe=None):
    """Resolve and verify the privilege profile without importing plugin code."""
    if inherit_admin:
        if execution_privilege != INHERIT_ADMIN:
            raise ValueError('继承管理员权限必须由主控明确声明')
        if type(policy_version) is not int or policy_version != POLICY_VERSION:
            raise ValueError('管理员策略版本与请求不符')
        policy = load_policy(runtime_root)
        entry = policy['plugins'].get(package)
        if entry is None:
            raise ValueError('插件不在固定管理员策略中')
        if entry['module'] != module:
            raise ValueError('插件模块与固定管理员策略不符')
        identity = (identity_probe or _process_identity)()
        _require_admin_identity(identity)
        return entry

    if execution_privilege is None:
        privilege = ORDINARY
    elif isinstance(execution_privilege, str) and \
            execution_privilege in (ORDINARY, INHERIT_ADMIN):
        privilege = execution_privilege
    else:
        raise ValueError('无效的插件执行权限档')
    if privilege != ORDINARY:
        raise ValueError('未获执行器确认，不能继承管理员权限')
    if policy_version is not None and (
            type(policy_version) is not int or policy_version != POLICY_VERSION):
        raise ValueError('插件策略版本无效')
    return None


def verify_script_type(policy_entry, actual):
    if policy_entry is None:
        return
    expected = policy_entry.get('script_type')
    if not isinstance(actual, str) or actual != expected:
        raise ValueError('插件脚本类型与固定管理员策略不符')


def verify_service_plan(policy_entry, service_plan):
    if policy_entry is not None and service_plan:
        raise ValueError('管理员策略插件不能加载其他服务插件')


def install_launch_guard(inherit_admin, process_manager_cls=None, windows_platform_cls=None):
    """Return a context manager that prevents upstream helpers from invoking UAC."""
    if process_manager_cls is None:
        try:
            from app.utils.common.process.manager import ProcessManager as process_manager_cls
        except ImportError:
            if inherit_admin:
                raise
            process_manager_cls = None
    if windows_platform_cls is None:
        try:
            from app.utils.windows.process import WindowsProcessPlatform as windows_platform_cls
        except ImportError:
            windows_platform_cls = None

    class Guard:
        def __enter__(self):
            self._original_open = (
                process_manager_cls.open_process if process_manager_cls is not None else None)
            self._original_prepare = None
            guard = self

            async def open_process_without_uac(manager, program, *args, **kwargs):
                if kwargs.get('elevated'):
                    if not inherit_admin:
                        raise PermissionError('普通 MAS 插件不能申请管理员权限')
                    kwargs['elevated'] = False
                return await guard._original_open(manager, program, *args, **kwargs)

            if process_manager_cls is not None:
                process_manager_cls.open_process = open_process_without_uac
            if windows_platform_cls is not None:
                self._original_prepare = windows_platform_cls.prepare_elevated

                def reject_uac(*_args, **_kwargs):
                    raise PermissionError('MAS Worker 禁止调用 UAC 提权')

                windows_platform_cls.prepare_elevated = staticmethod(reject_uac)
            return self

        def __exit__(self, _exc_type, _exc, _tb):
            if process_manager_cls is not None and self._original_open is not None:
                process_manager_cls.open_process = self._original_open
            if windows_platform_cls is not None and self._original_prepare is not None:
                windows_platform_cls.prepare_elevated = staticmethod(self._original_prepare)
            return False

    return Guard()
