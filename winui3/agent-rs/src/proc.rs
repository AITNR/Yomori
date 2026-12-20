// 进程管理（P2）：启动 / 监控 / 整树终止。
//
// 五步终止不能信"托管 API 说成功"（2026-09-27 真机漏网事故）：
//   ① Toolhelp32 先拍快照记整棵树 → ② taskkill /T /F → ③ 复查① →
//   ④ 剩下的从叶子往根自己 TerminateProcess → ⑤ 复查② 才给结论。
// 后代一律按 PID 登记，不按名字（按名字会误伤 conhost）。

use std::collections::{HashMap, HashSet, VecDeque};
use std::ffi::{c_void, OsStr};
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
const WAIT_TIMEOUT: u32 = 258;
const WAIT_FAILED: u32 = u32::MAX;
const ERROR_NO_MORE_FILES: i32 = 18;
const ERROR_CANCELLED: i32 = 1223;
const ERROR_ELEVATION_REQUIRED: i32 = 740;
const TASKKILL_WAIT_MS: u32 = 10_000;
const TASKKILL_STOP_WAIT_MS: u32 = 1_000;
const JOB_OBJECT_BASIC_ACCOUNTING_INFORMATION: i32 = 1;
const JOB_OBJECT_EXTENDED_LIMIT_INFORMATION: i32 = 9;
pub(crate) const JOB_OBJECT_LIMIT_BREAKAWAY_OK: u32 = 0x0000_0800;
pub(crate) const JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK: u32 = 0x0000_1000;
pub(crate) const JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE: u32 = 0x0000_2000;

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

#[derive(Clone, Copy, Debug, Eq, PartialEq, Hash)]
pub(crate) struct ProcessFailure {
    pub event: &'static str,
    pub pid: u32,
    pub code: i32,
}

