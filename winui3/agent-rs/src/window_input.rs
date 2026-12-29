//! One exclusive MCP input owner in the agent's Windows session.
use crate::desktop::{self, CallParams, InputSendFailure, WindowButton, WindowPointer};
use crate::log::AgentLog;
use crate::proto::WindowInput;
use crate::secret;
use crate::window_capture::{BoundWindow, WindowFrames};
use std::collections::BTreeMap;
use std::sync::Arc;
use std::time::{Duration, Instant};

const LEASE_TERM: Duration = Duration::from_secs(5);
const RELEASE_PENDING: &str = "未确认释放全部租约输入；代理正在重试，拒绝新输入";
pub(crate) const CAPABILITY: &str = "window_input_v1";
pub(crate) const V2: &str = "window_input_v2";
#[path = "window_click.rs"]
mod click;
#[path = "sky_action.rs"]
pub(crate) mod sky_action;
#[path = "automation.rs"]
pub(crate) mod automation;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Held {
    Key(u16, bool),
    Button(WindowButton),
}

impl Held {
    #[cfg(test)]
    fn dispatch(self, _up: bool) -> Result<(), InputSendFailure> {
        panic!("unit tests must inject a fake input sink");
    }

    #[cfg(not(test))]
    fn dispatch(self, up: bool) -> Result<(), InputSendFailure> {
        match self {
            Self::Key(sc, ex) => desktop::send_key(sc, ex, up),
            Self::Button(button) => desktop::send_button(button, up),
        }
    }

    fn parse(action: &str, call: &CallParams) -> Result<Self, String> {
        if action.starts_with("mouse_") {
            return Ok(Self::Button(match call.button.as_str() {
                "left" => WindowButton::Left, "right" => WindowButton::Right, "middle" => WindowButton::Middle,
                _ => return Err("需要 left、right 或 middle 鼠标键".to_string()),
            }));
        }
        let keys = desktop::parse_key_chord(&call.key, call.scancode, call.extended)?;
        if let [(sc, extended)] = keys.as_slice() { Ok(Self::Key(*sc, *extended)) }
        else { Err("每次按下或松开只能指定一个键".to_string()) }
    }
}

#[derive(Default)]
struct HeldInputs(Vec<Held>);

impl HeldInputs {
    fn press(&mut self, input: Held, send: impl FnOnce(Held, bool) -> Result<(), String>) -> Result<(), String> {
        self.press_for(input, false, send)
    }
    fn press_for(&mut self, input: Held, live: bool, send: impl FnOnce(Held, bool) -> Result<(), String>) -> Result<(), String> {
        if self.0.contains(&input) { return Err("此键鼠已经按下".to_string()); }
        if !live && self.0.len() >= 16 { return Err("同时按住的键鼠数量已达上限".to_string()); }
        send(input, false)?;
        self.0.push(input);
        Ok(())
    }

    fn release(&mut self, input: Held, send: impl FnOnce(Held, bool) -> Result<(), String>) -> Result<(), String> {
        let idx = self.0.iter().position(|key| *key == input).ok_or("此租约没有按住该键鼠")?;
        send(input, true)?;
        self.0.remove(idx);
        Ok(())
    }

    fn clear(&mut self, mut send: impl FnMut(Held, bool) -> Result<(), InputSendFailure>) -> Vec<InputSendFailure> {
        let mut failures = Vec::new();
        for index in (0..self.0.len()).rev() {
            match send(self.0[index], true) {
                Ok(()) => { self.0.remove(index); }
                Err(failure) => failures.push(failure),
            }
        }
        failures
    }
}

struct ReleaseFailure {
    count: i32,
    first: Instant,
    reported: Instant,
}

struct Lease {
    id: String,
    binding: String,
    target: BoundWindow,
    expires: Instant,
    releasing: bool,
    held: HeldInputs,
    detached: bool,
    origin_request: String,
    sky_source: Option<String>,
    release_failures: BTreeMap<u32, ReleaseFailure>,
}

impl Lease {
    fn report_release_failures(&mut self, log: Option<&AgentLog>, failures: &[InputSendFailure], now: Instant) {
        let Some(log) = log else { return; };
        let mut counts = BTreeMap::<u32, i32>::new();
        for failure in failures { *counts.entry(failure.code).or_default() += 1; }
        for (code, count) in counts {
            use std::collections::btree_map::Entry;
            match self.release_failures.entry(code) {
                Entry::Vacant(entry) => {
                    entry.insert(ReleaseFailure { count, first: now, reported: now });
                    log.trace("agent_window_release_native", &self.origin_request, count, i64::from(code), 0);
                }
                Entry::Occupied(mut entry) => {
                    let failure = entry.get_mut();
                    failure.count = failure.count.saturating_add(count);
                    if now.duration_since(failure.reported) >= Duration::from_secs(60) {
                        failure.reported = now;
                        log.trace("agent_window_release_retry", &self.origin_request, failure.count, i64::from(code),
                            now.duration_since(failure.first).as_millis() as u64);
                    }
                }
            }
        }
    }

