//! One exclusive, renewable automation owner per agent. The capture worker only
//! resolves window lifetimes; waits never run on it or under the input mutex.
use super::*;
use crate::wgc_capture::export::ticks;
use serde_json::{json, Value};
use std::sync::Mutex;
const LIMIT: Duration = Duration::from_secs(6);
type Check<T> = Result<T, &'static str>;
#[derive(Clone, Debug, PartialEq)]
enum Event {
    Down(Held),
    Up(Held),
    Move([i32; 2]),
    Hit([i32; 2]),
    Wheel([i32; 2], i32, bool),
    Relative(i32, i32),
    Text(char),
    Wait(u64),
}
#[derive(Default)]
struct Row {
    events: Vec<Event>,
    cost: u32,
}
struct Plan {
    rows: Vec<Row>,
    cursor: Option<[i32; 2]>,
    edit: Option<isize>,
}
#[derive(Clone, Copy)]
struct Geometry {
    origin: [i32; 2],
    size: [i32; 2],
    scale: [f64; 2],
    relative: bool,
}
impl Geometry {
    fn point(&self, c: &Value, base: Option<[i32; 2]>) -> Check<[i32; 2]> {
        let mut out = [0; 2];
        for (i, k) in ["x", "y"].iter().enumerate() {
            let v = &c[*k];
            let scale = self.scale[i];
            let n = if let Some(a) = v.as_i64() {
                if a < 0 || a > 65535 {
                    return Err("INPUT_POSITION");
                }
                ((a as f64 + 0.5) * scale).floor() as i64 - self.origin[i] as i64
            } else {
                let current = base.ok_or("INPUT_CURSOR")?[i] as i64;
                let delta = if v.is_null() {
                    0
                } else {
                    integer(&v["relative"])?
                };
                if delta.unsigned_abs() > 65535 {
                    return Err("INPUT_POSITION");
                }
                current + (delta as f64 * scale).round() as i64
            };
            if n < 0 || n >= self.size[i] as i64 {
                return Err("INPUT_POSITION");
            }
            out[i] = n as i32;
        }
        Ok(out)
    }
}
fn integer(v: &Value) -> Check<i32> {
    v.as_i64()
        .and_then(|x| i32::try_from(x).ok())
        .ok_or("INPUT_NUMBER")
}
fn names(c: &Value, sky: bool) -> Check<Vec<Held>> {
    let a = c["keys"]
        .as_array()
        .filter(|a| (1..=4).contains(&a.len()))
        .ok_or("INPUT_KEYS")?;
    let mut keys = Vec::new();
    for v in a {
        let key = v.as_str().ok_or("INPUT_KEYS")?;
        let common = matches!(
            key,
            "up" | "down" | "left" | "right" | "escape" | "space" | "backspace" | "tab" | "shift"
        ) || (key.len() == 1 && key.as_bytes()[0].is_ascii_alphanumeric());
        if !common
            && (sky
                || !matches!(
                    key,
                    "enter"
                        | "home"
                        | "end"
                        | "delete"
                        | "insert"
                        | "pageup"
                        | "pagedown"
                        | "ctrl"
                        | "alt"
                        | "f1"
                        | "f2"
                        | "f3"
                        | "f4"
                        | "f5"
                        | "f6"
                        | "f7"
                        | "f10"
                        | "f11"
                        | "f12"
                ))
        {
            return Err("INPUT_POLICY");
        }
        let chord = desktop::parse_key_chord(key, 0, false).map_err(|_| "INPUT_KEYS")?;
        let &[(sc, ex)] = chord.as_slice() else {
            return Err("INPUT_KEYS");
        };
        let held = Held::Key(sc, ex);
        if keys.contains(&held) {
            return Err("INPUT_KEYS");
        }
        keys.push(held);
    }
    Ok(keys)
}
fn button(c: &Value) -> Check<Held> {
    Ok(Held::Button(match c["button"].as_str() {
        Some("left") => WindowButton::Left,
        Some("right") => WindowButton::Right,
        Some("middle") => WindowButton::Middle,
        _ => return Err("INPUT_BUTTON"),
    }))
}
fn millis(c: &Value, max: u64) -> Check<u64> {
    c["ms"]
        .as_u64()
        .filter(|n| (1..=max).contains(n))
        .ok_or("INPUT_DURATION")
}
fn plan(
    rows: &[Value],
    sky: bool,
    geo: Geometry,
    cursor: Option<[i32; 2]>,
    initial: &[Held],
    edit: Option<isize>,
) -> Check<Plan> {
    if rows.is_empty() || rows.len() > 64 {
        return Err("INPUT_COUNT");
    }
    let mut held = initial.to_vec();
    let mut result = Vec::new();
    let mut elapsed = 0u64;
    let mut held_since = 0;
    let mut pos = cursor;
    let mut original = false;
    let mut moved = false;
    for raw in rows {
        let c = if sky {
            raw.clone()
        } else {
            crate::input_commands::direct(raw).ok_or("INPUT_SCHEMA_CHANGED")?
        };
        let k = c["type"].as_str().ok_or("INPUT_SHAPE")?;
        let mut row = Row {
            cost: 1,
            ..Default::default()
        };
        let events = &mut row.events;
        match k {
            "wait" => {
                events.push(Event::Wait(millis(&c, 15000)?));
                row.cost = 0;
            }
            "text" if !sky && held.is_empty() && edit.is_some() => {
                for ch in c["text"].as_str().ok_or("INPUT_TEXT")?.chars() {
                    events.push(Event::Text(ch));
                }
            }
            "key" | "hold" => {
                let keys = names(&c, sky)?;
                for &key in &keys {
                    events.push(Event::Down(key));
                }
                if k == "key" || c.get("ms").is_some() {
                    events.push(Event::Wait(millis(&c, 6000)?));
                    for key in keys.into_iter().rev() {
                        events.push(Event::Up(key));
                    }
                }
            }
            "release" => {
                let keys = if c.get("keys").is_some() {
                    names(&c, sky)?
                } else if c.get("button").is_some() {
                    vec![button(&c)?]
                } else {
                    held.clone()
                };
                for key in keys.into_iter().rev() {
                    if held.contains(&key) {
                        events.push(Event::Up(key));
                    }
                }
                row.cost = 0;
            }
            "move_relative" => {
                let (dx, dy) = (integer(&c["dx"])?, integer(&c["dy"])?);
                let max = dx.unsigned_abs().max(dy.unsigned_abs());
                if max == 0 || max > if sky { 240 } else { 20000 } || (sky && !geo.relative) {
                    return Err("INPUT_RELATIVE");
                }
                let steps = max.div_ceil(24) as usize;
                for (i, (x, y)) in desktop::distribute_relative_steps(dx, dy, steps)
                    .into_iter()
                    .enumerate()
                {
                    if i != 0 {
                        events.push(Event::Wait(if sky { 10 } else { 2 }));
                    }
                    events.push(Event::Relative(x, y));
                }
                pos = None;
                moved = true;
            }
            "click" | "move" | "scroll" | "drag" | "button_hold" if !geo.relative => {
                let path = if k == "drag" {
                    Some(
                        c["points"]
                            .as_array()
                            .filter(|a| a.len() <= 12 && a.len() != 1)
                            .ok_or("INPUT_PATH")?,
                    )
                } else {
                    None
                };
                let first = path.and_then(|a| a.first()).unwrap_or(&c);
                if !moved && (!first["x"].is_number() || !first["y"].is_number()) {
                    original = true;
                }
                let p = geo.point(first, pos)?;
                pos = Some(p);
                moved = true;
                if first.get("x").is_some() || first.get("y").is_some() {
                    events.push(Event::Move(p));
                    events.push(Event::Wait(12));
                }
                events.push(Event::Hit(p));
                match k {
                    "move" => {}
                    "scroll" => {
                        let (dx, dy) = (integer(&c["dx"])?, integer(&c["dy"])?);
                        if (dx | dy) == 0 || dx.unsigned_abs().max(dy.unsigned_abs()) > 2880 {
                            return Err("INPUT_WHEEL");
                        }
                        for (n, h) in [(dy, false), (dx, true)] {
                            if n != 0 {
                                events.push(Event::Wheel(p, n, h));
                            }
                        }
                    }
                    "click" => {
                        let b = button(&c)?;
                        let count = c["count"]
                            .as_u64()
                            .filter(|n| (1..=5).contains(n))
                            .ok_or("INPUT_COUNT")?;
                        let mods = c["modifiers"].as_array().ok_or("INPUT_KEYS")?;
                        if mods.len() > 1 || mods.first().is_some_and(|v| v != "shift") {
                            return Err("INPUT_POLICY");
                        }
                        row.cost = count as u32;
                        for i in 0..count {
                            if i > 0 {
                                events.push(Event::Wait(45));
                            }
                            if !mods.is_empty() {
                                events.push(Event::Down(Held::Key(0x2a, false)));
                            }
                            events.push(Event::Hit(p));
                            events.push(Event::Down(b));
                            events.push(Event::Wait(millis(&c, 6000)?));
                            events.push(Event::Up(b));
                            if !mods.is_empty() {
                                events.push(Event::Up(Held::Key(0x2a, false)));
                            }
                        }
                    }
                    "drag" => {
                        let b = button(&c)?;
                        events.push(Event::Down(b));
                        let points = path.unwrap();
                        if !points.is_empty() {
                            let duration = millis(&c, 6000)?;
                            let parts = points.len() - 1;
                            let steps = 10usize.div_ceil(parts);
                            let total = (steps * parts) as u64;
                            let mut n = 0;
                            for point in &points[1..] {
                                let old = pos.ok_or("INPUT_PATH")?;
                                let end = geo.point(point, pos)?;
                                for i in 1..=steps as i32 {
                                    n += 1;
                                    events.push(Event::Wait(
                                        duration * n / total - duration * (n - 1) / total,
                                    ));
                                    events.push(Event::Move([
                                        old[0] + (end[0] - old[0]) * i / steps as i32,
                                        old[1] + (end[1] - old[1]) * i / steps as i32,
                                    ]));
                                }
                                pos = Some(end);
                            }
                            events.push(Event::Up(b));
                            events.push(Event::Hit(pos.unwrap()));
                        }
                    }
                    _ => {
                        let b = button(&c)?;
                        events.push(Event::Down(b));
                        if c.get("ms").is_some() {
                            events.push(Event::Wait(millis(&c, 6000)?));
                            events.push(Event::Up(b));
                        }
                    }
                }
            }
            _ => return Err("INPUT_POLICY"),
        }
        for event in events.iter() {
            match event {
                Event::Down(key) => {
                    if held.is_empty() {
                        held_since = elapsed;
                    }
                    if held.len() >= 8 || held.contains(key) {
                        return Err("INPUT_DUPLICATE_DOWN");
                    }
                    held.push(*key);
                }
                Event::Up(key) => {
                    let i = held.iter().position(|x| x == key).ok_or("INPUT_RELEASE")?;
                    held.remove(i);
                }
                Event::Wait(ms) => {
                    elapsed += ms;
                    if elapsed > 15000 || (!held.is_empty() && elapsed - held_since > 6000) {
                        return Err("INPUT_DURATION");
                    }
                }
                _ => {}
            }
        }
        result.push(row);
    }
    if !sky && !held.is_empty() {
        return Err("INPUT_RELEASE_REQUIRED");
    }
    Ok(Plan {
        rows: result,
        cursor: if original { cursor } else { None },
        edit,
    })
}

