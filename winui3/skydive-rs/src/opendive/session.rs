// Adapted from MARYCOMPLEX/OpenDive @ ce92d3455ad58a07003ce7226f57e3b81c0dd61d (MIT)
// Copyright (c) 2026 MARYCOMPLEX. See third_party/opendive/{LICENSE,NOTICE}.
//! src/core/session.rs: gather, exchange via the credential-owning host, wait
//! for session.created, then multiplex RTC messages, typed steering and media.
use super::{
    executor,
    protocol::CommandAccumulator,
    rtc::{RtcEvent, RtcPeer},
    signaling, video,
};
use crate::{Packet, SECOND, reply, timeout, voice};
use serde_json::{Value, json};
use std::{
    collections::{HashMap, HashSet, VecDeque},
    path::Path,
    sync::atomic::Ordering,
    time::{Duration, Instant},
};
use tokio::sync::mpsc;
#[path = "flow.rs"]
mod flow;
use flow::Flow;
type Check<T> = std::result::Result<T, u8>;

fn failure(v: &Value) -> u8 {
    let e = &v["error"];
    let param = e["param"].as_str().unwrap_or_default();
    if param.contains("keyboard") {
        return 41;
    }
    if param.contains("computer") {
        return 42;
    }
    if param.contains("model") {
        return 43;
    }
    if param.contains("transport") || param.contains("sdp") {
        return 44;
    }
    match e["code"]
        .as_str()
        .or(e["type"].as_str())
        .unwrap_or_default()
    {
        "invalid_request_error" | "invalid_value" | "invalid_type" | "unknown_parameter" => 45,
        "permission_denied" | "forbidden" | "access_denied" | "model_not_found" => 46,
        "rate_limit_exceeded" | "insufficient_quota" | "usage_limit_reached" => 47,
        "authentication_error" | "invalid_api_key" | "invalid_token" => 48,
        "server_error" | "internal_error" => 49,
        _ => 24,
    }
}
#[derive(PartialEq, Debug)]
enum Event {
    Created,
    Notice,
    Commands,
    Inspect,
    TypedRefusal,
    Finished,
}
fn passive(v: &Value) -> bool {
    v["error"].is_null() && v["fatal"] != true && v["recoverable"] != false
        && ["command", "commands", "updates", "actions", "safety", "tool_calls"].iter().all(|k| v.get(*k).is_none())
}
fn informational(v: &Value) -> bool {
    passive(v)
        && v["type"].as_str().is_some_and(|k| k.starts_with("telemetry.") || k.starts_with("rate_limits."))
}
fn classify(v: &Value, answer: &Value) -> Check<Event> {
    let id = answer["id"]
        .as_str()
        .filter(|s| !s.is_empty())
        .ok_or(22u8)?;
    if v.get("session_id").is_some_and(|x| x.as_str() != Some(id)) {
        return Err(22);
    }
    let kind = v["type"].as_str().ok_or(21u8)?;
    match kind {
        "error" | "session.error" => Err(failure(v)),
        k if k.starts_with("computer.safety.") || k.starts_with("safety.") => Err(25),
        "session.created" | "session.updated" => {
            let session = &v["session"];
            if !session.is_object() || session.get("id").is_some_and(|x| x.as_str() != Some(id)) {
                return Err(22);
            }
            if session.get("type").is_some_and(|x| x != "skydive")
                || session.get("model").is_some_and(|x| x != &answer["model"])
            {
                return Err(23);
            }
            if session.get("error").is_some_and(|e| !e.is_null()) {
                return Err(failure(session));
            }
            if v.get("error").is_some_and(|e| !e.is_null()) {
                return Err(failure(v));
            }
            Ok(if kind == "session.created" {
                Event::Created
            } else {
                Event::Notice
            })
        }
        "computer.commands" => {
            if v.get("error").is_some_and(|x| !x.is_null()) {
                Err(failure(v))
            } else {
                Ok(Event::Commands)
            }
        }
        "session.closed" => Err(29),
        "computer.task.incomplete" => Err(56),
        "computer.task.finished" if v["error"].is_null() => Ok(Event::Finished),
        "computer.speech.progress" if v["error"].is_null() => Ok(Event::Notice),
        "computer.inspect.started" => Ok(Event::Inspect),
        "computer.inspect.completed"
        | "telemetry.frame"
        | "input.accepted"
        | "computer.label.updated"
        | "rate_limits.updated" => Ok(Event::Notice),
        _ => Err(26),
    }
}
// Only a scoped, explicitly recoverable typed-input rejection is nonfatal. Never
// infer recovery from free text or suppress identity, safety or transport failures.
fn live(v: &Value, answer: &Value) -> Check<Event> {
    match classify(v, answer) {
        Err(45)
            if v["type"] == "error"
                && v["error"]["recoverable"] == true
                && v["error"]["param"] == "input.text"
                && v["error"]["code"] == "invalid_value"
                && v["error"]["type"] == "invalid_request_error" =>
        {
            Ok(Event::TypedRefusal)
        }
        Err(24) => Err(match v["type"].as_str() {
            Some("error") => 51,
            Some("session.error") => 52,
            Some("computer.commands") => 53,
            _ => 54,
        }),
        other => other,
    }
}
// OpenDive interactive sessions keep listening after ordinary runtime errors.
// Only the private, local console can use this distinction. Never downgrade
// signaling, identity, safety, session closure or explicit fatal failures.
fn runtime_notice(v: &Value, stage: u8, interactive: bool) -> Option<u8> {
    if !interactive || v["type"] != "error" || !matches!(stage, 45 | 51) {
        return None;
    }
    let e = &v["error"];
    if !(e.is_object() || e.is_string()) || [v, e].iter().any(|a| {
        a["fatal"] == true || a["recoverable"] == false || a["severity"] == "fatal"
    }) {
        return None;
    }
    // An unknown code must not mask a known fatal error type.
    if matches!(e["type"].as_str(), Some("permission_denied" | "forbidden" | "access_denied"
        | "authentication_error" | "invalid_api_key" | "invalid_token" | "model_not_found"
        | "rate_limit_exceeded" | "insufficient_quota" | "usage_limit_reached" | "server_error" | "internal_error")) {
        return None;
    }
    if e["recoverable"] == true || v["recoverable"] == true {
        Some(1)
    } else {
        (stage == 51).then_some(2)
    }
}
fn message(event: Option<RtcEvent>) -> Check<(Value, u64)> {
    let Some(RtcEvent::DataMessage(text, at)) = event else {
        return Err(12);
    };
    Ok((super::wire::unique(text.as_bytes()).ok_or(21u8)?, at))
}
// An event classification is local evidence only. No raw parameter, message, ID or
// arbitrary array index crosses the process boundary. Source +10 means after created.
fn rejection_detail(v: &Value, stage: u8, running: bool) -> Option<[u8; 4]> {
    if !matches!(stage, 24 | 41..=49 | 51..=54) {
        return None;
    }
    let nested = !v["session"]["error"].is_null();
    let (source, e) = match v["type"].as_str()? {
        "error" => (1, &v["error"]),
        "session.error" => (2, &v["error"]),
        "session.created" if nested => (3, &v["session"]["error"]),
        "session.updated" if nested => (4, &v["session"]["error"]),
        "session.created" => (5, &v["error"]),
        "session.updated" => (6, &v["error"]),
        "computer.commands" => (7, &v["error"]),
        _ => return None,
    };
    let reason = match e["code"].as_str().or(e["type"].as_str()) {
        Some("unknown_parameter") => 1,
        Some("unsupported_parameter") => 2,
        Some("invalid_value") => 3,
        Some("invalid_type") => 4,
        Some("missing_required_parameter") => 5,
        Some("invalid_request_error") => 6,
        Some("permission_denied" | "forbidden" | "access_denied" | "model_not_found") => 7,
        Some("rate_limit_exceeded" | "insufficient_quota" | "usage_limit_reached") => 8,
        Some("authentication_error" | "invalid_api_key" | "invalid_token") => 9,
        Some("server_error" | "internal_error") => 10,
        _ => 0,
    };
    let param = e["param"].as_str().unwrap_or_default();
    let path = param.strip_prefix("session.").unwrap_or(param);
    let (field, item) = computer_field(path);
    Some([source + if running { 10 } else { 0 }, field, item, reason])
}

