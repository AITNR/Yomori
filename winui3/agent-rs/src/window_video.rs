//! The desktop worker resolves window references. Only immutable identities cross
//! threads; every WGC object and its immediate context live on the video worker.
use super::*;
use crate::wgc_capture::export::{ticks, valid_slot, WindowSource};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    mpsc, Arc, Mutex,
};
use std::thread;

#[path = "window_publisher.rs"]
mod publisher;
#[path = "window_video_activation.rs"]
mod foreground;
#[path = "window_video_live.rs"]
mod live;
pub(crate) use live::LIVE_WINDOW;

const LIMIT: usize = 8;
// A reservation must outlive pipe setup, the 5s handshake, 30s idle and first borrow.
const BINDING_TTL: Duration = Duration::from_secs(45);
type Current = Arc<dyn Fn(u64, bool) -> bool + Send + Sync>;

#[derive(Clone)]
struct Binding {
    target: BoundWindow,
    origin: Option<live::Origin>,
    revoked: Arc<AtomicBool>,
    luid: i64,
    epoch: u64,
    observe: bool,
    report: wgc_capture::WgcReporter,
}

#[derive(Default)]
pub(crate) struct Sources(Mutex<HashMap<String, (Binding, Instant, usize)>>);

impl Sources {
    // Only called on session-desktop, which owns the selection registry and refs.
    pub(crate) fn probe(
        &self,
        windows: &mut WindowFrames,
        call: &desktop::CallParams,
        exe: &str,
        epoch: u64,
        leased: bool,
    ) -> Result<Frame, String> {
        let _dpi = PhysicalPixels::enter()?;
        let (luid, origin) = live::Origin::parse(windows, call, leased)?;
        wgc_capture::verify_hardware_adapter(luid)?;
        let observe = match call.button.as_str() {
            "observe" => true,
            "foreground" if !leased && call.text.is_empty() => false,
            _ => return Err("WINDOW_VIDEO_ACCESS_INVALID".into()),
        };
        if !validate_exe(exe) {
            return Err("INVALID_PROCESS_EXE".into());
        }
        let target = if let Some(origin) = &origin {
            let target = windows.selection.referenced(&call.text)?;
            if !target.exe.eq_ignore_ascii_case(exe) || !origin.current(windows.epoch, Instant::now()) {
                return Err("SKY_SOURCE".into());
            }
            target
        } else if observe {
            windows.selection.select(exe, &call.text)?.refreshed(true)?
        } else {
            let window = identify(exe)?;
            let life = windows.selection.watch(window.hwnd)?;
            let target = BoundWindow {
                window,
                exe: exe.to_ascii_lowercase(),
                life: Some(life),
            };
            target.verify()?;
            target
        };
        let (_, _, crop) = target.window.geometry()?;
        let (width, height) = (crop[2] as i32, crop[3] as i32);
        let mut entries = self.0.lock().map_err(|_| "WINDOW_VIDEO_CLOSED")?;
        entries.retain(|_, (b, used, _)| {
            let keep = b.epoch == epoch && used.elapsed() < BINDING_TTL;
            if !keep && b.origin.is_some() { b.revoked.store(true, Ordering::Release); }
            keep
        });
        let token = if let Some((key, (_, used, readers))) = entries
            .iter_mut()
            .find(|(_, (b, _, _))| origin.is_none() && b.origin.is_none()
                && b.luid == luid && b.observe == observe && b.target == target)
        {
            *readers = readers.checked_add(1).ok_or("WINDOW_SOURCE_LIMIT")?;
            *used = Instant::now();
            key.clone()
        } else {
            if entries.len() >= LIMIT {
                return Err("WINDOW_SOURCE_LIMIT".into());
            }
            let key = secret::base64_encode(&secret::random_bytes(24));
            entries.insert(
                key.clone(),
                (
                    Binding {
                        origin,
                        revoked: Arc::new(AtomicBool::new(false)),
                        target,
                        luid,
                        epoch,
                        observe,
                        report: windows.capture_report(),
                    },
                    Instant::now(),
                    1,
                ),
            );
            key
        };
        Ok(Frame::McpReply {
            id: call.id.clone(),
            ok: true,
            error: String::new(),
            width,
            height,
            source_width: width,
            source_height: height,
            frame_seq: 0,
            captured_at_ms: desktop::now_ms(),
            frame_timing_us: None,
            data: luid.to_string(),
            window_binding: Some(token),
        })
    }

