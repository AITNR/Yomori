"""Optional isolated private Worker memory acceptance for the Windows runner."""
import ctypes
from ctypes import wintypes as wt
import hashlib
import json
import ntpath
import os
from pathlib import Path
import platform
import re
import subprocess
import sys
import threading
import time
import uuid


SCHEMA = 'yomori.mas.worker_memory.v1'
REPORT_BEGIN = 'YOMORI_MAS_MEASURE_REPORT_BEGIN'
REPORT_END = 'YOMORI_MAS_MEASURE_REPORT_END'
DEFAULT_LOADS = (1, 2, 4)
DEFAULT_WINDOW_SECONDS = 8.0
DEFAULT_INTERVAL_SECONDS = 0.25
DEFAULT_WARMUP_SECONDS = 2.0
DEFAULT_RESIDUAL_SECONDS = 60.0
DEFAULT_RESIDUAL_INTERVAL_SECONDS = 1.0
DEFAULT_STARTUP_TIMEOUT_SECONDS = 90.0
DEFAULT_SHUTDOWN_TIMEOUT_SECONDS = 30.0
MAX_FRAME = 32 * 1024 * 1024
PIPE_PREFIX = 'YomoriMas_'
PROBE_PACKAGE = 'auto-mas-yomori-memory-probe'
PROBE_MODULE = 'memory_probe_adapter'
PROBE_SCRIPT_TYPE = 'YomoriMemoryProbe'
WORKER_LOG_PREFIX = 'memory-worker-'

PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
SYNCHRONIZE = 0x00100000
PROCESS_TERMINATE = 0x0001
WAIT_OBJECT_0 = 0
WAIT_TIMEOUT = 258
WAIT_FAILED = 0xFFFFFFFF
INFINITE = 0xFFFFFFFF
ERROR_IO_PENDING = 997
ERROR_OPERATION_ABORTED = 995
ERROR_BROKEN_PIPE = 109
ERROR_NO_DATA = 232
ERROR_PIPE_NOT_CONNECTED = 233
ERROR_NO_MORE_FILES = 18
ERROR_PIPE_CONNECTED = 535
ERROR_NO_SUCH_LOGON_SESSION = 1312
PIPE_ACCESS_DUPLEX = 0x00000003
FILE_FLAG_OVERLAPPED = 0x40000000
FILE_FLAG_FIRST_PIPE_INSTANCE = 0x00080000
PIPE_REJECT_REMOTE_CLIENTS = 0x00000008
INVALID_HANDLE_VALUE = ctypes.c_void_p(-1).value
PIPE_IO_TIMEOUT_SECONDS = 300.0
EOF_ERRORS = (
    ERROR_BROKEN_PIPE,
    ERROR_NO_DATA,
    ERROR_PIPE_NOT_CONNECTED,
    ERROR_OPERATION_ABORTED,
)

PDH_FMT_LARGE = 0x00000400
PDH_MORE_DATA = 0x800007D2
PDH_STATUS_OK = 0

NO_LOGON_SESSION_FALLBACK_REASON = (
    'ERROR_NO_SUCH_LOGON_SESSION (WinError 1312) while creating the '
    'linked limited-token Worker')
NO_LOGON_SESSION_FALLBACK_LIMITATIONS = [
    'The memory acceptance Worker used the current process token because the '
    'linked limited-token Worker could not be created in this logon session.',
    'If the acceptance process is elevated, fallback Workers are elevated too; '
    'this run does not prove ordinary-token plugin isolation or least-privilege execution.',
    'This test-only fallback does not change production ordinary Workers, which still '
    'fail instead of inheriting an elevated token.',
]


class _PROCESSENTRY32W(ctypes.Structure):
    _fields_ = [
        ('dwSize', wt.DWORD),
        ('cntUsage', wt.DWORD),
        ('th32ProcessID', wt.DWORD),
        ('th32DefaultHeapID', ctypes.c_size_t),
        ('th32ModuleID', wt.DWORD),
        ('cntThreads', wt.DWORD),
        ('th32ParentProcessID', wt.DWORD),
        ('pcPriClassBase', wt.LONG),
        ('dwFlags', wt.DWORD),
        ('szExeFile', wt.WCHAR * 260),
    ]


class _OVERLAPPED(ctypes.Structure):
    _fields_ = [
        ('Internal', ctypes.c_size_t),
        ('InternalHigh', ctypes.c_size_t),
        ('Offset', wt.DWORD),
        ('OffsetHigh', wt.DWORD),
        ('hEvent', wt.HANDLE),
    ]


class _PDH_FMT_COUNTERVALUE_UNION(ctypes.Union):
    _fields_ = [
        ('long_value', wt.LONG),
        ('double_value', ctypes.c_double),
        ('large_value', ctypes.c_longlong),
        ('string_value', wt.LPWSTR),
    ]


class _PDH_FMT_COUNTERVALUE(ctypes.Structure):
    _fields_ = [
        ('CStatus', wt.DWORD),
        ('value', _PDH_FMT_COUNTERVALUE_UNION),
    ]


class _PDH_FMT_COUNTERVALUE_ITEM_W(ctypes.Structure):
    _fields_ = [
        ('szName', wt.LPWSTR),
        ('FmtValue', _PDH_FMT_COUNTERVALUE),
    ]


