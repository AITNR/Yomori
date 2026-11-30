// TCP 会话：连接 → challenge/auth → hello → hello_ok → 收发循环 → 断开重连。
//
// 三条纪律（计划书 4.3）：
//   1. 写端只有一个线程碰（writer 线程独占 cloned socket，消息经 channel 排队）；
//   2. **读 socket 的线程只解析与投递，绝不执行任务** —— 任务一卡（等启动确认、
//      清进程树），stop 就进不来，这正是旧实现里"点停止后代理卡住不动"的病根；
//   3. 断线不中断任务：连接只是汇报通道，不是执行前提。

use crate::log::AgentLog;
use crate::proto::{self, Frame};
use crate::runner::{Runner, RunnerConfig, StopFlag};
use crate::secret;
use crate::task;
use std::io::{BufReader, Write};
use std::net::{SocketAddr, TcpStream};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, Receiver, Sender};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::Duration;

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
const RECONNECT_MIN_MS: u64 = 3000;
const RECONNECT_MAX_MS: u64 = 10000;

/// 跨重连保留的运行态：最近一次指令的归属与终态（协议 3.12.1），
/// 以及当前是否有一轮任务在跑、停止信号在哪。
struct Shared {
    log: Arc<AgentLog>,
    last_command: Mutex<(String, String)>,
    stop: Mutex<Option<Arc<StopFlag>>>,
    busy: AtomicBool,
}

pub fn run(config: SessionConfig, log: AgentLog) -> ! {
    let shared = Arc::new(Shared {
        log: Arc::new(log),
        last_command: Mutex::new((String::new(), String::new())),
        stop: Mutex::new(None),
        busy: AtomicBool::new(false),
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
    stream.set_write_timeout(Some(HANDSHAKE_TIMEOUT)).ok();

    let writer_socket = stream.try_clone().map_err(|e| e.to_string())?;
    let reader_socket = stream.try_clone().map_err(|e| e.to_string())?;
    let (tx, rx): (Sender<Frame>, Receiver<Frame>) = mpsc::channel();
    let writer = thread::spawn(move || writer_loop(writer_socket, rx));

    let mut reader = BufReader::new(reader_socket);
    let challenge = proto::read_frame(&mut reader)?.ok_or("握手首帧未收到 challenge")?;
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
    }).map_err(|_| "写线程已退出".to_string())?;

    let reply = proto::read_frame(&mut reader)?.ok_or("握手没有回应")?;
    match reply {
        Frame::HelloOk { .. } => {}
        Frame::HelloReject { reason, .. } => return Err(format!("主控拒绝代理连接：{reason}")),
        other => return Err(format!("握手回应不是 hello_ok：{other:?}")),
    }

    stream.set_read_timeout(None).ok();
    stream.set_write_timeout(None).ok();
    shared.log.line(&format!(
        "已连接主控 {}:{}（rust {}，{}）。", config.host, config.port, config.version, config.integrity));

    let result = read_loop(&mut reader, &tx, shared, config);
    drop(tx);
    let _ = writer.join();
    result
}

fn writer_loop(mut socket: TcpStream, rx: Receiver<Frame>) {
    while let Ok(frame) = rx.recv() {
        let line = match frame.to_line() {
            Ok(line) => line,
            Err(error) => { eprintln!("帧序列化失败：{error}"); continue; }
        };
        if let Err(error) = socket.write_all(format!("{line}\n").as_bytes()) {
            eprintln!("写会话帧失败：{error}");
            return;
        }
        let _ = socket.flush();
    }
}

