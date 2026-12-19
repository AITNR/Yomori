use serde_json::{json, Value};
use std::{
    io::{Read, Write},
    os::windows::process::CommandExt,
    process::{Command, Stdio},
    thread,
    time::{Duration, Instant},
};

#[link(name = "kernel32")]
extern "system" {
    fn OpenEventW(access: u32, inherit: i32, name: *const u16) -> isize;
    fn SetEvent(handle: isize) -> i32;
    fn CloseHandle(handle: isize) -> i32;
}

fn request_stop(pid: u32) -> bool {
    let name: Vec<_> = format!("Yomori.Dispatch.{pid}")
        .encode_utf16()
        .chain([0])
        .collect();
    // Name is NUL-terminated. Close only the handle returned by this call.
    unsafe {
        let handle = OpenEventW(2, 0, name.as_ptr());
        if handle == 0 {
            return false;
        }
        let signalled = SetEvent(handle) != 0;
        CloseHandle(handle);
        signalled
    }
}

const BOOTSTRAP: &str = "[Console]::InputEncoding=[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false);$packet=[Console]::In.ReadToEnd()|ConvertFrom-Json;$request=$packet.request;$operation=$packet.operation;& ([scriptblock]::Create($packet.code))";
const CODE: &str = include_str!("../../tools/ScriptDispatch.ps1");

pub(crate) fn invoke(
    input: &str,
    probe: bool,
    seconds: i32,
    attempt: &str,
    stopped: impl Fn() -> bool,
) -> Result<Value, String> {
    let request: Value = serde_json::from_str(input).map_err(|_| "执行配置无效，请重新识别。")?;
    let cooperative = !probe && request["kind"] == "sra";
    let packet = json!({"attempt":attempt, "code": CODE, "request":request, "operation": if probe {"probe"} else {"run"}});
    let deadline = Duration::from_secs(if probe {
        15
    } else if seconds > 0 {
        seconds as u64
    } else {
        86400
    });
    let started = Instant::now();
    if stopped() {
        return Err("已取消".into());
    }
    let exe = std::path::PathBuf::from(std::env::var_os("SystemRoot").ok_or("找不到系统目录")?)
        .join("System32/WindowsPowerShell/v1.0/powershell.exe");
    let mut child = Command::new(exe)
        .args([
            "-NoLogo",
            "-NoProfile",
            "-NonInteractive",
            "-Command",
            BOOTSTRAP,
        ])
        .creation_flags(0x08000000)
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()
        .map_err(|_| "无法启动脚本执行组件。")?;
    let mut output = child.stdout.take().ok_or("无法读取执行组件输出")?;
    let reader = thread::spawn(move || {
        let mut bytes = Vec::new();
        output.read_to_end(&mut bytes).map(|_| bytes)
    });
    let mut pipe = child.stdin.take().ok_or("无法向执行组件传参")?;
    let writer = thread::spawn(move || pipe.write_all(packet.to_string().as_bytes()));
    loop {
        match child.try_wait() {
            Ok(Some(_)) => break,
            Ok(None) if !stopped() && started.elapsed() < deadline => {
                thread::sleep(Duration::from_millis(100))
            }
            _ => {
                if cooperative && request_stop(child.id()) {
                    for _ in 0..35 {
                        if !matches!(child.try_wait(), Ok(None)) {
                            break;
                        }
                        thread::sleep(Duration::from_millis(100));
                    }
                }
                let _ = child.kill();
                let _ = child.wait();
                return Err("已取消或超时，外部任务可能仍在运行，请先核对状态。".into());
            }
        }
    }
    writer
        .join()
        .map_err(|_| "执行组件写入异常")?
        .map_err(|_| "执行组件写入失败")?;
    let bytes = reader
        .join()
        .map_err(|_| "执行组件读取异常")?
        .map_err(|_| "执行组件读取失败")?;
    let reply: Value = serde_json::from_slice(&bytes)
        .map_err(|_| "执行组件未返回有效结果，请检查 PowerShell。")?;
    if let Some(error) = reply["error"].as_str() {
        return Err(error.to_owned());
    }
    Ok(reply)
}
