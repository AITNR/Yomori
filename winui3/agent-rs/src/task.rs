// 任务表：`command.tasks[]` 的内层结构（键名沿用 TaskConfig 的 snake_case）。
//
// 三条纪律（见 docs/agent-protocol.md §3.8）：
//   1. 键名一个都不能改 —— 内层是既有配置格式，不是新协议；
//   2. 反序列化**必须允许未知字段**：任务表将来会加列，旧代理不能因此拒收整批指令；
//   3. 归一化口径与 `TaskConfig.Sanitize` 逐条对齐，否则同一条配置在两边跑出不同队列。

use serde::Deserialize;
use serde_json::Value;

// ---------------- 枚举值（与 Models/Enums.cs、TaskTypeModels.cs 同值） ----------------

pub mod task_kind {
    pub const SCRIPT: &str = "script";
    pub const WAIT: &str = "wait";
    pub const FINISH: &str = "finish";

    /// 未知 / 空一律回落 script —— 老配置没有这个键，读出来必须是"脚本任务"。
    pub fn normalize(value: &str) -> &'static str {
        match value.trim().to_lowercase().as_str() {
            WAIT => WAIT,
            FINISH => FINISH,
            _ => SCRIPT,
        }
    }
}

pub mod wait_mode {
    pub const DIRECT_PROCESS: &str = "direct_process";
    pub const PROCESS_NAME: &str = "process_name";
    pub const FIRE_AND_CONTINUE: &str = "fire_and_continue";
    pub const WINDOW_TITLE: &str = "window_title";
    pub const CMDLINE_KEYWORD: &str = "cmdline_keyword";

    pub fn normalize(value: &str) -> &'static str {
        match value.trim().to_lowercase().as_str() {
            PROCESS_NAME => PROCESS_NAME,
            FIRE_AND_CONTINUE => FIRE_AND_CONTINUE,
            WINDOW_TITLE => WINDOW_TITLE,
            CMDLINE_KEYWORD => CMDLINE_KEYWORD,
            _ => DIRECT_PROCESS,
        }
    }
}

pub mod timeout_action {
    pub const KILL_AND_CONTINUE: &str = "kill_and_continue";
    pub const SKIP_AND_CONTINUE: &str = "skip_and_continue";
    pub const STOP_ALL: &str = "stop_all";

    pub fn normalize(value: &str) -> &'static str {
        match value.trim().to_lowercase().as_str() {
            SKIP_AND_CONTINUE => SKIP_AND_CONTINUE,
            STOP_ALL => STOP_ALL,
            _ => KILL_AND_CONTINUE,
        }
    }

    pub fn label(value: &str) -> &'static str {
        match normalize(value) {
            SKIP_AND_CONTINUE => "不结束，跳过并继续",
            STOP_ALL => "停止全部任务",
            _ => "强制结束并继续",
        }
    }
}

pub mod concurrent_policy {
    pub const WAIT_ALL: &str = "wait_all";
    pub const WAIT_FIRST: &str = "wait_first";

    pub fn normalize(value: &str) -> &'static str {
        match value.trim().to_lowercase().as_str() {
            WAIT_FIRST => WAIT_FIRST,
            _ => WAIT_ALL,
        }
    }

    pub fn label(value: &str) -> &'static str {
        match normalize(value) {
            WAIT_FIRST => "只等本组第一个完成",
            _ => "等待本组全部完成",
        }
    }
}

pub mod finish_mode {
    pub const KEEP: &str = "keep";
    pub const DISCONNECT: &str = "disconnect";
    pub const LOGOFF: &str = "logoff";

    pub fn normalize(value: &str) -> &'static str {
        match value.trim().to_lowercase().as_str() {
            DISCONNECT => DISCONNECT,
            LOGOFF => LOGOFF,
            _ => KEEP,
        }
    }

    pub fn label(value: &str) -> &'static str {
        match normalize(value) {
            DISCONNECT => "断开通道",
            LOGOFF => "注销通道",
            _ => "无操作",
        }
    }

    pub fn describe(value: &str) -> &'static str {
        match normalize(value) {
            DISCONNECT => "断开会话（进程继续在后台跑）",
            LOGOFF => "注销会话（会话内进程一并结束）",
            _ => "不做处置",
        }
    }
}

