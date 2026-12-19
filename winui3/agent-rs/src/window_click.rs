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
    sequence: i64,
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
    pub(super) fn interrupt(self, released: bool) {
        let end = if released { ticks().ok() } else { None };
        self.finish(end, None, if released { "WINDOW_CLICK_INTERRUPTED" } else { "WINDOW_RELEASE_UNCERTAIN" });
    }

    fn finish(self, end: Option<i64>, after: Option<[i32; 2]>, error: &str) {
        let mut data = position(self.position, Some(self.position));
        data["release_position"] = json!(after);
        data["input_sequence"] = json!(self.sequence);
        data["clock"] = json!("qpc_100ns");
        data["pressed_at_us"] = json!(self.pressed.map(|t| t / 10));
        data["released_at_us"] = json!(end.map(|t| t / 10));
        data["released_at_100ns"] = json!(end);
        data["hold_us"] = json!(self.pressed.zip(end).map(|(a,b)| (b-a)/10));
        data["interrupted"] = json!(!error.is_empty());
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

    pub(super) fn move_feedback(&self, call: &CallParams, target: &BoundWindow) -> String {
        position([call.x, call.y], target.pointer_position()).to_string()
    }

    pub(crate) fn begin_click(&mut self, frames: &WindowFrames, input: &WindowInput, call: &CallParams,
        epoch: u64, observed: Option<u64>, busy: bool, tx: Sender<Frame>) -> Result<(), String> {
        self.tick()?;
        let hold = duration(call.hold_ms)?;
        let button = Held::parse("mouse_down", call)?;
        if self.click.is_some() || !input.lease_id.as_deref().is_some_and(|id| self.owns_lease(id)) {
            return Err("WINDOW_LEASE_CHANGED".into());
        }
        let target = self.checked_target(frames, input, epoch, observed, busy)?;
        let requested = [call.x, call.y];
        let actual = target.click_position(call.x, call.y)?;
        if actual != Some(requested) {
            reply(tx, call.id.clone(), position(requested, actual), "WINDOW_POINTER_MISMATCH");
            return Ok(());
        }
        let lease = self.lease.as_mut().ok_or("WINDOW_LEASE_CHANGED")?;
        if !lease.held.0.is_empty() || lease.expires <= Instant::now() + hold {
            return Err("WINDOW_BUSY_OR_LEASE_TOO_SHORT".into());
        }
        let sequence = self.sequence.checked_add(1).ok_or("WINDOW_SEQUENCE_EXHAUSTED")?;
        ticks()?;
        lease.held.press(button, |key, up| send_logged(key, up, Held::dispatch))?;
        let pressed = ticks().ok();
        self.sequence = sequence;
        self.last_release = None;
        self.release_gpu = frames.input_gpu.clone();
        self.click = Some(Pending { id: call.id.clone(), tx, deadline: Instant::now() + hold,
            pressed, position: requested, sequence });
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
            click.interrupt(false);
            return Err(RELEASE_PENDING.into());
        }
        let error = match (click.pressed, end) {
            (Some(a), Some(b)) if b >= a && lease.expires > Instant::now() => {
                self.last_release = Some((click.sequence, b));
                ""
            }
            _ => "WINDOW_CLICK_UNCERTAIN",
        };
        click.finish(end, lease.target.pointer_position(), error);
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
    state.click = Some(Pending { id: "click".into(), tx, deadline, pressed: ticks().ok(), position: [1, 2], sequence: 7 });
    rx
}
