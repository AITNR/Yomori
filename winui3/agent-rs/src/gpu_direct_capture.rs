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
use crate::log::AgentLog;
use crate::wgc_capture::{
    presentation_adapter_luid, query_primary_monitor_info, FramePoolResults, WgcCaptureStatus,
    MonitorProbeFailure, WgcCapturer, WgcLifecycleReporter, WgcNativeCode, WgcReporter,
    WinRtApartment,
};
use std::collections::BTreeMap;
use std::ffi::c_void;
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicI64, AtomicU32, AtomicU64, Ordering};
use std::sync::mpsc::{self, RecvTimeoutError, Sender};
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
pub const FLAG_GPU_RECOVERING: u32 = 1 << 6;
pub const FLAG_GPU_REBIND_REQUIRED: u32 = 1 << 7;
pub const FLAG_GPU_DESKTOP_WAITING: u32 = 1 << 8;
pub const FLAG_GPU_SECURE_DESKTOP: u32 = 1 << 9;

const WRITE_TIMEOUT: &str = "GPU 共享纹理写入超时";
const WAITING_FOR_REBIND: u32 = FLAG_GPU_RECOVERING | FLAG_GPU_REBIND_REQUIRED;

fn waiting_flags_for_state(state: &str) -> u32 {
    match state {
        "waiting_desktop" | "waiting_unlock" => FLAG_GPU_DESKTOP_WAITING | FLAG_GPU_SECURE_DESKTOP,
        "waiting_monitor_size"
        | "waiting_shell"
        | "settling"
        | "rebuilding_monitor_changed"
        | "rebuilding_after_error"
        | "resetting_wgc" => FLAG_GPU_DESKTOP_WAITING,
        _ => 0,
    }
}

fn publisher_flags(shared: bool, fatal: bool, recovery: u32, waiting: u32) -> u32 {
    if fatal {
        return FLAG_GPU_FATAL_ERROR | recovery;
    }
    if shared && recovery == 0 {
        return FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE;
    }
    recovery | waiting
}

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

const DESKTOP_READOBJECTS: u32 = 0x0001;
const UOI_NAME: i32 = 2;
const PROCESS_QUERY_LIMITED_INFORMATION: u32 = 0x1000;
const DESKTOP_SETTLE_DELAY: Duration = Duration::from_millis(800);
const SHELL_WAIT_MAX: Duration = Duration::from_secs(6);
const MONITOR_SIZE_WAIT_MAX: Duration = Duration::from_secs(8);
const DESKTOP_POLL_INTERVAL: Duration = Duration::from_millis(400);

#[link(name = "user32")]
extern "system" {
    fn OpenInputDesktop(dw_flags: u32, f_inherit: i32, dw_desired_access: u32) -> isize;
    fn CloseDesktop(h_desktop: isize) -> i32;
    fn GetUserObjectInformationW(
        h_obj: isize,
        n_index: i32,
        pv_info: *mut c_void,
        n_length: u32,
        lpn_length_needed: *mut u32,
    ) -> i32;
    fn FindWindowW(lp_class_name: *const u16, lp_window_name: *const u16) -> isize;
    fn GetForegroundWindow() -> isize;
    fn GetWindowThreadProcessId(hwnd: isize, lpdw_process_id: *mut u32) -> u32;
}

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
    fn OpenProcess(desired_access: u32, inherit_handle: i32, process_id: u32) -> isize;
    fn QueryFullProcessImageNameW(
        h_process: isize,
        dw_flags: u32,
        lp_exe_name: *mut u16,
        lpdw_size: *mut u32,
    ) -> i32;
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

#[derive(Debug)]
struct DesktopProbeError {
    api: &'static str,
    code: u32,
}

impl DesktopProbeError {
    fn diagnostic_reason(&self) -> String {
        format!("input_desktop=unknown api={} win32={}", self.api, self.code)
    }
}

fn query_input_desktop_name(observe: &mut impl FnMut(&'static str, Option<u32>)) -> Result<String, DesktopProbeError> {
    let hdesk = unsafe { OpenInputDesktop(0, 0, DESKTOP_READOBJECTS) };
    if hdesk == 0 {
        let code = unsafe { GetLastError() };
        observe("desktop_probe_open_input", Some(code));
        return Err(DesktopProbeError {
            api: "OpenInputDesktop",
            code,
        });
    }
    let mut buf = [0u16; 128];
    let mut needed: u32 = 0;
    let ok = unsafe {
        GetUserObjectInformationW(
            hdesk,
            UOI_NAME,
            buf.as_mut_ptr() as *mut c_void,
            (buf.len() * std::mem::size_of::<u16>()) as u32,
            &mut needed,
        )
    };
    let error = (ok == 0).then(|| DesktopProbeError {
        api: "GetUserObjectInformationW(UOI_NAME)",
        code: unsafe { GetLastError() },
    });
    let close_error = (unsafe { CloseDesktop(hdesk) } == 0).then(|| unsafe { GetLastError() });
    observe("desktop_probe_open_input", None);
    observe("desktop_probe_read_name", error.as_ref().map(|error| error.code));
    observe("desktop_probe_close_input", close_error);
    if let Some(error) = error {
        return Err(error);
    }
    let nul = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
    Ok(String::from_utf16_lossy(&buf[..nul]))
}

fn is_default_input_desktop(desktop: &Result<String, DesktopProbeError>) -> bool {
    matches!(desktop, Ok(name) if name.eq_ignore_ascii_case("Default"))
}

pub(crate) fn interactive_desktop(mut failed: impl FnMut(&'static str, u32)) -> bool {
    let mut observe = |stage, error| {
        if let Some(code) = error { failed(stage, code); }
    };
    is_default_input_desktop(&query_input_desktop_name(&mut observe))
        && lock_or_logon_foreground(&mut observe).is_none()
}

pub(crate) fn trace_desktop_probe(log: &AgentLog, request: &str, stage: &'static str, code: u32, elapsed_ms: u64) {
    log.trace(&format!("agent_{stage}"), request, 0, i64::from(code), elapsed_ms);
}

/// Windows 10/11 的锁屏 `LockApp.exe` 运行在 `WinSta0\Default` 而非 `Winlogon`；
/// 检查前台窗口进程名以拦截锁屏/登录过渡态，避免 WGC 绑死到锁屏表面。
fn lock_or_logon_foreground(observe: &mut impl FnMut(&'static str, Option<u32>)) -> Option<&'static str> {
    let hwnd = unsafe { GetForegroundWindow() };
    if hwnd == 0 {
        return None;
    }
    let mut pid: u32 = 0;
    let thread = unsafe { GetWindowThreadProcessId(hwnd, &mut pid) };
    if thread == 0 || pid == 0 {
        let code = if thread == 0 { unsafe { GetLastError() } } else { 0 };
        observe("desktop_probe_foreground_owner", Some(code));
        return None;
    }
    observe("desktop_probe_foreground_owner", None);
    let hproc = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if hproc == 0 {
        let code = unsafe { GetLastError() };
        observe("desktop_probe_foreground_open", Some(code));
        return None;
    }
    let mut buf = [0u16; 512];
    let mut len: u32 = buf.len() as u32;
    let ok = unsafe { QueryFullProcessImageNameW(hproc, 0, buf.as_mut_ptr(), &mut len) };
    let image_error = if ok == 0 { Some(unsafe { GetLastError() }) }
        else if len == 0 || len as usize > buf.len() { Some(0) } else { None };
    let close_error = (unsafe { CloseHandle(hproc) } == 0).then(|| unsafe { GetLastError() });
    observe("desktop_probe_foreground_open", None);
    observe("desktop_probe_foreground_image", image_error);
    observe("desktop_probe_foreground_close", close_error);
    if image_error.is_some() {
        return None;
    }
    let path = String::from_utf16_lossy(&buf[..len as usize]);
    let file_name = path.rsplit(['\\', '/']).next().unwrap_or("");
    ["LockApp.exe", "LogonUI.exe", "CredentialUIBroker.exe"]
        .into_iter()
        .find(|name| file_name.eq_ignore_ascii_case(name))
}

fn desktop_invalidation(
    desktop: &Result<String, DesktopProbeError>,
    lock_process: Option<&str>,
    bound_monitor: isize,
    current_monitor: Option<(isize, u32, u32)>,
) -> Option<(&'static str, String)> {
    match desktop {
        Err(error) => Some((
            "waiting_desktop",
            error.diagnostic_reason(),
        )),
        Ok(name) if !name.eq_ignore_ascii_case("Default") => {
            let kind = ["Winlogon", "Disconnect", "Screen-saver"]
                .into_iter()
                .find(|known| name.eq_ignore_ascii_case(known))
                .unwrap_or("non_default");
            Some(("waiting_desktop", format!("input_desktop={kind}")))
        }
        Ok(_) => {
            if let Some(process) = lock_process {
                return Some((
                    "waiting_unlock",
                    format!("input_desktop=Default foreground={process}"),
                ));
            }
            let (hmon, width, height) = current_monitor?;
            (hmon != 0 && hmon != bound_monitor).then(|| {
                ("rebuilding_monitor_changed", format!(
                    "bound_monitor=0x{bound_monitor:X} current_monitor=0x{hmon:X} current_size={width}x{height}"
                ))
            })
        }
    }
}

pub fn has_desktop_shell() -> bool {
    let class_name = to_wide("Shell_TrayWnd");
    unsafe { FindWindowW(class_name.as_ptr(), std::ptr::null()) != 0 }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DesktopReadiness {
    WaitingDesktop,
    WaitingUnlock,
    WaitingMonitorSize,
    WaitingShell,
    Settling,
    Ready,
}

impl DesktopReadiness {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::WaitingDesktop => "waiting_desktop",
            Self::WaitingUnlock => "waiting_unlock",
            Self::WaitingMonitorSize => "waiting_monitor_size",
            Self::WaitingShell => "waiting_shell",
            Self::Settling => "settling",
            Self::Ready => "ready",
        }
    }
}

/// 增强交互桌面就绪门控：
/// 1. 等待输入桌面为 `"Default"` 且主显示器存在；
/// 2. 拦截 Windows 10/11 运行在 Default 桌面内的 `LockApp.exe` / `LogonUI.exe`；
/// 3. 等待主显示器物理分辨率切到目标 `width×height`（超时 `MONITOR_SIZE_WAIT_MAX` 放行以兼容特殊缩放）；
/// 4. 等待 `Shell_TrayWnd`（超时 `SHELL_WAIT_MAX` 兼容无外壳会话）；
/// 5. 全部满足后稳定 `DESKTOP_SETTLE_DELAY`（800ms）再初始化 WGC。
pub struct DesktopReadyGate {
    default_since: Option<Instant>,
    ready_since: Option<Instant>,
}

impl DesktopReadyGate {
    pub fn new() -> Self {
        Self {
            default_since: None,
            ready_since: None,
        }
    }

    pub fn reset(&mut self) {
        self.default_since = None;
        self.ready_since = None;
    }

    pub fn evaluate(
        &mut self,
        now: Instant,
        is_default_desktop: bool,
        is_lock_foreground: bool,
        has_shell: bool,
        monitor_size: Option<(u32, u32)>,
        target_size: (u32, u32),
    ) -> DesktopReadiness {
        let Some((mon_w, mon_h)) = monitor_size else {
            self.reset();
            return DesktopReadiness::WaitingDesktop;
        };
        if !is_default_desktop {
            self.reset();
            return DesktopReadiness::WaitingDesktop;
        }
        if is_lock_foreground {
            self.reset();
            return DesktopReadiness::WaitingUnlock;
        }
        let default_since = *self.default_since.get_or_insert(now);
        let size_matches = target_size.0 == 0
            || target_size.1 == 0
            || (mon_w == target_size.0 && mon_h == target_size.1)
            || now.saturating_duration_since(default_since) >= MONITOR_SIZE_WAIT_MAX;
        if !size_matches {
            self.ready_since = None;
            return DesktopReadiness::WaitingMonitorSize;
        }
        let shell_ready = has_shell || now.saturating_duration_since(default_since) >= SHELL_WAIT_MAX;
        if !shell_ready {
            self.ready_since = None;
            return DesktopReadiness::WaitingShell;
        }
        let ready_since = *self.ready_since.get_or_insert(now);
        if now.saturating_duration_since(ready_since) < DESKTOP_SETTLE_DELAY {
            return DesktopReadiness::Settling;
        }
        DesktopReadiness::Ready
    }
}

pub struct DirectGpuControlBlock {
    handle: isize,
    base: *mut u8,
    diagnostics: Option<(Arc<AgentLog>, String)>,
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
        Ok(Self { handle, base, diagnostics: None })
    }

    fn open(name: &str, diagnostics: Option<(Arc<AgentLog>, String)>) -> Result<Self, String> {
        let wide = to_wide(name);
        let mut control = Self { handle: 0, base: std::ptr::null_mut(), diagnostics };
        control.handle = unsafe { OpenFileMappingW(FILE_MAP_READ_WRITE, 0, wide.as_ptr()) };
        if control.handle == 0 {
            let code = unsafe { GetLastError() };
            control.report("agent_gpu_control_open", code);
            return Err(format!("OpenFileMappingW 失败：err={code}"));
        }
        control.base = unsafe { MapViewOfFile(control.handle, FILE_MAP_READ_WRITE, 0, 0, GPU_CTRL_BYTES) };
        if control.base.is_null() {
            let code = unsafe { GetLastError() };
            control.report("agent_gpu_control_map", code);
            return Err(format!("MapViewOfFile 失败：err={code}"));
        }
        let hdr = control.header();
        if hdr.magic != GPU_CTRL_MAGIC || hdr.version != GPU_CTRL_VERSION {
            if hdr.magic != GPU_CTRL_MAGIC { control.report("agent_gpu_control_magic", hdr.magic); }
            if hdr.version != GPU_CTRL_VERSION { control.report("agent_gpu_control_version", hdr.version); }
            return Err(format!("显存直传控制块魔数/版本不匹配：magic=0x{:08X} ver={}", hdr.magic, hdr.version));
        }
        Ok(control)
    }

    fn report(&self, stage: &'static str, code: u32) {
        if let Some((log, request)) = &self.diagnostics {
            log.trace(stage, request, 0, i64::from(code), 0);
        }
    }

    #[inline]
    fn header(&self) -> &DirectGpuControlHeader {
        unsafe { &*(self.base as *const DirectGpuControlHeader) }
    }

    pub fn dimensions(&self) -> (u32, u32) {
        let hdr = self.header();
        (hdr.width, hdr.height)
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
            if !self.base.is_null() && UnmapViewOfFile(self.base) == 0 {
                let code = GetLastError();
                self.report("agent_gpu_control_unmap", code);
            }
            if self.handle != 0 && CloseHandle(self.handle) == 0 {
                let code = GetLastError();
                self.report("agent_gpu_control_close", code);
            }
        }
    }
}

enum GpuCmd {
    Rebind(String),
    ResetWgc,
}

impl GpuCmd {
    fn kind(&self) -> i32 {
        match self {
            Self::Rebind(_) => 1,
            Self::ResetWgc => 2,
        }
    }
}

struct GpuCommandTrace<'a> {
    log: &'a AgentLog,
    id: &'a str,
    kind: i32,
    started: Instant,
}