pub mod wait_timing {
    pub const BEFORE_CONNECT: &str = "before_connect";
    pub const AFTER_CONNECT: &str = "after_connect";

    pub fn normalize(value: &str) -> &'static str {
        if value.trim().to_lowercase() == BEFORE_CONNECT { BEFORE_CONNECT } else { AFTER_CONNECT }
    }
}

/// 关键词列表：去空、去重（忽略大小写），保持首次出现顺序 —— 与 `KeywordHelper.Normalize` 同口径。
///
/// 列表元素本身不按分隔符再切：C# 走的是 `IEnumerable<string>` 分支，元素里的分号算正文。
pub fn normalize_keywords(items: &[String]) -> Vec<String> {
    let mut result: Vec<String> = Vec::new();
    for item in items {
        let keyword = item.trim();
        if keyword.is_empty() {
            continue;
        }
        if result.iter().any(|known| known.eq_ignore_ascii_case(keyword)) {
            continue;
        }
        result.push(keyword.to_string());
    }
    result
}

/// 文本形态的多值字段（清理登记三栏）：按中英文逗号 / 分号 / 换行切。
pub fn split_text(text: &str) -> Vec<String> {
    text.replace(['\n', '\r', '，', ',', '；'], ";")
        .split(';')
        .map(|item| item.to_string())
        .collect()
}

/// 兼容 "A;B" 这种字符串写法（老配置 / 手改的 json）。
fn one_or_many<'de, D>(deserializer: D) -> Result<Vec<String>, D::Error>
where
    D: serde::Deserializer<'de>,
{
    let value = Option::<Value>::deserialize(deserializer)?;
    Ok(match value {
        None | Some(Value::Null) => Vec::new(),
        Some(Value::String(text)) => split_text(&text),
        Some(Value::Array(items)) => items
            .into_iter()
            .map(|item| match item {
                Value::String(text) => text,
                other => other.to_string(),
            })
            .collect(),
        Some(_) => Vec::new(),
    })
}

// ---------------- 任务 ----------------

#[derive(Debug, Clone, Deserialize)]
pub struct SubtaskSpec {
    #[serde(default)]
    pub id: String,
    #[serde(default)]
    pub name: String,
    #[serde(default = "default_true")]
    pub enabled: bool,
    #[serde(default)]
    pub kind: String,
    #[serde(default)]
    pub delay_seconds: i32,
    #[serde(default)]
    pub locator: String,
    #[serde(default)]
    pub profile_path: String,
    #[serde(default)]
    pub workspace_replay_digest: Option<String>,
    #[serde(default)]
    pub script_path: String,
    #[serde(default)]
    pub args: String,
}

impl SubtaskSpec {
    fn sanitize(&mut self) {
        self.delay_seconds = self.delay_seconds.clamp(0, 3600);
        self.id = self.id.trim().to_string();
        self.name = self.name.trim().to_string();
        self.kind = self.kind.trim().to_ascii_lowercase();
        if self.kind.is_empty() { self.kind = "gui_click".to_string(); }
        self.locator = self.locator.trim().to_ascii_lowercase();
        if self.locator.is_empty() { self.locator = "annotated".to_string(); }
        self.profile_path = self.profile_path.trim().to_string();
        self.script_path = self.script_path.trim().to_string();
    }
}