fn read_loop<R: std::io::Read>(
    reader: &mut BufReader<R>,
    tx: &Sender<Frame>,
    shared: &Arc<Shared>,
    config: &SessionConfig,
) -> Result<String, String> {
    loop {
        // 读 socket 只做这一件事：解析 → 投递。任务在别的线程跑。
        let frame = proto::read_frame(reader)?;
        match frame {
            None => return Ok("主控断开连接".to_string()),
            Some(Frame::Ping { t, .. }) => {
                let _ = tx.send(Frame::Pong { id: String::new(), t });
            }
            Some(Frame::Command { id, tasks, shutdown_after_done, shutdown_delay_seconds,
                enable_timeout_screenshot, pre_wait_done_for_order, .. }) => {
                start_command(shared, tx, config, id, tasks,
                    shutdown_after_done, shutdown_delay_seconds,
                    enable_timeout_screenshot, pre_wait_done_for_order);
            }
            Some(Frame::Stop { emergency, .. }) => {
                let flag = shared.stop.lock().ok().and_then(|slot| slot.clone());
                match flag {
                    Some(flag) => {
                        shared.log.line(&format!("收到停止请求（紧急={emergency}）。"));
                        flag.request(emergency);
                    }
                    None => shared.log.line("收到停止请求，但当前没有在执行的任务。"),
                }
            }
            Some(Frame::Bye { reason, .. }) => return Ok(format!("主控结束会话：{reason}")),
            Some(other) => shared.log.line(&format!("忽略未预期的协议消息：{:?}", other)),
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn start_command(
    shared: &Arc<Shared>,
    tx: &Sender<Frame>,
    config: &SessionConfig,
    id: String,
    tasks: Vec<serde_json::Value>,
    shutdown_after_done: bool,
    shutdown_delay_seconds: i32,
    enable_timeout_screenshot: bool,
    pre_wait_done_for_order: i32,
) {
    if shared.busy.swap(true, Ordering::SeqCst) {
        // 同一时刻只跑一轮：主控有开跑闸门，正常不会撞上。
        // 真撞上时宁可明确拒绝，也不能让两轮任务抢同一批进程。
        shared.log.line(&format!("收到指令 {id}，但已有一轮任务在执行，拒绝。"));
        let _ = tx.send(Frame::Ack { id, ok: false });
        return;
    }

    let specs = match task::parse_tasks(&tasks) {
        Ok(specs) => specs,
        Err(error) => {
            shared.log.line(&format!("收到指令 {id}，任务表解析失败：{error}"));
            shared.busy.store(false, Ordering::SeqCst);
            let _ = tx.send(Frame::Ack { id, ok: false });
            return;
        }
    };

    let stop = StopFlag::new();
    if let Ok(mut slot) = shared.stop.lock() {
        *slot = Some(Arc::clone(&stop));
    }

    let runner = Runner::new(
        RunnerConfig {
            command_id: id.clone(),
            agent_user: config.user.clone(),
            agent_version: config.version.to_string(),
            shutdown_after_done,
            shutdown_delay_seconds,
            enable_timeout_screenshot,
            pre_wait_done_for_order,
        },
        tx.clone(),
        Arc::clone(&shared.log),
        Arc::clone(&stop),
    );

    shared.log.line(&format!("收到指令 {id}，共 {} 个任务。", specs.len()));
    let _ = tx.send(Frame::Ack { id: id.clone(), ok: true });

    let shared_for_task = Arc::clone(shared);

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

        finish_session(&shared_for_task, &summary);
        shared_for_task.busy.store(false, Ordering::SeqCst);
        if let Ok(mut slot) = shared_for_task.stop.lock() {
            *slot = None;
        }
    });
}

/// 队列收束后才做会话处置：收尾任务只是登记动作，注销/断开在这里落地。
fn finish_session(shared: &Arc<Shared>, summary: &crate::runner::RunSummary) {
    match summary.session_finish {
        task::finish_mode::DISCONNECT => {
            shared.log.line("[收尾] 断开会话：Rust 代理尚未实现（P5）。");
        }
        task::finish_mode::LOGOFF => {
            shared.log.line("[收尾] 注销会话：Rust 代理尚未实现（P5）。");
        }
        _ => shared.log.line("会话收尾：保持连接，方便随时切回来查看结果。"),
    }
}

fn current_session_id() -> i32 {
    // P6 接 Win32 ProcessIdToSessionId；此处 -1 表示未知。
    -1
}
