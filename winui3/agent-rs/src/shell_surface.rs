//! Only for a locally granted, independent single-monitor source. Scene tokens are
//! deliberately never inserted into WindowFrames::last / latest_input.
use super::*;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
#[path = "shell_metadata.rs"]
mod metadata;

type Check<T> = Result<T, String>;
const DENY: &str = "INPUT_TARGET";
#[link(name = "user32")]
unsafe extern "system" {
    fn GetShellWindow() -> isize;
    fn GetClassNameW(hwnd: isize, buf: *mut u16, len: i32) -> i32;
    fn GetWindow(hwnd: isize, cmd: u32) -> isize;
    fn GetWindowRect(hwnd: isize, r: *mut Rect) -> i32;
    fn GetDpiForWindow(hwnd: isize) -> u32;
}
#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetCurrentProcess() -> *mut std::ffi::c_void;
    fn GetWindowsDirectoryW(buf: *mut u16, len: u32) -> u32;
    fn GetApplicationUserModelId(handle: isize, n: *mut u32, buf: *mut u16) -> i32;
}
#[link(name = "advapi32")]
unsafe extern "system" {
    fn OpenProcessToken(
        process: *mut std::ffi::c_void,
        access: u32,
        token: *mut *mut std::ffi::c_void,
    ) -> i32;
    fn GetTokenInformation(
        token: *mut std::ffi::c_void,
        kind: i32,
        ptr: *mut std::ffi::c_void,
        len: u32,
        actual: *mut u32,
    ) -> i32;
    fn EqualSid(left: *const std::ffi::c_void, right: *const std::ffi::c_void) -> i32;
}
fn same_user(process: isize) -> bool {
    fn user(p: isize, buf: &mut [usize; 64]) -> bool {
        let mut token = std::ptr::null_mut();
        if unsafe { OpenProcessToken(p as *mut _, 8, &mut token) } == 0 || token.is_null() {
            return false;
        }
        let token = WindowProcess(token as isize);
        let mut needed = 0;
        unsafe {
            GetTokenInformation(
                token.0 as *mut _,
                1,
                buf.as_mut_ptr().cast(),
                std::mem::size_of_val(buf) as u32,
                &mut needed,
            ) != 0
                && buf[0] != 0
        }
    }
    let (mut a, mut b) = ([0usize; 64], [0usize; 64]);
    user(unsafe { GetCurrentProcess() } as isize, &mut a)
        && user(process, &mut b)
        && unsafe { EqualSid(a[0] as *const _, b[0] as *const _) != 0 }
}
fn windows_dir() -> Option<String> {
    let mut path = [0u16; 512];
    let n = unsafe { GetWindowsDirectoryW(path.as_mut_ptr(), path.len() as u32) } as usize;
    (n > 0 && n < path.len()).then(|| String::from_utf16_lossy(&path[..n]).to_ascii_lowercase())
}
fn class(h: isize) -> String {
    let mut v = [0u16; 128];
    let n = unsafe { GetClassNameW(h, v.as_mut_ptr(), 128) };
    if !(1..127).contains(&n) {
        return String::new();
    }
    String::from_utf16_lossy(&v[..n as usize])
}
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Kind {
    Desktop,
    Taskbar,
    Start,
    Files,
    App,
}
fn kind(path: &str, root: &str, win: &str) -> Option<Kind> {
    let exe = path.rsplit('\\').next()?;
    if path == format!(r"{win}\explorer.exe") {
        return match root {
            "Progman" | "WorkerW" => Some(Kind::Desktop),
            "Shell_TrayWnd" => Some(Kind::Taskbar),
            "CabinetWClass" => Some(Kind::Files),
            _ => None,
        };
    }
    if exe == "startmenuexperiencehost.exe" {
        return (path==format!(r"{win}\systemapps\microsoft.windows.startmenuexperiencehost_cw5n1h2txyewy\startmenuexperiencehost.exe") &&
            matches!(root,"Windows.UI.Core.CoreWindow"|"StartMenuExperienceHost"|"XamlExplorerHostIslandWindow")).then_some(Kind::Start);
    }
    if root.is_empty()
        || matches!(
            root,
            "#32770" | "#32768" | "Progman" | "WorkerW" | "Shell_TrayWnd" | "CabinetWClass"
        )
        || matches!(
            exe,
            "shellexperiencehost.exe"
                | "searchhost.exe"
                | "textinputhost.exe"
                | "applicationframehost.exe"
                | "securityhealthhost.exe"
                | "runtimebroker.exe"
                | "dllhost.exe"
        )
        || !super::gpu::shell_app_allowed(exe)
    {
        return None;
    }
    Some(Kind::App)
}
fn process(pid: u32) -> Check<WindowProcess> {
    let h = unsafe { OpenProcess(0x1000, 0, pid) };
    if h == 0 {
        return Err(DENY.into());
    }
    let p = WindowProcess(h);
    if !same_user(h) {
        return Err(DENY.into());
    }
    Ok(p)
}
fn image(pid: u32) -> Check<String> {
    let p = process(pid)?;
    let mut buf = vec![0u16; 32768];
    let mut n = buf.len() as u32;
    if unsafe { QueryFullProcessImageNameW(p.0, 0, buf.as_mut_ptr(), &mut n) } == 0 {
        return Err(DENY.into());
    }
    Ok(String::from_utf16(&buf[..n as usize])
        .map_err(|_| DENY)?
        .to_ascii_lowercase())
}
fn app_id(pid: u32) -> Option<String> {
    let p = process(pid).ok()?;
    let mut buf = [0u16; 512];
    let mut n = 512;
    if unsafe { GetApplicationUserModelId(p.0, &mut n, buf.as_mut_ptr()) } != 0
        || !(2..=512).contains(&n)
    {
        return None;
    }
    Some(String::from_utf16_lossy(&buf[..n as usize - 1]).to_ascii_lowercase())
}
fn inside(r: Rect, [x, y]: [i32; 2]) -> bool {
    x >= r.left && x < r.right && y >= r.top && y < r.bottom
}
fn bounds(h: isize) -> Check<Rect> {
    let mut r = Rect::default();
    if unsafe { GetWindowRect(h, &mut r) } == 0 || r.right <= r.left || r.bottom <= r.top {
        return Err(DENY.into());
    }
    Ok(r)
}
#[derive(Clone, PartialEq, Eq)]
struct Surface {
    root: BoundWindow,
    kind: Kind,
}
impl Surface {
    fn open(reg: &mut selection::Registry, h: isize) -> Check<Self> {
        if h == 0 || unsafe { GetAncestor(h, 2) } != h {
            return Err(DENY.into());
        }
        let life = reg.shell_lifetime(h)?;
        let (pid, tid) = window_owner(h).map_err(|_| DENY)?;
        let path = image(pid)?;
        let exe = path.rsplit('\\').next().ok_or(DENY)?.to_owned();
        let kind = kind(&path, &class(h), &windows_dir().ok_or(DENY)?).ok_or(DENY)?;
        let window = if kind == Kind::App {
            if unsafe { GetWindow(h, 4) } != 0 {
                return Err(DENY.into());
            }
            inspect_selected(&exe, None, Some(h))?
        } else {
            let session = current_window_session().map_err(|_| DENY)?;
            let started_at = process_start(pid, &exe, session, &mut vec![0; 32768])?;
            let frame = bounds(h)?;
            let r = read_client_rect(h).ok_or(DENY)?;
            let mut a = Point {
                x: r.left,
                y: r.top,
            };
            let mut b = Point {
                x: r.right,
                y: r.bottom,
            };
            client_point_to_screen(h, &mut a, "window_client_top_left")?;
            client_point_to_screen(h, &mut b, "window_client_bottom_right")?;
            Window {
                hwnd: h,
                pid,
                tid,
                session,
                started_at,
                frame,
                client: Rect {
                    left: a.x,
                    top: a.y,
                    right: b.x,
                    bottom: b.y,
                },
            }
        };
        let result = Self {
            root: BoundWindow {
                window,
                exe,
                life: Some(life),
            },
            kind,
        };
        result.verify()?;
        Ok(result)
    }
    fn verify(&self) -> Check<()> {
        let w = &self.root.window;
        self.root.identity()?;
        if self.kind == Kind::App {
            self.root.verify_mode(true)?;
        } else if bounds(w.hwnd)? != w.frame || unsafe { IsIconic(w.hwnd) } != 0 {
            return Err(DENY.into());
        }
        Ok(())
    }
}
#[derive(Clone, PartialEq, Eq)]
enum Expect {
    Window(BoundWindow),
    Start,
    Files,
    Program(String),
}
impl Expect {
    fn accepts(&self, s: &Surface) -> bool {
        match self {
            Self::Window(w) => w == &s.root,
            Self::Start => s.kind == Kind::Start,
            Self::Files => s.kind == Kind::Files,
            Self::Program(id) => {
                s.kind == Kind::App
                    && (app_id(s.root.window.pid).as_ref() == Some(id)
                        || (id == "notepad"
                            && (app_id(s.root.window.pid).is_some_and(|a| {
                                a.starts_with("microsoft.windowsnotepad_8wekyb3d8bbwe!")
                            }) || windows_dir().is_some_and(|win| {
                                image(s.root.window.pid).is_ok_and(|path| {
                                    path == format!(r"{win}\system32\notepad.exe")
                                        || path == format!(r"{win}\notepad.exe")
                                })
                            }))))
            }
        }
    }
}
struct Flight {
    expectation: Expect,
    start: Instant,
    from: u64,
    serial: i32,
    owner: String,
}
type Gate = Arc<Mutex<Option<Flight>>>;
#[derive(Clone)]
pub(crate) struct Scene {
    clock: Arc<AtomicU64>,
    surface: Surface,
    foreground: isize,
    generation: u64,
    display: (isize, u32, u32),
    dpi: u32,
    gate: Gate,
    binding: String,
    at: Instant,
}
fn dpi() -> u32 {
    unsafe { GetDpiForWindow(GetShellWindow()) }
}
impl Scene {
    pub(crate) fn target(&self) -> &BoundWindow {
        &self.surface.root
    }
    pub(crate) fn application(&self) -> bool {
        self.surface.kind == Kind::App
    }
    pub(crate) fn size(&self) -> (i32, i32) {
        (self.display.1 as i32, self.display.2 as i32)
    }
    pub(crate) fn current(&self) -> Check<()> {
        self.generation_current()?;
        let _pixels = PhysicalPixels::enter()?;
        if self.at.elapsed() >= Duration::from_secs(5)
            || self.foreground != unsafe { GetForegroundWindow() }
            || self.dpi == 0
            || self.dpi != dpi()
            || !super::gpu::same_shell_display(self.display)
        {
            return Err(DENY.into());
        }
        self.surface.verify()?;
        self.generation_current()
    }
    pub(crate) fn generation_current(&self) -> Check<()> {
        if self.clock.load(Ordering::Acquire) != self.generation
            || self.foreground != unsafe { GetForegroundWindow() }
        {
            return Err(DENY.into());
        }
        Ok(())
    }
    pub(crate) fn cursor(&self) -> Option<[i32; 2]> {
        let _pixels = PhysicalPixels::enter().ok()?;
        let mut p = Point::default();
        let (w, h) = self.size();
        (unsafe { GetCursorPos(&mut p) } != 0 && (0..w).contains(&p.x) && (0..h).contains(&p.y))
            .then_some([p.x, p.y])
    }
}
#[derive(Default)]
pub(super) struct Desk {
    active: Arc<AtomicBool>,
    gate: Gate,
    confirmed: Option<Scene>,
    candidate: Option<Scene>,
    generation: Option<u64>,
    dpi: u32,
}
impl Drop for Desk {
    fn drop(&mut self) {
        self.active.store(false, Ordering::Release);
    }
}
impl Desk {
    pub(super) fn querying_previous(&self, binding: &str) -> bool {
        self.confirmed
            .as_ref()
            .is_some_and(|s| s.binding == binding)
            && self.active.load(Ordering::Acquire)
            && self.gate.lock().unwrap().is_some()
    }

