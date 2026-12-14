// 完整性级别（P6）：`hello.integrity` 只允许 `high` / `medium`。
//
// 为什么不读环境变量：那是 P1a 的临时占位。环境变量既能被伪造（任何能拉起代理的人
// 都可以写 `YOMORI_AGENT_INTEGRITY=high`），也解释不了"计划任务到底生效了没有"——
// 而后者正是这一步唯一要回答的问题。真实判据只有一条：**本进程的令牌提权了没有**。
//
// 实现上取 `TokenElevation` 而不是 `TokenElevationType`：后者在 UAC 关闭的账户上
// 恒为 Full，分不清"是真的管理员"还是"UAC 被我关了"，而前者直接答"这个令牌现在
// 是不是完整的"。C# 侧用的是 `Environment.IsPrivilegedProcess`，语义与它一致。

use std::ffi::c_void;
use crate::log::AgentLog;

/// `TOKEN_QUERY`
const TOKEN_QUERY: u32 = 0x0008;
/// `TokenElevation`（TOKEN_INFORMATION_CLASS 枚举序号，别改成别的档）
const TOKEN_ELEVATION: i32 = 20;

/// `TOKEN_ELEVATION` 包含一个 DWORD，长度为 4 字节。
#[repr(C)]
struct TokenElevation {
    token_is_elevated: u32,
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetCurrentProcess() -> *mut c_void;
    fn GetLastError() -> u32;
    fn CloseHandle(handle: *mut c_void) -> i32;
}

#[link(name = "advapi32")]
unsafe extern "system" {
    fn OpenProcessToken(process: *mut c_void, desired_access: u32, token: *mut *mut c_void) -> i32;
    fn GetTokenInformation(
        token: *mut c_void,
        class: i32,
        info: *mut c_void,
        len: u32,
        returned: *mut u32,
    ) -> i32;
}

fn probe(mut report: impl FnMut(&'static str, u32)) -> Option<bool> {
    unsafe {
        let mut token: *mut c_void = std::ptr::null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            report("agent_token_open_failed", GetLastError());
            return None;
        }
        if token.is_null() {
            report("agent_token_handle_missing", 0);
            return None;
        }

        let elevation = query_token_elevation(token);
        let cleanup_code = if CloseHandle(token) == 0 { Some(GetLastError()) } else { None };
        if let Err((stage, code)) = elevation {
            report(stage, code);
        }
        if let Some(code) = cleanup_code {
            report("agent_token_close_failed", code);
        }
        elevation.ok()
    }
}

unsafe fn query_token_elevation(token: *mut c_void) -> Result<bool, (&'static str, u32)> {
    let mut info = TokenElevation { token_is_elevated: 0 };
    let mut returned = 0;
    let len = std::mem::size_of::<TokenElevation>() as u32;
    let ok = unsafe {
        GetTokenInformation(token, TOKEN_ELEVATION, (&mut info as *mut TokenElevation).cast(), len, &mut returned)
    };
    if ok == 0 {
        return Err(("agent_token_query_failed", unsafe { GetLastError() }));
    }
    if returned != len {
        return Err(("agent_token_size_invalid", returned));
    }
    Ok(info.token_is_elevated != 0)
}

/// `None` 表示没有探测结果，`Some(false)` 表示令牌确实未提权。
pub fn is_elevated() -> Option<bool> { probe(|_, _| {}) }

pub fn probe_with_log(log: &AgentLog, id: &str, task: i32) -> Option<bool> {
    let started = std::time::Instant::now();
    probe(|stage, value| log.trace(stage, id, task, i64::from(value), started.elapsed().as_millis() as u64))
}

/// `high` / `medium`。探测失败按 `medium` 上报 —— 宁可让主控显示"未提权"，
/// 也不要谎报"已提权"之后用户点目标程序还是弹 UAC。
pub fn label() -> &'static str {
    match is_elevated() {
        Some(true) => "high",
        _ => "medium",
    }
}

/// 日志里给人看的那一句。
pub fn describe() -> &'static str {
    describe_elevation(is_elevated())
}

pub fn describe_elevation(elevated: Option<bool>) -> &'static str {
    match elevated {
        Some(true) => "管理员（已提权）",
        Some(false) => "普通用户（未提权）",
        None => "权限令牌探测失败",
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn label_is_one_of_two_values() {
        // 主控按 `high` / `medium` 两个值标"已提权 / 未提权"，多一个值就没有对应文案。
        let value = label();
        assert!(value == "high" || value == "medium", "意外的完整性级别：{value}");
    }

    #[test]
    fn describe_matches_label() {
        let description = describe();
        match label() {
            "high" => assert!(description.contains("已提权")),
            _ => assert!(description.contains("未提权") || description.contains("探测失败")),
        }
    }

    #[test]
    fn probe_is_consistent_across_calls() {
        // 同一进程内连查两次必须是同一个答案，否则说明句柄没释放或结构体写坏了。
        assert_eq!(is_elevated(), is_elevated());
    }

    #[test]
    fn invalid_token_returns_original_query_error() {
        let error = unsafe { query_token_elevation(std::ptr::null_mut()) }.unwrap_err();
        assert_eq!(error, ("agent_token_query_failed", 6));
        assert_ne!(describe_elevation(None), describe_elevation(Some(false)));
    }
}