fn computer_field(path: &str) -> (u8, u8) {
    let (name, index) = path
        .split_once('[')
        .map_or((path, None), |(name, rest)| (name, Some(rest)));
    let (field, count) = match name {
        "computer" => (1, 0),
        "computer.platform" => (2, 0),
        "computer.inspect" => (3, 0),
        "computer.command_extensions" => (4, 2),
        "computer.previews" => (5, 2),
        "computer.keyboard" => (6, 0),
        "computer.keyboard.keys" => (7, 18),
        "computer.drawing" => (8, 0),
        "computer.drawing.supported" => (9, 11),
        "computer.timing" => (10, 0),
        "computer.timing.sleep_mode" => (11, 0),
        "computer.timing.client_monotonic" => (12, 0),
        "computer.timing.client_action_freshness" => (13, 0),
        "computer.reasoning_effort" => (14, 0),
        _ => return (0, 0),
    };
    match index {
        None => (field, 0),
        Some(value) => (0..count)
            .find(|n| value == format!("{n}]"))
            .map_or((0, 0), |n| (field, n + 1)),
    }
}

async fn wait_created(
    rx: &mut mpsc::Receiver<RtcEvent>,
    answer: &Value,
    flow: &mut Flow,
    rejection: &mut Option<[u8; 4]>,
) -> Check<()> {
    let until = tokio::time::Instant::now() + SECOND * 12;
    loop {
        let (msg, _) = message(
            tokio::time::timeout_at(until, rx.recv())
                .await
                .map_err(|_| 28u8)?,
        )?;
        flow.observe(&msg);
        match classify(&msg, answer).inspect_err(|&stage| {
            *rejection = rejection_detail(&msg, stage, false);
        })? {
            Event::Created => return Ok(()),
            Event::Commands | Event::Finished => return Err(27),
            _ => continue,
        }
    }
}
// Only an explicit reference to an older request proves that the live correction
// is unaffected. Do not infer association from a message string or event order.
fn stale_refusal(v: &Value, latest: Option<&str>, previous: &HashSet<String>) -> bool {
    v["error"]["event_id"].as_str().is_some_and(|id| latest != Some(id) && previous.contains(id))
}
fn append(data: &[u8]) -> Check<(String, String)> {
    let v: Value = serde_json::from_slice(data).map_err(|_| 17u8)?;
    let id = v["event_id"]
        .as_str()
        .and_then(|s| s.strip_prefix("evt_"))
        .ok_or(17u8)?;
    let text = v["text"].as_str().ok_or(17u8)?.trim();
    if v["type"] != "input.text.append"
        || v["source"] != "typed"
        || id.len() != 32
        || !id.bytes().all(|b| b.is_ascii_hexdigit())
        || text.is_empty()
        || text.encode_utf16().count() > 800
        || text.chars().any(char::is_control)
    {
        return Err(17);
    }
    let event_id = format!("evt_{}", &id[..12]);
    Ok((json!({"type":"input.text.append","event_id":event_id,"source":"typed","text":text}).to_string(), event_id))
}

