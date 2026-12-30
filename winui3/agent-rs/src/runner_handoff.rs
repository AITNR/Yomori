//! Cooperative, command-local transfer. The command remains busy while frozen.
use super::*;

#[derive(Default)]
pub(super) struct Transfer {
    offer: Option<(i32, i32)>,
    allow_review: bool,
    review: Option<Ticket>,
    ticket: Option<Ticket>,
}

struct Ticket {
    item: (i32, i32),
    connection: String,
    key: String,
    until: Instant,
    ready: bool,
    decision: Option<&'static str>,
    input: Option<String>,
}

impl Ticket {
    fn live(&self) -> bool { self.decision.is_none() && Instant::now() < self.until }
}

impl StopFlag {
    pub(crate) fn transfer_action(&self, connection: &str, item: (i32, i32), key: &str, action: &str) -> Option<&'static str> {
        if key.len() != 32 || !key.bytes().all(|c| c.is_ascii_hexdigit()) || item.0 < 1 || item.1 < 1 { return None; }
        let mut state = self.state.lock().ok()?;
        if state.stopped || state.paused_at.is_some() { return None; }
        let transfer = &mut state.transfer;
        if transfer.review.as_ref().is_some_and(|t| !t.live()) { transfer.review = None; }
        if matches!(action, "handoff" | "review") && transfer.ticket.is_none() && transfer.review.is_none() && transfer.offer == Some(item) {
            let ticket = Ticket { item, connection: connection.into(), key: key.into(),
                until: Instant::now() + Duration::from_secs(120), ready: false, decision: None, input: None };
            if action == "review" {
                if !transfer.allow_review { return None; }
                transfer.review = Some(ticket);
            } else { transfer.ticket = Some(ticket); }
            self.signal.notify_all();
            return Some("accepted");
        }
        let t = transfer.ticket.as_mut().filter(|t| t.connection == connection && t.item == item && t.key == key && t.live())?;
        if action == "handoff" { return Some(if t.ready { "ready" } else { "accepted" }); }
        if !t.ready { return None; }
        t.decision = Some(match action { "restart" => "restart", "skip" => "skip", "continue" => "continue", _ => return None });
        self.signal.notify_all();
        Some("accepted")
    }

    pub(crate) fn transfer_input(&self, connection: &str, key: &str, owner: &str) -> bool {
        let Ok(mut state) = self.state.lock() else { return false; };
        if state.stopped || state.paused_at.is_some() { return false; }
        let Some(t) = state.transfer.ticket.as_mut() else { return false; };
        if !t.ready || t.connection != connection || t.key != key || !t.live() { return false; }
        t.input = Some(owner.into());
        true
    }

    pub(crate) fn owns_transfer_input(&self, owner: &str) -> bool {
        self.state.lock().is_ok_and(|s| !s.stopped && s.paused_at.is_none() && s.transfer.ticket.as_ref()
            .is_some_and(|t| t.live() && t.ready && t.input.as_deref() == Some(owner)))
    }

    pub(crate) fn revoke_transfer(&self, connection: &str) {
        if let Ok(mut state) = self.state.lock() {
            if state.transfer.review.as_ref().is_some_and(|t| t.connection == connection) {
                state.transfer.review = None;
            }
            if let Some(t) = state.transfer.ticket.as_mut().filter(|t| t.connection == connection && t.decision.is_none()) {
                t.until = Instant::now();
                self.signal.notify_all();
            }
        }
    }

    pub(super) fn take_review(&self, index: i32) -> bool {
        let mut s = self.state.lock().unwrap();
        if s.stopped || s.transfer.ticket.is_some() { return false; }
        let Some(ticket) = s.transfer.review.take().filter(|t| t.item.0 == index && t.live()) else { return false; };
        s.transfer.ticket = Some(ticket);
        true
    }
    pub(super) fn clear_review(&self) {
        self.state.lock().unwrap().transfer.review = None;
    }

    pub(super) fn transfer_pending(&self) -> bool {
        self.state.lock().is_ok_and(|s| s.transfer.ticket.is_some())
    }

    // The monitor offers a transfer only between decisions. Never acknowledge
    // after normal completion, a timeout or a stall claim won the race.
    pub(super) fn monitor_wait(&self, item: Option<(i32, i32)>, direct: bool) -> bool {
        let mut s = self.state.lock().unwrap();
        s.transfer.offer = item;
        s.transfer.allow_review = direct;
        let (mut s, _) = self.signal.wait_timeout_while(s, Duration::from_millis(POLL_MILLIS),
            |s| !s.stopped && s.transfer.ticket.is_none()).unwrap();
        s.transfer.offer = None;
        s.transfer.ticket.is_some()
    }
}

