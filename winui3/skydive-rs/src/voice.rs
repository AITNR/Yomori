//! 20 ms mono PCM from the one authorized UI session. No device, files or credentials here.
use crate::Result;
use std::time::{SystemTime, UNIX_EPOCH};
const SAMPLES: usize = 960;
pub const PACKET_SIZE: usize = 24 + SAMPLES * 2 + 1;
pub fn now_ms() -> Result<u64> {
    Ok(SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_err(|_| ())?
        .as_millis() as u64)
}

#[derive(Default)]
pub struct VoicePackets {
    epoch: u64,
    seq: u64,
}
impl VoicePackets {
    pub fn packet(&mut self, data: &mut [u8], now: u64) -> Result<Option<[i16; SAMPLES]>> {
        self.accept(data, Some(now))
    }
    pub fn accept(&mut self, data: &mut [u8], now: Option<u64>) -> Result<Option<[i16; SAMPLES]>> {
        if data.len() != PACKET_SIZE {
            return Err(());
        }
        // Last byte commits the packet. A mute while the pipe is being written sends a tombstone.
        if data[PACKET_SIZE - 1] == 0 {
            return Ok(None);
        }
        if data[PACKET_SIZE - 1] != 1 {
            return Err(());
        }
        let epoch = u64::from_le_bytes(data[..8].try_into().unwrap());
        let seq = u64::from_le_bytes(data[8..16].try_into().unwrap());
        let stamp = u64::from_le_bytes(data[16..24].try_into().unwrap());
        if epoch == 0 || seq == 0 || epoch < self.epoch || (epoch == self.epoch && seq <= self.seq)
        {
            return Err(());
        }
        if epoch != self.epoch {
            self.epoch = epoch;
        }
        self.seq = seq;
        if now.is_some_and(|t| t.checked_sub(stamp).is_none_or(|age| age > 200)) {
            return Ok(None);
        }
        let mut pcm = [0i16; SAMPLES];
        for (dst, pair) in pcm
            .iter_mut()
            .zip(data[24..PACKET_SIZE - 1].chunks_exact(2))
        {
            *dst = i16::from_le_bytes([pair[0], pair[1]]);
        }
        Ok(Some(pcm))
    }
}
#[test]
fn interactive_audio_uses_sequence_not_wall_clock() {
    let mut p = VoicePackets::default();
    assert!(p.accept(&mut fixture(1,1,1), None).unwrap().is_some());
    assert!(p.accept(&mut fixture(1,1,1), None).is_err());
    assert!(p.accept(&mut fixture(2,1,1), None).unwrap().is_some());
    assert!(p.accept(&mut fixture(1,2,1), None).is_err());
}
#[cfg(test)]
pub fn fixture(epoch: u64, seq: u64, time: u64) -> Vec<u8> {
    let mut data = vec![0; PACKET_SIZE];
    data[..8].copy_from_slice(&epoch.to_le_bytes());
    data[8..16].copy_from_slice(&seq.to_le_bytes());
    data[16..24].copy_from_slice(&time.to_le_bytes());
    for (i, v) in data[24..].chunks_exact_mut(2).enumerate() {
        v.copy_from_slice(&((i as i16 % 96 - 48) * 220).to_le_bytes());
    }
    data[PACKET_SIZE - 1] = 1;
    data
}
#[cfg(test)]
#[test]
fn mute_stale_and_epoch_fences() {
    let mut e = VoicePackets::default();
    assert!(e.packet(&mut fixture(1, 1, 100), 100).unwrap().is_some());
    assert!(e.packet(&mut fixture(1, 1, 100), 100).is_err());
    let mut muted = fixture(1, 2, 110);
    muted[PACKET_SIZE - 1] = 0;
    assert!(e.packet(&mut muted, 110).unwrap().is_none());
    assert!(e.packet(&mut fixture(2, 1, 100), 301).unwrap().is_none());
    assert!(e.packet(&mut fixture(1, 3, 300), 301).is_err());
    assert!(e.packet(&mut fixture(2, 2, 302), 302).unwrap().is_some());
    assert!(e.packet(&mut [0; 8], 302).is_err());
}

#[cfg(test)]
#[test]
fn stale_audio_never_crosses_reopen_or_replays() {
    let mut packets = VoicePackets::default();
    assert!(packets.packet(&mut fixture(5, 1, 100), 300).unwrap().is_some());
    assert!(packets.packet(&mut fixture(5, 2, 100), 301).unwrap().is_none());
    assert!(packets.packet(&mut fixture(5, 2, 301), 301).is_err());
    let mut cancelled = fixture(5, 3, 302);
    cancelled[PACKET_SIZE - 1] = 0;
    assert!(packets.packet(&mut cancelled, 302).unwrap().is_none());
    assert!(packets.packet(&mut fixture(7, 1, 303), 303).unwrap().is_some());
    assert!(packets.packet(&mut fixture(5, 4, 304), 304).is_err());
}
