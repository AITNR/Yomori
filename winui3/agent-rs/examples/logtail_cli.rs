// 差分测试用 CLI：给定一份和主控端完全相同的配置与动作序列，输出每一拍抽出来的行。
//
// 主控端用 ExternalLogTail(view=raw) 跑同一份夹具、同一串动作，两边逐拍比对
// （text / level / keywordHit）。只用于验证，不进安装包。
//
// 为什么要动作序列而不是一次 poll：截断重建、半行补齐、轮转都跨拍，
// 一次性进程拿不到"上一拍的状态"，那样比出来的只是最初的静态内容。

use serde_json::{json, Value};
use std::fs;
use std::io::Write;
use yomori_agent::logtail::{EncodingMode, LogTail, Line, TailConfig};

fn main() {
    let args: Vec<String> = std::env::args().collect();
    if args.len() < 2 {
        eprintln!("用法：logtail_cli <config.json>");
        std::process::exit(2);
    }

    let text = match fs::read_to_string(&args[1]) {
        Ok(text) => text,
        Err(error) => {
            println!("{}", json!({ "error": format!("读不到配置：{error}") }));
            std::process::exit(1);
        }
    };

    let config: Value = match serde_json::from_str(&text) {
        Ok(value) => value,
        Err(error) => {
            println!("{}", json!({ "error": format!("配置不是合法 JSON：{error}") }));
            std::process::exit(1);
        }
    };

    let root = config["root"].as_str().unwrap_or_default().to_string();
    let keywords: Vec<String> = config["keywords"]
        .as_array()
        .map(|items| {
            items
                .iter()
                .filter_map(|item| item.as_str().map(|text| text.to_string()))
                .collect()
        })
        .unwrap_or_default();

    let mut tail = LogTail::new(TailConfig {
        root: root.clone(),
        pattern: config["pattern"].as_str().unwrap_or("*.log").to_string(),
        encoding: EncodingMode::parse(config["encoding"].as_str().unwrap_or("auto")),
        follow_tail: config["followTail"].as_bool().unwrap_or(false),
        recursive: config["recursive"].as_bool().unwrap_or(false),
        keywords,
        track_capture_baseline: false,
        detect_raw_errors: false,
    });

    let mut polls: Vec<Value> = Vec::new();

    match config["steps"].as_array() {
        Some(steps) => {
            for step in steps {
                match step["action"].as_str().unwrap_or("poll") {
                    "append" => append(std::path::Path::new(&root), step, true),
                    "truncate" => append(std::path::Path::new(&root), step, false),
                    "rename" => rename(std::path::Path::new(&root), step),
                    "drain" => polls.push(render(&tail.drain())),
                    _ => polls.push(render(&tail.poll())),
                }
            }
        }
        None => polls.push(render(&tail.poll())),
    }

    println!(
        "{}",
        json!({
            "polls": polls,
            "lastError": tail.last_error(),
            "currentFile": tail.current_file().unwrap_or_default(),
        })
    );
}

fn render(lines: &[Line]) -> Value {
    json!(lines
        .iter()
        .map(|line| json!({
            "text": line.text,
            "level": line.level.as_str(),
            "keywordHit": line.keyword_hit,
        }))
        .collect::<Vec<Value>>())
}

/// append = 追加；truncate = 覆盖重写。
fn append(root: &std::path::Path, step: &Value, is_append: bool) {
    let name = step["file"].as_str().unwrap_or_default();
    let path = root.join(name);
    if let Some(parent) = path.parent() {
        let _ = fs::create_dir_all(parent);
    }

    let bytes = if let Some(encoded) = step["base64"].as_str() {
        decode_base64(encoded)
    } else {
        step["text"].as_str().unwrap_or_default().as_bytes().to_vec()
    };

    let mut file = if is_append {
        match fs::OpenOptions::new().create(true).append(true).open(&path) {
            Ok(file) => file,
            Err(_) => return,
        }
    } else {
        match fs::File::create(&path) {
            Ok(file) => file,
            Err(_) => return,
        }
    };

    let _ = file.write_all(&bytes);
    let _ = file.flush();
}

/// 轮转：把已跟踪的文件改名成不再匹配的名字。
fn rename(root: &std::path::Path, step: &Value) {
    let from = root.join(step["from"].as_str().unwrap_or_default());
    let to = root.join(step["to"].as_str().unwrap_or_default());
    let _ = fs::rename(from, to);
}

/// 只支持标准字母表与 `=` 填充 —— 夹具里的字节都是自己编码的。
fn decode_base64(text: &str) -> Vec<u8> {
    let mut result = Vec::new();
    let mut buffer = 0u32;
    let mut bits = 0u32;

    for ch in text.bytes() {
        let value = match ch {
            b'A'..=b'Z' => ch - b'A',
            b'a'..=b'z' => ch - b'a' + 26,
            b'0'..=b'9' => ch - b'0' + 52,
            b'+' => 62,
            b'/' => 63,
            _ => continue,
        } as u32;

        buffer = (buffer << 6) | value;
        bits += 6;
        if bits >= 8 {
            bits -= 8;
            result.push((buffer >> bits) as u8);
        }
    }

    result
}
