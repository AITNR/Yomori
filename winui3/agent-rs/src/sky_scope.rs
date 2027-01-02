//! A dedicated GPU source for a single supervised foreground lifetime. A desktop
//! source changes the image coordinates, never the application allowed to receive input.
use super::*;

#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) struct Scope {
    pub(super) monitor: Option<(isize, u32, u32)>,
    dpi: u32,
    local: bool,
}

#[repr(C)]
#[derive(Default)]
struct CursorInfo {
    size: u32,
    flags: u32,
    cursor: isize,
    position: Point,
}

#[link(name = "user32")]
unsafe extern "system" {
    fn GetDpiForWindow(hwnd: isize) -> u32;
    fn GetCursorInfo(info: *mut CursorInfo) -> i32;
    fn GetClipCursor(rect: *mut Rect) -> i32;
    fn GetSystemMetrics(index: i32) -> i32;
    fn GetAsyncKeyState(key: i32) -> i16;
    fn GetWindow(hwnd: isize, cmd: u32) -> isize;
}

pub(super) fn allowed(exe: &str) -> bool {
    !matches!(
        exe.to_ascii_lowercase().as_str(),
        "windowinputprobe.exe"
            | "yomori.exe"
            | "yomori.agent.exe"
            | "consent.exe"
            | "credentialuibroker.exe"
            | "logonui.exe"
            | "lockapp.exe"
            | "winlogon.exe"
            | "explorer.exe"
            | "taskmgr.exe"
            | "regedit.exe"
            | "systemsettings.exe"
            | "cmd.exe"
            | "powershell.exe"
            | "pwsh.exe"
            | "windowsterminal.exe"
            | "conhost.exe"
            | "mstsc.exe"
            | "runas.exe"
            | "keepass.exe"
            | "keepassxc.exe"
            | "1password.exe"
            | "bitwarden.exe"
    )
}

impl Scope {
    #[cfg(test)]
    pub(super) fn window_fixture() -> Self {
        Self { monitor: None, dpi: 96, local: false }
    }
    pub(super) fn open(target: &BoundWindow, desktop: bool) -> Result<Self, String> {
        Self::checked(target, desktop, false)
    }
    pub(super) fn checked(target: &BoundWindow, desktop: bool, local: bool) -> Result<Self,String> {
        let _pixels = PhysicalPixels::enter()?;
        target.verify()?;
        let hwnd = target.window.hwnd;
        let dpi = unsafe { GetDpiForWindow(hwnd) };
        if dpi == 0
            || !allowed(&target.exe)
            || target.life.is_none()
            || (!local && unsafe { GetWindow(hwnd, 4) } != 0)
            || local && !shell_surface::ordinary_chain(hwnd)
            || !crate::gpu_direct_capture::interactive_desktop(|_, _| {})
            || !target.sky_focus_safe()
        {
            return Err("SKY_FOREGROUND_UNSAFE".into());
        }
        let r = target.window.client;
        let (w, h) = (r.right - r.left, r.bottom - r.top);
        if !local { for (x, y) in [
            (0, 0),
            (w - 1, 0),
            (0, h - 1),
            (w - 1, h - 1),
            (w / 2, h / 2),
        ] {
            target.click_position(x, y)?;
        } }
        let monitor = if desktop {
            let (handle, width, height) = wgc_capture::query_primary_monitor_info()
                .monitor
                .ok_or("SKY_MONITOR")?;
            let metric = |i| unsafe { GetSystemMetrics(i) };
            if metric(80) != 1
                || metric(76) != 0
                || metric(77) != 0
                || metric(78) != width as i32
                || metric(79) != height as i32
                || r.left < 0
                || r.top < 0
                || r.right > metric(78)
                || r.bottom > metric(79)
            {
                return Err("SKY_MONITOR".into());
            }
            Some((handle, width, height))
        } else {
            None
        };
        Ok(Self { monitor, dpi, local })
    }

