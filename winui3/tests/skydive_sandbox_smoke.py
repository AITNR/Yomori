"""Windows CI: start the packaged peer through the production sandbox. No signaling or frames."""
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


def check(native, peer, voice):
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

    failure = []

    def receive():
        try:
            header = read_exact(parent_read, 5)
            length = int.from_bytes(header[1:], "little")
            if header[:1] != b"O" or not 1 <= length <= 131072:
                return
            offer = read_exact(parent_read, length).lower()
            sections = offer.replace(b"\r\n", b"\n").split(b"\nm=")[1:]
            audio = [section.splitlines() for section in sections if section.startswith(b"audio ")]
            video = [section.splitlines() for section in sections if section.startswith(b"video ")]
            valid.append(len(sections) == 3 and len(audio) == len(video) == 1
                         and [line for line in audio[0] if line in (b"a=inactive", b"a=sendonly", b"a=recvonly", b"a=sendrecv")]
                         == [b"a=sendonly" if voice else b"a=inactive"]
                         and any(line.startswith(b"a=ssrc:") for line in audio[0]) == voice
                         and b"a=sendonly" in video[0] and b"h264/90000" in offer
                         and b"opus/48000/2" in offer and b"m=application" in offer)
            # Local malformed answer only. Exercise the failure IPC without signaling,
            # accepting media or sending anything to a server.
            os.write(parent_write, b"A\x02\0\0\0{}")
            failure.append(read_exact(parent_read, 6))
        except (OSError, EOFError):
            return

    reader = Thread(target=receive, daemon=True)
    try:
        if hr or not job.value or not process.value:
            raise RuntimeError(f"sky_launch HRESULT 0x{hr & 0xffffffff:08x}")
        # Closed by default, voice mode only exercises negotiation. Never opens a device.
        os.write(parent_write, b"P\x01\0\0\0" + bytes([int(voice)]))
        reader.start()
        reader.join(15)
        if valid != [True]:
            raise RuntimeError("missing or invalid sandbox video offer")
        if failure != [b"E\x01\0\0\0\x05"]:
            raise RuntimeError("missing bounded media rejection status")
    finally:
        if job.value:
            kernel.CloseHandle(job)
        exited = not process.value or kernel.WaitForSingleObject(process, 3500) == 0
        if process.value:
            kernel.CloseHandle(process)
        os.close(parent_write)
        if reader.is_alive():
            reader.join(2)
        os.close(parent_read)
        if not exited:
            raise RuntimeError("sandbox peer still running")
    print("PASS Skydive AppContainer: H264, data channel, no device, bounded answer rejection, job cleanup; audio=" + ("sendonly" if voice else "inactive"))


if __name__ == "__main__":
    for voice in (False, True):
        check(*(Path(x).resolve(strict=True) for x in sys.argv[1:]), voice=voice)
