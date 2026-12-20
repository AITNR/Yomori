// agent.key 读取、Slug 派生、HMAC-SHA256 与 base64。
//
// 刻意不引 hmac/sha2/base64 crate：协议只需要这三种确定性运算，自己实现能少三个依赖，
// 并且逐字节对齐 C# 的 HMACSHA256 + Convert.ToBase64String（见 auth-vectors.json）。

use std::env;
use std::path::PathBuf;

pub fn slug(user_name: &str) -> String {
    let text = user_name.trim().rsplit('\\').next().unwrap_or("");
    let mut out = String::new();
    let mut last_separator = false;
    for ch in text.chars() {
        if ch.is_alphanumeric() || ch == '-' || ch == '_' {
            for lower in ch.to_lowercase() {
                out.push(lower);
            }
            last_separator = false;
        } else if !last_separator {
            out.push('_');
            last_separator = true;
        }
    }
    let mut trimmed = out.trim_matches(|c| c == '_' || c == '.' || c == ' ').to_string();
    if trimmed.chars().count() > 32 {
        trimmed = trimmed.chars().take(32).collect();
        trimmed = trimmed.trim_matches(|c| c == '_' || c == '.' || c == ' ').to_string();
    }
    if trimmed.is_empty() { "default".to_string() } else { trimmed }
}

pub fn key_path(user_name: &str) -> PathBuf {
    let root = env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
    PathBuf::from(root)
        .join("Yomori")
        .join("rdp")
        .join(slug(user_name))
        .join("agent.key")
}

pub fn derive_key_base64(password: &str, slug: &str) -> String {
    let salt = format!("yomori-agent-v1{slug}");
    base64_encode(&hmac_sha256(password.as_bytes(), salt.as_bytes()))
}

pub fn compute_mac(key_base64: &str, nonce_raw: &[u8], agent_nonce_raw: &[u8]) -> String {
    let key = match base64_decode(key_base64) {
        Some(value) => value,
        None => return String::new(),
    };
    let mut data = Vec::with_capacity(nonce_raw.len() + agent_nonce_raw.len());
    data.extend_from_slice(nonce_raw);
    data.extend_from_slice(agent_nonce_raw);
    base64_encode(&hmac_sha256(&key, &data))
}

pub fn random_bytes(len: usize) -> Vec<u8> {
    let mut buffer = vec![0u8; len];
    unsafe {
        if SystemFunction036(buffer.as_mut_ptr(), len as u32) == 0 {
            // 理论上不会失败；退化值仍由密码派生 key 保护，但不能静默全零。
            let seed = std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos() as u64)
                .unwrap_or(1)
                ^ (std::process::id() as u64);
            let mut state = seed;
            for byte in buffer.iter_mut() {
                state ^= state << 13;
                state ^= state >> 7;
                state ^= state << 17;
                *byte = state as u8;
            }
        }
    }
    buffer
}

#[link(name = "advapi32")]
unsafe extern "system" {
    fn SystemFunction036(pv_buffer: *mut u8, buffer_length: u32) -> u8;
}

// ---------------- base64 ----------------

const B64: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

pub fn base64_encode(data: &[u8]) -> String {
    let mut out = String::with_capacity((data.len() + 2) / 3 * 4);
    for chunk in data.chunks(3) {
        let b0 = chunk[0] as u32;
        let b1 = chunk.get(1).copied().unwrap_or(0) as u32;
        let b2 = chunk.get(2).copied().unwrap_or(0) as u32;
        let triple = (b0 << 16) | (b1 << 8) | b2;
        out.push(B64[((triple >> 18) & 63) as usize] as char);
        out.push(B64[((triple >> 12) & 63) as usize] as char);
        out.push(if chunk.len() > 1 { B64[((triple >> 6) & 63) as usize] as char } else { '=' });
        out.push(if chunk.len() > 2 { B64[(triple & 63) as usize] as char } else { '=' });
    }
    out
}

pub fn base64_decode(text: &str) -> Option<Vec<u8>> {
    let bytes = text.as_bytes();
    if bytes.len() % 4 != 0 { return None; }
    let mut out = Vec::with_capacity(bytes.len() / 4 * 3);
    for chunk in bytes.chunks(4) {
        let mut value = 0u32;
        let mut pads = 0;
        for (i, &b) in chunk.iter().enumerate() {
            if b == b'=' {
                if i < 2 { return None; }
                pads += 1;
                continue;
            }
            let digit = B64.iter().position(|&c| c == b)? as u32;
            value |= digit << (18 - 6 * i);
        }
        out.push((value >> 16) as u8);
        if pads < 2 { out.push((value >> 8) as u8); }
        if pads < 1 { out.push(value as u8); }
    }
    Some(out)
}

// ---------------- SHA-256 / HMAC ----------------

const SHA_K: [u32; 64] = [
    0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
    0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
    0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
    0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
    0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
    0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
    0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
    0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
];

