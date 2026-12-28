"""Exercise the shipped H.264 DLL with synthetic, keyed BGRA frames only. No desktop or RTC."""
import argparse
import subprocess
import ctypes as ct
import re
import uuid
from contextlib import ExitStack, contextmanager
from ctypes import wintypes as wt
from pathlib import Path

from direct_gpu_presentation_probe import (
    ACCESS, BGRA8, BGRA_SUPPORT, DEVICE1, FACTORY, HRESULT, OUT, PTR, RESOURCE1, TEXTURE2D,
    UINT, AdapterDesc, TextureDesc, adopt, api, check, com, guid, output, query,
)

MUTEX = '9D8E1289-D7B3-465F-8126-250E349AF85D'
W, H = 1920, 1080
CAPACITY = 2 * 1024 * 1024 - 16


class InitialData(ct.Structure):
    _fields_ = [('data', PTR), ('pitch', UINT), ('depth', UINT)]


def find_reader(stack, luid):
    factory = PTR()
    create = api('dxgi', 'CreateDXGIFactory1', HRESULT, PTR, OUT)
    check('factory', create(guid(FACTORY), ct.byref(factory)))
    adopt(stack, factory)
    for index in range(32):
        adapter = PTR()
        hr = com(factory, 12, HRESULT, [UINT, OUT], index, ct.byref(adapter))
        if hr & 0xffffffff == 0x887A0002:  # DXGI_ERROR_NOT_FOUND
            break
        check('EnumAdapters1', hr)
        adopt(stack, adapter)
        desc = AdapterDesc()
        check('GetDesc1', com(adapter, 10, HRESULT, [PTR], ct.byref(desc)))
        if desc.flags & 2 or (luid is not None and desc.luid != luid):
            continue
        # Some virtual adapters are not flagged SOFTWARE but reject VIDEO_SUPPORT.
        # Probe all candidates. Never hide errors on an explicitly selected adapter.
        pair = make_device(stack, adapter, True, probe=luid is None)
        if pair is not None:
            return adapter, pair[0]
    return None


def make_device(stack, adapter, video, *, probe=False):
    device, context = PTR(), PTR()
    create = api('d3d11', 'D3D11CreateDevice', HRESULT, PTR, UINT, PTR, UINT, PTR, UINT, UINT, OUT, PTR, OUT)
    levels = (UINT * 2)(0xb000, 0xa100)
    flags = BGRA_SUPPORT | (0x800 if video else 0)
    hr = create(adapter, 0, None, flags, levels, 2, 7, ct.byref(device), None, ct.byref(context))
    if probe and (hr & 0xffffffff) == 0x887A0004:  # DXGI_ERROR_UNSUPPORTED
        print('D3D11 video device unsupported on candidate adapter (0x887A0004)')
        return None
    check('D3D11CreateDevice', hr)
    return adopt(stack, device), adopt(stack, context)


@contextmanager
def locked(mutex, key):
    hr = com(mutex, 8, HRESULT, [ct.c_uint64, UINT], key, 250)
    if hr != 0:  # WAIT_TIMEOUT and WAIT_ABANDONED are not successful acquisitions.
        raise RuntimeError(f'AcquireSync: 0x{hr & 0xffffffff:08X}')
    try:
        yield
    finally:
        check('ReleaseSync', com(mutex, 9, HRESULT, [ct.c_uint64], 1 - key))


