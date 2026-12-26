//! One observation per AppContainer. Inherited anonymous pipes only. No auth, capture or input API.
use opendyv_protocol::{ClientEvent, CommandUpdateOp, DATACHANNEL_ID, ServerEvent};
use opendyv_transceiver::{PeerConfig, TransceiverPeer};
use serde_json::Value;
use std::{
    collections::HashSet,
    io::{self, Read, Write},
    time::Duration,
};
use tokio::{sync::mpsc, time::timeout};

type Packet = (u8, Vec<u8>);
type Result<T> = std::result::Result<T, ()>;
const SECOND: Duration = Duration::from_secs(1);

fn read_packet(input: &mut impl Read) -> Result<Packet> {
    let mut header = [0; 5];
    input.read_exact(&mut header).map_err(|_| ())?;
    let limit = match header[0] {
        b'A' => 262144,
        b'T' => 4096,
        b'V' => 2_097_152,
        _ => return Err(()),
    };
    let n = u32::from_le_bytes(header[1..].try_into().unwrap()) as usize;
    if n == 0 || n > limit {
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
fn created(event: ServerEvent, expected: &str) -> Result<()> {
    let ServerEvent::SessionCreated { session, .. } = event else {
        return Err(());
    };
    if expected.is_empty()
        || session["id"].as_str() != Some(expected)
        || session.get("type").is_some_and(|t| t != "skydive")
    {
        return Err(());
    }
    Ok(())
}
#[derive(Default)]
struct Observation {
    batch: Option<u64>,
    pending: HashSet<String>,
    accepted: bool,
}
impl Observation {
    // There is no proven RTP capture-time -> local texture binding. Never execute, even with NTP.
    fn event(&mut self, event: ServerEvent, prompt: &ClientEvent) -> Result<Option<u8>> {
        match event {
            ServerEvent::InputAccepted {
                client_event_id,
                submission_id,
            } => {
                let ClientEvent::InputTextAppend {
                    event_id,
                    submission_id: expected,
                    ..
                } = prompt
                else {
                    return Err(());
                };
                if self.accepted
                    || (client_event_id.is_none() && submission_id.is_none())
                    || client_event_id.as_ref().is_some_and(|v| v != event_id)
                    || (submission_id.is_some() && submission_id != *expected)
                {
                    return Err(());
                }
                self.accepted = true;
                Ok(None)
            }
            ServerEvent::ComputerCommands {
                batch_seq: Some(seq),
                updates,
            } => {
                if self.batch.is_some_and(|last| seq <= last)
                    || updates.is_empty()
                    || updates.len() > 64
                {
                    return Err(());
                }
                self.batch = Some(seq);
                for u in updates {
                    if u.id.is_empty() || u.id.len() > 256 {
                        return Err(());
                    }
                    match u.op {
                        CommandUpdateOp::Begin
                            if self.pending.len() < 16 && self.pending.insert(u.id.clone()) =>
                        {
                            ()
                        }
                        CommandUpdateOp::Delta if self.pending.contains(&u.id) => (),
                        CommandUpdateOp::Ready if u.command.is_some() => return Ok(Some(b'H')),
                        CommandUpdateOp::Cancelled => return Ok(Some(b'C')),
                        _ => return Err(()),
                    }
                }
                Ok(None)
            }
            ServerEvent::ComputerLabelUpdated { .. } | ServerEvent::TelemetryFrame(_) => Ok(None),
            ServerEvent::ComputerSafetyStarted { .. }
            | ServerEvent::ComputerSafetyFinished { .. }
            | ServerEvent::ToolCall { .. }
            | ServerEvent::ComputerInspectStarted { .. } => Ok(Some(b'H')),
            ServerEvent::SessionClosed { .. } => Ok(Some(b'C')),
            _ => Err(()),
        }
    }
}
async fn run(mut rx: mpsc::Receiver<Packet>) -> Result<()> {
    let mut peer = TransceiverPeer::create(PeerConfig {
        enable_audio: false,
        negotiated_channel_id: Some(DATACHANNEL_ID),
        ice_servers: vec![],
        ..Default::default()
    })
    .await
    .map_err(|_| ())?;
    let mut events = peer.take_event_receiver().ok_or(())?;
    let mut closed = peer.closed_watcher();
    let offer = peer.create_offer_sdp(SECOND * 8).await.map_err(|_| ())?;
    if peer.has_audio_track() {
        return Err(());
    }
    reply(b'O', offer.as_bytes())?;
    let Some((b'A', bytes)) = timeout(SECOND * 45, rx.recv()).await.map_err(|_| ())? else {
        return Err(());
    };
    let answer: Value = serde_json::from_slice(&bytes).map_err(|_| ())?;
    let id = answer["id"].as_str().ok_or(())?;
    peer.apply_answer_sdp(answer["sdp"].as_str().ok_or(())?.to_owned())
        .await
        .map_err(|_| ())?;
    peer.wait_for_data_channel_open(SECOND * 12)
        .await
        .map_err(|_| ())?;
    created(
        timeout(SECOND * 10, events.recv())
            .await
            .map_err(|_| ())?
            .ok_or(())?,
        id,
    )?;
    if *closed.borrow() {
        return Err(());
    }
    reply(b'R', &[])?;
    let Some((b'T', task)) = timeout(SECOND * 10, rx.recv()).await.map_err(|_| ())? else {
        return Err(());
    };
    let text = String::from_utf8(task).map_err(|_| ())?;
    if text.trim().is_empty() || text.chars().count() > 1000 {
        return Err(());
    }
    let prompt = ClientEvent::text_prompt(text);
    let mut state = Observation::default();
    let mut previous = None;
    loop {
        tokio::select! {
            biased;
            _ = closed.changed() => return Err(()),
            event = events.recv() => {
                if let Some(reason) = state.event(event.ok_or(())?, &prompt)? {
                    // Stop media immediately. Keep the pipe open for an in-flight write so
                    // the controller can still read the terminal reason between two frames.
                    reply(reason, &[])?;
                    break;
                }
            }
            packet = rx.recv() => {
                let Some((b'V', data)) = packet else { return Err(()) };
                if data.len() < 13 {return Err(());}
                let stamp = u64::from_le_bytes(data[..8].try_into().unwrap());
                let elapsed = stamp.checked_sub(previous.unwrap_or(stamp.saturating_sub(100))).ok_or(())?;
                if !(1..=1500).contains(&elapsed) || !matches!(&data[8..], [0,0,1,..] | [0,0,0,1,..]) {return Err(());}
                timeout(SECOND, peer.write_h264_frame(data[8..].to_vec().into(),Duration::from_millis(elapsed))).await.map_err(|_| ())?.map_err(|_| ())?;
                if previous.is_none() { timeout(SECOND,peer.send_event(&prompt)).await.map_err(|_| ())?.map_err(|_| ())?; }
                previous = Some(stamp);
                reply(b'F', &[])?;
            }
            _ = tokio::time::sleep(SECOND*5) => return Err(())
        }
    }
    let _ = timeout(SECOND, peer.close()).await;
    let _ = timeout(SECOND * 5, rx.recv()).await;
    Ok(())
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
    if !matches!(timeout(SECOND * 300, run(rx)).await, Ok(Ok(()))) {
        std::process::exit(1);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn parse(s: &str) -> ServerEvent {
        ServerEvent::parse_wire(s.as_bytes()).unwrap()
    }
    #[tokio::test]
    async fn loopback_video_offer_only() {
        let peer = TransceiverPeer::create(PeerConfig {
            enable_audio: false,
            loopback_only: true,
            ice_servers: vec![],
            negotiated_channel_id: Some(DATACHANNEL_ID),
            ..Default::default()
        })
        .await
        .unwrap();
        let offer = peer.create_offer_sdp(SECOND * 8).await.unwrap();
        assert!(
            offer.contains("m=video ")
                && offer.contains("m=application ")
                && offer.to_ascii_lowercase().contains("h264/90000")
        );
        assert!(!offer.contains("m=audio") && !peer.has_audio_track());
        peer.close().await.unwrap();
    }
    #[test]
    fn session_binding() {
        let event = || parse(r#"{"type":"session.created","session":{"id":"a","type":"skydive"}}"#);
        assert!(created(event(), "a").is_ok());
        assert!(created(event(), "b").is_err());
        assert!(
            created(
                parse(r#"{"type":"session.created","session":{"id":"a","type":"other"}}"#),
                "a"
            )
            .is_err()
        );
    }
    #[test]
    fn bounded_input() {
        for bytes in [b"V\xff\xff\xff\xff", b"T\x01\0\0\0", b"K\0\0\0\0"] {
            assert!(read_packet(&mut &bytes[..]).is_err());
        }
    }
    #[test]
    fn never_dispatch() {
        let mut state = Observation::default();
        let prompt = ClientEvent::text_prompt("describe");
        let begin = || {
            parse(
                r#"{"type":"computer.commands","batch_seq":1,"updates":[{"op":"begin","id":"a"}]}"#,
            )
        };
        assert_eq!(state.event(begin(), &prompt), Ok(None));
        assert!(state.event(begin(), &prompt).is_err());
        let ready = parse(
            r#"{"type":"computer.commands","batch_seq":2,"updates":[{"op":"ready","id":"a","command":{"type":"click","x":1,"y":2}}]}"#,
        );
        assert_eq!(state.event(ready, &prompt), Ok(Some(b'H')));
        let cancel = parse(
            r#"{"type":"computer.commands","batch_seq":3,"updates":[{"op":"cancelled","id":"a"}]}"#,
        );
        assert_eq!(state.event(cancel, &prompt), Ok(Some(b'C')));
    }
}
