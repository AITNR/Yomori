// 远端 MAS 执行传输。
//
// 控制器只通过已认证的代理会话收发 mas_data / mas_ack / mas_ready / mas_closed。
// 目标代理按任务启动隔离的 Python Worker，并在私有命名管道与代理会话之间做有界
// 双向桥接；每个执行绑定执行 ID、命令 ID 和登录会话，取消或断连都会回收进程树。

use crate::log::AgentLog;
use crate::proto::Frame;
use crate::session::SessionOutput;
use std::collections::HashMap;
use std::ffi::c_void;
use std::io;
use std::os::windows::ffi::OsStrExt;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicIsize, Ordering};
use std::sync::mpsc::{self, Receiver, SyncSender, TrySendError};
use std::sync::{Arc, Condvar, Mutex, Weak};
use std::thread;

pub const MAS_CHUNK_BYTES: usize = 64 * 1024;
pub const MAS_WINDOW: i64 = 4;
pub const MAS_INBOUND_CAPACITY: usize = (MAS_WINDOW as usize) * 2;
const MAX_MAS_FRAME_BYTES: usize = 32 * 1024 * 1024;

const INVALID_HANDLE: isize = -1;
const PIPE_ACCESS_DUPLEX: u32 = 0x0000_0003;
const FILE_FLAG_FIRST_PIPE_INSTANCE: u32 = 0x0008_0000;
const FILE_FLAG_OVERLAPPED: u32 = 0x4000_0000;
const ERROR_IO_PENDING: u32 = 997;
const PIPE_ACCESS_DUPLEX_OVERLAPPED: u32 = PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED;
const PIPE_REJECT_REMOTE_CLIENTS: u32 = 0x0000_0008;
const ERROR_PIPE_CONNECTED: u32 = 535;
const ERROR_OPERATION_ABORTED: u32 = 995;
const ERROR_BROKEN_PIPE: u32 = 109;
const ERROR_NO_DATA: u32 = 232;
const TOKEN_QUERY: u32 = 0x0008;
const TOKEN_USER: i32 = 1;
const TOKEN_ELEVATION: i32 = 20;
const PROCESS_QUERY_LIMITED_INFORMATION: u32 = 0x1000;

#[link(name = "kernel32")]
unsafe extern "system" {
    fn CreateNamedPipeW(
        name: *const u16,
        open_mode: u32,
        pipe_mode: u32,
        max_instances: u32,
        out_buffer_size: u32,
        in_buffer_size: u32,
        default_timeout: u32,
        attributes: *mut c_void,
    ) -> isize;
    fn ConnectNamedPipe(handle: isize, overlapped: *mut c_void) -> i32;
    fn ReadFile(handle: isize, buffer: *mut u8, length: u32, read: *mut u32, overlapped: *mut c_void) -> i32;
    fn WriteFile(handle: isize, buffer: *const u8, length: u32, written: *mut u32, overlapped: *mut c_void) -> i32;
    fn CancelIoEx(handle: isize, overlapped: *mut c_void) -> i32;
    fn GetNamedPipeClientProcessId(handle: isize, pid: *mut u32) -> i32;
    fn GetCurrentProcess() -> isize;
    fn OpenProcess(access: u32, inherit: i32, pid: u32) -> isize;
    fn QueryFullProcessImageNameW(handle: isize, flags: u32, path: *mut u16, size: *mut u32) -> i32;
    fn CloseHandle(handle: isize) -> i32;
    fn CreateEventW(attributes: *mut c_void, manual_reset: i32, initial_state: i32, name: *const u16) -> isize;
    fn ResetEvent(handle: isize) -> i32;
    fn WaitForSingleObject(handle: isize, milliseconds: u32) -> u32;
    fn GetOverlappedResult(handle: isize, overlapped: *mut c_void, transferred: *mut u32, wait: i32) -> i32;
    fn LocalFree(ptr: *mut c_void) -> *mut c_void;
}

#[link(name = "advapi32")]
unsafe extern "system" {
    fn OpenProcessToken(process: isize, access: u32, token: *mut isize) -> i32;
    fn GetTokenInformation(token: isize, class: i32, info: *mut c_void, len: u32, returned: *mut u32) -> i32;
    fn ConvertSidToStringSidW(sid: *mut c_void, text: *mut *mut u16) -> i32;
}

fn last_error() -> u32 {
    io::Error::last_os_error().raw_os_error().unwrap_or(-1) as u32
}

fn valid_sid_text(value: &str) -> bool {
    if value.len() > 184 {
        return false;
    }
    let Some(rest) = value.strip_prefix("S-1-") else {
        return false;
    };
    if rest.is_empty() {
        return false;
    }
    rest.split('-').all(|part| {
        !part.is_empty() && part.len() <= 10 && part.bytes().all(|byte| byte.is_ascii_digit())
    })
}

fn valid_execution_id(value: &str) -> bool {
    value.len() == 32
        && value
            .bytes()
            .all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
}

fn valid_digest(value: &str) -> bool {
    value.len() == 64
        && value.bytes().all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
}

