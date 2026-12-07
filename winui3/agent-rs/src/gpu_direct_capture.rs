// 纯跨会话共享显存直传推流器（Direct GPU，零外部 crate 依赖）。
//
// 架构要点（与 shm_capture.rs 彻底解耦）：
//   1. 不分配 23.7 MiB 的 3 槽共享内存像素环，仅打开主控创建的 64 字节控制块
//      `Global\YomoriGpuCtrl_<slug>_<w>x<h>`（承载心跳、发布序号、状态位与后台休眠/限帧控制位）；
//   2. 只走 WGC（Windows.Graphics.Capture）→ 跨会话命名 NT 共享纹理（Global\YomoriGpu_*）
//      → IDXGIKeyedMutex(0 → 1) 零 CPU 拷贝直传；绝不静默降级到 DD / GDI / CPU 共享内存；
//   3. 冷启遇到瞬态 WinRT 激活竞态（如 0x80080005 CO_E_SERVER_EXEC_FAILURE）时只重试 WGC；
//      遇到真实硬件/驱动不兼容（如无独显或 OpenSharedResourceByName 失败）时置位 FATAL 错误并如实上报；
//   4. 切页重建 SwapChain 时支持 `rebind_shared_texture` 原地换绑新纹理，并立刻从 VRAM 末帧缓存补绘 1 帧。

use crate::desktop::now_ms;
use crate::wgc_capture::{presentation_adapter_luid, WgcCaptureStatus, WgcCapturer};
#[cfg(test)]
use std::ffi::c_void;
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicI64, AtomicU32, AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex, OnceLock};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

pub const GPU_CTRL_MAGIC: u32 = 0x594D_4743; // "YMGC"
pub const GPU_CTRL_VERSION: u32 = 1;
pub const GPU_CTRL_BYTES: usize = 64;

pub const FLAG_WGC_ACTIVE: u32 = 1 << 2;
pub const FLAG_GPU_SHARED_ACTIVE: u32 = 1 << 3;
pub const FLAG_PRODUCER_PAUSED: u32 = 1 << 4;
pub const FLAG_GPU_FATAL_ERROR: u32 = 1 << 5;

const PRODUCER_FLAG_MASK: u32 = 0x0000_FFFF;
const CTRL_MANAGED: u32 = 1 << 16;
const CTRL_PREVIEW_ACTIVE: u32 = 1 << 17;
const CTRL_FPS_SHIFT: u32 = 18;
const CTRL_FPS_MASK: u32 = 0x3F << CTRL_FPS_SHIFT;

const FILE_MAP_WRITE: u32 = 0x0002;
const FILE_MAP_READ: u32 = 0x0004;
const FILE_MAP_READ_WRITE: u32 = FILE_MAP_READ | FILE_MAP_WRITE;
#[cfg(test)]
const PAGE_READWRITE: u32 = 0x04;
#[cfg(test)]
const INVALID_HANDLE_VALUE: isize = -1;

#[link(name = "kernel32")]
extern "system" {
    fn OpenFileMappingW(desired_access: u32, inherit_handle: i32, name: *const u16) -> isize;
    fn MapViewOfFile(
        h_mapping: isize,
        desired_access: u32,
        offset_high: u32,
        offset_low: u32,
        bytes_to_map: usize,
    ) -> *mut u8;
    fn UnmapViewOfFile(base_addr: *const u8) -> i32;
    fn CloseHandle(handle: isize) -> i32;
    fn GetLastError() -> u32;
}

#[cfg(test)]
#[link(name = "kernel32")]
extern "system" {
    #[link_name = "CreateFileMappingW"]
    fn create_file_mapping_test_w(
        h_file: isize,
        attrs: *const c_void,
        fl_protect: u32,
        max_size_high: u32,
        max_size_low: u32,
        name: *const u16,
    ) -> isize;
}

