// 代理自己的运行日志：断线时唯一线索，不是展示数据源（协议 3.11）。
// 路径固定 %ProgramData%\Yomori\logs\agent-<user>-<date>.log。
//
// 时间一律走 crate::time（本地时区）：排查时要和系统时间、脚本日志对得上，
// 差一个时区等于每次都要自己换算。

use crate::time;
use std::collections::VecDeque;
use std::env;
use std::fs::{self, OpenOptions};
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::{Duration, Instant, SystemTime};

const MAX_EMERGENCY_BYTES: u64 = 2 * 1024 * 1024;
const MAX_PENDING: usize = 128;
const MAX_PENDING_LINE_BYTES: usize = 16 * 1024;
static EMERGENCY_ROTATION: Mutex<Option<(u16, u16, u16)>> = Mutex::new(None);
// The startup and panic paths create their own AgentLog. Keep one bounded queue for the process.
static PENDING: Mutex<PendingLogs> = Mutex::new(PendingLogs::new());

struct PendingLine {
    primary: PathBuf,
    emergency: Option<PathBuf>,
    time: time::LocalNow,
    text: String,
}

struct PendingLogs {
    lines: VecDeque<PendingLine>,
    dropped: u32,
    last_retry: Option<Instant>,
}

impl PendingLogs {
    const fn new() -> Self {
        Self { lines: VecDeque::new(), dropped: 0, last_retry: None }
    }

    fn push(&mut self, mut line: PendingLine) {
        if line.text.len() > MAX_PENDING_LINE_BYTES {
            let mut end = MAX_PENDING_LINE_BYTES;
            while !line.text.is_char_boundary(end) { end -= 1; }
            line.text.truncate(end);
            line.text.push_str("\n");
            line.text.shrink_to_fit();
        }
        if self.lines.len() == MAX_PENDING {
            self.lines.pop_front();
            self.dropped = self.dropped.saturating_add(1);
        }
        self.lines.push_back(line);
    }

    fn flush(&mut self, now: &time::LocalNow, primary: &Path, emergency: Option<&Path>) {
        if self.lines.is_empty() && self.dropped == 0 { return; }
        if self.last_retry.is_some_and(|last| last.elapsed() < Duration::from_secs(1)) { return; }
        self.last_retry = Some(Instant::now());

        let mut restored = 0;
        for _ in 0..self.lines.len() {
            let Some(line) = self.lines.pop_front() else { break; };
            if write_recovered(&line.time, &line.primary, line.emergency.as_deref(), &line.text).is_ok() {
                restored += 1;
            } else {
                self.lines.push_back(line);
            }
        }
        if restored != 0 || self.dropped != 0 {
            let notice = format!("\n[{}] agent-log.pending-recovery pid={} restored={restored} pending={} dropped={}\n",
                now.iso8601(), std::process::id(), self.lines.len(), self.dropped);
            if write_recovered(now, primary, emergency, &notice).is_ok() {
                self.dropped = 0;
            }
        }
        if self.lines.is_empty() && self.dropped == 0 { self.last_retry = None; }
    }
}

pub struct AgentLog {
    dir: PathBuf,
    account: String,
    #[cfg(test)]
    test_path: Option<PathBuf>,
}

impl AgentLog {
    pub fn new(user: &str) -> Self {
        Self {
            dir: program_data_logs(),
            account: user.chars().map(|ch| {
                if ch.is_control() || r#"\/:*?"<>|"#.contains(ch) { '_' } else { ch }
            }).collect(),
            #[cfg(test)]
            test_path: None,
        }
    }

    #[cfg(test)]
    pub(crate) fn for_test(path: PathBuf) -> Self {
        Self {
            dir: path.parent().unwrap_or_else(|| Path::new(".")).to_path_buf(),
            account: String::new(),
            test_path: Some(path),
        }
    }

    /// 日志根目录。截图等"跟着日志走"的副产品放它下面，排查时一处就能找齐。
    pub fn dir(&self) -> PathBuf { self.dir.clone() }