    pub(super) fn ticket(&self) -> std::sync::Weak<AtomicBool> {
        Arc::downgrade(&self.active)
    }

    pub(super) fn start(
        &mut self,
        reg: &mut selection::Registry,
        fg: isize,
        generation: u64,
        display: (isize, u32, u32),
        at: Instant,
    ) -> Check<()> {
        let d = dpi();
        if d == 0 || (self.dpi != 0 && self.dpi != d) {
            return Err("SKY_LAYOUT_CHANGED".into());
        }
        self.dpi = d;
        let h = if fg == 0 {
            unsafe { GetShellWindow() }
        } else {
            fg
        };
        let surface = Surface::open(reg, h)
            .ok()
            .filter(|s| fg != 0 || s.kind == Kind::Desktop);
        self.candidate = surface.map(|surface| Scene {
            clock: selection::foreground_clock(),
            surface,
            foreground: fg,
            generation,
            display,
            dpi: d,
            gate: self.gate.clone(),
            binding: String::new(),
            at,
        });
        Ok(())
    }
    pub(super) fn confirm(&mut self, gen: u64, stable: bool) -> Check<String> {
        let mut guard = self.gate.lock().unwrap();
        if guard.as_ref().is_some_and(|f| {
            !self.active.load(Ordering::Acquire) || f.start.elapsed() >= Duration::from_secs(5)
        }) {
            return Err("SKY_FOREGROUND_CHANGED".into());
        }
        let Some(mut new) = self
            .candidate
            .take()
            .filter(|s| stable && s.generation == gen && s.current().is_ok())
        else {
            // An in-between frame can be displayed, never used as an input grant.
            if guard.is_some() {
                return Ok("desk3:change".into());
            }
            if self.confirmed.is_some() {
                return Err("SKY_FOREGROUND_CHANGED".into());
            }
            return Ok("monitor-only".into());
        };
        let same = self.confirmed.as_ref().is_some_and(|old| {
            old.generation == gen && old.surface == new.surface && old.foreground == new.foreground
        });
        if let Some(f) = guard.as_ref() {
            if same || f.from == gen {
                return Ok("desk3:wait".into());
            }
            if !f.expectation.accepts(&new.surface) {
                // The Start menu can close to the desktop before the app opens.
                if matches!(new.surface.kind, Kind::Desktop | Kind::Taskbar) {
                    return Ok("desk3:wait".into());
                }
                return Err("SKY_FOREGROUND_CHANGED".into());
            }
            if !self.active.load(Ordering::Acquire) {
                return Err(DENY.into());
            }
            *guard = None;
        } else if !same && self.generation.is_some() {
            return Err("SKY_FOREGROUND_CHANGED".into());
        }
        new.binding = if same {
            self.confirmed.as_ref().unwrap().binding.clone()
        } else {
            format!("desk3:{}", secret::base64_encode(&secret::random_bytes(24)))
        };
        self.generation = Some(gen);
        let binding = new.binding.clone();
        self.confirmed = Some(new);
        Ok(binding)
    }
    pub(super) fn source(&self, binding: &str) -> Check<Scene> {
        let s = self
            .confirmed
            .as_ref()
            .filter(|s| s.binding == binding && s.generation == selection::foreground_generation())
            .ok_or(DENY)?;
        if self.gate.lock().unwrap().is_some() {
            return Err(DENY.into());
        }
        s.current()?;
        Ok(s.clone())
    }
    pub(super) fn idle(&self) -> Check<()> {
        if let Some(s) = &self.confirmed {
            self.source(&s.binding)?;
        }
        Ok(())
    }
}

