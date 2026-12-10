// 会话收尾（P5）：断开 / 注销目标会话。
//
// 与 C# `RdpSessionService.DisconnectSession / LogoffSession` 对齐的两点：
//   1. 会话号取**当前进程所在会话**（`ProcessIdToSessionId`），不是"随便找一个 Active 会话" ——
//      代理跑在谁的会话里，收尾就作用于谁；
//   2. 注销一定会杀掉代理自己。调用方必须先把握手终态与 `bye` 发出去并等一拍，
//      否则主控看到的是"代理突然消失"，而不是"收尾完成"。
//
// `bWait` 一律传 FALSE：等系统注销完再返回没有意义（进程马上就没了），
// 阻塞反而会让主控的终态帧卡在发送队列里。

const WTS_CURRENT_SERVER_HANDLE: isize = 0;

#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetCurrentProcessId() -> u32;
    fn ProcessIdToSessionId(process_id: u32, session_id: *mut u32) -> i32;
    fn GetLastError() -> u32;
}

#[link(name = "wtsapi32")]
unsafe extern "system" {
    fn WTSDisconnectSession(server: isize, session_id: u32, wait: i32) -> i32;
    fn WTSLogoffSession(server: isize, session_id: u32, wait: i32) -> i32;
}

/// 当前进程所在会话号。失败返回 `None` —— 调用方要写明"找不到会话，跳过"，
/// 不能拿 0 或 -1 去调 WTS（0 是"服务会话"，那会去断别人的台）。
pub fn current_session_id() -> Option<u32> {
    process_session_id(current_process_id())
}

pub fn process_session_id(pid: u32) -> Option<u32> {
    unsafe {
        let mut session_id: u32 = 0;
        // 非管理员查 SYSTEM 进程时这个函数会返回 FALSE 且**不写 out 参数**，
        // 所以必须判返回值，不能只看 session_id 是不是 0。
        if ProcessIdToSessionId(pid, &mut session_id) == 0 {
            return None;
        }
        Some(session_id)
    }
}

pub fn current_process_id() -> u32 { unsafe { GetCurrentProcessId() } }

/// 断开会话（保留会话本身，可再连回来）。返回给日志的说明文本。
pub fn disconnect() -> Result<String, String> {
    let session_id = current_session_id()
        .ok_or_else(|| "找不到当前会话号，跳过断开".to_string())?;
    unsafe {
        if WTSDisconnectSession(WTS_CURRENT_SERVER_HANDLE, session_id, 0) != 0 {
            Ok(format!("已断开会话 {session_id}（可用远程桌面重新连接）"))
        } else {
            Err(format!("断开会话 {session_id} 失败，Win32 错误码 {}", GetLastError()))
        }
    }
}

/// 注销会话。**调用后本进程会被系统结束**，返回 `Ok` 也只来得及写一行日志。
pub fn logoff() -> Result<String, String> {
    let session_id = current_session_id()
        .ok_or_else(|| "找不到当前会话号，跳过注销".to_string())?;
    unsafe {
        if WTSLogoffSession(WTS_CURRENT_SERVER_HANDLE, session_id, 0) != 0 {
            Ok(format!("已注销会话 {session_id}"))
        } else {
            Err(format!("注销会话 {session_id} 失败，Win32 错误码 {}", GetLastError()))
        }
    }
}

/// 让 `bye` 真正离开本机：注销前必须给写线程一点时间把队列排空。
pub fn drain_before_logoff() {
    std::thread::sleep(std::time::Duration::from_millis(300));
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn session_id_is_readable_for_this_process() {
        // 开发机一定有交互会话；服务里跑（无会话）时允许 None，但绝不能 panic。
        match current_session_id() {
            Some(id) => assert!(id < 1000, "会话号不像话：{id}"),
            None => eprintln!("当前进程没有会话号（无交互桌面）"),
        }
        assert!(current_process_id() > 0);
    }
}