    // Each successful probe owns a reservation, including pipes awaiting authentication.
    pub(crate) fn release(&self, key: &str) -> Result<(), String> {
        let mut entries = self.0.lock().map_err(|_| "WINDOW_VIDEO_CLOSED")?;
        if let Some((binding, _, readers)) = entries.get_mut(key) {
            *readers -= 1;
            if *readers == 0 {
                if binding.origin.is_some() { binding.revoked.store(true, Ordering::Release); }
                entries.remove(key);
            }
        }
        Ok(())
    }

    fn resolve(&self, key: &str, exe: &str, width: i32, height: i32) -> Result<Binding, String> {
        self.resolve_at(key, exe, width, height, Instant::now)
    }

    fn resolve_at(&self, key: &str, exe: &str, width: i32, height: i32, clock: impl FnOnce() -> Instant) -> Result<Binding, String> {
        let mut entries = self.0.lock().map_err(|_| "WINDOW_VIDEO_CLOSED")?;
        let (binding, used, _) = entries.get_mut(key).ok_or("WINDOW_VIDEO_UNKNOWN")?;
        let (_, _, crop) = binding.target.window.geometry()?;
        let now = clock();
        if now.saturating_duration_since(*used) >= BINDING_TTL || binding.revoked.load(Ordering::Acquire)
            || binding.origin.as_ref().is_some_and(|o| !o.active(now))
            || !binding.target.exe.eq_ignore_ascii_case(exe)
            || (width, height) != (crop[2] as i32, crop[3] as i32)
        {
            return Err("WINDOW_VIDEO_CHANGED".into());
        }
        *used = now;
        Ok(binding.clone())
    }
}

#[derive(Default)]
struct Completion {
    finished: bool,
    receipts: Vec<(mpsc::Sender<Frame>, String)>,
}

impl Completion {
    fn finish(&mut self) {
        self.finished = true;
        for (tx, id) in self.receipts.drain(..) {
            let _ = tx.send(desktop::reply_data(id, "stopped".into()));
        }
    }
}

struct Worker {
    completion: Arc<Mutex<Completion>>,
    binding: String,
    requests: Option<mpsc::SyncSender<String>>,
    cancelled: Arc<AtomicBool>,
    handle: thread::JoinHandle<()>,
}

impl Worker {
    fn cancel(&mut self) {
        self.cancelled.store(true, Ordering::Release);
        self.requests.take(); // wake the legacy receiver without losing the completion record
    }
}

impl Drop for Worker {
    fn drop(&mut self) {
        self.cancel();
    }
}

// Local to the socket reader. Dropping the sender wakes idle workers; never join
// here: the next command on this socket might be an emergency key release.
pub(crate) struct Workers {
    sources: Arc<Sources>,
    current: Current,
    active: HashMap<String, Worker>,
}

impl Workers {
    pub(crate) fn new(sources: Arc<Sources>, current: Current) -> Self {
        Self {
            sources,
            current,
            active: HashMap::new(),
        }
    }

    pub(crate) fn cancel_all(&mut self) {
        // A following gpu_video_stop must still find workers draining after an abort.
        for worker in self.active.values_mut() {
            worker.cancel();
        }
        if let Ok(mut bindings) = self.sources.0.lock() {
            for (binding, _, _) in bindings.values() {
                binding.revoked.store(true, Ordering::Release);
            }
            bindings.clear();
        }
    }

    pub(crate) fn stop(
        &mut self,
        key: &str,
        slot: &str,
        id: &str,
        replies: &mpsc::Sender<Frame>,
    ) -> Result<(), String> {
        if !valid_slot(slot) || key.is_empty() {
            return Err("WINDOW_VIDEO_INVALID".into());
        }
        if self.active.get(slot).is_some_and(|w| w.binding != key) {
            return Err("WINDOW_VIDEO_CHANGED".into());
        }
        if let Some(worker) = self.active.get_mut(slot) {
            worker.cancel();
            let mut done = worker.completion.lock().map_err(|_| "WINDOW_VIDEO_CLOSED")?;
            if !done.finished {
                if done.receipts.len() >= LIMIT {
                    return Err("WINDOW_VIDEO_BUSY".into());
                }
                done.receipts.push((replies.clone(), id.to_string()));
                return Ok(());
            }
        }
        replies
            .send(desktop::reply_data(id.to_string(), "stopped".into()))
            .map_err(|_| "WINDOW_VIDEO_CLOSED".into())
    }

