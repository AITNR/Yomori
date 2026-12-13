//! GPU-only export on the WGC owner's thread. Never borrow a presentation slot.
use super::*;
use std::time::{Duration, Instant};

#[path = "frame_clock.rs"]
mod clock;
#[path = "export_slot.rs"]
mod slot;
use clock::Candidate;
pub(crate) use clock::Stamp;

// Only enabled for an explicit diagnostic request. Queue and worker spans
// enclose these sub-spans; never use these values to validate a frame.
#[derive(Default)]
pub(crate) struct CaptureTimes {
    pub wait: Option<u64>,
    pub clock: Option<u64>,
    pub export: Option<u64>,
    pub identity: Option<u64>,
}

pub(crate) fn measured<T>(slot: Option<&mut Option<u64>>, work: impl FnOnce() -> T) -> T {
    let Some(slot) = slot else { return work() };
    let start = Instant::now();
    let result = work();
    *slot = Some(slot.unwrap_or_default().saturating_add(start.elapsed().as_micros() as u64));
    result
}

#[link(name = "kernel32")]
extern "system" {
    fn QueryPerformanceCounter(value: *mut i64) -> i32;
    fn QueryPerformanceFrequency(value: *mut i64) -> i32;
}

pub(crate) fn ticks() -> Result<i64, String> {
    let (mut count, mut rate) = (0i64, 0i64);
    if unsafe { QueryPerformanceCounter(&mut count) } == 0
        || unsafe { QueryPerformanceFrequency(&mut rate) } == 0 {
        return Err("WGC 时钟不可用".into());
    }
    clock::normalize(count, rate)
}

fn source_time(frame: *mut c_void, after: i64) -> Result<Option<Candidate>, String> {
    let mut time = 0i64;
    let get: unsafe extern "system" fn(*mut c_void, *mut i64) -> i32 =
        unsafe { std::mem::transmute(*com_vtbl(frame).add(7)) };
    if unsafe { get(frame, &mut time) } < 0 { return Err("缺少 WGC 源时间".into()); }
    Candidate::new(time, after, ticks()?)
}

struct Com(*mut c_void);
impl Drop for Com { fn drop(&mut self) { unsafe { com_release(self.0); } } }
struct Frame(*mut c_void);
impl Drop for Frame { fn drop(&mut self) { unsafe { com_close_and_release(self.0); } } }

// The trusted controller creates a distinct, unpredictable output texture. The
// app cannot supply a resource name through the public interface.
pub(crate) fn valid_slot(name: &str) -> bool {
    name.strip_prefix(r"Global\YomoriFrame_").is_some_and(|n| n.len() == 32 && n.bytes().all(|b| b.is_ascii_hexdigit()))
}

pub(crate) struct Export {
    pub name: String,
    pub persistent: bool,
    pub width: u32,
    pub height: u32,
    pub after: i64,
    pub deadline: Instant,
    pub done: std::sync::mpsc::SyncSender<Result<Candidate, String>>,
}

impl Export {
    // Never sleep on the preview producer. Only the RPC worker can finalize this copy.
    pub(super) fn try_frame(&self, capture: &mut WgcCapturer, frame: *mut c_void, texture: *mut c_void) -> Result<Option<Candidate>,String> {
        let Some(candidate) = source_time(frame, self.after)? else { return Ok(None) };
        if Instant::now() >= self.deadline || !crate::gpu_direct_capture::interactive_desktop() {
            return Err("桌面已切换或取帧过期".into());
        }
        let size = SizeInt32 { width: self.width as i32, height: self.height as i32 };
        let mut actual = SizeInt32::default();
        let get: unsafe extern "system" fn(*mut c_void, *mut SizeInt32) -> i32 = unsafe { std::mem::transmute(*com_vtbl(frame).add(8)) };
        if unsafe { get(frame, &mut actual) } < 0 || actual != size { return Err("通道源尺寸变化".into()); }
        copy_to_slot(capture, texture, size, [0,0,self.width as usize,self.height as usize], &self.name, self.persistent)?;
        Ok(Some(candidate))
    }
}

struct Writer {
    mutex: Com,
    target: Com,
}

#[derive(Default)]
pub(super) struct Destination(Option<slot::Slot<Writer>>);

