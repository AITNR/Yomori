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
    query_process_session_id(pid).ok()
}

pub(crate) fn query_process_session_id(pid: u32) -> Result<u32, u32> {
    unsafe {
        let mut session_id: u32 = 0;
        // 非管理员查 SYSTEM 进程时这个函数会返回 FALSE 且**不写 out 参数**，
        // 所以必须判返回值，不能只看 session_id 是不是 0。
        if ProcessIdToSessionId(pid, &mut session_id) == 0 {
            return Err(GetLastError());
        }
        Ok(session_id)
    }
}

pub fn current_process_id() -> u32 { unsafe { GetCurrentProcessId() } }

#[derive(Debug)]
pub(crate) struct FinishFailure {
    pub api: &'static str,
    pub session: Option<u32>,
    pub win32: Option<u32>,
}

/// 断开当前会话，返回 Windows 接受请求时的会话号。
pub(crate) fn disconnect() -> Result<u32, FinishFailure> {
    finish_current_session(WTSDisconnectSession, "WTSDisconnectSession")
}

/// 请求注销当前会话。系统接受后可能立即结束代理。
pub(crate) fn logoff() -> Result<u32, FinishFailure> {
    finish_current_session(WTSLogoffSession, "WTSLogoffSession")
}

fn finish_current_session(action: unsafe extern "system" fn(isize, u32, i32) -> i32,
    api: &'static str) -> Result<u32, FinishFailure> {
    let mut session = 0;
    if unsafe { ProcessIdToSessionId(current_process_id(), &mut session) } == 0 {
        let win32 = unsafe { GetLastError() };
        return Err(FinishFailure { api: "ProcessIdToSessionId", session: None, win32: Some(win32) });
    }
    apply_finish(session, action, api)
}

fn apply_finish(session: u32, action: unsafe extern "system" fn(isize, u32, i32) -> i32,
    api: &'static str) -> Result<u32, FinishFailure> {
    if session == 0 {
        return Err(FinishFailure { api: "ProcessIdToSessionId", session: Some(session), win32: None });
    }
    if unsafe { action(WTS_CURRENT_SERVER_HANDLE, session, 0) } != 0 { return Ok(session); }
    let win32 = unsafe { GetLastError() };
    Err(FinishFailure { api, session: Some(session), win32: Some(win32) })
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

    #[test]
    fn finish_records_system_errors_and_rejects_service_session() {
        #[link(name = "kernel32")]
        unsafe extern "system" { fn SetLastError(code: u32); }

        unsafe extern "system" fn reject(_: isize, _: u32, _: i32) -> i32 {
            unsafe { SetLastError(5); }
            0
        }
        unsafe extern "system" fn accept(_: isize, _: u32, _: i32) -> i32 { 1 }

        let failure = apply_finish(4, reject, "WTSLogoffSession").unwrap_err();
        assert_eq!((failure.api, failure.session, failure.win32), ("WTSLogoffSession", Some(4), Some(5)));
        assert_eq!(apply_finish(19, accept, "WTSDisconnectSession").unwrap(), 19);
        let blocked = apply_finish(0, accept, "WTSLogoffSession").unwrap_err();
        assert_eq!((blocked.api, blocked.session, blocked.win32), ("ProcessIdToSessionId", Some(0), None));
    }
}
