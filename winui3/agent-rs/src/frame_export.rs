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
    pub source_to_dequeue_us: Option<u64>,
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
    if unsafe { QueryPerformanceCounter(&mut count) } == 0 {
        return Err("QueryPerformanceCounter 失败，WGC 时钟不可用".into());
    }
    if unsafe { QueryPerformanceFrequency(&mut rate) } == 0 {
        return Err("QueryPerformanceFrequency 失败，WGC 时钟不可用".into());
    }
    clock::normalize(count, rate)
}

fn source_time(capture: &WgcCapturer, frame: *mut c_void, after: i64) -> Result<Option<Candidate>, String> {
    let mut time = 0i64;
    let get: unsafe extern "system" fn(*mut c_void, *mut i64) -> i32 =
        unsafe { std::mem::transmute(*com_vtbl(frame).add(7)) };
    let hr = unsafe { get(frame, &mut time) };
    if hr < 0 { return Err(capture.native_error("export_source_time", hr, "缺少 WGC 源时间")); }
    Candidate::new(time, after, ticks()?)
}

struct Com(*mut c_void);
impl Drop for Com { fn drop(&mut self) { unsafe { com_release(self.0); } } }
struct Frame(*mut c_void, WgcReporter);
impl Drop for Frame {
    fn drop(&mut self) { unsafe { close_capture_object(self.0, "close_export_frame", &self.1) }; }
}

// The trusted controller creates a distinct, unpredictable output texture. The
// app cannot supply a resource name through the public interface.
pub(crate) fn valid_slot(name: &str) -> bool {
    name.strip_prefix(r"Global\YomoriFrame_").is_some_and(|n| n.len() == 32 && n.bytes().all(|b| b.is_ascii_hexdigit()))
}

const STATIC_DESKTOP_FALLBACK_AFTER: Duration = Duration::from_millis(250);

pub(crate) struct Export {
    pub name: String,
    pub persistent: bool,
    pub width: u32,
    pub height: u32,
    pub after: i64,
    pub started: Instant,
    pub deadline: Instant,
    pub done: std::sync::mpsc::SyncSender<Result<Candidate, String>>,
    pub request_id: String,
    pub log: Arc<crate::log::AgentLog>,
}

impl Export {
    pub(crate) fn complete(&self, result: Result<Candidate, String>) -> bool {
        match self.done.try_send(result) {
            Ok(()) => true,
            Err(error) => {
                let code = match error {
                    std::sync::mpsc::TrySendError::Full(_) => 1,
                    std::sync::mpsc::TrySendError::Disconnected(_) => 2,
                };
                self.log.trace("agent_gpu_export_reply_failed", &self.request_id, 0, code, 0);
                false
            }
        }
    }

    // Never sleep on the preview producer. Only the RPC worker can finalize this copy.
    pub(super) fn try_frame(&self, capture: &mut WgcCapturer, frame: *mut c_void, texture: *mut c_void) -> Result<Option<Candidate>,String> {
        let Some(candidate) = source_time(capture, frame, self.after)? else { return Ok(None) };
        if Instant::now() >= self.deadline {
            return Err("桌面已切换或取帧过期".into());
        }
        let mut desktop_failures = Vec::new();
        if !crate::gpu_direct_capture::interactive_desktop(|stage, code| desktop_failures.push((stage, code))) {
            for (stage, code) in desktop_failures {
                crate::gpu_direct_capture::trace_desktop_probe(&self.log, &self.request_id, stage, code, 0);
            }
            return Err("桌面已切换或取帧过期".into());
        }
        let size = SizeInt32 { width: self.width as i32, height: self.height as i32 };
        let mut actual = SizeInt32::default();
        let get: unsafe extern "system" fn(*mut c_void, *mut SizeInt32) -> i32 = unsafe { std::mem::transmute(*com_vtbl(frame).add(8)) };
        let hr = unsafe { get(frame, &mut actual) };
        if hr < 0 { return Err(capture.native_error("export_content_size", hr, "无法读取通道源尺寸")); }
        if actual != size { return Err("通道源尺寸变化".into()); }
        copy_to_slot(capture, texture, size, [0,0,self.width as usize,self.height as usize], &self.name, self.persistent)?;
        Ok(Some(candidate))
    }