impl Runner {
    pub(super) fn freeze_item(&self, index: i32, total: i32) -> Option<&'static str> {
        self.cleanup_script_only("交接当前任务");
        let allowed = {
            let mut state = self.state.lock().unwrap();
            state.transfer_cleaned = true;
            state.script_exited == Some(true) && !state.subtask_unconfirmed && !state.unverified_descendants
        };
        let started = Instant::now();
        {
            let mut s = self.stop.state.lock().unwrap();
            if s.stopped || !allowed { return None; }
            let ticket = s.transfer.ticket.as_mut()?;
            if !ticket.live() || ticket.item.0 != index { return None; }
            ticket.ready = true;
        }
        self.push_status(|state| {
            state.status.status_text = "脚本已退出，等待交接决定".into();
            let elapsed = state.status.elapsed_seconds;
            push_event(state, "handoff", "等待交接决定", "", index, total, elapsed, false);
        });
        let decision = loop {
            let s = self.stop.state.lock().unwrap();
            if s.stopped { return None; }
            let ticket = s.transfer.ticket.as_ref()?;
            if let Some(decision) = ticket.decision { break decision; }
            if !ticket.live() { return None; }
            let (state, timeout) = self.stop.signal.wait_timeout(s, Duration::from_secs(2)).unwrap();
            drop(state);
            if timeout.timed_out() { self.push_status(|_| {}); }
        };
        {
            let mut s = self.stop.state.lock().unwrap();
            if s.stopped { return None; }
            s.transfer.ticket = None;
            s.paused_duration += started.elapsed();
        }
        self.push_status(|state| {
            state.tracked.clear();
            state.descendants.clear();
            let elapsed = state.status.elapsed_seconds;
            push_event(state, "handoff_end", decision, "", index, total, elapsed, false);
        });
        Some(decision)
    }
}

#[test]
fn transfer_requires_matching_attempt_and_live_owner() {
    let stop = StopFlag::new();
    let key = "12345678123456781234567812345678";
    let item = (2, 9);
    stop.state.lock().unwrap().transfer.offer = Some(item);
    assert_eq!(stop.transfer_action("c", (2, 8), key, "handoff"), None);
    assert_eq!(stop.transfer_action("c", item, key, "handoff"), Some("accepted"));
    assert!(!stop.transfer_input("c", key, "owner"));
    stop.state.lock().unwrap().transfer.ticket.as_mut().unwrap().ready = true;
    assert!(!stop.transfer_input("other", key, "owner"));
    assert!(stop.transfer_input("c", key, "owner"));
    assert!(stop.owns_transfer_input("owner"));
    assert!(!stop.owns_transfer_input("other"));
    assert_eq!(stop.transfer_action("c", item, key, "resume"), None);
    assert_eq!(stop.transfer_action("c", item, key, "skip"), Some("accepted"));
    assert!(!stop.owns_transfer_input("owner"));
    assert_eq!(stop.transfer_action("c", item, key, "restart"), None);
}

#[test]
fn review_is_not_immediate_authority_and_cannot_follow_another_item() {
    let flag = StopFlag::new();
    let key = "12345678123456781234567812345678";
    { let mut s = flag.state.lock().unwrap(); s.transfer.offer = Some((1, 9)); s.transfer.allow_review = true; }
    assert_eq!(flag.transfer_action("a", (1, 9), key, "review"), Some("accepted"));
    assert!(!flag.transfer_pending());
    assert!(!flag.transfer_input("a", key, "owner"));
    assert!(!flag.take_review(2));
    assert!(!flag.take_review(1));
    assert_eq!(flag.transfer_action("a", (1, 9), key, "handoff"), Some("accepted"));
    flag.revoke_transfer("a");
    assert!(!flag.transfer_input("a", key, "owner"));
    assert_eq!(flag.transfer_action("a", (1, 9), key, "continue"), None);
}

#[test]
fn cancelled_review_cannot_override_normal_completion() {
    let key = "12345678123456781234567812345678";
    for disconnect in [false, true] {
        let flag = StopFlag::new();
        { let mut s = flag.state.lock().unwrap(); s.transfer.offer = Some((1, 1)); s.transfer.allow_review = true; }
        assert_eq!(flag.transfer_action("conn", (1, 1), key, "review"), Some("accepted"));
        if disconnect { flag.revoke_transfer("conn"); }
        else { flag.state.lock().unwrap().transfer.review.as_mut().unwrap().until = Instant::now(); }
        assert!(!flag.take_review(1));
        assert!(!flag.transfer_pending());
    }
}
