// TCP 会话：连接 → challenge/auth → hello → hello_ok → 收发循环 → 断开重连。
//
// 三条纪律（计划书 4.3）：
//   1. 写端只有一个线程碰（writer 线程独占 cloned socket，消息经 channel 排队）；
//   2. **读 socket 的线程只解析与投递，绝不执行任务** —— 任务一卡（等启动确认、
//      清进程树），stop 就进不来，这正是旧实现里"点停止后代理卡住不动"的病根；
//   3. 断线不中断任务：连接只是汇报通道，不是执行前提。

use crate::desktop::{self, CallParams};
use crate::log::AgentLog;
use crate::proto::{self, Frame};
use crate::proto::WindowInput;
use crate::runner::{Runner, RunnerConfig, StopFlag};
use crate::secret;
use crate::shot;
use crate::stats::StatsRecorder;
use crate::task;
use crate::window_capture::{video, WindowFrames};
use crate::window_input::{self, InputState};
use crate::wts;
use std::cell::{Cell, OnceCell};
use std::io::{Read, Write};
use std::net::{Shutdown, SocketAddr, TcpStream};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, Receiver, Sender};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant};

pub struct SessionConfig {
    pub host: String,
    pub port: u16,
    pub key_path: std::path::PathBuf,
    pub slug: String,
    pub user: String,
    pub version: &'static str,
    pub integrity: String,
}

const HANDSHAKE_TIMEOUT: Duration = Duration::from_secs(5);

thread_local! {
    static WINDOW_WGC_REQUEST: Cell<Option<[u8; 12]>> = const { Cell::new(None) };
    static WINDOW_PROBE_LOG: OnceCell<Arc<AgentLog>> = const { OnceCell::new() };
}

pub(crate) struct WindowWgcRequest(Option<[u8; 12]>);

impl WindowWgcRequest {
    pub(crate) fn enter(id: &str) -> Self {
        let request = <[u8; 12]>::try_from(id.as_bytes()).ok()
            .filter(|value| value.iter().all(u8::is_ascii_hexdigit));
        Self(WINDOW_WGC_REQUEST.with(|slot| slot.replace(request)))
    }
}

impl Drop for WindowWgcRequest {
    fn drop(&mut self) { WINDOW_WGC_REQUEST.with(|slot| slot.set(self.0)); }
}

fn with_window_request_log(report: impl FnOnce(&AgentLog, &str)) {
    let request = WINDOW_WGC_REQUEST.with(Cell::get);
    let Some(id) = request.as_ref().and_then(|value| std::str::from_utf8(value).ok()) else { return; };
    WINDOW_PROBE_LOG.with(|slot| {
        if let Some(log) = slot.get() {
            report(log, id);
        }
    });
}

pub(crate) fn report_window_probe(stage: &'static str, code: u32) {
    with_window_request_log(|log, id| crate::gpu_direct_capture::trace_desktop_probe(log, id, stage, code, 0));
}

pub(crate) fn report_shell(stage: i32, reason: i64) {
    with_window_request_log(|log, id| log.trace("agent_sky_shell", id, stage, reason, 0));
}

pub(crate) fn report_window_input_send(sent: u32, code: u32) {
    with_window_request_log(|log, id| log.trace("agent_window_send_input", id, sent as i32, i64::from(code), 0));
}

fn window_wgc_record(stage: &'static str, code: crate::wgc_capture::WgcNativeCode) -> String {
    let value = match code {
        crate::wgc_capture::WgcNativeCode::HResult(hr) => format!("hresult=0x{:08X}", hr as u32),
        crate::wgc_capture::WgcNativeCode::Win32(code) => format!("win32={code}"),
    };
    window_check_record(stage, &value)
}

fn window_check_record(stage: &'static str, value: &str) -> String {
    let request = WINDOW_WGC_REQUEST.with(Cell::get);
    let request = request.as_ref().and_then(|value| std::str::from_utf8(value).ok());
    let pid = std::process::id();
    match request {
        Some(id) => format!("[window-wgc] pid={pid} request={id} stage={stage} {value}"),
        None => format!("[window-wgc] pid={pid} stage={stage} {value}"),
    }
}

pub(crate) fn report_window_native_check(stage: &'static str, code: crate::wgc_capture::WgcNativeCode) {
    WINDOW_PROBE_LOG.with(|slot| {
        if let Some(log) = slot.get() { log.diagnostic(&window_wgc_record(stage, code)); }
    });
}

pub(crate) fn report_window_check_result(stage: &'static str, result: u32) {
    WINDOW_PROBE_LOG.with(|slot| {
        if let Some(log) = slot.get() { log.diagnostic(&window_check_record(stage, &format!("result={result}"))); }
    });
}
/// 会话期读 socket 的醒来周期。取 1 秒是为了心跳与"对端已死"都能在一个节拍内发现。
const IDLE_TICK: Duration = Duration::from_secs(1);
/// 写超时：对端不读（比如界面卡住）时，写线程不会永远挂着。
const WRITE_TIMEOUT: Duration = Duration::from_secs(15);
const RECONNECT_MIN_MS: u64 = 3000;
const RECONNECT_MAX_MS: u64 = 10000;
/// 心跳周期下限/缺省值：`hello_ok` 没给就 10 秒一拍，给了也不许比 3 秒更密。
const HEARTBEAT_MIN_SECONDS: u64 = 3;
const HEARTBEAT_FALLBACK_SECONDS: u64 = 10;

/// 跨重连保留的运行态：最近一次指令的归属与终态（协议 3.12.1），
/// 以及当前是否有一轮任务在跑、停止信号在哪。
fn active_flag(shared: &Shared) -> Option<Arc<StopFlag>> {
    shared.stop.lock().ok()?.as_ref().map(|(_, flag)| Arc::clone(flag))
}

struct Shared {
    log: Arc<AgentLog>,
    last_command: Mutex<(String, String)>,
    stop: Mutex<Option<(String, Arc<StopFlag>)>>,
    runner: Mutex<Option<std::sync::Weak<Runner>>>,
    stalled: Mutex<Option<Arc<Runner>>>,
    busy: AtomicBool,
    /// 统计跨轮累计，所以要活到进程退出，不能每轮新建。
    stats: Arc<StatsRecorder>,
    /// 超时截图目录（`<日志根>\screenshots`）。
    shot_dir: std::path::PathBuf,
    /// 最近一帧 status（Runner 每次推送时更新）。重连后立刻补发，
    /// 否则主控重启后要等到下一次状态变化（可能是一分钟后的脉搏）才知道任务还在跑。
    ///
    /// 用 `Arc<Mutex<..>>` 而不是裸 `Mutex`：Runner 与 `Shared` 必须拿**同一个**实例。
    /// 各建一个的话 Runner 写自己那个、补发读 `Shared` 那个，读到的永远是 None，
    /// 现象是"补发逻辑写了但从来不生效"，而两边都不报错。
    last_status: Arc<Mutex<Option<Frame>>>,
    window_input: Mutex<InputState>,
    recovery: Mutex<Option<(String, Instant)>>,
    legacy_uncertain: AtomicBool,
    input_wake: std::sync::Condvar,
    output: Arc<SessionOutput>,
}

/// Task execution outlives a TCP connection and sends to the currently authenticated writer.
#[derive(Default)]
pub(crate) struct SessionOutput(Mutex<OutputState>);
#[derive(Default)]
struct OutputState {
    sender: Option<Sender<Frame>>,
    epoch: u64,
    raw_pending: Option<Arc<std::sync::atomic::AtomicUsize>>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum OutputError {
    Offline,
    WriterExited,
    StatePoisoned,
}

impl OutputError {
    pub(crate) fn code(self) -> i64 {
        match self {
            Self::Offline => 1,
            Self::WriterExited => 2,
            Self::StatePoisoned => 3,
        }
    }
}

impl std::fmt::Display for OutputError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(match self {
            Self::Offline => "当前没有已认证的主控连接",
            Self::WriterExited => "会话写入线程已退出",
            Self::StatePoisoned => "会话发送状态锁已损坏",
        })
    }
}

impl SessionOutput {
    pub(crate) fn send(&self, frame: Frame) -> Result<(), OutputError> {
        let slot = self.0.lock().map_err(|_| OutputError::StatePoisoned)?;
        let sender = slot.sender.as_ref().ok_or(OutputError::Offline)?;
        sender.send(frame).map_err(|_| OutputError::WriterExited)
    }

    pub(crate) fn raw_epoch(&self) -> Option<u64> {
        let slot = self.0.lock().ok()?;
        slot.sender.as_ref()?;
        Some(slot.epoch)
    }

    pub(crate) fn send_raw(&self, epoch: u64, frame: Frame) -> bool {
        let Ok(slot) = self.0.lock() else { return false; };
        if slot.epoch != epoch { return false; }
        let (Some(sender), Some(pending)) = (&slot.sender, &slot.raw_pending) else { return false; };
        if pending.load(Ordering::Acquire) >= 64 { return false; }
        pending.fetch_add(1, Ordering::AcqRel);
        if sender.send(frame).is_err() {
            pending.fetch_sub(1, Ordering::AcqRel);
            return false;
        }
        true
    }

    #[cfg(test)]
    fn attach(&self, sender: &Sender<Frame>, status: &Mutex<Option<Frame>>) -> Result<(), String> {
        self.attach_with_raw_budget(sender, status, Arc::new(std::sync::atomic::AtomicUsize::new(0)))
    }

    fn attach_with_raw_budget(&self, sender: &Sender<Frame>, status: &Mutex<Option<Frame>>,
        raw_pending: Arc<std::sync::atomic::AtomicUsize>) -> Result<(), String> {
        let mut slot = self.0.lock().map_err(|_| "会话发送状态锁已损坏")?;
        let previous = status.lock().map_err(|_| "读取重连状态缓存失败：锁已损坏")?.clone();
        if let Some(frame) = previous { send_frame(sender, frame, "重发最近状态")?; }
        slot.epoch = slot.epoch.checked_add(1).ok_or("会话代次耗尽")?;
        slot.sender = Some(sender.clone());
        slot.raw_pending = Some(raw_pending);
        Ok(())
    }

    fn detach(&self, log: &AgentLog) {
        match self.0.lock() {
            Ok(mut slot) => { slot.sender = None; slot.raw_pending = None; },
            Err(error) => {
                let mut slot = error.into_inner();
                slot.sender = None;
                slot.raw_pending = None;
                self.0.clear_poison();
                drop(slot);
                log.diagnostic("清理当前会话发送端时发现状态锁损坏。");
            }
        }
    }
}

pub fn run(config: SessionConfig, log: AgentLog) -> ! {
    let log = Arc::new(log);
    let shared = Arc::new(Shared {
        stats: StatsRecorder::new(&config.user, Arc::clone(&log)),
        shot_dir: log.dir().join("screenshots"),
        log: Arc::clone(&log),
        last_command: Mutex::new((String::new(), String::new())),
        stop: Mutex::new(None),
        runner: Mutex::new(None), stalled: Mutex::new(None),
        busy: AtomicBool::new(false),
        last_status: Arc::new(Mutex::new(None)),
        output: Arc::new(SessionOutput::default()),
        window_input: Mutex::new(InputState::with_log(Arc::clone(&log))),
        recovery: Mutex::new(None),
        legacy_uncertain: AtomicBool::new(false),
        input_wake: std::sync::Condvar::new(),
    });
    // Runs independently of the capture worker and keeps retrying cleanup across reconnects.
    thread::spawn({
        let shared = Arc::clone(&shared);
        move || {
            WINDOW_PROBE_LOG.with(|slot| { slot.get_or_init(|| Arc::clone(&shared.log)); });
            let mut was_pending = false;
            loop {
                let state = shared.window_input.lock().unwrap();
                let wait = state.wait_time();
                let (mut state, _) = shared.input_wake.wait_timeout(state, wait).unwrap();
                let pending = state.tick().is_err();
                drop(state);
                if pending && !was_pending { shared.log.line("窗口输入未确认释放，继续尝试清理。"); }
                was_pending = pending;
            }
        }
    });

    let mut delay_ms = RECONNECT_MIN_MS;
    let mut attempt = 0u64;
    loop {
        attempt = attempt.saturating_add(1);
        match once(&config, &shared) {
            Ok(reason) => {
                shared.log.line(&format!("会话结束：{reason}"));
                // 正常连上过就清零退避，不能让长跑之后每次断线都等 10 秒。
                delay_ms = RECONNECT_MIN_MS;
                attempt = 0;
            }
            Err(error) => {
                shared.log.diagnostic(&format!("连接主控失败：{error}；{} 秒后重试。pid={} attempt={attempt}",
                    delay_ms / 1000, std::process::id()));
            }
        }
        thread::sleep(Duration::from_millis(delay_ms));
        delay_ms = (delay_ms * 2).min(RECONNECT_MAX_MS);
    }
}

