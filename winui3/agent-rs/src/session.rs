// TCP 会话：连接 → challenge/auth → hello → hello_ok → 收发循环 → 断开重连。
//
// 两条纪律（计划书 4.3）：
//   1. 写端只有一个线程碰（writer 线程独占 cloned socket，消息经 channel 排队）；
//   2. 读 socket 的线程只解析与投递，绝不执行任务。

use crate::log::AgentLog;
use crate::proto::{self, Frame};
use crate::secret;
use std::io::{BufReader, Write};
use std::net::{SocketAddr, TcpStream};
use std::sync::mpsc::{self, Receiver, Sender};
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

pub fn run(config: SessionConfig, log: &AgentLog) -> ! {
    let mut delay_ms = RECONNECT_MIN_MS;
    let mut retry_logged = 0;
    loop {
        match once(&config, log) {
            Ok(reason) => {
                log.line(&format!("会话结束：{reason}"));
                // 正常连上过就清零退避，不能让长跑之后每次断线都等 10 秒。
                delay_ms = RECONNECT_MIN_MS;
                retry_logged = 0;
            }
            Err(error) => {
                if retry_logged < 5 {
                    log.line(&format!("连接主控失败：{error}；{} 秒后重试。", delay_ms / 1000));
                    retry_logged += 1;
                }
            }
        }
        thread::sleep(Duration::from_millis(delay_ms));
        delay_ms = (delay_ms * 2).min(RECONNECT_MAX_MS);
    }
}

fn once(config: &SessionConfig, log: &AgentLog) -> Result<String, String> {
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

    // 协议顺序固定：challenge → auth → hello → hello_ok。
    tx.send(Frame::Hello {
        id: String::new(),
        agent_version: config.version.to_string(),
        implementation: "rust".to_string(),
        user: config.user.clone(),
        session_id: current_session_id(),
        integrity: config.integrity.clone(),
        pid: std::process::id() as i32,
        last_command_id: String::new(),
        last_phase: String::new(),
    }).map_err(|_| "写线程已退出".to_string())?;

    let reply = proto::read_frame(&mut reader)?.ok_or("握手没有回应")?;
    match reply {
        Frame::HelloOk { .. } => {}
        Frame::HelloReject { reason, .. } => return Err(format!("主控拒绝代理连接：{reason}")),
        other => return Err(format!("握手回应不是 hello_ok：{other:?}")),
    }

    stream.set_read_timeout(None).ok();
    stream.set_write_timeout(None).ok();
    log.line(&format!(
        "已连接主控 {}:{}（rust {}，{}）。", config.host, config.port, config.version, config.integrity));

    let result = read_loop(&mut reader, &tx, log, config);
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
    log: &AgentLog,
    config: &SessionConfig,
) -> Result<String, String> {
    loop {
        let frame = proto::read_frame(reader)?;
        match frame {
            None => return Ok("主控断开连接".to_string()),
            Some(Frame::Ping { t, .. }) => {
                let _ = tx.send(Frame::Pong { id: String::new(), t });
            }
            Some(Frame::Command { id, tasks, .. }) => {
                // P1 骨架：只验证收发与状态推送，不假装执行任务（执行器在 P4）。
                log.line(&format!("收到指令 {id}，共 {} 个任务（P1 骨架暂不执行）。", tasks.len()));
                let _ = tx.send(Frame::Status {
                    id: id.clone(),
                    agent_user: config.user.clone(),
                    agent_version: config.version.to_string(),
                    phase: "error".to_string(),
                    status_text: "Rust 代理任务执行器尚未实现（P4）".to_string(),
                    current_task: String::new(),
                    progress: 0,
                    total: tasks.len() as i32,
                    elapsed_seconds: 0,
                    updated_at: String::new(),
                    machine: std::env::var("COMPUTERNAME").unwrap_or_default(),
                    events: Vec::new(),
                    live_log_protocol: 1,
                    live_log_error: String::new(),
                    candidate_processes: Vec::new(),
                });
            }
            Some(Frame::Stop { id, emergency, .. }) => {
                log.line(&format!("收到停止请求 {id}，紧急={emergency}。"));
            }
            Some(Frame::Bye { reason, .. }) => return Ok(format!("主控结束会话：{reason}")),
            Some(other) => log.line(&format!("忽略未预期的协议消息：{:?}", other)),
        }
    }
}

fn current_session_id() -> i32 {
    // P1 不做跨会话进程枚举；P6 接 Win32 ProcessIdToSessionId。
    -1
}