    // A pinned WGC source stays on the original HWND even while it is not the input target.
    pub(super) fn verify_capture(self, target: &BoundWindow) -> Result<(), String> {
        if !self.local || self.monitor.is_some() { return self.verify(target); }
        let _pixels = PhysicalPixels::enter()?;
        target.verify_mode(true)?;
        let hwnd = target.window.hwnd;
        if unsafe { GetDpiForWindow(hwnd) } != self.dpi || !shell_surface::ordinary_chain(hwnd)
            || !crate::gpu_direct_capture::interactive_desktop(|_, _| {}) {
            return Err("SKY_LAYOUT_CHANGED".into());
        }
        Ok(())
    }

    pub(super) fn verify(self, target: &BoundWindow) -> Result<(), String> {
        if Self::checked(target, self.monitor.is_some(), self.local)? != self {
            return Err("SKY_LAYOUT_CHANGED".into());
        }
        Ok(())
    }
}

pub(super) fn shell_cursor_visible()->bool {
    let mut info=CursorInfo{size:std::mem::size_of::<CursorInfo>() as u32,..Default::default()};
    unsafe{GetCursorInfo(&mut info)!=0 && info.flags==1}
}
fn classify(visible: bool, confined: bool, centered: bool, captured: bool) -> &'static str {
    match (visible, confined, centered, captured) {
        (true, _, _, false) => "absolute",
        (false, true, true, _) | (false, _, true, true) => "relative",
        _ => "unknown",
    }
}

fn modifiers_safe(own_shift: bool, down: impl Fn(i32) -> bool) -> bool {
    // VK_SHIFT and VK_LSHIFT must agree with the tracked left Shift in this lease.
    // The right Shift and all control/system modifiers are never part of an action.
    down(0x10) == own_shift
        && down(0xa0) == own_shift
        && ![0xa1, 0x11, 0x12, 0x5b, 0x5c].iter().any(|&key| down(key))
}

fn owned_modifiers(shift: bool, ctrl: bool, alt: bool, down: impl Fn(i32) -> bool) -> bool {
    modifiers_safe(shift, |key| !matches!(key, 0x11 | 0x12) && down(key))
        && down(0x11) == ctrl
        && down(0xa2) == ctrl
        && !down(0xa3)
        && down(0x12) == alt
        && down(0xa4) == alt
        && !down(0xa5)
}
#[test]
fn modifiers_must_match_the_current_owner() {
    for (ctrl, alt) in [(true, false), (false, true), (false, false), (true, true)] {
        let down = |k| match k {
            0x11 | 0xa2 => ctrl,
            0x12 | 0xa4 => alt,
            _ => false,
        };
        assert!(owned_modifiers(false, ctrl, alt, down));
        assert!(!owned_modifiers(false, !ctrl, alt, down));
        assert!(!owned_modifiers(false, ctrl, alt, |k| down(k) || k == 0xa3));
        assert!(!owned_modifiers(false, ctrl, alt, |k| down(k) || k == 0xa5));
    }
}

#[test]
fn external_shift_never_modifies_a_supervised_action() {
    let left = |key| matches!(key, 0x10 | 0xa0);
    assert!(modifiers_safe(false, |_| false));
    assert!(!modifiers_safe(false, left));
    assert!(modifiers_safe(true, left));
    assert!(!modifiers_safe(true, |_| false));
    assert!(!modifiers_safe(true, |k| left(k) || k == 0xa1));
    assert!(!modifiers_safe(false, |k| k == 0xa1));
}

