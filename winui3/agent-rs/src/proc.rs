// 进程管理（P2）：启动 / 监控 / 整树终止。
//
// 五步终止不能信"托管 API 说成功"（2026-09-27 真机漏网事故）：
//   ① Toolhelp32 先拍快照记整棵树 → ② taskkill /T /F → ③ 复查① →
//   ④ 剩下的从叶子往根自己 TerminateProcess → ⑤ 复查② 才给结论。
// 后代一律按 PID 登记，不按名字（按名字会误伤 conhost）。

use std::collections::{HashSet, VecDeque};
use std::ffi::OsStr;
use std::os::windows::ffi::OsStrExt;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::os::windows::process::CommandExt;
use std::path::Path;
use std::process::{Child, Command, Stdio};
use std::time::{Duration, Instant};

const TH32CS_SNAPPROCESS: u32 = 0x00000002;
const INVALID_HANDLE: isize = -1;
const PROCESS_TERMINATE: u32 = 0x0001;
const PROCESS_QUERY_LIMITED_INFORMATION: u32 = 0x1000;
const SYNCHRONIZE: u32 = 0x00100000;
const CREATE_NO_WINDOW: u32 = 0x08000000;
const SEE_MASK_NOCLOSEPROCESS: u32 = 0x00000040;
const SW_SHOWNORMAL: i32 = 1;
const WAIT_OBJECT_0: u32 = 0;
const ERROR_CANCELLED: i32 = 1223;
const ERROR_ELEVATION_REQUIRED: i32 = 740;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SnapshotEntry {
    pub pid: u32,
    pub parent_pid: u32,
    pub name: String,
}

impl SnapshotEntry {
    pub fn display(&self) -> String {
        if self.name.is_empty() {
            format!("PID {}", self.pid)
        } else {
            format!("{}(PID {})", self.name, self.pid)
        }
    }
}

#[derive(Debug)]
pub struct TerminateResult {
    pub ok: bool,
    pub detail: String,
}

#[derive(Debug)]
pub enum StartError {
    /// 目标要求管理员权限（WinError 740），调用方必须写日志说明，不能静默失败。
    NeedElevation(String),
    Cancelled,
    Failed(String),
}

impl std::fmt::Display for StartError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            StartError::NeedElevation(text) => write!(f, "{text}"),
            StartError::Cancelled => write!(f, "用户取消了 UAC 管理员权限确认。"),
            StartError::Failed(text) => write!(f, "{text}"),
        }
    }
}

// ---------------- Toolhelp32 ----------------

// 对齐 Windows PROCESSENTRY32W（x64，sizeof = 568）：
// th32DefaultHeapID 是 ULONG_PTR，不是 DWORD；少了 dwFlags 会让 szExeFile 整体错位。
#[repr(C)]
struct ProcessEntry32W {
    dw_size: u32,
    cnt_usage: u32,
    th32_process_id: u32,
    th32_default_heap_id: usize,
    th32_module_id: u32,
    cnt_threads: u32,
    th32_parent_process_id: u32,
    pc_pri_class_base: i32,
    dw_flags: u32,
    sz_exe_file: [u16; 260],
}

impl Default for ProcessEntry32W {
    fn default() -> Self {
        Self {
            dw_size: 0,
            cnt_usage: 0,
            th32_process_id: 0,
            th32_default_heap_id: 0,
            th32_module_id: 0,
            cnt_threads: 0,
            th32_parent_process_id: 0,
            pc_pri_class_base: 0,
            dw_flags: 0,
            sz_exe_file: [0; 260],
        }
    }
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn CreateToolhelp32Snapshot(flags: u32, process_id: u32) -> isize;
    fn Process32FirstW(snapshot: isize, entry: *mut ProcessEntry32W) -> i32;
    fn Process32NextW(snapshot: isize, entry: *mut ProcessEntry32W) -> i32;
    fn CloseHandle(handle: isize) -> i32;
    fn OpenProcess(desired_access: u32, inherit_handle: i32, process_id: u32) -> isize;
    fn TerminateProcess(handle: isize, exit_code: u32) -> i32;
    fn WaitForSingleObject(handle: isize, milliseconds: u32) -> u32;
    fn GetExitCodeProcess(handle: isize, exit_code: *mut u32) -> i32;
    fn GetProcessId(handle: isize) -> u32;
    fn QueryFullProcessImageNameW(handle: isize, flags: u32, path: *mut u16, size: *mut u32) -> i32;
    fn GetSystemTimePreciseAsFileTime(time: *mut u64);
    fn GetProcessTimes(handle: isize, created: *mut u64, exited: *mut u64, kernel: *mut u64, user: *mut u64) -> i32;
}

