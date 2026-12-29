//! Connection-local references. The serial MCP worker owns and pumps the out-of-context hook.
use super::*;
use serde_json::json;
use std::{
    cell::RefCell,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Weak,
    },
};

type Callback = extern "system" fn(isize, u32, isize, i32, i32, u32, u32);
#[link(name = "user32")]
unsafe extern "system" {
    fn SetWinEventHook(
        first: u32,
        last: u32,
        module: isize,
        callback: Callback,
        pid: u32,
        tid: u32,
        flags: u32,
    ) -> isize;
    fn UnhookWinEvent(hook: isize) -> i32;
    fn PeekMessageW(
        msg: *mut std::ffi::c_void,
        hwnd: isize,
        min: u32,
        max: u32,
        remove: u32,
    ) -> i32;
    fn GetDpiForWindow(hwnd: isize) -> u32;
}
thread_local! { static LIVE: RefCell<HashMap<isize,Weak<AtomicBool>>> = RefCell::default(); }
// EVENT_SYSTEM_FOREGROUND is delivered on the serial capture worker. An A -> B -> A
// switch invalidates queued monitor pixels even when the final HWND is unchanged.
thread_local! { static FOREGROUND: Arc<std::sync::atomic::AtomicU64> = Arc::default(); }
// The input worker must read the installing capture worker's clock, not its own TLS.
pub(super) fn foreground_clock() -> Arc<std::sync::atomic::AtomicU64> { FOREGROUND.with(Arc::clone) }
extern "system" fn switched(_:isize,_:u32,_:isize,_:i32,_:i32,_:u32,_:u32) {
    FOREGROUND.with(|n| n.fetch_add(1,Ordering::AcqRel));
}
pub(super) fn foreground_generation() -> u64 {
    pump();
    FOREGROUND.with(|n| n.load(Ordering::Acquire))
}
#[test]
fn foreground_round_trip_invalidates_queued_pixels() {
    let clock=foreground_clock();
    let start=clock.load(Ordering::Acquire);
    switched(0,3,2,0,0,0,0);switched(0,3,1,0,0,0,0);
    assert_ne!(std::thread::spawn(move||clock.load(Ordering::Acquire)).join().unwrap(),start);
}
extern "system" fn destroyed(_: isize, _: u32, h: isize, obj: i32, child: i32, _: u32, _: u32) {
    if obj == 0 && child == 0 {
        LIVE.with(|map| {
            if let Some(flag) = map.borrow_mut().remove(&h).and_then(|v| v.upgrade()) {
                flag.store(false, Ordering::Release);
            }
        });
    }
}
pub(super) fn pump() {
    let mut msg = [0usize; 10];
    unsafe {
        PeekMessageW(msg.as_mut_ptr().cast(), 0, 0, 0, 0);
    }
}
#[derive(Clone, Debug)]
pub(super) struct Life {
    valid: Arc<AtomicBool>,
    explicit: bool,
    dpi: u32,
}
impl PartialEq for Life {
    fn eq(&self, b: &Self) -> bool {
        Arc::ptr_eq(&self.valid, &b.valid) && self.explicit == b.explicit && self.dpi == b.dpi
    }
}
impl Eq for Life {}
impl Life {
    fn new(h: isize, explicit: bool) -> Result<Self, String> {
        let valid = LIVE.with(|map| {
            let mut m = map.borrow_mut();
            m.retain(|_, v| v.strong_count() > 0);
            m.get(&h).and_then(Weak::upgrade).unwrap_or_else(|| {
                let flag = Arc::new(AtomicBool::new(true));
                m.insert(h, Arc::downgrade(&flag));
                flag
            })
        });
        let dpi = unsafe { GetDpiForWindow(h) };
        if dpi == 0 {
            report_window_check_result("window_query_dpi", dpi);
            return Err("WINDOW_DPI_UNKNOWN".into());
        }
        Ok(Self {
            valid,
            explicit,
            dpi,
        })
    }
    pub(super) fn check(&self, h: isize) -> Result<(), String> {
        pump();
        if !self.valid.load(Ordering::Acquire) { return Err("WINDOW_LIFETIME_CHANGED".into()); }
        let dpi = unsafe { GetDpiForWindow(h) };
        if dpi != self.dpi {
            let stage = if dpi == 0 { "window_query_dpi" } else { "window_dpi_changed" };
            report_window_check_result(stage, dpi);
            return Err("WINDOW_LIFETIME_CHANGED".into());
        }
        Ok(())
    }
}
#[derive(Default)]
pub(super) struct Registry {
    foreground_hook: isize,
    hook: isize,
    refs: HashMap<String, (Instant, BoundWindow)>,
    selected: Option<(String, BoundWindow)>,
}
impl Drop for Registry {
    fn drop(&mut self) {
        if self.foreground_hook != 0 && unsafe { UnhookWinEvent(self.foreground_hook) } == 0 {
            report_window_check_result("window_remove_event_hook", 0);
        }
        if self.hook != 0 && unsafe { UnhookWinEvent(self.hook) } == 0 {
            report_window_check_result("window_remove_event_hook", 0);
        }
    }
}
impl Registry {
    pub(super) fn track_foreground(&mut self) -> Result<u64,String> {
        if self.foreground_hook == 0 {
            self.foreground_hook = unsafe {SetWinEventHook(3,3,0,switched,0,0,0)};
            if self.foreground_hook == 0 {return Err("SKY_FOREGROUND_TRACKING".into());}
        }
        Ok(foreground_generation())
    }

