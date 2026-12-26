//! Anonymous per-attempt job; no kill-on-close. Children are assigned before their
//! first instruction, and later descendants inherit the same job.
use super::*;
use std::sync::{
    atomic::{AtomicBool, Ordering},
    Mutex,
};
#[repr(C)]
struct ThreadEntry {
    size: u32,
    usage: u32,
    tid: u32,
    pid: u32,
    base: i32,
    delta: i32,
    flags: u32,
}
#[link(name = "kernel32")]
extern "system" {
    fn CreateJobObjectW(attr: usize, name: usize) -> isize;
    fn TerminateJobObject(job: isize, exit_code: u32) -> i32;
    fn AssignProcessToJobObject(job: isize, process: isize) -> i32;
    fn QueryInformationJobObject(
        job: isize,
        kind: u32,
        data: *mut usize,
        size: u32,
        ret: *mut u32,
    ) -> i32;
    fn Thread32First(snapshot: isize, entry: *mut ThreadEntry) -> i32;
    fn Thread32Next(snapshot: isize, entry: *mut ThreadEntry) -> i32;
    fn OpenThread(access: u32, inherit: i32, id: u32) -> isize;
    fn GetProcessIdOfThread(handle: isize) -> u32;
    fn ResumeThread(handle: isize) -> u32;
}
fn handle(raw: isize) -> std::io::Result<OwnedHandle> {
    if raw == 0 || raw == -1 {
        Err(std::io::Error::last_os_error())
    } else {
        Ok(unsafe { OwnedHandle::from_raw_handle(raw as _) })
    }
}
fn raw(h: &OwnedHandle) -> isize {
    h.as_raw_handle() as isize
}
fn primary_thread(pid: u32) -> std::io::Result<OwnedHandle> {
    unsafe {
        let list = handle(CreateToolhelp32Snapshot(4, 0))?;
        let mut e: ThreadEntry = std::mem::zeroed();
        e.size = std::mem::size_of_val(&e) as u32;
        let mut found = None;
        let mut ok = Thread32First(raw(&list), &mut e);
        while ok != 0 {
            if e.pid == pid {
                if found.is_some() {
                    return Err(std::io::Error::other("ambiguous suspended thread"));
                }
                let h = handle(OpenThread(0x802, 0, e.tid))?;
                if GetProcessIdOfThread(raw(&h)) != pid {
                    return Err(std::io::Error::other("thread owner changed"));
                }
                found = Some(h);
            }
            e.size = std::mem::size_of_val(&e) as u32;
            ok = Thread32Next(raw(&list), &mut e);
        }
        if std::io::Error::last_os_error().raw_os_error() != Some(ERROR_NO_MORE_FILES) {
            return Err(std::io::Error::last_os_error());
        }
        found.ok_or_else(|| std::io::Error::other("missing suspended thread"))
    }
}
pub(crate) struct StallJob {
    handle: OwnedHandle,
    mode: StallJobMode,
    roots: Mutex<HashMap<u32, OwnedHandle>>,
    incomplete: AtomicBool,
    sealed: AtomicBool,
    launching: Mutex<()>,
}
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum StallJobMode {
    Strict,
    BestEffort,
}
impl StallJob {
    pub(crate) fn strict() -> std::io::Result<Self> {
        Self::new(StallJobMode::Strict)
    }
    pub(crate) fn best_effort() -> std::io::Result<Self> {
        Self::new(StallJobMode::BestEffort)
    }
    fn new(mode: StallJobMode) -> std::io::Result<Self> {
        Ok(Self {
            handle: handle(unsafe { CreateJobObjectW(0, 0) })?,
            mode,
            roots: Default::default(),
            incomplete: AtomicBool::new(false),
            sealed: AtomicBool::new(false),
            launching: Default::default(),
        })
    }
    pub(crate) fn roots(&self) -> Vec<u32> {
        self.roots.lock().unwrap().keys().copied().collect()
    }
    pub(crate) fn invalidate(&self) {
        self.incomplete.store(true, Ordering::SeqCst);
    }
    pub(crate) fn complete(&self) -> bool {
        !self.incomplete.load(Ordering::SeqCst)
    }
    pub(crate) fn prepare_broker(&self) -> bool {
        let _launch = self.launching.lock().unwrap();
        if self.sealed.load(Ordering::SeqCst) {
            return false;
        }
        self.invalidate();
        true
    }
    pub(crate) fn seal(&self) {
        self.sealed.store(true, Ordering::SeqCst);
    }
    fn assignment_failed(&self, error: std::io::Error) -> std::io::Result<()> {
        match self.mode {
            StallJobMode::Strict => Err(error),
            StallJobMode::BestEffort => {
                self.invalidate();
                Ok(())
            }
        }
    }
    pub(crate) fn spawn(&self, cmd: &mut Command, flags: u32) -> std::io::Result<Child> {
        let _launch = self.launching.lock().unwrap();
        if self.sealed.load(Ordering::SeqCst) {
            return Err(std::io::Error::other("本项不再接受子任务"));
        }
        // The child has never run: there is no interval in which a short-lived launcher can lose an orphan.
        let mut child = cmd.creation_flags(flags | 4).spawn()?;
        let assign = (|| -> std::io::Result<()> {
            let thread = primary_thread(child.id())?;
            if unsafe {
                AssignProcessToJobObject(raw(&self.handle), child.as_raw_handle() as isize)
            } == 0
            {
                self.assignment_failed(std::io::Error::last_os_error())?;
            }
            let pin = std::os::windows::io::AsHandle::as_handle(&child).try_clone_to_owned()?;
            self.roots.lock().unwrap().insert(child.id(), pin);
            if self.sealed.load(Ordering::SeqCst) {
                return Err(std::io::Error::other("本项已停止"));
            }
            if unsafe { ResumeThread(raw(&thread)) } == u32::MAX {
                return Err(std::io::Error::last_os_error());
            }
            Ok(())
        })();
        if let Err(e) = assign {
            // Only the new, still-suspended Child returned by spawn is touched.
            return Err(match child.kill().and_then(|_| child.wait().map(|_| ())) {
                Ok(()) => e,
                Err(stop) => std::io::Error::new(
                    e.kind(),
                    format!("{e}；终止尚未执行的根进程失败：{stop}"),
                ),
            });
        }
        Ok(child)
    }
    fn list(&self) -> std::io::Result<Vec<u32>> {
        let mut buf = vec![0usize; 1026];
        let mut len = 0;
        if unsafe {
            QueryInformationJobObject(
                raw(&self.handle),
                3,
                buf.as_mut_ptr(),
                (buf.len() * std::mem::size_of::<usize>()) as u32,
                &mut len,
            )
        } == 0
        {
            return Err(std::io::Error::last_os_error());
        }
        let header = buf.as_ptr().cast::<u32>();
        let (count, actual) = unsafe { (*header, *header.add(1)) };
        if count != actual || count > 1024 {
            return Err(std::io::Error::other("incomplete job membership"));
        }
        let ids =
            unsafe { std::slice::from_raw_parts(header.add(2).cast::<usize>(), actual as usize) };
        Ok(ids.iter().map(|i| *i as u32).collect())
    }
    pub(crate) fn empty(&self) -> bool {
        self.complete() && self.list().is_ok_and(|v| v.is_empty())
    }
    pub(crate) fn contains(&self, pid: u32) -> bool {
        self.complete() && self.list().is_ok_and(|ids| ids.contains(&pid))
    }
    pub(crate) fn cleanup(&self) -> Result<(), String> {
        self.seal();
        let _launch = self.launching.lock().unwrap();
        let complete = self.complete();
        // Every process in this job was launched during this task attempt.
        // Terminate the whole job instead of classifying children by name or role.
        if unsafe { TerminateJobObject(raw(&self.handle), 1) } == 0 {
            return Err(format!(
                "终止本次任务进程失败：{}",
                std::io::Error::last_os_error()
            ));
        }
        // A failed assignment leaves its root outside the job. It is still a process
        // launched by this attempt, so terminate it through the owned handle as well.
        for root in self.roots.lock().unwrap().values() {
            unsafe { TerminateProcess(raw(root), 1) };
        }
        let deadline = Instant::now() + Duration::from_secs(10);
        loop {
            let remaining = self.list().map_err(|e| format!("枚举本次任务失败：{e}"))?;
            let roots_live = self
                .roots
                .lock()
                .unwrap()
                .values()
                .any(|root| unsafe { WaitForSingleObject(raw(root), 0) } != WAIT_OBJECT_0);
            if remaining.is_empty() && !roots_live {
                return if complete {
                    Ok(())
                } else {
                    Err("本次任务存在无法确认归属的启动，已终止记录中可确认的进程".into())
                };
            }
            if Instant::now() >= deadline {
                return Err(format!(
                    "退出核验超时：Job 剩余 {remaining:?}，根进程{}退出",
                    if roots_live { "未" } else { "已" }
                ));
            }
            std::thread::sleep(Duration::from_millis(25));
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn job_cleanup_only_stops_its_own_child() {
        use crate::stall::{Attempt, Request};
        let run_short = || {
            Command::new("cmd.exe")
                .raw_arg("/d /c exit 0")
                .creation_flags(CREATE_NO_WINDOW)
                .status()
                .unwrap()
                .success()
        };
        assert!(run_short(), "first queue entry");
        let job = StallJob::strict().unwrap();
        let mut cmd = Command::new("cmd.exe");
        cmd.raw_arg("/d /c pause").stdin(Stdio::piped());
        let mut script = job.spawn(&mut cmd, CREATE_NO_WINDOW).unwrap();
        let mut subtask = job.spawn(&mut cmd, CREATE_NO_WINDOW).unwrap();
        let mut control = Command::new("cmd.exe")
            .raw_arg("/d /c pause")
            .stdin(Stdio::piped())
            .creation_flags(CREATE_NO_WINDOW)
            .spawn()
            .unwrap();
        let mut a = Attempt::begin(2, 3, 60);
        a.ready = true;
        a.eligible = true;
        let id = a.id.clone();
        let data = a.query("three", 2, Some(&id), true).unwrap();
        let ticket: serde_json::Value = serde_json::from_str(&data).unwrap();
        let request = Request {
            id: "1".repeat(32),
            attempt: id,
            ticket: ticket["ticket"].as_str().unwrap().into(),
            index: 2,
            observed: 60000,
            stable: 12,
        };
        assert_eq!(a.enqueue(request.clone(), Instant::now()), "pending");
        assert!(a.claim(Duration::from_secs(60)));
        let cleanup = job.cleanup();
        let stopped = script.try_wait().unwrap().is_some() && subtask.try_wait().unwrap().is_some();
        let untouched = control.try_wait().unwrap().is_none();
        // Only this test's own children may be touched when cleaning up a failed assertion.
        for c in [&mut script, &mut subtask, &mut control] {
            let _ = c.kill();
            let _ = c.wait();
        }
        assert!(cleanup.is_ok(), "{cleanup:?}");
        assert!(stopped && untouched);
        assert_eq!(a.enqueue(request, Instant::now()), "accepted");
        assert!(!a.claim(Duration::from_secs(120)));
        assert!(run_short(), "third entry may start after verification");
    }
    #[test]
    fn cleanup_terminates_descendants_started_during_the_attempt() {
        let job = StallJob::strict().unwrap();
        let mut cmd = Command::new("cmd.exe");
        cmd.raw_arg("/d /c ping.exe -n 30 127.0.0.1 >nul");
        let mut root = job.spawn(&mut cmd, CREATE_NO_WINDOW).unwrap();
        let root_pid = root.id();
        let deadline = Instant::now() + Duration::from_secs(5);
        let child_pid = loop {
            let ids = job.list().unwrap();
            let (snapshot, complete) = snapshot_processes_with(0, &mut |_| {});
            let found = complete
                .then(|| {
                    snapshot
                        .iter()
                        .find(|p| {
                            p.pid != root_pid
                                && ids.contains(&p.pid)
                                && p.name.to_ascii_lowercase().contains("ping")
                        })
                        .map(|p| p.pid)
                })
                .flatten();
            if let Some(pid) = found {
                break pid;
            }
            if Instant::now() >= deadline {
                unsafe { TerminateJobObject(raw(&job.handle), 1) };
                let _ = root.kill();
                let _ = root.wait();
                panic!("the test child did not join the attempt job");
            }
            std::thread::sleep(Duration::from_millis(25));
        };
        let child = handle(unsafe {
            OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, 0, child_pid)
        })
        .unwrap();
        let result = job.cleanup();
        if result.is_err() {
            unsafe { TerminateJobObject(raw(&job.handle), 1) };
            let _ = root.kill();
            let _ = root.wait();
        }
        assert!(result.is_ok(), "{result:?}");
        assert!(root.try_wait().unwrap().is_some());
        assert_eq!(unsafe { WaitForSingleObject(raw(&child), 0) }, WAIT_OBJECT_0);
        assert!(job.empty());
    }
    #[test]
    fn strict_and_best_effort_jobs_have_distinct_assignment_failure_behavior() {
        let strict = StallJob::strict().unwrap();
        assert_eq!(strict.mode, StallJobMode::Strict);
        let error = strict
            .assignment_failed(std::io::Error::from_raw_os_error(5))
            .unwrap_err();
        assert_eq!(error.raw_os_error(), Some(5));
        assert!(strict.complete());

        let best_effort = StallJob::best_effort().unwrap();
        assert_eq!(best_effort.mode, StallJobMode::BestEffort);
        assert!(best_effort.complete());
        best_effort
            .assignment_failed(std::io::Error::from_raw_os_error(5))
            .unwrap();
        assert!(!best_effort.complete());
    }
}
