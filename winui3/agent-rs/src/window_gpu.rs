//! One HWND producer per connection. Ordinary readers never publish an input frame.
use super::*;
use crate::gpu_direct_capture::{active_adapter, export_frame};
use crate::wgc_capture::export::{valid_slot, WindowSource};

#[path = "sky_scope.rs"]
mod sky_scope;

#[path = "sky_frames.rs"]
mod sky_frames;

#[path = "sky_monitor.rs"]
mod sky_monitor;
pub(super) use sky_monitor::SkyMonitor;
pub(super) fn shell_cursor_visible()->bool {sky_scope::shell_cursor_visible()}
pub(super) fn shell_app_allowed(exe:&str)->bool { sky_scope::allowed(exe) }
pub(super) fn same_shell_display(d:(isize,u32,u32))->bool {sky_monitor::display().is_ok_and(|now|now==d)}

#[path = "desktop_reader.rs"]
mod desktop_reader;
pub(super) use desktop_reader::DesktopReader;

pub(super) struct GpuWindow {
    live: sky_frames::LiveFrames,
    scope: Option<sky_scope::Scope>,
    target: BoundWindow,
    token: String,
    pinned: Option<i64>,
    source: Option<WindowSource>,
    last_use: Instant,
    pending: Option<Pending>,
    observe: bool,
    sky_frame: Option<(i64, u64, Instant)>,
}

struct Pending {
    fence: Option<(i64, i64)>,
    name: String,
    lease: String,
    owner: String,
    epoch: u64,
    began: Instant,
    ticks: i64,
    time: i64,
    luid: i64,
}

fn source_expired(idle: Duration, pending_age: Option<Duration>) -> bool {
    idle >= Duration::from_secs(3) && pending_age.is_none_or(|age| age >= Duration::from_secs(5))
}

#[test]
fn pending_frame_keeps_source_until_confirmation_deadline() {
    assert!(!source_expired(Duration::from_secs(4), Some(Duration::from_millis(4999))));
    assert!(source_expired(Duration::from_secs(5), Some(Duration::from_secs(5))));
    assert!(source_expired(Duration::from_secs(3), None));
    assert!(!source_expired(Duration::from_secs(2), None));
}

impl WindowFrames {
    pub(crate) fn expire_capture(&mut self) {
        selection::pump();
        self.desktop_readers.retain_mut(DesktopReader::active);
        if self.monitor_stream.as_ref().is_some_and(|m| m.last.elapsed() >= Duration::from_secs(35)) { self.monitor_stream = None; }
        self.sources.retain_mut(|g| {
            // Confirmation needs the same WGC device until the pending frame expires.
            if g.scope.is_none() && source_expired(g.last_use.elapsed(), g.pending.as_ref().map(|p| p.began.elapsed())) { g.source = None; }
            g.last_use.elapsed() < Duration::from_secs(35)
        });
        for gpu in [&mut self.gpu, &mut self.independent].into_iter().flatten() {
            if gpu.last_use.elapsed() >= Duration::from_secs(3) { gpu.source = None; }
        }
    }

