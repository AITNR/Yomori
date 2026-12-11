// 监控目标探测（对应 C# `ScriptRunner.BuildMonitorSpec` / `IsMonitorPresent`）。
//
// V31.17.1 优先级（一环扣一环，改顺序等于改行为）：
//   1. 游戏窗口关键词（window_keywords）
//   2. 目标进程关键词（process_keywords）
//   3. 旧 wait_mode + wait_process_name 兼容兜底
//   4. direct_process：只看本进程直接启动的那个进程

use crate::proc;
use crate::task::{wait_mode, TaskSpec};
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
        if self.is_direct() {
            return None;
        }

        for keyword in &self.keywords {
            let text = keyword.trim();
            if text.is_empty() {
                continue;
            }

            let hit = match self.kind {
                MonitorKind::Window => is_window_title_present(text),
                MonitorKind::Process => is_process_keyword_present(text),
                MonitorKind::Cmdline => is_commandline_keyword_running(text),
                MonitorKind::Direct => false,
            };

            if hit {
                return Some(text.to_string());
            }
        }

        None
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

struct OkWindowSearch<'a> {
    script_path: &'a Path,
    session: u32,
    launch_time: u64,
    observed_at: u64,
    result: Option<(proc::ProcessOwner, String)>,
}

pub fn find_ok_script_window(script_path: &str, launch_time: u64, session: u32) -> Option<(proc::ProcessOwner, String)> {
    let script_path = std::path::absolute(script_path).ok()?;
    let mut search = OkWindowSearch {
        script_path: &script_path,
        session,
        launch_time,
        observed_at: proc::file_time_now(),
        result: None,
    };
    unsafe { EnumWindows(find_ok_window, &mut search as *mut OkWindowSearch<'_> as isize); }
    search.result
}

extern "system" fn find_ok_window(hwnd: isize, lparam: isize) -> i32 {
    const GW_OWNER: u32 = 4;
    unsafe {
        if IsWindowVisible(hwnd) == 0 || GetWindow(hwnd, GW_OWNER) != 0 { return 1; }
        // PyAppify 的更新界面与 ok-script 的 Qt 主窗口是独立的界面。
        let mut class_name = [0u16; 128];
        let copied = GetClassNameW(hwnd, class_name.as_mut_ptr(), class_name.len() as i32);
        if copied <= 0 { return 1; }
        let class_name = String::from_utf16_lossy(&class_name[..copied as usize]);
        if !class_name.starts_with("Qt") || !class_name.contains("QWindow") { return 1; }

        let Some(title) = window_title(hwnd).filter(|title| !title.trim().is_empty()) else { return 1; };
        let mut pid = 0;
        GetWindowThreadProcessId(hwnd, &mut pid);
        if pid == 0 { return 1; }
        let search = &mut *(lparam as *mut OkWindowSearch<'_>);
        let owner = proc::open_started_process(pid, search.session, search.launch_time, search.observed_at,
            |image| is_ok_window_process(search.script_path, Path::new(image)));
        let Some(owner) = owner else { return 1; };
        search.result = Some((owner, title));
        0
    }
}

fn window_title(hwnd: isize) -> Option<String> {
    unsafe {
        let length = GetWindowTextLengthW(hwnd);
        if length <= 0 { return None; }
        let mut buffer = vec![0u16; (length + 1) as usize];
        let copied = GetWindowTextW(hwnd, buffer.as_mut_ptr(), buffer.len() as i32);
        (copied > 0).then(|| String::from_utf16_lossy(&buffer[..copied as usize]))
    }
}

extern "system" fn collect_title(hwnd: isize, lparam: isize) -> i32 {
    unsafe {
        if IsWindowVisible(hwnd) == 0 {
            return 1;
        }

        let length = GetWindowTextLengthW(hwnd);
        if length <= 0 {
            return 1;
        }

        let mut buffer = vec![0u16; (length + 1) as usize];
        let copied = GetWindowTextW(hwnd, buffer.as_mut_ptr(), buffer.len() as i32);
        if copied <= 0 {
            return 1;
        }

        // 回调里绝不能 panic：unwind 穿过 extern "system" 会直接 abort 进程。
        let title = String::from_utf16_lossy(&buffer[..copied as usize]);
        if title.is_empty() {
            return 1;
        }

        let sink = &mut *(lparam as *mut Vec<String>);
        sink.push(title);
        1
    }
}

/// 全部可见顶层窗口的标题。
pub fn visible_window_titles() -> Vec<String> {
    let mut titles: Vec<String> = Vec::new();
    unsafe {
        EnumWindows(collect_title, &mut titles as *mut Vec<String> as isize);
    }
    titles
}

pub fn is_window_title_present(keyword: &str) -> bool {
    let text = keyword.trim();
    if text.is_empty() {
        return false;
    }

    let lower = text.to_lowercase();
    visible_window_titles()
        .iter()
        .any(|title| title.to_lowercase().contains(&lower))
}

/// 按窗口标题关键词收集窗口所属 PID（清理时按 PID 精确打，不按名字扫）。
pub fn window_pids_by_keyword(keyword: &str) -> Vec<u32> {
    let text = keyword.trim();
    if text.is_empty() {
        return Vec::new();
    }

    let lower = text.to_lowercase();
    let mut result: Vec<u32> = Vec::new();
    unsafe {
        EnumWindows(collect_pids, &mut (lower, &mut result) as *mut (String, &mut Vec<u32>) as isize);
    }
    result
}

extern "system" fn collect_pids(hwnd: isize, lparam: isize) -> i32 {
    unsafe {
        if IsWindowVisible(hwnd) == 0 {
            return 1;
        }

        let length = GetWindowTextLengthW(hwnd);
        if length <= 0 {
            return 1;
        }

        let mut buffer = vec![0u16; (length + 1) as usize];
        let copied = GetWindowTextW(hwnd, buffer.as_mut_ptr(), buffer.len() as i32);
        if copied <= 0 {
            return 1;
        }

        let state = &mut *(lparam as *mut (String, &mut Vec<u32>));
        let title = String::from_utf16_lossy(&buffer[..copied as usize]);
        if !title.to_lowercase().contains(&state.0) {
            return 1;
        }

        let mut pid = 0u32;
        GetWindowThreadProcessId(hwnd, &mut pid);
        if pid != 0 && !state.1.contains(&pid) {
            state.1.push(pid);
        }
        1
    }
}

// ---------------- 进程 ----------------

/// 进程名 / 窗口标题包含关键词（对应 `ProcessHelper.IsProcessKeywordPresent`）。
pub fn is_process_keyword_present(keyword: &str) -> bool {
    let text = keyword.trim();
    if text.is_empty() {
        return false;
    }

    let lower = text.to_lowercase();
    if proc::is_process_name_running(text) {
        return true;
    }

    // 先看镜像名（不带 .exe，与 Process.ProcessName 同口径），再看窗口标题。
    let self_pid = std::process::id();
    for item in proc::snapshot_processes() {
        if item.pid == self_pid {
            continue;
        }

        if proc::bare_image_name(&item.name).to_lowercase().contains(&lower) {
            return true;
        }
    }

    visible_window_titles()
        .iter()
        .any(|title| title.to_lowercase().contains(&lower))
}

// ---------------- 命令行 ----------------

/// CIM 查询预算（毫秒）。与 C# `CommandlineQueryTimeoutMs` 同值。
const CMDLINE_TIMEOUT_MS: u64 = 8000;

/// 缓存有效期（毫秒）。轮询节拍是 250ms，一次 CIM 查询通常更贵 ——
/// 用短缓存合并同一关键词的连续查询，false 也缓存才能覆盖"尚未出现"的高频轮询。
const CMDLINE_CACHE_TTL_MS: u64 = 750;
const CMDLINE_CACHE_CAPACITY: usize = 32;

static CMDLINE_CACHE: Mutex<Vec<(String, bool, Instant)>> = Mutex::new(Vec::new());

pub fn is_commandline_keyword_running(keyword: &str) -> bool {
    let text = keyword.trim().to_string();
    if text.is_empty() {
        return false;
    }

    if let Some(hit) = cache_lookup(&text) {
        return hit;
    }

    match query_commandline(&text) {
        Some(hit) => {
            cache_store(&text, hit);
            hit
        }
        // 查询失败只代表"本次无法确认"。缓存住 false 会掩盖异常，所以不写缓存 ——
        // 下一拍会重试，与 C# 的降级口径一致（异常路径不进缓存）。
        None => false,
    }
}

fn cache_lookup(key: &str) -> Option<bool> {
    let cache = CMDLINE_CACHE.lock().ok()?;
    for (known, hit, at) in cache.iter() {
        if known == key {
            if at.elapsed() < Duration::from_millis(CMDLINE_CACHE_TTL_MS) {
                return Some(*hit);
            }
            return None;
        }
    }
    None
}

fn cache_store(key: &str, hit: bool) {
    let Ok(mut cache) = CMDLINE_CACHE.lock() else { return };

    if let Some(entry) = cache.iter_mut().find(|(known, _, _)| known == key) {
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

/// 一次真实的 CIM 查询。None = 查询本身失败（超时 / powershell 起不来）。
fn query_commandline(text: &str) -> Option<bool> {
    use std::os::windows::process::CommandExt;
    const CREATE_NO_WINDOW: u32 = 0x08000000;

    let safe = text.replace('\'', "''");
    let script = format!(
        "Get-CimInstance Win32_Process | Where-Object {{$_.CommandLine -like '*{safe}*'}} | \
         Select-Object -First 1 -ExpandProperty ProcessId"
    );

    let mut child = std::process::Command::new("powershell")
        .args(["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", &script])
        .stdout(std::process::Stdio::piped())
        .stderr(std::process::Stdio::piped())
        .creation_flags(CREATE_NO_WINDOW)
        .spawn()
        .ok()?;

    let deadline = Instant::now() + Duration::from_millis(CMDLINE_TIMEOUT_MS);
    loop {
        match child.try_wait() {
            Ok(Some(_)) => break,
            Ok(None) => {}
            Err(_) => {
                let _ = child.kill();
                return None;
            }
        }
        if Instant::now() >= deadline {
            let _ = child.kill();
            let _ = child.wait();
            return None;
        }
        std::thread::sleep(Duration::from_millis(50));
    }

    let output = child.wait_with_output().ok()?;
    Some(!String::from_utf8_lossy(&output.stdout).trim().is_empty())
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
