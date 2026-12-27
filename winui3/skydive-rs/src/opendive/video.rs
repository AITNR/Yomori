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