def shared_frames(stack, adapter, reader):
    writer, context = make_device(stack, adapter, False)
    # Match DirectFrameSlot: SRV only, SHARED_NTHANDLE | SHARED_KEYEDMUTEX.
    desc = TextureDesc(W, H, 1, 1, BGRA8, 1, 0, 0, 0x08, 0, 0x900)
    texture = output(stack, 'shared texture', reader, 5, [PTR, PTR], ct.byref(desc), None)
    resource = query(stack, texture, RESOURCE1)
    name = 'Local\\YomoriEncoderTest_' + uuid.uuid4().hex
    handle = PTR()
    check('CreateSharedHandle', com(resource, 13, HRESULT, [PTR, UINT, wt.LPCWSTR, OUT],
                                    None, ACCESS, name, ct.byref(handle)))
    stack.callback(api('kernel32', 'CloseHandle', wt.BOOL, PTR), handle)
    target = output(stack, 'OpenSharedResourceByName', query(stack, writer, DEVICE1), 49,
                    [wt.LPCWSTR, UINT, PTR], name, ACCESS, guid(TEXTURE2D))
    write_lock, read_lock = query(stack, target, MUTEX), query(stack, texture, MUTEX)
    desc.misc = desc.bind = 0
    sources = []
    for gray in (48, 112, 192):
        pixels = ct.create_string_buffer(bytes([gray, gray, gray, 255]) * (W * H))
        data = InitialData(ct.cast(pixels, PTR), 4 * W, 4 * W * H)
        src = output(stack, 'synthetic texture', writer, 5, [PTR, PTR], ct.byref(desc), ct.byref(data))
        sources.append((src, gray))

    @contextmanager
    def frame(index):
        src, gray = sources[index % len(sources)]
        with locked(write_lock, 0):
            com(context, 47, None, [PTR, PTR], target, src)  # CopyResource
            com(context, 111, None, [])  # Flush
        with locked(read_lock, 1):
            yield texture, gray
    return frame


def decode_recovery(ffmpeg, packets):
    # Match the Annex-B subsets submitted to RTC; never read a real desktop.
    stream = []
    sets = b''
    for packet in packets:
        starts = list(re.finditer(rb'\x00\x00\x00?\x01', packet))
        units = [(packet[m.end()] & 31, packet[m.start():starts[i+1].start() if i+1 < len(starts) else len(packet)])
                 for i, m in enumerate(starts)]
        header = b''.join(data for kind, data in units if kind in (7, 8))
        if header:
            sets = header
        body = b''.join(data for kind, data in units if kind in (1, 5))
        stream.append((sets if any(kind == 5 for kind, _ in units) else b'') + body)
    def decode(start):
        result = subprocess.run([str(ffmpeg), '-v', 'error', '-f', 'h264', '-i', 'pipe:0', '-vf', 'scale=16:16',
                                 '-pix_fmt', 'gray', '-f', 'rawvideo', 'pipe:1'], input=b''.join(stream[start:]),
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=15, check=True)
        return result.stdout
    full = decode(0)
    late = decode(1)
    if len(full) != 12 * 256 or len(late) < 8 * 256 or not full.endswith(late):
        raise RuntimeError('decoder failed to recover at the next independent frame')
    print(f'PASS Skydive midstream recovery: full={len(full)//256} late={len(late)//256} bytes={sum(map(len,stream))}')