class _Win32:
    def __init__(self):
        if sys.platform != 'win32':
            raise RuntimeError('Worker memory acceptance requires Windows')
        self.kernel32 = ctypes.WinDLL('kernel32', use_last_error=True)
        self._configure()

    def _configure(self):
        kernel32 = self.kernel32
        kernel32.CreateNamedPipeW.argtypes = [
            wt.LPCWSTR, wt.DWORD, wt.DWORD, wt.DWORD,
            wt.DWORD, wt.DWORD, wt.DWORD, ctypes.c_void_p,
        ]
        kernel32.CreateNamedPipeW.restype = wt.HANDLE
        kernel32.ConnectNamedPipe.argtypes = [wt.HANDLE, ctypes.c_void_p]
        kernel32.ConnectNamedPipe.restype = wt.BOOL
        kernel32.CreateEventW.argtypes = [
            ctypes.c_void_p, wt.BOOL, wt.BOOL, wt.LPCWSTR,
        ]
        kernel32.CreateEventW.restype = wt.HANDLE
        kernel32.GetOverlappedResult.argtypes = [
            wt.HANDLE, ctypes.POINTER(_OVERLAPPED), ctypes.POINTER(wt.DWORD),
            wt.BOOL,
        ]
        kernel32.GetOverlappedResult.restype = wt.BOOL
        kernel32.CancelIoEx.argtypes = [wt.HANDLE, ctypes.c_void_p]
        kernel32.CancelIoEx.restype = wt.BOOL
        kernel32.GetNamedPipeClientProcessId.argtypes = [
            wt.HANDLE, ctypes.POINTER(wt.DWORD),
        ]
        kernel32.GetNamedPipeClientProcessId.restype = wt.BOOL
        kernel32.ReadFile.argtypes = [
            wt.HANDLE, ctypes.c_void_p, wt.DWORD,
            ctypes.POINTER(wt.DWORD), ctypes.c_void_p,
        ]
        kernel32.ReadFile.restype = wt.BOOL
        kernel32.WriteFile.argtypes = [
            wt.HANDLE, ctypes.c_void_p, wt.DWORD,
            ctypes.POINTER(wt.DWORD), ctypes.c_void_p,
        ]
        kernel32.WriteFile.restype = wt.BOOL
        kernel32.CloseHandle.argtypes = [wt.HANDLE]
        kernel32.CloseHandle.restype = wt.BOOL
        kernel32.OpenProcess.argtypes = [wt.DWORD, wt.BOOL, wt.DWORD]
        kernel32.OpenProcess.restype = wt.HANDLE
        kernel32.GetProcessTimes.argtypes = [
            wt.HANDLE,
            ctypes.POINTER(wt.FILETIME),
            ctypes.POINTER(wt.FILETIME),
            ctypes.POINTER(wt.FILETIME),
            ctypes.POINTER(wt.FILETIME),
        ]
        kernel32.GetProcessTimes.restype = wt.BOOL
        kernel32.QueryFullProcessImageNameW.argtypes = [
            wt.HANDLE, wt.DWORD, wt.LPWSTR, ctypes.POINTER(wt.DWORD),
        ]
        kernel32.QueryFullProcessImageNameW.restype = wt.BOOL
        kernel32.WaitForSingleObject.argtypes = [wt.HANDLE, wt.DWORD]
        kernel32.WaitForSingleObject.restype = wt.DWORD
        kernel32.TerminateProcess.argtypes = [wt.HANDLE, wt.UINT]
        kernel32.TerminateProcess.restype = wt.BOOL
        kernel32.CreateToolhelp32Snapshot.argtypes = [wt.DWORD, wt.DWORD]
        kernel32.CreateToolhelp32Snapshot.restype = wt.HANDLE
        kernel32.Process32FirstW.argtypes = [
            wt.HANDLE, ctypes.POINTER(_PROCESSENTRY32W),
        ]
        kernel32.Process32FirstW.restype = wt.BOOL
        kernel32.Process32NextW.argtypes = [
            wt.HANDLE, ctypes.POINTER(_PROCESSENTRY32W),
        ]
        kernel32.Process32NextW.restype = wt.BOOL

    def create_pipe(self, name):
        handle = self.kernel32.CreateNamedPipeW(
            '\\\\.\\pipe\\' + name,
            PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE
            | FILE_FLAG_OVERLAPPED,
            PIPE_REJECT_REMOTE_CLIENTS,
            1,
            65536,
            65536,
            0,
            None,
        )
        if not handle or handle == INVALID_HANDLE_VALUE:
            error = ctypes.get_last_error()
            raise OSError(error, f'CreateNamedPipeW failed ({error})')
        return handle

    def _event(self):
        event = self.kernel32.CreateEventW(None, True, False, None)
        if not event:
            error = ctypes.get_last_error()
            raise OSError(error, f'CreateEventW failed ({error})')
        return event

    def _wait_overlapped(self, handle, overlapped, event, timeout_seconds):
        if timeout_seconds is None:
            status = self.kernel32.WaitForSingleObject(event, INFINITE)
            if status == WAIT_FAILED:
                return False, 0, ctypes.get_last_error()
        else:
            deadline = time.perf_counter() + timeout_seconds
            while True:
                remaining = deadline - time.perf_counter()
                if remaining <= 0:
                    self.kernel32.CancelIoEx(handle, ctypes.byref(overlapped))
                    return False, 0, 'timeout'
                wait_ms = max(1, min(250, int(remaining * 1000.0)))
                status = self.kernel32.WaitForSingleObject(event, wait_ms)
                if status == WAIT_OBJECT_0:
                    break
                if status == WAIT_TIMEOUT:
                    continue
                return False, 0, ctypes.get_last_error()
        transferred = wt.DWORD(0)
        if not self.kernel32.GetOverlappedResult(
                handle, ctypes.byref(overlapped), ctypes.byref(transferred), False):
            return False, int(transferred.value), ctypes.get_last_error()
        return True, int(transferred.value), 0

    def connect_pipe(self, handle, timeout_seconds=PIPE_IO_TIMEOUT_SECONDS):
        event = self._event()
        overlapped = _OVERLAPPED()
        overlapped.hEvent = event
        try:
            connected = self.kernel32.ConnectNamedPipe(
                handle, ctypes.byref(overlapped))
            if connected:
                return True, 0
            error = ctypes.get_last_error()
            if error == ERROR_PIPE_CONNECTED:
                return True, 0
            if error != ERROR_IO_PENDING:
                return False, error
            ok, _, error = self._wait_overlapped(
                handle, overlapped, event, timeout_seconds)
            return ok, error
        finally:
            self.kernel32.CloseHandle(event)

    def pipe_client_pid(self, handle):
        pid = wt.DWORD(0)
        if not self.kernel32.GetNamedPipeClientProcessId(handle, ctypes.byref(pid)):
            error = ctypes.get_last_error()
            raise OSError(error, f'GetNamedPipeClientProcessId failed ({error})')
        if not pid.value:
            raise RuntimeError('named pipe client PID is zero')
        return int(pid.value)

    def read_pipe(self, handle, count, timeout_seconds=PIPE_IO_TIMEOUT_SECONDS):
        chunks = []
        remaining = count
        while remaining:
            size = min(remaining, 65536)
            buffer = ctypes.create_string_buffer(size)
            received = wt.DWORD(0)
            event = self._event()
            overlapped = _OVERLAPPED()
            overlapped.hEvent = event
            try:
                if self.kernel32.ReadFile(
                        handle, buffer, size, ctypes.byref(received),
                        ctypes.byref(overlapped)):
                    got = int(received.value)
                else:
                    error = ctypes.get_last_error()
                    if error in EOF_ERRORS:
                        return None
                    if error != ERROR_IO_PENDING:
                        raise OSError(error, f'ReadFile failed ({error})')
                    ok, got, error = self._wait_overlapped(
                        handle, overlapped, event, timeout_seconds)
                    if not ok:
                        if error == 'timeout':
                            raise TimeoutError('named pipe read timed out')
                        if error in EOF_ERRORS:
                            return None
                        raise OSError(
                            error, f'GetOverlappedResult read failed ({error})')
            finally:
                self.kernel32.CloseHandle(event)
            if not got:
                return None
            chunks.append(buffer.raw[:got])
            remaining -= got
        return b''.join(chunks)

    def write_pipe(self, handle, payload, timeout_seconds=PIPE_IO_TIMEOUT_SECONDS):
        offset = 0
        while offset < len(payload):
            chunk = payload[offset:]
            buffer = ctypes.create_string_buffer(chunk, len(chunk))
            written = wt.DWORD(0)
            event = self._event()
            overlapped = _OVERLAPPED()
            overlapped.hEvent = event
            try:
                if self.kernel32.WriteFile(
                        handle, buffer, len(chunk), ctypes.byref(written),
                        ctypes.byref(overlapped)):
                    got = int(written.value)
                else:
                    error = ctypes.get_last_error()
                    if error in EOF_ERRORS:
                        raise EOFError('named pipe closed while writing')
                    if error != ERROR_IO_PENDING:
                        raise OSError(error, f'WriteFile failed ({error})')
                    ok, got, error = self._wait_overlapped(
                        handle, overlapped, event, timeout_seconds)
                    if not ok:
                        if error == 'timeout':
                            raise TimeoutError('named pipe write timed out')
                        if error in EOF_ERRORS:
                            raise EOFError('named pipe closed while writing')
                        raise OSError(
                            error, f'GetOverlappedResult write failed ({error})')
            finally:
                self.kernel32.CloseHandle(event)
            if not got:
                raise EOFError('named pipe closed while writing')
            offset += got

    def close_handle(self, handle):
        if handle:
            self.kernel32.CloseHandle(handle)

    def open_process(self, pid):
        handle = self.kernel32.OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, False, pid)
        if not handle or handle == INVALID_HANDLE_VALUE:
            error = ctypes.get_last_error()
            raise OSError(error, f'OpenProcess failed for PID {pid} ({error})')
        return handle

    def image_from_handle(self, handle):
        buffer = ctypes.create_unicode_buffer(32768)
        length = wt.DWORD(len(buffer))
        if not self.kernel32.QueryFullProcessImageNameW(
                handle, 0, buffer, ctypes.byref(length)):
            error = ctypes.get_last_error()
            if error:
                return None
        return buffer.value or None

    def creation_time(self, handle):
        created = wt.FILETIME()
        exited = wt.FILETIME()
        kernel = wt.FILETIME()
        user = wt.FILETIME()
        if not self.kernel32.GetProcessTimes(
                handle, ctypes.byref(created), ctypes.byref(exited),
                ctypes.byref(kernel), ctypes.byref(user)):
            return None
        return (int(created.dwHighDateTime) << 32) | int(created.dwLowDateTime)

    def process_creation_time(self, pid):
        handle = self.kernel32.OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION, False, pid)
        if not handle or handle == INVALID_HANDLE_VALUE:
            return None
        try:
            return self.creation_time(handle)
        finally:
            self.kernel32.CloseHandle(handle)

    def process_image(self, pid, handle=None):
        owned = handle is None
        if owned:
            try:
                handle = self.kernel32.OpenProcess(
                    PROCESS_QUERY_LIMITED_INFORMATION, False, pid)
            except Exception:
                handle = None
            if not handle or handle == INVALID_HANDLE_VALUE:
                return None
        try:
            return self.image_from_handle(handle)
        finally:
            if owned and handle:
                self.kernel32.CloseHandle(handle)

    def wait_process(self, handle, timeout_ms):
        return int(self.kernel32.WaitForSingleObject(handle, timeout_ms))

    def terminate_process(self, handle):
        return bool(self.kernel32.TerminateProcess(handle, 1))

    def snapshot_processes(self):
        handle = self.kernel32.CreateToolhelp32Snapshot(0x00000002, 0)
        if not handle or handle == INVALID_HANDLE_VALUE:
            error = ctypes.get_last_error()
            raise OSError(error, f'CreateToolhelp32Snapshot failed ({error})')
        processes = {}
        try:
            entry = _PROCESSENTRY32W()
            entry.dwSize = ctypes.sizeof(_PROCESSENTRY32W)
            ok = self.kernel32.Process32FirstW(handle, ctypes.byref(entry))
            if not ok:
                error = ctypes.get_last_error()
                if error not in (0, ERROR_NO_MORE_FILES):
                    raise OSError(error, f'Process32FirstW failed ({error})')
                return processes
            while ok:
                pid = int(entry.th32ProcessID)
                if pid:
                    processes[pid] = {
                        'pid': pid,
                        'ppid': int(entry.th32ParentProcessID),
                        'exe': entry.szExeFile,
                    }
                ok = self.kernel32.Process32NextW(handle, ctypes.byref(entry))
                if not ok:
                    error = ctypes.get_last_error()
                    if error not in (0, ERROR_NO_MORE_FILES):
                        raise OSError(error, f'Process32NextW failed ({error})')
                    break
        finally:
            self.kernel32.CloseHandle(handle)
        return processes


