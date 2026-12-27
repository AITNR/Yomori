//! 20 ms mono PCM from the one authorized UI session. No device, files or credentials here.
use crate::Result;
use std::time::{Duration, SystemTime, UNIX_EPOCH};
use webrtc::media::Sample;
const SAMPLES: usize = 960;
pub const PACKET_SIZE: usize = 24 + SAMPLES * 2 + 1;
pub fn now_ms() -> Result<u64> {
    Ok(SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_err(|_| ())?
        .as_millis() as u64)
}

#[derive(Default)]
pub struct VoiceEncoder {
    epoch: u64,
    seq: u64,
    codec: Option<opus::Encoder>,
}
impl VoiceEncoder {
    pub fn packet(&mut self, data: &mut [u8], now: u64) -> Result<Option<Sample>> {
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
            self.codec = None;
            self.epoch = epoch;
        }
        self.seq = seq;
        if now.checked_sub(stamp).is_none_or(|age| age > 200) {
            return Ok(None);
        }
        if self.codec.is_none() {
            self.codec = Some(
                opus::Encoder::new(48000, opus::Channels::Mono, opus::Application::Voip)
                    .map_err(|_| ())?,
            );
        }
        let mut pcm = [0i16; SAMPLES];
        for (dst, pair) in pcm
            .iter_mut()
            .zip(data[24..PACKET_SIZE - 1].chunks_exact(2))
        {
            *dst = i16::from_le_bytes([pair[0], pair[1]]);
        }
        let mut encoded = vec![0u8; 1275];
        let len = self.codec.as_mut().ok_or(())?.encode(&pcm, &mut encoded);
        pcm.fill(0);
        encoded.truncate(len.map_err(|_| ())?);
        Ok(Some(Sample {
            data: encoded.into(),
            duration: Duration::from_millis(20),
            ..Default::default()
        }))
    }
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
    let mut e = VoiceEncoder::default();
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
