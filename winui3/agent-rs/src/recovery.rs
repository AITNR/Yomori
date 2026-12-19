//! Read-only queue evidence. A PID match (including reuse) is a veto, never proof of identity.
use crate::{proc, wts};
use std::sync::Mutex;

#[derive(Default)]
struct Roots {
    command: String,
    ids: Vec<u32>,
    pins: Vec<std::os::windows::io::OwnedHandle>,
    names: Vec<String>,
}
static ROOTS: Mutex<Option<Roots>> = Mutex::new(None);

pub(crate) fn track(command: &str, pid: u32, names: &[String]) {
    if let Ok(mut state) = ROOTS.lock() {
        let roots = state.get_or_insert_with(Roots::default);
        if roots.command != command {
            *roots = Roots { command: command.into(), ..Roots::default() };
        }
        if let Some(pin) = proc::pin_recovery_root(pid) { roots.pins.push(pin); }
        roots.ids.push(pid);
        roots.names.extend_from_slice(names);
    }
}

fn related(p: &proc::SnapshotEntry, roots: &Roots) -> bool {
    roots.ids.contains(&p.pid) || roots.ids.contains(&p.parent_pid)
        || roots.names.iter().any(|n| n.eq_ignore_ascii_case(&proc::bare_image_name(&p.name)))
}

pub(crate) fn sample(command: &str, session: u32) -> Option<(bool, Vec<(u32, u32, String)>)> {
    let (snapshot, complete) = proc::snapshot_processes_with(0, &mut |_| {});
    if !complete || session == 0 { return None; }
    let state = ROOTS.lock().ok()?;
    let roots = state.as_ref().filter(|r| r.command == command);
    let mut rows = Vec::new();
    let mut active = false;
    for p in snapshot {
        if p.pid == 4 || wts::query_process_session_id(p.pid).ok()? != session { continue; }
        if p.name.is_empty() { return None; }
        active |= roots.is_some_and(|r| related(&p, r));
        rows.push((p.pid, p.parent_pid, p.name));
    }
    if !rows.iter().any(|p| p.0 == std::process::id()) { return None; }
    rows.sort_unstable();
    Some((active, rows))
}

#[test]
fn stale_pid_and_child_are_both_vetoes() {
    let roots = Roots { ids: vec![17], names: vec!["script".into()], ..Roots::default() };
    let row = |pid, parent_pid, name: &str| proc::SnapshotEntry { pid, parent_pid, name: name.into() };
    assert!(related(&row(17, 1, "other.exe"), &roots));
    assert!(related(&row(19, 17, "worker.exe"), &roots));
    assert!(related(&row(20, 1, "SCRIPT.EXE"), &roots));
    assert!(!related(&row(21, 1, "other.exe"), &roots));
}
