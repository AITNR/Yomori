// 代理自己的运行日志：断线时唯一线索，不是展示数据源（协议 3.11）。
// 路径固定 %ProgramData%\Yomori\logs\agent-<user>-<date>.log。
//
// 时间一律走 crate::time（本地时区）：排查时要和系统时间、脚本日志对得上，
// 差一个时区等于每次都要自己换算。

use crate::time;
use std::env;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};

pub struct AgentLog {
    dir: PathBuf,
    path: PathBuf,
}

impl AgentLog {
    pub fn new(user: &str) -> Self {
        let root = env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
        let dir = PathBuf::from(root).join("Yomori").join("logs");
        let _ = fs::create_dir_all(&dir);
        Self {
            path: dir.join(format!("agent-{}-{}.log", user, time::today())),
            dir,
        }
    }

    #[cfg(test)]
    pub(crate) fn for_test(path: PathBuf) -> Self {
        Self {
            dir: std::env::temp_dir(),
            path,
        }
    }

    /// 日志根目录。截图等"跟着日志走"的副产品放它下面，排查时一处就能找齐。
    pub fn dir(&self) -> PathBuf { self.dir.clone() }

    pub fn line(&self, text: &str) {
        self.write(&format!("[{}] {}\n", time::now_hhmmss(), text));
    }

    pub(crate) fn diagnostic(&self, text: &str) {
        self.write(&format!("[{}] {}\n", time::now_iso8601(), text));
    }

    /// Diagnostic line with a fixed schema. Never feed it user names, task names, paths or arguments.
    pub(crate) fn trace(&self, stage: &str, command: &str, task: i32, value: i64, elapsed_ms: u64) {
        if command.len() != 12 || !command.bytes().all(|c| c.is_ascii_hexdigit()) { return; }
        self.write(&format!("[{}] [diag-v1] {stage} {command} {task} {value} {elapsed_ms} {}\n",
            time::now_iso8601(), std::process::id()));
    }

    pub fn path(&self) -> &PathBuf { &self.path }

    fn write(&self, line: &str) {
        if let Ok(mut file) = OpenOptions::new().create(true).append(true).open(&self.path) {
            let _ = file.write_all(line.as_bytes());
        }
    }
}

pub fn write_startup_error(text: &str) {
    write_beside_exe("startup_error.log", text);
}

pub fn write_crash(text: &str) {
    write_beside_exe("crash.log", text);
}

/// 写在与 exe 同目录：这两份日志存在的唯一目的是"程序还没跑起来就出事"时的线索，
/// 那时 %ProgramData% 未必可写，但安装目录一定可写。
fn write_beside_exe(name: &str, text: &str) {
    let exe = std::env::current_exe().unwrap_or_else(|_| PathBuf::from("Yomori.Agent.exe"));
    let path = exe.parent().unwrap_or_else(|| Path::new(".")).join(name);
    let line = format!("[{}] {}\n", time::now_hhmmss(), text);
    if let Ok(mut file) = OpenOptions::new().create(true).append(true).open(path) {
        let _ = file.write_all(line.as_bytes());
    }
}
