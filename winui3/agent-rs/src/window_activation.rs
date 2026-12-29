//! One explicit foreground request. No synthesized input and no alternate target.
use super::*;
use crate::{gpu_direct_capture, window_input::InputState};
use std::sync::Mutex;

#[link(name = "user32")]
unsafe extern "system" {
    pub(super) fn SetForegroundWindow(hwnd: isize) -> i32;
    fn IsWindowEnabled(hwnd: isize) -> i32;
    fn GetUserObjectInformationW(handle: isize, index: i32, data: *mut std::ffi::c_void, size: u32, needed: *mut u32) -> i32;
    fn GetThreadDesktop(thread: u32) -> isize;
    fn OpenInputDesktop(flags: u32, inherit: i32, access: u32) -> isize;
    fn CloseDesktop(desk: isize) -> i32;
    fn EnumDesktopWindows(desk: isize, visit: unsafe extern "system" fn(isize, isize) -> i32, data: isize) -> i32;
}
#[link(name = "wtsapi32")]
unsafe extern "system" {
    fn WTSQuerySessionInformationW(server: isize, session: u32, class: i32, data: *mut *mut i32, size: *mut u32) -> i32;
    fn WTSFreeMemory(data: *mut i32);
}

fn last_win32_error() -> u32 {
    std::io::Error::last_os_error().raw_os_error().unwrap_or(0) as u32
}

pub(super) fn interactive(target: &Window, report: &mut impl FnMut(&'static str, u32)) -> bool {
    interactive_for(target, false, report)
}

// Never infer ownership from access denied. Only the verified foreground system
// shell may substitute a full enumeration of the current input desktop.
fn on_input_desktop(w: &Window) -> bool {
    struct Match { hwnd: isize, seen: bool }
    unsafe extern "system" fn visit(hwnd: isize, data: isize) -> i32 {
        let m = unsafe { &mut *(data as *mut Match) };
        m.seen |= hwnd == m.hwnd;
        1
    }
    let mut m = Match { hwnd: w.hwnd, seen: false };
    unsafe {
        if GetForegroundWindow() != w.hwnd || GetAncestor(w.hwnd, 2) != w.hwnd { return false; }
        let desk = OpenInputDesktop(0, 0, 0x41); // DESKTOP_ENUMERATE | DESKTOP_READOBJECTS
        if desk == 0 { return false; }
        let mut input = 0i32;
        let mut bytes = 0;
        let ok = EnumDesktopWindows(desk, visit, (&mut m as *mut Match) as isize) != 0 && m.seen
            && GetUserObjectInformationW(desk, 6, (&mut input as *mut i32).cast(), 4, &mut bytes) != 0
            && input != 0 && bytes == 4 && GetForegroundWindow() == w.hwnd
            && owner_matches(w.hwnd, w.pid, w.tid) && IsWindowEnabled(w.hwnd) != 0;
        CloseDesktop(desk) != 0 && ok
    }
}

pub(super) fn interactive_for(target: &Window, shell: bool, report: &mut impl FnMut(&'static str, u32)) -> bool {
    if target.session == 0 || !gpu_direct_capture::interactive_desktop(&mut *report) { return false; }
    unsafe {
        let mut state = std::ptr::null_mut();
        let mut bytes = 0;
        // WTSConnectState / WTSActive. A disconnected session can still have a default desktop.
        if WTSQuerySessionInformationW(0, target.session, 8, &mut state, &mut bytes) == 0 {
            let code = last_win32_error();
            if !state.is_null() { WTSFreeMemory(state); }
            report("window_probe_session_query", code);
            return false;
        }
        if state.is_null() || bytes != std::mem::size_of::<i32>() as u32 {
            if !state.is_null() { WTSFreeMemory(state); }
            report("window_probe_session_size", bytes);
            return false;
        }
        let status = *state;
        WTSFreeMemory(state);
        if status != 0 {
            report("window_probe_session_inactive", status as u32);
            return false;
        }
        let desk = GetThreadDesktop(target.tid); // borrowed, never CloseDesktop
        if desk == 0 {
            let error = last_win32_error();
            if shell && error == 5 && on_input_desktop(target) {
                report("window_probe_shell_verified", 1);
                return true;
            }
            report("window_probe_thread_desktop", error);
            return false;
        }
        if IsWindowEnabled(target.hwnd) == 0 {
            report("window_probe_target_disabled", 0);
            return false;
        }
        let mut input = 0;
        // UOI_IO identifies the thread desktop as the one currently receiving input.
        if GetUserObjectInformationW(desk, 6, (&mut input as *mut i32).cast(), 4, &mut bytes) == 0 {
            report("window_probe_input_desktop", last_win32_error());
            return false;
        }
        if input == 0 { report("window_probe_not_input_desktop", 0); }
        input != 0
    }
}

pub(super) fn attempt(target: &Window, original: isize, mut observe: impl FnMut() -> Result<(Window, isize), String>,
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
        input: &Mutex<InputState>, cancelled: impl Fn() -> bool,
        mut report: impl FnMut(&'static str, u32)) -> Result<&'static str, String> {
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
        if !interactive(&target, &mut report) { return Err("WINDOW_NOT_INTERACTIVE".into()); }
        // Drop cached exports outside the input lock. Never recycle a pre-activation binding.
        *self = Self { capture_report: self.capture_report.take(), ..Self::default() };
        attempt(&target, original, || {
            let observed = inspect(exe, None)?;
            if !interactive(&observed, &mut report) { return Err("WINDOW_NOT_INTERACTIVE".into()); }
            check(&input.lock().unwrap())?;
            Ok((observed, unsafe { GetForegroundWindow() }))
        }, || {
            let mut state = input.lock().unwrap();
            check(&state)?;
            state.stop()?; // no lease, advances the epoch without emitting input
            current.set(state.epoch());
            if cancelled() || unsafe { GetForegroundWindow() } != original { return Err("WINDOW_CHANGED".into()); }
            let dispatched = unsafe { SetForegroundWindow(target.hwnd) } != 0;
            if !dispatched { report_window_check_result("window_foreground_dispatch", 0); }
            Ok(dispatched)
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
            assert_eq!(frames.activate(Some("demo.exe"), queued, &input, || cancelled, |_, _| {}).unwrap_err(), "WINDOW_CANCELLED");
        }
    }
}
#[path = "window_action_v2.rs"]
mod actions;
pub(super) use actions::Pick;