pub fn file_time_now() -> u64 {
    let mut now = 0;
    unsafe { GetSystemTimePreciseAsFileTime(&mut now) };
    now
}

/// Keep the identity of a process from the snapshot alive, including its PID after exit.
pub fn pin_process(item: &SnapshotEntry, session: u32, launch_time: u64, observed_at: u64) -> Option<OwnedHandle> {
    let owned = open_timed_process(item.pid, session, launch_time, observed_at, PROCESS_QUERY_LIMITED_INFORMATION)?;
    matches_image(owned.as_raw_handle() as isize, &item.name)?.then_some(owned)
}

fn open_timed_process(pid: u32, session: u32, launch_time: u64, observed_at: u64, access: u32)
    -> Option<OwnedHandle> {
    if crate::wts::process_session_id(pid) != Some(session) { return None; }
    unsafe {
        let handle = OpenProcess(access, 0, pid);
        if handle == 0 { return None; }
        let owned = OwnedHandle::from_raw_handle(handle as _);
        let (mut created, mut exited, mut kernel, mut user) = (0, 0, 0, 0);
        if GetProcessTimes(handle, &mut created, &mut exited, &mut kernel, &mut user) == 0 ||
            !(launch_time..=observed_at).contains(&created) ||
            crate::wts::process_session_id(pid) != Some(session) {
            return None;
        }
        Some(owned)
    }
}

fn process_image(handle: isize) -> Option<String> {
    let mut path = [0u16; 32768];
    let mut size = path.len() as u32;
    if unsafe { QueryFullProcessImageNameW(handle, 0, path.as_mut_ptr(), &mut size) } == 0 { return None; }
    Some(String::from_utf16_lossy(&path[..size as usize]))
}

fn matches_image(handle: isize, expected: &str) -> Option<bool> {
    let image = process_image(handle)?;
    let name = Path::new(&image).file_name().and_then(OsStr::to_str)?;
    Some(name.to_lowercase() == expected.to_lowercase())
}

pub fn find_started_child(parent_pid: u32, image_path: &Path, launch_time: u64, session: u32) -> Option<ProcessOwner> {
    let image_path = std::path::absolute(image_path).ok()?;
    let name = image_path.file_name()?.to_str()?;
    let expected = image_path.to_str()?.to_lowercase();
    let snapshot = snapshot_processes();
    let observed_at = file_time_now();
    snapshot.iter().filter(|item| item.parent_pid == parent_pid && item.name.eq_ignore_ascii_case(name))
        .find_map(|item| open_started_process(item.pid, session, launch_time, observed_at,
            |image| image.to_lowercase() == expected))
}

pub fn open_started_process(pid: u32, session: u32, launch_time: u64, observed_at: u64,
    matches_image: impl FnOnce(&str) -> bool) -> Option<ProcessOwner> {
    let handle = open_timed_process(pid, session, launch_time, observed_at,
        PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE)?;
    let image = process_image(handle.as_raw_handle() as isize)?;
    matches_image(&image).then_some(ProcessOwner::Opened { pid, handle })
}

