//! Single HWND capture with CPU readback. No desktop source or last-frame cache.
use super::*;
use std::time::{Duration, Instant};

struct WinRt;
impl Drop for WinRt {
    fn drop(&mut self) {
        unsafe { RoUninitialize() };
    }
}

pub(crate) fn capture_window_bgra(
    legacy_software: bool,
    hwnd: isize, width: i32, height: i32, crop: [usize; 4],
    verify_window: impl Fn() -> Result<(), String>,
    report: WgcReporter,
) -> Result<(Vec<u8>, i64), String> {
    let hr = unsafe { RoInitialize(RO_INIT_MULTITHREADED) };
    if hr < 0 {
        return Err(native_failure(&report, "readback_initialize_winrt", hr, "窗口捕获初始化失败"));
    }
    let _winrt = WinRt;
    let wake = Arc::new((Mutex::new(0), Condvar::new()));
    let expected = SizeInt32 { width, height };
    let capture = WgcCapturer::create_target(Arc::clone(&wake), None, hwnd, Some(expected), legacy_software, true, report, None)?;
    let deadline = Instant::now() + Duration::from_millis(1200);
    loop {
        let generation = *wake.0.lock().map_err(|_| "窗口帧通知不可用")?;
        let mut frame = std::ptr::null_mut();
        let hr = unsafe {
            let next: unsafe extern "system" fn(*mut c_void, *mut *mut c_void) -> i32 =
                std::mem::transmute(*com_vtbl(capture.frame_pool).add(7));
            next(capture.frame_pool, &mut frame)
        };
        if hr < 0 { return Err(capture.native_error("readback_next_frame", hr, "读取窗口帧失败")); }
        if !frame.is_null() {
            let captured_at_ms = crate::desktop::now_ms();
            let result = verify_window().and_then(|()| unsafe { read_frame(&capture, frame, expected, crop) });
            unsafe { close_capture_object(frame, "close_window_frame", &capture.report) };
            return result.map(|bytes| (bytes, captured_at_ms));
        }
        let remaining = deadline.saturating_duration_since(Instant::now());
        if remaining.is_zero() { return Err("等待 HWND 原生窗口帧超时".to_string()); }
        let guard = wake.0.lock().map_err(|_| "窗口帧通知不可用")?;
        let _wait = wake.1.wait_timeout_while(guard, remaining, |latest| *latest == generation)
            .map_err(|_| "窗口帧通知不可用")?;
    }
}

unsafe fn read_frame(
    capture: &WgcCapturer, frame: *mut c_void, expected: SizeInt32, [x, y, w, h]: [usize; 4],
) -> Result<Vec<u8>, String> {
    let get_size: unsafe extern "system" fn(*mut c_void, *mut SizeInt32) -> i32 =
        std::mem::transmute(*com_vtbl(frame).add(8));
    let mut actual = SizeInt32::default();
    let hr = get_size(frame, &mut actual);
    if hr < 0 { return Err(capture.native_error("readback_content_size", hr, "读取窗口帧尺寸失败")); }
    if actual != expected
        || w == 0 || h == 0 || x.saturating_add(w) > actual.width as usize || y.saturating_add(h) > actual.height as usize {
        return Err("窗口帧与已核验客户区的尺寸不一致".to_string());
    }
    let get_surface: unsafe extern "system" fn(*mut c_void, *mut *mut c_void) -> i32 =
        std::mem::transmute(*com_vtbl(frame).add(6));
    let mut surface = std::ptr::null_mut();
    let hr = get_surface(frame, &mut surface);
    if hr < 0 || surface.is_null() {
        return Err(capture.native_error("readback_get_surface", hr, "窗口帧没有 GPU 表面"));
    }
    let access = com_qi(surface, &IID_IDIRECT3D_DXGI_INTERFACE_ACCESS);
    com_release(surface);
    let access = access.map_err(|hr| capture.native_error("readback_query_texture_access", hr, "查询窗口帧的 DXGI 接口失败"))?;
    let get_texture: unsafe extern "system" fn(*mut c_void, *const Guid, *mut *mut c_void) -> i32 =
        std::mem::transmute(*com_vtbl(access).add(3));
    let mut tex = std::ptr::null_mut();
    let hr = get_texture(access, &IID_ID3D11TEXTURE2D, &mut tex);
    com_release(access);
    if hr < 0 || tex.is_null() { return Err(capture.native_error("readback_get_texture", hr, "窗口帧没有 GPU 纹理")); }
    let result = read_texture(capture, tex, expected, [x, y, w, h]);
    com_release(tex);
    result
}

