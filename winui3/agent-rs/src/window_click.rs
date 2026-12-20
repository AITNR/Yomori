//! A pending click is owned by its lease, never by a detached timer.
use super::*;
use crate::{proto::Frame, wgc_capture::export::ticks};
use serde_json::{json, Value};
use std::sync::mpsc::Sender;

pub(super) struct Pending {
    id: String,
    tx: Sender<Frame>,
    deadline: Instant,
    pressed: Option<i64>,
    position: [i32; 2],
    actual_before: Option<[i32; 2]>,
    sequence: i64,
    trace: Option<Value>,
}

fn position(requested: [i32; 2], actual: Option<[i32; 2]>) -> Value {
    json!({"requested_position": requested, "actual_position": actual,
           "position_verified": actual == Some(requested)})
}

fn reply(tx: Sender<Frame>, id: String, data: Value, error: &str) {
    let mut frame = desktop::reply_data(id, data.to_string());
    if let Frame::McpReply { ok, error: message, .. } = &mut frame {
        *ok = error.is_empty();
        *message = error.to_owned();
    }
    // A disconnected receiver cannot be retried. Cleanup is independent of delivery.
    let _ = tx.send(frame);
}

impl Pending {
    pub(super) fn interrupt(self, released: bool, target: &BoundWindow) {
        let end = if released { ticks().ok() } else { None };
        self.finish(end, target, if released { "WINDOW_CLICK_INTERRUPTED" } else { "WINDOW_RELEASE_UNCERTAIN" });
    }

    fn finish(self, end: Option<i64>, target: &BoundWindow, error: &str) {
        let after = target.pointer_position();
        let mut data = position(self.position, self.actual_before);
        data["release_position"] = json!(after);
        data["input_sequence"] = json!(self.sequence);
        data["clock"] = json!("qpc_100ns");
        data["pressed_at_us"] = json!(self.pressed.map(|t| t / 10));
        data["released_at_us"] = json!(end.map(|t| t / 10));
        data["released_at_100ns"] = json!(end);
        data["hold_us"] = json!(self.pressed.zip(end).map(|(a,b)| (b-a)/10));
        data["interrupted"] = json!(!error.is_empty());
        if let Some(mut trace) = self.trace {
            trace["up_dispatched"] = json!(error != "WINDOW_RELEASE_UNCERTAIN");
            trace["interrupted"] = json!(!error.is_empty());
            target.sample(&mut trace, "after", self.position, after);
            data["diagnostics"] = trace;
        }
        reply(self.tx, self.id, data, error);
    }
}

fn duration(ms: i32) -> Result<Duration, String> {
    if !(1..=1000).contains(&ms) { return Err("WINDOW_HOLD_INVALID".into()); }
    Ok(Duration::from_millis(ms as u64))
}

impl InputState {
    pub(crate) fn wait_time(&self) -> Duration {
        let poll = Duration::from_millis(100);
        self.click.as_ref().map_or(poll, |c| poll.min(c.deadline.saturating_duration_since(Instant::now())))
    }

    pub(crate) fn release_floor(&self, seq: i64) -> Option<i64> {
        let lease = self.lease.as_ref()?;
        if !self.owns_lease(&lease.id) || self.click.is_some() { return None; }
        self.last_release.filter(|&(n, _)| n == seq).map(|(_, time)| time)
    }

    pub(super) fn move_pointer(&mut self, frames: &WindowFrames, call: &CallParams, target: &BoundWindow,
        trace: &mut Option<Value>) -> Result<String, String> {
        let requested = [call.x, call.y];
        let extended = call.text == "window_input_extensions_v1";
        if let Some(t) = trace.as_mut() {
            target.sample(t, "before", requested, target.pointer_position());
            target.verify()?;
        }
        if !self.owns_lease(&self.lease.as_ref().ok_or("WINDOW_LEASE_CHANGED")?.id) { return Err("WINDOW_LEASE_CHANGED".into()); }
        let started = trace.as_ref().map(|_| Instant::now());
        let sent = target.pointer(call.x, call.y, WindowPointer::Move);
        let moved = if extended && sent.is_ok() { ticks().ok() } else { None };
        if let (Some(t), Some(start)) = (trace.as_mut(), started) {
            t["dispatch_us"] = json!(start.elapsed().as_micros() as u64);
            t["move_dispatched"] = json!(sent.is_ok());
        }
        sent?;
        self.last_move = None;
        crate::gpu_direct_capture::notify_input_activity();
        if !extended && call.text != V2 { return Ok(String::new()); }
        let actual = target.pointer_position();
        let mut data = position(requested, actual);
        if extended {
            if let (Some(time), Some(seq)) = (moved, self.sequence.checked_add(1)) {
                self.sequence = seq;
                self.last_move = frames.input_gpu.clone().map(|source| (seq, time, source));
                data["input_sequence"] = json!(seq);
                data["moved_at_100ns"] = json!(time);
                data["moved_at_us"] = json!(time / 10);
                data["clock"] = json!("qpc_100ns");
            }
            data["move_sync_available"] = json!(self.last_move.is_some());
        }
        if let Some(mut t) = trace.take() {
            target.sample(&mut t, "after", requested, actual);
            data["diagnostics"] = t;
        }
        Ok(data.to_string())
    }