/// 64 字节跨会话控制头（与 C# `DirectGpuControlBlock` 逐字节一致，零像素槽）。
#[repr(C)]
pub struct DirectGpuControlHeader {
    pub magic: u32,
    pub version: u32,
    pub width: u32,
    pub height: u32,
    pub stride: u32,
    pub slot_count: u32,
    pub slot_bytes: u32,
    pub producer_online: AtomicI32,
    pub published_seq: AtomicI64,
    pub acked_seq: AtomicI64,
    pub heartbeat_ms: AtomicI64,
    pub latest_slot: AtomicI32,
    pub flags: AtomicU32,
}

const _: () = assert!(std::mem::size_of::<DirectGpuControlHeader>() == GPU_CTRL_BYTES);

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

pub struct DirectGpuControlBlock {
    handle: isize,
    base: *mut u8,
}

unsafe impl Send for DirectGpuControlBlock {}
unsafe impl Sync for DirectGpuControlBlock {}

impl DirectGpuControlBlock {
    #[cfg(test)]
    pub fn create_local(name: &str, width: u32, height: u32) -> Result<Self, String> {
        let wide = to_wide(name);
        let handle = unsafe {
            create_file_mapping_test_w(
                INVALID_HANDLE_VALUE,
                std::ptr::null(),
                PAGE_READWRITE,
                0,
                GPU_CTRL_BYTES as u32,
                wide.as_ptr(),
            )
        };
        if handle == 0 {
            return Err(format!("CreateFileMappingW({name}) 失败：err={}", unsafe { GetLastError() }));
        }
        let view = unsafe { MapViewOfFile(handle, FILE_MAP_READ_WRITE, 0, 0, GPU_CTRL_BYTES) };
        if view.is_null() {
            let err = unsafe { GetLastError() };
            unsafe { CloseHandle(handle) };
            return Err(format!("MapViewOfFile({name}) 失败：err={err}"));
        }
        let base = view as *mut u8;
        unsafe {
            std::ptr::write_bytes(base, 0, GPU_CTRL_BYTES);
            let hdr = &mut *(base as *mut DirectGpuControlHeader);
            hdr.magic = GPU_CTRL_MAGIC;
            hdr.version = GPU_CTRL_VERSION;
            hdr.width = width;
            hdr.height = height;
            hdr.stride = width.saturating_mul(4);
            hdr.slot_count = 0;
            hdr.slot_bytes = 0;
        }
        Ok(Self { handle, base })
    }

    pub fn open(name: &str) -> Result<Self, String> {
        let wide = to_wide(name);
        let handle = unsafe { OpenFileMappingW(FILE_MAP_READ_WRITE, 0, wide.as_ptr()) };
        if handle == 0 {
            return Err(format!("OpenFileMappingW({name}) 失败：err={}", unsafe { GetLastError() }));
        }
        let view = unsafe { MapViewOfFile(handle, FILE_MAP_READ_WRITE, 0, 0, GPU_CTRL_BYTES) };
        if view.is_null() {
            let err = unsafe { GetLastError() };
            unsafe { CloseHandle(handle) };
            return Err(format!("MapViewOfFile({name}) 失败：err={err}"));
        }
        let hdr = unsafe { &*(view as *const DirectGpuControlHeader) };
        if hdr.magic != GPU_CTRL_MAGIC || hdr.version != GPU_CTRL_VERSION {
            let magic = hdr.magic;
            let version = hdr.version;
            unsafe {
                UnmapViewOfFile(view);
                CloseHandle(handle);
            }
            return Err(format!("显存直传控制块魔数/版本不匹配：magic=0x{magic:08X} ver={version}"));
        }
        Ok(Self {
            handle,
            base: view,
        })
    }

    #[inline]
    fn header(&self) -> &DirectGpuControlHeader {
        unsafe { &*(self.base as *const DirectGpuControlHeader) }
    }

    pub fn set_producer_flags(&self, flags: u32) {
        let masked = flags & PRODUCER_FLAG_MASK;
        let _ = self.header().flags.fetch_update(Ordering::AcqRel, Ordering::Acquire, |old| {
            Some((old & !PRODUCER_FLAG_MASK) | masked)
        });
    }

