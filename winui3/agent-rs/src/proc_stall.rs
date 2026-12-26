//! Anonymous, per-attempt job; no kill-on-close. Only children we launch are assigned.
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
    fn AssignProcessToJobObject(job: isize, process: isize) -> i32;
    fn IsProcessInJob(process: isize, job: isize, yes: *mut i32) -> i32;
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
    fn GetCurrentProcess() -> isize;
}
#[link(name = "advapi32")]
extern "system" {
    fn OpenProcessToken(process: isize, access: u32, token: *mut isize) -> i32;
    fn GetTokenInformation(
        token: isize,
        class: u32,
        info: *mut usize,
        len: u32,
        used: *mut u32,
    ) -> i32;
    fn EqualSid(a: usize, b: usize) -> i32;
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
fn same_user(process: isize) -> bool {
    fn sid(p: isize) -> Option<Vec<usize>> {
        unsafe {
            let mut t = 0;
            if OpenProcessToken(p, 8, &mut t) == 0 {
                return None;
            }
            let token = handle(t).ok()?;
            let mut needed = 0;
            GetTokenInformation(raw(&token), 1, std::ptr::null_mut(), 0, &mut needed);
            if needed == 0 || needed > 65536 {
                return None;
            }
            let mut data = vec![0usize; (needed as usize).div_ceil(std::mem::size_of::<usize>())];
            (GetTokenInformation(raw(&token), 1, data.as_mut_ptr(), needed, &mut needed) != 0)
                .then_some(data)
        }
    }
    let (Some(a), Some(b)) = (sid(unsafe { GetCurrentProcess() }), sid(process)) else {
        return false;
    };
    unsafe { EqualSid(a[0], b[0]) != 0 }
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
    roots: Mutex<HashMap<u32, OwnedHandle>>,
    incomplete: AtomicBool,
    sealed: AtomicBool,
    launching: Mutex<()>,
}
impl StallJob {
    pub(crate) fn new() -> std::io::Result<Self> {
        Ok(Self {
            handle: handle(unsafe { CreateJobObjectW(0, 0) })?,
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
                // Preserve original script launch on job nesting restrictions, but do not advertise safe cleanup.
                self.invalidate();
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
            child.kill()?;
            child.wait()?;
            return Err(e);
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
    pub(crate) fn cleanup(
        &self,
        protected: &HashSet<String>,
        windows: &HashSet<u32>,
        script_dir: &Path,
        shared: impl Fn(&str) -> bool,
    ) -> Result<(), String> {
        self.seal();
        let _launch = self
            .launching
            .try_lock()
            .map_err(|_| "仍有启动操作，未确认归属".to_string())?;
        if !self.complete() {
            return Err("未能确认整个启动过程的归属".into());
        }
        let session = crate::wts::query_process_session_id(std::process::id())
            .map_err(|e| format!("session: {e}"))?;
        let mut tries: HashMap<u32, (OwnedHandle, u8)> = HashMap::new();
        let deadline = Instant::now() + Duration::from_secs(10);
        loop {
            // Never terminate a whole job: the script may have launched a game.
            let ids = self.list().map_err(|e| format!("枚举本次任务失败：{e}"))?;
            let (snapshot, complete) = snapshot_processes_with(0, &mut |_| {});
            if !complete {
                return Err("进程关系快照不完整".into());
            }
            let mut protected_ids = windows.clone();
            // A system task host can be an ancestor of the *agent* itself. Only
            // descendants rooted inside this item inherit its exclusion, never
            // classify a full logon session from a global shared-host ancestor.
            let item_members: HashSet<u32> = ids.iter().copied().collect();
            for entry in snapshot.iter().filter(|p| item_members.contains(&p.pid)) {
                if protected.contains(&bare_image_name(&entry.name).to_lowercase())
                    || shared(&entry.name)
                    || windows.contains(&entry.pid)
                {
                    protected_ids.insert(entry.pid);
                    for child in descendants_of(entry.pid, &snapshot) {
                        protected_ids.insert(child.pid);
                    }
                }
            }
            let mut live = false;
            for pid in ids {
                let h = handle(unsafe {
                    OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, 0, pid)
                })
                .map_err(|e| format!("PID {pid} 打开失败：{e}"))?;
                let member = |h: isize| {
                    let mut yes = 0;
                    unsafe { IsProcessInJob(h, raw(&self.handle), &mut yes) != 0 && yes != 0 }
                };
                if !member(raw(&h)) {
                    return Err(format!("PID {pid} 成员身份已变化"));
                }
                let path =
                    process_image(raw(&h)).ok_or_else(|| format!("PID {pid} 无可验证镜像"))?;
                let name = Path::new(&path)
                    .file_stem()
                    .and_then(OsStr::to_str)
                    .unwrap_or("")
                    .to_lowercase();
                let root = self.roots.lock().unwrap().contains_key(&pid);
                if protected.contains(&name) || protected_ids.contains(&pid) || shared(&name) {
                    if root {
                        return Err(format!("PID {pid} 是受保护的根进程，未终止"));
                    }
                    continue;
                }
                // Unknown child executables may be games. Membership alone is not permission to kill them.
                let known_engine = matches!(
                    name.as_str(),
                    "python"
                        | "pythonw"
                        | "node"
                        | "cmd"
                        | "powershell"
                        | "pwsh"
                        | "py"
                        | "dotnet"
                        | "wscript"
                        | "cscript"
                );
                let related =
                    script_dir != Path::new("") && Path::new(&path).starts_with(script_dir);
                let direct = snapshot
                    .iter()
                    .find(|p| p.pid == pid)
                    .is_some_and(|p| self.roots.lock().unwrap().contains_key(&p.parent_pid));
                if !(root || known_engine && direct && related) {
                    return Err(format!("PID {pid} ({name}) 角色不明确，保留进程"));
                }
                if !same_user(raw(&h))
                    || crate::wts::query_process_session_id(pid).ok() != Some(session)
                {
                    return Err(format!("PID {pid} 账户或会话不能确认"));
                }
                if unsafe { WaitForSingleObject(raw(&h), 0) } == WAIT_OBJECT_0 {
                    continue;
                }
                live = true;
                if !tries.contains_key(&pid) {
                    let stop = handle(unsafe {
                        OpenProcess(
                            PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE,
                            0,
                            pid,
                        )
                    })
                    .map_err(|e| format!("PID {pid}：{e}"))?;
                    if !member(raw(&stop)) {
                        return Err(format!("PID {pid} 不再属于本项"));
                    }
                    tries.insert(pid, (stop, 0));
                }
                let (stop, n) = tries.get_mut(&pid).unwrap();
                if *n < 3 {
                    *n += 1;
                    if unsafe { TerminateProcess(raw(stop), 1) } == 0
                        && unsafe { WaitForSingleObject(raw(stop), 0) } != WAIT_OBJECT_0
                    {
                        return Err(format!(
                            "PID {pid} 终止失败：{}",
                            std::io::Error::last_os_error()
                        ));
                    }
                }
            }
            if !live
                && tries
                    .values()
                    .all(|(h, _)| unsafe { WaitForSingleObject(raw(h), 0) } == WAIT_OBJECT_0)
            {
                return Ok(());
            }
            if Instant::now() >= deadline {
                return Err(format!(
                    "退出核验超时：{:?}",
                    tries.keys().collect::<Vec<_>>()
                ));
            }
            std::thread::sleep(Duration::from_millis(250));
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
        let job = StallJob::new().unwrap();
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
        let cleanup = job.cleanup(
            &HashSet::new(),
            &HashSet::new(),
            Path::new(""),
            crate::runner::is_shared_host,
        );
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
    fn protected_root_is_preserved_and_no_new_work_starts() {
        let job = StallJob::new().unwrap();
        let mut cmd = Command::new("cmd.exe");
        cmd.raw_arg("/d /c pause").stdin(Stdio::piped());
        let mut child = job.spawn(&mut cmd, CREATE_NO_WINDOW).unwrap();
        let protected = HashSet::from(["cmd".to_string()]);
        let result = job.cleanup(
            &protected,
            &HashSet::new(),
            Path::new(""),
            crate::runner::is_shared_host,
        );
        let alive = child.try_wait().unwrap().is_none();
        let _ = child.kill();
        let _ = child.wait();
        assert!(result.is_err() && alive);
        assert!(job.spawn(&mut cmd, CREATE_NO_WINDOW).is_err());
    }
}
