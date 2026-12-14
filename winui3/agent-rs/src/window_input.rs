//! One exclusive MCP input owner in the agent's Windows session.
use crate::desktop::{self, CallParams, WindowPointer};
use crate::proto::WindowInput;
use crate::secret;
use crate::window_capture::{BoundWindow, WindowFrames};
use std::time::{Duration, Instant};

const LEASE_TERM: Duration = Duration::from_secs(5);
pub(crate) const CAPABILITY: &str = "window_input_v1";

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Held {
    Key(u16, bool),
    Button(&'static str),
}

impl Held {
    #[cfg(test)]
    fn dispatch(self, _up: bool) -> Result<(), String> {
        panic!("unit tests must inject a fake input sink");
    }

    #[cfg(not(test))]
    fn dispatch(self, up: bool) -> Result<(), String> {
        match self {
            Self::Key(sc, ex) => desktop::send_key(sc, ex, up),
            Self::Button(button) => desktop::send_button(button, up),
        }
    }

    fn parse(action: &str, call: &CallParams) -> Result<Self, String> {
        if action.starts_with("mouse_") {
            return Ok(Self::Button(match call.button.as_str() {
                "left" => "left", "right" => "right", "middle" => "middle",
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
        if self.0.contains(&input) { return Err("此键鼠已经按下".to_string()); }
        if self.0.len() >= 16 { return Err("同时按住的键鼠数量已达上限".to_string()); }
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

    fn clear(&mut self, mut send: impl FnMut(Held, bool) -> Result<(), String>) -> Result<(), String> {
        for index in (0..self.0.len()).rev() {
            let input = self.0[index];
            if send(input, true).is_ok() { self.0.remove(index); }
        }
        if self.0.is_empty() { Ok(()) }
        else { Err("未确认释放全部租约输入；代理正在重试，拒绝新输入".to_string()) }
    }
}

struct Lease {
    id: String,
    binding: String,
    target: BoundWindow,
    expires: Instant,
    releasing: bool,
    held: HeldInputs,
    detached: bool,
}

#[derive(Default)]
pub(crate) struct InputState {
    lease: Option<Lease>,
    epoch: u64,
    last_closed: Option<String>,
}

impl InputState {
    pub(crate) fn click_once(&mut self, target: BoundWindow) -> Result<(), String> {
        self.click_with(target, Held::dispatch)
    }
    fn click_with(&mut self, target: BoundWindow, mut send: impl FnMut(Held,bool)->Result<(),String>) -> Result<(),String> {
        if self.blocks_legacy() { return Err("WINDOW_BUSY".into()); }
        let mut held = HeldInputs::default();
        held.press(Held::Button("left"), &mut send)?;
        if held.clear(send).is_err() {
            self.lease = Some(Lease { id: secret::base64_encode(&secret::random_bytes(24)), binding:String::new(),
                target, expires:Instant::now(), releasing:true, held, detached:true });
            return Err("POINTER_DISPATCHED_RELEASE_PENDING".into());
        }
        Ok(())
    }
    pub(crate) fn epoch(&self) -> u64 { self.epoch }
    pub(crate) fn blocks_legacy(&self) -> bool { self.lease.is_some() }
    pub(crate) fn owns_lease(&self, id: &str) -> bool {
        self.lease.as_ref().is_some_and(|l| !l.releasing && l.id == id && l.expires > Instant::now())
    }

    pub(crate) fn stop(&mut self) -> Result<(), String> {
        self.stop_with(Held::dispatch)
    }

    // The watchdog can finish a failed release after reconnect. The old
    // connection must not leave a receipt in the new connection in that case.
    pub(crate) fn disconnect(&mut self) -> Result<(), String> {
        self.last_closed = None;
        if let Some(lease) = &mut self.lease { lease.detached = true; }
        self.stop()
    }

    fn stop_with(&mut self, send: impl FnMut(Held, bool) -> Result<(), String>) -> Result<(), String> {
        self.epoch = self.epoch.wrapping_add(1);
        if let Some(lease) = &mut self.lease {
            lease.releasing = true;
            lease.held.clear(send)?;
            self.last_closed = self.lease.take().filter(|l| !l.detached).map(|l| l.id);
        }
        Ok(())
    }

    pub(crate) fn tick(&mut self) -> Result<(), String> {
        self.tick_with(Instant::now(), BoundWindow::verify, Held::dispatch)
    }

    fn tick_with(
        &mut self, now: Instant, verify: impl FnOnce(&BoundWindow) -> Result<(), String>,
        send: impl FnMut(Held, bool) -> Result<(), String>,
    ) -> Result<(), String> {
        if self.lease.as_ref().is_some_and(|lease| lease.releasing || lease.expires <= now
            || (!lease.held.0.is_empty() && verify(&lease.target).is_err())) {
            self.stop_with(send)?;
        }
        Ok(())
    }

    pub(crate) fn execute(
        &mut self, frames: &WindowFrames, input: &WindowInput, call: &CallParams, epoch: u64, observed_epoch: Option<u64>, busy: bool,
    ) -> Result<String, String> {
        self.tick()?;
        // This is only a receipt. Never dispatch, renew or revive an old frame.
        if input.action == "close" && self.lease.is_none() && self.last_closed.is_some()
            && self.last_closed == input.lease_id {
            return Ok(String::new());
        }
        if self.epoch != epoch { return Err("输入请求已被停止或租约已失效".to_string()); }
        let action = input.action.as_str();
        if !matches!(action, "acquire" | "renew" | "close" | "key_down" | "key_up" | "mouse_down" | "mouse_up" | "move" | "wheel") {
            return Err("未知窗口输入动作".to_string());
        }
        if action != "acquire" {
            let lease = self.lease.as_ref().ok_or("没有有效输入租约")?;
            if input.lease_id.as_deref() != Some(lease.id.as_str()) { return Err("租约 ID 不匹配".to_string()); }
            if action == "close" { return self.stop().map(|()| String::new()); }
            if matches!(action, "key_up" | "mouse_up") {
                let key = Held::parse(action, call)?;
                let lease = self.lease.as_mut().unwrap();
                if let Err(err) = lease.held.release(key, Held::dispatch) {
                    if lease.held.0.contains(&key) { lease.releasing = true; }
                    return Err(err);
                }
                crate::gpu_direct_capture::notify_input_activity();
                return Ok(String::new());
            }
        } else if self.lease.is_some() {
            return Err("此通道已有输入租约或尚未确认释放".to_string());
        }
        if busy { return Err("该通道正在执行代理任务".to_string()); }
        if observed_epoch != Some(epoch) { return Err("请在上次停止或租约到期后重新观察窗口".to_string()); }
        let binding = input.binding.as_deref();
        let target = frames.for_input(binding, input.frame_seq)?;
        if self.lease.as_ref().is_some_and(|lease| &lease.target != target || binding != Some(lease.binding.as_str())) || target.verify().is_err() {
            self.stop()?;
            return Err("绑定的窗口已改变，请重新观察".to_string());
        }
        if action == "acquire" {
            let id = secret::base64_encode(&secret::random_bytes(24));
            self.last_closed = None;
            self.lease = Some(Lease { id: id.clone(), binding: binding.unwrap().to_owned(), target: target.clone(),
                expires: Instant::now() + LEASE_TERM, releasing: false, held: HeldInputs::default(), detached: false });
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
                    Held::Key(..) => key.dispatch(false),
                })?;
            }
            "move" => target.pointer(call.x, call.y, WindowPointer::Move)?,
            "wheel" => target.pointer(call.x, call.y, WindowPointer::Wheel(call.delta))?,
            _ => unreachable!(),
        }
        if !matches!(action, "renew") { crate::gpu_direct_capture::notify_input_activity(); }
        Ok(String::new())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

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
        let mut inputs = HeldInputs(vec![Held::Key(0x1e, false), Held::Button("left"), Held::Key(0x53, true)]);
        let key = Held::Key(0x53, true);
        let mut sent = Vec::new();
        assert!(inputs.clear(|input, up| {
            assert!(up);
            sent.push(input);
            if input == key { Err("not released".to_string()) } else { Ok(()) }
        }).is_err());
        assert_eq!(sent, [key, Held::Button("left"), Held::Key(0x1e, false)]);
        assert_eq!(inputs.0, [key]);
        inputs.clear(|input, up| { assert_eq!((input, up), (key, true)); Ok(()) }).unwrap();
        assert!(inputs.0.is_empty());
    }

    fn holding(expires: Instant) -> InputState {
        InputState {
            lease: Some(Lease {
                id: "lease".into(), binding: "binding".into(), target: BoundWindow::fixture(),
                expires, releasing: false, held: HeldInputs(vec![Held::Key(0x11, false)]), detached: false,
            }),
            epoch: 0, last_closed: None,
        }
    }

    fn request(state: &mut InputState, action: &str, id: &str, epoch: u64) -> Result<String, String> {
        let input = WindowInput { action: action.into(), binding: None, frame_seq: None, lease_id: Some(id.into()) };
        let call = CallParams { id: "test".into(), op: "window_input".into(), x: 0, y: 0, end_x: 0, end_y: 0,
            width: 0, height: 0, max_width: 0, delta: 0, scancode: 0, extended: false, hold_ms: 0,
            button: String::new(), key: String::new(), text: String::new() };
        state.execute(&WindowFrames::default(), &input, &call, epoch, None, false)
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
        assert!(state.stop_with(|_, _| Err("blocked".into())).is_err());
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
        assert!(a.stop_with(|_, _| Err("not released".into())).is_err());
        assert!(a.blocks_legacy());
        assert_eq!(a.epoch(), 1);
        a.tick_with(now, |_| panic!("cleanup must not revalidate target"), |key, up| {
            assert_eq!((key, up), (Held::Key(0x11, false), true));
            Ok(())
        }).unwrap();
        assert!(!a.blocks_legacy());
        b.tick_with(now, |_| Ok(()), |_, _| panic!("other session must not release")).unwrap();
        assert!(b.blocks_legacy());
        assert_eq!(b.epoch(), 0);
    }
}
#[test]
fn click_failure_retains_cleanup_without_replaying_down() {
    let mut s=InputState::default(); let mut calls=vec![];
    assert!(s.click_with(BoundWindow::fixture(),|_,up| {calls.push(up);if up {Err("fail".into())}else{Ok(())}}).is_err());
    assert!(s.blocks_legacy());
    assert!(s.click_with(BoundWindow::fixture(),|_,_|panic!()).is_err());
    s.stop_with(|_,up|{calls.push(up);Ok(())}).unwrap();
    assert_eq!(calls,[false,true,true]); assert!(!s.blocks_legacy());
}