class _PdhSampler:
    COUNTERS = (
        ('id_process', '\\Process(*)\\ID Process'),
        ('private_working_set', '\\Process(*)\\Working Set - Private'),
        ('private_commit', '\\Process(*)\\Private Bytes'),
        ('working_set', '\\Process(*)\\Working Set'),
        ('peak_working_set', '\\Process(*)\\Working Set Peak'),
        ('peak_commit', '\\Process(*)\\Page File Bytes Peak'),
    )

    def __init__(self):
        if sys.platform != 'win32':
            raise RuntimeError('PDH sampling requires Windows')
        self.pdh = ctypes.WinDLL('pdh', use_last_error=True)
        self.pdh.PdhOpenQueryW.argtypes = [
            wt.LPCWSTR, ctypes.c_size_t, ctypes.POINTER(ctypes.c_void_p),
        ]
        self.pdh.PdhOpenQueryW.restype = wt.LONG
        self.pdh.PdhAddEnglishCounterW.argtypes = [
            ctypes.c_void_p, wt.LPCWSTR, ctypes.c_size_t,
            ctypes.POINTER(ctypes.c_void_p),
        ]
        self.pdh.PdhAddEnglishCounterW.restype = wt.LONG
        self.pdh.PdhCollectQueryData.argtypes = [ctypes.c_void_p]
        self.pdh.PdhCollectQueryData.restype = wt.LONG
        self.pdh.PdhGetFormattedCounterArrayW.argtypes = [
            ctypes.c_void_p, wt.DWORD, ctypes.POINTER(wt.DWORD),
            ctypes.POINTER(wt.DWORD), ctypes.c_void_p,
        ]
        self.pdh.PdhGetFormattedCounterArrayW.restype = wt.LONG
        self.pdh.PdhCloseQuery.argtypes = [ctypes.c_void_p]
        self.pdh.PdhCloseQuery.restype = wt.LONG
        self.query = ctypes.c_void_p()
        self.counters = {}
        self._closed = False
        status = self.pdh.PdhOpenQueryW(
            None, 0, ctypes.byref(self.query))
        if int(status) & 0xffffffff != PDH_STATUS_OK:
            raise RuntimeError(f'PDH PdhOpenQueryW failed: 0x{int(status) & 0xffffffff:08X}')
        try:
            for key, path in self.COUNTERS:
                counter = ctypes.c_void_p()
                status = self.pdh.PdhAddEnglishCounterW(
                    self.query, path, 0, ctypes.byref(counter))
                if int(status) & 0xffffffff != PDH_STATUS_OK:
                    raise RuntimeError(
                        f'PDH PdhAddEnglishCounterW failed for {path}: '
                        f'0x{int(status) & 0xffffffff:08X}')
                self.counters[key] = counter
        except Exception:
            self.close()
            raise

    def close(self):
        if not self._closed:
            self._closed = True
            self.pdh.PdhCloseQuery(self.query)

    def collect(self):
        status = int(self.pdh.PdhCollectQueryData(self.query)) & 0xffffffff
        if status != PDH_STATUS_OK:
            raise RuntimeError(f'PDH PdhCollectQueryData failed: 0x{status:08X}')

    def _counter_values(self, counter):
        needed = wt.DWORD(0)
        items = wt.DWORD(0)
        status = int(self.pdh.PdhGetFormattedCounterArrayW(
            counter, PDH_FMT_LARGE,
            ctypes.byref(needed), ctypes.byref(items), None,
        )) & 0xffffffff
        if status != PDH_MORE_DATA:
            raise RuntimeError(
                f'PDH PdhGetFormattedCounterArrayW probe failed: 0x{status:08X}')
        size = needed.value
        for _ in range(4):
            buffer = ctypes.create_string_buffer(size)
            capacity = wt.DWORD(size)
            items = wt.DWORD(0)
            status = int(self.pdh.PdhGetFormattedCounterArrayW(
                counter, PDH_FMT_LARGE,
                ctypes.byref(capacity), ctypes.byref(items), buffer,
            )) & 0xffffffff
            if status == PDH_STATUS_OK:
                values = []
                pointer = ctypes.cast(
                    buffer, ctypes.POINTER(_PDH_FMT_COUNTERVALUE_ITEM_W))
                for index in range(items.value):
                    item = pointer[index]
                    if not item.szName:
                        continue
                    item_status = int(item.FmtValue.CStatus)
                    if item_status not in (0, 1):
                        continue
                    values.append(
                        (item.szName, int(item.FmtValue.value.large_value)))
                return values
            if status != PDH_MORE_DATA:
                raise RuntimeError(
                    f'PDH PdhGetFormattedCounterArrayW read failed: 0x{status:08X}')
            size = max(size * 2, capacity.value)
        raise RuntimeError('PDH counter array kept growing during read')

    def sample(self, target_pids):
        target = {int(pid) for pid in target_pids}
        if not target:
            return {}
        last_error = None
        for _ in range(8):
            self.collect()
            tables = {
                key: self._counter_values(counter)
                for key, counter in self.counters.items()
            }
            ids = tables['id_process']
            lengths = {key: len(rows) for key, rows in tables.items()}
            if len(set(lengths.values())) != 1:
                last_error = f'PDH instance counts diverged: {lengths}'
                time.sleep(0.03)
                continue
            pid_indexes = {}
            for index, (name, pid) in enumerate(ids):
                if pid in target:
                    pid_indexes[pid] = index
            missing = target - set(pid_indexes)
            if missing:
                last_error = f'PDH instances missing for PIDs {sorted(missing)}'
                time.sleep(0.03)
                continue
            result = {}
            incomplete = False
            for pid in sorted(target):
                index = pid_indexes[pid]
                name = ids[index][0]
                row = {}
                for output_key in (
                        'private_working_set', 'private_commit', 'working_set',
                        'peak_working_set', 'peak_commit'):
                    rows = tables[output_key]
                    if index >= len(rows) or rows[index][0] != name:
                        incomplete = True
                        break
                    row[output_key] = rows[index][1]
                if incomplete:
                    break
                if row['private_working_set'] < 0 or row['private_commit'] < 0:
                    raise RuntimeError(
                        f'PDH returned negative memory values for PID {pid}: {row}')
                result[pid] = row
            if not incomplete:
                return result
            last_error = 'PDH instances changed during sample'
            time.sleep(0.03)
        raise RuntimeError(last_error or 'PDH sample failed')


_NATIVE = None


def _native():
    global _NATIVE
    if _NATIVE is None:
        _NATIVE = _Win32()
    return _NATIVE


def _normal_path(path):
    if path is None:
        return None
    return ntpath.normcase(ntpath.normpath(os.path.realpath(str(path))))


def _is_no_logon_session_failure(log_text):
    """Match only limited_child's WinError 1312 failure from a Worker log."""
    if not isinstance(log_text, str) or not log_text:
        return False
    tail = log_text[-8000:]
    code = ERROR_NO_SUCH_LOGON_SESSION
    pattern = (
        rf'(?:\[WinError\s+{code}\]|ERROR_NO_SUCH_LOGON_SESSION|'
        rf'\bWinError(?:\s+|\(){code}\b)'
    )
    return 'limited_child' in tail and bool(re.search(pattern, tail))


def _path_under(path, root):
    if not path:
        return False
    normalized = _normal_path(path)
    base = _normal_path(root)
    return normalized == base or normalized.startswith(base + ntpath.sep)


def _send_frame(handle, frame, write_lock):
    body = json.dumps(
        frame, ensure_ascii=False, separators=(',', ':')).encode('utf8')
    if len(body) > MAX_FRAME:
        raise ValueError('named pipe frame exceeds limit')
    payload = len(body).to_bytes(4, 'big') + body
    with write_lock:
        _native().write_pipe(handle, payload)


