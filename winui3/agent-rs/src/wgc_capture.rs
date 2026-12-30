// Windows.Graphics.Capture（WGC）GPU 跨会话采集后端（零外部 crate 依赖）。
//
// 设计动机：
//   1. 实机已验证 Windows 在非 Console 的 RDP 副会话中拒绝 IDXGIOutput1::DuplicateOutput（0x80070005）；
//   2. WGC（IGraphicsCaptureItemInterop::CreateForMonitor + Direct3D11CaptureFramePool::CreateFreeThreaded）
//      是微软官方支持在 RDP 会话内运行的 GPU 合成帧采集 API，且通过 FrameArrived 事件驱动：
//      - 静止桌面：不触发回调，工作线程在 Condvar 上休眠，CPU 接近 0.00%；
//      - 高动态 3D 游戏：DWM 在 GPU 侧直接出帧，省去 GDI BitBlt 的 CPU 合成回读开销。
//   3. 全部 COM/WinRT IID 与 vtable 索引均已对照 Windows 10.0.26100.0 SDK 头文件核实。

use std::ffi::c_void;
use std::marker::PhantomData;
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::time::Instant;

#[path = "wgc_window.rs"]
mod window;
pub(crate) use window::capture_window_bgra;
#[path = "frame_export.rs"]
pub(crate) mod export;

const RO_INIT_MULTITHREADED: u32 = 1;

const MONITOR_DEFAULTTOPRIMARY: u32 = 1;
const D3D_DRIVER_TYPE_HARDWARE: u32 = 1;
const D3D_DRIVER_TYPE_WARP: u32 = 5;
const D3D11_CREATE_DEVICE_BGRA_SUPPORT: u32 = 0x20;
const D3D11_SDK_VERSION: u32 = 7;
const DIRECTX_PIXEL_FORMAT_B8G8R8A8_UNORM: i32 = 87;
const DXGI_SHARED_RESOURCE_READ: u32 = 0x8000_0000;
const DXGI_SHARED_RESOURCE_WRITE: u32 = 1;
const WAIT_TIMEOUT_HR: i32 = 0x0000_0102;
const WAIT_FAILED: u32 = u32::MAX;

const S_OK: i32 = 0;
const E_NOINTERFACE: i32 = 0x8000_4002_u32 as i32;

#[repr(C)]
#[derive(Copy, Clone, PartialEq, Eq)]
struct Guid {
    d1: u32,
    d2: u16,
    d3: u16,
    d4: [u8; 8],
}

// IUnknown: 00000000-0000-0000-C000-000000000046
const IID_IUNKNOWN: Guid = Guid {
    d1: 0x0000_0000,
    d2: 0x0000,
    d3: 0x0000,
    d4: [0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46],
};
// IAgileObject: 94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90
const IID_IAGILE_OBJECT: Guid = Guid {
    d1: 0x94ea_2b94,
    d2: 0xe9cc,
    d3: 0x49e0,
    d4: [0xc0, 0xff, 0xee, 0x64, 0xca, 0x8f, 0x5b, 0x90],
};
// IDXGIDevice: 54EC77FA-1377-44E6-8C32-88FD5F44C84C
const IID_IDXGIDEVICE: Guid = Guid {
    d1: 0x54ec_77fa,
    d2: 0x1377,
    d3: 0x44e6,
    d4: [0x8c, 0x32, 0x88, 0xfd, 0x5f, 0x44, 0xc8, 0x4c],
};
// ID3D11Texture2D: 6F15AAF2-D208-4E89-9AB4-489535D34F9C
const IID_ID3D11TEXTURE2D: Guid = Guid {
    d1: 0x6f15_aaf2,
    d2: 0xd208,
    d3: 0x4e89,
    d4: [0x9a, 0xb4, 0x48, 0x95, 0x35, 0xd3, 0x4f, 0x9c],
};
// ID3D11Device1: A04BFB29-08EF-43D6-A49C-A9BDBDCBE686
const IID_ID3D11DEVICE1: Guid = Guid {
    d1: 0xa04b_fb29,
    d2: 0x08ef,
    d3: 0x43d6,
    d4: [0xa4, 0x9c, 0xa9, 0xbd, 0xbd, 0xcb, 0xe6, 0x86],
};
// IDXGIKeyedMutex: 9D8E1289-D7B3-465F-8126-250E349AF85D
const IID_IDXGIKEYEDMUTEX: Guid = Guid {
    d1: 0x9d8e_1289,
    d2: 0xd7b3,
    d3: 0x465f,
    d4: [0x81, 0x26, 0x25, 0x0e, 0x34, 0x9a, 0xf8, 0x5d],
};
// IDirect3DDevice: A37624AB-8D5F-4650-9D3E-9EAE3D9BC670
const IID_IDIRECT3D_DEVICE: Guid = Guid {
    d1: 0xa376_24ab,
    d2: 0x8d5f,
    d3: 0x4650,
    d4: [0x9d, 0x3e, 0x9e, 0xae, 0x3d, 0x9b, 0xc6, 0x70],
};
// IDirect3DDxgiInterfaceAccess: A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1
const IID_IDIRECT3D_DXGI_INTERFACE_ACCESS: Guid = Guid {
    d1: 0xa9b3_d012,
    d2: 0x3df2,
    d3: 0x4ee3,
    d4: [0xb8, 0xd1, 0x86, 0x95, 0xf4, 0x57, 0xd3, 0xc1],
};
// IGraphicsCaptureItemInterop: 3628E81B-3CAC-4C60-B7F4-23CE0E0C3356
const IID_IGRAPHICS_CAPTURE_ITEM_INTEROP: Guid = Guid {
    d1: 0x3628_e81b,
    d2: 0x3cac,
    d3: 0x4c60,
    d4: [0xb7, 0xf4, 0x23, 0xce, 0x0e, 0x0c, 0x33, 0x56],
};
// IGraphicsCaptureItem: 79C3F95B-31F7-4EC2-A464-632EF5D30760
const IID_IGRAPHICS_CAPTURE_ITEM: Guid = Guid {
    d1: 0x79c3_f95b,
    d2: 0x31f7,
    d3: 0x4ec2,
    d4: [0xa4, 0x64, 0x63, 0x2e, 0xf5, 0xd3, 0x07, 0x60],
};
// IDirect3D11CaptureFramePoolStatics2: 589B103F-6BBC-5DF5-A991-02E28B3B66D5
const IID_IDIRECT3D11_CAPTURE_FRAME_POOL_STATICS2: Guid = Guid {
    d1: 0x589b_103f,
    d2: 0x6bbc,
    d3: 0x5df5,
    d4: [0xa9, 0x91, 0x02, 0xe2, 0x8b, 0x3b, 0x66, 0xd5],
};
// IGraphicsCaptureSession2: 2C39AE40-7D2E-5044-804E-8B6799D4CF9E
const IID_IGRAPHICS_CAPTURE_SESSION2: Guid = Guid {
    d1: 0x2c39_ae40,
    d2: 0x7d2e,
    d3: 0x5044,
    d4: [0x80, 0x4e, 0x8b, 0x67, 0x99, 0xd4, 0xcf, 0x9e],
};
// IGraphicsCaptureSession3: F2CDD966-22AE-5EA1-9596-3A289344C3BE
const IID_IGRAPHICS_CAPTURE_SESSION3: Guid = Guid {
    d1: 0xf2cd_d966,
    d2: 0x22ae,
    d3: 0x5ea1,
    d4: [0x95, 0x96, 0x3a, 0x28, 0x93, 0x44, 0xc3, 0xbe],
};
// IClosable: 30D5A829-7FA4-4026-83BB-D75BAE4EA99E
const IID_ICLOSABLE: Guid = Guid {
    d1: 0x30d5_a829,
    d2: 0x7fa4,
    d3: 0x4026,
    d4: [0x83, 0xbb, 0xd7, 0x5b, 0xae, 0x4e, 0xa9, 0x9e],
};
// ITypedEventHandler<Direct3D11CaptureFramePool*, IInspectable*>: 51A947F7-79CF-5A3E-A3A5-1289CFA6DFE8
const IID_FRAME_ARRIVED_HANDLER: Guid = Guid {
    d1: 0x51a9_47f7,
    d2: 0x79cf,
    d3: 0x5a3e,
    d4: [0xa3, 0xa5, 0x12, 0x89, 0xcf, 0xa6, 0xdf, 0xe8],
};

#[repr(C)]
#[derive(Copy, Clone, Default)]
struct Point {
    x: i32,
    y: i32,
}

#[repr(C)]
#[derive(Copy, Clone, Default, PartialEq, Eq)]
struct SizeInt32 {
    width: i32,
    height: i32,
}

#[repr(C)]
struct HStringHeader {
    reserved: [usize; 3], // 24 bytes on x64 (matches hstring.h)
}

#[repr(C)]
#[derive(Copy, Clone, Default)]
struct DxgiSampleDesc {
    count: u32,
    quality: u32,
}

#[repr(C)]
#[derive(Copy, Clone, Default)]
struct D3d11Texture2dDesc {
    width: u32,
    height: u32,
    mip_levels: u32,
    array_size: u32,
    format: u32,
    sample_desc: DxgiSampleDesc,
    usage: u32,
    bind_flags: u32,
    cpu_access_flags: u32,
    misc_flags: u32,
}

#[repr(C)]
#[derive(Copy, Clone, Default)]
struct DxgiLuid {
    low_part: u32,
    high_part: i32,
}