impl WindowFrames {
    // Pre-signal checks retain the WGC source, never mint a new input credential.
    pub(crate) fn sky_idle(
        &mut self,
        c: &desktop::CallParams,
        exe: &str,
        epoch: u64,
    ) -> Result<String, String> {
        if epoch != self.epoch || self.input_fence.is_some() {
            return Err("SKY_STALE".into());
        }
        let _dpi = PhysicalPixels::enter()?;
        let recheck = c.button == "sky-frame-v1";
        if exe == "Yomori.SessionDesktop" {
            let hwnd = unsafe { GetForegroundWindow() };
            let independent=self.monitor_stream.as_ref().is_some_and(|m|m.token==c.key && m.desk.is_some());
            let target = if recheck && !independent {
                self.selection.current_foreground()?
            } else {
                None
            };
            let m = self
                .monitor_stream
                .as_mut()
                .filter(|m| m.token == c.key)
                .ok_or("SKY_SOURCE")?;
            if let Some(desk)=m.desk.as_ref(){
                m.verify()?;
                if recheck && !desk.follow {
                    m.verify_idle(&None,hwnd)?;
                    desk.idle()?;
                }
            } else if recheck {
                m.verify_idle(&target, hwnd)?;
            } else {
                m.verify()?;
            }
            m.last = Instant::now();
            return Ok("idle".into());
        }
        let g = self
            .sources
            .iter_mut()
            .find(|g| {
                !g.observe
                    && g.token == c.key
                    && g.target.exe.eq_ignore_ascii_case(exe)
                    && g.last_use.elapsed() < Duration::from_secs(35)
            })
            .ok_or("SKY_SOURCE")?;
        g.scope.ok_or("SKY_SCOPE")?.verify_capture(&g.target)?;
        if recheck {
            if g.pending.is_some() || g.source.as_ref().map(WindowSource::luid) != g.pinned {
                return Err("SKY_SOURCE".into());
            }
            g.last_use = Instant::now();
            return Ok("idle".into());
        }
        g.source = None;
        g.pending = None;
        g.last_use = Instant::now();
        if self.input_gpu.as_ref() == Some(&g.token) {
            self.latest_input = None;
            self.sky_confirmation = None;
            self.input_gpu = None;
            self.last = None;
        }
        Ok("idle".into())
    }

    pub(crate) fn supervised_source(&self) -> bool {
        self.monitor_stream
            .as_ref()
            .is_some_and(|m| self.input_gpu.as_ref() == Some(&m.token))
            || self
                .sources
                .iter()
                .any(|g| g.scope.is_some() && self.input_gpu.as_ref() == Some(&g.token))
    }

    // Return only geometry in the same coordinate system as the confirmed GPU source.
    // A cursor outside the foreground client is never a default click target.
    pub(crate) fn pinned_pointer(&self, source: &str, target: &BoundWindow, drag: bool,
        modifiers: (bool, bool, bool)) -> Result<String, String> {
        let g = self.sources.iter().find(|g| g.token == source && g.live.follow && !g.observe
            && g.pending.is_none() && g.target == *target).ok_or("SKY_SOURCE")?;
        let scope = g.scope.ok_or("SKY_SCOPE")?;
        scope.verify_capture(target)?;
        let pointer = self.sky_pointer(target, drag, modifiers);
        if !g.live.same_generation() || !target.sky_focus_safe() || target.verify().is_err() {
            return Ok("window-only".into());
        }
        pointer
    }

    pub(crate) fn sky_pointer(
        &self,
        target: &BoundWindow,
        dragging: bool,
        modifiers: (bool, bool, bool),
    ) -> Result<String, String> {
        let (mode, x, y) = self.scene_with_modifiers(target, dragging, modifiers, true)?;
        let r = target.window.client;
        let cursor = target.pointer_position().and_then(|[a, b]| {
            if mode == "absolute" && target.click_position(a, b).ok()? == Some([a, b]) {
                Some([a.checked_add(x)?, b.checked_add(y)?])
            } else {
                None
            }
        });
        Ok(serde_json::json!({"mode":mode,"cursor":cursor,"client":[x,y,x+r.right-r.left,y+r.bottom-r.top]}).to_string())
    }

    pub(crate) fn sky_scene(
        &self,
        target: &BoundWindow,
        dragging: bool,
        own_shift: bool,
    ) -> Result<(&'static str, i32, i32), String> {
        self.scene_with_modifiers(target, dragging, (own_shift, false, false), false)
    }

    fn scene_with_modifiers(
        &self, target: &BoundWindow, dragging: bool, modifiers: (bool, bool, bool), observe: bool,
    ) -> Result<(&'static str, i32, i32), String> {
        let _pixels = PhysicalPixels::enter()?;
        let scope = if let Some(m) = self
            .monitor_stream
            .as_ref()
            .filter(|m| self.input_gpu.as_ref() == Some(&m.token))
        {
            m.verify()?;
            Scope::open(target, true)?
        } else {
            let source = self
                .sources
                .iter()
                .find(|g| {
                    self.input_gpu.as_ref() == Some(&g.token) && &g.target == target && !g.observe
                })
                .ok_or("SKY_SOURCE")?;
            let scope = source.scope.ok_or("SKY_SCOPE")?;
            scope.verify(target)?;
            scope
        };
        match Self::check_mode(target, scope, dragging, modifiers.0, modifiers.1, modifiers.2) {
            // Observing a frame needs a verified target, not a usable mouse. Never
            // turn a suppressed pointer into an absolute or relative grant.
            Err(e) if observe && e == "SKY_CURSOR_UNSAFE" => {
                let r = target.window.client;
                let (x, y) = if scope.monitor.is_some() { (r.left, r.top) } else { (0, 0) };
                Ok(("unknown", x, y))
            }
            result => result,
        }
    }

