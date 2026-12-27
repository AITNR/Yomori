// MARYCOMPLEX/OpenDive @ ce92d3455ad58a07003ce7226f57e3b81c0dd61d (MIT)
// Copyright (c) 2026 MARYCOMPLEX. See third_party/opendive/{LICENSE,NOTICE}.
//! Skydive `computer.commands` streaming protocol accumulator & NTP result builder.

use serde_json::{Value, json};
use std::collections::HashMap;
use std::time::{SystemTime, UNIX_EPOCH};
use uuid::Uuid;

pub const NTP_UNIX_OFFSET_MS: i64 = 2_208_988_800_000;

pub fn now_ntp_ms() -> i64 {
    let unix_ms = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0);
    unix_ms + NTP_UNIX_OFFSET_MS
}

#[derive(Clone, Debug)]
pub struct ReadyCommand {
    pub batch_seq: i64,
    pub command_id: String,
    pub command: Value,
}

#[derive(Debug)]
pub struct ExecOutcome {
    pub status: &'static str, // "succeeded" | "failed" | "skipped" | "interrupted"
    pub summary: String,
    pub finish: bool,
    pub ui_note: Option<String>,
    pub code: Option<&'static str>,
    pub output: Option<Value>,
}

impl ExecOutcome {
    pub fn ok(summary: String) -> Self {
        Self {
            status: "succeeded",
            summary,
            finish: false,
            ui_note: None,
            code: None,
            output: None,
        }
    }

    pub fn failed(summary: String, code: &'static str) -> Self {
        Self {
            status: "failed",
            summary,
            finish: false,
            ui_note: None,
            code: Some(code),
            output: None,
        }
    }
}

#[derive(Clone, Debug)]
pub struct CommandResult {
    pub command_id: String,
    pub status: &'static str,
    pub timestamp: Option<i64>,
    pub code: Option<&'static str>,
    pub output: Option<Value>,
}

/// Reassembles streamed `computer.commands` updates (`begin` -> `delta` -> `ready` | `cancelled`).
#[derive(Default)]
pub struct CommandAccumulator {
    drafts: HashMap<String, Value>,
}

impl CommandAccumulator {
    pub fn discard(&mut self, id: &str) {
        self.drafts.remove(id);
    }

    pub fn draft(&self, id: &str) -> Option<&Value> {
        self.drafts.get(id)
    }

    pub fn ingest(&mut self, msg: &Value) -> Vec<ReadyCommand> {
        let batch_seq = msg.get("batch_seq").and_then(|v| v.as_i64()).unwrap_or(0);
        let mut out = Vec::new();
        let Some(updates) = msg.get("updates").and_then(|u| u.as_array()) else {
            return out;
        };
        for u in updates {
            let op = u.get("op").and_then(|v| v.as_str()).unwrap_or("");
            let Some(cid) = u
                .get("command_id")
                .and_then(|v| v.as_str())
                .filter(|s| !s.is_empty())
                .map(|s| s.to_string())
            else {
                continue;
            };
            match op {
                "begin" => {
                    if let Some(cmd) = u.get("command").or_else(|| u.get("preview")) {
                        self.drafts.insert(cid, cmd.clone());
                    } else if let Some(kind) = u.get("command_type").and_then(Value::as_str) {
                        self.drafts.insert(cid, json!({"type":kind}));
                    }
                }
                "delta" => {
                    if let Some(draft) = self.drafts.get_mut(&cid) {
                        if let (Some(field), Some(append), Some(obj)) = (
                            u.get("field").and_then(Value::as_str),
                            u.get("append"),
                            draft.as_object_mut(),
                        ) {
                            if let Some(s) = append.as_str() {
                                if let Value::String(text) =
                                    obj.entry(field).or_insert_with(|| json!(""))
                                {
                                    text.push_str(s);
                                }
                            } else if let Some(items) = append.as_array() {
                                if let Value::Array(dest) =
                                    obj.entry(field).or_insert_with(|| json!([]))
                                {
                                    dest.extend(items.iter().cloned());
                                }
                            }
                        }
                    }
                }
                "cancelled" | "cancel" => {
                    self.drafts.remove(&cid);
                }
                "ready" => {
                    let cmd_opt = u
                        .get("command")
                        .cloned()
                        .or_else(|| self.drafts.remove(&cid));
                    if let Some(command) = cmd_opt {
                        self.drafts.remove(&cid);
                        out.push(ReadyCommand {
                            batch_seq,
                            command_id: cid,
                            command,
                        });
                    }
                }
                _ => {}
            }
        }
        out
    }
}

