// 耗时统计（P5）：与 C# `RuntimeStatsManager` 同语义 —— 每个任务一次记录，
// 按脚本名累计「次数 / 总时长 / 平均值 / 最后一次」，一轮跑完合成一条 `stats` 帧。
//
// 三处刻意的对齐：
//   1. 累计口径完全照抄 C#：`Count += 1`、`TotalSeconds += 本次`、
//      `AverageSeconds = round(Total / Count, 2)`（.NET 的 `Math.Round` 是"四舍六入五取偶"，
//      这里用 `round_ties_even`，不是 `round`）；
//   2. 空任务名兜底 `未命名`，与 `SaveSession` 一致；
//   3. 时间文本一律走 `FormatHelper.FormatSeconds` 的等价实现（`time::format_seconds`）。
//
// 落盘位置与 C# **有意不同**：C# 落在 `<exe 目录>\runtime_stats\<账户>`，代理副本若装在
// Program Files 下，那一处只有管理员可写，未提权时统计会静默丢；Rust 改落
// `%ProgramData%\Yomori\runtime_stats\<账户>`——提权与否都能写，换载荷也不丢历史。
// 主控读的是它自己那份 `stats.json`（决策 10：主控落盘），代理这份只服务于
// 「同一台机器多次跑同一个脚本要算平均」这一件事。

use crate::{log::AgentLog, secret, time};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};
use std::collections::BTreeMap;
use std::env;
use std::fs::{self, OpenOptions};
use std::io::{self, Write};
use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

/// 历史里的一项（落盘形状与 C# `RuntimeHistoryItem` 逐字段一致）。
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct HistoryItem {
    pub count: i64,
    pub total_seconds: i64,
    pub average_seconds: f64,
    pub average_text: String,
    pub last_seconds: i64,
    pub last_text: String,
    pub last_time: String,
}

impl HistoryItem {
    fn absorb(&mut self, seconds: i64, when: &str) -> Option<()> {
        self.merge(1, seconds, seconds, when)
    }

    fn merge(&mut self, count: i64, seconds: i64, last_seconds: i64, when: &str) -> Option<()> {
        let count = self.count.checked_add(count)?;
        let total = self.total_seconds.checked_add(seconds)?;
        self.count = count;
        self.total_seconds = total;
        self.average_seconds = round2(total as f64 / count.max(1) as f64);
        // C# 用 `(long)AverageSeconds` 截断，不是四舍五入。
        self.average_text = time::format_seconds(self.average_seconds as i64);
        self.last_seconds = last_seconds;
        self.last_text = time::format_seconds(last_seconds);
        self.last_time = when.to_string();
        Some(())
    }

    /// `stats.records[]` 的一条。手写有序 Map 是为了两件事：
    /// 字段顺序固定（协议 §3.6），以及整数型小数输出成 `180` 而不是 `180.0`。
    fn to_value(&self, name: &str) -> Value {
        let mut map = Map::new();
        map.insert("Name".to_string(), Value::String(name.to_string()));
        map.insert("Count".to_string(), Value::from(self.count));
        map.insert("TotalSeconds".to_string(), Value::from(self.total_seconds));
        map.insert("AverageSeconds".to_string(), number(self.average_seconds));
        map.insert("AverageText".to_string(), Value::String(self.average_text.clone()));
        map.insert("LastSeconds".to_string(), Value::from(self.last_seconds));
        map.insert("LastText".to_string(), Value::String(self.last_text.clone()));
        map.insert("LastTime".to_string(), Value::String(self.last_time.clone()));
        Value::Object(map)
    }
}

struct RawRecord {
    name: String,
    time: String,
    elapsed_seconds: i64,
    status: String,
    wait_mode: String,
    stall: Option<(i32,u64,u64,u8)>,
}

pub struct StatsRecorder {
    dir: PathBuf,
    log: Arc<AgentLog>,
    /// 本轮记录。与 C# 的 `_records` 一样只在内存里攒，`publish` 时一次性合并。
    records: Mutex<Vec<RawRecord>>,
}

impl StatsRecorder {
    pub fn new(user: &str, log: Arc<AgentLog>) -> Arc<Self> {
        let root = env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
        let dir = PathBuf::from(root)
            .join("Yomori")
            .join("runtime_stats")
            .join(account_tag(user));
        Arc::new(Self { dir, log, records: Mutex::new(Vec::new()) })
    }

    pub fn history_path(&self) -> PathBuf { self.dir.join("runtime_history.json") }

