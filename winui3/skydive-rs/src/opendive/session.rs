// Adapted from MARYCOMPLEX/OpenDive @ a5ab2084ee5e2ef029bcac5bb662a683be9431a6 (MIT)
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
    collections::{HashMap, HashSet},
    path::Path,
    sync::atomic::Ordering,
    time::{Duration, Instant},
};
use tokio::sync::mpsc;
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
        "computer.inspect.started" => Ok(Event::Inspect),
        "computer.inspect.completed"
        | "telemetry.frame"
        | "input.accepted"
        | "computer.label.updated"
        | "rate_limits.updated" => Ok(Event::Notice),
        _ => Err(26),
    }
}
fn message(event: Option<RtcEvent>) -> Check<Value> {
    let Some(RtcEvent::DataMessage(text)) = event else {
        return Err(12);
    };
    serde_json::from_str(&text).map_err(|_| 21)
}
async fn wait_created(rx: &mut mpsc::Receiver<RtcEvent>, answer: &Value) -> Check<()> {
    let until = tokio::time::Instant::now() + SECOND * 8;
    loop {
        let msg = message(
            tokio::time::timeout_at(until, rx.recv())
                .await
                .map_err(|_| 28u8)?,
        )?;
        match classify(&msg, answer)? {
            Event::Created => return Ok(()),
            Event::Commands => return Err(27),
            _ => continue,
        }
    }
}
fn append(data: &[u8]) -> Check<String> {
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
    Ok(json!({"type":"input.text.append","event_id":format!("evt_{}",&id[..12]),"source":"typed","text":text}).to_string())
}

#[derive(Default)]
struct Stream {
    acc: CommandAccumulator,
    open: HashMap<String, (Instant, usize)>,
    used: HashSet<String>,
    seq: Option<u64>,
}
impl Stream {
    fn ingest(&mut self, msg: &Value) -> Check<Option<Vec<u8>>> {
        let updates = msg["updates"]
            .as_array()
            .filter(|u| !u.is_empty() && u.len() <= 64)
            .ok_or(31u8)?;
        let seq = msg["batch_seq"]
            .as_u64()
            .filter(|n| *n <= i64::MAX as u64)
            .ok_or(31u8)?;
        if self.seq.is_some_and(|last| last > seq) {
            return Err(31);
        }
        self.seq = Some(seq);
        for u in updates {
            let id = u["command_id"]
                .as_str()
                .filter(|s| !s.is_empty() && s.len() <= 128)
                .ok_or(31u8)?;
            if self.used.contains(id) || self.used.len() >= 4096 {
                return Err(31);
            }
            match u["op"].as_str() {
                Some("cancelled") => return Err(50),
                Some("begin") => {
                    if self.open.len() >= 16
                        || self.open.insert(id.into(), (Instant::now(), 0)).is_some()
                    {
                        return Err(31);
                    }
                }
                Some("delta") => {
                    let (start, n) = self.open.get_mut(id).ok_or(31u8)?;
                    *n += u["append"].as_str().ok_or(31u8)?.len();
                    if *n > 8192 || start.elapsed() >= SECOND * 5 {
                        return Err(31);
                    }
                }
                Some("ready") => {
                    if self
                        .open
                        .remove(id)
                        .is_some_and(|(start, _)| start.elapsed() >= SECOND * 5)
                    {
                        return Err(31);
                    }
                    self.used.insert(id.into());
                }
                _ => return Err(31),
            }
        }
        // Retain begin/delta on the internal pipe so the host fences the *first*
        // fragment against a new instruction or foreground, not just the final ready.
        let mut ready = self.acc.ingest(msg).into_iter();
        let mut items = Vec::with_capacity(updates.len());
        for update in updates {
            if update["op"] != "ready" {
                items.push(update.clone());
                continue;
            }
            let c = ready.next().ok_or(31u8)?;
            if update["command_id"] != c.command_id || c.batch_seq != seq as i64 {
                return Err(31);
            }
            let k = c.command["type"].as_str().ok_or(31u8)?;
            if matches!(k.strip_prefix("computer.").unwrap_or(k), "stop" | "hangup") {
                return Err(50);
            }
            items.push(json!({"op":"ready","command_id":c.command_id,"command":c.command}));
        }
        let data = json!({"type":"computer.commands","batch_seq":seq,"updates":items})
            .to_string()
            .into_bytes();
        if data.len() > 65536 {
            return Err(31);
        }
        Ok(Some(data))
    }
}