fn once(config: &SessionConfig, shared: &Arc<Shared>) -> Result<String, String> {
    let key = std::fs::read_to_string(&config.key_path)
        .map_err(|e| format!("无法读取 agent.key：kind={:?} os={:?}", e.kind(), e.raw_os_error()))?
        .trim()
        .to_string();
    if key.is_empty() {
        return Err("未配置代理连接密码（agent.key 为空）".to_string());
    }

    let addr: SocketAddr = format!("{}:{}", config.host, config.port).parse()
        .map_err(|e| format!("连接地址非法：{e}"))?;
    let stream = TcpStream::connect_timeout(&addr, HANDSHAKE_TIMEOUT)
        .map_err(|e| format!("连接 {addr} 失败：{e}"))?;
    stream.set_read_timeout(Some(HANDSHAKE_TIMEOUT)).map_err(|e| format!("设置握手读取超时失败：{e}"))?;
    stream.set_write_timeout(Some(WRITE_TIMEOUT)).map_err(|e| format!("设置会话写入超时失败：{e}"))?;

    let writer_socket = stream.try_clone().map_err(|e| format!("复制会话写入套接字失败：{e}"))?;
    let reader_socket = stream.try_clone().map_err(|e| format!("复制会话读取套接字失败：{e}"))?;
    let (tx, rx): (Sender<Frame>, Receiver<Frame>) = mpsc::channel();
    let raw_pending = Arc::new(std::sync::atomic::AtomicUsize::new(0));
    let writer = thread::Builder::new().name("session-writer".into()).spawn({
        // 写线程的诊断必须落文件：Release 编成窗口子系统后 stderr 是无效句柄，
        // 原来那两处 eprintln! 会静默丢掉 —— 现象是"代理还在跑但一个帧都不发了"，
        // 而日志里没有任何解释。
        let log = Arc::clone(&shared.log);
        let raw_budget = Arc::clone(&raw_pending);
        move || writer_loop(writer_socket, rx, log, raw_budget)
    }).map_err(|e| format!("启动会话写线程失败：kind={:?} os={:?}", e.kind(), e.raw_os_error()))?;

    let mut reader = LineReader::new(reader_socket);
    let challenge = read_frame_within(&mut reader, HANDSHAKE_TIMEOUT)?
        .ok_or("握手首帧未收到 challenge")?;
    let nonce_raw = match challenge {
        Frame::Challenge { nonce, .. } => secret::base64_decode(&nonce)
            .ok_or("challenge.nonce 不是合法 base64")?,
        _ => return Err("握手首帧不是 challenge".to_string()),
    };

    let agent_nonce = secret::random_bytes(16);
    let mac = secret::compute_mac(&key, &nonce_raw, &agent_nonce);
    tx.send(Frame::Auth {
        id: String::new(),
        mac,
        agent_nonce: secret::base64_encode(&agent_nonce),
    }).map_err(|_| "写线程已退出".to_string())?;

    let (last_command_id, last_phase) = shared
        .last_command
        .lock()
        .map(|pair| pair.clone())
        .map_err(|_| "读取最近任务标记失败：锁已损坏")?;

    // Only the active stop slot identifies a command that may still be running.
    let active_command_id = shared.stop.lock().ok()
        .and_then(|slot| slot.as_ref().map(|(id, _)| id.clone()))
        .unwrap_or_default();

    // 协议顺序固定：challenge → auth → hello → hello_ok。
    tx.send(Frame::Hello {
        id: String::new(),
        agent_version: config.version.to_string(),
        implementation: "rust".to_string(),
        user: config.user.clone(),
        session_id: current_session_id(&shared.log),
        integrity: config.integrity.clone(),
        pid: std::process::id() as i32,
        last_command_id,
        active_command_id,
        last_phase,
        supports_pause: true,
        conditional_queue_terminal: true,
        raw_log_v1: true,
        workspace_replay_v1: std::env::args_os().any(|arg| arg == "--workspace-agent"),
        workspace_cleanup_v1: std::env::args_os().any(|arg| arg == "--workspace-agent"),
    }).map_err(|_| "写线程已退出".to_string())?;

    let reply = read_frame_within(&mut reader, HANDSHAKE_TIMEOUT)?.ok_or("握手没有回应")?;
    let heartbeat_seconds = match reply {
        Frame::HelloOk { heartbeat_seconds, .. } => heartbeat_seconds,
        Frame::HelloReject { .. } => return Err("主控拒绝代理连接，请查看主控的握手日志。".to_string()),
        _ => return Err("握手回应不是 hello_ok".to_string()),
    };

    // 会话期改成 1 秒醒一次：读超时只代表"暂时没数据"，不再等于断线。
    // 注意别把它清成 None —— 实测清掉之后读仍会在 5 秒时报 10060，
    // 于是空闲 5 秒就被当成掉线重连（日志里是"已连接 → 5 秒后失败"的死循环）。
    stream.set_read_timeout(Some(IDLE_TICK)).map_err(|e| format!("设置会话读取超时失败：{e}"))?;
    shared.log.line(&format!(
        "已连接主控 {}:{}（rust {}，{}）。", config.host, config.port, config.version, config.integrity));

    let seconds = if heartbeat_seconds > 0 {
        (heartbeat_seconds as u64).clamp(HEARTBEAT_MIN_SECONDS, 60)
    } else {
        HEARTBEAT_FALLBACK_SECONDS
    };

    // 握手完成后立刻补发最近一帧 status（协议 3.12.2）。
    //
    // 不做这件事的现象：任务长跑中途主控重启 → 代理 3 秒内重连成功，但界面一直是
    // "空闲"，要等下一个状态变化（最坏 60 秒后的脉搏）才知道脚本还在跑。用户看见
    // 空闲就会再点一次"开始"，那一次会被代理按 busy 拒掉，看起来像"点了没反应"。
    //
    // 只补发缓存里已有的：进程刚起来还没跑过任务时不编一帧假的"空闲"出去，
    // 那会让主控分不清"没跑过"和"跑过且已结束"。
    let mcp_abort = Arc::new(AtomicBool::new(false));
    let (mcp_tx, mcp_rx) = mpsc::channel::<McpWork>();
    let mcp_closed = Arc::new(AtomicBool::new(false));
    let video_sources = Arc::new(video::Sources::default());
    let mcp_worker = thread::Builder::new().name("session-desktop".into()).spawn({
        let tx_mcp = tx.clone();
        let probes = Arc::clone(&video_sources);
        let abort_mcp = Arc::clone(&mcp_abort);
        let closed = Arc::clone(&mcp_closed);
        let owner = Arc::clone(shared);
        move || {
            WINDOW_PROBE_LOG.with(|slot| { slot.get_or_init(|| Arc::clone(&owner.log)); });
            let capture_log = Arc::clone(&owner.log);
            let mut windows = WindowFrames::with_capture_report(Arc::new(move |stage, code| {
                capture_log.diagnostic(&window_wgc_record(stage, code));
            }));
            let mut observed_epoch = None;
            // Sample the first three clock checks per scope, not every frame.
            let mut clock_samples = [0u8; 2];
            let mut last_failure = None::<Instant>;
            let mut identity_samples = Vec::<u64>::new();
            loop {
                // The foreground hook runs on this thread. While a bound window job is
                // sleeping between events it still needs timely A -> B -> A notifications.
                let wait = if owner.window_input.lock().unwrap().tracking_window_job() {
                    Duration::from_millis(10)
                } else { Duration::from_secs(1) };
                let work = mcp_rx.recv_timeout(wait);
                windows.sync_window_epoch(owner.window_input.lock().unwrap().epoch());
                windows.expire_capture();
                let McpWork { call, process_exe, window_input, after_input_sequence, queued, timing_start, diagnostics } = match work {
                    Ok(work) => work,
                    Err(mpsc::RecvTimeoutError::Timeout) => continue,
                    Err(mpsc::RecvTimeoutError::Disconnected) => break,
                };
                abort_mcp.store(false, Ordering::Release);
                if closed.load(Ordering::Acquire) {
                    owner.log.trace("agent_mcp_request_retired", &call.id, 0, 0, 0);
                    break;
                }
                let _capture_request = WindowWgcRequest::enter(&call.id);
                if call.op == "queue_release" {
                    let mut gate = owner.recovery.lock().unwrap();
                    if gate.as_ref().is_some_and(|(key, _)| key == &call.key) { *gate = None; }
                    let _ = tx_mcp.send(desktop::reply_data(call.id, "released".into()));
                    continue;
                }
                if owner.recovery.lock().unwrap().as_ref().is_some_and(|(_, until)| *until > Instant::now()) {
                    let _ = tx_mcp.send(desktop::fail_reply(&call.id, "QUEUE_RECOVERY_BUSY"));
                    continue;
                }
                let mut clock_sample = None;
                windows.sync_window_epoch(owner.window_input.lock().unwrap().epoch());
                let request_started = Instant::now();
                let window_operation = matches!(call.op.as_str(), "windows_list" | "window_v2_action"
                    | "window_video_activate_v1" | "window_activate" | "window_activate_capabilities" | "observe_window" | "window_input");
                let gpu_operation = matches!(call.op.as_str(), "gpu_v2_info" | "gpu_v2_read" | "gpu_v2_png" | "gpu_v2_confirm"
                    | "gpu_window_info" | "gpu_window_read" | "gpu_info" | "gpu_read" | "gpu_control" | "gpu_png" | "gpu_confirm"
                    | "gpu_desktop_stream_info_v1" | "gpu_desktop_stream_read_v1" | "gpu_desktop_stream_close_v1"
                    | "gpu_desktop_snapshot_info" | "gpu_desktop_snapshot_png");
                windows.input_fence = after_input_sequence.and_then(|seq| {
                    let state = owner.window_input.lock().unwrap();
                    let (source, time) = state.fence(seq)?;
                    if windows.input_gpu.as_ref() != Some(source) ||
                        (!matches!(call.op.as_str(), "gpu_confirm" | "gpu_v2_confirm") && &call.key != source) {
                        return None;
                    }
                    Some((seq, time))
                });
                if after_input_sequence.is_some() && (windows.input_fence.is_none() || !matches!(call.op.as_str(),
                    "gpu_control" | "gpu_png" | "gpu_confirm" | "gpu_v2_read" | "gpu_v2_png" | "gpu_v2_confirm")) {
                    if tx_mcp.send(desktop::fail_reply(&call.id, "WINDOW_INPUT_FENCE_INVALID")).is_err() { break; }
                    continue;
                }
                let timed_frame = diagnostics && matches!(call.op.as_str(), "gpu_control" | "gpu_v2_read");
                let mut timing = timing_start.map(|_| crate::wgc_capture::export::CaptureTimes::default());
                let mut reply = match call.op.as_str() {
                    // A lost acquire reply has no lease id. Process cleanup after the queued
                    // acquire on this same worker; do not let it overtake the request.
                    "sky_abort_v2" if call.button.is_empty() => {
                        let result = owner.window_input.lock().unwrap().abort_sky(&call.key, &call.text, "");
                        match result {
                            Ok(()) => desktop::reply_data(call.id, "released".into()),
                            Err(error) => desktop::fail_reply(&call.id, error),
                        }
                    }
                    "queue_capabilities" => desktop::reply_data(call.id, "queue_recovery_v1".into()),
                    "queue_inspect" | "queue_guard" => queue_evidence(&owner, &call),
                    "gpu_video_info" => {
                        let (epoch, leased) = {
                            let state = owner.window_input.lock().unwrap();
                            (state.video_epoch(), state.blocks_legacy())
                        };
                        probes.probe(&mut windows, &call, process_exe.as_deref().unwrap_or_default(), epoch, leased)
                            .unwrap_or_else(|e| desktop::fail_reply(&call.id, e))
                    }
                    "sky_live_window_check_v1" => {
                        let (epoch, video_epoch) = {
                            let state = owner.window_input.lock().unwrap();
                            (state.epoch(), state.video_epoch())
                        };
                        let valid = || {
                            let state = owner.window_input.lock().unwrap();
                            !closed.load(Ordering::Acquire) && !abort_mcp.load(Ordering::Acquire)
                                && !owner.busy.load(Ordering::SeqCst) && !owner.legacy_uncertain.load(Ordering::Acquire)
                                && state.epoch() == epoch && state.video_epoch() == video_epoch
                        };
                        if valid() && probes.live_target(&call, process_exe.as_deref().unwrap_or_default(), epoch, video_epoch).is_ok() && valid() {
                            desktop::reply_data(call.id, video::LIVE_WINDOW.into())
                        } else { desktop::fail_reply(&call.id, "SKY_TARGET_NOT_VERIFIED") }
                    }
                    "sky_select_v1" if matches!(call.button.as_str(), "choose" | "clear") => {
                        match windows.choose_sky_window(&call.key,call.button=="clear") {
                            Ok(data) => desktop::reply_data(call.id,data),
                            Err(_) => desktop::fail_reply(&call.id,"WINDOW_REF_INVALID"),
                        }
                    }
                    "window_v2_capabilities" => desktop::reply_data(call.id,"window_v2".into()),
                    "fullscreen_capabilities" => desktop::reply_data(call.id, "fullscreen_v1".into()),
                    "fullscreen_inspect" | "fullscreen_bind" => {
                        let result = if call.op == "fullscreen_bind" {
                            let state = owner.window_input.lock().unwrap();
                            if state.blocks_legacy() || owner.busy.load(Ordering::SeqCst) {
                                Err("WINDOW_BUSY".into())
                            } else {
                                let bound = windows.fullscreen_bind(&call.key, call.x, call.y);
                                if bound.is_ok() { observed_epoch = Some(state.epoch()); }
                                bound
                            }
                        } else { windows.fullscreen_inspect(&call.text, &call.key) };
                        match result {
                            Ok(data) => desktop::reply_data(call.id, data),
                            Err(e) => desktop::fail_reply(&call.id, e),
                        }
                    }
                    "gpu_desktop_stream_info_v1" | "gpu_desktop_stream_read_v1" | "gpu_desktop_stream_close_v1" |
                    "gpu_desktop_snapshot_info" | "gpu_desktop_snapshot_png" => {
                        let epoch = owner.window_input.lock().unwrap().epoch();
                        windows.sync_window_epoch(epoch);
                        windows.gpu_desktop_snapshot(&call, || !closed.load(Ordering::Acquire)
                            && !abort_mcp.load(Ordering::Acquire) && owner.window_input.lock().unwrap().epoch() == epoch)
                    }
                    "windows_list" | "window_v2_action" => {
                        let exe=process_exe.as_deref().unwrap_or_default();
                        let result=if call.op=="windows_list" {windows.list_windows(exe)} else {
                            windows.action_v2(exe,&call,queued,&owner.window_input,||closed.load(Ordering::Acquire)||abort_mcp.load(Ordering::Acquire)||owner.busy.load(Ordering::SeqCst))
                        };
                        match result {Ok(data)=>desktop::reply_data(call.id,data),Err(e)=>desktop::fail_reply(&call.id,e)}
                    }
                    "sky_close_v1" => {
                        let mut state=owner.window_input.lock().unwrap();
                        if state.live_window_ticket.as_deref()==Some(&call.key) { state.live_window_ticket=None; }
                        drop(state);
                        windows.close_sky_capture(&call.key);
                        desktop::reply_data(call.id,"closed".into())
                    }
                    "sky_window_check_v1" | "sky_idle_v1" => {
                        let current = || {
                            let state = owner.window_input.lock().unwrap();
                            !closed.load(Ordering::Acquire) && !abort_mcp.load(Ordering::Acquire)
                                && !owner.busy.load(Ordering::SeqCst) && !state.blocks_legacy()
                                && !owner.legacy_uncertain.load(Ordering::Acquire)
                                && queued.is_some_and(|(e, at)| e == state.epoch() && at.elapsed() < Duration::from_millis(750))
                        };
                        let result = if current() {
                            let exe = process_exe.as_deref().unwrap_or_default();
                            if call.op == "sky_idle_v1" { windows.sky_idle(&call, exe, queued.unwrap().0) }
                            else { windows.sky_check(&call, exe, queued.unwrap().0) }
                        } else { Err("SKY_BUSY".into()) };
                        match result {
                            Ok(data) if current() => desktop::reply_data(call.id, data),
                            _ => desktop::fail_reply(&call.id, "SKY_TARGET_NOT_VERIFIED"),
                        }
                    }
                    "gpu_v2_info" | "gpu_v2_read" | "gpu_v2_png" | "gpu_v2_confirm" => {
                        let (epoch,video_epoch,leased,owns)={let s=owner.window_input.lock().unwrap();(s.epoch(),s.video_epoch(),s.capture_leased(),s.owns_lease(&call.button))};
                        windows.sync_window_epoch(epoch);
                        if call.op=="gpu_v2_confirm" {
                            let valid = match windows.sampled_source(&call) {
                                Some(key) => {
                                    let state=owner.window_input.lock().unwrap();
                                    call.button=="sky-sample-v1" && !closed.load(Ordering::Acquire) && !abort_mcp.load(Ordering::Acquire)
                                        && state.epoch()==epoch && state.streaming_source(key) && state.can_reopen_capture()
                                }
                                None if call.button == "sky-monitor-proof-v1" => {
                                    let state = owner.window_input.lock().unwrap();
                                    !closed.load(Ordering::Acquire) && !abort_mcp.load(Ordering::Acquire) && state.epoch() == epoch
                                        && windows.proof_source(&call).is_some_and(|key| state.streaming_source(key))
                                }
                                None => call.button!="sky-sample-v1",
                            };
                            let r=if valid { windows.confirm_gpu(&call,epoch,leased,owns) }
                                else { desktop::fail_reply(&call.id,"SKY_REVOKED") };
                            if matches!(&r,Frame::McpReply{ok:true,..}) {
                                observed_epoch=Some(epoch);
                                // A local preview on the original source is also required on resume.
                                if let Some(src)=windows.input_gpu.as_ref().filter(|src|src.starts_with("win3:")) {
                                    let mut state=owner.window_input.lock().unwrap();
                                    if state.epoch()==epoch && !state.automation_busy() { state.live_window_ticket=Some(src.clone()); }
                                }
                            } r
                        }else{
                            let live = call.op=="gpu_v2_png" && matches!(call.button.as_str(),"sky-frame-v1"|"sky-reopen-v1"|"sky-sample-v1");
                            let reopen=live && call.button=="sky-reopen-v1";
                            let adaptive=live && call.button=="sky-sample-v1";
                            let valid=|_:i64| {
                                let state=owner.window_input.lock().unwrap();
                                !closed.load(Ordering::Acquire) && !abort_mcp.load(Ordering::Acquire) && state.epoch()==epoch
                                    && (!live || call.x!=2 || state.streaming_source(&call.key))
                                    && (!(reopen || adaptive) || state.can_reopen_capture())
                            };
                            let zero = live && call.x==2 && call.button=="sky-frame-v1" && call.delta>0 &&
                                process_exe.as_deref()==Some("Yomori.SessionDesktop") && !leased && after_input_sequence.is_none() &&
                                valid(0) && owner.window_input.lock().unwrap().take_zero_read(&call.key,call.delta);
                            let result=if zero {
                                Ok(desktop::reply_data(call.id.clone(),format!("sky_unwritten_v1:{}",call.delta)))
                            } else { windows.gpu_v2(&call,process_exe.as_deref().unwrap_or_default(),epoch,(&probes,video_epoch),leased,owns,timing.as_mut(),valid) };
                            let result = match result {
                                Err(e) if e == "SKY_POLL_UNWRITTEN" && adaptive && call.end_x == 1 && valid(0) =>
                                    Ok(desktop::reply_data(call.id.clone(), "sky_poll_unwritten_v1".into())),
                                other => other,
                            };
                            if call.op=="gpu_v2_info" && matches!(call.button.as_str(),"sky-monitor-v2"|"sky-monitor-v3") && matches!(&result,Ok(Frame::McpReply{ok:true,..})) {
                                let mut state=owner.window_input.lock().unwrap();
                                if state.epoch()==epoch {state.offer_desktop(windows.desk_ticket());}
                            }
                            if live {
                                let code=match &result{
                                    Ok(Frame::McpReply{data,..}) if data=="sky_frame_idle_v1"=>1,
                                    Ok(Frame::McpReply{data,..}) if data=="sky_frame_stale_v1"=>8,
                                    Err(e) if e=="SKY_REVOKED" || e=="MCP_DESKTOP_SESSION_CHANGED"=>9,
                                    Ok(_)=>0,
                                    Err(e) if e.contains("复制前")=>2,
                                    Err(e) if e.contains("交付前")=>3,
                                    Err(e) if e.contains("时钟") || e.contains("源时间") || e.contains("时间复核")=>4,
                                    Err(e) if e.contains("显存槽") || e.contains("纹理") || e.contains("互斥锁")=>5,
                                    Err(e) if e.contains("FOREGROUND") || e.contains("LAYOUT") || e.contains("MONITOR")=>6,
                                    Err(_)=>7,
                                };
                                if code!=0 || reopen {owner.log.trace("agent_sky_capture",&call.id,if reopen{2}else if adaptive{3}else{1},code,request_started.elapsed().as_millis() as u64);}
                                if matches!(code,2|3|5){desktop::fail_reply(&call.id,"SKY_COPY_FAILED")}
                                else {result.unwrap_or_else(|_|desktop::fail_reply(&call.id,"SKY_SOURCE_FAILED"))}
                            }else{result.unwrap_or_else(|e|desktop::fail_reply(&call.id,e))}
                        }
                    }
                    "window_capabilities" => WindowFrames::capability(call.id),
                    "window_input_capabilities" if call.text == "sky-monitor-proof-v1" => desktop::reply_data(call.id,"sky-monitor-proof-v1".into()),
                    "window_input_capabilities" if call.text == "sky-shell-v3" => desktop::reply_data(call.id,"sky-shell-v3".into()),
                    "window_input_capabilities" if call.text == "sky-shell-v2" => desktop::reply_data(call.id,"sky-shell-v2".into()),
                    "window_input_capabilities" if call.text == "sky-shell-v1" => desktop::reply_data(call.id, "sky-shell-v1".into()),
                    "window_input_capabilities" if call.text == "sky-receipt-v1" => desktop::reply_data(call.id, "sky-receipt-v1".into()),
                    "window_input_capabilities" if call.text == "sky-receipt-v2" => desktop::reply_data(call.id, "sky-receipt-v2".into()),
                    "window_input_capabilities" if call.text == "sky-sample-v1" => desktop::reply_data(call.id, "sky-sample-v1".into()),
                    "window_input_capabilities" if call.text == "sky-frame-v1" => desktop::reply_data(call.id, "sky-frame-v1".into()),
                    "window_input_capabilities" if call.text == "sky-bound-window-v1" => desktop::reply_data(call.id, call.text),
                    "window_input_capabilities" if call.text == video::LIVE_WINDOW => desktop::reply_data(call.id, call.text),
                    "window_input_capabilities" if call.text == "unified_input_v1" => desktop::reply_data(call.id, "unified_input_v1".into()),
                    "window_input_capabilities" if call.text == "mcp-receipt-v1" => desktop::reply_data(call.id, "mcp-receipt-v1".into()),
                    "input_batch_v1" => {
                        let mut state=owner.window_input.lock().unwrap();
                        let eligible=state.zero_candidate(&call.key,call.delta);
                        let expired=queued.is_some_and(|(_,at)| at.elapsed()>=Duration::from_secs(2));
                        let transfer = state.transfer_owner(&call.key);
                        let delegated = if transfer { active_flag(&owner) } else { None };
                        let admitted = if transfer {
                            delegated.as_ref().is_some_and(|f| f.owns_transfer_input(&call.key))
                        } else { !owner.busy.load(Ordering::SeqCst) };
                        let current=queued.is_some_and(|(epoch,_)| epoch==state.epoch()) && !closed.load(Ordering::Acquire)
                            && admitted
                            && !owner.legacy_uncertain.load(Ordering::Acquire);
                        if !current || expired {
                            let age=queued.map_or(0,|(_,at)|at.elapsed().as_millis() as u64);
                            owner.log.trace("agent_input_reject",&call.id,1,if expired {9}else{10},age);
                            if current && expired && state.consume_expired(&call.key,call.delta) {
                                desktop::reply_data(call.id,format!("sky_zero_v1:{}:9",call.delta))
                            } else { desktop::fail_reply(&call.id,"INPUT_RETIRED") }
                        } else {
                            match state.prepare_automation(&mut windows,&call){
                                Err(e)=>{
                                    let code=if eligible {state.rejected_before_job(&call.key,call.delta,&e)} else {None};
                                    if eligible { report_shell(1, code.unwrap_or(10)); }
                                    owner.log.trace("agent_input_reject",&call.id,2,code.unwrap_or(10),request_started.elapsed().as_millis() as u64);
                                    if call.button == "mcp-receipt-v1" && !eligible && call.delta > 0 {
                                        // No Job exists yet: this is the only ordinary zero-dispatch proof.
                                        let reason = match e.as_str() {
                                            "INPUT_REF_EXPIRED" | "WINDOW_REF_INVALID" => "reference_expired",
                                            "WINDOW_LIFETIME_CHANGED" | "WINDOW_IDENTITY_CHANGED" | "WINDOW_CHANGED_OR_UNAVAILABLE" => "window_changed",
                                            "INPUT_FOCUS" | "WINDOW_FOCUS_CHANGED" | "WINDOW_NOT_FOREGROUND" | "INPUT_FOREGROUND" => "foreground",
                                            "INPUT_BUSY" => "busy",
                                            "INPUT_RETIRED" => "retired",
                                            "INPUT_POLICY" | "INPUT_KEYS" | "INPUT_POSITION" | "INPUT_CURSOR" | "INPUT_RELEASE_REQUIRED" |
                                            "INPUT_DURATION" | "INPUT_DUPLICATE_DOWN" | "INPUT_RELATIVE" | "INPUT_WHEEL" | "INPUT_SHAPE" |
                                            "INPUT_PATH" | "INPUT_MODE" | "INPUT_SCHEMA_CHANGED" => e.as_str(),
                                            _ => "target_validation",
                                        };
                                        desktop::reply_data(call.id,format!("mcp_zero_v1:{}:{}",call.delta,reason))
                                    } else if let Some(reason)=code {
                                        state.remember_zero(&call.key,call.delta,reason);
                                        desktop::reply_data(call.id,format!("sky_zero_v1:{}:{}",call.delta,reason))
                                    } else {
                                        desktop::fail_reply(&call.id,match e.as_str(){
                                            "INPUT_POLICY"|"INPUT_KEYS"|"INPUT_POSITION"|"INPUT_CURSOR"|"INPUT_RELEASE_REQUIRED"|"INPUT_DURATION"|"INPUT_DUPLICATE_DOWN"|"INPUT_RELATIVE"|"INPUT_WHEEL"|"INPUT_SHAPE"|"INPUT_PATH"|"INPUT_MODE"|"INPUT_RETIRED"|"INPUT_SCHEMA_CHANGED"=>e.as_str(), _=>"INPUT_TARGET"})
                                    }
                                }
                                Ok(job)=>{
                                    drop(state);
                                    let supervised = job.supervised();
                                    let input_owner = call.key.clone();
                                    let shared=Arc::clone(&owner);let dead=Arc::clone(&closed);let replies=tx_mcp.clone();let id=call.id.clone();
                                    if thread::Builder::new().name("unified-input".into()).spawn(move ||{
                                        let _request = WindowWgcRequest::enter(&id);
                                        WINDOW_PROBE_LOG.with(|slot| { slot.get_or_init(|| Arc::clone(&shared.log)); });
                                        if supervised { shared.log.trace("agent_sky_job",&id,1,0,request_started.elapsed().as_millis() as u64); }
                                        let result=job.run(&shared.window_input,||dead.load(Ordering::Acquire) || match &delegated {
                                            Some(flag) => !flag.owns_transfer_input(&input_owner),
                                            None => shared.busy.load(Ordering::SeqCst),
                                        });
                                        if supervised { shared.log.trace("agent_sky_job",&id,2,if result.is_ok(){1}else{0},request_started.elapsed().as_millis() as u64); }
                                        let reply=match result{Ok(data)=>desktop::reply_data(id,data),Err(_)=>{
                                            shared.log.trace("agent_input_reject",&id,3,11,request_started.elapsed().as_millis() as u64);
                                            desktop::fail_reply(&id,"INPUT_INTERRUPTED")
                                        }};
                                        let _=replies.send(reply);
                                    }).is_err(){let _=owner.window_input.lock().unwrap().stop_automation(Some(&call.key));desktop::fail_reply(&call.id,"INPUT_WORKER")}
                                    else{continue;}
                                }
                            }
                        }
                    }
                    "window_input_capabilities" if call.text == "sky_monitor_v1" => {
                        let available = !owner.busy.load(Ordering::SeqCst) && !owner.legacy_uncertain.load(Ordering::Acquire)
                            && !owner.window_input.lock().unwrap().blocks_legacy() && WindowFrames::single_monitor_ready();
                        desktop::reply_data(call.id, if available { "sky_monitor_v1" } else { "unavailable" }.into())
                    }
                    "window_input_capabilities" if call.text == "sky_control_v3" => desktop::reply_data(call.id, "sky_control_v3".into()),
                    "window_input_capabilities" if call.text == "sky_control_v2" => desktop::reply_data(call.id, "sky_control_v2".into()),
                    "window_input_capabilities" if call.text == "window_input_extensions_v1" => desktop::reply_data(call.id,
                        serde_json::json!({"version":1,"input_diagnostics":true,"move_frame_sync":true,"frame_diagnostics":true}).to_string()),
                    "window_input_capabilities" => desktop::reply_data(call.id,
                        if call.text == window_input::V2 { window_input::V2 } else { window_input::CAPABILITY }.into()),
                    "window_activate_capabilities" => {
                        let state = owner.window_input.lock().unwrap();
                        if state.blocks_legacy() || owner.busy.load(Ordering::SeqCst) {
                            desktop::fail_reply(&call.id, "WINDOW_BUSY")
                        } else { desktop::reply_data(call.id, "window_activate_v1".into()) }
                    }
                    "window_video_activate_v1" => {
                        observed_epoch = None;
                        let result = windows.activate_video(&call, process_exe.as_deref().unwrap_or_default(),
                            queued, &owner.window_input, &probes, || closed.load(Ordering::Acquire)
                                || abort_mcp.load(Ordering::Acquire) || owner.busy.load(Ordering::SeqCst));
                        match result {
                            Ok(data) => desktop::reply_data(call.id, data),
                            Err(error) => desktop::fail_reply(&call.id, error),
                        }
                    }
                    "window_activate" => {
                        let mut reported = std::collections::BTreeSet::new();
                        let result = windows.activate(process_exe.as_deref(), queued, &owner.window_input,
                            || closed.load(Ordering::Acquire) || abort_mcp.load(Ordering::Acquire)
                                || owner.busy.load(Ordering::SeqCst),
                            |stage, code| {
                                if reported.insert((stage, code)) {
                                    crate::gpu_direct_capture::trace_desktop_probe(&owner.log, &call.id,
                                        stage, code, request_started.elapsed().as_millis() as u64);
                                }
                            });
                        match result {
                            Ok(status) => desktop::reply_data(call.id, status.to_string()),
                            Err(error) => desktop::fail_reply(&call.id, error),
                        }
                    }
                    "gpu_window_info" | "gpu_window_read" | "gpu_info" | "gpu_read" | "gpu_control" | "gpu_png" | "gpu_confirm" => {
                        let started = Instant::now();
                        let mut cancelled_by = None;
                        let (epoch, leased, png_owner) = {
                            let input = owner.window_input.lock().unwrap();
                            (input.epoch(), input.blocks_legacy(), input.owns_lease(&call.button))
                        };
                        let mut reply = if call.op == "gpu_confirm" {
                            windows.confirm_gpu(&call, epoch, leased, png_owner)
                        } else {
                            windows.gpu_frame(&call, process_exe.as_deref(), epoch, leased, png_owner, timing.as_mut(), |lead| {
                                cancelled_by = if closed.load(Ordering::Acquire) { Some("disconnect") }
                                    else if abort_mcp.load(Ordering::Acquire) { Some("cancel") }
                                    else if owner.window_input.lock().unwrap().epoch() != epoch { Some("epoch") }
                                    else { None };
                                if cancelled_by.is_some() {
                                    return false;
                                }
                                let window = process_exe.is_some();
                                let count = &mut clock_samples[window as usize];
                                if *count < 3 {
                                    *count += 1;
                                    clock_sample = Some((if window { "window" } else { "channel" }, lead));
                                }
                                true
                            })
                        };
                        if let Some(t) = &timing {
                            if let Some(us) = t.identity.filter(|_| matches!(call.op.as_str(), "gpu_read" | "gpu_window_read")) {
                                identity_samples.push(us);
                                if identity_samples.len() == 100 {
                                    identity_samples.sort_unstable();
                                    owner.log.line(&format!("[window-identity-us] n=100 p50={} p95={} p99={}",
                                        identity_samples[49], identity_samples[94], identity_samples[98]));
                                    identity_samples.clear();
                                }
                            }
                        }
                        if call.op == "gpu_confirm" && matches!(&reply, Frame::McpReply { ok: true, .. }) {
                            observed_epoch = Some(epoch);
                        }
                        if let Frame::McpReply { ok: false, error, .. } = &reply {
                            if last_failure.is_none_or(|last| last.elapsed() >= Duration::from_secs(10)) {
                                let reason = cancelled_by.unwrap_or_else(|| {
                                    if error == crate::wgc_capture::export::NO_NEW_FRAME { "no-new-frame" }
                                    else if error.starts_with("WGC 取帧剩余时间不足") { "clock-budget" }
                                    else if error.contains("超时") { "timeout" }
                                    else if error.contains("过期") { "expired" }
                                    else { "rejected" }
                                });
                                let scope = if process_exe.is_some() || call.op == "gpu_confirm" { "window" } else { "channel" };
                                owner.log.line(&format!("GPU 请求未交付：scope={scope}, op={}, reason={reason}, elapsed_ms={}",
                                    call.op, started.elapsed().as_millis()));
                                last_failure = Some(Instant::now());
                            }
                        }
                        reply
                    }
                    op if matches!(op.trim().to_ascii_lowercase().as_str(), "observe_window" | "observe" | "screenshot")
                        && crate::gpu_direct_capture::publisher_running() =>
                        desktop::fail_reply(&call.id, "直连模式只能从显存取帧"),
                    "observe_window" => {
                        observed_epoch = Some(owner.window_input.lock().unwrap().epoch());
                        windows.observe(call.id, process_exe.as_deref())
                    }
                    "window_input" if window_input.as_ref().is_some_and(|input| input.action == "sky_step") => {
                        let result = match (window_input, queued) {
                            (Some(input), Some((epoch, received))) => window_input::sky_action::run(&owner.window_input, &windows,
                                &input, &call, epoch, observed_epoch, received, || closed.load(Ordering::Acquire)
                                || abort_mcp.load(Ordering::Acquire) || owner.busy.load(Ordering::SeqCst)),
                            _ => Err("SKY_EXPIRED".into()),
                        };
                        observed_epoch = None; // One attempt per confirmed frame, including failed dispatches.
                        match result {
                            Ok(data) => desktop::reply_data(call.id, data),
                            Err(error) => desktop::fail_reply(&call.id, error),
                        }
                    }
                    "window_input" => {
                        let mut state = owner.window_input.lock().unwrap();
                        let mut trace = diagnostics.then(|| serde_json::json!({
                            "queue_us": queued.map(|(_, at)| request_started.saturating_duration_since(at).as_micros() as u64),
                            "down_dispatched": null, "up_dispatched": null, "move_dispatched": null,
                            "position_verified_before": null, "position_verified_after": null,
                            "foreground_verified_before": null, "foreground_verified_after": null,
                            "pointer_drift_px": null, "window_geometry_changed": null, "interrupted": null
                        }));
                        let result = match (window_input, queued) {
                            (Some(input), Some((epoch, received))) if matches!(input.action.as_str(), "click" | "fullscreen_key") => {
                                if closed.load(Ordering::Acquire) || received.elapsed() >= Duration::from_millis(1500) {
                                    Err("WINDOW_CLICK_EXPIRED".into())
                                } else {
                                    match state.begin_click(&windows, &input, &call, epoch, observed_epoch,
                                        owner.busy.load(Ordering::SeqCst), tx_mcp.clone(), &mut trace) {
                                        Ok(()) => { owner.input_wake.notify_one(); continue; }
                                        Err(error) => Err(error),
                                    }
                                }
                            }
                            (Some(input), Some((epoch, received))) if !closed.load(Ordering::Acquire)
                                && received.elapsed() < Duration::from_secs(2) =>
                                state.execute(&windows, &input, &call, epoch, observed_epoch, owner.busy.load(Ordering::SeqCst), &mut trace),
                            _ => Err("窗口输入请求缺少参数、已断开或排队超时".to_string()),
                        };
                        match result {
                            Ok(data) => desktop::reply_data(call.id, data),
                            Err(error) => {
                                let mut failed = desktop::fail_reply(&call.id, error);
                                if let (Some(t), Frame::McpReply { data, .. }) = (trace, &mut failed) {
                                    *data = serde_json::json!({"diagnostics": t}).to_string();
                                }
                                failed
                            }
                        }
                    }
                    _ => {
                        let is_input = matches!(call.op.trim().to_ascii_lowercase().as_str(),
                            "move" | "move_relative" | "click" | "double_click" | "drag" | "wheel" | "key" | "key_press" | "type");
                        if is_input && owner.window_input.lock().unwrap().blocks_legacy() {
                            desktop::fail_reply(&call.id, "该会话的窗口输入被租约占用或尚未确认释放")
                        } else {
                            let reply = desktop::execute(call, &abort_mcp, &owner.log);
                            if is_input && !matches!(&reply, Frame::McpReply { ok: true, .. }) {
                                owner.legacy_uncertain.store(true, Ordering::SeqCst);
                            }
                            reply
                        }
                    }
                };
                if let (Some(enqueued), Some(t), Frame::McpReply { frame_timing_us, data, ok, frame_seq, .. }) =
                    (timing_start, timing, &mut reply) {
                    *frame_timing_us = Some([Some(request_started.saturating_duration_since(enqueued).as_micros() as u64),
                        Some(request_started.elapsed().as_micros() as u64), t.wait, t.clock, t.export]);
                    if timed_frame && *ok {
                        *data = serde_json::json!({"source": data.as_str(), "source_to_dequeue_us": t.source_to_dequeue_us,
                            "input_to_source_us": windows.input_fence.map(|(_, time)| (*frame_seq - time) / 10)}).to_string();
                    }
                }
                if window_operation && matches!(&reply, Frame::McpReply { ok: false, .. }) {
                    owner.log.trace("agent_window_request_rejected", reply.id(), 0, 0, request_started.elapsed().as_millis() as u64);
                }
                if gpu_operation && matches!(&reply, Frame::McpReply { ok: false, error, .. } if error != crate::wgc_capture::export::NO_NEW_FRAME) {
                    owner.log.trace("agent_gpu_request_rejected", reply.id(), 0, 0, request_started.elapsed().as_millis() as u64);
                }
                if let Err(error) = send_mcp_reply(&tx_mcp, reply, &owner.log, "发送桌面操作回执") {
                    owner.log.diagnostic(&error);
                    break;
                }
                if let Some((scope, lead)) = clock_sample {
                    owner.log.line(&format!("WGC 源时间已复核：scope={scope}, lead_100ns={lead}"));
                }
            }
            for pending in mcp_rx.try_iter() {
                owner.log.trace("agent_mcp_request_retired", &pending.call.id, 0, 0, 0);
            }
        }
    }).map_err(|e| format!("启动桌面操作线程失败：kind={:?} os={:?}", e.kind(), e.raw_os_error()))?;

    let result = shared.output.attach_with_raw_budget(&tx, &shared.last_status, raw_pending).and_then(|_| read_loop(
        &mut reader, &tx, &mcp_tx, &mcp_abort, shared, config, Duration::from_secs(seconds), video_sources,
    ));
    let reason = match result {
        Ok(reason) => reason,
        Err(reason) => {
            shared.log.diagnostic(&format!("已认证会话中断：{reason}"));
            "已认证会话中断，等待重连".to_string()
        }
    };
    shared.output.detach(&shared.log);
    mcp_closed.store(true, Ordering::Release);
    mcp_abort.store(true, Ordering::Release);
    if let Err(error) = shared.window_input.lock().unwrap().disconnect() { shared.log.line(&error); }
    drop(mcp_tx);
    if let Err(error) = stream.shutdown(Shutdown::Both) {
        if error.kind() != std::io::ErrorKind::NotConnected {
            shared.log.diagnostic(&format!("关闭会话套接字失败：kind={:?} os={:?}", error.kind(), error.raw_os_error()));
        }
    }
    if let Err(error) = crate::gpu_direct_capture::stop_matching_publisher("", &shared.log, None) {
        shared.log.diagnostic(&format!("断开会话时清理显存发布器失败：{error}"));
    }
    if mcp_worker.join().is_err() { shared.log.diagnostic("桌面操作线程 panic 后退出。"); }
    drop(tx);
    if writer.join().is_err() { shared.log.diagnostic("会话写入线程 panic 后退出。"); }
    Ok(reason)
}