impl WgcCapturer {
    pub(crate) fn expire_export(&mut self, now: Instant) {
        slot::Slot::expire(&mut self.destination.0, now);
    }
}

fn copy_to_slot(capture: &mut WgcCapturer, source: *mut c_void, expected: SizeInt32,
                crop: [usize; 4], name: &str, persistent: bool) -> Result<(), String> {
    if !valid_slot(name) { return Err("无效的输出槽".into()); }
    // One WGC device per source. Never move COM pointers onto the RPC thread.
    let mut cached = capture.destination.0.take();
    slot::Slot::write(&mut cached, name, [crop[2], crop[3]], persistent, || {
        let target = Com(capture.open_shared_texture(name).map_err(|_| "无法打开主控显存槽")?);
        let mutex = Com(unsafe { com_qi(target.0, &IID_IDXGIKEYEDMUTEX) }.map_err(|_| "导出槽缺少互斥锁")?);
        Ok(Writer { mutex, target })
    }, |writer| copy_checked(capture, source, expected, crop, writer))?;
    capture.destination.0 = cached;
    Ok(())
}

fn copy_checked(capture: &WgcCapturer, source: *mut c_void, expected: SizeInt32,
                [x, y, width, height]: [usize; 4], Writer { target, mutex }: &Writer) -> Result<(), String> {
    let src = unsafe { texture_desc(source) };
    let dst = unsafe { texture_desc(target.0) };
    if src.width != expected.width as u32 || src.height != expected.height as u32
        || src.format != DIRECTX_PIXEL_FORMAT_B8G8R8A8_UNORM as u32 || dst.format != src.format
        || src.sample_desc.count != 1 || dst.sample_desc.count != 1 || dst.mip_levels != 1 || dst.array_size != 1
        || width == 0 || height == 0 || dst.width as usize != width || dst.height as usize != height
        || x.saturating_add(width) > src.width as usize || y.saturating_add(height) > src.height as usize {
        return Err("GPU 源、客户区与导出槽不匹配".into());
    }
    unsafe {
        let acquire: unsafe extern "system" fn(*mut c_void, u64, u32) -> i32 = std::mem::transmute(*com_vtbl(mutex.0).add(8));
        let release: unsafe extern "system" fn(*mut c_void, u64) -> i32 = std::mem::transmute(*com_vtbl(mutex.0).add(9));
        if acquire(mutex.0, 0, 0) != S_OK { return Err("显存槽仍被占用或已失效".into()); }
        let ctx = capture.context;
        let copy: unsafe extern "system" fn(*mut c_void,*mut c_void,u32,u32,u32,u32,*mut c_void,u32,*const u32) =
            std::mem::transmute(*com_vtbl(ctx).add(46));
        let rect = [x as u32, y as u32, 0, (x+width) as u32, (y+height) as u32, 1];
        copy(ctx, target.0, 0, 0, 0, 0, source, 0, rect.as_ptr());
        let flush: unsafe extern "system" fn(*mut c_void) = std::mem::transmute(*com_vtbl(ctx).add(111));
        flush(ctx);
        if release(mutex.0, 1) != S_OK { return Err("显存槽交付失败".into()); }
    }
    Ok(())
}