    pub fn set_online(&self, online: bool, flags: u32) {
        let hdr = self.header();
        self.set_producer_flags(flags);
        hdr.heartbeat_ms.store(now_ms() as i64, Ordering::Relaxed);
        hdr.producer_online.store(if online { 1 } else { 0 }, Ordering::Release);
    }

    pub fn write_heartbeat(&self) {
        self.header().heartbeat_ms.store(now_ms() as i64, Ordering::Release);
    }

    pub fn published_seq(&self) -> u64 {
        self.header().published_seq.load(Ordering::Acquire).max(0) as u64
    }

    pub fn publish_seq(&self, flags: u32) -> u64 {
        let hdr = self.header();
        let seq = (hdr.published_seq.load(Ordering::Relaxed).max(0) as u64).wrapping_add(1);
        self.set_producer_flags(flags);
        hdr.heartbeat_ms.store(now_ms() as i64, Ordering::Relaxed);
        hdr.published_seq.store(seq as i64, Ordering::Release);
        seq
    }

    pub fn read_consumer_ctrl(&self) -> (bool, bool, u32) {
        let f = self.header().flags.load(Ordering::Acquire);
        let managed = (f & CTRL_MANAGED) != 0;
        let preview_active = (f & CTRL_PREVIEW_ACTIVE) != 0;
        let fps_cap = (f & CTRL_FPS_MASK) >> CTRL_FPS_SHIFT;
        (managed, preview_active, fps_cap)
    }

    #[cfg(test)]
    pub fn set_consumer_control(&self, preview_active: bool, fps_cap: u32) {
        let fps_clamped = fps_cap.min(60);
        let ctrl_bits = CTRL_MANAGED
            | if preview_active { CTRL_PREVIEW_ACTIVE } else { 0 }
            | ((fps_clamped << CTRL_FPS_SHIFT) & CTRL_FPS_MASK);
        let mask = CTRL_MANAGED | CTRL_PREVIEW_ACTIVE | CTRL_FPS_MASK;
        let _ = self.header().flags.fetch_update(Ordering::AcqRel, Ordering::Acquire, |old| {
            Some((old & !mask) | ctrl_bits)
        });
    }
}

impl Drop for DirectGpuControlBlock {
    fn drop(&mut self) {
        unsafe {
            if !self.base.is_null() {
                UnmapViewOfFile(self.base);
            }
            if self.handle != 0 {
                CloseHandle(self.handle);
            }
        }
    }
}

enum GpuCmd {
    Rebind(String),
    ResetWgc,
}

struct RebindChannel {
    state: Mutex<(Option<GpuCmd>, Option<Result<String, String>>)>,
    done: Condvar,
}

impl RebindChannel {
    fn new() -> Self {
        Self {
            state: Mutex::new((None, None)),
            done: Condvar::new(),
        }
    }
}

struct ActiveGpuPublisher {
    ctrl_name: String,
    shared_tex_name: Arc<Mutex<String>>,
    stop: Arc<AtomicBool>,
    wake: Arc<(Mutex<u64>, Condvar)>,
    frames: Arc<AtomicU64>,
    paused_ticks: Arc<AtomicU64>,
    wgc_retries: Arc<AtomicU64>,
    is_paused: Arc<AtomicBool>,
    current_fps_cap: Arc<AtomicU32>,
    adapter_name: Arc<Mutex<String>>,
    adapter_luid: Arc<AtomicU64>,
    gpu_shared_active: Arc<AtomicBool>,
    fatal_error: Arc<AtomicBool>,
    last_error: Arc<Mutex<String>>,
    rebind: Arc<RebindChannel>,
    worker: Option<JoinHandle<()>>,
}

static GPU_PUBLISHER: OnceLock<Mutex<Option<ActiveGpuPublisher>>> = OnceLock::new();

