// MARYCOMPLEX/OpenDive @ ce92d3455ad58a07003ce7226f57e3b81c0dd61d (MIT)
// Copyright (c) 2026 MARYCOMPLEX. See third_party/opendive/{LICENSE,NOTICE}.
use serde_json::{Value, json};
pub fn build_bootstrap_payload(
    prompt: &str,
    offer_sdp: &str,
    model: &str,
    reasoning: &str,
) -> Value {
    let input = if prompt.trim().is_empty() {
        json!([])
    } else {
        json!([{
            "type": "message",
            "role": "user",
            "content": [{ "type": "input_text", "text": prompt }]
        }])
    };

    json!({
        "session": {
            "type": "skydive",
            "model": model,
            "frame_telemetry": true,
            "input": input,
            "computer": {
                "platform": "windows",
                "inspect": true,
                "reasoning_effort": reasoning,
                "command_extensions": ["confirm", "annotations.clear"],
                "previews": ["label_text", "ink"],
                "keyboard": {
                    "keys": [
                        "alt", "backspace", "ctrl", "delete", "down", "end",
                        "enter", "escape", "home", "left", "pagedown", "pageup",
                        "right", "shift", "space", "tab", "up", "win"
                    ]
                },
                "drawing": {
                    "supported": [
                        "canvas", "ink", "box", "fill", "rect", "line",
                        "platter", "circle", "arc", "polyline", "label"
                    ]
                },
                "timing": {
                    "sleep_mode": "elapsed_credit",
                    "client_monotonic": true,
                    "client_action_freshness": true
                }
            }
        },
        "transport": {
            "type": "webrtc",
            "dcid": 0,
            "sdp": offer_sdp,
            "instant_connect": true
        }
    })
}