    pub(crate) fn begin_click(&mut self, frames: &WindowFrames, input: &WindowInput, call: &CallParams,
        epoch: u64, observed: Option<u64>, busy: bool, tx: Sender<Frame>, trace: &mut Option<Value>) -> Result<(), String> {
        self.tick()?;
        let hold = duration(call.hold_ms)?;
        let keyboard = input.action == "fullscreen_key";
        let button = Held::parse(if keyboard { "key_down" } else { "mouse_down" }, call)?;
        if self.click.is_some() || !input.lease_id.as_deref().is_some_and(|id| self.owns_lease(id)) {
            return Err("WINDOW_LEASE_CHANGED".into());
        }
        let target = self.checked_target(frames, input, epoch, observed, busy)?;
        let requested = [call.x, call.y];
        if let Some(t) = trace.as_mut() {
            target.sample(t, "before", requested, target.pointer_position());
            target.verify()?;
        }
        let lease = self.lease.as_mut().ok_or("WINDOW_LEASE_CHANGED")?;
        if !lease.held.0.is_empty() || lease.expires <= Instant::now() + hold {
            return Err("WINDOW_BUSY_OR_LEASE_TOO_SHORT".into());
        }
        let sequence = self.sequence.checked_add(1).ok_or("WINDOW_SEQUENCE_EXHAUSTED")?;
        ticks()?;
        let actual = if keyboard { target.verify()?; None } else { target.click_position(call.x, call.y)? };
        if !keyboard && actual != Some(requested) {
            let mut data = position(requested, actual);
            if let Some(t) = trace.take() { data["diagnostics"] = t; }
            reply(tx, call.id.clone(), data, "WINDOW_POINTER_MISMATCH");
            return Ok(());
        }
        let started = trace.as_ref().map(|_| Instant::now());
        let sent = lease.held.press(button, |key, up| send_logged(key, up, Held::dispatch));
        let pressed = ticks().ok();
        let deadline = Instant::now() + hold;
        if let (Some(t), Some(start)) = (trace.as_mut(), started) {
            t["dispatch_us"] = json!(start.elapsed().as_micros() as u64);
            t["down_dispatched"] = json!(sent.is_ok());
        }
        sent?;
        self.last_move = None;
        self.sequence = sequence;
        self.last_release = None;
        self.release_gpu = frames.input_gpu.clone();
        self.click = Some(Pending { id: call.id.clone(), tx, deadline, trace: trace.take(),
            pressed, position: requested, actual_before: actual, sequence });
        crate::gpu_direct_capture::notify_input_activity();
        Ok(())
    }

    pub(super) fn release_due(&mut self, now: Instant, send: impl FnMut(Held, bool) -> Result<(), InputSendFailure>) -> Result<(), String> {
        if !self.click.as_ref().is_some_and(|c| now >= c.deadline) { return Ok(()); }
        let click = self.click.take().unwrap();
        let lease = self.lease.as_mut().unwrap();
        let failures = lease.held.clear(send);
        let end = ticks().ok();
        if !failures.is_empty() {
            lease.releasing = true;
            lease.report_release_failures(self.log.as_deref(), &failures, now);
            click.interrupt(false, &lease.target);
            return Err(RELEASE_PENDING.into());
        }
        let error = match (click.pressed, end) {
            (Some(a), Some(b)) if b >= a && lease.expires > Instant::now() => {
                self.last_release = Some((click.sequence, b));
                ""
            }
            _ => "WINDOW_CLICK_UNCERTAIN",
        };
        click.finish(end, &lease.target, error);
        crate::gpu_direct_capture::notify_input_activity();
        Ok(())
    }
}

#[cfg(test)]
pub(super) fn fixture(state: &mut InputState, deadline: Instant, ms: i32) -> std::sync::mpsc::Receiver<Frame> {
    assert_eq!(duration(ms).unwrap(), Duration::from_millis(ms as u64));
    assert!(duration(0).is_err() && duration(1001).is_err());
    assert_eq!(position([1, 2], None)["position_verified"], false);
    assert_eq!(position([1, 2], Some([1, 3]))["position_verified"], false);
    let (tx, rx) = std::sync::mpsc::channel();
    let lease = state.lease.as_mut().unwrap();
    lease.held = HeldInputs::default();
    lease.held.press(Held::Button(WindowButton::Left), |_, up| { assert!(!up); Ok(()) }).unwrap();
    state.click = Some(Pending { id: "click".into(), tx, deadline, pressed: ticks().ok(), position: [1, 2], actual_before: Some([1, 2]), sequence: 7, trace: None });
    rx
}