    /// 记一次任务耗时。`status` 是收尾文案（"正常结束，退出码：0" / "超时处理" 等），
    /// `wait_mode` 只对脚本任务有意义（等待任务传空串，与 C# 一致）。
    pub fn add(&self, command: &str, name: &str, elapsed_seconds: i64, status: &str, wait_mode: &str) {
        self.add_record(command,name,elapsed_seconds,status,wait_mode,None)
    }
    #[allow(clippy::too_many_arguments)]
    pub fn add_stall(&self,command:&str,name:&str,elapsed:i64,status:&str,wait:&str,index:i32,observed:u64,seconds:u64,tiles:u8){
        self.add_record(command,name,elapsed,status,wait,Some((index,observed,seconds,tiles)))
    }
    fn add_record(&self,command:&str,name:&str,elapsed_seconds:i64,status:&str,wait_mode:&str,stall:Option<(i32,u64,u64,u8)>){
        match self.records.lock() {
            Ok(mut list) => list.push(RawRecord { stall,
                name: name.trim().to_string(),
                time: time::now_date_time(),
                elapsed_seconds: elapsed_seconds.max(0),
                status: status.to_string(),
                wait_mode: wait_mode.to_string(),
            }),
            Err(_) => self.log.trace("agent_stats_record_lock", command, 0, 0, 0),
        }
    }

    /// 合并进历史文件，并给出整份快照（`stats` 帧的 `records`）。
    ///
    /// 取走本轮记录（drain）：同一个 recorder 被第二轮复用时不至于把上一轮再算一遍。
    /// 落盘失败只影响"下次的平均值不含这一轮"，绝不能让它把任务结果带成异常。
    pub fn publish(&self, command: &str) -> (Vec<Value>, Vec<Value>) {
        let started = Instant::now();
        let records = {
            let mut list = match self.records.lock() {
                Ok(list) => list,
                Err(_) => {
                    self.log.trace("agent_stats_publish_lock", command, 0, 0, 0);
                    return (Vec::new(), Vec::new());
                }
            };
            std::mem::take(&mut *list)
        };

        let mut current = BTreeMap::<String, HistoryItem>::new();
        let mut runs = Vec::with_capacity(records.len());
        let mut complete = true;
        for (index, record) in records.iter().enumerate() {
            let key = if record.name.is_empty() { "未命名".to_string() } else { record.name.clone() };
            let item = current.entry(key.clone()).or_default();
            if item.absorb(record.elapsed_seconds, &record.time).is_none() {
                self.log.trace("agent_stats_round_overflow", command, (index + 1) as i32, 0, 0);
                complete = false;
            }
            let mut run=serde_json::json!({
                "TaskName": key,
                "Time": record.time,
                "ElapsedSeconds": record.elapsed_seconds,
                "Status": record.status,
                "WaitMode": record.wait_mode,
            });
            if let Some((i,ms,s,tiles))=record.stall{
                run["TaskIndex"]=i.into();run["StallObservedMs"]=ms.into();run["StallThresholdSeconds"]=s.into();run["StallStableTiles"]=tiles.into();
            }
            runs.push(run);
        }

        let history = if complete {
            self.load(command, started).and_then(|mut history| {
                if current.iter().all(|(name, item)| {
                    history.entry(name.clone()).or_default()
                        .merge(item.count, item.total_seconds, item.last_seconds, &item.last_time).is_some()
                }) { return Some(history); }
                self.log.trace("agent_stats_merge_overflow", command, 0, 0, elapsed_ms(started));
                None
            })
        } else { None };
        let persisted = history.as_ref().is_some_and(|history| current.is_empty() || self.save(history, command, started));
        if !persisted {
            self.log.trace("agent_stats_history_not_saved", command, 0, runs.len() as i64, elapsed_ms(started));
        }
        let snapshot = history.as_ref().unwrap_or(&current);
        (snapshot.iter().map(|(name, item)| item.to_value(name)).collect(), runs)
    }

    fn load(&self, command: &str, started: Instant) -> Option<BTreeMap<String, HistoryItem>> {
        let bytes = match fs::read(self.history_path()) {
            Ok(bytes) => bytes,
            Err(error) if error.kind() == io::ErrorKind::NotFound => return Some(BTreeMap::new()),
            Err(error) => {
                self.log_io("agent_stats_read_history", command, 0, error, started);
                return None;
            }
        };
        let history: BTreeMap<String, HistoryItem> = match serde_json::from_slice(&bytes) {
            Ok(history) => history,
            Err(error) => {
                let stage = match error.classify() {
                    serde_json::error::Category::Eof => "agent_stats_json_truncated",
                    serde_json::error::Category::Data => "agent_stats_json_bad_value",
                    _ => "agent_stats_json_invalid",
                };
                self.log.trace(stage, command, error.line().min(9_999_999) as i32, error.column() as i64, elapsed_ms(started));
                return None;
            }
        };
        if history.values().any(|item| item.count < 0 || item.total_seconds < 0 || item.last_seconds < 0) {
            self.log.trace("agent_stats_history_invalid", command, 0, 0, elapsed_ms(started));
            return None;
        }
        Some(history)
    }

