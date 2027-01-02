// Yomori 会话代理（Rust 3.0.3）。
// 启动参数：--agent [--connect:host:port]。缺参数写 startup_error.log 后退出，
// 绝不退化成"无连接运行"（P0.5b 已对 .NET 代理定过同一条纪律）。

// Release 必须编成窗口子系统，否则目标账户的桌面上会一直挂着一个黑色终端。
//
// cargo 默认产出控制台子系统（console），由计划任务或启动项拉起时 Windows 会
// **给它在交互桌面上开一个控制台窗口**，标题就是 exe 全路径：
//     C:\ProgramData\Yomori\agent\Yomori.Agent.exe
// 代理本身不往 stdout 写任何东西，于是那是一个全黑的空窗口，从登录一直挂到注销，
// 目标用户看得见、关掉就等于杀掉代理。.NET 那份是 WinExe，所以从没有过这个现象 ——
// 换 Rust 后现场第一次装上就露出来了（2026-12-01 截图）。
//
// 只对 Release 生效：debug 构建保留控制台，本地调试时日志还能直接看，
// 冒烟也是用 debug 产物（CreateNoWindow 本来就不开窗）。运行期诊断一律走
// AgentLog 文件（%ProgramData%\Yomori\logs\），**不依赖 stderr** —— 窗口子系统下
// stderr 是无效句柄，写进去等于丢掉。
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

use yomori_agent::integrity;
use yomori_agent::log::{write_crash, write_startup_error, AgentLog};
use yomori_agent::session::{run, SessionConfig};
use yomori_agent::secret;
use yomori_agent::single_instance;
use std::env;

fn main() {
    std::panic::set_hook(Box::new(|info| {
        let current = std::thread::current();
        let location = info.location().map(|value| format!("{}:{}:{}", value.file(), value.line(), value.column()));
        let stack = std::backtrace::Backtrace::force_capture().to_string();
        let stack: String = stack.chars().take(8192).collect();
        write_crash(&format!("panic: thread={:?} location={}\n{stack}",
            current.id(), location.as_deref().unwrap_or("unknown")));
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
            let invalid = args.iter().any(|arg| arg.trim().to_ascii_lowercase().starts_with("--connect:"));
            write_startup_error(if invalid { "--connect 参数格式无效，代理未启动。" }
                else { "缺少 --connect:host:port 参数，代理未启动。" });
            std::process::exit(2);
        }
    };

    let user = env::var("USERNAME").unwrap_or_else(|_| "default".to_string());
    let slug = secret::slug(&user);
    let log = AgentLog::new(&user);
    let startup_id: String = secret::random_bytes(6).iter().map(|byte| format!("{byte:02x}")).collect();

    // 同会话按账户+端口单实例互斥：防止指向同一端口的重复代理并发写日志、抢连主控，
    // 同时避免旧端口残留实例误拦连接正确端口的新代理。
    let _instance_guard = match single_instance::try_acquire_for_endpoint(&slug, port) {
        Ok(Some(guard)) => Some(guard),
        Ok(None) => {
            log.line(&format!(
                "检测到同会话已有代理实例在运行（{}），本次重复启动自动退出。",
                single_instance::mutex_name_for_endpoint(&slug, port)
            ));
            return;
        }
        Err(code) => {
            log.trace("agent_start_instance_lock", &startup_id, 0, i64::from(code), 0);
            log.line(&format!("创建单实例互斥锁失败（Win32 错误 {code}），继续启动。"));
            None
        }
    };

    // 完整性级别：默认真探测，环境变量只作冒烟注入用（见 integrity.rs 的说明）。
    let elevated = integrity::probe_with_log(&log, &startup_id, 0);
    let integrity = env::var("YOMORI_AGENT_INTEGRITY")
        .ok()
        .filter(|value| value == "high" || value == "medium")
        .unwrap_or_else(|| if elevated == Some(true) { "high".into() } else { "medium".into() });

    // 第一行就把「程序在哪、什么权限」写清楚：出问题时这两项决定了要去看哪一份副本、
    // 以及"代理明明起来了为什么点不动目标程序"是不是权限造成的。
    let base_dir = env::current_exe()
        .inspect_err(|error| log.trace("agent_start_exe_query", &startup_id, 0, i64::from(error.raw_os_error().unwrap_or(-1)), 0))
        .ok()
        .and_then(|path| path.parent().map(|parent| parent.to_string_lossy().to_string()))
        .unwrap_or_else(|| "(未知)".to_string());
    let version = env!("CARGO_PKG_VERSION");
    log.line(&format!(
        "代理启动：rust {version}，账户 {user}，完整性 {integrity}（{}），程序目录 {base_dir}，主控 {host}:{port}，诊断编号 {startup_id}。",
        integrity::describe_elevation(elevated)));

    // An isolated installation must never fall back to the product account key.
    let key_path = if args.iter().any(|a| a == "--workspace-agent") {
        if host != "127.0.0.1" || port < 1024 {
            write_startup_error("独立工作区代理仅允许回连本机工作区端口。");
            std::process::exit(2);
        }
        match env::current_exe().ok().and_then(|path| path.parent().map(|p| p.join("agent.key"))) {
            Some(path) => path,
            None => std::process::exit(3),
        }
    } else {
        secret::key_path(&user)
    };
    // 缺失与空文件分开报：前者是"没部署/没配密码"，后者是"写了一半"，
    // 排查方向不同。两者都必须**拒绝连接** —— 绝不允许退化成无密码直连。
    let key_error = match std::fs::read_to_string(&key_path) {
        Ok(text) if text.trim().is_empty() => {
            log.trace("agent_start_key_empty", &startup_id, 0, 0, 0);
            Some("未配置代理连接密码（agent.key 为空）".to_string())
        }
        Ok(_) => None,
        Err(error) => {
            log.trace("agent_start_key_read", &startup_id, 0, i64::from(error.raw_os_error().unwrap_or(-1)), 0);
            Some(format!("无法读取代理连接密钥（agent.key）：kind={:?} os={:?}", error.kind(), error.raw_os_error()))
        }
    };
    if let Some(message) = key_error {
        write_startup_error(&message);
        std::process::exit(3);
    }

    run(SessionConfig {
        host,
        port,
        key_path,
        slug,
        user,
        version,
        integrity,
    }, log);
}
