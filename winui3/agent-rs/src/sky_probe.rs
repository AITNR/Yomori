//! Read-only, observation-scoped evidence. Never publishes an agent input binding.
use super::*;
use std::io::Read;
use std::os::windows::{fs::{MetadataExt, OpenOptionsExt}, io::AsRawHandle};

#[link(name = "shell32")]
unsafe extern "system" {
    fn SHGetFolderPathW(owner: isize, folder: i32, token: isize, flags: u32, path: *mut u16) -> i32;
}

fn probe_location() -> Option<std::path::PathBuf> {
    let mut path = [0u16; 260];
    // CSIDL_PROGRAM_FILES, not the target user's environment or a user-selected download path.
    if unsafe { SHGetFolderPathW(0, 0x26, 0, 0, path.as_mut_ptr()) } != 0 { return None; }
    let root = String::from_utf16(&path[..path.iter().position(|&v| v == 0)?]).ok()?;
    let directory = Path::new(&root).join("Yomori-SkyProbe");
    let exe = directory.join("WindowInputProbe.exe");
    for item in [&directory, &exe] {
        if item.symlink_metadata().ok()?.file_attributes() & 0x400 != 0 { return None; }
    }
    Some(exe)
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetNamedPipeServerProcessId(pipe: std::os::windows::io::RawHandle, pid: *mut u32) -> i32;
    fn PeekNamedPipe(pipe: std::os::windows::io::RawHandle, buffer: *mut std::ffi::c_void, len: u32, read: *mut u32, available: *mut u32, left: *mut u32) -> i32;
}
#[link(name = "user32")]
unsafe extern "system" {
    fn GetSystemMetrics(index: i32) -> i32;
    fn GetDpiForWindow(window: isize) -> u32;
    fn GetAsyncKeyState(key: i32) -> i16;
}

fn verified_executable(pid: u32) -> Option<std::fs::File> {
    let expected = option_env!("YOMORI_SKY_TARGET_SHA256")?;
    let process = unsafe { OpenProcess(0x1000, 0, pid) };
    if process == 0 { return None; }
    let _owned = WindowProcess(process);
    let mut buf = [0u16; 32768];
    let mut n = buf.len() as u32;
    if unsafe { QueryFullProcessImageNameW(process, 0, buf.as_mut_ptr(), &mut n) } == 0 { return None; }
    let path = String::from_utf16(buf.get(..n as usize)?).ok()?;
    let installed = probe_location()?;
    if !path.eq_ignore_ascii_case(installed.to_str()?) { return None; }
    let mut file = std::fs::OpenOptions::new().read(true).share_mode(1).open(installed).ok()?;
    let len = file.metadata().ok()?.len();
    if !(1..=8_388_608).contains(&len) { return None; }
    let mut hash = secret::Sha256::new();
    let mut chunk = [0u8; 16384];
    loop {
        let read = file.read(&mut chunk).ok()?;
        if read == 0 { break; }
        hash.update(&chunk[..read]);
    }
    let actual: String = hash.finalize().iter().map(|v| format!("{v:02X}")).collect();
    (actual == expected).then_some(file)
}

fn snapshot(pid: u32) -> Result<serde_json::Value, &'static str> {
    snapshot_with_budget(pid, Duration::from_millis(350))
}

fn snapshot_with_budget(pid: u32, budget: Duration) -> Result<serde_json::Value, &'static str> {
    let start = Instant::now();
    let name = format!(r"\\.\pipe\Yomori.SkyProbe.{pid}");
    // SECURITY_SQOS_PRESENT | SECURITY_ANONYMOUS: the target cannot impersonate the elevated agent.
    let mut pipe = loop {
        match std::fs::OpenOptions::new().read(true).security_qos_flags(0x100000).open(&name) {
            Ok(f) => break f,
            Err(e) if matches!(e.raw_os_error(), Some(2 | 231 | 232 | 233)) && start.elapsed() < Duration::from_millis(250) =>
                std::thread::sleep(Duration::from_millis(3)),
            Err(e) => {
                #[cfg(test)] eprintln!("pipe open: {:?}", e.raw_os_error());
                let _ = e;
                return Err("SKY_PIPE_OPEN");
            }
        }
    };
    let handle = pipe.as_raw_handle();
    let mut owner = 0;
    if unsafe { GetNamedPipeServerProcessId(handle, &mut owner) } == 0 || owner != pid { return Err("SKY_PIPE_PID"); }
    while start.elapsed() < budget {
        let mut available = 0;
        if unsafe { PeekNamedPipe(handle, std::ptr::null_mut(), 0, std::ptr::null_mut(), &mut available, std::ptr::null_mut()) } == 0 { return Err("SKY_PIPE_PEEK"); }
        if available > 1024 { return Err("SKY_PIPE_SIZE"); }
        if available != 0 {
            let mut bytes = vec![0; available as usize];
            pipe.read_exact(&mut bytes).map_err(|_| "SKY_PIPE_READ")?;
            return serde_json::from_slice(&bytes).map_err(|_| "SKY_PIPE_JSON");
        }
        std::thread::sleep(Duration::from_millis(2));
    }
    Err("SKY_PIPE_TIMEOUT")
}

fn valid_frame(stamp: Option<(i64, u64, Instant)>, epoch: u64, sequence: &str) -> bool {
    stamp.is_some_and(|(seq, e, at)| e == epoch && seq > 0 && seq.to_string() == sequence && at.elapsed() < Duration::from_secs(5))
}