    fn save(&self, history: &BTreeMap<String, HistoryItem>, command: &str, started: Instant) -> bool {
        let text = match serde_json::to_string_pretty(history) {
            Ok(text) => text,
            Err(_) => {
                self.log.trace("agent_stats_serialize_history", command, 0, 0, elapsed_ms(started));
                return false;
            }
        };
        if let Err(error) = fs::create_dir_all(&self.dir) {
            self.log_io("agent_stats_create_directory", command, 0, error, started);
            return false;
        }
        // 先写临时文件再改名：写到一半掉电不会留下半个 JSON，读回来至少还是上一版。
        let nonce: String = secret::random_bytes(8).iter().map(|byte| format!("{byte:02x}")).collect();
        let temp = self.dir.join(format!("runtime_history.{}.{}.tmp", std::process::id(), nonce));
        let mut file = match OpenOptions::new().create_new(true).write(true).open(&temp) {
            Ok(file) => file,
            Err(error) => {
                self.log_io("agent_stats_open_temporary", command, 0, error, started);
                return false;
            }
        };
        let written = file.write_all(text.as_bytes()).map_err(|error| ("agent_stats_write_history", error))
            .and_then(|_| file.sync_all().map_err(|error| ("agent_stats_flush_history", error)));
        drop(file);
        if let Err((stage, error)) = written {
            self.log_io(stage, command, 0, error, started);
            self.delete_temporary(&temp, command, started);
            return false;
        }

        // Windows 上 rename 会被"目标文件正被占用"咬住（杀毒扫描、搜索索引、
        // 主控读盘撞在同一毫秒），失败一次就丢掉**整轮**累计 —— 现场表现是
        // "平均时长莫名其妙少了一次"，而任务本身一切正常。退一步重试：
        // 这个占用窗口通常只有几毫秒。
        for attempt in 1..=3 {
            match fs::rename(&temp, self.history_path()) {
                Ok(()) => {
                    self.log.trace("agent_stats_history_saved", command, attempt, history.len() as i64, elapsed_ms(started));
                    return true;
                }
                Err(error) => self.log_io("agent_stats_replace_history", command, attempt, error, started),
            }
            if attempt < 3 { std::thread::sleep(Duration::from_millis(50 * attempt as u64)); }
        }

        self.delete_temporary(&temp, command, started);
        false
    }

    fn delete_temporary(&self, path: &std::path::Path, command: &str, started: Instant) {
        if let Err(error) = fs::remove_file(path) {
            if error.kind() != io::ErrorKind::NotFound {
                self.log_io("agent_stats_delete_temporary", command, 0, error, started);
            }
        }
    }

    fn log_io(&self, stage: &str, command: &str, attempt: i32, error: io::Error, started: Instant) {
        self.log.trace(stage, command, attempt, i64::from(error.raw_os_error().unwrap_or(-1)), elapsed_ms(started));
    }
}

fn elapsed_ms(started: Instant) -> u64 {
    started.elapsed().as_millis() as u64
}

/// 同 `Math.Round(x, 2)`：Rust 的 `round()` 是"五远离零"，.NET 默认"五取偶"。
fn round2(value: f64) -> f64 {
    if !value.is_finite() {
        return 0.0;
    }
    (value * 100.0).round_ties_even() / 100.0
}

/// 整数就输出整数（C# 序列化 `double 180` 写的是 `180`，serde 默认写 `180.0`）。
fn number(value: f64) -> Value {
    if value.is_finite() && value.fract() == 0.0 && value.abs() < 9.0e15 {
        Value::from(value as i64)
    } else {
        Value::from(value)
    }
}

/// 对齐 `AppPaths.AccountTag`：路径非法字符换 `_`，去首尾空白与尾部句点，空则 `agent`。
fn account_tag(user: &str) -> String {
    let mut text = String::new();
    for ch in user.trim().chars() {
        let invalid = matches!(ch, '\\' | '/' | ':' | '*' | '?' | '"' | '<' | '>' | '|')
            || (ch as u32) < 0x20;
        text.push(if invalid { '_' } else { ch });
    }
    let tag = text.trim().trim_end_matches('.').to_string();
    if tag.is_empty() { "agent".to_string() } else { tag }
}

