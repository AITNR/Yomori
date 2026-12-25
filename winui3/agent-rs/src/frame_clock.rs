//! WGC SystemRelativeTime and normalized QPC are both in 100 ns units.
use std::time::{Duration, Instant};

const TICKS_PER_MS: i64 = 10_000;
// A bound on how far we will wait, never permission to deliver a future frame.
const MAX_LEAD_MS: i64 = 50;

pub(super) fn normalize(count: i64, rate: i64) -> Result<i64, String> {
    if count <= 0 || rate <= 0 {
        return Err("WGC 时钟不可用".into());
    }
    let scaled = i128::from(count) * 10_000_000 / i128::from(rate);
    i64::try_from(scaled).map_err(|_| "WGC 时钟换算溢出".into())
}

#[derive(Clone, Copy)]
pub(crate) struct Candidate {
    source: i64,
    observed: i64,
}

pub(crate) struct Stamp {
    source: i64,
    captured_ms: i64,
    lead: i64,
}

impl Stamp {
    // The session may have been stopped or replaced while waiting for QPC.
    pub(crate) fn for_delivery(self, current: impl FnOnce(i64) -> bool) -> Result<(i64, i64), String> {
        if !current(self.lead) {
            return Err("取帧已取消或输入代次已变化".into());
        }
        Ok((self.source, self.captured_ms))
    }
}

impl Candidate {
    pub(super) fn source(&self) -> i64 { self.source }

    pub(super) fn source_to_dequeue_us(&self) -> Option<u64> {
        u64::try_from(self.observed - self.source).ok().map(|ticks| ticks / 10)
    }

    pub(super) fn new(source: i64, after: i64, observed: i64) -> Result<Option<Self>, String> {
        if source <= 0 {
            return Err("缺少 WGC 源时间".into());
        }
        if after <= 0 || observed < after {
            return Err("WGC 请求时钟异常或回退".into());
        }
        if source <= after {
            return Ok(None);
        }
        let lead = source - observed;
        if lead > MAX_LEAD_MS * TICKS_PER_MS {
            return Err(format!("WGC 源时间异常：领先 {lead} × 100 ns，超过 {MAX_LEAD_MS} ms"));
        }
        Ok(Some(Self { source, observed }))
    }

    pub(crate) fn finish(self, deadline: Instant) -> Result<Stamp, String> {
        self.finish_with(
            super::ticks,
            || deadline.saturating_duration_since(Instant::now()),
            std::thread::sleep,
            crate::desktop::now_ms,
        )
    }