def _read_exact(handle, count):
    return _native().read_pipe(handle, count)


def _rpc_value(frame, spec):
    method = frame.get('method')
    data = frame.get('data') if isinstance(frame.get('data'), dict) else {}
    uid = data.get('uid') or spec.get('user_uid')
    if method == 'try_user':
        return {
            'snapshot': {
                'info': {
                    'name': 'MemoryProbeAccount',
                    'remained_day': -1,
                    'enabled': True,
                },
                'Data': {
                    'LastProxyDate': '2000-01-01T00:00:00+04:00',
                    'ProxyTimes': 0,
                    'LastProxyStatus': '未知',
                },
            },
            'plans': {},
            'statistics': False,
        }
    if method == 'release_user':
        return None
    if method == 'acquire_user_game':
        return {'game': None}
    if method == 'release_user_game':
        return None
    if method == 'record_history':
        record = dict(data.get('record') or {})
        record['id'] = str(uuid.uuid4())
        return record
    if method in ('statistics', 'notify', 'proxy_result'):
        return {
            'attempted': False,
            'queued': False,
            'succeeded': [],
            'failed': [],
            'succeeded_ids': [],
            'failures': [],
        }
    if method == 'used_slots':
        return []
    return None


class _PipeWorkerProcess:
    def __init__(
            self, runtime_home, runtime_hash, python_exe, plugin_hash,
            request, workspace, group_start, startup_timeout,
            privilege_callback=None):
        self.native = _native()
        self.runtime_home = Path(runtime_home)
        self.runtime_python = _normal_path(python_exe)
        self.runtime_hash = runtime_hash
        self.plugin_hash = plugin_hash
        self.package_root = (
            self.runtime_home.parent.parent / PROBE_PACKAGE / plugin_hash)
        self.marker_path = (
            self.package_root / '.memory-ready' / 'pending.json')
        self.request = request
        self.workspace = Path(workspace)
        self.startup_timeout = startup_timeout
        self.group_start = group_start
        self.pipe_name = PIPE_PREFIX + uuid.uuid4().hex
        self.token = 'yomori-memory-' + uuid.uuid4().hex
        self.ready_frame = None
        self.host_schema_frame = None
        self.terminal_frame = None
        self.terminal_time = None
        self.ready_time = None
        self.running_time = None
        self.pipe_eof_time = None
        self.pipe_client_pid = None
        self.worker_pid = None
        self.launcher_pid = None
        self.worker_creation = None
        self.launcher_creation = None
        self.launcher_handle = None
        self.worker_handle = None
        self.pipe_handle = None
        self.process = None
        self.fallback_used = False
        self.fallback_reason = None
        self.limitations = []
        self.privilege_mode = 'pending'
        self.privilege_callback = privilege_callback
        self.log_path = (
            self.workspace / f'{WORKER_LOG_PREFIX}{uuid.uuid4().hex}.log')
        self.log_stream = None
        self.connection = {}
        self.connection_event = threading.Event()
        self.connection_thread = None
        self.reader_thread = None
        self.condition = threading.Condition()
        self.write_lock = threading.Lock()
        self.frames = []
        self.eof = False
        self.protocol_error = None
        self.io_error = None
        self.settled_ok = None
        self.spawn_offset_ms = None
        self.spawn_started = None
        self.launch()

    def launch(self):
        try:
            self.workspace.mkdir(parents=True, exist_ok=True)
            self.pipe_handle = self.native.create_pipe(self.pipe_name)
            self._spawn_worker()
            self.connection_thread = threading.Thread(
                target=self._connect, daemon=True)
            self.connection_thread.start()
        except Exception:
            self.cleanup()
            raise

    def _spawn_worker(self):
        self.log_path = (
            self.workspace / f'{WORKER_LOG_PREFIX}{uuid.uuid4().hex}.log')
        self.log_stream = self.log_path.open('wb')
        if self.spawn_started is None:
            self.spawn_started = time.perf_counter()
            self.spawn_offset_ms = (
                self.spawn_started - self.group_start) * 1000.0
        arguments = [
            str(self.runtime_python),
            '-I', '-B', '-X', 'utf8', '-m', 'yomori_worker',
            self.pipe_name,
            '--mas-package', PROBE_PACKAGE,
            '--mas-module', PROBE_MODULE,
            '--mas-hash', self.plugin_hash,
            '--mas-runtime', self.runtime_hash,
        ]
        if self.fallback_used:
            # Skip yomori_worker's automatic limited_child launch for this
            # acceptance-only retry. The report records the resulting limit.
            arguments.append('--limited')
        self.process = subprocess.Popen(
            arguments,
            cwd=str(self.runtime_home),
            stdin=subprocess.DEVNULL,
            stdout=self.log_stream,
            stderr=subprocess.STDOUT,
            creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0),
        )
        self.launcher_pid = int(self.process.pid)
        self.launcher_handle = self.native.open_process(self.launcher_pid)

    def _restart_current_token_worker(self):
        previous = self.process
        self.native.close_handle(self.launcher_handle)
        self.launcher_handle = None
        if previous is not None:
            try:
                previous.close()
            except ValueError:
                pass
        if self.log_stream is not None:
            self.log_stream.close()
        self.fallback_used = True
        self.privilege_mode = 'current-token-fallback'
        self.fallback_reason = NO_LOGON_SESSION_FALLBACK_REASON
        self.limitations = list(NO_LOGON_SESSION_FALLBACK_LIMITATIONS)
        self._record_privilege()
        self._spawn_worker()

    def _record_privilege(self):
        if self.privilege_callback is None:
            return
        self.privilege_callback({
            'worker_pid': self.worker_pid,
            'launcher_pid': self.launcher_pid,
            'privilege_mode': self.privilege_mode,
            'fallback_reason': self.fallback_reason,
            'limitations': list(self.limitations),
        })

    def _connect(self):
        try:
            ok, error = self.native.connect_pipe(self.pipe_handle)
            self.connection['ok'] = ok
            self.connection['error'] = error
        except Exception as error:
            self.connection['ok'] = False
            self.connection['error'] = f'{type(error).__name__}: {error}'
        finally:
            self.connection_event.set()

    def _wait_connect(self, deadline):
        while not self.connection_event.wait(0.02):
            if self.process.poll() is not None:
                time.sleep(0.05)
                if not self.connection_event.is_set():
                    log_text = self.log_tail(limit=8000)
                    if not self.fallback_used and \
                            _is_no_logon_session_failure(log_text):
                        self._restart_current_token_worker()
                        continue
                    raise RuntimeError(
                        f'worker launcher exited before pipe connect '
                        f'(exit={self.process.returncode})\n{log_text}')
            if time.perf_counter() >= deadline:
                raise TimeoutError(
                    f'worker pipe connect timed out\n{self.log_tail()}')
        if not self.connection.get('ok'):
            raise RuntimeError(
                f'ConnectNamedPipe failed: {self.connection.get("error")}\n'
                f'{self.log_tail()}')

    def _reader(self):
        try:
            while True:
                header = _read_exact(self.pipe_handle, 4)
                if header is None:
                    break
                size = int.from_bytes(header, 'big')
                if not 0 < size <= MAX_FRAME:
                    raise ValueError(f'invalid Worker frame size {size}')
                body = _read_exact(self.pipe_handle, size)
                if body is None:
                    raise EOFError('Worker pipe closed inside a frame')
                frame = json.loads(body.decode('utf8'))
                if not isinstance(frame, dict) or not isinstance(frame.get('type'), str):
                    raise ValueError('Worker emitted an invalid frame')
                kind = frame['type']
                received = time.perf_counter()
                with self.condition:
                    self.frames.append({'type': kind, 'received_at': received})
                    if kind == 'ready':
                        self.ready_frame = frame
                        self.ready_time = received
                    elif kind == 'host_schema':
                        self.host_schema_frame = frame
                    elif kind == 'terminal':
                        self.terminal_frame = frame
                        self.terminal_time = received
                    self.condition.notify_all()
                if kind == 'call':
                    _send_frame(
                        self.pipe_handle,
                        {
                            'type': 'reply',
                            'id': frame.get('id'),
                            'value': _rpc_value(frame, self.request),
                        },
                        self.write_lock,
                    )
                elif kind == 'terminal':
                    settled_ok = frame.get('code') == 'ok'
                    self.settled_ok = settled_ok
                    _send_frame(
                        self.pipe_handle,
                        {'type': 'settled', 'ok': settled_ok},
                        self.write_lock,
                    )
        except Exception as error:
            with self.condition:
                self.io_error = error
        finally:
            with self.condition:
                self.pipe_eof_time = time.perf_counter()
                self.eof = True
                self.condition.notify_all()

    def finish_startup(self, deadline):
        self._wait_connect(deadline)
        self.pipe_client_pid = self.native.pipe_client_pid(self.pipe_handle)
        self.reader_thread = threading.Thread(
            target=self._reader, daemon=True)
        self.reader_thread.start()
        _send_frame(
            self.pipe_handle,
            {'type': 'hello', 'version': 1, 'token': self.token},
            self.write_lock,
        )
        self._wait_frame('ready', deadline)
        ready = self.ready_frame
        if not isinstance(ready, dict):
            raise RuntimeError('Worker did not send ready frame')
        if ready.get('version') != 1 or ready.get('token') != self.token:
            raise RuntimeError(f'Worker ready handshake mismatch: {ready}')
        worker_pid = ready.get('pid')
        if type(worker_pid) is not int or worker_pid <= 0:
            raise RuntimeError(f'Worker ready PID invalid: {ready}')
        if worker_pid != self.pipe_client_pid:
            raise RuntimeError(
                f'Worker ready PID {worker_pid} does not match named pipe client '
                f'PID {self.pipe_client_pid}')
        if worker_pid == os.getpid():
            raise RuntimeError('test orchestrator PID was misidentified as Worker')
        self.worker_pid = worker_pid
        if worker_pid == self.launcher_pid:
            self.worker_handle = self.launcher_handle
        else:
            self.worker_handle = self.native.open_process(worker_pid)
        self.launcher_creation = self.native.creation_time(self.launcher_handle)
        self.worker_creation = self.native.creation_time(self.worker_handle)
        processes = self.native.snapshot_processes()
        launcher = processes.get(self.launcher_pid)
        worker = processes.get(worker_pid)
        if launcher is None or worker is None:
            raise RuntimeError(
                f'process identity missing: launcher={self.launcher_pid}, '
                f'worker={worker_pid}')
        if int(launcher['ppid']) != os.getpid():
            raise RuntimeError(
                f'launcher PID {self.launcher_pid} parent is {launcher["ppid"]}, '
                f'expected test orchestrator {os.getpid()}')
        expected_parent = (
            self.launcher_pid if worker_pid != self.launcher_pid else os.getpid())
        if int(worker['ppid']) != expected_parent:
            raise RuntimeError(
                f'worker PID {worker_pid} parent is {worker["ppid"]}, '
                f'expected {expected_parent}')
        launcher_image = self.native.image_from_handle(self.launcher_handle)
        worker_image = self.native.image_from_handle(self.worker_handle)
        if _normal_path(launcher_image) != self.runtime_python:
            raise RuntimeError(
                f'launcher image {launcher_image!r} is not private runtime '
                f'{self.runtime_python!r}')
        if _normal_path(worker_image) != self.runtime_python:
            raise RuntimeError(
                f'Worker image {worker_image!r} is not private runtime '
                f'{self.runtime_python!r}')
        self.marker_path = (
            self.package_root / '.memory-ready' / f'{worker_pid}.json')
        if self.fallback_used:
            self.privilege_mode = 'current-token-fallback'
            self.limitations = list(NO_LOGON_SESSION_FALLBACK_LIMITATIONS)
        elif worker_pid != self.launcher_pid:
            self.privilege_mode = 'limited-token'
        else:
            self.privilege_mode = 'current-token'
        self.identity = {
            'worker_pid': worker_pid,
            'launcher_pid': self.launcher_pid,
            'pipe_client_pid': self.pipe_client_pid,
            'worker_parent_pid': int(worker['ppid']),
            'orchestrator_pid': os.getpid(),
            'launcher_role': (
                'Worker' if worker_pid == self.launcher_pid
                else 'ElevationLauncher'),
            'worker_role': 'Worker',
            'role_basis': (
                'ready-frame-pid=named-pipe-client-pid; '
                'image=private-mas-runtime-python'),
            'privilege_mode': self.privilege_mode,
            'fallback_reason': self.fallback_reason,
            'limitations': list(self.limitations),
            'launcher_split': worker_pid != self.launcher_pid,
            'sampled_pids': [worker_pid],
            'excluded_pids': sorted({
                os.getpid(),
                self.launcher_pid,
            } - {worker_pid}),
        }
        self._record_privilege()

    def _wait_frame(self, kind, deadline):
        with self.condition:
            while True:
                frame = None
                if kind == 'ready':
                    frame = self.ready_frame
                elif kind == 'host_schema':
                    frame = self.host_schema_frame
                elif kind == 'terminal':
                    frame = self.terminal_frame
                if frame is not None:
                    return frame
                if self.protocol_error or self.io_error:
                    raise RuntimeError(
                        f'Worker protocol error before {kind}: '
                        f'{self.protocol_error or self.io_error}\n{self.log_tail()}')
                if self.terminal_frame is not None and kind != 'terminal':
                    raise RuntimeError(
                        f'Worker terminated before {kind}: {self.terminal_frame}\n'
                        f'{self.log_tail()}')
                if self.eof and kind != 'terminal':
                    raise RuntimeError(
                        f'Worker pipe closed before {kind}\n{self.log_tail()}')
                if self.process.poll() is not None and kind != 'terminal':
                    raise RuntimeError(
                        f'Worker launcher exited before {kind} '
                        f'(exit={self.process.returncode})\n{self.log_tail()}')
                remaining = deadline - time.perf_counter()
                if remaining <= 0:
                    detail = self.log_tail()
                    internal = self.worker_internal_log_tail()
                    if internal:
                        detail = f'{detail}\n--- Worker internal log ---\n{internal}'
                    raise TimeoutError(
                        f'timed out waiting for Worker {kind}\n{detail}')
                self.condition.wait(min(remaining, 0.05))

    def send_run(self):
        _send_frame(self.pipe_handle, self.request, self.write_lock)

    def wait_host_schema(self, deadline):
        frame = self._wait_frame('host_schema', deadline)
        schema = frame.get('schema') if isinstance(frame, dict) else None
        if not isinstance(schema, dict) or schema.get('module') != PROBE_MODULE:
            raise RuntimeError(f'unexpected Worker host_schema: {frame}')

    def wait_marker(self, deadline):
        while not self.marker_path.is_file():
            if self.terminal_frame is not None:
                raise RuntimeError(
                    f'Worker terminated before task marker: {self.terminal_frame}\n'
                    f'{self.log_tail()}')
            if self.io_error or self.protocol_error:
                raise RuntimeError(
                    f'Worker protocol error before task marker: '
                    f'{self.io_error or self.protocol_error}\n{self.log_tail()}')
            if time.perf_counter() >= deadline:
                detail = self.log_tail()
                internal = self.worker_internal_log_tail()
                if internal:
                    detail = f'{detail}\n--- Worker internal log ---\n{internal}'
                raise TimeoutError(
                    f'timed out waiting for task marker {self.marker_path.name}\n'
                    f'{detail}')
            time.sleep(0.01)
        try:
            marker = json.loads(self.marker_path.read_text('utf8'))
        except (OSError, ValueError) as error:
            raise RuntimeError(
                f'cannot read task marker {self.marker_path.name}: {error}') from error
        if marker.get('pid') != self.worker_pid:
            raise RuntimeError(
                f'task marker PID {marker.get("pid")} does not match sampled '
                f'Worker PID {self.worker_pid}')
        self.running_time = time.perf_counter()

    def send_stop(self):
        _send_frame(
            self.pipe_handle,
            {'type': 'stop_requested'},
            self.write_lock,
        )

    def wait_shutdown(self, deadline):
        terminal = self._wait_frame('terminal', deadline)
        if terminal.get('code') != 'cancelled':
            raise RuntimeError(f'unexpected Worker terminal: {terminal}')
        with self.condition:
            while not self.eof:
                if self.protocol_error or self.io_error:
                    raise RuntimeError(
                        f'Worker pipe error during shutdown: '
                        f'{self.protocol_error or self.io_error}')
                remaining = deadline - time.perf_counter()
                if remaining <= 0:
                    raise TimeoutError('timed out waiting for Worker pipe EOF')
                self.condition.wait(min(remaining, 0.05))
        status = self.native.wait_process(self.worker_handle, 0)
        if status != WAIT_OBJECT_0:
            remaining_ms = max(0, int((deadline - time.perf_counter()) * 1000))
            status = self.native.wait_process(self.worker_handle, remaining_ms)
        if status != WAIT_OBJECT_0:
            raise TimeoutError('timed out waiting for sampled Worker exit')
        worker_exit = time.perf_counter()
        remaining = max(0.0, deadline - time.perf_counter())
        try:
            launcher_exit_code = self.process.wait(timeout=remaining)
        except subprocess.TimeoutExpired as error:
            raise TimeoutError(
                f'worker launcher did not exit\n{self.log_tail()}') from error
        launcher_exit = time.perf_counter()
        expected_exit = 0 if terminal.get('code') == 'ok' else 1
        if launcher_exit_code != expected_exit:
            raise RuntimeError(
                f'Worker exit code {launcher_exit_code}, expected {expected_exit} '
                f'for terminal {terminal.get("code")}\n{self.log_tail()}')
        return {
            'worker_pid': self.worker_pid,
            'launcher_pid': self.launcher_pid,
            'terminal_code': terminal.get('code'),
            'settled_ok': self.settled_ok,
            'worker_exit_time': worker_exit,
            'launcher_exit_code': launcher_exit_code,
            'launcher_exit_time': launcher_exit,
        }

    def log_tail(self, limit=4000):
        try:
            text = self.log_path.read_text('utf8', errors='replace')
        except OSError:
            return '(worker log unavailable)'
        return text[-limit:] if len(text) > limit else text

    def worker_internal_log_tail(self, limit=2000):
        base = os.environ.get('LOCALAPPDATA')
        if not base or not self.worker_pid:
            return ''
        directory = Path(base) / 'Yomori' / 'MAS' / 'logs'
        try:
            candidates = sorted(
                directory.glob(f'worker-{self.worker_pid}-*.log'),
                key=lambda item: item.stat().st_mtime,
                reverse=True,
            )
        except OSError:
            return ''
        if not candidates:
            return ''
        path = candidates[0]
        try:
            text = path.read_text('utf8', errors='replace')
        except OSError:
            return ''
        tail = text[-limit:] if len(text) > limit else text
        return f'{path}\n{tail}' if tail else f'{path}\n(log empty)'

    def close_pipe(self):
        with self.write_lock:
            if self.pipe_handle:
                self.native.kernel32.CancelIoEx(self.pipe_handle, None)
                self.native.close_handle(self.pipe_handle)
                self.pipe_handle = None
        if self.reader_thread is not None:
            self.reader_thread.join(timeout=2.0)

    def cleanup(self):
        self.close_pipe()
        for handle in (
                self.worker_handle
                if self.worker_handle != self.launcher_handle else None,
                self.launcher_handle):
            if handle:
                if self.native.wait_process(handle, 0) != WAIT_OBJECT_0:
                    self.native.terminate_process(handle)
                    self.native.wait_process(handle, 2000)
                self.native.close_handle(handle)
        self.worker_handle = None
        self.launcher_handle = None
        if self.process is not None and self.process.poll() is None:
            try:
                self.process.terminate()
                self.process.wait(timeout=2.0)
            except Exception:
                try:
                    self.process.kill()
                    self.process.wait(timeout=2.0)
                except Exception:
                    pass
        if self.connection_thread is not None:
            self.connection_thread.join(timeout=2.0)
        if self.reader_thread is not None:
            self.reader_thread.join(timeout=2.0)
        if self.log_stream is not None:
            try:
                self.log_stream.close()
            except OSError:
                pass
            self.log_stream = None