fn publisher_slot() -> &'static Mutex<Option<ActiveGpuPublisher>> {
    GPU_PUBLISHER.get_or_init(|| Mutex::new(None))
}

pub fn notify_input_activity() {
    if let Ok(guard) = publisher_slot().lock() {
        if let Some(p) = guard.as_ref() {
            if let Ok(mut gen) = p.wake.0.lock() {
                *gen = gen.wrapping_add(1);
                p.wake.1.notify_all();
            }
        }
    }
}

fn wait_or_wake(wake: &(Mutex<u64>, Condvar), seen_gen: &mut u64, dur: Duration) -> bool {
    if dur.is_zero() {
        return false;
    }
    if let Ok(guard) = wake.0.lock() {
        if *guard != *seen_gen {
            *seen_gen = *guard;
            return true;
        }
        if let Ok((new_guard, _)) = wake.1.wait_timeout(guard, dur) {
            if *new_guard != *seen_gen {
                *seen_gen = *new_guard;
                return true;
            }
        }
    } else {
        thread::sleep(dur);
    }
    false
}

/// WGC 冷启瞬态重试退避（0.5s → 1s → 2s → 3s → 5s）：专门覆盖副会话刚登录/代理刚热升级时 WinRT 图形采集服务尚未就绪的 0x80080005。
pub fn compute_wgc_retry_backoff(attempt: u32) -> Duration {
    match attempt {
        0 => Duration::from_millis(500),
        1 => Duration::from_secs(1),
        2 => Duration::from_secs(2),
        3 => Duration::from_secs(3),
        _ => Duration::from_secs(5),
    }
}

/// 解析 `ctrl_name|shared_tex_name` 载荷。
pub fn parse_start_payload(payload: &str) -> Result<(String, String), String> {
    let mut parts = payload.splitn(2, '|');
    let ctrl = parts.next().unwrap_or("").trim();
    let tex = parts.next().unwrap_or("").trim();
    if ctrl.is_empty() || tex.is_empty() {
        return Err("缺少显存直传参数（期望 <ctrl_name>|<shared_tex_name>）".to_string());
    }
    Ok((ctrl.to_string(), tex.to_string()))
}