    pub(crate) fn desk_scene(&self, reference:&str, binding:&str, seq:Option<i64>)->Result<shell_surface::Scene,String>{
        if self.input_gpu.as_deref()!=Some(reference) || seq.is_some_and(|n|n!=self.sequence) {return Err("INPUT_SOURCE".into());}
        let m=self.monitor_stream.as_ref().filter(|m|m.token==reference && m.ready_for_input()).ok_or("INPUT_SOURCE")?;
        m.verify()?;
        m.desk.as_ref().ok_or("INPUT_SOURCE")?.source(binding)
    }
    pub(crate) fn desk_gesture(&mut self, scene:shell_surface::Scene, point:[i32;2],click:bool,count:u32,owner:&str,serial:i32)->Result<shell_surface::Gesture,String>{
        shell_surface::Gesture::prepare(&mut self.selection,scene,point,click,count,owner,serial)
    }
    pub(crate) fn desktop_mode(scene:&shell_surface::Scene,mods:(bool,bool,bool))->Result<&'static str,String>{
        let _dpi=PhysicalPixels::enter()?;
        scene.current()?;
        let mut info=CursorInfo {size:std::mem::size_of::<CursorInfo>() as u32,..Default::default()};
        if !Self::modifiers_current(mods) || unsafe{GetCursorInfo(&mut info)}==0 {return Err("INPUT_MODIFIERS".into());}
        if info.flags==1 {return Ok("absolute");}
        if scene.application() && scene.follow() && info.flags == 0 { return Ok("relative"); }
        if scene.application() {return Ok(Self::automation_geometry(scene.target(),true,false,mods,scene.follow())?.0);}
        Ok("unknown")
    }
    pub(crate) fn desk_pointer(&self,source:&str,binding:&str,seq:i64,mods:(bool,bool,bool))->Result<String,String>{
        // A click may arm a transition after gpu_v2_confirm and before the
        // read-only scene query. Do not turn that frame into a new input mode.
        if self.input_gpu.as_deref()==Some(source) && self.sequence==seq {
            if let Some(m)=self.monitor_stream.as_ref().filter(|m|m.token==source && m.ready_for_input()) {
                if m.desk.as_ref().is_some_and(|d|d.querying_previous(binding) || d.changed_since_confirm(binding)) {
                    m.verify()?;
                    if source.starts_with("sky3:live:") {return Ok("monitor-only".into());}
                    let (_,w,h)=super::sky_monitor::display()?;
                    return Ok(serde_json::json!({"mode":"unknown","cursor":null,"client":[0,0,w,h]}).to_string());
                }
            }
        }
        let s=match self.desk_scene(source,binding,Some(seq)) {
            Ok(scene) => scene,
            Err(_) if self.input_gpu.as_deref()==Some(source) && self.sequence==seq && source.starts_with("sky3:live:") => {
                let m=self.monitor_stream.as_ref().filter(|m|m.token==source && m.ready_for_input()).ok_or("INPUT_SOURCE")?;
                m.verify()?;
                return Ok("monitor-only".into());
            }
            Err(e) => return Err(e),
        };
        let (w,h)=s.size();
        let mode=Self::desktop_mode(&s,mods).unwrap_or("unknown");
        if s.follow() && s.generation_current().is_err() {return Ok("monitor-only".into());}
        let cursor=if mode=="absolute" {s.cursor()} else {None};
        Ok(serde_json::json!({"mode":mode,"cursor":cursor,"client":[0,0,w,h],"shell":!s.application()}).to_string())
    }

    // Snapshot on the capture thread. The worker must never sample its own TLS clock.
    pub(crate) fn pinned_clock(&self, source: &str) -> Result<(std::sync::Arc<std::sync::atomic::AtomicU64>, u64), String> {
        let clock = selection::foreground_clock();
        let generation = selection::foreground_generation();
        if !self.sources.iter().any(|g| g.token == source && !g.observe && g.scope.is_some()
            && (g.live.follow || g.live.bound_generation == Some(generation)) && g.live.same_generation()) {
            return Err("INPUT_TARGET".into());
        }
        Ok((clock, generation))
    }

    pub(crate) fn bound_window(&self, source: &str) -> bool {
        self.sources.iter().any(|g| g.token == source && g.live.bound_generation.is_some())
    }

    // Public MCP desktop coordinates are relative to the captured desktop, not
    // to a foreground HWND. No WGC source or shell window is needed here.
    pub(crate) fn mcp_desktop_layout() -> Result<([i32; 2], [i32; 2]), String> {
        let _dpi = PhysicalPixels::enter()?;
        if !crate::gpu_direct_capture::interactive_desktop(|_, _| {}) {
            return Err("INPUT_TARGET".into());
        }
        let metric = |i| unsafe { GetSystemMetrics(i) };
        let size = [metric(78), metric(79)]; // SM_CXVIRTUALSCREEN / SM_CYVIRTUALSCREEN
        if size[0] <= 0 || size[1] <= 0 {
            return Err("INPUT_POSITION".into());
        }
        Ok(([metric(76), metric(77)], size))
    }

    pub(crate) fn mcp_desktop_cursor([left, top]: [i32; 2]) -> Option<[i32; 2]> {
        let _dpi = PhysicalPixels::enter().ok()?;
        let mut p = Point::default();
        if unsafe { GetCursorPos(&mut p) } == 0 { return None; }
        Some([p.x.checked_sub(left)?, p.y.checked_sub(top)?])
    }

    pub(crate) fn mcp_desktop_pointer(
        [left, top]: [i32; 2], [x, y]: [i32; 2], action: desktop::WindowPointer,
    ) -> Result<(), String> {
        let _dpi = PhysicalPixels::enter()?;
        desktop::window_pointer(
            left.checked_add(x).ok_or("INPUT_POSITION")?,
            top.checked_add(y).ok_or("INPUT_POSITION")?,
            action,
        )
    }

    pub(crate) fn automation_target(
        &mut self,
        source: &str,
        reference: &str,
        binding: &str,
    ) -> Result<BoundWindow, String> {
        let _dpi = PhysicalPixels::enter()?;
        let target = match source {
            "window" if !reference.is_empty() => self.selection.referenced(reference)?,
            "desktop" if reference.is_empty() => self
                .selection
                .current_foreground()?
                .ok_or("INPUT_FOREGROUND")?,
            "sky"
                if self
                    .last
                    .as_ref()
                    .is_some_and(|(_, token)| token == binding)
                    && (self.input_gpu.is_none()
                        || self.input_gpu.as_deref() == Some(reference))
                    && self
                        .latest_input
                        .as_ref()
                        .is_none_or(|(_, at)| at.elapsed() >= Duration::from_secs(5)) =>
            {
                // Idle invalidates credentials. Verify identity only to distinguish a
                // recoverable miss; never issue a new binding or run this request.
                if let Some(m) = self
                    .monitor_stream
                    .as_ref()
                    .filter(|m| m.token == reference)
                {
                    let hwnd = unsafe { GetForegroundWindow() };
                    let current = self.selection.current_foreground()?;
                    if current.is_none() {
                        return Err("INPUT_TARGET".into());
                    }
                    m.verify_idle(&current, hwnd)?;
                } else {
                    let g = self
                        .sources
                        .iter()
                        .find(|g| g.token == reference && !g.observe && g.pending.is_none())
                        .ok_or("INPUT_SOURCE")?;
                    g.scope.ok_or("INPUT_SOURCE")?.verify(&g.target)?;
                    if !g.live.same_generation() {
                        return Err("INPUT_TARGET".into());
                    }
                }
                return Err("INPUT_STALE_FRAME".into());
            }
            "sky" if self.supervised_source() && self.input_gpu.as_deref() == Some(reference) => {
                if reference.starts_with("win3:") && !self.sources.iter().any(|g|
                    g.token == reference && g.live.follow && g.live.same_generation()) {
                    return Err("INPUT_TARGET".into());
                }
                self.for_input(Some(binding), Some(self.sequence))?.clone()
            }
            _ => return Err("INPUT_SOURCE".into()),
        };
        Ok(target)
    }
    pub(crate) fn modifiers_current(modifiers: (bool, bool, bool)) -> bool {
        owned_modifiers(modifiers.0, modifiers.1, modifiers.2, |vk| (unsafe { GetAsyncKeyState(vk) }) < 0)
    }
    // A typing cursor is allowed to disappear. Never infer a new target from it.
    pub(crate) fn verify_keyboard_target(
        target: &BoundWindow, desktop: bool, modifiers: (bool, bool, bool), local: bool,
    ) -> Result<(), String> {
        Scope::checked(target, desktop, local)?;
        if !Self::modifiers_current(modifiers) {
            return Err("INPUT_MODIFIERS".into());
        }
        if !(if local { target.live_keyboard_focus() } else { target.supervised_keyboard_focus() }) { return Err("INPUT_FOCUS".into()); }
        Ok(())
    }

    pub(crate) fn automation_geometry(
        target: &BoundWindow,
        desktop: bool,
        dragging: bool,
        modifiers: (bool, bool, bool),
        local: bool,
    ) -> Result<(&'static str, i32, i32, i32, i32), String> {
        let _dpi = PhysicalPixels::enter()?;
        let scope = Scope::checked(target, desktop, local)?;
        let (mode, x, y) = Self::check_mode(
            target,
            scope,
            dragging,
            modifiers.0,
            modifiers.1,
            modifiers.2,
        )?;
        let r = target.window.client;
        Ok((mode, x, y, r.right - r.left, r.bottom - r.top))
    }
    fn check_mode(
        target: &BoundWindow,
        scope: Scope,
        dragging: bool,
        own_shift: bool,
        own_ctrl: bool,
        own_alt: bool,
    ) -> Result<(&'static str, i32, i32), String> {
        let _dpi = PhysicalPixels::enter()?;
        let mut info = CursorInfo {
            size: std::mem::size_of::<CursorInfo>() as u32,
            ..Default::default()
        };
        let mut clip = Rect::default();
        if unsafe { GetCursorInfo(&mut info) } == 0
            || !scope.local && unsafe { GetClipCursor(&mut clip) } == 0
            || info.flags > 1
            || !owned_modifiers(own_shift, own_ctrl, own_alt, |vk| {
                (unsafe { GetAsyncKeyState(vk) }) < 0
            })
        {
            return Err("SKY_CURSOR_UNSAFE".into());
        }
        let r = target.window.client;
        if scope.local {
            target.sky_captured()?;
            let (x,y) = if scope.monitor.is_some() { (r.left,r.top) } else { (0,0) };
            return Ok((if info.flags == 1 { "absolute" } else { "relative" },x,y));
        }
        let confined = clip.left >= r.left
            && clip.top >= r.top
            && clip.right <= r.right
            && clip.bottom <= r.bottom;
        let centered = (info.position.x - (r.left + r.right) / 2).abs() <= 4
            && (info.position.y - (r.top + r.bottom) / 2).abs() <= 4;
        let captured = target.sky_captured()?;
        let mode = classify(info.flags == 1, confined, centered, captured && !dragging);
        let (x, y) = if scope.monitor.is_some() {
            (r.left, r.top)
        } else {
            (0, 0)
        };
        Ok((mode, x, y))
    }
}

#[test]
fn hidden_alone_never_selects_camera() {
    assert_eq!(classify(false, false, true, false), "unknown");
    assert_eq!(classify(false, true, false, false), "unknown");
    assert_eq!(classify(true, false, false, true), "unknown");
    assert_eq!(classify(false, true, true, false), "relative");
    assert_eq!(classify(true, false, false, false), "absolute");
    assert!(!allowed("CONSent.exe") && !allowed("WindowInputProbe.exe") && allowed("notepad.exe"));
}