#[derive(Default)]
struct Stream {
    acc: CommandAccumulator,
    open: HashMap<String, (u64, usize)>,
    used: HashSet<String>,
    interactive: bool,
    seq: Option<u64>,
    group: u64,
    pending: VecDeque<executor::Pending>,
    probe: bool,
    previews: HashSet<String>,
    expired_drafts: HashSet<String>,
}
impl Stream {
    fn ingest(&mut self, msg: &Value, at: u64) -> Check<Option<Vec<u8>>> {
        // Retire stale partial commands before testing the live draft limit. Keep their
        // IDs spent; a late ready must not become a newly authorized standalone action.
        self.open.retain(|id, (start, _)| {
            if at.saturating_sub(*start) < 5000 {
                return true;
            }
            self.previews.remove(id);
            self.expired_drafts.insert(id.clone());
            self.acc.discard(id);
            self.used.insert(id.clone());
            false
        });
        let replace = msg
            .get("replace_queued")
            .map_or(Some(false), Value::as_bool)
            .ok_or(31u8)?;
        if self.probe && replace {
            return Err(50);
        }
        let updates = msg["updates"]
            .as_array()
            .filter(|u| (!u.is_empty() || replace) && u.len() <= 64)
            .ok_or(31u8)?;
        let seq = msg["batch_seq"]
            .as_u64()
            .filter(|n| *n <= i64::MAX as u64)
            .ok_or(31u8)?;
        if self.seq.is_some_and(|last| last > seq) {
            return Err(31);
        }
        self.seq = Some(seq);
        let mut entries = Vec::new();
        let mut items = Vec::new();
        for u in updates {
            let id = u["command_id"]
                .as_str()
                .filter(|s| {
                    !s.is_empty()
                        && s.len() <= 128
                        && s.bytes()
                            .all(|b| b.is_ascii_alphanumeric() || b"-_.".contains(&b))
                })
                .ok_or(31u8)?;
            let op = u["op"].as_str().ok_or(31u8)?;
            if self.probe
                && (op == "cancel" || u.get("preview").is_some() || u.get("command_type").is_some())
            {
                return Err(31);
            }
            // A delayed cancel for an expired preview never cancels a running job.
            // Keep its ID spent so a late ready cannot resurrect it.
            if matches!(op, "cancelled" | "cancel") && self.expired_drafts.contains(id) {
                continue;
            }
            if self.interactive && self.expired_drafts.contains(id) {
                if op == "delta" { continue; }
                if op == "ready" {
                    if matches!(executor::kind(&u["command"]), Some("stop" | "hangup")) {
                        return Err(50);
                    }
                    // Settle the stale row and skip dependent suffixes once, never revive its body.
                    self.expired_drafts.remove(id);
                    items.push(json!({"id":id,"at":at,"cmd":{"type":"expired"}}));
                    entries.push((id.to_owned(), "expired".into()));
                    continue;
                }
            }
            if matches!(op, "cancelled" | "cancel") && !self.open.contains_key(id) {
                return Err(50);
            }
            if self.used.contains(id) || (!self.interactive && self.used.len() >= 4096) {
                return Err(31);
            }
            let mut update = u.clone();
            let mut started = at;
            match op {
                "cancelled" | "cancel" => {
                    self.previews.remove(id);
                    self.open.remove(id);
                    self.used.insert(id.to_owned());
                }
                "begin" => {
                    if u.get("command").is_none() {
                        update["command"] = if let Some(preview) = u.get("preview") {
                            self.previews.insert(id.into());
                            preview.clone()
                        } else if let Some(kind) = u.get("command_type") {
                            json!({"type":kind.as_str().ok_or(31u8)?})
                        } else {
                            json!({})
                        };
                    }
                    if let Some(ty) = u.get("command_type") {
                        if !ty.is_string() || update["command"].get("type").is_some_and(|t| t != ty)
                        {
                            return Err(31);
                        }
                        update["command"]["type"] = ty.clone();
                    }
                    let bytes = update["command"].to_string().len();
                    if bytes > 8192
                        || !update["command"].is_object()
                        || self.open.len() >= 16
                        || self.open.insert(id.into(), (at, bytes)).is_some()
                    {
                        return Err(31);
                    }
                }
                "delta" => {
                    let (start, n) = self.open.get_mut(id).ok_or(31u8)?;
                    let field = u["field"].as_str().ok_or(31u8)?;
                    let draft = self.acc.draft(id).ok_or(31u8)?;
                    let old = draft.get(field);
                    let append = &u["append"];
                    let text = matches!(field, "text" | "title" | "message")
                        && append.is_string()
                        && old.is_none_or(Value::is_string);
                    let list = !self.probe
                        && matches!(
                            field,
                            "points" | "path" | "strokes" | "lines" | "keys" | "modifiers"
                        )
                        && append
                            .as_array()
                            .is_some_and(|a| !a.is_empty() && a.len() <= 128)
                        && old.is_none_or(Value::is_array);
                    if !(text || list) || u.get("command").is_some() {
                        return Err(31);
                    }
                    *n += append.to_string().len();
                    if *n > 8192 || at.saturating_sub(*start) >= 5000 {
                        return Err(31);
                    }
                }
                "ready" => {
                    if let Some((start, _)) = self.open.remove(id) {
                        started = start;
                        let preview = self.previews.remove(id);
                        if let Some(final_body) = u.get("command") {
                            let draft =
                                self.acc.draft(id).and_then(Value::as_object).ok_or(31u8)?;
                            // A preview is not an authorization. Only a final ready body can
                            // replace it, and cannot turn a displayed type into a different action.
                            if draft.iter().any(|(k, v)| {
                                (!preview || k == "type") && final_body.get(k) != Some(v)
                            }) {
                                return Err(31);
                            }
                        }
                    }
                    self.used.insert(id.into());
                }
                _ => return Err(31),
            }
            // One accumulator, one ordered group per incoming event, even for interleaved drafts.
            let mut ready = self
                .acc
                .ingest(&json!({"batch_seq":seq,"updates":[update]}));
            if op != "ready" {
                continue;
            }
            let c = ready.pop().ok_or(31u8)?;
            if c.batch_seq != seq as i64 || c.command_id != id {
                return Err(31);
            }
            let k = executor::kind(&c.command)
                .filter(|k| !k.is_empty() && k.len() <= 64)
                .ok_or(31u8)?;
            if matches!(k, "stop" | "hangup") {
                return Err(50);
            }
            let body = if self.probe {
                c.command.clone()
            } else {
                // Validate with the shared parser. Defer rounding relative deltas
                // until the host knows whether the application has locked the cursor.
                let mut body = if self.interactive { crate::input_commands::interactive(&c.command, k) } else { executor::normalize(&c.command, k) };
                if body["type"] == "move" {
                    for axis in ["x", "y"] {
                        if body[axis].get("relative").is_some() {
                            body[axis] = c.command[axis].clone();
                        }
                    }
                } else if body["type"] == "move_relative" {
                    for axis in ["dx", "dy"] {
                        body[axis] = c.command[axis].clone();
                    }
                }
                body
            };
            items.push(json!({"id":id,"at":started,"cmd":body}));
            entries.push((id.to_owned(), k.to_owned()));
        }
        if items.is_empty() {
            return Ok(None);
        }
        if self.pending.len() >= 16 {
            return Err(31);
        }
        self.group += 1;
        let data = json!({"v":1,"group":self.group,"seq":seq,"items":items})
            .to_string()
            .into_bytes();
        if data.len() > 65536 {
            return Err(31);
        }
        self.pending.push_back(executor::Pending {
            group: self.group,
            seq,
            entries,
        });
        Ok(Some(data))
    }
    fn complete(&mut self, data: &[u8]) -> Check<String> {
        let output = self
            .pending
            .front()
            .and_then(|p| p.complete(data))
            .ok_or(18u8)?;
        self.pending.pop_front();
        Ok(output)
    }
}

