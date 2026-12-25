//! Window-only publisher ABI. Never use the desktop preview mapping or an input slot.
use super::*;
use std::sync::atomic::{
    AtomicI64,
    Ordering::{AcqRel, Acquire, Relaxed, Release},
};

// 16 header words, then two [state, publication, source QPC, UTC ms] records.
const WORDS: usize = 24;
const MAGIC: i64 = 0x31564d59;
const SIZE: usize = WORDS * 8;
const FREE: i64 = 0;
const WRITING: i64 = 1;
const READY: i64 = 2;
const HOST_LIMIT_MS: u64 = 6000;

#[link(name = "kernel32")]
extern "system" {
    fn OpenFileMappingW(access: u32, inherit: i32, name: *const u16) -> isize;
    fn MapViewOfFile(handle: isize, access: u32, high: u32, low: u32, bytes: usize) -> *mut u8;
    fn UnmapViewOfFile(view: *const u8) -> i32;
    fn OpenEventW(access: u32, inherit: i32, name: *const u16) -> isize;
    fn SetEvent(handle: isize) -> i32;
    fn CloseHandle(handle: isize) -> i32;
    fn GetTickCount64() -> u64;
}

struct Mapping {
    handle: isize,
    event: isize,
    view: *mut u8,
}
impl Drop for Mapping {
    fn drop(&mut self) {
        unsafe {
            if !self.view.is_null() {
                UnmapViewOfFile(self.view);
            }
            if self.event != 0 {
                CloseHandle(self.event);
            }
            if self.handle != 0 {
                CloseHandle(self.handle);
            }
        }
    }
}

fn now() -> i64 {
    unsafe { GetTickCount64() as i64 }
}
fn names(text: &str) -> Result<(&str, &str), String> {
    text.split_once('|')
        .filter(|(a, b)| a != b && valid_slot(a) && valid_slot(b))
        .ok_or_else(|| "WINDOW_VIDEO_NAMES".into())
}
fn wide(name: String) -> Vec<u16> {
    name.encode_utf16().chain(Some(0)).collect()
}
fn base(i: usize) -> usize {
    16 + 4 * i
}
fn reserve(header: &[AtomicI64; WORDS], preferred: usize) -> Option<usize> {
    [preferred, 1 - preferred].into_iter().find(|&i| {
        header[base(i)]
            .compare_exchange(FREE, WRITING, AcqRel, Acquire)
            .is_ok()
    })
}
fn publish(h: &[AtomicI64; WORDS], i: usize, seq: i64, stamp: (i64, i64)) {
    let b = base(i);
    h[b + 1].store(seq, Relaxed);
    h[b + 2].store(stamp.0, Relaxed);
    h[b + 3].store(stamp.1, Relaxed);
    h[b].store(READY, Release);
    h[11].store(seq, Release);
}
impl Mapping {
    fn words(&self) -> &[AtomicI64; WORDS] {
        unsafe { &*self.view.cast::<[AtomicI64; WORDS]>() }
    }
    fn open(first: &str, size: (i32, i32), luid: i64) -> Result<Self, String> {
        let tag = first
            .strip_prefix(r"Global\YomoriFrame_")
            .ok_or("WINDOW_VIDEO_NAMES")?;
        let generation = i64::from_str_radix(&tag[..15], 16).map_err(|_| "WINDOW_VIDEO_GENERATION")?;
        let map = wide(format!(r"Global\YomoriVideo_{tag}"));
        let event = wide(format!(r"Global\YomoriWake_{tag}"));
        let mut m = Self {
            handle: 0,
            event: 0,
            view: std::ptr::null_mut(),
        };
        unsafe {
            m.handle = OpenFileMappingW(6, 0, map.as_ptr());
            if m.handle == 0 {
                return Err("WINDOW_VIDEO_MAPPING".into());
            }
            m.view = MapViewOfFile(m.handle, 6, 0, 0, SIZE);
            if m.view.is_null() {
                return Err("WINDOW_VIDEO_VIEW".into());
            }
            m.event = OpenEventW(2, 0, event.as_ptr());
            if m.event == 0 {
                return Err("WINDOW_VIDEO_EVENT".into());
            }
        }
        let h = m.words();
        let expected = [
            MAGIC,
            1,
            SIZE as i64,
            generation,
            size.0 as i64,
            size.1 as i64,
            luid,
        ];
        if expected.iter().enumerate().any(|(i, v)| h[i].load(Acquire) != *v)
            || h[10].load(Acquire) != 0
            || h[11].load(Acquire) != 0
            || h[16].load(Acquire) != 0
            || h[20].load(Acquire) != 0
        {
            return Err("WINDOW_VIDEO_HEADER".into());
        }
        Ok(m)
    }
    fn signal(&self) -> Result<(), String> {
        if unsafe { SetEvent(self.event) } == 0 {
            return Err("WINDOW_VIDEO_SIGNAL".into());
        }
        Ok(())
    }
    fn run(&self, binding: &Binding, slots: [&str; 2], current: &dyn Fn() -> bool) -> Result<(), String> {
        let h = self.words();
        let live = || {
            let beat = h[9].load(Acquire);
            h[8].load(Acquire) == 0
                && beat > 0
                && now().saturating_sub(beat) <= HOST_LIMIT_MS as i64
                && current()
        };
        let mut capture = Capture::default();
        capture.last = ticks()?;
        let mut seq = 0i64;
        let mut due = Instant::now();
        let mut previous = 0;
        let mut last_busy = Instant::now() - Duration::from_secs(1);
        while live() {
            h[10].store(now(), Release);
            let fps = h[7].load(Acquire);
            if !(1..=60).contains(&fps) {
                return Err("WINDOW_VIDEO_FPS".into());
            }
            if previous != fps {
                due = Instant::now();
                previous = fps;
            }
            let wait = due.saturating_duration_since(Instant::now());
            if !wait.is_zero() {
                thread::sleep(wait.min(Duration::from_millis(40)));
                continue;
            }
            let period = Duration::from_nanos(1_000_000_000 / fps as u64);
            let Some(i) = reserve(h, (seq & 1) as usize) else {
                // Never wait on the consumer's mutex or queue another request.
                if last_busy.elapsed() >= period {
                    h[12].fetch_add(1, Relaxed);
                    last_busy = Instant::now();
                }
                thread::sleep(Duration::from_millis(4));
                continue;
            };
            let stamp = match capture.capture(binding, slots[i], &live, Some(i)) {
                Ok(stamp) => stamp,
                Err(e) if e == wgc_capture::export::NO_NEW_FRAME => {
                    h[base(i)].store(FREE, Release);
                    continue;
                }
                Err(e) => return Err(e),
            };
            if !live() {
                break;
            }
            seq = seq.checked_add(1).ok_or("WINDOW_VIDEO_OVERFLOW")?;
            publish(h, i, seq, stamp);
            self.signal()?;
            // Anchor to a monotonic schedule. Never issue a burst after an idle gap.
            let at = Instant::now();
            due = if at.saturating_duration_since(due) >= period {
                at + period
            } else {
                due + period
            };
        }
        Ok(())
    }
}