/// 会话期的一行：要么读到一条完整行，要么这一拍没数据，要么对端关了。
enum LineRead {
    Line(String),
    Idle,
    Closed,
}

/// 自己管缓冲的按行读取器。
///
/// 为什么不用 `BufReader::read_line` + 清空 socket 读超时：
///   1. 读超时一旦触发，`read_line` 会把已读到的半截数据丢掉，`\n` 分帧随即错位；
///   2. 更致命的是「超时」与「断线」被混成一个错误 —— 代理空闲几秒就自己重连，
///      用户看到的是代理反复掉线上线（实测 socket 超时清也清不掉）。
/// 这里把超时翻译成 `Idle`：缓冲区原样保留，调用方顺手发心跳，然后接着读。
struct LineReader<R: Read> {
    inner: R,
    buffer: Vec<u8>,
    scanned: usize,
}

impl<R: Read> LineReader<R> {
    fn new(inner: R) -> Self {
        Self { inner, buffer: Vec::with_capacity(8192), scanned: 0 }
    }

    fn next(&mut self) -> Result<LineRead, String> {
        self.next_before(None)
    }

    fn next_before(&mut self, deadline: Option<Instant>) -> Result<LineRead, String> {
        loop {
            if deadline.is_some_and(|limit| Instant::now() >= limit) {
                return Err(format!("握手等待回应超时：buffered={}", self.buffer.len()));
            }
            if let Some(offset) = self.buffer[self.scanned..].iter().position(|byte| *byte == b'\n') {
                let position = self.scanned + offset;
                if position > proto::MAX_SHOT_LINE_BYTES + 1 {
                    return Err(format!("会话帧超过缓冲上限：bytes={position}"));
                }
                let mut line: Vec<u8> = self.buffer.drain(..=position).collect();
                self.scanned = 0;
                line.pop();
                if line.last() == Some(&b'\r') {
                    line.pop();
                }
                return String::from_utf8(line)
                    .map(LineRead::Line)
                    .map_err(|error| format!("会话帧 UTF-8 无效：bytes={} offset={}",
                        error.as_bytes().len(), error.utf8_error().valid_up_to()));
            }
            if self.buffer.len() > proto::MAX_SHOT_LINE_BYTES + 1 {
                return Err(format!("未终止的会话帧超过缓冲上限：bytes={}", self.buffer.len()));
            }
            self.scanned = self.buffer.len();

            let mut chunk = [0u8; 8192];
            match self.inner.read(&mut chunk) {
                Ok(0) if self.buffer.is_empty() => return Ok(LineRead::Closed),
                Ok(0) => return Err(format!("会话连接关闭时仍有未完成的帧：bytes={}", self.buffer.len())),
                Ok(count) => self.buffer.extend_from_slice(&chunk[..count]),
                Err(error) => match error.kind() {
                    std::io::ErrorKind::WouldBlock | std::io::ErrorKind::TimedOut => {
                        return Ok(LineRead::Idle)
                    }
                    std::io::ErrorKind::Interrupted => continue,
                    _ => return Err(format!("读取会话套接字失败：kind={:?} os={:?} buffered={}",
                        error.kind(), error.raw_os_error(), self.buffer.len())),
                },
            }
        }
    }
}

