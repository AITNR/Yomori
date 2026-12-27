//! Sandboxed media peer. No credentials, desktop access, model tools or input APIs.
mod voice;
use serde_json::Value;
use std::{
    io::{self, Read, Write},
    sync::Arc,
    time::Duration,
};
use tokio::{
    sync::{mpsc, oneshot, watch},
    time::timeout,
};
use webrtc::{
    api::{
        APIBuilder,
        interceptor_registry::register_default_interceptors,
        media_engine::{MIME_TYPE_H264, MIME_TYPE_OPUS, MediaEngine},
        setting_engine::SettingEngine,
    },
    data_channel::{RTCDataChannel, data_channel_init::RTCDataChannelInit},
    interceptor::registry::Registry,
    media::Sample,
    peer_connection::{
        RTCPeerConnection, peer_connection_state::RTCPeerConnectionState as State,
        sdp::session_description::RTCSessionDescription,
    },
    rtp_transceiver::{
        RTCRtpTransceiverInit,
        rtp_codec::{RTCRtpCodecCapability, RTCRtpCodecParameters, RTPCodecType},
        rtp_transceiver_direction::RTCRtpTransceiverDirection,
    },
    track::track_local::track_local_static_sample::TrackLocalStaticSample,
};
type Packet = (u8, Vec<u8>);
type Result<T> = std::result::Result<T, ()>;
const SECOND: Duration = Duration::from_secs(1);