    // Invalidate external selectors but keep the destruction hook for live video bindings.
    pub(super) fn clear_references(&mut self) { self.refs.clear(); }

    pub(super) fn watch(&mut self, hwnd: isize) -> Result<Life, String> {
        self.prepare()?;
        Life::new(hwnd, false)
    }

    // Only the private local capture opcode can consume this choice. It never
    // extends the lifetime of a reference in the public window list.
    pub(super) fn local_window(&mut self, exe: &str, token: &str) -> Result<BoundWindow,String> {
        self.prepare()?;
        let (_, b) = self.selected.as_ref().filter(|(k,b)| k == token && b.exe.eq_ignore_ascii_case(exe))
            .ok_or("WINDOW_REF_INVALID")?;
        b.identity()?;
        b.refreshed(false)
    }
    pub(super) fn referenced(&mut self, key: &str) -> Result<BoundWindow,String> {
        self.prepare()?;
        let b = &self.refs.get(key).ok_or("INPUT_REF_EXPIRED")?.1;
        b.identity()?;
        b.refreshed(false)
    }

    pub(super) fn shell_lifetime(&mut self, hwnd: isize) -> Result<Life, String> {
        self.prepare()?;
        Life::new(hwnd, true)
    }

    pub(super) fn current_foreground(&mut self) -> Result<Option<BoundWindow>, String> {
        self.prepare()?;
        let hwnd = unsafe { GetForegroundWindow() };
        if hwnd == 0 { return Ok(None); }
        let (pid, _) = window_owner(hwnd).map_err(|_| "SKY_FOREGROUND")?;
        let exe = fullscreen::basename(pid).ok_or("SKY_FOREGROUND")?;
        if exe.eq_ignore_ascii_case("explorer.exe") { return Ok(None); }
        let life = Life::new(hwnd, true)?;
        let window = inspect_selected(&exe, Some(hwnd), Some(hwnd))?;
        let bound = BoundWindow { window, exe: exe.to_ascii_lowercase(), life: Some(life) };
        bound.identity()?;
        Ok(Some(bound))
    }

