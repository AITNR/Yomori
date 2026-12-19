//! Remote startup-click bridge to the same isolated UI Automation helper used by the controller.

use crate::runner::StopFlag;
use crate::task::StartupClickSpec;
use serde::{Deserialize, Serialize};
use serde_json::json;
use std::fs;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const WAIT_LIMIT: Duration = Duration::from_secs(30);
const CLEANUP_GRACE: Duration = Duration::from_secs(2);
const RESPONSE_LIMIT: u64 = 262_144;
static NEXT_TEMP_ID: AtomicU64 = AtomicU64::new(1);

#[derive(Debug)]
pub(crate) struct ResultInfo {
    pub code: String,
    pub message: String,
    pub data: Option<String>,
}

#[derive(Debug, Deserialize, Serialize)]
struct HelperReply {
    #[serde(default)]
    id: String,
    #[serde(default)]
    code: String,
    #[serde(default)]
    message: String,
    #[serde(flatten)]
    fields: serde_json::Map<String, serde_json::Value>,
}

pub(crate) fn execute(settings: &StartupClickSpec, target_pid: u32, stop: &Arc<StopFlag>) -> ResultInfo {
    if !settings.is_complete() {
        return result("invalid-config", "启动后点击配置不完整。".to_string());
    }
    invoke("execute", 0, 0, Some(settings), target_pid, stop)
}

pub(crate) fn pick(action: &str, x: i32, y: i32, stop: &AtomicBool) -> ResultInfo {
    if !matches!(action, "pick-window" | "pick-button") {
        return result("invalid-request", "标注请求无效。".to_string());
    }
    invoke_pick(action, x, y, stop)
}

use std::sync::atomic::AtomicBool;

fn invoke(action: &str, x: i32, y: i32, settings: Option<&StartupClickSpec>, target_pid: u32,
    stop: &Arc<StopFlag>) -> ResultInfo {
    let helper = match helper_path() {
        Ok(path) if path.is_file() => path,
        _ => return result("helper-missing", "会话代理载荷缺少启动点击控件助手，请更新代理。".to_string()),
    };
    invoke_paths(action, x, y, settings, target_pid, &helper, || stop.is_stopped(), || stop.wait(Duration::from_millis(100)))
}

fn invoke_pick(action: &str, x: i32, y: i32, stop: &AtomicBool) -> ResultInfo {
    let helper = match helper_path() {
        Ok(path) if path.is_file() => path,
        _ => return result("helper-missing", "会话代理载荷缺少启动点击控件助手，请更新代理。".to_string()),
    };
    invoke_paths(action, x, y, None, 0, &helper, || stop.load(Ordering::Acquire), || {
        std::thread::sleep(Duration::from_millis(100));
        stop.load(Ordering::Acquire)
    })
}

fn invoke_paths(action: &str, x: i32, y: i32, settings: Option<&StartupClickSpec>, target_pid: u32,
    helper: &Path, is_stopped: impl Fn() -> bool, wait_tick: impl Fn() -> bool) -> ResultInfo {
    let id = unique_id();
    let dir = std::env::temp_dir().join("Yomori").join("StartupClick").join(&id);
    if let Err(error) = fs::create_dir_all(&dir) {
        return result("helper-start-failed", format!("无法创建控件助手请求目录：{}", error.kind()));
    }
    let input = dir.join("request.json");
    let output = dir.join("reply.json");
    let cancel = dir.join("cancel");
    let attempt = dir.join("attempt");
    let request = json!({
        "id": id,
        "action": action,
        "x": x,
        "y": y,
        "targetPid": target_pid,
        "timeoutMs": 25_000,
        "cancelPath": cancel.to_string_lossy(),
        "attemptPath": attempt.to_string_lossy(),
        "target": settings.map(target_json),
    });
    if let Err(error) = fs::write(&input, request.to_string()) {
        cleanup(&dir);
        return result("helper-start-failed", format!("无法写入控件助手请求：{}", error.kind()));
    }

    let mut child = match Command::new(helper)
        .arg("startup-click")
        .arg(&input)
        .arg(&output)
        .current_dir(helper.parent().unwrap_or_else(|| Path::new(".")))
        .creation_flags(CREATE_NO_WINDOW)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()
    {
        Ok(child) => child,
        Err(error) => {
            cleanup(&dir);
            return result("helper-start-failed", format!("无法启动控件助手：{}", error.kind()));
        }
    };

    let deadline = Instant::now() + WAIT_LIMIT;
    loop {
        if let Some(outcome) = poll_child(&mut child, &output, &attempt, &id) {
            cleanup(&dir);
            return outcome;
        }
        if is_stopped() || Instant::now() >= deadline {
            let stopped = is_stopped();
            let _ = fs::write(&cancel, []);
            let _ = child.kill();
            if wait_for_exit(&mut child, CLEANUP_GRACE) {
                let attempted = attempt.exists();
                cleanup(&dir);
                if attempted { return result("sent-unconfirmed", "点击已尝试发送，结果无法确认；不会重复执行。".to_string()); }
                return if stopped { result("cancelled", "标注或任务已取消。".to_string()) }
                    else { result("timeout", "等待控件助手超时。".to_string()) };
            }

            // Do not remove the cancel marker while a helper could still be running.
            let cleanup_dir = dir.clone();
            std::thread::spawn(move || {
                let _ = child.wait();
                cleanup(&cleanup_dir);
            });
            let attempted = attempt.exists();
            if attempted { return result("sent-unconfirmed", "点击已尝试发送，结果无法确认；不会重复执行。".to_string()); }
            return if stopped { result("cancelled", "标注或任务已取消。".to_string()) }
                else { result("timeout", "等待控件助手超时。".to_string()) };
        }
        if wait_tick() {
            let _ = fs::write(&cancel, []);
        }
    }
}