def _prepare_probe_package(runtime_home, probe_source):
    source = Path(probe_source).resolve()
    content = source.read_bytes()
    digest = hashlib.sha256(content).hexdigest()
    root = runtime_home.parent.parent
    package_root = root / PROBE_PACKAGE / digest
    module_root = package_root / 'src' / PROBE_MODULE
    module_root.mkdir(parents=True, exist_ok=True)
    target = module_root / '__init__.py'
    if not target.is_file() or target.read_bytes() != content:
        target.write_bytes(content)
    marker = package_root / '.ready'
    marker.write_text(digest, 'utf8')
    runtime_marker = runtime_home / '.ready'
    runtime_marker.write_text(runtime_home.name, 'utf8')
    return package_root, digest


def _worker_request(plugin_hash, script_root):
    task_uid = str(uuid.uuid4())
    script_uid = str(uuid.uuid4())
    script_id = str(uuid.uuid4())
    user_uid = str(uuid.uuid4())
    return {
        'type': 'run',
        'module': PROBE_MODULE,
        'plugin_hash': plugin_hash,
        'plugin_package': PROBE_PACKAGE,
        'plugin_name': PROBE_MODULE,
        'session_kind': 'main',
        'global_statistics': False,
        'setting': {},
        'proxy': None,
        'config': {},
        'plans': {},
        'game': None,
        'service_plugins': [],
        'yomori_script_root': script_root,
        'tree': {
            'task': task_uid,
            'task_info': {'mode': 'AutoProxy', 'name': 'MemoryProbe'},
            'script': script_uid,
            'queued': False,
            'info': {
                'script_type': PROBE_SCRIPT_TYPE,
                'script_id': script_id,
                'name': 'MemoryProbe',
                'execution_session': {'kind': 'main'},
            },
            'users': {
                task_uid: {
                    'user_id': user_uid,
                    'name': 'MemoryProbeAccount',
                },
            },
        },
    }