pub fn snapshot_processes() -> Vec<SnapshotEntry> {
    let mut result = Vec::new();
    unsafe {
        let snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if snapshot == 0 || snapshot == INVALID_HANDLE { return result; }

        let mut entry = ProcessEntry32W {
            dw_size: std::mem::size_of::<ProcessEntry32W>() as u32,
            ..Default::default()
        };
        if Process32FirstW(snapshot, &mut entry) == 0 {
            CloseHandle(snapshot);
            return result;
        }

        loop {
            if entry.th32_process_id > 0 {
                result.push(SnapshotEntry {
                    pid: entry.th32_process_id,
                    parent_pid: entry.th32_parent_process_id,
                    name: utf16_name(&entry.sz_exe_file),
                });
            }
            entry = ProcessEntry32W {
                dw_size: std::mem::size_of::<ProcessEntry32W>() as u32,
                ..Default::default()
            };
            if Process32NextW(snapshot, &mut entry) == 0 { break; }
        }
        CloseHandle(snapshot);
    }
    result
}

fn utf16_name(buffer: &[u16; 260]) -> String {
    let end = buffer.iter().position(|&c| c == 0).unwrap_or(buffer.len());
    String::from_utf16_lossy(&buffer[..end])
}

/// 全部后代（不含自己），父在前的 BFS 顺序。父进程死了子进程仍带原父 PID，照样能列。
pub fn descendants_of(pid: u32, snapshot: &[SnapshotEntry]) -> Vec<SnapshotEntry> {
    let mut result = Vec::new();
    if pid == 0 { return result; }

    let mut seen = HashSet::new();
    seen.insert(pid);
    let mut queue = VecDeque::new();
    queue.push_back(pid);

    while let Some(current) = queue.pop_front() {
        for item in snapshot {
            if item.parent_pid == current && seen.insert(item.pid) {
                result.push(item.clone());
                queue.push_back(item.pid);
            }
        }
    }
    result
}

/// 去掉 `.exe` 的镜像名。
///
/// ⚠️ 必须按**字符边界**切：镜像名里可以有中文（任务名会当镜像名用），
/// 按字节切 `[len-4..]` 会 panic（`is not a char boundary`）。
pub fn bare_image_name(name: &str) -> String {
    let text = name.trim();
    match text.len().checked_sub(4) {
        Some(cut) if text.is_char_boundary(cut) && text[cut..].eq_ignore_ascii_case(".exe") => {
            text[..cut].to_string()
        }
        _ => text.to_string(),
    }
}

/// 某个镜像名（可带 `.exe`）当前是否在跑。
///
/// 与 `ProcessHelper.IsProcessNameRunning` 同口径：**精确名比较**，不是包含匹配；
/// 枚举本身失败才回落外部命令 —— 这里用快照，快照空就说明确实拿不到。
pub fn is_process_name_running(image_name: &str) -> bool {
    let bare = bare_image_name(image_name);
    if bare.is_empty() {
        return false;
    }

    snapshot_processes()
        .iter()
        .any(|item| bare_image_name(&item.name).eq_ignore_ascii_case(&bare))
}

/// PID + 镜像名一致才算"还是原来那个进程"，防 PID 复用误判。
pub fn is_same_process_alive(pid: u32, image_name: Option<&str>) -> bool {
    if pid == 0 { return false; }
    let snapshot = snapshot_processes();
    match snapshot.iter().find(|item| item.pid == pid) {
        None => false,
        Some(item) => match image_name {
            None => true,
            Some(name) => {
                let bare = bare_image_name(name);
                bare.is_empty() || bare_image_name(&item.name).eq_ignore_ascii_case(&bare)
            }
        },
    }
}

// ---------------- 终止 ----------------

