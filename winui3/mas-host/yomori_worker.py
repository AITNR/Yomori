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

HOME = Path(sys.executable).resolve().parent


def limited_child(pipe):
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
    args = [sys.executable, '-I', '-B', '-X', 'utf8', '-m', 'yomori_worker', pipe, '--limited']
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
        self.settled = asyncio.Event()
        self.buffer = b''

    async def readexactly(self, count):
        if not self.buffer:
            header = await self.read_bytes(4)
            size = int.from_bytes(header, 'big')
            if not 0 < size <= 32 * 1024 * 1024:
                raise ValueError('invalid MAS frame size')
            body = await self.read_bytes(size)
            if self.terminal:
                reply = json.loads(body)
                if reply.get('type') == 'settled' and reply.get('ok') is True:
                    self.result = 0
                self.settled.set()
                await asyncio.Future()  # serve() cancels the reader after outbox.join()
            self.buffer = header + body
        data, self.buffer = self.buffer[:count], self.buffer[count:]
        return data

    async def read_bytes(self, count):
        data = bytearray()
        while len(data) < count:
            chunk = await asyncio.to_thread(self.wire.read, count - len(data))
            if not chunk:
                raise EOFError
            data.extend(chunk)
        return bytes(data)

    def write(self, data):
        body = json.loads(data[4:])
        if body.get('type') == 'terminal':
            self.terminal = True
        while data:
            n = self.wire.write(data)
            if not n:
                raise EOFError
            data = data[n:]

    async def drain(self):
        self.wire.flush()
        if self.terminal:
            await asyncio.wait_for(self.settled.wait(), 15)

    def close(self):
        self.wire.close()


async def run(wire, work):
    from app.execution_session.protocol import VERSION, encode, receive
    from app.execution_session.worker_entry import serve, Bridge
    channel = Channel(wire, work)
    hello = await receive(channel)
    if hello['type'] != 'hello' or hello['version'] != VERSION:
        raise ValueError('protocol mismatch')
    channel.write(encode(dict(type='ready', token=hello['token'], version=VERSION, pid=os.getpid())))
    request = await receive(channel)
    if request['type'] != 'run' or request['module'] not in ('bettergi_adapter', 'maa_adapter'):
        raise ValueError('unknown adapter')
    digest = request.pop('plugin_hash')
    if not re.fullmatch('[a-f0-9]{64}', digest):
        raise ValueError('bad plugin version')
    package = 'auto-mas-' + request['module'].replace('_', '-')
    plugin = HOME.parent.parent / package / digest / 'src'
    if not (plugin / request['module'] / '__init__.py').is_file():
        raise FileNotFoundError(package)
    request['import_roots'] = [str(plugin), *sys.path]
    request['paths'] = dict(source_root=str(HOME), work_path=str(work), data_path=str(work / 'data'), cwd=str(work))
    (work / 'data').mkdir()
    await serve(request, Bridge(channel, channel))
    return channel.result


def main():
    pipe = sys.argv[1]
    if not re.fullmatch('YomoriMas_[0-9a-f]{32}', pipe):
        return 2
    if len(sys.argv) == 2:
        code = limited_child(pipe)
        if code is not None:
            return code
    if ct.windll.shell32.IsUserAnAdmin():
        return 3
    with tempfile.TemporaryDirectory(prefix='YomoriMas-', ignore_cleanup_errors=True) as folder:
        with open('\\\\.\\pipe\\' + pipe, 'r+b', buffering=0) as wire:
            try:
                return asyncio.run(run(wire, Path(folder)))
            finally:
                os.chdir(HOME)


if __name__ == '__main__':
    sys.exit(main())
