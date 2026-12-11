// 同会话按端点（账户 slug + 目标端口）单实例互斥锁：
// 防止重复拉起指向同一主控端口的两个代理进程并发写日志与抢连端口，
// 同时与计划任务按通道分配独立 agent_port 的设计保持一致，
// 不让旧端口残留进程误拦连接正确端口的实例。
//
// 使用 `Local\` 命名空间：Windows 内核按当前会话（Session ID）隔离对象，
// 不同副会话天然互不干扰。

#[cfg(windows)]
mod imp {
    const ERROR_ALREADY_EXISTS: u32 = 183;

    #[link(name = "kernel32")]
    extern "system" {
        fn CreateMutexW(
            lp_mutex_attributes: *const core::ffi::c_void,
            b_initial_owner: i32,
            lp_name: *const u16,
        ) -> isize;
        fn CloseHandle(h_object: isize) -> i32;
        fn GetLastError() -> u32;
    }

    pub struct SingleInstanceGuard {
        handle: isize,
    }

    impl SingleInstanceGuard {
        /// 尝试获取给定名称的会话级互斥锁。
        /// - `Ok(Some(guard))`：首次获取成功，持有至进程退出。
        /// - `Ok(None)`：同会话已有另一个实例持有该锁，应优雅退出。
        /// - `Err(code)`：系统调用失败（不应阻断主流程，调用方可记录日志后继续）。
        pub fn try_acquire_named(mutex_name: &str) -> Result<Option<Self>, u32> {
            let wide: Vec<u16> = mutex_name.encode_utf16().chain(std::iter::once(0)).collect();
            let handle = unsafe { CreateMutexW(core::ptr::null(), 0, wide.as_ptr()) };
            if handle == 0 {
                return Err(unsafe { GetLastError() });
            }
            let last_err = unsafe { GetLastError() };
            if last_err == ERROR_ALREADY_EXISTS {
                unsafe {
                    CloseHandle(handle);
                }
                return Ok(None);
            }
            Ok(Some(Self { handle }))
        }
    }

    impl Drop for SingleInstanceGuard {
        fn drop(&mut self) {
            if self.handle != 0 {
                unsafe {
                    CloseHandle(self.handle);
                }
                self.handle = 0;
            }
        }
    }
}

#[cfg(not(windows))]
mod imp {
    pub struct SingleInstanceGuard;

    impl SingleInstanceGuard {
        pub fn try_acquire_named(_mutex_name: &str) -> Result<Option<Self>, u32> {
            Ok(Some(Self))
        }
    }
}

pub use imp::SingleInstanceGuard;

/// 为指定账户 slug 与主控连接端口构造会话级单实例互斥锁名。
pub fn mutex_name_for_endpoint(slug: &str, port: u16) -> String {
    let cleaned: String = slug
        .chars()
        .map(|c| {
            if c.is_ascii_alphanumeric() || c == '_' || c == '-' || c == '.' {
                c.to_ascii_lowercase()
            } else {
                '_'
            }
        })
        .collect();
    let suffix = if cleaned.is_empty() {
        "default".to_string()
    } else {
        cleaned
    };
    format!("Local\\Yomori.Agent.{suffix}.{port}")
}

/// 尝试获取当前副会话中指定账户与端口的单实例锁。
pub fn try_acquire_for_endpoint(slug: &str, port: u16) -> Result<Option<SingleInstanceGuard>, u32> {
    SingleInstanceGuard::try_acquire_named(&mutex_name_for_endpoint(slug, port))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mutex_name_includes_local_namespace_sanitized_slug_and_port() {
        assert_eq!(
            mutex_name_for_endpoint("Gamer", 23201),
            "Local\\Yomori.Agent.gamer.23201"
        );
        assert_eq!(
            mutex_name_for_endpoint("a\\b/c", 23202),
            "Local\\Yomori.Agent.a_b_c.23202"
        );
        assert_eq!(
            mutex_name_for_endpoint("", 23201),
            "Local\\Yomori.Agent.default.23201"
        );
    }

    #[test]
    fn same_endpoint_blocks_while_different_port_succeeds() {
        let base = format!(
            "unittest_{}_{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        );
        let first = try_acquire_for_endpoint(&base, 23201)
            .expect("first CreateMutexW should succeed");
        assert!(first.is_some(), "first acquire must obtain the mutex");

        let duplicate = try_acquire_for_endpoint(&base, 23201)
            .expect("duplicate CreateMutexW should succeed with ALREADY_EXISTS");
        assert!(duplicate.is_none(), "same slug+port must be blocked");

        let other_port = try_acquire_for_endpoint(&base, 23202)
            .expect("different port CreateMutexW should succeed");
        assert!(other_port.is_some(), "different port must not be blocked by stale port");

        drop(first);
        drop(other_port);

        let reacquired = try_acquire_for_endpoint(&base, 23201)
            .expect("reacquire after drop should succeed");
        assert!(reacquired.is_some(), "mutex must be reacquirable after drop");
    }
}