/// End only the matching process in this session, leaving its children alone.
pub fn terminate_game(item: &SnapshotEntry, session: u32) -> Result<bool, String> {
    if item.pid == std::process::id() || crate::wts::process_session_id(item.pid) != Some(session) {
        return Ok(false);
    }

    unsafe {
        let handle = OpenProcess(PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, 0, item.pid);
        if handle == 0 {
            let error = std::io::Error::last_os_error();
            if !is_same_process_alive(item.pid, Some(&item.name)) { return Ok(false); }
            return Err(error.to_string());
        }

        let result = (|| {
            let matches = matches_image(handle, &item.name)
                .ok_or_else(|| std::io::Error::last_os_error().to_string())?;
            if !matches ||
                crate::wts::process_session_id(item.pid) != Some(session) {
                return Ok(false);
            }
            if WaitForSingleObject(handle, 0) == WAIT_OBJECT_0 { return Ok(false); }
            if TerminateProcess(handle, 1) == 0 {
                return Err(std::io::Error::last_os_error().to_string());
            }
            if WaitForSingleObject(handle, 2000) != WAIT_OBJECT_0 {
                return Err("已请求结束，尚未确认退出".to_string());
            }
            Ok(true)
        })();
        CloseHandle(handle);
        result
    }
}

fn alive_targets(targets: &[SnapshotEntry]) -> Vec<SnapshotEntry> {
    targets.iter()
        .filter(|item| is_same_process_alive(item.pid, Some(&item.name)))
        .cloned()
        .collect()
}

fn kill_by_pid(pid: u32) -> Result<(), String> {
    unsafe {
        let handle = OpenProcess(PROCESS_TERMINATE, 0, pid);
        if handle == 0 || handle == INVALID_HANDLE {
            if !is_same_process_alive(pid, None) { return Ok(()); }
            return Err(format!("OpenProcess 失败，无法结束 PID {pid}"));
        }
        let ok = TerminateProcess(handle, 1);
        WaitForSingleObject(handle, 2000);
        CloseHandle(handle);
        if ok == 0 { Err(format!("TerminateProcess 失败：{}", std::io::Error::last_os_error())) } else { Ok(()) }
    }
}

fn taskkill_pids(pids: &[u32]) -> Result<(), String> {
    if pids.is_empty() { return Ok(()); }
    let mut command = Command::new("taskkill");
    for pid in pids {
        command.arg("/PID").arg(pid.to_string());
    }
    command.arg("/T").arg("/F")
        .stdout(Stdio::null()).stderr(Stdio::null())
        .creation_flags(CREATE_NO_WINDOW);
    match command.status() {
        Ok(status) if status.success() => Ok(()),
        Ok(status) => Err(format!("taskkill 退出码 {:?}", status.code())),
        Err(error) => Err(error.to_string()),
    }
}

/// 五步终止整棵树。结论只来自复查，不来自 taskkill 退出码。
pub fn terminate_process_tree(pid: u32) -> TerminateResult {
    if pid == 0 {
        return TerminateResult { ok: false, detail: "PID 无效".to_string() };
    }

    // ① 动手前拍快照，父子关系一动手就变
    let snapshot = snapshot_processes();
    let mut targets = descendants_of(pid, &snapshot);
    if let Some(root) = snapshot.iter().find(|item| item.pid == pid) {
        targets.insert(0, root.clone());
    }
    if targets.is_empty() {
        return TerminateResult { ok: true, detail: "进程已不存在".to_string() };
    }

    // ② taskkill 便宜，先让它试
    let via_taskkill = taskkill_pids(&[pid]);

    // ③ 复查①：不看退出码，看进程还在不在
    let remaining = alive_targets(&targets);
    if remaining.is_empty() {
        let how = match via_taskkill {
            Ok(_) => "taskkill 已结束整树".to_string(),
            Err(ref error) => format!("taskkill 报错但复查确认已无残留：{error}"),
        };
        return TerminateResult { ok: true, detail: describe_killed(&targets, &how) };
    }

    // ④ 从叶子往根：BFS 倒序就是最深优先，先断会自己重启的子进程
    let mut failures = Vec::new();
    for item in remaining.iter().rev() {
        if let Err(error) = kill_by_pid(item.pid) {
            failures.push(format!("{}：{error}", item.display()));
        }
    }

    // ⑤ 复查②：200ms 后再查一遍，结论必须是查出来的
    std::thread::sleep(Duration::from_millis(200));
    let still = alive_targets(&targets);
    if still.is_empty() {
        return TerminateResult { ok: true, detail: describe_killed(&targets, "逐层结束，复查无残留") };
    }

    let names: Vec<String> = still.iter().map(|item| item.display()).collect();
    let prefix = if failures.is_empty() { String::new() } else { format!("{}；", failures.join("；")) };
    TerminateResult {
        ok: false,
        detail: format!("{prefix}整树 {} 个进程中仍有 {} 个在运行：{}", targets.len(), still.len(), names.join("、")),
    }
}

