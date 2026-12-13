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
use crate::stats::StatsRecorder;
use crate::task;
use crate::window_capture::WindowFrames;
use crate::window_input::{self, InputState};
use crate::wts;
use std::io::{Read, Write};
use std::net::{SocketAddr, TcpStream};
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
struct Shared {
    log: Arc<AgentLog>,
    last_command: Mutex<(String, String)>,
    stop: Mutex<Option<(String, Arc<StopFlag>)>>,
    runner: Mutex<Option<std::sync::Weak<Runner>>>,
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
}

pub fn run(config: SessionConfig, log: AgentLog) -> ! {
    let log = Arc::new(log);
    let shared = Arc::new(Shared {
        stats: StatsRecorder::new(&config.user),
        shot_dir: log.dir().join("screenshots"),
        log: Arc::clone(&log),
        last_command: Mutex::new((String::new(), String::new())),
        stop: Mutex::new(None),
        runner: Mutex::new(None),
        busy: AtomicBool::new(false),
        last_status: Arc::new(Mutex::new(None)),
        window_input: Mutex::new(InputState::default()),
    });
    // Runs independently of the capture worker and keeps retrying cleanup across reconnects.
    thread::spawn({
        let shared = Arc::clone(&shared);
        move || {
            let mut was_pending = false;
            loop {
                thread::sleep(Duration::from_millis(100));
                let pending = shared.window_input.lock().unwrap().tick().is_err();
                if pending && !was_pending { shared.log.line("窗口输入未确认释放，继续尝试清理。"); }
                was_pending = pending;
            }
        }
    });

    let mut delay_ms = RECONNECT_MIN_MS;
    let mut retry_logged = 0;
    loop {
        match once(&config, &shared) {
            Ok(reason) => {
                shared.log.line(&format!("会话结束：{reason}"));
                // 正常连上过就清零退避，不能让长跑之后每次断线都等 10 秒。
                delay_ms = RECONNECT_MIN_MS;
                retry_logged = 0;
            }
            Err(error) => {
                if retry_logged < 5 {
                    shared.log.line(&format!("连接主控失败：{error}；{} 秒后重试。", delay_ms / 1000));
                    retry_logged += 1;
                }
            }
        }
        thread::sleep(Duration::from_millis(delay_ms));
        delay_ms = (delay_ms * 2).min(RECONNECT_MAX_MS);
    }
}