#[derive(Debug, Clone, Deserialize)]
pub struct TaskSpec {
    #[serde(default)]
    pub enabled: bool,
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub task_kind: String,
    #[serde(default)]
    pub wait_seconds: i32,
    #[serde(default)]
    pub wait_timing: String,
    #[serde(default)]
    pub post_task_action: String,
    #[serde(default)]
    pub script_path: String,
    #[serde(default)]
    pub script_project_id: Option<String>,
    #[serde(default)]
    pub order: i32,
    #[serde(default)]
    pub timeout_minutes: i32,
    #[serde(default)]
    pub timeout_action: String,
    #[serde(default)]
    pub use_args: bool,
    #[serde(default)]
    pub args: String,
    #[serde(default)]
    pub wait_mode: String,
    #[serde(default)]
    pub wait_process_name: String,
    #[serde(default)]
    pub workspace_monitor_keyword: Option<String>,
    #[serde(default)]
    pub workspace_monitor_path: Option<String>,
    #[serde(default)]
    pub workspace_cleanup_path: Option<String>,
    #[serde(default)]
    pub window_process_keyword: Option<String>,
    #[serde(default)]
    pub confirm_enter_delay_seconds: i32,
    #[serde(default)]
    pub concurrent_group: String,
    #[serde(default)]
    pub concurrent_policy: String,
    #[serde(default, deserialize_with = "one_or_many")]
    pub process_keywords: Vec<String>,
    #[serde(default, deserialize_with = "one_or_many")]
    pub window_keywords: Vec<String>,

    // 清理登记：三栏都允许分号分隔的多个名字（一个游戏常要连同平台进程一起收尾）
    #[serde(default)]
    pub launcher_process: String,
    #[serde(default)]
    pub main_process: String,
    #[serde(default)]
    pub game_process: String,
    #[serde(default)]
    pub close_game_on_script_exit: bool,

    // 外部日志（P3 的 logtail 用它；字段全有默认值，老配置缺键 = 功能关闭）
    #[serde(default)]
    pub external_log_enabled: bool,
    #[serde(default)]
    pub external_log_path: String,
    #[serde(default)]
    pub external_log_pattern: String,
    #[serde(default)]
    pub external_log_encoding: String,
    #[serde(default, deserialize_with = "one_or_many")]
    pub external_log_keywords: Vec<String>,
    #[serde(default = "default_true")]
    pub external_log_follow_tail: bool,
    #[serde(default)]
    pub external_log_view: String,
    #[serde(default)]
    pub external_log_recursive: bool,
    #[serde(default)]
    pub subtasks: Vec<SubtaskSpec>,
}

fn default_true() -> bool { true }

/// 旧版 MAS 兼容字段：只用于识别并拒绝旧任务，不再参与执行。
const LEGACY_MAS_FIELDS: [&str; 3] = ["mas_plugin", "mas_community_hash", "mas_profile_json"];

fn legacy_mas_field_present(value: &Value) -> bool {
    match value {
        Value::Null => false,
        Value::String(text) => !text.is_empty(),
        Value::Array(items) => !items.is_empty(),
        Value::Object(map) => !map.is_empty(),
        _ => true,
    }
}

/// 按 `plan` 的有效过滤语义检查原始 `command.tasks[]`：
/// 只有启用任务（收尾任务恒启用）带非空兼容字段时才触发拒绝；
/// 已停用的旧任务与普通任务一样被过滤，不阻断同批普通脚本。
/// 返回值仅为任务序号，不暴露字段正文。
pub fn legacy_mas_task_index(values: &[Value]) -> Option<usize> {
    values.iter().position(|value| {
        let Some(task) = value.as_object() else { return false; };
        let enabled = task.get("enabled").and_then(Value::as_bool).unwrap_or(false);
        let kind = task.get("task_kind").and_then(Value::as_str).unwrap_or("");
        let effective = enabled || task_kind::normalize(kind) == task_kind::FINISH;
        effective && LEGACY_MAS_FIELDS.iter().any(|field| {
            task.get(*field).is_some_and(legacy_mas_field_present)
        })
    })
}

/// `command.tasks[]` → 任务表。任一条解析失败就整批拒绝：半批任务比不跑更危险
/// （用户以为全跑了，实际只跑了一半，而且看不出来缺哪条）。
pub fn parse_tasks(values: &[Value]) -> Result<Vec<TaskSpec>, String> {
    if let Some(index) = legacy_mas_task_index(values) {
        return Err(format!("第 {} 条任务来自已移除的 MAS 功能，已拒绝整批指令", index + 1));
    }
    let mut result = Vec::with_capacity(values.len());
    for (index, value) in values.iter().enumerate() {
        let task: TaskSpec = serde_json::from_value(value.clone())
            .map_err(|error| format!("第 {} 条任务解析失败：kind={:?}", index + 1, error.classify()))?;
        result.push(task);
    }
    Ok(result)
}

