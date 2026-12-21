// TCP/NDJSON 协议帧（v1，见 docs/agent-protocol.md）。
//
// 纪律：
//   1. 字段名与顺序都是协议的一部分，serde 结构体字段顺序必须照着 P0 黄金样本写；
//   2. 信封 camelCase，command.tasks[] / events / records 内层沿用 C# 模型的键名
//      （事件是 PascalCase，见 tests/fixtures/agent/status-running.ndjson）；
//   3. 帧尾只能有一个 \n，不允许 \r。

use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::io::{BufRead, BufReader, Read};

pub const MAX_LINE_BYTES: usize = 1024 * 1024;
pub const MAX_SHOT_LINE_BYTES: usize = 12 * 1024 * 1024;

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
pub struct TaskEvent {
    #[serde(default)]
    pub seq: i64,
    #[serde(default)]
    pub kind: String,
    #[serde(default)]
    pub time: String,
    #[serde(default)]
    pub task_name: String,
    #[serde(default)]
    pub message: String,
    #[serde(default)]
    pub index: i32,
    #[serde(default)]
    pub total: i32,
    #[serde(default)]
    pub elapsed_seconds: i32,
    #[serde(default)]
    pub is_abnormal: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
pub struct CandidateProcess {
    #[serde(default)]
    pub task: String,
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub pid: i32,
}

fn is_zero(value: &u64) -> bool { *value == 0 }
fn is_zero_i32(value: &i32) -> bool { *value == 0 }
fn is_zero_u8(value: &u8) -> bool { *value == 0 }
fn is_false(value: &bool) -> bool { !*value }

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct WindowInput {
    pub action: String,
    pub binding: Option<String>,
    pub frame_seq: Option<i64>,
    pub lease_id: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum Frame {
    Challenge {
        #[serde(default)]
        id: String,
        #[serde(default)]
        nonce: String,
    },
    Auth {
        #[serde(default)]
        id: String,
        #[serde(default)]
        mac: String,
        #[serde(rename = "agentNonce", default)]
        agent_nonce: String,
    },
    Hello {
        #[serde(default)]
        id: String,
        #[serde(rename = "agentVersion", default)]
        agent_version: String,
        #[serde(rename = "impl", default)]
        implementation: String,
        #[serde(default)]
        user: String,
        #[serde(rename = "sessionId", default)]
        session_id: i32,
        #[serde(default)]
        integrity: String,
        #[serde(default)]
        pid: i32,
        #[serde(rename = "lastCommandId", default)]
        last_command_id: String,
        #[serde(rename = "activeCommandId", default, skip_serializing_if = "String::is_empty")]
        active_command_id: String,
        #[serde(rename = "lastPhase", default)]
        last_phase: String,
        #[serde(rename = "supportsPause", default, skip_serializing_if = "is_false")]
        supports_pause: bool,
        #[serde(rename = "conditionalQueueTerminal", default, skip_serializing_if = "is_false")]
        conditional_queue_terminal: bool,
        #[serde(rename = "masExecutor", default, skip_serializing_if = "is_zero_i32")]
        mas_executor: i32,
        #[serde(rename = "accountSid", default, skip_serializing_if = "String::is_empty")]
        account_sid: String,
    },
    HelloOk {
        #[serde(default)]
        id: String,
        #[serde(rename = "serverVersion", default)]
        server_version: String,
        #[serde(rename = "heartbeatSeconds", default)]
        heartbeat_seconds: i32,
    },
    HelloReject {
        #[serde(default)]
        id: String,
        #[serde(default)]
        reason: String,
    },
    Command {
        #[serde(default)]
        id: String,
        #[serde(rename = "createdAt", default)]
        created_at: String,
        #[serde(rename = "controllerUser", default)]
        controller_user: String,
        #[serde(default)]
        tasks: Vec<Value>,
        #[serde(rename = "shutdownAfterDone", default)]
        shutdown_after_done: bool,
        #[serde(rename = "shutdownDelaySeconds", default)]
        shutdown_delay_seconds: i32,
        #[serde(rename = "enableTimeoutScreenshot", default)]
        enable_timeout_screenshot: bool,
        #[serde(rename = "enableLogErrorScreenshot", default, skip_serializing_if = "std::ops::Not::not")]
        enable_log_error_screenshot: bool,
        #[serde(rename = "enableModelLogErrorScreenshot", default, skip_serializing_if = "std::ops::Not::not")]
        enable_model_log_error_screenshot: bool,
        #[serde(rename = "preWaitDoneForOrder", default)]
        pre_wait_done_for_order: i32,
        #[serde(rename = "notifyOnTaskDone", default)]
        notify_on_task_done: bool,
        #[serde(rename = "notifyOnAllDone", default)]
        notify_on_all_done: bool,
        #[serde(rename = "includeStatsRuns", default, skip_serializing_if = "std::ops::Not::not")]
        include_stats_runs: bool,
    },
    Ack {
        #[serde(default)]
        id: String,
        #[serde(default)]
        ok: bool,
    },
    Status {
        #[serde(default)]
        id: String,
        #[serde(rename = "agentUser", default)]
        agent_user: String,
        #[serde(rename = "agentVersion", default)]
        agent_version: String,
        #[serde(default)]
        phase: String,
        #[serde(rename = "terminalOutcome", default, skip_serializing_if = "String::is_empty")]
        terminal_outcome: String,
        #[serde(rename = "statusText", default)]
        status_text: String,
        #[serde(rename = "currentTask", default)]
        current_task: String,
        #[serde(default)]
        progress: i32,
        #[serde(default)]
        total: i32,
        #[serde(rename = "elapsedSeconds", default)]
        elapsed_seconds: i32,
        #[serde(rename = "updatedAt", default)]
        updated_at: String,
        #[serde(default)]
        machine: String,
        #[serde(default)]
        events: Vec<TaskEvent>,
        #[serde(rename = "liveLogProtocol", default)]
        live_log_protocol: i32,
        #[serde(rename = "liveLogError", default)]
        live_log_error: String,
        #[serde(rename = "candidateProcesses", default)]
        candidate_processes: Vec<CandidateProcess>,
    },
    Log {
        #[serde(default)]
        id: String,
        #[serde(default)]
        seq: i64,
        #[serde(default)]
        time: String,
        #[serde(rename = "taskName", default)]
        task_name: String,
        #[serde(default)]
        message: String,
        #[serde(default = "default_level")]
        level: String,
        #[serde(rename = "isAbnormal", default)]
        is_abnormal: bool,
        #[serde(default)]
        compact: bool,
        #[serde(default)]
        kind: String,
        #[serde(rename = "captureTail", default, skip_serializing_if = "is_zero")]
        capture_tail: u64,
        #[serde(rename = "rawCaptureId", default, skip_serializing_if = "String::is_empty")]
        raw_capture_id: String,
    },
    Stop {
        #[serde(default)]
        id: String,
        #[serde(default)]
        emergency: bool,
    },
    #[serde(rename = "set_paused")]
    SetPaused {
        #[serde(default)]
        id: String,
        #[serde(default)]
        paused: bool,
    },
    CaptureLogError {
        id: String,
        #[serde(rename = "taskName")]
        task_name: String,
        #[serde(rename = "captureId")]
        capture_id: String,
        #[serde(rename = "tailToken")]
        tail_token: u64,
    },
    Stats {
        #[serde(default)]
        id: String,
        #[serde(default)]
        records: Vec<Value>,
        #[serde(default, skip_serializing_if = "Vec::is_empty")]
        runs: Vec<Value>,
    },
    Shot {
        #[serde(default)]
        id: String,
        #[serde(rename = "taskName", default)]
        task_name: String,
        /// `before_kill` / `after_kill`。C# 只把这两段写进本地文件名，
        /// 走帧回传时必须单独给一个字段，否则主控收到两张同名图只能靠顺序猜。
        #[serde(default)]
        stage: String,
        #[serde(rename = "captureId", default, skip_serializing_if = "String::is_empty")]
        capture_id: String,
        #[serde(default = "default_mime")]
        mime: String,
        #[serde(default)]
        width: i32,
        #[serde(default)]
        height: i32,
        #[serde(default)]
        data: String,
    },
    Ping {
        #[serde(default)]
        id: String,
        #[serde(default)]
        t: i64,
    },
    Pong {
        #[serde(default)]
        id: String,
        #[serde(default)]
        t: i64,
    },
    Bye {
        #[serde(default)]
        id: String,
        #[serde(default)]
        reason: String,
    },
    McpCall {
        #[serde(default)]
        id: String,
        #[serde(default)]
        op: String,
        #[serde(default)]
        x: i32,
        #[serde(default)]
        y: i32,
        #[serde(rename = "endX", default)]
        end_x: i32,
        #[serde(rename = "endY", default)]
        end_y: i32,
        #[serde(default)]
        width: i32,
        #[serde(default)]
        height: i32,
        #[serde(rename = "maxWidth", default)]
        max_width: i32,
        #[serde(default)]
        delta: i32,
        #[serde(default)]
        scancode: i32,
        #[serde(default)]
        extended: bool,
        #[serde(rename = "holdMs", default)]
        hold_ms: i32,
        #[serde(default)]
        button: String,
        #[serde(default)]
        key: String,
        #[serde(default)]
        text: String,
        #[serde(rename = "processExe", default, skip_serializing_if = "Option::is_none")]
        process_exe: Option<String>,
        #[serde(rename = "windowInput", default, skip_serializing_if = "Option::is_none")]
        window_input: Option<WindowInput>,
        #[serde(rename = "afterInputSequence", default, skip_serializing_if = "Option::is_none")]
        after_input_sequence: Option<i64>,
        #[serde(rename = "frameTiming", default, skip_serializing_if = "std::ops::Not::not")]
        frame_timing: bool,
        #[serde(default, skip_serializing_if = "std::ops::Not::not")]
        diagnostics: bool,
    },
    McpReply {
        #[serde(default)]
        id: String,
        #[serde(default)]
        ok: bool,
        #[serde(default)]
        error: String,
        #[serde(default)]
        width: i32,
        #[serde(default)]
        height: i32,
        #[serde(rename = "sourceWidth", default)]
        source_width: i32,
        #[serde(rename = "sourceHeight", default)]
        source_height: i32,
        #[serde(rename = "frameSeq", default)]
        frame_seq: i64,
        #[serde(rename = "capturedAtMs", default)]
        captured_at_ms: i64,
        #[serde(default)]
        data: String,
        #[serde(rename = "windowBinding", default, skip_serializing_if = "Option::is_none")]
        window_binding: Option<String>,
        // Optional microseconds: worker queue, worker total, new frame, clock, export.
        #[serde(rename = "frameTimingUs", default, skip_serializing_if = "Option::is_none")]
        frame_timing_us: Option<[Option<u64>; 5]>,
    },
    #[serde(rename = "rel_mouse")]
    RelMouse {
        #[serde(default)]
        id: String,
        #[serde(default, skip_serializing_if = "is_zero_i32")]
        dx: i32,
        #[serde(default, skip_serializing_if = "is_zero_i32")]
        dy: i32,
        #[serde(default, skip_serializing_if = "is_zero_i32")]
        wheel: i32,
        #[serde(default, skip_serializing_if = "is_zero_u8")]
        down: u8,
        #[serde(default, skip_serializing_if = "is_zero_u8")]
        up: u8,
        #[serde(rename = "releaseAll", default, skip_serializing_if = "is_false")]
        release_all: bool,
    },
    MasData {
        #[serde(default)]
        id: String,
        #[serde(rename = "executionId", default)]
        execution_id: String,
        #[serde(default)]
        seq: i64,
        #[serde(default)]
        data: String,
    },
    MasAck {
        #[serde(default)]
        id: String,
        #[serde(rename = "executionId", default)]
        execution_id: String,
        #[serde(default)]
        seq: i64,
    },
    MasReady {
        #[serde(default)]
        id: String,
        #[serde(rename = "executionId", default)]
        execution_id: String,
        #[serde(default)]
        pid: i32,
    },
    MasClosed {
        #[serde(default)]
        id: String,
        #[serde(rename = "executionId", default)]
        execution_id: String,
        #[serde(default)]
        reason: String,
    },
    #[serde(rename = "mas_component_begin")]
    MasComponentBegin {
        #[serde(default)]
        id: String,
        #[serde(rename = "executionId", default)]
        execution_id: String,
        #[serde(default)]
        name: String,
        #[serde(default)]
        hash: String,
        #[serde(default)]
        bytes: u64,
    },
    #[serde(rename = "mas_component_data")]
    MasComponentData {
        #[serde(default)]
        id: String,
        #[serde(rename = "executionId", default)]
        execution_id: String,
        #[serde(default)]
        name: String,
        #[serde(default)]
        seq: i64,
        #[serde(default)]
        data: String,
    },
    #[serde(rename = "mas_component_ack")]
    MasComponentAck {
        #[serde(default)]
        id: String,
        #[serde(rename = "executionId", default)]
        execution_id: String,
        #[serde(default)]
        name: String,
        #[serde(default)]
        seq: i64,
    },
    #[serde(rename = "mas_component_abort")]
    MasComponentAbort {
        #[serde(default)]
        id: String,
        #[serde(rename = "executionId", default)]
        execution_id: String,
        #[serde(default)]
        name: String,
        #[serde(default)]
        reason: String,
    },
    #[serde(rename = "mas_component_result")]
    MasComponentResult {
        #[serde(default)]
        id: String,
        #[serde(rename = "executionId", default)]
        execution_id: String,
        #[serde(default)]
        name: String,
        #[serde(default)]
        ok: bool,
        #[serde(default)]
        error: String,
    },
    #[serde(rename = "mas_download_begin")]
    MasDownloadBegin {
        #[serde(default)]
        id: String,
        #[serde(rename = "executionId", default)]
        execution_id: String,
        #[serde(rename = "transferId", default)]
        transfer_id: String,
        #[serde(rename = "accountSid", default)]
        account_sid: String,
        #[serde(default)]
        name: String,
        #[serde(default)]
        hash: String,
        #[serde(default)]
        bytes: u64,
    },
    #[serde(rename = "mas_download_data")]
    MasDownloadData {
        #[serde(default)]
        id: String,
        #[serde(rename = "executionId", default)]
        execution_id: String,
        #[serde(rename = "transferId", default)]
        transfer_id: String,
        #[serde(default)]
        seq: i64,
        #[serde(default)]
        data: String,
    },
    #[serde(rename = "mas_download_ack")]
    MasDownloadAck {
        #[serde(default)]
        id: String,
        #[serde(rename = "executionId", default)]
        execution_id: String,
        #[serde(rename = "transferId", default)]
        transfer_id: String,
        #[serde(default)]
        seq: i64,
    },
    #[serde(rename = "mas_download_abort")]
    MasDownloadAbort {
        #[serde(default)]
        id: String,
        #[serde(rename = "executionId", default)]
        execution_id: String,
        #[serde(rename = "transferId", default)]
        transfer_id: String,
        #[serde(default)]
        reason: String,
    },
    #[serde(rename = "mas_download_result")]
    MasDownloadResult {
        #[serde(default)]
        id: String,
        #[serde(rename = "executionId", default)]
        execution_id: String,
        #[serde(rename = "transferId", default)]
        transfer_id: String,
        #[serde(default)]
        ok: bool,
        #[serde(default)]
        error: String,
        #[serde(default)]
        path: String,
    },
}

fn default_level() -> String { "info".to_string() }
fn default_mime() -> String { "image/png".to_string() }

impl Frame {
    pub fn to_line(&self) -> Result<String, String> {
        let line = serde_json::to_string(self).map_err(|e| e.to_string())?;
        let limit = match self {
            Frame::Shot { .. } | Frame::McpReply { .. } => MAX_SHOT_LINE_BYTES,
            _ => MAX_LINE_BYTES,
        };
        if line.as_bytes().len() > limit {
            return Err(format!("帧超过 {} 字节上限", limit));
        }
        Ok(line)
    }

    pub fn id(&self) -> &str {
        match self {
            Frame::Challenge { id, .. }
            | Frame::Auth { id, .. }
            | Frame::Hello { id, .. }
            | Frame::HelloOk { id, .. }
            | Frame::HelloReject { id, .. }
            | Frame::Command { id, .. }
            | Frame::Ack { id, .. }
            | Frame::Status { id, .. }
            | Frame::Log { id, .. }
            | Frame::Stop { id, .. }
            | Frame::SetPaused { id, .. }
            | Frame::CaptureLogError { id, .. }
            | Frame::Stats { id, .. }
            | Frame::Shot { id, .. }
            | Frame::Ping { id, .. }
            | Frame::Pong { id, .. }
            | Frame::Bye { id, .. }
            | Frame::McpCall { id, .. }
            | Frame::McpReply { id, .. }
            | Frame::RelMouse { id, .. }
            | Frame::MasData { id, .. }
            | Frame::MasAck { id, .. }
            | Frame::MasReady { id, .. }
            | Frame::MasClosed { id, .. }
            | Frame::MasComponentBegin { id, .. }
            | Frame::MasComponentData { id, .. }
            | Frame::MasComponentAck { id, .. }
            | Frame::MasComponentAbort { id, .. }
            | Frame::MasComponentResult { id, .. }
            | Frame::MasDownloadBegin { id, .. }
            | Frame::MasDownloadData { id, .. }
            | Frame::MasDownloadAck { id, .. }
            | Frame::MasDownloadAbort { id, .. }
            | Frame::MasDownloadResult { id, .. } => id,
        }
    }
}

pub fn parse_line(line: &str) -> Result<Frame, String> {
    let bytes = line.as_bytes();
    if bytes.len() > MAX_SHOT_LINE_BYTES {
        return Err("帧超过 12 MB 上限".to_string());
    }
    if bytes.is_empty() {
        return Err("空帧".to_string());
    }
    serde_json::from_str(line).map_err(|e| format!("协议帧解析失败：kind={:?} line={} column={} bytes={}",
        e.classify(), e.line(), e.column(), bytes.len()))
}

/// 阻塞读一行帧。read_line 内部处理拆包；粘包靠下一次 read_frame 处理。
pub fn read_frame<R: Read>(reader: &mut BufReader<R>) -> Result<Option<Frame>, String> {
    let mut line = String::new();
    let count = reader.read_line(&mut line).map_err(|e| e.to_string())?;
    if count == 0 {
        return Ok(None);
    }
    if !line.ends_with('\n') {
        return Err("连接关闭时残留未以换行结束的字节".to_string());
    }
    let line = line.trim_end_matches('\n').trim_end_matches('\r');
    parse_line(line).map(Some)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn window_mcp_wire_contract() {
        let reply = r#"{"type":"mcp_reply","id":"c1","ok":true,"error":"","width":0,"height":0,"sourceWidth":0,"sourceHeight":0,"frameSeq":0,"capturedAtMs":10,"data":"window_capture_v1"}"#;
        assert_eq!(parse_line(reply).unwrap().to_line().unwrap(), reply);
        let call = r#"{"type":"mcp_call","id":"c2","op":"observe_window","processExe":"game.exe"}"#;
        let timed = reply.replace("window_capture_v1\"", "window_capture_v1\",\"frameTimingUs\":[1,5,2,0,null]");
        assert_eq!(parse_line(&timed).unwrap().to_line().unwrap(), timed);
        let request = r#"{"type":"mcp_call","id":"t","op":"gpu_read","frameTiming":true}"#;
        assert!(matches!(parse_line(request).unwrap(), Frame::McpCall { frame_timing: true, .. }));
        let diagnostic = r#"{"type":"mcp_call","id":"d","op":"gpu_v2_read","diagnostics":true}"#;
        assert!(matches!(parse_line(diagnostic).unwrap(), Frame::McpCall { diagnostics: true, .. }));
        assert!(!parse_line(request).unwrap().to_line().unwrap().contains("diagnostics"));
        let fenced = r#"{"type":"mcp_call","id":"s","op":"gpu_control","afterInputSequence":17}"#;
        assert!(matches!(parse_line(fenced).unwrap(), Frame::McpCall { after_input_sequence: Some(17), .. }));
        let frame = parse_line(call).unwrap();
        assert!(matches!(frame, Frame::McpCall { process_exe: Some(ref exe), .. } if exe == "game.exe"));
        let value: Value = serde_json::from_str(&frame.to_line().unwrap()).unwrap();
        assert_eq!(value["processExe"].as_str(), Some("game.exe"));
        let window = r#"{"type":"mcp_reply","id":"c2","ok":true,"error":"","width":10,"height":10,"sourceWidth":10,"sourceHeight":10,"frameSeq":1,"capturedAtMs":10,"data":"png","windowBinding":"binding"}"#;
        assert_eq!(parse_line(window).unwrap().to_line().unwrap(), window);

        let press = r#"{"type":"mcp_call","id":"c3","op":"window_input","key":"W","windowInput":{"action":"key_down","binding":"binding","frameSeq":7,"leaseId":"lease"}}"#;
        let frame = parse_line(press).unwrap();
        assert!(matches!(&frame, Frame::McpCall { window_input: Some(input), .. }
            if input.action == "key_down" && input.frame_seq == Some(7)));
        let value: Value = serde_json::from_str(&frame.to_line().unwrap()).unwrap();
        assert_eq!(value["windowInput"]["leaseId"].as_str(), Some("lease"));
        for op in ["key", "window_input_capabilities", "window_input_stop"] {
            let call = format!(r#"{{"type":"mcp_call","id":"legacy-shape","op":"{op}"}}"#);
            let value: Value = serde_json::from_str(&parse_line(&call).unwrap().to_line().unwrap()).unwrap();
            assert!(value.get("windowInput").is_none());
        }
        let relative = r#"{"type":"mcp_call","id":"c4","op":"move_relative","x":-320,"y":45,"delta":4,"holdMs":10,"button":"right"}"#;
        let frame = parse_line(relative).unwrap();
        assert!(matches!(&frame, Frame::McpCall { op, x: -320, y: 45, delta: 4, hold_ms: 10, button, .. }
            if op == "move_relative" && button == "right"));
        let value: Value = serde_json::from_str(&frame.to_line().unwrap()).unwrap();
        assert_eq!(
            (value["op"].as_str(), value["x"].as_i64(), value["y"].as_i64(), value["delta"].as_i64(), value["holdMs"].as_i64(), value["button"].as_str()),
            (Some("move_relative"), Some(-320), Some(45), Some(4), Some(10), Some("right"))
        );
        let stream_move = r#"{"type":"rel_mouse","id":"","dx":-18,"dy":7}"#;
        let frame = parse_line(stream_move).unwrap();
        assert!(matches!(&frame, Frame::RelMouse { dx: -18, dy: 7, wheel: 0, down: 0, up: 0, release_all: false, .. }));
        assert_eq!(frame.to_line().unwrap(), stream_move);
        let stream_release = r#"{"type":"rel_mouse","id":"","wheel":-120,"down":1,"up":2,"releaseAll":true}"#;
        let frame = parse_line(stream_release).unwrap();
        assert!(matches!(&frame, Frame::RelMouse { dx: 0, dy: 0, wheel: -120, down: 1, up: 2, release_all: true, .. }));
        let value: Value = serde_json::from_str(&frame.to_line().unwrap()).unwrap();
        assert_eq!(
            (value["type"].as_str(), value["wheel"].as_i64(), value["down"].as_u64(), value["up"].as_u64(), value["releaseAll"].as_bool()),
            (Some("rel_mouse"), Some(-120), Some(1), Some(2), Some(true))
        );
        assert!(value.get("dx").is_none() && value.get("dy").is_none());
    }

    #[test]
    fn mas_wire_contract() {
        let data = r#"{"type":"mas_data","id":"c1","executionId":"0123456789abcdef0123456789abcdef","seq":3,"data":"AQID"}"#;
        assert_eq!(parse_line(data).unwrap().to_line().unwrap(), data);
        let ack = r#"{"type":"mas_ack","id":"c1","executionId":"0123456789abcdef0123456789abcdef","seq":3}"#;
        assert_eq!(parse_line(ack).unwrap().to_line().unwrap(), ack);
        let ready = r#"{"type":"mas_ready","id":"c1","executionId":"0123456789abcdef0123456789abcdef","pid":42}"#;
        assert_eq!(parse_line(ready).unwrap().to_line().unwrap(), ready);
        let closed = r#"{"type":"mas_closed","id":"c1","executionId":"0123456789abcdef0123456789abcdef","reason":"eof"}"#;
        assert_eq!(parse_line(closed).unwrap().to_line().unwrap(), closed);

        let hello = Frame::Hello {
            id: String::new(),
            agent_version: "3.2.16".into(),
            implementation: "rust".into(),
            user: "u".into(),
            session_id: 1,
            integrity: String::new(),
            pid: 2,
            last_command_id: String::new(),
            active_command_id: String::new(),
            last_phase: String::new(),
            supports_pause: true,
            conditional_queue_terminal: true,
            mas_executor: 4,
            account_sid: "S-1-5-21-1".into(),
        };
        let line = hello.to_line().unwrap();
        assert!(line.contains(r#""masExecutor":4"#));
        assert!(line.ends_with(r#","accountSid":"S-1-5-21-1"}"#) || line.contains(r#""accountSid":"S-1-5-21-1""#));
    }
}