    fn report_released(&self, log: Option<&AgentLog>, now: Instant) {
        if let Some(log) = log {
            for (&code, failure) in &self.release_failures {
                log.trace("agent_window_release_recovered", &self.origin_request, failure.count, i64::from(code),
                    now.duration_since(failure.first).as_millis() as u64);
            }
        }
    }
}

#[derive(Default)]
pub(crate) struct InputState {
    pub(crate) live_window_ticket: Option<String>,
    desk_ticket: Option<(String,std::sync::Weak<std::sync::atomic::AtomicBool>)>,
    automation: Option<automation::Owner>,
    lease: Option<Lease>,
    click: Option<click::Pending>,
    sequence: i64,
    last_release: Option<(i64, i64)>,
    pub(crate) release_gpu: Option<String>,
    last_move: Option<(i64, i64, String)>,
    epoch: u64,
    video_epoch: u64,
    last_closed: Option<String>,
    log: Option<Arc<AgentLog>>,
}

impl InputState {
    pub(crate) fn with_log(log: Arc<AgentLog>) -> Self {
        Self { log: Some(log), ..Self::default() }
    }

    pub(crate) fn click_once(&mut self, target: BoundWindow, request: &str) -> Result<(), String> {
        self.click_with(target, request, Held::dispatch)
    }
    fn click_with(&mut self, target: BoundWindow, request: &str, mut send: impl FnMut(Held, bool) -> Result<(), InputSendFailure>) -> Result<(), String> {
        if self.blocks_legacy() { return Err("WINDOW_BUSY".into()); }
        let mut held = HeldInputs::default();
        held.press(Held::Button(WindowButton::Left), |input, up| send_logged(input, up, &mut send))?;
        let failures = held.clear(send);
        if !failures.is_empty() {
            let now = Instant::now();
            let mut lease = Lease { id: secret::base64_encode(&secret::random_bytes(24)), binding: String::new(),
                target, expires: now, releasing: true, held, detached: true,
                origin_request: request.to_owned(), sky_source: None, release_failures: BTreeMap::new() };
            lease.report_release_failures(self.log.as_deref(), &failures, now);
            self.lease = Some(lease);
            return Err("POINTER_DISPATCHED_RELEASE_PENDING".into());
        }
        Ok(())
    }
    pub(crate) fn epoch(&self) -> u64 { self.epoch }
    pub(crate) fn video_epoch(&self) -> u64 { self.video_epoch }

    // Only the verified foreground path may retire control evidence without
    // cancelling a video source. Never transfer a lease or pending click.
    pub(crate) fn retire_for_foreground(&mut self) -> Result<(), String> {
        if !self.recovery_clear() { return Err("WINDOW_BUSY".into()); }
        self.retire_control();
        Ok(())
    }
    pub(crate) fn blocks_legacy(&self) -> bool { self.lease.is_some() || self.automation.is_some() }
    pub(crate) fn capture_leased(&self) -> bool { self.lease.is_some() }
    pub(crate) fn recovery_clear(&self) -> bool { !self.blocks_legacy() && self.click.is_none() }
    pub(crate) fn owns_lease(&self, id: &str) -> bool {
        self.lease.as_ref().is_some_and(|l| !l.releasing && l.id == id && l.expires > Instant::now())
    }

    // A failed supervised action must never stop an unrelated lease or video publisher.
    // Acquisition without a reply uses the same origin id on the serialized worker.
    pub(crate) fn abort_sky(&mut self, origin: &str, source: &str, id: &str) -> Result<(), String> {
        let Some(lease) = self.lease.as_mut() else { return Ok(()); };
        if origin.is_empty() || source.is_empty() || lease.origin_request != origin
            || lease.sky_source.as_deref() != Some(source) || (!id.is_empty() && lease.id != id) {
            return Err("SKY_LEASE_CHANGED".into());
        }
        lease.releasing = true;
        let failures = lease.held.clear(Held::dispatch);
        if !failures.is_empty() {
            lease.report_release_failures(self.log.as_deref(), &failures, Instant::now());
            return Err(RELEASE_PENDING.into());
        }
        self.last_closed = self.lease.take().map(|l| l.id);
        self.retire_control();
        Ok(())
    }

