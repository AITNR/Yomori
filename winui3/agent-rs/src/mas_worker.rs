//! MAS Worker 启动身份与进程树托管。
//!
//! 权限档由可信清单和落盘文件核验后决定，不来自任务参数：
//! - `ordinary`：同一账户、同一交互会话的非提升令牌；代理已提升时只接受关联普通令牌。
//! - `inherit-admin`：仅使用当前已提升的会话代理令牌，不调用 runas 或 UAC。
//!
//! 子进程先以挂起状态创建，绑定到禁止脱离的作业对象并复核实际令牌、会话和解释器路径，
//! 通过后才恢复执行。任何校验或启动失败都会立即回收整棵进程树。

use crate::proc::{self, ProcessOwner, StartError};
use crate::wts;
use std::ffi::{c_void, OsString};
use std::fs::{File, OpenOptions};
use std::os::windows::ffi::OsStrExt;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};

pub const POLICY_VERSION: u32 = 1;
const LOCAL_SYSTEM_SID: &str = "S-1-5-18";
const LOCAL_SERVICE_SID: &str = "S-1-5-19";
const NETWORK_SERVICE_SID: &str = "S-1-5-20";
const TOKEN_QUERY: u32 = 0x0008;
const TOKEN_USER: i32 = 1;
const TOKEN_LINKED_TOKEN: i32 = 19;
const TOKEN_ELEVATION: i32 = 20;
const CREATE_SUSPENDED: u32 = 0x0000_0004;
const CREATE_UNICODE_ENVIRONMENT: u32 = 0x0000_0400;
const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const STARTF_USESTDHANDLES: u32 = 0x0000_0100;
const HANDLE_FLAG_INHERIT: u32 = 0x0000_0001;
const INVALID_HANDLE_VALUE: isize = -1;
const RESUME_FAILED: u32 = u32::MAX;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ExecutionPrivilege {
    Ordinary,
    InheritAdmin,
}