impl Workers {
    pub(crate) fn start(
        &mut self,
        id: &str,
        key: &str,
        text: &str,
        exe: &str,
        size: (i32, i32),
        replies: &mpsc::Sender<Frame>,
    ) -> Result<(), String> {
        let (a, b) = names(text)?;
        let binding = self.sources.resolve(key, exe, size.0, size.1)?;
        self.active.retain(|_, worker| !worker.handle.is_finished());
        if self.active.len() >= LIMIT || self.active.contains_key(a) {
            return Err("WINDOW_VIDEO_BUSY".into());
        }
        let (first, second) = (a.to_string(), b.to_string());
        let (tx, id) = (replies.clone(), id.to_string());
        let current = self.current.clone();
        let sources = self.sources.clone();
        let token = key.to_string();
        let worker = spawn(token.clone(), move |_rx, cancelled| {
            let m = match Mapping::open(&first, size, binding.luid) {
                Ok(m) => m,
                Err(e) => {
                    let _ = tx.send(desktop::fail_reply(&id, e));
                    return;
                }
            };
            let live = || !cancelled.load(Acquire) && !binding.revoked.load(Acquire)
                && current(binding.epoch, binding.observe);
            if !live() {
                let _ = tx.send(desktop::fail_reply(&id, "WINDOW_VIDEO_REVOKED"));
                return;
            }
            let h = m.words();
            h[10].store(now(), Release);
            if tx
                .send(desktop::reply_data(id, "window_publisher_v1".into()))
                .is_err()
            {
                return;
            }
            // Keep a live binding from expiring even on a completely static window.
            let touched = std::cell::Cell::new(Instant::now());
            let result = m.run(&binding, [&first, &second], &|| {
                if !live() {
                    return false;
                }
                if touched.get().elapsed() >= Duration::from_secs(1) {
                    if sources
                        .resolve(&token, &binding.target.exe, size.0, size.1)
                        .is_err()
                    {
                        return false;
                    }
                    touched.set(Instant::now());
                }
                true
            });
            h[13].store(
                if result.is_err() && live() && h[8].load(Acquire) == 0 {
                    -1
                } else {
                    1
                },
                Release,
            );
            let _ = m.signal();
        })?;
        self.active.insert(a.into(), worker);
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn bounded_publication_does_not_reuse_reading_or_ready_slots() {
        let h: [AtomicI64; WORDS] = std::array::from_fn(|_| AtomicI64::new(0));
        assert_eq!((SIZE, base(0) * 8, base(1) * 8), (192, 128, 160));
        assert_eq!(reserve(&h, 0), Some(0));
        publish(&h, 0, 1, (13, 99));
        assert_eq!(reserve(&h, 0), Some(1));
        publish(&h, 1, 2, (17, 100));
        assert_eq!(reserve(&h, 0), None);
        h[16].store(3, Release);
        assert_eq!(reserve(&h, 0), None);
        assert_eq!(h[18].load(Acquire), 13);
        assert_eq!(h[11].load(Acquire), 2);
        h[20].store(FREE, Release);
        assert_eq!(reserve(&h, 0), Some(1));
    }
    #[test]
    fn only_two_distinct_writer_slots_are_accepted() {
        let a = r"Global\YomoriFrame_00112233445566778899aabbccddeeff";
        assert!(names(&format!("{a}|{a}")).is_err());
        assert!(names(&format!("{a}|x")).is_err());
        assert!(names(&format!("{a}|{}", a.replace('0', "1"))).is_ok());
    }
}
