// Adapted from MARYCOMPLEX/OpenDive @ a5ab2084ee5e2ef029bcac5bb662a683be9431a6 (MIT)
// Copyright (c) 2026 MARYCOMPLEX. See third_party/opendive/{LICENSE,NOTICE}.
//! Port of input/executor.rs and the named-key aliases of input/keymap.rs.
//! No device APIs here. A normalized operation is a request, not authority to inject it.

use serde_json::{json, Value};

pub fn kind(c: &Value) -> Option<&str> {
    let k = c["type"].as_str()?;
    Some(k.strip_prefix("computer.").unwrap_or(k))
}
fn fields(c: &Value, names: &[&str]) -> Option<()> {
    c.as_object()?
        .iter()
        .all(|(k, v)| match k.as_str() {
            "type" => true,
            "timestamp" | "client_monotonic" => v.is_number(),
            _ => !v.is_null() && names.contains(&k.as_str()),
        })
        .then_some(())
}
fn number(v: &Value) -> Option<i32> {
    let n = v.as_f64()?.round();
    (n.is_finite() && n >= i32::MIN as f64 && n <= i32::MAX as f64).then_some(n as i32)
}
fn axis(v: &Value) -> Option<Value> {
    if v.is_number() {
        return Some(json!(number(v)?));
    }
    if v.as_object()?.len() != 1 {
        return None;
    }
    if let Some(a) = v.get("absolute") {
        return Some(json!(number(a)?));
    }
    Some(json!({"relative":number(&v["relative"])?}))
}
fn point(c: &Value) -> Option<Value> {
    if let Some(s) = c.as_str() {
        let (x, y) = s.split_once(',')?;
        let read = |a: &str| number(&json!(a.trim().parse::<f64>().ok()?));
        return Some(json!({"x":read(x)?,"y":read(y)?}));
    }
    if c.as_object()?.len() != 2 {
        return None;
    }
    Some(json!({"x":axis(&c["x"])?,"y":axis(&c["y"])?}))
}
fn xy(c: &Value, partial: bool) -> Option<Value> {
    match (c.get("x"), c.get("y")) {
        (None, None) => Some(json!({})),
        (Some(x), Some(y)) => Some(json!({"x":axis(x)?,"y":axis(y)?})),
        (Some(x), None) if partial => Some(json!({"x":axis(x)?})),
        (None, Some(y)) if partial => Some(json!({"y":axis(y)?})),
        _ => None,
    }
}
fn single(c: &Value, names: &[&str], default: i32) -> Option<i32> {
    let mut found = names.iter().filter_map(|k| c.get(*k));
    let n = match found.next() {
        None => default,
        Some(v) => number(v)?,
    };
    found.next().is_none().then_some(n)
}
fn duration(c: &Value, default: i32) -> Option<i32> {
    single(c, &["ms", "duration_ms", "hold_ms"], default)
}
fn alias(v: &Value) -> Option<String> {
    let k = v.as_str()?.trim().to_ascii_lowercase();
    if k.is_empty() || k.len() > 32 || !k.is_ascii() {
        return None;
    }
    Some(
        match k.as_str() {
            "return" => "enter",
            "esc" => "escape",
            "bksp" => "backspace",
            "del" => "delete",
            "ins" => "insert",
            "spacebar" => "space",
            "arrowleft" => "left",
            "arrowup" => "up",
            "arrowright" => "right",
            "arrowdown" => "down",
            "pgup" => "pageup",
            "pgdn" => "pagedown",
            "control" => "ctrl",
            "option" | "menu" => "alt",
            "super" | "meta" | "cmd" | "command" => "win",
            "prtsc" => "printscreen",
            _ => return Some(k),
        }
        .into(),
    )
}
fn list(v: &Value) -> Option<Vec<String>> {
    let a = v.as_array()?;
    if a.len() > 8 {
        return None;
    }
    a.iter().map(alias).collect()
}
fn mods(c: &Value) -> Option<Vec<String>> {
    match c.get("modifiers") {
        Some(v) => list(v),
        None => Some(vec![]),
    }
}
fn keys(c: &Value, k: &str, local: bool) -> Option<Vec<String>> {
    if let Some(v) = c.get("keys") {
        if c.get("key").is_some() || c.get("character").is_some() || !mods(c)?.is_empty() {
            return None;
        }
        if local { return v.as_array()?.iter().map(alias).collect::<Option<Vec<_>>>().filter(|a| !a.is_empty()); }
        return list(v).filter(|l| !l.is_empty());
    }
    if matches!(k, "keys" | "hotkey") || c.get("key").is_some() == c.get("character").is_some() {
        return None;
    }
    let mut result = mods(c)?;
    let key = alias(c.get("key").or_else(|| c.get("character"))?)?;
    if local && key == "+" { result.push("plus".into()); return Some(result); }
    if key.contains('+') && !result.is_empty() {
        return None;
    }
    for part in key.split('+') {
        result.push(alias(&json!(part))?);
    }
    Some(result)
}
fn note(c: &Value, fields: &[&str]) -> String {
    fields
        .iter()
        .find_map(|k| c[*k].as_str().map(str::trim).filter(|s| !s.is_empty()))
        .unwrap_or("")
        .chars()
        .filter(|ch| {
            !ch.is_control() && !matches!(*ch,'\u{202a}'..='\u{202e}'|'\u{2066}'..='\u{2069}')
        })
        .take(160)
        .collect()
}
fn button(c: &Value, k: &str) -> Option<String> {
    let b = match k {
        "right_click" => "right",
        "middle_click" => "middle",
        _ => "left",
    };
    let a = match c.get("button") {
        Some(v) => v.as_str()?.to_ascii_lowercase(),
        None => b.into(),
    };
    if (b != "left" && a != b) || !matches!(a.as_str(), "left" | "right" | "middle") {
        return None;
    }
    Some(a)
}
pub fn supervised_text(text: &str) -> bool {
    !text.is_empty() && text.encode_utf16().count() <= 2000
        && !text.chars().any(|c| c.is_control() || matches!(c, '\u{2028}' | '\u{2029}'))
}
pub fn interactive_text(text: &str) -> bool {
    !text.is_empty() && text.len() <= 65536 && text.chars().all(|c| !c.is_control() || matches!(c, '\n' | '\r' | '\t'))
}
pub fn interactive(c: &Value, k: &str) -> Value {
    parse(c, k, true).unwrap_or_else(|| json!({"type":"malformed"}))
}
fn parse(c: &Value, k: &str, local: bool) -> Option<Value> {
    let hold = ["ms", "duration_ms", "hold_ms"];
    Some(match k {
        "ink" | "label" | "box" | "rect" | "line" | "platter" | "circle" | "arc" | "polyline"
        | "fill" | "canvas" => json!({"type":"note","note":note(c,&["text","title"])}),
        "annotations.clear" | "canvas.list" | "inspect" | "confirm.cancel" | "task.finish"
        | "done" => json!({"type":k}),
        "wait" | "sleep" | "confirm" => {
            let mut cmd = json!({"type":if k == "sleep" { "wait" } else { k }});
            if k == "wait" && c.get("timestamp").is_some() {
                cmd["timestamp"] = json!(c["timestamp"].as_i64()?);
            } else {
                cmd["ms"] = json!(duration(c, if k == "confirm" { 0 } else { 300 })?
                    .clamp(if k == "confirm" { 0 } else { 20 }, 4000));
            }
            if k == "confirm" {
                cmd["note"] = json!(note(c, &["title", "message", "text"]));
            }
            cmd
        }
        "move" => {
            fields(c, &["x", "y"])?;
            let mut cmd = xy(c, true)?;
            if cmd.as_object()?.is_empty() {
                return None;
            }
            cmd["type"] = json!("move");
            cmd
        }
        "move_relative" => {
            fields(c, &["dx", "dy"])?;
            json!({"type":k,"dx":number(&c["dx"])?,"dy":number(&c["dy"])?})
        }
        "click" | "double_click" | "right_click" | "middle_click" => {
            fields(
                c,
                &[
                    "x",
                    "y",
                    "button",
                    "count",
                    "modifiers",
                    "ms",
                    "duration_ms",
                    "hold_ms",
                ],
            )?;
            let mut cmd = xy(c, false)?;
            let count = match c.get("count") {
                Some(n) => n.as_u64()?,
                None => {
                    if k == "double_click" {
                        2
                    } else {
                        1
                    }
                }
            };
            if count < 1 || count > if local { 255 } else { 5 } || (k == "double_click" && count != 2) {
                return None;
            }
            cmd["type"] = json!("click");
            cmd["button"] = json!(button(c, k)?);
            cmd["count"] = json!(count);
            cmd["ms"] = json!(duration(c, 35)?);
            cmd["modifiers"] = json!(mods(c)?);
            cmd
        }
        "scroll" => {
            fields(
                c,
                &[
                    "x", "y", "dx", "dy", "delta_x", "delta_y", "scroll_x", "scroll_y",
                ],
            )?;
            let mut cmd = xy(c, false)?;
            cmd["type"] = json!(k);
            cmd["dx"] = json!(single(c, &["dx", "delta_x", "scroll_x"], 0)?);
            cmd["dy"] = json!(single(c, &["dy", "delta_y", "scroll_y"], 0)?);
            cmd
        }
        "drag" => {
            fields(
                c,
                &[
                    "points",
                    "from",
                    "to",
                    "button",
                    "x",
                    "y",
                    "end_x",
                    "end_y",
                    "hold_ms",
                    "ms",
                    "duration_ms",
                ],
            )?;
            let coords = c.get("x").is_some()
                || c.get("y").is_some()
                || c.get("end_x").is_some()
                || c.get("end_y").is_some();
            let ends = c.get("from").is_some() || c.get("to").is_some();
            let path = if let Some(v) = c.get("points") {
                if coords || ends {
                    return None;
                }
                let a = v.as_array()?;
                if a.len() < 2 || !local && a.len() > 12 {
                    return None;
                }
                a.iter().map(point).collect::<Option<Vec<_>>>()?
            } else if ends {
                if coords {
                    return None;
                }
                vec![point(&c["from"])?, point(&c["to"])?]
            } else if coords {
                let a = xy(c, false)?;
                if a.as_object()?.is_empty() {
                    return None;
                }
                if c.get("end_x").is_some() || c.get("end_y").is_some() {
                    vec![a, json!({"x":axis(&c["end_x"])?,"y":axis(&c["end_y"])?})]
                } else {
                    vec![json!({}), a]
                }
            } else {
                vec![]
            };
            json!({"type":k,"button":button(c,k)?,"points":path,"ms":duration(c,80)?})
        }
        "press" | "key" | "keys" | "hotkey" | "hold" => {
            if k == "hold"
                && !["key", "keys", "character"]
                    .iter()
                    .any(|a| c.get(*a).is_some())
            {
                fields(c, &["button", "x", "y", "hold_ms", "ms", "duration_ms"])?;
                let mut cmd = xy(c, false)?;
                cmd["type"] = json!("button_hold");
                cmd["button"] = json!(button(c, k)?);
                if hold.iter().any(|a| c.get(*a).is_some()) {
                    cmd["ms"] = json!(duration(c, 0)?);
                }
                cmd
            } else {
                fields(
                    c,
                    &[
                        "key",
                        "character",
                        "keys",
                        "modifiers",
                        "hold_ms",
                        "ms",
                        "duration_ms",
                    ],
                )?;
                let mut cmd = json!({"type":if k=="hold"{"hold"}else{"key"},"keys":keys(c,k,local)?});
                if k != "hold" || hold.iter().any(|a| c.get(*a).is_some()) {
                    cmd["ms"] = json!(duration(c, 50)?);
                }
                cmd
            }
        }
        "release" => {
            fields(c, &["key", "character", "button"])?;
            if c.get("key").is_some() || c.get("character").is_some() {
                if c.get("button").is_some() {
                    return None;
                }
                json!({"type":k,"keys":keys(c,k,local)?})
            } else if c.get("button").is_some() {
                json!({"type":k,"button":button(c,k)?})
            } else {
                json!({"type":k})
            }
        }
        // Only literal model actions. Never infer text from annotations or the prompt.
        "text" | "type" => {
            fields(c, &["text"])?;
            let text = c["text"].as_str()?;
            if !(if local { interactive_text(text) } else { supervised_text(text) }) {
                return None;
            }
            json!({"type":"text", "text":text})
        }
        _ => json!({"type":"unsupported"}),
    })
}
pub fn normalize(c: &Value, k: &str) -> Value {
    parse(c, k, false).unwrap_or_else(|| json!({"type":"malformed"}))
}