// Drop the pool and device before leaving the worker's WinRT apartment.
struct Apartment;
impl Drop for Apartment { fn drop(&mut self) { unsafe { RoUninitialize() }; } }
pub(crate) struct WindowSource {
    capture: WgcCapturer,
    wake: Arc<(Mutex<u64>, Condvar)>,
    size: SizeInt32,
    _apartment: Apartment,
}
impl WindowSource {
    pub(crate) fn new(hwnd: isize, width: i32, height: i32, luid: i64) -> Result<Self,String> {
        if luid == 0 || unsafe { RoInitialize(RO_INIT_MULTITHREADED) } < 0 { return Err("无法初始化窗口 GPU 采集".into()); }
        let apartment = Apartment;
        let wake = Arc::new((Mutex::new(0),Condvar::new()));
        let size = SizeInt32 { width, height };
        let capture = WgcCapturer::new_for_target(Arc::clone(&wake),Some(luid),hwnd,Some(size))?;
        if capture.adapter_luid() != luid { return Err("窗口显卡发生变化".into()); }
        Ok(Self { capture, wake, size, _apartment: apartment })
    }
    pub(crate) fn luid(&self) -> i64 { self.capture.adapter_luid() }
    fn wait_candidate(&self, after: i64, deadline: Instant) -> Result<(Frame, Candidate), String> {
        while Instant::now() < deadline {
            let generation = *self.wake.0.lock().map_err(|_| "帧通知失败")?;
            let mut raw = std::ptr::null_mut();
            unsafe {
                let pool = self.capture.frame_pool;
                let next: unsafe extern "system" fn(*mut c_void,*mut *mut c_void) -> i32 = std::mem::transmute(*com_vtbl(pool).add(7));
                if next(pool, &mut raw) < 0 { return Err("无法读取窗口帧".into()); }
            }
            if raw.is_null() {
                let lock = self.wake.0.lock().map_err(|_| "帧通知失败")?;
                let _wait = self.wake.1.wait_timeout_while(lock,deadline.saturating_duration_since(Instant::now()),|v| *v == generation).map_err(|_| "帧通知失败")?;
                continue;
            }
            let frame = Frame(raw);
            let Some(candidate) = source_time(frame.0, after)? else { continue };
            return Ok((frame, candidate));
        }
        Err("未等到新的窗口 GPU 帧".into())
    }

    pub(crate) fn next(&mut self, after: i64, crop: [usize;4], name: &str, persistent: bool,
                       mut timing: Option<&mut CaptureTimes>,
                       verify: impl Fn() -> Result<(),String>) -> Result<Stamp,String> {
        let deadline = Instant::now() + Duration::from_millis(1200);
        let (frame, candidate) = measured(timing.as_deref_mut().map(|t| &mut t.wait), ||
            self.wait_candidate(after, deadline))?;
        let stamp = measured(timing.as_deref_mut().map(|t| &mut t.clock), || candidate.finish(deadline))?;
        {
            measured(timing.as_deref_mut().map(|t| &mut t.identity), &verify)?;
            unsafe {
                let mut size = SizeInt32::default();
                let get: unsafe extern "system" fn(*mut c_void,*mut SizeInt32) -> i32 = std::mem::transmute(*com_vtbl(frame.0).add(8));
                if get(frame.0,&mut size) < 0 || size != self.size { return Err("窗口尺寸变化".into()); }
                let mut surface = std::ptr::null_mut();
                let get: unsafe extern "system" fn(*mut c_void,*mut *mut c_void) -> i32 = std::mem::transmute(*com_vtbl(frame.0).add(6));
                if get(frame.0,&mut surface) < 0 || surface.is_null() { return Err("缺少窗口表面".into()); }
                let surface = Com(surface);
                let access = Com(com_qi(surface.0,&IID_IDIRECT3D_DXGI_INTERFACE_ACCESS).map_err(|_| "缺少窗口纹理接口")?);
                let get: unsafe extern "system" fn(*mut c_void,*const Guid,*mut *mut c_void) -> i32 = std::mem::transmute(*com_vtbl(access.0).add(3));
                let mut tex = std::ptr::null_mut();
                if get(access.0,&IID_ID3D11TEXTURE2D,&mut tex) < 0 || tex.is_null() { return Err("缺少窗口纹理".into()); }
                let texture = Com(tex);
                if Instant::now() >= deadline { return Err("窗口 GPU 帧复制前已超时".into()); }
                measured(timing.as_deref_mut().map(|t| &mut t.export), ||
                    copy_to_slot(&mut self.capture,texture.0,size,crop,name,persistent))?;
            }
            measured(timing.map(|t| &mut t.identity), verify)?;
            if Instant::now() >= deadline { return Err("窗口 GPU 帧交付前已超时".into()); }
        }
        Ok(stamp)
    }
}

#[test]
fn measured_span_preserves_result_and_reports_failure_cost() {
    let mut span = None;
    let failure = measured(Some(&mut span), || Err::<(), _>("expired"));
    assert_eq!(failure, Err("expired"));
    assert!(span.is_some());
    span = Some(100_000_000);
    measured(Some(&mut span), || ());
    assert!(span.unwrap() >= 100_000_000);
    assert_eq!(measured(None, || 42), 42);
}