    pub(crate) fn confirm_gpu(&mut self, call: &desktop::CallParams, epoch: u64, leased: bool, owns: bool) -> Frame {
        let result = (|| -> Result<Frame, String> {
            let v2 = call.op == "gpu_v2_confirm";
            if v2 && self.monitor_stream.as_ref().is_some_and(|m|m.has_pending(call)) {
                return self.confirm_monitor(call, epoch, leased, owns);
            }
            let gpu = if v2 { self.sources.iter_mut().find(|g| !g.observe && g.pending.as_ref().is_some_and(|p| p.name == call.text && p.ticks.to_string() == call.key)) }
                else { self.gpu.as_mut() }.ok_or("窗口已失效")?;
            let pending = gpu.pending.as_ref().ok_or("没有待确认的窗口帧")?;
            if pending.name != call.text || pending.ticks.to_string() != call.key || pending.epoch != epoch
                || (gpu.scope.is_some() && !gpu.live.valid_pending(pending.luid, &call.button))
                || (gpu.scope.is_some() && leased && pending.fence.is_none())
                || pending.fence != self.input_fence || pending.fence.is_some_and(|(_, floor)| pending.ticks <= floor)
                || (pending.fence.is_some() && self.input_gpu.as_ref() != Some(&gpu.token))
                || (leased && pending.owner != self.input_source) || (!gpu.live.follow && pending.began.elapsed() >= Duration::from_secs(5))
                || if v2 { gpu.pinned != Some(pending.luid) || gpu.source.as_ref().map(WindowSource::luid) != gpu.pinned
                    || (!pending.lease.is_empty() && (!owns || pending.lease != call.button)) || (leased && pending.owner.is_empty() && pending.lease.is_empty()) }
                else { active_adapter(&call.id)? != pending.luid } { return Err("窗口帧确认已过期或不属于当前流".into()); }
            let target = gpu.target.clone();
            let input_gpu = gpu.token.clone();
            let pending = gpu.pending.take().ok_or("窗口帧已确认")?;
            if let Some(scope) = gpu.scope { scope.verify_capture(&target)?; } else { target.verify()?; }
            let (_, _, crop) = target.window.geometry()?;
            let pinned = v2 && gpu.live.follow && input_gpu.starts_with("win3:");
            let changed = pinned && !gpu.live.same_generation();
            let (width, height) = gpu.scope.and_then(|s| s.monitor).map_or((crop[2] as i32, crop[3] as i32), |(_, w, h)| (w as i32, h as i32));
            if gpu.scope.is_some() {
                if !gpu.live.valid_pending(pending.luid, &call.button) { return Err("SKY_FOREGROUND_CHANGED".into()); }
                gpu.live.confirmed(pending.ticks);
            }
            let view_only = pinned && (!gpu.live.same_generation() || target.verify().is_err() || !target.sky_focus_safe());
            if changed || view_only { self.last = None; }
            let (token, seq) = if view_only {
                self.sequence += 1;
                ("window-only".to_owned(), self.sequence)
            } else { self.record_bound(&target) };
            self.sky_confirmation = pending.fence.map(|release| SkyConfirmation {
                lease: pending.lease, frame: seq, release, ticks: pending.ticks,
            });
            self.latest_input = (!view_only).then_some((target, pending.began));
            self.input_source = pending.owner;
            self.input_gpu = Some(input_gpu);
            Ok(Frame::McpReply { id: call.id.clone(), ok: true, error: String::new(), width, height,
                source_width: width, source_height: height, frame_seq: seq, captured_at_ms: pending.time,
                frame_timing_us: None,
                data: call.key.clone(), window_binding: Some(token) })
        })();
        result.unwrap_or_else(|error| desktop::fail_reply(&call.id, error))
    }

    // Authenticated, read-only whole-monitor snapshot. A fresh WGC session is scoped
    // to this request: it can provide a first frame for an otherwise static desktop.
    // No main-controller renderer, preview consumer, cached frame or input binding.
    pub(crate) fn gpu_desktop_snapshot(&mut self, call: &desktop::CallParams, current: impl Fn() -> bool) -> Frame {
        let result = (|| -> Result<Frame,String> {
            let info = matches!(call.op.as_str(), "gpu_desktop_snapshot_info" | "gpu_desktop_stream_info_v1");
            if !valid_desktop_snapshot_request(call) { return Err("MCP_DESKTOP_INVALID_REQUEST".into()); }
            if call.op == "gpu_desktop_stream_close_v1" {
                self.desktop_readers.retain_mut(|r| r.remove(&call.text));
                return Ok(desktop::reply_data(call.id.clone(), "closed".into()));
            }
            let _dpi = PhysicalPixels::enter()?;
            let report = self.capture_report();
            let verify_desktop = || {
                if !current() { return Err("MCP_DESKTOP_SESSION_CHANGED".to_string()); }
                if !crate::gpu_direct_capture::interactive_desktop(|_, _| {}) {
                    return Err("MCP_DESKTOP_NOT_INTERACTIVE".into());
                }
                Ok(())
            };
            verify_desktop()?;
            let (monitor, w, h) = wgc_capture::query_primary_monitor_info().monitor.ok_or("MCP_DESKTOP_MONITOR_UNAVAILABLE")?;
            let (width, height) = (w as i32, h as i32);
            if info {
                let luid = wgc_capture::desktop_snapshot_luid(&report)?;
                verify_desktop()?;
                return Ok(desktop_snapshot_reply(call, width, height, 0, desktop::now_ms(), luid));
            }
            let luid = parse_adapter(&call.key)?;
            if (width, height) != (call.width, call.height) { return Err("MCP_DESKTOP_SIZE_CHANGED".into()); }
            let same_target = || {
                verify_desktop()?;
                if wgc_capture::query_primary_monitor_info().monitor != Some((monitor, w, h)) {
                    return Err("MCP_DESKTOP_SIZE_CHANGED".into());
                }
                Ok(())
            };
            // Take the clock before subscribing. An older surface or an expired/cancelled
            // request must never be presented as a fresh frame.
            let after = wgc_capture::export::ticks()?;
            let deadline = Instant::now() + Duration::from_millis(2300);
            let cancelled = || !current();
            let crop = [0, 0, w as usize, h as usize];
            let stamp = if call.op == "gpu_desktop_stream_read_v1" {
                let source = DesktopReader::acquire(&mut self.desktop_readers, call, (monitor,w,h), luid, report)?;
                let poll = Instant::now() + Duration::from_millis(200);
                match source.next_with_budget(after, crop, &call.text, true, None, poll, deadline, &same_target, Some(&cancelled)) {
                    Err(e) if e == wgc_capture::export::NO_NEW_FRAME => {
                        // A static desktop may not signal. Only retry a pre-copy miss, never a failed write.
                        same_target()?;
                        source.fresh_sample()?.next_until(after, crop, &call.text, false, None, deadline, &same_target, Some(&cancelled))?
                    }
                    result => result?,
                }
            } else {
                let mut source = WindowSource::new_monitor(monitor, width, height, luid, report, call.exclude_cursor)?;
                source.next_until(after, crop, &call.text, false, None, deadline, &same_target, Some(&cancelled))?
            };
            same_target()?;
            let (seq, time) = stamp.for_delivery(|_| current())?;
            Ok(desktop_snapshot_reply(call, width, height, seq, time, seq))
        })();
        result.unwrap_or_else(|error| desktop::fail_reply(&call.id, error))
    }