// The only public MCP shape is a canonical subset, not the service's aliases.
// Caller-specific policy is checked again in the session agent before any event.
#[allow(dead_code)]
pub fn direct(c: &Value) -> Option<Value> {
    let k = c["type"].as_str()?;
    let allowed: &[&str] = match k {
        "move" => &["x", "y"],
        "move_relative" => &["dx", "dy"],
        "click" => &["x", "y", "button", "count"],
        "scroll" => &["x", "y", "dx", "dy"],
        "drag" => &["points", "ms", "button"],
        "press" | "hold" => &["keys", "ms"],
        "release" => &["keys"],
        "wait" => &["ms"],
        "text" => &["text"],
        _ => return None,
    };
    if !c
        .as_object()?
        .iter()
        .all(|(name, v)| !v.is_null() && (name == "type" || allowed.contains(&name.as_str())))
    {
        return None;
    }
    if k == "text" {
        let s = c["text"].as_str()?;
        return (!s.is_empty()
            && s.encode_utf16().count() <= 2000
            && !s.chars().any(char::is_control))
        .then(|| c.clone());
    }
    if k == "wait" {
        return (1..=15000).contains(&c["ms"].as_u64()?).then(|| c.clone());
    }
    if let Some(ms) = c.get("ms") {
        if !(1..=6000).contains(&ms.as_u64()?) {
            return None;
        }
    }
    if k == "release" && c.get("keys").is_some() {
        return Some(json!({"type":k,"keys":list(&c["keys"]).filter(|x|!x.is_empty())?}));
    }
    if k == "drag" && !c["points"].as_array()?.iter().all(Value::is_object) {
        return None;
    }
    if k == "move" && (c.get("x").is_none() || c.get("y").is_none()) {
        return None;
    }
    if matches!(k, "press" | "hold") && c.get("keys").is_none() {
        return None;
    }
    parse(c, k, false)
}