pub fn start_publisher(payload: String, target_fps: u32) -> Result<String, String> {
    let (ctrl_name, initial_tex_name) = parse_start_payload(&payload)?;
    stop_publisher();

    let ctrl = DirectGpuControlBlock::open(&ctrl_name)?;
    let fps = target_fps.clamp(1, 60);
    let default_frame_interval = Duration::from_millis((1000 / fps) as u64);

    let stop = Arc::new(AtomicBool::new(false));
    let wake = Arc::new((Mutex::new(0u64), Condvar::new()));
    let frames = Arc::new(AtomicU64::new(0));
    let paused_ticks = Arc::new(AtomicU64::new(0));
    let wgc_retries = Arc::new(AtomicU64::new(0));
    let is_paused = Arc::new(AtomicBool::new(false));
    let current_fps_cap = Arc::new(AtomicU32::new(fps));
    let adapter_name = Arc::new(Mutex::new(String::new()));
    let adapter_luid = Arc::new(AtomicU64::new(0));
    let gpu_shared_active = Arc::new(AtomicBool::new(false));
    let fatal_error = Arc::new(AtomicBool::new(false));
    let last_error = Arc::new(Mutex::new(String::new()));
    let shared_tex_name = Arc::new(Mutex::new(initial_tex_name.clone()));
    let rebind = Arc::new(RebindChannel::new());

    let stop_bg = Arc::clone(&stop);
    let wake_bg = Arc::clone(&wake);
    let frames_bg = Arc::clone(&frames);
    let paused_ticks_bg = Arc::clone(&paused_ticks);
    let wgc_retries_bg = Arc::clone(&wgc_retries);
    let is_paused_bg = Arc::clone(&is_paused);
    let fps_cap_bg = Arc::clone(&current_fps_cap);
    let adapter_name_bg = Arc::clone(&adapter_name);
    let adapter_luid_bg = Arc::clone(&adapter_luid);
    let gpu_shared_bg = Arc::clone(&gpu_shared_active);
    let fatal_bg = Arc::clone(&fatal_error);
    let err_bg = Arc::clone(&last_error);
    let tex_name_bg = Arc::clone(&shared_tex_name);
    let rebind_bg = Arc::clone(&rebind);

    let worker = thread::spawn(move || {
        const MAX_WGC_COLD_RETRIES: u32 = 8;

        ctrl.set_online(true, 0);
        let mut wgc: Option<WgcCapturer> = None;
        let mut wgc_attempts: u32 = 0;
        let mut wgc_retry_after = Instant::now();
        let mut last_hb = Instant::now();
        let mut seen_wake_gen: u64 = 0;
        let mut current_tex_name = initial_tex_name;

        while !stop_bg.load(Ordering::Relaxed) {
            let loop_start = Instant::now();

            // 1. 优先响应主控下发的换绑纹理 / 重建 WGC 命令。
            if let Ok(mut st) = rebind_bg.state.lock() {
                if let Some(cmd) = st.0.take() {
                    let res = match cmd {
                        GpuCmd::Rebind(new_name) => {
                            current_tex_name = new_name.clone();
                            if let Ok(mut tn) = tex_name_bg.lock() {
                                *tn = new_name.clone();
                            }
                            if presentation_adapter_luid(&new_name).is_some_and(|luid| {
                                wgc.as_ref().is_some_and(|capturer| capturer.adapter_luid() != luid)
                            }) {
                                wgc = None;
                                wgc_attempts = 0;
                                wgc_retry_after = Instant::now();
                                gpu_shared_bg.store(false, Ordering::Relaxed);
                                ctrl.set_producer_flags(0);
                            }
                            if let Some(capturer) = wgc.as_mut() {
                                match capturer.attach_shared_texture(&new_name) {
                                    Ok(msg) => {
                                        gpu_shared_bg.store(true, Ordering::Relaxed);
                                        fatal_bg.store(false, Ordering::Relaxed);
                                        if let Ok(mut e) = err_bg.lock() {
                                            e.clear();
                                        }
                                        if capturer.reblit_last_gpu_to_shared() {
                                            let _ = ctrl.publish_seq(FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE);
                                            frames_bg.fetch_add(1, Ordering::Relaxed);
                                        } else {
                                            ctrl.set_producer_flags(FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE);
                                        }
                                        Ok(msg)
                                    }
                                    Err(err) => {
                                        gpu_shared_bg.store(false, Ordering::Relaxed);
                                        fatal_bg.store(true, Ordering::Relaxed);
                                        ctrl.set_producer_flags(FLAG_WGC_ACTIVE | FLAG_GPU_FATAL_ERROR);
                                        if let Ok(mut e) = err_bg.lock() {
                                            *e = err.clone();
                                        }
                                        Err(err)
                                    }
                                }
                            } else {
                                fatal_bg.store(false, Ordering::Relaxed);
                                Ok(format!("已更新待挂载显存纹理名 {new_name}（等待 WGC 就绪）"))
                            }
                        }
                        GpuCmd::ResetWgc => {
                            // 主动销毁绑定到旧显示拓扑（如 RDP 重连前黑屏表面）的 WgcCapturer，下一拍立即重建并重挂当前共享纹理。
                            wgc = None;
                            gpu_shared_bg.store(false, Ordering::Relaxed);
                            fatal_bg.store(false, Ordering::Relaxed);
                            wgc_attempts = 0;
                            wgc_retry_after = Instant::now();
                            ctrl.set_producer_flags(0);
                            if let Ok(mut e) = err_bg.lock() {
                                e.clear();
                            }
                            Ok("已重建 WGC 采集器并重新绑定当前显示拓扑".to_string())
                        }
                    };
                    st.1 = Some(res);
                    rebind_bg.done.notify_all();
                }
            }

            // 2. 初始化 WGC 并挂载跨会话显存纹理（绝不降级 DD/GDI；瞬态冷启报错自动重试 WGC）。
            if wgc.is_none() && !fatal_bg.load(Ordering::Relaxed) && Instant::now() >= wgc_retry_after {
                match WgcCapturer::new(Arc::clone(&wake_bg), presentation_adapter_luid(&current_tex_name)) {
                    Ok(mut inst) => {
                        if let Ok(mut an) = adapter_name_bg.lock() {
                            *an = inst.adapter_name().to_string();
                        }
                        adapter_luid_bg.store(inst.adapter_luid() as u64, Ordering::Relaxed);
                        match inst.attach_shared_texture(&current_tex_name) {
                            Ok(_) => {
                                gpu_shared_bg.store(true, Ordering::Relaxed);
                                fatal_bg.store(false, Ordering::Relaxed);
                                if let Ok(mut e) = err_bg.lock() {
                                    e.clear();
                                }
                                ctrl.set_online(true, FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE);
                                wgc = Some(inst);
                            }
                            Err(err) => {
                                gpu_shared_bg.store(false, Ordering::Relaxed);
                                fatal_bg.store(true, Ordering::Relaxed);
                                ctrl.set_online(true, FLAG_WGC_ACTIVE | FLAG_GPU_FATAL_ERROR);
                                if let Ok(mut e) = err_bg.lock() {
                                    *e = err;
                                }
                                // 仍保留 WGC 实例，以便后续 rebind 命令时无需重建 WGC。
                                wgc = Some(inst);
                            }
                        }
                    }
                    Err(wgc_err) => {
                        wgc_retries_bg.fetch_add(1, Ordering::Relaxed);
                        if let Ok(mut e) = err_bg.lock() {
                            *e = format!("WGC 初始化失败（第 {} 次）：{wgc_err}", wgc_attempts + 1);
                        }
                        if wgc_attempts + 1 >= MAX_WGC_COLD_RETRIES {
                            fatal_bg.store(true, Ordering::Relaxed);
                            ctrl.set_online(true, FLAG_GPU_FATAL_ERROR);
                        } else {
                            wgc_retry_after = Instant::now() + compute_wgc_retry_backoff(wgc_attempts);
                            wgc_attempts += 1;
                        }
                    }
                }
            }

            // 3. 后台无可见预览视图时进入零拷贝休眠（CPU/GPU 占用归零，仅维持心跳）。
            let (managed, preview_active, fps_cap) = ctrl.read_consumer_ctrl();
            let warmed_up = ctrl.published_seq() >= 2;
            let should_pause = managed && !preview_active && warmed_up;
            if should_pause {
                if !is_paused_bg.swap(true, Ordering::Relaxed) {
                    let base = if gpu_shared_bg.load(Ordering::Relaxed) {
                        FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE
                    } else if fatal_bg.load(Ordering::Relaxed) {
                        FLAG_GPU_FATAL_ERROR
                    } else {
                        0
                    };
                    ctrl.set_producer_flags(base | FLAG_PRODUCER_PAUSED);
                }
                paused_ticks_bg.fetch_add(1, Ordering::Relaxed);
                if last_hb.elapsed() >= Duration::from_millis(450) {
                    ctrl.write_heartbeat();
                    last_hb = Instant::now();
                }
                let _ = wait_or_wake(&wake_bg, &mut seen_wake_gen, Duration::from_millis(25));
                continue;
            } else if is_paused_bg.swap(false, Ordering::Relaxed) {
                let base = if gpu_shared_bg.load(Ordering::Relaxed) {
                    FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE
                } else if fatal_bg.load(Ordering::Relaxed) {
                    FLAG_GPU_FATAL_ERROR
                } else {
                    0
                };
                ctrl.set_producer_flags(base);
            }

            let effective_fps = if managed && fps_cap > 0 {
                fps_cap.clamp(1, 60)
            } else {
                fps
            };
            fps_cap_bg.store(effective_fps, Ordering::Relaxed);
            let frame_interval = if effective_fps >= 60 {
                // 60fps 档直接由 WGC FrameArrived 跟随副会话 DWM VSync 1:1 驱动，避免额外 16ms 截断睡眠。
                Duration::ZERO
            } else if effective_fps == fps {
                default_frame_interval
            } else {
                Duration::from_millis((1000 / effective_fps) as u64)
            };

            // 4. 纯 GPU 零拷贝采集推帧（WGC Texture → Shared Texture）。
            if let Some(capturer) = wgc.as_mut() {
                if capturer.is_gpu_shared_attached() {
                    match capturer.capture_latest_to_shared_gpu() {
                        Ok(WgcCaptureStatus::FramePublished(_)) => {
                            let _ = ctrl.publish_seq(FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE);
                            frames_bg.fetch_add(1, Ordering::Relaxed);
                            last_hb = Instant::now();
                            let elapsed = loop_start.elapsed();
                            if elapsed < frame_interval {
                                let _ = wait_or_wake(&wake_bg, &mut seen_wake_gen, frame_interval - elapsed);
                            }
                            continue;
                        }
                        Ok(WgcCaptureStatus::NoNewFrame) => {
                            if last_hb.elapsed() >= Duration::from_millis(450) {
                                ctrl.write_heartbeat();
                                last_hb = Instant::now();
                            }
                            let _ = wait_or_wake(&wake_bg, &mut seen_wake_gen, Duration::from_millis(16));
                            continue;
                        }
                        Err(err) => {
                            gpu_shared_bg.store(false, Ordering::Relaxed);
                            if let Ok(mut e) = err_bg.lock() {
                                *e = err;
                            }
                            wgc = None;
                            wgc_retry_after = Instant::now() + Duration::from_secs(1);
                            ctrl.set_producer_flags(0);
                            continue;
                        }
                    }
                }
            }

            if last_hb.elapsed() >= Duration::from_millis(450) {
                ctrl.write_heartbeat();
                last_hb = Instant::now();
            }
            let _ = wait_or_wake(&wake_bg, &mut seen_wake_gen, Duration::from_millis(50));
        }

        ctrl.set_online(false, 0);
    });

    if let Ok(mut guard) = publisher_slot().lock() {
        *guard = Some(ActiveGpuPublisher {
            ctrl_name: ctrl_name.clone(),
            shared_tex_name,
            stop,
            wake,
            frames,
            paused_ticks,
            wgc_retries,
            is_paused,
            current_fps_cap,
            adapter_name,
            adapter_luid,
            gpu_shared_active,
            fatal_error,
            last_error,
            rebind,
            worker: Some(worker),
        });
    }

    Ok(format!("纯显存直传推流已启动：{ctrl_name} ({fps} fps)"))
}

