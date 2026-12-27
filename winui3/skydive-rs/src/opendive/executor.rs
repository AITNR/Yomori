// Adapted from MARYCOMPLEX/OpenDive @ ce92d3455ad58a07003ce7226f57e3b81c0dd61d (MIT)
// Copyright (c) 2026 MARYCOMPLEX. See third_party/opendive/{LICENSE,NOTICE}.
//! Port of input/executor.rs and the named-key aliases of input/keymap.rs.
//! No device APIs here. A normalized operation is a request, not authority to inject it.
use super::protocol::{CommandResult, build_command_results_json};
use serde_json::{Value, json};

pub use crate::input_commands::{kind, normalize};

// A local group is acknowledged exactly once, in original order. No service-supplied output
// is echoed: inspect output is reconstructed from six checked numeric observations.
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
            let evidence = row.get("frame");
            if row["id"].as_str()? != id
                || row.as_object()?.len() != if evidence.is_some() { 4 } else { 3 }
            {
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
            if evidence.is_some() && (!success || k != "inspect") {
                return None;
            }
            let output = match (success, k.as_str()) {
                (true, "inspect") if evidence.is_some() => {
                    let fields = evidence?.as_array()?;
                    if fields.len() != 6 {
                        return None;
                    }
                    let n = |i: usize| fields[i].as_i64();
                    let (seq, cap, push, w, h, wait) = (n(0)?, n(1)?, n(2)?, n(3)?, n(4)?, n(5)?);
                    if seq <= 0
                        || cap < super::protocol::NTP_UNIX_OFFSET_MS
                        || push < cap
                        || push > time
                        || time - cap > 2500
                        || !(64..=1280).contains(&w)
                        || !(64..=1280).contains(&h)
                        || !(0..=2000).contains(&wait)
                    {
                        return None;
                    }
                    Some(
                        json!({"fence_rel_ms":wait,"fence_seq":seq,"capture_seq":seq,"capture_ntp_ms":cap,
                        "push_ntp_ms":push,"push_rel_ms":wait,"frame_size":[w,h],"timed_out":false,
                        "fence_valid":true,"simulated":false,"decode_verified":false}),
                    )
                }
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

#[test]
fn inspect_output_is_local_bounded_and_not_decoder_proof() {
    let p = Pending {
        group: 1,
        seq: 0,
        entries: vec![("a".into(), "inspect".into())],
    };
    let mut packet = json!({"v":1,"group":1,"seq":0,"results":[{"id":"a","s":"succeeded","t":3900000000200i64,
        "frame":[4,3900000000100i64,3900000000190i64,1280,720,190]}]});
    let out = p.complete(packet.to_string().as_bytes()).unwrap();
    let v: Value = serde_json::from_str(&out).unwrap();
    assert_eq!(v["results"][0]["output"]["decode_verified"], false);
    packet["results"][0]["frame"][2] = json!(3900000000000i64);
    assert!(p.complete(packet.to_string().as_bytes()).is_none());
}