def _find_residual_processes(runtime_home, roots):
    native = _native()
    processes = native.snapshot_processes()
    orchestrator = os.getpid()
    active = set()
    for raw_pid, expected_created in roots.items():
        pid = int(raw_pid)
        if pid == orchestrator or pid not in processes:
            continue
        current = native.process_creation_time(pid)
        if current is not None and (
                expected_created is None or current == expected_created):
            active.add(pid)
    changed = True
    while changed:
        changed = False
        for pid, entry in processes.items():
            if pid in active or pid == orchestrator:
                continue
            if int(entry['ppid']) in active:
                active.add(pid)
                changed = True
    for pid, entry in processes.items():
        if pid in active or pid == orchestrator:
            continue
        exe = str(entry.get('exe') or '').lower()
        if exe.startswith('python'):
            image = native.process_image(pid)
            if image and _path_under(image, runtime_home):
                active.add(pid)
                changed = True
    while changed:
        changed = False
        for pid, entry in processes.items():
            if pid != orchestrator and pid not in active and int(entry['ppid']) in active:
                active.add(pid)
                changed = True
    residual = []
    for pid in sorted(active):
        entry = processes.get(pid)
        if entry is not None:
            residual.append({
                'pid': pid,
                'ppid': int(entry['ppid']),
                'image': entry.get('exe') or '',
            })
    return residual


def _new_memory_stats(worker_pids):
    return {
        pid: {
            'private_working_set_first': None,
            'private_working_set_last': None,
            'private_working_set_max': None,
            'private_commit_first': None,
            'private_commit_last': None,
            'private_commit_max': None,
            'working_set_max': None,
            'process_peak_working_set_bytes': None,
            'process_peak_commit_bytes': None,
        }
        for pid in worker_pids
    }


def _update_memory_stats(stats, sample):
    for pid, row in sample.items():
        item = stats[pid]
        private_ws = row['private_working_set']
        commit = row['private_commit']
        working_set = row['working_set']
        peak_ws = row['peak_working_set']
        peak_commit = row['peak_commit']
        if item['private_working_set_first'] is None:
            item['private_working_set_first'] = private_ws
            item['private_working_set_last'] = private_ws
            item['private_working_set_max'] = private_ws
            item['private_commit_first'] = commit
            item['private_commit_last'] = commit
            item['private_commit_max'] = commit
            item['working_set_max'] = working_set
            item['process_peak_working_set_bytes'] = peak_ws
            item['process_peak_commit_bytes'] = peak_commit
            continue
        item['private_working_set_last'] = private_ws
        item['private_working_set_max'] = max(item['private_working_set_max'], private_ws)
        item['private_commit_last'] = commit
        item['private_commit_max'] = max(item['private_commit_max'], commit)
        item['working_set_max'] = max(item['working_set_max'], working_set)
        item['process_peak_working_set_bytes'] = max(
            item['process_peak_working_set_bytes'], peak_ws)
        item['process_peak_commit_bytes'] = max(
            item['process_peak_commit_bytes'], peak_commit)


def _record_worker_privilege(report, record):
    mode = record.get('privilege_mode')
    if not mode or mode == 'pending':
        return
    if mode == 'current-token-fallback':
        report['privilege_mode'] = mode
        report['fallback_reason'] = record.get('fallback_reason')
        report['limitations'] = list(record.get('limitations') or [])
        return
    current = report.get('privilege_mode')
    if current in (None, 'pending', mode):
        report['privilege_mode'] = mode
    elif current != 'current-token-fallback':
        report['privilege_mode'] = 'mixed'