pub(crate) struct Gesture {
    scene: Scene,
    point: [i32; 2],
    target: Surface,
    child: isize,
    click: bool,
    count: u32,
    expected: Option<Expect>,
    owner: String,
    serial: i32,
}
fn hit([x, y]: [i32; 2]) -> (isize, isize) {
    let child = unsafe { WindowFromPoint(Point { x, y }) };
    (unsafe { GetAncestor(child, 2) }, child)
}
impl Gesture {
    pub(super) fn prepare(
        reg: &mut selection::Registry,
        scene: Scene,
        point: [i32; 2],
        click: bool,
        count: u32,
        owner: &str,
        serial: i32,
    ) -> Check<Self> {
        let _pixels = PhysicalPixels::enter()?;
        scene.current()?;
        let (h, child) = hit(point);
        let target = Surface::open(reg, h)?;
        let w = &target.root.window;
        if !inside(w.client, point)
            || window_owner(child).map_err(|_| DENY)?.0 != w.pid
            || count > 2
        {
            return Err("INPUT_POSITION".into());
        }
        let expected = if target.kind == Kind::App && h != scene.foreground && click {
            Some(Expect::Window(target.root.clone()))
        } else {
            None
        };
        Ok(Self {
            scene,
            point,
            target,
            child,
            click,
            count,
            expected,
            owner: owner.into(),
            serial,
        })
    }
    pub(crate) fn crossing(&self) -> bool {
        self.expected.is_some()
    }
    pub(crate) fn shell(&self) -> bool {
        self.target.kind != Kind::App
    }
    pub(crate) fn cursor_matches(&self, p: [i32; 2]) -> bool {
        self.scene.cursor() == Some(p)
    }
    pub(crate) fn point(&self) -> [i32; 2] {
        self.point
    }
    pub(crate) fn check(&self, at_point: bool) -> Check<()> {
        let _pixels = PhysicalPixels::enter()?;
        self.scene.current()?;
        self.target.verify()?;
        self.scene.generation_current()?;
        if !super::gpu::shell_cursor_visible() {
            return Err("INPUT_MODE".into());
        }
        if hit(self.point) != (self.target.root.window.hwnd, self.child)
            || (at_point && self.scene.cursor() != Some(self.point))
        {
            return Err("INPUT_CURSOR".into());
        }
        Ok(())
    }
    // Called on the input worker, never while holding the input mutex. UIA is
    // read-only: inspect the actual hit, never invoke a control or read document text.
    pub(crate) fn inspect(&mut self, again: bool) -> Check<()> {
        let _pixels = PhysicalPixels::enter()?;
        self.check(again)?;
        if self.click && self.shell() {
            let expected = metadata::destination(
                self.target.kind,
                self.target.root.window.pid,
                self.point,
                self.count,
            )
            .ok_or("INPUT_POLICY")?;
            if again && self.expected != expected {
                return Err(DENY.into());
            }
            self.expected = expected;
        }
        self.check(again)
    }
    pub(crate) fn arm(&self) -> Check<()> {
        if let Some(expectation) = &self.expected {
            let mut gate = self.scene.gate.lock().unwrap();
            if let Some(f) = gate.as_ref() {
                if f.owner != self.owner
                    || f.serial != self.serial
                    || f.from != self.scene.generation
                    || &f.expectation != expectation
                {
                    return Err(DENY.into());
                }
            } else {
                *gate = Some(Flight {
                    expectation: expectation.clone(),
                    start: Instant::now(),
                    from: self.scene.generation,
                    owner: self.owner.clone(),
                    serial: self.serial,
                });
            }
        }
        Ok(())
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_the_expected_surface_can_finish_a_handoff() {
        let w = BoundWindow::fixture();
        let mut s = Surface {
            root: w.clone(),
            kind: Kind::Start,
        };
        assert!(Expect::Start.accepts(&s) && !Expect::Files.accepts(&s));
        s.kind = Kind::Files;
        assert!(!Expect::Start.accepts(&s) && Expect::Files.accepts(&s));
        s.kind = Kind::App;
        assert!(Expect::Window(w.clone()).accepts(&s));
        s.root.window.started_at += 1;
        assert!(!Expect::Window(w).accepts(&s));
        let mut desk = Desk::default();
        *desk.gate.lock().unwrap() = Some(Flight {
            expectation: Expect::Start,
            start: Instant::now(),
            from: 3,
            serial: 1,
            owner: "a".into(),
        });
        assert!(desk.confirm(4, false).is_err());
        desk.active.store(true, Ordering::Release);
        assert_eq!(desk.confirm(4, false).unwrap(), "desk3:change");
        assert!(desk.source("desk3:change").is_err());
        desk.gate.lock().unwrap().as_mut().unwrap().start -= Duration::from_secs(6);
        assert!(desk.confirm(4, false).is_err());
    }
    #[test]
    fn shell_identity_and_bounds_are_not_process_name_grants() {
        let win = r"c:\windows";
        assert_eq!(
            kind(r"c:\windows\explorer.exe", "Shell_TrayWnd", win),
            Some(Kind::Taskbar)
        );
        assert_eq!(
            kind(r"c:\windows\explorer.exe", "WorkerW", win),
            Some(Kind::Desktop)
        );
        assert_eq!(
            kind(r"c:\windows\explorer.exe", "CabinetWClass", win),
            Some(Kind::Files)
        );
        assert_eq!(kind(r"d:\fake\explorer.exe", "Shell_TrayWnd", win), None);
        assert_eq!(kind(r"c:\windows\explorer.exe", "#32770", win), None);
        assert_eq!(
            kind(r"c:\windows\system32\consent.exe", "Dialog", win),
            None
        );
        let r = Rect {
            left: 10,
            top: 20,
            right: 80,
            bottom: 100,
        };
        assert!(inside(r, [10, 20]) && !inside(r, [80, 20]) && !inside(r, [9, 23]));
    }
}