/// 握手用：等一条帧，最多等 `within`（握手期不允许空闲）。
fn read_frame_within<R: Read>(reader: &mut LineReader<R>, within: Duration) -> Result<Option<Frame>, String> {
    let deadline = Instant::now() + within;
    loop {
        match reader.next_before(Some(deadline))? {
            LineRead::Closed => return Ok(None),
            LineRead::Line(text) => return proto::parse_line(&text).map(Some),
            LineRead::Idle => continue,
        }
    }
}

fn epoch_seconds() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|span| span.as_secs() as i64)
        .unwrap_or(0)
}

fn writer_loop(mut socket: TcpStream, rx: Receiver<Frame>, log: Arc<AgentLog>, raw_pending: Arc<std::sync::atomic::AtomicUsize>) {
    while let Ok(frame) = rx.recv() {
        // Only this connection owns this counter. It cannot decrement a replacement connection.
        struct Pending<'a>(Option<&'a std::sync::atomic::AtomicUsize>);
        impl Drop for Pending<'_> {
            fn drop(&mut self) { if let Some(count) = self.0 { count.fetch_sub(1, Ordering::AcqRel); } }
        }
        let _raw = Pending(matches!(&frame, Frame::RawLogV1 { .. }).then_some(raw_pending.as_ref()));
        let line = match frame.to_line() {
            Ok(line) => line,
            Err(error) => {
                if let Frame::Shot { id, stage, data, .. } = &frame {
                    log.trace("agent_shot_frame_encode", id, shot::phase_code(stage), data.len() as i64, 0);
                }
                log.trace("agent_frame_encode_failed", frame.id(), 0, 0, 0);
                log.diagnostic(&format!("帧序列化失败：{error}"));
                continue;
            }
        };
        if let Err(error) = socket.write_all(format!("{line}\n").as_bytes()) {
            if let Frame::Shot { id, stage, .. } = &frame {
                log.trace("agent_shot_socket_write", id, shot::phase_code(stage), error.raw_os_error().map_or(-1, i64::from), 0);
            }
            log.trace("agent_frame_write_failed", frame.id(), 0, error.raw_os_error().map_or(-1, i64::from), 0);
            log.diagnostic(&format!("写会话帧失败，写线程退出：kind={:?} os={:?}", error.kind(), error.raw_os_error()));
            if let Err(shutdown) = socket.shutdown(Shutdown::Both) {
                if shutdown.kind() != std::io::ErrorKind::NotConnected {
                    log.diagnostic(&format!("写入失败后无法关闭会话套接字：os={:?}", shutdown.raw_os_error()));
                }
            }
            return;
        }
    }
}

