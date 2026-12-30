//! Window identity and geometry are verified in the agent's own Windows session.
use crate::session::{report_window_check_result, report_window_native_check};
use crate::{desktop, proto, secret, wgc_capture, wts};
use std::collections::hash_map::{Entry, HashMap};
use proto::Frame;
use std::path::Path;
use std::time::{Duration, Instant};

const MAX_FRAME_PIXELS: i64 = 3840 * 2160;
const CAPABILITY: &str = "window_capture_v1";

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
#[repr(C)]
struct Rect { left: i32, top: i32, right: i32, bottom: i32 }

#[derive(Default)]
#[repr(C)]
struct Point { x: i32, y: i32 }

#[derive(Clone, Debug, PartialEq, Eq)]
struct Window {
    hwnd: isize,
    pid: u32,
    tid: u32,
    started_at: u64,
    session: u32,
    client: Rect,
    frame: Rect,
}

#[link(name = "user32")]
unsafe extern "system" {
    fn EnumWindows(callback: extern "system" fn(isize, isize) -> i32, arg: isize) -> i32;
    fn GetForegroundWindow() -> isize;
    fn GetCursorPos(point: *mut Point) -> i32;
    fn GetWindowThreadProcessId(hwnd: isize, pid: *mut u32) -> u32;
    fn GetClientRect(hwnd: isize, rect: *mut Rect) -> i32;
    fn ClientToScreen(hwnd: isize, point: *mut Point) -> i32;
    fn IsWindowVisible(hwnd: isize) -> i32;
    fn WindowFromPoint(point: Point) -> isize;
    fn GetAncestor(hwnd: isize, flags: u32) -> isize;
    fn IsIconic(hwnd: isize) -> i32;
    fn SetThreadDpiAwarenessContext(context: isize) -> isize;
}

#[link(name = "dwmapi")]
unsafe extern "system" {
    fn DwmGetWindowAttribute(hwnd: isize, attr: u32, data: *mut std::ffi::c_void, len: u32) -> i32;
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn OpenProcess(access: u32, inherit: i32, pid: u32) -> isize;
    fn GetProcessTimes(handle: isize, created: *mut u64, exited: *mut u64, kernel: *mut u64, user: *mut u64) -> i32;
    fn QueryFullProcessImageNameW(handle: isize, flags: u32, path: *mut u16, len: *mut u32) -> i32;
    fn WaitForSingleObject(handle: isize, milliseconds: u32) -> u32;
    fn CloseHandle(handle: isize) -> i32;
    fn SetLastError(code: u32);
}

fn report_win32(stage: &'static str, code: u32) {
    if code == 0 { report_window_check_result(stage, 0); }
    else { report_window_native_check(stage, wgc_capture::WgcNativeCode::Win32(code)); }
}

fn window_error(stage: &'static str) -> std::io::Error {
    let error = std::io::Error::last_os_error();
    report_win32(stage, error.raw_os_error().unwrap_or(0) as u32);
    error
}

struct PhysicalPixels(isize);
impl PhysicalPixels {
    fn enter() -> Result<Self, String> {
        let previous = unsafe { SetThreadDpiAwarenessContext(-4) }; // per-monitor V2
        if previous == 0 {
            window_error("window_enter_dpi_context");
            return Err("无法切换到物理像素坐标".to_string());
        }
        Ok(Self(previous))
    }
}
impl Drop for PhysicalPixels {
    fn drop(&mut self) {
        if unsafe { SetThreadDpiAwarenessContext(self.0) } == 0 { window_error("window_restore_dpi_context"); }
    }
}

#[derive(Default)]
struct WindowEnumeration {
    include_minimized: bool,
    windows: Vec<CandidateWindow>,
    owner_error: Option<u32>,
}

extern "system" fn collect_visible(hwnd: isize, arg: isize) -> i32 {
    let result = unsafe { &mut *(arg as *mut WindowEnumeration) };
    if unsafe { IsWindowVisible(hwnd) } == 0 || (!result.include_minimized && unsafe { IsIconic(hwnd) } != 0) {
        return 1;
    }
    result.add(hwnd, window_owner(hwnd))
}

