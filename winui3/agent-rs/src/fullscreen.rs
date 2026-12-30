use super::*;

#[link(name = "user32")]
unsafe extern "system" {
    fn GetClassNameW(hwnd: isize, text: *mut u16, count: i32) -> i32;
    fn IsWindowEnabled(hwnd: isize) -> i32;
}

pub(super) fn basename(pid: u32) -> Option<String> {
    let raw = unsafe { OpenProcess(0x1000, 0, pid) };
    if raw == 0 { return None; }
    let process = WindowProcess(raw);
    let mut path = vec![0u16; 32768];
    let mut len = path.len() as u32;
    if unsafe { QueryFullProcessImageNameW(process.0, 0, path.as_mut_ptr(), &mut len) } == 0 { return None; }
    let image = String::from_utf16(&path[..len as usize]).ok()?;
    let name = Path::new(&image).file_name()?.to_str()?;
    validate_exe(name).then(|| name.to_owned())
}

impl WindowFrames {
    pub(crate) fn fullscreen_inspect(&mut self, exe: &str, key: &str) -> Result<String, String> {
        let _dpi = PhysicalPixels::enter()?;
        self.selection.prepare()?;
        let foreground = unsafe { GetForegroundWindow() };
        let mut out = Vec::new();
        let mut candidates = if key.is_empty() {
            enumerate_visible(false).ok_or("WINDOW_ENUM_FAILED")?
        } else {
            let (_, b) = self.selection.refs.get(key).ok_or("WINDOW_REF_INVALID")?;
            b.identity()?;
            vec![(b.window.hwnd, b.window.pid, b.window.tid)]
        };
        candidates.sort_by_key(|w| w.0 != foreground);
        let mut partial = false;
        for (hwnd, pid, _) in candidates {
            if out.len() == 32 { partial = true; break; }
            let Some(name) = basename(pid) else { partial = true; continue; };
            if !exe.is_empty() && !name.eq_ignore_ascii_case(exe) { continue; }
            let Ok(life) = Life::new(hwnd, true) else { partial = true; continue; };
            let Ok(window) = inspect_selected(&name, None, Some(hwnd)) else { partial = true; continue; };
            let b = BoundWindow { window, exe: name.to_ascii_lowercase(), life: Some(life) };
            if b.identity().is_err() { partial = true; continue; }
            let reference = if !key.is_empty() {
                if self.selection.refs.get(key).is_none_or(|(_, old)| !same_identity(&old.window, &b.window)) {
                    return Err("WINDOW_REF_INVALID".into());
                }
                key.to_owned()
            } else if let Some((k, _)) = self.selection.refs.iter().find(|(_, (at, old))| old == &b && at.elapsed() < Duration::from_secs(25)) {
                k.clone()
            } else {
                if self.selection.refs.len() >= 128 { partial = true; break; }
                let k = secret::base64_encode(&secret::random_bytes(24));
                self.selection.refs.insert(k.clone(), (Instant::now(), b.clone()));
                k
            };
            let mut buf = [0u16; 256];
            let n = unsafe { GetClassNameW(hwnd, buf.as_mut_ptr(), 256) };
            let class = if n > 0 { String::from_utf16_lossy(&buf[..n as usize]) } else { "unknown".into() };
            let (id, generation) = self.selection.public_identity(&b)?;
            let remaining = 30000u64.saturating_sub(self.selection.refs[&reference].0.elapsed().as_millis() as u64);
            let r = b.window.client;
            let f = b.window.frame;
            let active = foreground == hwnd && unsafe { GetForegroundWindow() } == hwnd;
            out.push(json!({"process_exe":name,"window_ref":reference,"foreground":active,"visible":true,
                "window_id":id,"window_generation":generation,"expires_in_ms":remaining,
                "class_name":class,"title":"unknown","modal":"unknown","text":"unknown","buttons":"unknown",
                "bounds":[f.left,f.top,f.right,f.bottom],"client_bounds":[r.left,r.top,r.right,r.bottom],
                "input_ready":active && unsafe { IsWindowEnabled(hwnd) } != 0}));
        }
        if !key.is_empty() && out.len() != 1 { return Err("WINDOW_REF_INVALID".into()); }
        Ok(json!({"windows":out,"partial":partial}).to_string())
    }
}