impl ExecutionPrivilege {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Ordinary => "ordinary",
            Self::InheritAdmin => "inherit-admin",
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct TokenIdentity {
    pub sid: String,
    pub elevated: bool,
    pub is_system: bool,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ProcessIdentity {
    pub token: TokenIdentity,
    pub session: u32,
    pub image: String,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct StartedIdentity {
    pub pid: u32,
    pub sid: String,
    pub elevated: bool,
    pub session: u32,
}

pub struct StartedWorker {
    pub owner: ProcessOwner,
    pub identity: StartedIdentity,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum TokenSource {
    Current,
    Linked,
}

#[derive(Debug)]
struct LaunchPlan {
    identity: TokenIdentity,
    source: TokenSource,
}

#[repr(C)]
struct StartupInfoW {
    cb: u32,
    lp_reserved: *const u16,
    lp_desktop: *const u16,
    lp_title: *const u16,
    dw_x: u32,
    dw_y: u32,
    dw_x_size: u32,
    dw_y_size: u32,
    dw_x_count_chars: u32,
    dw_y_count_chars: u32,
    dw_fill_attribute: u32,
    dw_flags: u32,
    w_show_window: u16,
    cb_reserved2: u16,
    lp_reserved2: *const u8,
    h_std_input: isize,
    h_std_output: isize,
    h_std_error: isize,
}

impl Default for StartupInfoW {
    fn default() -> Self {
        Self {
            cb: std::mem::size_of::<StartupInfoW>() as u32,
            lp_reserved: std::ptr::null(),
            lp_desktop: std::ptr::null(),
            lp_title: std::ptr::null(),
            dw_x: 0,
            dw_y: 0,
            dw_x_size: 0,
            dw_y_size: 0,
            dw_x_count_chars: 0,
            dw_y_count_chars: 0,
            dw_fill_attribute: 0,
            dw_flags: 0,
            w_show_window: 0,
            cb_reserved2: 0,
            lp_reserved2: std::ptr::null(),
            h_std_input: INVALID_HANDLE_VALUE,
            h_std_output: INVALID_HANDLE_VALUE,
            h_std_error: INVALID_HANDLE_VALUE,
        }
    }
}

#[repr(C)]
#[derive(Default)]
struct ProcessInformation {
    h_process: isize,
    h_thread: isize,
    pid: u32,
    tid: u32,
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetCurrentProcess() -> *mut c_void;
    fn CloseHandle(handle: isize) -> i32;
    fn LocalFree(ptr: *mut c_void) -> *mut c_void;
    fn QueryFullProcessImageNameW(handle: isize, flags: u32, path: *mut u16, size: *mut u32) -> i32;
    fn CreateProcessW(
        application_name: *const u16,
        command_line: *mut u16,
        process_attributes: *mut c_void,
        thread_attributes: *mut c_void,
        inherit_handles: i32,
        creation_flags: u32,
        environment: *const c_void,
        current_directory: *const u16,
        startup_info: *const StartupInfoW,
        process_information: *mut ProcessInformation,
    ) -> i32;
    fn TerminateProcess(process: isize, exit_code: u32) -> i32;
    fn WaitForSingleObject(handle: isize, milliseconds: u32) -> u32;
    fn ResumeThread(thread: isize) -> u32;
    fn SetHandleInformation(handle: isize, mask: u32, flags: u32) -> i32;
}

#[link(name = "advapi32")]
unsafe extern "system" {
    fn OpenProcessToken(process: *mut c_void, access: u32, token: *mut *mut c_void) -> i32;
    fn GetTokenInformation(token: *mut c_void, class: i32, info: *mut c_void, len: u32, returned: *mut u32) -> i32;
    fn ConvertSidToStringSidW(sid: *mut c_void, text: *mut *mut u16) -> i32;
    fn CreateProcessWithTokenW(
        token: isize,
        logon_flags: u32,
        application_name: *const u16,
        command_line: *mut u16,
        creation_flags: u32,
        environment: *const c_void,
        current_directory: *const u16,
        startup_info: *const StartupInfoW,
        process_information: *mut ProcessInformation,
    ) -> i32;
}

fn win32_error_code() -> i32 {
    std::io::Error::last_os_error().raw_os_error().unwrap_or(-1)
}

fn is_service_sid(sid: &str) -> bool {
    [LOCAL_SYSTEM_SID, LOCAL_SERVICE_SID, NETWORK_SERVICE_SID]
        .iter()
        .any(|value| sid.eq_ignore_ascii_case(value))
}

fn select_launch_identity(
    privilege: ExecutionPrivilege,
    agent: &TokenIdentity,
    linked: Option<&TokenIdentity>,
    agent_session: u32,
    target_sid: &str,
    target_session: u32,
) -> Result<LaunchPlan, String> {
    if !crate::mas_transport::valid_sid_text(target_sid) {
        return Err("任务目标账户 SID 无效".to_string());
    }
    if target_session == 0 {
        return Err("任务目标登录会话无效".to_string());
    }
    if agent_session == 0 {
        return Err("无法确认代理登录会话".to_string());
    }
    if agent_session != target_session {
        return Err("代理登录会话与任务目标不一致".to_string());
    }
    if !crate::mas_transport::valid_sid_text(&agent.sid) {
        return Err("无法读取代理账户 SID".to_string());
    }
    if agent.is_system || is_service_sid(&agent.sid) || is_service_sid(target_sid) {
        return Err("MAS Worker 不能以系统服务身份运行".to_string());
    }
    if !agent.sid.eq_ignore_ascii_case(target_sid) {
        return Err("代理账户与任务目标不一致".to_string());
    }

    match privilege {
        ExecutionPrivilege::InheritAdmin => {
            if !agent.elevated {
                return Err("受信插件需要已提升的会话代理，当前代理未以管理员运行".to_string());
            }
            Ok(LaunchPlan { identity: agent.clone(), source: TokenSource::Current })
        }
        ExecutionPrivilege::Ordinary => {
            if !agent.elevated {
                return Ok(LaunchPlan { identity: agent.clone(), source: TokenSource::Current });
            }
            let Some(linked) = linked else {
                return Err(
                    "代理已提升但缺少同一账户的关联普通令牌，拒绝回退到管理员令牌".to_string(),
                );
            };
            if !crate::mas_transport::valid_sid_text(&linked.sid)
                || !linked.sid.eq_ignore_ascii_case(&agent.sid)
            {
                return Err("关联普通令牌账户与代理不一致".to_string());
            }
            if linked.elevated {
                return Err("关联令牌仍为管理员令牌，拒绝启动普通插件".to_string());
            }
            if linked.is_system || is_service_sid(&linked.sid) {
                return Err("关联普通令牌为系统服务身份，拒绝启动普通插件".to_string());
            }
            Ok(LaunchPlan { identity: linked.clone(), source: TokenSource::Linked })
        }
    }
}

fn verify_child_identity(
    actual: &ProcessIdentity,
    expected: &TokenIdentity,
    expected_session: u32,
    expected_image: &str,
) -> Result<(), String> {
    if expected_session == 0 {
        return Err("代理登录会话无效".to_string());
    }
    if !crate::mas_transport::valid_sid_text(&actual.token.sid)
        || !actual.token.sid.eq_ignore_ascii_case(&expected.sid)
    {
        return Err("MAS Worker 账户与代理不一致".to_string());
    }
    if actual.token.elevated != expected.elevated {
        return Err(if expected.elevated {
            "MAS Worker 未继承管理员令牌".to_string()
        } else {
            "MAS Worker 需要普通用户令牌".to_string()
        });
    }
    if actual.token.is_system || is_service_sid(&actual.token.sid) {
        return Err("MAS Worker 不能以系统服务身份运行".to_string());
    }
    if actual.session == 0 || actual.session != expected_session {
        return Err("MAS Worker 登录会话与代理不一致".to_string());
    }
    if !same_path(&actual.image, expected_image) {
        return Err("MAS Worker 解释器路径与组件不符".to_string());
    }
    Ok(())
}

fn token_user_sid(token: isize) -> Result<String, String> {
    unsafe {
        let mut needed = 0u32;
        GetTokenInformation(token as *mut c_void, TOKEN_USER, std::ptr::null_mut(), 0, &mut needed);
        if needed == 0 || needed > 64 * 1024 {
            return Err("无法读取令牌用户 SID".to_string());
        }
        let words = (needed as usize + std::mem::size_of::<usize>() - 1)
            / std::mem::size_of::<usize>();
        let mut buffer = vec![0usize; words];
        if GetTokenInformation(
            token as *mut c_void,
            TOKEN_USER,
            buffer.as_mut_ptr().cast::<c_void>(),
            needed,
            &mut needed,
        ) == 0
        {
            return Err(format!("无法读取令牌用户 SID（Win32 {}）", win32_error_code()));
        }
        let sid = *(buffer.as_ptr() as *const *mut c_void);
        if sid.is_null() {
            return Err("令牌用户 SID 为空".to_string());
        }
        let mut text: *mut u16 = std::ptr::null_mut();
        if ConvertSidToStringSidW(sid, &mut text) == 0 || text.is_null() {
            return Err(format!("无法转换令牌用户 SID（Win32 {}）", win32_error_code()));
        }
        let mut len = 0usize;
        while *text.add(len) != 0 {
            len += 1;
        }
        let value = String::from_utf16_lossy(std::slice::from_raw_parts(text, len));
        LocalFree(text.cast::<c_void>());
        if !crate::mas_transport::valid_sid_text(&value) {
            return Err("令牌用户 SID 格式无效".to_string());
        }
        Ok(value)
    }
}

fn token_elevation(token: isize) -> Result<bool, String> {
    let mut value = 0u32;
    let mut returned = 0u32;
    let ok = unsafe {
        GetTokenInformation(
            token as *mut c_void,
            TOKEN_ELEVATION,
            (&mut value as *mut u32).cast::<c_void>(),
            4,
            &mut returned,
        )
    };
    if ok == 0 || returned != 4 {
        return Err("无法核对令牌提权状态".to_string());
    }
    Ok(value != 0)
}

fn token_identity(token: isize) -> Result<TokenIdentity, String> {
    let sid = token_user_sid(token)?;
    let elevated = token_elevation(token)?;
    Ok(TokenIdentity {
        is_system: is_service_sid(&sid),
        sid,
        elevated,
    })
}

fn open_current_process_token() -> Result<OwnedHandle, String> {
    unsafe {
        let mut token = std::ptr::null_mut::<c_void>();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0
            || token.is_null()
        {
            return Err(format!("无法读取代理令牌（Win32 {}）", win32_error_code()));
        }
        Ok(OwnedHandle::from_raw_handle(token as isize as _))
    }
}

pub fn current_agent_identity() -> Result<TokenIdentity, String> {
    let token = open_current_process_token()?;
    token_identity(token.as_raw_handle() as isize)
}

pub fn current_account_sid() -> String {
    current_agent_identity().map(|identity| identity.sid).unwrap_or_default()
}

fn linked_token_handle(token: isize) -> Result<OwnedHandle, String> {
    unsafe {
        let mut linked = 0isize;
        let mut returned = 0u32;
        let ok = GetTokenInformation(
            token as *mut c_void,
            TOKEN_LINKED_TOKEN,
            (&mut linked as *mut isize).cast::<c_void>(),
            std::mem::size_of::<isize>() as u32,
            &mut returned,
        );
        if ok == 0 || returned as usize != std::mem::size_of::<isize>() || linked == 0
            || linked == INVALID_HANDLE_VALUE
        {
            return Err(format!(
                "代理已提升但缺少同一账户的关联普通令牌（Win32 {}）",
                win32_error_code()
            ));
        }
        Ok(OwnedHandle::from_raw_handle(linked as _))
    }
}

fn linked_current_token_identity() -> Result<(OwnedHandle, TokenIdentity), String> {
    let token = open_current_process_token()?;
    let linked = linked_token_handle(token.as_raw_handle() as isize)?;
    let identity = token_identity(linked.as_raw_handle() as isize)?;
    Ok((linked, identity))
}

fn process_image(handle: isize) -> Option<String> {
    let mut buffer = vec![0u16; 32768];
    let mut len = buffer.len() as u32;
    let ok = unsafe { QueryFullProcessImageNameW(handle, 0, buffer.as_mut_ptr(), &mut len) };
    (ok != 0 && len != 0).then(|| String::from_utf16_lossy(&buffer[..len as usize]))
}

fn comparable_path(value: &str) -> String {
    let resolved = std::fs::canonicalize(value).unwrap_or_else(|_| value.into());
    let text = resolved.to_string_lossy();
    let text = text.strip_prefix(r"\\?\").unwrap_or(&text);
    if let Some(rest) = text.strip_prefix("UNC\\") {
        format!(r"\\{}", rest.to_lowercase())
    } else {
        text.to_lowercase()
    }
}

fn same_path(left: &str, right: &str) -> bool {
    !left.is_empty() && !right.is_empty() && comparable_path(left) == comparable_path(right)
}

fn query_process_identity(process: isize, pid: u32) -> Result<ProcessIdentity, String> {
    let session = wts::query_process_session_id(pid)
        .map_err(|code| format!("无法读取 MAS Worker 登录会话（Win32 {code}）"))?;
    let image = process_image(process).ok_or_else(|| "无法读取 MAS Worker 解释器路径".to_string())?;
    let token = unsafe {
        let mut token = std::ptr::null_mut::<c_void>();
        if OpenProcessToken(process as *mut c_void, TOKEN_QUERY, &mut token) == 0
            || token.is_null()
        {
            return Err(format!("无法读取 MAS Worker 令牌（Win32 {}）", win32_error_code()));
        }
        OwnedHandle::from_raw_handle(token as isize as _)
    };
    Ok(ProcessIdentity {
        token: token_identity(token.as_raw_handle() as isize)?,
        session,
        image,
    })
}

pub fn verify_pipe_process(
    pid: u32,
    expected_image: &str,
    privilege: ExecutionPrivilege,
) -> Result<(), String> {
    if pid == 0 {
        return Err("MAS 管道客户端进程标识无效".to_string());
    }
    let agent = current_agent_identity()?;
    let agent_session = wts::query_process_session_id(std::process::id())
        .map_err(|code| format!("无法读取代理登录会话（Win32 {code}）"))?;
    if agent_session == 0 {
        return Err("代理未运行在交互用户会话中".to_string());
    }
    let expected_elevated = privilege == ExecutionPrivilege::InheritAdmin;
    if expected_elevated && !agent.elevated {
        return Err("受信插件需要已提升的会话代理".to_string());
    }
    let process = unsafe {
        let handle = crate::proc::open_process_for_query(pid)
            .map_err(|code| format!("无法打开 MAS Worker 进程（Win32 {code}）"))?;
        OwnedHandle::from_raw_handle(handle as _)
    };
    let actual = query_process_identity(process.as_raw_handle() as isize, pid)?;
    let expected = TokenIdentity {
        sid: agent.sid,
        elevated: expected_elevated,
        is_system: false,
    };
    verify_child_identity(&actual, &expected, agent_session, expected_image)
}

fn is_python_environment_variable(name: &str) -> bool {
    let upper = name.to_ascii_uppercase();
    upper.starts_with("PYTHON")
        || upper == "__PYVENV_LAUNCHER__"
        || upper == "_PYTHON_SYSCONFIGDATA_NAME"
}

fn filtered_environment(
    vars: impl IntoIterator<Item = (OsString, OsString)>,
) -> Vec<(OsString, OsString)> {
    let mut vars: Vec<(OsString, OsString)> = vars
        .into_iter()
        .filter(|(name, _)| !is_python_environment_variable(&name.to_string_lossy()))
        .collect();
    vars.sort_by(|left, right| {
        left.0
            .to_string_lossy()
            .to_ascii_lowercase()
            .cmp(&right.0.to_string_lossy().to_ascii_lowercase())
    });
    vars
}

fn environment_block(vars: impl IntoIterator<Item = (OsString, OsString)>) -> Vec<u16> {
    let vars = filtered_environment(vars);
    let mut block = Vec::new();
    for (name, value) in vars {
        block.extend(name.encode_wide());
        block.push(b'=' as u16);
        block.extend(value.encode_wide());
        block.push(0);
    }
    block.push(0);
    block
}

fn quote_argument(value: &str) -> String {
    if value.is_empty() {
        return "\"\"".to_string();
    }
    if !value.chars().any(|ch| ch == ' ' || ch == '\t' || ch == '"' || ch == '\n' || ch == '\r') {
        return value.to_string();
    }
    let mut out = String::from("\"");
    let mut backslashes = 0usize;
    for ch in value.chars() {
        if ch == '\\' {
            backslashes += 1;
            continue;
        }
        if ch == '"' {
            out.push_str(&"\\".repeat(backslashes * 2 + 1));
            out.push('"');
            backslashes = 0;
        } else {
            out.push_str(&"\\".repeat(backslashes));
            backslashes = 0;
            out.push(ch);
        }
    }
    out.push_str(&"\\".repeat(backslashes * 2));
    out.push('"');
    out
}

fn command_line(file: &str, arguments: &[String]) -> String {
    let mut parts = Vec::with_capacity(arguments.len() + 1);
    parts.push(quote_argument(file));
    parts.extend(arguments.iter().map(|argument| quote_argument(argument)));
    parts.join(" ")
}

fn wide(value: &str) -> Vec<u16> {
    value.encode_utf16().chain(std::iter::once(0)).collect()
}

fn mark_inheritable(handle: isize) -> Result<(), String> {
    if unsafe { SetHandleInformation(handle, HANDLE_FLAG_INHERIT, HANDLE_FLAG_INHERIT) } == 0 {
        Err(format!("SetHandleInformation 失败（Win32 {}）", win32_error_code()))
    } else {
        Ok(())
    }
}

fn abort_started_process(process: &OwnedHandle, job: &OwnedHandle, pid: u32) {
    let process_handle = process.as_raw_handle() as isize;
    unsafe {
        let _ = TerminateProcess(process_handle, 1);
        let _ = WaitForSingleObject(process_handle, 2_000);
    }
    let _ = proc::terminate_job(job, pid);
}

pub fn start_worker_process(
    file: &str,
    arguments: &[String],
    working_directory: &str,
    stderr: &File,
    privilege: ExecutionPrivilege,
    report: &mut impl FnMut(&'static str, i32),
) -> Result<StartedWorker, StartError> {
    if arguments.iter().any(|argument| argument == "--mas-community")
        && privilege != ExecutionPrivilege::Ordinary
    {
        report("mas_worker_identity_rejected", 0);
        return Err(StartError::Failed("社区 MAS 插件只能使用普通权限档".to_string()));
    }
    let agent = current_agent_identity().map_err(|message| {
        report("mas_worker_identity_failed", 0);
        StartError::Failed(format!("无法核对代理执行身份：{message}"))
    })?;
    let agent_session = wts::query_process_session_id(std::process::id()).map_err(|code| {
        report("mas_worker_identity_failed", code as i32);
        StartError::Failed(format!("无法读取代理登录会话（Win32 {code}）"))
    })?;
    let linked = if privilege == ExecutionPrivilege::Ordinary && agent.elevated {
        Some(linked_current_token_identity().map_err(|message| {
            report("mas_worker_identity_failed", 0);
            StartError::Failed(message)
        })?)
    } else {
        None
    };
    let plan = select_launch_identity(
        privilege,
        &agent,
        linked.as_ref().map(|(_, identity)| identity),
        agent_session,
        &agent.sid,
        agent_session,
    )
    .map_err(|message| {
        report("mas_worker_identity_rejected", 0);
        StartError::Failed(message)
    })?;
    let job = proc::create_kill_on_close_job().map_err(|message| {
        report("mas_worker_job_failed", 0);
        StartError::Failed(format!("无法创建 MAS Worker 作业对象：{message}"))
    })?;

    let null = OpenOptions::new().read(true).write(true).open("NUL").map_err(|error| {
        report("mas_worker_spawn_failed", error.raw_os_error().unwrap_or(-1));
        StartError::Failed(format!("无法打开 MAS Worker 空标准流：{error}"))
    })?;
    if let Err(message) = mark_inheritable(null.as_raw_handle() as isize)
        .and_then(|_| mark_inheritable(stderr.as_raw_handle() as isize))
    {
        report("mas_worker_spawn_failed", 0);
        return Err(StartError::Failed(message));
    }

    let application = wide(file);
    let command_text = command_line(file, arguments);
    let mut command = wide(&command_text);
    let directory = wide(working_directory);
    let environment = environment_block(std::env::vars_os());
    let mut startup = StartupInfoW::default();
    startup.dw_flags = STARTF_USESTDHANDLES;
    startup.h_std_input = null.as_raw_handle() as isize;
    startup.h_std_output = null.as_raw_handle() as isize;
    startup.h_std_error = stderr.as_raw_handle() as isize;
    let mut process_info = ProcessInformation::default();
    let flags = CREATE_NO_WINDOW | CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT;
    let created = unsafe {
        if plan.source == TokenSource::Linked {
            let token = linked
                .as_ref()
                .map(|(handle, _)| handle.as_raw_handle() as isize)
                .unwrap_or(0);
            CreateProcessWithTokenW(
                token,
                0,
                application.as_ptr(),
                command.as_mut_ptr(),
                flags,
                environment.as_ptr().cast::<c_void>(),
                directory.as_ptr(),
                &startup,
                &mut process_info,
            )
        } else {
            CreateProcessW(
                application.as_ptr(),
                command.as_mut_ptr(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                1,
                flags,
                environment.as_ptr().cast::<c_void>(),
                directory.as_ptr(),
                &startup,
                &mut process_info,
            )
        }
    };
    if created == 0 || process_info.pid == 0 || process_info.h_process == 0 || process_info.h_thread == 0 {
        let code = win32_error_code();
        if process_info.h_process != 0 {
            unsafe { CloseHandle(process_info.h_process); }
        }
        if process_info.h_thread != 0 {
            unsafe { CloseHandle(process_info.h_thread); }
        }
        report("mas_worker_spawn_failed", code);
        return Err(StartError::Failed(format!("启动 MAS Worker 失败（Win32 {code}）")));
    }
    let pid = process_info.pid;
    let process = unsafe { OwnedHandle::from_raw_handle(process_info.h_process as _) };
    let thread = unsafe { OwnedHandle::from_raw_handle(process_info.h_thread as _) };
    let process_handle = process.as_raw_handle() as isize;

    if let Err(message) = proc::assign_process_to_job(&job, process_handle) {
        report("mas_worker_job_assign_failed", 0);
        abort_started_process(&process, &job, pid);
        return Err(StartError::Failed(format!("MAS Worker 作业对象约束失败：{message}")));
    }
    match proc::is_process_in_job(&job, process_handle) {
        Ok(true) => {}
        Ok(false) => {
            report("mas_worker_job_assign_failed", 0);
            abort_started_process(&process, &job, pid);
            return Err(StartError::Failed("MAS Worker 未受作业对象托管".to_string()));
        }
        Err(message) => {
            report("mas_worker_job_assign_failed", 0);
            abort_started_process(&process, &job, pid);
            return Err(StartError::Failed(format!("无法核对 MAS Worker 作业对象：{message}")));
        }
    }

    let actual = match query_process_identity(process_handle, pid) {
        Ok(identity) => identity,
        Err(message) => {
            report("mas_worker_identity_rejected", 0);
            abort_started_process(&process, &job, pid);
            return Err(StartError::Failed(format!("MAS Worker 创建后身份校验失败：{message}")));
        }
    };
    if let Err(message) = verify_child_identity(&actual, &plan.identity, agent_session, file) {
        report("mas_worker_identity_rejected", 0);
        abort_started_process(&process, &job, pid);
        return Err(StartError::Failed(format!("MAS Worker 创建后身份校验失败：{message}")));
    }

    let resumed = unsafe { ResumeThread(thread.as_raw_handle() as isize) };
    if resumed == RESUME_FAILED {
        let code = win32_error_code();
        report("mas_worker_resume_failed", code);
        abort_started_process(&process, &job, pid);
        return Err(StartError::Failed(format!("恢复 MAS Worker 执行失败（Win32 {code}）")));
    }
    drop(thread);

    Ok(StartedWorker {
        owner: ProcessOwner::Managed { pid, handle: process, job },
        identity: StartedIdentity {
            pid,
            sid: actual.token.sid,
            elevated: actual.token.elevated,
            session: actual.session,
        },
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::os::windows::process::CommandExt;
    use std::process::{Command, Stdio};
    use std::time::{Duration, Instant};

    fn ordinary(sid: &str) -> TokenIdentity {
        TokenIdentity { sid: sid.to_string(), elevated: false, is_system: false }
    }

    fn elevated(sid: &str) -> TokenIdentity {
        TokenIdentity { sid: sid.to_string(), elevated: true, is_system: false }
    }

    fn process_identity(token: TokenIdentity, session: u32, image: &str) -> ProcessIdentity {
        ProcessIdentity { token, session, image: image.to_string() }
    }

    #[test]
    fn admin_profile_requires_elevated_same_target_and_interactive_session() {
        let sid = "S-1-5-21-1";
        let expected = elevated(sid);
        let plan = select_launch_identity(
            ExecutionPrivilege::InheritAdmin,
            &expected,
            None,
            4,
            sid,
            4,
        )
        .unwrap();
        assert_eq!(plan.source, TokenSource::Current);
        assert_eq!(plan.identity, expected);

        assert!(select_launch_identity(
            ExecutionPrivilege::InheritAdmin,
            &ordinary(sid),
            None,
            4,
            sid,
            4,
        )
        .unwrap_err()
        .contains("未以管理员运行"));
        assert!(select_launch_identity(
            ExecutionPrivilege::InheritAdmin,
            &expected,
            None,
            4,
            "S-1-5-21-2",
            4,
        )
        .unwrap_err()
        .contains("账户与任务目标不一致"));
        assert!(select_launch_identity(
            ExecutionPrivilege::InheritAdmin,
            &expected,
            None,
            4,
            sid,
            7,
        )
        .unwrap_err()
        .contains("登录会话"));
        assert!(select_launch_identity(
            ExecutionPrivilege::InheritAdmin,
            &elevated(LOCAL_SYSTEM_SID),
            None,
            4,
            LOCAL_SYSTEM_SID,
            4,
        )
        .unwrap_err()
        .contains("系统服务身份"));
    }

    #[test]
    fn ordinary_profile_uses_linked_token_and_never_falls_back() {
        let sid = "S-1-5-21-1";
        let admin = elevated(sid);
        let linked = ordinary(sid);
        let plan = select_launch_identity(
            ExecutionPrivilege::Ordinary,
            &admin,
            Some(&linked),
            4,
            sid,
            4,
        )
        .unwrap();
        assert_eq!(plan.source, TokenSource::Linked);
        assert!(!plan.identity.elevated);

        assert!(select_launch_identity(
            ExecutionPrivilege::Ordinary,
            &admin,
            None,
            4,
            sid,
            4,
        )
        .unwrap_err()
        .contains("关联普通令牌"));
        assert!(select_launch_identity(
            ExecutionPrivilege::Ordinary,
            &admin,
            Some(&elevated(sid)),
            4,
            sid,
            4,
        )
        .unwrap_err()
        .contains("仍为管理员令牌"));
        assert!(select_launch_identity(
            ExecutionPrivilege::Ordinary,
            &admin,
            Some(&ordinary("S-1-5-21-2")),
            4,
            sid,
            4,
        )
        .unwrap_err()
        .contains("账户与代理不一致"));

        let plan = select_launch_identity(
            ExecutionPrivilege::Ordinary,
            &linked,
            None,
            4,
            sid,
            4,
        )
        .unwrap();
        assert_eq!(plan.source, TokenSource::Current);
    }

    #[test]
    fn post_create_identity_must_match_sid_elevation_session_and_image() {
        let sid = "S-1-5-21-1";
        let expected = elevated(sid);
        let image = r"C:\Program Files\Yomori.Components\MAS\mas-runtime\hash\python.exe";
        let valid = process_identity(expected.clone(), 4, image);
        assert!(verify_child_identity(&valid, &expected, 4, image).is_ok());

        assert!(verify_child_identity(
            &process_identity(ordinary(sid), 4, image),
            &expected,
            4,
            image,
        )
        .unwrap_err()
        .contains("未继承管理员令牌"));
        assert!(verify_child_identity(
            &process_identity(elevated("S-1-5-21-2"), 4, image),
            &expected,
            4,
            image,
        )
        .unwrap_err()
        .contains("账户与代理不一致"));
        assert!(verify_child_identity(
            &process_identity(expected.clone(), 7, image),
            &expected,
            4,
            image,
        )
        .unwrap_err()
        .contains("登录会话"));
        assert!(verify_child_identity(
            &process_identity(expected.clone(), 4, r"C:\temp\python.exe"),
            &expected,
            4,
            image,
        )
        .unwrap_err()
        .contains("解释器路径"));
    }

    #[test]
    fn worker_environment_removes_inherited_python_overrides() {
        let vars = filtered_environment(vec![
            (OsString::from("PATH"), OsString::from(r"C:\Windows")),
            (OsString::from("PYTHONPATH"), OsString::from(r"C:\overlap")),
            (OsString::from("PYTHONHOME"), OsString::from(r"C:\other")),
            (OsString::from("PYTHONSTARTUP"), OsString::from(r"C:\hook.py")),
            (OsString::from("__PYVENV_LAUNCHER__"), OsString::from("x.exe")),
            (OsString::from("LOCALAPPDATA"), OsString::from(r"C:\Users\a\AppData\Local")),
        ]);
        let names: Vec<String> = vars
            .iter()
            .map(|(name, _)| name.to_string_lossy().to_string())
            .collect();
        assert_eq!(names, vec!["LOCALAPPDATA", "PATH"]);
        let block = environment_block(vec![
            (OsString::from("PYTHONPATH"), OsString::from("bad")),
            (OsString::from("A"), OsString::from("1")),
        ]);
        let text = String::from_utf16_lossy(&block);
        assert!(text.contains("A=1"));
        assert!(!text.contains("PYTHONPATH"));
    }

    #[test]
    fn managed_spawn_uses_verified_ordinary_token_or_rejects_missing_linked_token() {
        let nanos = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|value| value.as_nanos())
            .unwrap_or(0);
        let root = std::env::temp_dir().join(format!(
            "yomori-mas-worker-spawn-{}-{nanos}",
            std::process::id()
        ));
        std::fs::create_dir_all(&root).unwrap();
        let log_path = root.join("stderr.log");
        let stderr = OpenOptions::new()
            .create(true)
            .write(true)
            .open(&log_path)
            .unwrap();
        let comspec = std::env::var_os("ComSpec")
            .map(std::path::PathBuf::from)
            .unwrap_or_else(|| std::path::PathBuf::from(r"C:\Windows\System32\cmd.exe"));
        let args = vec!["/C".to_string(), "exit".to_string(), "0".to_string()];
        let mut stages = Vec::new();
        let result = start_worker_process(
            comspec.to_str().unwrap(),
            &args,
            root.to_str().unwrap(),
            &stderr,
            ExecutionPrivilege::Ordinary,
            &mut |stage, code| stages.push((stage, code)),
        );
        match result {
            Ok(mut started) => {
                assert!(!started.identity.elevated);
                assert_eq!(started.identity.sid, current_account_sid());
                assert_eq!(started.identity.session, wts::current_session_id().unwrap());
                assert_eq!(started.owner.wait_timeout(Duration::from_secs(10)), Some(0));
            }
            Err(StartError::Failed(message)) if message.contains("关联普通令牌") => {
                eprintln!("当前测试进程没有关联普通令牌，已验证拒绝回退：{message}");
            }
            Err(error) => panic!("无法启动受管 MAS 测试进程：{error}"),
        }
        assert!(!stages
            .iter()
            .any(|(stage, _)| *stage == "mas_worker_identity_rejected"));
        let _ = std::fs::remove_dir_all(root);
    }

    #[test]
    fn pipe_verification_accepts_only_the_matching_process_profile() {
        let agent = current_agent_identity().unwrap();
        let privilege = if agent.elevated {
            ExecutionPrivilege::InheritAdmin
        } else {
            ExecutionPrivilege::Ordinary
        };
        let image = std::env::current_exe().unwrap();
        verify_pipe_process(
            std::process::id(),
            image.to_str().unwrap(),
            privilege,
        )
        .unwrap();
    }

    #[test]
    fn job_object_blocks_breakaway_and_reaps_child_tree() {
        let job = proc::create_kill_on_close_job().unwrap();
        let flags = proc::job_limit_flags(&job).unwrap();
        assert_ne!(flags & proc::JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, 0);
        assert_eq!(
            flags
                & (proc::JOB_OBJECT_LIMIT_BREAKAWAY_OK
                    | proc::JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK),
            0
        );

        let mut child = Command::new("cmd.exe")
            .args(["/C", "cmd.exe", "/C", "ping", "-n", "30", "127.0.0.1", ">NUL"])
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .creation_flags(CREATE_NO_WINDOW)
            .spawn()
            .unwrap();
        let pid = child.id();
        let process = child.as_raw_handle() as isize;
        proc::assign_process_to_job(&job, process).unwrap();
        assert!(proc::is_process_in_job(&job, process).unwrap());
        std::thread::sleep(Duration::from_millis(150));

        let result = proc::terminate_job(&job, pid);
        assert!(result.ok, "{}", result.detail);
        let deadline = Instant::now() + Duration::from_secs(5);
        loop {
            if child.try_wait().unwrap().is_some() {
                break;
            }
            if Instant::now() >= deadline {
                let _ = child.kill();
                panic!("作业对象未结束 MAS 测试进程树");
            }
            std::thread::sleep(Duration::from_millis(25));
        }
        assert!(proc::terminate_process_tree(pid).ok);
    }
}