    fn sky_confirmed(&self, frames: &WindowFrames, input: &WindowInput) -> bool {
        let Some(proof) = frames.sky_confirmation.as_ref() else { return false; };
        self.last_release == Some(proof.release) && proof.ticks > proof.release.1
            && input.frame_seq == Some(proof.frame) && input.lease_id.as_deref() == Some(proof.lease.as_str())
            && self.release_gpu.is_some() && self.release_gpu == frames.input_gpu
    }

    pub(crate) fn stop(&mut self) -> Result<(), String> {
        self.stop_with(Held::dispatch)
    }

    // The watchdog can finish a failed release after reconnect. The old
    // connection must not leave a receipt in the new connection in that case.
    pub(crate) fn disconnect(&mut self) -> Result<(), String> {
        self.disconnect_with(Held::dispatch)
    }

    fn disconnect_with(&mut self, send: impl FnMut(Held, bool) -> Result<(), InputSendFailure>) -> Result<(), String> {
        self.last_closed = None;
        if let Some(lease) = &mut self.lease { lease.detached = true; }
        self.stop_with(send)
    }

    fn stop_with(&mut self, send: impl FnMut(Held, bool) -> Result<(), InputSendFailure>) -> Result<(), String> {
        self.stop_at(Instant::now(), send)
    }

    fn retire_control(&mut self) {
        self.desk_ticket=None;
        self.live_window_ticket=None;
        self.epoch = self.epoch.wrapping_add(1);
        self.last_release = None;
        self.release_gpu = None;
        self.last_move = None;
    }

    fn stop_at(&mut self, now: Instant, send: impl FnMut(Held, bool) -> Result<(), InputSendFailure>) -> Result<(), String> {
        self.stop_automation(None)?;
        self.video_epoch = self.video_epoch.wrapping_add(1);
        self.retire_control();
        let interrupted = self.click.take();
        if let Some(lease) = &mut self.lease {
            lease.releasing = true;
            let failures = lease.held.clear(send);
            if let Some(click) = interrupted {
                click.interrupt(failures.is_empty(), &lease.target);
            }
            if !failures.is_empty() {
                lease.report_release_failures(self.log.as_deref(), &failures, now);
                return Err(RELEASE_PENDING.to_owned());
            }
            lease.report_released(self.log.as_deref(), now);
            self.last_closed = self.lease.take().filter(|l| !l.detached).map(|l| l.id);
        }
        Ok(())
    }

    pub(crate) fn tick(&mut self) -> Result<(), String> {
        self.watch_automation()?;
        self.tick_with(Instant::now(), BoundWindow::verify, Held::dispatch)
    }

    fn tick_with(
        &mut self, now: Instant, verify: impl FnOnce(&BoundWindow) -> Result<(), String>,
        send: impl FnMut(Held, bool) -> Result<(), InputSendFailure>,
    ) -> Result<(), String> {
        let Some(lease) = &self.lease else { return Ok(()); };
        if lease.releasing || lease.expires <= now { return self.stop_at(now, send); }
        if lease.held.0.is_empty() { return Ok(()); }
        let _request = crate::session::WindowWgcRequest::enter(&lease.origin_request);
        if verify(&lease.target).is_err() {
            if let Some(log) = &self.log {
                log.trace("agent_window_release_target_lost", &lease.origin_request, lease.held.0.len() as i32, 0, 0);
            }
            return self.stop_at(now, send);
        }
        self.release_due(now, send)
    }