fn describe_killed(targets: &[SnapshotEntry], how: &str) -> String {
    let mut names = Vec::new();
    for item in targets {
        let name = if item.name.is_empty() { format!("PID {}", item.pid) } else { item.name.clone() };
        if !names.contains(&name) { names.push(name); }
    }
    let list = if names.len() > 4 {
        format!("{} 等 {} 种", names[..4].join("、"), names.len())
    } else {
        names.join("、")
    };
    format!("整棵进程树 {} 个进程已结束（{list}）；{how}", targets.len())
}

// ---------------- 启动与监控 ----------------

#[repr(C)]
struct ShellExecuteInfoW {
    cb_size: u32,
    f_mask: u32,
    hwnd: isize,
    lp_verb: *const u16,
    lp_file: *const u16,
    lp_parameters: *const u16,
    lp_directory: *const u16,
    n_show: i32,
    h_inst_app: isize,
    lp_id_list: isize,
    lp_class: *const u16,
    h_key_class: isize,
    dw_hotkey: u32,
    unnamed: isize,
    h_process: isize,
}

#[link(name = "shell32")]
unsafe extern "system" {
    fn ShellExecuteExW(info: *mut ShellExecuteInfoW) -> i32;
}

fn wide(value: impl AsRef<OsStr>) -> Vec<u16> {
    value.as_ref().encode_wide().chain(std::iter::once(0)).collect()
}

pub fn start_elevated(file: &str, arguments: &str, working_directory: &str) -> Result<ProcessOwner, StartError> {
    let verb = wide("runas");
    let file_wide = wide(file);
    let args_wide = wide(arguments);
    let dir_wide = wide(working_directory);
    let mut info = ShellExecuteInfoW {
        cb_size: std::mem::size_of::<ShellExecuteInfoW>() as u32,
        f_mask: SEE_MASK_NOCLOSEPROCESS,
        hwnd: 0,
        lp_verb: verb.as_ptr(),
        lp_file: file_wide.as_ptr(),
        lp_parameters: args_wide.as_ptr(),
        lp_directory: dir_wide.as_ptr(),
        n_show: SW_SHOWNORMAL,
        h_inst_app: 0,
        lp_id_list: 0,
        lp_class: std::ptr::null(),
        h_key_class: 0,
        dw_hotkey: 0,
        unnamed: 0,
        h_process: 0,
    };

    unsafe {
        if ShellExecuteExW(&mut info) == 0 {
            let code = std::io::Error::last_os_error().raw_os_error().unwrap_or(0);
            return Err(if code == ERROR_CANCELLED {
                StartError::Cancelled
            } else {
                StartError::Failed(format!("ShellExecuteEx(runas) 失败：Win32 错误 {code}"))
            });
        }
        let pid = GetProcessId(info.h_process);
        if pid == 0 {
            CloseHandle(info.h_process);
            return Err(StartError::Failed("提权启动后拿不到 PID".to_string()));
        }
        Ok(ProcessOwner::Opened { pid, handle: OwnedHandle::from_raw_handle(info.h_process as _) })
    }
}

pub enum ProcessOwner {
    Child(Child),
    Opened { pid: u32, handle: OwnedHandle },
}