    pub fn line(&self, text: &str) {
        let now = time::local_now();
        self.write(&now, &format!("[{}] {}\n", now.hhmmss(), text));
    }

    pub(crate) fn diagnostic(&self, text: &str) {
        let now = time::local_now();
        self.write(&now, &format!("[{}] {}\n", now.iso8601(), text));
    }

    /// Diagnostic line with a fixed schema. Never feed it user names, task names, paths or arguments.
    pub fn trace(&self, stage: &str, command: &str, task: i32, value: i64, elapsed_ms: u64) {
        if command.len() != 12 || !command.bytes().all(|c| c.is_ascii_hexdigit()) { return; }
        let now = time::local_now();
        self.write(&now, &format!("[{}] [diag-v1] {stage} {command} {task} {value} {elapsed_ms} {}\n",
            now.iso8601(), std::process::id()));
    }

    pub fn path(&self) -> PathBuf { self.path_on(&time::local_now()) }

    fn path_on(&self, now: &time::LocalNow) -> PathBuf {
        #[cfg(test)]
        if let Some(path) = &self.test_path { return path.clone(); }
        self.dir.join(format!("agent-{}-{}.log", self.account, now.date_text()))
    }

    fn write(&self, now: &time::LocalNow, line: &str) {
        let primary = self.path_on(now);
        let primary_error = match append(&primary, line) {
            Ok(()) => {
                if let Ok(mut pending) = PENDING.try_lock() {
                    if !pending.lines.is_empty() || pending.dropped != 0 {
                        let emergency = emergency_path(now);
                        pending.flush(now, &primary, emergency.as_deref());
                    }
                }
                return;
            }
            Err(error) => error,
        };
        let emergency = emergency_path(now);
        let mut record = format!("\n[{}] agent-log.write-failed pid={} kind={:?} os={:?}\n",
            now.iso8601(), std::process::id(), primary_error.kind(), primary_error.raw_os_error());
        // Business lines normally use the local clock only. Preserve date and offset when
        // replay crosses a midnight or reaches a file whose last-write time is much later.
        let clock_prefix = format!("[{}] ", now.hhmmss());
        if let Some(body) = line.strip_prefix(&clock_prefix) {
            record.push_str(&format!("[{}] {body}", now.iso8601()));
        } else {
            record.push_str(line);
        }
        let emergency_error = match write_emergency(now, emergency.as_deref(), &record) {
            Ok(()) => {
                if let Ok(mut pending) = PENDING.try_lock() { pending.flush(now, &primary, emergency.as_deref()); }
                return;
            }
            Err(error) => error,
        };
        record.insert_str(0, &format!("\n[{}] agent-log.emergency-write-failed pid={} kind={:?} os={:?}\n",
            now.iso8601(), std::process::id(), emergency_error.kind(), emergency_error.raw_os_error()));
        // A panic hook may attempt to log while a writer is replaying. Do not wait on that lock
        // during unwinding. Normal concurrent writers must retain their records in the queue.
        if std::thread::panicking() {
            if let Ok(mut pending) = PENDING.try_lock() {
                pending.push(PendingLine { primary, emergency, time: *now, text: record.clone() });
            }
        } else {
            PENDING.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
                .push(PendingLine { primary, emergency, time: *now, text: record.clone() });
        }
        let _ = io::stderr().write_all(record.as_bytes());
    }
}

pub fn write_startup_error(text: &str) {
    write_startup_or_crash("startup_error.log", "agent.startup-failed", text);
}

pub fn write_crash(text: &str) {
    write_startup_or_crash("crash.log", "agent.panic", text);
}

