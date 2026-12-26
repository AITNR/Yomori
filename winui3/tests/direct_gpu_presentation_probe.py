"""Probe named D3D11 textures as Composition Swapchain buffers without compiling.

By default the writer runs in a separate process in the same Windows session.
For a cross-session run, start the reader with --writer-sid <SID>, then run
its printed --write command in the target session. Use a copy of this script in
a directory readable by both users. The probe prints each process session ID
and selects the reader's DXGI adapter by LUID even if adapter order differs.
Use --baseline-reader to compare the previous BGRA-only reader on the same GPU.
"""
import argparse
import ctypes as ct
from ctypes import wintypes as wt
from contextlib import ExitStack
import subprocess
import sys
import time
import uuid
from pathlib import Path


PTR = ct.c_void_p
OUT = ct.POINTER(PTR)
UINT = ct.c_uint32
HRESULT = ct.c_long
SIZE = 128
FRAMES = ((1, 0, 0, 1), (0, 1, 0, 1), (0, 0, 1, 1))
WAIT_TIMEOUT = 258
ACCESS = 0x80000001  # DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE
SHARED_NT = 0x802  # SHARED_NTHANDLE | SHARED
RTV = 0x28  # RENDER_TARGET | SHADER_RESOURCE
BGRA8 = 87
BGRA_SUPPORT = 0x20
PREVENT_INTERNAL_THREADING_OPTIMIZATIONS = 0x08
FACTORY = "770AAE78-F26F-4DBA-A829-253C83D1B387"
DEVICE1 = "A04BFB29-08EF-43D6-A49C-A9BDBDCBE686"
DXGI_DEVICE = "54EC77FA-1377-44E6-8C32-88FD5F44C84C"
TEXTURE2D = "6F15AAF2-D208-4E89-9AB4-489535D34F9C"
RESOURCE1 = "30961379-4609-4A41-998E-54FE567EE0C1"
PRESENTATION_FACTORY = "8FB37B58-1D74-4F64-A49C-1F97A80A2EC0"
COMPOSITION_DEVICE = "C37EA93A-E7AA-450D-B16F-9746CB0407F3"


class TextureDesc(ct.Structure):
    _fields_ = [(name, UINT) for name in (
        "width", "height", "mips", "layers", "format", "samples", "sample_quality",
        "usage", "bind", "cpu", "misc",
    )]


class AdapterDesc(ct.Structure):
    _fields_ = [
        ("description", wt.WCHAR * 128), ("vendor", UINT), ("device", UINT),
        ("subsystem", UINT), ("revision", UINT), ("dedicated_video", ct.c_size_t),
        ("dedicated_system", ct.c_size_t), ("shared_system", ct.c_size_t),
        ("luid", ct.c_uint64), ("flags", UINT),
    ]


class SecurityAttributes(ct.Structure):
    _fields_ = [("length", UINT), ("descriptor", PTR), ("inherit", wt.BOOL)]


def guid(value):
    return (ct.c_ubyte * 16).from_buffer_copy(uuid.UUID(value).bytes_le)


def api(dll, name, result, *types):
    proc = getattr(ct.WinDLL(dll, use_last_error=True), name)
    proc.restype = result
    proc.argtypes = types
    return proc


def com(obj, slot, result, types, *args):
    table = ct.cast(obj, ct.POINTER(ct.POINTER(PTR))).contents
    return ct.WINFUNCTYPE(result, PTR, *types)(table[slot])(obj, *args)


def check(label, result):
    if result < 0:
        raise OSError(f"{label}: HRESULT 0x{result & 0xffffffff:08X}")


def adopt(stack, obj):
    if not obj:
        raise OSError("COM returned a null object")
    stack.callback(com, obj, 2, UINT, [])  # IUnknown::Release
    return obj


def output(stack, label, obj, slot, types, *args):
    result = PTR()
    check(label, com(obj, slot, HRESULT, [*types, OUT], *args, ct.byref(result)))
    return adopt(stack, result)


def query(stack, obj, iid):
    return output(stack, f"QueryInterface({iid})", obj, 0, [PTR], guid(iid))