impl WindowFrames {
    pub(crate) fn sky_check(&self, c: &desktop::CallParams, exe: &str, epoch: u64) -> Result<String, String> {
        let _dpi = PhysicalPixels::enter()?;
        if !exe.eq_ignore_ascii_case("WindowInputProbe.exe") || epoch != self.epoch || self.input_fence.is_some()
            || c.button != "probe" || c.extended || c.exclude_cursor || [c.hold_ms, c.scancode, c.delta, c.max_width, c.end_x, c.end_y] != [0; 6] {
            return Err("SKY_REQUEST".into());
        }
        let g = self.sources.iter().find(|g| g.observe && g.token == c.key && g.target.exe.eq_ignore_ascii_case(exe)
            && g.pinned.is_some() && valid_frame(g.sky_frame, epoch, &c.text)).ok_or("SKY_STALE")?;
        let target = &g.target;
        target.verify_mode(false)?;
        let w = &target.window;
        let r = &w.client;
        let (width, height) = (r.right - r.left, r.bottom - r.top);
        if (width, height) != (c.width, c.height) || width < 100 || height < 100 || (c.x, c.y) != (width / 2, height / 2) {
            return Err("SKY_BOUNDS".into());
        }
        let _file = verified_executable(w.pid).ok_or("SKY_BINARY")?;
        let state = snapshot(w.pid)?;
        let (sw, sh, dpi) = unsafe { (GetSystemMetrics(0), GetSystemMetrics(1), GetDpiForWindow(w.hwnd)) };
        if state["Window"].as_i64() != Some(w.hwnd as i64) || dpi == 0
            || unsafe { GetSystemMetrics(80) != 1 || GetSystemMetrics(76) != 0 || GetSystemMetrics(77) != 0 }
            || r.left < 0 || r.top < 0 || r.right > sw || r.bottom > sh
            || [2, 4, 5, 6, 16, 17, 18, 91, 92].iter().any(|&v| unsafe { GetAsyncKeyState(v) } < 0) {
            return Err("SKY_DESKTOP".into());
        }
        target.verify_mode(false)?;
        let cursor = target.pointer_position().ok_or("SKY_CURSOR")?;
        let (x, y) = target.check_point(c.x, c.y)?;
        target.verify_mode(false)?;
        let pending = target.sky_capture_pending().ok_or("SKY_FOCUS")?
            || [1, 0x27].iter().any(|&v| unsafe { GetAsyncKeyState(v) } < 0);
        if !valid_frame(g.sky_frame, epoch, &c.text) { return Err("SKY_STALE".into()); }
        Ok(serde_json::json!({"State":state, "Seq":c.text, "Width":sw, "Height":sh, "Dpi":dpi,
            "X":x, "Y":y, "Pending":pending, "AtPoint":cursor == [c.x, c.y]}).to_string())
    }
}

#[test]
fn sky_frame_requires_current_epoch_and_exact_observation() {
    let now = Instant::now();
    assert!(valid_frame(Some((7, 3, now)), 3, "7"));
    assert!(!valid_frame(Some((7, 3, now)), 4, "7"));
    assert!(!valid_frame(Some((7, 3, now)), 3, "8"));
    assert!(!valid_frame(Some((7, 3, now - Duration::from_secs(5))), 3, "7"));
    assert!(!valid_frame(None, 3, "7"));
}

#[test]
#[ignore = "requires the paired Windows probe staged by Actions"]
fn paired_probe_hash_and_pipe() {
    let exe = probe_location().expect("staged probe");
    let mut child = std::process::Command::new(exe).arg("--sky").spawn().expect("launch probe");
    let pid = child.id();
    let result = (|| -> Result<(), &'static str> {
        let _verified = verified_executable(pid).ok_or("SKY_BINARY")?;
        let until = Instant::now() + Duration::from_secs(12);
        let name = format!(r"\\.\pipe\Yomori.SkyProbe.{pid}");
        // The single-instance server may still be retiring an abandoned client. Only
        // retry an unopened endpoint, under the same child/deadline as initial startup.
        let read_when_ready = |process: &mut std::process::Child, cold: bool| loop {
            // Initial UI startup can delay the very first write on loaded CI workers.
            // Never reconnect on a read timeout or relax the normal live check.
            let receipt = if cold {
                snapshot_with_budget(pid, until.saturating_duration_since(Instant::now()))
            } else {
                snapshot(pid)
            };
            match receipt {
                Err("SKY_PIPE_OPEN") if Instant::now() < until && process.try_wait().ok() == Some(None) => continue,
                result => break result,
            }
        };
        let first = read_when_ready(&mut child, true)?;
        eprintln!("paired probe initial receipt ok");
        // Abandon the next receipt without reading, then verify a fresh connection.
        loop {
            if std::fs::OpenOptions::new().read(true).security_qos_flags(0x100000).open(&name).is_ok() { break; }
            if Instant::now() >= until || child.try_wait().ok() != Some(None) { return Err("SKY_ABANDON_OPEN"); }
            std::thread::sleep(Duration::from_millis(25));
        }
        let second = read_when_ready(&mut child, false)?;
        if first["Run"].as_str().map(str::len) != Some(32) || first["Run"] != second["Run"]
            || first["Window"].as_i64().unwrap_or_default() == 0 || first["Window"] != second["Window"]
            || second["Held"] != 0 || second["Events"] != 0 || second["Invalid"] != false {
            return Err("SKY_STATE");
        }
        Ok(())
    })();
    let _ = child.kill();
    let _ = child.wait();
    result.expect("paired executable hash and read-only snapshots");
}