impl TaskSpec {
    /// 与 `TaskConfig.Sanitize` 逐条对齐。
    pub fn sanitize(&mut self, fallback_order: i32) {
        self.task_kind = task_kind::normalize(&self.task_kind).to_string();

        // 收尾任务恒启用：配置里写着 enabled=false 也要收回来，否则就是
        // 「配置里写着跑完注销、实际没注销」这类静默回归。
        if self.is_finish() {
            self.enabled = true;
            self.subtasks.clear();
        } else {
            for step in &mut self.subtasks {
                step.sanitize();
            }
        }

        self.wait_seconds = self.wait_seconds.clamp(0, 3600);
        self.wait_timing = wait_timing::normalize(&self.wait_timing).to_string();
        self.post_task_action = finish_mode::normalize(&self.post_task_action).to_string();
        self.timeout_action = timeout_action::normalize(&self.timeout_action).to_string();
        self.wait_mode = wait_mode::normalize(&self.wait_mode).to_string();
        self.concurrent_policy = concurrent_policy::normalize(&self.concurrent_policy).to_string();
        self.timeout_minutes = self.timeout_minutes.max(0);
        self.confirm_enter_delay_seconds = self.confirm_enter_delay_seconds.max(0);
        self.order = if self.order == 0 { fallback_order.max(1) } else { self.order.max(1) };
        self.concurrent_group = self.concurrent_group.trim().to_string();
        self.process_keywords = normalize_keywords(&self.process_keywords);
        self.window_keywords = normalize_keywords(&self.window_keywords);
        // 清理登记三栏是分号分隔的文本（不是数组），规整后写回文本形态。
        self.launcher_process = normalize_keywords(&split_text(&self.launcher_process)).join("; ");
        self.main_process = normalize_keywords(&split_text(&self.main_process)).join("; ");
        self.game_process = normalize_keywords(&split_text(&self.game_process)).join("; ");
        self.external_log_path = self.external_log_path.trim().to_string();
        self.external_log_keywords = normalize_keywords(&self.external_log_keywords);
    }

    pub fn is_finish(&self) -> bool { task_kind::normalize(&self.task_kind) == task_kind::FINISH }
    pub fn is_wait(&self) -> bool { task_kind::normalize(&self.task_kind) == task_kind::WAIT }
    pub fn is_script(&self) -> bool { task_kind::normalize(&self.task_kind) == task_kind::SCRIPT }

    pub fn uses_script_exit_cleanup(&self) -> bool {
        self.close_game_on_script_exit && wait_mode::normalize(&self.wait_mode) == wait_mode::DIRECT_PROCESS
    }

    pub fn uses_ok_window_monitor(&self) -> bool {
        wait_mode::normalize(&self.wait_mode) == wait_mode::WINDOW_TITLE
            && self.window_process_keyword.as_deref().is_some_and(|item| item.trim().eq_ignore_ascii_case("ok"))
    }

    /// 显示名：空名字按类型回落。**返回原值（不 Trim）** —— 与 `TaskConfig.DisplayName` 一致。
    pub fn display_name(&self) -> String {
        if !self.name.trim().is_empty() {
            return self.name.clone();
        }
        if self.is_finish() {
            "收尾".to_string()
        } else if self.is_wait() {
            "等待".to_string()
        } else {
            format!("任务{}", self.order)
        }
    }

    pub fn timeout_seconds(&self) -> i32 { self.timeout_minutes.max(0) * 60 }

    pub fn is_before_connect(&self) -> bool {
        wait_timing::normalize(&self.wait_timing) == wait_timing::BEFORE_CONNECT
    }
}

