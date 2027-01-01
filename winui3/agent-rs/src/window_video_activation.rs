//! One serialized foreground request. Only return a bit mask, never binding tokens.
use super::*;
use crate::window_input::InputState;

fn token(s: &str) -> bool {
    s.len() == 32
        && s.bytes()
            .all(|c| c.is_ascii_alphanumeric() || c == b'+' || c == b'/')
}

fn requested(text: &str) -> Result<Vec<&str>, String> {
    if text.len() > LIMIT * 33 - 1 {
        return Err("WINDOW_VIDEO_INVALID".into());
    }
    let mut keys = vec![];
    for key in text.split(',') {
        if !token(key) || keys.contains(&key) {
            return Err("WINDOW_VIDEO_INVALID".into());
        }
        keys.push(key);
    }
    Ok(keys)
}

impl Binding {
    fn matches_activation(&self, target: &BoundWindow, epoch: u64, focus: isize) -> bool {
        self.origin.is_none() && self.epoch == epoch
            && !self.revoked.load(Ordering::Acquire)
            && (self.observe || focus == target.window.hwnd)
            && self.target.exe.eq_ignore_ascii_case(&target.exe)
            && self.target.window == target.window
            && self.luid != 0
    }
}

impl Sources {
    // Only the desktop worker adds bindings. Release/abort may remove them while
    // we verify identity, so intersect with the live table again before replying.
    fn retain_matching(
        &self,
        keys: &[&str],
        target: &BoundWindow,
        epoch: u64,
        focus: isize,
    ) -> Result<u8, String> {
        self.retain_checked(keys, target, epoch, focus, |b| {
            b.target.verify_mode(b.observe).is_ok()
                && wgc_capture::verify_hardware_adapter(b.luid).is_ok()
        })
    }

    fn retain_checked(
        &self,
        keys: &[&str],
        target: &BoundWindow,
        epoch: u64,
        focus: isize,
        verify: impl Fn(&Binding) -> bool,
    ) -> Result<u8, String> {
        let snapshot: Vec<_> = {
            let entries = self.0.lock().map_err(|_| "WINDOW_VIDEO_CLOSED")?;
            keys.iter()
                .enumerate()
                .filter_map(|(i, key)| {
                    let (binding, used, _) = entries.get(*key)?;
                    (used.elapsed() < BINDING_TTL
                        && binding.matches_activation(target, epoch, focus))
                    .then(|| (i, binding.clone()))
                })
                .collect()
        };
        let mut verified = 0u8;
        for (i, b) in snapshot {
            if verify(&b) {
                verified |= 1 << i;
            }
        }
        let mut entries = self.0.lock().map_err(|_| "WINDOW_VIDEO_CLOSED")?;
        let mut kept = 0u8;
        entries.retain(|key, (b, _, _)| {
            if let Some(i) = keys.iter().position(|k| *k == key.as_str()) {
                if verified & (1 << i) != 0 {
                    kept |= 1 << i;
                    return true;
                }
            }
            b.revoked.store(true, Ordering::Release);
            false
        });
        Ok(kept)
    }

    fn revoke_all(&self) {
        if let Ok(mut entries) = self.0.lock() {
            for (_, (b, _, _)) in entries.drain() {
                b.revoked.store(true, Ordering::Release);
            }
        }
    }
}