    // Static desktop fallback for read-only channel exports: once WGC has delivered no new
    // frame for STATIC_DESKTOP_FALLBACK_AFTER, serve the verified last GPU desktop texture
    // instead of timing out, while still verifying the interactive desktop boundary.
    pub(super) fn try_cached_frame(&self, capture: &mut WgcCapturer) -> Result<Option<Candidate>, String> {
        if self.started.elapsed() < STATIC_DESKTOP_FALLBACK_AFTER {
            return Ok(None);
        }
        if Instant::now() >= self.deadline {
            return Err("桌面已切换或取帧过期".into());
        }
        if !capture.has_last_gpu_frame
            || capture.last_gpu_tex.is_null()
            || capture.last_gpu_w != self.width
            || capture.last_gpu_h != self.height
        {
            return Ok(None);
        }
        let mut desktop_failures = Vec::new();
        if !crate::gpu_direct_capture::interactive_desktop(|stage, code| desktop_failures.push((stage, code))) {
            for (stage, code) in desktop_failures {
                crate::gpu_direct_capture::trace_desktop_probe(&self.log, &self.request_id, stage, code, 0);
            }
            return Err("桌面已切换或取帧过期".into());
        }
        let now = ticks()?;
        if now <= self.after {
            return Ok(None);
        }
        let Some(candidate) = Candidate::new(now, self.after, now)? else { return Ok(None) };
        let size = SizeInt32 { width: self.width as i32, height: self.height as i32 };
        let cached_tex = capture.last_gpu_tex;
        copy_to_slot(capture, cached_tex, size, [0, 0, self.width as usize, self.height as usize], &self.name, self.persistent)?;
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
        let mutex = Com(unsafe { com_qi(target.0, &IID_IDXGIKEYEDMUTEX) }
            .map_err(|hr| capture.native_error("export_query_mutex", hr, "导出槽缺少互斥锁"))?);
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
        let acquired = acquire(mutex.0, 0, 0);
        if acquired != S_OK {
            return Err(capture.native_error("export_acquire_mutex", acquired, "显存槽仍被占用或已失效"));
        }
        let ctx = capture.context;
        let copy: unsafe extern "system" fn(*mut c_void,*mut c_void,u32,u32,u32,u32,*mut c_void,u32,*const u32) =
            std::mem::transmute(*com_vtbl(ctx).add(46));
        let rect = [x as u32, y as u32, 0, (x+width) as u32, (y+height) as u32, 1];
        copy(ctx, target.0, 0, 0, 0, 0, source, 0, rect.as_ptr());
        let flush: unsafe extern "system" fn(*mut c_void) = std::mem::transmute(*com_vtbl(ctx).add(111));
        flush(ctx);
        let released = release(mutex.0, 1);
        if released != S_OK {
            return Err(capture.native_error("export_release_mutex", released, "显存槽交付失败"));
        }
    }
    Ok(())
}

// Drop the pool and device before leaving the worker's WinRT apartment.
struct Apartment;
impl Drop for Apartment { fn drop(&mut self) { unsafe { RoUninitialize() }; } }
pub(crate) struct WindowSource {
    exclude_cursor: bool,
    stale: std::cell::Cell<bool>,
    alternate: Destination,
    latest: bool,
    selected: Option<usize>,
    capture: WgcCapturer,
    wake: Arc<(Mutex<u64>, Condvar)>,
    size: SizeInt32,
    _apartment: Apartment,
}
impl WindowSource {
    pub(crate) fn new(hwnd: isize, width: i32, height: i32, luid: i64, report: WgcReporter) -> Result<Self,String> {
        Self::new_source(hwnd, width, height, luid, report, true, true)
    }
    pub(crate) fn new_monitor(monitor: isize, width: i32, height: i32, luid: i64, report: WgcReporter, exclude_cursor: bool) -> Result<Self,String> {
        Self::new_source(monitor, width, height, luid, report, false, exclude_cursor)
    }
    fn new_source(target: isize, width: i32, height: i32, luid: i64, report: WgcReporter, window: bool, exclude_cursor: bool) -> Result<Self,String> {
        if luid == 0 { return Err("GPU 适配器标识无效".into()); }
        let hr = unsafe { RoInitialize(RO_INIT_MULTITHREADED) };
        if hr < 0 {
            return Err(native_failure(&report, "export_initialize_winrt", hr, "无法初始化窗口 GPU 采集"));
        }
        let apartment = Apartment;
        let wake = Arc::new((Mutex::new(0),Condvar::new()));
        let size = SizeInt32 { width, height };
        let capture = WgcCapturer::create_target(Arc::clone(&wake), Some(luid), target, window.then_some(size), false, exclude_cursor, report, None)?;
        if capture.adapter_luid() != luid { return Err("采集显卡发生变化".into()); }
        Ok(Self { exclude_cursor, stale: std::cell::Cell::new(false), alternate: Destination::default(), latest: false, selected: None, capture, wake, size, _apartment: apartment })
    }
    pub(crate) fn fresh_sample(&self) -> Result<Self, String> {
        let hr = unsafe { RoInitialize(RO_INIT_MULTITHREADED) };
        if hr < 0 { return Err(native_failure(&self.capture.report, "export_initialize_winrt", hr, "无法初始化窗口 GPU 采集")); }
        let apartment = Apartment;
        let wake = Arc::new((Mutex::new(0), Condvar::new()));
        let capture = self.capture.sample_instance(wake.clone(), self.exclude_cursor)?;
        Ok(Self { exclude_cursor: self.exclude_cursor, stale: std::cell::Cell::new(false), alternate: Destination::default(),
            latest: true, selected: None, capture, wake, size: self.size, _apartment: apartment })
    }
    pub(crate) fn luid(&self) -> i64 { self.capture.adapter_luid() }
    // Each publication slot keeps its own cached D3D writer on the owning thread.
    pub(crate) fn prefer_latest(&mut self) { self.latest = true; }
    pub(crate) fn select_publication_slot(&mut self, index: Option<usize>) {
        if self.selected.unwrap_or(0) != index.unwrap_or(0) {
            std::mem::swap(&mut self.capture.destination, &mut self.alternate);
        }
        self.selected = index;
    }