/// 指令 → 实际要跑的队列：逐条 sanitize、只留启用、收尾恒排最后。
///
/// 排序口径与 `ScriptRunner.RunCore` 一致（收尾在后，其余按 order）。用**稳定排序**：
/// order 相等是脏配置，保序至少可预测，C# 的 `List.Sort` 在这种输入下顺序不定。
pub fn plan(mut tasks: Vec<TaskSpec>) -> Vec<TaskSpec> {
    for (index, task) in tasks.iter_mut().enumerate() {
        task.sanitize(index as i32 + 1);
    }

    let mut enabled: Vec<TaskSpec> = tasks.into_iter().filter(|task| task.enabled).collect();
    enabled.sort_by_key(|task| (if task.is_finish() { 1 } else { 0 }, task.order));
    enabled
}

#[cfg(test)]
mod tests {
    use super::*;

    fn spec(json: &str) -> TaskSpec {
        serde_json::from_str(json).expect("任务解析失败")
    }

    #[test]
    fn unknown_fields_are_ignored() {
        // 任务表将来会加列，旧代理不能因此拒收整批指令。
        let task = spec(r#"{"name":"甲","task_kind":"script","future_column":123}"#);
        assert_eq!(task.name, "甲");
    }

    #[test]
    fn missing_fields_fall_back_to_defaults() {
        let mut task = spec("{}");
        task.sanitize(3);
        assert!(!task.enabled);
        assert_eq!(task.task_kind, task_kind::SCRIPT);
        assert_eq!(task.wait_mode, wait_mode::DIRECT_PROCESS);
        assert_eq!(task.timeout_action, timeout_action::KILL_AND_CONTINUE);
        assert_eq!(task.concurrent_policy, concurrent_policy::WAIT_ALL);
        assert_eq!(task.order, 3, "order 为 0 时取序号回落值");
        assert_eq!(task.display_name(), "任务3");
        assert!(task.subtasks.is_empty());
    }

    #[test]
    fn reads_and_normalizes_subtasks_in_list_order() {
        let mut task = spec(r#"{"subtasks":[
            {"id":" s1 ","name":" 点运行 ","delay_seconds":4000,"locator":" TEMPLATE ","profile_path":" run.json "},
            {"kind":" SCRIPT ","enabled":false,"delay_seconds":-1,"script_path":" a.cmd ","args":"--test"}
        ]}"#);
        task.sanitize(1);
        let first = &task.subtasks[0];
        assert_eq!((&*first.id, &*first.name, first.enabled), ("s1", "点运行", true));
        assert_eq!((&*first.kind, first.delay_seconds, &*first.locator, &*first.profile_path),
                   ("gui_click", 3600, "template", "run.json"));
        let second = &task.subtasks[1];
        assert_eq!((&*second.kind, second.delay_seconds, second.enabled, &*second.script_path, &*second.args),
                   ("script", 0, false, "a.cmd", "--test"));
        task.task_kind = "finish".to_string();
        task.sanitize(1);
        assert!(task.subtasks.is_empty());
    }

    #[test]
    fn keywords_accept_both_shapes() {
        let task = spec(r#"{"process_keywords":["A.exe","a.EXE"," B "],
                            "window_keywords":"原神,崩铁；绝区零"}"#);
        let mut task = task;
        task.sanitize(1);
        assert_eq!(task.process_keywords, vec!["A.exe", "B"]);
        assert_eq!(task.window_keywords, vec!["原神", "崩铁", "绝区零"]);
    }