    pub(crate) fn read(
        &mut self,
        id: &str,
        key: &str,
        slot: &str,
        exe: &str,
        size: (i32, i32),
        replies: &mpsc::Sender<Frame>,
    ) -> Result<(), String> {
        if !valid_slot(slot) {
            return Err("WINDOW_VIDEO_INVALID".into());
        }
        let binding = self.sources.resolve(key, exe, size.0, size.1)?;
        self.active.retain(|_, worker| !worker.handle.is_finished());
        if !self.active.contains_key(slot) {
            if self.active.len() >= LIMIT {
                return Err("WINDOW_SOURCE_LIMIT".into());
            }
            let current = self.current.clone();
            let replies = replies.clone();
            let name = slot.to_string();
            let token = key.to_string();
            let worker = spawn(token.clone(), move |rx, cancelled| {
                let live = || !cancelled.load(Ordering::Acquire) && !binding.revoked.load(Ordering::Acquire)
                    && current(binding.epoch, binding.observe);
                let mut capture = Capture::default();
                while let Ok(id) = rx.recv_timeout(Duration::from_secs(3)) {
                    let result = capture.read(&binding, &token, &name, &id, &live);
                    let (reply, failed) = match result {
                        Ok(frame) => (frame, false),
                        Err(reason) if reason == wgc_capture::export::NO_NEW_FRAME && live() => {
                            (desktop::reply_data(id, "window_video_idle".into()), false)
                        }
                        Err(reason) => (desktop::fail_reply(&id, reason), true),
                    };
                    if replies.send(reply).is_err() || failed {
                        break;
                    }
                }
            })?;
            self.active.insert(slot.to_string(), worker);
        }
        let worker = self.active.get(slot).ok_or("WINDOW_VIDEO_CLOSED")?;
        if worker.binding != key {
            return Err("WINDOW_VIDEO_CHANGED".into());
        }
        worker
            .requests
            .as_ref()
            .ok_or("WINDOW_VIDEO_CLOSED")?
            .try_send(id.to_string())
            .map_err(|_| "WINDOW_VIDEO_BUSY".to_string())
    }
}

fn spawn(
    binding: String,
    run: impl FnOnce(mpsc::Receiver<String>, Arc<AtomicBool>) + Send + 'static,
) -> Result<Worker, String> {
    let (requests, rx) = mpsc::sync_channel(1);
    let cancelled = Arc::new(AtomicBool::new(false));
    let stop = cancelled.clone();
    let completion = Arc::new(Mutex::new(Completion::default()));
    let done = completion.clone();
    let handle = thread::Builder::new()
        .name("window-video".into())
        .spawn(move || {
            run(rx, stop);
            // The callback has dropped its WGC session and D3D resources now.
            done.lock().unwrap().finish();
        })
        .map_err(|_| "WINDOW_VIDEO_THREAD_FAILED")?;
    Ok(Worker {
        completion,
        binding,
        requests: Some(requests),
        cancelled,
        handle,
    })
}

#[derive(Default)]
struct Capture {
    tracking: selection::Registry,
    life: Option<selection::Life>,
    source: Option<WindowSource>,
    last: i64,
}

impl Capture {
    fn read(
        &mut self,
        binding: &Binding,
        token: &str,
        name: &str,
        id: &str,
        live: &dyn Fn() -> bool,
    ) -> Result<Frame, String> {
        let (seq, time) = self.capture(binding, name, live, None)?;
        let (_, _, crop) = binding.target.window.geometry()?;
        let (width, height) = (crop[2] as i32, crop[3] as i32);
        Ok(Frame::McpReply {
            id: id.into(),
            ok: true,
            error: String::new(),
            width,
            height,
            source_width: width,
            source_height: height,
            frame_seq: seq,
            captured_at_ms: time,
            frame_timing_us: None,
            data: seq.to_string(),
            window_binding: Some(token.into()),
        })
    }

