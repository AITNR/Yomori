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
            return Err("WINDOW_DPI_UNKNOWN".into());
        }
        Ok(Self {
            valid,
            explicit,
            dpi,
        })
    }
    fn check(&self, h: isize) -> Result<(), String> {
        pump();
        if !self.valid.load(Ordering::Acquire) || unsafe { GetDpiForWindow(h) } != self.dpi {
            return Err("WINDOW_LIFETIME_CHANGED".into());
        }
        Ok(())
    }
}
#[derive(Default)]
pub(super) struct Registry {
    hook: isize,
    refs: HashMap<String, (Instant, BoundWindow)>,
}
impl Drop for Registry {
    fn drop(&mut self) {
        if self.hook != 0 {
            unsafe {
                UnhookWinEvent(self.hook);
            }
        }
    }
}
extern "system" fn collect(h: isize, arg: isize) -> i32 {
    if unsafe { IsWindowVisible(h) } != 0 {
        let mut pid = 0;
        let tid = unsafe { GetWindowThreadProcessId(h, &mut pid) };
        if tid == 0 || pid == 0 {
            return 0;
        }
        unsafe {
            (&mut *(arg as *mut Vec<CandidateWindow>)).push((h, pid, tid));
        }
    }
    1
}
impl Registry {
    fn prepare(&mut self) -> Result<(), String> {
        if self.hook == 0 {
            self.hook = unsafe { SetWinEventHook(0x8001, 0x8001, 0, destroyed, 0, 0, 0) };
            if self.hook == 0 {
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
        let mut rows: Vec<CandidateWindow> = vec![];
        if unsafe { EnumWindows(collect, (&mut rows as *mut Vec<_>) as isize) } == 0 {
            return Err("WINDOW_ENUM_FAILED".into());
        }
        let session = wts::current_session_id().ok_or("WINDOW_SESSION_UNKNOWN")?;
        let mut path = vec![0; 32768];
        let mut result = vec![];
        for (hwnd, pid, tid) in rows {
            if dwm_attr::<u32>(hwnd, 14)? != 0 || !candidate_matches(pid, exe, &mut path)? {
                continue;
            }
            let life = Life::new(hwnd, explicit)?;
            let started_at = process_start(pid, exe, session, &mut path)?;
            let mut window = Window {
                hwnd,
                pid,
                tid,
                started_at,
                session,
                client: Rect::default(),
                frame: Rect::default(),
            };
            if unsafe { GetClientRect(hwnd, &mut window.client) } == 0 {
                return Err("WINDOW_CHANGED".into());
            }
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
        let w = &self.window;
        let mut pid = 0;
        if unsafe { GetWindowThreadProcessId(w.hwnd, &mut pid) } != w.tid
            || pid != w.pid
            || unsafe { IsWindowVisible(w.hwnd) } == 0
            || dwm_attr::<u32>(w.hwnd, 14)? != 0
            || !activation::interactive(w, &mut crate::session::report_window_probe)
            || process_start(pid, &self.exe, w.session, &mut vec![0; 32768])? != w.started_at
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