fn send_gpu_cmd(cmd: GpuCmd, timeout_msg: &str) -> Result<String, String> {
    let (rebind, wake) = {
        let guard = publisher_slot().lock().map_err(|_| "gpu publisher 锁异常".to_string())?;
        let p = guard.as_ref().ok_or_else(|| "纯显存直传推流尚未启动".to_string())?;
        (Arc::clone(&p.rebind), Arc::clone(&p.wake))
    };

    let mut st = rebind.state.lock().map_err(|_| "rebind 锁异常".to_string())?;
    st.0 = Some(cmd);
    st.1 = None;
    if let Ok(mut gen) = wake.0.lock() {
        *gen = gen.wrapping_add(1);
        wake.1.notify_all();
    }
    let deadline = Instant::now() + Duration::from_millis(2500);
    while st.1.is_none() {
        let rem = deadline.saturating_duration_since(Instant::now());
        if rem.is_zero() {
            st.0 = None;
            return Err(timeout_msg.to_string());
        }
        let (new_st, _) = rebind
            .done
            .wait_timeout(st, rem)
            .map_err(|_| "rebind 等待异常".to_string())?;
        st = new_st;
    }
    st.1.take().unwrap_or_else(|| Err("空结果".to_string()))
}

pub fn rebind_shared_texture(new_shared_tex_name: String) -> Result<String, String> {
    let trimmed = new_shared_tex_name.trim().to_string();
    if trimmed.is_empty() {
        return Err("共享纹理名为空".to_string());
    }
    send_gpu_cmd(GpuCmd::Rebind(trimmed), "显存共享纹理换绑超时（WGC 工作线程未响应）")
}

