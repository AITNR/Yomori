//! Negotiated Skydive reads only. Never fabricate a frame, mutex handoff or input proof.
use super::*;
use crate::wgc_capture::export::{ticks, NO_NEW_FRAME};

// The active source stays alive. A quiet stream can borrow one independently
// timestamped first frame; a missed probe backs off even during voice preparation.
#[derive(Default)]
struct SamplePacer {
    last: Option<Instant>,
    missed: bool,
}
impl SamplePacer {
    fn wait(&self, now: Instant, urgent: bool) -> Duration {
        let period = Duration::from_millis(if self.missed {
            1100
        } else if urgent {
            125
        } else {
            950
        });
        self.last
            .map_or(Duration::ZERO, |t| {
                period.saturating_sub(now.saturating_duration_since(t))
            })
            .max(Duration::from_millis(if urgent { 8 } else { 160 }))
    }
    fn begin(&mut self, now: Instant) {
        self.last = Some(now);
        self.missed = true;
    }
}

#[derive(Default)]
pub(super) struct LiveFrames {
    // This short-lived window source cannot follow an A -> B -> A switch, even while idle.
    pub(super) bound_generation: Option<u64>,
    // A screen may span an authorized foreground transition. Its separate
    // confirmation gate never grants input from a mixed-generation frame.
    pub(super) independent_scene: bool,
    pub(super) follow: bool,
    confirmed: i64,
    scene_floor: Option<(u64, isize, i64)>,
    resident: bool,
    idle: bool,
    reopened: bool,
    pacer: SamplePacer,
    sample: Option<WindowSource>,
    stale: bool,
    pending_generation: Option<u64>,
    confirmed_generation: Option<u64>,
}
impl LiveFrames {
    pub(super) fn confirmed(&mut self, ticks: i64) {
        self.confirmed = ticks;
        self.scene_floor = None;
        self.resident = false;
        self.sample = None;
        self.confirmed_generation = self.pending_generation.take();
        self.idle = false;
        self.reopened = false;
    }
    pub(super) fn same_generation(&self) -> bool {
        self.confirmed_generation == Some(selection::foreground_generation())
    }
    pub(super) fn sampled(&self) -> bool {
        self.sample.is_some()
    }
    pub(super) fn stale(&self) -> bool {
        self.stale
    }
    pub(super) fn data(&self, ticks: i64) -> String {
        if self.sampled() {
            format!("sky_sample_v1:{ticks}")
        } else {
            ticks.to_string()
        }
    }
    pub(super) fn valid_pending(&self, luid: i64, button: &str) -> bool {
        self.sampled() == (button == "sky-sample-v1")
            && self.sample.as_ref().is_none_or(|s| s.luid() == luid)
            && (self.independent_scene || self.pending_generation.is_none_or(|n| n == selection::foreground_generation()))
    }
    fn floor(&self, now: i64, cold: bool, fence: i64) -> i64 {
        // Only use a queued candidate from the same scene and at most 350ms of backlog.
        let begin = if cold || self.confirmed == 0 || self.bound_generation.is_some() {
            now
        } else {
            now.saturating_sub(3_500_000)
        };
        begin.max(self.confirmed).max(fence)
    }
    // An idle read must not move the switch fence past a frame that arrived
    // between two reads of the same new foreground. Never reuse across A-B-A.
    pub(super) fn begin_scene(&mut self, generation: u64, hwnd: isize, now: i64) {
        if !self.scene_floor.is_some_and(|(g, h, _)| g == generation && h == hwnd) {
            self.scene_floor = Some((generation, hwnd, now));
        }
    }
    pub(super) fn stable_resident(&self, generation: u64) -> bool {
        self.follow && self.independent_scene && self.resident && !self.reopened && !self.sampled()
            && self.confirmed > 0 && self.pending_generation == Some(generation)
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
        create: impl Fn() -> Result<WindowSource, String>,
        verify: impl Fn() -> Result<(), String>,
        current: impl Fn(i64) -> bool,
    ) -> Result<Option<(i64, i64)>, String> {
        let reopen = c.button == "sky-reopen-v1";
        let adaptive = c.button == "sky-sample-v1";
        if self.sampled() || (adaptive && (c.x != 2 || !matches!(c.y, 0 | 1))) {
            return Err("SKY_SOURCE".into());
        }
        self.stale = false;
        let generation = selection::foreground_generation();
        if self.bound_generation.is_some_and(|n| n != generation) {
            return Err("SKY_FOREGROUND_CHANGED".into());
        }
        if !self.follow && self.confirmed_generation.is_some_and(|n| n != generation) && reopen {
            return Err("SKY_FOREGROUND_CHANGED".into());
        }
        let changed = changed || self.confirmed_generation.is_some_and(|n| n != generation);
        let independent_scene = self.independent_scene;
        let check = || {
            if !current(0) {
                return Err("SKY_REVOKED".to_string());
            }
            verify()?;
            if !independent_scene && selection::foreground_generation() != generation {
                return Err("SKY_FOREGROUND_CHANGED".into());
            }
            Ok(())
        };
        self.restart(reopen)?;
        if !current(0) {
            return Err("SKY_REVOKED".into());
        }
        verify()?;
        if reopen {
            *source = None;
        }
        // Take the lower bound BEFORE CreateCaptureSession/StartCapture, including on rebuild.
        let now = ticks()?;
        let fence = self.scene_floor.filter(|(g, _, _)| *g == generation && self.follow && changed);
        let after = self.floor(now, source.is_none() || changed && fence.is_none(), fence.map_or(0, |v| v.2));
        self.resident = source.is_some() && c.x == 2 && c.button == "sky-frame-v1";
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
        let start = Instant::now();
        let primary = if adaptive {
            self.pacer.wait(start, c.y == 1)
        } else {
            Duration::from_millis(1200)
        };
        let deadline = start + Duration::from_millis(if adaptive { 1650 } else { 1200 });
        // Negotiated active video only. Bound the candidate wait, never clock verification,
        // copy or confirmation. Do not move the pacer forward on a partial backoff.
        let slice = adaptive && c.end_x == 1 && c.y == 1 && c.delta == 0 && !changed
            && self.confirmed > 0 && self.same_generation() && !self.idle && !self.reopened;
        let poll = if slice { primary.min(Duration::from_millis(125)) } else { primary };
        let mut stamp = src.next_with_budget(
            after,
            crop,
            &c.text,
            false,
            None,
            start + poll,
            deadline,
            &check,
            Some(&|| !current(0)),
        );
        self.stale = src.stale_seen();
        if adaptive && poll == primary && matches!(&stamp, Err(e) if e == NO_NEW_FRAME) {
            // wait_fresh returns this sentinel only BEFORE any shared-slot write.
            check()?;
            self.pacer.begin(Instant::now());
            let floor = self.floor(ticks()?, true, after);
            let mut one = src.fresh_sample()?;
            if one.luid() != src.luid() {
                return Err("SKY_MONITOR_ADAPTER".into());
            }
            check()?;
            one.prefer_latest();
            stamp = one.next_with_budget(
                floor,
                crop,
                &c.text,
                false,
                None,
                if slice { start + Duration::from_millis(150) } else { deadline - Duration::from_millis(120) },
                deadline,
                &check,
                Some(&|| !current(0)),
            );
            self.stale |= one.stale_seen();
            if stamp.is_ok() {
                self.pacer.missed = false;
                self.sample = Some(one); // retained until confirmation on this COM thread
            }
        }
        if slice && matches!(&stamp, Err(e) if e == NO_NEW_FRAME) {
            check()?;
            if self.same_generation() && !self.stale {
                return Err("SKY_POLL_UNWRITTEN".into());
            }
        }
        self.pending_generation = stamp.is_ok().then_some(generation);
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
    c.op == "gpu_v2_png"
        && matches!(
            c.button.as_str(),
            "sky-frame-v1" | "sky-reopen-v1" | "sky-sample-v1"
        )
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
    pub(crate) fn sampled_source(&self, c: &desktop::CallParams) -> Option<&str> {
        if let Some(m) = self
            .monitor_stream
            .as_ref()
            .filter(|m| m.has_pending(c) && m.sampled())
        {
            return Some(&m.token);
        }
        self.sources
            .iter()
            .find(|g| {
                g.live.sampled()
                    && g.pending
                        .as_ref()
                        .is_some_and(|p| p.name == c.text && p.ticks.to_string() == c.key)
            })
            .map(|g| g.token.as_str())
    }
    pub(super) fn idle_reply(&mut self, c: &desktop::CallParams) -> Frame {
        self.invalidate_idle();
        let stale = c.button == "sky-sample-v1"
            && (self
                .sources
                .iter()
                .any(|g| g.token == c.key && g.live.stale())
                || self
                    .monitor_stream
                    .as_ref()
                    .is_some_and(|m| m.token == c.key && m.stale()));
        desktop::reply_data(
            c.id.clone(),
            if stale {
                "sky_frame_stale_v1"
            } else {
                "sky_frame_idle_v1"
            }
            .into(),
        )
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn static_samples_are_paced_and_never_relabel_old_ticks() {
        let mut live = LiveFrames::default();
        let t = Instant::now();
        live.pacer.begin(t);
        assert_eq!(live.pacer.wait(t, true), Duration::from_millis(1100));
        live.pacer.missed = false;
        assert_eq!(live.pacer.wait(t, false), Duration::from_millis(950));
        assert_eq!(live.pacer.wait(t, true), Duration::from_millis(125));
        assert_eq!(
            live.pacer.wait(t + Duration::from_secs(2), true),
            Duration::from_millis(8)
        );
        assert_eq!(live.pacer.wait(t + Duration::from_millis(100), true), Duration::from_millis(25));
        live.confirmed(300);
        assert_eq!(live.floor(400, true, 350), 400);
        assert_eq!(live.floor(400, true, 500), 500);
        assert!(!live.valid_pending(1, "sky-sample-v1"));
        assert_eq!(live.data(300), "300");
        live.pending_generation = Some(selection::foreground_generation().wrapping_add(1));
        assert!(!live.valid_pending(1, ""));
    }
    #[test]
    fn bound_window_never_reuses_backlog_or_a_different_generation() {
        let generation = selection::foreground_generation();
        let mut live = LiveFrames { bound_generation: Some(generation), pending_generation: Some(generation), ..Default::default() };
        live.confirmed(100);
        assert!(live.same_generation());
        assert_eq!(live.floor(10_000_000, false, 0), 10_000_000);
        selection::foreground_clock().fetch_add(2, std::sync::atomic::Ordering::AcqRel);
        assert!(!live.same_generation());
        live.pending_generation = Some(generation);
        assert!(!live.valid_pending(1, ""));
    }
    #[test]
    fn bound_clock_requires_the_confirmed_private_source() {
        let generation = selection::foreground_generation();
        let mut frames = WindowFrames::default();
        frames.sources.push(GpuWindow {
            live: LiveFrames { bound_generation: Some(generation), pending_generation: Some(generation), ..Default::default() },
            target: BoundWindow::fixture(), scope: Some(sky_scope::Scope::window_fixture()), pinned: None, token: "bound".into(),
            source: None, pending: None, observe: false, sky_frame: None, last_use: Instant::now(),
        });
        assert!(frames.pinned_clock("bound").is_err());
        frames.sources[0].live.confirmed(10);
        assert!(frames.pinned_clock("other").is_err());
        frames.sources[0].observe = true;
        assert!(frames.pinned_clock("bound").is_err());
        frames.sources[0].observe = false;
        let (clock, epoch) = frames.pinned_clock("bound").unwrap();
        assert_eq!(epoch, generation);
        clock.fetch_add(2, std::sync::atomic::Ordering::AcqRel);
        assert!(frames.pinned_clock("bound").is_err());
        frames.close_sky_capture("bound");
        assert!(!frames.bound_window("bound"));
    }
    #[test]
    fn follow_keeps_video_but_not_input_across_foreground_changes() {
        let mut live = LiveFrames { independent_scene: true, follow: true, ..Default::default() };
        let clock = selection::foreground_clock();
        live.pending_generation = Some(selection::foreground_generation());
        clock.fetch_add(2, std::sync::atomic::Ordering::AcqRel);
        assert!(live.valid_pending(1, ""));
        live.confirmed(100);
        assert!(!live.same_generation());
        live.pending_generation = Some(selection::foreground_generation());
        live.confirmed(101);
        assert!(live.same_generation() && live.pending_generation.is_none());
        assert!(!live.valid_pending(1, "sky-sample-v1"));
    }
    #[test]
    fn stable_monitor_evidence_requires_resident_and_current_generation() {
        let mut f = LiveFrames { follow: true, independent_scene: true, ..Default::default() };
        f.confirmed(10);
        f.begin_scene(3, 7, 100);
        f.begin_scene(3, 7, 200);
        assert_eq!(f.scene_floor.unwrap().2, 100);
        f.begin_scene(4, 7, 300);
        assert_eq!(f.scene_floor.unwrap().2, 300);
        f.pending_generation = Some(4);
        assert!(!f.stable_resident(4));
        f.resident = true;
        assert!(f.stable_resident(4) && !f.stable_resident(5));
        f.reopened = true;
        assert!(!f.stable_resident(4));
        f.confirmed(400);
        assert!(!f.stable_resident(4) && f.scene_floor.is_none());
    }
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
