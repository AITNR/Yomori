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

fn spawn_pid(line: &str, command: &str) -> Option<u32> {
    let mut fields = line.split_ascii_whitespace();
    if !fields.next()?.starts_with('[') || fields.next()? != "[diag-v1]" || fields.next()? != "script_spawn"
        || fields.next()? != command { return None; }
    fields.next()?.parse::<u32>().ok()?;
    fields.next()?.parse::<u32>().ok().filter(|pid| *pid > 0)
}

// The old agent may have exited while a launcher child outlived both it and its parent.
// Historical PIDs only add vetoes. An absent line is not evidence of task completion.
fn historical_roots(path: &std::path::Path, command: &str) -> Option<Roots> {
    use std::io::{BufRead, BufReader};
    let mut roots = Roots::default();
    if command.is_empty() { return Some(roots); }
    let name = path.file_name()?.to_str()?;
    let prefix = name.get(..name.len().checked_sub("YYYY-MM-DD.log".len())?)?;
    for entry in std::fs::read_dir(path.parent()?).ok()? {
        let entry = entry.ok()?;
        let file = entry.file_name();
        let file = file.to_string_lossy();
        if file.len() != name.len() || !file.starts_with(prefix) || !file.ends_with(".log") { continue; }
        if !entry.file_type().ok()?.is_file() { return None; }
        let reader = BufReader::new(std::fs::File::open(entry.path()).ok()?);
        for line in reader.split(b'\n') {
            if let Some(pid) = spawn_pid(&String::from_utf8_lossy(&line.ok()?), command) { roots.ids.push(pid); }
        }
    }
    Some(roots)
}

pub(crate) fn sample(command: &str, session: u32, log: &std::path::Path) -> Option<(bool, Vec<(u32, u32, String)>)> {
    let historical = historical_roots(log, command)?;
    let (snapshot, complete) = proc::snapshot_processes_with(0, &mut |_| {});
    if !complete || session == 0 { return None; }
    let state = ROOTS.lock().ok()?;
    let roots = state.as_ref().filter(|r| r.command == command);
    let mut rows = Vec::new();
    let mut active = false;
    for p in snapshot {
        if p.pid == 4 || wts::query_process_session_id(p.pid).ok()? != session { continue; }
        if p.name.is_empty() { return None; }
        active |= related(&p, &historical) || roots.is_some_and(|r| related(&p, r));
        rows.push((p.pid, p.parent_pid, p.name));
    }
    if !rows.iter().any(|p| p.0 == std::process::id()) { return None; }
    rows.sort_unstable();
    Some((active, rows))
}

#[test]
fn stale_pid_and_child_are_both_vetoes() {
    let line = "[timestamp] [diag-v1] script_spawn legacy 3 39092 0 3312";
    assert_eq!(spawn_pid(line, "other"), None);
    let old = Roots { ids: vec![spawn_pid(line, "legacy").unwrap()], ..Roots::default() };
    assert!(related(&proc::SnapshotEntry { pid: 30276, parent_pid: 39092, name: "pythonw.exe".into() }, &old));
    let roots = Roots { ids: vec![17], names: vec!["script".into()], ..Roots::default() };
    let row = |pid, parent_pid, name: &str| proc::SnapshotEntry { pid, parent_pid, name: name.into() };
    assert!(related(&row(17, 1, "other.exe"), &roots));
    assert!(related(&row(19, 17, "worker.exe"), &roots));
    assert!(related(&row(20, 1, "SCRIPT.EXE"), &roots));
    assert!(!related(&row(21, 1, "other.exe"), &roots));
}
