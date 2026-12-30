use super::*;
use serde_json::json;
#[link(name = "user32")]
unsafe extern "system" {
    fn ShowWindowAsync(hwnd: isize, cmd: i32) -> i32;
    fn PostMessageW(hwnd: isize, msg: u32, wparam: usize, lparam: isize) -> i32;
    fn IsWindow(hwnd: isize) -> i32;
    fn GetCursorPos(point: *mut Point) -> i32;
    fn GetAsyncKeyState(key: i32) -> i16;
}
pub(in crate::window_capture) struct Pick {
    target: BoundWindow,
    focus: isize,
    point: (i32, i32),
    issued: Instant,
    token: String,
    reference: String,
}
impl Pick {
    fn matches(
        &self,
        target: &BoundWindow,
        focus: isize,
        point: (i32, i32),
        key: &str,
        reference: &str,
    ) -> bool {
        self.issued.elapsed() < Duration::from_secs(5)
            && self.target == *target
            && self.focus == focus
            && self.point == point
            && self.token == key
            && self.reference == reference
    }
}
impl WindowFrames {
    pub(crate) fn action_v2(
        &mut self,
        exe: &str,
        c: &desktop::CallParams,
        queued: Option<(u64, Instant)>,
        input: &Mutex<InputState>,
        cancel: impl Fn() -> bool,
    ) -> Result<String, String> {
        let (epoch, start) = queued.ok_or("WINDOW_EXPIRED")?;
        let check = |s: &InputState| -> Result<(), String> {
            if s.blocks_legacy()
                || s.epoch() != epoch
                || start.elapsed() >= Duration::from_secs(2)
                || cancel()
            {
                Err("WINDOW_BUSY_OR_CANCELLED".into())
            } else {
                Ok(())
            }
        };
        check(&input.lock().unwrap())?;
        let _dpi = PhysicalPixels::enter()?;
        let saved = self.pick.take();
        let focus = unsafe { GetForegroundWindow() };
        let point = (c.x, c.y);
        let b = self.selection.select(exe, &c.key)?;
        let h = b.window.hwnd;
        let method = c.button.as_str();
        if method == "verify_foreground_v1" && !c.key.is_empty() {
            b.verify_mode(true)?;
            check(&input.lock().unwrap())?;
            if unsafe { GetForegroundWindow() } != focus { return Err("WINDOW_CHANGED".into()); }
            return Ok(if focus == h { "current" } else { "switch" }.into());
        }
        let target = if method == "restore" || method == "close" {
            if method == "restore" && unsafe { IsIconic(h) } == 0 {
                return Err("WINDOW_NOT_MINIMIZED".into());
            }
            b
        } else {
            b.refreshed(true)?
        };
        let stable = || -> Result<(), String> {
            target.verify_mode(true)?;
            if unsafe { GetForegroundWindow() } != focus {
                return Err("WINDOW_FOCUS_CHANGED".into());
            }
            target.hit(c.x, c.y, false)?;
            Ok(())
        };
        if method == "pick" {
            stable()?;
            let (w, hgt, crop) = target.window.geometry()?;
            let (mut pixels, time) = wgc_capture::capture_window_bgra(false, h, w, hgt, crop, &stable, self.capture_report())?;
            let (width, height) = (crop[2] as i32, crop[3] as i32);
            let png = desktop::encode_bgrx_to_png(width, height, &mut pixels)?;
            if png.len() > (proto::MAX_SHOT_LINE_BYTES - 2048) / 4 * 3 {
                return Err("PREVIEW_TOO_LARGE".into());
            }
            stable()?;
            check(&input.lock().unwrap())?;
            let token = secret::base64_encode(&secret::random_bytes(24));
            self.pick = Some(Pick {
                target,
                focus,
                point,
                issued: start,
                token: token.clone(),
                reference: c.key.clone(),
            });
            return Ok(json!({"ticket":token,"png":secret::base64_encode(&png),"width":width,"height":height,"capturedAtMs":time,"x":c.x,"y":c.y}).to_string());
        }
        let pick = if method == "pointer" {
            stable()?;
            Some(
                saved
                    .filter(|p| p.matches(&target, focus, point, &c.text, &c.key))
                    .ok_or("PICK_INVALID")?,
            )
        } else {
            None
        };
        if !matches!(method, "foreground" | "restore" | "pointer" | "close") {
            return Err("INVALID_METHOD".into());
        }
        self.sources.clear();
        self.gpu = None;
        self.independent = None;
        self.latest_input = None;
        self.last = None;
        let mut state = input.lock().unwrap();
        check(&state)?;
        target.identity()?;
        if unsafe { GetForegroundWindow() } != focus {
            return Err("WINDOW_CHANGED".into());
        }
        state.stop()?;
        let next = state.epoch();
        let valid = || !cancel() && start.elapsed() < Duration::from_secs(2);
        if !valid() {
            return Err("WINDOW_CANCELLED".into());
        }
        if let Some(p) = pick {
            stable()?;
            let (x, y) = target.hit(c.x, c.y, false)?;
            if unsafe { GetAsyncKeyState(1) } < 0 {
                return Err("POINTER_BUSY".into());
            }
            desktop::window_pointer(x, y, desktop::WindowPointer::Move)?;
            stable()?;
            let mut pos = Point::default();
            if unsafe { GetCursorPos(&mut pos) } == 0 {
                window_error("window_get_cursor_position");
                return Err("POINTER_CHANGED".into());
            }
            if (pos.x, pos.y) != (x, y)
                || unsafe { GetAsyncKeyState(1) } < 0
                || !valid()
                || !p.matches(&target, focus, point, &c.text, &c.key)
            {
                return Err("POINTER_CHANGED".into());
            }
            state.click_once(target.clone(), &c.id)?;
        } else if method == "restore" {
            if unsafe { IsIconic(h) } == 0 {
                return Err("RESTORE_DENIED".into());
            }
            if unsafe { ShowWindowAsync(h, 9) } == 0 {
                report_window_check_result("window_restore_dispatch", 0);
                return Err("RESTORE_DENIED".into());
            }
        } else if method == "close" {
            const WM_CLOSE: u32 = 0x0010;
            if unsafe { PostMessageW(h, WM_CLOSE, 0, 0) } == 0 {
                report_window_check_result("window_close_dispatch", 0);
                return Err("CLOSE_DENIED".into());
            }
        } else {
            target.verify_mode(true)?;
            if focus != h && unsafe { SetForegroundWindow(h) } == 0 {
                report_window_check_result("window_foreground_dispatch", 0);
                return Err("FOREGROUND_DENIED".into());
            }
        }
        drop(state);
        if method == "close" {
            let until = Instant::now() + Duration::from_millis(500);
            loop {
                if !valid() || input.lock().unwrap().epoch() != next {
                    return Err("WINDOW_CANCELLED".into());
                }
                let closed = unsafe { IsWindow(h) } == 0 || target.identity().is_err();
                if closed || Instant::now() >= until {
                    return Ok(json!({"status":"close","closed":closed,"dispatched":true,"requiresObservation":true}).to_string());
                }
                std::thread::sleep(Duration::from_millis(10));
            }
        }
        let until = Instant::now() + Duration::from_millis(500);
        loop {
            if !valid() || input.lock().unwrap().epoch() != next || target.identity().is_err() {
                return Err(if method == "pointer" {
                    "POINTER_RELEASED_FOCUS_UNKNOWN"
                } else {
                    "WINDOW_CHANGED_AFTER_DISPATCH"
                }
                .into());
            }
            let foreground = unsafe { GetForegroundWindow() } == h;
            let restored = unsafe { IsIconic(h) } == 0;
            if (method == "restore" && restored) || foreground || Instant::now() >= until {
                if method == "foreground" && !foreground {
                    return Err("FOREGROUND_UNCONFIRMED".into());
                }
                if restored {
                    target.refreshed(true).map_err(|_| {
                        if method == "pointer" {
                            "POINTER_RELEASED_WINDOW_CHANGED"
                        } else {
                            "WINDOW_CHANGED_AFTER_DISPATCH"
                        }
                    })?;
                }
                if method == "foreground" && !c.key.is_empty() {
                    target.verify_mode(false)?;
                    let state = input.lock().unwrap();
                    if !valid() || state.epoch() != next || unsafe { GetForegroundWindow() } != h {
                        return Err("WINDOW_CHANGED_AFTER_DISPATCH".into());
                    }
                    self.selection.retain_activation(&c.key, &target)?;
                    *self = Self { selection: std::mem::take(&mut self.selection), epoch: next,
                        capture_report: self.capture_report.take(), ..Self::default() };
                }
                return Ok(json!({"status":method,"foreground":foreground,"restored":method=="restore"&&restored,"dispatched":method!="foreground"||focus!=h,"released":method=="pointer","requiresObservation":true}).to_string());
            }
            std::thread::sleep(Duration::from_millis(10));
        }
    }
}
#[test]
fn pick_binds_focus_position_and_deadline() {
    let target = BoundWindow::fixture();
    let mut p = Pick {
        target: target.clone(),
        focus: 7,
        point: (2, 3),
        issued: Instant::now(),
        token: "ticket".into(),
        reference: "ref".into(),
    };
    assert!(p.matches(&target, 7, (2, 3), "ticket", "ref"));
    assert!(!p.matches(&target, 8, (2, 3), "ticket", "ref"));
    assert!(!p.matches(&target, 7, (2, 4), "ticket", "ref"));
    p.issued -= Duration::from_secs(5);
    assert!(!p.matches(&target, 7, (2, 3), "ticket", "ref"));
}
