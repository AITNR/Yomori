// 监控目标探测（对应 C# `ScriptRunner.BuildMonitorSpec` / `IsMonitorPresent`）。
//
// V31.17.1 优先级（一环扣一环，改顺序等于改行为）：
//   1. 游戏窗口关键词（window_keywords）
//   2. 目标进程关键词（process_keywords）
//   3. 旧 wait_mode + wait_process_name 兼容兜底
//   4. direct_process：只看本进程直接启动的那个进程

use crate::proc;
use crate::task::{wait_mode, TaskSpec};
use std::io::Read;
use std::os::windows::io::AsRawHandle;
use std::path::Path;
use std::sync::Mutex;
use std::time::{Duration, Instant};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MonitorKind {
    Direct,
    Process,
    Window,
    Cmdline,
}

pub(crate) fn confirmed_absence(since: &mut Option<f64>, present: bool, complete: bool, now: f64, grace: f64) -> bool {
    if present || !complete {
        *since = None;
        return false;
    }
    now - *since.get_or_insert(now) >= grace
}

#[derive(Debug, Clone)]
pub struct MonitorSpec {
    pub kind: MonitorKind,
    pub label: &'static str,
    pub keywords: Vec<String>,
    pub source: &'static str,
}

impl MonitorSpec {
    fn direct() -> Self {
        Self { kind: MonitorKind::Direct, label: "直接启动进程", keywords: Vec::new(), source: "direct_process" }
    }

    pub fn is_direct(&self) -> bool { self.kind == MonitorKind::Direct }

    pub fn describe(&self) -> String {
        let keywords: Vec<&str> = self
            .keywords
            .iter()
            .map(|item| item.trim())
            .filter(|item| !item.is_empty())
            .collect();
        if keywords.is_empty() {
            self.label.to_string()
        } else {
            format!("{}：{}", self.label, keywords.join(", "))
        }
    }

    /// 命中即返回那个关键词。没命中返回 None。
    ///
    /// 关键词按配置顺序试，命中即停 —— 与 C# 一致：拿到第一个命中项就够写日志了。
    pub fn present(&self) -> Option<String> {
        self.observe(|_| {}, &mut |_| {}, || (proc::snapshot_processes(), true)).0
    }

    pub(crate) fn observe(&self, mut report: impl FnMut(CommandlineFailure), window_report: &mut impl FnMut(proc::ProcessFailure),
        make_snapshot: impl FnOnce() -> (Vec<proc::SnapshotEntry>, bool)) -> (Option<String>, bool) {
        if self.is_direct() {
            return (None, true);
        }

        let snapshot = std::cell::LazyCell::new(make_snapshot);
        let titles = std::cell::LazyCell::new(|| collect_window_titles(window_report));
        let mut complete = true;
        for keyword in &self.keywords {
            let text = keyword.trim();
            if text.is_empty() {
                continue;
            }

            let hit = match self.kind {
                MonitorKind::Window => {
                    complete &= titles.1;
                    title_matches(text, &titles.0)
                }
                MonitorKind::Process => {
                    let (entries, snapshot_complete) = &*snapshot;
                    let hit = process_keyword_present(text, entries);
                    if !hit { complete &= *snapshot_complete && titles.1; }
                    hit || title_matches(text, &titles.0)
                }
                MonitorKind::Cmdline => commandline_keyword_running(text, &mut report).unwrap_or_else(|_| {
                    complete = false;
                    false
                }),
                MonitorKind::Direct => false,
            };

            if hit {
                return (Some(text.to_string()), complete);
            }
        }

        (None, complete)
    }
}

/// 目标类型由关键词字段推导，**不是**配置里直接写的。
pub fn build(task: &TaskSpec) -> MonitorSpec {
    if task.uses_script_exit_cleanup() { return MonitorSpec::direct(); }

    if task.uses_ok_window_monitor() {
        return MonitorSpec {
            kind: MonitorKind::Window,
            label: "OK 脚本主窗口",
            keywords: vec!["ok".to_string()],
            source: "window_process_keyword",
        };
    }

    let window_keywords = task.window_keywords.clone();
    let process_keywords = task.process_keywords.clone();
    let legacy = task.wait_process_name.trim().to_string();
    let mode = wait_mode::normalize(&task.wait_mode);

    if !window_keywords.is_empty() {
        return MonitorSpec {
            kind: MonitorKind::Window,
            label: "游戏窗口关键词",
            keywords: window_keywords,
            source: "window_keywords",
        };
    }

    if !process_keywords.is_empty() {
        return MonitorSpec {
            kind: MonitorKind::Process,
            label: "目标进程关键词",
            keywords: process_keywords,
            source: "process_keywords",
        };
    }

    if mode == wait_mode::WINDOW_TITLE && !legacy.is_empty() {
        return MonitorSpec {
            kind: MonitorKind::Window,
            label: "窗口标题关键词",
            keywords: vec![legacy],
            source: "legacy_wait_mode",
        };
    }

    if mode == wait_mode::CMDLINE_KEYWORD && !legacy.is_empty() {
        return MonitorSpec {
            kind: MonitorKind::Cmdline,
            label: "命令行关键词",
            keywords: vec![legacy],
            source: "legacy_wait_mode",
        };
    }

    if mode == wait_mode::PROCESS_NAME && !legacy.is_empty() {
        return MonitorSpec {
            kind: MonitorKind::Process,
            label: "目标进程关键词",
            keywords: vec![legacy],
            source: "legacy_wait_mode",
        };
    }

    MonitorSpec::direct()
}