impl ProcessFailure {
    fn last(event: &'static str, pid: u32) -> Self {
        Self { event, pid, code: std::io::Error::last_os_error().raw_os_error().unwrap_or(-1) }
    }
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
    fn CreateJobObjectW(attributes: *mut c_void, name: *const u16) -> isize;
    fn SetInformationJobObject(job: isize, class: i32, info: *mut c_void, len: u32) -> i32;
    fn AssignProcessToJobObject(job: isize, process: isize) -> i32;
    fn TerminateJobObject(job: isize, exit_code: u32) -> i32;
    fn QueryInformationJobObject(
        job: isize,
        class: i32,
        info: *mut c_void,
        len: u32,
        returned: *mut u32,
    ) -> i32;
    fn IsProcessInJob(process: isize, job: isize, result: *mut i32) -> i32;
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
pub(crate) fn pin_process(item: &SnapshotEntry, session: u32, launch_time: u64, observed_at: u64,
    report: &mut impl FnMut(ProcessFailure)) -> Option<OwnedHandle> {
    let owned = open_timed_process(item.pid, session, launch_time, observed_at, PROCESS_QUERY_LIMITED_INFORMATION, report)?;
    let image = process_image(owned.as_raw_handle() as isize).or_else(|| {
        report(ProcessFailure::last("agent_proc_query_image", item.pid));
        None
    })?;
    image_name_matches(&image, &item.name).then_some(owned)
}

// Keep a query-only handle for the most recent command, independent of runner cleanup.
// Windows cannot recycle this process object while the handle is held.
pub(crate) fn pin_recovery_root(pid: u32) -> Option<OwnedHandle> {
    let session = crate::wts::query_process_session_id(pid).ok()?;
    let handle = open_timed_process(pid, session, 0, file_time_now(), PROCESS_QUERY_LIMITED_INFORMATION, &mut |_| {})?;
    process_image(handle.as_raw_handle() as isize)?;
    Some(handle)
}

fn open_timed_process(pid: u32, session: u32, launch_time: u64, observed_at: u64, access: u32,
    report: &mut impl FnMut(ProcessFailure))
    -> Option<OwnedHandle> {
    if !same_session(pid, session, report).ok()? { return None; }
    unsafe {
        let handle = OpenProcess(access, 0, pid);
        if handle == 0 {
            report(ProcessFailure::last("agent_proc_open_candidate", pid));
            return None;
        }
        let owned = OwnedHandle::from_raw_handle(handle as _);
        let (mut created, mut exited, mut kernel, mut user) = (0, 0, 0, 0);
        if GetProcessTimes(handle, &mut created, &mut exited, &mut kernel, &mut user) == 0 {
            report(ProcessFailure::last("agent_proc_query_times", pid));
            return None;
        }
        if !(launch_time..=observed_at).contains(&created) || !same_session(pid, session, report).ok()? {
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

fn image_name_matches(image: &str, expected: &str) -> bool {
    Path::new(image).file_name().and_then(OsStr::to_str)
        .is_some_and(|name| name.to_lowercase() == expected.to_lowercase())
}

pub(crate) fn find_started_child(parent_pid: u32, image_path: &Path, launch_time: u64, session: u32,
    snapshot: &[SnapshotEntry], report: &mut impl FnMut(ProcessFailure)) -> Option<ProcessOwner> {
    let image_path = std::path::absolute(image_path).map_err(|error| {
        report(ProcessFailure { event: "agent_proc_child_path", pid: parent_pid, code: error.raw_os_error().unwrap_or(-1) });
    }).ok()?;
    let name = image_path.file_name()?.to_str()?;
    let expected = image_path.to_str()?.to_lowercase();
    let observed_at = file_time_now();
    snapshot.iter().filter(|item| item.parent_pid == parent_pid && item.name.eq_ignore_ascii_case(name))
        .find_map(|item| open_started_process(item.pid, session, launch_time, observed_at,
            |image| image.to_lowercase() == expected, report))
}

pub(crate) fn open_started_process(pid: u32, session: u32, launch_time: u64, observed_at: u64,
    matches_image: impl FnOnce(&str) -> bool, report: &mut impl FnMut(ProcessFailure)) -> Option<ProcessOwner> {
    let mut report_live = |failure: ProcessFailure| {
        // The candidate can exit between enumeration and OpenProcess or the session check.
        if failure.code != 87 || !matches!(failure.event, "agent_proc_open_candidate" | "agent_proc_target_session") {
            report(failure);
        }
    };
    let handle = open_timed_process(pid, session, launch_time, observed_at,
        PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, &mut report_live)?;
    let image = process_image(handle.as_raw_handle() as isize).or_else(|| {
        report(ProcessFailure::last("agent_proc_query_image", pid));
        None
    })?;
    matches_image(&image).then_some(ProcessOwner::Opened { pid, handle })
}

pub fn snapshot_processes() -> Vec<SnapshotEntry> {
    snapshot_processes_with(0, &mut |_| {}).0
}

pub(crate) fn snapshot_processes_with(pid: u32, report: &mut impl FnMut(ProcessFailure)) -> (Vec<SnapshotEntry>, bool) {
    let mut result = Vec::new();
    unsafe {
        let snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if snapshot == 0 || snapshot == INVALID_HANDLE {
            report(ProcessFailure::last("agent_proc_snapshot_create", pid));
            return (result, false);
        }

        let mut entry = ProcessEntry32W {
            dw_size: std::mem::size_of::<ProcessEntry32W>() as u32,
            ..Default::default()
        };
        let complete = if Process32FirstW(snapshot, &mut entry) == 0 {
            snapshot_end(ProcessFailure::last("agent_proc_snapshot_first", pid), report)
        } else {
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
                if Process32NextW(snapshot, &mut entry) == 0 {
                    break snapshot_end(ProcessFailure::last("agent_proc_snapshot_next", pid), report);
                }
            }
        };
        if CloseHandle(snapshot) == 0 {
            report(ProcessFailure::last("agent_proc_snapshot_close", pid));
        }
        (result, complete)
    }
}

fn snapshot_end(failure: ProcessFailure, report: &mut impl FnMut(ProcessFailure)) -> bool {
    if failure.code == ERROR_NO_MORE_FILES { return true; }
    report(failure);
    false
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
pub(crate) fn terminate_game(item: &SnapshotEntry, session: u32, report: &mut impl FnMut(ProcessFailure)) -> Result<bool, String> {
    if item.pid == std::process::id() || !same_session(item.pid, session, report)? {
        return Ok(false);
    }

    unsafe {
        let handle = OpenProcess(PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, 0, item.pid);
        if handle == 0 {
            let failure = ProcessFailure::last("agent_proc_open_terminate", item.pid);
            report(failure);
            let (snapshot, complete) = snapshot_processes_with(item.pid, report);
            if complete && alive_targets(std::slice::from_ref(item), &snapshot).is_empty() { return Ok(false); }
            return Err(format!("OpenProcess 失败（Win32 {}）", failure.code));
        }

        let result = (|| {
            let image = process_image(handle).ok_or_else(|| {
                let failure = ProcessFailure::last("agent_proc_query_image", item.pid);
                report(failure);
                format!("QueryFullProcessImageNameW 失败（Win32 {}）", failure.code)
            })?;
            if !image_name_matches(&image, &item.name) || !same_session(item.pid, session, report)? {
                return Ok(false);
            }
            match WaitForSingleObject(handle, 0) {
                WAIT_OBJECT_0 => return Ok(false),
                WAIT_TIMEOUT => {},
                WAIT_FAILED => {
                    let failure = ProcessFailure::last("agent_proc_wait_terminate", item.pid);
                    report(failure);
                    return Err(format!("查询进程退出状态失败（Win32 {}）", failure.code));
                }
                wait => {
                    report(ProcessFailure { event: "agent_proc_wait_result", pid: item.pid, code: wait as i32 });
                    return Err(format!("查询进程退出状态返回 {wait}"));
                }
            }
            terminate_and_wait(handle, item.pid, report)?;
            Ok(true)
        })();
        if CloseHandle(handle) == 0 { report(ProcessFailure::last("agent_proc_close_terminate", item.pid)); }
        result
    }
}

fn same_session(pid: u32, expected: u32, report: &mut impl FnMut(ProcessFailure)) -> Result<bool, String> {
    crate::wts::query_process_session_id(pid).map(|session| session == expected).map_err(|code| {
        report(ProcessFailure { event: "agent_proc_target_session", pid, code: code as i32 });
        format!("ProcessIdToSessionId 失败（Win32 {code}）")
    })
}

fn alive_targets(targets: &[SnapshotEntry], snapshot: &[SnapshotEntry]) -> Vec<SnapshotEntry> {
    let by_pid: HashMap<_, _> = snapshot.iter().map(|item| (item.pid, item)).collect();
    targets.iter().filter(|item| by_pid.get(&item.pid).is_some_and(|found| {
        let name = bare_image_name(&item.name);
        name.is_empty() || bare_image_name(&found.name).eq_ignore_ascii_case(&name)
    }))
        .cloned()
        .collect()
}

fn kill_by_pid(pid: u32, report: &mut impl FnMut(ProcessFailure)) -> Result<(), String> {
    unsafe {
        let handle = OpenProcess(PROCESS_TERMINATE | SYNCHRONIZE, 0, pid);
        if handle == 0 || handle == INVALID_HANDLE {
            let failure = ProcessFailure::last("agent_proc_open_terminate", pid);
            report(failure);
            return Err(format!("OpenProcess 失败（Win32 {}）", failure.code));
        }
        let result = terminate_and_wait(handle, pid, report);
        if CloseHandle(handle) == 0 { report(ProcessFailure::last("agent_proc_close_terminate", pid)); }
        result
    }
}

fn terminate_and_wait(handle: isize, pid: u32, report: &mut impl FnMut(ProcessFailure)) -> Result<(), String> {
    unsafe {
        if TerminateProcess(handle, 1) == 0 {
            let failure = ProcessFailure::last("agent_proc_terminate", pid);
            report(failure);
            return Err(format!("TerminateProcess 失败（Win32 {}）", failure.code));
        }
        let wait = WaitForSingleObject(handle, 2000);
        if wait == WAIT_OBJECT_0 { return Ok(()); }
        let failure = if wait == WAIT_FAILED {
            ProcessFailure::last("agent_proc_wait_terminate", pid)
        } else {
            ProcessFailure { event: "agent_proc_wait_result", pid, code: wait as i32 }
        };
        report(failure);
        Err(if wait == WAIT_TIMEOUT { "等待进程退出超时".to_string() }
            else { format!("等待进程退出失败（{}）", failure.code) })
    }
}

fn taskkill_pid(pid: u32, report: &mut impl FnMut(ProcessFailure)) -> Result<(), String> {
    let mut command = Command::new("taskkill");
    command.arg("/PID").arg(pid.to_string()).arg("/T").arg("/F")
        .stdout(Stdio::null()).stderr(Stdio::null())
        .creation_flags(CREATE_NO_WINDOW);
    let mut child = command.spawn().map_err(|error| {
        report(ProcessFailure { event: "agent_proc_taskkill_spawn", pid, code: error.raw_os_error().unwrap_or(-1) });
        error.to_string()
    })?;
    wait_for_taskkill(&mut child, pid, TASKKILL_WAIT_MS, report)
}

fn wait_for_taskkill(child: &mut Child, pid: u32, wait_ms: u32, report: &mut impl FnMut(ProcessFailure)) -> Result<(), String> {
    let handle = child.as_raw_handle() as isize;
    let wait = unsafe { WaitForSingleObject(handle, wait_ms) };
    let (failure, message) = match wait {
        WAIT_OBJECT_0 => {
            return match read_exit_code(handle) {
                Ok(0) => Ok(()),
                Ok(code) => {
                    report(ProcessFailure { event: "agent_proc_taskkill_exit", pid, code });
                    Err(format!("taskkill 退出码 {code}"))
                }
                Err(error) => {
                    report(ProcessFailure { event: "agent_proc_taskkill_read_exit", pid, code: error.raw_os_error().unwrap_or(-1) });
                    Err(format!("无法读取 taskkill 退出码：{error}"))
                }
            };
        }
        WAIT_TIMEOUT => (
            ProcessFailure { event: "agent_proc_taskkill_timeout", pid, code: wait_ms as i32 },
            format!("等待 taskkill 超时（{wait_ms} ms）"),
        ),
        WAIT_FAILED => {
            let failure = ProcessFailure::last("agent_proc_taskkill_wait", pid);
            (failure, format!("等待 taskkill 失败（Win32 {}）", failure.code))
        }
        result => (
            ProcessFailure { event: "agent_proc_taskkill_wait_result", pid, code: result as i32 },
            format!("等待 taskkill 返回异常状态（{result}）"),
        ),
    };
    report(failure);
    let helper_pid = child.id() as i32;
    report(ProcessFailure { event: "agent_proc_taskkill_helper", pid, code: helper_pid });
    if let Err(error) = child.kill() {
        report(ProcessFailure { event: "agent_proc_taskkill_stop_failed", pid, code: error.raw_os_error().unwrap_or(-1) });
    }
    let stop_wait = unsafe { WaitForSingleObject(handle, TASKKILL_STOP_WAIT_MS) };
    let stop_result = match stop_wait {
        WAIT_OBJECT_0 => ProcessFailure { event: "agent_proc_taskkill_stopped", pid, code: helper_pid },
        WAIT_TIMEOUT => ProcessFailure { event: "agent_proc_taskkill_stop_timeout", pid, code: TASKKILL_STOP_WAIT_MS as i32 },
        WAIT_FAILED => ProcessFailure::last("agent_proc_taskkill_stop_wait", pid),
        result => ProcessFailure { event: "agent_proc_taskkill_stop_wait_result", pid, code: result as i32 },
    };
    report(stop_result);
    let cleanup = if stop_wait == WAIT_OBJECT_0 { "已确认辅助进程退出" } else { "无法确认辅助进程退出" };
    Err(format!("{message}，{cleanup}"))
}

#[repr(C)]
#[derive(Default)]
struct JobBasicLimitInformation {
    per_process_user_time_limit: i64,
    per_job_user_time_limit: i64,
    limit_flags: u32,
    minimum_working_set_size: usize,
    maximum_working_set_size: usize,
    active_process_limit: u32,
    affinity: usize,
    priority_class: u32,
    scheduling_class: u32,
}

#[repr(C)]
#[derive(Default)]
struct IoCounters {
    read_operation_count: u64,
    write_operation_count: u64,
    other_operation_count: u64,
    read_transfer_count: u64,
    write_transfer_count: u64,
    other_transfer_count: u64,
}

#[repr(C)]
#[derive(Default)]
struct JobExtendedLimitInformation {
    basic_limit_information: JobBasicLimitInformation,
    io_info: IoCounters,
    process_memory_limit: usize,
    job_memory_limit: usize,
    peak_process_memory_used: usize,
    peak_job_memory_used: usize,
}

#[repr(C)]
#[derive(Default)]
struct JobBasicAccountingInformation {
    total_user_time: i64,
    total_kernel_time: i64,
    this_period_total_user_time: i64,
    this_period_total_kernel_time: i64,
    total_page_fault_count: u32,
    total_processes: u32,
    active_processes: u32,
    total_terminated_processes: u32,
}

fn win32_error_code() -> i32 {
    std::io::Error::last_os_error().raw_os_error().unwrap_or(-1)
}

pub(crate) fn create_kill_on_close_job() -> Result<OwnedHandle, String> {
    unsafe {
        let job = CreateJobObjectW(std::ptr::null_mut(), std::ptr::null());
        if job == 0 || job == INVALID_HANDLE {
            return Err(format!("CreateJobObjectW 失败（Win32 {}）", win32_error_code()));
        }
        let owned = OwnedHandle::from_raw_handle(job as _);
        let mut info = JobExtendedLimitInformation::default();
        info.basic_limit_information.limit_flags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if SetInformationJobObject(
            job,
            JOB_OBJECT_EXTENDED_LIMIT_INFORMATION,
            (&mut info as *mut JobExtendedLimitInformation).cast::<c_void>(),
            std::mem::size_of_val(&info) as u32,
        ) == 0
        {
            return Err(format!(
                "SetInformationJobObject 失败（Win32 {}）",
                win32_error_code()
            ));
        }
        Ok(owned)
    }
}

pub(crate) fn assign_process_to_job(job: &OwnedHandle, process: isize) -> Result<(), String> {
    if unsafe { AssignProcessToJobObject(job.as_raw_handle() as isize, process) } == 0 {
        Err(format!(
            "AssignProcessToJobObject 失败（Win32 {}）",
            win32_error_code()
        ))
    } else {
        Ok(())
    }
}

pub(crate) fn is_process_in_job(job: &OwnedHandle, process: isize) -> Result<bool, String> {
    let mut result = 0i32;
    if unsafe {
        IsProcessInJob(
            process,
            job.as_raw_handle() as isize,
            &mut result,
        )
    } == 0
    {
        return Err(format!("IsProcessInJob 失败（Win32 {}）", win32_error_code()));
    }
    Ok(result != 0)
}

pub(crate) fn open_process_for_query(pid: u32) -> Result<isize, u32> {
    let handle = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if handle == 0 || handle == INVALID_HANDLE {
        Err(std::io::Error::last_os_error().raw_os_error().unwrap_or(-1) as u32)
    } else {
        Ok(handle)
    }
}

#[cfg(test)]
pub(crate) fn job_limit_flags(job: &OwnedHandle) -> Result<u32, String> {
    let mut info = JobExtendedLimitInformation::default();
    let mut returned = 0u32;
    if unsafe {
        QueryInformationJobObject(
            job.as_raw_handle() as isize,
            JOB_OBJECT_EXTENDED_LIMIT_INFORMATION,
            (&mut info as *mut JobExtendedLimitInformation).cast::<c_void>(),
            std::mem::size_of_val(&info) as u32,
            &mut returned,
        )
    } == 0
    {
        return Err(format!(
            "QueryInformationJobObject 失败（Win32 {}）",
            win32_error_code()
        ));
    }
    Ok(info.basic_limit_information.limit_flags)
}

fn job_active_processes(job: isize) -> Result<u32, u32> {
    let mut info = JobBasicAccountingInformation::default();
    let mut returned = 0u32;
    let ok = unsafe {
        QueryInformationJobObject(
            job,
            JOB_OBJECT_BASIC_ACCOUNTING_INFORMATION,
            (&mut info as *mut JobBasicAccountingInformation).cast::<c_void>(),
            std::mem::size_of_val(&info) as u32,
            &mut returned,
        )
    };
    if ok == 0 {
        Err(win32_error_code() as u32)
    } else {
        Ok(info.active_processes)
    }
}

fn terminate_job_with(
    job: isize,
    pid: u32,
    report: &mut impl FnMut(ProcessFailure),
) -> TerminateResult {
    if unsafe { TerminateJobObject(job, 1) } == 0 {
        let failure = ProcessFailure::last("agent_proc_job_terminate", pid);
        report(failure);
        let fallback = terminate_process_tree_with(pid, report);
        return TerminateResult {
            ok: fallback.ok,
            detail: format!(
                "作业对象取消失败（Win32 {}），回退进程树回收：{}",
                failure.code, fallback.detail
            ),
        };
    }
    let deadline = Instant::now() + Duration::from_secs(2);
    loop {
        match job_active_processes(job) {
            Ok(0) => {
                return TerminateResult {
                    ok: true,
                    detail: format!("已通过作业对象结束整棵进程树（PID {pid}）"),
                };
            }
            Ok(_) if Instant::now() < deadline => {
                std::thread::sleep(Duration::from_millis(20));
            }
            Ok(count) => {
                report(ProcessFailure {
                    event: "agent_proc_job_residual",
                    pid,
                    code: count as i32,
                });
                let fallback = terminate_process_tree_with(pid, report);
                return TerminateResult {
                    ok: fallback.ok,
                    detail: format!(
                        "作业对象仍有 {count} 个活动进程，回退进程树回收：{}",
                        fallback.detail
                    ),
                };
            }
            Err(code) => {
                report(ProcessFailure {
                    event: "agent_proc_job_query",
                    pid,
                    code: code as i32,
                });
                let fallback = terminate_process_tree_with(pid, report);
                return TerminateResult {
                    ok: fallback.ok,
                    detail: format!(
                        "查询作业对象失败（Win32 {code}），回退进程树回收：{}",
                        fallback.detail
                    ),
                };
            }
        }
    }
}

pub(crate) fn terminate_job(job: &OwnedHandle, pid: u32) -> TerminateResult {
    terminate_job_with(job.as_raw_handle() as isize, pid, &mut |_| {})
}

/// 五步终止整棵树。结论只来自复查，不来自 taskkill 退出码。
pub fn terminate_process_tree(pid: u32) -> TerminateResult {
    terminate_process_tree_with(pid, &mut |_| {})
}

pub(crate) fn terminate_process_tree_with(pid: u32, report: &mut impl FnMut(ProcessFailure)) -> TerminateResult {
    terminate_tree_from_snapshots(pid, report, snapshot_processes_with, taskkill_pid)
}

fn terminate_tree_from_snapshots<R: FnMut(ProcessFailure)>(pid: u32, report: &mut R,
    mut snapshot_for_pid: impl FnMut(u32, &mut R) -> (Vec<SnapshotEntry>, bool),
    run_taskkill: impl FnOnce(u32, &mut R) -> Result<(), String>) -> TerminateResult {
    if pid == 0 {
        report(ProcessFailure { event: "agent_proc_tree_invalid_pid", pid, code: 0 });
        return TerminateResult { ok: false, detail: "PID 无效".to_string() };
    }

    // ① 动手前拍快照，父子关系一动手就变
    let (snapshot, complete) = snapshot_for_pid(pid, report);
    let mut targets = descendants_of(pid, &snapshot);
    if let Some(root) = snapshot.iter().find(|item| item.pid == pid) {
        targets.insert(0, root.clone());
    }
    if targets.is_empty() {
        if !complete { return unverified_cleanup(pid, 0, report); }
        return TerminateResult { ok: true, detail: "进程已不存在".to_string() };
    }

    // ② taskkill 便宜，先让它试
    let via_taskkill = run_taskkill(pid, report);

    // ③ 复查①：不看退出码，看进程还在不在
    let (first_check, first_complete) = snapshot_for_pid(pid, report);
    let remaining = alive_targets(&targets, &first_check);
    if remaining.is_empty() && first_complete {
        if !complete { return unverified_cleanup(pid, targets.len(), report); }
        let how = match via_taskkill {
            Ok(_) => "taskkill 已结束整树".to_string(),
            Err(ref error) => format!("taskkill 报错但复查确认已无残留：{error}"),
        };
        return TerminateResult { ok: true, detail: describe_killed(&targets, &how) };
    }

    // ④ 从叶子往根：BFS 倒序就是最深优先，先断会自己重启的子进程
    let mut failures = Vec::new();
    for item in remaining.iter().rev() {
        if let Err(error) = kill_by_pid(item.pid, report) {
            failures.push(format!("{}：{error}", item.display()));
        }
    }

    // ⑤ 复查②：200ms 后再查一遍，结论必须是查出来的
    std::thread::sleep(Duration::from_millis(200));
    let (second_check, second_complete) = snapshot_for_pid(pid, report);
    let still = alive_targets(&targets, &second_check);
    if still.is_empty() {
        if !complete || !second_complete { return unverified_cleanup(pid, targets.len(), report); }
        return TerminateResult { ok: true, detail: describe_killed(&targets, "逐层结束，复查无残留") };
    }

    report(ProcessFailure { event: "agent_proc_tree_residual", pid, code: still.len() as i32 });
    let names: Vec<String> = still.iter().map(|item| item.display()).collect();
    let prefix = if failures.is_empty() { String::new() } else { format!("{}；", failures.join("；")) };
    TerminateResult {
        ok: false,
        detail: format!("{prefix}已识别的 {} 个目标中仍有 {} 个在运行：{}", targets.len(), still.len(), names.join("、")),
    }
}

fn unverified_cleanup(pid: u32, targets: usize, report: &mut impl FnMut(ProcessFailure)) -> TerminateResult {
    report(ProcessFailure { event: "agent_proc_tree_unverified", pid, code: targets as i32 });
    TerminateResult { ok: false, detail: "进程快照不完整，无法确认整棵进程树已结束。".to_string() }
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

pub(crate) fn start_elevated(file: &str, arguments: &str, working_directory: &str,
    report: &mut impl FnMut(&'static str, i32)) -> Result<ProcessOwner, StartError> {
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
            let code = std::io::Error::last_os_error().raw_os_error().unwrap_or(-1);
            return Err(if code == ERROR_CANCELLED {
                report("script_start_uac_cancelled", code);
                StartError::Cancelled
            } else {
                report("script_start_runas_failed", code);
                StartError::Failed(format!("ShellExecuteEx(runas) 失败：Win32 错误 {code}"))
            });
        }
        if info.h_process == 0 {
            report("script_start_runas_no_handle", 0);
            return Err(StartError::Failed("提权启动后拿不到 PID".to_string()));
        }
        let pid = GetProcessId(info.h_process);
        if pid == 0 {
            let query_failure = ProcessFailure::last("script_start_pid_failed", 0);
            let cleanup_failure = if CloseHandle(info.h_process) == 0 {
                Some(ProcessFailure::last("script_start_handle_close_failed", 0))
            } else { None };
            report(query_failure.event, query_failure.code);
            if let Some(failure) = cleanup_failure {
                report(failure.event, failure.code);
            }
            return Err(StartError::Failed("提权启动后拿不到 PID".to_string()));
        }
        let owner = ProcessOwner::Opened { pid, handle: OwnedHandle::from_raw_handle(info.h_process as _) };
        report("script_start_elevated", pid as i32);
        Ok(owner)
    }
}

pub enum ProcessOwner {
    Child(Child),
    Opened { pid: u32, handle: OwnedHandle },
    Managed { pid: u32, handle: OwnedHandle, job: OwnedHandle },
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub(crate) enum ProcessStatus {
    Running,
    Exited(Option<i32>),
    Unknown,
}

impl ProcessOwner {
    pub fn pid(&self) -> u32 {
        match self {
            ProcessOwner::Child(child) => child.id(),
            ProcessOwner::Opened { pid, .. } => *pid,
            ProcessOwner::Managed { pid, .. } => *pid,
        }
    }

    /// 返回已确认退出结果。诊断调用方通过 observe 获取查询失败详情。
    pub fn poll(&mut self) -> Option<i32> {
        match self.observe().0 {
            ProcessStatus::Exited(code) => Some(code.unwrap_or(-1)),
            _ => None,
        }
    }

    pub(crate) fn observe(&mut self) -> (ProcessStatus, Option<ProcessFailure>) {
        match self {
            ProcessOwner::Child(child) => match child.try_wait() {
                Ok(Some(status)) => (ProcessStatus::Exited(status.code()), None),
                Ok(None) => (ProcessStatus::Running, None),
                Err(error) => (ProcessStatus::Unknown, Some(ProcessFailure {
                    event: "agent_proc_child_poll_failed", pid: child.id(), code: error.raw_os_error().unwrap_or(-1),
                })),
            },
            ProcessOwner::Opened { handle, pid } => observe_process_handle(handle.as_raw_handle() as isize, *pid),
            ProcessOwner::Managed { handle, pid, .. } => {
                observe_process_handle(handle.as_raw_handle() as isize, *pid)
            }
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
        match self {
            ProcessOwner::Managed { pid, job, .. } => {
                terminate_job_with(job.as_raw_handle() as isize, *pid, &mut |_| {})
            }
            _ => terminate_process_tree(self.pid()),
        }
    }

    pub(crate) fn terminate_tree_with(&self, report: &mut impl FnMut(ProcessFailure)) -> TerminateResult {
        match self {
            ProcessOwner::Managed { pid, job, .. } => {
                terminate_job_with(job.as_raw_handle() as isize, *pid, report)
            }
            _ => terminate_process_tree_with(self.pid(), report),
        }
    }
}

fn read_exit_code(handle: isize) -> std::io::Result<i32> {
    let mut code = 0u32;
    if unsafe { GetExitCodeProcess(handle, &mut code) } == 0 {
        Err(std::io::Error::last_os_error())
    } else {
        Ok(code as i32)
    }
}

fn observe_process_handle(handle: isize, pid: u32) -> (ProcessStatus, Option<ProcessFailure>) {
    unsafe {
        match WaitForSingleObject(handle, 0) {
            WAIT_OBJECT_0 => match read_exit_code(handle) {
                Ok(code) => (ProcessStatus::Exited(Some(code)), None),
                Err(error) => (ProcessStatus::Exited(None), Some(ProcessFailure {
                    event: "agent_proc_read_exit_code_failed", pid, code: error.raw_os_error().unwrap_or(-1),
                })),
            },
            WAIT_TIMEOUT => (ProcessStatus::Running, None),
            WAIT_FAILED => (ProcessStatus::Unknown, Some(ProcessFailure::last("agent_proc_wait_status_failed", pid))),
            result => (ProcessStatus::Unknown, Some(ProcessFailure {
                event: "agent_proc_wait_status_result", pid, code: result as i32,
            })),
        }
    }
}

/// 启动子进程。740（requireAdministrator）自动走 runas；用户取消要能看出来。
pub(crate) fn start_process(file: &str, arguments: &str, working_directory: &str,
    report: &mut impl FnMut(&'static str, i32)) -> Result<ProcessOwner, StartError> {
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
        Err(error) if is_elevation_required(&error) => {
            report("script_start_requires_elevation", ERROR_ELEVATION_REQUIRED);
            start_elevated(file, arguments, working_directory, report)
        }
        Err(error) => {
            report("script_start_spawn_failed", error.raw_os_error().unwrap_or(-1));
            Err(StartError::Failed(format!("启动 {file} 失败：{error}")))
        }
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
    fn incomplete_initial_snapshot_cannot_prove_process_tree_absent() {
        let pid = 42;
        let mut failures = Vec::new();
        let result = terminate_tree_from_snapshots(pid, &mut |failure| failures.push(failure), |target, report| {
            assert_eq!(target, pid);
            assert!(!snapshot_end(ProcessFailure { event: "agent_proc_snapshot_first", pid, code: 5 }, report));
            (Vec::new(), false)
        }, |_, _| panic!("an empty initial snapshot has no target"));
        assert!(!result.ok, "{}", result.detail);
        assert_eq!(failures, [
            ProcessFailure { event: "agent_proc_snapshot_first", pid, code: 5 },
            ProcessFailure { event: "agent_proc_tree_unverified", pid, code: 0 },
        ]);
    }

    #[test]
    fn exhausted_snapshot_is_a_normal_completion() {
        let result = terminate_tree_from_snapshots(42, &mut |failure| panic!("unexpected failure: {failure:?}"), |pid, report| {
            let exhausted = snapshot_end(ProcessFailure { event: "agent_proc_snapshot_first", pid, code: ERROR_NO_MORE_FILES }, report);
            (Vec::new(), exhausted)
        }, |_, _| panic!("an empty initial snapshot has no target"));
        assert!(result.ok, "{}", result.detail);
    }

    #[test]
    fn taskkill_timeout_reaps_helper_before_target_recheck() {
        let pid = 42;
        let mut child = Command::new("cmd.exe").args(["/d", "/q"])
            .stdin(Stdio::piped()).stdout(Stdio::null()).stderr(Stdio::null())
            .creation_flags(CREATE_NO_WINDOW).spawn().unwrap();
        let helper_pid = child.id() as i32;
        let mut failures = Vec::new();
        let mut snapshots = 0;
        let helper_exited = std::cell::Cell::new(false);
        let result = terminate_tree_from_snapshots(pid, &mut |failure| failures.push(failure), |_, _| {
            snapshots += 1;
            if snapshots == 1 {
                return (vec![SnapshotEntry { pid, parent_pid: 1, name: "fixture.exe".into() }], true);
            }
            assert!(helper_exited.get());
            (Vec::new(), true)
        }, |target, report| {
            let result = wait_for_taskkill(&mut child, target, 25, report);
            helper_exited.set(matches!(child.try_wait(), Ok(Some(_))));
            result
        });
        assert!(result.ok && result.detail.contains("等待 taskkill 超时"));
        assert_eq!(snapshots, 2);
        assert_eq!(failures, [
            ProcessFailure { event: "agent_proc_taskkill_timeout", pid, code: 25 },
            ProcessFailure { event: "agent_proc_taskkill_helper", pid, code: helper_pid },
            ProcessFailure { event: "agent_proc_taskkill_stopped", pid, code: helper_pid },
        ]);
    }

    #[test]
    fn taskkill_nonzero_exit_preserves_original_code() {
        let mut child = Command::new("cmd.exe").args(["/d", "/c", "exit", "17"])
            .stdout(Stdio::null()).stderr(Stdio::null()).creation_flags(CREATE_NO_WINDOW).spawn().unwrap();
        let mut failures = Vec::new();
        let result = wait_for_taskkill(&mut child, 42, TASKKILL_WAIT_MS, &mut |failure| failures.push(failure));
        assert_eq!(result, Err("taskkill 退出码 17".into()));
        assert_eq!(failures, [ProcessFailure { event: "agent_proc_taskkill_exit", pid: 42, code: 17 }]);
    }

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
    fn process_observation_preserves_exit_signal_and_native_errors() {
        use std::io::Write;

        let (status, failure) = observe_process_handle(0, 42);
        assert_eq!(status, ProcessStatus::Unknown);
        assert_eq!(failure, Some(ProcessFailure { event: "agent_proc_wait_status_failed", pid: 42, code: 6 }));

        let mut child = Command::new("cmd.exe").args(["/d", "/q"])
            .stdin(Stdio::piped()).stdout(Stdio::null()).stderr(Stdio::null())
            .creation_flags(CREATE_NO_WINDOW).spawn().unwrap();
        let pid = child.id();
        let handle = unsafe { OpenProcess(SYNCHRONIZE, 0, pid) };
        assert_ne!(handle, 0);
        let wait_only = unsafe { OwnedHandle::from_raw_handle(handle as _) };
        let handle = wait_only.as_raw_handle() as isize;
        assert_eq!(observe_process_handle(handle, pid), (ProcessStatus::Running, None));
        child.stdin.take().unwrap().write_all(b"exit 259\r\n").unwrap();
        assert_eq!(child.wait().unwrap().code(), Some(259));
        assert_eq!(observe_process_handle(child.as_raw_handle() as isize, pid), (ProcessStatus::Exited(Some(259)), None));
        assert_eq!(observe_process_handle(handle, pid), (ProcessStatus::Exited(None), Some(ProcessFailure {
            event: "agent_proc_read_exit_code_failed", pid, code: 5,
        })));
    }

    #[test]
    fn elevation_error_is_recognized() {
        let error = std::io::Error::from_raw_os_error(ERROR_ELEVATION_REQUIRED);
        assert!(is_elevation_required(&error));
        assert!(!is_elevation_required(&std::io::Error::from_raw_os_error(2)));
    }

    #[test]
    fn spawn_failure_reports_original_code_without_launch_arguments() {
        let exe = std::env::temp_dir().join(format!("yomori-missing-process-{}.exe", std::process::id()));
        assert!(!exe.exists());
        let mut observed = Vec::new();
        let result = start_process(&exe.to_string_lossy(), "private-test-argument", "", &mut |stage, code|
            observed.push((stage, code)));
        assert!(matches!(result, Err(StartError::Failed(_))));
        assert_eq!(observed, vec![("script_start_spawn_failed", 2)]);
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