impl WindowEnumeration {
    fn add(&mut self, hwnd: isize, owner: Result<(u32, u32), u32>) -> i32 {
        match owner {
            Ok((pid, tid)) => { self.windows.push((hwnd, pid, tid)); 1 }
            Err(code) => { self.owner_error = Some(code); 0 }
        }
    }

    fn finish(self, ok: bool, code: u32, mut report: impl FnMut(&'static str, u32)) -> Option<Vec<CandidateWindow>> {
        if let Some(code) = self.owner_error {
            report("window_enum_owner", code);
            return None;
        }
        if !ok {
            report("window_enum_windows", code);
            return None;
        }
        Some(self.windows)
    }
}

fn enumerate_visible(include_minimized: bool) -> Option<Vec<CandidateWindow>> {
    let mut result = WindowEnumeration { include_minimized, ..WindowEnumeration::default() };
    let ok = unsafe {
        SetLastError(0);
        EnumWindows(collect_visible, (&mut result as *mut WindowEnumeration) as isize) != 0
    };
    let code = if ok { 0 } else { std::io::Error::last_os_error().raw_os_error().unwrap_or(0) as u32 };
    result.finish(ok, code, report_win32)
}

fn window_owner(hwnd: isize) -> Result<(u32, u32), u32> {
    let mut pid = 0;
    let tid = unsafe { GetWindowThreadProcessId(hwnd, &mut pid) };
    if tid == 0 { return Err(std::io::Error::last_os_error().raw_os_error().unwrap_or(0) as u32); }
    if pid == 0 { return Err(0); }
    Ok((pid, tid))
}

fn owner_matches(hwnd: isize, pid: u32, tid: u32) -> bool {
    match window_owner(hwnd) {
        Ok(actual) => actual == (pid, tid),
        Err(code) => { report_win32("window_verify_owner", code); false }
    }
}

fn current_window_session() -> Result<u32, u32> {
    wts::query_process_session_id(wts::current_process_id()).inspect_err(|&code| report_win32("window_query_agent_session", code))
}

fn dwm_attr<T: Default>(hwnd: isize, attr: u32) -> Result<T, String> {
    let mut value = T::default();
    let hr = unsafe { DwmGetWindowAttribute(hwnd, attr, (&mut value as *mut T).cast(), std::mem::size_of::<T>() as u32) };
    if hr < 0 {
        let stage = match attr {
            9 => "window_query_dwm_bounds",
            14 => "window_query_dwm_cloaked",
            _ => "window_query_dwm_attribute",
        };
        report_window_native_check(stage, wgc_capture::WgcNativeCode::HResult(hr));
        return Err(format!("无法核验窗口显示属性：0x{:08X}", hr as u32));
    }
    Ok(value)
}

fn select_unique(mut candidates: impl Iterator<Item = CandidateWindow>, foreground: impl Into<Option<isize>>) -> Result<CandidateWindow, String> {
    let candidate = candidates.next().ok_or_else(|| {
        report_window_check_result("window_no_match", 0);
        "本会话未找到匹配的可见窗口"
    })?;
    if candidates.next().is_some() {
        report_window_check_result("window_ambiguous", 2);
        return Err("匹配窗口不唯一".into());
    }
    if foreground.into().is_some_and(|f| candidate.0 != f) {
        report_window_check_result("window_foreground_mismatch", 0);
        return Err("目标不是前台窗口".into());
    }
    Ok(candidate)
}

type CandidateWindow = (isize, u32, u32);

// Only deduplicate process queries within one enumeration. Count HWNDs, not PIDs.
fn resolve_visible(
    windows: Vec<CandidateWindow>, foreground: impl Into<Option<isize>>,
    mut cloaked: impl FnMut(isize) -> Result<bool, String>,
    mut matches_process: impl FnMut(u32) -> Result<bool, String>,
) -> Result<CandidateWindow, String> {
    let mut owners = HashMap::new();
    let mut matches = Vec::new();
    for window @ (hwnd, pid, _) in windows {
        if cloaked(hwnd)? { continue; }
        let matched = match owners.entry(pid) {
            Entry::Occupied(e) => *e.get(),
            Entry::Vacant(e) => *e.insert(matches_process(pid)?),
        };
        if matched { matches.push(window); }
    }
    let foreground = foreground.into();
    if foreground == Some(0) {
        report_window_check_result("window_no_foreground", matches.len() as u32);
        let reason = match matches.len() {
            0 => "无匹配窗口", 1 => "唯一匹配窗口可见", _ => "多个匹配窗口可见",
        };
        return Err(format!("本会话没有前台窗口：{reason}"));
    }
    select_unique(matches.into_iter(), foreground)
}

fn image_matches(raw: isize, expected: &str, path: &mut [u16]) -> Result<bool, String> {
    let mut len = path.len() as u32;
    if unsafe { QueryFullProcessImageNameW(raw, 0, path.as_mut_ptr(), &mut len) } == 0 {
        return Err(format!("无法查询可见窗口进程映像：{}", window_error("window_query_process_image")));
    }
    let image = String::from_utf16(&path[..len as usize]).map_err(|_| {
        report_window_check_result("window_process_image_encoding", len);
        "进程映像路径编码无效"
    })?;
    let name = Path::new(&image).file_name().and_then(|n| n.to_str()).ok_or_else(|| {
        report_window_check_result("window_process_image_no_name", len);
        "进程映像缺少文件名"
    })?;
    Ok(name.eq_ignore_ascii_case(expected))
}

fn candidate_matches(pid: u32, expected: &str, path: &mut [u16]) -> Result<bool, String> {
    let handle = unsafe { OpenProcess(0x1000, 0, pid) }; // PROCESS_QUERY_LIMITED_INFORMATION
    if handle == 0 {
        return Err(format!("无法排除其他可见窗口所属进程：{}", window_error("window_open_candidate_process")));
    }
    let owned = WindowProcess(handle);
    image_matches(owned.0, expected, path)
}

struct WindowProcess(isize);

impl Drop for WindowProcess {
    fn drop(&mut self) {
        if unsafe { CloseHandle(self.0) } == 0 { window_error("window_close_process_handle"); }
    }
}

fn identify(expected: &str) -> Result<Window, String> {
    inspect(expected, Some(unsafe { GetForegroundWindow() }))
}

#[path = "shell_surface.rs"]
pub(crate) mod shell_surface;
#[path = "window_selection.rs"]
mod selection;
#[path = "window_diagnostics.rs"]
mod diagnostics;
fn inspect(expected: &str, foreground: Option<isize>) -> Result<Window, String> {
    inspect_selected(expected, foreground, None)
}

fn read_client_rect(hwnd: isize) -> Option<Rect> {
    let mut rect = Rect::default();
    if unsafe { GetClientRect(hwnd, &mut rect) } == 0 {
        window_error("window_get_client_rect");
        return None;
    }
    Some(rect)
}

fn client_point_to_screen(hwnd: isize, point: &mut Point, stage: &'static str) -> Result<(), String> {
    let ok = unsafe {
        SetLastError(0);
        ClientToScreen(hwnd, point) != 0
    };
    if ok { return Ok(()); }
    window_error(stage);
    Err("无法读取客户区的物理像素坐标".to_string())
}

fn inspect_selected(expected: &str, foreground: Option<isize>, selected: Option<isize>) -> Result<Window, String> {
    let session = current_window_session().map_err(|_| "无法识别代理的 Windows 会话")?;
    let mut windows = enumerate_visible(false).ok_or("枚举会话窗口失败")?;
    let mut path = vec![0u16; 32768];
    if let Some(id) = selected { windows.retain(|w: &CandidateWindow| w.0 == id); }
    let (hwnd, pid, tid) = resolve_visible(windows, foreground,
        |hwnd| dwm_attr::<u32>(hwnd, 14).map(|v| v != 0), // DWMWA_CLOAKED
        |pid| candidate_matches(pid, expected, &mut path))?;
    let started_at = process_start(pid, expected, session, &mut path)?;
    let local = read_client_rect(hwnd).ok_or("无法读取窗口客户区")?;
    let mut top_left = Point { x: local.left, y: local.top };
    let mut bottom_right = Point { x: local.right, y: local.bottom };
    client_point_to_screen(hwnd, &mut top_left, "window_client_top_left")?;
    client_point_to_screen(hwnd, &mut bottom_right, "window_client_bottom_right")?;
    let client = Rect { left: top_left.x, top: top_left.y, right: bottom_right.x, bottom: bottom_right.y };
    let frame = dwm_attr::<Rect>(hwnd, 9)?; // DWMWA_EXTENDED_FRAME_BOUNDS (physical pixels)
    if !owner_matches(hwnd, pid, tid)
        || (foreground.is_some() && unsafe { GetForegroundWindow() } != hwnd) || unsafe { IsWindowVisible(hwnd) } == 0
        || unsafe { IsIconic(hwnd) } != 0 || dwm_attr::<u32>(hwnd, 14)? != 0
        || process_start(pid, expected, session, &mut path)? != started_at
    {
        return Err("核验期间前台窗口或进程已变化".to_string());
    }
    let window = Window { hwnd, pid, tid, started_at, session, client, frame };
    window.geometry()?;
    Ok(window)
}

fn process_start(pid: u32, expected: &str, session: u32, path: &mut [u16]) -> Result<u64, String> {
    let handle = unsafe { OpenProcess(0x0010_1000, 0, pid) }; // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
    if handle == 0 {
        window_error("window_open_target_process");
        return Err("无法核验窗口所属进程".to_string());
    }
    let owned = WindowProcess(handle);
    let raw = owned.0;
    const TARGET_UNAVAILABLE: &str = "目标进程已退出或不在代理所在会话";
    let actual_session = wts::query_process_session_id(pid).map_err(|code| {
        report_win32("window_query_target_session", code);
        TARGET_UNAVAILABLE
    })?;
    if actual_session != session {
        report_window_check_result("window_target_session_changed", actual_session);
        return Err(TARGET_UNAVAILABLE.into());
    }
    let (mut created, mut exited, mut kernel, mut user) = (0, 0, 0, 0);
    if unsafe { GetProcessTimes(raw, &mut created, &mut exited, &mut kernel, &mut user) } == 0 {
        window_error("window_query_process_times");
        return Err(TARGET_UNAVAILABLE.into());
    }
    if created == 0 {
        report_window_check_result("window_process_creation_unknown", 0);
        return Err(TARGET_UNAVAILABLE.into());
    }
    match unsafe { WaitForSingleObject(raw, 0) } {
        258 => (), // WAIT_TIMEOUT: process remains live
        u32::MAX => {
            window_error("window_wait_process");
            return Err(TARGET_UNAVAILABLE.into());
        }
        status => {
            report_window_check_result("window_process_wait_status", status);
            return Err(TARGET_UNAVAILABLE.into());
        }
    }
    if !image_matches(raw, expected, path)? {
        return Err("窗口所属进程与指定可执行文件不符".to_string());
    }
    Ok(created)
}

impl Window {
    fn geometry(&self) -> Result<(i32, i32, [usize; 4]), String> {
        let (frame, client) = (self.frame, self.client);
        let (fw, fh) = (i64::from(frame.right) - i64::from(frame.left), i64::from(frame.bottom) - i64::from(frame.top));
        let (w, h) = (i64::from(client.right) - i64::from(client.left), i64::from(client.bottom) - i64::from(client.top));
        if w <= 0 || h <= 0 || fw <= 0 || fh <= 0 || fw > 8192 || fh > 8192 || fw * fh > MAX_FRAME_PIXELS
            || client.left < frame.left || client.top < frame.top || client.right > frame.right || client.bottom > frame.bottom
        {
            return Err("客户区不在可核验的 WGC 窗口边界内，或窗口尺寸超限".to_string());
        }
        Ok((fw as i32, fh as i32, [(client.left - frame.left) as usize, (client.top - frame.top) as usize, w as usize, h as usize]))
    }
}


#[derive(Clone, Debug, PartialEq, Eq)]
pub(crate) struct BoundWindow { window: Window, exe: String, life: Option<selection::Life> }

impl BoundWindow {
    pub(crate) fn verify(&self) -> Result<(), String> {
        let _dpi = PhysicalPixels::enter()?;
        if self.life.is_some() { return self.verify_mode(false); }
        if same_window(&self.window, &identify(&self.exe)?) { Ok(()) }
        else { Err("目标窗口、进程或客户区已变化".to_string()) }
    }

