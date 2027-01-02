use crate::log::AgentLog;
use std::io::{self, Read};
use std::os::windows::io::AsRawHandle;
use std::process::ChildStderr;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

const FINAL_DRAIN_LIMIT: usize = 64 * 1024;
const CATEGORIES: [&str; 9] = [
    "agent_gui_stderr_parser", "agent_gui_stderr_permission", "agent_gui_stderr_arguments",
    "agent_gui_stderr_not_found", "agent_gui_stderr_other", "agent_gui_ps_expected_expression",
    "agent_gui_ps_unexpected_token", "agent_gui_ps_missing_brace", "agent_gui_ps_missing_string_end",
];

pub(crate) fn run_id() -> String {
    crate::secret::random_bytes(6).iter().map(|byte| format!("{byte:02x}")).collect()
}

pub(crate) struct ErrorCapture(Arc<AtomicBool>);

impl ErrorCapture {
    pub(crate) fn start(stderr: ChildStderr, log: Arc<AgentLog>, id: String, pid: u32) -> io::Result<Self> {
        let finishing = Arc::new(AtomicBool::new(false));
        let flag = Arc::clone(&finishing);
        std::thread::Builder::new().name("gui-replay-stderr".into()).spawn(move || {
            drain(stderr, &log, &id, pid, &flag);
        })?;
        Ok(Self(finishing))
    }
}

impl Drop for ErrorCapture {
    fn drop(&mut self) {
        self.0.store(true, Ordering::Release);
    }
}

fn drain(mut stderr: ChildStderr, log: &AgentLog, id: &str, pid: u32, finishing: &AtomicBool) {
    let started = Instant::now();
    let elapsed = || started.elapsed().as_millis() as u64;
    let mut summary = ErrorSummary::new(id);
    let mut buffer = [0; 4096];
    let mut final_bytes = 0;
    loop {
        let finishing = finishing.load(Ordering::Acquire);
        let available = match pending_pipe_bytes(&stderr) {
            Ok(amount) => amount,
            Err(error) => {
                trace_pipe_error(log, "agent_gui_stderr_peek", id, pid, &error, elapsed());
                break;
            }
        };
        if available == 0 {
            if finishing { break; }
            std::thread::sleep(Duration::from_millis(25));
            continue;
        }
        if finishing && final_bytes == FINAL_DRAIN_LIMIT {
            log.trace("agent_gui_stderr_drain_limit", id, pid as i32, final_bytes as i64, elapsed());
            break;
        }
        // A descendant can inherit the handle. Read only bytes already buffered by Windows.
        let capacity = if finishing { buffer.len().min(FINAL_DRAIN_LIMIT - final_bytes) } else { buffer.len() };
        match stderr.read(&mut buffer[..available.min(capacity)]) {
            Ok(0) => break,
            Ok(read) => {
                summary.append(&buffer[..read]);
                if finishing { final_bytes += read; }
            }
            Err(error) => {
                trace_pipe_error(log, "agent_gui_stderr_read", id, pid, &error, elapsed());
                break;
            }
        }
    }
    summary.end_line();
    if summary.script_entered {
        log.trace("agent_gui_script_entered", id, pid as i32, 0, elapsed());
    }
    for (stage, count) in CATEGORIES.into_iter().zip(summary.counts) {
        if count != 0 { log.trace(stage, id, pid as i32, i64::from(count), elapsed()); }
    }
    if summary.bytes != 0 {
        log.trace("agent_gui_stderr_bytes", id, pid as i32, summary.bytes.min(i64::from(i32::MAX)), elapsed());
    }
}

pub(crate) fn pending_pipe_bytes(pipe: &impl AsRawHandle) -> io::Result<usize> {
    let mut available = 0;
    let result = unsafe {
        PeekNamedPipe(pipe.as_raw_handle(), std::ptr::null_mut(), 0, std::ptr::null_mut(),
            &mut available, std::ptr::null_mut())
    };
    if result == 0 { Err(io::Error::last_os_error()) } else { Ok(available as usize) }
}

