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

use crate::{log::AgentLog, time};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};
use std::collections::BTreeMap;
use std::env;
use std::fs;
use std::path::PathBuf;
use std::sync::{Arc, Mutex};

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
    fn absorb(&mut self, seconds: i64, when: &str) {
        self.count += 1;
        self.total_seconds += seconds;
        self.average_seconds = round2(self.total_seconds as f64 / self.count.max(1) as f64);
        // C# 用 `(long)AverageSeconds` 截断，不是四舍五入。
        self.average_text = time::format_seconds(self.average_seconds as i64);
        self.last_seconds = seconds;
        self.last_text = time::format_seconds(seconds);
        self.last_time = when.to_string();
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
        if let Err(error) = fs::create_dir_all(&dir) {
            log.diagnostic(&format!("agent-stats.create-directory: {error}"));
        }
        Arc::new(Self { dir, log, records: Mutex::new(Vec::new()) })
    }

    pub fn history_path(&self) -> PathBuf { self.dir.join("runtime_history.json") }

    /// 记一次任务耗时。`status` 是收尾文案（"正常结束，退出码：0" / "超时处理" 等），
    /// `wait_mode` 只对脚本任务有意义（等待任务传空串，与 C# 一致）。
    pub fn add(&self, name: &str, elapsed_seconds: i64, status: &str, wait_mode: &str) {
        if let Ok(mut list) = self.records.lock() {
            list.push(RawRecord {
                name: name.trim().to_string(),
                time: time::now_date_time(),
                elapsed_seconds: elapsed_seconds.max(0),
                status: status.to_string(),
                wait_mode: wait_mode.to_string(),
            });
        }
    }

    /// 合并进历史文件，并给出整份快照（`stats` 帧的 `records`）。
    ///
    /// 取走本轮记录（drain）：同一个 recorder 被第二轮复用时不至于把上一轮再算一遍。
    /// 落盘失败只影响"下次的平均值不含这一轮"，绝不能让它把任务结果带成异常。
    pub fn publish(&self) -> (Vec<Value>, Vec<Value>) {
        let records = {
            let mut list = match self.records.lock() {
                Ok(list) => list,
                Err(_) => {
                    self.log.diagnostic("agent-stats.publish: 统计记录锁已损坏");
                    return (Vec::new(), Vec::new());
                }
            };
            std::mem::take(&mut *list)
        };

        let mut history = self.load();
        let mut runs = Vec::with_capacity(records.len());
        for record in &records {
            let key = if record.name.is_empty() { "未命名".to_string() } else { record.name.clone() };
            let item = history.entry(key.clone()).or_default();
            item.absorb(record.elapsed_seconds, &record.time);
            runs.push(serde_json::json!({
                "TaskName": key,
                "Time": record.time,
                "ElapsedSeconds": record.elapsed_seconds,
                "Status": record.status,
                "WaitMode": record.wait_mode,
            }));
        }

        self.save(&history);
        (history.iter().map(|(name, item)| item.to_value(name)).collect(), runs)
    }

    fn load(&self) -> BTreeMap<String, HistoryItem> {
        let text = match fs::read_to_string(self.history_path()) {
            Ok(text) => text,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => return BTreeMap::new(),
            Err(error) => {
                self.log.diagnostic(&format!("agent-stats.read-history: {error}"));
                return BTreeMap::new();
            }
        };
        serde_json::from_str(&text).unwrap_or_else(|error| {
            self.log.diagnostic(&format!("agent-stats.parse-history: line={} column={}", error.line(), error.column()));
            BTreeMap::new()
        })
    }

    fn save(&self, history: &BTreeMap<String, HistoryItem>) {
        let text = match serde_json::to_string_pretty(history) {
            Ok(text) => text,
            Err(error) => {
                self.log.diagnostic(&format!("agent-stats.serialize-history: {:?}", error.classify()));
                return;
            }
        };
        // 先写临时文件再改名：写到一半掉电不会留下半个 JSON，读回来至少还是上一版。
        let temp = self.dir.join("runtime_history.json.tmp");
        if let Err(error) = fs::write(&temp, text.as_bytes()) {
            self.log.diagnostic(&format!("agent-stats.write-history: {error}"));
            return;
        }

        // Windows 上 rename 会被"目标文件正被占用"咬住（杀毒扫描、搜索索引、
        // 主控读盘撞在同一毫秒），失败一次就丢掉**整轮**累计 —— 现场表现是
        // "平均时长莫名其妙少了一次"，而任务本身一切正常。退一步重试：
        // 这个占用窗口通常只有几毫秒。
        for attempt in 0..3 {
            match fs::rename(&temp, self.history_path()) {
                Ok(()) => return,
                Err(error) => self.log.diagnostic(&format!("agent-stats.replace-history: attempt={} {error}", attempt + 1)),
            }
            std::thread::sleep(std::time::Duration::from_millis(50 * (attempt + 1)));
        }

        // 三次都没成：把临时文件清掉，别在目录里留半份数据误导下次排障。
        if let Err(error) = fs::remove_file(&temp) {
            if error.kind() != std::io::ErrorKind::NotFound {
                self.log.diagnostic(&format!("agent-stats.delete-temporary: {error}"));
            }
        }
    }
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

    #[test]
    fn absorb_matches_csharp_rounding() {
        let mut item = HistoryItem::default();
        item.absorb(175, "2026-11-30 22:00:00");
        assert_eq!(item.count, 1);
        assert_eq!(item.total_seconds, 175);
        assert_eq!(item.average_seconds, 175.0);
        assert_eq!(item.average_text, "02:55");
        assert_eq!(item.last_text, "02:55");

        item.absorb(185, "2026-11-30 23:00:00");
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
        let dir = std::env::temp_dir().join(format!("yomori-stats-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();

        let recorder = Arc::new(StatsRecorder { dir: dir.clone(), log: Arc::new(AgentLog::for_test(dir.join("agent-test.log"))), records: Mutex::new(Vec::new()) });
        recorder.add("脚本甲", 60, "正常结束，退出码：0", "direct_process");
        recorder.add("脚本甲", 120, "正常结束，退出码：0", "direct_process");
        let (first, first_runs) = recorder.publish();
        assert_eq!(first_runs.len(), 2);
        assert_eq!(first.len(), 1);
        assert_eq!(first[0]["Name"], "脚本甲");
        assert_eq!(first[0]["Count"], 2);
        assert_eq!(first[0]["AverageSeconds"], 90);

        // 第二轮：历史要接上，不能从 1 重新数。
        recorder.add("脚本甲", 30, "正常结束，退出码：0", "direct_process");
        let (second, second_runs) = recorder.publish();
        assert_eq!(second_runs.len(), 1);
        assert_eq!(second[0]["Count"], 3, "跨轮累计丢了：{second:?}");
        assert_eq!(second[0]["TotalSeconds"], 210);

        // 读回来必须与写下去的一致（主控读的是它自己那份，但格式必须同源）。
        let reloaded = recorder.load();
        assert_eq!(reloaded.get("脚本甲").map(|i| i.count), Some(3));

        let _ = fs::remove_dir_all(&dir);
    }
}
