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
    fn IsProcessInJob(process: isize, job: isize, result: *mut i32) -> i32;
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
// The job membership query is bounded to 1024. Keep at most that many observed
// non-root process objects for this attempt, never recycle a pin before retirement.
const MAX_MEMBER_PINS: usize = 1024;

fn exit_signals_ready(remaining_empty: bool, roots_exited: bool, members_exited: bool) -> bool {
    remaining_empty && roots_exited && members_exited
}

// Every zero-wait result must be consumed; an unknown handle status is not an exit.
fn summarize_pin_waits(waits: impl IntoIterator<Item = u32>) -> (bool, bool) {
    let mut all_exited = true;
    let mut known = true;
    for wait in waits {
        match wait {
            WAIT_OBJECT_0 => {},
            WAIT_TIMEOUT => { all_exited = false; }
            _ => { all_exited = false; known = false; }
        }
    }
    (all_exited, known)
}

pub(crate) struct StallJob {
    handle: OwnedHandle,
    mode: StallJobMode,
    roots: Mutex<HashMap<u32, OwnedHandle>>,
    member_pins: Mutex<HashMap<u32, OwnedHandle>>,
    incomplete: AtomicBool,
    sealed: AtomicBool,
    launching: Mutex<()>,
}
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum StallJobMode {
    Workspace,
    Strict,
    BestEffort,
}
impl StallJob {
    pub(crate) fn workspace() -> std::io::Result<Self> {
        Self::new(StallJobMode::Workspace)
    }