fn read_packet(input: &mut impl Read) -> Result<Packet> {
    let mut header = [0; 5];
    input.read_exact(&mut header).map_err(|_| ())?;
    let limit = match header[0] {
        b'P' => 1,
        b'M' => voice::PACKET_SIZE,
        b'A' => 262144,
        b'K' => 16384,
        b'I' => 16384,
        b'H' => 1,
        b'V' => 2_097_152,
        _ => return Err(()),
    };
    let n = u32::from_le_bytes(header[1..].try_into().unwrap()) as usize;
    if n == 0 || n > limit || (header[0] == b'M' && n != voice::PACKET_SIZE) {
        return Err(());
    }
    let mut data = vec![0; n];
    input.read_exact(&mut data).map_err(|_| ())?;
    Ok((header[0], data))
}
fn reply(kind: u8, data: &[u8]) -> Result<()> {
    if data.len() > 131072 {
        return Err(());
    }
    let mut out = io::stdout().lock();
    out.write_all(&[kind])
        .and_then(|_| out.write_all(&(data.len() as u32).to_le_bytes()))
        .and_then(|_| out.write_all(data))
        .and_then(|_| out.flush())
        .map_err(|_| ())
}
struct Peer {
    pc: RTCPeerConnection,
    track: Arc<TrackLocalStaticSample>,
    mic: Option<Arc<TrackLocalStaticSample>>,
    dc: Arc<RTCDataChannel>,
    events: mpsc::Receiver<bytes::Bytes>,
    opened: oneshot::Receiver<()>,
    closed: watch::Receiver<bool>,
}
// Inactive for text and connection tests. Voice only sends local Opus, never receives remote audio.
fn audio_direction(sdp: &str, voice: bool, answer: bool) -> bool {
    let expected = if !voice {
        "a=inactive"
    } else if answer {
        "a=recvonly"
    } else {
        "a=sendonly"
    };
    let mut audio = false;
    let mut seen = false;
    let mut directed = false;
    let mut rejected = false;
    let mut opus = false;
    let mut payloads: Vec<&str> = Vec::new();
    for line in sdp.lines().map(str::trim) {
        if let Some(media) = line.strip_prefix("m=") {
            let mut tokens = media.split_ascii_whitespace();
            audio = tokens.next() == Some("audio");
            if audio {
                let Some(port) = tokens.next().and_then(|s| s.parse::<u16>().ok()) else { return false; };
                rejected = port == 0;
                if seen || (rejected && (!answer || voice)) { return false; }
                seen = true;
                payloads = tokens.skip(1).collect();
                if payloads.is_empty() { return false; }
            }
        } else if audio {
            if matches!(line, "a=inactive" | "a=sendrecv" | "a=sendonly" | "a=recvonly") {
                if directed || line != expected { return false; }
                directed = true;
            }
            if !voice || answer {
                let key = line.split(':').next().unwrap_or_default().to_ascii_lowercase();
                if key.starts_with("a=ssrc") || key == "a=msid" { return false; }
            }
            if let Some(mapping) = line.strip_prefix("a=rtpmap:") {
                let mut parts = mapping.split_ascii_whitespace();
                if let (Some(pt), Some(codec), None) = (parts.next(), parts.next(), parts.next()) {
                    opus |= pt.bytes().all(|b| b.is_ascii_digit()) && payloads.contains(&pt) && codec.eq_ignore_ascii_case("opus/48000/2");
                }
            }
        }
    }
    seen && directed && (rejected || opus)
}
async fn offer(local: bool, voice: bool) -> Result<(Peer, String)> {
    let mut media = MediaEngine::default();
    let cap = RTCRtpCodecCapability {
        mime_type: MIME_TYPE_H264.to_owned(),
        clock_rate: 90000,
        sdp_fmtp_line: "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f"
            .into(),
        ..Default::default()
    };
    media
        .register_codec(
            RTCRtpCodecParameters {
                capability: cap.clone(),
                payload_type: 102,
                ..Default::default()
            },
            RTPCodecType::Video,
        )
        .map_err(|_| ())?;
    let opus_cap = RTCRtpCodecCapability {
        mime_type: MIME_TYPE_OPUS.into(),
        clock_rate: 48000,
        channels: 2,
        sdp_fmtp_line: "minptime=10;useinbandfec=1".into(),
        ..Default::default()
    };
    media
        .register_codec(
            RTCRtpCodecParameters {
                capability: opus_cap.clone(),
                payload_type: 111,
                ..Default::default()
            },
            RTPCodecType::Audio,
        )
        .map_err(|_| ())?;
    let registry = register_default_interceptors(Registry::new(), &mut media).map_err(|_| ())?;
    let mut settings = SettingEngine::default();
    if local {
        settings.set_include_loopback_candidate(true);
        settings.set_ip_filter(Box::new(|ip| ip.is_loopback()));
    }
    let api = APIBuilder::new()
        .with_media_engine(media)
        .with_setting_engine(settings)
        .with_interceptor_registry(registry)
        .build();
    let pc = api
        .new_peer_connection(Default::default())
        .await
        .map_err(|_| ())?;
    let track = Arc::new(TrackLocalStaticSample::new(
        cap,
        "video".into(),
        "window".into(),
    ));
    let trans = pc
        .add_transceiver_from_track(
            track.clone(),
            Some(RTCRtpTransceiverInit {
                direction: RTCRtpTransceiverDirection::Sendonly,
                send_encodings: vec![],
            }),
        )
        .await
        .map_err(|_| ())?;
    let sender = trans.sender().await;
    tokio::spawn(async move { while sender.read_rtcp().await.is_ok() {} });
    let mic = if voice {
        let mic = Arc::new(TrackLocalStaticSample::new(
            opus_cap,
            "voice".into(),
            "window".into(),
        ));
        let audio = pc
            .add_transceiver_from_track(
                mic.clone(),
                Some(RTCRtpTransceiverInit {
                    direction: RTCRtpTransceiverDirection::Sendonly,
                    send_encodings: vec![],
                }),
            )
            .await
            .map_err(|_| ())?;
        let sender = audio.sender().await;
        tokio::spawn(async move { while sender.read_rtcp().await.is_ok() {} });
        Some(mic)
    } else {
        // webrtc 0.14 has no inactive constructor. Recvonly creates a sender without a
        // track. Disable it in both directions before creating any description or channel.
        let audio = pc
            .add_transceiver_from_kind(
                RTPCodecType::Audio,
                Some(RTCRtpTransceiverInit {
                    direction: RTCRtpTransceiverDirection::Recvonly,
                    send_encodings: vec![],
                }),
            )
            .await
            .map_err(|_| ())?;
        audio
            .set_direction(RTCRtpTransceiverDirection::Inactive)
            .await;
        if audio.direction() != RTCRtpTransceiverDirection::Inactive
            || audio.sender().await.track().await.is_some()
        {
            return Err(());
        }
        None
    };
    let dc = pc
        .create_data_channel(
            "oai-events",
            Some(RTCDataChannelInit {
                ordered: Some(true),
                negotiated: Some(0),
                ..Default::default()
            }),
        )
        .await
        .map_err(|_| ())?;
    let (tx, events) = mpsc::channel(16);
    let (up, opened) = oneshot::channel();
    let (fail, closed) = watch::channel(false);
    dc.on_open(Box::new(move || {
        Box::pin(async move {
            let _ = up.send(());
        })
    }));
    let f = fail.clone();
    dc.on_close(Box::new(move || {
        let _ = f.send(true);
        Box::pin(async {})
    }));
    let f = fail.clone();
    dc.on_error(Box::new(move |_| {
        let _ = f.send(true);
        Box::pin(async {})
    }));
    let f = fail.clone();
    pc.on_peer_connection_state_change(Box::new(move |state| {
        if matches!(state, State::Disconnected | State::Failed | State::Closed) {
            let _ = f.send(true);
        }
        Box::pin(async {})
    }));
    dc.on_message(Box::new(move |m| {
        if m.data.is_empty() || m.data.len() > 65536 || tx.try_send(m.data).is_err() {
            let _ = fail.send(true);
        }
        Box::pin(async {})
    }));
    let mut gathered = pc.gathering_complete_promise().await;
    pc.set_local_description(pc.create_offer(None).await.map_err(|_| ())?)
        .await
        .map_err(|_| ())?;
    let _ = timeout(SECOND * 8, gathered.recv()).await.map_err(|_| ())?;
    let sdp = pc.local_description().await.ok_or(())?.sdp;
    if !audio_direction(&sdp, voice, false)
        || !sdp.contains("m=video")
        || !sdp.contains("m=application")
        || !sdp.contains("a=sendonly")
        || !dc.ordered()
        || dc.id() != 0
        || !dc.negotiated()
    {
        return Err(());
    }
    Ok((
        Peer {
            pc,
            track,
            mic,
            dc,
            events,
            opened,
            closed,
        },
        sdp,
    ))
}
#[derive(Debug, PartialEq, Eq)]
enum Event { Created, Notice, Commands }