fn once(config: &SessionConfig, shared: &Arc<Shared>) -> Result<String, String> {
    let key = std::fs::read_to_string(&config.key_path)
        .map_err(|_| "未配置代理连接密码（agent.key 缺失或格式错误）".to_string())?
        .trim()
        .to_string();
    if key.is_empty() {
        return Err("未配置代理连接密码（agent.key 为空）".to_string());
    }

    let addr: SocketAddr = format!("{}:{}", config.host, config.port).parse()
        .map_err(|e| format!("连接地址非法：{e}"))?;
    let stream = TcpStream::connect_timeout(&addr, HANDSHAKE_TIMEOUT)
        .map_err(|e| format!("连接 {addr} 失败：{e}"))?;
    stream.set_read_timeout(Some(HANDSHAKE_TIMEOUT)).ok();
    stream.set_write_timeout(Some(WRITE_TIMEOUT)).ok();

    let writer_socket = stream.try_clone().map_err(|e| e.to_string())?;
    let reader_socket = stream.try_clone().map_err(|e| e.to_string())?;
    let (tx, rx): (Sender<Frame>, Receiver<Frame>) = mpsc::channel();
    let writer = thread::spawn({
        // 写线程的诊断必须落文件：Release 编成窗口子系统后 stderr 是无效句柄，
        // 原来那两处 eprintln! 会静默丢掉 —— 现象是"代理还在跑但一个帧都不发了"，
        // 而日志里没有任何解释。
        let log = Arc::clone(&shared.log);
        move || writer_loop(writer_socket, rx, log)
    });

    let mut reader = LineReader::new(reader_socket);
    let challenge = read_frame_within(&mut reader, HANDSHAKE_TIMEOUT)?
        .ok_or("握手首帧未收到 challenge")?;
    let nonce_raw = match challenge {
        Frame::Challenge { nonce, .. } => secret::base64_decode(&nonce)
            .ok_or("challenge.nonce 不是合法 base64")?,
        other => return Err(format!("握手首帧不是 challenge：{:?}", other)),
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
        .unwrap_or_default();

    // 协议顺序固定：challenge → auth → hello → hello_ok。
    tx.send(Frame::Hello {
        id: String::new(),
        agent_version: config.version.to_string(),
        implementation: "rust".to_string(),
        user: config.user.clone(),
        session_id: current_session_id(),
        integrity: config.integrity.clone(),
        pid: std::process::id() as i32,
        last_command_id,
        last_phase,
        supports_pause: true,
    }).map_err(|_| "写线程已退出".to_string())?;

    let reply = read_frame_within(&mut reader, HANDSHAKE_TIMEOUT)?.ok_or("握手没有回应")?;
    let heartbeat_seconds = match reply {
        Frame::HelloOk { heartbeat_seconds, .. } => heartbeat_seconds,
        Frame::HelloReject { reason, .. } => return Err(format!("主控拒绝代理连接：{reason}")),
        other => return Err(format!("握手回应不是 hello_ok：{other:?}")),
    };

    // 会话期改成 1 秒醒一次：读超时只代表"暂时没数据"，不再等于断线。
    // 注意别把它清成 None —— 实测清掉之后读仍会在 5 秒时报 10060，
    // 于是空闲 5 秒就被当成掉线重连（日志里是"已连接 → 5 秒后失败"的死循环）。
    stream.set_read_timeout(Some(IDLE_TICK)).ok();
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
    if let Some(frame) = shared.last_status.lock().ok().and_then(|slot| slot.clone()) {
        let _ = tx.send(frame);
    }

    let mcp_abort = Arc::new(AtomicBool::new(false));
    let (mcp_tx, mcp_rx) = mpsc::channel::<McpWork>();
    let mcp_closed = Arc::new(AtomicBool::new(false));
    let mcp_worker = thread::spawn({
        let tx_mcp = tx.clone();
        let abort_mcp = Arc::clone(&mcp_abort);
        let closed = Arc::clone(&mcp_closed);
        let owner = Arc::clone(shared);
        move || {
            let mut windows = WindowFrames::default();
            let mut observed_epoch = None;
            // Sample the first three clock checks per scope, not every frame.
            let mut clock_samples = [0u8; 2];
            let mut last_failure = None::<Instant>;
            let mut identity_samples = Vec::<u64>::new();
            loop {
                let work = mcp_rx.recv_timeout(Duration::from_secs(1));
                windows.expire_capture();
                let McpWork { call, process_exe, window_input, queued, timing_start } = match work {
                    Ok(work) => work,
                    Err(mpsc::RecvTimeoutError::Timeout) => continue,
                    Err(mpsc::RecvTimeoutError::Disconnected) => break,
                };
                abort_mcp.store(false, Ordering::Release);
                if closed.load(Ordering::Acquire) { break; }
                let mut clock_sample = None;
                windows.sync_window_epoch(owner.window_input.lock().unwrap().epoch());
                let reply = match call.op.as_str() {
                    "window_v2_capabilities" => desktop::reply_data(call.id,"window_v2".into()),
                    "windows_list" | "window_v2_action" => {
                        let exe=process_exe.as_deref().unwrap_or_default();
                        let result=if call.op=="windows_list" {windows.list_windows(exe)} else {
                            windows.action_v2(exe,&call,queued,&owner.window_input,||closed.load(Ordering::Acquire)||abort_mcp.load(Ordering::Acquire)||owner.busy.load(Ordering::SeqCst))
                        };
                        match result {Ok(data)=>desktop::reply_data(call.id,data),Err(e)=>desktop::fail_reply(&call.id,e)}
                    }
                    "gpu_v2_info" | "gpu_v2_read" | "gpu_v2_png" | "gpu_v2_confirm" => {
                        let (epoch,leased,owns)={let s=owner.window_input.lock().unwrap();(s.epoch(),s.blocks_legacy(),s.owns_lease(&call.button))};
                        windows.sync_window_epoch(epoch);
                        if call.op=="gpu_v2_confirm" {
                            let r=windows.confirm_gpu(&call,epoch,leased,owns);
                            if matches!(&r,Frame::McpReply{ok:true,..}){observed_epoch=Some(epoch)} r
                        }else{
                            windows.gpu_v2(&call,process_exe.as_deref().unwrap_or_default(),epoch,leased,owns,|_| !closed.load(Ordering::Acquire)&&!abort_mcp.load(Ordering::Acquire)&&owner.window_input.lock().unwrap().epoch()==epoch)
                                .unwrap_or_else(|e|desktop::fail_reply(&call.id,e))
                        }
                    }
                    "window_capabilities" => WindowFrames::capability(call.id),
                    "window_input_capabilities" => desktop::reply_data(call.id, window_input::CAPABILITY.to_string()),
                    "window_activate_capabilities" => {
                        let state = owner.window_input.lock().unwrap();
                        if state.blocks_legacy() || owner.busy.load(Ordering::SeqCst) {
                            desktop::fail_reply(&call.id, "WINDOW_BUSY")
                        } else { desktop::reply_data(call.id, "window_activate_v1".into()) }
                    }
                    "window_activate" => {
                        let result = windows.activate(process_exe.as_deref(), queued, &owner.window_input,
                            || closed.load(Ordering::Acquire) || abort_mcp.load(Ordering::Acquire)
                                || owner.busy.load(Ordering::SeqCst));
                        match result {
                            Ok(status) => desktop::reply_data(call.id, status.to_string()),
                            Err(error) => desktop::fail_reply(&call.id, error),
                        }
                    }
                    "gpu_window_info" | "gpu_window_read" | "gpu_info" | "gpu_read" | "gpu_control" | "gpu_png" | "gpu_confirm" => {
                        let started = Instant::now();
                        let mut timing = timing_start.map(|_| crate::wgc_capture::export::CaptureTimes::default());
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
                        if let (Some(enqueued), Some(t), Frame::McpReply { frame_timing_us, .. }) =
                            (timing_start, timing, &mut reply) {
                            *frame_timing_us = Some([Some(started.duration_since(enqueued).as_micros() as u64),
                                Some(started.elapsed().as_micros() as u64), t.wait, t.clock, t.export]);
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
                                    if error == "未等到新的窗口 GPU 帧" { "no-new-frame" }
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
                    "window_input" => {
                        let mut state = owner.window_input.lock().unwrap();
                        let result = match (window_input, queued) {
                            (Some(input), Some((epoch, received))) if !closed.load(Ordering::Acquire)
                                && received.elapsed() < Duration::from_secs(2) =>
                                state.execute(&windows, &input, &call, epoch, observed_epoch, owner.busy.load(Ordering::SeqCst)),
                            _ => Err("窗口输入请求缺少参数、已断开或排队超时".to_string()),
                        };
                        match result {
                            Ok(data) => desktop::reply_data(call.id, data),
                            Err(error) => desktop::fail_reply(&call.id, error),
                        }
                    }
                    _ => {
                        let is_input = matches!(call.op.trim().to_ascii_lowercase().as_str(),
                            "move" | "click" | "double_click" | "drag" | "wheel" | "key" | "key_press" | "type");
                        if is_input && owner.window_input.lock().unwrap().blocks_legacy() {
                            desktop::fail_reply(&call.id, "该会话的窗口输入被租约占用或尚未确认释放")
                        } else {
                            desktop::execute(call, &abort_mcp, &owner.log)
                        }
                    }
                };
                if tx_mcp.send(reply).is_err() {
                    break;
                }
                if let Some((scope, lead)) = clock_sample {
                    owner.log.line(&format!("WGC 源时间已复核：scope={scope}, lead_100ns={lead}"));
                }
            }
        }
    });

    let result = read_loop(
        &mut reader,
        &tx,
        &mcp_tx,
        &mcp_abort,
        shared,
        config,
        Duration::from_secs(seconds),
    );
    mcp_closed.store(true, Ordering::Release);
    mcp_abort.store(true, Ordering::Release);
    if let Err(error) = shared.window_input.lock().unwrap().disconnect() { shared.log.line(&error); }
    crate::gpu_direct_capture::stop_publisher();
    drop(mcp_tx);
    let _ = mcp_worker.join();
    drop(tx);
    let _ = writer.join();
    result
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
}

impl<R: Read> LineReader<R> {
    fn new(inner: R) -> Self {
        Self { inner, buffer: Vec::with_capacity(8192) }
    }

    fn next(&mut self) -> Result<LineRead, String> {
        loop {
            if let Some(position) = self.buffer.iter().position(|byte| *byte == b'\n') {
                let mut line: Vec<u8> = self.buffer.drain(..=position).collect();
                line.pop();
                if line.last() == Some(&b'\r') {
                    line.pop();
                }
                return String::from_utf8(line)
                    .map(LineRead::Line)
                    .map_err(|_| "收到非 UTF-8 的会话帧".to_string());
            }

            let mut chunk = [0u8; 8192];
            match self.inner.read(&mut chunk) {
                Ok(0) => return Ok(LineRead::Closed),
                Ok(count) => self.buffer.extend_from_slice(&chunk[..count]),
                Err(error) => match error.kind() {
                    std::io::ErrorKind::WouldBlock | std::io::ErrorKind::TimedOut => {
                        return Ok(LineRead::Idle)
                    }
                    std::io::ErrorKind::Interrupted => continue,
                    _ => return Err(error.to_string()),
                },
            }
        }
    }
}

/// 握手用：等一条帧，最多等 `within`（握手期不允许空闲）。
fn read_frame_within<R: Read>(reader: &mut LineReader<R>, within: Duration) -> Result<Option<Frame>, String> {
    let deadline = Instant::now() + within;
    loop {
        match reader.next()? {
            LineRead::Closed => return Ok(None),
            LineRead::Line(text) => return proto::parse_line(&text).map(Some),
            LineRead::Idle => {
                if Instant::now() >= deadline {
                    return Err("握手等待回应超时".to_string());
                }
            }
        }
    }
}

fn epoch_seconds() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|span| span.as_secs() as i64)
        .unwrap_or(0)
}

fn writer_loop(mut socket: TcpStream, rx: Receiver<Frame>, log: Arc<AgentLog>) {
    while let Ok(frame) = rx.recv() {
        let line = match frame.to_line() {
            Ok(line) => line,
            Err(error) => { log.line(&format!("帧序列化失败：{error}")); continue; }
        };
        if let Err(error) = socket.write_all(format!("{line}\n").as_bytes()) {
            log.line(&format!("写会话帧失败，写线程退出：{error}"));
            return;
        }
        let _ = socket.flush();
    }
}

struct McpWork {
    call: CallParams,
    process_exe: Option<String>,
    window_input: Option<WindowInput>,
    queued: Option<(u64, Instant)>,
    timing_start: Option<Instant>,
}

fn read_loop<R: std::io::Read>(
    reader: &mut LineReader<R>,
    tx: &Sender<Frame>,
    mcp_tx: &Sender<McpWork>,
    mcp_abort: &Arc<AtomicBool>,
    shared: &Arc<Shared>,
    config: &SessionConfig,
    heartbeat: Duration,
) -> Result<String, String> {
    let mut last_beat = Instant::now();
    loop {
        // 读 socket 只做这一件事：解析 → 投递。任务在别的线程跑。
        let frame = match reader.next()? {
            LineRead::Closed => return Ok("主控断开连接".to_string()),
            LineRead::Idle => {
                // 空闲拍：只要会话还在，就按周期发 ping 让主控的「20 秒内有消息」判定保持新鲜。
                // 代理静默的话，主控会把在线通道判成掉线，用户点开跑直接被拒。
                if last_beat.elapsed() >= heartbeat {
                    last_beat = Instant::now();
                    let _ = tx.send(Frame::Ping { id: String::new(), t: epoch_seconds() });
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
                let _ = tx.send(Frame::Pong { id: String::new(), t });
            }
            Frame::Command { id, tasks, shutdown_after_done, shutdown_delay_seconds,
                enable_timeout_screenshot, enable_log_error_screenshot, enable_model_log_error_screenshot,
                pre_wait_done_for_order, include_stats_runs, .. } => {
                let mut input = shared.window_input.lock().unwrap();
                if input.blocks_legacy() {
                    if let Err(error) = input.stop() {
                        shared.log.line(&error);
                        let _ = tx.send(Frame::Ack { id, ok: false });
                        continue;
                    }
                }
                start_command(shared, tx, config, id, tasks,
                    shutdown_after_done, shutdown_delay_seconds,
                    enable_timeout_screenshot, enable_log_error_screenshot, enable_model_log_error_screenshot,
                    pre_wait_done_for_order, include_stats_runs);
            }
            Frame::Stop { id, emergency } => {
                let flag = command_control(shared, &id);
                shared.log.trace("agent_stop", &id, 0, if flag.is_none() { 2 } else { i64::from(emergency) }, 0);
                match flag {
                    Some(flag) => {
                        shared.log.line(&format!("收到停止请求（紧急={emergency}）。"));
                        flag.request(emergency);
                    }
                    None => shared.log.line("收到停止请求，但当前没有在执行的任务。"),
                }
            }
            Frame::SetPaused { id, paused } => {
                if let Some(flag) = command_control(shared, &id) {
                    flag.set_paused(paused);
                }
            }
            Frame::CaptureLogError { id, task_name, capture_id, tail_token } => {
                let runner = shared.runner.lock().ok().and_then(|slot| slot.as_ref()?.upgrade());
                if let Some(runner) = runner {
                    runner.request_log_error_shot(&id, tail_token, task_name, capture_id);
                }
            }
            Frame::Pong { .. } => {}
            Frame::McpCall {
                id, op, x, y, end_x, end_y, width, height, max_width,
                delta, scancode, extended, hold_ms, button, key, text,
                process_exe, window_input, frame_timing,
            } => {
                let normalized = op.trim().to_ascii_lowercase();
                let requires_window = matches!(normalized.as_str(), "windows_list" | "window_v2_action" | "gpu_v2_info" | "gpu_v2_read" | "gpu_v2_png" | "window_activate" | "gpu_window_info" | "gpu_window_read");
                if process_exe.is_some() && !requires_window && !matches!(normalized.as_str(), "observe_window" | "gpu_info" | "gpu_read" | "gpu_control" | "gpu_png")
                    || process_exe.is_none() && requires_window
                    || window_input.is_some() && normalized != "window_input" {
                    let _ = tx.send(desktop::fail_reply(&id, "窗口参数与操作不匹配"));
                } else if matches!(normalized.as_str(), "abort" | "release_all" | "window_input_stop") {
                    if normalized != "window_input_stop" { mcp_abort.store(true, Ordering::Release); }
                    let released = shared.window_input.lock().unwrap().stop();
                    if normalized != "window_input_stop" { desktop::release_all(); }
                    let _ = tx.send(match released {
                        Ok(()) => desktop::reply_data(id, String::new()),
                        Err(error) => desktop::fail_reply(&id, error),
                    });
                } else {
                    let queued = matches!(normalized.as_str(), "window_input" | "window_activate" | "window_v2_action")
                        .then(|| (shared.window_input.lock().unwrap().epoch(), Instant::now()));
                    let _ = mcp_tx.send(McpWork { call: CallParams {
                        id, op, x, y, end_x, end_y, width, height, max_width,
                        delta, scancode, extended, hold_ms, button, key, text,
                    }, process_exe, window_input, queued, timing_start: frame_timing.then(Instant::now) });
                }
            }
            Frame::Bye { reason, .. } => return Ok(format!("主控结束会话：{reason}")),
            other => shared.log.line(&format!("忽略未预期的协议消息：{other:?}")),
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn command_control(shared: &Shared, id: &str) -> Option<Arc<StopFlag>> {
    let slot = shared.stop.lock().ok()?;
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
) {
    let began = std::time::Instant::now();
    shared.log.trace("agent_receive", &id, 0, tasks.len() as i64, 0);
    if shared.busy.swap(true, Ordering::SeqCst) {
        shared.log.trace("agent_reject", &id, 0, 1, began.elapsed().as_millis() as u64);
        // 同一时刻只跑一轮：主控有开跑闸门，正常不会撞上。
        // 真撞上时宁可明确拒绝，也不能让两轮任务抢同一批进程。
        shared.log.line(&format!("收到指令 {id}，但已有一轮任务在执行，拒绝。"));
        let _ = tx.send(Frame::Ack { id, ok: false });
        return;
    }

    let specs = match task::parse_tasks(&tasks) {
        Ok(specs) => specs,
        Err(error) => {
            shared.log.trace("agent_reject", &id, 0, 2, began.elapsed().as_millis() as u64);
            shared.log.line(&format!("收到指令 {id}，任务表解析失败：{error}"));
            shared.busy.store(false, Ordering::SeqCst);
            let _ = tx.send(Frame::Ack { id, ok: false });
            return;
        }
    };

    let stop = StopFlag::new();
    if let Ok(mut slot) = shared.stop.lock() {
        *slot = Some((id.clone(), Arc::clone(&stop)));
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
            include_stats_runs,
        },
        tx.clone(),
        Arc::clone(&shared.log),
        Arc::clone(&stop),
        Arc::clone(&shared.stats),
        shared.shot_dir.clone(),
        Arc::clone(&shared.last_status),
    );
    if let Ok(mut slot) = shared.runner.lock() { *slot = Some(Arc::downgrade(&runner)); }

    shared.log.line(&format!("收到指令 {id}，共 {} 个任务。", specs.len()));
    let queued = tx.send(Frame::Ack { id: id.clone(), ok: true }).is_ok();
    shared.log.trace("agent_ack_queue", &id, 0, i64::from(queued), began.elapsed().as_millis() as u64);

    let shared_for_task = Arc::clone(shared);
    let notify = tx.clone();

    // 任务线程：与读线程彻底分开，任务卡住也不会挡住 stop。
    std::thread::spawn(move || {
        let summary = runner.run(specs);

        let phase = match (summary.stopped, summary.had_error) {
            (true, _) => "stopped",
            (false, true) => "done",
            _ => "done",
        };
        if let Ok(mut pair) = shared_for_task.last_command.lock() {
            *pair = (id.clone(), phase.to_string());
        }

        let outcome = if summary.stopped { 2 } else if summary.had_error { 1 } else { 0 };
        shared_for_task.log.trace("agent_finished", &id, 0, outcome, began.elapsed().as_millis() as u64);
        finish_session(&shared_for_task, &notify, &summary);
        if let Ok(mut slot) = shared_for_task.stop.lock() {
            *slot = None;
        }
        if let Ok(mut slot) = shared_for_task.runner.lock() { *slot = None; }
        shared_for_task.busy.store(false, Ordering::SeqCst);
    });
}

/// 队列收束后才做会话处置：收尾任务只是登记动作，注销/断开在这里落地。
///
/// 顺序不能换：先把终态与 `bye` 排进写队列，再动会话 ——
/// 注销会立刻结束本进程，晚一步主控看到的就是"代理凭空消失"。
fn finish_session(shared: &Arc<Shared>, tx: &Sender<Frame>, summary: &crate::runner::RunSummary) {
    match summary.session_finish {
        task::finish_mode::DISCONNECT => {
            match wts::disconnect() {
                Ok(message) => shared.log.line(&format!("会话收尾：{message}。")),
                Err(message) => shared.log.line(&format!("会话收尾：{message}。")),
            }
        }
        task::finish_mode::LOGOFF => {
            let _ = tx.send(Frame::Bye {
                id: String::new(),
                reason: "收尾任务要求注销本会话".to_string(),
            });
            // 让写线程把 bye 真正送出去再注销（否则 RST 会把最后一帧吃掉）。
            wts::drain_before_logoff();
            shared.log.line("[收尾] 正在注销本会话，代理进程随会话结束。");
            match wts::logoff() {
                Ok(message) => shared.log.line(&format!("会话收尾：{message}。")),
                Err(message) => shared.log.line(&format!("会话收尾：{message}。")),
            }
        }
        _ => shared.log.line("会话收尾：保持连接，方便随时切回来查看结果。"),
    }
}

fn current_session_id() -> i32 {
    // -1 = 未知（协议里 `sessionId` 用它表示"读不到"）。
    wts::current_session_id().map(|id| id as i32).unwrap_or(-1)
}
