// Adapted from MARYCOMPLEX/OpenDive @ a5ab2084ee5e2ef029bcac5bb662a683be9431a6 (MIT)
// Copyright (c) 2026 MARYCOMPLEX. See third_party/opendive/{LICENSE,NOTICE}.
//! Native command outcomes. Desktop input remains in the verified session agent.
use super::protocol::{CommandResult, build_command_results_json, now_ntp_ms};
use serde_json::{Value, json};

pub fn result(id: String, ok: bool, output: Option<Value>) -> String {
    build_command_results_json(&[CommandResult {
        command_id: id,
        status: if ok { "succeeded" } else { "failed" },
        timestamp: ok.then(now_ntp_ms),
        code: (!ok).then_some("execution_failed"),
        output,
    }])
}

pub fn complete(data: &[u8]) -> Option<String> {
    let value: Value = serde_json::from_slice(data).ok()?;
    if value["type"] != "computer.command.results" || value["results"].as_array()?.len() != 1 {
        return None;
    }
    let item = &value["results"][0];
    let ok = match item["status"].as_str()? {
        "succeeded" => true,
        "failed" => false,
        _ => return None,
    };
    let output = match item.get("output") {
        None => None,
        Some(o) if ok && (o == &json!({"review":"elapsed"}) || o == &json!({"canvases":[]})) => {
            Some(o.clone())
        }
        _ => return None,
    };
    Some(result(item["command_id"].as_str()?.to_owned(), ok, output))
}