unsafe fn read_texture(
    capture: &WgcCapturer, tex: *mut c_void, expected: SizeInt32, [x, y, w, h]: [usize; 4],
) -> Result<Vec<u8>, String> {
    #[repr(C)]
    struct Mapped { data: *const u8, row_pitch: u32, depth_pitch: u32 }
    let mut desc = texture_desc(tex);
    if (desc.width, desc.height, desc.format) != (expected.width as u32, expected.height as u32, DIRECTX_PIXEL_FORMAT_B8G8R8A8_UNORM as u32) {
        return Err("窗口 GPU 纹理尺寸或像素格式不一致".to_string());
    }
    desc.usage = 3; // D3D11_USAGE_STAGING
    desc.cpu_access_flags = 0x0002_0000; // D3D11_CPU_ACCESS_READ
    desc.bind_flags = 0;
    desc.misc_flags = 0;
    let create: unsafe extern "system" fn(*mut c_void, *const D3d11Texture2dDesc, *const c_void, *mut *mut c_void) -> i32 =
        std::mem::transmute(*com_vtbl(capture.device).add(5));
    let mut staging = std::ptr::null_mut();
    let hr = create(capture.device, &desc, std::ptr::null(), &mut staging);
    if hr < 0 || staging.is_null() {
        return Err(capture.native_error("readback_create_texture", hr, "无法创建窗口帧回读纹理"));
    }
    let context = capture.context;
    let copy: unsafe extern "system" fn(*mut c_void, *mut c_void, *mut c_void) =
        std::mem::transmute(*com_vtbl(context).add(47));
    let map: unsafe extern "system" fn(*mut c_void, *mut c_void, u32, u32, u32, *mut Mapped) -> i32 =
        std::mem::transmute(*com_vtbl(context).add(14));
    let unmap: unsafe extern "system" fn(*mut c_void, *mut c_void, u32) =
        std::mem::transmute(*com_vtbl(context).add(15));
    let flush: unsafe extern "system" fn(*mut c_void) = std::mem::transmute(*com_vtbl(context).add(111));
    copy(context, staging, tex);
    flush(context);
    let deadline = Instant::now() + Duration::from_millis(250);
    let mut mapped = Mapped { data: std::ptr::null(), row_pitch: 0, depth_pitch: 0 };
    let result = loop {
        let hr = map(context, staging, 0, 1, 0x0010_0000, &mut mapped); // D3D11_MAP_READ, DO_NOT_WAIT
        if hr == S_OK {
            let row_pitch = mapped.row_pitch as usize;
            let bytes = if mapped.data.is_null() || row_pitch < desc.width as usize * 4 {
                Err("窗口帧回读行距无效".to_string())
            } else {
                let mut bytes = Vec::with_capacity(w * h * 4);
                for row in y..y + h {
                    bytes.extend_from_slice(std::slice::from_raw_parts(mapped.data.add(row * row_pitch + x * 4), w * 4));
                }
                Ok(bytes)
            };
            unmap(context, staging, 0);
            break bytes;
        }
        if hr as u32 != 0x887A_000A || Instant::now() >= deadline {
            break Err(capture.native_error("readback_map_texture", hr, "窗口帧 GPU 回读失败或超时"));
        }
        std::thread::sleep(Duration::from_millis(2));
    };
    com_release(staging);
    result
}