#[repr(C)]
#[derive(Copy, Clone)]
struct DxgiAdapterDesc {
    description: [u16; 128],
    vendor_id: u32,
    device_id: u32,
    sub_sys_id: u32,
    revision: u32,
    dedicated_video_memory: usize,
    dedicated_system_memory: usize,
    shared_system_memory: usize,
    adapter_luid: DxgiLuid,
}

const _: () = assert!(std::mem::size_of::<DxgiAdapterDesc>() == 304);

#[link(name = "runtimeobject")]
unsafe extern "system" {
    fn RoInitialize(init_type: u32) -> i32;
    fn RoUninitialize();
    fn RoGetActivationFactory(activatable_class_id: isize, iid: *const Guid, factory: *mut *mut c_void) -> i32;
    fn WindowsCreateStringReference(
        source_string: *const u16,
        length: u32,
        hstring_header: *mut HStringHeader,
        string: *mut isize,
    ) -> i32;
}

pub(crate) struct WinRtApartment {
    report: WgcLifecycleReporter,
    // RoUninitialize must be called on the thread that called RoInitialize.
    _thread_bound: PhantomData<*mut ()>,
}

impl WinRtApartment {
    pub(crate) fn ensure_initialized(
        apartment: &mut Option<Self>,
        report: &WgcReporter,
        lifecycle: &WgcLifecycleReporter,
    ) -> Result<(), String> {
        if apartment.is_some() {
            return Ok(());
        }
        lifecycle("stage=winrt_initialize_begin");
        let started = Instant::now();
        let hr = unsafe { RoInitialize(RO_INIT_MULTITHREADED) };
        lifecycle(&format!("stage=winrt_initialize_end hresult=0x{:08X} elapsed_ms={}",
            hr as u32, started.elapsed().as_millis()));
        if hr < 0 {
            return Err(native_failure(report, "initialize_winrt", hr, "RoInitialize 失败"));
        }
        // S_FALSE also acquires an initialization reference.
        *apartment = Some(Self { report: Arc::clone(lifecycle), _thread_bound: PhantomData });
        Ok(())
    }
}

impl Drop for WinRtApartment {
    fn drop(&mut self) {
        (self.report)("stage=winrt_uninitialize_begin");
        let started = Instant::now();
        unsafe { RoUninitialize() };
        (self.report)(&format!("stage=winrt_uninitialize_end elapsed_ms={}", started.elapsed().as_millis()));
    }
}

#[link(name = "d3d11")]
unsafe extern "system" {
    fn D3D11CreateDevice(
        p_adapter: *mut c_void,
        driver_type: u32,
        software: isize,
        flags: u32,
        p_feature_levels: *const u32,
        feature_levels: u32,
        sdk_version: u32,
        pp_device: *mut *mut c_void,
        p_feature_level: *mut u32,
        pp_immediate_context: *mut *mut c_void,
    ) -> i32;
    fn CreateDirect3D11DeviceFromDXGIDevice(dxgi_device: *mut c_void, graphics_device: *mut *mut c_void) -> i32;
}

#[repr(C)]
#[derive(Copy, Clone, Default)]
struct Rect {
    left: i32,
    top: i32,
    right: i32,
    bottom: i32,
}

#[repr(C)]
#[derive(Copy, Clone, Default)]
struct MonitorInfo {
    cb_size: u32,
    rc_monitor: Rect,
    rc_work: Rect,
    dw_flags: u32,
}