#[cfg(test)]
mod contract {
    use super::*;
    #[test]
    fn literal_text_preserves_unicode_and_repetitions() {
        for text in ["77", " 空 格 🐈 ", "  "] {
            let expected = json!({"type":"text","text":text});
            for ty in ["computer.type", "text", "computer.text"] {
                let input = json!({"type":ty,"text":text});
                assert_eq!(normalize(&input, kind(&input).unwrap()), expected);
            }
            assert_eq!(direct(&expected), Some(expected));
        }
        for bad in [json!({"type":"type","text":""}), json!({"type":"text","text":"a\nb"}),
            json!({"type":"text","text":"a\u{2028}b"}), json!({"type":"text","text":"a\u{2029}b"}),
            json!({"type":"text","text":"a","key":"a"}), json!({"type":"text","text":"🐈".repeat(1001)})] {
            assert_eq!(normalize(&bad, kind(&bad).unwrap())["type"], "malformed");
        }
        assert!(direct(&json!({"type":"type","text":"77"})).is_none());
    }
    #[test]
    fn canonical_input_equivalence() {
        for (mcp, sky) in [
            (
                json!({"type":"hold","keys":["W","D"]}),
                json!({"type":"computer.hold","keys":["w","d"]}),
            ),
            (
                json!({"type":"press","keys":["shift","w"],"ms":2000}),
                json!({"type":"key","key":"w","modifiers":["Shift"],"duration_ms":2000}),
            ),
            (
                json!({"type":"click","x":3,"y":5,"count":2}),
                json!({"type":"double_click","x":3,"y":5}),
            ),
            (
                json!({"type":"scroll","dy":120}),
                json!({"type":"scroll","delta_y":120}),
            ),
            (
                json!({"type":"wait","ms":500}),
                json!({"type":"sleep","ms":500}),
            ),
            (json!({"type":"release"}), json!({"type":"release"})),
        ] {
            assert_eq!(direct(&mcp).unwrap(), normalize(&sky, kind(&sky).unwrap()));
        }
        for bad in [
            json!({"action":"click"}),
            json!({"type":"double_click"}),
            json!({"type":"hold","key":"w"}),
            json!({"type":"wheel","delta":1}),
            json!({"type":"press","keys":["w"],"ms":6001}),
        ] {
            assert!(direct(&bad).is_none());
        }
    }
}