fn write_startup_or_crash(name: &str, operation: &str, text: &str) {
    let now = time::local_now();
    let user = env::var("USERNAME").unwrap_or_else(|_| "default".to_string());
    AgentLog::new(&user).write(&now, &format!("[{}] {operation} pid={} {text}\n", now.iso8601(), std::process::id()));

    // Keep the slot-local record for older diagnostic packages. The daily file or the
    // account fallback already carries this event, even on a read-only installation.
    let result = env::current_exe().and_then(|exe| append(&exe.with_file_name(name),
        &format!("[{}] {text}\n", now.hhmmss())));
    if let Err(error) = result {
        AgentLog::new(&user).diagnostic(&format!("agent-log.write-slot-failed slot-file={name} pid={} kind={:?} os={:?}",
            std::process::id(), error.kind(), error.raw_os_error()));
    }
}

fn program_data_logs() -> PathBuf {
    PathBuf::from(env::var_os("ProgramData").unwrap_or_else(|| r"C:\ProgramData".into()))
        .join("Yomori").join("logs")
}

fn append(path: &Path, line: &str) -> io::Result<()> {
    let open = || OpenOptions::new().create(true).append(true).open(path);
    let mut file = match open() {
        Err(error) if error.kind() == io::ErrorKind::NotFound => {
            if let Some(dir) = path.parent() { fs::create_dir_all(dir)?; }
            open()?
        }
        result => result?,
    };
    file.write_all(line.as_bytes())
}

fn emergency_path(now: &time::LocalNow) -> Option<PathBuf> {
    let local = env::var_os("LOCALAPPDATA").filter(|value| !value.is_empty())?;
    Some(PathBuf::from(local).join("Yomori").join("diagnostics")
        .join(format!("agent-fallback-{}-{}.log", now.date_text(), std::process::id())))
}

fn write_recovered(now: &time::LocalNow, primary: &Path, emergency: Option<&Path>, line: &str) -> io::Result<()> {
    append(primary, line).or_else(|_| write_emergency(now, emergency, line))
}

fn write_emergency(now: &time::LocalNow, path: Option<&Path>, line: &str) -> io::Result<()> {
    if let Some(path) = path {
        // A panic hook may also enter here. An in-progress rotation should never block it.
        if let Ok(mut pruned_day) = EMERGENCY_ROTATION.try_lock() {
            let day = (now.year, now.month, now.day);
            // A replay from a previous day must not reset the pruning clock.
            if pruned_day.is_none_or(|pruned| pruned < day) {
                *pruned_day = Some(day);
                if let Some(dir) = path.parent() { prune_emergency(dir); }
            }
            if fs::metadata(path).is_ok_and(|info| info.len() >= MAX_EMERGENCY_BYTES) {
                let archive = path.with_extension("log.1");
                match fs::remove_file(&archive) {
                    Ok(()) => {},
                    Err(error) if error.kind() == io::ErrorKind::NotFound => {},
                    Err(error) => {
                        let _ = writeln!(io::stderr(), "agent-log.remove-archive: {error}");
                    }
                }
                if let Err(error) = fs::rename(path, archive) {
                    let _ = writeln!(io::stderr(), "agent-log.rotate-emergency: {error}");
                }
            }
        }
        return append(path, line);
    }
    Err(io::Error::new(io::ErrorKind::NotFound, "account emergency directory unavailable"))
}

