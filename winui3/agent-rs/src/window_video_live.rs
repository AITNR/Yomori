//! Private to one approved workspace pipe. A reader gets neither this proof nor
//! an input source. No operation here issues, looks up or renews a public selector.
use super::*;
use std::sync::atomic::AtomicU64;

pub(crate) const LIVE_WINDOW: &str = "sky-live-window-v1";

#[derive(Clone)]
pub(super) struct Origin {
    nonce: String,
    epoch: u64,
    deadline: Instant,
    clock: Arc<AtomicU64>,
    generation: u64,
}

impl Origin {
    pub(super) fn parse(
        windows: &mut WindowFrames,
        call: &desktop::CallParams,
        leased: bool,
    ) -> Result<(i64, Option<Self>), String> {
        let Some((tag, value)) = call.key.split_once(':') else {
            return Ok((gpu::parse_adapter(&call.key)?, None));
        };
        let (nonce, adapter) = value.split_once(':').ok_or("SKY_SOURCE")?;
        if tag != LIVE_WINDOW
            || leased
            || call.button != "observe"
            || call.text.len() != 32
            || nonce.len() != 32
            || !nonce.bytes().all(|c| c.is_ascii_hexdigit())
            || !(1..=300_000).contains(&call.delta)
        {
            return Err("SKY_SOURCE".into());
        }
        let luid = gpu::parse_adapter(adapter)?;
        let origin = Self {
            nonce: nonce.into(),
            epoch: windows.epoch,
            deadline: Instant::now() + Duration::from_millis(call.delta as u64),
            generation: windows.selection.track_foreground()?,
            clock: selection::foreground_clock(),
        };
        Ok((luid, Some(origin)))
    }

    pub(super) fn active(&self, now: Instant) -> bool {
        now < self.deadline && self.clock.load(Ordering::Acquire) == self.generation
    }

    pub(super) fn current(&self, epoch: u64, now: Instant) -> bool {
        selection::pump();
        self.epoch == epoch && self.active(now)
    }
}

impl Sources {
    // Run on the same serial thread as the original foreground/destroy hooks.
    // Keep the table unlocked during Win32 checks. A concurrent release must win.
    pub(crate) fn live_target(
        &self,
        call: &desktop::CallParams,
        exe: &str,
        epoch: u64,
        video_epoch: u64,
    ) -> Result<(BoundWindow, u64), String> {
        let _dpi = PhysicalPixels::enter()?;
        self.check_origin(call, exe, epoch, video_epoch, Instant::now, |b| {
            b.refreshed(false)
        })
    }