def device(stack, adapter_index, adapter_luid=None, *, flags=BGRA_SUPPORT):
    factory, device_ptr, context = PTR(), PTR(), PTR()
    create_factory = api("dxgi", "CreateDXGIFactory1", HRESULT, PTR, OUT)
    check("CreateDXGIFactory1", create_factory(guid(FACTORY), ct.byref(factory)))
    adopt(stack, factory)
    if adapter_luid is None:
        adapter = output(stack, "EnumAdapters1", factory, 12, [UINT], adapter_index)
        desc = AdapterDesc()
        check("GetDesc1", com(adapter, 10, HRESULT, [PTR], ct.byref(desc)))
    else:
        adapter = None
        for index in range(32):
            candidate = PTR()
            result = com(factory, 12, HRESULT, [UINT, OUT], index, ct.byref(candidate))
            if result & 0xffffffff == 0x887A0002:  # DXGI_ERROR_NOT_FOUND
                break
            check("EnumAdapters1", result)
            adopt(stack, candidate)
            desc = AdapterDesc()
            check("GetDesc1", com(candidate, 10, HRESULT, [PTR], ct.byref(desc)))
            if desc.luid == adapter_luid:
                adapter = candidate
                break
        if adapter is None:
            raise RuntimeError(f"Reader adapter LUID 0x{adapter_luid:X} is unavailable in the writer session")

    session = UINT()
    get_session = api("kernel32", "ProcessIdToSessionId", wt.BOOL, UINT, ct.POINTER(UINT))
    if not get_session(api("kernel32", "GetCurrentProcessId", UINT)(), ct.byref(session)):
        raise ct.WinError(ct.get_last_error())
    print(f"Session {session.value}: {desc.description}, LUID 0x{desc.luid:X}", flush=True)
    create_device = api("d3d11", "D3D11CreateDevice", HRESULT, PTR, UINT, PTR, UINT,
                        PTR, UINT, UINT, OUT, PTR, OUT)
    check("D3D11CreateDevice", create_device(adapter, 0, None, flags, None, 0, 7,
                                             ct.byref(device_ptr), None, ct.byref(context)))
    adopt(stack, device_ptr)
    adopt(stack, context)
    actual = com(device_ptr, 38, UINT, [])  # ID3D11Device::GetCreationFlags
    print(f"D3D11 flags: requested=0x{flags:02X}, actual=0x{actual:02X}", flush=True)
    if actual != flags:
        raise RuntimeError("Unexpected D3D11 device creation flags")
    return device_ptr, context, desc.luid


def named_event(stack, name, security=None, create=False):
    if create:
        fn = api("kernel32", "CreateEventW", PTR, PTR, wt.BOOL, wt.BOOL, wt.LPCWSTR)
        handle = fn(security, False, False, name)
    else:
        fn = api("kernel32", "OpenEventW", PTR, UINT, wt.BOOL, wt.LPCWSTR)
        handle = fn(0x100002, False, name)  # SYNCHRONIZE | EVENT_MODIFY_STATE
    if not handle:
        raise ct.WinError(ct.get_last_error())
    stack.callback(api("kernel32", "CloseHandle", wt.BOOL, PTR), handle)
    return handle


def signal(event):
    if not api("kernel32", "SetEvent", wt.BOOL, PTR)(event):
        raise ct.WinError(ct.get_last_error())


def write(adapter, name, luid):
    wait = api("kernel32", "WaitForSingleObject", UINT, PTR, UINT)
    with ExitStack() as stack:
        dev, ctx, _ = device(stack, adapter, luid)
        dev1 = query(stack, dev, DEVICE1)
        buffers = []
        for index in range(2):
            texture = output(stack, "OpenSharedResourceByName", dev1, 49,
                             [wt.LPCWSTR, UINT, PTR], f"{name}_{index}", ACCESS, guid(TEXTURE2D))
            view = output(stack, "CreateRenderTargetView", dev, 9, [PTR, PTR], texture, None)
            ready = named_event(stack, f"{name}_ready{index}")
            writable = named_event(stack, f"{name}_write{index}")
            buffers.append((view, ready, writable))
        query_desc = (UINT * 2)(0, 0)  # D3D11_QUERY_EVENT
        completed = output(stack, "CreateQuery", dev, 24, [PTR], ct.byref(query_desc))
        for frame, color in enumerate(FRAMES):
            view, ready, writable = buffers[frame % len(buffers)]
            if wait(writable, 8000) != 0:
                raise TimeoutError(f"Writer timed out waiting for buffer for frame {frame}")
            com(ctx, 50, None, [PTR, PTR], view, (ct.c_float * 4)(*color))
            com(ctx, 28, None, [PTR], completed)  # End
            com(ctx, 111, None, [])  # Flush submits but doesn't wait for the write.
            deadline = time.monotonic() + 2
            done = wt.BOOL()
            while True:
                result = com(ctx, 29, HRESULT, [PTR, PTR, UINT, UINT],
                             completed, ct.byref(done), ct.sizeof(done), 1)
                check("GetData", result)
                if result == 0 and done.value:
                    break
                if time.monotonic() >= deadline:
                    raise TimeoutError("GPU write did not complete")
                time.sleep(0.001)
            signal(ready)
            print(f"Writer published frame {frame}", flush=True)


