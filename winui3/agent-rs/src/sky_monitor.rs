//! Independent single-monitor WGC stream. An input binding is minted only after
//! the same foreground lifetime was verified before, during and after capture.
use super::*;
#[link(name = "user32")]
unsafe extern "system" {
    fn GetSystemMetrics(index: i32) -> i32;
}

pub(crate) struct SkyMonitor {
    pub(super) desk: Option<shell_surface::Desk>,
    live: sky_frames::LiveFrames,
    foreground: Option<(Option<BoundWindow>, isize)>,
    confirmed_generation: u64,
    pending_generation: u64,
    pub(super) token: String,
    pub(super) last: Instant,
    display: (isize, u32, u32),
    luid: i64,
    source: Option<WindowSource>,
    pending: Option<(Pending, Option<BoundWindow>, isize)>,
}
fn single_screen(d: (isize, u32, u32), metric: impl Fn(i32) -> i32) -> bool {
    d.0 != 0
        && d.1 > 0
        && d.2 > 0
        && u64::from(d.1) * u64::from(d.2) <= MAX_FRAME_PIXELS as u64
        && metric(80) == 1
        && metric(76) == 0
        && metric(77) == 0
        && metric(78) == d.1 as i32
        && metric(79) == d.2 as i32
}

pub(super) fn display() -> Result<(isize, u32, u32), String> {
    if !crate::gpu_direct_capture::interactive_desktop(|_, _| {}) {
        return Err("SKY_NOT_INTERACTIVE".into());
    }
    let d = wgc_capture::query_primary_monitor_info()
        .monitor
        .ok_or("SKY_MONITOR")?;
    if !single_screen(d, |i| unsafe { GetSystemMetrics(i) }) {
        return Err("SKY_MONITOR".into());
    }
    Ok(d)
}
impl SkyMonitor {
    pub(super) fn ready_for_input(&self)->bool {self.pending.is_none()}

    pub(super) fn verify(&self) -> Result<(), String> {
        if self.display != display()? {
            return Err("SKY_MONITOR_CHANGED".into());
        }
        Ok(())
    }
    pub(super) fn verify_idle(
        &self,
        target: &Option<BoundWindow>,
        hwnd: isize,
    ) -> Result<(), String> {
        self.verify()?;
        if self.confirmed_generation != selection::foreground_generation() {
            return Err("SKY_FOREGROUND_CHANGED".into());
        }
        if self.pending.is_some()
            || !self
                .foreground
                .as_ref()
                .is_some_and(|(old, h)| old == target && *h == hwnd)
        {
            return Err("SKY_FOREGROUND_CHANGED".into());
        }
        verify_foreground(target, hwnd)
    }
    pub(super) fn sampled(&self) -> bool {
        self.live.sampled()
    }
    pub(super) fn stale(&self) -> bool {
        self.live.stale()
    }
    pub(super) fn has_pending(&self, c: &desktop::CallParams) -> bool {
        self.pending
            .as_ref()
            .is_some_and(|(p, _, _)| p.name == c.text && p.ticks.to_string() == c.key)
    }
}
fn verify_foreground(target: &Option<BoundWindow>, hwnd: isize) -> Result<(), String> {
    if unsafe { GetForegroundWindow() } != hwnd {
        return Err("SKY_FOREGROUND_CHANGED".into());
    }
    if let Some(target) = target {
        sky_scope::Scope::open(target, true)?;
    }
    Ok(())
}
impl WindowFrames {
    pub(crate) fn desk_ticket(&self)->Option<(String,std::sync::Weak<std::sync::atomic::AtomicBool>)>{
        let m=self.monitor_stream.as_ref()?;
        Some((m.token.clone(),m.desk.as_ref()?.ticket()))
    }

    pub(crate) fn proof_source(&self, call: &desktop::CallParams) -> Option<&str> {
        let m = self.monitor_stream.as_ref()?;
        (m.live.follow && m.has_pending(call) && !m.sampled()).then_some(m.token.as_str())
    }
    pub(crate) fn single_monitor_ready() -> bool {
        let Ok(_dpi) = PhysicalPixels::enter() else {
            return false;
        };
        display().is_ok()
    }
    fn observe_monitor(&mut self, target: Option<BoundWindow>, began: Instant) -> (String, i64) {
        if let Some(b) = target {
            let pair = self.record_bound(&b);
            self.latest_input = Some((b, began));
            pair
        } else {
            self.last = None;
            self.latest_input = None;
            self.sequence += 1;
            ("monitor-only".to_owned(), self.sequence)
        }
    }