impl ProcessOwner {
    pub fn has_exited(&self) -> bool {
        let handle = match self {
            ProcessOwner::Child(child) => child.as_raw_handle() as isize,
            ProcessOwner::Opened { handle, .. } => handle.as_raw_handle() as isize,
        };
        unsafe { WaitForSingleObject(handle, 0) == WAIT_OBJECT_0 }
    }

    pub fn pid(&self) -> u32 {
        match self {
            ProcessOwner::Child(child) => child.id(),
            ProcessOwner::Opened { pid, .. } => *pid,
        }
    }

    /// None = 还在跑；Some(code) = 已退出。
    pub fn poll(&mut self) -> Option<i32> {
        match self {
            ProcessOwner::Child(child) => match child.try_wait() {
                Ok(Some(status)) => status.code().or(Some(-1)),
                Ok(None) => None,
                Err(_) => Some(-1),
            },
            ProcessOwner::Opened { handle, .. } => unsafe {
                let handle = handle.as_raw_handle() as isize;
                if WaitForSingleObject(handle, 0) != WAIT_OBJECT_0 { return None; }
                let mut code = 0u32;
                if GetExitCodeProcess(handle, &mut code) == 0 { Some(-1) } else { Some(code as i32) }
            },
        }
    }

    pub fn wait_timeout(&mut self, timeout: Duration) -> Option<i32> {
        let deadline = Instant::now() + timeout;
        loop {
            if let Some(code) = self.poll() { return Some(code); }
            if Instant::now() >= deadline { return None; }
            std::thread::sleep(Duration::from_millis(50));
        }
    }

    pub fn terminate_tree(&self) -> TerminateResult {
        terminate_process_tree(self.pid())
    }
}

/// 启动子进程。740（requireAdministrator）自动走 runas；用户取消要能看出来。
pub fn start_process(file: &str, arguments: &str, working_directory: &str) -> Result<ProcessOwner, StartError> {
    let mut command = Command::new(file);
    if file.eq_ignore_ascii_case("cmd.exe") && arguments.starts_with("/d /s /c ") {
        // cmd.exe parses the /c payload itself, so keep the outer quotes intact.
        command.raw_arg(arguments);
    } else {
        command.args(split_arguments(arguments));
    }
    if !working_directory.trim().is_empty() {
        command.current_dir(Path::new(working_directory));
    }

    match command.spawn() {
        Ok(child) => Ok(ProcessOwner::Child(child)),
        Err(error) if is_elevation_required(&error) =>
            start_elevated(file, arguments, working_directory),
        Err(error) => Err(StartError::Failed(format!("启动 {file} 失败：{error}"))),
    }
}

fn is_elevation_required(error: &std::io::Error) -> bool {
    error.raw_os_error() == Some(ERROR_ELEVATION_REQUIRED)
}

