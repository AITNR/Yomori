// 任务执行器：队列、超时、停止、收尾登记（对应 C# `ScriptRunner`）。
//
// 四条纪律：
//   1. 读 socket 的线程绝不参与执行 —— 本模块只被任务线程调用（计划书 4.3）；
//   2. 停止是**可取消等待**，不是 `sleep`：点停止后最坏 250ms 就该有反应；
//   3. 收尾任务只登记动作、不真执行（注销会把写盘一起带走），由调用方在队列收束后做；
//   4. 异常 ≠ 停止：停止路径不能把整轮写成"异常"。

use crate::log::AgentLog;
use crate::logtail::{EncodingMode, LogTail, TailConfig, TailFailure};
use crate::monitor::{self, MonitorSpec};
use crate::proc::{self, ProcessFailure, ProcessOwner, ProcessStatus, SnapshotEntry};
use crate::proto::{CandidateProcess, Frame, TaskEvent};
use crate::shot;
use crate::stats::StatsRecorder;
use crate::task::{self, finish_mode, timeout_action, wait_mode, TaskSpec};
use crate::text::{archive_verbose, should_archive, Level};
use crate::time;
use std::collections::{BTreeMap, HashMap, HashSet};
use std::os::windows::io::OwnedHandle;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use crate::session::SessionOutput;
use std::sync::{mpsc, Arc, Condvar, Mutex, MutexGuard, TryLockError};
use std::time::{Duration, Instant};

static LOG_ERROR_SHOT: Mutex<Option<Instant>> = Mutex::new(None);

fn pump_until_stopped(stopping: mpsc::Receiver<()>, mut poll: impl FnMut() -> bool) {
    while stopping.recv_timeout(Duration::from_millis(250)) == Err(mpsc::RecvTimeoutError::Timeout) {
        if !poll() { return; }
    }
    // 最后一批可能包含任务结束前刚落盘的日志。
    poll();
}

fn starts_error_group(previous: &mut Option<Instant>, now: Instant) -> bool {
    previous.replace(now).is_none_or(|last| now.duration_since(last) > Duration::from_secs(5))
}

#[cfg(test)]
#[test]
fn screenshot_error_group_uses_adjacent_errors() {
    let start = Instant::now();
    let mut previous = None;
    let candidates = [0, 5, 10, 16].map(|second| {
        starts_error_group(&mut previous, start + Duration::from_secs(second))
    });
    assert_eq!(candidates, [true, false, false, true]);
}

/// 任务运行期间回传脉搏事件的间隔（秒）。没有它，主控只能看到一个静止的"运行中"。
const PULSE_INTERVAL_SECONDS: i32 = 60;

/// 实时日志启动后多久还没匹配到任何文件就提示一次（见 `pump_logs`）。
/// 取 5 秒：正常的日志目录是脚本一启动就有的，5 秒还没文件八成是路径写错了。
const NO_FILE_WARN_DELAY: Duration = Duration::from_secs(5);

/// 监控目标连续消失多久算"跑完了"。给更新 / 闪退留缓冲，避免误判。
const MONITOR_ABSENT_GRACE_SECONDS: f64 = 15.0;

/// 直接进程已退出、监控目标始终没出现的最长等待（秒）。
const MONITOR_DETECT_DEADLINE_SECONDS: f64 = 180.0;

/// 启动确认窗口（秒）：进程稳定活过它才算启动成功。
const LAUNCH_CONFIRM_SECONDS: f64 = 2.0;

/// 直接进程秒退后，确认"是否被新进程接力"的最长等待（秒）。
const LAUNCH_RELAY_GRACE_SECONDS: f64 = 10.0;

/// 后代登记节拍（秒）。一次 Toolhelp32 快照 2-5ms，2 秒摊薄可忽略；
/// 而"启动器 → 游戏"这一跳的可观测窗口实测约 5 秒，够用。
const DESCENDANT_SWEEP_SECONDS: f64 = 2.0;

const POLL_MILLIS: u64 = 250;

/// `events[]` 上限（协议 5.5 #3）。超出丢最旧。
const EVENT_LIMIT: usize = 500;

/// 单个任务最多给几个候选进程。
const CANDIDATE_LIMIT: usize = 12;

/// 一条任务都不跑、只有等待任务时的进度节拍——直接复用轮询周期。

// ---------------- 停止信号 ----------------

/// 可取消的等待。`wait()` 等到超时或被停止打断，等价于 C# 的 `_stopSignal.Wait(ms)`。
pub struct StopFlag {
    state: Mutex<RunControl>,
    signal: Condvar,
    emergency: AtomicBool,
}

#[derive(Default)]
struct RunControl {
    stopped: bool,
    script_only: bool,
    paused_at: Option<Instant>,
    paused_duration: Duration,
    pause_revision: u64,
    transfer: handoff::Transfer,
}

impl StopFlag {
    pub fn new() -> Arc<Self> {
        Arc::new(Self {
            state: Mutex::new(RunControl::default()),
            signal: Condvar::new(),
            emergency: AtomicBool::new(false),
        })
    }

    pub fn request(&self, emergency: bool) {
        self.request_with(emergency, false);
    }

    pub fn request_with(&self, emergency: bool, script_only: bool) {
        if emergency {
            self.emergency.store(true, Ordering::SeqCst);
        }
        if let Ok(mut state) = self.state.lock() {
            if !state.stopped {
                state.script_only = script_only && !emergency;
            } else if !script_only || emergency {
                state.script_only = false;
            }
            state.stopped = true;
        }
        self.signal.notify_all();
    }

    pub fn is_script_only(&self) -> bool {
        self.state.lock().map(|state| state.stopped && state.script_only).unwrap_or(false)
    }

    pub fn is_stopped(&self) -> bool {
        self.state.lock().map(|state| state.stopped).unwrap_or(true)
    }

    fn pause_status(&self) -> Option<(bool, u64)> {
        let state = self.state.lock().ok()?;
        (!state.stopped).then_some((state.paused_at.is_some(), state.pause_revision))
    }

    pub fn set_paused(&self, paused: bool, revision: Option<u64>) -> bool {
        let Ok(mut state) = self.state.lock() else { return false };
        let Some(next) = state.pause_revision.checked_add(1) else { return false };
        if state.stopped || revision.is_some_and(|n| n != next) { return false; }
        match (paused, state.paused_at) {
            (true, None) => state.paused_at = Some(Instant::now()),
            (false, Some(start)) => {
                state.paused_duration += start.elapsed();
                state.paused_at = None;
                self.signal.notify_all();
            }
            _ => return false,
        }
        state.pause_revision = next;
        true
    }

    fn active_time(&self) -> Instant {
        self.state.lock().map(|state| {
            state.paused_at.unwrap_or_else(Instant::now) - state.paused_duration
        }).unwrap_or_else(|_| Instant::now())
    }

    fn elapsed(&self, start: Instant) -> Duration {
        self.active_time().saturating_duration_since(start)
    }

    // Returns true when stopped, including a stop that interrupts a pause.
    fn wait_while_paused(&self) -> bool {
        let Ok(state) = self.state.lock() else { return true };
        self.signal.wait_while(state, |state| state.paused_at.is_some() && !state.stopped)
            .map(|state| state.stopped).unwrap_or(true)
    }

    fn wait_for_subtask(&self,cancel:&AtomicBool)->bool{
        let Ok(mut s)=self.state.lock() else{return true};
        while s.paused_at.is_some() && !s.stopped && !cancel.load(Ordering::Acquire){
            let Ok((next,_))=self.signal.wait_timeout(s,Duration::from_millis(100)) else{return true};s=next;
        }
        s.stopped||cancel.load(Ordering::Acquire)
    }
    pub fn is_emergency(&self) -> bool { self.emergency.load(Ordering::SeqCst) }

    /// 等 `timeout` 或停止请求。返回 true = 已停止。
    pub fn wait(&self, timeout: Duration) -> bool {
        let Ok(state) = self.state.lock() else { return true };
        self.signal.wait_timeout_while(state, timeout, |state| !state.stopped)
            .map(|(state, _)| state.stopped).unwrap_or(true)
    }
}

// ---------------- 配置与结果 ----------------

pub struct RunnerConfig {
    pub command_id: String,
    pub agent_user: String,
    pub agent_version: String,
    pub shutdown_after_done: bool,
    pub shutdown_delay_seconds: i32,
    pub enable_timeout_screenshot: bool,
    pub enable_log_error_screenshot: bool,
    pub enable_model_log_error_screenshot: bool,
    pub pre_wait_done_for_order: i32,
    pub include_stats_runs: bool,
    pub stall_guards:Vec<crate::stall::Guard>,
    pub stall_generation:String,
    pub raw_log_epoch: Option<u64>,
}

impl RunnerConfig {
    fn log_error_screenshot_enabled(&self) -> bool {
        // enable_model_log_error_screenshot 仅保留协议兼容；它不再启用模型截图，
        // 两种旧开关都只授权原始规则错误截图。
        self.enable_log_error_screenshot || self.enable_model_log_error_screenshot
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RunOutcome {
    Continue,
    StopRequested,
    StopAll,
    StallClaimed,
    CleanupUnconfirmed,
    ReplayFailed,
    WorkspaceCleanupFailed,
    Handoff,
}

pub struct RunSummary {
    pub stopped: bool,
    pub had_error: bool,
    pub summary: String,
    /// 收尾任务登记的动作（`keep` / `disconnect` / `logoff`），由调用方在队列收束后执行。
    pub session_finish: &'static str,
}

// ---------------- 执行状态 ----------------

#[derive(Default)]
struct StatusState {
    terminal_outcome: String,
    phase: String,
    status_text: String,
    current_task: String,
    progress: i32,
    total: i32,
    elapsed_seconds: i32,
    events: Vec<TaskEvent>,
}

struct TrackedProcess {
    owner: ProcessOwner,
    pid: u32,
    names: Vec<String>,
    poll_error: Option<(ProcessFailure, u32)>,
    /// 归属任务名。P5 的统计与清理报告要按任务归组，这里先登记着。
    #[allow(dead_code)]
    task: String,
}

fn update_poll_failure(current: &mut Option<(ProcessFailure, u32)>, failure: Option<ProcessFailure>)
    -> (Option<ProcessFailure>, Option<u32>) {
    if let Some((previous, count)) = current {
        if Some(*previous) == failure {
            *count = count.saturating_add(1);
            return (None, None);
        }
    }
    let ended = current.take().map(|(_, count)| count);
    *current = failure.map(|failure| (failure, 1));
    (failure, ended)
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum LaunchConfirmation { Confirmed, Failed, Unverified }

struct ScriptGameTracker<'a> {
    runner: &'a Runner,
    before: &'a HashSet<u32>,
    baseline_complete: bool,
    evidence_incomplete: bool,
    known_names: HashSet<String>,
    launch_time: u64,
    root: Option<(u32, u32)>,
    next_scan: Instant,
    tracked: HashMap<u32, (SnapshotEntry, u8, OwnedHandle)>,
    query_failures: HashMap<u32, (proc::ProcessFailure, u32, Instant)>,
}

impl<'a> ScriptGameTracker<'a> {
    fn new(runner: &'a Runner, before: &'a HashSet<u32>, baseline_complete: bool, process_keywords: &[String]) -> Self {
        let known_names = process_keywords.iter().map(|name| proc::bare_image_name(name).to_lowercase())
            .filter(|name| !name.is_empty() && !is_blocked_candidate(name)).collect();
        Self { runner, before, baseline_complete, evidence_incomplete: false, known_names, launch_time: 0,
            root: None, next_scan: Instant::now(), tracked: HashMap::new(), query_failures: HashMap::new() }
    }

    fn mark_launch(&mut self) {
        self.launch_time = proc::file_time_now();
    }

    fn begin(&mut self, pid: u32) {
        if !self.baseline_complete || self.before.is_empty() {
            self.evidence_incomplete = true;
            self.runner.record_process_failure(proc::ProcessFailure {
                event: "agent_proc_baseline_missing", pid, code: self.before.len() as i32,
            });
            return;
        }
        match crate::wts::query_process_session_id(std::process::id()) {
            Ok(session) => self.root = Some((pid, session)),
            Err(code) => {
                self.evidence_incomplete = true;
                self.root = None;
                self.runner.record_process_failure(proc::ProcessFailure {
                    event: "agent_proc_current_session", pid: std::process::id(), code: code as i32,
                });
            }
        }
        self.observe(true);
    }

    fn observe(&mut self, force: bool) {
        let Some((root, session)) = self.root else { return; };
        let now = Instant::now();
        if !force && now < self.next_scan { return; }
        self.next_scan = now + Duration::from_millis(500);
        let observed_at = proc::file_time_now();
        let (snapshot, complete) = self.runner.observe_process_snapshot();
        self.evidence_incomplete |= !complete;
        if complete && !self.query_failures.is_empty() {
            let present: HashSet<_> = snapshot.iter().map(|item| item.pid).collect();
            self.query_failures.retain(|pid, (_, count, began)| {
                if present.contains(pid) { return true; }
                self.runner.log.trace("agent_proc_candidate_end", &self.runner.config.command_id,
                    *pid as i32, i64::from(*count), began.elapsed().as_millis() as u64);
                false
            });
        }
        for item in &snapshot {
            if item.parent_pid == root { self.track(item, session, 1, observed_at); }
        }
        for item in &snapshot {
            if item.pid != root && self.tracked.get(&item.parent_pid).is_some_and(|(_, depth, _)| *depth == 1) {
                self.track(item, session, 2, observed_at);
            }
        }
        const LAUNCH_WINDOW_FILETIME_TICKS: u64 = 30 * 10_000_000;
        if self.known_names.is_empty() || observed_at.saturating_sub(self.launch_time) > LAUNCH_WINDOW_FILETIME_TICKS {
            return;
        }
        for item in &snapshot {
            let name = proc::bare_image_name(&item.name).to_lowercase();
            // Match a configured image exactly when a short-lived launcher broke the parent chain.
            if item.pid != root && self.known_names.contains(&name) { self.track(item, session, 2, observed_at); }
        }
    }

    fn track(&mut self, item: &SnapshotEntry, session: u32, depth: u8, observed_at: u64) {
        if self.before.contains(&item.pid) || self.tracked.contains_key(&item.pid) { return; }
        let mut failure = None;
        let handle = proc::pin_process(item, session, self.launch_time, observed_at, &mut |error| failure = Some(error));
        if let Some(error) = failure {
            if let Some((prior, count, _)) = self.query_failures.get_mut(&item.pid) {
                if *prior == error {
                    *count = count.saturating_add(1);
                    return;
                }
            }
            self.end_query_failure(item.pid, false);
            self.runner.record_process_failure(error);
            self.query_failures.insert(item.pid, (error, 1, Instant::now()));
            return;
        }
        self.end_query_failure(item.pid, true);
        if let Some(handle) = handle {
            self.tracked.insert(item.pid, (item.clone(), depth, handle));
        }
    }

    fn end_query_failure(&mut self, pid: u32, recovered: bool) {
        if let Some((_, count, began)) = self.query_failures.remove(&pid) {
            let event = if recovered { "agent_proc_candidate_recover" } else { "agent_proc_candidate_end" };
            self.runner.log.trace(event, &self.runner.config.command_id, pid as i32,
                i64::from(count), began.elapsed().as_millis() as u64);
        }
    }

    fn targets(&self) -> Vec<SnapshotEntry> {
        let mut targets: Vec<_> = self.tracked.values()
            .filter(|(item, _, _)| !is_blocked_candidate(&proc::bare_image_name(&item.name).to_lowercase()))
            .collect();
        targets.sort_by_key(|(_, depth, _)| std::cmp::Reverse(*depth));
        targets.into_iter().map(|(item, _, _)| item.clone()).collect()
    }
}

impl Drop for ScriptGameTracker<'_> {
    fn drop(&mut self) {
        for (pid, (_, count, began)) in self.query_failures.drain() {
            self.runner.log.trace("agent_proc_candidate_end", &self.runner.config.command_id,
                pid as i32, i64::from(count), began.elapsed().as_millis() as u64);
        }
    }
}

struct MonitorDiagnostics<'a> {
    runner: &'a Runner,
    task_index: i32,
    active: HashMap<proc::ProcessFailure, (u32, Instant)>,
    observed: HashSet<proc::ProcessFailure>,
    commandline_failure: Option<(u32, Instant)>,
}

impl MonitorDiagnostics<'_> {
    fn report(&mut self, failure: proc::ProcessFailure) {
        self.observed.insert(failure);
        let (count, _) = self.active.entry(failure).or_insert_with(|| {
            self.runner.record_process_failure(failure);
            (0, Instant::now())
        });
        *count = count.saturating_add(1);
    }

    fn end_observation(&mut self) {
        self.active.retain(|failure, (count, began)| {
            if self.observed.contains(failure) { return true; }
            let event = if failure.pid == 0 && self.observed.is_empty() { "agent_window_recovered" }
                else { "agent_window_observation_end" };
            self.runner.log.trace(event, &self.runner.config.command_id, failure.pid as i32,
                i64::from(*count), began.elapsed().as_millis() as u64);
            false
        });
        self.observed.clear();
    }

    fn observe_commandline_result(&mut self, complete: bool) {
        if complete {
            self.finish_commandline_failure(true);
            return;
        }
        let (count, _) = self.commandline_failure.get_or_insert_with(|| {
            self.runner.log.trace("monitor_cmd_unconfirmed", &self.runner.config.command_id, self.task_index, 0, 0);
            (0, Instant::now())
        });
        *count = count.saturating_add(1);
    }

    fn finish_commandline_failure(&mut self, recovered: bool) {
        if let Some((count, began)) = self.commandline_failure.take() {
            let event = if recovered { "monitor_cmd_recovered" } else { "monitor_cmd_observation_end" };
            self.runner.log.trace(event, &self.runner.config.command_id, self.task_index, i64::from(count),
                began.elapsed().as_millis() as u64);
        }
    }
}

impl Drop for MonitorDiagnostics<'_> {
    fn drop(&mut self) {
        self.finish_commandline_failure(false);
        for (failure, (count, began)) in self.active.drain() {
            self.runner.log.trace("agent_window_observation_end", &self.runner.config.command_id, failure.pid as i32,
                i64::from(count), began.elapsed().as_millis() as u64);
        }
    }
}

#[derive(Default)]
struct ExecState {
    status: StatusState,
    tracked: Vec<TrackedProcess>,
    script_exited: Option<bool>,
    attempt_seq: i32,
    unverified_descendants: bool,
    prior_unmanaged: bool,
    game_alive: Option<bool>,
    exit_code: Option<i32>,
    subtask_unconfirmed: bool,
    transfer_cleaned: bool,
    descendants: Vec<SnapshotEntry>,
    /// 监控实际命中的真实镜像名（配置里常写中文窗口标题，按名字杀不掉）。
    learned_images: HashSet<String>,
    /// 本轮新出现的进程候选：(任务名, 进程)。
    candidates: Vec<(String, SnapshotEntry)>,
    had_error: bool,
    session_finish: &'static str,
    /// `log` 帧的自增序号。P5 接实时日志时用（外部日志抽水 → log 帧）。
    live_log_seq: i64,
    /// 上次回传脉搏时的秒数；任务切换时归零。
    pulse_second: i32,
    /// 本轮全量队列：停止时按"全部任务"清，界面上只有一个停止按钮，它必须能停干净。
    tasks: Vec<TaskSpec>,
}

// ---------------- Runner ----------------

/// 一个任务的外部日志抽水器。`token` 用来在任务结束时精确摘掉自己那一个
/// （同一批里可能同时有好几个，按任务名摘会误伤同名的另一条）。
struct TailEntry {
    token: u64,
    task: String,
    /// 任务里配的「实时日志路径」。空目录 / 路径写错时要原样报回去 ——
    /// 只说"没收到日志"，用户没法判断是路径错还是代理没干活（2026-12-01 现场）。
    root: String,
    tail: LogTail,
    /// 建这个抽水器的时刻，用来判"是不是一直没匹配到文件"。
    started: Instant,
    /// 已经提示过"没有匹配的日志文件"了吗（只提示一次，不刷屏）。
    warned: bool,
    screenshot_pid: Option<u32>,
    awaiting_process: bool,
    screenshot_worker: Option<std::thread::JoinHandle<()>>,
    last_log_error: Option<Instant>,
    read_failures: TailReadFailures,
}

#[derive(Default)]
struct TailReadFailures(BTreeMap<TailFailure, TailFailureRun>);

struct TailFailureRun {
    count: u32,
    started: Instant,
    last_report: Instant,
}