    pub(crate) fn monitor_frame(
        &mut self,
        c: &desktop::CallParams,
        epoch: u64,
        leased: bool,
        owns: bool,
        current: impl Fn(i64) -> bool,
    ) -> Result<Frame, String> {
        let began = Instant::now();
        let d = display()?;
        let (handle, w, h) = d;
        let (width, height) = (w as i32, h as i32);
        if c.op == "gpu_v2_info" {
            if leased || !c.text.is_empty() || !matches!(c.button.as_str(),"sky-monitor-v1"|"sky-monitor-v2"|"sky-monitor-v3") {
                return Err("SKY_BUSY".into());
            }
            let luid = parse_adapter(&c.key)?;
            wgc_capture::verify_hardware_adapter(luid)?;
            let token = secret::base64_encode(&secret::random_bytes(24));
            let mut live = sky_frames::LiveFrames::default();
            live.follow = c.button == "sky-monitor-v3";
            live.independent_scene = live.follow || c.button == "sky-monitor-v2";
            let token = if live.follow { format!("sky3:live:{token}") } else if live.independent_scene {format!("sky3:{token}")}else{token};
            self.monitor_stream = Some(SkyMonitor {
                desk: live.independent_scene.then(|| shell_surface::Desk::new(live.follow)),
                live,
                foreground: None,
                confirmed_generation: 0,
                pending_generation: 0,
                token: token.clone(),
                last: began,
                display: d,
                luid,
                source: None,
                pending: None,
            });
            return Ok(Frame::McpReply {
                id: c.id.clone(),
                ok: true,
                error: String::new(),
                width,
                height,
                source_width: width,
                source_height: height,
                frame_seq: 0,
                captured_at_ms: desktop::now_ms(),
                data: luid.to_string(),
                window_binding: Some(token),
                frame_timing_us: None,
            });
        }
        let report = self.capture_report();
        let m = self
            .monitor_stream
            .as_mut()
            .filter(|m| m.token == c.key && m.display == d)
            .ok_or("SKY_MONITOR_CHANGED")?;
        let live = sky_frames::requested(c);
        if live && (leased || self.input_fence.is_some() || m.pending.is_some()) {
            return Err("SKY_SOURCE".into());
        }
        if c.op != "gpu_v2_png"
            || !valid_slot(&c.text)
            || (width, height) != (c.width, c.height)
            || (leased
                && (!owns
                    || self.input_fence.is_none()
                    || self.input_gpu.as_ref() != Some(&m.token)))
            || (!leased && ((!live && !c.button.is_empty()) || self.input_fence.is_some()))
        {
            return Err("SKY_SOURCE".into());
        }
        m.pending = None;
        let generation = self.selection.track_foreground()?;
        let hwnd = unsafe { GetForegroundWindow() };
        let independent=m.desk.is_some();
        let target=if let Some(desk)=m.desk.as_mut() {
            if leased || !live {return Err("SKY_SOURCE".into());}
            desk.start(&mut self.selection,hwnd,generation,d,began)?;
            None
        } else {
            let window=self.selection.current_foreground()?;
            verify_foreground(&window,hwnd)?;
            window
        };
        if leased && self.latest_input.as_ref().map(|(b, _)| b) != target.as_ref() {
            return Err("SKY_LEASE_CHANGED".into());
        }
        let changed = generation != m.confirmed_generation
            || m.foreground
                .as_ref()
                .is_some_and(|(old, h)| old != &target || *h != hwnd);
        if changed && m.live.follow {
            m.live.begin_scene(generation, hwnd, wgc_capture::export::ticks()?);
        }
        if changed && !m.live.follow && c.button == "sky-reopen-v1" {
            return Err("SKY_FOREGROUND_CHANGED".into());
        }
        let luid = m.luid;
        let create =
            || WindowSource::new_monitor(handle, width, height, luid, report.clone(), false);
        let verify = || {
            if display()? != d {
                return Err("SKY_MONITOR_CHANGED".into());
            }
            if independent {return Ok(());}
            verify_foreground(&target, hwnd)?;
            if selection::foreground_generation() != generation {
                return Err("SKY_FOREGROUND_CHANGED".into());
            }
            Ok(())
        };
        let crop = [0, 0, w as usize, h as usize];
        m.last = began;
        let (ticks, time) = if live {
            let Some(frame) =
                m.live
                    .read(&mut m.source, c, crop, changed, create, verify, current)?
            else {
                if m.foreground.is_none() {
                    m.foreground = Some((target.clone(), hwnd));
                    m.confirmed_generation = generation;
                }
                return Ok(self.idle_reply(c));
            };
            frame
        } else {
            let after = wgc_capture::export::ticks()?.max(self.input_fence.map_or(0, |(_, t)| t));
            if m.source.is_none() {
                m.source = Some(create()?);
            }
            m.source
                .as_mut()
                .ok_or("SKY_SOURCE")?
                .next(after, crop, &c.text, false, None, verify)?
                .for_delivery(current)?
        };
        m.pending_generation = generation;
        m.pending = Some((
            Pending {
                fence: self.input_fence,
                name: c.text.clone(),
                lease: if live {
                    String::new()
                } else {
                    c.button.clone()
                },
                owner: String::new(),
                epoch,
                began,
                ticks,
                time,
                luid: m.luid,
            },
            target,
            hwnd,
        ));
        Ok(Frame::McpReply {
            id: c.id.clone(),
            ok: true,
            error: String::new(),
            width,
            height,
            source_width: width,
            source_height: height,
            frame_seq: ticks,
            captured_at_ms: time,
            data: m.live.data(ticks),
            window_binding: None,
            frame_timing_us: None,
        })
    }
    pub(super) fn confirm_monitor(
        &mut self,
        c: &desktop::CallParams,
        epoch: u64,
        leased: bool,
        owns: bool,
    ) -> Result<Frame, String> {
        let _dpi = PhysicalPixels::enter()?;
        let m = self.monitor_stream.as_mut().ok_or("SKY_SOURCE")?;
        m.verify()?;
        let (p, target, hwnd) = m.pending.take().ok_or("SKY_FRAME")?;
        let proof = c.button == "sky-monitor-proof-v1" && m.live.follow && !leased && p.lease.is_empty();
        if p.epoch != epoch
            || p.fence != self.input_fence
            || p.fence.is_some_and(|(_, t)| p.ticks <= t)
            || !m.live.valid_pending(p.luid, &c.button)
            || (!proof && !m.live.sampled() && p.lease != c.button)
            || (!m.live.follow && p.began.elapsed() >= Duration::from_secs(5))
            || m.source.as_ref().map(WindowSource::luid) != Some(p.luid)
            || (leased
                && (!owns
                    || p.fence.is_none()
                    || target.is_none()
                    || self.input_gpu.as_ref() != Some(&m.token)))
            || (!leased && (!p.lease.is_empty() || p.fence.is_some()))
        {
            return Err("SKY_FRAME_STALE".into());
        }
        if m.desk.is_none(){verify_foreground(&target, hwnd)?;}
        let (_, w, h) = m.display;
        let (width, height) = (w as i32, h as i32);
        let current_generation=selection::foreground_generation();
        if m.desk.is_none() && m.pending_generation != current_generation {
            return Err("SKY_FOREGROUND_CHANGED".into());
        }
        if m.pending_generation != m.confirmed_generation
            || m.foreground
                .as_ref()
                .is_some_and(|(old, h)| old != &target || *h != hwnd)
        {
            self.last = None;
        }
        m.foreground = Some((target.clone(), hwnd));
        m.confirmed_generation = m.pending_generation;
        let resident = proof && m.live.stable_resident(current_generation);
        m.live.confirmed(p.ticks);
        let source = m.token.clone();
        let (token, seq) = if let Some(desk) = m.desk.as_mut() {
            let stable = m.pending_generation==current_generation && hwnd==unsafe{GetForegroundWindow()};
            let mut id=desk.confirm(current_generation,stable)?;
            if resident && stable && id == "monitor-only" && selection::foreground_generation() == current_generation
                && hwnd == unsafe { GetForegroundWindow() } {
                // A publication witness only; never inserted into Desk::confirmed.
                id = "desk3:observed".into();
            }
            self.latest_input=None;
            self.last=None;
            self.sequence+=1;
            (id,self.sequence)
        }else{self.observe_monitor(target,p.began)};
        self.sky_confirmation = p.fence.map(|release| SkyConfirmation {
            lease: p.lease,
            frame: seq,
            release,
            ticks: p.ticks,
        });
        self.input_source.clear();
        self.input_gpu = Some(source);
        Ok(Frame::McpReply {
            id: c.id.clone(),
            ok: true,
            error: String::new(),
            width,
            height,
            source_width: width,
            source_height: height,
            frame_seq: seq,
            captured_at_ms: p.time,
            data: c.key.clone(),
            window_binding: Some(token),
            frame_timing_us: None,
        })
    }
}

#[test]
fn single_screen_and_observation_never_grant_stale_input() {
    let d = (1, 1920, 1080);
    for (metrics, expected) in [
        ([0, 0, 1920, 1080, 1], true),
        ([0, 0, 1920, 1080, 2], false),
        ([-10, 0, 1920, 1080, 1], false),
        ([0, 0, 1280, 720, 1], false),
    ] {
        assert_eq!(single_screen(d, |i| metrics[(i - 76) as usize]), expected);
    }
    let mut frames = WindowFrames::default();
    let (id, n) = frames.observe_monitor(Some(BoundWindow::fixture()), Instant::now());
    assert!(frames.for_input(Some(&id), Some(n)).is_ok());
    let (view, next) = frames.observe_monitor(None, Instant::now());
    assert!(next > n && view == "monitor-only");
    assert!(frames.for_input(Some(&id), Some(n)).is_err());
    assert!(frames.for_input(Some(&view), Some(next)).is_err());
    let (new_id, _) = frames.observe_monitor(Some(BoundWindow::fixture()), Instant::now());
    assert_ne!(id, new_id);
}