struct RunPolicy {
    package: String,
    module: String,
    plugin_hash: String,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum ControllerPhase {
    AwaitHello,
    AwaitRun,
    Running,
}

fn valid_handshake_token(value: &serde_json::Value) -> bool {
    value.as_str().is_some_and(|token| {
        !token.is_empty()
            && token.len() <= 128
            && token.bytes().all(|byte| (32..=126).contains(&byte))
    })
}

fn validate_controller_frame_with<F>(
    value: &serde_json::Value,
    policy: &RunPolicy,
    phase: &mut ControllerPhase,
    verify_run: F,
) -> Result<(), String>
where
    F: FnOnce(&serde_json::Value, &RunPolicy) -> Result<(), String>,
{
    let frame_type = value.get("type").and_then(serde_json::Value::as_str)
        .ok_or_else(|| "MAS Worker 请求帧缺少类型".to_string())?;
    match *phase {
        ControllerPhase::AwaitHello => {
            if frame_type != "hello" {
                return Err("MAS Worker 首帧不是 hello 握手请求".to_string());
            }
            if value.get("version").and_then(serde_json::Value::as_i64) != Some(1) {
                return Err("MAS Worker 握手协议版本不受支持".to_string());
            }
            if !valid_handshake_token(value.get("token").unwrap_or(&serde_json::Value::Null)) {
                return Err("MAS Worker 握手令牌无效".to_string());
            }
            *phase = ControllerPhase::AwaitRun;
        }
        ControllerPhase::AwaitRun => {
            if frame_type == "hello" {
                return Err("重复的 MAS hello 握手请求".to_string());
            }
            if frame_type != "run" {
                return Err("MAS Worker 在 run 请求前收到乱序帧".to_string());
            }
            verify_run(value, policy)?;
            *phase = ControllerPhase::Running;
        }
        ControllerPhase::Running => {
            if frame_type == "hello" {
                return Err("重复的 MAS hello 握手请求".to_string());
            }
            if frame_type == "run" {
                return Err("重复的 MAS run 请求".to_string());
            }
        }
    }
    Ok(())
}

fn validate_controller_frame(
    value: &serde_json::Value,
    policy: &RunPolicy,
    phase: &mut ControllerPhase,
) -> Result<(), String> {
    validate_controller_frame_with(value, policy, phase, |value, policy| {
        crate::mas_assets::verify_remote_run_request(
            value,
            &policy.package,
            &policy.module,
            &policy.plugin_hash,
        )
    })
}

fn token_user_sid(token: isize) -> String {
    unsafe {
        let mut needed = 0u32;
        GetTokenInformation(token, TOKEN_USER, std::ptr::null_mut(), 0, &mut needed);
        if needed == 0 {
            return String::new();
        }
        let words = (needed as usize + std::mem::size_of::<usize>() - 1) / std::mem::size_of::<usize>();
        let mut buffer = vec![0usize; words];
        if GetTokenInformation(
            token,
            TOKEN_USER,
            buffer.as_mut_ptr().cast::<c_void>(),
            needed,
            &mut needed,
        ) == 0
        {
            return String::new();
        }
        let sid = *(buffer.as_ptr() as *const *mut c_void);
        if sid.is_null() {
            return String::new();
        }
        let mut text: *mut u16 = std::ptr::null_mut();
        if ConvertSidToStringSidW(sid, &mut text) == 0 || text.is_null() {
            return String::new();
        }
        let mut len = 0usize;
        while *text.add(len) != 0 {
            len += 1;
        }
        let value = String::from_utf16_lossy(std::slice::from_raw_parts(text, len));
        LocalFree(text.cast::<c_void>());
        value
    }
}

fn token_is_elevated(token: isize) -> Option<bool> {
    let mut value = 0u32;
    let mut returned = 0u32;
    let ok = unsafe {
        GetTokenInformation(
            token,
            TOKEN_ELEVATION,
            (&mut value as *mut u32).cast::<c_void>(),
            4,
            &mut returned,
        )
    };
    (ok != 0 && returned == 4).then_some(value != 0)
}

fn process_image(handle: isize) -> Option<String> {
    let mut buffer = vec![0u16; 32768];
    let mut len = buffer.len() as u32;
    let ok = unsafe { QueryFullProcessImageNameW(handle, 0, buffer.as_mut_ptr(), &mut len) };
    if ok == 0 || len == 0 {
        return None;
    }
    Some(String::from_utf16_lossy(&buffer[..len as usize]))
}

fn comparable_path(value: &str) -> String {
    let resolved = std::fs::canonicalize(value).unwrap_or_else(|_| PathBuf::from(value));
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

/// 当前代理账户的 SID。读取失败时返回空串，由握手消费方拒绝跨机执行。
pub fn current_account_sid() -> String {
    unsafe {
        let mut token: isize = 0;
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 || token == 0 {
            return String::new();
        }
        let sid = token_user_sid(token);
        CloseHandle(token);
        if valid_sid_text(&sid) { sid } else { String::new() }
    }
}

fn verify_pipe_client(pid: u32, expected_python: &str) -> Result<(), String> {
    if pid == 0 {
        return Err("MAS 管道客户端进程标识无效".to_string());
    }
    let Some(agent_session) = crate::wts::current_session_id() else {
        return Err("无法读取代理登录会话".to_string());
    };
    let Some(client_session) = crate::wts::process_session_id(pid) else {
        return Err("无法读取 MAS Worker 登录会话".to_string());
    };
    if agent_session != client_session {
        return Err("MAS Worker 登录会话与代理不一致".to_string());
    }
    let expected_sid = current_account_sid();
    if expected_sid.is_empty() {
        return Err("无法读取代理账户 SID".to_string());
    }
    let handle = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if handle == 0 {
        return Err(format!("无法打开 MAS Worker 进程（Win32 {}）", last_error()));
    }
    let outcome = (|| -> Result<(), String> {
        let mut token: isize = 0;
        if unsafe { OpenProcessToken(handle, TOKEN_QUERY, &mut token) } == 0 || token == 0 {
            return Err(format!("无法读取 MAS Worker 令牌（Win32 {}）", last_error()));
        }
        let outcome = (|| -> Result<(), String> {
            let sid = token_user_sid(token);
            if !valid_sid_text(&sid) || !sid.eq_ignore_ascii_case(&expected_sid) {
                return Err("MAS Worker 账户与代理不一致".to_string());
            }
            match token_is_elevated(token) {
                Some(false) => {}
                Some(true) => return Err("MAS Worker 需要普通用户令牌".to_string()),
                None => return Err("无法核对 MAS Worker 令牌提权状态".to_string()),
            }
            let image = process_image(handle).ok_or_else(|| "无法读取 MAS Worker 解释器路径".to_string())?;
            if !same_path(&image, expected_python) {
                return Err("MAS Worker 解释器路径与组件不符".to_string());
            }
            Ok(())
        })();
        unsafe { CloseHandle(token); }
        outcome
    })();
    unsafe { CloseHandle(handle); }
    outcome
}

pub struct RemotePipe {
    pub name: String,
    pub handle: isize,
}

pub fn close_pipe(handle: isize) {
    if handle != 0 && handle != INVALID_HANDLE {
        unsafe { CloseHandle(handle); }
    }
}

pub fn create_named_pipe(execution_id: &str) -> Result<RemotePipe, String> {
    if !valid_execution_id(execution_id) {
        return Err("MAS 执行标识无效".to_string());
    }
    let mut name = String::from("YomoriMas_");
    for byte in crate::secret::random_bytes(16) {
        name.push_str(&format!("{byte:02x}"));
    }
    let full = format!(r"\\.\pipe\{name}");
    let wide: Vec<u16> = std::ffi::OsStr::new(&full).encode_wide().chain(Some(0)).collect();
    let handle = unsafe {
        CreateNamedPipeW(
            wide.as_ptr(),
            PIPE_ACCESS_DUPLEX_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
            PIPE_REJECT_REMOTE_CLIENTS,
            1,
            MAS_CHUNK_BYTES as u32,
            MAS_CHUNK_BYTES as u32,
            0,
            std::ptr::null_mut(),
        )
    };
    if handle == INVALID_HANDLE || handle == 0 {
        return Err(format!("无法创建 MAS 远端命名管道（Win32 {}）", last_error()));
    }
    Ok(RemotePipe { name, handle })
}

#[repr(C)]
struct Overlapped {
    internal: usize,
    internal_high: usize,
    offset: u32,
    offset_high: u32,
    h_event: isize,
}

impl Overlapped {
    fn new(event: isize) -> Self {
        Self { internal: 0, internal_high: 0, offset: 0, offset_high: 0, h_event: event }
    }
}

struct Event(isize);

impl Event {
    fn new() -> Result<Self, u32> {
        let handle = unsafe { CreateEventW(std::ptr::null_mut(), 1, 0, std::ptr::null()) };
        if handle == 0 || handle == INVALID_HANDLE {
            Err(last_error())
        } else {
            Ok(Self(handle))
        }
    }

    fn handle(&self) -> isize {
        self.0
    }
}

impl Drop for Event {
    fn drop(&mut self) {
        unsafe { CloseHandle(self.0); }
    }
}

/// 等待重叠 I/O 完成；取消时先 CancelIoEx 并等内核释放 OVERLAPPED，避免栈上结构被异步访问。
fn wait_overlapped(
    handle: isize,
    event: isize,
    overlapped: &mut Overlapped,
    execution: &Execution,
) -> Result<u32, u32> {
    loop {
        if execution.is_closed() {
            unsafe {
                CancelIoEx(handle, overlapped as *mut Overlapped as *mut c_void);
                let mut transferred = 0u32;
                GetOverlappedResult(
                    handle,
                    overlapped as *mut Overlapped as *mut c_void,
                    &mut transferred,
                    1,
                );
            }
            return Err(ERROR_OPERATION_ABORTED);
        }
        let waited = unsafe { WaitForSingleObject(event, 25) };
        if waited == 0 {
            let mut transferred = 0u32;
            if unsafe {
                GetOverlappedResult(
                    handle,
                    overlapped as *mut Overlapped as *mut c_void,
                    &mut transferred,
                    0,
                )
            } != 0
            {
                return Ok(transferred);
            }
            return Err(last_error());
        }
    }
}

fn connect_pipe(handle: isize, event: isize, execution: &Execution) -> Result<(), u32> {
    let mut overlapped = Overlapped::new(event);
    unsafe { ResetEvent(event); }
    let ok = unsafe {
        ConnectNamedPipe(handle, &mut overlapped as *mut Overlapped as *mut c_void)
    };
    if ok != 0 {
        return Ok(());
    }
    let code = last_error();
    if code == ERROR_PIPE_CONNECTED {
        return Ok(());
    }
    if code != ERROR_IO_PENDING {
        return Err(code);
    }
    wait_overlapped(handle, event, &mut overlapped, execution).map(|_| ())
}

fn read_pipe(
    handle: isize,
    buffer: &mut [u8],
    event: isize,
    execution: &Execution,
) -> Result<usize, u32> {
    let mut overlapped = Overlapped::new(event);
    unsafe { ResetEvent(event); }
    let mut read = 0u32;
    let ok = unsafe {
        ReadFile(
            handle,
            buffer.as_mut_ptr(),
            buffer.len() as u32,
            &mut read,
            &mut overlapped as *mut Overlapped as *mut c_void,
        )
    };
    if ok != 0 {
        return Ok(read as usize);
    }
    let code = last_error();
    if code != ERROR_IO_PENDING {
        return Err(code);
    }
    wait_overlapped(handle, event, &mut overlapped, execution).map(|count| count as usize)
}

fn write_all_pipe(
    handle: isize,
    data: &[u8],
    event: isize,
    execution: &Execution,
) -> Result<(), u32> {
    let mut offset = 0usize;
    while offset < data.len() {
        let mut overlapped = Overlapped::new(event);
        unsafe { ResetEvent(event); }
        let mut written = 0u32;
        let ok = unsafe {
            WriteFile(
                handle,
                data[offset..].as_ptr(),
                (data.len() - offset) as u32,
                &mut written,
                &mut overlapped as *mut Overlapped as *mut c_void,
            )
        };
        let count = if ok != 0 {
            written
        } else {
            let code = last_error();
            if code != ERROR_IO_PENDING {
                return Err(code);
            }
            wait_overlapped(handle, event, &mut overlapped, execution)?
        };
        if count == 0 {
            return Err(ERROR_BROKEN_PIPE);
        }
        offset += count as usize;
    }
    Ok(())
}

struct FlowState {
    available: i64,
    sent: i64,
    acked: i64,
    cancelled: bool,
}

struct Flow {
    state: Mutex<FlowState>,
    wake: Condvar,
}

impl Flow {
    fn new() -> Self {
        Self {
            state: Mutex::new(FlowState { available: MAS_WINDOW, sent: 0, acked: 0, cancelled: false }),
            wake: Condvar::new(),
        }
    }

    fn acquire_seq(&self) -> Option<i64> {
        let mut state = self.state.lock().unwrap_or_else(|error| error.into_inner());
        while state.available <= 0 && !state.cancelled {
            state = self.wake.wait(state).unwrap_or_else(|error| error.into_inner());
        }
        if state.cancelled || state.sent == i64::MAX {
            return None;
        }
        state.sent += 1;
        state.available -= 1;
        Some(state.sent)
    }

    fn ack(&self, seq: i64) -> Result<(), String> {
        let mut state = self.state.lock().unwrap_or_else(|error| error.into_inner());
        if state.cancelled {
            return Err("MAS 执行流已关闭".to_string());
        }
        if seq <= state.acked || seq > state.sent {
            return Err(format!(
                "MAS 确认序号无效：已确认 {}，已发送 {}，收到 {seq}",
                state.acked, state.sent
            ));
        }
        let newly = seq - state.acked;
        state.acked = seq;
        state.available = (state.available + newly).min(MAS_WINDOW);
        self.wake.notify_all();
        Ok(())
    }

    fn cancel(&self) {
        let mut state = self.state.lock().unwrap_or_else(|error| error.into_inner());
        state.cancelled = true;
        self.wake.notify_all();
    }
}

struct Inbound {
    sender: Option<SyncSender<(i64, Vec<u8>)>>,
    next_seq: i64,
}

struct Execution {
    command_id: String,
    execution_id: String,
    spawned_pid: AtomicU32,
    pipe: AtomicIsize,
    inbound: Mutex<Inbound>,
    flow: Flow,
    closed: AtomicBool,
    output: Arc<SessionOutput>,
    transport: Weak<MasTransport>,
    log: Arc<AgentLog>,
}

impl Execution {
    fn handle(&self) -> isize {
        self.pipe.load(Ordering::SeqCst)
    }

    fn is_closed(&self) -> bool {
        self.closed.load(Ordering::SeqCst)
    }

    fn finish(&self, reason: &str, kill: bool, notify_peer: bool) {
        if self.closed.swap(true, Ordering::SeqCst) {
            return;
        }
        self.flow.cancel();
        {
            let mut inbound = self.inbound.lock().unwrap_or_else(|error| error.into_inner());
            inbound.sender.take();
        }
        if let Some(transport) = self.transport.upgrade() {
            transport.remove(&self.execution_id);
        }
        let handle = self.handle();
        if handle != 0 && handle != INVALID_HANDLE {
            unsafe { CancelIoEx(handle, std::ptr::null_mut()); }
        }
        if kill {
            let pid = self.spawned_pid.load(Ordering::SeqCst);
            if pid > 0 {
                let command_id = self.command_id.clone();
                let log = Arc::clone(&self.log);
                let reason_owned = reason.to_string();
                let _ = thread::Builder::new().name("mas-reap".into()).spawn(move || {
                    let result = crate::proc::terminate_process_tree(pid);
                    if !result.ok {
                        log.trace("agent_mas_reap_failed", &command_id, pid as i32, 0, 0);
                        log.diagnostic(&format!("回收 MAS 远端 Worker 失败：{result:?} reason={reason_owned}"));
                    }
                });
            }
        }
        if notify_peer {
            if let Err(error) = self.output.send(Frame::MasClosed {
                id: self.command_id.clone(),
                execution_id: self.execution_id.clone(),
                reason: reason.to_string(),
            }) {
                self.log.trace("agent_mas_closed_send_failed", &self.command_id, 0, error.code(), 0);
            }
        }
    }
}

impl Drop for Execution {
    fn drop(&mut self) {
        let handle = self.pipe.swap(-1, Ordering::SeqCst);
        if handle != 0 && handle != INVALID_HANDLE {
            unsafe { CloseHandle(handle); }
        }
    }
}

pub struct MasTransport {
    executions: Mutex<HashMap<String, Arc<Execution>>>,
    log: Arc<AgentLog>,
}

impl MasTransport {
    pub fn new(log: Arc<AgentLog>) -> Arc<Self> {
        Arc::new(Self { executions: Mutex::new(HashMap::new()), log })
    }

    fn lookup(&self, command_id: &str, execution_id: &str) -> Result<Arc<Execution>, String> {
        let map = self.executions.lock().unwrap_or_else(|error| error.into_inner());
        let Some(execution) = map.get(execution_id).cloned() else {
            return Err("MAS 执行不存在或已结束".to_string());
        };
        if execution.command_id != command_id {
            return Err("MAS 执行命令标识不匹配".to_string());
        }
        Ok(execution)
    }

    fn remove(&self, execution_id: &str) {
        let mut map = self.executions.lock().unwrap_or_else(|error| error.into_inner());
        map.remove(execution_id);
    }

    pub fn has_active(&self, command_id: &str, execution_id: &str) -> bool {
        let map = self.executions.lock().unwrap_or_else(|error| error.into_inner());
        map.get(execution_id).is_some_and(|execution| {
            execution.command_id == command_id && !execution.is_closed()
        })
    }

    /// 接收控制器发来的 mas_data，严格按连续序号写入有界队列。
    pub fn accept_data(&self, command_id: &str, execution_id: &str, seq: i64, data: &str) -> Result<i64, String> {
        let execution = self.lookup(command_id, execution_id)?;
        if execution.is_closed() {
            return Err("MAS 执行已关闭".to_string());
        }
        let max_encoded = (MAS_CHUNK_BYTES + 2) / 3 * 4 + 4;
        if data.is_empty() || data.len() > max_encoded {
            return Err("MAS 数据分片长度无效".to_string());
        }
        let decoded = crate::secret::base64_decode(data)
            .ok_or_else(|| "MAS 数据分片不是合法 base64".to_string())?;
        if decoded.is_empty() || decoded.len() > MAS_CHUNK_BYTES {
            return Err("MAS 数据分片超过上限".to_string());
        }
        let mut inbound = execution.inbound.lock().unwrap_or_else(|error| error.into_inner());
        if seq <= 0 || seq != inbound.next_seq.saturating_add(1) {
            return Err(format!("MAS 数据序号不连续：期望 {}，收到 {seq}", inbound.next_seq.saturating_add(1)));
        }
        let sender = inbound.sender.as_ref().ok_or_else(|| "MAS 执行入站队列已关闭".to_string())?;
        match sender.try_send((seq, decoded)) {
            Ok(()) => {
                inbound.next_seq = seq;
                Ok(seq)
            }
            Err(TrySendError::Full(_)) => Err("MAS 入站队列已满".to_string()),
            Err(TrySendError::Disconnected(_)) => Err("MAS 执行入站队列已关闭".to_string()),
        }
    }

    pub fn accept_ack(&self, command_id: &str, execution_id: &str, seq: i64) -> Result<(), String> {
        let execution = self.lookup(command_id, execution_id)?;
        execution.flow.ack(seq)
    }

    pub fn fail(&self, command_id: &str, execution_id: &str, reason: &str) {
        if let Ok(execution) = self.lookup(command_id, execution_id) {
            execution.finish(reason, true, true);
        }
    }

    pub fn cancel(&self, command_id: &str, execution_id: &str, reason: &str) -> bool {
        match self.lookup(command_id, execution_id) {
            Ok(execution) => {
                execution.finish(reason, true, false);
                true
            }
            Err(_) => false,
        }
    }

    /// 终止并移除所有活动远端执行；返回此前是否存在活动执行。
    pub fn abort_all(&self, reason: &str) -> bool {
        let active: Vec<Arc<Execution>> = {
            let mut map = self.executions.lock().unwrap_or_else(|error| error.into_inner());
            map.drain().map(|(_, execution)| execution).collect()
        };
        if active.is_empty() {
            return false;
        }
        for execution in active {
            execution.finish(reason, true, false);
        }
        true
    }

    /// 注册执行并启动命名管道桥接线程。调用方已创建管道并启动 Worker。
    pub fn start_execution(
        self: &Arc<Self>,
        command_id: &str,
        execution_id: &str,
        pipe: RemotePipe,
        spawned_pid: u32,
        expected_python: &str,
        package: &str,
        module: &str,
        plugin_hash: &str,
        output: Arc<SessionOutput>,
    ) -> Result<(), String> {
        if !valid_execution_id(execution_id)
            || command_id.is_empty()
            || spawned_pid == 0
            || package.is_empty()
            || package.len() > 91
            || module.is_empty()
            || module.len() > 64
            || !valid_digest(plugin_hash)
        {
            close_pipe(pipe.handle);
            return Err("MAS 远端执行参数无效".to_string());
        }
        {
            let mut map = self.executions.lock().unwrap_or_else(|error| error.into_inner());
            if map.contains_key(execution_id) {
                close_pipe(pipe.handle);
                return Err("MAS 执行标识重复".to_string());
            }
            let (sender, receiver) = mpsc::sync_channel::<(i64, Vec<u8>)>(MAS_INBOUND_CAPACITY);
            let execution = Arc::new(Execution {
                command_id: command_id.to_string(),
                execution_id: execution_id.to_string(),
                spawned_pid: AtomicU32::new(spawned_pid),
                pipe: AtomicIsize::new(pipe.handle),
                inbound: Mutex::new(Inbound { sender: Some(sender), next_seq: 0 }),
                flow: Flow::new(),
                closed: AtomicBool::new(false),
                output: Arc::clone(&output),
                transport: Arc::downgrade(self),
                log: Arc::clone(&self.log),
            });
            map.insert(execution_id.to_string(), Arc::clone(&execution));
            drop(map);
            let expected = expected_python.to_string();
            let policy = RunPolicy {
                package: package.to_string(),
                module: module.to_string(),
                plugin_hash: plugin_hash.to_string(),
            };
            let driver_exec = Arc::clone(&execution);
            let spawned = thread::Builder::new().name("mas-pipe".into()).spawn(move || {
                pipe_driver(driver_exec, receiver, expected, policy);
            });
            if let Err(error) = spawned {
                execution.finish("pipe-thread-failed", false, false);
                return Err(format!("启动 MAS 管道线程失败：{error}"));
            }
        }
        Ok(())
    }
}

fn pipe_driver(
    execution: Arc<Execution>,
    receiver: Receiver<(i64, Vec<u8>)>,
    expected_python: String,
    policy: RunPolicy,
) {
    let handle = execution.handle();
    let event = match Event::new() {
        Ok(event) => event,
        Err(code) => {
            if !execution.is_closed() {
                execution.log.diagnostic(&format!("创建 MAS 管道事件失败：Win32 {code}"));
                execution.finish("pipe-event-failed", true, true);
            }
            return;
        }
    };
    if let Err(code) = connect_pipe(handle, event.handle(), &execution) {
        if !execution.is_closed() {
            if code != ERROR_OPERATION_ABORTED && code != ERROR_BROKEN_PIPE && code != ERROR_NO_DATA {
                execution.log.diagnostic(&format!("MAS 远端命名管道连接失败：Win32 {code}"));
            }
            execution.finish(&format!("pipe-connect-failed:{code}"), true, true);
        }
        return;
    }
    if execution.is_closed() {
        return;
    }
    let mut client_pid = 0u32;
    if unsafe { GetNamedPipeClientProcessId(handle, &mut client_pid) } == 0 || client_pid == 0 {
        execution.finish("pipe-client-unknown", true, true);
        return;
    }
    if let Err(reason) = verify_pipe_client(client_pid, &expected_python) {
        execution.log.line(&format!("MAS 远端 Worker 身份校验失败：{reason}"));
        execution.finish("pipe-client-rejected", true, true);
        return;
    }
    if execution.is_closed() {
        return;
    }
    if execution.output.send(Frame::MasReady {
        id: execution.command_id.clone(),
        execution_id: execution.execution_id.clone(),
        pid: client_pid as i32,
    }).is_err() {
        execution.finish("output-offline", true, false);
        return;
    }

    let reader_exec = Arc::clone(&execution);
    let reader = match thread::Builder::new().name("mas-pipe-read".into()).spawn(move || {
        pipe_reader(reader_exec);
    }) {
        Ok(handle) => handle,
        Err(_) => {
            execution.finish("pipe-reader-failed", true, true);
            return;
        }
    };

    let mut pending: Vec<u8> = Vec::new();
    let mut phase = ControllerPhase::AwaitHello;
    let mut fatal: Option<String> = None;
    'receive: while let Ok((seq, data)) = receiver.recv() {
        if execution.is_closed() {
            break;
        }
        pending.extend_from_slice(&data);
        if pending.len() >= 4 {
            let length = u32::from_be_bytes([pending[0], pending[1], pending[2], pending[3]]) as usize;
            if length == 0 || length > MAX_MAS_FRAME_BYTES {
                execution.log.trace("agent_mas_frame_rejected", &execution.command_id, 0, 0, 0);
                execution.log.diagnostic("拒绝控制器发往 MAS Worker 的超长或空帧。");
                fatal = Some("invalid-frame-length".to_string());
                break;
            }
        }
        if execution.is_closed() {
            break;
        }
        let ack = Frame::MasAck {
            id: execution.command_id.clone(),
            execution_id: execution.execution_id.clone(),
            seq,
        };
        if execution.output.send(ack).is_err() {
            if !execution.is_closed() {
                execution.finish("output-offline", true, false);
            }
            break;
        }
        loop {
            if pending.len() < 4 {
                break;
            }
            let length = u32::from_be_bytes([pending[0], pending[1], pending[2], pending[3]]) as usize;
            if length == 0 || length > MAX_MAS_FRAME_BYTES {
                fatal = Some("invalid-frame-length".to_string());
                break 'receive;
            }
            let total = 4 + length;
            if pending.len() < total {
                break;
            }
            let frame_bytes: Vec<u8> = pending.drain(..total).collect();
            let value: serde_json::Value = match serde_json::from_slice(&frame_bytes[4..]) {
                Ok(value) => value,
                Err(_) => {
                    execution.log.trace("agent_mas_run_request_rejected", &execution.command_id, 0, 1, 0);
                    execution.log.diagnostic("拒绝无法解析的 MAS Worker 请求帧。");
                    fatal = Some("invalid-json".to_string());
                    break 'receive;
                }
            };
            if let Err(error) = validate_controller_frame(&value, &policy, &mut phase) {
                execution.log.trace("agent_mas_run_request_rejected", &execution.command_id, 0, 5, 0);
                execution.log.diagnostic(&format!("拒绝未通过目标清单校验的 MAS 请求：{error}"));
                fatal = Some(error);
                break 'receive;
            }
            if let Err(code) = write_all_pipe(handle, &frame_bytes, event.handle(), &execution) {
                if !execution.is_closed() {
                    execution.log.trace("agent_mas_pipe_write_failed", &execution.command_id, 0, i64::from(code), 0);
                    execution.finish(&format!("pipe-write-failed:{code}"), true, true);
                }
                break 'receive;
            }
            if execution.is_closed() {
                break 'receive;
            }
        }
    }
    if let Some(reason) = fatal {
        if !execution.is_closed() {
            execution.finish(&reason, true, true);
        }
    }
    if !execution.is_closed() {
        execution.finish("pipe-write-ended", true, true);
    }
    let _ = reader.join();
}

fn pipe_reader(execution: Arc<Execution>) {
    let handle = execution.handle();
    let event = match Event::new() {
        Ok(event) => event,
        Err(code) => {
            if !execution.is_closed() {
                execution.log.diagnostic(&format!("创建 MAS 读管道事件失败：Win32 {code}"));
                execution.finish("pipe-event-failed", true, true);
            }
            return;
        }
    };
    let mut buffer = vec![0u8; MAS_CHUNK_BYTES];
    loop {
        if execution.is_closed() {
            break;
        }
        let Some(seq) = execution.flow.acquire_seq() else {
            break;
        };
        if execution.is_closed() {
            break;
        }
        match read_pipe(handle, &mut buffer, event.handle(), &execution) {
            Ok(0) => {
                if !execution.is_closed() {
                    execution.finish("eof", false, true);
                }
                break;
            }
            Ok(count) => {
                let data = crate::secret::base64_encode(&buffer[..count]);
                let frame = Frame::MasData {
                    id: execution.command_id.clone(),
                    execution_id: execution.execution_id.clone(),
                    seq,
                    data,
                };
                if execution.output.send(frame).is_err() {
                    if !execution.is_closed() {
                        execution.finish("output-offline", true, false);
                    }
                    break;
                }
            }
            Err(code) => {
                if !execution.is_closed() {
                    execution.log.trace("agent_mas_pipe_read_failed", &execution.command_id, 0, i64::from(code), 0);
                    execution.finish(&format!("pipe-read-failed:{code}"), true, true);
                }
                break;
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn flow_window_only_opens_after_cumulative_ack() {
        let flow = Flow::new();
        for seq in 1..=MAS_WINDOW {
            assert_eq!(flow.acquire_seq(), Some(seq));
        }
        assert!(flow.ack(0).is_err());
        assert!(flow.ack(MAS_WINDOW + 1).is_err());
        flow.ack(2).unwrap();
        assert_eq!(flow.acquire_seq(), Some(MAS_WINDOW + 1));
        flow.ack(4).unwrap();
        assert_eq!(flow.acquire_seq(), Some(MAS_WINDOW + 2));
        assert_eq!(flow.acquire_seq(), Some(MAS_WINDOW + 3));
        assert_eq!(flow.acquire_seq(), Some(MAS_WINDOW + 4));
        assert!(flow.ack(MAS_WINDOW + 4).is_ok());
        assert!(flow.ack(MAS_WINDOW + 3).is_err(), "duplicate/backwards ack must fail");
        flow.cancel();
        assert_eq!(flow.acquire_seq(), None);
    }

    #[test]
    fn sid_and_execution_id_are_strict() {
        assert!(valid_sid_text("S-1-5-21-1000"));
        assert!(!valid_sid_text(""));
        assert!(!valid_sid_text("S-2-5-21"));
        assert!(!valid_sid_text("s-1-5-21"));
        assert!(!valid_sid_text("S-1-5-21-x"));
        assert!(valid_execution_id("0123456789abcdef0123456789abcdef"));
        assert!(!valid_execution_id("0123456789abcdef0123456789abcdeF"));
        assert!(!valid_execution_id("0123456789abcdef0123456789abcde"));
    }

    #[test]
    fn blocked_flow_waiter_wakes_on_cancel() {
        let flow = Arc::new(Flow::new());
        for _ in 0..MAS_WINDOW {
            assert!(flow.acquire_seq().is_some());
        }
        let waiter = Arc::clone(&flow);
        let handle = thread::spawn(move || waiter.acquire_seq());
        thread::sleep(std::time::Duration::from_millis(30));
        assert!(!handle.is_finished(), "window should be blocked before cancel");
        flow.cancel();
        assert_eq!(handle.join().unwrap(), None, "cancel must release blocked window waiter");
    }

    fn controller_frame_policy() -> RunPolicy {
        RunPolicy {
            package: "auto-mas-main".to_string(),
            module: "main_mod".to_string(),
            plugin_hash: "b".repeat(64),
        }
    }

    fn controller_hello() -> serde_json::Value {
        serde_json::json!({
            "type": "hello",
            "version": 1,
            "token": "0123456789abcdef0123456789abcdef"
        })
    }

    fn controller_run() -> serde_json::Value {
        serde_json::json!({
            "type": "run",
            "module": "main_mod",
            "plugin_package": "auto-mas-main",
            "plugin_hash": "b".repeat(64)
        })
    }

    #[test]
    fn controller_hello_run_business_order_is_strict() {
        let policy = controller_frame_policy();
        let hello = controller_hello();
        let run = controller_run();
        let mut phase = ControllerPhase::AwaitHello;
        validate_controller_frame_with(&hello, &policy, &mut phase, |_, _| {
            panic!("hello must not run manifest verification")
        })
        .unwrap();
        assert_eq!(phase, ControllerPhase::AwaitRun);

        let mut verified = false;
        validate_controller_frame_with(&run, &policy, &mut phase, |value, actual| {
            assert_eq!(value.get("type").and_then(serde_json::Value::as_str), Some("run"));
            assert_eq!(actual.package, "auto-mas-main");
            assert_eq!(actual.module, "main_mod");
            assert_eq!(actual.plugin_hash, "b".repeat(64));
            verified = true;
            Ok(())
        })
        .unwrap();
        assert!(verified, "run must be verified by the production manifest checker");
        assert_eq!(phase, ControllerPhase::Running);

        validate_controller_frame_with(
            &serde_json::json!({"type": "stop_requested"}),
            &policy,
            &mut phase,
            |_, _| panic!("business frame must not trigger run verification"),
        )
        .unwrap();
        assert_eq!(phase, ControllerPhase::Running);
    }

    #[test]
    fn controller_frame_out_of_order_and_duplicates_are_rejected() {
        let policy = controller_frame_policy();
        let hello = controller_hello();
        let run = controller_run();

        let mut phase = ControllerPhase::AwaitHello;
        let error = validate_controller_frame_with(&run, &policy, &mut phase, |_, _| Ok(()))
            .unwrap_err();
        assert!(error.contains("hello"), "unexpected error: {error}");
        assert_eq!(phase, ControllerPhase::AwaitHello);

        validate_controller_frame_with(&hello, &policy, &mut phase, |_, _| Ok(())).unwrap();
        let error = validate_controller_frame_with(&hello, &policy, &mut phase, |_, _| Ok(()))
            .unwrap_err();
        assert!(error.contains("重复") && error.contains("hello"), "unexpected error: {error}");
        assert_eq!(phase, ControllerPhase::AwaitRun);

        let error = validate_controller_frame_with(
            &serde_json::json!({"type": "stop_requested"}),
            &policy,
            &mut phase,
            |_, _| Ok(()),
        )
        .unwrap_err();
        assert!(error.contains("乱序"), "unexpected error: {error}");
        assert_eq!(phase, ControllerPhase::AwaitRun);

        validate_controller_frame_with(&run, &policy, &mut phase, |_, _| Ok(())).unwrap();
        assert_eq!(phase, ControllerPhase::Running);
        let error = validate_controller_frame_with(&run, &policy, &mut phase, |_, _| Ok(()))
            .unwrap_err();
        assert!(error.contains("重复") && error.contains("run"), "unexpected error: {error}");
        let error = validate_controller_frame_with(&hello, &policy, &mut phase, |_, _| Ok(()))
            .unwrap_err();
        assert!(error.contains("重复") && error.contains("hello"), "unexpected error: {error}");
    }

    #[test]
    fn malformed_hello_and_rejected_run_do_not_advance_phase() {
        let policy = controller_frame_policy();
        let mut phase = ControllerPhase::AwaitHello;
        for hello in [
            serde_json::json!({"type": "hello", "version": 2, "token": "token"}),
            serde_json::json!({"type": "hello", "version": 1, "token": ""}),
            serde_json::json!({"type": "hello", "version": 1, "token": "bad token\n"}),
            serde_json::json!({"type": "hello", "version": 1, "token": "a".repeat(129)}),
            serde_json::json!({"type": "hello", "version": 1, "token": 7}),
            serde_json::json!({}),
        ] {
            assert!(validate_controller_frame_with(&hello, &policy, &mut phase, |_, _| Ok(())).is_err());
            assert_eq!(phase, ControllerPhase::AwaitHello);
        }

        validate_controller_frame_with(&controller_hello(), &policy, &mut phase, |_, _| Ok(()))
            .unwrap();
        let error = validate_controller_frame_with(&controller_run(), &policy, &mut phase, |_, _| {
            Err("目标清单拒绝主插件".to_string())
        })
        .unwrap_err();
        assert!(error.contains("目标清单拒绝"), "unexpected error: {error}");
        assert_eq!(phase, ControllerPhase::AwaitRun);
    }

    #[test]
    fn component_sync_wire_contract_and_trusted_primitives() {
        let execution = "0123456789abcdef0123456789abcdef";
        let hash = "b".repeat(64);
        let begin = format!(
            r#"{{"type":"mas_component_begin","id":"c1","executionId":"{execution}","name":"auto-mas-probe","hash":"{hash}","bytes":20}}"#
        );
        assert_eq!(crate::proto::parse_line(&begin).unwrap().to_line().unwrap(), begin);
        let data = format!(
            r#"{{"type":"mas_component_data","id":"c1","executionId":"{execution}","name":"auto-mas-probe","seq":2,"data":"AQID"}}"#
        );
        assert_eq!(crate::proto::parse_line(&data).unwrap().to_line().unwrap(), data);
        let ack = format!(
            r#"{{"type":"mas_component_ack","id":"c1","executionId":"{execution}","name":"auto-mas-probe","seq":2}}"#
        );
        assert_eq!(crate::proto::parse_line(&ack).unwrap().to_line().unwrap(), ack);
        let abort = format!(
            r#"{{"type":"mas_component_abort","id":"c1","executionId":"{execution}","name":"auto-mas-probe","reason":"cancelled"}}"#
        );
        assert_eq!(crate::proto::parse_line(&abort).unwrap().to_line().unwrap(), abort);
        let result = format!(
            r#"{{"type":"mas_component_result","id":"c1","executionId":"{execution}","name":"auto-mas-probe","ok":false,"error":"bad"}}"#
        );
        assert_eq!(crate::proto::parse_line(&result).unwrap().to_line().unwrap(), result);

        let manifest = serde_json::json!({
            "schema": 2,
            "tag": "build-1",
            "runtime": {"sha256": "a".repeat(64), "bytes": 10, "entry": "python.exe", "license": "PSF", "source": "https://example.invalid/r"},
            "plugins": {
                "auto-mas-probe": {
                    "sha256": hash.clone(), "bytes": 20, "module": "probe", "entry": "src/probe/__init__.py",
                    "version": "1.0", "script_type": "Probe", "license": "MIT", "source": "https://example.invalid/p"
                }
            }
        });
        let parsed = crate::mas_assets::parse_manifest(manifest.to_string().as_bytes()).unwrap();
        assert!(parsed.resolve("mas-runtime", &"a".repeat(64), 10).is_ok());
        assert!(parsed.resolve("auto-mas-probe", &hash, 20).is_ok());
        assert!(parsed.resolve("auto-mas-probe", &hash, 21).is_err());
        assert!(parsed.resolve("https://evil.invalid/a.zip", &hash, 20).is_err());

        let mut streaming = crate::secret::Sha256::new();
        for part in b"abc".chunks(1) {
            streaming.update(part);
        }
        assert_eq!(streaming.finalize_hex(), "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
        assert_eq!(crate::secret::sha256_hex(b""), "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
        assert_eq!(crate::secret::sha256_hex(b"abc"), "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");

        assert!(crate::zip_safe::validate_entry_name(b"src/probe/__init__.py").is_ok());
        for bad in [b"../evil".as_slice(), b"C:/evil", b"dir/NUL", b"a\\b"] {
            assert!(crate::zip_safe::validate_entry_name(bad).is_err());
        }
        let nanos = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH)
            .map(|value| value.as_nanos()).unwrap_or(0);
        let root = std::env::temp_dir().join(format!("yomori-component-sync-{}-{nanos}", std::process::id()));
        let zip = root.join("fixture.zip");
        let output = root.join("out");
        std::fs::create_dir_all(&root).unwrap();
        let payload = b"abc";
        let name = b"src/probe/__init__.py";
        let mut bytes = Vec::new();
        let crc = 0x3524_41c2u32;
        bytes.extend_from_slice(&[0x50, 0x4b, 0x03, 0x04, 20, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        bytes.extend_from_slice(&crc.to_le_bytes());
        bytes.extend_from_slice(&(payload.len() as u32).to_le_bytes());
        bytes.extend_from_slice(&(payload.len() as u32).to_le_bytes());
        bytes.extend_from_slice(&(name.len() as u16).to_le_bytes());
        bytes.extend_from_slice(&[0, 0]);
        bytes.extend_from_slice(name);
        bytes.extend_from_slice(payload);
        let central_offset = bytes.len() as u32;
        bytes.extend_from_slice(&[0x50, 0x4b, 0x01, 0x02, 20, 0, 20, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        bytes.extend_from_slice(&crc.to_le_bytes());
        bytes.extend_from_slice(&(payload.len() as u32).to_le_bytes());
        bytes.extend_from_slice(&(payload.len() as u32).to_le_bytes());
        bytes.extend_from_slice(&(name.len() as u16).to_le_bytes());
        bytes.extend_from_slice(&[0u8; 16]);
        bytes.extend_from_slice(name);
        let central_size = bytes.len() as u32 - central_offset;
        bytes.extend_from_slice(&[0x50, 0x4b, 0x05, 0x06, 0, 0, 0, 0, 1, 0, 1, 0]);
        bytes.extend_from_slice(&central_size.to_le_bytes());
        bytes.extend_from_slice(&central_offset.to_le_bytes());
        bytes.extend_from_slice(&[0, 0]);
        std::fs::write(&zip, &bytes).unwrap();
        crate::zip_safe::extract_zip(&zip, &output, &|| false).unwrap();
        assert_eq!(std::fs::read(output.join("src/probe/__init__.py")).unwrap(), payload);
        assert!(crate::zip_safe::extract_zip(&zip, &root.join("cancel"), &|| true).is_err());
        let _ = std::fs::remove_dir_all(root);
    }

    #[test]
    fn unknown_or_mismatched_command_is_rejected() {
        let path = std::env::temp_dir().join(format!("yomori-mas-transport-{}.log", std::process::id()));
        let transport = MasTransport::new(Arc::new(AgentLog::for_test(path.clone())));
        let id = "0123456789abcdef0123456789abcdef";
        assert!(transport.accept_data("c1", id, 1, "AQID").is_err());
        assert!(transport.accept_ack("c1", id, 1).is_err());
        assert!(!transport.cancel("c1", id, "missing"));
        assert!(!transport.abort_all("test"));
        let _ = std::fs::remove_file(path);
    }
}