pub(super) struct Owner {
    id: String,
    scope: String,
    reference: String,
    expires: Instant,
    held_since: Option<Instant>,
    held: HeldInputs,
    target: Option<BoundWindow>,
    running: bool,
    closing: bool,
    serial: i32,
}
impl Owner {
    fn sky(&self) -> bool {
        self.scope.starts_with("sky")
    }
    fn desktop(&self) -> bool {
        matches!(self.scope.as_str(), "desktop" | "sky-desktop" | "sky-desktop-r1")
    }
    fn shift(&self) -> bool {
        self.held.0.contains(&Held::Key(0x2a, false))
    }
    fn modifiers(&self) -> (bool, bool, bool) {
        (
            self.shift(),
            self.held.0.contains(&Held::Key(0x1d, false)),
            self.held.0.contains(&Held::Key(0x38, false)),
        )
    }
    fn dragging(&self) -> bool {
        self.held.0.iter().any(|h| matches!(h, Held::Button(_)))
    }
    fn expired(&self, now: Instant) -> bool {
        self.closing
            || now >= self.expires
            || self
                .held_since
                .is_some_and(|t| now.saturating_duration_since(t) >= LIMIT)
    }
    fn clear(&mut self) -> Result<(), String> {
        if !self.held.clear(Held::dispatch).is_empty() {
            self.closing = true;
            return Err(RELEASE_PENDING.into());
        }
        self.held_since = None;
        Ok(())
    }
}
pub(crate) struct Job {
    id: String,
    serial: i32,
    plan: Plan,
    target: BoundWindow,
    sky: bool,
    relative: bool,
    budget: Duration,
}
impl InputState {
    pub(crate) fn streaming_source(&self,key:&str)->bool {
        self.automation.as_ref().is_some_and(|o|o.sky() && o.reference==key && !o.expired(Instant::now()))
    }
    pub(crate) fn can_reopen_capture(&self)->bool {
        self.lease.is_none() && self.click.is_none() && self.automation.as_ref().is_none_or(|o|o.sky() && !o.running && o.held.0.is_empty() && !o.expired(Instant::now()))
    }
    pub(crate) fn automation_busy(&self) -> bool {
        self.automation.is_some()
    }
    pub(crate) fn open_automation(
        &mut self,
        key: &str,
        button: &str,
        text: &str,
    ) -> Result<String, String> {
        if self.blocks_legacy()
            || self.click.is_some()
            || key.len() != 32
            || !key.bytes().all(|b| b.is_ascii_hexdigit())
            || !matches!(button, "window" | "desktop" | "sky" | "sky-desktop" | "sky-r1" | "sky-desktop-r1")
            || (button == "desktop") != text.is_empty()
            || text.len() > 128
        {
            return Err("INPUT_BUSY".into());
        }
        self.automation = Some(Owner {
            id: key.to_owned(),
            scope: button.to_owned(),
            reference: text.to_owned(),
            expires: Instant::now() + LEASE_TERM,
            held_since: None,
            held: HeldInputs::default(),
            target: None,
            running: false,
            closing: false,
            serial: 0,
        });
        Ok("unified_input_v1".into())
    }
    pub(crate) fn pulse_automation(&mut self, id: &str) -> Result<(), String> {
        let owner = self
            .automation
            .as_mut()
            .filter(|o| o.id == id && !o.expired(Instant::now()))
            .ok_or("INPUT_RETIRED")?;
        owner.expires = Instant::now() + LEASE_TERM;
        Ok(())
    }
    pub(crate) fn stop_automation(&mut self, id: Option<&str>) -> Result<(), String> {
        if let Some(owner) = self.automation.as_mut() {
            if id.is_some_and(|i| i != owner.id) {
                return Err("INPUT_OWNER_CHANGED".into());
            }
            owner.closing = true;
            owner.clear()?;
            self.automation = None;
        }
        Ok(())
    }
    pub(super) fn watch_automation(&mut self) -> Result<(), String> {
        if self.automation.as_ref().is_some_and(|o| {
            o.expired(Instant::now())
                || (!o.held.0.is_empty()
                    && o.target
                        .as_ref()
                        .is_none_or(|t| t.verify().is_err() || !t.sky_focus_safe()))
        }) {
            self.stop_automation(None)?;
        }
        Ok(())
    }
    pub(super) fn automation_modifiers(
        &self,
        t: &BoundWindow,
        source: Option<&str>,
    ) -> Result<(bool, bool), String> {
        let Some(o) = self.automation.as_ref() else {
            return Ok((false, false));
        };
        if !o.sky()
            || source != Some(o.reference.as_str())
            || o.expired(Instant::now())
            || ((!o.held.0.is_empty() || o.running) && o.target.as_ref() != Some(t))
        {
            return Err("INPUT_TARGET".into());
        }
        Ok((o.dragging(), o.shift()))
    }
    // Called under the input mutex on the capture worker. Only a new, unstarted
    // serial without outstanding buttons may receive a zero-delivery proof.
    pub(crate) fn zero_candidate(&self, key: &str, serial: i32) -> bool {
        self.automation.as_ref().is_some_and(|o| {
            matches!(o.scope.as_str(), "sky-r1" | "sky-desktop-r1") && o.id == key
                && o.serial.checked_add(1) == Some(serial) && !o.running && o.held.0.is_empty()
                && o.held_since.is_none() && !o.expired(Instant::now())
        })
    }
    pub(crate) fn consume_expired(&mut self, key: &str, serial: i32) -> bool {
        if !self.zero_candidate(key, serial) { return false; }
        if let Some(o) = self.automation.as_mut() {
            o.serial = serial;
            return true;
        }
        false
    }
    pub(crate) fn rejected_before_job(&self, key: &str, serial: i32, error: &str) -> Option<i64> {
        let o = self.automation.as_ref()?;
        if !matches!(o.scope.as_str(), "sky-r1" | "sky-desktop-r1") || o.id != key || o.serial != serial
            || o.running || !o.held.0.is_empty() || o.held_since.is_some() || o.expired(Instant::now()) {
            return None;
        }
        Some(match error {
            "INPUT_STALE_FRAME" => 1,
            "INPUT_SOURCE" => 2,
            "INPUT_MODE" => 3,
            "INPUT_CURSOR" => 4,
            "INPUT_POSITION" | "INPUT_RELATIVE" => 5,
            "INPUT_DURATION" => 6,
            "INPUT_POLICY" | "INPUT_KEYS" | "INPUT_RELEASE_REQUIRED" | "INPUT_DUPLICATE_DOWN"
            | "INPUT_WHEEL" | "INPUT_SHAPE" | "INPUT_PATH" | "INPUT_COUNT" => 7,
            "INPUT_RETIRED" | "INPUT_SCHEMA_CHANGED" => return None,
            _ => 8, // target, foreground or other preflight fault: stop, never retry
        })
    }
    pub(crate) fn prepare_automation(
        &mut self,
        frames: &mut WindowFrames,
        c: &CallParams,
    ) -> Result<Job, String> {
        self.watch_automation()?;
        let o = self
            .automation
            .as_mut()
            .filter(|o| o.id == c.key && !o.running && o.serial.checked_add(1) == Some(c.delta))
            .ok_or("INPUT_RETIRED")?;
        o.serial = c.delta;
        let source = if o.sky() { "sky" } else { &o.scope };
        let target = frames.automation_target(source, &o.reference, &c.button)?;
        if o.target.as_ref().is_some_and(|t| t != &target) && (!o.held.0.is_empty() || !o.desktop())
        {
            return Err("INPUT_TARGET".into());
        }
        // A release-all is tied to the same verified target and owner. It cannot
        // create a down event, move the pointer, or acquire another user's keys.
        if o.sky() && !o.held.0.is_empty() && c.text == r#"[{"type":"release"}]"#
            && (1..=16000).contains(&c.hold_ms) && o.target.as_ref() == Some(&target) {
            target.verify()?;
            if !target.sky_focus_safe() { return Err("INPUT_TARGET".into()); }
            let events = o.held.0.iter().copied().rev().map(Event::Up).collect();
            let plan = Plan { rows: vec![Row { events, cost: 0 }], cursor: None, edit: None };
            o.running = true;
            return Ok(Job { id: o.id.clone(), serial: o.serial, plan, target, sky: true,
                relative: false, budget: Duration::from_millis(c.hold_ms as u64) });
        }
        let (mode, x, y, w, h) =
            WindowFrames::automation_geometry(&target, o.desktop(), o.dragging(), o.modifiers())?;
        let mut scale = [1.0; 2];
        if o.sky() {
            if mode == "unknown"
                || !(64..=1280).contains(&c.width)
                || !(64..=1280).contains(&c.height)
                || c.end_x <= 0
                || c.end_y <= 0
                || c.end_x > 8192
                || c.end_y > 8192
            {
                return Err("INPUT_MODE".into());
            }
            scale = [
                c.end_x as f64 / c.width as f64,
                c.end_y as f64 / c.height as f64,
            ];
        }
        if c.text.len() > 65536 {
            return Err("INPUT_COUNT".into());
        }
        let rows: Vec<Value> = serde_json::from_str(&c.text).map_err(|_| "INPUT_SHAPE")?;
        let cursor = target
            .pointer_position()
            .filter(|[a, b]| target.click_position(*a, *b).ok() == Some(Some([*a, *b])));
        let edit = if rows.iter().any(|v| v["type"] == "text") {
            target.safe_edit()
        } else {
            None
        };
        let geo = Geometry {
            origin: [x, y],
            size: [w, h],
            scale,
            relative: mode == "relative",
        };
        let plan = plan(&rows, o.sky(), geo, cursor, &o.held.0, edit)?;
        if o.sky()
            && (c.x != i32::from(geo.relative)
                || plan.rows.iter().map(|r| r.cost).sum::<u32>() > c.y.max(0) as u32)
        {
            return Err("INPUT_POLICY".into());
        }
        // No partial input on a path already known to be obscured or outside the target.
        for e in plan.rows.iter().flat_map(|r| r.events.iter()) {
            if let Event::Hit(p) | Event::Move(p) = e {
                target.click_position(p[0], p[1])?;
            }
        }
        if !(1..=16000).contains(&c.hold_ms) {
            return Err("INPUT_DURATION".into());
        }
        let budget = Duration::from_millis(c.hold_ms as u64);
        let delay: u64 = plan
            .rows
            .iter()
            .flat_map(|r| r.events.iter())
            .map(|e| if let Event::Wait(n) = e { *n } else { 0 })
            .sum();
        if delay > c.hold_ms as u64 {
            return Err("INPUT_DURATION".into());
        }
        o.running = true;
        o.target = Some(target.clone());
        Ok(Job {
            id: o.id.clone(),
            serial: o.serial,
            plan,
            target,
            sky: o.sky(),
            relative: geo.relative,
            budget,
        })
    }
}
fn apply(o: &mut Owner, t: &BoundWindow, e: &Event, edit: Option<isize>) -> Result<(), String> {
    match *e {
        Event::Down(k) => {
            if o.held.0.is_empty() {
                o.held_since = Some(Instant::now());
            }
            o.held
                .press(k, |k, up| send_logged(k, up, Held::dispatch))?;
        }
        Event::Up(k) => {
            o.held
                .release(k, |k, up| send_logged(k, up, Held::dispatch))?;
            if o.held.0.is_empty() {
                o.held_since = None;
            }
        }
        Event::Move([x, y]) => t.pointer(x, y, WindowPointer::Move)?,
        Event::Hit([x, y]) => {
            if t.click_position(x, y)? != Some([x, y]) {
                return Err("INPUT_CURSOR".into());
            }
        }
        Event::Wheel([x, y], n, h) => t.pointer(x, y, WindowPointer::SkyWheel(n, h))?,
        Event::Relative(x, y) => desktop::window_relative(x, y)?,
        Event::Text(ch) => {
            if edit.is_none() || t.safe_edit() != edit {
                return Err("INPUT_FOCUS".into());
            }
            desktop::window_character(ch)?;
        }
        Event::Wait(_) => unreachable!(),
    }
    Ok(())
}
impl Job {
    pub(crate) fn supervised(&self) -> bool { self.sky }
    pub(crate) fn run(
        self,
        state: &Mutex<InputState>,
        cancel: impl Fn() -> bool,
    ) -> Result<String, String> {
        let started = Instant::now();
        let mut first = None;
        let mut sent = 0;
        let mut statuses = Vec::new();
        let mut cursor = self.plan.cursor;
        let mut failed = false;
        for row in &self.plan.rows {
            if failed {
                statuses.push("skipped");
                continue;
            }
            let executed = (|| -> Result<(), String> {
                for e in &row.events {
                    let wait = if let Event::Wait(ms) = *e {
                        Some(Instant::now() + Duration::from_millis(ms))
                    } else {
                        None
                    };
                    loop {
                        if cancel() || started.elapsed() >= self.budget {
                            return Err("INPUT_INTERRUPTED".into());
                        }
                        let mut guard = state.lock().unwrap();
                        let o = guard
                            .automation
                            .as_mut()
                            .filter(|o| {
                                o.id == self.id
                                    && o.serial == self.serial
                                    && o.running
                                    && !o.expired(Instant::now())
                            })
                            .ok_or("INPUT_RETIRED")?;
                        if let Some(until) = wait {
                            drop(guard);
                            let left = until.saturating_duration_since(Instant::now());
                            if left.is_zero() {
                                break;
                            }
                            std::thread::sleep(left.min(Duration::from_millis(10)));
                            continue;
                        }
                        if !matches!(e, Event::Up(_)) {
                            let (mode, _, _, _, _) = WindowFrames::automation_geometry(
                                &self.target,
                                o.desktop(),
                                o.dragging(),
                                o.modifiers(),
                            )?;
                            if self.sky
                                && (mode == "unknown" || (mode == "relative") != self.relative)
                            {
                                return Err("INPUT_MODE".into());
                            }
                            if let Some(point) = cursor.take() {
                                if self.target.pointer_position() != Some(point) {
                                    return Err("INPUT_CURSOR".into());
                                }
                            }
                        }
                        if cancel() || o.expired(Instant::now()) {
                            return Err("INPUT_INTERRUPTED".into());
                        }
                        first.get_or_insert(started.elapsed().as_micros() as u64);
                        apply(o, &self.target, e, self.plan.edit)?;
                        break;
                    }
                }
                Ok(())
            })();
            if executed.is_err() {
                failed = true;
                statuses.push("interrupted");
            } else {
                sent += row.cost;
                statuses.push("succeeded");
            }
        }
        let mut guard = state.lock().unwrap();
        let o = guard
            .automation
            .as_mut()
            .filter(|o| o.id == self.id && o.serial == self.serial && o.running)
            .ok_or("INPUT_RETIRED")?;
        if !o.sky() || failed || cancel() || o.expired(Instant::now()) {
            o.clear()?;
        }
        o.running = false;
        if cancel() || o.expired(Instant::now()) {
            return Err("INPUT_RETIRED".into());
        }
        let floor = ticks()?;
        crate::gpu_direct_capture::notify_input_activity();
        Ok(json!({"serial":self.serial,"statuses":statuses,"dispatched":sent,"held":o.held.0.len(),"ticks":floor,"first_us":first,"elapsed_us":started.elapsed().as_micros() as u64}).to_string())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn geo() -> Geometry {
        Geometry {
            origin: [0, 0],
            size: [1920, 1080],
            scale: [1.0, 1.0],
            relative: false,
        }
    }
    fn trace(p: &Plan) -> (Vec<(u64, Held, bool)>, u64) {
        let mut held = HeldInputs::default();
        let mut now = 0;
        let mut events = vec![];
        for e in p.rows.iter().flat_map(|r| r.events.iter()) {
            let record = |k, up| {
                events.push((now, k, up));
                Ok(())
            };
            match *e {
                Event::Down(k) => held.press(k, record).unwrap(),
                Event::Up(k) => held.release(k, record).unwrap(),
                Event::Wait(ms) => now += ms,
                _ => {}
            }
        }
        assert!(held.0.is_empty());
        (events, now)
    }
    #[test]
    fn paired_mcp_and_sky_share_one_timeline() {
        let input = [
            json!({"type":"hold","keys":["w","d"]}),
            json!({"type":"wait","ms":500}),
            json!({"type":"release"}),
            json!({"type":"press","keys":["shift","w"],"ms":2000}),
        ];
        let sky: Vec<_> = input
            .iter()
            .map(|v| crate::input_commands::normalize(v, crate::input_commands::kind(v).unwrap()))
            .collect();
        let a = plan(&input, false, geo(), None, &[], None).unwrap();
        let b = plan(&sky, true, geo(), None, &[], None).unwrap();
        let (events, elapsed) = trace(&a);
        assert_eq!((events.clone(), elapsed), trace(&b));
        assert_eq!(elapsed, 2500);
        assert_eq!(events.len(), 8);
        assert_eq!(events[0], (0, Held::Key(0x11, false), false));
        assert_eq!(events[2], (500, Held::Key(0x20, false), true));
        assert_eq!(events[7], (2500, Held::Key(0x2a, false), true));
        assert!(plan(&input[..1], false, geo(), None, &[], None).is_err());
        assert!(plan(&sky[..1], true, geo(), None, &[], None).is_ok());
        let held = [Held::Key(0x11, false), Held::Key(0x20, false)];
        let released = plan(&sky[2..3], true, geo(), None, &held, None).unwrap();
        assert_eq!(
            released.rows[0].events,
            vec![Event::Up(held[1]), Event::Up(held[0])]
        );
        let quick = plan(
            &[
                json!({"type":"press","keys":["w"],"ms":10}),
                json!({"type":"press","keys":["d"],"ms":10}),
            ],
            false,
            geo(),
            None,
            &[],
            None,
        )
        .unwrap();
        assert_eq!(trace(&quick).1, 20); // independent of a 100 ms video interval
    }
    #[test]
    fn queued_expiry_consumes_only_the_current_unstarted_serial() {
        let key = "d".repeat(32);
        let mut state = InputState::default();
        state.open_automation(&key, "sky-r1", "source").unwrap();
        assert!(!state.consume_expired("another", 1));
        assert!(state.consume_expired(&key, 1));
        assert!(!state.consume_expired(&key, 1));
        assert!(state.zero_candidate(&key, 2));
        state.automation.as_mut().unwrap().running = true;
        assert!(!state.consume_expired(&key, 2));
    }
    #[test]
    fn zero_delivery_requires_new_serial_same_owner_and_no_held_state() {
        let mut state = InputState::default();
        let key = "c".repeat(32);
        state.open_automation(&key, "sky-desktop-r1", "source").unwrap();
        assert!(state.automation.as_ref().unwrap().desktop());
        assert!(state.zero_candidate(&key, 1));
        assert!(!state.zero_candidate("wrong", 1) && !state.zero_candidate(&key, 2));
        assert_eq!(state.rejected_before_job(&key, 1, "INPUT_SOURCE"), None);
        state.automation.as_mut().unwrap().serial = 1;
        assert!(!state.zero_candidate(&key, 1));
        assert_eq!(state.rejected_before_job(&key, 1, "INPUT_SOURCE"), Some(2));
        assert_eq!(state.rejected_before_job(&key, 1, "INPUT_STALE_FRAME"), Some(1));
        assert_eq!(state.rejected_before_job(&key, 1, "INPUT_TARGET"), Some(8));
        state.automation.as_mut().unwrap().running = true;
        assert_eq!(state.rejected_before_job(&key, 1, "INPUT_SOURCE"), None);
        state.automation.as_mut().unwrap().running = false;
        state.automation.as_mut().unwrap().held_since = Some(Instant::now());
        assert!(!state.zero_candidate(&key, 2));
        assert_eq!(state.rejected_before_job(&key, 1, "INPUT_SOURCE"), None);
        state.stop_automation(Some(&key)).unwrap();
        state.open_automation(&key, "desktop", "").unwrap();
        assert!(!state.zero_candidate(&key, 1));
    }
    #[test]
    fn preflight_and_owner_fences() {
        let bad = [
            json!({"type":"click","x":1,"y":2}),
            json!({"type":"move","x":1920,"y":1}),
        ];
        assert!(plan(&bad, false, geo(), None, &[], None).is_err());
        for v in [
            json!({"type":"press","keys":["f8"]}),
            json!({"type":"wait","ms":15001}),
            json!({"type":"text","text":"x"}),
            json!({"type":"press","keys":["w"],"ms":6001}),
        ] {
            assert!(plan(&[v], false, geo(), None, &[], None).is_err());
        }
        assert!(plan(
            &[json!({"type":"key","keys":["ctrl","v"],"ms":50})],
            true,
            geo(),
            None,
            &[],
            None
        )
        .is_err());
        let mouse = plan(
            &[
                json!({"type":"scroll","dy":120}),
                json!({"type":"drag","points":[{"x":10,"y":20},{"x":80,"y":40}]}),
            ],
            false,
            geo(),
            Some([20, 30]),
            &[],
            None,
        )
        .unwrap();
        assert!(mouse.rows[0]
            .events
            .contains(&Event::Wheel([20, 30], 120, false)));
        assert_eq!(trace(&mouse).0.len(), 2);
        let mut state = InputState::default();
        let a = "a".repeat(32);
        let b = "b".repeat(32);
        state.open_automation(&a, "desktop", "").unwrap();
        assert!(state.blocks_legacy());
        assert!(state.open_automation(&b, "desktop", "").is_err());
        assert!(state.stop_automation(Some(&b)).is_err());
        assert!(state.pulse_automation(&b).is_err());
        state.automation.as_mut().unwrap().expires = Instant::now();
        assert!(state.pulse_automation(&a).is_err());
        state.watch_automation().unwrap();
        assert!(state.recovery_clear());
        state.open_automation(&b, "sky", "source").unwrap();
        state.automation.as_mut().unwrap().held_since = Some(Instant::now() - LIMIT);
        state.watch_automation().unwrap();
        assert!(state.recovery_clear());
    }
}
