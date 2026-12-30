//! Publisher-local counters. No UI sequence or consumer wake is a WGC callback.
use super::{Duration, FramePoolResults, Instant, WgcDiagnostics};

#[derive(Default)]
pub(super) struct Cadence {
    since: Option<Instant>,
    last: Option<Instant>,
    cap: u32,
    callbacks: u64,
    polls: u64,
    empty: u64,
    taken: u64,
    discarded: u64,
    busy: u64,
    published: u64,
    pub(super) repaint: u64,
    pub(super) paused: u64,
    gpu: Vec<u64>,
    gaps: Vec<u64>,
}

fn summary(v: &mut [u64]) -> String {
    if v.is_empty() { return "0/0/0/0/0/0/0".into(); }
    v.sort_unstable();
    let n = v.len();
    let rank = |p: usize| v[(n * p).div_ceil(100) - 1];
    let over = |us| n - v.partition_point(|x| *x <= us);
    format!("{n}/{}/{}/{}/{}/{}/{}", rank(50), rank(95), v[n - 1], over(250000), over(500000), over(1000000))
}

impl Cadence {
    pub(super) fn tick(&mut self, diag: &WgcDiagnostics<'_>, name: &str, cap: u32, callbacks: u32) {
        let since = *self.since.get_or_insert_with(Instant::now);
        if self.polls == 0 && self.paused == 0 { self.cap = cap; }
        self.callbacks += u64::from(callbacks);
        if self.cap != cap || since.elapsed() >= Duration::from_secs(10) {
            let last = if self.cap == cap { self.last } else { None };
            self.flush(diag, name);
            self.since = Some(Instant::now());
            self.cap = cap;
            self.last = last;
        }
    }
    pub(super) fn capture(&mut self, stats: &FramePoolResults, published: bool) {
        self.polls += 1;
        self.empty += u64::from(stats.empty);
        self.taken += u64::from(stats.dequeued);
        self.discarded += u64::from(stats.discarded);
        self.busy += u64::from(stats.busy);
        if let Some(us) = stats.gpu_us { self.gpu.push(us); }
        if published {
            self.published += 1;
            let now = Instant::now();
            if let Some(last) = self.last.replace(now) { self.gaps.push((now - last).as_micros() as u64); }
        }
    }
    pub(super) fn flush(&mut self, diag: &WgcDiagnostics<'_>, name: &str) {
        let mut w = std::mem::take(self);
        if w.polls + w.paused + w.repaint == 0 { return; }
        let generation = name.rsplit_once("_g").and_then(|(_, s)| s.split(|c: char| !c.is_ascii_digit()).next()?.parse::<u64>().ok()).unwrap_or(0);
        let elapsed = w.since.map_or(0, |t| t.elapsed().as_millis());
        diag.record(&format!("stage=gpu_cadence generation={generation} ms={elapsed} cap={} callbacks={} polls={} empty={} dequeued={} discarded={} busy={} published={} repaint={} paused_ticks={} gpu_us={} gap_us={}",
            w.cap, w.callbacks, w.polls, w.empty, w.taken, w.discarded, w.busy, w.published, w.repaint, w.paused,
            summary(&mut w.gpu), summary(&mut w.gaps)));
    }
}

#[test]
fn busy_is_not_an_empty_pool_or_a_publication() {
    let mut aggregate = Cadence::default();
    aggregate.capture(&FramePoolResults { dequeued: 2, discarded: 1, busy: true, ..Default::default() }, false);
    assert_eq!((aggregate.taken, aggregate.discarded, aggregate.busy, aggregate.empty, aggregate.published), (2,1,1,0,0));
    assert_eq!(summary(&mut [1000001, 500000, 1, 250000]), "4/250000/1000001/1000001/2/1/1");
}