    fn pop_frame(&self) -> Result<Option<Frame>, String> {
        let mut raw = std::ptr::null_mut();
        unsafe {
            let pool = self.capture.frame_pool;
            let next: unsafe extern "system" fn(*mut c_void,*mut *mut c_void) -> i32 = std::mem::transmute(*com_vtbl(pool).add(7));
            let hr = next(pool, &mut raw);
            if hr < 0 { return Err(self.capture.native_error("export_next_frame", hr, "无法读取 GPU 帧")); }
        }
        Ok((!raw.is_null()).then(|| Frame(raw, Arc::clone(&self.capture.report))))
    }

    pub(crate) fn stale_seen(&self) -> bool { self.stale.get() }

    fn wait_candidate(&self, after: i64, deadline: Instant, cancelled: Option<&dyn Fn() -> bool>) -> Result<(Frame, Candidate), String> {
        self.stale.set(false);
        wait_fresh(deadline, cancelled, |wait| {
            let generation = *self.wake.0.lock().map_err(|_| "帧通知失败")?;
            let Some(frame) = self.pop_frame()? else {
                let lock = self.wake.0.lock().map_err(|_| "帧通知失败")?;
                let _wait = self.wake.1.wait_timeout_while(lock,wait,|v| *v == generation).map_err(|_| "帧通知失败")?;
                return Ok(None);
            };
            let mut latest = source_time(&self.capture, frame.0, after)?.map(|candidate| (frame, candidate));
            if latest.is_none() { self.stale.set(true); }
            // The pool has two surfaces. Drain at most one other candidate, never starve delivery.
            if self.latest || self.selected.is_some() {
                if let Some(newer) = self.pop_frame()? {
                    if let Some(candidate) = source_time(&self.capture, newer.0, after)? {
                        if latest.as_ref().is_none_or(|(_, c)| c.source() < candidate.source()) {
                            latest = Some((newer, candidate));
                        }
                    }
                }
            }
            Ok(latest)
        })
    }