#[link(name = "user32")]
unsafe extern "system" {
    fn MonitorFromPoint(pt: Point, dw_flags: u32) -> isize;
    fn GetMonitorInfoW(h_monitor: isize, lpmi: *mut MonitorInfo) -> i32;
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum MonitorProbeFailure {
    NoMonitor,
    QueryFailed(u32),
    InvalidSize,
}

pub(crate) struct MonitorObservation {
    pub(crate) monitor: Option<(isize, u32, u32)>,
    pub(crate) failure: Option<MonitorProbeFailure>,
}

/// Keep the handle when dimensions cannot be read, so a display replacement is still detected.
pub(crate) fn query_primary_monitor_info() -> MonitorObservation {
    let hmon = unsafe { MonitorFromPoint(Point { x: 0, y: 0 }, MONITOR_DEFAULTTOPRIMARY) };
    if hmon == 0 {
        return MonitorObservation { monitor: None, failure: Some(MonitorProbeFailure::NoMonitor) };
    }
    let mut info = MonitorInfo {
        cb_size: std::mem::size_of::<MonitorInfo>() as u32,
        ..Default::default()
    };
    unsafe {
        SetLastError(0);
        if GetMonitorInfoW(hmon, &mut info) == 0 {
            return MonitorObservation {
                monitor: Some((hmon, 0, 0)),
                failure: Some(MonitorProbeFailure::QueryFailed(GetLastError())),
            };
        }
    }
    let w = info.rc_monitor.right.saturating_sub(info.rc_monitor.left).max(0) as u32;
    let h = info.rc_monitor.bottom.saturating_sub(info.rc_monitor.top).max(0) as u32;
    MonitorObservation { monitor: Some((hmon, w, h)), failure: (w == 0 || h == 0).then_some(MonitorProbeFailure::InvalidSize) }
}

unsafe fn com_vtbl(obj: *mut c_void) -> *const usize {
    *(obj as *const *const usize)
}

unsafe fn com_release(obj: *mut c_void) {
    if !obj.is_null() {
        let f: unsafe extern "system" fn(*mut c_void) -> u32 = std::mem::transmute(*com_vtbl(obj).add(2));
        let _ = f(obj);
    }
}

unsafe fn com_qi(obj: *mut c_void, iid: &Guid) -> Result<*mut c_void, i32> {
    let f: unsafe extern "system" fn(*mut c_void, *const Guid, *mut *mut c_void) -> i32 =
        std::mem::transmute(*com_vtbl(obj).add(0));
    let mut out: *mut c_void = std::ptr::null_mut();
    let hr = f(obj, iid, &mut out);
    if hr >= 0 && !out.is_null() {
        Ok(out)
    } else {
        Err(hr)
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum WgcNativeCode {
    HResult(i32),
    Win32(u32),
}

pub(crate) type WgcReporter = Arc<dyn Fn(&'static str, WgcNativeCode) + Send + Sync>;
pub(crate) type WgcLifecycleReporter = Arc<dyn Fn(&str) + Send + Sync>;

fn native_failure(report: &WgcReporter, stage: &'static str, code: i32, cause: &str) -> String {
    report(stage, WgcNativeCode::HResult(code));
    format!("{cause}：0x{:08X}", code as u32)
}

unsafe fn com_close_and_release(obj: *mut c_void) -> Result<(), WgcNativeCode> {
    if obj.is_null() {
        return Ok(());
    }
    let hr = match com_qi(obj, &IID_ICLOSABLE) {
        Ok(closable) => {
            let close_fn: unsafe extern "system" fn(*mut c_void) -> i32 =
                std::mem::transmute(*com_vtbl(closable).add(6));
            let hr = close_fn(closable);
            com_release(closable);
            hr
        }
        Err(hr) => {
            com_release(obj);
            return Err(WgcNativeCode::HResult(hr));
        }
    };
    com_release(obj);
    if hr < 0 { Err(WgcNativeCode::HResult(hr)) } else { Ok(()) }
}

unsafe fn close_capture_object(obj: *mut c_void, stage: &'static str, report: &WgcReporter) {
    if let Err(error) = com_close_and_release(obj) { report(stage, error); }
}

unsafe fn remove_frame_handler(pool: *mut c_void, token: i64, report: &WgcReporter) {
    let remove: unsafe extern "system" fn(*mut c_void, i64) -> i32 =
        std::mem::transmute(*com_vtbl(pool).add(9));
    let hr = remove(pool, token);
    if hr < 0 { report("remove_frame_arrived", WgcNativeCode::HResult(hr)); }
}

unsafe fn set_session_option(session: *mut c_void, iid: &Guid, value: u8,
    query_stage: &'static str, set_stage: &'static str, report: &WgcReporter) {
    match com_qi(session, iid) {
        Ok(option) => {
            let put: unsafe extern "system" fn(*mut c_void, u8) -> i32 =
                std::mem::transmute(*com_vtbl(option).add(7));
            let hr = put(option, value);
            com_release(option);
            if hr < 0 { report(set_stage, WgcNativeCode::HResult(hr)); }
        }
        Err(hr) => report(query_stage, WgcNativeCode::HResult(hr)),
    }
}

fn get_activation_factory(class_name: &str, iid: &Guid, report: &WgcReporter) -> Result<*mut c_void, String> {
    let wide: Vec<u16> = class_name.encode_utf16().chain(std::iter::once(0)).collect();
    let mut header = HStringHeader { reserved: [0; 3] };
    let mut hstr: isize = 0;
    let hr_str = unsafe {
        WindowsCreateStringReference(wide.as_ptr(), (wide.len() - 1) as u32, &mut header, &mut hstr)
    };
    if hr_str < 0 {
        return Err(native_failure(report, "create_activation_class_name", hr_str,
            &format!("WindowsCreateStringReference({class_name}) 失败")));
    }
    let mut factory: *mut c_void = std::ptr::null_mut();
    let hr = unsafe { RoGetActivationFactory(hstr, iid, &mut factory) };
    if hr < 0 || factory.is_null() {
        return Err(native_failure(report, "get_activation_factory", hr,
            &format!("RoGetActivationFactory({class_name}) 失败")));
    }
    Ok(factory)
}

// ---- 最小零依赖 FrameArrived 事件处理器（ITypedEventHandler + IAgileObject）----

#[repr(C)]
struct FrameArrivedVtbl {
    query_interface: unsafe extern "system" fn(*mut FrameArrivedHandler, *const Guid, *mut *mut c_void) -> i32,
    add_ref: unsafe extern "system" fn(*mut FrameArrivedHandler) -> u32,
    release: unsafe extern "system" fn(*mut FrameArrivedHandler) -> u32,
    invoke: unsafe extern "system" fn(*mut FrameArrivedHandler, *mut c_void, *mut c_void) -> i32,
}

#[repr(C)]
struct FrameArrivedHandler {
    vtbl: *const FrameArrivedVtbl,
    ref_count: AtomicU32,
    active: AtomicBool,
    callbacks: AtomicU32,
    wake: Arc<(Mutex<u64>, Condvar)>,
}

static FRAME_ARRIVED_VTBL: FrameArrivedVtbl = FrameArrivedVtbl {
    query_interface: handler_qi,
    add_ref: handler_add_ref,
    release: handler_release,
    invoke: handler_invoke,
};

unsafe extern "system" fn handler_qi(
    this: *mut FrameArrivedHandler,
    riid: *const Guid,
    ppv: *mut *mut c_void,
) -> i32 {
    if ppv.is_null() || riid.is_null() {
        return E_NOINTERFACE;
    }
    let iid = *riid;
    if iid == IID_IUNKNOWN || iid == IID_IAGILE_OBJECT || iid == IID_FRAME_ARRIVED_HANDLER {
        handler_add_ref(this);
        *ppv = this as *mut c_void;
        S_OK
    } else {
        *ppv = std::ptr::null_mut();
        E_NOINTERFACE
    }
}

unsafe extern "system" fn handler_add_ref(this: *mut FrameArrivedHandler) -> u32 {
    (*this).ref_count.fetch_add(1, Ordering::Relaxed) + 1
}

unsafe extern "system" fn handler_release(this: *mut FrameArrivedHandler) -> u32 {
    let prev = (*this).ref_count.fetch_sub(1, Ordering::Release);
    if prev == 1 {
        std::sync::atomic::fence(Ordering::Acquire);
        drop(Box::from_raw(this));
        0
    } else {
        prev - 1
    }
}

unsafe extern "system" fn handler_invoke(
    this: *mut FrameArrivedHandler,
    _sender: *mut c_void,
    _args: *mut c_void,
) -> i32 {
    let handler = &*this;
    if let Ok(mut generation) = handler.wake.0.lock() {
        if handler.active.load(Ordering::Relaxed) {
            *generation = generation.wrapping_add(1);
            handler.callbacks.fetch_add(1, Ordering::Relaxed);
            handler.wake.1.notify_all();
        }
    }
    S_OK
}

impl FrameArrivedHandler {
    fn new(wake: Arc<(Mutex<u64>, Condvar)>) -> *mut Self {
        Box::into_raw(Box::new(Self {
            vtbl: &FRAME_ARRIVED_VTBL,
            ref_count: AtomicU32::new(1),
            active: AtomicBool::new(true),
            callbacks: AtomicU32::new(0),
            wake,
        }))
    }

    fn stop_notifying(&self) {
        // Serialize with Invoke, including callbacks already waiting to notify.
        let _generation = self.wake.0.lock();
        self.active.store(false, Ordering::Relaxed);
    }
}

pub enum WgcCaptureStatus {
    FramePublished(u64),
    NoNewFrame,
    SharedWriteTimedOut,
    DeviceLost(u32),
}

#[derive(Default)]
pub(crate) struct FramePoolResults {
    pub content_size: Option<i32>,
    pub recreate: Option<i32>,
    pub frame_closed: bool,
    pub dequeued: u32,
    pub discarded: u32,
    pub empty: bool,
    pub busy: bool,
    pub gpu_us: Option<u64>,
    pub frame_close_errors: Vec<i32>,
}

impl FramePoolResults {
    unsafe fn close_frame(&mut self, frame: *mut c_void) {
        if frame.is_null() { return; }
        self.frame_closed = true;
        if let Err(WgcNativeCode::HResult(hr)) = com_close_and_release(frame) {
            self.frame_close_errors.push(hr);
        }
    }
}

/// WGC（Windows.Graphics.Capture）GPU 桌面采集器，支持 RDP 会话内运行。
#[link(name = "kernel32")]
unsafe extern "system" {
    fn OpenEventW(access: u32, inherit: i32, name: *const u16) -> isize;
    fn WaitForSingleObject(handle: isize, timeout: u32) -> u32;
    fn SetEvent(handle: isize) -> i32;
    fn CloseHandle(handle: isize) -> i32;
    fn GetLastError() -> u32;
    fn SetLastError(code: u32);
}

#[derive(Default)]
struct PresentationSlot {
    texture: *mut c_void,
    writable: isize,
    ready: isize,
}

struct PresentationSlots {
    slots: [PresentationSlot; 2],
    completion: *mut c_void,
    next: usize,
    report: WgcReporter,
}

impl Drop for PresentationSlots {
    fn drop(&mut self) {
        unsafe {
            com_release(self.completion);
            for slot in &self.slots {
                com_release(slot.texture);
                for (handle, stage) in [(slot.writable, "close_writable_event"), (slot.ready, "close_ready_event")] {
                    if handle != 0 && CloseHandle(handle) == 0 {
                        (self.report)(stage, WgcNativeCode::Win32(GetLastError()));
                    }
                }
            }
        }
    }
}

impl PresentationSlots {
    fn publish(&mut self, context: *mut c_void, frame: *mut c_void, cache: *mut c_void,
        stats: &mut FramePoolResults) -> Result<WgcCaptureStatus, String> {
        let mut selected = None;
        for offset in 0..self.slots.len() {
            let index = (self.next + offset) % self.slots.len();
            let result = unsafe { WaitForSingleObject(self.slots[index].writable, 0) };
            match result {
                0 => { selected = Some(index); break; }
                258 => {}
                WAIT_FAILED => {
                    let code = unsafe { GetLastError() };
                    (self.report)("wait_writable_event", WgcNativeCode::Win32(code));
                    return Err(format!("WaitForSingleObject(writable): {code}"));
                }
                _ => return Err(format!("WaitForSingleObject(writable): unexpected wait result {result}")),
            }
        }
        let Some(index) = selected else {
            stats.busy = true;
            return Ok(WgcCaptureStatus::NoNewFrame);
        };
        let slot = &self.slots[index];
        self.next = (index + 1) % self.slots.len();
        unsafe {
            let copy: unsafe extern "system" fn(*mut c_void, *mut c_void, *mut c_void) =
                std::mem::transmute(*com_vtbl(context).add(47));
            let end: unsafe extern "system" fn(*mut c_void, *mut c_void) =
                std::mem::transmute(*com_vtbl(context).add(28));
            let get_data: unsafe extern "system" fn(*mut c_void, *mut c_void, *mut c_void, u32, u32) -> i32 =
                std::mem::transmute(*com_vtbl(context).add(29));
            let flush: unsafe extern "system" fn(*mut c_void) =
                std::mem::transmute(*com_vtbl(context).add(111));
            let submitted = std::time::Instant::now();
            copy(context, slot.texture, frame);
            if !cache.is_null() { copy(context, cache, frame); }
            end(context, self.completion);
            flush(context);
            let completion = wait_for_shared_write(std::time::Duration::from_millis(150), || {
                get_data(context, self.completion, std::ptr::null_mut(), 0, 1)
            });
            stats.gpu_us = Some(submitted.elapsed().as_micros() as u64);
            let completion = completion?;
            if !matches!(&completion, WgcCaptureStatus::FramePublished(_)) { return Ok(completion); }
            if SetEvent(slot.ready) == 0 {
                let code = GetLastError();
                (self.report)("signal_ready_event", WgcNativeCode::Win32(code));
                return Err(format!("SetEvent(ready): {code}"));
            }
        }
        Ok(WgcCaptureStatus::FramePublished(1))
    }
}

fn wait_for_shared_write(timeout: std::time::Duration, mut get_data: impl FnMut() -> i32) -> Result<WgcCaptureStatus, String> {
    let deadline = std::time::Instant::now() + timeout;
    loop {
        let hr = get_data();
        if hr == S_OK { return Ok(WgcCaptureStatus::FramePublished(1)); }
        if hr < 0 {
            if matches!(hr as u32, 0x887A0005..=0x887A0007) {
                return Ok(WgcCaptureStatus::DeviceLost(hr as u32));
            }
            return Err(format!("D3D11 GetData: 0x{:08X}", hr as u32));
        }
        if std::time::Instant::now() >= deadline {
            // The copy may still be in flight. Keep this slot quarantined until rebind.
            return Ok(WgcCaptureStatus::SharedWriteTimedOut);
        }
        std::thread::sleep(std::time::Duration::from_millis(1));
    }
}

pub struct WgcCapturer {
    hmon: isize,
    device: *mut c_void,
    context: *mut c_void,
    winrt_device: *mut c_void,
    item: *mut c_void,
    frame_pool: *mut c_void,
    session: *mut c_void,
    handler: *mut FrameArrivedHandler,
    event_token: Option<i64>,
    pool_size: SizeInt32,
    adapter_name: String,
    adapter_luid: i64,
    presentation_slots: Option<PresentationSlots>,
    destination: export::Destination,
    shared_tex: *mut c_void,
    shared_mutex: *mut c_void,
    shared_w: u32,
    shared_h: u32,
    shared_format: u32,
    shared_has_frame: bool,
    last_gpu_tex: *mut c_void,
    last_gpu_w: u32,
    last_gpu_h: u32,
    last_gpu_format: u32,
    has_last_gpu_frame: bool,
    report: WgcReporter,
    lifecycle: Option<WgcLifecycleReporter>,
}

unsafe fn query_adapter_info(dxgi_dev: *mut c_void, report: &WgcReporter) -> (String, i64) {
    let mut adapter: *mut c_void = std::ptr::null_mut();
    let get_adapter: unsafe extern "system" fn(*mut c_void, *mut *mut c_void) -> i32 =
        std::mem::transmute(*com_vtbl(dxgi_dev).add(7));
    let hr = get_adapter(dxgi_dev, &mut adapter);
    if hr < 0 || adapter.is_null() {
        report("get_adapter", WgcNativeCode::HResult(hr));
        com_release(adapter);
        return (String::new(), 0);
    }
    let mut desc: DxgiAdapterDesc = std::mem::zeroed();
    let get_desc: unsafe extern "system" fn(*mut c_void, *mut DxgiAdapterDesc) -> i32 =
        std::mem::transmute(*com_vtbl(adapter).add(8));
    let hr = get_desc(adapter, &mut desc);
    com_release(adapter);
    if hr < 0 {
        report("get_adapter_desc", WgcNativeCode::HResult(hr));
        return (String::new(), 0);
    }
    let nul = desc.description.iter().position(|&c| c == 0).unwrap_or(desc.description.len());
    let name = String::from_utf16_lossy(&desc.description[..nul]).trim().to_string();
    let luid = ((desc.adapter_luid.high_part as i64) << 32) | (desc.adapter_luid.low_part as u32 as i64);
    (name, luid)
}

fn open_presentation_event(name: &str, access: u32, stage: &'static str, report: &WgcReporter) -> Result<isize, String> {
    let wide: Vec<u16> = name.encode_utf16().chain(std::iter::once(0)).collect();
    let handle = unsafe { OpenEventW(access, 0, wide.as_ptr()) };
    if handle == 0 {
        let code = unsafe { GetLastError() };
        report(stage, WgcNativeCode::Win32(code));
        return Err(format!("OpenEventW({name}): {code}"));
    }
    Ok(handle)
}

unsafe fn texture_desc(texture: *mut c_void) -> D3d11Texture2dDesc {
    let mut desc = D3d11Texture2dDesc::default();
    let get_desc: unsafe extern "system" fn(*mut c_void, *mut D3d11Texture2dDesc) =
        std::mem::transmute(*com_vtbl(texture).add(10));
    get_desc(texture, &mut desc);
    desc
}

pub fn presentation_adapter_luid(target: &str) -> Option<i64> {
    let (luid, _) = target.strip_prefix("present:")?.split_once(':')?;
    luid.parse().ok()
}

#[link(name = "dxgi")]
unsafe extern "system" {
    fn CreateDXGIFactory1(iid: *const Guid, result: *mut *mut c_void) -> i32;
}

fn open_adapter(luid: i64) -> Result<*mut c_void, String> {
    const FACTORY4: Guid = Guid {
        d1: 0x1bc6ea02, d2: 0xef36, d3: 0x464f,
        d4: [0xbf, 0x0c, 0x21, 0xca, 0x39, 0xe5, 0x16, 0x8a],
    };
    const ADAPTER: Guid = Guid {
        d1: 0x29038f61, d2: 0x3839, d3: 0x4626, // IDXGIAdapter1
        d4: [0x91, 0xfd, 0x08, 0x68, 0x79, 0x01, 0x1a, 0x05],
    };
    let mut factory = std::ptr::null_mut();
    let mut adapter = std::ptr::null_mut();
    unsafe {
        let hr = CreateDXGIFactory1(&FACTORY4, &mut factory);
        if hr < 0 {
            return Err(format!("CreateDXGIFactory1: 0x{:08X}", hr as u32));
        }
        let by_luid: unsafe extern "system" fn(*mut c_void, DxgiLuid, *const Guid, *mut *mut c_void) -> i32 =
            std::mem::transmute(*com_vtbl(factory).add(26));
        let id = DxgiLuid { low_part: luid as u32, high_part: (luid >> 32) as i32 };
        let hr = by_luid(factory, id, &ADAPTER, &mut adapter);
        com_release(factory);
        if hr < 0 || adapter.is_null() {
            return Err(format!("EnumAdapterByLuid({luid:016X}): 0x{:08X}", hr as u32));
        }
    }
    #[repr(C)]
    struct Desc1 { base: DxgiAdapterDesc, flags: u32 }
    unsafe {
        let mut desc: Desc1 = std::mem::zeroed();
        let get_desc: unsafe extern "system" fn(*mut c_void, *mut Desc1) -> i32 =
            std::mem::transmute(*com_vtbl(adapter).add(10)); // IDXGIAdapter1::GetDesc1
        let hr = get_desc(adapter, &mut desc);
        let id = desc.base.adapter_luid;
        if hr < 0 || desc.flags & 2 != 0 || luid == 0 ||
            ((id.high_part as i64) << 32 | id.low_part as i64) != luid {
            com_release(adapter);
            return Err("无法核验指定硬件显卡".into());
        }
    }
    Ok(adapter)
}

pub(crate) fn verify_hardware_adapter(luid: i64) -> Result<(), String> {
    let adapter = open_adapter(luid)?;
    unsafe { com_release(adapter) };
    Ok(())
}

// A probe creates only a hardware device, never a WGC session or preview.
pub(crate) fn desktop_snapshot_luid(report: &WgcReporter) -> Result<i64, String> {
    let mut device = std::ptr::null_mut();
    let mut level = 0;
    let hr = unsafe { D3D11CreateDevice(std::ptr::null_mut(), D3D_DRIVER_TYPE_HARDWARE,
        0, D3D11_CREATE_DEVICE_BGRA_SUPPORT, std::ptr::null(), 0, D3D11_SDK_VERSION,
        &mut device, &mut level, std::ptr::null_mut()) };
    if hr < 0 || device.is_null() {
        unsafe { com_release(device) };
        return Err(native_failure(report, "snapshot_adapter_device", hr, "无法选择硬件采集适配器"));
    }
    let dxgi = unsafe { com_qi(device, &IID_IDXGIDEVICE) };
    unsafe { com_release(device) };
    let dxgi = dxgi.map_err(|hr| native_failure(report, "snapshot_adapter_query", hr, "无法核对硬件采集适配器"))?;
    let (_, luid) = unsafe { query_adapter_info(dxgi, report) };
    unsafe { com_release(dxgi) };
    if luid == 0 { return Err("硬件采集适配器无效".into()); }
    Ok(luid)
}

impl WgcCapturer {
    pub(crate) fn new(wake: Arc<(Mutex<u64>, Condvar)>, preferred_luid: Option<i64>,
        report: WgcReporter, lifecycle: WgcLifecycleReporter) -> Result<Self, String> {
        let hmon = unsafe { MonitorFromPoint(Point { x: 0, y: 0 }, MONITOR_DEFAULTTOPRIMARY) };
        if hmon == 0 {
            return Err("MonitorFromPoint 未找到主显示器".to_string());
        }
        Self::create_target(wake, preferred_luid, hmon, None, false, false, report, Some(lifecycle))
    }

    fn create_target(wake: Arc<(Mutex<u64>, Condvar)>, preferred_luid: Option<i64>, target: isize,
        window_size: Option<SizeInt32>, legacy_software: bool, exclude_cursor: bool, report: WgcReporter,
        lifecycle: Option<WgcLifecycleReporter>) -> Result<Self, String> {
        let mut capture = Self::uninitialized(report, lifecycle);
        if let Err(error) = capture.initialize_target(wake, preferred_luid, target, window_size, legacy_software, exclude_cursor) {
            capture.close("initialize_failed");
            return Err(error);
        }
        Ok(capture)
    }

    fn uninitialized(report: WgcReporter, lifecycle: Option<WgcLifecycleReporter>) -> Self {
        Self {
            hmon: 0,
            device: std::ptr::null_mut(),
            context: std::ptr::null_mut(),
            winrt_device: std::ptr::null_mut(),
            item: std::ptr::null_mut(),
            frame_pool: std::ptr::null_mut(),
            session: std::ptr::null_mut(),
            handler: std::ptr::null_mut(),
            event_token: None,
            pool_size: SizeInt32::default(),
            adapter_name: String::new(),
            adapter_luid: 0,
            presentation_slots: None,
            destination: export::Destination::default(),
            shared_tex: std::ptr::null_mut(),
            shared_mutex: std::ptr::null_mut(),
            shared_w: 0,
            shared_h: 0,
            shared_format: 0,
            shared_has_frame: false,
            last_gpu_tex: std::ptr::null_mut(),
            last_gpu_w: 0,
            last_gpu_h: 0,
            last_gpu_format: 0,
            has_last_gpu_frame: false,
            report,
            lifecycle,
        }
    }

    fn initialize_target(&mut self, wake: Arc<(Mutex<u64>, Condvar)>, preferred_luid: Option<i64>,
        target: isize, window_size: Option<SizeInt32>, legacy_software: bool, exclude_cursor: bool) -> Result<(), String> {
        let report = &self.report;
        // Only legacy, unpinned window capture may use software rendering.
        let mut fl: u32 = 0;
        let adapter = match preferred_luid {
            Some(luid) => open_adapter(luid)?,
            None => std::ptr::null_mut(),
        };
        let mut hr_d3d = unsafe {
            D3D11CreateDevice(
                adapter,
                if adapter.is_null() { D3D_DRIVER_TYPE_HARDWARE } else { 0 },
                0,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                std::ptr::null(),
                0,
                D3D11_SDK_VERSION,
                &mut self.device,
                &mut fl,
                &mut self.context,
            )
        };
        unsafe { com_release(adapter) };
        if legacy_software && window_size.is_some() && preferred_luid.is_none()
            && (hr_d3d < 0 || self.device.is_null() || self.context.is_null()) {
            report("hardware_device_fallback", WgcNativeCode::HResult(hr_d3d));
            unsafe {
                com_release(std::mem::replace(&mut self.context, std::ptr::null_mut()));
                com_release(std::mem::replace(&mut self.device, std::ptr::null_mut()));
            }
            hr_d3d = unsafe {
                D3D11CreateDevice(
                    std::ptr::null_mut(),
                    D3D_DRIVER_TYPE_WARP,
                    0,
                    D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    std::ptr::null(),
                    0,
                    D3D11_SDK_VERSION,
                    &mut self.device,
                    &mut fl,
                    &mut self.context,
                )
            };
        }
        if hr_d3d < 0 || self.device.is_null() || self.context.is_null() {
            return Err(native_failure(report, "create_capture_device", hr_d3d, "WGC D3D11CreateDevice 失败"));
        }

        let dxgi_dev = unsafe { com_qi(self.device, &IID_IDXGIDEVICE) }
            .map_err(|hr| native_failure(report, "query_capture_dxgi_device", hr, "WGC QI IDXGIDevice 失败"))?;

        (self.adapter_name, self.adapter_luid) = unsafe { query_adapter_info(dxgi_dev, report) };
        let mut inspectable_dev: *mut c_void = std::ptr::null_mut();
        let hr_wrap = unsafe { CreateDirect3D11DeviceFromDXGIDevice(dxgi_dev, &mut inspectable_dev) };
        unsafe { com_release(dxgi_dev) };
        if hr_wrap < 0 || inspectable_dev.is_null() {
            unsafe { com_release(inspectable_dev) };
            return Err(native_failure(report, "wrap_capture_device", hr_wrap, "CreateDirect3D11DeviceFromDXGIDevice 失败"));
        }

        let winrt_device = unsafe {
            let result = com_qi(inspectable_dev, &IID_IDIRECT3D_DEVICE);
            com_release(inspectable_dev);
            result
        };
        self.winrt_device = winrt_device
            .map_err(|hr| native_failure(report, "query_capture_winrt_device", hr, "WGC QI IDirect3DDevice 失败"))?;

        // 同一帧池实现可绑定显示器或 HWND，两条路径不互相回退。
        let item_factory = get_activation_factory(
            "Windows.Graphics.Capture.GraphicsCaptureItem",
            &IID_IGRAPHICS_CAPTURE_ITEM_INTEROP,
            report,
        )?;

        let hr_item = unsafe {
            let slot = if window_size.is_some() { 3 } else { 4 }; // CreateForWindow / CreateForMonitor
            let create: unsafe extern "system" fn(*mut c_void, isize, *const Guid, *mut *mut c_void) -> i32 =
                std::mem::transmute(*com_vtbl(item_factory).add(slot));
            create(item_factory, target, &IID_IGRAPHICS_CAPTURE_ITEM, &mut self.item)
        };
        unsafe { com_release(item_factory) };
        if hr_item < 0 || self.item.is_null() {
            return Err(native_failure(report, "create_capture_item", hr_item, "创建 WGC 采集对象失败"));
        }

        let mut size = SizeInt32::default();
        let hr_sz = unsafe {
            let get_size: unsafe extern "system" fn(*mut c_void, *mut SizeInt32) -> i32 =
                std::mem::transmute(*com_vtbl(self.item).add(7));
            get_size(self.item, &mut size)
        };
        if hr_sz < 0 || size.width <= 0 || size.height <= 0 || window_size.is_some_and(|expected| expected != size) {
            report("get_capture_item_size", WgcNativeCode::HResult(hr_sz));
            return Err(format!(
                "IGraphicsCaptureItem::get_Size 失败：0x{:08X} ({}x{})",
                hr_sz as u32, size.width, size.height
            ));
        }

        self.start_pool(wake, size, window_size.is_some(), target, exclude_cursor)
    }

    // A quiet supervised source uses a fresh pool/session on the same COM thread.
    // Retain each interface independently; the original session and its slots stay alive.
    fn sample_instance(&self, wake: Arc<(Mutex<u64>, Condvar)>, exclude_cursor: bool) -> Result<Self, String> {
        if self.adapter_luid == 0 || self.device.is_null() || self.context.is_null() || self.winrt_device.is_null()
            || self.item.is_null() || self.session.is_null() { return Err("SKY_SOURCE".into()); }
        unsafe fn retain(p: *mut c_void) -> *mut c_void {
            let add: unsafe extern "system" fn(*mut c_void) -> u32 = std::mem::transmute(*com_vtbl(p).add(1));
            add(p);
            p
        }
        let mut other = Self::uninitialized(self.report.clone(), None);
        unsafe {
            other.device = retain(self.device);
            other.context = retain(self.context);
            other.winrt_device = retain(self.winrt_device);
            other.item = retain(self.item);
        }
        other.adapter_luid = self.adapter_luid;
        other.adapter_name = self.adapter_name.clone();
        other.start_pool(wake, self.pool_size, self.hmon == 0, self.hmon, exclude_cursor)?;
        Ok(other)
    }

    fn start_pool(&mut self, wake: Arc<(Mutex<u64>, Condvar)>, size: SizeInt32,
        window: bool, target: isize, exclude_cursor: bool) -> Result<(), String> {
        let report = &self.report;
        // 2. 创建 FreeThreaded 帧池（无需 DispatcherQueue 消息循环）
        let pool_statics = get_activation_factory(
            "Windows.Graphics.Capture.Direct3D11CaptureFramePool",
            &IID_IDIRECT3D11_CAPTURE_FRAME_POOL_STATICS2,
            report,
        )?;

        let hr_pool = unsafe {
            let create_ft: unsafe extern "system" fn(
                *mut c_void,
                *mut c_void,
                i32,
                i32,
                SizeInt32,
                *mut *mut c_void,
            ) -> i32 = std::mem::transmute(*com_vtbl(pool_statics).add(6));
            create_ft(
                pool_statics,
                self.winrt_device,
                DIRECTX_PIXEL_FORMAT_B8G8R8A8_UNORM,
                2,
                size,
                &mut self.frame_pool,
            )
        };
        unsafe { com_release(pool_statics) };
        if hr_pool < 0 || self.frame_pool.is_null() {
            return Err(native_failure(report, "create_frame_pool", hr_pool, "CreateFreeThreaded 失败"));
        }

        // 3. 注册 FrameArrived 回调唤醒工作线程
        self.handler = FrameArrivedHandler::new(wake);
        let mut event_token: i64 = 0;
        let hr_add = unsafe {
            let add_fa: unsafe extern "system" fn(*mut c_void, *mut c_void, *mut i64) -> i32 =
                std::mem::transmute(*com_vtbl(self.frame_pool).add(8));
            add_fa(self.frame_pool, self.handler.cast(), &mut event_token)
        };
        if hr_add < 0 {
            return Err(native_failure(report, "add_frame_arrived", hr_add, "add_FrameArrived 失败"));
        }
        self.event_token = Some(event_token);

        // 4. 启动 CaptureSession；保留窗口捕获指示，仅显示器路径尝试关闭边框。
        let hr_sess = unsafe {
            let create_sess: unsafe extern "system" fn(*mut c_void, *mut c_void, *mut *mut c_void) -> i32 =
                std::mem::transmute(*com_vtbl(self.frame_pool).add(10));
            create_sess(self.frame_pool, self.item, &mut self.session)
        };
        if hr_sess < 0 || self.session.is_null() {
            return Err(native_failure(report, "create_capture_session", hr_sess, "CreateCaptureSession 失败"));
        }

        unsafe {
            if !window {
                set_session_option(self.session, &IID_IGRAPHICS_CAPTURE_SESSION3, 0, "query_border_option", "set_border_option", report);
            }
            set_session_option(self.session, &IID_IGRAPHICS_CAPTURE_SESSION2, u8::from(!window && !exclude_cursor),
                "query_cursor_option", "set_cursor_option", report);
        }

        let hr_start = unsafe {
            let start_fn: unsafe extern "system" fn(*mut c_void) -> i32 =
                std::mem::transmute(*com_vtbl(self.session).add(6));
            start_fn(self.session)
        };
        if hr_start < 0 {
            return Err(native_failure(report, "start_capture_session", hr_start, "StartCapture 失败"));
        }

        self.hmon = if !window { target } else { 0 };
        self.pool_size = size;
        Ok(())
    }

    pub fn bound_monitor(&self) -> isize {
        self.hmon
    }

    pub fn adapter_name(&self) -> &str {
        &self.adapter_name
    }

    pub fn adapter_luid(&self) -> i64 {
        self.adapter_luid
    }

    pub fn is_gpu_shared_attached(&self) -> bool {
        self.presentation_slots.is_some() || (!self.shared_tex.is_null() && !self.shared_mutex.is_null())
    }

    pub fn detach_shared_texture(&mut self) {
        self.destination = export::Destination::default();
        self.presentation_slots = None;
        unsafe {
            com_release(self.shared_mutex);
            com_release(self.shared_tex);
        }
        self.shared_mutex = std::ptr::null_mut();
        self.shared_tex = std::ptr::null_mut();
        self.shared_w = 0;
        self.shared_h = 0;
        self.shared_format = 0;
        self.shared_has_frame = false;
    }

    /// 尝试打开主控创建的跨会话命名 NT 共享纹理（Global\YomoriGpu_*），用于 GPU 零 CPU 拷贝直传。
    pub fn attach_shared_texture(&mut self, global_name: &str) -> Result<String, String> {
        self.detach_shared_texture();
        if let Some(name) = global_name.strip_prefix("present:") {
            let (_, name) = name.split_once(':').ok_or("缺少直呈纹理名")?;
            return self.attach_presentation_slots(name);
        }
        let trimmed = global_name.trim();
        if trimmed.is_empty() {
            return Err("共享纹理名为空".to_string());
        }
        let tex = self.open_shared_texture(trimmed)?;
        let mutex = match unsafe { com_qi(tex, &IID_IDXGIKEYEDMUTEX) } {
            Ok(m) => m,
            Err(hr) => {
                unsafe { com_release(tex) };
                return Err(format!("QI IDXGIKeyedMutex 失败：0x{:08X}", hr as u32));
            }
        };
        let desc = unsafe { texture_desc(tex) };
        self.shared_tex = tex;
        self.shared_mutex = mutex;
        self.shared_w = desc.width;
        self.shared_h = desc.height;
        self.shared_format = desc.format;
        self.shared_has_frame = false;
        Ok(format!(
            "已挂载跨会话显存纹理 {trimmed} ({}x{}，adapter={}，luid=0x{:016X})",
            desc.width, desc.height, self.adapter_name, self.adapter_luid as u64
        ))
    }

    fn attach_presentation_slots(&mut self, name: &str) -> Result<String, String> {
        let mut buffers = PresentationSlots {
            slots: Default::default(),
            completion: std::ptr::null_mut(),
            next: 0,
            report: Arc::clone(&self.report),
        };
        unsafe {
            let create: unsafe extern "system" fn(*mut c_void, *const u32, *mut *mut c_void) -> i32 =
                std::mem::transmute(*com_vtbl(self.device).add(24));
            // D3D11_QUERY_EVENT with no miscellaneous flags.
            let hr = create(self.device, [0, 0].as_ptr(), &mut buffers.completion);
            if hr < 0 { return Err(format!("D3D11 CreateQuery: 0x{:08X}", hr as u32)); }
        }
        for (i, slot) in buffers.slots.iter_mut().enumerate() {
            slot.texture = self.open_shared_texture(&format!("{name}_{i}"))?;
            slot.writable = open_presentation_event(&format!("{name}_write{i}"), 0x0010_0000, "open_writable_event", &self.report)?;
            slot.ready = open_presentation_event(&format!("{name}_ready{i}"), 0x0002, "open_ready_event", &self.report)?;
        }
        let desc = unsafe { texture_desc(buffers.slots[0].texture) };
        let other = unsafe { texture_desc(buffers.slots[1].texture) };
        if (desc.width, desc.height, desc.format) != (other.width, other.height, other.format) {
            return Err("直呈共享纹理规格不一致".to_string());
        }
        self.shared_w = desc.width;
        self.shared_h = desc.height;
        self.shared_format = desc.format;
        self.presentation_slots = Some(buffers);
        Ok(format!("已挂载直呈双缓冲 {name} ({}x{})", desc.width, desc.height))
    }

    fn open_shared_texture(&self, trimmed: &str) -> Result<*mut c_void, String> {
        let dev1 = unsafe { com_qi(self.device, &IID_ID3D11DEVICE1) }
            .map_err(|hr| self.native_error("shared_query_device1", hr, "QI ID3D11Device1 失败"))?;
        let wide: Vec<u16> = trimmed.encode_utf16().chain(std::iter::once(0)).collect();
        let mut tex: *mut c_void = std::ptr::null_mut();
        let hr_open = unsafe {
            let open_by_name: unsafe extern "system" fn(
                *mut c_void,
                *const u16,
                u32,
                *const Guid,
                *mut *mut c_void,
            ) -> i32 = std::mem::transmute(*com_vtbl(dev1).add(49));
            open_by_name(
                dev1,
                wide.as_ptr(),
                DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE,
                &IID_ID3D11TEXTURE2D,
                &mut tex,
            )
        };
        unsafe { com_release(dev1) };
        if hr_open < 0 || tex.is_null() {
            (self.report)("shared_open_texture", WgcNativeCode::HResult(hr_open));
            return Err(format!(
                "OpenSharedResourceByName({trimmed}) 失败：0x{:08X} (adapter={} luid=0x{:016X})",
                hr_open as u32, self.adapter_name, self.adapter_luid as u64
            ));
        }

        Ok(tex)
    }

    fn native_error(&self, stage: &'static str, code: i32, cause: &str) -> String {
        native_failure(&self.report, stage, code, cause)
    }

    fn ensure_last_gpu_tex(&mut self, src_desc: &D3d11Texture2dDesc) -> bool {
        if !self.last_gpu_tex.is_null()
            && self.last_gpu_w == src_desc.width
            && self.last_gpu_h == src_desc.height
            && self.last_gpu_format == src_desc.format
        {
            return true;
        }
        unsafe { com_release(self.last_gpu_tex) };
        self.last_gpu_tex = std::ptr::null_mut();
        self.has_last_gpu_frame = false;

        let desc = D3d11Texture2dDesc {
            width: src_desc.width,
            height: src_desc.height,
            mip_levels: 1,
            array_size: 1,
            format: src_desc.format,
            sample_desc: DxgiSampleDesc { count: 1, quality: 0 },
            usage: 0, // D3D11_USAGE_DEFAULT（纯显存，零 CPU 拷贝）
            bind_flags: 0,
            cpu_access_flags: 0,
            misc_flags: 0,
        };
        let mut tex: *mut c_void = std::ptr::null_mut();
        let hr = unsafe {
            let f: unsafe extern "system" fn(*mut c_void, *const D3d11Texture2dDesc, *const c_void, *mut *mut c_void) -> i32 =
                std::mem::transmute(*com_vtbl(self.device).add(5));
            f(self.device, &desc, std::ptr::null(), &mut tex)
        };
        if hr < 0 || tex.is_null() {
            return false;
        }
        self.last_gpu_tex = tex;
        self.last_gpu_w = src_desc.width;
        self.last_gpu_h = src_desc.height;
        self.last_gpu_format = src_desc.format;
        true
    }

    /// 切页重建 SwapChain 换绑新共享纹理后，立刻将显存内缓存的末帧补绘到新共享纹理，静止桌面也能 <2ms 出画面。
    pub fn reblit_last_gpu_to_shared(&mut self) -> Result<WgcCaptureStatus, String> {
        if !self.is_gpu_shared_attached()
            || !self.has_last_gpu_frame
            || self.last_gpu_tex.is_null()
            || self.last_gpu_w != self.shared_w
            || self.last_gpu_h != self.shared_h
        {
            return Ok(WgcCaptureStatus::NoNewFrame);
        }
        if let Some(slots) = &mut self.presentation_slots {
            return slots.publish(self.context, self.last_gpu_tex, std::ptr::null_mut(), &mut FramePoolResults::default());
        }
        let hr_acq = unsafe {
            let acq: unsafe extern "system" fn(*mut c_void, u64, u32) -> i32 =
                std::mem::transmute(*com_vtbl(self.shared_mutex).add(8));
            acq(self.shared_mutex, 0, 16)
        };
        if hr_acq == WAIT_TIMEOUT_HR {
            return Ok(WgcCaptureStatus::NoNewFrame);
        }
        if hr_acq != S_OK {
            return Err(format!("补绘 IDXGIKeyedMutex::AcquireSync 失败：0x{:08X}", hr_acq as u32));
        }
        let hr_release = unsafe {
            let copy_res: unsafe extern "system" fn(*mut c_void, *mut c_void, *mut c_void) =
                std::mem::transmute(*com_vtbl(self.context).add(47));
            copy_res(self.context, self.shared_tex, self.last_gpu_tex);
            let flush_fn: unsafe extern "system" fn(*mut c_void) =
                std::mem::transmute(*com_vtbl(self.context).add(111));
            flush_fn(self.context);
            let rel: unsafe extern "system" fn(*mut c_void, u64) -> i32 =
                std::mem::transmute(*com_vtbl(self.shared_mutex).add(9));
            rel(self.shared_mutex, 1)
        };
        if hr_release != S_OK {
            return Err(format!("补绘 IDXGIKeyedMutex::ReleaseSync 失败：0x{:08X}", hr_release as u32));
        }
        self.shared_has_frame = true;
        Ok(WgcCaptureStatus::FramePublished(1))
    }

    /// 纯共享显存模式专用（Direct GPU）：排空 WGC 帧池并直接 GPU→GPU 拷贝进跨会话共享纹理，
    /// 绝不创建或映射 CPU staging 纹理。
    pub(crate) fn capture_latest_to_shared_gpu(&mut self, export: &mut Option<export::Export>, preview: bool, frame_pool: &mut FramePoolResults) -> Result<WgcCaptureStatus, String> {
        if !self.is_gpu_shared_attached() {
            return Err("跨会话共享显存纹理尚未挂载".to_string());
        }
        let mut latest_frame: *mut c_void = std::ptr::null_mut();
        loop {
            let mut next_frame: *mut c_void = std::ptr::null_mut();
            let hr = unsafe {
                let try_next: unsafe extern "system" fn(*mut c_void, *mut *mut c_void) -> i32 =
                    std::mem::transmute(*com_vtbl(self.frame_pool).add(7));
                try_next(self.frame_pool, &mut next_frame)
            };
            if hr < 0 {
                unsafe { frame_pool.close_frame(latest_frame) };
                return Err(format!("TryGetNextFrame 失败：0x{:08X}", hr as u32));
            }
            if next_frame.is_null() {
                break;
            }
            frame_pool.dequeued += 1;
            if !latest_frame.is_null() {
                frame_pool.discarded += 1;
                unsafe { frame_pool.close_frame(latest_frame) };
            }
            latest_frame = next_frame;
        }
        if latest_frame.is_null() {
            frame_pool.empty = true;
            if let Some(request) = export.as_ref() {
                let result = request.try_cached_frame(self);
                if !matches!(result, Ok(None)) {
                    if let Some(request) = export.take() {
                        let failed = result.is_err();
                        let sent = request.complete(result.and_then(|stamp| stamp.ok_or_else(|| "无新帧".into())));
                        if failed || !sent { self.destination = export::Destination::default(); }
                    }
                }
            }
            return Ok(WgcCaptureStatus::NoNewFrame);
        }

        let res = (|| -> Result<WgcCaptureStatus, String> {
            let mut content_sz = SizeInt32::default();
            let hr_csz = unsafe {
                let get_csz: unsafe extern "system" fn(*mut c_void, *mut SizeInt32) -> i32 =
                    std::mem::transmute(*com_vtbl(latest_frame).add(8));
                get_csz(latest_frame, &mut content_sz)
            };
            frame_pool.content_size = Some(hr_csz);
            if hr_csz >= 0 && content_sz.width > 0 && content_sz.height > 0 && content_sz != self.pool_size {
                self.pool_size = content_sz;
                let hr_recreate = unsafe {
                    let recreate: unsafe extern "system" fn(*mut c_void, *mut c_void, i32, i32, SizeInt32) -> i32 =
                        std::mem::transmute(*com_vtbl(self.frame_pool).add(6));
                    recreate(
                        self.frame_pool,
                        self.winrt_device,
                        DIRECTX_PIXEL_FORMAT_B8G8R8A8_UNORM,
                        2,
                        content_sz,
                    )
                };
                frame_pool.recreate = Some(hr_recreate);
            }

            let mut surface: *mut c_void = std::ptr::null_mut();
            let hr_surf = unsafe {
                let get_surf: unsafe extern "system" fn(*mut c_void, *mut *mut c_void) -> i32 =
                    std::mem::transmute(*com_vtbl(latest_frame).add(6));
                get_surf(latest_frame, &mut surface)
            };
            if hr_surf < 0 || surface.is_null() {
                return Err(format!("IDirect3D11CaptureFrame::get_Surface 失败：0x{:08X} surface_null={}", hr_surf as u32, surface.is_null()));
            }

            let access = match unsafe { com_qi(surface, &IID_IDIRECT3D_DXGI_INTERFACE_ACCESS) } {
                Ok(p) => {
                    unsafe { com_release(surface) };
                    p
                }
                Err(e) => {
                    unsafe { com_release(surface) };
                    return Err(format!("QI IDirect3DDxgiInterfaceAccess 失败：0x{:08X}", e as u32));
                }
            };

            let mut tex: *mut c_void = std::ptr::null_mut();
            let hr_tex = unsafe {
                let get_iface: unsafe extern "system" fn(*mut c_void, *const Guid, *mut *mut c_void) -> i32 =
                    std::mem::transmute(*com_vtbl(access).add(3));
                get_iface(access, &IID_ID3D11TEXTURE2D, &mut tex)
            };
            unsafe { com_release(access) };
            if hr_tex < 0 || tex.is_null() {
                return Err(format!("GetInterface(ID3D11Texture2D) 失败：0x{:08X} texture_null={}", hr_tex as u32, tex.is_null()));
            }

            let mut desc = D3d11Texture2dDesc::default();
            unsafe {
                let get_desc: unsafe extern "system" fn(*mut c_void, *mut D3d11Texture2dDesc) =
                    std::mem::transmute(*com_vtbl(tex).add(10));
                get_desc(tex, &mut desc);
            }
            if desc.width != self.shared_w || desc.height != self.shared_h {
                unsafe { com_release(tex) };
                return Err(format!(
                    "WGC 帧分辨率({}x{})与共享显存纹理({}x{})不一致",
                    desc.width, desc.height, self.shared_w, self.shared_h
                ));
            }

            if let Some(request) = export.as_ref() {
                let result = request.try_frame(self, latest_frame, tex);
                if !matches!(result, Ok(None)) {
                    if let Some(request) = export.take() {
                        let failed = result.is_err();
                        let sent = request.complete(result.and_then(|stamp| stamp.ok_or_else(|| "无新帧".into())));
                        if failed || !sent { self.destination = export::Destination::default(); }
                    }
                }
            }
            if !preview {
                unsafe { com_release(tex) };
                return Ok(WgcCaptureStatus::NoNewFrame);
            }
            if self.presentation_slots.is_some() {
                let cache = if self.ensure_last_gpu_tex(&desc) { self.last_gpu_tex } else { std::ptr::null_mut() };
                let result = self.presentation_slots.as_mut().unwrap().publish(self.context, tex, cache, frame_pool);
                unsafe { com_release(tex) };
                if matches!(&result, Ok(WgcCaptureStatus::FramePublished(_))) {
                    self.has_last_gpu_frame = !cache.is_null();
                }
                return result;
            }

            let hr_acq = unsafe {
                let acq: unsafe extern "system" fn(*mut c_void, u64, u32) -> i32 =
                    std::mem::transmute(*com_vtbl(self.shared_mutex).add(8));
                acq(self.shared_mutex, 0, 16)
            };
            if hr_acq == S_OK {
                let cache_ready = self.ensure_last_gpu_tex(&desc);
                let hr_release = unsafe {
                    let copy_res: unsafe extern "system" fn(*mut c_void, *mut c_void, *mut c_void) =
                        std::mem::transmute(*com_vtbl(self.context).add(47));
                    copy_res(self.context, self.shared_tex, tex);
                    if cache_ready {
                        copy_res(self.context, self.last_gpu_tex, tex);
                    }
                    let flush_fn: unsafe extern "system" fn(*mut c_void) =
                        std::mem::transmute(*com_vtbl(self.context).add(111));
                    flush_fn(self.context);
                    let rel: unsafe extern "system" fn(*mut c_void, u64) -> i32 =
                        std::mem::transmute(*com_vtbl(self.shared_mutex).add(9));
                    let result = rel(self.shared_mutex, 1);
                    com_release(tex);
                    result
                };
                if hr_release != S_OK {
                    self.detach_shared_texture();
                    return Err(format!("IDXGIKeyedMutex::ReleaseSync 失败：0x{:08X}", hr_release as u32));
                }
                self.shared_has_frame = true;
                if cache_ready {
                    self.has_last_gpu_frame = true;
                }
                Ok(WgcCaptureStatus::FramePublished(1))
            } else if hr_acq == WAIT_TIMEOUT_HR {
                unsafe { com_release(tex) };
                Ok(WgcCaptureStatus::NoNewFrame)
            } else {
                unsafe { com_release(tex) };
                self.detach_shared_texture();
                Err(format!("IDXGIKeyedMutex::AcquireSync 失败：0x{:08X}", hr_acq as u32))
            }
        })();

        unsafe { frame_pool.close_frame(latest_frame) };
        res
    }

    pub(crate) fn shutdown(mut self, reason: &'static str) {
        self.close(reason);
    }

    fn close(&mut self, reason: &'static str) {
        let lifecycle = self.lifecycle.take();
        let started = Instant::now();
        if let Some(report) = &lifecycle {
            report(&format!("stage=wgc_close_begin reason={reason}"));
        }
        unsafe {
            let handler = std::mem::replace(&mut self.handler, std::ptr::null_mut());
            if let Some(handler) = handler.as_ref() {
                close_step(lifecycle.as_ref(), reason, "stop_frame_notifications", || handler.stop_notifying());
            }
            close_step(lifecycle.as_ref(), reason, "detach_shared_texture", || self.detach_shared_texture());

            if let Some(token) = self.event_token.take() {
                close_step(lifecycle.as_ref(), reason, "remove_frame_arrived", || {
                    remove_frame_handler(self.frame_pool, token, &self.report);
                });
            }
            let session = std::mem::replace(&mut self.session, std::ptr::null_mut());
            if !session.is_null() {
                close_step(lifecycle.as_ref(), reason, "close_capture_session", || {
                    close_capture_object(session, "close_capture_session", &self.report);
                });
            }
            let pool = std::mem::replace(&mut self.frame_pool, std::ptr::null_mut());
            if !pool.is_null() {
                close_step(lifecycle.as_ref(), reason, "close_frame_pool", || {
                    close_capture_object(pool, "close_frame_pool", &self.report);
                });
            }
            if !handler.is_null() {
                close_step(lifecycle.as_ref(), reason, "release_frame_handler", || com_release(handler.cast()));
            }
            close_step(lifecycle.as_ref(), reason, "release_capture_resources", || {
                com_release(std::mem::replace(&mut self.item, std::ptr::null_mut()));
                com_release(std::mem::replace(&mut self.winrt_device, std::ptr::null_mut()));
                com_release(std::mem::replace(&mut self.last_gpu_tex, std::ptr::null_mut()));
                com_release(std::mem::replace(&mut self.context, std::ptr::null_mut()));
                com_release(std::mem::replace(&mut self.device, std::ptr::null_mut()));
            });
        }
        if let Some(report) = &lifecycle {
            report(&format!("stage=wgc_close_end reason={reason} elapsed_ms={}", started.elapsed().as_millis()));
        }
    }
}

fn close_step(report: Option<&WgcLifecycleReporter>, reason: &str, step: &str, close: impl FnOnce()) {
    let Some(report) = report else {
        close();
        return;
    };
    report(&format!("stage=wgc_close_step_begin reason={reason} step={step}"));
    let started = Instant::now();
    close();
    report(&format!("stage=wgc_close_step_end reason={reason} step={step} elapsed_ms={}", started.elapsed().as_millis()));
}

impl Drop for WgcCapturer {
    fn drop(&mut self) {
        self.close("drop");
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn shared_write_without_completion_reaches_recovery_branch() {
        let timeout = std::time::Duration::ZERO;
        assert!(matches!(wait_for_shared_write(timeout, || 1), Ok(WgcCaptureStatus::SharedWriteTimedOut)));
        assert!(matches!(wait_for_shared_write(timeout, || S_OK), Ok(WgcCaptureStatus::FramePublished(1))));
        assert!(matches!(wait_for_shared_write(timeout, || 0x887A0005_u32 as i32),
            Ok(WgcCaptureStatus::DeviceLost(0x887A0005))));
        assert!(wait_for_shared_write(timeout, || 0x80070057_u32 as i32).is_err());
    }

    #[repr(C)]
    struct TestCaptureObject {
        vtbl: *const usize,
        refs: u32,
        release_calls: u32,
        closed: bool,
        removed_token: Option<i64>,
        handler: *mut FrameArrivedHandler,
    }

    #[test]
    fn partial_wgc_capture_closes_once_even_when_native_cleanup_fails() {
        const CLOSE_ERROR: i32 = 0x8007_0005_u32 as i32;
        const REMOVE_ERROR: i32 = 0x8000_4005_u32 as i32;

        unsafe extern "system" fn query(obj: *mut c_void, _: *const Guid, out: *mut *mut c_void) -> i32 {
            (*obj.cast::<TestCaptureObject>()).refs += 1;
            *out = obj;
            S_OK
        }
        unsafe extern "system" fn release(obj: *mut c_void) -> u32 {
            let object = &mut *obj.cast::<TestCaptureObject>();
            object.refs -= 1;
            object.release_calls += 1;
            object.refs
        }
        unsafe extern "system" fn close(obj: *mut c_void) -> i32 {
            let object = &mut *obj.cast::<TestCaptureObject>();
            object.closed = true;
            if !object.handler.is_null() {
                handler_invoke(object.handler, std::ptr::null_mut(), std::ptr::null_mut());
            }
            CLOSE_ERROR
        }
        unsafe extern "system" fn remove(obj: *mut c_void, token: i64) -> i32 {
            (*obj.cast::<TestCaptureObject>()).removed_token = Some(token);
            REMOVE_ERROR
        }

        let mut table = [0; 10];
        table[0] = query as *const () as usize;
        table[2] = release as *const () as usize;
        table[6] = close as *const () as usize;
        table[9] = remove as *const () as usize;
        let make_object = |handler| TestCaptureObject {
            vtbl: table.as_ptr(), refs: 1, release_calls: 0, closed: false, removed_token: None, handler,
        };
        for registered_token in [None, Some(0)] {
            let wake = Arc::new((Mutex::new(0u64), Condvar::new()));
            let handler = FrameArrivedHandler::new(Arc::clone(&wake));
            let mut pool = make_object(handler);
            let mut session = make_object(std::ptr::null_mut());
            let errors = Arc::new(Mutex::new(Vec::new()));
            let observed = Arc::clone(&errors);
            let report: WgcReporter = Arc::new(move |stage, code| observed.lock().unwrap().push((stage, code)));
            let mut capture = WgcCapturer::uninitialized(report, None);
            capture.frame_pool = (&mut pool as *mut TestCaptureObject).cast();
            capture.handler = handler;
            capture.event_token = registered_token;
            if registered_token.is_some() {
                capture.session = (&mut session as *mut TestCaptureObject).cast();
            }
            capture.close("initialize_failed");
            drop(capture);

            assert_eq!(*wake.0.lock().unwrap(), 0);
            assert_eq!(pool.removed_token, registered_token);
            assert!(pool.closed);
            assert_eq!((pool.refs, pool.release_calls), (0, 2));
            let mut expected = Vec::new();
            if registered_token.is_some() {
                assert!(session.closed);
                assert_eq!((session.refs, session.release_calls), (0, 2));
                expected.push(("remove_frame_arrived", WgcNativeCode::HResult(REMOVE_ERROR)));
                expected.push(("close_capture_session", WgcNativeCode::HResult(CLOSE_ERROR)));
            }
            expected.push(("close_frame_pool", WgcNativeCode::HResult(CLOSE_ERROR)));
            assert_eq!(*errors.lock().unwrap(), expected);
        }
    }

    #[test]
    fn hstring_header_matches_win64_sdk_size() {
        assert_eq!(std::mem::size_of::<HStringHeader>(), 24);
        assert_eq!(std::mem::size_of::<SizeInt32>(), 8);
    }

    #[test]
    fn frame_arrived_handler_com_refcount_and_invoke_work() {
        let wake = Arc::new((Mutex::new(0u64), Condvar::new()));
        let handler = FrameArrivedHandler::new(Arc::clone(&wake));
        let ptr = handler.cast::<c_void>();
        unsafe {
            let queried = com_qi(ptr, &IID_IAGILE_OBJECT).unwrap();
            assert_eq!(queried, ptr);

            let invoke_fn: unsafe extern "system" fn(*mut c_void, *mut c_void, *mut c_void) -> i32 =
                std::mem::transmute(*com_vtbl(ptr).add(3));
            assert_eq!(invoke_fn(ptr, std::ptr::null_mut(), std::ptr::null_mut()), S_OK);
            assert_eq!(*wake.0.lock().unwrap(), 1);

            (*handler).stop_notifying();
            com_release(ptr);
            // A late callback may still own its own COM reference.
            assert_eq!(invoke_fn(queried, std::ptr::null_mut(), std::ptr::null_mut()), S_OK);
            assert_eq!(*wake.0.lock().unwrap(), 1);
            com_release(queried);
        }
    }

    #[test]
    fn winrt_initialization_is_reused_and_balanced_on_the_owner_thread() {
        const RO_INIT_SINGLETHREADED: u32 = 0;
        const RPC_E_CHANGED_MODE: i32 = 0x8001_0106_u32 as i32;
        std::thread::spawn(|| {
            let events = Arc::new(Mutex::new(Vec::new()));
            let observed = Arc::clone(&events);
            let lifecycle: WgcLifecycleReporter = Arc::new(move |event| observed.lock().unwrap().push(event.to_owned()));
            let errors = Arc::new(Mutex::new(Vec::new()));
            let observed = Arc::clone(&errors);
            let report: WgcReporter = Arc::new(move |stage, code| observed.lock().unwrap().push((stage, code)));

            let mut apartment = None;
            assert!(unsafe { RoInitialize(RO_INIT_SINGLETHREADED) } >= 0);
            let conflict = WinRtApartment::ensure_initialized(&mut apartment, &report, &lifecycle);
            unsafe { RoUninitialize() };
            assert!(conflict.is_err());
            assert!(apartment.is_none());
            assert_eq!(*errors.lock().unwrap(), [("initialize_winrt", WgcNativeCode::HResult(RPC_E_CHANGED_MODE))]);

            WinRtApartment::ensure_initialized(&mut apartment, &report, &lifecycle).unwrap();
            let mut nested = None;
            WinRtApartment::ensure_initialized(&mut nested, &report, &lifecycle).unwrap();
            WinRtApartment::ensure_initialized(&mut nested, &report, &lifecycle).unwrap();
            drop(nested);
            drop(apartment);

            let sta_after_cleanup = unsafe { RoInitialize(RO_INIT_SINGLETHREADED) };
            if sta_after_cleanup >= 0 {
                unsafe { RoUninitialize() };
            }
            assert!(sta_after_cleanup >= 0);
            let events = events.lock().unwrap();
            assert_eq!(events.iter().filter(|event| *event == "stage=winrt_initialize_begin").count(), 3);
            assert!(events.iter().any(|event| event.starts_with("stage=winrt_initialize_end hresult=0x00000001")));
            assert_eq!(events.iter().filter(|event| *event == "stage=winrt_uninitialize_begin").count(), 2);
        }).join().unwrap();
    }
}

#[test]
#[ignore = "requires a local hardware D3D11 adapter, no capture or input"]
fn hardware_adapter_roundtrip() {
    unsafe {
        let mut device = std::ptr::null_mut();
        let mut context = std::ptr::null_mut();
        let mut level = 0;
        assert!(D3D11CreateDevice(std::ptr::null_mut(), D3D_DRIVER_TYPE_HARDWARE, 0,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT, std::ptr::null(), 0, D3D11_SDK_VERSION,
            &mut device, &mut level, &mut context) >= 0);
        let dxgi = com_qi(device, &IID_IDXGIDEVICE).unwrap();
        let report: WgcReporter = Arc::new(|_, _| {});
        let (_, luid) = query_adapter_info(dxgi, &report);
        com_release(dxgi);
        com_release(context);
        com_release(device);
        assert_ne!(luid, 0);
        verify_hardware_adapter(luid).unwrap();
        assert!(verify_hardware_adapter(0).is_err());
    }
}

impl WgcCapturer {
    pub(crate) fn take_callbacks(&self) -> u32 {
        // The capturer owns a COM reference until teardown on this thread.
        unsafe { self.handler.as_ref() }.map_or(0, |h| h.callbacks.swap(0, Ordering::Relaxed))
    }
}