    pub(crate) fn gpu_frame(&mut self, call: &desktop::CallParams, exe: Option<&str>, epoch: u64,
                            leased: bool, png_owner: bool, mut timing: Option<&mut wgc_capture::export::CaptureTimes>,
                            current: impl FnOnce(i64) -> bool) -> Frame {
        let owner = if call.op == "gpu_control" { call.text.as_str() } else { "" };
        let authorize = exe.is_some() && (call.op == "gpu_control" || (call.op == "gpu_png" && (!leased || png_owner)));
        if self.input_fence.is_some() && (!leased || !authorize) {
            return desktop::fail_reply(&call.id, "WINDOW_INPUT_FENCE_INVALID");
        }
        if authorize && leased && self.input_source != owner {
            return desktop::fail_reply(&call.id, "此窗口输入租约属于另一个读取流");
        }
        let began = Instant::now();
        let independent = matches!(call.op.as_str(), "gpu_window_info" | "gpu_window_read");
        let info = matches!(call.op.as_str(), "gpu_info" | "gpu_window_info");
        let report = self.capture_report();
        let state = if independent { &mut self.independent } else { &mut self.gpu };
        let result = (|| -> Result<Frame, String> {
            let luid = if independent {
                if exe.is_none() || leased || !call.button.is_empty() {
                    return Err("独立窗口流要求只读、指定窗口且无输入租约".into());
                }
                if info {
                    let id = parse_adapter(&call.key)?;
                    wgc_capture::verify_hardware_adapter(id)?;
                    id
                } else {
                    state.as_ref().and_then(|g| g.pinned).ok_or("独立窗口未绑定显卡")?
                }
            } else { active_adapter(&call.id)? };
            let _dpi = PhysicalPixels::enter()?;
            let mut binding = None;
            let (width, height) = if let Some(name) = exe {
                if !validate_exe(name) { return Err("需要确切的进程文件名".into()); }
                let window = wgc_capture::export::measured(
                    timing.as_deref_mut().map(|t| &mut t.identity), || identify(name))?;
                let (_, _, crop) = window.geometry()?;
                let target = BoundWindow { window, exe: name.to_ascii_lowercase(), life: None };
                let pinned = independent.then_some(luid);
                if state.as_ref().map(|g| (&g.target, g.pinned)) != Some((&target, pinned)) {
                    if !info || leased { return Err("目标窗口或显卡变化，请重新打开订阅".into()); }
                    if independent && state.as_ref().is_some_and(|g| g.last_use.elapsed() < Duration::from_secs(3)) {
                        return Err("独立采集器正在使用其他窗口或显卡".into());
                    }
                    *state = Some(GpuWindow { live: Default::default(), scope: None, target, pinned, token: secret::base64_encode(&secret::random_bytes(24)),
                        source: None, last_use: began, pending: None, observe: false, sky_frame: None });
                }
                binding = state.as_ref().map(|g| g.token.clone());
                (crop[2] as i32, crop[3] as i32)
            } else {
                let observation = wgc_capture::query_primary_monitor_info();
                if let Some(wgc_capture::MonitorProbeFailure::QueryFailed(code)) = observation.failure {
                    report("monitor_probe_get_info", wgc_capture::WgcNativeCode::Win32(code));
                }
                let (_, width, height) = observation.monitor.ok_or("主显示器不可用")?;
                (width as i32, height as i32)
            };
            if info {
                return Ok(Frame::McpReply { id: call.id.clone(), ok: true, error: String::new(), width, height,
                    source_width: width, source_height: height, frame_seq: 0, captured_at_ms: desktop::now_ms(),
                    frame_timing_us: None,
                    data: luid.to_string(), window_binding: binding });
            }
            if (width, height) != (call.width, call.height) || !valid_slot(&call.text)
                || binding.as_deref().unwrap_or("") != call.key { return Err("显存绑定、尺寸或目标不符".into()); }
            let persistent = matches!(call.op.as_str(), "gpu_read" | "gpu_control" | "gpu_window_read");
            let stamp = if exe.is_some() {
                let gpu = state.as_mut().ok_or("未绑定窗口")?;
                let (w,h,crop) = gpu.target.window.geometry()?;
                if gpu.source.as_ref().is_some_and(|s| s.luid() != luid) { return Err("显卡已改变".into()); }
                let after = wgc_capture::export::ticks()?.max(self.input_fence.map_or(0, |(_, t)| t));
                if gpu.source.is_none() {
                    gpu.source = Some(WindowSource::new(gpu.target.window.hwnd, w, h, luid, report)?);
                }
                let result = gpu.source.as_mut().ok_or("采集器未就绪")?
                    .next(after, crop, &call.text, persistent, timing, || gpu.target.verify());
                gpu.last_use = Instant::now();
                if result.is_err() { gpu.source = None; }
                result?
            } else if call.exclude_cursor {
                let (monitor, w, h) = wgc_capture::query_primary_monitor_info().monitor.ok_or("主显示器不可用")?;
                if (w as i32, h as i32) != (width, height) { return Err("主显示器分辨率变化".into()); }
                let after = wgc_capture::export::ticks()?;
                let mut source = WindowSource::new_monitor(monitor, width, height, luid, report, true)?;
                source.next(after, [0, 0, w as usize, h as usize], &call.text, persistent, timing, || {
                    if !crate::gpu_direct_capture::interactive_desktop(|_, _| {}) {
                        return Err("桌面已切换或取帧过期".into());
                    }
                    Ok(())
                })?
            } else {
                export_frame(call.text.clone(), width as u32, height as u32, persistent, &call.id, timing)?
            };
            if (!independent && active_adapter(&call.id)? != luid) || began.elapsed() >= Duration::from_secs(5) {
                return Err("采集时显卡变化或帧已过期".into());
            }
            let (ticks, time) = stamp.for_delivery(current)?;
            if authorize {
                let gpu = state.as_mut().ok_or("窗口已失效")?;
                gpu.pending = Some(Pending { fence: self.input_fence, name: call.text.clone(), owner: owner.into(), epoch, began, ticks, time, luid, lease: String::new() });
                // Withhold the input binding until the controller confirms delivery.
                binding = None;
            }
            Ok(Frame::McpReply { id: call.id.clone(), ok: true, error: String::new(), width, height,
                source_width: width, source_height: height, frame_seq: ticks, captured_at_ms: time,
                frame_timing_us: None,
                data: ticks.to_string(), window_binding: binding })
        })();
        result.unwrap_or_else(|error| {
            if exe.is_some() && matches!(call.op.as_str(), "gpu_read" | "gpu_control" | "gpu_png" | "gpu_window_read") {
                if let Some(gpu) = state { gpu.source = None; }
            }
            desktop::fail_reply(&call.id, error)
        })
    }
}
fn valid_desktop_snapshot_request(call: &desktop::CallParams) -> bool {
    if !call.button.is_empty() { return false; }
    match call.op.as_str() {
        "gpu_desktop_snapshot_info" | "gpu_desktop_stream_info_v1" => call.text.is_empty() && call.key.is_empty() && call.width == 0 && call.height == 0,
        "gpu_desktop_snapshot_png" | "gpu_desktop_stream_read_v1" => valid_slot(&call.text) && parse_adapter(&call.key).is_ok() && call.width > 0 && call.height > 0,
        "gpu_desktop_stream_close_v1" => valid_slot(&call.text) && call.key.is_empty() && call.width == 0 && call.height == 0,
        _ => false,
    }
}