    pub(crate) fn next(&mut self, after: i64, crop: [usize;4], name: &str, persistent: bool,
                       timing: Option<&mut CaptureTimes>,
                       verify: impl Fn() -> Result<(),String>) -> Result<Stamp,String> {
        self.next_until(after, crop, name, persistent, timing, Instant::now() + Duration::from_millis(1200), verify, None)
    }
    pub(crate) fn next_until(&mut self, after: i64, crop: [usize;4], name: &str, persistent: bool,
                       timing: Option<&mut CaptureTimes>, deadline: Instant,
                       verify: impl Fn() -> Result<(),String>, cancelled: Option<&dyn Fn() -> bool>) -> Result<Stamp,String> {
        self.next_with_budget(after, crop, name, persistent, timing, deadline, deadline, verify, cancelled)
    }
    // A short poll limits only the wait for a candidate. Once dequeued, use the
    // remaining delivery budget for the clock, identity checks and texture copy.
    pub(crate) fn next_with_budget(&mut self, after: i64, crop: [usize;4], name: &str, persistent: bool,
                       mut timing: Option<&mut CaptureTimes>, poll: Instant, deadline: Instant,
                       verify: impl Fn() -> Result<(),String>, cancelled: Option<&dyn Fn() -> bool>) -> Result<Stamp,String> {
        let (frame, candidate) = measured(timing.as_deref_mut().map(|t| &mut t.wait), ||
            self.wait_candidate(after, poll.min(deadline), cancelled))?;
        if let Some(t) = timing.as_deref_mut() { t.source_to_dequeue_us = candidate.source_to_dequeue_us(); }
        let stamp = measured(timing.as_deref_mut().map(|t| &mut t.clock), || candidate.finish(deadline))?;
        {
            measured(timing.as_deref_mut().map(|t| &mut t.identity), &verify)?;
            unsafe {
                let mut size = SizeInt32::default();
                let get: unsafe extern "system" fn(*mut c_void,*mut SizeInt32) -> i32 = std::mem::transmute(*com_vtbl(frame.0).add(8));
                let hr = get(frame.0, &mut size);
                if hr < 0 { return Err(self.capture.native_error("export_content_size", hr, "无法读取窗口源尺寸")); }
                if size != self.size { return Err("窗口尺寸变化".into()); }
                let mut surface = std::ptr::null_mut();
                let get: unsafe extern "system" fn(*mut c_void,*mut *mut c_void) -> i32 = std::mem::transmute(*com_vtbl(frame.0).add(6));
                let hr = get(frame.0, &mut surface);
                if hr < 0 || surface.is_null() {
                    return Err(self.capture.native_error("export_get_surface", hr, "缺少窗口表面"));
                }
                let surface = Com(surface);
                let access = Com(com_qi(surface.0, &IID_IDIRECT3D_DXGI_INTERFACE_ACCESS)
                    .map_err(|hr| self.capture.native_error("export_query_texture_access", hr, "缺少窗口纹理接口"))?);
                let get: unsafe extern "system" fn(*mut c_void,*const Guid,*mut *mut c_void) -> i32 = std::mem::transmute(*com_vtbl(access.0).add(3));
                let mut tex = std::ptr::null_mut();
                let hr = get(access.0, &IID_ID3D11TEXTURE2D, &mut tex);
                if hr < 0 || tex.is_null() {
                    return Err(self.capture.native_error("export_get_texture", hr, "缺少窗口纹理"));
                }
                let texture = Com(tex);
                if cancelled.is_some_and(|test| test()) { return Err("MCP_DESKTOP_SESSION_CHANGED".into()); }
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

// Native waiting is behind a narrow callback so we can exercise empty and delayed
// frame pools, cancellation and timeouts without creating any Windows UI surface.
pub(crate) const NO_NEW_FRAME: &str = "未等到新的 GPU 帧";

fn wait_fresh<T>(deadline: Instant, cancelled: Option<&dyn Fn() -> bool>,
    mut next: impl FnMut(Duration) -> Result<Option<T>, String>) -> Result<T, String> {
    loop {
        if cancelled.is_some_and(|test| test()) { return Err("MCP_DESKTOP_SESSION_CHANGED".into()); }
        let remaining = deadline.saturating_duration_since(Instant::now());
        if remaining.is_zero() { return Err(NO_NEW_FRAME.into()); }
        let wait = if cancelled.is_some() { remaining.min(Duration::from_millis(50)) } else { remaining };
        if let Some(frame) = next(wait)? {
            if cancelled.is_some_and(|test| test()) { return Err("MCP_DESKTOP_SESSION_CHANGED".into()); }
            if Instant::now() >= deadline { return Err(NO_NEW_FRAME.into()); }
            return Ok(frame);
        }
    }
}

#[test]
fn first_snapshot_frame_on_static_source_without_preview_must_be_new() {
    let mut timestamps = [None, Some(100), Some(101)].into_iter();
    let frame = wait_fresh(Instant::now() + Duration::from_secs(1), None, |_| {
        let candidate = timestamps.next().flatten().map(|t| Candidate::new(t, 100, 102)).transpose()?.flatten();
        Ok(candidate.map(|_| "new first frame"))
    });
    assert_eq!(frame.unwrap(), "new first frame");
}

#[test]
fn snapshot_waits_bounded_and_rejects_a_frame_after_cancel_or_timeout() {
    let cancelled = std::cell::Cell::new(false);
    let test = || cancelled.get();
    let frame = wait_fresh(Instant::now() + Duration::from_secs(1), Some(&test), |wait| {
        assert!(wait <= Duration::from_millis(50));
        cancelled.set(true);
        Ok(Some(1))
    });
    assert_eq!(frame.unwrap_err(), "MCP_DESKTOP_SESSION_CHANGED");

    let frame = wait_fresh(Instant::now() + Duration::from_millis(1), None, |wait| {
        std::thread::sleep(wait);
        Ok(None::<i32>)
    });
    assert_eq!(frame.unwrap_err(), "未等到新的 GPU 帧");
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