def _measure_load(
        runtime_home, runtime_hash, python_exe, package_root, plugin_hash,
        workspace, count, startup_timeout, shutdown_timeout, warmup_seconds,
        window_seconds, interval_seconds, residual_seconds,
        residual_interval_seconds, report=None):
    native = _native()
    load_workspace = workspace / f'load-{count}'
    load_workspace.mkdir(parents=True, exist_ok=True)
    marker_dir = package_root / '.memory-ready'
    marker_dir.mkdir(parents=True, exist_ok=True)
    for stale in marker_dir.glob('*.json'):
        stale.unlink()
    sampler = _PdhSampler()
    workers = []
    result = {
        'worker_count': count,
        'workers': [],
        'memory': {},
        'shutdown': {'workers': [], 'all_expected': False},
        'residual': {'passed': False},
    }
    try:
        group_start = time.perf_counter()

        def record_privilege(record):
            if report is not None:
                _record_worker_privilege(report, record)

        for _ in range(count):
            request = _worker_request(plugin_hash, str(load_workspace))
            worker = _PipeWorkerProcess(
                runtime_home,
                runtime_hash,
                python_exe,
                plugin_hash,
                request,
                load_workspace,
                group_start,
                startup_timeout,
                record_privilege,
            )
            workers.append(worker)
        startup_deadline = group_start + startup_timeout
        for worker in workers:
            worker.finish_startup(startup_deadline)
        for worker in workers:
            worker.send_run()
        for worker in workers:
            worker.wait_host_schema(startup_deadline)
        for worker in workers:
            worker.wait_marker(startup_deadline)
        identities = [worker.identity for worker in workers]
        result['identity_checks'] = {
            'orchestrator_pid': os.getpid(),
            'orchestrator_role': 'TestOrchestrator',
            'orchestrator_sampled': False,
            'all_pipe_clients_match_ready_pid': all(
                item['worker_pid'] == item['pipe_client_pid']
                for item in identities),
            'all_sampled_pids_are_worker_role': all(
                item['worker_role'] == 'Worker' for item in identities),
            'launcher_split_observed': any(
                item['launcher_split'] for item in identities),
        }
        result['startup'] = {
            'workers': [
                {
                    **worker.identity,
                    'spawn_offset_ms': round(worker.spawn_offset_ms, 3),
                    'ready_ms': round(
                        (worker.ready_time - worker.spawn_started) * 1000.0, 3),
                    'running_ms': round(
                        (worker.running_time - worker.spawn_started) * 1000.0, 3),
                }
                for worker in workers
            ],
            'all_ready_ms': round(max(
                worker.spawn_offset_ms
                + (worker.ready_time - worker.spawn_started) * 1000.0
                for worker in workers), 3),
            'all_running_ms': round(max(
                worker.spawn_offset_ms
                + (worker.running_time - worker.spawn_started) * 1000.0
                for worker in workers), 3),
        }
        result['workers'] = [
            {
                **worker.identity,
                'startup': result['startup']['workers'][index],
                'marker': f'.memory-ready/{worker.worker_pid}.json',
            }
            for index, worker in enumerate(workers)
        ]
        modes = sorted({worker.privilege_mode for worker in workers})
        result['privilege_mode'] = (
            modes[0] if len(modes) == 1 else 'mixed')
        fallback_worker = next(
            (worker for worker in workers if worker.fallback_used), None)
        if fallback_worker is not None:
            result['fallback_reason'] = fallback_worker.fallback_reason
            result['limitations'] = list(fallback_worker.limitations)
        else:
            result['fallback_reason'] = None
            result['limitations'] = []

        sampler.collect()
        time.sleep(warmup_seconds)
        pids = [worker.worker_pid for worker in workers]
        stats = _new_memory_stats(pids)
        sample_times = []
        peak_sum_private_ws = 0
        peak_sum_commit = 0
        sample_count = max(2, int(round(window_seconds / interval_seconds)) + 1)
        sample_start = time.perf_counter()
        for index in range(sample_count):
            target = sample_start + index * interval_seconds
            delay = target - time.perf_counter()
            if delay > 0:
                time.sleep(delay)
            for worker in workers:
                if worker.process.poll() is not None:
                    raise RuntimeError(
                        f'Worker exited during sampling: PID {worker.worker_pid} '
                        f'exit={worker.process.returncode}')
            sample = sampler.sample(pids)
            sample_times.append(time.perf_counter())
            _update_memory_stats(stats, sample)
            private_ws_sum = sum(
                sample[pid]['private_working_set'] for pid in pids)
            commit_sum = sum(sample[pid]['private_commit'] for pid in pids)
            peak_sum_private_ws = max(peak_sum_private_ws, private_ws_sum)
            peak_sum_commit = max(peak_sum_commit, commit_sum)
        gaps = [
            (sample_times[i] - sample_times[i - 1]) * 1000.0
            for i in range(1, len(sample_times))
        ]
        result['memory'] = {
            'sample_count': len(sample_times),
            'requested_interval_ms': round(interval_seconds * 1000.0, 3),
            'requested_window_ms': round(window_seconds * 1000.0, 3),
            'max_sample_gap_ms': round(max(gaps) if gaps else 0.0, 3),
            'peak_sum_private_working_set_bytes': peak_sum_private_ws,
            'peak_sum_private_commit_bytes': peak_sum_commit,
            'max_single_private_working_set_bytes': max(
                item['private_working_set_max'] for item in stats.values()),
            'max_single_private_commit_bytes': max(
                item['private_commit_max'] for item in stats.values()),
            'max_process_peak_working_set_bytes': max(
                item['process_peak_working_set_bytes'] for item in stats.values()),
            'max_process_peak_commit_bytes': max(
                item['process_peak_commit_bytes'] for item in stats.values()),
            'workers': [
                {
                    'worker_pid': pid,
                    'private_working_set_bytes': {
                        'first': item['private_working_set_first'],
                        'last': item['private_working_set_last'],
                        'max': item['private_working_set_max'],
                    },
                    'private_commit_bytes': {
                        'first': item['private_commit_first'],
                        'last': item['private_commit_last'],
                        'max': item['private_commit_max'],
                    },
                    'working_set_bytes_max': item['working_set_max'],
                    'process_peak_working_set_bytes': item['process_peak_working_set_bytes'],
                    'process_peak_commit_bytes': item['process_peak_commit_bytes'],
                }
                for pid, item in sorted(stats.items())
            ],
        }

        stop_started = time.perf_counter()
        for worker in workers:
            worker.send_stop()
        shutdown_deadline = stop_started + shutdown_timeout
        shutdowns = [
            worker.wait_shutdown(shutdown_deadline) for worker in workers
        ]
        for worker, shutdown in zip(workers, shutdowns):
            shutdown['stop_to_worker_exit_ms'] = round(
                (shutdown['worker_exit_time'] - stop_started) * 1000.0, 3)
            shutdown['stop_to_launcher_exit_ms'] = round(
                (shutdown['launcher_exit_time'] - stop_started) * 1000.0, 3)
            shutdown.pop('worker_exit_time', None)
            shutdown.pop('launcher_exit_time', None)
        result['shutdown'] = {
            'workers': shutdowns,
            'max_stop_to_worker_exit_ms': max(
                item['stop_to_worker_exit_ms'] for item in shutdowns),
            'max_stop_to_launcher_exit_ms': max(
                item['stop_to_launcher_exit_ms'] for item in shutdowns),
            'all_expected': all(
                item['terminal_code'] == 'cancelled'
                and item['settled_ok'] is False
                and item['launcher_exit_code'] == 1
                for item in shutdowns),
        }
        for worker in workers:
            worker.close_pipe()

        roots = {}
        for worker in workers:
            roots[worker.worker_pid] = worker.worker_creation
            roots[worker.launcher_pid] = worker.launcher_creation
        residual_start = time.perf_counter()
        residual_observed = []
        residual_samples = 0
        residual_deadline = residual_start + residual_seconds
        while True:
            residual_samples += 1
            observed = _find_residual_processes(runtime_home, roots)
            if observed:
                residual_observed = observed
                break
            now = time.perf_counter()
            if now >= residual_deadline:
                break
            time.sleep(min(
                residual_interval_seconds, max(0.0, residual_deadline - now)))
        residual_elapsed = time.perf_counter() - residual_start
        result['residual'] = {
            'requested_duration_ms': round(residual_seconds * 1000.0, 3),
            'sampled_duration_ms': round(residual_elapsed * 1000.0, 3),
            'sample_count': residual_samples,
            'sample_interval_ms': round(residual_interval_seconds * 1000.0, 3),
            'max_observed_workers': len(residual_observed),
            'observed_processes': residual_observed,
            'passed': not residual_observed,
        }
        for worker in workers:
            handle_status = native.wait_process(worker.worker_handle, 0)
            if handle_status != WAIT_OBJECT_0:
                result['residual']['observed_processes'].append({
                    'pid': worker.worker_pid,
                    'reason': 'worker process handle not signaled',
                })
                result['residual']['max_observed_workers'] += 1
                result['residual']['passed'] = False
        result['passed'] = bool(
            result['residual']['passed']
            and result['shutdown']['all_expected']
            and result['identity_checks']['all_pipe_clients_match_ready_pid']
            and result['identity_checks']['all_sampled_pids_are_worker_role'])
        return result
    finally:
        sampler.close()
        for worker in workers:
            worker.cleanup()