// ---------------- 窗口 ----------------

#[link(name = "user32")]
unsafe extern "system" {
    fn EnumWindows(callback: extern "system" fn(isize, isize) -> i32, lparam: isize) -> i32;
    fn IsWindowVisible(hwnd: isize) -> i32;
    fn GetWindowTextLengthW(hwnd: isize) -> i32;
    fn GetWindowTextW(hwnd: isize, buffer: *mut u16, max_count: i32) -> i32;
    fn GetWindowThreadProcessId(hwnd: isize, pid: *mut u32) -> u32;
    fn GetClassNameW(hwnd: isize, buffer: *mut u16, max_count: i32) -> i32;
    fn GetWindow(hwnd: isize, command: u32) -> isize;
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetLastError() -> u32;
    fn SetLastError(code: u32);
}

struct WindowVisitor<'a> {
    visit: &'a mut dyn FnMut(isize) -> bool,
    stopped: bool,
}

extern "system" fn visit_window(hwnd: isize, lparam: isize) -> i32 {
    let state = unsafe { &mut *(lparam as *mut WindowVisitor<'_>) };
    state.stopped = !(state.visit)(hwnd);
    i32::from(!state.stopped)
}

fn enumerate_windows(mut visit: impl FnMut(isize) -> bool) -> Result<(), i32> {
    let mut state = WindowVisitor { visit: &mut visit, stopped: false };
    unsafe {
        SetLastError(0);
        let enumerated = EnumWindows(visit_window, &mut state as *mut WindowVisitor<'_> as isize);
        let code = GetLastError();
        window_enumeration_result(enumerated != 0, state.stopped, code)
    }
}

fn window_enumeration_result(enumerated: bool, stopped: bool, code: u32) -> Result<(), i32> {
    if enumerated || stopped { Ok(()) } else { Err(code as i32) }
}

fn is_ok_window_process(script_path: &Path, image_path: &Path) -> bool {
    let Some(name) = script_path.file_stem().and_then(|name| name.to_str()) else { return false; };
    let Some(directory) = script_path.parent() else { return false; };
    if !name.to_ascii_lowercase().starts_with("ok") { return false; }

    let equal_path = |left: &Path, right: &Path| left.to_string_lossy().to_lowercase() == right.to_string_lossy().to_lowercase();
    if script_path.extension().and_then(|value| value.to_str()).is_some_and(|value| value.eq_ignore_ascii_case("exe"))
        && equal_path(script_path, image_path) {
        return true;
    }
    if equal_path(&directory.join("ok.exe"), image_path) { return true; }

    let Some(image_name) = image_path.file_name().and_then(|value| value.to_str()) else { return false; };
    if !image_name.eq_ignore_ascii_case("pythonw.exe") && !image_name.eq_ignore_ascii_case("python.exe") { return false; }
    let python_directory = directory.join("data").join("apps").join(name).join("python");
    image_path.parent().is_some_and(|parent| equal_path(parent, &python_directory))
}

pub(crate) fn find_ok_script_window(script_path: &str, launch_time: u64, session: u32, known_pid: Option<u32>,
    report: &mut impl FnMut(proc::ProcessFailure)) -> (Option<(proc::ProcessOwner, String)>, bool) {
    const GW_OWNER: u32 = 4;
    let script_path = match std::path::absolute(script_path) {
        Ok(path) => path,
        Err(error) => {
            report(proc::ProcessFailure { event: "agent_window_ok_path", pid: 0, code: error.raw_os_error().unwrap_or(-1) });
            return (None, false);
        }
    };
    let observed_at = proc::file_time_now();
    let mut found = None;
    let mut complete = true;
    let enumerated = enumerate_windows(|hwnd| unsafe {
        if IsWindowVisible(hwnd) == 0 || GetWindow(hwnd, GW_OWNER) != 0 { return true; }
        // PyAppify 的更新界面与 ok-script 的 Qt 主窗口是独立的界面。
        let mut class_name = [0u16; 128];
        SetLastError(0);
        let copied = GetClassNameW(hwnd, class_name.as_mut_ptr(), class_name.len() as i32);
        if copied <= 0 {
            let code = GetLastError();
            if code != 1400 && known_pid.is_some() && window_pid(hwnd, report) == known_pid { complete = false; }
            report_window_error("agent_window_class", code, report);
            return true;
        }
        let class_name = String::from_utf16_lossy(&class_name[..copied as usize]);
        if !class_name.starts_with("Qt") || !class_name.contains("QWindow") { return true; }

        let Some(pid) = window_pid(hwnd, report) else { return true; };
        let Some(title) = window_title(hwnd, &mut |mut error| {
            error.pid = pid;
            if known_pid == Some(pid) { complete = false; }
            report(error);
        }).filter(|title| !title.trim().is_empty()) else { return true; };
        let owner = proc::open_started_process(pid, session, launch_time, observed_at,
            |image| is_ok_window_process(&script_path, Path::new(image)), &mut |error| {
                if known_pid == Some(pid) { complete = false; }
                report(error);
            });
        let Some(owner) = owner else { return true; };
        found = Some((owner, title));
        false
    });
    if let Err(code) = enumerated {
        report(proc::ProcessFailure { event: "agent_window_enum_ok", pid: 0, code });
        complete = false;
    }
    (found, complete)
}

fn window_title(hwnd: isize, report: &mut impl FnMut(proc::ProcessFailure)) -> Option<String> {
    unsafe {
        SetLastError(0);
        let length = GetWindowTextLengthW(hwnd);
        if length <= 0 {
            let code = GetLastError();
            if code != 0 { report_window_error("agent_window_title_length", code, report); }
            return None;
        }
        let mut buffer = vec![0u16; (length + 1) as usize];
        SetLastError(0);
        let copied = GetWindowTextW(hwnd, buffer.as_mut_ptr(), buffer.len() as i32);
        if copied > 0 { return Some(String::from_utf16_lossy(&buffer[..copied as usize])); }
        let code = GetLastError();
        if code != 0 { report_window_error("agent_window_title_read", code, report); }
        None
    }
}

fn report_window_error(event: &'static str, code: u32, report: &mut impl FnMut(proc::ProcessFailure)) {
    // An enumerated window may close before its title or owner is queried.
    if code != 1400 {
        report(proc::ProcessFailure { event, pid: 0, code: code as i32 });
    }
}

fn window_pid(hwnd: isize, report: &mut impl FnMut(proc::ProcessFailure)) -> Option<u32> {
    unsafe {
        let mut pid = 0;
        SetLastError(0);
        if GetWindowThreadProcessId(hwnd, &mut pid) != 0 { return Some(pid); }
        report_window_error("agent_window_owner", GetLastError(), report);
        None
    }
}

fn collect_window_titles(report: &mut impl FnMut(proc::ProcessFailure)) -> (Vec<String>, bool) {
    let mut titles = Vec::new();
    let mut complete = true;
    let enumerated = enumerate_windows(|hwnd| {
        if unsafe { IsWindowVisible(hwnd) } != 0 {
            if let Some(title) = window_title(hwnd, &mut |error| { complete = false; report(error); }) {
                titles.push(title);
            }
        }
        true
    });
    if let Err(code) = enumerated {
        report(proc::ProcessFailure { event: "agent_window_enum_titles", pid: 0, code });
        complete = false;
    }
    (titles, complete)
}

/// 全部可见顶层窗口的标题。
pub fn visible_window_titles() -> Vec<String> {
    collect_window_titles(&mut |_| {}).0
}

pub fn is_window_title_present(keyword: &str) -> bool {
    let text = keyword.trim();
    !text.is_empty() && title_matches(text, &visible_window_titles())
}

// Never read titles from another process or add a match to cleanup candidates.
pub(crate) fn workspace_title(pid: u32, keyword: &str, report: &mut impl FnMut(proc::ProcessFailure)) -> (bool, bool) {
    let needle = keyword.to_lowercase();
    let mut matched = false;
    let mut complete = true;
    let mut record = |failure| { complete = false; report(failure); };
    let result = enumerate_windows(|hwnd| {
        if unsafe { IsWindowVisible(hwnd) } == 0 || window_pid(hwnd, &mut record) != Some(pid) { return true; }
        if window_title(hwnd, &mut record).is_some_and(|title| title.to_lowercase().contains(&needle)) &&
            window_pid(hwnd, &mut record) == Some(pid) { matched = true; return false; }
        true
    });
    if let Err(code) = result { record(proc::ProcessFailure { event: "agent_window_enum_workspace", pid, code }); }
    (matched, complete)
}

fn title_matches(text: &str, titles: &[String]) -> bool {
    let lower = text.to_lowercase();
    titles.iter().any(|title| title.to_lowercase().contains(&lower))
}

/// 按窗口标题关键词收集窗口所属 PID（清理时按 PID 精确打，不按名字扫）。
pub(crate) fn window_pids_by_keyword(keyword: &str, report: &mut impl FnMut(proc::ProcessFailure)) -> (Vec<u32>, bool) {
    let text = keyword.trim();
    if text.is_empty() { return (Vec::new(), true); }

    let lower = text.to_lowercase();
    let mut result: Vec<u32> = Vec::new();
    let mut complete = true;
    let mut record = |error| { complete = false; report(error); };
    let enumerated = enumerate_windows(|hwnd| {
        if unsafe { IsWindowVisible(hwnd) } == 0 { return true; }
        if let Some(title) = window_title(hwnd, &mut record) {
            if title.to_lowercase().contains(&lower) {
                if let Some(pid) = window_pid(hwnd, &mut record) {
                    if !result.contains(&pid) { result.push(pid); }
                }
            }
        }
        true
    });
    if let Err(code) = enumerated {
        record(proc::ProcessFailure { event: "agent_window_enum_cleanup", pid: 0, code });
    }
    (result, complete)
}

// ---------------- 进程 ----------------

/// 进程名 / 窗口标题包含关键词（对应 `ProcessHelper.IsProcessKeywordPresent`）。
pub fn is_process_keyword_present(keyword: &str) -> bool {
    let text = keyword.trim();
    !text.is_empty() && (process_keyword_present(text, &proc::snapshot_processes()) || is_window_title_present(text))
}

fn process_keyword_present(keyword: &str, snapshot: &[proc::SnapshotEntry]) -> bool {
    let text = keyword.trim();
    if text.is_empty() {
        return false;
    }

    let lower = text.to_lowercase();
    let exact = proc::bare_image_name(text);
    if !exact.is_empty() && snapshot.iter().any(|item| proc::bare_image_name(&item.name).eq_ignore_ascii_case(&exact)) {
        return true;
    }

    // 先看镜像名（不带 .exe，与 Process.ProcessName 同口径），再看窗口标题。
    let self_pid = std::process::id();
    for item in snapshot {
        if item.pid == self_pid {
            continue;
        }

        if proc::bare_image_name(&item.name).to_lowercase().contains(&lower) {
            return true;
        }
    }

    false
}

// ---------------- 命令行 ----------------

/// CIM 查询预算（毫秒）。与 C# `CommandlineQueryTimeoutMs` 同值。
const CMDLINE_TIMEOUT_MS: u64 = 8000;

/// 缓存有效期（毫秒）。轮询节拍是 250ms，一次 CIM 查询通常更贵 ——
/// 用短缓存合并同一关键词的连续查询，false 也缓存才能覆盖"尚未出现"的高频轮询。
const CMDLINE_CACHE_TTL_MS: u64 = 750;
const CMDLINE_CACHE_CAPACITY: usize = 32;
const CMDLINE_OUTPUT_LIMIT: usize = 128;
const CMDLINE_QUERY_SCRIPT: &str = r#"
$ProgressPreference = 'SilentlyContinue'
try {
    $pattern = '*' + $env:YOMORI_CIM_PATTERN + '*'
    $found = Get-CimInstance Win32_Process -ErrorAction Stop |
        Where-Object { $_.ProcessId -ne $PID -and $_.CommandLine -like $pattern } |
        Select-Object -First 1 -ExpandProperty ProcessId
    if ($null -eq $found) { [Console]::Out.WriteLine('absent') }
    else { [Console]::Out.WriteLine('hit') }
} catch {
    $errorCode = [int]$_.Exception.HResult
    $cimStatus = -1
    if ($_.Exception -is [Microsoft.Management.Infrastructure.CimException]) {
        $cimStatus = [int]$_.Exception.NativeErrorCode
    }
    [Console]::Out.WriteLine(('error:{0}:{1}' -f $errorCode, $cimStatus))
    exit 1
}
"#;

static ENCODED_CMDLINE_QUERY: std::sync::LazyLock<String> = std::sync::LazyLock::new(|| {
    let bytes: Vec<u8> = CMDLINE_QUERY_SCRIPT.encode_utf16().flat_map(u16::to_le_bytes).collect();
    crate::secret::base64_encode(&bytes)
});

type CommandlineResult = Result<bool, CommandlineFailure>;
static CMDLINE_CACHE: Mutex<Vec<(String, CommandlineResult, Instant)>> = Mutex::new(Vec::new());

pub fn is_commandline_keyword_running(keyword: &str) -> bool {
    commandline_keyword_running(keyword, &mut |_| {}).unwrap_or(false)
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub(crate) struct CommandlineFailure {
    pub stage: &'static str,
    pub code: i32,
}

impl CommandlineFailure {
    fn io(stage: &'static str, error: std::io::Error) -> Self {
        Self { stage, code: error.raw_os_error().unwrap_or(-1) }
    }
}

fn commandline_keyword_running(keyword: &str, report: &mut impl FnMut(CommandlineFailure)) -> Result<bool, CommandlineFailure> {
    let text = keyword.trim().to_string();
    if text.is_empty() {
        return Ok(false);
    }

    if let Some(hit) = cache_lookup(&text) {
        return hit;
    }

    let hit = query_commandline(&text, report).inspect_err(|&failure| report(failure));
    cache_store(&text, hit);
    hit
}

fn cache_lookup(key: &str) -> Option<CommandlineResult> {
    let cache = CMDLINE_CACHE.lock().unwrap_or_else(|poison| poison.into_inner());
    for (known, hit, at) in cache.iter() {
        if known.eq_ignore_ascii_case(key) {
            if at.elapsed() < Duration::from_millis(CMDLINE_CACHE_TTL_MS) {
                return Some(*hit);
            }
            return None;
        }
    }
    None
}

fn cache_store(key: &str, hit: CommandlineResult) {
    let mut cache = CMDLINE_CACHE.lock().unwrap_or_else(|poison| poison.into_inner());

    if let Some(entry) = cache.iter_mut().find(|(known, _, _)| known.eq_ignore_ascii_case(key)) {
        entry.1 = hit;
        entry.2 = Instant::now();
        return;
    }

    if cache.len() >= CMDLINE_CACHE_CAPACITY {
        // 淘汰最旧的一条：轮询用的关键词就那几个，不需要真正的 LRU。
        cache.remove(0);
    }
    cache.push((key.to_string(), hit, Instant::now()));
}

/// 一次真实的 CIM 查询。错误只带阶段和退出码或系统码。
fn query_commandline(text: &str, report: &mut impl FnMut(CommandlineFailure)) -> Result<bool, CommandlineFailure> {
    use std::os::windows::process::CommandExt;
    const CREATE_NO_WINDOW: u32 = 0x08000000;

    let shell = windows_powershell();
    let deadline = Instant::now() + Duration::from_millis(CMDLINE_TIMEOUT_MS);
    let mut child = std::process::Command::new(shell)
        .args(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", ENCODED_CMDLINE_QUERY.as_str()])
        .env("YOMORI_CIM_PATTERN", text)
        .stdin(std::process::Stdio::null())
        .stdout(std::process::Stdio::piped())
        .stderr(std::process::Stdio::piped())
        .creation_flags(CREATE_NO_WINDOW)
        .spawn()
        .map_err(|error| CommandlineFailure::io("spawn", error))?;

    let mut output = CommandlineOutput::default();
    let mut errors = CommandlineOutput::default();
    let result = read_commandline_child(&mut child, &mut output, &mut errors, deadline);
    if errors.count != 0 && !matches!(result, Ok(0)) {
        report(CommandlineFailure { stage: "stderr", code: errors.count.min(i32::MAX as usize) as i32 });
    }
    match result {
        Ok(exit_code) => parse_commandline_output(&output, errors.count, exit_code, report),
        Err(error) => {
            stop_commandline_child(&mut child, report);
            Err(error)
        }
    }
}

fn windows_powershell() -> std::path::PathBuf {
    std::path::PathBuf::from(std::env::var_os("SystemRoot").unwrap_or_else(|| r"C:\Windows".into()))
        .join(r"System32\WindowsPowerShell\v1.0\powershell.exe")
}

#[derive(Default)]
struct CommandlineOutput {
    prefix: Vec<u8>,
    count: usize,
}

impl CommandlineOutput {
    fn read_available(&mut self, pipe: &mut (impl AsRawHandle + Read), retain: usize) -> std::io::Result<bool> {
        let available = match crate::gui_replay::pending_pipe_bytes(pipe) {
            Ok(size) => size,
            Err(error) if matches!(error.raw_os_error(), Some(109 | 232 | 233)) => 0,
            Err(error) => return Err(error),
        };
        if available == 0 { return Ok(false); }
        let mut buffer = [0; 4096];
        let limit = available.min(buffer.len());
        let read = pipe.read(&mut buffer[..limit])?;
        self.count = self.count.saturating_add(read);
        self.prefix.extend_from_slice(&buffer[..read.min(retain - self.prefix.len())]);
        Ok(read != 0)
    }
}

fn read_commandline_child(child: &mut std::process::Child, output: &mut CommandlineOutput,
    errors: &mut CommandlineOutput, deadline: Instant) -> Result<i32, CommandlineFailure> {
    let (Some(mut stdout), Some(mut stderr)) = (child.stdout.take(), child.stderr.take()) else {
        return Err(CommandlineFailure { stage: "missing-pipe", code: 0 });
    };
    loop {
        let status = child.try_wait().map_err(|error| CommandlineFailure::io("wait", error))?;
        let out = output.read_available(&mut stdout, CMDLINE_OUTPUT_LIMIT)
            .map_err(|error| CommandlineFailure::io("read-output", error))?;
        let err = errors.read_available(&mut stderr, 0)
            .map_err(|error| CommandlineFailure::io("read-stderr", error))?;
        if let Some(exit) = status {
            // Read the bytes already queued even if another process inherited a pipe handle.
            if !out && !err { return Ok(exit.code().unwrap_or(-1)); }
        }
        if Instant::now() >= deadline {
            let stage = if status.is_some() { "drain-timeout" } else { "timeout" };
            return Err(CommandlineFailure { stage, code: CMDLINE_TIMEOUT_MS as i32 });
        }
        if !out && !err {
            std::thread::sleep(deadline.saturating_duration_since(Instant::now()).min(Duration::from_millis(25)));
        }
    }
}

fn parse_commandline_output(output: &CommandlineOutput, stderr_count: usize, exit_code: i32,
    report: &mut impl FnMut(CommandlineFailure)) -> Result<bool, CommandlineFailure> {
    let complete = output.count == output.prefix.len();
    let token = output.prefix.trim_ascii();
    if exit_code != 0 {
        if complete && exit_code == 1 {
            if let Some(fields) = token.strip_prefix(b"error:").and_then(|bytes| std::str::from_utf8(bytes).ok()) {
                if let Some((hresult, status)) = fields.split_once(':') {
                    if let (Ok(hresult), Ok(status)) = (hresult.parse::<i32>(), status.parse::<i32>()) {
                        report(CommandlineFailure { stage: "cim-hresult", code: hresult });
                        if status >= 0 { report(CommandlineFailure { stage: "cim-status", code: status }); }
                    }
                }
            }
        }
        return Err(CommandlineFailure { stage: "nonzero-exit", code: exit_code });
    }
    if stderr_count != 0 {
        return Err(CommandlineFailure { stage: "stderr", code: stderr_count.min(i32::MAX as usize) as i32 });
    }
    if complete {
        match token {
            b"hit" => return Ok(true),
            b"absent" => return Ok(false),
            _ => {},
        }
    }
    Err(CommandlineFailure { stage: "invalid-output", code: output.count.min(i32::MAX as usize) as i32 })
}

fn stop_commandline_child(child: &mut std::process::Child, report: &mut impl FnMut(CommandlineFailure)) {
    if matches!(child.try_wait(), Ok(Some(_))) { return; }
    if let Err(error) = child.kill() {
        report(CommandlineFailure::io("kill", error));
        return;
    }
    let deadline = Instant::now() + Duration::from_millis(500);
    loop {
        match child.try_wait() {
            Ok(Some(_)) => return,
            Ok(None) if Instant::now() < deadline => std::thread::sleep(Duration::from_millis(10)),
            Ok(None) => {
                report(CommandlineFailure { stage: "reap-timeout", code: 500 });
                return;
            }
            Err(error) => {
                report(CommandlineFailure::io("reap", error));
                return;
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn spec(json: &str) -> TaskSpec {
        let mut task: TaskSpec = serde_json::from_str(json).unwrap();
        task.sanitize(1);
        task
    }

    #[test]
    fn ok_window_monitor_is_scoped_to_the_selected_package() {
        let mut task = spec(r#"{"wait_mode":"window_title","window_process_keyword":"ok","window_keywords":["Other window"]}"#);
        assert_eq!(build(&task).source, "window_process_keyword");
        task.wait_mode = wait_mode::DIRECT_PROCESS.to_string();
        assert!(!task.uses_ok_window_monitor());

        let script = Path::new(r"C:\Scripts\ok-ww\ok-ww.exe");
        assert!(is_ok_window_process(script, Path::new(r"c:\Scripts\ok-ww\OK-WW.exe")));
        assert!(is_ok_window_process(script, Path::new(r"C:\Scripts\ok-ww\ok.exe")));
        assert!(is_ok_window_process(script, Path::new(r"C:\Scripts\ok-ww\data\apps\ok-ww\python\pythonw.exe")));
        assert!(is_ok_window_process(Path::new(r"C:\Scripts\ok-ap\ok-ap.cmd"),
            Path::new(r"C:\Scripts\ok-ap\data\apps\ok-ap\python\pythonw.exe")));
        assert!(!is_ok_window_process(script, Path::new(r"C:\Scripts\old\ok-ww.exe")));
        assert!(!is_ok_window_process(script, Path::new(r"C:\Scripts\ok-ww\data\apps\ok-gi\python\pythonw.exe")));
        assert!(!is_ok_window_process(script, Path::new(r"C:\Scripts\ok-ww\updater.exe")));
    }

    #[test]
    fn window_keywords_win_over_everything() {
        let task = spec(r#"{"window_keywords":["原神"],"process_keywords":["YuanShen"],
                            "wait_mode":"process_name","wait_process_name":"别的.exe"}"#);
        let spec = build(&task);
        assert_eq!(spec.kind, MonitorKind::Window);
        assert_eq!(spec.source, "window_keywords");
        assert_eq!(spec.label, "游戏窗口关键词");
    }

    #[test]
    fn process_keywords_win_over_legacy() {
        let task = spec(r#"{"process_keywords":["a"],"wait_mode":"window_title","wait_process_name":"b"}"#);
        let spec = build(&task);
        assert_eq!(spec.kind, MonitorKind::Process);
        assert_eq!(spec.source, "process_keywords");
    }

    #[test]
    fn script_exit_cleanup_waits_for_script_even_with_preset_keywords() {
        let mut task = spec(r#"{"wait_mode":"direct_process","close_game_on_script_exit":true,
                                "window_keywords":["星穹铁道"],"process_keywords":["StarRail"]}"#);
        assert_eq!(build(&task).kind, MonitorKind::Direct);
        task.close_game_on_script_exit = false;
        assert_eq!(build(&task).kind, MonitorKind::Window);
        task.window_keywords.clear();
        assert_eq!(build(&task).kind, MonitorKind::Process);
    }

    #[test]
    fn legacy_modes_map_by_wait_mode() {
        assert_eq!(build(&spec(r#"{"wait_mode":"window_title","wait_process_name":"记事本"}"#)).kind,
            MonitorKind::Window);
        assert_eq!(build(&spec(r#"{"wait_mode":"process_name","wait_process_name":"notepad"}"#)).kind,
            MonitorKind::Process);
        assert_eq!(build(&spec(r#"{"wait_mode":"cmdline_keyword","wait_process_name":"--foo"}"#)).kind,
            MonitorKind::Cmdline);
        // 旧模式但没填关键词 → 回落直接进程
        assert_eq!(build(&spec(r#"{"wait_mode":"process_name","wait_process_name":""}"#)).kind,
            MonitorKind::Direct);
        assert_eq!(build(&spec(r#"{"wait_mode":"fire_and_continue"}"#)).kind, MonitorKind::Direct);
    }

    #[test]
    fn describe_matches_csharp_shape() {
        let window_spec = build(&spec(r#"{"process_keywords":["A.exe","B"]}"#));
        assert_eq!(window_spec.describe(), "目标进程关键词：A.exe, B");
        let direct = build(&spec("{}"));
        assert_eq!(direct.describe(), "直接启动进程");
        assert!(direct.present().is_none(), "直接进程模式没有监控目标");
    }

    #[test]
    fn visible_windows_include_self_host() {
        // 这个测试进程自己没有窗口，但桌面一定有可见窗口（哪怕是最小化的宿主）。
        // 只断言"枚举本身不崩且返回的是合法 UTF-8 文本"，不依赖具体机器装了什么。
        let titles = visible_window_titles();
        assert!(titles.iter().all(|title| !title.is_empty()));
    }

    #[test]
    fn process_keyword_matches_own_image() {
        // 拿本进程的镜像名当关键词，必须命中（走的是快照枚举这条路）。
        let self_name = std::env::current_exe()
            .ok()
            .and_then(|path| path.file_name().map(|name| name.to_string_lossy().to_string()))
            .expect("拿不到自身镜像名");
        let bare = proc::bare_image_name(&self_name);
        assert!(is_process_keyword_present(&self_name), "带扩展名要命中");
        assert!(is_process_keyword_present(&bare), "不带扩展名要命中");
        assert!(is_process_keyword_present(&bare.to_uppercase()), "忽略大小写");
    }

    #[test]
    fn window_keyword_of_nonexistent_title_misses() {
        assert!(!is_window_title_present("绝不会存在的窗口标题-x9f2"));
        assert!(!is_window_title_present("   "));
    }
}
    #[test]
    fn failed_window_observation_breaks_continuous_absence() {
        let mut since = None;
        assert!(!confirmed_absence(&mut since, false, true, 1.0, 15.0));
        assert!(!confirmed_absence(&mut since, false, false, 16.0, 15.0));
        assert_eq!(since, None);
        assert!(!confirmed_absence(&mut since, false, true, 17.0, 15.0));
        assert!(confirmed_absence(&mut since, false, true, 32.0, 15.0));
        assert!(!confirmed_absence(&mut since, true, true, 33.0, 15.0));
        assert_eq!(since, None);
    }

    #[test]
    fn intentional_window_enum_stop_preserves_success() {
        let mut visitor = WindowVisitor { visit: &mut |_| false, stopped: false };
        assert_eq!(visit_window(0, &mut visitor as *mut WindowVisitor<'_> as isize), 0);
        assert_eq!(window_enumeration_result(false, visitor.stopped, 0), Ok(()));
        assert_eq!(window_enumeration_result(false, false, 5), Err(5));
    }
    #[test]
    fn commandline_result_requires_a_complete_token_and_preserves_numeric_failures() {
        let make_output = |token: &[u8]| CommandlineOutput { prefix: token.to_vec(), count: token.len() };
        let mut reported = Vec::new();
        let mut report = |failure| reported.push(failure);
        assert_eq!(parse_commandline_output(&make_output(b"hit\r\n"), 0, 0, &mut report), Ok(true));
        assert_eq!(parse_commandline_output(&make_output(b"absent\r\n"), 0, 0, &mut report), Ok(false));
        assert_eq!(parse_commandline_output(&make_output(b"absent"), 12, 0, &mut report),
            Err(CommandlineFailure { stage: "stderr", code: 12 }));
        assert_eq!(parse_commandline_output(&CommandlineOutput { prefix: b"hit".to_vec(), count: 162 }, 0, 0, &mut report),
            Err(CommandlineFailure { stage: "invalid-output", code: 162 }));
        assert_eq!(parse_commandline_output(&make_output(b"error:-2146233088:6\n"), 0, 1, &mut report),
            Err(CommandlineFailure { stage: "nonzero-exit", code: 1 }));
        assert_eq!(reported, [
            CommandlineFailure { stage: "cim-hresult", code: -2146233088 },
            CommandlineFailure { stage: "cim-status", code: 6 },
        ]);
    }

    #[test]
    fn commandline_cache_retains_unresolved_results() {
        let key = "unit-probe-unresolved";
        let failure = Err(CommandlineFailure { stage: "timeout", code: 8000 });
        cache_store(key, failure);
        assert_eq!(cache_lookup("UNIT-PROBE-UNRESOLVED"), Some(failure));
        cache_store(key, Ok(false));
        assert_eq!(cache_lookup(key), Some(Ok(false)));
    }

    #[test]
    fn commandline_probe_drains_both_pipes_while_the_child_runs() {
        let mut child = std::process::Command::new(windows_powershell())
            .args(["-NoProfile", "-NonInteractive", "-Command",
                "[Console]::Error.Write(('x' * 131072)); [Console]::Out.WriteLine('absent')"])
            .stdout(std::process::Stdio::piped())
            .stderr(std::process::Stdio::piped())
            .spawn().expect("start the fixture PowerShell process");
        let mut stdout = CommandlineOutput::default();
        let mut stderr = CommandlineOutput::default();
        let result = read_commandline_child(&mut child, &mut stdout, &mut stderr, Instant::now() + Duration::from_secs(12));
        if result.is_err() { stop_commandline_child(&mut child, &mut |_| {}); }
        assert_eq!(result, Ok(0));
        assert_eq!(stdout.prefix.trim_ascii(), b"absent");
        assert_eq!(stderr.count, 131072);
        assert!(stderr.prefix.is_empty());
        assert_eq!(parse_commandline_output(&stdout, stderr.count, 0, &mut |_| {}),
            Err(CommandlineFailure { stage: "stderr", code: 131072 }));
    }
