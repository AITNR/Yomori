"""Windows CI: start the packaged peer through the production sandbox. No signaling or frames."""
import json
import ctypes as c
from ctypes import wintypes as w
import msvcrt
import os
from pathlib import Path
import sys
from threading import Thread


def read_exact(fd, length):
    data = bytearray()
    while len(data) < length:
        part = os.read(fd, length - len(data))
        if not part:
            raise EOFError("early sandbox exit")
        data.extend(part)
    return bytes(data)


def check(native, peer, voice, runtime=None):
    kernel = c.WinDLL("kernel32", use_last_error=True)
    kernel.CloseHandle.argtypes = [w.HANDLE]
    kernel.WaitForSingleObject.argtypes = [w.HANDLE, w.DWORD]
    launch = c.WinDLL(str(native)).sky_launch
    launch.restype = c.c_long
    launch.argtypes = [w.LPCWSTR, w.HANDLE, w.HANDLE, c.POINTER(w.HANDLE), c.POINTER(w.HANDLE)]
    job, process = w.HANDLE(), w.HANDLE()
    incoming, parent_write = os.pipe()
    parent_read, outgoing = os.pipe()
    os.set_inheritable(incoming, True)
    os.set_inheritable(outgoing, True)
    try:
        hr = launch(str(peer), msvcrt.get_osfhandle(incoming), msvcrt.get_osfhandle(outgoing), c.byref(job), c.byref(process))
    finally:
        os.close(incoming)
        os.close(outgoing)
    valid = []
    def receive():
        try:
            header = read_exact(parent_read, 5)
            length = int.from_bytes(header[1:], 'little')
            if header[:1] == b'E' and length == 1:
                valid.append(('error', read_exact(parent_read, 1)[0]))
                return
            if header[:1] != b'O' or not 1 <= length <= 262144: return
            request = json.loads(read_exact(parent_read, length))
            sdp = request['transport']['sdp'].lower()
            computer = request['session']['computer']
            if not (request['session']['input'] == [] and computer['inspect'] and computer['command_extensions'] == ['confirm', 'annotations.clear']
                    and computer['previews'] == ['label_text', 'ink']
                    and computer['drawing']['supported'] == ['canvas','ink','box','fill','rect','line','platter','circle','arc','polyline','label']
                    and 'm=application' in sdp and 'h264/90000' in sdp and 'opus/48000/2' in sdp): return
            # No service, devices or remote description: EOF runs the native peer destructor.
            valid.append(('offer', 0))
        except (OSError, EOFError, KeyError, ValueError):
            return
    reader = Thread(target=receive, daemon=True)
    try:
        if hr or not job.value or not process.value: raise RuntimeError(f'sky_launch HRESULT 0x{hr & 0xffffffff:08x}')
        config = json.dumps(dict(runtime=runtime or 'untrusted.dll', voice=voice, model='sd-fast', effort='low')).encode()
        os.write(parent_write, b'P'+len(config).to_bytes(4, 'little')+config)
        reader.start()
        reader.join(15)
        expected = [('offer',0)] if runtime else [('error',32)]
        if valid != expected: raise RuntimeError(f'unexpected RTC bootstrap classification: {valid}')
        os.close(parent_write)
        parent_write = None
        if kernel.WaitForSingleObject(process, 4000) != 0: raise RuntimeError('RTC worker did not settle after EOF')
    finally:
        if job.value:
            kernel.CloseHandle(job)
        exited = not process.value or kernel.WaitForSingleObject(process, 3500) == 0
        if process.value:
            kernel.CloseHandle(process)
        if parent_write is not None: os.close(parent_write)
        if reader.is_alive():
            reader.join(2)
        os.close(parent_read)
        if not exited:
            raise RuntimeError("sandbox peer still running")
    print('PASS Skydive AppContainer:', 'native RTC offer' if runtime else 'untrusted runtime rejected', 'no device, cleanup, voice option', voice)

if __name__ == "__main__":
    for voice in (False, True):
        check(*(Path(x).resolve(strict=True) for x in sys.argv[1:3]), voice=voice,
              runtime=str(Path(sys.argv[3]).resolve(strict=True)) if len(sys.argv)==4 else None)
