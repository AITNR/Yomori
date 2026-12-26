//! Per-run capability, never a general process-control API. Tokens never leave the authenticated connection in logs.
use serde::{Deserialize, Serialize};
use std::time::{Duration, Instant};
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(deny_unknown_fields)]
pub struct Guard {
    pub index: i32,
    pub seconds: i32,
}
pub fn threshold(guards: &[Guard], index: i32, eligible: bool) -> Option<u64> {
    let mut matching = guards.iter().filter(|g| g.index == index);
    let s = matching.next()?.seconds;
    (eligible && matching.next().is_none() && (60..=3600).contains(&s)).then_some(s as u64)
}
pub fn token() -> String {
    // Same platform RNG used for this already authenticated local session; no caller-selected identifiers.
    crate::secret::base64_encode(&crate::secret::random_bytes(24))
}
#[derive(Clone, Debug, PartialEq)]
pub struct Request {
    pub id: String,
    pub attempt: String,
    pub ticket: String,
    pub index: i32,
    pub observed: u64,
    pub stable: u8,
}
#[derive(Default)]
pub struct Attempt {
    pub index: i32,
    pub total: i32,
    pub id: String,
    pub seconds: u64,
    pub ready: bool,
    pub eligible: bool,
    pub consumed: bool,
    ticket: Option<(String, Instant)>,
    pub request: Option<Request>,
}
impl Attempt {
    pub fn begin(index: i32, total: i32, seconds: u64) -> Self {
        Self {
            index,
            total,
            seconds,
            id: if seconds == 0 { String::new() } else { token() },
            ..Default::default()
        }
    }
    pub fn state(&self) -> &'static str {
        if self.consumed {
            "accepted"
        } else if self.request.is_some() {
            "pending"
        } else if !self.ready {
            "starting"
        } else if self.eligible {
            "ready"
        } else {
            "not_eligible"
        }
    }
    pub fn invalidate(&mut self) {
        self.ticket = None;
        if !self.consumed {
            self.request = None;
        }
    }
    pub fn query(
        &mut self,
        cmd: &str,
        index: i32,
        attempt: Option<&str>,
        current: bool,
    ) -> Option<String> {
        if self.index != index || !current {
            return None;
        }
        let mut result = serde_json::json!({"id":cmd,"index":index,"total":self.total,"attemptId":self.id,"state":self.state(),
            "requestId":self.request.as_ref().map(|r|r.id.as_str()).unwrap_or("")});
        if let Some(expected) = attempt {
            if expected != self.id || self.state() != "ready" {
                return None;
            }
            let ticket = token();
            self.ticket = Some((ticket.clone(), Instant::now() + Duration::from_secs(3)));
            result["ticket"] = ticket.into();
        }
        Some(result.to_string())
    }
    pub fn enqueue(&mut self, r: Request, now: Instant) -> &'static str {
        if r.index != self.index
            || r.attempt != self.id
            || r.id.len() != 32
            || !r.id.bytes().all(|b| b.is_ascii_hexdigit())
        {
            return "stale";
        }
        if let Some(prev) = &self.request {
            return if prev == &r { self.state() } else { "stale" };
        }
        if !self.ready || !self.eligible || self.consumed {
            return "not_eligible";
        }
        if !(12..=16).contains(&r.stable) || r.observed < self.seconds * 1000 {
            return "not_eligible";
        }
        if !self
            .ticket
            .as_ref()
            .is_some_and(|(t, expires)| *t == r.ticket && now < *expires)
        {
            return "stale";
        }
        self.request = Some(r);
        "pending"
    }
    pub fn claim(&mut self, elapsed: Duration) -> bool {
        if self.consumed || self.request.is_none() {
            return false;
        }
        if !self.eligible
            || self.seconds == 0
            || elapsed.as_secs() < self.seconds
            || !self
                .ticket
                .as_ref()
                .is_some_and(|(_, expires)| Instant::now() < *expires)
        {
            self.invalidate();
            return false;
        }
        self.ticket = None;
        self.consumed = true;
        true
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn stall_caps_and_single_instance_claim() {
        let g = Guard {
            index: 2,
            seconds: 60,
        };
        assert_eq!(threshold(&[g.clone(), g.clone()], 2, true), None);
        assert_eq!(threshold(&[g.clone()], 2, false), None);
        assert_eq!(threshold(&[g], 2, true), Some(60));
        let mut a = Attempt::begin(2, 3, 60);
        a.ready = true;
        a.eligible = true;
        let attempt = a.id.clone();
        let v: serde_json::Value =
            serde_json::from_str(&a.query("command", 2, Some(&attempt), true).unwrap()).unwrap();
        let r = Request {
            id: "a".repeat(32),
            attempt,
            ticket: v["ticket"].as_str().unwrap().into(),
            index: 2,
            observed: 60000,
            stable: 12,
        };
        assert_eq!(
            a.enqueue(r.clone(), Instant::now() + Duration::from_secs(4)),
            "stale"
        );
        let mut wrong = r.clone();
        wrong.index = 1;
        assert_eq!(a.enqueue(wrong, Instant::now()), "stale");
        assert_eq!(a.enqueue(r.clone(), Instant::now()), "pending");
        assert!(a.claim(Duration::from_secs(60)));
        assert!(!a.claim(Duration::from_secs(120)));
        assert_eq!(a.enqueue(r, Instant::now()), "accepted");
    }
    #[test]
    fn old_wire_stays_small_and_evidence_is_correlated() {
        use crate::proto::{parse_line, Frame};
        let old = parse_line(r#"{"type":"command","id":"x","tasks":[]}"#).unwrap();
        assert!(!old.to_line().unwrap().contains("stallGuards"));
        let msg=parse_line(r#"{"type":"task_stall_fail","id":"x","requestId":"a","index":2,"attemptId":"b","ticket":"c","observedMs":65000,"stableTiles":12}"#).unwrap();
        assert!(matches!(
            msg,
            Frame::TaskStallFail {
                index: 2,
                stable_tiles: 12,
                ..
            }
        ));
        let mut a = Attempt::begin(2, 3, 60);
        a.ready = true;
        a.eligible = true;
        let id = a.id.clone();
        assert!(a.query("c", 3, Some(&id), true).is_none());
        let v: serde_json::Value =
            serde_json::from_str(&a.query("c", 2, Some(&id), true).unwrap()).unwrap();
        let r = Request {
            id: "9".repeat(32),
            attempt: id.clone(),
            index: 2,
            ticket: v["ticket"].as_str().unwrap().into(),
            observed: 60000,
            stable: 12,
        };
        for (observed, stable) in [(59999, 16), (60000, 11), (60000, 17)] {
            assert_eq!(
                a.enqueue(
                    Request {
                        observed,
                        stable,
                        ..r.clone()
                    },
                    Instant::now()
                ),
                "not_eligible"
            );
        }
        assert_eq!(a.enqueue(r.clone(), Instant::now()), "pending");
        a.invalidate();
        assert!(!a.claim(Duration::from_secs(120)));
        let mut next = Attempt::begin(2, 3, 60);
        next.ready = true;
        next.eligible = true;
        assert_ne!(id, next.id);
        assert_eq!(next.enqueue(r, Instant::now()), "stale");
    }
}