fn emit(kind: u8, data: &[u8]) -> Check<()> {
    reply(kind, data).map_err(|_| 31)
}
pub async fn run(mut rx: mpsc::Receiver<Packet>, rejection: &mut Option<[u8; 4]>) -> Check<()> {
    let Some((b'P', config)) = timeout(SECOND * 8, rx.recv()).await.map_err(|_| 1u8)? else {
        return Err(1);
    };
    let cfg: Value = serde_json::from_slice(&config).map_err(|_| 1u8)?;
    let path = Path::new(cfg["runtime"].as_str().ok_or(32u8)?);
    let voice = cfg["voice"].as_bool().ok_or(1u8)?;
    // Local pipe only. Never add diagnostics fields to the RTC offer.
    let audio_receipts = voice && cfg["audio_receipts"] == 2;
    let model = cfg["model"].as_str().ok_or(1u8)?;
    let effort = cfg["effort"].as_str().ok_or(1u8)?;
    let prompt = cfg["task"].as_str().unwrap_or_default();
    let size = if cfg["source"].is_null() {
        if cfg["metrics"] == true || cfg["probe"] == true || !prompt.is_empty() {
            return Err(15);
        }
        None // connection check: no video configuration or media
    } else {
        Some(video::output_size(&cfg["source"]).ok_or(15u8)?)
    };
    let (rtc, mut events) = RtcPeer::new(path).map_err(|e| match e.as_str() {
        "path" | "package" => 32,
        "load" => 33,
        "export" => 34,
        _ => 35u8,
    })?;
    let _ = rtc.offer_sdp();
    let gather = Instant::now();
    while !rtc.shared().gather_done.load(Ordering::SeqCst)
        && gather.elapsed() < Duration::from_millis(1500)
    {
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
    let sdp = rtc.offer_sdp().map_err(|_| 2u8)?;
    let bootstrap = signaling::build_bootstrap_payload(prompt, &sdp, model, effort);
    emit(b'O', bootstrap.to_string().as_bytes())?;
    let Some((b'A', data)) = timeout(SECOND * 45, rx.recv()).await.map_err(|_| 3u8)? else {
        return Err(3);
    };
    let answer: Value = serde_json::from_slice(&data).map_err(|_| 4u8)?;
    if answer["model"] != model || answer["id"].as_str().is_none_or(str::is_empty) {
        return Err(22);
    }
    rtc.set_answer_sdp(answer["sdp"].as_str().ok_or(6u8)?)
        .map_err(|_| 7u8)?;
    let metrics = cfg["metrics"] == true;
    let mut flow = Flow {
        bootstrap: !prompt.trim().is_empty(),
        ..Default::default()
    };
    wait_created(&mut events, &answer, &mut flow, rejection).await?;
    if rtc.shared().closed.load(Ordering::Acquire) {
        return Err(12);
    }
    if let Some((w, h)) = size
        && !rtc.configure_video(w, h)
    {
        return Err(15);
    }
    emit(b'R', &[])?;
    let probe = cfg["probe"].as_bool().unwrap_or(false);
    let interactive = metrics && !probe && cfg["interactive"] == true;
    let mut stream = Stream {
        probe,
        interactive,
        ..Stream::default()
    };
    let mut latest_text: Option<String> = None;
    let mut previous_text = HashSet::<String>::new();
    let mut pcm = voice::VoicePackets::default();
    let mut previous = 0;
    let mut inspect = flow.inspect > 0;
    let mut sets = video::VideoConfig::default();
    let mut stats_tick = tokio::time::interval(SECOND * 2);
    stats_tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
    let snapshot = |flow: &mut Flow| {
        if metrics {
            let data = flow.packet(
                rtc.stats(),
                rtc.shared().dc_open.load(Ordering::Acquire),
                rtc.shared().pc_connected.load(Ordering::Acquire),
                super::wire::tick(),
            );
            emit(b'T', &data)?;
        }
        Ok::<(), u8>(())
    };
    let mut expires = tokio::time::Instant::now() + SECOND * 30;
    loop {
        if rtc.shared().closed.load(Ordering::Acquire) {
            return Err(12);
        }
        tokio::select! {
            _=stats_tick.tick(), if metrics => {
                snapshot(&mut flow)?;
                rtc.request_stats();
            }
            _=tokio::time::sleep_until(expires)=>return Err(19),
            event=events.recv()=>{
                let (msg,at)=message(event)?;
                flow.observe(&msg);
                let stale_text = || stale_refusal(&msg, latest_text.as_deref(), &previous_text);
                let event = match live(&msg,&answer) {
                    Ok(Event::TypedRefusal) if interactive && stale_text() => continue,
                    Ok(event) => event,
                    Err(56) if interactive && passive(&msg) => {
                        emit(b'U', &at.to_le_bytes())?;
                        continue;
                    }
                    Err(26) if interactive && informational(&msg) => continue,
                    Err(code) => {
                        snapshot(&mut flow)?;
                        if let Some(category) = runtime_notice(&msg, code, interactive) {
                            if stale_text() { continue; }
                            let mut notice = [0u8; 9];
                            notice[0] = category;
                            notice[1..].copy_from_slice(&at.to_le_bytes());
                            emit(b'W', &notice)?;
                            continue;
                        }
                        *rejection = rejection_detail(&msg, code, true);
                        return Err(code);
                    }
                };
                match event {
                    Event::TypedRefusal if interactive=>emit(b'N',&at.to_le_bytes())?,
                    Event::TypedRefusal=>emit(b'N',&[])?,
                    Event::Notice=>{
                        if (msg["type"]=="input.accepted" && flow.accepted==1) || (msg["type"]=="telemetry.frame" && flow.telemetry==1) {snapshot(&mut flow)?;}
                    }, Event::Inspect=>inspect=true, Event::Created=>return Err(30),
                    Event::Finished=>{
                        if stream.probe {return Err(57);}
                        if metrics {emit(b'Z',&at.to_le_bytes())?;}
                    },
                    Event::Commands=>{
                        let through = stream.group;
                        let batch = stream.ingest(&msg,at)?;
                        if metrics && msg["replace_queued"] == true {emit(b'X', &through.to_le_bytes())?;}
                        if let Some(batch) = batch {
                            flow.ready=flow.ready.saturating_add(1);
                            emit(b'D',&batch)?;
                            if flow.ready==1 {snapshot(&mut flow)?;}
                        }
                    },
                }
            }
            packet=rx.recv()=>{
                expires=tokio::time::Instant::now()+SECOND*30;
                if rtc.shared().closed.load(Ordering::Acquire) { return Err(12); }
                match packet.ok_or(14u8)? {
                    (b'Q',_)=>{snapshot(&mut flow)?;drop(rtc);emit(b'q',&[])?;return Ok(());},
                    (b'V',data) if data.len()>16=>{
                        let stamp=i64::from_le_bytes(data[..8].try_into().unwrap());
                        let w=i32::from_le_bytes(data[8..12].try_into().unwrap());
                        let h=i32::from_le_bytes(data[12..16].try_into().unwrap());
                        if stamp<=previous || !(64..=1280).contains(&w) || !(64..=1280).contains(&h){return Err(15);}
                        if size!=Some((w,h)){return Err(15);}
                        let (hdr,body,idr)=video::split_sps_pps_and_slice(&data[16..]);
                        if body.is_empty() || (previous==0 && !idr){return Err(15);}
                        let header=sets.validate(&hdr,idr).ok_or(55u8)?;
                        let requested=rtc.take_keyframe_request() || inspect;
                        inspect=false;
                        if requested {flow.requests=flow.requests.saturating_add(1);}
                        rtc.push_video(header,&body,w,h,idr);previous=stamp;
                        flow.pushed=flow.pushed.saturating_add(1);
                        if idr {flow.idrs=flow.idrs.saturating_add(1);}
                        emit(if idr {b'J'} else if requested {b'F'} else {b'f'},&[])?;
                    }
                    (b'H',data) if interactive && data.as_slice()==[1] => {},
                    (b'M',mut data) if voice && (interactive || previous>0)=>{
                        let mut receipt=[0u8;17];
                        receipt[..16].copy_from_slice(data.get(..16).ok_or(16u8)?);
                        let cancelled=data.last()==Some(&0);
                        let packet=if interactive {pcm.accept(&mut data,None)} else {pcm.packet(&mut data,voice::now_ms().map_err(|_|16u8)?)};data.fill(0);
                        let reason=if let Some(mut samples)=packet.map_err(|_|16u8)? {
                            let code=if !rtc.audio_ready(){3}else if rtc.push_audio_pcm16_48k_mono(&samples){0}else{4};
                            samples.fill(0);code
                        }else if cancelled{1}else{2};
                        receipt[16]=reason;
                        let length=if !audio_receipts {0} else if reason==0 {16} else {17};
                        emit(if reason==0 {b'm'}else{b'x'},&receipt[..length])?;
                    }
                    (b'I',data)=>{
                        let (payload, id) = append(&data)?;
                        if !rtc.send_json(&payload){return Err(17);}
                        if interactive {
                            if let Some(old) = latest_text.replace(id) { previous_text.insert(old); }
                        }
                        let submitted=super::wire::tick();
                        flow.appended=flow.appended.saturating_add(1);
                        emit(b'i',&submitted.to_le_bytes())?;
                        if flow.appended==1 {snapshot(&mut flow)?;}
                    }
                    (b'K',data)=>{if !rtc.send_json(&stream.complete(&data)?){return Err(18);}flow.results=flow.results.saturating_add(1);emit(b'B',&[])?;if flow.results==1 {snapshot(&mut flow)?;}}
                    _=>return Err(14),
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn interactive_terminal_and_notification_fences() {
        let answer = json!({"id":"s"});
        let incomplete = json!({"type":"computer.task.incomplete"});
        assert_eq!(live(&incomplete,&answer),Err(56));
        assert!(passive(&incomplete));
        for kind in ["telemetry.new", "rate_limits.future"] {
            let msg = json!({"type":kind});
            assert!(informational(&msg));
            for field in ["commands", "command", "updates", "actions", "safety", "error", "fatal"] {
                let mut bad = msg.clone();
                bad[field] = json!(true);
                assert!(!informational(&bad));
            }
        }
        assert!(!passive(&json!({"type":"computer.task.incomplete","recoverable":false})));
        assert!(!passive(&json!({"type":"computer.task.incomplete","error":{"code":"fatal"}})));
        for (kind,stage) in [("computer.safety.started",25), ("session.closed",29), ("computer.future",26)] {
            let msg=json!({"type":kind});
            assert!(!informational(&msg));
            assert_eq!(live(&msg,&answer),Err(stage));
        }
        assert_eq!(live(&json!({"type":"telemetry.new","session_id":"other"}),&answer), Err(22));
    }

    #[test]
    fn interactive_notice_keeps_stream_but_never_downgrades_closure() {
        let answer = json!({"id":"s"});
        let generic = json!({"type":"error","error":{"code":"unknown"}});
        assert_eq!(live(&generic, &answer), Err(51));
        assert_eq!(runtime_notice(&generic, 51, true), Some(2));
        assert_eq!(runtime_notice(&generic, 51, false), None);
        assert_eq!(runtime_notice(&json!({"type":"error","error":{"recoverable":true}}), 51, true), Some(1));
        for v in [
            json!({"type":"error","error":{"fatal":true}}),
            json!({"type":"error","error":{"recoverable":false}}),
            json!({"type":"error","error":{"code":"unknown","type":"authentication_error"}}),
            json!({"type":"error","error":{"code":"permission_denied"}}),
            json!({"type":"error","error":{"code":"server_error"}}),
            json!({"type":"error","session_id":"other","error":{}}),
            json!({"type":"session.error","error":{}}),
            json!({"type":"session.closed"}),
            json!({"type":"computer.safety.finished"}),
        ] {
            let stage = live(&v, &answer).unwrap_err();
            assert_eq!(runtime_notice(&v, stage, true), None);
        }
        assert_eq!(live(&json!({"type":"computer.commands"}), &answer), Ok(Event::Commands));
    }

    #[test]
    fn late_refusal_cannot_cancel_a_newer_identified_correction() {
        let old = HashSet::from([String::from("evt_a")]);
        for (id, stale) in [("evt_a", true), ("evt_b", false), ("other", false)] {
            let v = json!({"type":"error","error":{"event_id":id}});
            assert_eq!(stale_refusal(&v, Some("evt_b"), &old), stale);
        }
        assert!(!stale_refusal(&json!({"event_id":"evt_a"}), Some("evt_b"), &old));
    }

    #[test]
    fn interactive_stream_accepts_ten_thousand_without_replay() {
        let mut stream = Stream { interactive: true, ..Default::default() };
        for i in 1..=10_000 {
            let event = json!({"batch_seq":i,"updates":[{"op":"ready","command_id":i.to_string(),
                "command":{"type":"move","x":{"relative":10}}}]});
            assert!(stream.ingest(&event, 100).unwrap().is_some());
            let reply = json!({"v":1,"group":i,"seq":i,"results":[{"id":i.to_string(),"s":"skipped","t":0}]});
            stream.complete(reply.to_string().as_bytes()).unwrap();
        }
        assert!(stream.pending.is_empty() && stream.open.is_empty());
        let replay = json!({"batch_seq":10001,"updates":[{"op":"ready","command_id":"1","command":{"type":"move","x":1}}]});
        assert_eq!(stream.ingest(&replay, 101), Err(31));
    }

    #[test]
    fn only_scoped_recoverable_text_error_is_nonfatal() {
        let a = json!({"id":"s"});
        let mut v = json!({"type":"error","error":{"recoverable":true,"type":"invalid_request_error","code":"invalid_value","param":"input.text"}});
        assert_eq!(classify(&v, &a), Err(45));
        assert_eq!(live(&v, &a), Ok(Event::TypedRefusal));
        v["session_id"] = json!("other");
        assert_eq!(live(&v, &a), Err(22));
        assert_eq!(live(&json!({"type":"error"}), &a), Err(51));
        assert_eq!(live(&json!({"type":"session.error"}), &a), Err(52));
    }
    #[test]
    fn official_preview_deltas_cancel_and_replace_are_bounded() {
        let mut s = Stream::default();
        let event = |u: Value| json!({"batch_seq":1,"updates":[u]});
        assert!(
            s.ingest(
                &event(json!({"op":"begin","command_id":"k","command_type":"computer.key"})),
                1
            )
            .unwrap()
            .is_none()
        );
        assert!(
            s.ingest(
                &event(json!({"op":"delta","command_id":"k","field":"keys","append":["7"]})),
                2
            )
            .unwrap()
            .is_none()
        );
        let ready = s
            .ingest(&event(json!({"op":"ready","command_id":"k"})), 3)
            .unwrap()
            .unwrap();
        let parsed: Value = serde_json::from_slice(&ready).unwrap();
        assert_eq!(parsed["items"][0]["at"], 1);
        assert_eq!(parsed["items"][0]["cmd"]["keys"], json!(["7"]));
        assert!(
            s.ingest(
                &event(json!({"op":"begin","command_id":"b","preview":{"type":"ink","text":"a"}})),
                4
            )
            .unwrap()
            .is_none()
        );
        assert!(
            s.ingest(&event(json!({"op":"cancel","command_id":"b"})), 5)
                .unwrap()
                .is_none()
        );
        assert!(s.acc.draft("b").is_none());
        assert!(
            s.ingest(
                &json!({"batch_seq":2,"replace_queued":true,"updates":[]}),
                6
            )
            .unwrap()
            .is_none()
        );
        assert_eq!(s.group, 1);
        assert_eq!(
            s.ingest(&json!({"batch_seq":3,"replace_queued":1,"updates":[]}), 7),
            Err(31)
        );
        assert_eq!(
            classify(&json!({"type":"session.closed"}), &json!({"id":"x"})),
            Err(29)
        );
        assert_eq!(
            classify(
                &json!({"type":"computer.task.incomplete"}),
                &json!({"id":"x"})
            ),
            Err(56)
        );
    }
    #[test]
    fn label_only_preview_preserves_ink_drawing_and_extensions() {
        for prompt in ["", "test"] {
            let request = signaling::build_bootstrap_payload(prompt, "offer", "sd-fast", "low");
            let computer = &request["session"]["computer"];
            assert_eq!(computer["previews"], json!(["label_text"]));
            assert_eq!(computer["command_extensions"], json!(["confirm"]));
            let drawing = computer["drawing"]["supported"].as_array().unwrap();
            assert_eq!(drawing.len(), 11);
            assert!(drawing.iter().any(|entry| entry == "ink"));
        }
    }

    #[test]
    fn upstream_bootstrap_contract() {
        let mut fixture: Value =
            serde_json::from_str(include_str!("../../../tests/skydive_bootstrap.json")).unwrap();
        assert_eq!(
            signaling::build_bootstrap_payload("private-sentinel", "offer", "sd-fast", "low"),
            fixture
        );
        fixture["session"]["input"] = json!([]);
        for blank in ["", "  "] {
            assert_eq!(
                signaling::build_bootstrap_payload(blank, "offer", "sd-fast", "low"),
                fixture
            );
        }
    }

    #[tokio::test]
    async fn official_rejection_before_created_stops_without_replay() {
        let answer = json!({"id":"s","model":"sd-fast"});
        let error = json!({"param":"session.computer.command_extensions[1]", "code":"invalid_value", "message":"private-sentinel"});
        let msg = json!({"type":"error", "error":error});
        let (tx, mut rx) = mpsc::channel(2);
        for event in [
            msg.clone(),
            json!({"type":"session.created", "session":{"id":"s"}}),
        ] {
            tx.send(RtcEvent::DataMessage(event.to_string(), 1))
                .await
                .unwrap();
        }
        let mut detail = None;
        assert_eq!(
            wait_created(&mut rx, &answer, &mut Flow::default(), &mut detail).await,
            Err(42)
        );
        assert_eq!(detail, Some([1, 4, 2, 3]));
        assert_eq!(rx.len(), 1);
        assert_eq!(rejection_detail(&msg, 42, true), Some([11, 4, 2, 3]));
        let nested = json!({"type":"session.updated", "session":{"id":"s", "error":error}});
        assert_eq!(classify(&nested, &answer), Err(42));
        assert_eq!(rejection_detail(&nested, 42, false), Some([4, 4, 2, 3]));
        assert_eq!(rejection_detail(&nested, 22, false), None);
        assert_eq!(computer_field("computer.drawing.supported[10]"), (9, 11));
        assert_eq!(computer_field("computer.previews[1]"), (5, 2));
        assert_eq!(computer_field("computer.keyboard.keys[17]"), (7, 18));
        for path in [
            "computer.previews[2]",
            "computer.previews[00]",
            "computer.inspect[0]",
            "notcomputer",
            "computer.private-sentinel",
        ] {
            assert_eq!(computer_field(path), (0, 0));
        }
        let unknown = json!({"type":"error", "error":{"code":"secret", "param":"private.computer", "message":"computer.previews[1]"}});
        assert_eq!(rejection_detail(&unknown, 42, false), Some([1, 0, 0, 0]));
    }
    #[test]
    fn first_fragment_and_batch_stop_survive_native_aggregation() {
        let mut s = Stream::default();
        for (op, u) in [
            (
                "begin",
                json!({"op":"begin","command_id":"m","command":{"type":"label"}}),
            ),
            (
                "delta",
                json!({"op":"delta","command_id":"m","field":"text","append":"one"}),
            ),
            ("ready", json!({"op":"ready","command_id":"m"})),
        ] {
            let data = s
                .ingest(
                    &json!({"batch_seq":7,"updates":[u]}),
                    if op == "begin" { 12 } else { 100 },
                )
                .unwrap();
            if op == "ready" {
                let packet: Value = serde_json::from_slice(&data.unwrap()).unwrap();
                assert_eq!(packet["seq"], 7);
                assert_eq!(packet["items"][0]["at"], 12);
                assert_eq!(
                    packet["items"][0]["cmd"],
                    json!({"type":"note","note":"one"})
                );
            } else {
                assert!(data.is_none());
            }
        }
        let old = json!({"batch_seq":6,"updates":[{"op":"ready","command_id":"x","command":{"type":"click"}}]});
        assert_eq!(s.ingest(&old, 110), Err(31));
        let cancelled = json!({"batch_seq":8,"updates":[{"op":"cancelled","command_id":"c"}]});
        assert_eq!(s.ingest(&cancelled, 110), Err(50));
        let stop = json!({"batch_seq":9,"updates":[{"op":"ready","command_id":"a","command":{"type":"click"}},
            {"op":"ready","command_id":"b","command":{"type":"computer.hangup"}}]});
        assert_eq!(s.ingest(&stop, 110), Err(50));
    }

    #[test]
    fn relative_axes_reach_host_without_early_rounding() {
        let event = json!({"batch_seq":1,"updates":[
            {"op":"ready","command_id":"a","command":{"type":"computer.move","y":{"relative":-12.75}}},
            {"op":"ready","command_id":"b","command":{"type":"move","x":{"relative":240.4},"y":{"absolute":10.6}}},
            {"op":"ready","command_id":"c","command":{"type":"move_relative","dx":0,"dy":-240.1}},
            {"op":"ready","command_id":"d","command":{"type":"move","x":{"relative":1,"absolute":2}}}
        ]});
        let packet = Stream::default().ingest(&event, 100).unwrap().unwrap();
        let data = super::super::wire::unique(&packet).unwrap();
        let items = &data["items"];
        assert_eq!(items[0]["cmd"], json!({"type":"move","y":{"relative":-12.75}}));
        assert_eq!(items[1]["cmd"], json!({"type":"move","x":{"relative":240.4},"y":11}));
        assert_eq!(items[2]["cmd"], json!({"type":"move_relative","dx":0,"dy":-240.1}));
        assert_eq!(items[3]["cmd"]["type"], "malformed");
        assert!(items.as_array().unwrap().iter().all(|i| i.as_object().unwrap().len() == 3));
    }

    #[test]
    fn command_group_contract_and_ordered_results() {
        let cases: Value =
            serde_json::from_str(include_str!("../../../tests/skydive_pipeline.json")).unwrap();
        let mut worker = Stream::default();
        for case in cases.as_array().unwrap() {
            let packet = worker.ingest(&case["event"], 100).unwrap().unwrap();
            assert_eq!(super::super::wire::unique(&packet).unwrap(), case["packet"]);
            let mut wrong = case["reply"].clone();
            wrong["results"].as_array_mut().unwrap().reverse();
            assert_eq!(worker.complete(wrong.to_string().as_bytes()), Err(18));
            let mut wrong = case["reply"].clone();
            wrong["group"] = json!(0);
            assert_eq!(worker.complete(wrong.to_string().as_bytes()), Err(18));
            let bytes = case["reply"].to_string();
            let out = worker.complete(bytes.as_bytes()).unwrap();
            assert_eq!(worker.complete(bytes.as_bytes()), Err(18));
            let ack: Value = serde_json::from_str(&out).unwrap();
            assert_eq!(ack["type"], "computer.command.results");
            for (i, r) in case["reply"]["results"]
                .as_array()
                .unwrap()
                .iter()
                .enumerate()
            {
                let item = &ack["results"][i];
                assert_eq!(item["status"], r["s"]);
                assert_eq!(item["command_id"], r["id"]);
                assert_eq!(item.get("timestamp").is_some(), r["s"] == "succeeded");
                assert_eq!(item.get("code").is_some(), r["s"] == "failed");
            }
            if case["reply"]["group"] == 3 {
                assert_eq!(ack["results"][0]["output"], json!({"review":"elapsed"}));
                assert_eq!(ack["results"][1]["output"], json!({"canvases":[]}));
            }
        }
        assert!(super::super::wire::unique(br#"{"a":[{"x":1,"\u0078":2}]}"#).is_none());
        let mut s = Stream::default();
        let begin = json!({"batch_seq":1,"updates":[{"op":"begin","command_id":"d","command":{"type":"label"}}]});
        assert!(s.ingest(&begin, 1).unwrap().is_none());
        let cancel = json!({"batch_seq":1,"updates":[{"op":"cancelled","command_id":"d"}]});
        assert!(s.ingest(&cancel, 2).unwrap().is_none());
        assert_eq!(s.ingest(&begin, 3), Err(31));
        let mut s = Stream::default();
        s.ingest(&begin, 1).unwrap();
        assert_eq!(s.ingest(&json!({"batch_seq":1,"updates":[{"op":"ready","command_id":"d","command":{"type":"click"}}]}),2),Err(31));
    }
    #[test]
    fn expired_inspect_cancel_does_not_stop_or_rearm() {
        let mut s = Stream::default();
        let msg = |op: &str| json!({"batch_seq":1,"updates":[{"op":op,"command_id":"old","command":{"type":"inspect"}}]});
        assert!(s.ingest(&msg("begin"), 1).unwrap().is_none());
        assert!(s.ingest(&msg("cancelled"), 5001).unwrap().is_none());
        assert!(s.ingest(&msg("cancel"), 5002).unwrap().is_none());
        assert_eq!(s.ingest(&msg("ready"), 5003), Err(31));
        let mut local = Stream { interactive: true, ..Default::default() };
        assert!(local.ingest(&msg("begin"), 1).unwrap().is_none());
        let out = local.ingest(&msg("ready"), 5003).unwrap().unwrap();
        let packet = super::super::wire::unique(&out).unwrap();
        assert_eq!(packet["items"][0]["cmd"], json!({"type":"expired"}));
        assert_eq!(local.ingest(&msg("ready"), 5004), Err(31));
        assert_eq!(
            classify(
                &json!({"type":"computer.task.finished"}),
                &json!({"id":"ok"})
            ),
            Ok(Event::Finished)
        );
    }
    #[test]
    fn expired_drafts_free_capacity_without_rearming_old_ids() {
        let mut s = Stream::default();
        for n in 0..16 {
            let begin = json!({"batch_seq":n,"updates":[{"op":"begin","command_id":format!("d{n}"),"command":{"type":"move"}}]});
            assert!(s.ingest(&begin, 1).unwrap().is_none());
        }
        let next = json!({"batch_seq":16,"updates":[{"op":"begin","command_id":"next","command":{"type":"inspect"}}]});
        assert!(s.ingest(&next, 5001).unwrap().is_none());
        assert_eq!(s.open.len(), 1);
        assert!(s.acc.draft("d0").is_none());
        assert_eq!(s.ingest(&json!({"batch_seq":17,"updates":[{"op":"ready","command_id":"d0","command":{"type":"move","x":1,"y":2}}]}),5002),Err(31));
    }

    #[test]
    fn upstream_command_families() {
        let norm = |v: Value| executor::normalize(&v, executor::kind(&v).unwrap());
        for k in [
            "ink", "label", "box", "rect", "line", "platter", "circle", "arc", "polyline", "fill",
            "canvas",
        ] {
            assert_eq!(
                norm(json!({"type":k,"title":"ok"})),
                json!({"type":"note","note":"ok"})
            );
        }
        for (k, b, n) in [
            ("click", "left", 1),
            ("double_click", "left", 2),
            ("middle_click", "middle", 1),
            ("right_click", "right", 1),
        ] {
            let x = norm(json!({"type":k}));
            assert_eq!(x["button"], b);
            assert_eq!(x["count"], n);
            assert!(x.get("x").is_none());
        }
        for k in ["key", "press", "keys", "hotkey", "hold"] {
            assert_eq!(
                norm(json!({"type":k,"keys":["Shift","ArrowUp"],"ms":100}))["keys"],
                json!(["shift", "up"])
            );
        }
        assert_eq!(
            norm(json!({"type":"move","x":{"relative":-1.5}}))["x"],
            json!({"relative":-2})
        );
        assert_eq!(
            norm(json!({"type":"scroll","delta_x":120,"delta_y":-120}))["dx"],
            120
        );
        assert_eq!(
            norm(json!({"type":"drag","from":"1, 2.5","to":{"x":3,"y":4}}))["points"][0],
            json!({"x":1,"y":3})
        );
        assert_eq!(
            norm(json!({"type":"hold","button":"left"}))["type"],
            "button_hold"
        );
        assert_eq!(norm(json!({"type":"release"}))["type"], "release");
        assert_eq!(norm(json!({"type":"sleep","ms":9999}))["ms"], 4000);
        for v in [
            json!({"type":"move","x":{"absolute":1,"relative":2}}),
            json!({"type":"click","x":4}),
            json!({"type":"key","keys":["w"],"key":"a"}),
            json!({"type":"scroll","dy":1,"delta_y":-1}),
            json!({"type":"click","count":6}),
            json!({"type":"drag","points":["a,b","2,3"]}),
        ] {
            assert_eq!(norm(v)["type"], "malformed");
        }
        let mut probe = Stream {
            probe: true,
            ..Default::default()
        };
        let msg = json!({"batch_seq":1,"updates":[{"op":"ready","command_id":"p","command":{"type":"label","text":"123456"}}]});
        let bytes = probe.ingest(&msg, 1).unwrap().unwrap();
        assert_eq!(
            super::super::wire::unique(&bytes).unwrap()["items"][0]["cmd"],
            msg["updates"][0]["command"]
        );
    }

    #[tokio::test]
    async fn native_session_and_steering() {
        let answer = json!({"id":"test","model":"sd-fast"});
        let (tx, mut rx) = mpsc::channel(4);
        for event in [
            json!({"type":"computer.inspect.started"}),
            json!({"type":"session.created","session":{"id":"test"}}),
        ] {
            tx.send(RtcEvent::DataMessage(event.to_string(), 1))
                .await
                .unwrap();
        }
        assert!(
            wait_created(&mut rx, &answer, &mut Flow::default(), &mut None)
                .await
                .is_ok()
        );
        for (msg, code) in [
            (
                json!({"type":"error","error":{"param":"session.computer.keyboard.keys"}}),
                41,
            ),
            (
                json!({"type":"error","error":{"code":"insufficient_quota"}}),
                47,
            ),
            (
                json!({"type":"session.created","session":{"id":"other"}}),
                22,
            ),
            (json!({"type":"computer.safety.started"}), 25),
        ] {
            assert_eq!(classify(&msg, &answer), Err(code));
        }
        assert_eq!(
            classify(&json!({"type":"telemetry.frame","error":7}), &answer),
            Ok(Event::Notice)
        );
        assert_eq!(
            classify(&json!({"type":"session.error","error":{}}), &answer),
            Err(24)
        );
        assert_eq!(
            classify(
                &json!({"type":"session.updated","session":{"model":"other"}}),
                &answer
            ),
            Err(23)
        );
        assert_eq!(
            classify(&json!({"type":"computer.unknown"}), &answer),
            Err(26)
        );
        for text in ["first", "second"] {
            let raw = json!({"type":"input.text.append","text":text,"event_id":"evt_1234567890abcdef1234567890abcdef","source":"typed"});
            let out: Value =
                serde_json::from_str(&append(raw.to_string().as_bytes()).unwrap().0).unwrap();
            assert_eq!(out["text"], text);
            assert_eq!(out["event_id"], "evt_1234567890ab");
        }
        let mut stream = Stream::default();
        let move_event = json!({"batch_seq":1,"updates":[{"op":"ready","command_id":"a","command":{"type":"computer.move","x":21,"y":30}}]});
        assert!(stream.ingest(&move_event, 110).unwrap().is_some());
        assert!(stream.ingest(&move_event, 110).is_err());
        let (hdr, body, idr) =
            video::split_sps_pps_and_slice(&[0, 0, 0, 1, 103, 1, 0, 0, 1, 104, 2, 0, 0, 1, 101, 3]);
        assert!(idr && !hdr.is_empty() && !body.is_empty());
        let result=stream.complete(br#"{"v":1,"group":1,"seq":1,"results":[{"id":"a","s":"succeeded","t":3900000000000}]}"#).unwrap();
        assert!(result.contains("computer.command.results"));
    }
}