    // Use one handle for both identity checks and exit confirmation. Other job members
    // and unrelated processes, including those using the same image, are never targets.
    pub(crate) fn close_workspace_target(&self, expected: &str, stopped: impl Fn() -> bool) -> bool {
        if self.mode != StallJobMode::Workspace || !self.complete() { return false; }
        self.seal();
        let _launch = self.launching.lock().unwrap();
        let deadline = Instant::now() + Duration::from_secs(5);
        for _ in 0..4 {
            let Ok(ids) = self.list() else { return false; };
            let mut changed = false;
            for pid in ids {
                if stopped() || Instant::now() >= deadline { return false; }
                let process = match handle(unsafe {
                    OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE | PROCESS_TERMINATE, 0, pid)
                }) {
                    Ok(value) => value,
                    Err(error) if error.raw_os_error() == Some(87) => continue,
                    Err(_) => return false,
                };
                let h = raw(&process);
                let mut member = 0;
                if unsafe { IsProcessInJob(h, raw(&self.handle), &mut member) } == 0 { return false; }
                if member == 0 { continue; }
                match unsafe { WaitForSingleObject(h, 0) } {
                    WAIT_OBJECT_0 => continue,
                    WAIT_TIMEOUT => {},
                    _ => return false,
                }
                let exiting = || {
                    let grace = deadline.saturating_duration_since(Instant::now()).as_millis().min(250) as u32;
                    unsafe { WaitForSingleObject(h, grace) == WAIT_OBJECT_0 }
                };
                let Some(image) = process_image(h) else {
                    // Only a confirmed exit on this handle can resolve a failed lookup.
                    if exiting() { continue; }
                    return false;
                };
                if !image.eq_ignore_ascii_case(expected) { continue; }
                if stopped() || Instant::now() >= deadline { return false; }
                if unsafe { TerminateProcess(h, 1) } == 0 && !exiting() {
                    return false;
                }
                let remaining = deadline.saturating_duration_since(Instant::now()).as_millis() as u32;
                if unsafe { WaitForSingleObject(h, remaining) } != WAIT_OBJECT_0 { return false; }
                changed = true;
            }
            if !changed { return true; }
        }
        false
    }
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
            member_pins: Default::default(),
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
        if self.mode == StallJobMode::Workspace { return false; }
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
            StallJobMode::Strict | StallJobMode::Workspace => Err(error),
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
    // Pin a member only through the exact anonymous job and a query/synchronize
    // handle. The PID is an index, not a termination authority. Hold the handle
    // so a previously observed process object cannot be confused with a reused PID.
    fn pin_member(&self, pid: u32, observed_at: u64) -> std::io::Result<OwnedHandle> {
        let process = handle(unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, 0, pid) })?;
        let process_handle = raw(&process);
        if unsafe { GetProcessId(process_handle) } != pid {
            return Err(std::io::Error::other("job member process identity changed"));
        }
        let mut in_job = 0i32;
        if unsafe { IsProcessInJob(process_handle, raw(&self.handle), &mut in_job) } == 0 {
            return Err(std::io::Error::last_os_error());
        }
        if in_job == 0 {
            return Err(std::io::Error::other("observed process is not in this job"));
        }
        let (mut created, mut exited, mut kernel, mut user) = (0, 0, 0, 0);
        if unsafe { GetProcessTimes(process_handle, &mut created, &mut exited, &mut kernel, &mut user) } == 0 {
            return Err(std::io::Error::last_os_error());
        }
        if created == 0 || created > observed_at {
            return Err(std::io::Error::other("job member was created after observation"));
        }
        Ok(process)
    }

    // The caller may continue terminating the actual job after an observation
    // error. Missing evidence is sticky, never treated as a confirmed exit.
    fn capture_members(&self, deadline: Option<Instant>) -> Result<Vec<u32>, String> {
        let ids = match self.list() {
            Ok(ids) => ids,
            Err(error) => {
                // A plain read-only recheck can retry a transient enumeration
                // failure. Missing membership during termination is a proof gap.
                if deadline.is_some() { self.invalidate(); }
                return Err(format!("枚举本次任务失败：{error}"));
            }
        };
        let observed_at = file_time_now();
        let roots = self.roots.lock().unwrap();
        let mut members = self.member_pins.lock().unwrap();
        let mut first_error = None;
        for pid in ids.iter().copied() {
            // A root already has its original owned handle, which is checked independently.
            if roots.contains_key(&pid) || members.contains_key(&pid) {
                continue;
            }
            if deadline.is_some_and(|end| Instant::now() >= end) {
                first_error.get_or_insert_with(|| "任务成员身份核验超时".to_string());
                break;
            }
            if members.len() >= MAX_MEMBER_PINS {
                first_error.get_or_insert_with(|| "本次任务成员句柄达到保留上限".to_string());
                break;
            }
            match self.pin_member(pid, observed_at) {
                Ok(process) => { members.insert(pid, process); }
                Err(error) => { first_error.get_or_insert_with(|| format!("无法确认任务成员 {pid}：{error}")); }
            }
        }
        if let Some(error) = first_error {
            self.invalidate();
            Err(error)
        } else {
            Ok(ids)
        }
    }

    fn pins_signaled(&self, pins: &HashMap<u32, OwnedHandle>) -> bool {
        let (all_exited, known) = summarize_pin_waits(pins.values().map(|process| unsafe {
            WaitForSingleObject(raw(process), 0)
        }));
        if !known { self.invalidate(); }
        all_exited
    }

    // Rechecking an unresolved attempt is read-only: even if the job list is
    // already empty, every previously observed process object must be signaled.
    pub(crate) fn empty(&self) -> bool {
        if !self.complete() { return false; }
        let Ok(remaining) = self.capture_members(None) else { return false; };
        let roots_exited = self.pins_signaled(&self.roots.lock().unwrap());
        let members_exited = self.pins_signaled(&self.member_pins.lock().unwrap());
        self.complete() && exit_signals_ready(remaining.is_empty(), roots_exited, members_exited)
    }
    pub(crate) fn contains(&self, pid: u32) -> bool {
        self.complete() && self.list().is_ok_and(|ids| ids.contains(&pid))
    }
    pub(crate) fn cleanup(&self) -> Result<(), String> {
        self.seal();
        let _launch = self.launching.lock().unwrap();
        let deadline = Instant::now() + Duration::from_secs(10);
        // Job PID accounting can reach zero before a terminating member's
        // process handle signals. Pin the observed members before termination,
        // and keep those same handles across a failed cleanup and later recheck.
        let mut evidence_error = self.capture_members(Some(deadline)).err();
        // Every process in this job was launched during this task attempt.
        // Terminate the whole job instead of classifying children by name or role.
        let termination_error = if unsafe { TerminateJobObject(raw(&self.handle), 1) } == 0 {
            Some(format!("终止本次任务进程失败：{}", std::io::Error::last_os_error()))
        } else {
            None
        };
        // A failed assignment leaves its root outside the job. It is still a process
        // launched by this attempt, so terminate it through the owned handle as well.
        // Never terminate through the query/synchronize-only member pins.
        for root in self.roots.lock().unwrap().values() {
            unsafe { TerminateProcess(raw(root), 1) };
        }
        if let Some(error) = termination_error { return Err(error); }
        loop {
            let remaining = match self.capture_members(Some(deadline)) {
                Ok(ids) => Some(ids),
                Err(error) => {
                    evidence_error.get_or_insert(error);
                    None
                }
            };
            let roots_exited = self.pins_signaled(&self.roots.lock().unwrap());
            let members_exited = self.pins_signaled(&self.member_pins.lock().unwrap());
            if exit_signals_ready(remaining.as_ref().is_some_and(|ids| ids.is_empty()), roots_exited, members_exited)
                && Instant::now() < deadline
            {
                return if self.complete() {
                    Ok(())
                } else {
                    Err(evidence_error.unwrap_or_else(|| "本次任务存在无法确认归属的启动或退出状态".into()))
                };
            }
            if Instant::now() >= deadline {
                return Err(format!(
                    "退出核验超时：Job 剩余 {remaining:?}，根进程{}退出，已观察成员{}退出{}",
                    if roots_exited { "已" } else { "未" },
                    if members_exited { "已" } else { "未" },
                    evidence_error.as_ref().map_or(String::new(), |error| format!("；{error}"))
                ));
            }
            std::thread::sleep(Duration::from_millis(25).min(deadline.saturating_duration_since(Instant::now())));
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
        assert!(job.member_pins.lock().unwrap().contains_key(&child_pid),
            "cleanup must retain its own proven descendant handle, independent of this fixture");
        assert_eq!(unsafe { WaitForSingleObject(raw(&child), 0) }, WAIT_OBJECT_0);
        assert!(job.empty());
    }
    #[test]
    fn empty_job_accounting_is_not_process_exit_evidence() {
        let (pending, known) = summarize_pin_waits([WAIT_OBJECT_0, WAIT_TIMEOUT]);
        assert!(!pending && known);
        assert!(!exit_signals_ready(true, true, pending), "a retained known member keeps the barrier after a timeout");
        let (later, known) = summarize_pin_waits([WAIT_OBJECT_0, WAIT_OBJECT_0]);
        assert!(later && known && exit_signals_ready(true, true, later));
        let (unknown, known) = summarize_pin_waits([WAIT_OBJECT_0, WAIT_FAILED]);
        assert!(!unknown && !known);
        assert!(!exit_signals_ready(true, false, true));
        assert!(!exit_signals_ready(false, true, true));
        let job = StallJob::strict().unwrap();
        assert!(job.empty());
        job.invalidate();
        assert!(!job.empty(), "unknown ownership must keep a later empty-job recheck blocked");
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