    // Sample in the same physical coordinate space used by hit testing. A failed
    // sample must never be replaced with the requested position.
    pub(crate) fn pointer_position(&self) -> Option<[i32; 2]> {
        let _dpi = PhysicalPixels::enter().ok()?;
        let mut point = Point::default();
        if unsafe { GetCursorPos(&mut point) } == 0 { return None; }
        let rect = self.window.client;
        Some([point.x.checked_sub(rect.left)?, point.y.checked_sub(rect.top)?])
    }

    pub(crate) fn click_position(&self, x: i32, y: i32) -> Result<Option<[i32; 2]>, String> {
        let _dpi = PhysicalPixels::enter()?;
        self.check_point(x, y)?;
        Ok(self.pointer_position())
    }

    pub(crate) fn pointer(&self, x: i32, y: i32, action: desktop::WindowPointer) -> Result<(), String> {
        let _dpi = PhysicalPixels::enter()?;
        let (px, py) = self.check_point(x, y)?;
        desktop::window_pointer(px, py, action)

    }

    fn check_point(&self, x: i32, y: i32) -> Result<(i32, i32), String> {
        self.hit(x, y, true)
    }
    fn hit(&self, x: i32, y: i32, strict: bool) -> Result<(i32, i32), String> {
        let rect = self.window.client;
        let px = rect.left.checked_add(x).filter(|v| x >= 0 && *v < rect.right).ok_or("横坐标超出客户区")?;
        let py = rect.top.checked_add(y).filter(|v| y >= 0 && *v < rect.bottom).ok_or("纵坐标超出客户区")?;
        let hit = unsafe { WindowFromPoint(Point { x: px, y: py }) };
        if hit == 0 || unsafe { GetAncestor(hit, 2) } != self.window.hwnd
            || (strict && unsafe { GetForegroundWindow() } != self.window.hwnd) {
            return Err("目标坐标已被遮挡或窗口不在前台".to_string());
        }
        Ok((px, py))
    }

