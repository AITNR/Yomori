// MARYCOMPLEX/OpenDive @ a5ab2084ee5e2ef029bcac5bb662a683be9431a6 (MIT)
// Copyright (c) 2026 MARYCOMPLEX. See third_party/opendive/{LICENSE,NOTICE}.
pub fn split_sps_pps_and_slice(au: &[u8]) -> (Vec<u8>, Vec<u8>, bool) {
    let mut pos_list = Vec::new();
    let mut i = 0;
    let n = au.len();
    while i + 3 < n {
        if au[i] == 0 && au[i + 1] == 0 && au[i + 2] == 0 && au[i + 3] == 1 {
            pos_list.push((i, 4usize));
            i += 4;
        } else if au[i] == 0 && au[i + 1] == 0 && au[i + 2] == 1 {
            pos_list.push((i, 3usize));
            i += 3;
        } else {
            i += 1;
        }
    }
    let mut hdr = Vec::new();
    let mut body = Vec::new();
    let mut is_idr = false;
    for (k, &(pos, scl)) in pos_list.iter().enumerate() {
        let end = pos_list.get(k + 1).map(|p| p.0).unwrap_or(n);
        if pos + scl >= end {
            continue;
        }
        let ntype = au[pos + scl] & 0x1F;
        match ntype {
            7 | 8 => hdr.extend_from_slice(&au[pos..end]),
            5 => {
                is_idr = true;
                body.extend_from_slice(&au[pos..end]);
            }
            1 => body.extend_from_slice(&au[pos..end]),
            _ => {}
        }
    }
    if !is_idr {
        hdr.clear();
    }
    (hdr, body, is_idr)
}

// Never reuse image slices. Parameter sets may only be reused within this fixed-size
// encoder stream for an IDR which omitted both, never across sessions or partial updates.
#[derive(Default)]
pub struct VideoConfig(Vec<u8>);
impl VideoConfig {
    pub fn validate(&mut self, header: &[u8], idr: bool) -> Option<&[u8]> {
        if !idr {
            return Some(&[]);
        }
        if !header.is_empty() {
            if header.len() > 65536 {
                return None;
            }
            let has = |kind| {
                header
                    .windows(5)
                    .any(|w| w[..3] == [0, 0, 1] && w[3] & 31 == kind)
            };
            if !has(7) || !has(8) {
                return None;
            }
            self.0 = header.to_vec();
        }
        (!self.0.is_empty()).then_some(self.0.as_slice())
    }
}
#[test]
fn decoder_config_requires_both_sets_and_never_replays_slices() {
    let mut c = VideoConfig::default();
    assert!(c.validate(&[], true).is_none());
    assert!(c.validate(&[0, 0, 1, 103, 1], true).is_none());
    let sets = [0, 0, 0, 1, 103, 1, 0, 0, 1, 104, 2];
    assert_eq!(c.validate(&sets, true), Some(sets.as_slice()));
    assert_eq!(c.validate(&[], true), Some(sets.as_slice()));
    assert_eq!(c.validate(&[], false), Some(&[][..]));
    assert!(c.validate(&[0, 0, 1, 104, 2], true).is_none());
}