impl TailReadFailures {
    fn observe(&mut self, current: &BTreeMap<TailFailure, u32>, complete: bool, now: Instant,
        mut report: impl FnMut(&'static str, TailFailure, u32, Duration)) {
        if complete {
            self.0.retain(|failure, run| {
                if current.contains_key(failure) { return true; }
                report("cleared", *failure, run.count, now.duration_since(run.started));
                false
            });
        }
        for (&failure, &observations) in current {
            use std::collections::btree_map::Entry;
            match self.0.entry(failure) {
                Entry::Vacant(entry) => {
                    entry.insert(TailFailureRun { count: observations, started: now, last_report: now });
                    report("first", failure, observations, Duration::ZERO);
                }
                Entry::Occupied(mut entry) => {
                    let run = entry.get_mut();
                    run.count = run.count.saturating_add(observations);
                    if now.duration_since(run.last_report) >= Duration::from_secs(60) {
                        run.last_report = now;
                        report("repeated", failure, run.count, now.duration_since(run.started));
                    }
                }
            }
        }
    }

    fn finish(self, now: Instant, mut report: impl FnMut(&'static str, TailFailure, u32, Duration)) {
        for (failure, run) in self.0 {
            report("ended", failure, run.count, now.duration_since(run.started));
        }
    }
}

pub struct Runner {
    config: RunnerConfig,
    stall: Mutex<crate::stall::Attempt>,
    retained: Mutex<Vec<Option<Arc<proc::StallJob>>>>,
    blocked: Mutex<Option<(Option<Arc<proc::StallJob>>,Option<std::thread::JoinHandle<()>>)>>,
    tx: Arc<SessionOutput>,
    log: Arc<AgentLog>,
    stop: Arc<StopFlag>,
    stats: Arc<StatsRecorder>,
    /// 超时截图落盘目录（`<日志根>\screenshots`）。
    shot_dir: PathBuf,
    state: Mutex<ExecState>,
    /// 本轮正在跟的外部日志（每条带实时日志的任务一个）。
    tails: Mutex<Vec<TailEntry>>,
    /// 抽水器令牌自增源。
    tail_token: AtomicU64,
    /// 最近一帧 status 的副本，跨会话保留（挂在 `Shared` 上）。
    ///
    /// 为什么要单独存一份而不是重连时现算：Runner 是**每轮指令新建**的，
    /// 会话断开重连时它通常还活着（任务在跑），但主控重启后要补发的正是
    /// "上一轮跑到哪了" —— 这份状态必须在 Runner 之外也留得住（协议 3.12.2）。
    status_cache: Arc<Mutex<Option<Frame>>>,
    dropped_log_frames: std::sync::atomic::AtomicUsize,
    log_drop_reasons: std::sync::atomic::AtomicUsize,
    raw_worker: Option<crate::logtail::RawWorker>,
    snapshot_failures: Mutex<HashMap<proc::ProcessFailure, (u32, Instant)>>,
}

impl Runner {
    pub(crate) fn new(
        config: RunnerConfig,
        tx: Arc<SessionOutput>,
        log: Arc<AgentLog>,
        stop: Arc<StopFlag>,
        stats: Arc<StatsRecorder>,
        shot_dir: PathBuf,
        status_cache: Arc<Mutex<Option<Frame>>>,
    ) -> Arc<Self> {
        let raw_worker = config.raw_log_epoch.and_then(|epoch|
            crate::logtail::RawWorker::spawn(Arc::clone(&tx), epoch, config.command_id.clone()));
        Arc::new(Self {
            config, stall:Default::default(), retained:Default::default(),blocked:Default::default(),
            tx,
            log,
            stop,
            stats,
            shot_dir,
            state: Mutex::new(ExecState::default()),
            tails: Mutex::new(Vec::new()),
            tail_token: AtomicU64::new(0),
            status_cache,
            dropped_log_frames: std::sync::atomic::AtomicUsize::new(0),
            log_drop_reasons: std::sync::atomic::AtomicUsize::new(0),
            raw_worker,
            snapshot_failures: Mutex::new(HashMap::new()),
        })
    }

    pub(crate) fn stall_query(&self,cmd:&str,generation:&str,op:&str,text:&str)->Option<String>{
        if self.config.command_id!=cmd{return None;}
        let (index,attempt)=if op=="task_stall_confirm"{
            let v:serde_json::Value=serde_json::from_str(text).ok()?;
            (i32::try_from(v.get("index")?.as_i64()?).ok()?,Some(v.get("attemptId")?.as_str()?.to_owned()))
        }else{(text.parse().ok()?,None)};
        let control=self.stop.state.lock().ok()?;
        if control.stopped||control.paused_at.is_some(){return None;}
        if generation!=self.config.stall_generation && attempt.is_some(){return None;}
        self.stall.lock().ok()?.query(cmd,index,attempt.as_deref(),true)
    }
    // Only an unresolved item is kept between commands. This is a read-only recheck:
    // never kill anything in response to a new command.
    pub(crate) fn has_stall_barrier(&self)->bool {
        let Ok(mut blocked)=self.blocked.lock() else{return true};
        if blocked.as_ref().is_some_and(|(j,w)|j.as_ref().is_some_and(|j|j.empty()) &&
            w.as_ref().is_none_or(|w|w.is_finished())) { *blocked=None; }
        blocked.is_some()
    }
    pub(crate) fn stall_disconnect(&self,generation:&str) {
        if self.config.stall_generation==generation {self.stall_invalidate(&self.config.command_id);}
    }
    pub(crate) fn stall_invalidate(&self,cmd:&str){
        if self.config.command_id==cmd {if let Ok(mut a)=self.stall.lock(){a.invalidate();}}
    }
    pub(crate) fn stall_enqueue(&self,cmd:&str,generation:&str,r:crate::stall::Request)->&'static str{
        if self.config.command_id!=cmd||self.config.stall_generation!=generation{return "stale";}
        let Ok(ctl)=self.stop.state.lock() else{return "not_eligible"};
        if ctl.stopped{return "already_finished";} if ctl.paused_at.is_some(){return "paused";}
        let Ok(mut attempt)=self.stall.lock() else{return "not_eligible"};
        attempt.enqueue(r,Instant::now())
    }
    fn stall_claim(&self,elapsed:Duration)->bool{
        let Ok(ctl)=self.stop.state.lock() else{return false};
        !ctl.stopped && ctl.paused_at.is_none() && self.stall.lock().is_ok_and(|mut a|a.claim(elapsed))
    }
    pub fn stop_flag(&self) -> Arc<StopFlag> { Arc::clone(&self.stop) }

    // ---------------- 外部日志抽水（实时日志） ----------------

    /// 给一个启用了实时日志的任务建抽水器。返回令牌（没建就是 `None`）。
    ///
    /// 为什么不是"每轮指令一个抽水器"：每条任务的日志路径 / 通配符 / 编码都可能不同，
    /// 关键字也是任务级的（命中判定要用各自那一份）。所以一条任务一个 `LogTail`。
    fn start_log_tail(&self, task: &TaskSpec) -> Option<u64> {
        if !task.external_log_enabled {
            return None;
        }

        let root = task.external_log_path.trim();
        if root.is_empty() {
            self.log.trace("agent_tail_missing_path", &self.config.command_id, 0, 0, 0);
            self.log(&format!(
                "任务「{}」启用了实时日志，但没有配日志路径 —— 本次不采集（面板上不会出现这个任务的日志）。",
                task.display_name()));
            return None;
        }

        let config = TailConfig {
            root: root.to_string(),
            pattern: task.external_log_pattern.trim().to_string(),
            encoding: EncodingMode::parse(&task.external_log_encoding),
            follow_tail: task.external_log_follow_tail,
            recursive: task.external_log_recursive,
            keywords: task.external_log_keywords.clone(),
            track_capture_baseline: self.config.log_error_screenshot_enabled(),
            detect_raw_errors: self.config.log_error_screenshot_enabled(),
        };

        let token = self.tail_token.fetch_add(1, Ordering::Relaxed) + 1;
        let task_name = task.display_name();
        let started_message = format!("实时日志：开始跟踪 {root}（任务「{task_name}」）。");
        let started = Instant::now();
        {
            let mut tails = self.lock_tails("agent_tail_start_lock", token)?;
            let mut tail = LogTail::new(config);
            if let Some(worker) = &self.raw_worker { worker.start(token, tail.raw_source()); }
            for (failure, count) in tail.take_initial_failures() {
                self.log_tail_failure(token, "baseline", failure, count, started.elapsed());
            }
            self.log_tail_limit(token, &mut tail);
            tails.push(TailEntry {
                token,
                task: task_name,
                root: root.to_string(),
                tail,
                started,
                warned: false,
                screenshot_pid: None,
                awaiting_process: self.config.log_error_screenshot_enabled() && !task.is_wait(),
                screenshot_worker: None,
                last_log_error: None,
                read_failures: TailReadFailures::default(),
            });
        }

        self.log(&started_message);
        Some(token)
    }

    /// 摘掉某个任务的抽水器（任务结束 / 停止 / 出错都要摘，否则下一条任务
    /// 会把上一条的文件继续读下去，面板上就会出现"两个任务的日志交织"）。
    fn stop_log_tail(&self, token: Option<u64>) {
        let Some(token) = token else {
            return;
        };
        let entry = self.lock_tails("agent_tail_stop_lock", token).and_then(|mut tails| {
            let position = tails.iter().position(|entry| entry.token == token)?;
            Some(tails.remove(position))
        });
        let Some(mut entry) = entry else { return; };
        // Fence raw ownership now; the existing display drain is not a raw watermark.
        if let Some(worker) = &self.raw_worker { worker.stop(entry.token); }
        let mut unread = true;
        for _ in 0..64 {
            for line in entry.tail.drain() {
                self.send_external_log_line(&entry.task, line, String::new());
            }
            unread = entry.tail.verify_drain();
            self.trace_tail_read(&mut entry);
            if !unread { break; }
        }
        if unread {
            self.log.trace("agent_tail_drain_limit", &self.config.command_id, entry.token as i32, 64, 0);
        }
        let token = entry.token;
        entry.read_failures.finish(Instant::now(), |state, failure, count, duration| {
            self.log_tail_failure(token, state, failure, count, duration);
        });
        if let Some(worker) = entry.screenshot_worker {
            if worker.join().is_err() {
                self.log.trace("agent_shot_worker_panic", &self.config.command_id, entry.token as i32, 1, 0);
            }
        }
        self.log(&format!("实时日志：停止跟踪 {}（任务「{}」）。", entry.tail.current_file().unwrap_or("(未知文件)"), entry.task));
    }

    fn trace_tail_read(&self, entry: &mut TailEntry) {
        let token = entry.token;
        self.log_tail_limit(token, &mut entry.tail);
        let (current, complete) = entry.tail.take_read_failures();
        entry.read_failures.observe(&current, complete, Instant::now(), |state, failure, count, duration| {
            self.log_tail_failure(token, state, failure, count, duration);
        });
    }

    fn log_tail_limit(&self, token: u64, tail: &mut LogTail) {
        if let Some(limit) = tail.take_limit_notice() {
            self.log.trace("agent_tail_file_limit", &self.config.command_id, token as i32, limit as i64, 0);
        }
    }

    fn log_tail_failure(&self, token: u64, state: &str, failure: TailFailure, count: u32, duration: Duration) {
        let command = &self.config.command_id;
        if command.len() != 12 || !command.bytes().all(|byte| byte.is_ascii_hexdigit()) { return; }
        self.log.diagnostic(&format!("[tail-failure-v1] {} {command} {token} {state} {} {count} {} {}",
            failure.stage, failure.code, duration.as_millis(), std::process::id()));
    }

    /// 把本轮所有抽水器的新行转成 `log` 帧发出去。**只有这一处**能发 `log` 帧。
    fn lock_tails(&self, stage: &str, token: u64) -> Option<MutexGuard<'_, Vec<TailEntry>>> {
        match self.tails.lock() {
            Ok(tails) => Some(tails),
            Err(_) => {
                self.log.trace(stage, &self.config.command_id, token as i32, 0, 0);
                None
            }
        }
    }

    fn pump_logs(self: &Arc<Self>) -> bool {
        let mut batch: Vec<(String, crate::logtail::Line, String)> = Vec::new();
        let mut warnings: Vec<(String, String)> = Vec::new();
        let mut raw_errors = Vec::new();
        {
            let Some(mut tails) = self.lock_tails("agent_tail_pump_lock", 0) else { return false; };
            for entry in tails.iter_mut() {
                if entry.awaiting_process { continue; }
                for line in entry.tail.poll() {
                    let raw_capture_id = if line.raw_error && entry.screenshot_pid.is_some() {
                        let nanos = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH)
                            .unwrap_or_default().as_nanos();
                        let id = format!("{}_{nanos:x}", entry.token);
                        raw_errors.push((entry.token, entry.task.clone(), id.clone()));
                        id
                    } else { String::new() };
                    // 与 C# 的 ExternalLogFilter.ShouldArchive 同一条闸门：TRACE/DEBUG 默认不上屏
                    // （它们既占带宽又淹没人看的部分），排障时用 YOMORI_EXTERNAL_LOG_VERBOSE=1 打开。
                    if !should_archive(line.level, archive_verbose()) {
                        continue;
                    }
                    if line.text.is_empty() {
                        continue;
                    }
                    // 模型结果不再发送截图信号；协议里的 capture_tail 固定为 0，
                    // 原始规则错误只通过 raw_capture_id 触发截图。
                    batch.push((entry.task.clone(), line, raw_capture_id));
                }
                self.trace_tail_read(entry);

                // 一直匹配不到文件时必须说一句。否则面板只会显示"正在接收日志"，
                // 用户没法判断是「日志路径写错了」还是「代理压根没干活」——
                // 2026-12-01 现场正是前者：任务里配的是 <安装目录>\logs，
                // 而 March7th 2.7 起把日志挪到了 <安装目录>\userdata\logs。
                if !entry.warned
                    && entry.tail.current_file().is_none()
                    && entry.started.elapsed() >= NO_FILE_WARN_DELAY
                {
                    entry.warned = true;
                    warnings.push((
                        entry.task.clone(),
                        format!(
                            "实时日志：{} 下还没有匹配的日志文件（任务「{}」）。\
                             请检查任务里的「实时日志路径」与通配符；脚本稍后才建目录时会自动开始采集。",
                            entry.root, entry.task),
                    ));
                }
            }
        }

        for (token, name, capture_id) in raw_errors {
            self.queue_log_error_shot(token, name, capture_id);
        }

        if batch.is_empty() && warnings.is_empty() {
            return true;
        }

        for (task_name, message) in warnings {
            self.log(&format!("{message}（任务「{task_name}」）"));
            self.send_log_frame(&task_name, &message, "warn", false, String::new());
        }