def _emit_report(report):
    print(REPORT_BEGIN, flush=True)
    print(json.dumps(report, ensure_ascii=False, indent=2, sort_keys=True), flush=True)
    print(REPORT_END, flush=True)
    summary_path = os.environ.get('GITHUB_STEP_SUMMARY')
    if not summary_path:
        return
    lines = [
        '## MAS 私有 Python Worker 内存采样（合成隔离场景）',
        '',
        f'- 状态：`{report.get("status")}`',
        f'- 权限模式：`{report.get("privilege_mode", "pending")}`',
        f'- 运行时：`{report["environment"]["runtime_hash"]}`（私有 `mas-runtime` Python）',
        '- 负载：单路 / 双路 / 四路同负载合成探针，不启动游戏、不操作设备或真实会话；'
        '结果不代表真实插件或真实游戏会话。',
        '- 口径：专用工作集=`Working Set - Private`；专用提交=`Private Bytes`；'
        '进程峰=`Working Set Peak`（总工作集，含共享部分）/ `Page File Bytes Peak`（提交峰值）；'
        '采样列为采样窗口观测最大值，不是连续硬件峰值。',
        '',
        '| 路数 | 采样峰值专用工作集合计 (MiB) | 单 Worker 专用工作集最大 (MiB) | '
        '采样峰值专用提交合计 (MiB) | 单 Worker 提交最大 (MiB) | '
        '进程工作集峰值最大 (MiB) | 进程提交峰值最大 (MiB) | '
        '全部启动运行 (ms) | 最大退出 (ms) | 退出残留 |',
        '| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |',
    ]
    if report.get('fallback_reason'):
        lines.append(f'- 回退原因：`{report["fallback_reason"]}`')
    for limitation in report.get('limitations') or []:
        lines.append(f'- 限制：{limitation}')
    for load in report.get('loads', []):
        memory = load.get('memory', {})
        startup = load.get('startup', {})
        shutdown = load.get('shutdown', {})
        residual = load.get('residual', {})
        lines.append(
            f'| {load["worker_count"]} | '
            f'{memory.get("peak_sum_private_working_set_bytes", 0) / 1048576:.2f} | '
            f'{memory.get("max_single_private_working_set_bytes", 0) / 1048576:.2f} | '
            f'{memory.get("peak_sum_private_commit_bytes", 0) / 1048576:.2f} | '
            f'{memory.get("max_single_private_commit_bytes", 0) / 1048576:.2f} | '
            f'{memory.get("max_process_peak_working_set_bytes", 0) / 1048576:.2f} | '
            f'{memory.get("max_process_peak_commit_bytes", 0) / 1048576:.2f} | '
            f'{startup.get("all_running_ms", 0):.1f} | '
            f'{shutdown.get("max_stop_to_worker_exit_ms", 0):.1f} | '
            f'{residual.get("max_observed_workers", "?")} |'
        )
    if report.get('failure'):
        lines.extend([
            '',
            f'- 失败：`{report["failure"].get("type")}` — {report["failure"].get("message")}',
        ])
    try:
        with open(summary_path, 'a', encoding='utf8') as stream:
            stream.write('\n'.join(lines) + '\n')
    except OSError:
        pass


def run_memory_acceptance(
        *, runtime_home, runtime_hash, workspace, probe_source,
        loads=DEFAULT_LOADS,
        window_seconds=DEFAULT_WINDOW_SECONDS,
        interval_seconds=DEFAULT_INTERVAL_SECONDS,
        warmup_seconds=DEFAULT_WARMUP_SECONDS,
        residual_seconds=DEFAULT_RESIDUAL_SECONDS,
        residual_interval_seconds=DEFAULT_RESIDUAL_INTERVAL_SECONDS,
        startup_timeout_seconds=DEFAULT_STARTUP_TIMEOUT_SECONDS,
        shutdown_timeout_seconds=DEFAULT_SHUTDOWN_TIMEOUT_SECONDS):
    if sys.platform != 'win32':
        raise RuntimeError('Worker memory acceptance requires Windows')
    runtime_home = Path(runtime_home).resolve()
    workspace = Path(workspace).resolve()
    python_exe = runtime_home / 'python.exe'
    if not python_exe.is_file():
        raise FileNotFoundError(str(python_exe))
    if not isinstance(runtime_hash, str) or len(runtime_hash) != 64:
        raise ValueError('runtime hash must be a 64-character digest')
    if runtime_home.name != runtime_hash:
        raise ValueError(
            f'runtime directory {runtime_home.name} does not match hash {runtime_hash}')
    loads = tuple(int(item) for item in loads)
    if not loads or any(item < 1 for item in loads):
        raise ValueError('loads must contain positive worker counts')
    workspace.mkdir(parents=True, exist_ok=True)
    package_root, plugin_hash = _prepare_probe_package(runtime_home, probe_source)
    report = {
        'schema': SCHEMA,
        'status': 'failed',
        'scenario': 'isolated-private-python-worker-synthetic-probe',
        'boundaries': [
            '仅采样隔离合成的 YomoriMemoryProbe Worker；不启动游戏，不操作设备、桌面会话、RDP 或真实账号。',
            '只覆盖私有运行时 Python Worker，不包含主控、Rust Agent、无界面后端或脚本子进程。',
            'Worker 通过生产 yomori_worker.main 与 Windows named pipe 启动；提权 runner 派生的启动器 PID 单列，不纳入 Worker 预算，只采样 ready 帧与 pipe client 一致的实际 Worker PID。',
            '内存为 PDH 采样值：专用工作集=Working Set - Private，专用提交=Private Bytes；进程峰为 Working Set Peak / Page File Bytes Peak，另列采样窗口观测最大值，不是连续硬件峰值。',
            '本结果不是真实游戏会话、真实插件执行或跨机验收。',
        ],
        'environment': {
            'platform': platform.platform(),
            'python': platform.python_version(),
            'runtime_hash': runtime_hash,
            'runtime_python_relative': f'mas-runtime/{runtime_hash}/python.exe',
            'plugin_source': 'winui3/mas-host/tests/memory_probe_adapter.py',
            'plugin_sha256': plugin_hash,
            'transport': 'Windows named pipe + yomori_worker.main',
            'workload': (
                f'{PROBE_SCRIPT_TYPE}: import, host_schema, main_task marker, '
                'block until stop_requested'),
            'metrics_source': {
                'private_working_set_bytes': 'PDH \\Process(*)\\Working Set - Private',
                'private_commit_bytes': 'PDH \\Process(*)\\Private Bytes',
                'working_set_bytes': 'PDH \\Process(*)\\Working Set',
                'process_peak_working_set_bytes': 'PDH \\Process(*)\\Working Set Peak',
                'process_peak_commit_bytes': 'PDH \\Process(*)\\Page File Bytes Peak',
            },
            'sampling': {
                'loads': list(loads),
                'interval_ms': round(interval_seconds * 1000.0, 3),
                'window_ms': round(window_seconds * 1000.0, 3),
                'warmup_ms': round(warmup_seconds * 1000.0, 3),
                'residual_ms': round(residual_seconds * 1000.0, 3),
                'residual_interval_ms': round(
                    residual_interval_seconds * 1000.0, 3),
                'startup_timeout_ms': round(startup_timeout_seconds * 1000.0, 3),
                'shutdown_timeout_ms': round(shutdown_timeout_seconds * 1000.0, 3),
            },
        },
        'privilege_mode': 'pending',
        'fallback_reason': None,
        'limitations': [],
        'loads': [],
    }
    try:
        for count in loads:
            result = _measure_load(
                runtime_home,
                runtime_hash,
                python_exe,
                package_root,
                plugin_hash,
                workspace,
                count,
                startup_timeout_seconds,
                shutdown_timeout_seconds,
                warmup_seconds,
                window_seconds,
                interval_seconds,
                residual_seconds,
                residual_interval_seconds,
                report,
            )
            report['loads'].append(result)
            if not result.get('passed'):
                raise AssertionError(
                    f'load {count} failed memory acceptance checks')
        report['status'] = 'passed'
    except Exception as error:
        report['failure'] = {
            'type': type(error).__name__,
            'message': str(error),
        }
        _emit_report(report)
        raise
    _emit_report(report)
    return report