struct McpWork {
    call: CallParams,
    process_exe: Option<String>,
    window_input: Option<WindowInput>,
    after_input_sequence: Option<i64>,
    queued: Option<(u64, Instant)>,
    timing_start: Option<Instant>,
    diagnostics: bool,
}

fn send_frame(tx: &Sender<Frame>, frame: Frame, stage: &str) -> Result<(), String> {
    tx.send(frame).map_err(|_| format!("{stage}失败：会话写入线程已退出"))
}

fn send_mcp_reply(tx: &Sender<Frame>, reply: Frame, log: &AgentLog, stage: &str) -> Result<(), String> {
    tx.send(reply).map_err(|err| {
        log.trace("agent_mcp_reply_queue_failed", err.0.id(), 0, 0, 0);
        format!("{stage}失败：会话写入线程已退出")
    })
}

struct RelativeButtonGuard<'a> {
    held: u8,
    shared: &'a Arc<Shared>,
}

impl Drop for RelativeButtonGuard<'_> {
    fn drop(&mut self) {
        if self.held == 0 {
            return;
        }
        if let Err(error) = desktop::inject_relative_stream(0, 0, 0, self.held, 0, false, &self.shared.log) {
            self.shared.legacy_uncertain.store(true, Ordering::SeqCst);
            self.shared.log.diagnostic(&format!("断开会话时释放相对鼠标按键失败：{error}"));
        }
        self.held = 0;
    }
}

