//! One restricted worker per authorized session. No credentials or device APIs.
#[path = "../../shared/input_commands.rs"]
mod input_commands;
mod voice;
mod opendive {
    pub mod executor;
    pub mod protocol;
    pub mod rtc;
    pub mod session;
    pub mod signaling;
    pub mod video;
    pub mod wire;
}
use std::{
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
        b'P' => 32768,
        b'Q' | b'H' => 1,
        b'M' => voice::PACKET_SIZE,
        b'A' => 262144,
        b'K' => 65536,
        b'I' => 16384,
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
    if data.len() > 262144 {
        return Err(());
    }
    let mut out = io::stdout().lock();
    out.write_all(&[kind])
        .and_then(|_| out.write_all(&(data.len() as u32).to_le_bytes()))
        .and_then(|_| out.write_all(data))
        .and_then(|_| out.flush())
        .map_err(|_| ())
}

#[tokio::main(worker_threads = 2)]
async fn main() {
    std::panic::set_hook(Box::new(|_| {}));
    let (tx, rx) = mpsc::channel(2);
    std::thread::spawn(move || {
        let mut input = io::stdin().lock();
        while let Ok(p) = read_packet(&mut input) {
            if tx.blocking_send(p).is_err() {
                return;
            }
        }
    });
    let mut rejection = None;
    if let Err(code) = opendive::session::run(rx, &mut rejection).await {
        if let Some([source, field, item, reason]) = rejection {
            let _ = reply(b'E', &[code, source, field, item, reason]);
        } else {
            let _ = reply(b'E', &[code]);
        }
        std::process::exit(1);
    }
}