pub struct Sha256 {
    h: [u32; 8],
    buffer: [u8; 64],
    buffered: usize,
    total: u64,
}

impl Sha256 {
    pub fn new() -> Self {
        Self {
            h: [
                0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a,
                0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19,
            ],
            buffer: [0; 64],
            buffered: 0,
            total: 0,
        }
    }

    pub fn update(&mut self, data: &[u8]) {
        self.total = self.total.wrapping_add(data.len() as u64);
        let mut input = data;
        if self.buffered > 0 {
            let take = (64 - self.buffered).min(input.len());
            self.buffer[self.buffered..self.buffered + take].copy_from_slice(&input[..take]);
            self.buffered += take;
            input = &input[take..];
            if self.buffered == 64 {
                let block = self.buffer;
                compress(&mut self.h, &block);
                self.buffered = 0;
            }
        }
        while input.len() >= 64 {
            let block: [u8; 64] = input[..64].try_into().unwrap();
            compress(&mut self.h, &block);
            input = &input[64..];
        }
        if !input.is_empty() {
            self.buffer[..input.len()].copy_from_slice(input);
            self.buffered = input.len();
        }
    }

    pub fn finalize(mut self) -> [u8; 32] {
        let bit_len = self.total.wrapping_mul(8);
        let mut tail = [0u8; 128];
        tail[..self.buffered].copy_from_slice(&self.buffer[..self.buffered]);
        tail[self.buffered] = 0x80;
        let pad_len = if self.buffered < 56 { 64 } else { 128 };
        tail[pad_len - 8..pad_len].copy_from_slice(&bit_len.to_be_bytes());
        compress(&mut self.h, tail[..64].try_into().unwrap());
        if pad_len == 128 {
            compress(&mut self.h, tail[64..].try_into().unwrap());
        }
        let mut out = [0u8; 32];
        for (i, word) in self.h.iter().enumerate() {
            out[i * 4..i * 4 + 4].copy_from_slice(&word.to_be_bytes());
        }
        out
    }

    pub fn finalize_hex(self) -> String {
        let digest = self.finalize();
        let mut text = String::with_capacity(64);
        for byte in digest {
            text.push_str(&format!("{byte:02x}"));
        }
        text
    }
}

pub fn sha256_hex(data: &[u8]) -> String {
    let mut hasher = Sha256::new();
    hasher.update(data);
    hasher.finalize_hex()
}

fn compress(h: &mut [u32; 8], block: &[u8; 64]) {
    let mut w = [0u32; 64];
    for i in 0..16 {
        w[i] = u32::from_be_bytes([
            block[i * 4], block[i * 4 + 1], block[i * 4 + 2], block[i * 4 + 3],
        ]);
    }
    for i in 16..64 {
        let s0 = w[i - 15].rotate_right(7) ^ w[i - 15].rotate_right(18) ^ (w[i - 15] >> 3);
        let s1 = w[i - 2].rotate_right(17) ^ w[i - 2].rotate_right(19) ^ (w[i - 2] >> 10);
        w[i] = w[i - 16].wrapping_add(s0).wrapping_add(w[i - 7]).wrapping_add(s1);
    }
    let mut v = *h;
    for i in 0..64 {
        let s1 = v[4].rotate_right(6) ^ v[4].rotate_right(11) ^ v[4].rotate_right(25);
        let choice = (v[4] & v[5]) ^ ((!v[4]) & v[6]);
        let t1 = v[7].wrapping_add(s1).wrapping_add(choice)
            .wrapping_add(SHA_K[i]).wrapping_add(w[i]);
        let s0 = v[0].rotate_right(2) ^ v[0].rotate_right(13) ^ v[0].rotate_right(22);
        let majority = (v[0] & v[1]) ^ (v[0] & v[2]) ^ (v[1] & v[2]);
        let t2 = s0.wrapping_add(majority);
        for j in (1..8).rev() { v[j] = v[j - 1]; }
        v[4] = v[4].wrapping_add(t1);
        v[0] = t1.wrapping_add(t2);
    }
    for i in 0..8 { h[i] = h[i].wrapping_add(v[i]); }
}

fn sha256(data: &[u8]) -> [u8; 32] {
    let mut hasher = Sha256::new();
    hasher.update(data);
    hasher.finalize()
}

fn hmac_sha256(key: &[u8], data: &[u8]) -> [u8; 32] {
    let normalized = if key.len() > 64 { sha256(key).to_vec() } else { key.to_vec() };
    let mut ipad = vec![0x36u8; 64];
    let mut opad = vec![0x5cu8; 64];
    for (i, &b) in normalized.iter().enumerate() {
        ipad[i] ^= b;
        opad[i] ^= b;
    }
    let mut inner = ipad;
    inner.extend_from_slice(data);
    let inner_hash = sha256(&inner);
    let mut outer = opad;
    outer.extend_from_slice(&inner_hash);
    sha256(&outer)
}