pub fn build_command_results_json(results: &[CommandResult]) -> String {
    let items: Vec<Value> = results
        .iter()
        .map(|r| {
            let mut obj = serde_json::Map::new();
            obj.insert("command_id".to_string(), json!(r.command_id));
            obj.insert("status".to_string(), json!(r.status));
            // Verified against Skydive.exe (SkydiveAppSession.swift):
            // `timestamp` is emitted on succeeded results; `code` on failed; `output` when present
            // (e.g. confirm -> {"review": "elapsed"}, canvas.list -> {"canvases": []}).
            if r.status == "succeeded" {
                if let Some(ts) = r.timestamp {
                    obj.insert("timestamp".to_string(), json!(ts));
                }
            }
            if let Some(code) = r.code {
                obj.insert("code".to_string(), json!(code));
            }
            if let Some(ref output) = r.output {
                obj.insert("output".to_string(), output.clone());
            }
            Value::Object(obj)
        })
        .collect();
    json!({
        "type": "computer.command.results",
        "event_id": format!("evt_{}", &Uuid::new_v4().simple().to_string()[..12]),
        "results": items,
    })
    .to_string()
}

pub fn resolve_coord(v: Option<&Value>, current: i32) -> i32 {
    match v {
        Some(Value::Object(map)) => {
            if let Some(abs) = map.get("absolute").and_then(|x| x.as_f64()) {
                abs.round() as i32
            } else if let Some(rel) = map.get("relative").and_then(|x| x.as_f64()) {
                current + rel.round() as i32
            } else {
                current
            }
        }
        Some(x) => x.as_f64().map(|f| f.round() as i32).unwrap_or(current),
        None => current,
    }
}

pub fn parse_point(v: &Value) -> Option<(i32, i32)> {
    if let Some(s) = v.as_str() {
        let mut it = s.split(',');
        let x = it.next()?.trim().parse::<f64>().ok()?.round() as i32;
        let y = it.next()?.trim().parse::<f64>().ok()?.round() as i32;
        return Some((x, y));
    }
    if let Some(obj) = v.as_object() {
        let x = resolve_coord(obj.get("x"), 0);
        let y = resolve_coord(obj.get("y"), 0);
        return Some((x, y));
    }
    None
}

pub fn read_i32_any(cmd: &Value, keys: &[&str]) -> Option<i32> {
    for k in keys {
        if let Some(n) = cmd.get(*k).and_then(|v| v.as_f64()) {
            return Some(n.round() as i32);
        }
    }
    None
}

pub fn extract_str_list(v: Option<&Value>) -> Vec<String> {
    match v {
        Some(Value::Array(arr)) => arr
            .iter()
            .filter_map(|x| x.as_str().map(|s| s.to_string()))
            .collect(),
        _ => Vec::new(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_command_accumulator_stream_and_cancel() {
        let mut acc = CommandAccumulator::default();
        let begin = json!({
            "batch_seq": 7,
            "updates": [
                {"op": "begin", "command_id": "c1", "command": {"type": "computer.text", "text": "SKY-"}},
                {"op": "begin", "command_id": "c2", "command": {"type": "computer.click"}}
            ]
        });
        assert!(acc.ingest(&begin).is_empty());

        let delta = json!({
            "batch_seq": 7,
            "updates": [
                {"op": "delta", "command_id": "c1", "field": "text", "append": "3628"},
                {"op": "cancelled", "command_id": "c2"}
            ]
        });
        assert!(acc.ingest(&delta).is_empty());

        let ready = json!({
            "batch_seq": 7,
            "updates": [
                {"op": "ready", "command_id": "c1"},
                {"op": "ready", "command_id": "c2"}
            ]
        });
        let out = acc.ingest(&ready);
        assert_eq!(out.len(), 1);
        assert_eq!(out[0].command_id, "c1");
        assert_eq!(out[0].command["text"], "SKY-3628");
    }

    #[test]
    fn test_results_json_shape() {
        let s = build_command_results_json(&[
            CommandResult {
                command_id: "cmd_1".to_string(),
                status: "succeeded",
                timestamp: Some(4006638604968),
                code: None,
                output: None,
            },
            CommandResult {
                command_id: "cmd_confirm".to_string(),
                status: "succeeded",
                timestamp: Some(4006638605100),
                code: None,
                output: Some(json!({ "review": "elapsed" })),
            },
            CommandResult {
                command_id: "cmd_fail".to_string(),
                status: "failed",
                timestamp: Some(4006638605200), // must be omitted when status != succeeded
                code: Some("execution_failed"),
                output: None,
            },
            CommandResult {
                command_id: "cmd_skip".to_string(),
                status: "skipped",
                timestamp: None,
                code: None,
                output: None,
            },
        ]);
        let v: Value = serde_json::from_str(&s).unwrap();
        assert_eq!(v["type"], "computer.command.results");
        assert_eq!(v["results"][0]["command_id"], "cmd_1");
        assert_eq!(v["results"][0]["status"], "succeeded");
        assert_eq!(v["results"][0]["timestamp"], 4006638604968i64);
        assert!(v["results"][0].get("output").is_none());

        assert_eq!(v["results"][1]["output"]["review"], "elapsed");

        assert_eq!(v["results"][2]["status"], "failed");
        assert_eq!(v["results"][2]["code"], "execution_failed");
        assert!(v["results"][2].get("timestamp").is_none());

        assert_eq!(v["results"][3]["status"], "skipped");
        assert!(v["results"][3].get("timestamp").is_none());
    }
}