fn emit(kind: u8, data: &[u8]) -> Check<()> {
    reply(kind, data).map_err(|_| 31)
}
pub async fn run(mut rx: mpsc::Receiver<Packet>) -> Check<()> {
    let Some((b'P', config)) = timeout(SECOND * 8, rx.recv()).await.map_err(|_| 1u8)? else {
        return Err(1);
    };
    let cfg: Value = serde_json::from_slice(&config).map_err(|_| 1u8)?;
    let path = Path::new(cfg["runtime"].as_str().ok_or(32u8)?);
    let voice = cfg["voice"].as_bool().ok_or(1u8)?;
    let model = cfg["model"].as_str().ok_or(1u8)?;
    let effort = cfg["effort"].as_str().ok_or(1u8)?;
    let prompt = cfg["task"].as_str().unwrap_or_default();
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
    wait_created(&mut events, &answer).await?;
    if rtc.shared().closed.load(Ordering::Acquire) {
        return Err(12);
    }
    emit(b'R', &[])?;
    let mut stream = Stream::default();
    let mut pcm = voice::VoicePackets::default();
    let mut size = None;
    let mut previous = 0;
    let mut inspect = false;
    let mut expires = tokio::time::Instant::now() + SECOND * 30;
    loop {
        if rtc.shared().closed.load(Ordering::Acquire) {
            return Err(12);
        }
        tokio::select! {
            _=tokio::time::sleep_until(expires)=>return Err(19),
            event=events.recv()=>{
                let msg=message(event)?;
                match classify(&msg,&answer)? {
                    Event::Notice=>{}, Event::Inspect=>inspect=true, Event::Created=>return Err(30),
                    Event::Commands=>if let Some(batch)=stream.ingest(&msg)?{emit(b'D',&batch)?;},
                }
            }
            packet=rx.recv()=>{
                expires=tokio::time::Instant::now()+SECOND*30;
                if rtc.shared().closed.load(Ordering::Acquire) { return Err(12); }
                match packet.ok_or(14u8)? {
                    (b'Q',_)=>{drop(rtc);emit(b'q',&[])?;return Ok(());},
                    (b'V',data) if data.len()>16=>{
                        let stamp=i64::from_le_bytes(data[..8].try_into().unwrap());
                        let w=i32::from_le_bytes(data[8..12].try_into().unwrap());
                        let h=i32::from_le_bytes(data[12..16].try_into().unwrap());
                        if stamp<=previous || !(64..=1280).contains(&w) || !(64..=1280).contains(&h){return Err(15);}
                        if size.is_none(){if !rtc.configure_video(w,h){return Err(15);}size=Some((w,h));}
                        if size!=Some((w,h)){return Err(15);}
                        let (hdr,body,idr)=video::split_sps_pps_and_slice(&data[16..]);
                        if body.is_empty() || (previous==0 && !idr){return Err(15);}
                        rtc.push_video(&hdr,&body,w,h,idr);previous=stamp;
                        let force=rtc.take_keyframe_request() || inspect;inspect=false;
                        emit(if force {b'F'}else{b'f'},&[])?;
                    }
                    (b'M',mut data) if voice && previous>0=>{
                        let packet=pcm.packet(&mut data,voice::now_ms().map_err(|_|16u8)?);data.fill(0);
                        let mut sent=false;
                        if let Some(mut samples)=packet.map_err(|_|16u8)? {
                            sent=rtc.audio_ready() && rtc.push_audio_pcm16_48k_mono(&samples);samples.fill(0);
                        }
                        emit(if sent {b'm'}else{b'x'},&[])?;
                    }
                    (b'I',data)=>{if !rtc.send_json(&append(&data)?){return Err(17);}emit(b'i',&[])?;}
                    (b'K',data)=>{if !rtc.send_json(&executor::complete(&data).ok_or(18u8)?){return Err(18);}emit(b'B',&[])?;}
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
    fn upstream_bootstrap_contract() {
        let request = signaling::build_bootstrap_payload("", "offer", "sd-fast", "low");
        assert_eq!(request["session"]["input"], json!([]));
        assert_eq!(
            request["session"]["computer"],
            json!({"platform":"windows","inspect":true,"reasoning_effort":"low","command_extensions":["confirm"],"previews":["label_text"],"keyboard":{"keys":["alt","backspace","ctrl","delete","down","end","enter","escape","home","left","pagedown","pageup","right","shift","space","tab","up","win"]},"drawing":{"supported":["canvas","ink"]},"timing":{"sleep_mode":"elapsed_credit","client_monotonic":true,"client_action_freshness":true}})
        );
        assert_eq!(
            request["transport"],
            json!({"type":"webrtc","dcid":0,"sdp":"offer","instant_connect":true})
        );
        assert_eq!(
            signaling::build_bootstrap_payload("test", "offer", "sd-fast", "low")["session"]["input"]
                [0]["content"][0]["text"],
            "test"
        );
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
            let bytes = s
                .ingest(&json!({"batch_seq":7,"updates":[u]}))
                .unwrap()
                .unwrap();
            let packet: Value = serde_json::from_slice(&bytes).unwrap();
            assert_eq!(packet["batch_seq"], 7);
            assert_eq!(packet["updates"][0]["op"], op);
            if op == "ready" {
                assert_eq!(packet["updates"][0]["command"]["text"], "one");
            }
        }
        let old = json!({"batch_seq":6,"updates":[{"op":"ready","command_id":"x","command":{"type":"click"}}]});
        assert_eq!(s.ingest(&old), Err(31));
        let cancelled = json!({"batch_seq":8,"updates":[{"op":"cancelled","command_id":"c"}]});
        assert_eq!(s.ingest(&cancelled), Err(50));
        let stop = json!({"batch_seq":9,"updates":[{"op":"ready","command_id":"a","command":{"type":"click"}},
            {"op":"ready","command_id":"b","command":{"type":"computer.hangup"}}]});
        assert_eq!(s.ingest(&stop), Err(50));
    }

    #[tokio::test]
    async fn native_session_and_steering() {
        let answer = json!({"id":"test","model":"sd-fast"});
        let (tx, mut rx) = mpsc::channel(4);
        for event in [
            json!({"type":"computer.inspect.started"}),
            json!({"type":"session.created","session":{"id":"test"}}),
        ] {
            tx.send(RtcEvent::DataMessage(event.to_string()))
                .await
                .unwrap();
        }
        assert!(wait_created(&mut rx, &answer).await.is_ok());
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
                serde_json::from_str(&append(raw.to_string().as_bytes()).unwrap()).unwrap();
            assert_eq!(out["text"], text);
            assert_eq!(out["event_id"], "evt_1234567890ab");
        }
        let mut stream = Stream::default();
        let move_event = json!({"batch_seq":1,"updates":[{"op":"ready","command_id":"a","command":{"type":"computer.move","x":21,"y":30}}]});
        assert!(stream.ingest(&move_event).unwrap().is_some());
        assert!(stream.ingest(&move_event).is_err());
        let (hdr, body, idr) =
            video::split_sps_pps_and_slice(&[0, 0, 0, 1, 103, 1, 0, 0, 1, 104, 2, 0, 0, 1, 101, 3]);
        assert!(idr && !hdr.is_empty() && !body.is_empty());
        let result=executor::complete(br#"{"type":"computer.command.results","results":[{"command_id":"a","status":"succeeded","output":{"review":"elapsed"}}]}"#).unwrap();
        assert!(result.contains("elapsed"));
    }
}