pub fn reset_wgc() -> Result<String, String> {
    send_gpu_cmd(GpuCmd::ResetWgc, "重建 WGC 采集器超时（WGC 工作线程未响应）")
}

pub fn stop_publisher() {
    let old = publisher_slot().lock().ok().and_then(|mut g| g.take());
    if let Some(mut active) = old {
        active.stop.store(true, Ordering::Relaxed);
        if let Ok(mut gen) = active.wake.0.lock() {
            *gen = gen.wrapping_add(1);
            active.wake.1.notify_all();
        }
        if let Some(handle) = active.worker.take() {
            let _ = handle.join();
        }
    }
}

pub fn publisher_status_json() -> String {
    let Ok(guard) = publisher_slot().lock() else {
        return "{\"active\":false}".to_string();
    };
    let Some(p) = guard.as_ref() else {
        return "{\"active\":false}".to_string();
    };
    let adapter = p.adapter_name.lock().map(|g| g.clone()).unwrap_or_default();
    let tex = p.shared_tex_name.lock().map(|g| g.clone()).unwrap_or_default();
    let err = p.last_error.lock().map(|g| g.clone()).unwrap_or_default();
    serde_json::json!({
        "active": true,
        "mode": "direct_gpu",
        "control": p.ctrl_name,
        "sharedTexture": tex,
        "frames": p.frames.load(Ordering::Relaxed),
        "pausedTicks": p.paused_ticks.load(Ordering::Relaxed),
        "paused": p.is_paused.load(Ordering::Relaxed),
        "fpsCap": p.current_fps_cap.load(Ordering::Relaxed),
        "wgcRetries": p.wgc_retries.load(Ordering::Relaxed),
        "adapter": adapter,
        "adapterLuid": p.adapter_luid.load(Ordering::Relaxed) as i64,
        "gpuShared": p.gpu_shared_active.load(Ordering::Relaxed),
        "fatal": p.fatal_error.load(Ordering::Relaxed),
        "lastError": err,
    })
    .to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn gpu_control_block_roundtrip_and_flags_isolation() {
        let name = format!("Local\\YomoriGpuCtrlUnitTest_{}", std::process::id());
        let owner = DirectGpuControlBlock::create_local(&name, 1920, 1080).expect("create ctrl");
        let producer = DirectGpuControlBlock::open(&name).expect("open ctrl");

        owner.set_consumer_control(true, 15);
        producer.set_online(true, FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE);
        let seq = producer.publish_seq(FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE);
        assert_eq!(seq, 1);

        let (managed, active, fps) = producer.read_consumer_ctrl();
        assert!(managed);
        assert!(active);
        assert_eq!(fps, 15);

        owner.set_consumer_control(false, 60);
        let (managed2, active2, fps2) = producer.read_consumer_ctrl();
        assert!(managed2);
        assert!(!active2);
        assert_eq!(fps2, 60);
        assert_eq!(
            owner.header().flags.load(Ordering::Acquire) & PRODUCER_FLAG_MASK,
            FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE
        );
    }

    #[test]
    fn parse_start_payload_validates_both_segments() {
        assert!(parse_start_payload("").is_err());
        assert!(parse_start_payload("only_ctrl").is_err());
        let (c, t) = parse_start_payload("Global\\Ctrl|Global\\Tex_g1").unwrap();
        assert_eq!(c, "Global\\Ctrl");
        assert_eq!(t, "Global\\Tex_g1");
    }
}
