//! Optional snapshots of the bound GUI thread, never a target application receipt.
use super::*;
use serde_json::{json, Value};

#[derive(Default)]
#[repr(C)]
struct GuiThreadInfo {
    size: u32,
    flags: u32,
    active: isize,
    focus: isize,
    capture: isize,
    menu: isize,
    moving: isize,
    caret: isize,
    caret_rect: Rect,
}

#[link(name = "user32")]
unsafe extern "system" {
    fn GetGUIThreadInfo(thread: u32, info: *mut GuiThreadInfo) -> i32;
    fn GetWindowLongW(hwnd:isize, index:i32)->i32;
    fn GetClassNameW(hwnd:isize, buffer:*mut u16, size:i32)->i32;
}

impl BoundWindow {
    // Text is restricted to a standard non-password edit control in this verified target.
    pub(crate) fn safe_edit(&self) -> Option<isize> {
        let mut info = GuiThreadInfo { size: std::mem::size_of::<GuiThreadInfo>() as u32, ..Default::default() };
        let mut name=[0u16;64];
        unsafe {
            if GetGUIThreadInfo(self.window.tid,&mut info)==0 || info.focus==0 || GetAncestor(info.focus,2)!=self.window.hwnd
                || window_owner(info.focus).ok()?.0!=self.window.pid { return None; }
            let len=GetClassNameW(info.focus,name.as_mut_ptr(),64);
            let style=GetWindowLongW(info.focus,-16);
            if len!=4 || !String::from_utf16_lossy(&name[..4]).eq_ignore_ascii_case("edit") || style==0 || style & 0x820 != 0 {return None;}
        }
        Some(info.focus)
    }
    pub(crate) fn sky_focus_safe(&self) -> bool { self.sky_captured().is_ok() }

    pub(crate) fn sky_captured(&self) -> Result<bool, String> {
        let mut info = GuiThreadInfo { size: std::mem::size_of::<GuiThreadInfo>() as u32, ..Default::default() };
        let belongs = |h| h != 0 && unsafe { GetAncestor(h, 2) } == self.window.hwnd;
        if unsafe { GetGUIThreadInfo(self.window.tid, &mut info) } == 0 || info.active != self.window.hwnd
            || !belongs(info.focus) || info.menu != 0 || info.moving != 0 || (info.flags & 0x1e) != 0
            || (info.capture != 0 && !belongs(info.capture)) { return Err("SKY_FOCUS".into()); }
        Ok(info.capture != 0)
    }

    // A transient capture by the selected window may only postpone an acknowledgement.
    pub(super) fn sky_capture_pending(&self) -> Option<bool> {
        let mut info = GuiThreadInfo { size: std::mem::size_of::<GuiThreadInfo>() as u32, ..Default::default() };
        if unsafe { GetGUIThreadInfo(self.window.tid, &mut info) } == 0 || info.active != self.window.hwnd
            || info.focus != self.window.hwnd || info.menu != 0 || info.moving != 0 || (info.flags & 0x1e) != 0
            || (info.capture != 0 && info.capture != self.window.hwnd) { return None; }
        Some(info.capture != 0)
    }

    fn diagnostic_snapshot(&self) -> Option<(bool, Option<bool>, Option<&'static str>)> {
        let _dpi = PhysicalPixels::enter().ok()?;
        let old = &self.window;
        let current = if self.life.is_some() {
            self.refreshed(true).ok()?.window
        } else {
            inspect_selected(&self.exe, None, Some(old.hwnd)).ok()?
        };
        if (current.hwnd, current.pid, current.tid, current.started_at, current.session)
            != (old.hwnd, old.pid, old.tid, old.started_at, old.session) { return None; }
        let foreground = unsafe { GetForegroundWindow() };
        let mut info = GuiThreadInfo { size: std::mem::size_of::<GuiThreadInfo>() as u32, ..Default::default() };
        let capture = if unsafe { GetGUIThreadInfo(old.tid, &mut info) } == 0 {
            None
        } else if info.capture == 0 {
            Some("none_on_thread")
        } else {
            match unsafe { GetAncestor(info.capture, 2) } {
                0 => None,
                h if h == old.hwnd => Some("target"),
                _ => Some("other"),
            }
        };
        Some((current.client != old.client || current.frame != old.frame,
            (foreground != 0).then_some(foreground == old.hwnd), capture))
    }

    pub(crate) fn sample(&self, data: &mut Value, phase: &str, requested: [i32; 2], actual: Option<[i32; 2]>) {
        let sample = self.diagnostic_snapshot();
        let changed = sample.map(|s| s.0);
        let point = actual.filter(|_| changed == Some(false));
        data[format!("foreground_verified_{phase}")] = json!(sample.and_then(|s| s.1));
        data[format!("capture_{phase}")] = json!(sample.and_then(|s| s.2));
        data[format!("position_verified_{phase}")] = json!(point.map(|p| p == requested));
        data[format!("sample_{phase}_100ns")] = json!(wgc_capture::export::ticks().ok());
        let previous = data["window_geometry_changed"].as_bool();
        data["window_geometry_changed"] = json!(match (previous, changed) {
            (Some(true), _) | (_, Some(true)) => Some(true),
            (_, Some(false)) if phase == "before" || previous == Some(false) => Some(false),
            _ => None,
        });
        data["pointer_drift_px"] = json!(point.map(|[x,y]| {
            (f64::from(x) - f64::from(requested[0])).hypot(f64::from(y) - f64::from(requested[1]))
        }));
    }
}