// Only known non-action notifications may be ignored. All error paths return a
// fixed class, never the event type, model response, SDP or an identifier.
fn classify(bytes: &[u8], answer: &Value) -> std::result::Result<Event, u8> {
    let v: Value = serde_json::from_slice(bytes).map_err(|_| 21u8)?;
    let id = answer["id"].as_str().filter(|s| !s.is_empty()).ok_or(22u8)?;
    if v.get("session_id").is_some_and(|x| x.as_str() != Some(id)) { return Err(22); }
    if v.get("error").is_some_and(|e| !e.is_null()) { return Err(24); }
    let kind = v["type"].as_str().ok_or(21u8)?;
    match kind {
        "session.created" | "session.updated" => {
            let session = &v["session"];
            if !session.is_object() || session.get("id").is_some_and(|x| x.as_str() != Some(id))
                || (kind == "session.created" && session["id"].as_str() != Some(id)) { return Err(22); }
            if session.get("type").is_some_and(|x| x != "skydive")
                || session.get("model").is_some_and(|x| x != &answer["model"]) { return Err(23); }
            Ok(if kind == "session.created" { Event::Created } else { Event::Notice })
        }
        "computer.commands" => Ok(Event::Commands),
        "computer.inspect.started" | "computer.inspect.completed" | "telemetry.frame" |
        "input.accepted" | "computer.label.updated" | "rate_limits.updated" => Ok(Event::Notice),
        "error" | "session.error" => Err(24),
        k if k.starts_with("computer.safety.") || k.starts_with("safety.") => Err(25),
        _ => Err(26),
    }
}