fn trace_pipe_error(log: &AgentLog, stage: &str, id: &str, pid: u32, error: &io::Error, elapsed: u64) {
    let code = error.raw_os_error().unwrap_or(-1);
    if !matches!(code, 109 | 232 | 233) { log.trace(stage, id, pid as i32, i64::from(code), elapsed); }
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn PeekNamedPipe(pipe: std::os::windows::io::RawHandle, buffer: *mut std::ffi::c_void, buffer_size: u32,
        bytes_read: *mut u32, total_available: *mut u32, left_in_message: *mut u32) -> i32;
}

struct ErrorSummary {
    prefix: [u8; 128],
    len: usize,
    bytes: i64,
    counts: [u32; CATEGORIES.len()],
    entry_marker: String,
    script_entered: bool,
}

impl ErrorSummary {
    fn new(id: &str) -> Self {
        Self { prefix: [0; 128], len: 0, bytes: 0, counts: [0; CATEGORIES.len()],
            entry_marker: format!("[Yomori-GuiReplay] entered {id}"), script_entered: false }
    }

    fn append(&mut self, bytes: &[u8]) {
        self.bytes += bytes.len() as i64;
        for &byte in bytes {
            if byte == b'\n' {
                self.end_line();
            } else if self.len < self.prefix.len() {
                self.prefix[self.len] = byte;
                self.len += 1;
            }
        }
    }