fn poll_child(child: &mut Child, output: &Path, attempt: &Path, id: &str) -> Option<ResultInfo> {
    match child.try_wait() {
        Ok(None) => None,
        Ok(Some(status)) => {
            let attempted = attempt.exists();
            if !status.success() || fs::metadata(output).map(|meta| meta.len() > RESPONSE_LIMIT).unwrap_or(true) {
                return Some(if attempted { result("sent-unconfirmed", "点击已尝试发送，结果无法确认；不会重复执行。".to_string()) }
                    else { result("helper-failed", "控件助手返回异常。".to_string()) });
            }
            let parsed = fs::read(output).ok().and_then(|bytes| serde_json::from_slice::<HelperReply>(&bytes).ok());
            match parsed.filter(|reply| reply.id == id) {
                Some(reply) => {
                    let data = serde_json::to_string(&reply).ok();
                    Some(ResultInfo { code: reply.code, message: reply.message, data })
                }
                None => Some(if attempted { result("sent-unconfirmed", "点击已尝试发送，结果无法确认；不会重复执行。".to_string()) }
                    else { result("helper-failed", "控件助手回执无效。".to_string()) }),
            }
        }
        Err(_) => Some(if attempt.exists() { result("sent-unconfirmed", "点击已尝试发送，结果无法确认；不会重复执行。".to_string()) }
            else { result("helper-failed", "无法读取控件助手状态。".to_string()) }),
    }
}

fn wait_for_exit(child: &mut Child, limit: Duration) -> bool {
    let deadline = Instant::now() + limit;
    loop {
        if child.try_wait().ok().flatten().is_some() { return true; }
        if Instant::now() >= deadline { return false; }
        std::thread::sleep(Duration::from_millis(50));
    }
}

fn helper_path() -> std::io::Result<PathBuf> {
    Ok(std::env::current_exe()?.parent().unwrap_or_else(|| Path::new(".")).join("Yomori.KeywordUia.exe"))
}

fn target_json(settings: &StartupClickSpec) -> serde_json::Value {
    json!({
        "enabled": settings.enabled,
        "windowTitle": settings.window_title,
        "windowKeywords": settings.window_keywords,
        "matchExecutableName": true,
        "buttonName": settings.button_name,
        "windowProcessPath": settings.window_process_path,
        "windowClass": settings.window_class,
        "buttonAutomationId": settings.button_automation_id,
        "buttonControlType": settings.button_control_type,
        "buttonClass": settings.button_class,
        "buttonFrameworkId": settings.button_framework_id,
        "buttonPath": settings.button_path.iter().map(|part| json!({
            "type": part.r#type,
            "automationId": part.automation_id,
            "name": part.name,
            "class": part.class,
        })).collect::<Vec<_>>(),
        "locationX": settings.location_x,
        "locationY": settings.location_y,
        "clientWidth": settings.client_width,
        "clientHeight": settings.client_height,
        "dpi": settings.dpi,
    })
}

fn unique_id() -> String {
    let mut bytes = crate::secret::random_bytes(16);
    let counter = NEXT_TEMP_ID.fetch_add(1, Ordering::Relaxed).to_le_bytes();
    bytes[..8].copy_from_slice(&counter);
    bytes.iter().map(|value| format!("{value:02x}")).collect()
}

fn cleanup(dir: &Path) {
    let _ = fs::remove_dir_all(dir);
}

fn result(code: &str, message: String) -> ResultInfo {
    ResultInfo { code: code.to_string(), message, data: None }
}
