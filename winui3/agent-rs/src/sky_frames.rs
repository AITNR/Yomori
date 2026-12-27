//! Negotiated Skydive reads only. Never fabricate a frame, mutex handoff or input proof.
use super::*;
use crate::wgc_capture::export::{ticks, NO_NEW_FRAME};

#[derive(Default)]
pub(super) struct LiveFrames {
    confirmed: i64,
    idle: bool,
    reopened: bool,
}
impl LiveFrames {
    pub(super) fn confirmed(&mut self, ticks: i64) {
        self.confirmed = ticks;
        self.idle = false;
        self.reopened = false;
    }
    fn floor(&self, now: i64, cold: bool, fence: i64) -> i64 {
        // Only use a queued candidate from the same scene and at most 350ms of backlog.
        let begin = if cold || self.confirmed == 0 {
            now
        } else {
            now.saturating_sub(3_500_000)
        };
        begin.max(self.confirmed).max(fence)
    }
    fn restart(&mut self, asked: bool) -> Result<(), String> {
        if asked {
            if !self.idle || self.reopened {
                return Err("SKY_RESTART_DENIED".into());
            }
            self.reopened = true;
        }
        Ok(())
    }
    pub(super) fn read(
        &mut self,
        source: &mut Option<WindowSource>,
        c: &desktop::CallParams,
        crop: [usize; 4],
        changed: bool,
        create: impl FnOnce() -> Result<WindowSource, String>,
        verify: impl Fn() -> Result<(), String>,
        current: impl Fn(i64) -> bool,
    ) -> Result<Option<(i64, i64)>, String> {
        let reopen = c.button == "sky-reopen-v1";
        self.restart(reopen)?;
        if !current(0) {
            return Err("SKY_REVOKED".into());
        }
        verify()?;
        if reopen {
            *source = None;
        }
        // Take the lower bound BEFORE CreateCaptureSession/StartCapture, including on rebuild.
        let after = self.floor(ticks()?, source.is_none() || changed, 0);
        if !current(0) {
            *source = None;
            return Err("SKY_REVOKED".into());
        }
        if source.is_none() {
            let fresh = create()?;
            if !current(0) {
                return Err("SKY_REVOKED".into());
            }
            *source = Some(fresh);
        }
        let src = source.as_mut().ok_or("SKY_SOURCE")?;
        src.prefer_latest();
        let stamp = src.next_until(
            after,
            crop,
            &c.text,
            false,
            None,
            Instant::now() + Duration::from_millis(1200),
            &verify,
            Some(&|| !current(0)),
        );
        if !current(0) {
            *source = None;
            return Err("SKY_REVOKED".into());
        }
        match stamp {
            Ok(s) => match s.for_delivery(current) {
                Ok(frame) => Ok(Some(frame)),
                Err(e) => {
                    *source = None;
                    Err(e)
                }
            },
            Err(e) if e == NO_NEW_FRAME => {
                // wait_fresh is the only producer of NO_NEW_FRAME, before the slot is touched.
                verify()?;
                if !current(0) {
                    *source = None;
                    return Err("SKY_REVOKED".into());
                }
                self.idle = true;
                Ok(None)
            }
            Err(e) => Err(e),
        }
    }
}
pub(super) fn requested(c: &desktop::CallParams) -> bool {
    c.op == "gpu_v2_png" && matches!(c.button.as_str(), "sky-frame-v1" | "sky-reopen-v1")
}
impl WindowFrames {
    // Serialized after any in-flight copy. Never release another private source or an MCP stream.
    pub(crate) fn close_sky_capture(&mut self, key: &str) {
        if self.monitor_stream.as_ref().is_some_and(|m| m.token == key) {
            self.monitor_stream = None;
        }
        self.sources.retain(|g| g.scope.is_none() || g.token != key);
        if self.input_gpu.as_deref() == Some(key) {
            self.invalidate_idle();
        }
    }
    fn invalidate_idle(&mut self) {
        self.latest_input = None;
        self.sky_confirmation = None;
        self.input_gpu = None;
    }
    pub(super) fn idle_reply(&mut self, c: &desktop::CallParams) -> Frame {
        self.invalidate_idle();
        desktop::reply_data(c.id.clone(), "sky_frame_idle_v1".into())
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn cold_first_and_inter_request_frames_are_eligible() {
        let mut live = LiveFrames::default();
        let start = 10_000_000;
        let floor = live.floor(start, true, 0);
        let first = start + 1;
        assert!(first > floor);
        live.confirmed(first);
        let later = first + 1_000_000;
        assert_eq!(live.floor(later, false, 0), first);
        assert!(first + 100 > live.floor(later, false, 0));
        assert_eq!(live.floor(later, true, 0), later);
        assert_eq!(live.floor(later, false, later + 1), later + 1);
        assert!(live.floor(later + 10_000_000, false, 0) > later);
    }
    #[test]
    fn idle_does_not_mint_input_or_allow_rebuild_loops() {
        let mut live = LiveFrames::default();
        live.confirmed(20);
        assert!(live.restart(true).is_err());
        live.idle = true;
        live.restart(true).unwrap();
        assert!(live.restart(true).is_err());
        assert_eq!(live.confirmed, 20);
        live.confirmed(21);
        assert!(!live.idle && !live.reopened);
        let mut f = WindowFrames::default();
        let target = BoundWindow::fixture();
        let (id, n) = f.record_bound(&target);
        f.latest_input = Some((target, Instant::now()));
        f.input_gpu = Some("test".into());
        assert!(f.for_input(Some(&id), Some(n)).is_ok());
        f.invalidate_idle();
        assert!(f.for_input(Some(&id), Some(n)).is_err());
        assert_eq!(f.sequence, n);
        assert!(f.input_gpu.is_none() && f.sky_confirmation.is_none());
    }
}
