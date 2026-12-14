//! At most one destination per WGC device. This never retains source pixels.
use std::time::{Duration, Instant};

const IDLE: Duration = Duration::from_secs(3);

pub(super) struct Slot<T> {
    name: String,
    size: [usize; 2],
    last: Instant,
    value: T,
}

impl<T> Slot<T> {
    pub(super) fn expire(slot: &mut Option<Self>, now: Instant) {
        if slot.as_ref().is_some_and(|s| now.saturating_duration_since(s.last) >= IDLE) {
            *slot = None;
        }
    }

    pub(super) fn write(
        slot: &mut Option<Self>, name: &str, size: [usize; 2], persistent: bool,
        open: impl FnOnce() -> Result<T, String>, copy: impl FnOnce(&T) -> Result<(), String>,
    ) -> Result<(), String> {
        Self::expire(slot, Instant::now());
        // Take ownership before the copy: a failed acquire/copy/release must
        // drop the writer, not leave a poisoned mutex for the next request.
        let mut entry = match slot.take().filter(|s| persistent && s.name == name && s.size == size) {
            Some(hit) => hit,
            None => Self { name: name.to_owned(), size, last: Instant::now(), value: open()? },
        };
        copy(&entry.value)?;
        if persistent {
            entry.last = Instant::now();
            *slot = Some(entry);
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::Cell;

    #[test]
    fn stable_slot_opens_once_and_rebinds_on_name_size_or_device_change() {
        let opens = Cell::new(0);
        let open = || { opens.set(opens.get()+1); Ok(opens.get()) };
        let mut slot = None;
        for _ in 0..300 {
            Slot::write(&mut slot, "a", [1920,1080], true, open, |v| { assert_eq!(*v, 1); Ok(()) }).unwrap();
        }
        Slot::write(&mut slot, "b", [1920,1080], true, open, |_| Ok(())).unwrap();
        Slot::write(&mut slot, "b", [640,480], true, open, |_| Ok(())).unwrap();
        let mut new_device = None;
        Slot::write(&mut new_device, "b", [640,480], true, open, |_| Ok(())).unwrap();
        assert_eq!(opens.get(), 4);
    }

    #[test]
    fn error_one_shot_or_idle_discards_cached_destination() {
        let mut slot = None;
        let prime = |s: &mut Option<Slot<usize>>| Slot::write(s, "a", [1,1], true, || Ok(1), |_| Ok(())).unwrap();
        prime(&mut slot);
        let last = slot.as_ref().unwrap().last;
        Slot::expire(&mut slot, last + IDLE - Duration::from_millis(1));
        assert!(slot.is_some());
        Slot::expire(&mut slot, last + IDLE);
        assert!(slot.is_none());
        prime(&mut slot);
        assert!(Slot::write(&mut slot, "a", [1,1], true, || panic!(), |_| Err("busy".into())).is_err());
        assert!(slot.is_none());
        prime(&mut slot);
        Slot::write(&mut slot, "a", [1,1], false, || Ok(2), |v| { assert_eq!(*v, 2); Ok(()) }).unwrap();
        assert!(slot.is_none());
        prime(&mut slot);
        assert!(Slot::write(&mut slot, "b", [1,1], true, || Err("missing".into()), |_| panic!()).is_err());
        assert!(slot.is_none());
    }
}