def reader(adapter, writer_sid, writer_timeout, baseline_reader=False):
    close = api("kernel32", "CloseHandle", wt.BOOL, PTR)
    wait = api("kernel32", "WaitForSingleObject", UINT, PTR, UINT)
    name = f"{'Global' if writer_sid else 'Local'}\\YomoriGpuProbe_{uuid.uuid4().hex}"
    with ExitStack() as stack:
        flags = BGRA_SUPPORT
        if not baseline_reader:
            flags |= PREVENT_INTERNAL_THREADING_OPTIMIZATIONS
        dev, _, luid = device(stack, adapter, flags=flags)
        factory = PTR()
        create_factory = api("dcomp", "CreatePresentationFactory", HRESULT, PTR, PTR, OUT)
        check("CreatePresentationFactory", create_factory(dev, guid(PRESENTATION_FACTORY), ct.byref(factory)))
        adopt(stack, factory)
        if not com(factory, 3, ct.c_ubyte, []):
            raise RuntimeError("Composition Swapchain presentation unsupported")
        manager = output(stack, "CreatePresentationManager", factory, 5, [])
        create_handle = api("dcomp", "DCompositionCreateSurfaceHandle", HRESULT, UINT, PTR, OUT)
        surface_handle = PTR()
        check("DCompositionCreateSurfaceHandle", create_handle(3, None, ct.byref(surface_handle)))
        stack.callback(close, surface_handle)
        surface = output(stack, "CreatePresentationSurface", manager, 4, [PTR], surface_handle)
        check("SetAlphaMode", com(surface, 6, HRESULT, [UINT], 3))  # DXGI_ALPHA_MODE_IGNORE
        check("SetSourceRect", com(surface, 7, HRESULT, [PTR], ct.byref(wt.RECT(0, 0, SIZE, SIZE))))

        create_window = api("user32", "CreateWindowExW", PTR, UINT, wt.LPCWSTR, wt.LPCWSTR,
                            UINT, ct.c_int, ct.c_int, ct.c_int, ct.c_int, PTR, PTR, PTR, PTR)
        hwnd = create_window(0x00200008, "Static", "Yomori composition probe", 0x90000000,
                             80, 80, SIZE, SIZE, None, None, None, None)
        if not hwnd:
            raise ct.WinError(ct.get_last_error())
        stack.callback(api("user32", "DestroyWindow", wt.BOOL, PTR), hwnd)
        peek = api("user32", "PeekMessageW", wt.BOOL, PTR, PTR, UINT, UINT, UINT)
        translate = api("user32", "TranslateMessage", wt.BOOL, PTR)
        dispatch = api("user32", "DispatchMessageW", ct.c_ssize_t, PTR)

        def pump_messages():
            message = wt.MSG()
            while peek(ct.byref(message), None, 0, 0, 1):
                translate(ct.byref(message))
                dispatch(ct.byref(message))

        dxgi_device = query(stack, dev, DXGI_DEVICE)
        comp = PTR()
        create_comp = api("dcomp", "DCompositionCreateDevice", HRESULT, PTR, PTR, OUT)
        check("DCompositionCreateDevice", create_comp(dxgi_device, guid(COMPOSITION_DEVICE), ct.byref(comp)))
        adopt(stack, comp)
        target = output(stack, "CreateTargetForHwnd", comp, 6, [PTR, wt.BOOL], hwnd, True)
        visual = output(stack, "CreateVisual", comp, 7, [])
        content = output(stack, "CreateSurfaceFromHandle", comp, 10, [PTR], surface_handle)
        check("SetContent", com(visual, 15, HRESULT, [PTR], content))
        check("SetRoot", com(target, 3, HRESULT, [PTR], visual))
        check("Commit", com(comp, 3, HRESULT, []))
        check("WaitForCommitCompletion", com(comp, 4, HRESULT, []))

        security = None
        if writer_sid:
            descriptor = PTR()
            sddl = f"D:P(A;;GA;;;OW)(A;;GA;;;SY)(A;;GA;;;{writer_sid})"
            convert = api("advapi32", "ConvertStringSecurityDescriptorToSecurityDescriptorW",
                          wt.BOOL, wt.LPCWSTR, UINT, OUT, PTR)
            if not convert(sddl, 1, ct.byref(descriptor), None):
                raise ct.WinError(ct.get_last_error())
            stack.callback(api("kernel32", "LocalFree", PTR, PTR), descriptor)
            attrs = SecurityAttributes(ct.sizeof(SecurityAttributes), descriptor, False)
            security = ct.byref(attrs)

        buffers = []
        for index in range(2):
            desc = TextureDesc(SIZE, SIZE, 1, 1, BGRA8, 1, 0, 0, RTV, 0, SHARED_NT)
            texture = output(stack, "CreateTexture2D", dev, 5, [PTR, PTR], ct.byref(desc), None)
            resource = query(stack, texture, RESOURCE1)
            handle = PTR()
            check("CreateSharedHandle", com(resource, 13, HRESULT, [PTR, UINT, wt.LPCWSTR, OUT],
                                             security, ACCESS, f"{name}_{index}", ct.byref(handle)))
            stack.callback(close, handle)
            buffer = output(stack, "AddBufferFromResource", manager, 3, [PTR], texture)
            event = PTR()
            check("GetAvailableEvent", com(buffer, 3, HRESULT, [OUT], ct.byref(event)))
            stack.callback(close, event)
            ready = named_event(stack, f"{name}_ready{index}", security, create=True)
            writable = named_event(stack, f"{name}_write{index}", security, create=True)
            signal(writable)
            buffers.append((buffer, event, ready, writable))

        command = [sys.executable, str(Path(__file__).resolve()), "--luid", hex(luid), "--write", name]
        writer = None
        if writer_sid:
            print(subprocess.list2cmdline(command), flush=True)
        else:
            writer = subprocess.Popen(command)
            stack.callback(writer.wait, 10)

        get_dc = api("user32", "GetDC", PTR, PTR)
        release_dc = api("user32", "ReleaseDC", ct.c_int, PTR, PTR)
        get_pixel = api("gdi32", "GetPixel", UINT, PTR, ct.c_int, ct.c_int)
        for frame, expected in enumerate((0x0000FF, 0x00FF00, 0xFF0000)):
            buffer, available, ready, _ = buffers[frame % len(buffers)]
            deadline = time.monotonic() + (writer_timeout if writer_sid and not frame else 5)
            while (result := wait(ready, 10)) == WAIT_TIMEOUT:
                pump_messages()
                if writer is not None and writer.poll() not in (None, 0):
                    raise RuntimeError(f"Writer exited with code {writer.returncode}")
                if time.monotonic() >= deadline:
                    raise TimeoutError(f"Writer did not publish frame {frame}")
            if result != 0:
                raise OSError(f"Waiting for frame failed: {result}")
            check("SetBuffer", com(surface, 4, HRESULT, [PTR], buffer))
            check("Present", com(manager, 9, HRESULT, []))
            deadline = time.monotonic() + 5
            while True:
                pump_messages()
                dc = get_dc(None)
                try:
                    pixel = get_pixel(dc, 80 + SIZE // 2, 80 + SIZE // 2)
                finally:
                    release_dc(None, dc)
                if pixel == expected:
                    break
                if time.monotonic() >= deadline:
                    raise RuntimeError(f"Frame {frame}: screen pixel 0x{pixel:08X}, expected 0x{expected:08X}")
                time.sleep(0.02)
            if wait(available, 0) != WAIT_TIMEOUT:
                raise RuntimeError(f"Frame {frame} still visible but buffer marked reusable")
            print(f"Frame {frame} displayed (0x{pixel:06X}); its buffer is busy", flush=True)
            if frame:
                _, old_available, _, old_writable = buffers[(frame - 1) % len(buffers)]
                if wait(old_available, 2000) != 0:
                    raise TimeoutError("Previous buffer did not become available")
                signal(old_writable)
                print("Previous buffer retired and returned to writer", flush=True)
        if writer is not None and writer.wait(5) != 0:
            raise RuntimeError(f"Writer exited with code {writer.returncode}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--adapter", type=int, default=0, help="DXGI adapter index on this session")
    parser.add_argument("--baseline-reader", action="store_true",
                        help="Use the original 0x20 reader flags instead of 0x28; writer always uses 0x20")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--write", metavar="NAME")
    mode.add_argument("--writer-sid", metavar="SID")
    parser.add_argument("--luid", type=lambda value: int(value, 0), help="Reader adapter LUID for --write")
    parser.add_argument("--writer-timeout", type=int, default=90, help="Seconds to start the cross-session writer")
    args = parser.parse_args()
    if args.write:
        if args.baseline_reader:
            parser.error("--baseline-reader only applies to the reader")
        write(args.adapter, args.write, args.luid)
    else:
        reader(args.adapter, args.writer_sid, args.writer_timeout, args.baseline_reader)