    fn finish_with(
        self,
        mut ticks: impl FnMut() -> Result<i64, String>,
        remaining: impl Fn() -> Duration,
        sleep: impl FnOnce(Duration),
        utc_ms: impl FnOnce() -> i64,
    ) -> Result<Stamp, String> {
        // A channel copy may already have absorbed the lead on the producer thread.
        let mut now = ticks()?;
        if now < self.observed {
            return Err("WGC 复核时钟回退".into());
        }
        let lead = (self.source - self.observed).max(0);
        if now < self.source {
            // Positive and bounded by MAX_LEAD_MS, since now >= observed.
            let wait = Duration::from_nanos((self.source - now) as u64 * 100);
            if wait >= remaining() {
                return Err(format!("WGC 取帧剩余时间不足：领先 {lead} × 100 ns"));
            }
            sleep(wait);
            let before = now;
            now = ticks()?;
            if now < before {
                return Err("WGC 等待期间时钟回退".into());
            }
            if now < self.source {
                let delta = self.source - now;
                return Err(format!("WGC 源时间异常：初始领先 {lead}，复核仍领先 {delta}（单位 100 ns）"));
            }
        }
        if remaining().is_zero() {
            return Err(format!("WGC 时间复核超时：初始领先 {lead} × 100 ns"));
        }
        let age = (now - self.source) / TICKS_PER_MS;
        let captured_ms = utc_ms().checked_sub(age).filter(|ms| *ms > 0).ok_or("WGC 帧时间无效")?;
        Ok(Stamp { source: self.source, captured_ms, lead })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::Cell;

    fn budget() -> Duration {
        Duration::from_millis(1200)
    }

    fn no_wait(_: Duration) {
        panic!("unexpected wait");
    }

    #[test]
    fn request_boundary_and_invalid_clocks() {
        for source in [99, 100] {
            assert!(Candidate::new(source, 100, 110).unwrap().is_none());
        }
        for source in [i64::MIN, -1, 0, i64::MAX] {
            assert!(Candidate::new(source, 100, 110).is_err());
        }
        assert!(Candidate::new(101, 100, 99).is_err());
        assert!(normalize(1, 0).is_err());
        assert!(normalize(-1, 10_000_000).is_err());
        assert!(normalize(i64::MAX, 1).is_err());
        assert_eq!(normalize(3, 2).unwrap(), 15_000_000);
    }

    #[test]
    fn ordinary_frame_keeps_source_and_age() {
        assert_eq!(Candidate::new(101, 100, 124).unwrap().unwrap().source_to_dequeue_us(), Some(2));
        assert_eq!(Candidate::new(124, 100, 101).unwrap().unwrap().source_to_dequeue_us(), None);
        let frame = Candidate::new(101, 100, 101).unwrap().unwrap();
        let stamp = frame.finish_with(|| Ok(25_101), budget, no_wait, || 1000).unwrap();
        assert_eq!((stamp.source, stamp.captured_ms, stamp.lead), (101, 998, 0));
        assert!(frame.finish_with(|| Ok(101), budget, no_wait, || 0).is_err());
    }

    #[test]
    fn window_rechecks_same_stamp_once() {
        // First sample from the independent WGC window, in 100 ns units.
        let source = 1_343_431_472_687;
        let first = 1_343_431_442_671;
        let frame = Candidate::new(source, first - 1, first).unwrap().unwrap();
        let now = Cell::new(first);
        let stamp = frame.finish_with(
            || Ok(now.get()), budget,
            |wait| {
                assert_eq!(wait, Duration::from_nanos(3_001_600));
                now.set(1_343_431_478_025);
            },
            || 1000,
        ).unwrap();
        assert_eq!((stamp.source, stamp.captured_ms, stamp.lead), (source, 1000, 30_016));
    }

    #[test]
    fn gamer_window_and_channel_leads_must_catch_up_before_delivery() {
        // 18 window requests (D3D11, BGRA and PNG), then six channel exports.
        for lead in [
            202421, 260684, 261760, 266740, 265205, 253569, 264514, 270213, 276268,
            266818, 264991, 269084, 269468, 274716, 273703, 264837, 266329, 268308,
            303357, 300233, 303957, 301996, 304323, 299381, 500_000,
        ] {
            let now = Cell::new(100);
            let frame = Candidate::new(100 + lead, 99, now.get()).unwrap().unwrap();
            let stamp = frame.finish_with(
                || Ok(now.get()), budget,
                |wait| {
                    assert_eq!(wait, Duration::from_nanos(lead as u64 * 100));
                    now.set(100 + lead);
                },
                || 1000,
            ).unwrap();
            assert_eq!(stamp.for_delivery(|n| n == lead).unwrap(), (100 + lead, 1000));
            assert!(frame.finish_with(|| Ok(100), budget, |_| {}, || panic!()).is_err());
        }
        let error = Candidate::new(500_101, 99, 100).err().unwrap();
        assert!(error.contains("500001") && error.contains("50 ms"));
    }

    #[test]
    fn channel_accounts_for_time_spent_copying() {
        let frame = Candidate::new(200_100, 99, 100).unwrap().unwrap();
        let stamp = frame.finish_with(|| Ok(210_100), budget, no_wait, || 1000).unwrap();
        assert_eq!((stamp.source, stamp.captured_ms), (200_100, 999));
        let now = Cell::new(180_100);
        frame.finish_with(|| Ok(now.get()), budget, |wait| {
            assert_eq!(wait, Duration::from_millis(2));
            now.set(200_100);
        }, || 1000).unwrap();
    }

    #[test]
    fn rejects_persistent_lead_regression_and_failed_read() {
        let frame = Candidate::new(110, 99, 100).unwrap().unwrap();
        for second in [Ok(109), Ok(99), Err("clock unavailable".to_string())] {
            let mut readings = [Ok(100), second].into_iter();
            let result = frame.finish_with(|| readings.next().unwrap(), budget, |_| {}, || panic!());
            assert!(result.is_err());
        }
        assert!(frame.finish_with(|| Ok(99), budget, no_wait, || panic!()).is_err());
    }

    #[test]
    fn cannot_extend_budget_or_deliver_after_expiry() {
        let frame = Candidate::new(110, 99, 100).unwrap().unwrap();
        for remaining in [Duration::ZERO, Duration::from_nanos(999), Duration::from_nanos(1000)] {
            let result = frame.finish_with(|| Ok(100), || remaining, no_wait, || panic!());
            assert!(result.is_err());
        }
        let expired = Cell::new(false);
        let result = frame.finish_with(
            || Ok(if expired.get() { 110 } else { 100 }),
            || if expired.get() { Duration::ZERO } else { budget() },
            |_| expired.set(true),
            || panic!(),
        );
        assert!(result.is_err());
    }

    #[test]
    fn cancelled_while_waiting_cannot_publish_stamp() {
        let frame = Candidate::new(110, 99, 100).unwrap().unwrap();
        let current = Cell::new(true);
        let stamp = frame.finish_with(
            || Ok(if current.get() { 100 } else { 110 }), budget,
            |_| current.set(false), || 1000,
        ).unwrap();
        assert!(stamp.for_delivery(|_| current.get()).is_err());
    }
}