impl GpuCommandTrace<'_> {
    fn record(&self, stage: &'static str, value: i64) {
        self.log.trace(stage, self.id, self.kind, value, self.started.elapsed().as_millis() as u64);
    }
}

struct RebindRequest {
    cmd: GpuCmd,
    reply: Sender<Result<String, String>>,
    id: String,
    started: Instant,
}

#[derive(Default)]
struct RebindChannel {
    caller: Mutex<()>,
    pending: Mutex<Option<RebindRequest>>,
}

struct CaptureFailure {
    stage: &'static str,
    reason: String,
    repeated: u64,
}

fn monitor_failure_stage(failure: MonitorProbeFailure) -> &'static str {
    match failure {
        MonitorProbeFailure::NoMonitor => "monitor_probe_missing",
        MonitorProbeFailure::QueryFailed(_) => "monitor_probe_get_info",
        MonitorProbeFailure::InvalidSize => "monitor_probe_invalid_size",
    }
}

fn report_monitor_failure(failure: MonitorProbeFailure, repeated: u64, report: impl FnOnce(&str)) {
    let stage = monitor_failure_stage(failure);
    let mut fields = format!("stage={stage}");
    if let MonitorProbeFailure::QueryFailed(code) = failure {
        if code != 0 { fields.push_str(&format!(" win32={code}")); }
    }
    if repeated != 0 { fields.push_str(&format!(" repeated={repeated}")); }
    report(&fields);
}

fn track_monitor_probe(
    previous: Option<(MonitorProbeFailure, u64)>,
    current: Option<MonitorProbeFailure>,
    mut report: impl FnMut(&str),
) -> Option<(MonitorProbeFailure, u64)> {
    if let Some((failure, repeated)) = previous {
        if current == Some(failure) { return Some((failure, repeated.saturating_add(1))); }
        if repeated != 0 { report_monitor_failure(failure, repeated, &mut report); }
        if current.is_none() {
            report(&format!("stage=monitor_probe_recovered after={}", monitor_failure_stage(failure)));
        }
    }
    current.map(|failure| {
        report_monitor_failure(failure, 0, &mut report);
        (failure, 0)
    })
}

fn track_desktop_api(
    failures: &mut BTreeMap<&'static str, (u32, u64)>,
    stage: &'static str,
    error: Option<u32>,
    mut report: impl FnMut(&str),
) {
    if let Some((code, repeated)) = failures.get_mut(stage) {
        if error == Some(*code) {
            *repeated = repeated.saturating_add(1);
            return;
        }
    }
    if let Some((code, repeated)) = failures.remove(stage) {
        if repeated != 0 { report(&format!("stage={stage} win32={code} repeated={repeated}")); }
        if error.is_none() { report(&format!("stage=desktop_probe_recovered after={stage}")); }
    }
    if let Some(code) = error {
        failures.insert(stage, (code, 0));
        report(&format!("stage={stage} win32={code}"));
    }
}

struct WgcDiagnostics<'a> {
    log: &'a AgentLog,
    ctrl: &'a DirectGpuControlBlock,
    adapter_luid: &'a AtomicU64,
    context: String,
    request_id: Option<String>,
    failure: Option<CaptureFailure>,
    monitor_failure: Option<(MonitorProbeFailure, u64)>,
    desktop_api_failures: BTreeMap<&'static str, (u32, u64)>,
    content_size_error: Option<(i32, u64)>,
    recreate_error: Option<(i32, u64)>,
    frame_close_error: Option<(i32, u64)>,
}

impl<'a> WgcDiagnostics<'a> {
    fn new(
        log: &'a AgentLog,
        ctrl: &'a DirectGpuControlBlock,
        name: &str,
        adapter_luid: &'a AtomicU64,
        request_id: Option<String>,
    ) -> Self {
        let session = crate::wts::current_session_id()
            .map_or_else(|| "unknown".to_string(), |id| id.to_string());
        let (width, height) = ctrl.dimensions();
        Self {
            log,
            ctrl,
            adapter_luid,
            context: format!(
                "pid={} session={session} control={name} target={width}x{height}",
                std::process::id()
            ),
            request_id,
            failure: None,
            monitor_failure: None,
            desktop_api_failures: BTreeMap::new(),
            content_size_error: None,
            recreate_error: None,
            frame_close_error: None,
        }
    }

    fn record(&self, message: &str) {
        record_wgc_diagnostic(self.log, &self.context, self.ctrl.published_seq(),
            self.adapter_luid.load(Ordering::Relaxed), self.request_id.as_deref(), message);
    }

    fn primary_monitor(&mut self) -> Option<(isize, u32, u32)> {
        let observation = query_primary_monitor_info();
        self.monitor_failure = track_monitor_probe(self.monitor_failure, observation.failure, |message| self.record(message));
        observation.monitor
    }

    fn desktop_probe(&mut self) -> (Result<String, DesktopProbeError>, Option<&'static str>) {
        let mut failures = std::mem::take(&mut self.desktop_api_failures);
        let mut observe = |stage, code| track_desktop_api(&mut failures, stage, code, |message| self.record(message));
        let desktop = query_input_desktop_name(&mut observe);
        let lock_process = is_default_input_desktop(&desktop)
            .then(|| lock_or_logon_foreground(&mut observe)).flatten();
        self.desktop_api_failures = failures;
        (desktop, lock_process)
    }

    fn flush_desktop_repeats(&mut self) {
        for (stage, (code, repeated)) in std::mem::take(&mut self.desktop_api_failures) {
            if repeated != 0 { self.record(&format!("stage={stage} win32={code} repeated={repeated}")); }
        }
    }

    fn flush_monitor_repeats(&mut self) {
        if let Some((failure, repeated)) = self.monitor_failure.take() {
            if repeated != 0 { report_monitor_failure(failure, repeated, |message| self.record(message)); }
        }
    }

