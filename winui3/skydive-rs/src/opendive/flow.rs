//! Private, numeric-only, per-peer observations. No service IDs, payloads or media.
use super::super::rtc::RtcStats;
use serde_json::Value;

#[derive(Default)]
pub(super) struct Flow {
    pub bootstrap: bool,
    pub pushed: u32,
    pub idrs: u32,
    pub requests: u32,
    pub inspect: u32,
    pub appended: u32,
    pub accepted: u32,
    pub telemetry: u32,
    pub commands: u32,
    pub updates: u32,
    pub ready: u32,
    pub results: u32,
    pub serial: u32,
    pub failures: u32,
}
impl Flow {
    pub fn observe(&mut self, msg: &Value) {
        if msg.get("error").is_some_and(|e| !e.is_null()) {
            self.failures = self.failures.saturating_add(1);
            return;
        }
        let counter = match msg["type"].as_str() {
            Some("input.accepted") => &mut self.accepted,
            Some("telemetry.frame") => &mut self.telemetry,
            Some("computer.inspect.started") => &mut self.inspect,
            Some("computer.commands") => {
                let n = msg["updates"]
                    .as_array()
                    .map_or(0, |rows| rows.len().min(64));
                self.updates = self.updates.saturating_add(n as u32);
                &mut self.commands
            }
            _ => return,
        };
        *counter = counter.saturating_add(1);
    }
    pub fn packet(&mut self, stats: RtcStats, dc: bool, pc: bool, now: u64) -> [u8; 80] {
        self.serial = self.serial.saturating_add(1);
        let flags = self.bootstrap as u32
            | ((dc as u32) << 1)
            | ((pc as u32) << 2)
            | ((stats.reset as u32) << 3);
        let cap = |n: u64| n.min(i32::MAX as u64) as u32;
        let age = if stats.generation == 0 {
            0
        } else {
            cap(now.saturating_sub(stats.sampled_at))
        };
        let values = [
            1,
            self.serial,
            flags,
            stats.generation,
            age,
            cap(stats.frames_sent),
            cap(stats.packets_sent),
            cap(stats.bytes_sent / 1024),
            self.pushed,
            self.idrs,
            self.requests,
            self.inspect,
            self.appended,
            self.accepted,
            self.telemetry,
            self.commands,
            self.updates,
            self.ready,
            self.results,
            self.failures,
        ];
        let mut data = [0u8; 80];
        for (dst, value) in data.chunks_exact_mut(4).zip(values) {
            dst.copy_from_slice(&value.min(i32::MAX as u32).to_le_bytes());
        }
        data
    }
}
#[test]
fn flow_observations_separate_telemetry_fragments_and_results() {
    let mut flow = Flow::default();
    for line in [
        r#"{"type":"input.accepted"}"#,
        r#"{"type":"telemetry.frame"}"#,
        r#"{"type":"computer.commands","updates":[{},{}]}"#,
        r#"{"type":"telemetry.frame","error":1}"#,
    ] {
        flow.observe(&serde_json::from_str(line).unwrap());
    }
    let data = flow.packet(
        RtcStats {
            generation: 1,
            sampled_at: 5,
            frames_sent: 2,
            ..Default::default()
        },
        true,
        true,
        10,
    );
    let values: Vec<_> = data
        .chunks_exact(4)
        .map(|v| u32::from_le_bytes(v.try_into().unwrap()))
        .collect();
    assert_eq!(
        values,
        [1, 1, 6, 1, 5, 2, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 2, 0, 0, 1]
    );
}
