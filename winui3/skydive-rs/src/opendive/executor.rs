// Adapted from MARYCOMPLEX/OpenDive @ a5ab2084ee5e2ef029bcac5bb662a683be9431a6 (MIT)
// Copyright (c) 2026 MARYCOMPLEX. See third_party/opendive/{LICENSE,NOTICE}.
//! Port of input/executor.rs and the named-key aliases of input/keymap.rs.
//! No device APIs here. A normalized operation is a request, not authority to inject it.
use super::protocol::{CommandResult, build_command_results_json};
use serde_json::{Value, json};

pub use crate::input_commands::{kind, normalize};

// A local group is acknowledged exactly once, in original order. No service-supplied output
// is echoed: the two allowed success payloads are generated from the original command kind.
pub struct Pending {
    pub group: u64,
    pub seq: u64,
    pub entries: Vec<(String, String)>,
}
impl Pending {
    pub fn complete(&self, data: &[u8]) -> Option<String> {
        let v = super::wire::unique(data)?;
        if v.as_object()?.len() != 4
            || v["v"] != 1
            || v["group"] != self.group
            || v["seq"] != self.seq
        {
            return None;
        }
        let rows = v["results"].as_array()?;
        if rows.len() != self.entries.len() {
            return None;
        }
        let mut results = Vec::new();
        let mut aborted = false;
        for ((id, k), row) in self.entries.iter().zip(rows) {
            if row["id"].as_str()? != id || row.as_object()?.len() != 3 {
                return None;
            }
            let status = match row["s"].as_str()? {
                "skipped" => "skipped",
                "succeeded" if !aborted => "succeeded",
                "failed" if !aborted => "failed",
                "interrupted" if !aborted => "interrupted",
                _ => return None,
            };
            let success = status == "succeeded";
            let time = row["t"].as_i64()?;
            if (success && time < super::protocol::NTP_UNIX_OFFSET_MS) || (!success && time != 0) {
                return None;
            }
            let output = match (success, k.as_str()) {
                (true, "confirm") => Some(json!({"review":"elapsed"})),
                (true, "canvas.list") => Some(json!({"canvases":[]})),
                _ => None,
            };
            aborted |= matches!(status, "failed" | "interrupted")
                || (success && matches!(k.as_str(), "task.finish" | "done"));
            results.push(CommandResult {
                command_id: id.clone(),
                status,
                timestamp: success.then_some(time),
                code: (status == "failed").then_some("execution_failed"),
                output,
            });
        }
        Some(build_command_results_json(&results))
    }
}
