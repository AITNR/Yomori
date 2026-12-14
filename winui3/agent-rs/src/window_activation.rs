//! One explicit foreground request. No synthesized input and no alternate target.
use super::*;
use crate::{gpu_direct_capture, window_input::InputState};
use std::sync::Mutex;

#[link(name = "user32")]
unsafe extern "system" {
    fn SetForegroundWindow(hwnd: isize) -> i32;
    fn IsWindowEnabled(hwnd: isize) -> i32;
    fn GetUserObjectInformationW(handle: isize, index: i32, data: *mut std::ffi::c_void, size: u32, needed: *mut u32) -> i32;
    fn GetThreadDesktop(thread: u32) -> isize;
}
#[link(name = "wtsapi32")]
unsafe extern "system" {
    fn WTSQuerySessionInformationW(server: isize, session: u32, class: i32, data: *mut *mut i32, size: *mut u32) -> i32;
    fn WTSFreeMemory(data: *mut i32);
}

pub(super) fn interactive(target: &Window) -> bool {
    if target.session == 0 || !gpu_direct_capture::interactive_desktop() { return false; }
    unsafe {
        let mut state = std::ptr::null_mut();
        let mut bytes = 0;
        // WTSConnectState / WTSActive. A disconnected session can still have a default desktop.
        if WTSQuerySessionInformationW(0, target.session, 8, &mut state, &mut bytes) == 0 || state.is_null() { return false; }
        let active = bytes == 4 && *state == 0;
        WTSFreeMemory(state);
        let desk = GetThreadDesktop(target.tid); // borrowed, never CloseDesktop
        let mut input = 0;
        active && desk != 0 && IsWindowEnabled(target.hwnd) != 0
            && GetUserObjectInformationW(desk, 6, (&mut input as *mut i32).cast(), 4, &mut bytes) != 0 && input != 0 // UOI_IO
    }
}

fn attempt(target: &Window, original: isize, mut observe: impl FnMut() -> Result<(Window, isize), String>,
           dispatch: impl FnOnce() -> Result<bool, String>) -> Result<&'static str, String> {
    let (before, focus) = observe()?;
    if &before != target || focus != original { return Err("WINDOW_CHANGED".into()); }
    if focus == target.hwnd { return Ok("already_foreground"); }
    if !dispatch()? { return Err("FOREGROUND_DENIED".into()); }
    let until = Instant::now() + Duration::from_millis(500);
    while Instant::now() < until {
        let (after, focus) = observe()?;
        if &after != target || (focus != 0 && focus != original && focus != target.hwnd) {
            return Err("WINDOW_CHANGED_AFTER_DISPATCH".into());
        }
        if focus == target.hwnd && Instant::now() < until { return Ok("activated"); }
        std::thread::sleep(Duration::from_millis(10));
    }
    Err("FOREGROUND_UNCONFIRMED".into())
}

impl WindowFrames {
    pub(crate) fn activate(&mut self, exe: Option<&str>, queued: Option<(u64, Instant)>,
        input: &Mutex<InputState>, cancelled: impl Fn() -> bool) -> Result<&'static str, String> {
        let exe = exe.filter(|e| validate_exe(e)).ok_or("INVALID_PROCESS_EXE")?;
        let (epoch, received) = queued.ok_or("WINDOW_EXPIRED")?;
        let current = std::cell::Cell::new(epoch);
        let check = |state: &InputState| -> Result<(), String> {
            if cancelled() || state.epoch() != current.get() || received.elapsed() >= Duration::from_secs(2) {
                return Err("WINDOW_CANCELLED".into());
            }
            if state.blocks_legacy() { return Err("WINDOW_BUSY".into()); }
            Ok(())
        };
        check(&input.lock().unwrap())?;
        let _dpi = PhysicalPixels::enter()?;
        let original = unsafe { GetForegroundWindow() };
        let target = inspect(exe, None)?;
        if !interactive(&target) { return Err("WINDOW_NOT_INTERACTIVE".into()); }
        // Drop cached exports outside the input lock. Never recycle a pre-activation binding.
        *self = Self::default();
        attempt(&target, original, || {
            let observed = inspect(exe, None)?;
            if !interactive(&observed) { return Err("WINDOW_NOT_INTERACTIVE".into()); }
            check(&input.lock().unwrap())?;
            Ok((observed, unsafe { GetForegroundWindow() }))
        }, || {
            let mut state = input.lock().unwrap();
            check(&state)?;
            state.stop()?; // no lease, advances the epoch without emitting input
            current.set(state.epoch());
            if cancelled() || unsafe { GetForegroundWindow() } != original { return Err("WINDOW_CHANGED".into()); }
            Ok(unsafe { SetForegroundWindow(target.hwnd) } != 0)
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use super::super::tests::window;
    #[test]
    fn activation_is_one_shot_and_requires_confirmation() {
        let w = window();
        for old in [0, 7] {
            let mut frames = [old, w.hwnd].into_iter();
            assert_eq!(attempt(&w, old, || Ok((w.clone(), frames.next().unwrap())), || Ok(true)).unwrap(), "activated");
            assert_eq!(attempt(&w, old, || Ok((w.clone(), old)), || Ok(false)).unwrap_err(), "FOREGROUND_DENIED");
        }
        assert_eq!(attempt(&w, w.hwnd, || Ok((w.clone(), w.hwnd)), || panic!()).unwrap(), "already_foreground");
        assert!(attempt(&w, 0, || Ok((w.clone(), 7)), || panic!()).is_err());
        let mut other = w.clone(); other.started_at += 1;
        assert!(attempt(&w, 0, || Ok((other.clone(), 0)), || panic!()).is_err());
        let mut frames = [w.clone(), other].into_iter();
        assert!(attempt(&w, 0, || Ok((frames.next().unwrap(), 0)), || Ok(true)).is_err());
    }
    #[test]
    fn activation_rejects_ambiguous_stale_and_cancelled() {
        assert!(select_unique([(1,2,3),(4,2,3)].into_iter(), None).is_err());
        assert!(select_unique([(1,2,3)].into_iter(), None).is_ok());
        let mut frames = WindowFrames::default();
        let input = Mutex::new(InputState::default());
        for (epoch, age, cancelled) in [(1,0,false), (0,3,false), (0,0,true)] {
            let queued = Some((epoch, Instant::now() - Duration::from_secs(age)));
            assert_eq!(frames.activate(Some("demo.exe"), queued, &input, || cancelled).unwrap_err(), "WINDOW_CANCELLED");
        }
    }
}
#[path = "window_action_v2.rs"]
mod actions;
pub(super) use actions::Pick;
