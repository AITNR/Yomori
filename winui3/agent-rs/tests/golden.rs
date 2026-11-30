// P1 验收：Rust 协议层必须与 P0 冻结样本逐字节一致。
// 只测"能反序列化"会把字段顺序、大小写、空格差异全部漏掉。

use std::fs;
use std::path::{Path, PathBuf};
use yomori_agent::{proto, secret};

fn fixtures() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .parent()
        .unwrap()
        .join("tests")
        .join("fixtures")
        .join("agent")
}

#[test]
fn golden_samples_roundtrip_byte_for_byte() {
    let dir = fixtures();
    let mut count = 0;
    for entry in fs::read_dir(&dir).expect("样本目录不存在") {
        let path = entry.expect("读取样本目录失败").path();
        if path.extension().and_then(|x| x.to_str()) != Some("ndjson") {
            continue;
        }
        let text = fs::read_to_string(&path).expect("样本不是 UTF-8");
        for line in text.lines() {
            if line.trim().is_empty() { continue; }
            let frame = proto::parse_line(line)
                .unwrap_or_else(|e| panic!("{} 解析失败：{e}\n{line}", path.display()));
            let back = frame.to_line()
                .unwrap_or_else(|e| panic!("{} 序列化失败：{e}", path.display()));
            assert_eq!(line, back, "逐字节比对失败：{}", path.display());
            count += 1;
        }
    }
    assert!(count >= 28, "样本行数不足：{count}");
}

#[test]
fn auth_vectors_match_c_sharp() {
    let text = fs::read_to_string(fixtures().join("auth-vectors.json")).expect("auth-vectors.json 缺失");
    let value: serde_json::Value = serde_json::from_str(&text).unwrap();
    let slug = value["slug"].as_str().unwrap();
    let password = value["password"].as_str().unwrap();
    let expected_key = value["key"].as_str().unwrap();

    let key = secret::derive_key_base64(password, slug);
    assert_eq!(key, expected_key, "key 与 C# HMACSHA256 不一致");

    let nonce = secret::base64_decode(value["nonce"].as_str().unwrap()).unwrap();
    let agent_nonce = secret::base64_decode(value["agentNonce"].as_str().unwrap()).unwrap();
    let mac = secret::compute_mac(&key, &nonce, &agent_nonce);
    assert_eq!(mac, value["mac"].as_str().unwrap(), "mac 与 C# 不一致");
}

#[test]
fn slug_matches_controller_normalization() {
    assert_eq!(secret::slug("ZDH"), "zdh");
    assert_eq!(secret::slug("MACHINE\\Player-2"), "player-2");
    assert_eq!(secret::slug("   "), "default");
}

#[test]
fn malformed_frames_are_rejected() {
    assert!(proto::parse_line("").is_err());
    assert!(proto::parse_line("not json").is_err());
    assert!(proto::parse_line("{\"type\":\"unknown\",\"id\":\"\"}").is_err());
}