    fn failed(&mut self, stage: &'static str, reason: &str, next: &str, terminal: bool) {
        self.flush_frame_pool_repeats();
        if let Some(previous) = &mut self.failure {
            if !terminal && previous.stage == stage && previous.reason == reason {
                previous.repeated += 1;
                return;
            }
        }
        self.flush_repeats();
        self.record(&format!("stage={stage} {next} reason={reason}"));
        self.failure = Some(CaptureFailure {
            stage,
            reason: reason.to_string(),
            repeated: 0,
        });
    }

    fn flush_repeats(&mut self) {
        if let Some(previous) = &mut self.failure {
            let repeated = std::mem::take(&mut previous.repeated);
            if repeated != 0 {
                let message = format!(
                    "stage={} repeated={repeated} reason={}",
                    previous.stage, previous.reason
                );
                self.record(&message);
            }
        }
    }

    fn frame_published(&mut self) {
        self.flush_repeats();
        if let Some(previous) = self.failure.take() {
            self.record(&format!("stage=capture_resumed after={}", previous.stage));
        }
    }

    const CONTENT_SIZE: &'static str = "IDirect3D11CaptureFrame::get_ContentSize";
    const RECREATE: &'static str = "IDirect3D11CaptureFramePool::Recreate";
    const CLOSE_FRAME: &'static str = "IDirect3D11CaptureFrame::Close";

    fn frame_pool_results(&mut self, results: FramePoolResults) {
        self.content_size_error = self.frame_pool_result(
            Self::CONTENT_SIZE,
            results.content_size,
            self.content_size_error,
        );
        self.recreate_error =
            self.frame_pool_result(Self::RECREATE, results.recreate, self.recreate_error);
        if results.frame_closed && results.frame_close_errors.is_empty() {
            self.frame_close_error = self.frame_pool_result(Self::CLOSE_FRAME, Some(0), self.frame_close_error);
        }
        for hr in results.frame_close_errors {
            self.frame_close_error = self.frame_pool_result(Self::CLOSE_FRAME, Some(hr), self.frame_close_error);
        }
    }

    fn frame_pool_result(
        &self,
        api: &str,
        result: Option<i32>,
        previous: Option<(i32, u64)>,
    ) -> Option<(i32, u64)> {
        let Some(hr) = result else { return previous };
        if let Some((code, repeated)) = previous {
            if code == hr {
                return Some((code, repeated + 1));
            }
        }
        self.frame_pool_repeats(api, previous);
        (hr < 0).then(|| {
            self.record(&format!(
                "stage=frame_pool next=continue api={api} hresult=0x{:08X}",
                hr as u32
            ));
            (hr, 0)
        })
    }

    fn frame_pool_repeats(&self, api: &str, previous: Option<(i32, u64)>) {
        if let Some((hr, repeated)) = previous.filter(|(_, count)| *count != 0) {
            self.record(&format!(
                "stage=frame_pool api={api} hresult=0x{:08X} repeated={repeated}",
                hr as u32
            ));
        }
    }

    fn flush_frame_pool_repeats(&mut self) {
        let content_size = self.content_size_error.take();
        let recreate = self.recreate_error.take();
        let frame_close = self.frame_close_error.take();
        self.frame_pool_repeats(Self::CONTENT_SIZE, content_size);
        self.frame_pool_repeats(Self::RECREATE, recreate);
        self.frame_pool_repeats(Self::CLOSE_FRAME, frame_close);
    }
}

fn record_wgc_diagnostic(log: &AgentLog, context: &str, seq: u64, luid: u64, request_id: Option<&str>, message: &str) {
    let adapter = if luid == 0 { "unknown".to_string() } else { format!("0x{luid:016X}") };
    let request = request_id.map_or_else(String::new, |id| format!(" start_request={id}"));
    let line = format!("[direct-gpu] {context} seq={seq} adapter_luid={adapter}{request} {message}");
    log.diagnostic(&line.replace(['\r', '\n'], " "));
}

fn close_wgc(capture: &mut Option<WgcCapturer>, reason: &'static str) {
    if let Some(capture) = capture.take() {
        capture.shutdown(reason);
    }
}

struct ActiveGpuPublisher {
    ctrl_name: String,
    start_request: String,
    shared_tex_name: Arc<Mutex<String>>,
    stop: Arc<AtomicBool>,
    wake: Arc<(Mutex<u64>, Condvar)>,
    frames: Arc<AtomicU64>,
    paused_ticks: Arc<AtomicU64>,
    wgc_retries: Arc<AtomicU64>,
    desktop_switches: Arc<AtomicU64>,
    is_paused: Arc<AtomicBool>,
    current_fps_cap: Arc<AtomicU32>,
    adapter_name: Arc<Mutex<String>>,
    adapter_luid: Arc<AtomicU64>,
    gpu_shared_active: Arc<AtomicBool>,
    fatal_error: Arc<AtomicBool>,
    desktop_state: Arc<Mutex<String>>,
    last_error: Arc<Mutex<String>>,
    rebind: Arc<RebindChannel>,
    exports: std::sync::mpsc::SyncSender<crate::wgc_capture::export::Export>,
    log: Arc<AgentLog>,
    worker: Option<JoinHandle<()>>,
    stop_failed: bool,
}

static GPU_PUBLISHER: OnceLock<Mutex<Option<ActiveGpuPublisher>>> = OnceLock::new();

fn publisher_slot() -> &'static Mutex<Option<ActiveGpuPublisher>> {
    GPU_PUBLISHER.get_or_init(|| Mutex::new(None))
}

pub(crate) fn publisher_running() -> bool {
    publisher_slot().lock().map_or(true, |slot| slot.is_some())
}

pub(crate) fn active_adapter(request_id: &str) -> Result<i64, String> {
    let guard = publisher_slot().lock().map_err(|_| "显存发布器不可用")?;
    let p = guard.as_ref().ok_or("显存发布器尚未启动")?;
    let luid = p.adapter_luid.load(Ordering::Acquire) as i64;
    if luid == 0 || p.stop.load(Ordering::Acquire) || p.fatal_error.load(Ordering::Acquire)
        || !p.gpu_shared_active.load(Ordering::Acquire) {
        return Err("显存直传未就绪或桌面已切换".into());
    }
    let mut failures = Vec::new();
    let interactive = interactive_desktop(|stage, code| failures.push((stage, code)));
    if !interactive && !failures.is_empty() {
        let log = Arc::clone(&p.log);
        drop(guard);
        for (stage, code) in failures { trace_desktop_probe(&log, request_id, stage, code, 0); }
    }
    if interactive { Ok(luid) } else { Err("显存直传未就绪或桌面已切换".into()) }
}