    fn checked_target<'a>(&mut self, frames: &'a WindowFrames, input: &WindowInput,
        epoch: u64, observed_epoch: Option<u64>, busy: bool) -> Result<&'a BoundWindow, String> {
        if busy { return Err("该通道正在执行代理任务".to_string()); }
        if self.epoch != epoch || observed_epoch != Some(epoch) { return Err("请在上次停止或租约到期后重新观察窗口".to_string()); }
        let binding = input.binding.as_deref();
        let target = frames.for_input(binding, input.frame_seq)?;
        if self.lease.as_ref().is_some_and(|l| l.sky_source != input.control_source) { return Err("SKY_SOURCE".into()); }
        if input.control_source.is_some() || input.action.starts_with("sky_") || frames.supervised_source() {
            if input.control_source.is_none() || input.control_source != frames.input_gpu || !frames.supervised_source()
                || !matches!(input.action.as_str(), "sky_scene" | "acquire" | "sky_step" | "sky_end" | "sky_drop_empty") {
                return Err("SKY_SOURCE".into());
            }
        }
        if self.lease.as_ref().is_some_and(|lease| &lease.target != target || binding != Some(lease.binding.as_str())) || target.verify().is_err() {
            self.stop()?;
            return Err("绑定的窗口已改变，请重新观察".to_string());
        }
        Ok(target)
    }

    pub(crate) fn fence(&self, seq: i64) -> Option<(&String, i64)> {
        if let Some((n, time, source)) = &self.last_move {
            if *n == seq && self.owns_lease(&self.lease.as_ref()?.id) && self.click.is_none() {
                return Some((source, *time));
            }
        }
        Some((self.release_gpu.as_ref()?, self.release_floor(seq)?))
    }

    pub(crate) fn execute(
        &mut self, frames: &WindowFrames, input: &WindowInput, call: &CallParams, epoch: u64, observed_epoch: Option<u64>, busy: bool,
        trace: &mut Option<serde_json::Value>,
    ) -> Result<String, String> {
        self.tick()?;
        // This is only a receipt. Never dispatch, renew or revive an old frame.
        if input.action == "close" && self.lease.is_none() && self.last_closed.is_some()
            && self.last_closed == input.lease_id {
            return Ok(String::new());
        }
        if self.epoch != epoch { return Err("输入请求已被停止或租约已失效".to_string()); }
        if input.sky_gesture.is_some() { return Err("SKY_GESTURE_SCOPE".into()); }
        let action = input.action.as_str();
        if action == "sky_scene" {
            if self.lease.is_some() { return Err("SKY_BUSY".into()); }
            if input.binding.as_deref().is_some_and(|b| b.starts_with("desk3:")) {
                if busy || observed_epoch!=Some(epoch) || call.text!="unified_input_v1" {return Err("INPUT_TARGET".into());}
                let src=input.control_source.as_deref().ok_or("INPUT_SOURCE")?;
                let mods=self.desk_modifiers(src)?;
                return frames.desk_pointer(src,input.binding.as_deref().unwrap(),input.frame_seq.ok_or("INPUT_SOURCE")?,mods);
            }
            if let Some(src) = input.control_source.as_deref().filter(|s| s.starts_with("win3:")) {
                if busy || observed_epoch != Some(epoch) || call.text != "unified_input_v1"
                    || frames.input_gpu.as_deref() != Some(src) { return Err("INPUT_TARGET".into()); }
                let target = frames.for_input(input.binding.as_deref(), input.frame_seq)?;
                let (drag, mods) = self.automation_modifiers(target, Some(src))?;
                return frames.pinned_pointer(src, target, drag, mods);
            }
            let target = self.checked_target(frames, input, epoch, observed_epoch, busy)?;
            if matches!(call.text.as_str(), "sky_control_v3" | "unified_input_v1") {
                let (drag,modifiers) = self.automation_modifiers(target, input.control_source.as_deref())?;
                return frames.sky_pointer(target,drag,modifiers);
            }
            return Ok(frames.sky_scene(target, false, false)?.0.into());
        }
        if self.automation.is_some() { return Err("INPUT_BUSY".into()); }
        // A steering correction can supersede a gesture during acquire. A sky_step
        // attempt consumes observed_epoch in the serial worker, even on failure.
        if action == "sky_drop_empty" {
            let target = self.checked_target(frames, input, epoch, observed_epoch, busy)?;
            frames.sky_scene(target, false, false)?;
            if self.click.is_some() || self.last_release.is_some() || self.release_gpu.is_some()
                || !input.lease_id.as_deref().is_some_and(|id| self.owns_lease(id))
                || !self.lease.as_ref().is_some_and(|l| l.held.0.is_empty() && l.sky_source.is_some()
                    && !l.releasing && l.origin_request == call.key) { return Err("SKY_LEASE".into()); }
            self.last_closed = self.lease.take().map(|l| l.id);
            return Ok("unused".into());
        }
        // A successful step may relinquish its empty lease without retiring the supervised GPU source.
        // Epoch-changing stop is mandatory on any interruption; it cannot be used to resume this source.
        if action == "sky_end" {
            let target = self.checked_target(frames, input, epoch, observed_epoch, busy)?;
            frames.sky_scene(target, false, false)?;
            if self.click.is_some() || !input.lease_id.as_deref().is_some_and(|id| self.owns_lease(id))
                || !self.lease.as_ref().is_some_and(|l| l.held.0.is_empty()) || !self.sky_confirmed(frames, input) { return Err("SKY_LEASE".into()); }
            self.last_closed = self.lease.take().map(|l| l.id);
            self.last_release = None;
            self.release_gpu = None;
            return Ok("released".into());
        }
        if !matches!(action, "acquire" | "renew" | "close" | "key_down" | "key_up" | "mouse_down" | "mouse_up" | "move" | "wheel") {
            return Err("未知窗口输入动作".to_string());
        }
        if action != "acquire" {
            let lease = self.lease.as_ref().ok_or("没有有效输入租约")?;
            if input.lease_id.as_deref() != Some(lease.id.as_str()) { return Err("租约 ID 不匹配".to_string()); }
            if action == "close" { return self.stop().map(|()| String::new()); }
            if self.click.is_some() { return Err("WINDOW_CLICK_BUSY".into()); }
            if matches!(action, "key_up" | "mouse_up") {
                let key = Held::parse(action, call)?;
                let lease = self.lease.as_mut().unwrap();
                let mut failure = None;
                if let Err(err) = lease.held.release(key, |input, up| input.dispatch(up).map_err(|error| {
                    failure = Some(error);
                    crate::session::report_window_input_send(error.sent, error.code);
                    error.to_string()
                })) {
                    if let Some(error) = failure {
                        lease.releasing = true;
                        lease.report_release_failures(self.log.as_deref(), &[error], Instant::now());
                    }
                    return Err(err);
                }
                crate::gpu_direct_capture::notify_input_activity();
                return Ok(String::new());
            }
        } else if self.lease.is_some() {
            return Err("此通道已有输入租约或尚未确认释放".to_string());
        }
        let target = self.checked_target(frames, input, epoch, observed_epoch, busy)?;
        if action == "acquire" {
            let binding = input.binding.as_deref();
            let id = secret::base64_encode(&secret::random_bytes(24));
            self.last_closed = None;
            self.lease = Some(Lease { id: id.clone(), binding: binding.unwrap().to_owned(), target: target.clone(),
                expires: Instant::now() + LEASE_TERM, releasing: false, held: HeldInputs::default(), detached: false,
                origin_request: call.id.clone(), sky_source: input.control_source.clone(), release_failures: BTreeMap::new() });
            return Ok(id);
        }
        let lease = self.lease.as_mut().unwrap();
        if lease.expires <= Instant::now() {
            self.stop()?;
            return Err("输入租约已到期".to_string());
        }
        match action {
            "renew" => lease.expires = Instant::now() + LEASE_TERM,
            "key_down" | "mouse_down" => {
                let key = Held::parse(action, call)?;
                lease.held.press(key, |key, _| match key {
                    Held::Button(button) => target.pointer(call.x, call.y, WindowPointer::Down(button)),
                    Held::Key(..) => send_logged(key, false, Held::dispatch),
                })?;
            }
            "move" => return self.move_pointer(frames, call, target, trace),
            "wheel" => target.pointer(call.x, call.y, WindowPointer::Wheel(call.delta))?,
            _ => unreachable!(),
        }
        if !matches!(action, "renew") { crate::gpu_direct_capture::notify_input_activity(); }
        Ok(String::new())
    }
}