def run(stack, args):
    if args.recovery_decoder and (not args.recovery_decoder.is_absolute() or not args.recovery_decoder.is_file()):
        raise RuntimeError('explicit local decoder required')
    dll = ct.WinDLL(str(args.dll.resolve(strict=True)), winmode=0x900)
    common = [OUT, PTR, ct.c_int64, PTR, UINT, ct.POINTER(UINT), ct.POINTER(UINT), ct.POINTER(UINT), UINT, PTR]
    dll.sky_encode_v2.argtypes = common
    encode = dll.sky_encode_v3
    encode.argtypes = common + [ct.POINTER(UINT)]
    encode.restype = HRESULT
    dll.sky_release.argtypes = [PTR]
    dll.sky_release.restype = None
    camera = dll.sky_camera_rows_v1
    camera.argtypes = [PTR, ct.c_int64, UINT, UINT, PTR, UINT]
    camera.restype = HRESULT
    rows = (ct.c_ubyte * (16 * W))()
    if camera(None, 1, W, H, rows, len(rows)) & 0xffffffff != 0x80070057:
        raise RuntimeError('invalid camera sample accepted')
    print('PASS Skydive camera rows ABI')
    request = dll.sky_request_keyframe_v1
    request.argtypes = [PTR]
    request.restype = HRESULT
    if request(None) & 0xffffffff != 0x80070057:
        raise RuntimeError('invalid keyframe request accepted')
    print('PASS Skydive keyframe request ABI')
    state = PTR()
    data, luma = (ct.c_ubyte * CAPACITY)(), (ct.c_ubyte * 256)()

    def call(texture, stamp):
        n, w, h, stage = (UINT(0xffffffff) for _ in range(4))
        hr = encode(ct.byref(state), texture, stamp, data, CAPACITY, ct.byref(n), ct.byref(w),
                    ct.byref(h), 0, luma, ct.byref(stage))
        return hr & 0xffffffff, stage.value, n.value, w.value, h.value

    invalid = (0x80070057, 1, 0, 0, 0)
    if call(None, 1) != invalid or state.value:
        raise RuntimeError('invalid input was not rejected before initialization')
    print('PASS Skydive encoder exports and invalid-input stage')
    selected = find_reader(stack, args.luid)
    if selected is None:
        if args.allow_missing_hardware and args.luid is None:
            print('SKIP hardware encode: no supported D3D11 hardware video device')
            return
        raise RuntimeError('required hardware adapter unavailable')
    frame = shared_frames(stack, *selected)
    for generation in range(2):
        try:
            packets = []
            for index in range(12 if args.recovery_decoder else 3):
                stamp = 1000000 + (generation * 12 + index) * 125
                force = (index > 0 and index % 4 == 0) if args.recovery_decoder else index == 2
                with frame(index) as (texture, gray):
                    if force:
                        force_hr = request(state) & 0xffffffff
                    hr, stage, n, w, h = call(texture, stamp)
                    if (args.allow_missing_hardware and args.luid is None and generation == index == 0
                            and stage == 6 and hr == 0xC00D5212 and not state.value):
                        print('SKIP hardware encode: no matching hardware H.264 transform')
                        return
                    if hr or stage or not state.value:
                        raise RuntimeError(f'encode failed: stage={stage} HRESULT=0x{hr:08X}')
                    if (w, h) != (1280, 720) or not 5 <= n <= CAPACITY or set(luma) != {gray}:
                        raise RuntimeError('wrong dimensions, output length or stale keyed texture')
                    for t, x, y, count in ((stamp - 1, W, H, len(rows)), (stamp, W - 1, H, len(rows)),
                                           (stamp, W, H + 1, len(rows)), (stamp, W, H, len(rows) - 1)):
                        if camera(state, t, x, y, rows, count) & 0xffffffff != 0x80070057:
                            raise RuntimeError('camera accepted stale timestamp, size or capacity')
                    if camera(state, stamp, W, H, rows, len(rows)) or set(rows) != {gray}:
                        raise RuntimeError('missing or stale camera rows')
                    if camera(state, stamp, W, H, rows, len(rows)) & 0xffffffff != 0x80070057:
                        raise RuntimeError('reused camera sample')
                    packets.append(bytes(data[:n]))
                    units = {b[0] & 31 for b in re.split(rb'\x00\x00\x00?\x01', bytes(data[:n]))[1:] if b}
                    if not units.intersection({1, 5}) or index == 0 and not {5, 7, 8}.issubset(units):
                        raise RuntimeError('missing Annex-B slice or first IDR')
                    if force:
                        print(f'keyframe request=0x{force_hr:08X} observed IDR={5 in units}')
                    print(f'encoder={generation + 1} frame={index + 1} {w}x{h} bytes={n} IDR={5 in units}')
                    if index == 2 and call(texture, stamp) != invalid:
                        raise RuntimeError('duplicate timestamp accepted')
            if args.recovery_decoder:
                decode_recovery(args.recovery_decoder, packets)
        finally:
            if state.value:
                dll.sky_release(state)
                state.value = None
    print('PASS Skydive hardware H.264: keyed SRV 0x08, two devices, IDR, stale rejection, rebuild')


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('dll', type=Path)
    parser.add_argument('--recovery-decoder', type=Path, help='absolute local ffmpeg path for optional synthetic mid-stream decoding')
    parser.add_argument('--luid', type=lambda v: int(v, 0))
    parser.add_argument('--allow-missing-hardware', action='store_true')
    with ExitStack() as stack:
        check('COM MTA', api('ole32', 'CoInitializeEx', HRESULT, PTR, UINT)(None, 0))
        stack.callback(api('ole32', 'CoUninitialize', None))
        run(stack, parser.parse_args())