#[test]
fn desktop_snapshot_is_read_only_and_never_accepts_an_arbitrary_writer() {
    let mut request = desktop::CallParams { id: String::new(), op: "gpu_desktop_snapshot_info".into(),
        x: 0, y: 0, end_x: 0, end_y: 0, width: 0, height: 0, max_width: 0, delta: 0,
        scancode: 0, extended: false, hold_ms: 0, button: String::new(), key: String::new(), text: String::new(),
        exclude_cursor: false };
    assert!(valid_desktop_snapshot_request(&request));
    request.op = "gpu_desktop_snapshot_png".into();
    request.key = "42".into();
    request.width = 64;
    request.height = 64;
    request.text = r"Global\YomoriFrame_00112233445566778899aabbccddeeff".into();
    assert!(valid_desktop_snapshot_request(&request));
    request.button = "fixture-lease".into();
    assert!(!valid_desktop_snapshot_request(&request));
    request.button.clear();
    request.op = "gpu_desktop_stream_read_v1".into();
    assert!(valid_desktop_snapshot_request(&request));
    request.op = "gpu_desktop_stream_close_v1".into();
    assert!(!valid_desktop_snapshot_request(&request));
    request.width = 0;
    request.height = 0;
    request.key.clear();
    assert!(valid_desktop_snapshot_request(&request));
    let mut frames = WindowFrames::default();
    let reply = frames.gpu_desktop_snapshot(&request, || panic!("close should never capture"));
    assert!(matches!(reply, Frame::McpReply { ok: true, data, .. } if data == "closed"));
    assert!(frames.desktop_readers.is_empty() && frames.input_gpu.is_none());
    request.text = r"Global\other application's resource".into();
    assert!(!valid_desktop_snapshot_request(&request));
}

