// Yomori 会话代理（Rust 3.0.0）。
// 启动参数：--agent [--connect:host:port]。缺参数写 startup_error.log 后退出，
// 绝不退化成"无连接运行"（P0.5b 已对 .NET 代理定过同一条纪律）。

use yomori_agent::integrity;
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

    // 完整性级别：默认真探测，环境变量只作冒烟注入用（见 integrity.rs 的说明）。
    let integrity = env::var("YOMORI_AGENT_INTEGRITY")
        .ok()
        .filter(|value| value == "high" || value == "medium")
        .unwrap_or_else(|| integrity::label().to_string());

    // 第一行就把「程序在哪、什么权限」写清楚：出问题时这两项决定了要去看哪一份副本、
    // 以及"代理明明起来了为什么点不动目标程序"是不是权限造成的。
    let base_dir = env::current_exe()
        .ok()
        .and_then(|path| path.parent().map(|parent| parent.to_string_lossy().to_string()))
        .unwrap_or_else(|| "(未知)".to_string());
    log.line(&format!(
        "代理启动：rust 3.0.0，账户 {user}，完整性 {integrity}（{}），程序目录 {base_dir}，主控 {host}:{port}。",
        integrity::describe()));

    let key_path = secret::key_path(&user);
    // 缺失与空文件分开报：前者是"没部署/没配密码"，后者是"写了一半"，
    // 排查方向不同。两者都必须**拒绝连接** —— 绝不允许退化成无密码直连。
    if !key_path.exists() {
        let message = format!("未配置代理连接密码（agent.key 缺失）：{}", key_path.display());
        log.line(&message);
        write_startup_error(&message);
        std::process::exit(3);
    }
    if std::fs::read_to_string(&key_path).map(|text| text.trim().is_empty()).unwrap_or(true) {
        let message = format!("未配置代理连接密码（agent.key 为空或不可读）：{}", key_path.display());
        log.line(&message);
        write_startup_error(&message);
        std::process::exit(3);
    }

    run(SessionConfig {
        host,
        port,
        key_path,
        slug,
        user,
        version: "3.0.0",
        integrity,
    }, log);
}