fn send_logged(input: Held, up: bool, send: impl FnOnce(Held, bool) -> Result<(), InputSendFailure>) -> Result<(), String> {
    send(input, up).map_err(|error| {
        crate::session::report_window_input_send(error.sent, error.code);
        error.to_string()
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    const REQUEST: &str = "6f01a102b303";

    fn failed(code: u32) -> InputSendFailure { InputSendFailure { sent: 0, expected: 1, code } }

    #[test]
    fn tracks_only_successful_down_and_does_not_repeat() {
        let mut inputs = HeldInputs::default();
        let key = Held::Key(42, true);
        assert!(inputs.press(key, |_, _| Err("dispatch failed".into())).is_err());
        assert!(inputs.0.is_empty());
        inputs.press(key, |k, up| { assert_eq!((k, up), (key, false)); Ok(()) }).unwrap();
        assert!(inputs.press(key, |_, _| panic!("duplicate must not dispatch")).is_err());
        inputs.release(key, |k, up| { assert_eq!((k, up), (key, true)); Ok(()) }).unwrap();
        assert!(inputs.release(key, |_, _| panic!("unmatched release")).is_err());
    }

    #[test]
    fn cleanup_releases_arbitrary_keys_in_reverse_and_retries_only_failures() {
        let button = Held::Button(WindowButton::Left);
        let mut inputs = HeldInputs(vec![Held::Key(0x1e, false), button, Held::Key(0x53, true)]);
        let key = Held::Key(0x53, true);
        let mut sent = Vec::new();
        let failures = inputs.clear(|input, up| {
            assert!(up);
            sent.push(input);
            if input == key { Err(failed(5)) } else { Ok(()) }
        });
        assert_eq!(failures.iter().map(|failure| failure.code).collect::<Vec<_>>(), [5]);
        assert_eq!(sent, [key, button, Held::Key(0x1e, false)]);
        assert_eq!(inputs.0, [key]);
        assert!(inputs.clear(|input, up| { assert_eq!((input, up), (key, true)); Ok(()) }).is_empty());
        assert!(inputs.0.is_empty());
    }

    fn holding(expires: Instant) -> InputState {
        InputState {
            lease: Some(Lease {
                id: "lease".into(), binding: "binding".into(), target: BoundWindow::fixture(),
                expires, releasing: false, held: HeldInputs(vec![Held::Key(0x11, false)]), detached: false,
                origin_request: REQUEST.to_owned(), sky_source: None, release_failures: BTreeMap::new(),
            }),
            ..InputState::default()
        }
    }

    #[test]
    fn sky_end_requires_exact_lease_sequence_and_strictly_later_frame() {
        use crate::window_capture::SkyConfirmation;
        let mut state = holding(Instant::now() + LEASE_TERM);
        state.last_release = Some((42, 700));
        state.release_gpu = Some("gpu".into());
        let mut frames = WindowFrames::default();
        frames.input_gpu = state.release_gpu.clone();
        let input = WindowInput { sky_gesture: None, action: "sky_end".into(), binding: Some("binding".into()),
            control_source: Some("gpu".into()), frame_seq: Some(55), lease_id: Some("lease".into()) };
        assert!(!state.sky_confirmed(&frames, &input));
        for (lease, frame, release, ticks, ok) in [
            ("lease", 55, (42, 700), 699, false), ("lease", 55, (42, 700), 700, false),
            ("other", 55, (42, 700), 701, false), ("lease", 54, (42, 700), 701, false),
            ("lease", 55, (41, 700), 701, false), ("lease", 55, (42, 700), 701, true),
        ] {
            frames.sky_confirmation = Some(SkyConfirmation { lease: lease.into(), frame, release, ticks });
            assert_eq!(state.sky_confirmed(&frames, &input), ok);
        }
        frames.input_gpu = Some("other".into());
        assert!(!state.sky_confirmed(&frames, &input));
    }

    #[test]
    fn late_sky_abort_preserves_replacement_lease_and_video() {
        let mut state = holding(Instant::now() + LEASE_TERM);
        state.lease.as_mut().unwrap().sky_source = Some("gpu".into());
        for (origin, source, id) in [("old", "gpu", ""), (REQUEST, "wrong", "lease"), (REQUEST, "gpu", "wrong")] {
            assert!(state.abort_sky(origin, source, id).is_err());
            assert!(state.owns_lease("lease"));
            assert_eq!((state.epoch(), state.video_epoch()), (0, 0));
        }
        state.lease.as_mut().unwrap().held.0.clear();
        state.abort_sky(REQUEST, "gpu", "lease").unwrap();
        assert!(state.recovery_clear());
        assert_eq!((state.epoch(), state.video_epoch()), (1, 0));
    }

    #[test]
    fn foreground_retires_fences_but_stop_and_disconnect_also_revoke_video() {
        let mut active = holding(Instant::now() + LEASE_TERM);
        assert!(active.retire_for_foreground().is_err());
        assert!(active.blocks_legacy());
        assert_eq!((active.epoch(), active.video_epoch()), (0, 0));
        let mut state = InputState::default();
        state.last_release = Some((1, 101));
        state.release_gpu = Some("gpu".into());
        state.last_move = Some((2, 202, "gpu".into()));
        state.retire_for_foreground().unwrap();
        assert_eq!((state.epoch(), state.video_epoch()), (1, 0));
        assert!(state.last_release.is_none() && state.release_gpu.is_none() && state.last_move.is_none());
        state.stop_with(|_, _| panic!()).unwrap();
        assert_eq!((state.epoch(), state.video_epoch()), (2, 1));
        state.disconnect_with(|_, _| panic!()).unwrap();
        assert_eq!((state.epoch(), state.video_epoch()), (3, 2));
    }

    #[test]
    fn click_deadline_and_cleanup_have_one_release_owner() {
        use crate::proto::Frame;
        for ms in [1, 60, 1000] {
            let now = Instant::now();
            let end = now + Duration::from_millis(ms);
            let mut state = holding(now + LEASE_TERM);
            let rx = click::fixture(&mut state, end, ms as i32);
            state.tick_with(now, |_| Ok(()), |_, _| panic!("early release")).unwrap();
            assert!(rx.try_recv().is_err());
            state.tick_with(end, |_| Ok(()), |key, up| {
                assert_eq!((key, up), (Held::Button(WindowButton::Left), true)); Ok(())
            }).unwrap();
            assert!(matches!(rx.try_recv(), Ok(Frame::McpReply { ok: true, .. })));
            assert!(state.release_floor(7).is_some() && state.release_floor(6).is_none());
            state.stop_with(|_, _| panic!("duplicate up")).unwrap();
            assert!(state.release_floor(7).is_none());
        }
    }

    #[test]
    fn interrupted_click_never_publishes_a_release_fence() {
        for reason in 0..4 {
            let now = Instant::now();
            let mut state = holding(now + LEASE_TERM);
            let rx = click::fixture(&mut state, now, 60);
            match reason {
                0 => state.stop_with(|_, _| Ok(())).unwrap(),
                1 => state.disconnect_with(|_, _| Ok(())).unwrap(),
                2 => state.tick_with(now, |_| Err("focus".into()), |_, _| Ok(())).unwrap(),
                _ => {
                    assert!(state.tick_with(now, |_| Ok(()), |_, _| Err(failed(5))).is_err());
                    assert!(state.blocks_legacy());
                    state.tick_with(now, |_| panic!(), |_, up| { assert!(up); Ok(()) }).unwrap();
                }
            }
            assert!(matches!(rx.try_recv(), Ok(crate::proto::Frame::McpReply { ok: false, .. })));
            assert!(state.release_floor(7).is_none() && !state.blocks_legacy());
            state.tick_with(now, |_| panic!(), |_, _| panic!("stale timer")).unwrap();
            assert!(rx.try_recv().is_err());
        }
    }

    #[test]
    fn move_and_click_fences_are_independent_and_revoked_together() {
        let mut state = holding(Instant::now() + LEASE_TERM);
        state.lease.as_mut().unwrap().held = HeldInputs::default();
        state.last_release = Some((1, 101));
        state.release_gpu = Some("gpu".into());
        state.last_move = Some((2, 202, "gpu".into()));
        assert_eq!(state.fence(1).map(|(_, t)| t), Some(101));
        assert_eq!(state.fence(2).map(|(_, t)| t), Some(202));
        state.last_move = Some((3, 303, "other".into()));
        assert!(state.fence(2).is_none());
        assert_eq!(state.fence(3).unwrap().0, "other");
        assert_eq!(state.fence(1).unwrap().0, "gpu");
        state.disconnect_with(|_, _| panic!()).unwrap();
        assert!(state.fence(1).is_none() && state.fence(3).is_none());
    }

    fn request(state: &mut InputState, action: &str, id: &str, epoch: u64) -> Result<String, String> {
        let input = WindowInput { sky_gesture: None, control_source: None, action: action.into(), binding: None, frame_seq: None, lease_id: Some(id.into()) };
        let call = CallParams { id: "test".into(), op: "window_input".into(), x: 0, y: 0, end_x: 0, end_y: 0,
            width: 0, height: 0, max_width: 0, delta: 0, scancode: 0, extended: false, hold_ms: 0,
            button: String::new(), key: String::new(), text: String::new(), exclude_cursor: false };
        state.execute(&WindowFrames::default(), &input, &call, epoch, None, false, &mut None)
    }

    #[test]
    fn expired_lease_acknowledges_only_its_close_without_advancing_epoch() {
        let now = Instant::now();
        let mut state = holding(now);
        state.lease.as_mut().unwrap().held.0.clear();
        // The request was queued before the watchdog ticked.
        assert_eq!(request(&mut state, "close", "lease", 0), Ok(String::new()));
        assert_eq!(request(&mut state, "close", "lease", 1), Ok(String::new()));
        assert_eq!(state.epoch(), 1);
        assert!(request(&mut state, "close", "unknown", 1).is_err());
        assert!(request(&mut state, "renew", "lease", 1).is_err());
        let mut new_lease = holding(now + LEASE_TERM).lease.unwrap();
        new_lease.held.0.clear();
        new_lease.id = "replacement".into();
        state.lease = Some(new_lease);
        assert!(request(&mut state, "close", "lease", 1).is_err());
        assert!(state.owns_lease("replacement"));
    }

    #[test]
    fn close_receipt_requires_success_and_does_not_survive_disconnect() {
        let mut state = holding(Instant::now());
        assert!(state.stop_with(|_, _| Err(failed(5))).is_err());
        assert!(state.last_closed.is_none());
        state.stop_with(|_, up| { assert!(up); Ok(()) }).unwrap();
        assert_eq!(request(&mut state, "close", "lease", 2), Ok(String::new()));
        state.disconnect().unwrap();
        assert!(request(&mut state, "close", "lease", 3).is_err());
        let mut pending = holding(Instant::now());
        pending.lease.as_mut().unwrap().detached = true;
        pending.stop_with(|_, _| Ok(())).unwrap();
        assert!(pending.last_closed.is_none());
    }

    #[test]
    fn watchdog_cleans_up_expiry_and_target_loss() {
        let now = Instant::now();
        for (expiry, valid) in [(now, true), (now + LEASE_TERM, false)] {
            let mut state = holding(expiry);
            let mut sent = Vec::new();
            state.tick_with(now, |_| if valid { Ok(()) } else { Err("lost".into()) }, |key, up| {
                sent.push((key, up));
                Ok(())
            }).unwrap();
            assert_eq!(sent, [(Held::Key(0x11, false), true)]);
            assert!(!state.blocks_legacy());
            assert_eq!(state.epoch(), 1);
        }
    }

    #[test]
    fn stop_or_disconnect_keeps_failed_cleanup_isolated_until_retry() {
        let now = Instant::now();
        let mut a = holding(now + LEASE_TERM);
        let mut b = holding(now + LEASE_TERM);
        assert!(a.stop_with(|_, _| Err(failed(0))).is_err());
        assert!(a.blocks_legacy());
        assert!(!a.recovery_clear(), "pending cleanup must block queue resolution");
        assert_eq!(a.epoch(), 1);
        a.tick_with(now, |_| panic!("cleanup must not revalidate target"), |key, up| {
            assert_eq!((key, up), (Held::Key(0x11, false), true));
            Ok(())
        }).unwrap();
        assert!(!a.blocks_legacy());
        assert!(a.recovery_clear() && !b.recovery_clear());
        b.tick_with(now, |_| Ok(()), |_, _| panic!("other session must not release")).unwrap();
        assert!(b.blocks_legacy());
        assert_eq!(b.epoch(), 0);
    }

    #[test]
    fn release_failures_keep_request_after_disconnect_without_leaking_lease() {
        let folder = std::env::temp_dir().join(format!("yomori-window-release-log-{}", std::process::id()));
        std::fs::create_dir_all(&folder).unwrap();
        let log = Arc::new(AgentLog::for_test(folder.join("agent-test.log")));
        let now = Instant::now();
        let mut state = holding(now + LEASE_TERM);
        state.log = Some(log.clone());
        let button = Held::Button(WindowButton::Left);
        let lease = state.lease.as_mut().unwrap();
        lease.id = "private-lease".into();
        lease.binding = "private-binding".into();
        lease.held.0.push(button);
        assert!(state.disconnect_with(|input, up| {
            assert!(up);
            Err(failed(if input == button { 0 } else { 5 }))
        }).is_err());
        let later = Instant::now() + Duration::from_secs(61);
        assert!(state.tick_with(later, |_| panic!("retries must not verify a retired target"), |input, up| {
            assert!(up);
            if input == button { Ok(()) } else { Err(failed(5)) }
        }).is_err());
        state.tick_with(later + Duration::from_secs(1), |_| panic!("retries must not verify a retired target"), |input, up| {
            assert!(up);
            assert_ne!(input, button);
            Ok(())
        }).unwrap();
        assert!(!state.blocks_legacy());
        assert!(state.last_closed.is_none());
        let lines = std::fs::read_to_string(log.path()).unwrap();
        for (stage, count, code) in [("native", 1, 0), ("native", 1, 5), ("retry", 2, 5), ("recovered", 1, 0), ("recovered", 2, 5)] {
            assert_eq!(lines.matches(&format!("agent_window_release_{stage} {REQUEST} {count} {code} ")).count(), 1);
        }
        assert!(!lines.contains("private-lease") && !lines.contains("private-binding"));
        std::fs::remove_dir_all(folder).unwrap();
    }

    #[test]
    fn click_failure_retains_cleanup_without_replaying_down() {
        let mut state = InputState::default();
        let mut calls = Vec::new();
        assert!(state.click_with(BoundWindow::fixture(), REQUEST, |_, up| {
            calls.push(up);
            if up { Err(failed(0)) } else { Ok(()) }
        }).is_err());
        assert!(state.blocks_legacy());
        assert!(state.click_with(BoundWindow::fixture(), REQUEST, |_, _| panic!()).is_err());
        state.stop_with(|_, up| { calls.push(up); Ok(()) }).unwrap();
        assert_eq!(calls, [false, true, true]);
        assert!(!state.blocks_legacy());
    }
}