impl WindowFrames {
    pub(crate) fn activate_video(
        &mut self,
        call: &desktop::CallParams,
        exe: &str,
        queued: Option<(u64, Instant)>,
        input: &Mutex<InputState>,
        sources: &Sources,
        cancelled: impl Fn() -> bool,
    ) -> Result<String, String> {
        let mut run = || -> Result<String, String> {
            if !validate_exe(exe) || (!call.key.is_empty() && !token(&call.key)) {
                return Err("WINDOW_VIDEO_INVALID".into());
            }
            let keys = requested(&call.text)?;
            let (epoch, start) = queued.ok_or("WINDOW_EXPIRED")?;
            let check = |state: &InputState, expected| -> Result<(), String> {
                if cancelled()
                    || state.epoch() != expected
                    || start.elapsed() >= Duration::from_secs(2)
                {
                    return Err("WINDOW_CANCELLED".into());
                }
                if !state.recovery_clear() {
                    return Err("WINDOW_BUSY".into());
                }
                Ok(())
            };
            let video_epoch = {
                let state = input.lock().unwrap();
                check(&state, epoch)?;
                state.video_epoch()
            };
            let _dpi = PhysicalPixels::enter()?;
            let original = unsafe { GetForegroundWindow() };
            let target = if call.key.is_empty() {
                let window = inspect(exe, None)?;
                let life = Some(self.selection.watch(window.hwnd)?);
                BoundWindow {
                    window,
                    exe: exe.to_ascii_lowercase(),
                    life,
                }
            } else {
                self.selection.select(exe, &call.key)?.refreshed(true)?
            };
            target.verify_mode(true)?;
            sources.retain_matching(&keys, &target, video_epoch, original)?;
            let next = {
                let mut state = input.lock().unwrap();
                check(&state, epoch)?;
                state.retire_for_foreground()?;
                state.epoch()
            };
            // Retire capture evidence immediately. The serial worker will keep
            // only verified selectors for the explicitly activated lifetime.
            if call.key.is_empty() { self.selection.clear_references(); }
            *self = Self {
                selection: std::mem::take(&mut self.selection),
                epoch: next,
                capture_report: self.capture_report.take(),
                ..Self::default()
            };
            let status = activation::attempt(
                &target.window,
                original,
                || {
                    target.verify_mode(true)?;
                    check(&input.lock().unwrap(), next)?;
                    Ok((target.window.clone(), unsafe { GetForegroundWindow() }))
                },
                || {
                    let state = input.lock().unwrap();
                    check(&state, next)?;
                    if unsafe { GetForegroundWindow() } != original {
                        return Err("WINDOW_CHANGED".into());
                    }
                    let dispatched =
                        unsafe { activation::SetForegroundWindow(target.window.hwnd) } != 0;
                    if !dispatched {
                        report_window_check_result("window_foreground_dispatch", 0);
                    }
                    Ok(dispatched)
                },
            )?;
            let mask = sources.retain_matching(&keys, &target, video_epoch, target.window.hwnd)?;
            target.verify_mode(false)?;
            check(&input.lock().unwrap(), next)?;
            if !call.key.is_empty() { self.selection.retain_activation(&call.key, &target)?; }
            Ok(format!("{status}:{mask}"))
        };
        let result = run();
        if result.is_err() {
            sources.revoke_all();
            self.selection.clear_references();
        }
        result
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn binding(observe: bool) -> Binding {
        Binding {
            origin: None,
            target: BoundWindow::fixture(),
            epoch: 8,
            observe,
            luid: 9,
            revoked: Arc::new(AtomicBool::new(false)),
            report: Arc::new(|_, _| {}),
        }
    }

    #[test]
    fn foreground_matches_exact_window_not_process_name() {
        let b = binding(false);
        let w = &b.target;
        let hwnd = w.window.hwnd;
        assert!(b.matches_activation(w, 8, hwnd));
        assert!(!b.matches_activation(w, 8, hwnd + 1));
        assert!(!b.matches_activation(w, 9, hwnd));
        for field in 0..7 {
            let mut t = w.clone();
            match field {
                0 => t.window.hwnd += 1,
                1 => t.window.pid += 1,
                2 => t.window.tid += 1,
                3 => t.window.started_at += 1,
                4 => t.window.session += 1,
                5 => t.window.client.right += 1,
                _ => t.exe = "other.exe".into(),
            }
            assert!(!b.matches_activation(&t, 8, t.window.hwnd));
        }
        b.revoked.store(true, Ordering::Release);
        assert!(!b.matches_activation(w, 8, hwnd));
    }

    #[test]
    fn only_observe_can_survive_refocus_and_all_readers_keep_one_binding() {
        let sources = Sources::default();
        let foreground = binding(false);
        let observe = binding(true);
        let target = observe.target.clone();
        for (key, b) in [
            ("a", foreground.clone()),
            ("b", observe.clone()),
            ("c", binding(true)),
        ] {
            sources
                .0
                .lock()
                .unwrap()
                .insert(key.into(), (b, Instant::now(), 2));
        }
        let keys = ["a", "b"];
        assert_eq!(
            sources
                .retain_checked(&keys, &target, 8, 0, |_| true)
                .unwrap(),
            2
        );
        assert!(foreground.revoked.load(Ordering::Acquire));
        assert_eq!(sources.0.lock().unwrap().len(), 1);
        assert_eq!(sources.0.lock().unwrap()["b"].2, 2);
        assert_eq!(
            sources
                .retain_checked(&keys, &target, 8, target.window.hwnd, |_| true)
                .unwrap(),
            2
        );
        assert!(!observe.revoked.load(Ordering::Acquire));
        assert_eq!(
            sources
                .retain_checked(&keys, &target, 8, target.window.hwnd, |_| false)
                .unwrap(),
            0
        );
        assert!(observe.revoked.load(Ordering::Acquire));
    }

    #[test]
    fn late_confirmation_cannot_restore_a_cleared_binding() {
        let sources = Sources::default();
        let b = binding(true);
        sources
            .0
            .lock()
            .unwrap()
            .insert("test".into(), (b.clone(), Instant::now(), 1));
        let kept = sources
            .retain_checked(&["test"], &b.target, 8, 0, |_| {
                sources.revoke_all();
                true
            })
            .unwrap();
        assert_eq!(kept, 0);
        assert!(b.revoked.load(Ordering::Acquire));
    }

    #[test]
    fn activation_selectors_are_bounded_and_distinct() {
        let keys: Vec<_> = (0..9).map(|i| format!("{i:032}")).collect();
        assert_eq!(requested(&keys[..8].join(",")).unwrap().len(), 8);
        assert!(requested(&keys.join(",")).is_err());
        assert!(requested(&format!("{0},{0}", keys[0])).is_err());
        assert!(requested("").is_err());
        assert!(requested("bad").is_err());
    }
}