    fn prepare(&mut self) -> Result<(), String> {
        if self.hook == 0 {
            self.hook = unsafe { SetWinEventHook(0x8001, 0x8001, 0, destroyed, 0, 0, 0) };
            if self.hook == 0 {
                report_window_check_result("window_install_event_hook", 0);
                return Err("WINDOW_TRACKING_UNAVAILABLE".into());
            }
        }
        pump();
        self.refs.retain(|_, (t, b)| {
            t.elapsed() < Duration::from_secs(30)
                && b.life
                    .as_ref()
                    .is_some_and(|l| l.valid.load(Ordering::Acquire))
        });
        Ok(())
    }
    fn candidates(&mut self, exe: &str, explicit: bool) -> Result<Vec<BoundWindow>, String> {
        self.prepare()?;
        if !validate_exe(exe) {
            return Err("INVALID_PROCESS_EXE".into());
        }
        let rows = enumerate_visible(true).ok_or("WINDOW_ENUM_FAILED")?;
        let session = current_window_session().map_err(|_| "WINDOW_SESSION_UNKNOWN")?;
        let mut path = vec![0; 32768];
        let mut result = vec![];
        for (hwnd, pid, tid) in rows {
            if dwm_attr::<u32>(hwnd, 14)? != 0 || !candidate_matches(pid, exe, &mut path)? {
                continue;
            }
            let life = Life::new(hwnd, explicit)?;
            let started_at = process_start(pid, exe, session, &mut path)?;
            let window = Window {
                hwnd,
                pid,
                tid,
                started_at,
                session,
                client: read_client_rect(hwnd).ok_or("WINDOW_CHANGED")?,
                frame: Rect::default(),
            };
            let b = BoundWindow {
                window,
                exe: exe.to_ascii_lowercase(),
                life: Some(life),
            };
            b.identity()?;
            result.push(b);
            if result.len() > 32 {
                return Err("WINDOW_LIMIT".into());
            }
        }
        Ok(result)
    }
    pub(super) fn select(&mut self, exe: &str, key: &str) -> Result<BoundWindow, String> {
        self.prepare()?;
        let b = if key.is_empty() {
            let mut rows = self.candidates(exe, false)?;
            if rows.len() != 1 {
                let stage = if rows.is_empty() { "window_no_match" } else { "window_ambiguous" };
                report_window_check_result(stage, rows.len() as u32);
                return Err("WINDOW_NOT_UNIQUE".into());
            }
            rows.remove(0)
        } else {
            self.refs
                .get(key)
                .filter(|(_, b)| b.exe.eq_ignore_ascii_case(exe))
                .ok_or("WINDOW_REF_INVALID")?
                .1
                .clone()
        };
        b.identity()?;
        Ok(b)
    }
}
impl BoundWindow {
    pub(super) fn identity(&self) -> Result<(), String> {
        self.identity_for(false)
    }
    pub(super) fn identity_for(&self, verified_shell: bool) -> Result<(), String> {
        let w = &self.window;
        if !owner_matches(w.hwnd, w.pid, w.tid)
            || unsafe { IsWindowVisible(w.hwnd) } == 0
            || dwm_attr::<u32>(w.hwnd, 14)? != 0
            || !activation::interactive_for(w, verified_shell, &mut crate::session::report_window_probe)
            || process_start(w.pid, &self.exe, w.session, &mut vec![0; 32768])? != w.started_at
        {
            return Err("WINDOW_CHANGED_OR_UNAVAILABLE".into());
        }
        self.life
            .as_ref()
            .ok_or("WINDOW_NOT_TRACKED")?
            .check(w.hwnd)
    }
    pub(super) fn refreshed(&self, observe: bool) -> Result<Self, String> {
        let life = self.life.as_ref().ok_or("WINDOW_NOT_TRACKED")?;
        let h = self.window.hwnd;
        if unsafe { IsIconic(h) } != 0 {
            return Err("WINDOW_MINIMIZED".into());
        }
        let window = inspect_selected(
            &self.exe,
            (!observe).then(|| unsafe { GetForegroundWindow() }),
            life.explicit.then_some(h),
        )?;
        if !same_identity(&self.window, &window)
            || !activation::interactive(&window, &mut crate::session::report_window_probe)
        {
            return Err("WINDOW_IDENTITY_CHANGED".into());
        }
        life.check(h)?;
        Ok(Self {
            window,
            ..self.clone()
        })
    }
    pub(super) fn verify_mode(&self, observe: bool) -> Result<(), String> {
        if self.refreshed(observe)? != *self {
            return Err("WINDOW_GEOMETRY_CHANGED".into());
        }
        Ok(())
    }
}
fn same_identity(a: &Window, b: &Window) -> bool {
    (a.hwnd, a.pid, a.tid, a.started_at, a.session)
        == (b.hwnd, b.pid, b.tid, b.started_at, b.session)
}
impl WindowFrames {
    pub(crate) fn fullscreen_bind(&mut self, key: &str, x: i32, y: i32) -> Result<String, String> {
        let _dpi = PhysicalPixels::enter()?;
        self.selection.prepare()?;
        let (at, target) = self.selection.refs.get(key).cloned().ok_or("FRAME_STALE")?;
        if at.elapsed() >= Duration::from_secs(30) { return Err("FRAME_STALE".into()); }
        target.verify_mode(false)?;
        let rect = target.window.client;
        let cx = x.checked_sub(rect.left).ok_or("POSITION_OUT_OF_BOUNDS")?;
        let cy = y.checked_sub(rect.top).ok_or("POSITION_OUT_OF_BOUNDS")?;
        target.check_point(cx, cy)?;
        let (binding, seq) = self.record_bound(&target);
        self.latest_input = Some((target, Instant::now()));
        self.input_source.clear();
        self.input_gpu = None;
        Ok(json!({"binding":binding,"seq":seq,"x":cx,"y":cy}).to_string())
    }
    pub(crate) fn choose_sky_window(&mut self, key: &str, clear: bool) -> Result<String,String> {
        if clear {
            if self.selection.selected.as_ref().is_some_and(|(k,_)| k == key) { self.selection.selected = None; }
            return Ok("cleared".into());
        }
        let _dpi = PhysicalPixels::enter()?;
        let b = self.selection.referenced(key)?;
        let token = secret::base64_encode(&secret::random_bytes(24));
        self.selection.selected = Some((token.clone(), b));
        Ok(token)
    }
    pub(crate) fn list_windows(&mut self, exe: &str) -> Result<String, String> {
        let _dpi = PhysicalPixels::enter()?;
        let rows = self.selection.candidates(exe, true)?;
        if rows.len() + self.selection.refs.len() > 128 {
            return Err("WINDOW_REF_LIMIT".into());
        }
        let mut out = vec![];
        for b in rows {
            let w = &b.window;
            let key = secret::base64_encode(&secret::random_bytes(24));
            out.push(json!({"window_ref":key,"visible":true,"minimized":unsafe{IsIconic(w.hwnd)}!=0,"foreground":unsafe{GetForegroundWindow()}==w.hwnd,"width":w.client.right,"height":w.client.bottom}));
            self.selection.refs.insert(key, (Instant::now(), b));
        }
        Ok(json!({"windows":out,"expiresMs":30000}).to_string())
    }
}
#[test]
fn destruction_retires_even_reused_handles() {
    let flag = Arc::new(AtomicBool::new(true));
    LIVE.with(|m| m.borrow_mut().insert(17, Arc::downgrade(&flag)));
    destroyed(0, 0, 17, 0, 1, 0, 0);
    assert!(flag.load(Ordering::Acquire));
    destroyed(0, 0, 17, 0, 0, 0, 0);
    assert!(!flag.load(Ordering::Acquire));
    let a = super::tests::window();
    let mut b = a.clone();
    b.started_at += 1;
    assert!(!same_identity(&a, &b));
}

#[path = "fullscreen.rs"]
mod fullscreen;