fn prune_emergency(dir: &Path) {
    let entries = match fs::read_dir(dir) {
        Ok(entries) => entries,
        Err(error) if error.kind() == io::ErrorKind::NotFound => return,
        Err(error) => {
            let _ = writeln!(io::stderr(), "agent-log.prune-emergency: {error}");
            return;
        }
    };
    let Some(cutoff) = SystemTime::now().checked_sub(Duration::from_secs(7 * 24 * 60 * 60)) else { return; };
    for entry in entries {
        let Ok(entry) = entry else { continue; };
        let name = entry.file_name();
        let name = name.to_string_lossy();
        let Some(name) = name.strip_prefix("agent-fallback-") else { continue; };
        let Some(stem) = name.strip_suffix(".log").or_else(|| name.strip_suffix(".log.1")) else { continue; };
        let Some((date, pid)) = stem.rsplit_once('-') else { continue; };
        if date.len() != 10 || date.as_bytes()[4] != b'-' || date.as_bytes()[7] != b'-' ||
            !date.bytes().all(|c| c.is_ascii_digit() || c == b'-') || pid.parse::<u32>().is_err() { continue; }
        if entry.metadata().is_ok_and(|info| info.is_file() && info.modified().is_ok_and(|at| at < cutoff)) {
            if let Err(error) = fs::remove_file(entry.path()) {
                let _ = writeln!(io::stderr(), "agent-log.prune-emergency-file: {error}");
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pending_logs_recover_without_losing_the_original_date_or_other_targets() {
        let temp = env::temp_dir().join(format!("yomori-agent-log-recovery-{}-{}",
            std::process::id(), SystemTime::now().duration_since(SystemTime::UNIX_EPOCH).unwrap().as_nanos()));
        fs::create_dir(&temp).unwrap();
        let primary = temp.join("primary");
        let unavailable = temp.join("unavailable");
        fs::write(&primary, "blocked").unwrap();
        fs::write(&unavailable, "blocked").unwrap();
        let mut pending = PendingLogs::new();
        let day = time::LocalNow { year: 2026, month: 12, day: 12, hour: 23, minute: 59, second: 0,
            fraction_100ns: 0, offset_minutes: 480 };
        let next_day = time::LocalNow { day: 13, hour: 0, minute: 1, ..day };
        let old_path = primary.join("old.log");
        let missing_path = unavailable.join("blocked.log");
        let new_path = primary.join("new.log");
        for index in 0..130 {
            let target = if index == 2 { &missing_path } else { &old_path };
            pending.push(PendingLine { primary: target.to_owned(), emergency: None, time: day,
                text: format!("[{}] [diag-v1] agent_finished 00aa1111bb22 0 {index} 0 {}\n", day.iso8601(), std::process::id()) });
        }
        pending.flush(&next_day, &new_path, None);
        assert_eq!(pending.lines.len(), 128);
        assert_eq!(pending.dropped, 2);

        fs::remove_file(&primary).unwrap();
        pending.last_retry = None;
        pending.flush(&next_day, &new_path, None);
        let original = fs::read_to_string(&old_path).unwrap();
        assert_eq!(original.lines().count(), 127);
        assert!(original.lines().all(|line| line.contains("2026-12-12T23:59:00.0000000+08:00")));
        assert!(original.contains(" 0 3 0 "));
        assert!(original.contains(" 0 129 0 "));
        assert!(!original.contains(" 0 2 0 "));
        assert!(fs::read_to_string(&new_path).unwrap().contains(" restored=127 pending=1 dropped=2"));
        assert_eq!(pending.lines.len(), 1);

        fs::remove_file(&unavailable).unwrap();
        pending.last_retry = None;
        pending.flush(&next_day, &new_path, None);
        assert!(fs::read_to_string(&missing_path).unwrap().contains(" 0 2 0 "));
        assert!(fs::read_to_string(&new_path).unwrap().contains(" restored=1 pending=0 dropped=0"));
        assert!(pending.lines.is_empty());
        assert_eq!(pending.dropped, 0);
        fs::remove_dir_all(&temp).unwrap();
    }

    #[test]
    fn pending_logs_bound_utf8_without_damaging_the_first_line() {
        let mut pending = PendingLogs::new();
        pending.push(PendingLine {
            primary: PathBuf::new(), emergency: None, time: time::local_now(),
            text: "fault notice\n".to_owned() + &"错误".repeat(MAX_PENDING_LINE_BYTES),
        });
        let text = &pending.lines.front().unwrap().text;
        assert!(text.starts_with("fault notice\n"));
        assert!(text.ends_with('\n'));
        assert!(text.len() <= MAX_PENDING_LINE_BYTES + 1);
    }
}