        for (task_name, line, raw_capture_id) in batch {
            self.send_external_log_line(&task_name, line, raw_capture_id);
        }
        true
    }

    fn send_external_log_line(&self, task_name: &str, line: crate::logtail::Line, raw_capture_id: String) {
        if line.text.is_empty() || !should_archive(line.level, archive_verbose()) { return; }
        // 主控用原始行做投影，收尾与实时抽水走同一归档规则。
        self.send_log_frame(task_name, &line.text, line.level.as_str(), line.level == Level::Error, raw_capture_id);
    }

    pub fn request_log_error_shot(self: &Arc<Self>, id: &str, token: u64, name: String, capture_id: String) {
        if id != self.config.command_id || !self.config.log_error_screenshot_enabled() || self.stop.is_stopped() ||
            capture_id.len() != 12 || !capture_id.bytes().all(|byte| byte.is_ascii_hexdigit()) { return; }
        self.queue_log_error_shot(token, name, capture_id);
    }

    fn queue_log_error_shot(self: &Arc<Self>, token: u64, name: String, capture_id: String) {
        let Some(mut tails) = self.lock_tails("agent_shot_queue_tail_lock", token) else { return; };
        let Some(entry) = tails.iter_mut().find(|entry| entry.token == token && entry.task == name) else { return; };
        let Some(pid) = entry.screenshot_pid else { return; };
        let requested_at = Instant::now();
        if !starts_error_group(&mut entry.last_log_error, requested_at) ||
            entry.screenshot_worker.as_ref().is_some_and(|worker| !worker.is_finished()) {
            return;
        }
        if entry.screenshot_worker.take().is_some_and(|worker| worker.join().is_err()) {
            self.log.trace("agent_shot_worker_panic", &self.config.command_id, token as i32, 1, 0);
        }
        let runner = Arc::clone(self);
        match std::thread::Builder::new().name("log-error-shot".into()).spawn(move || {
            let mut last = match LOG_ERROR_SHOT.try_lock() {
                Ok(last) => last,
                Err(TryLockError::WouldBlock) => return,
                Err(TryLockError::Poisoned(_)) => {
                    runner.log.trace("agent_shot_rate_lock", &runner.config.command_id, token as i32, 0, 0);
                    return;
                }
            };
            let now = Instant::now();
            if now.duration_since(requested_at) >= Duration::from_secs(2) ||
                last.is_some_and(|previous| now.duration_since(previous) < Duration::from_secs(2)) ||
                runner.stop.is_stopped() || !runner.is_log_shot_process_alive(pid) {
                return;
            }
            let tail_is_current = runner.lock_tails("agent_shot_worker_tail_lock", token).is_some_and(|tails|
                tails.iter().any(|entry| entry.token == token && entry.screenshot_pid == Some(pid)));
            if !tail_is_current {
                return;
            }
            *last = Some(Instant::now());
            runner.capture_task_shot(&name, "log_error", &capture_id);
        }) {
            Ok(worker) => entry.screenshot_worker = Some(worker),
            Err(error) => {
                self.log.trace("agent_shot_worker_start", &self.config.command_id, token as i32,
                    error.raw_os_error().map_or(-1, i64::from), 0);
                self.log(&format!("日志报错截图工作器启动失败：{error}"));
            }
        }
    }

    fn set_log_shot_process(&self, token: Option<u64>, pid: Option<u32>) {
        let Some(token) = token else { return; };
        if let Some(mut tails) = self.lock_tails("agent_tail_set_process_lock", token) {
            if let Some(entry) = tails.iter_mut().find(|entry| entry.token == token) {
                entry.screenshot_pid = pid;
                entry.awaiting_process = false;
            }
        }
    }

    fn is_log_shot_process_alive(&self, pid: u32) -> bool {
        let observed = match self.state.lock() {
            Ok(mut state) => state.tracked.iter_mut().find(|item| item.pid == pid)
                .map(|item| item.owner.observe()),
            Err(_) => {
                self.log.trace("agent_shot_process_lock", &self.config.command_id, pid as i32, 0, 0);
                return false;
            }
        };
        match observed {
            Some((ProcessStatus::Running, None)) => true,
            Some((_, Some(failure))) => {
                self.log.trace("agent_shot_process_poll", &self.config.command_id, pid as i32, i64::from(failure.code), 0);
                self.record_process_failure(failure);
                false
            }
            _ => false,
        }
    }

    /// 发一帧 `log`。序号在 `state` 上递增，跨轮不清（主控按 seq 去重 / 排序）。
    fn send_log_frame(&self, task_name: &str, message: &str, level: &str, abnormal: bool, raw_capture_id: String) {
        let seq = {
            let mut state = match self.state.lock() {
                Ok(guard) => guard,
                Err(_) => {
                    self.record_dropped_log(4);
                    return;
                }
            };
            state.live_log_seq += 1;
            state.live_log_seq
        };

        if let Err(error) = self.tx.send(Frame::Log {
            id: self.config.command_id.clone(),
            seq,
            time: time::now_hhmmss(),
            task_name: task_name.to_string(),
            message: message.to_string(),
            level: level.to_string(),
            is_abnormal: abnormal,
            compact: false,
            kind: String::new(),
            capture_tail: 0,
            raw_capture_id,
        }) {
            self.record_dropped_log(error.code());
        }
    }

    fn record_dropped_log(&self, code: i64) {
        let reason = 1 << (code - 1);
        if self.log_drop_reasons.fetch_or(reason, Ordering::Relaxed) & reason == 0 {
            self.log.trace("agent_log_delivery_failed", &self.config.command_id, 0, code, 0);
        }
        self.dropped_log_frames.fetch_add(1, Ordering::Relaxed);
    }

    /// 起一条抽水线程，跑到本轮结束为止。
    ///
    /// 节拍 250 ms 与 C# 代理的 `_liveLogTimer` 一致：更慢会让人以为"日志不动了"，
    /// 更快只是空转（脚本写盘的突发间隔通常就是几百毫秒）。
    fn spawn_log_pump(self: &Arc<Self>) -> std::io::Result<(mpsc::Sender<()>, std::thread::JoinHandle<()>)> {
        let (stop, stopping) = mpsc::channel();
        let runner = Arc::clone(self);
        let handle = std::thread::Builder::new().name("task-log-pump".into())
            .spawn(move || pump_until_stopped(stopping, || runner.pump_logs()))?;

        Ok((stop, handle))
    }

    // ---------------- 状态与日志 ----------------

    fn build_status(&self, state: &ExecState) -> Frame {
        let mut events = state.status.events.clone();
        if events.len() > EVENT_LIMIT {
            events.drain(0..events.len() - EVENT_LIMIT);
        }

        let pause = if state.status.phase == "running" && state.status.terminal_outcome.is_empty() {
            self.stop.pause_status()
        } else { None };
        Frame::Status {
            id: self.config.command_id.clone(),
            agent_user: self.config.agent_user.clone(),
            agent_version: self.config.agent_version.clone(),
            phase: state.status.phase.clone(),
            terminal_outcome: state.status.terminal_outcome.clone(),
            paused: pause.map(|p| p.0),
            pause_revision: pause.map(|p| p.1),
            status_text: state.status.status_text.clone(),
            current_task: state.status.current_task.clone(),
            progress: state.status.progress,
            total: state.status.total,
            elapsed_seconds: state.status.elapsed_seconds,
            updated_at: time::now_iso8601(),
            machine: machine_name(),
            events,
            live_log_protocol: 1,
            live_log_error: String::new(),
            candidate_processes: state
                .candidates
                .iter()
                .map(|(task_name, entry)| CandidateProcess {
                    task: task_name.clone(),
                    name: entry.name.clone(),
                    pid: entry.pid as i32,
                })
                .collect(),
        }
    }

    fn update(&self, apply: impl FnOnce(&mut ExecState)) -> Frame {
        let mut state = self.state.lock().unwrap();
        apply(&mut state);
        self.build_status(&state)
    }

    /// 改状态并把整条 status 推给主控。
    ///
    /// 每次都推整条（不节流）：C# 那边也是每处 `Update` 就重写整个 `status.json`，
    /// 主控读到的语义完全一致。真正高频的是 `log`，它走独立通道。
    fn push_status(&self, apply: impl FnOnce(&mut ExecState)) {
        let frame = self.update(apply);
        // 先落缓存再发：主控恰好此刻重启时，重连后才拿得到"最后一帧"。
        match self.status_cache.lock() {
            Ok(mut slot) => *slot = Some(frame.clone()),
            Err(_) => self.log.trace("agent_cache_failed", &self.config.command_id, 0, 1, 0),
        }
        if let Err(error) = self.tx.send(frame) {
            self.log.trace("agent_status_delivery_failed", &self.config.command_id, 0, error.code(), 0);
        }
    }

    // A paused worker may be asleep indefinitely. Publish the actual flag immediately.
    pub(crate) fn publish_pause(&self, id: &str) {
        if id == self.config.command_id { self.push_status(|_| {}); }
    }

    fn raise_status(&self, text: &str) {
        self.push_status(|state| state.status.status_text = text.to_string());
    }

    fn raise_progress(&self, current: i32, total: i32) {
        self.push_status(|state| {
            state.status.progress = current;
            state.status.total = total;
        });
    }

    fn raise_task_started(&self, name: &str, index: i32, total: i32) {
        self.push_status(|state| {
            state.status.current_task = name.to_string();
            push_event(state, "task_started", "", name, index, total, 0, false);
            state.attempt_seq = state.status.events.last().and_then(|e| i32::try_from(e.seq).ok()).unwrap_or(0);
            state.status.progress = index;
            state.status.total = total;
            state.status.elapsed_seconds = 0;
        });
    }

    fn raise_elapsed(&self, seconds: i32) {
        self.push_status(|state| {
            // 任务切换时 ScriptRunner 会把计时归零（RaiseElapsed(0)），脉搏也要跟着重置，
            // 否则新任务的脉搏要等很久才会出现。
            if seconds < state.status.elapsed_seconds {
                state.pulse_second = 0;
            }
            state.status.elapsed_seconds = seconds;

            // 【脉搏】运行期间每 60 秒回一条事件。没有它，主控在任务执行期间只能
            // 看到一个静止的"运行中"，判断不出是还在跑还是已经卡死。
            if seconds - state.pulse_second >= PULSE_INTERVAL_SECONDS {
                state.pulse_second = seconds;
                let name = if state.status.current_task.is_empty() {
                    "（未知任务）".to_string()
                } else {
                    state.status.current_task.clone()
                };
                let message = format!("仍在运行，已耗时 {}", time::format_seconds(seconds as i64));
                let index = state.status.progress;
                let total = state.status.total;
                push_event(state, "log", &message, &name, index, total, seconds, false);
            }
        });
    }

    fn raise_task_completed(
        &self,
        name: &str,
        index: i32,
        total: i32,
        elapsed: i32,
        status: &str,
        abnormal: bool,
    ) {
        self.log.trace("task_finished", &self.config.command_id, index, i64::from(abnormal), elapsed.max(0) as u64 * 1000);
        self.push_status(|state| {
            let message = format!("{status}（{}）", time::format_seconds(elapsed as i64));
            push_event(state, "task_done", &message, name, index, total, elapsed, abnormal);
            state.status.progress = index;
            state.status.total = total;
        });
    }

    /// 关键节点事件（`finished` / `log` 等）。消息为空时只改状态版本文案。
    fn append_event(&self, kind: &str, message: &str, abnormal: bool) {
        self.push_status(|state| {
            let index = state.status.progress;
            let total = state.status.total;
            let elapsed = state.status.elapsed_seconds;
            let task_name = state.status.current_task.clone();
            push_event(state, kind, message, &task_name, index, total, elapsed, abnormal);
        });
    }

    fn log(&self, text: &str) {
        self.log.line(text);

        // 只有关键节点进事件流，避免把上千行日志塞进 status。
        if text.contains("已超时") || text.contains("启动失败") || text.contains("异常") {
            self.append_event("log", text, false);
        }
    }

    fn mark_task_error(&self, message: &str) {
        self.state.lock().unwrap().had_error = true;
        self.append_event("log", message, true);
    }

    fn had_error(&self) -> bool { self.state.lock().unwrap().had_error }

    // ---------------- 主循环 ----------------

    /// 跑完一轮的对外入口：先执行队列，收束后**不论成败**都把统计发出去。
    ///
    /// 为什么统计放在最外层而不是各分支里：统计是"这轮跑了多久"的副产品，
    /// 停止、异常、一条任务都没跑，这三种情况主控同样需要看到已有数据。
    pub fn run(self: &Arc<Self>, tasks: Vec<TaskSpec>) -> RunSummary {
        // 抽水线程与本轮同生命周期：任务跑完就停，绝不把 Arc<Runner> 带进下一条指令。
        let pump = self.spawn_log_pump().inspect_err(|error| {
            self.log.trace("agent_log_pump_start_failed", &self.config.command_id, 0,
                error.raw_os_error().map_or(-1, i64::from), 0);
            self.log.diagnostic(&format!("agent-tail.start-pump: kind={:?} os={:?}", error.kind(), error.raw_os_error()));
        }).ok();
        let summary = self.run_inner(tasks);
        if let Some((stop, pump)) = pump {
            drop(stop);
            if pump.join().is_err() {
                self.log.trace("agent_log_pump_panic", &self.config.command_id, 0, 1, 0);
            }
        }
        if let Some(worker) = &self.raw_worker { worker.finish(); }
        let dropped = self.dropped_log_frames.load(Ordering::Relaxed);
        if dropped > 0 {
            self.log.trace("agent_log_loss_total", &self.config.command_id, 0, dropped as i64, 0);
        }
        self.finish_snapshot_observation(Vec::new(), false);
        self.publish_stats();
        summary
    }

    fn publish_stats(&self) {
        let (records, runs) = self.stats.publish(&self.config.command_id);
        if records.is_empty() {
            return;
        }
        // 协议 §5.2：stats 是整批而非增量，一轮只发一次。
        if let Err(error) = self.tx.send(Frame::Stats {
            id: self.config.command_id.clone(),
            records,
            runs: if self.config.include_stats_runs { runs } else { Vec::new() },
        }) {
            self.log.trace("agent_stats_delivery_failed", &self.config.command_id, 0, error.code(), 0);
        }
    }

    fn run_inner(self: &Arc<Self>, tasks: Vec<TaskSpec>) -> RunSummary {
        let queue = task::plan(tasks);
        let total = queue.len() as i32;

        // 停止时按全量队列清理（不是只清当前任务）：用户点的是整轮的停止。
        self.state.lock().unwrap().tasks = queue.clone();

        self.push_status(|state| {
            state.status.phase = "running".to_string();
            state.status.status_text = "已接管指令，准备执行".to_string();
            state.status.total = total;
            state.status.progress = 0;
        });

        if total == 0 {
            let message = "没有启用的任务，执行结束。";
            self.log(message);
            self.raise_status("已完成");
            return self.finish(false, "没有可执行的任务");
        }

        self.log(&format!("开始执行任务队列，共 {total} 个启用任务。"));
        self.raise_progress(0, total);

        let mut stopped = false;
        let mut index = 0usize;

        while index < queue.len() {
            if self.stop.wait_while_paused() {
                stopped = true;
                self.log("检测到停止请求，后续任务不再执行。");
                break;
            }

            let task = &queue[index];

            // 并发组已停用：concurrent_group / concurrent_policy 字段只为兼容旧配置保留，
            // 执行器一律顺序执行，旧配置里填了组名也不会再并行。
            self.raise_progress(index as i32 + 1, total);
            {
                let mut state = self.state.lock().unwrap();
                state.script_exited = None;
                state.game_alive = None;
                state.exit_code = None;
                state.subtask_unconfirmed = false;
                state.transfer_cleaned = false;
            }
            self.raise_task_started(&task.display_name(), index as i32 + 1, total);
            self.raise_status("运行中");
            self.raise_elapsed(0);

            let token = self.start_log_tail(task);
            let outcome = self.run_one_task(task, index as i32 + 1, total, token);
            self.stop_log_tail(token);
            if matches!(outcome, RunOutcome::CleanupUnconfirmed | RunOutcome::ReplayFailed | RunOutcome::WorkspaceCleanupFailed) {
                let message = if outcome == RunOutcome::WorkspaceCleanupFailed {
                    "工作区退出清理未确认，未启动后续任务，已保留会话。"
                } else if outcome == RunOutcome::ReplayFailed {
                    "工作区回放未完成，未启动后续任务，请核实父程序状态。"
                } else {
                    "画面卡死，未确认脚本退出；后续任务未启动，请先检查残留脚本。"
                };
                self.state.lock().unwrap().session_finish = finish_mode::KEEP;
                return self.finish(false, message);
            }
            if outcome == RunOutcome::Handoff {
                match self.freeze_item(index as i32 + 1, total) {
                    Some("restart") => continue,
                    Some("skip" | "continue") => { index += 1; continue; }
                    _ => {
                        self.log("交接中断或脚本退出未确认，未启动后续任务。");
                        stopped = true;
                        break;
                    }
                }
            }
            index += 1;

            if outcome != RunOutcome::Continue {
                stopped = true;
                break;
            }
        }

        if stopped {
            // 统一收尾必须在清空登记表之前：常规停止在「启动确认被停止打断」那条路上
            // 只放弃等待、不做清理，这里不兜就会留下"点了停止，游戏还在跑"。
            self.cleanup_for_stop();
            self.raise_status("已停止");
            self.log("任务队列已停止。");
            return self.finish(true, "已停止（本轮未跑完）");
        }

        let had_error = self.had_error();
        if had_error {
            self.raise_status("已完成（有异常）");
            self.raise_progress(total, total);
            self.log("任务队列执行结束，但存在启动失败、脚本缺失、超时强退等异常。");
        } else {
            self.raise_status("已完成");
            self.raise_progress(total, total);
            self.log("所有任务执行完成。");
        }

        if self.config.shutdown_after_done {
            let delay = if self.config.shutdown_delay_seconds == 0 {
                60
            } else {
                self.config.shutdown_delay_seconds
            };
            let delay = delay.max(1);
            self.log(&format!("正在请求 Windows 在 {delay} 秒后关机。"));
            if let Err(error) = schedule_shutdown(delay, Arc::clone(&self.log), self.config.command_id.clone()) {
                self.log.diagnostic(&format!("安排自动关机失败：kind={:?} os={:?}", error.kind(), error.raw_os_error()));
            }
        } else {
            self.log("未启用自动关机。");
        }

        // 停止不是异常：只有真异常（启动失败 / 脚本缺失 / 超时强退）才把整轮写成有异常。
        let summary = if had_error { "已完成（有异常）" } else { "全部任务已完成" };
        self.finish(false, summary)
    }

    fn finish(&self, stopped: bool, summary: &str) -> RunSummary {
        let session_finish = self.state.lock().unwrap().session_finish;
        let had_error = self.had_error();

        // 终态先发，调用方随后才做会话处置（协议 3.9：不能等原生回调）。
        self.push_status(|state| {
            let (phase, outcome) = terminal_phase(stopped, had_error);
            state.status.phase = phase.into();
            state.status.terminal_outcome = outcome.into();
            state.status.status_text = summary.to_string();
            state.status.current_task.clear();
            let index = state.status.progress;
            let total = state.status.total;
            let elapsed = state.status.elapsed_seconds;
            push_event(state, "finished", summary, "", index, total, elapsed, had_error && !stopped);
        });

        if session_finish != finish_mode::KEEP {
            self.log(&format!("[收尾] 本通道任务已结束，按收尾任务配置执行：{}。",
                finish_mode::describe(session_finish)));
        }

        RunSummary { stopped, had_error, summary: summary.to_string(), session_finish }
    }

    // ---------------- 单任务 ----------------

    fn run_one_task(self: &Arc<Self>, task: &TaskSpec, index: i32, total: i32, log_token: Option<u64>) -> RunOutcome {
        // 「本次运行新出现了哪些进程」的基准必须在起进程**之前**拍。
        let (snapshot, baseline_complete) = self.observe_process_snapshot();
        let before: HashSet<u32> = snapshot.iter().map(|item| item.pid).collect();
        let seconds=crate::stall::threshold(&self.config.stall_guards,index,task.is_script() &&
            wait_mode::normalize(&task.wait_mode)!=wait_mode::FIRE_AND_CONTINUE);
        // If a prior item may leave an input producer, keep its job as identity evidence until empty.
        let may_remain=task.is_script() && (wait_mode::normalize(&task.wait_mode)==wait_mode::FIRE_AND_CONTINUE ||
            timeout_action::normalize(&task.timeout_action)==timeout_action::SKIP_AND_CONTINUE);
        let workspace = std::env::args_os().any(|arg| arg == "--workspace-agent");
        let replay = task.subtasks.iter().find(|s| s.enabled && (s.workspace_replay_digest.is_some() ||
            (workspace && s.kind == "gui_click")));
        let _pins = if let Some(step) = replay {
            let gui = std::env::current_exe().ok().and_then(|p| p.parent().map(|d| d.join("gui")));
            let files = gui.as_deref().filter(|_| workspace).and_then(|d| crate::gui_replay::verify_workspace(step, d));
            if !workspace || files.is_none() || !task.is_script() || step.kind != "gui_click" ||
                !matches!(step.locator.as_str(), "annotated" | "template" | "uia") || seconds.is_some() ||
                task.wait_mode != wait_mode::DIRECT_PROCESS || task.subtasks.iter().filter(|s| s.enabled).count() != 1 ||
                task.script_path.contains('%') || !std::path::Path::new(&task.script_path).is_absolute() ||
                task.workspace_monitor_keyword.is_some() || task.workspace_monitor_path.is_some() ||
                !task.script_path.to_ascii_lowercase().ends_with(".exe") || !monitor::build(task).is_direct() {
                self.mark_task_error("回放授权、组件或目标程序不匹配，未启动");
                return RunOutcome::ReplayFailed;
            }
            files
        } else { None };
        // The workspace never opts into the legacy session-wide name search.
        if workspace && task.uses_script_exit_cleanup() {
            self.mark_task_error("工作区不接受按进程名称清理");
            return RunOutcome::WorkspaceCleanupFailed;
        }
        let cleanup = task.workspace_cleanup_path.as_deref();
        let _cleanup_pin = if let Some(target) = cleanup {
            use std::os::windows::fs::OpenOptionsExt;
            let valid = |path: &str| std::path::Path::new(path).is_absolute() && !path.contains('%') &&
                path.trim() == path && path.to_ascii_lowercase().ends_with(".exe") && std::path::Path::new(path).is_file();
            let pin = (workspace && task.is_script() && seconds.is_none() && task.wait_mode == wait_mode::DIRECT_PROCESS &&
                task.workspace_monitor_keyword.is_none() && task.workspace_monitor_path.is_none() && monitor::build(task).is_direct() &&
                valid(target) && valid(&task.script_path) && !target.eq_ignore_ascii_case(&task.script_path))
                .then(|| std::fs::OpenOptions::new().read(true).share_mode(1).open(target).ok()).flatten();
            if pin.is_none() {
                self.mark_task_error("工作区清理目标或等待模式无效，未启动");
                return RunOutcome::WorkspaceCleanupFailed;
            }
            pin
        } else { None };
        let job=if cleanup.is_some() {
            let Ok(job) = proc::StallJob::workspace() else {
                self.mark_task_error("无法建立清理进程记录，未启动");
                return RunOutcome::WorkspaceCleanupFailed;
            };
            Some(Arc::new(job))
        } else if seconds.is_some() || replay.is_some() {
            proc::StallJob::strict().map(Arc::new)
                .map_err(|e|self.log(&format!("无法建立本项自动强停 Job，未启用卡死强停：{e}"))).ok()
        } else if may_remain && !self.config.stall_guards.is_empty() {
            proc::StallJob::best_effort().map(Arc::new)
                .map_err(|e|self.log(&format!("无法建立本项进程归属，仅提醒：{e}"))).ok()
        } else { None };
        *self.stall.lock().unwrap()=crate::stall::Attempt::begin(index,total,seconds.unwrap_or(0));
        if replay.is_some() && job.is_none() {
            self.mark_task_error("无法建立回放进程记录，未启动");
            return RunOutcome::ReplayFailed;
        }
        let replay_failed = Arc::new(AtomicBool::new(false));
        let cancel = Arc::new(AtomicBool::new(false));
        let mut leave_running=false;
        let close_games = task.uses_script_exit_cleanup();
        let mut game_tracker = (close_games && task.game_process.trim().is_empty())
            .then(|| ScriptGameTracker::new(self, &before, baseline_complete, &task.process_keywords));
        let mut script_exited = false;
        let enter_lock=Arc::new(Mutex::new(()));
        let mut worker=None;
        let outcome=self.run_one_task_core(task,index,total,log_token,&mut |identity| {
            if task.subtasks.iter().any(|step|step.enabled) {
                let start=self.stop.active_time();
                // Separately scheduled script steps are not descendants of the launcher.
                // Replay retains its job for its own failure recovery.
                let owner = if cleanup.is_some() && replay.is_none() { None } else { job.clone() };
                let (runner,item,flag)=(self.clone(),task.clone(),cancel.clone());
                let failed = replay_failed.clone();
                worker=Some(std::thread::spawn(move ||runner.run_subtasks(&item,index,start,&flag,owner.as_deref(),identity,&failed)));
            }
        },game_tracker.as_mut(),&mut script_exited,job.as_deref(),&cancel,&enter_lock,&mut leave_running);
        if outcome!=RunOutcome::StallClaimed {
            self.stall.lock().unwrap().ready=false;self.stall_invalidate(&self.config.command_id);
        }
        self.set_log_shot_process(log_token,None);
        if outcome!=RunOutcome::Continue {
            let _enter=enter_lock.lock().unwrap();
            cancel.store(true,Ordering::Release);self.stop.signal.notify_all();
        }
        if outcome==RunOutcome::StallClaimed {
            let (evidence,seconds)={let a=self.stall.lock().unwrap();(a.request.clone(),a.seconds)};
            let evidence=evidence.expect("claimed stall has evidence");
            if let Some(j)=&job {j.seal();}
            let cleanup_began=Instant::now();
            let deadline=cleanup_began+Duration::from_secs(10);
            let mut result=job.as_ref().ok_or_else(||"本项未建立进程记录".to_string())
                .and_then(|job|job.cleanup());
            if let Some(w)=worker.take() {
                while !w.is_finished() && Instant::now()<deadline {std::thread::sleep(Duration::from_millis(30));}
                if !w.is_finished() {worker=Some(w);result=Err("未确认本项子任务工作线程退出".into());}
                else if w.join().is_err(){result=Err("子任务工作线程异常".into());}
            }
            if !job.as_ref().is_some_and(|j|j.complete()){result=Err("本项存在未确认归属的进程".into());}
            let elapsed=self.state.lock().unwrap().status.elapsed_seconds;
            let name=task.display_name();
            let status=if result.is_ok(){"任务失败：画面卡死，已停止当前脚本"}else{"任务失败：画面卡死，未确认脚本退出"};
            self.log(&format!("第 {index} 项 {name}：{status}；观察 {}ms，阈值 {seconds}s，稳定 {}/16；实例 {}，请求 {}，清理核验 {}ms：{:?}",
                evidence.observed,evidence.stable,evidence.attempt,evidence.id,cleanup_began.elapsed().as_millis(),result));
            self.log(&session_marker(&name,"END"));
            self.mark_task_error(status);
            self.stats.add_stall(&self.config.command_id,&name,elapsed as i64,status,&task.wait_mode,index,evidence.observed,seconds,evidence.stable);
            self.raise_task_completed(&name,index,total,elapsed,status,true);
            if result.is_err(){
                *self.blocked.lock().unwrap()=Some((job.clone(),worker.take()));
                return RunOutcome::CleanupUnconfirmed;
            }
            if let Some(job)=job.as_ref(){for pid in job.roots(){self.untrack(pid);}}
            return if self.stop.is_stopped(){RunOutcome::StopRequested}else{RunOutcome::Continue};
        }
        if let Some(w)=worker {
            if w.join().is_err() {
                self.log.trace("agent_subtask_panic",&self.config.command_id,index,1,0);
                replay_failed.store(true, Ordering::Release);
            }
        }
        if replay.is_some() && replay_failed.load(Ordering::Acquire) {
            self.mark_task_error("工作区回放失败，未继续队列");
            return RunOutcome::ReplayFailed;
        }
        // Join the enter dispatch critical section before the next task can
        // start, even after ordinary completion without a stall guard.
        {
            let _enter=enter_lock.lock().unwrap();
            cancel.store(true,Ordering::Release); self.stop.signal.notify_all();
        }
        if leave_running && !self.config.stall_guards.is_empty(){
            self.retained.lock().unwrap().push(job);
        }
        self.record_candidates(task, &before);
        if leave_running { self.state.lock().unwrap().prior_unmanaged = true; }
        self.stop.clear_review();
        if script_exited && close_games && !self.stop.is_stopped() {
            self.close_games_after_script_exit(task, game_tracker.as_ref());
        }
        if self.stop.is_stopped() { RunOutcome::StopRequested } else { outcome }
    }

    fn run_subtasks(&self, task: &TaskSpec, task_index: i32, start: Instant, cancel: &AtomicBool, job:Option<&proc::StallJob>,
                     identity:Option<(u32,u64,u64)>, failed:&AtomicBool) {
        let mut steps: Vec<_> = task.subtasks.iter().filter(|step| step.enabled).collect();
        steps.sort_by_key(|step| step.delay_seconds);
        let cancelled = || self.stop.is_stopped() || cancel.load(Ordering::Acquire);
        let mut last_heartbeat = Instant::now();
        let mut heartbeat = || {
            if last_heartbeat.elapsed() >= Duration::from_secs(3) {
                self.push_status(|_| {});
                last_heartbeat = Instant::now();
            }
        };
        for step in steps {
            let offset = Duration::from_secs(step.delay_seconds.clamp(0, 3600) as u64);
            loop {
                if self.stop.wait_for_subtask(cancel) { return; }
                let elapsed = self.stop.elapsed(start);
                if elapsed >= offset { break; }
                let left = offset - elapsed;
                if cancelled() { return; }
                heartbeat();
                self.stop.wait(left.min(Duration::from_millis(100)));
            }
            if cancelled() { return; }
            let mut label = format!("{} / {}", task.display_name(), if step.name.is_empty() { "子任务" } else { &step.name });
            let replay_id = (step.kind == "gui_click").then(crate::gui_replay::run_id);
            if let Some(id) = &replay_id { label.push_str(&format!("（回放 {id}）")); }
            self.report_subtask(&label, "开始", start, false);
            let mut poll_error = None;
            let result = (|| -> Result<(), String> {
                let startup = Instant::now();
                let mut report = |stage, code| self.log.trace(stage, &self.config.command_id, task_index,
                    i64::from(code), startup.elapsed().as_millis() as u64);
                if cancelled(){return Err("已取消".into());}
                let (mut child, _replay_errors) = start_subtask(step, &self.log, replay_id.as_deref(), job, identity, &mut report)?;
                let launched = self.stop.active_time();
                loop {
                    self.stop.wait_for_subtask(cancel);
                    if cancelled() || self.stop.elapsed(launched) >= Duration::from_secs(120) {
                        let cancelled = cancelled();
                        if !cancelled {
                            if let Some(id) = &replay_id {
                                self.log.trace("agent_gui_replay_timeout", id, child.pid() as i32, 120_000, 120_000);
                            }
                        }
                        // A stall is settled once by the owning runner. Do not use the old blind subtree kill here.
                        if cancelled && cancel.load(Ordering::Acquire) && self.stall.lock().unwrap().consumed {return Err("已取消".into());}
                        let status = self.observe_subtask(&mut child, &mut poll_error);
                        let failed = !matches!(status, ProcessStatus::Exited(_)) && if self.stop.is_script_only() || self.stop.transfer_pending() {
                            let stopped = child.stop_owned_script(&mut |failure| self.record_process_failure(failure));
                            if stopped != Some(true) { self.state.lock().unwrap().subtask_unconfirmed = true; }
                            stopped != Some(true)
                        } else { !child.terminate_tree_with(&mut |failure| self.record_process_failure(failure)).ok };
                        if failed {
                            let (stage, id) = replay_id.as_deref().map_or(
                                ("agent_subtask_terminate_failed", self.config.command_id.as_str()),
                                |id| ("agent_gui_replay_terminate_failed", id));
                            self.log.trace(stage, id, child.pid() as i32, 1, 0);
                        }
                        return Err(if cancelled { "已取消" } else { "超过 2 分钟" }.to_string());
                    }
                    if let ProcessStatus::Exited(code) = self.observe_subtask(&mut child, &mut poll_error) {
                        let elapsed_ms = self.stop.elapsed(launched).as_millis() as u64;
                        let Some(code) = code else {
                            let (stage, id) = replay_id.as_deref().map_or(
                                ("agent_subtask_exit_unreadable", self.config.command_id.as_str()),
                                |id| ("agent_gui_replay_exit_unreadable", id));
                            self.log.trace(stage, id, child.pid() as i32, 0, elapsed_ms);
                            return Err("进程已退出，无法读取退出码".into());
                        };
                        if let Some(id) = &replay_id {
                            self.log.trace("agent_gui_replay_exit", id, child.pid() as i32, i64::from(code), elapsed_ms);
                        }
                        return if code == 0 { Ok(()) } else { Err(format!("退出码 {code}")) };
                    }
                    heartbeat();
                    self.stop.wait(Duration::from_millis(100));
                }
            })();
            if let Some((failure, count)) = poll_error {
                self.log.trace("agent_proc_poll_end", &self.config.command_id, failure.pid as i32, i64::from(count), 0);
            }
            if cancelled() {
                self.report_subtask(&label, "已取消", start, false);
                return;
            }
            match result {
                Ok(()) => self.report_subtask(&label, "已完成", start, false),
                Err(error) => {
                    self.report_subtask(&label, &format!("失败：{error}"), start, true);
                    if step.workspace_replay_digest.is_some() {
                        failed.store(true, Ordering::Release);
                        if let Some(owner) = job {
                            if owner.cleanup().is_err() { self.mark_task_error("回放父程序退出未确认"); }
                        }
                        return;
                    }
                }
            }
        }
    }

    fn report_subtask(&self, name: &str, result: &str, start: Instant, abnormal: bool) {
        let message = format!("{result}（父任务开始后 {:.1} 秒）", self.stop.elapsed(start).as_secs_f64());
        self.log.line(&format!("[子任务] {name} {message}"));
        self.push_status(|state| {
            let index = state.status.progress;
            let total = state.status.total;
            push_event(state, "subtask", &message, name, index, total, self.stop.elapsed(start).as_secs() as i32, abnormal);
        });
    }

    fn run_one_task_core(&self, task: &TaskSpec, index: i32, total: i32, log_token: Option<u64>,
                         started: &mut dyn FnMut(Option<(u32,u64,u64)>), mut game_tracker: Option<&mut ScriptGameTracker<'_>>,
                         script_exited: &mut bool,job:Option<&proc::StallJob>,cancel:&Arc<AtomicBool>,
                         enter_lock:&Arc<Mutex<()>>,leave_running:&mut bool) -> RunOutcome {
        if task.is_wait() {
            started(None);
            return self.run_wait_task(task, index, total);
        }

        if task.is_finish() {
            return self.run_finish_task(task, index, total);
        }

        let name = task.display_name();
        let script_text = task.script_path.trim().to_string();
        let timeout_seconds = task.timeout_seconds();

        self.log(&format!("开始执行任务：{name}"));
        self.log(&session_marker(&name, "START"));
        self.log(&format!("脚本路径：{script_text}"));
        if task.use_args && !task.args.trim().is_empty() {
            self.log(&format!("启动参数：{}", task.args.trim()));
        }

        let monitor_spec = monitor::build(task);
        let monitor_ok_window = task.uses_ok_window_monitor();
        let fire_and_continue = wait_mode::normalize(&task.wait_mode) == wait_mode::FIRE_AND_CONTINUE;

        if fire_and_continue {
            self.log("等待模式：启动后不等待；此任务启动成功后会立即进入后续任务。");
        } else {
            self.log(&format!(
                "监控模式：{}。监控目标出现后开始等待，连续消失 {} 秒后继续下一个任务；超时仅作为兜底。",
                monitor_spec.describe(), MONITOR_ABSENT_GRACE_SECONDS as i32));
        }

        if script_text.is_empty() {
            self.log.trace("script_start_path_unset", &self.config.command_id, index, 0, 0);
            let message = format!("任务「{name}」脚本路径为空，已跳过。");
            self.log(&message);
            self.mark_task_error(&message);
            self.raise_task_completed(&name, index, total, 0, "脚本路径为空，已跳过", true);
            return RunOutcome::Continue;
        }

        let script_path = match expand_path(&script_text) {
            Some(path) => path,
            None => {
                self.log.trace("script_start_path_invalid", &self.config.command_id, index, 0, 0);
                let message = format!("任务「{name}」脚本路径非法，已跳过：{script_text}");
                self.log(&message);
                self.mark_task_error(&message);
                self.raise_task_completed(&name, index, total, 0, "脚本路径非法，已跳过", true);
                return RunOutcome::Continue;
            }
        };

        if let Err(error) = check_script_entry(&script_path) {
            self.log.trace("script_start_path_stat_failed", &self.config.command_id, index,
                i64::from(error.raw_os_error().unwrap_or(-1)), 0);
            let cause = script_entry_cause(error.kind());
            let message = format!("任务「{name}」{cause}，已跳过：{script_path}");
            self.log(&message);
            self.mark_task_error(&message);
            self.raise_task_completed(&name, index, total, 0, &format!("{cause}，已跳过"), true);
            return RunOutcome::Continue;
        }

        let scoped = task.workspace_monitor_keyword.as_deref();
        let image = task.workspace_monitor_path.as_deref().map(std::path::Path::new);
        if let Some(path) = image {
            if !monitor_spec.is_direct() || scoped.is_some() || task.subtasks.iter().any(|s| s.enabled) ||
                wait_mode::normalize(&task.wait_mode) != wait_mode::PROCESS_NAME || !path.is_absolute() ||
                !path.extension().is_some_and(|ext| ext.eq_ignore_ascii_case("exe")) || !path.is_file() ||
                proc::workspace_image(path) != Some(false) {
                let message = "目标程序已在运行或无法核实目标进程，未启动";
                self.mark_task_error(message);
                self.raise_task_completed(&name, index, total, 0, message, true);
                return RunOutcome::Continue;
            }
        }
        let scoped_command = wait_mode::normalize(&task.wait_mode) == wait_mode::CMDLINE_KEYWORD;
        if let Some(keyword) = scoped {
            let needle = keyword.to_lowercase();
            if !monitor_spec.is_direct() || keyword.trim().is_empty() || keyword.encode_utf16().count() > 100 ||
                keyword.chars().any(char::is_control) || task.subtasks.iter().any(|s| s.enabled) ||
                !script_path.to_ascii_lowercase().ends_with(".exe") ||
                (if scoped_command { !script_path.to_lowercase().contains(&needle) &&
                    !(task.use_args && task.args.to_lowercase().contains(&needle)) }
                 else { wait_mode::normalize(&task.wait_mode) != wait_mode::WINDOW_TITLE }) {
                let message = "无法核实工作区脚本监控条件，未启动";
                self.mark_task_error(message);
                self.raise_task_completed(&name, index, total, 0, message, true);
                return RunOutcome::Continue;
            }
        }
        let (file_name, arguments) = match build_command(&script_path, task.use_args, &task.args) {
            Ok(pair) => pair,
            Err(error) => {
                let message = format!("任务「{name}」构建启动命令失败，已跳过：{error}");
                self.log(&message);
                self.mark_task_error(&message);
                self.raise_task_completed(&name, index, total, 0, "构建启动命令失败，已跳过", true);
                return RunOutcome::Continue;
            }
        };

        let working_directory = std::path::Path::new(&script_path)
            .parent()
            .map(|path| path.to_string_lossy().to_string())
            .unwrap_or_default();

        let mut window_diagnostics = MonitorDiagnostics { runner: self, task_index: index, active: HashMap::new(),
            observed: HashSet::new(), commandline_failure: None };
        let worker_path = PathBuf::from(&working_directory).join(r"data\apps\ok-ap\python\pythonw.exe");
        let launch_ok_ap = (monitor_spec.is_direct() || monitor_ok_window) && !fire_and_continue
            && std::path::Path::new(&script_path).file_name().and_then(|name| name.to_str())
                .is_some_and(|name| name.eq_ignore_ascii_case("ok-ap.cmd"))
            && (task.script_project_id.as_deref().is_some_and(|id| id.eq_ignore_ascii_case("okap")) || worker_path.is_file());
        let track_ok_ap = launch_ok_ap && !monitor_ok_window;
        if launch_ok_ap {
            let main_script = PathBuf::from(&working_directory).join(r"data\apps\ok-ap\working\main.py");
            let worker_found = self.verify_portable_launch_file(&worker_path, "agent_proc_ok_worker_file", index);
            let script_found = self.verify_portable_launch_file(&main_script, "agent_proc_ok_entry_file", index);
            if !worker_found || !script_found {
                let message = format!("任务「{name}」无法确认 ok-ap 便携版的运行环境，请完整解压并重新绑定 ok-ap.cmd。");
                self.log(&message);
                self.mark_task_error(&message);
                self.raise_task_completed(&name, index, total, 0, &message, true);
                return RunOutcome::Continue;
            }
        }
        let worker_session = if launch_ok_ap || monitor_ok_window {
            let Ok(session) = crate::wts::query_process_session_id(std::process::id()).inspect_err(|&code| {
                self.record_process_failure(proc::ProcessFailure {
                    event: "agent_proc_current_session", pid: std::process::id(), code: code as i32,
                });
            }) else {
                let message = format!("任务「{name}」无法确认 OK 脚本的执行会话，已跳过。");
                self.log(&message);
                self.mark_task_error(&message);
                self.raise_task_completed(&name, index, total, 0, &message, true);
                return RunOutcome::Continue;
            };
            Some(session)
        } else { None };

        if let Some(tracker) = game_tracker.as_deref_mut() { tracker.mark_launch(); }
        let launched_at = if launch_ok_ap || monitor_ok_window { proc::file_time_now() } else { 0 };
        let startup = Instant::now();
        let mut report = |stage, code| self.log.trace(stage, &self.config.command_id, index,
            i64::from(code), startup.elapsed().as_millis() as u64);
        let elevation = launch_ok_ap.then(|| crate::integrity::probe_with_log(&self.log, &self.config.command_id, index));
        let start = if launch_ok_ap && elevation.flatten() != Some(true) {
            if let Some(job)=job{job.invalidate();} // shell-brokered elevation cannot be proven contained before first instruction
            report("script_start_runas_selected", 0);
            proc::start_elevated(&file_name, &arguments, &working_directory, &mut report)
        } else {
            proc::start_scoped_process(&file_name, &arguments, &working_directory, job, &mut report)
        };
        let owner = match start {
            Ok(owner) => owner,
            Err(error) => {
                let message = match &error {
                    // 740：目标要求管理员而自己不是。必须写明原因，否则日志看起来像"莫名其妙启动失败"。
                    // 顺带把自己的完整性级别写出来 —— 用户看到"未提权"才知道该去查计划任务，
                    // 而不是去怀疑目标程序坏了。
                    proc::StartError::NeedElevation(_) => format!(
                        "任务「{name}」启动失败，已跳过：目标需要管理员权限（WinError 740），\
                         而当前代理为{}。请确认代理由计划任务以最高权限拉起（或手动以管理员启动一次）。",
                        crate::integrity::describe_elevation(elevation.unwrap_or_else(||
                            crate::integrity::probe_with_log(&self.log, &self.config.command_id, index)))),
                    other => format!("任务「{name}」启动失败，已跳过：{other}"),
                };
                self.log(&message);
                self.mark_task_error(&message);
                self.raise_task_completed(&name, index, total, 0, "启动失败，已跳过", true);
                if task.workspace_cleanup_path.is_some() { return RunOutcome::WorkspaceCleanupFailed; }
                return RunOutcome::Continue;
            }
        };

        let mut pid = owner.pid();
        if !track_ok_ap {
            if let Some(tracker) = game_tracker.as_deref_mut() { tracker.begin(pid); }
        }
        started(if task.subtasks.iter().any(|s| s.workspace_replay_digest.is_some()) { owner.replay_identity() } else { None });
        self.log.trace("script_spawn", &self.config.command_id, index, i64::from(pid), 0);
        let process_names = process_names_for(task, &script_path);
        self.track(owner, pid, process_names.clone(), &name);
        if self.config.log_error_screenshot_enabled() {
            self.set_log_shot_process(log_token, Some(pid));
        }

        self.log(&format!("任务「{name}」已启动，PID：{pid}"));
        if !process_names.is_empty() {
            self.log(&format!("已登记可强制结束的同名进程：{}", process_names.join(", ")));
        }

        let started = self.stop.active_time();

        let mut pending_launcher = None;
        let confirmation = if let Some(session) = worker_session.filter(|_| track_ok_ap) {
            self.log(&format!("任务「{name}」正在等待 ok-ap 便携版启动工作进程。"));
            let mut found = false;
            while self.stop.elapsed(started).as_secs_f64() < LAUNCH_RELAY_GRACE_SECONDS {
                if self.stop.is_stopped() { break; }
                let (snapshot, _) = self.observe_process_snapshot();
                let worker = proc::find_started_child(pid, &worker_path, launched_at, session, &snapshot,
                    &mut |failure| window_diagnostics.report(failure));
                window_diagnostics.end_observation();
                if let Some(worker) = worker {
                    let worker_pid = worker.pid();
                    self.track(worker, worker_pid, process_names.clone(), &name);
                    if self.config.log_error_screenshot_enabled() { self.set_log_shot_process(log_token, Some(worker_pid)); }
                    // Keep the launcher's original handle while it can still produce input.
                    // A verified worker is not proof of its parent's exit.
                    if matches!(self.poll_tracked(pid), Some(ProcessStatus::Exited(_))) {
                        self.untrack(pid);
                    }
                    else { pending_launcher = Some(pid); }
                    pid = worker_pid;
                    if let Some(tracker) = game_tracker.as_deref_mut() { tracker.begin(pid); }
                    self.log(&format!("任务「{name}」已接续跟踪 ok-ap 工作进程，PID：{pid}。"));
                    found = true;
                    break;
                }
                if self.stop.wait(Duration::from_millis(100)) { break; }
            }
            if !found && !self.stop.is_stopped() {
                self.log.trace("agent_proc_ok_worker_timeout", &self.config.command_id, pid as i32, 0,
                    self.stop.elapsed(started).as_millis() as u64);
                self.terminate_tracked_tree(pid, "ok-ap 启动失败");
                let message = format!("任务「{name}」未检测到本次启动的 ok-ap 工作进程，请检查完整解压、管理员权限及本次启动日志。");
                self.log(&message);
                self.mark_task_error(&message);
            }
            if found { LaunchConfirmation::Confirmed } else { LaunchConfirmation::Failed }
        } else if task.workspace_cleanup_path.is_some() {
            // A suspended job launch already established ownership. Even an immediate exit
            // must reach the direct-exit branch to verify the exit code and owned children.
            LaunchConfirmation::Confirmed
        } else if monitor_ok_window {
            // OK 的直接进程可以在更新交接时先退出，主循环仍需等待本轮脚本窗口。
            LaunchConfirmation::Confirmed
        } else {
            self.confirm_launch_success(task, pid, index, &name, started, &monitor_spec,
                game_tracker.as_deref_mut(), &mut window_diagnostics)
        };
        if confirmation == LaunchConfirmation::Failed || (confirmation == LaunchConfirmation::Unverified && fire_and_continue) {
            if self.stop.is_stopped() {
                // 是我们主动放弃等待，不是进程自己退了：既不解除登记、也不记异常，
                // 登记信息留给统一收尾去清（提权接力起来的新实例也在范围内）。
                self.log(&format!("任务「{name}」在启动确认阶段被停止请求打断，交给统一收尾清理。"));
                self.stats.add(&self.config.command_id, &name, self.stop.elapsed(started).as_secs() as i64, "已停止", &task.wait_mode);
                return RunOutcome::StopRequested;
            }

            let status = if confirmation == LaunchConfirmation::Unverified {
                self.mark_task_error(&format!("任务「{name}」无法确认启动，进程状态查询失败。"));
                "无法确认启动"
            } else { "启动失败或提前退出" };
            self.untrack(pid);
            let elapsed = self.stop.elapsed(started).as_secs() as i32;
            self.stats.add(&self.config.command_id, &name, elapsed as i64, status, &task.wait_mode);
            self.raise_task_completed(&name, index, total, elapsed, status, true);
            return RunOutcome::Continue;
        }
        if confirmation == LaunchConfirmation::Unverified {
            self.log(&format!("任务「{name}」启动确认期内无法核验进程状态，继续按配置监控。"));
        }

        if fire_and_continue {
            self.set_log_shot_process(log_token, None);
            *leave_running=true;
            self.log(&format!("任务「{name}」已按“启动后不等待”处理，继续后续任务。"));
            self.untrack(pid);
            self.stats.add(&self.config.command_id, &name, 0, "启动后不等待", &task.wait_mode);
            self.raise_task_completed(&name, index, total, 0, "已启动（启动后不等待）", false);
            return RunOutcome::Continue;
        }

        if task.confirm_enter_delay_seconds > 0 {
            self.schedule_press_enter(task.confirm_enter_delay_seconds, &name,Arc::clone(cancel),Arc::clone(enter_lock));
        }

        let mut last_emit_second = -1;
        let mut monitor_seen = false;
        let mut image_unknown = None;
        let mut known_window_pid = None;
        let mut launcher_exited_at: Option<f64> = None;
        let mut monitor_absent_since: Option<f64> = None;
        let mut last_sweep = self.stop.elapsed(started);

        loop {
            if self.stop.wait_while_paused() {
                self.log(&format!("任务「{name}」执行中收到停止请求，正在按统一清理顺序收尾。"));
                self.stats.add(&self.config.command_id, &name, self.stop.elapsed(started).as_secs() as i64, "已停止", &task.wait_mode);
                return RunOutcome::StopRequested;
            }

            if let Some(launcher) = pending_launcher {
                if matches!(self.poll_tracked(launcher), Some(ProcessStatus::Exited(_))) {
                    self.untrack(launcher);
                    pending_launcher = None;
                }
            }
            let Some(status) = self.poll_tracked(pid) else {
                let message = "进程登记已丢失，无法确认执行结果";
                self.mark_task_error(&format!("任务「{name}」{message}。"));
                return self.finish_task_with_log(task, pid, &name, index, total, started, message, true);
            };
            let exited = matches!(status, ProcessStatus::Exited(_));
            if let Some(tracker) = game_tracker.as_deref_mut() { tracker.observe(exited); }
            let elapsed = self.stop.elapsed(started);
            let now = elapsed.as_secs_f64();

            if (elapsed.saturating_sub(last_sweep)).as_secs_f64() >= DESCENDANT_SWEEP_SECONDS {
                last_sweep = elapsed;
                self.learn_script_descendants(&[pid]);
            }

            match monitor_spec.kind {
                monitor::MonitorKind::Window
                | monitor::MonitorKind::Process
                | monitor::MonitorKind::Cmdline => {
                    let (hit, complete) = if monitor_ok_window {
                        let (window, complete) = worker_session.map_or((None, false), |session| {
                            monitor::find_ok_script_window(&script_path, launched_at, session, known_window_pid,
                                &mut |failure| window_diagnostics.report(failure))
                        });
                        window_diagnostics.end_observation();
                        let hit = window.map(|(owner, title)| {
                                let window_pid = owner.pid();
                                known_window_pid = Some(window_pid);
                                if exited && window_pid != pid {
                                    self.track(owner, window_pid, process_names.clone(), &name);
                                    self.untrack(pid);
                                    pid = window_pid;
                                    if self.config.log_error_screenshot_enabled() {
                                        self.set_log_shot_process(log_token, Some(window_pid));
                                    }
                                }
                                format!("{title}，PID {window_pid}")
                        });
                        (hit, complete)
                    } else {
                        self.probe_monitor(&monitor_spec, index, &mut window_diagnostics)
                    };
                    let label = monitor_spec.label;
                    let previously_absent = monitor_absent_since.is_some();
                    let absence_confirmed = monitor_seen && monitor::confirmed_absence(&mut monitor_absent_since,
                        hit.is_some(), complete, now, MONITOR_ABSENT_GRACE_SECONDS);

                    match hit {
                        Some(keyword) => {
                            if !monitor_seen {
                                monitor_seen = true;
                                self.log(&format!("检测到{label}「{keyword}」，现在开始等待它消失。"));
                                if !monitor_ok_window { self.learn_monitor_image_names(task); }
                            }
                        }
                        None if monitor_seen => {
                            if !previously_absent && monitor_absent_since.is_some() {
                                self.log(&format!(
                                    "{label}暂时消失，开始 {} 秒确认，避免更新/闪退造成误判。",
                                    MONITOR_ABSENT_GRACE_SECONDS as i32));
                            } else if absence_confirmed {
                                return self.finish_task_with_log(
                                    task, pid, &name, index, total, started,
                                    &format!("{label}已连续消失 {} 秒", MONITOR_ABSENT_GRACE_SECONDS as i32),
                                    false);
                            }
                        }
                        None => {
                            if exited {
                                if launcher_exited_at.is_none() {
                                    launcher_exited_at = Some(now);
                                    self.log(&format!(
                                        "直接启动进程已结束，仍在等待{label}出现：{}。",
                                        monitor_spec.keywords.join(", ")));
                                }

                                let detection_elapsed = if monitor_ok_window { now - launcher_exited_at.unwrap_or(now) } else { now };
                                if detection_elapsed >= MONITOR_DETECT_DEADLINE_SECONDS &&
                                    (!monitor_ok_window || timeout_seconds <= 0 || now < f64::from(timeout_seconds)) {
                                    let keywords = monitor_spec.keywords.join(", ");
                                    if !complete {
                                        let message = format!("未能确认{label}出现，监控查询失败。指令 {}。", self.config.command_id);
                                        self.log.trace("agent_monitor_appearance_unverified", &self.config.command_id, index, 0, 0);
                                        self.mark_task_error(&message);
                                        return self.finish_task_with_log(task, pid, &name, index, total, started, &message, true);
                                    }
                                    if monitor_ok_window {
                                        let message = format!("启动失败：直接进程退出后 {} 秒内未检测到本轮{label}「{keywords}」",
                                            MONITOR_DETECT_DEADLINE_SECONDS as i32);
                                        self.mark_task_error(&message);
                                        return self.finish_task_with_log(task, pid, &name, index, total, started, &message, true);
                                    }
                                    let message = format!(
                                        "直接进程已结束，{} 秒内未检测到{label}「{keywords}」，按提醒处理：可能是配置不匹配",
                                        MONITOR_DETECT_DEADLINE_SECONDS as i32);
                                    self.log(&message);
                                    return self.finish_task_with_log(
                                        task, pid, &name, index, total, started, &message, false);
                                }
                            }
                        }
                    }
                }
                monitor::MonitorKind::Direct => {
                    let mut ready = true;
                    if let Some(path) = image {
                        let sample = proc::workspace_image(path);
                        if sample.is_some() { image_unknown = None; }
                        monitor_seen |= sample == Some(true);
                        if (sample.is_none() && now - *image_unknown.get_or_insert(now) >= 180.0) ||
                            (exited && !monitor_seen && now >= 180.0) {
                            let message = "无法核实目标进程状态或未观察到目标启动";
                            self.mark_task_error(message);
                            return self.finish_task_with_log(task, pid, &name, index, total, started, message, true);
                        }
                        ready = monitor_seen && monitor::confirmed_absence(&mut monitor_absent_since,
                            sample == Some(true), sample.is_some(), now, MONITOR_ABSENT_GRACE_SECONDS);
                    } else if let Some(keyword) = scoped {
                        let (present, complete) = if exited { (false, true) }
                            else if !matches!(status, ProcessStatus::Running) { (false, false) }
                            else if scoped_command { (true, true) }
                            else {
                                let sample = monitor::workspace_title(pid, keyword, &mut |f| window_diagnostics.report(f));
                                window_diagnostics.end_observation();
                                // A recycled PID after the read cannot establish a match.
                                if matches!(self.poll_tracked(pid), Some(ProcessStatus::Running)) { sample }
                                else { (false, false) }
                            };
                        if exited && !monitor_seen {
                            let message = "脚本已退出，未观察到本次启动的监控目标";
                            self.mark_task_error(message);
                            return self.finish_task_with_log(task, pid, &name, index, total, started, message, true);
                        }
                        monitor_seen |= present;
                        ready = monitor_seen && monitor::confirmed_absence(&mut monitor_absent_since,
                            present, complete, now, MONITOR_ABSENT_GRACE_SECONDS);
                    }
                    if let (true, ProcessStatus::Exited(code)) = (ready, status) {
                        *script_exited = task.uses_script_exit_cleanup();
                        {
                            let mut state = self.state.lock().unwrap();
                            state.script_exited = (state.tracked.len() == 1 && state.tracked[0].pid == pid).then_some(true);
                            state.exit_code = code;
                            if self.stop.take_review(index) {
                                *script_exited = false; // the explicit review replaces normal close-on-exit
                                return RunOutcome::Handoff;
                            }
                        }
                        if let Some(target) = task.workspace_cleanup_path.as_deref() {
                            if self.stop.is_stopped() { return RunOutcome::StopRequested; }
                            if !job.is_some_and(|j| j.close_workspace_target(target, || self.stop.is_stopped())) {
                                let message = "无法确认本次脚本启动的游戏进程已退出";
                                self.mark_task_error(message);
                                self.finish_task_with_log(task, pid, &name, index, total, started, message, true);
                                return RunOutcome::WorkspaceCleanupFailed;
                            }
                            self.log("工作区已核对本次脚本进程树中的清理目标。");
                        }
                        let Some(code) = code else {
                            let message = "进程已退出，无法读取退出码";
                            self.log.trace("script_exit_unreadable", &self.config.command_id, index, i64::from(pid), elapsed.as_millis() as u64);
                            self.mark_task_error(&format!("任务「{name}」{message}。"));
                            return self.finish_task_with_log(task, pid, &name, index, total, started, message, true);
                        };
                        self.log.trace("script_exit", &self.config.command_id, index, i64::from(code), self.stop.elapsed(started).as_millis() as u64);
                        if (image.is_some() || scoped.is_some() || task.workspace_cleanup_path.is_some() || task.subtasks.iter().any(|s| s.workspace_replay_digest.is_some())) && code != 0 {
                            let message = format!("工作区脚本异常退出，退出码：{code}");
                            self.mark_task_error(&message);
                            return self.finish_task_with_log(task, pid, &name, index, total, started, &message, true);
                        }
                        if track_ok_ap && code != 0 {
                            let message = format!("ok-ap 工作进程异常退出，退出码：{code}");
                            self.mark_task_error(&message);
                            return self.finish_task_with_log(task, pid, &name, index, total, started, &message, true);
                        }
                        return self.finish_task_with_log(
                            task, pid, &name, index, total, started,
                            &format!("正常结束，退出码：{code}"), false);
                    }
                }
            }

            if job.is_some() || !self.config.stall_guards.is_empty(){
                let eligible=confirmation==LaunchConfirmation::Confirmed && matches!(status,ProcessStatus::Running) &&
                    job.is_some_and(|j|j.contains(pid)) && {
                        let mut prior=self.retained.lock().unwrap(); prior.retain(|p|!p.as_ref().is_some_and(|j|j.empty())); prior.is_empty()
                    };
                {let mut a=self.stall.lock().unwrap();a.ready=true;a.eligible=a.seconds>0 && eligible;}
                if self.stall_claim(elapsed) {
                    cancel.store(true,Ordering::Release);
                    self.raise_elapsed(now as i32); self.raise_status("画面卡死，正在核实脚本退出");
                    return RunOutcome::StallClaimed;
                }
            }
            let elapsed = now as i32;
            if elapsed != last_emit_second {
                last_emit_second = elapsed;
                self.raise_elapsed(elapsed);
            }

            if timeout_seconds > 0 && elapsed >= timeout_seconds {
                self.set_log_shot_process(log_token, None);
                self.raise_status("超时处理中");
                let mut timeout_message = format!(
                    "任务「{name}」已超时，最大运行时间：{} 分钟，超时处理方式：{}。",
                    task.timeout_minutes, timeout_action::label(&task.timeout_action));
                self.log(&timeout_message);

                // 现场截图：杀之前一张（现场原样），杀之后一张（确认清干净）。
                // 关掉开关时一张都不抓 —— 一次抓屏 50~100 ms，开关存在就是给人关它的理由。
                let mut shot_names = Vec::new();
                if self.config.enable_timeout_screenshot {
                    if let Some(file) = self.capture_timeout_shot(&name, "before_kill") {
                        shot_names.push(file);
                    }
                }

                self.stall.lock().unwrap().ready=false;
                *leave_running=timeout_action::normalize(&task.timeout_action)==timeout_action::SKIP_AND_CONTINUE;
                let outcome = self.handle_timeout(task, pid, &name);

                if self.config.enable_timeout_screenshot {
                    if let Some(file) = self.capture_timeout_shot(&name, "after_kill") {
                        shot_names.push(file);
                    }
                }

                if !shot_names.is_empty() {
                    timeout_message = format!("{timeout_message} 已保存现场截图：{}", shot_names.join(", "));
                }

                self.stats.add(&self.config.command_id, &name, elapsed as i64, "超时处理", &task.wait_mode);
                self.mark_task_error(&timeout_message);
                self.raise_task_completed(&name, index, total, elapsed,
                    &format!("超时处理：{}", timeout_action::label(&task.timeout_action)), true);
                return outcome;
            }

            let offer = if matches!(status, ProcessStatus::Running) && confirmation == LaunchConfirmation::Confirmed &&
                (monitor_spec.is_direct() || monitor_ok_window) && job.is_none() && !task.subtasks.iter().any(|step| step.enabled) {
                let state = self.state.lock().unwrap();
                (!state.prior_unmanaged && state.tracked.len() == 1 && state.tracked[0].pid == pid)
                    .then_some((index, state.attempt_seq))
            } else { None };
            if self.stop.monitor_wait(offer, monitor_spec.is_direct()) { return RunOutcome::Handoff; }
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn finish_task_with_log(
        &self,
        task: &TaskSpec,
        pid: u32,
        name: &str,
        index: i32,
        total: i32,
        started: Instant,
        status: &str,
        abnormal: bool,
    ) -> RunOutcome {
        let elapsed = self.stop.elapsed(started).as_secs() as i32;
        self.raise_elapsed(elapsed);
        self.log(&session_marker(name, "END"));
        self.log(&format!("任务「{name}」{status}，耗时：{}。", time::format_seconds(elapsed as i64)));
        self.untrack(pid);
        self.stats.add(&self.config.command_id, name, elapsed as i64, status, &task.wait_mode);
        self.raise_task_completed(name, index, total, elapsed, status, abnormal);
        RunOutcome::Continue
    }

    fn probe_monitor(&self, spec: &MonitorSpec, index: i32, diagnostics: &mut MonitorDiagnostics<'_>) -> (Option<String>, bool) {
        let result = spec.observe(|failure| {
            let event = match failure.stage {
                "spawn" => "monitor_cmd_spawn_failed",
                "wait" => "monitor_cmd_wait_failed",
                "timeout" => "monitor_cmd_timeout",
                "drain-timeout" => "monitor_cmd_drain_timeout",
                "read-output" => "monitor_cmd_read_failed",
                "read-stderr" => "monitor_cmd_stderr_read_failed",
                "missing-pipe" => "monitor_cmd_missing_pipe",
                "stderr" => "monitor_cmd_stderr",
                "cim-hresult" => "monitor_cmd_cim_hresult",
                "cim-status" => "monitor_cmd_cim_status",
                "invalid-output" => "monitor_cmd_invalid_output",
                "nonzero-exit" => "monitor_cmd_nonzero_exit",
                "kill" => "monitor_cmd_kill_failed",
                "reap-timeout" => "monitor_cmd_reap_timeout",
                _ => "monitor_cmd_reap_failed",
            };
            self.log.trace(event, &self.config.command_id, index, i64::from(failure.code), 0);
        }, &mut |failure| diagnostics.report(failure), || self.observe_process_snapshot());
        diagnostics.end_observation();
        if spec.kind == monitor::MonitorKind::Cmdline { diagnostics.observe_commandline_result(result.1); }
        result
    }

    fn confirm_launch_success(
        &self,
        task: &TaskSpec,
        pid: u32,
        index: i32,
        name: &str,
        started: Instant,
        monitor_spec: &MonitorSpec,
        mut game_tracker: Option<&mut ScriptGameTracker<'_>>,
        diagnostics: &mut MonitorDiagnostics<'_>,
    ) -> LaunchConfirmation {
        let mut observed_running = false;
        while self.stop.elapsed(started).as_secs_f64() < LAUNCH_CONFIRM_SECONDS {
            if self.stop.wait_while_paused() {
                return LaunchConfirmation::Failed;
            }

            if let Some(tracker) = game_tracker.as_deref_mut() { tracker.observe(false); }

            let Some(status) = self.poll_tracked(pid) else {
                self.mark_task_error(&format!("任务「{name}」启动确认失败，进程登记已丢失。"));
                return LaunchConfirmation::Failed;
            };
            observed_running = status == ProcessStatus::Running;
            if let ProcessStatus::Exited(exit_code) = status {
                let elapsed_ms = self.stop.elapsed(started).as_millis() as u64;
                if let Some(code) = exit_code {
                    self.log.trace("script_launch_exit", &self.config.command_id, index, i64::from(code), elapsed_ms);
                } else {
                    self.log.trace("script_exit_unreadable", &self.config.command_id, index, i64::from(pid), elapsed_ms);
                }
                if let Some(keyword) = self.probe_monitor(monitor_spec, index, diagnostics).0 {
                    self.log(&format!(
                        "任务「{name}」直接进程已退出，但已检测到{}「{keyword}」，判定启动成功。",
                        monitor_spec.label));
                    return LaunchConfirmation::Confirmed;
                }

                // 直接进程秒退 ≠ 启动失败：提权重启（runas 后原进程带 553 退出）、
                // 单实例转发都会让原进程立刻退出、由新进程接手。
                if self.try_confirm_relay_launch(task, name, started, monitor_spec, index, diagnostics) {
                    return LaunchConfirmation::Confirmed;
                }

                let result = exit_code.map_or_else(|| "退出码无法读取".to_string(), |code| format!("退出码：{code}"));
                let message = format!("任务「{name}」在启动确认阶段提前退出，{result}。");
                self.log(&message);
                self.mark_task_error(&message);
                return LaunchConfirmation::Failed;
            }

            self.stop.wait(Duration::from_millis(200));
        }

        if self.stop.is_stopped() { return LaunchConfirmation::Failed; }
        if !observed_running {
            self.log.trace("script_launch_unverified", &self.config.command_id, index, i64::from(pid),
                self.stop.elapsed(started).as_millis() as u64);
            return LaunchConfirmation::Unverified;
        }
        self.log(&format!("任务「{name}」启动确认通过：确认期结束时进程仍在运行（{} 秒）。",
            LAUNCH_CONFIRM_SECONDS as i32));
        LaunchConfirmation::Confirmed
    }

    fn try_confirm_relay_launch(
        &self,
        task: &TaskSpec,
        name: &str,
        started: Instant,
        monitor_spec: &MonitorSpec,
        index: i32,
        diagnostics: &mut MonitorDiagnostics<'_>,
    ) -> bool {
        if monitor_spec.is_direct() {
            return false;
        }

        let mut relay_names = process_names_for(task, task.script_path.trim());
        if relay_names.is_empty() {
            if let Some(stem) = std::path::Path::new(task.script_path.trim()).file_stem() {
                relay_names.push(stem.to_string_lossy().to_string());
            }
        }

        let mut snapshot_complete = true;
        while self.stop.elapsed(started).as_secs_f64() < LAUNCH_RELAY_GRACE_SECONDS {
            if self.stop.wait_while_paused() {
                return false;
            }

            if let Some(keyword) = self.probe_monitor(monitor_spec, index, diagnostics).0 {
                self.log(&format!(
                    "任务「{name}」直接进程已退出，但已检测到{}「{keyword}」，判定为提权/单实例接力成功。",
                    monitor_spec.label));
                return true;
            }

            if !relay_names.is_empty() {
                let (snapshot, complete) = self.observe_process_snapshot();
                snapshot_complete = complete;
                let matching_name = relay_names.iter().find(|candidate| {
                    let bare = proc::bare_image_name(candidate);
                    !bare.is_empty() && snapshot.iter().any(|item| proc::bare_image_name(&item.name).eq_ignore_ascii_case(&bare))
                });
                if let Some(candidate) = matching_name {
                    self.log(&format!(
                        "任务「{name}」直接进程已退出，但检测到同名进程「{candidate}」在运行，判定为提权/单实例接力成功。"));
                    return true;
                }
            }

            self.stop.wait(Duration::from_millis(300));
        }

        if !snapshot_complete {
            self.log.trace("script_relay_unverified", &self.config.command_id, index, 0,
                self.stop.elapsed(started).as_millis() as u64);
        }
        false
    }

    // ---------------- 等待 / 收尾任务 ----------------

    fn run_wait_task(&self, task: &TaskSpec, index: i32, total: i32) -> RunOutcome {
        let name = task.display_name();
        let seconds = task.wait_seconds.clamp(0, 3600);

        self.log(&format!("开始执行任务：{name}（等待任务）"));
        self.log(&session_marker(&name, "START"));

        if self.config.pre_wait_done_for_order > 0
            && task.order == self.config.pre_wait_done_for_order
        {
            self.log("[等待] 本条已在通道连接前等待过，跳过重复等待。");
            self.raise_task_completed(&name, index, total, 0, "已在连接前等待", false);
            return RunOutcome::Continue;
        }

        if task.is_before_connect() {
            self.log("[等待] 配置为「连接前」，但本次未在连接前执行（不是本通道首条，或主控端未安排），按队列内等待处理。");
        }

        if seconds <= 0 {
            self.log("[等待] 时长为 0，不等待。");
            self.raise_task_completed(&name, index, total, 0, "未设置等待时长", false);
            return RunOutcome::Continue;
        }

        self.log(&format!("[等待] 等待 {seconds} 秒。"));
        self.raise_status(&format!("等待 {seconds} 秒"));

        let started = self.stop.active_time();
        // 分片等待：既让停止能立刻打断，也让耗时每秒刷一次。
        while self.stop.elapsed(started).as_secs() < seconds as u64 {
            if self.stop.wait_while_paused() {
                break;
            }
            self.raise_elapsed(self.stop.elapsed(started).as_secs() as i32);
            self.stop.wait(Duration::from_millis(POLL_MILLIS));
        }

        if self.stop.is_stopped() {
            self.log("[等待] 等待被停止请求打断。");
            self.stats.add(&self.config.command_id, &name, self.stop.elapsed(started).as_secs() as i64, "已停止", "");
            return RunOutcome::StopRequested;
        }

        let elapsed = self.stop.elapsed(started).as_secs() as i32;
        self.log(&format!("[等待] 等待结束，用时 {elapsed} 秒。"));
        self.stats.add(&self.config.command_id, &name, elapsed as i64, "等待完成", "");
        self.raise_task_completed(&name, index, total, elapsed, "等待完成", false);
        RunOutcome::Continue
    }

    fn run_finish_task(&self, task: &TaskSpec, index: i32, total: i32) -> RunOutcome {
        let name = task.display_name();
        let action = finish_mode::normalize(&task.post_task_action);

        self.log(&format!("开始执行任务：{name}（收尾任务）"));
        self.log(&session_marker(&name, "START"));
        self.log(&format!("[收尾] 本通道跑完后：{}。", finish_mode::describe(action)));

        self.state.lock().unwrap().session_finish = action;

        self.raise_task_completed(&name, index, total, 0, "已登记收尾", false);
        RunOutcome::Continue
    }

    // ---------------- 超时 ----------------

    /// 抓一张现场图：本地留一份（事后直接看），同时按 `shot` 帧回传主控
    /// （主控那边才是用户真正会去看的地方 —— 代理副本目录在 Program Files 下，没人会去翻）。
    ///
    /// 任何一步失败都只写日志：截图是锦上添花，绝不能因为它把任务结果带成异常。
    fn capture_timeout_shot(&self, task_name: &str, stage: &str) -> Option<String> {
        self.capture_task_shot(task_name, stage, "")
    }

    fn capture_task_shot(&self, task_name: &str, stage: &str, capture_id: &str) -> Option<String> {
        let label = if stage == "log_error" { "日志报错" } else { "超时" };
        let began = Instant::now();
        let report = |event: &str, value: i64| {
            self.log.trace(event, &self.config.command_id, shot::phase_code(stage), value, began.elapsed().as_millis() as u64);
        };
        let shot = match shot::capture_png(&self.shot_dir, &self.config.agent_user, task_name, stage, capture_id, &report) {
            Ok(shot) => shot,
            Err(error) => {
                self.log(&format!("{label}截图失败（{stage}）：{error}"));
                return None;
            }
        };

        self.log(&format!("{label}现场截图已保存：{}", shot.path.display()));
        let file_name = shot
            .path
            .file_name()
            .map(|name| name.to_string_lossy().to_string())
            .unwrap_or_default();

        if let Err(error) = self.tx.send(Frame::Shot {
            id: self.config.command_id.clone(),
            task_name: task_name.to_string(),
            stage: stage.to_string(),
            capture_id: capture_id.to_string(),
            mime: "image/png".to_string(),
            width: shot.width,
            height: shot.height,
            data: shot.base64(),
        }) {
            report("agent_shot_delivery_failed", error.code());
            self.log.diagnostic(&format!("{label}截图回传失败（{stage}）：{error}。"));
        }

        Some(file_name)
    }

    fn handle_timeout(&self, task: &TaskSpec, pid: u32, name: &str) -> RunOutcome {
        let action = timeout_action::normalize(&task.timeout_action);
        match action {
            timeout_action::SKIP_AND_CONTINUE => {
                self.log(&format!(
                    "任务「{name}」超时：按照配置不结束当前脚本，直接继续下一个任务。注意：这可能导致多个脚本同时运行。"));
                self.untrack(pid);
                self.raise_status("运行中");
                RunOutcome::Continue
            }
            timeout_action::STOP_ALL => {
                self.log(&format!("任务「{name}」超时：正在停止全部任务，并按统一清理顺序收尾当前任务。"));
                self.terminate_tracked_tree(pid, "超时处理");
                self.untrack(pid);
                RunOutcome::StopAll
            }
            _ => {
                self.log(&format!(
                    "任务「{name}」超时：正在按启动脚本进程 → 目标进程 → 游戏窗口/扩展进程顺序强制收尾，然后继续下一个任务。"));
                self.terminate_tracked_tree(pid, "超时处理");
                self.untrack(pid);
                self.raise_status("运行中");
                RunOutcome::Continue
            }
        }
    }

    // ---------------- 进程登记与清理 ----------------

    fn track(&self, owner: ProcessOwner, pid: u32, names: Vec<String>, task: &str) {
        crate::recovery::track(&self.config.command_id, pid, &names);
        self.state.lock().unwrap().tracked.push(TrackedProcess {
            owner,
            pid,
            names,
            poll_error: None,
            task: task.to_string(),
        });
    }

    fn untrack(&self, pid: u32) {
        // Drop 会 CloseHandle，不能留在表里等最后一并释放。
        let ended = {
            let mut state = self.state.lock().unwrap();
            state.tracked.iter().position(|item| item.pid == pid)
                .and_then(|index| state.tracked.remove(index).poll_error)
        };
        if let Some((_, observations)) = ended {
            self.log.trace("agent_proc_poll_end", &self.config.command_id, pid as i32, i64::from(observations), 0);
        }
    }

    fn poll_tracked(&self, pid: u32) -> Option<ProcessStatus> {
        let (status, first, ended) = {
            let mut state = self.state.lock().unwrap();
            let Some(tracked) = state.tracked.iter_mut().find(|item| item.pid == pid) else {
                drop(state);
                self.log.trace("agent_proc_tracking_missing", &self.config.command_id, pid as i32, 0, 0);
                return None;
            };
            let (status, failure) = tracked.owner.observe();
            let (first, ended) = update_poll_failure(&mut tracked.poll_error, failure);
            (status, first, ended)
        };
        self.record_poll_transition(pid, first, ended);
        Some(status)
    }

    fn observe_subtask(&self, process: &mut ProcessOwner, poll_error: &mut Option<(ProcessFailure, u32)>) -> ProcessStatus {
        let (status, failure) = process.observe();
        let (first, ended) = update_poll_failure(poll_error, failure);
        self.record_poll_transition(process.pid(), first, ended);
        status
    }

    fn record_poll_transition(&self, pid: u32, first: Option<ProcessFailure>, ended: Option<u32>) {
        if let Some(observations) = ended {
            let stage = if first.is_some() { "agent_proc_poll_end" } else { "agent_proc_poll_recover" };
            self.log.trace(stage, &self.config.command_id, pid as i32, i64::from(observations), 0);
        }
        if let Some(failure) = first { self.record_process_failure(failure); }
    }

    fn record_process_failure(&self, failure: proc::ProcessFailure) {
        self.log.trace(failure.event, &self.config.command_id, failure.pid as i32, i64::from(failure.code), 0);
    }

    fn verify_portable_launch_file(&self, path: &std::path::Path, event: &str, index: i32) -> bool {
        let code = match std::fs::metadata(path) {
            Ok(metadata) if metadata.is_file() => return true,
            Ok(_) => 0,
            Err(error) => error.raw_os_error().unwrap_or(-1),
        };
        self.log.trace(event, &self.config.command_id, index, i64::from(code), 0);
        false
    }

    fn observe_process_snapshot(&self) -> (Vec<SnapshotEntry>, bool) {
        let mut failures = Vec::new();
        let result = proc::snapshot_processes_with(0, &mut |failure| failures.push(failure));
        self.finish_snapshot_observation(failures, true);
        result
    }

    fn finish_snapshot_observation(&self, observed: Vec<proc::ProcessFailure>, active: bool) {
        let mut previous = self.snapshot_failures.lock().unwrap_or_else(|poison| poison.into_inner());
        previous.retain(|failure, (count, began)| {
            if observed.contains(failure) { return true; }
            let event = if active && observed.is_empty() { "agent_proc_snapshot_recover" } else { "agent_proc_snapshot_end" };
            self.log.trace(event, &self.config.command_id, 0, i64::from(*count), began.elapsed().as_millis() as u64);
            false
        });
        for failure in observed {
            let (count, _) = previous.entry(failure).or_insert_with(|| {
                self.record_process_failure(failure);
                (0, Instant::now())
            });
            *count = count.saturating_add(1);
        }
    }

    fn terminate_process_tree(&self, pid: u32) -> proc::TerminateResult {
        proc::terminate_process_tree_with(pid, &mut |failure| self.record_process_failure(failure))
    }

    /// 结束一个已登记进程的整棵树（五步终止，结论靠复查）。
    fn terminate_tracked_tree(&self, pid: u32, scope: &str) {
        self.learn_script_descendants(&[pid]);

        // 先取出句柄的地址做终止动作，再把锁放掉写日志 —— 终止要几秒，不能一直占着锁。
        let (names, detail) = {
            let state = self.state.lock().unwrap();
            match state.tracked.iter().find(|item| item.pid == pid) {
                Some(item) => {
                    let names = item.names.join(", ");
                    let result = item.owner.terminate_tree_with(&mut |failure| self.record_process_failure(failure));
                    (names, result.detail)
                }
                None => {
                    self.log.trace("agent_proc_cleanup_tracking_missing", &self.config.command_id, pid as i32, 0, 0);
                    (String::new(), "进程已不在登记表".to_string())
                }
            }
        };
        self.log(&format!("{scope}：正在终止脚本进程 PID {pid}（{names}）；{detail}"));

        // 紧接着收脚本进程派生的后代 —— 它才是"真正干活的引擎"，
        // 留到后面收等于白给了一个把游戏重新拉起来的时间窗。
        let descendants = self.state.lock().unwrap().descendants.clone();
        let mut killed = 0usize;
        for item in &descendants {
            if is_shared_host(&item.name) {
                // 它们会随宿主退出，单独结束每个要白等约 2 秒。
                continue;
            }
            let result = self.terminate_process_tree(item.pid);
            if result.ok {
                killed += 1;
            } else {
                self.log(&format!("{scope}：后代 {} 未能清干净：{}", item.display(), result.detail));
            }
        }

        if killed > 0 {
            self.log(&format!("{scope}：已清理脚本后代 {killed} 个。"));
        }
        self.state.lock().unwrap().descendants.clear();
    }

    /// 停止路径的统一收尾：脚本进程 → 后代 → 监控命中的真实镜像名 → 配置登记的清理名单。
    /// 仅停模式只处理有原始句柄的脚本。交接中断时已做过一次定向清理，不能扩大范围。
    fn cleanup_for_stop(&self) {
        let transfer = self.stop.transfer_pending();
        if transfer && self.state.lock().unwrap().transfer_cleaned { return; }
        if transfer || self.stop.is_script_only() {
            self.cleanup_script_only("仅停止脚本");
        } else {
            self.cleanup_for_tasks("停止执行");
        }
    }

    fn cleanup_script_only(&self, scope: &str) {
        let (tasks, mut tracked, previous, incomplete) = {
            let mut state = self.state.lock().unwrap();
            state.session_finish = finish_mode::KEEP;
            (state.tasks.clone(), std::mem::take(&mut state.tracked), state.script_exited, state.subtask_unconfirmed)
        };
        let (snapshot, complete) = self.observe_process_snapshot();
        let mut protected_names = collect_protected_game_names(&tasks);
        let mut protected_pids: HashSet<u32> = HashSet::new();
        for task in &tasks {
            for keyword in &task.window_keywords {
                let (win_pids, _) = monitor::window_pids_by_keyword(
                    keyword,
                    &mut |failure| self.record_process_failure(failure),
                );
                for pid in win_pids {
                    protected_pids.insert(pid);
                    if let Some(entry) = snapshot.iter().find(|item| item.pid == pid) {
                        let bare = proc::bare_image_name(&entry.name).to_lowercase();
                        if !bare.is_empty() {
                            protected_names.insert(bare);
                        }
                    }
                }
            }
        }
        for item in &snapshot {
            if protected_names.contains(&proc::bare_image_name(&item.name).to_lowercase()) {
                protected_pids.insert(item.pid);
            }
        }

        // Only process owners captured at launch (or a verified launcher handoff)
        // may be terminated. A descendant or a name match is never authority.
        let session = crate::wts::query_process_session_id(std::process::id()).ok();
        let pins = session.and_then(|sid| {
            let observed = proc::file_time_now();
            snapshot.iter().filter(|item| protected_pids.contains(&item.pid)
                && crate::wts::query_process_session_id(item.pid).ok() == Some(sid))
                .map(|p| proc::pin_process(p, sid, 0, observed, &mut |f| self.record_process_failure(f))
                    .map(|handle| (p.pid, handle)))
                .collect::<Option<Vec<_>>>()
        });
        let mut proof = if tracked.is_empty() { previous } else { Some(true) };
        for item in &mut tracked {
            let confirmed = if !complete || session.is_none() || protected_pids.contains(&item.pid) {
                None
            } else {
                item.owner.stop_owned_script(&mut |failure| self.record_process_failure(failure))
            };
            proof = match (proof, confirmed) {
                (Some(false), _) | (_, Some(false)) => Some(false),
                (Some(true), Some(true)) => Some(true),
                _ => None,
            };
        }
        if incomplete && proof == Some(true) { proof = None; }
        let (after, verified) = self.observe_process_snapshot();
        let alive = pins.and_then(|pins| {
            if !complete || !verified || pins.is_empty() { return None; }
            let count = pins.iter().filter(|(pid, _)| after.iter().any(|p| p.pid == *pid)).count();
            if count == pins.len() { Some(true) } else if count == 0 { Some(false) } else { None }
        });
        {
            let mut state = self.state.lock().unwrap();
            state.script_exited = proof;
            state.game_alive = alive;
            state.unverified_descendants = !complete || !verified || tracked.iter().any(|t|
                proc::descendants_of(t.pid, &after).iter().any(|p| !protected_pids.contains(&p.pid))) ||
                state.descendants.iter().any(|old| after.iter().any(|p| p.pid == old.pid && !protected_pids.contains(&p.pid)));
            state.tracked = tracked;
        }
        let label = |value| match value { Some(true) => "是", Some(false) => "否", None => "未确认" };
        self.log(&format!("{scope}：登记脚本已退出={}，受保护目标仍存活={}；不清理未核实的后代。", label(proof), label(alive)));
    }

    fn close_games_after_script_exit(&self, task: &TaskSpec, game_tracker: Option<&ScriptGameTracker<'_>>) {
        let names: HashSet<String> = task::split_text(&task.game_process).iter()
            .filter_map(|item| std::path::Path::new(item).file_name().and_then(std::ffi::OsStr::to_str))
            .map(|name| proc::bare_image_name(name).to_lowercase())
            .filter(|name| !name.is_empty())
            .collect();
        let scope = format!("任务「{}」退出后关闭游戏", task.display_name());
        if game_tracker.is_none() && names.is_empty() {
            self.log(&format!("{scope}：未登记游戏进程，已跳过。"));
            return;
        }
        let session = match crate::wts::query_process_session_id(std::process::id()) {
            Ok(session) => session,
            Err(code) => {
                self.record_process_failure(proc::ProcessFailure {
                    event: "agent_proc_current_session", pid: std::process::id(), code: code as i32,
                });
                self.log(&format!("{scope}：无法确认当前会话，已跳过（Win32 {code}）。"));
                return;
            }
        };

        let mut found = false;
        let (targets, mut complete) = match game_tracker {
            Some(tracker) => (tracker.targets(), !tracker.evidence_incomplete && tracker.query_failures.is_empty()),
            None => self.observe_process_snapshot(),
        };
        for item in targets {
            if self.stop.is_stopped() { return; }
            if game_tracker.is_none() && !names.contains(&proc::bare_image_name(&item.name).to_lowercase()) { continue; }
            match proc::terminate_game(&item, session, &mut |failure| self.record_process_failure(failure)) {
                Ok(false) => continue,
                Ok(true) => self.log(&format!("{scope}：已结束 {}。", item.display())),
                Err(error) => {
                    complete = false;
                    self.log(&format!("{scope}：未能确认 {} 已结束：{error}", item.display()));
                }
            }
            found = true;
        }
        if !complete {
            self.log.trace("agent_proc_game_unverified", &self.config.command_id, 0, 0, 0);
            self.log(&format!("{scope}：进程查询或退出确认未完成。"));
        } else if !found {
            let reason = if game_tracker.is_some() { "未找到本次启动的匹配进程。" }
                         else { "当前会话没有匹配的游戏进程。" };
            self.log(&format!("{scope}：{reason}"));
        }
    }

    /// 按"全部任务"的清理名单收尾（对应 C# `CleanupProcessesForTasks`）。
    ///
    /// 顺序不能换：
    ///   ① 先学后代（父子关系一动手就变了，根一死只剩孤儿记录）；
    ///   ② 结束直接脚本进程；
    ///   ③ 收它派生的后代（真正干活的引擎，晚一步它就把游戏重新拉起来）；
    ///   ④ 收本轮监控命中的真实镜像名（配置里常是中文窗口标题，按名字打不中）；
    ///   ⑤ 再按启动脚本进程 / 目标进程 / 游戏进程三段清名单。
    fn cleanup_for_tasks(&self, scope: &str) {
        let tasks: Vec<TaskSpec> = self.state.lock().unwrap().tasks.clone();

        let pids: Vec<u32> = self.state.lock().unwrap().tracked.iter().map(|item| item.pid).collect();
        for pid in pids {
            self.terminate_tracked_tree(pid, scope);
            self.untrack(pid);
        }

        // 已登记但没进程句柄的后代（中间层早退，句柄已经没有了）
        let leftovers: Vec<SnapshotEntry> = self.state.lock().unwrap().descendants.clone();
        let mut killed = 0usize;
        for item in &leftovers {
            if is_shared_host(&item.name) {
                continue;
            }
            let result = self.terminate_process_tree(item.pid);
            if result.ok {
                killed += 1;
            } else {
                self.log(&format!("{scope}：后代 {} 未能清干净：{}", item.display(), result.detail));
            }
        }
        if !leftovers.is_empty() {
            self.state.lock().unwrap().descendants.clear();
        }
        if killed > 0 {
            self.log(&format!("{scope}：已清理脚本后代 {killed} 个。"));
        }

        // 配置里常写中文窗口标题，而真实镜像名是英文 —— 监控命中时学到的名字最可靠。
        let learned: Vec<String> = self.state.lock().unwrap().learned_images.iter().cloned().collect();
        if !learned.is_empty() {
            self.log(&format!("{scope}：正在清理本轮监控到的实际进程：{}", learned.join(", ")));
            for name in &learned {
                self.terminate_process_keyword(name, scope);
            }
            // 这里是**清理节拍**，不是可取消等待：停止标志此刻一定为 true，
            // 拿它当取消信号会直接把后面的清理全跳过去（"点了停止游戏还在跑"就是这么来的）。
            std::thread::sleep(Duration::from_millis(350));
        }

        // 同一批名字只清一次：多个任务指向同一个游戏时，重复清等于白等好几个 2 秒。
        let mut killed_keys: HashSet<String> = HashSet::new();

        for task in &tasks {
            let task_name = task.display_name();
            let script_path = if task.script_path.trim().is_empty() {
                None
            } else {
                expand_path(&task.script_path)
            };

            for (stage, raw_names) in build_cleanup_plan(task, script_path.as_deref()) {
                if raw_names.is_empty() {
                    continue;
                }

                let mut stage_names: Vec<String> = Vec::new();
                for raw in &raw_names {
                    for candidate in process_name_candidates(raw) {
                        if !stage_names.iter().any(|known| known.eq_ignore_ascii_case(&candidate)) {
                            stage_names.push(candidate);
                        }
                    }
                }
                if stage_names.is_empty() {
                    continue;
                }

                self.log(&format!("{scope}：任务「{task_name}」正在清理{stage}：{}",
                    stage_names.join(", ")));

                for raw in &raw_names {
                    let key = raw.trim().to_string();
                    if key.is_empty() || !killed_keys.insert(key.to_lowercase()) {
                        continue;
                    }
                    self.terminate_process_keyword(&key, scope);
                }

                std::thread::sleep(Duration::from_millis(350));
            }

            for keyword in &task.window_keywords {
                self.terminate_by_window_keyword(keyword, scope);
            }
        }

        self.report_cleanup(&tasks, scope);
    }

    /// 按镜像名结束整棵树（可带 `.exe`，也可写路径），并复查。
    fn terminate_process_keyword(&self, keyword: &str, scope: &str) {
        let candidates = process_name_candidates(keyword);
        let names: Vec<String> = candidates.iter().map(|value| proc::bare_image_name(value))
            .filter(|value| !value.is_empty()).collect();
        if names.is_empty() { return; }
        let (snapshot, complete) = self.observe_process_snapshot();
        let mut seen = HashSet::new();
        let mut targets = Vec::new();
        for name in names {
            for item in &snapshot {
                if proc::bare_image_name(&item.name).eq_ignore_ascii_case(&name) && seen.insert(item.pid) {
                    targets.push(item.pid);
                }
            }
        }
        if !complete {
            self.log.trace("agent_proc_cleanup_scan_incomplete", &self.config.command_id, 0, targets.len() as i64, 0);
            self.log(&format!("{scope}：进程枚举未完成，已找到 {} 个匹配目标。", targets.len()));
        }

        for pid in targets {
            let result = self.terminate_process_tree(pid);
            if result.ok {
                self.log(&format!("{scope}：已结束「{keyword}」（PID {pid}）：{}", result.detail));
            } else {
                self.log(&format!("{scope}：结束「{keyword}」（PID {pid}）未成功：{}", result.detail));
            }
        }
    }

    /// 按窗口标题找 PID 再结束整棵树：配置里的「原神」这种中文标题只能走这条路。
    fn terminate_by_window_keyword(&self, keyword: &str, scope: &str) {
        let (pids, complete) = monitor::window_pids_by_keyword(keyword, &mut |failure| self.record_process_failure(failure));
        if !complete { self.log(&format!("{scope}：窗口查询未完成，仅清理已确认的目标。")); }
        if pids.is_empty() {
            return;
        }

        for pid in pids {
            let result = self.terminate_process_tree(pid);
            if result.ok {
                self.log(&format!("{scope}：已结束窗口「{keyword}」所属进程（PID {pid}）。"));
            } else {
                self.log(&format!("{scope}：结束窗口「{keyword}」（PID {pid}）未成功：{}", result.detail));
            }
        }
    }

    /// 清理后复查：把"到底关掉没有"明确写进日志。
    ///
    /// 为什么必要：`taskkill` 对被内核级反作弊保护的游戏会失败，而失败与成功在旧日志里
    /// 长得一模一样（都只有"正在结束"）。用户只能对着还在跑的游戏猜是没杀掉还是画面没刷新。
    fn report_cleanup(&self, tasks: &[TaskSpec], scope: &str) {
        let mut names: Vec<String> = Vec::new();
        for task in tasks {
            let script_path = if task.script_path.trim().is_empty() {
                None
            } else {
                expand_path(&task.script_path)
            };
            for (_, raw_names) in build_cleanup_plan(task, script_path.as_deref()) {
                for raw in raw_names {
                    for candidate in process_name_candidates(&raw) {
                        let bare = proc::bare_image_name(&candidate);
                        if !bare.is_empty() && !names.iter().any(|known| known.eq_ignore_ascii_case(&bare)) {
                            names.push(bare);
                        }
                    }
                }
            }
        }

        if names.is_empty() {
            // 名单为空时不能报"已确认"：复查用的是同一份名单，名单空 → 什么都查不到。
            self.log(&format!("{scope}：本轮没有登记任何要清理的进程名，跳过复查（不代表游戏已关闭）。"));
            return;
        }

        let (snapshot, complete) = self.observe_process_snapshot();
        let leftovers: Vec<String> = names
            .into_iter()
            .filter(|name| snapshot.iter().any(|item| proc::bare_image_name(&item.name).eq_ignore_ascii_case(name)))
            .collect();
        let mut residual_pids = HashSet::new();
        for item in &snapshot {
            if leftovers.iter().any(|name| proc::bare_image_name(&item.name).eq_ignore_ascii_case(name)) && residual_pids.insert(item.pid) {
                self.log.trace("agent_proc_cleanup_residual", &self.config.command_id, item.pid as i32, 0, 0);
            }
        }
        if !complete {
            self.log.trace("agent_proc_cleanup_unverified", &self.config.command_id, 0, residual_pids.len() as i64, 0);
        }

        if leftovers.is_empty() {
            if complete {
                self.log(&format!("{scope}：复查完成，登记名单里的进程都已结束。"));
            } else {
                self.log(&format!("{scope}：进程快照不完整，无法确认登记名单里的进程都已结束。"));
            }
        } else {
            self.log(&format!(
                "{scope}：复查发现仍有进程在运行：{}。可能被反作弊保护，或需要管理员权限才能结束。",
                leftovers.join(", ")));
        }
    }

    /// 增量登记脚本后代。中间层（启动器）拉起游戏后自己就退了，
    /// 等按停止时它早不在进程表里，所以必须在执行期间反复爬。
    fn learn_script_descendants(&self, extra_roots: &[u32]) {
        let (snapshot, _) = self.observe_process_snapshot();
        if snapshot.is_empty() {
            return;
        }

        let mut roots: Vec<u32> = extra_roots.to_vec();
        {
            let state = self.state.lock().unwrap();
            roots.extend(state.tracked.iter().map(|item| item.pid));
            roots.extend(state.descendants.iter().map(|item| item.pid));
        }
        roots.sort_unstable();
        roots.dedup();

        let mut known: HashSet<u32> = {
            let state = self.state.lock().unwrap();
            state.descendants.iter().map(|item| item.pid).collect()
        };
        known.extend(roots.iter().copied());

        let mut fresh: Vec<SnapshotEntry> = Vec::new();
        for root in &roots {
            for item in proc::descendants_of(*root, &snapshot) {
                if known.insert(item.pid) {
                    fresh.push(item);
                }
            }
        }

        if fresh.is_empty() {
            return;
        }

        let names: Vec<String> = fresh.iter().map(|item| item.display()).collect();
        self.state.lock().unwrap().descendants.extend(fresh);
        self.log(&format!("已登记脚本后代 {} 个：{}", names.len(), names.join("、")));
    }

    /// 监控命中时目标真的起来了，此刻它的真实镜像名可查 —— 记下来，停止时按它清理。
    ///
    /// 只有窗口关键词才有反查入口（靠窗口标题找 PID 必须先有标题片段）；
    /// 配置里常写「原神」这种中文标题，而真实镜像名是 `YuanShen`，按名字杀注定打不中。
    fn learn_monitor_image_names(&self, task: &TaskSpec) {
        if task.window_keywords.is_empty() {
            return;
        }

        let (snapshot, _) = self.observe_process_snapshot();
        let mut learned: Vec<String> = Vec::new();

        for keyword in &task.window_keywords {
            for pid in monitor::window_pids_by_keyword(keyword, &mut |failure| self.record_process_failure(failure)).0 {
                let Some(item) = snapshot.iter().find(|item| item.pid == pid) else { continue };
                let bare = proc::bare_image_name(&item.name);
                if bare.is_empty() || learned.iter().any(|known| known.eq_ignore_ascii_case(&bare)) {
                    continue;
                }
                learned.push(bare);
            }
        }

        if learned.is_empty() {
            return;
        }

        {
            let mut state = self.state.lock().unwrap();
            state.learned_images.extend(learned.iter().cloned());
        }
        self.log(&format!("已记下监控命中的真实进程名：{} —— 停止时按它清理与复查，不再依赖窗口标题。",
            learned.join("、")));
    }

    // ---------------- 候选进程 ----------------

    /// 只记录、不写配置：这些名字会被拿去填「游戏进程」，而那一栏是按名全局匹配杀进程的。
    fn record_candidates(&self, task: &TaskSpec, before: &HashSet<u32>) {
        if before.is_empty() {
            // 开工前拍不到快照（系统受限），此时"差集"就是全量进程表 —— 宁可没有候选。
            return;
        }

        let (after, _) = self.observe_process_snapshot();
        if after.is_empty() {
            return;
        }

        let mut excluded: HashSet<u32> = {
            let state = self.state.lock().unwrap();
            let mut set: HashSet<u32> = state.tracked.iter().map(|item| item.pid).collect();
            set.extend(state.descendants.iter().map(|item| item.pid));
            set
        };

        let tool_names: HashSet<String> = process_names_for(task, task.script_path.trim())
            .into_iter()
            .map(|name| proc::bare_image_name(&name).to_lowercase())
            .collect();

        let mut picked: Vec<SnapshotEntry> = Vec::new();
        let mut seen: HashSet<String> = HashSet::new();
        for item in after {
            if item.pid == 0 || before.contains(&item.pid) || excluded.contains(&item.pid) {
                continue;
            }

            let bare = proc::bare_image_name(&item.name);
            let lower = bare.to_lowercase();
            if bare.is_empty()
                || is_blocked_candidate(&lower)
                || tool_names.contains(&lower)
                || !seen.insert(lower)
            {
                continue;
            }

            picked.push(item);
            if picked.len() >= CANDIDATE_LIMIT {
                break;
            }
        }

        excluded.clear();
        if picked.is_empty() {
            return;
        }

        let names: Vec<String> = picked.iter().map(|item| item.name.clone()).collect();
        let task_name = task.display_name();
        {
            let mut state = self.state.lock().unwrap();
            for item in picked {
                state.candidates.push((task_name.clone(), item));
            }
        }

        self.log(&format!("本次运行新出现 {} 个进程，可作为「游戏进程」候选：{}",
            names.len(), names.join("、")));
    }

    // ---------------- 自动回车 ----------------

    /// 启动确认框出现后按一次回车。
    ///
    /// 用可取消等待代替 sleep：用户点停止时这条定时任务不该还赖在原处，
    /// 更不该在停止之后往别人的窗口里送一个回车。
    fn schedule_press_enter(&self, delay_seconds: i32, task_name: &str, cancel:Arc<AtomicBool>, gate:Arc<Mutex<()>>) {
        let stop = Arc::clone(&self.stop);
        let log = Arc::clone(&self.log);
        let task_name = task_name.to_string();

        let worker = std::thread::Builder::new().name("task-delayed-enter".into()).spawn(move || {
            let deadline = stop.active_time() + Duration::from_secs(delay_seconds.max(0) as u64);
            loop {
                if stop.wait_for_subtask(&cancel) { return; }
                let left = deadline.saturating_duration_since(stop.active_time());
                if left.is_zero() { break; }
                if stop.wait(left.min(Duration::from_millis(POLL_MILLIS))) { return; }
            }
            let _gate=gate.lock().unwrap();
            if cancel.load(Ordering::Acquire)||stop.is_stopped(){return;}
            press_enter();
            log.line(&format!("任务「{task_name}」已按配置在 {delay_seconds} 秒后发送一次回车。"));
        });
        if let Err(error) = worker {
            self.log.trace("agent_delayed_enter_start", &self.config.command_id, 0,
                error.raw_os_error().map_or(-1, i64::from), 0);
        }
    }
}

// ---------------- 辅助 ----------------

fn machine_name() -> String {
    std::env::var("COMPUTERNAME").unwrap_or_default()
}

/// 公共宿主：它们随宿主进程一起退出，逐个 `taskkill` 每个要白等约 2 秒。
pub(crate) fn is_shared_host(image_name: &str) -> bool {
    const HOSTS: &[&str] = &[
        "conhost", "msedgewebview2", "werfault", "runtimebroker",
        "dllhost", "taskhostw", "sihost", "ctfmon",
        "textinputhost", "applicationframehost", "searchapp",
        "startmenuexperiencehost", "shellexperiencehost",
        "backgroundtaskhost", "wmiprvse", "dwm",
    ];
    let bare = proc::bare_image_name(image_name);
    HOSTS.iter().any(|name| name.eq_ignore_ascii_case(&bare))
}

fn session_marker(task_name: &str, marker: &str) -> String {
    format!("===== SESSION {} : {task_name} =====", marker.trim().to_uppercase())
}

fn push_event(
    state: &mut ExecState,
    kind: &str,
    message: &str,
    task_name: &str,
    index: i32,
    total: i32,
    elapsed_seconds: i32,
    abnormal: bool,
) {
    let seq = state.status.events.last().map(|event| event.seq + 1).unwrap_or(1);
    state.status.events.push(TaskEvent {
        seq,
        kind: kind.to_string(),
        time: time::now_hhmmss(),
        task_name: task_name.to_string(),
        message: message.to_string(),
        index,
        total,
        elapsed_seconds,
        is_abnormal: abnormal,
        script_exited: if matches!(kind, "task_done" | "finished" | "handoff") { state.script_exited } else { None },
        game_alive: if matches!(kind, "task_done" | "finished" | "handoff") { state.game_alive } else { None },
        exit_code: if matches!(kind, "task_done" | "handoff") { state.exit_code } else { None },
        observed_at_ms: Some(crate::desktop::now_ms()),
    });

    if state.status.events.len() > EVENT_LIMIT {
        let overflow = state.status.events.len() - EVENT_LIMIT;
        state.status.events.drain(0..overflow);
    }
}

/// 展开 `%VAR%`（任务配置里的脚本路径常这么写）。
fn expand_path(text: &str) -> Option<String> {
    let trimmed = text.trim();
    if trimmed.is_empty() {
        return None;
    }

    let mut result = String::with_capacity(trimmed.len());
    let mut rest = trimmed;
    while let Some(start) = rest.find('%') {
        result.push_str(&rest[..start]);
        let after = &rest[start + 1..];
        match after.find('%') {
            Some(end) => {
                let name = &after[..end];
                if name.is_empty() {
                    result.push('%');
                    rest = &after[0..];
                    continue;
                }
                match std::env::var(name) {
                    Ok(value) => result.push_str(&value),
                    // 变量不存在就原样保留，与 .NET 的 ExpandEnvironmentVariables 一致。
                    Err(_) => {
                        result.push('%');
                        result.push_str(name);
                        result.push('%');
                    }
                }
                rest = &after[end + 1..];
            }
            None => {
                result.push('%');
                rest = after;
            }
        }
    }
    result.push_str(rest);

    Some(result)
}

/// 脚本 → (可执行文件, 参数)。
///
/// `.bat` / `.cmd` 必须经 `cmd /d /s /c`，`.py` 走 `python`：直接 CreateProcess 一个
/// 批处理会以 ERROR_BAD_EXE_FORMAT 失败，而错误信息完全看不出是"该用 cmd 起"。
fn start_subtask(step: &task::SubtaskSpec, log: &Arc<AgentLog>, replay_id: Option<&str>,job:Option<&proc::StallJob>,identity:Option<(u32,u64,u64)>,
    report: &mut impl FnMut(&'static str, i32))
    -> Result<(ProcessOwner, Option<crate::gui_replay::ErrorCapture>), String> {
    if step.kind == "script" {
        let path = expand_path(&step.script_path).ok_or_else(|| {
            report("script_start_path_unset", 0);
            "找不到子任务脚本".to_string()
        })?;
        let metadata = std::fs::metadata(&path).map_err(|error| {
            report("script_start_path_stat_failed", error.raw_os_error().unwrap_or(-1));
            if error.kind() == std::io::ErrorKind::NotFound { "找不到子任务脚本" } else { "无法访问子任务脚本" }.to_string()
        })?;
        if !metadata.is_file() {
            report("script_start_path_not_file", 0);
            return Err("找不到子任务脚本".to_string());
        }
        let (file, args) = build_command(&path, !step.args.is_empty(), &step.args)?;
        let dir = std::path::Path::new(&path).parent().and_then(|p| p.to_str()).unwrap_or("");
        return proc::start_scoped_process(&file, &args, dir, job,report).map(|owner| (owner, None)).map_err(|e| e.to_string());
    }
    if !matches!(step.locator.as_str(), "annotated" | "template" | "uia") {
        return Err("不支持的子任务类型或定位方式".to_string());
    }
    let id = replay_id.ok_or_else(|| "不支持的子任务类型".to_string())?;
    let exe = std::env::current_exe().map_err(|e| e.to_string())?;
    let dir = exe.parent().ok_or_else(|| "无法解析代理目录".to_string())?.join("gui");
    let script = dir.join("GuiReplay.ps1");
    if !script.is_file() { return Err("未安装 GUI 回放组件".to_string()); }
    let profile = expand_path(&step.profile_path).filter(|p| std::path::Path::new(p).is_file())
        .ok_or_else(|| "找不到 GUI 定位配置".to_string())?;
    use std::os::windows::process::CommandExt;
    let system = std::env::var_os("SystemRoot").ok_or_else(|| "无法定位系统目录".to_string())?;
    let powershell = PathBuf::from(system).join(r"System32\WindowsPowerShell\v1.0\powershell.exe");

    // ⚠️ `-ExecutionPolicy Bypass` 不能省：Windows 客户端默认 LocalMachine=Restricted，
    // 只有账户在 HKCU 里被改成 RemoteSigned 才跑得动脚本。通道里的目标账户通常没有这条
    // 覆盖 → powershell 直接拒绝执行 `-File GuiReplay.ps1`，子任务只剩「退出码 1」，
    // 而脚本**一行都没运行**（连日志都写不出来）。2026-12-02 现场就是这么翻车的。
    let mut command=std::process::Command::new(powershell);
    command.args(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-OutputFormat", "Text", "-File"])
        .arg(script).args(["-Mode", &step.locator, "-InputFile", &profile])
        .env("YOMORI_GUI_REPLAY_ID", id)
        .current_dir(dir).creation_flags(0x08000000).stderr(std::process::Stdio::piped());
    if step.workspace_replay_digest.is_some() {
        let (pid, start, host) = identity.ok_or("无法核实回放父程序创建时间")?;
        if profile != step.profile_path || !job.is_some_and(|j| j.contains(pid)) { return Err("回放目标已改变".into()); }
        command.arg("-WorkspaceProcess").arg(pid.to_string()).arg("-WorkspaceStarted").arg(start.to_string())
            .arg("-WorkspaceHost").arg(std::process::id().to_string()).arg("-WorkspaceHostStarted").arg(host.to_string());
    }
    let mut child=if let Some(job)=job{job.spawn(&mut command,0x08000000)}else{command.spawn()}
        .map_err(|error| {
            log.trace("agent_gui_replay_start_failed", id, 0, i64::from(error.raw_os_error().unwrap_or(-1)), 0);
            error.to_string()
        })?;
    let pid = child.id();
    log.trace("agent_gui_replay_started", id, pid as i32, 0, 0);
    let capture = match child.stderr.take() {
        Some(stderr) => match crate::gui_replay::ErrorCapture::start(stderr, Arc::clone(log), id.to_string(), pid) {
            Ok(capture) => Some(capture),
            Err(error) => {
                log.trace("agent_gui_stderr_reader_start", id, pid as i32, i64::from(error.raw_os_error().unwrap_or(-1)), 0);
                None
            }
        },
        None => {
            log.trace("agent_gui_stderr_unavailable", id, pid as i32, 0, 0);
            None
        }
    };
    Ok((ProcessOwner::Child(child), capture))
}

fn build_command(script_path: &str, use_args: bool, args: &str) -> Result<(String, String), String> {
    let arg_text = if use_args { args.trim() } else { "" };
    let extension = std::path::Path::new(script_path)
        .extension()
        .map(|value| value.to_string_lossy().to_lowercase())
        .unwrap_or_default();

    let extra = split_arguments(arg_text);

    match extension.as_str() {
        "bat" | "cmd" => {
            let tail = quote_join(&extra);
            let payload = if tail.is_empty() { format!("\"{script_path}\"") }
                else { format!("\"{script_path}\" {tail}") };
            Ok(("cmd.exe".to_string(), format!("/d /s /c \"{payload}\"")))
        }
        "py" => {
            let python = std::env::var("AUTO_DAILY_PYTHON").unwrap_or_else(|_| "python".to_string());
            let mut parts = vec![script_path.to_string()];
            parts.extend(extra);
            Ok((python, quote_join(&parts)))
        }
        _ => Ok((script_path.to_string(), quote_join(&extra))),
    }
}

fn quote_join(parts: &[String]) -> String {
    parts
        .iter()
        .map(|part| {
            if part.is_empty() {
                "\"\"".to_string()
            } else if part.contains(' ') || part.contains('\t') || part.contains('"') {
                format!("\"{}\"", part.replace('"', "\\\""))
            } else {
                part.clone()
            }
        })
        .collect::<Vec<String>>()
        .join(" ")
}

/// 参数切分：与 `CommandLine.Split` 同口径（Windows 风格，保留引号内空格）。
fn split_arguments(text: &str) -> Vec<String> {
    let mut result = Vec::new();
    let mut current = String::new();
    let mut quoted = false;
    for ch in text.chars() {
        match ch {
            '"' => quoted = !quoted,
            c if c.is_whitespace() && !quoted => {
                if !current.is_empty() {
                    result.push(std::mem::take(&mut current));
                }
            }
            c => current.push(c),
        }
    }
    if !current.is_empty() {
        result.push(current);
    }
    result
}

/// 任务要按名字清理时用哪些镜像名。
fn process_names_for(task: &TaskSpec, script_path: &str) -> Vec<String> {
    let mut names: Vec<String> = Vec::new();
    for (_, items) in build_cleanup_plan(task, if script_path.trim().is_empty() { None } else { Some(script_path) }) {
        for item in items {
            for candidate in process_name_candidates(&item) {
                let bare = proc::bare_image_name(&candidate);
                if !bare.is_empty() && !names.iter().any(|known| known.eq_ignore_ascii_case(&bare)) {
                    names.push(bare);
                }
            }
        }
    }
    names
}

fn collect_protected_game_names(tasks: &[TaskSpec]) -> HashSet<String> {
    let mut names = HashSet::new();
    for task in tasks {
        for item in task::split_text(&task.game_process) {
            let trimmed = item.trim();
            if trimmed.is_empty() {
                continue;
            }
            let file_name = std::path::Path::new(trimmed)
                .file_name()
                .and_then(std::ffi::OsStr::to_str)
                .unwrap_or(trimmed);
            let bare = proc::bare_image_name(file_name).to_lowercase();
            if !bare.is_empty() {
                names.insert(bare);
            }
        }
        for item in &task.window_keywords {
            let trimmed = item.trim();
            if trimmed.to_ascii_lowercase().ends_with(".exe") {
                let file_name = std::path::Path::new(trimmed)
                    .file_name()
                    .and_then(std::ffi::OsStr::to_str)
                    .unwrap_or(trimmed);
                let bare = proc::bare_image_name(file_name).to_lowercase();
                if !bare.is_empty() {
                    names.insert(bare);
                }
            }
        }
    }
    names
}

/// 清理名单，分三段（对应 C# `BuildCleanupPlan`）。顺序即清理顺序。
fn build_cleanup_plan(task: &TaskSpec, script_path: Option<&str>) -> Vec<(&'static str, Vec<String>)> {
    let mut launcher: Vec<String> = Vec::new();
    let mut main: Vec<String> = Vec::new();
    let mut game: Vec<String> = Vec::new();

    let push = |list: &mut Vec<String>, value: &str| {
        let text = value.trim();
        if text.is_empty() {
            return;
        }
        if !list.iter().any(|known| known.eq_ignore_ascii_case(text)) {
            list.push(text.to_string());
        }
    };

    if let Some(path) = script_path {
        if path.to_lowercase().ends_with(".exe") {
            if let Some(name) = std::path::Path::new(path).file_name() {
                push(&mut launcher, &name.to_string_lossy());
            }
        }
    }

    // 任务名本身也纳入「启动脚本进程」：漏网事故里活下来、并把游戏重新拉起来的那个进程
    // （`March7th Assistant.exe`），名字与**任务名**一致，却既不是 script_path 的文件名、
    // 也不在 wait_process_name 里 —— 不加这条，清理和复查两边都看不见它。
    if looks_like_image_name(&task.name) {
        push(&mut launcher, &task.name);
    }

    // 三栏都按分号展开：一个游戏往往要连同平台进程 / 崩溃处理器一起收尾。
    for item in crate::task::split_text(&task.launcher_process) {
        if !item.trim().is_empty() {
            push(&mut launcher, &item);
        }
    }

    push(&mut main, &task.wait_process_name);
    for item in crate::task::split_text(&task.main_process) {
        if !item.trim().is_empty() {
            push(&mut main, &item);
        }
    }
    for item in &task.process_keywords {
        push(&mut main, item);
    }

    for item in crate::task::split_text(&task.game_process) {
        if !item.trim().is_empty() {
            push(&mut game, &item);
        }
    }
    for item in &task.window_keywords {
        if item.trim().to_lowercase().ends_with(".exe") {
            push(&mut game, item);
        }
    }

    let mut plan: Vec<(&'static str, Vec<String>)> = Vec::new();
    if !launcher.is_empty() {
        plan.push(("启动脚本进程", launcher));
    }
    if !main.is_empty() {
        plan.push(("目标进程", main));
    }
    if !game.is_empty() {
        plan.push(("游戏/扩展进程", game));
    }
    plan
}

/// 一个名字能展开成哪些镜像名：`a.exe` → `a.exe`；`a` → `a`、`a.exe`。
fn process_name_candidates(raw: &str) -> Vec<String> {
    let text = raw.trim();
    if text.is_empty() {
        return Vec::new();
    }

    let name = text
        .rsplit(['\\', '/'])
        .next()
        .unwrap_or(text)
        .trim()
        .to_string();
    if name.is_empty() {
        return Vec::new();
    }

    let mut result = vec![name.clone()];
    if !name.to_lowercase().ends_with(".exe") {
        result.push(format!("{name}.exe"));
    }
    result
}

/// 任务名要拿去**按名字**清理时，先确认它"像个镜像名"。
///
/// 判定从宽（`.exe` 结尾、或单个不含路径的词）：任务名在本工程里绝大多数就是 exe 名，
/// 而漏掉它的代价是"子进程漏网"。
fn looks_like_image_name(value: &str) -> bool {
    let text = value.trim();
    if text.is_empty() || text.len() > 128 {
        return false;
    }
    if text.to_lowercase().ends_with(".exe") {
        return true;
    }
    !text.contains('/') && !text.contains('\\') && !text.contains(' ')
}

/// 出现在候选里只会误导用户的进程名：系统/公共宿主、以及本程序自己。
fn is_blocked_candidate(bare_lower: &str) -> bool {
    const BLOCKLIST: &[&str] = &[
        // 内核 / 会话宿主
        "system", "idle", "smss", "csrss", "wininit", "winlogon",
        "services", "lsass", "svchost", "fontdrvhost", "dwm",
        // 桌面外壳与交互宿主
        "explorer", "sihost", "ctfmon", "conhost", "dllhost",
        "runtimebroker", "taskhostw", "searchapp", "startmenuexperiencehost",
        "shellexperiencehost", "backgroundtaskhost", "applicationframehost",
        "textinputhost", "werfault", "wmiprvse", "taskmgr",
        // 本程序自己
        "yomori", "yomori.agent", "msedgewebview2",
        // 运行时与脚本宿主
        "cmd", "powershell", "pwsh", "python", "pythonw", "uv",
        "node", "java", "javaw", "dotnet",
        // 系统服务
        "rtkauduservice64", "searchprotocolhost", "searchfilterhost",
        "searchindexer", "sppsvc", "spoolsv", "audiodg",
        "msmpeng", "securityhealthservice", "securityhealthsystray",
        "smartscreen", "wudfhost", "useroobebroker", "dcomlaunch",
        "igfxem", "nvcontainer", "nvngx_update", "nvsphelper64",
        // 游戏栏与浏览器
        "gamebar", "gamebarftserver", "gamebarpresencewriter",
        "xboxgamebarwidgets", "msedge", "chrome", "firefox",
        // 本程序自己起的检测进程
        "tasklist",
    ];
    BLOCKLIST.iter().any(|name| name.eq_ignore_ascii_case(bare_lower))
}

#[link(name = "user32")]
unsafe extern "system" {
    fn keybd_event(key: u8, scan: u8, flags: u32, extra: usize);
}

const VK_RETURN: u8 = 0x0D;
const KEYEVENTF_KEYUP: u32 = 0x0002;

fn press_enter() {
    unsafe {
        keybd_event(VK_RETURN, 0, 0, 0);
        keybd_event(VK_RETURN, 0, KEYEVENTF_KEYUP, 0);
    }
}

fn schedule_shutdown(delay_seconds: i32, log: Arc<AgentLog>, command_id: String) -> std::io::Result<()> {
    use std::os::windows::process::CommandExt;
    const CREATE_NO_WINDOW: u32 = 0x08000000;
    let delay = delay_seconds.max(1);
    log.trace("agent_shutdown_request", &command_id, 0, i64::from(delay), 0);
    // Issue the request before returning to the session runner, which may log off the agent.
    let mut child = std::process::Command::new("shutdown")
        .args(["/s", "/t", &delay.to_string()])
        .creation_flags(CREATE_NO_WINDOW)
        .spawn().inspect_err(|error| {
            log.trace("agent_shutdown_spawn", &command_id, 0, error.raw_os_error().map_or(-1, i64::from), 0);
        })?;
    let monitor_log = Arc::clone(&log);
    let monitor_command = command_id.clone();
    let monitor = std::thread::Builder::new().name("shutdown-result".to_string()).spawn(move || {
        match child.wait() {
            Ok(status) if !status.success() => monitor_log.trace("agent_shutdown_failed", &monitor_command, 0, status.code().unwrap_or(-1) as i64, 0),
            Err(error) => {
                monitor_log.trace("agent_shutdown_wait", &monitor_command, 0, error.raw_os_error().map_or(-1, i64::from), 0);
                monitor_log.diagnostic(&format!("读取自动关机退出结果失败：kind={:?} os={:?}", error.kind(), error.raw_os_error()));
            }
            Ok(_) => monitor_log.trace("agent_shutdown_accepted", &monitor_command, 0, i64::from(delay), 0),
        }
    });
    if let Err(error) = monitor {
        log.trace("agent_shutdown_worker", &command_id, 0, error.raw_os_error().map_or(-1, i64::from), 0);
        log.diagnostic(&format!("关机命令已启动，无法创建结果监控线程：kind={:?} os={:?}", error.kind(), error.raw_os_error()));
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pause_receipts_are_monotonic_and_stop_wins() {
        let flag = StopFlag::new();
        assert_eq!(flag.pause_status(), Some((false, 0)));
        assert!(!flag.set_paused(true, Some(2)));
        assert!(flag.set_paused(true, Some(1)));
        let frozen = flag.active_time();
        assert!(!flag.set_paused(false, Some(1)));
        assert!(!flag.set_paused(true, Some(2)));
        assert_eq!(flag.active_time(), frozen);
        assert_eq!(flag.pause_status(), Some((true, 1)));
        assert!(flag.set_paused(false, Some(2)));
        assert!(!flag.set_paused(true, Some(1)));
        assert!(flag.set_paused(true, None)); // Legacy controller.
        assert_eq!(flag.pause_status(), Some((true, 3)));
        flag.request_with(false, true);
        assert!(flag.wait_while_paused());
        assert!(!flag.set_paused(false, Some(4)));
        assert_eq!(flag.pause_status(), None);
        assert!(flag.is_script_only());
        flag.request(true);
        assert!(!flag.is_script_only());
    }

    #[test]
    fn log_pump_flushes_once_when_runner_releases_its_sender() {
        let (owner, stopping) = mpsc::channel();
        drop(owner);
        let mut polls = 0;
        pump_until_stopped(stopping, || { polls += 1; true });
        assert_eq!(polls, 1);
    }

    #[test]
    fn log_pump_keeps_independent_failure_counts_until_complete_checks() {
        let denied = TailFailure { stage: "log-file-metadata", code: 5 };
        let locked = TailFailure { stage: "open-log-file", code: 32 };
        let changed = TailFailure { stage: "open-log-file", code: 5 };
        let started = Instant::now();
        let mut failures = TailReadFailures::default();
        let mut events = Vec::new();
        {
            let mut record = |state, failure, count, duration: Duration| {
                events.push((state, failure, count, duration.as_secs()));
            };
            failures.observe(&[(denied, 1), (locked, 2)].into(), true, started, &mut record);
            failures.observe(&[(locked, 1)].into(), false, started + Duration::from_secs(1), &mut record);
            failures.observe(&[(locked, 2)].into(), true, started + Duration::from_secs(61), &mut record);
            failures.observe(&[(changed, 1)].into(), true, started + Duration::from_secs(62), &mut record);
            failures.finish(started + Duration::from_secs(63), record);
        }
        assert_eq!(events, [
            ("first", denied, 1, 0),
            ("first", locked, 2, 0),
            ("cleared", denied, 1, 61),
            ("repeated", locked, 5, 61),
            ("cleared", locked, 5, 62),
            ("first", changed, 1, 0),
            ("ended", changed, 1, 1),
        ]);
    }

    #[test]
    fn process_poll_aggregates_repeated_codes_and_ends_each_failure_run() {
        let wait = ProcessFailure { event: "agent_proc_wait_status_failed", pid: 55, code: 6 };
        let denied = ProcessFailure { event: "agent_proc_read_exit_code_failed", pid: 55, code: 5 };
        let mut active = None;
        assert_eq!(update_poll_failure(&mut active, Some(wait)), (Some(wait), None));
        assert_eq!(update_poll_failure(&mut active, Some(wait)), (None, None));
        assert_eq!(update_poll_failure(&mut active, Some(denied)), (Some(denied), Some(2)));
        assert_eq!(update_poll_failure(&mut active, None), (None, Some(1)));
        assert_eq!(update_poll_failure(&mut active, Some(wait)), (Some(wait), None));
    }

    #[test]
    fn log_pump_exits_after_unrecoverable_state_failure() {
        let (owner, stopping) = mpsc::channel();
        let (poll_done, finished) = mpsc::channel();
        let worker = std::thread::spawn(move || {
            let mut polls = 0;
            pump_until_stopped(stopping, || { polls += 1; false });
            poll_done.send(polls).unwrap();
        });
        let result = finished.recv_timeout(Duration::from_secs(5));
        drop(owner);
        worker.join().unwrap();
        assert_eq!(result, Ok(1));
    }

    #[test]
    fn stop_flag_wakes_waiter_immediately() {
        let flag = StopFlag::new();
        let started = Instant::now();
        let stopped = flag.wait(Duration::from_secs(5));
        assert!(!stopped, "没人请求停止时不该返回 true");
        assert!(started.elapsed() >= Duration::from_secs(4), "等待被提前打断");

        let flag = StopFlag::new();
        let clone = Arc::clone(&flag);
        let started = Instant::now();
        std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(100));
            clone.request(false);
        });
        assert!(flag.wait(Duration::from_secs(5)), "停止后必须立刻返回");
        assert!(started.elapsed() < Duration::from_secs(2), "响应太慢");
        assert!(!flag.is_emergency());
    }

    #[test]
    fn emergency_is_sticky() {
        let flag = StopFlag::new();
        flag.request(true);
        assert!(flag.is_stopped());
        assert!(flag.is_emergency());
    }

    #[test]
    fn script_only_stop_tracks_mode_and_escalates_on_full_stop() {
        let flag = StopFlag::new();
        assert!(!flag.is_script_only());
        flag.request_with(false, true);
        assert!(flag.is_stopped());
        assert!(!flag.is_emergency());
        assert!(flag.is_script_only());

        // Subsequent full or emergency stop escalates out of script-only mode.
        flag.request_with(false, false);
        assert!(!flag.is_script_only());

        let emergency = StopFlag::new();
        emergency.request_with(true, true);
        assert!(emergency.is_stopped());
        assert!(emergency.is_emergency());
        assert!(!emergency.is_script_only());
    }

    #[test]
    fn collect_protected_game_names_extracts_game_and_exe_window_keywords() {
        let tasks = crate::task::parse_tasks(&[serde_json::json!({
            "name": "OneDragon",
            "game_process": "C:\\Games\\ZenlessZoneZero.exe; StarRail.exe",
            "window_keywords": ["绝区零", "Client-Win64-Shipping.exe"]
        })]).unwrap();
        let protected = collect_protected_game_names(&tasks);
        assert!(protected.contains("zenlesszonezero"));
        assert!(protected.contains("starrail"));
        assert!(protected.contains("client-win64-shipping"));
        assert!(!protected.contains("绝区零"));
    }

    #[test]
    fn build_command_routes_by_extension() {
        // /s 消费最外层引号，保留脚本路径和参数各自的引号。
        let (file, args) = build_command(r"C:\a\b.bat", true, "--x 1").unwrap();
        assert_eq!(file, "cmd.exe");
        assert_eq!(args, r#"/d /s /c ""C:\a\b.bat" --x 1""#);

        // 带空格的路径必须包起来，否则 CreateProcess 会把它拆成两段
        let (_, args) = build_command(r"C:\a b\c.bat", false, "").unwrap();
        assert_eq!(args, r#"/d /s /c ""C:\a b\c.bat"""#);

        let (file, args) = build_command(r"C:\a\b.exe", true, "").unwrap();
        assert_eq!(file, r"C:\a\b.exe");
        assert_eq!(args, "");

        let (file, _) = build_command(r"C:\a\b.py", false, "--ignored").unwrap();
        assert!(file == "python" || file.ends_with("python.exe"), "实际是 {file}");
    }

    #[test]
    fn expand_path_resolves_percent_variables() {
        assert_eq!(expand_path(r"%SystemRoot%\x.exe").unwrap(), r"C:\WINDOWS\x.exe");
        // 不存在的变量原样保留，与 .NET 一致
        assert_eq!(expand_path(r"%NO_SUCH_VAR_9F2%\x").unwrap(), r"%NO_SUCH_VAR_9F2%\x");
        assert!(expand_path("   ").is_none());
    }

    #[test]
    fn percent_in_middle_is_preserved() {
        assert_eq!(expand_path("100%ok").unwrap(), "100%ok");
        assert_eq!(expand_path("a%%b").unwrap(), "a%%b");
    }

    #[test]
    fn process_names_strip_extension_and_dedupe() {
        let mut task: TaskSpec = serde_json::from_str(
            r#"{"script_path":"C:\\a\\Run.exe","launcher_process":"Launch.exe",
                "main_process":"Main","game_process":"","process_keywords":["Extra.exe"]}"#,
        )
        .unwrap();
        task.sanitize(1);

        let names = process_names_for(&task, r"C:\a\Run.exe");
        assert_eq!(names, vec!["Run", "Launch", "Main", "Extra"]);
    }

    #[test]
    fn candidate_blocklist_covers_hosts_and_tools() {
        assert!(is_blocked_candidate("conhost"));
        assert!(is_blocked_candidate("msedge"));
        assert!(is_blocked_candidate("yomori.agent"));
        assert!(!is_blocked_candidate("yuanshen"));
    }

    #[test]
    fn arguments_split_keeps_quoted_spaces() {
        assert_eq!(split_arguments("--a \"b c\" --d"), vec!["--a", "b c", "--d"]);
        assert_eq!(quote_join(&["b c".to_string()]), "\"b c\"");
    }
}

fn terminal_phase(stopped: bool, had_error: bool) -> (&'static str, &'static str) {
    match (stopped, had_error) {
        (true, _) => ("stopped", "cancelled"),
        (false, true) => ("error", "failed"),
        _ => ("done", "completed"),
    }
}

#[cfg(test)]
#[test]
fn conditional_terminal_outcomes_do_not_infer_completion_on_stop() {
    assert_eq!(terminal_phase(true, false), ("stopped", "cancelled"));
    assert_eq!(terminal_phase(true, true), ("stopped", "cancelled"));
    assert_eq!(terminal_phase(false, true), ("error", "failed"));
    assert_eq!(terminal_phase(false, false), ("done", "completed"));
}

fn check_script_entry(path: impl AsRef<std::path::Path>) -> std::io::Result<()> {
    if std::fs::metadata(path)?.is_file() { Ok(()) }
    else { Err(std::io::ErrorKind::InvalidInput.into()) }
}

fn script_entry_cause(kind: std::io::ErrorKind) -> &'static str {
    match kind {
        std::io::ErrorKind::NotFound => "脚本不存在",
        std::io::ErrorKind::InvalidInput => "脚本路径非法",
        _ => "无法访问脚本",
    }
}

#[test]
fn missing_entry_is_not_access_denied_or_a_successful_task() {
    let missing = std::env::temp_dir().join(format!("yomori-absent-{}-{}.cmd", std::process::id(), proc::file_time_now()));
    let cause = script_entry_cause(check_script_entry(missing).unwrap_err().kind());
    assert_eq!(cause, "脚本不存在");
    assert_eq!(script_entry_cause(std::io::ErrorKind::PermissionDenied), "无法访问脚本");
    assert_eq!(script_entry_cause(check_script_entry(std::env::temp_dir()).unwrap_err().kind()), "脚本路径非法");
    let mut state = ExecState::default();
    push_event(&mut state, "task_done", &format!("{cause}，已跳过（00:00）"), "same", 1, 2, 0, true);
    push_event(&mut state, "task_done", "正常结束", "same", 2, 2, 1, false);
    assert!(state.status.events[0].is_abnormal && !state.status.events[1].is_abnormal);
    assert_eq!(state.status.events[0].message, "脚本不存在，已跳过（00:00）");
}

#[path = "runner_handoff.rs"]
mod handoff;