    fn end_line(&mut self) {
        let line = self.prefix[..self.len].trim_ascii();
        self.len = 0;
        if line == self.entry_marker.as_bytes() {
            self.script_entered = true;
            return;
        }
        if let Some(error_id_field) = line.strip_prefix(b"+ FullyQualifiedErrorId") {
            let Some(error_id) = error_id_field.trim_ascii_start().strip_prefix(b":") else { return; };
            let index = match error_id.trim_ascii() {
                b"ExpectedValueExpression" => 5,
                b"UnexpectedToken" => 6,
                b"MissingEndCurlyBrace" => 7,
                b"TerminatorExpectedAtEndOfString" => 8,
                _ => return,
            };
            self.counts[index] = self.counts[index].saturating_add(1);
            return;
        }
        let Some(category_field) = line.strip_prefix(b"+ CategoryInfo") else { return; };
        let Some(category_and_detail) = category_field.trim_ascii_start().strip_prefix(b":") else { return; };
        let field = category_and_detail.trim_ascii_start();
        let Some(end) = field.iter().position(|&byte| byte == b':') else { return; };
        if end == 0 { return; }
        let index = match &field[..end] {
            b"ParserError" => 0,
            b"SecurityError" | b"PermissionDenied" => 1,
            b"InvalidArgument" | b"InvalidData" => 2,
            b"ObjectNotFound" | b"ResourceUnavailable" => 3,
            _ => 4,
        };
        self.counts[index] = self.counts[index].saturating_add(1);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn counts_split_and_oversized_records_by_fixed_category() {
        let mut summary = ErrorSummary::new("abcd1234abcd");
        let first = b"SYNTHETIC PRIVATE CONTENT\r\n    + Cate";
        let second = b"goryInfo : ParserError: private path\r\n";
        summary.append(first);
        summary.append(second);
        summary.append(&[b'X'; 4096]);
        summary.append(b"\n    + CategoryInfo : SecurityError: suppressed\n    + FullyQualifiedErrorId : ExpectedValueExpression\r\n    + FullyQualifiedErrorId : SYNTHETIC_PRIVATE_ID\n    + CategoryInfo : InvalidArgument: no newline");
        summary.end_line();
        assert_eq!(summary.counts, [1, 1, 1, 0, 0, 1, 0, 0, 0]);
        assert!(summary.bytes >= (first.len() + second.len() + 4096) as i64);
        assert!(summary.len <= summary.prefix.len());
        summary.append(b"[Yomori-GuiReplay] entered 000000000000\n");
        assert!(!summary.script_entered);
        summary.append(b"[Yomori-GuiReplay] entered abcd1234abcd\r\n");
        assert!(summary.script_entered);
    }

    #[test]
    fn drains_powershell_parser_failure_without_writing_the_error_text() {
        let test_id = run_id();
        let path = std::env::temp_dir().join(format!("yomori-gui-stderr-{test_id}.log"));
        let log = Arc::new(AgentLog::for_test(path.clone()));
        let shell = std::path::PathBuf::from(std::env::var_os("SystemRoot").expect("Windows system directory"))
            .join(r"System32\WindowsPowerShell\v1.0\powershell.exe");
        let mut child = std::process::Command::new(shell)
            .args(["-NoProfile", "-NonInteractive", "-OutputFormat", "Text", "-Command", "if (1 + ) { } # SYNTHETIC_PRIVATE_REPLAY_TEXT"])
            .stderr(std::process::Stdio::piped()).spawn().expect("start test PowerShell");
        let stderr = child.stderr.take().expect("test stderr");
        let capture = ErrorCapture::start(stderr, log, test_id.clone(), child.id()).expect("start error reader");
        let mut owner = crate::proc::ProcessOwner::Child(child);
        let code = owner.wait_timeout(Duration::from_secs(10)).unwrap_or_else(|| {
            owner.terminate_tree();
            panic!("test PowerShell did not exit");
        });
        assert_ne!(code, 0);
        drop(capture);
        let deadline = Instant::now() + Duration::from_secs(3);
        let evidence = loop {
            if let Ok(text) = std::fs::read_to_string(&path) {
                if text.contains("agent_gui_stderr_bytes") { break text; }
            }
            assert!(Instant::now() < deadline, "missing replay diagnostic");
            std::thread::sleep(Duration::from_millis(20));
        };
        std::fs::remove_file(path).expect("clean up test log");
        assert!(evidence.contains(&format!("agent_gui_stderr_parser {test_id}")));
        assert!(evidence.contains(&format!("agent_gui_ps_expected_expression {test_id}")));
        assert!(!evidence.contains("SYNTHETIC_PRIVATE_REPLAY_TEXT"));
    }
}


// The host pins and hashes the reviewed profile, unique templates and GUI components
// in this order. Reopen as the target account and hold all locks through execution.
pub(crate) fn verify_workspace(step: &crate::task::SubtaskSpec, gui: &std::path::Path) -> Option<Vec<std::fs::File>> {
    use crate::secret::Sha256;
    use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
    use std::path::Path;
    let expected = step.workspace_replay_digest.as_ref()?;
    let profile = Path::new(&step.profile_path);
    if expected.len() != 64 || !expected.bytes().all(|b| b.is_ascii_hexdigit()) ||
        step.profile_path.contains('%') || !profile.is_absolute() ||
        !matches!(profile.components().next(), Some(std::path::Component::Prefix(p)) if matches!(p.kind(), std::path::Prefix::Disk(_))) ||
        !profile.extension()?.eq_ignore_ascii_case("json") { return None; }
    let mut pins = Vec::new();
    let mut total = 0u64;
    let mut combined = Sha256::new();
    let mut pin = |path: &Path, limit: u64| -> Option<Vec<u8>> {
        for part in path.ancestors() {
            if std::fs::symlink_metadata(part).ok()?.file_attributes() & 0x400 != 0 { return None; }
        }
        let mut file = std::fs::OpenOptions::new().read(true).share_mode(1).open(path).ok()?;
        let size = file.metadata().ok()?.len();
        if size == 0 || size > limit || size > 32 * 1024 * 1024 - total { return None; }
        total += size;
        let mut data = vec![0; size as usize];
        file.read_exact(&mut data).ok()?;
        let mut hash = Sha256::new();
        hash.update(&data);
        combined.update(&hash.finalize());
        pins.push(file);
        Some(data)
    };
    let data = pin(profile, 512 * 1024)?;
    let json: serde_json::Value = serde_json::from_slice(data.strip_prefix(&[239,187,191]).unwrap_or(&data)).ok()?;
    if step.locator == "template" {
        let mut seen = std::collections::HashSet::new();
        for item in json.get("steps")?.as_array()? {
            let leaf = item.get("imageFile")?.as_str()?;
            if leaf.contains(['/', '\\', ':']) || !leaf.to_ascii_lowercase().ends_with(".png") { return None; }
            if seen.insert(leaf.to_lowercase()) { pin(&profile.parent()?.join(leaf), 8 * 1024 * 1024)?; }
        }
    }
    for name in ["GuiReplay.ps1", "GuiLocatorMath.cs", "GuiTemplateMatch.cs"] {
        pin(&gui.join(name), 1024 * 1024)?;
    }
    let actual: String = combined.finalize().iter().map(|b| format!("{b:02X}")).collect();
    (&actual == expected).then_some(pins)
}
