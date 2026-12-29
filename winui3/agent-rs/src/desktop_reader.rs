//! Read-only, on-demand monitor capture. Lives on the serialized capture worker.
use super::*;
use std::collections::HashMap;

pub(in crate::window_capture) struct DesktopReader {
    display: (isize, u32, u32),
    exclude: bool,
    source: WindowSource,
    slots: HashMap<String, Instant>,
}

impl DesktopReader {
    pub(super) fn active(&mut self) -> bool {
        self.slots.retain(|_, last| last.elapsed() < Duration::from_secs(3));
        !self.slots.is_empty()
    }

    pub(super) fn remove(&mut self, slot: &str) -> bool {
        self.slots.remove(slot);
        !self.slots.is_empty()
    }

    pub(super) fn acquire<'a>(readers: &'a mut Vec<Self>, call: &desktop::CallParams,
        display: (isize, u32, u32), luid: i64, report: wgc_capture::WgcReporter,
    ) -> Result<&'a mut WindowSource, String> {
        let matches = |r: &Self| r.display == display && r.exclude == call.exclude_cursor && r.source.luid() == luid;
        let bound = readers.iter().find(|r| r.slots.contains_key(&call.text));
        if let Some(reader) = bound {
            if !matches(reader) { return Err("MCP_DESKTOP_SESSION_CHANGED".into()); }
        } else if readers.iter().map(|r| r.slots.len()).sum::<usize>() >= 8 {
            return Err("MCP_DESKTOP_SOURCE_LIMIT".into());
        }
        let index = match readers.iter().position(matches) {
            Some(i) => i,
            None => {
                let mut source = WindowSource::new_monitor(display.0, call.width, call.height, luid, report, call.exclude_cursor)?;
                source.prefer_latest();
                readers.push(Self { display, exclude: call.exclude_cursor, source, slots: HashMap::new() });
                readers.len() - 1
            }
        };
        let reader = &mut readers[index];
        reader.slots.insert(call.text.clone(), Instant::now());
        Ok(&mut reader.source)
    }
}