async fn wait_created(peer: &mut Peer, answer: &Value) -> std::result::Result<(), u8> {
    let until = tokio::time::Instant::now() + SECOND * 8;
    loop {
        tokio::select! { biased;
            _ = peer.closed.changed() => return Err(12),
            _ = tokio::time::sleep_until(until) => return Err(28),
            event = peer.events.recv() => match classify(&event.ok_or(29u8)?, answer)? {
                Event::Created => return Ok(()),
                Event::Notice => continue,
                Event::Commands => return Err(27),
            }
        }
    }
}
fn checked_append(data: Vec<u8>) -> Result<String> {
    let text = String::from_utf8(data).map_err(|_| ())?;
    let v: Value = serde_json::from_str(&text).map_err(|_| ())?;
    let id = v["event_id"].as_str().and_then(|s| s.strip_prefix("evt_")).ok_or(())?;
    let message = v["text"].as_str().ok_or(())?;
    if v.as_object().is_none_or(|o| o.len() != 4) || v["type"] != "input.text.append" || v["source"] != "typed"
        || id.len() != 32 || !id.bytes().all(|b| b.is_ascii_hexdigit())
        || message.trim().is_empty() || message.encode_utf16().count() > 1500 || message.chars().any(|ch| ch.is_control() && ch != '\n') {
        return Err(());
    }
    Ok(v.to_string())
}
// Only numeric stages cross the sandbox boundary on failure. Never return the
// remote description, ICE addresses, decoded data messages or library errors.
async fn run(mut rx: mpsc::Receiver<Packet>, stage: &mut u8) -> Result<()> {
    *stage = 1;
    let voice = match timeout(SECOND * 8, rx.recv()).await.map_err(|_| ())? {
        Some((b'P', mode)) if mode.as_slice() == [0] => false,
        Some((b'P', mode)) if mode.as_slice() == [1] => true,
        _ => return Err(()),
    };
    *stage = 2;
    let (mut peer, sdp) = offer(false, voice).await?;
    reply(b'O', sdp.as_bytes())?;
    *stage = 3;
    let Some((b'A', bytes)) = timeout(SECOND * 45, rx.recv()).await.map_err(|_| ())? else {
        return Err(());
    };
    *stage = 4;
    let answer: Value = serde_json::from_slice(&bytes).map_err(|_| ())?;
    *stage = 5;
    let remote = answer["sdp"]
        .as_str()
        .filter(|s| audio_direction(s, voice, true))
        .ok_or(())?;
    *stage = 6;
    let desc = RTCSessionDescription::answer(remote.to_owned()).map_err(|_| ())?;
    *stage = 7;
    timeout(SECOND * 6, peer.pc.set_remote_description(desc)).await.map_err(|_| ())?.map_err(|_| ())?;
    *stage = 8;
    // Let transient network negotiation finish within the controller's outer budget.
    tokio::select! {
        biased;
        _ = peer.closed.changed() => { *stage = 9; return Err(()); }
        opened = &mut peer.opened => { if opened.is_err() { *stage = 10; return Err(()); } }
        _ = tokio::time::sleep(SECOND * 30) => return Err(()),
    }
    if *peer.closed.borrow() { *stage = 9; return Err(()); }
    if let Err(code) = wait_created(&mut peer, &answer).await {
        *stage = code;
        return Err(());
    }
    *stage = 11;
    reply(b'R', &[])?;
    let mut previous = None;
    let mut encoder = voice::VoiceEncoder::default();
    let mut expires = tokio::time::Instant::now() + SECOND * 30;
    loop {
        tokio::select! {biased;
         _=peer.closed.changed()=>{*stage=12;return Err(())},
         _=tokio::time::sleep_until(expires)=>{*stage=19;return Err(())}
         event=peer.events.recv()=>{
          *stage=29;
          let msg=event.ok_or(())?;
          match classify(&msg,&answer) {
           Ok(Event::Notice)=>{},
           Ok(Event::Created)=>{*stage=30;return Err(())},
           Ok(Event::Commands)=>{*stage=31;reply(b'D',&msg)?;},
           Err(code)=>{*stage=code;return Err(())},
          }
         }
         packet=rx.recv()=>{*stage=14;expires=tokio::time::Instant::now()+SECOND*30;match packet.ok_or(())?{
          (b'H',data) if data.as_slice()==[0]=>{previous=None;reply(b'h',&[])?;}
          (b'V',data) if data.len()>=13 && matches!(&data[8..],[0,0,1,..]|[0,0,0,1,..])=>{
           *stage=15;
           let stamp=u64::from_le_bytes(data[..8].try_into().unwrap());
           let elapsed=stamp.checked_sub(previous.unwrap_or(stamp.saturating_sub(100))).ok_or(())?;
           if !(1..=25000).contains(&elapsed){return Err(());}
           let sample=Sample{data:bytes::Bytes::from(data).slice(8..),duration:Duration::from_millis(elapsed),..Default::default()};
           timeout(SECOND,peer.track.write_sample(&sample)).await.map_err(|_|())?.map_err(|_|())?;
           previous=Some(stamp);reply(b'F',&[])?;
          }
          (b'M',mut data) if previous.is_some() && voice=>{
           *stage=16;
           let sample=encoder.packet(&mut data,voice::now_ms()?);
           data.fill(0);
           if let Some(s)=sample? {
            let track=peer.mic.as_ref().ok_or(())?;
            timeout(Duration::from_millis(300),track.write_sample(&s)).await.map_err(|_|())?.map_err(|_|())?;
            reply(b'm',&[])?;
           } else {reply(b'x',&[])?;}
          }
          (b'I',data) if previous.is_some()=>{
           *stage=17;
           let msg=checked_append(data)?;
           timeout(SECOND,peer.dc.send_text(msg)).await.map_err(|_|())?.map_err(|_|())?;
           reply(b'i',&[])?;
          }
          (b'K',data) if previous.is_some()=>{
           *stage=18;
           let msg=String::from_utf8(data).map_err(|_|())?;
           let v:Value=serde_json::from_str(&msg).map_err(|_|())?;
           if v["type"]!="computer.command.results" {return Err(());}
           timeout(SECOND,peer.dc.send_text(msg)).await.map_err(|_|())?.map_err(|_|())?;
           reply(b'B',&[])?;
          }
          _=>return Err(())
         }}
        }
    }
}
#[tokio::main(worker_threads = 2)]
async fn main() {
    std::panic::set_hook(Box::new(|_| {}));
    let (tx, rx) = mpsc::channel(1);
    std::thread::spawn(move || {
        let mut input = io::stdin().lock();
        while let Ok(p) = read_packet(&mut input) {
            if tx.blocking_send(p).is_err() {
                return;
            }
        }
        std::process::exit(2);
    });
    let mut stage = 1;
    // Lifetime is bounded by the owning job and active IPC watchdog. An idle
    // console renews only via local H packets, never via unsolicited remote traffic.
    if run(rx, &mut stage).await.is_ok() { return; }
    let code = stage;
    let _ = reply(b'E', &[code]);
    std::process::exit(1);
}