    #[test]
    fn finish_task_is_always_enabled_and_last() {
        let tasks = vec![
            spec(r#"{"name":"收尾","task_kind":"finish","enabled":false,"order":1,"post_task_action":"disconnect"}"#),
            spec(r#"{"name":"甲","task_kind":"script","enabled":true,"order":2}"#),
            spec(r#"{"name":"乙","task_kind":"script","enabled":true,"order":3}"#),
            spec(r#"{"name":"关掉的","task_kind":"script","enabled":false,"order":4}"#),
        ];

        let planned = plan(tasks);
        let names: Vec<&str> = planned.iter().map(|task| task.name.as_str()).collect();
        assert_eq!(names, vec!["甲", "乙", "收尾"], "收尾必须被收回启用并排到最后");
    }

    #[test]
    fn display_name_falls_back_by_kind() {
        assert_eq!(spec(r#"{"task_kind":"finish"}"#).display_name(), "收尾");
        assert_eq!(spec(r#"{"task_kind":"wait"}"#).display_name(), "等待");
        assert_eq!(spec(r#"{"name":"  ","task_kind":"script","order":7}"#).display_name(), "任务7");
        assert_eq!(spec(r#"{"name":" 带空格 "}"#).display_name(), " 带空格 ", "不 Trim");
    }

    #[test]
    fn bad_task_rejects_whole_batch() {
        let values = vec![
            serde_json::json!({"name": "甲"}),
            serde_json::json!({"name": "乙", "order": "不是数字"}),
        ];
        let error = parse_tasks(&values).expect_err("类型错误必须整批拒绝");
        assert!(error.contains("第 2 条"), "错误信息要点出是第几条：{error}");
    }

    #[test]
    fn each_non_empty_legacy_mas_field_rejects_enabled_task_without_logging_payload() {
        for field in LEGACY_MAS_FIELDS {
            let text = format!(
                r#"{{"name":"旧任务","enabled":true,"task_kind":"script","{field}":"synthetic-private-value"}}"#
            );
            let value: Value = serde_json::from_str(&text).unwrap();
            assert_eq!(legacy_mas_task_index(&[value.clone()]), Some(0), "{field} 必须识别");
            let error = parse_tasks(&[value]).expect_err("非空旧字段必须整批拒绝");
            assert!(error.contains("第 1 条"), "{field} 错误信息应指出任务序号：{error}");
            assert!(!error.contains("synthetic-private-value"), "{field} 错误信息不得包含正文：{error}");
        }
    }

    #[test]
    fn legacy_mas_guard_rejects_non_string_non_empty_values() {
        let value = serde_json::json!({
            "name": "旧任务", "enabled": true, "task_kind": "script",
            "mas_profile_json": {"cipher": "synthetic"}
        });
        assert_eq!(legacy_mas_task_index(&[value.clone()]), Some(0));
        assert!(parse_tasks(&[value]).is_err());
    }

    #[test]
    fn empty_legacy_mas_fields_do_not_reject_normal_script() {
        let value = serde_json::json!({
            "name": "普通脚本", "enabled": true, "task_kind": "script",
            "script_path": "run.cmd",
            "mas_plugin": "", "mas_community_hash": null, "mas_profile_json": ""
        });
        assert_eq!(legacy_mas_task_index(&[value.clone()]), None);
        assert!(parse_tasks(&[value]).is_ok());
    }

    #[test]
    fn whitespace_only_legacy_mas_fields_remain_non_empty() {
        for field in LEGACY_MAS_FIELDS {
            let mut task = serde_json::Map::new();
            task.insert("name".to_string(), serde_json::json!("旧任务"));
            task.insert("enabled".to_string(), serde_json::json!(true));
            task.insert("task_kind".to_string(), serde_json::json!("script"));
            task.insert("script_path".to_string(), serde_json::json!("old.cmd"));
            task.insert(field.to_string(), serde_json::json!("   "));
            let value = Value::Object(task);
            assert_eq!(legacy_mas_task_index(&[value.clone()]), Some(0), "{field} 原值不得裁剪");
            assert!(parse_tasks(&[value]).is_err(), "{field} 空白原值也必须拒绝");
        }
    }

    #[test]
    fn enabled_legacy_mas_task_rejects_whole_batch() {
        let values = vec![
            serde_json::json!({
                "name": "旧任务", "enabled": true, "task_kind": "script",
                "mas_plugin": "auto-mas-bettergi-adapter", "script_path": "old.cmd"
            }),
            serde_json::json!({
                "name": "普通任务", "enabled": true, "task_kind": "script", "script_path": "run.cmd"
            }),
        ];
        assert_eq!(legacy_mas_task_index(&values), Some(0));
        assert!(parse_tasks(&values).is_err(), "启用旧任务必须整批拒绝，不能只跳过旧任务");
    }

    #[test]
    fn disabled_legacy_mas_task_does_not_block_normal_script_in_same_batch() {
        let values = vec![
            serde_json::json!({
                "name": "已停用旧任务", "enabled": false, "task_kind": "script",
                "mas_plugin": "auto-mas-bettergi-adapter", "script_path": "old.cmd"
            }),
            serde_json::json!({
                "name": "普通任务", "enabled": true, "task_kind": "script", "script_path": "run.cmd"
            }),
        ];
        assert_eq!(legacy_mas_task_index(&values), None);
        let planned = plan(parse_tasks(&values).expect("停用旧任务不应阻断整批解析"));
        let names: Vec<&str> = planned.iter().map(|task| task.name.as_str()).collect();
        assert_eq!(names, vec!["普通任务"]);
    }

    #[test]
    fn legacy_mas_guard_uses_compat_fields_not_script_path_or_task_name() {
        let normal = serde_json::json!({
            "name": "普通 AUTO-MAS 脚本", "enabled": true, "task_kind": "script",
            "script_path": r"C:\Tools\AUTO-MAS.exe"
        });
        assert!(parse_tasks(&[normal]).is_ok(), "普通脚本不能按名称或路径猜测为旧任务");

        let local_bound = serde_json::json!({
            "name": "旧本机绑定任务", "enabled": true, "task_kind": "script",
            "script_path": r"C:\Tools\AUTO-MAS.exe", "mas_plugin": "auto-mas-bettergi-adapter"
        });
        assert!(parse_tasks(&[local_bound]).is_err(), "旧本机绑定任务必须按兼容字段拒绝");
    }

    #[test]
    fn finish_task_is_always_effective_and_rejects_legacy_mas_fields() {
        let value = serde_json::json!({
            "name": "收尾", "enabled": false, "task_kind": "finish", "mas_plugin": "x"
        });
        assert_eq!(legacy_mas_task_index(&[value.clone()]), Some(0));
        assert!(parse_tasks(&[value]).is_err());
    }

    #[test]
    fn legacy_mas_command_payload_shape_is_detected_after_frame_parse() {
        let line = r#"{"type":"command","id":"c1","tasks":[{"name":"旧 MAS","enabled":true,"task_kind":"script","mas_plugin":"auto-mas-bettergi-adapter","mas_community_hash":"hash","mas_profile_json":"secret-ciphertext","script_path":"C:\\Tools\\run.cmd"}]}"#;
        let tasks = match crate::proto::parse_line(line).expect("command 帧解析失败") {
            crate::proto::Frame::Command { tasks, .. } => tasks,
            other => panic!("不是 command 帧：{other:?}"),
        };
        assert_eq!(legacy_mas_task_index(&tasks), Some(0));
        let error = parse_tasks(&tasks).expect_err("旧 MAS 命令必须整批拒绝");
        assert!(error.contains("第 1 条"));
        assert!(!error.contains("secret-ciphertext"));
        assert!(!error.contains("auto-mas-bettergi-adapter"));
    }

    #[test]
    fn golden_fixtures_parse() {
        let dir = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../tests/fixtures/agent");
        for name in ["command-minimal.ndjson", "command-wait.ndjson", "command-finish.ndjson", "command-concurrent.ndjson"] {
            let text = std::fs::read_to_string(dir.join(name)).expect("样本读不到");
            let frame = crate::proto::parse_line(text.trim()).expect("样本解析失败");
            let tasks = match frame {
                crate::proto::Frame::Command { tasks, .. } => tasks,
                other => panic!("{name} 不是 command 帧：{other:?}"),
            };
            let parsed = parse_tasks(&tasks).expect("任务解析失败");
            assert_eq!(parsed.len(), tasks.len(), "{name} 任务条数不一致");
            assert!(!plan(parsed).is_empty(), "{name} 规划后为空");
        }
    }
}