    fn capture(
        &mut self,
        binding: &Binding,
        name: &str,
        live: &dyn Fn() -> bool,
        publisher_slot: Option<usize>,
    ) -> Result<(i64, i64), String> {
        let _dpi = PhysicalPixels::enter()?;
        if !live() {
            return Err("WINDOW_VIDEO_REVOKED".into());
        }
        let target = &binding.target;
        let hwnd = target.window.hwnd;
        // The desktop thread can be asleep in a hold: pump our own destruction hook too.
        if self.life.is_none() {
            self.life = Some(self.tracking.watch(hwnd)?);
        }
        let life = self.life.as_ref().ok_or("WINDOW_NOT_TRACKED")?;
        life.check(hwnd)?;
        let (w, h, crop) = target.window.geometry()?;
        let now = if binding.observe && binding.origin.is_none() {
            target.refreshed(true)?
        } else {
            target.verify()?;
            target.clone()
        };
        if now.window.geometry()? != (w, h, crop) {
            return Err("WINDOW_LAYOUT_CHANGED".into());
        }
        let verify = || {
            if !live() {
                return Err("WINDOW_VIDEO_REVOKED".into());
            }
            life.check(hwnd)?;
            if binding.observe && binding.origin.is_none() {
                now.verify_mode(true)
            } else {
                now.verify()
            }
        };
        // The push path consumes WGC time between publications, not between RPCs.
        let after = if publisher_slot.is_some() {
            self.last
        } else {
            ticks()?.max(self.last)
        };
        if self.source.is_none() {
            self.source = Some(WindowSource::new(
                hwnd,
                w,
                h,
                binding.luid,
                binding.report.clone(),
            )?);
        }
        let source = self.source.as_mut().ok_or("WINDOW_VIDEO_CLOSED")?;
        source.select_publication_slot(publisher_slot);
        let stamp = source.next_until(
            after,
            crop,
            name,
            true,
            None,
            Instant::now() + Duration::from_millis(1200),
            verify,
            Some(&|| !live()),
        )?;
        let (seq, time) = stamp.for_delivery(|_| live())?;
        self.last = seq;
        Ok((seq, time))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn released_probes_do_not_exhaust_slots_or_retire_a_peer() {
        let sources = Sources::default();
        for n in 0..=LIMIT {
            let token = n.to_string();
            let target = BoundWindow {
                window: super::super::tests::window(),
                exe: "test.exe".into(),
                life: None,
            };
            let b = Binding {
                origin: None,
                revoked: Arc::new(AtomicBool::new(false)),
                target,
                luid: 1,
                epoch: 0,
                observe: true,
                report: Arc::new(|_, _| {}),
            };
            sources
                .0
                .lock()
                .unwrap()
                .insert(token.clone(), (b, Instant::now() - Duration::from_secs(36), 2));
            sources.release(&token).unwrap();
            assert!(sources.resolve(&token, "test.exe", 100, 60).is_ok());
            sources.release(&token).unwrap();
            assert!(sources.0.lock().unwrap().is_empty());
        }
    }

    #[test]
    fn stop_reply_waits_for_worker_cleanup_without_blocking_the_reader() {
        let mut workers = Workers::new(Arc::new(Sources::default()), Arc::new(|_, _| true));
        let slot = r"Global\YomoriFrame_00112233445566778899aabbccddeeff";
        let (release, resume) = mpsc::channel();
        let (tx, rx) = mpsc::channel();
        let worker = spawn("test".into(), move |_, stop| {
            resume.recv().unwrap();
            assert!(stop.load(Ordering::Acquire));
        })
        .unwrap();
        workers.active.insert(slot.into(), worker);
        workers.stop("test", slot, "id", &tx).unwrap();
        assert!(rx.try_recv().is_err());
        release.send(()).unwrap();
        assert_eq!(rx.recv_timeout(Duration::from_secs(2)).unwrap().id(), "id");
    }

    #[test]
    fn abort_and_duplicate_stops_still_wait_for_cleanup() {
        let mut workers = Workers::new(Arc::new(Sources::default()), Arc::new(|_, _| true));
        let slot = r"Global\YomoriFrame_00112233445566778899aabbccddeeff";
        let (release, resume) = mpsc::channel();
        let (tx, rx) = mpsc::channel();
        let worker = spawn("test".into(), move |requests, stop| {
            assert!(requests.recv().is_err());
            assert!(stop.load(Ordering::Acquire));
            resume.recv().unwrap();
        })
        .unwrap();
        workers.active.insert(slot.into(), worker);
        workers.cancel_all();
        workers.stop("test", slot, "first", &tx).unwrap();
        workers.stop("test", slot, "retry", &tx).unwrap();
        assert!(rx.try_recv().is_err());
        release.send(()).unwrap();
        for expected in ["first", "retry"] {
            assert_eq!(rx.recv_timeout(Duration::from_secs(2)).unwrap().id(), expected);
        }
    }

    #[test]
    fn busy_worker_can_be_revoked_without_draining_queue() {
        let (start, blocked) = mpsc::channel();
        let (release, resume) = mpsc::channel();
        let (done, completed) = mpsc::channel();
        let worker = spawn("test".into(), move |rx, stop| {
            start.send(rx.recv().unwrap()).unwrap();
            resume.recv().unwrap();
            done.send(stop.load(Ordering::Acquire)).unwrap();
        })
        .unwrap();
        let requests = worker.requests.as_ref().unwrap();
        requests.try_send("first".into()).unwrap();
        assert_eq!(blocked.recv_timeout(Duration::from_secs(2)).unwrap(), "first");
        requests.try_send("waiting".into()).unwrap();
        assert!(matches!(
            requests.try_send("overflow".into()),
            Err(mpsc::TrySendError::Full(_))
        ));
        drop(worker);
        release.send(()).unwrap();
        assert!(completed.recv_timeout(Duration::from_secs(2)).unwrap());
    }
}