#[cfg(test)]
mod tests {
    use super::*;

    const COMMAND: &str = "122334455667";

    fn fixture(name: &str) -> StatsRecorder {
        let dir = std::env::temp_dir().join(format!("yomori-stats-{name}-{}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        let log = Arc::new(AgentLog::for_test(dir.join("agent-test.log")));
        StatsRecorder { dir, log, records: Mutex::new(Vec::new()) }
    }

    #[test]
    fn absorb_matches_csharp_rounding() {
        let mut item = HistoryItem::default();
        item.absorb(175, "2026-11-30 22:00:00").unwrap();
        assert_eq!(item.count, 1);
        assert_eq!(item.total_seconds, 175);
        assert_eq!(item.average_seconds, 175.0);
        assert_eq!(item.average_text, "02:55");
        assert_eq!(item.last_text, "02:55");

        item.absorb(185, "2026-11-30 23:00:00").unwrap();
        assert_eq!(item.count, 2);
        assert_eq!(item.total_seconds, 360);
        assert_eq!(item.average_seconds, 180.0);
        assert_eq!(item.last_seconds, 185);
        assert_eq!(item.last_time, "2026-11-30 23:00:00");
    }

    #[test]
    fn average_is_rounded_to_two_decimals_with_ties_to_even() {
        // 1/3 秒 → 0.33；1/8 秒 → 0.13（0.125 五取偶 → 0.12 才对）
        let mut item = HistoryItem::default();
        item.total_seconds = 1;
        item.count = 3;
        item.average_seconds = round2(1.0 / 3.0);
        assert_eq!(item.average_seconds, 0.33);
        assert_eq!(round2(0.125), 0.12, "0.125 五取偶应得 0.12");
        assert_eq!(round2(0.135), 0.14, "0.135 五取偶应得 0.14");
    }

    #[test]
    fn integral_averages_serialize_without_decimal_point() {
        let item = HistoryItem {
            count: 7,
            total_seconds: 1260,
            average_seconds: 180.0,
            average_text: "03:00".to_string(),
            last_seconds: 175,
            last_text: "02:55".to_string(),
            last_time: "2026-11-30 22:00:00".to_string(),
        };
        let text = item.to_value("TRRAS 日常").to_string();
        assert_eq!(
            text,
            r#"{"Name":"TRRAS 日常","Count":7,"TotalSeconds":1260,"AverageSeconds":180,"AverageText":"03:00","LastSeconds":175,"LastText":"02:55","LastTime":"2026-11-30 22:00:00"}"#
        );
        assert!(!text.contains("180.0"), "整数不能写成浮点，主控端会当成不同格式：{text}");
    }

    #[test]
    fn account_tag_matches_app_paths() {
        assert_eq!(account_tag("Yomori"), "Yomori");
        assert_eq!(account_tag("  a:b*c?  "), "a_b_c_");
        assert_eq!(account_tag(""), "agent");
        assert_eq!(account_tag("trailing.dots..."), "trailing.dots");
    }

    #[test]
    fn publish_merges_into_history_and_drains() {
        let recorder = fixture("merge");
        recorder.add(COMMAND, "脚本甲", 60, "正常结束，退出码：0", "direct_process");
        recorder.add(COMMAND, "脚本甲", 120, "正常结束，退出码：0", "direct_process");
        let (first, first_runs) = recorder.publish(COMMAND);
        assert_eq!(first_runs.len(), 2);
        assert_eq!(first.len(), 1);
        assert_eq!(first[0]["Name"], "脚本甲");
        assert_eq!(first[0]["Count"], 2);
        assert_eq!(first[0]["AverageSeconds"], 90);

        // 第二轮：历史要接上，不能从 1 重新数。
        recorder.add(COMMAND, "脚本甲", 30, "正常结束，退出码：0", "direct_process");
        let (second, second_runs) = recorder.publish(COMMAND);
        assert_eq!(second_runs.len(), 1);
        assert_eq!(second[0]["Count"], 3, "跨轮累计丢了：{second:?}");
        assert_eq!(second[0]["TotalSeconds"], 210);

        // 读回来必须与写下去的一致（主控读的是它自己那份，但格式必须同源）。
        let reloaded = recorder.load(COMMAND, Instant::now()).unwrap();
        assert_eq!(reloaded.get("脚本甲").map(|i| i.count), Some(3));

        fs::remove_dir_all(&recorder.dir).unwrap();
    }

    #[test]
    fn invalid_history_stays_intact_and_current_runs_are_returned() {
        let recorder = fixture("invalid");
        let history = recorder.history_path();
        let malformed = r#"{"private-task": {"Count": 1,"#;
        fs::write(&history, malformed).unwrap();
        recorder.add(COMMAND, "private-task", 40, "private-status", "");
        let (stats, runs) = recorder.publish(COMMAND);
        assert_eq!(stats[0]["Count"], 1);
        assert_eq!(runs[0]["ElapsedSeconds"], 40);
        assert_eq!(fs::read_to_string(&history).unwrap(), malformed);

        let overflow = r#"{"private-task":{"Count":9223372036854775807,"TotalSeconds":100}}"#;
        fs::write(&history, overflow).unwrap();
        recorder.add(COMMAND, "private-task", 17, "private-status", "");
        let (stats, runs) = recorder.publish(COMMAND);
        assert_eq!(stats[0]["Count"], 1);
        assert_eq!(runs[0]["ElapsedSeconds"], 17);
        assert_eq!(fs::read_to_string(&history).unwrap(), overflow);

        let log = fs::read_to_string(recorder.log.path()).unwrap();
        assert!(log.contains(&format!("agent_stats_json_truncated {COMMAND} 1 ")));
        assert!(log.contains(&format!("agent_stats_merge_overflow {COMMAND} 0 0 ")));
        assert_eq!(log.matches(&format!("agent_stats_history_not_saved {COMMAND} 0 1 ")).count(), 2);
        for private in ["private-task", "private-status", "runtime_history.json"] { assert!(!log.contains(private)); }
        fs::remove_dir_all(&recorder.dir).unwrap();
    }

    #[test]
    fn read_and_replace_failures_have_distinct_evidence() {
        use std::os::windows::fs::OpenOptionsExt;

        let recorder = fixture("sharing");
        let history = recorder.history_path();
        let original = r#"{"Example":{"Count":3,"TotalSeconds":90}}"#;
        fs::write(&history, original).unwrap();
        let locked = OpenOptions::new().read(true).share_mode(0).open(&history).unwrap();
        recorder.add(COMMAND, "Example", 30, "done", "");
        let (stats, runs) = recorder.publish(COMMAND);
        assert_eq!(stats[0]["Count"], 1);
        assert_eq!(runs.len(), 1);
        drop(locked);
        assert_eq!(fs::read_to_string(&history).unwrap(), original);
        let backup = history.with_extension("bak");
        fs::rename(&history, &backup).unwrap();
        // A nonempty directory arriving after the read cannot be replaced by the staged file.
        fs::create_dir(&history).unwrap();
        fs::write(history.join("sentinel"), b"keep").unwrap();
        let snapshot = [("Example".into(), HistoryItem::default())].into();
        assert!(!recorder.save(&snapshot, COMMAND, Instant::now()));
        assert_eq!(fs::read(history.join("sentinel")).unwrap(), b"keep");
        assert!(!fs::read_dir(&recorder.dir).unwrap().any(|entry| entry.unwrap().path().extension().is_some_and(|ext| ext == "tmp")));
        fs::remove_file(history.join("sentinel")).unwrap();
        fs::remove_dir(&history).unwrap();
        fs::rename(&backup, &history).unwrap();

        recorder.add(COMMAND, "Example", 60, "done", "");
        let (stats, _) = recorder.publish(COMMAND);
        assert_eq!(stats[0]["Count"], 4);
        assert_eq!(stats[0]["TotalSeconds"], 150);
        let log = fs::read_to_string(recorder.log.path()).unwrap();
        assert!(log.contains(&format!("agent_stats_read_history {COMMAND} 0 32 ")));
        for attempt in 1..=3 {
            let prefix = format!("agent_stats_replace_history {COMMAND} {attempt} ");
            let code = log.lines().find_map(|line| line.split_once(&prefix).map(|(_, details)| details.split_whitespace().next().unwrap()));
            assert!(matches!(code, Some("5" | "145")), "attempt {attempt}: {code:?}");
        }
        assert_eq!(log.matches(&format!("agent_stats_history_not_saved {COMMAND} 0 1 ")).count(), 1);
        assert!(log.contains(&format!("agent_stats_history_saved {COMMAND} 1 1 ")));
        fs::remove_dir_all(&recorder.dir).unwrap();
    }
}