#[cfg(test)]
mod tests {
    use super::*;
    #[tokio::test]
    async fn loopback_video_offer_only() {
        let (peer, s) = offer(true, false).await.unwrap();
        assert!(
            s.to_lowercase().contains("h264/90000")
                && audio_direction(&s, false, false)
                && s.to_lowercase().contains("opus/48000/2")
                && s.contains("a=sendonly")
        );
        peer.pc.close().await.unwrap();
    }
    #[tokio::test]
    async fn negotiated_command_and_result_loopback() {
        timeout(SECOND * 25, async {
            let (mut client, sdp) = offer(true,false).await.unwrap();
            let mut media = MediaEngine::default();
            media.register_default_codecs().unwrap();
            let mut local = SettingEngine::default();
            local.set_include_loopback_candidate(true);
            local.set_ip_filter(Box::new(|ip| ip.is_loopback()));
            let server = APIBuilder::new().with_setting_engine(local).with_media_engine(media).build()
                .new_peer_connection(Default::default()).await.unwrap();
            let dc = server.create_data_channel("oai-events",Some(RTCDataChannelInit{ordered:Some(true),negotiated:Some(0),..Default::default()})).await.unwrap();
            let (send,mut received)=mpsc::channel(1);
            dc.on_message(Box::new(move|m|{send.try_send(m.data).unwrap();Box::pin(async{})}));
            let (online,up)=oneshot::channel();
            dc.on_open(Box::new(move||Box::pin(async move{online.send(()).unwrap();})));
            server.set_remote_description(RTCSessionDescription::offer(sdp).unwrap()).await.unwrap();
            let mut gathered=server.gathering_complete_promise().await;
            server.set_local_description(server.create_answer(None).await.unwrap()).await.unwrap();
            let _=gathered.recv().await;
            let answer=server.local_description().await.unwrap();
            assert!(audio_direction(&answer.sdp,false,true) && answer.sdp.contains("a=recvonly"));
            client.pc.set_remote_description(answer).await.unwrap();
            let mut count = 0;
            for trans in client.pc.get_transceivers().await {
                if trans.kind() == RTPCodecType::Audio {
                    count+=1;
                    assert_eq!(trans.current_direction(),RTCRtpTransceiverDirection::Inactive);
                    assert!(trans.sender().await.track().await.is_none());
                }
            }
            assert_eq!(count,1);
            (&mut client.opened).await.unwrap();up.await.unwrap();
            dc.send_text(r#"{"type":"computer.inspect.started"}"#).await.unwrap();
            dc.send_text(r#"{"type":"session.created","session":{"id":"loopback"}}"#).await.unwrap();
            wait_created(&mut client,&serde_json::json!({"id":"loopback"})).await.unwrap();
            let command=r#"{"type":"computer.commands","batch_seq":1,"updates":[{"op":"ready","command_id":"one","command":{"type":"stop"}}]}"#;
            dc.send_text(command).await.unwrap();
            let msg=client.events.recv().await.unwrap();
            assert_eq!(msg.as_ref(),command.as_bytes());
            assert_eq!(classify(&msg,&serde_json::json!({"id":"loopback"})),Ok(Event::Commands));
            let result=r#"{"type":"computer.command.results","results":[{"command_id":"one","status":"succeeded"}]}"#;
            client.dc.send_text(result).await.unwrap();
            assert_eq!(received.recv().await.unwrap().as_ref(),result.as_bytes());
            let typed=serde_json::json!({"type":"input.text.append","event_id":"evt_1234567890abcdef1234567890abcdef","source":"typed","text":"correction"});
            let append=checked_append(typed.to_string().into_bytes()).unwrap();
            client.dc.send_text(append).await.unwrap();
            assert_eq!(serde_json::from_slice::<Value>(&received.recv().await.unwrap()).unwrap(),typed);
            let another=serde_json::json!({"type":"input.text.append","event_id":"evt_2234567890abcdef1234567890abcdef","source":"typed","text":"第二条"});
            client.dc.send_text(checked_append(another.to_string().into_bytes()).unwrap()).await.unwrap();
            assert_eq!(serde_json::from_slice::<Value>(&received.recv().await.unwrap()).unwrap(),another);
            assert!(checked_append(result.as_bytes().to_vec()).is_err());
            client.pc.close().await.unwrap();server.close().await.unwrap();
        }).await.unwrap();
    }
    #[test]
    fn session_binding() {
        let a = serde_json::json!({"id":"abc","model":"sd-fast"});
        assert_eq!(classify(br#"{"type":"session.created","session":{"id":"abc"}}"#, &a), Ok(Event::Created));
        assert_eq!(classify(br#"{"type":"computer.inspect.started"}"#, &a), Ok(Event::Notice));
        assert_eq!(classify(br#"{"type":"session.created","session":{"id":"b"}}"#, &a), Err(22));
        assert_eq!(classify(br#"{"type":"session.updated","session":{"model":"other"}}"#, &a), Err(23));
        assert_eq!(classify(br#"{"type":"computer.safety.started"}"#, &a), Err(25));
        assert_eq!(classify(br#"{"type":"error"}"#, &a), Err(24));
        assert_eq!(classify(br#"{"type":"unknown"}"#, &a), Err(26));
        assert_eq!(classify(br#"{"type":"computer.commands","session_id":"abc"}"#, &a), Ok(Event::Commands));
    }
    #[test]
    fn audio_placeholder_cannot_send_or_receive() {
        let valid = "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=rtpmap:111 opus/48000/2\r\na=inactive\r\nm=video 9 UDP/TLS/RTP/SAVPF 102\r\na=sendonly\r\n";
        assert!(audio_direction(valid, false, false));
        assert!(audio_direction(&valid.replace("111 opus", "111  OPUS"), false, true));
        assert!(!audio_direction(&valid.replace("111 opus", "110 opus"), false, true));
        assert!(!audio_direction(&valid.replace("a=inactive", "a=inactive\r\na=SSRC:1"), false, true));
        assert!(audio_direction(&valid.replace("audio 9", "audio 0"), false, true));
        assert!(!audio_direction(&valid.replace("audio 9", "audio 0"), false, false));
        for line in [
            "",
            "a=sendrecv",
            "a=recvonly",
            "a=sendonly",
            "a=inactive\r\na=sendonly",
            "a=inactive\r\na=ssrc:1",
            "a=inactive\r\na=msid:a b",
            "a=inactive\r\na=inactive",
        ] {
            assert!(!audio_direction(
                &valid.replace("a=inactive", line),
                false,
                false
            ));
        }
        assert!(!audio_direction(&valid.repeat(2), false, false));
        assert!(read_packet(&mut &b"M\x01\0\0\0a"[..]).is_err());
    }
    #[tokio::test]
    async fn voice_opus_rtp_loopback_without_device() {
        timeout(SECOND * 25, async {
            let (mut client, sdp) = offer(true, true).await.unwrap();
            assert!(audio_direction(&sdp, true, false) && !audio_direction(&sdp, false, false));
            let mut media = MediaEngine::default();
            media.register_default_codecs().unwrap();
            let mut local = SettingEngine::default();
            local.set_include_loopback_candidate(true);
            local.set_ip_filter(Box::new(|ip| ip.is_loopback()));
            let server = APIBuilder::new()
                .with_media_engine(media)
                .with_setting_engine(local)
                .build()
                .new_peer_connection(Default::default())
                .await
                .unwrap();
            let _dc = server
                .create_data_channel(
                    "oai-events",
                    Some(RTCDataChannelInit {
                        ordered: Some(true),
                        negotiated: Some(0),
                        ..Default::default()
                    }),
                )
                .await
                .unwrap();
            let (tx, mut rx) = mpsc::channel(4);
            server.on_track(Box::new(move |track, _, _| {
                let tx = tx.clone();
                Box::pin(async move {
                    if track.kind() == RTPCodecType::Audio {
                        if let Ok((packet, _)) = track.read_rtp().await {
                            let _ = tx.send(packet.payload).await;
                        }
                    }
                })
            }));
            server
                .set_remote_description(RTCSessionDescription::offer(sdp).unwrap())
                .await
                .unwrap();
            let mut gathered = server.gathering_complete_promise().await;
            server
                .set_local_description(server.create_answer(None).await.unwrap())
                .await
                .unwrap();
            let _ = gathered.recv().await;
            let answer = server.local_description().await.unwrap();
            assert!(
                audio_direction(&answer.sdp, true, true)
                    && !audio_direction(&answer.sdp, false, true)
            );
            assert!(!audio_direction(
                &answer.sdp.replace("a=recvonly", "a=sendrecv"),
                true,
                true
            ));
            client.pc.set_remote_description(answer).await.unwrap();
            (&mut client.opened).await.unwrap();
            let mut enc = voice::VoiceEncoder::default();
            for i in 1..=8 {
                let mut packet = voice::fixture(1, i, 1000);
                let sample = enc.packet(&mut packet, 1000).unwrap().unwrap();
                client
                    .mic
                    .as_ref()
                    .unwrap()
                    .write_sample(&sample)
                    .await
                    .unwrap();
                tokio::time::sleep(Duration::from_millis(20)).await;
            }
            let payload = rx.recv().await.unwrap();
            let mut decoded = [0i16; 960];
            let mut decoder = opus::Decoder::new(48000, opus::Channels::Mono).unwrap();
            assert_eq!(decoder.decode(&payload, &mut decoded, false).unwrap(), 960);
            assert!(decoded.iter().any(|x| *x != 0));
            client.pc.close().await.unwrap();
            server.close().await.unwrap();
        })
        .await
        .unwrap();
    }
    #[test]
    fn bounded_input() {
        for bytes in [b"V\xff\xff\xff\xff", b"T\x01\0\0\0", b"K\0\0\0\0"] {
            assert!(read_packet(&mut &bytes[..]).is_err());
        }
    }
}
