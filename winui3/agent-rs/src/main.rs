// Yomori 会话代理（Rust 3.0.0）。
// 启动参数：--agent [--connect:host:port]。缺参数写 startup_error.log 后退出，
// 绝不退化成"无连接运行"（P0.5b 已对 .NET 代理定过同一条纪律）。

use yomori_agent::log::{write_crash, write_startup_error, AgentLog};
use yomori_agent::session::{run, SessionConfig};
use yomori_agent::secret;
use std::env;

fn main() {
    std::panic::set_hook(Box::new(|info| {
        write_crash(&format!("panic: {info}"));
    }));

    let args: Vec<String> = env::args().collect();
    if !args.iter().any(|a| a == "--agent" || a == "--rdp-agent") {
        write_startup_error("缺少 --agent 参数，代理未启动。");
        std::process::exit(2);
    }

    let endpoint = args.iter().find_map(|arg| {
        let text = arg.trim();
        if !text.to_ascii_lowercase().starts_with("--connect:") { return None; }
        let value = &text["--connect:".len()..];
        let (host, port) = value.rsplit_once(':')?;
        let port: u16 = port.parse().ok()?;
        Some((host.to_string(), port))
    });

    let (host, port) = match endpoint {
        Some(value) => value,
        None => {
            write_startup_error("缺少 --connect:host:port 参数，代理未启动。");
            std::process::exit(2);
        }
    };

    let user = env::var("USERNAME").unwrap_or_else(|_| "default".to_string());
    let slug = secret::slug(&user);
    let log = AgentLog::new(&user);
    log.line(&format!("代理启动：rust 3.0.0，账户 {user}，主控 {host}:{port}。"));

    let key_path = secret::key_path(&user);
    if !key_path.exists() {
        let message = format!("未配置代理连接密码（agent.key 缺失）：{}", key_path.display());
        log.line(&message);
        write_startup_error(&message);
        std::process::exit(3);
    }

    let integrity = env::var("YOMORI_AGENT_INTEGRITY").unwrap_or_else(|_| "unknown".to_string());
    run(SessionConfig {
        host,
        port,
        key_path,
        slug,
        user,
        version: "3.0.0",
        integrity,
    }, &log);
}