fn read_loop<R: std::io::Read>(
    reader: &mut LineReader<R>,
    tx: &Sender<Frame>,
    mcp_tx: &Sender<McpWork>,
    mcp_abort: &Arc<AtomicBool>,
    shared: &Arc<Shared>,
    config: &SessionConfig,
    heartbeat: Duration,
    video_sources: Arc<video::Sources>,
) -> Result<String, String> {
    struct RevokeUnclaimedOnDisconnect<'a>(&'a Shared,String);
    impl Drop for RevokeUnclaimedOnDisconnect<'_> {
        fn drop(&mut self) {
            let active=self.0.runner.lock().ok().and_then(|r|r.as_ref().and_then(std::sync::Weak::upgrade));
            if let Some(r)=active {r.stall_disconnect(&self.1);}
            if let Some(flag) = active_flag(self.0) { flag.revoke_transfer(&self.1); }
        }
    }
    let stall_generation = crate::stall::token();
    let _revoke_unclaimed=RevokeUnclaimedOnDisconnect(shared,stall_generation.clone());
    let owner = Arc::clone(shared);
    let mut videos = video::Workers::new(video_sources.clone(), Arc::new(move |epoch, observe| {
        if owner.recovery.lock().unwrap().as_ref().is_some_and(|(_, until)| *until > Instant::now()) { return false; }
        let input = owner.window_input.lock().unwrap();
        input.video_epoch() == epoch && (observe || !input.blocks_legacy())
    }));
    let mut last_beat = Instant::now();
    let mut rel_buttons = RelativeButtonGuard { held: 0, shared };
    let mut mas_extension_logged = false;
    loop {
        // 读 socket 只做这一件事：解析 → 投递。任务在别的线程跑。
        let frame = match reader.next()? {
            LineRead::Closed => return Ok("主控断开连接".to_string()),
            LineRead::Idle => {
                // 空闲拍：只要会话还在，就按周期发 ping 让主控的「20 秒内有消息」判定保持新鲜。
                // 代理静默的话，主控会把在线通道判成掉线，用户点开跑直接被拒。
                if last_beat.elapsed() >= heartbeat {
                    last_beat = Instant::now();
                    send_frame(tx, Frame::Ping { id: String::new(), t: epoch_seconds() }, "发送心跳")?;
                }
                continue;
            }
            LineRead::Line(text) => match proto::parse_line(&text) {
                Ok(frame) => frame,
                Err(error) => {
                    shared.log.line(&format!("丢弃无法解析的会话帧：{error}"));
                    continue;
                }
            },
        };

        match frame {
            Frame::Ping { t, .. } => {
                send_frame(tx, Frame::Pong { id: String::new(), t }, "回复心跳")?;
            }
            Frame::Command { id, tasks, shutdown_after_done, shutdown_delay_seconds,
                enable_timeout_screenshot, enable_log_error_screenshot, enable_model_log_error_screenshot,
                pre_wait_done_for_order, include_stats_runs, stall_guards, raw_log_v1, .. } => {
                if let Some(index) = task::legacy_mas_task_index(&tasks) {
                    shared.log.trace("agent_mas_command_rejected", &id, index as i32 + 1, 0, 0);
                    shared.log.line("收到旧版 MAS 任务指令：当前版本已移除该执行方式，已拒绝整批任务，不启动任何脚本。");
                    send_frame(tx, Frame::Ack { id, ok: false }, "发送旧版 MAS 任务拒绝回执")?;
                    continue;
                }
                let mut input = shared.window_input.lock().unwrap();
                if shared.recovery.lock().unwrap().as_ref().is_some_and(|(_, until)| *until > Instant::now()) {
                    send_frame(tx, Frame::Ack { id, ok: false }, "结案核查期间拒绝启动")?;
                    continue;
                }
                if input.automation_busy() {send_frame(tx,Frame::Ack{id,ok:false},"INPUT_BUSY")?;continue;}
                if input.blocks_legacy() {
                    if let Err(error) = input.stop() {
                        shared.log.line(&error);
                        shared.log.trace("agent_command_window_release_failed", &id, 0, 0, 0);
                        let reply = send_frame(tx, Frame::Ack { id: id.clone(), ok: false }, "发送窗口租约清理失败回执");
                        shared.log.trace("agent_ack_queue", &id, 0, i64::from(reply.is_ok()), 0);
                        reply?;
                        continue;
                    }
                }
                start_command(shared, tx, config, id, tasks,
                    shutdown_after_done, shutdown_delay_seconds,
                    enable_timeout_screenshot, enable_log_error_screenshot, enable_model_log_error_screenshot,
                    pre_wait_done_for_order, include_stats_runs, stall_guards, stall_generation.clone(), raw_log_v1);
            }
            Frame::TaskStallFail {id,request_id,index,attempt_id,ticket,observed_ms,stable_tiles} => {
                let runner=shared.runner.lock().ok().and_then(|r|r.as_ref().and_then(std::sync::Weak::upgrade));
                let result=runner.map_or("already_finished",|r|r.stall_enqueue(&id,&stall_generation,crate::stall::Request{
                    id:request_id.clone(),attempt:attempt_id.clone(),index,ticket,observed:observed_ms,stable:stable_tiles}));
                send_frame(tx,Frame::TaskStallReply{id,request_id,index,attempt_id,result:result.into()},"发送卡死请求回执")?;
            }
            Frame::Stop { id, emergency, stop_script_only } => {
                let flag = command_control(shared, &id);
                shared.log.trace("agent_stop", &id, if stop_script_only { 1 } else { 0 }, if flag.is_none() { 2 } else { i64::from(emergency) }, 0);
                match flag {
                    Some(flag) => {
                        shared.log.line(&format!("收到停止请求（紧急={emergency}，仅停脚本={stop_script_only}）。"));
                        flag.request_with(emergency, stop_script_only);
                    }
                    None => shared.log.line("收到停止请求，但当前没有在执行的任务。"),
                }
            }
            Frame::SetPaused { id, paused, pause_revision } => {
                if let Some(flag) = command_control(shared, &id) {
                    if flag.set_paused(paused, pause_revision) {
                        let runner = shared.runner.lock().ok().and_then(|s| s.as_ref().and_then(std::sync::Weak::upgrade));
                        if let Some(r) = runner {
                            if paused { r.stall_invalidate(&id); }
                            r.publish_pause(&id);
                        }
                    }
                } else {
                    shared.log.trace("agent_control_unavailable", &id, 0, 2, 0);
                }
            }
            Frame::CaptureLogError { id, task_name, capture_id, tail_token } => {
                let runner = match shared.runner.lock() {
                    Ok(slot) => slot.as_ref().and_then(std::sync::Weak::upgrade),
                    Err(_) => {
                        shared.log.trace("agent_control_lock_failed", &id, 0, 3, 0);
                        None
                    }
                };
                if let Some(runner) = runner {
                    runner.request_log_error_shot(&id, tail_token, task_name, capture_id);
                } else {
                    shared.log.trace("agent_control_unavailable", &id, 0, 3, 0);
                }
            }
            Frame::Pong { .. } => {}
            Frame::McpCall {
                id, op, x, y, end_x, end_y, width, height, max_width,
                delta, scancode, extended, hold_ms, button, key, text,
                process_exe, window_input, after_input_sequence, frame_timing, diagnostics, exclude_cursor,
            } => {
                if matches!(op.as_str(),"task_stall_capabilities"|"task_stall_target"|"task_stall_confirm"){
                    let data=if op=="task_stall_capabilities" {Some("task_stall_v1".into())} else {
                        let runner=shared.runner.lock().ok().and_then(|r|r.as_ref().and_then(std::sync::Weak::upgrade));
                        runner.and_then(|r|r.stall_query(&key,&stall_generation,&op,&text))
                    };
                    let reply=match data{Some(v)=>desktop::reply_data(id,v),None=>desktop::fail_reply(&id,"STALL_TARGET_UNAVAILABLE")};
                    send_mcp_reply(tx,reply,&shared.log,"发送当前任务卡死检测状态")?;continue;
                }
                let normalized = op.trim().to_ascii_lowercase();
                let video = matches!(normalized.as_str(), "gpu_video_info" | "gpu_video_read" | "gpu_video_stop" | "gpu_video_release" | "gpu_video_start_v1");
                let requires_window = video || normalized == "window_video_activate_v1" || matches!(normalized.as_str(), "windows_list" | "window_v2_action" | "sky_window_check_v1" | "sky_live_window_check_v1" | "sky_idle_v1" | "gpu_v2_info" | "gpu_v2_read" | "gpu_v2_png" | "window_activate" | "gpu_window_info" | "gpu_window_read");
                let invalid = if process_exe.is_some() && !requires_window && !matches!(normalized.as_str(), "observe_window" | "gpu_info" | "gpu_read" | "gpu_control" | "gpu_png") { 1 }
                    else if process_exe.is_none() && requires_window { 2 }
                    else if window_input.is_some() && normalized != "window_input" { 3 }
                    else if normalized == "window_video_activate_v1" && (op != normalized || after_input_sequence.is_some()
                        || exclude_cursor || frame_timing || diagnostics || !button.is_empty()) { 5 }
                    else if video && (op != normalized || after_input_sequence.is_some() || exclude_cursor || frame_timing
                        || diagnostics || (op != "gpu_video_info" && !button.is_empty())) { 5 }
                    else if diagnostics && !matches!(normalized.as_str(), "gpu_control" | "gpu_v2_read") &&
                        !(normalized == "window_input" && window_input.as_ref().is_some_and(|i| matches!(i.action.as_str(), "click" | "move"))) { 4 }
                    else { 0 };
                if invalid != 0 {
                    shared.log.trace("agent_mcp_invalid_parameters", &id, 0, invalid, 0);
                    send_mcp_reply(tx, desktop::fail_reply(&id, "窗口参数与操作不匹配"), &shared.log, "回复窗口参数校验")?;
                } else if op == "task_handoff_v1" {
                    let state = shared.window_input.lock().unwrap();
                    let result = if rel_buttons.held == 0 && !shared.legacy_uncertain.load(Ordering::Acquire) && state.recovery_clear() {
                        command_control(shared, &key).and_then(|flag| flag.transfer_action(&stall_generation, (x, delta), &text, &button))
                    } else { None };
                    drop(state);
                    let reply = match result {
                        Some(status) => desktop::reply_data(id, status.into()),
                        None => desktop::fail_reply(&id, "HANDOFF_NOT_READY"),
                    };
                    send_mcp_reply(tx, reply, &shared.log, "task handoff")?;
                } else if op == "handoff_input_v1" {
                    let mut state = shared.window_input.lock().unwrap();
                    let accepted = text.split_once(':').is_some_and(|(ticket, reference)| {
                        button == "window" && reference.len() == 32 && rel_buttons.held == 0 && state.recovery_clear() &&
                        shared.busy.load(Ordering::SeqCst) && !shared.legacy_uncertain.load(Ordering::Acquire) &&
                        active_flag(shared).is_some_and(|f| f.transfer_input(&stall_generation, ticket, &key)) &&
                        state.open_transfer(&key, reference)
                    });
                    drop(state);
                    let reply = if accepted { desktop::reply_data(id,"unified_input_v1".into()) } else { desktop::fail_reply(&id,"INPUT_BUSY") };
                    send_mcp_reply(tx, reply, &shared.log, "handoff input")?;
                } else if op=="input_idle_v1" {
                    let idle = rel_buttons.held==0 && !shared.legacy_uncertain.load(Ordering::Acquire)
                        && shared.window_input.lock().unwrap().recovery_clear();
                    send_mcp_reply(tx, desktop::reply_data(id, if idle {"idle"} else {"busy"}.into()), &shared.log, "input idle")?;
                } else if op=="input_open_v1" {
                    // Ordered with end/pulse on this connection: a late open cannot overtake a stop.
                    let mut state=shared.window_input.lock().unwrap();
                    let ok=rel_buttons.held==0 && !shared.busy.load(Ordering::SeqCst) && !shared.legacy_uncertain.load(Ordering::Acquire)
                        && !shared.recovery.lock().unwrap().as_ref().is_some_and(|(_,until)|*until>Instant::now())
                        && state.open_automation(&key,&button,&text).is_ok();
                    drop(state);
                    let reply=if ok{desktop::reply_data(id,"unified_input_v1".into())}else{desktop::fail_reply(&id,"INPUT_BUSY")};
                    send_mcp_reply(tx,reply,&shared.log,"unified input open")?;
                } else if matches!(op.as_str(),"input_pulse_v1"|"input_end_v1") {
                    let mut state=shared.window_input.lock().unwrap();
                    let result=if op=="input_end_v1"{state.stop_automation(Some(&key))}else{state.pulse_automation(&key)};
                    let running=result.is_ok() && op=="input_pulse_v1" && delta>0 && state.live_step(&key,delta,button=="cut");
                    drop(state);
                    let reply=match result{Ok(())=>desktop::reply_data(id,if op=="input_end_v1"{"released"}else if running {"working"}else{"renewed"}.into()),Err(_)=>desktop::fail_reply(&id,"INPUT_RETIRED")};
                    send_mcp_reply(tx,reply,&shared.log,"unified input control")?;
                } else if op == "sky_abort_v2" && !button.is_empty() {
                    // An issued lease may currently be dragging. Do not queue behind its worker.
                    let result = shared.window_input.lock().unwrap().abort_sky(&key, &text, &button);
                    let reply = match result {
                        Ok(()) => desktop::reply_data(id, "released".into()),
                        Err(error) => desktop::fail_reply(&id, error),
                    };
                    send_mcp_reply(tx, reply, &shared.log, "确认监督输入释放")?;
                } else if matches!(normalized.as_str(), "abort" | "release_all" | "window_input_stop") {
                    if normalized != "window_input_stop" { mcp_abort.store(true, Ordering::Release); }
                    let released = shared.window_input.lock().unwrap().stop();
                    videos.cancel_all();
                    let mut reply = if normalized != "window_input_stop" {
                        rel_buttons.held = 0;
                        let result = desktop::release_all(&id, &shared.log);
                        shared.legacy_uncertain.store(!matches!(&result, Frame::McpReply { ok: true, .. }), Ordering::SeqCst);
                        result
                    } else {
                        desktop::reply_data(id.clone(), String::new())
                    };
                    if let Err(error) = released {
                        shared.log.trace("agent_mcp_window_release_failed", &id, 0, 0, 0);
                        reply = desktop::fail_reply(&id, error);
                    }
                    send_mcp_reply(tx, reply, &shared.log, "回复窗口输入停止")?;
                } else if op == "gpu_video_release" {
                    let reply = match video_sources.release(&key) {
                        Ok(()) => desktop::reply_data(id, "released".into()),
                        Err(e) => desktop::fail_reply(&id, e),
                    };
                    send_mcp_reply(tx, reply, &shared.log, "释放只读窗口绑定")?;
                } else if op == "gpu_video_stop" {
                    if let Err(e) = videos.stop(&key, &text, &id, tx) {
                        send_mcp_reply(tx, desktop::fail_reply(&id, e), &shared.log, "停止只读窗口视频")?;
                    }
                } else if op == "gpu_video_start_v1" {
                    if let Err(e) = videos.start(&id, &key, &text, process_exe.as_deref().unwrap_or_default(), (width, height), tx) {
                        send_mcp_reply(tx, desktop::fail_reply(&id, e), &shared.log, "启动窗口发布")?;
                    }
                } else if op == "gpu_video_read" {
                    if let Err(e) = videos.read(&id, &key, &text, process_exe.as_deref().unwrap_or_default(), (width, height), tx) {
                        send_mcp_reply(tx, desktop::fail_reply(&id, e), &shared.log, "回复只读窗口视频")?;
                    }
                } else {
                    let queued = matches!(normalized.as_str(), "input_batch_v1" | "window_input" | "window_activate" | "window_v2_action" | "sky_window_check_v1" | "sky_idle_v1" | "window_video_activate_v1")
                        .then(|| (shared.window_input.lock().unwrap().epoch(), Instant::now()));
                    mcp_tx.send(McpWork { call: CallParams {
                        id, op, x, y, end_x, end_y, width, height, max_width,
                        delta, scancode, extended, hold_ms, button, key, text, exclude_cursor,
                    }, process_exe, window_input, after_input_sequence, queued, diagnostics,
                        timing_start: (frame_timing || (diagnostics && normalized != "window_input")).then(Instant::now) }).map_err(|err| {
                        shared.log.trace("agent_mcp_request_queue_failed", &err.0.call.id, 0, 0, 0);
                        "投递桌面操作失败：工作线程已退出"
                    })?;
                }
            }
            Frame::RelMouse { dx, dy, wheel, down, up, release_all, .. } => {
                if shared.window_input.lock().unwrap().blocks_legacy() {
                    // Never forget a release from the preceding F9 gesture. Only lift
                    // buttons the relative stream itself still owns.
                    let lift = if release_all { rel_buttons.held } else { up & rel_buttons.held };
                    if lift != 0 {
                        if desktop::inject_relative_stream(0,0,0,lift,0,false,&shared.log).is_ok() { rel_buttons.held &= !lift; }
                        else { shared.legacy_uncertain.store(true,Ordering::SeqCst); }
                    }
                    continue;
                }
                match desktop::inject_relative_stream(dx, dy, down, up, wheel, release_all, &shared.log) {
                    Ok(()) => {
                        if release_all {
                            rel_buttons.held = 0;
                        } else {
                            rel_buttons.held = (rel_buttons.held | (down & desktop::REL_BTN_ALL)) & !(up & desktop::REL_BTN_ALL);
                        }
                    }
                    Err(error) => {
                        if release_all || up != 0 || down != 0 {
                            shared.legacy_uncertain.store(true, Ordering::SeqCst);
                        }
                        shared.log.diagnostic(&format!("相对鼠标流注入失败：{error}"));
                    }
                }
            }
            Frame::MasExtension { id } => {
                if !mas_extension_logged {
                    mas_extension_logged = true;
                    shared.log.trace("agent_mas_frame_ignored", &id, 0, 0, 0);
                    shared.log.line("收到旧版 MAS 扩展帧：当前版本已移除 MAS 支持，已忽略该帧并继续普通会话。");
                }
            }
            Frame::Bye { .. } => return Ok("主控结束会话".to_string()),
            _ => shared.log.diagnostic("忽略未预期的协议帧类型。"),
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn command_control(shared: &Shared, id: &str) -> Option<Arc<StopFlag>> {
    let slot = match shared.stop.lock() {
        Ok(slot) => slot,
        Err(_) => {
            shared.log.trace("agent_control_lock_failed", id, 0, 1, 0);
            return None;
        }
    };
    let (command_id, flag) = slot.as_ref()?;
    (command_id == id).then(|| Arc::clone(flag))
}

fn start_command(
    shared: &Arc<Shared>,
    tx: &Sender<Frame>,
    config: &SessionConfig,
    id: String,
    tasks: Vec<serde_json::Value>,
    shutdown_after_done: bool,
    shutdown_delay_seconds: i32,
    enable_timeout_screenshot: bool,
    enable_log_error_screenshot: bool,
    enable_model_log_error_screenshot: bool,
    pre_wait_done_for_order: i32,
    include_stats_runs: bool,
    stall_guards:Vec<crate::stall::Guard>,
    stall_generation:String,
    raw_log_v1: bool,
) {
    let began = std::time::Instant::now();
    shared.log.trace("agent_receive", &id, 0, tasks.len() as i64, 0);
    let blocked=shared.stalled.lock().map_or(true,|mut slot|{
        if slot.as_ref().is_some_and(|r|r.has_stall_barrier()){true} else{*slot=None;false}
    });
    if blocked {
        shared.log.line("前一任务未确认退出：请先检查并关闭残留脚本；若仍无法核验，请在确认清理后重启本通道代理。此通道拒绝新任务，不影响其他通道。");
        if let Err(error)=send_frame(tx,Frame::Ack{id,ok:false},"发送残留脚本拒绝回执"){shared.log.diagnostic(&error);}
        return;
    }
    if shared.busy.swap(true, Ordering::SeqCst) {
        shared.log.trace("agent_reject", &id, 0, 1, began.elapsed().as_millis() as u64);
        // 同一时刻只跑一轮：主控有开跑闸门，正常不会撞上。
        // 真撞上时宁可明确拒绝，也不能让两轮任务抢同一批进程。
        shared.log.line("收到任务指令，但已有一轮任务在执行，拒绝。");
        if let Err(error) = send_frame(tx, Frame::Ack { id, ok: false }, "发送忙碌拒绝回执") {
            shared.log.diagnostic(&error);
        }
        return;
    }

    let specs = match task::parse_tasks(&tasks) {
        Ok(specs) => specs,
        Err(error) => {
            shared.log.trace("agent_reject", &id, 0, 2, began.elapsed().as_millis() as u64);
            shared.log.diagnostic(&error);
            shared.busy.store(false, Ordering::SeqCst);
            if let Err(error) = send_frame(tx, Frame::Ack { id, ok: false }, "发送任务表解析失败回执") {
                shared.log.diagnostic(&error);
            }
            return;
        }
    };

    let stop = StopFlag::new();
    let registered = match shared.stop.lock() {
        Ok(mut slot) => { *slot = Some((id.clone(), Arc::clone(&stop))); true }
        Err(_) => false,
    };
    if !registered {
        reject_before_launch(shared, tx, id, 1);
        return;
    }

    let runner = Runner::new(
        RunnerConfig {
            command_id: id.clone(),
            agent_user: config.user.clone(),
            agent_version: config.version.to_string(),
            shutdown_after_done,
            shutdown_delay_seconds,
            enable_timeout_screenshot,
            enable_log_error_screenshot,
            enable_model_log_error_screenshot,
            pre_wait_done_for_order,
            include_stats_runs, stall_guards, stall_generation,
            raw_log_epoch: if raw_log_v1 { shared.output.raw_epoch() } else { None },
        },
        Arc::clone(&shared.output),
        Arc::clone(&shared.log),
        Arc::clone(&stop),
        Arc::clone(&shared.stats),
        shared.shot_dir.clone(),
        Arc::clone(&shared.last_status),
    );
    let registered = match shared.runner.lock() {
        Ok(mut slot) => { *slot = Some(Arc::downgrade(&runner)); true }
        Err(_) => false,
    };
    if !registered {
        reject_before_launch(shared, tx, id, 3);
        return;
    }

    shared.log.line(&format!("收到任务指令，共 {} 个任务。", specs.len()));
    let (launch, ready) = mpsc::channel();
    let shared_for_task = Arc::clone(shared);
    let task_id = id.clone();
    // 任务线程：与读线程彻底分开，任务卡住也不会挡住 stop。
    let worker = thread::Builder::new().name("session-runner".into()).spawn(move || {
        let id = task_id;
        if ready.recv().is_err() {
            shared_for_task.log.trace("agent_runner_start_cancelled", &id, 0, 0, 0);
            clear_command(&shared_for_task, &id);
            return;
        }
        let summary = runner.run(specs);
        if runner.has_stall_barrier(){
            if let Ok(mut blocked)=shared_for_task.stalled.lock(){*blocked=Some(runner.clone());}
        }

        let phase = match (summary.stopped, summary.had_error) {
            (true, _) => "stopped",
            (false, true) => "error",
            _ => "done",
        };
        match shared_for_task.last_command.lock() {
            Ok(mut pair) => *pair = (id.clone(), phase.to_string()),
            Err(_) => shared_for_task.log.trace("agent_command_cleanup_failed", &id, 0, 4, 0),
        }

        let outcome = if summary.stopped { 2 } else if summary.had_error { 1 } else { 0 };
        shared_for_task.log.trace("agent_finished", &id, 0, outcome, began.elapsed().as_millis() as u64);
        finish_session(&shared_for_task, &summary, &id);
        clear_command(&shared_for_task, &id);
    });
    if let Err(error) = worker {
        shared.log.trace("agent_runner_start_failed", &id, 0, error.raw_os_error().map_or(-1, i64::from), 0);
        clear_command(shared, &id);
        if let Err(error) = send_frame(tx, Frame::Ack { id, ok: false }, "发送执行线程启动失败回执") {
            shared.log.diagnostic(&error);
        }
        return;
    }
    let queued = tx.send(Frame::Ack { id: id.clone(), ok: true }).is_ok();
    shared.log.trace("agent_ack_queue", &id, 0, i64::from(queued), began.elapsed().as_millis() as u64);
    if launch.send(()).is_err() {
        shared.log.trace("agent_runner_start_cancelled", &id, 0, 0, 0);
        clear_command(shared, &id);
    }
}

fn reject_before_launch(shared: &Shared, tx: &Sender<Frame>, id: String, lock: i64) {
    shared.log.trace("agent_control_lock_failed", &id, 0, lock, 0);
    clear_command(shared, &id);
    if let Err(error) = send_frame(tx, Frame::Ack { id, ok: false }, "发送任务控制初始化失败回执") {
        shared.log.diagnostic(&error);
    }
}

fn clear_command(shared: &Shared, id: &str) {
    match shared.stop.lock() {
        Ok(mut slot) => *slot = None,
        Err(_) => shared.log.trace("agent_command_cleanup_failed", id, 0, 1, 0),
    }
    match shared.runner.lock() {
        Ok(mut slot) => *slot = None,
        Err(_) => shared.log.trace("agent_command_cleanup_failed", id, 0, 3, 0),
    }
    shared.busy.store(false, Ordering::SeqCst);
}

/// 队列收束后才做会话处置：收尾任务只是登记动作，注销/断开在这里落地。
///
/// 顺序不能换：先把终态与 `bye` 排进写队列，再动会话 ——
/// 注销会立刻结束本进程，晚一步主控看到的就是"代理凭空消失"。
fn finish_session(shared: &Arc<Shared>, summary: &crate::runner::RunSummary, command: &str) {
    let (operation, outcome) = match summary.session_finish {
        task::finish_mode::DISCONNECT => {
            shared.log.trace("agent_wts_request", command, 0, 1, 0);
            (1, wts::disconnect())
        }
        task::finish_mode::LOGOFF => {
            if let Err(error) = shared.output.send(Frame::Bye {
                id: String::new(),
                reason: "收尾任务要求注销本会话".to_string(),
            }) {
                shared.log.trace("agent_wts_bye_failed", command, 0, error.code(), 0);
                shared.log.diagnostic(&error.to_string());
            }
            // 让写线程把 bye 真正送出去再注销（否则 RST 会把最后一帧吃掉）。
            wts::drain_before_logoff();
            shared.log.line("[收尾] 正在注销本会话，代理进程随会话结束。");
            shared.log.trace("agent_wts_request", command, 0, 2, 0);
            (2, wts::logoff())
        }
        _ => {
            shared.log.line("会话收尾：保持连接，方便随时切回来查看结果。");
            return;
        }
    };
    match outcome {
        Ok(session) => {
            shared.log.trace("agent_wts_accepted", command, session as i32, operation, 0);
            shared.log.line(&format!("会话收尾：Windows 已接受{}会话 {session} 的请求。",
                if operation == 1 { "断开" } else { "注销" }));
        }
        Err(error) => {
            let (stage, session) = match (error.api, error.session) {
                ("ProcessIdToSessionId", _) => ("agent_wts_session_failed", 0),
                (_, session) if operation == 1 => ("agent_wts_disconnect_err", session.unwrap_or_default()),
                (_, session) => ("agent_wts_logoff_failed", session.unwrap_or_default()),
            };
            shared.log.trace(stage, command, session as i32, error.win32.map_or(-1, i64::from), 0);
            shared.log.diagnostic(&format!("会话收尾失败：api={} session={:?} win32={:?}",
                error.api, error.session, error.win32));
        }
    }
}

fn current_session_id(log: &AgentLog) -> i32 {
    // -1 = 未知（协议里 `sessionId` 用它表示"读不到"）。
    match wts::query_process_session_id(wts::current_process_id()) {
        Ok(id) => id as i32,
        Err(code) => {
            log.diagnostic(&format!("代理握手会话查询失败：ProcessIdToSessionId win32={code}"));
            -1
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn window_capture_reports_only_the_request_on_its_own_thread() {
        use crate::wgc_capture::WgcNativeCode::Win32;
        let render = || window_wgc_record("readback_map_texture", Win32(5));
        assert!(!render().contains("request="));
        {
            let _request = WindowWgcRequest::enter("01a26ffa132c");
            assert!(render().contains(" request=01a26ffa132c stage="));
            assert!(!std::thread::spawn(render).join().unwrap().contains("request="));
            {
                let _invalid = WindowWgcRequest::enter("private-text");
                assert!(!render().contains("request="));
            }
            assert!(render().contains(" request=01a26ffa132c stage="));
        }
        assert!(!render().contains("request="));
    }

    #[test]
    fn window_checks_log_system_codes_and_unscoped_cleanup_results() {
        let suffix = crate::gui_replay::run_id();
        let path = std::env::temp_dir().join(format!("yomori-window-check-{suffix}.log"));
        let log = Arc::new(AgentLog::for_test(path.clone()));
        let pid = std::thread::spawn(move || {
            assert!(WINDOW_PROBE_LOG.with(|slot| slot.set(log)).is_ok());
            {
                let _request = WindowWgcRequest::enter("01a26ffa132c");
                report_window_native_check("window_enum_owner", crate::wgc_capture::WgcNativeCode::Win32(1400));
                report_window_native_check("window_query_dwm_bounds", crate::wgc_capture::WgcNativeCode::HResult(0x80070006u32 as i32));
            }
            report_window_check_result("window_remove_event_hook", 0);
            std::process::id()
        }).join().unwrap();
        let contents = std::fs::read_to_string(&path).unwrap();
        std::fs::remove_file(path).unwrap();
        assert!(contents.contains(&format!("pid={pid} request=01a26ffa132c stage=window_enum_owner win32=1400")));
        assert!(contents.contains(&format!("pid={pid} request=01a26ffa132c stage=window_query_dwm_bounds hresult=0x80070006")));
        assert!(contents.contains(&format!("pid={pid} stage=window_remove_event_hook result=0")));
    }

    #[test]
    fn mcp_reply_to_retired_writer_logs_the_request_without_the_reply_body() {
        let id = crate::gui_replay::run_id();
        let path = std::env::temp_dir().join(format!("yomori-mcp-reply-{id}.log"));
        let log = AgentLog::for_test(path.clone());
        let (sender, receiver) = mpsc::channel();
        drop(receiver);
        let reply = desktop::fail_reply(&id, "synthetic-private-reply-content");
        assert!(send_mcp_reply(&sender, reply, &log, "fixture").is_err());
        let contents = std::fs::read_to_string(&path).unwrap();
        std::fs::remove_file(path).unwrap();
        assert!(contents.contains(&format!("[diag-v1] agent_mcp_reply_queue_failed {id} 0 0 0 ")));
        assert!(!contents.contains("synthetic-private-reply-content"));
    }

    #[test]
    fn reconnect_replays_before_new_task_output_and_releases_the_old_writer() {
        let output = Arc::new(SessionOutput::default());
        let running_task = Arc::clone(&output);
        let status = Mutex::new(None);
        let (old_tx, old_rx) = mpsc::channel();
        output.attach(&old_tx, &status).unwrap();
        drop(old_tx);
        running_task.send(Frame::Ping { id: String::new(), t: 1 }).unwrap();
        assert!(matches!(old_rx.recv(), Ok(Frame::Ping { t: 1, .. })));

        let path = std::env::temp_dir().join(format!("yomori-session-test-{}.log", std::process::id()));
        let log = AgentLog::for_test(path);
        output.detach(&log);
        assert_eq!(old_rx.try_recv().unwrap_err(), mpsc::TryRecvError::Disconnected);
        assert_eq!(running_task.send(Frame::Ping { id: String::new(), t: 2 }), Err(OutputError::Offline));

        *status.lock().unwrap() = Some(Frame::Ping { id: String::new(), t: 3 });
        let (new_tx, new_rx) = mpsc::channel();
        output.attach(&new_tx, &status).unwrap();
        running_task.send(Frame::Ping { id: String::new(), t: 4 }).unwrap();
        assert!(matches!(new_rx.try_recv(), Ok(Frame::Ping { t: 3, .. })));
        assert!(matches!(new_rx.try_recv(), Ok(Frame::Ping { t: 4, .. })));
        drop(new_rx);
        assert_eq!(running_task.send(Frame::Ping { id: String::new(), t: 5 }), Err(OutputError::WriterExited));
    }

    #[test]
    fn raw_output_cannot_leak_after_reconnect_or_grow_unbounded() {
        let output = SessionOutput::default();
        let status = Mutex::new(None);
        let (tx, old_rx) = mpsc::channel();
        output.attach(&tx, &status).unwrap();
        let old = output.raw_epoch().unwrap();
        let raw = |seq| Frame::RawLogV1 { id: "fixture".into(), tail: 1, seq,
            kind: "data".into(), file: 1, offset: 0, name: String::new(),
            data: "AQID".into(), complete: false };
        for seq in 1..=64 { assert!(output.send_raw(old, raw(seq))); }
        assert!(!output.send_raw(old, raw(65)));
        let path = std::env::temp_dir().join(format!("yomori-raw-epoch-{}.log", std::process::id()));
        output.detach(&AgentLog::for_test(path));
        drop(tx);
        assert_eq!(old_rx.try_iter().count(), 64);
        let (tx2, new_rx) = mpsc::channel();
        output.attach(&tx2, &status).unwrap();
        let new = output.raw_epoch().unwrap();
        assert_ne!(new, old);
        assert!(!output.send_raw(old, raw(66)));
        assert!(new_rx.try_recv().is_err());
        assert!(output.send_raw(new, raw(1)));
        assert!(matches!(new_rx.try_recv(), Ok(Frame::RawLogV1 { seq: 1, .. })));
    }

    #[test]
    fn output_lock_poisoning_is_distinct_from_connection_loss() {
        let output = SessionOutput::default();
        let result = std::panic::catch_unwind(|| {
            let _locked = output.0.lock().unwrap();
            panic!("simulate a sender failing while holding the lock");
        });
        assert!(result.is_err());
        let error = output.send(Frame::Ping { id: String::new(), t: 0 }).unwrap_err();
        assert_eq!(error, OutputError::StatePoisoned);
        assert_eq!(error.code(), 3);

        let path = std::env::temp_dir().join(format!("yomori-output-recovery-{}.log", std::process::id()));
        output.detach(&AgentLog::for_test(path.clone()));
        assert_eq!(output.send(Frame::Ping { id: String::new(), t: 1 }), Err(OutputError::Offline));
        let (tx, rx) = mpsc::channel();
        output.attach(&tx, &Mutex::new(None)).unwrap();
        output.send(Frame::Ping { id: String::new(), t: 2 }).unwrap();
        assert!(matches!(rx.try_recv(), Ok(Frame::Ping { t: 2, .. })));
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn line_reader_preserves_frames_and_reports_truncated_eof() {
        let mut reader = LineReader::new(&b"first\r\nsecond\nunfinished"[..]);
        assert!(matches!(reader.next(), Ok(LineRead::Line(line)) if line == "first"));
        assert!(matches!(reader.next(), Ok(LineRead::Line(line)) if line == "second"));
        assert!(matches!(reader.next(), Err(error) if error.contains("bytes=10") && !error.contains("unfinished")));
    }

    #[test]
    fn line_reader_command_at_every_byte_boundary() {
        // Yield one timeout at the split, including within UTF-8 and between CR and LF.
        struct Split<'a>(&'a [u8], &'a [u8], bool);
        impl Read for Split<'_> {
            fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
                if !self.0.is_empty() { return self.0.read(buf); }
                if !self.2 {
                    self.2 = true;
                    return Err(std::io::ErrorKind::TimedOut.into());
                }
                self.1.read(buf)
            }
        }
        let json = r#"{"type":"command","id":"0f0000000005","tasks":[{"name":"等待","task_kind":"wait","wait_seconds":1}]}"#;
        for delimiter in ["\n", "\r\n"] {
            let packet = format!("{json}{delimiter}");
            for cut in 0..packet.len() {
                let (prefix, suffix) = packet.as_bytes().split_at(cut);
                let mut eof = LineReader::new(prefix);
                if cut == 0 {
                    assert!(matches!(eof.next(), Ok(LineRead::Closed)));
                } else {
                    assert!(matches!(eof.next(), Err(e) if e.contains("未完成的帧") && !e.contains("等待")));
                }
                let mut resumed = LineReader::new(Split(prefix, suffix, false));
                assert!(matches!(resumed.next(), Ok(LineRead::Idle)));
                let Ok(LineRead::Line(text)) = resumed.next() else { panic!("split {cut}") };
                assert_eq!(text, json);
                assert!(matches!(proto::parse_line(&text), Ok(Frame::Command { id, tasks, .. })
                    if id == "0f0000000005" && tasks.len() == 1));
                assert!(matches!(resumed.next(), Ok(LineRead::Closed)));
            }
        }
    }

    #[test]
    fn line_reader_bounds_unterminated_frames_and_respects_handshake_deadline() {
        let mut reader = LineReader::new(std::io::repeat(b'x'));
        assert!(matches!(reader.next(), Err(error) if error.contains("缓冲上限")));
        let mut reader = LineReader::new(&b"late\n"[..]);
        assert!(matches!(reader.next_before(Some(Instant::now())), Err(error) if error.contains("超时")));
    }

    #[test]
    fn json_parse_failure_does_not_include_protocol_payload() {
        let error = proto::parse_line(r#"{"type":"synthetic_private_message","id":""}"#).unwrap_err();
        assert!(error.contains("column=") && !error.contains("synthetic_private_message"));
    }
}

// Runs on the serial desktop worker, after all older legacy input. Same lock order as Command.
fn queue_evidence(shared: &Shared, call: &CallParams) -> Frame {
    let session = current_session_id(&shared.log);
    let sample = crate::recovery::sample(&call.text, session.max(0) as u32, &shared.log.path());
    let input = shared.window_input.lock().unwrap();
    let idle = !shared.busy.load(Ordering::SeqCst)
        && shared.stop.lock().is_ok_and(|slot| slot.is_none())
        && shared.runner.lock().is_ok_and(|slot| slot.is_none());
    let released = input.recovery_clear() && !shared.legacy_uncertain.load(Ordering::SeqCst);
    let Ok(last) = shared.last_command.lock() else { return desktop::fail_reply(&call.id, "QUEUE_STATE_UNKNOWN"); };
    let phase = if !call.text.is_empty() && last.0 == call.text { last.1.as_str() } else { "" };
    let guarded = call.op == "queue_guard" && !call.key.is_empty() && idle && released
        && matches!(sample, Some((false, _)));
    if guarded {
        *shared.recovery.lock().unwrap() = Some((call.key.clone(), Instant::now() + Duration::from_secs(10)));
    }
    desktop::reply_data(call.id.clone(), serde_json::json!({
        "session":session, "command":call.text, "idle":idle, "released":released,
        "sample":sample, "phase":phase, "guarded":guarded, "epoch":input.epoch()
    }).to_string())
}
