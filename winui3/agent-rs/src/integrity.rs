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

/// `TOKEN_QUERY`
const TOKEN_QUERY: u32 = 0x0008;
/// `TokenElevation`（TOKEN_INFORMATION_CLASS 枚举序号，别改成别的档）
const TOKEN_ELEVATION: i32 = 20;

/// `TOKEN_ELEVATION`。x64 下只有一个 DWORD，8 字节（含对齐），
/// `GetTokenInformation` 会校验长度，多给不会错，少给会失败。
#[repr(C)]
struct TokenElevation {
    token_is_elevated: u32,
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetCurrentProcess() -> *mut c_void;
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
    fn CloseHandle(handle: isize) -> i32;
}

/// 当前进程是否以提权令牌运行。
///
/// 查不到时返回 `None`（而不是猜一个 `false`）：调用方要能把"探测失败"和
/// "确实没提权"分开写日志 —— 这两件事的排查方向完全不同。
pub fn is_elevated() -> Option<bool> {
    unsafe {
        let mut token: *mut c_void = std::ptr::null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            return None;
        }
        if token.is_null() {
            return None;
        }

        let mut info = TokenElevation { token_is_elevated: 0 };
        let mut returned: u32 = 0;
        let ok = GetTokenInformation(
            token,
            TOKEN_ELEVATION,
            &mut info as *mut TokenElevation as *mut c_void,
            std::mem::size_of::<TokenElevation>() as u32,
            &mut returned,
        );
        let _ = CloseHandle(token as isize);

        if ok == 0 {
            return None;
        }
        Some(info.token_is_elevated != 0)
    }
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
    match label() {
        "high" => "管理员（已提权）",
        _ => "普通用户（未提权）",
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
        match label() {
            "high" => assert!(describe().contains("已提权")),
            _ => assert!(describe().contains("未提权")),
        }
    }

    #[test]
    fn probe_is_consistent_across_calls() {
        // 同一进程内连查两次必须是同一个答案，否则说明句柄没释放或结构体写坏了。
        assert_eq!(is_elevated(), is_elevated());
    }
}
