// 代理自己的运行日志：断线时唯一线索，不是展示数据源（协议 3.11）。
// 路径固定 %ProgramData%\Yomori\logs\agent-<user>-<date>.log。

use std::env;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

pub struct AgentLog {
    path: PathBuf,
}

impl AgentLog {
    pub fn new(user: &str) -> Self {
        let root = env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
        let dir = PathBuf::from(root).join("Yomori").join("logs");
        let _ = fs::create_dir_all(&dir);
        Self { path: dir.join(format!("agent-{}-{}.log", user, date_stamp())) }
    }

    pub fn line(&self, text: &str) {
        let line = format!("[{}] {}\n", time_stamp(), text);
        if let Ok(mut file) = OpenOptions::new().create(true).append(true).open(&self.path) {
            let _ = file.write_all(line.as_bytes());
        }
    }

    pub fn path(&self) -> &PathBuf { &self.path }
}

pub fn write_startup_error(text: &str) {
    let exe = std::env::current_exe().unwrap_or_else(|_| PathBuf::from("Yomori.Agent.exe"));
    let path = exe.parent().unwrap_or_else(|| Path::new(".")).join("startup_error.log");
    let line = format!("[{}] {}\n", time_stamp(), text);
    if let Ok(mut file) = OpenOptions::new().create(true).append(true).open(path) {
        let _ = file.write_all(line.as_bytes());
    }
}

pub fn write_crash(text: &str) {
    let exe = std::env::current_exe().unwrap_or_else(|_| PathBuf::from("Yomori.Agent.exe"));
    let path = exe.parent().unwrap_or_else(|| Path::new(".")).join("crash.log");
    let line = format!("[{}] {}\n", time_stamp(), text);
    if let Ok(mut file) = OpenOptions::new().create(true).append(true).open(path) {
        let _ = file.write_all(line.as_bytes());
    }
}

fn now_secs() -> u64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0)
}

fn time_stamp() -> String {
    // P1 用 UTC；P5 接 chrono 后改为本地时间与 C# FileLogger 完全同格式。
    let secs = now_secs() % 86400;
    format!("{:02}:{:02}:{:02}", secs / 3600, (secs / 60) % 60, secs % 60)
}

fn date_stamp() -> String {
    let days = now_secs() / 86400;
    let (year, month, day) = civil_from_days(days as i64);
    format!("{year:04}-{month:02}-{day:02}")
}

/// Howard Hinnant 的 civil_from_days，避免为取一个日期引入 chrono。
fn civil_from_days(days: i64) -> (i64, i64, i64) {
    let z = days + 719468;
    let era = if z >= 0 { z } else { z - 146096 } / 146097;
    let doe = z - era * 146097;
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    let y = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = mp + if mp < 10 { 3 } else { -9 };
    (y + if m <= 2 { 1 } else { 0 }, m, d)
}
