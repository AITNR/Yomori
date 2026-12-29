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
    fn GetDoubleClickTime() -> u32;
    fn GetAsyncKeyState(vk: i32) -> i16;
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
    Search,
    Start,
    Files,
    App,
}
#[cfg(test)]
fn kind(path: &str, root: &str, win: &str) -> Option<Kind> { classify_surface(path,root,win,false) }
fn classify_surface(path: &str, root: &str, win: &str, local: bool) -> Option<Kind> {
    let exe = path.rsplit('\\').next()?;
    if path == format!(r"{win}\explorer.exe") {
        return match root {
            "Progman" | "WorkerW" => Some(Kind::Desktop),
            "Shell_TrayWnd" => Some(Kind::Taskbar),
            "CabinetWClass" => Some(Kind::Files),
            _ => None,
        };
    }
    if exe == "searchhost.exe" {
        return (path
            == format!(
                r"{win}\systemapps\microsoftwindows.client.cbs_cw5n1h2txyewy\searchhost.exe"
            )
            && matches!(
                root,
                "Windows.UI.Core.CoreWindow" | "SearchHost" | "XamlExplorerHostIslandWindow"
            ))
        .then_some(Kind::Search);
    }
    if exe == "startmenuexperiencehost.exe" {
        return (path==format!(r"{win}\systemapps\microsoft.windows.startmenuexperiencehost_cw5n1h2txyewy\startmenuexperiencehost.exe") &&
            matches!(root,"Windows.UI.Core.CoreWindow"|"StartMenuExperienceHost"|"XamlExplorerHostIslandWindow")).then_some(Kind::Start);
    }
    if root.is_empty() || (!local && matches!(root,"#32770" | "#32768"))
        || matches!(
            root,
            "Progman" | "WorkerW" | "Shell_TrayWnd" | "CabinetWClass"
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
pub(super) fn accessible_focus(root:isize, focus:isize, pid:u32, receiver:u32, text:bool) -> bool {
    metadata::accessible_focus(root,focus,pid,receiver,text).is_some()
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
// Verify every owner on the same account. Invalid or cyclic chains fail closed.
pub(super) fn ordinary_chain(mut hwnd: isize) -> bool {
    let mut seen = std::collections::HashSet::new();
    while hwnd != 0 {
        if !seen.insert(hwnd) {return false;}
        let Ok((pid,_))=window_owner(hwnd) else {return false;};
        let Ok(path)=image(pid) else {return false;};
        if !super::gpu::shell_app_allowed(path.rsplit('\\').next().unwrap_or("")) {return false;}
        hwnd=unsafe{GetWindow(hwnd,4)};
    }
    true
}
pub(super) fn receiver(root: isize, child: isize) -> bool {
    child != 0 && unsafe{GetAncestor(child,2)} == root && ordinary_chain(child)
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
    local: bool,
    root: BoundWindow,
    kind: Kind,
}
impl Surface {
    fn open(reg: &mut selection::Registry, h: isize, local: bool) -> Check<Self> {
        if h == 0 || unsafe { GetAncestor(h, 2) } != h {
            return Err(DENY.into());
        }
        let life = reg.shell_lifetime(h)?;
        let (pid, tid) = window_owner(h).map_err(|_| DENY)?;
        let path = image(pid)?;
        let exe = path.rsplit('\\').next().ok_or(DENY)?.to_owned();
        let kind = classify_surface(&path, &class(h), &windows_dir().ok_or(DENY)?, local).ok_or(DENY)?;
        let window = if kind == Kind::App {
            if (!local && unsafe { GetWindow(h, 4) } != 0) || (local && !ordinary_chain(h)) {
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
            local,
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
        let shell = self.local && self.kind != Kind::App;
        if shell && (classify_surface(&image(w.pid)?, &class(w.hwnd), &windows_dir().ok_or(DENY)?, true) != Some(self.kind)
            || current_window_session().map_err(|_| DENY)? != w.session) { return Err(DENY.into()); }
        self.root.identity_for(shell)?;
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
    DesktopItem(String, Box<Expect>),
    Search,
    Dismiss,
    Start,
    Files,
    Program(String),
}
impl Expect {
    fn accepts(&self, s: &Surface) -> bool {
        match self {
            Self::Window(w) => w == &s.root,
            Self::DesktopItem(..) => false, // identity only; never a legacy handoff
            Self::Start => s.kind == Kind::Start,
            Self::Search => s.kind == Kind::Search,
            Self::Dismiss => matches!(s.kind, Kind::Desktop | Kind::Taskbar | Kind::Start),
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
    released: Option<Instant>,
    expectation: Expect,
    start: Instant,
    from: u64,
    serial: i32,
    owner: String,
}
type Gate = Arc<Mutex<Option<Flight>>>;
// Keep only transient geometry and owner identities, never titles or pixels.
#[derive(Clone, PartialEq, Eq)]
struct Layer { owner: CandidateWindow, rect: Rect }
fn layers() -> Option<Vec<Layer>> {
    let mut result = Vec::new();
    for owner in enumerate_visible(false)? {
        let mut rect = Rect::default();
        if unsafe { GetWindowRect(owner.0, &mut rect) } == 0 { return None; }
        // Keep unrelated opaque/cloaked roots in the comparison. Only the real
        // receiver needs a successful DWM visibility check in Surface::verify.
        if rect.left < rect.right && rect.top < rect.bottom {
            result.push(Layer { owner, rect });
        }
    }
    Some(result)
}
fn same_hit_stack(before: &[Layer], after: &[Layer], point: [i32; 2], hwnd: isize) -> bool {
    before.iter().any(|w| w.owner.0 == hwnd && inside(w.rect, point)) &&
        before.iter().filter(|w| inside(w.rect, point)).eq(after.iter().filter(|w| inside(w.rect, point)))
}
fn activated_desktop(kind: Kind, old: isize, target: isize, now: isize, generation: u64, current: u64) -> bool {
    kind == Kind::Desktop && old != target && target != 0 && now == target && generation.checked_add(1) == Some(current)
}
#[derive(Clone)]
pub(crate) struct Scene {
    layers: Option<Vec<Layer>>,
    follow: bool,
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
    pub(crate) fn follow(&self) -> bool { self.follow }
    pub(crate) fn target(&self) -> &BoundWindow {
        &self.surface.root
    }
    pub(crate) fn searching(&self) -> bool {
        self.surface.kind == Kind::Search
    }
    pub(crate) fn navigation(
        &self,
        cmd: &serde_json::Value,
        owner: &str,
        serial: i32,
    ) -> Check<Navigation> {
        self.current()?;
        let action = if self.follow { live_action(self.surface.kind, cmd) }
            else { nav_action(self.surface.kind, cmd) }.ok_or("INPUT_POLICY")?;
        let expected = match action {
            Nav::Start => Some(Expect::Start),
            Nav::Search => Some(Expect::Search),
            Nav::Escape => Some(Expect::Dismiss),
            _ => None,
        };
        Ok(Navigation {
            scene: self.clone(),
            action,
            expected,
            owner: owner.into(),
            serial,
            focus: None,
        })
    }
    fn arm(&self, owner: &str, serial: i32, expectation: &Expect) -> Check<()> {
        if self.follow { return Ok(()); }
        let mut gate = self.gate.lock().unwrap();
        if let Some(f) = gate.as_ref() {
            if f.owner != owner
                || f.serial != serial
                || f.from != self.generation
                || &f.expectation != expectation
            {
                return Err(DENY.into());
            }
        } else {
            *gate = Some(Flight {
                released: None,
                expectation: expectation.clone(),
                start: Instant::now(),
                from: self.generation,
                owner: owner.into(),
                serial,
            });
        }
        Ok(())
    }
    pub(crate) fn system_tap(&self, cmd: &serde_json::Value) -> bool {
        self.follow && matches!(live_action(self.surface.kind, cmd), Some(Nav::Start | Nav::Search))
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
        if !self.follow && self.at.elapsed() >= Duration::from_secs(5)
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
    pub(super) follow: bool,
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
    pub(super) fn new(follow: bool) -> Self { let mut desk = Self::default(); desk.follow = follow; desk }
    pub(super) fn changed_since_confirm(&self, binding: &str) -> bool {
        self.follow && self.confirmed.as_ref().is_some_and(|s| s.binding == binding && s.current().is_err())
    }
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
        let surface = Surface::open(reg, h, self.follow)
            .ok()
            .filter(|s| fg != 0 || s.kind == Kind::Desktop);
        self.candidate = surface.map(|surface| Scene {
            layers: if self.follow { layers() } else { None },
            follow: self.follow,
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
        // The local owner authorized this display, not a predicted destination.
        // A transition frame is still video, but it retires the old input grant.
        if self.follow { *guard = None; }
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
            if self.follow {
                self.confirmed = None;
                self.generation = None;
                return Ok("monitor-only".into());
            }
            if self.confirmed.is_some() {
                return Err("SKY_FOREGROUND_CHANGED".into());
            }
            return Ok("monitor-only".into());
        };
        let mut same = self.confirmed.as_ref().is_some_and(|old| {
            old.generation == gen && old.surface == new.surface && old.foreground == new.foreground && old.layers == new.layers
        });
        if let Some(f) = guard.as_ref() {
            // Escape can dismiss an inner panel without changing the top-level
            // HWND. Require the release and a new scene token even in that case.
            let dismiss =
                same && f.expectation == Expect::Dismiss && f.released.is_some_and(|t| new.at > t);
            if !dismiss && (same || f.from == gen) {
                return Ok("desk3:wait".into());
            }
            if dismiss {
                same = false;
            }
            if !dismiss && !f.expectation.accepts(&new.surface) {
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
        } else if !self.follow && !same && self.generation.is_some() {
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
        if s.at.elapsed() >= Duration::from_secs(5) { return Err("INPUT_STALE_FRAME".into()); }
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
    first_down: Option<Instant>,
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
        if scene.follow && click && !same_hit_stack(scene.layers.as_deref().ok_or(DENY)?, &layers().ok_or(DENY)?, point, h) {
            return Err("INPUT_POSITION".into());
        }
        let target = Surface::open(reg, h, scene.follow)?;
        let w = &target.root.window;
        if if scene.follow && target.kind == Kind::App {
            !inside(w.frame,point) || !receiver(h,child)
        } else {
            !inside(w.client, point) || window_owner(child).map_err(|_| DENY)?.0 != w.pid || !scene.follow && count > 2
        }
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
            first_down: None,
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
    // Only the second half of this same desktop double-click can follow the
    // focus activation. The input owner, display, point and item stay pinned.
    pub(crate) fn desktop_activation(&mut self) -> Check<()> {
        if self.first_down.is_none() || !matches!(self.expected, Some(Expect::DesktopItem(..))) { return Ok(()); }
        let foreground = unsafe { GetForegroundWindow() };
        let current = self.scene.clock.load(Ordering::Acquire);
        if activated_desktop(self.target.kind, self.scene.foreground, self.target.root.window.hwnd,
            foreground, self.scene.generation, current) {
            self.target.verify()?;
            if hit(self.point) != (foreground, self.child) || self.scene.cursor() != Some(self.point) { return Err(DENY.into()); }
            self.scene.foreground = foreground;
            self.scene.generation = current;
            self.scene.surface = self.target.clone();
        }
        self.scene.current()
    }
    pub(crate) fn check(&self, at_point: bool) -> Check<()> {
        let _pixels = PhysicalPixels::enter()?;
        self.scene.current()?;
        self.target.verify()?;
        self.scene.generation_current()?;
        if !super::gpu::shell_cursor_visible() {
            return Err("INPUT_MODE".into());
        }
        if self.scene.follow && self.target.kind == Kind::App && !receiver(self.target.root.window.hwnd,self.child) {return Err(DENY.into());}
        if hit(self.point) != (self.target.root.window.hwnd, self.child)
            || (at_point && self.scene.cursor() != Some(self.point))
        {
            return Err("INPUT_CURSOR".into());
        }
        Ok(())
    }
    // Called on the input worker, never while holding the input mutex. UIA is
    // read-only: inspect the actual hit, never invoke a control or read document text.
    pub(crate) fn inspect(&mut self, again: bool, navigation: bool) -> Check<()> {
        let _pixels = PhysicalPixels::enter()?;
        self.check(again)?;
        if self.click && self.shell() {
            let expected = metadata::destination(
                self.target.kind,
                self.target.root.window.pid,
                self.target.root.window.hwnd,
                self.point,
                self.count, self.scene.follow,
            )
            .ok_or_else(|| { crate::session::report_shell(5, 1); "INPUT_POLICY" })?;
            if !navigation && (expected == Some(Expect::Search) || self.target.kind == Kind::Search)
            {
                return Err("INPUT_POLICY".into());
            }
            if again && self.expected != expected {
                return Err(DENY.into());
            }
            self.expected = expected;
        }
        self.check(again)
    }
    pub(crate) fn arm(&mut self) -> Check<()> {
        if self.scene.follow && self.target.kind == Kind::Desktop && self.count == 2 {
            // check() has just required the identical physical cursor point, a
            // stricter bound than the system double-click rectangle.
            let limit = Duration::from_millis(unsafe { GetDoubleClickTime() } as u64);
            if self.first_down.is_some_and(|t| t.elapsed() >= limit) { return Err("INPUT_BUDGET".into()); }
            self.first_down = Some(Instant::now());
        }
        if let Some(e) = &self.expected {
            self.scene.arm(&self.owner, self.serial, e)?;
        }
        Ok(())
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Nav {
    Start,
    Search,
    Letter,
    Escape,
    Arrow,
    Tab,
    Erase,
    Result,
    Query,
}
fn live_action(kind: Kind, cmd: &serde_json::Value) -> Option<Nav> {
    let search = matches!(kind, Kind::Start | Kind::Search);
    let list = matches!(kind, Kind::Desktop | Kind::Files);
    if cmd["type"] == "text" {
        let text = cmd["text"].as_str()?;
        return (search && metadata::search_name(text) || list && text.chars().all(char::is_alphanumeric)
            && !text.is_empty()).then_some(Nav::Query);
    }
    if cmd["type"] != "key" || cmd["ms"].as_u64()? == 0 { return None; }
    let keys = cmd["keys"].as_array()?.as_slice();
    if let [modifier, key] = keys {
        return match (modifier.as_str()?, key.as_str()?) {
            ("win", "s") => Some(Nav::Search),
            ("shift", "tab") if kind != Kind::App => Some(Nav::Tab),
            ("ctrl", "a" | "left" | "right" | "backspace" | "delete" | "z" | "y") if search => Some(Nav::Erase),
            ("shift", "left" | "right" | "home" | "end") if search => Some(Nav::Erase),
            _ => None,
        };
    }
    let [key] = keys else { return None; };
    let key = key.as_str()?;
    if key == "win" { return Some(Nav::Start); }
    if kind == Kind::App { return None; }
    Some(match key {
        "escape" => Nav::Escape,
        "left" | "right" | "up" | "down" | "home" | "end" | "pageup" | "pagedown" => Nav::Arrow,
        "tab" => Nav::Tab,
        "backspace" | "delete" if search => Nav::Erase,
        "enter" => Nav::Result,
        "space" if search => Nav::Letter,
        k if (list || search) && k.len() == 1 && k.as_bytes()[0].is_ascii_alphanumeric() => Nav::Letter,
        _ => return None,
    })
}
fn nav_action(kind: Kind, cmd: &serde_json::Value) -> Option<Nav> {
    if cmd["type"] == "text" && kind == Kind::Search && metadata::local_query(cmd["text"].as_str()?)
    {
        return Some(Nav::Query);
    }
    if cmd["type"] != "key" || !matches!(cmd["ms"].as_u64(), Some(1..=250)) {
        return None;
    }
    let [k] = cmd["keys"].as_array()?.as_slice() else {
        return None;
    };
    Some(match (kind, k.as_str()?) {
        (Kind::Desktop | Kind::Taskbar, "win") => Nav::Start,
        (Kind::Start | Kind::Search, "escape") => Nav::Escape,
        (Kind::Start | Kind::Search, "left" | "right" | "up" | "down") => Nav::Arrow,
        (Kind::Start | Kind::Search, "tab") => Nav::Tab,
        (Kind::Search, "backspace") => Nav::Erase,
        (Kind::Start | Kind::Search, "enter") => Nav::Result,
        _ => return None,
    })
}
// The paired key action always stays in the unified input job. UIA only
// establishes a purpose and a focus identity, outside the input mutex.
pub(crate) struct Navigation {
    scene: Scene,
    action: Nav,
    expected: Option<Expect>,
    owner: String,
    serial: i32,
    focus: Option<(String, String)>,
}
impl Navigation {
    pub(crate) fn released(&self) {
        if self.action != Nav::Escape {
            return;
        }
        let mut gate = self.scene.gate.lock().unwrap();
        if let Some(f) = gate.as_mut().filter(|f| {
            f.serial == self.serial && f.owner == self.owner && f.from == self.scene.generation
        }) {
            f.released = Some(Instant::now());
        }
    }

    pub(crate) fn opens_start(&self) -> bool {
        matches!(self.action, Nav::Start | Nav::Search)
    }
    pub(crate) fn opens_search(&self) -> bool {
        self.action == Nav::Search
    }
    pub(crate) fn query(&self) -> bool {
        self.action == Nav::Query
    }
    pub(crate) fn crossing(&self) -> bool {
        self.expected.is_some()
    }
    pub(crate) fn inspect(&mut self) -> Check<()> {
        self.scene.current()?;
        if self.opens_start() && self.scene.application() {
            self.scene.target().accessible_focus(false).ok_or("INPUT_FOCUS")?;
        }
        if !self.opens_start() {
            let (focus, expected) = metadata::focus(
                self.scene.surface.kind,
                self.scene.target().window.pid,
                self.scene.target().window.hwnd,
                self.action, self.scene.follow,
            )
            .ok_or("INPUT_FOCUS")?;
            if self.focus.as_ref().is_some_and(|old| old != &focus) {
                return Err("INPUT_FOCUS".into());
            }
            self.focus = Some(focus);
            if self.action == Nav::Result {
                self.expected = Some(expected.ok_or("INPUT_FOCUS")?);
            }
        }
        self.scene.generation_current()
    }
    pub(crate) fn verify(&self, modifiers: (bool, bool, bool)) -> Check<()> {
        self.scene.current()?;
        let empty_desktop = self.scene.follow && self.opens_start() && self.scene.foreground==0 &&
            self.scene.surface.kind==Kind::Desktop && self.scene.target().window.hwnd==unsafe{GetShellWindow()};
        if !empty_desktop && !self.scene.target().sky_focus_safe()
            || !WindowFrames::modifiers_current(modifiers)
            || (self.opens_start() && (1..=254).any(|vk| unsafe { GetAsyncKeyState(vk) < 0 }))
        {
            return Err("INPUT_MODIFIERS".into());
        }
        if let Some(e) = &self.expected {
            self.scene.arm(&self.owner, self.serial, e)?;
        }
        Ok(())
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn click_stack_and_first_activation_do_not_retarget() {
        let layer = |h, x| Layer { owner: (h, 1, 2), rect: Rect { left:x, top:0, right:x+20, bottom:20 } };
        let before = [layer(3, 0), layer(4, 0)];
        assert!(same_hit_stack(&before, &before, [3, 3], 3));
        assert!(!same_hit_stack(&before, &[layer(3, 30), layer(4, 0)], [3, 3], 4));
        assert!(!same_hit_stack(&before, &[layer(4, 0), layer(3, 0)], [3, 3], 4));
        assert!(activated_desktop(Kind::Desktop, 2, 3, 3, 4, 5));
        assert!(!activated_desktop(Kind::Desktop, 2, 3, 4, 4, 5));
        assert!(!activated_desktop(Kind::Desktop, 2, 3, 3, 4, 7));
        assert!(!activated_desktop(Kind::App, 2, 3, 3, 4, 5));
    }
    #[test]
    fn local_navigation_stays_in_its_own_shell() {
        use serde_json::json;
        let key = |keys: Vec<&str>| json!({"type":"key","keys":keys,"ms":300});
        for kind in [Kind::Desktop, Kind::Taskbar, Kind::Start, Kind::Search, Kind::Files, Kind::App] {
            assert_eq!(live_action(kind, &key(vec!["win", "s"])), Some(Nav::Search));
            assert_eq!(live_action(kind, &key(vec!["win"])), Some(Nav::Start));
            assert!(live_action(kind, &key(vec!["win", "r"])).is_none());
            assert!(live_action(kind, &key(vec!["ctrl", "shift", "enter"])).is_none());
            assert!(nav_action(kind, &key(vec!["win", "s"])).is_none());
        }
        for k in ["left", "home", "tab", "a", "enter"] {
            assert!(live_action(Kind::Desktop, &key(vec![k])).is_some());
        }
        assert_eq!(live_action(Kind::Search, &key(vec!["ctrl", "a"])), Some(Nav::Erase));
        let query = json!({"type":"text","text":"文档（副本） 1.2"});
        assert_eq!(live_action(Kind::Start, &query), Some(Nav::Query));
        assert_eq!(live_action(Kind::Search, &query), Some(Nav::Query));
        assert!(live_action(Kind::Desktop, &query).is_none());
        assert!(live_action(Kind::Start, &json!({"type":"text","text":"cmd /c"})).is_none());
    }
    #[test]
    fn shell_navigation_never_grants_chords_or_unverified_search() {
        use serde_json::json;
        let key = |keys: Vec<&str>| json!({"type":"key","keys":keys,"ms":50});
        assert_eq!(
            nav_action(Kind::Desktop, &key(vec!["win"])),
            Some(Nav::Start)
        );
        for cmd in [
            key(vec!["win", "r"]),
            key(vec!["ctrl", "escape"]),
            key(vec!["enter"]),
            json!({"type":"hold","keys":["win"]}),
            json!({"type":"text","text":"notepad"}),
        ] {
            assert!(nav_action(Kind::Desktop, &cmd).is_none());
        }
        assert_eq!(
            nav_action(Kind::Search, &json!({"type":"text","text":"记事本"})),
            Some(Nav::Query)
        );
        assert_eq!(
            nav_action(Kind::Start, &key(vec!["down"])),
            Some(Nav::Arrow)
        );
        assert!(nav_action(Kind::Files, &key(vec!["win"])).is_none());
        for text in [
            "notepad.exe",
            "notepad /a",
            "https://example.invalid",
            "cmd",
            "a\nb",
        ] {
            assert!(nav_action(Kind::Search, &json!({"type":"text","text":text})).is_none());
        }
    }
    #[test]
    fn only_the_expected_surface_can_finish_a_handoff() {
        let w = BoundWindow::fixture();
        let mut s = Surface {
            local: false,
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
            released: None,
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