pub(crate) fn export_frame(name: String, width: u32, height: u32, persistent: bool,
    request_id: &str, mut timing: Option<&mut crate::wgc_capture::export::CaptureTimes>) -> Result<crate::wgc_capture::export::Stamp, String> {
    use crate::wgc_capture::export::{measured, ticks, Export};
    let (done, result) = std::sync::mpsc::sync_channel(1);
    let started = Instant::now();
    let deadline = started + Duration::from_millis(1200);
    let (log, queued, wake_failed) = {
        let guard = publisher_slot().lock().map_err(|_| "显存发布器不可用")?;
        let p = guard.as_ref().ok_or("显存发布器已关闭")?;
        if p.stop.load(Ordering::Acquire) {
            return Err("显存发布器正在停止".into());
        }
        let queued = p.exports.try_send(Export { name, width, height, persistent, after: ticks()?, started, deadline, done,
            request_id: request_id.to_owned(), log: Arc::clone(&p.log) });
        let wake_failed = queued.is_ok() && match p.wake.0.lock() {
            Ok(mut seq) => {
                *seq = seq.wrapping_add(1);
                p.wake.1.notify_all();
                false
            }
            Err(_) => true,
        };
        (Arc::clone(&p.log), queued, wake_failed)
    };
    if let Err(error) = queued {
        let code = match error {
            mpsc::TrySendError::Full(_) => 1,
            mpsc::TrySendError::Disconnected(_) => 2,
        };
        log.trace("agent_gpu_export_queue_failed", request_id, 0, code, 0);
        return Err("显存取帧忙或已关闭".into());
    }
    if wake_failed { log.trace("agent_gpu_export_wake_failed", request_id, 0, 0, 0); }
    // The private slot is not delivered to a reader until this RPC succeeds.
    // The monitor producer exports before sending the candidate; this wait includes its copy.
    let candidate = measured(timing.as_deref_mut().map(|t| &mut t.wait), ||
        result.recv_timeout(deadline.saturating_duration_since(Instant::now())))
        .map_err(|error| {
            let code = match error {
                RecvTimeoutError::Timeout => 1,
                RecvTimeoutError::Disconnected => 2,
            };
            log.trace("agent_gpu_export_wait_failed", request_id, 0, code, started.elapsed().as_millis() as u64);
            "等待新桌面显存帧超时或连接已断开"
        })??;
    measured(timing.map(|t| &mut t.clock), || candidate.finish(deadline))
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

fn wake_publisher(wake: &(Mutex<u64>, Condvar)) -> bool {
    let Ok(mut generation) = wake.0.lock() else { return false };
    *generation = generation.wrapping_add(1);
    wake.1.notify_all();
    true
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

pub fn start_publisher(payload: String, target_fps: u32, log: Arc<AgentLog>, request_id: &str, replace: bool) -> Result<String, String> {
    let (ctrl_name, initial_tex_name) = parse_start_payload(&payload).map_err(|error| {
        log.trace("agent_gpu_start_invalid_payload", request_id, 0, 0, 0);
        error
    })?;
    // Workspace views may acquire only an empty slot. The locked check below also covers concurrent starts.
    if replace {
        stop_matching_publisher("", &log, Some(request_id))?;
    } else if publisher_running() {
        return Err("此桌面已有显存发布器，未替换现有订阅".to_string());
    }

    let ctrl = Arc::new(DirectGpuControlBlock::open(&ctrl_name, Some((Arc::clone(&log), request_id.to_owned())))?);
    let fps = target_fps.clamp(1, 60);
    let default_frame_interval = Duration::from_millis((1000 / fps) as u64);

    let stop = Arc::new(AtomicBool::new(false));
    let wake = Arc::new((Mutex::new(0u64), Condvar::new()));
    let frames = Arc::new(AtomicU64::new(0));
    let paused_ticks = Arc::new(AtomicU64::new(0));
    let wgc_retries = Arc::new(AtomicU64::new(0));
    let desktop_switches = Arc::new(AtomicU64::new(0));
    let is_paused = Arc::new(AtomicBool::new(false));
    let current_fps_cap = Arc::new(AtomicU32::new(fps));
    let adapter_name = Arc::new(Mutex::new(String::new()));
    let adapter_luid = Arc::new(AtomicU64::new(0));
    let gpu_shared_active = Arc::new(AtomicBool::new(false));
    let fatal_error = Arc::new(AtomicBool::new(false));
    let desktop_state = Arc::new(Mutex::new("waiting_desktop".to_string()));
    let last_error = Arc::new(Mutex::new(String::new()));
    let shared_tex_name = Arc::new(Mutex::new(initial_tex_name.clone()));
    let rebind = Arc::new(RebindChannel::default());
    let (exports, requests) = std::sync::mpsc::sync_channel::<crate::wgc_capture::export::Export>(1);

    let stop_bg = Arc::clone(&stop);
    let wake_bg = Arc::clone(&wake);
    let frames_bg = Arc::clone(&frames);
    let paused_ticks_bg = Arc::clone(&paused_ticks);
    let wgc_retries_bg = Arc::clone(&wgc_retries);
    let desktop_switches_bg = Arc::clone(&desktop_switches);
    let is_paused_bg = Arc::clone(&is_paused);
    let fps_cap_bg = Arc::clone(&current_fps_cap);
    let adapter_name_bg = Arc::clone(&adapter_name);
    let adapter_luid_bg = Arc::clone(&adapter_luid);
    let gpu_shared_bg = Arc::clone(&gpu_shared_active);
    let fatal_bg = Arc::clone(&fatal_error);
    let desktop_state_bg = Arc::clone(&desktop_state);
    let err_bg = Arc::clone(&last_error);
    let tex_name_bg = Arc::clone(&shared_tex_name);
    let rebind_bg = Arc::clone(&rebind);
    let ctrl_name_bg = ctrl_name.clone();

    let mut publisher = publisher_slot().lock().map_err(|_| {
        log.trace("agent_gpu_start_publisher_lock", request_id, 0, 0, 0);
        "gpu publisher 锁异常".to_string()
    })?;
    if publisher.is_some() {
        log.trace("agent_gpu_start_already_active", request_id, 0, 0, 0);
        return Err("另一个显存直传工作线程已先启动".to_string());
    }
    let log_bg = Arc::clone(&log);
    let request_bg = (request_id.len() == 12 && request_id.bytes().all(|byte| byte.is_ascii_hexdigit()))
        .then(|| request_id.to_owned());
    let worker = thread::Builder::new().name("wgc-publisher".into()).spawn(move || {
        const MAX_WGC_COLD_RETRIES: u32 = 8;

        ctrl.set_online(true, 0);
        let mut diagnostics = WgcDiagnostics::new(&log_bg, &ctrl, &ctrl_name_bg, &adapter_luid_bg, request_bg);
        let mut cadence = gpu_cadence::Cadence::default();
        let lifecycle: WgcLifecycleReporter = {
            let context = diagnostics.context.clone();
            let request = diagnostics.request_id.clone();
            let log = Arc::clone(&log_bg);
            let ctrl = Arc::clone(&ctrl);
            let luid = Arc::clone(&adapter_luid_bg);
            Arc::new(move |message| {
                record_wgc_diagnostic(&log, &context, ctrl.published_seq(), luid.load(Ordering::Relaxed),
                    request.as_deref(), message);
            })
        };
        let native_report: WgcReporter = {
            let lifecycle = Arc::clone(&lifecycle);
            Arc::new(move |stage, code| {
                let value = match code {
                    WgcNativeCode::HResult(hr) => format!("hresult=0x{:08X}", hr as u32),
                    WgcNativeCode::Win32(code) => format!("win32={code}"),
                };
                lifecycle(&format!("stage={stage} {value}"));
            })
        };
        let target_size = ctrl.dimensions();
        // Keep the apartment alive between captures and drop it after WGC on thread exit.
        let mut apartment = None;
        let mut wgc: Option<WgcCapturer> = None;
        let mut wgc_first_frame_pending = false;
        let mut wgc_attempts: u32 = 0;
        let mut wgc_retry_after = Instant::now();
        let mut desktop_gate = DesktopReadyGate::new();
        let mut last_desktop_check = Instant::now() - DESKTOP_POLL_INTERVAL;
        let mut last_hb = Instant::now();
        let mut seen_wake_gen: u64 = 0;
        let mut current_tex_name = initial_tex_name;
        let mut recovery = 0;
        let mut waiting = 0;
        let mut export: Option<crate::wgc_capture::export::Export> = None;

        while !stop_bg.load(Ordering::Relaxed) {
            let loop_start = Instant::now();
            // This also runs when no viewer is visible, before any pause/continue.
            if let Some(capturer) = wgc.as_mut() { capturer.expire_export(loop_start); }

            // 1. 优先响应主控下发的换绑纹理 / 重建 WGC 命令。
            let request = match rebind_bg.pending.lock() {
                Ok(mut pending) => pending.take(),
                Err(_) => {
                    diagnostics.failed("rebind_state_lock", "rebind request lock is poisoned", "next=fatal", true);
                    fatal_bg.store(true, Ordering::Relaxed);
                    break;
                }
            };
            if let Some(RebindRequest { cmd, reply, id, started }) = request {
                let trace = GpuCommandTrace { log: &log_bg, id: &id, kind: cmd.kind(), started };
                let res = match cmd {
                    GpuCmd::Rebind(new_name) if recovery != 0 => {
                        if current_tex_name == new_name {
                            trace.record("agent_gpu_command_worker_rejected", 1);
                            Err("恢复需要新一代共享纹理".to_string())
                        } else {
                            cadence.flush(&diagnostics, &current_tex_name);
                            current_tex_name = new_name.clone();
                            if let Ok(mut tn) = tex_name_bg.lock() { *tn = new_name; }
                            recovery = FLAG_GPU_RECOVERING;
                            waiting = 0;
                            gpu_shared_bg.store(false, Ordering::Relaxed);
                            fatal_bg.store(false, Ordering::Relaxed);
                            ctrl.set_online(true, publisher_flags(false, false, recovery, waiting));
                            close_wgc(&mut wgc, "recovery_rebind");
                            wgc_attempts = 0;
                            wgc_retry_after = Instant::now();
                            desktop_gate.reset();
                            diagnostics.record("stage=recovery_rebind");
                            Ok("已接收新的共享纹理，等待 WGC 重建".to_string())
                        }
                    }
                    GpuCmd::Rebind(new_name) => {
                        cadence.flush(&diagnostics, &current_tex_name);
                        current_tex_name = new_name.clone();
                        if let Ok(mut tn) = tex_name_bg.lock() {
                            *tn = new_name.clone();
                        }
                        if let (Some(capturer), Some(luid)) = (wgc.as_ref(), presentation_adapter_luid(&new_name)) {
                            let previous_luid = capturer.adapter_luid();
                            if previous_luid != luid {
                                diagnostics.failed("rebind_adapter", &format!(
                                    "previous_luid=0x{previous_luid:016X} requested_luid=0x{luid:016X}"
                                ), "next=rebuild_wgc", false);
                                waiting = FLAG_GPU_DESKTOP_WAITING;
                                gpu_shared_bg.store(false, Ordering::Relaxed);
                                ctrl.set_online(true, publisher_flags(false, false, recovery, waiting));
                                last_hb = Instant::now();
                                close_wgc(&mut wgc, "adapter_changed");
                                wgc_attempts = 0;
                                wgc_retry_after = Instant::now();
                            }
                        }
                        if let Some(capturer) = wgc.as_mut() {
                            match capturer.attach_shared_texture(&new_name) {
                                Ok(msg) => {
                                    gpu_shared_bg.store(true, Ordering::Relaxed);
                                    fatal_bg.store(false, Ordering::Relaxed);
                                    if let Ok(mut e) = err_bg.lock() {
                                        e.clear();
                                    }
                                    match capturer.reblit_last_gpu_to_shared() {
                                        Ok(WgcCaptureStatus::FramePublished(_)) => {
                                            cadence.repaint += 1;
                                            waiting = 0;
                                            let _ = ctrl.publish_seq(FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE);
                                            frames_bg.fetch_add(1, Ordering::Relaxed);
                                        }
                                        Ok(WgcCaptureStatus::NoNewFrame) => {
                                            waiting = 0;
                                            ctrl.set_producer_flags(FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE);
                                        }
                                        Ok(WgcCaptureStatus::SharedWriteTimedOut) => {
                                            diagnostics.failed("capture_frame", WRITE_TIMEOUT, "next=rebind", false);
                                            recovery = WAITING_FOR_REBIND;
                                            waiting = 0;
                                            gpu_shared_bg.store(false, Ordering::Relaxed);
                                            ctrl.set_online(true, recovery);
                                            last_hb = Instant::now();
                                            if let Ok(mut e) = err_bg.lock() { *e = WRITE_TIMEOUT.to_string(); }
                                            if let Ok(mut ds) = desktop_state_bg.lock() { *ds = "rebuilding_after_error".to_string(); }
                                            close_wgc(&mut wgc, "shared_write_timeout");
                                        }
                                        Ok(WgcCaptureStatus::DeviceLost(hr)) => {
                                            let error = format!("D3D11 GetData: 0x{hr:08X}");
                                            diagnostics.failed("capture_frame", &error, "next=fatal", true);
                                            if let Ok(mut e) = err_bg.lock() { *e = error; }
                                            waiting = 0;
                                            gpu_shared_bg.store(false, Ordering::Relaxed);
                                            fatal_bg.store(true, Ordering::Relaxed);
                                            ctrl.set_online(true, FLAG_GPU_FATAL_ERROR);
                                            close_wgc(&mut wgc, "device_lost");
                                        }
                                        Err(err) => {
                                            diagnostics.failed("reblit_cached_frame", &err, "next=capture", false);
                                            waiting = 0;
                                            ctrl.set_producer_flags(FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE);
                                        }
                                    }
                                    Ok(msg)
                                }
                                Err(err) => {
                                    trace.record("agent_gpu_command_worker_rejected", 2);
                                    diagnostics.failed("rebind_texture", &err, "next=fatal", true);
                                    waiting = 0;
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
                    GpuCmd::ResetWgc if recovery != 0 => {
                        trace.record("agent_gpu_command_worker_rejected", 3);
                        Err("显存写入恢复正在换绑纹理".to_string())
                    }
                    GpuCmd::ResetWgc => {
                        // 主动销毁绑定到旧显示拓扑（如 RDP 重连前黑屏表面）的 WgcCapturer，下一拍在交互桌面就绪后重建并重挂当前共享纹理。
                        diagnostics.failed("reset_wgc", "gpu_direct_reset_wgc", "next=rebuild_wgc", false);
                        waiting = waiting_flags_for_state("resetting_wgc");
                        gpu_shared_bg.store(false, Ordering::Relaxed);
                        fatal_bg.store(false, Ordering::Relaxed);
                        ctrl.set_online(true, publisher_flags(false, false, recovery, waiting));
                        last_hb = Instant::now();
                        close_wgc(&mut wgc, "reset_requested");
                        wgc_attempts = 0;
                        wgc_retry_after = Instant::now();
                        desktop_gate.reset();
                        if let Ok(mut ds) = desktop_state_bg.lock() {
                            *ds = "resetting_wgc".to_string();
                        }
                        if let Ok(mut e) = err_bg.lock() {
                            e.clear();
                        }
                        Ok("已重建 WGC 采集器并重新绑定当前显示拓扑".to_string())
                    }
                };
                if let Err(error) = reply.send(res) {
                    trace.record("agent_gpu_command_reply_lost", if error.0.is_ok() { 1 } else { 2 });
                    diagnostics.record("stage=rebind_reply_lost");
                }
            }

            // 1.5 运行期监测桌面切换（Winlogon/UAC/LockApp）与主显示器句柄/拓扑变更：
            // 离开交互桌面或原主显示器被替换时，释放旧 WGC 并清零 FLAG_GPU_SHARED_ACTIVE。
            if let Some(ref capturer) = wgc {
                if last_desktop_check.elapsed() >= DESKTOP_POLL_INTERVAL {
                    last_desktop_check = Instant::now();
                    let (desktop, lock_process) = diagnostics.desktop_probe();
                    let cur_mon = diagnostics.primary_monitor();
                    if let Some((state, reason)) = desktop_invalidation(&desktop, lock_process, capturer.bound_monitor(), cur_mon) {
                        diagnostics.failed(state, &reason, "next=rebuild_wgc", false);
                        waiting = waiting_flags_for_state(state);
                        gpu_shared_bg.store(false, Ordering::Relaxed);
                        ctrl.set_online(true, publisher_flags(false, false, recovery, waiting));
                        last_hb = Instant::now();
                        close_wgc(&mut wgc, state);
                        wgc_attempts = 0;
                        desktop_gate.reset();
                        desktop_switches_bg.fetch_add(1, Ordering::Relaxed);
                        if let Ok(mut ds) = desktop_state_bg.lock() {
                            *ds = state.to_string();
                        }
                    }
                }
            }

            // 2. 检测到真实交互桌面（"Default" + 非 LockApp + 目标分辨率匹配 + 外壳稳定 800ms）后，再初始化 WGC 并挂载跨会话显存纹理。
            if wgc.is_none() && recovery & FLAG_GPU_REBIND_REQUIRED == 0
                && !fatal_bg.load(Ordering::Relaxed) && Instant::now() >= wgc_retry_after {
                let (desktop, lock_process) = diagnostics.desktop_probe();
                if let Err(error) = &desktop {
                    diagnostics.failed("waiting_desktop", &error.diagnostic_reason(), "next=retry", false);
                }
                let default_desktop = is_default_input_desktop(&desktop);
                let lock_fg = lock_process.is_some();
                let mon_size = diagnostics.primary_monitor().map(|(_, w, h)| (w, h));
                let readiness = desktop_gate.evaluate(
                    Instant::now(),
                    default_desktop,
                    lock_fg,
                    has_desktop_shell(),
                    mon_size,
                    target_size,
                );
                if readiness != DesktopReadiness::Ready {
                    let state = readiness.as_str();
                    waiting = waiting_flags_for_state(state);
                    ctrl.set_producer_flags(publisher_flags(false, false, recovery, waiting));
                    if let Ok(mut ds) = desktop_state_bg.lock() {
                        *ds = state.to_string();
                    }
                    if last_hb.elapsed() >= Duration::from_millis(450) {
                        ctrl.write_heartbeat();
                        last_hb = Instant::now();
                    }
                    let _ = wait_or_wake(&wake_bg, &mut seen_wake_gen, Duration::from_millis(100));
                    continue;
                }
                diagnostics.record(&format!("stage=wgc_create_begin attempt={} recovering={}",
                    wgc_attempts + 1, recovery != 0));
                let create_started = Instant::now();
                let capture = WinRtApartment::ensure_initialized(&mut apartment, &native_report, &lifecycle)
                    .and_then(|()| WgcCapturer::new(Arc::clone(&wake_bg),
                        presentation_adapter_luid(&current_tex_name), Arc::clone(&native_report), Arc::clone(&lifecycle)));
                match capture {
                    Ok(mut inst) => {
                        if let Ok(mut an) = adapter_name_bg.lock() {
                            *an = inst.adapter_name().to_string();
                        }
                        adapter_luid_bg.store(inst.adapter_luid() as u64, Ordering::Relaxed);
                        diagnostics.record(&format!("stage=wgc_create_end elapsed_ms={}", create_started.elapsed().as_millis()));
                        wgc_first_frame_pending = true;
                        match inst.attach_shared_texture(&current_tex_name) {
                            Ok(_) => {
                                waiting = 0;
                                gpu_shared_bg.store(true, Ordering::Relaxed);
                                fatal_bg.store(false, Ordering::Relaxed);
                                if let Ok(mut ds) = desktop_state_bg.lock() {
                                    *ds = "capturing".to_string();
                                }
                                if recovery == 0 {
                                    if let Ok(mut e) = err_bg.lock() { e.clear(); }
                                }
                                ctrl.set_online(true, publisher_flags(true, false, recovery, waiting));
                                last_hb = Instant::now();
                                last_desktop_check = Instant::now();
                                wgc = Some(inst);
                            }
                            Err(err) => {
                                waiting = 0;
                                if recovery != 0 { recovery = WAITING_FOR_REBIND; }
                                diagnostics.failed("attach_texture", &err,
                                    if recovery == 0 { "next=fatal" } else { "next=rebind" }, recovery == 0);
                                gpu_shared_bg.store(false, Ordering::Relaxed);
                                fatal_bg.store(true, Ordering::Relaxed);
                                if let Ok(mut e) = err_bg.lock() {
                                    *e = err;
                                }
                                ctrl.set_online(true, FLAG_GPU_FATAL_ERROR | recovery);
                                // 仍保留 WGC 实例，以便后续 rebind 命令时无需重建 WGC。
                                wgc = Some(inst);
                            }
                        }
                    }
                    Err(wgc_err) => {
                        let attempt = wgc_attempts + 1;
                        let terminal = attempt >= MAX_WGC_COLD_RETRIES;
                        let next = if terminal { "fatal" } else { "retry" };
                        diagnostics.failed("initialize_wgc", &wgc_err, &format!("attempt={attempt} next={next}"), terminal);
                        wgc_retries_bg.fetch_add(1, Ordering::Relaxed);
                        if let Ok(mut e) = err_bg.lock() {
                            *e = format!("WGC 初始化失败（第 {attempt} 次）：{wgc_err}");
                        }
                        if terminal {
                            fatal_bg.store(true, Ordering::Relaxed);
                            recovery = 0;
                            waiting = 0;
                            ctrl.set_online(true, FLAG_GPU_FATAL_ERROR);
                        } else {
                            waiting = FLAG_GPU_DESKTOP_WAITING;
                            ctrl.set_online(true, publisher_flags(false, false, recovery, waiting));
                            last_hb = Instant::now();
                            wgc_retry_after = Instant::now() + compute_wgc_retry_backoff(wgc_attempts);
                            wgc_attempts += 1;
                        }
                    }
                }
            }

            // 3. 后台无可见预览视图时进入零拷贝休眠（CPU/GPU 占用归零，仅维持心跳）。
            let (managed, preview_active, fps_cap) = ctrl.read_consumer_ctrl();
            let warmed_up = ctrl.published_seq() >= 2;
            if export.is_none() { export = requests.try_recv().ok(); }
            if let Some(request) = export.as_ref() {
                let code = if fatal_bg.load(Ordering::Acquire) { 3 }
                    else if wgc.is_none() { 2 }
                    else if Instant::now() >= request.deadline { 1 }
                    else { 0 };
                if code != 0 {
                    request.log.trace("agent_gpu_export_source_failed", &request.request_id, 0, code, 0);
                    request.complete(Err("显存源失效或取帧超时".into()));
                    export = None;
                }
            }
            let preview = !managed || preview_active || !warmed_up;
            let should_pause = !preview && export.is_none();
            let cap = if !preview { 0 } else if managed && fps_cap > 0 { fps_cap.clamp(1, 60) } else { fps };
            cadence.tick(&diagnostics, &current_tex_name, cap, wgc.as_ref().map_or(0, WgcCapturer::take_callbacks));
            if should_pause { cadence.paused += 1; }
            if should_pause {
                if !is_paused_bg.swap(true, Ordering::Relaxed) {
                    let base = publisher_flags(gpu_shared_bg.load(Ordering::Relaxed),
                        fatal_bg.load(Ordering::Relaxed), recovery, waiting);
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
                let base = publisher_flags(gpu_shared_bg.load(Ordering::Relaxed),
                    fatal_bg.load(Ordering::Relaxed), recovery, waiting);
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
                    let mut frame_pool = FramePoolResults::default();
                    let result = capturer.capture_latest_to_shared_gpu(&mut export, preview, &mut frame_pool);
                    cadence.capture(&frame_pool, matches!(&result, Ok(WgcCaptureStatus::FramePublished(_))));
                    diagnostics.frame_pool_results(frame_pool);
                    match result {
                        Ok(WgcCaptureStatus::FramePublished(_)) => {
                            waiting = 0;
                            let _ = ctrl.publish_seq(FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE);
                            if recovery != 0 {
                                recovery = 0;
                                if let Ok(mut e) = err_bg.lock() { e.clear(); }
                            }
                            frames_bg.fetch_add(1, Ordering::Relaxed);
                            last_hb = Instant::now();
                            diagnostics.frame_published();
                            if wgc_first_frame_pending {
                                wgc_first_frame_pending = false;
                                diagnostics.record("stage=wgc_first_frame_published");
                            }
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
                        Ok(WgcCaptureStatus::SharedWriteTimedOut) => {
                            diagnostics.failed("capture_frame", WRITE_TIMEOUT, "next=rebind", false);
                            recovery = WAITING_FOR_REBIND;
                            waiting = 0;
                            gpu_shared_bg.store(false, Ordering::Relaxed);
                            ctrl.set_online(true, recovery);
                            last_hb = Instant::now();
                            if let Ok(mut e) = err_bg.lock() { *e = WRITE_TIMEOUT.to_string(); }
                            if let Ok(mut ds) = desktop_state_bg.lock() { *ds = "rebuilding_after_error".to_string(); }
                            close_wgc(&mut wgc, "shared_write_timeout");
                        }
                        Ok(WgcCaptureStatus::DeviceLost(hr)) => {
                            let error = format!("D3D11 GetData: 0x{hr:08X}");
                            diagnostics.failed("capture_frame", &error, "next=fatal", true);
                            if let Ok(mut e) = err_bg.lock() { *e = error; }
                            gpu_shared_bg.store(false, Ordering::Relaxed);
                            fatal_bg.store(true, Ordering::Relaxed);
                            recovery = 0;
                            waiting = 0;
                            ctrl.set_online(true, FLAG_GPU_FATAL_ERROR);
                            close_wgc(&mut wgc, "device_lost");
                        }
                        Err(err) => {
                            diagnostics.failed("capture_frame", &err, "next=rebuild_wgc", false);
                            waiting = waiting_flags_for_state("rebuilding_after_error");
                            gpu_shared_bg.store(false, Ordering::Relaxed);
                            if let Ok(mut e) = err_bg.lock() {
                                *e = err;
                            }
                            if let Ok(mut ds) = desktop_state_bg.lock() {
                                *ds = "rebuilding_after_error".to_string();
                            }
                            ctrl.set_online(true, publisher_flags(false, false, recovery, waiting));
                            last_hb = Instant::now();
                            close_wgc(&mut wgc, "capture_error");
                            wgc_attempts = 0;
                            desktop_gate.reset();
                            wgc_retry_after = Instant::now() + Duration::from_secs(1);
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

        for request in export.into_iter().chain(requests.try_iter()) {
            request.log.trace("agent_gpu_export_source_failed", &request.request_id, 0, 4, 0);
        }
        gpu_shared_bg.store(false, Ordering::Relaxed);
        ctrl.set_producer_flags(0);
        cadence.flush(&diagnostics, &current_tex_name);
        close_wgc(&mut wgc, "publisher_exit");
        drop(apartment);
        diagnostics.flush_monitor_repeats();
        diagnostics.flush_desktop_repeats();
        diagnostics.flush_frame_pool_repeats();
        diagnostics.flush_repeats();
        ctrl.set_online(false, 0);
    }).map_err(|error| {
        log.trace("agent_gpu_start_worker", request_id, 0, i64::from(error.raw_os_error().unwrap_or(-1)), 0);
        format!("无法启动 WGC 工作线程：{error}")
    })?;

    *publisher = Some(ActiveGpuPublisher {
        ctrl_name: ctrl_name.clone(),
        start_request: request_id.to_string(),
        shared_tex_name,
        stop,
        wake,
        frames,
        paused_ticks,
        wgc_retries,
        desktop_switches,
        is_paused,
        current_fps_cap,
        adapter_name,
        adapter_luid,
        gpu_shared_active,
        fatal_error,
        desktop_state,
        last_error,
        rebind,
        exports,
        log,
        worker: Some(worker),
        stop_failed: false,
    });

    Ok(format!("纯显存直传推流已启动：{ctrl_name} ({fps} fps)"))
}

fn send_gpu_cmd(cmd: GpuCmd, timeout_msg: &str, start_request: &str, trace: &GpuCommandTrace<'_>) -> Result<String, String> {
    let guard = publisher_slot().lock().map_err(|error| {
        drop(error);
        trace.record("agent_gpu_command_publisher_lock", 0);
        "gpu publisher 锁异常"
    })?;
    let Some(p) = guard.as_ref() else {
        drop(guard);
        trace.record("agent_gpu_command_publisher_missing", 0);
        return Err("纯显存直传推流尚未启动".to_string());
    };
    if !start_request.is_empty() && p.start_request != start_request {
        drop(guard);
        trace.record("agent_gpu_command_stale", 0);
        return Err("显存直传推流已更换".to_string());
    }
    if p.stop.load(Ordering::Acquire) {
        return Err("显存发布器正在停止".to_string());
    }
    let (rebind, wake) = (Arc::clone(&p.rebind), Arc::clone(&p.wake));
    drop(guard);
    submit_gpu_cmd(&rebind, &wake, cmd, Duration::from_millis(2500), timeout_msg, trace)
}

fn submit_gpu_cmd(rebind: &RebindChannel, wake: &(Mutex<u64>, Condvar), cmd: GpuCmd, timeout: Duration,
                  timeout_msg: &str, trace: &GpuCommandTrace<'_>) -> Result<String, String> {
    let _caller = rebind.caller.lock().map_err(|error| {
        drop(error);
        trace.record("agent_gpu_command_caller_lock", 0);
        "rebind 调用锁异常"
    })?;
    let pending_lock_failed = |error, step| {
        drop(error);
        trace.record("agent_gpu_command_pending_lock", step);
        "rebind 请求锁异常"
    };
    let (reply, result) = mpsc::channel();
    *rebind.pending.lock().map_err(|error| pending_lock_failed(error, 1))? = Some(RebindRequest {
        cmd, reply, id: trace.id.to_owned(), started: trace.started,
    });
    if !wake_publisher(wake) {
        trace.record("agent_gpu_command_wake_failed", 0);
    }
    let reply_disconnected = |step| {
        trace.record("agent_gpu_command_reply_disconnected", step);
        "WGC 工作线程未返回命令结果".to_string()
    };
    match result.recv_timeout(timeout) {
        Ok(reply) => reply,
        Err(RecvTimeoutError::Disconnected) => Err(reply_disconnected(1)),
        Err(RecvTimeoutError::Timeout) => {
            let withdrawn = rebind.pending.lock().map_err(|error| pending_lock_failed(error, 2))?.take().is_some();
            trace.record("agent_gpu_command_timeout", if withdrawn { 1 } else { 2 });
            if withdrawn {
                return Err(timeout_msg.to_string());
            }
            // 已领取的原生命令仍在执行，等待它完成后再回包。
            result.recv().map_err(|_| reply_disconnected(2))?
        }
    }
}

pub(crate) fn rebind_shared_texture(new_shared_tex_name: String, start_request: &str, log: &AgentLog, id: &str) -> Result<String, String> {
    let trimmed = new_shared_tex_name.trim();
    let cmd = GpuCmd::Rebind(trimmed.to_owned());
    let trace = GpuCommandTrace { log, id, kind: cmd.kind(), started: Instant::now() };
    if trimmed.is_empty() {
        trace.record("agent_gpu_command_invalid_texture", 0);
        return Err("共享纹理名为空".to_string());
    }
    send_gpu_cmd(cmd, "显存共享纹理换绑超时（WGC 工作线程未响应）", start_request, &trace)
}

pub(crate) fn reset_wgc(start_request: &str, log: &AgentLog, id: &str) -> Result<String, String> {
    let cmd = GpuCmd::ResetWgc;
    let trace = GpuCommandTrace { log, id, kind: cmd.kind(), started: Instant::now() };
    send_gpu_cmd(cmd, "重建 WGC 采集器超时（WGC 工作线程未响应）", start_request, &trace)
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum PublisherStopEvidence {
    WorkerJoined,
    NoPublisher,
    DifferentPublisher,
}

impl PublisherStopEvidence {
    pub(crate) fn wire_value(self) -> &'static str {
        match self {
            Self::WorkerJoined => "worker_joined",
            Self::NoPublisher => "no_publisher",
            Self::DifferentPublisher => "different_publisher",
        }
    }
}

pub(crate) fn stop_matching_publisher(start_request: &str, log: &AgentLog, request_id: Option<&str>) -> Result<PublisherStopEvidence, String> {
    stop_publisher_in(publisher_slot(), start_request, log, request_id)
}

fn stop_publisher_in(slot: &Mutex<Option<ActiveGpuPublisher>>, start_request: &str,
                     log: &AgentLog, request_id: Option<&str>) -> Result<PublisherStopEvidence, String> {
    let started = Instant::now();
    let lock_failure = |error| {
        drop(error);
        let id = request_id.map_or_else(crate::gui_replay::run_id, str::to_owned);
        GpuCommandTrace { log, id: &id, kind: 3, started }.record("agent_gpu_command_publisher_lock", 0);
        "显存发布器状态锁不可用，无法确认停止".to_string()
    };
    let mut guard = slot.lock().map_err(|error| lock_failure(error))?;
    let Some(active) = guard.as_mut() else { return Ok(PublisherStopEvidence::NoPublisher) };
    if !start_request.is_empty() && active.start_request != start_request {
        drop(guard);
        GpuCommandTrace { log, id: request_id.unwrap_or(start_request), kind: 3, started }
            .record("agent_gpu_command_stale", 0);
        return Ok(PublisherStopEvidence::DifferentPublisher);
    }
    let Some(worker) = active.worker.take() else {
        return Err(if active.stop_failed { "显存发布器退出发生异常，无法确认清理" }
                   else { "显存发布器正在停止，尚未确认退出" }.to_string());
    };
    let owner = active.start_request.clone();
    let wake = Arc::clone(&active.wake);
    active.stop.store(true, Ordering::Release);
    // Keep the owner's slot occupied, but never hold the slot lock over a native worker join.
    // A concurrent stop cannot report absence and a competing start cannot replace it.
    drop(guard);
    let trace = GpuCommandTrace { log, id: request_id.unwrap_or(&owner), kind: 3, started };
    if !wake_publisher(&wake) {
        trace.record("agent_gpu_command_wake_failed", 0);
    }
    let joined = worker.join();
    let mut guard = slot.lock().map_err(|error| lock_failure(error))?;
    let Some(active) = guard.as_mut().filter(|active| active.start_request == owner &&
        active.worker.is_none() && active.stop.load(Ordering::Acquire)) else {
        return Err("显存发布器身份已变化，无法确认停止".to_string());
    };
    if joined.is_err() {
        active.stop_failed = true;
        trace.record("agent_gpu_command_worker_panicked", 0);
        return Err("显存发布器退出发生异常，无法确认清理".to_string());
    }
    let _ = guard.take();
    // WorkerJoined means the managed worker returned through its teardown path, not proof
    // that the graphics driver has reclaimed every allocation.
    Ok(PublisherStopEvidence::WorkerJoined)
}

pub fn publisher_status_json(log: &AgentLog, request_id: &str) -> String {
    let Ok(guard) = publisher_slot().lock() else {
        log.trace("agent_gpu_status_lock_failed", request_id, 0, 16, 0);
        return "{\"active\":false}".to_string();
    };
    let Some(p) = guard.as_ref() else {
        return "{\"active\":false}".to_string();
    };
    let mut unavailable = 0;
    let mut read_field = |field: &Mutex<String>, bit| match field.lock() {
        Ok(value) => value.clone(),
        Err(_) => {
            unavailable |= bit;
            String::new()
        }
    };
    let adapter = read_field(&p.adapter_name, 1);
    let tex = read_field(&p.shared_tex_name, 2);
    let desktop_state = read_field(&p.desktop_state, 4);
    let err = read_field(&p.last_error, 8);
    let status = serde_json::json!({
        "active": true,
        "stopping": p.stop.load(Ordering::Acquire),
        "stopFailed": p.stop_failed,
        "mode": "direct_gpu",
        "control": p.ctrl_name,
        "sharedTexture": tex,
        "frames": p.frames.load(Ordering::Relaxed),
        "pausedTicks": p.paused_ticks.load(Ordering::Relaxed),
        "paused": p.is_paused.load(Ordering::Relaxed),
        "fpsCap": p.current_fps_cap.load(Ordering::Relaxed),
        "wgcRetries": p.wgc_retries.load(Ordering::Relaxed),
        "desktopSwitches": p.desktop_switches.load(Ordering::Relaxed),
        "desktopState": desktop_state,
        "adapter": adapter,
        "adapterLuid": p.adapter_luid.load(Ordering::Relaxed) as i64,
        "gpuShared": p.gpu_shared_active.load(Ordering::Relaxed),
        "fatal": p.fatal_error.load(Ordering::Relaxed),
        "lastError": err,
    })
    .to_string();
    drop(guard);
    if unavailable != 0 { log.trace("agent_gpu_status_lock_failed", request_id, 0, unavailable, 0); }
    status
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn timeout_recovery_keeps_gpu_inactive_until_a_new_frame() {
        assert_eq!(publisher_flags(false, false, WAITING_FOR_REBIND, 0), WAITING_FOR_REBIND);
        assert_eq!(publisher_flags(true, false, FLAG_GPU_RECOVERING, 0), FLAG_GPU_RECOVERING);
        assert_eq!(
            publisher_flags(false, true, WAITING_FOR_REBIND, FLAG_GPU_DESKTOP_WAITING | FLAG_GPU_SECURE_DESKTOP),
            FLAG_GPU_FATAL_ERROR | WAITING_FOR_REBIND
        );
        assert_eq!(
            publisher_flags(true, true, 0, FLAG_GPU_DESKTOP_WAITING),
            FLAG_GPU_FATAL_ERROR
        );
        assert_eq!(
            publisher_flags(true, false, 0, FLAG_GPU_DESKTOP_WAITING | FLAG_GPU_SECURE_DESKTOP),
            FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE
        );
    }

    #[test]
    fn desktop_waiting_flags_distinguish_secure_desktop_and_rebuild_states() {
        assert_eq!(
            waiting_flags_for_state("waiting_desktop"),
            FLAG_GPU_DESKTOP_WAITING | FLAG_GPU_SECURE_DESKTOP
        );
        assert_eq!(
            waiting_flags_for_state("waiting_unlock"),
            FLAG_GPU_DESKTOP_WAITING | FLAG_GPU_SECURE_DESKTOP
        );
        for state in [
            "waiting_monitor_size",
            "waiting_shell",
            "settling",
            "rebuilding_monitor_changed",
            "rebuilding_after_error",
            "resetting_wgc",
        ] {
            assert_eq!(waiting_flags_for_state(state), FLAG_GPU_DESKTOP_WAITING, "{state}");
        }
        assert_eq!(waiting_flags_for_state("capturing"), 0);
        assert_eq!(
            publisher_flags(false, false, 0, FLAG_GPU_DESKTOP_WAITING | FLAG_GPU_SECURE_DESKTOP),
            FLAG_GPU_DESKTOP_WAITING | FLAG_GPU_SECURE_DESKTOP
        );
        assert_eq!(
            publisher_flags(false, false, FLAG_GPU_RECOVERING, FLAG_GPU_DESKTOP_WAITING),
            FLAG_GPU_RECOVERING | FLAG_GPU_DESKTOP_WAITING
        );
    }

    #[test]
    fn export_reply_failure_keeps_request_and_channel_error() {
        use crate::wgc_capture::export::Export;

        let path = std::env::temp_dir().join(format!("yomori-export-reply-{}.log", std::process::id()));
        std::fs::File::create(&path).unwrap();
        let (done, result) = mpsc::sync_channel(1);
        let request = Export {
            name: "private-texture-name".into(), persistent: false, width: 320, height: 180,
            after: 0, started: Instant::now(), deadline: Instant::now(), done, request_id: "012345abcdef".into(),
            log: Arc::new(AgentLog::for_test(path.clone())),
        };
        assert!(request.complete(Err("private-reply-detail".into())));
        assert!(!request.complete(Err("private-reply-detail".into())));
        assert!(matches!(result.recv(), Ok(Err(_))));
        drop(result);
        assert!(!request.complete(Err("private-reply-detail".into())));

        let journal = std::fs::read_to_string(&path).unwrap();
        std::fs::remove_file(&path).unwrap();
        for code in [1, 2] {
            assert!(journal.contains(&format!("agent_gpu_export_reply_failed 012345abcdef 0 {code} 0 ")));
        }
        assert!(!journal.contains("private-"));
    }

    #[test]
    fn desktop_invalidation_retains_probe_error_and_observed_desktop_reason() {
        let probe = Err(DesktopProbeError {
            api: "OpenInputDesktop",
            code: 5,
        });
        let changed_monitor = Some((2, 1280, 720));
        let lock = Some("LockApp.exe");
        let reason = desktop_invalidation(&probe, lock, 1, changed_monitor).unwrap();
        assert_eq!(reason.0, "waiting_desktop");
        assert_eq!(
            reason.1,
            "input_desktop=unknown api=OpenInputDesktop win32=5"
        );
        let desktop = Ok("Winlogon".to_string());
        assert_eq!(
            desktop_invalidation(&desktop, None, 1, None).unwrap().1,
            "input_desktop=Winlogon"
        );
        let desktop = Ok("Default".to_string());
        assert_eq!(
            desktop_invalidation(&desktop, lock, 1, changed_monitor)
                .unwrap()
                .0,
            "waiting_unlock"
        );
        let reason = desktop_invalidation(&desktop, None, 1, changed_monitor).unwrap();
        assert_eq!(reason.0, "rebuilding_monitor_changed");
        assert_eq!(
            reason.1,
            "bound_monitor=0x1 current_monitor=0x2 current_size=1280x720"
        );
        assert_eq!(
            desktop_invalidation(&desktop, None, 1, Some((1, 1280, 720))),
            None
        );
        assert_eq!(desktop_invalidation(&desktop, None, 1, None), None);
    }

    #[test]
    fn wgc_diagnostics_writes_original_codes_counts_repeats_and_records_recovery() {
        let pid = std::process::id();
        let control = format!("Local\\YomoriWgcLogTest_{pid}");
        let ctrl = DirectGpuControlBlock::create_local(&control, 1920, 1080).unwrap();
        let path = std::env::temp_dir().join(format!("yomori-wgc-log-test-{pid}.log"));
        std::fs::File::create(&path).unwrap();
        let log = AgentLog::for_test(path.clone());
        let luid = AtomicU64::new(42);
        let mut diag = WgcDiagnostics::new(&log, &ctrl, &control, &luid, None);
        let original = "TryGetNextFrame 失败：0x887A0005";

        ctrl.publish_seq(FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE);
        diag.failed("capture_frame", original, "next=rebuild_wgc", false);
        diag.failed("capture_frame", original, "next=rebuild_wgc", false);
        for _ in 0..2 {
            diag.frame_pool_results(FramePoolResults {
                content_size: Some(0x8000_4005u32 as i32),
                recreate: Some(0x887A_0007u32 as i32),
                ..Default::default()
            });
        }
        diag.frame_pool_results(FramePoolResults {
            content_size: Some(0),
            recreate: Some(0),
            ..Default::default()
        });
        ctrl.publish_seq(FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE);
        diag.frame_published();
        diag.frame_published();
        diag.failed("capture_frame", original, "next=rebuild_wgc", false);

        let contents = std::fs::read_to_string(&path).unwrap();
        std::fs::remove_file(&path).unwrap();
        let lines: Vec<_> = contents.lines().collect();
        assert_eq!(lines.len(), 8, "{contents}");
        assert!(lines[0].contains(&format!("control={control} target=1920x1080 seq=1")));
        assert!(lines[0].ends_with(original));
        assert!(
            lines[1].contains("api=IDirect3D11CaptureFrame::get_ContentSize hresult=0x80004005")
        );
        assert!(lines[2].contains("api=IDirect3D11CaptureFramePool::Recreate hresult=0x887A0007"));
        assert!(lines[3].ends_with("hresult=0x80004005 repeated=1"));
        assert!(lines[4].ends_with("hresult=0x887A0007 repeated=1"));
        assert!(lines[5].contains("stage=capture_frame repeated=1"));
        assert!(lines[6].contains(
            "seq=2 adapter_luid=0x000000000000002A stage=capture_resumed after=capture_frame"
        ));
        assert!(lines[7].ends_with(original));
    }

    #[test]
    fn monitor_probe_groups_repeated_errors_and_distinguishes_recovery() {
        let mut messages = Vec::new();
        let mut previous = None;
        for observed in [
            None, Some(MonitorProbeFailure::NoMonitor), Some(MonitorProbeFailure::NoMonitor),
            Some(MonitorProbeFailure::QueryFailed(1461)), Some(MonitorProbeFailure::QueryFailed(1461)),
            Some(MonitorProbeFailure::InvalidSize), None, None,
        ] {
            previous = track_monitor_probe(previous, observed, |message| messages.push(message.to_owned()));
        }
        assert!(previous.is_none());
        assert_eq!(messages, [
            "stage=monitor_probe_missing",
            "stage=monitor_probe_missing repeated=1",
            "stage=monitor_probe_get_info win32=1461",
            "stage=monitor_probe_get_info win32=1461 repeated=1",
            "stage=monitor_probe_invalid_size",
            "stage=monitor_probe_recovered after=monitor_probe_invalid_size",
        ]);
    }

    #[test]
    fn desktop_probe_errors_aggregate_independently_and_recover_only_after_success() {
        let mut log = Vec::new();
        let mut failures = BTreeMap::new();
        for (stage, code) in [
            ("desktop_probe_foreground_open", Some(5)),
            ("desktop_probe_close_input", Some(6)),
            ("desktop_probe_foreground_open", Some(5)),
            ("desktop_probe_foreground_open", Some(87)),
            ("desktop_probe_close_input", None),
            ("desktop_probe_foreground_open", None),
            ("desktop_probe_foreground_open", None),
        ] {
            track_desktop_api(&mut failures, stage, code, |message| log.push(message.to_owned()));
        }
        assert!(failures.is_empty());
        assert_eq!(log, [
            "stage=desktop_probe_foreground_open win32=5",
            "stage=desktop_probe_close_input win32=6",
            "stage=desktop_probe_foreground_open win32=5 repeated=1",
            "stage=desktop_probe_foreground_open win32=87",
            "stage=desktop_probe_recovered after=desktop_probe_close_input",
            "stage=desktop_probe_recovered after=desktop_probe_foreground_open",
        ]);
    }

    #[test]
    fn unavailable_gpu_control_is_logged_with_request_and_without_the_mapping_name() {
        let id = crate::gui_replay::run_id();
        let name = format!("Local\\YomoriSyntheticControlMissing_{id}");
        let path = std::env::temp_dir().join(format!("yomori-gpu-control-open-{id}.log"));
        let log = Arc::new(AgentLog::for_test(path.clone()));
        assert!(DirectGpuControlBlock::open(&name, Some((log, id.clone()))).is_err());
        let content = std::fs::read_to_string(&path).unwrap();
        std::fs::remove_file(path).unwrap();
        assert!(content.contains(&format!("[diag-v1] agent_gpu_control_open {id} 0 2 0 ")));
        assert!(!content.contains(&name));
    }

    #[test]
    fn gpu_command_withdraws_unclaimed_work_even_if_wake_lock_is_poisoned() {
        let id = crate::gui_replay::run_id();
        let path = std::env::temp_dir().join(format!("yomori-gpu-command-timeout-{id}.log"));
        let log = AgentLog::for_test(path.clone());
        let rebind = RebindChannel::default();
        let wake = (Mutex::new(0), Condvar::new());
        assert!(std::panic::catch_unwind(|| {
            let _held = wake.0.lock().unwrap();
            panic!("synthetic wake lock panic");
        }).is_err());
        let cmd = GpuCmd::Rebind("private-texture-fixture".into());
        let trace = GpuCommandTrace { log: &log, id: &id, kind: cmd.kind(), started: Instant::now() };
        let result = submit_gpu_cmd(&rebind, &wake, cmd, Duration::ZERO, "synthetic timeout", &trace);
        assert_eq!(result.unwrap_err(), "synthetic timeout");
        assert!(rebind.pending.lock().unwrap().is_none());
        let content = std::fs::read_to_string(&path).unwrap();
        std::fs::remove_file(path).unwrap();
        assert!(content.contains(&format!("[diag-v1] agent_gpu_command_wake_failed {id} 1 0 ")));
        assert!(content.contains(&format!("[diag-v1] agent_gpu_command_timeout {id} 1 1 ")));
        assert!(!content.contains("private-texture-fixture"));
    }

    #[test]
    fn gpu_command_reports_disconnection_after_worker_claims_request() {
        let id = crate::gui_replay::run_id();
        let path = std::env::temp_dir().join(format!("yomori-gpu-command-disconnect-{id}.log"));
        let log = AgentLog::for_test(path.clone());
        let rebind = RebindChannel::default();
        let wake = (Mutex::new(0), Condvar::new());
        let trace = GpuCommandTrace { log: &log, id: &id, kind: GpuCmd::ResetWgc.kind(), started: Instant::now() };
        thread::scope(|scope| {
            let generation = wake.0.lock().unwrap();
            let caller = scope.spawn(|| submit_gpu_cmd(&rebind, &wake, GpuCmd::ResetWgc,
                Duration::from_secs(5), "synthetic timeout", &trace));
            let (generation, _) = wake.1.wait_timeout_while(generation, Duration::from_secs(5), |value| *value == 0).unwrap();
            assert_ne!(*generation, 0);
            drop(generation);
            let request = rebind.pending.lock().unwrap().take().expect("request queued before wake");
            assert_eq!(request.id, id);
            drop(request);
            assert_eq!(caller.join().unwrap().unwrap_err(), "WGC 工作线程未返回命令结果");
        });
        let content = std::fs::read_to_string(&path).unwrap();
        std::fs::remove_file(path).unwrap();
        assert!(content.contains(&format!("[diag-v1] agent_gpu_command_reply_disconnected {id} 2 1 ")));
    }

    #[test]
    fn gpu_stop_is_idempotent_until_state_cannot_be_verified() {
        let id = crate::gui_replay::run_id();
        let path = std::env::temp_dir().join(format!("yomori-gpu-stop-lock-{id}.log"));
        let log = AgentLog::for_test(path.clone());
        let slot = Mutex::new(None);
        assert!(stop_publisher_in(&slot, "", &log, Some(&id)).is_ok());
        assert!(!path.exists());
        assert!(std::panic::catch_unwind(|| {
            let _held = slot.lock().unwrap();
            panic!("synthetic publisher lock panic");
        }).is_err());
        assert!(stop_publisher_in(&slot, "", &log, Some(&id)).is_err());
        let content = std::fs::read_to_string(&path).unwrap();
        std::fs::remove_file(path).unwrap();
        assert!(content.contains(&format!("[diag-v1] agent_gpu_command_publisher_lock {id} 3 0 ")));
    }

    fn test_stop_publisher(log: Arc<AgentLog>, worker: JoinHandle<()>) -> ActiveGpuPublisher {
        let (exports, _) = mpsc::sync_channel(1);
        ActiveGpuPublisher {
            ctrl_name: String::new(), start_request: "owner".into(),
            shared_tex_name: Arc::new(Mutex::new(String::new())),
            stop: Arc::new(AtomicBool::new(false)),
            wake: Arc::new((Mutex::new(0), Condvar::new())),
            frames: Arc::new(AtomicU64::new(0)), paused_ticks: Arc::new(AtomicU64::new(0)),
            wgc_retries: Arc::new(AtomicU64::new(0)), desktop_switches: Arc::new(AtomicU64::new(0)),
            is_paused: Arc::new(AtomicBool::new(false)), current_fps_cap: Arc::new(AtomicU32::new(0)),
            adapter_name: Arc::new(Mutex::new(String::new())), adapter_luid: Arc::new(AtomicU64::new(0)),
            gpu_shared_active: Arc::new(AtomicBool::new(false)), fatal_error: Arc::new(AtomicBool::new(false)),
            desktop_state: Arc::new(Mutex::new(String::new())), last_error: Arc::new(Mutex::new(String::new())),
            rebind: Arc::new(RebindChannel::default()), exports, log, worker: Some(worker), stop_failed: false,
        }
    }

    #[test]
    fn gpu_stop_keeps_owner_until_join_and_rejects_duplicate_confirmation() {
        let id = crate::gui_replay::run_id();
        let path = std::env::temp_dir().join(format!("yomori-gpu-stop-owned-{id}.log"));
        let log = Arc::new(AgentLog::for_test(path.clone()));
        let (release, wait) = mpsc::channel();
        let active = test_stop_publisher(Arc::clone(&log), thread::spawn(move || {
            wait.recv_timeout(Duration::from_secs(10)).unwrap();
        }));
        let wake = Arc::clone(&active.wake);
        let slot = Mutex::new(Some(active));
        thread::scope(|scope| {
            let stopping = scope.spawn(|| stop_publisher_in(&slot, "owner", &log, Some(&id)));
            let (generation, _) = wake.1.wait_timeout_while(wake.0.lock().unwrap(), Duration::from_secs(3),
                |value| *value == 0).unwrap();
            assert_ne!(*generation, 0);
            drop(generation);
            assert!(slot.lock().unwrap().is_some());
            assert!(stop_publisher_in(&slot, "owner", &log, Some(&id)).is_err());
            assert!(stop_publisher_in(&slot, "", &log, Some(&id)).is_err());
            assert_eq!(stop_publisher_in(&slot, "other", &log, Some(&id)).unwrap(),
                       PublisherStopEvidence::DifferentPublisher);
            release.send(()).unwrap();
            assert_eq!(stopping.join().unwrap().unwrap(), PublisherStopEvidence::WorkerJoined);
        });
        assert_eq!(stop_publisher_in(&slot, "owner", &log, Some(&id)).unwrap(), PublisherStopEvidence::NoPublisher);
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn gpu_stop_worker_panic_never_becomes_successful_absence() {
        let id = crate::gui_replay::run_id();
        let path = std::env::temp_dir().join(format!("yomori-gpu-stop-panic-{id}.log"));
        let log = Arc::new(AgentLog::for_test(path.clone()));
        let slot = Mutex::new(Some(test_stop_publisher(Arc::clone(&log), thread::spawn(|| panic!("synthetic worker panic")))));
        assert!(stop_publisher_in(&slot, "owner", &log, Some(&id)).is_err());
        assert!(slot.lock().unwrap().as_ref().unwrap().stop_failed);
        assert!(stop_publisher_in(&slot, "owner", &log, Some(&id)).is_err());
        assert!(stop_publisher_in(&slot, "", &log, Some(&id)).is_err());
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn gpu_control_block_roundtrip_and_flags_isolation() {
        let name = format!("Local\\YomoriGpuCtrlUnitTest_{}", std::process::id());
        let owner = DirectGpuControlBlock::create_local(&name, 1920, 1080).expect("create ctrl");
        let producer = DirectGpuControlBlock::open(&name, None).expect("open ctrl");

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

    #[test]
    fn desktop_ready_gate_blocks_lockapp_and_wrong_resolution() {
        let mut gate = DesktopReadyGate::new();
        let t0 = Instant::now();

        assert_eq!(
            gate.evaluate(t0, false, false, true, Some((1920, 1080)), (1920, 1080)),
            DesktopReadiness::WaitingDesktop
        );
        // LockApp.exe 在 Default 桌面内运行：必须拦住
        assert_eq!(
            gate.evaluate(t0 + Duration::from_secs(1), true, true, true, Some((1920, 1080)), (1920, 1080)),
            DesktopReadiness::WaitingUnlock
        );
        // RDPUDD 尚未切到目标分辨率：等待分辨率匹配
        let t_unlock = t0 + Duration::from_secs(2);
        assert_eq!(
            gate.evaluate(t_unlock, true, false, true, Some((1024, 768)), (1920, 1080)),
            DesktopReadiness::WaitingMonitorSize
        );
        // 分辨率到位后先稳定 DESKTOP_SETTLE_DELAY
        let t_ok = t_unlock + Duration::from_millis(500);
        assert_eq!(
            gate.evaluate(t_ok, true, false, true, Some((1920, 1080)), (1920, 1080)),
            DesktopReadiness::Settling
        );
        assert_eq!(
            gate.evaluate(t_ok + DESKTOP_SETTLE_DELAY, true, false, true, Some((1920, 1080)), (1920, 1080)),
            DesktopReadiness::Ready
        );
    }
}

#[path = "gpu_cadence.rs"]
mod gpu_cadence;