    fn check_origin(
        &self,
        call: &desktop::CallParams,
        exe: &str,
        epoch: u64,
        video_epoch: u64,
        clock: impl Fn() -> Instant,
        inspect: impl FnOnce(&BoundWindow) -> Result<BoundWindow, String>,
    ) -> Result<(BoundWindow, u64), String> {
        let (tag, proof) = call.text.split_once(':').ok_or("SKY_SOURCE")?;
        // The read check never sends the private control nonce. A video key
        // alone must not be accepted by the supervised GPU input probe.
        let (key, nonce) = match (call.op.as_str(), call.button.as_str()) {
            ("sky_live_window_check_v1", "") => (proof, None),
            ("gpu_v2_info", "sky-bound-window-v1") => {
                let (key, nonce) = proof.split_once(':').ok_or("SKY_SOURCE")?;
                (key, Some(nonce))
            }
            _ => return Err("SKY_SOURCE".into()),
        };
        if tag != LIVE_WINDOW || key.len() != 32 {
            return Err("SKY_SOURCE".into());
        }
        let binding = {
            let entries = self.0.lock().map_err(|_| "WINDOW_VIDEO_CLOSED")?;
            let (b, used, _) = entries.get(key).ok_or("WINDOW_VIDEO_UNKNOWN")?;
            if clock().saturating_duration_since(*used) >= BINDING_TTL
                || !b.observe
                || b.epoch != video_epoch
                || b.luid != gpu::parse_adapter(&call.key)?
                || !b.target.exe.eq_ignore_ascii_case(exe)
                || b.origin
                    .as_ref()
                    .is_none_or(|o| nonce.is_some_and(|n| o.nonce != n))
            {
                return Err("SKY_SOURCE".into());
            }
            b.clone()
        };
        let origin = binding.origin.as_ref().ok_or("SKY_SOURCE")?;
        let valid = || {
            origin.current(epoch, clock())
                && binding.target.original_window_alive()
                && !binding.revoked.load(Ordering::Acquire)
        };
        let (_, _, crop) = binding.target.window.geometry()?;
        if !valid()
            || (call.width, call.height) != (crop[2] as i32, crop[3] as i32)
            || inspect(&binding.target).as_ref() != Ok(&binding.target)
            || !valid()
        {
            binding.revoked.store(true, Ordering::Release);
            return Err("SKY_TARGET_NOT_VERIFIED".into());
        }
        let mut target = binding.target;
        if nonce.is_some() {
            target.bind_live_window(binding.revoked, origin.deadline)?;
        }
        Ok((target, origin.generation))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const VIDEO: &str = "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV";
    const NONCE: &str = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const CHOICE: &str = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";

    fn setup() -> (Sources, desktop::CallParams, WindowFrames) {
        let mut frames = WindowFrames::default();
        let target = frames
            .selection
            .seed_reference(CHOICE, Duration::from_secs(31));
        let sources = Sources::default();
        let origin = Origin {
            nonce: NONCE.into(),
            epoch: 4,
            deadline: Instant::now() + Duration::from_secs(89),
            generation: 6,
            clock: Arc::new(AtomicU64::new(6)),
        };
        let binding = Binding {
            target,
            origin: Some(origin),
            epoch: 7,
            observe: true,
            luid: 9,
            revoked: Arc::new(AtomicBool::new(false)),
            report: Arc::new(|_, _| {}),
        };
        sources
            .0
            .lock()
            .unwrap()
            .insert(VIDEO.into(), (binding, Instant::now(), 1));
        let call = desktop::CallParams {
            id: "check".into(),
            op: "sky_live_window_check_v1".into(),
            key: "9".into(),
            text: format!("{LIVE_WINDOW}:{VIDEO}"),
            width: 100,
            height: 60,
            button: String::new(),
            x: 0,
            y: 0,
            end_x: 0,
            end_y: 0,
            delta: 0,
            max_width: 0,
            scancode: 0,
            extended: false,
            hold_ms: 0,
            exclude_cursor: false,
        };
        (sources, call, frames)
    }

    fn check(sources: &Sources, call: &desktop::CallParams) -> bool {
        sources
            .check_origin(call, "game.exe", 4, 7, Instant::now, |b| Ok(b.clone()))
            .is_ok()
    }

    #[test]
    fn publisher_activity_crosses_45_seconds_but_cannot_extend_approval() {
        for seconds in [120, 300] {
            let (sources, call, mut frames) = setup();
            let original = frames.selection.seed_reference(CHOICE, Duration::ZERO);
            let start = Instant::now();
            let at = |s| start + Duration::from_secs(s);
            {
                let mut entries = sources.0.lock().unwrap();
                let (b, used, _) = entries.get_mut(VIDEO).unwrap();
                b.target = original;
                b.origin.as_mut().unwrap().deadline = at(seconds);
                *used = start;
            }
            let inspect =
                |s| sources.check_origin(&call, "game.exe", 4, 7, || at(s), |b| Ok(b.clone()));
            let publish = |s| sources.resolve_at(VIDEO, "game.exe", 100, 60, || at(s));
            assert!(frames.input_reference_deadline(CHOICE).is_ok());
            assert!(inspect(0).is_ok());
            for s in 1..seconds {
                // Same once-a-second resolve as the window publisher, even with no new pixels.
                assert!(publish(s).is_ok());
                frames.selection.prune(at(s));
                assert!(inspect(s).is_ok());
                if s == 30 || s == 60 || s == seconds - 1 {
                    assert!(frames.input_reference_deadline(CHOICE).is_err());
                    let mut control = call.clone();
                    control.op = "gpu_v2_info".into();
                    control.button = "sky-bound-window-v1".into();
                    control.text.push_str(&format!(":{NONCE}"));
                    assert!(sources
                        .check_origin(&control, "game.exe", 4, 7, || at(s), |b| Ok(b.clone()))
                        .is_ok());
                }
            }
            assert!(publish(seconds).is_err());
            assert!(inspect(seconds).is_err());
            assert!(frames.input_reference_deadline(CHOICE).is_err());
        }
    }

    #[test]
    fn checking_does_not_refresh_an_idle_publisher_or_outlive_release() {
        let (sources, mut call, _) = setup();
        let start = sources.0.lock().unwrap()[VIDEO].1;
        let idle = start + BINDING_TTL;
        assert!(sources
            .check_origin(
                &call,
                "game.exe",
                4,
                7,
                || idle - Duration::from_millis(1),
                |b| Ok(b.clone())
            )
            .is_ok());
        assert!(sources
            .check_origin(&call, "game.exe", 4, 7, || idle, |b| Ok(b.clone()))
            .is_err());
        assert!(sources
            .resolve_at(VIDEO, "game.exe", 100, 60, || idle)
            .is_err());

        let (sources, _, _) = setup();
        call.op = "gpu_v2_info".into();
        call.button = "sky-bound-window-v1".into();
        call.text.push_str(&format!(":{NONCE}"));
        let (control, _) = sources
            .check_origin(&call, "game.exe", 4, 7, Instant::now, |b| Ok(b.clone()))
            .unwrap();
        assert!(!control.live_revoked());
        sources.release(VIDEO).unwrap();
        assert!(control.live_revoked());
        assert!(!check(&sources, &call));
    }

    #[test]
    fn approved_window_survives_selector_expiry_without_renewing_it() {
        let (sources, mut call, frames) = setup();
        let issued = sources.0.lock().unwrap()[VIDEO].1;
        assert!(frames.input_reference_deadline(CHOICE).is_err());
        assert!(check(&sources, &call));
        call.op = "gpu_v2_info".into();
        call.button = "sky-bound-window-v1".into();
        assert!(!check(&sources, &call));
        call.text.push_str(&format!(":{NONCE}"));
        assert!(check(&sources, &call));
        assert_eq!(sources.0.lock().unwrap()[VIDEO].1, issued);
        assert!(frames.input_reference_deadline(CHOICE).is_err());
        assert!(frames.input_reference_deadline(VIDEO).is_err());
        assert!(frames.input_reference_deadline(&call.text).is_err());
        assert!(frames.sources.is_empty() && frames.latest_input.is_none());
        for text in [
            VIDEO,
            CHOICE,
            NONCE,
            "",
            &format!("{LIVE_WINDOW}:{VIDEO}:{CHOICE}"),
        ] {
            call.text = text.into();
            assert!(!check(&sources, &call));
        }
    }

    #[test]
    fn live_origin_rejects_replacement_foreground_roundtrip_and_late_release() {
        for field in 0..11 {
            let (sources, call, mut frames) = setup();
            let result = sources.check_origin(&call, "game.exe", 4, 7, Instant::now, |original| {
                let mut now = original.clone();
                match field {
                    0 => now.window.hwnd += 1,
                    1 => now.window.pid += 1,
                    2 => now.window.tid += 1,
                    3 => now.window.started_at += 1,
                    4 => now.window.session += 1,
                    5 => now.window.client.right += 1,
                    6 => now.exe = "other.exe".into(),
                    7 => now = frames.selection.seed_reference("new", Duration::ZERO),
                    8 => {
                        sources.0.lock().unwrap()[VIDEO]
                            .0
                            .origin
                            .as_ref()
                            .unwrap()
                            .clock
                            .fetch_add(2, Ordering::AcqRel);
                    }
                    9 => sources.release(VIDEO)?,
                    _ => return Err("WINDOW_LIFETIME_CHANGED".into()),
                }
                Ok(now)
            });
            assert!(result.is_err(), "field {field}");
            assert!(!check(&sources, &call));
        }
    }

    #[test]
    fn live_origin_needs_both_epochs_active_reservation_and_absolute_deadline() {
        for field in 0..9 {
            let (sources, mut call, _) = setup();
            let mut entries = sources.0.lock().unwrap();
            let (b, used, _) = entries.get_mut(VIDEO).unwrap();
            match field {
                0 => b.epoch += 1,
                1 => b.origin.as_mut().unwrap().epoch += 1,
                2 => b.origin.as_mut().unwrap().deadline = Instant::now(),
                3 => b.origin = None,
                4 => *used = Instant::now() - BINDING_TTL,
                5 => b.revoked.store(true, Ordering::Release),
                6 => call.key = "8".into(),
                7 => call.width += 1,
                _ => b.observe = false,
            }
            drop(entries);
            assert!(!check(&sources, &call), "field {field}");
        }
    }
}
