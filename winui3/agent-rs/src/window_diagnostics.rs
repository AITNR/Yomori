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

// ES_PASSWORD and ES_READONLY. RichEdit is opted into only by the Skydive owner.
fn edit_class(name: &str, rich: bool) -> bool {
    name.eq_ignore_ascii_case("edit") || rich && ["RichEdit", "RichEdit20W", "RichEdit50W", "RichEditD2DPT", "RichEditD2D"]
        .iter().any(|class| name.eq_ignore_ascii_case(class))
}
fn writable_class(name: &str, style: i32, rich: bool) -> bool {
    style != 0 && style & 0x820 == 0 && edit_class(name, rich)
}
fn keyboard_class(name: &str, style: i32) -> bool {
    // ES_PASSWORD is a class-specific style; it has other meanings on game windows.
    !edit_class(name, true) || (style != 0 && style & 0x20 == 0)
}

#[test]
fn supervised_edit_class_and_style_are_both_required() {
    assert!(writable_class("Edit", 1, false));
    for class in ["Edit", "RICHEDIT50W", "RichEditD2DPT"] {
        assert!(writable_class(class, 1, true));
        assert!(!keyboard_class(class, 0x20));
        assert!(!keyboard_class(class, 0));
        assert!(keyboard_class(class, 0x800));
        for style in [0, 0x20, 0x800, 0x820] { assert!(!writable_class(class, style, true)); }
    }
    assert!(!writable_class("RichEditD2DPT", 1, false));
    assert!(keyboard_class("GameWindow", 0x20));
    assert!(!writable_class("RichEditFake", 1, true));
}

impl BoundWindow {
    // Text is restricted to a standard non-password edit control in this verified target.
    pub(crate) fn safe_edit(&self) -> Option<isize> { self.edit_target(false) }

    pub(crate) fn edit_target(&self, rich: bool) -> Option<isize> {
        let (focus, class, style) = self.focus_properties()?;
        writable_class(&class, style, rich).then_some(focus)
    }
    pub(crate) fn supervised_keyboard_focus(&self) -> bool {
        self.focus_properties().is_some_and(|(_, class, style)| keyboard_class(&class, style))
    }
    fn focus_properties(&self) -> Option<(isize, String, i32)> {
        self.receiver_properties(false)
    }
    pub(crate) fn live_keyboard_focus(&self) -> bool {
        self.receiver_properties(true).is_some_and(|(_,class,style)| keyboard_class(&class,style))
    }
    pub(crate) fn live_focus(&self) -> Option<isize> {
        let (h,class,style)=self.receiver_properties(true)?;
        keyboard_class(&class,style).then_some(h)
    }
    pub(crate) fn live_edit(&self) -> Option<isize> {
        let (h,class,style)=self.receiver_properties(true)?;
        (!edit_class(&class,true) || writable_class(&class,style,true)).then_some(h)
    }
    // UIA calls are made by the input worker before taking the ownership mutex.
    pub(crate) fn accessible_focus(&self, text: bool) -> Option<isize> {
        let (h,class,style)=self.receiver_properties(true)?;
        if !keyboard_class(&class,style) {return None;}
        if edit_class(&class,true) {return (!text || writable_class(&class,style,true)).then_some(h);}
        let web = class.starts_with("Chrome_") || class.starts_with("Mozilla") || class.contains("WebView") ||
            window_owner(h).ok()?.0!=self.window.pid;
        if !text && !web {return Some(h);}
        shell_surface::accessible_focus(self.window.hwnd,h,self.window.pid,window_owner(h).ok()?.0,text).then_some(h)
    }
    fn receiver_properties(&self, local: bool) -> Option<(isize,String,i32)> {
        let mut info = GuiThreadInfo { size: std::mem::size_of::<GuiThreadInfo>() as u32, ..Default::default() };
        let mut name=[0u16;64];
        unsafe {
            if GetGUIThreadInfo(self.window.tid,&mut info)==0 || info.focus==0 || GetAncestor(info.focus,2)!=self.window.hwnd
                || if local { !shell_surface::receiver(self.window.hwnd, info.focus) }
                    else { window_owner(info.focus).ok()?.0!=self.window.pid } { return None; }
            let len=GetClassNameW(info.focus,name.as_mut_ptr(),64);
            let style=GetWindowLongW(info.focus,-16);
            if len <= 0 || len as usize >= name.len() { return None; }
            let class = String::from_utf16_lossy(&name[..len as usize]);
            Some((info.focus, class, style))
        }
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