    #[cfg(test)]
    pub(crate) fn fixture() -> Self {
        Self { window: tests::window(), exe: "game.exe".into(), life: None }
    }
}
fn validate_exe(exe: &str) -> bool {
    (5..=255).contains(&exe.encode_utf16().count()) && exe == exe.trim()
        && exe.get(exe.len().saturating_sub(4)..).is_some_and(|suffix| suffix.eq_ignore_ascii_case(".exe"))
        && !exe.chars().any(|c| c < ' ' || r#"<>:"/\|?*"#.contains(c))
}

#[path = "window_gpu.rs"]
mod gpu;
#[path = "window_video.rs"]
pub(crate) mod video;
#[path = "window_activation.rs"]
mod activation;

pub(crate) struct SkyConfirmation {
    pub(crate) lease: String,
    pub(crate) frame: i64,
    pub(crate) release: (i64, i64),
    pub(crate) ticks: i64,
}

#[derive(Default)]
pub(crate) struct WindowFrames {
    last: Option<(Window, String)>,
    sequence: i64,
    latest_input: Option<(BoundWindow, Instant)>,
    gpu: Option<gpu::GpuWindow>,
    independent: Option<gpu::GpuWindow>,
    selection: selection::Registry,
    sources: Vec<gpu::GpuWindow>,
    monitor_stream: Option<gpu::SkyMonitor>,
    desktop_readers: Vec<gpu::DesktopReader>,
    epoch: u64,
    pick: Option<activation::Pick>,
    input_source: String,
    pub(crate) input_gpu: Option<String>,
    // Confirmation evidence belongs to a particular frame, not the current RPC's transient input_fence.
    pub(crate) sky_confirmation: Option<SkyConfirmation>,
    pub(crate) input_fence: Option<(i64, i64)>,
    capture_report: Option<wgc_capture::WgcReporter>,
}

impl WindowFrames {
    pub(crate) fn with_capture_report(report: wgc_capture::WgcReporter) -> Self {
        Self { capture_report: Some(report), ..Self::default() }
    }

    fn capture_report(&self) -> wgc_capture::WgcReporter {
        self.capture_report.clone().unwrap_or_else(|| std::sync::Arc::new(|_, _| {}))
    }

    pub(crate) fn capability(id: String) -> Frame {
        Frame::McpReply { id, ok: true, error: String::new(), width: 0, height: 0,
            source_width: 0, source_height: 0, frame_seq: 0, captured_at_ms: desktop::now_ms(),
            frame_timing_us: None,
            data: CAPABILITY.to_string(), window_binding: None }
    }

    pub(crate) fn observe(&mut self, id: String, exe: Option<&str>) -> Frame {
        let began = Instant::now();
        let result = (|| {
            let exe = exe.filter(|exe| validate_exe(exe)).ok_or_else(|| "需提供确切 .exe 文件名，不接受文件路径".to_string())?;
            self.capture(exe).map(|(window, width, height, time, png)| (BoundWindow { window, exe: exe.to_ascii_lowercase(), life: None }, width, height, time, png))
        })();
        match result {
            Ok((target, width, height, time, png)) => {
                let (binding, frame_seq) = self.record_bound(&target);
                self.latest_input = Some((target, began));
                self.input_source.clear();
                self.input_gpu = None;
                Frame::McpReply { id, ok: true, error: String::new(), width, height,
                    source_width: width, source_height: height, frame_seq, captured_at_ms: time,
                    frame_timing_us: None,
                    data: secret::base64_encode(&png), window_binding: Some(binding) }
            }
            Err(error) => {
                self.last = None;
                self.latest_input = None;
                desktop::fail_reply(&id, error)
            }
        }
    }

    pub(crate) fn for_input(&self, binding: Option<&str>, sequence: Option<i64>) -> Result<&BoundWindow, String> {
        let (_, current_binding) = self.last.as_ref().ok_or("没有可用窗口帧")?;
        let (target, began) = self.latest_input.as_ref().ok_or("没有可用窗口帧")?;
        if binding != Some(current_binding.as_str()) || sequence != Some(self.sequence) || began.elapsed() >= Duration::from_secs(5) {
            return Err("窗口绑定不匹配、不是最新帧或帧已过期".to_string());
        }
        Ok(target)
}

    fn capture(&self, exe: &str) -> Result<(Window, i32, i32, i64, Vec<u8>), String> {
        let _dpi = PhysicalPixels::enter()?;
        let before = identify(exe)?;
        let (fw, fh, crop) = before.geometry()?;
        let verify = || {
            if same_window(&before, &identify(exe)?) { Ok(()) }
            else { Err("采集期间窗口身份或客户区位置/尺寸已变化".to_string()) }
        };
        let (mut pixels, time) = wgc_capture::capture_window_bgra(true, before.hwnd, fw, fh, crop, &verify, self.capture_report())?;
        let width = crop[2] as i32;
        let height = crop[3] as i32;
        let png = desktop::encode_bgrx_to_png(width, height, &mut pixels)?;
        if png.len() > (proto::MAX_SHOT_LINE_BYTES - 1024) / 4 * 3 {
            return Err("原生窗口 PNG 超出协议大小上限".to_string());
        }
        verify()?;
        Ok((before, width, height, time, png))
    }

    fn record_bound(&mut self, target: &BoundWindow) -> (String, i64) {
        if self.latest_input.as_ref().is_some_and(|(old, _)| old != target) { self.last = None; }
        self.record(target.window.clone())
    }

    fn record(&mut self, window: Window) -> (String, i64) {
        let binding = match &self.last {
            Some((old, binding)) if same_window(old, &window) => binding.clone(),
            _ => secret::base64_encode(&secret::random_bytes(24)),
        };
        self.last = Some((window, binding.clone()));
        self.sequence += 1;
        (binding, self.sequence)
    }
}

fn same_window(before: &Window, after: &Window) -> bool { before == after }

#[cfg(test)]
mod tests {
    use super::*;

    pub(super) fn window() -> Window {
        Window { hwnd: 1, pid: 2, tid: 3, started_at: 4, session: 5,
            client: Rect { left: -199, top: 20, right: -99, bottom: 80 },
            frame: Rect { left: -200, top: 10, right: -98, bottom: 81 } }
    }

    #[test]
    fn exports_only_to_controller_slots() {
        use crate::wgc_capture::export::valid_slot;
        let id = "0123456789abcdef0123456789abcdef";
        assert!(valid_slot(&format!(r"Global\YomoriFrame_{id}")));
        assert!(!valid_slot(&format!(r"Local\YomoriRead_{id}")));
        assert!(!valid_slot(&format!(r"Global\YomoriFrame_{id}0")));
        assert!(!valid_slot(r"Global\YomoriFrame_../../other"));
    }

    #[test]
    fn visible_owners_are_scoped_to_one_scan_and_ambiguity_counts_windows() {
        let windows = vec![(1, 10, 1), (2, 10, 2), (3, 11, 3), (4, 12, 4)];
        let mut queried = Vec::new();
        let result = resolve_visible(windows.clone(), 3, |h| Ok(h == 4), |pid| {
            queried.push(pid);
            Ok(pid == 11)
        });
        assert_eq!(result.unwrap(), (3, 11, 3));
        assert_eq!(queried, [10, 11]);
        // A later scan must not reuse either positive or negative PID results.
        let result = resolve_visible(windows.clone(), 1, |h| Ok(h == 2), |p| Ok(p == 10));
        assert_eq!(result.unwrap(), (1, 10, 1));
        for same_pid in [true, false] {
            let result = resolve_visible(windows.clone(), 1, |h| Ok(!same_pid && h == 2),
                |p| Ok(p == 10 || (!same_pid && p == 11)));
            assert_eq!(result.unwrap_err(), "匹配窗口不唯一");
        }
    }

    #[test]
    fn unresolved_candidate_is_not_a_negative_match() {
        let entries = vec![(1, 10, 1), (2, 11, 2)];
        let denied = resolve_visible(entries.clone(), 1, |_| Ok(false), |pid| {
            if pid == 11 { Err("denied".into()) } else { Ok(true) }
        });
        assert_eq!(denied.unwrap_err(), "denied");
        let gone = resolve_visible(entries, 1, |h| {
            if h == 2 { Err("gone".into()) } else { Ok(false) }
        }, |_| Ok(true));
        assert_eq!(gone.unwrap_err(), "gone");
    }

    #[test]
    fn enumeration_reports_callback_abort_without_attributing_a_second_error_to_enum_windows() {
        let mut enumeration = WindowEnumeration::default();
        assert_eq!(enumeration.add(5, Ok((10, 20))), 1);
        assert_eq!(enumeration.add(6, Err(1400)), 0);
        let mut errors = Vec::new();
        assert!(enumeration.finish(false, 5, |stage, code| errors.push((stage, code))).is_none());
        assert_eq!(errors, [("window_enum_owner", 1400)]);

        errors.clear();
        assert!(WindowEnumeration::default().finish(false, 5, |stage, code| errors.push((stage, code))).is_none());
        assert_eq!(errors, [("window_enum_windows", 5)]);

        let mut enumeration = WindowEnumeration::default();
        assert_eq!(enumeration.add(5, Ok((10, 20))), 1);
        assert_eq!(enumeration.finish(true, 0, |_, _| panic!("successful scan cannot report failure")), Some(vec![(5, 10, 20)]));
    }

    #[test]
    fn owner_query_checks_exact_basename_session_and_creation_time() {
        let exe = std::env::current_exe().unwrap();
        let name = exe.file_name().unwrap().to_str().unwrap();
        let pid = std::process::id();
        let session = wts::current_session_id().unwrap();
        let mut path = vec![0; 32768];
        assert!(candidate_matches(pid, &name.to_ascii_uppercase(), &mut path).unwrap());
        assert!(!candidate_matches(pid, &format!("prefix-{name}"), &mut path).unwrap());
        assert!(candidate_matches(pid, name, &mut path[..1]).is_err());
        let created = process_start(pid, name, session, &mut path).unwrap();
        assert_ne!(created, 0);
        assert_eq!(process_start(pid, name, session, &mut path).unwrap(), created);
        assert!(process_start(pid, name, session ^ 1, &mut path).is_err());
    }

    #[test]
    #[ignore = "manual local timing, no window capture"]
    fn owner_lookup_cost() {
        let exe = std::env::current_exe().unwrap();
        let name = exe.file_name().unwrap().to_str().unwrap();
        let pid = std::process::id();
        let mut path = vec![0; 32768];
        let mut old = Vec::new();
        let mut new = Vec::new();
        for i in 0..110 {
            let start = Instant::now();
            assert!(crate::proc::snapshot_processes().iter().any(|p| p.pid == pid && p.name.eq_ignore_ascii_case(name)));
            let split = Instant::now();
            assert!(candidate_matches(pid, name, &mut path).unwrap());
            let end = Instant::now();
            if i >= 10 {
                old.push((split - start).as_micros());
                new.push((end - split).as_micros());
            }
        }
        old.sort_unstable(); new.sort_unstable();
        println!("owner lookup only, us n=100 snapshot={}/{} single={}/{}", old[49], old[94], new[49], new[94]);
    }

    #[test]
    fn missing_foreground_never_selects_a_visible_target() {
        for (count, reason) in [(0, "无匹配窗口"), (1, "唯一匹配窗口可见"), (2, "多个匹配窗口可见")] {
            let windows = vec![(1, 10, 3), (2, 11, 4)];
            let error = resolve_visible(windows, 0, |_| Ok(false), |pid| Ok(pid < 10 + count)).unwrap_err();
            assert_eq!(error, format!("本会话没有前台窗口：{reason}"));
        }
    }

    #[test]
    fn rejects_wrong_foreground_and_ambiguous_targets() {
        assert!(select_unique([(1, 2, 3)].into_iter(), 9).is_err());
        assert!(select_unique([(1, 2, 3), (9, 2, 3)].into_iter(), 1).is_err());
        assert!(select_unique(std::iter::empty(), 1).is_err());
        assert_eq!(select_unique([(1, 2, 3)].into_iter(), 1).unwrap(), (1, 2, 3));
    }

    #[test]
    fn rejects_process_reuse_and_client_geometry_changes() {
        let before = window();
        assert_eq!(before.geometry().unwrap(), (102, 71, [1, 10, 100, 60]));
        assert!(!same_window(&before, &Window { started_at: 42, ..before.clone() }));
        assert!(!same_window(&before, &Window { hwnd: 42, ..before.clone() }));
        let moved = Window { client: Rect { left: -198, right: -98, ..before.client }, ..before.clone() };
        let resized = Window { client: Rect { bottom: 75, ..before.client }, ..before.clone() };
        assert!(!same_window(&before, &moved));
        assert!(!same_window(&before, &resized));
        assert!(Window { client: Rect { bottom: 82, ..before.client }, ..before }.geometry().is_err());
    }

    #[test]
    fn binding_does_not_survive_reconnect_or_failed_capture() {
        let mut frames = WindowFrames::default();
        let (binding, seq) = frames.record(window());
        assert_eq!(seq, 1);
        assert_eq!(frames.record(window()), (binding.clone(), 2));
        assert!(matches!(frames.observe("bad".into(), Some("C:\\app.exe")), Frame::McpReply { ok: false, window_binding: None, .. }));
        assert_ne!(frames.record(window()).0, binding);
        let (new_binding, new_seq) = WindowFrames::default().record(window());
        assert_ne!(new_binding, binding);
        assert_eq!(new_seq, 1);
    }

    #[test]
    fn input_requires_latest_unexpired_frame_on_this_connection() {
        let mut frames = WindowFrames::default();
        let (binding, seq) = frames.record(window());
        frames.latest_input = Some((BoundWindow::fixture(), Instant::now()));
        assert!(frames.for_input(Some(&binding), Some(seq)).is_ok());
        assert!(frames.for_input(Some("wrong"), Some(seq)).is_err());
        assert!(frames.for_input(Some(&binding), Some(seq - 1)).is_err());
        assert!(WindowFrames::default().for_input(Some(&binding), Some(seq)).is_err());
        frames.latest_input.as_mut().unwrap().1 = Instant::now() - Duration::from_secs(6);
        assert!(frames.for_input(Some(&binding), Some(seq)).is_err());
    }
}