/// 只做空白切分，保留引号内的空格。任务参数绝大多数是 --autostart 这类简单形式。
fn split_arguments(arguments: &str) -> Vec<String> {
    let mut result = Vec::new();
    let mut current = String::new();
    let mut quoted = false;
    for ch in arguments.chars() {
        match ch {
            '"' => quoted = !quoted,
            c if c.is_whitespace() && !quoted => {
                if !current.is_empty() { result.push(std::mem::take(&mut current)); }
            }
            c => current.push(c),
        }
    }
    if !current.is_empty() { result.push(current); }
    result
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ffi_structs_match_windows_x64() {
        // 这两个尺寸错一个字段，ShellExecuteEx / Toolhelp32 都会静默给垃圾数据。
        assert_eq!(std::mem::size_of::<ProcessEntry32W>(), 568);
        assert_eq!(std::mem::size_of::<ShellExecuteInfoW>(), 112);
    }

    #[test]
    fn snapshot_has_self_with_parent_and_descendants() {
        let snapshot = snapshot_processes();
        assert!(!snapshot.is_empty(), "Toolhelp32 快照为空");
        let self_pid = std::process::id();
        let me = snapshot.iter().find(|item| item.pid == self_pid)
            .expect("快照里找不到自己");
        assert!(!me.name.is_empty(), "自己的镜像名读不到");
        assert!(me.parent_pid > 0, "父 PID 读不到，后代枚举地基就没了");

        let descendants = descendants_of(me.parent_pid, &snapshot);
        assert!(descendants.iter().any(|item| item.pid == self_pid),
            "从父 PID 出发必须能枚举到自己");
        assert!(descendants_of(0, &snapshot).is_empty());
        assert!(descendants_of(999_999_999, &snapshot).is_empty());
    }

    #[test]
    fn bare_image_name_handles_multibyte_names() {
        assert_eq!(bare_image_name("notepad.exe"), "notepad");
        assert_eq!(bare_image_name("NOTEPAD.EXE"), "NOTEPAD");
        assert_eq!(bare_image_name("  a.exe  "), "a");
        assert_eq!(bare_image_name("a.exx"), "a.exx");
        assert_eq!(bare_image_name("exe"), "exe");

        // 任务名会当镜像名用（BuildCleanupPlan 的「启动脚本进程」一栏），中文不能 panic。
        assert_eq!(bare_image_name("脚本.exe"), "脚本");
        assert_eq!(bare_image_name("带清理名单的脚本"), "带清理名单的脚本");
        assert_eq!(bare_image_name("原神"), "原神");
        assert_eq!(bare_image_name(""), "");
    }

    #[test]
    fn alive_check_uses_pid_and_name() {
        let snapshot = snapshot_processes();
        let me = snapshot.iter().find(|item| item.pid == std::process::id()).unwrap();
        assert!(is_same_process_alive(me.pid, Some(&me.name)));
        assert!(!is_same_process_alive(me.pid, Some("绝不存在的进程名.exe")));
        assert!(!is_same_process_alive(0, Some("x.exe")));
    }

    #[test]
    fn start_and_terminate_tree_verifies_by_recheck() {
        // ping 是稳定的长跑子进程；CREATE_NO_WINDOW 只用于测试，避免弹控制台。
        let child = Command::new("ping")
            .args(["-n", "60", "127.0.0.1"])
            .stdout(Stdio::null()).stderr(Stdio::null())
            .creation_flags(CREATE_NO_WINDOW)
            .spawn()
            .expect("启动 ping 失败");
        let pid = child.id();
        assert!(is_same_process_alive(pid, None));

        let result = terminate_process_tree(pid);
        assert!(result.ok, "整树终止失败：{}", result.detail);
        assert!(!is_same_process_alive(pid, None), "复查②后目标仍在：{}", result.detail);
    }

    #[test]
    fn monitor_sees_exit_code() {
        let child = Command::new("cmd")
            .args(["/c", "exit", "7"])
            .stdout(Stdio::null()).stderr(Stdio::null())
            .creation_flags(CREATE_NO_WINDOW)
            .spawn()
            .expect("启动 cmd 失败");
        let mut owner = ProcessOwner::Child(child);
        assert_eq!(owner.wait_timeout(Duration::from_secs(5)), Some(7),
            "监控必须在超时前读到退出码");
    }

    #[test]
    fn elevation_error_is_recognized() {
        let error = std::io::Error::from_raw_os_error(ERROR_ELEVATION_REQUIRED);
        assert!(is_elevation_required(&error));
        assert!(!is_elevation_required(&std::io::Error::from_raw_os_error(2)));
    }

    #[test]
    fn arguments_keep_quoted_spaces() {
        assert_eq!(split_arguments("--autostart"), vec!["--autostart"]);
        assert_eq!(split_arguments("--path \"C:\\a b\\x.exe\" --fast"),
            vec!["--path", "C:\\a b\\x.exe", "--fast"]);
        assert!(split_arguments("   ").is_empty());
    }

    #[test]
    fn elevation_errors_are_explicit() {
        assert!(StartError::NeedElevation("需要管理员权限".to_string())
            .to_string().contains("管理员权限"));
        assert!(StartError::Cancelled.to_string().contains("UAC"));
    }
}