fn desktop_snapshot_reply(call: &desktop::CallParams, width: i32, height: i32, frame_seq: i64, captured_at_ms: i64, data: i64) -> Frame {
    Frame::McpReply { id: call.id.clone(), ok: true, error: String::new(), width, height,
        source_width: width, source_height: height, frame_seq, captured_at_ms, frame_timing_us: None,
        data: data.to_string(), window_binding: None }
}

#[path = "window_gpu_v2.rs"]
mod v2;
#[path = "sky_probe.rs"]
mod sky_probe;
pub(super) fn parse_adapter(value: &str) -> Result<i64, String> {
    value.parse::<i64>().ok().filter(|v| *v != 0 && v.to_string() == value)
        .ok_or_else(|| "需要明确指定硬件适配器 LUID".into())
}

#[test]
fn explicit_adapter_rejects_implicit_or_ambiguous_values() {
    for invalid in ["", "0", "-0", " 1", "01", "+1", "9223372036854775808"] {
        assert!(parse_adapter(invalid).is_err());
    }
    assert_eq!(parse_adapter("-123"), Ok(-123));
}

#[test]
fn standalone_rejects_missing_target_lease_and_unbound_read_before_capture() {
    let mut frames = WindowFrames::default();
    for (op, exe, leased, button, expected) in [
        ("gpu_window_info", None, false, "", "独立窗口流要求"),
        ("gpu_window_info", Some("test.exe"), true, "", "独立窗口流要求"),
        ("gpu_window_read", Some("test.exe"), false, "lease", "独立窗口流要求"),
        ("gpu_window_info", Some("test.exe"), false, "", "需要明确指定"),
        ("gpu_window_read", Some("test.exe"), false, "", "独立窗口未绑定"),
    ] {
        let call = desktop::CallParams { id: "probe".into(), op: op.into(), button: button.into(),
            key: String::new(), text: String::new(), x: 0, y: 0, end_x: 0, end_y: 0,
            width: 0, height: 0, max_width: 0, delta: 0, scancode: 0, extended: false, hold_ms: 0,
            exclude_cursor: false };
        let result = frames.gpu_frame(&call, exe, 0, leased, false, None, |_| panic!("unexpected delivery"));
        assert!(matches!(result, Frame::McpReply { ok: false, error, .. } if error.starts_with(expected)));
        assert!(frames.independent.is_none() && frames.gpu.is_none() && frames.latest_input.is_none());
    }
}
